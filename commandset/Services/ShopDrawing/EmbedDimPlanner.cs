using System.IO;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// Embed-aware dimension chains for precast shop-drawing views (ElementIQ conventions, confirmed 2026-12-07):
    ///  - FERRULE rows: >= FerruleMinCount at an even pitch -> one 3-segment dim [panel edge, first, last, panel edge]
    ///    whose middle segment reads "N @ pitch" (ValueOverride); fewer / uneven -> every ferrule, centre to centre.
    ///  - CP (cast-in plates): panel edge -> plate face -> plate face -> ... -> panel edge (edge to edge).
    ///  - TUBE (grout / void tubes) and LIFTER: panel edge -> centre -> centre ... -> panel edge, every item.
    ///  - A class with few members (<= 4) also gets one locating dim across its rows in the other direction.
    /// View-agnostic: rows are built in the view's Right/Up frame, so the same code serves PLAN AS CAST, sections and details.
    /// A panel edge is referenced only where a truly perpendicular panel face sits on the bbox extent
    /// (a sloped / chamfered edge leaves the chain open at that end, like ElementIQ).
    /// </summary>
    public static class EmbedDimPlanner
    {
        private const double MM = 304.8;

        public sealed class Rules
        {
            public int FerruleMinCount { get; set; } = 4;
            public double PitchToleranceMm { get; set; } = 2.0;
            public double RowToleranceMm { get; set; } = 50.0;
            public int LocateMaxMembers { get; set; } = 4;
            public double TierBaseMm { get; set; } = 700.0;   // at 1:30, scaled by view.Scale / 30
            public double TierStepMm { get; set; } = 350.0;
            public double ReferenceScale { get; set; } = 30.0;
            /// <summary>After this many chains on a side, further chains go to the emptier opposite side.</summary>
            public int BalanceAfterTiers { get; set; } = 2;
            /// <summary>class -> family-name fragments (upper-case contains / starts-with via "^")</summary>
            public Dictionary<string, List<string>> ClassPatterns { get; set; } = DefaultClassPatterns();
            public Dictionary<string, string> StyleByClass { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["FERRULE"] = "4.0 MS GOTHIC SHOP",
                ["TUBE"] = "4.0 MS GOTHIC SHOP",
                ["CP"] = "4.0 MS GOTHIC SHOP CUT",
                ["LIFTER"] = "4.0 MS GOTHIC SHOP CUT"
            };
            /// <summary>class -> TOP / BOTTOM for horizontal rows; absent = nearest panel edge</summary>
            public Dictionary<string, string> PreferredSideByClass { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["FERRULE"] = "BOTTOM",
                ["TUBE"] = "BOTTOM",
                ["LIFTER"] = "TOP"
            };

            public static Dictionary<string, List<string>> DefaultClassPatterns()
            {
                return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["TUBE"] = new List<string> { "GROUT", "VOID TUBE", "VOID_TUBE" },
                    ["CP"] = new List<string> { "^CIP", "CAST-IN PLATE", "CAST IN PLATE" },
                    ["LIFTER"] = new List<string> { "LIFTER" },
                    ["FERRULE"] = new List<string> { "FERRULE", "BRACING" }
                };
            }

            /// <summary>Optional override file: &lt;kb root&gt;/embed-rules.json</summary>
            public static Rules Load(ShopDrawingKbStore.ActiveKb kb)
            {
                var rules = new Rules();
                try
                {
                    var path = kb?.RootPath == null ? null : Path.Combine(kb.RootPath, "embed-rules.json");
                    if (path == null || !File.Exists(path)) return rules;
                    var j = JObject.Parse(File.ReadAllText(path));
                    rules.FerruleMinCount = j["ferruleMinCount"]?.Value<int?>() ?? rules.FerruleMinCount;
                    rules.PitchToleranceMm = j["pitchToleranceMm"]?.Value<double?>() ?? rules.PitchToleranceMm;
                    rules.RowToleranceMm = j["rowToleranceMm"]?.Value<double?>() ?? rules.RowToleranceMm;
                    rules.LocateMaxMembers = j["locateMaxMembers"]?.Value<int?>() ?? rules.LocateMaxMembers;
                    rules.TierBaseMm = j["tierBaseMm"]?.Value<double?>() ?? rules.TierBaseMm;
                    rules.TierStepMm = j["tierStepMm"]?.Value<double?>() ?? rules.TierStepMm;
                    rules.BalanceAfterTiers = j["balanceAfterTiers"]?.Value<int?>() ?? rules.BalanceAfterTiers;
                    if (j["classPatterns"] is JObject cp)
                    {
                        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                        foreach (var p in cp.Properties())
                            map[p.Name] = (p.Value as JArray)?.Select(x => (string)x).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
                        if (map.Count > 0) rules.ClassPatterns = map;
                    }
                    if (j["styleByClass"] is JObject sc)
                        foreach (var p in sc.Properties()) rules.StyleByClass[p.Name] = (string)p.Value;
                    if (j["preferredSideByClass"] is JObject ps)
                        foreach (var p in ps.Properties()) rules.PreferredSideByClass[p.Name] = (string)p.Value;
                }
                catch { /* defaults */ }
                return rules;
            }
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

        public static string Classify(Rules rules, string familyName)
        {
            var f = (familyName ?? "").ToUpperInvariant();
            if (f.Length == 0) return null;
            foreach (var kv in rules.ClassPatterns)
            {
                foreach (var pat in kv.Value)
                {
                    var p = (pat ?? "").ToUpperInvariant();
                    if (p.Length == 0) continue;
                    if (p.StartsWith("^") ? f.StartsWith(p.Substring(1)) : f.Contains(p)) return kv.Key.ToUpperInvariant();
                }
            }
            return null;
        }

        // ----- geometry helpers -------------------------------------------------------------------------

        private struct FaceRef { public double K; public Reference R; public double Area; }

        /// <summary>Planar faces of an element strictly perpendicular to <paramref name="dir"/>, one per plane (largest).</summary>
        private static List<FaceRef> FaceRefs(Element el, View view, XYZ dir)
        {
            var list = new List<FaceRef>();
            var opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = false, View = view };

            void consume(Solid s)
            {
                if (s?.Faces == null) return;
                foreach (Face f in s.Faces)
                {
                    if (!(f is PlanarFace pf) || pf.Reference == null) continue;
                    if (Math.Abs(pf.FaceNormal.DotProduct(dir)) < 0.999) continue;
                    list.Add(new FaceRef { K = pf.Origin.DotProduct(dir), R = pf.Reference, Area = pf.Area });
                }
            }

            var geom = el.get_Geometry(opt);
            if (geom != null)
            {
                foreach (GeometryObject go in geom)
                {
                    if (go is Solid s0) consume(s0);
                    else if (go is GeometryInstance gi)
                    {
                        var ig = gi.GetInstanceGeometry();
                        if (ig != null) foreach (GeometryObject o in ig) if (o is Solid s1) consume(s1);
                    }
                }
            }
            if (list.Count < 2 && el is Wall wall)
            {
                try
                {
                    foreach (var fr in HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior)
                                 .Concat(HostObjectUtils.GetSideFaces(wall, ShellLayerType.Interior)))
                    {
                        if (!(wall.GetGeometryObjectFromReference(fr) is PlanarFace pf)) continue;
                        if (Math.Abs(pf.FaceNormal.DotProduct(dir)) < 0.999) continue;
                        list.Add(new FaceRef { K = pf.Origin.DotProduct(dir), R = fr, Area = pf.Area });
                    }
                }
                catch { /* ignore */ }
            }
            return list.GroupBy(t => Math.Round(t.K * MM))
                .Select(g => g.OrderByDescending(t => t.Area).First())
                .OrderBy(t => t.K)
                .ToList();
        }

        /// <summary>Instance-prefixed reference: geometry refs from GetInstanceGeometry carry no instance and are rejected by dimensions.</summary>
        private static Reference InstRef(Document doc, FamilyInstance fi, Reference geomRef)
        {
            if (geomRef == null) return null;
            var st = geomRef.ConvertToStableRepresentation(doc);
            if (st.Contains(":INSTANCE:")) return geomRef;
            try { return Reference.ParseFromStableRepresentation(doc, fi.UniqueId + ":0:INSTANCE:" + st); }
            catch { return null; }
        }

        private struct LineRef { public XYZ O; public XYZ D; public Reference R; }
        private struct PlaneRef { public XYZ O; public XYZ N; public Reference R; }

        private static (List<LineRef> lines, List<PlaneRef> faces) InstGeom(Document doc, FamilyInstance fi, View view)
        {
            var lines = new List<LineRef>();
            var faces = new List<PlaneRef>();
            var opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = view };
            var geom = fi.get_Geometry(opt);
            if (geom == null) return (lines, faces);
            // only GeometryInstance content: top-level solids of an instance carry references without a face index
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

        private static XYZ Centre(Element el)
        {
            var lp = (el.Location as LocationPoint)?.Point;
            if (lp != null) return lp;
            var bb = el.get_BoundingBox(null);
            return bb == null ? null : (bb.Min + bb.Max) * 0.5;
        }

        /// <summary>Centre reference perpendicular to dir: family centre plane chosen by orientation, else a geometry line through the centre.</summary>
        private static Reference CentreRef(Document doc, FamilyInstance fi, View view, XYZ dir)
        {
            var hand = fi.HandOrientation;
            var facing = fi.FacingOrientation;
            var zed = hand.CrossProduct(facing);
            var order = new List<FamilyInstanceReferenceType>();
            if (Math.Abs(hand.DotProduct(dir)) >= 0.9) order.Add(FamilyInstanceReferenceType.CenterLeftRight);
            if (Math.Abs(facing.DotProduct(dir)) >= 0.9) order.Add(FamilyInstanceReferenceType.CenterFrontBack);
            if (Math.Abs(zed.DotProduct(dir)) >= 0.9) order.Add(FamilyInstanceReferenceType.CenterElevation);
            foreach (var t in order)
            {
                try
                {
                    var arr = fi.GetReferences(t);
                    if (arr != null && arr.Count > 0) return arr[0];
                }
                catch { /* next */ }
            }
            var c = Centre(fi);
            if (c == null) return null;
            var g = InstGeom(doc, fi, view);
            var cm = c.DotProduct(dir);
            var vd = view.ViewDirection;
            var hit = g.lines
                .Where(l => l.R != null && Math.Abs(l.D.DotProduct(dir)) < 0.1 && Math.Abs(l.O.DotProduct(dir) - cm) * MM < 1.0)
                .OrderByDescending(l => Math.Abs(l.D.DotProduct(vd)))   // a line along the view normal reads as a point
                .Select(l => l.R)
                .FirstOrDefault();
            return hit;
        }

        private struct EdgePair { public Reference A; public Reference B; public double Ka; public double Kb; }

        /// <summary>Two outer faces of a plate along dir (edge-to-edge); family Left/Right etc. as fallback.</summary>
        private static EdgePair EdgeRefs(Document doc, FamilyInstance fi, View view, XYZ dir)
        {
            var g = InstGeom(doc, fi, view);
            var fs = g.faces.Where(f => f.R != null && Math.Abs(f.N.DotProduct(dir)) >= 0.999)
                .Select(f => new { k = f.O.DotProduct(dir), f.R })
                .OrderBy(f => f.k).ToList();
            if (fs.Count >= 2)
                return new EdgePair { A = fs.First().R, B = fs.Last().R, Ka = fs.First().k, Kb = fs.Last().k };

            var c0 = Centre(fi);
            var bb0 = fi.get_BoundingBox(null);
            var half = bb0 == null ? 0 : Math.Abs((bb0.Max - bb0.Min).DotProduct(dir)) * 0.5;
            var kc = c0?.DotProduct(dir) ?? 0;
            var hand = fi.HandOrientation;
            var facing = fi.FacingOrientation;
            FamilyInstanceReferenceType ta, tb;
            if (Math.Abs(hand.DotProduct(dir)) >= 0.9) { ta = FamilyInstanceReferenceType.Left; tb = FamilyInstanceReferenceType.Right; }
            else if (Math.Abs(facing.DotProduct(dir)) >= 0.9) { ta = FamilyInstanceReferenceType.Front; tb = FamilyInstanceReferenceType.Back; }
            else { ta = FamilyInstanceReferenceType.Bottom; tb = FamilyInstanceReferenceType.Top; }
            Reference ra = null, rb = null;
            try { var x = fi.GetReferences(ta); if (x != null && x.Count > 0) ra = x[0]; } catch { }
            try { var x = fi.GetReferences(tb); if (x != null && x.Count > 0) rb = x[0]; } catch { }
            return new EdgePair { A = ra, B = rb, Ka = kc - half, Kb = kc + half };
        }

        // ----- main ---------------------------------------------------------------------------------------

        private struct Item { public FamilyInstance Fi; public double M; public double G; }

        /// <summary>
        /// Place embed chains on one view of the assembly. Existing dims are kept; a row already caught by an
        /// existing dim (both ends referenced) is skipped.
        /// </summary>
        public static ViewResult ApplyToView(
            Document doc,
            View view,
            AssemblyInstance asm,
            Element host,
            Rules rules,
            Func<string, DimensionType> resolveStyle)
        {
            var res = new ViewResult { View = view.Name, ViewId = (int)view.Id.Value };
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

            // panel extents from the model bbox; an edge reference exists only where a perpendicular panel face sits on that extent
            var hostBb = host.get_BoundingBox(null);
            if (hostBb == null) { res.Failed.Add("host bbox"); return res; }
            var mid = (hostBb.Min + hostBb.Max) * 0.5;
            var corners = new List<XYZ>();
            foreach (var cx in new[] { hostBb.Min.X, hostBb.Max.X })
                foreach (var cy in new[] { hostBb.Min.Y, hostBb.Max.Y })
                    foreach (var cz in new[] { hostBb.Min.Z, hostBb.Max.Z })
                        corners.Add(new XYZ(cx, cy, cz));
            double hMin = corners.Min(c => c.DotProduct(right)), hMax = corners.Max(c => c.DotProduct(right));
            double vMin = corners.Min(c => c.DotProduct(up)), vMax = corners.Max(c => c.DotProduct(up));
            var facesH = FaceRefs(host, view, right);
            var facesV = FaceRefs(host, view, up);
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

            // visible members, grouped per class + family (rows never mix families)
            var groups = new Dictionary<string, List<FamilyInstance>>();
            foreach (var fi in new FilteredElementCollector(doc, view.Id).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                if (!memberIds.Contains(fi.Id.Value)) continue;
                var cls = Classify(rules, fi.Symbol?.FamilyName);
                if (cls == null) continue;
                var key = cls + "|" + (fi.Symbol?.FamilyName ?? "");
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<FamilyInstance>();
                list.Add(fi);
            }

            var tier = new Dictionary<string, int>();
            // keep the preferred side for the first two chains, then stack on whichever side is emptier (narrow panels get crowded)
            string Balance(string side)
            {
                var opp = side == "TOP" ? "BOTTOM" : side == "BOTTOM" ? "TOP" : side == "LEFT" ? "RIGHT" : "LEFT";
                tier.TryGetValue(side, out var a);
                tier.TryGetValue(opp, out var b);
                return a >= rules.BalanceAfterTiers && b < a ? opp : side;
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
                    tier[side] = t + 1;
                    var sign = (side == "TOP" || side == "RIGHT") ? 1.0 : -1.0;
                    var push = pushBase + (rules.TierBaseMm + rules.TierStepMm * t) * scaleK / MM;
                    var origin = mid + odir * (sign * push);
                    var line = Line.CreateBound(origin - mdir * extentHalf, origin + mdir * extentHalf);
                    var dim = doc.Create.NewDimension(view, line, ra);
                    if (dim == null) { res.Failed.Add(label + ": NewDimension returned null"); return false; }
                    var styleName = rules.StyleByClass.TryGetValue(cls, out var sn) ? sn : "4.0 MS GOTHIC SHOP";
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
                            foreach (DimensionSegment s in dim.Segments)
                                texts.Add(string.IsNullOrEmpty(s.ValueOverride) ? s.ValueString : s.ValueOverride);
                        else texts.Add(dim.ValueString);
                    }
                    catch { }
                    res.Created.Add(new CreatedDim
                    {
                        View = view.Name, Label = label, Class = cls, Side = side, Style = dt?.Name,
                        Refs = refs.Count, Texts = texts, DimId = (int)dim.Id.Value
                    });
                    return true;
                }
                catch (Exception ex)
                {
                    res.Failed.Add(label + ": " + ex.Message);
                    return false;
                }
            }

            // CP chain refs: plate faces edge to edge; a face flush with the panel edge replaces that edge reference
            List<Reference> CpRefs(List<Item> members, XYZ mdir, double lo, double hi, Reference edgeA, Reference edgeB)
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
                if (edgeA != null && (edges.Count == 0 || edges.First().k - lo > 5 / MM)) refs.Add(edgeA);
                refs.AddRange(edges.Select(e => e.r));
                if (edgeB != null && (edges.Count == 0 || hi - edges.Last().k > 5 / MM)) refs.Add(edgeB);
                return refs;
            }

            foreach (var kv in groups)
            {
                var cls = kv.Key.Split('|')[0];
                var fam = kv.Key.Split('|')[1];
                var items = kv.Value;
                var famTag = cls.ToLowerInvariant()
                             + (groups.Keys.Count(k => k.StartsWith(cls + "|")) > 1
                                 ? "." + new string(fam.Where(char.IsLetterOrDigit).Take(10).ToArray()).ToLowerInvariant()
                                 : "");
                var rowsByAxis = new Dictionary<string, List<List<Item>>>();
                var chainMade = new Dictionary<string, bool> { ["H"] = false, ["V"] = false };

                foreach (var axis in new[] { "H", "V" })
                {
                    var mdir = axis == "H" ? right : up;
                    var gdir = axis == "H" ? up : right;
                    double lo = axis == "H" ? hMin : vMin, hi = axis == "H" ? hMax : vMax;
                    double glo = axis == "H" ? vMin : hMin, ghi = axis == "H" ? vMax : hMax;
                    var edgeA = axis == "H" ? edgeH0 : edgeV0;
                    var edgeB = axis == "H" ? edgeH1 : edgeV1;
                    var extentHalf = Math.Max(hi - lo, 1.0) * 0.55;
                    var pushBase = (ghi - glo) * 0.5;

                    var pts = items.Select(fi => new { fi, c = Centre(fi) }).Where(x => x.c != null)
                        .Select(x => new Item { Fi = x.fi, M = x.c.DotProduct(mdir), G = x.c.DotProduct(gdir) })
                        .OrderBy(x => x.G).ToList();
                    var rows = new List<List<Item>>();
                    if (pts.Count == 0) { rowsByAxis[axis] = rows; continue; }
                    if (pts.Count <= rules.LocateMaxMembers) rows.Add(pts);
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
                    rowsByAxis[axis] = rows;

                    int rowIdx = 0;
                    foreach (var row0 in rows)
                    {
                        rowIdx++;
                        var row = row0.GroupBy(x => Math.Round(x.M * MM / 5)).Select(g => g.First())
                            .Where(x => x.M - lo > 5 / MM && hi - x.M > 5 / MM)
                            .OrderBy(x => x.M).ToList();
                        if (row.Count < 2) continue;
                        var label = famTag + "_" + axis + "_row" + rowIdx;
                        // already dimensioned when an existing dim catches both ends (ElementIQ "N @ s" references first + last only)
                        if (row.Count(x => referenced.Contains(x.Fi.Id.Value)) >= Math.Min(2, row.Count))
                        {
                            res.Skipped.Add(label + ": already dimensioned");
                            chainMade[axis] = true;
                            continue;
                        }
                        var gAvg = row.Average(x => x.G);
                        string side = null;
                        if (axis == "H" && rules.PreferredSideByClass.TryGetValue(cls, out var pref)) side = pref?.ToUpperInvariant();
                        if (side == null)
                            side = axis == "H" ? (gAvg > (glo + ghi) / 2 ? "TOP" : "BOTTOM") : (gAvg > (glo + ghi) / 2 ? "RIGHT" : "LEFT");
                        side = Balance(side);

                        List<Reference> refs;
                        string ov = null;
                        if (cls == "CP")
                        {
                            refs = CpRefs(row, mdir, lo, hi, edgeA, edgeB);
                        }
                        else
                        {
                            refs = new List<Reference>();
                            if (edgeA != null) refs.Add(edgeA);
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
                            }
                            if (!grouped) foreach (var x in row) refs.Add(CentreRef(doc, x.Fi, view, mdir));
                            if (edgeB != null) refs.Add(edgeB);
                        }
                        if (MakeDim(label, cls, refs, mdir, gdir, side, extentHalf, pushBase, ov)) chainMade[axis] = true;
                    }
                }

                // locating dim across rows (one representative per row), only for small classes without a chain that way
                foreach (var axis in new[] { "H", "V" })
                {
                    var locAxis = axis == "H" ? "V" : "H";
                    if (chainMade[locAxis]) continue;
                    if (!rowsByAxis.TryGetValue(axis, out var rows) || rows.Count == 0) continue;
                    if (items.Count > rules.LocateMaxMembers) continue;
                    var mdir = axis == "H" ? up : right;
                    var gdir = axis == "H" ? right : up;
                    double lo = axis == "H" ? vMin : hMin, hi = axis == "H" ? vMax : hMax;
                    double glo = axis == "H" ? hMin : vMin, ghi = axis == "H" ? hMax : vMax;
                    var edgeA = axis == "H" ? edgeV0 : edgeH0;
                    var edgeB = axis == "H" ? edgeV1 : edgeH1;
                    var reps = rows.Select(r => r.OrderBy(x => x.M).First())
                        .GroupBy(x => Math.Round(x.G * MM / 5)).Select(g => g.First())
                        .Where(x => x.G - lo > 5 / MM && hi - x.G > 5 / MM)
                        .OrderBy(x => x.G)
                        .Select(x => new Item { Fi = x.Fi, M = x.G, G = x.M })   // swap: measure along gdir of the row pass
                        .ToList();
                    if (reps.Count == 0) continue;
                    var lab = famTag + "_" + locAxis + "_locate";
                    if (reps.All(x => referenced.Contains(x.Fi.Id.Value))) { res.Skipped.Add(lab + ": already dimensioned"); continue; }
                    List<Reference> refs;
                    if (cls == "CP") refs = CpRefs(reps, mdir, lo, hi, edgeA, edgeB);
                    else
                    {
                        refs = new List<Reference>();
                        if (edgeA != null) refs.Add(edgeA);
                        foreach (var x in reps) refs.Add(CentreRef(doc, x.Fi, view, mdir));
                        if (edgeB != null) refs.Add(edgeB);
                    }
                    if (refs.Count < 2) continue;
                    var mAvg = reps.Average(x => x.G);
                    var side = Balance(axis == "H" ? (mAvg > (glo + ghi) / 2 ? "RIGHT" : "LEFT") : (mAvg > (glo + ghi) / 2 ? "TOP" : "BOTTOM"));
                    MakeDim(lab, cls, refs, mdir, gdir, side, Math.Max(hi - lo, 1.0) * 0.55, (ghi - glo) * 0.5, null);
                }
            }
            return res;
        }
    }
}
