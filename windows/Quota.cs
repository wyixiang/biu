using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PersonalTunnel;

internal sealed record SubscriptionProfile(byte[] Data, SubscriptionQuota? Quota, string? SourceId = null, string? Title = null);

internal static class Quota
{
    const string Name = """(?:^|[\s{,])["']?name["']?[ \t]*:[ \t]*["']?""";
    static readonly Regex Balance = new(Name + @"剩余流量[ \t]*[:：][ \t]*(?:(?<size>[0-9]+(?:\.[0-9]+)?)[ \t]*(?<unit>B|[KMGTPE]i?B)\b|(?<unlimited>无限|不限|∞))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex Expiry = new(Name + @"套餐到期[ \t]*[:：][ \t]*(?<date>\d{4}-\d{1,2}-\d{1,2}(?:[ T]\d{1,2}:\d{2}(?::\d{2})?)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex Reset = new(Name + @"(?:距离下次重置剩余[ \t]*[:：][ \t]*(?<days>\d+)[ \t]*天|下次重置(?:日期|时间)[ \t]*[:：][ \t]*(?<date>\d{4}-\d{1,2}-\d{1,2}))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static SubscriptionQuota? Parse(byte[] data, IEnumerable<string> headers, DateTimeOffset updated)
    {
        var values = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in headers)
        foreach (var field in line.Split(';', ','))
        {
            var pair = field.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || !long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) continue;
            values[pair[0]] = values.TryGetValue(pair[0], out var previous) && previous != number ? null : number;
        }
        var upload = values.GetValueOrDefault("upload");
        var download = values.GetValueOrDefault("download");
        decimal? usage = (decimal?)upload + download;
        long? used = usage <= long.MaxValue ? (long?)usage : null;
        var total = values.GetValueOrDefault("total");
        bool unlimited = total == 0;
        if (unlimited) total = null;
        long? remaining = total is long limit && usage is decimal taken ? (long)Math.Max(0m, limit - taken) : null;
        var expiry = values.GetValueOrDefault("expire");
        if (expiry > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) expiry = null;
        DateTimeOffset? expiresAt = expiry is > 0 ? DateTimeOffset.FromUnixTimeSeconds(expiry.Value) : null;
        using var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var yaml = reader.ReadToEnd();
        if (!unlimited && remaining is null)
        {
            var match = Balance.Match(yaml);
            if (match.Success)
            {
                unlimited = total is null && match.Groups["unlimited"].Success;
                if (decimal.TryParse(match.Groups["size"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size))
                {
                    var unit = char.ToUpperInvariant(match.Groups["unit"].Value[0]);
                    decimal factor = 1m;
                    for (int n = 0; n < "BKMGTPE".IndexOf(unit); n++) factor *= 1024;
                    if (size <= long.MaxValue / factor)
                    {
                        var bytes = (long)decimal.Round(size * factor);
                        if (total is null || bytes <= total) remaining = bytes;
                    }
                }
            }
        }
        if (expiry is null && DateTimeOffset.TryParse(Expiry.Match(yaml).Groups["date"].Value,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date)) expiresAt = date;
        DateOnly? nextReset = null;
        var reset = Reset.Match(yaml);
        var observedDay = DateOnly.FromDateTime(updated.LocalDateTime);
        if (DateOnly.TryParse(reset.Groups["date"].Value, CultureInfo.InvariantCulture, out var resetDate))
            nextReset = resetDate;
        else if (int.TryParse(reset.Groups["days"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var days) &&
                 days <= DateOnly.MaxValue.DayNumber - observedDay.DayNumber)
            nextReset = observedDay.AddDays(days);
        if (!unlimited && remaining is null && total is null && used is null && expiresAt is null && nextReset is null) return null;
        return new(remaining, total, used, unlimited, expiresAt, updated, nextReset);
    }

    sealed record Receipt(string? SourceId, string ProfileId, SubscriptionQuota? Quota,
        string? Title, int? NodeCount, DateTimeOffset ProfileUpdatedAt);

    public static string? SourceId(string? source) => string.IsNullOrWhiteSpace(source)
        ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Trim())));

    sealed record StoredProfile(byte[] Data, string ProfileId, Receipt? Receipt, DateTimeOffset UpdatedAt);

    static StoredProfile? ReadProfile(string profilePath, string cachePath, string? source)
    {
        try
        {
            var info = new FileInfo(profilePath);
            if (!info.Exists || info.Length > CoreSession.MaxProfile) return null;
            byte[] data = File.ReadAllBytes(profilePath);
            var receipt = ReadReceipt(cachePath);
            string profileId = Convert.ToHexString(SHA256.HashData(data));
            if (receipt?.SourceId != SourceId(source) || receipt?.ProfileId != profileId) receipt = null;
            return new(data, profileId, receipt, receipt?.ProfileUpdatedAt ?? info.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static SubscriptionQuota? Load(string profilePath, string cachePath, string? source)
    {
        var profile = ReadProfile(profilePath, cachePath, source);
        return profile?.Receipt?.Quota ?? (profile is null ? null : Parse(profile.Data, [], profile.UpdatedAt));
    }

    public static SubscriptionInfo? Inspect(string profilePath, string cachePath, string? source)
    {
        var profile = ReadProfile(profilePath, cachePath, source);
        return profile is null ? null : ProfileDetails.Describe(profile.Data, source, profile.Receipt?.Title,
            profile.Receipt?.NodeCount, profile.UpdatedAt);
    }

    public static void Refresh(string profilePath, string cachePath, string source, SubscriptionQuota quota)
    {
        var profile = ReadProfile(profilePath, cachePath, source);
        if (profile is null || profile.Receipt?.Quota?.UpdatedAt > quota.UpdatedAt) return;
        Save(cachePath, SourceId(source), profile.ProfileId, quota, profile.Receipt?.Title,
            profile.Receipt?.NodeCount, profile.UpdatedAt, static () => { });
    }

    static Receipt? ReadReceipt(string cachePath)
    {
        try
        {
            var info = new FileInfo(cachePath);
            return info.Exists && info.Length <= 4096 ? JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(cachePath)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Save(string cachePath, string? sourceId, string profileId, SubscriptionQuota? quota,
        string? title, int? count, DateTimeOffset updated, Action commit)
    {
        var temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new Receipt(sourceId, profileId, quota, title, count, updated)));
            Replace(temporary, cachePath, commit);
        }
        finally { File.Delete(temporary); }
    }

    public static void Replace(string staged, string destination, Action commit)
    {
        var backup = staged + ".bak";
        bool replacing = File.Exists(destination);
        if (replacing) File.Replace(staged, destination, backup);
        else File.Move(staged, destination);
        try { commit(); }
        catch
        {
            if (replacing) File.Move(backup, destination, overwrite: true);
            else File.Delete(destination);
            throw;
        }
        if (replacing)
        {
            try { File.Delete(backup); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
