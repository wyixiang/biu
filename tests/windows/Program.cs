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
    var flowId = Guid.NewGuid();
    JsonElement Flow(long bytes) => JsonSerializer.SerializeToElement(new
    {
        uploadTotal = 0, downloadTotal = bytes, connections = new[] { new {
            id = flowId, upload = 0, download = bytes, chains = new[] { "selected", "Tunnel" },
            rule = "Match", metadata = new { process = "Transfer.exe", network = "tcp", destinationIP = "8.8.8.8", destinationPort = "443" }
        } }
    });
    amounts.Capture(Flow(0), now, true);
    amounts.Capture(Flow(20 * 1024 * 1024), now.AddSeconds(1), true);
    amounts.Capture(Flow(20 * 1024 * 1024), now.AddSeconds(2), true);
    Check(amounts.HasRecentTransfer("selected", now.AddSeconds(2)) &&
        !amounts.HasRecentTransfer("other", now.AddSeconds(2)) && !amounts.HasRecentTransfer("selected", now.AddSeconds(27)),
        "real flow suppresses redundant health probe only on current node, unchanged counters not billed twice");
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
}
finally { Directory.Delete(dir, true); }
