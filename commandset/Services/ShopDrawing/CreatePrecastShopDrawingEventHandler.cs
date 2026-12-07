using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Utils;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// create_precast_shop_drawing — assembly-bound clone from a finished family template sheet.
    /// </summary>
    public class CreatePrecastShopDrawingEventHandler : IExternalEventHandler, IWaitableExternalEventHandler
    {
        private readonly ManualResetEvent _resetEvent = new ManualResetEvent(false);

        public string PanelMark { get; private set; }
        public string TemplateSheet { get; private set; }
        public string SheetNumber { get; private set; }
        public bool DryRun { get; private set; }
        /// <summary>Optional: pin a specific AssemblyInstance when multiple share the same mark.</summary>
        public long? AssemblyId { get; private set; }

        public object Result { get; private set; }
        public Exception Error { get; private set; }

        public void SetParameters(string panelMark, string templateSheet, string sheetNumber, bool dryRun, long? assemblyId = null)
        {
            PanelMark = panelMark?.Trim();
            TemplateSheet = string.IsNullOrWhiteSpace(templateSheet) ? null : templateSheet.Trim();
            SheetNumber = string.IsNullOrWhiteSpace(sheetNumber) ? null : sheetNumber.Trim();
            DryRun = dryRun;
            AssemblyId = assemblyId;
            Error = null;
            Result = null;
            _resetEvent.Reset();
        }

        public bool WaitForCompletion(int timeoutMilliseconds = 120000)
        {
            return _resetEvent.WaitOne(timeoutMilliseconds);
        }

        public string GetName() => "Create precast shop drawing";

        public void Execute(UIApplication uiapp)
        {
            try
            {
                var uidoc = uiapp.ActiveUIDocument
                    ?? throw new InvalidOperationException("No document is open in Revit.");
                var doc = uidoc.Document;
                Result = Run(doc);
            }
            catch (Exception ex)
            {
                Error = ex;
                Result = new
                {
                    success = false,
                    errorMessage = ex.Message
                };
            }
            finally
            {
                _resetEvent.Set();
            }
        }

        private object Run(Document doc)
        {
            if (string.IsNullOrWhiteSpace(PanelMark) && !AssemblyId.HasValue)
                throw new ArgumentException("Missing required parameter: panelMark (or assemblyId)");

            var assembly = ResolveAssembly(doc)
                ?? throw new InvalidOperationException(
                    AssemblyId.HasValue
                        ? $"Assembly not found for assemblyId '{AssemblyId.Value}'."
                        : $"Assembly not found for panelMark '{PanelMark}'.");

            var outputNumber = SheetNumber ?? PanelMark;
            var pick = PickTemplate(doc, assembly, TemplateSheet);
            var refSheet = pick.Sheet;
            var familyId = pick.FamilyId;

            var tb = new FilteredElementCollector(doc, refSheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType()
                .FirstElement() as FamilyInstance
                ?? throw new InvalidOperationException($"No title block on template sheet '{refSheet.SheetNumber}'.");

            var planDimCount = CountPlanDims(doc, refSheet);

            if (DryRun)
            {
                return new
                {
                    success = true,
                    dryRun = true,
                    panelMark = PanelMark,
                    assemblyId = assembly.Id.GetIntValue(),
                    assemblyName = assembly.Name,
                    sheetNumber = outputNumber,
                    templateUsed = refSheet.SheetNumber,
                    familyId,
                    planDimsOnTemplate = planDimCount,
                    titleBlockTypeId = tb.GetTypeId().GetIntValue(),
                    viewportCount = new FilteredElementCollector(doc, refSheet.Id).OfClass(typeof(Viewport)).GetElementCount(),
                    scheduleCount = new FilteredElementCollector(doc, refSheet.Id)
                        .OfClass(typeof(ScheduleSheetInstance))
                        .Cast<ScheduleSheetInstance>()
                        .Count(s => !s.IsTitleblockRevisionSchedule)
                };
            }

            object payload;
            using (var tx = new Transaction(doc, "Create precast shop drawing"))
            {
                tx.Start();
                payload = CloneSheet(doc, assembly, refSheet, tb, outputNumber, familyId);
                tx.Commit();
            }

            return payload;
        }

        private AssemblyInstance ResolveAssembly(Document doc)
        {
            if (AssemblyId.HasValue)
            {
                var el = doc.GetElement(new ElementId(AssemblyId.Value)) as AssemblyInstance;
                if (el == null) return null;
                if (!string.IsNullOrWhiteSpace(PanelMark)
                    && !string.Equals(el.Name, PanelMark, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(el.AssemblyTypeName, PanelMark, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"assemblyId {AssemblyId.Value} is '{el.Name}' but panelMark was '{PanelMark}'.");
                }
                if (string.IsNullOrWhiteSpace(PanelMark))
                    PanelMark = el.Name;
                return el;
            }
            return FindAssembly(doc, PanelMark);
        }

        private static AssemblyInstance FindAssembly(Document doc, string mark)
        {
            foreach (var a in new FilteredElementCollector(doc).OfClass(typeof(AssemblyInstance)).Cast<AssemblyInstance>())
            {
                if (string.Equals(a.Name, mark, StringComparison.OrdinalIgnoreCase))
                    return a;
                try
                {
                    var typeName = (doc.GetElement(a.GetTypeId()) as ElementType)?.Name;
                    if (string.Equals(typeName, mark, StringComparison.OrdinalIgnoreCase))
                        return a;
                }
                catch { /* ignore */ }
            }
            return null;
        }

        private sealed class TemplatePick
        {
            public ViewSheet Sheet { get; set; }
            public string FamilyId { get; set; }
        }

        private TemplatePick PickTemplate(Document doc, AssemblyInstance targetAssembly, string forcedSheet)
        {
            var sheets = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => !s.IsTemplate)
                .ToList();

            if (!string.IsNullOrWhiteSpace(forcedSheet))
            {
                var forced = sheets.FirstOrDefault(s =>
                    string.Equals(s.SheetNumber, forcedSheet, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"templateSheet '{forcedSheet}' not found.");
                if (forced.AssociatedAssemblyInstanceId == ElementId.InvalidElementId)
                    throw new InvalidOperationException($"templateSheet '{forcedSheet}' is not an assembly sheet.");
                EnsureTitleBlock(doc, forced);
                var fam = ShopDrawingFamilyCatalog.FindFamilyContainingSheet(forced.SheetNumber);
                return new TemplatePick
                {
                    Sheet = forced,
                    FamilyId = (string)fam?["id"] ?? InferFamilyId(doc, forced)
                };
            }

            // Prefer the panel's own finished sheet if it has PLAN dims.
            var own = sheets.FirstOrDefault(s =>
                string.Equals(s.SheetNumber, PanelMark, StringComparison.OrdinalIgnoreCase)
                && s.AssociatedAssemblyInstanceId == targetAssembly.Id);
            if (own != null && CountPlanDims(doc, own) > 0)
            {
                var famOwn = ShopDrawingFamilyCatalog.FindFamilyContainingSheet(own.SheetNumber)
                             ?? ShopDrawingFamilyCatalog.FindFamilyBySignature(BuildNormalizedSignature(doc, own));
                return new TemplatePick
                {
                    Sheet = own,
                    FamilyId = (string)famOwn?["id"] ?? InferFamilyId(doc, own)
                };
            }

            var token = ShopDrawingFamilyCatalog.MarkToken(PanelMark);
            var candidates = sheets
                .Where(s => s.AssociatedAssemblyInstanceId != ElementId.InvalidElementId)
                .Where(s => s.SheetNumber != null && s.SheetNumber.StartsWith("226", StringComparison.OrdinalIgnoreCase))
                .Select(s =>
                {
                    var sig = BuildNormalizedSignature(doc, s);
                    var fam = ShopDrawingFamilyCatalog.FindFamilyBySignature(sig)
                              ?? ShopDrawingFamilyCatalog.FindFamilyContainingSheet(s.SheetNumber);
                    var planDims = CountPlanDims(doc, s);
                    var score = 0;
                    if (planDims > 0) score += 100 + Math.Min(planDims, 30);
                    if (fam != null) score += 50;
                    if (!string.IsNullOrEmpty(token)
                        && s.SheetNumber.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                        score += 40;
                    // Prefer samples listed in catalog
                    if (fam?["basedOnSheets"] is JArray samples
                        && samples.Any(x => string.Equals((string)x, s.SheetNumber, StringComparison.OrdinalIgnoreCase)))
                        score += 25;
                    return new { Sheet = s, Family = fam, Score = score, Sig = sig, PlanDims = planDims };
                })
                .Where(x => x.Score > 0 && x.PlanDims > 0)
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Sheet.SheetNumber, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Also try catalog basedOnSheets in order for matching token families
            foreach (var fam in ShopDrawingFamilyCatalog.Families.OfType<JObject>())
            {
                var samples = (fam["basedOnSheets"] as JArray)?.Values<string>().ToList() ?? new List<string>();
                if (samples.Count == 0) continue;
                var tokenHit = samples.Any(s =>
                    !string.IsNullOrEmpty(token) && s.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!tokenHit && !string.IsNullOrEmpty(token)) continue;
                foreach (var sample in samples)
                {
                    var sh = sheets.FirstOrDefault(s =>
                        string.Equals(s.SheetNumber, sample, StringComparison.OrdinalIgnoreCase));
                    if (sh == null || CountPlanDims(doc, sh) <= 0) continue;
                    return new TemplatePick { Sheet = sh, FamilyId = (string)fam["id"] };
                }
            }

            var best = candidates.FirstOrDefault()
                ?? throw new InvalidOperationException(
                    $"No suitable template sheet found for panelMark '{PanelMark}'. Pass templateSheet explicitly.");

            return new TemplatePick
            {
                Sheet = best.Sheet,
                FamilyId = (string)best.Family?["id"] ?? InferFamilyId(doc, best.Sheet)
            };
        }

        private static void EnsureTitleBlock(Document doc, ViewSheet sheet)
        {
            var tb = new FilteredElementCollector(doc, sheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType()
                .FirstElement();
            if (tb == null)
                throw new InvalidOperationException($"Sheet '{sheet.SheetNumber}' has no title block.");
        }

        private static string InferFamilyId(Document doc, ViewSheet sheet)
        {
            var sig = BuildNormalizedSignature(doc, sheet);
            return ShopDrawingFamilyCatalog.FindFamilyBySignature(sig)?["id"]?.ToString() ?? "unknown";
        }

        private static int CountPlanDims(Document doc, ViewSheet sheet)
        {
            foreach (var vp in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                var v = doc.GetElement(vp.ViewId) as View;
                if (v == null) continue;
                if (!ClassifyRole(v).Equals("PLAN", StringComparison.OrdinalIgnoreCase)) continue;
                return new FilteredElementCollector(doc, v.Id).OfClass(typeof(Dimension)).GetElementCount();
            }
            return 0;
        }

        private static string ClassifyRole(View v)
        {
            if (v.ViewType == ViewType.Legend) return "LEGEND";
            var n = (v.Name ?? "").Trim().ToUpperInvariant();
            if (n.Contains("PLAN")) return "PLAN";
            if (n.Contains("REO") || n.Contains("REINFORC")) return "REO";
            if (n.Contains("RECESS")) return "RECESS";
            if (n == "A" || n.StartsWith("A ") || n.StartsWith("A-") || n.Contains("SECTION A")) return "SECTION_A";
            if (n == "B" || n.StartsWith("B ") || n.StartsWith("B-") || n.Contains("SECTION B")) return "SECTION_B";
            if (n == "C" || n.StartsWith("C ") || n.StartsWith("C-") || n.Contains("SECTION C")) return "SECTION_C";
            if (n == "D" || n.StartsWith("D ") || n.StartsWith("D-") || n.Contains("SECTION D")) return "SECTION_D";
            if (n == "E" || n.StartsWith("E ") || n.StartsWith("E-") || n.Contains("SECTION E")) return "SECTION_E";
            if (n == "F" || n.StartsWith("F ") || n.StartsWith("F-") || n.Contains("SECTION F")) return "SECTION_F";
            if (n.Contains("SECTION")) return "SECTION";
            if (n.Contains("LEGEND")) return "LEGEND";
            return "OTHER";
        }

        private static string NormalizeScheduleRole(string name)
        {
            var n = (name ?? "").ToUpperInvariant();
            if (n.Contains("CAST-IN") || n.Contains("CAST IN")) return "SCH:COMPONENT_LIST_CAST_IN";
            if (n.Contains("ON-SITE") || n.Contains("ON SITE")) return "SCH:COMPONENT_LIST_ON_SITE";
            if (n.Contains("WALL SCHEDULE") || n.Contains("PANEL")) return "SCH:PANEL_PARAMS";
            return "SCH:OTHER";
        }

        private static string BuildNormalizedSignature(Document doc, ViewSheet sheet)
        {
            var roles = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var vp in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                var v = doc.GetElement(vp.ViewId) as View;
                if (v == null) continue;
                var role = ClassifyRole(v);
                if (role == "LEGEND") roles.Add("LEGEND");
                else roles.Add(role);
            }
            foreach (var ssi in new FilteredElementCollector(doc, sheet.Id)
                .OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                .Where(s => !s.IsTitleblockRevisionSchedule))
            {
                roles.Add(NormalizeScheduleRole(ssi.Name));
            }
            return string.Join(" | ", roles);
        }

        private object CloneSheet(
            Document doc,
            AssemblyInstance targetAssembly,
            ViewSheet refSheet,
            FamilyInstance tb,
            string outputNumber,
            string familyId)
        {
            // Remove previous output sheet + orphaned Copy views
            var old = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                .FirstOrDefault(s => string.Equals(s.SheetNumber, outputNumber, StringComparison.OrdinalIgnoreCase));
            if (old != null)
            {
                var oldViewIds = new FilteredElementCollector(doc, old.Id).OfClass(typeof(Viewport)).Cast<Viewport>()
                    .Select(vp => vp.ViewId).ToList();
                doc.Delete(old.Id);
                foreach (var id in oldViewIds)
                {
                    var v = doc.GetElement(id) as View;
                    if (v == null || v.ViewType == ViewType.Legend) continue;
                    if (v.Name != null && v.Name.IndexOf("Copy", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        try { doc.Delete(id); } catch { /* ignore */ }
                    }
                }
            }

            var testSheet = AssemblyViewUtils.CreateSheet(doc, targetAssembly.Id, tb.GetTypeId());
            testSheet.SheetNumber = outputNumber;
            testSheet.Name = string.IsNullOrWhiteSpace(refSheet.Name) ? "PRECAST SHOP DRAWING" : refSheet.Name;

            CopyParam(refSheet, testSheet, BuiltInParameter.SHEET_DRAWN_BY);
            CopyParam(refSheet, testSheet, BuiltInParameter.SHEET_CHECKED_BY);
            CopyParam(refSheet, testSheet, BuiltInParameter.SHEET_ISSUE_DATE);
            CopyParam(refSheet, testSheet, BuiltInParameter.SHEET_SCALE);
            CopyParamByName(refSheet, testSheet, "Drawn By");
            CopyParamByName(refSheet, testSheet, "Sheet Issue Date");

            var sameAssembly = refSheet.AssociatedAssemblyInstanceId == targetAssembly.Id;
            var targetViewsByRole = IndexAssemblyViews(doc, targetAssembly.Id);

            var placed = new List<object>();
            var dimSummary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var vp in new FilteredElementCollector(doc, refSheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                var src = doc.GetElement(vp.ViewId) as View;
                if (src == null) continue;
                var center = vp.GetBoxCenter();
                var role = ClassifyRole(src);

                ElementId viewId;
                string sourceMode;
                if (src.ViewType == ViewType.Legend)
                {
                    viewId = src.Id;
                    sourceMode = "legend-reuse";
                }
                else if (sameAssembly)
                {
                    viewId = DupDetail(doc, src);
                    sourceMode = "dup-detail";
                }
                else if (targetViewsByRole.TryGetValue(role, out var targetView))
                {
                    viewId = targetView.Id;
                    sourceMode = "target-assembly-view";
                    targetViewsByRole.Remove(role); // one-to-one
                }
                else
                {
                    // Fallback: still duplicate detailing so layout is complete; geometry may be template's.
                    viewId = DupDetail(doc, src);
                    sourceMode = "dup-detail-fallback";
                }

                var created = Viewport.Create(doc, testSheet.Id, viewId, center);
                doc.Regenerate();
                var got = created.GetBoxCenter();
                var delta = center - got;
                if (delta.GetLength() > 1e-9)
                {
                    ElementTransformUtils.MoveElement(doc, created.Id, delta);
                    doc.Regenerate();
                }

                var viewEl = doc.GetElement(viewId) as View;
                var dims = viewEl != null
                    ? new FilteredElementCollector(doc, viewId).OfClass(typeof(Dimension)).GetElementCount()
                    : 0;
                dimSummary[role] = dims;

                var c = created.GetBoxCenter();
                var o = created.GetBoxOutline();
                placed.Add(new
                {
                    name = viewEl?.Name,
                    source = src.Name,
                    role,
                    sourceMode,
                    dims,
                    centerErrMm = new
                    {
                        x = Math.Round((c.X - center.X) * 304.8, 1),
                        y = Math.Round((c.Y - center.Y) * 304.8, 1)
                    },
                    outlineMm = new
                    {
                        w = Math.Round((o.MaximumPoint.X - o.MinimumPoint.X) * 304.8, 1),
                        h = Math.Round((o.MaximumPoint.Y - o.MinimumPoint.Y) * 304.8, 1)
                    }
                });
            }

            foreach (var ssi in new FilteredElementCollector(doc, refSheet.Id)
                .OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                .Where(s => !s.IsTitleblockRevisionSchedule))
            {
                ScheduleSheetInstance.Create(doc, testSheet.Id, ssi.ScheduleId, ssi.Point);
            }

            doc.Regenerate();

            var schedules = new FilteredElementCollector(doc, testSheet.Id)
                .OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                .Where(s => !s.IsTitleblockRevisionSchedule)
                .Select(s => new
                {
                    name = s.Name,
                    x = Math.Round(s.Point.X * 304.8, 1),
                    y = Math.Round(s.Point.Y * 304.8, 1)
                })
                .ToList();

            // Phase 2 slice: generative PLAN AS CAST dims from portable KB
            var kbDims = ApplyPlanAsCastDims.Apply(doc, testSheet, PanelMark);
            if (!string.IsNullOrEmpty(kbDims.ViewName))
                dimSummary[kbDims.ViewName] = new FilteredElementCollector(doc, new ElementId(kbDims.ViewId))
                    .OfClass(typeof(Dimension)).GetElementCount();
            foreach (var ev in kbDims.EmbedViews)
                dimSummary[ev.View] = new FilteredElementCollector(doc, new ElementId(ev.ViewId))
                    .OfClass(typeof(Dimension)).GetElementCount();

            return new
            {
                success = true,
                dryRun = false,
                panelMark = PanelMark,
                sheetNumber = testSheet.SheetNumber,
                sheetName = testSheet.Name,
                sheetId = testSheet.Id.GetIntValue(),
                assemblyId = targetAssembly.Id.GetIntValue(),
                assemblyName = targetAssembly.Name,
                templateUsed = refSheet.SheetNumber,
                familyId,
                sameAssembly,
                drawnBy = testSheet.get_Parameter(BuiltInParameter.SHEET_DRAWN_BY)?.AsString(),
                placed,
                schedules,
                dimSummary,
                kbVersion = kbDims.KbVersion,
                kbFamilyId = kbDims.FamilyId,
                kbDim = new
                {
                    view = kbDims.ViewName,
                    resolveMode = kbDims.ResolveMode,
                    deleted = kbDims.Deleted,
                    created = kbDims.Created,
                    appliedSlots = kbDims.AppliedSlots,
                    failedSlots = kbDims.FailedSlots,
                    neighbors = kbDims.Neighbors,
                    message = kbDims.Message,
                    embedDims = kbDims.EmbedViews.Select(v => new
                    {
                        view = v.View,
                        created = v.Created.Select(c => new { c.Label, cls = c.Class, c.Side, c.Style, texts = string.Join(" | ", c.Texts) }),
                        skipped = v.Skipped,
                        failed = v.Failed
                    })
                }
            };
        }

        private static Dictionary<string, View> IndexAssemblyViews(Document doc, ElementId assemblyId)
        {
            var map = new Dictionary<string, View>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
            {
                if (v.IsTemplate) continue;
                try
                {
                    if (v.AssociatedAssemblyInstanceId != assemblyId) continue;
                }
                catch
                {
                    continue;
                }
                var role = ClassifyRole(v);
                if (role == "OTHER" || role == "LEGEND") continue;
                if (!map.ContainsKey(role))
                    map[role] = v;
            }
            return map;
        }

        private static ElementId DupDetail(Document doc, View src)
        {
            var id = src.Duplicate(ViewDuplicateOption.WithDetailing);
            var dst = (View)doc.GetElement(id);
            try
            {
                if (src.CropBoxActive)
                {
                    dst.CropBoxActive = true;
                    dst.CropBox = src.CropBox;
                    try { dst.CropBoxVisible = src.CropBoxVisible; } catch { /* ignore */ }
                }
            }
            catch { /* ignore crop */ }
            try { dst.Scale = src.Scale; } catch { /* ignore */ }
            try { dst.DetailLevel = src.DetailLevel; } catch { /* ignore */ }
            return id;
        }

        private static void CopyParam(Element src, Element dst, BuiltInParameter bip)
        {
            var sp = src.get_Parameter(bip);
            var dp = dst.get_Parameter(bip);
            if (sp == null || dp == null || dp.IsReadOnly) return;
            try
            {
                if (sp.StorageType == StorageType.String) dp.Set(sp.AsString() ?? "");
                else if (sp.StorageType == StorageType.Integer) dp.Set(sp.AsInteger());
            }
            catch { /* ignore */ }
        }

        private static void CopyParamByName(Element src, Element dst, string name)
        {
            Parameter sp = null, dp = null;
            foreach (Parameter p in src.Parameters)
                if (p?.Definition?.Name == name) { sp = p; break; }
            foreach (Parameter p in dst.Parameters)
                if (p?.Definition?.Name == name) { dp = p; break; }
            if (sp == null || dp == null || dp.IsReadOnly) return;
            try
            {
                if (sp.StorageType == StorageType.String) dp.Set(sp.AsString() ?? "");
                else if (sp.StorageType == StorageType.Integer) dp.Set(sp.AsInteger());
            }
            catch { /* ignore */ }
        }
    }
}
