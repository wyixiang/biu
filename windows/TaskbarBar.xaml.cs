using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PersonalTunnel;

public partial class TaskbarBar : Window
{
    readonly TunnelController controller;
    readonly Action showMain;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    static readonly string OffsetPath = Path.Combine(CoreSession.Home, "taskbar-offset.txt");
    int offset;
    IntPtr handle;
    bool stopping;

    internal TaskbarBar(TunnelController controller, Action showMain, Action keepTunnel, Action quit)
    {
        this.controller = controller;
        this.showMain = showMain;
        InitializeComponent();
        try { if (File.Exists(OffsetPath)) int.TryParse(File.ReadAllText(OffsetPath), out offset); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var menu = new ContextMenu();
        AddItem(menu, "打开 biu", showMain);
        menu.Items.Add(new Separator());
        AddItem(menu, "向左移动", () => MoveTo(offset - 32));
        AddItem(menu, "向右移动", () => MoveTo(offset + 32));
        AddItem(menu, "恢复默认位置", () => MoveTo(0));
        menu.Items.Add(new Separator());
        var keep = AddItem(menu, "保留连接并退出", keepTunnel);
        var disconnect = AddItem(menu, "断开并退出", quit);
        ContextMenu = menu;
        menu.Opened += (_, _) =>
        {
            keep.IsEnabled = !controller.Busy && controller.State.Connected;
            disconnect.IsEnabled = !controller.Busy;
        };
        timer.Tick += (_, _) => Place();
        ApplyTheme();
    }

    static MenuItem AddItem(ContextMenu menu, string text, Action action)
    {
        var item = new MenuItem { Header = text };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    void MoveTo(int next)
    {
        offset = Math.Clamp(next, -4096, 4096);
        Place();
        try
        {
            Directory.CreateDirectory(CoreSession.Home);
            File.WriteAllText(OffsetPath, offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void Start()
    {
        handle = new WindowInteropHelper(this).EnsureHandle();
        const int exStyle = -20;
        var style = GetWindowLongPtr(handle, exStyle).ToInt64();
        SetWindowLongPtr(handle, exStyle, new IntPtr(style | 0x08000000 | 0x80)); // NOACTIVATE | TOOLWINDOW
        controller.Changed += UpdateState;
        controller.ReportChanged += UpdateState;
        controller.TrafficChanged += UpdateTraffic;
        SystemEvents.UserPreferenceChanged += ThemeChanged;
        SystemEvents.DisplaySettingsChanged += DisplaysChanged;
        UpdateState();
        timer.Start();
        Place();
    }

    internal void Stop()
    {
        stopping = true;
        timer.Stop();
        controller.Changed -= UpdateState;
        controller.ReportChanged -= UpdateState;
        controller.TrafficChanged -= UpdateTraffic;
        SystemEvents.UserPreferenceChanged -= ThemeChanged;
        SystemEvents.DisplaySettingsChanged -= DisplaysChanged;
    }

    void ThemeChanged(object sender, UserPreferenceChangedEventArgs e) => Dispatch(ApplyTheme);
    void DisplaysChanged(object? sender, EventArgs e) => Dispatch(Place);
    void Dispatch(Action work)
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => { if (!stopping) work(); });
    }

    static SolidColorBrush Ink(string color) => new((Color)ColorConverter.ConvertFromString(color));

    void ApplyTheme()
    {
        bool light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 1) is not 0;
        bool high = SystemParameters.HighContrast;
        Surface.Background = high ? SystemColors.WindowBrush : Ink(light ? "#F6F7FA" : "#262A32");
        Surface.BorderBrush = Separator.Background = high ? SystemColors.WindowTextBrush : Ink(light ? "#D1D6DF" : "#4A505B");
        Node.Foreground = Down.Foreground = high ? SystemColors.WindowTextBrush : Ink(light ? "#192535" : "#F1F4FA");
        Quality.Foreground = Up.Foreground = high ? SystemColors.WindowTextBrush : Ink(light ? "#46576B" : "#BECDDB");
        UpdateState();
    }

    void UpdateState()
    {
        var state = controller.State;
        Node.Text = TunnelMetrics.NodeName(state);
        var sample = state.ActiveNode is { } node ? controller.NodeResults.GetValueOrDefault(node) : null;
        string latency = sample?.LatencyMs is int ms ? $"{ms} ms" : "— ms";
        string speed = sample?.DownloadMbps is double mbps ? $"{mbps:0.##} Mbps" : "— Mbps";
        Quality.Text = !state.Connected ? "biu" : state.RoutingMode == "direct" ? "直接访问网络" : $"{latency}   ·   {speed}";
        Indicator.Fill = SystemParameters.HighContrast ? SystemColors.HighlightBrush : Ink(state.Connected ? "#118C79" : "#858F9E");
        string measured = TunnelMetrics.NodeTestTime(sample)?.ToLocalTime().ToString("HH:mm") ?? "等待测速";
        Surface.ToolTip = state.Connected && state.RoutingMode == "direct" ? "直连策略。右侧显示实时下载与上传。"
            : state.Connected
            ? $"{Node.Text}\n节点测速（{measured}）  {latency}  /  {speed}\n右侧箭头显示隧道实时下载与上传。单击打开主窗口。"
            : "biu 已断开。单击打开主窗口。";
        UpdateTraffic();
    }

    void UpdateTraffic()
    {
        Down.Text = "↓  " + TunnelMetrics.Rate(controller.DownloadBytesPerSecond);
        Up.Text = "↑  " + TunnelMetrics.Rate(controller.UploadBytesPerSecond);
    }

    void OpenMain(object sender, RoutedEventArgs e) { e.Handled = true; showMain(); }

    void Place()
    {
        if (stopping || handle == IntPtr.Zero || ContextMenu?.IsOpen == true) return;
        if (TaskbarPlacement.Position(handle, Width, Height, offset))
        {
            if (!IsVisible)
            {
                Show();
                if (!TaskbarPlacement.Position(handle, Width, Height, offset)) Hide();
            }
        }
        else if (IsVisible) Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!((App)Application.Current).IsExiting) e.Cancel = true;
        base.OnClosing(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
