# Android 独立版（脱离电脑运行）设计方案

> 截至 2026-12-13，Android 独立版处于预览阶段。四页界面、原生网易云与酷狗、云端语音转写、SAF 本地曲库和独立构建流水线均已接入。对话点歌、播放反馈、播客、音源与画像设置、天气、手势及更新提示见 §13–21，音源连接与宿主无设备测试见 §22。真机集中验收和正式签名发布仍待验证，清单见 §10。
> 目标：做出可在安卓手机上独立运行的 TuanRadio（AI DJ、串场、点歌、后台连播），不依赖桌面主机。iOS 不在本方案范围，待 Android 主链路通过后另行评估。

## 1. 目标与非目标

**目标（Android v1）**
- 后台连播、锁屏/通知栏控制、蓝牙耳机按键。
- AI DJ 闭环：云端 LLM 推荐 → 云端 TTS 串场 → 音乐淡出/闪避 → 下一首。
- 音源：纯 C# 音源（酷我、咪咕、OpenSubsonic、Audius、Jamendo、SoundCloud、本地曲库、网络电台、播客 RSS），**加网易云与酷狗（用 C# 原生重写，见 §5.1，作为与 Phase 1 并行的 Track B）**。
- 云端「免费开启」向导（智谱免费模型）。
- 按住说话（云端 STT，需可用的转写配置）。
- 触屏界面：竖屏为主，保留复古电台视觉（时钟舞台、星空、频谱，性能可降级）。

**非目标（v1 不做）**
- YouTube Music（依赖 yt-dlp 子进程，v2 另行评估）。
- 本机 Ollama、本机 Whisper。
- 应用商店上架（先 APK 分发）、iOS、Wear/Auto。
- 桌面端远程控制页（WebRemote）在手机端不启用。
- Android v1 的音源、播客与 AI 服务只走 HTTPS（已经普查确认不支持 HTTPS 的音频流 CDN 域名除外，见 §5.3）。用户自填的仅 HTTP 地址暂不支持。

**预览版音源范围**：当前 [Android 宿主](../../AIRadio.Android/Services/AndroidRadioHost.MusicSources.cs#L13) 提供本地曲库、OpenSubsonic、网易云、酷狗、Audius、Jamendo 和 SoundCloud。设置页可配置私有服务器和开放音源凭据。原目标中的酷我与咪咕因现有搜索接口不可用仍未接入，核查结果见 §22。

## 2. 移植前的桌面端现状（历史基线）

| 项 | 现状 |
|---|---|
| 主工程 | `AIRadio.Desktop`，`net10.0-windows10.0.19041.0`，`WinExe`，RID 仅 `win-x64` |
| 音乐域 | `AIRadio.Desktop.Music`，目标 `net10.0`，当前声明 `win-x64` RID；`ISecureStorage` 接口已抽出，库内仍有 Windows 安全存储和 yt-dlp 进程代码 |
| 播放 | `AudioService`（约 132KB / 3100 行）把「歌单/队列/随机/循环/续播逻辑」与 LibVLC 播放器揉在一起，实现 `IAudioService` |
| 电台续播 | `MainWindowViewModel` 注册换曲回调并触发低水位预排，回调使用 UI Dispatcher 和窗口生命周期令牌 |
| TTS 播放 | 与音乐**独立的第二条通路**：`EdgeTtsService`/`TtsRouterService` 产出 mp3 `byte[]`，由 `AudioService` 用 NAudio `WaveOutEvent` 播放，并有电平监听 `TtsLevelTap` |
| 频谱 | `SpectrumAnalyzer` 基于 NAudio WASAPI loopback，失败回退模拟 |
| 子进程 | Node 音乐代理（网易/酷狗）、`OllamaManagedServer`、yt-dlp、`KillOnCloseJob`（Win32 Job） |
| Windows 专属 | SMTC、任务栏缩略图按钮、托盘、`WindowsSecureStorage`（P/Invoke）、`HardwareProbe`（注册表）、Velopack |
| 注入入口 | `App.axaml.cs` 集中注册约 40 个单例；多数服务已有 `I*` 接口 |
| 视图 | 13 个 axaml + 大量自绘 Control，按桌面大窗口/鼠标设计 |

## 3. 总体架构

```
AIRadio.Core            (net10.0)         无平台依赖：Models、LLM、DJ、推荐、画像、歌单、
                                          电台编排、调度/队列逻辑、TTS 路由与 Edge TTS、歌词、天气、接口定义
AIRadio.Desktop.Music   (net10.0)         现有，音源与账号域（不改命名空间）
AIRadio.Desktop         (net10-windows)   Windows 宿主：现有 UI + Windows 专属实现
AIRadio.Android         (net10.0-android) Android 宿主：入口、前台服务、MediaSession、安全存储、
                                          Media3 ExoPlayer 引擎、系统权限和 SAF
AIRadio.Mobile.UI       (net10.0)         Avalonia 移动视图与移动 ViewModel，消费 Core 状态和命令
```

> 依赖方向为宿主与 UI 引用 Core，Core 可引用 Music。共享 ViewModel 按依赖审计逐项提取。录音、文件选择与界面调度由宿主或 UI 层提供，Core 不依赖 Avalonia。

原则：
1. **桌面端行为零回归**：搬迁、适配和生命周期拆分以原入口的可观察行为为基准，桌面全量测试（2200+）必须保持全绿。
2. **平台能力一律走接口**，由宿主在 DI 中注册实现；Core 不得出现 `Windows`/`Android` 命名空间。
3. **命名空间保持不变**（沿用音乐域拆分的做法），降低 diff 与测试改动。
4. 移动视图单独写，不去「响应式改造」桌面视图。

### 3.1 技术路线决策（2026-12-10，用户确认）
- **语言与 UI**：继续 C#（.NET Android + Avalonia）。共享 DJ、推荐、画像、LLM、队列和音源域，按 S5/S7 结果复用自绘控件。Android 平台能力由 .NET Android SDK 和相应绑定接入。
- **播放引擎**：Android 默认 Media3 ExoPlayer，LibVLC 作备选（理由见 §4.1）。
- **退路**：Avalonia 在输入法/滚动/耗电上不达标（S5/S7）时，先做针对性修复（原生输入框、降帧、虚拟化），仍不达标才评估「Compose 原生 UI 壳 + C# 核心」，且该路线需先单独 Spike（见 §6）。

## 4. 平台抽象清单

| 新接口 | Windows 实现 | Android 实现 |
|---|---|---|
| `IPlaybackEngine`（见 §4.1） | LibVLC（现有逻辑迁入） | **Media3 ExoPlayer**（.NET Android 绑定 `Xamarin.AndroidX.Media3.*`）；LibVLCSharp Android 作备选实现 |
| `ITtsOutput`（播放 mp3 字节、音量、峰值回调、停止事件） | NAudio `WaveOutEvent` | 第二个 ExoPlayer 实例（内存 `DataSource` 读 mp3 字节），见 §4.2 |
| `ISpectrumSource` | WASAPI loopback / 模拟回退 | ExoPlayer `AudioProcessor` 取 PCM 做 FFT / 模拟回退，见 §4.3 |
| `IMediaSessionBridge`（元数据、播放状态、远程命令） | SMTC | 一个 `MediaSession`，发布 Core 播放状态并把系统命令转回 Core，见 §4.1 |
| `ISecureStorage`（已有） | `WindowsSecureStorage` | AES-GCM 加密，密钥保存在 Android Keystore，凭据密文排除于备份 |
| `IAppPaths`（配置/缓存/日志根目录） | `%AppData%` | `Context.FilesDir` / `CacheDir` |
| `IExternalLauncher`（打开浏览器等） | `Process.Start` | `Intent.ACTION_VIEW` |
| `IClipboardService` | Avalonia 剪贴板 | 同左，Android 10+ 需前台读取 |
| `IStartupService` / `IUpdateService` | Velopack | Android 独立检查 GitHub 发布，提示用户手动安装 APK（§21） |
| `IPlatformCapabilities`（哪些音源/功能可用） | 全开 | 关闭 yt-dlp、Ollama、本机 Whisper（含依赖它的播客转写 `PodcastTranscriptionService`）、WebRemote、托盘/缩略图按钮 |

### 4.1 播放引擎拆分（最大的一块重构）

现状：`AudioService` 同时承担「队列语义」与「引擎调用」。

目标：
- `AudioService` 迁入 Core，保持队列、上下文、随机/循环、续播、睡眠定时拦截和恢复语义。另从 `MainWindowViewModel` 抽出电台编排，接管曲终续播、播前串场、低水位预排、播放状态订阅及相应取消令牌。桌面和 Android 宿主各注册一次，界面只订阅状态和发命令。
- `IPlaybackEngine` 最小面：打开媒体定位符及本次请求头、起始位置，支持 Play/Pause/Stop/Seek、音量、倍速和位置/时长快照。提供已起播、缓冲、暂停、停止、完播、失败、编码/码率和直播元数据事件。每次打开关联播放请求代次，快速切歌后丢弃上一代的迟到事件。
- 现有 LibVLC 相关逻辑（含 `MediaHttpOptions`、`MediaCodecNames`、UA/Cookie/Referer 头投递、码率徽标）下沉为 `LibVlcPlaybackEngine`，仅 Windows 使用（Android 保留为备选，不默认启用）。
- **Android 默认引擎为 `ExoPlayerPlaybackEngine`**。Media3 提供会话、数据源和音频处理扩展点，实际包体和 Flyme 后台表现由 Spike 测量。
- 码率/编码展示使用 ExoPlayer 的 `Format`，沿用来源声明值兜底。播放地址刷新与跨源回退由 Core 处理，每次打开都携带对应的播放头。分别验收 UA/Cookie/Referer、换源后的头隔离和真实取流重定向。Android 会话层及播放器保留音源 URI 策略，敏感头限于音源允许的目标，HLS 子请求同样受约束。
- **线程模型**：ExoPlayer 调用经其 Looper 串行执行。Core 使用状态快照和异步命令交接，持歌单锁时不等待 Looper，播放器回调从适配层排队回 Core。契约测试覆盖事件代次、快速切歌、关闭和线程交接。
- **MediaSession 命令**：会话使用 Media3 的 Player 适配层发布当前曲目、队列能力和播放状态。通知、锁屏和耳机的播放/暂停/跳转/切歌经同一套 Core 命令执行，Core 是队列唯一所有者。契约包含插播优先与手动暂停行为。[Media3 默认命令分派](https://developer.android.com/media/media3/session/control-playback#customize-default-player-commands)
- 迁移前先为现有行为补特征测试（队列/随机/循环/插播/续播已有大量用例，作为护栏），迁移后全绿才算完成。

### 4.2 TTS 通路与「闪避」

现状：`AudioService` 在音乐暂停/恢复、TTS 播放中混合管理（`_ttsWasPlayingWhenMusicPaused` 等）。
Android 方案：
- TTS 用独立的第二个播放器实例，音乐音量做淡出/闪避，TTS 结束后淡回；不做 PCM 级混音。
- **音频焦点**由前台播放服务统一管理，音乐和 TTS 播放器均关闭自动焦点。内部串场只调整音乐音量。系统临时抢占时按会话状态暂停或降音量，恢复时核对用户最新意图。永久丢失或用户主动暂停后不自动恢复。音乐结束到下一首之间的 TTS 仍属于同一会话，媒体控制继续对整个会话生效。[Android 音频焦点](https://developer.android.com/media/optimize/audio-focus)
- `RadioSoundFxService`（电台音效）：v1 改为预渲染的短音频资源 + 第二播放器播放，不用实时合成。

### 4.3 频谱

- v1：默认**模拟频谱**（已有回退路径），保证视觉不空。
- 真实频谱：在 ExoPlayer 的 `AudioSink` 链中插入自定义 `AudioProcessor`，旁路读取 PCM 送入现有 FFT 分析（不改变解码/输出路径，不需要录音权限）；需实测高码率/不同格式下的 CPU 与功耗，处理线程与 UI 线程分离。`Visualizer` API 需要 `RECORD_AUDIO` 且在新系统上受限，不采用。

## 5. 难点与决策

### 5.1 音源：网易云与酷狗的 C# 原生化（Track B）

**关键发现：桌面端实际调用的接口很少**，需要移植的不是整个 Node 库，而是下面这个子集（已按 C# 调用点与 `csproj` 的 Content 清单核对）：

| 源 | 桌面实际使用的接口 | Node 侧加密依赖 |
|---|---|---|
| 网易云 | `/search`、`/song/url/v1`（level=exhigh）、`/login/qr/key`、`/login/qr/create`、`/login/qr/check`、`/login/status` | `NeteaseCloudMusicApi` 的 `crypto.js`（约 4KB：weapi 的 AES-CBC 双重加密 + RSA；eapi 的 AES-ECB + MD5）、`request.js`（约 11KB：UA、Cookie、`os`/`appver` 等参数拼装） |
| 酷狗 | `/search`、`/song/url`、`/song/url/auth/merge`、`/playlist/track/all/new`、`/user/playlist`、`/login/qr/key`+`check`、`/login/token`、`/register/dev`、`/user/detail`、`/user/vip/detail`、`/user/verify` 与 `verify_bridge_*`（滑块验证会话） | `crypto-js`（MD5/AES）+ `node-forge`（RSA）；`util/helper.js`（signature/signKey 计算）、`util/request.js`（dfid/mid/clienttime 与头部）、`register_dev.js`（设备注册） |

以上算法在 .NET 里全部有等价原语（`MD5`、`Aes`、`RSA`、`HttpClient`），无需第三方库。

**架构：**
- 在 Music 库引入 `INeteaseApiClient` / `IKugouApiClient`（只含上表接口），现有 `NeteaseMusicService`、`KugouMusicService` 等改为依赖接口，不再关心传输层。
- 两种实现并存：`ProxyXxxApiClient`（现有本地 HTTP 代理，桌面保留，作为对照基准与回退）和 `NativeXxxApiClient`（纯 C#）。Android 只注册 Native；桌面先继续用 Proxy，Native 验证充分后再灰度切换（这样桌面也最终能去掉 Node 依赖，但**不在本期强行去掉**）。
- `LocalProxyTransport`、`LocalProxyResilienceHandler`、`MusicApiServer` 仅与 Proxy 实现绑定。

**验证方法（差分测试，本方案的核心保障）：**
1. **金向量**：用 Node 侧的 `crypto`/`helper` 对固定输入（含固定随机数/时间戳/设备信息）生成加密与签名结果，存成测试夹具；C# 实现必须逐字节一致（网易 weapi/eapi 的 `params`/`encSecKey`、酷狗 `signature`/`signKey`）。
2. **请求级对拍**：把 Native 与 Proxy 的出站请求（URL、头、体）在同一输入下录下来逐项比较，只允许时间戳/随机量不同。
3. **在线冒烟**（需真实账号，手动）：搜索、取播放地址、扫码登录、歌单读取，Native 与 Proxy 返回对比。
4. 凭据存储沿用现有 `MusicAccountStore`/`ISecureStorage`，日志脱敏沿用 `SensitiveDataSanitizer`。

**酷狗的难点单独列出：**
- **设备注册与指纹**（`register_dev`、dfid、mid）：算法可移植，但字段取值与上游版本强相关，固定基线（现为 KuGouMusicApi `1.6.2`/`bcf4b8a`），升级需重做金向量。
- **滑块/风控验证（`verify_bridge`）**：K3 验证用户能否在浏览器或应用内 `WebView` 完成上游验证并回写当前会话。若 K3 未通过，只有从全新安装能够扫码登录并正常连播的账号场景，才算通过酷狗降级验收。遇到上游要求验证时提示并回退到其他源。若干净安装无法建立可播放会话，酷狗未达 v1 门槛。
- **上游风控升级的不可控风险**：接口随时可能变更，两个源都需要保留「自愈/降级」路径（桌面版已有 `SourceHealthRegistry`，复用）。

**YouTube Music**：依赖 yt-dlp 可执行文件，v1 不做，Android 上不出现在源列表（`IPlatformCapabilities` 门控 + `ProviderManifest`）。集成后的 Release APK 验证未注册音源不会触发 Node/yt-dlp 调用。

**合规提示**：网易云、酷狗为非官方接口，侧载分发的法律与封禁风险与桌面版一致，沿用现有免责说明。

### 5.2 语音输入
- 桌面端沿用本机 Whisper。Android 由前台界面触发 `AudioRecord`，生成 16 kHz 单声道 PCM/WAV，录音结束后上传所选转写服务。共享聊天逻辑经录音接口接入，`ChatViewModel` 的 NAudio 录音会话留在 Windows 实现。
- STT 有自己的端点、转写模型和能力配置。已验证支持同一凭据的服务商可默认复用 LLM 的 Base URL 与 Key。首选 OpenAI 兼容 `/audio/transcriptions`，其他端点需显式适配。智谱标准端点用专用模型 `glm-asr-2512`，录音时长按其 30 秒上限截停。免费聊天 Key 的转写权限与计费单独确认。[智谱转写文档](https://docs.bigmodel.cn/cn/guide/models/sound-and-video/glm-asr-2512) · [DeepSeek 转写端点](https://api-docs.deepseek.com/guides/asr/)
- 领取向导照常开通聊天。只有配置了可用转写能力才启用按住说话，首次使用说明录音会上传并按需申请 `RECORD_AUDIO`。权限拒绝、转写未配置或鉴权失败时保留文字输入。页面失去前台时结束或取消当次录音，不从媒体前台服务启动录音。
- 设置页可启用当前智谱标准 API Key，或保存独立的 OpenAI 兼容 HTTPS 地址、模型与 Key。录音最长 30 秒，识别结果放入聊天输入框供编辑确认。离开聊天页或退到后台会取消当次语音输入，临时 WAV 在处理后清理。

### 5.3 后台运行
- `Application` 持有进程级 DI 和可恢复的队列、位置快照。`MediaSessionService` 持有单个活动播放会话及其 Core 编排、两个播放输出和会话令牌。从用户在前台触发的播放操作启动，声明 `mediaPlayback`、`FOREGROUND_SERVICE` 和 `FOREGROUND_SERVICE_MEDIA_PLAYBACK`。Activity 重建时重新附着到已有会话。停止会话时保存快照，取消预排与 TTS，释放焦点、锁和播放器。[MediaSessionService](https://developer.android.com/media/media3/session/background-playback)
- 媒体会话通知享有 Android 13+ `POST_NOTIFICATIONS` 豁免，创建媒体通知渠道并实测拒绝该权限后的播放控制。若后续增加普通通知，再按对应场景申请权限。[通知权限豁免](https://developer.android.com/develop/ui/views/notifications/notification-permission#exemptions) 2026-12-13 复核官方文档，豁免仍然成立，维持不在运行时申请。
- **Doze 与厂商省电**：前台服务和 WakeLock/WifiLock 无法保证换曲网络请求可用。优先在播放期间预排下一组并预先合成串场，按流地址有效期安排取流。串场超时先播可用曲目，网络中断时先用仍可播放的缓冲或本地曲目。耗尽后保存进度。活动会话按有界重试恢复，前台服务已退出时等待用户重新播放。仅在测试证明有收益时持有必要的锁，并随暂停或停止释放。省电白名单引导仅用于实测发现受限的设备。[Doze 限制](https://developer.android.com/training/monitoring-device-state/doze-standby#restrictions)
- **网络**：v1 保持平台明文流量关闭，并在 .NET 请求和 Media3 音频数据源分别落实 HTTPS 策略。
- **HTTPS 可达性普查（须在 K1/K2 与 Phase 2 前完成）**：现有网易、酷狗、酷我、咪咕的取流代码对 `http://` 与 `https://` 流地址一视同仁，没有升级逻辑，这些国内 CDN 常返回 `http://` 地址。需逐源测试：把 scheme 换成 `https` 后是否可达、证书是否有效、重定向是否仍为 HTTPS。**已决策（2026-12-10）：**
  1. 可升级的域名：在取流层把 scheme 升级为 `https`，不放行明文。
  2. 确实不支持 HTTPS 的 CDN 域名：在 `networkSecurityConfig` 的 domain-config 中仅对该域名放行明文（静态白名单，只覆盖已验证的音频流域名）。全局明文始终关闭，不因 CDN 不支持 HTTPS 而放弃音源。
  3. 鉴权信息（UA/Cookie/Referer/Authorization 等请求头）只发给 HTTPS 目标，不得发往白名单明文域名，写入契约测试。
  4. 白名单是静态资源，CDN 域名变化需发版更新；每个源保留「取流失败 → 回退其他源」路径，复用 `SourceHealthRegistry`。
  5. 例外：若某源的 API 请求本身也仅支持明文（不只是流地址），则该源不进 v1。
  6. 用户自填的 `http://` 地址（自建 OpenSubsonic、本地 LLM）仍不支持。用户填写 `http://` 时提示改用 HTTPS。包含明文跳转、HLS 子地址或明文音频地址的在线源不可播放。替换或隐藏仅支持 HTTP 的内置电台，并逐源验收剩余目录。APK 内的 `networkSecurityConfig` 是静态资源，用户配置由应用校验。[Android 网络安全配置](https://developer.android.com/privacy-and-security/security-config)
- 进程退出：持久化队列与位置，用户再次启动应用时恢复为待机态。区分 Activity 销毁、服务停止和进程死亡，后两者的验收需覆盖重新进入与手动播放。
- Android 定期保存会话，在切歌、暂停、编辑队列和退后台时追加保存。重开后可看到原队列、当前曲目和位置，点「续播」后重新解析音源。直播电台重新连接。快照保存稳定音源标识和显示数据，临时播放地址及鉴权头由音源重新生成。

### 5.4 存储与路径
- 审计所有直接取 `Environment.SpecialFolder.*`/硬编码路径的代码，统一经 `IAppPaths`。
- **本地曲库 v1**：通过 `ACTION_OPEN_DOCUMENT_TREE` 选择单个目录，持久化读取授权。Android 适配层经 `ContentResolver` 枚举文档并打开流，用于标签与封面读取。索引保存稳定的本地条目标识与文档 URI，歌单、收藏和恢复快照保存条目标识。[SAF 目录授权](https://developer.android.com/training/data-storage/shared/documents-files#persist-permissions)
- 本地音源解析与播放预检按平台验证可读性。Windows 继续检查文件路径，Android 仅接受当前授权目录中经本地音源解析出的 `content://`，再交给 ExoPlayer。Broker 保持在线源原有 URI 范围，在线来源和导入的任意 URI 无法获得本地文档访问权。授权撤销或文件删除时标记缺失并提供重新授权或重扫入口，保留歌单和收藏记录。

### 5.5 构建与裁剪（AOT/Trim）
- Android Release 默认启用 trimmer（可选 R8）。需排查：ReactiveUI 反射、`System.Text.Json` 是否均使用源生成、`ReactiveUI.SourceGenerators` 产物、Avalonia 编译绑定。
- `TreatWarningsAsErrors` 保持，trim 警告（IL2026/IL3050 等）要逐条处理或标注。
- ABI：`arm64-v8a`（发布）+ `x86_64`（模拟器，开发期）。S0 固定通过验证的 .NET 10 SDK、Android workload、JDK、Android API、Avalonia 和 Media3 包版本。minSdk 26 为候选，下限由绑定包声明及实际安装验证决定。发布 targetSdk 取选定工具链支持并已验证的稳定 API。
- 发布目标 ≤ 100 MB，以签名 arm64 APK 实测为准。使用 16 KB 页的系统镜像验证包内原生库 ELF/ZIP 对齐与冷启动。

### 5.6 UI
- 底部导航分为电台、AI DJ、发现和设置。移动界面通过 Android 宿主调用共享核心，桌面窗口和 ViewModel 留在桌面工程。
- 舞台支持时钟、歌词和星空，复用桌面 `SpectrumRenderer` 绘制模拟频谱。五套配色均支持深浅色，帧率可降至 30、20 FPS 或静态。
- 界面语言：复用桌面端 `AppLanguage`，可跟随系统或手动指定中文 / 英文，DJ 语言随界面语言一起切换，见 §12。

## 6. 分阶段计划与验收门禁

### 执行顺序（评审后调整）

1. **启动 Phase 0 的门禁**：先用独立工程完成 S0、S1、S2、S4、S5、S7，S5/S7 按下文的 UI 退路复验。可并行只读审计 Core 依赖，并开展 K1–K3 的独立音源验证。Spike 使用临时工程，桌面调用点的改动留到验证后。
2. **进入 Phase 2 的门禁**：Phase 0 桌面验证通过后，用一个薄 Android 宿主接入已抽出的 Core 和现有纯 C# 音源，通过 S3。S3 无需依赖正式移动页面或网易云/酷狗接入。
3. **v1 发布门禁**：完成 Phase 2–4 的集成回归。K1、K2 分别决定网易云与酷狗能否纳入 v1。K3 未通过可按 §5.1 降级，仍需通过 K2 的全新安装验收。若 K1 或 K2 未通过，暂缓完整 v1 发布，或另行确认缩减音源范围。S6 失败时保留模拟频谱。

### Phase 0 — 依赖审计与核心拆分（桌面零回归）
1. 建 `AIRadio.Core`，按依赖图自底向上搬迁（Models → 工具类 → LLM/TTS/DJ/推荐/画像 → 队列逻辑）。以「编译通过且不引用 Windows/Avalonia 程序集」为准入。
2. 引入 §4 的接口，Windows 端补实现并在 `App.axaml.cs` 注册。
3. 拆出 `IPlaybackEngine`/`ITtsOutput`，将 `AudioService` 与电台编排迁入 Core。先跑通桌面原入口，通过无 UI 的 Core 测试验证曲终、插播、睡眠定时、预排和串场被打断的语义。
4. Music 保持 `net10.0`。把 Windows 凭据和进程实现留在桌面平台边界，审计当前固定的 `win-x64` RID 与 NuGet 锁文件，验证 Android 还原及 Windows 双变体构建均正常。
5. `AudioService` 拆分期间在**独立分支**进行，并与桌面功能开发约定冻结窗口（或频繁合并主线），避免大文件长期冲突。
- **门禁**：Core 与 Windows 测试见 §7。桌面 Release 双变体构建 0 警告 0 错误，现有行为用例保持通过，并完成播放、DJ 串场、频谱和 SMTC 的 Windows 实机冒烟。

### Phase 1 — Android 可行性验证（S3 在 Phase 0 后执行）
| Spike | 验证内容 | 通过标准 |
|---|---|---|
| S0 工程脚手架 | .NET 10 Android workload + Avalonia.Android 11.3.9 + 同版本的 `Xamarin.AndroidX.Media3.*` 绑定包，验证 SkiaSharp 与 AndroidX 传递依赖 | 记录锁定的工具链和包版本。arm64 Release APK 可安装，魅族 20 冷启动并实际播出一段音频 |
| S1 后台播放 | `MediaSessionService` + ExoPlayer + 最小插播队列。默认省电设置和强制 Doze 下，在熄屏换曲时用探针发起新的 HTTPS 请求，覆盖 .NET HttpClient 和 Media3 取流 | 默认省电设置下熄屏连播 ≥ 60 分钟，期间发生新请求。销毁/重建 Activity 后仍可播。锁屏、拒绝通知权限、蓝牙耳机走同一队列。强制 Doze 或 Wi‑Fi/蜂窝切换后记录新请求成败，受限时按 §5.3 继续播可用曲目，网络恢复后验证续播 |
| S2 TTS 闪避 | 第二播放器播 Edge TTS MP3，与音乐共用系统音频焦点 | 淡出/淡回无爆音。覆盖串场中来电、其他应用抢占、手动暂停及取消串场。恢复焦点后仅恢复仍有效的播放意图 |
| S3 电台闭环 | 薄宿主接入 Core。云端 LLM 推荐 → 纯 C# 音源解析 → TTS 串场 → 播放 → 低水位预排 | 默认省电下熄屏连续 ≥ 10 首含 ≥ 3 次串场，中途销毁 Activity 并确认销毁后仍发出新请求。网络受限时走 §5.3 的降级与恢复路径 |
| S4 基础 Release 裁剪 | 最小工程开启 Release 裁剪，走真实 Avalonia 启动、Media3 回调和 JNI 绑定 | 以安装后的 APK 执行上述路径，无裁剪或链接导致的运行错误。业务、存储与可选依赖在 Phase 2 集成后验收 |
| S5 视觉性能 | 星空/频谱/时钟舞台在中低端机 | 目标机型（建议骁龙 6 系/8GB 以内）稳定 ≥ 30fps；记录功耗，必要时降级 |
| S6 真实频谱 | `AudioProcessor` 旁路取 PCM 做 FFT | 不引入卡顿/断音，功耗增量可接受；否则维持模拟 |
| S7 输入法与滚动 | Avalonia 在 Android 上的中文输入法（聊天框、设置里的 Key 粘贴框）、长歌单滚动、深浅色切换 | 魅族 20 与中低端机均无输入错位/丢字/卡顿 |
| K1 网易云原生 | 固定输入对照验证。真机从全新安装扫码、搜索并取流 | 对照一致并通过 HTTPS 播放，有对应权益的账号验证 exhigh。应用运行无需桌面代理 |
| K2 酷狗原生（取流） | 设备注册、搜索、取流、歌单读取、登录态恢复，Android 真机 | 对照一致。从全新安装完成扫码、HTTPS 连播及重启后登录态恢复，无需预置桌面凭据 |
| K3 酷狗验证桥 | 用户在 Android 完成上游要求的验证并回写会话 | 验证后恢复取流。失败时按 §5.1 验证降级路径 |

- **S1 媒体兼容性**：用受控样本验证 HTTPS 音频中的 UA/Cookie/Referer、换源隔离及重定向，确认编码与码率能读取或正确兜底。验证 ICY 元数据、HLS/AAC 电台和播客倍速。通过 Media3 控制入口验证 TTS 过渡期间的暂停和切歌。
- **S1 实现进度**：独立原型已接入后台播放服务、共享队列、系统媒体控制、HTTPS/HLS 播放及断网恢复。复审后，暂停和系统停止都会取消旧重试，手动续播或稳定播放后可重新获得重试机会。网络流优先使用内嵌曲名，播放服务记录 Media3 取流与换曲时的 .NET HTTPS 探针结果。音源级请求头使用受控样本随音源接入验证，串场过渡随 S2 验证。[原型构建与验收说明](../../scratch/AIRadio.Android.Spike/README.md)
- **S2 实现进度**：后台服务持有音乐与串场两个播放器，共用一份系统音频焦点。提供离线语音与在线 Edge TTS，MP3 从内存播放。复审后，串场结束或取消时按最新设定恢复音量，页面可从服务读取合成、播放和失败状态。临时抢占会取消串场并暂停音频输出，已有的音乐取流重试沿用原定延迟和次数。焦点归还时仅恢复尚未撤销的音乐播放意图。永久抢占、手动暂停、停止、耳机断开或重试耗尽会清除意图。原型手动触发，自动曲间编排在 S3 验证。[原型构建与验收说明](../../scratch/AIRadio.Android.Spike/README.md)
- **S4 实现进度**：独立原型在 Release 启用部分裁剪和告警检查，裁掉设计器组件。复审后，签名 APK 必须与本次构建的签名前包内容一致，并核对应用 ID、版本号、启动 Activity、Mono 启动 Provider 和运行库、媒体前台服务、音频资源、HLS 及 ELF/ZIP 16 KB 对齐。JNI 检查对照裁剪后程序集、类型映射和签名 APK 的 DEX 方法定义。Avalonia 11.3.9 Android 无障碍层的反射裁剪告警仍显示，随 S7 用 TalkBack 验证。集中验收时用同一 APK 验证安装、启动、实际播放和运行时回调，再用 16 KB 页镜像复测安装与冷启动。[原型构建与验收说明](../../scratch/AIRadio.Android.Spike/README.md)
- **S5 实现进度**：原型顶部接入复古时钟舞台、星空粒子层（复刻桌面 55 颗上升星光与 16 档预分配画刷桶）及复用桌面 `SpectrumRenderer` 的 32 频段模拟频谱（覆盖全部 8 种风格 + `off`）。内置 4 档性能降级开关（60 FPS / 30 FPS / 20 FPS 24★ / 静态关闭）、星空独立开关与基于真实 `Render()` 回调的帧率采样器（FPS、均/P95 帧耗时、`<30 FPS` 占比、`BatteryManager` 只读电量与电流 mA，`TuanRadioS5` 日志输出），退后台或切页自动挂起视觉渲染定时器。构建后校验已升级为零依赖 `.NET 10` 工具（`VerifyReleaseApk`）。[原型构建与验收说明](../../scratch/AIRadio.Android.Spike/README.md)
- **S7 实现进度**：原型新增顶部双页切换与 `SoftInput.AdjustResize` 软键盘避让，S7 页覆盖中文聊天输入法、API Key 粘贴框（含掩码与前台剪贴板读取）、300/800/1500 条带中文搜索与全屏折叠开关的虚拟化长歌单、深浅色/跟随系统运行时切换，以及带无障碍名称的开关、复选框与列表选中态（直击 S4 `Avalonia.Android` 无障碍反射裁剪告警）。已通过完整裁剪与 JNI 校验并产出合体 APK（`TuanRadio-Android-S7-arm64.apk`）。[原型构建与验收说明](../../scratch/AIRadio.Android.Spike/README.md)
- **Track B 离线与 HTTPS 普查进度**：已在独立目录 [scratch/AIRadio.NativeProviders.Spike](../../scratch/AIRadio.NativeProviders.Spike/README.md) 完成网易云（对齐 `NeteaseCloudMusicApi 4.32.0`）与酷狗（对齐 `KuGouMusicApi 1.6.2` / `bcf4b8a`）纯 C# 加密、签名、请求构造、客户端原型与 `StreamTransportPolicy`（鉴权头不发明文契约），36 条差分与契约测试全通过（0 警告 0 错误，启用 Trim 分析器）。实网 HTTPS 普查已落地 [2026-12-11-android-https-reachability-survey.md](2026-12-11-android-https-reachability-survey.md)：酷狗全部 12 个 API 端点均可走 HTTPS（`login_token` 改经 `https://gateway.kugou.com/v5/login_by_token` + `x-router: login.user.kugou.com` 规避单层通配证书校验失败；`song_auth`/`user_verify` 直连 HTTPS 200）；Swiss Radio 3 个内置电台查明存在 302 降级 HTTP 并找到纯 HTTPS 直连路径；3 个旧 HTTP 内置电台（`live.cri.cn` 等）已标记替换/隐藏。
- **Phase 0 依赖审计进度**：只读依赖审计与 5 步拆分蓝图已落地 [2026-12-11-phase0-core-migration-blueprint.md](2026-12-11-phase0-core-migration-blueprint.md)（45+ 核心服务零平台耦合、11 处硬编码路径中 6 处共享路径收敛 `IAppPaths`、`AudioService` 与 `MainWindowViewModel` 编排拆分边界、`AIRadio.Desktop.Music` 解耦清单、83 个测试文件可迁 `AIRadio.Core.Tests`、10 个业务 `JsonSerializer` 反射点排雷）。
- **S5/S7 不通过的退路（UI 技术路线，分两级）**：
  1. 先做针对性修复：输入框改用 `NativeControlHost` 嵌入原生 `EditText`（解决输入法问题）、降低动画帧率/粒子数、虚拟化长列表。
  2. 仍不达标才考虑「Kotlin/Compose 原生 UI 壳 + C# 核心」。**该路线本身的可行性尚未验证**（C# 核心如何以库形式被 Kotlin 调用：.NET Android 库 + JNI 桥，或 NativeAOT；.NET 10 对 Android NativeAOT 仍属实验性），启用前必须单独做可行性 Spike，不预先投入。
- **测试设备**：魅族 20（Flyme，记录当前版本）和一台中低端机。S1/S2 验证两台目标机，S5/S7 也需双机通过。模拟器覆盖最低支持 API、16 KB 页镜像及两台真机未覆盖的新版本前台服务限制，后台可靠性以真机为准。

### Track B — 网易云/酷狗原生化（独立验证与 Phase 1 并行）
1. 用现有 Node 代码从合成输入生成对照片段和夹具。独立工程先跑 K1、K2，再验证 K3。记录全新安装的扫码路径及是否需要另一部设备，凭据与真实会话数据不进入夹具。
2. 独立验证达到源对应的门槛后，再抽 `INeteaseApiClient`/`IKugouApiClient` 与 Proxy 实现并接入 Android。桌面保留 Proxy。更新 `providers-manifest.json` 核对与精简构建门禁，分别记载 Node 代理版本和移植基线。
- **门禁**：集成后复跑对应 K 项真机验收、差分测试和 Windows 双变体回归。K3 的降级及 v1 音源范围按本节执行顺序的发布门禁处理。

### Phase 2 — 功能接入
`AIRadio.Android` 宿主 + 安全存储 + `IAppPaths` + 云端 STT + SAF 本地曲库 + 平台能力门控 + 向导（仅云端路线）。用简单测试界面走 §7 的功能入口，Phase 3 再切正式页面。
- **门禁**：安装集成 Release APK，验证 DI 启动、配置和凭据读取、歌单及曲库索引读写、音源解析、DJ 请求和聊天。修复所用业务类型的裁剪及 JSON 序列化问题，验证无 Node/yt-dlp/Whisper/Ollama 的调用与随包资源。逐源实测 HTTPS 音频及重定向请求，完成 §7 的功能回归。

### Phase 3 — 移动 UI
- 四页导航、主题与舞台滑动切歌已接入。真机检查安全区、键盘避让、横滑与竖向滚动的区分、英文排版和无障碍文本缩放。
- 下拉歌词、自定义主播与角色卡、对模型已发指令的否定句拦截，留待集中验收后评估。
- **门禁**：目标机型上无布局溢出；字体缩放到 1.3× 仍可用。

### Phase 4 — 加固与发布
- 已接入诊断日志分享（§14）与进程重建后的待机恢复（§11）。真机复测权限拒绝、恢复和熄屏跨曲，再根据系统省电限制决定引导内容。
- 普通分支构建校验并上传测试 APK。正式签名和 GitHub Release 草稿由 `android-v*` 标签触发，密钥不入库。仍需验证标签发布流程、同签名覆盖安装保留数据和 16 KB 页设备安装运行（§10）。

## 7. 验证策略

- **单元测试与 CI**：现有测试工程为 `net10.0-windows10.0.19041.0`，保留 Windows 双变体门禁。将可迁移的业务用例、假引擎和事件契约放入独立 `net10.0` 的 Core 测试工程。桌面 CI 显式构建桌面项目或桌面解决方案筛选器。Android 作业单独还原并构建 Android 项目（安装锁定的 .NET Android workload、JDK 与 SDK），另跑 Core 测试。
- **平台适配层**：Core 测试直接编译 Android 宿主的业务分部，覆盖范围和替身见 §22。Activity、真实权限弹窗、Media3、前台服务存活和界面布局仍需真机验证。
- **手工回归**：Phase 2 用测试界面，Phase 3–4 用正式界面。冷启动、免费向导、搜索点歌、AI 聊天点歌、DJ 串场、熄屏按 S1/S3 验收、来电打断、蓝牙切歌、睡眠定时、杀进程后待机恢复。SAF 跑目录选择、搜索、封面、收藏、重启播放，分别模拟删除文件与撤销授权。STT 从免费向导开始验收，覆盖转写可用与仅文字两条路径。
- **负面用例**：权限拒绝、凭据不支持 STT、录音到达时长上限、无网络、网络切换、LLM 过载（复用现有分类与重试）、TTS 超时、HTTP 地址或重定向被拒。
- 涉及变体分支的新测试，**精简变体与完整变体各跑一遍**（历史教训）。

## 8. 风险登记

| 风险 | 等级 | 对策 |
|---|---|---|
| `AudioService` 拆分与电台编排（自 `MainWindowViewModel` 抽出）引入桌面行为回归 | 高 | 先补特征测试，再迁移；电台编排抽取单独成步并有无 UI 的 Core 测试；逐步搬迁，小步提交（提交须经用户确认） |
| 网易/酷狗/酷我/咪咕的流地址常为 `http://`，v1 HTTPS-only 策略可能直接导致不可播 | 高 | 见 §5.3「HTTPS 可达性普查」的已决策方案：能升级则升级，确实不支持的流域名做限定明文白名单，鉴权头不发明文；K1/K2/Phase 2 逐源验收 |
| 国产 ROM 或 Doze 限制后台进程和网络 | 高 | S1 先测跨曲新请求，S3 再测真实预排与串场，按 §5.3 验收降级和恢复 |
| Media3 ExoPlayer 的 .NET 绑定不稳定或版本滞后 | 中 | S0 先锁定可运行的依赖组合。启用 LibVLCSharp Android 备选前复验 S0–S2，重新核对包体 |
| Avalonia 在 Android 的输入法/滚动/耗电不达标 | 中 | S5/S7 双机验证；先做针对性修复，再评估 Compose 原生壳（该路线需单独 Spike，见 §6） |
| trim/反射导致运行期问题 | 中 | 独立工程通过 S4 后，集成 Release APK 复测业务序列化、绑定与启动 |
| 星空/频谱在低端机卡顿 | 中 | 性能档与自动降级 |
| ViewModel 对桌面类型耦合超预期 | 中 | Phase 0 用编译暴露，必要时先做小型接口化 |
| 云端免费模型平台过载 | 低 | 已有分类/重试/备选型号，复用 |
| 网易/酷狗 C# 原生化后上游接口/风控变更 | 高 | 金向量 + 差分测试守住当前行为；`SourceHealthRegistry` 降级回退；固定上游基线并记录升级流程 |
| 酷狗验证桥在 Android 上无法落地 | 中 | K3 失败后验证干净安装的可播放范围，无法完成登录和起播时按 v1 发布门禁处理 |
| 魅族 20 性能过强，掩盖低端机问题 | 中 | S5/S7 要求两台机器都通过（已有中低端机） |
| Phase 0 大重构期间与桌面功能开发冲突 | 中 | 独立分支 + 冻结窗口/频繁合并；先 Spike 后重构，降低无效投入 |
| Compose 原生壳退路本身未经验证 | 中 | 先走 `NativeControlHost` 等针对性修复；启用前单独 Spike |
| 16 KB 内存页设备的原生库对齐问题 | 中 | S0/S4 检查原生依赖，Phase 4 用 16 KB 页镜像验收签名 APK |
| ExoPlayer 线程模型与 `AudioService` 锁交互导致死锁/卡顿 | 中 | 契约测试约束事件线程；S1 做压力切歌 |

## 9. 待用户决策

已决策（2026-12-10，用户确认）：
1. v1 **包含网易云与酷狗**，通过 C# 原生重写实现（§5.1）；YouTube Music 不在 v1。
2. 云端 STT 优先复用 OpenAI 兼容配置，复用条件与未配置时的体验见 §5.2。
3. 分发仅用 GitHub Release 侧载 APK。
4. 测试真机：魅族 20（Flyme）。
5. 已决策：音源 CDN 不支持 HTTPS 时，不放弃音源，而是对已验证的流域名做限定明文白名单（鉴权头不发明文，全局明文保持关闭），见 §5.3。
6. 同仓库新建 `AIRadio.Core`。

仍待确认：
- 魅族 20 当前 Android 与 Flyme 版本。
- 中低端机的型号与 Android 版本（用户确认有，待记录）。
- 酷狗/网易的真实测试账号（含需要触发风控验证的场景）由用户在 Spike 阶段手动配合。

## 10. 集中验收和发布

从待验收提交重新生成签名的 arm64 Release APK，记录提交号、APK 的 SHA-256、设备型号、Android 与系统版本。两台设备使用同一份包。§11 记录的旧验收包不含后续修复。

1. 魅族 20 验证全新安装、冷启动与实际出声、默认省电策略下熄屏跨曲、AI DJ 串场闪避、锁屏和蓝牙按键、手动暂停后保持暂停、来电与网络切换。用真实账号走 K1/K2 全新安装扫码、HTTPS 搜歌连播和重启登录恢复。遇到酷狗上游验证时按 K3 记录。
2. 从免费向导启用文字聊天，再单独启用语音转写。覆盖普通话、30 秒自动截停、编辑识别结果后发送、拒绝麦克风、无转写权限、退后台取消和断网。确认当前账户的智谱转写权限与用量。
3. 在发现页选择含子目录的音乐目录，检查标签、封面、分页和本地搜索。从父目录改选子目录，确认同一首歌的收藏和播放权限仍有效。连续点播两首歌时以后点的为准。让队列自动播到下一首，重启后检查「播放上次的本地歌曲」。分别在文件选择器打开期间和扫描期间测试进程重建。删除歌曲或撤销目录授权后复测，重新授权并重扫。
4. 中低端机复测播放、视觉降级及功耗、中文输入和列表操作。两台设备覆盖深浅色、1.3 倍字体和 TalkBack。16 KB 系统镜像验证安装、冷启动及实际出声。
5. 发版前核对 `versionCode` 递增以及同一应用 ID、同一签名覆盖安装时的数据保留。推送经确认的 `android-v*` 标签后，[Android 流水线](../../.github/workflows/android.yml) 会构建、签名并校验 APK，生成 GitHub Release 草稿。签名使用仓库配置的 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS` 和 `ANDROID_KEY_PASSWORD`。
6. 将本地歌、在线歌曲和重复曲目放入同一队列，在中间曲目的非零位置结束应用进程。重开后检查顺序、当前曲目和位置，并等待确认没有自动出声。点「续播」后从该位置开始，并正常切到下一首。另测播放过直播后重连、播客续播、初次播放前的空当前曲目，以及本地曲目被删或撤权后保留队列并提示。
7. 界面语言：系统语言为英文的手机首次启动即为英文界面，DJ 用英文回复和串场。设置页的语言 chips 即时切换，DJ 语言跟着变，已有气泡不变。跟随系统时改系统语言，回到应用后跟着变。手动指定且与系统语言不同的冷启动，不先闪另一门语言。较窄屏幕上底部导航和快捷操作的英文不被截断。
8. 对话点歌：分别让 DJ 放一首歌、来五首某位歌手的歌、暂停、继续、下一首、再推荐一首、换成安静一点的。气泡里不出现 JSON 控制块，点播的歌按顺序播出来，第一首不用等整组搜完就开始。点歌期间在发现页另选一首，剩下的不再追加。让 DJ 定时 30 分钟后停、关掉语音、打开随机，电台页的定时按钮和随机按钮跟着变，关掉语音后当轮回复不再读出来。让 DJ 调音量这类改不了的设置时，回复下面有请在界面上手动调整的提示。
9. 诊断日志：设置页点「分享诊断日志」，系统分享面板出现，内容是最近的运行记录。播放几首歌后从最近任务里划掉应用再重开，之前那几首歌的记录还在分享出来的日志里。
10. 本地点歌与设置现值：没配大模型时在对话页分别说「放一首晴天」「来五首周杰伦的歌」「换一首」，都照做；说一句闲聊里顺带提到歌名的话（如「我昨天听了稻香」），不切歌。裸歌名搜索期间确认发送按钮与快捷提示不可重复触发，手动另选歌曲后不出现过期的点播承诺。配好大模型后问 DJ 现在定时多久、随机开了没，回答与电台页上的状态一致。
11. DJ 反馈行与歌曲故事：电台无待播歌曲时点不喜欢、换安静一点、换燃一点，确认立刻换歌、DJ 卡片上有回应。队列有待播歌曲时，调氛围应保留队列，从下次推荐生效，不喜欢仍切歌。直播和播客不显示反馈行。点再来类似不打断在播曲目。点讲讲这首歌，气泡里出现故事并朗读，等待期间连点不出两段；没配大模型时提示去开启。
12. 播客：在播客页给单集点「AI 速读」，状态行先显示正在生成，写完换成结果，正文进气泡并朗读。没有文字简介的单集提示做不了。电台页的播客行点 −15s、+30s 和倍速，确认只对播客生效，换一集和重启后倍速保持。
13. 设置页的音源与收听画像：关掉一个音源、挪动顺序，回到发现页搜歌，确认顺序与启停生效；关最后一个时提示至少保留一个。停用本地曲库后检查仅搜本地、本地收藏与上次播放入口，确认本地队列不向在线音源回退。在线曲目入队后关闭其音源再切歌，确认旧直链不再播放。换源策略三选一后各试一次跨源回退。收听画像卡片里移除一条不爱听的歌，确认 DJ 不再回避；开启「从聊天归纳性格」，在 AI 可用时聊满 8 条或点重新归纳，确认性格印象出现。关闭后重启，确认印象消失且听歌偏好仍在。
14. 滑动、天气与更新：在舞台上左右滑动切歌，竖向滑动仍是滚动页面，斜着滑以横向为主时算滑动，舞台右上角的按钮照常点按。开台与串场里 DJ 能聊到当地天气，断网时不提天气也不报错。有 `android-v` 新版本时电台页出现更新横幅，点「去下载」打开发布页；关掉后这个版本的横幅不再出现，设置页仍显示有新版本；断网时点「检查更新」如实提示查不到。

15. 音源连接：从设置页为 OpenSubsonic 配置可信的 HTTPS 服务器，验证错误密码、正常连接、搜索、首播、拖动与切歌。分别填写 Jamendo Client ID 和 SoundCloud Client ID / Client Secret，验证各自的搜索与播放。重启后无需重新填写。停用后保存凭据不会自动启用。清除后重启，确认已清除的音源不再出结果，队列不会直接复用旧播放地址。检查分享的日志和普通设置文件没有密钥或私有服务器鉴权参数。

16. 循环、队列、否定句、收藏、天气城市、深浅色与画像开关：电台页点「循环」四档循环，队列播完的行为与档位对应，重启后档位保持。队列里上移、下移、移除各试一次，正在播放的那一首没有这三个按钮，挪动时不打断播放。搜歌结果点「插播」，当前曲播完先播它。对 DJ 说「别放晴天了」，它点的还是《晴天》时不切歌，回复下面有提示；它换成别的歌照常；说「别放这首歌了」同理。说「别放周杰伦的歌了」，它点周杰伦的歌时不切歌，点别人的歌照常；说「别放音乐了」，它点什么歌都不切。说「放一首晴天」照常。在线歌曲点心形收藏，「收藏」列表里最近收藏的在前，重启后仍在；点播一条已下架的收藏有提示。设置页搜城市并点选，回到电台页让 DJ 聊天气，说的是所选城市；恢复自动定位后回到网络位置。深浅色选「跟随系统」，改系统深浅色后界面跟着变；选「浅色」后系统再变不影响；覆盖安装后原深浅不变。关闭「学习我的口味」，听几首歌后重启，画像卡片说明已关闭；重开后继续记录。点「全部移除」，不爱听的歌清空。

## 11. Android 播放会话恢复 Review 交接（已修复，待真机验收）

会话恢复已实现：快照保存队列、当前曲目和最近播放位置，冷启动恢复到待机，显式续播才重新解析音源。审查用假播放引擎核实的 3 条回归路径已于 2026-12-13 修复，会话恢复相关测试共 13 项通过。

1. **P2 冷启动太早按「上一首」会覆盖已有快照（已修复）。** 原因是主控、迷你播放栏和 MediaSession 的部分播控指令直接调用核心。在快照加载完成前调用 `Previous()`，空队列上没有实际切歌，但播放意图版本已推进，随后 `TryRestorePlaybackSession` 返回 `false`，加载结束安排的保存用空队列覆盖了旧快照。现在播控命令统一经[会话闸门](../../AIRadio.Core/Services/PlaybackSessionGate.cs)进入核心：恢复完成前到达的命令排队，加载结束后在主线程按到达顺序放行，「续播」记下选曲版本这一步也在队列里。恢复完成之后到达的停止或切歌照常生效。加载期间用户自己选歌的入口不走闸门，恢复仍然落空，以用户操作为准。回归 `PlaybackSession_TransportCommandBeforeSnapshotLoads_WaitsForRestore` 用可控的延迟加载复现；`PlaybackSession_StopOrSelectionBeforeSnapshotLoads_IsNotOverriddenByRestore` 钉住核心一侧的约定：恢复之前已经到达核心的停止或选歌不被恢复覆盖。入口见 [Android 宿主](../../AIRadio.Android/Services/AndroidRadioHost.PlaybackSession.cs#L167)、[系统播控](../../AIRadio.Android/Services/TuanRadioMediaService.cs#L166)和[核心恢复](../../AIRadio.Core/Services/AudioService.PlaybackSession.cs#L55)。§22 已覆盖宿主恢复期间的播控顺序与显式续播，系统按钮和服务生命周期仍需真机验证。
2. **P2 关闭循环时，末曲播完后可能恢复已耗尽的队列（已修复）。** 原因是自然完播先发出 `Ended` 并触发保存，约 100 毫秒后才清空队列，清空没有发出新的保存通知。实测两首曲目的队列播完后，最后一次通知对应的快照仍有两首。现在核心在播放队列内容被改动时（加入或清空，含播完耗尽后的清空）发出 `PlaybackQueueChanged`，Android 宿主订阅后保存快照。回归 `PlaybackSession_ExhaustedQueueIsClearedInTheSavedSnapshot` 让保存在清空前消费 `Ended` 通知，确认随后会写下空队列，重开也不会恢复旧队列。入口见 [Android 保存触发点](../../AIRadio.Android/Services/AndroidRadioHost.PlaybackSession.cs#L28)和[核心队列耗尽分支](../../AIRadio.Core/Services/AudioService.cs#L1844)。
3. **P3 恢复到待机后，「上一首」在应从头重播时仍使用断点（已修复）。** 已播超过 3 秒时，「上一首」原本从头重播当前曲。恢复到待机后重播的仍是快照里的当前曲目实例，带着恢复断点。现在显式重播前丢弃断点，点「续播」仍使用保存位置。回归 `PlaybackSession_PreviousReplaysFromStartWhilePlayResumesSavedPosition` 用同一份快照分别验证这两个入口。入口见 [上一首处理](../../AIRadio.Core/Services/AudioService.cs#L1375)和[播放请求的起始位置](../../AIRadio.Core/Services/AudioService.cs#L2200)。

验证（SDK 10.0.404，与 CI 一致）：桌面精简变体 Release 构建 0 警告 0 错误，Core 全量 713 通过，桌面全量 1630 通过 / 1 跳过 / 0 失败。Android 工程用默认的 SDK 11.0.101 编译通过，0 条 `IL2026`。

当时的本机构建记录：旧验收包（SHA-256 `1b289faa` 开头）通过了 v2/v3 签名和 16 KB 对齐校验，但生成于修复前。本机 SDK 10.0.404 缺少对应的 Android workload（`NETSDK1147`），在 Android 工程目录外使用 SDK 11 还原会改变 ILLink 锁定版本。复测应使用 §7 的锁定工具链，按 §10 核对新包。后续 SDK 11 编译结果见 §21。

## 12. 界面语言（跟随系统 / 中文 / English）

原计划漏了本地化：Android 界面文案全部写死为中文，宿主给 DJ 的语言也写死为中文。2026-12-13 按用户决定补齐，复用桌面端语言表，语言既可以跟随系统也可以手动选择，DJ 语言随界面语言一起切换。

- **语言三态**：[`LanguageModes`](../../AIRadio.Desktop.Music/Services/LanguageModes.cs) 把设置解析成 zh/en，放在音乐类库里供无头测试。手动指定优先；跟随系统时取系统语言列表里第一个受支持的中文或英文，都不支持时回落中文。
- **设置与驱动**：`language_mode` 存进 `android-settings.json`，默认跟随系统，旧设置文件没有这个字段时行为不变。宿主创建时在主线程同步读出偏好文件，立即应用语言和音源设置，读取失败时后台重试，再注入界面线程编组并定下界面语言（核心的睡眠定时服务会订阅语言变化通知），所以手动指定的语言赶在界面构建和 DJ 首次上岗之前就已生效；之后在设置读出之后（预读失败时的兜底）、回到前台和设置页切换时重新解析。语言确实变了，DJ 按新语言重新初始化：回复、串场、欢迎语和无大模型时的兜底台词随之切换。DJ 的聊天记忆和串场记忆会清空，在播曲目等环境快照保留，这与桌面端切语言一致；界面上旧语言的最后一句台词一并清掉。
- **人设按语言现取**：DJ 的人设与简介在组装时按当前界面语言从预置主播的双语字段里取，不读缓存字段。缓存字段要等显式重排才跟随语言，而首次启动时语言在宿主构造函数里就已定下，不会经过「语言变化」那一步；读缓存会让英文界面的 DJ 带着中文人设上岗（第三轮 review 发现并修复）。
- **音色**：英文模式沿用主播默认的中文音色。英文音色读中文台词会返回空音频（2026-12-04 实测），英文串场里又会出现中文歌名；桌面端默认也是如此。Android 没有音色选择器，这次没有新增。
- **界面文案**：沿用 `AppLanguage.T(中文, English)` 的内联写法。构造时写死的静态文案经 [`UiLabels`](../../AIRadio.Android/UI/UiLabels.cs) 登记取词委托，由外壳在语言变化时调各页的 `ApplyLanguage` 整批重跑；动态文案在赋值处取词。队列、电台列表和播客订阅这些按数据生成的行在切换后重建。一次性的搜索结果、已加载的单集，以及操作发生时生成的结果提示（登录结果、测试连接结果等）保留当时的语言，下次操作后更新。
- **界面之外**：大模型失败文案经 `ApiFailureLocalization` 按当前语言重建；转写失败文案（核心里只有 Android 在用）改为双语；搜歌结果里的音源名经 `MusicSourceName` 取词；自定义电台的歌手一栏按当前语言取词，不再直接显示存储的中文标签。
- **入口**：设置页「主题外观与视觉性能」卡片里的三个 chips。

测试新增 28 项。`LanguageModesTests` 26 项，其中手动优先于系统语言一条做过变异验证（去掉该分支恰好 3 条变红）。`Initialize_SwitchingLanguageAtRuntime_ReplacesPersonaAndLanguageRule` 钉住 DJ 运行中切语言后系统提示词换语言且无旧语言残留，这是宿主依赖的契约（把核心里按语言选提示词的判断废掉后它随 3 条既有英文用例一起变红）。`FormatFailure_FollowsInterfaceLanguage` 覆盖转写失败文案随界面语言变化。界面语言切换时序仍需真机验收。实现后重新清点 Android 工程，含汉字而没有经过 `AppLanguage` 的代码行只剩注释、有意保留的中英对照（配色名、快捷提问）、语言名「中文」和自定义电台的存储标记。

验证（SDK 10.0.404，与 CI 一致）：桌面精简变体 Release 构建 0 警告 0 错误，Core 全量 741 通过，桌面全量 1630 通过 / 1 跳过 / 0 失败。Android 工程用默认的 SDK 11.0.101 编译通过，0 条 `IL2026`，`packages.lock.json` 未改动。切换时序对照代码走查了五条路径：全新启动、设置页切换、手动指定语言的冷启动、系统语言变化后回到应用、后台服务先于界面启动。

已知边界：系统语言既非中文也非英文时回落中文，与桌面端默认一致。收听画像的摘要正文不随语言切换重算，只影响喂给 DJ 的提示词，不影响 DJ 的回复语言。时钟日期里的星期几跟随界面语言，系统语言与界面语言同语种时沿用系统格式。大模型失败提示改为按界面语言重建（与桌面端一致），重建只在文案完全不含汉字时触发，中文界面下的输出与重建前一致。本机没有模拟器和已连接设备，运行效果待真机验收。

英文文案比中文长。按字宽估算，360dp 宽的屏幕上底部导航的余量只有几 dp，所以导航标签改为放不下时换行；电台页的「上一首」英文用缩写。两处是否合适都待真机确认，字体放大到 1.3 倍的验收项也在其中。

## 13. 对话点歌指令（JSON 控制块）

DJ 的系统提示词只教一种协议：在回复末尾附一个 JSON 控制块，例如 `<cmd>{"action":"play","query":"歌手 歌名"}</cmd>`。Android 对话页此前只认旧格式 `[PLAY: …]`，也不剥控制块。按代码推断，模型照提示词输出时点歌不会执行，气泡里还会露出原始 JSON。2026-12-13 补齐；同日按用户裁决把对话链路上两端重复的部分并进了核心库，桌面端改为调用，并给 Android 加上模型漏发指令时的补发和三项对话改设置。

- **解析放在核心**：[`DjChatReplyParser`](../../AIRadio.Core/Services/DjChatReplyParser.cs) 剥掉情绪标签与全部控制块，并取出播放指令和要改的设置。播放侧与桌面端一致：首个解析成功的播放指令生效，多条纯点歌合并成一组。一组点播逐首读 `queries`（也认 `tracks`、`songs`），条目可以是字符串，也可以是带 `query` 或 `artist` 加 `title` 的对象；兜底词依次取 `query`、`artist`、`theme`；首数夹在 2 到 10 之间，没给时默认 5 首，明确列出的曲目满两首时按曲目数。设置侧取出键和原始取值，每轮最多 3 项，缺键或缺取值的条目跳过、不占名额。回复里带没带「改设置」的控制块另外记下，认不出要改什么时调用方也能提示。
- **执行落在现成的播控能力上**（[Android 宿主](../../AIRadio.Android/Services/AndroidRadioHost.cs#L940)）：
  - 点歌与一组点播：按关键词搜歌，逐首关键词各取一个结果，不够首数时用兜底词回填。伴奏、翻唱、改编这类版本跳过，同一首歌不重复。第一首解析出来就开播，其余解析一首入队一首。哪一首解析不出来都换下一个搜索结果，首曲的几个候选都播不了时提示没找到。整条点播在交给后台前登记一次选曲，DJ 回复期间听众已经另选的不执行；之后每一首播上或入队前再核对一次，中途另选了一首，剩下的既不替换当前播放，也不追加到新的队列里。
  - 一组点播与桌面端共用歌手匹配。逐首保留显式的 `artist` 和 `title`，按各自字段核对候选；只写了歌名时优先取专场歌手的版本，歌手和歌名都写了时，把「歌手 - 歌名」整串放进标题的结果也算命中。字符串条目只写歌名时同样优先专场歌手；写成「歌手 歌名」时，歌手与歌名各归各位的结果优先于把整条检索词放进标题的同名曲。明确命中的逐首歌手优先于整组线索，逐首歌手没有命中时，整组歌手名可用于匹配别名。回填保留 `artist` 和 `theme` 的类型，即使同一检索词也出现在 `query` 中。明确的主题沿用音源排序，歌手专场命中时只从匹配歌手中补齐，名字全未命中时兼容音源使用的别名。桌面首曲取流失败时，先尝试同曲的专场别名，再尝试下一首。
  - 下一首、暂停、继续：与界面上的播控按钮走同一条路。
  - 推荐一首：等这句回复说完，再向编排器要一首推荐曲插播，并补一条消息写出歌名和歌手。编排器取推荐时会先停掉正在播的语音，所以必须等。
  - 调氛围：写入推荐服务的会话氛围偏好，并补一条确认消息。
- **模型漏发指令时补发**（[补发判定](../../AIRadio.Core/Services/DjChatIntentRules.cs#L363)，与桌面端共用）：DJ 在台词里答应了放歌、编排或推歌却没有附带控制块时，按听众原话认出意图补出指令；听众要的是一组而 DJ 只点了单曲时，升级成一组，DJ 点的这首留作首曲。点歌只认带动词的句式，求推荐只认整句，否定句和询问句都不认。台词是拒绝或反问时不补，本轮带了设置变更时不补。大模型调用失败时直接尝试 §15 的本地点歌，未命中才显示失败提示。
- **对话改设置支持三项**（[宿主](../../AIRadio.Android/Services/AndroidRadioHost.cs#L877)）：睡眠定时（分钟数、播完当前曲停止、关闭）、DJ 说话开关、随机播放。先落实设置再决定这句回复读不读，「别说话了」当轮就静默。其余设置、认不出的取值，以及认不出要改什么的控制块都不改，回复下面追加一条系统提示，请听众在界面上手动调整。DJ 多半已经在回复里说了调好了，不提示会让人误以为生效。落实途中哪一项出了错只算这一项没成，DJ 的回复照常显示。正在听直播时没有曲终，「播完当前曲停止」落不了地，同样给出这条提示。
- **提示词按平台列设置**：`DJService.SetSettingCatalogProvider` 让平台声明哪些设置能通过对话修改，提示词的设置规则只列这些。Android 列的就是上面三项，并告诉模型其余设置请听众到界面上改。不设时沿用桌面端的完整清单，桌面端的四种系统提示词改前改后逐字节一致。
- **不再回退到原文**：只含控制块的回复没有可显示的话，不显示气泡。此前会把回复原文放进气泡。

旧格式 `[PLAY: …]` 和 `[QUEUE: …]` 没有教给模型，仅为兼容保留，按单首点歌处理。

两端共用的部分都在核心库，桌面端对话页只留薄转发：

- 回复解析用 `DjChatReplyParser`。桌面端的行为只变了一处：首个播放控制块畸形时，原先会让后面的指令一并失效，现在取第一个解析成功的。
- 求推荐、编排一组和点歌的规则在 [`DjChatIntentRules`](../../AIRadio.Core/Services/DjChatIntentRules.cs)，桌面端在没有可用的大模型时也靠它按本地规则点歌。
- 键名别名、布尔和睡眠定时的取值写法在 [`DjSettingValues`](../../AIRadio.Core/Services/DjSettingValues.cs)，桌面端的设置控制器改为调用。

测试：`DjChatReplyParserTests` 80 项、`DjChatIntentRulesTests` 169 项、`DjSettingValuesTests` 58 项、`DjSettingCatalogPromptTests` 6 项，两端共用的歌手匹配在 `DjSetArtistMatcherTests`（53 项）。合并进核心库的这批逻辑做了 30 处变异，全部被捕获。其中一处起初没被捕获：数组里夹着非对象条目时，「跳过它继续读后面的」没有用例与「整块作废」区分开，补了一条后捕获。歌手匹配连同桌面端的接线另做 12 处变异，全部被捕获。§22 覆盖本地点歌的并发与选曲登记，指令执行及真实出声仍需真机验收。

已知边界：

- 与桌面端的差异。两端在没配置大模型和大模型调用失败时都会按本地规则点歌（Android 于 2026-12-13 补齐，见 §15）。对 DJ 发出来的指令，两端都不做本地拦截，是否附带指令只靠提示词约束。桌面端的点歌是不清队列的插播，Android 沿用点选新歌即替换当前播放内容的现有规则。Android 的点歌在搜到并解析出来后就开播，桌面端在 DJ 说完后执行。
- 条目里只写了 `title` 时要求歌名对得上（不计版本修饰）。音源把「歌手 - 歌名」整串放进标题的也算这首歌；标题带着认不出的后缀时这一首在这次搜索里取不到，缺的首数由兜底词补上。
- 对话里能改的设置只有三项。这三项的当前值每次对话前写进提示词（见 §15），其余设置的值 DJ 不知道。
- 调氛围不写收听画像，桌面端会记一条氛围历史。
- 控制块缺少闭合标签时不会被发现，会原样留在气泡里，桌面端相同。
- 推荐曲在请求期间恰好遇到换曲时，取推荐这一步会被编排器作废，界面提示「暂时没找到新的可播放推荐」，实际是让位给了换曲。

修复前验证（SDK 10.0.404，与 CI 一致）：桌面精简变体 Release 构建 0 警告 0 错误，Core 全量 1175 通过（本节相关的五个测试类共 362 项），桌面全量 1648 通过 / 1 跳过 / 0 失败，其中新增两条钉住首个控制块畸形后的行为。Android 工程用默认的 SDK 11.0.101 编译通过，0 条 `IL2026`，`packages.lock.json` 未改动。本机没有模拟器和已连接设备，运行效果待真机验收。

## 14. 诊断日志落盘与分享

此前 Android 上核心与音乐类库的 Serilog 日志没有接收器，全部丢弃。设置页的「运行诊断日志」只显示内存里最近 12 行，进程一退就没了。2026-12-13 补齐。

- **落盘**：[`RetainedFileLogSink`](../../AIRadio.Core/Services/RetainedFileLogSink.cs) 是核心里的轻量滚动文件接收器，不引入 Serilog.Sinks.File。按天分文件，单份超过 2 MB 另起一份，最多保留 10 份，启动时和每次新起一份时删掉最旧的。每条写完即落盘，进程崩溃也不丢已写的日志。写失败只丢当前这一条并关掉文件，下一条再试。放在核心是为了能用现有测试工程做无头测试。
- **安装与崩溃记录**：[`AndroidDiagnostics`](../../AIRadio.Android/Platform/AndroidDiagnostics.cs) 在宿主创建时最早执行，级别为 Information。未处理异常在进程结束前记为致命，覆盖 Android 的未处理异常事件和应用域的未处理异常；未观察的任务异常记下并标记已观察，与桌面端一致。只记录、不吞异常，进程照常结束。
- **宿主的运行日志同时落盘**：宿主里原本只进 logcat 和内存的那些行（切歌、搜索、状态变化）也写进文件。宿主创建之前发生的崩溃不在记录范围内。
- **分享**：设置页「运行诊断日志」卡片右上角加了「分享诊断日志」按钮，把最近最多 64K 字符的日志交给系统分享面板。真机验收时出问题可以直接把日志发出来，不用连电脑。

文件在应用私有目录下，清单里 `allowBackup=false`，不随系统备份。内容与桌面端写进日志文件的一致：没有密钥，地址多数经过脱敏；大模型调用失败时只记状态码或异常类型，不记响应正文。

测试新增 [`RetainedFileLogSinkTests`](../../AIRadio.Core.Tests/RetainedFileLogSinkTests.cs) 11 项，覆盖写入格式与异常、按天分文件、按大小分文件、超长行独自占一份、重启后接着写、只留最新若干份、不动无关文件、写失败后恢复、释放后不再写、多线程写入完整。写入与滚动逻辑的 11 处变异全部被捕获。后来修分享内容时补了 3 项：原先读的是每份文件的开头，最新记录反而进不来，现在读的是尾部，另有跨文件保持时间先后、不拆开代理对两条；文件名前缀同时换新，试用版本写下的旧日志不再进分享内容。大模型失败的日志另有 [`LlmDiagnosticsTests`](../../AIRadio.Core.Tests/LlmDiagnosticsTests.cs) 4 项，钉住响应正文不进日志。Android 侧的安装、钩子和分享没有自动化测试，靠编译和真机验收。

## 15. 没配大模型时的点歌、设置现值与歌手匹配修正

2026-12-13 按用户决定补齐：先把开发做完，再统一真机验收。三件事都落在两端共用的核心代码上，桌面端跟着受益。

- **没配大模型也能点歌**：Android 原先在没配置大模型、或大模型调用失败时只给提示，不点歌；桌面端这两种情况下会按本地规则直接点。现在两端共用 [`DjChatIntentRules`](../../AIRadio.Core/Services/DjChatIntentRules.cs#L416) 的本地规则，求推荐、编排一组、点歌依次认，认不出就不点。裸歌名是弱命中，执行前先搜一下，首条结果与关键词对得上才继续。执行时复用同一次搜索，只在匹配且未被版本过滤的候选之间重试。预检与模型对话共用防重入保护，取得选曲权后才确认本地点播。点某位歌手的歌按只要一首的歌手专场处理，沿用专场只从这位歌手里补齐的规则。没配置时先试本地规则，认不出才提示去开启；调用失败时也按本地规则接一手，明确的点歌照样执行，不把失败提示当成 DJ 的回复。入口见 [Android 宿主](../../AIRadio.Android/Services/AndroidRadioHost.Chat.cs#L228)。
- **DJ 知道三项设置的现值**：提示词的设置规则下面多一段当前值，例如 `sleep_timer=30m, tts_enabled=true, is_shuffled=false, curated_set_size=5`，写法与清单教给模型的一致，每次对话现取（[`DescribeCurrentValues`](../../AIRadio.Core/Services/DjSettingValues.cs#L116)，宿主在 [`SetSettingsContextProvider`](../../AIRadio.Android/Services/AndroidRadioHost.cs#L202) 里提供）。被问起定时多久、随机开了没，DJ 能照实回答。
- **歌手匹配两处修正**（[`DjSetArtistMatcher`](../../AIRadio.Core/Services/DjSetArtistMatcher.cs#L122)）：
  - 条目写成提示词教的「歌手 歌名」、又没有整条检索词的精确命中时，先取歌手与歌名各归各位的结果。原先两段都被当作歌手线索，排在前面的同名的别的歌手、或这位歌手的另一首歌会被选中。
  - 条目只写歌名时，音源把「歌手 - 歌名」整串放进标题的也算这首歌，歌手栏空白时从标题前段识别专场歌手，非空时以歌手栏为准（[`MatchCombinedTitles`](../../AIRadio.Core/Services/DjSetArtistMatcher.cs#L240)）。
- **桌面端补上听众原话**：桌面端调用共用的回填判定时原先没带听众原话，模型只给了通用检索词时认不出这是某位歌手的专场。现在与 Android 一致。

验证方法：把旧逻辑原样抄出来当参照，对 9 位歌手 × 8 个歌名、1 到 3 条候选池、5 种条目写法 × 有无专场共 26,264 种组合逐一比对改前改后的结果，1,668 处差异全部落在上面两类条目里，裸歌名条目与「歌手加歌名」的结构化条目一处未变。

新增用例（含复审修复）：歌手匹配 11 项，本地规则与可信匹配 24 项，设置摘要 6 项，桌面端 2 项（通用检索词跟随听众点名的歌手、「歌手 歌名」空格条目不被同名的别的歌手抢首）。

## 16. DJ 反馈行与歌曲故事

电台页「正在播放」卡片的播控下面多了一行反馈按钮：喜欢、不喜欢、再来类似、换安静一点、换燃一点、讲讲这首歌。口径与桌面端的反馈行一致，各动作要做什么在核心的 [`DjFeedbackRules`](../../AIRadio.Core/Services/DjFeedbackRules.cs#L37) 里判定。

- **落点**：反馈写进推荐服务的会话与长期收听画像。不喜欢把这首歌在本轮拉黑并立刻切歌；换安静一点、换燃一点改变会话氛围，电台没有待播歌曲时立即换歌，有待播歌曲时保留队列并提示下次推荐生效；再来类似只记信号，不打断在播曲目；喜欢只记信号。执行在 [Android 宿主](../../AIRadio.Android/Services/AndroidRadioHost.Feedback.cs#L16)。
- **回应**：除了喜欢，每个动作在对话里留一条回应，电台页的 DJ 卡片同步显示。喜欢不刷气泡，只更新卡片，与桌面端「收藏不刷聊天气泡」一致。再来类似的回应不承诺重排节目单，这个版本没有节目单可重排。
- **故事**：讲讲这首歌由大模型写 3 到 5 句，进气泡并朗读；等待期间按钮按下不表，连点不会出两段。没配大模型时提示去开启，调用失败时提示稍后再试。空闲时点这些按钮给一句引导。
- **只在播歌时出现**：直播、播客单集和空闲时这一行不显示。歌曲故事生成期间切歌会丢弃过期结果。桌面端的反馈行在空闲时也显示，点了给引导。

与桌面端的差异：「喜欢」是一次性的正向信号，不是收藏开关，Android 这个版本没有在线歌曲的收藏列表。

## 17. 播客倍速、快进快退与 AI 速读

- **播客行**：播客单集时电台页的播控下面多一行，−15s、倍速、+30s。六档倍速（0.75 到 2.0 倍）循环一档，与桌面端同一组档位，记进设置，下次开播客还是这个速度，只对播客单集生效。入口见 [播控](../../AIRadio.Android/Services/AndroidRadioHost.PlaybackSession.cs#L75)。
- **AI 速读**：发现页播客子页的单集行多一个「AI 速读」按钮。有文字简介的单集由大模型提炼成一分钟导听，没配大模型时按简介抽取句子兜底，与桌面端同一条路。正文进气泡，DJ 卡片同步显示并朗读；发现页的状态行先显示正在生成，写完换成结果。朗读交给编排器排队，不等它念完，所以 DJ 念着上一篇时可以再点下一期，两段先后念。大模型写完之前同一期重复点按不重复生成。入口见 [宿主](../../AIRadio.Android/Services/AndroidRadioHost.Feedback.cs#L176)与[发现页](../../AIRadio.Android/UI/DiscoverTabView.cs#L863)。
- **没有音频转写**：转写服务依赖桌面端的语音识别模型，Android 没有移植。没有文字简介的单集做不了速读，点了提示「本期节目暂无文字简介」。

## 18. 音源顺序与启停、收听画像

设置页新增两张卡片。内容每次刷新都要现算，只在内容真的变了时才重建控件，换主题和换语言后强制重建。

- **音源顺序与启停**：每个音源一行，可开关，可用上下箭头挪。排在前面的音源优先。关闭后正在播放的歌曲可听完，队列和预排歌曲下次开播前检查来源，禁用来源的在线歌曲重新取流。关闭本地源后禁用本地搜索，隐藏上次播放入口；收藏入口保留，只列在线收藏（§23.4）。本地文档即使失效或来源停用也不发给在线音源搜索。至少保留一个启用的，关最后一个时提示。下面的三个策略（覆盖优先、稳定优先、音质优先）决定一个音源放不出歌时先换哪类音源，只影响跨源回退的先后与搜索重排的源权重，不改首选音源。规则与桌面端一致，落在同一个聚合层，入口见 [宿主](../../AIRadio.Android/Services/AndroidRadioHost.MusicSources.cs#L50)。顺序、启停与策略存进 `android-settings.json`，设置里没排到的音源排在后面、按默认顺序，旧设置文件没有这些字段时行为不变。
- **收听画像**：口味归纳、性格印象、听歌习惯、常听歌手、回避歌手、语种配比、时段偏好和不爱听的歌，词条沿用桌面端。不爱听的歌每条可以移除，长期画像与本次会话两处都撤；两处都没有匹配时不发「已移除」的确认。「重新归纳」刷新口味，开启聊天归纳后也会尝试更新性格印象。两段都没变时提示没归纳出来。画像为空时显示一句引导。入口见 [设置页](../../AIRadio.Android/UI/SettingsTabView.SourcesProfileVersion.cs#L99)。

Android 持续记录听歌偏好。「从聊天归纳性格」单独控制，默认关闭。开启后，本地最多暂存 20 条听众消息片段，每条最多 200 字。通常积累 8 条后交给已配置的 AI 服务归纳，也可以手动触发。归纳成功后删除已用片段。关闭后清除画像中的片段和性格印象，丢弃在途归纳结果，保留听歌偏好。口味学习本身另有一个总开关，见 §23.7。

## 19. 天气

Android 原先没有给 DJ 提供天气，开台、串场和聊天里都不聊。现在补上，只作背景。

- **取数**：按网络位置取当前天气，也可以在设置里指定城市（§23.5），定位不到就不聊，也不提示。启动、回到前台和切换界面语言时刷新，同一时间只刷一次，服务里另有 30 分钟缓存，地名随界面语言。入口见 [宿主](../../AIRadio.Android/Services/AndroidRadioHost.Weather.cs#L14)。
- **定位与数据流向**：原有 HTTP 定位不可用时，回退到支持 HTTPS 的 ipwho.is（[定位](../../AIRadio.Core/Services/IWeatherService.cs#L281)）。定位服务根据网络出口 IP 估算城市，应用将近似坐标交给 Open-Meteo 查询天气。地名和天气会进入本机诊断日志，也可能随 DJ 上下文发送给已配置的模型服务。

## 20. 舞台左右滑动切歌

电台页的舞台上，手指向左滑切下一首，向右滑切上一首。

- **与页面滚动怎么分**：电台页整页可以竖向滚动，页面自己的滚动识别器在竖向偏移超过系统触摸容差（通常 8dp）时就接手这次触摸，普通的指针事件处理器拦不住它。所以舞台上挂了自己的[识别器](../../AIRadio.Android/UI/StageSwipeGestureRecognizer.cs#L36)，排在滚动识别器之前看到每一次移动：按下后第一次走出同样的距离时比方向，横向占多就由它接手，页面这一次不再滚动；纵向占多就让给页面。接手后方向不再变，往那个方向走出 56dp 算一次滑动，一次按压至多切一首。判定在核心的 [`SwipeGestureDetector`](../../AIRadio.Core/Services/SwipeGestureDetector.cs#L57)。
- **按钮照常点按**：从舞台右上角的两个按钮上起手的滑动不参与。一次只跟一根手指。
- **鼠标拖动同样算滑动**：蓝牙鼠标连着手机时，拖动舞台也会切歌。

判定规则是对照 Avalonia 11.3.9 的滚动识别器源码定的。无头测试环境只能模拟鼠标，触摸下的实际手感（尤其是斜着滑算滑动还是算滚动）待真机验收，起判距离与滑动距离都可能要按真机调。

## 21. 应用内检查更新

侧载包没有商店替它更新，现在应用自己发现新版本：电台页顶部亮一条横幅，点「去下载」打开发布页自己装；设置页的「版本与更新」卡片显示当前版本和检查结果，也可以手动检查。

- **怎么认新版本**（[`AndroidUpdateCheck`](../../AIRadio.Core/Services/AndroidUpdateCheck.cs#L62)）：向 GitHub 取发布列表，只认标签形如 `android-vX.Y.Z`、不是草稿或预发布、并且带安装包的发布，与安装包的版本号逐段比大小。桌面版的 `v*` 标签不参与。
- **节奏**：启动时查一次，回到前台时间隔六小时再查，设置页的「检查更新」不看间隔。查不了（断网、匿名访问被限流）不算故障，后台不留任何提示，手动检查时如实提示查不到。
- **关掉横幅**：× 只关掉这个版本的横幅，设置页照常显示有新版本；出了更新的版本，横幅会再亮。关横幅与检查串行，免得刚关掉又被正在路上的那次检查亮回来。
- **发版前提**：安装包的版本号要和标签一致，流水线已校验这一条。签名与发版草稿仍要等第一个 `android-v*` 标签才验证。

修复前验证（SDK 10.0.404，与 CI 一致）：桌面精简变体 Release 构建 0 警告 0 错误，Core 全量 1175 通过，桌面全量 1648 通过 / 1 跳过 / 0 失败。Android 工程用默认的 SDK 11.0.101 编译通过，0 条 `IL2026`，`packages.lock.json` 未改动。这批新增与改动的逻辑共做 17 处变异，全部被捕获：滑动判定 3 处，更新检查 3 处，反馈规则 2 处，本地规则与可信匹配 3 处，设置摘要 2 处（下限那一处起初没被捕获，补了一行到期前不足一分钟的用例后捕获），歌手匹配 2 处，另有桌面测试覆盖的 2 处（定位兜底、听众原话）。新增测试：`SwipeGestureDetectorTests` 12 项、`DjFeedbackRulesTests` 18 项、`AndroidUpdateCheckTests` 18 项，定位备用 5 项。该轮尚未引入 §22 的宿主用例，界面运行效果待真机验收，验收项见 §10 第 10 到 14 条。

复审修复后验证（SDK 11.0.101）：Core 全量 1190 通过，桌面精简版 1648 通过、1 跳过（Ollama 真实下载测试）。Android arm64 Release 构建通过，Avalonia.Android 与 TagLibSharp 各 1 条 IL2104，0 条 IL2026。新增 15 项 Core 回归用例，覆盖文档曲目隔离、队列旧地址和在途取流、裸歌名候选、合并标题歌手、直播与队列反馈、聊天归纳关闭及旧结果丢弃。Android 交互和宿主接线仍需按 §10 真机验收。

## 22. 宿主无设备测试、音源连接与酷我咪咕核查

2026-12-13 按用户决定，真机验收之前先补完三件开发：给 Android 宿主补自动化测试，给私有与开放音源补配置入口，核查酷我与咪咕能不能接入。代码都已完成，运行效果仍待真机验收（§10 第 15 条）。

### 22.1 宿主无设备测试

Android 宿主原先只有「编译通过」和真机两条验证路径。现在 Core 测试工程直接编译宿主的五个业务分部（§23 又加进三个）——[对话](../../AIRadio.Android/Services/AndroidRadioHost.Chat.cs)、[启动与设置](../../AIRadio.Android/Services/AndroidRadioHost.Startup.cs)、[播放会话](../../AIRadio.Android/Services/AndroidRadioHost.PlaybackSession.cs)、[音源](../../AIRadio.Android/Services/AndroidRadioHost.MusicSources.cs)与[凭据](../../AIRadio.Android/Services/AndroidSourceCredentials.cs)——以及设置存储，由一份[测试替身](../../AIRadio.Core.Tests/Android/AndroidRadioHost.TestPlatform.cs#L15)提供不依赖设备的构造入口。

- **替身**：临时目录代替应用数据目录，内存字典代替系统安全存储，可脚本化的 HTTP 处理器代替网络，Moq 的播放引擎代替 Media3。界面调度器默认同步执行，也可以换成可控的版本，用来复现「快照还没读完就点了播放」。麦克风权限请求可以替换。
- **只核对到交给下家为止**：对话指令的执行、对话改设置和编排器在替身里只有占位，用例只看宿主交给它们的指令、选曲版本和预检结果。
- **为了可测做的改动**：三个分部里的界面调度器改成一个可替换的入口（正式宿主仍是主线程调度器）；音源注册抽成[一个方法](../../AIRadio.Android/Services/AndroidRadioHost.MusicSources.cs#L13)，正式宿主与用例调的是同一份；设置文件读写出问题时的警告改进可分享的诊断日志（原先只写 logcat）。被搬动的代码逐行比对过，除这几处外原样未改。
- **没编进来的**：宿主主文件（构造与各服务的接线、发现页的搜索、对话指令的执行、更新检查、歌词；天气在 §23 搬到了独立分部）、歌曲反馈、电台与播客取流、播放引擎，以及全部界面。

[`AndroidRadioHostTests`](../../AIRadio.Core.Tests/Android/AndroidRadioHostTests.cs) 覆盖的行为：

- **启动**：同步预读与后台加载两条路径都能恢复音源的顺序、换源策略与启停；设置文件损坏时回到默认（本地曲库开着、聊天归纳关着）。
- **聊天归纳的开关**：画像服务默认开着聊天归纳，Android 在[启动时](../../AIRadio.Android/Services/AndroidRadioHost.Startup.cs#L12)按设置应用开关。没人开过就不开；听众开了，重启后还开着、片段继续记；关掉后清空暂存片段，重启仍是关闭。
- **播放会话**：冷启动恢复到待机，不碰播放引擎；点续播后用新解析的地址从断点开播，播放请求带上来源编号。恢复期间先点播放再点停止，停止照常生效，不会开播。
- **等凭据读完**：凭据在后台线程里从安全存储读出。读完之前发出的点歌和续播都先等，否则已配置的音源会被当成没配置，点歌漏搜、续播白白丢掉这一首。
- **按住说话**：麦克风被拒不启动录音，也不碰录音器。
- **本地点歌**：整条点播只登记一次选曲；预检期间听众另选了歌，指令不执行，也不追加 DJ 的承诺；对话进行中再发一句不重复处理。
- **音源连接**：见 22.2。

### 22.2 音源连接

OpenSubsonic、Jamendo 和 SoundCloud 此前已注册，但设置页没有地方填服务器或凭据，等于用不上。入口在设置页「音源顺序与启停」卡片的下方，三个芯片各对应一家（[设置页](../../AIRadio.Android/UI/SettingsTabView.Credentials.cs#L24)、[凭据读写](../../AIRadio.Android/Services/AndroidSourceCredentials.cs#L17)）。

- **OpenSubsonic**：填 HTTPS 地址、用户名和密码，点「测试并保存」。先拿同一组账号向服务器问一声，成功才写入安全存储；失败时原来能用的配置原样保留。地址只收 HTTPS，不能带账号信息、查询串或片段。已配置时，地址和用户名都没改的话密码可以留空，沿用原密码。
- **Jamendo 与 SoundCloud**：保存时只查格式（非空、不含空白、长度不超限），到第一次搜索时才向服务验证，所以提示是「已保存，首次搜索时验证凭据」。
- **保存位置**：凭据只经各家音源写进系统安全存储，普通设置文件里没有服务器地址、账号和密钥。密码与 Client ID / Secret 不回填，离开设置页就清空输入框。读取出错时只让这一家保持未配置，不阻断其他音源。
- **与启停的关系**：保存凭据不改变启停，停用也不删凭据。「清除」要点两次。凭据一变，音源版本号跟着推进，发现页据此让上一次的搜索结果作废。
- **清除或改密之后**：聚合层照旧清掉这家音源的解析缓存。宿主另外把「已配置」并进[来源可用判定](../../AIRadio.Android/Services/AndroidRadioHost.MusicSources.cs#L21)，队列和预排节目单里的旧直链开播前重新解析，取不到就按回退规则换源或换下一首。播放引擎对私有曲库的实际媒体请求走[按源校验的数据源](../../AIRadio.Android/Platform/AndroidCheckedMediaDataSource.cs#L61)，只认当前配置服务器的取流端点，每一跳重定向都复查（[引擎](../../AIRadio.Android/Platform/AndroidPlaybackEngine.cs#L131)）。撤销之后，队列里的旧地址不能直接复用。
- **两端共用的契约**：播放请求多了来源编号（[请求](../../AIRadio.Core/Services/IPlaybackEngine.cs#L21)），由[核心播放服务](../../AIRadio.Core/Services/AudioService.cs#L2227)从曲目的来源编号填，引擎靠它认出私有曲库。桌面端不消费这一项。
- **桌面不受影响**：桌面的 OpenSubsonic 仍收 HTTP 的局域网地址，「只收 HTTPS」是 Android 构造音源时才打开的开关（[音源](../../AIRadio.Desktop.Music/Services/Music/Providers/OpenSubsonicProvider.cs#L50)）。

用例核对到的是这一层：三家凭据保存后能搜到、能解析出地址、播放请求带上来源；清除或停用之后不再出结果，判定返回不可用；非法地址发不出凭据；连接失败保留可用配置；重启后仍在，清除后重启仍是清除；设置文件里没有密钥。

没有自动化覆盖的部分：播放引擎与数据源里的接线（依赖 Media3，编不进测试）、设置页的凭据编辑器，以及发现页搜索入口里等凭据的那一行。这些要按 §10 第 15 条在真机上走一遍。

### 22.3 酷我与咪咕

两家在原目标里列入 v1 音源，Android 没有接入。2026-12-13 直连实测两个现有的搜索入口（关键词「晴天」）：酷我返回 HTTP 200，正文是业务拒绝（`success:false`，`The request is illegal!`）；咪咕返回 301，跳到门户首页。两家都拿不到可取流的歌曲，问题在上游接口，不在客户端。

处置是保持未接入，并补了两条回归（[`ExperimentalSourceResponseTests`](../../AIRadio.Core.Tests/Android/ExperimentalSourceResponseTests.cs#L12)）：HTTP 200 的拒绝响应和 HTML 首页都要按接口故障上报，不能当成「搜不到歌」的空结果。要接入得先有可用的接口，届时再评估。

验证（SDK 10.0.404，与 CI 一致）：桌面精简变体 Release 构建 0 警告 0 错误，Core 全量 1213 通过，桌面全量 1648 通过 / 1 跳过 / 0 失败。Android arm64 Release 用 SDK 11.0.101 编译通过（本机 .NET 10 的 Android 工作负载不全），0 条 `IL2026`，Avalonia.Android 与 TagLibSharp 各 1 条既有的 IL2104，`packages.lock.json` 未改动。新增测试 23 项：宿主 21 项，酷我与咪咕 2 项。

这批新增与改动的逻辑共做 19 处变异，全部被捕获：启动与设置 4 处（不按设置应用聊天归纳开关、把开关一律关掉、应用音源设置时不写入换源策略、音源列表不按保存的顺序排），来源与凭据 6 处（来源可用判定去掉已配置检查、只看启停、凭据读取去掉单项故障隔离、Android 的 OpenSubsonic 放行 HTTP 地址、凭据变更后不推进音源版本、最后一个音源的保留判定取反），播放会话 3 处（播控命令不等会话闸门、续播不等设置与凭据读完、播放请求不带来源编号），对话与本地点歌 5 处（对话入口不等凭据读完、对话防重入失效、本地点歌的预检条件取反、预检期间被另选后仍返回已处理、关闭聊天归纳时不清空片段），按住说话 1 处（麦克风被拒时照样启动录音）。其中 4 处起初漏掉（开关一律关掉、对话入口不等凭据、续播不等凭据、凭据变更后不推进版本号），补了三条用例和一行断言后捕获。22.2 末尾列的没有自动化覆盖的接线不在此列。

**测试包**：约定工具链的包本机编不出来。另编了一份预览测试包 `release/android-spike/TuanRadio-Android-v0.2.0-preview-sdk11-arm64.apk`（SDK 11 干净构建，代码是当时未提交的工作区，SHA-256 `07ddff30534b703be41a1a31891da6d8ab1aae33c13887ebe009e4209f38f2b6`），供提前上手机试。它与 §10 约定的验收包不是一回事：正式验收仍要从待验收提交用 SDK 10 重新生成。旧验收包没有动。

这份包逐项核对过：包内条目与旧验收包一一对应（874 个不重复条目，只差已知的程序集包布局）；dex 里有应用自己的 Java 类；v2/v3 签名有效、16 KB 对齐通过，签名证书与旧验收包相同；包内的应用预编译库与构建目录里刚编出的一致。要逐项核对，是因为本机用 SDK 11 做**增量**构建出的包不可靠：打包那一步在输出包已存在时就地更新，依赖自带的版本标记与 Kotlin 元数据文件会被漏掉（实测少 325 个条目，隔次出现）。干净构建没有这个问题；CI 每次都在全新环境里构建，不受影响。

## 23. 循环、队列操作、否定句拦截、在线收藏、天气城市、深浅色三态与画像开关

2026-12-13 按用户决定，真机验收之前先把开发做完，共四组十七项，这是第一组。七项里除否定句拦截外，逻辑桌面端或核心库都已有，这一组把它们接到 Android；否定句拦截两端一起补。代码都已完成，运行效果仍待真机验收（§10 第 16 条）。后面三组见后续各节。

### 23.1 循环模式

电台页的快捷操作多一个「循环」按钮，四档循环：电台模式 → 列表循环 → 单曲循环 → 关闭循环，与桌面端同一组档位（[入口](../../AIRadio.Android/Services/AndroidRadioHost.PlaybackSession.cs#L128)）。电台模式下队列播完由 DJ 续排，换到其余三档会清空队列，桌面端也是这样。档位随播放会话保存，重启后保持。

### 23.2 队列操作与插播

- **逐首移除与上移下移**：发现页的队列里，除正在播放的那一首外每行三个按钮（[界面](../../AIRadio.Android/UI/DiscoverTabView.cs#L600)）。正在播放的那一首留在原位，移除它等于切歌，走显式的切歌入口。挪动不打断当前曲，当前曲之前或之后的条目跨过它时当前位置跟着移。判定在[核心播放服务](../../AIRadio.Core/Services/AudioService.cs#L1663)，桌面端这版不调用。
- **插播**：搜歌结果每行多一个「插播」，解析后紧贴当前曲之后播放，先于队列里其余的待播歌曲（[入口](../../AIRadio.Android/UI/DiscoverTabView.cs#L547)）。
- **插播窗口跟着增减**：紧贴当前曲之后的待优先曲目是一个连续窗口。移除窗口里的条目、把普通曲目挪进窗口、把插播曲目挪出窗口，窗口大小都跟着变，窗口里的曲目始终先于随机抽取。

### 23.3 否定句拦截

两端共用。听众在拒绝或叫停某首歌（「别放晴天了」「不想听周杰伦了」「停止播放」），模型点的却正是被拒的那一首时，不执行，回复下面说明「听上去你并不想听这首歌，这次没有点播」（[Android](../../AIRadio.Android/Services/AndroidRadioHost.Chat.cs#L132)、[桌面](../../AIRadio.Desktop/ViewModels/ChatViewModel.cs#L950)）。

- **怎么判**（[规则](../../AIRadio.Core/Services/DjChatIntentRules.cs#L560)）：句中每一处播放动词前面都要有紧贴的否定词才算拒绝，中文和英文各有一份动词表。有一处没被否定（「别再放周杰伦了，来首陈奕迅」「Don't play that song, play Jay Chou instead」），或话里有认得出的「编排一组」、求推荐（「别放周杰伦了，安排几首陈奕迅的歌」），就按正向请求处理。紧跟在一个动词后面的动词字多半是歌名的一部分（「别放听海」），不单独算一处。
- **拦哪一条**（[判定](../../AIRadio.Core/Services/DjChatIntentRules.cs#L571)）：被拒的是哪一首从听众原话里取（否定动词后面到停顿为止的那一段），点的正是它的才拦——关键词，或一组点播里的某一首，说到了它。模型顺势换一首别的歌不受影响：「别放晴天了」之后点《稻香》照常。说「这首」「这首歌」时拿正在播的那一首的歌名去比；说不出被拒的是哪一首（「停止播放」「别放了」）时点了什么都拦。
- **几种说法**：「周杰伦的歌」「《晴天》」取出来的分别是周杰伦、晴天，带不带「的歌」与书名号都认得出；「那英」「那一年」是名字，不算「那首」；「别放音乐了」「别放歌曲了」是泛指，与说不出是哪一首同样处理。英文的歌名里有空格（「don't play love story anymore」），取到句尾的 anymore 为止，不会只拿第一个词去比；「anything by Jay Chou」只看 Jay Chou。一次拒了两位（「别放周杰伦和陈奕迅了」）分开比。拦不住的一类：被拒的是某种风格的歌（「别放悲伤的歌」）时，点了一类里的哪首都对不上关键词，照常执行。
- **范围**：只拦点歌与编排。下一首、暂停、求推荐等指令不受影响。模型漏发指令时的补发原本就不补否定句，这里管的是模型已经发出来的指令。
- **桌面端的行为变化只有这一处**。

### 23.4 在线歌曲收藏

- **入口**：搜歌结果的每一行都有心形。本地歌曲记在本地曲库那份收藏里，在线歌曲另存一份。原先的「本地收藏」按钮改成「收藏」，本地曲库停用时也能用（[发现页](../../AIRadio.Android/UI/DiscoverTabView.cs#L415)）。
- **排序**：在线收藏按收藏时间倒序排在前，本地收藏按歌名接在后面。
- **存什么**：只存音源编号、显示信息和解析播放地址要用的音源参数（[文件](../../AIRadio.Android/Platform/AndroidOnlineFavoritesStore.cs#L13)）。播放地址在下次点播时重新解析，不落盘。文件损坏时当作没有收藏。播客与直播电台不进这份收藏，它们的列表里没有心形。
- **放不出来时**：点播放取不到地址会提示「这首歌暂时无法播放」，原先只有本地歌曲有提示。

### 23.5 天气城市

设置页多一张「DJ 聊天气用的天气」卡片（[界面](../../AIRadio.Android/UI/SettingsTabView.Weather.cs#L54)）。默认按网络位置估计。输入城市名搜索，点选候选后按该城市的坐标取，可以「恢复自动定位」。城市与坐标存进设置（[宿主](../../AIRadio.Android/Services/AndroidRadioHost.Weather.cs#L38)）。选完立刻按新城市刷新；恰好有一次刷新在跑时等它结束再刷。城市名保持选择时的语言。

### 23.6 深浅色三态

- **三档**：设置页「主题外观」里原来的一键切换改成三个芯片：跟随系统 / 浅色 / 深色（[界面](../../AIRadio.Android/UI/SettingsTabView.cs#L618)）。顶部栏的快捷按钮仍是一键切换，点了等于选定固定的一档。
- **跟随系统**：按系统现在的深浅色显示。启动加载设置后、回到前台时、系统切换深浅色时各对一次，变了就换肤并通知界面（[宿主](../../AIRadio.Android/Services/AndroidRadioHost.Appearance.cs#L17)）。清单里声明了深浅色变化不重建 Activity，系统切换时由[界面层](../../AIRadio.Android/MainActivity.cs#L76)把新的深浅色交给宿主。
- **旧安装不改观感**：设置里没写过这一项的沿用原来的深浅色（[解读](../../AIRadio.Android/Platform/AndroidSettingsStore.cs#L67)）。新安装默认深色，与桌面端一致。

### 23.7 学习我的口味的开关与黑名单全部移除

- **开关**：收听画像卡片多一个「学习我的口味」，默认开。关闭后停止记录收听习惯，DJ 与推荐暂不参考，已有的记录保留，重开即恢复（[入口](../../AIRadio.Android/Services/AndroidRadioHost.Startup.cs#L24)）。关闭期间卡片说明现状，不再显示「多听几首歌」。
- **全部移除**：「不爱听的歌」多一个「全部移除」，与单条移除一样，长期画像与本次会话两处一起撤（[入口](../../AIRadio.Android/UI/SettingsTabView.SourcesProfileVersion.cs#L228)）。

### 23.8 宿主无设备测试

22.1 的三个新分部——[收藏](../../AIRadio.Android/Services/AndroidRadioHost.Favorites.cs)、[外观](../../AIRadio.Android/Services/AndroidRadioHost.Appearance.cs)与[天气](../../AIRadio.Android/Services/AndroidRadioHost.Weather.cs)——也编进了这套测试。天气刷新原先在宿主主文件里，这次原样搬到天气分部。替身多了系统的深浅色和天气服务两项。

用例核对到的是这一层：循环四档与重启后的档位；队列操作经宿主入口落到播放服务，正在播放的那一首不动；模型对否定句点的正是被拒的那一首时不执行并有提示，换一首别的歌照常，「这首」按正在播的歌名去比，正向点播照常；在线收藏的增删、最近在前、重启后读回、音源参数还在、文件损坏时从空开始；选了城市带坐标取、重启后仍是这个城市、恢复自动定位、选城市时等在跑的刷新；跟随系统时随系统换肤并通知界面、固定档不受影响、旧设置沿用原深浅；口味学习开关保存、关闭期间不记录、重开后恢复。核心播放服务的逐首移除与挪动另有 5 项用例，否定规则 78 项（拒绝句的认定 31 条数据、拦哪一条 47 项），桌面端 5 条接线用例。

没有自动化覆盖的部分：全部界面（队列里的按钮、心形、收藏列表、天气卡片、深浅色芯片、画像卡片的两个新控件）、从系统读深浅色与界面层的通知接线、顶部栏快捷按钮。这些要按 §10 第 16 条在真机上走一遍。

验证（SDK 10.0.404，与 CI 一致）：桌面精简变体 Release 构建 0 警告 0 错误，Core 全量 1309 通过，桌面全量 1653 通过 / 1 跳过 / 0 失败。Android arm64 Release 用 SDK 11.0.101 编译通过，Avalonia.Android 与 TagLibSharp 各 1 条既有的 IL2104，0 条 `IL2026`，`packages.lock.json` 未改动。新增测试 101 项：核心播放服务 5 项，否定规则 78 项，宿主 13 项，桌面 5 条。

这批新增与改动的逻辑共做 30 处变异，29 处被捕获：队列移除与挪动 7 处，宿主的循环与队列入口 3 处，否定规则 5 处，两端对话入口 2 处，在线收藏 3 处，天气 3 处，深浅色 4 处，口味学习开关 2 处。没捕获的 1 处是收藏文件不存在时提前返回的那一行：去掉后异常由同一处兜底接住，行为不变，只是多一条警告日志。另有 6 处第一轮没核对上，5 处是验证脚本自己写错（核对条件数错、替换漏了引号、变异本身编不过），1 处是用例数据单一（队列挪动只试过一个目标位置，已补成四个），修正后全部捕获。复审后否定规则改为只拦点的正是被拒的那一首（§23.3），另做 20 处变异（规则 16 处、两端对话入口 4 处）全部被捕获。
