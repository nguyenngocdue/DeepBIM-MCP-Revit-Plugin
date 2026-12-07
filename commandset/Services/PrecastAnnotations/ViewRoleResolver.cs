using Autodesk.Revit.DB;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public enum PrecastViewRole
    {
        Unknown,
        Plan,
        Section,
        Elevation,
        Reo,
        Detail
    }

    public sealed class ViewRoleResolution
    {
        public PrecastViewRole Role { get; set; }
        public string RoleName => Role.ToString().ToUpperInvariant() switch
        {
            "PLAN" => "PLAN",
            "SECTION" => "SECTION",
            "ELEVATION" => "ELEVATION",
            "REO" => "REO",
            "DETAIL" => "DETAIL",
            _ => "UNKNOWN"
        };
        public string Source { get; set; }
        public List<string> Evidence { get; set; } = new();
        public double Confidence { get; set; }
    }

    /// <summary>
    /// Resolves view role from assembly, view orientation in panel coords, cut evidence, and samples.
    /// Does not infer solely from ViewType or view name.
    /// </summary>
    public static class ViewRoleResolver
    {
        public static ViewRoleResolution Resolve(
            Document doc,
            View view,
            AssemblyInstance assembly,
            string overrideRole,
            bool includePeerEvidence = false)
        {
            var result = new ViewRoleResolution();
            if (!string.IsNullOrWhiteSpace(overrideRole) &&
                !string.Equals(overrideRole, "auto", StringComparison.OrdinalIgnoreCase))
            {
                result.Role = ParseRole(overrideRole);
                result.Source = "override";
                result.Confidence = 1.0;
                result.Evidence.Add("viewRole override=" + overrideRole);
                return result;
            }

            result.Source = "auto";
            var scores = new Dictionary<PrecastViewRole, double>
            {
                [PrecastViewRole.Plan] = 0,
                [PrecastViewRole.Section] = 0,
                [PrecastViewRole.Elevation] = 0,
                [PrecastViewRole.Reo] = 0,
                [PrecastViewRole.Detail] = 0
            };

            void Add(PrecastViewRole role, double w, string why)
            {
                scores[role] += w;
                result.Evidence.Add($"{role}+{w:0.##}:{why}");
            }

            if (assembly != null &&
                view.AssociatedAssemblyInstanceId != ElementId.InvalidElementId &&
                view.AssociatedAssemblyInstanceId.GetValue() == assembly.Id.GetValue())
            {
                Add(PrecastViewRole.Plan, 0.4, "assembly-associated view");
                Add(PrecastViewRole.Section, 0.4, "assembly-associated view");
                Add(PrecastViewRole.Elevation, 0.3, "assembly-associated view");
                Add(PrecastViewRole.Detail, 0.2, "assembly-associated view");
            }

            var host = PrecastGeometry.FindPanelHost(doc, assembly);
            if (host != null)
            {
                var panelAxes = PrecastGeometry.TryGetPanelAxes(host, view);
                if (panelAxes != null)
                {
                    var vd = view.ViewDirection.Normalize();
                    var alongThickness = Math.Abs(vd.DotProduct(panelAxes.ThicknessDir));
                    var alongLength = Math.Abs(vd.DotProduct(panelAxes.LengthDir));
                    var alongHeight = Math.Abs(vd.DotProduct(panelAxes.HeightDir));

                    if (alongThickness >= 0.85)
                        Add(PrecastViewRole.Plan, 1.5, $"view≈panel thickness ({alongThickness:0.00})");
                    if (alongLength >= 0.85)
                        Add(PrecastViewRole.Elevation, 1.2, $"view≈panel length ({alongLength:0.00})");
                    if (alongHeight >= 0.85)
                        Add(PrecastViewRole.Elevation, 0.8, $"view≈panel height ({alongHeight:0.00})");

                    // Section cut: view direction roughly in-plane of panel face.
                    if (alongThickness < 0.35 && (alongLength > 0.5 || alongHeight > 0.5))
                        Add(PrecastViewRole.Section, 1.0, "in-plane view direction suggests cut");
                }
            }

            if (view is ViewSection)
            {
                Add(PrecastViewRole.Section, 0.6, "ViewSection type (weak)");
                // Name alone is weak — only a nudge.
                var n = (view.Name ?? "").ToUpperInvariant();
                if (n.Contains("SECTION") || RegexSectionName(n))
                    Add(PrecastViewRole.Section, 0.25, "name contains section token (weak)");
                if (n.Contains("ELEV"))
                    Add(PrecastViewRole.Elevation, 0.25, "name contains elev token (weak)");
            }
            else if (view is ViewPlan)
            {
                Add(PrecastViewRole.Plan, 0.5, "ViewPlan type (weak)");
            }
            else if (view.ViewType == ViewType.Detail)
            {
                // Assembly shop "PLAN AS CAST" views are often Detail ViewType — do not let that alone win.
                Add(PrecastViewRole.Detail, 0.35, "Detail view type (weak for assembly shops)");
            }
            else if (view.ViewType == ViewType.DraftingView)
            {
                Add(PrecastViewRole.Detail, 0.4, "Drafting view");
            }

            var name = (view.Name ?? "").ToUpperInvariant();
            if (name.Contains("REO") || name.Contains("REINFORC"))
                Add(PrecastViewRole.Reo, 0.9, "name suggests REO (secondary)");
            if (name.Contains("PLAN") && !name.Contains("ELEV"))
                Add(PrecastViewRole.Plan, 0.55, "name contains PLAN (secondary; strong with assembly+orientation)");
            if (name.Contains("AS CAST"))
                Add(PrecastViewRole.Plan, 0.7, "name contains AS CAST (common assembly PLAN)");

            // Assembly-associated view whose name is clearly a shop PLAN → treat as PLAN even if ViewType=Detail.
            if (assembly != null &&
                view.AssociatedAssemblyInstanceId != ElementId.InvalidElementId &&
                name.Contains("PLAN") &&
                !name.Contains("ELEV") &&
                !name.Contains("SECTION") &&
                !RegexSectionName(name))
            {
                Add(PrecastViewRole.Plan, 1.2, "assembly shop view named PLAN");
            }

            // Peer annotated views — only when explicitly training / learning.
            if (includePeerEvidence)
            {
                var sampleHint = ScoreFromPeerViews(doc, view, assembly);
                foreach (var kv in sampleHint)
                    Add(kv.Key, kv.Value, "peer annotated assembly views");
            }

            var best = scores.OrderByDescending(kv => kv.Value).First();
            result.Role = best.Value <= 0.01 ? PrecastViewRole.Unknown : best.Key;
            result.Confidence = best.Value;
            return result;
        }

        private static bool RegexSectionName(string n)
        {
            // e.g. A-A, B-B, 1-1
            return System.Text.RegularExpressions.Regex.IsMatch(n, @"\b[A-Z0-9]-[A-Z0-9]\b");
        }

        private static Dictionary<PrecastViewRole, double> ScoreFromPeerViews(
            Document doc, View view, AssemblyInstance assembly)
        {
            var scores = new Dictionary<PrecastViewRole, double>();
            void bump(PrecastViewRole r, double w)
            {
                if (!scores.ContainsKey(r)) scores[r] = 0;
                scores[r] += w;
            }

            if (assembly == null) return scores;

            // Avoid FilteredElementCollector(doc, viewId) — that forces view graphics generation.
            var dimsByView = new Dictionary<long, int>();
            foreach (var dim in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                try
                {
                    var vid = dim.OwnerViewId?.GetValue() ?? -1;
                    if (vid < 0) continue;
                    dimsByView.TryGetValue(vid, out var c);
                    dimsByView[vid] = c + 1;
                }
                catch { /* ignore */ }
            }

            var vd = view.ViewDirection.Normalize();
            int matched = 0;
            int scanned = 0;
            foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
            {
                if (v.IsTemplate || v.Id == view.Id) continue;
                if (v.AssociatedAssemblyInstanceId == ElementId.InvalidElementId) continue;
                var peerAsm = doc.GetElement(v.AssociatedAssemblyInstanceId) as AssemblyInstance;
                if (peerAsm == null || peerAsm.Id == assembly.Id) continue;

                dimsByView.TryGetValue(v.Id.GetValue(), out var dimCount);
                if (dimCount < 2) continue;

                var peerVd = v.ViewDirection.Normalize();
                var align = Math.Abs(peerVd.DotProduct(vd));
                if (align < 0.9) continue;

                matched++;
                scanned++;
                if (scanned > 25) break;

                var n = (v.Name ?? "").ToUpperInvariant();
                if (n.Contains("PLAN")) bump(PrecastViewRole.Plan, 0.15);
                else if (n.Contains("SECTION") || RegexSectionName(n)) bump(PrecastViewRole.Section, 0.15);
                else if (n.Contains("ELEV")) bump(PrecastViewRole.Elevation, 0.15);
                else if (n.Contains("REO")) bump(PrecastViewRole.Reo, 0.15);
                else if (v is ViewPlan) bump(PrecastViewRole.Plan, 0.1);
                else if (v is ViewSection) bump(PrecastViewRole.Section, 0.1);
            }

            if (matched > 0)
                bump(PrecastViewRole.Plan, 0); // ensure dict non-empty path
            return scores;
        }

        public static PrecastViewRole ParseRole(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return PrecastViewRole.Unknown;
            switch (raw.Trim().ToUpperInvariant())
            {
                case "PLAN":
                case "PLAN_AS_CAST":
                case "PLANASCAST":
                    return PrecastViewRole.Plan;
                case "SECTION":
                    return PrecastViewRole.Section;
                case "ELEVATION":
                case "ELEV":
                    return PrecastViewRole.Elevation;
                case "REO":
                    return PrecastViewRole.Reo;
                case "DETAIL":
                    return PrecastViewRole.Detail;
                default:
                    return PrecastViewRole.Unknown;
            }
        }
    }
}
