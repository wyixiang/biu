using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Text.Json;

namespace PersonalTunnel;

internal sealed record HeldCore(Guid JobId, int ProcessId, long StartedAt, int ProxyPort, int ApiPort,
    string Secret, int ProbePort, string ProbePassword, int ReportPort, string ReportPassword, string[]? LoadedIkerRules,
    int[]? AdditionalReportPorts = null)
{
    public Process OpenProcess(KillOnCloseJob job)
    {
        var process = Process.GetProcessById(ProcessId);
        try
        {
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != StartedAt || !job.Contains(process))
                throw new TunnelException("原来的 Mihomo 进程已经退出。");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }
}

internal sealed record HeldTunnel(int Version, Guid Id, HeldCore Core, string Mode, string RoutingMode,
    string? SelectedNode, string? SubscriptionId, DateTimeOffset? NextTop = null, DateTimeOffset? NextFull = null,
    DateTimeOffset? NextRecovery = null);

internal sealed class TunnelHandoff(HeldTunnel tunnel, EventWaitHandle release) : IDisposable
{
    static string StatePath => Path.Combine(CoreSession.Home, $"held-tunnel-{Process.GetCurrentProcess().SessionId}.dpapi");

    public HeldTunnel Tunnel { get; } = tunnel;
    public const int Version = 1;

    static string Signal(Guid id, string kind) => $@"Local\PersonalTunnel.Handoff.{id:N}.{kind}";

    static HeldTunnel? Read()
    {
        if (!File.Exists(StatePath)) return null;
        var bytes = SubscriptionStorage.Protect(File.ReadAllBytes(StatePath), decrypt: true);
        return JsonSerializer.Deserialize<HeldTunnel>(bytes);
    }

    static void Write(HeldTunnel state)
    {
        var temporary = $"{StatePath}.{state.Id:N}.tmp";
        try
        {
            var bytes = SubscriptionStorage.Protect(JsonSerializer.SerializeToUtf8Bytes(state), decrypt: false);
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, StatePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    static void Cleanup()
    {
        try { File.Delete(StatePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static async Task Hold(HeldTunnel state)
    {
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(state.Id, "ready"));
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(state.Id, "release"));
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--keep-tunnel");
        start.ArgumentList.Add(state.Id.ToString("N"));
        Write(state);
        try
        {
            using var helper = Process.Start(start) ?? throw new TunnelException("无法启动保留连接的后台助手。");
            bool started = await Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(5)));
            if (!started || helper.HasExited) throw new TunnelException("后台助手无法接管连接，biu 仍保持运行。");
        }
        catch
        {
            release.Set();
            Cleanup();
            throw;
        }
    }

    public static TunnelHandoff? OpenPending(bool canResumeTun = true)
    {
        var state = Read();
        if (state is null) return null;
        var rights = EventWaitHandleRights.Synchronize;
        if (state.Mode != "tun" || canResumeTun) rights |= EventWaitHandleRights.Modify;
        if (!EventWaitHandleAcl.TryOpenExisting(Signal(state.Id, "release"), rights, out var release))
        {
            Cleanup();
            return null;
        }
        if (state.Version == Version && state.Mode is "proxy" or "tun" &&
            state.RoutingMode is "ikerRule" or "rules" or "global" or "direct")
            return new TunnelHandoff(state, release);
        release.Dispose();
        throw new TunnelException("无法读取后台助手的连接状态。");
    }

    public void Complete()
    {
        release.Set();
        Cleanup();
    }

    public void Dispose() => release.Dispose();

    public static int Keep(Guid id)
    {
        try
        {
            var state = Read();
            if (state is null || state.Id != id || state.Version != Version) return 1;
            using var ready = EventWaitHandle.OpenExisting(Signal(id, "ready"));
            using var release = EventWaitHandle.OpenExisting(Signal(id, "release"));
            using var job = KillOnCloseJob.Open(state.Core.JobId);
            using var core = state.Core.OpenProcess(job);
            ready.Set();
            while (!release.WaitOne(500))
            {
                if (!core.HasExited) continue;
                if (state.Mode == "proxy") SystemProxy.Recover(state.Core.ProxyPort);
                break;
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
            ArgumentException or InvalidOperationException or WaitHandleCannotBeOpenedException or JsonException or TunnelException)
        {
            return 1;
        }
    }
}
