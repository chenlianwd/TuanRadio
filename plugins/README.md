# 音乐插件双端验证

[双端重构方案](../docs/plans/2026-12-23-windows-android-music-plugins-design.md)的开发样例。只用合成测试音、虚拟账号和歌单。宿主不预装插件，也不联网搜索插件。

## 在播放器中验收

1. Windows 在设置的音源区域打开「管理音乐插件」，导入本地 `.trplugin`。Android 先独立安装配套 APK 并打开一次插件启动页（可查看签名指纹并解除首次安装停止状态；国产系统请在应用信息或自启动管理中允许关联启动），再进入「设置 → 音源 → 管理音乐插件」，点「重新扫描」。
2. 对照独立可信渠道提供的包名、发布者证书 SHA-256 指纹和域名，点「配对」，粘贴指纹并勾选需要的权限。不要将陌生安装包自带的指纹当作可信证明。Windows 进程有当前用户的文件访问权限，作业对象只负责进程回收。
3. 样例可勾选搜索、账号和歌单，搜索 `tone`，或点「查看账号 → 扫码登录」。二维码仅用于演示，等待约两秒会自动确认，**无需用手机扫码**。在「我的歌单 → Demo」可看到测试曲目。普通宿主不会把保留域名 `media.example.invalid` 改写成回环地址，测试音播放请用下面的独立实播程序。
4. 停用后该插件从活动列表移除，启用时重建连接。音源优先级中的开关只控制该来源是否参与业务。解除信任会清除配对，保留歌单和收藏。Windows 可继续移除导入的副本，Android 到系统设置卸载配套应用。插件保存的账号资料由插件管理。

### 更新、诊断与恢复

管理页显示连接数量、上次批准的权限和本次实际可用的权限。首次授权默认不选择任何权限，之后只预选已经同意且当前仍可用的权限。新版本新增的权限单独提示。签名、包名、显示名或域名改变时先向发布者核实，确定可信后解除旧配对，重新核对指纹。不要用解除信任的方式跳过未知变更。

Windows 通过「导入或更新」选择本地包。同一来源仅允许签名、包名相同且版本号递增的更新。重复导入同一版本的相同内容不替换备份。宿主在替换前检查签名和协议，保留一份紧邻的旧包 `.trplugin.previous`。它可能是尚未通过握手的版本。需要恢复时点「恢复 v…」并确认，宿主重新核对两份包，恢复后须重新配对。恢复会消耗备份。移除本地包也会移除备份。当前包或备份已损坏、过期时不要直接运行副本，保留原始安装包并向发布者索取可用版本。

Android 通过系统安装同签名更新。若旧服务尚在运行，宿主发现变化后断开旧会话。安装后重新扫描，按提示核对版本和授权。若新版异常，停用后安装同签名、更高版本的修复包。宿主不尝试绕过系统版本检查或自动卸载应用。

连接失败时查看卡片及「诊断」。超时先检查插件响应，协议不兼容先检查宿主和插件版本，身份校验失败先重新扫描。Android 卡片额外提供「应用信息」按钮直达系统设置，方便处理国产系统的关联启动或自启动限制。连续自动重试两次仍未恢复时，可手动重新连接。其他插件的重连不会清空当前配对输入。

「管理音乐插件」收起时也会展示已连接、待处理和已停用的数量。已连接但部分授权不可用的插件也计入待处理。自动重试中和主动停用的插件不计入待处理。未通过扫描的项目单独计数。列表中同时有待处理和其他插件时，可点「只看待处理」筛选，点「显示全部」恢复。筛选不会修改授权或中断连接。

更新后，卡片会对比上次确认与本次清单，列出新增和不再申请的权限。新权限默认不勾选。插件缺失时显示的是上次配对记录。排查问题时，可在「诊断」里预览并复制摘要。摘要只含宿主平台、协议与版本号、状态、失败类别、尝试次数及权限信息，不含插件名称、包名、账号、指纹、域名或本机路径。复制只写入系统剪贴板。

### Windows 样例包

若出现「标识冲突」，请核对包名和来源 ID。与内置音源重名的包不能配对。两份插件冲突时，可在不需要的一项下点「移除本地包」并确认。已配对的包须先解除信任。若证书已过期导致副本无法通过扫描，退出播放器后可将对应的 `%APPDATA%\AIRadio\music-plugins\<来源 ID>.trplugin` 移出目录，保留备份再导入新包。

在仓库根目录运行以下 PowerShell 命令。生成器每次创建一张有效期七天的临时自签证书，控制台输出本次的测试指纹，不保存私钥。同名旧样例请先解除信任、移除副本。

```powershell
dotnet publish plugins/Example/WindowsSource -c Release -o release/plugin-source
./release/plugin-source/WindowsSource.exe --pack "$PWD/release/example.trplugin"
```

包是最多 128 MiB 的 ZIP，只有四个根文件。签名输入按顺序拼接 UTF-8 字节 `TuanRadio.Plugin.v1`、`plugin.json` 原始字节的 SHA-256 摘要和单文件 `plugin.exe` 的 SHA-256 摘要。两份摘要均为 32 字节。用 RSA-PSS / SHA-256 签名，签名写入 `signature.bin`，公钥证书为 DER 格式的 `publisher.cer`。使用证书指纹配对，签名校验不代表平台内容授权。安装目录为 `%APPDATA%\AIRadio\music-plugins`。每次启动重新验证签名和程序摘要，只将单文件程序放入独立临时目录。

宿主挂起创建程序，加入随宿主关闭的作业对象后恢复执行。参数为 `--music-pipe <随机管道名>`。管道只接受当前用户及刚启动的进程 PID。两次自动重试耗尽后可手动重连。

### Android 样例包

配套应用声明可导出的 `<包名>.MusicPluginService`，服务动作是 `fm.tuanradio.music.BIND_V1`，清单位于 APK 的 `assets/tuanradio-plugin.json`。安装版本取系统 versionCode。宿主只查询该服务动作，核对当前签名、包名、独立 UID 和安装版本，显式绑定后复核。消息通过 Messenger 的 `frame` 字节数组收发，接收方只接受实际发送 UID。样例还验证宿主包名和同签名，须与测试宿主用同一开发证书构建。可用 `apksigner verify --print-certs` 读取自己构建的 APK 指纹。

在隔离模拟器中启动下方 Host 时追加 `--ez managed true`，看到 `managed bound` 后强停 Source。该模式验证真实配对、搜索、重新绑定、账号查询和撤权，以 `PASS: managed plugin` 结束，无需播放。

### 两个离线插件联合验收

使用两份不同来源的离线样例，均支持搜索、账号、歌单，搜索 `demo` 各返回一条，模拟登录后歌单 `demo` 有 53 条。支持一次或多次轮询确认。将媒体域名为 `offline.invalid` 的授权样例放在第二位（Windows 的 B，Android 按包名排序）。联合用例会为该样例额外批准取流，验证第 1 首授权通过、第 3 首需要会员、第 8 首会话过期及重新登录后恢复。网易云与酷狗的离线样例均按这一位置安排。酷狗重新登录仍是同一位听众，听众 B 才是会员。随后保留第二个插件的会话和分页标记，中断第一个插件，再依次重连、停用、启用、撤权，最后核对另一个插件仍能读取剩下 3 条。

- Windows 设置 `TUANRADIO_DUAL_A`、`TUANRADIO_DUAL_B` 为本地包路径，`TUANRADIO_DUAL_PIN_A`、`TUANRADIO_DUAL_PIN_B` 为独立核对过的证书 SHA-256 大写指纹。执行下方桌面插件专项测试。不提供样例时跳过这个用例。
- Android 仅在空白模拟器上使用专用测试宿主。构建下方 Host 时附加 `-p:ApplicationId=fm.tuanradio.testhost`，与同包名的手动验收播放器分开使用。安装同一测试证书签名的两份样例，名称以 ` Offline` 结尾，媒体域名为 `media.example.invalid` 或 `offline.invalid`。启动 `adb -s <模拟器编号> shell am start -S -n fm.tuanradio.testhost/fm.tuanradio.probe.host.ProbeActivity --ez dual true`。在 `TuanPluginProbe` 日志出现 `dual bound` 后强停该行指示的样例包，确认 `PASS: dual plugins`。
- 同签名升级场景先给按包名排序的第一份样例安装仅支持搜索的旧版，额外传入 `--ez upgrade true`。出现 `upgrade ready` 后以 `adb install -r` 在同一模拟器覆盖安装新版，确认旧会话断开、旧授权无法自动恢复，再执行上面的强停步骤。测试宿主只在临时目录配对，不使用日常配置。

## 实播复现

**会有短暂的低音量测试音**。程序限制自身播放音量，不修改系统音量。推荐在隔离环境中运行。

- Windows 在仓库根执行 `dotnet run --project plugins/Example/Windows -c Release`。子进程只启动同一可执行文件的固定示例模式。宿主使用 LibVLC，关闭管道后等待子进程正常退出。
- Android 用 .NET Android 工作负载与 API 36 SDK，分别对 `plugins/Example/Android/Source` 和 `plugins/Example/Android/Host` 执行 `dotnet build <目录> -c Release -r android-x64 -p:AndroidKeyStore=False`。用同一开发证书构建，在隔离的 x64 模拟器上依次安装两份签名 APK。测试包 ID 为 `fm.tuanradio.probe.source` 和 `fm.tuanradio.probe.host`。宿主使用 Media3 前台服务和媒体会话。只为测试宿主增加网络权限，明文只允许访问本机 127.0.0.1。正式包不引用这些配置或样例程序。
- 启动 Host，检查本次运行的日志标签 `TuanPluginProbe`。可在刚开始播放时让模拟器熄屏，并在暂停期间对测试源执行 `adb -s <模拟器编号> shell am force-stop fm.tuanradio.probe.source`。用 `dumpsys power` 和 `dumpsys media_session` 核对熄屏期间的系统播放状态。等待重绑和重播后再唤醒。检查同一进程的 PASS 和后续日志，排除延迟崩溃。
- 两端应依次记录登录和歌单、首播、暂停、跳到第 4 秒、续播至第 7 秒、撤权、短授权过期刷新、HTTP 跳转与传输次数、退出停播、取消晚到请求、PASS。Android 另外检查重新绑定。示例账号自动完成模拟确认，不调用任何真实账号接口。

[测试源](Example/ExampleSource.cs)生成 8 秒 440 Hz WAV。仅测试程序认识固定的音频和短授权指令。[实播程序](Example/Probe.cs)用正式适配器、聚合器和播放服务，模拟保留域名 `media.example.invalid` 的预检。测试引擎只将指定曲目、指定占位地址映射到[临时 HTTP 服务](Example/ToneServer.cs)的随机端口和路径。实际播放器经过 302 读取字节流，服务支持 Range。其他地址拒绝播放。服务不从磁盘打开文件，不代理外部资源。

独立实播程序验证播放时钟和回环网络行为。普通宿主的插件媒体请求使用受控 HTTPS 连接，重新打开、拖动或跳转时检查授权时效、会话和域名。Windows 以字节流交给 LibVLC，首版面向可按范围读取的普通音频文件。Android 使用 Media3 自定义数据源。仍需对真实获授权 CDN 和设备实测。

## 协议与宿主

[协议](Protocol/MusicProtocol.cs)采用源生成 JSON 和 UTF-8。Windows 使用小端四字节长度前缀的独占管道，读写中断后需重连。Android 使用 Messenger，验证显式包名、已配对的签名指纹和实际发送 UID。样例服务额外要求与测试宿主同签名。单次消息最多 128 KiB，单页最多 50 条。版本、操作、请求编号和会话代次须匹配。示例开发签名与固定身份不能用于生产配对。

[适配器](../AIRadio.Desktop.Music/Services/Music/Plugins/PluginMusicProvider.cs)采用宿主预先绑定的发布者、包、来源 ID、媒体域名、登录域名及能力上限。握手成功后动态更新音源列表。插件 ID 必须以 `plugin.` 开头。内置源与插件之间不会自动互补取流。

离线联调可将媒体域名声明为保留域名 `offline.invalid`。授权成功时，测试插件返回 `https://offline.invalid/grant/` 后接 32 位十六进制随机标识及短期有效时间。宿主在本地检查格式和时效，显示「离线授权通过」，不解析域名、不访问音频、不启动播放器。该模式仍需用户批准取流权限。授权检查或歌单请求返回需要登录时，宿主撤销旧会话、播放授权和分页，等用户重新登录并主动重试。会员、购买、地区等曲目限制不影响其他曲目的授权。

[通用界面](../AIRadio.Desktop/Views/MusicPluginPanel.cs)按能力显示账号和歌单。打开设置不主动请求账号。扫码二维码由本机生成，轮询有取消与超时。歌单支持累计加载更多、展示同名曲目的版本标签，以及播放接近当前队列末尾时按同一会话代次自动续载后续分页（不提前取流，换号、停用或切换播放上下文立即中止）。点击曲目后以已加载列表建立播放队列，逐首按需取流。切换账号、退出、禁用会让旧授权与在途请求失效。无账号凭据传入宿主。一次授权仅限当前会话、指定曲目与 URL，不持久化，不跨请求复用。插件不参与后台预检、远程诊断、DJ 自动搜索、替代源搜索或仅返回地址的接口。

协议 v1 同时支持可选的词图能力（`Lyrics = 16`、`Artwork = 32`）与音质/版本字段透传：仅当用户明确勾选授权且当前曲目属于该插件原源时，宿主才向该插件请求歌词/翻译（最多 500 行，单段上限 64 KiB）或同 `mediaHost` 的 HTTPS 封面地址（严禁跨源或发送本地曲目，封面下载禁止跨域名重定向且限制 512 KiB）；解析时若插件声明试听标识仍按试听受限处理。

## 清单与管理流程

[清单](../AIRadio.Desktop.Music/Services/Music/Plugins/PluginManifest.cs)、[注册表](../AIRadio.Desktop.Music/Services/Music/Plugins/PluginRegistry.cs)和[连接管理](../AIRadio.Desktop.Music/Services/Music/Plugins/PluginManager.cs)供双端宿主共用。

下面是一份可供测试的 UTF-8 清单。上限为 8 KiB，协议版本为 1，安装版本为递增正整数。能力按位组合，搜索为 1，取流为 2，账号为 4，歌单为 8，歌词为 16，封面为 32。请求账号时还要提供登录域名。清单不接受重复键、未知字段、启动命令或自报信任状态。

```json
{
  "protocol": 1,
  "providerId": "plugin.example",
  "displayName": "Probe",
  "package": "fm.test.probe",
  "version": 2,
  "requested": 3,
  "mediaHost": "media.example.invalid"
}
```

平台接入顺序如下。

1. 每个本地用户配置只创建一个注册表实例。默认策略为空。可预设可信发布者和清单范围。当前双端开启手动配对，用户须从独立可信渠道核对音源 ID、显示名、包标识、域名和能力，并输入发布者证书 SHA-256 指纹。插件不能自行加入允许名单。
2. 平台在启动插件前核验签名、包标识与版本，解析各自清单，隔离无效项。将本轮所有核验成功的安装项一次交给 `Discover`。这是全量快照，缺失项会断开，重复标识、包名或显示名会阻止连接。扫描本身不启动进程。
3. 用户核对当前安装项并明确勾选能力后调用 `Approve`。授权按清单、宿主策略、平台范围、用户选择和握手结果取交集。版本变化须重新确认，低于已确认版本时拒绝。授权文件只含清单、发布者指纹、用户所选能力与启停状态，应保存在宿主私有目录。写入失败会中止现有连接，界面须提示重试，跨重启仍以最后一次成功保存为准。
4. `ConnectAsync` 的打开回调须重新核对安装项与实际对端。将进程或绑定的清理逻辑登记到回调收到的生命周期令牌上。打开与握手共享 5 秒预算。将成功返回的适配器交给宿主音源快照。进程退出时以原实例调用 `Disconnect`，旧实例的延迟通知不会断开替代连接。
5. `SetEnabled` 控制插件启停，`Forget` 删除配对。停用、撤销、安装项消失或替换均使现有会话和临时播放授权失效。重新启用须重新连接。旧音源偏好不能恢复已撤销的实例。

## 自动测试

- `dotnet test AIRadio.Core.Tests -c Release --filter FullyQualifiedName~Plugin`
- `dotnet test AIRadio.Desktop.Tests/AIRadio.Desktop.Tests -c Release --filter FullyQualifiedName~Plugin`
- Windows 进程实测需设置 `TUANRADIO_TEST_PLUGIN` 为自己生成的完整样例包路径，`TUANRADIO_TEST_SIGNER` 为生成时的指纹。

真实平台接入仍待单独核实开放授权后推进。
