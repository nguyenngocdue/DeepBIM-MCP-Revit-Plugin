using Newtonsoft.Json;

namespace RevitMCPCommandSet.Models.PrecastAnnotations
{
    /// <summary>
    /// Shared plan DTO for preview / apply / rollback / dedupe across view roles.
    /// Supports multi-center DIM chains and two-reference pair dims (thickness/depth/to-face).
    /// </summary>
    public class AnnotationPlan
    {
        public string SchemaVersion { get; set; } = AnnotationPlanSchema.Version;
        public DocumentIdentity Document { get; set; } = new();
        public string TargetViewUniqueId { get; set; }
        public long? TargetViewId { get; set; }
        public string AssemblyUniqueId { get; set; }
        public long? AssemblyId { get; set; }
        public string AssemblyMark { get; set; }
        public string Scope { get; set; } = "groutTube";
        public string ViewRole { get; set; }
        public string ViewRoleSource { get; set; } = "auto";
        public string Feature { get; set; } = "groutTube";
        public bool Unsupported { get; set; }
        public List<SampleViewRef> Samples { get; set; } = new();
        public List<DimRowPlan> DimRows { get; set; } = new();
        public List<CalloutPlan> Callouts { get; set; } = new();
        public List<PlanIssue> Issues { get; set; } = new();
        public bool CanWrite { get; set; }
        public PreviewProof Preview { get; set; }
        public string PlanFingerprint { get; set; }
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
        public Dictionary<string, object> Diagnostics { get; set; } = new();
    }

    public static class AnnotationPlanSchema
    {
        public const string Version = "1.0.0";
    }

    public class DocumentIdentity
    {
        public string Title { get; set; }
        public string PathName { get; set; }
        public Guid? ProjectId { get; set; }
        public string CentralPath { get; set; }
    }

    public class SampleViewRef
    {
        public string ViewUniqueId { get; set; }
        public long? ViewId { get; set; }
        public string ViewName { get; set; }
        public string AssemblyMark { get; set; }
        public string SheetNumber { get; set; }
        public double Score { get; set; }
        public string Reason { get; set; }
        public List<string> Evidence { get; set; } = new();
    }

    public class DimRowPlan
    {
        public string RowId { get; set; }
        /// <summary>chain = multi-center; pair = two refs (thickness/depth/clearance).</summary>
        public string Kind { get; set; } = "chain";
        public string Axis { get; set; }
        public string Side { get; set; }
        public double OffsetOutMm { get; set; }
        /// <summary>model = world mm; paper = sheet mm at view scale.</summary>
        public string OffsetBasis { get; set; } = "model";
        public string DimensionTypeName { get; set; }
        public List<StableRefDto> References { get; set; } = new();
        public List<double> ExpectedSegmentsMm { get; set; } = new();
        public XyzDto MeasureDirection { get; set; }
        public XyzDto OffsetDirection { get; set; }
        public double OffsetSign { get; set; } = 1.0;
        public XyzDto LineOriginMm { get; set; }
        public SampleProvenance Provenance { get; set; }
        public string OwnershipKey { get; set; }
        public string GroupKey { get; set; }
    }

    public class CalloutPlan
    {
        public string CalloutId { get; set; }
        public string Text { get; set; }
        public string TextNoteTypeName { get; set; }
        public XyzDto PositionMm { get; set; }
        public double RotationRad { get; set; }
        public List<DetailLinePlan> Lines { get; set; } = new();
        public List<string> LinkedInstanceUniqueIds { get; set; } = new();
        public CalloutGroupKey Group { get; set; }
        public SampleProvenance Provenance { get; set; }
        public string OwnershipKey { get; set; }
    }

    public class DetailLinePlan
    {
        public XyzDto StartMm { get; set; }
        public XyzDto EndMm { get; set; }
        public string LineStyleName { get; set; }
        public string Role { get; set; } = "leader";
    }

    public class StableRefDto
    {
        public string ElementUniqueId { get; set; }
        public long? ElementId { get; set; }
        public string StableRepresentation { get; set; }
        public string Role { get; set; }
        public string FamilyName { get; set; }
        public string SymbolName { get; set; }
        public XyzDto ApproximatePointMm { get; set; }
    }

    public class SampleProvenance
    {
        public string SampleViewUniqueId { get; set; }
        public string SampleViewName { get; set; }
        public long? SampleAnnotationId { get; set; }
        public string SampleAnnotationUniqueId { get; set; }
        public string Notes { get; set; }
    }

    public class PlanIssue
    {
        public string Code { get; set; }
        public string Severity { get; set; } = "error";
        public string Message { get; set; }
        public string RowId { get; set; }
        public string ElementUniqueId { get; set; }
        public Dictionary<string, object> Data { get; set; }
    }

    public class PreviewProof
    {
        public bool RolledBack { get; set; } = true;
        public int CreatedTempCount { get; set; }
        public List<SegmentCheck> SegmentChecks { get; set; } = new();
        public List<string> LayoutNotes { get; set; } = new();
    }

    public class SegmentCheck
    {
        public string RowId { get; set; }
        public List<double> ExpectedMm { get; set; } = new();
        public List<double> ActualMm { get; set; } = new();
        public bool Matched { get; set; }
        public bool Reversed { get; set; }
        public double ToleranceMm { get; set; }
        public string Message { get; set; }
    }

    public class XyzDto
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }

        public XyzDto() { }

        public XyzDto(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public class ApplyAnnotationsRequest
    {
        public AnnotationPlan Plan { get; set; }
    }

    public class ApplyAnnotationsResult
    {
        public string SchemaVersion { get; set; } = AnnotationPlanSchema.Version;
        public bool Success { get; set; }
        public bool RolledBack { get; set; }
        public string Message { get; set; }
        public List<ApplyItemResult> Created { get; set; } = new();
        public List<ApplyItemResult> Updated { get; set; } = new();
        public List<ApplyItemResult> Skipped { get; set; } = new();
        public List<ApplyItemResult> Conflicts { get; set; } = new();
        public List<ApplyItemResult> Failed { get; set; } = new();
    }

    public class ApplyItemResult
    {
        public string Kind { get; set; }
        public string OwnershipKey { get; set; }
        public string RowId { get; set; }
        public long? ElementId { get; set; }
        public string ElementUniqueId { get; set; }
        public string Message { get; set; }
    }

    public static class PlanIssueCodes
    {
        public const string NoGroutTube = "no_grout_tube";
        public const string MissingReference = "missing_reference";
        public const string AlreadyAnnotated = "already_annotated";
        public const string PlanReady = "plan_ready";
        public const string Unsupported = "unsupported";
        public const string NoSample = "no_sample";
        public const string StalePlan = "stale_plan";
        public const string AmbiguousCalloutLine = "ambiguous_callout_line";
        public const string PreviewMismatch = "preview_mismatch";
        public const string LayoutWarning = "layout_warning";
    }
}
