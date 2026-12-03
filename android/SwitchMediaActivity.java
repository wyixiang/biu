package net.personaltunnel.app;

import android.Manifest;
import android.app.Activity;
import android.app.Dialog;
import android.content.ClipData;
import android.content.ClipDescription;
import android.content.ClipboardManager;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.hardware.Camera;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.PersistableBundle;
import android.provider.Settings;
import android.text.InputType;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.View;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import com.google.zxing.BinaryBitmap;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.ReaderException;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.net.URI;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class SwitchMediaActivity extends Activity {
    private static final int CAMERA_REQUEST = 81, SAVE_REQUEST = 82;
    private final ExecutorService work = Executors.newSingleThreadExecutor();
    private final ExecutorService decode = Executors.newSingleThreadExecutor();
    private EditText location;
    private TextView wifiStatus, status;
    private Button load, copyPassword;
    private LinearLayout results;
    private Dialog scanner;
    private Camera camera;
    private File pendingSave;
    private String wifiName;
    private String wifiPassword;
    private boolean reading;
    private boolean scanAddress;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        var scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        var page = column(20);
        scroll.addView(page);
        setContentView(scroll);
        addText(page, "从 Switch 导入媒体", 25);
        addText(page, "在 Switch 相册选择照片或视频，然后选「发送到智能手机」。", 15);

        addText(page, "1. 连接 Switch 的 Wi-Fi", 18);
        addButton(page, "扫描第一个二维码", () -> requestScan(false));
        wifiStatus = addText(page, "也可用手机系统相机扫描第一个二维码。", 14);
        copyPassword = addButton(page, "复制 Wi-Fi 密码", this::copyPassword);
        copyPassword.setVisibility(View.GONE);
        addButton(page, "打开 Wi-Fi 设置", this::wifiSettings);

        addText(page, "2. 打开媒体页面", 18);
        addButton(page, "扫描第二个二维码", () -> requestScan(true));
        location = new EditText(this);
        location.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        location.setSingleLine();
        location.setHint("粘贴 Switch 显示的地址");
        page.addView(location);
        load = addButton(page, "读取媒体列表", this::loadMedia);
        addButton(page, "用浏览器打开 Switch 页面", this::openBrowser);
        status = addText(page, "", 14);
        results = column(0);
        page.addView(results);
        if (state != null) {
            location.setText(state.getString("switchAddress", ""));
            String savedFile = state.getString("pendingSwitchMedia", "");
            File pending = new File(getCacheDir(), savedFile);
            if (savedFile.matches("switch-[0-9]+\\.media") && pending.isFile()) {
                pendingSave = pending;
                setReading(true, "请选择媒体保存位置。");
            }
        }
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        state.putString("switchAddress", location.getText().toString());
        if (pendingSave != null) state.putString("pendingSwitchMedia", pendingSave.getName());
    }

    private void wifiSettings() {
        String action = Build.VERSION.SDK_INT >= 29 ? Settings.Panel.ACTION_WIFI : Settings.ACTION_WIFI_SETTINGS;
        try { startActivity(new Intent(action)); }
        catch (android.content.ActivityNotFoundException e) {
            status.setText("请从系统设置打开 Wi-Fi。");
        }
    }

    private void copyPassword() {
        if (wifiPassword == null) return;
        var clipboard = getSystemService(ClipboardManager.class);
        var clip = ClipData.newPlainText("Switch Wi-Fi", wifiPassword);
        if (Build.VERSION.SDK_INT >= 33) {
            var metadata = new PersistableBundle();
            metadata.putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, true);
            clip.getDescription().setExtras(metadata);
        }
        clipboard.setPrimaryClip(clip);
        wifiStatus.setText("已复制密码，请连接 " + wifiName + "。");
    }

    private void requestScan(boolean address) {
        scanAddress = address;
        if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{ Manifest.permission.CAMERA }, CAMERA_REQUEST);
            return;
        }
        showScanner();
    }

    @Override public void onRequestPermissionsResult(int request, String[] permissions, int[] grants) {
        super.onRequestPermissionsResult(request, permissions, grants);
        if (request != CAMERA_REQUEST) return;
        if (grants.length > 0 && grants[0] == PackageManager.PERMISSION_GRANTED) showScanner();
        else status.setText("可用系统相机读码，再回到这里粘贴地址。");
    }

    private void showScanner() {
        if (scanner != null) return;
        var dialog = new Dialog(this);
        var body = column(12);
        addText(body, scanAddress ? "将第二个二维码对准取景框" : "将第一个二维码对准取景框", 16);
        var preview = new SurfaceView(this);
        body.addView(preview, new LinearLayout.LayoutParams(dp(290), dp(320)));
        addButton(body, "取消", dialog::dismiss);
        dialog.setContentView(body);
        dialog.setOnDismissListener(ignored -> {
            closeCamera();
            if (scanner == dialog) scanner = null;
        });
        preview.getHolder().addCallback(new SurfaceHolder.Callback() {
            @Override public void surfaceCreated(SurfaceHolder holder) {
                if (scanner != dialog) return;
                try {
                    int index = 0;
                    var info = new Camera.CameraInfo();
                    for (int i = 0; i < Camera.getNumberOfCameras(); i++) {
                        Camera.getCameraInfo(i, info);
                        if (info.facing == Camera.CameraInfo.CAMERA_FACING_BACK) { index = i; break; }
                    }
                    camera = Camera.open(index);
                    Camera.getCameraInfo(index, info);
                    int rotation = getWindowManager().getDefaultDisplay().getRotation() * 90;
                    camera.setDisplayOrientation(info.facing == Camera.CameraInfo.CAMERA_FACING_FRONT
                        ? (360 - ((info.orientation + rotation) % 360)) % 360
                        : (info.orientation - rotation + 360) % 360);
                    var settings = camera.getParameters();
                    var modes = settings.getSupportedFocusModes();
                    if (modes != null && modes.contains(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE))
                        settings.setFocusMode(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE);
                    settings.setPreviewFormat(android.graphics.ImageFormat.NV21);
                    camera.setParameters(settings);
                    camera.setPreviewDisplay(holder);
                    camera.startPreview();
                    nextFrame(dialog, camera);
                } catch (RuntimeException | IOException e) {
                    dialog.dismiss();
                    status.setText("相机暂不可用，可用系统相机扫码或手动粘贴地址。");
                }
            }
            @Override public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) { }
            @Override public void surfaceDestroyed(SurfaceHolder holder) { closeCamera(); }
        });
        scanner = dialog;
        dialog.show();
    }

    private void nextFrame(Dialog dialog, Camera current) {
        if (scanner != dialog || camera != current) return;
        current.setOneShotPreviewCallback((bytes, owner) -> {
            if (scanner != dialog || camera != owner) return;
            var size = owner.getParameters().getPreviewSize();
            decode.execute(() -> {
                String code = null;
                try {
                    var luminance = new PlanarYUVLuminanceSource(bytes, size.width, size.height,
                        0, 0, size.width, size.height, false);
                    code = new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(luminance))).getText();
                } catch (ReaderException | IllegalArgumentException ignored) { }
                String result = code;
                runOnUiThread(() -> {
                    if (scanner != dialog || camera != owner) return;
                    if (result == null) {
                        status.postDelayed(() -> nextFrame(dialog, owner), 180);
                        return;
                    }
                    dialog.dismiss();
                    acceptCode(result);
                });
            });
        });
    }

    private void acceptCode(String code) {
        try {
            if (scanAddress) {
                URI url = SwitchMediaSource.endpoint(code);
                location.setText(url.toString());
                status.setText("已读取地址，点「读取媒体列表」继续。");
            } else {
                var wifi = wifiFields(code);
                wifiPassword = wifi.get("P");
                wifiName = wifi.get("S");
                wifiStatus.setText("请在 Wi-Fi 设置中连接 " + wifiName);
                copyPassword.setVisibility(wifiPassword != null && !wifiPassword.isEmpty() ? View.VISIBLE : View.GONE);
            }
        } catch (IOException e) {
            status.setText(e.getMessage());
        }
    }

    static Map<String, String> wifiFields(String code) throws IOException {
        if (!code.startsWith("WIFI:") || code.length() > 1024)
            throw new IOException("请扫描 Switch 显示的第一个 Wi-Fi 二维码。");
        var values = new HashMap<String, String>();
        var token = new StringBuilder();
        boolean escaped = false;
        for (int i = 5; i < code.length(); i++) {
            char c = code.charAt(i);
            if (escaped) { token.append(c); escaped = false; }
            else if (c == '\\') escaped = true;
            else if (c == ';') {
                int colon = token.indexOf(":");
                if (colon == 1) values.put(token.substring(0, 1), token.substring(2));
                token.setLength(0);
            } else token.append(c);
        }
        String network = values.get("S");
        if (network == null || network.isEmpty() || network.length() > 32)
            throw new IOException("未识别到有效的 Switch Wi-Fi 名称。");
        return values;
    }

    private void loadMedia() {
        if (reading) return;
        try {
            var address = SwitchMediaSource.endpoint(location.getText().toString());
            var network = connectedWifi(address);
            results.removeAllViews();
            setReading(true, "正在读取 Switch 页面…");
            work.execute(() -> {
                try {
                    List<SwitchMediaSource.Media> media = SwitchMediaSource.list(ip -> open(network, ip), address);
                    runOnUiThread(() -> {
                        if (isDestroyed()) return;
                        setReading(false, media.isEmpty()
                            ? "未在页面找到照片或视频链接，可改用浏览器保存。"
                            : "找到 " + media.size() + " 项媒体。");
                        for (var item : media)
                            addButton(results, (item.video ? "保存视频 · " : "保存照片 · ") + item.file,
                                () -> loadFile(item));
                    });
                } catch (IOException e) { fail(e); }
            });
        } catch (IOException e) { fail(e); }
    }

    private void openBrowser() {
        try {
            var address = SwitchMediaSource.endpoint(location.getText().toString());
            connectedWifi(address);
            startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(address.toString())));
        } catch (IOException e) { fail(e); }
        catch (android.content.ActivityNotFoundException e) { status.setText("没有可打开此页面的浏览器。"); }
    }

    private Network connectedWifi(URI address) throws IOException {
        var peer = SwitchMediaSource.privateAddress(address);
        var manager = getSystemService(ConnectivityManager.class);
        for (var candidate : manager.getAllNetworks()) {
            var capabilities = manager.getNetworkCapabilities(candidate);
            var links = manager.getLinkProperties(candidate);
            if (capabilities == null || links == null || !capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) continue;
            for (var route : links.getRoutes()) {
                var gateway = route.getGateway();
                if (peer.equals(gateway) || ("192.168.0.1".equals(address.getHost()) &&
                    (gateway == null || gateway.isAnyLocalAddress()) && route.matches(peer))) return candidate;
            }
        }
        throw new IOException("请先连接 Switch 的 Wi-Fi，并在系统询问时选择继续使用该网络。");
    }

    private static Socket open(Network network, InetAddress address) throws IOException {
        Socket socket = network.getSocketFactory().createSocket();
        try {
            socket.connect(new InetSocketAddress(address, 80), 6000);
            return socket;
        } catch (IOException e) {
            socket.close();
            throw e;
        }
    }

    private void loadFile(SwitchMediaSource.Media item) {
        if (reading) return;
        try {
            var network = connectedWifi(item.address);
            setReading(true, "正在接收 " + item.file + "…");
            work.execute(() -> {
                File staging = null;
                try {
                    staging = File.createTempFile("switch-", ".media", getCacheDir());
                    try (var output = new FileOutputStream(staging)) {
                        SwitchMediaSource.download(ip -> open(network, ip), item,
                            input -> SwitchMediaSource.copy(input, output));
                    }
                    File completed = staging;
                    staging = null;
                    runOnUiThread(() -> chooseFile(item, completed));
                } catch (IOException e) { fail(e); }
                finally { if (staging != null) staging.delete(); }
            });
        } catch (IOException e) { fail(e); }
    }

    private void chooseFile(SwitchMediaSource.Media item, File received) {
        if (isDestroyed()) { received.delete(); return; }
        pendingSave = received;
        var select = new Intent(Intent.ACTION_CREATE_DOCUMENT);
        select.addCategory(Intent.CATEGORY_OPENABLE);
        select.setType(item.mime());
        select.putExtra(Intent.EXTRA_TITLE, item.file);
        try { startActivityForResult(select, SAVE_REQUEST); }
        catch (android.content.ActivityNotFoundException e) {
            pendingSave = null;
            received.delete();
            setReading(false, "手机暂时没有可用的文件选择器。");
        }
    }

    @Override protected void onActivityResult(int request, int outcome, Intent data) {
        super.onActivityResult(request, outcome, data);
        if (request != SAVE_REQUEST || pendingSave == null) return;
        File received = pendingSave;
        pendingSave = null;
        Uri destination = data == null ? null : data.getData();
        if (outcome != RESULT_OK || destination == null) {
            received.delete();
            setReading(false, "已取消保存。");
            return;
        }
        work.execute(() -> {
            try (var input = new FileInputStream(received); var output = getContentResolver().openOutputStream(destination)) {
                if (output == null) throw new IOException("无法保存到所选位置。");
                SwitchMediaSource.copy(input, output);
                runOnUiThread(() -> {
                    if (!isDestroyed()) setReading(false, "已保存到你选择的位置。");
                });
            } catch (IOException | SecurityException e) { fail(e); }
            finally { received.delete(); }
        });
    }

    private void fail(Exception error) {
        runOnUiThread(() -> {
            if (isDestroyed()) return;
            String details = error.getMessage();
            setReading(false, details != null && !details.isEmpty() && Character.isIdeographic(details.codePointAt(0))
                ? details : "未能完成传输，请检查 Switch 分享页面和 Wi-Fi 连接。");
        });
    }

    private void setReading(boolean active, String text) {
        reading = active;
        status.setText(text);
        load.setEnabled(!active);
        for (int i = 0; i < results.getChildCount(); i++) results.getChildAt(i).setEnabled(!active);
    }

    private void closeCamera() {
        Camera current = camera;
        camera = null;
        if (current != null) {
            try {
                current.setPreviewCallback(null);
                current.stopPreview();
            } finally { current.release(); }
        }
    }

    @Override protected void onPause() {
        if (scanner != null) scanner.dismiss();
        super.onPause();
    }

    @Override protected void onDestroy() {
        if (pendingSave != null && !isChangingConfigurations()) pendingSave.delete();
        work.shutdownNow();
        decode.shutdownNow();
        super.onDestroy();
    }

    private LinearLayout column(int padding) {
        var cell = new LinearLayout(this);
        cell.setOrientation(LinearLayout.VERTICAL);
        cell.setPadding(dp(padding), dp(padding), dp(padding), dp(padding));
        return cell;
    }

    private TextView addText(LinearLayout parent, String text, int size) {
        var view = new TextView(this);
        view.setTextSize(size);
        view.setText(text);
        view.setPadding(0, dp(7), 0, dp(5));
        parent.addView(view);
        return view;
    }

    private Button addButton(LinearLayout parent, String title, Runnable action) {
        var button = new Button(this);
        button.setText(title);
        button.setAllCaps(false);
        button.setOnClickListener(view -> action.run());
        parent.addView(button, new LinearLayout.LayoutParams(-1, -2));
        return button;
    }

    private int dp(int units) { return Math.round(units * getResources().getDisplayMetrics().density); }
}
