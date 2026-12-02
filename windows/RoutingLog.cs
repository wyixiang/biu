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
    readonly HashSet<RouteEvent> seen = [];
    long bucket = -1;
    DateOnly day;
    long size;

    // The log formatter and message fields come from the bundled Mihomo version.
    [GeneratedRegex("""^time=\S+ level=info msg="\[(?<protocol>TCP|UDP)\] .+? --> (?<endpoint>\S+) match (?<rule>[A-Za-z]+)(?:\((?<value>[^)]{0,253})\))? using (?<route>DIRECT|Tunnel|REJECT)(?=[\["])""",
        RegexOptions.CultureInvariant)]
    private static partial Regex Success();

    [GeneratedRegex("""^time=\S+ level=warn(?:ing)? msg="\[(?<protocol>TCP|UDP)\] dial (?<route>DIRECT|Tunnel|REJECT) \(match (?<rule>[A-Za-z]+)/(?<value>[^)]{0,253})\) .+? --> (?<endpoint>\S+) error:""",
        RegexOptions.CultureInvariant)]
    private static partial Regex Failure();

    public void Capture(string line, string policy = "ikerRule")
    {
        if (line.Length > 8192) return;
        var match = Success().Match(line);
        bool failed = !match.Success;
        if (failed) match = Failure().Match(line);
        if (!match.Success) return;

        var endpoint = match.Groups["endpoint"].Value;
        int separator = endpoint.LastIndexOf(':');
        if (separator < 1 || !ushort.TryParse(endpoint.AsSpan(separator + 1), out _)) return;
        var host = endpoint[..separator].Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (!IPAddress.TryParse(host, out _) && (host.Length > 253 ||
            Uri.CheckHostName(host) != UriHostNameType.Dns ||
            host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))) return;

        var route = match.Groups["route"].Value;
        var record = new RouteEvent(host, match.Groups["protocol"].Value,
            route == CoreSession.Group ? "PROXY" : route, match.Groups["rule"].Value,
            match.Groups["value"].Value, failed ? "failed" : "connected", policy);
        var now = DateTimeOffset.Now;
        long window = now.ToUnixTimeSeconds() / 30;
        if (bucket != window) { seen.Clear(); bucket = window; }
        if (seen.Count >= 4096 || !seen.Add(record)) return;

        try
        {
            var today = DateOnly.FromDateTime(now.DateTime);
            var file = Path.Combine(DirectoryPath, $"routing-{today:yyyy-MM-dd}.jsonl");
            if (day != today)
            {
                Directory.CreateDirectory(DirectoryPath);
                size = File.Exists(file) ? new FileInfo(file).Length : 0;
                Prune(today);
                day = today;
            }
            if (size >= MaxDailyBytes) return;
            var json = JsonSerializer.Serialize(new
            {
                time = now,
                record.Target, record.Protocol, record.Route, record.Rule, record.Value, record.Outcome, record.Policy
            }, CommandProtocol.Json);
            File.AppendAllText(file, json + "\n");
            size += System.Text.Encoding.UTF8.GetByteCount(json) + 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void Prune(DateOnly today)
    {
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, "routing-*.jsonl"))
        {
            var date = Path.GetFileNameWithoutExtension(file).AsSpan("routing-".Length);
            if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var old) &&
                old <= today.AddDays(-RetainedDays))
                File.Delete(file);
        }
    }

    sealed record RouteEvent(string Target, string Protocol, string Route, string Rule, string Value, string Outcome, string Policy);
}
