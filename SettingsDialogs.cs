using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexQuotaWidget
{
    public sealed partial class WidgetWindow
    {
        private Window CreateQuotaAlertSettingsDialog()
        {
            return CreateEditor("自定义预警阈值", "剩余百分比降到这些档位时提醒。", "预警阈值百分比",
                QuotaAlertThresholds.Format(settings.QuotaAlertThresholds),
                "0–99 的整数，最多 8 档，用逗号分隔。\n例如 30, 15, 5。输入 0 则仅在用尽时提醒。",
                "恢复默认", delegate(TextBox input) {
                    input.Text = QuotaAlertThresholds.Format(QuotaAlertThresholds.Default());
                    input.Focus(); input.SelectAll();
                },
                delegate(string text) {
                    int[] values;
                    if (!QuotaAlertThresholds.TryParse(text, out values))
                        throw new InvalidOperationException("请输入 0–99 的整数，最多 8 个非零档位。");
                    int[] previous = settings.QuotaAlertThresholds;
                    settings.QuotaAlertThresholds = values;
                    try { if (!offline) settings.Save(); }
                    catch { settings.QuotaAlertThresholds = previous; throw; }
                });
        }

        private void ShowMembershipSettings()
        {
            QuotaBucket bucket = SelectedBucket();
            if (offline || !CanEditDate(bucket, currentMembership))
            {
                ShowSettingError("暂时无法核对会员日期", new InvalidOperationException("请先用当前 ChatGPT 账号登录 Codex 并刷新额度。"));
                return;
            }
            string key = currentMembership.AccountKey, plan = bucket.PlanType;
            Window editor = CreateMembershipEditor(currentMembership, delegate(string date) {
                if (exiting || !CanEditDate(SelectedBucket(), currentMembership) || key != currentMembership.AccountKey
                    || !String.Equals(plan, SelectedBucket().PlanType, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("登录或额度状态已变化，请刷新后重新核对。");
                MembershipReader.SaveForAccount(date, key, plan);
            });
            if (editor.ShowDialog() == true && !exiting) RefreshMembership();
        }

        private bool CanEditDate(QuotaBucket bucket, MembershipInfo info)
        {
            return bucket != null && !String.IsNullOrWhiteSpace(bucket.PlanType) && info != null
                && !String.IsNullOrWhiteSpace(info.AccountKey) && lastError == null && snapshot != null
                && (DateTimeOffset.UtcNow - snapshot.FetchedAt).TotalMinutes < 3
                && String.Equals(bucket.PlanType, info.PlanType, StringComparison.OrdinalIgnoreCase);
        }

        internal Window CreateMembershipEditor(MembershipInfo info, Action<string> save)
        {
            string initial = info.IsVerified && !info.IsRenewal && info.VerifiedEndDate.HasValue
                ? info.VerifiedEndDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            return CreateEditor("手动填写会员到期日", "请按 ChatGPT 账单页填写可使用至哪一天。", "会员到期日",
                initial, "格式为 YYYY-MM-DD。请核对当前账号。\n仅保存在本机，续费后请重新核对。",
                "打开账单页", delegate(TextBox input) {
                    if (offline || !OpenPublicUrl(MembershipReader.BillingSource))
                        throw new InvalidOperationException("无法打开浏览器，请在 ChatGPT 设置中查看订阅。");
                }, save);
        }

        private Window CreateEditor(string heading, string description, string name, string initial, string help,
            string action, Action<TextBox> onAction, Action<string> onSave)
        {
            Window dialog = new Window { Title = heading, Owner = this, Width = 330, SizeToContent = SizeToContent.Height,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Background = Brushes.Transparent,
                AllowsTransparency = true, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Topmost = Topmost, FontFamily = FontFamily };
            StackPanel body = new StackPanel();
            TextBlock title = Text(heading, 15, Ink); title.FontWeight = FontWeights.SemiBold; body.Children.Add(title);
            TextBlock intro = Text(description, 11, Muted);
            intro.Margin = new Thickness(0, 8, 0, 12); body.Children.Add(intro);
            TextBox input = new TextBox { Text = initial, FontSize = 14, MaxLength = 128,
                Background = Color("#151515"), Foreground = Ink, BorderBrush = Color("#484848"), BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 6, 9, 6), SelectionBrush = Color("#555555"), VerticalContentAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(input, name); body.Children.Add(input);
            TextBlock hint = Text(help, 10, Muted);
            hint.Margin = new Thickness(0, 8, 0, 0); body.Children.Add(hint);
            TextBlock error = Text("", 11, Color("#EF8B8B")); error.Margin = new Thickness(0, 8, 0, 0);
            error.TextWrapping = TextWrapping.Wrap; error.Visibility = Visibility.Collapsed; body.Children.Add(error);
            input.TextChanged += delegate { error.Visibility = Visibility.Collapsed; };
            Action<Exception> showError = delegate(Exception problem) {
                error.Text = problem is InvalidOperationException ? problem.Message : "无法保存，请检查本机登录和设置目录的读写权限。";
                error.Visibility = Visibility.Visible; input.Focus();
            };
            Grid actions = new Grid { Margin = new Thickness(0, 18, 0, 0) };
            actions.ColumnDefinitions.Add(new ColumnDefinition()); actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Button secondary = SmallButton(action, action); secondary.Width = 78; secondary.Height = 31; secondary.FontSize = 11;
            secondary.HorizontalAlignment = HorizontalAlignment.Left;
            secondary.Click += delegate { try { onAction(input); } catch (Exception ex) { showError(ex); } };
            actions.Children.Add(secondary);
            StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal };
            Button cancel = SmallButton("取消", "取消更改"); cancel.Width = 54; cancel.Height = 31; cancel.FontSize = 12;
            cancel.IsCancel = true; cancel.Click += delegate { dialog.DialogResult = false; }; buttons.Children.Add(cancel);
            Button save = SmallButton("保存", "保存更改"); save.Width = 62; save.Height = 31; save.FontSize = 12;
            save.Margin = new Thickness(8, 0, 0, 0); save.Background = Color("#383838"); save.Foreground = Ink; save.IsDefault = true;
            save.Click += delegate {
                try { onSave(input.Text); }
                catch (Exception ex) { showError(ex); return; }
                dialog.DialogResult = true;
            };
            buttons.Children.Add(save); Grid.SetColumn(buttons, 1); actions.Children.Add(buttons); body.Children.Add(actions);
            dialog.Content = new Border { Background = Color("#1D1D1D"), BorderBrush = Color("#424242"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(20), Child = body };
            dialog.Loaded += delegate { input.Focus(); input.SelectAll(); };
            return dialog;
        }
    }
}
