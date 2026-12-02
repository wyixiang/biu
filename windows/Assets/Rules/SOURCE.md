# Loyalsoldier 白名单规则

“规则”策略采用 Loyalsoldier/clash-rules README 中推荐的白名单方案，保留其 16 条匹配顺序。未命中时使用当前选中的代理节点。上游方案中的代理组名 `PROXY` 在本应用中称为 `Tunnel`。本应用在最后附加一条拒绝规则，处理当前节点不支持目标传输协议的情况。[固定版本的规则说明](https://github.com/Loyalsoldier/clash-rules/blob/a3e81203072fad94597cae674260f3f19d55ee10/README.md)

`loyalsoldier.zip` 收录该方案实际引用的 11 个原始 YAML 列表，保留上游的 `.txt` 文件名和内容。快照提交为 `cec50d048ba4efa76d12e7a994e96aa6649b5cd4`，提交时间为北京时间 2026 年 12 月 2 日。应用随安装包提供这份快照，使用 Mihomo 的本地文件提供器。规则快照随应用更新。[上游数据快照](https://github.com/Loyalsoldier/clash-rules/tree/cec50d048ba4efa76d12e7a994e96aa6649b5cd4)

| 提供器类型 | 数据文件 |
| --- | --- |
| classical | applications |
| domain | private、reject、icloud、apple、google、proxy、direct |
| ipcidr | lancidr、cncidr、telegramcidr |

上游项目使用 GNU General Public License v3.0，许可全文随附在 `LICENSE.txt`。上游列出的数据来源包括 Loyalsoldier/v2ray-rules-dat、v2fly/domain-list-community、felixonmars/dnsmasq-china-list 和 17mon/china_ip_list。[上游许可](https://github.com/Loyalsoldier/clash-rules/blob/a3e81203072fad94597cae674260f3f19d55ee10/LICENSE) · [数据来源说明](https://github.com/Loyalsoldier/clash-rules/blob/a3e81203072fad94597cae674260f3f19d55ee10/README.md#说明)
