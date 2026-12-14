using System.Globalization;

namespace PersonalTunnel;

internal static class TunnelMetrics
{
    public static string Rate(long? bytes)
    {
        if (bytes is not >= 0) return "—";
        double rate = bytes.Value;
        string[] units = ["B/s", "KB/s", "MB/s", "GB/s"];
        int unit = 0;
        while (rate >= 1000 && unit < units.Length - 1) { rate /= 1000; unit++; }
        string format = unit == 0 || rate >= 100 ? "0" : "0.#";
        return rate.ToString(format, CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string NodeName(TunnelState state) => !state.Connected ? "未连接" :
        state.RoutingMode == "direct" ? "直连" :
        state.ActiveNode is { } node && node != CoreSession.Automatic ? node :
        state.SelectedNode == CoreSession.Automatic && state.AutoRegion != "any"
            ? $"无可用{NodeOptimizer.RegionName(state.AutoRegion)}节点" : "正在选择节点";

    public static string NodeBandwidth(double? download, string? status, bool cancelled = false) =>
        download is { } speed ? $"{speed:0.##} Mbps" : status switch
        {
            "testing" => cancelled ? "未完成" : "下载中",
            "queued" => cancelled ? "未完成" : "等待",
            "pending-ranking" => cancelled ? "未完成" : "待排名",
            "timeout" => "超时",
            "failed" => "失败",
            "skipped" => "跳过",
            "not-ranked" => "未入前30%",
            _ => "未测"
        };

    public static string NodeDelay(LatencyRow entry, bool cancelled = false) => entry.Status switch
    {
        "ok" => $"{entry.LatencyMs} ms",
        "timeout" => "超时",
        "failed" => "连接失败",
        "cancelled" => "已停止",
        _ when cancelled => "未完成",
        "testing" => "测试中",
        _ => "等待"
    };

    public static string LocalTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString(time.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm");

    // A latency-only probe must not make an earlier download result look fresh.
    public static string? MeasurementTimes(LatencyRow? row)
    {
        string? delay = row?.TestedAt is { } ping ? LocalTime(ping) : null;
        string? download = row?.SpeedTestedAt is { } speed ? LocalTime(speed) : null;
        if (delay is null) return download is null ? null : $"下载测速 {download}";
        if (download is null) return $"延迟 {delay}";
        return delay == download ? $"最近测速 {delay}" : $"延迟 {delay}  ·  下载测速 {download}";
    }

    public static DateTimeOffset? NodeTestTime(LatencyRow? row) =>
        row?.SpeedTestedAt is { } speed && (row.TestedAt is null || speed > row.TestedAt) ? speed : row?.TestedAt;
}
