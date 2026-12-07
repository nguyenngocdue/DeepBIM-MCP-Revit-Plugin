using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Services.PrecastAnnotations;
using RevitMCPSDK.API.Base;

namespace RevitMCPCommandSet.Commands.PrecastAnnotations
{
    /// <summary>
    /// MCP tool: plan_precast_annotations — build a previewable AnnotationPlan (v1: PLAN + groutTube).
    /// </summary>
    public class PlanPrecastAnnotationsCommand : ExternalEventCommandBase
    {
        private PlanPrecastAnnotationsEventHandler _handler =>
            (PlanPrecastAnnotationsEventHandler)Handler;

        public override string CommandName => "plan_precast_annotations";

        public PlanPrecastAnnotationsCommand(UIApplication uiApp)
            : base(new PlanPrecastAnnotationsEventHandler(), uiApp)
        {
        }

        public override object Execute(JObject parameters, string requestId)
        {
            var args = new PlanPrecastAnnotationsArgs
            {
                Scope = parameters?.Value<string>("scope") ?? "groutTube",
                Target = parameters?.Value<string>("target") ?? "activeView",
                ViewRole = parameters?.Value<string>("viewRole") ?? "auto",
                ViewUniqueId = parameters?.Value<string>("viewUniqueId"),
                SkipPreview = parameters?.Value<bool?>("skipPreview") ?? false,
                ForceApiPreview = parameters?.Value<bool?>("forceApiPreview") ?? false,
                Train = parameters?.Value<bool?>("train")
                        ?? parameters?.Value<bool?>("learnFromSamples")
                        ?? false
            };

            var viewIdToken = parameters?["viewId"];
            if (viewIdToken != null && viewIdToken.Type != JTokenType.Null)
            {
                if (viewIdToken.Type == JTokenType.Integer)
                    args.ViewId = viewIdToken.Value<long>();
                else if (long.TryParse(viewIdToken.ToString(), out var vid))
                    args.ViewId = vid;
            }

            var samples = parameters?["sampleViewIds"] as JArray;
            if (samples != null)
            {
                args.SampleViewIds = new List<long>();
                foreach (var t in samples)
                {
                    if (t.Type == JTokenType.Integer)
                        args.SampleViewIds.Add(t.Value<long>());
                    else if (long.TryParse(t.ToString(), out var sid))
                        args.SampleViewIds.Add(sid);
                }
            }

            var timeoutMs = parameters?.Value<int?>("timeoutMs") ?? 120000;
            if (timeoutMs < 5000) timeoutMs = 5000;
            if (timeoutMs > 180000) timeoutMs = 180000;

            _handler.SetParameters(args);

            if (!RaiseAndWaitForCompletion(timeoutMs))
                throw new TimeoutException($"plan_precast_annotations timed out after {timeoutMs} ms.");

            if (_handler.Error != null)
                throw new Exception(_handler.Error.Message, _handler.Error);

            return _handler.Result
                ?? throw new InvalidOperationException("Revit returned no result for plan_precast_annotations.");
        }
    }
}
