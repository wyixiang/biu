using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace PersonalTunnel;

public partial class App : Application
{
    readonly Mutex instance = new(false, @"Local\PersonalTunnel.Windows");
    readonly CancellationTokenSource stopping = new();
    bool ownsInstance, exiting;
    TunnelController? controller;
    DispatcherTimer? watchdog;
    MainWindow? dashboard;
    TaskbarBar? bar;
    internal bool IsExiting => exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool elevatedRestart = e.Args.Contains("--tun");
        bool background = e.Args.Contains("--background");
        try { ownsInstance = instance.WaitOne(elevatedRestart ? 3000 : 0); }
        catch (AbandonedMutexException) { ownsInstance = true; }
        if (!ownsInstance)
        {
            if (!background && !elevatedRestart) await ShowExistingWindow();
            Shutdown();
            return;
        }

        try
        {
            controller = new TunnelController();
            var pipe = CommandProtocol.CreateServer(first: true);
            watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            watchdog.Tick += (_, _) => controller.CheckCore();
            watchdog.Start();
            _ = Task.Run(() => Serve(pipe, stopping.Token));
            if (!background) ShowWindow(elevatedRestart);
            bar = new TaskbarBar(controller, () => ShowWindow(), RequestQuit);
            bar.Start();
        }
        catch (Exception)
        {
            if (!background) MessageBox.Show("无法启动 PersonalTunnel 控制接口。", "私用隧道");
            Shutdown(1);
        }
    }

    async Task ShowExistingWindow()
    {
        try
        {
            using var pipe = CommandProtocol.CreateClient();
            await pipe.ConnectAsync(2500);
            await CommandProtocol.Exchange(pipe, new("show"));
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException
            or OperationCanceledException or JsonException) { }
    }

    void ShowWindow(bool useTun = false)
    {
        if (dashboard is null)
        {
            dashboard = new MainWindow(controller!, useTun);
            MainWindow = dashboard;
        }
        if (!dashboard.IsVisible) dashboard.Show();
        if (dashboard.WindowState == WindowState.Minimized) dashboard.WindowState = WindowState.Normal;
        dashboard.Activate();
    }

    internal void RequestQuit()
    {
        if (exiting || controller?.Busy == true) return;
        exiting = true;
        Shutdown();
    }

    internal bool RestartElevated()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true, Verb = "runas", Arguments = "--tun"
            });
            if (process is null) return false;
            exiting = true;
            Shutdown();
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    async Task<CommandResult> Execute(CommandRequest request)
    {
        if (exiting) return controller!.Result(false, "PersonalTunnel 正在退出。");
        switch (request.Command)
        {
            case "show":
                ShowWindow();
                return controller!.Result(true, "已打开窗口。");
            case "show-latency":
                if (dashboard?.IsLoggingIn == true) return controller!.Result(false, "请先完成或关闭悠兔官网登录。");
                ShowWindow();
                dashboard!.OpenLatencyPage();
                return controller!.Result(true, "已打开节点测速结果。");
            case "show-rules":
                if (dashboard?.IsLoggingIn == true) return controller!.Result(false, "请先完成或关闭悠兔官网登录。");
                ShowWindow();
                dashboard!.OpenRulesPage();
                return controller!.Result(true, "已打开路由规则。");
            case "login" when request.Argument == "youtu":
                var state = controller!.State;
                if (state.Busy)
                    return controller.Result(false, "请等待当前操作完成后再登录悠兔。");
                ShowWindow();
                return ((MainWindow)MainWindow!).QueueYoutuLogin()
                    ? controller.Result(true, "已请求打开悠兔官网登录页。")
                    : controller.Result(false, "悠兔官网登录页已打开。");
            case "shutdown":
                var result = await controller!.Execute(new("disconnect"));
                if (!result.Ok) return result;
                exiting = true;
                return result with { Message = "已断开，正在退出 PersonalTunnel。" };
            default:
                if (MainWindow is MainWindow { IsLoggingIn: true } && request.Command is not ("status" or "nodes"))
                    return controller!.Result(false, "请先完成或关闭悠兔官网登录。");
                return await controller!.Execute(request);
        }
    }

    async Task Serve(NamedPipeServerStream initialPipe, CancellationToken token)
    {
        var listener = initialPipe;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await listener.WaitForConnectionAsync(token);
                var connection = listener;
                try { listener = CommandProtocol.CreateServer(); }
                catch { connection.Dispose(); throw; }
                _ = ServeClient(connection, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { listener.Dispose(); }
    }

    async Task ServeClient(NamedPipeServerStream pipe, CancellationToken token)
    {
        bool exit = false;
        using (pipe)
        {
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var request = await CommandProtocol.Read<CommandRequest>(pipe, readTimeout.Token);
                if (request is null) return;

                var result = await Dispatcher.InvokeAsync(() => Execute(request)).Task.Unwrap();
                exit = request.Command == "shutdown" && result.Ok;
                using var replyTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                replyTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                await CommandProtocol.Write(pipe, result, replyTimeout.Token);
                // Keep the pipe open until the client has read the response.
                await pipe.ReadExactlyAsync(new byte[1].AsMemory(), replyTimeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { }
            finally { if (exit) _ = Dispatcher.InvokeAsync(() => Shutdown()); }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stopping.Cancel();
        exiting = true;
        watchdog?.Stop();
        bar?.Stop();
        try { controller?.Dispose(); }
        finally
        {
            if (ownsInstance) instance.ReleaseMutex();
            instance.Dispose();
            base.OnExit(e);
        }
    }
}
