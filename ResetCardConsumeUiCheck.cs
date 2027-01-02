using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexQuotaWidget;

internal static class ResetCardConsumeUiCheck
{
    private const string CardA = "ui-mock-card-a", CardB = "ui-mock-card-b";
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static string output, logPath, statePath;
    private static WidgetWindow widget;
    private static int passed;
    private sealed class FakeState { public int Reads, Consumes; public bool Used; }
    private sealed class ModalProbe { public int Seen; public Exception Error; public DispatcherTimer Timer; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "app-server") return FakeServer();
        output = AppDomain.CurrentDomain.BaseDirectory;
        string caseDirectory = Path.Combine(output, "ui-consume-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(caseDirectory);
        logPath = Path.Combine(caseDirectory, "requests.jsonl"); statePath = Path.Combine(caseDirectory, "state.json");
        string oldLog = Environment.GetEnvironmentVariable("CODEX_UI_FAKE_LOG"), oldState = Environment.GetEnvironmentVariable("CODEX_UI_FAKE_STATE"), oldMode = Environment.GetEnvironmentVariable("CODEX_UI_FAKE_MODE");
        Environment.SetEnvironmentVariable("CODEX_HOME", caseDirectory);
        Environment.SetEnvironmentVariable("CODEX_UI_FAKE_LOG", logPath); Environment.SetEnvironmentVariable("CODEX_UI_FAKE_STATE", statePath);
        var settings = new WidgetSettings { RadarEnabled = false, ShowForecast = false, FollowChatGpt = false, Left = 500, Top = 120 };
        string originalPath = settings.CodexPath;
        settings.CodexPath = Assembly.GetExecutingAssembly().Location;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        widget = new WidgetWindow(settings, true);
        app.MainWindow = widget; widget.Show();
        int result = 1;
        app.Dispatcher.BeginInvoke(new Action(async delegate
        {
            try { await CheckUi(); result = 0; }
            catch (Exception error) { File.WriteAllText(Path.Combine(output, "reset-card-ui-check-result.txt"), "FAIL: " + error + "\nLog: " + logPath, Encoding.UTF8); Console.Error.WriteLine(error); }
            finally
            {
                // Prevent the test path or position ever being persisted to real settings.
                Set("offline", true); settings.CodexPath = originalPath;
                widget.Exit();
            }
        }));
        app.Run();
        Environment.SetEnvironmentVariable("CODEX_UI_FAKE_LOG", oldLog); Environment.SetEnvironmentVariable("CODEX_UI_FAKE_STATE", oldState); Environment.SetEnvironmentVariable("CODEX_UI_FAKE_MODE", oldMode);
        return result;
    }

    private static async Task CheckUi()
    {
        ResetCase("success");
        // The mock writes to this file from a separate process while the UI polls it.
        using (var pending = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            byte[] partial = Encoding.UTF8.GetBytes("{\"method\":\"partial");
            pending.Write(partial, 0, partial.Length); pending.Flush();
            Check(Requests().Count == 0, "incomplete records are not counted or parsed while the writer holds the file");
        }
        ResetCase("success");
        var mixed = QuotaClient.Parse(QuotaJson(false));
        mixed.ResetCards.Insert(0, new ResetCard { Id = "expired", Status = "available", ResetType = "codexRateLimits", ExpiresAt = 1 });
        mixed.ResetCards.Insert(1, mixed.ResetCards[1]);
        widget.ApplySnapshot(mixed); Invoke("ShowResetCards");
        Check(UseButtons().Select(x => ((ResetCard)x.Tag).Id).SequenceEqual(new[] { CardA, CardB }),
            "expired and duplicate details cannot hide another usable card");
        widget.ApplySnapshot(QuotaClient.Parse(QuotaJson(false)));
        Invoke("ShowResetCards");
        await Task.Delay(150);
        Popup popup = Get<Popup>("resetCardsPopup");
        Capture((FrameworkElement)popup.Child, Path.Combine(output, "reset-card-panel-use-preview.png"));
        Check(UseButtons().Count == 2 && UseButtons().All(x => x.IsEnabled), "mock panel shows two usable per-card buttons");
        Set("offline", false);

        ModalProbe cancel = RespondToModal("取消", true);
        ClickCard(CardA);
        await WaitUntil(delegate { return cancel.Seen == 1 && !Get<bool>("usingResetCard"); }, 12000);
        FinishModal(cancel);
        Check(Count("account/rateLimitResetCredit/consume") == 0, "cancel emits no consume request");
        Check(Count("account/rateLimits/read") == 1, "cancel still revalidates the selected card before confirmation");

        ResetCase("success"); widget.ApplySnapshot(QuotaClient.Parse(QuotaJson(false))); Invoke("ShowResetCards");
        ModalProbe confirm = RespondToModal("确认使用", false);
        ClickCard(CardA);
        await WaitUntil(delegate { return Count("account/rateLimitResetCredit/consume") == 1; }, 12000);
        Check(confirm.Seen == 1, "clicking use opens exactly one confirmation dialog");
        Check(Get<bool>("usingResetCard"), "operation stays busy during submission");
        Task duplicateA = (Task)Invoke("UseResetCardAsync", CardA), duplicateB = (Task)Invoke("UseResetCardAsync", CardB);
        await Task.WhenAll(duplicateA, duplicateB);
        Check(UseButtons().All(x => !x.IsEnabled), "all per-card controls stay disabled while submitting");
        await WaitUntil(delegate { return !Get<bool>("usingResetCard"); }, 12000); FinishModal(confirm);
        List<Dictionary<string, object>> requests = Requests();
        var consumes = requests.Where(x => (string)x["method"] == "account/rateLimitResetCredit/consume").ToList();
        Check(consumes.Count == 1, "duplicate entry calls emit only one consume request");
        var parameters = (Dictionary<string, object>)consumes[0]["params"];
        Check((string)parameters["creditId"] == CardA && !String.IsNullOrWhiteSpace((string)parameters["idempotencyKey"]), "confirmed request selects only the clicked card and includes an idempotency key");
        Check(Count("account/rateLimits/read") == 2 && (string)requests.Last()["method"] == "account/rateLimits/read", "completion refreshes official quota/card data after consume");
        Check(Get<QuotaSnapshot>("snapshot").AvailableResetCards == 1 && UseButtons().Count == 1, "post-use panel displays the refreshed server card list");

        ResetCase("unknown-refresh-fails"); widget.ApplySnapshot(QuotaClient.Parse(QuotaJson(false))); Invoke("ShowResetCards");
        ModalProbe uncertain = RespondToModal("确认使用", false); ClickCard(CardA);
        await WaitUntil(delegate { return uncertain.Seen == 1 && !Get<bool>("usingResetCard"); }, 12000); FinishModal(uncertain);
        Check(Count("account/rateLimitResetCredit/consume") == 1, "lost mutation response is not automatically retried");
        Check(Count("account/rateLimits/read") == 2, "uncertain mutation still attempts an official read refresh");
        Check(UseButtons().Count == 2 && UseButtons().All(x => !x.IsEnabled), "failed verification keeps stale available-card buttons disabled");
        Check(Get<TextBlock>("resetCardResult").Text.Contains("尚未确认"), "uncertain result is clearly reported to the user");
        Check(Get<QuotaSnapshot>("snapshot").AvailableResetCards == 2, "unknown result does not fabricate a card deduction");

        string report = "All " + passed + " mock UI checks passed.\nNo real Codex or real consume endpoint was used.\nRequest log for final case: " + logPath;
        File.WriteAllText(Path.Combine(output, "reset-card-ui-check-result.txt"), report, Encoding.UTF8); Console.WriteLine(report);
    }

    private static void ResetCase(string mode)
    {
        Environment.SetEnvironmentVariable("CODEX_UI_FAKE_MODE", mode);
        File.WriteAllText(logPath, "", Encoding.UTF8); File.WriteAllText(statePath, Json.Serialize(new FakeState()), Encoding.UTF8);
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new Exception(message); passed++; Console.WriteLine("PASS " + message); }
    private static T Get<T>(string name) { return (T)typeof(WidgetWindow).GetField(name, Private).GetValue(widget); }
    private static void Set(string name, object value) { typeof(WidgetWindow).GetField(name, Private).SetValue(widget, value); }
    private static object Invoke(string name, params object[] args) { return typeof(WidgetWindow).GetMethod(name, Private).Invoke(widget, args); }
    private static List<Button> UseButtons() { return Get<List<Button>>("resetCardUseButtons"); }
    private static void ClickCard(string id)
    { UseButtons().Single(x => ((ResetCard)x.Tag).Id == id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
    private static async Task WaitUntil(Func<bool> predicate, int timeout)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate()) { if (timer.ElapsedMilliseconds > timeout) throw new TimeoutException("UI test condition timed out"); await Task.Delay(40); }
    }

    private static ModalProbe RespondToModal(string choice, bool screenshot)
    {
        var probe = new ModalProbe(); probe.Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        probe.Timer.Tick += delegate
        {
            Window dialog = widget.OwnedWindows.Cast<Window>().FirstOrDefault(x => x.IsVisible && x.Title == "使用重置卡");
            if (dialog == null) return;
            probe.Timer.Stop(); probe.Seen++;
            try
            {
                Button cancel = Descendants(dialog).OfType<Button>().Single(x => (string)x.Content == "取消");
                Check(cancel.IsDefault && cancel.IsCancel, "confirmation defaults to cancel");
                if (screenshot) Capture(dialog, Path.Combine(output, "reset-card-confirm-preview.png"));
                Descendants(dialog).OfType<Button>().Single(x => (string)x.Content == choice).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch (Exception error) { probe.Error = error; dialog.DialogResult = false; }
        };
        probe.Timer.Start(); return probe;
    }
    private static void FinishModal(ModalProbe probe) { probe.Timer.Stop(); if (probe.Error != null) throw probe.Error; }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        { DependencyObject child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var descendant in Descendants(child)) yield return descendant; }
    }
    private static void Capture(FrameworkElement visual, string destination)
    {
        visual.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling((visual.ActualWidth + visual.Margin.Left + visual.Margin.Right) * 1.5),
            (int)Math.Ceiling((visual.ActualHeight + visual.Margin.Top + visual.Margin.Bottom) * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(visual); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(destination)) encoder.Save(stream);
    }
    private static List<Dictionary<string, object>> Requests()
    {
        if (!File.Exists(logPath)) return new List<Dictionary<string, object>>();
        // The mock app-server appends JSONL while this UI test polls it. A shared
        // snapshot can end in a partial write. Parse only newline-terminated rows.
        using (var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            string text = reader.ReadToEnd();
            int end = text.LastIndexOf('\n');
            if (end < 0) return new List<Dictionary<string, object>>();
            return text.Substring(0, end).Split('\n').Where(x => !String.IsNullOrWhiteSpace(x))
                .Select(x => (Dictionary<string, object>)Json.DeserializeObject(x)).ToList();
        }
    }
    private static int Count(string method) { return Requests().Count(x => (string)x["method"] == method); }

    private static string QuotaJson(bool used)
    {
        long now = (long)(DateTimeOffset.UtcNow - new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds;
        var first = new { id = CardA, status = "available", resetType = "codexRateLimits", grantedAt = now - 3600, expiresAt = now + 86400, title = "界面测试卡 A", description = "仅用于本地 mock 测试" };
        var second = new { id = CardB, status = "available", resetType = "codexRateLimits", grantedAt = now - 7200, expiresAt = now + 172800, title = "界面测试卡 B", description = "仅用于本地 mock 测试" };
        return Json.Serialize(new
        {
            rateLimits = new { limitId = "codex", primary = new { usedPercent = used ? 0 : 56, windowDurationMins = 300, resetsAt = now + 3600 }, secondary = new { usedPercent = 72, windowDurationMins = 10080, resetsAt = now + 86400 } },
            rateLimitResetCredits = new { availableCount = used ? 1 : 2, credits = used ? new object[] { second } : new object[] { first, second } }
        });
    }

    private static int FakeServer()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        string fakeLog = Environment.GetEnvironmentVariable("CODEX_UI_FAKE_LOG"), fakeState = Environment.GetEnvironmentVariable("CODEX_UI_FAKE_STATE"), mode = Environment.GetEnvironmentVariable("CODEX_UI_FAKE_MODE");
        if (String.IsNullOrEmpty(fakeLog) || String.IsNullOrEmpty(fakeState)) return 90;
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            var request = (Dictionary<string, object>)Json.DeserializeObject(line);
            string method = (string)request["method"];
            if (method == "initialize") { Console.WriteLine("{\"id\":1,\"result\":{}}"); continue; }
            if (method == "initialized") continue;
            int id = (int)request["id"];
            File.AppendAllText(fakeLog, Json.Serialize(request) + Environment.NewLine, Encoding.UTF8);
            var state = Json.Deserialize<FakeState>(File.ReadAllText(fakeState, Encoding.UTF8));
            if (method == "account/rateLimits/read")
            {
                state.Reads++; File.WriteAllText(fakeState, Json.Serialize(state), Encoding.UTF8);
                if (mode == "unknown-refresh-fails" && state.Consumes > 0)
                    Console.WriteLine("{\"id\":" + id + ",\"error\":{\"code\":-32000,\"message\":\"mock verification unavailable\"}}");
                else Console.WriteLine("{\"id\":" + id + ",\"result\":" + QuotaJson(state.Used) + "}");
            }
            else if (method == "account/rateLimitResetCredit/consume")
            {
                state.Consumes++; state.Used = true; File.WriteAllText(fakeState, Json.Serialize(state), Encoding.UTF8);
                if (mode == "unknown-refresh-fails") return 0;
                Thread.Sleep(1200); Console.WriteLine("{\"id\":" + id + ",\"result\":{\"outcome\":\"reset\"}}");
            }
            else return 91;
            Console.Out.Flush();
        }
        return 0;
    }
}
