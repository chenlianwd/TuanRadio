# 2026-12-27 夜间开发、二轮 Review 与第二阶段扩展验收报告

本报告汇总 2026-12-27 在三个本地仓库（`TuanRadio` 主仓库、`TuanRadio.Plugin.Netease`、`TuanRadio.Plugin.Kugou`）完成的全部第一阶段开发、二轮代码审查与修复、第二阶段扩展开发（插件 6 小时歌单缓存与账号隔离、每日电台主题联动 DJ 开场白、批量换源按原音源平台筛选），以及最终离线自动化验证结果。所有改动保留在工作区，未执行 `git commit`、`git push`、`git tag`、版本号修改或 Android 锁文件改动，也未产生任何系统外放声音。

## 1. 总览与各节点验证结果

| 阶段 / 节点 | 范围 | 状态 | 最终验证结果 |
| :--- | :--- | :--- | :--- |
| 前置 Review 修复 | 单源 DJ 守卫、`BatchRematch` 大小写一致、补齐 3 条单测 | 已完成 | 纳入全量回归全绿 |
| 一阶段 · 节点 1 | 插件宿主细节：DJ 搜索跳过预探测省去一次性 `Resolve` 消耗、来源名本地化 | 已完成 | `MusicPluginTests` 与 `PluginManagementPanelTests` 全绿 |
| 一阶段 · 节点 2 | 网易云 / 酷狗插件库能力边界修复（搜索模式拦截 `Lyrics`/`Artwork`）与离线检索版本匹配 | 已完成 | 两库契约套件全绿 |
| 一阶段 · 节点 3 | 个性化每日电台（工作日/周末 × 晨晚默认氛围与 `Note` 主题说明） | 已完成 | 纳入 `AIRadio.Core.Tests` **2,309 / 2,309** 通过 |
| 一阶段 · 节点 4 | AI DJ 串场防复读轮换（Default 6 组 / Sleep 3 组 / Focus 3 组）与临时口味联动 | 已完成 | 纳入 `AIRadio.Core.Tests` **2,309 / 2,309** 通过 |
| 一阶段 · 节点 5 | 对话式临时口味自然表达扩展与点歌/复合句负向边界 | 已完成 | 纳入 `AIRadio.Core.Tests` **2,309 / 2,309** 通过 |
| 一阶段 · 节点 6 | 备份/同步鲁棒性（旧 JSON 兼容、超长/控制字符 `Note`、损坏 JSON、非白名单外链拒绝） | 已完成 | 纳入 `AIRadio.Core.Tests` **2,309 / 2,309** 通过 |
| 一阶段 · 节点 7 | 桌面端非凭据核心 11 组回归 + 沙箱环境失败根因定位 | 已完成 | **116 / 116** 通过（0 失败，29s） |
| 一阶段 · 节点 8 | 二轮深度 Review 修复 + `PlaybackProbe --stress` | 已完成 | `sessions=1000 switches=10000 retained=0 pendingWork=0` |
| 二阶段 · Track A/B | 酷狗 & 网易云插件库账号级 6 小时歌单/曲目页缓存、弱网陈旧缓存回退、切换账号与撤权即时清空；酷狗版本化 ID 跨实例重启稳定性校验 | 已完成 | 两库 `tests/Contract.csproj` 各 4 组契约测试全部通过（`EXIT=0`，0 警告 0 错误） |
| 二阶段 · Track C1 | 每日电台主题说明直通 AI DJ 开场白（`DJService.UpdateProgramTheme` + `LibraryWorkspace` + Windows / Android 接线） | 已完成 | 新增 `DailyProgramThemeFlowsIntoPromptAndOpeningFallbackAndRespectsSceneMode` 通过 |
| 二阶段 · Track C2 | 批量换源按原音源平台筛选（`BatchRematch.OriginFilters` / `ChooseOrigin` + `BatchRematchPanel` 下拉筛选，检索后锁定） | 已完成 | 新增 `BatchRematchOriginFilterSeparatesLegacyPlatformsAndLocksAfterSearch` 通过 |

## 2. 二轮深度 Review 发现并直接修复的问题

1. **中文兜底串场未知歌手量词重复（`AIRadio.Core/Services/DJService.cs`）**
   - 问题：`FormatTrackPhrase` 在歌手未知时返回“这首《神秘旋律》”，新增的伴眠/专注中文兜底句式写成“播一首{nextPhrase}”“把这首{nextPhrase}”，会拼出“播一首这首《神秘旋律》”“把这首这首《神秘旋律》”。
   - 修复：调整为“接下来轻声为你播放{nextPhrase}”“把{nextPhrase}留给此刻的你”“接下来播放{nextPhrase}”，并补充未知歌手 3 组变体单测断言。
2. **临时口味中文串场尾部空格与连续复读（`AIRadio.Core/Services/DJService.cs`）**
   - 问题：中文 `tasteClause` 在全角句号后多出半角空格，且在 6 组曲间模板上每首必附相同句子，违背防复读目标。
   - 修复：抽离 `BuildFallbackTasteClause`，去除中文前导空格、打磨自然措辞，并改为仅在 `mod is 0 or 3` 以两种不同句式间歇呼应（并补充单测验证）。
3. **备份导入 `LibraryList.Note` 控制字符注入防护（`AIRadio.Core/Services/ListeningLibrary.cs`）**
   - 问题：`LibraryBundle.Validate` 仅校验 `Note.Length <= 160`，未拦截 `\r`/`\n` 等控制字符。
   - 修复：补充 `l.Note.Any(char.IsControl)` 拒绝规则并在 `ListeningUpgradeTests.cs` 补齐单测。
4. **慢源搜索路径插件 DJ 授权守卫（`AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs`）**
   - 问题：`SearchSlowProvidersAsync` 未透传 `forDj` 也未校验 `PluginMusicProvider.CanUseForDj` 与 `IsCurrentDjResult`，未来若出现慢源插件可能绕过 DJ 授权检查。
   - 修复：在 `SearchSlowProvidersAsync` 中透传 `forDj`、应用与快速源一致的 `CanUseForDj` 过滤并校验 `IsCurrentDjResult`。

## 3. 各仓库改动清单

### 3.1 主仓库 (`D:\WorkProject\TuanRadio`)
- **插件宿主与批量换源**：`MusicSourceBroker.cs`、`BatchRematch.cs`（大小写归一 + 多旧源平台筛选 `OriginFilters` / `ChooseOrigin`）、`BatchRematchPanel.cs`（插件本地化来源名 + 原音源平台下拉筛选）、`MusicPluginTests.cs`、`PluginManagementPanelTests.cs`、`ChatViewModelTests.cs`
- **每日节目与备份校验**：`ListeningLibrary.cs`、`RecommendationService.cs`、`LibraryWorkspace.cs`（透传节目主题 `programNote`）、`ListeningPanel.cs`、`ListeningWorkspace.cs`、`AndroidRadioHost.Workspace.cs`、`ListeningUpgradeTests.cs`
- **AI DJ 串场、开场白与临时口味**：`DJService.cs`（防复读轮换、临时口味联动、`UpdateProgramTheme` 节目主题开场白）、`StationTaste.cs`、`ChatViewModel.cs`、`AndroidRadioHost.Chat.cs`、`DJServiceTests.cs`、`StationTasteTests.cs`

### 3.2 网易云插件库 (`D:\WorkProject\TuanRadio.Plugin.Netease`)
- `src/Core/Catalog.cs`：将 `if (_library == null)` 守卫前移到 `Operation.Lyrics` / `Operation.Artwork` 之前，修复搜索模式下能力边界泄漏；`OfflineSearch` 补充 `song.Version` 匹配。
- `src/Core/PlaylistCache.cs`（新增）& `src/Core/LibrarySession.cs`：账号隔离的 6 小时 TTL 歌单/曲目页缓存，入缓存前校验字段，上游短暂失败（`Status.Unavailable` 或非致命异常）回退陈旧缓存，遇到 `Status.SignIn`、登出、过期或切换账号时立即清空不泄露。
- `tests/SearchChecks.cs` & `tests/LibraryChecks.cs`：补充搜索模式拒绝 `Lyrics` / `Artwork` 断言，以及 `RunCacheAndIsolationChecksAsync` 缓存命中、陈旧回退、恢复刷新、账号切换隔离与撤权清空契约测试。

### 3.3 酷狗插件库 (`D:\WorkProject\TuanRadio.Plugin.Kugou`)
- `src/Core/Catalog.cs`：同步修复 `Lyrics` / `Artwork` 能力边界并补充 `song.Version` 匹配。
- `src/Core/PlaylistCache.cs`（新增）& `src/Core/LibrarySession.cs`：同步接入账号级 6 小时 TTL 歌单/曲目页缓存、弱网陈旧缓存回退与撤权/换号即时清空。
- `tests/SearchChecks.cs` & `tests/LibraryChecks.cs`：补充搜索模式能力边界、“双版本样本 精选版”精确命中 `sample-collection`、6 小时缓存与账号隔离，以及跨新 `Catalog` 实例重启稳定的版本化 ID（`sample-studio` / `sample-collection`）契约校验。

## 4. 最终自动化验证数据

- **编译检查**：`AIRadio.Core.Tests`、`AIRadio.Desktop.Tests`、`tools/PlaybackProbe` 以及网易云 / 酷狗两套插件契约工程全部 **0 警告 0 错误**。
- **`AIRadio.Core.Tests` 全量**：**2,309 / 2,309 通过**（0 失败，0 跳过，31s）。
- **`AIRadio.Desktop.Tests` 核心 11 组**（`PluginManagementPanelTests`、`MusicPluginPanelTests`、`MusicSourcePolicyTests`、`SendMessage_SongRequest_RespectsPluginDjConsent`、`DjCommandParserTests`、`FirstPlayResolutionTests`、`AppLanguageTests`、`FavoriteSeparationAndSortingTests`、`ListeningProfileDimensionsTests`、`AudioServiceMediaInfoTests`、`DjConversationalSettingsTests`）：**116 / 116 通过**（0 失败，0 跳过，29s）。
- **`tools/PlaybackProbe --stress`**：`sessions=1000 switches=10000 retained=0 managedBytes=427968 pendingWork=0`（0 泄漏，0 残留任务）。
- **两个插件库契约测试**：`TuanRadio.Plugin.Netease` 与 `TuanRadio.Plugin.Kugou` 全部 4 组契约套件通过（`EXIT=0`）。
- **`git diff --check`**：三个仓库均返回 `0`（无行尾空白或冲突标记问题）。

### 沙箱环境限制与待外部条件项（非代码缺陷）
1. **Android 模拟器 / 真机联调**：沙箱内无 `ANDROID_HOME`、`adb` 与 `emulator`，需在本机部署实测。
2. **Windows 凭据管理器**：`WindowsSecureStorageTests`（2 项）在沙箱内因系统凭据管理器权限返回 `Error: 5`。
3. **离线 ICMP `ping`**：`OllamaManagedServerTests:393` 的 `StartStub()` 依赖 `cmd.exe /c ping -n 60 127.0.0.1 > nul`，离线沙箱禁用 ICMP 会立即退出。
4. **网易云 / 酷狗开放平台在线联调**：开放平台正式应用凭证、OAuth / 扫码登录、在线曲库与个人歌单接口需待开放平台资质审批后接入。
5. **未跟踪目录说明**：工作区根目录下 `Microsoft/` 创建于 `2026-12-25 18:29`，早于本次会话，已按安全边界保持原样未删改。

## 5. 早晨本机一键复核命令

```powershell
cd D:\WorkProject\TuanRadio
dotnet test AIRadio.Core.Tests\AIRadio.Core.Tests.csproj -c Release
dotnet test AIRadio.Desktop.Tests\AIRadio.Desktop.Tests\AIRadio.Desktop.Tests.csproj -c Release
dotnet run --project tools\PlaybackProbe\PlaybackProbe.csproj -c Release -- --stress

dotnet run --project D:\WorkProject\TuanRadio.Plugin.Netease\tests\Contract.csproj -c Release
dotnet run --project D:\WorkProject\TuanRadio.Plugin.Kugou\tests\Contract.csproj -c Release

git -C D:\WorkProject\TuanRadio diff --check
git -C D:\WorkProject\TuanRadio.Plugin.Netease diff --check
git -C D:\WorkProject\TuanRadio.Plugin.Kugou diff --check
```

## 6. 人工验收清单（Windows / Android）

- [ ] **插件引导与 AI DJ 授权开关**：在“曲源插件”面板确认启用开关与 AI DJ 独立授权开关生效；关闭 DJ 授权后自动续播不触发插件检索。
- [ ] **批量换源与原音源平台筛选**：收藏中同时存在多个旧平台曲目（如网易云 + 酷狗）时，确认下拉框出现“全部原音源 / 仅筛原音源 · …”选项、检索后与目标源一并锁定、原始来源列显示插件本地化名称且原收藏不丢失。
- [ ] **每日电台主题与 DJ 开场白联动**：在听歌面板生成晨间/晚间节目并点击播放，确认顶部展示工作日/周末对应主题说明，且默认模式下 AI DJ 开场白自然承接该主题（伴眠/专注模式保持克制不强行插入）。
- [ ] **AI DJ 串场与临时口味**：聊天框发送“换点轻松的”“提神一点”“恢复默认”，确认 DJ 串场与下次自动推荐联动生效，且伴眠/专注模式连续串场无重复句式；发送“播放《换点轻松的》”“来一首提神的歌”不被误拦。
- [ ] **Android 联调**：在模拟器部署后检查共享面板 `ListeningPanel`、`BatchRematchPanel` 排版、每日电台主题传递与临时口味联动。

## 7. 分批 Git 提交草案（审核确认后手动执行）

### 主仓库 (`D:\WorkProject\TuanRadio`)
1. `fix(music-plugin): guard DJ search paths, skip resolve probing during search, localize source names, and filter batch rematch by legacy origin`
   - `MusicSourceBroker.cs`, `BatchRematch.cs`, `BatchRematchPanel.cs`, `MusicPluginTests.cs`, `PluginManagementPanelTests.cs`, `ChatViewModelTests.cs`
2. `feat(radio): add weekday/weekend daily program themes, validated notes, and DJ opening theme integration`
   - `ListeningLibrary.cs`, `RecommendationService.cs`, `LibraryWorkspace.cs`, `ListeningPanel.cs`, `ListeningWorkspace.cs`, `AndroidRadioHost.Workspace.cs`, `ListeningUpgradeTests.cs`
3. `feat(dj): sync temporary station taste and daily program theme to DJ transitions with expanded fallback anti-repetition`
   - `DJService.cs`, `ChatViewModel.cs`, `AndroidRadioHost.Chat.cs`, `StationTaste.cs`, `DJServiceTests.cs`, `StationTasteTests.cs`

### 网易云插件库 (`D:\WorkProject\TuanRadio.Plugin.Netease`)
- `feat(catalog): enforce search-only capability boundary, match song version, and add 6h account-scoped playlist cache with stale fallback`
  - `src/Core/Catalog.cs`, `src/Core/PlaylistCache.cs`, `src/Core/LibrarySession.cs`, `tests/SearchChecks.cs`, `tests/LibraryChecks.cs`

### 酷狗插件库 (`D:\WorkProject\TuanRadio.Plugin.Kugou`)
- `feat(catalog): enforce search-only capability boundary, match song version, and add 6h account-scoped playlist cache with stale fallback`
  - `src/Core/Catalog.cs`, `src/Core/PlaylistCache.cs`, `src/Core/LibrarySession.cs`, `tests/SearchChecks.cs`, `tests/LibraryChecks.cs`
