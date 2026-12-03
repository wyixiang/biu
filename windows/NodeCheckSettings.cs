using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PersonalTunnel;

internal sealed record NodeCheckSettings(int IntervalMinutes, string HealthCheckUrl, int TimeoutMs)
{
    public const string DefaultHealthCheckUrl = "https://www.gstatic.com/generate_204";
    static string FilePath => Path.Combine(CoreSession.Home, "node-check.json");
    const int MaxFileBytes = 8 * 1024;
    static readonly NodeCheckSettings Default = new(30, DefaultHealthCheckUrl, 3500);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public TimeSpan NormalInterval => TimeSpan.FromMinutes(IntervalMinutes);

    public static NodeCheckSettings Load()
    {
        try
        {
            using var stream = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxFileBytes) return Default;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            ReadOnlySpan<byte> json = bytes;
            if (json.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) json = json[3..];
            var local = JsonSerializer.Deserialize<LocalSettings>(json, Json);
            if (local is null) return Default;

            int interval = local.IntervalMinutes ?? Default.IntervalMinutes;
            int timeout = local.TimeoutMs ?? Default.TimeoutMs;
            string address = local.HealthCheckUrl?.Trim() ?? Default.HealthCheckUrl;
            if (interval is < 5 or > 180 || timeout is < 1000 or > 8000 || address.Length > 2048 ||
                !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
                return Default;

            return new(interval, uri.AbsoluteUri, timeout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Default;
        }
    }

    sealed record LocalSettings(int? IntervalMinutes, string? HealthCheckUrl, int? TimeoutMs);
}
