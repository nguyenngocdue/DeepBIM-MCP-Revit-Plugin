using System.Diagnostics;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Utils;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Commands.ExecuteDynamicCode
{
    /// <summary>
    /// Runs a compiled snippet on Revit's UI thread.
    /// read: no transaction, so any model change throws.
    /// preview: commits inside a TransactionGroup, reports warnings and changes, then rolls the group back.
    /// write: commits.
    /// </summary>
    public class ExecuteCodeEventHandler : IExternalEventHandler, IWaitableExternalEventHandler
    {
        private const int MaxLogLines = 200;
        private const int MaxLogChars = 2000;
        private const int MaxReportedIds = 200;
        private const int MaxMessages = 50;

        private readonly ManualResetEvent _done = new ManualResetEvent(false);
        private CompiledCode _code;
        private string _mode;
        private JObject _args;
        private object[] _parameters;
        private volatile bool _running;
        private int _runId;

        public bool IsRunning => _running;

        public JObject Result { get; private set; }

        public void Prepare(CompiledCode code, string mode, JObject args, object[] parameters)
        {
            _code = code;
            _mode = mode;
            _args = args ?? new JObject();
            _parameters = parameters ?? Array.Empty<object>();
            Result = null;
            _running = true;
            _runId++;
            _done.Reset();
        }

        /// <summary>
        /// Frees the slot when RaiseAndWait timed out before Revit ran (or after a hang).
        /// A late Execute for the abandoned run id is ignored.
        /// </summary>
        public void Abandon(string reason)
        {
            if (!_running) return;
            _runId++;
            _code?.Dispose();
            _code = null;
            Result = new JObject
            {
                ["success"] = false,
                ["mode"] = _mode,
                ["errorMessage"] = reason,
                ["error"] = new JObject { ["stage"] = "timeout", ["message"] = reason },
            };
            _running = false;
            _done.Set();
        }

        public bool WaitForCompletion(int timeoutMilliseconds = 60000) => _done.WaitOne(timeoutMilliseconds);

        public void Execute(UIApplication app)
        {
            var runId = _runId;
            var watch = Stopwatch.StartNew();
            var logs = new List<string>();
            var warnings = new List<string>();
            var errors = new List<string>();
            var result = new JObject { ["mode"] = _mode };
            var code = _code;

            try
            {
                if (runId != _runId || code == null)
                    return;

                var uidoc = app.ActiveUIDocument;
                var doc = uidoc?.Document ?? throw new InvalidOperationException("No document is open in Revit.");

                Action<object> print = o =>
                {
                    if (logs.Count >= MaxLogLines) return;
                    var line = ResultJson.Describe(o);
                    logs.Add(line.Length > MaxLogChars ? line.Substring(0, MaxLogChars) + "…" : line);
                };
                object[] arguments = { app, uidoc, doc, _parameters, _args, print };
                Func<JToken> run = () => ResultJson.ToToken(code.Invoke(arguments));

                result["result"] = _mode == "read"
                    ? run()
                    : RunInTransaction(app, doc, run, warnings, errors, result);
                result["success"] = true;
            }
            catch (Exception ex)
            {
                var message = Describe(ex);
                result["success"] = false;
                result["errorMessage"] = message;
                result["error"] = new JObject
                {
                    ["stage"] = "runtime",
                    ["type"] = ex.GetType().Name,
                    ["message"] = message,
                    ["line"] = CodeCompiler.RuntimeLine(ex),
                };
            }
            finally
            {
                if (runId == _runId)
                {
                    result["logs"] = new JArray(logs);
                    if (warnings.Count > 0) result["warnings"] = new JArray(warnings.Take(MaxMessages));
                    if (errors.Count > 0) result["revitErrors"] = new JArray(errors.Take(MaxMessages));
                    result["durationMs"] = watch.ElapsedMilliseconds;

                    code?.Dispose();
                    if (ReferenceEquals(_code, code)) _code = null;
                    Result = result;
                    _running = false;
                    _done.Set();
                }
            }
        }

        private JToken RunInTransaction(UIApplication app, Document doc, Func<JToken> run,
            List<string> warnings, List<string> errors, JObject result)
        {
            var preview = _mode == "preview";
            var changes = new ChangeCollector(doc);
            var group = preview ? new TransactionGroup(doc, "AI code (preview)") : null;

            try
            {
                group?.Start();
                using (var transaction = new Transaction(doc, "AI code"))
                {
                    var options = transaction.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(new FailureCollector(warnings, errors));
                    options.SetClearAfterRollback(true);
                    transaction.SetFailureHandlingOptions(options);

                    transaction.Start();
                    JToken value;
                    try
                    {
                        value = run();
                    }
                    catch
                    {
                        if (transaction.GetStatus() == TransactionStatus.Started) transaction.RollBack();
                        throw;
                    }

                    app.Application.DocumentChanged += changes.OnChanged;
                    TransactionStatus status;
                    try
                    {
                        status = transaction.Commit();
                    }
                    finally
                    {
                        app.Application.DocumentChanged -= changes.OnChanged;
                    }

                    if (status != TransactionStatus.Committed)
                    {
                        throw new InvalidOperationException(
                            $"Revit did not accept the change ({status})." +
                            (errors.Count > 0 ? " " + string.Join("; ", errors.Take(5)) : string.Empty));
                    }

                    result["changes"] = changes.ToJson();
                    if (preview) result["rolledBack"] = true;
                    return value;
                }
            }
            finally
            {
                if (group != null)
                {
                    if (group.GetStatus() == TransactionStatus.Started) group.RollBack();
                    group.Dispose();
                }
            }
        }

        private static string Describe(Exception ex)
        {
            if (ex is Autodesk.Revit.Exceptions.ModificationOutsideTransactionException)
                return "The code changed the model in read mode. Run it again with mode \"preview\" or \"write\".";
            if (ex is Autodesk.Revit.Exceptions.InvalidOperationException && ex.Message.Contains("Transaction"))
                return ex.Message + " In preview/write mode the host already opened a transaction; do not start your own.";
            return ex.Message;
        }

        public string GetName() => "Execute AI code";

        private sealed class FailureCollector : IFailuresPreprocessor
        {
            private readonly List<string> _warnings;
            private readonly List<string> _errors;

            public FailureCollector(List<string> warnings, List<string> errors)
            {
                _warnings = warnings;
                _errors = errors;
            }

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                var hasError = false;
                foreach (var failure in accessor.GetFailureMessages())
                {
                    var text = failure.GetDescriptionText();
                    if (failure.GetSeverity() == FailureSeverity.Warning)
                    {
                        _warnings.Add(text);
                        accessor.DeleteWarning(failure);
                    }
                    else
                    {
                        _errors.Add(text);
                        hasError = true;
                    }
                }
                return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        private sealed class ChangeCollector
        {
            private readonly Document _doc;
            private readonly HashSet<long> _added = new HashSet<long>();
            private readonly HashSet<long> _modified = new HashSet<long>();
            private readonly HashSet<long> _deleted = new HashSet<long>();

            public ChangeCollector(Document doc)
            {
                _doc = doc;
            }

            public void OnChanged(object sender, DocumentChangedEventArgs e)
            {
                if (!e.GetDocument().Equals(_doc)) return;
                foreach (var id in e.GetAddedElementIds()) _added.Add(id.GetValue());
                foreach (var id in e.GetModifiedElementIds()) _modified.Add(id.GetValue());
                foreach (var id in e.GetDeletedElementIds()) _deleted.Add(id.GetValue());
            }

            public JObject ToJson() => new JObject
            {
                ["added"] = Ids(_added),
                ["modified"] = Ids(_modified),
                ["deleted"] = Ids(_deleted),
            };

            private static JObject Ids(HashSet<long> ids) => new JObject
            {
                ["count"] = ids.Count,
                ["ids"] = new JArray(ids.Take(MaxReportedIds)),
            };
        }
    }
}
