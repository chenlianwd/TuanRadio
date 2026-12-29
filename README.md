<div align="center">

<img src="docs/branding/banner.jpg" alt="TuanRadio — A retro radio experience powered by AI DJs." width="100%" />

# TuanRadio

**A retro radio experience powered by AI DJs.**  
*由 AI DJ 驱动的复古电台，支持 Windows 和 Android。*

[![Release](https://img.shields.io/github/v/release/chenlianwd/TuanRadio?style=flat-square&color=56F5C4)](https://github.com/chenlianwd/TuanRadio/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6?style=flat-square)](https://github.com/chenlianwd/TuanRadio/releases)
[![Android](https://img.shields.io/badge/Android%208%2B-ARM64-237D47?style=flat-square)](#android-独立版)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-GPL--3.0--only-blue?style=flat-square)](LICENSE)

**简体中文** | [English](README.en.md)

</div>

---

TuanRadio 是一款基于 **.NET 10** 与 **Avalonia** 的复古 AI 电台。你可以和 DJ 聊天点歌、收听串场和个性化推荐，也可以直接播放本地音乐、在线歌曲、网络电台和播客。

[Windows 桌面版](#快速开始)支持离线语音点歌、硬件回环频谱和局域网手机遥控。[Android 独立版](#android-独立版)可以脱离电脑使用，支持文字点歌和后台播放。

<div align="center">
  <img src="docs/screenshots/zh/demo.gif" alt="TuanRadio 运行效果演示：复古时钟舞台、实时频谱、逐行歌词与 AI DJ 点歌对话" width="520" />
  <br />
  <sub><em>实机效果演示：像素风主播口型联动与演播室红灯、频谱实时切换、底边微光进度条悬停交互与时钟 ↔ 逐行同步歌词无缝切换。</em></sub>
</div>

---

## 快速开始

### 方式一：普通用户 1 分钟开箱（推荐）

无需本地编译，也**无需先配置 AI Key** 即可立即听歌（本地曲库、Audius 开放曲库、全球网络电台与精选播客开箱即用）：

1. 前往 **[GitHub Releases](https://github.com/chenlianwd/TuanRadio/releases)** 下载最新 Windows 版本：
   - **一键安装版（推荐）**：下载 `TuanRadio-win-Setup.exe` 双击安装（无需管理员权限、自带 .NET 运行时、自动创建桌面快捷方式，支持在「设置 → 外观与通用 → 版本与更新」中一键静默差分升级）。
   - **绿色免安装版**：下载 `TuanRadio-v*-win-x64.zip`，解压到任意目录，直接运行 `AIRadio.exe`。
2. 打开即可收听；如需体验 AI DJ 串场、歌曲故事与智能点歌，进入 **「设置 → AI 服务」** 一键选择 DeepSeek / 智谱 GLM / Kimi / 通义千问 / 硅基流动 / 本地 Ollama 等预置并填入 API Key 即可。没有 API Key 也能用：点状态栏的 **「免费开启」**，按向导二选一——注册智谱领取免费的 GLM-4-Flash（同时支持 GLM-4.7-Flash）Key，或选 **「在本机离线运行」** 让播放器自动下载并启动本地 AI（约 4.7GB，不联网也能用；有独立显卡才够快，向导会先如实告知本机能不能跑）。

> **运行环境与系统说明**
> - **最低系统要求**：Windows 10 2004（内部版本 19041）及以上，x64。
> - **SmartScreen 提示**：应用未购买商用数字签名，首次运行如遇「Windows 已保护你的电脑」，点击「更多信息」→「仍要运行」。
> - **按需下载说明**：「按住说话」语音识别首次使用时自动下载离线 Whisper 模型（约 140MB，可手动放置 `ggml-base.bin` 至 `%LOCALAPPDATA%\AIRadio\models\ggml-base.bin`）；选择「在本机离线运行」时按需下载本地 AI 运行时与模型（约 4.7GB，存放在 `%LOCALAPPDATA%\AIRadio\ollama`，可在「设置 → AI 服务」里一键删除）。

> **公开单轨版（Windows v1.7.0 / Android v1.1.0 起）** 已移除内置网易云、酷狗、酷我、咪咕、YouTube 与 SoundCloud 接入，不再随包携带本地代理，清空硬编码第三方电台流并停止跨源补词补图。旧收藏、歌单标识与音源偏好完整保留，旧凭据可在设置中确认清理；绿色版请解压到新目录。

**音乐插件**　在设置的音源区域打开「管理音乐插件」。Windows 支持手动更新和恢复上一份签名包，插件以当前用户权限运行。Android 通过系统安装或更新配套应用。请通过独立渠道核对证书指纹后按需授权，更新后重新确认。可筛选待处理插件、查看权限变化，并在「诊断」中复制脱敏摘要。详见[配对、故障诊断与恢复](plugins/README.md)。

**开发版**　「管理音乐插件 → 配对 / 更改授权」中，勾选搜索和取流后可单独允许 AI DJ 自动推荐，默认关闭。旧收藏、歌单可在「批量匹配」开始前选定目标插件，核对版本后另存。网易云和酷狗 0.4.0 仅供离线演示，不能登录真实账号或播放音乐。

### 方式二：开发者 3 分钟源码运行

**前置要求**：Windows 10/11 (x64)、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```bash
# 1. 克隆仓库
git clone https://github.com/chenlianwd/TuanRadio.git
cd TuanRadio

# 2. 构建并运行公开版
dotnet run --project AIRadio.Desktop/AIRadio.Desktop.csproj

# 验证公开版升级兼容性
dotnet test tools/PublicHostChecks -c Release

# 3. 运行自动化测试套件（3900+ xUnit 与 Avalonia Headless 测试）
dotnet test AIRadio.Core.Tests/AIRadio.Core.Tests.csproj -v:minimal
dotnet test AIRadio.Desktop.Tests/AIRadio.Desktop.Tests/AIRadio.Desktop.Tests.csproj -v:minimal -p:UseSharedCompilation=false
```

> **提示**：Git Bash 下 MSBuild 属性请统一使用 `-p:` 形式（`/p:` 会被 MSYS 转换）。VSCode 中按 `F5` 可自动构建并启动。

---

## Android 独立版

适用于 **Android 8.0 及以上的 ARM64 手机**（当前已发布至 `android-v1.1.0`）。已在魅族 20（Android 16）上验证基础播放、播客封面与码率徽标、锁屏通知栏控制、蓝牙输出、同签名插件升级与多音源搜索，长时间熄屏播放、来电和蓝牙切换仍在持续验收中。[查看真机验收记录](docs/plans/2026-12-10-android-port-design.md#32-首轮真机验收与音源修复)

到 [Releases](https://github.com/chenlianwd/TuanRadio/releases) 找标签以 `android-v` 开头的那一版（页面上标着 Latest 的是 Windows 版），下载 `TuanRadio-Android-vX.Y.Z-arm64.apk` 安装。也可以从 [Android 构建记录](https://github.com/chenlianwd/TuanRadio/actions/workflows/android.yml) 打开一次成功的构建，在 **Artifacts** 下载 `tuanradio-android-arm64`，解压后安装 APK。若系统提示签名不一致，请先保留需要的数据，卸载会清除应用内记录。应用只提示带 APK 的 `android-vX.Y.Z` 正式更新，并显示几条更新内容；点「更新」会在应用里下载并校验安装包，再交给系统安装器（第一次要在系统设置里允许「安装未知应用」），也可以从「发布页」自己下载安装；自动检查可在设置里关闭。（更新内容、自动检查的开关与应用内下载安装从 v1.0.0 之后的版本起才有，v1.0.0 里发现新版本后只给出发布页入口。）

- **电台与 AI DJ** 支持滑动切歌、循环四档、歌曲反馈和歌曲故事。队列已有待播歌曲时，调整氛围从下次推荐生效。未配置大模型或调用失败时，常用点歌指令由本地规则处理，在线搜歌仍需联网。说「别放某首歌」时，DJ 点的还是这首歌就不会点播，换一首别的歌照常（这条规则两端共用）。歌名旁的心形是收藏开关，收藏时顺带告诉 DJ 你喜欢这首歌。取流或缓冲期间播放键显示等待状态，此时点一下是暂停。让 DJ 调音量、定时、切循环或换深浅色时，当场生效的会在回复下面挂一条可撤销的回执，换主播这类要先点「确认修改」。「音量调到 30」「定时 30 分钟」「单曲循环」「深色模式」，以及「暂停」「下一首」「继续播放」，都直接生效，不用等大模型，没配大模型时也能用。点歌可以说「周杰伦和林俊杰的歌」让两位轮着排，或「放一首晴天，再来一首夜曲」连着点。
- **主播与音色** 六位内置主播可换音色、调音调和语速，每档音色有一句专属试听。设置页可新建自定义主播（名称、简介、人设、识别色、头像），语音可用内置音色，也可接 OpenAI 兼容、GPT-SoVITS 或 Fish Audio（地址须为 HTTPS，Key 加密保存在手机上）。角色卡可导入导出，卡片里不含密钥。电台页的主播头像随播报开口、按情绪换表情，调频音效可关闭。
- **真实频谱、歌词与后台播放** 频谱跟着正在播放的音乐和 DJ 的声音起伏。在舞台上向下拉展开整页歌词，点一行从那一行接着唱；列表可以手动翻看，停手几秒后自动跟回当前行，页面底部有上一首、播放暂停和下一首。在线歌曲的专辑封面会自动补上，播客单集用节目自己的图片，都显示在锁屏和通知栏的播放控制里；音质徽标显示实际播放的编码与码率。别的应用短暂打断时自动暂停或压低音量，恢复后接着播。
- **对话与操作细节** 对话页可一键清空当前聊天（不影响 DJ 已记住的音乐口味），点 DJ 的回复可复制。软键盘弹出后，点聊天区的空白处即可收起键盘，没发出去的草稿保留。清空播放队列、清理旧账号资料前会先确认。播放、切歌、收藏与拖动排序带轻触感反馈，弹出面板可按住标题向下拖动关闭。
- **发现与设置** 支持本地曲库、在线歌曲收藏、队列逐首调整与「下一首播放」、播客倍速与基于单集简介的 AI 速读。电台可按流派浏览和收藏，添加自定义电台前会先探测地址，也能导入 M3U / M3U8 / PLS 播放列表；播客可退订，订阅可通过 OPML 导入导出。深浅色可选跟随系统、浅色或深色。可调整音源顺序和换源策略，并逐个诊断音源是否连得上。大模型服务可拉取可用模型列表。停用音源后，当前歌曲可播完，队列中的在线歌曲会在开播前重新检查来源。本地文档失效或停用后不会转交在线音源搜索。
- **旧版升级** 旧收藏、歌单中的歌曲标识和音源偏好保留。旧音源不可用时，点「重新匹配」按歌名和歌手搜索。核对版本后，Windows 可点「另存新版」，Android 可点 ♡ 收藏或通过 ⋯ 加入队列。原记录保留。旧账号凭据不会传给插件，可在设置中确认清理。
- **批量匹配** Windows 曲库或收藏、Android 收藏或队列会显示可匹配的旧曲目数。核对音源后开始，可暂停、继续或重试。可一键选中高可信项，其他版本逐首选择，确认后才保存。Android 队列匹配结果加入收藏，不改变播放顺序。关闭面板会丢弃未保存的选择。
- **音源连接** 在「设置 → 音源」中。OpenSubsonic 需填写 HTTPS 地址和账号密码，连接成功才保存。Jamendo 需要 Client ID，并自动展示曲目创作者、CC 许可与原页直链；Audius 附带使用条款与隐私说明入口。凭据加密保存在手机上。停用会保留凭据，点「已配置 → 清除配置」并确认可删除。
- **聊天归纳默认开启**，可在「设置 → 画像 → 从聊天了解我的偏好」关闭。开启时本地最多暂存 20 条消息片段，每条最多 200 字。通常积累 8 条后或手动重新归纳时，片段会交给你配置的 AI 服务。归纳成功会清除已用片段，关闭开关会清除画像中的片段和性格印象，保留听歌偏好。口味学习默认开启，可在同一张卡片关闭；关闭只暂停，已有的记录保留。
- **天气** 通过公网 IP 估算城市，再向 Open-Meteo 查询该地区的天气。地名和天气可能随 DJ 上下文发送给你配置的 AI 服务。

---

## 产品截图

| 主界面：时钟舞台（默认） | 主界面：逐行同步歌词模式 |
| :---: | :---: |
| ![时钟舞台](docs/screenshots/zh/main-stage.png) | ![歌词模式](docs/screenshots/zh/main-lyrics.png) |

*左：复古像素风 DJ 主播头像（播报时随真实音量驱动口型开合并点亮边框）+ 中央大字号复古时钟 + 两侧真实硬件回环频谱 + 右下角实时天气 + 底边微光进度/音量轨 + 带发言主播头像的 AI DJ 对话；右：点击中栏无缝在时钟与逐行同步歌词间切换（自动记忆偏好），两侧动态频谱常驻。*

| 设置：AI 服务与快捷预置 | 设置：音乐音源与治理 |
| :---: | :---: |
| ![设置：AI 服务](docs/screenshots/zh/settings-top.png) | ![设置：音源与曲库](docs/screenshots/zh/settings-bottom.png) |

<div align="center">
  <img src="docs/screenshots/zh/compact-mode.png" alt="简洁播放模式" />
  <br />
  <sub><em>简洁播放模式（Compact Mode）：标题栏一键收缩为两行紧凑卡，实时滚动单行动态歌词（无词时退回曲目信息），迷你频谱与无损徽标实时同步，支持窗口置顶。</em></sub>
</div>

---

## 功能亮点

- **临时调整推荐（开发版）** 在双端对话中单独发送「多来点老歌」「今天别放这么伤感的」「来点舒缓的」或「多放点欢快的歌」。无需配置模型，从下一次自动推荐开始生效，保留当前播放和手动队列。说「恢复默认推荐」可取消，重启后自动清除。专注和伴眠期间优先遵循场景设置。
- **最近播放（开发版）** 在 Windows「收藏 → 最近播放」或 Android「发现 → 音乐 → 最近播放」中，重新点播这台设备上最近听过的 100 首歌曲。重复播放会移到最前。清空记录会保留收藏、队列和听歌画像。
- **每日与同步（开发版）** 从 Windows 曲库或 Android「发现 → 音乐」选择晨间、晚间，回看已保存的节目，或将当前队列存成歌单。自动推荐会在本机降低近期重复曲目的优先级。可按类别导出明文备份，或用电脑上的一次性配对码在局域网内单次传输。接收后先预览再确认。
- **队列与推荐（开发版）** 在「每日与同步」中查看推荐理由，或整理队列副本、批量收藏和重新匹配在线歌曲。点「保存接力」会把当前进度和后续可迁移歌曲存为歌单。同步时勾选「歌单」会发送全部可迁移歌单。接收端确认后，在「历史与歌单」打开对应接力歌单，点「接力播放」。两端都需要可用的音源及各自的授权。
- **临时选曲（开发版）** 试试「今晚听点轻松的粤语老歌」「多探索新歌手」「多听熟悉的歌手」「最近别推荐这个歌手」。临时设置四小时后失效，也可说「恢复默认推荐」。在「每日节目」里还可以选择通勤、加班、雨天、周末和深夜，或查看基于本机保留记录的七日回顾。
- **插件歌单（开发版）** 输入筛选词只查已加载曲目。点「搜索全歌单」继续逐页读取，每轮最多再读 60 页，仍有下一页时可继续。每组最多显示 100 首。筛选和分组不改变播放顺序。

- 🎙️ **AI DJ 双模交互、自定义主播与多曲编排**：文字畅聊支持单曲点歌、AI 对话编排多曲队列（含歌手校验与电台后台提前预排下一组曲目）以及**对话调整电台偏好与分级确认**（音量、定时、循环、深浅色的常用口令直接生效，不依赖大模型），按住麦克风即可离线语音点歌（Whisper 本地识别 + LLM 同音纠错）；支持按真实时段与天气动态生成开台欢迎语、自动串场与 `STORY` 现曲讲述；内置复古像素风口型联动头像，并支持创建**自定义 AI 主播**（多帧头像试看、按语言筛选的扩充免费内置 Edge TTS 音色与语速/音调微调、OpenAI 兼容 / GPT-SoVITS / Fish Audio 可扩展语音引擎，以及脱敏角色卡导入导出）。
- 📻 **复古电台视听美学与专注/伴眠场景**：纯数学算法程序化合成调频静电杂音与台呼（零外部音频体积）、WASAPI 回环硬件采集 1024 点真实 FFT 频谱（点击循环切换经典柱状 / 镜像脉冲 / 霓虹波形 / 星点粒子 / **复古荧光 VFD** / **极光微澜** 共 6 种样式）、底边微光边缝进度条与同款音量滑条、时钟/歌词双模切换、简洁迷你卡与系统托盘、**专注伴学模式**（偏向纯音乐、曲间静默免打扰）以及**睡眠定时渐弱淡出与深夜伴眠柔声模式**。
- 🌍 **全球网络电台与自定义流导入**：集成全球开源网络电台与 8 大离线精选流派保底库，支持单流 URL 手动录入（含 ICY 流可用性探测与局域网自建电台直连）及 M3U / M3U8 / PLS 批量列表导入与收藏隔离。
- 🎧 **播客 RSS / OPML 订阅与 AI 一分钟速读**：曲库抽屉内置精选公开播客与自定义 RSS / Atom 订阅，支持标准 OPML 文件批量导入导出、长音频断点续播持久化以及专属 **0.75x–2.0x 倍速播放与 -15s / +30s 快捷跳转**；每期提供独立「AI 速读」按钮由 AI DJ 基于 Shownotes 语音导听，无文字简介时自动安全截取开头音频经内置 Whisper 转写后再提炼导听。
- 📱 **局域网 Web 遥控器（Web Remote）**：零第三方依赖内嵌 HTTP/WebSocket 局域网服务与令牌鉴权，同一 Wi-Fi 下手机扫码直连离线 SPA 遥控台；支持播控、音量、进度拖拽、播客倍速与快退快进、专注/睡眠模式切换、实时滚动点击跳转歌词、AI DJ 点歌对话，以及按需浏览点播节目单、歌单、收藏夹、网络电台与播客单集。
- 🧠 **长期口味画像与防茧房推荐**：Radio Mode 自动续播按收听意图生成会话节目单；本地 30 天半衰期长期收听画像（歌手亲和度、语种配比、分时段偏好、Dislike 黑名单、LLM 口味摘要与性格印象）同时注入推荐与 DJ 对话双链路，并主动引入探索方向防止茧房。
- 🔀 **多音源搜索** 支持本地曲库、OpenSubsonic 和 Audius，配置开发者凭据后可接入 Jamendo（附 CC 署名与原页链接）。搜索页并行查询已启用的音源，可按单源筛选。
- 💎 **真声音质透明呈现**：实时展示音质品级（标准 / 高清 / 无损 / 试听），悬停 ToolTip 可见以 LibVLC 底层解码为准的真实编码（MP3/FLAC/AAC）、码率、采样率与声道。
- 🎨 **无障碍、多调色板与冬日圣诞主题**：跟随系统 / 浅色 / 深色三态主题 × 五套调色板（薄荷绿 / 暖琥珀 / 蒸汽波紫 / 冰蓝 / **冬日圣诞**），全量通过 WCAG 2.1 自动化对比度门禁测试；冬日圣诞主题内置二维动态起伏积雪与切歌平滑融雪、旋转雪晶、顶部挂灯串、可摇动抖雪的圣诞树、进度条驯鹿雪橇、四品种可点击切换的互动雪橇犬（跑/站/坐/躺/雪地打滚五套连续动作与 2D 脚印）、输入框打字溅雪线及像素主播圣诞帽。
- 🚀 **现代自动更新与系统整合**：安装版内置 Velopack 差分升级，标题栏提醒新版本、后台每天自动检查（可在设置里关闭），更新前是暂停的话升级重启后不会自动开播；完整支持耳机/键盘媒体键、Windows SMTC 锁屏封面与进度联动及最小化到托盘。

---

## 界面与设置导览

### 主界面四大区域

- **标题栏与品牌头（Title Bar & Brand Header）**：顶部标题栏提供一键收缩至简洁播放模式、最小化与关闭；品牌头左侧为动态复古像素风（或自定义多帧）主播头像与简介，支持语音音量驱动口型、情绪表情与自然眨眼（点击展开主播名片网格切换），右侧集成 5 项功能按钮簇（多源搜索、专注模式、睡眠定时、局域网 Web 遥控器、设置）。
- **时钟舞台（Clock Stage & Lyrics）**：内嵌玻璃表窗承载中央复古大字时钟（冒号 1Hz 柔和呼吸、深色态微辉光）与逐行同步滚动歌词轻点切换，两侧 1024 点真实 FFT 动态频谱（点击循环切换 6 种样式，含复古荧光 VFD 与极光微澜），右下角集成 Open-Meteo 实时天气简述与温度指示器。
- **播放甲板（Player Deck）**：左侧三连播放电平条微动、曲目信息与真声音质徽标、带按压触感的播控（含随机与四态循环 `DJ/ALL/ONE/OFF`）与红心收藏、曲库/电台/播客抽屉入口、同款微光音量轨（静止常显 2px 细光带与百分比，悬停/拖拽时平滑增厚并淡入调谐针）、即时反馈行（`NOPE` / `SIM` / `CALM` / `FIRE` / `STORY`；播客模式下自动切换为倍速与 `-15s / +30s` 控制条）与底边微光边缝进度轨道。
- **聊天交互区与状态栏（Chat & Status Bar）**：演播室场记条（带发言主播头像与专属色标识）与点歌纸条对话样式，支持 AI 多曲编排与按住麦克风离线语音点歌；底部展示 `TUANRADIO FM` 台标与统一状态机灯箱（`ON AIR` / `CURATING` / `SEARCHING` / `SPEAKING` / `ERROR`，AI 播报或录音时切入演播室红灯态）。

### 设置页 5 大分组

| 分组 | 核心配置内容 |
| :--- | :--- |
| **AI 服务** | 主流厂商多端点预设目录（DeepSeek / 智谱 GLM / Kimi / 通义千问 / 硅基流动 / OpenAI / Anthropic / Gemini / 本地 Ollama），支持多协议与专属套餐端点切换、按服务商与计费域独立安全存储凭据、多模型推荐/远端拉取及一键连接诊断；未配置时提供「免费开启」向导（免费模型角标、智谱免费 Key 一键领取，或在本机离线运行：自动检测硬件、断点续传下载并启动本地 AI 运行时与模型，支持卸载） |
| **音乐音源** | OpenSubsonic / Audius / Jamendo 配置与条款说明、逐源启停/排序（含本地曲库；目录导入与重扫位于曲库抽屉内）、全局源策略与逐源健康/权益/风控诊断 |
| **主播与语音** | 内置与自定义 AI 主播创建/管理、静态与多帧口型头像试看及提示词复制、按语言筛选的免费内置 Edge TTS 音色与语速/音调微调、OpenAI 兼容 / GPT-SoVITS / Fish Audio 外部语音引擎、脱敏角色卡导入导出、播报与程序化 FM 杂音/台呼开关及混音方式（压低音乐 / 暂停音乐） |
| **外观与通用** | 中英文界面与 AI 回复语言、天气城市搜索/自动定位、三态主题 × 五套调色板（含冬日圣诞互动主题）、星空与频谱样式、简洁模式置顶/单行歌词/音量滚轮调节、关闭动作与局域网 Web 遥控器、应用内版本检查与胶囊进度更新 |
| **收听画像** | 口味学习开关、LLM 口味摘要与性格印象生成、语种配比与时段偏好、喜爱/避开歌手排行、Dislike 黑名单逐项解封与一键清除 |

> **数据与日志位置**：用户设置、本地歌单、收听画像、本地曲库索引与运行日志均保存在 `%APPDATA%\AIRadio\`（播放排查优先查看 `logs\airadio-*.log`）。

---

## 项目结构

```text
AIRadio.Core/               跨平台核心领域类库（net10.0，零平台依赖，全面 JSON 源生成）
  Models/                   RadioState、TrackComparer、VoiceOption 等共享模型
  Services/                 AudioService 编排内核、RadioOrchestrator、AI DJ、LLM、Edge TTS、歌词、长期收听画像、睡眠定时与专注/伴眠场景
AIRadio.Desktop/            Windows 桌面宿主应用（Avalonia 11.3.9 + ReactiveUI + Velopack）
  Assets/                   应用图标与矢量资源
  Converters/               共享 XAML Converter
  Services/                 LibVLC 播放引擎、NAudio TTS 输出、WASAPI 频谱、Whisper ASR、播客转写、局域网 Web 遥控器 (WebRemote/)、系统托盘与 SMTC 等
  Themes/                   Colors.axaml 主题 token + Palettes/ 五套调色板叠加层（含冬日圣诞主题）
  ViewModels/ Views/        ReactiveUI ViewModel 与 Avalonia 视图（主界面/设置/简洁模式/曲库抽屉/独立搜索浮层）
AIRadio.Desktop.Music/      音乐领域独立类库（net10.0，桌面与 Android 共享）
  Models/                   Track、RadioStation、PodcastFeed、PodcastEpisode、RadioSceneMode 等核心实体
  Services/Music/           Contracts、Broker（中枢聚合、策略编排与解析缓存）、
                            通用插件协议与播放传输策略、
                            Providers（本地/OpenSubsonic/Audius/Jamendo、Radio/ 网络电台、Podcast/ RSS 与 OPML）、
                            Adapters、Playback（MediaUriPolicy 安全白名单与重定向复检）
AIRadio.Android/            Android 独立移动版（net10.0-android36.0，Avalonia.Android + Media3 ExoPlayer）
  Platform/                 Media3 播放/TTS 引擎、AndroidKeyStore 安全存储、权限与偏好持久化
  Services/                 MediaSession 前台服务与进程级电台运行时
  UI/                       深浅色 × 5 套主题、星空/9 种频谱/时钟歌词双模舞台与 4 页签移动界面
AIRadio.Core.Tests/         跨平台核心、通用插件协议与 Android 无设备宿主测试
AIRadio.Desktop.Tests/      Windows 桌面与 Avalonia Headless 测试套件（含安卓界面的无头测试）
tools/                      publish.ps1 自动化出包流水线、品牌图标导出与截图工具
```

---

## 架构与稳定性

- **服务解耦与中枢模式**：`AudioService` 集中管理 LibVLC 播放状态、TTS 语音插播与调频音效；`MusicSourceBroker` 承接多音源搜索编排、逐源熔断、跨源回退择优与连接诊断。
- **播放安全纵深防御**：外部媒体 URL 进 LibVLC 前经 `MediaUriPolicy`（fail-closed scheme 白名单、私网禁段、DNS 复查、禁内嵌凭据）与 `PlaybackRedirectGuard`（逐跳重定向复检）双重把关。
- **持久化原子性**：本地歌单、应用设置、播客进度与收听画像均采用临时文件落盘再替换的原子写入机制，跨线程读取返回不可变快照。

---

## 已知限制

[数据使用、清除记录与问题反馈](docs/data-and-feedback.md)

- 外部流媒体音乐 API 可能因上游风控、地区限制或版权状态变动失效；应用通过硬超时、逐源健康度监控、队列前瞻 3 首预检和跨源自动自愈降级应对。
- 音源声明的 `Referer` 播放请求头为尽力投递——LibVLC 3 原生核心 HTTP 客户端不支持动态设置该请求头，属上游限制；`User-Agent` 与 `Cookie` 通道完全可靠。
- 收听画像保存在本地文件（`listener-profile.json`），不跨设备同步。AI 归纳、推荐和 DJ 对话会按需将相关偏好或摘要发送给你配置的模型服务。

---

## 许可证

本项目以 **GPL-3.0-only** 许可证发布（见 [LICENSE](LICENSE)），Copyright (C) 2026 chenlianwd。  
随包分发的第三方开源组件许可声明与版权见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
