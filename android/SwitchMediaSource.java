package net.personaltunnel.app;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.Socket;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.regex.Pattern;

final class SwitchMediaSource {
    private static final Pattern LINK = Pattern.compile(
        "(?is)<(?:a|img|source|video)\\b[^>]*?\\s(?:href|src)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+))");
    private static final int PAGE_LIMIT = 256 * 1024;
    private static final int MEDIA_LIMIT = 128 * 1024 * 1024;

    private SwitchMediaSource() { }

    interface Connection { Socket open(InetAddress address) throws IOException; }
    interface Save { void write(InputStream input) throws IOException; }

    static final class Media {
        final URI address;
        final String file;
        final boolean video;

        Media(URI address, String file, boolean video) {
            this.address = address;
            this.file = file;
            this.video = video;
        }

        String mime() { return video ? "video/mp4" : "image/jpeg"; }
    }

    static URI endpoint(String input) throws IOException {
        try {
            var text = input.trim();
            if (!text.contains("://")) text = "http://" + text;
            URI address = URI.create(text);
            if (!"http".equalsIgnoreCase(address.getScheme()) || address.getRawUserInfo() != null ||
                (address.getPort() != -1 && address.getPort() != 80) || text.length() > 2048 ||
                address.getRawFragment() != null || address.getRawPath() == null)
                throw new IllegalArgumentException();
            privateAddress(address);
            return address;
        } catch (IllegalArgumentException e) {
            throw new IOException("请填写 Switch 显示的本地 HTTP 地址。");
        }
    }

    static InetAddress privateAddress(URI address) throws IOException {
        var host = address.getHost();
        if (host == null) throw inappropriateAddress();
        var parts = host.split("\\.", -1);
        if (parts.length != 4) throw inappropriateAddress();
        var ip = new byte[4];
        for (int i = 0; i < parts.length; i++) {
            if (!parts[i].matches("0|[1-9][0-9]{0,2}")) throw inappropriateAddress();
            int value = Integer.parseInt(parts[i]);
            if (value > 255) throw inappropriateAddress();
            ip[i] = (byte) value;
        }
        var numeric = InetAddress.getByAddress(ip);
        if (!numeric.isSiteLocalAddress()) throw inappropriateAddress();
        return numeric;
    }

    static List<Media> list(Connection connection, URI page) throws IOException {
        var single = media(page);
        if (single != null) return java.util.Collections.singletonList(single);

        var html = new ByteArrayOutputStream();
        request(connection, page, PAGE_LIMIT, input -> copy(input, html));
        return links(page, new String(html.toByteArray(), StandardCharsets.UTF_8));
    }

    static List<Media> links(URI page, String html) {
        var matches = LINK.matcher(html);
        var found = new LinkedHashMap<URI, Media>();
        while (matches.find() && found.size() < 11) {
            String value = matches.group(1) != null ? matches.group(1)
                : matches.group(2) != null ? matches.group(2) : matches.group(3);
            try {
                var target = page.resolve(value.replace("&amp;", "&"));
                if (!page.getHost().equals(target.getHost())) continue;
                var identified = media(endpoint(target.toString()));
                if (identified != null) found.putIfAbsent(identified.address, identified);
            } catch (IOException | IllegalArgumentException ignored) { }
        }
        return new ArrayList<>(found.values());
    }

    private static Media media(URI target) {
        String path = target.getPath();
        if (path == null) return null;
        String name = path.substring(path.lastIndexOf('/') + 1);
        var lower = name.toLowerCase(Locale.ROOT);
        boolean video = lower.endsWith(".mp4");
        if (!video && !lower.endsWith(".jpg") && !lower.endsWith(".jpeg")) return null;
        if (name.length() > 120 || !name.matches("[A-Za-z0-9_][A-Za-z0-9_.-]*"))
            name = video ? "Switch-video.mp4" : "Switch-screenshot.jpg";
        return new Media(target, name, video);
    }

    static void download(Connection connection, Media item, Save save) throws IOException {
        request(connection, item.address, MEDIA_LIMIT, body -> {
            var buffered = new BufferedInputStream(body);
            buffered.mark(16);
            byte[] beginning = new byte[12];
            int read = 0;
            while (read < beginning.length) {
                int count = buffered.read(beginning, read, beginning.length - read);
                if (count < 0) break;
                read += count;
            }
            boolean valid = item.video
                ? read >= 8 && beginning[4] == 'f' && beginning[5] == 't' && beginning[6] == 'y' && beginning[7] == 'p'
                : read >= 3 && (beginning[0] & 255) == 255 && (beginning[1] & 255) == 216 && (beginning[2] & 255) == 255;
            if (!valid) throw new IOException("Switch 返回的文件格式与所选媒体不符。");
            buffered.reset();
            save.write(buffered);
        });
    }

    private interface Body { void read(InputStream input) throws IOException; }

    private static void request(Connection connection, URI target, int limit, Body consumer) throws IOException {
        var checked = endpoint(target.toASCIIString());
        try (Socket socket = connection.open(privateAddress(checked))) {
            socket.setSoTimeout(8000);
            String path = checked.getRawPath().isEmpty() ? "/" : checked.getRawPath();
            if (checked.getRawQuery() != null) path += "?" + checked.getRawQuery();
            var output = socket.getOutputStream();
            output.write(("GET " + path + " HTTP/1.0\r\nHost: " + checked.getHost() +
                "\r\nConnection: close\r\nAccept-Encoding: identity\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
            output.flush();
            var input = new BufferedInputStream(socket.getInputStream());
            if (!line(input).matches("HTTP/1\\.[01] 200(?: .*)?"))
                throw new IOException("Switch 页面没有返回媒体，可确认仍连接它的 Wi-Fi。");
            Map<String, String> headers = new HashMap<>();
            for (int seen = 0;; seen++) {
                String header = line(input);
                if (header.isEmpty()) break;
                int colon = header.indexOf(':');
                if (seen > 48 || colon < 1) throw new IOException("Switch 返回的 HTTP 响应无效。");
                headers.put(header.substring(0, colon).toLowerCase(Locale.ROOT), header.substring(colon + 1).trim());
            }
            long length = -1;
            if (headers.containsKey("content-length")) {
                try { length = Long.parseLong(headers.get("content-length")); }
                catch (NumberFormatException e) { throw new IOException("Switch 返回了无效的文件大小。"); }
                if (length < 0 || length > limit) throw tooLarge();
            }
            InputStream body = input;
            var transfer = headers.get("transfer-encoding");
            if (transfer != null) {
                if (!"chunked".equalsIgnoreCase(transfer) || length >= 0)
                    throw new IOException("Switch 返回了不支持的传输格式，可在浏览器打开页面。");
                body = new ChunkedStream(input);
            }
            var stream = new BoundedStream(body, length, limit, System.nanoTime() + 180_000_000_000L);
            consumer.read(stream);
        }
    }

    static void copy(InputStream input, OutputStream output) throws IOException {
        var buffer = new byte[16 * 1024];
        for (int count; (count = input.read(buffer)) != -1;) output.write(buffer, 0, count);
    }

    private static String line(InputStream input) throws IOException {
        var bytes = new ByteArrayOutputStream();
        for (int b; (b = input.read()) >= 0 && bytes.size() < 8192;) {
            if (b == '\n') {
                var raw = bytes.toByteArray();
                if (raw.length > 0 && raw[raw.length - 1] == '\r')
                    return new String(raw, 0, raw.length - 1, StandardCharsets.US_ASCII);
                break;
            }
            bytes.write(b);
        }
        throw new IOException("Switch 响应未完整接收。");
    }

    private static IOException inappropriateAddress() { return new IOException("仅支持 Switch 的私有 IPv4 地址。"); }
    private static IOException tooLarge() { return new IOException("Switch 返回的文件超过大小限制。"); }

    private static final class ChunkedStream extends InputStream {
        final InputStream source;
        long remaining;
        boolean first = true, finished;

        ChunkedStream(InputStream source) { this.source = source; }

        @Override public int read() throws IOException {
            var one = new byte[1];
            return read(one, 0, 1) < 0 ? -1 : one[0] & 255;
        }

        @Override public int read(byte[] data, int start, int size) throws IOException {
            if (size == 0) return 0;
            if (finished) return -1;
            if (remaining == 0) {
                if (!first && !line(source).isEmpty()) throw new IOException("Switch 分段响应无效。");
                first = false;
                String number = line(source).split(";", 2)[0].trim();
                if (!number.matches("[0-9a-fA-F]{1,8}")) throw new IOException("Switch 分段响应无效。");
                remaining = Long.parseLong(number, 16);
                if (remaining == 0) { finished = true; return -1; }
            }
            int count = source.read(data, start, (int) Math.min(size, remaining));
            if (count < 0) throw new IOException("Switch 文件未完整接收。");
            remaining -= count;
            return count;
        }
    }

    private static final class BoundedStream extends InputStream {
        final InputStream source;
        final long limit, deadline;
        long remaining, total;

        BoundedStream(InputStream source, long remaining, long limit, long deadline) {
            this.source = source;
            this.remaining = remaining;
            this.limit = limit;
            this.deadline = deadline;
        }

        @Override public int read() throws IOException {
            var one = new byte[1];
            return read(one, 0, 1) < 0 ? -1 : one[0] & 255;
        }

        @Override public int read(byte[] data, int start, int size) throws IOException {
            if (Thread.currentThread().isInterrupted() || System.nanoTime() > deadline)
                throw new IOException("媒体传输已停止。");
            if (size == 0) return 0;
            if (remaining == 0) return -1;
            long allowance = Math.min(limit - total + 1, remaining < 0 ? size : remaining);
            int count = source.read(data, start, (int) Math.min(size, allowance));
            if (count < 0) {
                if (remaining > 0) throw new IOException("Switch 文件未完整接收。");
                return -1;
            }
            total += count;
            if (total > limit) throw tooLarge();
            if (remaining >= 0) remaining -= count;
            return count;
        }
    }
}
