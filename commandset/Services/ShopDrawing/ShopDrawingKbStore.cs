using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using Newtonsoft.Json.Linq;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// Loads / syncs the portable shop-drawing KB.
    /// Cloud: https://revit-mcp.deepbim.app/kb/active.json (+ version zip)
    /// Cache: %APPDATA%\DeepBim-MCP\shop-drawing-kb\
    /// </summary>
    public static class ShopDrawingKbStore
    {
        public const string DefaultCloudBase = "https://revit-mcp.deepbim.app";

        public sealed class ActiveKb
        {
            public string KbId { get; set; }
            public string Version { get; set; }
            public string RootPath { get; set; }
            public JObject Manifest { get; set; }
            public JObject PlanRules { get; set; }
            public bool FromCloud { get; set; }
            public string SyncMessage { get; set; }
        }

        public static string LocalRoot()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DeepBim-MCP",
                "shop-drawing-kb");
        }

        public static string CloudBaseUrl()
        {
            var env = Environment.GetEnvironmentVariable("DEEPBIM_KB_BASE_URL");
            if (!string.IsNullOrWhiteSpace(env))
                return env.Trim().TrimEnd('/');
            return DefaultCloudBase;
        }

        /// <summary>
        /// Ensure local cache matches cloud active version (or keep local if offline).
        /// </summary>
        public static ActiveKb EnsureActive(int timeoutMs = 20000)
        {
            var syncMsg = TrySyncFromCloud(timeoutMs, out var fromCloud);
            var kb = TryLoadActive();
            if (kb != null)
            {
                kb.FromCloud = fromCloud;
                kb.SyncMessage = syncMsg;
            }
            return kb;
        }

        public static string TrySyncFromCloud(int timeoutMs, out bool downloaded)
        {
            downloaded = false;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var baseUrl = CloudBaseUrl();
                using (var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(Math.Max(3000, timeoutMs)) })
                {
                    var activeUrl = baseUrl + "/kb/active.json";
                    var activeJson = http.GetStringAsync(activeUrl).GetAwaiter().GetResult();
                    var remote = JObject.Parse(activeJson);
                    var kbId = (string)remote["kbId"] ?? "winslow-precast";
                    var version = (string)remote["version"] ?? "1.0.0";
                    var packageUrl = (string)remote["packageUrl"];
                    if (string.IsNullOrWhiteSpace(packageUrl))
                        packageUrl = $"{baseUrl}/kb/{kbId}/{version}.zip";

                    var root = LocalRoot();
                    var dest = Path.Combine(root, kbId, version);
                    var marker = Path.Combine(dest, "manifest.json");
                    var localActive = Path.Combine(root, "active.json");

                    if (File.Exists(marker) && File.Exists(localActive))
                    {
                        try
                        {
                            var cur = JObject.Parse(File.ReadAllText(localActive));
                            if (string.Equals((string)cur["kbId"], kbId, StringComparison.OrdinalIgnoreCase)
                                && string.Equals((string)cur["version"], version, StringComparison.OrdinalIgnoreCase))
                            {
                                return $"KB cache OK {kbId}@{version}";
                            }
                        }
                        catch { /* re-download */ }
                    }

                    Directory.CreateDirectory(root);
                    var tmpZip = Path.Combine(root, $"{kbId}-{version}.zip.tmp");
                    var bytes = http.GetByteArrayAsync(packageUrl).GetAwaiter().GetResult();
                    if (bytes == null || bytes.Length < 64)
                        return "Cloud KB package empty";

                    File.WriteAllBytes(tmpZip, bytes);

                    if (Directory.Exists(dest))
                        Directory.Delete(dest, true);
                    Directory.CreateDirectory(dest);
                    ZipFile.ExtractToDirectory(tmpZip, dest);
                    try { File.Delete(tmpZip); } catch { /* ignore */ }

                    var pointer = new JObject
                    {
                        ["kbId"] = kbId,
                        ["version"] = version,
                        ["path"] = dest.Replace('\\', '/'),
                        ["source"] = "cloud",
                        ["packageUrl"] = packageUrl,
                        ["syncedAt"] = DateTime.UtcNow.ToString("o")
                    };
                    File.WriteAllText(localActive, pointer.ToString(Newtonsoft.Json.Formatting.Indented));
                    downloaded = true;
                    return $"Downloaded KB {kbId}@{version}";
                }
            }
            catch (Exception ex)
            {
                return "Cloud KB sync failed: " + ex.Message;
            }
        }

        public static ActiveKb TryLoadActive()
        {
            try
            {
                var root = LocalRoot();
                var activePath = Path.Combine(root, "active.json");
                if (!File.Exists(activePath)) return null;

                var active = JObject.Parse(File.ReadAllText(activePath));
                var kbId = (string)active["kbId"];
                var version = (string)active["version"];
                var path = (string)active["path"];
                if (string.IsNullOrWhiteSpace(path))
                    path = Path.Combine(root, kbId ?? "winslow-precast", version ?? "1.0.0");
                // Normalize forward-slash paths written by sync
                path = path.Replace('/', Path.DirectorySeparatorChar);
                if (!Directory.Exists(path)) return null;

                var manifestPath = Path.Combine(path, "manifest.json");
                var rulesPath = Path.Combine(path, "dim-rules", "PLAN_AS_CAST.json");
                return new ActiveKb
                {
                    KbId = kbId,
                    Version = version,
                    RootPath = path,
                    Manifest = File.Exists(manifestPath)
                        ? JObject.Parse(File.ReadAllText(manifestPath))
                        : null,
                    PlanRules = File.Exists(rulesPath)
                        ? JObject.Parse(File.ReadAllText(rulesPath))
                        : null
                };
            }
            catch
            {
                return null;
            }
        }

        public static JObject LoadPattern(ActiveKb kb, string panelMark)
        {
            return LoadPattern(kb, panelMark, doc: null, assemblyId: null);
        }

        /// <summary>
        /// Prefer geometry-knn when dataset + assembly are available (cold start / cross-project);
        /// fall back to token-* then default.json. Styles remapped to DimensionTypes in <paramref name="doc"/>.
        /// </summary>
        public static JObject LoadPattern(
            ActiveKb kb,
            string panelMark,
            Autodesk.Revit.DB.Document doc,
            Autodesk.Revit.DB.ElementId assemblyId)
        {
            if (kb == null || string.IsNullOrWhiteSpace(kb.RootPath)) return null;

            if (doc != null
                && assemblyId != null
                && assemblyId != Autodesk.Revit.DB.ElementId.InvalidElementId
                && GeoDimPatternResolver.DatasetAvailable())
            {
                try
                {
                    var geo = GeoDimPatternResolver.Resolve(doc, assemblyId, kb);
                    if (geo != null && geo["slots"] is JArray slots && slots.Count > 0)
                        return geo;
                }
                catch
                {
                    /* fall through to token patterns */
                }
            }

            var token = ShopDrawingFamilyCatalog.MarkToken(panelMark);
            var patternsDir = Path.Combine(kb.RootPath, "dim-patterns");
            var candidates = new[]
            {
                Path.Combine(patternsDir, $"token-{token}.json"),
                Path.Combine(patternsDir, "default.json")
            };
            foreach (var c in candidates)
            {
                if (!File.Exists(c)) continue;
                try
                {
                    var pat = JObject.Parse(File.ReadAllText(c));
                    if (doc != null && pat["slots"] is JArray tokSlots)
                        GeoDimPatternResolver.RemapStylesAndOffsets(tokSlots, doc, kb);
                    return pat;
                }
                catch { /* try next */ }
            }
            return null;
        }

        public static HashSet<string> StyleAllowList(ActiveKb kb)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var arr = kb?.PlanRules?["styleAllowList"] as JArray;
            if (arr != null)
            {
                foreach (var x in arr)
                {
                    var s = (string)x;
                    if (!string.IsNullOrWhiteSpace(s)) set.Add(s);
                }
            }
            if (set.Count == 0)
            {
                set.Add("4.0 MS GOTHIC SHOP");
                set.Add("6.0 MS GOTHIC SHOP");
                set.Add("RL - Shop Drawing_left");
                set.Add("RL - SD");
                set.Add("HPCE_RL SHOP");
            }
            return set;
        }
    }
}
