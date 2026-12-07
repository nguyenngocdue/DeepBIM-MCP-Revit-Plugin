using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public sealed class PlanPrecastAnnotationsArgs
    {
        public string Scope { get; set; } = "groutTube";
        public string Target { get; set; } = "activeView";
        public string ViewRole { get; set; } = "auto";
        public List<long> SampleViewIds { get; set; }
        public string ViewUniqueId { get; set; }
        public long? ViewId { get; set; }
        public bool SkipPreview { get; set; }
        /// <summary>
        /// When true, create temporary dimensions and roll back (still avoids Document.Regenerate).
        /// Default false: geometry-only preview to prevent Revit "Generating graphics" storms.
        /// </summary>
        public bool ForceApiPreview { get; set; }

        /// <summary>
        /// Opt-in sample learning ("train"). Default false: use project defaults / heuristics only.
        /// Also enabled implicitly when sampleViewIds is provided.
        /// </summary>
        public bool Train { get; set; }
    }

    public static class PlanPrecastAnnotationsService
    {
        public static AnnotationPlan Plan(Document doc, UIDocument uidoc, PlanPrecastAnnotationsArgs args)
        {
            args ??= new PlanPrecastAnnotationsArgs();
            var plan = new AnnotationPlan
            {
                Scope = string.IsNullOrWhiteSpace(args.Scope) ? "groutTube" : args.Scope,
                Feature = NormalizeFeature(args.Scope),
                Document = BuildDocIdentity(doc),
                CreatedAt = DateTimeOffset.UtcNow
            };

            var view = ResolveTargetView(doc, uidoc, args);
            if (view == null)
            {
                plan.Issues.Add(new PlanIssue
                {
                    Code = "no_target_view",
                    Message = "Could not resolve target view (activeView / id / uniqueId)."
                });
                plan.CanWrite = false;
                return plan;
            }

            plan.TargetViewUniqueId = view.UniqueId;
            plan.TargetViewId = view.Id.GetValue();

            var assembly = doc.GetElement(view.AssociatedAssemblyInstanceId) as AssemblyInstance;
            if (assembly == null)
            {
                plan.Issues.Add(new PlanIssue
                {
                    Code = "no_assembly",
                    Message = "Target view is not associated with an assembly instance."
                });
                plan.CanWrite = false;
                return plan;
            }

            plan.AssemblyUniqueId = assembly.UniqueId;
            plan.AssemblyId = assembly.Id.GetValue();
            plan.AssemblyMark = assembly.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString()
                                ?? assembly.Name;

            var allowTrain = args.Train || (args.SampleViewIds != null && args.SampleViewIds.Count > 0);
            plan.Diagnostics["train"] = allowTrain;

            var role = ViewRoleResolver.Resolve(doc, view, assembly, args.ViewRole, includePeerEvidence: allowTrain);
            plan.ViewRole = role.RoleName;
            plan.ViewRoleSource = role.Source;
            plan.Diagnostics["viewRoleEvidence"] = role.Evidence;
            plan.Diagnostics["viewRoleConfidence"] = role.Confidence;

            // v1: only PLAN + groutTube
            if (!string.Equals(plan.Feature, "groutTube", StringComparison.OrdinalIgnoreCase))
            {
                return Unsupported(plan, plan.ViewRole, plan.Feature);
            }

            if (role.Role != PrecastViewRole.Plan)
            {
                return Unsupported(plan, plan.ViewRole, plan.Feature);
            }

            var tubes = GroutTubeDetector.FindInAssembly(doc, assembly);
            if (tubes.Count == 0)
            {
                plan.Issues.Add(new PlanIssue
                {
                    Code = PlanIssueCodes.NoGroutTube,
                    Severity = "error",
                    Message = "No grout tube family instances found in the target assembly."
                });
                plan.CanWrite = false;
                plan.PlanFingerprint = Fingerprint(plan);
                return plan;
            }

            var rows = GroutTubeDetector.GroupIntoRows(tubes, view);
            var host = PrecastGeometry.FindPanelHost(doc, assembly);
            if (host == null)
            {
                plan.Issues.Add(new PlanIssue
                {
                    Code = "no_panel_host",
                    Message = "Could not find panel host wall/floor in assembly."
                });
                plan.CanWrite = false;
                return plan;
            }

            LearnedDimPattern dimPattern = null;
            LearnedCalloutPattern calloutPattern = null;

            if (allowTrain)
            {
                var samples = SampleAnnotationLearner.FindPlanSamples(
                    doc, view, assembly, tubes, args.SampleViewIds);
                plan.Samples = samples;

                foreach (var s in samples)
                {
                    dimPattern ??= SampleAnnotationLearner.LearnGroutChain(doc, s, view);
                    calloutPattern ??= SampleAnnotationLearner.LearnGroutCallout(doc, s);
                    if (dimPattern != null && calloutPattern != null) break;
                }

                if (dimPattern == null)
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.NoSample,
                        Severity = "warning",
                        Message = "Train mode: no sample grout DIM chain found; using default layout."
                    });
                }

                if (calloutPattern == null)
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.NoSample,
                        Severity = "warning",
                        Message = "Train mode: no sample grout callout found; callout text will use diameter evidence only."
                    });
                }
                else if (calloutPattern.LeaderLines.Count == 0 &&
                         calloutPattern.Provenance?.Notes?.Contains("ambiguous") == true)
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.AmbiguousCalloutLine,
                        Severity = "warning",
                        Message = "Sample callout leader was ambiguous; plan includes text without copied detail lines."
                    });
                }
            }
            else
            {
                plan.Samples = new List<SampleViewRef>();
                plan.Issues.Add(new PlanIssue
                {
                    Code = "train_skipped",
                    Severity = "info",
                    Message = "Sample learning skipped (pass train=true or sampleViewIds to enable)."
                });
            }

            if (dimPattern == null)
            {
                dimPattern = new LearnedDimPattern
                {
                    Axis = "H",
                    Side = "TOP",
                    OffsetOutMm = 1200,
                    OffsetBasis = "model",
                    DimensionTypeName = null,
                    SegmentCount = tubes.Count + 1
                };
            }

            int rowIndex = 0;
            foreach (var row in rows)
            {
                rowIndex++;
                var faces = PrecastGeometry.GetPlanarFaceRefsAlong(host, view, row.MeasureDir);
                var centerKeys = row.Tubes.Where(t => t.Center != null)
                    .Select(t => t.Center.DotProduct(row.MeasureDir)).ToList();
                var (left, right) = PrecastGeometry.PickEdgesForRow(faces, centerKeys, PrecastAnnotationUnits.MmToFeet(40));

                var refs = new List<StableRefDto>();
                if (left?.Reference != null)
                {
                    refs.Add(new StableRefDto
                    {
                        ElementUniqueId = host.UniqueId,
                        ElementId = host.Id.GetValue(),
                        StableRepresentation = left.Reference.ConvertToStableRepresentation(doc),
                        Role = "panelEdgeStart",
                        ApproximatePointMm = PrecastGeometry.ToMm(left.Origin)
                    });
                }
                else
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.MissingReference,
                        Message = $"Missing panel start edge for grout row {rowIndex}.",
                        RowId = $"grout-row-{rowIndex}"
                    });
                }

                foreach (var tube in row.Tubes)
                {
                    if (tube.CenterRefAlong == null)
                    {
                        plan.Issues.Add(new PlanIssue
                        {
                            Code = PlanIssueCodes.MissingReference,
                            Message =
                                $"Missing center reference for grout tube family '{tube.FamilyName}' / '{tube.SymbolName}' (id={tube.Instance.Id.GetValue()}) measure={row.Axis}. {tube.MissingRefDirection}",
                            ElementUniqueId = tube.Instance.UniqueId,
                            RowId = $"grout-row-{rowIndex}",
                            Data = new Dictionary<string, object>
                            {
                                ["family"] = tube.FamilyName,
                                ["symbol"] = tube.SymbolName,
                                ["measureAxis"] = row.Axis
                            }
                        });
                        continue;
                    }

                    refs.Add(GroutTubeDetector.ToStableRef(doc, tube, "groutCenter"));
                }

                if (right?.Reference != null)
                {
                    refs.Add(new StableRefDto
                    {
                        ElementUniqueId = host.UniqueId,
                        ElementId = host.Id.GetValue(),
                        StableRepresentation = right.Reference.ConvertToStableRepresentation(doc),
                        Role = "panelEdgeEnd",
                        ApproximatePointMm = PrecastGeometry.ToMm(right.Origin)
                    });
                }
                else
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.MissingReference,
                        Message = $"Missing panel end edge for grout row {rowIndex}.",
                        RowId = $"grout-row-{rowIndex}"
                    });
                }

                var expected = new List<double>();
                for (int i = 1; i < refs.Count; i++)
                {
                    var a = refs[i - 1].ApproximatePointMm;
                    var b = refs[i].ApproximatePointMm;
                    if (a == null || b == null) continue;
                    var pa = PrecastGeometry.FromMm(a);
                    var pb = PrecastGeometry.FromMm(b);
                    expected.Add(Math.Round(PrecastAnnotationUnits.FeetToMm(Math.Abs((pb - pa).DotProduct(row.MeasureDir))), 1));
                }

                var styleName = dimPattern.DimensionTypeName ?? FindPreferredDimStyle(doc);
                var ownership = AnnotationOwnership.BuildDimOwnershipKey(
                    view.UniqueId,
                    plan.Feature,
                    row.Axis,
                    refs.Select(r => r.StableRepresentation));

                // Dedupe / already annotated
                var existingManaged = AnnotationOwnership.FindManagedByKey(doc, view, ownership);
                if (existingManaged != null)
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.AlreadyAnnotated,
                        Severity = "info",
                        Message = $"Managed grout DIM already exists for row {rowIndex}.",
                        RowId = $"grout-row-{rowIndex}",
                        ElementUniqueId = existingManaged.UniqueId
                    });
                }
                else
                {
                    foreach (var dim in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
                    {
                        var probe = new DimRowPlan { ExpectedSegmentsMm = expected };
                        if (AnnotationOwnership.ManualDimEquivalent(dim, probe, 3.0))
                        {
                            plan.Issues.Add(new PlanIssue
                            {
                                Code = PlanIssueCodes.AlreadyAnnotated,
                                Severity = "info",
                                Message = $"Manual DIM equivalent to grout row {rowIndex} already present; apply will skip.",
                                RowId = $"grout-row-{rowIndex}",
                                ElementUniqueId = dim.UniqueId
                            });
                            break;
                        }
                    }
                }

                var offsetSign = dimPattern.Side is "TOP" or "RIGHT" ? 1.0 : -1.0;
                // Multi-row: stagger offsets
                var offsetMm = dimPattern.OffsetOutMm + (rowIndex - 1) * 350;

                plan.DimRows.Add(new DimRowPlan
                {
                    RowId = $"grout-row-{rowIndex}",
                    Kind = "chain",
                    Axis = row.Axis,
                    Side = dimPattern.Side,
                    OffsetOutMm = offsetMm,
                    OffsetBasis = dimPattern.OffsetBasis ?? "model",
                    DimensionTypeName = styleName,
                    References = refs,
                    ExpectedSegmentsMm = expected,
                    MeasureDirection = PrecastGeometry.ToDto(row.MeasureDir),
                    OffsetDirection = PrecastGeometry.ToDto(row.OffsetDir),
                    OffsetSign = offsetSign,
                    Provenance = dimPattern.Provenance,
                    OwnershipKey = ownership,
                    GroupKey = $"grout-{row.Axis}-{rowIndex}"
                });
            }

            // Callouts grouped by diameter/face/length evidence
            var groups = tubes
                .GroupBy(t => $"{t.DiameterMm}|{t.Face}|{t.LengthMm}|{t.SymbolName}")
                .ToList();
            int gi = 0;
            foreach (var g in groups)
            {
                gi++;
                var first = g.First();
                var groupKey = new CalloutGroupKey
                {
                    DiameterMm = first.DiameterMm,
                    LengthMm = first.LengthMm,
                    Face = first.Face,
                    SymbolHint = InferSymbolHint(first, calloutPattern?.Text),
                    Count = g.Count()
                };

                // Only include face/length/symbol when confirmed on target.
                if (string.IsNullOrEmpty(groupKey.Face)) groupKey.Face = null;
                if (!groupKey.LengthMm.HasValue) groupKey.LengthMm = null;

                var text = GroutCalloutText.Build(
                    new GroutCalloutText.Group
                    {
                        Count = groupKey.Count,
                        DiameterMm = groupKey.DiameterMm,
                        LengthMm = groupKey.LengthMm,
                        Face = groupKey.Face,
                        SymbolHint = groupKey.SymbolHint
                    },
                    calloutPattern?.Text);

                if (string.IsNullOrWhiteSpace(text))
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = "callout_unresolved",
                        Severity = "warning",
                        Message = "Could not build callout text without inventing project codes; skipping callout group.",
                        Data = new Dictionary<string, object>
                        {
                            ["count"] = groupKey.Count,
                            ["diameterMm"] = groupKey.DiameterMm,
                            ["family"] = first.FamilyName
                        }
                    });
                    continue;
                }

                var linkedIds = g.Select(t => t.Instance.UniqueId).ToList();
                var ownership = AnnotationOwnership.BuildCalloutOwnershipKey(
                    view.UniqueId, plan.Feature, groupKey, linkedIds);
                var anchor = g.Select(t => t.Center).Where(c => c != null).Aggregate((XYZ)null, (a, b) => a == null ? b : (a + b) * 0.5);
                var right = view.RightDirection.Normalize();
                var up = view.UpDirection.Normalize();
                var pos = anchor + right * PrecastAnnotationUnits.MmToFeet(400) + up * PrecastAnnotationUnits.MmToFeet(200);

                var callout = new CalloutPlan
                {
                    CalloutId = $"grout-callout-{gi}",
                    Text = text,
                    TextNoteTypeName = calloutPattern?.TextNoteTypeName ?? FindPreferredTextStyle(doc),
                    PositionMm = PrecastGeometry.ToMm(pos),
                    RotationRad = 0,
                    Group = groupKey,
                    LinkedInstanceUniqueIds = linkedIds,
                    Provenance = calloutPattern?.Provenance,
                    OwnershipKey = ownership
                };

                if (calloutPattern?.LeaderLines != null && calloutPattern.LeaderLines.Count > 0 && anchor != null)
                {
                    // Place a simple leader from text toward first tube — remapped, not copied blindly.
                    var tubePt = g.First().Center;
                    callout.Lines.Add(new DetailLinePlan
                    {
                        StartMm = callout.PositionMm,
                        EndMm = PrecastGeometry.ToMm(tubePt),
                        Role = "leader"
                    });
                }

                var existing = AnnotationOwnership.FindManagedByKey(doc, view, ownership);
                if (existing != null)
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.AlreadyAnnotated,
                        Severity = "info",
                        Message = $"Managed callout already exists for group {gi}.",
                        RowId = callout.CalloutId,
                        ElementUniqueId = existing.UniqueId
                    });
                }

                plan.Callouts.Add(callout);
            }

            var blocking = plan.Issues.Any(i =>
                i.Severity == "error" &&
                i.Code is PlanIssueCodes.MissingReference or PlanIssueCodes.NoGroutTube or "no_panel_host");

            // Preview: geometry-only by default (no Regenerate / no temp elements).
            if (!args.SkipPreview && plan.DimRows.Count > 0 && !blocking)
            {
                plan.Preview = AnnotationPreviewService.PreviewAndRollback(
                    doc, view, plan, forceApiPreview: args.ForceApiPreview);
                if (plan.Preview?.SegmentChecks?.Any(c => !c.Matched) == true)
                {
                    plan.Issues.Add(new PlanIssue
                    {
                        Code = PlanIssueCodes.PreviewMismatch,
                        Severity = "warning",
                        Message = "One or more preview DIM segments did not match expected center/edge distances (within tolerance)."
                    });
                }
            }

            plan.CanWrite = !blocking && plan.DimRows.Count > 0 &&
                            plan.DimRows.All(r => r.References.Count >= 2) &&
                            plan.Issues.All(i => i.Code != PlanIssueCodes.MissingReference || i.Severity != "error");

            // If missing refs errors exist, canWrite false
            if (plan.Issues.Any(i => i.Code == PlanIssueCodes.MissingReference && i.Severity == "error"))
                plan.CanWrite = false;

            if (plan.CanWrite)
            {
                plan.Issues.Add(new PlanIssue
                {
                    Code = PlanIssueCodes.PlanReady,
                    Severity = "info",
                    Message = $"Plan ready: {plan.DimRows.Count} DIM row(s), {plan.Callouts.Count} callout(s)."
                });
            }

            plan.PlanFingerprint = Fingerprint(plan);
            return plan;
        }

        private static AnnotationPlan Unsupported(AnnotationPlan plan, string viewRole, string feature)
        {
            plan.Unsupported = true;
            plan.CanWrite = false;
            plan.Issues.Add(new PlanIssue
            {
                Code = PlanIssueCodes.Unsupported,
                Severity = "error",
                Message = $"No rule registered for viewRole={viewRole} feature={feature}. v1 supports PLAN + groutTube only.",
                Data = new Dictionary<string, object>
                {
                    ["viewRole"] = viewRole,
                    ["feature"] = feature
                }
            });
            plan.PlanFingerprint = Fingerprint(plan);
            return plan;
        }

        private static string NormalizeFeature(string scope)
        {
            if (string.IsNullOrWhiteSpace(scope)) return "groutTube";
            if (scope.Equals("groutTube", StringComparison.OrdinalIgnoreCase) ||
                scope.Equals("grout_tube", StringComparison.OrdinalIgnoreCase) ||
                scope.Equals("grout", StringComparison.OrdinalIgnoreCase))
                return "groutTube";
            if (scope.Equals("lifter", StringComparison.OrdinalIgnoreCase)) return "lifter";
            if (scope.Equals("ferrule", StringComparison.OrdinalIgnoreCase)) return "ferrule";
            return scope;
        }

        private static View ResolveTargetView(Document doc, UIDocument uidoc, PlanPrecastAnnotationsArgs args)
        {
            if (!string.IsNullOrWhiteSpace(args.ViewUniqueId))
            {
                try { return doc.GetElement(args.ViewUniqueId) as View; }
                catch { /* ignore */ }
            }
            if (args.ViewId.HasValue)
                return doc.GetElement(new ElementId(args.ViewId.Value)) as View;

            return uidoc?.ActiveView ?? doc.ActiveView;
        }

        private static DocumentIdentity BuildDocIdentity(Document doc)
        {
            Guid? projectId = null;
            try { projectId = doc.ProjectInformation?.UniqueId != null ? (Guid?)null : null; } catch { }
            string central = null;
            try
            {
                if (doc.IsWorkshared)
                    central = ModelPathUtils.ConvertModelPathToUserVisiblePath(doc.GetWorksharingCentralModelPath());
            }
            catch { /* ignore */ }

            return new DocumentIdentity
            {
                Title = doc.Title,
                PathName = doc.PathName,
                CentralPath = central,
                ProjectId = projectId
            };
        }

        private static string FindPreferredDimStyle(Document doc)
        {
            string best = null;
            foreach (var dt in new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>())
            {
                var n = dt.Name ?? "";
                if (n.IndexOf("SHOP", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (n.StartsWith("4.", StringComparison.OrdinalIgnoreCase) ||
                        n.StartsWith("2.5", StringComparison.OrdinalIgnoreCase))
                        return n;
                    best ??= n;
                }
            }
            return best;
        }

        private static string FindPreferredTextStyle(Document doc)
        {
            foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>())
            {
                var n = t.Name ?? "";
                if (n.IndexOf("SHOP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("GOTHIC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("ARIAL", StringComparison.OrdinalIgnoreCase) >= 0)
                    return n;
            }
            return null;
        }

        private static string InferSymbolHint(GroutTubeInstance tube, string sampleText)
        {
            // Only keep symbol codes when sample uses them AND type name matches.
            if (string.IsNullOrWhiteSpace(sampleText)) return null;
            if (sampleText.IndexOf('Ø') >= 0 || sampleText.IndexOf('⌀') >= 0) return null;
            var m = System.Text.RegularExpressions.Regex.Match(sampleText, @"\b([A-Z]{0,3}\d{2,3})\b");
            if (!m.Success) return null;
            var code = m.Groups[1].Value;
            var sym = (tube.SymbolName ?? "") + " " + (tube.FamilyName ?? "");
            if (sym.IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0)
                return code;
            return null;
        }

        public static string Fingerprint(AnnotationPlan plan)
        {
            var payload = JsonConvert.SerializeObject(new
            {
                plan.SchemaVersion,
                plan.Document?.PathName,
                plan.Document?.Title,
                plan.TargetViewUniqueId,
                plan.AssemblyUniqueId,
                plan.Scope,
                plan.ViewRole,
                Dims = plan.DimRows?.Select(r => new { r.RowId, r.OwnershipKey, Refs = r.References?.Select(x => x.StableRepresentation) }),
                Callouts = plan.Callouts?.Select(c => new { c.CalloutId, c.OwnershipKey, c.Text })
            });
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
