# TuanRadio AI DJ 对话式设置管理（Conversational Settings）设计方案

> **状态**：Phase 1 + Phase 2 已实现并通过自动化测试（待实机验收）  
> **2026-12-19**：Phase 3 的两项（本地口令、回执与确认卡片的对比度门禁）已实现并通过自动化测试，见 §10。
> **日期**：2026-12-08  
> **适用版本**：v1.4.x+（.NET 10 / Avalonia 11.3.9 / ReactiveUI）  
> **已确认裁决**：
> - 低风险偏好变更由 DJ 直接执行，并在聊天气泡内提供轻量回执与「一键撤销」；
> - 中风险变更走气泡内联「确认 / 取消」提案卡片，经用户明确点击后生效；
> - 高风险与敏感配置永久禁止通过对话修改；
> - **Phase 1 范围**：合并纳入 12 项高频播控/声音 + 5 项外观视觉（深浅模式、配色主题、频谱样式、背景动效、舞台歌词），共 17 项低风险设置；
> - **风险分级确认**：「切换值班主播 (`character_id`)」与「主播语速/音调 (`character_edge_prosody`)」均归入中风险确认卡片；
> - **设置页双向同步**：新增的「默认编排首数」与「DJ 自动串场频率」同步在设置页「主播与语音」页签提供手动入口。

---

## 1. 背景与问题诊断

用户在与 AI DJ 聊天时（例如询问「每次编排只会编排五首吗？」），往往希望直接通过口头对话调整电台偏好（如「以后每次帮我编 8 首」「声音小一点」「换圣诞主题」「30 分钟后关」「少插话」）。

当前代码现状存在三处明显断层：

1. **DJ 口头答应但无真实写能力**：[DJService.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Services/DJService.cs#L123-L138) 的 `<cmd>` 控制协议目前仅支持 7 种播放控制动作（`play` / `play_set` / `next` / `pause` / `resume` / `recommend_more` / `change_mood`），无法修改任何设置。模型顺着对话承诺「扩到 8 首没问题」却无法持久化，造成“虚假承诺”。
2. **DJ 看不见当前设置状态**：[BuildStationContextBlock](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Services/DJService.cs#L1250-L1331) 注入了时间、在播曲目、天气与近期发言，但没有注入当前播放/外观/语音偏好，DJ 只能靠猜或背提示词默认值。
3. **两项高频电台偏好目前为硬编码常量**：
   - 默认编排歌单首数：[ChatViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/ChatViewModel.cs#L65-L67) 硬编码 `DefaultCuratedSetSize = 5`（允许范围 `2..10`）；
   - DJ 自动串场频率：[RadioOrchestrator.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Core/Services/RadioOrchestrator.cs#L21) 硬编码 `TransitionSpeechInterval = 4`（每 4 首歌自动开口一次；这个数后来两端共用、搬进了核心库，桌面主窗口里那份只是转发）。

### 设计目标

- **说一句就生效，可感知可反悔**：低风险设置即说即改，气泡附带单行变更回执与「撤销」按钮；
- **人话与设置页双向一致**：DJ 改的每一项持久化偏好都会同步落盘并反映在设置页控件上，用户在设置页改的也会即时同步进 DJ 上下文；
- **全模型兼容**：沿用现有 `<cmd>` JSON 协议而非强绑定 OpenAI Function Calling，确保云端（OpenAI / Anthropic 兼容）与本地小模型（如 Ollama `qwen3.5:4b`）都能稳定工作；
- **纵深安全防御**：白名单注册表 + 严格值域归一化 + 敏感项硬禁止 + 防提示注入 + 轻量持久化路径隔离（绝不误动未保存的 LLM 草稿与凭据）。

---

## 2. 全软件配置与可控能力全量统计

基于 [SettingsViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/SettingsViewModel.cs)（`settings.json` 全部约 40 个持久化字段）、[MainWindowViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/MainWindowViewModel.cs)、[PlayerViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/PlayerViewModel.cs)、[ISleepTimerService.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Services/ISleepTimerService.cs) 与 [ISceneModeService.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Services/ISceneModeService.cs) 全量盘点，共梳理出 **3 类 45+ 项设置与能力**：

### 2.1 A 类：低风险 — 直接执行 + 气泡回执 & 一键撤销（共 21 项）

判定标准：**即时可见/可听、完全可逆、不触碰账号/网络/磁盘安全边界、误改代价极低**。

#### (1) 播放与节目编排（8 项）

| 序号 | 注册表 Key | 说明 | 类型 / 取值范围 | 持久化 | 现有落点 | 典型口语示例 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 1 | `volume` | 播放音量 | 绝对值 `0..100` 或相对步进 `"+15"` / `"-15"` | 运行时 | `PlayerVM.Volume` (`0..1`) | 「音量调到 40」「声音小一点」「静音」 |
| 2 | `repeat_mode` | 循环 / 电台模式 | `radio` / `list` / `single` / `none` | `repeat_mode` | `AudioService.SetRepeatMode` + `PlayerVM` | 「单曲循环这首」「切回电台模式」「别循环了」 |
| 3 | `is_shuffled` | 随机播放 | `bool` | `is_shuffled` | `AudioService.SetShuffle` + `PlayerVM` | 「打开随机播放」「关闭随机」 |
| 4 | `curated_set_size` | **默认编排首数（新增）** | 整数 `2..10`（默认 `5`） | `curated_set_size` | `SettingsVM` + `ChatVM` + `DJService` | 「以后每次给我编 8 首」「歌单默认改成 3 首」 |
| 5 | `podcast_playback_rate` | 播客播放倍速 | `0.75` / `1.0` / `1.25` / `1.5` / `1.75` / `2.0` | `podcast_playback_rate` | `PlayerVM.SetPlaybackRate` | 「播客开 1.5 倍速」「恢复原速」 |
| 6 | `sleep_timer` | 睡眠定时 | 分钟数 `1..180` / `"end_of_track"` / `"off"` | 运行时 | `ISleepTimerService` | 「30 分钟后停」「播完这首就关」「取消定时」 |
| 7 | `scene_mode` | 电台场景模式 | `default` / `focus`（伴眠由 `sleep_timer` 自动联动） | 运行时 | `ISceneModeService.SetManualMode` | 「开启专注模式」「退出专注模式」 |
| 8 | `favorite_current` | 收藏 / 取消收藏当前曲 | `bool`（需当前有在播曲目） | 歌单文件 | `MainWindowVM.ToggleCurrentFavorite` | 「收藏这首歌」「取消收藏当前曲」 |

> 注：`dislike_current`（不喜欢当前曲并切歌）因会将曲目写入长期黑名单且切歌，若开放也需支持一键撤销（调用 `IListeningProfileService.RemoveDislikeEvents` 移除黑名单记录）。建议放在 Phase 2 按需开启，先不在 Phase 1 自动拉黑以防误听。

#### (2) DJ 主播与演播室声音体验（4 项）

| 序号 | 注册表 Key | 说明 | 类型 / 取值范围 | 持久化 | 现有落点 | 典型口语示例 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 9 | `tts_enabled` | DJ 语音播报开关 | `bool` | `tts_enabled` | `SettingsVM.TtsEnabled` + `DJService.SetTtsEnabled` | 「别出声了，打字聊就行」「把语音播报打开」 |
| 10 | `speech_mix_mode` | 说话时背景音乐处理 | `duck`（压低音量）/ `pause`（暂停音乐） | `speech_mix_mode` | `SettingsVM.SpeechMixMode` | 「你说话的时候把歌暂停」「说话时音乐别停，压低点」 |
| 11 | `radio_sound_fx_enabled` | 复古电台调频音效 | `bool` | `radio_sound_fx_enabled` | `SettingsVM.RadioSoundFxEnabled` | 「把切歌的滋滋声关掉」「打开调频音效」 |
| 12 | `dj_transition_interval` | **DJ 自动串场频率（新增）** | 整数 `0..10`（`0`=关闭自动串场，`1`=每首，`2`=高频，`4`=适中默认，`8`=安静） | `dj_transition_interval` | `SettingsVM` + `MainWindowVM.ShouldSpeakTransition` | 「别每几首就插话，安静点」「每首歌都给我介绍一下」「关闭自动串场」 |

#### (3) 外观、视觉与界面布局（9 项）

| 序号 | 注册表 Key | 说明 | 类型 / 取值范围 | 持久化 | 现有落点 | 典型口语示例 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 13 | `theme_mode` | 深浅外观模式 | `dark` / `light` / `system` | `theme_mode` | `SettingsVM.SelectedThemeMode` | 「切到浅色模式」「太亮了换深色」「主题跟随系统」 |
| 14 | `accent_palette` | 配色主题 | `mint`（薄荷绿）/ `amber`（暖琥珀）/ `synthwave`（蒸汽波紫）/ `ice`（冰蓝）/ `winter`（冬日圣诞） | `accent_palette` | `SettingsVM.SelectedAccentPalette` | 「换个暖一点的琥珀主题」「开启圣诞下雪主题」「换回薄荷绿」 |
| 15 | `spectrum_style` | 频谱样式 | `bars` / `mirror` / `wave` / `particles` / `vfd` / `vu` / `crt` | `spectrum_style` | `SettingsVM.SelectedSpectrumStyle` | 「频谱换成复古 VU 表」「换成示波器」「换经典柱状」 |
| 16 | `enable_starfield` | 背景动效（星空 / 飘雪） | `bool` | `enable_starfield` | `SettingsVM.EnableStarfield` | 「关掉飘雪/星空动效」「打开背景动画」 |
| 17 | `show_lyrics_in_stage` | 舞台歌词显示 | `bool` | `show_lyrics_in_stage` | `MainWindowVM.IsLyricsMode` + `SettingsVM` | 「把歌词显示出来」「切回时钟舞台」 |
| 18 | `compact_mode` | 简洁迷你模式 | `bool` | `start_in_compact_mode` | `MainWindowVM.ToggleCompactMode` | 「切成迷你小窗」「回到完整界面」 |
| 19 | `compact_mode_topmost` | 简洁模式窗口置顶 | `bool` | `compact_mode_topmost` | `SettingsVM.CompactModeTopmost` | 「迷你窗口别置顶了」「小窗置顶」 |
| 20 | `compact_show_lyrics` | 简洁模式显示歌词 | `bool` | `compact_show_lyrics` | `SettingsVM.CompactShowLyrics` | 「迷你模式下把歌词打开」 |
| 21 | `weather_city` | 天气显示城市 | 城市名（经地理编码校验）或空串 `""`（恢复 IP 自动定位） | `weather_city` + 经纬度 | `SettingsVM.WeatherCity` + `IWeatherService` | 「把天气城市改成杭州」「天气恢复自动定位」 |

---

### 2.2 B 类：中风险 — 气泡内联「确认 / 取消」卡片（共 9 项）

判定标准：**会造成全局界面大幅变化、重置主播上下文、改变应用退出/常驻行为、涉及数据采集开关或影响曲库检索范围**。模型仅产出提案，**必须由用户在聊天卡片点击「确认」才执行**，执行后仍可「撤销」。

| 序号 | 注册表 Key | 说明 | 取值范围 | 需确认原因 |
| :--- | :--- | :--- | :--- | :--- |
| 1 | `character_id` | 切换值班主播 | 精确匹配已有内置或自定义主播 `Id` / `DisplayName` | 切换主播会清空原主播对话记忆并换人接班 |
| 2 | `character_edge_prosody` | 当前主播语速/音调微调 | `ratePct: -25..25`, `pitchHz: -10..10` | 写入角色覆盖档案，影响后续全部播报听感 |
| 3 | `language` | 界面与主播语言 | `zh` / `en` | 全局文案与人设语言切换，误改会造成阅读障碍 |
| 4 | `sleep_timer_close_app` | 睡眠定时到期直接退出软件 | `bool` | 涉及自动关闭进程，未确认易导致意外退出 |
| 5 | `close_action` | 点关闭按钮行为 | `tray`（托盘）/ `exit`（退出）/ `ask`（询问） | 改变系统关窗预期 |
| 6 | `listener_profile_enabled` | 长期口味学习开关 | `bool` | 涉及用户听歌与聊天行为采集偏好 |
| 7 | `music_source_policy` | 全局音源路由策略 | `coverage`（覆盖）/ `stability`（稳定）/ `quality`（音质） | 影响全部搜索排序与回退行为 |
| 8 | `music_provider_enabled` | 单个音源启用/停用 | `{ providerId, enabled }`（仅限已注册音源） | 影响可搜索曲库范围（防误关全部音源，至少保留 1 个启用源） |
| 9 | `open_subsonic_quality` | OpenSubsonic 传输音质 | `auto` / `original` / `data-saver` | 影响私有服务器转码与带宽消耗 |

---

### 2.3 C 类：高风险 / 敏感项 — 永久禁止通过对话修改（硬拒绝）

**绝不写入注册表，绝不暴露给大模型；即便模型幻觉输出，解析层直接丢弃并记录日志。** 若用户询问修改这类配置，DJ 在台词中友好引导其前往设置页手动操作。

| 类别 | 具体字段 / 能力 | 禁止原因 |
| :--- | :--- | :--- |
| **AI 服务与本地运行时** | `llm_provider` / `llm_base_url` / `llm_model` / `llm_active_preset` / `llm_profiles` / `llm_preset_profiles` / API Key / `ollama_managed_runtime` / 模型安装卸载 / 代理开关 | 改错即断联自锁；涉及凭证与付费流量/大文件下载 |
| **音源账号与第三方密钥** | 网易云/酷狗登录登出、Audius Key、Jamendo Client ID、SoundCloud Credentials、OpenSubsonic URL/账密、`ytdlp_cookie_browser` | 凭据安全与读取浏览器 Cookies 隐私风险 |
| **局域网遥控（网络监听面）** | `web_remote_enabled` / `web_remote_port` / `web_remote_token` | 开放本地 HTTP 监听端口与鉴权令牌，严禁由对话触发 |
| **破坏性 / 不可逆操作** | 清除收听画像（`Reset`）、清空主歌单、删除自定义主播、角色卡导入导出、检查/安装更新、退出软件 | 不可逆数据丢失或中断进程 |
| **主播底层人设与外部 TTS 凭据** | `character_overrides.personality`、自定义主播外部 TTS Endpoint / Key、`external_tts_fallback_to_edge` | 防止对话引导模型自我改写 System Prompt（持久化提示注入）与泄露语音服务密钥 |

---

## 3. 协议与架构设计

### 3.1 复用并扩展 `<cmd>` 控制协议

不引入模型专属的 `tool_calls` 协议，继续沿用 [DJService.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Services/DJService.cs#L125-L131) 与 [ChatViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/ChatViewModel.cs#L1245-L1306) 已经成熟验证的 `<cmd>...</cmd>` JSON 块：

```json
<cmd>{"action":"set_pref","changes":[{"key":"curated_set_size","value":8}]}</cmd>
```

**多变更与容错约定**：
- **单轮上限**：单条 `set_pref` 最多接受 **3 项**变更，超出截断，防止小模型输出失控批量篡改；
- **简写容错**：小模型偶发写成单对象简写 `{"action":"set_pref","key":"volume","value":50}` 时，解析器自动归一化为长度为 1 的 `changes` 数组；
- **混合风险拆分**：若用户一句话同时触发 1 个低风险项 + 1 个中风险项（如「把音量调到 30，再把界面切成英文」），低风险项直接执行并出回执条，中风险项拆为待确认卡片，互不阻塞；
- **同轮组合支持（Phase 2 扩展，架构预留）**：将 `DjResponse` 的单条 `string? Command` 升级为结构化 `DjResponse`（保留兼容 `Command` 属性不破坏现有大量单测，新增 `IReadOnlyList<SettingChangeProposal> SettingChanges`），从而天然支持「声音小一点，再给我放首轻音乐」在同一轮同时生效！

### 3.2 设置注册表与执行器（`IDjSettingController`）

为了避免 `ChatViewModel` 直接耦合 `SettingsViewModel`、`MainWindowViewModel`、`PlayerViewModel`、`ISleepTimerService`、`ISceneModeService` 等十几个对象，引入单一解耦门面：

```
ChatViewModel
   │  解析 <cmd> set_pref → List<SettingChangeRequest>
   ▼
IDjSettingController  (由 MainWindowViewModel 装配并注入 ChatViewModel)
   ├── GetContextSummary()          → 紧凑快照，注入 DJService.BuildStationContextBlock()
   ├── Evaluate(requests)           → 查白名单注册表、归一化值、过滤 no-op 与非法值、按风险分桶
   ├── ApplyAsync(items)            → 在 UI 线程执行、捕获精确 OldValue、触发轻量持久化
   └── RevertAsync(appliedReceipt)  → 按 OldValue 原子回滚并持久化
```

**注册表核心元数据模型（强类型）**：
- `Key`：唯一蛇形键名（如 `"curated_set_size"`）；
- `Risk`：`Low`（直执） / `Confirm`（需确认）；
- `TryNormalize(JsonElement raw, out object normalized)`：强类型解析与边界夹紧（如 `volume` 兼容 `50`、`"50%"`、`"-15"`、`"mute"`；`curated_set_size` 夹紧 `[2, 10]`）；
- `ReadCurrent()`：读取当前真实值；
- `FormatValue(object value)`：输出当前界面语言下的友好展示文本（如 `5 首`、`冬日圣诞`、`30 分钟`、`单曲循环`）；
- `ApplyAsync(object newValue, CancellationToken ct)`：执行变更并返回 `(bool Changed, object? PreviousValue, string? ErrorMessage)`。

### 3.3 提示词上下文注入与 Token 预算控制

为了兼容本地 `qwen3.5:4b` 的上下文与指令遵循能力，必须极度克制提示词体积：

1. **当前电台设置快照**（追加到 `DJService.BuildStationContextBlock()` 尾部，仅约 **80–120 tokens**）：
   ```text
   Current settings: volume=80%, repeat=radio, shuffle=off, set_size=5, tts=on, speech_mix=duck, radio_fx=on, dj_interval=4, theme=dark, palette=mint, spectrum=bars, starfield=on, lyrics=off, compact=off, scene=default, sleep_timer=off, podcast_rate=1.0x, host=马里奥.
   ```
   - 同时让 `commandRules` 中的 `play_set` 示例与说明动态引用当前 `set_size`（不再写死 `5`），彻底消除截图里的事实漂移。
2. **紧凑键清单**（追加到 `commandRules`，约 **150–200 tokens**）：
   - 仅列出当前已开放的 key 与允许值域（按 Phase 渐进开放，Phase 1 仅需 12 个键，不到 120 tokens）；
   - 明确铁律：
     - **纯提问不发指令**：问「每次编排几首？」「现在音量多少？」只据快照回答，**不附 `set_pref`**；
     - **明确要求才发指令**：用户说「改成 8 首」「声音调小」才发 `set_pref`；
     - **越界/敏感项诚实拒绝**：用户让改 API Key、代理、端口、清歌单等，口语说明请去设置页手动操作，**不附控制块**；
     - **中风险项话术匹配**：对于需要确认的项（如切语言），提示词注明「该项需要听众在下方点击确认后才会生效」，避免 DJ 提前说「已经帮你切好了」而实际还在等确认。

### 3.4 三个在源码调研中发现的关键工程细节

1. **关闭/开启 `TtsEnabled` 不得清空聊天历史**
   - 现状：[MainWindowViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/MainWindowViewModel.cs#L726-L731) 订阅了 `SettingsVM.WhenAnyValue(x => x.SelectedLanguage, x => x.TtsEnabled)` 并调用 `SwitchCharacter(SelectedCharacter)`，进而触发 `DJService.Initialize()` 清空 `_chatHistory`（这条后来已按下面的修复拆成两次各自独立的订阅，链接指到的是现在的位置）。
   - 修复：在 `IDJService` 新增轻量方法 `SetTtsEnabled(bool enabled)`，并把 `TtsEnabled` 订阅从 `SelectedLanguage` 拆出，仅同步开关而不重置对话历史。

2. **设置类动作的精确执行时序（不等待 TTS 播完）**
   - 现状：`play` / `next` 等切歌指令为了不打断 DJ 播报，会挂在 `_pendingCommand` 等 TTS 结束后执行。
   - 设置类指令必须**与气泡同步立即执行**（用户说完「切浅色模式」「声音小点」希望立刻看到/听到变化，而不是等 5 秒念完才动）。
   - **TTS 开关的特殊顺序**：
     - 当本轮包含 `tts_enabled = false` 时：**先执行该设置再决定 `willSpeak`**，让 DJ 立刻闭嘴，避免嘴上念「好的我闭嘴了」；
     - 当本轮包含 `tts_enabled = true` 时：**先执行该设置再决定 `willSpeak`**，让本轮回复立刻开口说话。
   - **切换主播的特殊顺序**：若本轮包含 `character_id` 切换，直接完成切换并在回执条显示「值班主播：A → B [撤销]」，不额外触发冗长的自动问候覆盖当前对话。

3. **持久化路径严格隔离**
   - 所有 DJ 触发的持久化写入一律走 `SettingsViewModel.RequestUiStateSave()`（即 `SaveAsync(persistLlmFields: false)`），原样透传磁盘上已有的 `llm_*` 字段与凭据，绝不把设置页里未点保存的草稿写入磁盘。

---

## 4. 新增两项持久化偏好（消除硬编码）

| 字段名 (`settings.json`) | VM 属性 | 类型与范围 | 默认值 | 设置页归属与联动 |
| :--- | :--- | :--- | :--- | :--- |
| `curated_set_size` | `SettingsVM.CuratedSetSize` | `int` (`2..10`) | `5` | **设置页 → 主播与语音（或通用）**：新增「默认编排首数」步进/下拉（`3 / 5 / 6 / 8 / 10` 或数值 `2..10`）。`ChatViewModel` 编排歌单未显式指定首数时读取此值；`DJService` 提示词同步读取。 |
| `dj_transition_interval` | `SettingsVM.DjTransitionInterval` | `int` (`0..10`) | `4` | **设置页 → 主播与语音**：新增「自动串场频率」选项（`0=关闭自动串场` / `1=每首` / `2=高频(每2首)` / `4=适中(每4首)` / `8=偶尔(每8首)`）。`MainWindowViewModel.ShouldSpeakTransition` 读取此值（`0` 时除开台外不自动串场；伴眠/专注模式仍保持各自克制约束，不突破场景上限）。 |

---

## 5. 聊天区 UI 交互设计（`ChatArea.axaml`）

延续现有演播室场记条的克制风格，在 `ChatMessage` 上挂载可选的 `ChatActionAttachment`（纯内存会话态，不污染发送给 LLM 的 `_chatHistory` 文本）：

### 5.1 低风险回执条（内嵌在 Assistant 气泡底缘，单行紧凑）

```text
┌────────────────────────────────────────────────────────┐
│ 好的，以后默认都给你编排 8 首歌，Let's-a go!            │
├────────────────────────────────────────────────────────┤
│ ⚙ 默认编排首数：5 首 → 8 首                     [撤销] │
└────────────────────────────────────────────────────────┘
```

- 点击 `[撤销]`：立即回滚至 `5 首` 并持久化，底部条原地切换为弱化态 `↩ 已撤销（恢复为 5 首）`。
- 若单轮改了 2~3 项（如音量 + 深色模式），每项独立一行或合并提供 `[全部撤销]`，保持清晰不拥挤。
- 若目标值与当前值相同（no-op），不渲染回执条（静默忽略）。
- 视觉规范：复用现有主题色 Token（`C_3356F5C4` 边框、`C_FFB9FFE8` 强调字、`C_223D3D4F` 分割线），同步通过 Dark / Light + 5 套配色主题的 WCAG 对比度检查。

### 5.2 中风险确认卡片（Phase 2）

```text
┌────────────────────────────────────────────────────────┐
│ 没问题，点击下面确认后我会把界面切换到英文。            │
├────────────────────────────────────────────────────────┤
│ ⚙ 确认修改设置                                         │
│ • 界面语言：中文 → English                             │
│                              [确认修改]     [取消]     │
└────────────────────────────────────────────────────────┘
```

- 点击 `[确认修改]`：执行变更，卡片收拢为「已应用」态并出现 `[撤销]`；
- 点击 `[取消]`：不做任何修改，卡片收拢为弱化态 `已取消`；
- 防过时保护：若期间该设置已被用户在设置页或新对话修改过，点确认前重新读取当前值再执行并更新撤销快照。

---

## 6. 安全与鲁棒性护栏

1. **单向白名单**：仅 `DjSettingRegistry` 中显式注册的 Key 可通过校验，其余一律丢弃。
2. **仅用户输入轮激活**：只有 `ChatViewModel.SendMessageAsync`（用户主动输入/语音转写）解析并执行 `set_pref`；串场、开台欢迎、歌曲故事、播客速读链路完全不挂载设置执行器。
3. **第三方元数据消毒**：继续沿用 `PromptHygiene.StripControlMarkers`，防止恶意歌名/播客简介里藏 `<cmd>{"action":"set_pref",...}</cmd>` 注入。
4. **严格边界校验与异常隔离**：任意一项归一化失败或执行抛错（如天气城市搜不到），不影响同轮其他合法项，也不破坏 DJ 正常聊天；失败项在气泡底部给温和提示（如 `未找到城市“火星”，天气设置未改动`）。
5. **小模型容错与防幻觉**：
   - 支持常见别名宽容映射（例如模型输出 `"theme":"dark"`、`"repeat":"one"`、`"palette":"christmas"` 时，归一化器可做安全同义词折叠，同时严格限定到白名单最终值）；
   - 不对 `set_pref` 做激进的“启发式正则补发”（与 `play` 不同——宁可漏改让用户再说一句，也绝不在闲聊时误改用户设置！）。

---

## 7. 分阶段实施路线

### Phase 1：核心闭环 + 17 项低风险偏好（已确认首批范围）
- **新增 2 项持久化偏好**：`curated_set_size`（解决截图痛点）与 `dj_transition_interval`，并同步在设置页「主播与语音」页签提供手动配置入口。
- **核心引擎**：`DjSettingRegistry`、`IDjSettingController`、`set_pref` 解析与评估、设置快照注入 `DJService`、`SetTtsEnabled` 拆离防清历史。
- **UI 回执**：`ChatMessage` 附件模型 + `ChatArea.axaml` 单行回执条与「一键撤销」。
- **首批 17 项低风险**：
  - 播控与声音（12 项）：`curated_set_size`、`volume`、`repeat_mode`、`is_shuffled`、`sleep_timer`、`scene_mode`、`podcast_playback_rate`、`tts_enabled`、`speech_mix_mode`、`radio_sound_fx_enabled`、`dj_transition_interval`、`favorite_current`；
  - 外观视觉（5 项）：`theme_mode`、`accent_palette`、`spectrum_style`、`enable_starfield`、`show_lyrics_in_stage`。

### Phase 2：其余低风险项 + 中风险确认卡片（9 项）+ 同轮组合指令
- **补齐剩余 4 项低风险**：`compact_mode`、`compact_mode_topmost`、`compact_show_lyrics`、`weather_city`（异步地理编码校验）。
- **引入中风险确认卡片**：开放 B 类 9 项（`character_id`、`character_edge_prosody`、`language`、`sleep_timer_close_app`、`close_action`、`listener_profile_enabled`、`music_source_policy`、`music_provider_enabled`、`open_subsonic_quality`）。
- **同轮组合指令**：支持「改设置 + 点歌/切歌」在同一次回复中协同执行。

### Phase 3：离线降级与体验打磨（2026-12-19 已实现，见 §10）
- 未配置 AI 或 LLM 故障时的本地快速口令通道（覆盖音量、静音、定时、循环、深浅色等高频刚需指令）；
- 补全 WCAG 对比度门禁覆盖新增回执/确认卡片 Token；
- 双变体测试：日常流水线只跑精简变体，完整变体在发版门禁里跑；这一批两个变体的桌面测试各跑了一遍（§10.3）。

---

## 8. 自动化测试与验收规划

- **协议与解析单测**：合法单/多变更、简写兼容、超出 3 项截断、畸形 JSON、未知/敏感 Key 拒绝、与 `<cmd>` 播放指令共存、纯闲聊不误触发；
- **归一化与注册表单测**：每项设置的值域夹紧、相对音量边界（0/100）、睡眠定时边界、no-op 检测、撤销精确还原；
- **生命周期与副作用回归**：
  - 改 `tts_enabled` 不清空 `_chatHistory`；
  - `tts_enabled: false` 当轮立即静音、不朗读本句；
  - `RequestUiStateSave()` 不覆盖设置页未保存的 LLM 草稿；
  - `curated_set_size` 修改后，下一次“给我编一组歌”真实生效且跨重启持久化；
  - `dj_transition_interval` 修改后，`ShouldSpeakTransition` 按新间隔触发（含 `0` 关闭自动串场）。
- **UI Headless 测试**：回执条显隐、撤销按钮状态切换、确认卡片确认/取消流转、中英文动态切换。

---

## 9. 已确认的决策记录

1. **Phase 1 范围**：将 5 项外观视觉（深浅模式、配色主题、频谱样式、背景动效、舞台歌词）与 12 项播控/声音合并纳入首期（共 17 项低风险）。
2. **风险分级**：「切换值班主播 (`character_id`)」与「主播语速/音调 (`character_edge_prosody`)」均归入中风险确认卡片（Phase 2）。
3. **设置页同步暴露**：新增的「默认编排首数」与「DJ 自动串场频率」同步在设置页「主播与语音」页签提供手动配置入口。

---

## 10. Phase 3：本地口令与对比度门禁（2026-12-19）

两项都做了，桌面与 Android 共用规则。本地口令的修改回执与撤销已在模拟器验证；首轮真机验收（2026-12-20）查出配了大模型时口令反而不生效，已修，见 §10.4。播控口令（暂停 / 下一首 / 继续播放）同日起也直接生效，见 §10.6。

### 10.1 本地设置口令

没配置大模型、或调用失败时，桌面早有按本地规则点歌的通道；设置这边此前只能提示去设置页改。现在多一条同口径的通道：规则在核心库（`DjLocalSettingRules`），两端只做接线——桌面在[没配置](../../AIRadio.Desktop/ViewModels/ChatViewModel.cs#L845)与[调用失败](../../AIRadio.Desktop/ViewModels/ChatViewModel.cs#L900)两个分支里先落实，Android 的接法见 Android 设计文档 §30.2。2026-12-20 起配了大模型时整句正好是口令的也先落实（§10.4）。

- **认哪些**（[清单](../../AIRadio.Core/Services/DjLocalSettingRules.cs#L57)）：音量与静音（「音量调小一点」「音量调大一点」「帮我静音」「请静音」都认，相对增减按现在的音量算）、睡眠定时（分钟数、「半小时」「一个半小时」、「30 分钟后停」「播完这首停」、取消）、循环（单曲 / 列表 / 顺序 / 电台模式 / 关掉；说「电台」要带「模式 / 连播」，「打开电台」「回到电台」不算）、随机（开 / 关）、深浅色（深 / 浅 / 跟随系统）。一句话按标点分段，一段一条，同一项说了两遍取头一个，至多三项。
- **怎么守住 §6 第 5 条**（不做启发式补发，宁可漏改）：每条口令都要求整段话正好是那一句（[认法](../../AIRadio.Core/Services/DjLocalSettingRules.cs#L88)）。带问号的不认；「能不能单曲循环」「单曲循环可以吗」这种商量口气的不认；「我喜欢单曲循环」「一直单曲循环挺好的」不认；只说「随机」「自动」「顺序」两个字的也不认；超过 60 字不认。带着「的话 / 如果」的不动音量；在要一组歌的句子里不动音量（「推荐几首有点吵的歌」说的是歌）；点歌的句子里不改设置（[判断](../../AIRadio.Core/Services/DjLocalSettingRules.cs#L97)：「我想听周杰伦的歌，声音大一点」要的是歌），裸歌名不算点歌——「深色模式」「单曲循环」本身就像歌名。改完拿 688 句真实说法查过误触：认出的 50 句全是真口令（提交前复查又查了一遍，早先认可的「回到电台」是误判，已收窄，见 Android 设计文档 §30.8）。
- **与点歌的关系**：这句话认得出点歌（按既有的本地点歌规则）就只点歌、不改设置；认不出点歌才落实设置；都没命中时 DJ 回一句固定的（[回话](../../AIRadio.Core/Services/DjLocalSettingRules.cs#L187)）——改了「好，已经调好了。」，本来就是这样「现在本来就是这样的。」，改不了「这项设置没改成。」（原因跟在下面），要先确认「这一项要先确认一下。」。
- **落地**：认出来的项交给现成的处理流程（§3.2），校验、本来就是目标值的不出回执、撤销，与大模型发来的 `set_pref` 完全一样。

**已知边界**：一句话里既改设置又点歌的照点歌，设置的那半句不认（「我想听周杰伦的歌，声音大一点」「放一首晴天，单曲循环」：歌照点，设置不动，与 §6 音量兜底那条「聊歌时的『声音大一点』不是指令」同一个口径；要改设置另说一句）；「取消静音」不认；表外的说法不认——听众再说一句，或到设置页改。

### 10.2 回执与确认卡片进对比度门禁

门禁原先只盯强调色上的近黑字，回执条与确认卡片上的文字色对没有登记。补了六对：回执行文字、撤销后的弱化行、确认卡片的标题与条目、错误提示与温和提示、齿轮图标（图形 3:1）、次要按钮。登记以后查出「确认修改」主按钮在薄荷绿配色的浅色档下只有 4.32——它的底色在样式里写死成一个具体颜色（[样式](../../AIRadio.Desktop/Views/ChatArea.axaml#L78)），门禁管不到。改成取强调色，与向导主按钮同一套；另加一条无头界面测试守住「主按钮跟着配色走」（琥珀配色的深色档下底是琥珀强调色）。可见的变化：确认按钮在暖琥珀、冰蓝、冬日圣诞几套配色下跟配色走，原先一律是薄荷绿。

### 10.3 验证

SDK 10.0.404。规则用例 103 条；两端接线另有用例（Android 宿主的对话改设置 62 条、桌面对话页 5 条）。变异：规则 50 处全部捕获（一处第一版把变异写成了空操作，改对后被杀）；Android 接线 10 处捕获 9 处，剩下那处是本地口令路径上的「待确认卡片」——五项口令都是低风险档，按现有清单走不到；桌面接线 6 处全部捕获（第一轮脚本把工程文件放错了层级、静默跑到了核心库工程上，「没有摘要行」要当错误看，改对后重跑）。提交前复查又改了两条口径（点歌的句子里不改设置、「电台」要带「模式 / 连播」），守卫的每一半各做了变异，都被用例抓住（见 Android 设计文档 §30.8）。全量数字见 Android 设计文档 §30.6。

### 10.4 配了大模型时，整句口令直接生效（2026-12-20）

首轮真机验收查出来的（魅族 20，免费向导默认的 glm-4-flash）：没配模型时口令能改，配了模型以后反而不改了——「单曲循环」「把循环模式改成单曲循环」两次都回「已设置」，循环没变、没有回执；「定时半小时」回「系统不支持」。原因是大模型这条路上只有音量带兜底（§6），其余全指望模型发 `set_pref`，轻量模型常常口头答应却不发。

用户裁决：整句正好是本地口令的，配了大模型也直接落实，不去问模型；其他说法照旧交给模型。两端都改——Android 在调模型之前[先走本地口令](../../AIRadio.Android/Services/AndroidRadioHost.Chat.cs#L96)，桌面同样[先走本地口令](../../AIRadio.Desktop/ViewModels/ChatViewModel.cs#L876)。规则没有放宽：只认整句口令，「能不能把循环模式改成单曲循环」「把循环模式改成单曲循环？」照旧交给模型；这句话认得出点歌的也照旧交给模型。

顺带让口令多认几种把要改的那样东西点名出来的说法（[开头](../../AIRadio.Core/Services/DjLocalSettingRules.cs#L46)，只加在循环与深浅色上，其余仍按 §10.1）：「把循环模式改成单曲循环」「帮我把循环改成单曲循环」「把循环设置为列表循环」「循环模式改为顺序播放」「把循环切换成电台模式」「循环模式列表循环」「把主题改成深色模式」「把外观切换成浅色」「把主题设为跟随系统」；定时与随机各认「把 / 将」开头：「把定时设成半小时」「把睡眠定时设为 30 分钟」「把随机播放打开」「把随机关掉」。以「播放」开头的不认（「播放模式改为顺序播放」会被当成点歌）。

音量兜底的口径与本地口令对齐（[判断](../../AIRadio.Core/Services/DjSettingValues.cs#L479)）：点歌的句子里、只是假设的，DJ 嘴上说调了也不补。真机上「我想听周杰伦的歌，声音大一点」曾把音量调高了一档（歌也点了）。听众在问的也不补（[问句的认定](../../AIRadio.Core/Services/DjSettingValues.cs#L373)）：带问号而没有商量口气的（「音量调到最大？」「声音小一点？」）、问现状的（「音量调到最大了吗」「音量是不是太小了」）都算在问；带着商量口气的仍是在提要求（「能不能把音量调大一点？」「可以把音量调小一点吗」）。这一条是第二轮真机验收补的：对 DJ 说「声音小一点？」，默认模型顺着答应「已经将音量调整为 25%」，兜底差点照办。安卓仍为非整句表达保留音量兜底。两端在解析回复后还会过滤点歌时模型明确发出的音量设置，保留其他设置和播放指令，并把能识别的独立调音量承诺改为「音量保持不变」。

常用音量说法这一轮也修了：「音量调小一点」「音量调大一点」「帮我静音」「请静音」原先本地口令认不出（只说一个「调」、方向留在后面的不认，带着「帮我 / 请」的取值时没去掉客气话）。现在[匹配和取值用同一份收拾过的文本](../../AIRadio.Core/Services/DjLocalSettingRules.cs#L107)，配不配模型都直接生效，能撤销。

**语言范围**：循环、定时和外观口令按中文识别。音量另有少量英文说法，如 mute 和 volume 30。

整句校验覆盖所有分句。除「谢谢」等礼貌收尾外，只要有一段无法识别，就把整句交回原有流程，避免「单曲循环，下一首」只处理前半句。音量直接执行只接受完整指令，避免把「音量最大会伤耳朵吗」当作调到最大。点歌判断也检查后半句。模型明确发出音量控制块时，两端都从回复中过滤它，避免覆盖点歌意图。只修正常见的独立承诺分句，不保证能识别任意自由文本。

### 10.5 需要确认的本地口令

默认模型曾把「帮我换一位主播」答成「只有一位主播」。按 2026-12-20 的决定，[本地规则](../../AIRadio.Core/Services/DjLocalSettingRules.Confirmation.cs) 只生成提案，由各端原有控制器校验。点「确认修改」才生效，取消不修改；确认后可撤销。同一轮既有即时设置又有待确认项时，分别显示回执和确认卡。

| 说法 | 确认卡片 |
| --- | --- |
| 帮我换一位主播、把主播换成 Aster | 未点名时按当前主播列表向后选一位，末尾回到首位。生成卡片时固定目标，确认时不会重新轮换 |
| 把界面语言改成英文、切换到中文 | 中英文切换，安卓还支持「界面语言跟随系统」 |
| 关闭口味学习、开启学习我的口味 | 收听画像开关 |
| 关闭聊天学习 | 仅安卓。关闭会清除聊天印象和未归纳的聊天素材。确认前提示撤销只能恢复开关 |
| 把换源策略改成音质优先 | 支持覆盖、稳定、音质三种优先策略 |
| 把酷狗音乐关掉、开启网易云音源 | 仍由当前平台校验音源是否存在、能否关闭。一句话里关一个、开另一个是两项，出一张卡列两项；同一个音源换个叫法说两遍只算一项（[去重](../../AIRadio.Core/Services/DjLocalSettingRules.cs#L144)按音源区分，两端落实时也这样去重） |

**验证**：实机循环、定时、音量和混合点歌见 [安卓验收记录](2026-12-20-zcode-acceptance-handoff.md)。对比基线和工作区的测试文本与补充说法，另在隔离副本分别撤掉两端口令优先、两条兜底守卫、循环、主题、定时、随机扩展，八处都被对应测试捕获。确认卡覆盖指定和轮换主播、取消、确认、撤销以及关闭聊天学习前的提示。

第二轮真机验收的收尾查出三处并已修：常用音量说法本地口令认不出（§10.4）、听众在问的句子被兜底当成指令（§10.4）、两个音源的提案被合并成一项。第三处的来由是去重只按键名：音源启停是同一个键名带不同音源，后说的那个被当成重复丢掉。真机逐项复测过（音量两项与问句在修复后的第一个包上，其余在最终代码的包上，两者只差设置页开关的改动）：「帮我静音」降到 0 并出回执，撤销回到原值；「声音小一点？」模型顺着答应调了，音量不动、没有回执；「关闭酷狗音乐，开启网易云音乐」出一张卡列两项，取消不变，确认后两项都生效，撤销两项都还原；换主播、换界面语言、换源策略、口味学习的卡片各出一次、取消后设置未变；「深色模式」「跟随系统」「定时一小时」「取消定时」当场生效并出回执。

### 10.6 播控口令直接生效（2026-12-20）

第二轮真机验收里手机断了网，对 DJ 说「继续」只得到一句「信号飘了一下」：暂停、继续、下一首原先全靠模型发指令。现在整句正好是一句播控说法的，配不配模型都直接执行，不等模型。规则在核心库、两端共用（[认法](../../AIRadio.Core/Services/DjChatIntentRules.cs#L597)、[回话](../../AIRadio.Core/Services/DjChatIntentRules.cs#L610)），两端在调模型之前各接一处（[安卓](../../AIRadio.Android/Services/AndroidRadioHost.Chat.cs#L100)、[桌面](../../AIRadio.Desktop/ViewModels/ChatViewModel.cs#L826)），执行走的是模型发来暂停、继续、下一首指令时的同一条路。

- **认哪些**：暂停、暂停播放、暂停一下、先暂停；继续播放、恢复播放、接着播放、继续放、接着放；下一首、下一首歌、切歌、切到下一首、跳到下一首。可以带「帮我 / 请 / 麻烦」。
- **不认**：光说「继续」「接着」。它多半是在回答 DJ 的提问（DJ 问「要不要再推荐几首」），照旧交给模型。商量的（「能不能暂停」）、带问号的、否定的、带别的要求的（「继续放周杰伦的歌」是点歌）都不算。
- **「下一首」等于按一下下一首键**：走播放队列，队列空了按电台模式接着推荐。没配模型时它原先被当成「换一首没听过的」（走推荐），现在与配了模型时一致。这是这一轮唯一的口径变化，用户可以否决。
- **回话**：「好，先暂停。」「好，下一首。」「好，接着放。」两端一样。播控没有撤销，也不出回执。安卓这条路径不挑曲目，不登记选曲。

**已知边界**：只认整句；「换一首」照旧是求推荐（没配模型时）或交给模型；没有「上一首」（模型的指令里也没有这一项）；英文说法不认。

**验证**：核心库新用例 36 条（认法、不认的、不是设置口令、回话），安卓宿主 8 条（配了模型与没配模型各三种、光说「继续」仍问模型、点歌句不算），桌面对话页 6 条。拿 2558 句说法查过误触（以前几轮攒下的真实说法加测试里的中文字面量）：会被当成播控口令的只有「下一首」一句，其余三句命中出自这一轮新写的用例数据。变异 6 处全部被抓住。全量数字见[交接记录](2026-12-20-zcode-acceptance-handoff.md) §11.10。

**真机**（安卓，r9 包，2026-12-20 傍晚，配着模型）：「继续播放」「暂停」「下一首」「帮我暂停」各说一次都当场生效，回话就是上面三句，不带回执；「下一首」与按下一首键的表现一致。光说「继续」说了两次都交给了模型，一次模型没调通（回「信号飘了一下」），一次在线（回的是它自己的话），播放都没有自己恢复。整句口令在模型调不通时的表现真机上没有凑上，靠用例守着。桌面端没有做人工验证。
