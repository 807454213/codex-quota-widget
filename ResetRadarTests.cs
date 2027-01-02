using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using CodexQuotaWidget;

internal static class ResetRadarTests
{
    private static int passed;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-31T03:00:00Z");
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Test(string name, Action action) { action(); passed++; Console.WriteLine("PASS " + name); }
    private static string Feed(string content) { return "{\"meta\":{\"generated_at\":\"2026-10-31T03:00:00Z\"},\"data\":{" + content + "}}"; }
    private static string Known(string kind, string status, string text)
    {
        return "{\"id\":\"1\",\"reset_type\":\"" + kind + "\",\"status\":\"" + status + "\",\"announced_at\":\"2026-10-31T02:59:00Z\",\"text\":\"" + text + "\",\"source\":{\"author\":\"thsottiaux\",\"url\":\"https://x.com/thsottiaux/status/1\"}}";
    }
    private static ResetRadarSnapshot Fresh()
    {
        return new ResetRadarSnapshot { GeneratedAt = Now, FetchedAt = Now };
    }
    private static ResetSignal Signal(string id, string kind, DateTimeOffset posted)
    {
        return new ResetSignal { Id = id, Kind = kind, PostedAt = posted, SourceUrl = "https://x.com/thsottiaux/status/" + id };
    }
    private static void WithStateFile(Action<string> action)
    {
        string directory = Path.Combine(Path.GetTempPath(), "codex-radar-read-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "radar-state.json");
        try { action(path); }
        finally
        {
            if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }
    public static int Main(string[] args)
    {
        try
        {
            Test("known reset messages preserve source and cannot rewrite account quota", delegate
            {
                var snapshot = ResetRadarClient.Parse(Feed("\"latest_reset\":" + Known("regular", "executed", "All reset for everyone.")));
                Check(snapshot.Signals.Count == 1 && snapshot.Signals[0].Kind == "reported", "A collected reset report must remain a report");
                Check(snapshot.Signals[0].Source == "TiboSay 转录" && snapshot.Signals[0].SourceUrl.EndsWith("/1"), "Source must be retained");
            });
            Test("explicit future wording is planned even when provider says executed", delegate
            {
                var snapshot = ResetRadarClient.Parse(Feed("\"latest_reset\":" + Known("regular", "executed", "We will reset usage limits tomorrow.")));
                Check(snapshot.Signals[0].Kind == "planned" && snapshot.Signals[0].ScheduledFor == null, "Never turn tomorrow into a guessed timestamp");
            });
            Test("banked reset remains separate from automatic reset", delegate
            {
                var snapshot = ResetRadarClient.Parse(Feed("\"latest_reset\":" + Known("banked", "executed", "Loading a banked reset in paid accounts.")));
                Check(snapshot.Signals[0].Kind == "banked", "Banked credit must not become an automatic reset");
            });
            Test("radar ignores AI labels and product or metaphor posts", delegate
            {
                string records = "\"radar\":[{\"postedAt\":\"2026-10-31T02:59:00Z\",\"tweetUrl\":\"https://x.com/thsottiaux/status/2\",\"tweetText\":\"Graduating from The Reset Company to The Token Company.\",\"aiCategory\":\"regular_reset\"},{\"postedAt\":\"2026-10-31T02:59:00Z\",\"tweetUrl\":\"https://x.com/thsottiaux/status/3\",\"tweetText\":\"We are doubling all usage limits today.\",\"aiCategory\":\"regular_reset\"}]";
                Check(ResetRadarClient.Parse(Feed(records)).Signals.Count == 0, "AI labels must not create reset facts");
            });
            Test("negative and ambiguous raw posts stay conservative", delegate
            {
                string records = "\"radar\":[{\"postedAt\":\"2026-10-31T02:59:00Z\",\"tweetUrl\":\"https://x.com/thsottiaux/status/2\",\"tweetText\":\"We won't do a reset today.\"},{\"postedAt\":\"2026-10-31T02:58:00Z\",\"tweetUrl\":\"https://x.com/thsottiaux/status/3\",\"tweetText\":\"Maybe a reset soon?\",\"aiCategory\":\"regular_reset\",\"aiConfidence\":99}]";
                var signals = ResetRadarClient.Parse(Feed(records)).Signals;
                Check(signals.Count == 1 && signals[0].Kind == "hint", "Negation must be filtered; uncertain words must remain hints");
            });
            Test("raw future claims need quota context and ignore reversed negation", delegate
            {
                string records = "\"radar\":[{\"postedAt\":\"2026-10-31T02:59:00Z\",\"tweetUrl\":\"https://x.com/thsottiaux/status/2\",\"tweetText\":\"We will reset the experiment tomorrow.\",\"aiCategory\":\"regular_reset\"},{\"postedAt\":\"2026-10-31T02:58:00Z\",\"tweetUrl\":\"https://x.com/thsottiaux/status/3\",\"tweetText\":\"The reset will not happen today.\"},{\"postedAt\":\"2026-10-31T02:57:00Z\",\"tweetUrl\":\"https://x.com/thsottiaux/status/4\",\"tweetText\":\"We will reset Codex usage limits tomorrow.\",\"aiCategory\":\"regular_reset\",\"aiSummaryEn\":\"All limits already reset\"}]";
                var signals = ResetRadarClient.Parse(Feed(records)).Signals;
                Check(signals.Count == 2 && signals.Single(x => x.Id == "2").Kind == "hint", "An experiment reset cannot trigger a planned-quota balloon");
                Check(signals.Single(x => x.Id == "4").Kind == "planned", "Raw future quota wording must override an executed AI summary");
            });
            Test("external URLs and ambiguous dates are rejected", delegate
            {
                Check(ResetRadarRules.SafeSourceUrl("https://x.com/thsottiaux/status/123") != null, "A valid author link should work");
                string[] bad = { "http://x.com/thsottiaux/status/123", "https://x.com.evil.test/thsottiaux/status/123", "https://evil@x.com/thsottiaux/status/123", "https://x.com/other/status/123", "https://x.com/thsottiaux/status/123?redirect=evil", "https://x.com:8443/thsottiaux/status/123", "file:///C:/Windows", "https://x.com/thsottiaux/status/123#foo" };
                Check(bad.All(x => ResetRadarRules.SafeSourceUrl(x) == null), "Only exact safe X post links are allowed");
                var snapshot = ResetRadarClient.Parse(Feed("\"latest_reset\":" + Known("regular", "executed", "Reset.").Replace("2026-10-31T02:59:00Z", "2026-10-31")));
                Check(snapshot.Signals.Count == 0, "A date-only value cannot invent a post time");
            });
            Test("freshness requires recent fetch and API-generation times", delegate
            {
                var snapshot = Fresh(); Check(ResetRadarRules.IsFresh(snapshot, Now), "Current snapshot should be fresh");
                snapshot.GeneratedAt = Now.AddMinutes(-31); Check(!ResetRadarRules.IsFresh(snapshot, Now), "Old generated time must expire");
                snapshot.GeneratedAt = Now.AddMinutes(6); Check(!ResetRadarRules.IsFresh(snapshot, Now), "Future generated time must be rejected");
                snapshot.GeneratedAt = null; Check(!ResetRadarRules.IsFresh(snapshot, Now), "Unknown generation must stay unknown");
            });
            Test("old future or expired planned posts never become active", delegate
            {
                var snapshot = Fresh();
                snapshot.Signals.Add(Signal("1", "reported", Now.AddHours(-49)));
                snapshot.Signals.Add(Signal("2", "planned", Now.AddMinutes(6)));
                var expired = Signal("3", "planned", Now.AddHours(-5)); expired.ScheduledFor = Now.AddHours(-3); snapshot.Signals.Add(expired);
                Check(ResetRadarRules.GetActiveSignal(snapshot, Now) == null, "Old, implausible or expired claims must not be displayed");
                snapshot.Signals.Add(Signal("4", "hint", Now.AddMinutes(-2)));
                Check(ResetRadarRules.GetActiveSignal(snapshot, Now).Id == "4", "A fresh uncertain lead can be displayed as uncertain");
            });
            Test("active post selection preserves ties and ignores ineligible newer entries", delegate
            {
                var news = Fresh();
                var chosen = Signal("22", "hint", Now.AddMinutes(-1));
                news.Signals.Add(Signal("21", "banked", Now.AddHours(-1)));
                news.Signals.Add(chosen);
                news.Signals.Add(Signal("23", "planned", chosen.PostedAt));
                var untrusted = Signal("24", "reported", Now); untrusted.SourceUrl = "https://example.org/post";
                news.Signals.Add(untrusted);
                news.Signals.Add(null);
                Check(ResetRadarRules.GetActiveSignal(news, Now) == chosen, "preserve the first valid newest post");
            });
            Test("forecast windows and probability remain bounded third-party data", delegate
            {
                var snapshot = ResetRadarClient.Parse(Feed("\"oracle\":{\"chance24h\":188,\"windowStartUtc\":\"2026-10-31T03:00:00Z\",\"windowEndUtc\":\"2026-10-31T09:00:00Z\",\"updatedAt\":\"2026-10-31T02:59:00Z\"}"));
                Check(snapshot.Forecast != null && snapshot.Forecast.Chance24h == null, "Invalid percentages must not be clamped into plausible odds");
                Check(snapshot.Forecast.WindowEnd.Value.Hour == 9 && snapshot.Forecast.UpdatedAt.HasValue, "Original forecast timestamps must remain intact");
                snapshot = ResetRadarClient.Parse(Feed("\"oracle\":{\"windowStartUtc\":\"2026-10-31T09:00:00Z\",\"windowEndUtc\":\"2026-10-31T03:00:00Z\"}"));
                Check(snapshot.Forecast == null, "A reversed window is not a usable estimate");
            });
            Test("unknown scheduled schema and malformed JSON do not fabricate signals", delegate
            {
                var snapshot = ResetRadarClient.Parse(Feed("\"scheduled_reset\":{\"tomorrow\":true},\"active_watch\":{\"confidence\":99}"));
                Check(snapshot.Signals.Count == 0 && snapshot.Forecast == null, "Unknown fields must not become a prediction");
                bool rejected = false; try { ResetRadarClient.Parse("not JSON"); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "Malformed feed must fail explicitly");
                rejected = false; try { ResetRadarClient.Parse("<rss><channel>Unavailable</channel></rss>"); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "An HTML/XML error page is not an empty successful feed");
            });
            Test("notification baseline and dedup persist across restarts", delegate
            {
                string path = Path.Combine(Path.GetTempPath(), "codex-radar-test-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var state = new ResetRadarState(path); var now = DateTimeOffset.UtcNow.AddMinutes(1);
                    Check(!state.ShouldNotify(Signal("1", "planned", now.AddHours(-1)), now), "Startup history must stay silent");
                    var current = Signal("2", "planned", now.AddSeconds(-10));
                    Check(state.ShouldNotify(current, now), "New planned post after startup should notify");
                    Check(!state.ShouldNotify(current, now), "Same post should not repeat");
                    Check(!new ResetRadarState(path).ShouldNotify(current, now), "Restart must not forget a notification");
                    Check(!state.ShouldNotify(Signal("3", "hint", now.AddSeconds(-5)), now), "Hints must never trigger balloons");
                }
                finally { if (File.Exists(path)) File.Delete(path); }
            });
            Test("opening a post marks only that post read and survives restart", delegate
            {
                WithStateFile(delegate(string path)
                {
                    var state = new ResetRadarState(path);
                    var post = Signal("123", "planned", Now);
                    Check(state.IsUnread(post), "A post must remain unread before it is opened");
                    string before = File.ReadAllText(path);
                    DateTime sentinel = DateTime.UtcNow.AddDays(-1);
                    File.SetLastWriteTimeUtc(path, sentinel);
                    DateTime savedTime = File.GetLastWriteTimeUtc(path);
                    Check(state.IsUnread(post) && state.IsUnread(post), "Checking unread state must not acknowledge a post");
                    Check(File.ReadAllText(path) == before && File.GetLastWriteTimeUtc(path) == savedTime, "IsUnread must not write the state file");
                    state.MarkRead(post);
                    Check(!state.IsUnread(post) && !new ResetRadarState(path).IsUnread(post), "MarkRead must persist the acknowledgement");
                    Check(new ResetRadarState(path).IsUnread(Signal("124", "planned", Now)), "A different tweet must remain unread");
                });
            });
            Test("read identity comes from the safe tweet URL rather than provider ID or kind", delegate
            {
                var state = ResetRadarState.InMemory();
                var post = Signal("123", "planned", Now); post.Id = "provider-a";
                state.MarkRead(post);
                foreach (string url in new[] { "https://twitter.com/ThSoTtIaUx/status/123", "https://X.COM/THSOTTIAUX/STATUS/123", "https://x.com/thsottiaux/status/000123" })
                {
                    var same = new ResetSignal { Id = "provider-changed", Kind = "banked", SourceUrl = url, PostedAt = Now };
                    Check(!state.IsUnread(same), "URL aliases, author case and classification changes must not resurrect an opened tweet");
                }
                var other = Signal("124", "reported", Now); other.Id = "provider-a";
                Check(state.IsUnread(other), "An arbitrary reused provider ID must not hide a genuinely different tweet");
                var withoutProviderId = Signal("125", "hint", Now); withoutProviderId.Id = null;
                Check(state.IsUnread(withoutProviderId), "A valid safe tweet must not require a provider ID to track reading");
                state.MarkRead(withoutProviderId);
                Check(!state.IsUnread(withoutProviderId), "Reading must use the tweet ID even when provider ID is missing");
            });
            Test("legacy notification files preserve their baseline without inventing read receipts", delegate
            {
                WithStateFile(delegate(string path)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    string baseline = now.AddHours(-2).ToString("o");
                    var serializer = new JavaScriptSerializer();
                    File.WriteAllText(path, serializer.Serialize(new { firstSeenAt = baseline, seen = new[] { "123:planned" } }));
                    var state = new ResetRadarState(path);
                    var oldNotification = Signal("123", "planned", now.AddMinutes(-1));
                    Check(!state.ShouldNotify(oldNotification, now), "Legacy notification deduplication must survive migration");
                    Check(state.IsUnread(oldNotification), "A notification receipt must not imply that its post was opened");
                    state.MarkRead(oldNotification);
                    Check(state.ShouldNotify(Signal("124", "planned", now.AddMinutes(-1)), now), "The original notification baseline must remain intact");
                    var saved = (Dictionary<string, object>)serializer.DeserializeObject(File.ReadAllText(path));
                    Check(DateTimeOffset.Parse((string)saved["firstSeenAt"]) == DateTimeOffset.Parse(baseline), "Saving read state must not reset firstSeenAt");
                    Check(((object[])saved["seen"]).Contains("123:planned") && ((object[])saved["readPostIds"]).SequenceEqual(new object[] { "123" }), "Notification and reading histories must remain separate persisted fields");
                });
            });
            Test("notification checks and read acknowledgements do not suppress each other", delegate
            {
                var state = ResetRadarState.InMemory();
                DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(1);
                var notified = Signal("123", "planned", now.AddSeconds(-10));
                Check(state.ShouldNotify(notified, now) && state.IsUnread(notified), "A notified post must still be unread");
                state.MarkRead(notified);
                Check(!state.IsUnread(notified) && !state.ShouldNotify(notified, now), "Acknowledging a post must not reset notification deduplication");
                var readFirst = Signal("124", "reported", now.AddSeconds(-5));
                state.MarkRead(readFirst);
                Check(state.ShouldNotify(readFirst, now) && !state.IsUnread(readFirst), "Read acknowledgements must not populate notification deduplication");
            });
            Test("invalid URLs can neither become unread nor enter persistent histories", delegate
            {
                WithStateFile(delegate(string path)
                {
                    var state = new ResetRadarState(path);
                    string before = File.ReadAllText(path);
                    DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(1);
                    string[] invalid = { null, "", "http://x.com/thsottiaux/status/123", "https://x.com.evil.test/thsottiaux/status/123", "https://evil@x.com/thsottiaux/status/123", "https://x.com/other/status/123", "https://x.com/thsottiaux/status/123?x=1", "https://x.com/thsottiaux/status/123#x", "https://x.com:8443/thsottiaux/status/123", "https://x.com/thsottiaux/status/not-a-number", "file:///C:/Windows" };
                    Check(!state.IsUnread(null), "A missing signal must stay unread-unavailable");
                    state.MarkRead(null);
                    foreach (string url in invalid)
                    {
                        var post = new ResetSignal { Id = "123", Kind = "planned", PostedAt = now.AddSeconds(-5), SourceUrl = url };
                        Check(!state.IsUnread(post), "Invalid links must never indicate unread news");
                        state.MarkRead(post);
                        Check(!state.ShouldNotify(post, now), "Invalid links must not enter notification history either");
                    }
                    Check(File.ReadAllText(path) == before, "Rejected links must not create persisted read or notification records");
                });
            });
            Test("read history keeps at most 256 valid canonical tweet IDs", delegate
            {
                WithStateFile(delegate(string path)
                {
                    var serializer = new JavaScriptSerializer();
                    object[] history = Enumerable.Range(1, 300).Select(x => (object)x.ToString()).Concat(new object[] { null, "invalid", 123, "https://x.com/thsottiaux/status/123", "12345678901234567890123456", "12\n", "000300" }).ToArray();
                    File.WriteAllText(path, serializer.Serialize(new { firstSeenAt = DateTimeOffset.UtcNow.ToString("o"), seen = new string[0], readPostIds = history }));
                    var state = new ResetRadarState(path);
                    Check(state.IsUnread(Signal("1", "planned", Now)) && !state.IsUnread(Signal("300", "planned", Now)), "Loading must retain the newest 256 valid unique read IDs");
                    state.MarkRead(Signal("301", "planned", Now));
                    var saved = (Dictionary<string, object>)serializer.DeserializeObject(File.ReadAllText(path));
                    var ids = (object[])saved["readPostIds"];
                    Check(ids.Length == 256 && ids.Distinct().Count() == 256 && ids.Contains("300") && ids.Contains("301"), "MarkRead must preserve a bounded canonical history");
                    Check(!ids.Contains("12\n"), "A stored ID containing line breaks must not be accepted as numeric");
                    Check(!new ResetRadarState(path).IsUnread(Signal("301", "hint", Now)), "Bounded history must still survive restart");
                });
            });
            Test("in-memory read state works without a persistent file", delegate
            {
                var state = ResetRadarState.InMemory();
                var post = Signal("123", "planned", DateTimeOffset.UtcNow.AddSeconds(10));
                Check(state.IsUnread(post), "An in-memory state starts with unread valid posts");
                state.MarkRead(post);
                Check(!state.IsUnread(post), "MarkRead must work even when persistence is disabled");
                Check(state.ShouldNotify(post, DateTimeOffset.UtcNow.AddMinutes(1)), "In-memory notification deduplication must not require a filesystem path");
                Check(ResetRadarState.InMemory().IsUnread(post), "An independent in-memory instance must not load the other instance's read state");
            });
            if (args.Contains("--live"))
                Test("public endpoint works with bounded native HTTP client", delegate
                {
                    var snapshot = new ResetRadarClient().ReadAsync().GetAwaiter().GetResult();
                    Check(snapshot.GeneratedAt.HasValue, "Live API should identify response generation time");
                    Console.WriteLine("Live metadata only: generated=" + snapshot.GeneratedAt.Value.ToString("o") + "; signals=" + snapshot.Signals.Count);
                });
            Console.WriteLine("All " + passed + " reset-radar tests passed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL after " + passed + " tests: " + error.Message); return 1; }
    }
}
