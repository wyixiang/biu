using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PersonalTunnel;

public partial class NodePanelView : UserControl
{
    readonly ObservableCollection<DisplayRow> rows = [];
    TunnelController? controller;
    string? actionError, configuredRegion;
    bool sortBySpeed, showingAll, updatingRegion;

    public NodePanelView()
    {
        InitializeComponent();
        NodeList.ItemsSource = rows;
    }

    internal void Attach(TunnelController owner) => controller = owner;
    internal void FocusSearch() => NodeSearch.Focus();
    internal void SetCountdown(string value) => LatencyCountdown.Text = value;

    static Visibility ShowIf(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    static bool CanSelect(TunnelState state) => state.Connected && state.RoutingMode != "direct";

    string VisibleRegion(TunnelState state) =>
        !CanSelect(state) || showingAll ? "any" : state.AutoRegion;

    internal void Render()
    {
        if (controller is null) return;
        var state = controller.State;
        var latest = controller.NodeResults;
        var report = controller.Report;
        var runningReport = report is { Status: "running" } ? report : null;
        bool picking = CanSelect(state);
        bool direct = state.RoutingMode == "direct";
        if (configuredRegion != state.AutoRegion)
        {
            configuredRegion = state.AutoRegion;
            showingAll = false;
        }
        string region = VisibleRegion(state);
        string query = NodeSearch.Text.Trim();
        string? active = state.ActiveNode;
        var probeRows = runningReport?.Rows.ToDictionary(row => row.Name, StringComparer.Ordinal);
        IEnumerable<string> names = state.Connected ? state.Nodes : latest.Keys;
        string[] candidates = names.Where(name => NodeOptimizer.MatchesRegion(name, region)).ToArray();

        bool canStart = state.Connected && !state.Busy && runningReport is null;
        bool hasRegionNodes = state.Nodes.Any(name => NodeOptimizer.MatchesRegion(name, state.AutoRegion));
        TestAllLatency.IsEnabled = runningReport is not null || (canStart && state.Nodes.Any(name => NodeOptimizer.MatchesRegion(name, "any")));
        TestAllLatency.Content = runningReport is not null ? "停止测试" : "全量测速";
        TestAllLatency.ToolTip = runningReport is not null ? null : "测订阅中所有节点的延迟，再并行测速延迟前 30% 和当前节点";
        TestTopLatency.IsEnabled = canStart && (hasRegionNodes || active is not null);
        TestRegionLatency.Visibility = ShowIf(picking && state.AutoRegion != "any");
        TestRegionLatency.IsEnabled = canStart && hasRegionNodes;
        TestRegionLatency.Content = $"测{NodeOptimizer.RegionName(state.AutoRegion)}";
        TestCurrentLatency.Visibility = ShowIf(picking);
        TestCurrentLatency.IsEnabled = active is not null && !state.Busy && runningReport is null;
        TestScope.Text = !state.Connected ? "连接后可切换和测速。已保存的结果可随时查看。"
            : (region == "any" ? "显示全部节点" : $"只显示{NodeOptimizer.RegionName(region)}节点") +
              (picking ? " · 双击节点或按 Enter 切换" : "");
        var activeResult = active is null ? null : latest.GetValueOrDefault(active);
        string ping = activeResult is null ? "" : $"   {TunnelMetrics.NodeDelay(activeResult)}";
        string time = activeResult?.TestedAt is { } at ? $"（{at.ToLocalTime():HH:mm:ss}）" : "";
        CurrentLatency.Text = $"当前节点   {TunnelMetrics.NodeName(state)}{ping}{time}";

        RegionControls.Visibility = ShowIf(!direct);
        Region.IsEnabled = !state.Busy;
        updatingRegion = true;
        Region.SelectedValue = state.AutoRegion;
        updatingRegion = false;
        ToggleRegion.Visibility = ShowIf(picking && state.AutoRegion != "any");
        ToggleRegion.Content = showingAll ? $"只看{NodeOptimizer.RegionName(state.AutoRegion)}" : "显示全部";
        SearchHint.Visibility = ShowIf(NodeSearch.Text.Length == 0);

        var nodeRows = candidates.Where(name => name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(name => new DisplayRow(name, latest.GetValueOrDefault(name), probeRows?.GetValueOrDefault(name),
                name == active ? "当前" : ""));
        if (runningReport is null)
            nodeRows = nodeRows.OrderByDescending(row => sortBySpeed ? row.Entry?.DownloadMbps ?? -1 : 0)
                .ThenBy(row => row.Entry?.LatencyMs ?? int.MaxValue).ThenBy(row => row.Name, StringComparer.Ordinal);
        var ordered = nodeRows.ToList();
        if (picking && state.Nodes.Contains(CoreSession.Automatic) && "自动选择".Contains(query, StringComparison.Ordinal))
            ordered.Insert(0, new(CoreSession.Automatic, null, null, state.SelectedNode == CoreSession.Automatic ? "已选择" : ""));

        if (runningReport is not null)
        {
            int delays = runningReport.Rows.Count(row => row.TestedAt.HasValue);
            int downloads = runningReport.Rows.Count(row => row.SpeedTestedAt.HasValue);
            int speedTargets = downloads + runningReport.Rows.Count(row => row.SpeedStatus is "queued" or "testing");
            RoundSummary.Text = runningReport.TopOnly ? $"正在测前 3 · {NodeOptimizer.RegionName(runningReport.Region)}"
                : runningReport.Region == "any" ? "正在全量测速" : $"正在测速 · {NodeOptimizer.RegionName(runningReport.Region)}";
            RoundDetails.Text = $"延迟 {delays}/{runningReport.Rows.Length}  ·  下载 {downloads}/{speedTargets}";
            RoundProgress.Maximum = Math.Max(runningReport.Rows.Length + speedTargets, 1);
            RoundProgress.Value = delays + downloads;
        }
        else
        {
            RoundSummary.Text = "";
            int delayTotal = ordered.Count(row => row.Entry?.TestedAt is not null);
            int speedTotal = ordered.Count(row => row.Entry?.SpeedTestedAt is not null);
            RoundDetails.Text = delayTotal == 0 && speedTotal == 0 ? ""
                : $"延迟 {ordered.Count(row => row.Entry?.LatencyMs is not null)}/{delayTotal} 成功  ·  " +
                  $"下载 {ordered.Count(row => row.Entry?.DownloadMbps is not null)}/{speedTotal} 成功";
        }
        RoundSummary.Visibility = ShowIf(RoundSummary.Text.Length > 0);
        RoundDetails.Visibility = ShowIf(RoundDetails.Text.Length > 0);
        RoundProgress.Visibility = ShowIf(runningReport is not null);
        SortDelay.Content = sortBySpeed ? "延迟" : "延迟 ↑";
        SortSpeed.Content = sortBySpeed ? "下载速度 ↓" : "下载速度";
        SortDelay.IsEnabled = SortSpeed.IsEnabled = runningReport is null && ordered.Any(row => row.Entry is not null);
        Notice.Text = actionError ?? report?.Notice ?? "";
        Notice.Visibility = ShowIf(Notice.Text.Length > 0);
        SubscriptionEvent.Text = state.HealthUpdateNotice ?? "";
        SubscriptionEvent.Visibility = ShowIf(SubscriptionEvent.Text.Length > 0);
        EmptyState.Visibility = ShowIf(ordered.Count == 0);
        EmptyState.Text = query.Length != 0 ? "没有匹配的节点。"
            : state.Connected ? "当前地区没有节点。" : "暂时没有测速记录。";

        string? selected = (NodeList.SelectedItem as DisplayRow)?.Name;
        for (int i = 0; i < ordered.Count; i++)
        {
            if (i == rows.Count) rows.Add(ordered[i]);
            else if (rows[i] != ordered[i]) rows[i] = ordered[i];
        }
        while (rows.Count > ordered.Count) rows.RemoveAt(rows.Count - 1);
        if (selected is not null && NodeList.SelectedItem is null)
            NodeList.SelectedItem = rows.FirstOrDefault(row => row.Name == selected);
    }

    void SearchChanged(object sender, TextChangedEventArgs e) => Render();
    void ToggleRegionClick(object sender, RoutedEventArgs e) { showingAll = !showingAll; Render(); }
    void SortDelayClick(object sender, RoutedEventArgs e) { sortBySpeed = false; Render(); }
    void SortSpeedClick(object sender, RoutedEventArgs e) { sortBySpeed = true; Render(); }

    async Task Execute(CommandRequest request)
    {
        if (controller is null) return;
        actionError = null;
        var result = await controller.Execute(request);
        if (!result.Ok) actionError = result.Message;
        Render();
    }

    async void RegionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingRegion && Region.SelectedValue is string region && controller?.State.AutoRegion != region)
            await Execute(new("auto-region", region));
    }

    async void TestClick(object sender, RoutedEventArgs e)
    {
        if (controller is null) return;
        if (controller.Report is { Status: "running" })
        {
            await Execute(new("latency-cancel"));
            return;
        }
        showingAll = sender == TestAllLatency;
        string scope = sender == TestTopLatency ? "top3" : showingAll ? "any" : controller.State.AutoRegion;
        await Execute(new("latency-start", scope));
    }

    async void TestCurrentClick(object sender, RoutedEventArgs e) => await Execute(new("delay"));

    async void NodeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not ListViewItem { DataContext: DisplayRow row }) return;
        e.Handled = true;
        await Choose(row);
    }

    async void NodeListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || NodeList.SelectedItem is not DisplayRow row) return;
        e.Handled = true;
        await Choose(row);
    }

    async Task Choose(DisplayRow row)
    {
        if (controller?.State is not { Busy: false } state || !CanSelect(state) || state.SelectedNode == row.Name) return;
        await Execute(new("select", row.Name));
    }

    sealed record DisplayRow(string Name, LatencyRow? Entry, LatencyRow? Progress, string Badge)
    {
        bool Automatic => Name == CoreSession.Automatic;
        LatencyRow? DisplayDelay => Progress is { Status: "pending" or "testing" } ? Progress : Entry ?? Progress;
        public string Label => Automatic ? "自动选择" : Name;
        public Visibility BadgeVisibility => ShowIf(Badge.Length > 0);
        public string Time => Automatic ? "" : TunnelMetrics.NodeTestTime(Entry)?.ToLocalTime().ToString("HH:mm:ss") ?? "—";
        public string? LatencyTime => Entry?.TestedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string? SpeedTime => Entry?.SpeedTestedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string Bandwidth => Automatic ? "" : Progress is { SpeedStatus: "pending-ranking" or "queued" or "testing" }
            ? TunnelMetrics.NodeBandwidth(null, Progress.SpeedStatus)
            : TunnelMetrics.NodeBandwidth(Entry?.DownloadMbps ?? Progress?.DownloadMbps, Entry?.SpeedStatus ?? Progress?.SpeedStatus);
        public string Result => Automatic ? "" : DisplayDelay is { } sample ? TunnelMetrics.NodeDelay(sample) : "未测";
        public Brush ResultBrush => DisplayDelay?.Status switch
        {
            "ok" => Brushes.DarkSlateBlue,
            "timeout" or "failed" => Brushes.Sienna,
            _ => Brushes.SlateGray
        };
        public string AccessibleName => Automatic ? $"{Label} {Badge}".Trim()
            : $"{Label} {Badge}，延迟 {Result}，下载速度 {Bandwidth}，更新时间 {Time}";
    }
}
