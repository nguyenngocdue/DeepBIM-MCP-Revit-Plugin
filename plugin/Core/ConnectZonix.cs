using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace revit_mcp_plugin.Core
{
    /// <summary>
    /// Ribbon "Connect to Zonix": asks once for the Zonix API key, starts the MCP
    /// service and the tunnel when needed, and saves this Revit as the user's
    /// Revit connection in Zonix.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class ConnectZonix : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                var window = new ConnectZonixWindow(commandData.Application);
                _ = new System.Windows.Interop.WindowInteropHelper(window)
                {
                    Owner = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle
                };
                window.Show();
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("DeepBim-MCP", "Could not open Connect to Zonix:\n\n" + ex.Message);
                message = ex.Message;
                return Result.Failed;
            }
        }
    }

    internal sealed class ConnectZonixWindow : Window
    {
        private readonly UIApplication _uiApp;
        private readonly System.Windows.Controls.TextBox _key = new System.Windows.Controls.TextBox { Height = 28, Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        private readonly Button _connect = new Button { Content = "Connect", MinWidth = 96, Height = 30, IsDefault = true };
        private readonly Button _forget = new Button { Content = "Disconnect", MinWidth = 96, Height = 30, Margin = new Thickness(8, 0, 0, 0) };
        private readonly Button _close = new Button { Content = "Close", MinWidth = 80, Height = 30, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };

        public ConnectZonixWindow(UIApplication uiApp)
        {
            _uiApp = uiApp;
            Title = "Connect to Zonix";
            Width = 460;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var link = ZonixLink.Instance;
            var root = new StackPanel { Margin = new Thickness(16) };
            root.Children.Add(new TextBlock
            {
                Text = "Zonix runs your workflows on this Revit. Paste your Zonix API key once "
                    + "(Zonix > API keys). The plugin keeps the connection up to date when the tunnel changes.",
                TextWrapping = TextWrapping.Wrap,
            });
            root.Children.Add(new TextBlock
            {
                Text = "Zonix API key",
                Margin = new Thickness(0, 12, 0, 0),
                FontWeight = FontWeights.SemiBold,
            });
            _key.Text = link.SavedKey;
            root.Children.Add(_key);
            _status.Text = link.LastStatus;
            root.Children.Add(_status);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0),
            };
            buttons.Children.Add(_connect);
            buttons.Children.Add(_forget);
            buttons.Children.Add(_close);
            root.Children.Add(buttons);
            Content = root;

            _forget.IsEnabled = link.HasKey;
            _connect.Click += async (_, __) => await ConnectAsync();
            _forget.Click += (_, __) =>
            {
                ZonixLink.Instance.Forget();
                _key.Text = "";
                _forget.IsEnabled = false;
                Show("Disconnected. Zonix keeps the saved connection until you delete it there.", false);
                TaskDialog.Show("Connect to Zonix", "Disconnected.\n\nZonix keeps the saved connection until you delete it there.");
            };
            _close.Click += (_, __) => Close();
        }

        private async Task ConnectAsync()
        {
            string key = _key.Text.Trim();
            string token;
            int port;
            try
            {
                var service = SocketService.Instance;
                if (!service.IsRunning)
                {
                    service.Initialize(_uiApp);
                    service.Start();
                }
                token = service.HttpToken;
                port = service.HttpPort;
            }
            catch (Exception ex)
            {
                Show("Could not start the MCP service: " + ex.Message, true);
                TaskDialog.Show("Connect to Zonix", "Could not start the MCP service:\n\n" + ex.Message);
                return;
            }

            _connect.IsEnabled = false;
            Show("Connecting… (starting the tunnel can take up to a minute)", false);
            try
            {
                string result = await Task.Run(() => ZonixLink.Instance.Connect(key, port, token));
                _forget.IsEnabled = true;
                Show(result, false);
                TaskDialog.Show("Connect to Zonix", "Connected.\n\n" + result);
            }
            catch (Exception ex)
            {
                Show(ex.Message, true);
                TaskDialog.Show("Connect to Zonix", "Could not connect to Zonix:\n\n" + ex.Message);
            }
            finally
            {
                _connect.IsEnabled = true;
            }
        }

        private void Show(string text, bool error)
        {
            _status.Text = text;
            _status.Foreground = error ? Brushes.Firebrick : Brushes.Black;
        }
    }
}
