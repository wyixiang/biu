using System.Diagnostics;
using System.Text.Json;

namespace PersonalTunnel;

// Mihomo exposes byte counters for encrypted connections, including reused HTTP connections.
internal sealed class WebConnectionMonitor
{
    static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(3);
    static readonly TimeSpan NoDownloadThreshold = TimeSpan.FromSeconds(12);
    readonly TunnelDiagnostics log;
    readonly Dictionary<Guid, Observation> active = [];

    public WebConnectionMonitor() : this(RoutingLog.DirectoryPath) { }
    internal WebConnectionMonitor(string directory) => log = new(directory, "web-connections-");

    long lastSample;
    bool? available;

    public void Capture(JsonElement snapshot, string policy, AdaptiveDirect? adaptive)
    {
        var now = Stopwatch.GetTimestamp();
        if (available == true && Stopwatch.GetElapsedTime(lastSample, now) < SampleInterval) return;
        var list = snapshot.Deserialize<ConnectionList>(CommandProtocol.Json) ?? throw new JsonException();
        if (available != true) log.Write("monitor_ready", new { policy });
        available = true;
        lastSample = now;
        Observe(list.Connections ?? [], now, policy, adaptive);
    }

    public void Unavailable(Exception ex)
    {
        if (available != false) log.Write("monitor_unavailable", new { errorType = ex.GetType().Name });
        available = false;
        active.Clear();
    }

    internal void Observe(Connection?[] connections, long timestamp, string policy, AdaptiveDirect? adaptive = null)
    {
        var seen = new HashSet<Guid>();
        foreach (var item in connections)
        {
            if (item is not { Id: var id, Metadata: { Network: "tcp" } metadata, Chains: { } chains } ||
                id == Guid.Empty || WebPort(metadata.DestinationPort) is not { } port ||
                RoutingLog.NormalizeTarget(string.IsNullOrEmpty(metadata.Host) ? metadata.DestinationIP ?? "" : metadata.Host) is not { } target) continue;
            string? route = chains.Contains(CoreSession.Group) ? "PROXY" : chains.Contains("DIRECT") ? "DIRECT" : null;
            if (route is null || !seen.Add(id)) continue;

            if (!active.TryGetValue(id, out var observed))
            {
                observed = new(id, target, port, route, item.Rule, item.RulePayload);
                active.Add(id, observed);
            }
            if (item.Download > observed.Download)
            {
                if (observed.Reported) Write("download_resumed", observed, timestamp, policy, item.Upload, item.Download);
                observed.WaitingSince = null;
                observed.Reported = false;
            }
            else if (item.Upload > observed.Upload)
                observed.WaitingSince ??= timestamp;

            observed.Upload = item.Upload;
            observed.Download = item.Download;
            if (!observed.Reported && observed.WaitingSince is { } since &&
                Stopwatch.GetElapsedTime(since, timestamp) >= NoDownloadThreshold)
            {
                Write("no_download_progress", observed, timestamp, policy, item.Upload, item.Download);
                if (policy == "ikerRule" && route == "DIRECT" && item.Rule == "RuleSet" &&
                    item.RulePayload == AdaptiveDirect.Name && observed.Download == 0)
                    adaptive?.Failed(target, port, TrafficAudit.ToolName(metadata.Process) ??
                        TrafficAudit.ToolName(metadata.ProcessPath));
                observed.Reported = true;
            }
        }

        foreach (var (id, observed) in active)
        {
            if (seen.Contains(id)) continue;
            if (observed.Reported) Write("connection_ended", observed, timestamp, policy, observed.Upload, observed.Download);
            active.Remove(id);
        }
    }

    void Write(string outcome, Observation observed, long timestamp, string policy, long upload, long download) =>
        log.Write(outcome, new { connectionId = observed.Id, target = observed.Target, destinationPort = observed.Port,
            observed.Route, observed.Rule, observed.RulePayload, policy, uploadBytes = upload, downloadBytes = download,
            waitedMs = observed.WaitingSince is { } since ? (long?)Stopwatch.GetElapsedTime(since, timestamp).TotalMilliseconds : null });

    internal static int? WebPort(JsonElement value)
    {
        int number;
        return ((value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)) ||
            (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number))) && number is 80 or 443 ? number : null;
    }

    internal sealed record ConnectionList(Connection?[]? Connections);
    internal sealed record Connection(Guid Id, Metadata? Metadata, long Upload, long Download, string[]? Chains,
        string? Rule, string? RulePayload);
    internal sealed record Metadata(string? Network, string? Host, JsonElement DestinationPort, string? DestinationIP = null,
        string? Process = null, string? ProcessPath = null);

    sealed class Observation(Guid id, string target, int port, string route, string? rule, string? rulePayload)
    {
        public Guid Id { get; } = id;
        public string Target { get; } = target;
        public int Port { get; } = port;
        public string Route { get; } = route;
        public string? Rule { get; } = rule;
        public string? RulePayload { get; } = rulePayload;
        public long Upload { get; set; }
        public long Download { get; set; }
        public long? WaitingSince { get; set; }
        public bool Reported { get; set; }
    }
}
