using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PersonalTunnel;

public partial class LatencyResultsView : UserControl
{
    readonly ObservableCollection<DisplayRow> rows = [];
    TunnelController? controller;
    Action? redraw;
    string? actionError;
    bool sortBySpeed;

    public LatencyResultsView()
    {
        InitializeComponent();
        LatencyList.ItemsSource = rows;
    }

    internal void Attach(TunnelController owner, Action refresh)
    {
        controller = owner;
        redraw = refresh;
    }

    internal void FocusAction() => TestAllLatency.Focus();
    internal void SetCountdown(string value) => LatencyCountdown.Text = value;

    static string RegionName(string region) => region switch
    {
        "japan" => "仅限日本",
        "us" => "仅限美国",
        _ => "全部地区"
    };

    internal void Render()
    {
        if (controller is null) return;
        var state = controller.State;
        var report = controller.Report;
        var latest = controller.NodeResults;
        bool running = report?.Status == "running";
        bool direct = state.RoutingMode == "direct";
        string region = state.SelectedNode == CoreSession.Automatic ? state.AutoRegion : "any";
        TestAllLatency.IsEnabled = running || (state.Connected && !state.Busy);
        TestAllLatency.Content = running ? "停止测试" : latest.Count == 0 ? "开始测试" : "重新测试";
        TestScope.Text = !state.Connected ? "连接后可以测试。已保存的结果可随时查看。"
            : $"{RegionName(region)}  ·  下载测速覆盖延迟前 30%{(direct ? "" : "及当前节点")}，每个最多 512 KiB";

        string? active = state.ActiveNode;
        TestCurrentLatency.Visibility = state.Connected && !direct ? Visibility.Visible : Visibility.Collapsed;
        TestCurrentLatency.IsEnabled = active is not null && !state.Busy && !running;
        var activeResult = active is null ? null : latest.GetValueOrDefault(active);
        string ping = activeResult is null ? "" : $"   {TunnelMetrics.NodeDelay(activeResult)}";
        string time = activeResult?.TestedAt is { } at ? $"（{at.ToLocalTime():HH:mm:ss}）" : "";
        CurrentLatency.Text = $"当前节点   {TunnelMetrics.NodeName(state)}{ping}{time}";

        var availableNodes = state.Nodes.ToHashSet(StringComparer.Ordinal);
        var results = latest.Values.Where(row => !state.Connected || availableNodes.Contains(row.Name));
        LatencyRow[] ordered;
        if (running && report is not null)
        {
            var participants = report.Rows.Select(row => row.Name).ToHashSet(StringComparer.Ordinal);
            ordered = [.. report.Rows.Select(row => latest.GetValueOrDefault(row.Name) ?? row),
                .. results.Where(row => !participants.Contains(row.Name))];
            int delays = report.Rows.Count(row => row.TestedAt.HasValue);
            int downloads = report.Rows.Count(row => row.SpeedTestedAt.HasValue);
            int speedTargets = downloads + report.Rows.Count(row => row.SpeedStatus is "queued" or "testing");
            RoundSummary.Text = "正在测速";
            RoundDetails.Text = $"{RegionName(report.Region)}  ·  延迟 {delays}/{report.Rows.Length}  ·  下载 {downloads}/{speedTargets}";
            RoundProgress.Maximum = Math.Max(report.Rows.Length + speedTargets, 1);
            RoundProgress.Value = delays + downloads;
        }
        else
        {
            ordered = results.OrderByDescending(row => sortBySpeed ? row.DownloadMbps ?? -1 : 0)
                .ThenBy(row => row.LatencyMs ?? int.MaxValue).ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();
            RoundSummary.Text = "最新节点测速结果";
            int delaySuccess = ordered.Count(row => row.LatencyMs.HasValue);
            int speedSuccess = ordered.Count(row => row.DownloadMbps.HasValue);
            RoundDetails.Text = $"延迟 {delaySuccess}/{ordered.Count(row => row.TestedAt.HasValue)} 成功  ·  " +
                $"下载 {speedSuccess}/{ordered.Count(row => row.SpeedTestedAt.HasValue)} 成功";
        }
        RoundDetails.Visibility = ordered.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RoundProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        SortDelay.Content = sortBySpeed ? "延迟" : "延迟 ↑";
        SortSpeed.Content = sortBySpeed ? "下载速度 ↓" : "下载速度";
        SortDelay.IsEnabled = SortSpeed.IsEnabled = ordered.Length > 0 && !running;
        Notice.Text = actionError ?? report?.Notice ?? "";
        Notice.Visibility = Notice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SubscriptionEvent.Text = state.HealthUpdateNotice ?? "";
        SubscriptionEvent.Visibility = SubscriptionEvent.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = ordered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < ordered.Length; i++)
        {
            var item = new DisplayRow(ordered[i], ordered[i].Name == active);
            if (i == rows.Count) rows.Add(item);
            else if (rows[i] != item) rows[i] = item;
        }
        while (rows.Count > ordered.Length) rows.RemoveAt(rows.Count - 1);
    }

    void SortDelayClick(object sender, RoutedEventArgs e) { sortBySpeed = false; redraw?.Invoke(); }
    void SortSpeedClick(object sender, RoutedEventArgs e) { sortBySpeed = true; redraw?.Invoke(); }

    async void TestClick(object sender, RoutedEventArgs e)
    {
        if (controller is null) return;
        actionError = null;
        bool stop = controller.Report?.Status == "running";
        var result = await controller.Execute(new(stop ? "latency-cancel" : "latency-start"));
        if (!result.Ok) actionError = result.Message;
        redraw?.Invoke();
    }

    async void TestCurrentClick(object sender, RoutedEventArgs e)
    {
        if (controller is null) return;
        actionError = null;
        var result = await controller.Execute(new("delay"));
        if (!result.Ok) actionError = result.Message;
        redraw?.Invoke();
    }

    sealed record DisplayRow(LatencyRow Entry, bool Active)
    {
        public string Name => Entry.Name;
        public Visibility CurrentBadge => Active ? Visibility.Visible : Visibility.Collapsed;
        public string Time => TunnelMetrics.NodeTestTime(Entry)?.ToLocalTime().ToString("HH:mm:ss") ?? "—";
        public string? LatencyTime => Entry.TestedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string? SpeedTime => Entry.SpeedTestedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string Bandwidth => TunnelMetrics.NodeBandwidth(Entry.DownloadMbps, Entry.SpeedStatus);
        public string Result => TunnelMetrics.NodeDelay(Entry);
        public Brush ResultBrush => Entry.Status switch
        {
            "ok" => Brushes.DarkSlateBlue,
            "timeout" or "failed" => Brushes.Sienna,
            _ => Brushes.SlateGray
        };
        public string AccessibleName => $"{Name}，{(Active ? "当前节点，" : "")}{Result}，{Bandwidth}，{Time}";
    }
}
