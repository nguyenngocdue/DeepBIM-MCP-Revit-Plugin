using System.Diagnostics;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPSDK.API.Base;

namespace RevitMCPCommandSet.Commands.ExecuteDynamicCode
{
    /// <summary>
    /// send_code_to_revit: compile a C# method body and run it in Revit.
    /// Params: code (required), mode (check | read | preview | write, default write),
    /// args (JSON object), usings (string[]), parameters (legacy array), timeoutMs.
    /// </summary>
    public class ExecuteCodeCommand : ExternalEventCommandBase
    {
        private const int MaxCodeLength = 200_000;
        private const int DefaultTimeoutMs = 60_000;
        private const int MinTimeoutMs = 1_000;
        private const int MaxTimeoutMs = 100_000;
        private static readonly string[] Modes = { "check", "read", "preview", "write" };

        private readonly object _gate = new object();

        private ExecuteCodeEventHandler _handler => (ExecuteCodeEventHandler)Handler;

        public override string CommandName => "send_code_to_revit";

        public ExecuteCodeCommand(UIApplication uiApp)
            : base(new ExecuteCodeEventHandler(), uiApp)
        {
        }

        public override object Execute(JObject parameters, string requestId)
        {
            var code = parameters.Value<string>("code");
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Missing required parameter: 'code'");
            if (code.Length > MaxCodeLength)
                throw new ArgumentException($"'code' is longer than {MaxCodeLength} characters");

            var mode = (parameters.Value<string>("mode") ?? "write").Trim().ToLowerInvariant();
            if (!Modes.Contains(mode))
                throw new ArgumentException("'mode' must be check, read, preview or write");

            var args = ParseArgs(parameters["args"]);
            var legacy = (parameters["parameters"] as JArray)?.ToObject<object[]>() ?? Array.Empty<object>();
            var usings = (parameters["usings"] as JArray)?.Values<string>().ToList() ?? new List<string>();
            var timeout = Math.Max(MinTimeoutMs, Math.Min(MaxTimeoutMs, parameters.Value<int?>("timeoutMs") ?? DefaultTimeoutMs));

            // Roslyn does not need the Revit API thread, so compile here and keep Revit free.
            var watch = Stopwatch.StartNew();
            CompiledCode compiled;
            try
            {
                compiled = CodeCompiler.Compile(code, usings);
            }
            catch (CompileException ex)
            {
                return new JObject
                {
                    ["success"] = false,
                    ["mode"] = mode,
                    ["errorMessage"] = ex.Message,
                    ["error"] = new JObject
                    {
                        ["stage"] = "compile",
                        ["message"] = ex.Message,
                        ["diagnostics"] = JArray.FromObject(ex.Diagnostics),
                    },
                    ["compileMs"] = watch.ElapsedMilliseconds,
                };
            }
            var compileMs = watch.ElapsedMilliseconds;

            if (mode == "check")
            {
                compiled.Dispose();
                return new JObject { ["success"] = true, ["mode"] = mode, ["compileMs"] = compileMs };
            }

            lock (_gate)
            {
                if (_handler.IsRunning)
                {
                    compiled.Dispose();
                    throw new InvalidOperationException("Revit is still running the previous code. Wait for it to finish, then retry.");
                }
                _handler.Prepare(compiled, mode, args, legacy);
            }

            if (!RaiseAndWaitForCompletion(timeout))
            {
                // ExternalEvent never ran (modal dialog) or the job hung past the deadline.
                // Free the slot so the next call is not blocked forever.
                lock (_gate)
                {
                    if (_handler.IsRunning)
                        _handler.Abandon($"Revit did not finish within {timeout} ms");
                }
                throw new TimeoutException(mode == "write"
                    ? $"Revit did not finish within {timeout} ms. The code may still be running and may still commit; check the model before retrying."
                    : $"Revit did not finish within {timeout} ms. Close any open Revit dialog or finish the running command, then retry.");
            }

            var result = _handler.Result;
            if (result == null)
                throw new InvalidOperationException("Revit returned no result for the code run.");
            result["compileMs"] = compileMs;
            return result;
        }

        private static JObject ParseArgs(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return new JObject();
            if (token is JObject obj) return obj;
            if (token.Type == JTokenType.String)
            {
                var text = token.Value<string>().Trim();
                if (text.Length == 0) return new JObject();
                if (JToken.Parse(text) is JObject parsed) return parsed;
            }
            throw new ArgumentException("'args' must be a JSON object");
        }
    }
}
