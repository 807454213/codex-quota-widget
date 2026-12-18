using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using CodexQuotaWidget;

internal static class BillingPageTests
{
    private static int passed;
    private static readonly DateTimeOffset Today = new DateTimeOffset(2030, 5, 6, 16, 0, 0, TimeSpan.Zero);
    private const string SampleEmail = "demo@example.test";
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception(label);
        Console.WriteLine("PASS " + label); passed++;
    }
    private static void Parser()
    {
        Check(BillingPage.IsPage(BillingPage.AccountUrl + "?lang=zh-CN", BillingPage.AccountUrl), "account path");
        foreach (string url in new[] {"https://chatgpt.com.evil.test/settings/billing", "http://chatgpt.com/settings/billing",
            "https://outside.test@chatgpt.com/settings/billing", "https://chatgpt.com:8443/settings/billing", "file:///C:/settings/billing"})
            Check(!BillingPage.IsPage(url, BillingPage.BillingUrl) && !BillingPage.AllowNavigation(url), "unsafe top-level destination blocked");
        Check(!BillingPage.IsPage(BillingPage.AccountUrl, BillingPage.BillingUrl) &&
            !BillingPage.IsPage("https://chatgpt.com/settings/billing/other", BillingPage.BillingUrl), "only expected settings routes");
        string phrase = "你的套餐已取消，将不再续订。你可以继续使用 ChatGPT Pro 100，直至 2030年6月7日";
        var date = BillingPage.Parse("ChatGPT Pro 100", phrase, "prolite", Today);
        Check(date != null && !date.IsRenewal && date.DateText == "2030-06-07", "cancelled plan retains explicit end date");
        Check(BillingPage.Parse("ChatGPT Pro 100", phrase, "plus", Today) == null, "different plan rejected");
        Check(BillingPage.Parse("ChatGPT Pro 100", phrase, "pro", Today) == null, "different Pro level rejected");
        var renewal = BillingPage.Parse("ChatGPT Plus", "你的套餐将于 2030年6月9日自动续订。", "plus", Today);
        Check(renewal != null && renewal.IsRenewal && renewal.DateText == "2030-06-09", "Chinese renewal is not expiry");
        Check(BillingPage.Parse("ChatGPT Plus", "Your plan renews on July 8, 2030.", "plus", Today).IsRenewal, "English renewal");
        Check(!BillingPage.Parse("ChatGPT Go", "You can use ChatGPT Go until Jun 9, 2030.", "go", Today).IsRenewal, "English access until");
        foreach (string input in new[] {"2030年6月7日", "发票开具于 2030年6月7日", "你的套餐将于 2030年6月31日到期。",
            "续订已取消", "你的套餐将于 2030年5月6日到期。", "你的套餐将于 2030年7月1日到期。2030年8月1日",
            "Your plan will not renew on July 8, 2030.", "未提供到期时间", "直至 06/07/2030", "直至 2099年1月1日"})
            Check(BillingPage.Parse("ChatGPT Plus", input, "plus", Today) == null, "missing, ambiguous, past or invalid date rejected");
        var user = new MembershipInfo { AccountKey = "example", PlanType = "plus" };
        string record = MembershipReader.CreateRecord(renewal.DateText, "example", "plus", user, Today, "renewal");
        MembershipReader.ApplyVerified(user, record, "plus", Today);
        Check(user.IsVerified && user.IsRenewal && user.FromBillingPage && !record.Contains("@"), "verified renewal reloads without email");
        MembershipReader.ApplyVerified(user, record.Replace("renewal","invalid"), "plus", Today);
        Check(!user.IsVerified && !user.IsRenewal && !user.FromBillingPage, "unknown status not displayed");
    }

    // Real WPF WebView2 with locally fulfilled, no-store documents. No account, payments or live site.
    private static void BrowserCase(string scenario, string profile)
    {
        var future = DateTimeOffset.UtcNow.AddDays(20).ToOffset(TimeSpan.FromHours(8)).Date;
        string date = future.ToString("yyyy年M月d日");
        string expected = future.ToString("yyyy-MM-dd");
        int account = 0, billing = 0, writes = 0;
        bool resumed = false;
        BillingDate result = null;
        var window = new BillingWindow("prolite", email => email == SampleEmail, value => { result = value; writes++; }, profile);
        window.ShowInTaskbar = false;
        bool loaded = false;
        window.BrowserReady += delegate(CoreWebView2 core) {
            loaded = true;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs e) {
                string html = "";
                if (e.ResourceContext == CoreWebView2WebResourceContext.Document && e.Request.Uri == BillingPage.AccountUrl)
                {
                    account++;
                    bool changed = scenario == "different" || (scenario == "switch" && account > 1);
                    string email = changed ? "other@example.test" : SampleEmail;
                    html = "<main><section><div><div>电子邮箱</div><div>与你的账户关联的电子邮箱地址</div><div><span>" + email + "</span></div></div></section></main>";
                    if (scenario == "login" && account == 1) html = "<main>Please sign in</main>";
                }
                else if (e.ResourceContext == CoreWebView2WebResourceContext.Document && e.Request.Uri == BillingPage.BillingUrl)
                {
                    billing++;
                    string phrase = scenario == "renew" ? "你的套餐将于 " + date + " 自动续订。" :
                        scenario == "invalid" ? "发票到期，直至 2030年2月31日" :
                        "你的套餐已取消，将不再续订。你可以继续使用 ChatGPT Pro 100，直至 " + date;
                    html = "<main><div><div><div>ChatGPT Pro 100</div><div><p>" + phrase +
                        "</p></div></div><button>续订套餐</button></div>" +
                        "<section><p>发票 2035年6月7日</p><p>付款邮箱 other@example.test</p></section>" +
                        "<div hidden><div>ChatGPT Plus</div><div><p>可使用至 2031年9月9日</p></div></div></main>";
                }
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8>" + html)),
                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
        };
        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        string lastStatus = "";
        timer.Tick += delegate {
            var header = (DockPanel)((DockPanel)window.Content).Children[0];
            var labels = (StackPanel)header.Children[1];
            lastStatus = ((TextBlock)labels.Children[0]).Text;
            var proceed = (Button)header.Children[0];
            if (scenario == "login" && !resumed && proceed.IsEnabled)
            {
                resumed = true;
                proceed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            if ((scenario == "cancel" && account >= 1) || (lastStatus.Contains("不一致") || lastStatus.Contains("不匹配"))
                || lastStatus.Contains("无法打开") || lastStatus.Contains("核对失败") || watch.Elapsed.TotalSeconds > 18)
                window.Close();
        };
        timer.Start();
        bool? accepted = window.ShowDialog();
        timer.Stop();
        if (!loaded || watch.Elapsed.TotalSeconds > 18 || lastStatus.Contains("核对失败"))
            throw new Exception("WebView2 check " + scenario + " failed: " + lastStatus + " (" + account + "," + billing + ")");
        if (scenario == "valid" || scenario == "renew" || scenario == "login")
        {
            Check(accepted == true && writes == 1 && result.DateText == expected && result.IsRenewal == (scenario == "renew"),
                "visible " + scenario + " page saves once");
            Check(account == (resumed ? 3 : 2) && billing == 1, "account verified before and after one billing read");
            if (scenario == "login") Check(resumed, "initial login waits for the user before continuing");
        }
        else
        {
            Check(accepted != true && writes == 0, scenario + " leaves existing record untouched");
            Check(billing == (scenario == "different" || scenario == "cancel" ? 0 : 1), "no extra billing navigation");
        }
    }

    [STAThread]
    public static int Main()
    {
        try
        {
            Parser();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "billing-test-" + Guid.NewGuid().ToString("N"));
            foreach (string scenario in new[] { "valid", "different", "switch", "invalid", "cancel", "renew", "login" })
                BrowserCase(scenario, root);
            app.Shutdown();
            Console.WriteLine("All " + passed + " on-demand billing checks passed.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
