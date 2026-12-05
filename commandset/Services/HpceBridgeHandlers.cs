using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPSDK.API.Interfaces;
using System.IO;
using System.Text.RegularExpressions;

namespace RevitMCPCommandSet.Services
{
    internal static class HpceIds
    {
        public static ElementId ToId(long id)
        {
#if REVIT2024_OR_GREATER
            return new ElementId(id);
#else
            return new ElementId((int)id);
#endif
        }

        public static long Of(ElementId id)
        {
            if (id == null) return -1;
#if REVIT2024_OR_GREATER
            return id.Value;
#else
            return id.IntegerValue;
#endif
        }

        public static List<long> ReadIds(JToken token)
        {
            var ids = new List<long>();
            if (token == null || token.Type == JTokenType.Null) return ids;
            if (token.Type != JTokenType.Array) token = new JArray(token);
            foreach (var item in token)
            {
                if (long.TryParse(item?.ToString(), out var id)) ids.Add(id);
            }
            return ids;
        }

        public static long? ReadLong(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            return long.TryParse(token.ToString(), out var id) ? id : null;
        }

        public static bool Confirmed(JObject args) => args?["confirm"]?.Value<bool>() == true;

        public static object Fail(string code, string message) => new { ok = false, code, message };

        public static bool TryDocument(UIApplication app, out UIDocument uidoc, out object fail)
        {
            uidoc = app?.ActiveUIDocument;
            fail = null;
            if (uidoc?.Document != null) return true;
            fail = Fail("no_document", "No Revit document is open.");
            return false;
        }

        public static bool MatchSheetNumber(string number, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)) return true;
            var pattern = "^" + Regex.Escape(filter).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return Regex.IsMatch(number ?? "", pattern, RegexOptions.IgnoreCase);
        }

        public static XYZ XyzFromMm(JArray point)
        {
            double x = point.Count > 0 ? point[0].Value<double>() : 0;
            double y = point.Count > 1 ? point[1].Value<double>() : 0;
            double z = point.Count > 2 ? point[2].Value<double>() : 0;
            return new XYZ(x / 304.8, y / 304.8, z / 304.8);
        }

        public static double[] MmFromXyz(XYZ p) => new[]
        {
            Math.Round(p.X * 304.8, 1),
            Math.Round(p.Y * 304.8, 1),
            Math.Round(p.Z * 304.8, 1)
        };

        public static object Brief(Element e) => new
        {
            id = Of(e.Id),
            uniqueId = e.UniqueId,
            name = e.Name,
            category = e.Category?.Name,
            @class = e.GetType().Name
        };
    }

    public abstract class HpceHandlerBase : IExternalEventHandler, IWaitableExternalEventHandler
    {
        public JObject Parameters { get; set; } = new JObject();
        public object Result { get; protected set; }
        private readonly ManualResetEvent _reset = new ManualResetEvent(false);

        public bool WaitForCompletion(int timeoutMilliseconds = 10000)
        {
            _reset.Reset();
            return _reset.WaitOne(timeoutMilliseconds);
        }

        public void Execute(UIApplication app)
        {
            try { Result = Run(app); }
            catch (Exception ex) { Result = HpceIds.Fail("revit_error", ex.GetType().Name + ": " + ex.Message); }
            finally { _reset.Set(); }
        }

        protected abstract object Run(UIApplication app);
        public abstract string GetName();
    }

    public class StatusEventHandler : HpceHandlerBase
    {
        public override string GetName() => "status";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail))
            {
                return new
                {
                    ok = true,
                    document = (string)null,
                    path = (string)null,
                    activeView = (object)null,
                    activeSheet = (object)null,
                    revitVersion = app?.Application?.VersionNumber
                };
            }
            var doc = uidoc.Document;
            var view = uidoc.ActiveView;
            object sheet = null;
            if (view is ViewSheet vs)
                sheet = new { id = HpceIds.Of(vs.Id), number = vs.SheetNumber, name = vs.Name };
            return new
            {
                ok = true,
                document = doc.Title,
                path = doc.PathName,
                revitVersion = doc.Application.VersionNumber,
                activeView = view == null ? null : new { id = HpceIds.Of(view.Id), name = view.Name, type = view.ViewType.ToString() },
                activeSheet = sheet
            };
        }
    }

    public class ListSheetsEventHandler : HpceHandlerBase
    {
        public override string GetName() => "list_sheets";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            string filter = Parameters?["filter"]?.ToString();
            var sheets = new FilteredElementCollector(uidoc.Document)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => HpceIds.MatchSheetNumber(s.SheetNumber, filter))
                .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase)
                .Select(s => new
                {
                    sheetId = HpceIds.Of(s.Id),
                    number = s.SheetNumber,
                    name = s.Name,
                    viewCount = s.GetAllViewports().Count
                })
                .ToList();
            return new { ok = true, count = sheets.Count, sheets };
        }
    }

    public class ListSheetViewsEventHandler : HpceHandlerBase
    {
        public override string GetName() => "list_sheet_views";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            var sheetId = HpceIds.ReadLong(Parameters?["sheetId"]);
            if (sheetId == null) return HpceIds.Fail("bad_argument", "Pass sheetId.");
            if (doc.GetElement(HpceIds.ToId(sheetId.Value)) is not ViewSheet sheet)
                return HpceIds.Fail("not_found", "Not a sheet id: " + sheetId);
            var views = new List<object>();
            foreach (var vpId in sheet.GetAllViewports())
            {
                if (doc.GetElement(vpId) is not Viewport vp) continue;
                if (doc.GetElement(vp.ViewId) is not View view) continue;
                views.Add(new
                {
                    viewId = HpceIds.Of(view.Id),
                    name = view.Name,
                    type = view.ViewType.ToString(),
                    scale = view.Scale
                });
            }
            return new { ok = true, sheetId = HpceIds.Of(sheet.Id), number = sheet.SheetNumber, name = sheet.Name, views };
        }
    }

    public class OpenViewEventHandler : HpceHandlerBase
    {
        public override string GetName() => "open_view";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            var viewId = HpceIds.ReadLong(Parameters?["viewId"]);
            var sheetId = HpceIds.ReadLong(Parameters?["sheetId"]);
            var id = viewId ?? sheetId;
            if (id == null) return HpceIds.Fail("bad_argument", "Pass viewId or sheetId.");
            if (doc.GetElement(HpceIds.ToId(id.Value)) is not View view || view.IsTemplate)
                return HpceIds.Fail("not_found", "No view or sheet with id " + id);

            if (uidoc.ActiveView?.Id != view.Id)
                uidoc.ActiveView = view;

            var ids = HpceIds.ReadIds(Parameters?["elementIds"])
                .Select(HpceIds.ToId)
                .Where(eid => doc.GetElement(eid) != null)
                .ToList();
            int zoomed = 0;
            if (ids.Count > 0)
            {
                uidoc.Selection.SetElementIds(ids);
                if (viewId != null && uidoc.ActiveView?.Id == view.Id)
                {
                    var wanted = new HashSet<ElementId>(ids);
                    var visible = new FilteredElementCollector(doc, view.Id).ToElementIds().Where(wanted.Contains).ToList();
                    if (visible.Count > 0)
                    {
                        uidoc.ShowElements(visible);
                        zoomed = visible.Count;
                    }
                }
            }
            return new
            {
                ok = true,
                opened = new { id = HpceIds.Of(view.Id), name = view.Name, type = view.ViewType.ToString() },
                selected = ids.Count,
                zoomed
            };
        }
    }

    public class CaptureViewEventHandler : HpceHandlerBase
    {
        public override string GetName() => "capture_view";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            var viewId = HpceIds.ReadLong(Parameters?["viewId"]);
            var sheetId = HpceIds.ReadLong(Parameters?["sheetId"]);
            if (viewId != null && sheetId != null) return HpceIds.Fail("bad_argument", "Pass viewId or sheetId, not both.");
            View view;
            if (sheetId != null)
            {
                view = doc.GetElement(HpceIds.ToId(sheetId.Value)) as ViewSheet;
                if (view == null) return HpceIds.Fail("not_found", "Not a sheet id: " + sheetId);
            }
            else if (viewId != null)
            {
                view = doc.GetElement(HpceIds.ToId(viewId.Value)) as View;
                if (view == null || view.IsTemplate) return HpceIds.Fail("not_found", "Not a view id: " + viewId);
            }
            else
            {
                view = uidoc.ActiveView;
                if (view == null) return HpceIds.Fail("not_found", "No active view. Pass viewId or sheetId.");
            }

            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DeepBIM-MCP", "exports");
            Directory.CreateDirectory(dir);
            var stem = Path.Combine(dir, "view-" + HpceIds.Of(view.Id));
            var opt = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = stem,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ZoomType = ZoomFitType.FitToPage,
                PixelSize = 1600,
                ImageResolution = ImageResolution.DPI_72,
                FitDirection = FitDirectionType.Horizontal
            };
            opt.SetViewsAndSheets(new List<ElementId> { view.Id });
            doc.ExportImage(opt);
            var file = Directory.GetFiles(dir, "view-" + HpceIds.Of(view.Id) + "*").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            return new
            {
                ok = true,
                viewId = HpceIds.Of(view.Id),
                name = view.Name,
                type = view.ViewType.ToString(),
                sheetNumber = view is ViewSheet sheet ? sheet.SheetNumber : null,
                path = file
            };
        }
    }

    public class QueryElementsEventHandler : HpceHandlerBase
    {
        public override string GetName() => "query_elements";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            int limit = Parameters?["limit"]?.Value<int>() ?? 200;
            int offset = Parameters?["offset"]?.Value<int>() ?? 0;
            if (limit < 1) limit = 1;
            if (limit > 2000) limit = 2000;
            if (offset < 0) offset = 0;

            FilteredElementCollector collector;
            var viewToken = Parameters?["viewId"];
            if (viewToken == null || viewToken.Type == JTokenType.Null)
                collector = new FilteredElementCollector(doc, uidoc.ActiveView.Id);
            else if (viewToken.Value<long>() == 0)
                collector = new FilteredElementCollector(doc);
            else
            {
                var view = doc.GetElement(HpceIds.ToId(viewToken.Value<long>())) as View;
                if (view == null || view.IsTemplate) return HpceIds.Fail("not_found", "Not a view id: " + viewToken);
                collector = new FilteredElementCollector(doc, view.Id);
            }
            collector.WhereElementIsNotElementType();

            var categories = (Parameters?["categories"] as JArray)?.Select(t => t.ToString()).ToList() ?? new List<string>();
            var builtInCategories = new List<BuiltInCategory>();
            foreach (var name in categories)
            {
                if (Enum.TryParse(name, true, out BuiltInCategory bic))
                    builtInCategories.Add(bic);
            }
            if (builtInCategories.Count > 0)
                collector.WherePasses(new ElementMulticategoryFilter(builtInCategories));

            var classNames = new HashSet<string>((Parameters?["classNames"] as JArray)?.Select(t => t.ToString()) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var conditions = (Parameters?["conditions"] as JArray) ?? new JArray();

            var rows = new List<object>();
            int skipped = 0;
            bool truncated = false;
            foreach (var e in collector)
            {
                if (classNames.Count > 0 && !classNames.Contains(e.GetType().Name)) continue;
                if (!Matches(e, conditions)) continue;
                if (skipped < offset) { skipped++; continue; }
                if (rows.Count >= limit) { truncated = true; break; }
                rows.Add(HpceIds.Brief(e));
            }
            return new { ok = true, count = rows.Count, offset, limit, truncated, elements = rows };
        }

        private static bool Matches(Element e, JArray conditions)
        {
            foreach (var token in conditions)
            {
                if (token is not JObject cond) continue;
                string name = cond["parameter"]?.ToString();
                string op = (cond["operator"]?.ToString() ?? "=").Trim();
                string expected = cond["value"]?.ToString() ?? "";
                var p = e.LookupParameter(name);
                if (p == null && Enum.TryParse(name, true, out BuiltInParameter bip))
                    p = e.get_Parameter(bip);
                string actual = p == null ? "" : (p.AsValueString() ?? p.AsString() ?? "");
                bool ok = op switch
                {
                    "!=" => !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
                    "contains" => actual.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0,
                    ">" => Cmp(p, expected) > 0,
                    "<" => Cmp(p, expected) < 0,
                    _ => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
                        || (p != null && string.Equals(p.AsString(), expected, StringComparison.OrdinalIgnoreCase))
                };
                if (!ok) return false;
            }
            return true;
        }

        private static int Cmp(Parameter p, string expected)
        {
            if (p == null || p.StorageType != StorageType.Double || !double.TryParse(expected, out var n)) return 0;
            return p.AsDouble().CompareTo(n);
        }
    }

    public class GetElementDetailsEventHandler : HpceHandlerBase
    {
        public override string GetName() => "get_element_details";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            var ids = HpceIds.ReadIds(Parameters?["elementIds"]);
            if (ids.Count == 0) return HpceIds.Fail("bad_argument", "Pass elementIds.");
            if (ids.Count > 200) return HpceIds.Fail("bad_argument", "elementIds has " + ids.Count + " ids; at most 200 per call.");
            bool includeParameters = Parameters?["includeParameters"]?.Value<bool>() ?? ids.Count <= 20;
            var only = new HashSet<string>((Parameters?["parameterNames"] as JArray)?.Select(t => t.ToString()) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var elements = new List<object>();
            int found = 0;
            foreach (var id in ids)
            {
                var e = doc.GetElement(HpceIds.ToId(id));
                if (e == null) { elements.Add(new { id, error = "not_found" }); continue; }
                found++;
                elements.Add(Details(e, includeParameters, only));
            }
            return new { ok = true, requested = ids.Count, found, elements };
        }

        private static object Details(Element e, bool includeParameters, HashSet<string> only)
        {
            var type = e.Document.GetElement(e.GetTypeId()) as ElementType;
            object location = null;
            if (e.Location is LocationPoint lp) location = new { point = HpceIds.MmFromXyz(lp.Point) };
            else if (e.Location is LocationCurve lc)
                location = new { start = HpceIds.MmFromXyz(lc.Curve.GetEndPoint(0)), end = HpceIds.MmFromXyz(lc.Curve.GetEndPoint(1)) };

            var parameters = new List<object>();
            if (includeParameters)
            {
                foreach (Parameter p in e.Parameters)
                {
                    if (parameters.Count >= 300) break;
                    string name = p.Definition?.Name;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (only.Count > 0 && !only.Contains(name)) continue;
                    parameters.Add(new { name, value = p.AsValueString() ?? p.AsString(), storage = p.StorageType.ToString() });
                }
            }
            return new
            {
                id = HpceIds.Of(e.Id),
                uniqueId = e.UniqueId,
                name = e.Name,
                category = e.Category?.Name,
                @class = e.GetType().Name,
                family = type?.FamilyName,
                type = type?.Name,
                pinned = e.Pinned,
                location,
                parameters
            };
        }
    }

    public class SetParametersEventHandler : HpceHandlerBase
    {
        public override string GetName() => "set_parameters";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            var updates = Parameters?["updates"] as JArray;
            if (updates == null || updates.Count == 0) return HpceIds.Fail("bad_argument", "Pass updates. Nothing was changed.");
            if (updates.Count > 200) return HpceIds.Fail("bad_argument", "At most 200 updates. Nothing was changed.");
            if (updates.Count > 20 && !HpceIds.Confirmed(Parameters))
                return HpceIds.Fail("confirm_required", updates.Count + " updates. Pass confirm: true after the user agrees. Nothing was changed.");

            var changed = new List<object>();
            using (var tx = new Transaction(doc, "Set parameters"))
            {
                tx.Start();
                foreach (var token in updates)
                {
                    if (token is not JObject row) continue;
                    var id = HpceIds.ReadLong(row["elementId"]);
                    string name = row["parameter"]?.ToString();
                    if (id == null || string.IsNullOrWhiteSpace(name))
                    {
                        tx.RollBack();
                        return HpceIds.Fail("bad_argument", "Each update needs elementId and parameter. Nothing was changed.");
                    }
                    var e = doc.GetElement(HpceIds.ToId(id.Value));
                    if (e == null)
                    {
                        tx.RollBack();
                        return HpceIds.Fail("not_found", "Element not found: " + id + ". Nothing was changed.");
                    }
                    var p = e.LookupParameter(name);
                    if (p == null && Enum.TryParse(name, true, out BuiltInParameter bip)) p = e.get_Parameter(bip);
                    if (p == null || p.IsReadOnly)
                    {
                        tx.RollBack();
                        return HpceIds.Fail("bad_argument", "Parameter \"" + name + "\" is missing or read-only on " + id + ". Nothing was changed.");
                    }
                    if (!TrySet(p, row["value"], row["unit"]?.ToString()))
                    {
                        tx.RollBack();
                        return HpceIds.Fail("bad_argument", "Cannot set \"" + name + "\" on " + id + " to " + row["value"] + ". Nothing was changed.");
                    }
                    changed.Add(new { elementId = id, parameter = name, value = p.AsValueString() ?? p.AsString() });
                }
                tx.Commit();
            }
            return new { ok = true, changed = changed.Count, updates = changed };
        }

        private static bool TrySet(Parameter p, JToken value, string unit)
        {
            if (value == null || value.Type == JTokenType.Null) return false;
            try
            {
                switch (p.StorageType)
                {
                    case StorageType.String:
                        return p.Set(value.ToString());
                    case StorageType.Integer:
                        if (value.Type == JTokenType.Boolean) return p.Set(value.Value<bool>() ? 1 : 0);
                        return p.Set(value.Value<int>());
                    case StorageType.Double:
                        double n = value.Value<double>();
                        if (IsLength(p))
                        {
                            if (string.Equals(unit, "m", StringComparison.OrdinalIgnoreCase))
                                n = UnitUtils.ConvertToInternalUnits(n, UnitTypeId.Meters);
                            else if (string.Equals(unit, "ft", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unit, "raw", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unit, "internal", StringComparison.OrdinalIgnoreCase))
                            { /* value is already internal feet */ }
                            else
                                n /= 304.8;
                        }
                        return p.Set(n);
                    case StorageType.ElementId:
                        return long.TryParse(value.ToString(), out var eid) && p.Set(HpceIds.ToId(eid));
                    default:
                        return false;
                }
            }
            catch { return false; }
        }

        private static bool IsLength(Parameter p)
        {
            try { return p.Definition.GetDataType() == SpecTypeId.Length; }
            catch { return false; }
        }
    }

    public class TransformElementsEventHandler : HpceHandlerBase
    {
        public override string GetName() => "transform_elements";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            string action = (Parameters?["action"]?.ToString() ?? "move").Trim().ToLowerInvariant();
            var ids = HpceIds.ReadIds(Parameters?["elementIds"]).Select(HpceIds.ToId).ToList();
            if (ids.Count == 0) return HpceIds.Fail("bad_argument", "Pass elementIds. Nothing was changed.");
            if (ids.Count > 500) return HpceIds.Fail("bad_argument", "At most 500 elements. Nothing was changed.");
            if (ids.Count > 20 && !HpceIds.Confirmed(Parameters))
                return HpceIds.Fail("confirm_required", ids.Count + " elements. Pass confirm: true after the user agrees. Nothing was changed.");
            if (ids.Any(id => doc.GetElement(id) == null))
                return HpceIds.Fail("not_found", "One or more elements were not found. Nothing was changed.");

            ICollection<ElementId> created = null;
            using (var tx = new Transaction(doc, "Transform elements"))
            {
                tx.Start();
                if (action == "move")
                    ElementTransformUtils.MoveElements(doc, ids, Vector());
                else if (action == "copy")
                    created = ElementTransformUtils.CopyElements(doc, ids, Vector());
                else if (action == "rotate")
                {
                    var axis = Parameters?["axis"] as JObject;
                    XYZ origin = axis?["point"] is JArray pt ? HpceIds.XyzFromMm(pt) : XYZ.Zero;
                    XYZ dir = axis?["direction"] is JArray d && d.Count >= 3
                        ? new XYZ(d[0].Value<double>(), d[1].Value<double>(), d[2].Value<double>())
                        : XYZ.BasisZ;
                    if (dir.GetLength() < 1e-9) dir = XYZ.BasisZ;
                    double angle = (Parameters?["angleDeg"]?.Value<double>() ?? 0) * Math.PI / 180.0;
                    ElementTransformUtils.RotateElements(doc, ids, Line.CreateUnbound(origin, dir.Normalize()), angle);
                }
                else if (action == "mirror")
                {
                    var plane = Parameters?["mirrorPlane"] as JObject;
                    XYZ origin = plane?["point"] is JArray pt ? HpceIds.XyzFromMm(pt) : XYZ.Zero;
                    XYZ normal = plane?["normal"] is JArray n && n.Count >= 3
                        ? new XYZ(n[0].Value<double>(), n[1].Value<double>(), n[2].Value<double>())
                        : XYZ.BasisX;
                    if (normal.GetLength() < 1e-9) normal = XYZ.BasisX;
                    bool copy = Parameters?["copy"]?.Value<bool>() ?? true;
                    ElementTransformUtils.MirrorElements(doc, ids, Plane.CreateByNormalAndOrigin(normal.Normalize(), origin), copy);
                }
                else
                {
                    tx.RollBack();
                    return HpceIds.Fail("bad_argument", "action must be move, copy, rotate or mirror. Nothing was changed.");
                }
                tx.Commit();
            }
            return new
            {
                ok = true,
                action,
                count = ids.Count,
                newIds = created?.Select(HpceIds.Of).ToList()
            };
        }

        private XYZ Vector()
        {
            var v = Parameters?["vector"] as JArray;
            return v == null ? XYZ.Zero : HpceIds.XyzFromMm(v);
        }
    }

    public class ChangeElementTypeEventHandler : HpceHandlerBase
    {
        public override string GetName() => "change_element_type";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            var ids = HpceIds.ReadIds(Parameters?["elementIds"]).Select(HpceIds.ToId).ToList();
            if (ids.Count == 0) return HpceIds.Fail("bad_argument", "Pass elementIds. Nothing was changed.");
            if (ids.Count > 20 && !HpceIds.Confirmed(Parameters))
                return HpceIds.Fail("confirm_required", ids.Count + " elements. Pass confirm: true after the user agrees. Nothing was changed.");

            ElementId typeId = null;
            var typeIdValue = HpceIds.ReadLong(Parameters?["typeId"]);
            if (typeIdValue != null) typeId = HpceIds.ToId(typeIdValue.Value);
            string typeName = Parameters?["typeName"]?.ToString();
            if (typeId == null && string.IsNullOrWhiteSpace(typeName))
                return HpceIds.Fail("bad_argument", "Pass typeId or typeName. Nothing was changed.");

            var rows = new List<object>();
            using (var tx = new Transaction(doc, "Change element type"))
            {
                tx.Start();
                foreach (var id in ids)
                {
                    var e = doc.GetElement(id);
                    if (e == null) { tx.RollBack(); return HpceIds.Fail("not_found", "Element not found: " + HpceIds.Of(id) + ". Nothing was changed."); }
                    var target = typeId != null ? doc.GetElement(typeId) as ElementType : FindType(doc, e, typeName);
                    if (target == null) { tx.RollBack(); return HpceIds.Fail("not_found", "Type not found for " + HpceIds.Of(id) + ". Nothing was changed."); }
                    var before = doc.GetElement(e.GetTypeId()) as ElementType;
                    if (e.GetTypeId() != target.Id) e.ChangeTypeId(target.Id);
                    rows.Add(new { id = HpceIds.Of(id), before = before?.Name, after = target.Name });
                }
                tx.Commit();
            }
            return new { ok = true, count = rows.Count, elements = rows };
        }

        private static ElementType FindType(Document doc, Element element, string typeName)
        {
            var types = doc.GetElement(element.GetTypeId()) is ElementType current
                ? new FilteredElementCollector(doc).OfClass(current.GetType()).Cast<ElementType>()
                : new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>();
            return types.FirstOrDefault(t =>
                string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.FamilyName + ": " + t.Name, typeName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.FamilyName + " | " + t.Name, typeName, StringComparison.OrdinalIgnoreCase));
        }
    }

    public class CreateTextNoteEventHandler : HpceHandlerBase
    {
        public override string GetName() => "create_text_note";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            string text = Parameters?["text"]?.ToString();
            if (string.IsNullOrWhiteSpace(text)) return HpceIds.Fail("bad_argument", "Pass text. Nothing was created.");
            if (Parameters?["point"] is not JArray point) return HpceIds.Fail("bad_argument", "Pass point in mm. Nothing was created.");
            View view = uidoc.ActiveView;
            var viewId = HpceIds.ReadLong(Parameters?["viewId"]);
            if (viewId != null)
            {
                view = doc.GetElement(HpceIds.ToId(viewId.Value)) as View;
                if (view == null || view.IsTemplate) return HpceIds.Fail("not_found", "Not a view id: " + viewId);
            }
            var textType = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>()
                .FirstOrDefault(t => string.Equals(t.Name, Parameters?["textTypeName"]?.ToString(), StringComparison.OrdinalIgnoreCase))
                ?? new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().FirstOrDefault();
            if (textType == null) return HpceIds.Fail("not_found", "No text note type in the document.");

            TextNote note;
            using (var tx = new Transaction(doc, "Create text note"))
            {
                tx.Start();
                note = TextNote.Create(doc, view.Id, HpceIds.XyzFromMm(point), text, textType.Id);
                tx.Commit();
            }
            return new { ok = true, id = HpceIds.Of(note.Id), viewId = HpceIds.Of(view.Id) };
        }
    }

    public class TagElementsEventHandler : HpceHandlerBase
    {
        public override string GetName() => "tag_elements";
        protected override object Run(UIApplication app)
        {
            if (!HpceIds.TryDocument(app, out var uidoc, out var fail)) return fail;
            var doc = uidoc.Document;
            var ids = HpceIds.ReadIds(Parameters?["elementIds"]).Select(HpceIds.ToId).ToList();
            if (ids.Count == 0) return HpceIds.Fail("bad_argument", "Pass elementIds. Nothing was tagged.");
            if (ids.Count > 20 && !HpceIds.Confirmed(Parameters))
                return HpceIds.Fail("confirm_required", ids.Count + " elements. Pass confirm: true after the user agrees. Nothing was tagged.");
            View view = uidoc.ActiveView;
            var viewId = HpceIds.ReadLong(Parameters?["viewId"]);
            if (viewId != null)
            {
                view = doc.GetElement(HpceIds.ToId(viewId.Value)) as View;
                if (view == null || view.IsTemplate) return HpceIds.Fail("not_found", "Not a view id: " + viewId);
            }
            bool leader = Parameters?["leader"]?.Value<bool>() ?? false;
            double ox = 0, oy = 0;
            if (Parameters?["offset"] is JArray offset && offset.Count >= 2)
            {
                ox = offset[0].Value<double>();
                oy = offset[1].Value<double>();
            }
            string tagTypeName = Parameters?["tagTypeName"]?.ToString();
            var tagged = new List<object>();
            var skipped = new List<object>();
            using (var tx = new Transaction(doc, "Tag elements"))
            {
                tx.Start();
                foreach (var id in ids)
                {
                    var e = doc.GetElement(id);
                    if (e == null) { skipped.Add(new { id = HpceIds.Of(id), reason = "not_found" }); continue; }
                    XYZ origin = e.Location is LocationPoint lp ? lp.Point
                        : e.Location is LocationCurve lc ? lc.Curve.Evaluate(0.5, true)
                        : null;
                    if (origin == null) { skipped.Add(new { id = HpceIds.Of(id), reason = "no_location" }); continue; }
                    var point = origin + view.RightDirection * (ox / 304.8) + view.UpDirection * (oy / 304.8);
                    try
                    {
                        var tag = IndependentTag.Create(doc, view.Id, new Reference(e), leader, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, point);
                        if (!string.IsNullOrWhiteSpace(tagTypeName))
                        {
                            var tagType = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                                .FirstOrDefault(t => string.Equals(t.Name, tagTypeName, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(t.FamilyName + ": " + t.Name, tagTypeName, StringComparison.OrdinalIgnoreCase));
                            if (tagType != null)
                            {
                                if (!tagType.IsActive) tagType.Activate();
                                tag.ChangeTypeId(tagType.Id);
                            }
                        }
                        tagged.Add(new { elementId = HpceIds.Of(id), tagId = HpceIds.Of(tag.Id) });
                    }
                    catch (Exception ex)
                    {
                        skipped.Add(new { id = HpceIds.Of(id), reason = ex.Message });
                    }
                }
                tx.Commit();
            }
            return new { ok = true, viewId = HpceIds.Of(view.Id), tagged = tagged.Count, skipped, tags = tagged };
        }
    }
}
