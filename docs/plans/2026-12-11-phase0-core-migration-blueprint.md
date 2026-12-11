# Phase 0 依赖审计与 `AIRadio.Core` 拆分蓝图

> 状态：**已完成落地**（Phase 0 拆分：`a25d932`、`8da3157`、`f99f0e4`、`9211dd3`；Android 宿主接入：`d775572`；原生网易云/酷狗并入：`15bc125`；核心与音乐库全量 JSON 源生成与 `IL2026` 清零：`b675b55`；完整移动端 UI：`d17d04f`）。更新日期：2026-12-11。
> 关联设计：[2026-12-10-android-port-design.md](2026-12-10-android-port-design.md) §3、§4、§6（Phase 0）

## 1. 审计总览

- **服务层耦合远低于预期**：`AIRadio.Desktop/Services/` 共 60+ 个文件，仅 **17 个文件**引用了平台/UI/桌面专属包，其余 **45+ 个核心业务文件**可直接迁入无平台依赖的 `AIRadio.Core`（保持原命名空间不变）。
- **硬编码路径集中**：全仓（Desktop Services + Music + ViewModels）共定位到 **11 处** `Environment.GetFolderPath(SpecialFolder.*)`（其中跨平台共享路径 6 处收敛到新接口 `IAppPaths`，其余 5 处属桌面专属保留在 Windows 宿主）。
- **测试资产高度可迁移**：`AIRadio.Desktop.Tests` 共 148 个测试文件，其中 **83 个纯业务/音乐测试文件**不依赖 Avalonia 或 Windows 特性，可直接迁入 `net10.0` 的 `AIRadio.Core.Tests` 在跨平台 CI 运行。
- **最大重构面**：`AudioService.cs`（~3500 行，含 30 处 LibVLC、11 处 NAudio `WaveOutEvent`）与 `MainWindowViewModel.cs` 中的电台编排链路（曲终续播、播前串场、低水位预排、睡眠定时拦截）。

---

## 2. `AIRadio.Core` 工程边界与依赖包

- **目标框架**：`net10.0`，`<Nullable>enable</Nullable>`，`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`，`<IsTrimmable>true</IsTrimmable>`。
- **允许引用的包**（仅跨平台纯托管）：
  - `Serilog` (`4.3.1`)
  - `System.Reactive` (`6.1.0`)
  - `ReactiveUI` (`20.1.1`)（仅当共享 VM 或 `SceneModeService`/`SleepTimerService` 留在 Core 时；若 Core 保持零 ReactiveUI，则把这两个服务改为标准 `INotifyPropertyChanged`/`IObservable`）
  - `Microsoft.Extensions.DependencyInjection` / `Microsoft.Extensions.Http` (`8.0.1`)
  - 项目引用：`AIRadio.Desktop.Music`
- **严禁进入 Core 的包**：`Avalonia.*`、`LibVLCSharp`、`VideoLAN.LibVLC.Windows`、`NAudio`、`Whisper.net*`、`Velopack`、WinRT/Win32 P/Invoke。

---

## 3. 服务层逐项归属清单

### 3.1 直接迁入 `AIRadio.Core`（零平台依赖，保持命名空间）
- **Models**：`RadioState.cs`、`TrackComparer.cs`、`VoiceOption.cs`
- **LLM 与推荐**：`ILLMService.cs`、`LLMService.cs`、`LlmProviderCatalog.cs`、`ApiFailureInfo.cs`、`ApiFailureLocalization.cs`、`RetryPolicy.cs`、`PromptHygiene.cs`、`IRecommendationService.cs`、`RecommendationService.cs`
- **AI DJ 与画像**：`IDJService.cs`、`DJService.cs`（审计确认仅 1 处低耦合点）、`IDjSettingController.cs`、`DjSettingController.cs`、`IListeningProfileService.cs`、`ListeningPersona.cs`
- **TTS 核心与歌词/天气/播放预检**：`ITtsService.cs`、`EdgeTtsService.cs`、`TtsEmptyAudioException.cs`、`TtsRouterService.cs`、`ILyricService.cs`、`LyricService.cs`、`LrcParser.cs`、`IWeatherService.cs`、`PlaybackPreflightService.cs`、`AutomaticSkipGuard.cs`、`ISttService.cs`、`ISceneModeService.cs`、`ISleepTimerService.cs`、`IAppUpdateService.cs`
- **角色与工具**：`CharacterCardArchiveService.cs`、`ResumableDownloader.cs`、`SafeZipExtractor.cs`、`OllamaApiClient.cs`（纯 HTTP 客户端，按 `IPlatformCapabilities` 门控）

### 3.2 小幅抽接口后迁入 `AIRadio.Core`
| 文件 | 当前耦合点 | Phase 0 改造动作 |
|---|---|---|
| `ListeningProfileService.cs` | L59 `SpecialFolder.ApplicationData` | 注入 `IAppPaths` |
| `CustomCharacterStore.cs` | L57 `SpecialFolder.ApplicationData` | 注入 `IAppPaths` |
| `SceneModeService.cs` / `SleepTimerService.cs` | 引用 `ReactiveUI` | 保留 ReactiveUI 或改为纯 `IObservable` |
| `AudioService.cs` | 30 处 `LibVLC` + 11 处 `WaveOutEvent` + `TtsLevelTap` + `RadioSoundFxService` | 拆分 `IPlaybackEngine`、`ITtsOutput`、`IRadioSoundFxPlayer`、`ISpectrumSource`（见 §5） |
| `MainWindowViewModel.cs`（电台编排部分） | `Dispatcher.UIThread` 与窗口生命周期 | 抽出无 UI 依赖的 `RadioOrchestrator`（见 §6） |

### 3.3 留在 `AIRadio.Desktop`（Windows 平台实现或桌面专属）
- **播放/音频/语音 Windows 实现**：`LibVlcPlaybackEngine`（从 `AudioService` 拆出）、`MediaHttpOptions.cs`、`MediaCodecNames.cs`、`NaudioTtsOutput`（拆出 `WaveOutEvent` + `TtsLevelTap.cs`）、`RadioSoundFxService.cs`、`SpectrumAnalyzer.cs`、`WhisperSttService.cs`、`PodcastTranscriptionService.cs`
- **系统集成与本地运维**：`SmtcService.cs`、`ThumbnailToolbarService.cs`、`TrayIconService.cs`、`AppUpdateService.cs`、`HardwareProbe.cs`、`KillOnCloseJob.cs`、`EnvironmentManager.cs`、`PortFinder.cs`、`MusicApiServer.cs`、`LocalProxyResilienceHandler.cs`、`OllamaManagedServer.cs`、`OllamaRuntimePackage.cs`、`OllamaLocalSetup.cs`、`ManagedOllamaLifetime.cs`
- **桌面 UI/远程**：`AccentPalettes.cs`、`AppLanguageUi.cs`、`ThemeModes.cs`、`CustomCharacterVisualRegistry.cs`、`WebRemote/*`

---

## 4. `IAppPaths` 硬编码路径审计（全部 11 处：共享 6 处 + 桌面专属 5 处）

| 位置 | 当前用法 | 迁移目标 |
|---|---|---|
| `AIRadio.Desktop/Services/CustomCharacterStore.cs:57` | `SpecialFolder.ApplicationData` | `IAppPaths.AppDataDirectory` |
| `AIRadio.Desktop/Services/ListeningProfileService.cs:59` | `SpecialFolder.ApplicationData` | `IAppPaths.AppDataDirectory` |
| `AIRadio.Desktop/ViewModels/PlaylistViewModel.cs:81` | `SpecialFolder.ApplicationData` | `IAppPaths.AppDataDirectory` |
| `AIRadio.Desktop.Music/Services/Music/Providers/LocalLibraryProvider.cs:43` | `SpecialFolder.ApplicationData` | `IAppPaths.AppDataDirectory`（Android 走 SAF 索引） |
| `AIRadio.Desktop.Music/Services/Music/Providers/Podcast/PodcastStorage.cs:43` | `SpecialFolder.ApplicationData` | `IAppPaths.AppDataDirectory` |
| `AIRadio.Desktop.Music/Services/Music/Providers/Radio/CustomRadioStorage.cs:28` | `SpecialFolder.ApplicationData` | `IAppPaths.AppDataDirectory` |
| `AIRadio.Desktop/Services/EnvironmentManager.cs:15` | `SpecialFolder.ApplicationData` | 留桌面 |
| `AIRadio.Desktop/Services/OllamaLocalSetup.cs:96` | `SpecialFolder.LocalApplicationData` | 留桌面 |
| `AIRadio.Desktop/Services/OllamaRuntimePackage.cs:46` | `SpecialFolder.LocalApplicationData` | 留桌面 |
| `AIRadio.Desktop/Services/WhisperSttService.cs:52` | `SpecialFolder.LocalApplicationData` | 留桌面 |
| `AIRadio.Desktop.Music/Services/YtdlpManager.cs:29` | `SpecialFolder.ApplicationData` | 移回 `AIRadio.Desktop` |

---

## 5. `AudioService.cs`（~3500 行）拆分蓝图

按行号边界拆为「Core 编排 + 3 个平台输出接口」：

1. **留在 `AIRadio.Core.AudioService`（队列与状态唯一所有者）**：
   - `L67–L329`：队列数据结构（`PlaybackQueueEntry`）、上下文、主歌单、随机已播集、循环模式、倍速偏好、Rx 主题流；
   - `L795–L1869`：`LoadTracks` / `Play` / `Pause` / `Stop` / `Seek` / `SeekRelative` / `Next` / `Previous` / `PlayAtIndex` / `PlayTrack` / `StartPlaybackContext` / `PlayOneShot` / `PlayNextInQueue` / `AddToQueue` / `MoveTrack` / `RemoveTrack`；
   - `L1870–L2749` 中 URL 刷新、跨源回退、代次防串台（`generation`）与播放恢复策略保留在 Core，只把媒体打开与控制委托给 `IPlaybackEngine`；
   - TTS 暂停/恢复协调与背景音乐闪避状态机留在 Core，具体音频输出委托给 `ITtsOutput`。
2. **下沉为 `LibVlcPlaybackEngine : IPlaybackEngine`（Windows 独占）**：
   - 接管 `LibVLC` / `MediaPlayer` 初始化、`MediaHttpOptions`（UA/Cookie/Referer）、`MediaCodecNames`、`DisposeMediaAfterDelayAsync`（`L2750`）和原生资源释放（`L3081–L3188`）。
   - 每次 `OpenAsync(PlaybackMediaRequest, generation)` 绑定请求代次，确保快速切歌丢弃上一代迟到回调；契约测试覆盖快速切歌、关闭、线程交接与锁顺序（持歌单锁时不等待平台播放线程）。
3. **下沉为 `NaudioTtsOutput : ITtsOutput` 与 `IRadioSoundFxPlayer`（Windows 独占）**：
   - 接管 `PlayTtsAudioCore`（`L3204–L3453`）中的 `WaveOutEvent`、`Mp3FileReader` 与 `TtsLevelTap`，Android 侧由双 ExoPlayer 实例替代；
   - `PlayRadioSoundFx`（`L330`）委托给 `IRadioSoundFxPlayer`（Android 侧使用预渲染短音频资源）。

---

## 6. `MainWindowViewModel` 电台编排抽离清单

已定位 `MainWindowViewModel.cs` 中的全部后台电台编排入口，Phase 0 抽出为无 UI 依赖的 `RadioOrchestrator`（桌面与 Android `MediaSessionService` 共用）：
- `L379`：`audioSvc.SetNextCallback(GetNextTrackForAudioServiceAsync)`
- `L646`：`_audioService.SetBeforeAutoAdvanceCallback(_ => _sleepTimerService.CheckAndConsumeEndOfTrack())`
- `L752–L824`：`TrackEnded`（`HandleAutoRadioTrackEndedAsync`）与 `TrackChanged`（同步跳过判定 + `TriggerRadioProgramPrefetchIfLow` 低水位预排）
- `L1861–L2239`：开台推荐预取（`StartStationPlaybackAsync`）、曲间串场判定与播报（`ShouldSpeakTransition`、`SpeakDjTextAsync`）
- `L172`：`DeriveRadioState` 纯状态派生函数

界面调度统一经极薄接口 `IUiDispatcher`（桌面包装 `Dispatcher.UIThread`，Core 单元测试用同步调度器，Android 前台服务无 UI 依赖直接跑）。

---

## 7. ViewModel 共享策略

| ViewModel | 体量 | 耦合审计结果 | 移动端策略 |
|---|---|---|---|
| `PlayerViewModel.cs` | 22 KB | 仅 4 处 `Dispatcher.UIThread`，**零 NAudio/Win32/控件依赖** | 换用 `IUiDispatcher` 后直接共享 |
| `PlaylistViewModel.cs` | 155 KB | 仅 L81 1 处 `SpecialFolder.ApplicationData` + `Dispatcher.UIThread` | 注入 `IAppPaths` 与 `IUiDispatcher` 后直接共享 |
| `ChatViewModel.cs` | 134 KB | 仅 15 行 `NAudio.Wave`（`IWaveIn` / `WaveInEvent` / `WaveFileWriter`）+ 2 处 `Dispatcher.UIThread` | 抽出 `IVoiceRecorder`（Windows 用 NAudio，Android 用 `AudioRecord` 16 kHz PCM/WAV）后直接共享 |
| `LyricsViewModel.cs` / `WeatherViewModel.cs` / `SpectrumViewModel.cs` | 小 | 轻量 | 直接共享或复用状态模型 |
| `MainWindowViewModel.cs` / `SettingsViewModel*.cs` | 136 KB / 398 KB | 重度耦合桌面窗口、托盘、Ollama、Whisper、WebRemote | **不直接复用**，移动端在 `AIRadio.Mobile.UI` 另建精简 VM |

---

## 8. `AIRadio.Desktop.Music` 解耦清单

1. **移出 Windows / 桌面进程代码至 `AIRadio.Desktop`**：
   - `WindowsSecureStorage.cs`（`advapi32.dll` P/Invoke）→ 保留 `ISecureStorage` 接口在 Music/Core，实现迁回 `AIRadio.Desktop`；
   - `YtdlpManager.cs` 与 `YouTubeMusicService.cs` → 依赖外部 `yt-dlp.exe` 进程，迁回 `AIRadio.Desktop`（或由 `IPlatformCapabilities` + 条件编译隔离）；
   - `KugouVerificationService.cs:410` 的 `Process.Start` → 改为注入 `IExternalLauncher`；
   - `LocalLibraryProvider.cs` → 抽出本地文件枚举/流读取适配层，Windows 保留路径实现，Android 走 SAF `ContentResolver`。
2. **解除 RID 与锁文件限制**：
   - 审计 `AIRadio.Desktop.Music.csproj` 的 `<RuntimeIdentifiers>win-x64</RuntimeIdentifiers>`，改为跨平台兼容（或条件追加 `android-arm64;android-x64`），验证 Android 还原与 Windows 双变体发布构建均不回洗锁文件。
3. **原生音源接入点**：
   - 在 Track B 真机验收通过后，将 [AIRadio.NativeProviders.Spike](../../scratch/AIRadio.NativeProviders.Spike/README.md) 中已验证的 `INeteaseApiClient` / `IKugouApiClient` 与纯 C# 实现合入 Music 库，桌面默认保留 Proxy 实现并存。

---

## 9. Phase 2 裁剪排雷：`System.Text.Json` 反射序列化清单

共发现 **13 个服务文件**存在非源生成 `JsonSerializer.Serialize/Deserialize`（排除桌面独占的 `WebRemoteService` 与 `OllamaApiClient` 后，Android 路径需补 `JsonSerializerContext` 的仅 **10 个文件**）：
- `LLMService.cs` (3)、`TtsRouterService.cs` (4)、`PodcastStorage.cs` (3)
- `KugouCredential.cs` (2)、`OpenSubsonicProvider.cs` (2)、`CustomRadioStorage.cs` (2)、`LocalLibraryProvider.cs` (2)、`ListeningProfileService.cs` (2)、`CustomCharacterStore.cs` (2)、`CharacterCardArchiveService.cs` (2)

在 Phase 0 拆分时可同步补充对应 `JsonSerializerContext` 或确保类型标注，大幅降低 Phase 2 Release Trimming 排查成本。

---

## 10. Phase 0 推荐分步执行顺序（独立分支、小步提交）

1. **Step 0.1 — 建空壳与纯工具迁移**：新建 `AIRadio.Core` 与 `AIRadio.Core.Tests`（`net10.0`），迁入 §3.1 零耦合模型与服务，将首批无 UI 依赖测试迁入 `AIRadio.Core.Tests`；验证桌面双变体构建与 2200+ 测试全绿。
2. **Step 0.2 — `IAppPaths` 与 `AIRadio.Desktop.Music` 平台解耦**：落地 `IAppPaths` 替换 §4 全部共享路径；将 `WindowsSecureStorage` / `YtdlpManager` / `YouTubeMusicService` 移至桌面边界，验证 `AIRadio.Desktop.Music` 可被 Android 工程直接引用并还原。
3. **Step 0.3 — 拆分 `AudioService`**：先核对并补齐队列/随机/循环/插播/睡眠定时/TTS 闪避特征测试，再抽出 `IPlaybackEngine`、`ITtsOutput`、`IRadioSoundFxPlayer` 与 `LibVlcPlaybackEngine`/`NaudioTtsOutput`，将 `AudioService` 迁入 `AIRadio.Core`，补齐假引擎事件代次与锁顺序契约测试。
4. **Step 0.4 — 抽离 `RadioOrchestrator` 与共享 ViewModel 接口**：从 `MainWindowViewModel` 抽离电台编排至 `AIRadio.Core` 并补无 UI 编排测试；为 `ChatViewModel` 抽出 `IVoiceRecorder`，为 `PlayerViewModel`/`PlaylistViewModel` 接入 `IUiDispatcher`。
5. **Step 0.5 — 门禁收官**：`AIRadio.Core.Tests`（83+ 文件）全绿 + 桌面精简/完整双变体 Release 0 警 0 错全绿 + Windows 播放/DJ 串场/频谱/SMTC 冒烟通过 → 进入 **S3（薄 Android 宿主电台闭环）**。
