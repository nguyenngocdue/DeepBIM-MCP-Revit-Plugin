using System.Collections.Generic;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPCommandSet.Services.PrecastAnnotations;
using RevitMCPSDK.API.Base;

namespace RevitMCPCommandSet.Commands.PrecastAnnotations
{
    /// <summary>
    /// MCP tool: apply_precast_annotations — commit a previously planned AnnotationPlan.
    /// </summary>
    public class ApplyPrecastAnnotationsCommand : ExternalEventCommandBase
    {
        private ApplyPrecastAnnotationsEventHandler _handler =>
            (ApplyPrecastAnnotationsEventHandler)Handler;

        public override string CommandName => "apply_precast_annotations";

        public ApplyPrecastAnnotationsCommand(UIApplication uiApp)
            : base(new ApplyPrecastAnnotationsEventHandler(), uiApp)
        {
        }

        public override object Execute(JObject parameters, string requestId)
        {
            AnnotationPlan plan = UnwrapPlan(parameters);

            if (plan == null)
                throw new ArgumentException("Missing plan object (pass { plan: {...} } from plan_precast_annotations).");

            var timeoutMs = parameters?.Value<int?>("timeoutMs") ?? 120000;
            if (timeoutMs < 5000) timeoutMs = 5000;
            if (timeoutMs > 180000) timeoutMs = 180000;

            _handler.SetParameters(plan);

            if (!RaiseAndWaitForCompletion(timeoutMs))
                throw new TimeoutException($"apply_precast_annotations timed out after {timeoutMs} ms.");

            if (_handler.Error != null)
                throw new Exception(_handler.Error.Message, _handler.Error);

            return _handler.Result
                ?? throw new InvalidOperationException("Revit returned no result for apply_precast_annotations.");
        }

        /// <summary>
        /// Accepts plan at root, under "plan", or nested plugin envelopes
        /// (result.Response / Response) so Zonix can pass the plan node output as-is.
        /// </summary>
        internal static AnnotationPlan UnwrapPlan(JObject parameters)
        {
            if (parameters == null) return null;

            var settings = new Newtonsoft.Json.JsonSerializerSettings
            {
                MissingMemberHandling = Newtonsoft.Json.MissingMemberHandling.Ignore
            };
            var serializer = Newtonsoft.Json.JsonSerializer.Create(settings);

            foreach (var token in CandidatePlanTokens(parameters))
            {
                if (token == null || token.Type != JTokenType.Object) continue;
                try
                {
                    var plan = token.ToObject<AnnotationPlan>(serializer);
                    if (plan != null &&
                        (!string.IsNullOrEmpty(plan.SchemaVersion) ||
                         plan.DimRows?.Count > 0 ||
                         plan.Callouts?.Count > 0 ||
                         !string.IsNullOrEmpty(plan.TargetViewUniqueId)))
                        return plan;
                }
                catch
                {
                    /* try next shape */
                }
            }

            return null;
        }

        private static IEnumerable<JToken> CandidatePlanTokens(JObject parameters)
        {
            yield return parameters["plan"];
            yield return parameters["Plan"];
            yield return parameters["Response"];
            yield return parameters["response"];

            var result = parameters["result"] as JObject ?? parameters["Result"] as JObject;
            if (result != null)
            {
                yield return result["plan"];
                yield return result["Plan"];
                yield return result["Response"];
                yield return result["response"];
                yield return result;
            }

            // Whole payload is the plan (PascalCase or camelCase).
            if (parameters["schemaVersion"] != null || parameters["SchemaVersion"] != null ||
                parameters["dimRows"] != null || parameters["DimRows"] != null)
                yield return parameters;
        }
    }
}
