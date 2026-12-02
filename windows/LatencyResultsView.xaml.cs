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
    bool showingPrevious;
    string? actionError;
    LatencyReport? rendered;
    string? renderedActive;
    DateTimeOffset? renderedAutoAt;
    bool renderedAutomatic;
    bool sortBySpeed, renderedSpeedSort;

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

    internal void Render(string? measuredNode, int? measuredLatency, DateTimeOffset measuredAt)
    {
        if (controller is null) return;
        var state = controller.State;
        var latest = controller.Report;
        var previous = controller.LastCompletedReport;
        bool hasPrevious = previous is not null && latest is not null && previous.StartedAt != latest.StartedAt;
        if (!hasPrevious) showingPrevious = false;
        var report = showingPrevious ? previous : latest;
        bool autoHistory = AutomaticHistory.IsChecked == true;
        bool running = latest?.Status == "running";
        bool direct = state.RoutingMode == "direct";
        string region = state.SelectedNode == CoreSession.Automatic ? state.AutoRegion : "any";
        TestAllLatency.IsEnabled = running || (state.Connected && !state.Busy);
        TestAllLatency.Content = running ? "停止测试" : report is null ? "开始测试" : "重新测试";
        TestScope.Text = !state.Connected ? "连接后可以测试。已保存的结果可随时查看。"
            : $"{RegionName(region)}  ·  下载测速覆盖延迟前 30%{(direct ? "" : "及当前节点")}，每个最多 512 KiB";

        string? active = state.ActiveNode;
        var activeResult = report?.Rows.FirstOrDefault(x => x.Name == active && x.Status is "ok" or "timeout" or "failed");
        var reading = state.NodeQuality.FirstOrDefault(x => x.Name == active);
        int? ms = reading?.LatencyMs;
        DateTimeOffset? when = ms.HasValue ? state.LastNodeCheck : null;
        string? failure = null;
        if (activeResult?.TestedAt is { } tested && (!when.HasValue || tested > when))
        {
            ms = activeResult.LatencyMs;
            failure = activeResult.Status switch { "timeout" => "超时", "failed" => "连接失败", _ => null };
            when = tested;
        }
        if (measuredNode == active && measuredLatency.HasValue && (!when.HasValue || measuredAt >= when))
        {
            ms = measuredLatency;
            failure = null;
            when = measuredAt;
        }
        string ping = ms.HasValue ? $"   {ms} ms" : failure is not null ? $"   {failure}" : "";
        string time = when is { } at ? $"（{at.ToLocalTime():HH:mm:ss}）" : "";
        CurrentLatency.Text = $"当前节点   {TunnelMetrics.NodeName(state)}{ping}{time}";

        PreviousRound.Visibility = !autoHistory && hasPrevious ? Visibility.Visible : Visibility.Collapsed;
        PreviousRound.Content = showingPrevious ? "返回本轮" : "上次完整结果";
        LatencyRow[] results = autoHistory
            ? state.NodeQuality.Select(x => new LatencyRow(x.Name, x.LatencyMs, x.LatencyMs.HasValue ? "ok" : "failed",
                state.LastNodeCheck, x.DownloadMbps, x.SpeedStatus)).ToArray()
            : report?.Rows ?? [];
        int success = results.Count(x => x.Status == "ok");
        int failed = results.Count(x => x.Status is "timeout" or "failed");
        int measuredSpeeds = results.Count(x => x.DownloadMbps.HasValue);
        int attemptedSpeeds = results.Count(x => x.SpeedStatus is "ok" or "timeout" or "failed");
        int speedTargets = results.Count(x => x.SpeedStatus is "ok" or "timeout" or "failed" or "testing" or "queued");
        string title = report?.Status switch
        {
            "running" => "正在测试",
            "completed" => "测试完成",
            "cancelled" => "已停止测试",
            "failed" => "测试中断",
            _ => "测试结果"
        };
        string counts = $"延迟 {success}/{success + failed} 成功  ·  下载 {measuredSpeeds}/{speedTargets} 成功";
        RoundSummary.Text = report is null ? title : $"{title}   {counts}";
        RoundDetails.Text = report is null ? "" :
            $"{report.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}  ·  {RegionName(report.Region)}  ·  " +
            (report.Status == "running" ? $"已测延迟 {success + failed}/{results.Length}，下载 {attemptedSpeeds}/{speedTargets}" :
             $"{results.Length} 个节点");
        RoundDetails.Visibility = report is null ? Visibility.Collapsed : Visibility.Visible;
        RoundProgress.Visibility = report?.Status == "running" ? Visibility.Visible : Visibility.Collapsed;
        RoundProgress.Maximum = Math.Max(results.Length + speedTargets, 1);
        RoundProgress.Value = success + failed + attemptedSpeeds;
        if (autoHistory)
        {
            RoundSummary.Text = state.LastNodeCheck.HasValue ? $"最近自动测速   {counts}" : "自动测速结果";
            RoundDetails.Text = state.LastNodeCheck is { } last
                ? $"{last.ToLocalTime():yyyy-MM-dd HH:mm:ss}  ·  下载速度仅对本轮参与带宽测试的节点显示"
                : "";
            RoundDetails.Visibility = state.LastNodeCheck.HasValue ? Visibility.Visible : Visibility.Collapsed;
            RoundProgress.Visibility = Visibility.Collapsed;
        }
        LastColumn.Text = autoHistory ? "记录时间" : "测试时间";
        SortDelay.Content = sortBySpeed ? "延迟" : "延迟 ↑";
        SortSpeed.Content = sortBySpeed ? "下载速度 ↓" : "下载速度";
        SortDelay.IsEnabled = SortSpeed.IsEnabled = results.Length > 0 && (autoHistory || report?.Status != "running");
        Notice.Text = actionError ?? report?.Notice ?? "";
        Notice.Visibility = Notice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SubscriptionEvent.Text = state.HealthUpdateNotice ?? "";
        SubscriptionEvent.Visibility = SubscriptionEvent.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Text = autoHistory ? "当前连接还没有自动测速样本" : "还没有这份订阅的测速记录";
        if (!ReferenceEquals(rendered, report) || renderedActive != active || renderedAutomatic != autoHistory ||
            renderedAutoAt != state.LastNodeCheck || renderedSpeedSort != sortBySpeed)
        {
            rendered = report;
            renderedActive = active;
            renderedAutoAt = state.LastNodeCheck;
            renderedAutomatic = autoHistory;
            renderedSpeedSort = sortBySpeed;
            var ordered = results;
            if (autoHistory || report?.Status != "running")
            {
                ordered = results.OrderByDescending(x => sortBySpeed ? x.DownloadMbps ?? -1 : 0)
                    .ThenBy(x => x.LatencyMs ?? int.MaxValue).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
            }
            for (int i = 0; i < ordered.Length; i++)
            {
                var item = new DisplayRow(ordered[i], ordered[i].Name == active, !autoHistory && report?.Status == "cancelled");
                if (i == rows.Count) rows.Add(item);
                else if (rows[i] != item) rows[i] = item;
            }
            while (rows.Count > ordered.Length) rows.RemoveAt(rows.Count - 1);
        }
    }

    void PreviousClick(object sender, RoutedEventArgs e)
    {
        showingPrevious = !showingPrevious;
        redraw?.Invoke();
    }

    void HistoryChanged(object sender, RoutedEventArgs e) => redraw?.Invoke();
    void SortDelayClick(object sender, RoutedEventArgs e) { sortBySpeed = false; redraw?.Invoke(); }
    void SortSpeedClick(object sender, RoutedEventArgs e) { sortBySpeed = true; redraw?.Invoke(); }

    async void TestClick(object sender, RoutedEventArgs e)
    {
        if (controller is null) return;
        actionError = null;
        showingPrevious = false;
        ManualHistory.IsChecked = true;
        bool stop = controller.Report?.Status == "running";
        var result = await controller.Execute(new(stop ? "latency-cancel" : "latency-start"));
        if (!result.Ok) actionError = result.Message;
        redraw?.Invoke();
    }

    sealed record DisplayRow(LatencyRow Entry, bool Active, bool Cancelled)
    {
        public string Name => Entry.Name;
        public Visibility CurrentBadge => Active || Entry.ActiveAtStart ? Visibility.Visible : Visibility.Collapsed;
        public string BadgeText => Active ? "当前" : "开测时";
        public string Time => Entry.TestedAt?.ToLocalTime().ToString("HH:mm:ss") ?? "—";
        public string Bandwidth => Entry.DownloadMbps is { } speed ? $"{speed:0.##} Mbps" : Entry.SpeedStatus switch
        {
            "testing" => Cancelled ? "未完成" : "下载中",
            "queued" => Cancelled ? "未完成" : "等待",
            "pending-ranking" => Cancelled ? "未完成" : "待排名",
            "timeout" => "超时",
            "failed" => "失败",
            "skipped" => "跳过",
            "not-ranked" => "未入前30%",
            _ => "未测"
        };
        public string Result => Entry.Status switch
        {
            "ok" => $"{Entry.LatencyMs} ms",
            "timeout" => "超时",
            "failed" => "连接失败",
            "cancelled" => "已停止",
            _ when Cancelled => "未完成",
            "testing" => "测试中",
            _ => "等待"
        };
        public Brush ResultBrush => Entry.Status switch
        {
            "ok" => Brushes.DarkSlateBlue,
            "timeout" or "failed" => Brushes.Sienna,
            _ => Brushes.SlateGray
        };
        public string AccessibleName => $"{Name}，{(Active ? "当前节点，" : "")}{Result}，{Bandwidth}，{Time}";
    }
}
