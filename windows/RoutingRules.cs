using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PersonalTunnel;

internal static class RoutingRules
{
    public static string OverridePath => Path.Combine(CoreSession.Home, "routing-overrides.txt");
    public static string SharedRulesPath => Path.Combine(CoreSession.Home, "rules", "ikerRule.yaml");
    public const int SharedRulesMaxBytes = 256 * 1024;
    static string BundledIkerRulesPath => Path.Combine(AppContext.BaseDirectory, "rules", "ikerRule.yaml");
    static readonly UTF8Encoding Utf8 = new(false, true);
    sealed record SharedRules(string Original, string[] Rules, int OverrideIndex, int ProxyFallback, int RegionalFallback);

    const string LoyalDirectory = "rulesets/loyalsoldier-cec50d048ba4";
    static readonly (string Name, string Behavior)[] LoyalProviders =
    [
        ("applications", "classical"), ("private", "domain"), ("reject", "domain"),
        ("icloud", "domain"), ("apple", "domain"), ("google", "domain"), ("proxy", "domain"),
        ("direct", "domain"), ("lancidr", "ipcidr"), ("cncidr", "ipcidr"), ("telegramcidr", "ipcidr")
    ];

    // Keep the upstream whitelist order, including its two dashboard domains and default proxy action.
    static readonly string[] LoyalRules =
    [
        "RULE-SET,applications,DIRECT", "DOMAIN,clash.razord.top,DIRECT", "DOMAIN,yacd.haishan.me,DIRECT",
        "RULE-SET,private,DIRECT", "RULE-SET,reject,REJECT", "RULE-SET,icloud,DIRECT",
        "RULE-SET,apple,DIRECT", "RULE-SET,google,Tunnel", "RULE-SET,proxy,Tunnel",
        "RULE-SET,direct,DIRECT", "RULE-SET,lancidr,DIRECT", "RULE-SET,cncidr,DIRECT",
        "RULE-SET,telegramcidr,Tunnel", "GEOIP,LAN,DIRECT", "GEOIP,CN,DIRECT",
        "MATCH,Tunnel", "MATCH,REJECT"
    ];
    static readonly (string Mode, string[] Rules)[] SwitchableBlocks =
    [
        ("global", ["MATCH,Tunnel", "MATCH,REJECT"]),
        ("direct", ["MATCH,DIRECT"]),
        ("rules", LoyalRules)
    ];

    public static bool IsKnownMode(string? mode) => mode is "ikerRule" or "rules" or "global" or "direct";

    public static void Apply(Dictionary<string, object> config, string? overrideFile = null,
        string routingMode = "ikerRule", byte[]? sharedRules = null)
    {
        SetGeoSettings(config);
        config["rules"] = routingMode switch
        {
            "ikerRule" => IkerRules(overrideFile, sharedRules),
            "rules" => LoyalRules,
            "global" or "direct" => SwitchableBlocks.First(block => block.Mode == routingMode).Rules,
            _ => throw new TunnelException("不支持的路由策略。")
        };
        if (routingMode == "rules") AddLoyalProviders(config);
        if (routingMode == "ikerRule")
        {
            var providers = new Dictionary<string, object>();
            DeliveryCache.Provider.Register(providers);
            AdaptiveDirect.Provider.Register(providers);
            config["rule-providers"] = providers;
        }
    }

    // Gate 0 starts enabled. The controller applies the switches before removing the gate.
    // Flat rules preserve the actual matched rule and payload in Mihomo's connection logs.
    public static string[] ApplySwitchable(Dictionary<string, object> config, string? overrideFile = null)
    {
        SetGeoSettings(config);
        var ikerRules = IkerRules(overrideFile);
        var providers = AddLoyalProviders(config);
        DeliveryCache.Provider.Register(providers, reset: true);
        AdaptiveDirect.Provider.Register(providers, reset: true);
        config["rules"] = (string[])["MATCH,REJECT", .. SwitchableBlocks.SelectMany(block => block.Rules), .. ikerRules];
        return ikerRules;
    }

    public static IEnumerable<string> SourceFiles => LoyalProviders.Select(provider => provider.Name + ".txt");

    public static IEnumerable<string> ReadForDisplay(string mode, string source, string[]? loadedIkerRules)
    {
        if (source == "rules")
        {
            return mode switch
            {
                "ikerRule" => loadedIkerRules ?? IkerRules(null),
                "rules" or "global" or "direct" => SwitchableBlocks.First(block => block.Mode == mode).Rules,
                _ => throw new TunnelException("无法读取此路由策略。")
            };
        }
        if (source is "deliveryCache" or "adaptiveDirect")
        {
            if (loadedIkerRules is null || mode != "ikerRule") return [];
            return (source == "deliveryCache" ? DeliveryCache.Provider : AdaptiveDirect.Provider).Applied;
        }
        if (source == "loyalRules") return LoyalRules;
        if (source == "ikerConfig") return LoadSharedRules().Original.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        if (source == "overrides") return File.Exists(OverridePath) ? File.ReadLines(OverridePath) : [];
        if (!SourceFiles.Contains(source)) throw new TunnelException("无法识别规则来源。");
        var installed = Path.Combine(CoreSession.Home, LoyalDirectory, source);
        return File.Exists(installed) ? File.ReadLines(installed) : ReadBundledRules(source);
    }

    static IEnumerable<string> ReadBundledRules(string source)
    {
        var archive = Path.Combine(AppContext.BaseDirectory, "Assets", "Rules", "loyalsoldier.zip");
        using var zip = ZipFile.OpenRead(archive);
        var entry = zip.GetEntry(source) ?? throw new TunnelException("内置规则包缺少所选文件。");
        using var reader = new StreamReader(entry.Open());
        while (reader.ReadLine() is { } line) yield return line;
    }

    public static Dictionary<int, bool> SwitchDisabled(string routingMode)
    {
        if (!IsKnownMode(routingMode)) throw new TunnelException("不支持的路由策略。");
        var disabled = new Dictionary<int, bool>();
        int index = 1;
        foreach (var block in SwitchableBlocks)
            foreach (var _ in block.Rules)
                disabled.Add(index++, block.Mode != routingMode);
        return disabled;
    }

    internal static string[] IkerRules(string? overrideFile, byte[]? data = null)
    {
        var shared = data is null ? LoadSharedRules() : ParseSharedRules(data);
        // Explicit proxy and reject rules take priority over temporary, verified direct paths.
        var rules = shared.Rules.ToList();
        // Bare-IP cache entries belong immediately before the final proxy fallback.
        // Preserve every earlier explicit domain, network and local exception.
        rules.Insert(shared.ProxyFallback, DeliveryCache.Rule);
        rules.Insert(shared.RegionalFallback, AdaptiveDirect.Rule);
        rules.InsertRange(shared.OverrideIndex, ReadOverrides(overrideFile));
        return rules.ToArray();
    }

    public static int ValidateSharedRules(byte[] data) => ParseSharedRules(data).Rules.Length;

    public static int InstallSharedRules(byte[] data)
    {
        int count = ValidateSharedRules(data);
        string path = SharedRulesPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
        return count;
    }

    static SharedRules LoadSharedRules()
    {
        if (File.Exists(SharedRulesPath))
        {
            try { return ParseSharedRules(ReadSharedRulesFile(SharedRulesPath)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TunnelException) { }
        }
        try { return ParseSharedRules(ReadSharedRulesFile(BundledIkerRulesPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TunnelException("无法读取随应用提供的 ikerRule.yaml，请检查发行目录。");
        }
    }

    static byte[] ReadSharedRulesFile(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > SharedRulesMaxBytes) throw new TunnelException("ikerRule.yaml 不能超过 256 KiB。");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    static SharedRules ParseSharedRules(byte[] data)
    {
        if (data.Length > SharedRulesMaxBytes) throw new TunnelException("ikerRule.yaml 不能超过 256 KiB。");
        string original;
        try { original = Utf8.GetString(data).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw new TunnelException("ikerRule.yaml 必须使用 UTF-8 编码。"); }

        using var reader = new StringReader(original);
        var rules = new List<string>();
        int number = 0;
        int overrideIndex = -1;
        bool header = false;
        int? regionalFallback = null;
        int proxyFallback = -1;
        bool rejectFallback = false;
        while (reader.ReadLine() is { } raw)
        {
            number++;
            var line = raw.TrimEnd();
            if (line == "  # personal-overrides")
            {
                if (!header || overrideIndex >= 0 || proxyFallback >= 0) throw InvalidShared(number);
                overrideIndex = rules.Count;
                continue;
            }
            if (line.Length == 0 || line.TrimStart().StartsWith('#')) continue;
            if (!header && line == "rules:")
            {
                header = true;
                continue;
            }
            if (!header || !line.StartsWith("  - '", StringComparison.Ordinal) || !line.EndsWith('\''))
                throw InvalidShared(number);
            var value = line[5..^1];
            if (value.Length == 0 || value.Contains('\'') || value.Any(char.IsControl)) throw InvalidShared(number);
            var fields = value.Split(',');
            if (fields.Any(field => field.Length == 0 || field != field.Trim())) throw InvalidShared(number);
            if (value == "MATCH,PROXY" && overrideIndex >= 0 && proxyFallback < 0)
            {
                proxyFallback = rules.Count;
                rules.Add($"MATCH,{CoreSession.Group}");
            }
            else if (value == "MATCH,REJECT" && proxyFallback >= 0 && !rejectFallback)
            {
                rejectFallback = true;
                rules.Add(value);
            }
            else if (proxyFallback < 0 && IsSharedRule(fields))
            {
                if (overrideIndex >= 0 && fields is ["GEOSITE", AdaptiveDirect.RegionalGroup, "PROXY"])
                    regionalFallback ??= rules.Count;
                if (fields[2] == "PROXY") fields[2] = CoreSession.Group;
                rules.Add(string.Join(',', fields));
            }
            else throw InvalidShared(number);
        }
        if (!rejectFallback) throw new TunnelException("ikerRule.yaml 缺少本机例外位置或末尾的代理和拒绝规则。");
        return new(original, rules.ToArray(), overrideIndex, proxyFallback, regionalFallback ?? proxyFallback);
    }

    static bool IsSharedRule(string[] fields)
    {
        if (fields.Length is < 3 or > 4 || fields[2] is not ("DIRECT" or "PROXY" or "REJECT"))
            return false;
        string kind = fields[0], target = fields[1];
        if (fields.Length == 4 && (fields[3] != "no-resolve" || kind is not ("GEOIP" or "IP-CIDR" or "IP-CIDR6")))
            return false;
        return kind switch
        {
            "DOMAIN" or "DOMAIN-SUFFIX" => target.Length <= 253 && Uri.CheckHostName(target) == UriHostNameType.Dns &&
                target.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'),
            "DOMAIN-KEYWORD" => target.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'),
            "DOMAIN-REGEX" => target.Length <= 512,
            "GEOIP" or "GEOSITE" => target.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '!' or '@'),
            "IP-CIDR" or "IP-CIDR6" => IPNetwork.TryParse(target, out var network) && network.PrefixLength > 0 &&
                network.BaseAddress.AddressFamily == (kind == "IP-CIDR" ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6),
            _ => false
        };
    }

    static TunnelException InvalidShared(int line) => new($"ikerRule.yaml 第 {line} 行格式无效。");

    static void SetGeoSettings(Dictionary<string, object> config)
    {
        const string geoBase = "https://testingcf.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/";
        config["geodata-mode"] = true;
        config["geox-url"] = new Dictionary<string, string>
        {
            ["geoip"] = geoBase + "geoip.dat", ["geosite"] = geoBase + "geosite.dat"
        };
    }

    static Dictionary<string, object> AddLoyalProviders(Dictionary<string, object> config)
    {
        var root = Path.Combine(CoreSession.Home, LoyalDirectory);
        var archive = Path.Combine(AppContext.BaseDirectory, "Assets", "Rules", "loyalsoldier.zip");
        if (!File.Exists(archive)) throw new TunnelException("缺少内置规则包，请从完整的发行目录启动。");
        Directory.CreateDirectory(root);
        using var zip = ZipFile.OpenRead(archive);
        var providers = new Dictionary<string, object>();
        foreach (var (name, behavior) in LoyalProviders)
        {
            string file = name + ".txt";
            var entry = zip.GetEntry(file) ?? throw new TunnelException("内置规则包不完整。");
            var target = new FileInfo(Path.Combine(root, file));
            if (!target.Exists || target.Length != entry.Length)
            {
                string temp = target.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    entry.ExtractToFile(temp);
                    File.Move(temp, target.FullName, overwrite: true);
                }
                finally { File.Delete(temp); }
            }
            providers.Add(name, new { type = "file", behavior, format = "yaml", path = $"{LoyalDirectory}/{file}" });
        }
        config["rule-providers"] = providers;
        return providers;
    }

    public static string[] ReadOverrides(string? path = null)
    {
        if (path is null && !File.Exists(OverridePath)) return [];
        var file = new FileInfo(path ?? OverridePath);
        if (file.Length > 64 * 1024) throw new TunnelException("分流例外文件不能超过 64 KB。");

        var rules = new List<string>();
        int number = 0;
        foreach (var raw in File.ReadLines(file.FullName))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var fields = line.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length != 3 || fields[2] is not ("DIRECT" or "PROXY"))
                throw Invalid(number);

            var kind = fields[0];
            var target = fields[1].ToLowerInvariant();
            var route = fields[2] == "PROXY" ? CoreSession.Group : "DIRECT";
            if (kind is "DOMAIN" or "DOMAIN-SUFFIX")
            {
                if (target.Length > 253 || !target.Contains('.') || Uri.CheckHostName(target) != UriHostNameType.Dns ||
                    target.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
                    throw Invalid(number);
                rules.Add($"{kind},{target},{route}");
                continue;
            }

            if (!IPNetwork.TryParse(target, out var network) || network.PrefixLength == 0 ||
                (kind == "IP-CIDR" && network.BaseAddress.AddressFamily != AddressFamily.InterNetwork) ||
                (kind == "IP-CIDR6" && network.BaseAddress.AddressFamily != AddressFamily.InterNetworkV6) ||
                kind is not ("IP-CIDR" or "IP-CIDR6"))
                throw Invalid(number);
            rules.Add($"{kind},{network},{route},no-resolve");
        }
        return rules.ToArray();
    }

    static TunnelException Invalid(int line) => new($"分流例外文件第 {line} 行格式无效。");

    public static void InstallGeoData()
    {
        foreach (var name in new[] { "GeoIP.dat", "GeoSite.dat" })
        {
            var source = Path.Combine(AppContext.BaseDirectory, name);
            var target = Path.Combine(CoreSession.Home, name);
            if (File.Exists(source) && !File.Exists(target)) File.Copy(source, target);
        }
    }
}
