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
