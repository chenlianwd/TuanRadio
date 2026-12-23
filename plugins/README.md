# 音乐插件双端验证

[双端重构方案](../docs/plans/2026-12-23-windows-android-music-plugins-design.md)的开发样例。只用合成测试音、虚拟账号和歌单。公开版主程序已移除旧内置网易/酷狗接入，默认注册零个插件且未开放安装入口；历史兼容路径仅用于测试工程。

## 实播复现

**会有短暂的低音量测试音**。程序限制自身播放音量，不修改系统音量。推荐在隔离环境中运行。

- Windows 在仓库根执行 `dotnet run --project plugins/Example/Windows -c Release`。子进程只启动同一可执行文件的固定示例模式。宿主使用 LibVLC，关闭管道后等待子进程正常退出。
- Android 用 .NET Android 工作负载与 API 36 SDK，分别对 `plugins/Example/Android/Source` 和 `plugins/Example/Android/Host` 执行 `dotnet build <目录> -c Release -r android-x64 -p:AndroidKeyStore=False`。用同一开发证书构建，在隔离的 x64 模拟器上依次安装两份签名 APK。测试包 ID 为 `fm.tuanradio.probe.source` 和 `fm.tuanradio.probe.host`。宿主使用 Media3 前台服务和媒体会话。只为测试宿主增加网络权限，明文只允许访问本机 127.0.0.1。正式包不引用这些配置或样例程序。
- 启动 Host，检查本次运行的日志标签 `TuanPluginProbe`。可在刚开始播放时让模拟器熄屏，并在暂停期间对测试源执行 `adb -s <模拟器编号> shell am force-stop fm.tuanradio.probe.source`。用 `dumpsys power` 和 `dumpsys media_session` 核对熄屏期间的系统播放状态。等待重绑和重播后再唤醒。检查同一进程的 PASS 和后续日志，排除延迟崩溃。
- 两端应依次记录登录和歌单、首播、暂停、跳到第 4 秒、续播至第 7 秒、撤权、短授权过期刷新、HTTP 跳转与传输次数、退出停播、取消晚到请求、PASS。Android 另外检查重新绑定。示例账号自动完成模拟确认，不调用任何真实账号接口。

[测试源](Example/ExampleSource.cs)生成 8 秒 440 Hz WAV。仅测试程序认识固定的音频和短授权指令。[实播程序](Example/Probe.cs)用正式适配器、聚合器和播放服务，模拟保留域名 `media.example.invalid` 的预检。测试引擎只将指定曲目、指定占位地址映射到[临时 HTTP 服务](Example/ToneServer.cs)的随机端口和路径。实际播放器经过 302 读取字节流，服务支持 Range。其他地址拒绝播放。服务不从磁盘打开文件，不代理外部资源。

这能检验实际播放时钟和播放器的网络行为。不能证明公网 HTTPS、CDN 重定向和每次重连的安全性，也未验证扬声器输出波形。正式版接入真实媒体之前仍须逐跳校验播放器最终请求，不能仅依赖先前的预检。

## 协议与宿主

[协议](Protocol/MusicProtocol.cs)采用源生成 JSON 和 UTF-8。Windows 使用小端四字节长度前缀的独占管道，读写中断后需重连。Android 使用 Messenger，验证显式包名、同签名和实际发送 UID。单次消息最多 128 KiB，单页最多 50 条。版本、操作、请求编号和会话代次须匹配。示例开发签名与固定身份不能用于生产配对。

[适配器](../AIRadio.Desktop.Music/Services/Music/Plugins/PluginMusicProvider.cs)采用宿主预先绑定的发布者、包、来源 ID、媒体域名、登录域名及能力上限。已握手实例从 Windows 依赖注入和 Android 首次创建宿主的参数进入快照。只有 `plugin.` 前缀可用于试验。内置源与插件之间不会自动互补取流。

[通用界面](../AIRadio.Desktop/Views/MusicPluginPanel.cs)按能力显示账号和歌单。打开设置不主动请求账号。扫码二维码由本机生成，轮询有取消与超时。点击曲目后以当前页建立播放队列，逐首按需取流。切换账号、退出、禁用会让旧授权与在途请求失效。无账号凭据传入宿主。一次授权仅限当前会话、指定曲目与 URL，不持久化，不跨请求复用。插件不参与后台预检、远程诊断、DJ 自动搜索、替代源搜索或仅返回地址的接口。

## 自动测试

- `dotnet test AIRadio.Core.Tests -c Release --filter "FullyQualifiedName~MusicPluginTests|FullyQualifiedName~PluginTrack_"`
- `dotnet test AIRadio.Desktop.Tests/AIRadio.Desktop.Tests -c Release -p:TuanRadioEnableNodeProviders=false --filter FullyQualifiedName~MusicPluginPanelTests`

真实平台、安装与正式配对、升级迁移、词图、完整歌单跨页连播仍需后续实现。
