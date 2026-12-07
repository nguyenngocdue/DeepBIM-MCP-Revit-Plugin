using System.Security.Cryptography;
using System.Text;
using RevitMCPCommandSet.Models.PrecastAnnotations;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    /// <summary>
    /// Pure ownership-key helpers (no Revit API) — shared by plugin + unit tests.
    /// </summary>
    public static class AnnotationOwnershipKeys
    {
        public static string BuildDimOwnershipKey(string viewUid, string feature, string axis, IEnumerable<string> refStableReps)
        {
            var payload = string.Join("|",
                viewUid ?? "",
                feature ?? "",
                "dim",
                axis ?? "",
                string.Join(";", (refStableReps ?? Array.Empty<string>()).Where(s => !string.IsNullOrEmpty(s))));
            return "pa:" + ShortHash(payload);
        }

        public static string BuildCalloutOwnershipKey(
            string viewUid,
            string feature,
            CalloutGroupKey group,
            IEnumerable<string> linkedInstanceUniqueIds = null)
        {
            var linked = string.Join(";",
                (linkedInstanceUniqueIds ?? Array.Empty<string>())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .OrderBy(s => s, StringComparer.Ordinal));
            var payload = string.Join("|",
                viewUid ?? "",
                feature ?? "",
                "callout",
                group?.DiameterMm?.ToString("0.###") ?? "",
                group?.LengthMm?.ToString("0.###") ?? "",
                group?.Face ?? "",
                group?.SymbolHint ?? "",
                group?.Count.ToString() ?? "0",
                linked);
            return "pa:" + ShortHash(payload);
        }

        public static string ShortHash(string input)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
            return BitConverter.ToString(bytes).Replace("-", "").Substring(0, 16).ToLowerInvariant();
        }
    }
}
