using Autodesk.Revit.DB;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public static class AnnotationWriter
    {
        public static List<Element> CreateAll(Document doc, View view, AnnotationPlan plan, bool markOwnership)
        {
            var created = new List<Element>();
            if (doc == null || view == null || plan == null) return created;

            foreach (var row in plan.DimRows ?? Enumerable.Empty<DimRowPlan>())
            {
                var dim = CreateDimension(doc, view, row);
                if (dim == null) continue;
                if (markOwnership)
                    AnnotationOwnership.Write(dim, row.OwnershipKey, plan.Scope, plan.TargetViewUniqueId, plan.Feature, row.RowId);
                created.Add(dim);
            }

            foreach (var callout in plan.Callouts ?? Enumerable.Empty<CalloutPlan>())
            {
                var note = CreateTextNote(doc, view, callout);
                if (note != null)
                {
                    if (markOwnership)
                        AnnotationOwnership.Write(note, callout.OwnershipKey, plan.Scope, plan.TargetViewUniqueId, plan.Feature, callout.CalloutId);
                    created.Add(note);
                }

                foreach (var linePlan in callout.Lines ?? Enumerable.Empty<DetailLinePlan>())
                {
                    var line = CreateDetailLine(doc, view, linePlan);
                    if (line == null) continue;
                    if (markOwnership)
                        AnnotationOwnership.Write(line, callout.OwnershipKey + ":line", plan.Scope, plan.TargetViewUniqueId, plan.Feature, callout.CalloutId);
                    created.Add(line);
                }
            }

            return created;
        }

        public static Dimension CreateDimension(Document doc, View view, DimRowPlan row)
        {
            if (row?.References == null || row.References.Count < 2) return null;

            var refs = new ReferenceArray();
            foreach (var dto in row.References)
            {
                var r = ResolveReference(doc, dto);
                if (r == null) return null;
                refs.Append(r);
            }

            var measure = PrecastGeometry.FromDto(row.MeasureDirection)?.Normalize()
                          ?? view.RightDirection.Normalize();
            var offset = PrecastGeometry.FromDto(row.OffsetDirection)?.Normalize()
                         ?? view.UpDirection.Normalize();

            // Build dim line from reference approximate points.
            var pts = row.References
                .Select(r => PrecastGeometry.FromMm(r.ApproximatePointMm))
                .Where(p => p != null)
                .ToList();
            if (pts.Count < 2) return null;

            var mid = pts.Aggregate((a, b) => a + b) / pts.Count;
            var minK = pts.Min(p => p.DotProduct(measure));
            var maxK = pts.Max(p => p.DotProduct(measure));
            var half = Math.Max((maxK - minK) * 0.55, PrecastAnnotationUnits.MmToFeet(100));

            double offsetFeet = PrecastAnnotationUnits.MmToFeet(row.OffsetOutMm);
            if (string.Equals(row.OffsetBasis, "paper", StringComparison.OrdinalIgnoreCase))
                offsetFeet = PrecastAnnotationUnits.PaperMmToModelFeet(row.OffsetOutMm, PrecastGeometry.ViewScaleDenominator(view));

            // Push outside span along offset from panel mid of refs projected.
            var origin = mid + offset * (row.OffsetSign * offsetFeet);
            if (row.LineOriginMm != null)
                origin = PrecastGeometry.FromMm(row.LineOriginMm);

            var p0 = origin - measure * half;
            var p1 = origin + measure * half;
            var line = Line.CreateBound(p0, p1);

            var dim = doc.Create.NewDimension(view, line, refs);
            if (dim == null) return null;

            if (!string.IsNullOrWhiteSpace(row.DimensionTypeName))
            {
                var dt = new FilteredElementCollector(doc)
                    .OfClass(typeof(DimensionType))
                    .Cast<DimensionType>()
                    .FirstOrDefault(t => string.Equals(t.Name, row.DimensionTypeName, StringComparison.OrdinalIgnoreCase));
                if (dt != null)
                {
                    try { dim.DimensionType = dt; } catch { /* keep default */ }
                }
            }

            return dim;
        }

        public static TextNote CreateTextNote(Document doc, View view, CalloutPlan callout)
        {
            if (callout == null || string.IsNullOrWhiteSpace(callout.Text)) return null;
            var pos = PrecastGeometry.FromMm(callout.PositionMm);
            if (pos == null) return null;

            ElementId typeId = ElementId.InvalidElementId;
            if (!string.IsNullOrWhiteSpace(callout.TextNoteTypeName))
            {
                var t = new FilteredElementCollector(doc)
                    .OfClass(typeof(TextNoteType))
                    .Cast<TextNoteType>()
                    .FirstOrDefault(x => string.Equals(x.Name, callout.TextNoteTypeName, StringComparison.OrdinalIgnoreCase));
                if (t != null) typeId = t.Id;
            }

            if (typeId == ElementId.InvalidElementId)
            {
                var any = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).FirstElementId();
                typeId = any;
            }

            var opts = new TextNoteOptions();
            var note = TextNote.Create(doc, view.Id, pos, callout.Text, typeId);
            return note;
        }

        public static DetailCurve CreateDetailLine(Document doc, View view, DetailLinePlan linePlan)
        {
            if (linePlan?.StartMm == null || linePlan.EndMm == null) return null;
            var a = PrecastGeometry.FromMm(linePlan.StartMm);
            var b = PrecastGeometry.FromMm(linePlan.EndMm);
            if (a == null || b == null || a.DistanceTo(b) < 1e-9) return null;
            var curve = Line.CreateBound(a, b);
            return doc.Create.NewDetailCurve(view, curve);
        }

        public static Reference ResolveReference(Document doc, StableRefDto dto)
        {
            if (doc == null || dto == null) return null;
            if (!string.IsNullOrWhiteSpace(dto.StableRepresentation))
            {
                try
                {
                    return Reference.ParseFromStableRepresentation(doc, dto.StableRepresentation);
                }
                catch
                {
                    /* fall through */
                }
            }

            Element el = null;
            if (!string.IsNullOrWhiteSpace(dto.ElementUniqueId))
                el = doc.GetElement(dto.ElementUniqueId);
            else if (dto.ElementId.HasValue)
                el = doc.GetElement(new ElementId(dto.ElementId.Value));

            if (el is FamilyInstance fi)
            {
                var measure = XYZ.BasisX;
                return GroutTubeDetector.TryCenterReference(fi, measure, out _);
            }

            return null;
        }
    }
}
