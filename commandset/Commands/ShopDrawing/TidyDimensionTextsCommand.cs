using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Services.ShopDrawing;
using RevitMCPSDK.API.Base;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Commands.ShopDrawing
{
    /// <summary>
    /// MCP tool: tidy_dimension_texts — re-lay overlapping dimension numbers on a view (generated or hand-placed):
    /// end numbers slide out past the witness, interior short numbers lift to the next level with a leader.
    /// </summary>
    public class TidyDimensionTextsCommand : ExternalEventCommandBase
    {
        private TidyDimensionTextsEventHandler _handler => (TidyDimensionTextsEventHandler)Handler;
        public override string CommandName => "tidy_dimension_texts";
        public TidyDimensionTextsCommand(UIApplication uiApp) : base(new TidyDimensionTextsEventHandler(), uiApp) { }

        public override object Execute(JObject parameters, string requestId)
        {
            long? viewId = null;
            var tok = parameters?["viewId"];
            if (tok != null && tok.Type != JTokenType.Null && long.TryParse(tok.ToString(), out var parsed)) viewId = parsed;
            var reset = parameters?.Value<bool?>("reset") ?? true;
            var staggerMm = parameters?.Value<double?>("textStaggerMm");
            _handler.SetParameters(viewId, reset, staggerMm);
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("tidy_dimension_texts timed out. Close Revit dialogs and retry.");
            if (_handler.Error != null) throw new Exception(_handler.Error.Message, _handler.Error);
            return _handler.Result ?? throw new InvalidOperationException("Revit returned no result for tidy_dimension_texts.");
        }
    }

    public class TidyDimensionTextsEventHandler : IExternalEventHandler, IWaitableExternalEventHandler
    {
        private readonly ManualResetEvent _resetEvent = new ManualResetEvent(false);
        public long? ViewId { get; private set; }
        public bool Reset { get; private set; }
        public double? StaggerMm { get; private set; }
        public object Result { get; private set; }
        public Exception Error { get; private set; }

        public void SetParameters(long? viewId, bool reset, double? staggerMm) { ViewId = viewId; Reset = reset; StaggerMm = staggerMm; Result = null; Error = null; _resetEvent.Reset(); }
        public bool WaitForCompletion(int timeoutMilliseconds = 60000) => _resetEvent.WaitOne(timeoutMilliseconds);
        public string GetName() => "Tidy dimension texts";

        public void Execute(UIApplication uiapp)
        {
            try
            {
                var uidoc = uiapp.ActiveUIDocument ?? throw new InvalidOperationException("No document is open in Revit.");
                var doc = uidoc.Document;
                var view = ViewId.HasValue ? doc.GetElement(new ElementId(ViewId.Value)) as View : uidoc.ActiveView;
                if (view == null) throw new InvalidOperationException("View not found.");
                var rules = EmbedDimPlanner.Rules.Load(ShopDrawingKbStore.TryLoadActive());
                if (StaggerMm.HasValue) rules.TextStaggerMm = StaggerMm.Value;
                // panel centre: the assembly's wall if any, else the view's crop / bbox centre
                XYZ centre = null; BoundingBoxXYZ box = null;
                var asmId = view.AssociatedAssemblyInstanceId;
                if (asmId != null && asmId != ElementId.InvalidElementId && doc.GetElement(asmId) is AssemblyInstance asm)
                {
                    foreach (var id in asm.GetMemberIds()) { if (doc.GetElement(id) is Wall w) { var bb = w.get_BoundingBox(null); if (bb != null) { centre = (bb.Min + bb.Max) * 0.5; box = bb; break; } } }
                }
                if (centre == null) { var vb = view.get_BoundingBox(null) ?? view.CropBox; centre = vb == null ? XYZ.Zero : (vb.Min + vb.Max) * 0.5; }
                int changed;
                using (var t = new Transaction(doc, "Tidy dimension texts"))
                {
                    t.Start();
                    changed = EmbedDimPlanner.TidyTexts(doc, view, centre, rules, Reset, null, box);
                    t.Commit();
                }
                Result = new { success = true, view = view.Name, viewId = (int)view.Id.Value, changed, textStaggerMm = rules.TextStaggerMm };
            }
            catch (Exception ex) { Error = ex; Result = new { success = false, errorMessage = ex.Message }; }
            finally { _resetEvent.Set(); }
        }
    }
}
