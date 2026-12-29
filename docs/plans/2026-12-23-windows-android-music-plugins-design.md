# Windows 与 Android 音乐插件重构方案

**12 月 27 日复核**　[旧版能力对照、插件限制和后续验收条件](2026-12-27-music-plugin-capability-audit.md)。当时核对的两款 0.4.0 离线插件都不提供真实音频，开发版已为有搜索和取流权限的非离线插件提供独立的 AI DJ 授权。默认关闭，更新需重新授权时不沿用旧选择。

**12 月 28 日进度**　最近发布标签为 Windows `v1.7.1` 和 Android `android-v1.1.1`。主仓 `d9c498e` 两条 CI 已通过，Windows 1.7.2 和 Android 1.1.2 尚未发布。公开主仓不内置或分发第三方商业音乐平台插件。私有插件 0.5.0 的联调结果及未提交修复见 [§10.21](#1021-三仓推送与-p1-分项验收2026-12-28)。

设计基线为 `8f9a56b`，Windows v1.6.1、Android v1.0.1。前八节记录当时的设计和验收目标，代码链接指向当时版本。第九节起按实施顺序记录变化。相关背景见[复审与原始调研](2026-12-23-music-plugins-review-and-research.md)和[音源合规评估](2026-12-23-music-source-compliance.md)。

## 1. 目标与取舍

保留 GPL 开源主程序。按平台拆成网易云、酷狗两个独立插件项目，各自可构建 Windows 独立进程包和 Android 配套 APK。一个插件可单独安装、升级、停用、卸载和停止维护。用户可以只装其中一个，或完全不装。主程序不内置这两个客户端、下载地址、自动安装器或专用代理，不提供插件市场、第三方订阅列表或自动插件升级。Windows 由用户手动换包，Android 走系统更新。其他来源的授权整改单独跟进。

优先保留用户操作路径、音乐库数据和播放体验。接受三处可见变化。首次升级后需要用户自行安装并重新扫码。受限歌曲不再触发绕过限制的自动换源。没有相应许可或插件时不再默认跨平台补歌词和封面。插件化不能补齐平台授权，自己继续开发和分发的责任仍需单独评估。

| 交付物 | 内容 | 独立发布要求 |
|---|---|---|
| 主仓库 | 两端宿主、通用音乐服务适配器、协议文档、测试用虚拟音源 | 未检出任何真实插件、未安装 Node、无平台账号仍可构建和运行相关功能 |
| 通用协议包 | 版本化消息定义、C# 源生成序列化、错误码、样例及兼容性测试 | 不依赖 Avalonia、Android、播放器实现或平台私有模型 |
| 网易云插件 | 搜索、登录、状态、允许的播放和曲目附属信息 | 自有版本、签名、存储、依赖清单和验证结果 |
| 酷狗插件 | 上述能力及歌单、缓存、验证和会话刷新 | 不依赖网易云插件，独立管理设备与账号状态 |

先用自有音频的虚拟插件验证框架。仅在相应用途已获许可或有明确依据的范围内接入真实服务。插件签名证明来源，不能证明音乐授权。公开分发前独立核对源码、二进制、平台协议和依赖许可。个人实验构建不接入公开 CI 产物、更新源和发布页。

## 2. 用户会看到什么

| 场景 | 目标行为 |
|---|---|
| 新装无插件 | 设置 → 音源保留原有排序、启停和策略，新增“管理插件”。不出现无法使用的扫码按钮。无可播来源时停在待机，给出导入本地音乐和设置音源入口 |
| Windows 安装 | 在“管理插件”选择本地包，先看发布者、签名状态、版本、请求能力和数据用途，再确认启用。首版不自动联网找包 |
| Android 安装 | 先通过系统安装配套应用，回到“管理插件”刷新并启用。无需主程序下载或静默安装 APK。系统卸载与宿主停用分开呈现 |
| 登录 | 仍从设置内打开二维码，明确显示服务与插件发布者。等待扫码、待确认、已过期、刷新、取消、需官方验证、退出确认均有反馈。二维码从插件获取，不交给外部制图服务 |
| 搜索及点播 | 已启用来源参与全源或单源搜索。保留来源标记、同名版本、艺人匹配、音质信息、播放失败原因和手动选版本。DJ 使用同一套资格检查 |
| 酷狗歌单 | 保留列表、曲目、缓存标记、刷新、筛选、桌面排序和按当前顺序连播。按账号隔离，不将同音频不同专辑条目合并。网易云不凭空增加歌单功能 |
| 正在播放 | 两端继续用原播放器、音量、进度、频谱和歌词舞台。Android 保留 Media3 通知、锁屏、蓝牙及音频焦点，插件不另建播放会话 |
| 暂时停用 | 不再调插件或发起新媒体请求，只允许已缓冲内容和现有单连接结束。无法保证时立即停播。退出、撤权、卸载或签名异常立即停止相关播放并清理临时授权 |
| 老收藏缺插件 | 原位置保留，显示“音源未安装”或“需重新登录”。点按进入管理页，不自动联网、换曲或删条目。自动连播跳过不可用项，至多遍历一圈 |
| 插件失联 | 仅对应音源暂不可用。可重试连接，不弹连续提示。播放中的独立有效流可继续，禁止再使用已撤销的凭据 |

界面沿用现有中文、英文文案和主题。宿主渲染固定控件，插件只提供受限数据，不加载插件提供的脚本、任意网页或布局。Android 在外部验证返回时恢复原页面并重新查询会话状态。插件无法满足安全展示或播放条件时，允许用户主动跳转经核实的官方入口。

## 3. 先处理现有耦合点

| 当前入口 | 迁移去向及容易遗漏的行为 |
|---|---|
| [Windows 组合根](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop/App.axaml.cs#L109)、[桌面工程](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop/AIRadio.Desktop.csproj#L51) | 移出双代理启动、端口、自愈、环境注入与退出清理；移出 npm 安装、两个 server 目录和随包 Node。复核原网易代理启动中对酷狗设备身份的引用，两个插件不得互相索取身份 |
| [Android 组合根](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidRadioHost.cs#L183)、[音源注册](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidRadioHost.MusicSources.cs#L13) | 移出原生客户端、账号服务、设备配置、酷狗启动预热和歌单缓存，改注入有效服务快照。保留私服的地址校验与凭据管理 |
| [聚合器](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs#L254)、[音源策略](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/SourcePolicyClasses.cs#L37) | 用现有通用来源集合构造，去掉平台代理及原生构造路径。网易首次单源搜索的较长等待改为宿主封顶的冷启动预算。策略权重、排序和熔断使用稳定 ID，显示名只用于界面 |
| [现有账号仓库](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/MusicAccountStore.cs#L13)、[预检](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Core/Services/Music/Playback/PlaybackPreflightService.cs#L48) | 移出两家 Cookie、设备身份与刷新。预检订阅通用会话变更，取消旧预取。仓库还含 YouTube 浏览器偏好，不得整体删除或随插件导出 |
| [桌面歌单](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop/ViewModels/PlaylistViewModel.cs#L25)、[手机歌单](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidRadioHost.KugouPlaylists.cs) | 改为按歌单能力显示。宿主负责筛选、排序与队列，插件负责分页、账号隔离与缓存。现有本地和同步歌单不迁入插件 |
| [核心歌词](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Core/Services/LyricService.cs#L54)、[手机歌词](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidLyricsClient.cs#L37)、[手机封面](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidCoverArtClient.cs#L34) | 宿主保留 LRC 解析及展示，优先合法本地素材。按当前曲目原源调用，移除默认的跨源补取和本地曲目向外发歌名的路径 |
| [对话设置](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Core/Services/DjSettingValues.cs#L55)、两端设置与发现页 | 从已信任的来源快照生成可用名称与别名，冲突时让用户选。旧名称只用于数据兼容。对话命令不能安装插件、授权账号或越过停用与撤权 |

还要核对 `AIRadio.Desktop.Music` 的编译项、平台专用测试及样本、`scratch` 原型、代理补丁、版本清单、安装脚本、两端工作流、中英文 README、数据指南和第三方声明。只移除当前分发不再使用的组件声明，保留历史发布所需源码与许可记录。无需重写 Git 历史。

## 4. 通用契约和信任边界

宿主保留 [IMusicProvider](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Contracts/IMusicProvider.cs)，每个插件有一个适配器接入现有聚合器，进程间仅传输版本化消息。宿主负责并发、超时、熔断、选源、队列和播放。插件只访问本源，不调用其他插件，也不决定全局回退。

### 4.1 最小协议 v1

| 消息组 | 请求与返回 | 约束 |
|---|---|---|
| 握手 | 协议主次版本范围、插件 ID、音源 ID、版本、能力、语言、限制 | 验证安装身份后才发握手。主版本无交集则停用，未知可选能力忽略，未知必需能力拒绝 |
| 账号 | 查询状态、开始登录、查询进度、取消、退出、会话变更 | 仅返回脱敏显示信息、不透明会话标识、二维码短期资源。轮询由插件合并，取消或过期后不接受迟到成功 |
| 搜索 | 关键词、页大小、游标 → 原源曲目标识、标题、艺人、专辑、时长、版本、权益与回链 | 最小化请求，不传整段对话、画像或其他来源账号。只对用户允许且许可覆盖的来源发请求 |
| 播放 | 曲目标识、版本信息、质量偏好 → 短期媒体授权或结构化失败 | 包含到期时间、允许的请求头、音质、可否预取、试听标识。不能播放时保留具体原因，不退化成空结果 |
| 歌单 | 获取列表、分页取曲、刷新 → 记录、顺序、缓存时间和状态 | 同一列表快照内稳定分页。每项保留独立条目标识和专辑上下文，避免同一音频串版 |
| 词图 | 原源曲目标识 → 歌词、翻译、封面引用、署名和展示范围 | 禁止返回任意本地路径。大资源走有限时效的只读流，限制大小、格式、尺寸和总行数 |
| 管理 | 取消请求、状态变化、清除本源数据、断开、可选诊断 | 默认诊断仅检查本地连通性和版本，未经许可不主动探测平台。不得返回密钥或原始上游错误体 |

首版建议使用 UTF-8 JSON、源生成序列化和显式消息类型。封套含请求 ID、会话代次、剩余超时、操作名与载荷。初值每消息最多 128 KiB，每页最多 50 项，超出则分页或流式传输。限制并发及等待队列，控制消息优先。上述是待验证的设计预算。仅重试幂等读操作，登录创建与退出不盲重发。未知枚举按不可用处理。

### 4.2 身份与权限

- 插件安装身份由发布者签名、包标识与音源 ID 绑定。保留 `netease` 和 `kugou` 历史路由，首个自称同名的插件不能自动接管。旧记录只交给已核验且用户确认绑定的发布者。拒绝重复占用、无效签名、未授权换签和静默降级。首次信任需通过独立可信渠道核对发布者，校验文件哈希不足以建立信任。
- 实际能力取宿主允许范围、平台授权范围、插件声明和用户选择的交集。未确认的能力默认不开。插件不能自行声明本地文件、私网、任意请求头或全局账号权限。网络作用域由宿主固定为公网，沿用地址及每跳重定向校验，私服例外不共享。权限清单只能约束宿主提供的能力，不能代替操作系统隔离。
- 优先采用可直接交给播放器的短期 HTTPS 地址。若确需请求头，仅允许经审查的媒体域名和短期媒体凭证，禁止传递账号 Cookie、刷新令牌或跨域转发敏感头。播放器无法保证时拒绝该流或转官方入口。首个技术验证必须测两端播放、拖动、重签、重定向和锁屏续播，不能默认现有流都适用。
- 插件保管账号材料。宿主不保存二维码、登录密钥、签名 URL 或媒体头到收藏、日志、崩溃报告、模型、TTS。词图、歌名、画像与 AI 推理按用途单独控制。撤权时递增会话代次并取消请求，清预检、媒体缓存与旧词图；晚到响应不得覆盖新账号。

### 4.3 复审后确定的实施约束

#### P1　将短期授权传递到播放器

基线中[上游媒体对象](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Contracts/ResolvedMedia.cs#L68)已有到期时间，解析和缓存写入曾丢失该字段。[现有缓存](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/ResolvedMediaCache.cs#L8)未指定有效期时按十分钟保存，键仅含来源和曲目。[首批实现](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs#L697)对普通来源保留到期时间，插件先使用一次性授权，不复用该缓存。

**落实方式**：将有效期、来源绑定、会话代次、曲目版本和音质选择贯穿预检、缓存与实际播放。读取、写入及交给播放器前均验证当前代次。对插件媒体缺失到期时间时禁止跨请求复用。区分“新建请求有效期”与“已开始播放的授权时限”。单独定义撤权后在途连接和后续拖动、重连行为。

**验证**：虚拟插件返回 90 秒授权，推进测试时钟至第 91 秒再播放，不能重用旧地址。账号 A 请求发出后换 B，再让 A 返回，旧结果不能填回缓存。同一音频不同专辑或质量互不串用。

#### P1　受限后的播放恢复可能绕过首次判断

[主解析](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs#L647)、[桌面快慢两条替代路径](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop/ViewModels/MainWindowViewModel.cs#L1055)和[手机播放器替代路径](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidRadioHost.cs#L1411)都要遵守 §4.4。试验阶段插件曲目禁止自动回退，旧内置来源仍沿用原来的逻辑，迁移时须同步切换。

**落实方式**：由宿主统一记录本次点播意图、指定来源、允许动作与最终原因。所有解析入口、播放错误恢复、DJ 和预检都使用同一决策。缺失原源、权益拒绝、未识别错误禁止自动另搜同曲。用户明确选择独立版本才创建新意图。普通全源搜索仍可并行呈现已获准来源。

**验证**：分别模拟会员限制、地区限制、试听、无插件、首播成功后媒体请求返回拒绝。逐个触发快慢回退、锁屏重试、预检和 DJ 续播，断言其他来源针对该曲的新增搜索、取流均为零，旧收藏 ID 未变化。

#### P1　自用安装与首版签名信任需要共同确定

原方案 §4.2、§5 写了发布者核验与 Android 双向信任，但未规定谁给个人构建建立初始信任。若正式宿主只认固定插件证书，自签插件无法使用。若把文件选择或首次安装视作同意接管历史账号，冒名插件可能获得旧歌单和查询内容。

**落实方式**：首版先明确一种发行组合。建议个人构建由用户离线配置允许的插件签名和来源映射，配套应用核验实际调用宿主的签名。公开宿主只提供通用能力与自有素材示例，不预信任这两家实现。若需正式宿主配个人插件，另做显式配对，先核验再开放能力，不允许仅靠名称接管。不同签名 Android 宿主不能假定可覆盖原正式版，采用独立应用标识并设计非敏感收藏导入。正式版同签名升级与个人版并存分开验收。Windows 每次启动核对实际执行文件及依赖，普通同用户进程不视为安全沙箱。

**验证**：正式与个人宿主分别搭配正确签名、错误签名、同名不同签名、升级换签及卸载重装。任何未获信任的组合不转交账号、历史引用或搜索词。个人版不使用正式发行私钥。

#### P2　停用、退出和断联分开验收

播放器缓冲、分段请求、重连、拖动及远端注销都可能发起网络请求。插件被卸载后宿主无法承诺已替用户完成远端注销。

**落实方式**：普通停用后不再调插件或建立新媒体请求，允许已缓冲内容和现有单连接自然结束。需要请求新分段的流在下一请求前停止，若播放器无法保证则停用即停播。硬性撤权立即停止并关闭连接。用户主动注销单列一次必要的注销操作，离线时明确标出“本机已解绑，远端状态未知”。独立 APK 自发联网不在宿主可强制控制范围，分别记录宿主调用、播放网络及插件自身行为。

### 4.4 失败与换源

复用[解析失败模型](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Contracts/MediaResolutionResult.cs)，另区分未安装、已停用、协议不兼容、插件失联和授权已撤销。来源限制要从搜索探针一直传到播放层。

| 结果 | 自动处理 |
|---|---|
| 地址过期、传输超时 | 在总预算内按许可同源刷新或重试一次，不能升级权益 |
| 搜索无匹配 | 普通全源搜索可显示其他已授权结果。用户指定来源、旧收藏或指定版本不静默替换 |
| 试听、需登录、会员、单购、地区、下架、验证、拒绝、原因未知 | 停止该曲自动取流，提示原因与可用操作。不得通过旧接口、慢源、队列预检或 DJ 再发起同曲替代搜索 |
| 用户主动选择另一合法版本 | 建立独立曲目引用，更新来源、歌词、封面与音质，不覆盖旧收藏 |

前瞻预检沿用现有最多三首的用户体验，仅对允许预取的来源生效。开关、换号与插件更新同时使失效结果退出队列。取消或主动停用不计入网络熔断。

## 5. 两端实施方式

### Windows

1. 由宿主管理按用户安装的独立包。先读取声明并验证签名、文件清单、路径、体积与版本，再解压到独立版本目录。拒绝目录穿越、重解析点及未申明程序。未经用户启用不执行。
2. 首版推荐由宿主启动独立进程，使用仅子进程继承的标准输入输出管道，长度前缀分帧，标准错误只收脱敏诊断。无固定监听端口，无跨用户服务，不把令牌放在命令行。按需启动、空闲退出、限次重启，宿主退出时用 Job Object 管理进程树。
3. **独立进程不等于安全沙箱。** 同用户普通进程可能访问本机文件和凭据。首版只支持核验过的可信发布者。单独验证 AppContainer 或受限身份对网络、专用存储和进程启动的影响；未实现有效隔离前不承诺运行不可信插件。
4. 首选验证现有原生 C# 代码能否满足两端需求，减少插件各维护两套实现。以授权和实测为前提，逐项对照桌面登录、验证、歌单、播放与词图。若原生实现暂缺能力，旧 Node 版仅作为独立的兼容性对照，不能成为宿主隐形兜底。不得为追求一致性恢复受限接口。
5. 更新先在新目录验证握手，用新版本接收后续请求，失败退回仍可信且兼容的上一版。主程序自动更新不得覆盖插件目录、替换签名或恢复旧内置代理。

### Android

1. 每个插件为独立 APK 与独立 UID，首版使用[绑定服务和 Messenger](https://developer.android.com/develop/background-work/services/bound-services)。通过限定的[包可见性声明](https://developer.android.com/training/package-visibility/declaring)发现候选服务，用户确认后显式指定组件绑定。不在宿主进程加载下载的 DLL、DEX 或脚本。
2. 验证插件包名与签名证书，插件也核查每个请求的实际发送 UID 与获准宿主证书。首版个人宿主与个人插件用独立应用标识和开发签名，按预先核验的签名建立双向信任，区分正式与调试证书。不同签名的开放生态另行设计配对，不把同签名权限当成通用方案。未授权调用不得取二维码、歌单、媒体授权或清账号。
3. Messenger 只做快速收发，网络调用移出主线程，按请求 ID 异步回复。大图和大段歌词用限定接收方的只读文件描述符或短期授权 URI，不把整份歌单或图片塞进 Binder。断开时释放句柄与授权。
4. 页面登录或浏览由前台宿主按需绑定；后台播放需要解析时由现有播放服务持有连接，不依赖 Activity 存活。进程被回收时取消挂起请求并限次重连，先重查会话。处理安装、更新、卸载、强停和电池限制。插件不单独常驻，不增加无关权限。
5. 登录材料存插件自己的 AndroidKeyStore 保护区。旧宿主密钥不跨包迁移。退出、清理和撤权设为独立操作，插件不可用时提示用户通过系统清除配套应用数据。Android 主应用继续执行严格裁剪和源生成 JSON 门禁。

## 6. 从当前版本升级

| 对象 | 迁移决策 |
|---|---|
| 曲目标识、收藏、队列、排序与开关 | 复用 [ProviderTrackRef](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Models/ProviderTrackRef.cs)。原样保留前缀和完整 ID，保留版本所需的专辑信息，不按标题重建。允许的本地资料保持可见，过期或不允许留存的服务数据删除 |
| 已登录账号 | 首版不把旧账号凭据交给外部程序。升级提示重新扫码，不自动启动旧客户端。提供无需插件即可删除旧凭据的入口，说明清理范围，不能宣称本地删除等同远端撤销 |
| 歌单与缓存 | 用户整理的本地歌单独立保存。旧平台缓存不跨包复制，重登后重新读取。仅当许可允许才继续六小时新鲜度及离线旧记录，并设置硬性到期；退出、换号或撤权清理本账号缓存 |
| 插件未安装、被卸载 | 保留可合法保存的用户引用，显示缺失状态，安装并确认相同发布者后恢复。清理孤立临时流授权，不回写已过期地址 |
| 旧安装目录和更新 | 检查 Windows 安装版、绿色包覆盖、旧代理残留、Android 同签名覆盖升级。不得自动执行遗留文件。更新后维持已有“更新前暂停则待机”的行为 |

迁移按版本记账，可重复运行。先读取并校验旧数据，再原子写入新状态，保留必要的非敏感回滚副本。首次启动中断不得重复插入收藏或清空原库。清凭据前单独确认，不把明文账号材料放进备份。回退优先停用插件或恢复上一兼容适配器，不能把未授权的旧内置服务重新打开。已公开历史发行物另行处理。

## 7. 分批执行与验收

| 批次 | 可独立验收的交付 | 进入下一批的条件 |
|---|---|---|
| 0 基线 | 固定当时的两端版本、入口和打包清单，建立脱敏的旧收藏、歌单、权限错误与账号切换样本 | 确认哪些用途可接入，哪些只允许虚拟测试；记录冷启动与切歌基线 |
| 1 双端验证 | 同一虚拟来源跑通 Windows 管道和 Android 绑定服务 | 自有音频从搜索到锁屏、拖动、过期刷新、取消均可跑通；不兼容和伪造服务被拒绝 |
| 2 宿主通用化 | 适配器、来源快照、会话事件、通用登录与歌单界面、预检和失败策略 | 无插件、单插件、双虚拟插件都能工作。用模拟拒绝验证所有回退路径 |
| 2B 独立候选版 | 从干净副本生成 Windows 安装版、绿色包、更新包和 Android APK，检查依赖、资源、启动及后台请求，停止随包分发两个内置实现 | 清洁构建、旧版升级与空源待机通过。无需等待私人插件 |
| 3 网易云 | 单独迁移登录、搜索、播放、词图，先验证 Windows 再验证 Android | 无酷狗依赖；账号失效、冷启动、试听和重登符合预期。无授权的功能保持关闭 |
| 4 酷狗 | 单独迁移登录、验证、歌单、缓存、播放和词图 | 无网易依赖；切号、同音频不同专辑、过期缓存、排序连播及锁屏通过 |
| 5 升级和打包 | 清理两个平台专用构建项、遗留代理和分发物，完成数据迁移与用户指南 | 从既有正式版升级、卸载重装、更新失败和迁移中断均保住用户资料。无授权时主程序可独立发布，无需等插件 |

### P2　独立发布前置

第 2B 批必须检查最终发行包和更新包。原先桌面精简测试之后仍有完整打包步骤，本批已改为公开版打包与实物检查，见 §10。第 5 批验证迁移后的兼容性，不作为第 2B 批交付主程序的前提。

### 发布前必须看到的结果

- **宿主独立性**：在没有真实插件源码和 Node 环境的干净副本构建主程序。检查 Windows 发行包、Android APK、依赖清单和启动进程，不能包含两家专用实现、代理、密钥或自动下载安装入口。兼容用历史 ID 允许存在。
- **零意外请求**：测试新装、迁移、启动预热、自动开台、AI 对话、音源诊断、歌词、封面、播放预检、恢复队列和锁屏。缺失、停用或撤权的音源不得收到新业务请求，用户主动注销单列；记录现有连接与插件自主行为，使用本地模拟端点计数并检查脱敏日志。
- **两端回归**：分别验证没有插件、只装网易、只装酷狗、同时安装、版本不匹配。测试中途换号、扫码超时、插件崩溃、卸载、同 ID 冒名、更新时切歌和突然断网。慢插件不得拖过聚合总预算。对比冷启动与热切歌的中位数和第 95 百分位，开工时再定门槛。
- **Windows**：安装版和绿色版、睡眠唤醒、无残留进程、独立升级失败回退、旧配置读取、重启待机。桌面及核心库自动测试通过。
- **Android**：模拟器与至少一台真机验证应用切后台、熄屏、蓝牙、系统回收插件、重新绑定、换包签名、通知栏与锁屏封面。Release 构建保持无新增裁剪问题及零 IL2026。
- **法律与分发**：代码许可、第三方组件、平台接入、音乐内容、词图、地域、AI 用途和数据保存分开记录。发布前按当时条款再核对，明确撤销路径。未通过的项目单独停止分发，不能影响宿主构建。

## 8. 分发、投诉与调研依据

样本按“完整插件、部分外置、同组织扩展、实际投诉、上游停维、官方授权通道”选择。证据限公开文档、仓库与通知，不能推断私下合同、投诉总量、二进制完整内容或被诉概率。

| 项目与证据 | 可核实的做法 | 对 TuanRadio 的意义 |
|---|---|---|
| [MusicFree 移动端](https://github.com/maotoumao/MusicFree/blob/master/readme.md)与[桌面端](https://github.com/maotoumao/MusicFreeDesktop/blob/master/README.md) | 两端说明主程序不集成平台音源，在线搜索、播放、歌单和歌词依靠插件，桌面协议兼容移动端。移动端说明示例过滤会员、试听与付费曲目。桌面仍链接示例仓库 | 最接近双端目标。借鉴协议与能力分离、示例克制。对含扫码和私人歌单的插件，首版继续采用受信任独立进程或 APK。示例过滤属于项目声明，未验证所有第三方实现 |
| [FeelUOwn](https://github.com/feeluown/FeelUOwn/blob/master/README.md)与[网易云扩展](https://github.com/feeluown/feeluown-netease) | 同组织独立维护网易云包。主仓库给出按需安装扩展及一起安装扩展的示例，并提供投诉联络方式 | 分仓方便独立更新。项目指引和一并安装仍能构成实际分发联系。可借鉴投诉入口，不照搬捆绑安装 |
| [LX Music 桌面版使用协议 §1–2](https://github.com/lyswhut/lx-music-desktop/blob/master/README.md) | 主程序说明自行获取平台展示数据，播放地址由用户选择的自定义源返回。协议写有 24 小时清理数据的要求 | 只外置播放地址会留下搜索、歌词和其他数据接入。24 小时是该项目写的规则，不能当成法律免责时限 |
| [Listen1 原通知](https://github.com/github/dmca/blob/master/2017/2017-11-17-Listen1.md)、[反通知](https://github.com/github/dmca/blob/master/2017/2017-12-01-Listen1-CounterNotice.md)、[维护者时间线](https://github.com/listen1/listen1_chrome_extension/issues/113) | 投诉方主张未经允许链接及使用内容，提出移除项目或断开 QQ 音乐链接。维护者称原仓库于 2017-11-28 暂时关闭，随后提交反通知，12-19 恢复 | 免费项目仍可能遭遇托管中断。按[GitHub 流程](https://docs.github.com/en/site-policy/content-removal-policies/dmca-takedown-policy)恢复访问不能证明法院认定合法。预备单源停止分发与独立宿主发布流程 |
| [Binaryify/NeteaseCloudMusicApi](https://github.com/Binaryify/NeteaseCloudMusicApi) | 仓库于 2024-04-16 归档，作者在 README 提到版权并声明停维。它是接口项目，非播放器 | 作为上游停维样本。不能推断收到律师函、败诉或所有分支均停维。主项目不应依赖平台接口永久可用 |
| [Spotify Android SDK](https://github.com/spotify/android-sdk)与[官方说明](https://developer.spotify.com/documentation/android) | 取得用户授权后，App Remote 可控制官方应用，播放和缓存由官方应用承担 | 可将“交给官方应用播放”设计成独立能力。未核实网易云或酷狗提供等价接口，不能承诺回调、锁屏接管或频谱。只具备网页链接时显示“在官方应用或网页打开” |

### 首版范围

1. 公开主程序保留通用接口、本地和私服功能，使用自有或许可明确的样本构建演示插件。首版不做在线市场、第三方订阅列表和自动插件升级。Windows 本地换包、Android 系统更新即可。
2. 一套契约区分可搜索、可读歌单、可打开官方页面、可控制官方客户端、可由宿主直接播放、可展示词图、可用于 AI。每项都可独立关闭。仅允许跳转时，不模拟已播放、不中途叠加 DJ、不虚构进度。
3. 个人测试与公开分发分开。私用仍受平台账号与访问规则约束。恢复公开分发前记录适用接口、授权主体、允许用途、地域、期限、署名、缓存及撤销。用户会员、开源协议和签名身份各自解决不同问题。[酷狗协议](https://m.kugou.com/html/service.html)明确涉及第三方接入，[网易云历史副本](https://github.com/metowolf/Agreement/blob/master/netease/网易云音乐服务条款.txt)只作线索，需另核当前协议。
4. 建立最小投诉流程。在 README 与关于页留联络入口，索取来源、版本、具体作品及权利依据。核实通知并保全记录，按范围暂停相关分发，核查历史附件和更新通道，记录回复。涉及正式通知或反通知时请律师复核。[著作权法](https://ipc.court.gov.cn/zh-cn/news/view-6244.html)与[最高法相关解释](https://www.court.gov.cn/fabu/xiangqing/282671.html)要求结合具体行为判断，不能依据仓库数量、免责声明或其他项目存续时间判断合法性。

## 9. 开工顺序与进度

### 2026-12-23 首批实施

- [协议与运行方法](../../plugins/README.md)已落地。Windows 子进程管道与 Android 两个独立开发签名 APK 在只读 x64 模拟器上分别通过握手、搜索和解析。两个试验程序只使用虚拟目录和保留域名，不访问平台。
- [聚合器适配](../../AIRadio.Desktop.Music/Services/Music/Plugins/PluginMusicProvider.cs)与[测试](../../AIRadio.Core.Tests/Plugins/MusicPluginTests.cs)独立验证来源绑定、能力交集、会话变化、过期、限制原因及快慢回退。试验 ID 限于 `plugin.` 前缀。仅当适配器显式注册时可用，宿主未自动加载任何插件。当前登录、歌单和音源设置不变。
- 实际播放前验证一次性授权。队列中缺授权时重新解析，插件曲目不进入后台预检或远程诊断。时间推进、模拟媒体响应和模拟播放引擎用例不能代替真实播放测试。

### 2026-12-23 双端实播与通用宿主

以下是第 2B 批之前的进度记录。第 1、2 批使用自有音频和独立测试程序验证通用接入。当时仍内置两个客户端。当前公开候选版边界与未完成验收见 §10。

#### 实播记录

[测试步骤](../../plugins/README.md)使用合成 WAV、虚拟账号和歌单。测试插件经管道或 Binder 返回媒体样本，测试宿主用仅监听本机的临时服务提供 302 与 Range 响应。正式适配器先验证绑定与授权，测试程序仅对固定的虚拟曲目映射地址。两端都确认了首播、暂停位置稳定、拖动、续播、撤权停播、排队超过一秒短授权后重新取流、退出停播和取消后晚到结果不再启动引擎。

| 环境 | 实测结果 |
|---|---|
| Windows 子进程与 LibVLC | 800 ms 暂停，跳转后读到 4342 ms，续播到 7057 ms。短授权过期后重新取流，读到 451 ms。四次 HTTP 跳转和传输，子进程正常退出。暂停时拖动出现 LibVLC 预读取日志 `reading while paused`，时钟与断言通过 |
| Android x64 只读模拟器、两个独立 APK 与 Media3 | 780 ms 暂停，4275 ms 恢复，续播到 7039 ms。系统报告 Asleep 且媒体会话为 PLAYING。测试源被强制停止后，已缓冲的音频继续播放，宿主在下一次取流前显式重绑并重新握手。重新取流后读到 781 ms，实际两次 HTTP 跳转和传输，退出后未复现延迟崩溃 |

首轮发现 Media3 主线程还没移除监听器时后台已经释放 Java 对象，已改为等待移除完成，界面关闭仍由播放服务限制等待时间。另一次熄屏后重播申请焦点失败，测试宿主补上媒体播放前台服务和媒体会话后通过。系统音量不变，实测基于播放器进度和 HTTP 请求计数。未验证扬声器波形、真机锁屏卡片交互、蓝牙、真实平台、跨域 CDN 或公网 TLS。正式接入须对引擎实际访问的每跳和重连再做约束。

#### 宿主变化

- [内置源组合](https://github.com/chenlianwd/TuanRadio/blob/41046e9/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.Builtins.cs)与通用聚合器分离。两端接收已核验并完成握手的插件，启动时形成固定列表，单独维护用户启停和顺序。熔断按稳定的来源 ID 计数，切换账号导致的请求取消不算超时。名称和能力来自绑定与握手交集。无插件时不显示通用账号入口。
- [通用账号和歌单](../../AIRadio.Desktop/Views/MusicPluginPanel.cs)按能力显示。用户主动查看账号、本地绘制准许域名的二维码、轮询或取消、确认退出、按游标翻页、从选中曲目开始播放当前页。会话变更取消旧请求并使旧授权失效，当前来源停播。当前页之外不提前取流，跨页连播和版本、音质、词图等尚待扩展。
- [回归测试](../../AIRadio.Core.Tests/Plugins/MusicPluginTests.cs)覆盖空、单、双来源，来源身份冲突、能力缩减、旧响应、禁用、二维码来源、拒绝原因、快慢回退与预检。[共用界面测试](../../AIRadio.Desktop.Tests/AIRadio.Desktop.Tests/MusicPluginPanelTests.cs)覆盖打开设置不主动联网、取消扫码、指定曲目入队和禁用后的清理。

## 10. 第 2B 批交接给 Antigravity（2026-12-23）

**接手先读这里（16:35 验收收尾）**　第 2B 批本地剩余验收、缺陷修复、全量回归与干净副本双端打包校验已完成，详情见 §10.4。工作区未暂存、未提交、未推送、未发布，保留全部未跟踪文件。

- （15:43 复审收尾）Windows 实测旧 bin 目录仍有代理和清单。公开宿主改用 `AIRadio.Desktop/bin/public/` 和独立中间目录，已同步 VS Code、截图脚本和 CI，旧文件未删除。默认解决方案构建零警告零错误，新目录检查通过。公开版强开 Node 及兼容版 publish 两项反向测试均按预期拒绝。
- 修复旧收藏与同名可播放版本误判重复、误切换收藏，Android 点播历史歌曲提示缺少原音源。清理旧凭据改为检查 Windows 返回码和 Android 写盘结果，失败保留缓存，支持重试。修复聚合搜索等待期间换号后仍显示旧结果，只有试验插件时不自动开台。
- 复审后公开版专项 13 项、桌面针对性 216 项、核心插件与 Android 宿主等针对性回归通过。Windows 绿色包、安装版和更新包已重新校验，位于 `release/public-2b-review-win/release/`。开发签名 Android arm64 APK 及程序集检查通过，位于 `release/public-2b-review/AIRadio.Android/bin/Release/net10.0-android36.0/android-arm64/`，仍有两条既有 IL2104。
- **接下来**　见 §10.4：本地验收与修复已收尾，待用户确认后提交/推送以在远端运行三条 CI（含 SDK 10.0.404 锁定还原与 16 KB ELF/v2+v3 签名校验）；如需在独立 Windows 测试账户或 Windows Sandbox 下跑真实交互式双击 `Setup.exe` 升级及真机 Android 验收，另行安排。

**状态**　公开候选版已完成构建隔离和产物检查，发版验收未完成。基线 `8f9a56b`，本次与前几批改动同在工作区，未暂存、提交、推送或发版。接手先看 `git status --short --untracked-files=all`，只看 diff 会遗漏新工程、插件协议、构建规则和本文。保留现场，按 AGENTS.md 先获用户确认再执行写入 Git 的操作。

### 10.1 当前行为

- 根目录 `Directory.Build.props`、`Directory.Build.targets` 默认选择公开版。历史测试以独立的 compat 输出引用旧实现，禁止发布兼容构建。公开版保留本地曲库、OpenSubsonic、Audius、Jamendo、SoundCloud。两个原平台的专用登录、代理、取流、歌单服务、账号预热和跨平台补词图均不再随包启用，Windows 也排除旧酷我、咪咕和 YouTube 实现。仓库仍有旧源码、兼容 DTO 和部分隐藏界面，尚未完成源码拆仓。真实插件、正式配对与授权核验仍未交付。
- 升级沿用原数据格式，保留历史 ID、专辑参数、收藏、队列和缺席音源的排序及禁用偏好。旧来源不可用时拒绝旧直链与按标题换源。Windows 无就绪来源时不自动开台。旧凭据不读取、不转交插件，设置中二次确认才请求删除四个旧凭据项和酷狗歌单缓存。此操作不撤销平台会话。说明已同步 README 中英文、数据指南、发行说明模板及依赖声明。
- `tools/publish.ps1` 移除代理打包。新脚本 `tools/check-public.ps1` 检查路径、程序集标记和产物一致性。三个工作流已改，尚未在远端运行。静态检查不能代替运行时网络观察。

### 10.2 本地验证

1. 在排除专用客户端和代理目录的副本中生成 Windows 绿色包、Velopack 安装程序和完整更新包。三个程序集与暂存目录一致，清单大小、SHA256 和安装程序内嵌更新包核对通过。产物在 `release/public-2b-final/release/`，1.6.2 仅为本机测试版本，未签名。Android arm64 开发签名 APK 在 `release/public-2b-android-final/AIRadio.Android/bin/Release/net10.0-android36.0/android-arm64/`，APK 内程序集存储与构建输出一致，检查链接后程序集通过。两条既有 IL2104，零 IL2026。
2. Android API 36、16 KB 页、x64 只读模拟器离线验证。原包名已有不同签名安装，改用独立包名 `fm.tuanradio.upgradetest` 和对应 FileProvider 标识。前后均用开发签名，旧版冷启动并回写虚构样本，新版覆盖安装后重新启动。设置、在线收藏、旧缓存和播放会话四个文件 SHA256 全部不变，队列仍有两个来源和 album_id。未动真机，模拟器已关闭。样本和旧版副本在 `release/upgrade-2b-old/`，新版模拟器副本在 `release/public-2b/UpgradeSample/`。这些目录均被忽略。
3. 兼容回归核心 2386 项、桌面 1878 项通过，跳过 Ollama 真实下载。随后补充空库待机判断和 Android 默认排序，最终公开版专项 11 项通过，双端重新打包通过。完整兼容回归未在最后两处改动后重跑。Windows 从 `D:/tmp/sdk10` 用 10.0.404 运行，Android 在副本用本机 SDK 11 构建，避免改写仓库锁文件。

### 10.3 接手顺序

1. 优先在隔离 Windows 用户环境验证真实旧安装版更新和绿色版旧目录覆盖，观察暂停重启、空源待机、残留 Node 文件不执行、无旧代理端口与平台后台请求。不要直接覆盖用户日常安装。Android 补正式包名同签名升级、实际页面和联网请求检查。两端补系统凭据清理失败、取消和重试，确认不会误删其他服务。历史公开包没有改变。
2. 从仓库根目录运行 `dotnet test tools/PublicHostChecks -c Release -p:TuanRadioPublic=true`。兼容套件分别运行 `dotnet test AIRadio.Core.Tests -c Release` 和 `dotnet test AIRadio.Desktop.Tests/AIRadio.Desktop.Tests -c Release -p:TuanRadioEnableNodeProviders=false`。检查公开版加 Node 开关、兼容版 publish 均被拒绝。在新副本复跑打包和 Android 工作流的锁定还原、签名及检查步骤，留意 CI 的 SDK、ELF 存储格式和 Velopack 版本差异。
3. 补齐第 0 批性能基线和未覆盖的迁移样本，复审发布说明及源码分发边界，再决定是否推进后续批次。未核验授权前不启用真实平台插件。

### 10.4 验收补齐与修复记录（2026-12-23 16:35）

1. **Android 正式包名同签名升级、界面、联网抓包与凭据清理实测（模拟器 `TuanRadio_API36_16k`）**
   - 在已有旧版 `fm.tuanradio.android`（`versionCode=2`，固定签名 `47f02329`）上写入旧设置（含 `netease`/`kugou` 排序与停用）、旧收藏（`kugou:abc` 带 `album_id=42` 与 `netease:123`）、旧云歌单缓存、旧播放队列，以及 4 个旧凭据槽与 2 个非旧版服务凭据（`opensubsonic-password`、`llm-key-zhipu`）。
   - 用本机固定签名（`AIRadio.Android/signing.local.props`）在仓库外副本构建公开版 x64 APK，经 `adb install -r` 完成正式包名同签名覆盖升级（`versionCode 2 → 3 → 4`，签名保持 `47f02329`）。
   - 启动后 `android-settings.json`、`online-favorites.json`、`kugou-playlists-cache.json` SHA256 不变，队列两条旧曲与 `album_id=42` 保留；电台页显示原音源不可用提示，点播放保持停止；发现页无酷狗歌单入口，点旧收藏提示原音源不可用且不换源；设置→音源仅列公开音源。
   - **联网抓包**：通过本机抓包代理（`adb reverse` + 全局 `http_proxy`）记录冷启动、点击旧曲播放、进入收藏并点旧收藏全过程的外联请求，仅观测到天气服务（`ipwho.is`、`api.open-meteo.com`），零网易云/酷狗/酷我/咪咕/本地代理端口请求，logcat 零异常与旧域名访问。
   - **系统凭据清理实测**：点击「取消」后 6 个凭据槽与缓存均保留；将 `shared_prefs` 设为只读（`chmod 500`）触发 `SharedPreferences.Editor.Commit()` 返回 `false` 时，界面提示「清理未完成，点击重试」且 `kugou-playlists-cache.json` 保留；恢复权限并重试后，缓存被删除，4 个旧凭据槽全部清除，`opensubsonic-password` 与 `llm-key-zhipu` 完整保留，`online-favorites.json` 未受损。
   - 验收完成后已关闭模拟器（未碰真机）。

2. **本轮发现并直接修复的问题**
   - **旧凭据清理面板切换语言不刷新**（实机/模拟器截图复现：切英文后卡片标题与重试按钮变英文，但说明与确认/取消仍停在中文）：[LegacyMusicCleanupPanel.cs](../../AIRadio.Desktop/Views/LegacyMusicCleanupPanel.cs) 改为保存状态并订阅 `AppLanguage.Changed`，支持中英文实时刷新；[SettingsTabView.cs](../../AIRadio.Android/UI/SettingsTabView.cs) 在 `ApplyLanguage()` 同步调用刷新。
   - **Android 二级页返回后二次确认态未复位**（按返回再进「账号」仍停留在「确认删除本机数据 / 取消」）：在 `LegacyMusicCleanupPanel` 增加可见性变化复位（`EffectiveViewportChanged`）与 `ResetPending()`，并在 `SettingsTabView.CloseSubpage()` 显式复位。
   - **Android 旧凭据清理按钮未随主题样式化**（浅色/深色模式下呈现未着色方框）：在 `SettingsTabView.ApplyTheme()` 为说明文字及三个按钮统一套用主题色板与主/次按钮样式，确认与取消改为横向并排；修复后已在模拟器实机截屏复验浅色英文与复位状态。
   - **全新目录清理边界**：[LegacyMusicData.cs](../../AIRadio.Desktop.Music/Services/LegacyMusicData.cs) 在 `File.Delete` 前检查 `File.Exists`，避免 `AppDataDirectory` 尚未创建时抛出 `DirectoryNotFoundException`。
   - **Android ELF 程序集存储校验兼容 .NET 10 / .NET 11**：[check-public.ps1](../../tools/check-public.ps1) 同时兼容 `libassembly-store.so` 与 `libassemblies.<abi>.blob.so` 及其对应中间目录路径，防范 CI（SDK 10.0.404）与本机（SDK 11）差异导致校验误报。

3. **Windows 隔离验证、全量回归与最终干净副本打包**
   - **绿色版旧目录覆盖与 Velopack 包对比**：将 `v1.6.2` 公开绿色包覆盖解压到 `v1.6.1-rc.1` 旧目录（`release/verify-2b-win/portable-overlay/`），残留 `runtime/node/node.exe`、`server/`、`server-kugou/`、`providers-manifest.json` 仍在磁盘，但覆盖后的 `AIRadio.dll`、`AIRadio.Core.dll`、`AIRadio.Desktop.Music.dll` 零旧代理/旧平台标记；对比 `TuanRadio-1.6.1-rc.1-full.nupkg`（4712 项，含 3728 项旧代理/Node 文件）与 `TuanRadio-1.6.2-full.nupkg`（983 项，旧负载 0 项）。
   - **Windows 专项与系统凭据实测**：[UpgradeTests.cs](../../tools/PublicHostChecks/UpgradeTests.cs) 扩充至 17 项全部通过——新增真实 Win32 凭据管理器（`WindowsSecureStorage` 使用独立 GUID 测试键，验证删除、缺失键 `ERROR_NOT_FOUND=1168` 幂等重试及不误删其他服务键）、`UpdateRestartMarker` 暂停重启消费与版本不匹配清理、公开宿主空源待机与旧曲播放/回退/歌词零旧源 HTTP 请求、缺失目录清理边界。
   - **全量回归与最终干净副本打包（含 17:14 提交前全量 Review 14 项修复复验）**（副本均移除 `server/`、`server-kugou/` 及网易/酷狗原生客户端目录）：
     - 本轮提交前复查并补修：插件媒体与扫码链接规范化及控制字符/反斜杠/超长拦截、单次授权有效期宿主封顶、插件会话代次与取消令牌原子切换、登出竞态与迟到登录拦截、预检会话失效经界面线程调度且全变体生效、旧曲恢复/轮播跳过后台预编排与轮播池、唤醒恢复支持插件曲目重新取授权、通用插件面板位图释放顺序/重挂复位/去重退出按钮/桌面动态切语言、旧凭据面板双击守卫与窄屏换行、音源诊断同名去重、Android 发现页忽略大小写与旧收藏入队提示、双端样例工程句柄清理。
     - 公开桌面构建 0 警告 0 错误 + `check-public.ps1` 通过；公开版强开 Node、兼容版 `publish`、Android 非公开构建三项反向拒绝全部生效。
     - `tools/PublicHostChecks`：17 通过 / 0 失败 / 0 跳过。
     - `AIRadio.Core.Tests`：2394 通过 / 0 失败 / 0 跳过。
     - `AIRadio.Desktop.Tests`（`-p:TuanRadioEnableNodeProviders=false`）：1879 通过 / 1 跳过（Ollama 真实下载）/ 0 失败。
     - Windows 干净副本（`release/verify-2b-final-win/release/`，`vpk 1.2.161`）：`TuanRadio-v1.6.2-win-x64.zip`（137.7 MB）、`TuanRadio-1.6.2-full.nupkg`、`TuanRadio-win-Setup.exe`（151.8 MB）及 `releases.win.json` 全部通过 `check-public.ps1` 与 EOF 内嵌包 SHA256 核验；Windows 样例工程 0 警 0 错。
     - Android arm64 干净副本（`release/verify-2b-final-android/AIRadio.Android/bin/Release/net10.0-android36.0/android-arm64/fm.tuanradio.android-Signed.apk`，`1.0.2` / `10002`，固定签名）：0 错误、0 条 `IL2026`、仅 2 条既有 `IL2104`，通过更新后的 `check-public.ps1`；Android 双端样例工程均 0 警 0 错；仓库 `AIRadio.Android/packages.lock.json` 未变动。
   - **发布说明与分发边界复审**：已核对 `release.yml`、`android.yml`、中英文 README、`THIRD-PARTY-NOTICES.md`、`docs/data-and-feedback.md`，更新要点均为 3 条且表述一致，不再声明随包 Node/yt-dlp/双代理；源码仓库仍保留兼容测试用旧源码（见 §10.1），拆仓留待后续批次。

4. **仍待后续执行的项（本次未提交、未破坏日常环境）**
   - 本机无 Windows Sandbox 且无独立测试用户凭据；为避免覆盖用户日常 `%LOCALAPPDATA%\TuanRadio`、`%APPDATA%\AIRadio`、开始菜单快捷方式及真实凭据，未以当前用户直接双击运行 `TuanRadio-win-Setup.exe` 覆盖安装，该交互式安装升级可在独立 Windows 测试账户或虚拟机中补测。
   - 远端 GitHub Actions 三条工作流（`ci.yml`、`release.yml`、`android.yml` 在 SDK 10.0.404 下的 `--locked-mode` 还原、v2/v3 签名与 16 KB ELF 校验）待用户确认提交并推送后验证。
   - Android 真机集中验收与第 0 批性能基线按原计划后续推进。

### 10.5 第 5 批公开单轨收口记录（2026-12-23）

1. **彻底移除旧平台实现与双轨编译分支**
   - 清理主仓内所有内置旧平台客户端与代理负载：删除 `AIRadio.Desktop/server/`、`AIRadio.Desktop/server-kugou/`、`AIRadio.Desktop/scripts/generate-provider-manifest.js`、原生客户端及试验工程（`Native/`、`scratch/AIRadio.NativeProviders.Spike/`）、旧网易云/酷狗/酷我/咪咕/YouTube/yt-dlp 服务与相关账号界面/测试。
   - 移除全仓 `#if TUANRADIO_PUBLIC` 与 `#if TUANRADIO_SLIM_CORE` 双轨条件编译分支（源码检索归零），保留反向构筑守卫（开启旧代理开关或关闭公开开关均拒绝构建）；同步简化 `ci.yml`、`release.yml`、`android.yml`、`tools/publish.ps1` 与中英文 `README`、`plugins/README.md`。
   - 升级兼容性完整保留：历史曲目 ID、收藏、队列、音源排序/停用偏好、`LegacyMusicData`、`LegacyMusicCleanupPanel` 与 `LegacyPlaylistContracts` 维持原语义。

2. **顺手发现并根治的窗口关闭退订泄漏（含无头测试污染修复）**
   - 在 `LegacyMusicCleanupPanel`、`MusicPluginPanel`（含内部 `Library`）和 `SnowDogBadge` 补充监听 `TopLevel.Closed`，确保宿主窗口关闭时立即退订 `AppLanguage.Changed` 及数据源事件（Avalonia 的 `Window.Close()` 触发 `Closed` 而非向子控件派发 `DetachedFromVisualTree`），并增加语言回调中的无应用上下文守卫与单元测试。
   - 为桌面测试中 30 个测试文件共 56 处 `new MainWindow` 补齐 `IsExplicitExit = true`，避免测试清理调用 `window.Close()` 时被关闭确认逻辑拦截而长期驻留，进而导致非 UI 用例切换语言时通过已关闭窗口把绑定 `NullDispatcherImpl` 的 `MediaContext` 写入根 `AvaloniaLocator`、拖垮后续无头界面布局与命中测试。

3. **最终回归与双端校验结果**
   - `AIRadio.Desktop` Release 构建：0 警告、0 错误；`tools/check-public.ps1` 通过；`plugins/Example/Windows` 0 警告、0 错误；反向构筑守卫（`-p:TuanRadioEnableNodeProviders=true` 与 `-p:TuanRadioPublic=false`）均按预期拒绝。
   - `tools/PublicHostChecks`：17 通过 / 0 失败 / 0 跳过。
   - `AIRadio.Core.Tests`：2,172 通过 / 0 失败 / 0 跳过。
   - `AIRadio.Desktop.Tests`：1,772 通过 / 0 失败 / 1 跳过（Ollama 真实下载）。
   - 仓库外干净副本 `AIRadio.Android`（arm64 Release）：0 错误、0 条 `IL2026`（仅 2 条既有第三方 `IL2104`），`tools/check-public.ps1` 通过；Android 双端样例工程（`Host`、`Source`）均 0 警告 0 错误；仓库 `AIRadio.Android/packages.lock.json` 未变动。
   - 下一阶段（交接 Codex）：
     1. **基线与状态**：第 2B 批已于 `41046e9` 推送且远端主 CI（`51393208937`）与 Android CI（`51393208934`）均通过；本第 5 批已按 4 笔本地提交收口为单一公开宿主（待用户确认推送并观察远端 CI）。
     2. **建议推进范围**：先在公开单轨宿主内落**通用插件托管基础层**——Windows 侧异步命名管道与子进程树托管（含异常退出回收、版本/能力握手、信任清单校验）、Android 侧显式包发现/签名指纹核验与重绑生命周期，以及两端「设置 → 插件」配对/启停/诊断入口；全链路先以虚拟插件和自动化测试自证，**不引入任何第三方平台代码**。待托管基础层稳固且授权明确后，再在独立插件仓库推进第 3、4 批。
     3. **环境约束**：本机默认 SDK 为 11.0.101，`AIRadio.Android/global.json` 钉 10.0.404；构建 Android 务必在 `release/` 下的仓库外副本中删除副本 `global.json` 并加 `-p:RestoreLockedMode=false`，严禁改动仓库内 `AIRadio.Android/packages.lock.json`；严禁触碰日常 `%LOCALAPPDATA%\TuanRadio`、`%APPDATA%\AIRadio` 与真实系统凭据槽位。

### 10.6 通用插件托管与双端验收（2026-12-23）

本批只使用虚拟插件。构建、配对、实播与故障复现见 [插件验收说明](../../plugins/README.md)。

1. 共享宿主默认没有授权。用户核对发布者指纹和清单后逐项授权。版本变化需要重新确认，拒绝降级。停用、撤权、替换或断连会使旧会话失效。连接失败最多连续自动重试两次，之后可手动重试。
2. Windows 导入签名包，再次核验后启动独立进程。先纳入作业对象再恢复执行，异步管道核对当前用户和进程。作业对象负责回收进程树，插件仍以当前用户权限运行。Android 按服务动作查找安装包，核对签名、版本、包名和 UID，显式绑定并在断连时重新核验。
3. 双端在设置的音源区域提供配对、权限、启停、重试和解除信任。Windows 可移除副本，Android 由系统管理卸载。搜索、账号和歌单沿用通用协议。Windows 通过受控字节流交给 LibVLC，Android 使用 Media3 自定义数据源。两端在新请求和跳转时校验媒体授权。
4. 复查补齐了媒体请求与撤权检查、插件切换后的资源释放、界面线程调度和 Android 权限控件的读屏兼容。Windows 验证了签名包导入、真实子进程通信、静音 WAV 解码和切回本地曲目。Android 在隔离模拟器验证了错误指纹拒绝、授权、模拟登录、歌单、停用与解除信任，独立样例验证强停重绑、播放、跳转和续期。arm64 正式宿主与测试宿主均在隔离副本构建，仓库锁文件未改动。
5. 普通宿主不会为测试域名开放回环地址。Windows 首版支持可按范围读取的普通音频文件。真机、真实授权媒体服务和第三方插件发布仍待单独验收。未加入真实平台代码、在线插件市场或自动安装。
6. 复审修复了插件与内置源重名时从列表消失、Windows 冲突包无法从界面移除的问题。冲突期间禁止连接和配对。移除一份后重新扫描，剩余项按已有授权状态处理。

### 10.7 独立仓库（2026-12-24）

按音源建立了两个私有仓库。每个仓库内两端共用业务逻辑、协议快照和测试样本，分别构建 Windows 插件包和 Android 配套 APK。签名、包标识及产物按平台管理。主仓构建无需检出任何私有仓库。

初版只支持离线搜索。安装版本 2 增加虚拟登录和分页歌单，未请求取流。两份插件均未接入平台服务。开发者入驻、接口权限和插件签名分别管理，平台凭据不进入宿主或插件安装包。

### 10.8 双插件联调与发布准备（2026-12-24）

1. 共用[双插件测试](../../plugins/Example/DualProbe.cs)验证独立账号、曲目标识与翻页状态。Windows 模拟管道中断，Android 在只读模拟器强停一份插件。另一份的会话与第二页在重连、启停和解除信任后仍然可用。
2. 管理页按插件保留授权输入，展示上次批准与当前可用权限的差异、新申请权限、失败类型和重试进度。日志和界面不回显插件原始异常内容。
3. Windows 导入更新先验证签名、版本和协议，原子替换并保存前一份副本。用户确认恢复时重新验证两份包，恢复后重新配对。Android 由系统更新，模拟器已验证从仅支持搜索的旧包到新增登录域名的新包，旧会话终止且旧授权不能自动沿用。操作与限制见[插件指南](../../plugins/README.md)。
4. 两个私有仓各自维护打包脚本、文件摘要和发布者指纹记录。开发模式及长期签名路径均以临时测试材料演练。未使用正式签名材料、未发布安装包。发布前仍需正式宿主与插件的双向身份配置、真机验收和逐项业务授权。

### 10.9 本批验证记录（2026-12-24）

- 主仓本地回归覆盖核心库 2,196 项、桌面 1,779 项和公开版升级兼容 17 项，均通过。桌面另跳过一项 Ollama 真实下载。Windows、Android 公开宿主及 Android 独立包名验收版通过产物检查，Android 保留 Avalonia.Android、TagLibSharp 的两条既有裁剪警告。
- 两份离线插件均为 0.2.0，安装版本为 2，协议仍为 v1。虚拟账号与歌单仅在内存中存在。签名演练验证了预期指纹不匹配时不会输出最终安装包。开发模式构建与正式密钥签名、真实平台接入及对外发布分别验收。
- 两个插件仓的 0.2.0 提交均已推送。网易云离线样例 `21da214` 和酷狗离线样例 `d2b13cd` 的 Windows、Android 四个远端作业均成功。Windows 验证离线契约、进程通信与签名包，Android 验证 arm64 开发包签名、对齐与清单。双插件联合验收在本地完成，主仓未触发远端构建。

### 10.10 搜索、登录与播放授权离线联调（2026-12-24，本地工作区）

- 主仓保留通用协议 v1。网易云样例升到 0.3.0（安装版本 3），酷狗在 §10.11 同步升到 0.3.0。新版新增取流权限，媒体域名改为 `offline.invalid`，需要核对签名并重新配对。旧版 CI 记录见上一节，本批的主仓改动已提交，两个插件仓库的提交均未推送。
- 搜索区分空结果、未授权、需要登录、额外验证和地区限制。Android 发现页使用当次请求的报告，并发搜索分别收尾。DJ 点歌及候补搜索不向插件发送生成的关键词。网易云样例支持跨字段和全角关键词。Windows 命令行适配只由模拟进程验证，未接入正式入口。
- 虚拟登录首次轮询模拟扫码，第二次确认。确认之前可以取消，60 秒后挑战失效。账号仅在内存保留 30 分钟。歌单和曲目按页读取，超长页按完整条目拆分，旧账号的分页标记不能复用。
- 离线授权只检查状态和短期随机标识，不产生可播放媒体。曲目级限制保留当前会话。歌单或授权请求要求登录时，撤销旧授权和分页，用户重新登录后手动重试。双端操作见[插件指南](../../plugins/README.md)。
- 本地专项回归通过核心 151 项、桌面 121 项。Android 主程序 arm64 构建保留两条既有第三方裁剪警告。网易云双端离线样例已验证登录、取消、分页、授权限制和会话恢复。真实平台权限、返回字段、签名发布和真机播放尚未验证。酷狗的扩展见下一节。
- 复审修正 Android 双插件验收程序只识别旧媒体域名的问题。保留同签名和离线样例名称检查，在只读模拟器安装新版组合并强停酷狗后，网易云会话和第二页仍可用，联合验收通过。

### 10.11 酷狗离线授权对齐（2026-12-24，插件仓库本地提交）

- 酷狗样例升到 0.3.0（安装版本 3），清单请求权限 15，媒体域名为 offline.invalid，协议仍为 v1。搜索、两步登录、分页歌单和授权检查沿用网易云样例的实现，酷狗命令行搜索适配不搬入。
- 保留酷狗自有场景：成功登录交替使用听众 A 与 B；同一录音的录音室与精选两个专辑版本是独立曲目。授权结果因账号和专辑版本而异：第 03 首需要会员，听众 B 是会员可通过，听众 A 不能；精选专辑版本需要单独购买，录音室版本可通过。
- 曲目位置与联调程序一致：第 03 首会员限制，第 08 首首次模拟登录失效。取消、过期、重复轮询以及登录失效后重新登录都保持同一位听众，只有主动退出后的下一次登录才换人。联调时因此修正了酷狗最初每次登录都换人的设计。
- 验证：酷狗契约测试及 Windows 进程联调通过；主仓桌面 TwoProcessesKeepIndependentAccountsAcrossFailureAndRevocation 在网易云在前、酷狗在后与酷狗在前、网易云在后两种顺序下均通过；Android arm64 构建 0 警告 0 错误（需在仓库外副本用 SDK 11.0.101 构建）。2026-12-25 在 x86_64 模拟器（API 36，16 KB 页）上用最终代码重建 x64 测试宿主、酷狗与网易云 0.3.0 APK 并安装，Android 双插件联合验收以 `PASS: dual plugins` 结束：酷狗按包名排在第一位，强停后网易云的会话与分页仍可用。酷狗放在第二位的顺序只在 Windows 验证过，Android 按包名排序无法交换。未验证同签名升级场景和真机。真实平台权限、返回字段、签名发布和真机播放仍未验证。

### 10.12 魅族 20 真机验收与国产 ROM 适配修复（2026-12-25，已提交推送）

- **设备与隔离**：魅族 20（`MEIZU 20`，Android 16，arm64-v8a，蓝牙 A2DP 耳机已连接）。全部使用仓库外副本构建的独立测试包名（`fm.tuanradio.probe.source`、`fm.tuanradio.probe.host`、`fm.tuanradio.testhost` 及双离线插件），未改动手机上已安装的正式版 `fm.tuanradio.android`（v1.0.0），验收结束后已清理全部 5 个临时测试包及临时构建目录。
- **真机通过项**：
  1. 实播全链路在蓝牙 A2DP 音频路由（`bt_a2dp(80)`）下以 `PASS` 结束，覆盖握手、登录、歌单、搜歌、播放、暂停、跳至 4 秒、续播至 7 秒、撤权、重绑、短授权刷新、HTTP 302 传输、退出停播与取消晚到请求。
  2. 熄屏（`mWakefulness=Dozing`）期间 Media3 前台服务保持 `isForeground=true (mediaPlayback)`，系统媒体会话保持 `active=true, state=PLAYING(3)`，0 崩溃。
  3. 酷狗同签名覆盖升级（v0.1.0 → v0.3.0）通过（`PASS upgrade requires consent`），旧会话断开且旧授权不可自动沿用；换包签名酷狗 v0.3.0 被宿主立刻拒收（`FAIL: InvalidDataException`）。
  4. 酷狗 0.3.0 + 网易云 0.3.0 双插件配对、曲目标识隔离、独立账号、第 1 页 50 条分页及第 1/3/8 首离线授权与失效恢复在真机上跑通至 `dual bound`。
  5. 正式公开宿主独立测试包（`fm.tuanradio.testhost`，arm64 Release，0 错误、0 条 `IL2026`，保留 2 条既有第三方 `IL2104`）冷启动 2.05s，未弹出通知权限询问；音源页仅展示 5 个公开源且零旧源外联；插件管理页正确扫描出 `Kugou Offline v3`、`Netease Offline v3` 与 `Example v1`；播客（NPR News Now）实播正常显示 `MP3 128k` 徽标、实时频谱与节目封面，通知栏出现 `MediaStyle` 播控卡片且退后台后 `MEDIA_PAUSE` / `MEDIA_PLAY` 控制准确。
- **真机发现与修复**：
  1. **国产 ROM 跨应用绑定拦截**：原版无启动图标的纯 Service 插件在 Flyme 上停留在 `stopped=true, notLaunched=true`，且不出现在应用列表与「自启动管理」中，`BindService` 被系统 IntentFirewall 拦截（`ifw permit[3rd app inter-call]`）；强停后若未在系统放行后台关联启动，自动重绑同样会被拦截。修复：为样例测试源及酷狗、网易云两个插件仓的 Android 工程补齐极简启动状态页（解除首次安装停止状态、展示并复制签名指纹、一键跳转系统应用信息）；在主仓插件管理页为 Android 增加「应用信息」按钮，并在绑定失败提示中补充先打开插件与放行自启动/关联启动的指引（主仓 `59ec019`、酷狗 `8dc1b0f`、网易云 `44a09e0`）。
  2. **Android 16 测试宿主前台服务崩溃**：`ProbeActivity` 原在 `BindAsync()` 之前调用 `StartForegroundService()`，绑定快速失败进 `finally` 调 `StopService()` 时触发 `ForegroundServiceDidNotStartInTimeException`。已改为绑定成功后再启动前台服务并按标志位清理。

### 10.13 发版准备、正式宿主身份绑定与三仓推送收口（2026-12-25）

- **公开单轨主程序发版准备（未打标签、未发布）**：主仓桌面版本号升至 `1.7.0`，同步更新 `.github/workflows/release.yml`（桌面 1.7.0）与 `.github/workflows/android.yml`（Android 1.1.0）发版说明。本机全量回归通过：核心库 2,214/2,214、公开宿主升级检查 17/17、桌面 1,779 通过 / 0 失败 / 3 跳过、`tools/check-public.ps1` 通过（主仓 `fb0a261`）。
- **双插件正式宿主双向身份校验配置**：酷狗（`9a1d207`）与网易云（`53f3e54`）插件仓均新增编译期宿主信任策略：开发模式默认仅接受同签名的隔离测试宿主 `fm.tuanradio.testhost`；正式打包可通过 `build/package.ps1 -HostPackage fm.tuanradio.android -HostSignerSha256 <64位指纹>` 绑定正式宿主包名与证书 SHA-256 指纹（失败关闭，缺少或格式错误的指纹一律拒绝，私钥与正式指纹均不写入仓库）。两仓契约测试与开发/指定宿主两种模式 arm64 构建均 0 警 0 错。
- **三仓推送与远端 CI**：
  - 酷狗 `9a1d207`：CI #3（Windows + Android）全部通过（run `51753685309`）。
  - 网易云 `53f3e54`：CI #4（Windows + Android）全部通过（run `51753689570`）。
  - 主仓 `fb0a261`：Windows CI #119 全部通过（run `51753678843`）；Android #36（run `51753678864`）红在既有偶发用例 `PlaybackSession_ExhaustedQueueIsClearedInTheSavedSnapshot`（高负载 CI 下写盘慢于 100ms 异步清空导致断言竞态）。本笔已将该用例改为在末曲结束回调同步捕获旧快照后再等待清空通知覆写，消除 100ms 竞态（连跑 5 次及整组 40 条测试全通过）。
- **下一阶段交接顺序**：
  1. 推送本笔测试与文档修复后确认主仓双 CI 全绿，并按维护者决定打 `v1.7.0` 与 `android-v1.1.0` 标签发布公开单轨主程序。
  2. 为两份插件准备各自长期签名证书（仓库外保管），传入正式宿主证书指纹演练正式签名打包，在真机上用正式宿主完成双向身份校验与升级验收。
  3. 确认网易云与酷狗开放平台正式授权范围后，按先网易云（Windows → Android）再酷狗的顺序接入真实接口与词图。
  4. 零散硬件实测项：Android 物理蓝牙耳机实体按键、30 分钟以上熄屏长时耐久；Windows 睡眠唤醒、无输出设备、切回 Realtek 频谱恢复及 `1.6.1 → 1.7.0` 差分升级。

### 10.14 剩余音源合规收口、插件协议词图扩展与发版前同步（2026-12-25）

- **合规收口（`c82d598`）**：移除 SoundCloud 默认接入并纳入历史数据/旧凭据清理；清空硬编码第三方电台预置流（SomaFM / Radio Swiss 等）、过滤 Radio-Browser 受限域名并支持空列表待机；为 Jamendo 补齐逐曲创作者署名、CC 许可与原页直链，为 Audius 补齐条款隐私入口并停止诊断主动探测。
- **音乐插件协议扩展（`1d39fab`）**：保持协议 v1 向后兼容，新增可选歌词翻译（`Lyrics = 16`）与受控封面（`Artwork = 32`）授权项并支持在插件管理页逐项勾选，两端仅按原源曲目标识向已授权插件拉取且会话变更/停用时自动清缓存；透传曲目版本、音质声明并拦截试听绕过；歌单支持累计加载更多与接近队尾按需续载。
- **发版前收口与缺陷修复**：
  - 同步更新 `.github/workflows/release.yml`（桌面 `1.7.0`）与 `.github/workflows/android.yml`（Android `1.1.0`）发版说明，完整覆盖 `c82d598` 与 `1d39fab` 变更。
  - 修复 `AIRadio.Core.Tests/Plugins/PluginManagerTests.cs` 第 105 行在并发重连下先读 `Count` 再索引 `[0]` 的竞态（改为模式匹配快照）；修复后 `PluginManagerTests` 连续多轮稳定通过，`tools/check-public.ps1` 校验桌面公开宿主通过。
  - 修复 `AIRadio.Android/Properties/AndroidManifest.xml` 中 `FileProvider` 的 `android:authorities` 硬编码为 `fm.tuanradio.android.fileprovider` 导致隔离测试包（`fm.tuanradio.testhost`）与已装正式版（`fm.tuanradio.android`）在真机上冲突（`INSTALL_FAILED_CONFLICTING_PROVIDER`）的问题，改为 `${applicationId}.fileprovider` 并与 C# 侧 `$"{appContext.PackageName}.fileprovider"` 对齐；已在魅族 20（Android 16，arm64-v8a）上验证隔离测试包与正式版可共存安装，验收后已卸载测试包且未影响正式版。
- **下一步**：推送本批收口修复并确认 GitHub Actions 双端 CI 全绿，按维护者决定打 `v1.7.0` 与 `android-v1.1.0` 标签发布公开单轨主程序；随后推进两份私有插件仓的协议词图适配、正式签名打包与真机正式宿主双向验收。

### 10.15 双端正式发版、桌面端插件封面补齐、0.4.0 真机验收与全量复审（2026-12-25）

- **公开单轨主程序双端正式发布与实机升级验证**：
  - `v1.7.0`（`85d33f0`，[Release 51840799432](https://github.com/chenlianwd/TuanRadio/actions/runs/51840799432)）已公开并设为 `Latest`，6 个附件齐全；在线核验 `releases/latest/download/releases.win.json` 指向 `1.7.0`（`TuanRadio-1.7.0-full.nupkg`），本机 Windows 日常安装经官方 `TuanRadio-win-Setup.exe`（SHA-256 核对通过）完成 `1.6.0 → 1.7.0` 静默覆盖升级，`check-public.ps1` 验证零旧 Node/代理残留且 `%APPDATA%\AIRadio` 用户数据完整。
  - `android-v1.1.0`（`85d33f0`，[Android 51840799145](https://github.com/chenlianwd/TuanRadio/actions/runs/51840799145)）已由草稿转正发布且未覆盖 `Latest`；下载公开 `TuanRadio-Android-v1.1.0-arm64.apk` 核对 `SHA256SUMS.txt`（`efb33464...1356d4a0`）与 `v2+v3` 同签证书（`2D00BA02...97A8DCBA`）后，在魅族 20（Android 16）完成 `v1.0.0 (10000) → v1.1.0 (10100)` 同签名覆盖升级，原播放队列保留、零崩溃且在线更新检查返回 `Update check: up to date`。
- **共享受控插件封面服务与桌面端词图闭环（`ca06a4f`，双端 CI 全绿：[CI 51844610295](https://github.com/chenlianwd/TuanRadio/actions/runs/51844610295) / [Android 51844610220](https://github.com/chenlianwd/TuanRadio/actions/runs/51844610220)）**：
  - 在 `AIRadio.Core` 新增 `PluginArtworkService`：独立 `HttpClientHandler { AllowAutoRedirect = false }`，严格限制原源已启用且授权 `Artwork` 的插件、HTTPS、`MediaUriValidator`、拒绝 `3xx`、512 KB 上限与 48 条有界缓存，监听 `SessionInvalidated` 自动清缓存并丢弃下载途中撤权的素材；同步接入 Android 宿主与 Windows 桌面端 `SmtcService`（异步更新系统媒体缩略图，会话失效立即清封面）。
  - `LyricsViewModel` 订阅 `MusicSourceBroker.SessionInvalidated`，当前插件曲目退出/停用/撤权时立即清空界面歌词并作废延迟重试。
  - 升级 `plugins/Example/DualProbe.cs` 向后兼容验证 `0.4.0`（版本/音质元数据、双语歌词、纯音乐标记、离线封面零外联与停用/撤权即停歌词）；同步中英文 README 与 `docs/data-and-feedback.md`。
- **双插件仓 `0.4.0` 双向联调、正式宿主绑定演练与魅族 20 真机通过**：
  - 网易云（`5b78f0e` / `bceb2d2`）与酷狗（`7cb7cf3` / `1df02b4`）均已升至 `0.4.0`（版本 4、权限 63）并同步文档。Windows 端 `TwoProcessesKeepIndependentAccountsAcrossFailureAndRevocation` 在「网易云→酷狗」与「酷狗→网易云」两种顺序下均通过。
  - 在仓库外隔离副本提取正式宿主公钥指纹 `2D00BA02...97A8DCBA`，使用外部临时演练密钥库完成绑定正式宿主（`-p:HostPackage=fm.tuanradio.android -p:HostSignerSha256=...`）的 arm64 签名与 16 KB 对齐验证；魅族 20 隔离测试宿主通过 `0.4.0` 双插件联合验收（`PASS: dual plugins`），且替换为正式宿主绑定包后立刻拒收（`FAIL: InvalidDataException`）；全部临时包与演练目录已清理。
- **2026-12-25 全量提交复审与修复**：
  - 修复 `MusicPluginPanel` 脱离视觉树（离开设置/切回电台页）时误停歌单跨页续载器的缺陷，改为按 `IAudioService` 单槽托管（脱离视觉树保活、重播新歌单替换旧实例、窗口关闭或会话失效立即停止）并补回归测试。
  - 加固 `TrackAttribution.TryNormalizeHttpUrl` 拒绝携带 `UserInfo` 的欺骗性链接并补回归测试。
  - 两个插件仓的 `HostIdentity.IsAllowed` 捕获 `NameNotFoundException` 与 `SecurityException` 按失败关闭处理，防止调用方包状态瞬变时击穿服务主线程。

### 10.16 历史曲目批量匹配与插件管理复审（2026-12-26）

- 第四阶段 `98a78ba`、第五阶段 `dfeb545` 已推送至 `origin/master`。本节记录的复审修复与双端实测验证已完成收口。
- Windows 在曲库、同步歌单本地副本和收藏中按筛选范围匹配。Android 支持收藏和播放队列，确认后加入收藏，保留队列。仅在用户启动后逐首搜索，保存前核对所选版本，拒绝试听和跨源回退。关闭面板丢弃未保存的选择。
- 双端插件管理支持状态概览、待处理筛选、更新权限对比和诊断摘要。复制内容不含账号、指纹、包名和地址。具体步骤见 [插件指南](../../plugins/README.md)。
- 复审修复覆盖相关插件账号会话失效后旧候选作废、重建音源列表时保留未变化卡片的配对输入、保留明确跳过的选择，以及同名近似时长候选缺歌手时转人工核对。桌面窗口关闭时补充批量任务清理。
- Windows 隔离实测使用本地测试音频，7 条旧收藏中暂停并跳过 1 条，继续匹配、批量选择和翻页后只确认 6 条。同一新版仅新增 1 条收藏，原记录保留，未自动播放。搜索中关闭窗口验证通过。
- 核心库 2,240 项、公开宿主 20 项均通过。桌面全量 1,796 项通过，0 失败，跳过真实模型下载；随后补跑 Windows 签名插件进程联调：单样例签名进程（`SignedFixtureRunsInSupervisedPipeAndStopsOnRevoke`）与 `0.4.0` 双插件联合进程（`TwoProcessesKeepIndependentAccountsAcrossFailureAndRevocation`，网易云→酷狗与酷狗→网易云双序）全部通过。
- Android 隔离 Release 构建通过（0 错误、0 条 `IL2026`，保留两条既有第三方 `IL2104` 警告，仓库锁文件未改）。已在魅族 20（Android 16，arm64-v8a）使用独立包名 `fm.tuanradio.testhost` 与 `0.4.0` 离线双插件完成真机复核（未触碰正式版 `fm.tuanradio.android` v1.1.0，验收后已卸载全部临时包与清理副本）：
  - 插件管理页实测状态概览、「只看待处理」筛选、脱敏诊断摘要与「应用信息」跳转（Flyme 放行关联启动/后台运行后双插件均正常连接 `2 / 2`）；在酷狗连接触发音源列表重建及切换待处理筛选时，网易云卡片展开的配对输入完整保留。
  - 收藏批量匹配针对网易云离线插件选中候选并跳过 1 首，强停插件触发会话失效后旧候选立即作废并提示重新打开；不可播离线授权被正确拒绝。
  - 队列（2 首旧曲）与收藏（2 首旧曲）经 Audius 实网批量匹配各确认保存 1 首，实查落盘 `online-favorites.json` 新增 2 首新版并完整保留原旧收藏与 `album_id`，`playback-session.json` 队列 2 首保持不变且未自动播放。

### 10.17 受控多子域名白名单、可选音质偏好与全量回归收口（2026-12-28）

- **通用宿主协议与传输增强（主仓 `d9b08d1` → `fdd3743`，双端共享代码、零平台专用逻辑）**：
  - 将插件清单的 `mediaHost` 扩展为受控公网多域名/二级以上通配子域名白名单（最多 8 项，禁止公共顶级/二级后缀、IP、本机内网后缀与 `offline.invalid` 混用），统一覆盖音频、跨子域名重定向每一跳与封面校验；更新变更域名强制重新配对，管理页清晰展示域名列表及更新变更对比，诊断摘要仍完全脱敏。
  - 协议 v1 取流请求新增向后兼容的可选 `quality` 偏好字段（`auto` / `standard` / `high` / `lossless`，默认省略不破坏旧版兼容，非法值拒绝），按插件独立持久化在授权记录中并在双端管理页支持免重输指纹快捷切换。
  - 桌面端受控插件流补齐 `416` 精确末尾定位及 CDN 忽略 `Range` 返回 `200 OK` 时的有限安全跳读（≤ 8 MiB），与 Android 端保持一致；同步更新双端发版说明草稿（未打标签、未发布）。
- **私有实验插件进展（严守个人私有自用边界，不进入公开主仓、不公开分发）**：
  - 核查网易云开放平台文档中心与酷狗开放平台公开渠道后，确认两家均无面向个人独立双端播放器的公开直连播放 API（网易云个人应用仅限本机 `ncm-cli`，企业直连与酷狗开放组件均属商业合作）。两份私有插件仓已独立升至 `0.5.0`（酷狗 `8716173`、网易云 `3296e7a`），采用纯 C# 核心、本机加密持久化与离线契约测试并存设计，仅限个人私有环境验证与自用。
- **全量总核验结果（2026-12-28）**：
  - 主仓 `AIRadio.Core.Tests` 全量：**2,339 通过 / 0 失败 / 0 跳过**；
  - 主仓 `AIRadio.Desktop.Tests` 全量：**1,819 通过 / 0 失败 / 4 跳过**（Ollama 真实下载及 3 项外部签名包环境变量用例；注入签名包后单样例进程及 0.5.0 双插件双序联合进程联调均 100% 通过）；
  - 主仓 `tools/PublicHostChecks`：**20 通过 / 0 失败 / 0 跳过**；
  - 主仓桌面输出与仓库外隔离副本 Android arm64 Release（0 错误 / 0 条 `IL2026` / 仅 2 条既有第三方 `IL2104`，仓库锁文件未变动）均通过 `tools/check-public.ps1`；
  - 两份私有插件仓 Android arm64 Release 隔离构建均 **0 警告 / 0 错误**且清单哈希匹配，Windows 契约与进程管道测试全部通过。
  - 待后续安排：Windows/Android 真实个人账号实播验收、公开主仓小版本发版（`v1.7.2` / `android-v1.1.2`）及长期私有签名证书正式宿主绑定实机验证。

### 10.18 插件歌单刷新筛选、友好来源展示与发版清单同步（2026-12-28）

- **主仓收尾增强（`dfc24a2`，双端共享，零平台专用逻辑）**：
  - 协议 v1 歌单与曲目请求新增向后兼容的可选强制刷新标记（默认省略），双端共用插件歌单面板增加「刷新歌单 / 刷新曲目」按钮及已加载曲目本地即时搜索框（按歌名、歌手、专辑或版本过滤，不触发额外插件请求，点击筛选结果按原曲目索引建立队列与续载）。
  - 曲目转换与音源聚合层补齐插件友好显示名解析（已连接插件显示名 → 已配对记录 → 曲目来源显示名 → 本地化通用兜底），桌面播放栏与局域网 Web 遥控不再透出原始 `plugin.xxx` 内部标识。
  - 同步补充协议文档说明与核心/桌面/Web 遥控回归测试：核心库插件测试 119/119、桌面插件与 Web 遥控测试 46 通过（含双 0.5.0 实装开发包受控管道联调通过）、公开宿主门禁 20/20、桌面公开纯净度检查通过、仓库外隔离副本 Android `arm64` Release 0 错误 / 0 条 `IL2026`（锁文件未改动）。
- **私有插件仓同步与外置签名一键脚本（酷狗 `19062a4`、网易云 `ac132c9`）**：
  - 两份私有插件仓均同步协议强制刷新标记，在歌单缓存与实时目录中支持刷新穿透（穿透失败回退已有缓存），6 组契约与实时目录回归测试及隔离副本 Android `arm64` Release（0 警告 / 0 错误）全部通过。
  - 新增 `build/local-package.ps1` 与 `docs/packaging.md` 说明：从仓库外配置文件读取 PFX / Keystore 路径与期望指纹（拒绝任何仓库内路径，口令仅经环境变量或运行时安全输入），配合 PowerShell 7.4+ (`pwsh`) 一键产出双端固定签名包。
- **`v1.7.2` / `android-v1.1.2` 发版与实测验收清单（待维护者空闲时执行）**：
  1. **桌面与 Android 真机实测**：用本机 0.5.0 插件实测扫码登录、搜索、歌单强制刷新与本地筛选、音质偏好热切换、歌词与锁屏/SMTC 封面联动及账号退出/停用立即清词清图；记录是否有上游接口风控或边界问题。
  2. **长期私有签名与正式宿主绑定（私有插件仓）**：在仓库外安全目录准备 Windows PFX 与 Android Keystore 及 `signing.json`，使用 `pwsh -File ./build/local-package.ps1 -ConfigPath <外部配置> -Platform both` 产出正式自用包并核对 SHA-256 指纹与正式宿主 `fm.tuanradio.android` 双向校验。
  3. **主仓正式发版（确认双端 CI 全绿后，由维护者手动打标签）**：
     - 核对 `.github/workflows/release.yml` 与 `.github/workflows/android.yml` 发版说明草稿与版本号（`AIRadio.Desktop.csproj` 已预置 `1.7.2`，Android 版本由标签 `android-v1.1.2` 自动推导）。
     - 分别推送 `v1.7.2`（Windows，设为 `Latest`）与 `android-v1.1.2`（Android，发布草稿时**取消勾选** `Set as the latest release`，确保 Windows 更新索引 `releases.win.json` 保持指向 `v1.7.2`）。
     - 发版后在本机 Windows 与 Android 真机验证官方包覆盖升级、在线更新检查及 `SHA256SUMS.txt` 校验。

### 10.19 Android 插件迟到回复与候选版本验证（2026-12-28）

- Android 16 模拟器上的独立测试宿主成功配对两个 0.5.0 开发插件。分别切换高音质与标准音质后恢复自动，未开启 AI DJ 授权。免登录搜索超时后复现主线程崩溃：请求已结束，Android 仍在向已释放的回复处理器投递消息。
- 调整回复处理器的生命周期，保留发送方 UID 校验，仅首条匹配的回复可以完成请求。请求结束后断开托管等待，迟到或重复回复直接丢弃。模拟器复测两个插件搜索仍超时，应用可继续切换音源，未再闪退。
- 回归步骤：安装同签名的 Android 样例源与样例宿主，运行 `adb shell am start -S -n fm.tuanradio.probe.host/.ProbeActivity --ez lateReply true`。主线程发出握手后立即取消，再通过原连接发出第二次握手。模拟器已显示 `PASS: late reply after cancellation`。
- 核心库 2,341 项通过，桌面 1,821 项通过、4 项跳过，其中 3 项插件测试已用本地签名包单独补跑通过，剩余为 Ollama 真实下载。公开宿主检查 20 项及桌面产物检查通过。Android 1.1.2（10102）arm64 开发签名构建通过，保留两条第三方 IL2104 警告。魅族 20 独立测试宿主冷启动成功，正式版仍为 10101。
- 魅族 20 开发签名实测：首次绑定失败后分别打开插件状态页并立即回到宿主重连，两个插件均连接成功。两个音源单独搜索首次超时，重试各返回 15 条，未闪退。将单独搜索插件的默认等待时间从 3 秒改为与协议一致的 5 秒；保留主动取消和聚合搜索的原有时限。
- 酷狗扫码登录后可读歌单，但原插件把全局收藏编号用于查询歌单曲目，非空歌单也返回空列表。私有插件改为优先使用歌单编号，缺失时回退全局编号。覆盖安装、重新授权与扫码后，同一歌单首批 50 首，强制刷新后仍为 50 首，本地筛选命中 1 首，加载更多后共 100 首。发现继续加载会清空筛选词，双端改为在当前歌单内刷新、翻页时保留筛选条件。

### 10.20 三仓 P0 复审与离线回归（2026-12-28）

- 双端歌单刷新返回空页时仍可查看或清除筛选词。离线授权检查返回后沿用已加载的全部曲目、下一页游标与筛选条件，避免仅重读末页。离开页面后排队的筛选事件不再更新状态行。酷狗歌单编号格式无效时继续检查备用编号。隔离副本模拟丢筛选、丢前页和无效编号不回退，三处均触发测试失败，恢复后通过。
- 单独搜索使用虚拟慢插件验证，延迟 3.5 秒返回仍有结果，无回复时约 5 秒结束。模拟器样例宿主连续三次通过取消后重新握手。两份插件的 Android 凭据存储使用独立测试包及虚拟会话验证，写入后两次强停并重启进程均成功读回。未使用真实账号，实机冷启动与上游会话有效性仍待确认。
- 双插件 Windows 离线契约及进程管道验证通过。Android arm64 隔离构建使用开发签名，宿主版本为 1.1.2（10102），仅有 Avalonia.Android 和 TagLibSharp 的两条既有 IL2104，双插件及 x64 样例宿主均为零警告。桌面输出和 Android APK 均通过公开宿主产物检查。仓库内 Android 锁文件未修改。
- 核心库 2,341 项、公开宿主检查 20 项通过。桌面全量 1,823 项通过、2 项跳过、0 失败。跳过的双插件配对与音质切换用例使用已有开发签名包单独补跑通过，剩余为 Ollama 真实下载。日志位于本机 `release/p0-check/`，其中 `negative-*` 为故障模拟结果，`restored-*` 为恢复后复测结果。
- 正式发布、长期签名与真实账号验收仍按 §10.18 执行。现场首次绑定、首次搜索超时需在实际设备和网络下复测。

### 10.21 三仓推送与 P1 分项验收（2026-12-28）

- P0 已分别推送。主仓 `d9c498e` 的 [Windows](https://github.com/chenlianwd/TuanRadio/actions/runs/52329163275) 和 [Android](https://github.com/chenlianwd/TuanRadio/actions/runs/52329163396)、酷狗 `ac11262` 的 [CI](https://github.com/chenlianwd/TuanRadio.Plugin.Kugou/actions/runs/52329178889)、网易云 `4b9b6f2` 的 [CI](https://github.com/chenlianwd/TuanRadio.Plugin.Netease/actions/runs/52329194877) 均成功。未打标签或发布。下述网易云修复发生在这些运行之后。
- 魅族 20 使用中文独立测试宿主 1.1.2（10102）和同开发签名的两个 0.5.0 插件。正式版 1.1.1 未改。首次绑定仍可能失败，打开插件状态页后立即返回重连可恢复。两插件均完成扫码，强停三个进程后，先打开两个插件状态页，再启动宿主。此时连接 2/2，中文设置与登录状态保留，两个账号均能重新读取歌单列表。仅启动宿主时能否自动重连仍待验证。按用户要求保留手机登录，未开启 AI DJ 自动推荐授权。
- 酷狗非空歌单从 50 首加载到 100 首，刷新回首批 50 首，零匹配筛选词保留。网易云小歌单筛选命中 1/10，刷新保持。大歌单多次读取失败，复测见下。
- Windows 通过测试程序和命名管道调用两个插件进程，使用独立加密目录，未操作正式桌面资料，也未覆盖桌面播放器界面。两个插件搜索各返回 15 条，网易云首次超时后重试成功。双插件扫码、重启读回、歌单首批、强制刷新和下一页均通过，三次曲目读取各 50 首。期间出现过列表或刷新超时。按用户要求退出两个 Windows 测试会话，退出后读歌单均要求重新登录，重启后均显示未登录。

#### 网易云大歌单的诊断与修复

同一张歌单在魅族 20 上多次打开失败。临时诊断包在同一进程内交替请求不同数量的曲目详情，记录从发起插件曲目请求到收到回复的耗时。每次向宿主返回 50 首。

| 请求详情上限 | 实际内嵌详情 | 返回的曲目编号数 | 首批请求耗时 |
| --- | ---: | ---: | --- |
| 1,000 首 | 606 | 606 | 4,295、2,470 毫秒 |
| 50 首 | 50 | 606 | 620、692 毫秒 |

四次首批 50 个编号及顺序一致。其余编号只核对了数量。上限为 50 时，第二页与首批没有重复编号。第二页首次请求耗时 886 毫秒，再次刷新首批后仅用 1 毫秒，日志未出现新的批量请求。离线测试确认旧逻辑复用了先前的第二页。另一次冷启动在获取歌单列表阶段就已超时，精简曲目详情无法解决这类超时。

网易云本地修复将详情上限改为一页，在成功取得有效的曲目首页后清除该歌单旧分页。新增回归用例在修复前失败，修复后离线契约和 Windows 离线进程测试通过，Android arm64 构建成功。移除诊断入口后，开发签名包在手机上覆盖安装并重新授权，原账号仍可用，中文宿主首次打开该歌单显示 50 首且还有更多。上表仅为诊断包的样本，修复版未单独计时。

本机记录位于 `release/p0-check/`。对照数据见 `phone-diag.log`，缓存复现见 `netease-negative.log`，修复后验证见 `ne-pipe.log` 和 `ne-final.log`。

#### 下次验收

1. 用手机上已安装的网易云开发包复查大歌单强制刷新、连续翻页和弱网重试，核对刷新后无重复、遗漏或旧页串入。Windows 真实账号验证使用的是修复前版本。
2. 复审网易云仓的两处代码修改和一份回归测试。三仓另有文档修订。确认提交范围后再分别提交、推送并检查 CI。
3. 本轮未外放。实播、实际音质、词图、锁屏、蓝牙和正式宿主绑定仍待验收。长期私有签名按用户决定单独处理。

### 10.22 双端插件复测与大歌单翻页恢复（2026-12-28 夜）

本地基线为主仓 `d5b2e53`、网易云 `b36402b`、酷狗 `4d8ce21`。以下验证包含主仓和网易云基线之后的工作区修复。材料位于本机 `release/p1-late/`，未发版。

- 魅族 20 重启并更新中文测试宿主后，仅启动宿主时两个插件均绑定失败。依次打开配套应用，回宿主点重新连接后恢复为 2/2。网易云有一次需要打开后立即重连。此次未修改系统启动权限，冷启动绑定仍待跟进。
- 网易云大歌单首次打开 50 首，加载到 100 首后强制刷新回 50 首，零匹配筛选词保留。连续翻到 200 首后请求第 5 页返回暂不可用，原界面退回歌单入口。双端共用面板现在在同一有效会话内保留已加载曲目、筛选词和下一页游标，允许重试。主动取消、账号失效和权限变化仍走原处理流程。
- 网易云插件校验首页内嵌曲目与编号前缀是否一致，详情按请求编号排序。读取成功后再替换编号和偏移，分批补齐中途出错时不缓存残缺尾页。离线契约覆盖错序、刷新失败后继续旧页、成功刷新替换旧页和中途失败重试。隔离副本的旧实现和三组变异均触发对应断言。
- Windows 使用开发签名包，两个导入顺序均验证连接、授权、音质切换和解绑隔离。独立未登录进程搜索酷狗首次返回 15 条，网易云首次暂不可用、重试返回 15 条，修复后另一次首搜返回 15 条。未重新登录 Windows 账号，未实播。
- 最新主仓相关无头测试 16 条通过。Android arm64 Release 在仓库外副本构建，宿主只有既有 Avalonia.Android 和 TagLibSharp 两条 IL2104，网易云插件构建无警告。仅覆盖安装开发签名测试宿主和网易云插件，核对证书后重新确认原六项权限，未开启 AI DJ 自动推荐。
- 修复版真机可直接读取两个账号的歌单。网易云刷新后使用无匹配的筛选词连续翻到末页。界面累计数从 50 每次增加 50 到 600，第 13 页为 605，加载更多入口消失。见 `phone-pages.log`。此次没有再次触发临时失败，保留列表重试由无头测试复现和验证。
- 末页曲目数比 §10.21 下午另一轮诊断里记录的 606 个编号少 1。两次请求时间和统计对象不同，不能据此认定漏歌或验收无遗漏。下次需要在同一份歌单快照内核对原始编号数、实际返回详情数、无效项及重复项、最终交付顺序。仅记录汇总，避免记录账号或曲目编号。

### 10.23 同一歌单快照核对、返回前台重连与翻页超时（2026-12-28 夜）

- 在魅族 20 的临时开发插件内使用同一次首页取得的编号表，逐页核对交付结果。源列表 606 个编号，全都有效且唯一。第 10 页有一次请求 50 条详情只收到 49 条，这 49 条全部有效。13 页交付 605 首，去重后仍为 605，顺序与源列表去掉缺项后一致。差异发生在上游详情响应，具体缺失原因未知。汇总见本机 `release/p1-late/count.log`。
- Android 原先在绑定连续失败三次后停止自动重试，回前台只重新扫描。现仅对已耗尽重试且仍处于可连接状态的传输失败插件，在返回前台时追加一次尝试。扫描、签名和授权校验不变。真机仅启动测试宿主时为 1/2，打开网易云插件再返回后自动恢复到 2/2，无需点击重连。仍未证明 Flyme 在手机重启后可直接拉起未打开的插件。
- 隔离测试宿主仅对首次请求下一页注入一次等待，触发真实的请求超时取消。真机保留 50 首和零匹配筛选词，出现「重试加载更多」，点击后达到 100 首，筛选词不变。未调整设备网络或系统设置。本次模拟覆盖超时恢复，不代表各种弱网环境。
- 核心库插件相关测试 121 条通过，桌面插件相关测试 29 条通过、3 条跳过。Android arm64 Release 隔离构建完成。已恢复无诊断入口的网易云插件与无超时注入的中文测试宿主，手机安装包 SHA-256 均与本机构建产物一致，界面显示已连接 2/2。未外放、未更改正式版或长期签名。

### 10.24 三仓复审与后续验收（2026-12-28 夜）

网易云原先只清除旧分页缓存。若播放队列仍持有刷新前的分页标记，歌单换序后可能把新顺序的下一页追加到旧队列。离线用两组不同编号复现了该问题。现在成功取得新首页且编号顺序变化时，原歌单的旧分页标记和偏移同时失效。没有完整编号表时无法比较顺序，重新取得首页后同样废弃旧标记。刷新失败回退、编号顺序不变及其他歌单的正常续载均有回归用例。

复审后的网易云插件通过离线契约、Windows 进程测试和 Android arm64 Release 构建。Windows 双插件按两个导入顺序完成连接、授权、音质偏好切换和解绑隔离测试。材料见本机 `release/p1-late/review-*.log`。此次未覆盖手机，手机仍是 §10.23 的无诊断版本。三仓均未推送本轮变更。

建议下一轮按以下顺序验收。

1. 用虚拟账号和本地测试数据检查刷新与队列续载并发、快速切换账号、取消后迟到的请求、连续断连后恢复，确保旧数据不会写入新会话。
2. 完成核心库、桌面全量回归、公开宿主检查和 Android 候选包校验。把已跳过项目与需要真实环境的项目分开记录。
3. 保留手机双登录。若安排真机覆盖，需重新核对插件授权。耳机断连与实体按键、稳定 Wi-Fi 直连、Windows 睡眠唤醒及无设备恢复单独验收。长期签名和发布另行安排。
