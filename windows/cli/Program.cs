using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PersonalTunnel;

const string usage = """
    PersonalTunnel.Cli <命令>

      status                         查看配置与连接状态
      login youtu                    打开悠兔官网登录页
      import --yaml <路径>           导入本地 ClashMeta YAML
      import --url-stdin             从标准输入读取一行 HTTPS 订阅 URL
      update                         更新已保存的 HTTPS 订阅
      refresh-quota                  向服务商刷新订阅余量
      subscription-period year|month month  标注当前订阅的付费周期和每月流量周期
      routing-mode [模式]             查看或设定 ikerRule、rules、global、direct
      connect [--proxy | --tun]      连接，默认使用 Windows 系统代理
      nodes                          列出当前连接的节点
      auto-region [any | japan | us]  查看或设置本机自动选区（全部地区、仅限日本、仅限美国）
      select <节点名称 | Automatic>  切换节点，Automatic 为自动选择
      delay                          测量当前节点延迟
      latency start|status|cancel    测试候选节点、查看逐项结果或取消本轮
      show latency                   打开节点测速结果页
      show rules                     查看路由匹配顺序、例外和内置规则集
      rules list [--overrides]       输出当前策略的有序规则或本机例外文本
      rules check [--file <路径>]    用 Mihomo 校验分流规则
      disconnect                     断开连接
      show                           打开图形界面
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
    CommandRequest? request = args switch
    {
        [var command] when command is "status" or "update" or "refresh-quota" or "routing-mode" or "nodes" or "delay" or "disconnect" or "show" or "shutdown" or "auto-region"
            => new(command),
        ["auto-region", var region] when region is "any" or "japan" or "us" => new("auto-region", region),
        ["routing-mode", var mode] when mode is "ikerRule" or "rules" or "global" or "direct" => new("routing-mode", mode),
        ["subscription-period", var billing, "month"] when billing is "year" or "month" =>
            new("subscription-period", billing + "/month"),
        ["import", "--yaml", var path] => new("import-yaml", Path.GetFullPath(path)),
        ["login", "youtu"] => new("login", "youtu"),
        ["latency", var action] when action is "start" or "status" or "cancel" => new("latency-" + action),
        ["show", "latency"] => new("show-latency"),
        ["show", "rules"] => new("show-rules"),
        ["rules", "list"] => new("list-rules", "rules"),
        ["rules", "list", "--overrides"] => new("list-rules", "overrides"),
        ["import", "--url-stdin"] when Console.IsInputRedirected => new("import-url", Console.ReadLine()),
        ["connect"] or ["connect", "--proxy"] => new("connect", "proxy"),
        ["connect", "--tun"] => new("connect", "tun"),
        ["rules", "check"] => new("check-rules"),
        ["rules", "check", "--file", var path] => new("check-rules", Path.GetFullPath(path)),
        ["select", var node] when node.Length > 0 => new("select", node),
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
            return Print(new(false, "无法连接 PersonalTunnel。请检查是否有旧版或以不同权限启动的客户端。"), 3);
    }
    var result = await CommandProtocol.Exchange(pipe, request);
    return Print(result, result.Ok ? 0 : 1);
}
catch (OperationCanceledException)
{
    return Print(new(false, "等待 PersonalTunnel 返回结果超时。请用 status 检查操作结果。"), 3);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
{
    return Print(new(false, "无法访问 PersonalTunnel。请确认 CLI 与客户端位于同一目录，并使用相同的管理员权限。"), 3);
}
catch (ArgumentException)
{
    return Print(new(false, "命令参数无效。"), 2);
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
