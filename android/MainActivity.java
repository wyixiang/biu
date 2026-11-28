package net.personaltunnel.app;

import android.app.Activity;
import android.content.Intent;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.VpnService;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.view.View;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.app.AlertDialog;
import java.io.IOException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    static final int VPN = 10, YAML = 11;
    final Handler ui = new Handler(Looper.getMainLooper());
    final ExecutorService worker = Executors.newSingleThreadExecutor();
    EditText subscription;
    TextView status, profile;
    Button importUrl, importFile, connect, disconnect, nodes, delay;
    boolean importing;
    String importMessage = "";
    final Runnable refresh = new Runnable() {
        @Override public void run() { render(); ui.postDelayed(this, 350); }
    };

    @Override public void onCreate(Bundle saved) {
        super.onCreate(saved);
        ScrollView scroll = new ScrollView(this);
        scroll.setBackgroundColor(Color.rgb(234, 241, 239));
        LinearLayout root = layout();
        root.setPadding(dp(22), dp(28), dp(22), dp(22));
        scroll.addView(root);
        setContentView(scroll);
        TextView title = text("私用隧道", 29);
        title.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        root.addView(title);
        root.addView(text("Mihomo · ClashMeta 订阅", 15));

        LinearLayout config = card(root);
        config.addView(text("站点识别码或订阅链接", 17));
        subscription = new EditText(this);
        subscription.setSingleLine(true);
        subscription.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        subscription.setHint("输入 youtu 或粘贴 HTTPS 订阅链接");
        subscription.setContentDescription("站点识别码或订阅链接");
        config.addView(subscription);
        importUrl = button(config, "下一步 / 更新", this::importInput);
        importFile = button(config, "导入 YAML", () -> {
            Intent file = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*");
            startActivityForResult(file, YAML);
        });
        profile = text("", 14);
        config.addView(profile);
        try { subscription.setText(Profile.saved(this)); } catch (Exception ignored) { }

        LinearLayout tunnel = card(root);
        tunnel.addView(text("连接与节点", 17));
        connect = button(tunnel, "连接 VPN", () -> {
            Intent consent = VpnService.prepare(this);
            if (consent != null) startActivityForResult(consent, VPN);
            else startTunnel();
        });
        disconnect = button(tunnel, "断开", () -> command(TunnelService.STOP));
        nodes = button(tunnel, "选择节点", this::choose);
        delay = button(tunnel, "测当前节点延迟", () -> command(TunnelService.DELAY));
        status = text("", 15);
        tunnel.addView(status);
        render();
    }

    void render() {
        var state = TunnelService.status;
        boolean idle = !state.connecting && !state.connected && !importing;
        importUrl.setEnabled(idle);
        importFile.setEnabled(idle);
        subscription.setEnabled(idle);
        connect.setEnabled(idle && Profile.file(this).exists());
        disconnect.setEnabled(state.connected || state.connecting);
        nodes.setEnabled(state.connected);
        delay.setEnabled(state.connected);
        nodes.setText(state.selection.isEmpty() ? "选择节点" : "节点 · " + label(state.selection));
        profile.setText(importMessage.isEmpty() ? Profile.file(this).exists()
            ? "已导入 · 配置保存在本机" : "尚未导入订阅" : importMessage);
        status.setText(state.message);
    }

    static String label(String name) { return Core.AUTOMATIC.equals(name) ? "自动选择" : name; }

    void choose() {
        var state = TunnelService.status;
        if (!state.connected) return;
        String[] labels = state.nodes.stream().map(MainActivity::label).toArray(String[]::new);
        var list = new ArrayAdapter<>(this, android.R.layout.simple_list_item_1, labels);
        new AlertDialog.Builder(this).setTitle("选择节点").setAdapter(list, (d, index) ->
            startService(new Intent(this, TunnelService.class).setAction(TunnelService.SWITCH)
                .putExtra("node", state.nodes.get(index)))).setNegativeButton("取消", null).show();
    }

    void command(String action) { startService(new Intent(this, TunnelService.class).setAction(action)); }

    void startTunnel() {
        TunnelService.status = new TunnelService.Status("正在连接…", true, false, java.util.Collections.emptyList(), "");
        render();
        startForegroundService(new Intent(this, TunnelService.class).setAction(TunnelService.START));
    }

    void importInput() {
        String input = subscription.getText().toString().trim();
        if (YoutuPortal.recognizes(input)) YoutuPortal.show(this, address -> importProfile(address, null));
        else importProfile(input, null);
    }

    void importProfile(String address, android.net.Uri document) {
        if (importing) return;
        importing = true;
        importMessage = "正在读取并校验订阅…";
        render();
        worker.execute(() -> {
            String result;
            String resolved = null;
            try {
                byte[] data;
                if (document == null) data = Profile.download(address);
                else try (var input = getContentResolver().openInputStream(document)) {
                    if (input == null) throw new IOException();
                    data = Profile.read(input);
                }
                int count = Profile.save(this, data);
                Profile.remember(this, address);
                resolved = address;
                result = "已导入 " + count + " 个节点。";
            } catch (Exception | LinkageError e) {
                result = "导入失败。请检查 HTTPS 地址、ClashMeta YAML 格式及内核。";
            }
            String message = result;
            String newAddress = resolved;
            ui.post(() -> {
                if (!isDestroyed()) {
                    importing = false;
                    importMessage = message;
                    if (newAddress != null) subscription.setText(newAddress);
                    render();
                }
            });
        });
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (result != RESULT_OK) return;
        if (request == VPN) startTunnel();
        if (request == YAML && data != null && data.getData() != null) importProfile("", data.getData());
    }

    @Override protected void onStart() { super.onStart(); ui.post(refresh); }
    @Override protected void onStop() { ui.removeCallbacks(refresh); super.onStop(); }
    @Override protected void onDestroy() { worker.shutdown(); super.onDestroy(); }

    int dp(int n) { return Math.round(n * getResources().getDisplayMetrics().density); }
    LinearLayout layout() { var view = new LinearLayout(this); view.setOrientation(LinearLayout.VERTICAL); return view; }
    TextView text(String value, int size) {
        TextView view = new TextView(this);
        view.setText(value); view.setTextSize(size); view.setTextColor(Color.rgb(25, 63, 59));
        view.setPadding(0, dp(4), 0, dp(8));
        return view;
    }
    LinearLayout card(LinearLayout root) {
        LinearLayout card = layout();
        var style = new GradientDrawable();
        style.setColor(Color.WHITE); style.setCornerRadius(dp(12));
        card.setBackground(style);
        card.setPadding(dp(14), dp(12), dp(14), dp(12));
        var place = new LinearLayout.LayoutParams(-1, -2);
        place.topMargin = dp(13);
        root.addView(card, place);
        return card;
    }
    Button button(LinearLayout parent, String label, Runnable action) {
        Button button = new Button(this);
        button.setText(label); button.setAllCaps(false);
        button.setOnClickListener(view -> action.run());
        parent.addView(button);
        return button;
    }
}
