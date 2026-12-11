package net.personaltunnel.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.net.VpnService;
import android.os.ParcelFileDescriptor;
import android.os.SystemClock;
import java.io.File;
import java.io.IOException;
import java.time.LocalTime;
import java.time.format.DateTimeFormatter;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CompletionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;
import java.util.function.Consumer;
import org.json.JSONObject;

public final class TunnelService extends VpnService {
    static final String START = "start", STOP = "stop", SWITCH = "switch", DELAY = "delay";
    static final String MEASURE_ALL = "measure-all", ROUTING = "routing", CLEAR_EVENTS = "clear-events";
    private static final String CHANNEL = "tunnel";
    private static final long AUTO_INTERVAL = TimeUnit.MINUTES.toMillis(10);
    private static final long PATH_INTERVAL = TimeUnit.MINUTES.toMillis(1);
    private static final long PATH_RETRY = TimeUnit.SECONDS.toMillis(5);
    private static final long PATH_RECOVERY_INTERVAL = TimeUnit.MINUTES.toMillis(3);
    static final String PROXY_UNAVAILABLE = "VPN 已建立 · 代理出口不可用";
    private static final int MAX_EVENTS = 100;
    private static final DateTimeFormatter TIME = DateTimeFormatter.ofPattern("HH:mm:ss");
    static volatile Status status = new Status("已断开", false, false, Collections.emptyList(), "");
    private static volatile TunnelService activeService;

    static Core diagnosticCore() {
        var service = activeService;
        return service == null || !status.connected ? null : service.core;
    }

    static NodeLatencyCheck.Report probeProgress() {
        var service = activeService;
        return service == null ? null : service.checking;
    }

    static Profile.Update installSubscription(Context context, File staged, List<String> refreshed) throws Exception {
        var result = new CompletableFuture<Profile.Update>();
        synchronized (Profile.class) {
            var service = activeService;
            if (service == null) return installDisconnected(context, staged, refreshed);
            try {
                service.worker.execute(() -> {
                    try { result.complete(service.refreshSubscription(staged, refreshed)); }
                    catch (Exception | LinkageError error) { result.completeExceptionally(error); }
                });
            } catch (RejectedExecutionException stopped) {
                // A new connection will pick up the validated file after the old service has closed.
                var previous = status.nodes.isEmpty() ? Profile.rememberedNodes(context, Profile.latestFile(context)) : status.nodes;
                return Profile.stage(context, staged, refreshed, previous);
            }
        }
        try { return result.join(); }
        catch (CompletionException failed) {
            if (failed.getCause() instanceof Exception) throw (Exception) failed.getCause();
            if (failed.getCause() instanceof LinkageError) throw (LinkageError) failed.getCause();
            throw failed;
        }
    }

    private static Profile.Update installDisconnected(Context context, File staged, List<String> refreshed) throws Exception {
        var previous = Profile.rememberedNodes(context, Profile.latestFile(context));
        return Profile.install(context, staged, refreshed, previous, null, "", "");
    }

    private final ScheduledExecutorService worker = Executors.newSingleThreadScheduledExecutor();
    private final ExecutorService tests = Executors.newFixedThreadPool(NodeLatencyCheck.PARALLEL);
    private final ExecutorService measurements = Executors.newSingleThreadExecutor();
    private final ExecutorService telemetry = Executors.newFixedThreadPool(2);
    private final ArrayDeque<String> events = new ArrayDeque<>();
    private final Map<String, Integer> delays = new LinkedHashMap<>();
    private final Map<String, NodeLatencyCheck.Download> downloads = new LinkedHashMap<>();
    private volatile boolean stopping;
    private boolean starting;
    private volatile Core core;
    private ParcelFileDescriptor tun;
    private volatile String routingMode = AndroidRules.LOCAL;
    private List<String> nodes = Collections.emptyList();
    private String message = "已断开", selected = "", actual = "", automaticMember = "";
    private boolean connecting, measuring;
    private volatile long upload = -1, download = -1;
    private long connectedAt;
    private String lastNotification = "";
    private PendingIntent openApp, stopAction;
    private long nextAutoCheck;
    private long nextPathCheck, nextPathRecovery;
    private int failedPathChecks;
    private volatile int pathVersion;
    private boolean checkingPath, proxyUnavailable;
    private volatile int measurement;
    private volatile NodeLatencyCheck.Report checking;

    static final class Status {
        final String message, selection, activeNode, routingMode;
        final boolean connecting, connected, measuring, proxyUnavailable;
        final long uploadBytesPerSecond, downloadBytesPerSecond;
        final List<String> nodes, events;
        final Map<String, Integer> latencies;
        final Map<String, NodeLatencyCheck.Download> downloads;

        Status(String message, boolean connecting, boolean connected, List<String> nodes, String selection) {
            this(message, connecting, connected, nodes, selection, "", AndroidRules.LOCAL, -1, -1,
                Collections.emptyMap(), Collections.emptyMap(), false, false, Collections.emptyList());
        }

        Status(String message, boolean connecting, boolean connected, List<String> nodes, String selection,
               String activeNode, String routingMode, long uploadBytesPerSecond, long downloadBytesPerSecond,
               Map<String, Integer> latencies, Map<String, NodeLatencyCheck.Download> downloads,
               boolean measuring, boolean proxyUnavailable, List<String> events) {
            this.message = message;
            this.connecting = connecting;
            this.connected = connected;
            this.nodes = nodes;
            this.selection = selection;
            this.activeNode = activeNode;
            this.routingMode = routingMode;
            this.uploadBytesPerSecond = uploadBytesPerSecond;
            this.downloadBytesPerSecond = downloadBytesPerSecond;
            this.latencies = latencies;
            this.downloads = downloads;
            this.measuring = measuring;
            this.proxyUnavailable = proxyUnavailable;
            this.events = events;
        }
    }

    @Override public void onCreate() {
        super.onCreate();
        synchronized (Profile.class) { activeService = this; }
        routingMode = AndroidRules.mode(this);
        events.addAll(status.events);
        openApp = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        stopAction = PendingIntent.getService(this, 1, new Intent(this, TunnelService.class).setAction(STOP), PendingIntent.FLAG_IMMUTABLE);
        var channel = new NotificationChannel(CHANNEL, "VPN 连接", NotificationManager.IMPORTANCE_LOW);
        getSystemService(NotificationManager.class).createNotificationChannel(channel);
        worker.scheduleWithFixedDelay(this::poll, 1, 1, TimeUnit.SECONDS);
    }

    @Override public int onStartCommand(Intent intent, int flags, int id) {
        if (intent == null) {
            stopSelf();
            return START_NOT_STICKY;
        }
        String action = intent.getAction();
        if (START.equals(action) && !starting) {
            starting = true;
            startForeground(1, notification("正在连接", 0));
            run(this::connect);
        } else if (STOP.equals(action)) {
            stopping = true;
            run(() -> finish("已断开"));
        } else if (SWITCH.equals(action)) {
            run(() -> select(intent.getStringExtra("node")));
        } else if (ROUTING.equals(action)) {
            run(() -> setMode(intent.getStringExtra("mode")));
        } else if (DELAY.equals(action)) {
            run(this::measureCurrent);
        } else if (MEASURE_ALL.equals(action)) {
            run(() -> startMeasurements(nodes, false, true));
        } else if (CLEAR_EVENTS.equals(action)) {
            run(() -> {
                synchronized (events) { events.clear(); }
                publish();
                if (!connecting && core == null) stopSelf();
            });
        }
        return START_NOT_STICKY;
    }

    private void run(Runnable action) {
        try { worker.execute(action); }
        catch (RejectedExecutionException ignored) { }
    }

    private void connect() {
        if (core != null || stopping) return;
        connecting = true;
        message = "正在连接…";
        recordAction(message);
        publish();
        try {
            Profile.activatePending(this);
            var profile = Profile.file(this);
            routingMode = AndroidRules.mode(this);
            String choice = getSharedPreferences("selection", MODE_PRIVATE).getString("node", Core.AUTOMATIC);
            boolean direct = AndroidRules.DIRECT.equals(routingMode);
            String previous = Core.AUTOMATIC.equals(choice) && !direct ? NodeLatencyCheck.previous(this, profile) : "";
            if (Core.AUTOMATIC.equals(choice) && !direct)
                automaticMember = previous.isEmpty() ? measureInitial(profile) : previous;
            if (stopping) {
                finish("已断开");
                return;
            }
            var network = VpnSettings.network(this);
            var builder = new Builder().setSession(MainActivity.NAME);
            VpnSettings.configure(builder, network);
            try { AppRouting.apply(this, builder); }
            catch (IOException routingError) {
                finish(routingError.getMessage());
                return;
            }
            tun = builder.establish();
            if (tun == null) throw new IOException("VPN permission unavailable");
            core = new Core(this, profile, tun, network);
            nodes = Collections.unmodifiableList(new ArrayList<>(core.nodes()));
            Profile.rememberNodes(this, profile, nodes);
            selected = nodes.contains(choice) ? choice : Core.AUTOMATIC;
            if (Core.AUTOMATIC.equals(selected)) {
                if (!direct && (automaticMember.isEmpty() || !nodes.contains(automaticMember))) {
                    automaticMember = measureInitial(profile);
                    previous = "";
                }
                if (!automaticMember.isEmpty()) core.select(automaticMember);
            } else core.select(selected);
            if (stopping) {
                finish("已断开");
                return;
            }
            core.setRoutingMode(routingMode);
            connecting = false;
            nextAutoCheck = previous.isEmpty() ? SystemClock.elapsedRealtime() + AUTO_INTERVAL : SystemClock.elapsedRealtime();
            connectedAt = System.currentTimeMillis();
            updateMember();
            message = "已连接 · Android VPN";
            recordAction(message);
            publish();
            startTelemetry(core);
        } catch (Exception | LinkageError e) {
            finish(stopping ? "已断开" : "连接失败 · " + MainActivity.safeOperationDetail(e));
        }
    }

    private String measureInitial(java.io.File profile) throws Exception {
        checking = NodeLatencyCheck.Report.loading();
        message = "正在直连测试节点，选出可用节点后启动代理。";
        publish();
        try {
            var report = NodeLatencyCheck.measure(this, profile, null, tests, () -> !stopping, current -> checking = current);
            if (stopping) throw new InterruptedException();
            delays.clear();
            delays.putAll(report.latencies);
            String node = NodeLatencyCheck.preferred(report.latencies, "");
            if (node.isEmpty()) throw new IOException("没有测到可用节点。");
            NodeLatencyCheck.remember(this, profile, node);
            return node;
        } finally {
            checking = null;
        }
    }

    private void poll() {
        if (core == null || stopping) return;
        if (!core.alive()) {
            finish("Mihomo 内核已退出。");
            return;
        }
        checkPath();
        if (!measuring && Core.AUTOMATIC.equals(selected) && !AndroidRules.DIRECT.equals(routingMode) &&
            SystemClock.elapsedRealtime() >= nextAutoCheck) startMeasurements(nodes, false, false);
        publish();
    }

    private void updateMember() {
        String member = core == null || AndroidRules.DIRECT.equals(routingMode) ? "" :
            Core.AUTOMATIC.equals(selected) ? automaticMember : selected;
        if (!member.equals(actual)) {
            actual = member;
            resetPathCheck();
        }
        if (AndroidRules.DIRECT.equals(routingMode)) proxyUnavailable = false;
    }

    private void resetPathCheck() {
        pathVersion++;
        failedPathChecks = 0;
        nextPathCheck = 0;
        nextPathRecovery = 0;
    }

    private boolean activePath(Core session, int version) {
        return core == session && pathVersion == version && !stopping;
    }

    private void checkPath() {
        long now = SystemClock.elapsedRealtime();
        if (connecting || measuring || checkingPath || actual.isEmpty() || now < nextPathCheck) return;
        Core session = core;
        int version = pathVersion;
        String node = actual;
        queuePathCheck(() -> {
            boolean available = activePath(session, version) && session.pathAvailable(node);
            run(() -> finishPathCheck(session, version, available));
        });
    }

    private void queuePathCheck(Runnable task) {
        checkingPath = true;
        try { measurements.execute(task); }
        catch (RejectedExecutionException stopped) { checkingPath = false; }
    }

    private void finishPathCheck(Core session, int version, boolean available) {
        checkingPath = false;
        if (!activePath(session, version)) return;
        long now = SystemClock.elapsedRealtime();
        nextPathCheck = now + PATH_INTERVAL;
        if (available) {
            failedPathChecks = 0;
            if (proxyUnavailable) {
                proxyUnavailable = false;
                recordAction("代理出口已恢复。");
                publish();
            }
            return;
        }
        if (failedPathChecks < 2) failedPathChecks++;
        if (failedPathChecks < 2) {
            nextPathCheck = now + PATH_RETRY;
            return;
        }
        if (!proxyUnavailable) {
            proxyUnavailable = true;
            recordAction(PROXY_UNAVAILABLE + "（两个 HTTPS 探测地址均未通过）。");
            publish();
        }
        if (!measuring && Core.AUTOMATIC.equals(selected) && now >= nextPathRecovery) {
            nextPathRecovery = now + PATH_RECOVERY_INTERVAL;
            checkAlternatives(session, version);
        }
    }

    private void checkAlternatives(Core session, int version) {
        var alternatives = new ArrayList<>(nodes);
        alternatives.remove(Core.AUTOMATIC);
        alternatives.remove(actual);
        alternatives.sort(Comparator.comparingInt(node -> {
            int delay = delays.getOrDefault(node, -1);
            return delay > 0 ? delay : Integer.MAX_VALUE;
        }));
        var shortlist = alternatives.subList(0, Math.min(alternatives.size(), 3));
        if (shortlist.isEmpty()) return;
        queuePathCheck(() -> {
            String replacement = "";
            for (String node : shortlist) {
                if (!activePath(session, version)) break;
                if (session.pathAvailable(node)) {
                    replacement = node;
                    break;
                }
            }
            String verified = replacement;
            run(() -> finishPathRecovery(session, version, verified));
        });
    }

    private void finishPathRecovery(Core session, int version, String node) {
        checkingPath = false;
        if (!activePath(session, version) || !Core.AUTOMATIC.equals(selected)) return;
        if (node.isEmpty()) {
            recordAction("代理出口复测失败，已保留当前节点和分流策略。");
            return;
        }
        try {
            session.select(node);
            automaticMember = node;
            updateMember();
            proxyUnavailable = false;
            nextPathCheck = SystemClock.elapsedRealtime() + PATH_INTERVAL;
            nextAutoCheck = SystemClock.elapsedRealtime() + AUTO_INTERVAL;
            NodeLatencyCheck.remember(this, Profile.file(this), node);
            recordAction("已切换到验证通过的节点，代理出口已恢复。");
            publish();
        } catch (Exception error) {
            recordAction("代理节点已通过验证，但切换失败。");
        }
    }

    private Profile.Update refreshSubscription(File staged, List<String> refreshed) throws Exception {
        Core session = core;
        if (session == null) return installDisconnected(this, staged, refreshed);

        String oldMember = Core.AUTOMATIC.equals(selected) ? automaticMember : selected;
        String nextSelection = refreshed.contains(selected) ? selected : Core.AUTOMATIC;
        var retainedDelays = new LinkedHashMap<>(delays);
        retainedDelays.keySet().retainAll(refreshed);
        boolean removed = !oldMember.isEmpty() && !refreshed.contains(oldMember);
        String nextMember = oldMember;
        if (removed) {
            nextMember = "";
            if (!AndroidRules.DIRECT.equals(routingMode)) {
                nextMember = NodeLatencyCheck.preferred(retainedDelays, "");
                if (nextMember.isEmpty()) nextMember = refreshed.get(1);
            }
        }
        var result = Profile.install(this, staged, refreshed, nodes, session, oldMember, nextMember);
        measurement++;
        checking = null;
        measuring = false;
        nodes = refreshed;
        delays.keySet().retainAll(refreshed);
        downloads.keySet().retainAll(refreshed);
        if (!nextSelection.equals(selected)) getSharedPreferences("selection", MODE_PRIVATE).edit().putString("node", nextSelection).apply();
        selected = nextSelection;
        if (Core.AUTOMATIC.equals(selected)) {
            automaticMember = nextMember;
            if (delays.getOrDefault(nextMember, -1) > 0) NodeLatencyCheck.remember(this, Profile.file(this), nextMember);
        }
        updateMember();
        resetPathCheck();
        nextAutoCheck = SystemClock.elapsedRealtime() + (removed ? 0 : AUTO_INTERVAL);
        message = result.summary() + (removed && !actual.isEmpty() ? " · 已切换节点" : "");
        recordAction(message);
        publish();
        return result;
    }

    private void select(String node) {
        if (core == null || node == null || stopping || !nodes.contains(node)) return;
        if (node.equals(selected)) return;
        try {
            if (Core.AUTOMATIC.equals(node)) automaticMember = actual;
            else core.select(node);
            getSharedPreferences("selection", MODE_PRIVATE).edit().putString("node", node).apply();
            selected = node;
            updateMember();
            resetPathCheck();
            message = "已切换节点";
            if (Core.AUTOMATIC.equals(selected) && !AndroidRules.DIRECT.equals(routingMode)) {
                startMeasurements(nodes, false, false);
                return;
            }
        } catch (Exception e) { message = "切换节点失败"; }
        recordAction(message);
        publish();
    }

    private void setMode(String mode) {
        if (!AndroidRules.known(mode) || stopping || mode.equals(routingMode)) return;
        if (core == null) {
            AndroidRules.setMode(this, mode);
            routingMode = mode;
            publish();
            if (!connecting) stopSelf();
            return;
        }
        try {
            if (AndroidRules.DIRECT.equals(routingMode) && !AndroidRules.DIRECT.equals(mode) &&
                Core.AUTOMATIC.equals(selected) && automaticMember.isEmpty()) {
                String candidate = measureInitial(Profile.file(this));
                core.select(candidate);
                automaticMember = candidate;
            }
            core.setRoutingMode(mode);
            AndroidRules.setMode(this, mode);
            routingMode = mode;
            if (Core.AUTOMATIC.equals(selected)) nextAutoCheck = SystemClock.elapsedRealtime() + AUTO_INTERVAL;
            updateMember();
            message = "已切换路由策略";
        } catch (Exception | LinkageError e) {
            try { core.setRoutingMode(routingMode); }
            catch (Exception rollbackFailed) {
                finish("无法恢复路由策略，VPN 已断开。");
                return;
            }
            message = "切换路由策略失败 · " + MainActivity.safeOperationDetail(e);
        }
        recordAction(message);
        publish();
    }

    private void measureCurrent() {
        if (actual.isEmpty()) updateMember();
        if (actual.isEmpty()) {
            message = "当前没有可测量的代理节点";
            recordAction(message);
            publish();
            return;
        }
        startMeasurements(Collections.singletonList(actual), true, false);
    }

    private void startMeasurements(List<String> candidates, boolean single, boolean downloadSpeeds) {
        Core session = core;
        if (session == null || stopping || measuring) return;
        var names = new ArrayList<String>();
        for (String node : candidates) if (!Core.AUTOMATIC.equals(node)) names.add(node);
        if (names.isEmpty()) return;
        String activeAtStart = downloadSpeeds ? actual : null;
        int version = ++measurement;
        measuring = true;
        checking = new NodeLatencyCheck.Report(names, Collections.emptyMap(), Collections.emptySet(), true, "正在直连测试节点…");
        message = single ? "正在测试当前节点…" : "正在测试节点延迟…";
        recordAction(message);
        publish();
        measurements.execute(() -> {
            try {
                var report = NodeLatencyCheck.measure(this, Profile.file(this), names, tests, () -> active(session, version),
                    current -> { if (active(session, version)) checking = current; }, activeAtStart);
                run(() -> completeMeasurements(session, version, report, single));
            } catch (Exception | LinkageError error) {
                if (error instanceof InterruptedException) Thread.currentThread().interrupt();
                run(() -> finishMeasurements(session, version, "测速失败 · " + MainActivity.safeOperationDetail(error)));
            }
        });
    }

    private boolean active(Core session, int version) {
        return core == session && version == measurement && !stopping;
    }

    private void completeMeasurements(Core session, int version, NodeLatencyCheck.Report report, boolean single) {
        if (!active(session, version)) return;
        delays.putAll(report.latencies);
        downloads.putAll(report.downloads);
        if (!single) {
            boolean automatic = Core.AUTOMATIC.equals(selected);
            String node = NodeLatencyCheck.preferred(report.latencies, automatic ? automaticMember : "");
            if (automatic && proxyUnavailable) {
                // Offline speed tests do not authorize a switch on a degraded live path.
                nextPathCheck = 0;
            } else if (!node.isEmpty()) {
                NodeLatencyCheck.remember(this, Profile.file(this), node);
                if (automatic && !AndroidRules.DIRECT.equals(routingMode) && !node.equals(automaticMember)) {
                    try {
                        session.select(node);
                        automaticMember = node;
                        updateMember();
                    } catch (Exception ignored) {
                        AppDiagnostics.record("VPN", "暂时无法切换到新测得的节点。");
                    }
                }
            }
        }
        int sample = single && !report.nodes.isEmpty() ? report.latencies.getOrDefault(report.nodes.get(0), -1) : -1;
        finishMeasurements(session, version, single ? sample > 0 ? "当前节点延迟 · " + sample + " ms" : "测速失败或超时。"
            : report.message);
    }

    private void finishMeasurements(Core session, int version, String result) {
        if (!active(session, version)) return;
        checking = null;
        measuring = false;
        nextAutoCheck = SystemClock.elapsedRealtime() + AUTO_INTERVAL;
        message = result;
        recordAction(result);
        publish();
    }

    private void startTelemetry(Core session) {
        telemetry.execute(() -> stream(session, "traffic", item -> {
            if (core == session && !stopping) {
                download = item.optLong("down", -1);
                upload = item.optLong("up", -1);
            }
        }));
        telemetry.execute(() -> stream(session, "logs?level=info", item -> {
            if (core != session || stopping) return;
            String event = AndroidLogExchange.captureLine(this, item.optString("payload", ""), routingMode);
            if (event != null) record(event);
        }));
    }

    private void stream(Core session, String path, Consumer<JSONObject> reader) {
        while (core == session && !stopping) {
            try { session.stream(path, () -> core == session && !stopping, reader); }
            catch (Exception ignored) {
                if ("traffic".equals(path) && core == session && !stopping) upload = download = -1;
            }
            try { Thread.sleep(500); }
            catch (InterruptedException e) { return; }
        }
    }

    private void record(String event) {
        synchronized (events) {
            events.addFirst(LocalTime.now().format(TIME) + "  " + event);
            if (events.size() > MAX_EVENTS) events.removeLast();
        }
    }

    private void recordAction(String event) {
        record(event);
        AppDiagnostics.record("VPN", event);
    }

    private void publish() {
        if (activeService != this) return;
        List<String> snapshot;
        synchronized (events) { snapshot = Collections.unmodifiableList(new ArrayList<>(events)); }
        boolean connected = core != null && !connecting;
        boolean tileChanged = status.connected != connected || status.connecting != connecting ||
            status.proxyUnavailable != proxyUnavailable;
        status = new Status(message, connecting, connected, nodes, selected, actual, routingMode,
            upload, download, Collections.unmodifiableMap(new LinkedHashMap<>(delays)),
            Collections.unmodifiableMap(new LinkedHashMap<>(downloads)), measuring, proxyUnavailable, snapshot);
        if (tileChanged) TunnelTile.refresh(this);
        if (starting && !stopping && (connecting || core != null)) updateNotification();
    }

    private Notification notification(String text, long startedAt) {
        int icon = getResources().getIdentifier("ic_ladder_tile", "drawable", getPackageName());
        if (icon == 0) icon = android.R.drawable.ic_lock_lock;
        var builder = new Notification.Builder(this, CHANNEL).setContentTitle(MainActivity.NAME)
            .setContentIntent(openApp).setSmallIcon(icon).setContentText(text).setOngoing(true).setOnlyAlertOnce(true)
            .setShowWhen(startedAt > 0).addAction(new Notification.Action.Builder(null, "断开", stopAction).build());
        if (startedAt > 0) builder.setWhen(startedAt).setUsesChronometer(true);
        return builder.build();
    }

    private void updateNotification() {
        var options = VpnSettings.notifications(this);
        String text = connecting ? "正在连接" : "已连接 · Android VPN";
        if (proxyUnavailable) text = PROXY_UNAVAILABLE;
        else if (!connecting && options.speed)
            text = "↓ " + rate(download) + "   ↑ " + rate(upload);
        long started = !connecting && options.timer ? connectedAt : 0;
        String key = text + "/" + started;
        if (key.equals(lastNotification)) return;
        lastNotification = key;
        try { getSystemService(NotificationManager.class).notify(1, notification(text, started)); }
        catch (RuntimeException ignored) { }
    }

    private static String rate(long bytes) {
        if (bytes < 0) return "—";
        if (bytes < 1024) return bytes + " B/s";
        if (bytes < 1024 * 1024) return String.format(Locale.ROOT, "%.1f KiB/s", bytes / 1024.0);
        return String.format(Locale.ROOT, "%.1f MiB/s", bytes / (1024.0 * 1024));
    }

    private void closeConnection() {
        stopping = true;
        measurement++;
        measuring = false;
        checking = null;
        Core session = core;
        core = null;
        if (session != null) session.close();
        if (tun != null) {
            try { tun.close(); }
            catch (IOException ignored) { }
            tun = null;
        }
        connecting = false;
        connectedAt = 0;
        nodes = Collections.emptyList();
        selected = actual = automaticMember = "";
        proxyUnavailable = false;
        resetPathCheck();
        upload = download = -1;
        delays.clear();
        downloads.clear();
    }

    private void finish(String reason) {
        closeConnection();
        message = reason;
        recordAction(reason);
        publish();
        stopForeground(STOP_FOREGROUND_REMOVE);
        stopSelf();
    }

    @Override public void onRevoke() {
        stopping = true;
        run(() -> finish("VPN 权限已撤销。"));
    }

    @Override public void onDestroy() {
        stopping = true;
        run(() -> {
            if (core != null) recordAction("VPN 服务已停止。");
            closeConnection();
            publish();
            synchronized (Profile.class) { if (activeService == this) activeService = null; }
        });
        worker.shutdown();
        measurements.shutdownNow();
        tests.shutdownNow();
        telemetry.shutdownNow();
        super.onDestroy();
    }

}
