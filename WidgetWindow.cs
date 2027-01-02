using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CodexQuotaWidget
{
    public sealed partial class WidgetWindow : Window
    {
        private const string RadarSourceNote = "来源：TiboSay 采集并转录 Tibo 的 X 帖子；采集可能延迟或漏报。";
        private static readonly Brush Ink = Color("#ECECEC");
        private static readonly Brush Muted = Color("#A6ABB1");
        private static readonly Brush Healthy = Color("#83DCC4");
        private static readonly Brush Caution = Color("#FFC478");
        private static readonly Brush Critical = Color("#FF938B");
        private static readonly Brush Idle = Color("#787F85");
        private readonly WidgetSettings settings;
        private readonly bool offline;
        private readonly QuotaClient client = new QuotaClient();
        private readonly ResetRadarClient radarClient = new ResetRadarClient();
        private readonly ResetRadarState radarState;
        private readonly QuotaAlertState quotaAlertState;
        private Action<string, string> quotaAlertNotifier;
        private string quotaAccountKey;
        private MembershipInfo currentMembership;
        private Func<string, bool> radarLinkOpener = OpenPublicUrl;
        private readonly List<WindowView> views = new List<WindowView>();
        private readonly DispatcherTimer clock = new DispatcherTimer();
        private readonly DispatcherTimer poll = new DispatcherTimer();
        private readonly DispatcherTimer radarPoll = new DispatcherTimer();
        private QuotaSnapshot snapshot;
        private ResetRadarSnapshot radarSnapshot;
        private ComboBox buckets;
        private Border quotaDivider;
        private Border radarUnreadDot;
        private StackPanel radarLine;
        private TextBlock status, health, radar, membership;
        private Button refresh, resetCardsButton;
        private Popup resetCardsPopup;
        private TextBlock resetCardsAmount, resetCardsSync, resetCardResult;
        private StackPanel resetCardsExpirySection, resetCardRows;
        private readonly List<Button> resetCardUseButtons = new List<Button>();
        private bool usingResetCard;
        private string resetCardNotice;
        private Forms.NotifyIcon tray;
        private bool refreshing, exiting;
        private string lastError;
        private bool radarRefreshing;
        private ResetSignal displayedSignal;
        private DateTime displayedForecastDay;
        private DateTimeOffset? lastSyncTime;
        private string lastSyncTip;
        private string radarError;
        private DateTimeOffset nextExpiryRefresh = DateTimeOffset.MinValue;

        private sealed class WindowView
        {
            public TextBlock Label, Amount, Countdown, ExactTime;
            public Border ProgressTrack, ProgressFill;
            public StackPanel Row;
            public QuotaWindow Window;
            public TextBlock RecordLabel;
            public bool? Historical;
        }

        public bool IsRefreshing { get { return refreshing; } }

        public WidgetWindow(WidgetSettings settings, bool offline = false)
        {
            this.settings = settings;
            this.offline = offline;
            radarState = offline ? ResetRadarState.InMemory() : new ResetRadarState();
            quotaAlertState = offline ? QuotaAlertState.InMemory() : new QuotaAlertState();
            quotaAlertNotifier = ShowQuotaNotification;
            Title = "Codex 额度小组件";
            Width = 286;
            SizeToContent = SizeToContent.Height;
            MaxHeight = Math.Max(210, SystemParameters.WorkArea.Height - 24);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = settings.Topmost;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = !Double.IsNaN(settings.Left) ? settings.Left : SystemParameters.WorkArea.Right - Width - 24;
            Top = !Double.IsNaN(settings.Top) ? settings.Top : SystemParameters.WorkArea.Top + 48;
            Content = BuildContent();
            Loaded += OnLoaded;
            Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (!exiting && !offline) { e.Cancel = true; Hide(); SavePosition(); return; }
                SavePosition(); clock.Stop(); poll.Stop(); radarPoll.Stop();
                if (tray != null) tray.Dispose();
            };
            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Escape && !offline) Hide();
                if (e.Key == Key.F5) { e.Handled = true; RefreshAll(); }
            };
            clock.Interval = TimeSpan.FromSeconds(1);
            clock.Tick += delegate { UpdateClock(); };
            poll.Interval = TimeSpan.FromSeconds(60);
            poll.Tick += delegate { BeginRefresh(); };
            radarPoll.Interval = TimeSpan.FromMinutes(5);
            radarPoll.Tick += delegate { BeginRadarRefresh(); };
            if (!offline) BuildTray();
        }

        private static Brush Color(string hex)
        {
            return (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        }

        private static TextBlock Text(string text, double size, Brush brush)
        {
            return new TextBlock { Text = text, FontSize = size, Foreground = brush,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        }

        private static Button SmallButton(string label, string tooltip)
        {
            Button button = new Button { Content = label, Width = 25, Height = 25,
                FontSize = 17, Foreground = Muted, Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand, ToolTip = tooltip,
                Padding = new Thickness(0), FocusVisualStyle = null };
            ControlTemplate template = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            FrameworkElementFactory content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content); template.VisualTree = border;
            Trigger hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Button.BackgroundProperty, Color("#2A2A2A")));
            hover.Setters.Add(new Setter(Button.ForegroundProperty, Ink));
            template.Triggers.Add(hover);
            Trigger focus = new Trigger { Property = Button.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Button.BackgroundProperty, Color("#304943")));
            focus.Setters.Add(new Setter(Button.ForegroundProperty, Ink));
            template.Triggers.Add(focus); button.Template = template;
            System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
            return button;
        }

        private UIElement BuildContent()
        {
            Border outer = new Border { Margin = new Thickness(8), Background = Color("#181818"),
                BorderBrush = Color("#343434"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 12, 16, 15),
                Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.25, Color = Colors.Black } };
            ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            StackPanel body = new StackPanel(); scroll.Content = body; outer.Child = scroll;

            Grid header = new Grid { Margin = new Thickness(0, 0, 0, 9) };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel brand = new StackPanel { Orientation = Orientation.Horizontal, Cursor = Cursors.SizeAll };
            brand.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                if (e.ClickCount == 1) { try { DragMove(); SavePosition(); } catch (InvalidOperationException) { } }
            };
            TextBlock name = Text("Codex", 13, Ink); name.FontWeight = FontWeights.SemiBold;
            brand.Children.Add(name);
            TextBlock caption = Text("剩余额度", 10, Muted); caption.Margin = new Thickness(7, 1, 0, 0); brand.Children.Add(caption);
            health = Text("●", 8, Idle); health.Margin = new Thickness(6, 0, 0, 0);
            health.ToolTip = "正在连接 Codex"; brand.Children.Add(health); header.Children.Add(brand);
            StackPanel actions = new StackPanel { Orientation = Orientation.Horizontal };
            resetCardsButton = SmallButton("重置卡", "查看可用重置卡"); resetCardsButton.FontSize = 10;
            resetCardsButton.Width = 60; resetCardsButton.Margin = new Thickness(0, 0, 4, 0);
            resetCardsButton.Background = Color("#292C2E");
            System.Windows.Automation.AutomationProperties.SetName(resetCardsButton, "查看可用重置卡");
            resetCardsButton.Click += delegate { ShowResetCards(); }; actions.Children.Add(resetCardsButton);
            refresh = SmallButton("↻", "刷新（F5）"); refresh.FontSize = 19;
            refresh.Click += delegate { RefreshAll(); }; actions.Children.Add(refresh);
            Button menu = SmallButton("⋯", "设置与退出"); menu.Click += delegate { ShowMenu(menu); };
            actions.Children.Add(menu); Grid.SetColumn(actions, 1); header.Children.Add(actions); body.Children.Add(header);

            buckets = new ComboBox { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 9),
                MinHeight = 26, FontSize = 11, DisplayMemberPath = "Content", HorizontalContentAlignment = HorizontalAlignment.Left };
            buckets.SelectionChanged += BucketChanged; body.Children.Add(buckets);
            body.Children.Add(BuildWindowRow("主要额度"));
            quotaDivider = new Border { Height = 1, Background = Color("#2A2A2A"), Margin = new Thickness(0, 8, 0, 8), Visibility = Visibility.Collapsed };
            body.Children.Add(quotaDivider);
            body.Children.Add(BuildWindowRow("其他额度"));
            status = Text("", 10, Color("#B3B3B3")); status.Visibility = Visibility.Collapsed;
            status.Margin = new Thickness(0, 10, 0, 0); body.Children.Add(status);
            radar = Text("重置雷达 · 等待检查", 9, Muted);
            radarLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0),
                Background = Brushes.Transparent, Cursor = Cursors.Hand };
            radarLine.Children.Add(radar);
            radarUnreadDot = new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(2.5),
                Background = Color("#EF6464"), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed };
            radarLine.Children.Add(radarUnreadDot);
            radarLine.MouseLeftButtonUp += delegate { OpenRadarSource(); };
            body.Children.Add(radarLine); RenderRadar();
            membership = Text("会员到期 · 待核对", 9, Muted);
            membership.Margin = new Thickness(0, 5, 0, 0); body.Children.Add(membership);
            ApplyMembershipInfo(offline ? null : MembershipReader.Read());
            return outer;
        }

        private void ShowResetCards()
        {
            if (resetCardsPopup == null)
            {
                StackPanel content = new StackPanel();
                content.Children.Add(Text("可用重置卡", 11, Muted));
                resetCardsAmount = Text("暂未获取", 23, Ink);
                resetCardsAmount.FontWeight = FontWeights.Medium;
                resetCardsAmount.Margin = new Thickness(0, 5, 0, 8); content.Children.Add(resetCardsAmount);
                resetCardsExpirySection = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
                TextBlock expiryCaption = Text("到期时间 · 北京时间", 9, Muted);
                expiryCaption.Margin = new Thickness(0, 0, 0, 3); resetCardsExpirySection.Children.Add(expiryCaption);
                resetCardRows = new StackPanel();
                resetCardsExpirySection.Children.Add(new ScrollViewer { Content = resetCardRows, MaxHeight = 180,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
                content.Children.Add(resetCardsExpirySection);
                resetCardResult = Text("", 10, Color("#C3C3C3"));
                resetCardResult.Margin = new Thickness(0, 0, 0, 8); content.Children.Add(resetCardResult);
                resetCardsSync = Text("", 9, Muted); content.Children.Add(resetCardsSync);
                Border panel = new Border { Background = Color("#1D1D1D"), BorderBrush = Color("#3A3A3A"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(15, 12, 15, 12), MinWidth = 230, MaxWidth = 255,
                    Margin = new Thickness(6), Child = content,
                    Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.3, Color = Colors.Black } };
                resetCardsPopup = new Popup { Child = panel, PlacementTarget = resetCardsButton,
                    Placement = PlacementMode.Bottom, HorizontalOffset = -180, VerticalOffset = 2,
                    AllowsTransparency = true, StaysOpen = false };
                IsVisibleChanged += delegate { if (!IsVisible) resetCardsPopup.IsOpen = false; };
            }
            BuildResetCardRows(); RenderResetCards(); resetCardsPopup.IsOpen = true;
            if (!offline && (snapshot == null || !snapshot.AvailableResetCards.HasValue
                || (DateTimeOffset.UtcNow - snapshot.FetchedAt).TotalSeconds >= 60)) BeginRefresh();
        }

        private void RenderResetCards()
        {
            int? count = snapshot == null ? null : snapshot.AvailableResetCards;
            bool fresh = snapshot != null && lastError == null && (DateTimeOffset.UtcNow - snapshot.FetchedAt).TotalMinutes < 3;
            string cardLabel = !fresh || !count.HasValue ? "重置卡" : "重置卡 " + (count.Value > 99 ? "99+" : count.Value.ToString(CultureInfo.InvariantCulture));
            if (!Object.Equals(resetCardsButton.Content, cardLabel))
            {
                resetCardsButton.Content = cardLabel;
                resetCardsButton.Foreground = fresh && count > 0 ? Healthy : Muted;
            }
            string cardTip = fresh && count.HasValue ? "查看可用重置卡（" + count.Value.ToString(CultureInfo.InvariantCulture) + " 张）" : "查看重置卡 · 数量待同步";
            if (!Object.Equals(resetCardsButton.ToolTip, cardTip))
            {
                resetCardsButton.ToolTip = cardTip;
                System.Windows.Automation.AutomationProperties.SetName(resetCardsButton, cardTip);
            }
            if (resetCardsAmount == null) return;
            resetCardsAmount.Text = count.HasValue ? count.Value.ToString(CultureInfo.InvariantCulture) + " 张" : snapshot == null ? "暂未获取" : "暂未提供";
            foreach (Button button in resetCardUseButtons)
            { button.IsEnabled = CanUseResetCard(button.Tag as ResetCard); button.Opacity = button.IsEnabled ? 1 : 0.35; }
            resetCardResult.Text = resetCardNotice ?? "";
            resetCardResult.Visibility = String.IsNullOrEmpty(resetCardNotice) ? Visibility.Collapsed : Visibility.Visible;
            string updated = snapshot == null ? "" : snapshot.FetchedAt.ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            resetCardsSync.Text = usingResetCard ? "正在处理，请稍候…" : refreshing ? "正在同步…" : snapshot == null ? "点击 ↻ 重新获取" : lastError != null ? "同步失败 · 上次更新 " + updated
                : (DateTimeOffset.UtcNow - snapshot.FetchedAt).TotalMinutes >= 3 ? "数据待更新 · 上次 " + updated : "Codex 账户 · 更新于 " + updated;
            resetCardsSync.ToolTip = "数量和到期时间来自 Codex 官方账户接口，随额度每 60 秒同步。时间为北京时间。";
        }

        private static string ResetCardExpiry(ResetCard card)
        {
            DateTimeOffset? expires = card.ExpiresAt.HasValue ? ResetTime(card.ExpiresAt.Value) : null;
            if (expires.HasValue)
            {
                try { return expires.Value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " 到期"; }
                catch (ArgumentOutOfRangeException) { }
            }
            return card.DoesNotExpire ? "无到期限制" : "官方未提供到期时间";
        }

        private static bool CurrentCard(ResetCard card, DateTimeOffset now)
        {
            return card != null && String.Equals(card.Status, "available", StringComparison.OrdinalIgnoreCase)
                && !String.IsNullOrWhiteSpace(card.Id) && card.ResetType == "codexRateLimits"
                && (!card.ExpiresAt.HasValue || ResetTime(card.ExpiresAt.Value) > now);
        }

        private bool CanUseResetCard(ResetCard card)
        {
            return card != null && !usingResetCard && !refreshing && !exiting && lastError == null
                && snapshot != null && snapshot.AvailableResetCards > 0
                && (DateTimeOffset.UtcNow - snapshot.FetchedAt).TotalMinutes < 3
                && CurrentCard(card, DateTimeOffset.UtcNow);
        }

        private void BuildResetCardRows()
        {
            if (resetCardRows == null) return;
            resetCardRows.Children.Clear(); resetCardUseButtons.Clear();
            int? count = snapshot == null ? null : snapshot.AvailableResetCards;
            List<ResetCard> cards = new List<ResetCard>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (snapshot != null && snapshot.ResetCards != null)
                foreach (ResetCard card in snapshot.ResetCards)
                {
                    if (!CurrentCard(card, now) || !seenIds.Add(card.Id)) continue;
                    cards.Add(card);
                }
            cards.Sort(delegate(ResetCard a, ResetCard b) { return (a.ExpiresAt ?? Int64.MaxValue).CompareTo(b.ExpiresAt ?? Int64.MaxValue); });
            int shown = count.HasValue ? Math.Min(count.Value, cards.Count) : cards.Count;
            for (int i = 0; i < shown; i++)
            {
                ResetCard card = cards[i];
                Grid row = new Grid { Margin = new Thickness(0, 1, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                TextBlock expiry = Text((i + 1).ToString(CultureInfo.InvariantCulture) + " · " + ResetCardExpiry(card), 10, Color("#C3C3C3"));
                expiry.Margin = new Thickness(0, 0, 8, 0); row.Children.Add(expiry);
                Button use = SmallButton("使用", "使用这张卡，下一步需要确认");
                use.Width = 36; use.Height = 25; use.FontSize = 10; use.Background = Color("#303030"); use.Tag = card;
                use.IsEnabled = CanUseResetCard(card);
                System.Windows.Automation.AutomationProperties.SetName(use, "使用第 " + (i + 1).ToString(CultureInfo.InvariantCulture) + " 张重置卡");
                use.Click += async delegate { await UseResetCardAsync(card.Id); };
                resetCardUseButtons.Add(use); Grid.SetColumn(use, 1); row.Children.Add(use); resetCardRows.Children.Add(row);
            }
            if (count.HasValue && count.Value > shown && shown > 0)
                resetCardRows.Children.Add(Text("其余 " + (count.Value - shown).ToString(CultureInfo.InvariantCulture) + " 张 · 官方未提供详情", 10, Muted));
            if (shown == 0) resetCardRows.Children.Add(Text("官方未提供详情", 10, Muted));
            resetCardsExpirySection.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private Window CreateResetCardConfirmation(ResetCard card)
        {
            Window dialog = new Window { Title = "使用重置卡", Owner = this, Width = 310, SizeToContent = SizeToContent.Height,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Background = Brushes.Transparent,
                AllowsTransparency = true, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Topmost = Topmost, FontFamily = FontFamily };
            StackPanel body = new StackPanel();
            TextBlock title = Text("使用这张重置卡？", 15, Ink); title.FontWeight = FontWeights.SemiBold; body.Children.Add(title);
            TextBlock detail = Text((String.IsNullOrWhiteSpace(card.Title) ? "" : card.Title + "\n") + ResetCardExpiry(card) + "（北京时间）", 11, Muted);
            detail.Margin = new Thickness(0, 10, 0, 12); body.Children.Add(detail);
            body.Children.Add(Text("将使用这张卡申请重置当前 Codex 账号的额度。重置成功后会消耗这张卡。", 12, Ink));
            StackPanel actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0) };
            Button cancel = SmallButton("取消", "取消使用"); cancel.Width = 62; cancel.Height = 31; cancel.FontSize = 12;
            cancel.IsCancel = true; cancel.IsDefault = true; cancel.Click += delegate { dialog.DialogResult = false; }; actions.Children.Add(cancel);
            Button confirm = SmallButton("确认使用", "提交使用这张重置卡"); confirm.Width = 82; confirm.Height = 31; confirm.FontSize = 12;
            confirm.Margin = new Thickness(8, 0, 0, 0); confirm.Background = Color("#383838"); confirm.Foreground = Ink;
            confirm.Click += delegate { dialog.DialogResult = true; }; actions.Children.Add(confirm); body.Children.Add(actions);
            dialog.Content = new Border { Background = Color("#1D1D1D"), BorderBrush = Color("#424242"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(20), Child = body };
            return dialog;
        }

        private async Task UseResetCardAsync(string creditId)
        {
            if (offline || usingResetCard || refreshing || exiting || String.IsNullOrWhiteSpace(creditId)) return;
            usingResetCard = true; resetCardNotice = null; refresh.IsEnabled = false; refresh.Opacity = 0.4; RenderResetCards();
            string codexPath = settings.CodexPath;
            try
            {
                ApplySnapshot(await client.ReadAsync(codexPath));
                if (exiting) return;
                ResetCard selected = snapshot.ResetCards.Find(delegate(ResetCard card) { return CurrentCard(card, DateTimeOffset.UtcNow) && card.Id == creditId; });
                if (selected == null || snapshot.AvailableResetCards.GetValueOrDefault() <= 0)
                { resetCardNotice = "这张卡已不可用，列表已更新。"; return; }
                resetCardsPopup.IsOpen = false;
                if (CreateResetCardConfirmation(selected).ShowDialog() != true || exiting) return;
                if (selected.ExpiresAt.HasValue && !(ResetTime(selected.ExpiresAt.Value) > DateTimeOffset.UtcNow))
                { resetCardNotice = "这张卡已到期，未提交使用请求。"; return; }
                try
                {
                    string outcome = await client.ConsumeResetCardAsync(codexPath, creditId);
                    resetCardNotice = outcome == "reset" ? "官方已完成额度重置。"
                        : outcome == "nothingToReset" ? "当前没有可重置的额度，请核对卡片状态。"
                        : outcome == "alreadyRedeemed" ? "这次使用请求已处理，请核对额度与卡片。" : "这张重置卡已不可用。";
                }
                catch (Exception error) { if (!exiting) resetCardNotice = error.Message; }
                if (!exiting)
                {
                    try { ApplySnapshot(await client.ReadAsync(codexPath)); }
                    catch (Exception error) { if (!exiting) lastError = error.Message; }
                }
            }
            catch (Exception error) { if (!exiting) { resetCardNotice = error.Message; lastError = error.Message; } }
            finally
            {
                usingResetCard = false;
                if (!exiting)
                {
                    refresh.IsEnabled = true; refresh.Opacity = 1; BuildResetCardRows(); UpdateClock();
                    if (IsVisible) resetCardsPopup.IsOpen = true;
                }
            }
        }

        public void ApplyMembershipInfo(MembershipInfo value)
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(new Action(delegate { ApplyMembershipInfo(value); })); return; }
            currentMembership = value;
            if (value == null || !value.IsVerified || !value.VerifiedEndDate.HasValue)
            {
                membership.Text = "会员到期 · 待核对";
                membership.ToolTip = "在 ⋯ 菜单中选择“从账单页更新会员日期…”或手动填写。";
                if (value != null && value.ActiveUntil.HasValue)
                {
                    membership.ToolTip += "\n旧登录记录中的日期：" + value.ActiveUntil.Value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                        + "（北京时间）" + (value.LastCheckedAt.HasValue ? "\n该记录上次核验：" + value.LastCheckedAt.Value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "");
                }
                return;
            }
            string date = value.VerifiedEndDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            membership.Text = (value.IsRenewal ? "会员续订 " : "会员至 ") + date;
            membership.ToolTip = (value.FromBillingPage ? "已从 ChatGPT 账单页读取" : "按账单页手动填写")
                + (value.IsRenewal ? "，下次续订日期为 " : "，会员可使用至 ") + date + "。"
                + (value.VerifiedAt.HasValue ? "\n核对时间：" + value.VerifiedAt.Value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "（北京时间）" : "")
                + "\n仅在你主动核对时更新。";
        }

        private UIElement BuildWindowRow(string defaultLabel)
        {
            WindowView view = new WindowView(); views.Add(view);
            StackPanel content = new StackPanel(); view.Row = content;
            if (views.Count > 1) content.Visibility = Visibility.Collapsed;
            Grid line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            view.Label = Text(defaultLabel, 11, Color("#B3B3B3")); line.Children.Add(view.Label);
            view.RecordLabel = Text("上次记录", 9, Muted);
            view.RecordLabel.Visibility = Visibility.Collapsed;
            view.RecordLabel.Margin = new Thickness(4, 0, 8, 0);
            Grid.SetColumn(view.RecordLabel, 1); line.Children.Add(view.RecordLabel);
            view.Amount = Text("--", 22, Ink); view.Amount.FontWeight = FontWeights.Medium;
            Grid.SetColumn(view.Amount, 2); line.Children.Add(view.Amount); content.Children.Add(line);
            view.ProgressFill = new Border { Background = Color("#D6D6D6"), CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            view.ProgressTrack = new Border { Background = Color("#343434"), CornerRadius = new CornerRadius(2),
                Height = 4, Margin = new Thickness(0, 4, 0, 7), Child = view.ProgressFill };
            view.ProgressTrack.SizeChanged += delegate { SetProgress(view); }; content.Children.Add(view.ProgressTrack);
            Grid timing = new Grid();
            timing.ColumnDefinitions.Add(new ColumnDefinition()); timing.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            view.Countdown = Text("正在读取额度…", 10, Muted); timing.Children.Add(view.Countdown);
            view.ExactTime = Text("", 9, Muted); view.ExactTime.Margin = new Thickness(8, 0, 0, 0);
            view.ExactTime.Visibility = Visibility.Collapsed; Grid.SetColumn(view.ExactTime, 1); timing.Children.Add(view.ExactTime);
            content.Children.Add(timing);
            return content;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Rect area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left, Math.Min(Left, area.Right - ActualWidth));
            Top = Math.Max(area.Top, Math.Min(Top, area.Bottom - ActualHeight));
            clock.Start();
            if (!offline) { poll.Start(); radarPoll.Start(); BeginRefresh(); BeginRadarRefresh(); }
        }

        public void ApplySnapshot(QuotaSnapshot value)
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(new Action(delegate { ApplySnapshot(value); })); return; }
            string selected = SelectedBucketId(); snapshot = value; lastError = null;
            buckets.SelectionChanged -= BucketChanged; buckets.Items.Clear();
            int index = 0, preferred = -1;
            if (value != null && value.Buckets != null)
            {
                foreach (QuotaBucket bucket in value.Buckets)
                {
                    buckets.Items.Add(new ComboBoxItem { Content = String.IsNullOrWhiteSpace(bucket.LimitName) ? bucket.LimitId : bucket.LimitName, Tag = bucket });
                    if (String.Equals(bucket.LimitId, selected, StringComparison.OrdinalIgnoreCase)) preferred = index;
                    else if (preferred < 0 && String.Equals(bucket.LimitId, "codex", StringComparison.OrdinalIgnoreCase)) preferred = index;
                    index++;
                }
            }
            buckets.Visibility = buckets.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (buckets.Items.Count > 0) buckets.SelectedIndex = preferred >= 0 ? preferred : 0;
            buckets.SelectionChanged += BucketChanged; BuildResetCardRows(); RenderBucket();
        }

        private void BucketChanged(object sender, SelectionChangedEventArgs e) { RenderBucket(); }

        private QuotaBucket SelectedBucket()
        {
            ComboBoxItem item = buckets.SelectedItem as ComboBoxItem;
            return item == null ? null : item.Tag as QuotaBucket;
        }

        private string SelectedBucketId()
        {
            QuotaBucket bucket = SelectedBucket(); return bucket == null ? null : bucket.LimitId;
        }

        private void RenderBucket()
        {
            QuotaBucket bucket = SelectedBucket();
            SetWindow(views[0], bucket == null ? null : bucket.Primary, "主要额度");
            SetWindow(views[1], bucket == null ? null : bucket.Secondary, "其他额度");
            bool hasPrimary = bucket != null && bucket.Primary != null;
            bool hasSecondary = bucket != null && bucket.Secondary != null;
            views[0].Row.Visibility = hasPrimary || snapshot == null ? Visibility.Visible : Visibility.Collapsed;
            views[1].Row.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
            quotaDivider.Visibility = hasPrimary && hasSecondary ? Visibility.Visible : Visibility.Collapsed;
            if (!offline) RefreshMembership();
            UpdateClock();
        }

        internal void RefreshMembership()
        {
            QuotaBucket bucket = SelectedBucket();
            MembershipInfo value = MembershipReader.Read(bucket == null ? null : bucket.PlanType);
            quotaAccountKey = value.AccountKey;
            ApplyMembershipInfo(value);
        }

        private static string WindowLabel(int? minutes, string fallback)
        {
            if (!minutes.HasValue || minutes.Value <= 0) return fallback;
            if (minutes.Value == 10080) return "每周";
            if (minutes.Value % 1440 == 0) return (minutes.Value / 1440).ToString(CultureInfo.InvariantCulture) + " 天";
            if (minutes.Value % 60 == 0) return (minutes.Value / 60).ToString(CultureInfo.InvariantCulture) + " 小时";
            return minutes.Value.ToString(CultureInfo.InvariantCulture) + " 分钟";
        }

        private void SetWindow(WindowView view, QuotaWindow window, string fallback)
        {
            view.Window = window;
            view.Label.Text = WindowLabel(window == null ? null : window.WindowDurationMins, fallback);
            view.Historical = null;
            double? remaining = window == null ? null : window.RemainingPercent;
            view.Amount.Text = remaining.HasValue ? RemainingLabel(remaining.Value) : "--";
            SetProgress(view);
            DateTimeOffset? reset = window != null && window.ResetsAt.HasValue ? ResetTime(window.ResetsAt.Value) : null;
            view.Countdown.ToolTip = reset.HasValue ? "下次重置：" + reset.Value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  UTC+8" : "服务器尚未提供重置时间";
            view.ExactTime.Text = reset.HasValue ? reset.Value.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "";
            view.ExactTime.Visibility = reset.HasValue ? Visibility.Visible : Visibility.Collapsed;
            view.ExactTime.ToolTip = view.Countdown.ToolTip;
            ToolTipService.SetInitialShowDelay(view.Countdown, 250);
            ToolTipService.SetInitialShowDelay(view.ExactTime, 250);
        }

        private void SetProgress(WindowView view)
        {
            double value = view.Window != null && view.Window.RemainingPercent.HasValue ? view.Window.RemainingPercent.Value : 0;
            view.ProgressFill.Width = Math.Max(0, view.ProgressTrack.ActualWidth * value / 100.0);
        }

        private static DateTimeOffset? ResetTime(long seconds)
        {
            try { return DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(TimeSpan.FromHours(8)); }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        private static string Countdown(TimeSpan left)
        {
            if (left.Days > 0) return left.Days.ToString(CultureInfo.InvariantCulture) + "天" + (left.Hours > 0 ? left.Hours.ToString(CultureInfo.InvariantCulture) + "小时" : "") + "后重置";
            if (left.Hours > 0) return left.Hours.ToString(CultureInfo.InvariantCulture) + "小时" + (left.Minutes > 0 ? left.Minutes.ToString(CultureInfo.InvariantCulture) + "分" : "") + "后重置";
            if (left.Minutes > 0) return left.Minutes.ToString(CultureInfo.InvariantCulture) + "分钟后重置";
            return Math.Max(1, (int)Math.Ceiling(left.TotalSeconds)).ToString(CultureInfo.InvariantCulture) + "秒后重置";
        }

        private static void StyleReading(WindowView view, bool historical)
        {
            if (view.Historical == historical) return;
            view.Historical = historical;
            double? remaining = view.Window == null ? null : view.Window.RemainingPercent;
            bool old = historical && remaining.HasValue;
            view.RecordLabel.Visibility = old ? Visibility.Visible : Visibility.Collapsed;
            view.Amount.ToolTip = !remaining.HasValue ? "服务器暂未提供额度数据" :
                (old ? "上次同步时剩余 " : "当前额度窗口剩余 ") + view.Amount.Text;
            view.ProgressFill.Background = old || !remaining.HasValue ? Idle : remaining.Value <= 10 ? Critical
                : remaining.Value <= 20 ? Caution : Healthy;
            view.Amount.Foreground = old ? Muted : remaining.HasValue && remaining.Value <= 20 ? view.ProgressFill.Background : Ink;
            System.Windows.Automation.AutomationProperties.SetName(view.Amount, view.Label.Text + "，" + view.Amount.ToolTip);
        }

        private void UpdateClock()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow; bool expired = false;
            bool stale = snapshot != null && (now - snapshot.FetchedAt).TotalMinutes >= 3;
            foreach (WindowView view in views)
            {
                DateTimeOffset? reset = view.Window != null && view.Window.ResetsAt.HasValue ? ResetTime(view.Window.ResetsAt.Value) : null;
                StyleReading(view, stale || lastError != null || (reset.HasValue && reset.Value <= now));
                if (!reset.HasValue) { view.Countdown.Text = view.Window == null ? "正在读取额度…" : "官方未提供重置时间"; continue; }
                TimeSpan left = reset.Value - now;
                if (left.TotalSeconds <= 0) { view.Countdown.Text = "等待服务器更新"; expired = true; }
                else view.Countdown.Text = Countdown(left);
            }
            QuotaBucket bucket = SelectedBucket();
            bool restricted = (snapshot != null && snapshot.OrdinaryUsageAllowed == false)
                || (bucket != null && (bucket.SpendControlReached == true || !String.IsNullOrWhiteSpace(bucket.RateLimitReachedType)));
            string notice = lastError != null ? (snapshot == null ? "连接失败，点击刷新重试" : "同步失败 · 显示上次数据")
                : stale ? "数据已过期 · 上次同步 " + snapshot.FetchedAt.ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm:ss",CultureInfo.InvariantCulture)
                : restricted ? "服务器报告当前使用受限"
                : snapshot != null && (bucket == null || (bucket.Primary == null && bucket.Secondary == null)) ? "服务器暂未提供额度数据" : "";
            status.Text = notice; status.Visibility = notice.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            status.ToolTip = lastError != null ? lastError : restricted ? "可用状态以服务器为准；剩余比例不代表所有模型均可使用。" : null;
            if (snapshot != null && lastSyncTime != snapshot.FetchedAt)
            {
                lastSyncTime = snapshot.FetchedAt;
                lastSyncTip = "更新于 " + snapshot.FetchedAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC+8\n每 60 秒自动同步";
            }
            health.ToolTip = refreshing ? "正在同步额度…" : snapshot == null ? "等待额度数据" : lastSyncTip;
            health.Foreground = notice.Length > 0 || expired ? Caution : refreshing || snapshot == null ? Idle : Healthy;
            System.Windows.Automation.AutomationProperties.SetName(health, notice.Length == 0 ? (string)health.ToolTip : notice);
            RenderResetCards();
            RenderRadarAt(now, true);
            UpdateTrayText();
            if (expired && !offline && !refreshing && now >= nextExpiryRefresh)
            {
                nextExpiryRefresh = now.AddSeconds(60); BeginRefresh();
            }
        }

        private async void BeginRefresh() { await RefreshAsync(); }

        private void RefreshAll() { BeginRefresh(); BeginRadarRefresh(); }

        private async void BeginRadarRefresh()
        {
            if (radarRefreshing || !settings.RadarEnabled || offline || exiting) return;
            radarRefreshing = true;
            try { ApplyRadarSnapshot(await radarClient.ReadAsync()); }
            catch (Exception error) { if (!exiting) radarError = error.Message; }
            finally { radarRefreshing = false; if (!exiting) RenderRadar(); }
        }

        public void ApplyRadarSnapshot(ResetRadarSnapshot value)
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(new Action(delegate { ApplyRadarSnapshot(value); })); return; }
            if (exiting) return;
            radarSnapshot = value; radarError = null; RenderRadar();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ResetSignal signal = value == null ? null : ResetRadarRules.GetActiveSignal(value, now);
            if (offline || !settings.RadarEnabled || value == null || !ResetRadarRules.IsFresh(value, now) || signal == null) return;
            if ((signal.Kind == "planned" || signal.Kind == "reported" || signal.Kind == "banked")
                && signal.PostedAt >= now.AddHours(-24) && signal.PostedAt <= now.AddMinutes(5)
                && radarState.IsUnread(signal)
                && radarState.ShouldNotify(signal, now))
            {
                if (tray != null) { tray.BalloonTipTitle = "Codex 重置消息"; tray.BalloonTipText = SignalLabel(signal) + "。点击小组件的雷达文字查看原帖。"; tray.BalloonTipIcon = Forms.ToolTipIcon.Info; tray.ShowBalloonTip(6000); }
                if (signal.Kind == "reported") BeginRefresh();
            }
        }

        private static string SignalLabel(ResetSignal signal)
        {
            return signal.Kind == "planned" ? "Tibo 重置预告 · 查看原帖" : signal.Kind == "banked" ? "Tibo 重置卡消息 · 查看原帖"
                : signal.Kind == "hint" ? "Tibo 重置线索 · 尚未确认" : "Tibo 重置消息 · 请核对额度";
        }

        private void RenderRadar()
        {
            RenderRadarAt(DateTimeOffset.UtcNow, false);
        }

        private void RenderRadarAt(DateTimeOffset now, bool clockTick)
        {
            if (radar == null) return;
            radarLine.Visibility = settings.RadarEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (!settings.RadarEnabled)
            {
                radarUnreadDot.Visibility = Visibility.Collapsed;
                displayedSignal = null;
                return;
            }
            bool fresh = radarSnapshot != null && radarError == null && ResetRadarRules.IsFresh(radarSnapshot, now);
            ResetSignal signal = fresh ? ResetRadarRules.GetActiveSignal(radarSnapshot, now) : null;
            bool unread = signal != null && radarState.IsUnread(signal);
            string label = fresh ? (signal != null ? (unread ? "Tibo · 有新消息" : "Tibo · 已读") : "Tibo · 暂无新消息")
                : radarRefreshing ? "Tibo · 正在检查" : "Tibo · 暂时不可用";
            ResetForecast forecast = fresh ? radarSnapshot.Forecast : null;
            bool validForecast = settings.ShowForecast && forecast != null && forecast.WindowStart.HasValue && forecast.WindowEnd.HasValue
                && forecast.UpdatedAt.HasValue && forecast.UpdatedAt.Value >= now.AddMinutes(-30) && forecast.UpdatedAt.Value <= now.AddMinutes(5)
                && forecast.WindowStart.Value < forecast.WindowEnd.Value && forecast.WindowEnd.Value > now && forecast.WindowEnd.Value <= now.AddHours(48);
            DateTime forecastDay = validForecast ? now.ToOffset(TimeSpan.FromHours(8)).Date : DateTime.MinValue;
            // Snapshot, settings and read-state events always render. Ticks only need time-dependent transitions.
            if (clockTick && radar.Text == label && displayedSignal == signal && displayedForecastDay == forecastDay) return;
            displayedSignal = signal;
            displayedForecastDay = forecastDay;
            radarUnreadDot.Visibility = unread ? Visibility.Visible : Visibility.Collapsed;
            radar.Text = label;
            string details;
            if (signal != null)
            {
                details = (unread ? "未读 · " : "已读 · ") + SignalLabel(signal) + "\nTiboSay 转录的 Tibo 原帖 · " + signal.PostedAt.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                    + " UTC+8\n" + signal.Text + (signal.ScheduledFor.HasValue ? "\n公告时间：" + signal.ScheduledFor.Value.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC+8" : "")
                    + "\n" + (ResetRadarRules.SafeSourceUrl(signal.SourceUrl) ?? "https://tibosay.com")
                    + (unread ? "\n点击打开原帖后标为已读。" : "\n点击可重新查看原帖。") + "账号是否生效以实际额度为准。";
            }
            else details = fresh ? "近 48 小时暂未收录新的重置相关消息。"
                : (radarError != null ? "消息查询失败。\n" : "") + "没有足够新鲜的消息数据，暂时无法判断。";
            if (validForecast)
            {
                DateTimeOffset start = forecast.WindowStart.Value.ToOffset(TimeSpan.FromHours(8)), end = forecast.WindowEnd.Value.ToOffset(TimeSpan.FromHours(8));
                details += "\n\nTiboSay 预测重置：" + RadarDate(start, now) + start.ToString("HH:mm", CultureInfo.InvariantCulture) + "–"
                    + (end.Date != start.Date ? RadarDate(end, now) : "") + end.ToString("HH:mm", CultureInfo.InvariantCulture)
                    + "（北京时间）\n根据历史与发帖线索估算，官方未确认，不代表你的账号已重置。";
            }
            else if (settings.ShowForecast) details += "\n\n预测重置时间：暂无有效预测。";
            string tip = details + "\n\n仅检查近 48 小时收录的重置相关消息，每 5 分钟更新，不覆盖 Tibo 的全部 X 帖子。\n"
                + (radarSnapshot != null ? "上次查询：" + radarSnapshot.FetchedAt.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC+8\n" : "")
                + RadarSourceNote;
            ToolTip tooltip = radar.ToolTip as ToolTip;
            if (tooltip == null)
            {
                TextBlock copy = Text("", 11, Ink); copy.LineHeight = 17;
                tooltip = new ToolTip { Content = copy, MaxWidth = 360, Padding = new Thickness(12),
                    Background = Color("#242424"), BorderBrush = Color("#404040"), BorderThickness = new Thickness(1) };
                radar.ToolTip = tooltip;
            }
            ((TextBlock)tooltip.Content).Text = tip;
            ToolTipService.SetInitialShowDelay(radar, 250);
            ToolTipService.SetShowDuration(radar, 30000);
        }

        private static string RadarDate(DateTimeOffset value, DateTimeOffset now)
        {
            DateTime today = now.ToOffset(TimeSpan.FromHours(8)).Date;
            return value.Date == today ? "今日" : value.Date == today.AddDays(1) ? "明日" : value.ToString("MM-dd ", CultureInfo.InvariantCulture);
        }

        private void OpenRadarSource()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ResetSignal signal = radarSnapshot != null && radarError == null && ResetRadarRules.IsFresh(radarSnapshot, now) ? ResetRadarRules.GetActiveSignal(radarSnapshot, now) : null;
            string sourceUrl = signal == null ? null : ResetRadarRules.SafeSourceUrl(signal.SourceUrl);
            if (radarLinkOpener(sourceUrl ?? "https://tibosay.com") && sourceUrl != null)
            {
                radarState.MarkRead(signal);
                RenderRadar();
            }
        }

        private static bool OpenPublicUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return true; }
            catch (System.ComponentModel.Win32Exception) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        public async Task RefreshAsync()
        {
            if (refreshing || usingResetCard || offline || exiting) return;
            refreshing = true; refresh.IsEnabled = false; refresh.Opacity = 0.4; UpdateClock();
            try
            {
                QuotaSnapshot value = await client.ReadAsync(settings.CodexPath);
                if (!exiting) { ApplySnapshot(value); CheckQuotaAlerts(value); }
            }
            catch (Exception error) { if (!exiting) lastError = error.Message; }
            finally
            {
                refreshing = false;
                if (!exiting) { refresh.IsEnabled = true; refresh.Opacity = 1; UpdateClock(); }
            }
        }

        private static string RemainingLabel(double remaining)
        {
            return remaining > 0 && remaining < 0.1 ? "<0.1%" : remaining.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        }

        internal static string TraySummary(QuotaBucket bucket)
        {
            return TrayStatus(bucket, DateTimeOffset.UtcNow, false, false);
        }

        internal static string TrayStatus(QuotaBucket bucket, DateTimeOffset now, bool stale, bool failed)
        {
            if (failed) return "Codex · 同步失败，请刷新";
            if (stale) return "Codex · 数据已过期，请刷新";
            string text = "Codex";
            if (bucket != null)
            {
                QuotaWindow[] windows = { bucket.Primary, bucket.Secondary };
                for (int i = 0; i < windows.Length; i++)
                {
                    QuotaWindow window = windows[i];
                    if (window == null || !window.RemainingPercent.HasValue) continue;
                    DateTimeOffset? at = window.ResetsAt.HasValue ? ResetTime(window.ResetsAt.Value) : null;
                    text += " · " + WindowLabel(window.WindowDurationMins, i == 0 ? "主要额度" : "其他额度")
                        + (at.HasValue && at.Value <= now ? " 等待更新" : " 剩余 " + RemainingLabel(window.RemainingPercent.Value));
                }
            }
            return text == "Codex" ? "Codex 额度小组件" : text;
        }

        private void UpdateTrayText()
        {
            if (tray == null) return;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string text = TrayStatus(SelectedBucket(), now, snapshot != null && (now - snapshot.FetchedAt).TotalMinutes >= 3, lastError != null);
            if (text.Length > 63) text = text.Substring(0, 63);
            if (tray.Text != text) tray.Text = text;
        }

        private void CheckQuotaAlerts(QuotaSnapshot value)
        {
            if (offline || exiting || usingResetCard || lastError != null || value == null) return;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<QuotaAlert> alerts = settings.QuotaAlertsEnabled
                ? quotaAlertState.Evaluate(value, quotaAccountKey, now, settings.QuotaAlertThresholds) : new List<QuotaAlert>();
            List<long> expiring = settings.CardExpiryAlertsEnabled
                ? quotaAlertState.NewlyExpiringCards(value, quotaAccountKey, now) : new List<long>();
            if (alerts.Count == 0 && expiring.Count == 0) return;
            alerts.Sort(delegate(QuotaAlert a, QuotaAlert b) { int level = a.Threshold.CompareTo(b.Threshold); return level != 0 ? level : a.RemainingPercent.CompareTo(b.RemainingPercent); });
            bool exhausted = false;
            List<string> lines = new List<string>();
            if (expiring.Count > 0)
            {
                string expiry = DateTimeOffset.FromUnixTimeSeconds(expiring[0]).ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
                lines.Add(expiring.Count.ToString(CultureInfo.InvariantCulture) + " 张重置卡将在 24 小时内到期，最早为 " + expiry + "（北京时间）。");
            }
            for (int i = 0; i < alerts.Count; i++)
            {
                QuotaAlert alert = alerts[i];
                if (alert.Threshold == 0) exhausted = true;
                if (i >= 2) continue;
                string name = String.IsNullOrWhiteSpace(alert.LimitName) ? alert.LimitId : alert.LimitName;
                string remaining = alert.RemainingPercent <= 0 ? "额度已用尽" : alert.RemainingPercent < 0.1 ? "剩余不足 0.1%" : "剩余 " + alert.RemainingPercent.ToString("0.#", CultureInfo.InvariantCulture) + "%";
                string line = name + " · " + alert.WindowName + "：" + remaining;
                DateTimeOffset? reset = alert.ResetsAt.HasValue ? ResetTime(alert.ResetsAt.Value) : null;
                if (reset.HasValue)
                {
                    try { line += "\n重置：" + reset.Value.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + "（北京时间）"; }
                    catch (ArgumentOutOfRangeException) { }
                }
                lines.Add(line);
            }
            if (alerts.Count > 2) lines.Add("另有 " + (alerts.Count - 2).ToString(CultureInfo.InvariantCulture) + " 个额度窗口达到预警线。");
            lines.Add("点击提醒可打开小组件。");
            string message = String.Join("\n", lines.ToArray());
            if (message.Length > 240) message = message.Substring(0, 239) + "…";
            quotaAlertNotifier(alerts.Count == 0 ? "Codex 重置卡即将到期" : exhausted ? "Codex 额度已用尽" : "Codex 额度预警", message);
        }

        private void ShowQuotaNotification(string title, string message)
        {
            if (tray == null || exiting) return;
            tray.BalloonTipTitle = title;
            tray.BalloonTipText = message;
            tray.BalloonTipIcon = Forms.ToolTipIcon.Warning;
            tray.ShowBalloonTip(8000);
        }

        private bool SaveChange<T>(ref T field, T value)
        {
            T previous = field;
            field = value;
            if (TrySave()) return true;
            field = previous;
            return false;
        }

        private void ToggleTopmost()
        {
            if (SaveChange(ref settings.Topmost, !Topmost)) Topmost = settings.Topmost;
        }

        private void ShowQuotaAlertSettings()
        {
            if (CreateQuotaAlertSettingsDialog().ShowDialog() == true && !exiting) CheckQuotaAlerts(snapshot);
        }

        private void ShowMenu(FrameworkElement target)
        {
            ContextMenu menu = CreateSettingsMenu();
            menu.PlacementTarget = target;
            menu.IsOpen = true;
        }

        internal ContextMenu CreateSettingsMenu()
        {
            ContextMenu menu = new ContextMenu { Background = Color("#242424"), Foreground = Ink,
                BorderBrush = Color("#404040"), Padding = new Thickness(4), FontSize = 12 };
            MenuItem top = new MenuItem { Header = "窗口置顶", IsCheckable = true, IsChecked = Topmost };
            top.Click += delegate { ToggleTopmost(); }; menu.Items.Add(top);
            MenuItem follow = new MenuItem { Header = "跟随 ChatGPT 启停", IsCheckable = true, IsChecked = settings.FollowChatGpt };
            follow.Click += delegate { SetFollowMode(follow.IsChecked); }; menu.Items.Add(follow);
            MenuItem quotaAlerts = new MenuItem { Header = "额度预警（" + QuotaAlertThresholds.Summary(settings.QuotaAlertThresholds) + "）", IsCheckable = true, IsChecked = settings.QuotaAlertsEnabled };
            quotaAlerts.Click += delegate { if (SaveChange(ref settings.QuotaAlertsEnabled, quotaAlerts.IsChecked) && quotaAlerts.IsChecked) CheckQuotaAlerts(snapshot); }; menu.Items.Add(quotaAlerts);
            MenuItem thresholds = new MenuItem { Header = "自定义预警阈值…" }; thresholds.Click += delegate { ShowQuotaAlertSettings(); }; menu.Items.Add(thresholds);
            MenuItem expiry = new MenuItem { Header = "重置卡到期前 24 小时提醒", IsCheckable = true, IsChecked = settings.CardExpiryAlertsEnabled };
            expiry.Click += delegate
            {
                if (SaveChange(ref settings.CardExpiryAlertsEnabled, expiry.IsChecked) && expiry.IsChecked) CheckQuotaAlerts(snapshot);
            };
            menu.Items.Add(expiry);
            MenuItem fetchDate = new MenuItem { Header = "从账单页更新会员日期…", IsEnabled = !usingResetCard };
            fetchDate.Click += delegate { CheckMembershipOnDemand(); }; menu.Items.Add(fetchDate);
            MenuItem member = new MenuItem { Header = "手动填写会员到期日…" };
            member.Click += delegate { ShowMembershipSettings(); }; menu.Items.Add(member);
            menu.Items.Add(new Separator());
            MenuItem radarToggle = new MenuItem { Header = "Tibo 重置消息", IsCheckable = true, IsChecked = settings.RadarEnabled };
            radarToggle.Click += delegate { if (!SaveChange(ref settings.RadarEnabled, radarToggle.IsChecked)) return; RenderRadar(); if (settings.RadarEnabled) BeginRadarRefresh(); }; menu.Items.Add(radarToggle);
            MenuItem forecastToggle = new MenuItem { Header = "悬停显示 TiboSay 重置预测", IsCheckable = true, IsChecked = settings.ShowForecast };
            forecastToggle.Click += delegate { if (SaveChange(ref settings.ShowForecast, forecastToggle.IsChecked)) RenderRadar(); }; menu.Items.Add(forecastToggle);
            MenuItem tibo = new MenuItem { Header = "查看 Tibo 原帖" }; tibo.Click += delegate { OpenPublicUrl("https://x.com/thsottiaux"); }; menu.Items.Add(tibo);
            MenuItem radarSource = new MenuItem { Header = "查看重置雷达来源" }; radarSource.Click += delegate { OpenPublicUrl("https://tibosay.com/cli"); }; menu.Items.Add(radarSource);
            menu.Items.Add(new Separator());
            MenuItem choose = new MenuItem { Header = "选择 Codex 程序…" }; choose.Click += delegate { ChooseCodex(); }; menu.Items.Add(choose);
            MenuItem automatic = new MenuItem { Header = "恢复自动查找 Codex" };
            automatic.Click += delegate { if (SaveChange(ref settings.CodexPath, "")) BeginRefresh(); }; menu.Items.Add(automatic);
            menu.Items.Add(new Separator());
            MenuItem hide = new MenuItem { Header = "收起到系统托盘" }; hide.Click += delegate { Hide(); }; menu.Items.Add(hide);
            MenuItem exit = new MenuItem { Header = "退出小组件" }; exit.Click += delegate { Exit(); }; menu.Items.Add(exit);
            return menu;
        }

        private void BuildTray()
        {
            System.Drawing.Icon icon = System.Drawing.Icon.ExtractAssociatedIcon(typeof(WidgetWindow).Assembly.Location);
            tray = new Forms.NotifyIcon { Text = "Codex 额度小组件", Icon = icon ?? System.Drawing.SystemIcons.Application, Visible = true };
            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            menu.Items.Add("显示 / 隐藏", null, delegate { Dispatcher.BeginInvoke(new Action(ToggleVisible)); });
            menu.Items.Add("立即刷新", null, delegate { Dispatcher.BeginInvoke(new Action(RefreshAll)); });
            Forms.ToolStripMenuItem top = new Forms.ToolStripMenuItem("窗口置顶") { CheckOnClick = false };
            top.Click += delegate { Dispatcher.BeginInvoke(new Action(ToggleTopmost)); }; menu.Items.Add(top);
            Forms.ToolStripMenuItem follow = new Forms.ToolStripMenuItem("跟随 ChatGPT 启停") { CheckOnClick = false };
            follow.Click += delegate { Dispatcher.BeginInvoke(new Action(delegate { SetFollowMode(!settings.FollowChatGpt); })); }; menu.Items.Add(follow);
            menu.Opening += delegate { top.Checked = Topmost; follow.Checked = settings.FollowChatGpt; };
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { Dispatcher.BeginInvoke(new Action(Exit)); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { Dispatcher.BeginInvoke(new Action(ToggleVisible)); };
            tray.BalloonTipClicked += delegate { Dispatcher.BeginInvoke(new Action(delegate
            {
                if (exiting) return;
                Show(); WindowState = WindowState.Normal; Activate();
            })); };
        }

        private void ToggleVisible() { if (IsVisible) Hide(); else { Show(); Activate(); } }

        private void SetFollowMode(bool enabled)
        {
            try { settings.SetFollowChatGpt(enabled); }
            catch (Exception error) { ShowSettingError("无法修改跟随启动", error); }
        }

        private void ChooseCodex()
        {
            OpenFileDialog dialog = new OpenFileDialog { Title = "选择 Codex CLI 的 codex.exe", Filter = "Codex 程序 (codex.exe)|codex.exe|可执行文件 (*.exe)|*.exe", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true && SaveChange(ref settings.CodexPath, dialog.FileName)) BeginRefresh();
        }

        private void SavePosition()
        {
            if (offline) return;
            settings.Left = Left; settings.Top = Top; settings.Topmost = Topmost; TrySave();
        }

        private bool TrySave()
        {
            if (offline) return true;
            try { settings.Save(); return true; }
            catch (Exception error) { ShowSettingError("设置暂时无法保存", error); return false; }
        }

        private void ShowSettingError(string title, Exception error)
        {
            if (tray != null) { tray.BalloonTipTitle = title; tray.BalloonTipText = error.Message; tray.ShowBalloonTip(4000); }
            else MessageBox.Show(this, error.Message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public void Exit()
        {
            exiting = true; client.Dispose(); Close();
            if (Application.Current != null) Application.Current.Shutdown();
        }
    }
}
