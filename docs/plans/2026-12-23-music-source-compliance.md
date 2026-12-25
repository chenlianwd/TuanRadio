# TuanRadio 第三方音乐音源合规评估

> **后续实现**　本文记录评估时的旧版本。当前公开单轨源码已移除网易云、酷狗、酷我、咪咕、YouTube 与 SoundCloud 内置实现，清空硬编码第三方电台流（含 SomaFM / Radio Swiss 等）并过滤 Radio-Browser 中的 SomaFM 域名，补齐 Jamendo 逐曲创作者/CC 许可/原页回链与 Audius 条款隐私入口（诊断跳过远程探测），并加入自选音乐插件管理（仅以虚拟/离线样例验证）。最新交付范围见[双端重构方案 §10.5–10.15](2026-12-23-windows-android-music-plugins-design.md)。本文的历史代码链接按评估基线保留。

评估基线为 2026-12-23 的 `8f9a56b`，对应 Windows v1.6.1、Android v1.0.1。按中国大陆个人开发者免费开源、通过 GitHub 公开分发、用户在自己设备上收听评估。等级表示维护和分发优先级，不代表法院已认定侵权。

**建议继续维护 GPL 开源播放器，尽快发布收缩音源的版本。** 保留本地曲库、用户有权使用的私人服务器、通用播放与 AI DJ。第三方曲库按具体用途逐项准入。不能证明允许的用途先不上线。即使只留下一个音源，账号接入、歌曲播放、歌词封面与 AI 处理仍需分别核实。

本次静态核对源码、随附文档与可访问的公开条款。未登录真实账号、未抓取生产流量、未解包复核历史发行物，也无法确认仓库外的商务合同、地区权利清单及每首作品的授权。下文按未取得额外许可评估。若已有授权，优先核对签约主体、适用版本和授权附件。本文为产品决策建议，重大争议及正式授权合同应由熟悉中国音乐版权与互联网竞争案件的律师复核。

## 1. 发布决策

| 来源 | Windows | Android | 风险与建议 |
|---|---|---|---|
| 网易云音乐 | 完整版通过本机 Node 代理 | 原生客户端 | 高。暂停非官方扫码、搜索、歌单、取流与词图请求，取得覆盖具体用途的许可后恢复 |
| 酷狗音乐 | 完整版本机代理 | 原生客户端 | 高。第三方接入限制明确，连同旧接口回退、歌单同步和歌词暂停 |
| YouTube | 完整版 yt-dlp，可使用浏览器 Cookie | 未见注册 | 高。移除音频直链解析和 Cookie 入口，可交给官方页面播放 |
| 酷我、咪咕 | 完整版仅环境开关开启后注册 | 未见注册 | 当前暴露低，启用后高。无许可前不再随公开版提供可激活的网页取流 |
| SoundCloud | 完整与精简均注册，需凭据 | 需凭据 | 高。暂停聚合点播和混播，获得专项许可前不靠用户自带密钥恢复 |
| SomaFM | 精选及目录回退 | 预置 3 个频道 | 高。移除内置流、推荐及自动回退，过滤目录中已知受限的同源流 |
| Audius | 两种构建 | 已接入 | 中高。先核条款传达、诊断探测和跨会话留存，未解决前暂停默认使用 |
| Jamendo | 两种构建，需 Client ID | 需 Client ID | 中，可整改。补逐曲回链、署名、许可、应用登记与隐私披露后优先恢复 |
| 其他精选电台、Radio Browser | 内置与动态目录 | 内置与动态目录 | 中至高。按台核对，目录可查不证明可内嵌。优先保留官方页面跳转 |
| 用户导入的电台、RSS、播放列表 | 支持 | 支持 | 较低至中。尊重发布者许可，禁止借默认订阅包重新引入受限源 |
| 本地文件、OpenSubsonic | 支持 | 支持 | 较低。以合法文件、用户有权访问的私服为前提，默认关闭无关的在线补全 |

注册只表示存在接入路径，实际请求取决于开关、凭据、平台可用性和具体操作。参见 [桌面组合入口](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop/App.axaml.cs#L343)、[共用聚合器](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs#L278)、[手机组合入口](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidRadioHost.MusicSources.cs#L15)。桌面精简构建仍注册三个外部 API，不能直接作为合规版。两端共享音乐库，也应检查发行物内残留的未注册实现。

## 2. 最影响维护连续性的行为

### 登录与用户权益

用户扫码可以证明用户愿意登录。个人会员权益通常只解决这个账号在约定条件下能听什么。开发者还需确认能否发布兼容客户端、处理会话、读取私人歌单、请求播放地址、在其他播放器输出及展示附属内容。只取消扫码仍会留下匿名搜索、取流和词图等请求。把 Node 换成 C#、改成用户自己编译或单独插件，也不能产生这些许可。

- [酷狗用户服务协议](https://m.kugou.com/html/service.html)明确涉及未经授权的第三方工具接入和客户端交互数据处理。应同时核对 [酷狗播放服务](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/KugouMusicService.cs#L323) 中旧接口的触发条件。上游接口名中的“授权”描述一次技术请求，不能充当平台合作证明。
- 网易云[历史条款副本](https://github.com/metowolf/Agreement/blob/master/netease/网易云音乐服务条款.txt)涉及未经认可的第三方登录和兼容软件。[官方条款入口](https://music.163.com/html/web2/service.html)本次无法读取现行全文，因此属于高风险待核实。应留存当前客户端注册、扫码、会员协议及平台正式答复。酷我、咪咕也未逐一取得当前适用条款，未据此认定已经违约。
- [现有数据说明](../data-and-feedback.md)记录了酷狗歌单按账号隔离、六小时复用、失败可能显示旧数据、切换或退出清理。缓存主要是曲目资料，不含音频、凭据或临时流地址。这降低了风险，但六小时是刷新间隔，无法说明最晚何时删除。需另设允许的最长留存时间。

### 自动换源、试听与技术措施

[网易播放逻辑](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/NeteaseMusicService.cs#L224)识别仅试听并报告失败，[聚合器](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs#L537)可在主源不可播时另查其他来源，[播放解析](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs#L781)也可换源。未据此发现将原站试听解锁为全曲的证据。从另一个独立合法来源取得可播版本，和突破原站访问控制在法律上有区别。风险集中在替代来源本身的许可、限制如何处理，以及产品是否主动引导绕开限制。

建议将失败原因保留到最终播放决策。网络超时可在许可允许时同源重试。会员、试听、地区、下架、风控、拒绝访问和原因不明时终止自动取流，显示来源与官方入口。用户可另行选择有独立授权的版本。不能把拒绝统一转为无结果后交给旧接口、慢源、后台预解析或 DJ 再试。搜索、推荐和诊断也需遵守各自许可。

### 有官方 API 仍需调整的用途

- [SoundCloud API 条款](https://developers.soundcloud.com/docs/api/terms-of-use)限制未经专门许可的多用户点播服务及跨服务聚合串流，也限制把用户内容输入 AI。即使独立页签、用户自填密钥、曲目可播和保留原链接，也不足以解决产品形态限制。[实现](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Providers/SoundCloudProvider.cs#L165)保留了链接元数据，不能由此推定界面完成署名。核准前隔离内容与模型输入，不能把该限制扩大解释为所有歌曲名称均必然受版权保护。
- [YouTube 服务条款](https://www.youtube.com/t/terms)对自动访问和未经允许的使用有限制。[桌面实现](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop/Services/YouTubeMusicService.cs#L243)自动搜索、选取纯音频直链，可选读取浏览器 Cookie。即便改接官方 API，[开发者政策指引](https://developers.google.com/youtube/terms/developer-policies-guide)仍限制音视频分离和后台播放。最稳妥的是用户主动打开官方网页或 App，不继续解析流。
- [Jamendo 条款 §3–4](https://devportal.jamendo.com/api_terms_of_use)要求遵守逐曲 CC 许可、标明创作者与平台、提供每首作品的原页直链，并限制缓存、离线和商业用途。[当前映射](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Providers/JamendoProvider.cs#L103)只见标识、歌名、歌手、专辑、时长与来源。应贯通搜索、当前播放、收藏与队列的作品页和许可入口，缺关键字段时不展示该曲。核对登记的应用链接及凭据归属。涉及剪辑、叠音、输出可分享节目时单独审查，尤其注意 ND、NC 和 SA 条件。
- [Audius 接口文档](https://docs.audius.co/api/)允许构建音乐应用。[API 条款，2025-07-02 版](https://artist-coins.audius.co/documents/ApiTerms.pdf)要求向用户提供条款和隐私政策，限制缓存至必要会话内、禁止训练及特定的服务监测用途。[音源实现](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Providers/AudiusProvider.cs#L83)检查了可串流性。仍应排查收藏、队列恢复、日志、收听画像及[诊断搜索](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Broker/MusicSourceBroker.cs#L231)。先禁用专门探测和跨会话保存 API 返回内容，询问用户自建收藏能否只保留标识。禁止训练和禁止所有推理是不同范围，另核托管模型的留存与再训练设置。

### 电台、播客、歌词与封面

- [SomaFM 条款](https://somafm.com/legal/tos.html)于 2026-09-04 专门说明非商业客户端也受限，少数历史例外不自动适用。[桌面预置](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Providers/Radio/CuratedStationRegistry.cs#L34)涉及 Beat Blender、Secret Agent、Groove Salad、PopTron，部分重复。[手机预置](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidRadioHost.Streams.cs#L13)含前三个。要同时处理[目录失败回退](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop.Music/Services/Music/Providers/Radio/RadioBrowserClient.cs#L86)、旧收藏和历史队列。
- 手机另外三个预置为 Radio Swiss Jazz、Classic、Pop。[SRG 通用条款](https://www.srgssr.ch/en/terms-of-use)有私人使用等限制，未能确认覆盖第三方客户端预装广播直链的专项授权。手机[推荐失败会自动播放列表首项](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidRadioHost.cs#L686)。暂停全部预置前先支持空列表，失败时返回待机。桌面另有 BBC、NPR、Lofi Girl、Calm Radio、Nightride、CRI 等，逐一核实台方、流地址实际运营者、地域和聚合器政策，尤其注意第三方转流。未完成逐台授权核验。
- 用户主动输入地址和项目主动推荐特定节目有不同的参与程度。动态目录要支持按台、域名和曲目标识停用。RSS 可订阅不必然允许转写、再发布或发送全文给第三方模型。精选播客也应记录节目发布者与订阅出处。
- [桌面歌词](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Core/Services/LyricService.cs#L54)限网易和酷狗曲目，酷狗未命中时可向网易查询。[手机歌词](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidLyricsClient.cs#L37)在网易启用时还可能把本地或其他来源的歌名、歌手发给网易。[手机封面](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Android/Services/AndroidCoverArtClient.cs#L34)跳过本地文件，但可为其他在线曲目查询网易。优先保留内嵌封面、用户自备且有权使用的 LRC 与许可明确的原源素材。单独核对翻译歌词、锁屏、通知栏、截图和宣传素材。

## 3. 法律风险如何判断

1. **版权与邻接权。** [著作权法](https://ipc.court.gov.cn/zh-cn/news/view-6244.html)第 10、24、39、44、49–50、53 条涉及传播、个人使用、表演、录音和技术措施。听众个人使用的例外不能直接覆盖向公众运营服务。歌曲词曲、录音、表演、翻译和美术素材可能分属不同主体。未发现项目自建统一曲库向公众转发歌曲的证据，终端直连有利于降低部分风险，但也要看实际控制、提供方式和主观过错。协议兼容本身不足以认定故意规避，须识别有效措施、目的、实际效果与法定例外。
2. **搜索与链接。** [信息网络传播权保护条例第 23 条](https://xzfg.moj.gov.cn/law/download?LawID=167&t=1778202362222&type=pdf#page=11)对符合条件的搜索、链接服务有规定，明知或应知侵权仍有责任风险。能否适用取决于行为性质。不能仅凭不存歌、提供投诉邮箱或接通知后删除就预设免责。
3. **平台规则及竞争。** 平台可先技术封禁、撤销密钥或限制用户账号。用户协议能否约束维护者要看缔约主体与行为。[反不正当竞争法第 13 条](https://www.cnipa.gov.cn/art/2026/5/20/art_104_206437.html)涉及经营者以不正当方式获取使用数据并损害权益、扰乱竞争。需判断是否从事生产经营活动、采取何种手段、造成何种影响。免费是相关事实，无法单独决定结论。引入广告、会员、商业导流或云端统一歌库前，重新评估[互联网文化管理暂行规定](https://zwgk.mct.gov.cn/zfxxgkml/202012/t20201204_925448.html)等许可或备案要求。
4. **隐私。** [个人信息保护法](https://www.samr.gov.cn/zw/zfxxgk/fdzdgknr/bgt/art/2023/art_f374e8245320413181742e6d1baf4366.html)第 6、13、17、23、38–39、55 条涉及最小必要、合法依据、告知、对外提供和出境等。先画清用户设备、平台、开发者服务、模型与 TTS 的数据流和决定处理目的的主体。涉及可识别个人的信息时按适用情形履行义务。不能推断每条歌名都是个人信息或所有直连都是开发者跨境提供。现有数据指南应补上本地补词、跨源检索、诊断和日志中的搜索词。凭据、二维码、签名地址、私人歌单不得进入模型或公开问题单。
5. **开源和托管。** GPL 及依赖的 MIT 许可仅授权各自的软件。另核对[第三方声明](../../THIRD-PARTY-NOTICES.md#L56)将 yt-dlp 列为 Unlicense 与[上游说明](https://github.com/yt-dlp/yt-dlp#license)对 PyInstaller 可执行文件标注 GPLv3+ 的差别。当前由[下载管理器](https://github.com/chenlianwd/TuanRadio/blob/8f9a56b9b85e08d3accb0b08876d27264396e2ad/AIRadio.Desktop/Services/YtdlpManager.cs#L172)从上游获取，先确认固定版本及是否自行分发，不能直接认定违反 GPL。[GitHub 下架政策](https://docs.github.com/en/site-policy/content-removal-policies/dmca-takedown-policy)意味着公开源代码与附件均需纳入投诉预案。单纯平台条款争议不自动构成 DMCA 侵权。

## 4. 下一版的可验收清单

- **立即**停止扩大高风险版分发。盘点安装包、APK、更新清单、历史附件、默认配置、示例与文档。先准备替代版并验证升级路径，再决定如何撤下旧附件，保留必要证据及已分发 GPL 二进制对应源码的合规获取方式。收到具体通知时优先按通知和法定时限处理。
- **下一补丁**采用两端共用的授权清单，默认没有用途许可就不执行。覆盖登录、搜索、播放、元数据、缓存、推荐、诊断与 AI。拒绝执行时用户偏好、旧配置、环境开关和对话命令不能重新开启。保留退出、删除凭据和清缓存的离线入口。旧收藏可显示为不可用，避免直接删除用户整理成果。
- **验证**用模拟服务和出站请求记录覆盖新装、旧版升级、仅本地播放、空预置、自动开台、锁屏续播、后台预取、歌词封面、诊断、登录失效、切换账号和恢复队列。受限来源请求数应为零。仅试听、403、地区限制不触发旧接口或自动换源。无可播来源时正常待机。检查两个桌面变体和 APK 的实际打包清单。
- **恢复前**每源留档运营主体、合同或条款快照与日期、地区、平台、期限、允许用途、禁止用途、署名样式、最长留存、撤销办法、复核负责人。每次发布复核，条款变化时重新判断。代码审查同时检查公开仓库内的独立示例、验证工具和旧实现，不能仅隐藏界面。
- **投诉响应**公布专用联系渠道，收集权利证明、作品或站点、涉及版本与复现路径。登记、保全最少必要证据、暂停争议项、核查历史版本、回复并记录处理。不要索取账号凭据。若涉及律师函、平台正式通知或托管下架，及时交律师核查，避免未经判断提交反通知。

向平台询证时可直接说明下列需求。

> TuanRadio 是以 GPL-3.0-only 公开源代码、免费分发 Windows 和 Android 安装包的个人音乐播放器。拟由用户设备直连贵方服务。请确认允许的官方接口、授权主体与地区，能否提供账号登录、歌单读取、应用内点播、后台播放、跨平台搜索和混合队列、歌词封面及锁屏展示。另请说明元数据缓存、用户收藏、诊断、AI 推荐和语音串场的许可范围，是否覆盖相关音乐及附属作品权利、允许公开的源码范围、署名与回链要求，以及到期和撤销流程。对未涵盖的用途，请标明需另行取得的许可。
