using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PersonalTunnel;

public partial class MainWindow : Window
{
    enum PanelView { Dashboard, Nodes, Subscription, Rules }
    readonly TunnelController controller;
    readonly DispatcherTimer quotaMidnight = new(DispatcherPriority.Background);
    bool populating, refreshingQuota;
    PanelView currentPage;
    string? displayedPolicy;
    string[]? displayedIkerRules;
    string? lastControllerMessage;

    internal MainWindow(TunnelController controller, bool useTun)
    {
        this.controller = controller;
        InitializeComponent();
        NodePanel.Attach(controller);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Modes.SelectedIndex = useTun ? 1 : 0;
        Subscription.TextChanged += (_, _) => RefreshEntry();
        controller.Changed += Refresh;
        controller.TrafficChanged += OnTrafficSample;
        controller.ReportChanged += RefreshLatency;
        controller.ScheduleTick += RefreshCountdown;
        quotaMidnight.Tick += (_, _) => RefreshQuotaDate();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RefreshQuotaDate();
            else quotaMidnight.Stop();
        };
        Loaded += (_, _) => FocusPage();
        Closed += (_, _) =>
        {
            controller.Changed -= Refresh;
            controller.TrafficChanged -= OnTrafficSample;
            controller.ReportChanged -= RefreshLatency;
            controller.ScheduleTick -= RefreshCountdown;
            quotaMidnight.Stop();
        };
        Refresh();
    }

    static Visibility ShowIf(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    void RefreshQuotaDate()
    {
        Refresh();
        var now = DateTimeOffset.Now;
        var midnight = new DateTimeOffset(now.LocalDateTime.Date.AddDays(1));
        quotaMidnight.Interval = midnight - now + TimeSpan.FromMilliseconds(100);
        quotaMidnight.Start();
    }

    void Refresh()
    {
        var state = controller.State;
        var idle = !state.Busy;
        Dashboard.Visibility = ShowIf(currentPage == PanelView.Dashboard);
        AccountPage.Visibility = ShowIf(currentPage == PanelView.Subscription);
        PageScroll.Visibility = ShowIf(currentPage is PanelView.Dashboard or PanelView.Subscription);
        BackToDashboard.Visibility = ShowIf(currentPage != PanelView.Dashboard);
        NodePanel.Visibility = ShowIf(currentPage == PanelView.Nodes);
        RulesView.Visibility = ShowIf(currentPage == PanelView.Rules);
        if (currentPage == PanelView.Rules && (displayedPolicy != state.RoutingMode || displayedIkerRules != controller.LoadedIkerRules))
        {
            displayedPolicy = state.RoutingMode;
            displayedIkerRules = controller.LoadedIkerRules;
            RulesView.Open(state.RoutingMode, displayedIkerRules);
        }
        ManageProfile.Content = state.ProfileLoaded ? "管理订阅" : "添加订阅";
        ManageProfile.IsEnabled = idle;

        AccountHeading.Text = state.ProfileLoaded ? "更换订阅" : "添加第一个订阅";
        AccountIntro.Text = state.Connected ? "可以导入或更新订阅，更改将在下次连接时生效。"
            : "粘贴已有的 ClashMeta HTTPS 订阅链接，或在下方导入本地 YAML 文件。";
        bool savedUrl = !string.IsNullOrEmpty(controller.Subscription);
        CurrentProfile.Visibility = ShowIf(state.ProfileLoaded || savedUrl || state.ProfileInfo is not null);
        UpdateProfile(state.ProfileInfo, savedUrl);
        UpdateQuota(state.Quota, state.ProfileInfo, state.ProfileLoaded, savedUrl, idle);
        Update.Visibility = ShowIf(savedUrl);
        Update.IsEnabled = Local.IsEnabled = idle;
        Subscription.IsReadOnly = !idle;
        RefreshEntry();

        Power.IsEnabled = idle;
        Power.Content = state.Connected ? "断开连接" : state.ProfileLoaded ? "连接" : "添加订阅";
        StatusDot.Fill = state.Connected ? Brushes.PaleGreen : Brushes.LightSlateGray;
        ConnectionState.Text = state.Connected ? "已连接" : "未连接";
        bool direct = state.RoutingMode == "direct";
        HeroNode.Text = state.Connected ? TunnelMetrics.NodeName(state) : state.ProfileLoaded ? "准备连接" : "添加订阅以开始";
        HeroNode.ToolTip = state.Connected ? HeroNode.Text : null;
        if (!state.Connected) LiveTrend.Clear();
        UpdateTraffic();
        RefreshLatency();

        populating = true;
        try
        {
            Modes.Visibility = ShowIf(!state.Connected);
            Modes.IsEnabled = idle;
            RouteChoices.IsEnabled = idle;
            foreach (var choice in RouteChoices.Children.OfType<RadioButton>())
                choice.IsChecked = Equals(choice.Tag, state.RoutingMode);
            ActiveMode.Visibility = ShowIf(state.Connected);
            if (state.Connected) Modes.SelectedIndex = state.Mode == "tun" ? 1 : 0;
            ActiveMode.Text = ModeName();
            UpdateConnectionCaption();

            SelectedNodeLabel.Text = direct ? "直连" : state.SelectedNode is not null and not CoreSession.Automatic
                ? state.SelectedNode == CoreSession.Blocked ? "手动选点 · 待选择" : state.SelectedNode
                : $"自动选点 · {AutoRegionLabel(state.AutoRegion)}";
        }
        finally { populating = false; }

        if (lastControllerMessage != controller.Message)
        {
            lastControllerMessage = controller.Message;
            var message = controller.Message;
            if (message == "已断开" || message.StartsWith("已连接 · ", StringComparison.Ordinal)) message = "";
            ShowFeedback(message);
        }
    }

    string ModeName() => Modes.SelectedIndex == 1 ? "TUN 全系统" : "Windows 系统代理";

    void ModeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!populating) UpdateConnectionCaption();
    }

    void UpdateConnectionCaption()
    {
        var state = controller.State;
        ConnectionDetail.Text = !state.Connected ? Modes.SelectedIndex == 1
            ? "TUN 全系统 · 连接时需要管理员权限" : ModeName()
            : state.RoutingMode == "direct" ? ModeName()
            : $"{ModeName()} · {(state.SelectedNode == CoreSession.Automatic ? "自动选点" : "手动选点")}";
    }

    void UpdateTraffic()
    {
        DownloadRate.Text = TunnelMetrics.Rate(controller.DownloadBytesPerSecond);
        UploadRate.Text = TunnelMetrics.Rate(controller.UploadBytesPerSecond);
    }

    void OnTrafficSample()
    {
        UpdateTraffic();
        if (controller.State.Connected)
            LiveTrend.Sample(controller.DownloadBytesPerSecond, controller.UploadBytesPerSecond);
    }

    void UpdateProfile(SubscriptionInfo? profile, bool savedUrl)
    {
        string source = (profile?.SourceKind == "online" || (profile is null && savedUrl)) ? "在线订阅" : "本地 YAML";
        ProfileName.Text = string.IsNullOrWhiteSpace(profile?.Name) ? "已保存的配置" : profile.Name;
        ProfileName.ToolTip = ProfileName.Text;
        var details = new List<string> { source };
        if (profile?.BillingPeriod == "year") details.Add("年订阅");
        if (profile?.NodeCount is int count) details.Add($"{count} 个节点");
        if (profile is not null) details.Add($"订阅更新于 {profile.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        ProfileStatus.Text = string.Join("  ·  ", details);
    }

    void UpdateQuota(SubscriptionQuota? quota, SubscriptionInfo? profile, bool loaded, bool savedUrl, bool idle)
    {
        RefreshQuota.Visibility = AccountRefreshQuota.Visibility = ShowIf(savedUrl);
        RefreshQuota.IsEnabled = AccountRefreshQuota.IsEnabled = idle && !refreshingQuota;
        RefreshQuota.Content = refreshingQuota ? "刷新中…" : "刷新";
        AccountRefreshQuota.Content = refreshingQuota ? "刷新中…" : "刷新余量";

        bool unlimited = quota?.Unlimited == true;
        bool monthly = profile?.QuotaPeriod == "month";
        string? cycleHelp = profile is { Name: "悠兔", SourceKind: "online", QuotaPeriod: "month" }
            ? "每月按订单日恢复套餐额度，上期未用流量不结转。" : null;
        QuotaSummary.ToolTip = ProfileQuota.ToolTip = ProfileDates.ToolTip = cycleHelp;
        long? remaining = quota?.RemainingBytes;
        long? total = quota?.TotalBytes;
        QuotaHeading.Text = monthly ? "本期剩余" : "订阅余量";
        QuotaRemaining.Text = unlimited ? "不限量" : remaining is >= 0 ? FormatBytes(remaining.Value)
            : savedUrl ? "暂未提供" : loaded ? "本地配置" : "尚无订阅";
        QuotaRemaining.FontSize = unlimited || remaining is >= 0 ? 24 : 19;
        QuotaTotal.Text = !unlimited && total is >= 0
            ? (remaining is >= 0 ? "/ " : "总量 ") + FormatBytes(total.Value) + (monthly ? "（每月额度）" : "") : "";
        bool showProgress = !unlimited && total is > 0 && remaining is >= 0;
        QuotaProgress.Visibility = ShowIf(showProgress);
        QuotaProgress.Value = showProgress ? Math.Clamp(100d * remaining!.Value / total!.Value, 0, 100) : 0;

        string? usedLabel = quota?.UsedBytes is long used && used >= 0 ? $"已用 {FormatBytes(used)}" : null;
        var dates = new List<string>();
        if (quota?.NextResetDate is { } reset)
        {
            int days = reset.DayNumber - DateOnly.FromDateTime(DateTime.Today).DayNumber;
            dates.Add(days switch
            {
                > 0 => $"距重置 {days} 天（{reset:MM-dd}）",
                0 => "预计今天重置",
                _ => "等待服务商更新"
            });
        }
        if (quota?.ExpiresAt is { } expires)
            dates.Add($"{(profile?.BillingPeriod == "year" ? "年订阅到期" : "订阅到期")} {expires.ToLocalTime():yyyy-MM-dd}");
        string quotaLine = $"{QuotaHeading.Text} {QuotaRemaining.Text} {QuotaTotal.Text}".TrimEnd();
        ProfileQuota.Text = usedLabel is null ? quotaLine : $"{quotaLine}  ·  {usedLabel}";
        ProfileQuota.Visibility = ShowIf(savedUrl || quota is not null);
        ProfileDates.Text = string.Join("  ·  ", dates);
        ProfileDates.Visibility = ShowIf(dates.Count > 0);
        if (quota is not null)
            dates.Insert(0, usedLabel is null ? $"更新于 {LocalTime(quota.UpdatedAt)}"
                : $"{usedLabel}  ·  更新于 {LocalTime(quota.UpdatedAt)}");
        QuotaDetail.Text = dates.Count > 0 ? string.Join(Environment.NewLine, dates) : savedUrl ? "可向服务商刷新用量。" : "";
    }

    static string FormatBytes(long bytes)
    {
        ReadOnlySpan<string> units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    void RefreshQuality(TunnelState state)
    {
        if (!state.Connected || state.RoutingMode == "direct")
        {
            QualitySummary.Text = "节点质量";
            QualityTime.Text = "";
            return;
        }
        var sample = state.ActiveNode is { } node ? controller.NodeResults.GetValueOrDefault(node) : null;
        string ping = sample?.TestedAt is not null ? TunnelMetrics.NodeDelay(sample) : "—";
        string speed = sample?.SpeedTestedAt is not null ? TunnelMetrics.NodeBandwidth(sample.DownloadMbps, sample.SpeedStatus) : "—";
        QualitySummary.Text = $"延迟  {ping}     ·     下载测速  {speed}";
        if (TunnelMetrics.NodeTestTime(sample) is { } last)
            QualityTime.Text = $"最近测速 {LocalTime(last)}";
        else QualityTime.Text = state.SelectedNode == CoreSession.Automatic ? "等待当前节点的测速结果" : "可手动测试当前节点延迟";
    }

    static string LocalTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString(time.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm");

    void RefreshEntry()
    {
        Placeholder.Visibility = ShowIf(Subscription.Text.Length == 0);
        Import.IsEnabled = !Subscription.IsReadOnly && !string.IsNullOrWhiteSpace(Subscription.Text);
    }

    void ShowFeedback(string message, bool error = false)
    {
        Feedback.Visibility = ShowIf(message.Length > 0);
        Feedback.Background = error ? Brushes.MistyRose : (Brush)FindResource("FeedbackFill");
        Status.Foreground = error ? Brushes.Maroon : (Brush)FindResource("Muted");
        Status.Text = message;
    }

    void ShowResult(CommandResult result)
    {
        if (!result.Ok) ShowFeedback(result.Message, error: true);
    }

    void ManageProfileClick(object sender, RoutedEventArgs args) => ShowPage(PanelView.Subscription);
    void OpenNodesClick(object sender, RoutedEventArgs args) => OpenNodesPage();

    void FocusPage()
    {
        switch (currentPage)
        {
            case PanelView.Nodes:
                NodePanel.FocusSearch();
                break;
            case PanelView.Subscription:
                Subscription.Focus();
                break;
            case PanelView.Dashboard:
                Power.Focus();
                break;
            default:
                BackToDashboard.Focus();
                break;
        }
    }

    internal void OpenNodesPage() => ShowPage(PanelView.Nodes);
    internal void OpenRulesPage() => ShowPage(PanelView.Rules);
    void OpenRulesClick(object sender, RoutedEventArgs args) => OpenRulesPage();
    void BackToDashboardClick(object sender, RoutedEventArgs args) => ShowPage(PanelView.Dashboard);

    void ShowPage(PanelView page)
    {
        currentPage = page;
        if (page == PanelView.Rules) displayedPolicy = null;
        ShowFeedback("");
        PageScroll.ScrollToTop();
        Refresh();
        FocusPage();
    }

    void RefreshLatency()
    {
        RefreshQuality(controller.State);
        if (currentPage == PanelView.Nodes) NodePanel.Render();
        RefreshCountdown();
    }

    static string AutoRegionLabel(string region) => region switch
    {
        "japan" => "仅限日本",
        "us" => "仅限美国",
        _ => "全部地区"
    };

    void RefreshCountdown()
    {
        if (!IsVisible) return;
        string text = controller.CheckScheduleText();
        DashboardCountdown.Text = text;
        if (currentPage == PanelView.Nodes) NodePanel.SetCountdown(text);
    }

    async void SubscriptionKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || !Import.IsEnabled) return;
        args.Handled = true;
        await SubmitEntry();
    }

    async void ImportClick(object sender, RoutedEventArgs args) => await SubmitEntry();

    Task SubmitEntry() => ImportProfile(new("import-url", Subscription.Text.Trim()));

    async void UpdateClick(object sender, RoutedEventArgs args) => ShowResult(await controller.Execute(new("update")));

    async void RefreshQuotaClick(object sender, RoutedEventArgs args)
    {
        refreshingQuota = true;
        Refresh();
        try
        {
            var result = await controller.Execute(new("refresh-quota"));
            ShowFeedback(result.Message, error: !result.Ok);
        }
        finally { refreshingQuota = false; Refresh(); }
    }

    async Task ImportProfile(CommandRequest request)
    {
        var result = await controller.Execute(request);
        if (!result.Ok) { ShowResult(result); return; }
        Subscription.Clear();
        ShowPage(PanelView.Dashboard);
        ShowFeedback(result.Message);
    }

    async void LocalClick(object sender, RoutedEventArgs args)
    {
        var file = new OpenFileDialog { Filter = "Clash 配置|*.yaml;*.yml|所有文件|*.*" };
        if (file.ShowDialog(this) == true) await ImportProfile(new("import-yaml", file.FileName));
    }

    async void PowerClick(object sender, RoutedEventArgs args)
    {
        if (!controller.State.ProfileLoaded)
        {
            ShowPage(PanelView.Subscription);
            return;
        }
        if (controller.State.Connected)
        {
            ShowResult(await controller.Execute(new("disconnect")));
            return;
        }
        bool tun = Modes.SelectedIndex == 1;
        if (tun && !TunnelController.IsAdministrator())
        {
            if (!((App)Application.Current).RestartElevated()) ShowFeedback("TUN 需要管理员授权。", error: true);
            return;
        }
        ShowResult(await controller.Execute(new("connect", tun ? "tun" : "proxy")));
    }

    async void RoutePolicyChanged(object sender, RoutedEventArgs args)
    {
        if (populating || sender is not RadioButton { Tag: string mode } || controller.State.RoutingMode == mode) return;
        var result = await controller.Execute(new("routing-mode", mode));
        Refresh();
        ShowResult(result);
    }

    void OnClosing(object? sender, CancelEventArgs args)
    {
        if (((App)Application.Current).IsExiting) return;
        args.Cancel = true;
        if (!controller.Busy) Hide();
    }

}
