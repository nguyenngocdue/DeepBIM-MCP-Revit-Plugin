using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// dimension_panel_view — run EmbedDimPlanner on one assembly view (default: the active view) inside its own transaction.
    /// </summary>
    public class DimensionPanelViewEventHandler : IExternalEventHandler, IWaitableExternalEventHandler
    {
        private readonly ManualResetEvent _resetEvent = new ManualResetEvent(false);

        public long? ViewId { get; private set; }
        public bool Wipe { get; private set; }
        public string RoleName { get; private set; }
        public object Result { get; private set; }
        public Exception Error { get; private set; }

        public void SetParameters(long? viewId, bool wipe, string roleName)
        {
            ViewId = viewId;
            Wipe = wipe;
            RoleName = string.IsNullOrWhiteSpace(roleName) ? null : roleName.Trim();
            Result = null;
            Error = null;
            _resetEvent.Reset();
        }

        public bool WaitForCompletion(int timeoutMilliseconds = 120000) => _resetEvent.WaitOne(timeoutMilliseconds);

        public string GetName() => "Dimension panel view";

        public void Execute(UIApplication uiapp)
        {
            try
            {
                var uidoc = uiapp.ActiveUIDocument ?? throw new InvalidOperationException("No document is open in Revit.");
                Result = Run(uidoc.Document, uidoc);
            }
            catch (Exception ex)
            {
                Error = ex;
                Result = new { success = false, errorMessage = ex.Message };
            }
            finally
            {
                _resetEvent.Set();
            }
        }

        private object Run(Document doc, UIDocument uidoc)
        {
            var view = ViewId.HasValue ? doc.GetElement(new ElementId(ViewId.Value)) as View : uidoc.ActiveView;
            if (view == null) throw new InvalidOperationException("View not found.");
            if (view.IsTemplate || view.ViewType == ViewType.Schedule || view.ViewType == ViewType.DrawingSheet
                || view.ViewType == ViewType.Legend || view.ViewType == ViewType.ThreeD)
                throw new InvalidOperationException($"View '{view.Name}' ({view.ViewType}) cannot carry panel dimensions. Open a panel plan, section or detail view.");

            var asmId = view.AssociatedAssemblyInstanceId;
            if (asmId == null || asmId == ElementId.InvalidElementId)
                throw new InvalidOperationException($"View '{view.Name}' is not an assembly (panel) view.");
            var asm = doc.GetElement(asmId) as AssemblyInstance
                      ?? throw new InvalidOperationException("Assembly instance not found for this view.");

            Element host = null;
            double bestArea = 0;
            foreach (var id in asm.GetMemberIds())
            {
                var el = doc.GetElement(id);
                if (!(el is Wall) && el?.Category?.Id.Value != (long)BuiltInCategory.OST_Walls) continue;
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;
                var area = Math.Abs((bb.Max.X - bb.Min.X) * (bb.Max.Y - bb.Min.Y)) + Math.Abs((bb.Max.Z - bb.Min.Z) * (bb.Max.X - bb.Min.X));
                if (area > bestArea) { bestArea = area; host = el; }
            }
            if (host == null) throw new InvalidOperationException("No wall (panel body) in this assembly.");

            var kb = ShopDrawingKbStore.EnsureActive();
            var rules = EmbedDimPlanner.Rules.Load(kb);
            var allow = ShopDrawingKbStore.StyleAllowList(kb);
            var role = RoleName != null
                ? rules.ViewRoles.FirstOrDefault(r => string.Equals(r.Name, RoleName, StringComparison.OrdinalIgnoreCase))
                  ?? throw new ArgumentException($"Unknown role '{RoleName}'. Known: {string.Join(", ", rules.ViewRoles.Select(r => r.Name))}")
                : EmbedDimPlanner.RoleOf(rules, view.Name);
            if (role == null)
                throw new InvalidOperationException($"No dimension role matches view name '{view.Name}'. Pass role (e.g. PLAN) to force one.");

            int deleted = 0, tidied = 0;
            EmbedDimPlanner.ViewResult vr;
            using (var t = new Transaction(doc, "Dimension panel view"))
            {
                var fho = t.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new WarningSwallower());
                t.SetFailureHandlingOptions(fho);
                t.Start();
                if (Wipe)
                {
                    foreach (var id in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).ToElementIds().ToList())
                    {
                        try { doc.Delete(id); deleted++; } catch { }
                    }
                }
                vr = EmbedDimPlanner.ApplyToView(doc, view, asm, host, rules, name => ApplyPlanAsCastDims.EnsureCutType(doc, name, allow) ?? ApplyPlanAsCastDims.FindDimType(doc, name, allow), role);
                var hb = host.get_BoundingBox(null);
                tidied = hb == null ? 0 : EmbedDimPlanner.TidyTexts(doc, view, (hb.Min + hb.Max) * 0.5, rules, reset: true, panelBox: hb);   // from default positions: never stack a second shift on dims already laid out
                if (t.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit rolled the dimensions back (invalid references). Nothing was changed.");
            }

            return new
            {
                success = vr.Failed.Count == 0,
                view = view.Name,
                viewId = (int)view.Id.Value,
                assembly = asm.Name,
                role = role.Name,
                kbVersion = kb?.Version,
                deleted,
                tidied,
                created = vr.Created.Count,
                dims = vr.Created.Select(c => new { c.Label, cls = c.Class, c.Side, c.Style, texts = string.Join(" | ", c.Texts), c.DimId }),
                skipped = vr.Skipped,
                failed = vr.Failed,
                dimCount = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).GetElementCount()
            };
        }

        private sealed class WarningSwallower : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
            {
                foreach (var f in a.GetFailureMessages())
                {
                    if (f.GetSeverity() == FailureSeverity.Warning) a.DeleteWarning(f);
                    else return FailureProcessingResult.ProceedWithRollBack;
                }
                return FailureProcessingResult.Continue;
            }
        }
    }
}
