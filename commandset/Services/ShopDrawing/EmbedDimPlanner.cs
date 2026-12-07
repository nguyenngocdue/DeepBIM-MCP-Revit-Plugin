using System.IO;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// Shop-drawing dimension planner learned from the open project (458 hand-dimensioned Winslow/HPCE panels, 2026-12-07)
    /// plus the ElementIQ ferrule rule. Runs per assembly view in the view's Right/Up frame (plan, sections, details alike).
    ///
    /// Conventions reproduced (≈81 % exact match on sampled panels):
    ///  - GROUT tubes: one chain per outline segment along the bottom; VOID tubes along the top; centre to centre, closed to the
    ///    nearest deep (≥ 400 mm) outline face at the row, otherwise to the outer edge.
    ///  - LIFTERs: chain along the top (with the "G central panel" mark inside the chain), vertical column chain on tall panels.
    ///  - BRACE ferrules (FERRULE-PROP): chain inside the panel at the brace row; one single dim from the bottom edge, right side.
    ///  - CP cast-in plates: vertical chains edge to edge per column (two families on one column → one chain each).
    ///  - COUPLERs: vertical chain. Centre mark: single dims from the left / bottom edges, inside.
    ///  - FERRULE inserts (M16/M20): ≥ FerruleMinCount at an even pitch → "edge | N @ pitch | edge" (ElementIQ); uneven rows skipped.
    ///  - Panel: overall H on TOP (6.0), overall V on LEFT; profile chains through step faces per side; chamfer slivers as "30 | 6612".
    ///  - Family references: the reference the project already uses for that family symbol and axis is preferred (learned from
    ///    existing dims), then family centre planes by orientation, then a family line through the centre.
    /// </summary>
    public static class EmbedDimPlanner
    {
        private const double MM = 304.8;

        public sealed class Rules
        {
            public int FerruleMinCount { get; set; } = 4;
            public bool FerruleInsertChains { get; set; } = true;
            public double PitchToleranceMm { get; set; } = 2.0;
            public double RowToleranceMm { get; set; } = 50.0;
            public double NotchMinDepthMm { get; set; } = 400.0;
            public double NotchRowToleranceMm { get; set; } = 250.0;
            public double TierBaseMm { get; set; } = 300.0;
            public double TierStepMm { get; set; } = 300.0;
            public double InsideOffsetMm { get; set; } = 400.0;
            public double ReferenceScale { get; set; } = 30.0;
            public int BalanceAfterTiers { get; set; } = 3;
            public bool OverallByPlanner { get; set; } = true;
            /// <summary>Use the "&lt;style&gt; CUT" variant (witness lines fixed 6 mm) for every generated dim.</summary>
            public bool CutLegs { get; set; } = true;
            /// <summary>Classes whose chains use the CUT type. Tube chains and outline dims keep the plain shop type: their witness
            /// lines run to the element and a fixed 6 mm leg can flip to the wrong side of the line.</summary>
            public List<string> CutLegsClasses { get; set; } = new List<string> { "LIFTER", "COUPLER", "BRACE", "FERRULE" };   // plates sit at the edge: a fixed leg stops short of them
            /// <summary>Stagger the number of a short segment outward when neighbours would overlap (paper mm step).</summary>
            public double TextStaggerMm { get; set; } = 5.0;
            public Dictionary<string, List<string>> ClassPatterns { get; set; } = DefaultClassPatterns();
            public Dictionary<string, string> StyleByClass { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DEFAULT"] = "4.0 MS GOTHIC SHOP",
                ["OVERALL"] = "6.0 MS GOTHIC SHOP"
            };
            /// <summary>class -> side for horizontal chains (TOP/BOTTOM/INSIDE; absent = nearest edge)</summary>
            public Dictionary<string, string> SideH { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["GROUT"] = "BOTTOM", ["VOIDTUBE"] = "TOP", ["LIFTER"] = "TOP", ["FERRULE"] = "INSIDE", ["BRACE"] = "INSIDE", ["CENTREMARK"] = "INSIDE"
            };
            public Dictionary<string, string> SideV { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["BRACE"] = "RIGHT", ["CENTREMARK"] = "INSIDE"
            };
            /// <summary>
            /// Which kind of view gets which dims (learned per view name in the project). First regex match wins; no match = view skipped.
            /// classes null = every class; outline = overall / profile / chamfer dims; ferruleListUneven = list uneven ferrule rows one by one.
            /// </summary>
            public List<ViewRole> ViewRoles { get; set; } = new List<ViewRole>
            {
                new ViewRole { Name = "PLAN", Match = "^PLAN", Classes = null, Outline = true, FerruleListUneven = false },
                new ViewRole { Name = "SECTION", Match = "^(SECTION|[A-Z][0-9]?$)", Classes = new List<string> { "GROUT" }, Outline = false, FerruleListUneven = false },
                new ViewRole { Name = "VIEW", Match = "^VIEW", Classes = new List<string> { "COUPLER" }, Outline = false, FerruleListUneven = false },
                new ViewRole { Name = "REO", Match = "REO|REINFORCEMENT", Classes = new List<string>(), Outline = false, FerruleListUneven = false },
                new ViewRole { Name = "INSERT_DETAIL", Match = "RECESS|FERRULE|DETAIL", Classes = new List<string> { "FERRULE" }, Outline = false, FerruleListUneven = true }
            };
            /// <summary>processing order = tier order (inner → outer) on a shared side</summary>
            public List<string> ClassOrder { get; set; } = new List<string> { "GROUT", "VOIDTUBE", "CP", "BRACE", "COUPLER", "LIFTER", "FERRULE", "CENTREMARK" };   // dense chains inside (plates first), long single dims (brace) and lifters outward

            public static Dictionary<string, List<string>> DefaultClassPatterns()
            {
                // ordered: first match wins
                return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["GROUT"] = new List<string> { "GROUT" },
                    ["VOIDTUBE"] = new List<string> { "VOID TUBE", "VOID_TUBE" },
                    ["CP"] = new List<string> { "^CIP", "CAST-IN PLATE", "CAST IN PLATE" },
                    ["LIFTER"] = new List<string> { "LIFTER" },
                    ["COUPLER"] = new List<string> { "COUPLER" },
                    ["BRACE"] = new List<string> { "BRACING", "PROP" },
                    ["FERRULE"] = new List<string> { "FERRULE" },
                    ["CENTREMARK"] = new List<string> { "CENTRAL PANEL" }
                };
            }

            /// <summary>Optional override file: &lt;kb root&gt;/embed-rules.json (missing keys keep defaults).</summary>
            public static Rules Load(ShopDrawingKbStore.ActiveKb kb)
            {
                var rules = new Rules();
                try
                {
                    var path = kb?.RootPath == null ? null : Path.Combine(kb.RootPath, "embed-rules.json");
                    if (path == null || !File.Exists(path)) return rules;
                    var j = JObject.Parse(File.ReadAllText(path));
                    rules.FerruleMinCount = j["ferruleMinCount"]?.Value<int?>() ?? rules.FerruleMinCount;
                    rules.FerruleInsertChains = j["ferruleInsertChains"]?.Value<bool?>() ?? rules.FerruleInsertChains;
                    rules.PitchToleranceMm = j["pitchToleranceMm"]?.Value<double?>() ?? rules.PitchToleranceMm;
                    rules.RowToleranceMm = j["rowToleranceMm"]?.Value<double?>() ?? rules.RowToleranceMm;
                    rules.NotchMinDepthMm = j["notchMinDepthMm"]?.Value<double?>() ?? rules.NotchMinDepthMm;
                    rules.NotchRowToleranceMm = j["notchRowToleranceMm"]?.Value<double?>() ?? rules.NotchRowToleranceMm;
                    rules.TierBaseMm = j["tierBaseMm"]?.Value<double?>() ?? rules.TierBaseMm;
                    rules.TierStepMm = j["tierStepMm"]?.Value<double?>() ?? rules.TierStepMm;
                    rules.InsideOffsetMm = j["insideOffsetMm"]?.Value<double?>() ?? rules.InsideOffsetMm;
                    rules.BalanceAfterTiers = j["balanceAfterTiers"]?.Value<int?>() ?? rules.BalanceAfterTiers;
                    rules.OverallByPlanner = j["overallByPlanner"]?.Value<bool?>() ?? rules.OverallByPlanner;
                    rules.CutLegs = j["cutLegs"]?.Value<bool?>() ?? rules.CutLegs;
                    if (j["cutLegsClasses"] is JArray cl) rules.CutLegsClasses = cl.Select(x => ((string)x ?? "").ToUpperInvariant()).Where(x => x.Length > 0).ToList();
                    rules.TextStaggerMm = j["textStaggerMm"]?.Value<double?>() ?? rules.TextStaggerMm;
                    if (j["classPatterns"] is JObject cp)
                    {
                        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                        foreach (var p in cp.Properties())
                            map[p.Name] = (p.Value as JArray)?.Select(x => (string)x).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
                        if (map.Count > 0) rules.ClassPatterns = map;
                    }
                    if (j["styleByClass"] is JObject sc) foreach (var p in sc.Properties()) rules.StyleByClass[p.Name] = (string)p.Value;
                    if (j["sideH"] is JObject sh) foreach (var p in sh.Properties()) rules.SideH[p.Name] = (string)p.Value;
                    if (j["sideV"] is JObject sv) foreach (var p in sv.Properties()) rules.SideV[p.Name] = (string)p.Value;
                    if (j["classOrder"] is JArray co) rules.ClassOrder = co.Select(x => (string)x).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    if (j["viewRoles"] is JArray vr)
                    {
                        var roles = new List<ViewRole>();
                        foreach (var x in vr.OfType<JObject>())
                            roles.Add(new ViewRole
                            {
                                Name = (string)x["name"], Match = (string)x["match"],
                                Classes = x["classes"] is JArray ca ? ca.Select(c => ((string)c ?? "").ToUpperInvariant()).ToList() : null,
                                Outline = x["outline"]?.Value<bool?>() ?? false,
                                FerruleListUneven = x["ferruleListUneven"]?.Value<bool?>() ?? false
                            });
                        if (roles.Count > 0) rules.ViewRoles = roles;
                    }
                }
                catch { /* defaults */ }
                return rules;
            }
        }

        public sealed class ViewRole
        {
            public string Name { get; set; }
            public string Match { get; set; }
            public List<string> Classes { get; set; }
            public bool Outline { get; set; }
            public bool FerruleListUneven { get; set; }
        }

        /// <summary>Role of a view by its name; null when no role matches (the view gets no generated dims).</summary>
        public static ViewRole RoleOf(Rules rules, string viewName)
        {
            var vn = (viewName ?? "").ToUpperInvariant();
            foreach (var r in rules.ViewRoles)
            {
                try { if (System.Text.RegularExpressions.Regex.IsMatch(vn, r.Match ?? "")) return r; } catch { }
            }
            return null;
        }

        public sealed class CreatedDim
        {
            public string View { get; set; }
            public string Label { get; set; }
            public string Class { get; set; }
            public string Side { get; set; }
            public string Style { get; set; }
            public int Refs { get; set; }
            public List<string> Texts { get; set; } = new List<string>();
            public int DimId { get; set; }
        }

        public sealed class ViewResult
        {
            public string View { get; set; }
            public int ViewId { get; set; }
            public List<CreatedDim> Created { get; set; } = new List<CreatedDim>();
            public List<string> Skipped { get; set; } = new List<string>();
            public List<string> Failed { get; set; } = new List<string>();
        }

        public static string Classify(Rules rules, string name)
        {
            var f = (name ?? "").ToUpperInvariant();
            if (f.Length == 0) return null;
            foreach (var kv in rules.ClassPatterns)
                foreach (var pat in kv.Value)
                {
                    var p = (pat ?? "").ToUpperInvariant();
                    if (p.Length == 0) continue;
                    if (p.StartsWith("^") ? f.StartsWith(p.Substring(1)) : f.Contains(p)) return kv.Key.ToUpperInvariant();
                }
            return null;
        }

        // ----- small records ------------------------------------------------------------------------------

        private struct FaceRef { public double K; public Reference R; public double Area; }
        private struct OutlineFace { public double K; public Reference R; public double Gmin; public double Gmax; public double Area; }
        private struct LineRef { public XYZ O; public XYZ D; public Reference R; }
        private struct PlaneRef { public XYZ O; public XYZ N; public Reference R; }
        private struct EdgePair { public Reference A; public Reference B; public double Ka; public double Kb; }
        private struct Item { public FamilyInstance Fi; public double M; public double G; }

        // ----- learned family references (per document) -----------------------------------------------------

        private static readonly ConditionalWeakTable<Document, Dictionary<string, string>> LearnedCache =
            new ConditionalWeakTable<Document, Dictionary<string, string>>();

        private static string OrientKey(View v) =>
            Math.Round(v.RightDirection.X) + "," + Math.Round(v.RightDirection.Y) + "," + Math.Round(v.RightDirection.Z) + "/" +
            Math.Round(v.UpDirection.X) + "," + Math.Round(v.UpDirection.Y) + "," + Math.Round(v.UpDirection.Z);

        /// <summary>Which symbol-relative reference existing dims use per (family symbol, axis, view orientation): the project's own habit.</summary>
        private static Dictionary<string, string> Learned(Document doc)
        {
            if (LearnedCache.TryGetValue(doc, out var cached)) return cached;
            var votes = new Dictionary<string, Dictionary<string, int>>();
            foreach (var d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                View dv = null; Line ln = null;
                try { dv = d.View; ln = d.Curve as Line; } catch { }
                if (dv == null || ln == null) continue;
                var ax = Math.Abs(ln.Direction.DotProduct(dv.RightDirection)) > 0.7 ? "H"
                    : Math.Abs(ln.Direction.DotProduct(dv.UpDirection)) > 0.7 ? "V" : null;
                if (ax == null) continue;
                ax += "|" + OrientKey(dv);
                try
                {
                    foreach (Reference r in d.References)
                    {
                        var fi = doc.GetElement(r.ElementId) as FamilyInstance;
                        if (fi?.Symbol == null) continue;
                        var st = r.ConvertToStableRepresentation(doc);
                        var i = st.IndexOf(":INSTANCE:", StringComparison.Ordinal);
                        if (i < 0) continue;
                        var key = fi.Symbol.Id.Value + "|" + ax;
                        var suffix = st.Substring(i + 10);
                        if (!votes.TryGetValue(key, out var vv)) votes[key] = vv = new Dictionary<string, int>();
                        vv[suffix] = vv.TryGetValue(suffix, out var n) ? n + 1 : 1;
                    }
                }
                catch { }
            }
            var learned = new Dictionary<string, string>();
            foreach (var kv in votes) learned[kv.Key] = kv.Value.OrderByDescending(x => x.Value).First().Key;
            LearnedCache.Add(doc, learned);
            return learned;
        }

        /// <summary>Forget learned references (call after a model change).</summary>
        public static void ResetLearned(Document doc) { LearnedCache.Remove(doc); }

        private static Reference LearnedRef(Document doc, FamilyInstance fi, View view, XYZ dir)
        {
            var ax = (Math.Abs(dir.DotProduct(view.RightDirection)) > 0.7 ? "H" : "V") + "|" + OrientKey(view);
            if (fi?.Symbol == null || !Learned(doc).TryGetValue(fi.Symbol.Id.Value + "|" + ax, out var suffix)) return null;
            var want = fi.UniqueId + ":0:INSTANCE:" + suffix;
            // only a reference the instance actually exposes (family reference planes)
            foreach (FamilyInstanceReferenceType t in Enum.GetValues(typeof(FamilyInstanceReferenceType)))
            {
                try
                {
                    var arr = fi.GetReferences(t);
                    if (arr == null) continue;
                    foreach (var r in arr) if (r.ConvertToStableRepresentation(doc) == want) return r;
                }
                catch { }
            }
            return null;
        }

        // ----- geometry helpers ------------------------------------------------------------------------------

        private static XYZ Centre(Element el)
        {
            var lp = (el.Location as LocationPoint)?.Point;
            if (lp != null) return lp;
            var bb = el.get_BoundingBox(null);
            return bb == null ? null : (bb.Min + bb.Max) * 0.5;
        }

        /// <summary>Every planar face of the element strictly perpendicular to dir (one entry per face).</summary>
        private static List<FaceRef> FaceRefs(Document doc, Element el, View view, XYZ dir)
        {
            var list = new List<FaceRef>();
            var opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = false, View = view };
            void consume(Solid s)
            {
                if (s?.Faces == null) return;
                foreach (Face f in s.Faces)
                {
                    if (!(f is PlanarFace pf) || pf.Reference == null) continue;
                    if (Math.Abs(pf.FaceNormal.DotProduct(dir)) < 0.999) continue;   // a sloped / chamfered edge is not a dim reference
                    list.Add(new FaceRef { K = pf.Origin.DotProduct(dir), R = pf.Reference, Area = pf.Area });
                }
            }
            var geom = el.get_Geometry(opt);
            if (geom != null)
                foreach (GeometryObject go in geom)
                {
                    if (go is Solid s0) consume(s0);
                    else if (go is GeometryInstance gi)
                    {
                        var ig = gi.GetInstanceGeometry();
                        if (ig != null) foreach (GeometryObject o in ig) if (o is Solid s1) consume(s1);
                    }
                }
            if (list.Count < 2 && el is Wall wall)
            {
                try
                {
                    foreach (var fr in HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior).Concat(HostObjectUtils.GetSideFaces(wall, ShellLayerType.Interior)))
                    {
                        if (!(wall.GetGeometryObjectFromReference(fr) is PlanarFace pf)) continue;
                        if (Math.Abs(pf.FaceNormal.DotProduct(dir)) < 0.999) continue;
                        list.Add(new FaceRef { K = pf.Origin.DotProduct(dir), R = fr, Area = pf.Area });
                    }
                }
                catch { }
            }
            return list.GroupBy(t => t.R.ConvertToStableRepresentation(doc)).Select(g => g.First()).OrderBy(t => t.K).ToList();
        }

        /// <summary>Geometry references from GetInstanceGeometry carry no instance; re-parse with the instance prefix.</summary>
        private static Reference InstRef(Document doc, FamilyInstance fi, Reference geomRef)
        {
            if (geomRef == null) return null;
            var st = geomRef.ConvertToStableRepresentation(doc);
            if (st.Contains(":INSTANCE:")) return geomRef;
            try { return Reference.ParseFromStableRepresentation(doc, fi.UniqueId + ":0:INSTANCE:" + st); }
            catch { return null; }
        }

        private static (List<LineRef> lines, List<PlaneRef> faces) InstGeom(Document doc, FamilyInstance fi, View view)
        {
            var lines = new List<LineRef>();
            var faces = new List<PlaneRef>();
            var geom = fi.get_Geometry(new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = view });
            if (geom == null) return (lines, faces);
            // only GeometryInstance content: top-level solids carry index-less references (unusable for dims)
            foreach (GeometryObject go in geom)
            {
                if (!(go is GeometryInstance gi)) continue;
                var ig = gi.GetInstanceGeometry();
                if (ig == null) continue;
                foreach (GeometryObject o in ig)
                {
                    if (o is Solid s && s.Faces != null)
                    {
                        foreach (Face f in s.Faces)
                            if (f is PlanarFace pf && pf.Reference != null)
                                faces.Add(new PlaneRef { O = pf.Origin, N = pf.FaceNormal, R = InstRef(doc, fi, pf.Reference) });
                    }
                    else if (o is Line l && l.Reference != null)
                        lines.Add(new LineRef { O = l.Origin, D = l.Direction, R = InstRef(doc, fi, l.Reference) });
                }
            }
            return (lines, faces);
        }

        /// <summary>Centre reference perpendicular to dir: learned → family centre plane by orientation → family line through the centre.</summary>
        private static Reference CentreRef(Document doc, FamilyInstance fi, View view, XYZ dir)
        {
            var lr = LearnedRef(doc, fi, view, dir);
            if (lr != null) return lr;
            var hand = fi.HandOrientation; var facing = fi.FacingOrientation; var zed = hand.CrossProduct(facing);
            var order = new List<FamilyInstanceReferenceType>();
            if (Math.Abs(hand.DotProduct(dir)) >= 0.9) order.Add(FamilyInstanceReferenceType.CenterLeftRight);
            if (Math.Abs(facing.DotProduct(dir)) >= 0.9) order.Add(FamilyInstanceReferenceType.CenterFrontBack);
            if (Math.Abs(zed.DotProduct(dir)) >= 0.9) order.Add(FamilyInstanceReferenceType.CenterElevation);
            foreach (var t in order)
            {
                try { var arr = fi.GetReferences(t); if (arr != null && arr.Count > 0) return arr[0]; } catch { }
            }
            var c = Centre(fi);
            if (c == null) return null;
            var g = InstGeom(doc, fi, view);
            var cm = c.DotProduct(dir);
            var vd = view.ViewDirection;
            return g.lines
                .Where(l => l.R != null && Math.Abs(l.D.DotProduct(dir)) < 0.1 && Math.Abs(l.O.DotProduct(dir) - cm) * MM < 1.0)
                .OrderByDescending(l => Math.Abs(l.D.DotProduct(vd)))   // a line along the view normal reads as a point
                .Select(l => l.R)
                .FirstOrDefault();
        }

        /// <summary>Two outer faces of a plate along dir (edge to edge); family Left/Right etc. as fallback.</summary>
        private static EdgePair EdgeRefs(Document doc, FamilyInstance fi, View view, XYZ dir)
        {
            var g = InstGeom(doc, fi, view);
            var fs = g.faces.Where(f => f.R != null && Math.Abs(f.N.DotProduct(dir)) >= 0.999)
                .Select(f => new { k = f.O.DotProduct(dir), f.R }).OrderBy(f => f.k).ToList();
            if (fs.Count >= 2) return new EdgePair { A = fs.First().R, B = fs.Last().R, Ka = fs.First().k, Kb = fs.Last().k };
            var c0 = Centre(fi);
            var bb0 = fi.get_BoundingBox(null);
            var half = bb0 == null ? 0 : Math.Abs((bb0.Max - bb0.Min).DotProduct(dir)) * 0.5;
            var kc = c0?.DotProduct(dir) ?? 0;
            var hand = fi.HandOrientation; var facing = fi.FacingOrientation;
            FamilyInstanceReferenceType ta, tb;
            if (Math.Abs(hand.DotProduct(dir)) >= 0.9) { ta = FamilyInstanceReferenceType.Left; tb = FamilyInstanceReferenceType.Right; }
            else if (Math.Abs(facing.DotProduct(dir)) >= 0.9) { ta = FamilyInstanceReferenceType.Front; tb = FamilyInstanceReferenceType.Back; }
            else { ta = FamilyInstanceReferenceType.Bottom; tb = FamilyInstanceReferenceType.Top; }
            Reference ra = null, rb = null;
            try { var x = fi.GetReferences(ta); if (x != null && x.Count > 0) ra = x[0]; } catch { }
            try { var x = fi.GetReferences(tb); if (x != null && x.Count > 0) rb = x[0]; } catch { }
            return new EdgePair { A = ra, B = rb, Ka = kc - half, Kb = kc + half };
        }

        // ----- text layout ---------------------------------------------------------------------------------------

        /// <summary>
        /// Re-lay the numbers of every linear dimension in the view the way the drafters do it by hand: a number that does
        /// not fit its segment is moved. First/last segment of a chain: the number slides outward along the line past the
        /// witness. Interior short segments: the number is lifted to the next level away from the panel (level 1, 2, 1, 2 …)
        /// and Revit draws the leader. Returns the number of dimensions changed.
        /// </summary>
        public static int TidyTexts(Document doc, View view, XYZ panelCentre, Rules rules, bool reset = true, ICollection<ElementId> only = null, BoundingBoxXYZ panelBox = null)
        {
            int changed = 0;
            foreach (var dim in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (dim is SpotDimension) continue;
                if (only != null && !only.Contains(dim.Id)) continue;
                try { if (TidyDimensionTexts(doc, view, dim, panelCentre, rules, reset, panelBox)) changed++; } catch { }
            }
            return changed;
        }

        private static bool TidyDimensionTexts(Document doc, View view, Dimension dim, XYZ panelCentre, Rules rules, bool reset = false, BoundingBoxXYZ panelBox = null)
        {
            if (rules.TextStaggerMm <= 0) return false;
            if (!(dim.Curve is Line line)) return false;
            var segs = new List<DimensionSegment>();
            if (dim.NumberOfSegments > 0) foreach (DimensionSegment s in dim.Segments) segs.Add(s);
            if (segs.Count < 2) return false;
            var scale = Math.Max(1, view.Scale);
            var textPaperMm = (dim.DimensionType?.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? (4.0 / MM)) * MM;
            var d = line.Direction.Normalize();
            // outward = away from the panel centre, perpendicular to the dimension line
            var toLine = line.Origin - panelCentre;
            var n = (toLine - d * toLine.DotProduct(d));
            n = n.GetLength() < 1e-6 ? view.UpDirection : n.Normalize();
            double Width(string t) => (t ?? "").Length * 0.6 * textPaperMm * scale / MM;           // MS Gothic digits, model ft
            var margin = 0.0;                                                                     // move a number only when it really does not fit (225 holds "225")
            var level = textPaperMm * 1.0 * scale / MM;    // one text height: with the sideways shift Revit still draws the leader, and the number stays inside its own tier
            // lift inward (between the line and the panel edge) when that band is free, else outward
            var lineK = line.Origin.DotProduct(n);
            double edgeK = panelCentre.DotProduct(n);
            if (panelBox != null)
            {
                var ks = new List<double>();
                foreach (var cx in new[] { panelBox.Min.X, panelBox.Max.X }) foreach (var cy in new[] { panelBox.Min.Y, panelBox.Max.Y }) foreach (var cz in new[] { panelBox.Min.Z, panelBox.Max.Z }) ks.Add(new XYZ(cx, cy, cz).DotProduct(n));
                edgeK = ks.Max();
            }
            var gapInside = lineK - edgeK;                       // > 0 when the line is outside the panel
            // room outward: distance to the nearest parallel dimension line further out on this side
            double gapOutside = double.MaxValue;
            foreach (var other in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (other.Id == dim.Id || !(other.Curve is Line ol)) continue;
                if (Math.Abs(ol.Direction.DotProduct(d)) < 0.99) continue;
                var dk = ol.Origin.DotProduct(n) - lineK;
                if (dk > 5 / MM && dk < gapOutside) gapOutside = dk;
            }
            // outward when the lifted number still clears the next line; inward (between the line and the panel edge) only when outward is tight
            var needOut = level + textPaperMm * 0.5 * scale / MM + 1.0 * scale / MM;
            var needIn = level + textPaperMm * 0.6 * scale / MM;
            var liftDir = gapOutside >= needOut ? 1.0 : (gapInside >= needIn ? -1.0 : 1.0);
            var shortFlags = new List<bool>();
            var lens = new List<double>();
            var widths = new List<double>();
            foreach (var s in segs)
            {
                var txt = string.IsNullOrEmpty(s.ValueOverride) ? (s.ValueString ?? "") : s.ValueOverride;
                var len = Math.Abs(s.Value ?? 0);
                lens.Add(len); widths.Add(Width(txt));
                shortFlags.Add(len < Width(txt) + margin);
            }
            if (reset) foreach (var s in segs) { try { s.ResetTextPosition(); } catch { } }
            if (!shortFlags.Any(x => x)) return false;
            bool moved = false;
            // free room a neighbour can lend: its length minus its own number (0 when it is short itself)
            // room a neighbour can lend on the side next to this segment: half of what its own number leaves free
            double Free(int k) => k < 0 || k >= segs.Count || shortFlags[k] ? 0 : Math.Max(0, (lens[k] - widths[k]) / 2);
            var claimed = new double[segs.Count];   // room already lent by a neighbour
            int i = 0;
            while (i < segs.Count)
            {
                if (!shortFlags[i]) { i++; continue; }
                int j = i; while (j + 1 < segs.Count && shortFlags[j + 1]) j++;   // run [i..j]
                int lvl = 0;
                for (int k = i; k <= j; k++)
                {
                    var s = segs[k];
                    XYZ delta;
                    var need = widths[k] + 1.0 * scale / MM;   // the moved number plus 1 mm paper clearance
                    if (k == 0)
                        delta = d * -(lens[k] / 2 + widths[k] / 2 + margin);           // slide out past the first witness
                    else if (k == segs.Count - 1)
                        delta = d * (lens[k] / 2 + widths[k] / 2 + margin);            // slide out past the last witness
                    else
                    {
                        var left = Free(k - 1) - claimed[k - 1]; var rightRoom = Free(k + 1) - claimed[k + 1];
                        var toRight = rightRoom >= left;
                        var room = Math.Max(left, rightRoom);
                        var nb = toRight ? k + 1 : k - 1;
                        if (room >= need)
                        {
                            // slide into the roomier neighbour, just past the shared witness (Revit adds the leader)
                            claimed[nb] += need;
                            delta = d * ((toRight ? 1 : -1) * (lens[k] / 2 + widths[k] / 2 + margin));
                        }
                        else if (lvl == 0)
                        {
                            // lift one text height outward (never inward, never into the next tier)
                            lvl = 1;
                            // diagonal: up and sideways toward the roomier neighbour, so Revit draws the elbow leader
                            delta = n * (level * liftDir) + d * ((toRight ? 1 : -1) * widths[k] * 0.6);
                        }
                        else
                        {
                            // the next short in the run stays in line (zigzag with the lifted one), nudged into what room there is
                            lvl = 0;
                            claimed[nb] += room;
                            delta = d * ((toRight ? 1 : -1) * Math.Min(room, lens[k] / 2 + widths[k] / 2 + margin));
                        }
                    }
                    try { s.TextPosition = s.TextPosition + delta; moved = true; } catch { }
                }
                i = j + 1;
            }
            return moved;
        }

        // ----- main ---------------------------------------------------------------------------------------------

        public static ViewResult ApplyToView(
            Document doc,
            View view,
            AssemblyInstance asm,
            Element host,
            Rules rules,
            Func<string, DimensionType> resolveStyle,
            ViewRole role = null)
        {
            var res = new ViewResult { View = view.Name, ViewId = (int)view.Id.Value };
            role = role ?? RoleOf(rules, view.Name);
            if (role == null) { res.Skipped.Add("view: no role for this view name (no generated dims)"); return res; }
            var roleClasses = role.Classes == null ? null : new HashSet<string>(role.Classes.Select(c => c.ToUpperInvariant()));
            var memberIds = new HashSet<long>(asm.GetMemberIds().Select(i => i.Value));
            var right = view.RightDirection.Normalize();
            var up = view.UpDirection.Normalize();
            var scaleK = view.Scale / Math.Max(1.0, rules.ReferenceScale);
            var tolFt = rules.RowToleranceMm / MM;

            var referenced = new HashSet<long>();
            foreach (var d in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                try { foreach (Reference r in d.References) referenced.Add(r.ElementId.Value); } catch { }
            }

            // ---- panel outline --------------------------------------------------------------------------------
            var hostBb = host.get_BoundingBox(null);
            if (hostBb == null) { res.Failed.Add("host bbox"); return res; }
            var mid = (hostBb.Min + hostBb.Max) * 0.5;
            var corners = new List<XYZ>();
            foreach (var cx in new[] { hostBb.Min.X, hostBb.Max.X })
                foreach (var cy in new[] { hostBb.Min.Y, hostBb.Max.Y })
                    foreach (var cz in new[] { hostBb.Min.Z, hostBb.Max.Z })
                        corners.Add(new XYZ(cx, cy, cz));
            var facesH = FaceRefs(doc, host, view, right);
            var facesV = FaceRefs(doc, host, view, up);

            // extents from the big perpendicular faces; the outer edge is the farthest big face or a chamfer sliver within 100 mm beyond it
            double Lo(List<FaceRef> fs, Func<XYZ, double> proj)
            {
                if (fs.Count == 0) return corners.Min(proj);
                var maxA = fs.Max(x => x.Area);
                var big = fs.Where(f => f.Area >= 0.05 * maxA).ToList();
                if (big.Count == 0) return corners.Min(proj);
                var b = big.Min(f => f.K);
                return fs.Where(f => f.K < b && b - f.K < 100 / MM).Select(f => f.K).DefaultIfEmpty(b).Min();
            }
            double Hi(List<FaceRef> fs, Func<XYZ, double> proj)
            {
                if (fs.Count == 0) return corners.Max(proj);
                var maxA = fs.Max(x => x.Area);
                var big = fs.Where(f => f.Area >= 0.05 * maxA).ToList();
                if (big.Count == 0) return corners.Max(proj);
                var b = big.Max(f => f.K);
                return fs.Where(f => f.K > b && f.K - b < 100 / MM).Select(f => f.K).DefaultIfEmpty(b).Max();
            }
            double hMin = Lo(facesH, c => c.DotProduct(right)), hMax = Hi(facesH, c => c.DotProduct(right));
            double vMin = Lo(facesV, c => c.DotProduct(up)), vMax = Hi(facesV, c => c.DotProduct(up));
            Reference EdgeAt(List<FaceRef> fs, double k) =>
                fs.Where(f => Math.Abs(f.K - k) * MM < 5).OrderByDescending(f => f.Area).Select(f => f.R).FirstOrDefault();
            var edgeH0 = EdgeAt(facesH, hMin); var edgeH1 = EdgeAt(facesH, hMax);
            var edgeV0 = EdgeAt(facesV, vMin); var edgeV1 = EdgeAt(facesV, vMax);
            if (edgeH0 == null && edgeH1 == null && edgeV0 == null && edgeV1 == null)
            {
                res.Failed.Add("no perpendicular panel faces in view");
                return res;
            }
            var missing = new List<string>();
            if (edgeH0 == null) missing.Add("LEFT");
            if (edgeH1 == null) missing.Add("RIGHT");
            if (edgeV0 == null) missing.Add("BOTTOM");
            if (edgeV1 == null) missing.Add("TOP");
            if (missing.Count > 0) res.Skipped.Add("panel_edges: no perpendicular face (sloped/chamfered): " + string.Join(",", missing));

            // cut-outs whose faces must not count as outline steps (plates, recesses; not tubes)
            var cutBoxes = asm.GetMemberIds().Select(i => doc.GetElement(i) as FamilyInstance).Where(e => e != null).Where(e =>
            {
                var n = (e.Symbol?.FamilyName ?? "").ToUpperInvariant();
                return Classify(rules, n) == "CP" || (n.Contains("VOID") && !n.Contains("TUBE")) || n.Contains("RECESS");
            }).Select(e => e.get_BoundingBox(null)).Where(b => b != null).ToList();

            bool InsideCut(Reference r)
            {
                try
                {
                    if (!(host.GetGeometryObjectFromReference(r) is Face face)) return false;
                    var uv = face.GetBoundingBox();
                    var c = face.Evaluate((uv.Min + uv.Max) * 0.5);
                    foreach (var bb in cutBoxes)
                        if (c.X > bb.Min.X && c.X < bb.Max.X && c.Y > bb.Min.Y && c.Y < bb.Max.Y && c.Z > bb.Min.Z && c.Z < bb.Max.Z) return true;
                }
                catch { }
                return false;
            }
            List<OutlineFace> Outline(List<FaceRef> fs, XYZ gdir)
            {
                var maxA = fs.Count == 0 ? 1 : fs.Max(f => f.Area);
                var list = new List<OutlineFace>();
                foreach (var f in fs)
                {
                    if (f.Area < 0.05 * maxA || (f.Area < 0.2 * maxA && InsideCut(f.R))) continue;
                    double gmin = double.MaxValue, gmax = double.MinValue;
                    try
                    {
                        var face = host.GetGeometryObjectFromReference(f.R) as Face;
                        var uv = face.GetBoundingBox();
                        foreach (var u in new[] { uv.Min.U, uv.Max.U })
                            foreach (var v in new[] { uv.Min.V, uv.Max.V })
                            {
                                var pt = face.Evaluate(new UV(u, v)).DotProduct(gdir);
                                gmin = Math.Min(gmin, pt); gmax = Math.Max(gmax, pt);
                            }
                    }
                    catch { gmin = double.MinValue; gmax = double.MaxValue; }
                    list.Add(new OutlineFace { K = f.K, R = f.R, Gmin = gmin, Gmax = gmax, Area = f.Area });
                }
                return list.OrderBy(x => x.K).ToList();
            }
            var outlineH = Outline(facesH, up);
            var outlineV = Outline(facesV, right);

            // nearest outline face bounding position m at row coordinate g; shallow notches are ignored (chain runs to the outer edge)
            (Reference r, double k) EdgeFor(string axis, double g, double m, bool low)
            {
                var ol = axis == "H" ? outlineH : outlineV;
                var tol = rules.NotchRowToleranceMm / MM;
                var cand = ol.Where(f => g >= f.Gmin - tol && g <= f.Gmax + tol && (low ? f.K < m - 5 / MM : f.K > m + 5 / MM)).ToList();
                var has = cand.Count > 0;
                var pick = low ? cand.OrderByDescending(f => f.K).FirstOrDefault() : cand.OrderBy(f => f.K).FirstOrDefault();
                var extremeK = axis == "H" ? (low ? hMin : hMax) : (low ? vMin : vMax);
                if (has && pick.R != null && (Math.Abs(pick.K - extremeK) * MM < 5 || Math.Abs(pick.K - extremeK) * MM >= rules.NotchMinDepthMm))
                    return (pick.R, pick.K);
                return axis == "H" ? (low ? (edgeH0, hMin) : (edgeH1, hMax)) : (low ? (edgeV0, vMin) : (edgeV1, vMax));
            }

            // ---- members by class + family -------------------------------------------------------------------
            var groups = new Dictionary<string, List<FamilyInstance>>();
            var candidates = asm.GetMemberIds().Select(i => doc.GetElement(i) as FamilyInstance).Where(f => f != null).Where(f =>
            {
                var c = Centre(f); if (c == null) return false;
                var m = c.DotProduct(right); var g = c.DotProduct(up);
                return m >= hMin - 300 / MM && m <= hMax + 300 / MM && g >= vMin - 300 / MM && g <= vMax + 300 / MM;   // edge lifters sit just outside
            }).ToList();
            candidates.AddRange(new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_GenericAnnotation)
                .WhereElementIsNotElementType().OfType<FamilyInstance>());
            foreach (var fi in candidates.GroupBy(f => f.Id.Value).Select(g => g.First()))
            {
                var c = Classify(rules, (fi.Symbol?.FamilyName ?? "") + "|" + fi.Name);
                if (c == null) continue;
                if (!memberIds.Contains(fi.Id.Value) && c != "CENTREMARK") continue;
                if (c == "FERRULE" && !rules.FerruleInsertChains) continue;
                if (roleClasses != null && !roleClasses.Contains(c) && c != "CENTREMARK") continue;
                var key = c + "|" + (c == "CP" ? "" : (fi.Symbol?.FamilyName ?? ""));   // plates of every family share a column
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<FamilyInstance>();
                list.Add(fi);
            }

            // ---- placement -------------------------------------------------------------------------------------
            // components an inside chain must not land on (tubes run the full height and are tolerated)
            var obstacles = new List<(double m0, double m1, double g0, double g1)>();   // in (right, up) frame
            foreach (var id in asm.GetMemberIds())
            {
                var fi = doc.GetElement(id) as FamilyInstance; if (fi == null) continue;
                var c = Classify(rules, fi.Symbol?.FamilyName); if (c == "GROUT" || c == "VOIDTUBE") continue;
                var bb = fi.get_BoundingBox(null); if (bb == null) continue;
                var pts = new List<XYZ>();
                foreach (var cx in new[] { bb.Min.X, bb.Max.X }) foreach (var cy in new[] { bb.Min.Y, bb.Max.Y }) foreach (var cz in new[] { bb.Min.Z, bb.Max.Z }) pts.Add(new XYZ(cx, cy, cz));
                var pad = 200.0 / MM;   // a chain must keep clear of the component, not just its outline
                obstacles.Add((pts.Min(q => q.DotProduct(right)) - pad, pts.Max(q => q.DotProduct(right)) + pad, pts.Min(q => q.DotProduct(up)) - pad, pts.Max(q => q.DotProduct(up)) + pad));
            }
            var insideLines = new List<(bool horizontal, double at)>();
            // best inside position for a chain along mdir at row coordinate rowAt: offsets ±1, ±2 x InsideOffset, fewest components in the text band
            double InsidePosition(XYZ mdir, XYZ odir, double rowAt, double extentLo, double extentHi)
            {
                var horizontal = Math.Abs(mdir.DotProduct(right)) > 0.7;
                var band = (4.0 * 1.6) * scaleK / MM;   // text band above the line
                var offs = rules.InsideOffsetMm * scaleK / MM;
                double best = rowAt + offs; int bestScore = int.MaxValue;
                var inLo = horizontal ? vMin : hMin; var inHi = horizontal ? vMax : hMax;
                foreach (var k in new[] { 1.0, -1.0, 2.0, -2.0, 3.0, -3.0, 4.0, -4.0, 5.0, -5.0 })
                {
                    var at = rowAt + k * offs;
                    if (at + band > inHi - 100 / MM || at < inLo + 100 / MM) continue;   // stay inside the panel outline
                    double lo = Math.Min(at, at + band), hi = Math.Max(at, at + band);
                    int score = 0;
                    foreach (var o in obstacles)
                    {
                        var (a0, a1, b0, b1) = horizontal ? (o.m0, o.m1, o.g0, o.g1) : (o.g0, o.g1, o.m0, o.m1);
                        if (a1 < extentLo || a0 > extentHi) continue;
                        if (b1 >= lo - 5 / MM && b0 <= hi + 5 / MM) score++;
                    }
                    foreach (var l in insideLines) if (l.horizontal == horizontal && Math.Abs(l.at - at) * MM < 300) score += 3;
                    score = score * 10 + (int)Math.Abs(k);   // fewest components first, then nearest the row
                    if (score < bestScore) { bestScore = score; best = at; }
                }
                insideLines.Add((horizontal, best));
                return best;
            }
            var tier = new Dictionary<string, int>();
            string Balance(string side)
            {
                if (side.StartsWith("INSIDE")) return side;
                var opp = side == "TOP" ? "BOTTOM" : side == "BOTTOM" ? "TOP" : side == "LEFT" ? "RIGHT" : "LEFT";
                tier.TryGetValue(side, out var a); tier.TryGetValue(opp, out var b);
                return a >= rules.BalanceAfterTiers && b < a ? opp : side;
            }
            string Inside(double at) => "INSIDE:" + at.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            string NearestH(double g, double glo, double ghi) => g > (glo + ghi) / 2 ? "TOP" : "BOTTOM";
            string NearestV(double g, double glo, double ghi) => g > (glo + ghi) / 2 ? "RIGHT" : "LEFT";
            string PreferredSide(string cls, string axis)
            {
                var d = axis == "H" ? rules.SideH : rules.SideV;
                return d.TryGetValue(cls, out var v) && !string.IsNullOrWhiteSpace(v) ? v.ToUpperInvariant() : null;
            }

            bool MakeDim(string label, string cls, List<Reference> refs, XYZ mdir, XYZ odir, string side,
                double extentHalf, double pushBase, string overrideMid)
            {
                if (refs.Count < 2 || refs.Any(r => r == null))
                {
                    res.Failed.Add(label + ": references (" + refs.Count(r => r != null) + "/" + refs.Count + ")");
                    return false;
                }
                try
                {
                    var ra = new ReferenceArray();
                    foreach (var r in refs) ra.Append(r);
                    tier.TryGetValue(side, out var t);
                    if (!side.StartsWith("INSIDE")) tier[side] = t + 1;
                    XYZ origin;
                    if (side.StartsWith("INSIDE"))
                    {
                        var rowAt = double.Parse(side.Substring(7), System.Globalization.CultureInfo.InvariantCulture);
                        var lineAt = InsidePosition(mdir, odir, rowAt, mid.DotProduct(mdir) - extentHalf, mid.DotProduct(mdir) + extentHalf);
                        origin = mid + odir * (lineAt - mid.DotProduct(odir));
                        side = "INSIDE";
                    }
                    else
                    {
                        var sign = (side == "TOP" || side == "RIGHT") ? 1.0 : -1.0;
                        var push = pushBase + (rules.TierBaseMm + rules.TierStepMm * t) * scaleK / MM;
                        origin = mid + odir * (sign * push);
                    }
                    var line = Line.CreateBound(origin - mdir * extentHalf, origin + mdir * extentHalf);
                    var dim = doc.Create.NewDimension(view, line, ra);
                    if (dim == null) { res.Failed.Add(label + ": NewDimension returned null"); return false; }
                    var styleName = rules.StyleByClass.TryGetValue(cls, out var sn) ? sn
                        : rules.StyleByClass.TryGetValue("DEFAULT", out var sd) ? sd : "4.0 MS GOTHIC SHOP";
                    if (rules.CutLegs && rules.CutLegsClasses.Any(c => string.Equals(c, cls, StringComparison.OrdinalIgnoreCase)) && !styleName.EndsWith(" CUT", StringComparison.OrdinalIgnoreCase)) styleName += " CUT";
                    var dt = resolveStyle?.Invoke(styleName);
                    if (dt != null) { try { dim.DimensionType = dt; } catch { } }
                    try { doc.Regenerate(); } catch { }
                    if (overrideMid != null && dim.NumberOfSegments == 3)
                    {
                        int i = 0;
                        foreach (DimensionSegment s in dim.Segments) { if (i == 1) s.ValueOverride = overrideMid; i++; }
                    }
                    var texts = new List<string>();
                    try
                    {
                        if (dim.NumberOfSegments > 0)
                            foreach (DimensionSegment s in dim.Segments) texts.Add(string.IsNullOrEmpty(s.ValueOverride) ? s.ValueString : s.ValueOverride);
                        else texts.Add(dim.ValueString);
                    }
                    catch { }
                    StaggerShortTexts(dim, dt, odir, side);   // numbers that do not fit are re-laid like the drafters do
                    res.Created.Add(new CreatedDim { View = view.Name, Label = label, Class = cls, Side = side, Style = dt?.Name, Refs = refs.Count, Texts = texts, DimId = (int)dim.Id.Value });
                    return true;
                }
                catch (Exception ex)
                {
                    res.Failed.Add(label + ": " + ex.Message);
                    return false;
                }
            }

            void StaggerShortTexts(Dimension dim, DimensionType dt, XYZ odir, string side)
            {
                try { TidyDimensionTexts(doc, view, dim, mid, rules, false, hostBb); } catch { }
            }

            List<Reference> PlateChain(IEnumerable<Item> members, XYZ mdir, double rowLo, double rowHi, Reference edgeA, Reference edgeB)
            {
                var edges = new List<(double k, Reference r)>();
                foreach (var x in members)
                {
                    var e = EdgeRefs(doc, x.Fi, view, mdir);
                    if (e.A != null) edges.Add((e.Ka, e.A));
                    if (e.B != null) edges.Add((e.Kb, e.B));
                }
                edges = edges.OrderBy(e => e.k).ToList();
                var refs = new List<Reference>();
                if (edgeA != null && (edges.Count == 0 || edges.First().k - rowLo > 5 / MM)) refs.Add(edgeA);
                refs.AddRange(edges.Select(e => e.r));
                if (edgeB != null && (edges.Count == 0 || rowHi - edges.Last().k > 5 / MM)) refs.Add(edgeB);
                return refs;
            }

            var centreMarks = groups.Where(k => k.Key.StartsWith("CENTREMARK|")).SelectMany(k => k.Value).ToList();

            foreach (var cls in rules.ClassOrder.Select(c => c.ToUpperInvariant()))
            {
                foreach (var kv in groups.Where(k => k.Key.StartsWith(cls + "|")).ToList())
                {
                    var items = kv.Value;
                    var fam = kv.Key.Split('|')[1];
                    var famTag = cls.ToLowerInvariant()
                        + (groups.Keys.Count(k => k.StartsWith(cls + "|")) > 1
                            ? "." + new string(fam.Where(char.IsLetterOrDigit).Take(10).ToArray()).ToLowerInvariant()
                            : "");

                    if (cls == "CENTREMARK")
                    {
                        if (!role.Outline) continue;   // centre mark only on plan views
                        foreach (var fi in items)
                        {
                            var c = Centre(fi); if (c == null) continue;
                            var m = c.DotProduct(right); var g = c.DotProduct(up);
                            if (referenced.Contains(fi.Id.Value)) { res.Skipped.Add("centremark: already dimensioned"); continue; }
                            var rH = CentreRef(doc, fi, view, right); var rV = CentreRef(doc, fi, view, up);
                            if (rH == null || rV == null) res.Failed.Add("centremark: no reference " + (rH == null ? "H" : "") + (rV == null ? "V" : ""));
                            if (edgeH0 != null && rH != null) MakeDim("centremark_H", cls, new List<Reference> { edgeH0, rH }, right, up, Inside(g), Math.Max(hMax - hMin, 1.0) * 0.55, 0, null);
                            if (edgeV0 != null && rV != null) MakeDim("centremark_V", cls, new List<Reference> { edgeV0, rV }, up, right, Inside(m), Math.Max(vMax - vMin, 1.0) * 0.55, 0, null);
                        }
                        continue;
                    }

                    foreach (var axis in new[] { "H", "V" })
                    {
                        var mdir = axis == "H" ? right : up; var gdir = axis == "H" ? up : right;
                        double lo = axis == "H" ? hMin : vMin, hi = axis == "H" ? hMax : vMax;
                        double glo = axis == "H" ? vMin : hMin, ghi = axis == "H" ? vMax : hMax;
                        var edgeA0 = axis == "H" ? edgeH0 : edgeV0;
                        var extentHalf = Math.Max(hi - lo, 1.0) * 0.55;
                        var pushBase = (ghi - glo) * 0.5;
                        if (cls == "FERRULE" && axis == "V") continue;   // inserts: horizontal rows only
                        if (cls == "COUPLER" && axis == "H") continue;   // couplers: vertical chain only
                        if (cls == "CP" && axis == "H") continue;        // plates: vertical chains only
                        var pts = items.Select(fi => new { fi, c = Centre(fi) }).Where(x => x.c != null)
                            .Select(x => new Item { Fi = x.fi, M = x.c.DotProduct(mdir), G = x.c.DotProduct(gdir) })
                            .OrderBy(x => x.G).ToList();
                        if (pts.Count == 0) continue;

                        if (cls == "BRACE" && axis == "V")
                        {
                            // one single dim from the outer bottom edge to each brace row, right side
                            foreach (var x in pts.GroupBy(p => Math.Round(p.M * MM / 5)).Select(g => g.First()).Where(p => p.M - lo > 5 / MM).OrderBy(p => p.M))
                            {
                                if (referenced.Contains(x.Fi.Id.Value)) { res.Skipped.Add(famTag + "_V_locate: already dimensioned"); continue; }
                                if (edgeA0 == null) break;
                                MakeDim(famTag + "_V_locate", cls, new List<Reference> { edgeA0, CentreRef(doc, x.Fi, view, mdir) }, mdir, gdir,
                                    Balance(PreferredSide(cls, axis) ?? NearestV(x.G, glo, ghi)), extentHalf, pushBase, null);
                            }
                            continue;
                        }

                        var rows = new List<List<Item>>();
                        if (cls == "GROUT" || cls == "VOIDTUBE" || (cls == "LIFTER" && axis == "H") || cls == "BRACE")
                        {
                            // one chain per outline segment: members bounded by the same pair of outline faces
                            foreach (var grp in pts.GroupBy(x =>
                            {
                                var a = EdgeFor(axis, x.G, x.M, true); var b = EdgeFor(axis, x.G, x.M, false);
                                return Math.Round((a.k - lo) * MM) + "|" + Math.Round((b.k - lo) * MM);
                            }))
                                rows.Add(grp.OrderBy(x => x.M).ToList());
                        }
                        else if (pts.Count <= 4 || cls == "LIFTER") rows.Add(pts);
                        else
                        {
                            var cur = new List<Item> { pts[0] };
                            for (int i = 1; i < pts.Count; i++)
                            {
                                if (pts[i].G - cur.Last().G > tolFt) { rows.Add(cur); cur = new List<Item>(); }
                                cur.Add(pts[i]);
                            }
                            rows.Add(cur);
                        }

                        int rowIdx = 0;
                        foreach (var row0 in rows)
                        {
                            rowIdx++;
                            var row = row0.GroupBy(x => Math.Round(x.M * MM / 5)).Select(g => g.First())
                                .Where(x => x.M - lo > 5 / MM && hi - x.M > 5 / MM).OrderBy(x => x.M).ToList();
                            if (row.Count < 2) continue;
                            var label = famTag + "_" + axis + "_row" + rowIdx;
                            if (row.Count(x => referenced.Contains(x.Fi.Id.Value)) >= Math.Min(2, row.Count))
                            {
                                res.Skipped.Add(label + ": already dimensioned");
                                continue;
                            }
                            var gAvg = row.Average(x => x.G);
                            var eA = EdgeFor(axis, gAvg, row.First().M, true);
                            var eB = EdgeFor(axis, gAvg, row.Last().M, false);
                            var edgeA = eA.r; var edgeB = eB.r; var rowLo = eA.k; var rowHi = eB.k;
                            var pref = PreferredSide(cls, axis);
                            var side = pref == "INSIDE" ? Inside(gAvg)
                                : Balance(pref ?? (axis == "H" ? NearestH(gAvg, glo, ghi) : NearestV(gAvg, glo, ghi)));

                            if (cls == "CP")
                            {
                                var edges = new List<double>();
                                foreach (var x in row) { var e = EdgeRefs(doc, x.Fi, view, mdir); if (e.A != null) edges.Add(e.Ka); if (e.B != null) edges.Add(e.Kb); }
                                edges.Sort();
                                bool overlap = false;
                                for (int i = 1; i < edges.Count; i++) if ((edges[i] - edges[i - 1]) * MM < 60) overlap = true;
                                if (overlap && row.Select(x => x.Fi.Symbol?.FamilyName).Distinct().Count() > 1)
                                {
                                    int fIdx = 0;   // plates of two families on one column (both faces): one chain per family
                                    foreach (var fg in row.GroupBy(x => x.Fi.Symbol?.FamilyName))
                                        MakeDim(label + "." + (++fIdx), cls, PlateChain(fg, mdir, rowLo, rowHi, edgeA, edgeB), mdir, gdir, side, extentHalf, pushBase, null);
                                    continue;
                                }
                                MakeDim(label, cls, PlateChain(row, mdir, rowLo, rowHi, edgeA, edgeB), mdir, gdir, side, extentHalf, pushBase, null);
                                continue;
                            }

                            var refs = new List<Reference>();
                            if (edgeA != null) refs.Add(edgeA);
                            string ov = null;
                            bool grouped = false;
                            if (cls == "FERRULE" && row.Count >= rules.FerruleMinCount)
                            {
                                var gaps = new List<double>();
                                for (int i = 1; i < row.Count; i++) gaps.Add((row[i].M - row[i - 1].M) * MM);
                                if (gaps.Max() - gaps.Min() <= rules.PitchToleranceMm)
                                {
                                    refs.Add(CentreRef(doc, row.First().Fi, view, mdir));
                                    refs.Add(CentreRef(doc, row.Last().Fi, view, mdir));
                                    ov = (row.Count - 1) + " @ " + Math.Round(gaps.Average());
                                    grouped = true;
                                }
                                else if (!role.FerruleListUneven)
                                {
                                    res.Skipped.Add(label + ": ferrule row of " + row.Count + " at uneven pitch; not chained (project convention)");
                                    continue;
                                }
                            }
                            if (!grouped)
                            {
                                var chain = row.Select(x => (k: x.M, r: CentreRef(doc, x.Fi, view, mdir))).ToList();
                                if (cls == "LIFTER")   // the panel centre mark sits inside the lifter chain
                                    foreach (var mk in centreMarks)
                                    {
                                        var c0 = Centre(mk); var rr = CentreRef(doc, mk, view, mdir);
                                        if (c0 != null && rr != null) chain.Add((c0.DotProduct(mdir), rr));
                                    }
                                foreach (var x in chain.OrderBy(x => x.k)) refs.Add(x.r);
                            }
                            if (edgeB != null) refs.Add(edgeB);
                            MakeDim(label, cls, refs, mdir, gdir, side, extentHalf, pushBase, ov);
                        }
                    }
                }
            }

            // ---- panel outline dims: chamfer slivers, profile chains per side, overall total -------------------
            if (rules.OverallByPlanner && role.Outline)
            {
                foreach (var axis in new[] { "H", "V" })
                {
                    var mdir = axis == "H" ? right : up; var gdir = axis == "H" ? up : right;
                    double lo = axis == "H" ? hMin : vMin, hi = axis == "H" ? hMax : vMax;
                    double glo = axis == "H" ? vMin : hMin, ghi = axis == "H" ? vMax : hMax;
                    var faces = axis == "H" ? facesH : facesV;
                    if (faces.Count < 2) { res.Failed.Add("overall_" + axis + ": panel faces " + faces.Count); continue; }
                    var ol = axis == "H" ? outlineH : outlineV;
                    var side = axis == "H" ? "TOP" : "LEFT";
                    var oa = axis == "H" ? edgeH0 : edgeV0; var ob = axis == "H" ? edgeH1 : edgeV1;
                    var extentHalf = Math.Max(hi - lo, 1.0) * 0.55;
                    var pushBase = (ghi - glo) * 0.5;

                    bool existingOverall = false;
                    foreach (var d in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
                    {
                        try
                        {
                            if (d.NumberOfSegments != 0 || !d.Value.HasValue) continue;
                            if (!(d.Curve is Line cv) || Math.Abs(cv.Direction.DotProduct(mdir)) < 0.9) continue;
                            if (Math.Abs(d.Value.Value - (hi - lo)) * MM < 5) { existingOverall = true; break; }
                        }
                        catch { }
                    }
                    if (existingOverall) { res.Skipped.Add("overall_" + axis + ": already dimensioned"); continue; }

                    // chamfer / rebate at the ends: "30 | 6612" on the overall side
                    bool NearEnd(double k) => (k - lo) * MM >= 5 && (k - lo) * MM < 100 || (hi - k) * MM >= 5 && (hi - k) * MM < 100;
                    var slivers = faces.Where(f => NearEnd(f.K)).GroupBy(f => Math.Round(f.K * MM)).Select(g => g.OrderByDescending(f => f.Area).First()).OrderBy(f => f.K).ToList();
                    if (slivers.Count > 0)
                    {
                        var ch = new List<Reference>();
                        if (oa != null) ch.Add(oa);
                        ch.AddRange(slivers.Select(f => f.R));
                        if (ob != null) ch.Add(ob);
                        if (ch.Count >= 2) MakeDim("chamfer_" + axis, "PROFILE", ch, mdir, gdir, side, extentHalf, pushBase, null);
                    }
                    var olClean = ol.Where(f => !NearEnd(f.K)).ToList();
                    var gMid = (glo + ghi) / 2;
                    bool Full(OutlineFace f) => (f.Gmax - f.Gmin) > (ghi - glo) * 0.9;
                    List<OutlineFace> Prune(IEnumerable<OutlineFace> sel)
                    {
                        var pr = new List<OutlineFace>();
                        foreach (var f in sel.OrderBy(f => f.K)) if (pr.Count == 0 || (f.K - pr.Last().K) * MM >= 20) pr.Add(f);
                        return pr;
                    }
                    var extremes = olClean.Where(f => Math.Abs(f.K - lo) * MM < 5 || Math.Abs(f.K - hi) * MM < 5).ToList();
                    var fulls = olClean.Where(Full).ToList();
                    var anyPartial = false;
                    foreach (var half in new[] { "low", "high" })
                    {
                        var partial = olClean.Where(f => !Full(f) && (half == "low" ? (f.Gmin + f.Gmax) / 2 < gMid : (f.Gmin + f.Gmax) / 2 >= gMid)).ToList();
                        if (partial.Count == 0) continue;
                        anyPartial = true;
                        var chain = Prune(partial.Concat(fulls).Concat(extremes));
                        if (chain.Count <= 2) continue;
                        var pside = axis == "H" ? (half == "low" ? "BOTTOM" : "TOP") : (half == "low" ? "LEFT" : "RIGHT");
                        MakeDim("profile_" + axis + "_" + half, "PROFILE", chain.Select(f => f.R).ToList(), mdir, gdir, pside, extentHalf, pushBase, null);
                    }
                    if (!anyPartial)
                    {
                        var fullChain = Prune(fulls.Concat(extremes));
                        if (fullChain.Count > 2)
                            MakeDim("profile_" + axis, "PROFILE", fullChain.Select(f => f.R).ToList(), mdir, gdir, side, extentHalf, pushBase, null);
                    }
                    if (oa == null || ob == null) { res.Failed.Add("overall_" + axis + ": no two panel faces"); continue; }
                    MakeDim("overall_" + axis, "OVERALL", new List<Reference> { oa, ob }, mdir, gdir, side, extentHalf, pushBase, null);
                }
            }
            return res;
        }
    }
}
