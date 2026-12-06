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
        bool useTun = e.Args.Contains("--tun");
        bool elevatedRestart = useTun || e.Args.Contains("--resume-tunnel");
        bool background = e.Args.Contains("--background");
        try { ownsInstance = instance.WaitOne(elevatedRestart ? 3000 : 0); }
        catch (AbandonedMutexException) { ownsInstance = true; }
        if (!ownsInstance)
        {
            if (!background && !elevatedRestart) await ShowExistingWindow();
            Shutdown();
            return;
        }

        string stage = "open_pending_handoff";
        Guid? handoffId = null;
        try
        {
            bool administrator = TunnelController.IsAdministrator();
            using var handoff = TunnelHandoff.OpenPending(canResumeTun: administrator);
            handoffId = handoff?.Tunnel.Id;
            if (handoff?.Tunnel.Mode == "tun" && !administrator)
            {
                TunnelDiagnostics.Local.Write("handoff_requires_elevation", new { handoffId, background });
                if (!background && RestartElevated("--resume-tunnel")) return;
                if (!background) MessageBox.Show("TUN 连接仍在后台运行。请以管理员身份打开 biu 接回连接。", "biu");
                Shutdown(1);
                return;
            }

            stage = "prepare_controller";
            controller = new TunnelController(manageProxy: handoff is null);
            if (handoff is not null)
            {
                stage = "verify_existing_tunnel";
                await controller.PrepareResume(handoff.Tunnel);
            }
            stage = "start_interface";
            var pipe = CommandProtocol.CreateServer(first: true);
            watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            watchdog.Tick += (_, _) => controller.CheckCore();
            if (!background) ShowWindow(useTun);
            bar = new TaskbarBar(controller, () => ShowWindow(), RequestKeepTunnel, RequestQuit);
            bar.Start();
            if (handoff is not null)
            {
                stage = "complete_handoff";
                controller.CompleteResume(handoff);
            }
            stage = "start_services";
            watchdog.Start();
            _ = Task.Run(() => Serve(pipe, stopping.Token));
        }
        catch (Exception ex)
        {
            TunnelDiagnostics.Local.Write("startup_failed", new { handoffId, stage, background, errorType = ex.GetType().Name });
            if (!background) MessageBox.Show("无法启动 biu 或接回后台连接。请打开原版本重试。", "biu");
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

    async void RequestKeepTunnel()
    {
        var result = await Execute(new("keep-tunnel"));
        if (result.Ok) Shutdown();
        else MessageBox.Show(result.Message, "biu");
    }

    internal bool RestartElevated(string arguments = "--tun")
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true, Verb = "runas", Arguments = arguments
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
        if (exiting) return controller!.Result(false, "biu 正在退出。");
        switch (request.Command)
        {
            case "show":
                ShowWindow();
                return controller!.Result(true, "已打开窗口。");
            case "show-latency":
                ShowWindow();
                dashboard!.OpenLatencyPage();
                return controller!.Result(true, "已打开节点测速结果。");
            case "show-rules":
                ShowWindow();
                dashboard!.OpenRulesPage();
                return controller!.Result(true, "已打开路由规则。");
            case "shutdown":
                var result = await controller!.Execute(new("disconnect"));
                if (!result.Ok) return result;
                exiting = true;
                return result with { Message = "已断开，正在退出 biu。" };
            case "keep-tunnel":
                var preserved = await controller!.KeepTunnel();
                if (preserved.Ok) exiting = true;
                return preserved;
            default:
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
                exit = request.Command is "shutdown" or "keep-tunnel" && result.Ok;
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
