package net.personaltunnel.app;

import android.content.Context;
import android.util.Log;
import java.lang.ref.WeakReference;
import java.time.LocalTime;
import java.time.format.DateTimeFormatter;
import java.util.ArrayDeque;

final class AppDiagnostics {
    private static final DateTimeFormatter TIME = DateTimeFormatter.ofPattern("HH:mm:ss");
    private static final ArrayDeque<String> events = new ArrayDeque<>();
    private static WeakReference<Context> application = new WeakReference<>(null);

    static synchronized void init(Context context) {
        application = new WeakReference<>(context.getApplicationContext());
    }

    static synchronized void record(String source, String message) {
        String line = LocalTime.now().format(TIME) + "  " + source + "  " + message;
        events.addFirst(line);
        if (events.size() > 200) events.removeLast();
        Context context = application.get();
        if (context != null && AppSettings.logcat(context)) Log.i("PersonalTunnel", source + " " + message);
    }

    static synchronized String snapshot() {
        return events.isEmpty() ? "本次应用进程内暂无诊断日志。" : String.join("\n", events);
    }
}
