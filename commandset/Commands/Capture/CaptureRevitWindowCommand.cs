using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Driver;
using RevitMCPCommandSet.Driver.Capture;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Commands.Capture
{
    /// <summary>
    /// capture_revit_window — WGC screenshot of the main Revit window.
    /// Socket thread only: uses cached HWND, no ExternalEvent, no Revit API.
    /// </summary>
    public class CaptureRevitWindowCommand : IRevitCommand
    {
        public string CommandName => "capture_revit_window";

        public CaptureRevitWindowCommand(UIApplication uiApp) { }

        public object Execute(JObject parameters, string requestId)
        {
            try
            {
                int timeoutMs = parameters?["timeoutMs"]?.Value<int>() ?? 5000;
                if (timeoutMs < 500) timeoutMs = 500;
                if (timeoutMs > 15000) timeoutMs = 15000;

                var captured = WindowCapture.CaptureMainWindow(timeoutMs);
                if (!captured.Ok)
                    return RcdRuntime.Fail(captured.ErrorCode, captured.Message);

                return RcdRuntime.Ok(new
                {
                    mimeType = captured.MimeType,
                    pngBase64 = captured.PngBase64,
                    width = captured.Width,
                    height = captured.Height
                });
            }
            catch (Exception ex)
            {
                return RcdRuntime.FailFromException(ex);
            }
        }
    }
}
