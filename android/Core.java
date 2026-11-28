package net.personaltunnel.app;

import android.content.Context;
import android.os.ParcelFileDescriptor;
import com.sun.jna.Library;
import com.sun.jna.Native;
import com.sun.jna.Pointer;
import com.sun.jna.StringArray;
import com.sun.jna.ptr.IntByReference;
import com.sun.jna.ptr.PointerByReference;
import java.io.File;
import java.io.IOException;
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
import java.util.List;
import org.json.JSONArray;
import org.json.JSONObject;

final class Core implements AutoCloseable {
    static final String PROBE = "https://www.gstatic.com/generate_204";
    static final int TUN_FD = 198;
    static final String AUTOMATIC = "Automatic";
    final String secret;
    final int controller;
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
        File executable = new File(context.getApplicationInfo().nativeLibraryDir, "libmihomo.so");
        if (!executable.canExecute()) throw new IOException("缺少 Android Mihomo 内核。");
        File home = context.getFilesDir();
        byte[] random = new byte[24];
        new SecureRandom().nextBytes(random);
        secret = android.util.Base64.encodeToString(random, android.util.Base64.NO_WRAP);
        try (ServerSocket listener = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"))) {
            controller = listener.getLocalPort();
        }

        File config = File.createTempFile("runtime-", ".json", home);
        try {
            Files.write(config.toPath(), config(profile.getName(), tun != null).getBytes(StandardCharsets.UTF_8));
            spawn(executable, home, config, tun);
            for (int i = 0; i < 55; i++) {
                if (!alive()) break;
                try {
                    if (nodes().size() < 2) throw new IllegalArgumentException("没有读取到节点。请导入 ClashMeta YAML。");
                    return;
                } catch (IOException ignored) {
                    Thread.sleep(150);
                }
            }
            throw new IOException("Mihomo 未就绪，请检查配置和 VPN 权限。");
        } catch (Exception | LinkageError e) {
            close();
            throw e;
        } finally {
            config.delete();
        }
    }

    void spawn(File executable, File home, File config, ParcelFileDescriptor tun) throws IOException {
        var libc = libc();
        var actions = new PointerByReference();
        checked(libc.posix_spawn_file_actions_init(actions));
        try {
            if (tun != null)
                checked(libc.posix_spawn_file_actions_adddup2(actions, tun.getFd(), TUN_FD));
            checked(libc.posix_spawn_file_actions_addopen(actions, 0, "/dev/null", 0, 0));
            checked(libc.posix_spawn_file_actions_addopen(actions, 1, "/dev/null", 1, 0));
            checked(libc.posix_spawn_file_actions_addopen(actions, 2, "/dev/null", 1, 0));
            var child = new IntByReference();
            var args = new StringArray(new String[]{executable.getPath(), "-d", home.getPath(), "-f", config.getPath()});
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
        if (pid == 0) return false;
        int result = libc().waitpid(pid, new IntByReference(), 1);
        if (result == pid) pid = 0;
        return pid != 0;
    }

    @Override public synchronized void close() {
        if (!alive()) return;
        libc().kill(pid, 9);
        var status = new IntByReference();
        while (libc().waitpid(pid, status, 0) < 0 && Native.getLastError() == 4) { }
        pid = 0;
    }

    String config(String profile, boolean tun) throws Exception {
        JSONObject value = new JSONObject();
        value.put("allow-lan", false).put("bind-address", "127.0.0.1");
        value.put("external-controller", "127.0.0.1:" + controller).put("secret", secret);
        value.put("mode", "rule").put("log-level", "error").put("ipv6", true);
        value.put("profile", new JSONObject().put("store-selected", false));
        value.put("proxy-providers", new JSONObject().put("profile",
            new JSONObject().put("type", "file").put("path", profile)));
        value.put("proxy-groups", new JSONArray().put(
            new JSONObject().put("name", "Tunnel").put("type", "select")
                .put("proxies", array(AUTOMATIC)).put("use", array("profile"))).put(
            new JSONObject().put("name", AUTOMATIC).put("type", "url-test")
                .put("use", array("profile")).put("url", PROBE).put("interval", 600).put("tolerance", 50)));
        value.put("rules", array("IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", "IP-CIDR,10.0.0.0/8,DIRECT,no-resolve",
            "IP-CIDR,172.16.0.0/12,DIRECT,no-resolve", "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve",
            "IP-CIDR6,::1/128,DIRECT,no-resolve", "IP-CIDR6,fc00::/7,DIRECT,no-resolve", "MATCH,Tunnel"));
        if (tun) {
            value.put("tun", new JSONObject().put("enable", true).put("stack", "gvisor")
                .put("file-descriptor", TUN_FD).put("auto-route", false).put("auto-detect-interface", false)
                .put("inet4-address", array("172.19.0.1/30")).put("inet6-address", array("fdfe:dcba:9876::1/126"))
                .put("mtu", 1500).put("dns-hijack", array("any:53", "tcp://any:53")));
            value.put("dns", new JSONObject().put("enable", true).put("ipv6", true).put("enhanced-mode", "fake-ip")
                .put("nameserver", array("https://1.1.1.1/dns-query", "https://223.5.5.5/dns-query")));
        }
        return value.toString();
    }

    List<String> nodes() throws Exception {
        JSONArray values = api("GET", "proxies/Tunnel", null).getJSONArray("all");
        List<String> result = new ArrayList<>();
        for (int i = 0; i < values.length(); i++) {
            String name = values.getString(i);
            if (!"COMPATIBLE".equals(name)) result.add(name);
        }
        return result;
    }

    void select(String node) throws Exception {
        api("PUT", "proxies/Tunnel", new JSONObject().put("name", node).toString());
    }

    int delay() throws Exception {
        return api("GET", "proxies/Tunnel/delay?timeout=5000&url=" + URLEncoder.encode(PROBE, "UTF-8"), null)
            .getInt("delay");
    }

    JSONObject api(String method, String path, String data) throws Exception {
        var connection = (HttpURLConnection) new URL("http://127.0.0.1:" + controller + "/" + path)
            .openConnection(Proxy.NO_PROXY);
        try {
            connection.setInstanceFollowRedirects(false);
            connection.setConnectTimeout(500);
            connection.setReadTimeout(6500);
            connection.setRequestMethod(method);
            connection.setRequestProperty("Authorization", "Bearer " + secret);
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
