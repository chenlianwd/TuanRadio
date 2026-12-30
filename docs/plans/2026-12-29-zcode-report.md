# 2026-12-29 夜间开发报告 · ZCode

> [12 月 30 日交接](2026-12-30-release-handoff.md)已更新三仓提交与复验结果。下文保留夜间现场记录。§F7 草案已由实际提交取代，§F8 第 5 项的本地提交和第 6 项的三页无头测试均已完成。§A2 的五项观察已有后续处理，设备验收仍待进行。

对应计划：[2026-12-29-zcode-overnight.md](2026-12-29-zcode-overnight.md)。本轮全程只做只读 Git 操作，没有暂存、提交、推送、打标签，没有碰真机、真实账号、线上接口、真实密钥、领包页和系统设置。完整日志在仓库外被 gitignore 的 `release/overnight-1229/`，本文只留脱敏摘要。

状态说明：**通过** = 有实测证据；**失败** = 实测红；**阻塞** = 需要权限、产品裁决或设备；**未跑** = 本轮没来得及；**跳过** = 用例自身按环境跳过。

## 0. 接手基线（22:12）

| 仓 | 分支 | HEAD | 工作区 / 暂存 / 未跟踪 | 领先远端 |
|---|---|---|---|---|
| 主仓 | master | `615251b` | 干净 | 2 笔未推送 |
| 网易云 | main | `6ccbddb` | 干净 | 1 笔未推送 |
| 酷狗 | main | `80db407` | 干净 | 1 笔未推送 |

七个 `packages.lock.json` 的 SHA-256 记在 `release/overnight-1229/a/baseline.txt`，收尾时逐一比对。

## A · 接手与风险排查

### A1. 两批改动复审（主仓 `66e3e5a..615251b` 共 57 个文件，两私仓各 14 个）

逐文件读完三仓两批的源码差异（测试与文档只看了清单）。完整差异落盘在 `release/overnight-1229/a/*.diff`。

**确认没有问题的点（附依据）：**

- Windows 插件启动失败路径：`WindowsPluginPipe.Launch` 在 `VerifyIdentity`、作业分配、恢复线程任一步失败时 `TerminateProcess`，finally 关闭进程与线程句柄；`StartAsync` 的 catch 调 `Close(false)`（释放作业句柄即杀进程），没有任何回退到普通进程的分支。
- 管道对端核验：握手后 `GetNamedPipeClientProcessId` 必须等于刚启动的 PID，否则抛异常走失败路径。
- Android 宿主绑定：`fm.tuanradio.host` 与 `fm.tuanradio.signer` 缺一项、格式错、包名或指纹不符都抛不兼容；两项都没有的旧包跳过（既有校验照常）。`MatchesHost(null, null, …)` 恒真，其余要求 `package == host` 且签名者归一化后 64 位十六进制并等于宿主指纹。
- Android 续传散列为空：`InstallUpdateAsync` 在调下载前已把 `hash == null` 拦成 `ChecksumUnavailable`，`DownloadUpdateAsync` 里的 `hash.ToLowerInvariant()` 不会空引用。
- 续传回退循环不会无限：416 / 异常 206 → 删半包、`offset = 0`、`continue`；下一轮不带 Range，再回 416 时走「非 200 非 206 → 抛异常」。
- 前台服务「待启动即被结束」的竞态：`Finish` 在 `_started == false` 时直接返回，让 `OnStartCommand` 仍先进前台再 `StopSelf`，避免 `ForegroundServiceDidNotStartInTime`。
- 桌面更新关掉自动检查：调度器把令牌传给检查入口，`WaitAsync(token)` 立即返回，迟到的 Velopack 结果由 `ObserveCancelledCheckAsync` 观察，不再落任何状态；取消不算失败也不记成功时间。
- `.trplugin` 打开方式：只写 HKCU 类登记，尊重 HKCR 已有的机器级关联，卸载只清本程序那一份；只在 `IsInstalled` 为真时登记，测试环境不碰注册表。
- 文件转交：先写 `.tmp` 再改名发布，自动重置事件合并通知时每轮取走全部 `.request`；先删再打开（至多一次）。
- 暂存清理：预览用 `FileShare.Read | FileShare.Delete` 握着自己的 `.tmp`，独占探测失败就跳过；`Commit` 在替换前放开。

**发现的问题：** 见 §A2 问题表。

## A2. 问题表（按优先级）

| # | 优先级 | 平台 | 问题 | 复现路径 | 预期 | 实际 | 状态 |
|---|---|---|---|---|---|---|---|
| 1 | 中 | Windows | `tools/publish.ps1` 的签名模板若写裸 `{{file}}`（文档示例就是这样写），路径含空格时会被按空格拆成多个参数 | 开发机路径带空格 + 设置了签名模板 | 整个路径当一个参数 | 拆开、签名失败 | 低危观察，未改（CI 路径无空格；见 §B7） |
| 2 | 低 | 两私仓 | 快照写失败会连带删掉与会话兼容的旧快照；若删除也失败，重启后按 6 小时时效恢复旧顺序 | 刷新首页成功但 `File.Move` 与 `File.Delete` 相继失败 | 保留可用快照 | 丢缓存或恢复旧序 | 审查代理发现，受 6 小时时效约束、无越权，未改 |
| 3 | 低 | 酷狗 | 首页头只覆盖第一页，第二页范围内的顺序变化不会失效旧游标 | 翻到第 2 页后服务端重排第 2 页、首页不变 | 游标失效 | 旧游标继续用 | 已知设计取舍（上游无全量 id 接口），未改 |
| 4 | 低 | 两私仓 | 进程被硬杀遗留 `.tmp`，无清扫 | 写完临时文件、改名前被杀 | 下次启动清掉 | 永久残留 | 纯磁盘残留，未改 |
| 5 | 低 | 两私仓 | Android 快照加密失败不重建 Key，与状态存储不对称 | Keystore 一次性故障 | 与状态存储同样重试 | 快照丢失 | 缓存丢失非用户数据，未改 |

没有发现数据丢失、越权、崩溃或不可播放级别的问题。

## B · 插件和更新可靠性

### B0. 本轮基线实测（SDK 10.0.404，`615251b`，22:17–22:27，`release/overnight-1229/a/baseline-full/`）

| 步骤 | 结果 |
|---|---|
| `dotnet build AIRadio.Desktop -c Release` | 0 警告 0 错误，25 秒 |
| `check-public.ps1` | 通过 |
| `tools/PublicHostChecks` | 20 通过 |
| `AIRadio.Core.Tests` | **2377 通过 / 0 失败**，92 秒 |
| `AIRadio.Desktop.Tests` | **1858 通过 / 0 失败 / 4 跳过**（1862），7 分 35 秒 |

跳过的 4 条：Ollama 真实下载 1 条、Windows 插件实进程 3 条（要样例包）。与上一轮基线一致（1858 + 3 条实进程 = 上一轮带样例包跑出的 1861）。

### B1. 搜索与重试（网易云）— 通过，补了 8 组用例

审查代理确认重试规则与规范逐条相符（`LiveNeteaseCatalog.cs` 391–434 行）。原有用例只盖住业务 503，本轮在 `tests/LiveNeteaseChecks.cs` 给替身加了可抛异常 / 回非 200 的处理器队列，补：

- HTTP 408 / 500 / 502 / 504 各重试一次后成功（4 组）
- HTTP 403 非瞬时不重试；HTTP 401 归为要登录
- 连接异常（无状态码）重试一次
- **调用方在途取消后不重发**，按不可用回复

验证：`dotnet run --project tests -c Release` 6 组全过（`b/netease-managed-1.log`）。变异 2 处均抓住：去掉取消守卫 → 用例以未处理异常失败；从 HTTP 重试集合去掉 500 → `http transient retry 500` 失败。

### B2. 安装与升级（Windows）— 通过，补了 2 条用例

| 子项 | 证据 |
|---|---|
| 多文件拖放不接手 | 原有 `DroppingASingleTrplugin…` 已盖 DragOver；本轮补 Drop 事件上一次拖两个 `.trplugin` 也不接手、卡片照旧 |
| 替换失败保留旧包与原授权 | 新增 `AFailedReplacementKeepsTheInstalledPackageAndItsApproval`：外部句柄不共享删除地握住已安装包，升级返回 false；包字节不变、无 `.previous`、无 `.tmp`、插件身份与 `Selected` 授权不变；松手后同一升级通过 |
| 重复请求、并发审查、取消、损坏包、协议不兼容 | 已有用例覆盖（`MultipleRequestsBeforeStartupAreDeliveredOnce`、`ReviewCanBeCancelled…`、`ImportRejectsTampering…`、`UpdateRequiresConsent…`），本轮全量回归通过 |

两条新用例定向通过（`b/b2-targeted-1.log`）。替换失败由构造保证落在 `File.Replace`：不带锁时后半段升级成功，带锁时只有该调用会失败。

### B3. 身份与隔离（Windows 实进程）— 通过

用今晚 19:35 构建的仓库自带样例包，指纹从包内证书独立算出（`b/pins.ps1`，证书到 2027-01-05）。

| 子项 | 证据 |
|---|---|
| 协议预检、错误宿主/签名拒绝、旧声明兼容 | `PreflightChecksProtocolAndCompanionBindingWithoutReplacingTrustChecks`、`WindowsPluginTests` 协议 99 的包被拒且旧安装不变 |
| 两源一崩另一活 | `TwoProcessesKeepIndependentAccountsAcrossFailureAndRevocation` 通过（1 秒）：中断第一个后恢复、停用、启用、撤权，另一源的会话与分页游标存活。**反序变体** `…_WhenTheSecondStartsFirst`：第二个插件先配对、它的进程先起来（用例末尾断言拉起顺序），同一套探针断言全过，连跑 5 遍全过（`e4/dual-both-orders-2.log`、`e4/dual-reverse-x5.log`） |
| 单源监督与撤权 | `SignedFixtureRunsInSupervisedPipeAndStopsOnRevoke` 通过 |
| **句柄、进程、暂存回收** | 新增 `RepeatedStartsReleaseThePipeTheJobAndTheProcess`：预热 2 轮后测一次，再跑 8 轮与 24 轮各测一次，两次之差 ≤ 4；每轮 `Exit` 都被等到；系统临时目录无 `TuanRadio-Plugin-*` 残留；无孤儿 `WindowsSource.exe` |
| 隔离失败不能降级运行 | 静态：`WindowsPluginContainer` 构造失败 `Dispose` 后重抛，`StartAsync` 的 catch 调 `Close(false)`（释放作业即杀进程）再重抛，没有回退分支 |

**回收用例的三次修正（都记在用例注释里）**：① 缓存同一个 `Process` 对象反复读 `HandleCount` 拿到的是固定值，故意泄漏也不动——改成每次新建实例；② `Process.WaitForExitAsync` 每次留一个要等终结器的登记——测量前先 GC；③ 线程池扩容一次性多 8 个句柄（2 线程 × Thread + Event），8 轮与 32 轮增量相同——断言改成「增长饱和」。定稿后干净代码 2 遍通过（各 13 秒），去掉作业释放的变异 `Actual: 24` 被抓住；去掉管道释放的变异 +16。按类型分组（`b3-handletypes4.log`）只有 Event、Thread 各 +2，确认是一次性扩容。

**环境观察**：系统临时目录有 11 个 `tr-build-*`，是上一轮打包脚本失败时按设计保留的现场（`plugin-publisher.ps1` 失败不清、成功才清），不是本轮创建，按计划未动。

**反序那一轮的教训**：连接顺序跟的是**配对顺序**（配对谁就先连谁），不是扫描结果的顺序。第一版只在测试替身里把扫描结果倒过来，探针走完但顺序断言报 `Actual: plugin.example.first`（`e4/dual-both-orders-1.log`）；改成共用的探针多一个可选参数、第二个插件先配对之后才是真的反序。核心库另有 `DualPluginIsolationAcrossImportOrdersAndFailures(bool reverseOrder)` 盖住两种导入顺序。

### B4. 授权与连接 — 通过（现有用例，计划里的每一句都对到了用例）

计划原文：「搜索缺播放权限时打开对应授权卡，取消不改权限，确认保留旧授权。切源、返回前台、重新连接后旧请求不能更新新卡片。断开时给出可执行的下一步。」逐句读完对应用例，没有发现缺口，本轮未补用例；下表的用例都在今晚的全量里通过。

| 计划的一句 | 用例 | 断言要点 |
|---|---|---|
| 搜索缺播放权限时打开**对应**的授权卡 | `PluginManagementPanelTests.SearchOpensOnlyTheMissingPlaybackGrantWithoutAutoConsent` | 只配了搜索权限的插件，点播它的歌：抽屉出「允许播放」、状态指向这个插件；点开的面板草稿只要缺的那一项（`Requested == Resolve`），勾选是旧授权加新项（`Selected == Search \| Resolve`）；关掉后状态清空 |
| | `MusicPluginTests.SearchWithoutPermissionSkipsPluginAndHidesTransportErrorsAfterReconnection` | 没有搜索权限的插件整源跳过（报告 `disabled`，不发搜索请求）；重连后的传输错误不外露原文 |
| | `MusicPluginTests.QueuePreflightDoesNotAskForAPluginGrant` | 队列预检不向插件要授权（只发一次 Hello） |
| 取消不改权限 | 同上 `SearchOpensOnly…` | 卡片打开时插件实际授权仍是 `Search`（`Granted == Capability.Search`） |
| | `PluginManagementPanelTests.PermissionDraftsSurvivePanelRecreationAndDropOnCancelUpdateOrResignWithoutCrossTalk` 第 2、3 步 | 在一张卡上点「取消」只清这一张的草稿，另一张不受影响；面板重建后草稿原样恢复，但没有自动配对（平台调用 0 次、审批为空） |
| 确认保留旧授权 | 同上 `SearchOpensOnly…` | 草稿勾选从「旧授权 ∪ 新申请」起步 |
| | `PairingRequiresPinAndExplicitSelectionThenSupportsDisableAndConfirmedRemoval` | 已配搜索权限的插件再开「更改授权」，搜索那一项原本就勾着；加勾取流与 DJ 后确认，源就绪、审批带 DJ |
| | `ManagementPanelDistinguishesConnectionFailureSignatureChangeAndReconsent` 第 3 步 | 同签名的新版本新增能力：「需重新授权 / 上次确认 v2 / 新增申请」，给「更改授权」不给「重新连接」 |
| 切源后旧请求不能更新新卡片 | `MusicPluginTests.AggregateSearchDropsCompletedPluginResultsAfterAccountChange` | 聚合搜索在途时插件会话失效：迟到的插件结果被丢弃，只剩另一源的 |
| | `MusicPluginTests.RevocationDuringLibraryReadRejectsStaleResult` | 歌单读取途中会话失效：以取消收场，不返回旧结果 |
| | `MusicPluginTests.GrantsAreOneShotAndSessionChangeInvalidatesInFlightResolution` | 每次取流都向插件要一次新授权；会话在取流途中失效则结果作废；停用该源后不再向插件发请求 |
| | `MusicPluginTests.AutomaticSearchRequiresBothGrantsAndInvalidatesEarlierResults` | 搜索阶段不消耗一次性的取流授权；把源配掉之后已规划的那首不再可播，也不再发请求；撤销后搜索为空 |
| 返回前台 | `PluginManagerTests.ForegroundReturnRetriesExhaustedBindingOnceAndRespectsDisable` | 连接尝试耗尽后回到前台只重试一次（不是每次刷新都重试）；传输恢复后下一次回到前台连上；已停用的不重试 |
| | `AppInfoButtonAndAndroidBindFailureGuidanceAppearWhenCallbackProvided` 末尾 | 回到前台重连成功后「打开配套应用」收起 |
| 重新连接后旧请求不能更新新卡片 | `PermissionDrafts…` 第 4、5 步 | 包升级或换签名后，旧的授权草稿作废（不会被用到新的包或新签名上），另一插件的草稿不受影响 |
| | `ManagementPanelDistinguishes…` 第 2 步 | 签名变了：「身份或域名不符」「请向发布者核实签名」，只给「解除信任」，不给「重新连接」「更改授权」——旧授权不能沿用到新签名 |
| 断开时给出可执行的下一步 | `ManagementPanelDistinguishes…` 第 1 步 | 连接失败（3 次传输尝试后）：「连接失败」「打开插件后返回电台会重试一次」、应用信息、重新连接、诊断（`Status=Ready`、`Failure=Transport Attempts=3`）；传输恢复后点「重新连接」到「已连接」；英文界面同样有 |
| | `AppInfoButtonAndAndroidBindFailureGuidanceAppearWhenCallbackProvided` | 「应用信息」把包名交给回调；配对后出现「打开配套应用」与「关联启动」提示，不自动拉起；打不开时提示「无法打开配套应用」且按钮留着可重试；打开成功后提示消失 |
| | `PluginManagerTests.ExceptionRecoveryCoversTimeoutProcessExitResumeAndDisable` | 握手超时、进程退出、传输失败三类各在 3 次后停；手动重试恢复；只有传输失败享有「回到前台重试一次」；停用后不再连 |

### B5. 两仓歌单缓存 — 通过，补了 4 组用例

审查代理按代码行号确认：账号隔离靠会话生命周期与 `_gate` 串行（登录换 Session 并全清、登出清缓存删文件、跨进程比对 Session），所有请求串行，「退出后迟到写入复活旧会话」不可达；六小时时效用可注入时钟、UTC 比较、强制刷新跳过命中；分页游标不持久化，重启后旧游标一律 `Missing`；加密失败（DPAPI / Keystore）安全降级为空缓存不外抛；快照不含 Cookie 与媒体链接。

原有用例盖住重启恢复、会话不符、损坏、登出清盘、跨账号游标拒收。本轮在两仓 `tests/Live*Checks.cs` 各补 2 组：

- **超过 8 MiB 的快照**：用空格把合法快照补到 8 MiB 以上写回，重启后文件被删。用空格是为了让内容仍是合法 JSON，只有长度那道门能拦。
- **页数超过 256**：把列表页复制成 257 页、每页 Offset 不同（键不重复），重启后被丢弃。只有页数那道门能拦。

验证：两仓托管契约各 6 组全过（`b/netease-managed-4.log`、`b/kugou-managed-1.log`）。变异 4 处全抓住（两仓各去掉长度门、页数门，`netease-mutA/B.log`、`kugou-mutA/B.log`）。

### B6. Android 更新 — 通过（续传部分有用例，前台服务为静态审查）

续传的 200 / 206 / 416 / 异常范围 / 错误前缀 / 版本变化 / 截断 / 重复点击 / 重启重试已有 17 条用例，本轮全量回归通过；`hash == null` 在下载前已被拦成 `ChecksumUnavailable`。空间不足与「连接中途断开」走同一条 IOException 路径，不另写。

前台服务 `UpdateDownloadService` 编不进测试工程，逐条退出路径静态核对：

| 路径 | 代码行为 | 结论 |
|---|---|---|
| `Report(-1)` 后立刻 `Finish()`（下载秒失败） | `Finish` 见 `_started == false` 直接返回；`OnStartCommand` 仍 `StartForeground` 再 `StopSelf` | 不会触发 `ForegroundServiceDidNotStartInTime` |
| 后台起前台服务被系统拒（Android 12+） | `StartForegroundService` 抛出，`Report` 的 catch 记 Debug 日志，下载照常、无通知 | 设计允许（不主动申请通知权限） |
| `StartForeground` 本身失败 | catch 里 `_started = false`、`StopSelf`；后续 `Report(percent)` 因 `_started && _active` 为假不再发通知 | 降级为无通知下载 |
| Android 14+ 缺类型权限 | 清单已加 `FOREGROUND_SERVICE_DATA_SYNC`，`[Service(ForegroundServiceType = TypeDataSync)]` | 已覆盖 |
| Android 15 的 dataSync 六小时超时 | `OnTimeout` → `StopSelf`；`_started` 未复位，后续 `Notify` 发的是普通通知 | 23 MB 包不可能触发；记为观察 |
| 进程被杀 | 不自动重启下载，由用户点重试续传 | 设计如此 |

### B7. Windows 更新及打包 — 通过（有用例），一处低危观察

更新侧：关闭自动检查取消在途请求、手动超时保留旧提示、并发点按只发一次、失败提示，`UpdateAutoCheckSchedulerTests` 14 条、`UpdateSharedStateTests` 30 条、`AppUpdateServiceTests` 10 条全过。

打包 `tools/publish.ps1` 静态核对：`dotnet publish`、`check-public`、签名、压缩、`vpk pack` 任一步失败都 `throw`；旧产物只在各自步骤成功前才删除，**不同版本的旧产物不受影响**；同一版本重跑时压缩前会先删旧 zip（本批之前就有的行为，未改）。签名模板可选，不设时产物与以前一致。

**观察 #1**（未改）：`Invoke-CodeSign` 对裸 `{{file}}` 直接替换、不加引号，文件头注释里的示例正是裸写；路径含空格时会被按空格拆成多个参数。CI 的 runner 路径无空格，本机路径也无空格；只在用户自定义签名模板且路径带空格时触发。属于可选路径，留给用户决定是否补引号。

## C · 播放与队列 — 通过，补了 4 条用例

`AudioServiceEngineContractTests` 原有 45 条已覆盖连续点歌的旧回调丢弃、禁用音源不重试、队列恢复与已清空队列不复活、自然结束与列表循环、睡眠定时拦截。本轮补：

| 计划场景 | 用例 | 证据 |
|---|---|---|
| 单曲循环、地址始终解析不出来 | `RepeatOne_WhenResolutionKeepsFailing_EndsAfterBoundedAttempts` | 解析 1～3 次后不再增长（3 秒后再等 3 秒次数不变）、不开媒体、不在播 |
| 全队不可用 + 列表循环 | `ListRepeat_WhenTheWholeQueueCannotBeResolved_EndsAfterOnePass` | 两首各解析有界、走完一轮即停 |
| 手动切歌与自然结束并发 | `ManualNextRacingNaturalEnd_AdvancesTheQueueExactlyOnce(bool endFirst)` | 两种到达顺序都停在 Track2，只开 2 个媒体请求 |

变异：去掉 `ScheduleAfterPlaybackCallback` 里的 `requestId == _playRequestId` 校验 → 「先结束、后手动」跳到 Track3，用例失败（`c/c1-race-mut4.log`）。另外两道守卫（`OnEngineEndReached` 顶部的代次校验、续播前的意图版本校验）单独去掉时结果仍正确，属纵深防御。

**音频焦点（Android）— 静态审查通过**：焦点处理全在 `AIRadio.Android/Platform/AndroidPlaybackEngine.cs`，测试工程编不到，只能逐条读。`Gain` 只在 `_suspendedForFocus` 为真时续播，而该标志只在 `LossTransient` 且 `PlayWhenReady` 时置位；用户从界面暂停走引擎 `Pause()`、从通知栏或蓝牙暂停走 `RadioSessionPlayer.HandleSetPlayWhenReady` → `_host.Pause()` → 引擎 `Pause()`，两条路都清掉 `_suspendedForFocus` 并释放焦点（监听器随之摘除，迟到的 `Gain` 因 `ReferenceEquals` 不成立被忽略）。用户已暂停时来的 `LossTransient` 不置位。永久丢失暂停并释放焦点，不会自动续播。涉及真机、蓝牙、听感的项单列待验。

**Windows 媒体控制**：`SmtcServiceTests` 8 条覆盖按钮分发、状态映射、时间线；SMTC 按钮全部由用户触发，没有自动恢复路径。

**验证**：`AudioServiceEngineContractTests` 49 条全过（`c/c-engine-contract-all.log`）。

## D · AI 电台与收听体验 — 通过（现有用例已覆盖，本轮核对映射）

| 计划场景 | 现有用例 |
|---|---|
| 手动点歌抢占推荐 | `RadioOrchestratorTests.OpeningCannotReplaceNewerSelectionThatIsStillResolving`、`AudioServiceEngineContractTests.DelayedDjSelection_CannotReserveOrSubmitAfterManualSelection` |
| 串场中切歌、旧回调不得恢复过期串场 | `RadioOrchestratorTests.OpeningDoesNotWaitForSpeech_AndChangingTrackDropsLateSpeech`、`AudioServiceEngineContractTests.EndingAnnouncementCannotRestartMusicAfterManualStopOrPause` |
| 切换主播 | `DJServiceTests.GenerateTrackIntroductionAsync_InFlightCharacterSwitchDropsStaleEntry`、`Initialize_CharacterSwitchClearsTransitionMemory` |
| TTS 失败不阻塞播放 | `AudioServiceEngineContractTests.TtsStartFailure_EmitsErrorAndResetsState`、`TtsPauseMode_DoesNotDeadlockOnDelayedEnginePaused` |
| 超时、空候选、单源失败 | `RadioOrchestratorTests.FailureFallbacks_ModelTimeoutSingleSourceFailureAndEmptyCandidatesPreserveQueueAndHint`、`StopDuringRecommendation_DiscardsContinuationForTheSameTrack` |
| 无模型时本地控制 | `DjPlaybackControlTests` 4 条、`DjLocalSettingRulesTests` 8 条、`AndroidRadioHostPlaybackControlTests` |
| 主播记忆隔离、关闭学习清除 | `ContinuityTests.ExplicitMemoryIsScopedByDjPersistsAndClearsWithChatLearning`、`MemoryAcknowledgementWaitsForDiskAndForgetSurvivesImmediately`、`ListeningProfileServiceTests.Reset_ClearsMemoryAndDeletesFile` |
| 预告与实际曲序 | `ContinuityTests.ProgramPreviewDoesNotPromiseAnOrderDuringShuffle`、`ListeningUpgradeTests.DailySlotsRetainPriorListsAndNeverStoreUrls` |
| 同名专辑分组、收藏筛选、排除设备私有曲目 | `ContinuityTests.LocalLibrarySeparatesNamesakesAndRanksByAlbumArtistAndSharedList`、`DeviceFavoritesStayLocalAndLibraryCanBrowseUnplayedFiles`、`ListeningUpgradeTests.PortableHandoffIncludesProgressAndRemainingQueueWithoutPrivateTracks`、`PortableDataOmitsLocalPathsHeadersAndCredentialsAndRejectsFutureFormats` |

DJ 服务 84 条、意图规则 51 条、编排器 11 条、连续性 8 条、候选排序 18 条、收听升级 18 条，今晚基线全过。没有发现需要补的场景；收听文档里仍未勾选的三项都是真机、蓝牙、听感或真实局域网接力，按计划单列待验。

## E · 双端易用性和资源

### E1. 测试卫生审计 — 通过，一处观察

- **窗口**：32 个构造真实 `MainWindow` 的测试文件全部设了 `IsExplicitExit`（12-23 那次 56 处的泄漏已清干净）。
- **全局语言**：15 个文件切换到固定语言、以 `AppLanguage.Apply("zh")` 回到中文基线而不是还原原值；多数在 `finally` 里还原。程序集 `DisableTestParallelization = true` 串行执行、基线就是中文，当前全量全绿。**观察 #2**（未改）：若某个切英文的用例在 `finally` 之前抛出且该文件没有 `finally`，后续用例会在英文下跑。属于潜在偶发，不影响产品。
- **计时器**：本轮新加的用例只用 `Task.Delay`，没有自己建 `DispatcherTimer`（对话页签的头像控件自带一个，随窗口关闭摘下即停）。

### E2. 插件面板反复开关 — 通过，补 1 条用例

新增 `AClosedPanelIsCollectable_NothingKeepsItAliveAfterTheDialogCloses`：真实平台装入离线包、配对后，连开 4 个带面板的窗口再关闭，强制 GC 后 4 个面板的弱引用全部不可达。托管订阅在句柄计数上看不出来，所以用弱引用而不是 `HandleCount`。单跑 4 遍、整类 15 条全过（`e/e2-panel-*.log`）。

**观察 #3**：`WindowsPluginPlatform` 的文件监视器握着安装目录，`Directory.Delete(temp, true)` 要等平台 `Dispose` 之后才能成功——用例里把删除放到了平台释放之后。

### E3. 界面状态 — 通过（现有用例）

长歌名、窄宽、深浅色、中英文的面板一致性由 `PluginPanelsConsistentAcrossNarrowWidthThemesLanguagesAndLongTitles`（4 组）覆盖；加载与空状态、注意力筛选由 `AttentionFilterPreservesInputAndExplainsUpgradeAndMissingInstallation` 覆盖；安卓色板由对比度门禁锁住。今晚基线全过，本轮没有发现阻挡操作或错误按钮。

### E4. Android 页签无头测试 — 对话页签已无头化（补 3 条），其余三页仍要抽接口

四个页签视图（`RadioTabView` 1,790 行、`ChatTabView` 817 行、`DiscoverTabView` 2,279 行、`SettingsTabView` 3,354 行）原先都直接绑定具体的 `AndroidRadioHost`，宿主主文件带着安卓 API，测试工程编不到。起初因为工作量大记成「未跑」；但工作量不是阻塞，于是从最小的对话页签下手：

- **产品代码**（本轮唯一的一处，行为不变）：页签读到、调用的那一小片宿主抽成接口 `IChatTabHost`（新文件 `AIRadio.Android/UI/ChatTabHost.cs`，6 个只读属性加 10 个方法），宿主实现它并补「主播名」「积雪线动效开关」两个只读属性，页签只认接口；页签原先直接调宿主的静态方法取简介，改成接口上的一条实例方法（内部转调原静态方法，静态方法与其原有用例不动）。
- **编进测试工程**：页签连同它用到的头像控件、口型动效、文案登记一起编进桌面测试工程（共 5 个文件），新增 `AndroidUi/AndroidChatTabTests.cs` 3 条：挂上宿主后的空状态（顶栏主播名与简介、开场问候里带主播名、4 个快捷提问、清空键不露面、发送键可用、输入框水印；点一个快捷提问经宿主发出）；播报与忙着回复跟宿主走（发送键收成「...」且不可点、快捷提问不可点，回到空闲恢复）；摘下宿主后刷新、重套语言都不抛，再挂回去画面回来。
- **验证**：定向 3/3 通过（`e4/chattab-run.log`）；变异 2 处都抓住——发送键文字不随忙闲变、开场问候去掉主播名（`e4/mut1-send-content.log`、`e4/mut2-welcome-name.log`）；还原后哈希一致、再跑 3/3（`e4/chattab-run-after-mutations.log`）。宿主一侧那条实例方法在核心库补 1 条（`DescribeCharacter_FollowsTheSameRuleAsTheStaticHelper`）。

其余三页（电台、发现、设置）还没抽，做法相同，按页的大小递增；记录在安卓设计文档 §31.3。

### E5. 关于固定长延时

新加的 `RepeatOne_…`、`ListRepeat_…` 各等 3 秒 + 3 秒，目的是观察「解析次数不再增长」，是饱和测量而非掩盖竞态；其余新用例都落在事件或明确的完成信号上。

## F · 最终复审和交接

### F0. 复审后的补做（12-30 00:00 起）

主体跑完后自己再对计划过了一遍，有三处不够，补上了；下文的数字都是补做之后重跑的：

1. **安卓页签无头测试**（§E4）：原先整项记成「未跑」，工作量并不是阻塞。从最小的对话页签下手——抽宿主接口、编进测试工程、补 3 条用例。这是本轮唯一的**产品代码**改动，行为不变。
2. **双插件反序**（§B3）：实进程的双源探针原先只有「第一个先起」一种顺序；共用的探针加一个可选参数，第二个先配对、进程先起来再跑一遍，连跑 5 遍全过。
3. **授权与连接的逐句证据**（§B4）：原先只在总表里写「通过（现有用例）」，没有逐句对到用例。补了对照表，没有发现缺口。

补做之后的验证：主仓全量重跑（§F2）、带样例包的实进程 4 条补跑、Android 隔离构建叠加工作区改动重跑（§F4）；两私仓没有再动，结果沿用（§F3）。

### F1. 本轮改动（补测试为主；产品代码只动了安卓对话页签的宿主接口，行为不变）

| 仓 | 文件 | 行数 | 内容 |
|---|---|---|---|
| 主仓 | `AIRadio.Android/UI/ChatTabHost.cs` | 新文件 | 对话页签只认的那一小片宿主接口（6 个只读属性 + 10 个方法）——**产品代码** |
| 主仓 | `AIRadio.Android/UI/ChatTabView.cs` | +14 / −16 | 宿主字段、挂接与四个绘制方法改认接口；主播名、积雪线动效开关、简介改读接口——**产品代码** |
| 主仓 | `AIRadio.Android/Services/AndroidRadioHost.cs` | +5 / −1 | 实现接口，补主播名与动效开关两个只读属性——**产品代码** |
| 主仓 | `AIRadio.Android/Services/AndroidRadioHost.Characters.cs` | +3 | 简介的实例方法，转调原静态方法——**产品代码** |
| 主仓 | `plugins/Example/DualProbe.cs` | +5 / −3 | 共用的双插件探针多一个可选参数：第二个插件先配对（反序跑法） |
| 主仓 | `AIRadio.Core.Tests/Android/AndroidRadioHostCharactersTests.cs` | +14 | 简介实例方法的规则 |
| 主仓 | `AIRadio.Core.Tests/AudioServiceEngineContractTests.cs` | +67 | 解析失败有界结束 ×2、手动切歌与自然结束并发 ×1（两顺序） |
| 主仓 | `AIRadio.Desktop.Tests/…/AndroidUi/AndroidChatTabTests.cs` | 新文件 | 对话页签无头用例 3 条 |
| 主仓 | `AIRadio.Desktop.Tests/…/AIRadio.Desktop.Tests.csproj` | +3 / −1 | 把对话页签及其 4 个依赖编进测试工程 |
| 主仓 | `AIRadio.Desktop.Tests/…/WindowsPluginTests.cs` | +100 / −2 | 替换失败保留旧包与审批、反复启停的回收、双源反序变体 |
| 主仓 | `AIRadio.Desktop.Tests/…/PluginManagementPanelTests.cs` | +52 | 多文件拖放不接手、面板关闭后可回收 |
| 主仓 | `docs/plans/2026-12-29-zcode-report.md` | 新文件 | 本文 |
| 主仓 | `docs/plans/2026-12-29-plugin-onboarding.md` | +11 | §16 夜间验证，指向本文 |
| 主仓 | `docs/plans/2026-12-10-android-port-design.md` | +34 / −31 | §44 前台服务静态审查结论、§31.3 对话页签无头化；指向三个改动源文件的 39 处行号链接按差异换算 |
| 网易云 | `tests/LiveNeteaseChecks.cs` | +49 | 搜索重试 8 组、快照上限 2 组；替身加处理器队列 |
| 酷狗 | `tests/LiveKugouChecks.cs` | +14 | 快照上限 2 组 |

主仓 14 个路径（11 改、3 新增；已跟踪文件合计 +308 / −54）。**行号链接**：对话页签、宿主两个分部挪了行，安卓设计文档里指向它们的 39 处行号链接按差异的块换算（`e4/relink.sh`），逐处核对目标行内容——38 处与基线相同，1 处是本次改了参数类型的那一行（同一个方法）；顺带看到至少 4 处原本就指到空行或花括号（之前批次留下的），没有动。三仓 `git diff --check` 干净；每个改动文件的行尾各自统一、没有混用（宿主两个分部与测试工程文件是检出时的 CRLF，其余是 LF），`core.autocrlf=true` 入库时统一成 LF。七个 `packages.lock.json` 的 SHA-256 与接手时逐一相同。`AGENTS.md`（被 gitignore）已加两条记录。

### F2. 主仓最终全量（SDK 10.0.404，`615251b` + 上表改动，12-30 00:17–00:27，`release/overnight-1229/f/final-full-2/`）

| 步骤 | 退出码 | 结果 |
|---|---|---|
| `dotnet build AIRadio.Desktop -c Release` | 0 | 0 警告 0 错误，5 秒 |
| `check-public.ps1` | 0 | 通过 |
| `tools/PublicHostChecks` | 0 | 20 通过，9 秒 |
| `AIRadio.Core.Tests` | 0 | **2382 通过 / 0 失败 / 0 跳过**，99 秒（基线 2377，+5） |
| `AIRadio.Desktop.Tests` | 0 | **1863 通过 / 0 失败 / 6 跳过**（1869），7 分 17 秒（基线 1858 / 4 跳过，+5 通过、+2 跳过） |

这是补做之后、带着对话页签接口改动重跑的第二次最终全量（补做之前那次是核心库 2381、桌面 1860 / 5 跳过，`f/final-full/`）。跳过的 6 条与区分：Ollama 真实下载 1 条（设计跳过）；Windows 插件实进程 5 条（要样例包）。其中 4 条用今晚 19:35 的仓库样例包在最终产物上补跑**通过**（`f/f-inproc-fixtures-2.log`）：单源监督与撤权、双源中断恢复（正序）、同一探针的反序、反复启停回收；`DualLivePackages…` 要私仓 0.5.0 联网包与指纹，属**未配置夹具导致的跳过**，本轮未补。补跑后无孤儿进程、无暂存目录残留。

### F3. 两私仓（`release/overnight-1229/f/private-*/`）

| 仓 | HEAD | 托管契约 | 发布 | 真实 Windows 子进程 |
|---|---|---|---|---|
| 网易云 | `6ccbddb` | 5 组通过 | 通过 | 6 组通过（含上面 5 组） |
| 酷狗 | `80db407` | 5 组通过 | 通过 | 6 组通过 |

全部用虚拟资料，没有联网。两仓 `dirty 1` 就是上表的测试文件；补做阶段没有再动这两个仓，结果沿用。「双插件两种导入顺序」由主仓核心库的用例覆盖（全量里通过），Windows 实进程的双源联合探针见 F2（正序与反序都跑）。

### F4. Android 隔离构建（`release/overnight-1229/f/android-2/`，`run-android.sh f/android-2`）

源码用 `git archive` 导出到 `release/` 下的副本（不带 bin/obj），再把工作区里未提交的 5 个改动文件逐个叠加上去（`git status --porcelain`，只读；叠加后与工作区逐字节相同，清单在 `summary.txt` 的 `overlay` 行）。只在副本删掉 SDK 固定文件，用本机 SDK 11.0.101（带 Android 工作负载）与 `-p:RestoreLockedMode=false`。两私仓的 `package.ps1` 要 PowerShell 7.4（本机没有），改跑它内部调用的 `build/android.ps1`。

| 工程 | 结果 | 裁剪告警 | 产物 |
|---|---|---|---|
| 宿主 `AIRadio.Android` arm64 Release | 0 错，67 秒 | **IL2026 为 0**；IL2104 2 条，来自 Avalonia.Android 与 TagLibSharp（既有） | 23.4 MB，`check-public.ps1` 通过 |
| 样例宿主 `plugins/Example/Android/Host` x64 Release（新加的一步，它编得到改过的探针） | 0 警 0 错，37 秒 | — | 13.7 MB |
| 网易云 `src/Android` arm64 Release | 0 警 0 错，17 秒 | 无 | 5.2 MB |
| 酷狗 `src/Android` arm64 Release | 0 警 0 错，17 秒 | 无 | 5.2 MB |

样例宿主要按 `plugins/README.md` 的写法带 `-r android-x64 -p:AndroidKeyStore=False`；不带这两个参数会在它引用的类库的复制步骤报 MSB3030（`example-host-build.log`），还没编到探针，按文档重跑通过（`example-host-build-2.log`）。补做之前的第一次（`f/android/`）没有叠加这一步，三个工程的结果相同。原仓锁文件与接手时一致（七个 SHA-256 逐一 `OK`）。两插件都是开发身份（未传宿主绑定），只做编译与清单核对（清单哈希核对沿用第一次，两私仓源码未变），没有签名、没有安装。

### F5. 没做的、没验的

- **未做**：安卓电台、发现、设置三页的无头化（对话页签已做，§E4）；做法相同，按页的大小递增。
- **阻塞 / 待真机**（按计划不做）：安装版上双击 `.trplugin`、卸载清登记、第二个实例的转交；真实资源管理器拖放的 OLE 数据；前台服务在真机上的通知与退出；正式宿主绑定与错误绑定拒绝；同签名覆盖升级与登录恢复；弱网实播、蓝牙、听感；睡眠唤醒。
- **要用户裁决的观察**（§A2 五条 + §E 三条）：都没有改。签名模板裸占位符遇空格路径这一条，若要在意可以补两行（先替换带引号的 `"{{file}}"`，再替换裸的）。
- **环境**：系统临时目录的 11 个 `tr-build-*` 是上一轮打包失败保留的现场，可按需手动清理；本轮的实进程用例跑完后没有留下插件进程、暂存目录或临时目录。仓库外被 gitignore 的 `release/overnight-1229/` 约 721 MB，其中两份 Android 源码副本（`f/android`、`f/android-2`，含构建产物）占约 650 MB，日志与摘要留下、副本可按需删。

### F6. 逐项状态总表

| 计划项 | 状态 |
|---|---|
| A 接手、基线、两批复审、问题表 | 通过 |
| B 安装与升级 | 通过（补 2） |
| B 身份与隔离 | 通过（补 1 + 反序变体 1；隔离失败不降级为静态） |
| B 授权与连接 | 通过（现有用例，计划每一句对到用例，§B4） |
| B 两仓歌单缓存 | 通过（补 4；3 条低危观察未改） |
| B 搜索与重试 | 通过（补 8） |
| B Android 更新 | 通过（续传有用例；前台服务 6 条退出路径为静态） |
| B Windows 更新及打包 | 通过（1 条低危观察） |
| C 播放与队列 | 通过（补 4；音频焦点为静态） |
| D AI 电台与收听 | 通过（现有用例映射） |
| E 易用性与资源 | 通过（补 1；审计 1 处观察）；对话页签无头化补 3（§E4），其余三页未做 |
| F 复审、全量、私仓、Android、锁文件、diff --check | 通过 |

**暂缓发布的原因**：本轮没有发现需要暂缓的缺陷。真实账号实播、正式绑定、真机升级仍无人验过，与上一轮结论相同。

### F7. 提交信息草案（未执行任何 Git 写操作）

主仓建议三笔：产品代码（对话页签改认接口）、测试、文档。合成一笔也可以，但产品代码与纯测试分开更清楚。

主仓第一笔——产品代码与它的无头用例：

```
refactor:安卓对话页签改认宿主接口以便无头测试

对话页签原先直接绑定安卓宿主，测试工程编不到。把页签
读到、调用的那一小片抽成接口，宿主实现它，页签只认接口，
行为不变；页签编进桌面测试工程，补空状态、忙闲与摘挂
三条无头用例。
```

收的文件：`AIRadio.Android/UI/ChatTabHost.cs`（新）、`AIRadio.Android/UI/ChatTabView.cs`、`AIRadio.Android/Services/AndroidRadioHost.cs`、`AIRadio.Android/Services/AndroidRadioHost.Characters.cs`、`AIRadio.Desktop.Tests/…/AIRadio.Desktop.Tests.csproj`、`AIRadio.Desktop.Tests/…/AndroidUi/AndroidChatTabTests.cs`（新）、`AIRadio.Core.Tests/Android/AndroidRadioHostCharactersTests.cs`。

主仓第二笔——其余测试与共用的探针：

```
test:补齐插件回收、播放竞态与解析失败的回归用例

Windows 插件进程反复启停后句柄与暂存目录不再增长，双
插件按另一种启动顺序再跑一遍，手动切歌与自然结束撞在
一起只推进一次，单曲循环与整队地址解析失败都有限结束；
升级替换失败时保留旧包与授权，面板关闭后可回收，一次拖
多个包不接手。
```

收的文件：`AIRadio.Desktop.Tests/…/WindowsPluginTests.cs`、`AIRadio.Desktop.Tests/…/PluginManagementPanelTests.cs`、`AIRadio.Core.Tests/AudioServiceEngineContractTests.cs`、`plugins/Example/DualProbe.cs`。

主仓第三笔——文档：

```
docs:夜间验证报告与插件、安卓设计记录同步
```

收的文件：`docs/plans/2026-12-29-zcode-report.md`（新）、`docs/plans/2026-12-29-plugin-onboarding.md`、`docs/plans/2026-12-10-android-port-design.md`。三笔合计就是主仓的 14 个路径。

网易云：

```
test:补齐搜索重试与歌单快照上限的用例

搜索对连接异常与 HTTP 瞬时错误各重试一次，非瞬时的
不重试，在途取消不重发；超过大小或页数上限的歌单快照
整份丢弃，不读内容。
```

酷狗：

```
test:补齐歌单快照上限的用例

超过大小或页数上限的歌单快照整份丢弃，不读内容。
```

### 12 月 30 日复审补记

夜间记录保留当时结果。复审后修复了 §A2 第 1 项的签名路径拆分问题，句柄回收断言改为只限制增长。另补了两种迟到响应的回归用例，安卓换版后忽略旧包缺少校验信息的结果，桌面关掉自动检查后忽略仍返回成功的请求。

### F8. 明早人工顺序建议

1. 先完成两插件长期密钥的离线备份（`plugin-publisher.ps1 -Action Backup`，口令 ≥ 16 位、放可信离线介质）。
2. 决定旧开发包的登录数据如何保留（Windows 换 AppContainer、Android 换长期签名都不能覆盖，卸载会丢本地登录与缓存）。
3. 隔离环境验正式宿主绑定与错误绑定拒绝、同签名升级、通知与安装授权往返。
4. 桌面真实拖放与双击、弱网实播、蓝牙。
5. 审核三仓提交信息后自行提交；分发范围与发布另行决定。
6. 安卓其余三页（电台、发现、设置）的无头化要不要排期：对话页签这次只新增一个 33 行的接口文件、页签与宿主改了 4 处就编进来了，三页做法相同、按页的大小递增。
