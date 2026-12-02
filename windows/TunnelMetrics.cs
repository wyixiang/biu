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
}
