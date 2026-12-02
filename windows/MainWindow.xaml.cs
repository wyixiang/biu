using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PersonalTunnel;

public partial class MainWindow : Window
{
    readonly TunnelController controller;
    readonly DispatcherTimer quotaMidnight = new(DispatcherPriority.Background);
    bool populating, loggingIn, editingProfile, refreshingQuota, viewingLatency;
    bool viewingRules;
    string? displayedPolicy;
    string[]? displayedIkerRules;
    string? lastControllerMessage;
    string? measuredNode;
    int? measuredLatency;
    DateTimeOffset measuredAt;

    internal bool IsLoggingIn => loggingIn;

    internal MainWindow(TunnelController controller, bool useTun)
    {
        this.controller = controller;
        InitializeComponent();
        LatencyView.Attach(controller, RefreshLatency);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Modes.SelectedIndex = useTun ? 1 : 0;
        Subscription.TextChanged += (_, _) => RefreshEntry();
        controller.Changed += Refresh;
        controller.TrafficChanged += UpdateTraffic;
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
            controller.TrafficChanged -= UpdateTraffic;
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
        var idle = !state.Busy && !loggingIn;
        bool showAccount = editingProfile || !state.ProfileLoaded;
        Dashboard.Visibility = ShowIf(!showAccount);
        AccountPage.Visibility = ShowIf(showAccount);
        bool detail = viewingLatency || viewingRules;
        PageScroll.Visibility = ShowIf(!detail);
        BackFromLatency.Visibility = ShowIf(detail);
        LatencyView.Visibility = ShowIf(viewingLatency);
        RulesView.Visibility = ShowIf(viewingRules);
        if (viewingRules && (displayedPolicy != state.RoutingMode || displayedIkerRules != controller.LoadedIkerRules))
        {
            displayedPolicy = state.RoutingMode;
            displayedIkerRules = controller.LoadedIkerRules;
            RulesView.Open(state.RoutingMode, displayedIkerRules);
        }
        BackFromLatency.Content = showAccount ? "返回订阅" : "返回连接";
        PageSwitch.Visibility = ShowIf(!detail && state.ProfileLoaded);
        LatencyPageButton.Visibility = ShowIf(!detail && (state.ProfileLoaded || controller.Report is not null));
        LatencyPageButton.IsEnabled = !loggingIn;
        PageSwitch.Content = showAccount ? "返回连接" : "管理订阅";
        PageSwitch.IsEnabled = idle;

        AccountHeading.Text = state.ProfileLoaded ? "更换订阅" : "添加第一个订阅";
        AccountIntro.Text = state.Connected ? "可以登录或更新订阅，更改将在下次连接时生效。"
            : "输入 youtu 登录悠兔，也可以直接粘贴 HTTPS 订阅链接。";
        bool savedUrl = !string.IsNullOrEmpty(controller.Subscription);
        CurrentProfile.Visibility = ShowIf(state.ProfileLoaded || savedUrl || state.ProfileInfo is not null);
        UpdateProfile(state.ProfileInfo, savedUrl);
        UpdateQuota(state.Quota, state.ProfileInfo, savedUrl, idle);
        Update.Visibility = ShowIf(savedUrl);
        Update.IsEnabled = Local.IsEnabled = idle;
        Subscription.IsReadOnly = !idle;
        RefreshEntry();

        Power.IsEnabled = idle && state.ProfileLoaded;
        Power.Tag = state.Connected ? "Connected" : null;
        string action = state.Connected ? "断开连接" : "连接";
        Power.ToolTip = action;
        AutomationProperties.SetName(Power, action);
        StatusDot.Fill = state.Connected ? Brushes.MediumSlateBlue : Brushes.SlateGray;
        ConnectionState.Text = state.Connected ? "已连接" : "未连接";
        bool direct = state.RoutingMode == "direct";
        HeroNode.Text = !state.Connected ? "点击连接" : direct ? "直连" : TunnelMetrics.NodeName(state);
        HeroNode.ToolTip = state.Connected ? HeroNode.Text : null;
        Traffic.Visibility = ShowIf(state.Connected);
        IdleMode.Visibility = ShowIf(!state.Connected);
        UpdateTraffic();
        QualityCard.Visibility = ShowIf(state.Connected && !direct);
        Delay.IsEnabled = idle;
        RefreshQuality(state);
        RefreshLatency();
        RefreshCountdown();

        populating = true;
        try
        {
            Modes.Visibility = ShowIf(!state.Connected);
            Modes.IsEnabled = idle;
            RoutePolicy.IsEnabled = idle;
            RoutePolicy.SelectedValue = state.RoutingMode;
            RoutePolicy.ToolTip = (RoutePolicy.SelectedItem as ComboBoxItem)?.ToolTip;
            ActiveMode.Visibility = ShowIf(state.Connected);
            if (state.Connected) Modes.SelectedIndex = state.Mode == "tun" ? 1 : 0;
            ActiveMode.Text = ModeName();
            UpdateIdleMode();

            OfflineNodes.Visibility = ShowIf(!state.Connected || direct);
            OfflineNodes.Text = direct ? "直连策略无需代理节点" : "连接后可自动或手动选择";
            Nodes.Visibility = ShowIf(state.Connected && !direct);
            RegionRow.Visibility = ShowIf(!direct && (!state.Connected || state.SelectedNode == CoreSession.Automatic));
            Nodes.IsEnabled = Region.IsEnabled = idle;
            Region.SelectedValue = state.AutoRegion;
            if (Nodes.ItemsSource is not Node[] current || !current.Select(x => x.Name).SequenceEqual(state.Nodes))
                Nodes.ItemsSource = state.Nodes.Select(x => new Node(x)).ToArray();
            Nodes.SelectedIndex = Array.IndexOf(state.Nodes, state.SelectedNode);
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

    void ModeChanged(object sender, SelectionChangedEventArgs args) => UpdateIdleMode();

    void UpdateIdleMode() => IdleMode.Text = Modes.SelectedIndex == 1
        ? "TUN 全系统 · 连接时需要管理员权限" : "使用 Windows 系统代理";

    void UpdateTraffic()
    {
        DownloadRate.Text = TunnelMetrics.Rate(controller.DownloadBytesPerSecond);
        UploadRate.Text = TunnelMetrics.Rate(controller.UploadBytesPerSecond);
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

    void UpdateQuota(SubscriptionQuota? quota, SubscriptionInfo? profile, bool savedUrl, bool idle)
    {
        QuotaCard.Visibility = ShowIf(savedUrl || quota is not null);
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
        QuotaRemaining.Text = unlimited ? "不限量" : remaining is >= 0 ? FormatBytes(remaining.Value) : "暂未提供";
        QuotaRemaining.FontSize = unlimited || remaining is >= 0 ? 21 : 15;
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
        var details = new List<string>();
        if (usedLabel is not null) details.Add(usedLabel);
        details.AddRange(dates);
        if (quota is not null) details.Add($"更新于 {LocalTime(quota.UpdatedAt)}");
        QuotaDetail.Text = details.Count > 0 ? string.Join("  ·  ", details) : "可向服务商刷新用量。";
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
        if (!state.Connected || measuredNode != state.ActiveNode)
        {
            measuredNode = null;
            measuredLatency = null;
        }
        if (!state.Connected) return;
        var sample = state.ActiveNode == CoreSession.Automatic ? null
            : state.NodeQuality.FirstOrDefault(x => x.Name == state.ActiveNode);
        bool manual = measuredLatency.HasValue &&
            (sample?.LatencyMs is null || state.LastNodeCheck is null || measuredAt > state.LastNodeCheck);
        var latency = manual ? measuredLatency : sample?.LatencyMs;
        string ping = latency is { } ms ? $"{ms} ms" : "—";
        string speed = sample?.DownloadMbps is { } mbps ? $"{mbps:0.##} Mbps" : "—";
        QualitySummary.Text = $"延迟  {ping}     ·     下载测速  {speed}";
        if (manual && sample?.DownloadMbps.HasValue == true && state.LastNodeCheck is { } autoAt)
            QualityTime.Text = $"手动测延迟 {LocalTime(measuredAt)}  ·  自动测速 {LocalTime(autoAt)}";
        else if (manual) QualityTime.Text = $"手动测延迟 {LocalTime(measuredAt)}";
        else if (sample is not null && state.LastNodeCheck is { } last)
            QualityTime.Text = $"最近自动测速 {LocalTime(last)}";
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

    void SwitchPageClick(object sender, RoutedEventArgs args)
    {
        editingProfile = !editingProfile;
        ShowFeedback("");
        PageScroll.ScrollToTop();
        Refresh();
        FocusPage();
    }

    void FocusPage()
    {
        if (viewingLatency) LatencyView.FocusAction();
        else if (viewingRules) BackFromLatency.Focus();
        else if (AccountPage.Visibility == Visibility.Visible) Subscription.Focus();
        else Power.Focus();
    }

    internal void OpenLatencyPage()
    {
        viewingRules = false;
        viewingLatency = true;
        ShowFeedback("");
        Refresh();
        FocusPage();
    }

    void OpenLatencyClick(object sender, RoutedEventArgs args) => OpenLatencyPage();

    internal void OpenRulesPage()
    {
        viewingLatency = false;
        viewingRules = true;
        displayedPolicy = null;
        ShowFeedback("");
        Refresh();
        FocusPage();
    }

    void OpenRulesClick(object sender, RoutedEventArgs args) => OpenRulesPage();

    void BackFromLatencyClick(object sender, RoutedEventArgs args)
    {
        viewingLatency = false;
        viewingRules = false;
        ShowFeedback("");
        Refresh();
        FocusPage();
    }

    void RefreshLatency()
    {
        if (viewingLatency) LatencyView.Render(measuredNode, measuredLatency, measuredAt);
    }

    void RefreshCountdown()
    {
        if (!IsVisible) return;
        string text = controller.CheckScheduleText();
        DashboardCountdown.Text = text;
        if (viewingLatency) LatencyView.SetCountdown(text);
    }

    async void SubscriptionKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || !Import.IsEnabled) return;
        args.Handled = true;
        await SubmitEntry();
    }

    async void ImportClick(object sender, RoutedEventArgs args) => await SubmitEntry();

    async Task SubmitEntry()
    {
        var input = Subscription.Text.Trim();
        if (YoutuPortal.Recognizes(input)) await LoginYoutu();
        else await ImportProfile(new("import-url", input));
    }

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

    internal bool QueueYoutuLogin()
    {
        if (loggingIn || !IsVisible) return false;
        loggingIn = true;
        Refresh();
        _ = Dispatcher.InvokeAsync(async () => await LoginYoutu());
        return true;
    }

    async Task LoginYoutu()
    {
        loggingIn = true;
        Refresh();
        try
        {
            if (!IsVisible) return;
            var login = new YoutuLogin { Owner = this };
            if (login.ShowDialog() == true && login.Subscription is { } url)
                await ImportProfile(new("import-url", url));
        }
        finally { loggingIn = false; Refresh(); }
    }

    async Task ImportProfile(CommandRequest request)
    {
        var result = await controller.Execute(request);
        if (!result.Ok) { ShowResult(result); return; }
        editingProfile = false;
        Subscription.Clear();
        Refresh();
        PageScroll.ScrollToTop();
        if (!loggingIn) FocusPage();
    }

    async void LocalClick(object sender, RoutedEventArgs args)
    {
        var file = new OpenFileDialog { Filter = "Clash 配置|*.yaml;*.yml|所有文件|*.*" };
        if (file.ShowDialog(this) == true) await ImportProfile(new("import-yaml", file.FileName));
    }

    async void PowerClick(object sender, RoutedEventArgs args)
    {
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

    async void NodeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!populating && Nodes.SelectedItem is Node node)
            ShowResult(await controller.Execute(new("select", node.Name)));
    }

    async void RegionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (populating || Region.SelectedValue is not string region) return;
        var result = await controller.Execute(new("auto-region", region));
        Refresh();
        ShowResult(result);
    }

    async void RoutePolicyChanged(object sender, SelectionChangedEventArgs args)
    {
        if (populating || RoutePolicy.SelectedValue is not string mode) return;
        var result = await controller.Execute(new("routing-mode", mode));
        Refresh();
        ShowResult(result);
    }

    async void DelayClick(object sender, RoutedEventArgs args)
    {
        var node = controller.State.ActiveNode;
        OpenLatencyPage();
        var result = await controller.Execute(new("delay"));
        if (result.Ok && result.LatencyMs is { } latency)
        {
            measuredNode = node;
            measuredLatency = latency;
            measuredAt = DateTimeOffset.Now;
            RefreshQuality(controller.State);
            RefreshLatency();
        }
        ShowResult(result);
    }

    void OnClosing(object? sender, CancelEventArgs args)
    {
        if (((App)Application.Current).IsExiting) return;
        args.Cancel = true;
        if (!controller.Busy) Hide();
    }

    sealed record Node(string Name)
    {
        public override string ToString() => Name == CoreSession.Automatic ? "自动选择" : Name;
    }
}
