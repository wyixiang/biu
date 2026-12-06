using System.Collections.ObjectModel;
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
    enum PanelView { Dashboard, Nodes, Subscription, Latency, Rules }
    readonly TunnelController controller;
    readonly DispatcherTimer quotaMidnight = new(DispatcherPriority.Background);
    bool populating, refreshingQuota, sortingNodes, showingAllNodes;
    PanelView currentPage;
    string? pickerRegion;
    readonly ObservableCollection<NodeRow> displayedNodes = [];
    string? displayedPolicy;
    string[]? displayedIkerRules;
    string? lastControllerMessage;

    internal MainWindow(TunnelController controller, bool useTun)
    {
        this.controller = controller;
        InitializeComponent();
        Nodes.ItemsSource = displayedNodes;
        LatencyView.Attach(controller, RefreshLatency);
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
        NodePicker.Visibility = ShowIf(currentPage == PanelView.Nodes);
        LatencyView.Visibility = ShowIf(currentPage == PanelView.Latency);
        RulesView.Visibility = ShowIf(currentPage == PanelView.Rules);
        if (currentPage == PanelView.Rules && (displayedPolicy != state.RoutingMode || displayedIkerRules != controller.LoadedIkerRules))
        {
            displayedPolicy = state.RoutingMode;
            displayedIkerRules = controller.LoadedIkerRules;
            RulesView.Open(state.RoutingMode, displayedIkerRules);
        }
        LatencyPageButton.Visibility = ShowIf(state.ProfileLoaded || controller.Report is not null);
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
        Delay.Visibility = ShowIf(state.Connected && !direct);
        Delay.IsEnabled = idle;
        RefreshLatency();
        RefreshCountdown();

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
                ? state.SelectedNode : $"自动选择 · {AutoRegionLabel(state.AutoRegion)}";
            RegionRow.Visibility = ShowIf(!direct);
            Region.IsEnabled = idle;
            Region.SelectedValue = state.AutoRegion;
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
            : $"{ModeName()} · {(state.SelectedNode == CoreSession.Automatic ? "自动选择" : "手动选点")}";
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
    void OpenNodePickerClick(object sender, RoutedEventArgs args) => ShowPage(PanelView.Nodes);

    void FocusPage()
    {
        switch (currentPage)
        {
            case PanelView.Nodes when NodeSearch.IsVisible:
                NodeSearch.Focus();
                break;
            case PanelView.Subscription:
                Subscription.Focus();
                break;
            case PanelView.Latency:
                LatencyView.FocusAction();
                break;
            case PanelView.Dashboard:
                Power.Focus();
                break;
            default:
                BackToDashboard.Focus();
                break;
        }
    }

    internal void OpenLatencyPage() => ShowPage(PanelView.Latency);
    void OpenLatencyClick(object sender, RoutedEventArgs args) => OpenLatencyPage();
    internal void OpenRulesPage() => ShowPage(PanelView.Rules);
    void OpenRulesClick(object sender, RoutedEventArgs args) => OpenRulesPage();
    void BackToDashboardClick(object sender, RoutedEventArgs args) => ShowPage(PanelView.Dashboard);

    void ShowPage(PanelView page)
    {
        currentPage = page;
        if (page == PanelView.Nodes) showingAllNodes = false;
        if (page == PanelView.Rules) displayedPolicy = null;
        ShowFeedback("");
        PageScroll.ScrollToTop();
        Refresh();
        FocusPage();
    }

    void RefreshLatency()
    {
        RefreshQuality(controller.State);
        if (currentPage == PanelView.Latency) LatencyView.Render();
        else if (currentPage == PanelView.Nodes) RefreshNodePicker();
    }

    static string AutoRegionLabel(string region) => region switch
    {
        "japan" => "仅限日本",
        "us" => "仅限美国",
        _ => "全部地区"
    };

    string PickerTestRegion(TunnelState state) => showingAllNodes ? "any" : state.AutoRegion;

    void RefreshNodePicker()
    {
        var state = controller.State;
        bool direct = state.RoutingMode == "direct";
        bool available = state.Connected && !direct;
        if (pickerRegion != state.AutoRegion)
        {
            pickerRegion = state.AutoRegion;
            showingAllNodes = false;
        }
        bool limited = state.AutoRegion != "any";
        string testRegion = PickerTestRegion(state);
        bool filtered = testRegion != "any";
        var region = NodeOptimizer.RegionName(state.AutoRegion);
        var candidatesInRegion = state.Nodes.Count(name => NodeOptimizer.MatchesRegion(name, state.AutoRegion));
        NodeRegionSummary.Text = !available || !limited ? "" : filtered
            ? candidatesInRegion == 0 ? $"暂无{region}节点" : $"{candidatesInRegion} 个{region}节点"
            : $"全部 {state.Nodes.Count(name => NodeOptimizer.MatchesRegion(name, "any"))} 个节点";
        ToggleNodeRegion.Visibility = ShowIf(available && limited);
        ToggleNodeRegion.Content = filtered ? "显示全部" : $"只看{region}";
        NodeFilter.Visibility = ShowIf(available);
        NodeColumns.Visibility = ShowIf(available);
        Nodes.IsEnabled = available && !state.Busy;
        var report = controller.Report;
        bool running = report?.Status == "running";
        TestPickerNodes.Visibility = ShowIf(available || running);
        TestPickerNodes.IsEnabled = running || (available && !state.Busy &&
            state.Nodes.Any(name => NodeOptimizer.MatchesRegion(name, testRegion)));
        TestPickerNodes.Content = running ? "停止测速" : "开始测速";
        TestPickerNodes.ToolTip = running ? null : $"测试{NodeOptimizer.RegionName(testRegion)}的节点";
        NodeTestStatus.Text = report?.Status switch
        {
            "running" => $"{NodeOptimizer.RegionName(report.Region)} · 延迟已测 {report.Rows.Count(row => row.TestedAt.HasValue)}/{report.Rows.Length}",
            "completed" => $"{NodeOptimizer.RegionName(report.Region)} · 测速完成 {report.FinishedAt?.ToLocalTime():HH:mm}",
            "cancelled" => "测速已停止",
            "failed" => "测速中断",
            _ => ""
        };
        NodeTestStatus.Visibility = ShowIf(available && NodeTestStatus.Text.Length > 0);
        NodeSort.Content = sortingNodes ? "恢复默认顺序" : "按延迟排序";
        string query = NodeSearch.Text.Trim();
        NodeSearchHint.Visibility = ShowIf(NodeSearch.Text.Length == 0);

        NodeRow[] rows = [];
        if (available)
        {
            var latest = controller.NodeResults;
            var progress = running ? report?.Rows.ToLookup(row => row.Name) : null;
            var candidates = state.Nodes.Where(name => name == CoreSession.Automatic ||
                NodeOptimizer.MatchesRegion(name, testRegion)).Select(name =>
            {
                bool auto = name == CoreSession.Automatic;
                string label = auto ? "自动选择" : name;
                bool active = name == state.ActiveNode;
                string badge = active ? "当前使用" : name == state.SelectedNode ? "已选择" : "";
                var sample = latest.GetValueOrDefault(name) ?? progress?[name].FirstOrDefault();
                string latency = auto ? "" : sample is null ? "未测" : TunnelMetrics.NodeDelay(sample);
                string speed = auto ? "" : TunnelMetrics.NodeBandwidth(sample?.DownloadMbps, sample?.SpeedStatus);
                return new NodeRow(name, label, badge, active, sample?.LatencyMs, latency, speed);
            }).Where(row => row.Label.Contains(query, StringComparison.OrdinalIgnoreCase));
            var ordered = candidates.OrderBy(row => row.Name != CoreSession.Automatic);
            rows = (sortingNodes ? ordered.ThenBy(row => row.Delay ?? int.MaxValue)
                : ordered.ThenBy(row => !row.Active)).ToArray();
        }
        for (int i = 0; i < rows.Length; i++)
        {
            if (i == displayedNodes.Count) displayedNodes.Add(rows[i]);
            else if (displayedNodes[i] != rows[i]) displayedNodes[i] = rows[i];
        }
        while (displayedNodes.Count > rows.Length) displayedNodes.RemoveAt(displayedNodes.Count - 1);
        NodeEmpty.Visibility = ShowIf(rows.Length == 0);
        NodeEmpty.Text = direct ? "直连模式无需选择代理节点。" : !state.Connected ? "连接后可以选择节点。"
            : query.Length > 0 && filtered ? "所选地区内没有匹配的节点。"
            : query.Length > 0 ? "没有匹配的节点。" : "当前订阅没有可选节点。";
    }

    async void TestPickerNodesClick(object sender, RoutedEventArgs args)
    {
        ShowFeedback("");
        var request = controller.Report?.Status == "running"
            ? new CommandRequest("latency-cancel") : new CommandRequest("latency-start", PickerTestRegion(controller.State));
        ShowResult(await controller.Execute(request));
    }

    void SearchNodesChanged(object sender, TextChangedEventArgs args)
    {
        if (currentPage == PanelView.Nodes) RefreshNodePicker();
    }

    void SortNodesClick(object sender, RoutedEventArgs args)
    {
        sortingNodes = !sortingNodes;
        RefreshNodePicker();
    }

    void ToggleNodeRegionClick(object sender, RoutedEventArgs args)
    {
        showingAllNodes = !showingAllNodes;
        RefreshNodePicker();
    }

    void RefreshCountdown()
    {
        if (!IsVisible) return;
        string text = controller.CheckScheduleText();
        DashboardCountdown.Text = text;
        if (currentPage == PanelView.Latency) LatencyView.SetCountdown(text);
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

    async void ChooseNodeClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string node })
            ShowResult(await controller.Execute(new("select", node)));
    }

    async void RegionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (populating || Region.SelectedValue is not string region) return;
        var result = await controller.Execute(new("auto-region", region));
        Refresh();
        ShowResult(result);
    }

    async void RoutePolicyChanged(object sender, RoutedEventArgs args)
    {
        if (populating || sender is not RadioButton { Tag: string mode } || controller.State.RoutingMode == mode) return;
        var result = await controller.Execute(new("routing-mode", mode));
        Refresh();
        ShowResult(result);
    }

    async void DelayClick(object sender, RoutedEventArgs args)
    {
        OpenLatencyPage();
        ShowResult(await controller.Execute(new("delay")));
    }

    void OnClosing(object? sender, CancelEventArgs args)
    {
        if (((App)Application.Current).IsExiting) return;
        args.Cancel = true;
        if (!controller.Busy) Hide();
    }

    sealed record NodeRow(string Name, string Label, string Badge, bool Active, int? Delay, string Latency, string Speed)
    {
        public bool Highlighted => Badge.Length > 0;
        public string AccessibleName => Name == CoreSession.Automatic ? $"{Label} {Badge}".Trim()
            : $"{Label} {Badge}，延迟 {Latency}，下载速度 {Speed}";
    }
}
