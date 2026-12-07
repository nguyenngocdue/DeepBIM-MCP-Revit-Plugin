namespace RevitMCPCommandSet.Models.PrecastAnnotations
{
    /// <summary>
    /// Split from AnnotationPlanModels so unit tests can link this type without Revit.
    /// </summary>
    public class CalloutGroupKey
    {
        public double? DiameterMm { get; set; }
        public double? LengthMm { get; set; }
        public string Face { get; set; }
        public string SymbolHint { get; set; }
        public int Count { get; set; }
    }
}
