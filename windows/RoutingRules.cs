using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;

namespace PersonalTunnel;

internal static class RoutingRules
{
    public static string OverridePath => Path.Combine(CoreSession.Home, "routing-overrides.txt");

    static readonly string[] LocalRules =
    [
        "DOMAIN,localhost,DIRECT", "DOMAIN-REGEX,^[a-z0-9_-]+$,DIRECT",
        "DOMAIN-SUFFIX,localhost,DIRECT", "DOMAIN-SUFFIX,local,DIRECT",
        "DOMAIN-SUFFIX,lan,DIRECT", "DOMAIN-SUFFIX,home.arpa,DIRECT",
        "IP-CIDR,127.0.0.0/8,DIRECT,no-resolve", "IP-CIDR,10.0.0.0/8,DIRECT,no-resolve",
        "IP-CIDR,172.16.0.0/12,DIRECT,no-resolve", "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve",
        "IP-CIDR,169.254.0.0/16,DIRECT,no-resolve", "IP-CIDR,100.64.0.0/10,DIRECT,no-resolve",
        "IP-CIDR,224.0.0.0/4,DIRECT,no-resolve", "IP-CIDR6,::1/128,DIRECT,no-resolve",
        "IP-CIDR6,fc00::/7,DIRECT,no-resolve", "IP-CIDR6,fe80::/10,DIRECT,no-resolve",
        "IP-CIDR6,ff00::/8,DIRECT,no-resolve"
    ];

    static readonly string[] RegionalRules =
    [
        "GEOSITE,google,Tunnel", "GEOSITE,youtube,Tunnel", "GEOSITE,github,Tunnel",
        "GEOSITE,openai,Tunnel", "GEOSITE,telegram,Tunnel", "GEOSITE,twitter,Tunnel",
        "GEOSITE,facebook,Tunnel", "GEOSITE,netflix,Tunnel",
        "DOMAIN-SUFFIX,cn,DIRECT", "GEOSITE,cn,DIRECT", "GEOSITE,geolocation-!cn,Tunnel",
        "GEOIP,private,DIRECT", "GEOIP,CN,DIRECT",
        "MATCH,Tunnel", "MATCH,REJECT"
    ];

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

    public static void Apply(Dictionary<string, object> config, string? overrideFile = null, string routingMode = "ikerRule")
    {
        SetGeoSettings(config);
        config["rules"] = routingMode switch
        {
            "ikerRule" => IkerRules(overrideFile),
            "rules" => LoyalRules,
            "global" or "direct" => SwitchableBlocks.First(block => block.Mode == routingMode).Rules,
            _ => throw new TunnelException("不支持的路由策略。")
        };
        if (routingMode == "rules") AddLoyalProviders(config);
    }

    // Gate 0 starts enabled. The controller applies the switches before removing the gate.
    // Flat rules preserve the actual matched rule and payload in Mihomo's connection logs.
    public static string[] ApplySwitchable(Dictionary<string, object> config, string? overrideFile = null)
    {
        SetGeoSettings(config);
        AddLoyalProviders(config);
        var ikerRules = IkerRules(overrideFile);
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
        if (source == "loyalRules") return LoyalRules;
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

    static string[] IkerRules(string? overrideFile) => [.. LocalRules, .. ReadOverrides(overrideFile), .. RegionalRules];

    static void SetGeoSettings(Dictionary<string, object> config)
    {
        const string geoBase = "https://testingcf.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/";
        config["geodata-mode"] = true;
        config["geox-url"] = new Dictionary<string, string>
        {
            ["geoip"] = geoBase + "geoip.dat", ["geosite"] = geoBase + "geosite.dat"
        };
    }

    static void AddLoyalProviders(Dictionary<string, object> config)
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
