using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;

namespace CodexQuotaWidget
{
    public static class ChatGptHost
    {
        private sealed class Classification
        {
            public long StartTicks;
            public bool IsMain;
        }
        private static readonly object Gate = new object();
        private static readonly Dictionary<int, Classification> Cache = new Dictionary<int, Classification>();
        private static readonly int SessionId = Process.GetCurrentProcess().SessionId;
        private static Process verifiedHost;

        // Null means the process inventory could not be read. It must never count as an exit.
        public static bool? IsRunning()
        {
            lock (Gate)
            {
                // Check a verified desktop process without enumerating all system processes.
                if (verifiedHost != null)
                {
                    try { if (!verifiedHost.HasExited) return true; }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                    verifiedHost.Dispose();
                    verifiedHost = null;
                }
                var candidates = new Dictionary<int, long>();
                bool uncertain = false;
                foreach (string name in new[] { "ChatGPT", "Codex" })
                {
                    Process[] processes;
                    try { processes = Process.GetProcessesByName(name); }
                    catch (Win32Exception) { uncertain = true; continue; }
                    foreach (Process process in processes)
                    {
                        using (process)
                        {
                            try
                            {
                                if (process.SessionId == SessionId && !process.HasExited)
                                    candidates[process.Id] = process.StartTime.ToUniversalTime().Ticks;
                            }
                            catch (InvalidOperationException) { }
                            catch (Win32Exception) { uncertain = true; }
                        }
                    }
                }
                foreach (int id in Cache.Keys.Where(x => !candidates.ContainsKey(x)).ToArray()) Cache.Remove(id);
                bool needsQuery = candidates.Any(x => !Cache.ContainsKey(x.Key) || Cache[x.Key].StartTicks != x.Value);
                if (needsQuery)
                {
                    try
                    {
                        var options = new EnumerationOptions { Timeout = TimeSpan.FromSeconds(2), ReturnImmediately = true };
                        using (var searcher = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\cimv2"),
                            new ObjectQuery("SELECT ProcessId, ExecutablePath, CommandLine FROM Win32_Process WHERE SessionId = "
                                + SessionId.ToString(CultureInfo.InvariantCulture) + " AND (Name = 'ChatGPT.exe' OR Name = 'Codex.exe')"), options))
                        using (var results = searcher.Get())
                        {
                            foreach (ManagementObject process in results)
                            {
                                using (process)
                                {
                                    int id = Convert.ToInt32(process["ProcessId"], CultureInfo.InvariantCulture);
                                    long start;
                                    if (!candidates.TryGetValue(id, out start)) continue;
                                    string path = process["ExecutablePath"] as string;
                                    string command = process["CommandLine"] as string;
                                    if (String.IsNullOrWhiteSpace(path) || command == null) continue;
                                    Cache[id] = new Classification { StartTicks = start, IsMain = IsMainProcess(path, command) };
                                }
                            }
                        }
                    }
                    catch (ManagementException) { uncertain = true; }
                    catch (UnauthorizedAccessException) { uncertain = true; }
                    catch (System.Runtime.InteropServices.COMException) { uncertain = true; }
                }
                foreach (var candidate in candidates)
                {
                    Classification known;
                    if (!Cache.TryGetValue(candidate.Key, out known) || known.StartTicks != candidate.Value) uncertain = true;
                    else if (known.IsMain)
                    {
                        TryRememberHost(candidate.Key, candidate.Value);
                        return true;
                    }
                }
                return uncertain ? (bool?)null : false;
            }
        }

        private static void TryRememberHost(int id, long startTicks)
        {
            Process host = null;
            try
            {
                host = Process.GetProcessById(id);
                // Pin the handle before rechecking creation time to guard against PID reuse.
                if (host.Handle == IntPtr.Zero || host.StartTime.ToUniversalTime().Ticks != startTicks) return;
                verifiedHost = host;
                host = null;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally { if (host != null) host.Dispose(); }
        }

        public static bool IsMainProcess(string executablePath, string commandLine)
        {
            if (String.IsNullOrWhiteSpace(executablePath) || commandLine == null) return false;
            string path = executablePath.Replace('/', '\\');
            string file = Path.GetFileName(path);
            if (!String.Equals(file, "ChatGPT.exe", StringComparison.OrdinalIgnoreCase)
                && !String.Equals(file, "Codex.exe", StringComparison.OrdinalIgnoreCase)) return false;
            // App updates change versioned directories; match the publisher/package, not a version.
            bool trustedPackage = Regex.IsMatch(path, @"\\WindowsApps\\OpenAI\.(?:Codex|ChatGPT)_[^\\]+\\app\\(?:ChatGPT|Codex)\.exe$", RegexOptions.IgnoreCase);
            bool trustedLocal = Regex.IsMatch(path, @"\\OpenAI\\(?:Codex|ChatGPT)\\", RegexOptions.IgnoreCase)
                && !Regex.IsMatch(path, @"\\(?:bin|vendor|node_modules)\\", RegexOptions.IgnoreCase);
            if (!trustedPackage && !trustedLocal) return false;
            // Electron helper processes can outlive their browser parent. Never treat them as the app.
            return !Regex.IsMatch(commandLine, @"(?:^|\s)[""']?--type(?:\s|=|[""']|$)", RegexOptions.IgnoreCase);
        }
    }

    public enum ChatGptLifecycleAction { None, StartWidget, StopWidget }

    public sealed class ChatGptLifecycleState
    {
        private bool active;
        private DateTimeOffset? absentSince;

        public ChatGptLifecycleAction Observe(bool? hostRunning, DateTimeOffset now)
        {
            if (!hostRunning.HasValue) { absentSince = null; return ChatGptLifecycleAction.None; }
            if (hostRunning.Value)
            {
                absentSince = null;
                if (active) return ChatGptLifecycleAction.None;
                active = true;
                return ChatGptLifecycleAction.StartWidget;
            }
            if (!active) return ChatGptLifecycleAction.None;
            if (!absentSince.HasValue || now < absentSince.Value) absentSince = now;
            if ((now - absentSince.Value).TotalSeconds < 4) return ChatGptLifecycleAction.None;
            active = false; absentSince = null;
            return ChatGptLifecycleAction.StopWidget;
        }
    }

    public static class ChatGptSupervisor
    {
        public const string StopWidgetEvent = @"Local\CodexQuotaWidget.Stop.v1";
        private const string WatcherMutex = @"Local\CodexQuotaWidget.ChatGptWatcher.v1";
        private const string StopWatcherEvent = @"Local\CodexQuotaWidget.StopChatGptWatcher.v1";

        public static int Run()
        {
            bool created;
            using (var mutex = new Mutex(true, WatcherMutex, out created))
            {
                if (!created) return 0;
                using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, StopWatcherEvent))
                {
                    var state = new ChatGptLifecycleState();
                    bool pendingStart = false;
                    DateTimeOffset retryAt = DateTimeOffset.MinValue;
                    while (!stop.WaitOne(0))
                    {
                        bool? running = ChatGptHost.IsRunning();
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        ChatGptLifecycleAction action = state.Observe(running, now);
                        if (action == ChatGptLifecycleAction.StartWidget) pendingStart = true;
                        if (action == ChatGptLifecycleAction.StopWidget)
                        {
                            pendingStart = false;
                            SignalWidgetStop();
                        }
                        if (pendingStart && running == true && now >= retryAt)
                        {
                            try
                            {
                                using (Process child = Process.Start(new ProcessStartInfo
                                {
                                    FileName = Assembly.GetExecutingAssembly().Location,
                                    Arguments = "--follow-chatgpt",
                                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                                    UseShellExecute = false,
                                    CreateNoWindow = true
                                })) { }
                                // One launch per host session: a user can still hide or exit the widget.
                                pendingStart = false;
                            }
                            catch (Win32Exception) { retryAt = now.AddSeconds(10); }
                            catch (InvalidOperationException) { retryAt = now.AddSeconds(10); }
                        }
                        if (stop.WaitOne(2000)) break;
                    }
                }
            }
            return 0;
        }

        internal static bool IsWatching()
        {
            try
            {
                EventWaitHandle signal;
                if (!EventWaitHandle.TryOpenExisting(StopWatcherEvent, out signal)) return false;
                signal.Dispose();
                return true;
            }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static void RequestStop()
        {
            Signal(StopWatcherEvent);
            // Wait for the old watcher to acknowledge shutdown before a quick re-enable
            // starts its replacement. Otherwise the replacement could lose the mutex race.
            try
            {
                using (var mutex = Mutex.OpenExisting(WatcherMutex))
                {
                    bool acquired = false;
                    try { acquired = mutex.WaitOne(3000); }
                    catch (AbandonedMutexException) { acquired = true; }
                    finally { if (acquired) mutex.ReleaseMutex(); }
                }
            }
            catch (WaitHandleCannotBeOpenedException) { }
            catch (UnauthorizedAccessException) { }
        }
        public static void SignalWidgetStop() { Signal(StopWidgetEvent); }
        private static void Signal(string eventName)
        {
            try { using (var signal = EventWaitHandle.OpenExisting(eventName)) signal.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
