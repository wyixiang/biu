package net.personaltunnel.app;

import android.content.Context;
import android.os.ParcelFileDescriptor;
import com.sun.jna.Library;
import com.sun.jna.Native;
import com.sun.jna.Pointer;
import com.sun.jna.StringArray;
import com.sun.jna.ptr.IntByReference;
import com.sun.jna.ptr.PointerByReference;
import java.io.BufferedReader;
import java.io.File;
import java.io.IOException;
import java.io.InputStreamReader;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.Proxy;
import java.net.ServerSocket;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Collections;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.TimeUnit;
import java.util.function.BooleanSupplier;
import java.util.function.Consumer;
import org.json.JSONArray;
import org.json.JSONObject;

final class Core implements AutoCloseable {
    static final String PROBE = "https://www.gstatic.com/generate_204";
    private static final String PATH_FALLBACK = "https://cp.cloudflare.com/generate_204";
    static final int TUN_FD = 198;
    static final String AUTOMATIC = "Automatic";
    private static final String PROVIDER = "profile";
    private static final String NOTICE = "^(剩余流量\\s*[:：]|距离下次重置剩余\\s*[:：]|套餐到期\\s*[:：]|官网\\s*[:：]?\\s*[a-zA-Z0-9-]+\\.)";
    final String secret;
    final int controller;
    final String diagnosticSecret;
    final int diagnosticPort;
    final Map<String, List<String>> routingModes;
    private final int[] downloadPorts;
    private final String downloadPrefix = "biu-download-" + UUID.randomUUID() + "-";
    private Process auxiliaryProcess;
    private String exitStatus = "";
    int pid;

    public interface LibC extends Library {
        int posix_spawn_file_actions_init(PointerByReference actions);
        int posix_spawn_file_actions_destroy(PointerByReference actions);
        int posix_spawn_file_actions_adddup2(PointerByReference actions, int source, int target);
        int posix_spawn_file_actions_addopen(PointerByReference actions, int fd, String path, int flags, int mode);
        int posix_spawn(IntByReference pid, String path, PointerByReference actions, Pointer attrs, StringArray argv, StringArray env);
        int waitpid(int pid, IntByReference status, int flags);
        int kill(int pid, int signal);
    }

    static LibC libc() {
        return LibCHolder.VALUE;
    }

    private static final class LibCHolder {
        static final LibC VALUE = load();
        static LibC load() {
            System.setProperty("jna.nosys", "false");
            return Native.load("c", LibC.class);
        }
    }

    Core(Context context, File profile, ParcelFileDescriptor tun) throws Exception {
        this(context, profile, tun, VpnSettings.network(context));
    }

    Core(Context context, File profile, ParcelFileDescriptor tun, VpnSettings.Network options) throws Exception {
        this(context, profile, tun, options, false);
    }

    Core(Context context, File profile, boolean testDownloads) throws Exception {
        this(context, profile, null, VpnSettings.network(context), testDownloads);
    }

    private Core(Context context, File profile, ParcelFileDescriptor tun, VpnSettings.Network options,
                 boolean testDownloads) throws Exception {
        File executable = new File(context.getApplicationInfo().nativeLibraryDir, "libmihomo.so");
        if (!executable.canExecute()) throw new IOException("缺少 Android Mihomo 内核。");
        File home = context.getFilesDir();
        routingModes = tun == null ? Collections.emptyMap() : AndroidRules.available(context);
        byte[] random = new byte[24];
        var randomSource = new SecureRandom();
        randomSource.nextBytes(random);
        secret = android.util.Base64.encodeToString(random, android.util.Base64.NO_WRAP);
        randomSource.nextBytes(random);
        diagnosticSecret = android.util.Base64.encodeToString(random, android.util.Base64.NO_WRAP);
        downloadPorts = new int[testDownloads ? NodeDownload.WORKERS : 0];
        int controlPorts = tun == null ? 1 : 2;
        int[] ports = loopbackPorts(controlPorts + downloadPorts.length);
        controller = ports[0];
        diagnosticPort = tun == null ? 0 : ports[1];
        System.arraycopy(ports, controlPorts, downloadPorts, 0, downloadPorts.length);

        File config = File.createTempFile("runtime-", ".json", home);
        File startupLog = null;
        try {
            Files.write(config.toPath(), config(profile.getName(), tun != null, options).getBytes(StandardCharsets.UTF_8));
            if (tun == null) {
                startupLog = File.createTempFile("mihomo-startup-", ".log", home);
                auxiliaryProcess = new ProcessBuilder(command(executable, home, config))
                    .redirectInput(new File("/dev/null")).redirectErrorStream(true).redirectOutput(startupLog).start();
            } else {
                spawn(executable, home, config, tun);
            }
            String controllerFailure = "";
            for (int i = 0; i < 55; i++) {
                if (!alive()) break;
                try {
                    if (tun == null || tunActive()) {
                        // The controller starts before Mihomo loads file-based providers.
                        if (nodes().size() > 1) return;
                        controllerFailure = "订阅未加载出可用节点";
                    } else {
                        controllerFailure = "Android VPN 隧道未启动";
                    }
                } catch (IOException error) {
                    controllerFailure = error.getClass().getSimpleName();
                }
                Thread.sleep(150);
            }
            throw new IOException("Mihomo 未就绪（" + startupStatus(startupLog, controllerFailure) + "）。");
        } catch (Exception | LinkageError e) {
            close();
            throw e;
        } finally {
            config.delete();
            if (startupLog != null) startupLog.delete();
        }
    }

    private static String[] command(File executable, File home, File config) {
        return new String[]{executable.getPath(), "-d", home.getPath(), "-f", config.getPath()};
    }

    private static int[] loopbackPorts(int count) throws IOException {
        InetAddress loopback = InetAddress.getByName("127.0.0.1");
        var sockets = new ArrayList<ServerSocket>(count);
        var ports = new int[count];
        try {
            for (int index = 0; index < count; index++) {
                var socket = new ServerSocket(0, 1, loopback);
                sockets.add(socket);
                ports[index] = socket.getLocalPort();
            }
            return ports;
        } finally {
            for (var socket : sockets) try { socket.close(); }
            catch (IOException ignored) { }
        }
    }

    private boolean tunActive() throws Exception {
        var settings = api("GET", "configs", null).optJSONObject("tun");
        return settings != null && settings.optBoolean("enable");
    }

    private String startupStatus(File output, String controllerFailure) {
        String result = exitStatus.isEmpty() ? controllerFailure : exitStatus;
        if (result.isEmpty()) result = "控制接口未就绪";
        if (output == null) return result;
        try (var input = Files.newInputStream(output.toPath())) {
            byte[] buffer = new byte[16384];
            int size = 0;
            while (size < buffer.length) {
                int count = input.read(buffer, size, buffer.length - size);
                if (count < 0) break;
                size += count;
            }
            String log = new String(buffer, 0, size, StandardCharsets.UTF_8).toLowerCase(java.util.Locale.ROOT);
            if (log.contains("not a subpath") || log.contains("allowed safe paths")) return result + "，配置路径受限";
            if (log.contains("cannot link executable")) return result + "，动态链接失败";
            if (log.contains("permission denied") || log.contains("operation not permitted")) return result + "，系统拒绝访问";
            if (log.contains("address already in use")) return result + "，端口占用";
            if (log.contains("parse config error")) return result + "，配置解析失败";
            if (log.contains("panic:")) return result + "，内核异常";
        } catch (IOException ignored) { }
        return result;
    }

    static void checkRules(Context context, List<String> rules) throws Exception {
        File home = context.getFilesDir();
        File executable = new File(context.getApplicationInfo().nativeLibraryDir, "libmihomo.so");
        if (!executable.canExecute()) throw new IOException("缺少 Android Mihomo 内核。");
        var value = new JSONObject().put("geodata-mode", true).put("mode", "rule")
            .put("proxy-groups", new JSONArray().put(new JSONObject().put("name", "Tunnel")
                .put("type", "select").put("proxies", array("DIRECT"))))
            .put("rules", new JSONArray(rules));
        File config = File.createTempFile("validate-rules-", ".json", home);
        Process process = null;
        try {
            Files.write(config.toPath(), yamlCompatibleJson(value).getBytes(StandardCharsets.UTF_8));
            File sink = new File("/dev/null");
            process = new ProcessBuilder(executable.getPath(), "-t", "-d", home.getPath(), "-f", config.getPath())
                .redirectOutput(sink).redirectError(sink).start();
            if (!process.waitFor(25, TimeUnit.SECONDS) || process.exitValue() != 0)
                throw new IOException("Mihomo 无法校验规则，请检查配置及 Geo 数据。");
        } finally {
            if (process != null && process.isAlive()) process.destroyForcibly();
            config.delete();
        }
    }

    void spawn(File executable, File home, File config, ParcelFileDescriptor tun) throws IOException {
        var libc = libc();
        var actions = new PointerByReference();
        checked(libc.posix_spawn_file_actions_init(actions));
        try {
            checked(libc.posix_spawn_file_actions_adddup2(actions, tun.getFd(), TUN_FD));
            checked(libc.posix_spawn_file_actions_addopen(actions, 0, "/dev/null", 0, 0));
            checked(libc.posix_spawn_file_actions_addopen(actions, 1, "/dev/null", 1, 0));
            checked(libc.posix_spawn_file_actions_addopen(actions, 2, "/dev/null", 1, 0));
            var child = new IntByReference();
            var args = new StringArray(command(executable, home, config));
            var env = new StringArray(new String[]{"PATH=/system/bin", "HOME=" + home.getPath()});
            checked(libc.posix_spawn(child, executable.getPath(), actions, null, args, env));
            pid = child.getValue();
        } finally {
            libc.posix_spawn_file_actions_destroy(actions);
        }
    }

    static void checked(int result) throws IOException {
        if (result != 0) throw new IOException("无法启动 Mihomo，Android 错误码 " + result);
    }

    synchronized boolean alive() {
        if (auxiliaryProcess != null) {
            if (auxiliaryProcess.isAlive()) return true;
            exitStatus = "退出码 " + auxiliaryProcess.exitValue();
            return false;
        }
        if (pid == 0) return false;
        var status = new IntByReference();
        int result = libc().waitpid(pid, status, 1);
        if (result == pid) {
            int signal = status.getValue() & 127;
            exitStatus = signal == 0 ? "退出码 " + (status.getValue() >> 8) : "信号 " + signal;
            pid = 0;
        }
        return pid != 0;
    }

    @Override public synchronized void close() {
        if (auxiliaryProcess != null) {
            auxiliaryProcess.destroyForcibly();
            auxiliaryProcess = null;
            return;
        }
        if (!alive()) return;
        libc().kill(pid, 9);
        var status = new IntByReference();
        while (libc().waitpid(pid, status, 0) < 0 && Native.getLastError() == 4) { }
        pid = 0;
    }

    String config(String profile, boolean tun) throws Exception {
        return config(profile, tun, VpnSettings.defaults());
    }

    String config(String profile, boolean tun, VpnSettings.Network options) throws Exception {
        JSONObject value = new JSONObject();
        value.put("allow-lan", false).put("bind-address", "127.0.0.1");
        value.put("external-controller", "127.0.0.1:" + controller).put("secret", secret);
        value.put("mode", "rule").put("log-level", tun ? "info" : "error").put("ipv6", !tun || options.ipv6);
        value.put("profile", new JSONObject().put("store-selected", false));
        var provider = new JSONObject().put("type", "file").put("path", profile).put("exclude-filter", NOTICE);
        value.put("proxy-providers", new JSONObject().put(PROVIDER, provider));
        var groups = new JSONArray().put(
            new JSONObject().put("name", "Tunnel").put("type", "select")
                .put("use", array(PROVIDER)));
        var tunnels = new JSONArray();
        for (int slot = 0; slot < downloadPorts.length; slot++) {
            String group = downloadPrefix + slot;
            groups.put(new JSONObject().put("name", group).put("type", "select")
                .put("proxies", array("REJECT")).put("use", array(PROVIDER)));
            tunnels.put(new JSONObject().put("network", array("tcp"))
                .put("address", "127.0.0.1:" + downloadPorts[slot]).put("target", NodeDownload.HOST + ":443")
                .put("proxy", group));
        }
        value.put("proxy-groups", groups);
        if (tunnels.length() > 0) value.put("tunnels", tunnels);
        var rules = array(tun ? "MATCH,REJECT" : "MATCH,Tunnel");
        for (var entry : routingModes.values()) for (String rule : entry) rules.put(rule);
        value.put("rules", rules);
        if (tun) value.put("listeners", new JSONArray().put(new JSONObject().put("type", "http")
            .put("name", "diagnostics").put("listen", "127.0.0.1").put("port", diagnosticPort)
            .put("users", new JSONArray().put(new JSONObject().put("username", "diagnostics").put("password", diagnosticSecret)))));
        if (tun) {
            value.put("geodata-mode", true);
            var tunnel = new JSONObject().put("enable", true).put("stack", "gvisor")
                .put("file-descriptor", TUN_FD).put("auto-route", false).put("auto-detect-interface", false)
                .put("inet4-address", array("172.19.0.1/30"))
                .put("mtu", options.mtu).put("dns-hijack", array("any:53", "tcp://any:53"));
            if (options.ipv6) tunnel.put("inet6-address", array("fdfe:dcba:9876::1/126"));
            value.put("tun", tunnel);
            var dns = new JSONObject().put("enable", true).put("ipv6", options.ipv6).put("enhanced-mode", "fake-ip")
                .put("nameserver", options.doh.isEmpty()
                    ? array("https://1.1.1.1/dns-query", "https://223.5.5.5/dns-query") : array(options.doh));
            if (!options.hosts.isEmpty()) {
                value.put("hosts", new JSONObject(options.hosts));
                dns.put("use-hosts", true);
            }
            value.put("dns", dns);
        }
        return yamlCompatibleJson(value);
    }

    static String yamlCompatibleJson(JSONObject value) {
        // Android JSON escapes slashes, but Mihomo's YAML reader rejects that escape.
        return value.toString().replace("\\/", "/");
    }

    void setRoutingMode(String mode) throws Exception {
        if (!routingModes.containsKey(mode)) throw new IllegalArgumentException("不支持的路由策略。");
        var toggles = new JSONObject();
        int index = 1;
        for (var entry : routingModes.entrySet()) {
            for (String rule : entry.getValue()) toggles.put(Integer.toString(index++), !entry.getKey().equals(mode));
        }
        api("PATCH", "rules/disable", "{\"0\":false}");
        api("PATCH", "rules/disable", toggles.toString());
        api("PATCH", "rules/disable", "{\"0\":true}");
    }

    List<String> nodes() throws Exception {
        JSONArray values = api("GET", "proxies/Tunnel", null).getJSONArray("all");
        var result = new LinkedHashSet<String>();
        result.add(AUTOMATIC);
        for (int i = 0; i < values.length(); i++) {
            String name = values.getString(i);
            if (!"COMPATIBLE".equals(name) && !AUTOMATIC.equals(name)) result.add(name);
        }
        return new ArrayList<>(result);
    }

    List<String> reloadNodes() throws Exception {
        api("PUT", "providers/proxies/" + PROVIDER, null);
        return nodes();
    }

    void select(String node) throws Exception {
        api("PUT", "proxies/Tunnel", new JSONObject().put("name", node).toString());
    }

    double download(int slot, String node, java.util.concurrent.ScheduledExecutorService deadlines) throws Exception {
        String path = "proxies/" + downloadPrefix + slot;
        api("PUT", path, new JSONObject().put("name", node).toString());
        try {
            return NodeDownload.measure(downloadPorts[slot], deadlines);
        } finally {
            try { api("PUT", path, "{\"name\":\"REJECT\"}"); }
            catch (Exception ignored) { }
        }
    }

    int delay(String node) throws Exception {
        return probeDelay(node, PROBE, 3500);
    }

    boolean pathAvailable(String node) {
        // Use an explicit provider member in the live core so a DIRECT rule cannot pass the probe.
        return pathProbe(node, PROBE) || pathProbe(node, PATH_FALLBACK);
    }

    private boolean pathProbe(String node, String url) {
        try { return probeDelay(node, url, 4500) > 0; }
        catch (Exception error) { return false; }
    }

    private int probeDelay(String node, String url, int timeout) throws Exception {
        var address = "providers/proxies/" + PROVIDER + "/" + URLEncoder.encode(node, "UTF-8").replace("+", "%20");
        var sample = api("GET", address + "/healthcheck?timeout=" + timeout + "&expected=204&url=" +
            URLEncoder.encode(url, "UTF-8"), null);
        int latency = sample.optInt("delay", -1);
        if (latency <= 0) return -1;
        var history = api("GET", address, null).optJSONObject("extra");
        var target = history == null ? null : history.optJSONObject(url);
        return target != null && target.optBoolean("alive", false) ? latency : -1;
    }

    void stream(String path, BooleanSupplier active, Consumer<JSONObject> result) throws Exception {
        var connection = open("GET", path);
        try {
            if (connection.getResponseCode() != 200) throw new IOException("无法读取 Mihomo 数据。");
            try (var reader = new BufferedReader(new InputStreamReader(connection.getInputStream(), StandardCharsets.UTF_8))) {
                for (String line; active.getAsBoolean() && (line = reader.readLine()) != null;) {
                    if (line.length() > 8192) continue;
                    try { result.accept(new JSONObject(line)); }
                    catch (org.json.JSONException ignored) { }
                }
            }
        } finally { connection.disconnect(); }
    }

    private HttpURLConnection open(String method, String path) throws IOException {
        var connection = (HttpURLConnection) new URL("http://127.0.0.1:" + controller + "/" + path)
            .openConnection(Proxy.NO_PROXY);
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(500);
        connection.setReadTimeout(6500);
        connection.setRequestMethod(method);
        connection.setRequestProperty("Authorization", "Bearer " + secret);
        return connection;
    }

    JSONObject api(String method, String path, String data) throws Exception {
        var connection = open(method, path);
        try {
            if (data != null) {
                connection.setDoOutput(true);
                connection.setRequestProperty("Content-Type", "application/json");
                try (var output = connection.getOutputStream()) { output.write(data.getBytes(StandardCharsets.UTF_8)); }
            }
            int status = connection.getResponseCode();
            if (status == 204) return new JSONObject();
            if (status != 200) throw new IOException("Mihomo API " + status);
            try (var input = connection.getInputStream()) {
                return new JSONObject(new String(Profile.read(input), StandardCharsets.UTF_8));
            }
        } finally { connection.disconnect(); }
    }

    static JSONArray array(String... words) {
        JSONArray array = new JSONArray();
        for (String word : words) array.put(word);
        return array;
    }
}
