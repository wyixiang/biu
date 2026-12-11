package net.personaltunnel.app;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.Locale;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;
import javax.net.ssl.SNIHostName;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;

final class NodeDownload {
    static final int WORKERS = 4;
    static final String HOST = "speed.cloudflare.com";
    private static final int BYTES = 512 * 1024, TIMEOUT_MS = 8000;

    private NodeDownload() { }

    static double measure(int port, ScheduledExecutorService deadlines) throws IOException {
        try (var connection = new Socket()) {
            var timeout = deadlines.schedule(() -> {
                try { connection.close(); }
                catch (IOException ignored) { }
            }, TIMEOUT_MS, TimeUnit.MILLISECONDS);
            try {
                connection.connect(new InetSocketAddress("127.0.0.1", port), TIMEOUT_MS);
                var factory = (SSLSocketFactory) SSLSocketFactory.getDefault();
                try (var tls = (SSLSocket) factory.createSocket(connection, HOST, 443, true)) {
                    var parameters = tls.getSSLParameters();
                    parameters.setEndpointIdentificationAlgorithm("HTTPS");
                    parameters.setServerNames(Collections.singletonList(new SNIHostName(HOST)));
                    tls.setSSLParameters(parameters);
                    tls.startHandshake();
                    var output = tls.getOutputStream();
                    // HTTP/1.0 requests a content-length-delimited body without chunk framing.
                    output.write(("GET /__down?bytes=" + BYTES + " HTTP/1.0\r\nHost: " + HOST +
                        "\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
                    output.flush();
                    var input = new BufferedInputStream(tls.getInputStream(), 16 * 1024);
                    validateResponse(input);
                    long start = System.nanoTime();
                    var buffer = new byte[16 * 1024];
                    for (int remaining = BYTES; remaining > 0;) {
                        int count = input.read(buffer, 0, Math.min(buffer.length, remaining));
                        if (count == -1) throw new IOException("Incomplete download sample");
                        remaining -= count;
                    }
                    return BYTES * 8_000d / Math.max(1_000_000L, System.nanoTime() - start);
                }
            } finally { timeout.cancel(false); }
        }
    }

    private static void validateResponse(BufferedInputStream input) throws IOException {
        var header = new ByteArrayOutputStream();
        int ending = 0;
        while (header.size() < 16 * 1024) {
            int next = input.read();
            if (next == -1) break;
            header.write(next);
            ending = (ending << 8) | next;
            if (ending != 0x0d0a0d0a) continue;
            var lines = new String(header.toByteArray(), StandardCharsets.US_ASCII).split("\r\n");
            if (!lines[0].matches("HTTP/1\\.[01] 200(?: .*)?")) break;
            for (String line : lines) {
                int colon = line.indexOf(':');
                if (colon >= 0 && line.substring(0, colon).toLowerCase(Locale.ROOT).equals("content-length") &&
                    line.substring(colon + 1).trim().equals(Integer.toString(BYTES))) return;
            }
            break;
        }
        throw new IOException("Invalid download sample response");
    }
}
