using System.IO;
using System.Net.Http;

namespace PersonalTunnel;

// A local file provider lets Mihomo replace just these rules without resetting selectors.
internal sealed class LocalRuleSet(string name)
{
    readonly object gate = new();
    string[] applied = [];
    public string[] Applied { get { lock (gate) return applied; } }
    string RelativePath => $"rulesets/{name}.txt";
    public string FilePath => Path.Combine(CoreSession.Home, RelativePath);

    public void Register(Dictionary<string, object> providers, bool reset = false)
    {
        lock (gate)
        {
            if (reset || !File.Exists(FilePath))
            {
                Save([]);
                applied = [];
            }
        }
        providers[name] = new { type = "file", behavior = "classical", format = "text", path = RelativePath };
    }

    void Save(string[] rules)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temp, rules);
            File.Move(temp, FilePath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public async Task Replace(HttpClient api, string[] rules, CancellationToken token)
    {
        // A cancelled monitor may finish its discovery after a reload has reset this file.
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            Save(rules);
        }
        using var response = await api.PutAsync($"providers/rules/{name}", null, token);
        response.EnsureSuccessStatusCode();
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            applied = rules;
        }
    }
}
