# 私用隧道 0.3.0

Windows 和 Android 共用 Mihomo v1.19.34 内核。两端支持 ClashMeta HTTPS 订阅或本地 YAML、手动更新、自动选节点、手动切换和节点延迟测试。

## 开始使用

1. 在「站点识别码或订阅链接」输入 `youtu`，继续并在悠兔官网窗口登录。Windows 版会在官网首页生成订阅时自动接收并校验节点。也可以在官网「订阅与导入」中选择电脑软件，点 ClashMeta 的「一键导入」。Android 使用官网的「一键导入」。
2. 也可粘贴面板提供的 ClashMeta HTTPS 订阅链接，或者通过「导入 YAML」打开本地配置。工具读取 YAML 中的 `proxies` 节点，使用内置分流规则。
3. 导入后连接，再选择「自动选择」或指定节点。

### Windows x64

把 ZIP 解压到普通用户目录，运行 `Windows/PersonalTunnel.exe`。程序需要 Microsoft .NET 10 Desktop Runtime (x64)。官网登录窗口需要 Microsoft Edge WebView2 Runtime。

默认使用 Windows 系统代理，覆盖遵循系统代理的应用。需要接管系统流量时，断开连接，选择 TUN 并按 Windows 提示授权。关闭主窗口会收起界面并保留连接。单击任务栏上的小梯子状态卡可重新打开窗口；右键选择「断开并退出」可结束程序。上次异常退出后，重新打开会尝试恢复原来的 Windows 代理设置。

任务栏状态卡显示实际节点名、最近一次节点测速的延迟（ms）与下载带宽（Mbps），右侧显示 Mihomo 当前处理的下载和上传速率（B/s、KB/s 或 MB/s）。无读数时显示「—」。自动模式与手选节点均会测速。卡片优先放在 AI 用量小工具旁的任务栏空位，可在右键菜单中调整位置。连接中也能导入或更新订阅，校验成功后保存，下次连接时使用新配置。

连接首页可查看本期剩余流量，管理订阅页另列出来源、节点数和配置更新时间。在线订阅根据服务商提供的订阅头和配置提示读取用量、流量重置和到期日；后台约每 30 分钟刷新，也可手动刷新。在线地址加密保存。流量用 GiB 显示（1 GiB = 1,073,741,824 字节）。付费周期与流量周期可按订阅单独标注。

#### Windows 命令行

将 `PersonalTunnel.Cli.exe` 与 `PersonalTunnel.exe` 放在同一个目录。在终端执行下列命令即可使用。CLI 会连接现有客户端，或在后台启动客户端。关闭终端后，已连接的隧道可以继续运行。

```powershell
.\PersonalTunnel.Cli.exe login youtu
.\PersonalTunnel.Cli.exe status
.\PersonalTunnel.Cli.exe import --yaml .\profile.yaml
.\PersonalTunnel.Cli.exe update
.\PersonalTunnel.Cli.exe refresh-quota
.\PersonalTunnel.Cli.exe subscription-period year month
.\PersonalTunnel.Cli.exe routing-mode ikerRule
.\PersonalTunnel.Cli.exe connect
.\PersonalTunnel.Cli.exe nodes
.\PersonalTunnel.Cli.exe select Automatic
.\PersonalTunnel.Cli.exe delay
.\PersonalTunnel.Cli.exe latency start
.\PersonalTunnel.Cli.exe latency status
.\PersonalTunnel.Cli.exe show latency
.\PersonalTunnel.Cli.exe show rules
.\PersonalTunnel.Cli.exe rules list
.\PersonalTunnel.Cli.exe disconnect
```

在主窗口点「节点测速」可查看本轮进度和最近完成的结果。自动选择时按本机选区测试，手动选节点时可比较整个订阅。先测所有候选节点的 HTTPS 延迟。对可连通节点按延迟排名，取前 30%（向上取整），加上开测时可达的当前节点，逐个测下载速度，每个最多下载 512 KiB。结果表可按延迟或下载速度排序，并区分未入围、失败和超时。关闭窗口或重新打开程序后仍可查看最近一次完整手测。同一在线订阅更新后保留历史，本地 YAML 的历史按文件内容匹配。命令行使用 `latency start` 启动、`latency status` 查看、`latency cancel` 停止。

`login youtu` 打开网页登录窗口，导入后即可用 CLI 连接。可以通过 `import --url-stdin` 从标准输入传入已获取的 HTTPS 订阅地址。操作结果以 JSON 返回。退出码 0 为成功、1 为操作失败、2 为参数错误、3 为通信失败。用 `show` 打开窗口，用 `shutdown` 断开并退出客户端。使用 TUN 时，先退出当前实例，再在管理员终端执行 `connect --tun`，后续 CLI 命令也从该权限级别运行。

#### Windows 分流和自动选节点

系统代理和 TUN 是接入方式。已有连接可以保留，切换以下策略后新流量采用新的分流规则。CLI 用 `routing-mode` 查看当前策略，后接对应参数即可切换。

| 分流策略 | CLI 参数 | 行为 |
| --- | --- | --- |
| ikerRule（默认） | `ikerRule` | 局域网、中国大陆域名与 IP 直连。常见国外站点及国外 IP 走节点，可应用本机例外。 |
| 规则 | `rules` | 采用 Loyalsoldier 的白名单模板，按其应用、域名与 IP 表分流和拦截，未命中的流量走节点。规则集随 Windows 版提供，可离线加载。 |
| 全局代理 | `global` | 进入隧道的连接都走当前节点。 |
| 直连 | `direct` | 进入隧道的连接由本机直接访问，实时上下行仍可查看。 |

开源模板和数据版本记录在 [规则来源与许可](windows/Assets/Rules/SOURCE.md)。地区判断使用 Mihomo 的 GeoSite 和 GeoIP 数据。

在「路由策略」旁点「查看规则」可按实际匹配顺序阅读规则，查看本机例外文本或查找内置开源规则集的具体条目。连接期间，ikerRule 的生效规则取自当前内核启动时使用的配置。

本机例外文件为 `%LOCALAPPDATA%\PersonalTunnel\routing-overrides.txt`。每行可写 `DOMAIN`、`DOMAIN-SUFFIX`、`IP-CIDR` 或 `IP-CIDR6`，后接目标和 `DIRECT` 或 `PROXY`。以 `#` 开头的行是注释。用 `rules check --file <路径>` 校验候选文件，例外在下次连接时生效。路由日志在同一目录的 `logs` 下，按日生成 JSONL，记录目标域名或 IP、命中规则、出口和连接结果。日志去除 URL 路径和查询参数，保留 14 天，每天约 8 MB 上限。

自动选区保存在本机。`auto-region any`（默认）允许全部地区，`auto-region japan` 仅限日本，`auto-region us` 仅限美国。地区按订阅中的节点名称识别。无匹配节点或连续探测后确认本区节点不可用时，隧道保持连接，需要代理的请求会被拦截。在线切换自动选区时会暂停代理约 5 秒并关闭旧代理连接，分流规则指定的直连继续使用。手动选择可使用其他地区的节点。

自动模式正常每 30 分钟测量所选范围内所有节点的延迟。在延迟成功的节点中，取延迟最低的前 30%（向上取整，同延迟按节点名排序）测下载速度。若当前实际节点可达，也测一次。同一节点每轮最多下载 512 KiB，例如 8 个节点可达时测最快的 3 个，当前节点在这 3 个之外时共测 4 个。用 `status` 查看实际选中的节点和最近的样本。

当前节点表现接近领先者时继续使用。常规切换要求同一候选连续三轮领先，且距上次切换至少 90 分钟。若当前节点的延迟至少是另一个节点的 1.8 倍且高出至少 100 ms，同时下载速度至多是它的一半且低至少 1 Mbps，自动模式会在 3 分钟后复测。复测时当前节点仍明显落后，就切到当轮满足这两个条件的节点。手动测速也能触发这次自动复测。连续两次探测不到当前节点时沿用故障切换。

首页和节点测速页显示距下次自动测速的时间。测速页的「自动测速」显示当前连接最近一轮的延迟与带宽样本。使用在线订阅时，发现节点无法连通会复测；确认新的失效节点后会合并发起订阅更新，正在使用的连接继续运行，下次连接载入新配置。持续失效的同一节点只触发一次，恢复后再次失效可重新触发。多批故障更新至少间隔 30 分钟。自动更新结果记录在本机日志目录的 `subscription-updates-YYYY-MM.log`。

### Android ARM64

在 Android 9 或更新版本的 ARM64 手机安装 `Android/PersonalTunnel.apk`。点「连接 VPN」，接受 Android 的 VPN 权限提示。通知里可以断开。Android 当前的分流规则是局域网地址直连，其余走选中的代理。

## 配置与验证

订阅地址在本机由 Windows DPAPI 或 Android Keystore 加密保存，后续可直接更新。登录表单由悠兔官网提供，私用隧道接收官网交出的订阅链接。节点 YAML 保存在应用数据目录。测速目标为 `www.gstatic.com`。

Windows 工程已通过编译，Android APK 已编译并签名。Windows 官方登录窗口的自动导入、关闭取消和一键导入回调已在真实 WebView2 上用合成页面验证。

## 源码构建

发行包内的源码位于 `Source`。从 Git 仓库构建时，在仓库根目录运行下方命令。需要 .NET 10 SDK。把官方内核放到发布目录并命名为 `mihomo.exe`。可在发布目录预置 MetaCubeX 的 `GeoIP.dat` 和 `GeoSite.dat`，供首次连接时复制到应用数据目录。

```powershell
dotnet publish .\windows\PersonalTunnel.csproj -c Release -r win-x64 --self-contained true -o .\out\windows
dotnet publish .\windows\cli\PersonalTunnel.Cli.csproj -c Release -r win-x64 --self-contained true -o .\out\windows
```

Android 使用 JDK 17 或更新版本、Android SDK Platform 34、Build Tools 34.0.0、D8 8.4.22，以及下面链接的 JNA 5.18.1 AAR 和 Mihomo ARM64。日常自用可用脚本生成的本地调试签名。后续更新需要保留同一个密钥。

```powershell
.\android\build.ps1 -JnaAar .\jna-5.18.1.aar -MihomoArm64 .\mihomo-android-arm64-v8-v1.19.34.gz
```

## 上游项目

- 悠兔文档中心推荐的第三方客户端是 [Clash Party](https://github.com/mihomo-party-org/clash-party) 和 [Clash Meta for Android](https://github.com/MetaCubeX/ClashMetaForAndroid)。
- 内核取自 [Mihomo v1.19.34 发布页](https://github.com/MetaCubeX/mihomo/releases/tag/v1.19.34)，对应 [Mihomo 源码](https://github.com/MetaCubeX/mihomo/tree/v1.19.34) 和 [GPL-3.0 许可证](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/LICENSE)。
- 地区分流数据来自 [MetaCubeX meta-rules-dat](https://github.com/MetaCubeX/meta-rules-dat)。下载测速使用 [Cloudflare Speedtest](https://github.com/cloudflare/speedtest) 的测试文件。
- Android 使用 [JNA 5.18.1](https://github.com/java-native-access/jna/tree/5.18.1) 调用本机进程 API，[Android AAR](https://repo.maven.apache.org/maven2/net/java/dev/jna/jna/5.18.1/jna-5.18.1.aar) 由 Maven Central 发布。
- [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。
