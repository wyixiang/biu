using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PersonalTunnel;

internal readonly record struct TrafficBytes(long Upload, long Download)
{
    [JsonIgnore]
    public long Total => Add(Upload, Download);
    public static TrafficBytes operator +(TrafficBytes a, TrafficBytes b) => new(Add(a.Upload, b.Upload), Add(a.Download, b.Download));
    public static TrafficBytes operator -(TrafficBytes a, TrafficBytes b) =>
        new(Math.Max(0, a.Upload - b.Upload), Math.Max(0, a.Download - b.Download));

    static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;
}

// Keep a single row per destination and route so older readers still see correct totals.
// Any difference between Bytes and Tools represents an unknown process.
internal sealed record TrafficTarget(string Target, bool ViaProxy, TrafficBytes Bytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, TrafficBytes>? Tools = null);
internal sealed record TrafficDay(DateOnly Day, TrafficBytes Engine, TrafficTarget[] Targets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? SampledAt = null);

internal sealed class TrafficBucket
{
    TrafficBytes bytes;
    Dictionary<string, TrafficBytes>? tools;

    public void Add(TrafficBytes delta, string? tool)
    {
        bytes += delta;
        if (tool is not null) AddTool(tool, delta);
    }

    public void Merge(TrafficTarget row)
    {
        bytes += row.Bytes;
        if (row.Tools is not null)
            foreach (var (tool, delta) in row.Tools) AddTool(tool, delta);
    }

    void AddTool(string tool, TrafficBytes delta)
    {
        tools ??= new(StringComparer.Ordinal);
        if (tools.Count < MaxTools || tools.ContainsKey(tool))
            tools[tool] = tools.GetValueOrDefault(tool) + delta;
    }

    internal const int MaxTools = 256;
    public TrafficTarget Row((string Target, bool ViaProxy) key) => new(key.Target, key.ViaProxy, bytes, tools);
}

internal sealed class TrafficAudit(string directory) : IDisposable
{
    internal const string FilePrefix = "traffic-";
    internal const int MaxTargets = 40000;
    internal const int MaxDailyBytes = 8 * 1024 * 1024;
    static readonly TimeSpan FlushPeriod = TimeSpan.FromSeconds(30);
    static readonly TimeSpan TransferWindow = TimeSpan.FromSeconds(25);
    readonly object gate = new();
    readonly Dictionary<(string Target, bool ViaProxy), TrafficBucket> pending = [];
    Dictionary<Guid, TrafficBytes>? previous;
    TrafficBytes previousEngine, engineDelta;
    DateOnly day;
    DateTimeOffset lastFlush, sampledAt;
    bool previousIkerRule, closed;
    readonly Dictionary<string, DateTimeOffset> transfers = new(StringComparer.Ordinal);

    public bool HasRecentTransfer(string node, DateTimeOffset now)
    {
        lock (gate)
            return transfers.TryGetValue(node, out var at) && now >= at && now - at < TransferWindow;
    }

    public void Capture(JsonElement snapshot, DateTimeOffset now, bool ikerRule, AdaptiveDirect? adaptive = null)
    {
        if (!ReadCounter(snapshot, "uploadTotal", out long up) ||
            !ReadCounter(snapshot, "downloadTotal", out long down) ||
            !snapshot.TryGetProperty("connections", out var connections) ||
            connections.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null)) return;

        var engine = new TrafficBytes(up, down);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        lock (gate)
        {
            if (closed) return;
            if (day != today)
            {
                FlushLocked();
                pending.Clear();
                engineDelta = default;
                day = today;
            }
            bool continuous = previous is not null && previousIkerRule == ikerRule &&
                engine.Upload >= previousEngine.Upload && engine.Download >= previousEngine.Download;
            bool recent = continuous && now >= sampledAt && now - sampledAt < TransferWindow;
            sampledAt = now;
            if (!recent) transfers.Clear();
            if (continuous && ikerRule) engineDelta += engine - previousEngine;
            var current = new Dictionary<Guid, TrafficBytes>();
            if (connections.ValueKind == JsonValueKind.Array)
            {
                foreach (var connection in connections.EnumerateArray())
                {
                    if (!Guid.TryParse(String(connection, "id"), out var id) ||
                        !ReadCounter(connection, "upload", out long uploaded) ||
                        !ReadCounter(connection, "download", out long downloaded)) continue;
                    var bytes = new TrafficBytes(uploaded, downloaded);
                    if (id == Guid.Empty || !current.TryAdd(id, bytes) || !continuous) continue;
                    var added = bytes - previous!.GetValueOrDefault(id);
                    if (added.Total == 0 || Classify(connection, out var node) is not { } key) continue;
                    if (recent && key.ViaProxy && node is not null && added.Download >= 64 * 1024)
                        transfers[node] = now;
                    // Health evidence is useful in every proxy mode. Only ikerRule records traffic.
                    if (!ikerRule) continue;
                    if (!pending.TryGetValue(key, out var bucket))
                    {
                        if (pending.Count >= MaxTargets) continue;
                        pending.Add(key, bucket = new());
                    }
                    var metadata = connection.GetProperty("metadata");
                    string? tool = ToolName(String(metadata, "process")) ?? ToolName(String(metadata, "processPath"));
                    bucket.Add(added, tool);
                    if (adaptive is not null && key.ViaProxy && added.Download > 0 && String(metadata, "network") == "tcp"
                        && metadata.TryGetProperty("destinationPort", out var portValue)
                        && WebConnectionMonitor.WebPort(portValue) is { } port)
                        adaptive.Observe(key.Target, tool, port, String(connection, "rule"),
                            String(connection, "rulePayload"), added.Download);
                }
            }
            previous = current;
            previousEngine = engine;
            previousIkerRule = ikerRule;
            if (now - lastFlush >= FlushPeriod)
            {
                FlushLocked();
                lastFlush = now;
            }
        }
    }

    static (string Target, bool ViaProxy)? Classify(JsonElement connection, out string? node)
    {
        node = null;
        if (!connection.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !connection.TryGetProperty("chains", out var chains) || chains.ValueKind != JsonValueKind.Array ||
            String(metadata, "type") == "Inner" || CoreSession.IsProbeInbound(String(metadata, "inboundName")))
            return null;
        var chain = chains.EnumerateArray().Where(link => link.ValueKind == JsonValueKind.String)
            .Select(link => link.GetString()).ToArray();
        bool proxy = chain.Contains(CoreSession.Group, StringComparer.Ordinal);
        if (proxy && chain.Length > 1) node = chain[0];
        if (!proxy && !(chain.Length == 1 && chain[0] == "DIRECT")) return null;
        if (RouteLogExchange.IsPrivateMatch(String(connection, "rule"), String(connection, "rulePayload"))) return null;

        string? host = String(metadata, "sniffHost");
        if (string.IsNullOrEmpty(host)) host = String(metadata, "host");
        if (string.IsNullOrEmpty(host)) host = String(metadata, "destinationIP");
        return host is not null && RouteLogExchange.PublicHost(host) is { } target ? (target, proxy) : null;
    }

    internal static string? ToolName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var name = Path.GetFileName(raw).ToLowerInvariant();
        return name.Length is > 4 and <= 96 && name.EndsWith(".exe", StringComparison.Ordinal)
            && char.IsLetterOrDigit(name[0]) && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')' or '+')
            ? name : null;
    }

    static string? String(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static bool ReadCounter(JsonElement item, string property, out long count)
    {
        count = 0;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out count) && count >= 0;
    }

    public void Flush()
    {
        lock (gate) { if (!closed) FlushLocked(); }
    }

    void FlushLocked()
    {
        foreach (var (node, at) in transfers)
            if (sampledAt - at >= TransferWindow) transfers.Remove(node);
        if (pending.Count == 0 && engineDelta.Total == 0) return;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{FilePrefix}{day:yyyy-MM-dd}.jsonl");
            if (!File.Exists(path)) RoutingLog.Prune(directory, FilePrefix, day);
            var batch = new TrafficDay(day, engineDelta,
                pending.Select(row => row.Value.Row(row.Key)).ToArray(), sampledAt);
            var line = JsonSerializer.SerializeToUtf8Bytes(batch, CommandProtocol.Json);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            if (stream.Length + line.Length + 1 <= MaxDailyBytes)
            {
                stream.Write(line);
                stream.WriteByte((byte)'\n');
            }
            pending.Clear();
            engineDelta = default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            FlushLocked();
        }
    }
}
