using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using CodexQuotaWidget;

internal static class BackendTests
{
    private static int passed;
    private const string SelectedCreditId = " selected-card/only ";

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Test(string name, Action test)
    {
        test();
        passed++;
        Console.WriteLine("PASS " + name);
    }

    private static void CheckUnconfirmed(Action operation)
    {
        bool unconfirmed = false;
        try { operation(); }
        catch (InvalidOperationException ex)
        {
            unconfirmed = ex.Message.Contains("尚未确认") && ex.Message.Contains("刷新") && ex.Message.Contains("勿立即重复使用") && !ex.Message.Contains("secret");
        }
        Check(unconfirmed, "A dispatched reset with no trustworthy outcome must report uncertainty and require refresh without leaking diagnostics");
    }

    private static QuotaBucket Bucket(QuotaSnapshot snapshot, string id)
    {
        return snapshot.Buckets.Single(x => x.LimitId == id);
    }

    private static string Method(string line)
    {
        var message = new JavaScriptSerializer().DeserializeObject(line) as Dictionary<string, object>;
        return message == null ? null : (string)message["method"];
    }

    // Run this test executable as a deterministic, credential-free fake Codex process.
    private static int FakeCodex(string mode)
    {
        File.WriteAllText(Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_PID"), Process.GetCurrentProcess().Id.ToString());
        if (mode == "timeout") Thread.Sleep(Timeout.Infinite);
        if (Method(Console.ReadLine()) != "initialize") return 10;
        Console.WriteLine("{\"id\":1,\"result\":{}}");
        if (Method(Console.ReadLine()) != "initialized") return 11;
        string operation = Console.ReadLine();
        if (mode.StartsWith("consume-", StringComparison.Ordinal)) return FakeConsume(mode, operation);
        if (Method(operation) != "account/rateLimits/read") return 12;
        if (mode == "reuse" || mode == "slow-next" || mode == "exit-after-read")
        {
            for (int i = 2; operation != null; i++)
            {
                var json = new JavaScriptSerializer();
                var request = (Dictionary<string, object>)json.DeserializeObject(operation);
                if (Method(operation) != "account/rateLimits/read" || (int)request["id"] != i) return 14;
                if (mode == "slow-next" && i == 3) System.Threading.Thread.Sleep(6000);
                if (i > 2) Console.WriteLine("{\"id\":2,\"error\":{\"message\":\"stale\"}}");
                Console.WriteLine(json.Serialize(new { id = i, result = new { rateLimits = new { limitId = "codex", primary = new { usedPercent = i } } } }));
                Console.Out.Flush();
                if (mode == "exit-after-read") return 0;
                operation = Console.ReadLine();
            }
            return 0;
        }
        if (mode == "auth-error")
            Console.WriteLine("{\"id\":2,\"error\":{\"code\":-32000,\"message\":\"authentication required: secret must never escape\"}}");
        else
        {
            Console.Error.Write(new String('x', 200000));
            Console.Error.WriteLine();
            Console.WriteLine("non-JSON diagnostic line");
            Console.WriteLine("{\"method\":\"account/rateLimits/updated\",\"params\":{}}");
            Console.WriteLine("{\"id\":99,\"result\":{}}");
            Console.WriteLine("{\"id\":2,\"result\":{\"rateLimits\":{\"limitId\":\"codex\",\"primary\":{\"usedPercent\":34}},\"rateLimitResetCredits\":{\"availableCount\":4,\"credits\":null}}}");
        }
        Console.Out.Flush();
        // Deliberately ignore stdin EOF so the client must terminate its owned child.
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static int FakeConsume(string mode, string operation)
    {
        string requestLog = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS");
        File.AppendAllText(requestLog, operation + Environment.NewLine);
        var message = new JavaScriptSerializer().DeserializeObject(operation) as Dictionary<string, object>;
        var parameters = message == null || !message.ContainsKey("params") ? null : message["params"] as Dictionary<string, object>;
        Guid requestKey;
        if (Method(operation) != "account/rateLimitResetCredit/consume" || parameters == null || parameters.Count != 2 ||
            !parameters.ContainsKey("creditId") || !Equals(parameters["creditId"], SelectedCreditId) ||
            !parameters.ContainsKey("idempotencyKey") || !Guid.TryParse(parameters["idempotencyKey"] as string, out requestKey)) return 13;
        // Record any unexpected additional requests, including retries on this connection.
        var requestReader = new Thread(delegate()
        {
            string line;
            while ((line = Console.ReadLine()) != null) File.AppendAllText(requestLog, line + Environment.NewLine);
        });
        requestReader.IsBackground = true;
        requestReader.Start();
        if (mode == "consume-disconnect") return 0;
        if (mode == "consume-timeout") Thread.Sleep(Timeout.Infinite);
        if (mode == "consume-error")
            Console.WriteLine("{\"id\":2,\"error\":{\"code\":-32000,\"message\":\"private consume diagnostic secret\"}}");
        else if (mode == "consume-missing")
            Console.WriteLine("{\"id\":2,\"result\":{}}");
        else if (mode == "consume-invalid")
            Console.WriteLine("{\"id\":2,\"result\":{\"outcome\":true}}");
        else
            Console.WriteLine(new JavaScriptSerializer().Serialize(new { id = 2, result = new { outcome = mode.Substring("consume-".Length) } }));
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static void WithFakeCodex(string mode, Action<string> check, bool childExpected = true, int expectedRequests = 1)
    {
        string pidFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test-process-" + Guid.NewGuid().ToString("N") + ".pid");
        string previousMode = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_MODE");
        string previousPid = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_PID");
        string previousRequests = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS");
        string requestLog = pidFile + ".requests";
        try
        {
            Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_MODE", mode);
            Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_PID", pidFile);
            Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS", requestLog);
            check(Process.GetCurrentProcess().MainModule.FileName);
            if (!childExpected)
            {
                Check(!File.Exists(pidFile), "A disposed quota client must not launch a subprocess");
                return;
            }
            Check(File.Exists(pidFile), "Expected fake child to start");
            int pid = Int32.Parse(File.ReadAllText(pidFile));
            bool running;
            try { using (Process child = Process.GetProcessById(pid)) running = !child.HasExited; }
            catch (ArgumentException) { running = false; }
            Check(!running, "The spawned Codex process must be cleaned up after completion/error");
            if (mode.StartsWith("consume-", StringComparison.Ordinal))
                Check(File.Exists(requestLog) && File.ReadAllLines(requestLog).Length == expectedRequests, "Each explicitly requested consume attempt must send exactly one selected-card request without automatic retries");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_MODE", previousMode);
            Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_PID", previousPid);
            Environment.SetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS", previousRequests);
            if (File.Exists(pidFile))
            {
                int pid;
                if (Int32.TryParse(File.ReadAllText(pidFile), out pid))
                {
                    try { using (Process child = Process.GetProcessById(pid)) { if (!child.HasExited) child.Kill(); } }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                }
                File.Delete(pidFile);
            }
            if (File.Exists(requestLog)) File.Delete(requestLog);
        }
    }

    public static int Main(string[] args)
    {
        string fakeMode = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_MODE");
        if (args.Length > 0 && args[0] == "app-server" && !String.IsNullOrEmpty(fakeMode)) return FakeCodex(fakeMode);
        try
        {
            Test("server multi-bucket view takes precedence over legacy", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimits"":{""limitId"":""legacy"",""primary"":{""usedPercent"":99}},""rateLimitsByLimitId"":{""codex"":{""limitId"":""codex"",""primary"":{""usedPercent"":25}},""review"":{""limitId"":""review"",""primary"":{""usedPercent"":60}}}}");
                Check(s.Buckets.Count == 2, "Legacy bucket must not be duplicated");
                Check(Bucket(s, "codex").Primary.RemainingPercent == 75, "Consumed 25% means remaining 75%");
                Check(Bucket(s, "review").Primary.RemainingPercent == 40, "Independent bucket must retain its own usage");
            });
            Test("legacy-only servers are supported", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimits"":{""limitId"":""codex"",""primary"":{""usedPercent"":10},""secondary"":{""usedPercent"":88}}}");
                Check(s.Buckets.Count == 1, "Expected one legacy bucket");
                Check(s.Buckets[0].Primary.RemainingPercent == 90 && s.Buckets[0].Secondary.RemainingPercent == 12, "Both windows must convert consumed to remaining");
            });
            Test("empty map falls back to legacy", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimitsByLimitId"":{},""rateLimits"":{""limitId"":""codex"",""primary"":{""usedPercent"":9}}}");
                Check(s.Buckets.Count == 1 && s.Buckets[0].Primary.RemainingPercent == 91, "Empty map must not hide legacy quota");
                s = QuotaClient.Parse(@"{""rateLimitsByLimitId"":{""codex"":null,""old"":false},""rateLimits"":{""primary"":{""usedPercent"":9}}}");
                Check(s.Buckets.Count == 1 && s.Buckets[0].Primary.RemainingPercent == 91, "Unusable map entries must not hide a valid legacy quota");
            });
            Test("RPC response envelopes are accepted", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""id"":2,""result"":{""rateLimits"":{""limitId"":""codex"",""primary"":{""usedPercent"":32}}}}");
                Check(s.Buckets.Count == 1 && s.Buckets[0].Primary.RemainingPercent == 68, "Must unwrap result envelope");
            });
            Test("zero usage and unavailable usage stay distinct", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimits"":{""limitId"":""codex"",""primary"":{""usedPercent"":0},""secondary"":{""usedPercent"":null}}}");
                Check(s.Buckets[0].Primary.RemainingPercent == 100, "Known zero usage is full remaining quota");
                Check(s.Buckets[0].Secondary.UsedPercent == null && s.Buckets[0].Secondary.RemainingPercent == null, "Unknown usage must not imply full quota");
            });
            Test("missing windows stay unavailable", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimits"":{""limitId"":""codex"",""primary"":{},""secondary"":null}}");
                Check(s.Buckets[0].Primary != null && s.Buckets[0].Primary.RemainingPercent == null, "Missing usedPercent must stay unknown");
                Check(s.Buckets[0].Secondary == null, "Missing secondary window must not be invented");
            });
            Test("remaining percentage is bounded", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimits"":{""limitId"":""codex"",""primary"":{""usedPercent"":130},""secondary"":{""usedPercent"":-5}}}");
                Check(s.Buckets[0].Primary.RemainingPercent == 0 && s.Buckets[0].Secondary.RemainingPercent == 100, "Remaining quota must clamp to 0..100");
            });
            Test("window durations and Unix-second resets are preserved", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimits"":{""limitId"":""codex"",""primary"":{""usedPercent"":10,""windowDurationMins"":300,""resetsAt"":1793429751},""secondary"":{""usedPercent"":88,""windowDurationMins"":10080,""resetsAt"":1793776766}}}");
                Check(s.Buckets[0].Primary.WindowDurationMins == 300 && s.Buckets[0].Secondary.WindowDurationMins == 10080, "Must preserve server durations instead of hardcoding plan windows");
                Check(s.Buckets[0].Primary.ResetsAt == 1793429751L && s.Buckets[0].Secondary.ResetsAt == 1793776766L, "Resets must retain Unix seconds without milliseconds conversion");
            });
            Test("invalid numeric fields do not fabricate quota", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimits"":{""limitId"":""codex"",""primary"":{""usedPercent"":""NaN"",""windowDurationMins"":0,""resetsAt"":-1},""secondary"":{""usedPercent"":""Infinity"",""windowDurationMins"":""invalid"",""resetsAt"":""invalid""}}}");
                Check(s.Buckets[0].Primary.RemainingPercent == null && s.Buckets[0].Secondary.RemainingPercent == null, "Nonfinite percentages must stay unknown");
                Check(s.Buckets[0].Primary.WindowDurationMins == null && s.Buckets[0].Primary.ResetsAt == null, "Invalid duration or timestamp must not become a real reset");
                Check(s.Buckets[0].Secondary.WindowDurationMins == null && s.Buckets[0].Secondary.ResetsAt == null, "Malformed numeric values must stay unknown");
            });
            Test("labels, plan and credit information survive parsing", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimitsByLimitId"":{""codex"":{""limitName"":""Codex standard"",""planType"":""plus"",""credits"":{""balance"":""12.50"",""unlimited"":false},""primary"":{""usedPercent"":20}}}}");
                QuotaBucket b = Bucket(s, "codex");
                Check(b.LimitName == "Codex standard" && b.PlanType == "plus", "User-facing server labels must survive");
                Check(b.CreditsBalance == "12.50" && b.CreditsUnlimited == false, "Credit availability must not be inferred from quota percentage");
            });
            Test("unavailable response stays empty", delegate
            {
                Check(QuotaClient.Parse("{}").Buckets.Count == 0, "An absent server response must not create a zero-usage bucket");
            });
            Test("missing reset-card count remains distinct from known zero", delegate
            {
                foreach (string json in new[] { "{}", "{\"rateLimitResetCredits\":null}", "{\"rateLimitResetCredits\":{}}" })
                {
                    QuotaSnapshot missing = QuotaClient.Parse(json);
                    Check(missing.AvailableResetCards == null && missing.ResetCards.Count == 0 && !missing.ResetCardDetailsAvailable, "An unavailable reset-card summary must not imply zero available cards");
                }
                QuotaSnapshot zero = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":0,""credits"":[]}}");
                Check(zero.AvailableResetCards == 0 && zero.ResetCardDetailsAvailable && zero.ResetCards.Count == 0, "Known zero and known-empty details must remain available information");
            });
            Test("reset-card count remains authoritative when detail rows are capped", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":5,""credits"":[{""id"":""opaque-card"",""title"":""Reset credit""}]}}");
                Check(s.AvailableResetCards == 5 && s.ResetCards.Count == 1 && s.ResetCardDetailsAvailable, "A capped list must not lower the available count");
                QuotaSnapshot unknownCount = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""credits"":[{""id"":""opaque-card""}]}}");
                Check(unknownCount.AvailableResetCards == null && unknownCount.ResetCards.Count == 1, "Details must not be used to infer a missing count");
            });
            Test("null and empty reset-card detail lists remain distinct", delegate
            {
                QuotaSnapshot unavailable = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":3,""credits"":null}}");
                QuotaSnapshot knownEmpty = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":3,""credits"":[]}}");
                Check(unavailable.AvailableResetCards == 3 && !unavailable.ResetCardDetailsAvailable && unavailable.ResetCards.Count == 0, "Null credits means only the count is known");
                Check(knownEmpty.AvailableResetCards == 3 && knownEmpty.ResetCardDetailsAvailable && knownEmpty.ResetCards.Count == 0, "An empty fetched list must not override the server count");
            });
            Test("invalid reset-card counts remain unavailable", delegate
            {
                foreach (string value in new[] { "-1", "1.5", "2147483648", "null", "true", "\"2\"", "\"NaN\"", "{}", "[]" })
                {
                    QuotaSnapshot s = QuotaClient.Parse("{\"rateLimitResetCredits\":{\"availableCount\":" + value + ",\"credits\":[{}]}}");
                    Check(s.AvailableResetCards == null, "An invalid count must not be rounded, clamped or inferred from details: " + value);
                }
                Check(QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":2147483647}}").AvailableResetCards == Int32.MaxValue, "The largest representable integer count must survive");
            });
            Test("reset-card summaries survive RPC envelopes and preserve display fields", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""id"":2,""result"":{""rateLimitResetCredits"":{""availableCount"":2,""credits"":[{""id"":""opaque-do-not-display"",""resetType"":""codexRateLimits"",""status"":""available"",""title"":""Usage reset"",""description"":""Reset an eligible quota window."",""grantedAt"":1781654400,""expiresAt"":1784246400}]}}}");
                Check(s.Buckets.Count == 0 && s.AvailableResetCards == 2 && s.ResetCardDetailsAvailable, "Reset cards must parse independently of quota buckets inside an RPC result");
                ResetCard card = s.ResetCards.Single();
                Check(card.Id == "opaque-do-not-display" && card.ResetType == "codexRateLimits" && card.Status == "available", "Opaque identifiers and backend classification must survive unchanged");
                Check(card.Title == "Usage reset" && card.Description == "Reset an eligible quota window.", "Server display text must survive parsing");
                Check(card.GrantedAt == 1781654400L && card.ExpiresAt == 1784246400L, "Card timestamps must remain Unix seconds");
            });
            Test("reset-card timestamps are strictly bounded Unix seconds", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":5,""credits"":[{""grantedAt"":0,""expiresAt"":253402300799},{""grantedAt"":-1,""expiresAt"":253402300800},{""grantedAt"":1781654400.5,""expiresAt"":null},{""grantedAt"":""1781654400"",""expiresAt"":true},{}]}}");
                Check(s.ResetCards[0].GrantedAt == 0 && s.ResetCards[0].ExpiresAt == 253402300799L, "Valid Unix-second boundary values must survive");
                foreach (ResetCard card in s.ResetCards.Skip(1))
                    Check(card.GrantedAt == null && card.ExpiresAt == null, "Missing, fractional, negative, mistyped and out-of-range timestamps must remain unavailable");
            });
            Test("only an explicit null expiry means a reset card does not expire", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":8,""credits"":[{""expiresAt"":null},{},{""expiresAt"":""invalid""},{""expiresAt"":-1},{""expiresAt"":1.5},{""expiresAt"":253402300800},{""expiresAt"":true},{""expiresAt"":1784246400}]}}");
                Check(s.ResetCards[0].DoesNotExpire && s.ResetCards[0].ExpiresAt == null, "An explicit JSON null expiry must be preserved as no expiry");
                foreach (ResetCard card in s.ResetCards.Skip(1).Take(6))
                    Check(!card.DoesNotExpire && card.ExpiresAt == null, "Missing or invalid expiry must stay unknown rather than imply no expiry");
                Check(!s.ResetCards[7].DoesNotExpire && s.ResetCards[7].ExpiresAt == 1784246400L, "A valid expiry must retain its Unix seconds and remain expiring");
            });
            Test("malformed reset-card detail rows are ignored without changing count", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":7,""credits"":[null,5,""invalid"",[],true,{""id"":4,""title"":false},{""id"":""valid-card"",""title"":""Valid""}]}}");
                Check(s.AvailableResetCards == 7 && s.ResetCardDetailsAvailable && s.ResetCards.Count == 2, "Only JSON object detail rows may enter the detail list");
                Check(s.ResetCards[0].Id == null && s.ResetCards[0].Title == null && s.ResetCards[1].Id == "valid-card", "Malformed fields must stay unknown without discarding valid neighboring rows");
                QuotaSnapshot malformedList = QuotaClient.Parse(@"{""rateLimitResetCredits"":{""availableCount"":7,""credits"":{}}}");
                Check(malformedList.AvailableResetCards == 7 && !malformedList.ResetCardDetailsAvailable && malformedList.ResetCards.Count == 0, "A malformed detail list must not affect a valid summary count");
            });
            Test("service permission and spend-control state stay authoritative", delegate
            {
                QuotaSnapshot s = QuotaClient.Parse(@"{""ordinaryUsageAllowed"":false,""rateLimits"":{""limitId"":""codex"",""spendControlReached"":true,""rateLimitReachedType"":""spendLimit"",""primary"":{""usedPercent"":0}}}");
                Check(s.OrdinaryUsageAllowed == false && s.Buckets[0].SpendControlReached == true, "A displayed remaining percentage must not override a server restriction");
                Check(s.Buckets[0].RateLimitReachedType == "spendLimit", "The server limit reason must survive parsing");
            });
            if (args.Contains("--parser-only"))
            {
                Console.WriteLine("All " + passed + " parser tests passed.");
                return 0;
            }
            Test("three fresh reads share one initialized child and ignore stale IDs", delegate
            {
                WithFakeCodex("reuse", delegate(string executable)
                {
                    string path = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_PID");
                    using (var client = new QuotaClient())
                    {
                        string pid = null;
                        for (int i = 2; i <= 4; i++)
                        {
                            var snapshot = client.ReadAsync(executable).GetAwaiter().GetResult();
                            if (pid == null) pid = File.ReadAllText(path);
                            Check(pid == File.ReadAllText(path), "A refresh must reuse the same process");
                            Check(snapshot.Buckets[0].Primary.UsedPercent == i, "Expected a fresh matching response");
                        }
                    }
                });
            });
            Test("idle reads release the server and the next poll reconnects", delegate
            {
                WithFakeCodex("reuse", delegate(string executable)
                {
                    string path = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_PID");
                    using (var client = new QuotaClient())
                    {
                        client.ReadAsync(executable).GetAwaiter().GetResult();
                        using (var child = Process.GetProcessById(Int32.Parse(File.ReadAllText(path))))
                            Check(child.WaitForExit(8500), "An idle quota process must exit well before the next poll");
                        var next = client.ReadAsync(executable).GetAwaiter().GetResult();
                        Check(next.Buckets[0].Primary.UsedPercent == 2, "A new session must start with a fresh handshake");
                    }
                });
            });
            Test("idle cleanup never interrupts an active refresh", delegate
            {
                WithFakeCodex("slow-next", delegate(string executable)
                {
                    using (var client = new QuotaClient())
                    {
                        client.ReadAsync(executable).GetAwaiter().GetResult();
                        var next = client.ReadAsync(executable).GetAwaiter().GetResult();
                        Check(next.Buckets[0].Primary.UsedPercent == 3, "Slow refresh must finish on the same live server");
                    }
                });
            });
            Test("an exited idle server is replaced on the next read", delegate
            {
                WithFakeCodex("exit-after-read", delegate(string executable)
                {
                    string path = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_PID");
                    using (var client = new QuotaClient())
                    {
                        client.ReadAsync(executable).GetAwaiter().GetResult();
                        int pid = Int32.Parse(File.ReadAllText(path));
                        try { using (var child = Process.GetProcessById(pid)) Check(child.WaitForExit(3000), "Fake server should exit"); }
                        catch (ArgumentException) { }
                        var next = client.ReadAsync(executable).GetAwaiter().GetResult();
                        Check(Int32.Parse(File.ReadAllText(path)) != pid && next.Buckets.Count == 1, "Must reconnect after exit");
                    }
                });
            });
            Test("stdio handshake, notification filtering and child cleanup", delegate
            {
                WithFakeCodex("success", delegate(string executable)
                {
                    QuotaSnapshot s;
                    using (var client = new QuotaClient()) s = client.ReadAsync(executable).GetAwaiter().GetResult();
                    Check(s.Buckets.Count == 1 && s.Buckets[0].Primary.RemainingPercent == 66, "Must read the matching RPC result after the handshake");
                    Check(s.AvailableResetCards == 4 && !s.ResetCardDetailsAvailable, "The live read path must preserve the authoritative reset-card summary");
                });
            });
            Test("authentication errors are sanitized and child is cleaned up", delegate
            {
                WithFakeCodex("auth-error", delegate(string executable)
                {
                    try
                    {
                        new QuotaClient().ReadAsync(executable).GetAwaiter().GetResult();
                        throw new Exception("Authentication RPC failure was not reported");
                    }
                    catch (InvalidOperationException ex)
                    {
                        Check(ex.Message.Contains("ChatGPT") && !ex.Message.Contains("secret"), "Raw private server diagnostics must not enter the UI");
                    }
                });
            });
            Test("disposing an active client promptly terminates only its stalled child", delegate
            {
                WithFakeCodex("timeout", delegate(string executable)
                {
                    var client = new QuotaClient();
                    var read = client.ReadAsync(executable);
                    string pidFile = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_PID");
                    Check(SpinWait.SpinUntil(delegate { return File.Exists(pidFile); }, 5000), "The fake child must begin its stalled response");
                    Stopwatch elapsed = Stopwatch.StartNew();
                    client.Dispose();
                    client.Dispose();
                    Check(SpinWait.SpinUntil(delegate { return read.IsCompleted; }, 5000), "Disposal must release a pending response without waiting for its 25-second timeout");
                    bool failed = false;
                    try { read.GetAwaiter().GetResult(); }
                    catch (InvalidOperationException) { failed = true; }
                    catch (IOException) { failed = true; }
                    catch (OperationCanceledException) { failed = true; }
                    Check(failed, "A cancelled quota query must not return fabricated success");
                    Check(elapsed.Elapsed.TotalSeconds < 5, "The owned subprocess must stop promptly during widget exit");
                });
            });
            Test("a disposed client rejects future reads before launching a child", delegate
            {
                WithFakeCodex("timeout", delegate(string executable)
                {
                    var client = new QuotaClient();
                    client.Dispose();
                    client.Dispose();
                    bool rejected = false;
                    try { client.ReadAsync(executable).GetAwaiter().GetResult(); }
                    catch (ObjectDisposedException) { rejected = true; }
                    Check(rejected, "Reads after disposal must fail explicitly");
                }, false);
            });
            Test("reset-card consumption requires an explicit nonempty selected ID", delegate
            {
                foreach (string id in new[] { null, "", " \t " })
                    WithFakeCodex("consume-reset", delegate(string executable)
                    {
                        bool rejected = false;
                        try { new QuotaClient().ConsumeResetCardAsync(executable, id).GetAwaiter().GetResult(); }
                        catch (ArgumentException) { rejected = true; }
                        Check(rejected, "A missing selected ID must never fall back to the service-selected default card");
                    }, false);
            });
            Test("selected reset-card ID and one UUID are sent once for each supported outcome", delegate
            {
                foreach (string outcome in new[] { "reset", "nothingToReset", "noCredit", "alreadyRedeemed" })
                    WithFakeCodex("consume-" + outcome, delegate(string executable)
                    {
                        using (var client = new QuotaClient())
                            Check(client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult() == outcome, "Only the exact supported outcome may be returned");
                    });
            });
            Test("unknown outcomes, RPC errors and disconnects remain uncertain without retry", delegate
            {
                foreach (string mode in new[] { "consume-unknown", "consume-RESET", "consume-missing", "consume-invalid", "consume-error", "consume-disconnect" })
                    WithFakeCodex(mode, delegate(string executable)
                    {
                        using (var client = new QuotaClient())
                            CheckUnconfirmed(delegate { client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult(); });
                    });
            });
            Test("a manually repeated uncertain consume reuses its original idempotency key", delegate
            {
                WithFakeCodex("consume-disconnect", delegate(string executable)
                {
                    using (var client = new QuotaClient())
                    {
                        CheckUnconfirmed(delegate { client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult(); });
                        CheckUnconfirmed(delegate { client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult(); });
                    }
                    var serializer = new JavaScriptSerializer();
                    var parameters = File.ReadAllLines(Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS"))
                        .Select(line => (Dictionary<string, object>)((Dictionary<string, object>)serializer.DeserializeObject(line))["params"]).ToArray();
                    Check(parameters.Length == 2 && Equals(parameters[0]["idempotencyKey"], parameters[1]["idempotencyKey"]), "Repeating the same uncertain selected-card attempt must preserve its UUID");
                }, true, 2);
            });
            Test("a definitive consume outcome clears the key for a later logical attempt", delegate
            {
                WithFakeCodex("consume-nothingToReset", delegate(string executable)
                {
                    using (var client = new QuotaClient())
                    {
                        Check(client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult() == "nothingToReset", "Expected a definitive no-reset outcome");
                        Check(client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult() == "nothingToReset", "A later logical attempt must still run");
                    }
                    var serializer = new JavaScriptSerializer();
                    var parameters = File.ReadAllLines(Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS"))
                        .Select(line => (Dictionary<string, object>)((Dictionary<string, object>)serializer.DeserializeObject(line))["params"]).ToArray();
                    Check(parameters.Length == 2 && !Equals(parameters[0]["idempotencyKey"], parameters[1]["idempotencyKey"]), "A completed attempt must not retain a stale UUID for future quota states");
                }, true, 2);
            });
            Test("a pending read prevents consuming any card", delegate
            {
                WithFakeCodex("timeout", delegate(string executable)
                {
                    var client = new QuotaClient();
                    var read = client.ReadAsync(executable);
                    string pidFile = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_PID");
                    Check(SpinWait.SpinUntil(delegate { return File.Exists(pidFile); }, 5000), "The read child must start before checking exclusivity");
                    bool rejected = false;
                    try { client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult(); }
                    catch (InvalidOperationException ex) { rejected = !ex.Message.Contains("尚未确认"); }
                    Check(rejected && !File.Exists(Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS")), "A busy client must reject consumption before launching another child or sending a mutation");
                    client.Dispose();
                    try { read.GetAwaiter().GetResult(); } catch (InvalidOperationException) { }
                });
            });
            Test("a pending consume blocks reads and consumes, and disposal keeps the result uncertain", delegate
            {
                WithFakeCodex("consume-timeout", delegate(string executable)
                {
                    var client = new QuotaClient();
                    var consume = client.ConsumeResetCardAsync(executable, SelectedCreditId);
                    string requestLog = Environment.GetEnvironmentVariable("CODEX_QUOTA_TEST_REQUESTS");
                    Check(SpinWait.SpinUntil(delegate { return File.Exists(requestLog); }, 5000), "The selected-card request must be dispatched before cancellation");
                    bool readRejected = false, consumeRejected = false;
                    try { client.ReadAsync(executable).GetAwaiter().GetResult(); }
                    catch (InvalidOperationException ex) { readRejected = !ex.Message.Contains("尚未确认"); }
                    try { client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult(); }
                    catch (InvalidOperationException ex) { consumeRejected = !ex.Message.Contains("尚未确认"); }
                    Check(readRejected && consumeRejected, "A pending consume must keep sole ownership of the client's subprocess slot");
                    Stopwatch elapsed = Stopwatch.StartNew();
                    client.Dispose();
                    CheckUnconfirmed(delegate { consume.GetAwaiter().GetResult(); });
                    Check(elapsed.Elapsed.TotalSeconds < 5, "Disposal must promptly terminate the owned consume child");
                });
            });
            Test("a disposed client rejects consumption without starting a child", delegate
            {
                WithFakeCodex("consume-reset", delegate(string executable)
                {
                    var client = new QuotaClient();
                    client.Dispose();
                    bool rejected = false;
                    try { client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult(); }
                    catch (ObjectDisposedException) { rejected = true; }
                    Check(rejected, "Disposal must prevent future consume requests");
                }, false);
            });
            if (!args.Contains("--quick")) Test("dispatched consume timeout remains uncertain and is not retried", delegate
            {
                WithFakeCodex("consume-timeout", delegate(string executable)
                {
                    Stopwatch elapsed = Stopwatch.StartNew();
                    using (var client = new QuotaClient())
                        CheckUnconfirmed(delegate { client.ConsumeResetCardAsync(executable, SelectedCreditId).GetAwaiter().GetResult(); });
                    Check(elapsed.Elapsed.TotalSeconds >= 23 && elapsed.Elapsed.TotalSeconds < 30, "Consume requests must retain the bounded 25-second operation timeout");
                });
            });
            if (!args.Contains("--quick")) Test("unresponsive server times out and child is cleaned up", delegate
            {
                WithFakeCodex("timeout", delegate(string executable)
                {
                    Stopwatch elapsed = Stopwatch.StartNew();
                    bool timedOut = false;
                    try { new QuotaClient().ReadAsync(executable).GetAwaiter().GetResult(); }
                    catch (TimeoutException) { timedOut = true; }
                    Check(timedOut, "An unresponsive server must time out");
                    Check(elapsed.Elapsed.TotalSeconds >= 23 && elapsed.Elapsed.TotalSeconds < 30, "The complete operation must be bounded to about 25 seconds");
                });
            });
            Console.WriteLine("All " + passed + " backend tests passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL after " + passed + " tests: " + ex.Message);
            return 1;
        }
    }
}
