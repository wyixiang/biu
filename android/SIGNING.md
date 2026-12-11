# Android APK 签名与发布

biu 的 Android 包名是 `net.personaltunnel.app`。发布时保留此包名，每次提高 `android/AndroidManifest.xml` 中的 `android:versionCode`，并更新用户可见的 `android:versionName`。各电脑和发布任务交付的正式 APK 都使用同一份 PKCS#12 发布密钥 `biu-release.p12`，才能覆盖更新并保留设备上的应用数据。脚本在未传入 `-SigningKey` 时会使用本地调试密钥，适合开发自测。[Android 版本管理](https://developer.android.com/studio/publish/versioning)

用以下公开 SHA-256 指纹核对 APK 的发布证书。

```text
a70d159e02e7e0f3a0c16413db79a40269af748e80555f06b61d100a85ca4d7c
```

## 从任意受信任的电脑发布

1. 从维护者的加密备份或内部密钥库取得同一份 `biu-release.p12`，通过受控渠道取得密码。将文件放在仓库外，只授予发布者访问权限。
2. 配置 [README 的 Android 构建依赖](../README.md)，从仓库根目录执行下面的命令。将路径替换成各机器上的实际位置。Windows 启动的构建进程可以读取临时密码环境变量，命令结束后会清除它。

```powershell
$keyPath = 'D:\private\biu-release.p12'
$password = Read-Host '输入 biu 发布密钥密码' -AsSecureString
try {
    $env:PERSONAL_TUNNEL_SIGNING_PASSWORD = [Net.NetworkCredential]::new('', $password).Password
    .\android\build.ps1 -SigningKey $keyPath -JnaAar .\jna-5.18.1.aar -GeoIp .\GeoIP.dat -GeoSite .\GeoSite.dat
} finally {
    Remove-Item Env:PERSONAL_TUNNEL_SIGNING_PASSWORD -ErrorAction SilentlyContinue
    $password.Dispose()
}
```

3. 核对构建产物的签名，确认指纹与上面完全一致后再发布或覆盖安装。[apksigner 使用说明](https://developer.android.com/studio/command-line/apksigner)

```powershell
$verify = Join-Path $env:LOCALAPPDATA 'Android\Sdk\build-tools\34.0.0\apksigner.bat'
& $verify verify --verbose --print-certs .\android\build\PersonalTunnel.apk
```

### 使用已保存密码的原 Windows 账号

已配置的电脑在 `%LOCALAPPDATA%\PersonalTunnel\android-signing\` 下保存发布密钥和 DPAPI 加密的密码。仅在原电脑和原 Windows 账号下使用此快捷方式。其他电脑按上文输入密码。

```powershell
$signing = Join-Path $env:LOCALAPPDATA 'PersonalTunnel\android-signing'
$keyPath = Join-Path $signing 'biu-release.p12'
$encrypted = [IO.File]::ReadAllBytes((Join-Path $signing 'biu-release-password.dpapi'))
$passwordBytes = [Security.Cryptography.ProtectedData]::Unprotect($encrypted, $null, 'CurrentUser')
try {
    $env:PERSONAL_TUNNEL_SIGNING_PASSWORD = [Text.Encoding]::UTF8.GetString($passwordBytes)
    .\android\build.ps1 -SigningKey $keyPath -JnaAar .\jna-5.18.1.aar -GeoIp .\GeoIP.dat -GeoSite .\GeoSite.dat
} finally {
    Remove-Item Env:PERSONAL_TUNNEL_SIGNING_PASSWORD -ErrorAction SilentlyContinue
    [Array]::Clear($passwordBytes, 0, $passwordBytes.Length)
}
```

## 用 GitHub Actions 集中签名

将签名权限留给维护者，其他开发机器仍可正常改代码，本地用调试签名构建。需要自动发布时，在 GitHub 仓库创建 `android-release` 环境，只允许受保护的发布分支或标签访问，计划支持时开启必需审核。发布任务引用这个环境，仅从经审查的代码运行。普通构建、拉取请求和派生仓库无需读取发布密钥。以下是发布任务的配置约定，需要另行编写工作流。[GitHub 环境保护](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments)

| 环境 Secret | 内容 |
| --- | --- |
| `BIU_ANDROID_KEYSTORE_BASE64` | 原始 `biu-release.p12` 文件的 Base64 |
| `PERSONAL_TUNNEL_SIGNING_PASSWORD` | PKCS#12 密码 |

发布任务通过步骤的 `env` 将两个 Secret 传给签名步骤。把 Base64 解码到 `RUNNER_TEMP` 下临时文件，用同一个 `-SigningKey` 参数构建并校验签名，最后删除临时密钥。上传已签名的 APK 即可。Base64 可以还原私钥文件，应与原文件同样保护。密钥、密码及其 Base64 表示均放在仓库和构建日志之外。[GitHub Actions Secrets](https://docs.github.com/en/actions/how-tos/write-workflows/choose-what-workflows-do/use-secrets)

## 旧版迁移与备份

- 已使用当前证书签名的设备可以通过安装器或 `adb install -r` 覆盖更新。覆盖前比较两份 APK 的证书指纹。
- 旧版若使用另一个独立的调试密钥，Android 会拒绝覆盖。还能取得原密钥时，可继续使用该签名给旧安装发更新。要迁移到当前发布签名，先在旧版导出「备份与恢复」中的应用设置和 ikerRule，并另外保存原订阅地址或 YAML，确认可以恢复后再卸载旧版、安装新版并重新导入。卸载会删除旧安装的本地数据。
- 在加密介质上保留至少一份离线的 `biu-release.p12` 备份，密码另存于受控的密码管理器，并定期验证备份能解锁、证书指纹一致。保留旧密钥及其证书指纹，便于识别历史安装。DPAPI 文件依赖原 Windows 账号，跨机器恢复使用原始 PKCS#12 文件和其密码。
