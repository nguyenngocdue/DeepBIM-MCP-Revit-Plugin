using Autodesk.Revit.UI;
using RevitMCPCommandSet.Models.PrecastAnnotations;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Services.PrecastAnnotations
{
    public class ApplyPrecastAnnotationsEventHandler : IExternalEventHandler, IWaitableExternalEventHandler
    {
        private readonly ManualResetEvent _resetEvent = new(false);
        private AnnotationPlan _plan;

        public ApplyAnnotationsResult Result { get; private set; }
        public Exception Error { get; private set; }

        public void SetParameters(AnnotationPlan plan)
        {
            _plan = plan;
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
                var doc = app.ActiveUIDocument?.Document
                    ?? throw new InvalidOperationException("No active document.");
                Result = ApplyPrecastAnnotationsService.Apply(doc, _plan);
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

        public string GetName() => "ApplyPrecastAnnotationsEventHandler";
    }
}
