using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace PersonalTunnel;

// Like TunnelController, the runner and its continuations are owned by the WPF dispatcher.
internal sealed class LatencyReportRunner
{
    const int Concurrency = 4;
    string? profileId;
    CancellationTokenSource? running;
    readonly Dictionary<string, LatencyRow> latest = new(StringComparer.Ordinal);
    LatencyRow[] rows = [];
    Task draining = Task.CompletedTask;
    long lastUpdate;

    public LatencyReport? Current { get; private set; }
    LatencyReport? LastCompleted { get; set; }
    public IReadOnlyDictionary<string, LatencyRow> Latest => latest;
    public bool IsRunning => running is not null;
    public event Action? Changed;

    public void UseProfile(string? id)
    {
        if (id == profileId) return;
        Cancel();
        profileId = id;
        var saved = LatencyReportStore.Load(id);
        Current = LastCompleted = saved.Report;
        latest.Clear();
        foreach (var item in saved.Latest) Merge(item);
        rows = [];
        Changed?.Invoke();
    }

    public void RecordAutomatic(NodeMeasurement[] samples, DateTimeOffset time)
    {
        foreach (var sample in samples)
            Merge(new(sample.Name, sample.LatencyMs, sample.LatencyMs.HasValue ? "ok" : "failed", time,
                sample.DownloadMbps, sample.SpeedStatus));
        TrySave(LastCompleted);
    }

    public void RecordDelay(string node, int? delay, DateTimeOffset time)
    {
        Merge(new(node, delay, delay.HasValue ? "ok" : "failed", time));
        TrySave(LastCompleted);
        Changed?.Invoke();
    }

    void Merge(LatencyRow sample)
    {
        var current = latest.GetValueOrDefault(sample.Name) ?? new(sample.Name);
        if (sample.Status is "ok" or "failed" or "timeout" && sample.TestedAt is { } latencyTime &&
            latencyTime >= (current.TestedAt ?? DateTimeOffset.MinValue))
            current = current with { LatencyMs = sample.LatencyMs, Status = sample.Status, TestedAt = latencyTime };

        // Old reports used TestedAt for both measurements. Skipped downloads have no measurement to merge.
        if ((sample.SpeedStatus is "ok" or "failed" or "timeout" || sample.DownloadMbps.HasValue) &&
            (sample.SpeedTestedAt ?? sample.TestedAt) is { } speedTime &&
            speedTime >= (current.SpeedTestedAt ?? DateTimeOffset.MinValue))
            current = current with { DownloadMbps = sample.DownloadMbps, SpeedStatus = sample.SpeedStatus, SpeedTestedAt = speedTime };

        if (current.TestedAt.HasValue || current.SpeedTestedAt.HasValue) latest[sample.Name] = current;
    }

    bool TrySave(LatencyReport? report)
    {
        if (profileId is null) return false;
        try
        {
            LatencyReportStore.Save(profileId, report, latest.Values);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { return false; }
    }

    public void Start(string[] names, string region, Task<string?> activeAtStart, Func<string, Task<int?>> probe,
        Func<string, CancellationToken, Task<double?>> download, Func<bool> connected,
        Action<IReadOnlyList<(string Name, bool Healthy, bool ConfirmedByRetry)>>? observe = null,
        Action<NodeMeasurement[], string?>? completed = null)
    {
        var round = new CancellationTokenSource();
        running = round;
        string? knownActive = activeAtStart.IsCompletedSuccessfully ? activeAtStart.Result : null;
        rows = names.Select(name => new LatencyRow(name, SpeedStatus: "pending-ranking", ActiveAtStart: name == knownActive)).ToArray();
        Current = new(DateTimeOffset.Now, null, [.. rows], "running", Region: region);
        draining = Measure(draining, round, activeAtStart, probe, download, connected, observe, completed);
        Changed?.Invoke();
    }

    async Task Measure(Task previous, CancellationTokenSource round, Task<string?> activeAtStart, Func<string, Task<int?>> probe,
        Func<string, CancellationToken, Task<double?>> download, Func<bool> connected,
        Action<IReadOnlyList<(string Name, bool Healthy, bool ConfirmedByRetry)>>? observe,
        Action<NodeMeasurement[], string?>? completed)
    {
        try
        {
            await Task.Yield();
            await previous;
            string? active = await activeAtStart;
            if (running != round) return;
            int activeIndex = Array.FindIndex(rows, row => row.Name == active);
            if (activeIndex >= 0) rows[activeIndex] = rows[activeIndex] with { ActiveAtStart = true };
            int next = 0;
            async Task Worker()
            {
                while (running == round && next < rows.Length)
                {
                    if (!connected()) { Cancel("连接已断开，测速已取消。"); return; }
                    int index = next++;
                    var row = rows[index];
                    rows[index] = row with { Status = "testing" };
                    Publish();
                    // The core finishes an accepted probe even after a client cancellation.
                    // Drain at most four outstanding requests before starting another round.
                    var (ms, status) = await Check(row.Name, probe);
                    if (observe is not null && ms is null && running == round && connected())
                        (ms, status) = await Check(row.Name, probe);
                    if (running != round) return;
                    rows[index] = row with { LatencyMs = ms, Status = status, TestedAt = DateTimeOffset.Now,
                        SpeedStatus = ms.HasValue ? "pending-ranking" : "skipped" };
                    Merge(rows[index]);
                    Publish();
                }
            }

            var workers = Enumerable.Range(0, Math.Min(Concurrency, rows.Length)).Select(_ => Worker()).ToArray();
            Publish(force: true);
            await Task.WhenAll(workers);
            if (running != round) return;
            await MeasureDownloads(round, active, download, connected);
            if (running != round) return;
            if (!connected()) { Cancel("连接已断开，测速已取消。"); return; }
            var complete = Current! with { FinishedAt = DateTimeOffset.Now, Rows = [.. rows], Status = "completed" };
            if (!TrySave(complete)) complete = complete with { Notice = "测速已完成，但无法保存到本机。" };
            Current = LastCompleted = complete;
            running = null;
            Changed?.Invoke();
            observe?.Invoke(complete.Rows.Select(row => (row.Name, row.Status == "ok", row.Status != "ok")).ToArray());
            completed?.Invoke(complete.Rows.Select(row => new NodeMeasurement(row.Name, row.LatencyMs, row.DownloadMbps, row.SpeedStatus)).ToArray(), active);
        }
        catch (Exception)
        {
            if (running == round) Finish("failed", "本轮测速中断，请重新测试。");
        }
        finally { round.Dispose(); }
    }

    async Task MeasureDownloads(CancellationTokenSource round, string? active, Func<string, CancellationToken, Task<double?>> download,
        Func<bool> connected)
    {
        var reachable = rows.Where(row => row.LatencyMs.HasValue)
            .Select(row => (row.Name, row.LatencyMs!.Value));
        var selected = NodeOptimizer.SpeedCandidates(reachable, active);
        var indices = rows.Select((row, index) => (row.Name, index)).ToDictionary(item => item.Name, item => item.index);
        foreach (var row in rows)
            if (row.LatencyMs.HasValue) rows[indices[row.Name]] = row with { SpeedStatus = "not-ranked" };
        foreach (var name in selected)
        {
            int index = indices[name];
            rows[index] = rows[index] with { SpeedStatus = "queued" };
        }

        // All samples share one dedicated selector and listener. Finish each download
        // before selecting the next node so its body always belongs to the named node.
        foreach (var name in selected)
        {
            if (running != round) return;
            int index = indices[name];
            var row = rows[index];
            if (!connected()) { Cancel("连接已断开，测速已取消。"); return; }
            rows[index] = row with { SpeedStatus = "testing" };
            Publish(force: true);
            double? mbps = null;
            string status;
            try
            {
                mbps = await download(row.Name, round.Token);
                status = mbps > 0 ? "ok" : "failed";
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { status = "timeout"; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException) { status = "failed"; }
            if (running != round) return;
            rows[index] = row with { DownloadMbps = mbps > 0 ? mbps : null, SpeedStatus = status,
                SpeedTestedAt = DateTimeOffset.Now };
            Merge(rows[index]);
            Publish();
        }
    }

    static async Task<(int? Ms, string Status)> Check(string name, Func<string, Task<int?>> probe)
    {
        try
        {
            int? ms = await probe(name);
            return ms > 0 ? (ms, "ok") : (null, "failed");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return (null, "timeout"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidOperationException)
        { return (null, "failed"); }
    }

    void Publish(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - lastUpdate < 100) return;
        lastUpdate = now;
        Current = Current! with { Rows = [.. rows] };
        Changed?.Invoke();
    }

    public void Cancel(string notice = "本轮测速已取消。")
    {
        if (running is not null) Finish("cancelled", notice);
    }

    void Finish(string status, string notice)
    {
        var round = running;
        running = null;
        round?.Cancel();
        Current = Current! with { Status = status, FinishedAt = DateTimeOffset.Now, Notice = notice,
            Rows = rows.Select(row => row with {
                Status = row.Status == "testing" ? "pending" : row.Status,
                SpeedStatus = row.SpeedStatus is "pending-ranking" or "queued" or "testing" ? "skipped" : row.SpeedStatus
            }).ToArray() };
        TrySave(LastCompleted);
        Changed?.Invoke();
    }
}
