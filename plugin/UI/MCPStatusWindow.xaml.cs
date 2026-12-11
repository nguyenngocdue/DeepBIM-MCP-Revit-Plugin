using Autodesk.Revit.UI;
using revit_mcp_plugin.Core;
using revit_mcp_plugin.Utils;
using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

namespace revit_mcp_plugin.UI
{
    public partial class MCPStatusWindow : Window
    {
        private readonly UIApplication _uiApp;
        private readonly DispatcherTimer _presenceTimer;

        private static readonly SolidColorBrush AccentBrush = new SolidColorBrush(Color.FromRgb(0x59, 0xDC, 0xCB));
        private static readonly SolidColorBrush RedBrush = new SolidColorBrush(Color.FromRgb(0xCC, 0x33, 0x33));
        private static readonly SolidColorBrush GrayBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

        public MCPStatusWindow(UIApplication uiApp)
        {
            InitializeComponent();
            _uiApp = uiApp;

            var chrome = new WindowChrome
            {
                CornerRadius = new CornerRadius(10),
                CaptionHeight = 44,
                ResizeBorderThickness = new Thickness(6)
            };
            WindowChrome.SetWindowChrome(this, chrome);
            RootBorder.SizeChanged += (s, _) => UpdateClip();

            Loaded += OnLoaded;
            _presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _presenceTimer.Tick += (s, ev) => RefreshZonix();
            SocketService.Instance.ClientSeen += OnClientSeen;
            Closed += (s, ev) =>
            {
                _presenceTimer.Stop();
                SocketService.Instance.ClientSeen -= OnClientSeen;
            };

            PluginDirText.Text = PathManager.GetPluginDirectoryPath();
            AppendLog($"Plugin: {PathManager.GetPluginDirectoryPath()}");
            AppendLog($"Commands: {PathManager.GetCommandsDirectoryPath()}");

            Loaded += (s, e) =>
            {
                RefreshStatus();
                RefreshZonix();
                _presenceTimer.Start();
                // Auto-start when opening panel if not running — so Cursor/Claude tools can connect without clicking Start
                if (!SocketService.Instance.IsRunning)
                {
                    try
                    {
                        var service = SocketService.Instance;
                        service.Initialize(_uiApp);
                        service.Start();
                        if (service.IsRunning)
                        {
                            AppendLog($">>> Auto-started on port {service.Port} (tools can connect now) <<<");
                            RefreshStatus();
                        }
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"[Auto-start] {ex.Message}");
                        RefreshStatus();
                    }
                }
            };
            Activated += (s, e) => RefreshStatus();

            RefreshStatus();
            RefreshZonix();
        }

        private void OnClientSeen()
        {
            var seen = SocketService.Instance.LastClient;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (seen != null)
                    AppendLog($"{seen.Name} called {seen.Method}");
                RefreshZonix();
            }));
        }

        private void RefreshZonix()
        {
            var zonix = SocketService.Instance.LastZonix;
            if (zonix == null)
            {
                ZonixIndicator.Fill = GrayBrush;
                ZonixText.Text = "Not connected";
                ZonixText.Foreground = new SolidColorBrush(Color.FromRgb(0x71, 0x71, 0x7A));
                return;
            }

            var age = DateTime.UtcNow - zonix.Utc;
            if (zonix.IsFresh)
            {
                ZonixIndicator.Fill = AccentBrush;
                ZonixText.Text = $"Connected · {FormatAge(age)} · {zonix.Method}";
                ZonixText.Foreground = AccentBrush;
            }
            else
            {
                ZonixIndicator.Fill = GrayBrush;
                ZonixText.Text = $"Last seen {zonix.Utc.ToLocalTime():HH:mm:ss} · {FormatAge(age)} ago";
                ZonixText.Foreground = new SolidColorBrush(Color.FromRgb(0x71, 0x71, 0x7A));
            }
        }

        private static string FormatAge(TimeSpan age)
        {
            if (age.TotalSeconds < 60) return $"{Math.Max(0, (int)age.TotalSeconds)}s";
            if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes} min";
            return $"{(int)age.TotalHours} h";
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            UpdateClip();
            BrandingAssets.Apply(this, TitleBarIcon);
        }

        private void UpdateClip()
        {
            if (RootBorder.ActualWidth <= 0 || RootBorder.ActualHeight <= 0) return;
            RootBorder.Clip = new RectangleGeometry(
                new Rect(0, 0, RootBorder.ActualWidth, RootBorder.ActualHeight), 10, 10);
        }

        private void RefreshStatus()
        {
            bool running = SocketService.Instance.IsRunning;
            int port = SocketService.Instance.Port;

            int lastPort = SocketService.GetLastUsedPort();
            PortText.Text = running ? port.ToString() : (lastPort > 0 ? lastPort.ToString() : "—");
            HttpPortText.Text = SocketService.Instance.HttpPort.ToString();

            string token = SocketService.Instance.HttpToken;
            if (string.IsNullOrEmpty(token) && File.Exists(SocketService.HttpTokenFilePath))
            {
                try { token = File.ReadAllText(SocketService.HttpTokenFilePath).Trim(); } catch { }
            }
            if (!string.IsNullOrEmpty(token))
            {
                TokenText.Text = token;
                CopyTokenButton.IsEnabled = true;
            }
            else
            {
                TokenText.Text = "— (Start to create)";
                CopyTokenButton.IsEnabled = false;
            }

            if (running)
            {
                StatusIndicator.Fill = AccentBrush;
                StatusText.Text = "Running";
                StatusText.Foreground = AccentBrush;
                StartButton.IsEnabled = false;
                StartButton.Opacity = 0.4;
                StopButton.IsEnabled = true;
                StopButton.Opacity = 1.0;
            }
            else
            {
                StatusIndicator.Fill = GrayBrush;
                StatusText.Text = "Stopped";
                StatusText.Foreground = RedBrush;
                StartButton.IsEnabled = true;
                StartButton.Opacity = 1.0;
                StopButton.IsEnabled = false;
                StopButton.Opacity = 0.4;
            }
        }

        private void CopyTokenButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string token = TokenText.Text?.Trim();
                if (string.IsNullOrEmpty(token) || token.StartsWith("—"))
                {
                    AppendLog("No token to copy — Start the server first.");
                    return;
                }
                Clipboard.SetText(token);
                AppendLog("Token copied to clipboard. Paste it into Zonix → Revit connection.");
            }
            catch (Exception ex)
            {
                AppendLog($"Copy failed: {ex.Message}");
            }
        }

        private void StartButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var service = SocketService.Instance;

                AppendLog("Initializing...");
                service.Initialize(_uiApp);
                AppendLog("Initialized.");

                AppendLog("Starting server (8080 or next free port)...");
                service.Start();

                if (service.IsRunning)
                {
                    AppendLog($">>> DeepBim-MCP Server is RUNNING on TCP {service.Port} / HTTP {service.HttpPort} <<<");
                    if (!string.IsNullOrEmpty(service.HttpToken))
                    {
                        AppendLog($"Token ready — click Copy (also in %APPDATA%\\DeepBim-MCP\\http-token.txt)");
                    }
                }
                else
                {
                    AppendLog("ERROR: Server failed to start.");
                }

                RefreshStatus();
            }
            catch (Exception ex)
            {
                AppendLog($"ERROR: {ex.Message}");
                RefreshStatus();
            }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                SocketService.Instance.Stop();
                AppendLog("DeepBim-MCP Server stopped.");
                RefreshStatus();
            }
            catch (Exception ex)
            {
                AppendLog($"ERROR stopping: {ex.Message}");
                RefreshStatus();
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void AppendLog(string message)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            LogText.Text += $"[{timestamp}] {message}\n";
            LogScroller.ScrollToEnd();
        }
    }
}
