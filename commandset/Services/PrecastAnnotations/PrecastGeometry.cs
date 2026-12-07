using Autodesk.Revit.DB;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public sealed class PanelAxes
    {
        public XYZ LengthDir { get; set; }
        public XYZ HeightDir { get; set; }
        public XYZ ThicknessDir { get; set; }
    }

    public sealed class FaceRefKey
    {
        public Reference Reference { get; set; }
        public double Key { get; set; }
        public XYZ Origin { get; set; }
        public XYZ Normal { get; set; }
    }

    public static class PrecastGeometry
    {
        public static Element FindPanelHost(Document doc, AssemblyInstance assembly)
        {
            if (doc == null || assembly == null) return null;
            Element best = null;
            double bestScore = 0;
            foreach (var id in assembly.GetMemberIds())
            {
                var el = doc.GetElement(id);
                if (el == null) continue;
                var catId = el.Category?.Id.GetValue() ?? long.MinValue;
                bool isWall = el is Wall || catId == (long)BuiltInCategory.OST_Walls;
                bool isFloor = el is Floor || catId == (long)BuiltInCategory.OST_Floors;
                // Column / panel assemblies (e.g. 226GFC*) host as Structural Column, not Wall/Floor.
                bool isColumn = catId == (long)BuiltInCategory.OST_StructuralColumns
                                || catId == (long)BuiltInCategory.OST_Columns;
                bool isFraming = catId == (long)BuiltInCategory.OST_StructuralFraming;
                if (!isWall && !isFloor && !isColumn && !isFraming) continue;
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;
                var score = Math.Abs((bb.Max.X - bb.Min.X) * (bb.Max.Y - bb.Min.Y) * (bb.Max.Z - bb.Min.Z));
                if (isWall) score *= 1.25;
                else if (isFloor) score *= 1.15;
                else if (isColumn) score *= 1.1;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = el;
                }
            }
            return best;
        }

        public static PanelAxes TryGetPanelAxes(Element host, View view)
        {
            if (host == null || view == null) return null;
            XYZ length = null;
            XYZ thickness = null;
            XYZ height = XYZ.BasisZ;

            if (host is Wall wall && wall.Location is LocationCurve lc)
            {
                var c = lc.Curve;
                length = (c.GetEndPoint(1) - c.GetEndPoint(0)).Normalize();
                try
                {
                    thickness = wall.Orientation?.Normalize();
                }
                catch
                {
                    thickness = null;
                }
            }

            if (length == null)
            {
                // Fallback from bbox extents projected onto view axes.
                var bb = host.get_BoundingBox(null);
                if (bb == null) return null;
                var right = view.RightDirection.Normalize();
                var up = view.UpDirection.Normalize();
                var vd = view.ViewDirection.Normalize();
                var dx = Math.Abs((bb.Max - bb.Min).DotProduct(XYZ.BasisX));
                var dy = Math.Abs((bb.Max - bb.Min).DotProduct(XYZ.BasisY));
                var dz = Math.Abs((bb.Max - bb.Min).DotProduct(XYZ.BasisZ));
                // Longest horizontal as length.
                length = dx >= dy ? XYZ.BasisX : XYZ.BasisY;
                thickness = dx >= dy ? XYZ.BasisY : XYZ.BasisX;
                height = XYZ.BasisZ;
                // Prefer axes aligned with view when possible.
                if (Math.Abs(right.DotProduct(length)) < Math.Abs(right.DotProduct(thickness)))
                {
                    var tmp = length;
                    length = thickness;
                    thickness = tmp;
                }
                _ = up;
                _ = vd;
                _ = dz;
            }

            if (thickness == null)
                thickness = length.CrossProduct(height).Normalize();
            else
                height = thickness.CrossProduct(length).Normalize();

            return new PanelAxes
            {
                LengthDir = length.Normalize(),
                HeightDir = height.Normalize(),
                ThicknessDir = thickness.Normalize()
            };
        }

        public static List<FaceRefKey> GetPlanarFaceRefsAlong(Element host, View view, XYZ measureDir)
        {
            var list = new List<FaceRefKey>();
            if (host == null || view == null || measureDir == null) return list;
            measureDir = measureDir.Normalize();

            var opt = new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = false,
                View = view
            };

            void consumeSolid(Solid solid)
            {
                if (solid?.Faces == null) return;
                foreach (Face face in solid.Faces)
                {
                    if (face is not PlanarFace pf || pf.Reference == null) continue;
                    if (Math.Abs(pf.FaceNormal.DotProduct(measureDir)) < 0.75) continue;
                    list.Add(new FaceRefKey
                    {
                        Reference = pf.Reference,
                        Key = pf.Origin.DotProduct(measureDir),
                        Origin = pf.Origin,
                        Normal = pf.FaceNormal
                    });
                }
            }

            void walk(GeometryObject go)
            {
                if (go is GeometryInstance gi)
                {
                    // Instance geometry keeps usable references for dimensions (proven in shop-drawing path).
                    var inst = gi.GetInstanceGeometry();
                    if (inst != null)
                        foreach (GeometryObject o in inst) walk(o);
                    return;
                }
                if (go is Solid solid)
                    consumeSolid(solid);
            }

            var geom = host.get_Geometry(opt);
            if (geom != null)
                foreach (GeometryObject go in geom) walk(go);

            if (list.Count < 2 && host is Wall wall)
            {
                try
                {
                    foreach (var faceRef in HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior))
                    {
                        var face = wall.GetGeometryObjectFromReference(faceRef) as PlanarFace;
                        if (face == null) continue;
                        if (Math.Abs(face.FaceNormal.DotProduct(measureDir)) < 0.75) continue;
                        list.Add(new FaceRefKey
                        {
                            Reference = faceRef,
                            Key = face.Origin.DotProduct(measureDir),
                            Origin = face.Origin,
                            Normal = face.FaceNormal
                        });
                    }
                }
                catch
                {
                    /* ignore */
                }
            }

            return list
                .Where(t => t.Reference != null)
                .OrderBy(t => t.Key)
                .GroupBy(t => t.Reference.ConvertToStableRepresentation(host.Document))
                .Select(g => g.First())
                .ToList();
        }

        /// <summary>
        /// Pick the two panel edges that bound the grout row — not always global bbox extrema
        /// (important for stepped panels).
        /// </summary>
        public static (FaceRefKey left, FaceRefKey right) PickEdgesForRow(
            IReadOnlyList<FaceRefKey> facesAlongMeasure,
            IReadOnlyList<double> centerKeysAlongMeasure,
            double clusterTolFeet)
        {
            if (facesAlongMeasure == null || facesAlongMeasure.Count < 2)
                return (null, null);

            if (centerKeysAlongMeasure == null || centerKeysAlongMeasure.Count == 0)
                return (facesAlongMeasure.First(), facesAlongMeasure.Last());

            var minC = centerKeysAlongMeasure.Min();
            var maxC = centerKeysAlongMeasure.Max();
            var pad = Math.Max(clusterTolFeet, PrecastAnnotationUnits.MmToFeet(50));

            // Candidates: faces outside or at the row extents.
            var leftCandidates = facesAlongMeasure.Where(f => f.Key <= minC + pad).ToList();
            var rightCandidates = facesAlongMeasure.Where(f => f.Key >= maxC - pad).ToList();

            FaceRefKey left = leftCandidates.Count > 0
                ? leftCandidates.OrderByDescending(f => f.Key).First()
                : facesAlongMeasure.First();
            FaceRefKey right = rightCandidates.Count > 0
                ? rightCandidates.OrderBy(f => f.Key).First()
                : facesAlongMeasure.Last();

            if (left.Key > right.Key)
                return (facesAlongMeasure.First(), facesAlongMeasure.Last());

            // If the nearest faces collapse (step coinciding with row), fall back to global extrema.
            if (Math.Abs(right.Key - left.Key) < pad * 0.5)
                return (facesAlongMeasure.First(), facesAlongMeasure.Last());

            return (left, right);
        }

        public static XyzDto ToMm(XYZ p) =>
            p == null ? null : new XyzDto(
                PrecastAnnotationUnits.FeetToMm(p.X),
                PrecastAnnotationUnits.FeetToMm(p.Y),
                PrecastAnnotationUnits.FeetToMm(p.Z));

        public static XYZ FromMm(XyzDto p) =>
            p == null ? null : new XYZ(
                PrecastAnnotationUnits.MmToFeet(p.X),
                PrecastAnnotationUnits.MmToFeet(p.Y),
                PrecastAnnotationUnits.MmToFeet(p.Z));

        public static XyzDto ToDto(XYZ p) =>
            p == null ? null : new XyzDto(p.X, p.Y, p.Z);

        public static XYZ FromDto(XyzDto p) =>
            p == null ? null : new XYZ(p.X, p.Y, p.Z);

        public static double ViewScaleDenominator(View view)
        {
            try
            {
                // Scale is like 50 for 1:50
                return view?.Scale > 0 ? view.Scale : 1;
            }
            catch
            {
                return 1;
            }
        }
    }
}
