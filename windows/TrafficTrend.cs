using System.Windows;
using System.Windows.Media;

namespace PersonalTunnel;

public sealed class TrafficTrend : FrameworkElement
{
    const int Capacity = 28;
    static readonly Pen GridLine = MakePen(Color.FromArgb(48, 199, 226, 218), 1);
    static readonly Pen DownloadLine = MakePen(Color.FromRgb(194, 236, 203), 1.7);
    static readonly Pen UploadLine = MakePen(Color.FromRgb(216, 210, 248), 1.7);
    readonly Queue<(long Download, long Upload)> samples = new();

    internal void Sample(long? download, long? upload)
    {
        if (download is not >= 0 && upload is not >= 0) return;
        if (samples.Count == Capacity) samples.Dequeue();
        samples.Enqueue((Math.Max(0, download ?? 0), Math.Max(0, upload ?? 0)));
        InvalidateVisual();
    }

    internal void Clear()
    {
        if (samples.Count == 0) return;
        samples.Clear();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double width = RenderSize.Width - 2;
        double height = RenderSize.Height - 3;
        if (width <= 0 || height <= 0) return;
        foreach (double fraction in new[] { 0.14, 0.57, 1.0 })
        {
            var y = 1 + fraction * height;
            drawing.DrawLine(GridLine, new Point(1, y), new Point(1 + width, y));
        }
        if (samples.Count < 2) return;

        var readings = samples.ToArray();
        double maximum = Math.Max(1024, readings.Max(x => Math.Max(x.Download, x.Upload)));
        double step = width / (Capacity - 1);
        double start = 1 + (Capacity - readings.Length) * step;
        Point At(int index, long value) => new(start + index * step, 1 + height * (1 - value / maximum));

        void DrawSeries(Pen pen, Func<(long Download, long Upload), long> value)
        {
            var curve = new StreamGeometry();
            using (var line = curve.Open())
            {
                line.BeginFigure(At(0, value(readings[0])), false, false);
                for (int i = 1; i < readings.Length; i++) line.LineTo(At(i, value(readings[i])), true, false);
            }
            drawing.DrawGeometry(null, pen, curve);
        }

        DrawSeries(UploadLine, x => x.Upload);
        DrawSeries(DownloadLine, x => x.Download);
    }

    static Pen MakePen(Color color, double width)
    {
        var pen = new Pen(new SolidColorBrush(color), width)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }
}
