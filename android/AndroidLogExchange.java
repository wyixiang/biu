package net.personaltunnel.app;

import android.content.Context;
import android.net.Uri;
import android.util.JsonReader;
import android.util.JsonToken;
import android.util.JsonWriter;
import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.FilterInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.io.OutputStreamWriter;
import java.net.InetAddress;
import java.nio.charset.StandardCharsets;
import java.time.LocalDate;
import java.time.ZoneOffset;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.UUID;
import java.util.regex.Pattern;
import org.json.JSONException;
import org.json.JSONObject;

final class AndroidLogExchange {
    private static final String PREFIX = "route-summary-";
    private static final String FILE_PREFIX = "routing-";
    private static final int MAX_DAYS = 14, MAX_ROWS = 40000, MAX_LOG_BYTES = 8 * 1024 * 1024;
    private static final int MAX_SUMMARY_BYTES = 16 * 1024 * 1024, MAX_ROW_SAMPLES = 1000000;
    private static final Pattern ID = Pattern.compile("[a-f0-9]{32}");
    private static final Pattern SUCCESS = Pattern.compile(
        "^\\[(?:TCP|UDP)\\] .+? --> (\\S+) match ([A-Za-z0-9]+)(?:\\(([^)]{0,253})\\))? using (DIRECT|Tunnel|REJECT)(?=\\[|$)");
    private static final Pattern FAILURE = Pattern.compile(
        "^\\[(?:TCP|UDP)\\] dial (DIRECT|Tunnel|REJECT) \\(match ([A-Za-z0-9]+)/([^)]{0,253})\\) .+? --> (\\S+) error:");
    private static final Pattern IPV6 = Pattern.compile("[a-fA-F0-9:.]+");
    private static final Pattern LABEL = Pattern.compile("[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?");
    private static final Pattern TLD = Pattern.compile("[a-z]{2,63}|xn--[a-z0-9-]{2,59}");
    private static final Set<String> PRIVATE_SUFFIXES = new HashSet<>(Arrays.asList(
        "alt", "arpa", "corp", "example", "home", "internal", "intranet", "invalid", "lan", "local",
        "localdomain", "localnet", "localhost", "onion", "test"));
    private static final Set<String> RULES = new HashSet<>(Arrays.asList(
        "AND", "DOMAIN", "DOMAINKEYWORD", "DOMAINREGEX", "DOMAINSUFFIX", "DOMAINWILDCARD", "FINAL",
        "GEOIP", "GEOSITE", "IPCIDR", "IPCIDR6", "IPASN", "IPSUFFIX", "MATCH", "NETWORK", "NOT", "OR", "RULESET"));
    private static final int[][] NON_PUBLIC_IPV4 = {
        {0x00000000, 8}, {0x0a000000, 8}, {0x64400000, 10}, {0x7f000000, 8},
        {0xa9fe0000, 16}, {0xac100000, 12}, {0xc0000000, 24}, {0xc0000200, 24},
        {0xc0586300, 24}, {0xc0a80000, 16}, {0xc6120000, 15}, {0xc6336400, 24},
        {0xcb007100, 24}, {0xe0000000, 3}
    };

    private static final Set<Observation> seen = new HashSet<>();
    private static long bucket = -1, currentBytes;
    private static File currentFile;

    static String captureLine(Context context, String line, String policy) {
        if (line == null || line.length() > 8192) return null;
        var good = SUCCESS.matcher(line);
        String target, rule, route, value;
        boolean failed;
        String errorCategory = "";
        if (good.find()) {
            target = hostFromEndpoint(good.group(1));
            rule = good.group(2);
            value = good.group(3);
            route = good.group(4);
            failed = false;
        } else {
            var bad = FAILURE.matcher(line);
            if (!bad.find()) return null;
            route = bad.group(1);
            rule = bad.group(2);
            value = bad.group(3);
            target = hostFromEndpoint(bad.group(4));
            failed = true;
            errorCategory = failureCategory(line.substring(bad.end()));
        }
        if (privateMatch(rule, value)) return null;
        var event = Observation.of(target, rule, "Tunnel".equals(route) ? "PROXY" : route, failed ? "failed" : "connected");
        if (event == null) return null;
        if ("ikerRule".equals(policy)) append(context, event, errorCategory);
        return event.target + " · " + event.rule + " · " + event.route + (failed ? " · " + failureLabel(errorCategory) : "");
    }

    static String failureCategory(String detail) {
        String error = detail.toLowerCase(Locale.ROOT);
        if (error.contains("dns") || error.contains("resolve") || error.contains("lookup") ||
            error.contains("no such host")) return "dns";
        if (error.contains("tls") || error.contains("ssl") || error.contains("x509") ||
            error.contains("certificate")) return "tls";
        if (error.contains("timeout") || error.contains("timed out") ||
            error.contains("deadline exceeded")) return "timeout";
        if (error.contains("unreachable") || error.contains("no route")) return "unreachable";
        if (error.contains("refused")) return "connection_refused";
        if (error.contains("reset")) return "connection_reset";
        if (error.contains("eof") || error.contains("broken pipe")) return "connection_closed";
        return "unknown";
    }

    private static String failureLabel(String category) {
        switch (category) {
            case "dns": return "DNS 解析失败";
            case "tls": return "TLS 失败";
            case "timeout": return "连接超时";
            case "unreachable": return "网络不可达";
            case "connection_refused": return "连接被拒绝";
            case "connection_reset":
            case "connection_closed": return "连接被关闭";
            default: return "连接失败";
        }
    }

    static void capture(Context context, String target, String rule, String route, String outcome, String policy) {
        if (!"ikerRule".equals(policy)) return;
        var event = Observation.of(target, rule, route, outcome);
        if (event != null) append(context, event, "");
    }

    private static synchronized void append(Context context, Observation event, String errorCategory) {
        var directory = directory(context);
        var today = today();
        var file = log(directory, today);
        long currentBucket = System.currentTimeMillis() / 30000;
        if (!file.equals(currentFile)) {
            if (!directory.isDirectory() && !directory.mkdirs()) return;
            currentFile = file;
            seen.clear();
            currentBytes = file.length();
            prune(directory, today);
        }
        if (bucket != currentBucket) { seen.clear(); bucket = currentBucket; }
        if (currentBytes >= MAX_LOG_BYTES || seen.size() >= 4096 || !seen.add(event)) return;
        try {
            var json = event.json();
            if (!errorCategory.isEmpty()) json.put("errorCategory", errorCategory);
            byte[] line = (json + "\n").getBytes(StandardCharsets.UTF_8);
            try (var output = new FileOutputStream(file, true)) { output.write(line); }
            currentBytes += line.length;
        } catch (IOException | JSONException | SecurityException ignored) { seen.remove(event); }
    }

    private static void prune(File directory, LocalDate day) {
        var files = directory.listFiles((dir, name) -> name.matches("routing-\\d{4}-\\d{2}-\\d{2}\\.jsonl"));
        if (files == null) return;
        for (File file : files) {
            String name = file.getName();
            try {
                if (!LocalDate.parse(name.substring(FILE_PREFIX.length(), name.length() - 6)).isAfter(day.minusDays(MAX_DAYS)))
                    file.delete();
            } catch (RuntimeException ignored) { }
        }
    }

    static synchronized String fileName(Context context) throws IOException {
        return PREFIX + machineId(context) + ".json";
    }

    private static String machineId(Context context) throws IOException {
        var store = context.getSharedPreferences("route_summary", Context.MODE_PRIVATE);
        String value = store.getString("machineId", "");
        if (ID.matcher(value).matches()) return value;
        value = UUID.randomUUID().toString().replace("-", "");
        if (!store.edit().putString("machineId", value).commit()) throw new IOException("无法保存本机摘要标识。");
        return value;
    }

    static void export(Context context, OutputStream output, int days) throws IOException {
        checkDays(days);
        String id;
        synchronized (AndroidLogExchange.class) { id = machineId(context); }
        var now = today();
        var rows = new ArrayList<Row>();
        for (int i = days - 1; i >= 0; i--) {
            var day = now.minusDays(i);
            var path = log(directory(context), day);
            if (!path.isFile()) continue;
            Map<Observation, Integer> counts = new HashMap<>();
            try (var input = new BufferedReader(new InputStreamReader(new FileInputStream(path), StandardCharsets.UTF_8))) {
                String line;
                while ((line = input.readLine()) != null) {
                    if (line.length() > 4096) continue;
                    try {
                        var json = new JSONObject(line);
                        var entry = Observation.of(json.optString("target"), json.optString("rule"),
                            json.optString("route"), json.optString("outcome"));
                        if (entry != null) counts.merge(entry, 1, Integer::sum);
                    } catch (JSONException ignored) { }
                    if (rows.size() + counts.size() > MAX_ROWS) throw new IOException("摘要条目过多，请缩小日期范围。");
                }
            }
            counts.entrySet().stream().sorted(Map.Entry.comparingByKey(Observation.ORDER))
                .forEach(entry -> rows.add(new Row(day, entry.getKey(), entry.getValue())));
        }
        var writer = new JsonWriter(new OutputStreamWriter(output, StandardCharsets.UTF_8));
        writer.beginObject().name("version").value(1).name("machineId").value(id).name("rows").beginArray();
        for (Row row : rows) {
            writer.beginObject().name("day").value(row.day.toString());
            writer.name("target").value(row.event.target).name("rule").value(row.event.rule);
            writer.name("route").value(row.event.route).name("outcome").value(row.event.outcome);
            writer.name("samples").value(row.samples).endObject();
        }
        writer.endArray().endObject();
        writer.flush();
    }

    static String merge(Context context, List<Uri> files, int days) throws IOException {
        checkDays(days);
        if (files.size() > 50) throw new IOException("一次最多合并 50 份摘要。");
        var now = today();
        var first = now.minusDays(days - 1);
        var resolver = context.getContentResolver();
        var machines = new HashMap<String, Machine>();
        int ignored = 0, duplicates = 0, savedRows = 0;
        for (Uri uri : files) {
            try (var input = resolver.openInputStream(uri)) {
                if (input == null) throw new IOException("无法读取摘要。");
                var machine = readMachine(input, first, now);
                var previous = machines.get(machine.id);
                if (previous != null) duplicates++;
                if (previous == null || machine.lastDay > previous.lastDay ||
                    (machine.lastDay == previous.lastDay && machine.samples > previous.samples)) {
                    savedRows += machine.rows.size() - (previous == null ? 0 : previous.rows.size());
                    machines.put(machine.id, machine);
                }
            } catch (IOException | IllegalArgumentException | IllegalStateException | SecurityException ignoredFile) { ignored++; }
            if (savedRows > MAX_ROWS * 2) throw new IOException("设备摘要过多，请缩小日期范围。");
        }
        var counts = new HashMap<Observation, Summary>();
        int participated = 0;
        long sampleCount = 0;
        int usedDates = 0;
        for (Machine machine : machines.values()) {
            if (machine.rows.isEmpty()) continue;
            participated++;
            sampleCount += machine.samples;
            for (Map.Entry<Observation, Summary> pair : machine.rows.entrySet()) {
                var total = counts.computeIfAbsent(pair.getKey(), key -> new Summary());
                total.samples += pair.getValue().samples;
                total.days |= pair.getValue().days;
                usedDates |= pair.getValue().days;
                total.machines++;
            }
            if (counts.size() > MAX_ROWS) throw new IOException("合并条目过多，请缩小日期范围。");
        }
        var result = new StringBuilder().append(participated).append(" 台设备 · ")
            .append(Integer.bitCount(usedDates)).append(" 天有记录 · ").append(sampleCount).append(" 条样本");
        if (ignored + duplicates > 0) result.append("\n忽略 ").append(ignored).append(" 份无效文件 · ")
            .append(duplicates).append(" 份重复设备摘要");
        counts.entrySet().stream().sorted(Comparator.<Map.Entry<Observation, Summary>>comparingLong(x -> -x.getValue().samples)
            .thenComparing(Map.Entry::getKey, Observation.ORDER)).limit(60).forEach(entry -> {
                var key = entry.getKey();
                var row = entry.getValue();
                result.append("\n\n").append(key.target).append("\n").append(key.rule).append(" · ").append(key.route)
                    .append(" · ").append("failed".equals(key.outcome) ? "失败" : "成功").append(" · ")
                    .append(row.samples).append(" 条 / ").append(row.machines).append(" 台 / ")
                    .append(Integer.bitCount(row.days)).append(" 天");
            });
        if (counts.size() > 60) result.append("\n\n显示前 60 项，共 ").append(counts.size()).append(" 项。");
        return result.toString();
    }

    private static Machine readMachine(InputStream input, LocalDate first, LocalDate last) throws IOException {
        try (var reader = new JsonReader(new InputStreamReader(new BoundedInput(input), StandardCharsets.UTF_8))) {
            int version = 0;
            String id = null;
            Map<Observation, Summary> rows = null;
            int lastDay = -1;
            long samples = 0;
            reader.beginObject();
            while (reader.hasNext()) {
                switch (reader.nextName()) {
                    case "version": version = reader.nextInt(); break;
                    case "machineId": id = reader.nextString(); break;
                    case "rows":
                        if (rows != null) throw badSummary();
                        rows = new HashMap<>();
                        var usedDates = new HashMap<Observation, Integer>();
                        reader.beginArray();
                        int count = 0;
                        while (reader.hasNext()) {
                            if (++count > MAX_ROWS) throw badSummary();
                            var row = readRow(reader);
                            boolean inWindow = !row.day.isBefore(first) && !row.day.isAfter(last);
                            if (!inWindow) continue;
                            int offset = (int)(row.day.toEpochDay() - first.toEpochDay());
                            int mask = 1 << offset;
                            int previous = usedDates.getOrDefault(row.event, 0);
                            if ((previous & mask) != 0) throw badSummary();
                            usedDates.put(row.event, previous | mask);
                            var summary = rows.computeIfAbsent(row.event, key -> new Summary());
                            summary.samples += row.samples;
                            summary.days |= mask;
                            samples += row.samples;
                            lastDay = Math.max(lastDay, offset);
                        }
                        reader.endArray();
                        break;
                    default: reader.skipValue();
                }
            }
            reader.endObject();
            if (version != 1 || id == null || !ID.matcher(id).matches() || rows == null ||
                reader.peek() != JsonToken.END_DOCUMENT) throw badSummary();
            return new Machine(id, rows, lastDay, samples);
        }
    }

    private static Row readRow(JsonReader reader) throws IOException {
        String date = null, target = null, rule = null, route = null, outcome = null;
        int samples = 0;
        reader.beginObject();
        while (reader.hasNext()) {
            switch (reader.nextName()) {
                case "day": date = reader.nextString(); break;
                case "target": target = reader.nextString(); break;
                case "rule": rule = reader.nextString(); break;
                case "route": route = reader.nextString(); break;
                case "outcome": outcome = reader.nextString(); break;
                case "samples": samples = reader.nextInt(); break;
                default: reader.skipValue();
            }
        }
        reader.endObject();
        var event = Observation.of(target, rule, route, outcome);
        if (date == null || date.length() != 10 || event == null || samples < 1 || samples > MAX_ROW_SAMPLES) throw badSummary();
        try { return new Row(LocalDate.parse(date), event, samples); }
        catch (java.time.DateTimeException ignored) { throw badSummary(); }
    }

    private static IOException badSummary() { return new IOException("路由摘要格式无效。"); }
    private static void checkDays(int days) throws IOException {
        if (days < 1 || days > MAX_DAYS) throw new IOException("请选择 1 到 14 天的路由摘要。");
    }
    private static LocalDate today() { return LocalDate.now(ZoneOffset.UTC); }
    private static File directory(Context context) { return new File(context.getFilesDir(), "routing-logs"); }
    private static File log(File directory, LocalDate day) { return new File(directory, FILE_PREFIX + day + ".jsonl"); }

    private static String hostFromEndpoint(String endpoint) {
        int split = endpoint.lastIndexOf(':');
        if (split < 1 || split == endpoint.length() - 1) return null;
        try {
            int port = Integer.parseInt(endpoint.substring(split + 1));
            if (port < 0 || port > 65535) return null;
        } catch (NumberFormatException ignored) { return null; }
        String target = endpoint.substring(0, split);
        return target.startsWith("[") && target.endsWith("]") ? target.substring(1, target.length() - 1) : target;
    }

    private static boolean privateMatch(String rule, String value) {
        if (value == null) return false;
        if ("GEOIP".equalsIgnoreCase(rule)) return "private".equalsIgnoreCase(value) || "lan".equalsIgnoreCase(value);
        int slash = value.indexOf('/');
        if (slash < 1 || !("IPCIDR".equalsIgnoreCase(rule) || "IPCIDR6".equalsIgnoreCase(rule))) return false;
        String prefix = value.substring(0, slash);
        var literal = literal(prefix);
        return literal != null && !publicAddress(literal);
    }

    private static String publicHost(String raw) {
        if (raw == null || raw.length() > 254 || raw.indexOf('%') >= 0) return null;
        String target = raw.toLowerCase(Locale.ROOT);
        if (target.endsWith(".")) target = target.substring(0, target.length() - 1);
        byte[] literal = literal(target);
        if (literal != null) return publicAddress(literal) ? normalizedAddress(literal) : null;
        String[] parts = target.split("\\.", -1);
        String suffix = parts[parts.length - 1];
        if (parts.length < 2 || PRIVATE_SUFFIXES.contains(suffix) || !TLD.matcher(suffix).matches() ||
            (parts[parts.length - 2].equals("example") && ("com".equals(suffix) || "org".equals(suffix) || "net".equals(suffix))))
            return null;
        for (String part : parts)
            if (!LABEL.matcher(part).matches() || (part.length() >= 32 && part.chars().anyMatch(Character::isDigit))) return null;
        return target;
    }

    private static byte[] literal(String input) {
        if (input.contains(":")) {
            if (!IPV6.matcher(input).matches()) return null;
            try { return InetAddress.getByName(input).getAddress(); }
            catch (IOException ignored) { return null; }
        }
        String[] parts = input.split("\\.", -1);
        if (parts.length != 4) return null;
        byte[] address = new byte[4];
        for (int i = 0; i < 4; i++) {
            if (!parts[i].matches("[0-9]{1,3}")) return null;
            int part = Integer.parseInt(parts[i]);
            if (part > 255) return null;
            address[i] = (byte)part;
        }
        return address;
    }

    private static boolean publicAddress(byte[] address) {
        int a = address[0] & 255, b = address[1] & 255, c = address[2] & 255, d = address[3] & 255;
        if (address.length == 4) {
            int value = a << 24 | b << 16 | c << 8 | d;
            for (int[] block : NON_PUBLIC_IPV4) {
                int mask = -1 << (32 - block[1]);
                if ((value & mask) == block[0]) return false;
            }
            return true;
        }
        return (a & 0xe0) == 0x20 && !(a == 0x20 && b == 1 && ((c & 0xfe) == 0 || c == 0x0d && d == 0xb8))
            && !(a == 0x20 && b == 2) && !(a == 0x3f && b == 0xff && (c & 0xf0) == 0);
    }

    private static String normalizedAddress(byte[] address) {
        if (address.length == 4)
            return (address[0] & 255) + "." + (address[1] & 255) + "." + (address[2] & 255) + "." + (address[3] & 255);

        int[] parts = new int[8];
        for (int i = 0; i < parts.length; i++) parts[i] = (address[i * 2] & 255) << 8 | (address[i * 2 + 1] & 255);
        int best = -1, length = 1;
        for (int i = 0; i < parts.length;) {
            if (parts[i] != 0) { i++; continue; }
            int start = i++;
            while (i < parts.length && parts[i] == 0) i++;
            if (i - start > length) { best = start; length = i - start; }
        }
        var formatted = new StringBuilder();
        for (int i = 0; i < parts.length; i++) {
            if (i == best) {
                formatted.append("::");
                i += length - 1;
                continue;
            }
            if (formatted.length() > 0 && formatted.charAt(formatted.length() - 1) != ':') formatted.append(':');
            formatted.append(Integer.toHexString(parts[i]));
        }
        return formatted.toString();
    }

    private static final class BoundedInput extends FilterInputStream {
        private int remaining = MAX_SUMMARY_BYTES;
        BoundedInput(InputStream input) { super(input); }
        @Override public int read() throws IOException {
            int value = in.read();
            if (value >= 0 && --remaining < 0) throw badSummary();
            return value;
        }
        @Override public int read(byte[] data, int offset, int length) throws IOException {
            int count = in.read(data, offset, Math.min(length, remaining + 1));
            if (count > 0 && (remaining -= count) < 0) throw badSummary();
            return count;
        }
    }

    private static final class Observation {
        static final Comparator<Observation> ORDER = Comparator.comparing((Observation o) -> o.target)
            .thenComparing(o -> o.rule).thenComparing(o -> o.route).thenComparing(o -> o.outcome);
        final String target, rule, route, outcome;
        Observation(String target, String rule, String route, String outcome) {
            this.target = target; this.rule = rule; this.route = route; this.outcome = outcome;
        }
        static Observation of(String target, String rule, String route, String outcome) {
            if (rule == null || !("DIRECT".equals(route) || "PROXY".equals(route) || "REJECT".equals(route)) ||
                !("connected".equals(outcome) || "failed".equals(outcome))) return null;
            String normalized = rule.toUpperCase(Locale.ROOT);
            if (!RULES.contains(normalized)) return null;
            String host = publicHost(target);
            return host == null ? null : new Observation(host, normalized, route, outcome);
        }
        JSONObject json() throws JSONException {
            return new JSONObject().put("target", target).put("rule", rule).put("route", route).put("outcome", outcome);
        }
        @Override public int hashCode() { return Objects.hash(target, rule, route, outcome); }
        @Override public boolean equals(Object other) {
            if (!(other instanceof Observation)) return false;
            Observation o = (Observation)other;
            return target.equals(o.target) && rule.equals(o.rule) && route.equals(o.route) && outcome.equals(o.outcome);
        }
    }

    private static final class Row {
        final LocalDate day;
        final Observation event;
        final int samples;
        Row(LocalDate day, Observation event, int samples) {
            this.day = day; this.event = event; this.samples = samples;
        }
    }

    private static final class Machine {
        final String id;
        final Map<Observation, Summary> rows;
        final int lastDay;
        final long samples;
        Machine(String id, Map<Observation, Summary> rows, int lastDay, long samples) {
            this.id = id; this.rows = rows; this.lastDay = lastDay; this.samples = samples;
        }
    }

    private static final class Summary {
        long samples;
        int machines, days;
    }

    private AndroidLogExchange() { }
}
