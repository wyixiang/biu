package net.personaltunnel.app;

import android.content.Context;
import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.StringReader;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.ByteBuffer;
import java.nio.charset.CodingErrorAction;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

final class AndroidRules {
    static final String IKER = "ikerRule", LOCAL = "rules", GLOBAL = "global", DIRECT = "direct";
    static final String SHARED = "rules/ikerRule.yaml";
    static final String GEO_IP = "GeoIP.dat", GEO_SITE = "GeoSite.dat";
    private static final String SOURCE = "https://raw.githubusercontent.com/wyixiang/ikerRule/main/" + SHARED;
    private static final int MAX_CONFIG_BYTES = 256 * 1024;
    private static final Object GEO_FILES = new Object();
    private static final List<String> LOCAL_RULES = Arrays.asList(
        "IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", "IP-CIDR,10.0.0.0/8,DIRECT,no-resolve",
        "IP-CIDR,172.16.0.0/12,DIRECT,no-resolve", "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve",
        "IP-CIDR6,::1/128,DIRECT,no-resolve", "IP-CIDR6,fc00::/7,DIRECT,no-resolve",
        "MATCH,Tunnel", "MATCH,REJECT");
    private static final List<String> TUNNEL_RULES = Arrays.asList("MATCH,Tunnel", "MATCH,REJECT");

    private AndroidRules() { }

    static synchronized String mode(Context context) {
        var preferences = context.getSharedPreferences("routing", Context.MODE_PRIVATE);
        String stored = preferences.getString("mode", null);
        if (known(stored)) return stored;

        String initial = Profile.file(context).exists() ? LOCAL : IKER;
        preferences.edit().putString("mode", initial).apply();
        return initial;
    }

    static synchronized void setMode(Context context, String mode) {
        if (!known(mode)) throw new IllegalArgumentException("不支持的路由策略。");
        context.getSharedPreferences("routing", Context.MODE_PRIVATE).edit().putString("mode", mode).apply();
    }

    static boolean known(String mode) {
        return IKER.equals(mode) || LOCAL.equals(mode) || GLOBAL.equals(mode) || DIRECT.equals(mode);
    }

    static Map<String, List<String>> available(Context context) throws IOException {
        var result = new LinkedHashMap<String, List<String>>();
        result.put(GLOBAL, TUNNEL_RULES);
        result.put(DIRECT, Collections.singletonList("MATCH,DIRECT"));
        result.put(LOCAL, LOCAL_RULES);
        installGeoData(context);
        result.put(IKER, load(context).rules);
        return result;
    }

    static List<String> rules(Context context, String mode) throws IOException {
        switch (mode) {
            case IKER: return load(context).rules;
            case LOCAL: return LOCAL_RULES;
            case GLOBAL: return TUNNEL_RULES;
            case DIRECT: return Collections.singletonList("MATCH,DIRECT");
            default: throw new IllegalArgumentException("不支持的路由策略。");
        }
    }

    static String sharedText(Context context) throws IOException { return load(context).text; }

    static int install(Context context, InputStream input) throws Exception {
        byte[] data = readConfig(input);
        var candidate = parse(data);
        installGeoData(context);
        Core.checkRules(context, candidate.rules);
        File destination = cache(context);
        File directory = destination.getParentFile();
        if (!directory.isDirectory() && !directory.mkdirs()) throw new IOException("无法创建规则目录。");
        File temporary = File.createTempFile("iker-", ".yaml", directory);
        try {
            Files.write(temporary.toPath(), data);
            Files.move(temporary.toPath(), destination.toPath(),
                StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
        } finally { temporary.delete(); }
        return candidate.rules.size();
    }

    static int download(Context context) throws Exception {
        var connection = (HttpURLConnection) new URL(SOURCE).openConnection();
        try {
            connection.setInstanceFollowRedirects(false);
            connection.setConnectTimeout(10000);
            connection.setReadTimeout(10000);
            connection.setRequestProperty("User-Agent", "PersonalTunnel-Android");
            if (connection.getResponseCode() != 200)
                throw new IOException("公开规则仓库暂时不可读。");
            if (connection.getContentLengthLong() > MAX_CONFIG_BYTES)
                throw new IOException("ikerRule 配置超过 256 KiB。");
            try (var input = connection.getInputStream()) { return install(context, input); }
        } finally { connection.disconnect(); }
    }

    static void installGeoData(Context context) throws IOException {
        synchronized (GEO_FILES) {
            installAsset(context, GEO_IP);
            installAsset(context, GEO_SITE);
        }
    }

    private static void installAsset(Context context, String name) throws IOException {
        File target = new File(context.getFilesDir(), name);
        if (target.isFile() && target.length() > 0) return;
        File staging = File.createTempFile("geodata-", ".dat", context.getFilesDir());
        try (var input = packagedAsset(context, name)) {
            if (Files.copy(input, staging.toPath(), StandardCopyOption.REPLACE_EXISTING) <= 0)
                throw new IOException("内置 Geo 数据不完整。");
            Files.move(staging.toPath(), target.toPath(), StandardCopyOption.REPLACE_EXISTING,
                StandardCopyOption.ATOMIC_MOVE);
        } finally { staging.delete(); }
    }

    private static File cache(Context context) { return new File(context.getFilesDir(), SHARED); }

    private static RulesFile load(Context context) throws IOException {
        File cached = cache(context);
        if (cached.isFile()) {
            try (var input = Files.newInputStream(cached.toPath())) { return parse(readConfig(input)); }
            catch (IOException ignored) { }
        }
        try (var input = packagedAsset(context, SHARED)) { return parse(readConfig(input)); }
    }

    static InputStream packagedAsset(Context context, String name) throws IOException {
        String resource = SHARED.equals(name) ? "iker_rule" : GEO_IP.equals(name) ? "geoip" : "geosite";
        int id = context.getResources().getIdentifier(resource, "raw", context.getPackageName());
        if (id == 0) throw new IOException("安装包缺少内置资源 " + name);
        return context.getResources().openRawResource(id);
    }

    private static byte[] readConfig(InputStream input) throws IOException {
        var output = new ByteArrayOutputStream();
        byte[] buffer = new byte[8192];
        for (int count; (count = input.read(buffer)) != -1;) {
            if (count > MAX_CONFIG_BYTES - output.size()) throw new IOException("ikerRule 配置超过 256 KiB。");
            output.write(buffer, 0, count);
        }
        return output.toByteArray();
    }

    private static RulesFile parse(byte[] bytes) throws IOException {
        String text = StandardCharsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString();
        if (text.startsWith("\uFEFF")) text = text.substring(1);
        var rules = new ArrayList<String>();
        int lineNumber = 0;
        boolean header = false, marker = false, proxyFallback = false, rejectFallback = false;
        try (var lines = new BufferedReader(new StringReader(text))) {
            for (String raw; (raw = lines.readLine()) != null;) {
                lineNumber++;
                String line = raw.replaceFirst("[ \t]+$", "");
                if ("  # personal-overrides".equals(line)) {
                    if (!header || marker || proxyFallback) throw invalid(lineNumber);
                    marker = true;
                    continue;
                }
                if (line.trim().isEmpty() || line.trim().startsWith("#")) continue;
                if (!header && "rules:".equals(line)) {
                    header = true;
                    continue;
                }
                if (!header || !line.startsWith("  - '") || !line.endsWith("'")) throw invalid(lineNumber);
                String value = line.substring(5, line.length() - 1);
                if (value.indexOf('\'') >= 0 || value.chars().anyMatch(Character::isISOControl)) throw invalid(lineNumber);
                if ("MATCH,PROXY".equals(value) && marker && !proxyFallback) {
                    proxyFallback = true;
                    rules.add("MATCH,Tunnel");
                } else if ("MATCH,REJECT".equals(value) && proxyFallback && !rejectFallback) {
                    rejectFallback = true;
                    rules.add(value);
                } else if (!proxyFallback) {
                    String[] fields = value.split(",", -1);
                    if (!valid(fields)) throw invalid(lineNumber);
                    if ("PROXY".equals(fields[2])) fields[2] = "Tunnel";
                    rules.add(String.join(",", fields));
                } else throw invalid(lineNumber);
            }
        }
        if (!rejectFallback) throw new IOException("ikerRule 缺少本机例外标记或末尾规则。");
        return new RulesFile(text, Collections.unmodifiableList(rules));
    }

    private static boolean valid(String[] fields) {
        if (fields.length < 3 || fields.length > 4) return false;
        for (String field : fields) if (field.isEmpty() || !field.equals(field.trim())) return false;
        if (!"PROXY".equals(fields[2]) && !"DIRECT".equals(fields[2]) && !"REJECT".equals(fields[2])) return false;
        boolean ip = "GEOIP".equals(fields[0]) || "IP-CIDR".equals(fields[0]) || "IP-CIDR6".equals(fields[0]);
        if (fields.length == 4 && !(ip && "no-resolve".equals(fields[3]))) return false;
        return Arrays.asList("DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "DOMAIN-REGEX", "GEOSITE",
            "GEOIP", "IP-CIDR", "IP-CIDR6").contains(fields[0]);
    }

    private static IOException invalid(int line) { return new IOException("ikerRule 第 " + line + " 行格式无效。"); }

    private static final class RulesFile {
        final String text;
        final List<String> rules;

        RulesFile(String text, List<String> rules) {
            this.text = text;
            this.rules = rules;
        }
    }
}
