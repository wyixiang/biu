using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace PersonalTunnel;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DirectSettings(bool Enabled = true, int ThresholdMiB = 32, int WindowMinutes = 10,
    int LeaseMinutes = 30, int RetryMinutes = 15)
{
    public static DirectSettings Load() => Load(Path.Combine(CoreSession.Home, "adaptive-direct.json"));

    internal static DirectSettings Load(string file)
    {
        try
        {
            using var stream = RouteLogExchange.OpenRead(file, 8192);
            var settings = JsonSerializer.Deserialize<DirectSettings>(stream, CommandProtocol.Json);
            if (settings is { ThresholdMiB: >= 1 and <= 4096, WindowMinutes: >= 1 and <= 60,
                LeaseMinutes: >= 1 and <= 1440, RetryMinutes: >= 1 and <= 1440 }) return settings;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new(Enabled: false);
    }
}

// An update hint only requests a check. A temporary rule requires a verified public endpoint.
internal sealed partial class AdaptiveDirect(DirectSettings settings, string? logDirectory = null)
{
    public const string RegionalGroup = "geolocation-!cn";
    public const string Name = "verified-direct";
    public const string Rule = "RULE-SET," + Name + ",DIRECT,no-resolve";
    public static readonly LocalRuleSet Provider = new(Name);
    internal readonly record struct Key(string Host, string Tool, int Port)
    {
        public string ToRule()
        {
            var target = !IPAddress.TryParse(Host, out var address) ? $"DOMAIN,{Host}" :
                address.AddressFamily == AddressFamily.InterNetwork ? $"IP-CIDR,{Host}/32,no-resolve" :
                $"IP-CIDR6,{Host}/128,no-resolve";
            return $"AND,((NETWORK,TCP),(DST-PORT,{Port}),({target}),(PROCESS-NAME,{Tool}))";
        }
    }

    sealed class Entry
    {
        readonly Dictionary<long, long> samples = [];
        public long Total;
        public DateTimeOffset LastSeen, RetryAt, Until;
        public bool Pending, Update;

        public void Count(long minute, long bytes, int window)
        {
            foreach (var (time, count) in samples)
                if (minute - time >= window || minute < time)
                {
                    Total -= count;
                    samples.Remove(time);
                }
            samples[minute] = samples.GetValueOrDefault(minute) + bytes;
            Total += bytes;
        }

        public void Reset()
        {
            Pending = false;
            samples.Clear();
            Total = 0;
        }
    }

    readonly Dictionary<Key, Entry> entries = [];
    readonly Channel<(Key Key, long Bytes, bool Update, bool Failed)> events =
        Channel.CreateBounded<(Key, long, bool, bool)>(4096);
    readonly TunnelDiagnostics log = new(logDirectory ?? RoutingLog.DirectoryPath, "adaptive-");

    [GeneratedRegex(@"(?:updater?|upgrade|patcher)(?:[-_ ]?(?:service|helper|agent|x64|x86|32|64))?\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Updater();
    [GeneratedRegex(@"^(?:auto[-.]?)?(?:updates?|upgrades?|patches)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UpdateHost();

    public void Observe(string host, string? tool, int port, string? rule, string? payload, long downloaded)
    {
        if (!settings.Enabled || port is not (80 or 443) || tool is null ||
            !(rule == "Match" || rule == "GeoSite" && payload == RegionalGroup)) return;
        bool update = UpdateHost().IsMatch(host) || Updater().IsMatch(tool);
        if (!update && (downloaded <= 0 || !IPAddress.TryParse(host, out _))) return;
        if (RouteLogExchange.PublicHost(host) != host || TrafficAudit.ToolName(tool) != tool ||
            tool.IndexOfAny(['(', ')']) >= 0) return;
        events.Writer.TryWrite((new(host, tool, port), downloaded, update, false));
    }

    public void Failed(string host, int port, string? tool) =>
        events.Writer.TryWrite((new(host, tool ?? "", port), 0, false, true));

    internal void Drain(DateTimeOffset now)
    {
        while (events.Reader.TryRead(out var item))
        {
            var key = item.Key;
            if (item.Failed)
            {
                foreach (var (k, state) in entries)
                    if (k.Host == key.Host && k.Port == key.Port && state.Until > now &&
                        (key.Tool.Length == 0 || k.Tool == key.Tool))
                    {
                        state.Until = default;
                        state.RetryAt = now.AddMinutes(settings.RetryMinutes);
                        log.Write("direct_reverted", k);
                    }
                continue;
            }
            if (!entries.TryGetValue(key, out var entry))
            {
                if (entries.Count >= 1024) continue;
                entries.Add(key, entry = new());
            }
            entry.LastSeen = now;
            if (entry.RetryAt > now || entry.Until > now || entry.Pending) continue;
            var threshold = settings.ThresholdMiB * 1024L * 1024;
            entry.Count(now.ToUnixTimeSeconds() / 60, Math.Clamp(item.Bytes, 0, threshold), settings.WindowMinutes);
            entry.Update = item.Update;
            entry.Pending = item.Update || entry.Total >= threshold;
        }
        foreach (var (key, entry) in entries)
            if (entry.Until <= now && entry.RetryAt <= now && now - entry.LastSeen >= TimeSpan.FromMinutes(settings.WindowMinutes))
                entries.Remove(key);
    }

    internal Key? Next() => entries.Where(pair => pair.Value.Pending)
        .OrderByDescending(pair => pair.Value.Total).Select(pair => (Key?)pair.Key).FirstOrDefault();

    internal void Complete(Key key, bool passed, DateTimeOffset now)
    {
        var entry = entries[key];
        entry.Reset();
        if (passed) entry.Until = now.AddMinutes(settings.LeaseMinutes);
        else entry.RetryAt = now.AddMinutes(settings.RetryMinutes);
    }

    internal string[] Rules(DateTimeOffset now) => entries.Where(pair => pair.Value.Until > now)
        .Select(pair => pair.Key.ToRule()).Order(StringComparer.Ordinal).ToArray();

    public async Task Run(HttpClient api, Func<bool> active, CancellationToken token)
    {
        string[]? applied = null;
        var nextProbe = DateTimeOffset.MinValue;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                var now = DateTimeOffset.UtcNow;
                Drain(now);
                if (settings.Enabled && active() && now >= nextProbe && Next() is { } key)
                {
                    nextProbe = now.AddSeconds(5);
                    bool passed = await Check(key, token);
                    token.ThrowIfCancellationRequested();
                    if (active())
                    {
                        var entry = entries[key];
                        log.Write(passed ? "direct_verified" : "keep_proxy",
                            new { key.Host, key.Tool, key.Port, entry.Update, bytes = entry.Total });
                        Complete(key, passed, DateTimeOffset.UtcNow);
                    }
                }
                // The probe can take several seconds; consume failures received while it ran
                // before publishing the next provider snapshot.
                Drain(DateTimeOffset.UtcNow);
                var rules = Rules(DateTimeOffset.UtcNow);
                if (applied is not null && rules.SequenceEqual(applied)) continue;
                try
                {
                    await Provider.Replace(api, rules, token);
                    applied = rules;
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
                {
                    // A timed-out PUT might have already applied. Republish even if
                    // the next set happens to equal the last acknowledged snapshot.
                    applied = null;
                    log.Write("publish_failed", new { errorType = ex.GetType().Name });
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    // No request replay, credentials, redirects or ambient proxy. Resolve once per check and
    // connect only to a public address. HTTPS retains normal certificate and hostname checks.
    internal static async Task<bool> Check(Key key, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(key.Host, timeout.Token);
            if (addresses.Length == 0 || addresses.Any(a => RouteLogExchange.PublicHost(a.ToString()) is null)) return false;
            var uri = new UriBuilder(key.Port == 443 ? "https" : "http", key.Host, key.Port, "/").Uri;
            for (int i = 0; i < 2; i++)
            {
                using var http = new HttpClient(new SocketsHttpHandler
                {
                    UseProxy = false, UseCookies = false, AllowAutoRedirect = false, MaxResponseHeadersLength = 16,
                    ConnectCallback = async (_, ct) =>
                    {
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            await socket.ConnectAsync(addresses, key.Port, ct);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch { socket.Dispose(); throw; }
                    }
                });
                using var request = new HttpRequestMessage(HttpMethod.Head, uri);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode && !(key.Port == 443 &&
                    ((int)response.StatusCode is >= 300 and < 400 or 404 or 405))) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is SocketException or HttpRequestException or IOException or OperationCanceledException
            or ArgumentException or UriFormatException) { return false; }
    }
}
