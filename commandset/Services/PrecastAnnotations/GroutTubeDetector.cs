using Autodesk.Revit.DB;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public sealed class GroutTubeInstance
    {
        public FamilyInstance Instance { get; set; }
        public string FamilyName { get; set; }
        public string SymbolName { get; set; }
        public XYZ Center { get; set; }
        public double? DiameterMm { get; set; }
        public double? LengthMm { get; set; }
        public string Face { get; set; }
        public Reference CenterRefAlong { get; set; }
        public string MissingRefDirection { get; set; }
    }

    public sealed class GroutTubeRow
    {
        public string Axis { get; set; } // H or V in view
        public XYZ MeasureDir { get; set; }
        public XYZ OffsetDir { get; set; }
        public double RowKey { get; set; } // position along offset
        public List<GroutTubeInstance> Tubes { get; set; } = new();
    }

    public static class GroutTubeDetector
    {
        // Heuristic name tokens — configurable project maps can extend later.
        private static readonly string[] FamilyTokens =
        {
            "GROUT", "VOID TUBE", "VOID_TUBE", "VOID TUBE", "GTUBE", "GROUT TUBE", "GROUTTUBE"
        };

        public static bool IsGroutFamily(string familyName, string typeName = null)
        {
            var s = ((familyName ?? "") + " " + (typeName ?? "")).ToUpperInvariant();
            if (s.IndexOf("LIFTER", StringComparison.Ordinal) >= 0) return false;
            if (s.IndexOf("FERRULE", StringComparison.Ordinal) >= 0) return false;
            foreach (var t in FamilyTokens)
            {
                if (s.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        public static List<GroutTubeInstance> FindInAssembly(Document doc, AssemblyInstance assembly)
        {
            var list = new List<GroutTubeInstance>();
            if (doc == null || assembly == null) return list;

            foreach (var id in assembly.GetMemberIds())
            {
                var fi = doc.GetElement(id) as FamilyInstance;
                if (fi == null) continue;
                var fam = fi.Symbol?.FamilyName ?? "";
                var sym = fi.Symbol?.Name ?? "";
                if (!IsGroutFamily(fam, sym)) continue;

                var center = GetCenter(fi);
                var tube = new GroutTubeInstance
                {
                    Instance = fi,
                    FamilyName = fam,
                    SymbolName = sym,
                    Center = center,
                    DiameterMm = ReadDiameterMm(fi),
                    LengthMm = ReadLengthMm(fi),
                    Face = ReadFace(fi)
                };
                list.Add(tube);
            }

            return list;
        }

        public static List<GroutTubeRow> GroupIntoRows(
            IReadOnlyList<GroutTubeInstance> tubes,
            View view,
            double rowTolMm = 80)
        {
            var rows = new List<GroutTubeRow>();
            if (tubes == null || tubes.Count == 0 || view == null) return rows;

            var right = view.RightDirection.Normalize();
            var up = view.UpDirection.Normalize();
            var tol = PrecastAnnotationUnits.MmToFeet(rowTolMm);

            // Prefer horizontal chains (along Right).
            var byV = tubes
                .Where(t => t.Center != null)
                .GroupBy(t => (int)Math.Round(t.Center.DotProduct(up) / tol))
                .OrderBy(g => g.Key)
                .ToList();

            foreach (var g in byV)
            {
                var ordered = g.OrderBy(t => t.Center.DotProduct(right)).ToList();
                foreach (var t in ordered)
                    t.CenterRefAlong = TryCenterReference(t.Instance, right, out var miss) ?? t.CenterRefAlong;

                rows.Add(new GroutTubeRow
                {
                    Axis = "H",
                    MeasureDir = right,
                    OffsetDir = up,
                    RowKey = ordered.Average(t => t.Center.DotProduct(up)),
                    Tubes = ordered
                });
            }

            // If a single row spans almost no horizontal distance, also consider vertical grouping.
            if (rows.Count == 1 && rows[0].Tubes.Count >= 2)
            {
                var spanH = rows[0].Tubes.Max(t => t.Center.DotProduct(right)) -
                            rows[0].Tubes.Min(t => t.Center.DotProduct(right));
                var spanV = rows[0].Tubes.Max(t => t.Center.DotProduct(up)) -
                            rows[0].Tubes.Min(t => t.Center.DotProduct(up));
                if (spanV > spanH * 1.5)
                {
                    rows.Clear();
                    var byU = tubes
                        .Where(t => t.Center != null)
                        .GroupBy(t => (int)Math.Round(t.Center.DotProduct(right) / tol))
                        .OrderBy(g => g.Key);
                    foreach (var g in byU)
                    {
                        var ordered = g.OrderBy(t => t.Center.DotProduct(up)).ToList();
                        foreach (var t in ordered)
                            t.CenterRefAlong = TryCenterReference(t.Instance, up, out _);
                        rows.Add(new GroutTubeRow
                        {
                            Axis = "V",
                            MeasureDir = up,
                            OffsetDir = right,
                            RowKey = ordered.Average(t => t.Center.DotProduct(right)),
                            Tubes = ordered
                        });
                    }
                }
            }
            else
            {
                // Ensure refs for H rows
                foreach (var row in rows)
                foreach (var t in row.Tubes)
                {
                    if (t.CenterRefAlong != null) continue;
                    t.CenterRefAlong = TryCenterReference(t.Instance, row.MeasureDir, out var miss);
                    if (t.CenterRefAlong == null)
                        t.MissingRefDirection = miss;
                }
            }

            return rows;
        }

        public static Reference TryCenterReference(FamilyInstance fi, XYZ measureDir, out string missing)
        {
            missing = null;
            if (fi == null || measureDir == null) return null;
            measureDir = measureDir.Normalize();

            // Prefer the reference plane whose normal aligns with measure direction.
            var candidates = new (FamilyInstanceReferenceType type, string label)[]
            {
                (FamilyInstanceReferenceType.CenterLeftRight, "CenterLeftRight"),
                (FamilyInstanceReferenceType.CenterFrontBack, "CenterFrontBack"),
                (FamilyInstanceReferenceType.CenterElevation, "CenterElevation")
            };

            Reference best = null;
            double bestAlign = 0;
            var available = new List<string>();

            foreach (var (type, label) in candidates)
            {
                IList<Reference> refs;
                try { refs = fi.GetReferences(type); }
                catch { continue; }
                if (refs == null || refs.Count == 0) continue;
                available.Add(label);
                // Without plane normal, pick LR for horizontal-ish view measure against right,
                // FB/Elevation as fallback. Score by name heuristics relative to measure.
                double score = 0.5;
                if (type == FamilyInstanceReferenceType.CenterLeftRight)
                    score = Math.Abs(measureDir.DotProduct(XYZ.BasisX)) + Math.Abs(measureDir.DotProduct(XYZ.BasisY));
                else if (type == FamilyInstanceReferenceType.CenterElevation)
                    score = Math.Abs(measureDir.DotProduct(XYZ.BasisZ)) + 0.2;
                else
                    score = 0.6;

                if (score >= bestAlign)
                {
                    bestAlign = score;
                    best = refs[0];
                }
            }

            if (best == null)
                missing = available.Count == 0
                    ? "no FamilyInstanceReferenceType center planes"
                    : "center planes present but none usable for measure " + measureDir;

            return best;
        }

        private static XYZ GetCenter(FamilyInstance fi)
        {
            if (fi.Location is LocationPoint lp) return lp.Point;
            var bb = fi.get_BoundingBox(null);
            return bb == null ? null : (bb.Min + bb.Max) * 0.5;
        }

        private static double? ReadDiameterMm(FamilyInstance fi)
        {
            // Prefer type/family naming used by HPCE (Ø70 / T70). Short params like "d"
            // are ambiguous and previously produced wrong values (e.g. ~66 instead of 70).
            var sym = ((fi.Symbol?.Name ?? "") + " " + (fi.Symbol?.FamilyName ?? "")).Trim();
            var m = System.Text.RegularExpressions.Regex.Match(sym, @"[Ø⌀ø]\s*(\d{2,3})");
            if (m.Success && double.TryParse(m.Groups[1].Value, out var fromName)) return fromName;
            m = System.Text.RegularExpressions.Regex.Match(sym, @"\bT(\d{2,3})\b");
            if (m.Success && double.TryParse(m.Groups[1].Value, out fromName)) return fromName;
            m = System.Text.RegularExpressions.Regex.Match(sym, @"(\d{2,3})\s*mm", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && double.TryParse(m.Groups[1].Value, out fromName)) return fromName;

            foreach (var name in new[] { "Diameter", "DIA", "Tube Diameter", "GROUT_DIA" })
            {
                var p = FindParam(fi, name);
                if (p != null && p.StorageType == StorageType.Double && p.HasValue)
                {
                    var mm = PrecastAnnotationUnits.FeetToMm(p.AsDouble());
                    if (mm >= 10 && mm <= 500) return mm;
                }
            }

            return null;
        }

        private static double? ReadLengthMm(FamilyInstance fi)
        {
            var sym = fi.Symbol?.Name ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(sym, @"(\d{3,4})\s*L\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && double.TryParse(m.Groups[1].Value, out var fromName)) return fromName;

            foreach (var name in new[] { "Length", "Tube Length", "GROUT_LENGTH" })
            {
                var p = FindParam(fi, name);
                if (p != null && p.StorageType == StorageType.Double && p.HasValue)
                {
                    var mm = PrecastAnnotationUnits.FeetToMm(p.AsDouble());
                    if (mm >= 50 && mm <= 10000) return mm;
                }
            }
            return null;
        }

        private static string ReadFace(FamilyInstance fi)
        {
            var sym = ((fi.Symbol?.Name ?? "") + " " + (fi.Symbol?.FamilyName ?? "")).ToUpperInvariant();
            if (System.Text.RegularExpressions.Regex.IsMatch(sym, @"\bNF\b")) return "NF";
            if (System.Text.RegularExpressions.Regex.IsMatch(sym, @"\bFF\b")) return "FF";
            if (System.Text.RegularExpressions.Regex.IsMatch(sym, @"\bCENTRAL\b|\bCENTER\b")) return "CENTRAL";

            foreach (var name in new[] { "Face", "Side", "NF/FF", "Location" })
            {
                var p = FindParam(fi, name);
                if (p == null || p.StorageType != StorageType.String) continue;
                var v = p.AsString();
                if (string.IsNullOrWhiteSpace(v)) continue;
                v = v.Trim().ToUpperInvariant();
                if (v is "NF" or "FF" or "CENTRAL" or "CENTER" or "C")
                    return v == "C" || v == "CENTER" ? "CENTRAL" : v;
            }
            return null;
        }

        private static Parameter FindParam(Element el, string name)
        {
            try
            {
                var p = el.LookupParameter(name);
                if (p != null) return p;
                if (el is FamilyInstance fi)
                {
                    p = fi.Symbol?.LookupParameter(name);
                    if (p != null) return p;
                }
            }
            catch
            {
                /* ignore */
            }
            return null;
        }

        public static StableRefDto ToStableRef(Document doc, GroutTubeInstance tube, string role)
        {
            if (tube?.Instance == null) return null;
            var r = tube.CenterRefAlong;
            return new StableRefDto
            {
                ElementUniqueId = tube.Instance.UniqueId,
                ElementId = tube.Instance.Id.GetValue(),
                StableRepresentation = r?.ConvertToStableRepresentation(doc),
                Role = role,
                FamilyName = tube.FamilyName,
                SymbolName = tube.SymbolName,
                ApproximatePointMm = PrecastGeometry.ToMm(tube.Center)
            };
        }
    }
}
