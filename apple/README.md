# biu for iOS and macOS

iOS 16 和 macOS 13 起支持。两端共享 SwiftUI、Mihomo v1.19.34、ClashMeta 订阅和 ikerRule。macOS 主窗口提供连接面板，菜单栏可查看连接和当前节点。iOS 通过 Network Extension 管理 VPN。

## 构建

在已配置 Xcode 16 或更新版本的 Mac 上运行。使用 Go 1.26.4 和 XcodeGen。

```bash
brew install xcodegen
bash apple/scripts/prepare.sh
open apple/biu.xcodeproj
```

脚本生成 Xcode 工程、通用 macOS Mihomo、iOS 内核 XCFramework、图标和地理数据。GitHub Actions 的 `Apple build` 可手动运行，检查两个应用和 iOS 扩展的编译。

- macOS 选择 `BiuMac`。应用会请求权限，为当前主要网络服务接管 HTTP 和 HTTPS 系统代理。断开时恢复原设置。
- iOS 选择 `BiuIOS` 和真机。为 `BiuIOS` 与 `BiuPacketTunnel` 选择同一签名团队，为两者配置 App Groups 和 Network Extensions。App Group 默认是 `group.net.personaltunnel.biu`，若团队使用其他 ID，需要同步更新 `Biu.entitlements`、工程配置和 `Shared/Wire.swift`。首次连接时需要在设备上允许添加 VPN 配置。

## 订阅、规则与日志

两端接受 ClashMeta HTTPS 订阅和本地 YAML。订阅地址保存在系统钥匙串，当前余量和到期时间来自服务商的订阅响应。节点面板支持日本和美国筛选及手选节点。「测试节点」先测延迟，再对延迟成功节点中最快的 30%（向上取整）和当前节点测下载，每个节点取样 512 KiB。节点列表显示延迟、下载速度和测量状态。首页显示当前连接的实时上下行。

ikerRule 可在工具页查看并从 GitHub 更新。下一次连接读取更新后的规则。工具页可以导出最近七天的路由汇总，文件兼容 Windows 和 Android 的日志归并。
