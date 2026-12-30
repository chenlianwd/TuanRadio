# 私有插件签名与打包

在主仓根目录使用 Windows 上的 PowerShell 7.4 或更高版本。每个插件仓仍可独立构建和测试。这里的脚本只负责在同一台机器上统一调用各仓的签名脚本，不能签桌面宿主或替换 Android 宿主身份。

## 日常操作

```powershell
./tools/plugin-publisher.ps1 -Action Package
```

每次在用户目录 `.tuanradio/plugin-packages` 下生成一个新目录。内有每个插件的 Windows 和 Android 包、逐包 JSON 和 SHA256SUMS.txt。脚本不会安装、上传或替换旧包。只使用命令成功结束并带完整清单的目录。发布新版本时同时递增插件清单和 Android 版本号。Windows 同版本不同内容不能直接替换。

- 两个插件共用 Windows 发布者证书，另共用一个 Android 签名密钥。两个平台的密钥相互独立。任一平台的签名丢失或泄露都会影响该平台的全部插件。
- 运行 `./tools/plugin-publisher.ps1 -Action Check` 查看证书有效期和 SHA-256 指纹。首次配对需通过另一个可信渠道核对指纹。签名不能代替平台授权或代码审查。
- Android 绑定正式宿主包名 `fm.tuanradio.android` 和宿主证书的 SHA-256。脚本检查包内的声明。正式绑定的包不能连接测试宿主。开发包和长期签名包不能互相覆盖，卸载配套应用会丢失其本地登录和缓存，请事先确认数据迁移方案。
- Windows 以发布者和插件编号确定 AppContainer 身份。更换签名需要重新配对和登录。解除信任前如需清除插件登录态，应先在插件中退出账号。

## 从开发包切换到长期签名包

先核对平台、插件编号、包名、发布者指纹和当前版本，按每个插件分别记录登录状态。不要在记录中保存 Cookie、登录令牌或密钥。先验证可以重新登录，再安排切换。

| 当前安装 | 操作与数据边界 |
| --- | --- |
| Windows，同一发布者和插件编号，已使用容器 | 导入清单版本更高的新包，核对权限后确认。重启检查账号、歌单与音质。升级失败先保留原包和配对。 |
| Windows，旧程序未使用容器或更换了证书 | 保留旧目录，不复制凭据到新容器。换证书需重新核对身份与配对，准备重新登录。不要把旧目录当成可跨账号还原的备份。 |
| Android，同包名同证书 | 核对版本号递增，先做覆盖升级，检查登录与歌单，再测试停用和重新连接。 |
| Android，同包名不同证书 | 先在独立测试环境验证新包。保留旧安装，直到用户明确接受丢失配套应用本地登录与缓存并确认能重新登录。切换时只处理对应配套应用，不清除宿主数据。 |

如果新包无法连接，先核对宿主绑定、发布者和授权，记录错误信息。密钥暂不可读时先解锁设备并重新连接，避免因清除数据而失去可恢复的会话。旧版本能否回退取决于平台、版本限制与原包是否保留，不能保证回退会恢复登录。

## Windows 原包升级复验

在 PowerShell 中把下列示例路径换成同一插件的两个已核对签名的包。测试在临时目录中执行，验证升级、重新扫描、拒绝降级和恢复备份。不会启动插件或访问已有登录。两个变量都未设置时使用临时生成的样例包。

```powershell
& {
    $before = $env:TUANRADIO_UPGRADE_FROM
    $after = $env:TUANRADIO_UPGRADE_TO
    try {
        $env:TUANRADIO_UPGRADE_FROM = 'D:\Packages\old.trplugin'
        $env:TUANRADIO_UPGRADE_TO = 'D:\Packages\new.trplugin'
        dotnet test AIRadio.Desktop.Tests/AIRadio.Desktop.Tests -c Release --filter FullyQualifiedName~SignedUpgradeSurvivesRescanAndRestoresOriginalPackage
    } finally {
        $env:TUANRADIO_UPGRADE_FROM = $before
        $env:TUANRADIO_UPGRADE_TO = $after
    }
}
```

## 备份

本机的 `.tuanradio/plugin-publisher` 目录包含两个加密的 PFX、由当前 Windows 账号保护的口令和本地配置。不要上传、提交或分享。仅复制此目录无法保证在另一台电脑恢复。将下面的示例路径替换为可信离线介质中的新目录，交互输入独立的长密码，另行保存密码。

```powershell
./tools/plugin-publisher.ps1 -Action Backup -BackupDirectory 'E:\PluginBackup'
```

备份会重新加密证书并核对指纹。换机时先独立核对备份的两个证书指纹和宿主指纹，再用新机器上的仓库路径恢复。恢复不会自动执行备份内的仓库路径。

```powershell
$repos = @('D:\Projects\PluginA', 'D:\Projects\PluginB')
$pin = Read-Host '正式 Android 宿主证书的 SHA-256（64 位十六进制）'
./tools/plugin-publisher.ps1 -Action Restore -BackupDirectory 'E:\PluginBackup' -Repositories $repos -HostSigner $pin
```

## 首次初始化

仅全新发布者使用 `./tools/plugin-publisher.ps1 -Action Init -Repositories $repos -HostSigner $pin`。已有身份应使用 Check 或 Restore。初始化与恢复都拒绝覆盖已有密钥目录。脚本默认使用 JDK 21.0.8 和 Android Build Tools 37.0.0，其他环境可传入 `-Jdk`、`-Sdk` 和 `-BuildTools`。

打包时只使用已审核的插件源码和构建脚本。每个项目在独立临时目录构建，Windows 使用插件仓锁定的 SDK，Android 使用本机带工作负载的 SDK。成功后清理对应的构建临时目录，失败时保留现场供排查。
