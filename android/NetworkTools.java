package net.personaltunnel.app;

import android.content.Context;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.SocketTimeoutException;
import java.net.UnknownHostException;
import java.nio.ByteBuffer;
import java.nio.channels.FileChannel;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.TimeUnit;
import java.util.regex.Pattern;
import java.util.zip.CRC32;

final class NetworkTools {
    static final String STUN_SERVER = "stun.l.google.com";
    private static final int STUN_PORT = 19302;
    private static final int COOKIE = 0x2112a442;
    private static final int STUN_HEADER = 20;
    private static final int BINDING_REQUEST = 0x0001, BINDING_RESPONSE = 0x0101;
    private static final int MAPPED_ADDRESS = 0x0001, XOR_MAPPED_ADDRESS = 0x0020, FINGERPRINT = 0x8028;
    private static final int FINGERPRINT_MASK = 0x5354554e;
    private static final SecureRandom RANDOM = new SecureRandom();
    private static final Pattern IPV6 = Pattern.compile("[a-fA-F0-9:.]+");
    private static final Pattern IPV4_PART = Pattern.compile("[0-9]{1,3}");
    private static final Pattern GEO_CODE = Pattern.compile("[A-Za-z0-9_-]{1,32}");
    private static final int MAX_GEODATA_BYTES = 64 * 1024 * 1024;
    private static final HashSet<String> COUNTRIES = new HashSet<>(Arrays.asList(Locale.getISOCountries()));

    static String nat() throws IOException {
        long started = System.nanoTime();
        InetAddress[] servers;
        try { servers = InetAddress.getAllByName(STUN_SERVER); }
        catch (UnknownHostException ignored) { return "无法解析 STUN 服务器。\n服务器　" + STUN_SERVER + ":" + STUN_PORT; }
        var testedFamilies = new HashSet<Integer>();
        for (InetAddress server : servers) {
            if (!testedFamilies.add(server.getAddress().length)) continue;
            try {
                var result = probe(new InetSocketAddress(server, STUN_PORT));
                long elapsed = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started);
                return "UDP 可达\n外部映射　" + endpoint(result) + "\n检测用时　" + elapsed + " ms\n服务器　" +
                    STUN_SERVER + ":" + STUN_PORT + "\n\n结果来自本机当前网络。本次检测测量 UDP 可达和外部映射。";
            } catch (IOException ignored) { }
        }
        return "未收到有效的 STUN 回包。\n服务器　" + STUN_SERVER + ":" + STUN_PORT +
            "\n\n可能是当前网络限制 UDP、线路超时或服务器不可达。";
    }

    static InetSocketAddress probe(InetSocketAddress server) throws IOException {
        byte[] transaction = new byte[12];
        RANDOM.nextBytes(transaction);
        byte[] request = ByteBuffer.allocate(STUN_HEADER).putShort((short)BINDING_REQUEST).putShort((short)0)
            .putInt(COOKIE).put(transaction).array();
        byte[] data = new byte[2048];
        try (var socket = new DatagramSocket()) {
            socket.connect(server);
            var outbound = new DatagramPacket(request, request.length);
            var inbound = new DatagramPacket(data, data.length);
            for (int interval : new int[]{500, 1000, 2000}) {
                socket.send(outbound);
                long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(interval);
                while (true) {
                    long remaining = deadline - System.nanoTime();
                    if (remaining <= 0) break;
                    socket.setSoTimeout((int)Math.max(1, TimeUnit.NANOSECONDS.toMillis(remaining)));
                    inbound.setLength(data.length);
                    try { socket.receive(inbound); }
                    catch (SocketTimeoutException timeout) { break; }
                    var mapped = mapping(data, inbound.getLength(), transaction);
                    if (mapped != null) return mapped;
                }
            }
        }
        throw new SocketTimeoutException("未收到有效的 STUN 回包。");
    }

    static InetSocketAddress mapping(byte[] data, int size, byte[] transaction) throws IOException {
        if (size < STUN_HEADER || size > data.length || transaction.length != 12) return null;
        var payload = ByteBuffer.wrap(data, 0, size);
        int type = payload.getShort() & 0xffff;
        int length = payload.getShort() & 0xffff;
        if (type != BINDING_RESPONSE || length % 4 != 0 || length != size - STUN_HEADER || payload.getInt() != COOKIE)
            return null;
        for (byte expected : transaction) if (payload.get() != expected) return null;
        InetSocketAddress mapped = null, xorMapped = null;
        while (payload.hasRemaining()) {
            if (payload.remaining() < 4) return null;
            int start = payload.position();
            int attribute = payload.getShort() & 0xffff;
            int count = payload.getShort() & 0xffff;
            int padded = (count + 3) & ~3;
            if (padded > payload.remaining()) return null;
            int next = payload.position() + padded;
            if (attribute == MAPPED_ADDRESS || attribute == XOR_MAPPED_ADDRESS) {
                var address = readMappedAddress(payload, count, attribute == XOR_MAPPED_ADDRESS, transaction);
                if (address != null) {
                    if (attribute == XOR_MAPPED_ADDRESS) xorMapped = address;
                    else mapped = address;
                }
            } else if (attribute == FINGERPRINT) {
                if (count != 4 || next != size) return null;
                var crc = new CRC32();
                crc.update(data, 0, start);
                if (((int)crc.getValue() ^ FINGERPRINT_MASK) != payload.getInt()) return null;
            }
            payload.position(next);
        }
        return xorMapped != null ? xorMapped : mapped;
    }

    private static InetSocketAddress readMappedAddress(ByteBuffer payload, int count, boolean xor, byte[] transaction)
        throws IOException {
        if (count != 8 && count != 20) return null;
        payload.get(); // Reserved byte.
        int family = payload.get() & 255;
        if ((count == 8 && family != 1) || (count == 20 && family != 2)) return null;
        int port = payload.getShort() & 0xffff;
        byte[] address = new byte[count - 4];
        payload.get(address);
        if (xor) {
            port ^= COOKIE >>> 16;
            for (int i = 0; i < address.length; i++)
                address[i] ^= i < 4 ? (byte)(COOKIE >>> (24 - i * 8)) : transaction[i - 4];
        }
        return port == 0 ? null : new InetSocketAddress(InetAddress.getByAddress(address), port);
    }

    private static String endpoint(InetSocketAddress address) {
        String host = address.getAddress().getHostAddress();
        return (host.contains(":") ? "[" + host + "]" : host) + ":" + address.getPort();
    }

    static String geo(Context context, String input) throws IOException {
        InetAddress ip = numericAddress(input);
        File data = new File(context.getFilesDir(), AndroidRules.GEO_IP);
        if (!data.isFile() || data.length() == 0) AndroidRules.installGeoData(context);
        try (var stream = new FileInputStream(data); var file = stream.getChannel()) {
            long size = file.size();
            if (size <= 0 || size > MAX_GEODATA_BYTES) throw new IOException("内置 GeoIP 数据大小异常。");
            var results = geoMatches(file.map(FileChannel.MapMode.READ_ONLY, 0, size), ip.getAddress());
            return describeGeo(ip, results);
        }
    }

    static InetAddress numericAddress(String input) throws IOException {
        String address = input == null ? "" : input.trim();
        if (address.startsWith("[") && address.endsWith("]")) address = address.substring(1, address.length() - 1);
        if (address.length() <= 45 && address.indexOf(':') >= 0 && IPV6.matcher(address).matches()) {
            // The syntax gate above only permits numeric IPv6 literals, so no hostname is resolved.
            try { return InetAddress.getByName(address); }
            catch (IOException ignored) { }
        } else if (address.length() <= 15) {
            String[] parts = address.split("\\.", -1);
            if (parts.length == 4) {
                byte[] bytes = new byte[4];
                for (int i = 0; i < parts.length; i++) {
                    if (!IPV4_PART.matcher(parts[i]).matches()) throw invalidIp();
                    int part = Integer.parseInt(parts[i]);
                    if (part > 255) throw invalidIp();
                    bytes[i] = (byte)part;
                }
                return InetAddress.getByAddress(bytes);
            }
        }
        throw invalidIp();
    }

    private static IOException invalidIp() { return new IOException("请输入完整的数字 IPv4 或 IPv6 地址。"); }

    private static String describeGeo(InetAddress ip, Map<String, Integer> results) {
        var message = new StringBuilder(ip.getHostAddress()).append("\n数据来源　MetaCubeX GeoIP");
        if (results.isEmpty()) return message.append("\n\n没有匹配的地区或分类。").toString();
        var ordered = new ArrayList<>(results.entrySet());
        ordered.sort(Comparator.<Map.Entry<String, Integer>>comparingInt(e -> -e.getValue()).thenComparing(Map.Entry::getKey));
        for (var entry : ordered) {
            String code = entry.getKey();
            String name = "PRIVATE".equals(code) ? "私有或特殊用途地址"
                : COUNTRIES.contains(code) ? new Locale("", code).getDisplayCountry(Locale.SIMPLIFIED_CHINESE) : code;
            message.append("\n").append(name);
            if (!name.equals(code)) message.append("（").append(code).append("）");
            message.append("　/").append(entry.getValue());
        }
        return message.toString();
    }

    // V2Ray GeoIPList.entry -> GeoIP.country_code / cidr -> CIDR.ip / prefix.
    static Map<String, Integer> geoMatches(ByteBuffer data, byte[] address) throws IOException {
        var result = new HashMap<String, Integer>();
        var cursor = new Cursor(data);
        int end = data.limit();
        int entries = 0;
        while (cursor.offset < end) {
            long tag = cursor.varint(end);
            if (tag == 10) {
                readGeoEntry(cursor, cursor.section(end), address, result);
                entries++;
            } else cursor.skip(tag, end);
        }
        if (entries == 0) throw malformedGeo();
        return result;
    }

    private static void readGeoEntry(Cursor input, int end, byte[] address, Map<String, Integer> result) throws IOException {
        String country = "", code = "";
        int prefix = -1;
        boolean inverse = false;
        while (input.offset < end) {
            long tag = input.varint(end);
            if (tag == 10) country = input.label(end);
            else if (tag == 18) prefix = Math.max(prefix, matchCidr(input, input.section(end), address));
            else if (tag == 24) inverse = input.varint(end) != 0;
            else if (tag == 42) code = input.label(end);
            else input.skip(tag, end);
        }
        String name = country.isEmpty() ? code : country;
        if (!inverse && prefix >= 0 && GEO_CODE.matcher(name).matches())
            result.merge(name.toUpperCase(Locale.ROOT), prefix, Math::max);
    }

    private static int matchCidr(Cursor input, int end, byte[] address) throws IOException {
        int start = -1, size = 0;
        long prefix = 0;
        while (input.offset < end) {
            long tag = input.varint(end);
            if (tag == 10) {
                int limit = input.section(end);
                start = input.offset;
                size = limit - start;
                input.offset = limit;
            } else if (tag == 16) prefix = input.varint(end);
            else input.skip(tag, end);
        }
        if (size != address.length || prefix < 0 || prefix > size * 8L || start < 0) return -1;
        int whole = (int)prefix / 8;
        for (int i = 0; i < whole; i++)
            if (input.data.get(start + i) != address[i]) return -1;
        int bits = (int)prefix % 8;
        if (bits != 0 && ((input.data.get(start + whole) ^ address[whole]) & (255 << (8 - bits))) != 0) return -1;
        return (int)prefix;
    }

    private static IOException malformedGeo() { return new IOException("无法读取内置 GeoIP 数据。"); }

    private static final class Cursor {
        final ByteBuffer data;
        int offset;

        Cursor(ByteBuffer data) { this.data = data; this.offset = data.position(); }

        long varint(int limit) throws IOException {
            long value = 0;
            for (int shift = 0; shift < 64 && offset < limit; shift += 7) {
                int b = data.get(offset++) & 255;
                if (shift == 63 && b > 1) throw malformedGeo();
                value |= (long)(b & 127) << shift;
                if ((b & 128) == 0) return value;
            }
            throw malformedGeo();
        }

        int section(int limit) throws IOException {
            long bytes = varint(limit);
            if (bytes < 0 || bytes > limit - offset) throw malformedGeo();
            return offset + (int)bytes;
        }

        String label(int limit) throws IOException {
            int end = section(limit);
            int bytes = end - offset;
            if (bytes > 32) { offset = end; return ""; }
            byte[] value = new byte[bytes];
            for (int i = 0; i < bytes; i++) value[i] = data.get(offset++);
            return new String(value, StandardCharsets.US_ASCII);
        }

        void skip(long tag, int limit) throws IOException {
            if (tag < 8) throw malformedGeo();
            switch ((int)(tag & 7)) {
                case 0: varint(limit); break;
                case 1: advance(8, limit); break;
                case 2: offset = section(limit); break;
                case 5: advance(4, limit); break;
                default: throw malformedGeo();
            }
        }

        private void advance(int count, int limit) throws IOException {
            if (limit - offset < count) throw malformedGeo();
            offset += count;
        }
    }

    private NetworkTools() { }
}
