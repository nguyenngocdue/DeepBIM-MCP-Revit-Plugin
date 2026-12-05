using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Services.ShopDrawing;
using RevitMCPSDK.API.Base;

namespace RevitMCPCommandSet.Commands.ShopDrawing
{
    /// <summary>
    /// MCP tool: create_precast_shop_drawing
    /// Clone a finished family template sheet onto an assembly-bound shop drawing.
    /// </summary>
    public class CreatePrecastShopDrawingCommand : ExternalEventCommandBase
    {
        private CreatePrecastShopDrawingEventHandler _handler =>
            (CreatePrecastShopDrawingEventHandler)Handler;

        public override string CommandName => "create_precast_shop_drawing";

        public CreatePrecastShopDrawingCommand(UIApplication uiApp)
            : base(new CreatePrecastShopDrawingEventHandler(), uiApp)
        {
        }

        public override object Execute(JObject parameters, string requestId)
        {
            var panelMark = parameters?.Value<string>("panelMark")?.Trim();
            long? assemblyId = null;
            var assemblyIdToken = parameters?["assemblyId"];
            if (assemblyIdToken != null && assemblyIdToken.Type != JTokenType.Null)
            {
                if (assemblyIdToken.Type == JTokenType.Integer)
                    assemblyId = assemblyIdToken.Value<long>();
                else if (long.TryParse(assemblyIdToken.ToString(), out var parsed))
                    assemblyId = parsed;
            }

            if (string.IsNullOrWhiteSpace(panelMark) && !assemblyId.HasValue)
                throw new ArgumentException("Missing required parameter: panelMark (or assemblyId)");

            var templateSheet = parameters?.Value<string>("templateSheet");
            var sheetNumber = parameters?.Value<string>("sheetNumber");
            var dryRun = parameters?.Value<bool?>("dryRun") ?? false;
            var timeoutMs = parameters?.Value<int?>("timeoutMs") ?? 120000;
            if (timeoutMs < 5000) timeoutMs = 5000;
            if (timeoutMs > 180000) timeoutMs = 180000;

            _handler.SetParameters(panelMark, templateSheet, sheetNumber, dryRun, assemblyId);

            if (!RaiseAndWaitForCompletion(timeoutMs))
                throw new TimeoutException(
                    $"create_precast_shop_drawing timed out after {timeoutMs} ms. Close Revit dialogs and retry.");

            if (_handler.Error != null)
                throw new Exception(_handler.Error.Message, _handler.Error);

            return _handler.Result
                ?? throw new InvalidOperationException("Revit returned no result for create_precast_shop_drawing.");
        }
    }
}
