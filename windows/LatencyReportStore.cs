using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PersonalTunnel;

internal static partial class LatencyReportStore
{
    sealed record Receipt(string ProfileId, LatencyReport? Report, LatencyRow[]? Latest = null);
    static string CachePath => Path.Combine(CoreSession.Home, "node-latency.dpapi");

    public static string? ProfileId(string profilePath, string subscription)
    {
        try
        {
            using var profile = File.OpenRead(profilePath);
            if (profile.Length > CoreSession.MaxProfile) return null;
            // Quota notices and nodes can change on an ordinary refresh of the same
            // subscription. A local YAML import is identified by its complete content.
            return subscription.Length == 0
                ? "file-" + Convert.ToHexString(SHA256.HashData(profile))
                : "subscription-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subscription)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static (LatencyReport? Report, LatencyRow[] Latest) Load(string? profileId)
    {
        if (profileId is null) return (null, []);
        try
        {
            var info = new FileInfo(CachePath);
            if (!info.Exists || info.Length > 64 * 1024 * 1024) return (null, []);
            var json = ProtectedData.Unprotect(File.ReadAllBytes(CachePath), null, DataProtectionScope.CurrentUser);
            var receipt = JsonSerializer.Deserialize<Receipt>(json);
            if (receipt?.ProfileId != profileId) return (null, []);
            var report = receipt.Report is { Status: "completed", FinishedAt: not null, Rows.Length: > 0 } saved ? saved : null;
            return (report, receipt.Latest ?? report?.Rows ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { return (null, []); }
    }

    [GeneratedRegex(@"@|://|[?=&\\]|(?:\d{1,3}\.){3}|::|[a-f0-9]+:[a-f0-9]+:|(?:[a-z0-9-]+\.)+[a-z]{2,}\b|(?:账号|账户|用户名|user(?:name)?|account|password|token)\s*[:：=]|\d{7,}|[a-z0-9_-]{24,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SensitiveLabel();

    static LatencyRow[] ForStorage(IEnumerable<LatencyRow> rows) => rows.Select((row, index) => SensitiveLabel().IsMatch(row.Name)
        ? row with { Name = $"节点 {index + 1}" } : row).ToArray();

    public static void Save(string profileId, LatencyReport? report, IEnumerable<LatencyRow> latest)
    {
        if (report is not null) report = report with { Rows = ForStorage(report.Rows) };
        var data = JsonSerializer.SerializeToUtf8Bytes(new Receipt(profileId, report, ForStorage(latest)));
        byte[] encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(CoreSession.Home);
        string temporary = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, CachePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
