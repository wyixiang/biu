package net.personaltunnel.app;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.net.IpPrefix;
import android.net.VpnService;
import android.os.Build;
import android.provider.Settings;
import android.text.InputType;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;
import java.net.IDN;
import java.net.InetAddress;
import java.net.URI;
import java.net.UnknownHostException;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;

final class VpnSettings {
    private static final int MIN_MTU = 1280, MAX_MTU = 9000, DEFAULT_MTU = 1500;
    private static final int MAX_HOST_TEXT = 32 * 1024, MAX_HOSTS = 1024;

    private VpnSettings() { }

    static final class Network {
        final boolean ipv6, excludeLan, allowBypass;
        final int mtu;
        final String doh, hostsText;
        final Map<String, String> hosts;

        Network(boolean ipv6, boolean excludeLan, boolean allowBypass, int mtu, String doh,
                String hostsText, Map<String, String> hosts) {
            this.ipv6 = ipv6;
            this.excludeLan = excludeLan;
            this.allowBypass = allowBypass;
            this.mtu = mtu;
            this.doh = doh;
            this.hostsText = hostsText;
            this.hosts = Collections.unmodifiableMap(new LinkedHashMap<>(hosts));
        }
    }

    static final class Notifications {
        final boolean speed, timer;
        Notifications(boolean speed, boolean timer) {
            this.speed = speed;
            this.timer = timer;
        }
    }

    static Network defaults() {
        return new Network(true, false, false, DEFAULT_MTU, "", "", Collections.emptyMap());
    }

    static Network network(Context context) {
        var settings = preferences(context);
        int mtu = settings.getInt("mtu", DEFAULT_MTU);
        if (mtu < MIN_MTU || mtu > MAX_MTU) mtu = DEFAULT_MTU;
        String doh = settings.getString("doh", "");
        try { doh = parseDoh(doh); }
        catch (IllegalArgumentException e) { doh = ""; }
        String hosts = settings.getString("hosts", "");
        Map<String, String> parsed;
        try { parsed = parseHosts(hosts); }
        catch (IllegalArgumentException e) {
            hosts = "";
            parsed = Collections.emptyMap();
        }
        return new Network(settings.getBoolean("ipv6", true),
            settings.getBoolean("excludeLan", false), settings.getBoolean("allowBypass", false),
            mtu, doh, hosts, parsed);
    }

    static Notifications notifications(Context context) {
        var settings = preferences(context);
        return new Notifications(settings.getBoolean("notifySpeed", false), settings.getBoolean("notifyTimer", false));
    }

    static void configure(VpnService.Builder builder, Network settings) throws UnknownHostException {
        builder.setMtu(settings.mtu).addAddress("172.19.0.1", 30).addRoute("0.0.0.0", 0)
            .addDnsServer("172.19.0.2");
        if (settings.ipv6) builder.addAddress("fdfe:dcba:9876::1", 126).addRoute("::", 0);
        if (settings.allowBypass) builder.allowBypass();
        if (settings.excludeLan && Build.VERSION.SDK_INT >= 33) {
            builder.excludeRoute(prefix("10.0.0.0", 8));
            builder.excludeRoute(prefix("172.16.0.0", 12));
            builder.excludeRoute(prefix("192.168.0.0", 16));
            builder.excludeRoute(prefix("169.254.0.0", 16));
            // The VPN's own resolver still needs to enter the tunnel.
            builder.addRoute("172.19.0.0", 30);
            if (settings.ipv6) {
                builder.excludeRoute(prefix("fc00::", 7));
                builder.excludeRoute(prefix("fe80::", 10));
                builder.addRoute("fdfe:dcba:9876::", 126);
            }
        }
    }

    private static IpPrefix prefix(String literal, int bits) throws UnknownHostException {
        return new IpPrefix(InetAddress.getByName(literal), bits);
    }

    static void show(Activity activity) {
        var current = network(activity);
        var content = column(activity);
        label(content, "这些设置在下次连接 VPN 时使用。");
        var ipv6 = toggle(content, "在 VPN 中启用 IPv6", current.ipv6);
        var lan = toggle(content, "局域网绕过 VPN", current.excludeLan && Build.VERSION.SDK_INT >= 33);
        if (Build.VERSION.SDK_INT < 33) {
            lan.setEnabled(false);
            label(content, "排除系统路由需要 Android 13 或更新版本。");
        }
        var bypass = toggle(content, "允许应用显式绕过 VPN", current.allowBypass);
        label(content, "允许应用自行绑定其它可用网络。");
        label(content, "VPN MTU");
        var mtu = field(content, "1280–9000", Integer.toString(current.mtu), InputType.TYPE_CLASS_NUMBER, 1);
        label(content, "主 DoH 服务");
        var doh = field(content, "留空使用默认加密 DNS", current.doh,
            InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI, 1);
        label(content, "Hosts 映射");
        var hosts = field(content, "每行一个 IP 和域名，例如 192.168.1.10 nas.lan", current.hostsText,
            InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_MULTI_LINE | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS, 4);
        var scroll = new ScrollView(activity);
        scroll.addView(content);
        var dialog = new AlertDialog.Builder(activity).setTitle("VPN 与 DNS").setView(scroll)
            .setNeutralButton("系统 VPN", (d, w) -> openSystemVpn(activity))
            .setNegativeButton("取消", null).setPositiveButton("保存", null).create();
        dialog.setOnShowListener(ignored -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            final int parsedMtu;
            final String parsedDoh;
            String hostsText = hosts.getText().toString().trim();
            try { parsedMtu = parseMtu(mtu.getText().toString()); }
            catch (IllegalArgumentException e) { mtu.setError(e.getMessage()); return; }
            try { parsedDoh = parseDoh(doh.getText().toString()); }
            catch (IllegalArgumentException e) { doh.setError(e.getMessage()); return; }
            try { parseHosts(hostsText); }
            catch (IllegalArgumentException e) { hosts.setError(e.getMessage()); return; }
            preferences(activity).edit().putBoolean("ipv6", ipv6.isChecked()).putBoolean("excludeLan", lan.isChecked())
                .putBoolean("allowBypass", bypass.isChecked()).putInt("mtu", parsedMtu)
                .putString("doh", parsedDoh).putString("hosts", hostsText).apply();
            dialog.dismiss();
            Toast.makeText(activity, "已保存，下次连接时生效。", Toast.LENGTH_SHORT).show();
        }));
        dialog.show();
    }

    static void showNotifications(Activity activity) {
        var current = notifications(activity);
        var content = column(activity);
        var speed = toggle(content, "在 VPN 通知中显示实时上下行", current.speed);
        var timer = toggle(content, "显示本次连接时长", current.timer);
        new AlertDialog.Builder(activity).setTitle("VPN 通知").setView(content)
            .setNeutralButton("系统通知设置", (d, w) -> launch(activity,
                new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                    .putExtra(Settings.EXTRA_APP_PACKAGE, activity.getPackageName())))
            .setNegativeButton("取消", null).setPositiveButton("保存", (d, w) ->
                preferences(activity).edit().putBoolean("notifySpeed", speed.isChecked())
                    .putBoolean("notifyTimer", timer.isChecked()).apply()).show();
    }

    static void openSystemVpn(Activity activity) { launch(activity, new Intent(Settings.ACTION_VPN_SETTINGS)); }

    private static void launch(Activity activity, Intent intent) {
        try { activity.startActivity(intent); }
        catch (RuntimeException e) {
            Toast.makeText(activity, "系统没有提供这个设置入口。", Toast.LENGTH_SHORT).show();
        }
    }

    static int parseMtu(String value) {
        int number = 0;
        try { number = Integer.parseInt(value.trim()); }
        catch (NumberFormatException ignored) { }
        if (number < MIN_MTU || number > MAX_MTU)
            throw new IllegalArgumentException("MTU 必须在 1280 到 9000 之间。");
        return number;
    }

    static String parseDoh(String value) {
        String normalized = value.trim();
        if (normalized.isEmpty()) return "";
        URI endpoint;
        try { endpoint = URI.create(normalized); }
        catch (IllegalArgumentException e) { throw invalidDoh(); }
        int port = endpoint.getPort();
        if (normalized.length() > 512 || !"https".equalsIgnoreCase(endpoint.getScheme()) ||
            endpoint.getHost() == null || endpoint.getRawUserInfo() != null || endpoint.getRawFragment() != null ||
            endpoint.getRawQuery() != null || port == 0 || port > 65535) throw invalidDoh();
        return "https" + normalized.substring(normalized.indexOf(':'));
    }

    private static IllegalArgumentException invalidDoh() {
        return new IllegalArgumentException("请输入 HTTPS DoH 地址，例如 https://dns.google/dns-query。");
    }

    static Map<String, String> parseHosts(String text) {
        if (text.length() > MAX_HOST_TEXT) throw new IllegalArgumentException("Hosts 内容不能超过 32 KiB。");
        var mappings = new LinkedHashMap<String, String>();
        String[] lines = text.split("\n", -1);
        for (int i = 0; i < lines.length; i++) {
            String line = lines[i].split("#", 2)[0].trim();
            if (line.isEmpty()) continue;
            String[] columns = line.split("\\s+");
            try {
                if (columns.length < 2) throw new IllegalArgumentException();
                String address = numericAddress(columns[0]);
                for (int j = 1; j < columns.length; j++) mappings.put(hostName(columns[j]), address);
            } catch (IllegalArgumentException e) {
                throw new IllegalArgumentException("Hosts 第 " + (i + 1) + " 行格式无效。");
            }
            if (mappings.size() > MAX_HOSTS) throw new IllegalArgumentException("Hosts 最多支持 1024 个域名。");
        }
        return mappings;
    }

    private static String numericAddress(String value) {
        if (value.indexOf(':') >= 0) {
            if (!value.matches("[a-fA-F0-9:.]+")) throw new IllegalArgumentException();
            try { return InetAddress.getByName(value).getHostAddress(); }
            catch (UnknownHostException e) { throw new IllegalArgumentException(); }
        }
        String[] bytes = value.split("\\.", -1);
        if (bytes.length != 4) throw new IllegalArgumentException();
        for (int i = 0; i < bytes.length; i++) {
            if (!bytes[i].matches("[0-9]{1,3}")) throw new IllegalArgumentException();
            int number = Integer.parseInt(bytes[i]);
            if (number > 255) throw new IllegalArgumentException();
            bytes[i] = Integer.toString(number);
        }
        return String.join(".", bytes);
    }

    private static String hostName(String value) {
        String name = IDN.toASCII(value, IDN.USE_STD3_ASCII_RULES).toLowerCase(Locale.ROOT);
        if (name.endsWith(".")) name = name.substring(0, name.length() - 1);
        if (name.isEmpty() || name.length() > 253 || name.matches("[0-9.]+")) throw new IllegalArgumentException();
        return name;
    }

    private static SharedPreferences preferences(Context context) {
        return context.getSharedPreferences("vpn_options", Context.MODE_PRIVATE);
    }

    private static LinearLayout column(Activity activity) {
        var content = new LinearLayout(activity);
        content.setOrientation(LinearLayout.VERTICAL);
        int pad = dp(activity, 20);
        content.setPadding(pad, dp(activity, 8), pad, dp(activity, 12));
        return content;
    }

    private static void label(LinearLayout column, String title) {
        var text = new TextView(column.getContext());
        text.setText(title);
        text.setPadding(0, dp(column.getContext(), 8), 0, dp(column.getContext(), 4));
        column.addView(text);
    }

    private static CheckBox toggle(LinearLayout column, String title, boolean checked) {
        var toggle = new CheckBox(column.getContext());
        toggle.setText(title);
        toggle.setChecked(checked);
        toggle.setMinHeight(dp(column.getContext(), 44));
        column.addView(toggle);
        return toggle;
    }

    private static EditText field(LinearLayout column, String hint, String value, int type, int lines) {
        var field = new EditText(column.getContext());
        field.setInputType(type);
        if (lines == 1) field.setSingleLine();
        else {
            field.setMinLines(lines);
            field.setGravity(android.view.Gravity.TOP | android.view.Gravity.START);
        }
        field.setHint(hint);
        field.setText(value);
        column.addView(field, new LinearLayout.LayoutParams(-1, -2));
        return field;
    }

    private static int dp(Context activity, int n) { return Math.round(activity.getResources().getDisplayMetrics().density * n); }
}
