package net.personaltunnel.app;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.net.VpnService;
import android.view.View;
import android.widget.ArrayAdapter;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.RadioButton;
import android.widget.RadioGroup;
import android.widget.TextView;
import java.io.IOException;
import java.text.Collator;
import java.util.ArrayList;
import java.util.Collections;
import java.util.EnumMap;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

final class AppRouting {
    private enum Mode {
        ALL("全部应用"), ALLOW("仅所选应用进入 VPN"), BYPASS("所选应用绕过 VPN");

        final String label;
        Mode(String label) { this.label = label; }
    }

    private static final class App {
        final String name;
        final String packageName;

        App(String name, String packageName) {
            this.name = name;
            this.packageName = packageName;
        }
    }

    private AppRouting() { }

    static void apply(Context context, VpnService.Builder builder) throws IOException, PackageManager.NameNotFoundException {
        var settings = preferences(context);
        Mode mode = mode(settings);
        String self = context.getPackageName();
        if (mode != Mode.ALLOW) builder.addDisallowedApplication(self);
        if (mode == Mode.ALL) return;

        int applied = 0;
        for (String name : selected(settings, mode)) {
            if (self.equals(name)) continue;
            try {
                if (mode == Mode.ALLOW) builder.addAllowedApplication(name);
                else builder.addDisallowedApplication(name);
                applied++;
            } catch (PackageManager.NameNotFoundException ignored) {
                // A saved package may have been uninstalled since selection.
            }
        }
        if (mode == Mode.ALLOW && applied == 0)
            throw new IOException("已选应用均不可用，请重新设置按应用分流。");
    }

    static String summary(Context context) {
        var settings = preferences(context);
        Mode mode = mode(settings);
        return mode == Mode.ALL ? mode.label : mode.label + " · " + selected(settings, mode).size() + " 个";
    }

    static void show(Activity activity) {
        var settings = preferences(activity);
        var appList = launchableApps(activity);
        var choices = new EnumMap<Mode, Set<String>>(Mode.class);
        choices.put(Mode.ALLOW, selected(settings, Mode.ALLOW));
        choices.put(Mode.BYPASS, selected(settings, Mode.BYPASS));
        var working = new Mode[]{mode(settings)};

        int pad = dp(activity, 19);
        var content = new LinearLayout(activity);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(pad, 0, pad, dp(activity, 8));
        var modes = new RadioGroup(activity);
        for (Mode mode : Mode.values()) {
            var choice = new RadioButton(activity);
            choice.setId(View.generateViewId());
            choice.setTag(mode);
            choice.setText(mode.label);
            choice.setMinHeight(dp(activity, 46));
            modes.addView(choice);
            if (mode == working[0]) modes.check(choice.getId());
        }
        content.addView(modes);
        var note = new TextView(activity);
        note.setPadding(dp(activity, 4), dp(activity, 7), dp(activity, 4), dp(activity, 8));
        content.addView(note);

        var list = new ListView(activity);
        list.setChoiceMode(ListView.CHOICE_MODE_MULTIPLE);
        var labels = new ArrayList<String>();
        for (App app : appList) labels.add(app.name + "\n" + app.packageName);
        list.setAdapter(new ArrayAdapter<>(activity, android.R.layout.simple_list_item_multiple_choice, labels));
        int screen = activity.getResources().getConfiguration().screenHeightDp;
        content.addView(list, new LinearLayout.LayoutParams(-1, dp(activity, Math.max(124, Math.min(320, screen - 355)))));

        AlertDialog dialog = new AlertDialog.Builder(activity).setTitle("按应用分流").setView(content)
            .setNegativeButton("取消", null).setPositiveButton("保存", null).create();
        Runnable redraw = () -> {
            Mode mode = working[0];
            Set<String> current = choices.getOrDefault(mode, Collections.emptySet());
            boolean selecting = mode != Mode.ALL;
            list.setVisibility(selecting && !appList.isEmpty() ? View.VISIBLE : View.GONE);
            list.clearChoices();
            int visible = 0;
            if (selecting) {
                for (int i = 0; i < appList.size(); i++) {
                    boolean checked = current.contains(appList.get(i).packageName);
                    list.setItemChecked(i, checked);
                    if (checked) visible++;
                }
            }
            note.setText(selecting
                ? appList.isEmpty() ? "系统未发现可选的启动器应用。下次连接时应用此设置。"
                    : "已选 " + visible + " 个应用 · 下次连接时应用。"
                : "下次连接时应用。biu 自身负责启动 VPN，始终从 VPN 绕过。");
            if (dialog.isShowing())
                dialog.getButton(AlertDialog.BUTTON_POSITIVE).setEnabled(mode != Mode.ALLOW || visible > 0);
        };
        modes.setOnCheckedChangeListener((group, id) -> {
            View choice = group.findViewById(id);
            if (choice != null && choice.getTag() instanceof Mode) {
                working[0] = (Mode) choice.getTag();
                redraw.run();
            }
        });
        list.setOnItemClickListener((parent, view, index, id) -> {
            Set<String> current = choices.get(working[0]);
            if (current == null) return;
            String name = appList.get(index).packageName;
            if (list.isItemChecked(index)) current.add(name);
            else current.remove(name);
            redraw.run();
        });
        dialog.setOnShowListener(ignored -> {
            redraw.run();
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
                settings.edit().putString("mode", working[0].name())
                    .putStringSet(Mode.ALLOW.name(), choices.get(Mode.ALLOW))
                    .putStringSet(Mode.BYPASS.name(), choices.get(Mode.BYPASS)).apply();
                dialog.dismiss();
            });
        });
        dialog.show();
    }

    private static List<App> launchableApps(Context context) {
        var manager = context.getPackageManager();
        var apps = new ArrayList<App>();
        var packages = new HashSet<String>();
        String own = context.getPackageName();
        var intent = new Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER);
        for (var info : manager.queryIntentActivities(intent, 0)) {
            if (info.activityInfo == null) continue;
            String name = info.activityInfo.packageName;
            if (name == null || own.equals(name) || !packages.add(name)) continue;
            CharSequence label = info.loadLabel(manager);
            apps.add(new App(label == null || label.length() == 0 ? name : label.toString(), name));
        }
        var collator = Collator.getInstance();
        apps.sort((a, b) -> {
            int order = collator.compare(a.name, b.name);
            return order == 0 ? a.packageName.compareTo(b.packageName) : order;
        });
        return apps;
    }

    private static SharedPreferences preferences(Context context) {
        return context.getSharedPreferences("app_routing", Context.MODE_PRIVATE);
    }

    private static Mode mode(SharedPreferences settings) {
        String value = settings.getString("mode", "");
        for (Mode mode : Mode.values()) if (mode.name().equals(value)) return mode;
        return Mode.ALL;
    }

    private static Set<String> selected(SharedPreferences settings, Mode mode) {
        return new HashSet<>(settings.getStringSet(mode.name(), Collections.emptySet()));
    }

    private static int dp(Activity context, int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }
}
