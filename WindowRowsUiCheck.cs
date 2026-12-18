using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;

internal static class WindowRowsUiCheck
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static Assembly product;
    private static Type widgetType;
    private static Window window;
    private static int checks;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1) { Console.Error.WriteLine("Usage: WindowRowsUiCheck.exe <product-exe>"); return 2; }
        try
        {
            string assemblyPath = Path.GetFullPath(args[0]);
            product = Assembly.LoadFrom(assemblyPath);
            widgetType = product.GetType("CodexQuotaWidget.WidgetWindow", true);
            Type settingsType = product.GetType("CodexQuotaWidget.WidgetSettings", true);
            object settings = Activator.CreateInstance(settingsType);
            // Use isolated preferences; never change flags, paths or persistent state of the real widget.
            string settingsBefore = SettingsContents();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            window = (Window)Activator.CreateInstance(widgetType, new object[] { settings, true });
            Console.WriteLine("Assembly: " + product.Location);

            Apply(Fixture(Week(true), "null"));
            Shape(true, false, false, "primary-only");
            Check(Label(0).Text == "每周", "primary duration label follows the official week window");

            Apply(Fixture("null", Hour()));
            Shape(false, true, false, "secondary-only");

            Apply(Fixture(Week(true), Hour()));
            Shape(true, true, true, "both windows");

            Apply(Fixture("null", "null"));
            Shape(false, false, false, "both windows absent");
            TextBlock status = (TextBlock)widgetType.GetField("status", Private).GetValue(window);
            Check(status.Visibility == Visibility.Visible && status.Text.Contains("服务器暂未提供额度数据"), "empty quota response has an explicit unavailable notice");

            Apply(Fixture(Week(false), "null"));
            Shape(true, false, false, "real window without reset time");
            Check(((TextBlock)ViewField(0, "Countdown")).Text == "官方未提供重置时间", "missing reset time is explicitly attributed to the official response");

            Apply(Fixture(Week(true), Hour()));
            Shape(true, true, true, "refresh 2 windows");
            Apply(Fixture(Week(true), "null"));
            Shape(true, false, false, "refresh 2 to 1 windows");
            Apply(Fixture(Week(true), Hour()));
            Shape(true, true, true, "refresh 1 to 2 windows");

            CheckExactTimeAndRadar(settings);
            CheckRadarReadState(settings);

            window.Close(); window = null;
            Check(SettingsContents() == settingsBefore, "offline regression checks do not modify saved settings");
            Console.WriteLine("All " + checks + " offline quota-row UI checks passed.");
            Console.WriteLine("No network calls or consume operations were made.");
            app.Shutdown(); return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL after " + checks + " checks: " + error.Message);
            return 1;
        }
        finally
        {
            // offline=true for the entire lifetime; close cannot persist position or settings.
            if (window != null) window.Close();
        }
    }

    private static string SettingsContents()
    {
        string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaWidget", "settings.json");
        return File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8) : "<absent>";
    }

    private static void Apply(string json)
    {
        Type client = product.GetType("CodexQuotaWidget.QuotaClient", true);
        object snapshot = client.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { json });
        widgetType.GetMethod("ApplySnapshot").Invoke(window, new object[] { snapshot });
    }

    private static void CheckExactTimeAndRadar(object settings)
    {
        Apply(Fixture("{\"usedPercent\":10,\"windowDurationMins\":300,\"resetsAt\":0}", "null"));
        TextBlock exact = (TextBlock)ViewField(0, "ExactTime"), countdown = (TextBlock)ViewField(0, "Countdown");
        Check(exact.Visibility == Visibility.Visible && exact.Text == "01-01 08:00:00" && Object.ReferenceEquals(exact.Parent, countdown.Parent),
            "exact reset time is visible beside countdown in Beijing MM-dd HH:mm:ss format");
        Apply(Fixture(Week(false), "null"));
        Check(exact.Visibility == Visibility.Collapsed && exact.Text.Length == 0, "missing reset time hides the exact-time label");

        settings.GetType().GetField("RadarEnabled").SetValue(settings, true);
        settings.GetType().GetField("ShowForecast").SetValue(settings, true);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string start = now.AddHours(2).ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm", CultureInfo.InvariantCulture);
        string end = now.AddHours(4).ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm", CultureInfo.InvariantCulture);
        object radarSnapshot = RadarFixture(now, false);
        ApplyRadar(radarSnapshot);
        TextBlock radar = (TextBlock)widgetType.GetField("radar", Private).GetValue(window);
        Check(radar.Text == "Tibo · 暂无新消息" && !radar.Text.Contains(start) && !radar.Text.Contains("预测"),
            "a forecast without a message keeps the main label limited to no new messages");
        string tooltip = TooltipText(radar);
        Check(tooltip.Contains("TiboSay 预测重置") && tooltip.Contains("北京时间") && tooltip.Contains("官方未确认") && tooltip.Contains(start) && tooltip.Contains(end),
            "forecast time and its unconfirmed Beijing-time context appear in the tooltip");

        ApplyRadar(RadarFixture(now, true));
        Check(radar.Text == "Tibo · 有新消息" && TooltipText(radar).Contains("TiboSay 预测重置"),
            "a valid recent message and the forecast coexist without replacing each other");

        SetModel(radarSnapshot, "FetchedAt", now.AddMinutes(-40));
        SetModel(radarSnapshot, "GeneratedAt", now.AddMinutes(-40));
        ApplyRadar(radarSnapshot);
        tooltip = TooltipText(radar);
        Check(radar.Text != "Tibo · 暂无新消息" && !tooltip.Contains("TiboSay 预测重置：") && !tooltip.Contains(start) && !tooltip.Contains(end),
            "an expired feed neither asserts no new messages nor retains the old forecast window");

        settings.GetType().GetField("ShowForecast").SetValue(settings, false);
        ApplyRadar(RadarFixture(now, false));
        tooltip = TooltipText(radar);
        Check(!tooltip.Contains("TiboSay 预测重置") && !tooltip.Contains(start) && !tooltip.Contains(end),
            "disabling forecast hides its time window from the tooltip");
    }

    private static void CheckRadarReadState(object settings)
    {
        settings.GetType().GetField("RadarEnabled").SetValue(settings, true);
        settings.GetType().GetField("ShowForecast").SetValue(settings, true);
        int openCalls = 0;
        bool openSucceeds = false;
        string openedUrl = null;
        widgetType.GetField("radarLinkOpener", Private).SetValue(window, new Func<string, bool>(delegate(string url)
        { openCalls++; openedUrl = url; return openSucceeds; }));
        MethodInfo open = widgetType.GetMethod("OpenRadarSource", Private);
        TextBlock radar = (TextBlock)widgetType.GetField("radar", Private).GetValue(window);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        const string firstPost = "223456789012345", nextPost = "323456789012345";
        ApplyRadar(RadarFixture(now, true, firstPost, "read-ui-first", "planned"));
        Check(radar.Text == "Tibo · 有新消息" && TooltipText(radar).Contains("未读") && openCalls == 0,
            "a new post starts unread without opening its source");

        ToolTip tooltip = (ToolTip)radar.ToolTip;
        tooltip.IsOpen = true;
        string hoverText = TooltipText(radar);
        tooltip.IsOpen = false;
        Check(hoverText.Contains("TiboSay 预测重置") && radar.Text == "Tibo · 有新消息" && openCalls == 0,
            "opening the forecast tooltip does not mark the post read or open a link");

        open.Invoke(window, null);
        Check(openCalls == 1 && openedUrl == "https://x.com/thsottiaux/status/" + firstPost && radar.Text == "Tibo · 有新消息",
            "a failed source opener leaves the selected post unread");
        openSucceeds = true;
        open.Invoke(window, null);
        Check(openCalls == 2 && openedUrl == "https://x.com/thsottiaux/status/" + firstPost
            && radar.Text == "Tibo · 已读" && TooltipText(radar).Contains("已读 · "),
            "successfully opening the source immediately renders the selected post as read");

        ApplyRadar(RadarFixture(now, true, firstPost, "changed-feed-id", "reported"));
        Check(radar.Text == "Tibo · 已读" && openCalls == 2,
            "refreshing the same source post with changed feed identity and kind preserves read state");
        object next = RadarFixture(now, true, nextPost, "read-ui-next", "planned");
        ApplyRadar(next);
        Check(radar.Text == "Tibo · 有新消息" && TooltipText(radar).Contains("未读") && openCalls == 2,
            "a different source post becomes unread after the previous post was read");
        ApplyRadar(RadarFixture(now, false));
        Check(radar.Text == "Tibo · 暂无新消息", "a fresh feed with no active post renders no new messages");

        SetModel(next, "FetchedAt", now.AddMinutes(-40));
        SetModel(next, "GeneratedAt", now.AddMinutes(-40));
        ApplyRadar(next);
        open.Invoke(window, null);
        SetModel(next, "FetchedAt", now); SetModel(next, "GeneratedAt", now);
        ApplyRadar(next);
        Check(openCalls == 3 && openedUrl == "https://tibosay.com" && radar.Text == "Tibo · 有新消息",
            "opening the fallback for a stale feed does not mark its post read");
    }

    private static object RadarFixture(DateTimeOffset now, bool includeSignal, string postId = "123456789012345",
        string signalId = "offline-ui-check", string kind = "planned")
    {
        object snapshot = Activator.CreateInstance(product.GetType("CodexQuotaWidget.ResetRadarSnapshot", true));
        SetModel(snapshot, "FetchedAt", now); SetModel(snapshot, "GeneratedAt", now);
        object forecast = Activator.CreateInstance(product.GetType("CodexQuotaWidget.ResetForecast", true));
        SetModel(forecast, "WindowStart", now.AddHours(2)); SetModel(forecast, "WindowEnd", now.AddHours(4)); SetModel(forecast, "UpdatedAt", now);
        SetModel(snapshot, "Forecast", forecast);
        if (includeSignal)
        {
            object signal = Activator.CreateInstance(product.GetType("CodexQuotaWidget.ResetSignal", true));
            SetModel(signal, "Id", signalId); SetModel(signal, "Kind", kind);
            SetModel(signal, "Text", "A reset will happen soon.");
            SetModel(signal, "SourceUrl", "https://x.com/thsottiaux/status/" + postId);
            SetModel(signal, "PostedAt", now.AddHours(-1)); SetModel(signal, "ScheduledFor", now.AddHours(1));
            ((IList)snapshot.GetType().GetField("Signals").GetValue(snapshot)).Add(signal);
        }
        return snapshot;
    }

    private static void SetModel(object model, string name, object value) { model.GetType().GetField(name).SetValue(model, value); }
    private static void ApplyRadar(object snapshot) { widgetType.GetMethod("ApplyRadarSnapshot").Invoke(window, new object[] { snapshot }); }
    private static string TooltipText(TextBlock owner)
    {
        string text = owner.ToolTip as string;
        if (text != null) return text;
        ToolTip tooltip = owner.ToolTip as ToolTip;
        TextBlock content = tooltip == null ? null : tooltip.Content as TextBlock;
        return content != null ? content.Text : tooltip == null ? "" : tooltip.Content as string ?? "";
    }

    private static List<object> Views()
    {
        var list = new List<object>();
        foreach (object value in (IEnumerable)widgetType.GetField("views", Private).GetValue(window)) list.Add(value);
        return list;
    }

    private static object ViewField(int index, string field)
    {
        object view = Views()[index];
        return view.GetType().GetField(field, BindingFlags.Public | BindingFlags.Instance).GetValue(view);
    }

    private static TextBlock Label(int index) { return (TextBlock)ViewField(index, "Label"); }
    private static StackPanel Row(int index) { return (StackPanel)((Grid)Label(index).Parent).Parent; }

    private static Border Divider()
    {
        FieldInfo declared = widgetType.GetField("quotaDivider", Private);
        if (declared != null) return (Border)declared.GetValue(window);
        // The old executable has an anonymous divider; locating it lets the same check prove the regression.
        StackPanel body = (StackPanel)Row(0).Parent;
        foreach (UIElement child in body.Children)
        { Border border = child as Border; if (border != null && border.Height == 1) return border; }
        throw new InvalidOperationException("Quota divider could not be located");
    }

    private static void Shape(bool primary, bool secondary, bool divider, string name)
    {
        Check((Row(0).Visibility == Visibility.Visible) == primary, name + ": primary row visibility");
        Check((Row(1).Visibility == Visibility.Visible) == secondary, name + ": secondary row visibility");
        Check((Divider().Visibility == Visibility.Visible) == divider, name + ": divider visibility");
    }

    private static void Check(bool condition, string name)
    { if (!condition) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
    private static string Fixture(string primary, string secondary)
    { return "{\"rateLimits\":{\"limitId\":\"codex\",\"primary\":" + primary + ",\"secondary\":" + secondary + "}}"; }
    private static string Week(bool reset)
    { return "{\"usedPercent\":92,\"windowDurationMins\":10080,\"resetsAt\":" + (reset ? "1796111555" : "null") + "}"; }
    private static string Hour()
    { return "{\"usedPercent\":10,\"windowDurationMins\":300,\"resetsAt\":1796111555}"; }
}
