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

final class NodeLatencyCheck {
    static final int PARALLEL = 4;
    private static final int TOLERANCE_MS = 50;
    private static final String HISTORY = "node-latency-history";
    private static volatile Offline offline;

    private NodeLatencyCheck() { }

    static Report measure(Context context, File profile, List<String> subset, ExecutorService workers,
                          BooleanSupplier current, Consumer<Report> progress) throws Exception {
        var manager = context.getSystemService(ConnectivityManager.class);
        var network = manager.getActiveNetwork();
        var capabilities = network == null ? null : manager.getNetworkCapabilities(network);
        if (capabilities == null) throw new IOException("当前没有可用于测速的网络。");
        if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN))
            throw new IOException("当前网络由其他 VPN 接管，无法直连测速。");
        try (Core probe = new Core(context, profile, null)) {
            var names = probe.nodes();
            names.remove(Core.AUTOMATIC);
            if (subset != null) names.retainAll(subset);
            var batch = new Batch(names);
            progress.accept(batch.report(true));
            var next = new AtomicInteger();
            var tasks = new ArrayList<Future<?>>();
            try {
                for (int i = 0; i < Math.min(PARALLEL, names.size()); i++) tasks.add(workers.submit(() -> {
                    for (int index; current.getAsBoolean() && network.equals(manager.getActiveNetwork()) &&
                        (index = next.getAndIncrement()) < names.size();) {
                        String name = names.get(index);
                        batch.start(name, progress);
                        int delay;
                        try { delay = probe.delay(name); }
                        catch (Exception ignored) { delay = -1; }
                        batch.finish(name, delay, progress);
                    }
                }));
                for (var task : tasks) task.get();
                if (!network.equals(manager.getActiveNetwork()))
                    throw new IOException("测速期间默认网络发生变化，请重新测速。");
            } finally {
                for (var task : tasks) if (!task.isDone()) task.cancel(true);
            }
            return batch.report(false);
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

    static boolean runningOffline() {
        Offline current = offline;
        return current != null && current.report.measuring;
    }

    static synchronized void startOffline(Context context) {
        File profile = Profile.latestFile(context);
        if (!profile.isFile() || runningOffline()) return;
        var job = new Offline(profile);
        offline = job;
        Context app = context.getApplicationContext();
        new Thread(() -> job.start(app), "offline-node-latency").start();
    }

    static final class Report {
        final List<String> nodes;
        final Map<String, Integer> latencies;
        final Set<String> testing;
        final boolean measuring;
        final String message;

        Report(List<String> nodes, Map<String, Integer> latencies, Set<String> testing, boolean measuring, String message) {
            this.nodes = nodes;
            this.latencies = latencies;
            this.testing = testing;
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

        synchronized Report report(boolean measuring) {
            long successes = latencies.values().stream().filter(delay -> delay > 0).count();
            String message = measuring ? "正在直连测试节点延迟 · " + latencies.size() + " / " + nodes.size()
                : "节点延迟测试完成 · " + successes + " / " + nodes.size() + " 成功";
            return new Report(nodes, Collections.unmodifiableMap(new LinkedHashMap<>(latencies)),
                Collections.unmodifiableSet(new LinkedHashSet<>(testing)), measuring, message);
        }
    }

    private static final class Offline {
        private final File profile;
        private final long modified, length;
        private volatile Report report = Report.loading();

        Offline(File profile) {
            this.profile = profile;
            modified = profile.lastModified();
            length = profile.length();
        }

        boolean matches(File candidate) {
            return profile.equals(candidate) && modified == candidate.lastModified() && length == candidate.length();
        }

        void start(Context context) {
            var workers = Executors.newFixedThreadPool(PARALLEL);
            try {
                var completed = measure(context, profile, null, workers, () -> matches(profile), current -> report = current);
                if (matches(profile)) remember(context, profile, preferred(completed.latencies, ""));
                report = completed;
            } catch (Exception | LinkageError error) {
                if (error instanceof InterruptedException) Thread.currentThread().interrupt();
                report = new Report(report.nodes, report.latencies, Collections.emptySet(), false,
                    "测试失败 · " + MainActivity.safeOperationDetail(error));
            } finally {
                workers.shutdownNow();
            }
        }
    }
}
