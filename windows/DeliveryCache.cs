using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PersonalTunnel;

// Connected Cache endpoints belong to the local network's delivery jobs. Never publish them.
internal sealed class DeliveryCache
{
    const string Name = "windows-delivery";
    public const string Rule = "RULE-SET," + Name + ",DIRECT,no-resolve";
    public static readonly LocalRuleSet Provider = new(Name);

    // Only extend an explicitly direct domain policy to cache addresses returned by Windows.
    // Match labels (not substrings), respect earlier local exceptions and ignore catchalls.
    internal static string[] Build(IEnumerable<(string? Host, string? Source)> jobs, string[] policy)
    {
        var domains = policy.Select(rule => rule.Split(','))
            .Where(f => f.Length == 3 && f[0] is "DOMAIN" or "DOMAIN-SUFFIX" && f[1].Contains('.')).ToArray();
        var rules = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (host, source) in jobs)
        {
            if (!IPAddress.TryParse(host, out var address) || address.ToString() != host ||
                RouteLogExchange.PublicHost(host) != host ||
                !Uri.TryCreate(source, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
                !url.IsDefaultPort || url.UserInfo.Length > 0) continue;
            var domain = url.IdnHost.TrimEnd('.');
            var match = Array.Find(domains, f => domain.Equals(f[1], StringComparison.OrdinalIgnoreCase) ||
                f[0] == "DOMAIN-SUFFIX" && domain.EndsWith("." + f[1], StringComparison.OrdinalIgnoreCase));
            if (match?[2] != "DIRECT") continue;
            var cidr = address.AddressFamily == AddressFamily.InterNetwork ? $"IP-CIDR,{host}/32" : $"IP-CIDR6,{host}/128";
            rules.Add($"AND,((NETWORK,TCP),(DST-PORT,80),({cidr},no-resolve))");
            if (rules.Count >= 256) break;
        }
        return rules.ToArray();
    }

    static IEnumerable<(string?, string?)> Jobs()
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic service = locator.ConnectServer(".", @"root\Microsoft\Windows\DeliveryOptimization");
        dynamic rows = service.ExecQuery("SELECT CacheHost, SourceURL FROM MSFT_DeliveryOptimizationFile");
        foreach (dynamic row in rows)
        {
            string? host = row.Properties_.Item("CacheHost").Value as string;
            string? source = row.Properties_.Item("SourceURL").Value as string;
            yield return (host, source);
        }
    }

    internal static string[] Discover(string[] rules) => Build(Jobs(), rules);

    readonly SemaphoreSlim wake = new(0, 1);

    // Discovery traffic usually precedes payload dials. Only Windows can supply cache addresses.
    public void Observe(string host, ushort port, string route, string kind, string value)
    {
        bool discovery = route == "DIRECT" && kind is "Domain" or "DomainSuffix" && value.Contains('.');
        bool fallback = route == "PROXY" && kind == "Match" && port == 80 && IPAddress.TryParse(host, out _);
        if ((discovery || fallback) && wake.CurrentCount == 0)
        {
            try { wake.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    public async Task Monitor(HttpClient api, string[] rules, CancellationToken token)
    {
        var log = new TunnelDiagnostics(RoutingLog.DirectoryPath, "delivery-");
        string[]? applied = null;
        bool failed = false;
        int burst = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (applied is not null || failed)
                {
                    var delay = burst > 0 ? TimeSpan.FromSeconds(2) : TimeSpan.FromMinutes(2);
                    if (await wake.WaitAsync(delay, token)) burst = 10;
                    else if (burst > 0) burst--;
                }
                try
                {
                    var next = Discover(rules);
                    token.ThrowIfCancellationRequested();
                    if (applied is not null && applied.SequenceEqual(next) && !failed) continue;
                    applied = null;
                    await Provider.Replace(api, next, token);
                    applied = next;
                    failed = false;
                    log.Write("cache_refreshed", new { count = next.Length });
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is COMException or IOException
                    or UnauthorizedAccessException or HttpRequestException or OperationCanceledException
                    or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException or UriFormatException)
                {
                    if (!failed) log.Write("cache_unavailable", new { errorType = ex.GetType().Name });
                    failed = true;
                    // Discovery can disappear while a cached address is still installed.
                    // A failed refresh must never renew an unverified old destination.
                    if (applied is not { Length: 0 })
                    {
                        try
                        {
                            await Provider.Replace(api, [], token);
                            applied = [];
                        }
                        catch (Exception clear) when (!token.IsCancellationRequested && clear is
                            IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
                        {
                            applied = null;
                            log.Write("cache_clear_failed", new { errorType = clear.GetType().Name });
                        }
                    }
                }
                finally { await Task.Delay(500, token); }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }
}
