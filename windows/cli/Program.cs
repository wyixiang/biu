using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PersonalTunnel;

const string usage = """
    PersonalTunnel.Cli <命令>

      status                         查看配置与连接状态
      import --yaml <路径>           导入本地 ClashMeta YAML
      import --url-stdin             从标准输入读取一行 HTTPS 订阅 URL
      update                         更新已保存的 HTTPS 订阅
      refresh-quota                  向服务商刷新订阅余量
      subscription-period year|month month  标注当前订阅的付费周期和每月流量周期
      routing-mode [模式]             查看或设定 ikerRule、rules、global、direct
      connect [--proxy | --tun]      连接，默认使用 Windows 系统代理
      nodes                          列出当前连接的节点
      auto-region [any | japan | us]  查看或设置本机自动选区（全部地区、仅限日本、仅限美国）
      select <节点名称>              立即使用指定节点
      auto-select [on|off]           查看、开启或关闭自动选点
      delay                          测量当前节点延迟
      latency start|status|cancel    测试候选节点、查看逐项结果或取消本轮
      latency start top3|full|any|japan|us  测前 3、自动选区全量或指定地区
      show latency                   打开节点与测速面板
      show rules                     查看路由匹配顺序、例外和内置规则集
      rules list [--overrides | --iker-config | --verified]  查看生效规则、本机例外或共享配置
      rules check [--file <路径> | --config <路径>]  用 Mihomo 校验分流规则
      rules reload                    在系统代理模式下重新加载已保存的规则
      rules update --file <路径>     校验并保存 ikerRule 配置
      rules update --github           从公开的 GitHub 仓库同步 ikerRule
      rules publish --file <路径> --github-token-stdin [--expect-sha <文件 SHA>]  校验并发布 ikerRule 到 GitHub
      logs traffic [--days 1–14]     查看本机按工具和目标汇总的流量，默认 1 天（UTC）
      logs export --dir <目录> [--days 1–14]  导出最近的规则统计，默认 7 天
      logs merge --dir <目录> [--days 1–14]   合并已导出的规则统计，默认 7 天
      disconnect                     断开连接
      show                           打开图形界面
      keep-tunnel                    保留当前隧道并退出 biu
      shutdown                       断开并退出后台进程
    """;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
if (args is [] or ["--help"] or ["-h"] or ["help"])
{
    Console.WriteLine(usage);
    return 0;
}

try
{
    CommandRequest? request;
    string? publishToken = null;
    string? expectedSha = null;
    if (args is ["rules", "update", "--github"])
    {
        var download = await GitHubRuleFile.Download();
        if (download.Content is null)
            return Print(new(false, download.Error ?? "无法下载 ikerRule 配置。"), 1);
        request = new("update-iker-config-data", download.Content);
    }
    else if (args is ["rules", "publish", "--file", var configPath, "--github-token-stdin", .. var options] &&
             options is [] or ["--expect-sha", _])
    {
        if (options is ["--expect-sha", var suppliedSha])
        {
            if (!GitHubRuleFile.IsBlobSha(suppliedSha))
                return Print(new(false, "预期文件 SHA 必须是 40 位十六进制数。"), 2);
            expectedSha = suppliedSha;
        }
        publishToken = ReadGitHubToken();
        if (publishToken is null)
            return Print(new(false, "请通过标准输入传入有仓库 Contents 写入权限的 GitHub 令牌。"), 2);
        byte[]? content;
        try
        {
            await using var file = File.OpenRead(Path.GetFullPath(configPath));
            content = await GitHubRuleFile.ReadConfig(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Print(new(false, "无法读取待发布的 ikerRule 配置。"), 1);
        }
        if (content is null || content.Length == 0)
            return Print(new(false, "待发布的 ikerRule 配置为空或超过 256 KiB。"), 1);
        request = new("check-iker-config-data", Convert.ToBase64String(content));
    }
    else request = args switch
    {
        [var command] when command is "status" or "update" or "refresh-quota" or "routing-mode" or "nodes" or "delay" or "disconnect" or "show" or "keep-tunnel" or "shutdown" or "auto-region"
            => new(command),
        ["auto-region", var region] when region is "any" or "japan" or "us" => new("auto-region", region),
        ["routing-mode", var mode] when mode is "ikerRule" or "rules" or "global" or "direct" => new("routing-mode", mode),
        ["subscription-period", var billing, "month"] when billing is "year" or "month" =>
            new("subscription-period", billing + "/month"),
        ["import", "--yaml", var path] => new("import-yaml", Path.GetFullPath(path)),
        ["latency", var action] when action is "start" or "status" or "cancel" => new("latency-" + action),
        ["latency", "start", var scope] when scope is "top3" or "full" or "any" or "japan" or "us" => new("latency-start", scope),
        ["show", "latency"] => new("show-latency"),
        ["show", "rules"] => new("show-rules"),
        ["rules", "list"] => new("list-rules", "rules"),
        ["rules", "list", "--verified"] => new("list-rules", "adaptiveDirect"),
        ["rules", "list", "--overrides"] => new("list-rules", "overrides"),
        ["rules", "list", "--iker-config"] => new("list-rules", "ikerConfig"),
        ["import", "--url-stdin"] when Console.IsInputRedirected => new("import-url", Console.ReadLine()),
        ["connect"] or ["connect", "--proxy"] => new("connect", "proxy"),
        ["connect", "--tun"] => new("connect", "tun"),
        ["rules", "reload"] => new("reload-rules"),
        ["rules", "check"] => new("check-rules"),
        ["rules", "check", "--file", var path] => new("check-rules", Path.GetFullPath(path)),
        ["rules", "check", "--config", var path] => new("check-iker-config", Path.GetFullPath(path)),
        ["rules", "update", "--file", var path] => new("update-iker-config", Path.GetFullPath(path)),
        ["logs", "traffic"] => new("logs-traffic", "1"),
        ["logs", "traffic", "--days", var period] when int.TryParse(period, NumberStyles.None,
            CultureInfo.InvariantCulture, out int count) && count is >= 1 and <= 14 => new("logs-traffic", period),
        ["logs", var action, "--dir", var path] when action is "export" or "merge" =>
            LogExchange(action, path, 7),
        ["logs", var action, "--dir", var path, "--days", var number] when
            action is "export" or "merge" && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int days) &&
            days is >= 1 and <= 14 => LogExchange(action, path, days),
        ["select", var node] when node.Length > 0 => new("select", node),
        ["auto-select"] => new("auto-select"),
        ["auto-select", var mode] when mode is "on" or "off" => new("auto-select", mode),
        _ => null
    };
    if (request is null)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }
    if (request.Command == "import-url" && string.IsNullOrWhiteSpace(request.Argument))
        return Print(new(false, "标准输入中缺少 HTTPS 订阅 URL。"), 2);

    using var pipe = CommandProtocol.CreateClient();
    if (!await Connect(pipe, 400))
    {
        var app = Path.Combine(AppContext.BaseDirectory, "PersonalTunnel.exe");
        using var host = Process.Start(new ProcessStartInfo(app, "--background")
        {
            // The GUI host outlives this command. Do not let it inherit a caller's redirected stdout pipe.
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        });
        if (!await Connect(pipe, 6000))
            return Print(new(false, "无法连接 biu。请检查是否有旧版或以不同权限启动的客户端。"), 3);
    }
    var result = await CommandProtocol.Exchange(pipe, request);
    if (result.Ok && publishToken is not null && request.Argument is { } validatedContent)
        result = await GitHubRuleFile.Publish(publishToken, validatedContent, expectedSha);
    return Print(result, result.Ok ? 0 : 1);
}
catch (OperationCanceledException)
{
    return Print(new(false, "等待 biu 返回结果超时。请用 status 检查操作结果。"), 3);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
{
    return Print(new(false, "无法访问 biu。请确认 CLI 与客户端位于同一目录，并使用相同的管理员权限。"), 3);
}
catch (ArgumentException)
{
    return Print(new(false, "命令参数无效。"), 2);
}

static CommandRequest LogExchange(string action, string path, int days) => new("logs-" + action,
    JsonSerializer.Serialize(new RuleLogExchangeRequest(Path.GetFullPath(path), days), CommandProtocol.Json));

static string? ReadGitHubToken()
{
    var token = Console.IsInputRedirected ? Console.ReadLine()?.Trim() : null;
    return string.IsNullOrEmpty(token) || token.Length > 1024 || token.Any(c => c is <= ' ' or >= '\u007F')
        ? null : token;
}

static async Task<bool> Connect(NamedPipeClientStream pipe, int milliseconds)
{
    try { await pipe.ConnectAsync(milliseconds); return true; }
    catch (TimeoutException) { return false; }
}

static int Print(CommandResult result, int code)
{
    var output = code == 0 ? Console.Out : Console.Error;
    output.WriteLine(JsonSerializer.Serialize(result, CommandProtocol.Json));
    return code;
}
