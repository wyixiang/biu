using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PersonalTunnel;

internal sealed record CommandRequest(string Command, string? Argument = null);
internal sealed record RuleLogExchangeRequest(string Directory, int Days);

internal sealed record TunnelState(bool ProfileLoaded, bool Connected, string? Mode, string? SelectedNode,
    string[] Nodes, int? ProxyPort, bool Busy, string LogDirectory, string RuleOverridesPath,
    string AutoRegion, string? ActiveNode, DateTimeOffset? LastNodeCheck, NodeMeasurement[] NodeQuality,
    long? DownloadBytesPerSecond = null, long? UploadBytesPerSecond = null,
    SubscriptionQuota? Quota = null, string RoutingMode = "ikerRule", SubscriptionInfo? ProfileInfo = null,
    DateTimeOffset? NextNodeCheck = null, bool NodeCheckRunning = false, string? HealthUpdateNotice = null,
    DateTimeOffset? NextTopNodeCheck = null, DateTimeOffset? NextFullNodeCheck = null, DateTimeOffset? NextSubscriptionRefresh = null);

internal sealed record SubscriptionQuota(long? RemainingBytes, long? TotalBytes, long? UsedBytes,
    bool Unlimited, DateTimeOffset? ExpiresAt, DateTimeOffset UpdatedAt, DateOnly? NextResetDate = null);

internal sealed record SubscriptionInfo(string Name, string SourceKind, int? NodeCount, DateTimeOffset UpdatedAt,
    string? BillingPeriod = null, string? QuotaPeriod = null);

internal sealed record NodeMeasurement(string Name, int? LatencyMs, double? DownloadMbps, string? SpeedStatus = null);

internal sealed record LatencyRow(string Name, int? LatencyMs = null, string Status = "pending", DateTimeOffset? TestedAt = null,
    double? DownloadMbps = null, string? SpeedStatus = null, bool ActiveAtStart = false, DateTimeOffset? SpeedTestedAt = null);
internal sealed record LatencyReport(DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, LatencyRow[] Rows,
    string Status, string? Notice = null, string Region = "any", bool TopOnly = false);

internal sealed record CommandResult(bool Ok, string Message, TunnelState? State = null,
    int? ImportedNodes = null, int? LatencyMs = null, LatencyReport? Report = null, string[]? Rules = null,
    JsonElement? LogSummary = null);

internal static class CommandProtocol
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public static readonly string PipeName = GetPipeName();
    static readonly PipeSecurity LocalSecurity = CreateLocalSecurity();

    static string GetPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return $"PersonalTunnel.Commands.v1.{identity.User!.Value}.{process.SessionId}";
    }

    static PipeSecurity CreateLocalSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public static NamedPipeServerStream CreateServer(bool first = false) =>
        NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            0, 0, LocalSecurity);

    public static NamedPipeClientStream CreateClient() =>
        new(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);

    public static async Task<T?> Read<T>(PipeStream pipe, CancellationToken token)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        var line = await reader.ReadLineAsync(token);
        return line is null ? default : JsonSerializer.Deserialize<T>(line, Json);
    }

    public static async Task Write<T>(PipeStream pipe, T value, CancellationToken token)
    {
        var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Json) + "\n");
        await pipe.WriteAsync(data, token);
        await pipe.FlushAsync(token);
    }

    public static async Task<CommandResult> Exchange(NamedPipeClientStream pipe, CommandRequest request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        await Write(pipe, request, timeout.Token);
        var result = await Read<CommandResult>(pipe, timeout.Token)
            ?? throw new IOException("biu 未返回结果。");
        await pipe.WriteAsync(new byte[1].AsMemory(), timeout.Token);
        return result;
    }
}
