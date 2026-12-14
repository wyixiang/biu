using System.IO;
using System.Text.Json;

namespace PersonalTunnel;

internal sealed record TrafficTopSource(string Target, long UploadBytes, long DownloadBytes, long TotalBytes,
    long DirectBytes, long ProxyBytes, int Machines, int DaysSeen);
internal sealed record TrafficTopTool(string Tool, long UploadBytes, long DownloadBytes, long TotalBytes,
    long DirectBytes, long ProxyBytes, int Machines, int DaysSeen, TrafficTopSource[] TopSources);
internal sealed record TrafficReport(int Machines, int DaysWithData, long EngineBytes, long AttributedBytes,
    long DirectBytes, long ProxyBytes, long UnattributedBytes, TrafficTopSource[] TopSources, int IgnoredFiles,
    long UnknownToolBytes, TrafficTopTool[] TopTools);

internal sealed class TrafficLogExchange(DateOnly firstDay, DateOnly lastDay)
{
    const int TopCount = 10;
    readonly Dictionary<string, Source> totals = new(StringComparer.Ordinal);
    readonly Dictionary<string, Source> tools = new(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, Source>> destinations = new(StringComparer.Ordinal);
    int toolTargetCount;
    readonly HashSet<DateOnly> daysWithTraffic = [];
    TrafficBytes engine;
    int machines, ignoredFiles;

    sealed class Source
    {
        public TrafficBytes Direct, Proxy;
        public int Machines;
        public readonly HashSet<DateOnly> Days = [];
    }

    public static TrafficReport Local(int days)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var firstDay = today.AddDays(1 - days);
        var exchange = new TrafficLogExchange(firstDay, today);
        exchange.AddMachine(Read(firstDay, today));
        return exchange.Report();
    }

    public static TrafficDay[] Read(DateOnly firstDay, DateOnly lastDay)
    {
        var days = new List<TrafficDay>();
        int remaining = TrafficAudit.MaxTargets;
        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            var file = Path.Combine(RoutingLog.DirectoryPath, $"{TrafficAudit.FilePrefix}{day:yyyy-MM-dd}.jsonl");
            if (!File.Exists(file)) continue;
            var counts = new Dictionary<(string Target, bool ViaProxy), TrafficBucket>();
            var observed = default(TrafficBytes);
            using var stream = RouteLogExchange.OpenRead(file, TrafficAudit.MaxDailyBytes);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                TrafficDay? batch;
                try { batch = JsonSerializer.Deserialize<TrafficDay>(line, CommandProtocol.Json); }
                catch (JsonException) { continue; }
                if (batch?.Day != day || !Valid(batch)) continue;
                observed += batch.Engine;
                foreach (var row in batch.Targets)
                {
                    var key = (row.Target, row.ViaProxy);
                    if (!counts.TryGetValue(key, out var bucket))
                    {
                        if (remaining == 0) throw new TunnelException("流量目标过多，请缩小统计天数。");
                        counts.Add(key, bucket = new());
                        remaining--;
                    }
                    bucket.Merge(row);
                }
            }
            if (observed.Total != 0 || counts.Count != 0)
                days.Add(new(day, observed, counts.Select(row => row.Value.Row(row.Key)).ToArray()));
        }
        return days.ToArray();
    }

    public void AddMachine(TrafficDay[]? source)
    {
        if (source is null || source.Length == 0) return;
        if (source.Length > 14 || source.Any(day => day is null || !Valid(day)) ||
            source.Select(day => day.Day).Distinct().Count() != source.Length ||
            source.Sum(day => (long)day.Targets.Length) > TrafficAudit.MaxTargets)
        {
            ignoredFiles++;
            return;
        }
        var included = source.Where(day => day.Day >= firstDay && day.Day <= lastDay).ToArray();
        if (!included.Any(day => day.Engine.Total != 0 || day.Targets.Length != 0)) return;
        machines++;
        var seen = new HashSet<Source>();
        void Count(Dictionary<string, Source> table, string name, DateOnly day, bool viaProxy, TrafficBytes delta)
        {
            if (!table.TryGetValue(name, out var current))
            {
                if (table.Count >= TrafficAudit.MaxTargets ||
                    (table != totals && table != tools && ++toolTargetCount > TrafficAudit.MaxTargets))
                    throw new TunnelException("流量摘要条目超过上限，请缩小合并天数。");
                table[name] = current = new Source();
            }
            if (viaProxy) current.Proxy += delta;
            else current.Direct += delta;
            if (seen.Add(current)) current.Machines++;
            current.Days.Add(day);
        }
        foreach (var day in included)
        {
            if (day.Engine.Total == 0 && day.Targets.Length == 0) continue;
            daysWithTraffic.Add(day.Day);
            engine += day.Engine;
            foreach (var row in day.Targets)
            {
                Count(totals, row.Target, day.Day, row.ViaProxy, row.Bytes);
                if (row.Tools is null) continue;
                foreach (var (tool, bytes) in row.Tools)
                {
                    Count(tools, tool, day.Day, row.ViaProxy, bytes);
                    if (!destinations.TryGetValue(tool, out var targets))
                        destinations[tool] = targets = new(StringComparer.Ordinal);
                    Count(targets, row.Target, day.Day, row.ViaProxy, bytes);
                }
            }
        }
    }

    static TrafficTopSource[] Top(Dictionary<string, Source> table) =>
        table.Select(row =>
        {
            var bytes = row.Value.Direct + row.Value.Proxy;
            return new TrafficTopSource(row.Key, bytes.Upload, bytes.Download, bytes.Total,
                row.Value.Direct.Total, row.Value.Proxy.Total, row.Value.Machines, row.Value.Days.Count);
        }).OrderByDescending(row => row.TotalBytes).ThenBy(row => row.Target, StringComparer.Ordinal).Take(TopCount).ToArray();

    public TrafficReport Report()
    {
        var topTools = Top(tools).Select(tool => new TrafficTopTool(tool.Target, tool.UploadBytes,
            tool.DownloadBytes, tool.TotalBytes, tool.DirectBytes, tool.ProxyBytes, tool.Machines,
            tool.DaysSeen, Top(destinations[tool.Target]))).ToArray();
        var known = tools.Values.Aggregate(default(TrafficBytes), (sum, row) => sum + row.Direct + row.Proxy);
        var direct = totals.Values.Aggregate(default(TrafficBytes), (sum, row) => sum + row.Direct);
        var proxy = totals.Values.Aggregate(default(TrafficBytes), (sum, row) => sum + row.Proxy);
        long attributed = (direct + proxy).Total;
        return new(machines, daysWithTraffic.Count, engine.Total, attributed, direct.Total, proxy.Total,
            Math.Max(0, engine.Total - attributed), Top(totals), ignoredFiles,
            Math.Max(0, attributed - known.Total), topTools);
    }

    static bool Valid(TrafficDay day)
    {
        if (day.Engine.Upload < 0 || day.Engine.Download < 0 || day.Targets is null ||
            day.Targets.Length > TrafficAudit.MaxTargets) return false;
        var seen = new HashSet<(string Target, bool ViaProxy)>();
        return day.Targets.All(row => row is not null && row.Target is not null &&
            RouteLogExchange.PublicHost(row.Target) == row.Target &&
            row.Bytes.Upload >= 0 && row.Bytes.Download >= 0 && row.Bytes.Total > 0 &&
            seen.Add((row.Target, row.ViaProxy)) && ValidTools(row));
    }

    static bool ValidTools(TrafficTarget row)
    {
        if (row.Tools is null) return true;
        if (row.Tools.Count > TrafficBucket.MaxTools) return false;
        var remaining = row.Bytes;
        foreach (var (name, bytes) in row.Tools)
        {
            if (TrafficAudit.ToolName(name) != name || bytes.Upload < 0 || bytes.Download < 0 ||
                bytes.Total == 0 || bytes.Upload > remaining.Upload || bytes.Download > remaining.Download) return false;
            remaining -= bytes;
        }
        return true;
    }
}
