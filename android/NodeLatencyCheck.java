package net.personaltunnel.app;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.NetworkCapabilities;
import android.util.Base64;
import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BooleanSupplier;
import java.util.function.Consumer;
import java.util.function.IntConsumer;

final class NodeLatencyCheck {
    static final int PARALLEL = 12;
    private static final int TOLERANCE_MS = 50;
    private static final String HISTORY = "node-latency-history";
    private static volatile Offline offline;

    private NodeLatencyCheck() { }

    static Report measure(Context context, File profile, List<String> subset, ExecutorService workers,
                          BooleanSupplier current, Consumer<Report> progress) throws Exception {
        return measure(context, profile, subset, workers, current, progress, null);
    }

    static Report measure(Context context, File profile, List<String> subset, ExecutorService workers,
                          BooleanSupplier current, Consumer<Report> progress, String activeAtStart) throws Exception {
        var manager = context.getSystemService(ConnectivityManager.class);
        var network = manager.getActiveNetwork();
        var capabilities = network == null ? null : manager.getNetworkCapabilities(network);
        if (capabilities == null) throw new IOException("当前没有可用于测速的网络。");
        if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN))
            throw new IOException("当前网络由其他 VPN 接管，无法直连测速。");
        boolean downloadSpeeds = activeAtStart != null;
        try (Core probe = new Core(context, profile, downloadSpeeds)) {
            var names = probe.nodes();
            names.remove(Core.AUTOMATIC);
            if (subset != null) names.retainAll(subset);
            var batch = new Batch(names);
            progress.accept(batch.report(true));
            BooleanSupplier valid = () -> current.getAsBoolean() && network.equals(manager.getActiveNetwork());
            var nextDelay = new AtomicInteger();
            runWorkers(workers, PARALLEL, names.size(), slot -> {
                for (int index; valid.getAsBoolean() && (index = nextDelay.getAndIncrement()) < names.size();) {
                    String name = names.get(index);
                    batch.start(name, progress);
                    int delay;
                    try { delay = probe.delay(name); }
                    catch (Exception ignored) { delay = -1; }
                    batch.finish(name, delay, progress);
                }
            });
            if (downloadSpeeds && valid.getAsBoolean()) measureDownloads(probe, batch, activeAtStart, workers, valid, progress);
            if (!network.equals(manager.getActiveNetwork()))
                throw new IOException("测速期间默认网络发生变化，请重新测速。");
            return batch.report(false);
        }
    }

    static List<String> downloadCandidates(List<String> nodes, Map<String, Integer> latencies, String active) {
        var reachable = new ArrayList<String>();
        for (String node : nodes) if (latencies.getOrDefault(node, -1) > 0) reachable.add(node);
        reachable.sort(Comparator.<String>comparingInt(latencies::get).thenComparing(Comparator.naturalOrder()));
        var candidates = new ArrayList<>(reachable.subList(0, (int) Math.ceil(reachable.size() * 0.30)));
        if (nodes.contains(active) && !candidates.contains(active)) candidates.add(active);
        return candidates;
    }

    private static void measureDownloads(Core probe, Batch batch, String active, ExecutorService workers,
                                         BooleanSupplier valid, Consumer<Report> progress) throws Exception {
        var candidates = downloadCandidates(batch.nodes, batch.latencies, active);
        batch.queueDownloads(candidates, progress);
        if (candidates.isEmpty()) return;
        var next = new AtomicInteger();
        var deadlines = Executors.newSingleThreadScheduledExecutor();
        try {
            runWorkers(workers, NodeDownload.WORKERS, candidates.size(), slot -> {
                for (int index; valid.getAsBoolean() && (index = next.getAndIncrement()) < candidates.size();) {
                    String node = candidates.get(index);
                    batch.download(node, new Download(DownloadState.TESTING, 0), progress);
                    double mbps;
                    try { mbps = probe.download(slot, node, deadlines); }
                    catch (Exception ignored) { mbps = 0; }
                    batch.download(node, new Download(mbps > 0 ? DownloadState.DONE : DownloadState.FAILED, mbps), progress);
                }
            });
        } finally { deadlines.shutdownNow(); }
    }

    private static void runWorkers(ExecutorService workers, int concurrency, int count, IntConsumer action) throws Exception {
        var tasks = new ArrayList<Future<?>>();
        try {
            for (int i = 0; i < Math.min(concurrency, count); i++) {
                int slot = i;
                tasks.add(workers.submit(() -> action.accept(slot)));
            }
            for (var task : tasks) task.get();
        } finally {
            for (var task : tasks) if (!task.isDone()) task.cancel(true);
        }
    }

    static String preferred(Map<String, Integer> latencies, String current) {
        String best = "";
        int fastest = Integer.MAX_VALUE;
        for (var entry : latencies.entrySet()) {
            int latency = entry.getValue();
            if (latency > 0 && (latency < fastest ||
                (latency == fastest && entry.getKey().compareTo(best) < 0))) {
                fastest = latency;
                best = entry.getKey();
            }
        }
        int currentDelay = latencies.getOrDefault(current, -1);
        return currentDelay > 0 && currentDelay - fastest <= TOLERANCE_MS ? current : best;
    }

    static String previous(Context context, File profile) {
        String key = digest(profile);
        var saved = context.getSharedPreferences(HISTORY, Context.MODE_PRIVATE);
        return key != null && key.equals(saved.getString("profile", "")) ? saved.getString("node", "") : "";
    }

    static void remember(Context context, File profile, String node) {
        if (node.isEmpty()) return;
        String key = digest(profile);
        if (key != null) context.getSharedPreferences(HISTORY, Context.MODE_PRIVATE).edit()
            .putString("profile", key).putString("node", node).apply();
    }

    private static String digest(File profile) {
        try (var input = Files.newInputStream(profile.toPath())) {
            return Base64.encodeToString(MessageDigest.getInstance("SHA-256").digest(Profile.read(input)), Base64.NO_WRAP);
        } catch (java.security.GeneralSecurityException | IOException ignored) { return null; }
    }

    static Report report(File profile) {
        Offline current = offline;
        return current != null && current.matches(profile) ? current.report : null;
    }

    static synchronized void refreshProfile(File profile, List<String> nodes, Report prior) {
        if (prior == null) { offline = null; return; }
        var latencies = new LinkedHashMap<>(prior.latencies);
        latencies.keySet().retainAll(nodes);
        var downloads = new LinkedHashMap<>(prior.downloads);
        downloads.keySet().retainAll(nodes);
        downloads.values().removeIf(sample -> sample.state == DownloadState.QUEUED || sample.state == DownloadState.TESTING);
        var snapshot = new Report(nodes, Collections.unmodifiableMap(latencies), Collections.emptySet(),
            Collections.unmodifiableMap(downloads), false, "订阅节点已刷新");
        var refreshed = new Offline(profile, null);
        refreshed.report = snapshot;
        offline = refreshed;
    }

    static boolean runningOffline() {
        Offline current = offline;
        return current != null && current.report.measuring;
    }

    static synchronized void startOffline(Context context) {
        File profile = Profile.latestFile(context);
        if (!profile.isFile() || runningOffline()) return;
        var job = new Offline(profile, report(profile));
        offline = job;
        Context app = context.getApplicationContext();
        new Thread(() -> job.start(app), "offline-node-latency").start();
    }

    enum DownloadState { SKIPPED, QUEUED, TESTING, DONE, FAILED }

    static final class Download {
        final DownloadState state;
        final double mbps;

        Download(DownloadState state, double mbps) {
            this.state = state;
            this.mbps = mbps;
        }
    }

    static final class Report {
        final List<String> nodes;
        final Map<String, Integer> latencies;
        final Set<String> testing;
        final Map<String, Download> downloads;
        final boolean measuring;
        final String message;

        Report(List<String> nodes, Map<String, Integer> latencies, Set<String> testing, boolean measuring, String message) {
            this(nodes, latencies, testing, Collections.emptyMap(), measuring, message);
        }

        Report(List<String> nodes, Map<String, Integer> latencies, Set<String> testing, Map<String, Download> downloads,
               boolean measuring, String message) {
            this.nodes = nodes;
            this.latencies = latencies;
            this.testing = testing;
            this.downloads = downloads;
            this.measuring = measuring;
            this.message = message;
        }

        static Report loading() {
            return new Report(Collections.emptyList(), Collections.emptyMap(), Collections.emptySet(), true,
                "正在读取订阅节点…");
        }
    }

    private static final class Batch {
        private final List<String> nodes;
        private final Map<String, Integer> latencies = new LinkedHashMap<>();
        private final Set<String> testing = new LinkedHashSet<>();
        private final Map<String, Download> downloads = new LinkedHashMap<>();
        private int downloadCount;

        Batch(List<String> nodes) { this.nodes = Collections.unmodifiableList(nodes); }

        synchronized void start(String node, Consumer<Report> progress) {
            testing.add(node);
            progress.accept(report(true));
        }

        synchronized void finish(String node, int delay, Consumer<Report> progress) {
            testing.remove(node);
            latencies.put(node, delay);
            progress.accept(report(true));
        }

        synchronized void queueDownloads(List<String> candidates, Consumer<Report> progress) {
            var selected = new LinkedHashSet<>(candidates);
            downloadCount = selected.size();
            for (String node : nodes) downloads.put(node,
                new Download(selected.contains(node) ? DownloadState.QUEUED : DownloadState.SKIPPED, 0));
            progress.accept(report(true));
        }

        synchronized void download(String node, Download sample, Consumer<Report> progress) {
            downloads.put(node, sample);
            progress.accept(report(true));
        }

        synchronized Report report(boolean measuring) {
            long successes = latencies.values().stream().filter(delay -> delay > 0).count();
            long downloaded = downloads.values().stream().filter(item -> item.state == DownloadState.DONE).count();
            long failed = downloads.values().stream().filter(item -> item.state == DownloadState.FAILED).count();
            String message;
            if (measuring && downloadCount > 0) message = "正在测试下载 · " + (downloaded + failed) + " / " + downloadCount;
            else if (measuring) message = "正在直连测试节点延迟 · " + latencies.size() + " / " + nodes.size();
            else message = "延迟 " + successes + " / " + nodes.size() + " 成功" + (downloads.isEmpty() ? ""
                : " · 下载 " + downloaded + " / " + downloadCount + " 成功");
            return new Report(nodes, Collections.unmodifiableMap(new LinkedHashMap<>(latencies)),
                Collections.unmodifiableSet(new LinkedHashSet<>(testing)),
                Collections.unmodifiableMap(new LinkedHashMap<>(downloads)), measuring, message);
        }
    }

    private static final class Offline {
        private final File profile;
        private final long modified, length;
        private final Report previous;
        private volatile Report report;

        Offline(File profile, Report previous) {
            this.profile = profile;
            modified = profile.lastModified();
            length = profile.length();
            this.previous = previous;
            report = previous == null ? Report.loading() : new Report(previous.nodes, previous.latencies,
                Collections.emptySet(), previous.downloads, true, "正在读取订阅节点…");
        }

        boolean matches(File candidate) {
            return profile.equals(candidate) && modified == candidate.lastModified() && length == candidate.length();
        }

        void start(Context context) {
            var workers = Executors.newFixedThreadPool(PARALLEL);
            try {
                var completed = measure(context, profile, null, workers, () -> matches(profile), current -> report = current, "");
                if (matches(profile)) remember(context, profile, preferred(completed.latencies, ""));
                report = completed;
            } catch (Exception | LinkageError error) {
                if (error instanceof InterruptedException) Thread.currentThread().interrupt();
                var retained = previous == null ? report : previous;
                var finishedDownloads = new LinkedHashMap<>(retained.downloads);
                finishedDownloads.values().removeIf(sample -> sample.state == DownloadState.QUEUED || sample.state == DownloadState.TESTING);
                report = new Report(retained.nodes, retained.latencies, Collections.emptySet(),
                    Collections.unmodifiableMap(finishedDownloads), false, "测试失败 · " + MainActivity.safeOperationDetail(error));
            } finally {
                workers.shutdownNow();
            }
        }
    }
}
