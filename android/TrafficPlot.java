package net.personaltunnel.app;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Path;
import android.os.SystemClock;
import android.view.View;

final class TrafficPlot extends View {
    private static final int CAPACITY = 45;
    private final long[] down = new long[CAPACITY];
    private final long[] up = new long[CAPACITY];
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Path line = new Path();
    private final int downColor, upColor, gridColor;
    private final float density;
    private int count, next;
    private long sampledAt;

    TrafficPlot(Context context, int downColor, int upColor, int gridColor) {
        super(context);
        this.downColor = downColor;
        this.upColor = upColor;
        this.gridColor = gridColor;
        density = getResources().getDisplayMetrics().density;
    }

    void update(boolean connected, long download, long upload) {
        int visibility = connected ? VISIBLE : GONE;
        if (getVisibility() != visibility) setVisibility(visibility);
        if (!connected) {
            count = next = 0;
            sampledAt = 0;
            return;
        }
        long now = SystemClock.elapsedRealtime();
        if (now - sampledAt < 750 || download < 0 || upload < 0) return;
        if (sampledAt > 0 && now - sampledAt > 2600) {
            down[next] = up[next] = -1;
            advance();
        }
        down[next] = download;
        up[next] = upload;
        advance();
        sampledAt = now;
        invalidate();
    }

    private void advance() {
        next = (next + 1) % CAPACITY;
        if (count < CAPACITY) count++;
    }

    @Override protected void onDraw(Canvas canvas) {
        float x0 = 3 * density, x1 = getWidth() - x0;
        float y0 = 4 * density, y1 = getHeight() - y0;
        paint.setStrokeCap(Paint.Cap.ROUND);
        paint.setStrokeJoin(Paint.Join.ROUND);
        paint.setStyle(Paint.Style.STROKE);
        paint.setColor(gridColor);
        paint.setStrokeWidth(density);
        canvas.drawLine(x0, y1, x1, y1, paint);
        canvas.drawLine(x0, (y0 + y1) / 2, x1, (y0 + y1) / 2, paint);
        if (count == 0) return;

        int first = (next + CAPACITY - count) % CAPACITY;
        long ceiling = 1;
        for (int i = 0; i < count; i++) {
            int at = (first + i) % CAPACITY;
            ceiling = Math.max(ceiling, Math.max(down[at], up[at]));
        }
        drawSeries(canvas, down, downColor, first, ceiling, x0, x1, y0, y1);
        drawSeries(canvas, up, upColor, first, ceiling, x0, x1, y0, y1);
    }

    private void drawSeries(Canvas canvas, long[] values, int color, int first, double ceiling,
        float x0, float x1, float y0, float y1) {
        line.reset();
        boolean joined = false;
        for (int i = 0; i < count; i++) {
            long value = values[(first + i) % CAPACITY];
            if (value < 0) {
                joined = false;
                continue;
            }
            float x = x1 - (count - i - 1) * (x1 - x0) / (CAPACITY - 1);
            float y = y1 - (float) (value / ceiling * (y1 - y0));
            if (joined) line.lineTo(x, y);
            else line.moveTo(x, y);
            joined = true;
        }
        paint.setColor(color);
        paint.setStrokeWidth(1.7f * density);
        canvas.drawPath(line, paint);
        long latest = values[(next + CAPACITY - 1) % CAPACITY];
        if (latest >= 0) {
            paint.setStyle(Paint.Style.FILL);
            canvas.drawCircle(x1, y1 - (float) (latest / ceiling * (y1 - y0)), 2.4f * density, paint);
            paint.setStyle(Paint.Style.STROKE);
        }
    }
}
