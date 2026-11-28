package net.personaltunnel.app;

import android.app.Activity;
import android.app.Dialog;
import android.net.Uri;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.WebStorage;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.LinearLayout;
import android.widget.TextView;
import java.net.URI;
import java.util.List;
import java.util.function.Consumer;

final class YoutuPortal {
    private static final String HOST = "youtu1.xyz";
    private static final String ORIGIN = "https://" + HOST;

    static boolean recognizes(String text) { return "youtu".equalsIgnoreCase(text); }

    static boolean isPortal(String value) {
        if (value == null) return false;
        try {
            URI address = URI.create(value);
            return "https".equals(address.getScheme()) && HOST.equalsIgnoreCase(address.getHost()) &&
                address.getUserInfo() == null && (address.getPort() == -1 || address.getPort() == 443);
        } catch (IllegalArgumentException e) { return false; }
    }

    static String subscriptionFrom(Uri link) {
        String scheme = link.getScheme();
        if (!("clash".equals(scheme) || "clashmeta".equals(scheme)) ||
            !"install-config".equals(link.getHost()) || link.getUserInfo() != null ||
            (link.getPath() != null && !link.getPath().isEmpty() && !"/".equals(link.getPath())))
            return null;
        List<String> urls = link.getQueryParameters("url");
        if (urls.size() != 1 || urls.get(0).length() > 8192) return null;
        String value = urls.get(0);
        try {
            URI address = URI.create(value);
            String host = address.getHost();
            if (!"https".equals(address.getScheme()) || host == null ||
                address.getUserInfo() != null || (address.getPort() != -1 && address.getPort() != 443) ||
                !host.matches("(?i)[a-z0-9.-]+\\.[a-z][a-z0-9-]*") ||
                host.toLowerCase(java.util.Locale.ROOT).endsWith(".localhost"))
                return null;
            return value;
        } catch (IllegalArgumentException e) { return null; }
    }

    static void show(Activity activity, Consumer<String> imported) {
        Dialog dialog = new Dialog(activity);
        dialog.setTitle("悠兔官网登录");
        LinearLayout layout = new LinearLayout(activity);
        layout.setOrientation(LinearLayout.VERTICAL);
        TextView help = new TextView(activity);
        int inset = Math.round(12 * activity.getResources().getDisplayMetrics().density);
        help.setPadding(inset, inset, inset, inset);
        help.setText("在 youtu1.xyz 登录。回到首页，在「订阅与导入」选择电脑软件，再点 ClashMeta 的「一键导入」。");
        layout.addView(help);
        WebView web = new WebView(activity);
        web.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS);
        layout.addView(web, new LinearLayout.LayoutParams(-1, 0, 1));
        WebSettings settings = web.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setDomStorageEnabled(true);
        settings.setAllowFileAccess(false);
        settings.setAllowContentAccess(false);
        settings.setSupportMultipleWindows(false);
        settings.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        boolean[] picked = {false};
        web.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                if (!request.isForMainFrame()) return false;
                Uri next = request.getUrl();
                if (isPortal(next.toString())) return false;
                if (!picked[0] && request.hasGesture() && isPortal(view.getUrl())) {
                    String address = subscriptionFrom(next);
                    if (address != null) {
                        picked[0] = true;
                        view.post(() -> {
                            if (dialog.isShowing()) { dialog.dismiss(); imported.accept(address); }
                        });
                    }
                }
                return true;
            }
        });
        dialog.setContentView(layout);
        dialog.setOnDismissListener(d -> {
            web.stopLoading();
            layout.removeView(web);
            web.destroy();
            WebStorage.getInstance().deleteAllData();
        });
        dialog.show();
        if (dialog.getWindow() != null) {
            dialog.getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
            dialog.getWindow().setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT);
        }
        web.loadUrl(ORIGIN + "/login");
    }
}
