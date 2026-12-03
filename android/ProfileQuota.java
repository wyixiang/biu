package net.personaltunnel.app;

import android.content.Context;
import android.content.SharedPreferences;
import android.util.Base64;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.math.BigDecimal;
import java.math.RoundingMode;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.time.DateTimeException;
import java.time.Instant;
import java.time.LocalDate;
import java.time.LocalTime;
import java.time.ZoneId;
import java.time.format.DateTimeFormatter;
import java.time.format.ResolverStyle;
import java.util.HashMap;
import java.util.Locale;
import java.util.Map;
import java.util.regex.Pattern;

final class ProfileQuota {
    private static final String STORE = "profile_quota";
    private static final String NAME = "(?:^|[\\s{,])[\"']?name[\"']?[ \\t]*:[ \\t]*[\"']?";
    private static final String DATE = "(\\d{4}-\\d{1,2}-\\d{1,2})(?![0-9])";
    private static final long MAX_EXPIRY = Instant.parse("9999-12-31T23:59:59Z").getEpochSecond();
    private static final Pattern BALANCE = Pattern.compile(NAME + "剩余流量[ \\t]*[:：][ \\t]*" +
        "(?:([0-9]{1,19}(?:\\.[0-9]{1,12})?)[ \\t]*(B|[KMGTPE]i?B)\\b|(无限|不限|∞))",
        Pattern.CASE_INSENSITIVE);
    private static final Pattern EXPIRY = Pattern.compile(NAME + "套餐到期[ \\t]*[:：][ \\t]*" +
        DATE + "(?:[ T](\\d{1,2}:\\d{2}(?::\\d{2})?))?");
    private static final Pattern RESET = Pattern.compile(NAME + "(?:距离下次重置剩余[ \\t]*[:：][ \\t]*([0-9]{1,9})[ \\t]*天|" +
        "下次重置(?:日期|时间)[ \\t]*[:：][ \\t]*" + DATE + ")");
    private static final DateTimeFormatter NOTICE_DATE = DateTimeFormatter.ofPattern("uuuu-M-d", Locale.ROOT)
        .withResolverStyle(ResolverStyle.STRICT);
    private static final DateTimeFormatter NOTICE_TIME = DateTimeFormatter.ofPattern("H:mm[:ss]", Locale.ROOT)
        .withResolverStyle(ResolverStyle.STRICT);

    static final class Snapshot {
        final Long remainingBytes, totalBytes, usedBytes, expiresAtEpochSeconds;
        final boolean unlimited;
        final LocalDate nextResetDate;
        final long updatedAtMillis;

        Snapshot(Long remainingBytes, Long totalBytes, Long usedBytes, boolean unlimited, Long expiresAtEpochSeconds,
                 LocalDate nextResetDate, long updatedAtMillis) {
            this.remainingBytes = remainingBytes;
            this.totalBytes = totalBytes;
            this.usedBytes = usedBytes;
            this.unlimited = unlimited;
            this.expiresAtEpochSeconds = expiresAtEpochSeconds;
            this.nextResetDate = nextResetDate;
            this.updatedAtMillis = updatedAtMillis;
        }
    }

    private static File loadedFile;
    private static long loadedModified, loadedSize;
    private static Snapshot loadedQuota;

    static synchronized void save(Context context, byte[] data, String header) {
        loadedFile = null;
        var quota = parse(data, header, System.currentTimeMillis(), ZoneId.systemDefault());
        var edit = context.getSharedPreferences(STORE, Context.MODE_PRIVATE).edit().clear();
        if (quota != null) {
            edit.putString("profileHash", fingerprint(data)).putLong("updated", quota.updatedAtMillis)
                .putBoolean("unlimited", quota.unlimited);
            put(edit, "remaining", quota.remainingBytes);
            put(edit, "total", quota.totalBytes);
            put(edit, "used", quota.usedBytes);
            put(edit, "expiry", quota.expiresAtEpochSeconds);
            if (quota.nextResetDate != null) edit.putLong("reset", quota.nextResetDate.toEpochDay());
        }
        edit.apply();
    }

    static synchronized Snapshot load(Context context) {
        var file = Profile.latestFile(context);
        long modified = file.lastModified(), size = file.length();
        if (size <= 0 || size > Profile.LIMIT) {
            loadedFile = null;
            return null;
        }
        if (file.equals(loadedFile) && modified == loadedModified && size == loadedSize) return loadedQuota;

        try (var input = new FileInputStream(file)) {
            byte[] data = Profile.read(input);
            var stored = context.getSharedPreferences(STORE, Context.MODE_PRIVATE);
            var saved = readSnapshot(stored, data);
            loadedQuota = saved == null ? parse(data, null, modified, ZoneId.systemDefault()) : saved;
            loadedFile = file;
            loadedModified = modified;
            loadedSize = size;
            return loadedQuota;
        } catch (IOException | SecurityException ignored) {
            loadedFile = null;
            return null;
        }
    }

    private static Snapshot readSnapshot(SharedPreferences stored, byte[] data) {
        try {
            if (!fingerprint(data).equals(stored.getString("profileHash", ""))) return null;
            long updated = stored.getLong("updated", 0);
            if (updated <= 0) return null;
            var reset = stored.contains("reset") ? LocalDate.ofEpochDay(stored.getLong("reset", 0)) : null;
            return new Snapshot(get(stored, "remaining"), get(stored, "total"), get(stored, "used"),
                stored.getBoolean("unlimited", false), get(stored, "expiry"), reset, updated);
        } catch (ClassCastException | DateTimeException ignored) {
            return null;
        }
    }

    private static void put(SharedPreferences.Editor editor, String key, Long value) {
        if (value != null) editor.putLong(key, value);
    }

    private static Long get(SharedPreferences stored, String key) {
        return stored.contains(key) ? stored.getLong(key, 0) : null;
    }

    private static String fingerprint(byte[] data) {
        try {
            return Base64.encodeToString(MessageDigest.getInstance("SHA-256").digest(data), Base64.NO_WRAP);
        } catch (NoSuchAlgorithmException e) {
            throw new AssertionError(e);
        }
    }

    static Snapshot parse(byte[] data, String header, long updatedAtMillis, ZoneId zone) {
        var values = headerValues(header);
        Long upload = values.get("upload"), download = values.get("download");
        Long total = values.get("total"), used = null, remaining = null;
        boolean unlimited = Long.valueOf(0).equals(total);
        if (unlimited) total = null;
        if (upload != null && download != null) {
            if (upload <= Long.MAX_VALUE - download) used = upload + download;
            if (total != null) remaining = upload >= total || download >= total - upload ? 0 : total - upload - download;
        }

        String yaml = new String(data, StandardCharsets.UTF_8);
        if (!unlimited && remaining == null) {
            var match = BALANCE.matcher(yaml);
            if (match.find()) {
                unlimited = total == null && match.group(3) != null;
                if (match.group(1) != null) {
                    try {
                        int power = "BKMGTPE".indexOf(Character.toUpperCase(match.group(2).charAt(0)));
                        long bytes = new BigDecimal(match.group(1)).multiply(BigDecimal.valueOf(1024).pow(power))
                            .setScale(0, RoundingMode.HALF_EVEN).longValueExact();
                        if (total == null || bytes <= total) remaining = bytes;
                    } catch (ArithmeticException ignored) { }
                }
            }
        }
        Long expires = values.get("expire");
        if (expires == null || expires > MAX_EXPIRY) expires = expiryFrom(yaml, zone);
        if (expires != null && expires <= 0) expires = null;
        LocalDate nextReset = resetFrom(yaml, updatedAtMillis, zone);
        if (!unlimited && remaining == null && total == null && used == null && expires == null && nextReset == null)
            return null;
        return new Snapshot(remaining, total, used, unlimited, expires, nextReset, updatedAtMillis);
    }

    private static Map<String, Long> headerValues(String header) {
        Map<String, Long> values = new HashMap<>();
        if (header == null || header.length() > 16384) return values;
        for (String field : header.split("[;,]")) {
            int separator = field.indexOf('=');
            if (separator < 0) continue;
            String key = field.substring(0, separator).trim().toLowerCase(Locale.ROOT);
            if (!key.equals("upload") && !key.equals("download") && !key.equals("total") && !key.equals("expire")) continue;
            String value = field.substring(separator + 1).trim();
            if (!value.matches("[0-9]{1,19}")) continue;
            try {
                Long number = Long.valueOf(value);
                if (values.containsKey(key) && !number.equals(values.get(key))) values.put(key, null);
                else values.put(key, number);
            } catch (NumberFormatException ignored) { }
        }
        return values;
    }

    private static Long expiryFrom(String yaml, ZoneId zone) {
        var notice = EXPIRY.matcher(yaml);
        if (!notice.find()) return null;
        try {
            var date = LocalDate.parse(notice.group(1), NOTICE_DATE);
            var time = notice.group(2) == null ? LocalTime.MIDNIGHT : LocalTime.parse(notice.group(2), NOTICE_TIME);
            return date.atTime(time).atZone(zone).toEpochSecond();
        } catch (DateTimeException ignored) {
            return null;
        }
    }

    private static LocalDate resetFrom(String yaml, long updatedAtMillis, ZoneId zone) {
        var notice = RESET.matcher(yaml);
        if (!notice.find()) return null;
        try {
            var day = notice.group(2) != null ? LocalDate.parse(notice.group(2), NOTICE_DATE)
                : Instant.ofEpochMilli(updatedAtMillis).atZone(zone).toLocalDate().plusDays(Long.parseLong(notice.group(1)));
            return day.getYear() <= 9999 ? day : null;
        } catch (DateTimeException ignored) {
            return null;
        }
    }

    private ProfileQuota() { }
}
