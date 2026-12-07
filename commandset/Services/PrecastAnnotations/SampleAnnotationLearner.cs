using Autodesk.Revit.DB;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public sealed class LearnedDimPattern
    {
        public string Axis { get; set; }
        public string Side { get; set; }
        public double OffsetOutMm { get; set; }
        public string OffsetBasis { get; set; } = "model";
        public string DimensionTypeName { get; set; }
        public int SegmentCount { get; set; }
        public SampleProvenance Provenance { get; set; }
        public double Score { get; set; }
    }

    public sealed class LearnedCalloutPattern
    {
        public string Text { get; set; }
        public string TextNoteTypeName { get; set; }
        public double RotationRad { get; set; }
        public string SideHint { get; set; }
        public List<(XYZ start, XYZ end)> LeaderLines { get; set; } = new();
        public SampleProvenance Provenance { get; set; }
        public double Score { get; set; }
    }

    public static class SampleAnnotationLearner
    {
        public static List<SampleViewRef> FindPlanSamples(
            Document doc,
            View targetView,
            AssemblyInstance targetAssembly,
            IReadOnlyList<GroutTubeInstance> targetTubes,
            IList<long> forcedSampleViewIds)
        {
            var results = new List<SampleViewRef>();
            if (doc == null) return results;

            var candidates = new List<View>();
            if (forcedSampleViewIds != null && forcedSampleViewIds.Count > 0)
            {
                foreach (var id in forcedSampleViewIds)
                {
                    var v = doc.GetElement(new ElementId(id)) as View;
                    if (v != null) candidates.Add(v);
                }
            }
            else
            {
                foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
                {
                    if (v.IsTemplate) continue;
                    if (targetView != null && v.Id == targetView.Id) continue;
                    if (v.AssociatedAssemblyInstanceId == ElementId.InvalidElementId) continue;
                    // Cheap name prefilter — avoid opening every assembly view for collectors.
                    var n = (v.Name ?? "").ToUpperInvariant();
                    if (!(n.Contains("PLAN") || n.Contains("AS CAST"))) continue;
                    candidates.Add(v);
                }
            }

            // Document-scoped collectors once — FilteredElementCollector(doc, viewId) forces view graphics.
            var dimsByView = new Dictionary<long, int>();
            foreach (var dim in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                try
                {
                    var vid = dim.OwnerViewId?.GetValue() ?? -1;
                    if (vid < 0) continue;
                    dimsByView.TryGetValue(vid, out var c);
                    dimsByView[vid] = c + 1;
                }
                catch { /* ignore */ }
            }

            var groutNotesByView = new Dictionary<long, int>();
            foreach (var note in new FilteredElementCollector(doc).OfClass(typeof(TextNote)).Cast<TextNote>())
            {
                try
                {
                    if (!GroutCalloutText.LooksLikeGroutNote(note.Text)) continue;
                    var vid = note.OwnerViewId?.GetValue() ?? -1;
                    if (vid < 0) continue;
                    groutNotesByView.TryGetValue(vid, out var c);
                    groutNotesByView[vid] = c + 1;
                }
                catch { /* ignore */ }
            }

            var targetFamilies = new HashSet<string>(
                (targetTubes ?? Array.Empty<GroutTubeInstance>()).Select(t => t.FamilyName ?? ""),
                StringComparer.OrdinalIgnoreCase);
            var targetMark = targetAssembly?.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "";

            // Cap work: score cheap signals first, deep-learn only top samples later.
            const int maxCandidates = 40;
            if (forcedSampleViewIds == null && candidates.Count > maxCandidates)
                candidates = candidates.Take(maxCandidates).ToList();

            foreach (var v in candidates)
            {
                var viewKey = v.Id.GetValue();
                dimsByView.TryGetValue(viewKey, out var dimCount);
                groutNotesByView.TryGetValue(viewKey, out var groutNoteCount);

                // Lightweight role gate: name + assembly association (skip full ViewRoleResolver peer scan).
                var name = (v.Name ?? "").ToUpperInvariant();
                var looksPlan = name.Contains("PLAN") || name.Contains("AS CAST");
                if (!looksPlan && forcedSampleViewIds == null)
                    continue;

                var asm = doc.GetElement(v.AssociatedAssemblyInstanceId) as AssemblyInstance;
                var mark = asm?.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "";
                var tubes = GroutTubeDetector.FindInAssembly(doc, asm);
                if (tubes.Count == 0 && forcedSampleViewIds == null) continue;

                if (dimCount == 0 && groutNoteCount == 0 && forcedSampleViewIds == null) continue;

                double score = 0;
                var evidence = new List<string>();
                var famOverlap = tubes.Select(t => t.FamilyName).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count(f => targetFamilies.Contains(f));
                score += famOverlap * 2.0;
                if (famOverlap > 0) evidence.Add($"family overlap={famOverlap}");

                if (Math.Abs(tubes.Count - (targetTubes?.Count ?? 0)) <= 1)
                {
                    score += 1.0;
                    evidence.Add("similar tube count");
                }

                if (!string.IsNullOrEmpty(targetMark) && !string.IsNullOrEmpty(mark) &&
                    ShareToken(targetMark, mark))
                {
                    score += 0.5;
                    evidence.Add("mark token affinity");
                }

                score += Math.Min(3, dimCount) * 0.3;
                score += groutNoteCount * 0.8;
                if (groutNoteCount > 0) evidence.Add($"grout notes={groutNoteCount}");

                var sheetNumber = FindSheetNumber(doc, v);
                results.Add(new SampleViewRef
                {
                    ViewUniqueId = v.UniqueId,
                    ViewId = viewKey,
                    ViewName = v.Name,
                    AssemblyMark = mark,
                    SheetNumber = sheetNumber,
                    Score = score,
                    Reason = string.Join("; ", evidence),
                    Evidence = evidence
                });
            }

            return results.OrderByDescending(r => r.Score).Take(5).ToList();
        }

        public static LearnedDimPattern LearnGroutChain(
            Document doc,
            SampleViewRef sample,
            View targetView)
        {
            if (doc == null || sample?.ViewId == null) return null;
            var view = doc.GetElement(new ElementId(sample.ViewId.Value)) as View;
            if (view == null) return null;

            var asm = doc.GetElement(view.AssociatedAssemblyInstanceId) as AssemblyInstance;
            var tubes = GroutTubeDetector.FindInAssembly(doc, asm);
            var tubeIds = new HashSet<long>(tubes.Select(t => t.Instance.Id.GetValue()));

            Dimension best = null;
            int bestScore = -1;
            foreach (var dim in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                int hit = 0;
                int refs = 0;
                try
                {
                    var ra = dim.References;
                    if (ra == null) continue;
                    for (int i = 0; i < ra.Size; i++)
                    {
                        refs++;
                        var el = doc.GetElement(ra.get_Item(i));
                        // Reference may be on host or family; ElementId from reference
                        var id = ra.get_Item(i).ElementId;
                        if (tubeIds.Contains(id.GetValue())) hit++;
                    }
                }
                catch
                {
                    continue;
                }

                if (hit < 1 || refs < 3) continue;
                var score = hit * 10 + refs;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = dim;
                }
            }

            if (best == null)
            {
                // Fallback: longest chain dim near panel.
                foreach (var dim in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
                {
                    try
                    {
                        var segs = best?.Segments;
                        var n = dim.References?.Size ?? 0;
                        if (n >= 3 && n > bestScore)
                        {
                            bestScore = n;
                            best = dim;
                        }
                    }
                    catch { /* ignore */ }
                }
            }

            if (best == null) return null;

            var host = PrecastGeometry.FindPanelHost(doc, asm);
            var right = view.RightDirection.Normalize();
            var up = view.UpDirection.Normalize();
            var curve = best.Curve;
            XYZ measure = null;
            if (curve is Line line)
                measure = line.Direction.Normalize();

            string axis = "H";
            XYZ offsetDir = up;
            double offsetSign = 1;
            if (measure != null)
            {
                if (Math.Abs(measure.DotProduct(right)) >= Math.Abs(measure.DotProduct(up)))
                {
                    axis = "H";
                    offsetDir = up;
                }
                else
                {
                    axis = "V";
                    offsetDir = right;
                }
            }

            double offsetMm = 1200;
            string side = axis == "H" ? "TOP" : "RIGHT";
            if (host != null && curve != null)
            {
                var mid = curve.Evaluate(0.5, true);
                var bb = host.get_BoundingBox(view) ?? host.get_BoundingBox(null);
                if (bb != null)
                {
                    var panelMid = (bb.Min + bb.Max) * 0.5;
                    var delta = (mid - panelMid).DotProduct(offsetDir);
                    offsetSign = delta >= 0 ? 1 : -1;
                    side = axis == "H"
                        ? (offsetSign > 0 ? "TOP" : "BOTTOM")
                        : (offsetSign > 0 ? "RIGHT" : "LEFT");
                    var half = Math.Abs((bb.Max - bb.Min).DotProduct(offsetDir)) * 0.5;
                    offsetMm = PrecastAnnotationUnits.FeetToMm(Math.Abs(delta) - half);
                    if (offsetMm < 50) offsetMm = 1200;
                }
            }

            return new LearnedDimPattern
            {
                Axis = axis,
                Side = side,
                OffsetOutMm = offsetMm,
                OffsetBasis = "model",
                DimensionTypeName = best.DimensionType?.Name,
                SegmentCount = Math.Max(0, (best.References?.Size ?? 1) - 1),
                Score = sample.Score,
                Provenance = new SampleProvenance
                {
                    SampleViewUniqueId = view.UniqueId,
                    SampleViewName = view.Name,
                    SampleAnnotationId = best.Id.GetValue(),
                    SampleAnnotationUniqueId = best.UniqueId,
                    Notes = "grout chain from sample references"
                }
            };
        }

        public static LearnedCalloutPattern LearnGroutCallout(Document doc, SampleViewRef sample)
        {
            if (doc == null || sample?.ViewId == null) return null;
            var view = doc.GetElement(new ElementId(sample.ViewId.Value)) as View;
            if (view == null) return null;

            var notes = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(TextNote))
                .Cast<TextNote>()
                .Where(n => GroutCalloutText.LooksLikeGroutNote(n.Text))
                .ToList();
            if (notes.Count == 0) return null;

            var note = notes.OrderByDescending(n => n.Text?.Length ?? 0).First();
            var leaders = new List<(XYZ, XYZ)>();
            var noteBb = note.get_BoundingBox(view);
            var noteCenter = noteBb == null ? note.Coord : (noteBb.Min + noteBb.Max) * 0.5;

            foreach (var line in new FilteredElementCollector(doc, view.Id).OfClass(typeof(CurveElement)).Cast<CurveElement>())
            {
                if (line is not DetailLine dl) continue;
                if (dl.GeometryCurve is not Line l) continue;
                var a = l.GetEndPoint(0);
                var b = l.GetEndPoint(1);
                var nearNote = DistPointSeg(noteCenter, a, b) < PrecastAnnotationUnits.MmToFeet(800);
                var len = a.DistanceTo(b);
                if (!nearNote || len < PrecastAnnotationUnits.MmToFeet(20)) continue;
                // Ambiguity guard: only keep short-ish leaders near text.
                if (len > PrecastAnnotationUnits.MmToFeet(2500)) continue;
                leaders.Add((a, b));
            }

            // If too many candidate lines, treat as ambiguous — caller may issue.
            if (leaders.Count > 3)
                leaders.Clear();

            return new LearnedCalloutPattern
            {
                Text = note.Text,
                TextNoteTypeName = note.TextNoteType?.Name,
                RotationRad = 0,
                SideHint = "RIGHT",
                LeaderLines = leaders,
                Score = sample.Score,
                Provenance = new SampleProvenance
                {
                    SampleViewUniqueId = view.UniqueId,
                    SampleViewName = view.Name,
                    SampleAnnotationId = note.Id.GetValue(),
                    SampleAnnotationUniqueId = note.UniqueId,
                    Notes = leaders.Count == 0 ? "text only; leader ambiguous or absent" : "text+leader"
                }
            };
        }

        private static double DistPointSeg(XYZ p, XYZ a, XYZ b)
        {
            var ab = b - a;
            var t = Math.Max(0, Math.Min(1, (p - a).DotProduct(ab) / Math.Max(1e-9, ab.DotProduct(ab))));
            var q = a + ab * t;
            return p.DistanceTo(q);
        }

        private static string FindSheetNumber(Document doc, View view)
        {
            foreach (var vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                if (vp.ViewId != view.Id) continue;
                var sheet = doc.GetElement(vp.SheetId) as ViewSheet;
                if (sheet != null) return sheet.SheetNumber;
            }
            return null;
        }

        private static bool ShareToken(string a, string b)
        {
            string Token(string s)
            {
                var m = System.Text.RegularExpressions.Regex.Match(s ?? "", @"[A-Z]{2,}\d{0,3}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return m.Success ? m.Value.ToUpperInvariant() : null;
            }
            var ta = Token(a);
            var tb = Token(b);
            return ta != null && tb != null && ta == tb;
        }
    }
}
