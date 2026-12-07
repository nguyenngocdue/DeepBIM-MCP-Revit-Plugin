using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    /// <summary>
    /// Marks annotations managed by plan/apply commands via ExtensibleStorage.
    /// Ownership key stays stable when callout text or tube count changes.
    /// </summary>
    public static class AnnotationOwnership
    {
        public const string VendorId = "DeepBim";
        public const string SchemaName = "PrecastAnnotationOwnership";
        private static readonly Guid SchemaGuid = new("a6e2c0f1-8b4d-4f2a-9c71-0d5e6f7a8b9c");

        private const string FieldKey = "OwnershipKey";
        private const string FieldScope = "Scope";
        private const string FieldViewUid = "ViewUniqueId";
        private const string FieldFeature = "Feature";
        private const string FieldRowId = "RowId";

        public static Schema GetOrCreateSchema()
        {
            var existing = Schema.Lookup(SchemaGuid);
            if (existing != null) return existing;

            var builder = new SchemaBuilder(SchemaGuid);
            builder.SetSchemaName(SchemaName);
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.SetVendorId(VendorId);
            builder.AddSimpleField(FieldKey, typeof(string));
            builder.AddSimpleField(FieldScope, typeof(string));
            builder.AddSimpleField(FieldViewUid, typeof(string));
            builder.AddSimpleField(FieldFeature, typeof(string));
            builder.AddSimpleField(FieldRowId, typeof(string));
            return builder.Finish();
        }

        public static void Write(Element element, string ownershipKey, string scope, string viewUid, string feature, string rowId)
        {
            if (element == null || string.IsNullOrWhiteSpace(ownershipKey)) return;
            var schema = GetOrCreateSchema();
            var entity = new Entity(schema);
            entity.Set(FieldKey, ownershipKey ?? "");
            entity.Set(FieldScope, scope ?? "");
            entity.Set(FieldViewUid, viewUid ?? "");
            entity.Set(FieldFeature, feature ?? "");
            entity.Set(FieldRowId, rowId ?? "");
            element.SetEntity(entity);
        }

        public static string ReadKey(Element element)
        {
            if (element == null) return null;
            var schema = Schema.Lookup(SchemaGuid);
            if (schema == null) return null;
            var entity = element.GetEntity(schema);
            if (!entity.IsValid()) return null;
            return entity.Get<string>(FieldKey);
        }

        public static bool IsManaged(Element element) => !string.IsNullOrEmpty(ReadKey(element));

        public static string BuildDimOwnershipKey(string viewUid, string feature, string axis, IEnumerable<string> refStableReps) =>
            AnnotationOwnershipKeys.BuildDimOwnershipKey(viewUid, feature, axis, refStableReps);

        public static string BuildCalloutOwnershipKey(
            string viewUid,
            string feature,
            CalloutGroupKey group,
            IEnumerable<string> linkedInstanceUniqueIds = null) =>
            AnnotationOwnershipKeys.BuildCalloutOwnershipKey(viewUid, feature, group, linkedInstanceUniqueIds);

        public static Element FindManagedByKey(Document doc, View view, string ownershipKey)
        {
            if (doc == null || view == null || string.IsNullOrEmpty(ownershipKey)) return null;
            var dims = new FilteredElementCollector(doc, view.Id)
                .WherePasses(new ElementClassFilter(typeof(Dimension))).ToElements();
            var notes = new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).ToElements();
            var curves = new FilteredElementCollector(doc, view.Id).OfClass(typeof(CurveElement)).ToElements()
                .Where(e => e is DetailLine || e is DetailCurve);
            return FindManagedByKey(ownershipKey, dims, notes, curves);
        }

        public static Element FindManagedByKey(
            string ownershipKey,
            IEnumerable<Element> dimensions,
            IEnumerable<Element> textNotes,
            IEnumerable<Element> detailCurves)
        {
            if (string.IsNullOrEmpty(ownershipKey)) return null;
            foreach (var el in (dimensions ?? Enumerable.Empty<Element>())
                         .Concat(textNotes ?? Enumerable.Empty<Element>())
                         .Concat(detailCurves ?? Enumerable.Empty<Element>()))
            {
                if (el == null) continue;
                if (string.Equals(ReadKey(el), ownershipKey, StringComparison.Ordinal))
                    return el;
            }
            return null;
        }

        public static bool ManualDimEquivalent(Dimension dim, DimRowPlan row, double tolMm)
        {
            if (dim == null || row?.ExpectedSegmentsMm == null || row.ExpectedSegmentsMm.Count == 0)
                return false;
            try
            {
                var segs = ReadSegmentValuesMm(dim);
                return PrecastAnnotationUnits.SegmentsMatch(row.ExpectedSegmentsMm, segs, tolMm, out _);
            }
            catch
            {
                return false;
            }
        }

        public static List<double> ReadSegmentValuesMm(Dimension dim)
        {
            var values = new List<double>();
            if (dim == null) return values;
            try
            {
                var segments = dim.Segments;
                if (segments != null && segments.Size > 0)
                {
                    foreach (DimensionSegment seg in segments)
                        values.Add(PrecastAnnotationUnits.FeetToMm(seg.Value ?? 0));
                    return values;
                }
            }
            catch
            {
                /* fall through */
            }

            try
            {
                if (dim.Value.HasValue)
                    values.Add(PrecastAnnotationUnits.FeetToMm(dim.Value.Value));
            }
            catch
            {
                /* ignore */
            }
            return values;
        }
    }
}
