using System.IO;
using System.Net.Http;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PersonalTunnel;

internal static partial class ProfileDetails
{
    sealed record Periods(string Source, string Billing, string Allowance);
    sealed record RefreshAttempt(string Source, DateTimeOffset At);
    static string PeriodFile => Path.Combine(CoreSession.Home, "subscription-period.json");
    static string RefreshFile => Path.Combine(CoreSession.Home, "subscription-refresh.json");
    static string SourceId(string url) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));

    public static DateTimeOffset? LastScheduledRefresh(string url)
    {
        try
        {
            var attempt = JsonSerializer.Deserialize<RefreshAttempt>(File.ReadAllText(RefreshFile));
            return attempt?.Source == SourceId(url) ? attempt.At : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static void RecordScheduledRefresh(string url, DateTimeOffset at)
    {
        string temporary = RefreshFile + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new RefreshAttempt(SourceId(url), at)));
        File.Move(temporary, RefreshFile, overwrite: true);
    }

    public static SubscriptionInfo? WithPeriods(SubscriptionInfo? info, string url)
    {
        if (info is null || url.Length == 0 || !File.Exists(PeriodFile)) return info;
        try
        {
            var period = JsonSerializer.Deserialize<Periods>(File.ReadAllText(PeriodFile));
            if (period?.Source == SourceId(url)) return info with { BillingPeriod = period.Billing, QuotaPeriod = period.Allowance };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return info;
    }

    public static void SetPeriods(string url, string billing, string allowance)
    {
        if (string.IsNullOrEmpty(url)) throw new TunnelException("请先导入在线订阅。");
        string temp = PeriodFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Periods(SourceId(url), billing, allowance)));
        File.Move(temp, PeriodFile, overwrite: true);
    }
    public static string? DownloadName(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("profile-title", out var titles))
        {
            var title = titles.FirstOrDefault()?.Trim();
            if (title is { Length: <= 512 } && title.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
            {
                try { title = Encoding.UTF8.GetString(Convert.FromBase64String(title[7..])); }
                catch (FormatException) { title = null; }
            }
            if (SafeName(title) is { } name) return name;
        }
        var disposition = response.Content.Headers.ContentDisposition;
        var file = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"');
        if (file is null || file.IndexOfAny(['/', '\\', ':']) >= 0) return null;
        return SafeName(Path.GetFileNameWithoutExtension(file));
    }

    // Accept short display names. Addresses, query strings and opaque identifiers do not belong in this field.
    static string? SafeName(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 48 ||
            name.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '_' or '·' or '(' or ')')) ||
            Regex.IsMatch(name, @"[A-Za-z0-9_-]{15,}|[0-9]{8,}")) return null;
        return name;
    }

    [GeneratedRegex("""(?:^|[,{]\s*)["']?name["']?\s*:\s*["']?(?<name>[^,'"\}\r\n]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex NameField();

    public static SubscriptionInfo Describe(byte[] data, string? sourceUrl, string? title, int? nodeCount, DateTimeOffset updatedAt)
    {
        int entries = 0, listIndent = -1;
        bool inProxies = false, youtu = false;
        using var reader = new StringReader(Encoding.UTF8.GetString(data).TrimStart('\uFEFF'));
        while (reader.ReadLine() is { } line)
        {
            if (!inProxies)
            {
                if (line.TrimEnd() == "proxies:") inProxies = true;
                continue;
            }
            var content = line.TrimStart();
            if (content.Length == 0 || content.StartsWith('#')) continue;
            int indent = line.Length - content.Length;
            if (indent == 0 && !content.StartsWith("- ")) break;
            if (content.StartsWith("- "))
            {
                if (listIndent < 0) listIndent = indent;
                if (listIndent != indent) continue;
                entries++;
                content = content[2..].TrimStart();
            }
            if (!content.Contains("name", StringComparison.OrdinalIgnoreCase)) continue;
            var field = NameField().Match(content);
            if (!field.Success) continue;
            string name = field.Groups["name"].Value.Trim();
            if (name.Equals("官网youtunice.com", StringComparison.OrdinalIgnoreCase)) youtu = true;
            if (Regex.IsMatch(name, CoreSession.ProviderNotice)) entries--;
        }
        bool online = !string.IsNullOrEmpty(sourceUrl);
        var label = youtu ? "悠兔" : SafeName(title) ?? (online ? "在线订阅" : "本地配置");
        return new(label, online ? "online" : "local", nodeCount ?? (listIndent >= 0 && entries > 0 ? entries : null), updatedAt);
    }
}
