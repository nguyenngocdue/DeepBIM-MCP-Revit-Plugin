using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace revit_mcp_plugin.Core
{
    /// <summary>
    /// Links this Revit session to the user's Zonix account. It finds the public
    /// tunnel URL of the plugin (a Cloudflare quick tunnel), saves it with the
    /// plugin token as the user's Revit connection in Zonix, and saves it again
    /// whenever the tunnel URL changes. Zonix workflows that use "the caller's
    /// own Revit" then reach this session.
    /// </summary>
    public sealed class ZonixLink
    {
        public static ZonixLink Instance { get; } = new ZonixLink();

        public const string DefaultApiBase = "https://api.deepbim.app";
        private const string CredentialType = "revit";
        private const int OwnMetricsPort = 20249;
        private static readonly int[] MetricsPorts = { OwnMetricsPort, 20241, 20242, 20243, 20244, 20245 };
        private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(2);

        private static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DeepBim-MCP", "zonix.json");

        private readonly object _gate = new object();
        private Timer _timer;
        private Process _tunnel;
        private string _lastSavedUrl;

        /// <summary>What the last connect or refresh did, for the UI.</summary>
        public string LastStatus { get; private set; } = "Not connected to Zonix.";

        public string ConnectionName => "Revit - " + Environment.MachineName;

        private ZonixLink() { }

        // ---------------------------------------------------------------- settings

        private sealed class Saved
        {
            public string ApiBase { get; set; }
            public string Key { get; set; }
        }

        public bool HasKey => !string.IsNullOrEmpty(LoadKey());

        /// <summary>The saved API key, or empty when none is saved.</summary>
        public string SavedKey => LoadKey() ?? "";

        public string ApiBase => LoadSaved()?.ApiBase ?? DefaultApiBase;

        private static Saved LoadSaved()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return null;
                return JsonConvert.DeserializeObject<Saved>(File.ReadAllText(SettingsPath));
            }
            catch { return null; }
        }

        private static string LoadKey()
        {
            var saved = LoadSaved();
            if (string.IsNullOrEmpty(saved?.Key)) return null;
            try
            {
                return Encoding.UTF8.GetString(Dpapi.Unprotect(Convert.FromBase64String(saved.Key)));
            }
            catch { return null; }
        }

        private static void SaveKey(string key, string apiBase)
        {
            var sealedKey = Convert.ToBase64String(Dpapi.Protect(Encoding.UTF8.GetBytes(key)));
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
            File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(
                new Saved { ApiBase = apiBase, Key = sealedKey }, Formatting.Indented));
        }

        public void Forget()
        {
            lock (_gate)
            {
                StopTimer();
                try { File.Delete(SettingsPath); } catch { }
                _lastSavedUrl = null;
                LastStatus = "Not connected to Zonix.";
            }
        }

        // ---------------------------------------------------------------- public API

        /// <summary>
        /// Saves the key (when given), makes sure a tunnel runs, and saves this
        /// session as the user's Revit connection. Returns a message for the user.
        /// Throws with a readable message on failure.
        /// </summary>
        public string Connect(string apiKey, int httpPort, string pluginToken)
        {
            lock (_gate)
            {
                string key = (apiKey ?? "").Trim();
                if (key.Length == 0) key = LoadKey();
                if (string.IsNullOrEmpty(key) || !key.StartsWith("zk_", StringComparison.Ordinal))
                    throw new InvalidOperationException("Paste your Zonix API key (it starts with zk_).");

                string apiBase = ApiBase;
                string url = EnsureTunnel(httpPort);
                SaveConnection(apiBase, key, url, pluginToken);
                SaveKey(key, apiBase);
                _lastSavedUrl = url;
                StartTimer(httpPort, pluginToken);
                LastStatus = $"Connected to Zonix as \"{ConnectionName}\" through {url}";
                return LastStatus;
            }
        }

        /// <summary>At Revit start: reconnect quietly when a key was saved before.</summary>
        public void ResumeInBackground(int httpPort, Func<string> pluginToken)
        {
            if (!HasKey) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Connect(null, httpPort, pluginToken()); }
                catch (Exception ex) { LastStatus = "Zonix: " + ex.Message; }
            });
        }

        public void Shutdown()
        {
            lock (_gate)
            {
                StopTimer();
                try
                {
                    if (_tunnel != null && !_tunnel.HasExited) _tunnel.Kill();
                }
                catch { }
                _tunnel = null;
            }
        }

        // ---------------------------------------------------------------- refresh

        private void StartTimer(int httpPort, string pluginToken)
        {
            StopTimer();
            _timer = new Timer(_ => Refresh(httpPort, pluginToken), null, RefreshEvery, RefreshEvery);
        }

        private void StopTimer()
        {
            _timer?.Dispose();
            _timer = null;
        }

        private void Refresh(int httpPort, string pluginToken)
        {
            if (!Monitor.TryEnter(_gate)) return;
            try
            {
                string key = LoadKey();
                if (string.IsNullOrEmpty(key)) return;
                string url = EnsureTunnel(httpPort);
                if (url == _lastSavedUrl) return;
                SaveConnection(ApiBase, key, url, pluginToken);
                _lastSavedUrl = url;
                LastStatus = $"Connected to Zonix as \"{ConnectionName}\" through {url}";
            }
            catch (Exception ex)
            {
                LastStatus = "Zonix: " + ex.Message;
            }
            finally
            {
                Monitor.Exit(_gate);
            }
        }

        // ---------------------------------------------------------------- tunnel

        /// <summary>
        /// The public https URL of a running Cloudflare quick tunnel; starts one
        /// (cloudflared tunnel --url http://127.0.0.1:port) when none answers.
        /// </summary>
        private string EnsureTunnel(int httpPort)
        {
            string url = FindTunnelUrl();
            if (url != null) return url;

            string exe = FindCloudflared();
            if (exe == null)
                throw new InvalidOperationException(
                    "Cloudflare Tunnel (cloudflared) is not installed. Install it, then click Connect to Zonix again.");

            try
            {
                if (_tunnel != null && !_tunnel.HasExited) _tunnel.Kill();
            }
            catch { }
            _tunnel = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"tunnel --url http://127.0.0.1:{httpPort} --metrics 127.0.0.1:{OwnMetricsPort} --no-autoupdate",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });

            var until = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < until)
            {
                Thread.Sleep(1000);
                url = HostnameAt(OwnMetricsPort);
                if (url != null) return url;
                if (_tunnel.HasExited) break;
            }
            throw new InvalidOperationException("Cloudflare Tunnel did not start. Check the internet connection and try again.");
        }

        private static string FindTunnelUrl()
        {
            foreach (int port in MetricsPorts)
            {
                string url = HostnameAt(port);
                if (url != null) return url;
            }
            return null;
        }

        /// <summary>cloudflared answers its quick tunnel hostname on /quicktunnel of its metrics port.</summary>
        private static string HostnameAt(int port)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create($"http://127.0.0.1:{port}/quicktunnel");
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                req.Proxy = null;
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var reader = new StreamReader(res.GetResponseStream()))
                {
                    string host = JObject.Parse(reader.ReadToEnd())["hostname"]?.ToString();
                    if (string.IsNullOrWhiteSpace(host)) return null;
                    return "https://" + host.Trim().TrimEnd('/') + "/";
                }
            }
            catch { return null; }
        }

        private static string FindCloudflared()
        {
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var candidates = new[]
            {
                Path.Combine(pf86, "cloudflared", "cloudflared.exe"),
                Path.Combine(pf, "cloudflared", "cloudflared.exe"),
                Path.Combine(local, "Microsoft", "WinGet", "Links", "cloudflared.exe"),
            }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(';')
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => Path.Combine(d.Trim(), "cloudflared.exe")));
            foreach (var path in candidates)
            {
                try { if (File.Exists(path)) return path; } catch { }
            }
            return null;
        }

        // ---------------------------------------------------------------- Zonix API

        /// <summary>Creates or updates the credential named <see cref="ConnectionName"/>.</summary>
        private void SaveConnection(string apiBase, string key, string url, string pluginToken)
        {
            if (string.IsNullOrEmpty(pluginToken))
                throw new InvalidOperationException("The plugin has no token yet. Start the MCP server in Revit first.");

            var list = Call(apiBase, key, "GET", "/api/v1/credentials", null);
            var existing = (list["data"] as JArray)?
                .OfType<JObject>()
                .FirstOrDefault(c => (string)c["type"] == CredentialType
                    && string.Equals((string)c["name"], ConnectionName, StringComparison.OrdinalIgnoreCase));
            var data = new JObject { ["baseUrl"] = url, ["token"] = pluginToken };
            if (existing != null)
                Call(apiBase, key, "PUT", "/api/v1/credentials/" + (string)existing["id"], new JObject { ["data"] = data });
            else
                Call(apiBase, key, "POST", "/api/v1/credentials",
                    new JObject { ["name"] = ConnectionName, ["type"] = CredentialType, ["data"] = data });
        }

        private static JObject Call(string apiBase, string key, string method, string path, JObject body)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(apiBase.TrimEnd('/') + path);
            req.Method = method;
            req.Timeout = 20000;
            req.Headers["Authorization"] = "Bearer " + key;
            req.Accept = "application/json";
            if (body != null)
            {
                var bytes = Encoding.UTF8.GetBytes(body.ToString(Formatting.None));
                req.ContentType = "application/json";
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            }
            try
            {
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var reader = new StreamReader(res.GetResponseStream()))
                    return JObject.Parse(reader.ReadToEnd());
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse res)
            {
                string message = null;
                try
                {
                    using (var reader = new StreamReader(res.GetResponseStream()))
                        message = (string)JObject.Parse(reader.ReadToEnd())["message"];
                }
                catch { }
                if (res.StatusCode == HttpStatusCode.Unauthorized)
                    throw new InvalidOperationException("Zonix did not accept the API key. Create a new key in Zonix and paste it again.");
                throw new InvalidOperationException("Zonix answered " + (int)res.StatusCode
                    + (string.IsNullOrEmpty(message) ? "" : ": " + message));
            }
            catch (WebException ex)
            {
                throw new InvalidOperationException("Could not reach Zonix: " + ex.Message);
            }
        }
    }

    /// <summary>Windows DPAPI (current user), without a package on any target framework.</summary>
    internal static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Blob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy,
            IntPtr reserved, IntPtr prompt, int flags, ref Blob output);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
            IntPtr reserved, IntPtr prompt, int flags, ref Blob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private const int UiForbidden = 0x1;

        public static byte[] Protect(byte[] data) => Run(data, true);

        public static byte[] Unprotect(byte[] data) => Run(data, false);

        private static byte[] Run(byte[] data, bool protect)
        {
            var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
            var output = new Blob();
            try
            {
                Marshal.Copy(data, 0, input.Data, data.Length);
                bool ok = protect
                    ? CryptProtectData(ref input, "DeepBim Zonix key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output);
                if (!ok) throw new InvalidOperationException("Windows could not protect the Zonix key.");
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
    }
}
