using System;
using System.IO;
using System.Reflection;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using revit_mcp_plugin.Utils;

namespace revit_mcp_plugin.Core
{
    public class Application : IExternalApplication
    {
        private const string TabName = "DeepBim-MCP";
        private const string PanelNameServer = "Server";
        private const string PanelNameTools = "Tools";
        private PushButton _connectButton;
        private bool _ribbonLinked;
        private string _ribbonName = "";

        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                string loc = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string dir = Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        PathManager.SetPluginDirectory(dir);
                }
            }
            catch { }

            try
            {
                application.CreateRibbonTab(TabName);
            }
            catch { /* tab may already exist */ }

            RibbonPanel mcpPanel = application.CreateRibbonPanel(TabName, PanelNameServer);

            PushButtonData toggleButton = new PushButtonData(
                "ID_TOGGLE_MCP",
                "Connect\r\nServer",
                Assembly.GetExecutingAssembly().Location,
                "revit_mcp_plugin.Core.MCPServiceConnection");
            toggleButton.ToolTip = "Start or stop MCP server connection";
            toggleButton.LargeImage = RibbonIconHelper.GetLargeImage("mcp");
            toggleButton.Image = RibbonIconHelper.GetSmallImage("mcp");
            _connectButton = mcpPanel.AddItem(toggleButton) as PushButton;
            application.Idling += OnIdling;

            PushButtonData settingsButton = new PushButtonData(
                "ID_MCP_SETTINGS",
                "Settings",
                Assembly.GetExecutingAssembly().Location,
                "revit_mcp_plugin.Core.Settings");
            settingsButton.ToolTip = "MCP Plugin Settings";
            settingsButton.LargeImage = RibbonIconHelper.GetLargeImage("settings");
            settingsButton.Image = RibbonIconHelper.GetSmallImage("settings");
            mcpPanel.AddItem(settingsButton);

            PushButtonData zonixButton = new PushButtonData(
                "ID_CONNECT_ZONIX",
                "Connect to\r\nZonix",
                Assembly.GetExecutingAssembly().Location,
                "revit_mcp_plugin.Core.ConnectZonix");
            zonixButton.ToolTip = "Let your Zonix workflows run on this Revit (paste your Zonix API key once)";
            zonixButton.LargeImage = RibbonIconHelper.GetLargeImage("mcp");
            zonixButton.Image = RibbonIconHelper.GetSmallImage("mcp");
            mcpPanel.AddItem(zonixButton);

            // When a Zonix key was saved before, reconnect this Revit once it is ready.
            if (ZonixLink.Instance.HasKey)
                application.ControlledApplication.ApplicationInitialized += ResumeZonix;

            // RibbonPanel toolsPanel = application.CreateRibbonPanel(TabName, PanelNameTools);
            // // PushButtonData exportSheetsButton = new PushButtonData(
            // //     "ID_EXPORT_SHEETS",
            // //     "Export Sheets\r\nto Excel",
            // //     Assembly.GetExecutingAssembly().Location,
            // //     "revit_mcp_plugin.Core.ExportSheetsToExcel");
            // // exportSheetsButton.ToolTip = "Export all sheets with selected properties to Excel";
            // // exportSheetsButton.LargeImage = RibbonIconHelper.GetLargeImage("export");
            // // exportSheetsButton.Image = RibbonIconHelper.GetSmallImage("export");
            // toolsPanel.AddItem(exportSheetsButton);

            return Result.Succeeded;
        }

        private static void ResumeZonix(object sender, Autodesk.Revit.DB.Events.ApplicationInitializedEventArgs e)
        {
            try
            {
                var uiApp = new UIApplication(sender as Autodesk.Revit.ApplicationServices.Application);
                var service = SocketService.Instance;
                if (!service.IsRunning)
                {
                    service.Initialize(uiApp);
                    service.Start();
                }
                ZonixLink.Instance.ResumeInBackground(service.HttpPort, () => service.HttpToken);
            }
            catch { /* the user can still click Connect to Zonix */ }
        }

        private void OnIdling(object sender, IdlingEventArgs e)
        {
            try
            {
                var seen = SocketService.Instance.LastClient;
                bool linked = seen != null && seen.IsFresh;
                string name = linked ? seen.Name : "";
                if (linked == _ribbonLinked && name == _ribbonName) return;
                _ribbonLinked = linked;
                _ribbonName = name;
                if (_connectButton == null) return;
                if (linked)
                {
                    string label = name.Length <= 12 ? name : name.Substring(0, 12);
                    _connectButton.ItemText = label + "\r\nlinked";
                    _connectButton.ToolTip = name + " is reaching this Revit (" + seen.Method + ").";
                    _connectButton.LargeImage = RibbonIconHelper.GetLargeImage("linked");
                    _connectButton.Image = RibbonIconHelper.GetSmallImage("linked");
                }
                else
                {
                    _connectButton.ItemText = "Connect\r\nServer";
                    _connectButton.ToolTip = seen == null
                        ? "Start or stop MCP server connection"
                        : "Last caller " + seen.Name + " at " + seen.Utc.ToLocalTime().ToString("HH:mm:ss") + ". Open the panel to check Zonix.";
                    _connectButton.LargeImage = RibbonIconHelper.GetLargeImage("mcp");
                    _connectButton.Image = RibbonIconHelper.GetSmallImage("mcp");
                }
            }
            catch { }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try { ZonixLink.Instance.Shutdown(); } catch { }
            try
            {
                application.Idling -= OnIdling;
                if (SocketService.Instance.IsRunning)
                {
                    SocketService.Instance.Stop();
                }
            }
            catch { }

            return Result.Succeeded;
        }
    }
}
