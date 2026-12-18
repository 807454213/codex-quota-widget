using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using CodexQuotaWidget;

internal static class QuotaAlertsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T04:00:00Z");
    private static int passed;
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Test(string name, Action action) { action(); passed++; Console.WriteLine("PASS " + name); }
    private static long Unix(DateTimeOffset value) { return (long)(value - new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds; }
    private static QuotaSnapshot Snapshot(double remaining)
    {
        return new QuotaSnapshot
        {
            FetchedAt = Now,
            Buckets = new List<QuotaBucket>
            {
                new QuotaBucket { LimitId = "codex", LimitName = "Codex", PlanType = "plus", Primary = Window(remaining) }
            }
        };
    }
    private static QuotaWindow Window(double remaining)
    {
        return new QuotaWindow { UsedPercent = 100 - remaining, WindowDurationMins = 300, ResetsAt = Unix(Now.AddHours(1)) };
    }
    private static void WithStateFile(Action<string> action)
    {
        string directory = Path.Combine(Path.GetTempPath(), "codex-quota-alert-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "quota-alert-state.json");
        try { action(path); }
        finally
        {
            // The fixture creates only files directly in this new, dedicated directory.
            foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }
    private static object[] SavedEntries(string path)
    {
        var saved = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path, Encoding.UTF8));
        return (object[])saved["entries"];
    }

    public static int Main()
    {
        try
        {
            Test("threshold parsing normalizes supported separators percentages duplicates and implicit zero", delegate
            {
                int[] first = QuotaAlertThresholds.Default(); first[0] = 99;
                Check(QuotaAlertThresholds.Default().SequenceEqual(new[] { 20, 10, 5 }), "Default callers must receive independent arrays");
                int[] levels;
                Check(QuotaAlertThresholds.TryParse(" 3% ，30%、15% ; 30%；0\n3 \t", out levels) && levels.SequenceEqual(new[] { 30, 15, 3 }), "Threshold text must normalize descending distinct positive levels");
                Check(QuotaAlertThresholds.TryParse("30 %, 15 %, 3", out levels) && levels.SequenceEqual(new[] { 30, 15, 3 }), "An optional percentage suffix may have adjacent whitespace");
                Check(QuotaAlertThresholds.TryParse("0, 0%", out levels) && levels.Length == 0, "Explicit zero must mean only the implicit exhausted reminder");
                Check(QuotaAlertThresholds.TryParse("1,2,3,4,5,6,7,8,0,8", out levels) && levels.Length == 8, "The limit applies to unique positive thresholds, not implicit zero or duplicates");
            });
            Test("invalid threshold text never becomes a partial custom configuration", delegate
            {
                foreach (string text in new[] { null, "", " \t ", ",，;", "-1", "100", "3.5", "NaN", "10%%", "10x", "10%5", "20 /10", "%20", "2147483648", "1,2,3,4,5,6,7,8,9" })
                {
                    int[] levels;
                    Check(!QuotaAlertThresholds.TryParse(text, out levels), "Invalid text must fail completely: " + text);
                }
            });
            Test("stored JSON arrays and ArrayLists accept only whole numeric thresholds", delegate
            {
                object json = new JavaScriptSerializer().DeserializeObject("[3,30,15.0,0,30]");
                Check(QuotaAlertThresholds.FromStored(json).SequenceEqual(new[] { 30, 15, 3 }), "Numeric JSON arrays must normalize without losing whole-valued JSON numbers");
                Check(QuotaAlertThresholds.FromStored(new ArrayList { (byte)30, 15L, 3m, 0.0 }).SequenceEqual(new[] { 30, 15, 3 }), "ArrayList deserialization must support valid numeric CLR representations");
                Check(QuotaAlertThresholds.FromStored(new int[0]).Length == 0 && QuotaAlertThresholds.FromStored(new ArrayList()).Length == 0, "Stored empty arrays must retain the exhausted-only setting");
                object[] invalid = { null, "30,15,3", 30, new Dictionary<string, object>(), new object[] { 30, "15", 3 }, new object[] { 30, null }, new object[] { true }, new object[] { -1 }, new object[] { 100 }, new object[] { 1.5 }, new object[] { Double.NaN }, new object[] { Double.PositiveInfinity }, new object[] { 20.00000000000000000000000001m }, Enumerable.Range(1, 9).ToArray() };
                foreach (object value in invalid)
                    Check(QuotaAlertThresholds.FromStored(value).SequenceEqual(new[] { 20, 10, 5 }), "Any invalid stored configuration must fall back as a whole");
            });
            Test("threshold formatting and summaries describe normalized custom or exhausted-only settings", delegate
            {
                Check(QuotaAlertThresholds.Format(new[] { 3, 30, 15, 0, 30 }) == "30, 15, 3", "Editor text must use a consistent normalized format");
                Check(QuotaAlertThresholds.Summary(new[] { 3, 30, 15 }) == "30% / 15% / 3%", "Menus must describe the actual positive thresholds");
                Check(QuotaAlertThresholds.Format(new int[0]) == "0" && QuotaAlertThresholds.Summary(new int[0]) == "用尽时", "Exhausted-only settings need an explicit readable representation");
                Check(QuotaAlertThresholds.Format(null) == "20, 10, 5", "Unavailable formatting input must safely use defaults");
            });
            Test("custom 30 15 3 thresholds warn above 25 percent and select only the most urgent crossed level", delegate
            {
                var state = QuotaAlertState.InMemory(); int[] levels = { 30, 15, 3 };
                Check(state.Evaluate(Snapshot(31), "account", Now, levels).Count == 0, "Remaining above the highest custom level must stay silent");
                foreach (var point in new[] { new { Remaining = 30, Threshold = 30 }, new { Remaining = 14, Threshold = 15 }, new { Remaining = 2, Threshold = 3 }, new { Remaining = 0, Threshold = 0 } })
                {
                    Check(state.Evaluate(Snapshot(point.Remaining), "account", Now, levels).Single().Threshold == point.Threshold, "Custom levels must escalate once without replaying less urgent levels");
                    Check(state.Evaluate(Snapshot(point.Remaining), "account", Now, levels).Count == 0, "Repeated custom warnings must stay deduplicated");
                }
                Check(QuotaAlertState.InMemory().Evaluate(Snapshot(2), "account", Now, levels).Single().Threshold == 3, "A first observation across several custom levels must emit only the tightest one");
            });
            Test("recovery follows the highest configured threshold plus five capped at full quota", delegate
            {
                var state = QuotaAlertState.InMemory(); int[] levels = { 30, 15, 3 };
                state.Evaluate(Snapshot(14), "account", Now, levels);
                Check(state.Evaluate(Snapshot(34.9), "account", Now, levels).Count == 0 && state.Evaluate(Snapshot(14), "account", Now, levels).Count == 0, "Custom warnings must not rearm below the dynamic 35% recovery point");
                state.Evaluate(Snapshot(35), "account", Now, levels);
                Check(state.Evaluate(Snapshot(30), "account", Now, levels).Single().Threshold == 30, "Recovery at 35% must rearm the custom 30% warning");
                state = QuotaAlertState.InMemory(); levels = new[] { 99 };
                Check(state.Evaluate(Snapshot(99), "account", Now, levels).Single().Threshold == 99, "High thresholds must remain reachable");
                state.Evaluate(Snapshot(99.9), "account", Now, levels);
                Check(state.Evaluate(Snapshot(99), "account", Now, levels).Count == 0, "Recovery for a 99% level must require full quota");
                state.Evaluate(Snapshot(100), "account", Now, levels);
                Check(state.Evaluate(Snapshot(99), "account", Now, levels).Single().Threshold == 99, "The capped recovery point must rearm at 100%");
            });
            Test("exhausted-only configuration retains zero alerts and a five-percent recovery gap", delegate
            {
                var state = QuotaAlertState.InMemory(); int[] levels = new int[0];
                Check(state.Evaluate(Snapshot(3), "account", Now, levels).Count == 0, "No positive level should warn in exhausted-only mode");
                Check(state.Evaluate(Snapshot(0), "account", Now, levels).Single().Threshold == 0, "Zero remaining must always be an implicit warning");
                state.Evaluate(Snapshot(4.9), "account", Now, levels);
                Check(state.Evaluate(Snapshot(0), "account", Now, new[] { 0 }).Count == 0, "Explicit zero and the empty positive list must share deduplication");
                state.Evaluate(Snapshot(5), "account", Now, levels);
                Check(state.Evaluate(Snapshot(0), "account", Now, levels).Single().Threshold == 0, "Exhausted-only mode must rearm after 5% recovery");
            });
            Test("different custom configurations isolate warning state while normalization preserves it", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(30), "account", Now, new[] { 30, 15, 3 }).Count == 1, "First custom configuration should warn");
                Check(state.Evaluate(Snapshot(30), "account", Now, new[] { 3, 30, 15, 30, 0 }).Count == 0, "Reordering, duplicates and implicit zero must not create a new warning context");
                Check(state.Evaluate(Snapshot(30), "account", Now, new[] { 40, 20, 5 }).Single().Threshold == 40, "A genuinely different configuration must have independent state");
                Check(state.Evaluate(Snapshot(30), "account", Now, new[] { 30, 15, 3 }).Count == 0, "Returning to a prior configuration must retain its suppression");
                Check(state.Evaluate(Snapshot(20), "account", Now, QuotaAlertThresholds.Default()).Single().Threshold == 20, "Default thresholds must remain independent of custom contexts");
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 0, "The legacy overload must share the normalized default context");
            });
            Test("custom warning levels and canonical reset tolerance persist across restart", delegate
            {
                WithStateFile(delegate(string path)
                {
                    int[] levels = { 30, 15, 3 };
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(30), "account", Now, levels).Single().Threshold == 30, "A non-default warning level must persist");
                    var jitter = Snapshot(30); jitter.Buckets[0].Primary.ResetsAt += 5;
                    Check(new QuotaAlertState(path).Evaluate(jitter, "account", Now, new[] { 3, 30, 15, 0 }).Count == 0, "A normalized custom configuration must preserve canonical timestamp tolerance after restart");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(14), "account", Now, levels).Single().Threshold == 15, "A custom escalation must work after loading a non-default persisted level");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(14), "account", Now, levels).Count == 0, "The custom escalation must also stay suppressed after restart");
                });
            });
            Test("normalized default thresholds retain the deployed legacy context hash", delegate
            {
                WithStateFile(delegate(string path)
                {
                    // Golden key produced by the deployed five-field default context for account/codex/plus/primary/300.
                    const string legacyKey = "9986ead8c9a23798383897a702d24321af50c4d565189d51198e0ca922c6f115";
                    File.WriteAllText(path, new JavaScriptSerializer().Serialize(new { version = 1, entries = new[] { new { key = legacyKey, threshold = 20, updatedAt = Now.ToString("o"), resetsAt = Window(20).ResetsAt } } }), Encoding.UTF8);
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(20), "account", Now, new[] { 0, 5, 10, 20, 10 }).Count == 0, "Upgrading to custom threshold support must not repeat a deployed default warning");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(10), "account", Now).Single().Threshold == 10, "Legacy context suppression must still allow genuine escalation");
                });
            });
            Test("invalid direct threshold configurations use default warning semantics", delegate
            {
                foreach (int[] levels in new int[][] { null, new[] { -1 }, new[] { 100 }, Enumerable.Range(1, 9).ToArray() })
                    Check(QuotaAlertState.InMemory().Evaluate(Snapshot(20), "account", Now, levels).Single().Threshold == 20, "Invalid direct arrays must fall back as a complete default configuration");
            });
            Test("inclusive warning levels escalate once per quota window", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(21), "account", Now).Count == 0, "Remaining above 20% must not warn");
                foreach (int level in new[] { 20, 10, 5, 0 })
                {
                    var alerts = state.Evaluate(Snapshot(level), "account", Now);
                    Check(alerts.Count == 1 && alerts[0].Threshold == level && alerts[0].RemainingPercent == level, "Each inclusive boundary must emit only its current urgency");
                    Check(state.Evaluate(Snapshot(level), "account", Now).Count == 0, "Repeated polling must not duplicate an emitted level");
                }
            });
            Test("jumping across warning levels returns only the most urgent level", delegate
            {
                var state = QuotaAlertState.InMemory();
                var low = state.Evaluate(Snapshot(4), "account", Now);
                Check(low.Count == 1 && low[0].Threshold == 5, "A first observation at 4% must not replay 20% and 10% warnings");
                Check(state.Evaluate(Snapshot(18), "account", Now).Count == 0, "A lighter level must not be backfilled after a more urgent one");
                Check(state.Evaluate(Snapshot(2), "account", Now).Count == 0, "Lower remaining within the same level must stay deduplicated");
                Check(state.Evaluate(Snapshot(0), "account", Now).Single().Threshold == 0, "Exhaustion is a separate most urgent transition");
            });
            Test("recovery at 25 percent rearms warnings without threshold chatter", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 1, "Initial warning should emit");
                foreach (double remaining in new[] { 20.1, 24.99, 20.0, 19.9 })
                    Check(state.Evaluate(Snapshot(remaining), "account", Now).Count == 0, "Oscillation below recovery must not rearm the 20% warning");
                Check(state.Evaluate(Snapshot(25), "account", Now).Count == 0, "Recovery itself must not alert");
                Check(state.Evaluate(Snapshot(20), "account", Now).Single().Threshold == 20, "A valid drop after full recovery must warn again");
            });
            Test("unknown reset times retain stable deduplication and recovery", delegate
            {
                var state = QuotaAlertState.InMemory();
                var value = Snapshot(9); value.Buckets[0].Primary.ResetsAt = null;
                Check(state.Evaluate(value, "account", Now).Single().Threshold == 10, "A missing reset timestamp must not disable valid warning percentages");
                Check(state.Evaluate(value, "account", Now.AddMinutes(1)).Count == 0, "A missing timestamp must not create a fresh warning cycle on every poll");
                value.Buckets[0].Primary.UsedPercent = 75;
                Check(state.Evaluate(value, "account", Now).Count == 0, "Unknown-reset recovery should stay silent");
                value.Buckets[0].Primary.UsedPercent = 91;
                Check(state.Evaluate(value, "account", Now).Count == 1, "Unknown-reset recovery must still rearm warnings");
            });
            Test("a changed official reset timestamp starts an isolated quota cycle", delegate
            {
                var state = QuotaAlertState.InMemory();
                var value = Snapshot(4);
                Check(state.Evaluate(value, "account", Now).Count == 1, "First cycle should warn");
                value.Buckets[0].Primary.ResetsAt = Unix(Now.AddHours(2));
                Check(state.Evaluate(value, "account", Now).Single().Threshold == 5, "A new official cycle should have its own warning state");
                Check(state.Evaluate(value, "account", Now).Count == 0, "The new cycle must still deduplicate");
            });
            Test("one-to-five-second reset jitter stays deduplicated across restarts without canonical drift", delegate
            {
                WithStateFile(delegate(string path)
                {
                    long canonical = Window(20).ResetsAt.Value;
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(20), "account", Now).Count == 1, "Initial warning must establish its canonical reset");
                    foreach (int offset in new[] { 1, -1, 5, -5, 1, 0 })
                    {
                        var value = Snapshot(20); value.Buckets[0].Primary.ResetsAt = canonical + offset;
                        Check(new QuotaAlertState(path).Evaluate(value, "account", Now).Count == 0, "Minor official timestamp jitter must not repeat an alert after restart");
                    }
                    Check(Convert.ToInt64(((Dictionary<string, object>)SavedEntries(path).Single())["resetsAt"]) == canonical, "Jitter must not move the stored canonical reset");
                    var actualChange = Snapshot(20); actualChange.Buckets[0].Primary.ResetsAt = canonical + 6;
                    Check(new QuotaAlertState(path).Evaluate(actualChange, "account", Now).Single().Threshold == 20, "A difference greater than five seconds from the canonical time must begin a new cycle");
                    Check(SavedEntries(path).Length == 1, "A window's new cycle must replace its base context entry rather than multiply entries");
                    Check(new QuotaAlertState(path).Evaluate(actualChange, "account", Now).Count == 0, "The new canonical cycle must persist its warning level");
                });
            });
            Test("missing and known reset times preserve warning levels across alternation and restart", delegate
            {
                WithStateFile(delegate(string path)
                {
                    var unknown = Snapshot(4); unknown.Buckets[0].Primary.ResetsAt = null;
                    Check(new QuotaAlertState(path).Evaluate(unknown, "account", Now).Single().Threshold == 5, "A first observation without a reset time should warn once");
                    var known = Snapshot(4);
                    Check(new QuotaAlertState(path).Evaluate(known, "account", Now).Count == 0, "Learning a reset timestamp must not clear a previously emitted level");
                    Check(new QuotaAlertState(path).Evaluate(unknown, "account", Now).Count == 0, "Temporarily missing metadata must not create a fresh alert context");
                    unknown.Buckets[0].Primary.UsedPercent = 100;
                    Check(new QuotaAlertState(path).Evaluate(unknown, "account", Now).Single().Threshold == 0, "A genuinely more urgent usage level must still warn with missing reset metadata");
                    Check(Convert.ToInt64(((Dictionary<string, object>)SavedEntries(path).Single())["resetsAt"]) == known.Buckets[0].Primary.ResetsAt.Value, "Unknown metadata must retain the last known canonical time when escalating");
                    known.Buckets[0].Primary.UsedPercent = 100;
                    Check(new QuotaAlertState(path).Evaluate(known, "account", Now).Count == 0, "The same exhaustion warning must remain suppressed when the timestamp returns");
                });
            });
            Test("a new cycle at a non-warning percentage clears the older cycle's urgency", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(4), "account", Now).Single().Threshold == 5, "Older cycle should reach an urgent level");
                var value = Snapshot(23); value.Buckets[0].Primary.ResetsAt += 6;
                Check(state.Evaluate(value, "account", Now).Count == 0, "A new cycle above the warning range must stay silent");
                value.Buckets[0].Primary.UsedPercent = 80;
                Check(state.Evaluate(value, "account", Now).Single().Threshold == 20, "The new cycle must not inherit an old cycle's 5% suppression");
            });
            Test("missing reset metadata does not revive a canonical cycle that has expired", delegate
            {
                var state = QuotaAlertState.InMemory();
                var value = Snapshot(20); value.Buckets[0].Primary.ResetsAt = Unix(Now.AddSeconds(1));
                Check(state.Evaluate(value, "account", Now).Count == 1, "The original unexpired window should warn");
                value.FetchedAt = Now.AddSeconds(2); value.Buckets[0].Primary.ResetsAt = null; value.Buckets[0].Primary.UsedPercent = 96;
                Check(state.Evaluate(value, "account", Now.AddSeconds(2)).Count == 0, "A missing timestamp after the known reset must wait for official metadata instead of escalating stale cycle usage");
                value.Buckets[0].Primary.ResetsAt = Unix(Now.AddHours(1));
                Check(state.Evaluate(value, "account", Now.AddSeconds(2)).Single().Threshold == 5, "A genuinely new valid official cycle must permit a fresh warning");
            });
            Test("invalid persisted canonical reset times cannot suppress a valid warning", delegate
            {
                WithStateFile(delegate(string path)
                {
                    var serializer = new JavaScriptSerializer();
                    foreach (object invalid in new object[] { -1L, 253402300800L, 1.5, "invalid", true })
                    {
                        new QuotaAlertState(path).Evaluate(Snapshot(20), "account", Now);
                        object[] rows = SavedEntries(path);
                        ((Dictionary<string, object>)rows.Single())["resetsAt"] = invalid;
                        File.WriteAllText(path, serializer.Serialize(new { version = 1, entries = rows }), Encoding.UTF8);
                        Check(new QuotaAlertState(path).Evaluate(Snapshot(20), "account", Now).Count == 1, "Malformed canonical timestamp records must be rejected and repaired");
                    }
                });
            });
            Test("account bucket plan role and duration contexts remain separate", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(20), "account-A", Now).Count == 1, "First account should warn");
                Check(state.Evaluate(Snapshot(20), "account-B", Now).Count == 1, "Another account must not inherit suppression");
                var value = Snapshot(20); value.Buckets[0].LimitId = "review";
                Check(state.Evaluate(value, "account-A", Now).Count == 1, "Another limit bucket must be independent");
                value = Snapshot(20); value.Buckets[0].PlanType = "pro";
                Check(state.Evaluate(value, "account-A", Now).Count == 1, "Another plan context must be independent");
                value = Snapshot(20); value.Buckets[0].Secondary = value.Buckets[0].Primary; value.Buckets[0].Primary = null;
                Check(state.Evaluate(value, "account-A", Now).Count == 1, "Primary and secondary with the same duration must remain independent");
                value = Snapshot(20); value.Buckets[0].Primary.WindowDurationMins = 60;
                Check(state.Evaluate(value, "account-A", Now).Count == 1, "A changed quota duration must be independent");
                value = Snapshot(20); value.Buckets[0].LimitName = "Renamed label";
                Check(state.Evaluate(value, "account-A", Now).Count == 0, "A display label change must not create a new warning context");
            });
            Test("multiple real windows each return one urgent alert with readable labels", delegate
            {
                var state = QuotaAlertState.InMemory();
                var value = Snapshot(20);
                value.Buckets[0].Secondary = Window(9); value.Buckets[0].Secondary.WindowDurationMins = 10080;
                value.Buckets.Add(new QuotaBucket { LimitId = "review", Primary = Window(3), Secondary = null });
                var alerts = state.Evaluate(value, "account", Now);
                Check(alerts.Count == 3 && alerts.Select(x => x.Threshold).OrderBy(x => x).SequenceEqual(new[] { 5, 10, 20 }), "Only the three existing windows must warn");
                Check(alerts.Any(x => x.WindowName == "每周") && alerts.Count(x => x.WindowName == "5 小时") == 2, "Notifications must identify actual durations in Chinese");
                Check(alerts.Single(x => x.LimitId == "review").LimitName == "review", "Missing display labels must fall back to the limit identifier");
                Check(state.Evaluate(value, "account", Now).Count == 0, "All windows must persist independent suppression");
            });
            Test("window labels use days minutes and role fallbacks", delegate
            {
                foreach (var item in new[] { new { Minutes = (int?)2880, Label = "2 天" }, new { Minutes = (int?)90, Label = "90 分钟" }, new { Minutes = (int?)null, Label = "主要额度" } })
                {
                    var value = Snapshot(20); value.Buckets[0].Primary.WindowDurationMins = item.Minutes;
                    Check(QuotaAlertState.InMemory().Evaluate(value, "account", Now).Single().WindowName == item.Label, "User-visible names must describe the server duration");
                }
                var secondary = Snapshot(20); secondary.Buckets[0].Secondary = secondary.Buckets[0].Primary; secondary.Buckets[0].Primary = null; secondary.Buckets[0].Secondary.WindowDurationMins = null;
                Check(QuotaAlertState.InMemory().Evaluate(secondary, "account", Now).Single().WindowName == "其他额度", "An unknown secondary duration should use its readable role");
            });
            Test("missing accounts snapshots buckets and windows cannot produce warnings", delegate
            {
                var state = QuotaAlertState.InMemory();
                foreach (string account in new[] { null, "", " \t " }) Check(state.Evaluate(Snapshot(0), account, Now).Count == 0, "An unverified account identity must not alert");
                Check(state.Evaluate(null, "account", Now).Count == 0, "Missing snapshot must not alert");
                Check(state.Evaluate(new QuotaSnapshot { FetchedAt = Now, Buckets = null }, "account", Now).Count == 0, "Missing bucket collection must not alert");
                var empty = new QuotaSnapshot { FetchedAt = Now }; empty.Buckets.Add(null); empty.Buckets.Add(new QuotaBucket { LimitId = "codex" }); empty.Buckets.Add(new QuotaBucket { Primary = Window(0) });
                Check(state.Evaluate(empty, "account", Now).Count == 0, "Missing windows and bucket identities must not be invented");
            });
            Test("invalid usage and malformed window metadata cannot warn or recover state", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 1, "Initial warning must exist for suppression checks");
                foreach (double? used in new double?[] { null, Double.NaN, Double.PositiveInfinity, Double.NegativeInfinity, -1 })
                {
                    var value = Snapshot(0); value.Buckets[0].Primary.UsedPercent = used;
                    Check(state.Evaluate(value, "account", Now).Count == 0, "Unknown or invalid usage must not warn");
                }
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 0, "Invalid data must not clear a previous warning level");
                foreach (long reset in new[] { -1L, 253402300800L })
                {
                    var value = Snapshot(0); value.Buckets[0].Primary.ResetsAt = reset;
                    Check(state.Evaluate(value, "account", Now).Count == 0, "Invalid timestamps must not become usable cycles");
                }
                foreach (int duration in new[] { -1, 0 })
                {
                    var value = Snapshot(0); value.Buckets[0].Primary.WindowDurationMins = duration;
                    Check(state.Evaluate(value, "account", Now).Count == 0, "Invalid durations must not create alert contexts");
                }
                Check(QuotaAlertState.InMemory().Evaluate(Snapshot(-1), "account", Now).Single().Threshold == 0, "Usage over 100% must clamp remaining to an exhausted window");
            });
            Test("stale future and already-reset data stay silent without rearming", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 1, "Initial warning should exist");
                foreach (double minutes in new[] { -3.01, 5.01 })
                {
                    var expired = Snapshot(30); expired.FetchedAt = Now.AddMinutes(minutes);
                    Check(state.Evaluate(expired, "account", Now).Count == 0, "Stale or implausibly future snapshots must not process recovery");
                }
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 0, "Discarded snapshots must not rearm the previous warning");
                foreach (DateTimeOffset reset in new[] { Now, Now.AddSeconds(-1) })
                {
                    var expired = Snapshot(0); expired.Buckets[0].Primary.ResetsAt = Unix(reset);
                    Check(state.Evaluate(expired, "account", Now).Count == 0, "A quota window waiting for its reset refresh must never alert");
                }
                foreach (double minutes in new[] { -3.0, 5.0 })
                {
                    var boundary = Snapshot(20); boundary.FetchedAt = Now.AddMinutes(minutes);
                    Check(QuotaAlertState.InMemory().Evaluate(boundary, "account", Now).Count == 1, "Exact permitted freshness boundaries must stay valid");
                }
            });
            Test("warning escalation and recovery persist across restarts without account disclosure", delegate
            {
                WithStateFile(delegate(string path)
                {
                    const string account = "private-account@example.test";
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(20), account, Now).Count == 1, "Initial warning should save");
                    Check(!File.ReadAllText(path, Encoding.UTF8).Contains(account) && !File.ReadAllText(path, Encoding.UTF8).Contains("private-account"), "Account identity must not be persisted in clear text");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(20), account, Now).Count == 0, "Restart must retain the last emitted level");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(4), account, Now).Single().Threshold == 5, "A more urgent level after restart must still alert");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(4), account, Now).Count == 0, "The urgent level must also persist");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(25), account, Now).Count == 0, "Recovery should silently clear persistent suppression");
                    Check(new QuotaAlertState(path).Evaluate(Snapshot(20), account, Now).Count == 1, "Recovery must rearm alerts across a later restart");
                    Check(Directory.GetFiles(Path.GetDirectoryName(path)).Length == 1, "Atomic saves must not leave temporary files behind");
                });
            });
            Test("repeated and invalid observations do not rewrite persistent state", delegate
            {
                WithStateFile(delegate(string path)
                {
                    var state = new QuotaAlertState(path);
                    state.Evaluate(Snapshot(20), "account", Now);
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
                    DateTime modified = File.GetLastWriteTimeUtc(path); string content = File.ReadAllText(path, Encoding.UTF8);
                    state.Evaluate(Snapshot(20), "account", Now); state.Evaluate(null, "account", Now);
                    Check(File.GetLastWriteTimeUtc(path) == modified && File.ReadAllText(path, Encoding.UTF8) == content, "Unchanged or missing data must not churn the state file");
                });
            });
            Test("damaged state files recover on a valid warning transition", delegate
            {
                WithStateFile(delegate(string path)
                {
                    foreach (string content in new[] { "not JSON", "[]", "{\"entries\":{}}", "{\"entries\":[null,{}, {\"key\":\"bad\",\"threshold\":5,\"updatedAt\":\"bad\"}]}" })
                    {
                        File.WriteAllText(path, content, Encoding.UTF8);
                        Check(new QuotaAlertState(path).Evaluate(Snapshot(4), "account", Now).Count == 1, "Damaged records must not block a valid warning");
                        Check(SavedEntries(path).Length == 1 && new QuotaAlertState(path).Evaluate(Snapshot(4), "account", Now).Count == 0, "A repaired state must resume persistent deduplication");
                    }
                });
            });
            Test("persistent state remains bounded when many quota contexts are observed", delegate
            {
                WithStateFile(delegate(string path)
                {
                    var value = Snapshot(20); value.Buckets.Clear();
                    for (int i = 0; i < 540; i++) value.Buckets.Add(new QuotaBucket { LimitId = "limit-" + i, Primary = Window(20) });
                    Check(new QuotaAlertState(path).Evaluate(value, "account", Now).Count == 540, "Every independent window in one refresh should retain its own transition");
                    Check(SavedEntries(path).Length == 512, "The persisted deduplication history must be bounded");
                });
            });
            Test("in-memory state performs all transitions without a filesystem path", delegate
            {
                var state = QuotaAlertState.InMemory();
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 1 && state.Evaluate(Snapshot(20), "account", Now).Count == 0, "In-memory state must support warning deduplication");
                state.Evaluate(Snapshot(25), "account", Now);
                Check(state.Evaluate(Snapshot(20), "account", Now).Count == 1, "In-memory state must support recovery without persistence");
                Check(QuotaAlertState.InMemory().Evaluate(Snapshot(20), "account", Now).Count == 1, "Separate memory instances must not read persistent history");
            });
            Console.WriteLine("All " + passed + " quota-alert tests passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL after " + passed + " tests: " + error.Message); return 1; }
    }
}
