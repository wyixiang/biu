using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PersonalTunnel;

public partial class MainWindow : Window
{
    CoreSession? session;
    SystemProxy? systemProxy;
    bool busy, populating;
    readonly Mutex single = new(false, "Local\\PersonalTunnel.Windows");
    bool ownsMutex;
    readonly DispatcherTimer watchdog = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow()
    {
        InitializeComponent();
        try { ownsMutex = single.WaitOne(0); }
        catch (AbandonedMutexException) { ownsMutex = true; }
        if (!ownsMutex)
        {
            Loaded += (_, _) => Close();
            return;
        }
        try { SystemProxy.Recover(); Subscription.Password = SubscriptionStorage.Load(); }
        catch { Status.Text = "无法恢复上次设置，可重新导入订阅。"; }
        UseTun.IsChecked = Environment.GetCommandLineArgs().Contains("--tun");
        UpdateButtons();
        watchdog.Tick += (_, _) =>
        {
            if (!busy && session is { Active: false })
            {
                Stop();
                Status.Text = "内核已退出。";
            }
        };
        watchdog.Start();
    }

    void UpdateButtons()
    {
        bool active = session?.Active == true;
        Import.IsEnabled = Local.IsEnabled = Subscription.IsEnabled = !busy && !active;
        Connect.IsEnabled = !busy && !active && File.Exists(CoreSession.Provider);
        Disconnect.IsEnabled = Delay.IsEnabled = Nodes.IsEnabled = !busy && active;
        UseTun.IsEnabled = !busy && !active;
        ProfileStatus.Text = File.Exists(CoreSession.Provider) ? "已导入 · 配置保存在本机" : "尚未导入订阅";
    }

    async Task Run(Func<Task> work, string fallback)
    {
        if (busy) return;
        busy = true;
        UpdateButtons();
        try { await work(); }
        catch (TunnelException ex) { Status.Text = ex.Message; }
        catch { Status.Text = fallback; }
        finally { busy = false; UpdateButtons(); }
    }

    async void ImportClick(object sender, RoutedEventArgs args)
    {
        var input = Subscription.Password.Trim();
        if (!YoutuPortal.Recognizes(input))
        {
            await Run(() => ImportSubscription(input), "导入失败，请检查内核文件和订阅地址。");
            return;
        }

        var login = new YoutuLogin { Owner = this };
        if (login.ShowDialog() == true && login.Subscription is { } url)
            await Run(() => ImportSubscription(url), "悠兔订阅导入失败。请检查网络或尝试导入订阅链接。");
    }

    async Task ImportSubscription(string url)
    {
        Status.Text = "正在下载并校验订阅…";
        int count = await CoreSession.Import(await CoreSession.Download(url), () => SubscriptionStorage.Save(url));
        Subscription.Password = url;
        Status.Text = $"已导入 {count} 个节点。";
    }

    async void LocalClick(object sender, RoutedEventArgs args)
    {
        var file = new OpenFileDialog { Filter = "Clash 配置|*.yaml;*.yml|所有文件|*.*" };
        if (file.ShowDialog(this) != true) return;
        await Run(async () =>
        {
            await using var stream = File.OpenRead(file.FileName);
            int count = await CoreSession.Import(await CoreSession.ReadProfile(stream), SubscriptionStorage.Clear);
            Subscription.Clear();
            Status.Text = $"已导入 {count} 个节点。";
        }, "无法读取该配置文件。");
    }

    async void ConnectClick(object sender, RoutedEventArgs args)
    {
        bool tun = UseTun.IsChecked == true;
        using var identity = WindowsIdentity.GetCurrent();
        if (tun && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try
            {
                var info = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = true, Verb = "runas", Arguments = "--tun"
                };
                single.ReleaseMutex();
                ownsMutex = false;
                Process.Start(info);
                Close();
            }
            catch
            {
                ownsMutex = single.WaitOne(0);
                Status.Text = "TUN 需要管理员授权。";
            }
            return;
        }

        await Run(async () =>
        {
            Status.Text = "正在启动 Mihomo…";
            session = new CoreSession();
            bool connected = false;
            try
            {
                var nodes = await session.Start(tun, CoreSession.Provider);
                var saved = File.Exists(CoreSession.Choice) ? File.ReadAllText(CoreSession.Choice) : "";
                var node = nodes.Contains(saved) ? saved : nodes[0];
                await session.Select(node);
                await session.SetRoutingMode("ikerRule");
                populating = true;
                Nodes.ItemsSource = nodes.Select(x => new Node(x)).ToArray();
                Nodes.SelectedIndex = Array.IndexOf(nodes, node);
                populating = false;
                if (!tun) systemProxy = new SystemProxy(session.ProxyPort);
                connected = true;
                Status.Text = tun ? "已连接 · TUN" : "已连接 · Windows 系统代理";
            }
            finally { if (!connected) Stop(); }
        }, "连接失败，请检查是否已有其他代理客户端正在运行。");
    }

    async void NodeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (populating || session is not { Active: true } || Nodes.SelectedItem is not Node node) return;
        await Run(async () =>
        {
            try { await session.Select(node.Name); }
            catch
            {
                populating = true;
                if (args.RemovedItems.Count > 0) Nodes.SelectedItem = args.RemovedItems[0];
                populating = false;
                throw;
            }
            File.WriteAllText(CoreSession.Choice, node.Name);
            Status.Text = $"当前节点 · {node}";
        }, "切换节点失败。");
    }

    async void DelayClick(object sender, RoutedEventArgs args) => await Run(async () =>
    {
        Status.Text = "正在测速…";
        Status.Text = $"当前节点延迟 · {await session!.Latency()} ms";
    }, "测速失败或超时，请尝试其他节点。");

    void DisconnectClick(object sender, RoutedEventArgs args)
    {
        Stop();
        Status.Text = "已断开";
    }

    void Stop()
    {
        try { systemProxy?.Dispose(); }
        finally
        {
            systemProxy = null;
            session?.Dispose();
            session = null;
            Nodes.ItemsSource = null;
            UpdateButtons();
        }
    }

    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs args)
    {
        if (busy) { args.Cancel = true; return; }
        watchdog.Stop();
        try { if (ownsMutex) Stop(); }
        finally
        {
            if (ownsMutex) single.ReleaseMutex();
            single.Dispose();
        }
    }

    sealed record Node(string Name)
    {
        public override string ToString() => Name == CoreSession.Automatic ? "自动选择" : Name;
    }
}
