namespace PersonalTunnel;

internal enum NodeCheckKind { Top, Full, Recovery, Path }

internal sealed class NodeCheckSchedule
{
    public static readonly TimeSpan TopInterval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FullInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(1);
    public DateTimeOffset NextTop { get; private set; }
    public DateTimeOffset NextFull { get; private set; }
    public DateTimeOffset? NextRecovery { get; private set; }
    public static DateTimeOffset NextRefresh(DateTimeOffset updated, DateTimeOffset? attempted) =>
        (attempted is { } at && at > updated ? at : updated) + RefreshInterval;
    public DateTimeOffset NextCheck
    {
        get
        {
            var next = NextTop < NextFull ? NextTop : NextFull;
            return NextRecovery is { } retry && retry < next ? retry : next;
        }
    }

    public void Start(DateTimeOffset now, DateTimeOffset firstFull, DateTimeOffset? top = null, DateTimeOffset? retry = null)
    {
        NextTop = top ?? now + TopInterval;
        NextFull = firstFull;
        NextRecovery = retry;
    }

    public NodeCheckKind? Due(DateTimeOffset now)
    {
        if (now >= NextFull) return NodeCheckKind.Full;
        if (NextRecovery is { } retry && now >= retry) return NodeCheckKind.Recovery;
        return now >= NextTop ? NodeCheckKind.Top : null;
    }

    public void Complete(NodeCheckKind kind, DateTimeOffset now)
    {
        if (kind == NodeCheckKind.Full) NextFull = now + FullInterval;
        if (kind == NodeCheckKind.Top || (kind == NodeCheckKind.Full && NextTop <= now))
            NextTop = now + TopInterval;
        if (kind == NodeCheckKind.Recovery) NextRecovery = null;
    }

    public void RestartForManual(DateTimeOffset now, bool coversFullScope)
    {
        NextTop = now + TopInterval;
        if (coversFullScope) NextFull = now + FullInterval;
    }

    public void RestoreRoutineChecks(DateTimeOffset top, DateTimeOffset full)
    {
        NextTop = top;
        NextFull = full;
    }

    public void RecheckAt(DateTimeOffset when)
    {
        if (NextRecovery is null || when < NextRecovery) NextRecovery = when;
    }

    public void ClearRecovery() => NextRecovery = null;

    public void Retry(NodeCheckKind kind, DateTimeOffset when)
    {
        switch (kind)
        {
            case NodeCheckKind.Full: NextFull = when; break;
            case NodeCheckKind.Top: NextTop = when; break;
            case NodeCheckKind.Recovery: NextRecovery = when; break;
            case NodeCheckKind.Path: RecheckAt(when); break;
        }
    }
}
