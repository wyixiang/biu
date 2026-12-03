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

    static synchronized File latestFile(Context context) {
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

    static int save(Context context, byte[] data) throws Exception {
        File pending = File.createTempFile("profile-", ".yaml", context.getFilesDir());
        try {
            Files.write(pending.toPath(), data);
            int count;
            try (Core validation = new Core(context, pending, null)) { count = validation.nodes().size() - 1; }
            synchronized (Profile.class) {
                var current = TunnelService.status;
                if (current.connected || current.connecting || pendingFile(context).exists())
                    move(pending, pendingFile(context));
                else move(pending, file(context));
            }
            return count;
        } finally { pending.delete(); }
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
