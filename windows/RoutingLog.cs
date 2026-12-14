using System.Globalization;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PersonalTunnel;

internal sealed partial class RoutingLog
{
    const int MaxDailyBytes = 8 * 1024 * 1024;
    const int RetainedDays = 14;
    public static string DirectoryPath => Path.Combine(CoreSession.Home, "logs");
    readonly string directory;
    readonly HashSet<RouteEvent> seen = [];
    long bucket = -1;
    DateOnly day;
    long size;

    public RoutingLog() : this(DirectoryPath) { }

    internal RoutingLog(string directory) => this.directory = directory;

    // These are the payloads from the bundled Mihomo's local log stream.
    [GeneratedRegex("""^\[(?<protocol>TCP|UDP)\] (?<source>.+?) --> (?<endpoint>\S+) match (?<rule>[A-Za-z]+)(?:\((?<value>[^)]{0,253})\))? using (?<route>DIRECT|Tunnel|REJECT)(?=\[|$)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex Success();

    [GeneratedRegex("""^\[(?<protocol>TCP|UDP)\] dial (?<route>DIRECT|Tunnel|REJECT) \(match (?<rule>[A-Za-z]+)(?:/(?<value>[^)]{0,253}))?\) (?<source>.+?) --> (?<endpoint>\S+) error:""",
        RegexOptions.CultureInvariant)]
    private static partial Regex Failure();

    public void Capture(string? type, string line, string policy, DeliveryCache? cache = null, AdaptiveDirect? adaptive = null)
    {
        if (line.Length > 8192) return;
        bool failed = type is "warn" or "warning";
        if (!failed && type != "info") return;
        var match = (failed ? Failure() : Success()).Match(line);
        if (!match.Success) return;

        var endpoint = match.Groups["endpoint"].Value;
        int separator = endpoint.LastIndexOf(':');
        if (separator < 1 || !ushort.TryParse(endpoint.AsSpan(separator + 1), out var port) ||
            NormalizeTarget(endpoint[..separator]) is not { } host) return;

        var route = match.Groups["route"].Value;
        var record = new RouteEvent(host, match.Groups["protocol"].Value,
            route == CoreSession.Group ? "PROXY" : route, match.Groups["rule"].Value,
            match.Groups["value"].Value, failed ? "failed" : "connected", policy,
            failed ? ClassifyFailure(line.AsSpan(match.Length)) : null, port);
        if (policy == "ikerRule" && record.Protocol == "TCP")
        {
            cache?.Observe(host, port, record.Route, record.Rule, record.Value);
            if (adaptive is not null)
            {
                var source = match.Groups["source"].Value;
                int start = source.IndexOf('(');
                string? tool = start > 0 && source.EndsWith(')')
                    ? TrafficAudit.ToolName(source[(start + 1)..^1]) : null;
                if (failed && record.Route == "DIRECT" && record.Rule == "RuleSet" && record.Value == AdaptiveDirect.Name)
                    adaptive.Failed(host, port, tool);
                else if (!failed && record.Route == "PROXY")
                    adaptive.Observe(host, tool, port, record.Rule, record.Value, 0);
            }
        }
        var now = DateTimeOffset.Now;
        long window = now.ToUnixTimeSeconds() / 30;
        if (bucket != window) { seen.Clear(); bucket = window; }
        if (seen.Count >= 4096 || !seen.Add(record)) return;

        try
        {
            var today = DateOnly.FromDateTime(now.DateTime);
            var file = Path.Combine(directory, $"routing-{today:yyyy-MM-dd}.jsonl");
            if (day != today)
            {
                Directory.CreateDirectory(directory);
                size = File.Exists(file) ? new FileInfo(file).Length : 0;
                Prune(directory, "routing-", today);
                day = today;
            }
            if (size >= MaxDailyBytes) return;
            var json = JsonSerializer.Serialize(new
            {
                time = now,
                record.Target, record.Protocol, record.Route, record.Rule, record.Value, record.Outcome, record.Policy,
                record.ErrorCategory, record.DestinationPort
            }, CommandProtocol.Json);
            File.AppendAllText(file, json + "\n");
            size += System.Text.Encoding.UTF8.GetByteCount(json) + 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static string? NormalizeTarget(string raw)
    {
        var host = raw.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        return IPAddress.TryParse(host, out _) || (host.Length <= 253 && Uri.CheckHostName(host) == UriHostNameType.Dns &&
            host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) ? host : null;
    }

    static string ClassifyFailure(ReadOnlySpan<char> error)
    {
        var comparison = StringComparison.OrdinalIgnoreCase;
        if (error.Contains("no such host", comparison) || error.Contains("resolve", comparison) ||
            error.Contains("dns", comparison) || error.Contains("lookup", comparison)) return "dns";
        if (error.Contains("x509", comparison) || error.Contains("certificate", comparison) ||
            error.Contains("tls", comparison) || error.Contains("ssl", comparison)) return "tls";
        if (error.Contains("timeout", comparison) || error.Contains("timed out", comparison) ||
            error.Contains("deadline exceeded", comparison)) return "timeout";
        if (error.Contains("refused", comparison)) return "connection_refused";
        if (error.Contains("reset", comparison) || error.Contains("forcibly closed", comparison)) return "connection_reset";
        if (error.Contains("unreachable", comparison) || error.Contains("no route", comparison)) return "unreachable";
        if (error.Contains("authentication", comparison)) return "authentication";
        if (error.Contains("eof", comparison) || error.Contains("broken pipe", comparison)) return "connection_closed";
        return "unknown";
    }

    internal static void Prune(string directory, string prefix, DateOnly today)
    {
        foreach (var file in Directory.EnumerateFiles(directory, prefix + "*.jsonl"))
        {
            var date = Path.GetFileNameWithoutExtension(file).AsSpan(prefix.Length);
            if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var old) &&
                old <= today.AddDays(-RetainedDays))
                File.Delete(file);
        }
    }

    sealed record RouteEvent(string Target, string Protocol, string Route, string Rule, string Value, string Outcome,
        string Policy, string? ErrorCategory, ushort? DestinationPort);
}
