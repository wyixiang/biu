# ikerRule 共享配置

[`ikerRule.yaml`](ikerRule.yaml) 是有序的 Mihomo `rules` 配置片段。设备读取这个文件即可更新规则。更新以 GitHub `main` 分支上的版本为准。

## 其它应用如何读取

从私有仓库的 [GitHub 文件接口](https://api.github.com/repos/wyixiang/PersonalTunnel/contents/rules/ikerRule.yaml?ref=main) 读取。请求的 `Accept` 为 `application/vnd.github.raw+json`，凭据使用允许读取本仓库 `Contents` 的令牌。令牌由使用方保管。

1. 使用返回的 YAML 中完整、有序的 `rules` 列表。客户端可在读取后校验，成功后替换先前版本。
2. 将 `PROXY` 映射为应用的节点组。以 Mihomo 为内核的应用也可在主配置中定义同名代理组。客户端需要包含所引用条目的 GeoSite 和 GeoIP 数据。
3. 保留首条匹配优先和文件末尾的 `MATCH` 顺序。能合并规则片段的客户端可以作为配置片段导入。Mihomo 单个 `RULE-SET` 在外层指定一个共同出口，需要完整 `rules` 导入或由使用方生成保序分片。

## 更新规则与日志审核

共享配置应只写公共目标及规则。Windows 在 `# personal-overrides` 处插入各机器自己的例外，顺序在局域网保护之后、通用地区规则之前。节点、订阅、内网目标和路由日志保存在运行机器或用于审核的共享目录。

规则提交到 GitHub 后，客户端重新拉取这个文件即可继续使用。Git 历史保留每次修改。
