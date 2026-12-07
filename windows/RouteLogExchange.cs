using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;

namespace PersonalTunnel;

internal sealed record RouteLogExport(string FilePath, int DaysWithData, int Rows, long Samples, TrafficReport Traffic);
internal sealed record RouteLogMergedRow(string Target, string Rule, string Route, string Outcome,
    long Samples, int Machines, int DaysSeen);
internal sealed record RouteLogMerge(int Machines, long Samples, RouteLogMergedRow[] Rows, int IgnoredFiles, TrafficReport Traffic);

internal static class RouteLogExchange
{
    const string FilePrefix = "route-summary-";
    const int FormatVersion = 1;
    const int MaxDays = 14;
    const int MaxLogBytes = 9 * 1024 * 1024;
    const int MaxSummaryBytes = 16 * 1024 * 1024;
    const int MaxInputBytes = 128 * 1024 * 1024;
    const int MaxRows = 40000;
    const int MaxSamplesPerRow = 1000000;

    // IANA special-purpose ranges and pools that may identify private traffic.
    static readonly IPNetwork[] PrivateNetworks = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(IPNetwork.Parse).ToArray();
    static readonly IPNetwork GlobalIpv6 = IPNetwork.Parse("2000::/3");
    static readonly HashSet<string> PrivateSuffixes = new(StringComparer.Ordinal)
    {
        "alt", "arpa", "corp", "example", "home", "internal", "intranet", "invalid", "lan",
        "local", "localdomain", "localnet", "localhost", "onion", "test"
    };
    static readonly HashSet<string> RuleKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "Domain", "DomainKeyword", "DomainRegex", "DomainSuffix", "DomainWildcard", "Final",
        "GeoIP", "GeoSite", "IPCIDR", "IPCIDR6", "IPASN", "IPSuffix", "Match", "Network",
        "NOT", "OR", "RuleSet"
    };

    sealed record RawEvent(DateTimeOffset Time, string? Target, string? Rule, string? Route,
        string? Outcome, string? Value, string? Policy);
    sealed record Observation(string Target, string Rule, string Route, string Outcome);
    sealed record SummaryRow(DateOnly Day, string Target, string Rule, string Route, string Outcome, int Samples);
    sealed record MachineSummary(int Version, string MachineId, SummaryRow[] Rows, TrafficDay[]? Traffic = null);
    readonly record struct Aggregate(long Samples, int Machines, uint Days);

    public static RouteLogExport Export(string outputDirectory, int days)
    {
        var (firstDay, today) = Window(days);
        var machineId = MachineId();
        var counts = new Dictionary<(DateOnly Day, Observation Observation), int>();
        var localToday = DateOnly.FromDateTime(DateTime.Today);
        // A local-day JSONL file can contain UTC events from two different dates.
        for (int offset = 0; offset <= days; offset++)
        {
            var day = localToday.AddDays(-offset);
            var name = "routing-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl";
            var path = Path.Combine(RoutingLog.DirectoryPath, name);
            if (!File.Exists(path)) continue;

            using var reader = new StreamReader(OpenRead(path, MaxLogBytes));
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || line.Length > 4096) continue;
                RawEvent? item;
                try { item = JsonSerializer.Deserialize<RawEvent>(line, CommandProtocol.Json); }
                catch (JsonException) { continue; }
                if (item?.Policy != "ikerRule" || IsPrivateMatch(item.Rule, item.Value) ||
                    Normalize(item.Target, item.Rule, item.Route, item.Outcome) is not { } observation) continue;

                var eventDay = DateOnly.FromDateTime(item.Time.UtcDateTime);
                if (eventDay < firstDay || eventDay > today) continue;
                var key = (eventDay, observation);
                counts[key] = counts.GetValueOrDefault(key) + 1;
                if (counts.Count > MaxRows) throw new TunnelException("路由摘要条目超过上限，请缩小导出天数。");
            }
        }

        var rows = counts.OrderBy(item => item.Key.Day)
            .ThenBy(item => item.Key.Observation.Target, StringComparer.Ordinal)
            .ThenBy(item => item.Key.Observation.Rule, StringComparer.Ordinal)
            .ThenBy(item => item.Key.Observation.Route, StringComparer.Ordinal)
            .ThenBy(item => item.Key.Observation.Outcome, StringComparer.Ordinal)
            .Select(item => new SummaryRow(item.Key.Day, item.Key.Observation.Target, item.Key.Observation.Rule,
                item.Key.Observation.Route, item.Key.Observation.Outcome, item.Value))
            .ToArray();
        var directory = Path.GetFullPath(outputDirectory);
        var trafficDays = TrafficLogExchange.Read(firstDay, today);
        var traffic = new TrafficLogExchange(firstDay, today);
        traffic.AddMachine(trafficDays);
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, FilePrefix + machineId + ".json");
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temporary))
            {
                JsonSerializer.Serialize(stream, new MachineSummary(FormatVersion, machineId, rows, trafficDays), CommandProtocol.Json);
                if (stream.Length > MaxSummaryBytes) throw new TunnelException("路由摘要超过大小上限，请缩小导出天数。");
            }
            Publish(temporary, output);
        }
        finally { File.Delete(temporary); }
        return new(output, rows.Select(row => row.Day).Distinct().Count(), rows.Length, rows.Sum(row => (long)row.Samples), traffic.Report());
    }

    public static RouteLogMerge Merge(string inputDirectory, int days)
    {
        var (firstDay, today) = Window(days);
        var counts = new Dictionary<Observation, Aggregate>();
        var traffic = new TrafficLogExchange(firstDay, today);
        int machines = 0, ignored = 0;
        long inputBytes = 0;
        foreach (var file in Directory.EnumerateFiles(inputDirectory, FilePrefix + "*.json").Order(StringComparer.Ordinal))
        {
            var suffix = Path.GetFileNameWithoutExtension(file)[FilePrefix.Length..];
            if (!Guid.TryParseExact(suffix, "N", out var machineId) || machineId.ToString("N") != suffix)
            {
                ignored++;
                continue;
            }

            Dictionary<Observation, Aggregate>? machineCounts;
            try
            {
                using var stream = OpenRead(file, MaxSummaryBytes);
                inputBytes += stream.Length;
                if (inputBytes > MaxInputBytes) throw new TunnelException("摘要目录过大，请归档旧摘要后重试。");
                var summary = JsonSerializer.Deserialize<MachineSummary>(stream, CommandProtocol.Json);
                machineCounts = summary?.Version == FormatVersion && summary.MachineId == suffix
                    ? Collect(summary.Rows, firstDay, today) : null;
                if (machineCounts is not null) traffic.AddMachine(summary!.Traffic);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                machineCounts = null;
            }
            if (machineCounts is null)
            {
                ignored++;
                continue;
            }
            if (machineCounts.Count == 0) continue;

            machines++;
            foreach (var (observation, aggregate) in machineCounts)
            {
                var previous = counts.GetValueOrDefault(observation);
                counts[observation] = new(previous.Samples + aggregate.Samples, previous.Machines + aggregate.Machines,
                    previous.Days | aggregate.Days);
            }
            if (counts.Count > MaxRows) throw new TunnelException("合并后的路由摘要条目超过上限，请缩小天数再试。");
        }

        var rows = counts.Select(item => new RouteLogMergedRow(item.Key.Target, item.Key.Rule, item.Key.Route,
                item.Key.Outcome, item.Value.Samples, item.Value.Machines, BitOperations.PopCount(item.Value.Days)))
            .OrderByDescending(row => row.Samples)
            .ThenBy(row => row.Target, StringComparer.Ordinal)
            .ThenBy(row => row.Rule, StringComparer.Ordinal)
            .ThenBy(row => row.Route, StringComparer.Ordinal)
            .ThenBy(row => row.Outcome, StringComparer.Ordinal)
            .ToArray();
        return new(machines, rows.Sum(row => row.Samples), rows, ignored, traffic.Report());
    }

    static Dictionary<Observation, Aggregate>? Collect(SummaryRow[]? rows, DateOnly firstDay, DateOnly today)
    {
        if (rows is null || rows.Length > MaxRows) return null;
        var seen = new HashSet<(DateOnly Day, Observation Observation)>();
        var counts = new Dictionary<Observation, Aggregate>();
        foreach (var row in rows)
        {
            if (row is null || row.Samples <= 0 || row.Samples > MaxSamplesPerRow ||
                Normalize(row.Target, row.Rule, row.Route, row.Outcome) is not { } observation ||
                !seen.Add((row.Day, observation))) return null;
            if (row.Day < firstDay || row.Day > today) continue;

            var previous = counts.GetValueOrDefault(observation);
            uint day = 1U << (row.Day.DayNumber - firstDay.DayNumber);
            counts[observation] = new(previous.Samples + row.Samples, 1, previous.Days | day);
        }
        return counts;
    }

    internal static bool IsPrivateMatch(string? rule, string? value)
    {
        if (value is null) return false;
        if (string.Equals(rule, "GeoIP", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rule, "GeoSite", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rule, "RuleSet", StringComparison.OrdinalIgnoreCase))
            return value.Equals("private", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("lan", StringComparison.OrdinalIgnoreCase);
        return (string.Equals(rule, "IPCIDR", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rule, "IPCIDR6", StringComparison.OrdinalIgnoreCase)) && IPNetwork.TryParse(value, out var network)
            && !IsPublicAddress(network.BaseAddress);
    }

    static Observation? Normalize(string? target, string? rule, string? route, string? outcome)
    {
        if (target is null || rule is null || !RuleKinds.Contains(rule) ||
            route is not ("DIRECT" or "PROXY" or "REJECT") || outcome is not ("connected" or "failed"))
            return null;
        var host = PublicHost(target);
        return host is null ? null : new(host, rule.ToUpperInvariant(), route, outcome);
    }

    internal static string? PublicHost(string raw)
    {
        if (raw.Length > 254 || raw.Contains('%')) return null;
        var target = raw.TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(target, out var address))
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return IsPublicAddress(address) ? address.ToString() : null;
        }
        var labels = target.Split('.');
        if (labels.Length < 2 || labels[^1].Length < 2 || PrivateSuffixes.Contains(labels[^1]) ||
            (!labels[^1].All(char.IsAsciiLetter) && !labels[^1].StartsWith("xn--", StringComparison.Ordinal)))
            return null;

        var lastTwo = string.Join('.', labels[^2], labels[^1]);
        if (lastTwo is "example.com" or "example.net" or "example.org") return null;
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || label.StartsWith('-') || label.EndsWith('-') ||
                label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
                (label.Length >= 32 && label.Any(char.IsAsciiDigit))) return null;
        }
        return target;
    }

    static bool IsPublicAddress(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork || GlobalIpv6.Contains(address)) &&
        !PrivateNetworks.Any(network => network.Contains(address));

    static (DateOnly FirstDay, DateOnly Today) Window(int days)
    {
        if (days < 1 || days > MaxDays) throw new TunnelException("请选择 1 到 14 天的路由摘要。");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return (today.AddDays(1 - days), today);
    }

    internal static FileStream OpenRead(string file, int limit)
    {
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length <= limit) return stream;
        stream.Dispose();
        throw new IOException("路由日志或摘要超过大小上限。");
    }

    static void Publish(string temporary, string output)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, output, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 3 && (ex is IOException or UnauthorizedAccessException))
            {
                // A simultaneous export or the shared folder client may briefly lock the destination.
                Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    static string MachineId()
    {
        var path = Path.Combine(CoreSession.Home, "route-summary-id.txt");
        if (!File.Exists(path))
        {
            var id = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(CoreSession.Home);
            var temporary = path + "." + id + ".tmp";
            try
            {
                File.WriteAllText(temporary, id);
                try { File.Move(temporary, path); }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path)) { }
            }
            finally { File.Delete(temporary); }
        }
        using var reader = new StreamReader(OpenRead(path, 64));
        var saved = reader.ReadToEnd();
        return Guid.TryParseExact(saved, "N", out var found)
            ? found.ToString("N") : throw new TunnelException("路由摘要设备 ID 无效。");
    }
}
