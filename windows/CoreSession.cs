using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PersonalTunnel;

internal sealed class CoreSession : IDisposable
{
    public const int MaxProfile = 4 * 1024 * 1024;
    public const string Group = "Tunnel";
    public const string Automatic = "Automatic";
    public const string Blocked = "REJECT";
    const string MainProvider = "profile";
    const string ProbeGroup = "PersonalTunnelProbe";
    const string ReportGroup = "PersonalTunnelReport";
    const string ReportProvider = "manual-latency";
    const int MaxReportDownloads = 4;
    const string ProbeUser = "probe";
    const string ProbeInbound = "personal-tunnel-probe";
    const string ReportInboundPrefix = "personal-tunnel-report";
    // Some providers encode account notices as placeholder proxies in the subscription.
    internal const string ProviderNotice = @"^(剩余流量\s*[:：]|距离下次重置剩余\s*[:：]|套餐到期\s*[:：]|官网\s*[:：]?\s*[a-zA-Z0-9-]+\.)";
    public const string Agent = "Clash.Meta/1.19.34";
    public static readonly string Home = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PersonalTunnel");
    public static readonly string Provider = Path.Combine(Home, "nodes.yaml");
    public static readonly string PendingProvider = Path.Combine(Home, "nodes-next.yaml");
    public static readonly string Core = Path.Combine(AppContext.BaseDirectory, "mihomo.exe");
    public static readonly string Choice = Path.Combine(Home, "node.txt");
    readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly string probePassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly string reportPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly HttpClient api = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };
    readonly KillOnCloseJob job;
    readonly CancellationTokenSource logReader = new();
    readonly TrafficAudit trafficAudit = new(RoutingLog.DirectoryPath);
    Process? process;
    bool ownsCore = true;
    public int ProxyPort { get; private set; }
    int apiPort, probePort;
    int[] reportPorts = [];
    public int ReportDownloadSlots => reportPorts.Length;
    public string[]? LoadedIkerRules { get; private set; }
    volatile string logPolicy = "switching";
    public bool Active => process is { HasExited: false };

    public CoreSession() => job = new();

    CoreSession(HeldCore held)
    {
        job = KillOnCloseJob.Open(held.JobId);
        ownsCore = false;
        secret = held.Secret;
        probePassword = held.ProbePassword;
        reportPassword = held.ReportPassword;
        ProxyPort = held.ProxyPort;
        probePort = held.ProbePort;
        reportPorts = [held.ReportPort, .. (held.AdditionalReportPorts ?? [])];
        LoadedIkerRules = held.LoadedIkerRules;
        ConfigureApi(held.ApiPort);
    }

    void ConfigureApi(int port)
    {
        apiPort = port;
        api.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
    }

    public HeldCore Snapshot()
    {
        var current = process ?? throw new TunnelException("原来的 Mihomo 进程已经退出。");
        return new HeldCore(job.Id, current.Id, current.StartTime.ToUniversalTime().Ticks, ProxyPort, apiPort,
            secret, probePort, probePassword, reportPorts[0], reportPassword, LoadedIkerRules, reportPorts[1..]);
    }

    public static async Task<(CoreSession Session, string[] Nodes, string ActiveNode)> Resume(HeldCore held, string policy, bool tun)
    {
        var candidate = new CoreSession(held) { logPolicy = policy, usingTun = tun };
        try
        {
            candidate.process = held.OpenProcess(candidate.job);
            using var group = await candidate.ReadTunnelGroup();
            var selected = group.RootElement.GetProperty("now").GetString()
                ?? throw new TunnelException("无法确认原连接的节点。");
            return (candidate, NodeNames(group.RootElement), selected);
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    public void AcceptHandoff()
    {
        ownsCore = true;
        StartConnectionLogging();
        // The helper may have retained a core started by a version without process lookup.
        _ = EnableProcessLookup(logReader.Token);
    }

    async Task EnableProcessLookup(CancellationToken token)
    {
        try
        {
            using var body = new StringContent("""{"find-process-mode":"always"}""", Encoding.UTF8, "application/json");
            using var response = await api.PatchAsync("configs", body, token);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested)
                TunnelDiagnostics.Local.Write("process_lookup_unavailable", new { errorType = ex.GetType().Name });
        }
    }

    public async Task HoldForHelper(HeldTunnel snapshot)
    {
        try
        {
            await ClearTemporaryRules();
            await TunnelHandoff.Hold(snapshot);
            ownsCore = false;
        }
        catch
        {
            if (!logReader.IsCancellationRequested) StartRuleMonitors();
            throw;
        }
    }

    // The background helper only keeps Mihomo alive. It has no lease timer,
    // so revoke dynamic routes before handing off an otherwise long-lived core.
    internal async Task ClearTemporaryRules()
    {
        ruleMonitors?.Cancel();
        adaptive = null;
        if (LoadedIkerRules?.Contains(AdaptiveDirect.Rule) == true)
            await AdaptiveDirect.Provider.Replace(api, [], logReader.Token);
        if (LoadedIkerRules?.Contains(DeliveryCache.Rule) == true)
            await DeliveryCache.Provider.Replace(api, [], logReader.Token);
    }

    public static async Task<SubscriptionProfile> Download(string raw)
    {
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(url.UserInfo))
            throw new TunnelException("请输入 HTTPS 订阅地址。");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Agent);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            for (var hop = 0; hop < 5; hop++)
            {
                using var res = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)res.StatusCode is >= 300 and < 400 && res.Headers.Location is { } next)
                {
                    url = new Uri(url, next);
                    if (url.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(url.UserInfo)) break;
                    continue;
                }
                if (!res.IsSuccessStatusCode)
                    throw new TunnelException($"服务端返回 HTTP {(int)res.StatusCode}。");
                if (res.Content.Headers.ContentLength > MaxProfile)
                    throw new TunnelException("订阅文件超过 4 MB。");
                await using var stream = await res.Content.ReadAsStreamAsync(timeout.Token);
                var data = await ReadProfile(stream, timeout.Token);
                var headers = res.Headers.TryGetValues("Subscription-Userinfo", out var fields) ? fields : [];
                return new(data, Quota.Parse(data, headers, DateTimeOffset.UtcNow), Quota.SourceId(raw),
                    ProfileDetails.DownloadName(res));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new TunnelException("下载失败。请检查网络或在面板重新复制订阅地址。");
        }
        throw new TunnelException("订阅跳转失败。");
    }

    public static async Task<byte[]> ReadProfile(Stream stream, CancellationToken cancel = default)
    {
        using var output = new MemoryStream();
        var buf = new byte[8192];
        while (true)
        {
            int count = await stream.ReadAsync(buf, cancel);
            if (count == 0) break;
            if (output.Length + count > MaxProfile) throw new TunnelException("订阅文件超过 4 MB。");
            output.Write(buf, 0, count);
        }
        if (output.Length == 0) throw new TunnelException("订阅为空。");
        return output.ToArray();
    }

    static string QuotaCache => Path.Combine(Home, "subscription-info.json");
    static string LatestProfile => File.Exists(PendingProvider) ? PendingProvider : Provider;
    public static SubscriptionQuota? LoadQuota() => LoadQuota(SubscriptionStorage.Load());
    public static SubscriptionQuota? LoadQuota(string? sourceUrl) => Quota.Load(LatestProfile, QuotaCache, sourceUrl);
    public static SubscriptionInfo? InspectProfile(string? sourceUrl) => Quota.Inspect(LatestProfile, QuotaCache, sourceUrl);

    public static void SaveRefreshedQuota(string sourceUrl, SubscriptionQuota quota)
    {
        if (sourceUrl == SubscriptionStorage.Load()) Quota.Refresh(LatestProfile, QuotaCache, sourceUrl, quota);
    }

    public static Task<int> Import(byte[] data, Action saveSubscription, string? destination = null) =>
        Import(new SubscriptionProfile(data, Quota.Parse(data, [], DateTimeOffset.UtcNow)), saveSubscription, destination);

    public static async Task<int> Import(SubscriptionProfile profile, Action saveSubscription, string? destination = null)
    {
        destination ??= Provider;
        Directory.CreateDirectory(Home);
        var file = Path.Combine(Home, "import-" + Guid.NewGuid().ToString("N") + ".yaml");
        try
        {
            await File.WriteAllBytesAsync(file, profile.Data);
            using var test = new CoreSession();
            var names = await test.Start(tun: false, file, auxiliary: true);
            int count = names.Length - 1;
            var profileId = Convert.ToHexString(SHA256.HashData(profile.Data));
            Quota.Replace(file, destination, () => Quota.Save(QuotaCache, profile.SourceId, profileId,
                profile.Quota, profile.Title, count, DateTimeOffset.UtcNow, saveSubscription));
            return count;
        }
        finally { File.Delete(file); }
    }

    public async Task<string[]> Start(bool tun, string provider, bool auxiliary = false)
    {
        if (!File.Exists(Core)) throw new TunnelException("请将官方 Mihomo 内核 mihomo.exe 放到程序目录。");
        if (!File.Exists(provider)) throw new TunnelException("请先导入 ClashMeta 订阅。");
        Directory.CreateDirectory(Home);
        usingTun = tun;
        if (!auxiliary) RoutingRules.InstallGeoData();
        var ports = new HashSet<int>();
        int AllocatePort()
        {
            int port;
            do { port = FreePort(); } while (!ports.Add(port));
            return port;
        }
        ProxyPort = AllocatePort();
        int controller = AllocatePort();
        if (!auxiliary)
        {
            probePort = AllocatePort();
            reportPorts = new int[MaxReportDownloads];
            for (int slot = 0; slot < reportPorts.Length; slot++) reportPorts[slot] = AllocatePort();
        }
        var path = Path.Combine(Home, "runtime-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(path, Config(controller, Path.GetFileName(provider), tun, auxiliary, out var rules));
            LoadedIkerRules = rules;
            var launch = new ProcessStartInfo(Core)
            {
                UseShellExecute = false, CreateNoWindow = true
            };
            launch.Environment["CLICOLOR_FORCE"] = "0";
            foreach (var arg in new[] { "-d", Home, "-f", path }) launch.ArgumentList.Add(arg);
            process = Process.Start(launch) ?? throw new TunnelException("无法运行 Mihomo。");
            job.Add(process);
            ConfigureApi(controller);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!timeout.IsCancellationRequested)
            {
                if (!Active) break;
                try
                {
                    using var res = await api.GetAsync($"proxies/{Group}", timeout.Token);
                    if (res.IsSuccessStatusCode)
                    {
                        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync(timeout.Token));
                        var nodes = NodeNames(json.RootElement);
                        if (!auxiliary) StartConnectionLogging();
                        return nodes;
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(150, timeout.Token);
            }
            throw new TunnelException("Mihomo 未就绪。请检查订阅格式、端口或 TUN 管理员权限。");
        }
        catch (OperationCanceledException)
        {
            throw new TunnelException("Mihomo 启动超时。");
        }
        finally { File.Delete(path); }
    }

    public Task Select(string name, CancellationToken cancellation = default) => Select(Group, name, cancellation);

    static string[] NodeNames(JsonElement selector)
    {
        var names = selector.GetProperty("all").EnumerateArray()
            .Select(x => x.GetString()).OfType<string>()
            .Where(x => x is not ("COMPATIBLE" or Blocked)).ToArray();
        if (names.Length < 2)
            throw new TunnelException("没有读取到节点。请导入 ClashMeta YAML 节点列表。");
        return names;
    }

    async Task<JsonDocument> ReadTunnelGroup()
    {
        using var response = await api.GetAsync($"proxies/{Group}");
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    void StartConnectionLogging()
    {
        var token = logReader.Token;
        _ = MonitorRoutingLog(token);
        _ = Task.Run(() => MonitorTrafficAudit(token), token);
        StartRuleMonitors();
    }

    bool usingTun;
    volatile AdaptiveDirect? adaptive;
    readonly DeliveryCache delivery = new();
    CancellationTokenSource? ruleMonitors;
    void StartRuleMonitors()
    {
        ruleMonitors?.Cancel();
        ruleMonitors?.Dispose();
        ruleMonitors = CancellationTokenSource.CreateLinkedTokenSource(logReader.Token);
        var token = ruleMonitors.Token;
        if (LoadedIkerRules is { } policy && policy.Contains(DeliveryCache.Rule))
            _ = Task.Run(() => delivery.Monitor(api, policy, token), token);
        adaptive = null;
        // With TUN, an ordinary socket can re-enter the tunnel and give false evidence of direct reachability.
        if (!usingTun && LoadedIkerRules?.Contains(AdaptiveDirect.Rule) == true)
        {
            var monitor = new AdaptiveDirect(DirectSettings.Load());
            adaptive = monitor;
            _ = Task.Run(() => monitor.Run(api, () => logPolicy == "ikerRule", token), token);
        }
    }

    internal void FlushTrafficAudit() => trafficAudit.Flush();
    internal bool HasRecentTransfer(string node, DateTimeOffset now) => trafficAudit.HasRecentTransfer(node, now);

    internal static bool IsProbeInbound(string? name) =>
        name == ProbeInbound || name?.StartsWith(ReportInboundPrefix, StringComparison.Ordinal) == true;

    async Task MonitorTrafficAudit(CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = api.BaseAddress,
            Timeout = TimeSpan.FromSeconds(3),
            MaxResponseContentBufferSize = TrafficAudit.MaxDailyBytes
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        var web = new WebConnectionMonitor();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            do
            {
                string policy = logPolicy;
                try
                {
                    using var response = await client.GetAsync("connections", token);
                    response.EnsureSuccessStatusCode();
                    using var snapshot = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
                    trafficAudit.Capture(snapshot.RootElement, DateTimeOffset.UtcNow, policy == "ikerRule" && logPolicy == policy, adaptive);
                    web.Capture(snapshot.RootElement, policy, adaptive);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException ||
                    (ex is OperationCanceledException && !token.IsCancellationRequested)) { web.Unavailable(ex); }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    async Task MonitorRoutingLog(CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = api.BaseAddress,
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        var log = new RoutingLog();
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var response = await client.GetAsync("logs?level=info", HttpCompletionOption.ResponseHeadersRead, token);
                    response.EnsureSuccessStatusCode();
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
                    while (await reader.ReadLineAsync(token) is { } line)
                    {
                        if (line.Length > 8192) continue;
                        using var entry = JsonDocument.Parse(line);
                        var type = entry.RootElement.GetProperty("type").GetString();
                        if (entry.RootElement.GetProperty("payload").GetString() is { } payload)
                            log.Capture(type, payload, logPolicy, delivery, adaptive);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) { }
                await Task.Delay(1000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // The controller pauses traffic through the selector and drains probes before calling this.
    // Each Mihomo provider has its own parsed nodes and health state even though both read one file.
    public async Task<string[]> ApplyPendingProvider()
    {
        using (var selector = await ReadTunnelGroup())
        {
            if (selector.RootElement.GetProperty("now").GetString() != Blocked)
                throw new TunnelException("节点流量仍在运行，暂不能载入待应用订阅。");
        }

        var staged = Path.Combine(Home, $"provider-update-{Guid.NewGuid():N}.yaml");
        var backup = staged + ".bak";
        try
        {
            File.Copy(PendingProvider, staged);
            try
            {
                File.Replace(staged, Provider, backup);
                await ReloadProviderPair();
                using var selector = await ReadTunnelGroup();
                var nodes = NodeNames(selector.RootElement);
                File.Delete(PendingProvider);
                DeleteUpdateFile(backup);
                return nodes;
            }
            catch (Exception) when (File.Exists(backup))
            {
                try
                {
                    File.Move(backup, Provider, overwrite: true);
                    await ReloadProviderPair();
                }
                catch (Exception)
                {
                    throw new ProviderReloadException();
                }
                throw new TunnelException("新订阅在线加载失败，已恢复旧列表并保留待应用订阅。");
            }
        }
        finally
        {
            DeleteUpdateFile(staged);
        }
    }

    Task ReloadProviderPair() => Task.WhenAll(ReloadProvider(MainProvider), ReloadProvider(ReportProvider));

    async Task ReloadProvider(string name)
    {
        using var response = await api.PutAsync($"providers/proxies/{name}", null);
        response.EnsureSuccessStatusCode();
    }

    static void DeleteUpdateFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task BlockTunnelConnections()
    {
        await Select(Blocked);
        await CloseTunnelConnections();
        // Mihomo 1.19.34 lists a flow only after dial succeeds. Let in-flight TCP/UDP dials
        // pass their five-second deadline, then close any that finished under the old selector.
        await Task.Delay(TimeSpan.FromSeconds(5.25));
        await CloseTunnelConnections();
    }

    async Task CloseTunnelConnections()
    {
        using var snapshot = await api.GetAsync("connections");
        snapshot.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync());
        var connections = document.RootElement.GetProperty("connections");
        if (connections.ValueKind == JsonValueKind.Null) return;
        var ids = connections.EnumerateArray()
            .Where(connection => connection.GetProperty("chains").EnumerateArray().Any(link => link.GetString() == Group))
            .Select(connection => connection.GetProperty("id").GetGuid()).ToArray();
        await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (id, token) =>
        {
            using var response = await api.DeleteAsync($"connections/{id}", token);
            response.EnsureSuccessStatusCode();
        });
    }

    // A non-forced reload keeps the mixed listener and established sockets. The new rule
    // gate rejects fresh dials until both the old node and the mode have been restored.
    public async Task ReloadProxyRules(string policy)
    {
        using var before = await ReadTunnelGroup();
        var selected = before.RootElement.GetProperty("now").GetString()
            ?? throw new TunnelException("无法确认当前节点。");
        ruleMonitors?.Cancel();
        try
        {
            var payload = Config(apiPort, Path.GetFileName(Provider), false, false, out var rules);
            using var body = new StringContent(JsonSerializer.Serialize(new { payload }), Encoding.UTF8, "application/json");
            logPolicy = "switching";
            try
            {
                using var response = await api.PutAsync("configs?force=false", body);
                response.EnsureSuccessStatusCode();
                LoadedIkerRules = rules;
            }
            finally
            {
                // A lost response does not tell us whether Mihomo installed the new gate.
                try { await RestoreSelector(); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    try { await RestoreSelector(); }
                    catch (Exception retry) when (retry is HttpRequestException or OperationCanceledException)
                    {
                        throw new RuleRestoreException(retry);
                    }
                }
            }
        }
        finally
        {
            if (!logReader.IsCancellationRequested && logPolicy != "switching") StartRuleMonitors();
        }

        async Task RestoreSelector()
        {
            await Select(selected);
            await SetRoutingMode(policy);
        }
    }

    public async Task SetRoutingMode(string value)
    {
        var disabled = RoutingRules.SwitchDisabled(value);
        logPolicy = "switching";
        // Hold traffic at rule zero while the core toggles the rules one by one.
        await ToggleRules(new() { [0] = false });
        await ToggleRules(disabled);
        await ToggleRules(new() { [0] = true });
        logPolicy = value;
    }

    async Task ToggleRules(Dictionary<int, bool> disabled)
    {
        using var body = new StringContent(JsonSerializer.Serialize(disabled), Encoding.UTF8, "application/json");
        using var response = await api.PatchAsync("rules/disable", body);
        response.EnsureSuccessStatusCode();
    }

    public Task SelectProbe(string name, CancellationToken cancellation) => Select(ProbeGroup, name, cancellation);

    public async Task<WebProxy> SelectReportProbe(int slot, string name, CancellationToken cancellation)
    {
        await Select(ReportSelector(slot), name, cancellation);
        return LocalProbeProxy(reportPorts[slot], reportPassword);
    }

    static string ReportSelector(int slot) => slot == 0 ? ReportGroup : $"{ReportGroup}{slot + 1}";

    public async Task<string?> AutomaticMember(CancellationToken token)
    {
        using var response = await api.GetAsync($"proxies/{Automatic}", token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return json.RootElement.TryGetProperty("now", out var member) ? member.GetString() : null;
    }

    public async Task ReadTraffic(Action<long, long> receive, CancellationToken token)
    {
        using var response = await api.GetAsync("traffic", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        while (!token.IsCancellationRequested)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(5));
            var line = await reader.ReadLineAsync(idle.Token) ?? throw new EndOfStreamException();
            using var json = JsonDocument.Parse(line);
            receive(json.RootElement.GetProperty("down").GetInt64(), json.RootElement.GetProperty("up").GetInt64());
        }
    }

    public WebProxy ProbeProxy() => LocalProbeProxy(probePort, probePassword);

    static WebProxy LocalProbeProxy(int port, string password) => new($"http://127.0.0.1:{port}")
    {
        Credentials = new NetworkCredential(ProbeUser, password)
    };

    async Task Select(string group, string name, CancellationToken cancellation)
    {
        using var body = new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json");
        using var res = await api.PutAsync($"proxies/{group}", body, cancellation);
        res.EnsureSuccessStatusCode();
    }

    public async Task<int> Latency()
    {
        var probe = NodeCheckSettings.Load();
        using var res = await api.GetAsync($"proxies/{Group}/delay?timeout={probe.TimeoutMs}&url={Uri.EscapeDataString(probe.HealthCheckUrl)}");
        res.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("delay").GetInt32();
    }

    public async Task<int?> ProbeLatency(string node, CancellationToken cancellation, bool manual = false,
        NodeCheckSettings? settings = null)
    {
        var probe = settings ?? NodeCheckSettings.Load();
        var proxy = $"providers/proxies/{(manual ? ReportProvider : MainProvider)}/{Uri.EscapeDataString(node)}";
        var path = proxy + "/healthcheck" +
            $"?timeout={probe.TimeoutMs}&expected=204&url={Uri.EscapeDataString(probe.HealthCheckUrl)}";
        using var res = await api.GetAsync(path, cancellation);
        if (manual && res.StatusCode is HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout)
            throw new TimeoutException();
        if (!res.IsSuccessStatusCode) return null;
        using var result = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellation));
        if (result.RootElement.ValueKind != JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("delay", out var delay) || delay.ValueKind != JsonValueKind.Number ||
            !delay.TryGetInt32(out int ms) || ms <= 0) return null;

        // Mihomo can return a delay for a completed HTTP exchange even if the target
        // returned an unexpected status. The per-URL health state checks expected=204.
        using var details = await api.GetAsync(proxy, cancellation);
        if (!details.IsSuccessStatusCode) return null;
        using var health = JsonDocument.Parse(await details.Content.ReadAsStringAsync(cancellation));
        return health.RootElement.ValueKind == JsonValueKind.Object &&
            health.RootElement.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Object &&
            extra.TryGetProperty(probe.HealthCheckUrl, out var test) && test.ValueKind == JsonValueKind.Object &&
            test.TryGetProperty("alive", out var alive) && alive.ValueKind == JsonValueKind.True ? ms : null;
    }

    public static async Task CheckRules(string? overrideFile, byte[]? sharedRules = null)
    {
        if (!File.Exists(Core)) throw new TunnelException("请将官方 Mihomo 内核 mihomo.exe 放到程序目录。");
        var config = new Dictionary<string, object>
        {
            ["proxy-groups"] = new[] { new { name = Group, type = "select", proxies = new[] { "DIRECT" } } }
        };
        RoutingRules.Apply(config, overrideFile, sharedRules: sharedRules);
        Directory.CreateDirectory(Home);
        RoutingRules.InstallGeoData();
        var path = Path.Combine(Home, "rules-check-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(config));
            using var limits = new KillOnCloseJob();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var launch = new ProcessStartInfo(Core)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "-t", "-d", Home, "-f", path }) launch.ArgumentList.Add(arg);
            using var child = Process.Start(launch) ?? throw new TunnelException("无法运行 Mihomo。");
            if (!child.HasExited)
            {
                try { limits.Add(child); }
                catch (System.ComponentModel.Win32Exception) when (child.HasExited) { }
            }
            await Task.WhenAll(child.StandardOutput.ReadToEndAsync(timeout.Token),
                child.StandardError.ReadToEndAsync(timeout.Token), child.WaitForExitAsync(timeout.Token));
            if (child.ExitCode != 0) throw new TunnelException("Mihomo 校验失败。请检查分流规则和 Geo 数据。");
        }
        finally { File.Delete(path); }
    }

    string Config(int controller, string provider, bool tun, bool auxiliary, out string[]? loadedRules)
    {
        loadedRules = null;
        string? uplink = tun ? null : WindowsProxyRoute.UplinkBehindTunnel();
        var dns = new Dictionary<string, object> { ["enable"] = tun || uplink is not null, ["ipv6"] = true };
        if (tun)
        {
            dns["enhanced-mode"] = "fake-ip";
            dns["default-nameserver"] = new[] { "223.5.5.5" };
            dns["nameserver"] = new[] { "https://1.1.1.1/dns-query", "https://223.5.5.5/dns-query" };
            dns["proxy-server-nameserver"] = new[] { "https://223.5.5.5/dns-query" };
            dns["direct-nameserver"] = new[] { "system" };
            dns["fake-ip-filter"] = new[] { "localhost", "+.localhost", "+.local", "+.lan", "+.home.arpa" };
            dns["nameserver-policy"] = new Dictionary<string, string[]>
            {
                ["geosite:cn"] = ["https://223.5.5.5/dns-query", "https://doh.pub/dns-query"],
                ["+.local,+.lan,+.home.arpa,localhost"] = ["system"]
            };
        }
        else if (uplink is not null)
        {
            // Resolve node hosts outside the active TUN's fake-IP DNS while keeping system DNS for other names.
            dns["default-nameserver"] = new[] { "223.5.5.5" };
            dns["nameserver"] = new[] { "system" };
            dns["proxy-server-nameserver"] = new[] { "https://223.5.5.5/dns-query" };
            dns["use-system-hosts"] = false;
        }

        var groups = new List<object>
        {
            // Mihomo falls back to the first member if a selected provider node disappears.
            new Dictionary<string, object> { ["name"] = Group, ["type"] = "select", ["proxies"] = new[] { Blocked, Automatic },
                ["use"] = new[] { MainProvider }, ["exclude-filter"] = ProviderNotice },
            new Dictionary<string, object> { ["name"] = Automatic, ["type"] = "url-test", ["use"] = new[] { MainProvider },
                // The app schedules region-filtered probes. A positive interval makes Mihomo probe the whole provider.
                ["url"] = NodeCheckSettings.Load().HealthCheckUrl, ["expected-status"] = "204", ["interval"] = 0,
                ["tolerance"] = 50, ["exclude-filter"] = ProviderNotice,
                ["empty-fallback"] = Blocked }
        };
        var fileProvider = new Dictionary<string, object> { ["type"] = "file", ["path"] = provider };
        if (uplink is not null)
            fileProvider["override"] = new Dictionary<string, string> { ["interface-name"] = uplink };
        var providers = new Dictionary<string, object> { [MainProvider] = fileProvider };
        // Each provider owns its own Mihomo health history. The manual report must not
        // change the history consulted by the active url-test group.
        if (!auxiliary) providers[ReportProvider] = fileProvider;
        var config = new Dictionary<string, object>
        {
            ["mixed-port"] = ProxyPort,
            ["allow-lan"] = false,
            ["bind-address"] = "127.0.0.1",
            ["external-controller"] = $"127.0.0.1:{controller}",
            ["secret"] = secret,
            ["mode"] = "rule",
            ["find-process-mode"] = auxiliary ? "off" : "always",
            ["log-level"] = auxiliary ? "error" : "info",
            ["ipv6"] = true,
            ["profile"] = new Dictionary<string, object> { ["store-selected"] = false },
            ["dns"] = dns,
            ["proxy-providers"] = providers,
            ["proxy-groups"] = groups,
            ["rules"] = new[] { "MATCH,Tunnel", "MATCH,REJECT" }
        };
        if (!auxiliary)
        {
            groups.Add(new { name = ProbeGroup, type = "select", use = new[] { MainProvider }, hidden = true });
            var listeners = new List<object> { ProbeListener(ProbeInbound, ProbeGroup, probePort, probePassword) };
            for (int slot = 0; slot < reportPorts.Length; slot++)
            {
                string selector = ReportSelector(slot);
                groups.Add(new { name = selector, type = "select", use = new[] { ReportProvider }, hidden = true });
                listeners.Add(ProbeListener($"{ReportInboundPrefix}-{slot + 1}", selector, reportPorts[slot], reportPassword));
            }
            config["listeners"] = listeners;
            loadedRules = RoutingRules.ApplySwitchable(config);
        }
        if (tun)
            config["tun"] = new Dictionary<string, object>
            {
                ["enable"] = true, ["stack"] = "mixed", ["auto-route"] = true,
                ["auto-detect-interface"] = true, ["strict-route"] = true,
                ["dns-hijack"] = new[] { "any:53", "tcp://any:53" }
            };
        return JsonSerializer.Serialize(config);
    }

    static object ProbeListener(string name, string selector, int port, string password) => new
    {
        name, type = "http", listen = "127.0.0.1", port, proxy = selector,
        users = new[] { new { username = ProbeUser, password } }
    };

    static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        logReader.Cancel();
        ruleMonitors?.Dispose();
        trafficAudit.Dispose();
        logReader.Dispose();
        job.Dispose();
        if (ownsCore && process is { HasExited: false })
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(2000); }
            catch (InvalidOperationException) { }
        }
        process?.Dispose();
        api.Dispose();
    }
}

internal sealed class TunnelException(string message) : Exception(message);

internal sealed class RuleRestoreException(Exception inner) : Exception("无法恢复原节点和分流策略。", inner);

internal sealed class ProviderReloadException() : Exception("无法确认内核已恢复旧节点列表。");
