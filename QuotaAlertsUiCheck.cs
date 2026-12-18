using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class QuotaAlertsUiCheck
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static Assembly product;
    private static Type widgetType;
    private static Window window;
    private static FieldInfo offline;
    private static int checks;
    private static readonly List<Notice> notices = new List<Notice>();

    private sealed class Notice
    {
        public string Title, Message;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1) { Console.Error.WriteLine("Usage: QuotaAlertsUiCheck.exe <product-exe>"); return 2; }
        Application app = null;
        try
        {
            product = Assembly.LoadFrom(Path.GetFullPath(args[0]));
            widgetType = product.GetType("CodexQuotaWidget.WidgetWindow", true);
            Type settingsType = product.GetType("CodexQuotaWidget.WidgetSettings", true);
            // Do not call WidgetSettings.Load/Save or inspect the user's real settings.
            object settings = Activator.CreateInstance(settingsType);
            FieldInfo enabled = settingsType.GetField("QuotaAlertsEnabled");
            Check((bool)enabled.GetValue(settings), "quota alerts are enabled in newly constructed preferences");
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            window = (Window)Activator.CreateInstance(widgetType, new object[] { settings, true });
            offline = widgetType.GetField("offline", Private);
            widgetType.GetField("quotaAlertNotifier", Private).SetValue(window, new Action<string, string>(delegate(string title, string message)
            { notices.Add(new Notice { Title = title, Message = message }); }));
            Check(!window.IsVisible && widgetType.GetField("tray", Private).GetValue(window) == null,
                "the offline fixture creates neither a visible window nor a real notification icon");
            Console.WriteLine("Assembly: " + product.Location);

            long reset = UnixSeconds(DateTimeOffset.UtcNow.AddHours(4));
            object initial = Single(20, reset);
            widgetType.GetMethod("ApplySnapshot").Invoke(window, new object[] { initial });
            Account("mockaccount");
            Evaluate(initial);
            Check(notices.Count == 0, "offline mode suppresses quota notifications even for a warning snapshot");

            // The state remains the in-memory instance selected by the offline constructor.
            // Only call CheckQuotaAlerts while this guard is lowered; never Show/Refresh/Exit.
            offline.SetValue(window, false);
            Evaluate(initial);
            Check(notices.Count == 1 && Last.Title == "Codex 额度预警"
                && Last.Message.Contains("Codex主额度") && Last.Message.Contains("小时")
                && Last.Message.Contains("剩余 20%") && Last.Message.Contains("北京时间"),
                "a fresh twenty-percent warning includes the bucket, Chinese window name and Beijing reset time");
            Evaluate(initial);
            Check(notices.Count == 1, "repeating the same warning snapshot does not notify again");
            Evaluate(Single(10, reset));
            Check(notices.Count == 2 && Last.Title == "Codex 额度预警" && Last.Message.Contains("剩余 10%"),
                "crossing the ten-percent warning level emits one more urgent notification");
            Evaluate(Single(5, reset));
            Check(notices.Count == 3 && Last.Message.Contains("剩余 5%"),
                "crossing the five-percent warning level emits one notification");
            Evaluate(Single(0, reset));
            Check(notices.Count == 4 && Last.Title == "Codex 额度已用尽" && Last.Message.Contains("额度已用尽"),
                "zero remaining quota uses the exhausted title and message");

            Account("mockaccount-toggle");
            enabled.SetValue(settings, false);
            Evaluate(Single(4, reset));
            Check(notices.Count == 4, "disabling quota alerts suppresses a currently low quota");
            enabled.SetValue(settings, true);
            object current = Single(4, reset);
            Evaluate(current);
            Check(notices.Count == 5 && Last.Message.Contains("剩余 4%")
                && !Last.Message.Contains("剩余 20%") && !Last.Message.Contains("剩余 10%"),
                "reenabling alerts emits only the currently reached warning level");
            Evaluate(current);
            Check(notices.Count == 5, "the current warning remains deduplicated after reenabling");

            Account("mockaccount-stale");
            object stale = Single(2, reset);
            Set(stale, "FetchedAt", DateTimeOffset.UtcNow.AddMinutes(-40));
            Evaluate(stale);
            Check(notices.Count == 5, "an expired snapshot cannot emit quota alerts");
            Account("mockaccount-expired-window");
            Evaluate(Single(0, UnixSeconds(DateTimeOffset.UtcNow.AddMinutes(-1))));
            Check(notices.Count == 5, "an already expired quota window cannot emit an exhausted alert");

            Account("mockaccount-multiple");
            object multiple = Parse("{\"rateLimitsByLimitId\":{"
                + "\"codex\":{\"limitId\":\"codex\",\"limitName\":\"Codex主额度\",\"primary\":" + QuotaWindow(20, 300, reset) + "},"
                + "\"review\":{\"limitId\":\"review\",\"limitName\":\"代码审查额度\",\"secondary\":" + QuotaWindow(10, 10080, reset) + "}}}");
            Evaluate(multiple);
            Check(notices.Count == 6 && Last.Message.Contains("Codex主额度") && Last.Message.Contains("代码审查额度")
                && Last.Message.Contains("小时") && Last.Message.Contains("每周")
                && !Last.Message.Contains("primary") && !Last.Message.Contains("secondary"),
                "multiple warning buckets merge into one notification with Chinese window names");
            Evaluate(multiple);
            Check(notices.Count == 6, "all windows in a merged notification are deduplicated together");

            CheckCustomThresholds(settings, reset);

            Console.WriteLine("All " + checks + " mock quota-alert UI checks passed.");
            Console.WriteLine("No real settings access, notifications, network calls or consume operations were made.");
            return 0;
        }
        catch (Exception error)
        {
            Exception detail = error is TargetInvocationException && error.InnerException != null ? error.InnerException : error;
            Console.Error.WriteLine("FAIL after " + checks + " checks: " + detail.Message);
            return 1;
        }
        finally
        {
            if (window != null)
            {
                // Restore this before Close so cleanup cannot hide, persist or start live work.
                if (offline != null) offline.SetValue(window, true);
                window.Close();
            }
            if (app != null) app.Shutdown();
        }
    }

    private static void CheckCustomThresholds(object settings, long reset)
    {
        FieldInfo thresholds = settings.GetType().GetField("QuotaAlertThresholds");
        Check(ThresholdsAre(settings, 20, 10, 5), "new preferences use the default twenty, ten and five percent thresholds");
        thresholds.SetValue(settings, new int[] { 30, 15, 3 });
        Account("mockaccount-custom-thirty");
        int before = notices.Count;
        Evaluate(Single(30, reset));
        Check(notices.Count == before + 1 && Last.Message.Contains("剩余 30%"),
            "a custom thirty-percent threshold above the old recovery level can notify");

        // Loaded starts real polling unless this is restored before the owner becomes visible.
        offline.SetValue(window, true);
        window.Show();
        thresholds.SetValue(settings, new int[] { 25, 10, 5 });
        bool? saved = RunDialog(delegate(Window dialog)
        {
            TextBox input = Controls<TextBox>(dialog)[0];
            input.Text = "100";
            Click(dialog, "保存");
            Check(dialog.IsVisible && ThresholdsAre(settings, 25, 10, 5)
                && Controls<TextBlock>(dialog).Exists(delegate(TextBlock text) { return text.Visibility == Visibility.Visible && text.Text.Contains("请输入"); }),
                "invalid thresholds keep the dialog open, show an error and preserve the configuration");
            input.Text = "30，15, 3%";
            CaptureDialog(dialog);
            Click(dialog, "保存");
        });
        Check(saved == true && ThresholdsAre(settings, 30, 15, 3),
            "saving mixed Chinese commas and percent signs stores normalized descending thresholds");
        Account("mockaccount-dialog-saved");
        before = notices.Count;
        offline.SetValue(window, false);
        try { Evaluate(Single(29, reset)); }
        finally { offline.SetValue(window, true); }
        Check(notices.Count == before + 1 && Last.Message.Contains("剩余 29%"),
            "quota checks immediately use the threshold list saved by the dialog");

        bool? cancelled = RunDialog(delegate(Window dialog)
        {
            Controls<TextBox>(dialog)[0].Text = "40, 20";
            Click(dialog, "取消");
        });
        Check(cancelled == false && ThresholdsAre(settings, 30, 15, 3), "cancelling edits preserves the saved threshold list");
        cancelled = RunDialog(delegate(Window dialog)
        {
            Click(dialog, "恢复默认");
            string text = Controls<TextBox>(dialog)[0].Text.Replace(" ", "").Replace("%", "");
            Check(text == "20,10,5" && ThresholdsAre(settings, 30, 15, 3),
                "restoring defaults only fills the editor until the user saves");
            Click(dialog, "取消");
        });
        Check(cancelled == false && ThresholdsAre(settings, 30, 15, 3), "cancelling restored defaults does not apply them");

        thresholds.SetValue(settings, new int[0]);
        Account("mockaccount-only-exhausted");
        before = notices.Count;
        offline.SetValue(window, false);
        try
        {
            Evaluate(Single(1, reset));
            Check(notices.Count == before, "an empty nonzero threshold list suppresses positive remaining quota alerts");
            Evaluate(Single(0, reset));
            Check(notices.Count == before + 1 && Last.Title == "Codex 额度已用尽", "an exhausted-only configuration still notifies at zero remaining quota");
        }
        finally { offline.SetValue(window, true); }
    }

    private static bool? RunDialog(Action<Window> action)
    {
        Window dialog = (Window)widgetType.GetMethod("CreateQuotaAlertSettingsDialog", Private).Invoke(window, null);
        Exception failure = null;
        DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        timer.Tick += delegate
        {
            timer.Stop();
            try { action(dialog); }
            catch (Exception error) { failure = error; if (dialog.IsVisible) dialog.DialogResult = false; }
        };
        try
        {
            timer.Start();
            bool? result = dialog.ShowDialog();
            if (failure != null) throw failure;
            return result;
        }
        finally { timer.Stop(); if (dialog.IsVisible) dialog.Close(); }
    }

    private static List<T> Controls<T>(DependencyObject root) where T : DependencyObject
    {
        List<T> controls = new List<T>();
        T match = root as T;
        if (match != null) controls.Add(match);
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            DependencyObject element = child as DependencyObject;
            if (element != null) controls.AddRange(Controls<T>(element));
        }
        return controls;
    }
    private static void Click(Window dialog, string label)
    {
        Button button = Controls<Button>(dialog).Find(delegate(Button value) { return Equals(value.Content, label); });
        if (button == null) throw new Exception("Dialog button missing: " + label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private static bool ThresholdsAre(object settings, params int[] expected)
    {
        int[] actual = (int[])settings.GetType().GetField("QuotaAlertThresholds").GetValue(settings);
        if (actual == null || actual.Length != expected.Length) return false;
        for (int i = 0; i < actual.Length; i++) if (actual[i] != expected[i]) return false;
        return true;
    }
    private static void CaptureDialog(Window dialog)
    {
        dialog.UpdateLayout();
        RenderTargetBitmap bitmap = new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth), (int)Math.Ceiling(dialog.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(dialog);
        PngBitmapEncoder encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(product.Location), "quota-alert-thresholds-preview.png"));
        using (FileStream output = File.Create(path)) encoder.Save(output);
        Console.WriteLine("Preview: " + path);
    }

    private static Notice Last { get { return notices[notices.Count - 1]; } }
    private static void Account(string key) { widgetType.GetField("quotaAccountKey", Private).SetValue(window, key); }
    private static void Evaluate(object snapshot) { widgetType.GetMethod("CheckQuotaAlerts", Private).Invoke(window, new object[] { snapshot }); }
    private static void Set(object model, string field, object value) { model.GetType().GetField(field).SetValue(model, value); }
    private static object Single(double remaining, long reset)
    {
        return Parse("{\"rateLimits\":{\"limitId\":\"codex\",\"limitName\":\"Codex主额度\",\"primary\":" + QuotaWindow(remaining, 300, reset) + "}}");
    }
    private static string QuotaWindow(double remaining, int minutes, long reset)
    {
        return "{\"usedPercent\":" + (100 - remaining).ToString(CultureInfo.InvariantCulture)
            + ",\"windowDurationMins\":" + minutes.ToString(CultureInfo.InvariantCulture)
            + ",\"resetsAt\":" + reset.ToString(CultureInfo.InvariantCulture) + "}";
    }
    private static object Parse(string json)
    {
        return product.GetType("CodexQuotaWidget.QuotaClient", true).GetMethod("Parse", BindingFlags.Public | BindingFlags.Static)
            .Invoke(null, new object[] { json });
    }
    private static long UnixSeconds(DateTimeOffset value) { return (value.UtcTicks - new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks) / TimeSpan.TicksPerSecond; }
    private static void Check(bool condition, string message)
    { if (!condition) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }
}
