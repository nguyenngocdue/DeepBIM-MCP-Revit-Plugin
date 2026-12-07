using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    /// <summary>
    /// Builds / parses grout callout text from evidence — never invents project-specific codes.
    /// </summary>
    public static class GroutCalloutText
    {
        private static readonly Regex SamplePattern = new(
            @"^\s*(?<count>\d+)\s*[-x×]?\s*(?:[Ø⌀ø]\s*(?<dia>\d+(?:\.\d+)?)|(?<sym>[A-Z]{0,3}\d{2,3}))\s*(?<rest>.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public sealed class Group
        {
            public int Count { get; set; }
            public double? DiameterMm { get; set; }
            public double? LengthMm { get; set; }
            public string Face { get; set; }
            public string SymbolHint { get; set; }
        }

        public static string Build(Group group, string sampleTemplate)
        {
            if (group == null || group.Count <= 0)
                return null;

            // Prefer adapting a sample template when structure matches.
            if (!string.IsNullOrWhiteSpace(sampleTemplate))
            {
                var adapted = AdaptSample(sampleTemplate, group);
                if (adapted != null) return adapted;
            }

            var sb = new StringBuilder();
            sb.Append(group.Count).Append('-');
            if (!string.IsNullOrWhiteSpace(group.SymbolHint))
            {
                sb.Append(group.SymbolHint.Trim());
            }
            else if (group.DiameterMm.HasValue)
            {
                sb.Append('Ø').Append(FormatNumber(group.DiameterMm.Value));
                sb.Append(" GROUT TUBES");
            }
            else
            {
                sb.Append("GROUT TUBES");
            }

            if (!string.IsNullOrWhiteSpace(group.Face))
                sb.Append(' ').Append(group.Face.Trim().ToUpperInvariant());

            if (group.LengthMm.HasValue)
                sb.Append(' ').Append(FormatNumber(group.LengthMm.Value)).Append("mm");

            return sb.ToString();
        }

        public static string AdaptSample(string sample, Group group)
        {
            var m = SamplePattern.Match(sample ?? "");
            if (!m.Success) return null;

            var rest = m.Groups["rest"].Value?.Trim() ?? "";
            // Drop old face tokens then re-append confirmed face only.
            rest = Regex.Replace(rest, @"\b(NF|FF|CENTRAL|CENTER)\b", "", RegexOptions.IgnoreCase).Trim();
            rest = Regex.Replace(rest, @"\s{2,}", " ").Trim();

            var sb = new StringBuilder();
            sb.Append(group.Count).Append('-');

            if (m.Groups["dia"].Success && group.DiameterMm.HasValue)
            {
                var prefix = sample.Contains("⌀") ? "⌀" : "Ø";
                sb.Append(prefix).Append(FormatNumber(group.DiameterMm.Value));
                // Keep wording after diameter from sample (e.g. " GROUT TUBES")
                var afterDia = Regex.Replace(
                    sample.Substring(m.Groups["dia"].Index + m.Groups["dia"].Length),
                    @"^\s*",
                    "");
                afterDia = Regex.Replace(afterDia, @"\b(NF|FF|CENTRAL|CENTER)\b", "", RegexOptions.IgnoreCase);
                afterDia = Regex.Replace(afterDia, @"\s{2,}", " ").Trim();
                // Rebuild carefully: count-Ødia + sample noun phrase
                var noun = ExtractNounPhrase(sample);
                sb.Clear();
                sb.Append(group.Count).Append('-').Append(prefix).Append(FormatNumber(group.DiameterMm.Value));
                if (!string.IsNullOrWhiteSpace(noun))
                    sb.Append(' ').Append(noun);
            }
            else if (m.Groups["sym"].Success && !string.IsNullOrWhiteSpace(group.SymbolHint))
            {
                sb.Append(group.SymbolHint.Trim());
            }
            else if (m.Groups["sym"].Success)
            {
                // Keep sample symbol only when target also has same hint evidence.
                return null;
            }
            else
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(group.Face))
                sb.Append(' ').Append(group.Face.Trim().ToUpperInvariant());

            if (!string.IsNullOrWhiteSpace(rest) &&
                !rest.Equals("GROUT TUBES", StringComparison.OrdinalIgnoreCase) &&
                sb.ToString().IndexOf(rest, StringComparison.OrdinalIgnoreCase) < 0)
            {
                // ignore leftover noise
            }

            return sb.ToString().Trim();
        }

        private static string ExtractNounPhrase(string sample)
        {
            // e.g. "2-Ø70 GROUT TUBES NF" → "GROUT TUBES"
            var m = Regex.Match(sample ?? "", @"[Ø⌀ø]\s*\d+(?:\.\d+)?\s+(?<noun>.+?)(?:\s+(?:NF|FF|CENTRAL|CENTER)\b|$)",
                RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups["noun"].Value.Trim();
            if ((sample ?? "").IndexOf("GROUT", StringComparison.OrdinalIgnoreCase) >= 0)
                return "GROUT TUBES";
            return null;
        }

        public static string FormatNumber(double value)
        {
            if (Math.Abs(value - Math.Round(value)) < 1e-6)
                return ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        public static bool LooksLikeGroutNote(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.IndexOf("GROUT", StringComparison.OrdinalIgnoreCase) >= 0
                   || Regex.IsMatch(text, @"\bT\d{2,3}\b")
                   || Regex.IsMatch(text, @"[Ø⌀ø]\s*\d{2,3}");
        }
    }
}
