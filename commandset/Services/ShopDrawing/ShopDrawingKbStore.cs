using System.IO;
using Newtonsoft.Json.Linq;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// Loads the active portable shop-drawing KB from
    /// %APPDATA%\DeepBim-MCP\shop-drawing-kb\active.json
    /// </summary>
    public static class ShopDrawingKbStore
    {
        public sealed class ActiveKb
        {
            public string KbId { get; set; }
            public string Version { get; set; }
            public string RootPath { get; set; }
            public JObject Manifest { get; set; }
            public JObject PlanRules { get; set; }
        }

        public static ActiveKb TryLoadActive()
        {
            try
            {
                var root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "DeepBim-MCP",
                    "shop-drawing-kb");
                var activePath = Path.Combine(root, "active.json");
                if (!File.Exists(activePath)) return null;

                var active = JObject.Parse(File.ReadAllText(activePath));
                var kbId = (string)active["kbId"];
                var version = (string)active["version"];
                var path = (string)active["path"];
                if (string.IsNullOrWhiteSpace(path))
                    path = Path.Combine(root, kbId ?? "winslow-precast", version ?? "1.0.0");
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
            if (kb == null || string.IsNullOrWhiteSpace(kb.RootPath)) return null;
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
                try { return JObject.Parse(File.ReadAllText(c)); }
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
