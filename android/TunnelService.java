package net.personaltunnel.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Intent;
import android.net.VpnService;
import android.os.ParcelFileDescriptor;
import java.io.IOException;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;

public final class TunnelService extends VpnService {
    static final String START = "start", STOP = "stop", SWITCH = "switch", DELAY = "delay";
    static final String CHANNEL = "tunnel";
    static volatile Status status = new Status("已断开", false, false, Collections.emptyList(), "");
    final ScheduledExecutorService worker = Executors.newSingleThreadScheduledExecutor();
    volatile boolean stopping;
    Core core;
    ParcelFileDescriptor tun;

    static final class Status {
        final String message, selection;
        final boolean connecting, connected;
        final List<String> nodes;
        Status(String message, boolean connecting, boolean connected, List<String> nodes, String selection) {
            this.message = message; this.connecting = connecting; this.connected = connected;
            this.nodes = nodes; this.selection = selection;
        }
    }

    @Override public void onCreate() {
        super.onCreate();
        var channel = new NotificationChannel(CHANNEL, "VPN 连接", NotificationManager.IMPORTANCE_LOW);
        getSystemService(NotificationManager.class).createNotificationChannel(channel);
        worker.scheduleWithFixedDelay(() -> {
            if (core != null && !core.alive()) finish("Mihomo 内核已退出。");
        }, 1, 1, TimeUnit.SECONDS);
    }

    @Override public int onStartCommand(Intent intent, int flags, int id) {
        if (intent == null) { stopSelf(); return START_NOT_STICKY; }
        String action = intent.getAction();
        if (START.equals(action)) {
            var open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
            var stop = PendingIntent.getService(this, 1, new Intent(this, TunnelService.class).setAction(STOP), PendingIntent.FLAG_IMMUTABLE);
            var notification = new Notification.Builder(this, CHANNEL).setContentTitle("私用隧道")
                .setContentIntent(open).setSmallIcon(android.R.drawable.ic_lock_lock).setOngoing(true)
                .addAction(new Notification.Action.Builder(null, "断开", stop).build()).build();
            startForeground(1, notification);
            status = new Status("正在连接…", true, false, Collections.emptyList(), "");
            worker.execute(this::connect);
        } else if (STOP.equals(action)) {
            stopping = true;
            worker.execute(() -> finish("已断开"));
        } else if (SWITCH.equals(action)) {
            worker.execute(() -> select(intent.getStringExtra("node")));
        } else if (DELAY.equals(action)) {
            worker.execute(this::measure);
        }
        return START_NOT_STICKY;
    }

    void connect() {
        if (core != null || stopping) return;
        try {
            tun = new Builder().setSession("私用隧道").setMtu(1500)
                .addAddress("172.19.0.1", 30).addAddress("fdfe:dcba:9876::1", 126)
                .addRoute("0.0.0.0", 0).addRoute("::", 0)
                .addDnsServer("172.19.0.2").addDisallowedApplication(getPackageName()).establish();
            if (tun == null) throw new IOException("VPN permission unavailable");
            core = new Core(this, Profile.file(this), tun);
            var nodes = core.nodes();
            String selected = getPreferencesSelection();
            if (!nodes.contains(selected)) selected = nodes.get(0);
            core.select(selected);
            if (stopping) { finish("已断开"); return; }
            status = new Status("已连接 · Android VPN", false, true, nodes, selected);
        } catch (Exception | LinkageError e) { finish("连接失败。请检查内核、订阅及 Android VPN 权限。"); }
    }

    String getPreferencesSelection() {
        return getSharedPreferences("selection", MODE_PRIVATE).getString("node", Core.AUTOMATIC);
    }

    void select(String node) {
        if (core == null || node == null || stopping || !status.nodes.contains(node)) return;
        try {
            core.select(node);
            getSharedPreferences("selection", MODE_PRIVATE).edit().putString("node", node).apply();
            status = new Status("已切换节点", false, true, status.nodes, node);
        } catch (Exception e) { status = new Status("切换失败", false, true, status.nodes, status.selection); }
    }

    void measure() {
        if (core == null || stopping) return;
        String result;
        try { result = "当前节点延迟 · " + core.delay() + " ms"; }
        catch (Exception e) { result = "测速失败或超时。"; }
        status = new Status(result, false, true, status.nodes, status.selection);
    }

    void finish(String message) {
        if (core != null) { core.close(); core = null; }
        if (tun != null) {
            try { tun.close(); } catch (IOException ignored) { }
            tun = null;
        }
        status = new Status(message, false, false, Collections.emptyList(), "");
        stopForeground(STOP_FOREGROUND_REMOVE);
        stopSelf();
    }

    @Override public void onRevoke() {
        stopping = true;
        worker.execute(() -> finish("VPN 权限已撤销。"));
    }

    @Override public void onDestroy() {
        stopping = true;
        if (!worker.isShutdown()) worker.execute(() -> finish(status.message));
        worker.shutdown();
        super.onDestroy();
    }
}
