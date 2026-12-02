# 私用隧道 0.3.0

Windows 和 Android 共用 Mihomo v1.19.34 内核。两端支持 ClashMeta HTTPS 订阅或本地 YAML、手动更新、自动选节点、手动切换和节点延迟测试。

## 开始使用

1. 在「站点识别码或订阅链接」输入 `youtu`，继续并在悠兔官网窗口登录。Windows 版会在官网首页生成订阅时自动接收并校验节点。也可以在官网「订阅与导入」中选择电脑软件，点 ClashMeta 的「一键导入」。Android 使用官网的「一键导入」。
2. 也可粘贴面板提供的 ClashMeta HTTPS 订阅链接，或者通过「导入 YAML」打开本地配置。工具读取 YAML 中的 `proxies` 节点，使用内置分流规则。
3. 导入后连接，再选择「自动选择」或指定节点。局域网地址直连，其余流量走选中的代理。

### Windows x64

把 ZIP 解压到普通用户目录，运行 `Windows/PersonalTunnel.exe`。程序需要 Microsoft .NET 10 Desktop Runtime (x64)。官网登录窗口需要 Microsoft Edge WebView2 Runtime。

默认使用 Windows 系统代理，覆盖遵循系统代理的应用。如果需要接管系统流量，勾选 TUN，按 Windows 提示授权。关闭软件会断开。上次异常退出后，重新打开会尝试恢复原来的 Windows 代理设置。

### Android ARM64

在 Android 9 或更新版本的 ARM64 手机安装 `Android/PersonalTunnel.apk`。点「连接 VPN」，接受 Android 的 VPN 权限提示。通知里可以断开。

## 配置与验证

订阅地址在本机由 Windows DPAPI 或 Android Keystore 加密保存，后续可直接更新。登录表单由悠兔官网提供，私用隧道接收官网交出的订阅链接。节点 YAML 保存在应用数据目录。测速目标为 `www.gstatic.com`。

Windows 工程已通过编译，Android APK 已编译并签名。Windows 官方登录窗口的自动导入、关闭取消和一键导入回调已在真实 WebView2 上用合成页面验证。

## 源码构建

发行包内的源码位于 `Source`。从 Git 仓库构建时，在仓库根目录运行下方命令。Windows 安装 .NET 10 SDK 后构建，官方内核放在生成的 EXE 同一目录并命名为 `mihomo.exe`。

```powershell
dotnet build .\windows\PersonalTunnel.csproj -c Release
```

Android 使用 JDK 17 或更新版本、Android SDK Platform 34、Build Tools 34.0.0、D8 8.4.22，以及下面链接的 JNA 5.18.1 AAR 和 Mihomo ARM64。日常自用可用脚本生成的本地调试签名。后续更新需要保留同一个密钥。

```powershell
.\android\build.ps1 -JnaAar .\jna-5.18.1.aar -MihomoArm64 .\mihomo-android-arm64-v8-v1.19.34.gz
```

## 上游项目

- 悠兔文档中心推荐的第三方客户端是 [Clash Party](https://github.com/mihomo-party-org/clash-party) 和 [Clash Meta for Android](https://github.com/MetaCubeX/ClashMetaForAndroid)。
- 内核取自 [Mihomo v1.19.34 发布页](https://github.com/MetaCubeX/mihomo/releases/tag/v1.19.34)，对应 [Mihomo 源码](https://github.com/MetaCubeX/mihomo/tree/v1.19.34) 和 [GPL-3.0 许可证](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/LICENSE)。
- Android 使用 [JNA 5.18.1](https://github.com/java-native-access/jna/tree/5.18.1) 调用本机进程 API，[Android AAR](https://repo.maven.apache.org/maven2/net/java/dev/jna/jna/5.18.1/jna-5.18.1.aar) 由 Maven Central 发布。
- [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。
