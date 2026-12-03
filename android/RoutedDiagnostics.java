package net.personaltunnel.app;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.Base64;
import java.util.Locale;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;

final class RoutedDiagnostics {
    private static final int TIMEOUT = 5500;
    private static final int LIMIT = 16 * 1024;

    private static final class Reply {
        final int status;
        final String body;
        Reply(int status, String body) { this.status = status; this.body = body; }
    }

    static String google(Core session, String key) {
        if (!key.isEmpty() && !key.matches("[A-Za-z0-9_-]{8,200}")) return "Google API 密钥格式无效。";
        var result = new StringBuilder(session == null ? "检测路径：手机当前网络" : "检测路径：biu 当前分流");
        try {
            var google = request(session, "generativelanguage.googleapis.com", "/v1beta/models?pageSize=1", key);
            result.append("\n\n").append(googleResult(google.status, google.body, !key.isEmpty()));
        } catch (IOException error) {
            result.append("\n\n暂未连通 Google Gemini API。");
        }
        try {
            var trace = request(session, "www.cloudflare.com", "/cdn-cgi/trace", "");
            if (trace.status == 200) {
                for (String line : trace.body.split("\n")) {
                    if (line.trim().matches("loc=[A-Z]{2}"))
                        result.append("\n\n出口地区（Cloudflare）　").append(line, 4, 6);
                }
            }
        } catch (IOException ignored) { }
        return result.toString();
    }

    static String googleResult(int status, String message, boolean hasKey) {
        if (status == 200) return "Google Gemini API 可访问（HTTP 200）。";
        String lower = message.toLowerCase(Locale.ROOT);
        if (lower.contains("location is not supported") || lower.contains("region is not supported") ||
            lower.contains("country is not supported"))
            return "Google 报告当前出口地区无法使用 Gemini API（HTTP " + status + "）。";
        if (!hasKey && (status == 400 || status == 401 || status == 403))
            return "已连接 Google Gemini API（HTTP " + status + "）。需用自己的 API 密钥复核调用权限。";
        if (status == 429) return "Google 已响应，当前请求受到额度或速率限制（HTTP 429）。";
        return "Google 已响应（HTTP " + status + "）。可检查账户、项目和 API 密钥的权限。";
    }

    private static Reply request(Core session, String host, String path, String key) throws IOException {
        try (var connection = new Socket()) {
            var address = session == null ? new InetSocketAddress(host, 443)
                : new InetSocketAddress("127.0.0.1", session.diagnosticPort);
            connection.connect(address, TIMEOUT);
            connection.setSoTimeout(TIMEOUT);
            if (session != null) {
                String token = Base64.getEncoder().encodeToString(
                    ("diagnostics:" + session.diagnosticSecret).getBytes(StandardCharsets.US_ASCII));
                write(connection, "CONNECT " + host + ":443 HTTP/1.1\r\nHost: " + host + ":443\r\n" +
                    "Proxy-Authorization: Basic " + token + "\r\n\r\n");
                // Do not buffer the raw tunnel handshake before transferring ownership to TLS.
                var stream = connection.getInputStream();
                if (status(line(stream)) != 200) throw new IOException("VPN diagnostic connection rejected");
                headers(stream);
            }
            var factory = (SSLSocketFactory) SSLSocketFactory.getDefault();
            try (var tls = (SSLSocket) factory.createSocket(connection, host, 443, true)) {
                tls.setSoTimeout(TIMEOUT);
                var options = tls.getSSLParameters();
                options.setEndpointIdentificationAlgorithm("HTTPS");
                tls.setSSLParameters(options);
                tls.startHandshake();
                write(tls, "GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n" +
                    "Accept-Encoding: identity\r\n" + (key.isEmpty() ? "" : "x-goog-api-key: " + key + "\r\n") + "\r\n");
                var stream = new BufferedInputStream(tls.getInputStream());
                int status = status(line(stream));
                boolean chunked = headers(stream);
                return new Reply(status, body(stream, chunked));
            }
        }
    }

    private static void write(Socket socket, String request) throws IOException {
        var output = socket.getOutputStream();
        output.write(request.getBytes(StandardCharsets.US_ASCII));
        output.flush();
    }

    private static String line(InputStream input) throws IOException {
        var result = new ByteArrayOutputStream();
        for (int c; (c = input.read()) != -1;) {
            if (c == '\n') return new String(result.toByteArray(), StandardCharsets.US_ASCII).trim();
            if (result.size() >= 4096) throw new IOException("Oversized HTTP header");
            result.write(c);
        }
        throw new IOException("Truncated HTTP response");
    }

    private static int status(String line) throws IOException {
        if (!line.matches("HTTP/1\\.[01] [1-5][0-9]{2}( .*)?")) throw new IOException("Invalid HTTP response");
        return Integer.parseInt(line.substring(9, 12));
    }

    private static boolean headers(InputStream input) throws IOException {
        boolean chunked = false;
        for (int i = 0; i < 80; i++) {
            String header = line(input);
            if (header.isEmpty()) return chunked;
            if (header.toLowerCase(Locale.ROOT).startsWith("transfer-encoding:") && header.endsWith("chunked")) chunked = true;
        }
        throw new IOException("Too many HTTP headers");
    }

    private static String body(InputStream input, boolean chunked) throws IOException {
        var result = new ByteArrayOutputStream();
        var buffer = new byte[4096];
        while (result.size() < LIMIT) {
            int count = LIMIT - result.size();
            if (chunked) {
                try {
                    String size = line(input).split(";", 2)[0].trim();
                    count = (int) Math.min(Long.parseUnsignedLong(size, 16), count);
                } catch (NumberFormatException error) { throw new IOException("Invalid HTTP chunk"); }
            }
            if (count <= 0) break;
            while (count > 0) {
                int n = input.read(buffer, 0, Math.min(count, buffer.length));
                if (n < 0) return new String(result.toByteArray(), StandardCharsets.UTF_8);
                result.write(buffer, 0, n);
                count -= n;
            }
            if (chunked && result.size() < LIMIT) line(input);
        }
        return new String(result.toByteArray(), StandardCharsets.UTF_8);
    }
}
