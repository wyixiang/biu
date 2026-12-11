package net.personaltunnel.app;

import android.app.PendingIntent;
import android.app.Activity;
import android.app.StatusBarManager;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.graphics.drawable.Icon;
import android.net.VpnService;
import android.os.Build;
import android.service.quicksettings.Tile;
import android.service.quicksettings.TileService;
import android.widget.Toast;

public final class TunnelTile extends TileService {
    static void requestAdd(Activity activity) {
        if (Build.VERSION.SDK_INT >= 33) {
            try {
                var statusBar = activity.getSystemService(StatusBarManager.class);
                if (statusBar != null) {
                    int icon = activity.getResources().getIdentifier("ic_ladder_tile", "drawable", activity.getPackageName());
                    if (icon != 0) {
                        statusBar.requestAddTileService(new ComponentName(activity, TunnelTile.class), MainActivity.NAME,
                            Icon.createWithResource(activity, icon), activity.getMainExecutor(), ignored -> { });
                        return;
                    }
                }
            } catch (RuntimeException ignored) { }
        }
        Toast.makeText(activity, "展开系统快捷设置，点编辑并添加「biu」。", Toast.LENGTH_LONG).show();
    }

    static void refresh(Context context) {
        try { requestListeningState(context, new ComponentName(context, TunnelTile.class)); }
        catch (RuntimeException ignored) { }
    }

    @Override public void onStartListening() {
        super.onStartListening();
        render();
    }

    @Override public void onTileAdded() {
        super.onTileAdded();
        refresh(this);
    }

    @Override public void onClick() {
        super.onClick();
        if (isLocked()) unlockAndRun(this::toggle);
        else toggle();
    }

    private void toggle() {
        var current = TunnelService.status;
        try {
            if (current.connected || current.connecting) {
                startService(new Intent(this, TunnelService.class).setAction(TunnelService.STOP));
            } else if (Profile.latestFile(this).exists() && VpnService.prepare(this) == null) {
                startForegroundService(new Intent(this, TunnelService.class).setAction(TunnelService.START));
            } else {
                showApp();
            }
        } catch (RuntimeException e) {
            Toast.makeText(this, "无法从快捷设置操作 VPN，请打开 biu。", Toast.LENGTH_SHORT).show();
        }
    }

    @SuppressWarnings("deprecation")
    private void showApp() {
        var open = new Intent(this, MainActivity.class)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        if (Build.VERSION.SDK_INT >= 34) {
            var pending = PendingIntent.getActivity(this, 6, open, PendingIntent.FLAG_IMMUTABLE);
            startActivityAndCollapse(pending);
        } else startActivityAndCollapse(open);
    }

    private void render() {
        Tile tile = getQsTile();
        if (tile == null) return;
        var current = TunnelService.status;
        tile.setLabel(MainActivity.NAME);
        tile.setState(current.connected || current.connecting ? Tile.STATE_ACTIVE : Tile.STATE_INACTIVE);
        if (Build.VERSION.SDK_INT >= 29) tile.setSubtitle(
            current.proxyUnavailable ? "代理出口不可用" :
                current.connecting ? "正在连接" : current.connected ? "已连接" : "已断开");
        tile.updateTile();
    }
}
