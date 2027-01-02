using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("Codex Quota Widget")]
[assembly: AssemblyProduct("Codex Quota Widget")]
[assembly: AssemblyVersion("1.3.1.0")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("WidgetIntegrationTests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BillingPageTests")]

namespace CodexQuotaWidget
{
    public sealed class WidgetSettings
    {
        private const string StartupName = "CodexQuotaWidget";
        private static readonly string SettingsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaWidget");
        public double Left = Double.NaN;
        public double Top = Double.NaN;
        public bool Topmost = true;
        public string CodexPath = "";
        public bool RadarEnabled = true;
        public bool ShowForecast = true;
        public bool FollowChatGpt = true;
        public bool QuotaAlertsEnabled = true;
        public bool CardExpiryAlertsEnabled = true;
        public int[] QuotaAlertThresholds = CodexQuotaWidget.QuotaAlertThresholds.Default();

        public static WidgetSettings Load() { return LoadFrom(SettingsDirectory); }

        internal static WidgetSettings LoadFrom(string directory)
        {
            var settings = new WidgetSettings();
            try
            {
                string path = Path.Combine(directory, "settings.json");
                if (!File.Exists(path) || new FileInfo(path).Length > 65536) return settings;
                var values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                if (values == null) return settings;
                object value;
                if (values.TryGetValue("left", out value)) settings.Left = Position(value);
                if (values.TryGetValue("top", out value)) settings.Top = Position(value);
                if (values.TryGetValue("topmost", out value) && value is bool) settings.Topmost = (bool)value;
                if (values.TryGetValue("codexPath", out value) && value is string) settings.CodexPath = (string)value;
                if (values.TryGetValue("radarEnabled", out value) && value is bool) settings.RadarEnabled = (bool)value;
                if (values.TryGetValue("showForecast", out value) && value is bool) settings.ShowForecast = (bool)value;
                if (values.TryGetValue("followChatGpt", out value) && value is bool) settings.FollowChatGpt = (bool)value;
                if (values.TryGetValue("quotaAlertsEnabled", out value) && value is bool) settings.QuotaAlertsEnabled = (bool)value;
                if (values.TryGetValue("cardExpiryAlertsEnabled", out value) && value is bool) settings.CardExpiryAlertsEnabled = (bool)value;
                if (values.TryGetValue("quotaAlertThresholds", out value)) settings.QuotaAlertThresholds = CodexQuotaWidget.QuotaAlertThresholds.FromStored(value);
            }
            catch (Exception) { /* A damaged preferences file must not prevent startup. */ }
            return settings;
        }

        private static double Position(object value)
        {
            if (!(value is int || value is long || value is decimal || value is double)) return Double.NaN;
            double coordinate = Convert.ToDouble(value);
            return Double.IsInfinity(coordinate) ? Double.NaN : coordinate;
        }

        public void Save() { SaveTo(SettingsDirectory); }

        internal void SaveTo(string directory)
        {
            Directory.CreateDirectory(directory);
            string destination = Path.Combine(directory, "settings.json");
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var values = new Dictionary<string, object>();
                values["left"] = Double.IsNaN(Left) || Double.IsInfinity(Left) ? null : (object)Left;
                values["top"] = Double.IsNaN(Top) || Double.IsInfinity(Top) ? null : (object)Top;
                values["topmost"] = Topmost;
                values["codexPath"] = CodexPath ?? "";
                values["radarEnabled"] = RadarEnabled;
                values["showForecast"] = ShowForecast;
                values["followChatGpt"] = FollowChatGpt;
                values["quotaAlertsEnabled"] = QuotaAlertsEnabled;
                values["cardExpiryAlertsEnabled"] = CardExpiryAlertsEnabled;
                values["quotaAlertThresholds"] = CodexQuotaWidget.QuotaAlertThresholds.FromStored(QuotaAlertThresholds);
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(values), new UTF8Encoding(false));
                if (File.Exists(destination)) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public void SetFollowChatGpt(bool enabled)
        {
            bool previous = FollowChatGpt;
            FollowChatGpt = enabled;
            try
            {
                Save();
                ApplyFollowStartup();
                if (enabled) StartChatGptWatcher();
                else ChatGptSupervisor.RequestStop();
            }
            catch
            {
                FollowChatGpt = previous;
                Save();
                ApplyFollowStartup();
                throw;
            }
        }

        public void ApplyFollowStartup()
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                if (FollowChatGpt) key.SetValue(StartupName, "\"" + Assembly.GetExecutingAssembly().Location + "\" --watch-chatgpt", RegistryValueKind.String);
                else key.DeleteValue(StartupName, false);
            }
        }

        public static void StartChatGptWatcher()
        {
            using (Process watcher = Process.Start(new ProcessStartInfo
            {
                FileName = Assembly.GetExecutingAssembly().Location,
                Arguments = "--watch-chatgpt",
                UseShellExecute = false,
                CreateNoWindow = true
            })) { }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // Keep WPF out of the background watcher's JIT and assembly load path.
            if (args.Length == 1 && args[0] == "--watch-chatgpt")
            {
                try { return WidgetSettings.Load().FollowChatGpt ? ChatGptSupervisor.Run() : 0; }
                catch (Exception) { return 1; }
            }
            return RunApplication(args);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int RunApplication(string[] args)
        {
            try
            {
                if (args.Length == 2 && args[0] == "--diagnose")
                {
                    QuotaSnapshot snapshot;
                    using (var client = new QuotaClient())
                        snapshot = client.ReadAsync(WidgetSettings.Load().CodexPath).GetAwaiter().GetResult();
                    File.WriteAllText(Path.GetFullPath(args[1]), snapshot.ToDiagnosticJson(), new UTF8Encoding(false));
                    return 0;
                }
                // A small, mostly static window does not need a dedicated GPU context.
                RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                if (args.Length == 2 && args[0] == "--capture") return Capture(Path.GetFullPath(args[1]));
                if (args.Length == 1 && args[0] == "--enable-chatgpt-follow")
                {
                    WidgetSettings.Load().SetFollowChatGpt(true);
                    return 0;
                }

                var settings = WidgetSettings.Load();
                bool followedLaunch = args.Length == 1 && args[0] == "--follow-chatgpt";
                if (followedLaunch && !settings.FollowChatGpt) return 0;
                if (!followedLaunch && settings.FollowChatGpt)
                {
                    settings.ApplyFollowStartup();
                    WidgetSettings.StartChatGptWatcher();
                }
                if (settings.FollowChatGpt && !(followedLaunch && ChatGptSupervisor.IsWatching())
                    && ChatGptHost.IsRunning() == false) return 0;

                bool created;
                using (var mutex = new Mutex(true, @"Local\CodexQuotaWidget.Instance.v1", out created))
                using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexQuotaWidget.Show.v1"))
                using (var stopSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexQuotaWidget.Stop.v1"))
                {
                    if (!created) { if (!followedLaunch) showSignal.Set(); return 0; }
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var window = new WidgetWindow(settings);
                    app.MainWindow = window;
                    RegisteredWaitHandle waiter = ThreadPool.RegisterWaitForSingleObject(showSignal, delegate
                    {
                        app.Dispatcher.BeginInvoke(new Action(delegate
                        {
                            window.Show();
                            window.WindowState = WindowState.Normal;
                            window.Activate();
                        }));
                    }, null, Timeout.Infinite, false);
                    RegisteredWaitHandle stopper = ThreadPool.RegisterWaitForSingleObject(stopSignal, delegate
                    {
                        app.Dispatcher.BeginInvoke(new Action(delegate { if (settings.FollowChatGpt) window.Exit(); }));
                    }, null, Timeout.Infinite, false);
                    var hostTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    bool hostCheckRunning = false;
                    DateTimeOffset? missingSince = null;
                    hostTimer.Tick += async delegate
                    {
                        // The watcher signals host exit. Only take over if it goes away.
                        if (!settings.FollowChatGpt || ChatGptSupervisor.IsWatching()) { missingSince = null; return; }
                        if (hostCheckRunning) return;
                        hostCheckRunning = true;
                        try
                        {
                            bool? running = await Task.Run(new Func<bool?>(ChatGptHost.IsRunning));
                            if (running == false)
                            {
                                if (!missingSince.HasValue) missingSince = DateTimeOffset.UtcNow;
                                else if ((DateTimeOffset.UtcNow - missingSince.Value).TotalSeconds >= 4) window.Exit();
                            }
                            else missingSince = null;
                        }
                        finally { hostCheckRunning = false; }
                    };
                    hostTimer.Start();
                    window.Show();
                    app.Run();
                    hostTimer.Stop();
                    waiter.Unregister(null);
                    stopper.Unregister(null);
                }
                return 0;
            }
            catch (Exception ex)
            {
                if (args.Length == 1 && args[0] == "--follow-chatgpt") return 1;
                if (args.Length == 2)
                    File.WriteAllText(Path.GetFullPath(args[1]) + ".error.txt", ex.Message, Encoding.UTF8);
                else
                    MessageBox.Show("小组件暂时无法启动。\n" + ex.Message, "Codex 额度", MessageBoxButton.OK, MessageBoxImage.Information);
                return 1;
            }
        }

        private static int Capture(string destination)
        {
            var settings = WidgetSettings.Load();
            QuotaSnapshot snapshot;
            using (var client = new QuotaClient())
                snapshot = client.ReadAsync(settings.CodexPath).GetAwaiter().GetResult();
            ResetRadarSnapshot radar = null;
            if (settings.RadarEnabled)
            {
                try { radar = new ResetRadarClient().ReadAsync().GetAwaiter().GetResult(); }
                catch (Exception) { /* Quota rendering remains available if the public feed is down. */ }
            }
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new WidgetWindow(settings, true);
            window.ApplySnapshot(snapshot);
            window.RefreshMembership();
            window.ApplyRadarSnapshot(radar);
            window.Show();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += delegate
            {
                timer.Stop();
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * 1.5), (int)Math.Ceiling(window.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(destination)) encoder.Save(stream);
                app.Shutdown();
            };
            timer.Start();
            app.Run();
            return 0;
        }
    }
}
