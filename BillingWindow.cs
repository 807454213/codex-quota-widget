using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CodexQuotaWidget
{
    // One modal check per user request. There is no connection to the quota refresh timers.
    internal sealed class BillingWindow : Window
    {
        private readonly WebView2 browser = new WebView2();
        private readonly TextBlock status = new TextBlock { Foreground = Brushes.WhiteSmoke, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock address = new TextBlock { Foreground = Brushes.Silver, FontSize = 11 };
        private readonly Button retry = new Button { Content = "登录后继续", MinWidth = 102, Height = 30 };
        private readonly CancellationTokenSource closed = new CancellationTokenSource();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4096 };
        private readonly string plan, profile;
        private readonly Func<string, bool> accountMatches;
        private readonly Action<BillingDate> save;
        private bool busy, initialized, resumeRequested;
        internal event Action<CoreWebView2> BrowserReady;

        internal BillingWindow(string plan, Func<string, bool> accountMatches, Action<BillingDate> save, string profile)
        {
            this.plan = plan; this.accountMatches = accountMatches; this.save = save; this.profile = profile;
            Title = "从 ChatGPT 账单页更新会员日期";
            Width = Math.Min(920, SystemParameters.WorkArea.Width - 32);
            Height = Math.Min(720, SystemParameters.WorkArea.Height - 32);
            MinWidth = 500; MinHeight = 400;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new SolidColorBrush(Color.FromRgb(27, 27, 27));
            var body = new DockPanel();
            var header = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            status.Text = "正在打开专用窗口…";
            address.Margin = new Thickness(0, 4, 0, 0);
            labels.Children.Add(status); labels.Children.Add(address);
            retry.IsEnabled = false;
            retry.Click += async delegate {
                if (busy) { resumeRequested = true; retry.IsEnabled = false; return; }
                await CheckAsync();
            };
            DockPanel.SetDock(retry, Dock.Right); header.Children.Add(retry); header.Children.Add(labels);
            DockPanel.SetDock(header, Dock.Top); body.Children.Add(header); body.Children.Add(browser);
            Content = body;
            Loaded += async delegate {
                if (initialized) return;
                initialized = true;
                try
                {
                    var environment = await CoreWebView2Environment.CreateAsync(null, profile);
                    if (closed.IsCancellationRequested) return;
                    await browser.EnsureCoreWebView2Async(environment);
                    if (closed.IsCancellationRequested) return;
                    Configure(browser.CoreWebView2);
                    if (BrowserReady != null) BrowserReady(browser.CoreWebView2);
                    await CheckAsync();
                }
                catch (Exception)
                {
                    if (!closed.IsCancellationRequested)
                        status.Text = "无法打开 WebView2。请确认已安装 Microsoft Edge WebView2 运行时，或关闭窗口改用手动填写。";
                }
            };
            Closed += delegate { closed.Cancel(); browser.Dispose(); };
        }

        private void Configure(CoreWebView2 core)
        {
            core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e) { e.Handled = true; };
            core.PermissionRequested += delegate(object sender, CoreWebView2PermissionRequestedEventArgs e) { e.State = CoreWebView2PermissionState.Deny; };
            core.DownloadStarting += delegate(object sender, CoreWebView2DownloadStartingEventArgs e) { e.Cancel = true; };
            core.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs e) {
                if (!BillingPage.AllowNavigation(e.Uri)) e.Cancel = true;
            };
            core.SourceChanged += delegate {
                Uri uri;
                address.Text = !closed.IsCancellationRequested && Uri.TryCreate(core.Source, UriKind.Absolute, out uri)
                    && BillingPage.AllowNavigation(core.Source) ? uri.GetLeftPart(UriPartial.Authority) + "    ·    仅本次核对，关闭窗口即停止" : "";
            };
        }

        private async Task<string> ReadVisibleAsync(string url, string script, string message)
        {
            CoreWebView2 core = browser.CoreWebView2;
            status.Text = message;
            retry.IsEnabled = false; resumeRequested = false;
            core.Navigate(url);
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(40))
            {
                await Task.Delay(500, closed.Token);
                closed.Token.ThrowIfCancellationRequested();
                if (resumeRequested && url == BillingPage.AccountUrl)
                {
                    resumeRequested = false; status.Text = message;
                    watch.Restart();
                    core.Navigate(url);
                    continue;
                }
                if (url == BillingPage.AccountUrl && watch.Elapsed.TotalSeconds >= 4)
                {
                    retry.Content = "登录后继续";
                    retry.IsEnabled = true;
                }
                if (!BillingPage.IsPage(core.Source, url))
                {
                    if (watch.Elapsed.TotalSeconds >= 2)
                        status.Text = url == BillingPage.AccountUrl
                            ? "请登录与本机 Codex 相同的账号。登录后如未跳转，请点“登录后继续”。"
                            : "未能进入账单页，请检查登录状态。关闭窗口将保留原记录。";
                    continue;
                }
                string data = await core.ExecuteScriptAsync(script);
                closed.Token.ThrowIfCancellationRequested();
                if (BillingPage.IsPage(core.Source, url) && !String.IsNullOrEmpty(data) && data != "null")
                    return data;
                if (watch.Elapsed.TotalSeconds > 5)
                    status.Text = url == BillingPage.AccountUrl
                        ? "请登录与本机 Codex 相同的账号。登录后如未跳转，请点“登录后继续”。"
                        : "等待当前套餐信息。若页面没有明确日期，可以关闭窗口手动填写。";
            }
            throw new BillingCheckException("尚未读到可核对的页面。请登录后重试，或关闭窗口改用手动填写。");
        }

        private async Task VerifyAccountAsync()
        {
            string data = await ReadVisibleAsync(BillingPage.AccountUrl, BillingPage.AccountScript, "正在核对登录账号…");
            string email = json.Deserialize<string>(data);
            if (String.IsNullOrWhiteSpace(email) || !accountMatches(email))
                throw new BillingCheckException("网页与 Codex 的登录账号或套餐不一致。请切换到同一账号后再试。");
        }

        private async Task CheckAsync()
        {
            if (busy || closed.IsCancellationRequested) return;
            busy = true; retry.IsEnabled = false; retry.Content = "核对中…";
            try
            {
                await VerifyAccountAsync();
                string data = await ReadVisibleAsync(BillingPage.BillingUrl, BillingPage.PlanScript, "正在读取当前套餐的到期或续订日期…");
                string[] fields = json.Deserialize<string[]>(data);
                var result = fields != null && fields.Length == 2
                    ? BillingPage.Parse(fields[0], fields[1], plan, DateTimeOffset.UtcNow) : null;
                if (result == null)
                    throw new BillingCheckException("套餐不匹配或日期不明确，未修改原记录。可关闭窗口后手动填写。");
                // Protect against changing accounts while the billing page is open.
                await VerifyAccountAsync();
                closed.Token.ThrowIfCancellationRequested();
                save(result);
                DialogResult = true;
            }
            catch (BillingCheckException ex) { status.Text = ex.Message; }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (!closed.IsCancellationRequested) status.Text = "核对失败。请检查登录状态、网络和本机写入权限后再试。";
            }
            finally
            {
                busy = false;
                if (!closed.IsCancellationRequested) { retry.Content = "重新核对"; retry.IsEnabled = true; }
            }
        }

        private sealed class BillingCheckException : Exception
        {
            internal BillingCheckException(string message) : base(message) { }
        }
    }

    public sealed partial class WidgetWindow
    {
        private void CheckMembershipOnDemand()
        {
            if (offline || exiting || usingResetCard) return;
            QuotaBucket bucket = SelectedBucket();
            if (!CanEditDate(bucket, currentMembership))
            {
                ShowSettingError("无法核对会员日期", new InvalidOperationException("请先用当前 ChatGPT 账号登录 Codex 并刷新额度。"));
                return;
            }
            string key = currentMembership.AccountKey, plan = bucket.PlanType;
            try
            {
                var dialog = new BillingWindow(plan,
                    email => MembershipReader.MatchesLogin(email, key, plan),
                    delegate(BillingDate date) {
                        if (exiting || !CanEditDate(SelectedBucket(), currentMembership) || key != currentMembership.AccountKey
                            || !String.Equals(plan, SelectedBucket().PlanType, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException();
                        MembershipReader.SaveFromPage(date, key, plan);
                    },
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaWidget", "BillingBrowser"));
                dialog.Owner = this;
                if (dialog.ShowDialog() == true && !exiting) RefreshMembership();
            }
            catch (Exception)
            {
                ShowSettingError("无法打开专用窗口", new InvalidOperationException("请确认 WebView2 文件齐全，或使用手动填写。"));
            }
        }
    }
}
