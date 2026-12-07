using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public class PlanPrecastAnnotationsEventHandler : IExternalEventHandler, IWaitableExternalEventHandler
    {
        private readonly ManualResetEvent _resetEvent = new(false);
        private PlanPrecastAnnotationsArgs _args = new();

        public AnnotationPlan Result { get; private set; }
        public Exception Error { get; private set; }

        public void SetParameters(PlanPrecastAnnotationsArgs args)
        {
            _args = args ?? new PlanPrecastAnnotationsArgs();
            Error = null;
            Result = null;
            _resetEvent.Reset();
        }

        public bool WaitForCompletion(int timeoutMilliseconds = 120000) =>
            _resetEvent.WaitOne(timeoutMilliseconds);

        public void Execute(UIApplication app)
        {
            try
            {
                var uidoc = app.ActiveUIDocument
                    ?? throw new InvalidOperationException("No active UIDocument.");
                var doc = uidoc.Document
                    ?? throw new InvalidOperationException("No active document.");
                Result = PlanPrecastAnnotationsService.Plan(doc, uidoc, _args);
            }
            catch (Exception ex)
            {
                Error = ex;
                Result = null;
            }
            finally
            {
                _resetEvent.Set();
            }
        }

        public string GetName() => "PlanPrecastAnnotationsEventHandler";
    }
}
