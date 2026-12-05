using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Services;
using RevitMCPSDK.API.Base;

namespace RevitMCPCommandSet.Commands.Hpce
{
    public class StatusCommand : ExternalEventCommandBase
    {
        private StatusEventHandler _handler => (StatusEventHandler)Handler;
        public override string CommandName => "status";
        public StatusCommand(UIApplication uiApp) : base(new StatusEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            if (!RaiseAndWaitForCompletion(15000)) throw new TimeoutException("status timed out.");
            return _handler.Result;
        }
    }

    public class ListSheetsCommand : ExternalEventCommandBase
    {
        private ListSheetsEventHandler _handler => (ListSheetsEventHandler)Handler;
        public override string CommandName => "list_sheets";
        public ListSheetsCommand(UIApplication uiApp) : base(new ListSheetsEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(30000)) throw new TimeoutException("list_sheets timed out.");
            return _handler.Result;
        }
    }

    public class ListSheetViewsCommand : ExternalEventCommandBase
    {
        private ListSheetViewsEventHandler _handler => (ListSheetViewsEventHandler)Handler;
        public override string CommandName => "list_sheet_views";
        public ListSheetViewsCommand(UIApplication uiApp) : base(new ListSheetViewsEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(20000)) throw new TimeoutException("list_sheet_views timed out.");
            return _handler.Result;
        }
    }

    public class OpenViewCommand : ExternalEventCommandBase
    {
        private OpenViewEventHandler _handler => (OpenViewEventHandler)Handler;
        public override string CommandName => "open_view";
        public OpenViewCommand(UIApplication uiApp) : base(new OpenViewEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(20000)) throw new TimeoutException("open_view timed out.");
            return _handler.Result;
        }
    }

    public class CaptureViewCommand : ExternalEventCommandBase
    {
        private CaptureViewEventHandler _handler => (CaptureViewEventHandler)Handler;
        public override string CommandName => "capture_view";
        public CaptureViewCommand(UIApplication uiApp) : base(new CaptureViewEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("capture_view timed out.");
            return _handler.Result;
        }
    }

    public class QueryElementsCommand : ExternalEventCommandBase
    {
        private QueryElementsEventHandler _handler => (QueryElementsEventHandler)Handler;
        public override string CommandName => "query_elements";
        public QueryElementsCommand(UIApplication uiApp) : base(new QueryElementsEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("query_elements timed out.");
            return _handler.Result;
        }
    }

    public class GetElementDetailsCommand : ExternalEventCommandBase
    {
        private GetElementDetailsEventHandler _handler => (GetElementDetailsEventHandler)Handler;
        public override string CommandName => "get_element_details";
        public GetElementDetailsCommand(UIApplication uiApp) : base(new GetElementDetailsEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("get_element_details timed out.");
            return _handler.Result;
        }
    }

    public class SetParametersCommand : ExternalEventCommandBase
    {
        private SetParametersEventHandler _handler => (SetParametersEventHandler)Handler;
        public override string CommandName => "set_parameters";
        public SetParametersCommand(UIApplication uiApp) : base(new SetParametersEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("set_parameters timed out.");
            return _handler.Result;
        }
    }

    public class TransformElementsCommand : ExternalEventCommandBase
    {
        private TransformElementsEventHandler _handler => (TransformElementsEventHandler)Handler;
        public override string CommandName => "transform_elements";
        public TransformElementsCommand(UIApplication uiApp) : base(new TransformElementsEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("transform_elements timed out.");
            return _handler.Result;
        }
    }

    public class ChangeElementTypeCommand : ExternalEventCommandBase
    {
        private ChangeElementTypeEventHandler _handler => (ChangeElementTypeEventHandler)Handler;
        public override string CommandName => "change_element_type";
        public ChangeElementTypeCommand(UIApplication uiApp) : base(new ChangeElementTypeEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("change_element_type timed out.");
            return _handler.Result;
        }
    }

    public class CreateTextNoteCommand : ExternalEventCommandBase
    {
        private CreateTextNoteEventHandler _handler => (CreateTextNoteEventHandler)Handler;
        public override string CommandName => "create_text_note";
        public CreateTextNoteCommand(UIApplication uiApp) : base(new CreateTextNoteEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(20000)) throw new TimeoutException("create_text_note timed out.");
            return _handler.Result;
        }
    }

    public class TagElementsCommand : ExternalEventCommandBase
    {
        private TagElementsEventHandler _handler => (TagElementsEventHandler)Handler;
        public override string CommandName => "tag_elements";
        public TagElementsCommand(UIApplication uiApp) : base(new TagElementsEventHandler(), uiApp) { }
        public override object Execute(JObject parameters, string requestId)
        {
            _handler.Parameters = parameters ?? new JObject();
            if (!RaiseAndWaitForCompletion(60000)) throw new TimeoutException("tag_elements timed out.");
            return _handler.Result;
        }
    }
}
