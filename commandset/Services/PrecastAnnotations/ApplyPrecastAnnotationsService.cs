using Autodesk.Revit.DB;
using Newtonsoft.Json;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public static class ApplyPrecastAnnotationsService
    {
        public static ApplyAnnotationsResult Apply(Document doc, AnnotationPlan plan)
        {
            var result = new ApplyAnnotationsResult();
            if (doc == null || plan == null)
            {
                result.Success = false;
                result.Message = "Missing document or plan.";
                return result;
            }

            if (!string.Equals(plan.SchemaVersion, AnnotationPlanSchema.Version, StringComparison.Ordinal))
            {
                result.Success = false;
                result.Message = $"Unsupported schemaVersion '{plan.SchemaVersion}' (expected {AnnotationPlanSchema.Version}).";
                result.Failed.Add(new ApplyItemResult { Message = result.Message });
                return result;
            }

            // Re-validate document identity
            if (!string.IsNullOrEmpty(plan.Document?.Title) &&
                !string.Equals(plan.Document.Title, doc.Title, StringComparison.OrdinalIgnoreCase))
            {
                return Stale(result, "Document title mismatch — re-run plan_precast_annotations.");
            }

            if (!string.IsNullOrEmpty(plan.Document?.PathName) &&
                !string.IsNullOrEmpty(doc.PathName) &&
                !string.Equals(plan.Document.PathName, doc.PathName, StringComparison.OrdinalIgnoreCase))
            {
                return Stale(result, "Document path mismatch — re-run plan_precast_annotations.");
            }

            var view = doc.GetElement(plan.TargetViewUniqueId) as View;
            if (view == null && plan.TargetViewId.HasValue)
                view = doc.GetElement(new ElementId(plan.TargetViewId.Value)) as View;
            if (view == null)
                return Stale(result, "Target view missing — re-run plan.");

            var assembly = doc.GetElement(plan.AssemblyUniqueId) as AssemblyInstance;
            if (assembly == null && plan.AssemblyId.HasValue)
                assembly = doc.GetElement(new ElementId(plan.AssemblyId.Value)) as AssemblyInstance;
            if (assembly == null)
                return Stale(result, "Assembly missing — re-run plan.");

            // Fresh fingerprint of live geometry refs
            foreach (var row in plan.DimRows ?? Enumerable.Empty<DimRowPlan>())
            {
                foreach (var r in row.References ?? Enumerable.Empty<StableRefDto>())
                {
                    if (string.IsNullOrEmpty(r.StableRepresentation))
                        return Stale(result, $"Missing stable reference on row {row.RowId}.");
                    try
                    {
                        var parsed = Reference.ParseFromStableRepresentation(doc, r.StableRepresentation);
                        if (parsed == null)
                            return Stale(result, $"Reference parse failed on row {row.RowId} — geometry changed.");
                        var el = doc.GetElement(parsed);
                        if (el == null && parsed.ElementId != ElementId.InvalidElementId)
                            el = doc.GetElement(parsed.ElementId);
                        if (el == null)
                            return Stale(result, $"Referenced element gone on row {row.RowId}.");
                    }
                    catch (Exception ex)
                    {
                        return Stale(result, $"Stale reference on row {row.RowId}: {ex.Message}");
                    }
                }
            }

            // Ignore client canWrite — recompute willingness
            var dimRows = plan.DimRows ?? new List<DimRowPlan>();
            var callouts = plan.Callouts ?? new List<CalloutPlan>();
            if (plan.Unsupported || (dimRows.Count == 0 && callouts.Count == 0))
            {
                result.Success = false;
                result.Message = "Plan has nothing to write (unsupported or empty).";
                return result;
            }

            // Cache view annotations once — FindManagedByKey per row previously re-collected every time.
            var viewDims = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>().ToList();
            var viewNotes = new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>().ToList();
            var viewCurves = new FilteredElementCollector(doc, view.Id).OfClass(typeof(CurveElement)).ToElements()
                .Where(e => e is DetailLine || e is DetailCurve).ToList();
            Element FindManaged(string key) =>
                AnnotationOwnership.FindManagedByKey(key, viewDims, viewNotes, viewCurves);

            using var tg = new TransactionGroup(doc, "apply_precast_annotations");
            tg.Start();
            try
            {
                using (var tx = new Transaction(doc, "apply_precast_annotations"))
                {
                    tx.Start();

                    foreach (var row in dimRows)
                    {
                        var managed = FindManaged(row.OwnershipKey);
                        if (managed != null)
                        {
                            result.Skipped.Add(new ApplyItemResult
                            {
                                Kind = "dimension",
                                RowId = row.RowId,
                                OwnershipKey = row.OwnershipKey,
                                ElementId = managed.Id.GetValue(),
                                ElementUniqueId = managed.UniqueId,
                                Message = "Managed annotation already present."
                            });
                            continue;
                        }

                        // Manual equivalent?
                        Dimension manual = null;
                        foreach (var dim in viewDims)
                        {
                            if (AnnotationOwnership.IsManaged(dim)) continue;
                            if (AnnotationOwnership.ManualDimEquivalent(dim, row, 3.0))
                            {
                                manual = dim;
                                break;
                            }
                        }

                        if (manual != null)
                        {
                            result.Skipped.Add(new ApplyItemResult
                            {
                                Kind = "dimension",
                                RowId = row.RowId,
                                OwnershipKey = row.OwnershipKey,
                                ElementId = manual.Id.GetValue(),
                                ElementUniqueId = manual.UniqueId,
                                Message = "Equivalent manual dimension retained."
                            });
                            continue;
                        }

                        // Partial conflict: existing dim shares some but not all refs
                        if (HasPartialConflict(doc, view, row))
                        {
                            result.Conflicts.Add(new ApplyItemResult
                            {
                                Kind = "dimension",
                                RowId = row.RowId,
                                OwnershipKey = row.OwnershipKey,
                                Message = "Partial overlap with existing user dimension — not modified."
                            });
                            continue;
                        }

                        try
                        {
                            var dim = AnnotationWriter.CreateDimension(doc, view, row);
                            if (dim == null)
                            {
                                result.Failed.Add(new ApplyItemResult
                                {
                                    Kind = "dimension",
                                    RowId = row.RowId,
                                    Message = "CreateDimension returned null."
                                });
                                tx.RollBack();
                                tg.RollBack();
                                result.RolledBack = true;
                                result.Success = false;
                                result.Message = "Failed creating dimension; transaction rolled back.";
                                // Clear any IDs that would be invalid
                                result.Created.Clear();
                                return result;
                            }

                            AnnotationOwnership.Write(dim, row.OwnershipKey, plan.Scope, plan.TargetViewUniqueId, plan.Feature, row.RowId);
                            result.Created.Add(new ApplyItemResult
                            {
                                Kind = "dimension",
                                RowId = row.RowId,
                                OwnershipKey = row.OwnershipKey,
                                ElementId = dim.Id.GetValue(),
                                ElementUniqueId = dim.UniqueId
                            });
                        }
                        catch (Exception ex)
                        {
                            tx.RollBack();
                            tg.RollBack();
                            result.RolledBack = true;
                            result.Success = false;
                            result.Created.Clear();
                            result.Failed.Add(new ApplyItemResult
                            {
                                Kind = "dimension",
                                RowId = row.RowId,
                                Message = ex.Message
                            });
                            result.Message = "Dimension create failed; rolled back.";
                            return result;
                        }
                    }

                    foreach (var callout in callouts)
                    {
                        var managed = FindManaged(callout.OwnershipKey);
                        if (managed != null)
                        {
                            result.Skipped.Add(new ApplyItemResult
                            {
                                Kind = "callout",
                                RowId = callout.CalloutId,
                                OwnershipKey = callout.OwnershipKey,
                                ElementId = managed.Id.GetValue(),
                                ElementUniqueId = managed.UniqueId,
                                Message = "Managed callout already present."
                            });
                            continue;
                        }

                        // Manual text with same content near position?
                        if (FindManualCallout(doc, view, callout) is TextNote existingNote)
                        {
                            result.Skipped.Add(new ApplyItemResult
                            {
                                Kind = "callout",
                                RowId = callout.CalloutId,
                                OwnershipKey = callout.OwnershipKey,
                                ElementId = existingNote.Id.GetValue(),
                                ElementUniqueId = existingNote.UniqueId,
                                Message = "Equivalent manual text note retained."
                            });
                            continue;
                        }

                        try
                        {
                            var note = AnnotationWriter.CreateTextNote(doc, view, callout);
                            if (note == null)
                            {
                                tx.RollBack();
                                tg.RollBack();
                                result.RolledBack = true;
                                result.Success = false;
                                result.Created.Clear();
                                result.Failed.Add(new ApplyItemResult
                                {
                                    Kind = "callout",
                                    RowId = callout.CalloutId,
                                    Message = "TextNote create returned null."
                                });
                                result.Message = "Callout create failed; rolled back.";
                                return result;
                            }

                            AnnotationOwnership.Write(note, callout.OwnershipKey, plan.Scope, plan.TargetViewUniqueId, plan.Feature, callout.CalloutId);
                            result.Created.Add(new ApplyItemResult
                            {
                                Kind = "textNote",
                                RowId = callout.CalloutId,
                                OwnershipKey = callout.OwnershipKey,
                                ElementId = note.Id.GetValue(),
                                ElementUniqueId = note.UniqueId
                            });

                            foreach (var lp in callout.Lines ?? Enumerable.Empty<DetailLinePlan>())
                            {
                                var line = AnnotationWriter.CreateDetailLine(doc, view, lp);
                                if (line == null) continue;
                                AnnotationOwnership.Write(line, callout.OwnershipKey + ":line", plan.Scope, plan.TargetViewUniqueId, plan.Feature, callout.CalloutId);
                                result.Created.Add(new ApplyItemResult
                                {
                                    Kind = "detailCurve",
                                    RowId = callout.CalloutId,
                                    OwnershipKey = callout.OwnershipKey + ":line",
                                    ElementId = line.Id.GetValue(),
                                    ElementUniqueId = line.UniqueId
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            tx.RollBack();
                            tg.RollBack();
                            result.RolledBack = true;
                            result.Success = false;
                            result.Created.Clear();
                            result.Failed.Add(new ApplyItemResult
                            {
                                Kind = "callout",
                                RowId = callout.CalloutId,
                                Message = ex.Message
                            });
                            result.Message = "Callout create failed; rolled back.";
                            return result;
                        }
                    }

                    tx.Commit();
                }

                tg.Assimilate();
                result.Success = result.Failed.Count == 0;
                result.RolledBack = false;
                result.Message =
                    $"created={result.Created.Count} skipped={result.Skipped.Count} conflicts={result.Conflicts.Count} failed={result.Failed.Count}";
                return result;
            }
            catch (Exception ex)
            {
                try { tg.RollBack(); } catch { /* ignore */ }
                result.RolledBack = true;
                result.Success = false;
                result.Created.Clear();
                result.Message = ex.Message;
                result.Failed.Add(new ApplyItemResult { Message = ex.Message });
                return result;
            }
        }

        private static ApplyAnnotationsResult Stale(ApplyAnnotationsResult result, string message)
        {
            result.Success = false;
            result.Message = message;
            result.Failed.Add(new ApplyItemResult
            {
                Kind = "plan",
                Message = message,
                OwnershipKey = PlanIssueCodes.StalePlan
            });
            return result;
        }

        private static bool HasPartialConflict(Document doc, View view, DimRowPlan row)
        {
            var wanted = new HashSet<string>(
                (row.References ?? Enumerable.Empty<StableRefDto>())
                .Select(r => r.StableRepresentation)
                .Where(s => !string.IsNullOrEmpty(s)));
            if (wanted.Count == 0) return false;

            foreach (var dim in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (AnnotationOwnership.IsManaged(dim)) continue;
                try
                {
                    var ra = dim.References;
                    if (ra == null) continue;
                    int hit = 0;
                    int total = ra.Size;
                    for (int i = 0; i < ra.Size; i++)
                    {
                        var s = ra.get_Item(i).ConvertToStableRepresentation(doc);
                        if (wanted.Contains(s)) hit++;
                    }
                    if (hit > 0 && hit < wanted.Count)
                        return true;
                }
                catch
                {
                    /* ignore */
                }
            }
            return false;
        }

        private static TextNote FindManualCallout(Document doc, View view, CalloutPlan callout)
        {
            var pos = PrecastGeometry.FromMm(callout.PositionMm);
            foreach (var note in new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>())
            {
                if (AnnotationOwnership.IsManaged(note)) continue;
                if (!string.Equals(note.Text?.Trim(), callout.Text?.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (pos != null && note.Coord.DistanceTo(pos) < PrecastAnnotationUnits.MmToFeet(500))
                    return note;
            }
            return null;
        }
    }
}
