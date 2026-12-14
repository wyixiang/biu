using System.Text.Json;
using PersonalTunnel;

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

var day = new DateOnly(2026, 1, 1);
var now = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
string dir = Directory.CreateTempSubdirectory("biu-tests-").FullName;
TrafficDay batch;
try
{
    using var audit = new TrafficAudit(dir);
    var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
    JsonElement Snapshot(int n)
    {
        object Flow(int i, string? process, string host, bool proxy, string inboundName = "", string path = "") =>
            new { id = ids[i], upload = n, download = n * 10,
                metadata = new { process, host, inboundName, processPath = path },
                chains = new[] { proxy ? CoreSession.Group : "DIRECT" } };
        return JsonSerializer.SerializeToElement(new {
            uploadTotal = n * 6, downloadTotal = n * 60, connections = new[] {
                Flow(0, "Foo.EXE", "one.github.com", true),
                Flow(1, null, "two.github.com", false, path: @"C:\Users\private\foo.exe"),
                Flow(2, "bar.exe", "one.github.com", true),
                Flow(3, "other.exe", "10.0.0.1", false),
                Flow(4, "probe.exe", "one.github.com", true, "personal-tunnel-report-1"),
                Flow(5, null, "two.github.com", false)
            } });
    }
    audit.Capture(Snapshot(2), now, true);
    audit.Capture(Snapshot(3), now.AddSeconds(1), true);
    audit.Capture(Snapshot(5), now.AddSeconds(2), true);
    audit.Flush();
    var text = File.ReadAllText(Directory.GetFiles(dir).Single());
    batch = JsonSerializer.Deserialize<TrafficDay>(text, CommandProtocol.Json)!;
    Check(batch.Targets.Length == 2 && batch.SampledAt == now.AddSeconds(2) &&
        !text.Contains("private") && !text.Contains("probe.exe") && !text.Contains("10.0.0.1"), "timestamp, basename only, exclusions");
}
finally { Directory.Delete(dir, true); }

var merged = new TrafficLogExchange(day, day.AddDays(1));
merged.AddMachine([batch, batch with { Day = day.AddDays(1) }]);
merged.AddMachine([batch]);
var report = merged.Report();
Check(report.TopTools is [{ Tool: "foo.exe", Machines: 2, DaysSeen: 2, UploadBytes: 18, DownloadBytes: 180,
    DirectBytes: 99, ProxyBytes: 99, TopSources.Length: 2 }, { Tool: "bar.exe", TotalBytes: 99 }],
    "same process across targets, days and machines");
Check(report.EngineBytes == 594 && report.AttributedBytes == 396 && report.UnknownToolBytes == 99 &&
    report.UnattributedBytes == 198 && report.TopSources.Length == 2, "no double counting or guessed process");
merged.AddMachine([new(day, new(4, 6), [new("github.com", true, new(4, 6))])]);
Check(merged.Report().UnknownToolBytes == 109, "legacy target-only summaries");
foreach (var invalid in new[] { (@"c:\user\abc.exe", 1), ("abc.exe", 11) })
    merged.AddMachine([new(day, new(0, 10), [new("github.com", true, new(0, 10), new() { [invalid.Item1] = new(0, invalid.Item2) })])]);
Check(merged.Report().IgnoredFiles == 2, "reject paths and inflated totals");

var split = new TrafficLogExchange(day, day);
split.AddMachine([new(day, new(1, 12), [new("github.com", true, new(1, 12),
    new() { ["a.exe"] = new(0, 8), ["b.exe"] = new(0, 5) })])]);
Check(split.Report() is { IgnoredFiles: 1, AttributedBytes: 0 }, "combined tool totals cannot exceed the target");
var bundled = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "rules", "ikerRule.yaml"));
string[] rules;
var exceptions = Path.GetTempFileName();
try
{
    rules = RoutingRules.IkerRules(exceptions, bundled);
    File.WriteAllText(exceptions, "IP-CIDR,8.8.8.8/32,PROXY");
    var overridden = RoutingRules.IkerRules(exceptions, bundled);
    var manual = Array.IndexOf(overridden, RoutingRules.ReadOverrides(exceptions).Single());
    var cacheIndex = Array.IndexOf(overridden, DeliveryCache.Rule);
    var adaptiveIndex = Array.IndexOf(overridden, AdaptiveDirect.Rule);
    Check(manual >= 0 && manual < adaptiveIndex && adaptiveIndex < cacheIndex,
        "temporary verified rules cannot override a manual proxy");
    Check(manual >= 0 && manual < cacheIndex && cacheIndex < Array.IndexOf(overridden, $"MATCH,{CoreSession.Group}"),
        "manual proxy takes precedence over delivery cache and final fallback");
}
finally { File.Delete(exceptions); }
const string origin = "http://msedge.b.tlu.dl.delivery.mp.microsoft.com/package";
var cache = DeliveryCache.Build([("8.8.8.8", origin), ("8.8.8.8", origin), ("10.0.0.1", origin),
    ("8.8.4.4", "https://notdelivery.mp.microsoft.com"), ("8.8.4.4", "https://delivery.mp.microsoft.com.evil.invalid"),
    ("8.8.4.4", "https://github.com"), ("8.8.4.4/24", origin)], rules);
Check(cache is ["AND,((NETWORK,TCP),(DST-PORT,80),(IP-CIDR,8.8.8.8/32,no-resolve))"], "cache scope and suffix boundaries");
Check(DeliveryCache.Build([("8.8.8.8", origin)], ["DOMAIN-SUFFIX,delivery.mp.microsoft.com,PROXY", ..rules]).Length == 0,
    "local exceptions win");
var rotated = DeliveryCache.Build([("8.8.4.4", origin)], rules);
Check(rotated is ["AND,((NETWORK,TCP),(DST-PORT,80),(IP-CIDR,8.8.4.4/32,no-resolve))"] &&
    DeliveryCache.Build([], rules).Length == 0, "rotated cache replaces old address, empty jobs clear it");
if (args.Contains("--live"))
    Console.WriteLine($"Windows cached endpoints {DeliveryCache.Discover(rules).Length}");

var instant = now.AddHours(1);
var routine = new NodeCheckSchedule();
routine.Start(instant, instant, instant.AddSeconds(2));
routine.Complete(NodeCheckKind.Full, instant);
Check(routine.Due(instant.AddSeconds(5)) is null && routine.Due(instant.AddMinutes(10)) == NodeCheckKind.Top,
    "full check resets top timer");
Check(NodeOptimizer.SpeedCandidates(Enumerable.Range(1, 10).Select(n => ($"n{n}", n)), "n8")
    .SequenceEqual(["n1","n2","n3","n8"]), "top 30 percent plus incumbent");

dir = Directory.CreateTempSubdirectory("biu-routing-tests-").FullName;
try
{
    using var amounts = new TrafficAudit(dir);
    var samplePolicy = new AdaptiveDirect(new(), dir);
    var flowId = Guid.NewGuid();
    JsonElement Flow(long bytes, object? port = null) => JsonSerializer.SerializeToElement(new
    {
        uploadTotal = 0, downloadTotal = bytes, connections = new[] { new {
            id = flowId, upload = 0, download = bytes, chains = new[] { "selected", "Tunnel" },
            rule = "Match", metadata = new { process = "Transfer.exe", network = "tcp", destinationIP = "8.8.8.8", destinationPort = port ?? "443" }
        } }
    });
    amounts.Capture(Flow(0), now, true, samplePolicy);
    amounts.Capture(Flow(20 * 1024 * 1024), now.AddSeconds(1), true, samplePolicy);
    amounts.Capture(Flow(20 * 1024 * 1024), now.AddSeconds(2), true, samplePolicy);
    samplePolicy.Drain(now.AddSeconds(2));
    Check(samplePolicy.Next() == null && amounts.HasRecentTransfer("selected", now.AddSeconds(2)) &&
        !amounts.HasRecentTransfer("other", now.AddSeconds(2)) && !amounts.HasRecentTransfer("selected", now.AddSeconds(27)),
        "real flow suppresses redundant health probe only on current node, unchanged counters not billed twice");
    amounts.Capture(Flow(33 * 1024 * 1024, 443), now.AddSeconds(3), true, samplePolicy);
    samplePolicy.Drain(now.AddSeconds(3));
    Check(samplePolicy.Next() is { Tool: "transfer.exe", Host: "8.8.8.8", Port: 443 }, "live connection deltas trigger a check");
    using (var health = new TrafficAudit(Path.Combine(dir, "health")))
    {
        health.Capture(Flow(0), now, false);
        health.Capture(Flow(100000), now.AddSeconds(1), false);
        Check(health.HasRecentTransfer("selected", now.AddSeconds(2)), "proxy modes can use recent transfer evidence");
        health.Capture(Flow(200000), now.AddMinutes(1), false);
        Check(!health.HasRecentTransfer("selected", now.AddMinutes(1)), "a long sampling gap does not prove recent activity");
        health.Flush();
        Check(!Directory.Exists(Path.Combine(dir, "health")), "other proxy modes never write traffic statistics");
    }
    var failures = new NodeFailureTracker(dir);
    const string source = "https://example.invalid/test";
    failures.Bind(source);
    failures.Observe("a", false);
    failures.Observe("a", false);
    Check(failures.TryBegin(now), "confirmed failure requests refresh");
    failures.Finish(false);
    var restarted = new NodeFailureTracker(dir);
    restarted.Bind(source);
    Check(restarted.Pending && !restarted.TryBegin(now.AddMinutes(2)) && restarted.TryBegin(now.AddMinutes(31)),
        "failed request retries after cooldown through restart");
    restarted.Observe("b", false);
    restarted.Observe("b", false);
    restarted.Finish(true);
    Check(restarted.Pending && restarted.TryBegin(instant.AddMinutes(2)), "another failure during refresh stays pending");
    restarted.Finish(true);
    Check(!restarted.Pending, "successful request clears only its own batch");

    restarted.Observe("c", false);
    restarted.Observe("c", false);
    Check(restarted.TryBegin(instant.AddHours(1)), "start another failure batch");
    restarted.Observe("c", true);
    restarted.Observe("c", false);
    restarted.Observe("c", false);
    restarted.Finish(true);
    Check(restarted.Pending, "a second failure of a recovered node survives an older refresh");

    var adaptive = new AdaptiveDirect(new(), dir);
    const int mib = 1024 * 1024;
    const string host = "8.8.8.8";
    void Feed(int size, string tool = "test.exe", string target = host, string rule = "Match", int port = 443) =>
        adaptive.Observe(target, tool, port, rule, "", (long)size * mib);
    Feed(50, target:"10.0.0.7");
    Feed(90, target:"github.com");
    Feed(90, rule:"IPCIDR");
    Feed(90, port:8080);
    Feed(90, tool:"bad,rule.exe");
    Feed(16);
    Feed(16, "other.exe");
    adaptive.Drain(now);
    Check(adaptive.Next() == null, "ignore LAN, explicit routes, unsupported ports, unrelated tools");
    Feed(16);
    adaptive.Drain(now.AddMinutes(11));
    Check(adaptive.Next() == null, "old bytes expire");
    Feed(16);
    adaptive.Drain(now.AddMinutes(12));
    var key = adaptive.Next()!.Value;
    adaptive.Complete(key, true, instant);
    Check(adaptive.Rules(instant) is ["AND,((NETWORK,TCP),(DST-PORT,443),(IP-CIDR,8.8.8.8/32,no-resolve),(PROCESS-NAME,test.exe))"],
        "traffic threshold scopes verified rules to executable, port and exact IP");
    Check(adaptive.Rules(instant.AddMinutes(31)).Length == 0, "temporary rule expires");
    var routing = new RoutingLog(dir);
    routing.Capture("warning", "[TCP] dial DIRECT (match RuleSet/verified-direct) 127.0.0.1:123(test.exe) --> 8.8.8.8:443 error: timeout", "ikerRule", adaptive:adaptive);
    Feed(80);
    adaptive.Drain(instant.AddMinutes(1));
    Check(adaptive.Rules(instant.AddMinutes(1)).Length == 0 && adaptive.Next() == null, "dial failure restores previous route and cools down");
    routing.Capture("info", "[TCP] 127.0.0.1:111(SomeSoftwareUpdater.exe) --> static.vendor.org:443 match Match using Tunnel[x]", "ikerRule", adaptive:adaptive);
    adaptive.Drain(instant);
    Check(adaptive.Next() is { Tool: "somesoftwareupdater.exe" }, "vendor-independent update detection from short connections");
    adaptive.Complete(adaptive.Next()!.Value, false, instant);
    Check(adaptive.Rules(instant).Length == 0, "failed direct check never publishes");
    adaptive.Observe("update.vendor.org", "editor.exe", 443, "GeoSite", "geolocation-!cn", 32);
    adaptive.Drain(instant);
    Check(adaptive.Next() is { Host: "update.vendor.org" }, "update domain on regular app");
    adaptive.Complete(adaptive.Next()!.Value, true, instant);
    var monitor = new WebConnectionMonitor(dir);
    var link = new WebConnectionMonitor.Connection(Guid.NewGuid(),
        new("tcp", "update.vendor.org", JsonSerializer.SerializeToElement("443")), 100, 0, ["DIRECT"], "RuleSet", AdaptiveDirect.Name);
    monitor.Observe([link], 0, "ikerRule", adaptive);
    monitor.Observe([link], System.Diagnostics.Stopwatch.Frequency * 13, "ikerRule", adaptive);
    adaptive.Drain(instant.AddSeconds(13));
    Check(adaptive.Rules(instant.AddSeconds(13)).Length == 0, "no initial response revokes direct route");
    var shared = new AdaptiveDirect(new(), dir);
    foreach (string tool in new[] { "first.exe", "second.exe" })
    {
        shared.Observe(host, tool, 443, "Match", null, 50L * mib);
        shared.Drain(instant);
        shared.Complete(shared.Next()!.Value, true, instant);
    }
    routing.Capture("warning", "[TCP] dial DIRECT (match RuleSet/verified-direct) 127.0.0.1:111(First.EXE) --> 8.8.8.8:443 error: timeout",
        "ikerRule", adaptive:shared);
    shared.Drain(instant);
    Check(shared.Rules(instant).SequenceEqual([new AdaptiveDirect.Key(host,"second.exe",443).ToRule()]),
        "failure on one executable does not revoke a second executable on the same endpoint");
    var stalled = link with { Id = Guid.NewGuid(), Metadata = new("tcp", "", JsonSerializer.SerializeToElement(443),
        host, ProcessPath: @"C:\Apps\First.exe") };
    monitor.Observe([stalled], 0, "ikerRule", shared);
    monitor.Observe([stalled], System.Diagnostics.Stopwatch.Frequency * 13, "ikerRule", shared);
    shared.Drain(instant.AddSeconds(13));
    Check(shared.Rules(instant.AddSeconds(13)).Length == 1, "a late stall from an old connection respects the executable");
    var settingsFile = Path.Combine(dir, "adaptive-direct.json");
    Check(DirectSettings.Load(settingsFile) == new DirectSettings(), "absent settings use defaults");
    File.WriteAllText(settingsFile, """{"enabled":false}""");
    Check(!DirectSettings.Load(settingsFile).Enabled, "partial settings preserve explicit opt-out");
    File.WriteAllText(settingsFile, """{"enable":false}""");
    Check(!DirectSettings.Load(settingsFile).Enabled, "a misspelled opt-out cannot silently enable direct requests");
    File.WriteAllText(settingsFile, """{"thresholdMiB":0}""");
    Check(!DirectSettings.Load(settingsFile).Enabled, "invalid direct thresholds disable probing");
    var blocked = new AdaptiveDirect(new(Enabled:false), dir);
    blocked.Observe("update.vendor.org", "updater.exe", 443, "Match", null, 99L * mib);
    blocked.Drain(instant);
    Check(blocked.Next() is null, "disabled policy never queues direct probes");
    var separated = new AdaptiveDirect(new(), dir);
    separated.Observe(host, "tool.exe", 80, "Match", null, 16L * mib);
    separated.Observe(host, "tool.exe", 443, "Match", null, 16L * mib);
    separated.Drain(instant);
    Check(separated.Next() is null, "download thresholds are independent across ports");
    Check(!await AdaptiveDirect.Check(new("127.0.0.1", "updater.exe", 443), default), "refuse probe to local address");
}
finally { Directory.Delete(dir, true); }
