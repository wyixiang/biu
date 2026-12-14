using System.IO;
using System.Net;
using System.Security.Principal;
using System.Text.Json;

namespace PersonalTunnel;

internal sealed class TunnelController : IDisposable
{
    static readonly TimeSpan SubscriptionRecoveryInterval = TimeSpan.FromMinutes(3);
    static readonly TimeSpan ActivePathCheckInterval = TimeSpan.FromSeconds(30);
    const int MaxRecoveryProbes = 6;
    CoreSession? session;
    SystemProxy? systemProxy;
    bool manageProxy;
    readonly NodeOptimizer optimizer = new();
    readonly NodeCheckSchedule schedule = new();
    readonly NodeFailureTracker failures = new();
    readonly TunnelDiagnostics diagnostics = TunnelDiagnostics.Local;
    string? activeSubscription;
    string? healthUpdateNotice;
    DateTimeOffset nextSubscriptionRecovery;
    bool awaitingSubscriptionRecovery;
    bool CanRefreshActiveSubscription => !string.IsNullOrEmpty(activeSubscription) && activeSubscription == Subscription;
    internal string[]? LoadedIkerRules => session?.LoadedIkerRules;
    readonly LatencyReportRunner latencyReports = new();
    CancellationTokenSource? nodeProbe;
    NodeCheckKind? runningNodeCheck;
    CancellationTokenSource? trafficReader;
    string? automaticMember;
    DateTimeOffset nextMemberRead;
    bool readingMember;
    DateTimeOffset nextPathCheck;
    Guid? manualPathRound;
    DateTimeOffset? lastNodeCheck;
    NodeMeasurement[] nodeQuality = [];
    string[] nodes = [];
    string? selectedNode;
    string? activeNode;
    string? mode;
    static string RoutingModePath => Path.Combine(CoreSession.Home, "routing-mode.txt");
    string routingMode = "ikerRule";
    SubscriptionQuota? quota;
    SubscriptionInfo? profileInfo;
    DateTimeOffset nextQuotaCheck;
    DateTimeOffset? nextSubscriptionRefresh;
    int profileVersion;
    Task<CommandResult>? pendingQuota;

    public string Subscription { get; private set; } = "";
    public string Message { get; private set; } = "已断开";
    public TunnelState State
    {
        get
        {
            bool loaded = File.Exists(CoreSession.Provider) || File.Exists(CoreSession.PendingProvider);
            bool connected = session?.Active == true;
            bool scheduled = connected && routingMode != "direct";
            return new(loaded, connected, connected ? mode : null, connected ? selectedNode : null,
                connected ? nodes : [], connected ? session?.ProxyPort : null, Busy,
                RoutingLog.DirectoryPath, RoutingRules.OverridePath, optimizer.Region,
                connected && routingMode != "direct" && activeNode != CoreSession.Blocked
                    ? (activeNode == CoreSession.Automatic ? automaticMember : activeNode) : null,
                lastNodeCheck, nodeQuality, DownloadBytesPerSecond, UploadBytesPerSecond, quota, routingMode, profileInfo,
                scheduled ? schedule.NextCheck : null, runningNodeCheck is not null, healthUpdateNotice,
                scheduled ? schedule.NextTop : null, scheduled ? schedule.NextFull : null, nextSubscriptionRefresh);
        }
    }
    public bool Busy { get; private set; }
    public LatencyReport? Report => latencyReports.Current;
    public IReadOnlyDictionary<string, LatencyRow> NodeResults => latencyReports.Latest;
    public event Action? ReportChanged
    {
        add => latencyReports.Changed += value;
        remove => latencyReports.Changed -= value;
    }
    public event Action? Changed;
    public event Action? TrafficChanged;
    public event Action? ScheduleTick;
    public long? DownloadBytesPerSecond { get; private set; }
    public long? UploadBytesPerSecond { get; private set; }

    public TunnelController(bool manageProxy = true)
    {
        this.manageProxy = manageProxy;
        try
        {
            if (manageProxy) SystemProxy.Recover();
            if (File.Exists(RoutingModePath))
            {
                var saved = File.ReadAllText(RoutingModePath).Trim();
                if (saved is "global" or "rules" or "direct") routingMode = saved;
            }
            Subscription = SubscriptionStorage.Load();
            ReadProfileInfo();
        }
        catch { Message = "无法恢复上次设置，可重新导入订阅。"; }
    }

    public Task<CommandResult> KeepTunnel() => Run("正在保留当前连接…", async () =>
    {
        var id = Guid.NewGuid();
        string stage = "snapshot";
        try
        {
            var current = RequireConnection();
            CancelNodeProbe();
            latencyReports.Cancel("biu 正在退出，测速已取消。");
            diagnostics.Write("handoff_started", new { handoffId = id, mode, routingMode, current.ProxyPort });
            var snapshot = new HeldTunnel(TunnelHandoff.Version, id, current.Snapshot(), mode!,
                routingMode, selectedNode, Quota.SourceId(activeSubscription), schedule.NextTop, schedule.NextFull,
                schedule.NextRecovery);
            stage = "wait_for_helper";
            await current.HoldForHelper(snapshot);
            manageProxy = false;
            diagnostics.Write("handoff_held", new { handoffId = id, mode, current.ProxyPort });
            return Result(true, "当前连接已由后台助手保留。");
        }
        catch (Exception ex)
        {
            diagnostics.Write("handoff_failed", new { handoffId = id, stage, errorType = ex.GetType().Name });
            throw;
        }
    }, "无法保留连接，biu 仍保持运行。");

    public async Task PrepareResume(HeldTunnel held)
    {
        var proxy = held.Mode == "proxy" ? SystemProxy.Resume(held.Core.ProxyPort) : null;
        var resumed = await CoreSession.Resume(held.Core, held.RoutingMode, held.Mode == "tun");
        session = resumed.Session;
        systemProxy = proxy;
        nodes = resumed.Nodes;
        activeNode = resumed.ActiveNode;
        selectedNode = held.SelectedNode is { } selected && (selected == CoreSession.Blocked || nodes.Contains(selected)) ? selected
            : nodes.Contains(activeNode) ? activeNode : nodes[0];
        mode = held.Mode;
        routingMode = held.RoutingMode;
        activeSubscription = Quota.SourceId(Subscription) == held.SubscriptionId ? Subscription : null;
        var now = DateTimeOffset.Now;
        schedule.Start(now, held.NextFull ?? now.AddMinutes(1), held.NextTop, held.NextRecovery);
        nextPathCheck = now + ActivePathCheckInterval;
        Message = ConnectedMessage();
    }

    public void CompleteResume(TunnelHandoff handoff)
    {
        var current = RequireConnection();
        handoff.Complete();
        manageProxy = true;
        current.AcceptHandoff();
        _ = MonitorTraffic(current);
        diagnostics.Write("session_resumed", new { handoffId = handoff.Tunnel.Id, mode, routingMode,
            node = TunnelDiagnostics.Node(activeNode), current.ProxyPort });
    }

    public Task<CommandResult> Execute(CommandRequest request) => request.Command switch
    {
        "status" or "nodes" => Task.FromResult(Result(true, Message)),
        "import-url" when request.Argument is { } url => Run("正在下载并校验订阅…",
            () => ImportSubscription(url), "导入失败，请检查内核文件和订阅地址。"),
        "update" => Run("正在更新订阅…", () => ImportSubscription(Subscription),
            "更新失败，请检查内核文件和订阅地址。"),
        "refresh-quota" => RefreshQuota(),
        "subscription-period" when request.Argument is "year/month" or "month/month" =>
            Run("正在保存订阅周期…", () =>
            {
                ProfileDetails.SetPeriods(Subscription, request.Argument.Split('/')[0], "month");
                profileInfo = ProfileDetails.WithPeriods(profileInfo, Subscription);
                return Task.FromResult(Result(true, "订阅周期已保存。"));
            }, "无法保存订阅周期。"),
        "routing-mode" when request.Argument is null => Task.FromResult(Result(true, routingMode)),
        "routing-mode" when request.Argument is "ikerRule" or "rules" or "global" or "direct" =>
            Run("正在切换分流策略…", () => SetRoutingMode(request.Argument), "切换分流策略失败。"),
        "import-yaml" when request.Argument is { } path => Run("正在校验 YAML…",
            () => ImportYaml(path), "无法读取该配置文件。"),
        "connect" when request.Argument is "proxy" or "tun" => Run("正在启动 Mihomo…",
            () => Connect(request.Argument), "连接失败，请检查是否已有其他代理客户端正在运行。"),
        "disconnect" => Run("正在断开…", Disconnect,
            "断开时无法恢复 Windows 代理设置。"),
        "select" when request.Argument is { } node => Run("正在切换节点…",
            () => Select(node), "切换节点失败。"),
        "auto-select" when request.Argument is null => Task.FromResult(Result(true,
            selectedNode == CoreSession.Automatic ? "自动选点已开启。" : "自动选点已关闭。")),
        "auto-select" when request.Argument is "on" or "off" => Run("正在更改自动选点…",
            () => SetAutomatic(request.Argument == "on"), "无法更改自动选点。"),
        "delay" => Run("正在测速…", Delay, "测速失败或超时，请尝试其他节点。"),
        "latency-start" when request.Argument is null or "full" or "any" or "japan" or "us" or "top3" =>
            Task.FromResult(StartLatencyReport(request.Argument)),
        "latency-status" => Task.FromResult(Result(true, Report is null ? "还没有测速记录。" : "节点测速结果。") with { Report = Report }),
        "latency-cancel" => Task.FromResult(CancelLatencyReport()),
        "list-rules" when request.Argument is "rules" or "overrides" or "ikerConfig" or "adaptiveDirect" =>
            Task.FromResult(ListRules(request.Argument)),
        "reload-rules" => Run("正在加载分流规则…", async () =>
        {
            var current = RequireConnection();
            if (mode != "proxy") throw new TunnelException("TUN 模式请在下次连接时载入新规则。");
            if (nodeProbe is not null || latencyReports.IsRunning)
                throw new TunnelException("请在本轮测速结束后重新加载规则。");
            try { await current.ReloadProxyRules(routingMode); }
            catch (RuleRestoreException)
            {
                Stop();
                throw new TunnelException("无法恢复原节点和分流策略，已断开连接并恢复系统代理设置。");
            }
            return Result(true, "新规则已加载，已有连接沿用原出口。");
        }, "加载规则失败，请检查当前连接。"),
        "check-rules" => Run("正在校验分流规则…", () => CheckRules(request.Argument), "无法校验分流规则。"),
        "check-iker-config" or "check-iker-config-data" or "update-iker-config" or "update-iker-config-data" when request.Argument is { } input =>
            Run("正在校验 ikerRule 配置…", () => ConfigureIkerRules(request.Command, input), "无法读取或保存 ikerRule 配置。"),
        "logs-traffic" when int.TryParse(request.Argument, out int days) && days is >= 1 and <= 14 =>
            Run("正在汇总本机流量…", async () =>
            {
                session?.FlushTrafficAudit();
                var report = await Task.Run(() => TrafficLogExchange.Local(days));
                return Result(true, "本机流量已汇总。") with
                {
                    LogSummary = JsonSerializer.SerializeToElement(new { traffic = report }, CommandProtocol.Json)
                };
            }, "无法读取本机流量日志。"),
        "logs-export" or "logs-merge" when request.Argument is { } parameters =>
            Run("正在处理路由日志摘要…", () => ExchangeRouteLogs(request.Command, parameters), "无法读取或保存路由日志摘要。"),
        "auto-region" when request.Argument is null => Task.FromResult(Result(true, $"自动选择地区 · {optimizer.Region}")),
        "auto-region" when request.Argument is "any" or "japan" or "us" => Run("正在应用自动选区…",
            () => SetRegion(request.Argument), "无法保存自动选区。"),
        _ => Task.FromResult(Result(false, "无法识别命令或参数。"))
    };

    public CommandResult Result(bool ok, string message) => new(ok, message, State);

    async Task<CommandResult> Run(string progress, Func<Task<CommandResult>> operation, string fallback)
    {
        if (Busy) return Result(false, "正在执行其他操作，请稍后再试。");

        Busy = true;
        Message = progress;
        Changed?.Invoke();
        CommandResult result;
        try { result = await operation(); }
        catch (TunnelException ex) { result = Result(false, ex.Message); }
        catch (Exception) { result = Result(false, fallback); }
        finally { Busy = false; }
        Message = result.Message;
        Changed?.Invoke();
        return result with { State = State };
    }

    string ImportDestination => session?.Active == true || File.Exists(CoreSession.PendingProvider)
        ? CoreSession.PendingProvider : CoreSession.Provider;

    CommandResult Imported(int count) => Result(true, session?.Active == true
        ? $"已保存 {count} 个节点，下次连接时生效。" : $"已导入 {count} 个节点。") with { ImportedNodes = count };

    async Task<CommandResult> ImportSubscription(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new TunnelException("没有保存 HTTPS 订阅，请先导入。");
        url = url.Trim();
        var download = await CoreSession.Download(url);
        string destination = ImportDestination;
        int count = await CoreSession.Import(download, () => SubscriptionStorage.Save(url), destination);
        Subscription = url;
        ReadProfileInfo();
        diagnostics.Write("profile_saved", new { source = "subscription", nodes = count, pending = destination == CoreSession.PendingProvider });
        return Imported(count);
    }

    async Task<CommandResult> ImportYaml(string path)
    {
        await using var stream = File.OpenRead(path);
        var profile = await CoreSession.ReadProfile(stream);
        string destination = ImportDestination;
        int count = await CoreSession.Import(profile, SubscriptionStorage.Clear, destination);
        Subscription = "";
        ReadProfileInfo();
        diagnostics.Write("profile_saved", new { source = "local_yaml", nodes = count, pending = destination == CoreSession.PendingProvider });
        return Imported(count);
    }

    void ReadProfileInfo()
    {
        profileVersion++;
        failures.Bind(Subscription);
        if (!CanRefreshActiveSubscription) awaitingSubscriptionRecovery = false;
        if (session is null) ReadReportProfile();
        quota = CoreSession.LoadQuota(Subscription);
        profileInfo = ProfileDetails.WithPeriods(CoreSession.InspectProfile(Subscription), Subscription);
        nextQuotaCheck = quota is null ? DateTimeOffset.MinValue : quota.UpdatedAt.AddMinutes(30);
        nextSubscriptionRefresh = null;
        if (Subscription.Length != 0)
        {
            var updated = profileInfo?.UpdatedAt ?? DateTimeOffset.Now;
            var attempt = ProfileDetails.LastScheduledRefresh(Subscription);
            nextSubscriptionRefresh = NodeCheckSchedule.NextRefresh(updated, attempt);
        }
    }

    void ReadReportProfile()
    {
        var path = File.Exists(CoreSession.PendingProvider) ? CoreSession.PendingProvider : CoreSession.Provider;
        latencyReports.UseProfile(LatencyReportStore.ProfileId(path, Subscription));
    }

    Task<CommandResult> RefreshQuota()
    {
        if (Subscription.Length == 0)
            return Task.FromResult(Result(false, "仅在线订阅支持向服务商刷新余量。"));
        if (pendingQuota is not { IsCompleted: false })
            pendingQuota = FetchQuota(Subscription, profileVersion);
        return pendingQuota;
    }

    async Task<CommandResult> FetchQuota(string url, int version)
    {
        nextQuotaCheck = DateTimeOffset.Now.AddMinutes(5);
        try
        {
            var download = await CoreSession.Download(url);
            if (version != profileVersion) return Result(false, "订阅已更换，请刷新当前订阅。");
            if (download.Quota is not { } current) return Result(false, "服务商未返回流量信息。");
            CoreSession.SaveRefreshedQuota(url, current);
            quota = current;
            nextQuotaCheck = DateTimeOffset.Now.AddMinutes(30);
            Changed?.Invoke();
            return Result(true, "订阅余量已更新。");
        }
        catch (Exception)
        {
            return Result(false, "暂时无法更新订阅余量，请稍后重试。");
        }
    }

    async Task<CommandResult> SetRoutingMode(string next)
    {
        if (routingMode == next) return Result(true, $"分流策略已设为 {next}。");
        var current = session;
        try
        {
            if (current is { Active: true }) await current.SetRoutingMode(next);
            Directory.CreateDirectory(CoreSession.Home);
            string temporary = RoutingModePath + ".tmp";
            File.WriteAllText(temporary, next);
            File.Move(temporary, RoutingModePath, overwrite: true);
        }
        catch
        {
            if (current is { Active: true })
            {
                try { await current.SetRoutingMode(routingMode); }
                catch
                {
                    Stop();
                    throw new TunnelException("切换失败且内核无法恢复原策略，已断开连接。");
                }
            }
            throw;
        }
        string previous = routingMode;
        routingMode = next;
        if (next == "direct")
        {
            CancelNodeProbe();
            optimizer.ConfirmPoolOutage(false, false);
        }
        diagnostics.Write("routing_mode_changed", new { previous, current = next, connected = current?.Active == true });
        return Result(true, $"分流策略已设为 {next}。");
    }

    async Task<CommandResult> Connect(string requestedMode)
    {
        if (session?.Active == true)
        {
            if (mode != requestedMode) throw new TunnelException("请先断开连接再切换模式。");
            if (systemProxy?.CheckBinding(explicitConnect: true) is { } problem) return Result(false, problem);
            return Result(true, ConnectedMessage());
        }

        bool tun = requestedMode == "tun";
        if (tun && !IsAdministrator())
            throw new TunnelException("TUN 需要管理员权限。请退出当前进程，再从管理员终端连接。");

        Stop();
        var candidate = new CoreSession();
        bool loadPending = File.Exists(CoreSession.PendingProvider);
        try
        {
            if (loadPending)
                File.Move(CoreSession.PendingProvider, CoreSession.Provider, overwrite: true);
            var available = await candidate.Start(tun, CoreSession.Provider);
            var saved = File.Exists(CoreSession.Choice) ? File.ReadAllText(CoreSession.Choice) : "";
            var node = saved == CoreSession.Blocked || available.Contains(saved) ? saved : available[0];
            var actual = node == CoreSession.Automatic ? optimizer.InitialNode(available, DateTimeOffset.Now) : node;
            await candidate.Select(actual);
            await candidate.SetRoutingMode(routingMode);
            systemProxy = tun ? null : new SystemProxy(candidate.ProxyPort);
            session = candidate;
            activeSubscription = Subscription;
            mode = requestedMode;
            nodes = available;
            selectedNode = node;
            activeNode = actual;
            _ = MonitorTraffic(candidate);
            var now = DateTimeOffset.Now;
            schedule.Start(now, now.AddSeconds(3));
            nextPathCheck = now + ActivePathCheckInterval;
            diagnostics.Write("session_connected", new { mode, routingMode, node = TunnelDiagnostics.Node(actual),
                candidate.ProxyPort, pendingProfileApplied = loadPending });
            return Result(true, ConnectedMessage());
        }
        catch (Exception ex)
        {
            diagnostics.Write("session_connect_failed", new { mode = requestedMode, errorType = ex.GetType().Name });
            candidate.Dispose();
            throw;
        }
    }

    string RegionUnavailable() => $"没有可用的{NodeOptimizer.RegionName(optimizer.Region)}节点，代理流量已暂停。";

    string ConnectedMessage() => activeNode == CoreSession.Blocked && routingMode != "direct" ? RegionUnavailable()
        : mode == "tun" ? "已连接 · TUN" : "已连接 · Windows 系统代理";

    CoreSession RequireConnection() => session is { Active: true } active
        ? active : throw new TunnelException("请先连接。");

    Task<CommandResult> Disconnect()
    {
        if (session is { } current)
            diagnostics.Write("disconnect_requested", new { mode, routingMode, current.ProxyPort,
                node = TunnelDiagnostics.Node(State.ActiveNode) });
        Stop();
        return Task.FromResult(Result(true, "已断开"));
    }

    async Task<CommandResult> Select(string node)
    {
        if (node == CoreSession.Automatic) return await SetAutomatic(true);
        var active = RequireConnection();
        if (!nodes.Contains(node)) throw new TunnelException("未找到该节点，请用 nodes 查看节点名称。");
        if (activeNode == node) return Result(true, $"当前节点 · {node}");
        bool automatic = selectedNode == CoreSession.Automatic;
        string? previous = State.ActiveNode;
        CancelNodeProbe();
        try
        {
            await active.Select(node);
        }
        catch (Exception ex)
        {
            diagnostics.Write("node_switch", new { trigger = "manual", outcome = "failed", previous = TunnelDiagnostics.Node(previous),
                requested = TunnelDiagnostics.Node(node), region = optimizer.Region, errorType = ex.GetType().Name });
            throw;
        }
        activeNode = node;
        if (automatic) optimizer.Switched(node, DateTimeOffset.Now);
        else selectedNode = node;
        diagnostics.Write("node_switch", new { trigger = "manual", outcome = "applied", previous = TunnelDiagnostics.Node(previous),
            current = TunnelDiagnostics.Node(node), automatic, region = optimizer.Region });
        awaitingSubscriptionRecovery = false;
        automaticMember = null;
        schedule.ClearRecovery();
        nextPathCheck = DateTimeOffset.Now + ActivePathCheckInterval;
        return automatic ? Result(true, $"当前节点 · {node}")
            : SaveSelection(node, $"当前节点 · {node}", "已切换节点，但无法保存选择。");
    }

    async Task<CommandResult> SetAutomatic(bool enabled)
    {
        var current = RequireConnection();
        string message = enabled ? "自动选点已开启。" : "自动选点已关闭。";
        if (enabled == (selectedNode == CoreSession.Automatic)) return Result(true, message);
        CancelNodeProbe();
        if (!enabled && activeNode == CoreSession.Automatic)
        {
            var member = await CaptureMeasurementNode(current) ?? CoreSession.Blocked;
            await current.Select(member);
            activeNode = member;
            automaticMember = null;
        }
        string selection = enabled ? CoreSession.Automatic : activeNode ?? CoreSession.Blocked;
        selectedNode = selection;
        schedule.ClearRecovery();
        var now = DateTimeOffset.Now;
        if (enabled && State.ActiveNode is { } active) optimizer.Switched(active, now);
        else if (enabled) schedule.RecheckAt(now);
        nextPathCheck = now + ActivePathCheckInterval;
        diagnostics.Write("automatic_selection_changed", new { enabled, region = optimizer.Region,
            node = TunnelDiagnostics.Node(State.ActiveNode) });
        return SaveSelection(selection, message, "自动选点状态已应用，但无法保存。");
    }

    CommandResult SaveSelection(string selection, string message, string failure)
    {
        try { File.WriteAllText(CoreSession.Choice, selection); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result(false, failure);
        }
        return Result(true, message);
    }

    async Task<CommandResult> Delay()
    {
        if (routingMode == "direct") throw new TunnelException("直连策略没有代理节点可测速。");
        var active = RequireConnection();
        if (activeNode == CoreSession.Blocked) throw new TunnelException(RegionUnavailable());
        var settings = NodeCheckSettings.Load();
        string? node = activeNode == CoreSession.Automatic ? await active.AutomaticMember(default) : activeNode;
        if (node is null || !nodes.Contains(node)) throw new TunnelException("尚未选中实际节点。");
        int? latency = await NodeOptimizer.ReadDelay(active, node, default, manual: true, settings: settings);
        bool retry = !latency.HasValue && CanRefreshActiveSubscription;
        if (retry) latency = await NodeOptimizer.ReadDelay(active, node, default, manual: true, settings: settings);
        ObserveNodeHealth([(node, latency.HasValue, retry && !latency.HasValue)]);
        latencyReports.RecordDelay(node, latency, DateTimeOffset.Now);
        if (!latency.HasValue) throw new TunnelException("当前节点延迟测试失败或超时。");
        return Result(true, $"当前节点延迟 · {latency} ms") with { LatencyMs = latency };
    }

    async Task<string?> CaptureMeasurementNode(CoreSession current)
    {
        if (current != session || routingMode == "direct" || activeNode == CoreSession.Blocked) return null;
        string? known = State.ActiveNode;
        if (activeNode != CoreSession.Automatic || known is not null) return known;
        try
        {
            var member = await current.AutomaticMember(default);
            if (current != session || activeNode != CoreSession.Automatic || member is null or CoreSession.Automatic or CoreSession.Blocked ||
                !nodes.Contains(member)) return null;
            automaticMember ??= member;
            return member;
        }
        catch (Exception) { return null; }
    }

    CommandResult StartLatencyReport(string? testRegion)
    {
        if (latencyReports.IsRunning) return Result(true, "本轮测速已在进行。") with { Report = Report };
        if (Busy) return Result(false, "正在执行其他操作，请稍后再试。");
        if (session is not { Active: true } current) return Result(false, "请先连接再测速。");
        bool automaticAtStart = selectedNode == CoreSession.Automatic;
        bool topOnly = testRegion == "top3";
        string region = testRegion is null or "top3" or "full" ? optimizer.Region : testRegion;
        string? active = State.ActiveNode;
        var candidates = topOnly ? optimizer.TopCandidates(nodes, NodeResults, active)
            : nodes.Where(name => NodeOptimizer.MatchesRegion(name, region)).Distinct(StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0) return Result(false, "当前范围内没有可测速的节点。");
        CancelNodeProbe();
        int version = profileVersion;
        var roundId = Guid.NewGuid();
        var settings = NodeCheckSettings.Load();
        bool coversRoutineScope = region == optimizer.Region || region == "any";
        int downloadWorkers = region == "any" && !topOnly ? current.ReportDownloadSlots : 1;
        Action? restoreCountdown = null;
        if (routingMode != "direct" && coversRoutineScope)
        {
            var previousTop = schedule.NextTop;
            var previousFull = schedule.NextFull;
            schedule.RestartForManual(DateTimeOffset.Now, !topOnly);
            restoreCountdown = () => schedule.RestoreRoutineChecks(previousTop, previousFull);
        }
        diagnostics.Write("manual_report_started", new { roundId, region, routingMode, current.ProxyPort,
            active = TunnelDiagnostics.Node(active), nodes = candidates.Length, topOnly,
            latencyWorkers = LatencyReportRunner.LatencyWorkers(region, topOnly), downloadWorkers });
        latencyReports.Start(candidates, region, topOnly, downloadWorkers, CaptureMeasurementNode(current),
            node => current.ProbeLatency(node, default, manual: true, settings: settings),
            async (slot, node, token) => await NodeOptimizer.DownloadSpeed(await current.SelectReportProbe(slot, node, token), token),
            () => current == session && current.Active, CanRefreshActiveSubscription ? results =>
            {
                if (session == current && profileVersion == version && CanRefreshActiveSubscription)
                    ObserveNodeHealth(results);
            } : null, (samples, measured) =>
            {
                if (session != current || profileVersion != version) return;
                string reason = automaticAtStart ? ObserveManualPerformance(samples, measured, settings) : "manual_selection_kept";
                if (reason == "active_path_recheck") manualPathRound = roundId;
                LogNodeRound(roundId, "manual_report", measured, samples, reason, null);
            }, restoreCountdown);
        return Result(true, $"正在测试 {candidates.Length} 个节点。") with { Report = Report };
    }

    CommandResult CancelLatencyReport()
    {
        bool running = latencyReports.IsRunning;
        latencyReports.Cancel();
        return Result(true, running ? "已取消本轮测速。" : "当前没有进行中的测速。") with { Report = Report };
    }

    async Task<CommandResult> CheckRules(string? path)
    {
        await CoreSession.CheckRules(path);
        return Result(true, "分流规则已通过 Mihomo 校验。");
    }

    async Task<CommandResult> ConfigureIkerRules(string command, string input)
    {
        byte[] data;
        if (command is "check-iker-config-data" or "update-iker-config-data")
        {
            if (input.Length > (RoutingRules.SharedRulesMaxBytes + 2) / 3 * 4)
                throw new TunnelException("ikerRule 配置不能超过 256 KiB。");
            try { data = Convert.FromBase64String(input); }
            catch (FormatException) { throw new TunnelException("ikerRule 配置数据格式无效。"); }
        }
        else
        {
            await using var file = File.OpenRead(input);
            long length = file.Length;
            if (length > RoutingRules.SharedRulesMaxBytes)
                throw new TunnelException("ikerRule 配置不能超过 256 KiB。");
            data = new byte[(int)length];
            await file.ReadExactlyAsync(data);
            if (file.ReadByte() >= 0) throw new TunnelException("配置文件正在修改，请重试。");
        }

        int count = RoutingRules.ValidateSharedRules(data);
        await CoreSession.CheckRules(null, data);
        if (command is "check-iker-config" or "check-iker-config-data")
            return Result(true, $"ikerRule 配置已通过 Mihomo 校验，共 {count} 条规则。");

        RoutingRules.InstallSharedRules(data);
        return Result(true, session?.Active == true
            ? $"已保存 {count} 条 ikerRule 配置，下次连接时应用。"
            : $"已保存 {count} 条 ikerRule 配置。");
    }

    async Task<CommandResult> ExchangeRouteLogs(string command, string parameters)
    {
        var request = JsonSerializer.Deserialize<RuleLogExchangeRequest>(parameters, CommandProtocol.Json);
        if (request is null || string.IsNullOrWhiteSpace(request.Directory) || request.Days is < 1 or > 14)
            throw new TunnelException("请指定日志摘要目录和 1–14 天的时间范围。");

        if (command == "logs-export") session?.FlushTrafficAudit();
        var summary = await Task.Run(() => command == "logs-export"
            ? JsonSerializer.SerializeToElement(RouteLogExchange.Export(request.Directory, request.Days), CommandProtocol.Json)
            : JsonSerializer.SerializeToElement(RouteLogExchange.Merge(request.Directory, request.Days), CommandProtocol.Json));
        return Result(true, command == "logs-export" ? "本机日志摘要已导出。" : "日志摘要已合并。") with
        {
            LogSummary = summary
        };
    }

    CommandResult ListRules(string source)
    {
        try
        {
            var lines = RoutingRules.ReadForDisplay(routingMode, source, LoadedIkerRules).ToArray();
            return Result(true, $"共 {lines.Length} 行。") with { Rules = lines };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TunnelException)
        {
            return Result(false, ex is TunnelException ? ex.Message : "无法读取规则文件。");
        }
    }

    public void CheckCore()
    {
        ScheduleTick?.Invoke();
        if (Busy) return;
        if (session is { Active: false })
        {
            diagnostics.Write("core_exited", new { mode, routingMode, node = TunnelDiagnostics.Node(activeNode) });
            try { Stop(); Message = "内核已退出。"; }
            catch { Message = "内核已退出，无法恢复 Windows 代理设置。"; }
            Changed?.Invoke();
        }
        var now = DateTimeOffset.Now;
        if (manageProxy && session?.Active == true) systemProxy?.CheckBinding(explicitConnect: false);
        bool refreshDue = nextSubscriptionRefresh is { } refresh && now >= refresh;
        if (!refreshDue && Subscription.Length != 0 && now >= nextQuotaCheck) _ = RefreshQuota();
        if (routingMode != "direct" && session is { Active: true } current && activeNode is { } currentNode)
        {
            if (currentNode == CoreSession.Automatic && !readingMember && now >= nextMemberRead)
                _ = ReadAutomaticMember(current);
            if (!latencyReports.IsRunning && nodeProbe is null)
            {
                var due = schedule.Due(now);
                if (selectedNode == CoreSession.Automatic && currentNode != CoreSession.Blocked && now >= nextPathCheck &&
                    (manualPathRound.HasValue || due is null))
                {
                    if (!manualPathRound.HasValue && State.ActiveNode is { } actual && current.HasRecentTransfer(actual, now))
                        nextPathCheck = now + ActivePathCheckInterval;
                    else
                    {
                        _ = OptimizeNodes(current, currentNode, NodeCheckKind.Path);
                        return;
                    }
                }
                if (due is { } kind) { _ = OptimizeNodes(current, currentNode, kind); return; }
            }
        }
        if (nodeProbe is not null || latencyReports.IsRunning) return;
        if (CanRefreshActiveSubscription && !awaitingSubscriptionRecovery && session is { Active: true } &&
            failures.Pending && failures.TryBegin(now))
            _ = RefreshAfterNodeFailure();
        else if (refreshDue && pendingQuota is not { IsCompleted: false })
            _ = RefreshDailySubscription(now);
    }

    async Task ReadAutomaticMember(CoreSession current)
    {
        readingMember = true;
        nextMemberRead = DateTimeOffset.Now.AddSeconds(10);
        string? result = null;
        try { result = await current.AutomaticMember(CancellationToken.None); }
        catch (Exception) { }
        finally { readingMember = false; }
        if (session != current || activeNode != CoreSession.Automatic || automaticMember == result) return;
        diagnostics.Write("automatic_member_changed", new { previous = TunnelDiagnostics.Node(automaticMember),
            current = TunnelDiagnostics.Node(result), region = optimizer.Region });
        automaticMember = result;
        Changed?.Invoke();
    }

    async Task MonitorTraffic(CoreSession current)
    {
        using var stop = new CancellationTokenSource();
        trafficReader = stop;
        try
        {
            while (!stop.IsCancellationRequested && session == current)
            {
                try
                {
                    await current.ReadTraffic((down, up) =>
                    {
                        if (session != current || stop.IsCancellationRequested) return;
                        DownloadBytesPerSecond = down;
                        UploadBytesPerSecond = up;
                        TrafficChanged?.Invoke();
                    }, stop.Token);
                }
                catch (Exception) when (!stop.IsCancellationRequested)
                {
                    if (session != current) return;
                    DownloadBytesPerSecond = UploadBytesPerSecond = null;
                    TrafficChanged?.Invoke();
                    await Task.Delay(3000, stop.Token);
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        finally { if (trafficReader == stop) trafficReader = null; }
    }

    async Task<CommandResult> SetRegion(string region)
    {
        if (optimizer.Region != region)
        {
            string previous = optimizer.Region;
            string? previousNode = State.ActiveNode;
            if (selectedNode == CoreSession.Automatic || Report is { Status: "running", TopOnly: true })
                latencyReports.Cancel("自动选择地区已更改，测速已取消。");
            CancelNodeProbe();
            if (selectedNode == CoreSession.Automatic && session is { Active: true } current)
            {
                try
                {
                    // Stop new proxy requests and retire streams opened under the previous selection.
                    await current.BlockTunnelConnections();
                    optimizer.SetRegion(region);
                    var actual = optimizer.InitialNode(nodes, DateTimeOffset.Now);
                    if (actual != CoreSession.Blocked) await current.Select(actual);
                    activeNode = actual;
                    automaticMember = null;
                }
                catch
                {
                    Stop();
                    throw new TunnelException("无法应用自动选区，已断开连接。");
                }
            }
            else optimizer.SetRegion(region);
            nextSubscriptionRecovery = DateTimeOffset.MinValue;
            awaitingSubscriptionRecovery = false;
            nodeQuality = [];
            lastNodeCheck = null;
            schedule.RecheckAt(DateTimeOffset.Now);
            diagnostics.Write("region_changed", new { previous, current = region, previousNode = TunnelDiagnostics.Node(previousNode),
                currentNode = TunnelDiagnostics.Node(State.ActiveNode), selection = TunnelDiagnostics.Node(selectedNode) });
        }
        return Result(true, activeNode == CoreSession.Blocked && routingMode != "direct" ? RegionUnavailable()
            : $"自动选择地区 · {NodeOptimizer.RegionName(region)}");
    }

    async Task OptimizeNodes(CoreSession current, string currentNode, NodeCheckKind kind)
    {
        bool checkActivePath = kind == NodeCheckKind.Path;
        using var pending = new CancellationTokenSource();
        nodeProbe = pending;
        var roundId = Guid.NewGuid();
        Guid? promptedBy = checkActivePath ? manualPathRound : null;
        if (checkActivePath) manualPathRound = null;
        string trigger = kind switch
        {
            NodeCheckKind.Top => "scheduled_top3",
            NodeCheckKind.Full => "scheduled_full",
            NodeCheckKind.Path => promptedBy.HasValue ? "manual_report_recheck" : "active_path_check",
            _ => "recovery_recheck"
        };
        try
        {
            bool automatic = selectedNode == CoreSession.Automatic;
            bool confirm = CanRefreshActiveSubscription;
            int version = profileVersion;
            var settings = NodeCheckSettings.Load();
            nextPathCheck = DateTimeOffset.Now + ActivePathCheckInterval;
            string? measuredMember = await CaptureMeasurementNode(current);
            if (checkActivePath)
            {
                if (measuredMember is null) return;
                var first = await NodeOptimizer.ProbeTransfer(current, measuredMember, pending.Token);
                if (!first.Passed || promptedBy.HasValue)
                    LogPathProbe(roundId, promptedBy, trigger, measuredMember, 1, first, "active_node");
                if (first.Passed) return;
                var listenerProbe = LogTrafficProxyProbe(current, roundId, promptedBy, trigger, measuredMember,
                    "traffic_proxy_before_switch", pending.Token);
                TransferProbe second;
                try
                {
                    await Task.Delay(500, pending.Token);
                    second = await NodeOptimizer.ProbeTransfer(current, measuredMember, pending.Token);
                }
                finally { await listenerProbe; }
                LogPathProbe(roundId, promptedBy, trigger, measuredMember, 2, second, "active_node");
                if (second.Passed) return;
                nextPathCheck = DateTimeOffset.Now.AddMinutes(1);

                if (!StillChecking(current, currentNode, measuredMember) || version != profileVersion || Busy) return;
                runningNodeCheck = kind;
                var knownReachable = nodes.Where(name => name != measuredMember &&
                    NodeResults.GetValueOrDefault(name)?.LatencyMs is > 0).ToArray();
                var shortlist = optimizer.TopCandidates(knownReachable, NodeResults, active: null);
                var quickReplacement = await VerifyReplacement(current, roundId, promptedBy, trigger,
                    shortlist, "cached_replacement_node", pending.Token);
                pending.Token.ThrowIfCancellationRequested();
                if (!StillChecking(current, currentNode, measuredMember) || version != profileVersion || Busy) return;

                diagnostics.Write("node_recovery_shortlist", new { roundId, trigger, candidateCount = shortlist.Length,
                    proposed = TunnelDiagnostics.Node(quickReplacement),
                    outcome = quickReplacement is not null ? "verified" : "fall_back_to_full_check" });
                if (quickReplacement is not null && await ApplySwitch(quickReplacement, "active_transfer_failed", DateTimeOffset.Now))
                    return;
            }
            pending.Token.ThrowIfCancellationRequested();
            runningNodeCheck = kind;
            string[] candidates = kind switch
            {
                NodeCheckKind.Top => optimizer.TopCandidates(nodes, NodeResults, measuredMember),
                NodeCheckKind.Full => nodes,
                _ => automatic ? nodes : [currentNode]
            };
            var samples = await optimizer.Measure(current, candidates, measuredMember, pending.Token,
                restrictRegion: kind == NodeCheckKind.Full || (automatic && (kind is NodeCheckKind.Recovery or NodeCheckKind.Path)),
                confirmFailures: confirm, settings: settings, measureAllSpeeds: kind == NodeCheckKind.Top,
                latencyWorkers: kind == NodeCheckKind.Full ? LatencyReportRunner.LatencyWorkers(optimizer.Region) : 4);
            if (pending.IsCancellationRequested || session != current || !current.Active || activeNode != currentNode)
                return;
            if (checkActivePath && !StillChecking(current, currentNode, measuredMember)) return;
            if (Busy)
            {
                schedule.Retry(kind, DateTimeOffset.Now.AddMinutes(1));
                LogNodeRound(roundId, trigger, measuredMember, samples, "deferred_busy", null);
                return;
            }

            var now = DateTimeOffset.Now;
            schedule.Complete(kind, now);
            bool sameSubscription = confirm && version == profileVersion;
            if (sameSubscription)
                ObserveNodeHealth(samples.Select(s => (s.Name, s.LatencyMs.HasValue, !s.LatencyMs.HasValue)).ToArray());
            nodeQuality = samples;
            lastNodeCheck = now;
            latencyReports.RecordAutomatic(samples, now);
            Changed?.Invoke();
            if (!automatic)
            {
                LogNodeRound(roundId, trigger, measuredMember, samples, "manual_selection_kept", null);
                return;
            }
            var pool = samples.Where(sample => optimizer.Matches(sample.Name)).ToArray();
            bool noReachableNodes = pool.All(sample => sample.LatencyMs is null);
            if (kind == NodeCheckKind.Top && noReachableNodes)
            {
                schedule.RecheckAt(now);
                LogNodeRound(roundId, trigger, measuredMember, samples, "confirm_full_region", null);
                return;
            }
            noReachableNodes &= sameSubscription;
            bool outageConfirmed = optimizer.ConfirmPoolOutage(noReachableNodes,
                currentNode == CoreSession.Blocked || samples.Length == 0);
            if (outageConfirmed && await TryRecoverSubscription(current, now, roundId))
            {
                LogNodeRound(roundId, trigger, measuredMember, samples, "subscription_recovery", null);
                return;
            }

            var decision = optimizer.Evaluate(pool, currentNode, now, settings, checkActivePath ? measuredMember : null);
            if (checkActivePath && measuredMember is not null)
            {
                var rankedReplacements = pool.Where(sample => sample.Name != measuredMember)
                    .OrderByDescending(sample => sample.Name == decision.SwitchTo)
                    .ThenByDescending(sample => sample.DownloadMbps is > 0)
                    .ThenBy(sample => sample.LatencyMs ?? int.MaxValue)
                    .Take(MaxRecoveryProbes).Select(sample => sample.Name);
                var replacement = await VerifyReplacement(current, roundId, promptedBy, trigger,
                    rankedReplacements, "replacement_node", pending.Token);
                pending.Token.ThrowIfCancellationRequested();
                if (!StillChecking(current, currentNode, measuredMember) || version != profileVersion || Busy)
                {
                    LogNodeRound(roundId, trigger, measuredMember, samples, "recovery_state_changed", null);
                    return;
                }
                decision = replacement is not null ? new(replacement, Reason: "active_transfer_failed")
                    : new(null, SubscriptionRecoveryInterval, "no_verified_replacement");
            }
            if ((noReachableNodes ? SubscriptionRecoveryInterval : decision.RecheckAfter) is { } retry)
                schedule.RecheckAt(DateTimeOffset.Now + retry);
            LogNodeRound(roundId, trigger, measuredMember, samples, decision.Reason, decision.SwitchTo);
            if (decision.SwitchTo is { } node)
                await ApplySwitch(node, decision.Reason, now);

            async Task<bool> ApplySwitch(string replacement, string reason, DateTimeOffset switchedAt)
            {
                var switched = await Run("正在应用自动选节点结果…", async () =>
                {
                    if (replacement == CoreSession.Blocked) await current.BlockTunnelConnections();
                    else await current.Select(replacement, pending.Token);
                    activeNode = replacement;
                    optimizer.Switched(replacement, switchedAt);
                    return Result(true, replacement == CoreSession.Blocked ? RegionUnavailable()
                        : replacement == CoreSession.Automatic ? "暂时使用自动后备节点。" : $"自动选择 · {replacement}");
                }, "暂时无法应用自动选节点结果。");
                diagnostics.Write("node_switch", new { roundId, trigger, reason,
                    outcome = switched.Ok ? "applied" : "failed", previous = TunnelDiagnostics.Node(measuredMember ?? currentNode),
                    requested = TunnelDiagnostics.Node(replacement), current = TunnelDiagnostics.Node(activeNode), region = optimizer.Region });
                if (!switched.Ok) return false;
                if (awaitingSubscriptionRecovery && replacement is not (CoreSession.Blocked or CoreSession.Automatic))
                {
                    awaitingSubscriptionRecovery = false;
                    RecordSubscriptionEvent("已使用新订阅中的可用节点恢复代理");
                }
                else if (checkActivePath && replacement != measuredMember)
                    RecordSubscriptionEvent($"当前节点连续传输失败 · 已切换到 {TunnelDiagnostics.Node(replacement)}");
                if (checkActivePath)
                {
                    nextPathCheck = DateTimeOffset.Now + ActivePathCheckInterval;
                    await LogTrafficProxyProbe(current, roundId, promptedBy, trigger, replacement,
                        "traffic_proxy_after_switch", pending.Token);
                }
                return true;
            }
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!pending.IsCancellationRequested)
            {
                schedule.Retry(kind, DateTimeOffset.Now.AddMinutes(3));
                diagnostics.Write("node_check_failed", new { roundId, trigger, errorType = ex.GetType().Name });
            }
        }
        finally
        {
            if (nodeProbe == pending)
            {
                nodeProbe = null;
                runningNodeCheck = null;
            }
        }
    }

    bool StillChecking(CoreSession current, string selection, string? member) =>
        session == current && current.Active && activeNode == selection && routingMode != "direct" &&
        selectedNode == CoreSession.Automatic && State.ActiveNode == member;

    async Task<string?> VerifyReplacement(CoreSession current, Guid roundId, Guid? promptedBy, string trigger,
        IEnumerable<string> candidates, string path, CancellationToken token)
    {
        // The same transfer that failed on the active node must work on the replacement.
        int attempt = 0;
        foreach (var node in candidates)
        {
            token.ThrowIfCancellationRequested();
            var result = await NodeOptimizer.ProbeTransfer(current, node, token);
            LogPathProbe(roundId, promptedBy, trigger, node, ++attempt, result, path);
            if (result.Passed) return node;
        }
        return null;
    }

    async Task LogTrafficProxyProbe(CoreSession current, Guid roundId, Guid? promptedBy, string trigger,
        string node, string path, CancellationToken token)
    {
        var proxy = new WebProxy($"http://127.0.0.1:{current.ProxyPort}");
        var result = await NodeOptimizer.ProbeProxyTransfer(proxy, token);
        LogPathProbe(roundId, promptedBy, trigger, node, 1, result, path, current.ProxyPort);
    }

    void CancelNodeProbe()
    {
        manualPathRound = null;
        var previous = nodeProbe;
        nodeProbe = null;
        runningNodeCheck = null;
        previous?.Cancel();
    }

    async Task<bool> TryRecoverSubscription(CoreSession current, DateTimeOffset now, Guid roundId)
    {
        if (now < nextSubscriptionRecovery) return false;
        bool download = !File.Exists(CoreSession.PendingProvider);
        if (download && !failures.TryBegin(now, poolUnavailable: true)) return false;

        nextSubscriptionRecovery = now + SubscriptionRecoveryInterval;
        bool downloaded = false;
        try
        {
            var result = await Run("当前选区无可用节点，正在尝试恢复代理…", async () =>
            {
                if (download) downloaded = (await ImportSubscription(Subscription)).Ok;

                // Keep the traffic selector on REJECT while both provider lists change.
                await current.Select(CoreSession.Blocked);
                activeNode = CoreSession.Blocked;
                automaticMember = null;
                try { nodes = await current.ApplyPendingProvider(); }
                catch (ProviderReloadException)
                {
                    nodes = [];
                    nodeQuality = [];
                    lastNodeCheck = null;
                    throw;
                }

                optimizer.Reset();
                nodeQuality = [];
                lastNodeCheck = null;
                awaitingSubscriptionRecovery = true;
                schedule.RecheckAt(DateTimeOffset.Now);
                return Result(true, "已在线加载新订阅，将重新检测当前选区");
            }, "在线恢复失败，将继续检测当前选区");
            if (!result.Ok) schedule.RecheckAt(DateTimeOffset.Now + SubscriptionRecoveryInterval);
            diagnostics.Write("subscription_recovery", new { roundId, region = optimizer.Region, downloaded,
                outcome = result.Ok ? "applied" : "failed", nodes = nodes.Length, proxyPaused = activeNode == CoreSession.Blocked });
            RecordSubscriptionEvent($"当前选区无可用节点 · {result.Message}");
            return result.Ok || activeNode == CoreSession.Blocked;
        }
        finally { if (download) failures.Finish(downloaded); }
    }

    void ObserveNodeHealth(IReadOnlyList<(string Name, bool Healthy, bool ConfirmedByRetry)> results)
    {
        if (!CanRefreshActiveSubscription) return;
        foreach (var sample in results)
        {
            var observation = failures.Observe(sample.Name, sample.Healthy);
            if (sample.ConfirmedByRetry && observation == NodeFailureObservation.Retest)
                failures.Observe(sample.Name, false);
        }
    }

    string ObserveManualPerformance(NodeMeasurement[] samples, string? activeAtStart, NodeCheckSettings settings)
    {
        if (selectedNode != CoreSession.Automatic || routingMode == "direct" || activeAtStart is null ||
            (activeNode == CoreSession.Automatic ? automaticMember : activeNode) != activeAtStart) return "selection_changed";
        var now = DateTimeOffset.Now;
        if (samples.Any(sample => sample.Name == activeAtStart &&
                (sample.LatencyMs is null || sample.SpeedStatus is "failed" or "timeout")) &&
            samples.Any(sample => sample.Name != activeAtStart && optimizer.Matches(sample.Name) && sample.DownloadMbps is > 0))
        {
            nextPathCheck = now;
            return "active_path_recheck";
        }
        if (optimizer.ObserveManualRound(samples, activeAtStart, now, settings))
        {
            var check = now.AddMinutes(3);
            schedule.RecheckAt(check);
            Message = "当前节点延迟和速度均明显落后，已安排提前复测。";
            Changed?.Invoke();
            return "confirm_performance_drop";
        }
        return "keep_current";
    }

    void LogPathProbe(Guid roundId, Guid? promptedBy, string trigger, string node, int attempt, TransferProbe result,
        string path, int? proxyPort = null) =>
        diagnostics.Write("path_probe", new { roundId, promptedBy, trigger, node = TunnelDiagnostics.Node(node),
            region = optimizer.Region, routingMode, path, proxyPort, host = NodeOptimizer.TransferProbeHost, attempt,
            result.Passed, result.Failure, result.HttpStatus, result.ElapsedMs, socketError = result.SocketError?.ToString() });

    void LogNodeRound(Guid roundId, string trigger, string? active, NodeMeasurement[] samples, string reason, string? proposed) =>
        diagnostics.Write("node_check", new { roundId, trigger, region = optimizer.Region, routingMode,
            active = TunnelDiagnostics.Node(active), decision = reason, proposed = TunnelDiagnostics.Node(proposed),
            samples = samples.Select(sample => new { node = TunnelDiagnostics.Node(sample.Name),
                sample.LatencyMs, sample.DownloadMbps, sample.SpeedStatus }) });

    async Task RefreshAfterNodeFailure()
    {
        bool downloaded = false;
        try
        {
            var result = await Run("已确认有节点失效，正在更新订阅…", () => ImportSubscription(Subscription), "节点失效后自动更新订阅失败。");
            downloaded = result.Ok;
            diagnostics.Write("subscription_refresh", new { trigger = "node_failure", outcome = result.Ok ? "saved_pending" : "failed",
                nodes = result.ImportedNodes });
            RecordSubscriptionEvent("发现失效节点 · " +
                (result.Ok ? "新订阅已保存，当前连接继续使用已加载节点" : "更新失败，冷却后自动重试"));
        }
        finally { failures.Finish(downloaded); }
    }

    async Task RefreshDailySubscription(DateTimeOffset now)
    {
        nextSubscriptionRefresh = now + NodeCheckSchedule.RefreshInterval;
        var result = await Run("正在每日更新订阅…", () =>
        {
            ProfileDetails.RecordScheduledRefresh(Subscription, now);
            return ImportSubscription(Subscription);
        }, "每日订阅更新失败。");
        diagnostics.Write("subscription_refresh", new { trigger = "daily", outcome = result.Ok ? "saved" : "failed",
            pending = result.Ok && session?.Active == true, nodes = result.ImportedNodes });
        RecordSubscriptionEvent($"每日订阅更新 · {result.Message}");
    }

    void RecordSubscriptionEvent(string text)
    {
        var now = DateTimeOffset.Now;
        healthUpdateNotice = $"{now:MM-dd HH:mm}  {text}";
        Message = healthUpdateNotice;
        Changed?.Invoke();
        try
        {
            Directory.CreateDirectory(RoutingLog.DirectoryPath);
            File.AppendAllText(Path.Combine(RoutingLog.DirectoryPath, $"subscription-updates-{now:yyyy-MM}.log"),
                healthUpdateNotice + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal string CheckScheduleText()
    {
        if (session?.Active != true) return "连接后开始自动测速";
        if (routingMode == "direct") return "直连期间暂停自动测速";
        if (runningNodeCheck is { } kind) return kind switch
        {
            NodeCheckKind.Top => "正在测试前 3 节点",
            NodeCheckKind.Full => "正在全量测速",
            _ => "正在复测节点"
        };
        var now = DateTimeOffset.Now;
        if (schedule.NextCheck <= now) return latencyReports.IsRunning ? "手动测试结束后自动测速" : "即将自动测速";
        string plan = $"前 3 节点 {Remaining(schedule.NextTop, now)}  ·  全量测速 {Remaining(schedule.NextFull, now)}";
        return schedule.NextRecovery == schedule.NextCheck
            ? $"{plan}  ·  提前复测 {Remaining(schedule.NextCheck, now)}" : plan;
    }

    static string Remaining(DateTimeOffset next, DateTimeOffset now)
    {
        int seconds = (int)Math.Max(0, Math.Ceiling((next - now).TotalSeconds));
        return $"{seconds / 60:D2}:{seconds % 60:D2}";
    }

    void Stop()
    {
        latencyReports.Cancel("连接已断开，测速已取消。");
        CancelNodeProbe();
        trafficReader?.Cancel();
        trafficReader = null;
        DownloadBytesPerSecond = UploadBytesPerSecond = null;
        automaticMember = null;
        nextMemberRead = DateTimeOffset.MinValue;
        nextSubscriptionRecovery = DateTimeOffset.MinValue;
        awaitingSubscriptionRecovery = false;
        try
        {
            if (manageProxy)
            {
                if (systemProxy is null) SystemProxy.Recover();
                else systemProxy.Dispose();
            }
        }
        finally
        {
            var previous = session;
            systemProxy = null;
            session = null;
            activeSubscription = null;
            mode = selectedNode = activeNode = null;
            nodes = [];
            nodeQuality = [];
            lastNodeCheck = null;
            previous?.Dispose();
            ReadReportProfile();
        }
    }

    public void Dispose() => Stop();

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
