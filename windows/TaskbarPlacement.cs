using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace PersonalTunnel;

internal static class TaskbarPlacement
{
    private readonly record struct Span(int Left, int Right);
    private sealed record ButtonRead(IntPtr Taskbar, Bounds Bounds, long StartedAt, Task<Span[]?> Pending);
    private static readonly string[] WidgetTitles = ["AI 用量 · 任务栏", "Codex 任务栏额度", "外设电量"];
    private static readonly IntPtr Topmost = new(-1);
    private static readonly IntPtr PerMonitorV2 = new(-4);

    // Position is called on the UI dispatcher. Explorer's cross-process UIA calls run on an MTA.
    private static ButtonRead? reading, slowReading;
    private static IntPtr sampledTaskbar;
    private static Bounds sampledBounds;
    private static long startedAt, capturedAt;
    private static Span[]? cachedButtons;

    internal static bool Position(IntPtr window, double widthDip, double heightDip, int offsetDip)
    {
        if (window == IntPtr.Zero || widthDip <= 0 || heightDip <= 0) return false;
        var previousDpi = SetThreadDpiAwarenessContext(PerMonitorV2);
        try
        {
            if (!TryPlace(window, widthDip, heightDip, offsetDip, out var placement)) return false;
            const uint noActivate = 0x0010, noOwnerZOrder = 0x0200;
            return SetWindowPos(window, Topmost, placement.Left, placement.Top, placement.Width, placement.Height,
                noActivate | noOwnerZOrder);
        }
        finally
        {
            if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private static bool TryPlace(IntPtr window, double widthDip, double heightDip, int offsetDip, out Bounds placement)
    {
        placement = default;
        var widgets = WidgetTitles.Select(title => FindWindow(null, title)).ToArray();
        // Stay next to the AI card while it is present. Otherwise keep this card on its current display.
        var ai = widgets.Take(2).FirstOrDefault(IsVisible);
        var monitor = MonitorFromWindow(ai == IntPtr.Zero ? window : ai, 2);
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero) return false;
        if (MonitorFromWindow(taskbar, 2) != monitor)
        {
            IntPtr secondary = IntPtr.Zero;
            while ((secondary = FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                if (MonitorFromWindow(secondary, 2) == monitor) break;
            if (secondary != IntPtr.Zero) taskbar = secondary;
        }
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var taskbarMonitor = MonitorFromWindow(taskbar, 2);
        if (!IsVisible(taskbar) || !GetWindowRect(taskbar, out var bar) ||
            !GetMonitorInfo(taskbarMonitor, ref info) || Fullscreen(window, taskbarMonitor, info.Screen)) return false;
        if (bar.Width <= bar.Height || bar.Top < info.Screen.Top || bar.Bottom > info.Screen.Bottom) return false;

        double scale = Math.Max(96u, GetDpiForWindow(taskbar)) / 96.0;
        int gap = (int)Math.Round(8 * scale);
        int width = (int)Math.Round(widthDip * scale);
        int height = Math.Min((int)Math.Round(heightDip * scale), bar.Height - (int)Math.Round(4 * scale));
        if (width <= 0 || height < Math.Min(20, heightDip) * scale) return false;

        var buttons = GetButtons(taskbar, bar);
        if (buttons is null) return false;
        var occupied = new List<Span>(buttons);
        var tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (IsVisible(tray) && GetWindowRect(tray, out var trayBounds) && trayBounds.Intersects(bar))
            occupied.Add(new(trayBounds.Left, trayBounds.Right));

        int anchor = bar.Left + gap;
        foreach (var widget in widgets.Where(IsVisible))
        {
            if (!GetWindowRect(widget, out var bounds) || !bounds.Intersects(bar)) continue;
            occupied.Add(new(bounds.Left, bounds.Right));
            if (widget == ai || ai == IntPtr.Zero) anchor = bounds.Right + gap;
        }
        double preferred = anchor + offsetDip * scale;
        int? left = FindSpace(bar.Left, bar.Right, width, gap, preferred, occupied);
        if (left is null) return false;
        int top = bar.Top + (bar.Height - height) / 2;
        placement = new Bounds { Left = left.Value, Top = top, Right = left.Value + width, Bottom = top + height };
        return true;
    }

    private static int? FindSpace(int left, int right, int width, int gap, double preferred, List<Span> occupied)
    {
        int first = left + gap;
        int? best = null;
        double distance = double.MaxValue;
        void Consider(int end)
        {
            if (end - first < width) return;
            int candidate = (int)Math.Round(Math.Clamp(preferred, first, end - width));
            double delta = Math.Abs(candidate - preferred);
            if (delta >= distance) return;
            best = candidate;
            distance = delta;
        }
        foreach (var span in occupied.OrderBy(span => span.Left))
        {
            Consider(Math.Min(right - gap, span.Left - gap));
            first = Math.Max(first, span.Right + gap);
        }
        Consider(right - gap);
        return best;
    }

    private static Span[]? GetButtons(IntPtr taskbar, Bounds bounds)
    {
        long now = Environment.TickCount64;
        bool changed = sampledTaskbar != taskbar || !sampledBounds.Equals(bounds);
        if (changed)
        {
            sampledTaskbar = taskbar;
            sampledBounds = bounds;
            cachedButtons = null;
        }

        if (slowReading is { Pending.IsCompleted: true } completedSlowRead)
        {
            SaveButtons(completedSlowRead);
            slowReading = null;
        }
        if (reading is { Pending.IsCompleted: true } completedRead)
        {
            SaveButtons(completedRead);
            reading = null;
        }

        // An outstanding UIA call can survive a full-screen transition. Retry without waiting for it,
        // keeping at most one slow call in flight alongside the current read.
        if (reading is { } active && slowReading is null &&
            (active.Taskbar != taskbar || !active.Bounds.Equals(bounds) || now - active.StartedAt >= 3500))
        {
            slowReading = active;
            reading = null;
        }
        if (reading is null && (changed || now - startedAt >= 2000))
        {
            startedAt = now;
            reading = new(taskbar, bounds, now, Task.Run(() => ReadButtons(taskbar, bounds)));
        }
        return now - capturedAt <= 7000 ? cachedButtons : null;
    }

    private static void SaveButtons(ButtonRead read)
    {
        if (read.Pending.IsCompletedSuccessfully && read.Pending.Result is { } buttons &&
            read.Taskbar == sampledTaskbar && read.Bounds.Equals(sampledBounds) && read.StartedAt >= capturedAt)
        {
            cachedButtons = buttons;
            capturedAt = read.StartedAt;
        }
        _ = read.Pending.Exception;
    }

    private static Span[]? ReadButtons(IntPtr taskbar, Bounds bounds)
    {
        try
        {
            // Explorer's Win32 task-list rectangle can end several icons before its real XAML buttons.
            var root = AutomationElement.FromHandle(taskbar);
            var request = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            request.Add(AutomationElement.BoundingRectangleProperty);
            var types = new[] { ControlType.Button, ControlType.ListItem, ControlType.MenuItem,
                ControlType.CheckBox, ControlType.RadioButton, ControlType.Edit, ControlType.SplitButton,
                ControlType.Hyperlink, ControlType.TabItem, ControlType.ComboBox };
            var filter = new OrCondition(types.Select(type =>
                (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, type)).ToArray());
            using var active = request.Activate();
            var spans = new List<Span>();
            foreach (AutomationElement item in root.FindAll(TreeScope.Descendants, filter))
            {
                var rect = item.Cached.BoundingRectangle;
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0 || rect.Top >= bounds.Bottom ||
                    rect.Bottom <= bounds.Top || rect.Left >= bounds.Right || rect.Right <= bounds.Left) continue;
                spans.Add(new((int)Math.Floor(rect.Left), (int)Math.Ceiling(rect.Right)));
            }
            return spans.Count > 0 ? spans.ToArray() : null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or
            COMException or UnauthorizedAccessException or ArgumentException or TimeoutException)
        {
            // Explorer can tear down its automation tree during a read. Retry on the next refresh.
            return null;
        }
    }

    private static bool IsVisible(IntPtr handle) =>
        handle != IntPtr.Zero && IsWindowVisible(handle) &&
        (DwmGetWindowAttribute(handle, 14, out uint cloaked, sizeof(uint)) != 0 || cloaked == 0);

    private static bool Fullscreen(IntPtr widget, IntPtr monitor, Bounds screen)
    {
        const int exclusiveDirect3D = 3;
        if (MonitorFromWindow(GetForegroundWindow(), 0) == monitor &&
            SHQueryUserNotificationState(out int state) == 0 && state == exclusiveDirect3D) return true;

        bool fullscreen = false;
        EnumWindows((candidate, _) =>
        {
            if (candidate == widget || IsIconic(candidate) || !IsVisible(candidate) ||
                !GetVisibleBounds(candidate, out var bounds) || !bounds.Intersects(screen) || IsShellWindow(candidate))
                return true;

            const int extendedStyle = -20, style = -16;
            const int toolWindow = 0x80, noActivate = 0x08000000, caption = 0x00C00000;
            if ((GetWindowLong(candidate, extendedStyle) & (toolWindow | noActivate)) != 0) return true;

            bool maximizedWithCaption = IsZoomed(candidate) && (GetWindowLong(candidate, style) & caption) == caption;
            if (bounds.CoversScreen(screen) && !maximizedWithCaption)
            {
                fullscreen = true;
                return false;
            }

            // Small owned popups can sit above the full-screen window, and another monitor can have focus.
            const uint owner = 4;
            return GetWindow(candidate, owner) != IntPtr.Zero || MonitorFromWindow(candidate, 0) != monitor;
        }, IntPtr.Zero);
        return fullscreen;
    }

    private static bool GetVisibleBounds(IntPtr window, out Bounds bounds)
    {
        const int extendedFrameBounds = 9;
        return (DwmGetWindowAttribute(window, extendedFrameBounds, out bounds, Marshal.SizeOf<Bounds>()) == 0 &&
            bounds.Width > 0 && bounds.Height > 0) || GetWindowRect(window, out bounds);
    }

    private static bool IsShellWindow(IntPtr window)
    {
        var name = new StringBuilder(128);
        GetClassName(window, name, name.Capacity);
        return name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly bool Intersects(Bounds other) =>
            Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;

        public readonly bool CoversScreen(Bounds screen)
        {
            const int tolerance = 2;
            return Left <= screen.Left + tolerance && Top <= screen.Top + tolerance &&
                Right >= screen.Right - tolerance && Bottom >= screen.Bottom - tolerance;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Bounds Screen, Work;
        public uint Flags;
    }

    private delegate bool EnumWindowProc(IntPtr window, IntPtr state);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, IntPtr state);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int count);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out uint value, int bytes);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Bounds value, int bytes);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
