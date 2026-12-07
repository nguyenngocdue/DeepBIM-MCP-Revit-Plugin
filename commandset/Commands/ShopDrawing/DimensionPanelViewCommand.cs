using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Services.ShopDrawing;
using RevitMCPSDK.API.Base;

namespace RevitMCPCommandSet.Commands.ShopDrawing
{
    /// <summary>
    /// MCP tool: dimension_panel_view — place shop-drawing dimensions on one assembly (panel) view
    /// by the project conventions learned in EmbedDimPlanner. Default: the active view.
    /// </summary>
    public class DimensionPanelViewCommand : ExternalEventCommandBase
    {
        private DimensionPanelViewEventHandler _handler => (DimensionPanelViewEventHandler)Handler;

        public override string CommandName => "dimension_panel_view";

        public DimensionPanelViewCommand(UIApplication uiApp) : base(new DimensionPanelViewEventHandler(), uiApp) { }

        public override object Execute(JObject parameters, string requestId)
        {
            long? viewId = null;
            var tok = parameters?["viewId"];
            if (tok != null && tok.Type != JTokenType.Null && long.TryParse(tok.ToString(), out var parsed)) viewId = parsed;
            var wipe = parameters?.Value<bool?>("wipe") ?? false;
            var role = parameters?.Value<string>("role");
            var timeoutMs = parameters?.Value<int?>("timeoutMs") ?? 120000;
            if (timeoutMs < 5000) timeoutMs = 5000;
            if (timeoutMs > 180000) timeoutMs = 180000;

            _handler.SetParameters(viewId, wipe, role);
            if (!RaiseAndWaitForCompletion(timeoutMs))
                throw new TimeoutException($"dimension_panel_view timed out after {timeoutMs} ms. Close Revit dialogs and retry.");
            if (_handler.Error != null)
                throw new Exception(_handler.Error.Message, _handler.Error);
            return _handler.Result ?? throw new InvalidOperationException("Revit returned no result for dimension_panel_view.");
        }
    }
}
