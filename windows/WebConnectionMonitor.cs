using System.Diagnostics;
using System.IO;
using System.Net.Http;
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

    public async Task Run(HttpClient api, Func<string> readPolicy, CancellationToken token)
    {
        using var timer = new PeriodicTimer(SampleInterval);
        bool? available = null;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    using var response = await api.GetAsync("connections", HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    var snapshot = await JsonSerializer.DeserializeAsync<ConnectionList>(stream, CommandProtocol.Json,
                        timeout.Token).ConfigureAwait(false) ?? throw new JsonException("Missing connection snapshot");
                    var policy = readPolicy();
                    if (available != true) log.Write("monitor_ready", new { policy });
                    available = true;
                    Observe(snapshot.Connections ?? [], Stopwatch.GetTimestamp(), policy);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is (HttpRequestException or IOException or JsonException or OperationCanceledException))
                {
                    if (available != false) log.Write("monitor_unavailable", new { errorType = ex.GetType().Name });
                    available = false;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
    }

    internal void Observe(Connection?[] connections, long timestamp, string policy)
    {
        var seen = new HashSet<Guid>();
        foreach (var item in connections)
        {
            if (item is not { Id: var id, Metadata: { Network: "tcp", Host: { } host } metadata, Chains: { } chains } ||
                id == Guid.Empty || WebPort(metadata.DestinationPort) is not { } port ||
                RoutingLog.NormalizeTarget(host) is not { } target) continue;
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

    static int? WebPort(JsonElement value)
    {
        int number;
        return ((value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)) ||
            (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number))) && number is 80 or 443 ? number : null;
    }

    internal sealed record ConnectionList(Connection?[]? Connections);
    internal sealed record Connection(Guid Id, Metadata? Metadata, long Upload, long Download, string[]? Chains,
        string? Rule, string? RulePayload);
    internal sealed record Metadata(string? Network, string? Host, JsonElement DestinationPort);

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
