package net.personaltunnel.app;

import android.content.Context;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.security.KeyStore;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import org.json.JSONArray;
import org.json.JSONException;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class Profile {
    static final int LIMIT = 4 * 1024 * 1024;
    static final String KEY = "PersonalTunnel subscription";

    static File file(Context context) {
        return new File(context.getFilesDir(), "nodes.yaml");
    }

    private static File pendingFile(Context context) {
        return new File(context.getFilesDir(), "nodes-next.yaml");
    }

    static File latestFile(Context context) {
        File pending = pendingFile(context);
        return pending.exists() ? pending : file(context);
    }

    static synchronized void activatePending(Context context) throws IOException {
        File pending = pendingFile(context);
        if (pending.exists()) move(pending, file(context));
    }

    static byte[] read(InputStream input) throws IOException {
        var output = new ByteArrayOutputStream();
        byte[] data = new byte[8192];
        for (int n; (n = input.read(data)) >= 0;) {
            if (output.size() + n > LIMIT) throw new IOException("订阅文件超过 4 MB。");
            output.write(data, 0, n);
        }
        return output.toByteArray();
    }

    static byte[] download(String text) throws Exception { return fetch(text).data; }

    static final class Download {
        final byte[] data;
        final String usageHeader;

        Download(byte[] data, String usageHeader) {
            this.data = data;
            this.usageHeader = usageHeader;
        }
    }

    static Download fetch(String text) throws Exception {
        URL url = new URL(text.trim());
        for (int hop = 0; hop < 5; hop++) {
            if (!"https".equals(url.getProtocol()) || url.getUserInfo() != null)
                throw new IllegalArgumentException("请输入 HTTPS 订阅地址。");
            var connection = (HttpURLConnection) url.openConnection();
            try {
                connection.setInstanceFollowRedirects(false);
                connection.setConnectTimeout(10000);
                connection.setReadTimeout(10000);
                connection.setRequestProperty("User-Agent", "Clash.Meta/1.19.34");
                int status = connection.getResponseCode();
                if (status >= 300 && status < 400 && connection.getHeaderField("Location") != null) {
                    url = new URL(url, connection.getHeaderField("Location"));
                    continue;
                }
                if (status != 200) throw new IOException("下载失败：HTTP " + status);
                if (connection.getContentLengthLong() > LIMIT) throw new IOException("订阅文件超过 4 MB。");
                var usage = new ArrayList<String>();
                for (var header : connection.getHeaderFields().entrySet())
                    if ("Subscription-Userinfo".equalsIgnoreCase(header.getKey()) && header.getValue() != null)
                        usage.addAll(header.getValue());
                try (var input = connection.getInputStream()) {
                    return new Download(read(input), usage.isEmpty() ? null : String.join(";", usage));
                }
            } finally { connection.disconnect(); }
        }
        throw new IOException("订阅跳转次数过多。");
    }

    static final class Update {
        final List<String> nodes;
        final int added, removed;
        final boolean pending;

        Update(List<String> nodes, List<String> previous, boolean pending) {
            this.nodes = nodes;
            this.pending = pending;
            var currentNames = new HashSet<>(nodes);
            var previousNames = new HashSet<>(previous);
            currentNames.remove(Core.AUTOMATIC);
            previousNames.remove(Core.AUTOMATIC);
            added = (int) currentNames.stream().filter(name -> !previousNames.contains(name)).count();
            removed = (int) previousNames.stream().filter(name -> !currentNames.contains(name)).count();
        }

        String summary() {
            return "订阅已刷新 · " + (nodes.size() - 1) + " 个节点 · 新增 " + added + " · 移除 " + removed
                + (pending ? " · 下次连接生效" : "");
        }
    }

    static Update save(Context context, byte[] data) throws Exception {
        File staged = File.createTempFile("profile-", ".yaml", context.getFilesDir());
        try {
            Files.write(staged.toPath(), data);
            List<String> nodes;
            try (Core validation = new Core(context, staged, null)) {
                nodes = Collections.unmodifiableList(validation.nodes());
            }
            if (nodes.size() < 2) throw new IOException("订阅没有可用节点。");
            return TunnelService.installSubscription(context, staged, nodes);
        } finally { staged.delete(); }
    }

    static synchronized Update install(Context context, File staged, List<String> nodes, List<String> previous,
                                       Core session, String oldMember, String nextMember) throws Exception {
        var target = file(context);
        var priorReport = NodeLatencyCheck.report(latestFile(context));
        File backup = null;
        boolean restoreFailed = false;
        try {
            if (session != null) {
                backup = File.createTempFile("profile-rollback-", ".yaml", context.getFilesDir());
                Files.copy(target.toPath(), backup.toPath(), StandardCopyOption.REPLACE_EXISTING);
            }
            move(staged, pendingFile(context));
            activatePending(context);
            try {
                if (session != null) {
                    if (!session.reloadNodes().equals(nodes)) throw new IOException("刷新后的节点与订阅不一致。");
                    if (!nextMember.isEmpty() && !nextMember.equals(oldMember)) session.select(nextMember);
                }
            } catch (Exception | LinkageError error) {
                try {
                    move(backup, target);
                    session.reloadNodes();
                    if (!oldMember.isEmpty()) session.select(oldMember);
                } catch (Exception | LinkageError rollback) {
                    restoreFailed = true;
                    error.addSuppressed(rollback);
                }
                throw error;
            }
            rememberNodes(context, target, nodes);
            NodeLatencyCheck.refreshProfile(target, nodes, priorReport);
            return new Update(nodes, previous, false);
        } finally { if (backup != null && !restoreFailed) backup.delete(); }
    }

    static synchronized Update stage(Context context, File staged, List<String> nodes, List<String> previous) throws IOException {
        var pending = pendingFile(context);
        move(staged, pending);
        rememberNodes(context, pending, nodes);
        return new Update(nodes, previous, true);
    }

    private static String stamp(File file) { return file.getName() + "/" + file.lastModified() + "/" + file.length(); }

    static List<String> rememberedNodes(Context context, File file) {
        var prefs = context.getSharedPreferences("subscription-nodes", Context.MODE_PRIVATE);
        if (!file.isFile() || !stamp(file).equals(prefs.getString("profile", ""))) return Collections.emptyList();
        try {
            var saved = new JSONArray(prefs.getString("nodes", "[]"));
            var nodes = new ArrayList<String>(saved.length());
            for (int i = 0; i < saved.length(); i++) nodes.add(saved.getString(i));
            return Collections.unmodifiableList(nodes);
        } catch (JSONException ignored) { return Collections.emptyList(); }
    }

    static void rememberNodes(Context context, File file, List<String> nodes) {
        context.getSharedPreferences("subscription-nodes", Context.MODE_PRIVATE).edit()
            .putString("profile", stamp(file)).putString("nodes", new JSONArray(nodes).toString()).apply();
    }

    static List<String> loadNodes(Context context) throws Exception {
        var profile = latestFile(context);
        var saved = rememberedNodes(context, profile);
        if (!saved.isEmpty() || !profile.isFile()) return saved;
        String before = stamp(profile);
        try (Core validation = new Core(context, profile, null)) {
            var nodes = Collections.unmodifiableList(validation.nodes());
            synchronized (Profile.class) {
                if (!profile.equals(latestFile(context)) || !before.equals(stamp(profile)))
                    return rememberedNodes(context, latestFile(context));
                rememberNodes(context, profile, nodes);
            }
            return nodes;
        }
    }

    private static void move(File source, File target) throws IOException {
        Files.move(source.toPath(), target.toPath(), StandardCopyOption.REPLACE_EXISTING,
            StandardCopyOption.ATOMIC_MOVE);
    }

    static SecretKey key() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.containsAlias(KEY)) return (SecretKey) store.getKey(KEY, null);
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(KEY, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());
        return generator.generateKey();
    }

    static File subscription(Context context) { return new File(context.getFilesDir(), "subscription.bin"); }

    static void remember(Context context, String value) throws Exception {
        File target = subscription(context);
        if (value.isEmpty()) { Files.deleteIfExists(target.toPath()); return; }
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, key());
        byte[] iv = cipher.getIV();
        var output = new ByteArrayOutputStream();
        output.write(iv);
        output.write(cipher.doFinal(value.getBytes(java.nio.charset.StandardCharsets.UTF_8)));
        File pending = File.createTempFile("subscription-", ".bin", context.getFilesDir());
        try {
            Files.write(pending.toPath(), output.toByteArray());
            Files.move(pending.toPath(), target.toPath(), StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
        } finally { pending.delete(); }
    }

    static String saved(Context context) throws Exception {
        File target = subscription(context);
        if (!target.exists()) return "";
        byte[] content = Files.readAllBytes(target.toPath());
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(128, Arrays.copyOf(content, 12)));
        return new String(cipher.doFinal(content, 12, content.length - 12), java.nio.charset.StandardCharsets.UTF_8);
    }
}
