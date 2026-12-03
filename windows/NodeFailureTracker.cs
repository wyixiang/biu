using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PersonalTunnel;

internal enum NodeFailureObservation { None, Retest, Confirmed }

internal sealed class NodeFailureTracker
{
    enum Failure { Pending, Attempted }
    sealed record State(DateTimeOffset? LastAttempt, Dictionary<string, Failure> Nodes);

    static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);
    readonly string directory;
    readonly object gate = new();
    readonly HashSet<string> suspects = [];
    State state = new(null, []);
    string? path;
    byte[] nodeKey = [];
    bool updating;

    public NodeFailureTracker() : this(Path.Combine(CoreSession.Home, "node-failures")) { }

    internal NodeFailureTracker(string directory) => this.directory = directory;

    public void Bind(string? subscriptionUrl)
    {
        var id = Quota.SourceId(subscriptionUrl);
        var next = id is null ? null : Path.Combine(directory, id + ".json");
        lock (gate)
        {
            if (path == next) return;
            path = next;
            suspects.Clear();
            nodeKey = id is null ? [] : SHA256.HashData(Encoding.UTF8.GetBytes("node-failure:v1:" + subscriptionUrl!.Trim()));
            state = new(null, []);
            if (path is null || !File.Exists(path)) return;
            try
            {
                var saved = JsonSerializer.Deserialize<State>(File.ReadAllBytes(path));
                if (saved?.Nodes is not null) state = saved;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
    }

    public NodeFailureObservation Observe(string node, bool healthy)
    {
        lock (gate)
        {
            if (path is null || string.IsNullOrWhiteSpace(node) || node is CoreSession.Automatic or CoreSession.Blocked)
                return NodeFailureObservation.None;
            var key = Convert.ToHexString(HMACSHA256.HashData(nodeKey, Encoding.UTF8.GetBytes(node)));
            if (healthy)
            {
                suspects.Remove(key);
                if (state.Nodes.Remove(key)) Save(state);
                return NodeFailureObservation.None;
            }
            if (state.Nodes.ContainsKey(key)) return NodeFailureObservation.None;
            if (suspects.Add(key)) return NodeFailureObservation.Retest;
            suspects.Remove(key);
            state.Nodes.Add(key, Failure.Pending);
            Save(state);
            return NodeFailureObservation.Confirmed;
        }
    }

    public bool Pending
    {
        get { lock (gate) return state.Nodes.ContainsValue(Failure.Pending); }
    }

    public bool TryBegin(DateTimeOffset now, bool poolUnavailable = false)
    {
        lock (gate)
        {
            if (path is null || updating || (!poolUnavailable && !state.Nodes.ContainsValue(Failure.Pending)))
                return false;
            if (state.LastAttempt is { } last && now - last < Cooldown) return false;
            // Persist the entire batch before starting the request so a restart cannot replay it.
            var batch = new State(now, state.Nodes.ToDictionary(x => x.Key, _ => Failure.Attempted));
            if (!Save(batch)) return false;
            state = batch;
            updating = true;
            return true;
        }
    }

    public void Finish()
    {
        lock (gate) updating = false;
    }

    bool Save(State snapshot)
    {
        if (path is null) return false;
        try
        {
            Directory.CreateDirectory(directory);
            var staged = path + ".tmp";
            File.WriteAllBytes(staged, JsonSerializer.SerializeToUtf8Bytes(snapshot));
            File.Move(staged, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
