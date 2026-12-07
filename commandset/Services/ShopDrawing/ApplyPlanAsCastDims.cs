using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Nice3point.Revit.Extensions;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// Wipe bad PLAN / PLAN AS CAST dims and place overall dims from KB pattern (slice 1).
    /// </summary>
    public static class ApplyPlanAsCastDims
    {
        public sealed class Result
        {
            public string KbVersion { get; set; }
            public string FamilyId { get; set; }
            public string ResolveMode { get; set; }
            public string ViewName { get; set; }
            public int ViewId { get; set; }
            public int Deleted { get; set; }
            public int Created { get; set; }
            public List<string> AppliedSlots { get; set; } = new List<string>();
            public List<string> FailedSlots { get; set; } = new List<string>();
            public object Neighbors { get; set; }
            public string Message { get; set; }
            /// <summary>Embed chains (ferrule "N @ s", CP edge-to-edge, tube / lifter centre-to-centre) per view on the sheet.</summary>
            public List<EmbedDimPlanner.ViewResult> EmbedViews { get; set; } = new List<EmbedDimPlanner.ViewResult>();
            public int EmbedCreated => EmbedViews.Sum(v => v.Created.Count);
        }

        public static Result Apply(Document doc, ViewSheet sheet, string panelMark)
        {
            var kb = ShopDrawingKbStore.EnsureActive();
            var result = new Result
            {
                KbVersion = kb?.Version,
                Message = kb == null
                    ? "No active shop-drawing KB; skipped generative DIM."
                    : kb.SyncMessage
            };
            if (kb == null) return result;

            var assemblyId = sheet.AssociatedAssemblyInstanceId;
            var pattern = ShopDrawingKbStore.LoadPattern(kb, panelMark, doc, assemblyId);
            result.FamilyId = (string)pattern?["familyId"] ?? "default";
            result.ResolveMode = (string)pattern?["resolveMode"]
                                 ?? (result.FamilyId != null && result.FamilyId.StartsWith("token-", StringComparison.OrdinalIgnoreCase)
                                     ? "mark-token"
                                     : "default");
            if (pattern?["neighborSheets"] != null)
                result.Neighbors = pattern["neighborSheets"];
            if (pattern == null)
            {
                result.Message = "No dim pattern found for panel mark.";
                result.FailedSlots.Add("pattern");
                return result;
            }

            var planVp = FindPlanViewport(doc, sheet);
            if (planVp == null)
            {
                result.Message = "No PLAN / PLAN AS CAST viewport on sheet.";
                result.FailedSlots.Add("view");
                return result;
            }

            var view = doc.GetElement(planVp.ViewId) as View;
            if (view == null)
            {
                result.FailedSlots.Add("view");
                return result;
            }

            result.ViewName = view.Name;
            result.ViewId = (int)view.Id.Value;

            var allow = ShopDrawingKbStore.StyleAllowList(kb);
            var median = pattern["dimsPerViewMedian"]?.Value<double?>()
                         ?? kb.PlanRules?["dimsPerViewMedian"]?.Value<double?>()
                         ?? 16;

            var existing = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .ToList();

            var bad = existing.Where(d => IsBadDim(d, allow)).ToList();
            var wipeAll = existing.Count < median * 0.5 || bad.Count >= Math.Max(1, existing.Count / 2);
            var toDelete = wipeAll ? existing : bad;
            foreach (var d in toDelete)
            {
                try { doc.Delete(d.Id); result.Deleted++; }
                catch { /* ignore */ }
            }

            var host = FindPanelHost(doc, assemblyId);
            if (host == null)
            {
                result.Message = "No panel host element in assembly for references.";
                result.FailedSlots.Add("host");
                return result;
            }

            var slots = (pattern["slots"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            // The embed planner places overall / profile dims by project convention (TOP / LEFT); KB overall slots only as fallback.
            if (EmbedDimPlanner.Rules.Load(kb).OverallByPlanner) slots = new List<JObject>();
            foreach (var slot in slots)
            {
                var id = (string)slot["id"] ?? (string)slot["role"] ?? "?";
                var role = ((string)slot["role"] ?? "").ToUpperInvariant();
                if (role != "OVERALL_OR_LARGE")
                {
                    // Slice 1: only overall H/V; CHAIN/RL need richer anchors later.
                    continue;
                }

                try
                {
                    if (TryCreateOverall(doc, view, host, slot, allow))
                    {
                        result.Created++;
                        result.AppliedSlots.Add(id);
                    }
                    else
                    {
                        result.FailedSlots.Add(id);
                    }
                }
                catch (Exception ex)
                {
                    result.FailedSlots.Add(id + ":" + ex.Message);
                }
            }

            // Embed-aware chains on every assembly view placed on the sheet (plan, sections, details)
            ApplyEmbedChains(doc, sheet, assemblyId, host, kb, allow, result);

            result.Message =
                $"KB {kb.Version} {result.ResolveMode}/{result.FamilyId}: deleted={result.Deleted} created={result.Created} embedDims={result.EmbedCreated}"
                + (string.IsNullOrWhiteSpace(kb.SyncMessage) ? "" : " | " + kb.SyncMessage);
            return result;
        }

        private static void ApplyEmbedChains(
            Document doc,
            ViewSheet sheet,
            ElementId assemblyId,
            Element host,
            ShopDrawingKbStore.ActiveKb kb,
            HashSet<string> allow,
            Result result)
        {
            var asm = doc.GetElement(assemblyId) as AssemblyInstance;
            if (asm == null) return;
            var rules = EmbedDimPlanner.Rules.Load(kb);
            var seen = new HashSet<long>();
            foreach (var vp in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                var view = doc.GetElement(vp.ViewId) as View;
                if (view == null || view.IsTemplate || !seen.Add(view.Id.Value)) continue;
                if (view.ViewType == ViewType.Schedule || view.ViewType == ViewType.Legend
                    || view.ViewType == ViewType.DrawingSheet || view.ViewType == ViewType.ThreeD) continue;
                try
                {
                    if (view.AssociatedAssemblyInstanceId != assemblyId) continue;
                }
                catch { continue; }

                var role = EmbedDimPlanner.RoleOf(rules, view.Name);
                if (role == null) continue;   // e.g. legends: the project draws no generated dims there
                try
                {
                    var vr = EmbedDimPlanner.ApplyToView(doc, view, asm, host, rules, name => EnsureCutType(doc, name, allow) ?? FindDimType(doc, name, allow), role);
                    result.EmbedViews.Add(vr);
                    result.Created += vr.Created.Count;
                    foreach (var c in vr.Created) result.AppliedSlots.Add(view.Name + ":" + c.Label + " [" + string.Join(" | ", c.Texts) + "]");
                    foreach (var f in vr.Failed) result.FailedSlots.Add(view.Name + ":" + f);
                }
                catch (Exception ex)
                {
                    result.FailedSlots.Add(view.Name + ":embed:" + ex.Message);
                }
            }
        }

        private static Viewport FindPlanViewport(Document doc, ViewSheet sheet)
        {
            Viewport best = null;
            foreach (var vp in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                var v = doc.GetElement(vp.ViewId) as View;
                if (v?.Name == null) continue;
                var n = v.Name.ToUpperInvariant();
                if (!n.Contains("PLAN")) continue;
                if (n.Contains("AS CAST")) return vp;
                best ??= vp;
            }
            return best;
        }

        private static bool IsBadDim(Dimension d, HashSet<string> allow)
        {
            try
            {
                var style = d.DimensionType?.Name ?? "";
                if (string.IsNullOrWhiteSpace(style)) return true;
                if (allow.Contains(style)) return false;
                // Allow close variants containing SHOP / RL
                if (style.IndexOf("SHOP", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                if (style.IndexOf("RL", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                return true;
            }
            catch
            {
                return true;
            }
        }

        private static Element FindPanelHost(Document doc, ElementId assemblyId)
        {
            if (assemblyId == null || assemblyId == ElementId.InvalidElementId) return null;
            var asm = doc.GetElement(assemblyId) as AssemblyInstance;
            if (asm == null) return null;
            Element best = null;
            double bestArea = 0;
            foreach (var id in asm.GetMemberIds())
            {
                var el = doc.GetElement(id);
                if (el == null) continue;
                if (el is Wall || el.Category?.Id.Value == (int)BuiltInCategory.OST_Walls)
                {
                    var bb = el.get_BoundingBox(null);
                    if (bb == null) continue;
                    var area = Math.Abs((bb.Max.X - bb.Min.X) * (bb.Max.Y - bb.Min.Y));
                    if (area > bestArea) { bestArea = area; best = el; }
                }
            }
            return best;
        }

        private static bool TryCreateOverall(
            Document doc,
            View view,
            Element host,
            JObject slot,
            HashSet<string> allow)
        {
            var axis = ((string)slot["axis"] ?? "H").ToUpperInvariant();
            var side = ((string)slot["side"] ?? (axis == "H" ? "BOTTOM" : "RIGHT")).ToUpperInvariant();
            var offsetMm = slot["offsetOutMm"]?.Value<double?>() ?? 2000;
            var styleName = (string)slot["style"] ?? "6.0 MS GOTHIC SHOP";

            var bb = host.get_BoundingBox(view) ?? host.get_BoundingBox(null);
            if (bb == null) return false;

            // Detail/PLAN views are often not world-XY — use view axes.
            var right = view.RightDirection.Normalize();
            var up = view.UpDirection.Normalize();
            var measureDir = axis == "H" ? right : up;
            var offsetDir = axis == "H" ? up : right;

            var faces = GetPlanarFaceRefsAlong(host, view, measureDir);
            if (faces.Count < 2) return false;

            var refs = new ReferenceArray();
            refs.Append(faces[0]);
            refs.Append(faces[faces.Count - 1]);

            var mid = (bb.Min + bb.Max) * 0.5;
            var extent = bb.Max - bb.Min;
            var half = Math.Max(extent.DotProduct(measureDir), 1.0) * 0.55;
            var offsetFt = offsetMm / 304.8;
            double sign = 1.0;
            if (axis == "H")
                sign = side == "TOP" ? 1.0 : -1.0;
            else
                sign = side == "LEFT" ? -1.0 : 1.0;

            // Push outside the bbox along offsetDir
            var push = Math.Abs(extent.DotProduct(offsetDir)) * 0.5 + offsetFt;
            var origin = mid + offsetDir * (sign * push);
            var p0 = origin - measureDir * half;
            var p1 = origin + measureDir * half;
            var line = Line.CreateBound(p0, p1);

            var dim = doc.Create.NewDimension(view, line, refs);
            if (dim == null) return false;

            var dt = FindDimType(doc, styleName, allow);
            if (dt != null)
            {
                try { dim.DimensionType = dt; } catch { /* keep default */ }
            }
            return true;
        }

        private static List<Reference> GetPlanarFaceRefsAlong(Element host, View view, XYZ measureDir)
        {
            var list = new List<(double key, Reference r)>();
            var opt = new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = false,
                View = view
            };

            void consumeSolid(Solid solid, Transform xf)
            {
                if (solid?.Faces == null) return;
                foreach (Face face in solid.Faces)
                {
                    if (face is not PlanarFace pf) continue;
                    var n = xf == null ? pf.FaceNormal : xf.OfVector(pf.FaceNormal).Normalize();
                    if (Math.Abs(n.DotProduct(measureDir)) < 0.75) continue;
                    var origin = xf == null ? pf.Origin : xf.OfPoint(pf.Origin);
                    // Symbol geometry references are often unusable; prefer element geometry refs.
                    if (pf.Reference == null) continue;
                    list.Add((origin.DotProduct(measureDir), pf.Reference));
                }
            }

            void walk(GeometryObject go, Transform xf)
            {
                if (go is GeometryInstance gi)
                {
                    // Instance geometry keeps usable references for dimensions.
                    var inst = gi.GetInstanceGeometry();
                    if (inst != null)
                        foreach (GeometryObject o in inst) walk(o, null);
                    return;
                }
                if (go is Solid solid)
                    consumeSolid(solid, xf);
            }

            var geom = host.get_Geometry(opt);
            if (geom != null)
                foreach (GeometryObject go in geom) walk(go, null);

            // Wall side faces as fallback (stable references)
            if (list.Count < 2 && host is Wall wall)
            {
                try
                {
                    foreach (var faceRef in HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior))
                    {
                        var face = wall.GetGeometryObjectFromReference(faceRef) as PlanarFace;
                        if (face == null) continue;
                        if (Math.Abs(face.FaceNormal.DotProduct(measureDir)) < 0.75) continue;
                        list.Add((face.Origin.DotProduct(measureDir), faceRef));
                    }
                }
                catch { /* ignore */ }
            }

            return list
                .Where(t => t.r != null)
                .OrderBy(t => t.key)
                .GroupBy(t => t.r.ConvertToStableRepresentation(host.Document))
                .Select(g => g.First().r)
                .ToList();
        }

        /// <summary>
        /// "&lt;base&gt; CUT" = the shop type duplicated with Witness Line Control = fixed to dimension line and
        /// Witness Line Length = 6 mm on paper, so witness lines stop short of the components (project practice; the
        /// shared base type is never edited). Created on demand inside the caller's transaction.
        /// </summary>
        internal static DimensionType EnsureCutType(Document doc, string cutName, HashSet<string> allow)
        {
            if (string.IsNullOrWhiteSpace(cutName) || !cutName.EndsWith(" CUT", StringComparison.OrdinalIgnoreCase)) return null;
            var baseName = cutName.Substring(0, cutName.Length - 4);
            DimensionType baseType = null;
            foreach (var dt in new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>())
            {
                var n = dt.Name ?? "";
                if (string.Equals(n, cutName, StringComparison.OrdinalIgnoreCase)) return dt;
                if (string.Equals(n, baseName, StringComparison.OrdinalIgnoreCase)) baseType = dt;
            }
            if (baseType == null) baseType = FindDimType(doc, baseName, allow);
            if (baseType == null || baseType.StyleType != DimensionStyleType.Linear) return null;
            try
            {
                var dup = baseType.Duplicate(cutName) as DimensionType;
                if (dup == null) return null;
                dup.get_Parameter(BuiltInParameter.DIM_WITNS_LINE_CNTRL)?.Set(1);                 // fixed to dimension line
                dup.get_Parameter(BuiltInParameter.DIM_WITNS_LINE_EXTENSION_BELOW)?.Set(6.0 / 304.8);   // 6 mm on paper
                return dup;
            }
            catch
            {
                return null;
            }
        }

        internal static DimensionType FindDimType(Document doc, string styleName, HashSet<string> allow)
        {
            DimensionType exact = null, shop = null, uncut = null;
            var uncutName = styleName != null && styleName.EndsWith(" CUT", StringComparison.OrdinalIgnoreCase)
                ? styleName.Substring(0, styleName.Length - 4)
                : null;
            foreach (var dt in new FilteredElementCollector(doc)
                         .OfClass(typeof(DimensionType))
                         .Cast<DimensionType>())
            {
                var n = dt.Name ?? "";
                if (string.Equals(n, styleName, StringComparison.OrdinalIgnoreCase))
                    exact = dt;
                if (uncutName != null && string.Equals(n, uncutName, StringComparison.OrdinalIgnoreCase))
                    uncut = dt;
                if (shop == null && allow.Contains(n))
                    shop = dt;
                if (shop == null && n.IndexOf("SHOP", StringComparison.OrdinalIgnoreCase) >= 0)
                    shop = dt;
            }
            return exact ?? uncut ?? shop;
        }
    }
}
