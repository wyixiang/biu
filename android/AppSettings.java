package net.personaltunnel.app;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;
import android.util.Base64;
import android.util.JsonReader;
import android.util.JsonToken;
import android.view.View;
import android.widget.CheckBox;
import android.widget.LinearLayout;
import android.widget.RadioButton;
import android.widget.RadioGroup;
import android.widget.ScrollView;
import android.widget.TextView;
import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.StringReader;
import java.nio.ByteBuffer;
import java.nio.charset.CharacterCodingException;
import java.nio.charset.CodingErrorAction;
import java.nio.charset.StandardCharsets;
import org.json.JSONException;
import org.json.JSONObject;

final class AppSettings {
    static final int SYSTEM = 0, LIGHT = 1, DARK = 2;
    private static final int MAX_BACKUP_BYTES = 384 * 1024, MAX_RULE_BYTES = 256 * 1024;
    private static final String STORE = "app-settings";
    private static final String THEME = "theme", SCREEN = "keepScreenOn", COVER = "coverRecents";
    private static final String HIDE = "hideRecents", LOGCAT = "logcat";

    static int theme(Context context) {
        int value = prefs(context).getInt(THEME, SYSTEM);
        return value >= SYSTEM && value <= DARK ? value : SYSTEM;
    }

    static boolean keepScreenOn(Context context) { return prefs(context).getBoolean(SCREEN, false); }
    static boolean coverRecents(Context context) { return prefs(context).getBoolean(COVER, false); }
    static boolean hideRecents(Context context) { return prefs(context).getBoolean(HIDE, false); }
    static boolean logcat(Context context) { return prefs(context).getBoolean(LOGCAT, false); }

    static void show(Activity activity) {
        var existing = load(activity);
        int inset = Math.round(24 * activity.getResources().getDisplayMetrics().density);
        var content = new LinearLayout(activity);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(inset, inset / 2, inset, inset);

        var title = new TextView(activity);
        title.setText("外观");
        title.setTextSize(16);
        content.addView(title);
        var theme = new RadioGroup(activity);
        String[] labels = {"跟随系统", "浅色", "深色"};
        int[] ids = new int[labels.length];
        for (int i = 0; i < labels.length; i++) {
            var button = new RadioButton(activity);
            ids[i] = View.generateViewId();
            button.setId(ids[i]);
            button.setText(labels[i]);
            theme.addView(button);
        }
        theme.check(ids[existing.theme]);
        content.addView(theme);
        var screen = check(activity, content, "在应用前台时保持屏幕亮起", existing.keepScreen);
        boolean canCover = Build.VERSION.SDK_INT >= 33;
        var cover = check(activity, content, canCover ? "遮盖最近任务预览" : "遮盖最近任务预览（Android 13+）",
            existing.coverRecents);
        cover.setEnabled(canCover);
        var hide = check(activity, content, "从最近任务中隐藏应用", existing.hideRecents);
        var log = check(activity, content, "将诊断摘要写入 Android Logcat", existing.logcat);

        var scroll = new ScrollView(activity);
        scroll.addView(content);
        new AlertDialog.Builder(activity).setTitle("应用设置").setView(scroll)
            .setNegativeButton("取消", null).setPositiveButton("保存", (dialog, which) -> {
                int checked = theme.getCheckedRadioButtonId();
                int selected = checked == ids[LIGHT] ? LIGHT : checked == ids[DARK] ? DARK : SYSTEM;
                var next = new Values(selected, screen.isChecked(), cover.isChecked(), hide.isChecked(), log.isChecked());
                if (same(existing, next)) return;
                save(activity, next);
                activity.recreate();
            }).show();
    }

    static void export(Context context, OutputStream output) throws IOException {
        var values = load(context);
        byte[] rules = AndroidRules.sharedText(context).getBytes(StandardCharsets.UTF_8);
        if (rules.length == 0 || rules.length > MAX_RULE_BYTES) throw new IOException("共享规则大小无效。");
        try {
            var settings = new JSONObject().put(THEME, values.theme).put(SCREEN, values.keepScreen)
                .put(COVER, values.coverRecents).put(HIDE, values.hideRecents).put(LOGCAT, values.logcat);
            var backup = new JSONObject().put("version", 1).put("settings", settings)
                .put("ikerRule", Base64.encodeToString(rules, Base64.NO_WRAP));
            output.write(backup.toString().getBytes(StandardCharsets.UTF_8));
            output.flush();
        } catch (JSONException ex) {
            throw new IOException("无法生成应用备份。", ex);
        }
    }

    static void restore(Context context, InputStream input) throws Exception {
        String text;
        try {
            text = StandardCharsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(readBackup(input))).toString();
        } catch (CharacterCodingException ex) {
            throw new IOException("应用备份格式无效。", ex);
        }
        byte[] rules = null;
        Values next = null;
        boolean version = false;
        try (var reader = new JsonReader(new StringReader(text))) {
            reader.beginObject();
            while (reader.hasNext()) {
                switch (reader.nextName()) {
                    case "version":
                        if (version || reader.peek() != JsonToken.NUMBER || !"1".equals(reader.nextString()))
                            throw invalidBackup();
                        version = true;
                        break;
                    case "settings":
                        if (next != null) throw invalidBackup();
                        next = readSettings(reader);
                        break;
                    case "ikerRule":
                        if (rules != null || reader.peek() != JsonToken.STRING) throw invalidBackup();
                        String encoded = reader.nextString();
                        if (encoded.length() > ((MAX_RULE_BYTES + 2) / 3) * 4) throw invalidBackup();
                        rules = Base64.decode(encoded, Base64.NO_WRAP);
                        if (rules.length == 0 || rules.length > MAX_RULE_BYTES) throw invalidBackup();
                        break;
                    default: throw invalidBackup();
                }
            }
            reader.endObject();
            if (!version || next == null || rules == null || reader.peek() != JsonToken.END_DOCUMENT)
                throw invalidBackup();
        } catch (IllegalArgumentException | IllegalStateException ex) {
            throw new IOException("应用备份格式无效。", ex);
        }
        try (var candidate = new ByteArrayInputStream(rules)) { AndroidRules.install(context, candidate); }
        save(context, next);
    }

    private static Values readSettings(JsonReader reader) throws IOException {
        int theme = -1;
        Boolean screen = null, cover = null, hide = null, logcat = null;
        reader.beginObject();
        while (reader.hasNext()) {
            switch (reader.nextName()) {
                case THEME:
                    if (theme >= 0 || reader.peek() != JsonToken.NUMBER) throw invalidBackup();
                    String value = reader.nextString();
                    if (!value.equals("0") && !value.equals("1") && !value.equals("2")) throw invalidBackup();
                    theme = value.charAt(0) - '0';
                    break;
                case SCREEN: screen = flag(reader, screen); break;
                case COVER: cover = flag(reader, cover); break;
                case HIDE: hide = flag(reader, hide); break;
                case LOGCAT: logcat = flag(reader, logcat); break;
                default: throw invalidBackup();
            }
        }
        reader.endObject();
        if (theme < 0 || screen == null || cover == null || hide == null || logcat == null) throw invalidBackup();
        return new Values(theme, screen, cover, hide, logcat);
    }

    private static boolean flag(JsonReader reader, Boolean previous) throws IOException {
        if (previous != null || reader.peek() != JsonToken.BOOLEAN) throw invalidBackup();
        return reader.nextBoolean();
    }

    private static byte[] readBackup(InputStream input) throws IOException {
        if (input == null) throw invalidBackup();
        var output = new ByteArrayOutputStream();
        byte[] buffer = new byte[8192];
        int n;
        while ((n = input.read(buffer)) != -1) {
            if (output.size() + n > MAX_BACKUP_BYTES) throw new IOException("应用备份超过 384 KiB。");
            output.write(buffer, 0, n);
        }
        return output.toByteArray();
    }

    private static IOException invalidBackup() { return new IOException("应用备份格式或版本无效。"); }

    private static SharedPreferences prefs(Context context) {
        return context.getSharedPreferences(STORE, Context.MODE_PRIVATE);
    }

    private static Values load(Context context) {
        return new Values(theme(context), keepScreenOn(context), coverRecents(context), hideRecents(context), logcat(context));
    }

    private static void save(Context context, Values values) {
        prefs(context).edit().putInt(THEME, values.theme).putBoolean(SCREEN, values.keepScreen)
            .putBoolean(COVER, values.coverRecents).putBoolean(HIDE, values.hideRecents).putBoolean(LOGCAT, values.logcat).apply();
    }

    private static CheckBox check(Activity activity, LinearLayout parent, String label, boolean selected) {
        var option = new CheckBox(activity);
        option.setText(label);
        option.setChecked(selected);
        parent.addView(option);
        return option;
    }

    private static boolean same(Values a, Values b) {
        return a.theme == b.theme && a.keepScreen == b.keepScreen && a.coverRecents == b.coverRecents
            && a.hideRecents == b.hideRecents && a.logcat == b.logcat;
    }

    private static final class Values {
        final int theme;
        final boolean keepScreen, coverRecents, hideRecents, logcat;

        Values(int theme, boolean keepScreen, boolean coverRecents, boolean hideRecents, boolean logcat) {
            this.theme = theme; this.keepScreen = keepScreen; this.coverRecents = coverRecents;
            this.hideRecents = hideRecents; this.logcat = logcat;
        }
    }

    private AppSettings() { }
}
