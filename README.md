# biu

Windows 和 Android 共用 Mihomo v1.19.34 内核。两端支持 ClashMeta HTTPS 订阅或本地 YAML、手动更新、自动选节点、手动切换和节点延迟测试。

iOS 和 macOS 源码及签名构建步骤见 [Apple 客户端](apple/README.md)。

## 开始使用

1. 粘贴服务商提供的 ClashMeta HTTPS 订阅链接，或者通过「导入 YAML」打开本地配置。工具读取 YAML 中的 `proxies` 节点，使用内置分流策略。
2. 导入后连接，再选择「自动选择」或指定节点。

### Windows x64

把 ZIP 解压到普通用户目录，运行 `Windows/PersonalTunnel.exe`。程序需要 Microsoft .NET 10 Desktop Runtime (x64)。

默认使用 Windows 系统代理，覆盖遵循系统代理的应用。需要接管系统流量时，断开连接，选择 TUN 并按 Windows 提示授权。关闭主窗口会收起界面并保留连接。单击任务栏上的 biu 状态卡可重新打开窗口。右键选择「断开并退出」可结束程序。上次异常退出后，重新打开会尝试恢复原来的 Windows 代理设置。

需要在联网时更新 biu，可右键任务栏状态卡选择「保留连接并退出」，也可运行 `PersonalTunnel.Cli.exe keep-tunnel`。无界面助手会保留原来的 Mihomo 进程、节点和流量连接。启动支持此功能的新版后，biu 会先校验并接回原进程，再退出助手。TUN 模式需要以管理员身份接回。

任务栏状态卡显示实际节点名、最近一次节点测速的延迟（ms）与下载带宽（Mbps），右侧显示 Mihomo 当前处理的下载和上传速率（B/s、KB/s 或 MB/s）。无读数时显示「—」。自动模式与手选节点均会测速。卡片优先放在 AI 用量小工具旁的任务栏空位，可在右键菜单中调整位置。连接中也能导入或更新订阅，校验成功后保存，下次连接时使用新配置。

主面板集中显示连接、实时流量、分流策略和订阅余量。从「节点与测速」可以搜索、排序和查看测速结果。双击节点或选中后按 Enter 会立即切换。列表上方的「自动选点」开关控制后续自动切换。自动选点开启时，可以先双击换点，再由 biu 按计时继续评估。列表的「当前」标记显示实际使用的节点。

在面板顶部设置自动选区，再用「测前 3」或「全量测速」。两种测速按自动选区取候选。「显示全部」只扩大列表的显示范围。测前 3 会重置十分钟倒计时，全量测速会同时重置十分钟与一小时倒计时。取消测试或整轮中断会恢复原定时间。自动选区为「全部地区」时，手动全量测速最多并行测 12 个节点的延迟和 4 个节点的下载。并行下载共享本机带宽，速度用于快速比较。

管理订阅页另列出来源、节点数和配置更新时间。在线订阅根据服务商提供的订阅头和配置提示读取用量、流量重置和到期日。后台约每 30 分钟刷新余量，每 24 小时刷新一次节点列表。客户端下载并校验新版订阅后，会在下次连接时加载，当前连接继续使用现有节点。在线地址加密保存。流量用 GiB 显示（1 GiB = 1,073,741,824 字节）。付费周期与流量周期可按订阅单独标注。

#### Windows 命令行

将 `PersonalTunnel.Cli.exe` 与 `PersonalTunnel.exe` 放在同一个目录。在终端执行下列命令即可使用。CLI 会连接现有客户端，或在后台启动客户端。关闭终端后，已连接的隧道可以继续运行。

```powershell
.\PersonalTunnel.Cli.exe status
.\PersonalTunnel.Cli.exe import --yaml .\profile.yaml
.\PersonalTunnel.Cli.exe update
.\PersonalTunnel.Cli.exe refresh-quota
.\PersonalTunnel.Cli.exe subscription-period year month
.\PersonalTunnel.Cli.exe routing-mode ikerRule
.\PersonalTunnel.Cli.exe connect
.\PersonalTunnel.Cli.exe nodes
.\PersonalTunnel.Cli.exe auto-select on
.\PersonalTunnel.Cli.exe delay
.\PersonalTunnel.Cli.exe latency start top3
.\PersonalTunnel.Cli.exe latency start full
.\PersonalTunnel.Cli.exe latency status
.\PersonalTunnel.Cli.exe show latency
.\PersonalTunnel.Cli.exe show rules
.\PersonalTunnel.Cli.exe rules list
.\PersonalTunnel.Cli.exe disconnect
```

「节点与测速」显示本轮进度和历史结果。测前 3 会测试自动选区内综合排名前三的节点，并包括当前节点。全量测速先测选区内所有节点的 HTTPS 延迟，再给延迟前 30% 和选区内可达的当前节点测下载，每个最多 512 KiB。同一在线订阅更新后保留历史，本地 YAML 的历史按文件内容匹配。命令行可用 `latency start top3` 测前 3、`latency start full` 测自动选区、`latency start any` 测整个订阅、`latency status` 查看进度、`latency cancel` 停止。可用 `auto-select on` 或 `auto-select off` 操作自动选点开关。

可以通过 `import --url-stdin` 从标准输入传入已获取的 HTTPS 订阅地址，导入后用 CLI 连接。操作结果以 JSON 返回。退出码 0 为成功、1 为操作失败、2 为参数错误、3 为通信失败。用 `show` 打开窗口，用 `shutdown` 断开并退出客户端。使用 TUN 时，先退出当前实例，再在管理员终端执行 `connect --tun`，后续 CLI 命令也从该权限级别运行。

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

ikerRule 由独立的 [公开共享配置](https://github.com/wyixiang/ikerRule/blob/main/rules/ikerRule.yaml) 提供。应用优先读取用户数据目录中已通过校验的版本，也随发行包提供一份初始配置。查看规则页的「ikerRule 共享配置」提供当前保存的原文，方便和连接正在使用的规则比较。在其它应用接入时，按原顺序合并整个 `rules` 列表，并根据需要映射 `PROXY` 组名。[共享配置接入说明](rules/README.md)

```powershell
.\PersonalTunnel.Cli.exe rules list --iker-config
.\PersonalTunnel.Cli.exe rules check --config .\rules\ikerRule.yaml
.\PersonalTunnel.Cli.exe rules update --file .\rules\ikerRule.yaml
.\PersonalTunnel.Cli.exe rules update --github
.\PersonalTunnel.Cli.exe rules reload
```

`rules update --github` 可直接读取公开规则。发布者使用 `rules publish --file <路径> --github-token-stdin` 校验并发布共享配置，发布令牌通过标准输入传入，需有公开规则仓库的 `Contents: Read and write` 权限。发布只修改 `wyixiang/ikerRule` 的 `main` 分支上的 `rules/ikerRule.yaml`，检测到远端并发修改时会失败。多人编辑时可加 `--expect-sha <文件 SHA>`，使用开始修改前在公开规则仓库取得的版本防止旧稿覆盖新规则。Windows 保存新配置后在下次连接读取。系统代理模式下也可在测速结束后执行 `rules reload`，在保留内核和现有连接的情况下重新载入规则。加载时会短暂拒绝新连接，旧连接继续沿用原出口。如果无法恢复节点和分流策略，biu 会断开并恢复系统代理设置。

Windows 的 ikerRule 对 Windows Update、Edge 更新和传递优化服务使用专用直连域名。对于[直接访问缓存 IP 的下载](https://learn.microsoft.com/en-us/windows/deployment/do/waas-delivery-optimization-faq)，biu 从本机 Windows 传递优化任务读取缓存地址，只为来源域名有明确直连规则的任务生成单个公网 IP 的 TCP 80 规则。可以在「查看规则 → 微软更新缓存（本机）」查看。地址不写入共享配置。手动例外和明确的网络规则优先，发现服务不可用时尝试撤销旧的缓存地址。连接时及之后每两分钟重新查询，命中直连域名规则或裸 IP 的 HTTP 代理兜底时会提前复查。系统尚未报告地址时，首个请求可能仍走代理。规则只影响新连接。

#### Windows 自动验证直连

Windows 系统代理下，ikerRule 会核对使用默认代理出口的公网 TCP 80 或 443 连接。按进程文件名、目标和端口分别累计下载量。满足以下任一条件时触发验证。

- 没有域名的公网 IP 在近 10 分钟内累计下载至少 32 MiB。
- 进程名符合独立更新器的命名习惯，或目标的首个域名标签指向更新服务。短连接也能通过路由日志触发。

只有地区兜底或最终兜底的代理请求参与。手动例外、特定站点的强制代理和其他路由模式优先。TUN 下普通请求可能绕回隧道，当前暂停自动验证。无法识别进程时保留原策略。

验证会从本机向目标根路径直接发起两次 HEAD 请求，目标可看到本机的出口 IP。请求不带原业务路径、参数、Cookie 或凭据，不跟随跳转。HTTP 要求成功响应。HTTPS 会校验证书，根路径的重定向、404 或 405 也能证明服务可达。通过后，仅同一进程名、精确目标和端口的新连接临时直连 30 分钟。已开始的下载保留原连接。验证失败、临时直连拨号失败，或发出请求至少 12 秒仍无首次下行时，保留或恢复原策略，15 分钟内不重复尝试。能识别应用时只撤销该程序的临时规则，失败记录缺少进程信息时会撤销该目标和端口的临时规则。验证只说明服务可达，无法保证实际文件下载速度。

在「查看规则 → 已验证直连（本机）」或命令行 `rules list --verified` 查看临时规则。决策保存在本地 `logs\adaptive-YYYY-MM-DD.jsonl`，不写入共享配置。保留连接并退出时先撤销临时规则，接回连接、重连或重新加载时重新评估。可在 `%LOCALAPPDATA%\PersonalTunnel\adaptive-direct.json` 调整以下默认值，执行 `rules reload` 后生效。将 `enabled` 设为 `false` 可关闭。配置字段拼写错误、数值超出范围或文件不可读时暂停自动验证。

```json
{
  "enabled": true,
  "thresholdMiB": 32,
  "windowMinutes": 10,
  "leaseMinutes": 30,
  "retryMinutes": 15
}
```

#### 本机例外与多机日志

本机例外文件为 `%LOCALAPPDATA%\PersonalTunnel\routing-overrides.txt`。每行可写 `DOMAIN`、`DOMAIN-SUFFIX`、`IP-CIDR` 或 `IP-CIDR6`，后接目标和 `DIRECT` 或 `PROXY`。以 `#` 开头的行是注释。用 `rules check --file <路径>` 校验候选文件，例外在下次连接时生效。路由日志在同一目录的 `logs` 下，按日生成 JSONL，记录目标域名或 IP、命中规则、出口和连接结果。日志去除 URL 路径和查询参数，保留 14 天，每天约 8 MB 上限。

在每台机器将日志摘要导出到同一个审核目录，再从一台机器运行合并。共享目录可用 Windows 网络共享，或者将各机器导出的摘要复制到审核机的 `%LOCALAPPDATA%\PersonalTunnel\audit-inbox`。第二次导出会更新该机器自己的摘要。合并结果以 JSON 返回，包含每条统计的样本数、机器数和天数。审核机的任务可通过 `IKERRULE_AUDIT_SHARED_DIR` 指定共享目录。

```powershell
.\PersonalTunnel.Cli.exe logs traffic --days 1
.\PersonalTunnel.Cli.exe logs export --dir '\\server\iker-audit' --days 7
.\PersonalTunnel.Cli.exe logs merge --dir '\\server\iker-audit' --days 7
```

Windows 在 ikerRule 模式下约每 500 毫秒采样 Mihomo 的连接字节计数，按进程文件名、目标域名或公网 IP、出口汇总。原始日志按批次记录 UTC 采样时间，通常每 30 秒写入一次。进程只保留小写文件名，不保存路径、PID、命令行或访问 URL。同名程序的不同进程合并统计，浏览器和系统宿主进程内的不同任务可能无法细分。测速和内网目标不进入排行。

`logs traffic` 直接查看本机统计，默认按 UTC 当天统计，支持 1 至 14 天。`logs export` 和 `logs merge` 也返回相同结构的 `logSummary.traffic`。其中 `topSources` 是前十大目标，`topTools` 是前十大工具及各自的前十大目标，均包含上下行、直连和代理字节。两份排名来自同一批流量，不能相加。跨设备合并后再排名。旧版日志和缺少进程名的连接仍参与目标排名，在已知目标的流量中计入 `unknownToolBytes`。内核与目标采样的差额另计为 `unattributedBytes`。导出的工具名和目标仅限私有审核目录。

流量数据从新版启动后开始积累。采样间隙内结束的短连接可能缺少目标归属。摘要同时记录采样期间的内核总字节数、已归属字节数和差额，供每周审核判断覆盖程度。每台机器的流量日志保留最近 14 天。

Windows 的探测地址和超时可按机器编辑 `%LOCALAPPDATA%\PersonalTunnel\node-check.json`。下方是默认值。单次节点延迟探测超时可设置为 1000 至 8000 ms。健康检测地址必须是无账户信息的 HTTPS 网址，且探测成功时返回 HTTP 204。

```json
{
  "healthCheckUrl": "https://www.gstatic.com/generate_204",
  "timeoutMs": 3500
}
```

每轮测速开始时读取一次文件。本轮继续使用启动时的值，重新连接后内核的自动后备组读取新的检测地址。缺省字段和无效文件使用默认值，故障及性能下降复测间隔仍为 3 分钟。

自动选区保存在本机。`auto-region any`（默认）允许全部地区，`auto-region japan` 仅限日本，`auto-region us` 仅限美国。地区按订阅中的节点名称识别。无匹配节点或连续探测后确认本区节点不可用时，隧道保持连接，需要代理的请求会被拦截。在线切换自动选区时会暂停代理约 5 秒并关闭旧代理连接，分流规则指定的直连继续使用。手动选择可使用其他地区的节点。

biu 每 10 分钟复测自动选区内综合排名前三的节点。如果当前节点在前三之外，会一并测试。每小时探测自动选区内的全部节点，延迟成功节点中取最低的前 30% 测下载速度，当前节点在选区内且可达时也测速。自动切换使用所选地区的候选。每次下载样本最多 512 KiB。

自动选点只给同时测出延迟和速度的候选计算综合分。延迟项是最低延迟除以节点延迟，权重 55%。速度项是节点速度除以最快速度，权重 45%。综合分相同时先比较延迟，再按节点名排序。前三候选不足时按已有延迟补齐。用 `status` 查看两类测速和每日订阅刷新的时间。

当前节点表现接近领先者时继续使用。常规切换要求同一候选连续三轮领先，且距上次切换至少 90 分钟。若当前节点的延迟至少是另一个节点的 1.8 倍且高出至少 100 ms，同时下载速度至多是它的一半且低至少 1 Mbps，自动模式会在 3 分钟后复测。复测时当前节点仍明显落后，就切到当轮满足这两个条件的节点。手动测速也能触发这次自动复测。连续两次探测不到当前节点时沿用故障切换。

首页和「节点与测速」显示距下次自动测速的时间。自动和手动测速共用结果，按节点分别保留最新的延迟和下载测速值。本轮未参与下载测速的节点保留上次下载结果。使用在线订阅时，节点探测连续失败会合并发起订阅更新。当前选区仍有可用节点时，新订阅先保存，下次连接载入。自动模式确认所选范围内没有可用节点时，会尝试在当前连接中载入已保存的新订阅，立即重新测试，只选可达的区内节点。没有待载入的订阅时，会按故障更新间隔尝试重新下载。个别节点持续失效时，成功刷新一次后等待节点恢复。请求失败会保留重试状态，重启后仍遵守 30 分钟的冷却时间。故障下载至少间隔 30 分钟，更新和恢复结果均记录在本机日志目录的 `subscription-updates-YYYY-MM.log`。

Windows 的 `status` 返回本机日志目录。`tunnel-YYYY-MM-DD.jsonl` 记录传输失败与复测、手动和自动测速结果、节点切换原因及结果、订阅保存或加载时机。同一轮记录使用 `roundId` 关联。在线更新使用 `handoffId` 关联旧版请求交接、助手就绪和新版接回，失败时记录所处阶段。路由日志 `routing-YYYY-MM-DD.jsonl` 的连接条目记录目标端口，失败时用 `errorCategory` 标明 DNS、TLS、超时或其他已识别的错误类型。

`web-connections-YYYY-MM-DD.jsonl` 记录经过 biu 的 TCP 网页连接发出数据后，每隔 3 秒采样，如果至少 12 秒未观察到下行字节增长，就记录域名、端口、分流规则和收发字节数。同一连接的恢复或关闭可以用 `connectionId` 关联。HTTP 状态和页面渲染结果需要查看浏览器或内嵌页面的日志。诊断日志保留 14 天，只记录诊断元数据。

自动模式每 30 秒检查当前节点的传输情况。若当前节点在最近 25 秒内有一次采样收到至少 64 KiB 且采样间隔短于 25 秒，本次跳过额外小样本。无近期传输证据或手动测速触发复查时，仍主动探测。全量测速完成后，前 3 名测速重新计时 10 分钟。两次失败后，先使用已有测速结果挑选最多三个选区内的备选节点。备选节点通过同样的传输检测即可接手。没有通过的备选节点时，再对选区重新测速并验证候选节点。失败复测会额外记录通过本机主代理端口的请求结果，成功切换后也会检测一次。用 `path` 区分节点检测、候选验证和主代理检测。主代理检测遵循当前分流规则。

### Android ARM64

在 Android 9 或更新版本的 ARM64 手机安装 `Android/PersonalTunnel.apk`。首页展示 VPN 状态、当前实际节点、实时上下行和流量走势。节点页的「测试节点」可在 VPN 连接和断开时运行。先测候选节点的延迟，再对延迟成功节点中最快的 30%（向上取整）和当前节点测下载，每个节点取样 512 KiB。列表显示延迟、下载速度和测量状态，可按地区、名称筛选或按延迟排序。地区筛选只影响显示，自动巡检仅测延迟。

Android 自动选择按延迟选点。当前订阅有上一轮实测可用的节点时先用它，再直连复测；首次使用的订阅先测出可用节点再开始代理。当前节点比最快节点慢 50 ms 以内时继续使用。

Android 连接后通过当前节点检查 HTTPS 出口。连续两轮失败时，主界面、通知和快捷设置会显示「代理出口不可用」。自动模式会从现有测速结果挑选最多三个备选节点，经运行中的内核验证后才切换。手动选点和分流策略继续生效。「最近请求」会显示已识别的 DNS、TLS 或拨号错误类别。

配置页支持直接导入和更新 HTTPS 订阅，也可导入本地 ClashMeta YAML。新版订阅通过校验后会刷新节点列表，同时显示新增和移除数量。VPN 连接期间可原地刷新，仍在订阅中的当前节点和测速结果会保留。服务商提供额度时，会分别显示剩余流量、流量重置和套餐到期。分流策略可选 ikerRule、局域网直连规则、全局代理和直连。连接中可切换策略。选择直连策略时，应用流量仍交给 Android VPN 中的 Mihomo 处理，随后从本机直连目标。

ikerRule 与 Windows 共用 [公开配置](https://github.com/wyixiang/ikerRule/blob/main/rules/ikerRule.yaml)，可在配置页查看原文、导入本地规则或直接从 GitHub 收取。VPN 下次连接时读入新规则。工具页提供连接诊断、按应用分流、近期路由、外部资源、本机日志、Cloudflare 测速、STUN 检查、离线 GeoIP、Google API 检查、Switch 媒体导入和多机日志归并。设置可调整 MTU、IPv6、DoH、Hosts、局域网路由、通知与应用外观。

## 配置与验证

订阅地址在本机由 Windows DPAPI 或 Android Keystore 加密保存，后续可直接更新。节点 YAML 保存在应用数据目录。默认延迟测速目标为 `www.gstatic.com`。

Windows 工程已通过编译，Android APK 已编译并签名。

在 Windows 上使用 .NET 10 SDK 执行以下回归检查。默认使用临时目录和模拟连接数据，不切换系统代理。附加 `-- --live` 可同时检查本机 Windows 传递优化缓存地址的数量。

```powershell
dotnet run --project tests/windows/Biu.Windows.Tests.csproj -c Release
```

## 源码构建

发行包内的源码位于 `Source`。Windows 构建需要 .NET 10 SDK。在源码根目录运行下方命令，每次会在 `out/windows-updates` 下生成一个独立版本。构建时可以关闭 biu 主窗口，让当前隧道继续在后台运行。

```powershell
.\windows\build-update.ps1
```

脚本默认从 `out/windows` 读取 `mihomo.exe` 以及已有的 `GeoIP.dat` 和 `GeoSite.dat`。首次构建或更换内核时，用 `-RuntimeDirectory` 指向存放这些文件的目录。发布给未安装 .NET 10 Desktop Runtime 的机器时，加上 `-SelfContained`。

准备切换版本时，在旧版选择「保留连接并退出」，再打开脚本输出目录里的 `PersonalTunnel.exe`。首次从没有此功能的版本升级时，需要退出旧版后打开新版并重连。

Android 使用 JDK 17 或更新版本、Android SDK Platform 34、Build Tools 34.0.0、D8 8.4.22、Go 1.26.4 或更新版本、JNA 5.18.1 AAR 和 MetaCubeX 的两份 Geo 数据。构建脚本使用 `apple/Engine/go.mod` 锁定的 Mihomo 源码，Android 应用分流由系统 VPN 接口配置。构建默认生成 ARM64 APK。构建 x86_64 需要 Android NDK，传入 `-Abi x86_64 -AndroidNdk <目录>`。日常自用可用脚本生成的本地调试签名。后续更新需要保留同一个密钥。

正式 APK 的跨机器签名、GitHub Actions 密钥配置和旧版迁移见 [Android 签名与发布说明](android/SIGNING.md)。

```powershell
.\android\build.ps1 -JnaAar .\jna-5.18.1.aar -GeoIp .\GeoIP.dat -GeoSite .\GeoSite.dat
```

## 上游项目

- 悠兔文档中心推荐的第三方客户端是 [Clash Party](https://github.com/mihomo-party-org/clash-party) 和 [Clash Meta for Android](https://github.com/MetaCubeX/ClashMetaForAndroid)。
- 内核基于 [Mihomo v1.19.34 源码](https://github.com/MetaCubeX/mihomo/tree/v1.19.34)，按 [GPL-3.0 许可证](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/LICENSE) 提供。
- 地区分流数据来自 [MetaCubeX meta-rules-dat](https://github.com/MetaCubeX/meta-rules-dat)。下载测速使用 [Cloudflare Speedtest](https://github.com/cloudflare/speedtest) 的测试文件。
- Android 使用 [JNA 5.18.1](https://github.com/java-native-access/jna/tree/5.18.1) 调用本机进程 API，[Android AAR](https://repo.maven.apache.org/maven2/net/java/dev/jna/jna/5.18.1/jna-5.18.1.aar) 由 Maven Central 发布。
- [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。
