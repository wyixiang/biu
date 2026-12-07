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

internal sealed record TrafficTarget(string Target, bool ViaProxy, TrafficBytes Bytes);
internal sealed record TrafficDay(DateOnly Day, TrafficBytes Engine, TrafficTarget[] Targets);

internal sealed class TrafficAudit(string directory) : IDisposable
{
    internal const string FilePrefix = "traffic-";
    internal const int MaxTargets = 40000;
    internal const int MaxDailyBytes = 8 * 1024 * 1024;
    static readonly TimeSpan FlushPeriod = TimeSpan.FromSeconds(30);
    readonly object gate = new();
    readonly Dictionary<(string Target, bool ViaProxy), TrafficBytes> pending = [];
    Dictionary<Guid, TrafficBytes>? previous;
    TrafficBytes previousEngine, engineDelta;
    DateOnly day;
    DateTimeOffset lastFlush;
    bool previousIkerRule, closed;

    public void Capture(JsonElement snapshot, DateTimeOffset now, bool ikerRule)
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
            bool record = ikerRule && previousIkerRule && previous is not null &&
                engine.Upload >= previousEngine.Upload && engine.Download >= previousEngine.Download;
            if (record) engineDelta += engine - previousEngine;
            var current = new Dictionary<Guid, TrafficBytes>();
            if (connections.ValueKind == JsonValueKind.Array)
            {
                foreach (var connection in connections.EnumerateArray())
                {
                    if (!Guid.TryParse(String(connection, "id"), out var id) ||
                        !ReadCounter(connection, "upload", out long uploaded) ||
                        !ReadCounter(connection, "download", out long downloaded)) continue;
                    var bytes = new TrafficBytes(uploaded, downloaded);
                    if (!current.TryAdd(id, bytes) || !record) continue;
                    var added = bytes - previous!.GetValueOrDefault(id);
                    if (added.Total > 0 && Classify(connection) is { } key &&
                        (pending.Count < MaxTargets || pending.ContainsKey(key)))
                        pending[key] = pending.GetValueOrDefault(key) + added;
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

    static (string Target, bool ViaProxy)? Classify(JsonElement connection)
    {
        if (!connection.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !connection.TryGetProperty("chains", out var chains) || chains.ValueKind != JsonValueKind.Array ||
            String(metadata, "type") == "Inner" || CoreSession.IsProbeInbound(String(metadata, "inboundName")))
            return null;
        var chain = chains.EnumerateArray().Where(link => link.ValueKind == JsonValueKind.String)
            .Select(link => link.GetString()).ToArray();
        bool proxy = chain.Contains(CoreSession.Group, StringComparer.Ordinal);
        if (!proxy && !(chain.Length == 1 && chain[0] == "DIRECT")) return null;
        if (RouteLogExchange.IsPrivateMatch(String(connection, "rule"), String(connection, "rulePayload"))) return null;

        string? host = String(metadata, "sniffHost");
        if (string.IsNullOrEmpty(host)) host = String(metadata, "host");
        if (string.IsNullOrEmpty(host)) host = String(metadata, "destinationIP");
        return host is not null && RouteLogExchange.PublicHost(host) is { } target ? (target, proxy) : null;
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
        if (pending.Count == 0 && engineDelta.Total == 0) return;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{FilePrefix}{day:yyyy-MM-dd}.jsonl");
            if (!File.Exists(path)) RoutingLog.Prune(directory, FilePrefix, day);
            var batch = new TrafficDay(day, engineDelta,
                pending.Select(row => new TrafficTarget(row.Key.Target, row.Key.ViaProxy, row.Value)).ToArray());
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
