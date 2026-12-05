using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace RevitMCPCommandSet.Services.ShopDrawing
{
    /// <summary>
    /// Loads learned shop-drawing layout families (embedded JSON).
    /// </summary>
    public static class ShopDrawingFamilyCatalog
    {
        private static readonly object Gate = new object();
        private static JArray _families;

        public static JArray Families
        {
            get
            {
                lock (Gate)
                {
                    if (_families != null) return _families;
                    _families = Load() ?? new JArray();
                    return _families;
                }
            }
        }

        private static JArray Load()
        {
            const string fileName = "shop-drawing-families.json";
            try
            {
                var overridePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "DeepBim-MCP",
                    fileName);
                if (File.Exists(overridePath))
                    return JArray.Parse(File.ReadAllText(overridePath));
            }
            catch { /* ignore override errors */ }

            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var resName = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase)
                                      || n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
                if (resName == null) return null;
                using var stream = asm.GetManifestResourceStream(resName);
                if (stream == null) return null;
                using var reader = new StreamReader(stream);
                return JArray.Parse(reader.ReadToEnd());
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Extract layout token from mark: 226GFP191 → GFP, 226B1P060 → B1P, 226LP005 → LP.
        /// </summary>
        public static string MarkToken(string mark)
        {
            if (string.IsNullOrWhiteSpace(mark)) return "";
            var m = Regex.Match(mark.Trim().ToUpperInvariant(), @"^\d*([A-Z]+\d*[A-Z]*)");
            if (!m.Success) return mark.Trim().ToUpperInvariant();
            var raw = m.Groups[1].Value;
            // Prefer letter-run before trailing digits: GFP191 → GFP, L1P014 → L1P
            var m2 = Regex.Match(raw, @"^([A-Z]+\d*[A-Z]+|[A-Z]+)");
            return m2.Success ? m2.Groups[1].Value : raw;
        }

        public static JObject FindFamilyBySignature(string signature)
        {
            if (string.IsNullOrWhiteSpace(signature)) return null;
            return Families
                .OfType<JObject>()
                .FirstOrDefault(f =>
                    string.Equals((string)f["signature"], signature, StringComparison.OrdinalIgnoreCase));
        }

        public static JObject FindFamilyContainingSheet(string sheetNumber)
        {
            if (string.IsNullOrWhiteSpace(sheetNumber)) return null;
            return Families
                .OfType<JObject>()
                .FirstOrDefault(f =>
                    (f["basedOnSheets"] as JArray)?.Any(s =>
                        string.Equals((string)s, sheetNumber, StringComparison.OrdinalIgnoreCase)) == true);
        }
    }
}
