using System.IO;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// Cold-start DIM pattern from panel geometry (k-NN over geometry-dims-v0 dataset).
    /// Independent of project mark prefixes (226 / 219 / GFP001).
    /// </summary>
    public static class GeoDimPatternResolver
    {
        private static readonly object Gate = new object();
        private static JArray _samples;
        private static string _loadedPath;

        public static string DatasetPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DeepBim-MCP",
                "dim-dataset",
                "combined-geometry-dims.json");
        }

        public static bool DatasetAvailable()
        {
            try { return File.Exists(DatasetPath()); }
            catch { return false; }
        }

        public static JObject Resolve(
            Document doc,
            ElementId assemblyId,
            ShopDrawingKbStore.ActiveKb kb,
            int k = 7)
        {
            var geom = MeasureAssemblyGeometry(doc, assemblyId);
            if (geom == null) return null;
            return ResolveFromGeometry(geom, kb, doc, k);
        }

        public static JObject ResolveFromGeometry(
            JObject geom,
            ShopDrawingKbStore.ActiveKb kb,
            Document doc,
            int k = 7,
            string excludeSheet = null)
        {
            var corpus = LoadSamples();
            if (corpus == null || corpus.Count == 0) return null;

            var q = Feat(geom);
            var scored = new List<(double d, JObject s)>();
            foreach (var tok in corpus)
            {
                if (tok is not JObject s) continue;
                if ((s["dimCount"]?.Value<int?>() ?? 0) <= 0) continue;
                if (!string.IsNullOrEmpty(excludeSheet)
                    && string.Equals((string)s["sheetNumber"], excludeSheet, StringComparison.OrdinalIgnoreCase))
                    continue;
                var g = s["geometry"] as JObject;
                if (g == null) continue;
                scored.Add((Dist(q, Feat(g)), s));
            }
            scored.Sort((a, b) => a.d.CompareTo(b.d));
            if (scored.Count == 0) return null;

            var top = scored.Take(Math.Max(1, k)).ToList();
            var neighbors = top.Select(t => t.s).ToList();
            var dists = top.Select(t => t.d).ToList();
            var slots = AggregateSlots(neighbors, dists);
            RemapStylesAndOffsets(slots, doc, kb);

            var roleHist = new JObject();
            var styleHist = new JObject();
            foreach (var n in neighbors)
            {
                foreach (var d in (n["dims"] as JArray) ?? new JArray())
                {
                    if (d is not JObject jd) continue;
                    var role = (string)jd["role"] ?? "?";
                    roleHist[role] = (roleHist[role]?.Value<int>() ?? 0) + 1;
                    var st = (string)jd["style"];
                    if (!string.IsNullOrWhiteSpace(st))
                        styleHist[st] = (styleHist[st]?.Value<int>() ?? 0) + 1;
                }
            }

            var dimCounts = neighbors.Select(n => n["dimCount"]?.Value<double?>() ?? 0).Where(x => x > 0).ToList();
            return new JObject
            {
                ["familyId"] = "geo-knn",
                ["resolveMode"] = "geometry-knn",
                ["viewRole"] = "PLAN_AS_CAST",
                ["aliases"] = new JArray("PLAN", "PLAN AS CAST", "PLAN AS CAST1"),
                ["dimsPerViewMedian"] = dimCounts.Count > 0 ? Median(dimCounts) : 16,
                ["roleHistogram"] = roleHist,
                ["styleHistogram"] = styleHist,
                ["slots"] = slots,
                ["neighborSheets"] = new JArray(top.Select(t => new JObject
                {
                    ["sheetNumber"] = t.s["sheetNumber"],
                    ["projectId"] = t.s["projectId"],
                    ["markTokenHint"] = t.s["markTokenHint"],
                    ["distance"] = Math.Round(t.d, 4)
                })),
                ["queryGeometry"] = geom
            };
        }

        public static JObject MeasureAssemblyGeometry(Document doc, ElementId assemblyId)
        {
            if (assemblyId == null || assemblyId == ElementId.InvalidElementId) return null;
            var asm = doc.GetElement(assemblyId) as AssemblyInstance;
            if (asm == null) return null;

            int walls = 0, openings = 0, embeds = 0, members = 0;
            double? minX = null, minY = null, minZ = null, maxX = null, maxY = null, maxZ = null;
            foreach (var mid in asm.GetMemberIds())
            {
                members++;
                var el = doc.GetElement(mid);
                if (el == null) continue;
                var cat = el.Category?.Id.Value ?? -1;
                if (cat == (long)BuiltInCategory.OST_Walls) walls++;
                else if (cat == (long)BuiltInCategory.OST_SWallRectOpening
                         || cat == (long)BuiltInCategory.OST_Windows
                         || cat == (long)BuiltInCategory.OST_Doors) openings++;
                else if (cat == (long)BuiltInCategory.OST_GenericModel) embeds++;

                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;
                minX = minX.HasValue ? Math.Min(minX.Value, bb.Min.X) : bb.Min.X;
                minY = minY.HasValue ? Math.Min(minY.Value, bb.Min.Y) : bb.Min.Y;
                minZ = minZ.HasValue ? Math.Min(minZ.Value, bb.Min.Z) : bb.Min.Z;
                maxX = maxX.HasValue ? Math.Max(maxX.Value, bb.Max.X) : bb.Max.X;
                maxY = maxY.HasValue ? Math.Max(maxY.Value, bb.Max.Y) : bb.Max.Y;
                maxZ = maxZ.HasValue ? Math.Max(maxZ.Value, bb.Max.Z) : bb.Max.Z;
            }
            if (!minX.HasValue) return null;

            double Mm(double ft) => Math.Round(ft * 304.8, 1);
            var dims = new[]
            {
                Mm(maxX.Value - minX.Value),
                Mm(maxY.Value - minY.Value),
                Mm(maxZ.Value - minZ.Value)
            }.OrderByDescending(x => x).ToArray();
            var w = dims[0];
            var h = dims[1];
            var t = dims[2];
            return new JObject
            {
                ["widthMm"] = w,
                ["heightMm"] = h,
                ["thicknessMm"] = t,
                ["aspect"] = h > 1 ? Math.Round(w / h, 3) : 0,
                ["walls"] = walls,
                ["openings"] = openings,
                ["embeds"] = embeds,
                ["members"] = members
            };
        }

        private static JArray LoadSamples()
        {
            lock (Gate)
            {
                var path = DatasetPath();
                if (_samples != null && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
                    return _samples;
                if (!File.Exists(path)) return null;
                try
                {
                    var root = JObject.Parse(File.ReadAllText(path));
                    _samples = root["samples"] as JArray ?? new JArray();
                    _loadedPath = path;
                    return _samples;
                }
                catch
                {
                    return null;
                }
            }
        }

        private static Dictionary<string, double> Feat(JObject g)
        {
            double W() => Math.Max(g["widthMm"]?.Value<double?>() ?? 1, 1);
            double H() => Math.Max(g["heightMm"]?.Value<double?>() ?? 1, 1);
            double T() => Math.Max(g["thicknessMm"]?.Value<double?>() ?? 1, 1);
            var openings = Math.Min(g["openings"]?.Value<double?>() ?? 0, 6);
            var embeds = (int)(g["embeds"]?.Value<double?>() ?? 0);
            double embedsBin = embeds <= 5 ? 0 : embeds <= 20 ? 1 : embeds <= 50 ? 2 : 3;
            var aspect = g["aspect"]?.Value<double?>() ?? (W() / H());
            return new Dictionary<string, double>
            {
                ["logW"] = Math.Log10(W()),
                ["logH"] = Math.Log10(H()),
                ["logT"] = Math.Log10(T()),
                ["aspect"] = aspect,
                ["openings"] = openings,
                ["embedsBin"] = embedsBin
            };
        }

        private static double Dist(Dictionary<string, double> a, Dictionary<string, double> b)
        {
            // scales aligned with Python build-geo-dim-patterns.py
            double[] scales = { 1, 1, 1, 2, 1.5, 1 };
            string[] keys = { "logW", "logH", "logT", "aspect", "openings", "embedsBin" };
            double s = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                var d = (a[keys[i]] - b[keys[i]]) / scales[i];
                s += d * d;
            }
            return Math.Sqrt(s);
        }

        private static string InferAxis(JObject d)
        {
            var ax = ((string)d["axis"] ?? "").ToUpperInvariant();
            if (ax == "H" || ax == "V") return ax;
            var side = ((string)d["side"] ?? "").ToUpperInvariant();
            if (side == "TOP" || side == "BOTTOM") return "H";
            if (side == "LEFT" || side == "RIGHT") return "V";
            return "?";
        }

        private static (string side, double? off, string style) PrimaryOverall(JObject sample, string axis)
        {
            string bestSide = null;
            double bestOff = -1;
            string bestStyle = null;
            foreach (var tok in (sample["dims"] as JArray) ?? new JArray())
            {
                if (tok is not JObject d) continue;
                if (!string.Equals((string)d["role"], "OVERALL_OR_LARGE", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (InferAxis(d) != axis) continue;
                var side = (string)d["side"];
                if (string.IsNullOrWhiteSpace(side)) continue;
                var off = d["offsetOutMm"]?.Value<double?>() ?? -1;
                if (off >= bestOff)
                {
                    bestOff = off;
                    bestSide = side;
                    bestStyle = (string)d["style"];
                }
            }
            return (bestSide, bestOff >= 0 ? bestOff : (double?)null, bestStyle);
        }

        private static JArray AggregateSlots(List<JObject> neighbors, List<double> dists)
        {
            var weights = dists.Select(d => 1.0 / (d + 0.05)).ToList();
            var hSides = new List<(string v, double w)>();
            var hOffs = new List<(double v, double w)>();
            var hStyles = new List<(string v, double w)>();
            var vSides = new List<(string v, double w)>();
            var vOffs = new List<(double v, double w)>();
            var vStyles = new List<(string v, double w)>();

            for (int i = 0; i < neighbors.Count; i++)
            {
                var w = weights[i];
                var (hs, ho, hst) = PrimaryOverall(neighbors[i], "H");
                if (hs != null) hSides.Add((hs, w));
                if (ho.HasValue) hOffs.Add((ho.Value, w));
                if (!string.IsNullOrWhiteSpace(hst)) hStyles.Add((hst, w));
                var (vs, vo, vst) = PrimaryOverall(neighbors[i], "V");
                if (vs != null) vSides.Add((vs, w));
                if (vo.HasValue) vOffs.Add((vo.Value, w));
                if (!string.IsNullOrWhiteSpace(vst)) vStyles.Add((vst, w));
            }

            return new JArray
            {
                new JObject
                {
                    ["id"] = "overall_h",
                    ["role"] = "OVERALL_OR_LARGE",
                    ["axis"] = "H",
                    ["style"] = WeightedMode(hStyles) ?? "6.0 MS GOTHIC SHOP",
                    ["side"] = WeightedMode(hSides) ?? "BOTTOM",
                    ["offsetOutMm"] = WeightedMedian(hOffs) ?? 2000.0,
                    ["anchor"] = "panel_edge",
                    ["required"] = true
                },
                new JObject
                {
                    ["id"] = "overall_v",
                    ["role"] = "OVERALL_OR_LARGE",
                    ["axis"] = "V",
                    ["style"] = WeightedMode(vStyles) ?? "6.0 MS GOTHIC SHOP",
                    ["side"] = WeightedMode(vSides) ?? "RIGHT",
                    ["offsetOutMm"] = WeightedMedian(vOffs) ?? 2000.0,
                    ["anchor"] = "panel_edge",
                    ["required"] = true
                }
            };
        }

        /// <summary>
        /// Map foreign styles (Arial Narrow etc.) onto DimensionTypes present in the target project
        /// and bump tiny offsets toward KB plan-rule median.
        /// </summary>
        public static void RemapStylesAndOffsets(JArray slots, Document doc, ShopDrawingKbStore.ActiveKb kb)
        {
            var types = new FilteredElementCollector(doc)
                .OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .Select(t => t.Name ?? "")
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var allow = ShopDrawingKbStore.StyleAllowList(kb);
            var ruleMedian = kb?.PlanRules?["offsetMmByRole"]?["OVERALL_OR_LARGE"]?["median"]?.Value<double?>()
                             ?? 2063.5;

            string PickOverallStyle(string requested)
            {
                var req = requested ?? "";
                // Exact
                var exact = types.FirstOrDefault(t => string.Equals(t, req, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;

                // Prefer shop/gothic overall-looking types in project
                string[] prefs =
                {
                    "6.0 MS GOTHIC SHOP", "4.0 MS GOTHIC SHOP",
                    "4.0 ARIAL NARROW", "2.5 MS ARIAL NARROW",
                    "6.0 MS GOTHIC", "4.0 MS GOTHIC"
                };
                foreach (var p in prefs)
                {
                    var hit = types.FirstOrDefault(t => string.Equals(t, p, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) return hit;
                }

                var shop = types.FirstOrDefault(t =>
                    t.IndexOf("SHOP", StringComparison.OrdinalIgnoreCase) >= 0
                    && (t.StartsWith("6.", StringComparison.Ordinal) || t.StartsWith("4.", StringComparison.Ordinal)));
                if (shop != null) return shop;

                shop = types.FirstOrDefault(t => allow.Contains(t));
                if (shop != null) return shop;

                return types.FirstOrDefault(t => t.IndexOf("SHOP", StringComparison.OrdinalIgnoreCase) >= 0)
                       ?? types.FirstOrDefault()
                       ?? req;
            }

            foreach (var tok in slots)
            {
                if (tok is not JObject slot) continue;
                var style = (string)slot["style"];
                var mapped = PickOverallStyle(style);
                slot["style"] = mapped;
                if (!string.Equals(style, mapped, StringComparison.OrdinalIgnoreCase))
                    slot["styleMappedFrom"] = style;

                var off = slot["offsetOutMm"]?.Value<double?>();
                var foreignTiny = style != null
                    && style.IndexOf("ARIAL", StringComparison.OrdinalIgnoreCase) >= 0
                    && off.HasValue && off.Value < 900;
                var missingInDoc = style != null
                    && !types.Any(t => string.Equals(t, style, StringComparison.OrdinalIgnoreCase));
                if (foreignTiny || (missingInDoc && off.HasValue && off.Value < 1200))
                {
                    slot["offsetOutMm"] = ruleMedian;
                    slot["offsetRemapped"] = true;
                }
            }
        }

        private static string WeightedMode(List<(string v, double w)> items)
        {
            if (items == null || items.Count == 0) return null;
            var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (v, w) in items)
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                scores[v] = scores.TryGetValue(v, out var cur) ? cur + w : w;
            }
            if (scores.Count == 0) return null;
            return scores.OrderByDescending(kv => kv.Value).First().Key;
        }

        private static double? WeightedMedian(List<(double v, double w)> items)
        {
            if (items == null || items.Count == 0) return null;
            var sorted = items.Where(i => i.w > 0).OrderBy(i => i.v).ToList();
            if (sorted.Count == 0) return null;
            var total = sorted.Sum(i => i.w);
            double acc = 0;
            foreach (var (v, w) in sorted)
            {
                acc += w;
                if (acc >= total / 2) return Math.Round(v, 1);
            }
            return Math.Round(sorted.Last().v, 1);
        }

        private static double Median(List<double> xs)
        {
            xs = xs.OrderBy(x => x).ToList();
            var n = xs.Count;
            if (n == 0) return 0;
            if (n % 2 == 1) return xs[n / 2];
            return (xs[n / 2 - 1] + xs[n / 2]) / 2.0;
        }
    }
}
