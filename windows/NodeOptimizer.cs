using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace PersonalTunnel;

internal sealed record NodeDecision(string? SwitchTo, TimeSpan? RecheckAfter = null, string Reason = "keep_current");
internal readonly record struct TransferProbe(bool Passed, string? Failure = null, int? HttpStatus = null,
    long? ElapsedMs = null, SocketError? SocketError = null);

internal sealed partial class NodeOptimizer
{
    internal const string TransferProbeHost = "speed.cloudflare.com";
    const int SampleBytes = 512 * 1024;
    static readonly TimeSpan FailureInterval = TimeSpan.FromMinutes(3);
    static readonly TimeSpan MinimumDwell = TimeSpan.FromMinutes(90);
    static string RegionPath => Path.Combine(CoreSession.Home, "auto-region.txt");
    static string ChoicePath => Path.Combine(CoreSession.Home, "auto-choice.txt");

    DateTimeOffset lastSwitch = DateTimeOffset.MinValue;
    string? challenger;
    bool awaitingFirstMeasurement;
    int misses, outages, poolOutages;
    (string Active, string Better, DateTimeOffset Since)? severe;
    (string Url, int TimeoutMs)? lastHealthCriteria;

    public string Region { get; private set; } = ReadSetting(RegionPath) switch
    {
        "japan" => "japan", "us" => "us", _ => "any"
    };

    [GeneratedRegex(@"🇯🇵|日本|东京|東京|大阪|名古屋|福冈|福岡|札幌|横滨|横浜|(?<![a-z])(?:jp\d*|japan|tokyo|osaka|nagoya|fukuoka|sapporo|yokohama)(?![a-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JapanName();

    [GeneratedRegex(@"🇺🇸|美国|美國|美西|美东|美東|洛杉矶|洛杉磯|纽约|紐約|旧金山|舊金山|三藩市|圣何塞|聖何塞|西雅图|西雅圖|芝加哥|达拉斯|達拉斯|迈阿密|邁阿密|拉斯维加斯|拉斯維加斯|亚特兰大|亞特蘭大|(?<![a-z])(?:usa?\d*|united[\s_-]+states|los[\s_-]*angeles|new[\s_-]*york|san[\s_-]*francisco|san[\s_-]*jose|seattle|chicago|dallas|miami|las[\s_-]*vegas|atlanta|lax|nyc|sfo|sjc)(?![a-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsName();

    public static string RegionName(string region) => region switch
    {
        "japan" => "日本", "us" => "美国", _ => "全部地区"
    };

    public bool Matches(string name) => MatchesRegion(name, Region);

    public static bool MatchesRegion(string name, string region)
    {
        if (name is CoreSession.Automatic or CoreSession.Blocked) return false;
        if (region == "any") return true;
        var label = name.Normalize(System.Text.NormalizationForm.FormKC);
        bool japan = JapanName().IsMatch(label), us = UsName().IsMatch(label);
        return region == "japan" ? japan && !us : us && !japan;
    }

    public void SetRegion(string region)
    {
        if (region == Region) return;
        Directory.CreateDirectory(CoreSession.Home);
        var temp = RegionPath + ".tmp";
        File.WriteAllText(temp, region);
        File.Move(temp, RegionPath, overwrite: true);
        Region = region;
        Reset();
    }

    public string InitialNode(string[] names, DateTimeOffset now)
    {
        Reset();
        var saved = ReadSetting(ChoicePath);
        if (saved is not null && names.Contains(saved) && Matches(saved))
        {
            lastSwitch = now;
            return saved;
        }
        if (!names.Any(Matches)) return CoreSession.Blocked;
        if (Region == "any") return CoreSession.Automatic;
        awaitingFirstMeasurement = true;
        return names.First(Matches);
    }

    public void Switched(string name, DateTimeOffset now)
    {
        Reset();
        lastSwitch = now;
        if (name is CoreSession.Blocked or CoreSession.Automatic) return;
        try { File.WriteAllText(ChoicePath, name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Reset()
    {
        lastSwitch = DateTimeOffset.MinValue;
        challenger = null;
        awaitingFirstMeasurement = false;
        severe = null;
        misses = outages = poolOutages = 0;
    }

    public bool ConfirmPoolOutage(bool noReachableNodes, bool blockedOrEmpty)
    {
        if (!noReachableNodes)
        {
            poolOutages = 0;
            return false;
        }
        return blockedOrEmpty || ++poolOutages >= 2;
    }

    public bool ObserveManualRound(NodeMeasurement[] samples, string active, DateTimeOffset now, NodeCheckSettings? settings = null)
    {
        SetHealthCriteria(settings ?? NodeCheckSettings.Load());
        // A manual round can request confirmation. Only Evaluate acts on a second observation.
        return TrackSevere(samples, active, now) is not null;
    }

    void SetHealthCriteria(NodeCheckSettings settings)
    {
        var criteria = (settings.HealthCheckUrl, settings.TimeoutMs);
        if (lastHealthCriteria == criteria) return;
        lastHealthCriteria = criteria;
        // A different endpoint or timeout must begin a fresh series of comparable probes.
        challenger = null;
        severe = null;
        misses = outages = poolOutages = 0;
    }

    (string Active, string Better, DateTimeOffset Since)? TrackSevere(NodeMeasurement[] samples, string active, DateTimeOffset now)
    {
        var incumbent = samples.FirstOrDefault(x => x.Name == active);
        if (!Matches(active) || incumbent?.LatencyMs is not > 0 || incumbent.DownloadMbps is not > 0)
            return severe = null;
        var better = samples.Where(x => x.Name != active && Matches(x.Name) &&
            x.LatencyMs is > 0 && x.DownloadMbps is > 0 &&
            incumbent.LatencyMs >= 1.8 * x.LatencyMs && incumbent.LatencyMs - x.LatencyMs >= 100 &&
            incumbent.DownloadMbps * 2 <= x.DownloadMbps && x.DownloadMbps - incumbent.DownloadMbps >= 1)
            .OrderBy(x => x.LatencyMs).ThenByDescending(x => x.DownloadMbps)
            .ThenBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault();
        if (better is null) return severe = null;
        var since = severe is { } previous && previous.Active == active ? previous.Since : now;
        severe = (active, better.Name, since);
        return severe;
    }

    public NodeDecision Evaluate(NodeMeasurement[] samples, string active, DateTimeOffset now,
        NodeCheckSettings? settings = null, string? failedPath = null)
    {
        var round = settings ?? NodeCheckSettings.Load();
        SetHealthCriteria(round);
        var incumbent = samples.FirstOrDefault(x => x.Name == active);
        var warning = TrackSevere(samples, active, now);
        // A later speed sample can succeed on an otherwise intermittent path.
        var eligible = samples.Where(x => x.Name != failedPath && Matches(x.Name) &&
            x.LatencyMs is > 0 && x.DownloadMbps is > 0).ToArray();
        if (eligible.Length == 0)
        {
            if (failedPath is not null) return new(null, FailureInterval, "no_verified_replacement");
            if (active == CoreSession.Blocked || incumbent is { LatencyMs: null })
            {
                var reachable = samples.Where(x => Matches(x.Name) && x.LatencyMs is > 0)
                    .OrderBy(x => x.LatencyMs).ThenBy(x => x.Name, StringComparer.Ordinal).FirstOrDefault();
                if (reachable is not null)
                    return active == CoreSession.Blocked || ++outages >= 2
                        ? new(reachable.Name, Reason: "latency_fallback") : new(null, FailureInterval, "confirm_latency_failure");
                if (active == CoreSession.Blocked) return new(null, FailureInterval, "region_unavailable");
            }
            if (Region != "any" && !Matches(active)) return new(CoreSession.Blocked, FailureInterval, "region_unavailable");
            if (active == CoreSession.Automatic || incumbent is null || incumbent.LatencyMs is > 0)
            {
                outages = misses = 0;
                return new(null);
            }
            if (++outages < 2) return new(null, FailureInterval, "confirm_latency_failure");
            return Region == "any" ? new(CoreSession.Automatic, Reason: "automatic_fallback")
                : new(CoreSession.Blocked, FailureInterval, "region_unavailable");
        }

        var ranking = Rank(eligible);
        var leader = ranking[0];
        if (failedPath is not null) return new(leader.Measurement.Name, Reason: "active_transfer_failed");
        if (awaitingFirstMeasurement || !Matches(active)) return new(leader.Measurement.Name, Reason: "initial_selection");

        if (warning is { } confirmed)
        {
            var untilConfirmation = confirmed.Since + FailureInterval - now;
            return untilConfirmation <= TimeSpan.Zero ? new(confirmed.Better, Reason: "performance_degraded")
                : new(null, untilConfirmation, "confirm_performance_drop");
        }
        if (incumbent is not null && incumbent.LatencyMs is null)
            return ++outages >= 2 ? new(leader.Measurement.Name, Reason: "active_latency_failed")
                : new(null, FailureInterval, "confirm_latency_failure");

        outages = 0;
        int rank = Array.FindIndex(ranking, x => x.Measurement.Name == active);
        if (rank >= 0 && (rank == 0 || (rank < 3 && ranking[rank].Score >= leader.Score * .8) ||
            ranking[rank].Score >= leader.Score * .9))
        {
            misses = 0;
            challenger = null;
            return new(null);
        }

        if (incumbent is null || incumbent.SpeedStatus == "not-ranked")
        {
            misses = 0;
            return new(null);
        }
        if (challenger != leader.Measurement.Name)
        {
            challenger = leader.Measurement.Name;
            misses = 0;
        }
        return ++misses >= 3 && now - lastSwitch >= MinimumDwell
            ? new(leader.Measurement.Name, Reason: "performance_leader")
            : new(null, Reason: "pending_performance_leader");
    }

    static (NodeMeasurement Measurement, double Score)[] Rank(NodeMeasurement[] eligible)
    {
        if (eligible.Length == 0) return [];
        double fastest = eligible.Max(x => x.DownloadMbps!.Value);
        int lowest = eligible.Min(x => x.LatencyMs!.Value);
        return eligible.Select(x => (Measurement: x, Score:
            .55 * lowest / x.LatencyMs!.Value + .45 * x.DownloadMbps!.Value / fastest))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Measurement.LatencyMs)
            .ThenBy(x => x.Measurement.Name, StringComparer.Ordinal).ToArray();
    }

    internal string[] TopCandidates(string[] names, IReadOnlyDictionary<string, LatencyRow> latest, string? active)
    {
        var candidates = names.Where(Matches).Select(name =>
        {
            var sample = latest.GetValueOrDefault(name);
            return new NodeMeasurement(name, sample?.LatencyMs, sample?.DownloadMbps);
        }).ToArray();
        var ranked = Rank(candidates.Where(sample => sample.LatencyMs is > 0 && sample.DownloadMbps is > 0).ToArray());
        var top = ranked.Select(result => result.Measurement.Name)
            .Concat(candidates.OrderBy(sample => sample.LatencyMs ?? int.MaxValue).Select(sample => sample.Name))
            .Distinct(StringComparer.Ordinal).Take(3);
        return active is not null && names.Contains(active)
            ? top.Append(active).Distinct(StringComparer.Ordinal).ToArray() : top.ToArray();
    }

    internal static string[] SpeedCandidates(IEnumerable<(string Name, int LatencyMs)> reachable, string? active)
    {
        var ranked = reachable.Where(node => node.LatencyMs > 0 && node.Name is not (CoreSession.Automatic or CoreSession.Blocked))
            .OrderBy(node => node.LatencyMs).ThenBy(node => node.Name, StringComparer.Ordinal)
            .Select(node => node.Name).Distinct(StringComparer.Ordinal).ToArray();
        int take = (int)Math.Ceiling(ranked.Length * 0.30m);
        return ranked.Where((name, index) => index < take || name == active).ToArray();
    }

    public async Task<NodeMeasurement[]> Measure(CoreSession core, string[] names, string? active, CancellationToken cancellation,
        bool restrictRegion = true, bool confirmFailures = false, NodeCheckSettings? settings = null,
        bool measureAllSpeeds = false, int latencyWorkers = 4)
    {
        var round = settings ?? NodeCheckSettings.Load();
        if (restrictRegion) SetHealthCriteria(round);
        var candidates = names.Where(x => x is not (CoreSession.Automatic or CoreSession.Blocked) && (!restrictRegion || Matches(x)))
            .Distinct(StringComparer.Ordinal).ToArray();
        var latencies = new ConcurrentDictionary<string, int>();
        await Parallel.ForEachAsync(candidates,
            new ParallelOptions { MaxDegreeOfParallelism = latencyWorkers, CancellationToken = cancellation },
            async (candidate, token) =>
            {
                var latency = await ReadDelay(core, candidate, token, settings: round);
                if (!latency.HasValue && confirmFailures)
                {
                    await Task.Delay(350, token);
                    latency = await ReadDelay(core, candidate, token, settings: round);
                }
                if (latency.HasValue) latencies[candidate] = latency.Value;
            });

        var finalists = measureAllSpeeds
            ? candidates.Where(latencies.ContainsKey).ToArray()
            : SpeedCandidates(latencies.Select(node => (node.Key, node.Value)), active);
        var speeds = new Dictionary<string, double>();
        foreach (var node in finalists)
        {
            try
            {
                await core.SelectProbe(node, cancellation);
                if (await DownloadSpeed(core.ProbeProxy(), cancellation) is { } speed) speeds[node] = speed;
            }
            catch (HttpRequestException) { }
            catch (IOException) { }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        }

        var tested = finalists.ToHashSet(StringComparer.Ordinal);
        return candidates.Select(name =>
        {
            int? ms = latencies.TryGetValue(name, out var delay) ? delay : null;
            double? speed = speeds.TryGetValue(name, out var mbps) ? mbps : null;
            string status = speed.HasValue ? "ok" : !ms.HasValue ? "skipped" : tested.Contains(name) ? "failed" : "not-ranked";
            return new NodeMeasurement(name, ms, speed, status);
        }).ToArray();
    }

    internal static async Task<int?> ReadDelay(CoreSession core, string name, CancellationToken token,
        bool manual = false, NodeCheckSettings? settings = null)
    {
        try { return await core.ProbeLatency(name, token, manual, settings); }
        catch (HttpRequestException) { return null; }
        catch (TimeoutException) { return null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    internal static async Task<TransferProbe> ProbeTransfer(CoreSession core, string node, CancellationToken cancellation)
    {
        try
        {
            await core.SelectProbe(node, cancellation);
        }
        catch (HttpRequestException ex) { return new(false, "probe_selector_http", (int?)ex.StatusCode); }
        catch (IOException) { return new(false, "probe_selector_io"); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return new(false, "probe_selector_timeout"); }

        return await ProbeProxyTransfer(core.ProbeProxy(), cancellation);
    }

    internal static async Task<TransferProbe> ProbeProxyTransfer(WebProxy proxy, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            var sample = await DownloadSample(proxy, cancellation, sampleBytes: 4096, timeoutMs: 5000);
            return new(sample.Speed is > 0, sample.Failure, sample.HttpStatus, clock.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return new(false, ex.HttpRequestError.ToString(), (int?)ex.StatusCode, clock.ElapsedMilliseconds, FindSocketError(ex));
        }
        catch (IOException ex) { return new(false, "read_error", ElapsedMs: clock.ElapsedMilliseconds, SocketError: FindSocketError(ex)); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new(false, "timeout", ElapsedMs: clock.ElapsedMilliseconds);
        }
    }

    static SocketError? FindSocketError(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is SocketException socket) return socket.SocketErrorCode;
        return null;
    }

    internal static async Task<double?> DownloadSpeed(WebProxy proxy, CancellationToken cancellation) =>
        (await DownloadSample(proxy, cancellation, SampleBytes, timeoutMs: 8000)).Speed;

    static async Task<(double? Speed, string? Failure, int? HttpStatus)> DownloadSample(WebProxy proxy,
        CancellationToken cancellation, int sampleBytes, int timeoutMs)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        using var client = new HttpClient(new HttpClientHandler
        {
            Proxy = proxy, UseProxy = true, AllowAutoRedirect = false
        });
        using var response = await client.GetAsync($"https://{TransferProbeHost}/__down?bytes={sampleBytes}",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK) return (null, "http_status", (int)response.StatusCode);

        var clock = Stopwatch.StartNew();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[16 * 1024];
        int remaining = sampleBytes;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), timeout.Token);
            if (read == 0) return (null, "response_incomplete", (int)response.StatusCode);
            remaining -= read;
        }
        return (Math.Round(sampleBytes * 8 / Math.Max(clock.Elapsed.TotalSeconds, .001) / 1_000_000, 2), null, null);
    }

    static string? ReadSetting(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
