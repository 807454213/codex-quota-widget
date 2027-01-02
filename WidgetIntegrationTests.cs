using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexQuotaWidget;

internal static class WidgetIntegrationTests
{
    private static int passed;
    private static readonly DateTimeOffset Now = new DateTimeOffset(2032, 6, 1, 16, 0, 0, TimeSpan.Zero);
    private static readonly MembershipInfo Member = new MembershipInfo { AccountKey = "demo", PlanType = "plus" };

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        passed++;
        Console.WriteLine("PASS " + label);
    }

    private static ResetCard Card(string id, int hours)
    {
        return new ResetCard { Id = id, Status = "available", ResetType = "codexRateLimits", ExpiresAt = Now.AddHours(hours).ToUnixTimeSeconds() };
    }

    private static void TestCards(string directory)
    {
        string path = Path.Combine(directory, "alerts.json");
        var state = new QuotaAlertState(path);
        var snapshot = new QuotaSnapshot { FetchedAt = Now, AvailableResetCards = 9, ResetCardDetailsAvailable = true };
        var used = Card("spent", 5); used.Status = "redeemed";
        var other = Card("other", 5); other.ResetType = "unknown";
        var forever = Card("forever", 5); forever.ExpiresAt = null;
        snapshot.ResetCards.AddRange(new[] { Card("demo-card", 24), Card("demo-card", 24), Card("later", 25),
            Card("soon", 1), Card("gone", 0), Card("", 1), used, other, forever });
        Check(state.NewlyExpiringCards(snapshot, "", Now).Count == 0, "anonymous cards cannot trigger alerts");
        Check(state.NewlyExpiringCards(snapshot, "sample-account", Now.AddMinutes(4)).Count == 0, "stale card data ignored");
        Check(state.NewlyExpiringCards(snapshot, "sample-account", Now).SequenceEqual(new[] {
            Now.AddHours(1).ToUnixTimeSeconds(), Now.AddHours(24).ToUnixTimeSeconds() }), "unique available cards only, nearest first, inclusive 24h");
        string text = File.ReadAllText(path);
        Check(!text.Contains("demo-card") && !text.Contains("sample-account"), "reminder records omit card and account identifiers");
        state = new QuotaAlertState(path);
        Check(state.NewlyExpiringCards(snapshot, "sample-account", Now).Count == 0, "restart does not repeat reminders");
        Check(state.NewlyExpiringCards(snapshot, "another-account", Now).Count == 2, "independent accounts");
        snapshot.FetchedAt = Now.AddHours(1);
        Check(state.NewlyExpiringCards(snapshot, "sample-account", snapshot.FetchedAt).Count == 1, "later card enters reminder period");
        snapshot.AvailableResetCards = 0;
        Check(state.NewlyExpiringCards(snapshot, "new", snapshot.FetchedAt).Count == 0, "zero official count suppresses reminders");
        snapshot.Buckets.Add(new QuotaBucket { CreditsBalance = "hidden-balance", LimitName = "secret", PlanType = "demo-plan" });
        string diagnostic = snapshot.ToDiagnosticJson();
        Check(!diagnostic.Contains("demo-card") && !diagnostic.Contains("secret") && !diagnostic.Contains("hidden-balance")
            && !diagnostic.Contains("demo-plan") && diagnostic.Contains("AvailableResetCards"), "diagnostics explicitly omit private fields");
    }

    private static void TestSettings(string directory)
    {
        var settings = new WidgetSettings { CardExpiryAlertsEnabled = false };
        settings.SaveTo(directory);
        string path = Path.Combine(directory, "settings.json");
        Check(File.ReadAllText(path).Contains("\"cardExpiryAlertsEnabled\":false"), "card reminder switch persists");
        Check(!WidgetSettings.LoadFrom(directory).CardExpiryAlertsEnabled, "saved reminder switch reloads");
        File.WriteAllText(path, "{\"left\":\"bad\",\"followChatGpt\":false,\"quotaAlertThresholds\":[40,9]}");
        WidgetSettings loaded = WidgetSettings.LoadFrom(directory);
        Check(Double.IsNaN(loaded.Left) && !loaded.FollowChatGpt && loaded.QuotaAlertThresholds.SequenceEqual(new[] { 40, 9 })
            && loaded.CardExpiryAlertsEnabled, "damaged coordinates do not reset other preferences and old settings upgrade");
        bool failed = false;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { settings.SaveTo(directory); } catch (IOException) { failed = true; }
        }
        Check(failed && Directory.GetFiles(directory, "*.tmp").Length == 0, "write failures propagate and leave no temp files");
        Check(!QuotaClient.IsAbsolutePath(".") && !QuotaClient.IsAbsolutePath("") && !QuotaClient.IsAbsolutePath(@"C:codex.exe")
            && QuotaClient.IsAbsolutePath(@"C:\Tools\codex.exe"), "CLI discovery skips relative PATH entries");
        foreach (var item in new[] { "2032-06-01", "2032-06-31", "2032-6-2", "" })
        {
            bool rejected = false;
            try { MembershipReader.CreateRecord(item, "demo", "plus", Member, Now); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "past Beijing date or invalid date rejected " + item);
        }
        foreach (var identity in new[] { new MembershipInfo { AccountKey = "other", PlanType = "plus" },
            new MembershipInfo { AccountKey = "demo", PlanType = "other" } })
        {
            bool rejected = false;
            try { MembershipReader.CreateRecord("2032-06-02", "demo", "plus", identity, Now); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "account or plan changed during editing");
        }
        string record = MembershipReader.CreateRecord("2032-06-02", "demo", "plus", Member, Now);
        Check(MembershipReader.ApplyVerified(Member, record, "plus", Now).IsVerified, "current Beijing date accepted and reloaded");
    }

    private static IEnumerable<T> Controls<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T) yield return (T)child;
            foreach (T item in Controls<T>(child)) yield return item;
        }
    }

    private static void Click(Window dialog, string label)
    {
        Controls<Button>(dialog).Single(b => (string)b.Content == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Capture(Window window, string name)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * 2), (int)Math.Ceiling(window.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name))) encoder.Save(stream);
    }

    private static void TestWindow()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var settings = new WidgetSettings();
        var window = new WidgetWindow(settings, true);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var bucket = new QuotaBucket { LimitId = "codex", Secondary = new QuotaWindow { UsedPercent = 99.99, WindowDurationMins = 10080 } };
        Check(WidgetWindow.TraySummary(bucket).Contains("每周 剩余 <0.1%"), "tray handles only a weekly quota and small positive amounts");
        bucket.Primary = new QuotaWindow { UsedPercent = 34, WindowDurationMins = 300, ResetsAt = now.AddMinutes(145).ToUnixTimeSeconds() };
        bucket.Secondary.UsedPercent = 18;
        bucket.Secondary.ResetsAt = now.AddHours(82).ToUnixTimeSeconds();
        var snapshot = new QuotaSnapshot { FetchedAt = now, AvailableResetCards = 1, ResetCardDetailsAvailable = true };
        snapshot.Buckets.Add(bucket);
        Check(WidgetWindow.TraySummary(bucket).Contains("66%") && WidgetWindow.TraySummary(bucket).Contains("82%"), "tray includes both visible windows");
        window.ApplySnapshot(snapshot);
        window.ApplyRadarSnapshot(new ResetRadarSnapshot { FetchedAt = now, GeneratedAt = now });
        window.ApplyMembershipInfo(Member);
        window.Show();
        Capture(window, "widget-demo.png");
        var cards = Controls<Button>(window).Single(b => ((string)b.Content ?? "").StartsWith("重置卡", StringComparison.Ordinal));
        Check((string)cards.Content == "重置卡 1", "fresh count is visible without opening the card panel");
        snapshot.FetchedAt = now.AddMinutes(-4);
        bucket.Primary.UsedPercent = 96; bucket.Secondary.UsedPercent = 83;
        window.ApplySnapshot(snapshot);
        Check((string)cards.Content == "重置卡" && Controls<TextBlock>(window).Any(b => b.Text.Contains("数据已过期")),
            "stale status is explicit and does not advertise an old card count");
        Capture(window, "widget-stale.png");
        var oldAmount = Controls<TextBlock>(window).Single(t => t.Text == "4%");
        Check(oldAmount.Foreground.ToString() == "#FFA6ABB1" && ((string)oldAmount.ToolTip).Contains("上次"),
            "expired samples are neutral and identified as historical");
        Check(Controls<TextBlock>(window).Count(t => t.IsVisible && t.Text == "上次记录") == 2,
            "each expired row is marked without relying on color alone");
        snapshot.FetchedAt = now;
        bucket.Primary.ResetsAt = now.AddSeconds(-1).ToUnixTimeSeconds();
        window.ApplySnapshot(snapshot);
        Check(Controls<TextBlock>(window).Any(t=>t.Text=="等待服务器更新") &&
              Controls<TextBlock>(window).Single(t=>t.Text=="4%").Foreground.ToString()=="#FFA6ABB1" &&
              Controls<TextBlock>(window).Single(t=>t.Text=="17%").Foreground.ToString()=="#FFFFC478",
              "only the window past reset loses its live warning color");
        Capture(window,"widget-waiting.png");
        string mixed = WidgetWindow.TrayStatus(bucket, now, false, false);
        Check(mixed.Contains("等待更新") && !mixed.Contains("4%") && mixed.Contains("17%"),"tray suppresses only the expired quota");
        Check(WidgetWindow.TrayStatus(bucket, now, true, false).Contains("过期") &&
              !WidgetWindow.TrayStatus(bucket, now, false, true).Contains("%"),"tray never presents unverified percentages as live");
        bucket.Primary.ResetsAt = DateTimeOffset.UtcNow.AddSeconds(45).ToUnixTimeSeconds();
        window.ApplySnapshot(snapshot);
        Check(Controls<TextBlock>(window).Any(t=>t.Text.EndsWith("秒后重置",StringComparison.Ordinal)),
            "the last minute counts down in seconds");
        Check(Controls<TextBlock>(window).Single(t=>t.Text=="4%").Foreground.ToString()=="#FFFF938B",
            "a refreshed window restores the critical color");
        Capture(window,"widget-countdown.png");
        bucket.Primary.ResetsAt = now.AddMinutes(145).ToUnixTimeSeconds();
        snapshot.FetchedAt = now; bucket.Primary.UsedPercent = 34; bucket.Secondary.UsedPercent = 18;
        window.ApplySnapshot(snapshot);
        var menu = window.CreateSettingsMenu();
        var items = menu.Items.OfType<MenuItem>().ToList();
        var toggle = items.Single(item => (string)item.Header == "重置卡到期前 24 小时提醒");
        Check(toggle.IsChecked && items.Any(item => (string)item.Header == "手动填写会员到期日…"), "settings menu includes both features");
        Check(items.Count(item => (string)item.Header == "从账单页更新会员日期…") == 1, "one on-demand billing entry in the menu");
        toggle.IsChecked = false;
        toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(!settings.CardExpiryAlertsEnabled && settings.QuotaAlertsEnabled, "card menu switch leaves quota alerts alone");
        string saved = null;
        Action<string> save = delegate(string date) { saved = MembershipReader.CreateRecord(date, "demo", "plus", Member, Now); };
        Window dialog = window.CreateMembershipEditor(Member, save);
        dialog.ContentRendered += delegate {
            var input = Controls<TextBox>(dialog).Single();
            Check(input.Text == "2032-06-02", "editor pre-fills the checked date");
            input.Text = "2032-06-16"; Capture(dialog, "membership-demo.png");
            input.Text = "2032-02-31"; Click(dialog, "保存");
            Check(dialog.IsVisible && saved == null && Controls<TextBlock>(dialog).Any(t => t.IsVisible && t.Text.Contains("请输入")), "invalid date stays in editor");
            input.Text = "2032-06-16"; Click(dialog, "保存");
        };
        Check(dialog.ShowDialog() == true && saved.Contains("2032-06-16"), "membership editor saves valid date");
        dialog = window.CreateMembershipEditor(Member, delegate(string date) { throw new Exception("unexpected save"); });
        dialog.ContentRendered += delegate { Click(dialog, "取消"); };
        Check(dialog.ShowDialog() == false, "cancel closes the editor without saving");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        Action<string, object> set = (field, value) => typeof(WidgetWindow).GetField(field, flags).SetValue(window, value);
        settings.RadarEnabled = true; settings.ShowForecast = true;
        var feed = new ResetRadarSnapshot { FetchedAt = Now, GeneratedAt = Now,
            Forecast = new ResetForecast { UpdatedAt = Now, WindowStart = Now.AddMinutes(10), WindowEnd = Now.AddMinutes(20) } };
        feed.Signals.Add(new ResetSignal { Kind = "hint", Id = "274", PostedAt = Now.AddHours(-48),
            SourceUrl = "https://x.com/thsottiaux/status/274", Text = "test message" });
        window.ApplyRadarSnapshot(feed);
        var radar = (TextBlock)typeof(WidgetWindow).GetField("radar", flags).GetValue(window);
        Action<DateTimeOffset> tick = at => typeof(WidgetWindow).GetMethod("RenderRadarAt", flags)
            .Invoke(window, new object[] { at, true });
        Func<string> details = () => ((TextBlock)((ToolTip)radar.ToolTip).Content).Text;
        tick(Now.AddMinutes(-1));
        Check(details().Contains("明日00:10") && details().Contains("test message"), "forecast before Beijing midnight");
        tick(Now);
        Check(details().Contains("今日00:10") && details().Contains("test message"), "unchanged signal still rolls over forecast day");
        tick(Now.AddSeconds(1));
        Check(!details().Contains("test message") && radar.Text.Contains("暂无新消息"), "clock removes a post past 48 hours");
        tick(Now.AddMinutes(20));
        Check(details().Contains("暂无有效预测") && !details().Contains("今日00:10"), "ended forecast disappears on a clock tick");
        tick(Now.AddMinutes(31));
        Check(radar.Text.Contains("暂时不可用"), "clock invalidates a stale radar snapshot");
        var notifications = new List<string>();
        set("quotaAccountKey", "mock");
        set("quotaAlertNotifier", new Action<string, string>((title, message) => notifications.Add(title + message)));
        var card = Card("test", 2); card.ExpiresAt = now.AddHours(3).ToUnixTimeSeconds(); snapshot.ResetCards.Add(card);
        Action evaluate = () => typeof(WidgetWindow).GetMethod("CheckQuotaAlerts", flags).Invoke(window, new object[] { snapshot });
        set("offline", false);
        try
        {
            settings.CardExpiryAlertsEnabled = false; evaluate();
            Check(notifications.Count == 0, "disabled card reminders do not notify");
            settings.CardExpiryAlertsEnabled = true; settings.QuotaAlertsEnabled = false; evaluate(); evaluate();
            Check(notifications.Count == 1 && notifications[0].Contains("1 张重置卡"), "independent card switch and notification deduplication");
            settings.QuotaAlertsEnabled = true; card.Id = "second"; bucket.Primary.UsedPercent = 98; evaluate();
            Check(notifications.Count == 2 && notifications[1].Contains("重置卡") && notifications[1].Contains("剩余 2%"), "simultaneous warnings use one notification");
        }
        finally { set("offline", true); window.Close(); app.Shutdown(); }
    }

    [STAThread]
    public static int Main()
    {
        try
        {
            string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            TestCards(directory); TestSettings(directory); TestWindow();
            Console.WriteLine("All " + passed + " widget integration checks passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
