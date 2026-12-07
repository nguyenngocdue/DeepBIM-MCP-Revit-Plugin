using Autodesk.Revit.DB;
using RevitMCPCommandSet.Models.PrecastAnnotations;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public static class AnnotationPreviewService
    {
        /// <summary>
        /// Validate plan without forcing Revit "Generating graphics".
        /// Default: geometry-only checks (no create / no Regenerate).
        /// Optional API mode creates dimensions only, never callouts, and never calls Document.Regenerate.
        /// </summary>
        public static PreviewProof PreviewAndRollback(
            Document doc,
            View view,
            AnnotationPlan plan,
            bool forceApiPreview = false)
        {
            var proof = new PreviewProof { RolledBack = true, LayoutNotes = new List<string>() };
            if (doc == null || view == null || plan == null) return proof;

            proof.LayoutNotes.Add(
                "Layout collision checks use element bounding boxes only; overlapping leaders/text with acute angles may be missed.");

            if (!forceApiPreview)
            {
                ValidateGeometryOnly(plan, proof);
                proof.LayoutNotes.Add(
                    "Preview mode=geometry (no temporary elements, no Document.Regenerate). Pass forceApiPreview=true for API create+rollback.");
                return proof;
            }

            return PreviewApiCreateDimsOnly(doc, view, plan, proof);
        }

        private static void ValidateGeometryOnly(AnnotationPlan plan, PreviewProof proof)
        {
            proof.CreatedTempCount = 0;
            foreach (var row in plan.DimRows ?? Enumerable.Empty<DimRowPlan>())
            {
                var expected = row.ExpectedSegmentsMm?.ToList() ?? new List<double>();
                var fromPoints = ComputeSegmentsFromApproxPoints(row);
                var check = new SegmentCheck
                {
                    RowId = row.RowId,
                    ExpectedMm = expected,
                    ActualMm = fromPoints,
                    ToleranceMm = 3.0
                };

                if (expected.Count == 0 && fromPoints.Count == 0)
                {
                    check.Matched = row.References != null && row.References.Count >= 2;
                    check.Message = check.Matched
                        ? "geometry: refs present; no segment lengths to compare"
                        : "geometry: insufficient references";
                }
                else
                {
                    check.Matched = PrecastAnnotationUnits.SegmentsMatch(
                        expected, fromPoints, check.ToleranceMm, out var reversed);
                    check.Reversed = reversed;
                    check.Message = check.Matched
                        ? (reversed ? "geometry matched (reversed)" : "geometry matched")
                        : "geometry segment mismatch";
                }

                proof.SegmentChecks.Add(check);
            }
        }

        private static List<double> ComputeSegmentsFromApproxPoints(DimRowPlan row)
        {
            var values = new List<double>();
            var pts = row.References?
                .Select(r => PrecastGeometry.FromMm(r.ApproximatePointMm))
                .Where(p => p != null)
                .ToList() ?? new List<XYZ>();
            if (pts.Count < 2) return values;

            var measure = PrecastGeometry.FromDto(row.MeasureDirection)?.Normalize();
            for (int i = 1; i < pts.Count; i++)
            {
                var delta = pts[i] - pts[i - 1];
                var dist = measure == null
                    ? delta.GetLength()
                    : Math.Abs(delta.DotProduct(measure));
                values.Add(Math.Round(PrecastAnnotationUnits.FeetToMm(dist), 1));
            }
            return values;
        }

        private static PreviewProof PreviewApiCreateDimsOnly(
            Document doc,
            View view,
            AnnotationPlan plan,
            PreviewProof proof)
        {
            proof.LayoutNotes.Add(
                "Preview mode=api: creates temporary dimensions only (no TextNote/DetailCurve), no Document.Regenerate.");

            using var tg = new TransactionGroup(doc, "plan_precast_annotations preview");
            tg.Start();
            try
            {
                using (var tx = new Transaction(doc, "preview dimensions only"))
                {
                    // Avoid regenerating open views / graphics pipeline.
                    var opts = tx.GetFailureHandlingOptions();
                    opts.SetClearAfterRollback(true);
                    tx.SetFailureHandlingOptions(opts);
                    tx.Start();

                    var created = new List<Dimension>();
                    foreach (var row in plan.DimRows ?? Enumerable.Empty<DimRowPlan>())
                    {
                        try
                        {
                            var dim = AnnotationWriter.CreateDimension(doc, view, row);
                            if (dim != null) created.Add(dim);
                        }
                        catch (Exception ex)
                        {
                            proof.SegmentChecks.Add(new SegmentCheck
                            {
                                RowId = row.RowId,
                                ExpectedMm = row.ExpectedSegmentsMm?.ToList() ?? new List<double>(),
                                Matched = false,
                                Message = "create failed: " + ex.Message,
                                ToleranceMm = 3.0
                            });
                        }
                    }

                    proof.CreatedTempCount = created.Count;
                    // Intentionally no Document.Regenerate() — that floods "Generating graphics".

                    int idx = 0;
                    foreach (var row in plan.DimRows ?? Enumerable.Empty<DimRowPlan>())
                    {
                        if (proof.SegmentChecks.Any(c => c.RowId == row.RowId && c.Message?.StartsWith("create failed") == true))
                        {
                            idx++;
                            continue;
                        }

                        var check = new SegmentCheck
                        {
                            RowId = row.RowId,
                            ExpectedMm = row.ExpectedSegmentsMm?.ToList() ?? new List<double>(),
                            ToleranceMm = 3.0
                        };

                        Dimension dim = null;
                        if (idx < created.Count) dim = created[idx];
                        idx++;

                        if (dim != null)
                        {
                            check.ActualMm = AnnotationOwnership.ReadSegmentValuesMm(dim);
                            if (check.ActualMm.Count == 0)
                            {
                                // Fall back to geometry if API value not populated without regenerate.
                                check.ActualMm = ComputeSegmentsFromApproxPoints(row);
                                check.Matched = PrecastAnnotationUnits.SegmentsMatch(
                                    check.ExpectedMm, check.ActualMm, check.ToleranceMm, out var rev);
                                check.Reversed = rev;
                                check.Message = check.Matched
                                    ? "api created; segment values read via geometry fallback"
                                    : "api created; could not validate segments without regenerate";
                            }
                            else
                            {
                                check.Matched = PrecastAnnotationUnits.SegmentsMatch(
                                    check.ExpectedMm, check.ActualMm, check.ToleranceMm, out var reversed);
                                check.Reversed = reversed;
                                check.Message = check.Matched
                                    ? (reversed ? "matched (reversed segment order)" : "matched")
                                    : "segment mismatch";
                            }
                        }
                        else
                        {
                            check.Matched = false;
                            check.Message = "preview dimension not created";
                        }

                        proof.SegmentChecks.Add(check);
                    }

                    tx.RollBack();
                }

                tg.RollBack();
                proof.RolledBack = true;
            }
            catch (Exception ex)
            {
                try { tg.RollBack(); } catch { /* ignore */ }
                proof.RolledBack = true;
                proof.LayoutNotes.Add("preview failed: " + ex.Message);
            }

            return proof;
        }
    }
}
