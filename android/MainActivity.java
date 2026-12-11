package net.personaltunnel.app;

import android.app.Activity;
import android.app.ActivityManager;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.res.Configuration;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.net.Uri;
import android.net.ConnectivityManager;
import android.net.NetworkCapabilities;
import android.net.VpnService;
import android.os.Bundle;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.text.Editable;
import android.text.InputType;
import android.text.TextWatcher;
import android.view.Gravity;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;
import java.io.IOException;
import java.io.InputStream;
import java.time.Instant;
import java.time.ZoneId;
import java.util.ArrayList;
import java.util.Collections;
import java.util.EnumMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

public final class MainActivity extends Activity {
    static final String NAME = "biu";
    static final int VPN = 10, YAML = 11, RULE_FILE = 12, EXPORT = 13, MERGE = 14, BACKUP = 15, RESTORE = 16;
    int BG = 0xfff7f7f2, BLACK = 0xff18353a, MUTED = 0xff50666a, EDGE = 0xffdbe5df;
    int WHITE = Color.WHITE, SOFT = 0xffe9f4ed, GREEN = 0xff135c54, PRIMARY_INK = Color.WHITE;
    static final int HERO = 0xff153d42;
    static final int MINT = 0xffbcebc5, PALE = 0xffd0e8e2;
    static final String[] TABS = {"连接", "节点", "配置", "工具"};
    static final String[] MODES = {"ikerRule", "rules", "global", "direct"};
    static final String[] MODE_LABELS = {"ikerRule · 国内外分流", "规则 · 局域网直连", "全局代理", "直连"};

    final Handler ui = new Handler(Looper.getMainLooper());
    final ExecutorService worker = Executors.newSingleThreadExecutor();
    final ScrollView[] pages = new ScrollView[4];
    final Button[] navigation = new Button[4];
    final Button[] quickModes = new Button[4];
    final EnumMap<NodeRegion, Button> nodeFilters = new EnumMap<>(NodeRegion.class);
    final Map<String, NodeRow> nodeViews = new LinkedHashMap<>();
    TextView title, connection, active, connectionNote, download, upload, remaining, policy;
    TextView nodeHeading, emptyNodes, profileName, profileDetails, profileQuota, dates, profileNotice, ruleNotice, logNotice;
    LinearLayout nodeRows, eventRows;
    ProgressBar quotaProgress;
    Button power, measure, sortNodes, manageMode, add, importFile, update, loadRules, sync, export, merge;
    EditText search;
    int page, savedCount;
    List<String> savedNodes = Collections.emptyList(), shownNames = Collections.emptyList();
    boolean busy, orderByDelay;
    NodeRegion nodeRegion = NodeRegion.ALL;
    long startingUntil;
    String filter = "", profileMessage = "", ruleMessage = "", logMessage = "";
    ProfileQuota.Snapshot quota;
    TrafficPlot trafficPlot;
    String styledMode;
    TunnelService.Status shownNodes;
    NodeLatencyCheck.Report shownProbe;
    List<String> shownEvents;
    final Runnable refresh = new Runnable() {
        @Override public void run() { render(); ui.postDelayed(this, 800); }
    };

    @Override public void onCreate(Bundle saved) {
        int theme = AppSettings.theme(this);
        boolean night = theme == 2 || theme == 0 &&
            (getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES;
        if (night) {
            setTheme(android.R.style.Theme_Material_NoActionBar);
            BG = 0xff102023; BLACK = 0xffe9f5ef; MUTED = 0xffb5cbc6; EDGE = 0xff375350;
            WHITE = 0xff1a2e31; SOFT = 0xff284642; GREEN = 0xff9bdfbd; PRIMARY_INK = 0xff142b25;
        }
        super.onCreate(saved);
        nodeRegion = NodeRegion.fromPreference(getPreferences(MODE_PRIVATE).getString("nodeListRegion", ""));
        AppDiagnostics.init(this);
        if (AppSettings.keepScreenOn(this)) getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        if (Build.VERSION.SDK_INT >= 33) setRecentsScreenshotEnabled(!AppSettings.coverRecents(this));
        var activityManager = getSystemService(ActivityManager.class);
        for (var task : activityManager.getAppTasks()) {
            var info = task.getTaskInfo();
            if (info != null && (Build.VERSION.SDK_INT >= 29 ? info.taskId : info.id) == getTaskId())
                task.setExcludeFromRecents(AppSettings.hideRecents(this));
        }
        getWindow().setStatusBarColor(BG);
        getWindow().setNavigationBarColor(WHITE);
        getWindow().getDecorView().setSystemUiVisibility(night ? 0 :
            View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR);
        var root = column();
        root.setBackgroundColor(BG);
        title = text(NAME, 29, BLACK, true);
        title.setAccessibilityHeading(true);
        title.setPadding(dp(20), dp(14), dp(20), dp(12));
        root.addView(title);
        var content = new FrameLayout(this);
        root.addView(content, new LinearLayout.LayoutParams(-1, 0, 1));
        buildDashboard(scrollPage(content, 0));
        buildNodes(scrollPage(content, 1));
        buildProfiles(scrollPage(content, 2));
        buildEvents(scrollPage(content, 3));
        var nav = row();
        nav.setBackgroundColor(WHITE);
        nav.setPadding(dp(8), dp(7), dp(8), dp(7));
        for (int i = 0; i < TABS.length; i++) {
            final int index = i;
            navigation[i] = action(TABS[i], false, () -> open(index));
            var slot = new LinearLayout.LayoutParams(0, -2, 1);
            slot.setMargins(dp(2), 0, dp(2), 0);
            nav.addView(navigation[i], slot);
        }
        root.addView(nav);
        setContentView(root);
        savedCount = getPreferences(MODE_PRIVATE).getInt("nodeCount", 0);
        if (saved != null) {
            orderByDelay = saved.getBoolean("sortDelay");
            search.setText(saved.getString("search", ""));
        }
        open(saved == null ? 0 : Math.max(0, Math.min(3, saved.getInt("page"))));
        worker.execute(() -> {
            var loaded = ProfileQuota.load(this);
            List<String> indexed = Collections.emptyList();
            try { indexed = Profile.loadNodes(this); }
            catch (Exception | LinkageError ignored) { }
            var discovered = indexed;
            ui.post(() -> {
                if (isDestroyed()) return;
                if (!busy) quota = loaded;
                if (savedNodes.isEmpty() && !discovered.isEmpty()) {
                    savedNodes = discovered;
                    savedCount = discovered.size() - 1;
                }
                render();
            });
        });
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        state.putInt("page", page);
        state.putBoolean("sortDelay", orderByDelay);
        state.putString("search", filter);
        super.onSaveInstanceState(state);
    }
    @Override protected void onStart() { super.onStart(); ui.post(refresh); }
    @Override protected void onStop() { ui.removeCallbacks(refresh); super.onStop(); }
    @Override protected void onDestroy() { worker.shutdown(); super.onDestroy(); }

    void buildDashboard(LinearLayout parent) {
        var hero = card(parent, HERO);
        hero.setPadding(dp(20), dp(20), dp(20), dp(20));
        connection = text("", 13, MINT, true);
        active = text("", 25, Color.WHITE, true);
        connectionNote = text("", 14, PALE, false);
        hero.addView(connection);
        put(hero, active, 9);
        put(hero, connectionNote, 6);
        power = action("连接 VPN", true, this::toggle);
        style(power, MINT, HERO);
        put(hero, power, 20);

        var live = card(parent, WHITE);
        var metrics = row();
        download = metric(metrics, "实时下载");
        upload = metric(metrics, "实时上传");
        download.setTextColor(GREEN);
        upload.setTextColor(nightLine());
        live.addView(metrics);
        trafficPlot = new TrafficPlot(this, GREEN, nightLine(), EDGE);
        var chart = new LinearLayout.LayoutParams(-1, dp(57));
        chart.topMargin = dp(7);
        live.addView(trafficPlot, chart);
        trafficPlot.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        var routing = card(parent, WHITE);
        routing.addView(text("分流策略", 13, MUTED, false));
        policy = text("", 19, BLACK, true);
        put(routing, policy, 4);
        var shortcuts = row();
        String[] shortLabels = {"ikerRule", "规则", "全局", "直连"};
        for (int i = 0; i < MODES.length; i++) {
            final String mode = MODES[i];
            quickModes[i] = action(shortLabels[i], false, () -> switchMode(mode));
            quickModes[i].setPadding(dp(3), dp(5), dp(3), dp(5));
            quickModes[i].setContentDescription(MODE_LABELS[i]);
            var slot = new LinearLayout.LayoutParams(0, -2, 1);
            if (i < MODES.length - 1) slot.rightMargin = dp(5);
            shortcuts.addView(quickModes[i], slot);
        }
        put(routing, shortcuts, 10);
        var plan = card(parent, WHITE);
        plan.addView(text("订阅余量", 13, MUTED, false));
        remaining = text("", 20, BLACK, true);
        put(plan, remaining, 5);
        put(plan, action("管理订阅", false, () -> open(2)), 10);
    }

    void buildNodes(LinearLayout parent) {
        var controls = card(parent, WHITE);
        nodeHeading = text("", 14, MUTED, false);
        controls.addView(nodeHeading);
        var buttons = row();
        measure = action("测试节点", true, this::measureNodes);
        sortNodes = action("按延迟排序", false, () -> {
            orderByDelay = !orderByDelay;
            shownNodes = null;
            render();
        });
        side(buttons, measure, sortNodes);
        put(controls, buttons, 9);
        var regions = row();
        for (NodeRegion region : NodeRegion.values()) {
            Button button = action(region.label, false, () -> filterNodeRegion(region));
            button.setPadding(dp(4), dp(5), dp(4), dp(5));
            var slot = new LinearLayout.LayoutParams(0, -2, 1);
            if (region != NodeRegion.US) slot.rightMargin = dp(5);
            regions.addView(button, slot);
            nodeFilters.put(region, button);
        }
        updateNodeFilters();
        put(controls, regions, 8);
        search = input("搜索节点名称", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        search.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) {
                filter = s.toString().trim().toLowerCase(Locale.ROOT);
                shownNodes = null;
                render();
            }
            @Override public void afterTextChanged(Editable s) {}
        });
        put(controls, search, 10);
        nodeRows = card(parent, WHITE);
        emptyNodes = text("", 14, MUTED, false);
        emptyNodes.setVisibility(View.GONE);
        nodeRows.addView(emptyNodes);
    }

    void buildProfiles(LinearLayout parent) {
        var plans = card(parent, WHITE);
        profileName = text("", 20, BLACK, true);
        profileDetails = text("", 13, MUTED, false);
        profileQuota = text("", 17, BLACK, true);
        dates = text("", 13, MUTED, false);
        plans.addView(profileName);
        put(plans, profileDetails, 6);
        put(plans, profileQuota, 11);
        quotaProgress = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        quotaProgress.setMax(1000);
        quotaProgress.setProgressTintList(ColorStateList.valueOf(GREEN));
        plans.addView(quotaProgress, new LinearLayout.LayoutParams(-1, dp(7)));
        put(plans, dates, 7);
        add = action("添加在线订阅", true, this::askSubscription);
        put(plans, add, 11);
        var buttons = row();
        update = action("更新订阅", false, () -> importProfile(null, null));
        importFile = action("从文件导入", false, () -> pick(YAML, false));
        side(buttons, update, importFile);
        put(plans, buttons, 8);
        profileNotice = text("", 13, GREEN, false);
        put(plans, profileNotice, 7);

        var rules = card(parent, WHITE);
        rules.addView(text("分流策略", 20, BLACK, true));
        manageMode = action("", false, this::chooseMode);
        put(rules, manageMode, 9);
        put(rules, action("查看 ikerRule 原文", false, this::showRules), 7);
        var sources = row();
        loadRules = action("导入规则文件", false, () -> pick(RULE_FILE, false));
        sync = action("从 GitHub 收取", false, () -> updateRules(null));
        side(sources, loadRules, sync);
        put(rules, sources, 7);
        ruleNotice = text("", 13, GREEN, false);
        put(rules, ruleNotice, 7);
    }

    void buildEvents(LinearLayout parent) {
        var checks = card(parent, WHITE);
        checks.addView(text("连接与配置", 20, BLACK, true));
        tool(checks, "最近请求", "查看内核记录的命中规则和出口。", this::showRequests);
        tool(checks, "分流设置", "配置哪些应用进入 VPN。", () -> AppRouting.show(this));
        tool(checks, "外部资源管理", "查看 Geo 数据和 ikerRule 的来源，更新共享规则。", this::showResources);
        tool(checks, "Logcat 日志查看器", "查看此应用的运行和连接诊断。", () -> showText("应用日志", AppDiagnostics.snapshot(), true));
        tool(checks, "设置", "网络覆盖、VPN、通知、应用外观及备份。", this::showSettings);

        var diagnostic = card(parent, WHITE);
        diagnostic.addView(text("网络工具", 20, BLACK, true));
        tool(diagnostic, "连接诊断", "查看 Android 网络、VPN、出站模式和连接状态。", this::showDiagnostics);
        tool(diagnostic, "Cloudflare 测速", "在浏览器测量当前连接的下载、上传和延迟。", () -> openUrl("https://speed.cloudflare.com/"));
        tool(diagnostic, "NAT 检测", "用 STUN 检查手机网络的 UDP 连通和地址映射。", () -> runTool("NAT 检测", NetworkTools::nat));
        tool(diagnostic, "GeoIP 查询", "使用本地数据库查询数字 IP 地址。", () ->
            ask("GeoIP 查询", "IPv4 或 IPv6 地址", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS,
                "查询", address -> runTool("GeoIP 查询", () -> NetworkTools.geo(this, address))));
        tool(diagnostic, "Google API 可用性检查", "检测 Gemini API 的连通、响应及出口地区。", this::checkGoogle);
        tool(diagnostic, "从 Switch 导入媒体", "通过 Switch 的本地 WLAN 保存照片或视频。",
            () -> startActivity(new Intent(this, SwitchMediaActivity.class)));
        var log = card(parent, WHITE);
        log.addView(text("多机日志摘要", 20, BLACK, true));
        put(log, text("导出近 7 天的摘要，或选择多个文件归并。摘要可与 Windows 版交换。", 14, MUTED, false), 7);
        var actions = row();
        export = action("导出摘要", true, this::createExport);
        merge = action("合并摘要", false, () -> pick(MERGE, true));
        side(actions, export, merge);
        put(log, actions, 11);
        logNotice = text("", 13, GREEN, false);
        put(log, logNotice, 7);
        var latest = card(parent, WHITE);
        latest.addView(text("最近活动", 20, BLACK, true));
        eventRows = column();
        put(latest, eventRows, 8);
    }

    void tool(LinearLayout parent, String name, String note, Runnable run) {
        var option = column();
        option.setPadding(dp(10), dp(9), dp(10), dp(9));
        option.setMinimumHeight(dp(56));
        option.addView(text(name, 15, BLACK, true));
        put(option, text(note, 12, MUTED, false), 3);
        option.setBackground(ripple(WHITE));
        option.setFocusable(true);
        option.setOnClickListener(view -> run.run());
        put(parent, option, 3);
    }

    void showRequests() {
        List<String> events = TunnelService.status.events;
        showText("最近请求", events.isEmpty() ? "当前没有可查看的路由记录。" : String.join("\n\n", events), false);
    }

    void showResources() {
        var options = new String[]{"查看 ikerRule 原文", "导入本地规则", "从 GitHub 收取", "GeoSite / GeoIP 数据"};
        new AlertDialog.Builder(this).setTitle("外部资源管理").setItems(options, (dialog, i) -> {
            if (i == 0) showRules();
            else if (i == 1) pick(RULE_FILE, false);
            else if (i == 2) updateRules(null);
            else {
                var ip = new java.io.File(getFilesDir(), AndroidRules.GEO_IP);
                var sites = new java.io.File(getFilesDir(), AndroidRules.GEO_SITE);
                showText("Geo 数据", AndroidRules.GEO_IP + (ip.isFile() ? "  ·  本机已安装" : "  ·  随应用提供") +
                    "\n\n" + AndroidRules.GEO_SITE + (sites.isFile() ? "  ·  本机已安装" : "  ·  随应用提供") +
                    "\n\n这两份数据用于 ikerRule 的地区和站点匹配。", false);
            }
        }).setNegativeButton("关闭", null).show();
    }

    void showSettings() {
        var menu = new String[]{"覆盖与 VPN", "通知", "应用", "按应用分流", "添加系统快捷开关", "备份与恢复", "关于"};
        new AlertDialog.Builder(this).setTitle("设置").setItems(menu, (dialog, index) -> {
            switch (index) {
                case 0: VpnSettings.show(this); break;
                case 1: VpnSettings.showNotifications(this); break;
                case 2: AppSettings.show(this); break;
                case 3: AppRouting.show(this); break;
                case 4: TunnelTile.requestAdd(this); break;
                case 5: showBackup(); break;
                default: showText("关于 " + NAME, NAME + " Android" + appVersion() + "\n\n内核　Mihomo 1.19.34\n\n" +
                    "订阅地址使用本机 Android Keystore 加密。日志摘要、规则文件和备份通过你选择的文件位置读写。", false);
            }
        }).setNegativeButton("关闭", null).show();
    }

    String appVersion() {
        try { return " " + getPackageManager().getPackageInfo(getPackageName(), 0).versionName; }
        catch (android.content.pm.PackageManager.NameNotFoundException ignored) { return ""; }
    }

    void showBackup() {
        new AlertDialog.Builder(this).setTitle("备份与恢复")
            .setItems(new String[]{"导出应用设置和 ikerRule", "导入应用设置和 ikerRule"}, (dialog, index) -> {
                if (index == 1) pick(RESTORE, false);
                else createDocument(BACKUP, "personaltunnel-android-backup.json");
            }).setNegativeButton("取消", null).show();
    }

    void checkGoogle() {
        var key = input("Gemini API 密钥，可留空", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        var box = column();
        box.setPadding(dp(20), dp(9), dp(20), dp(9));
        box.addView(text("不填密钥也可检查网络连通。密钥只发送给 Google 进行本次检测。", 13, MUTED, false));
        put(box, key, 8);
        new AlertDialog.Builder(this).setTitle("Google API 可用性检查").setView(box)
            .setPositiveButton("检测", (dialog, button) -> {
                String value = key.getText().toString().trim();
                key.setText("");
                var core = TunnelService.diagnosticCore();
                runTool("Google API 可用性检查", () -> RoutedDiagnostics.google(core, value));
            }).setNegativeButton("取消", null).show();
    }

    void openUrl(String address) {
        try { startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(address))); }
        catch (RuntimeException error) { toast("当前没有可用的浏览器。"); }
    }

    interface Diagnostic { String execute() throws Exception; }
    void runTool(String name, Diagnostic check) {
        if (busy) { toast("请等待当前操作完成。"); return; }
        busy = true;
        logMessage = name + "正在运行…";
        render();
        worker.execute(() -> {
            String report;
            String message;
            try {
                report = check.execute();
                message = name + "已完成。";
                AppDiagnostics.record("工具", message);
            } catch (Exception error) {
                report = error instanceof IOException && error.getMessage() != null
                    ? error.getMessage() : "检测没有完成，可检查网络或输入后重试。";
                message = name + "未完成。";
            }
            String body = report, status = message;
            ui.post(() -> {
                if (isDestroyed()) return;
                busy = false;
                logMessage = status;
                render();
                showText(name, body, false);
            });
        });
    }

    void render() {
        var state = TunnelService.status;
        var currentProfile = Profile.latestFile(this);
        boolean exists = currentProfile.exists();
        boolean online = Profile.subscription(this).exists();
        if (state.connected) startingUntil = 0;
        boolean starting = state.connecting || SystemClock.elapsedRealtime() < startingUntil;
        var progress = state.connected || starting ? TunnelService.probeProgress() : NodeLatencyCheck.report(currentProfile);
        String mode = state.connected || state.connecting ? state.routingMode : AndroidRules.mode(this);
        String label = modeLabel(mode);
        boolean direct = "direct".equals(mode);
        String selected = state.activeNode.isEmpty() ? state.selection : state.activeNode;
        connection.setText(state.proxyUnavailable ? TunnelService.PROXY_UNAVAILABLE :
            state.connected ? "VPN 已连接" : starting ? "VPN 正在连接" : "VPN 未连接");
        active.setText(state.connected ? direct ? "直连" : selected.isEmpty() ? "正在选择节点" : nodeLabel(selected)
            : starting ? "正在建立隧道" : exists ? "准备连接" : "添加订阅以开始");
        int delay = state.latencies.getOrDefault(selected, -1);
        connectionNote.setText(!state.connected ? starting && progress != null ? progress.message :
            starting ? "正在启动 Android VPN…" : state.message :
            label + (!direct && delay > 0 ? "  ·  " + delay + " ms" : "") +
                (state.proxyUnavailable ? "  ·  请检查节点或上游网络" :
                    progress != null && progress.measuring ? "  ·  正在直连测速" : ""));
        power.setText(state.connected || starting ? "断开连接" : exists ? "连接 VPN" : "添加订阅");
        power.setEnabled(!busy || state.connected || starting);
        download.setText(rate(state.downloadBytesPerSecond));
        upload.setText(rate(state.uploadBytesPerSecond));
        trafficPlot.update(state.connected, state.downloadBytesPerSecond, state.uploadBytesPerSecond);
        policy.setText(label);
        manageMode.setText(label + "  ›");
        manageMode.setEnabled(!starting && !busy);
        if (!mode.equals(styledMode)) {
            styledMode = mode;
            for (int index = 0; index < MODES.length; index++) {
                boolean chosen = mode.equals(MODES[index]);
                quickModes[index].setSelected(chosen);
                style(quickModes[index], chosen ? GREEN : SOFT, chosen ? PRIMARY_INK : GREEN);
            }
        }
        for (var button : quickModes) button.setEnabled(!starting && !busy);

        int count = state.nodes.isEmpty() ? savedCount
            : state.nodes.size() - (state.nodes.contains(Core.AUTOMATIC) ? 1 : 0);
        profileName.setText(online ? "在线订阅" : exists ? "本地 YAML" : "尚未添加订阅");
        String updated = exists ? new java.text.SimpleDateFormat("MM-dd HH:mm", Locale.CHINA)
            .format(new java.util.Date(currentProfile.lastModified())) : "";
        int configCount = !currentProfile.equals(Profile.file(this)) && savedCount > 0 ? savedCount : count;
        profileDetails.setText(exists ? (configCount > 0 ? configCount + " 个节点  ·  " : "") + "最近配置 " + updated :
            "支持 HTTPS 订阅链接、链接文本文件和本地 ClashMeta YAML。");
        String balance = quota == null ? "暂未读取余量" : quota.unlimited ? "不限流量" :
            quota.remainingBytes == null ? "服务商未提供余量" : amount(quota.remainingBytes) + " 剩余";
        remaining.setText(exists ? balance : "尚无订阅");
        profileQuota.setText(exists ? balance + (quota != null && quota.totalBytes != null
            ? " / " + amount(quota.totalBytes) : "") : "");
        boolean hasProgress = quota != null && quota.usedBytes != null && quota.totalBytes != null && quota.totalBytes > 0;
        quotaProgress.setVisibility(hasProgress ? View.VISIBLE : View.GONE);
        if (hasProgress) quotaProgress.setProgress((int) Math.min(1000, 1000d * quota.usedBytes / quota.totalBytes));
        var cycle = new ArrayList<String>();
        if (quota != null && quota.nextResetDate != null) cycle.add("流量重置 " + quota.nextResetDate);
        if (quota != null && quota.expiresAtEpochSeconds != null)
            cycle.add("套餐到期 " + Instant.ofEpochSecond(quota.expiresAtEpochSeconds).atZone(ZoneId.systemDefault()).toLocalDate());
        showMessage(dates, String.join("  ·  ", cycle));
        showMessage(profileNotice, profileMessage);
        showMessage(ruleNotice, ruleMessage);
        showMessage(logNotice, logMessage);
        add.setEnabled(!busy && !starting);
        importFile.setEnabled(!busy && !starting);
        update.setEnabled(!busy && !starting && online);
        loadRules.setEnabled(!busy);
        sync.setEnabled(!busy);
        export.setEnabled(!busy);
        merge.setEnabled(!busy);
        boolean measuring = state.measuring || NodeLatencyCheck.runningOffline() || (progress != null && progress.measuring);
        measure.setEnabled(exists && !busy && !starting && !measuring);
        measure.setText(measuring ? "正在测速…" : "测试节点");
        sortNodes.setText(orderByDelay ? "按订阅排序" : "按延迟排序");
        nodeHeading.setText(progress != null ? progress.message
            : state.connected ? (direct ? "直连模式  ·  " : "") + count + " 个节点  ·  " + state.message
            : starting ? "正在连接 VPN…"
            : exists ? "可在 VPN 未连接时测试订阅节点。" : "导入订阅后即可测试节点。");
        if (page == 1) renderNodes(state, progress);
        if (page == 3) renderEvents(state.events);
    }

    void measureNodes() {
        if (busy || NodeLatencyCheck.runningOffline()) return;
        if (TunnelService.status.connected) command(TunnelService.MEASURE_ALL);
        else if (!TunnelService.status.connecting && SystemClock.elapsedRealtime() >= startingUntil)
            NodeLatencyCheck.startOffline(this);
        render();
    }

    void filterNodeRegion(NodeRegion region) {
        if (nodeRegion == region) return;
        nodeRegion = region;
        getPreferences(MODE_PRIVATE).edit().putString("nodeListRegion", region.name()).apply();
        updateNodeFilters();
        shownNodes = null;
        render();
    }

    void updateNodeFilters() {
        for (var entry : nodeFilters.entrySet()) {
            boolean selected = entry.getKey() == nodeRegion;
            entry.getValue().setSelected(selected);
            style(entry.getValue(), selected ? GREEN : SOFT, selected ? PRIMARY_INK : GREEN);
        }
    }

    void renderNodes(TunnelService.Status state, NodeLatencyCheck.Report progress) {
        if (nodeRows == null) return;
        var names = !state.nodes.isEmpty() ? state.nodes : !savedNodes.isEmpty() ? savedNodes
            : progress == null ? Collections.<String>emptyList() : progress.nodes;
        if (shownProbe == progress && shownNodes != null && shownNodes.connected == state.connected &&
            shownNames.equals(names) &&
            shownNodes.latencies.equals(state.latencies) && shownNodes.downloads.equals(state.downloads) &&
            shownNodes.selection.equals(state.selection) &&
            shownNodes.activeNode.equals(state.activeNode) && shownNodes.routingMode.equals(state.routingMode)) return;
        shownNodes = state;
        shownProbe = progress;
        shownNames = names;
        var latencies = new LinkedHashMap<>(state.latencies);
        var downloads = new LinkedHashMap<>(state.downloads);
        if (progress != null) latencies.putAll(progress.latencies);
        if (progress != null) downloads.putAll(progress.downloads);
        var filtered = new ArrayList<String>();
        for (String name : names) {
            if (nodeRegion.matches(name) && nodeLabel(name).toLowerCase(Locale.ROOT).contains(filter)) filtered.add(name);
        }
        if (orderByDelay) filtered.sort((a, b) -> Integer.compare(latencyOrder(latencies, a), latencyOrder(latencies, b)));
        var visibleNames = new HashSet<>(filtered);
        for (var rows = nodeViews.entrySet().iterator(); rows.hasNext();) {
            var old = rows.next();
            if (visibleNames.contains(old.getKey())) continue;
            nodeRows.removeView(old.getValue().view);
            rows.remove();
        }
        emptyNodes.setVisibility(filtered.isEmpty() ? View.VISIBLE : View.GONE);
        if (filtered.isEmpty()) {
            emptyNodes.setText(names.isEmpty() ? "暂无节点结果" : nodeRegion == NodeRegion.ALL ? "没有匹配的节点"
                : nodeRegion == NodeRegion.JAPAN ? "没有匹配的日本节点" : "没有匹配的美国节点");
            return;
        }
        for (int index = 0; index < filtered.size(); index++) {
            String name = filtered.get(index);
            boolean selected = name.equals(state.selection);
            boolean inUse = name.equals(state.activeNode) && !"direct".equals(state.routingMode);
            var entry = nodeViews.computeIfAbsent(name, NodeRow::new);
            int position = nodeRows.indexOfChild(entry.view);
            if (position != index + 1) {
                if (position >= 0) nodeRows.removeViewAt(position);
                nodeRows.addView(entry.view, index + 1);
            }
            entry.update(state.connected, selected, inUse, latencyDetail(name, latencies.get(name), progress),
                Core.AUTOMATIC.equals(name) ? "" : downloadDetail(downloads.get(name)));
        }
    }

    private final class NodeRow {
        final LinearLayout view = row();
        final TextView title, badge, latency, speed;
        boolean highlighted, active;

        NodeRow(String name) {
            view.setGravity(Gravity.CENTER_VERTICAL);
            view.setMinimumHeight(dp(49));
            view.setPadding(dp(10), dp(7), dp(10), dp(7));
            var labels = column();
            title = text(nodeLabel(name), 14, BLACK, false);
            badge = text("", 12, GREEN, false);
            badge.setVisibility(View.GONE);
            labels.addView(title);
            labels.addView(badge);
            view.addView(labels, new LinearLayout.LayoutParams(0, -2, 1));
            var metrics = column();
            metrics.setGravity(Gravity.END);
            metrics.setPadding(dp(8), 0, 0, 0);
            latency = text("", 13, MUTED, false);
            speed = text("", 12, MUTED, false);
            speed.setVisibility(View.GONE);
            metrics.addView(latency);
            metrics.addView(speed);
            view.addView(metrics);
            view.setBackground(ripple(WHITE));
            view.setOnClickListener(clicked -> command(TunnelService.SWITCH, "node", name));
            var slot = new LinearLayout.LayoutParams(-1, -2);
            slot.topMargin = dp(3);
            view.setLayoutParams(slot);
        }

        void update(boolean connected, boolean selected, boolean inUse, String delay, String download) {
            if (highlighted != (selected || inUse)) {
                highlighted = selected || inUse;
                title.setTypeface(highlighted ? Typeface.create("sans-serif-medium", Typeface.NORMAL) : Typeface.DEFAULT);
                view.setBackground(ripple(highlighted ? SOFT : WHITE));
            }
            if (active != inUse) {
                active = inUse;
                latency.setTextColor(inUse ? GREEN : MUTED);
                latency.setTypeface(inUse ? Typeface.create("sans-serif-medium", Typeface.NORMAL) : Typeface.DEFAULT);
            }
            String marker = inUse ? "当前使用" : selected ? "已选择" : "";
            if (!marker.contentEquals(badge.getText())) showMessage(badge, marker);
            if (!delay.contentEquals(latency.getText())) latency.setText(delay);
            if (!download.contentEquals(speed.getText())) showMessage(speed, download);
            view.setSelected(selected);
            view.setFocusable(connected);
            view.setClickable(connected);
            String description = title.getText() + "，" + delay + (download.isEmpty() ? "" : "，" + download)
                + (marker.isEmpty() ? "" : "，" + marker);
            if (!description.contentEquals(view.getContentDescription() == null ? "" : view.getContentDescription()))
                view.setContentDescription(description);
        }
    }

    void renderEvents(List<String> entries) {
        if (entries.equals(shownEvents)) return;
        shownEvents = new ArrayList<>(entries);
        eventRows.removeAllViews();
        if (entries.isEmpty()) eventRows.addView(text("连接、节点切换和路由命中会显示在这里。", 14, MUTED, false));
        for (int i = 0; i < Math.min(entries.size(), 45); i++)
            put(eventRows, text(entries.get(i), 13, BLACK, false), 7);
    }

    void toggle() {
        var state = TunnelService.status;
        if (state.connected || state.connecting || SystemClock.elapsedRealtime() < startingUntil) {
            startingUntil = 0;
            command(TunnelService.STOP);
        } else if (!Profile.latestFile(this).exists()) open(2);
        else try {
            Intent consent = VpnService.prepare(this);
            if (consent == null) startTunnel();
            else startActivityForResult(consent, VPN);
        } catch (RuntimeException error) { toast("无法打开 Android VPN 授权。"); }
    }

    void startTunnel() {
        startingUntil = SystemClock.elapsedRealtime() + 1600;
        try { startForegroundService(new Intent(this, TunnelService.class).setAction(TunnelService.START)); }
        catch (RuntimeException error) {
            startingUntil = 0;
            toast("Android 暂时无法启动 VPN。");
        }
        render();
    }

    void chooseMode() {
        if (busy || TunnelService.status.connecting) return;
        var state = TunnelService.status;
        String selected = state.connected ? state.routingMode : AndroidRules.mode(this);
        new AlertDialog.Builder(this).setTitle("分流策略")
            .setSingleChoiceItems(MODE_LABELS, java.util.Arrays.asList(MODES).indexOf(selected), (dialog, index) -> {
                switchMode(MODES[index]);
                dialog.dismiss();
            }).setNegativeButton("取消", null).show();
    }

    void switchMode(String mode) {
        if (busy || TunnelService.status.connecting || SystemClock.elapsedRealtime() < startingUntil) return;
        if (TunnelService.status.connected) command(TunnelService.ROUTING, "mode", mode);
        else AndroidRules.setMode(this, mode);
        render();
    }

    void showDiagnostics() {
        var state = TunnelService.status;
        var manager = getSystemService(ConnectivityManager.class);
        var network = manager.getActiveNetwork();
        var caps = network == null ? null : manager.getNetworkCapabilities(network);
        String networkType = caps == null ? "无可用网络" : caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ? "Wi-Fi"
            : caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) ? "移动网络"
            : caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) ? "以太网" : "可用网络";
        String validation = caps == null ? "" : caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
            ? "（Android 已验证互联网连通性）" : "（Android 未标记为已验证）";
        String mode = state.connected ? state.routingMode : AndroidRules.mode(this);
        String node = state.activeNode.isEmpty() || "direct".equals(mode) ? "—" : nodeLabel(state.activeNode);
        showText("连接诊断", "网络　" + networkType + validation + "\n\nVPN　" + state.message +
            "\n\n分流　" + modeLabel(mode) + "\n\n节点　" + node + "\n\n下载　" + rate(state.downloadBytesPerSecond) +
            "　上传　" + rate(state.uploadBytesPerSecond), false);
    }

    void askSubscription() {
        if (busy) return;
        ask("添加在线订阅", "粘贴 HTTPS 订阅链接", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI |
            InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS, "导入", value -> {
                if (value.startsWith("https://")) importProfile(value, null);
                else toast("请输入 HTTPS 订阅链接。");
            });
    }

    void importProfile(String address, Uri document) {
        if (busy) return;
        busy = true;
        profileMessage = "正在读取和校验订阅…";
        render();
        worker.execute(() -> {
            String message;
            Profile.Update refreshed = null;
            String stage = "读取文件";
            ProfileQuota.Snapshot newQuota = null;
            try {
                byte[] data;
                String header = null;
                String resolved = document == null ? address == null ? Profile.saved(this) : address : "";
                if (document != null) {
                    try (var stream = readDocument(document)) { data = Profile.read(stream); }
                    if (data.length < 8192) {
                        var candidate = new String(data, java.nio.charset.StandardCharsets.UTF_8).trim();
                        if (candidate.startsWith("https://") && candidate.chars().noneMatch(Character::isWhitespace))
                            resolved = candidate;
                    }
                } else data = null;
                if (data == null || !resolved.isEmpty()) {
                    stage = "下载订阅";
                    var result = Profile.fetch(resolved);
                    data = result.data;
                    header = result.usageHeader;
                }
                stage = "内核校验";
                refreshed = Profile.save(this, data);
                stage = "保存订阅";
                Profile.remember(this, resolved);
                ProfileQuota.save(this, data, header);
                newQuota = ProfileQuota.load(this);
                message = refreshed.summary();
            } catch (Exception | LinkageError error) {
                String cause = safeOperationDetail(error);
                message = "订阅刷新失败 · " + stage + "（" + cause + "）。";
                AppDiagnostics.record("配置", message);
            }
            var applied = refreshed;
            String status = message;
            var snapshot = newQuota;
            ui.post(() -> {
                if (isDestroyed()) return;
                busy = false;
                if (applied != null) {
                    savedNodes = applied.nodes;
                    savedCount = applied.nodes.size() - 1;
                    if (snapshot != null) quota = snapshot;
                    getPreferences(MODE_PRIVATE).edit().putInt("nodeCount", savedCount).apply();
                }
                profileMessage = status;
                render();
            });
        });
    }

    static String safeOperationDetail(Throwable error) {
        String detail = error.getMessage();
        if (detail != null && (detail.matches("下载失败：HTTP [0-9]{3}") ||
            detail.matches("Mihomo 未就绪（[a-zA-Z0-9\u4e00-\u9fff ，-]{1,60}）。") ||
            detail.matches("无法启动 Mihomo，Android 错误码 [0-9]+") ||
            detail.equals("没有读取到节点。请导入 ClashMeta YAML。") ||
            detail.equals("订阅没有可用节点。") ||
            detail.equals("刷新后的节点与订阅不一致。") ||
            detail.equals("没有测到可用节点。") ||
            detail.equals("当前没有可用于测速的网络。") ||
            detail.equals("测速期间默认网络发生变化，请重新测速。") ||
            detail.equals("当前网络由其他 VPN 接管，无法直连测速。"))) return detail;
        return error.getClass().getSimpleName();
    }

    void updateRules(Uri file) {
        if (busy) return;
        busy = true;
        ruleMessage = "正在校验共享规则…";
        render();
        worker.execute(() -> {
            String message;
            try {
                int count;
                if (file == null) count = AndroidRules.download(this);
                else try (var stream = readDocument(file)) { count = AndroidRules.install(this, stream); }
                message = "已保存 " + count + " 条规则" + (TunnelService.status.connected ? "，下次连接生效。" : "。");
            } catch (Exception error) { message = "未能更新 ikerRule。请检查访问权限、文件格式和网络。"; }
            finishTool(2, message, null);
        });
    }

    void showRules() {
        worker.execute(() -> {
            String content;
            try { content = AndroidRules.sharedText(this); }
            catch (Exception error) {
                String detail = error.getMessage();
                content = "暂时无法读取 ikerRule 配置。\n" + error.getClass().getSimpleName() +
                    (detail == null ? "" : "  ·  " + detail);
            }
            String report = content;
            ui.post(() -> { if (!isDestroyed()) showText("ikerRule 配置", report, true); });
        });
    }

    void createExport() {
        if (busy) return;
        try { createDocument(EXPORT, AndroidLogExchange.fileName(this)); }
        catch (IOException error) { toast("无法生成摘要文件名。"); }
    }

    void createDocument(int request, String suggestedName) {
        if (busy) return;
        var document = new Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
            .setType("application/json").putExtra(Intent.EXTRA_TITLE, suggestedName);
        try { startActivityForResult(document, request); }
        catch (RuntimeException error) { toast("无法打开文件保存窗口。"); }
    }

    void backupSettings(Uri location, boolean restore) {
        if (busy) return;
        busy = true;
        worker.execute(() -> {
            boolean success = false;
            try {
                if (restore) {
                    try (var source = readDocument(location)) { AppSettings.restore(this, source); }
                } else {
                    try (var target = getContentResolver().openOutputStream(location, "wt")) {
                        if (target == null) throw new IOException("No backup destination");
                        AppSettings.export(this, target);
                    }
                }
                success = true;
            } catch (Exception ignored) { }
            boolean saved = success;
            ui.post(() -> {
                if (isDestroyed()) return;
                busy = false;
                toast(saved ? restore ? "已恢复应用设置和 ikerRule。" : "已导出设置备份。" : "无法读取或保存设置备份。");
                if (saved && restore) recreate();
                else render();
            });
        });
    }

    void exchangeLogs(Uri output, List<Uri> inputs) {
        if (busy) return;
        busy = true;
        logMessage = "正在处理日志摘要…";
        render();
        worker.execute(() -> {
            String message;
            String report = null;
            try {
                if (output == null) {
                    report = AndroidLogExchange.merge(this, inputs, 7);
                    message = "日志摘要已合并。";
                } else {
                    try (var sink = getContentResolver().openOutputStream(output, "wt")) {
                        if (sink == null) throw new IOException("No output stream");
                        AndroidLogExchange.export(this, sink, 7);
                    }
                    message = "已导出本机最近 7 天的路由摘要。";
                }
            } catch (Exception error) { message = "无法导出或合并日志摘要，请检查文件和存储授权。"; }
            finishTool(3, message, report);
        });
    }

    void finishTool(int index, String message, String report) {
        ui.post(() -> {
            if (isDestroyed()) return;
            busy = false;
            if (index == 2) ruleMessage = message;
            else logMessage = message;
            render();
            if (report != null) showText("多机日志合并", report, false);
        });
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (result != RESULT_OK) return;
        if (request == VPN) startTunnel();
        else if (data != null) {
            Uri selected = data.getData();
            if (request == YAML && selected != null) importProfile("", selected);
            else if (request == RULE_FILE && selected != null) updateRules(selected);
            else if (request == EXPORT && selected != null) exchangeLogs(selected, java.util.Collections.emptyList());
            else if (request == BACKUP && selected != null) backupSettings(selected, false);
            else if (request == RESTORE && selected != null) backupSettings(selected, true);
            else if (request == MERGE) {
                var inputs = new ArrayList<Uri>();
                var multiple = data.getClipData();
                if (multiple == null) { if (selected != null) inputs.add(selected); }
                else for (int i = 0; i < multiple.getItemCount(); i++) {
                    Uri current = multiple.getItemAt(i).getUri();
                    if (current != null) inputs.add(current);
                }
                if (!inputs.isEmpty()) exchangeLogs(null, inputs);
            }
        }
    }

    InputStream readDocument(Uri file) throws IOException {
        var stream = getContentResolver().openInputStream(file);
        if (stream == null) throw new IOException("No document stream");
        return stream;
    }

    void pick(int request, boolean multiple) {
        var intent = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*")
            .putExtra(Intent.EXTRA_ALLOW_MULTIPLE, multiple);
        if (request == YAML) intent.putExtra(DocumentsContract.EXTRA_INITIAL_URI,
            DocumentsContract.buildDocumentUri("com.android.externalstorage.documents", "primary:Download"));
        try { startActivityForResult(intent, request); }
        catch (RuntimeException error) { toast("这台设备暂时无法打开文件选择器。"); }
    }

    void command(String action) { command(action, null, null); }
    void command(String action, String key, String value) {
        var intent = new Intent(this, TunnelService.class).setAction(action);
        if (key != null) intent.putExtra(key, value);
        try { startService(intent); }
        catch (RuntimeException error) { toast("暂时无法控制 VPN。"); }
    }

    void ask(String title, String hint, int type, String action, Consumer<String> submit) {
        var field = input(hint, type);
        var holder = column();
        holder.setPadding(dp(20), dp(7), dp(20), dp(7));
        holder.addView(field);
        new AlertDialog.Builder(this).setTitle(title).setView(holder).setNegativeButton("取消", null)
            .setPositiveButton(action, (dialog, button) -> {
                String value = field.getText().toString().trim();
                field.setText("");
                submit.accept(value);
            }).show();
    }

    void showText(String title, String content, boolean mono) {
        var scroll = new ScrollView(this);
        var body = text(content, 13, BLACK, false);
        body.setTextIsSelectable(true);
        body.setPadding(dp(19), dp(9), dp(19), dp(14));
        if (mono) body.setTypeface(Typeface.MONOSPACE);
        scroll.addView(body);
        new AlertDialog.Builder(this).setTitle(title).setView(scroll).setPositiveButton("关闭", null).show();
    }

    void open(int selected) {
        page = selected;
        title.setText(page == 0 ? NAME : TABS[page]);
        for (int i = 0; i < TABS.length; i++) {
            pages[i].setVisibility(i == page ? View.VISIBLE : View.GONE);
            navigation[i].setSelected(i == page);
            style(navigation[i], i == page ? SOFT : WHITE, i == page ? GREEN : MUTED);
        }
        render();
    }

    LinearLayout scrollPage(FrameLayout frame, int index) {
        var scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        pages[index] = scroll;
        frame.addView(scroll, new FrameLayout.LayoutParams(-1, -1));
        var content = column();
        content.setPadding(dp(16), 0, dp(16), dp(16));
        scroll.addView(content);
        return content;
    }

    LinearLayout card(LinearLayout parent, int color) {
        var card = column();
        card.setBackground(shape(color, 18, color == HERO ? HERO : EDGE));
        card.setPadding(dp(15), dp(14), dp(15), dp(14));
        put(parent, card, 9);
        return card;
    }

    TextView metric(LinearLayout parent, String label) {
        var cell = column();
        cell.addView(text(label, 13, MUTED, false));
        var value = text("—", 20, BLACK, true);
        put(cell, value, 5);
        parent.addView(cell, new LinearLayout.LayoutParams(0, -2, 1));
        return value;
    }

    TextView text(String label, int size, int color, boolean bold) {
        var text = new TextView(this);
        text.setText(label);
        text.setTextSize(size);
        text.setTextColor(color);
        if (bold) text.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        return text;
    }

    Button action(String label, boolean primary, Runnable callback) {
        var button = new Button(this);
        button.setText(label);
        button.setAllCaps(false);
        button.setTextSize(14);
        button.setMinWidth(0);
        button.setMinimumWidth(0);
        button.setMinHeight(dp(48));
        button.setMinimumHeight(dp(48));
        button.setPadding(dp(10), dp(5), dp(10), dp(5));
        button.setStateListAnimator(null);
        style(button, primary ? GREEN : SOFT, primary ? PRIMARY_INK : GREEN);
        button.setOnClickListener(view -> callback.run());
        return button;
    }

    EditText input(String hint, int type) {
        var field = new EditText(this);
        field.setInputType(type);
        field.setSingleLine(true);
        field.setHint(hint);
        field.setTextColor(BLACK);
        field.setHintTextColor(MUTED);
        field.setTextSize(15);
        field.setMinHeight(dp(49));
        field.setPadding(dp(11), dp(5), dp(11), dp(5));
        field.setBackground(shape(BG, 12, EDGE));
        field.setSaveEnabled(false);
        field.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        return field;
    }

    void style(Button button, int color, int ink) {
        button.setTextColor(new ColorStateList(new int[][]{{-android.R.attr.state_enabled}, {}}, new int[]{0xff7f8d88, ink}));
        button.setBackground(ripple(color));
    }

    GradientDrawable shape(int color, int radius, int stroke) {
        var shape = new GradientDrawable();
        shape.setColor(color);
        shape.setCornerRadius(dp(radius));
        shape.setStroke(dp(1), stroke);
        return shape;
    }

    RippleDrawable ripple(int color) {
        return new RippleDrawable(ColorStateList.valueOf(0x29145b54), shape(color, 13, color), null);
    }

    void showMessage(TextView view, String message) {
        view.setText(message);
        view.setVisibility(message.isEmpty() ? View.GONE : View.VISIBLE);
    }

    void side(LinearLayout parent, View first, View second) {
        var a = new LinearLayout.LayoutParams(0, -2, 1);
        a.rightMargin = dp(7);
        parent.addView(first, a);
        parent.addView(second, new LinearLayout.LayoutParams(0, -2, 1));
    }

    void put(LinearLayout parent, View view, int margin) {
        var slot = new LinearLayout.LayoutParams(-1, -2);
        slot.topMargin = dp(margin);
        parent.addView(view, slot);
    }

    LinearLayout column() {
        var panel = new LinearLayout(this);
        panel.setOrientation(LinearLayout.VERTICAL);
        return panel;
    }
    LinearLayout row() { return new LinearLayout(this); }
    void toast(String label) { Toast.makeText(this, label, Toast.LENGTH_SHORT).show(); }
    int dp(int value) { return Math.round(getResources().getDisplayMetrics().density * value); }
    int nightLine() { return PRIMARY_INK == Color.WHITE ? 0xff7f72b2 : 0xffc4b0f0; }

    static String nodeLabel(String name) { return Core.AUTOMATIC.equals(name) ? "自动选择" : name; }
    static String modeLabel(String mode) {
        for (int i = 0; i < MODES.length; i++) if (MODES[i].equals(mode)) return MODE_LABELS[i];
        return MODE_LABELS[1];
    }
    static int latencyOrder(Map<String, Integer> latencies, String name) {
        if (Core.AUTOMATIC.equals(name)) return 0;
        int delay = latencies.getOrDefault(name, 0);
        return delay > 0 ? delay : Integer.MAX_VALUE;
    }
    private static String latencyDetail(String name, Integer delay, NodeLatencyCheck.Report progress) {
        if (Core.AUTOMATIC.equals(name)) return "自动";
        if (progress != null && progress.measuring && progress.nodes.contains(name) && !progress.latencies.containsKey(name))
            return progress.testing.contains(name) ? "正在测" : "排队中";
        return delay == null ? "未测" : delay > 0 ? delay + " ms" : "失败";
    }
    private static String downloadDetail(NodeLatencyCheck.Download sample) {
        if (sample == null) return "下载未测";
        switch (sample.state) {
            case DONE: return String.format(Locale.ROOT, "↓ %.2f Mbps", sample.mbps);
            case SKIPPED: return "下载未入围";
            case QUEUED: return "下载排队中";
            case TESTING: return "正在测下载";
            default: return "下载失败";
        }
    }
    static String amount(long bytes) { return String.format(Locale.CHINA, "%.1f GiB", bytes / 1073741824d); }
    static String rate(long bytes) {
        if (bytes < 0) return "—";
        if (bytes < 1000) return bytes + " B/s";
        if (bytes < 1000000) return String.format(Locale.CHINA, "%.1f KB/s", bytes / 1000d);
        return String.format(Locale.CHINA, "%.1f MB/s", bytes / 1000000d);
    }
}
