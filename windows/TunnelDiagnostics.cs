using System.IO;
using System.Text;
using System.Text.Json;

namespace PersonalTunnel;

// The controller writes this timeline on its dispatcher. It stays local to the device.
internal sealed class TunnelDiagnostics(string directory)
{
    const string Prefix = "tunnel-";
    const int MaxDailyBytes = 2 * 1024 * 1024;
    public static TunnelDiagnostics Local { get; } = new(RoutingLog.DirectoryPath);
    DateOnly date;
    long size;

    public void Write(string name, object details)
    {
        var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(now.DateTime);
        var file = Path.Combine(directory, $"{Prefix}{today:yyyy-MM-dd}.jsonl");
        try
        {
            if (date != today)
            {
                Directory.CreateDirectory(directory);
                RoutingLog.Prune(directory, Prefix, today);
                size = File.Exists(file) ? new FileInfo(file).Length : 0;
                date = today;
            }
            if (size >= MaxDailyBytes) return;
            var line = JsonSerializer.Serialize(new { time = now, @event = name, details }, CommandProtocol.Json) + "\n";
            var bytes = Encoding.UTF8.GetByteCount(line);
            if (size + bytes > MaxDailyBytes) return;
            File.AppendAllText(file, line);
            size += bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string? Node(string? name) => name is not null &&
        (name.Length > 120 || name.Contains("://", StringComparison.Ordinal) || name.Any(char.IsControl))
            ? "<redacted>" : name;
}
