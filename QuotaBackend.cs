using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexQuotaWidget
{
    public sealed class QuotaWindow
    {
        public double? UsedPercent;
        public int? WindowDurationMins;
        public long? ResetsAt;

        public double? RemainingPercent
        {
            get { return UsedPercent.HasValue ? (double?)Math.Max(0, Math.Min(100, 100 - UsedPercent.Value)) : null; }
        }
    }

    public sealed class QuotaBucket
    {
        public string LimitId, LimitName, PlanType;
        public QuotaWindow Primary, Secondary;
        public string CreditsBalance;
        public bool? CreditsUnlimited;
        public bool? SpendControlReached;
        public string RateLimitReachedType;
    }

    public sealed class ResetCard
    {
        public string Id, Title, Description, Status, ResetType;
        public long? GrantedAt, ExpiresAt;
        public bool DoesNotExpire;
    }

    public sealed class QuotaSnapshot
    {
        public DateTimeOffset FetchedAt;
        public List<QuotaBucket> Buckets = new List<QuotaBucket>();
        public string Source;
        public bool? OrdinaryUsageAllowed;
        public int? AvailableResetCards;
        public List<ResetCard> ResetCards = new List<ResetCard>();
        public bool ResetCardDetailsAvailable;

        // Keep diagnostics on an allowlist. Never export card IDs, descriptions, plan or credit balances.
        public string ToDiagnosticJson()
        {
            var windows = new List<object>();
            foreach (QuotaBucket bucket in Buckets)
                windows.Add(new { bucket.Primary, bucket.Secondary, bucket.SpendControlReached });
            return new JavaScriptSerializer().Serialize(new {
                FetchedAt, Buckets = windows, OrdinaryUsageAllowed, AvailableResetCards, ResetCardDetailsAvailable
            });
        }
    }

    // Uses the official account RPCs. No inference, login changes, or direct credential access.
    public sealed class QuotaClient : IDisposable
    {
        private const int TimeoutMilliseconds = 25000;
        private const int IdleMilliseconds = 5000;
        private System.Threading.Timer idleTimer;
        private readonly object processLock = new object();
        private readonly Dictionary<string, string> unconfirmedResetKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        private Process activeProcess;
        private bool busy;
        private int requestId;
        private Responses responses;
        private bool disposed;

        public async Task<QuotaSnapshot> ReadAsync(string codexPath)
        {
            var response = await CallAsync(codexPath, "account/rateLimits/read", null).ConfigureAwait(false);
            return ParseResponse(response);
        }

        public async Task<string> ConsumeResetCardAsync(string codexPath, string creditId)
        {
            if (String.IsNullOrWhiteSpace(creditId))
                throw new ArgumentException("请选择要使用的重置卡。", "creditId");
            var response = await CallAsync(codexPath, "account/rateLimitResetCredit/consume", creditId).ConfigureAwait(false);
            return AsString(AsObject(response, "result"), "outcome");
        }

        private async Task<Dictionary<string, object>> CallAsync(string codexPath, string method, string creditId)
        {
            bool consumesCard = creditId != null;
            lock (processLock)
            {
                if (disposed) throw new ObjectDisposedException("QuotaClient");
            }
            string executable = String.IsNullOrWhiteSpace(codexPath) ? DiscoverCodex() : codexPath;
            if (String.IsNullOrWhiteSpace(executable) || !File.Exists(executable) || !IsAbsolutePath(executable))
                throw new InvalidOperationException("未找到 Codex。请安装 Codex 桌面版或 CLI，并在菜单中选择 codex.exe。");
            if (!String.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择 Codex 的原生 codex.exe 文件。");

            Process process;
            bool initialize;
            lock (processLock)
            {
                if (disposed) throw new ObjectDisposedException("QuotaClient");
                if (busy) throw new InvalidOperationException("Codex 操作正在进行，请稍候。");
                CancelIdleClose();
                // Keep explicit mutations isolated. Only quota reads share a connection.
                if (activeProcess != null && (consumesCard || activeProcess.HasExited || responses.Closed ||
                    !String.Equals(activeProcess.StartInfo.FileName, executable, StringComparison.OrdinalIgnoreCase)))
                    CloseSession();
                initialize = activeProcess == null;
                if (initialize) StartSession(executable);
                process = activeProcess;
                busy = true;
            }
            bool requestMayHaveBeenSent = false;
            bool keepSession = false;
            var clock = Stopwatch.StartNew();
            try
            {
                var serializer = CreateSerializer();
                if (initialize)
                {
                    var hello = responses.Expect(1);
                    Write(process, serializer, new
                    {
                        id = 1,
                        method = "initialize",
                        @params = new { clientInfo = new { name = "codex_quota_widget", title = "Codex Quota Widget", version = typeof(QuotaClient).Assembly.GetName().Version.ToString(3) } }
                    });
                    await ReadResponseAsync(hello, clock).ConfigureAwait(false);
                    Write(process, serializer, new { method = "initialized" });
                }
                object requestParams = null;
                if (consumesCard)
                {
                    string attemptKey;
                    lock (processLock)
                    {
                        if (!unconfirmedResetKeys.TryGetValue(creditId, out attemptKey)) attemptKey = Guid.NewGuid().ToString("D");
                        unconfirmedResetKeys[creditId] = attemptKey;
                    }
                    requestParams = new { idempotencyKey = attemptKey, creditId = creditId };
                }
                // Set this before writing: a broken pipe may occur after partial delivery.
                // Send once. A later user-confirmed retry reuses the key if the result was uncertain.
                int id = ++requestId;
                var pending = responses.Expect(id);
                requestMayHaveBeenSent = consumesCard;
                if (requestParams == null) Write(process, serializer, new { id, method });
                else Write(process, serializer, new { id, method, @params = requestParams });
                var response = await ReadResponseAsync(pending, clock).ConfigureAwait(false);
                if (consumesCard)
                {
                    string outcome = AsString(AsObject(response, "result"), "outcome");
                    if (outcome != "reset" && outcome != "nothingToReset" && outcome != "noCredit" && outcome != "alreadyRedeemed")
                        throw UnconfirmedResetError();
                    lock (processLock) { unconfirmedResetKeys.Remove(creditId); }
                }
                keepSession = !consumesCard;
                return response;
            }
            catch (Exception ex)
            {
                if (requestMayHaveBeenSent && (ex is IOException || ex is TimeoutException || ex is InvalidOperationException || ex is ArgumentException))
                    throw UnconfirmedResetError();
                if (ex is IOException)
                    throw new InvalidOperationException("Codex 通信中断，请确认已登录并更新 Codex，然后刷新。");
                throw;
            }
            finally
            {
                lock (processLock)
                {
                    busy = false;
                    if (disposed || !keepSession) CloseSession();
                    else ScheduleIdleClose();
                }
            }
        }

        private void StartSession(string executable)
        {
            var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                // Quota RPCs need no plugin marketplace sync. Scope overrides to this child.
                Arguments = "app-server --listen stdio:// -c features.plugins=false -c features.apps=false",
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // Drain diagnostic output to prevent pipe deadlocks; it may contain private metadata.
            process.ErrorDataReceived += delegate { };
            var inbox = new Responses();
            process.OutputDataReceived += inbox.Receive;
            bool started = false;
            try
            {
                started = process.Start();
                if (!started) throw new InvalidOperationException();
                process.BeginErrorReadLine();
                process.BeginOutputReadLine();
                responses = inbox;
                requestId = 1;
                activeProcess = process;
            }
            catch (Exception ex)
            {
                if (started) StopOwnedProcess(process);
                process.Dispose();
                if (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
                    throw new InvalidOperationException("无法启动 Codex。请在菜单中重新选择 codex.exe。");
                throw;
            }
        }

        // Called under processLock. Keep bursts of refreshes cheap, but release the
        // server between polls. A cancelled timer may already be queued on another thread.
        private void ScheduleIdleClose()
        {
            System.Threading.Timer timer = null;
            timer = new System.Threading.Timer(delegate
            {
                lock (processLock)
                {
                    if (!busy && Object.ReferenceEquals(idleTimer, timer)) CloseSession();
                }
            }, null, IdleMilliseconds, System.Threading.Timeout.Infinite);
            idleTimer = timer;
        }

        private void CancelIdleClose()
        {
            if (idleTimer == null) return;
            idleTimer.Dispose();
            idleTimer = null;
        }

        private void CloseSession()
        {
            CancelIdleClose();
            if (activeProcess == null) return;
            StopOwnedProcess(activeProcess);
            activeProcess.Dispose();
            activeProcess = null;
            responses = null;
        }

        private static InvalidOperationException UnconfirmedResetError()
        {
            return new InvalidOperationException("重置卡使用结果尚未确认，请刷新额度与卡片后核对，勿立即重复使用。");
        }

        public void Dispose()
        {
            lock (processLock)
            {
                if (disposed) return;
                disposed = true;
                // Keep the Process object alive until ReadAsync's finally disposes it.
                // This tracks only this client's child and never targets Codex by name.
                if (busy) StopOwnedProcess(activeProcess);
                else CloseSession();
            }
        }

        private static void StopOwnedProcess(Process process)
        {
            try { process.StandardInput.Close(); } catch (IOException) { } catch (InvalidOperationException) { }
            try
            {
                if (!process.WaitForExit(500))
                {
                    process.Kill();
                    process.WaitForExit(1000);
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static void Write(Process process, JavaScriptSerializer serializer, object message)
        {
            process.StandardInput.WriteLine(serializer.Serialize(message));
            process.StandardInput.Flush();
        }

        // Drain notifications even between polls. Each process gets its own inbox so
        // delayed EOF or replies from an old server cannot affect its replacement.
        private sealed class Responses
        {
            private readonly object gate = new object();
            private int expectedId;
            private TaskCompletionSource<Dictionary<string, object>> pending;
            public volatile bool Closed;

            public Task<Dictionary<string, object>> Expect(int id)
            {
                lock (gate)
                {
                    if (Closed) throw new IOException();
                    expectedId = id;
                    pending = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return pending.Task;
                }
            }

            public void Receive(object sender, DataReceivedEventArgs e)
            {
                lock (gate)
                {
                    if (e.Data == null) Closed = true;
                    if (pending == null) return;
                    Dictionary<string, object> message = null;
                    if (!Closed)
                    {
                        try { message = CreateSerializer().DeserializeObject(e.Data) as Dictionary<string, object>; }
                        catch (ArgumentException) { return; }
                        catch (InvalidOperationException) { return; }
                        object id;
                        if (message == null || message.ContainsKey("method") ||
                            !message.TryGetValue("id", out id) || ToNumber(id) != expectedId) return;
                    }
                    pending.TrySetResult(message);
                    pending = null;
                }
            }
        }

        private static async Task<Dictionary<string, object>> ReadResponseAsync(
            Task<Dictionary<string, object>> response, Stopwatch clock)
        {
            int remaining = TimeoutMilliseconds - (int)clock.ElapsedMilliseconds;
            if (remaining <= 0 || await Task.WhenAny(response, Task.Delay(remaining)).ConfigureAwait(false) != response)
                throw TimeoutError();
            var message = await response.ConfigureAwait(false);
            if (message == null) throw new InvalidOperationException("Codex 连接已关闭。请确认已登录并更新 Codex，然后重试。");
            if (message.ContainsKey("error")) throw RpcError(AsObject(message, "error"));
            if (!message.ContainsKey("result")) throw new InvalidOperationException("Codex 返回的额度数据不完整，请更新 Codex 后重试。");
            return message;
        }

        private static Exception TimeoutError()
        {
            return new TimeoutException("额度查询超时，请检查网络或代理后重试。");
        }

        private static Exception RpcError(Dictionary<string, object> error)
        {
            string message = AsString(error, "message") ?? "";
            string lower = message.ToLowerInvariant();
            if (lower.Contains("api key") || lower.Contains("api_key") || lower.Contains("apikey"))
                return new InvalidOperationException("API Key 登录无法查询 ChatGPT 套餐额度，请先在 Codex 中使用 ChatGPT 账号登录。");
            if (lower.Contains("auth") || lower.Contains("login") || lower.Contains("sign in") || lower.Contains("token") || lower.Contains("401"))
                return new InvalidOperationException("无法读取登录状态，请先在 Codex 中使用 ChatGPT 账号登录，然后刷新。");
            if (lower.Contains("method") || lower.Contains("experimental") || lower.Contains("not initialized"))
                return new InvalidOperationException("当前 Codex 不支持额度读取接口，请更新 Codex 后重试。");
            return new InvalidOperationException("Codex 暂时无法读取额度，请检查网络、登录状态后重试。");
        }

        internal static bool IsAbsolutePath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string root = Path.GetPathRoot(path);
            return root != null && root.Length >= 3 && Path.IsPathRooted(path);
        }

        public static string DiscoverCodex()
        {
            string configured = Environment.GetEnvironmentVariable("CODEX_QUOTA_CODEX_PATH");
            if (File.Exists(configured) && IsAbsolutePath(configured)) return Path.GetFullPath(configured);
            foreach (string path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    string folder = path.Trim().Trim('"');
                    // Empty and relative PATH entries would execute a binary from the current directory.
                    if (!IsAbsolutePath(folder)) continue;
                    string candidate = Path.Combine(folder, "codex.exe");
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string bin = Path.Combine(local, "OpenAI", "Codex", "bin");
            string app = FindNewestExecutable(bin, 2);
            if (app != null) return app;
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return FindNewestExecutable(Path.Combine(roaming, "npm", "node_modules", "@openai", "codex"), 8);
        }

        private static string FindNewestExecutable(string root, int depth)
        {
            var candidates = new List<string>();
            CollectExecutables(root, depth, candidates);
            return candidates.OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }

        private static void CollectExecutables(string root, int depth, List<string> found)
        {
            if (!Directory.Exists(root)) return;
            try
            {
                string candidate = Path.Combine(root, "codex.exe");
                if (File.Exists(candidate)) found.Add(candidate);
                if (depth > 0)
                    foreach (string child in Directory.GetDirectories(root)) CollectExecutables(child, depth - 1, found);
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        public static QuotaSnapshot Parse(string json)
        {
            return ParseResponse(CreateSerializer().DeserializeObject(json) as Dictionary<string, object>);
        }

        private static QuotaSnapshot ParseResponse(Dictionary<string, object> root)
        {
            if (root == null) throw new ArgumentException("额度响应必须是 JSON 对象。", "json");
            if (root.ContainsKey("error")) throw RpcError(AsObject(root, "error"));
            var envelope = AsObject(root, "result");
            if (envelope != null) root = envelope;
            var snapshot = new QuotaSnapshot
            {
                FetchedAt = DateTimeOffset.UtcNow,
                Source = "Codex app-server",
                OrdinaryUsageAllowed = AsBool(root, "ordinaryUsageAllowed")
            };
            var byId = AsObject(root, "rateLimitsByLimitId");
            if (byId != null && byId.Count > 0)
            {
                foreach (var item in byId)
                {
                    var data = item.Value as Dictionary<string, object>;
                    if (data != null) snapshot.Buckets.Add(ParseBucket(data, item.Key));
                }
            }
            if (snapshot.Buckets.Count == 0)
            {
                var legacy = AsObject(root, "rateLimits");
                if (legacy != null) snapshot.Buckets.Add(ParseBucket(legacy, "codex"));
            }
            ParseResetCards(AsObject(root, "rateLimitResetCredits"), snapshot);
            return snapshot;
        }

        private static void ParseResetCards(Dictionary<string, object> summary, QuotaSnapshot snapshot)
        {
            if (summary == null) return;
            double? count = AsNumber(summary, "availableCount");
            // The server may cap details; their length never determines the available count.
            snapshot.AvailableResetCards = count.HasValue && count >= 0 && count <= Int32.MaxValue && count == Math.Truncate(count.Value) ? (int?)count.Value : null;
            object value;
            object[] details = summary.TryGetValue("credits", out value) ? value as object[] : null;
            snapshot.ResetCardDetailsAvailable = details != null;
            if (details == null) return;
            foreach (object item in details)
            {
                var card = item as Dictionary<string, object>;
                if (card == null) continue;
                object expiresAt;
                snapshot.ResetCards.Add(new ResetCard
                {
                    Id = AsString(card, "id"),
                    Title = AsString(card, "title"),
                    Description = AsString(card, "description"),
                    Status = AsString(card, "status"),
                    ResetType = AsString(card, "resetType"),
                    GrantedAt = AsUnixSeconds(card, "grantedAt"),
                    ExpiresAt = AsUnixSeconds(card, "expiresAt"),
                    DoesNotExpire = card.TryGetValue("expiresAt", out expiresAt) && expiresAt == null
                });
            }
        }

        private static QuotaBucket ParseBucket(Dictionary<string, object> data, string fallbackId)
        {
            var credits = AsObject(data, "credits");
            return new QuotaBucket
            {
                LimitId = AsString(data, "limitId") ?? fallbackId,
                LimitName = AsString(data, "limitName"),
                PlanType = AsString(data, "planType"),
                Primary = ParseWindow(AsObject(data, "primary")),
                Secondary = ParseWindow(AsObject(data, "secondary")),
                CreditsBalance = AsString(credits, "balance"),
                CreditsUnlimited = AsBool(credits, "unlimited"),
                SpendControlReached = AsBool(data, "spendControlReached"),
                RateLimitReachedType = AsString(data, "rateLimitReachedType")
            };
        }

        private static QuotaWindow ParseWindow(Dictionary<string, object> data)
        {
            if (data == null) return null;
            double? duration = AsNumber(data, "windowDurationMins");
            return new QuotaWindow
            {
                UsedPercent = AsNumber(data, "usedPercent"),
                WindowDurationMins = duration.HasValue && duration > 0 && duration <= Int32.MaxValue && duration == Math.Truncate(duration.Value) ? (int?)duration.Value : null,
                ResetsAt = AsUnixSeconds(data, "resetsAt")
            };
        }

        private static long? AsUnixSeconds(Dictionary<string, object> data, string key)
        {
            double? value = AsNumber(data, key);
            return value.HasValue && value >= 0 && value <= 253402300799L && value == Math.Truncate(value.Value) ? (long?)value.Value : null;
        }

        private static JavaScriptSerializer CreateSerializer() { return new JavaScriptSerializer { MaxJsonLength = 2097152 }; }

        private static Dictionary<string, object> AsObject(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }

        private static string AsString(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value as string : null;
        }

        private static bool? AsBool(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) && value is bool ? (bool?)value : null;
        }

        private static double? AsNumber(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? ToNumber(value) : null;
        }

        private static double? ToNumber(object value)
        {
            if (value == null || value is bool || value is string) return null;
            try
            {
                double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return Double.IsNaN(number) || Double.IsInfinity(number) ? null : (double?)number;
            }
            catch (InvalidCastException) { return null; }
            catch (FormatException) { return null; }
            catch (OverflowException) { return null; }
        }
    }
}
