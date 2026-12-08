# TuanRadio 冬日圣诞主题（Winter Christmas）设计方案

> **状态**：Phase 1–3 已实现并通过自动化测试（待实机视觉验收）  
> **日期**：2026-12-08  
> **适用版本**：v1.4.x+（.NET 10 / Avalonia 11.3.9 / ReactiveUI）  
> **已确认裁决**：
> - 不加入舞台顶沿微灯串（保持极致简洁）；
> - 关闭设置里的「背景动效」开关时，输入框保留静止白色薄雪线，仅关闭飘雪、小树灯珠呼吸与打字溅雪动画；
> - 像素圣诞帽在顶部品牌栏主头像、聊天区 28×28 助手消息头像与选人弹窗头像同步生效（自定义上传图片头像与兜底麦克风保持原样）。

---

## 1. 背景与设计目标

TuanRadio 当前内置四套纯色板主题（薄荷绿 / 暖琥珀 / 蒸汽波紫 / 冰蓝），背景粒子固定为上升星光。随着冬季与圣诞节临近，新增第五套主题——**冬日圣诞（`winter`）**，将主题能力从「纯换色」自然升级为**「配色 + 专属背景动效 + 交互微反馈 + 轻量节日装饰」**，并做到**简洁、耐看、复古电台味不丢**。

### 核心设计原则

1. **高级克制，避开「饱和大红大绿」**：深色档采用「冷杉深夜 + 暖炉香槟金 + 浆果红点缀」，浅色档采用「冬日雪霁白 + 深松针绿 + 蔓越莓红」，既一眼有圣诞氛围，又适合长时间盯屏。
2. **还原灵动的雪线交互**：频谱舞台以分层飘雪替代上升星光；聊天输入框顶边铺设柔和起伏的白色积雪线，打字或回车发送时地面雪花实时弹跳溅起（兼顾中英文输入法逐键手感）。
3. **零布局抖动、零功能退化**：所有雪花、雪线、像素帽、小圣诞树均通过自绘 `DrawingContext` 或透明叠层实现，不改变 700×700 主窗行高与紧凑布局，不破坏高频播控图标辨识度与既有点击路由。
4. **深浅双变体 + WCAG 自动化门禁**：完整支持 Dark / Light 两套变体，全量通过 [AccentPaletteTests.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop.Tests/AIRadio.Desktop.Tests/AccentPaletteTests.cs) 全部 25 组对比度审计。
5. **低功耗与可演进架构**：所有动效严格受视觉活跃与「背景动效」开关门控，输入框雪线静止态自动停帧（0 FPS / 0 CPU）；切回原有四套主题零残留，架构可直接复用于未来其他季节/氛围主题。

---

## 2. 主题配色方案（`Themes/Palettes/Winter.axaml`）

延续 [AccentPalettes.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Services/AccentPalettes.cs) 的叠加字典机制，只覆写 [Colors.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Themes/Colors.axaml) 基座已有 `<Color>` 键（Dark/Light 键集严格一致），不对原有三套叠加色板做任何侵入修改。

### 2.1 色板设计思路

| 维度 | Dark 档（冬夜壁炉） | Light 档（冬日雪霁） | 视觉意图 |
| :--- | :--- | :--- | :--- |
| **底色基底** | 极深冷杉黑绿（`WindowBg #FF070C0A`、`SurfaceShell #F0101B16`） | 清爽霜雾白（`WindowBg #FFEEF4F1`、`SurfaceShell #FFFCFFFD`） | 区别于琥珀棕黑、冰蓝冷黑与基座紫黑 |
| **主强调色** | 暖炉香槟金（`AccentGreen #FFF5CE7E`） | 深冷杉松针绿（`AccentGreen #FF1B6B46`） | 深底如暖光灯珠柔和不刺眼；浅底呈圣诞贺卡松绿 |
| **副色族** | 冬青浆果红（`C_FFA783FF #FFFF8A8F`） | 蔓越莓红（`C_FFA783FF #FFB52638`） | 用于频谱副色、聊天发送者名、收藏红心点缀 |
| **策划态色** | 冷杉薄荷绿（`StateCuratingColor #FF7CE3B5`） | 暖古铜金（`StateCuratingColor #FF8A5A00`） | 与主副色构成金/绿/红和谐三色组 |
| **复古语义色** | `StudioOnAirColor #FFFF6369`、`VfdPeakColor #FFFF6E73` | `StudioOnAirColor #FFC41E2A`、`VfdPeakColor #FFC82A36` | 保持演播室红灯与 VFD 峰值辨识度 |
| **背景雪色** | `StarColor #FFF2F8FF`（清透微冷雪白） | `StarColor #FF6C8A9E`（霜灰蓝） | 解决浅底白雪不可见问题 |

### 2.2 WCAG 2.1 对比度预校验结果

已按 [AccentPaletteTests.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop.Tests/AIRadio.Desktop.Tests/AccentPaletteTests.cs#L329-L415) 同一合成与亮度算法对上述完整色表跑完 25 组审计色对（正文 ≥4.5:1、图形 ≥3.0:1）：

- **Dark 档**：25/25 全部通过，最紧余量为向导错误文字 `5.36 / 4.5`；
- **Light 档**：25/25 全部通过，最紧余量为向导硬件提示文字 `4.75 / 4.5`；
- **新增冬日收藏红心图形对**（`C_FFA783FF` 叠按钮底）：Dark 约 `6.6:1`、Light 约 `5.5:1`（远超图形 3.0 门槛）。

---

## 3. 五大功能模块详细设计

### 模块 A：主题特性框架扩展（轻量演进）

- **代码触达**：[AccentPalettes.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Services/AccentPalettes.cs)、[SettingsViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/SettingsViewModel.cs)、[MainWindowViewModel.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/ViewModels/MainWindowViewModel.cs)、[AppLanguage.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop.Music/Services/AppLanguage.cs)。
- **核心设计**：
  1. `AccentPalettes` 新增常量 `WinterId = "winter"`，追加至 `AllIds` 末尾，`Normalize` 精确匹配 `"winter"`（与现有大小写严格匹配约定一致），`LoadPalette` 映射至 `Themes/Palettes/Winter.axaml`。
  2. 新增不可变描述符 `AccentThemeProfile`（含 `BackdropMode`: `Starfield` / `Snowfall`、`HasChristmasDecor`: `bool`），提供纯函数 `AccentPalettes.GetProfile(string? id)`。
  3. 暴露 `AccentPalettes.CurrentId` / `AccentPalettes.CurrentProfile` 与 `AccentPalettes.Changed` 事件，并将静态状态绑定到当前 `Application` 实例（通过 `ReferenceEquals(Application.Current, _appliedApp)` 防护：当 headless 测试新建干净的 `Application` 且尚未调用 `Apply` 时，自动视作 `MintId`，杜绝跨用例静态状态污染）。
  4. `MainWindowViewModel` 从 `SettingsVM.SelectedAccentPalette` 派生响应式布尔属性 `IsWinterTheme`（`AccentPalettes.GetProfile(id).HasChristmasDecor`），供顶层 XAML 视图直接编译绑定。
  5. 多语言词条：
     - 配色下拉选项：`冬日圣诞` / `Winter Christmas`；
     - 原 `S_Starfield` 更新为「背景动效（星空 / 飘雪）」/ `Backdrop Effects (Stars / Snow)`（已核查全库测试无硬编码旧文本）。

---

### 模块 B：频谱舞台冬日飘雪与底沿薄雪线（`StarfieldView` 双模式升级）

- **现状**：[StarfieldView.axaml.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/StarfieldView.axaml.cs) 通过 55 个 `Ellipse` 在 `Canvas` 上 30fps 更新坐标，已接入 `ClockStage` 传入的 `PushSpectrum(float[])`。
- **升级方案**：
  1. 保留 `StarfieldView` 类名、XAML 标签与 `PushSpectrum` 公共契约，将渲染升级为纯自绘 `DrawingContext`（消除每帧 55 个 UIElement 布局属性变更）。
  2. 新增 `StyledProperty<bool> IsSnowModeProperty`（由 [ClockStage.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/ClockStage.axaml) 绑定 `IsWinterTheme`）与 `StyledProperty<bool> IsAnimationSuspendedProperty`（供低功耗门控使用）：
     - **星空模式（`false`）**：100% 保留原有 55 颗上升星光与频谱脉动观感；
     - **飘雪模式（`true`）**：
       - **三层景深预分配结构数组**（约 65 颗常驻 + 至多 20 颗阵雪槽位，热路径零分配）：
         - 远景层（45%）：半径 `0.8–1.3px`，缓速下落（`0.25–0.45 px/帧`），低透明；
         - 中景层（38%）：半径 `1.4–2.1px`，中速下落（`0.5–0.85 px/帧`）+ 正弦微风横摆；
         - 近景层（17%）：半径 `2.2–3.0px`，较快下落（`0.9–1.35 px/帧`）+ 极淡外圈软光晕（还原 Antigravity 柔和散景雪点质感）。
       - **低频微风联动**：对 `PushSpectrum` 前 6 个低频段做慢速平滑（阻尼 `0.08`），驱动温和阵风横移（附加横移 `≤ 0.45 px/帧`），有呼吸感但不晃眼。
       - **舞台底沿柔和薄雪线**：在 `ClockStage` 最底沿绘制 `2–4px` 自然起伏的柔和雪丘曲线（Dark 档雪白半透渐变，Light 档雪白 + 极细霜蓝上缘线），右侧天气区压低至 `1.5px` 避免遮挡文字。
       - **彩蛋突发接口**：提供 `TriggerSnowGust()`，供模块 E 的小圣诞树点击注入持续约 `2.5s` 的微风阵雪，播完自然衰减回收。
  3. **画刷失效修复（Review 补洞）**：不再仅按 `ActualThemeVariant` 缓存画刷，改为每次解析 `StarColor` 实际颜色值并与缓存色比对（与 [SpectrumRenderer.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/SpectrumRenderer.cs#L54-L60) 同范式），同时订阅 `AccentPalettes.Changed`，确保同深浅模式下切换主题（如薄荷浅色 ↔ 冬日浅色）即时换色。
  4. **完整低功耗门控（Review 补洞）**：`ClockStage` 订阅 `vm.WhenAnyValue(x => x.IsCompactMode)` 并在 `OnAttachedToVisualTree` / `OnDetachedFromVisualTree` 挂载/退订宿主 `Window.PropertyChanged`（`IsVisibleProperty`、`WindowStateProperty`），窗口隐藏、最小化、简洁模式或关闭 `EnableStarfield` 时一律停掉 30fps 定时器（修补原 `StarfieldView` 在祖先 `ShellCard` 隐藏或窗口最小化时仍空转的盲区）。

---

### 模块 C：聊天输入框白色雪线与打字溅雪（新控件 `SnowLineOverlay`）

直接复刻截图里「卡片顶沿白色雪线 + 打字地面雪花跳动」的灵动手感。

- **落位与几何（零布局高度占用，Review 实测确认无裁切）**：
  - 在 [ChatArea.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/ChatArea.axaml#L213-L240) 中，Row 1 输入栏 `Border`（位于 Row 0 聊天区之后、渲染层级更高，默认 `ClipToBounds="False"`）内部将 `TextBox x:Name="ChatInputBox"` 放入同格 `<Panel Grid.Column="0">`，其后叠放 `local:SnowLineOverlay`：
    - `IsHitTestVisible="False"`、`ClipToBounds="False"`、`VerticalAlignment="Top"`、`Height="32"`、`Margin="0,-28,0,0"`；
    - 绑定 `IsVisible="{Binding IsWinterTheme}"` 与 `IsMotionEnabled="{Binding SettingsVM.EnableStarfield}"`；
    - 几何落位：底端 `4px`（控件内 `y = 28..32`）贴合 `ChatInputBox` 顶边（覆盖 `1px` 顶边框、最高只深入输入框顶部 `1.5px`，远离 `Padding="14,10"` 下的文本与光标），雪脊主体向上柔和隆起 `2.5–4.0px` 并顺 `CornerRadius="6"` 两端渐细收口；上方 `28px` 透明空间跨过输入栏 `10px` 上内边距与聊天室底缘 `18px`，供飞溅雪粒自由弹跳而不被裁切。
- **雪线轮廓与弹性物理**：
  - **静态轮廓**：按宽度每 ~`10px` 采样一个弹性节点，叠加 3 组确定性低频正弦生成柔和起伏的雪脊轮廓：
    - Dark 档：主色 `#E8F4FF` + 顶缘 `1px` 纯白微高光；
    - Light 档：主色 `#FFFFFFFF` + `1px` 淡霜蓝灰轮廓 `#668DA8BC`。
  - **弹簧-质点扰动**：每个控制点维护竖向位移 `dy` 与速度 `vy`（简谐弹簧 + 阻尼）。敲字时在光标对应 `X` 的邻近 3–4 个控制点施加微小竖向冲量，呈现「地面雪线被键盘敲震微跳」的弹性涟漪，约 `0.45s` 平复。
  - **飞溅雪粒池**（固定 64 槽位，热路径零分配）：
    - 单次敲字：在估算 `X` 附近释放 **4–7 颗** 细小雪粒（半径 `1.0–2.4px`），初速度 `vy = -1.8 ~ -3.8 px/帧`、`vx = -1.1 ~ +1.1 px/帧`、重力 `g = 0.16 px/帧²`、阻尼 `0.98`，落回雪线即消散；
    - 按回车发送（且输入非空）：沿雪线全宽释放 **12–16 颗** 轻盈雪雾。
- **Windows 中英文输入法（IME）与快捷键过滤（Review 强化）**：
  - `ChatInputBox` 以 `handledEventsToo: true` 订阅 `KeyDownEvent`：
    - 过滤纯修饰键（Shift/Ctrl/Alt/Win/方向键/Home/End/PageUp/PageDown/Tab/Esc/F1–F12）以及带 `Control`/`Alt`/`Meta` 修饰符的快捷键（避免 `Ctrl+A`/`Ctrl+C` 误触发溅雪；仅对 `Ctrl+V` 粘贴保留一次柔和溅雪）；
    - 普通字符键、空格、退格/删除与 **`Key.ImeProcessed`**（中文输入法拼音逐键）均触发溅雪，并加 `35ms` 节流防长按连发过密；
    - 光标横向位置 `X` 估算：基于 `CaretIndex` 前的字符粗估像素宽（ASCII ~`7.5px`、CJK ~`13.5px` + 左内边距 `14px`），在单行文本超宽时夹紧到右侧区 `[12, Width - 12]`，零布局测量开销。
- **零空转停帧与开关语义（已按裁决锁定）**：
  - 平时完全静止、**不启动定时器（0 FPS / 0 CPU）**；有击键冲量时按需启动 `16ms` 定时器，待所有粒子落地且节点速度/位移低于阈值后自动 `Stop()`；
  - 关闭 `EnableStarfield`（`IsMotionEnabled = false`）时，立即停帧清空飞溅粒子并复位雪线平滑静态轮廓——**保留静止白色薄雪线，不触发弹跳与溅雪**。

---

### 模块 D：6 位内置像素 DJ 戴迷你圣诞帽（`DjPixelAvatarView` 扩展）

- **现状**：[DjPixelAvatarView.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/DjPixelAvatarView.cs) 自绘 6 位 16×16 内置像素主播，Row 0–1 均为耳机头梁（`x=3..11`）。
- **Review 修订后的最佳挂载方案（解决 `DataTemplate` 跨层作用域问题）**：
  - 不在 `ChatArea.axaml` / `CharacterPicker.axaml` 的 `DataTemplate` 里写繁琐的 `$parent` 跨层绑定；改为参照 `DjPixelAvatarView.PixelateCustomImageProperty` 与 `CustomCharacterVisualRegistry.Changed` 的既有工程范式：
    1. 新增 `StyledProperty<bool?> ShowFestiveHatProperty`（默认 `null`，`AffectsRender`）；
    2. 为 `null` 时自动读取 `AccentPalettes.CurrentProfile.HasChristmasDecor`，并在 `OnAttachedToVisualTree` / `OnDetachedFromVisualTree` 订阅/退订 `AccentPalettes.Changed` 触发 `InvalidateVisual()`；
    3. 顶部品牌栏主头像（42×42）、聊天区助手消息小头像（28×28）与选人弹窗头像（38×38）**全部自动同步生效**；设置页自定义主播草稿预览（[SettingsView.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/SettingsView.axaml)）可显式传 `ShowFestiveHat="False"`，单元测试也可直接传 `true`/`false` 零全局依赖。
- **非破坏式叠绘**：
  - 完全不动 6 套 `BaseRows` 与 `BuildPixelGrid` / `AreAllGridKeysMapped` 契约；
  - 仅在 `Render()` 绘制完 16×16 像素网格后，对内置角色（`!spec.IsFallbackMic` 且未走自定义图片分支）叠加一顶歪戴的 **4 像素高迷你红白像素圣诞帽**：
    - 白绒帽檐：`y = 2`，`x = 4..10`（奶白 `#FFF9F2` + 淡底影 `#FFE0D8`），完整保留两侧监听耳机轮廓；
    - 红帽身：`y = 1`（`x = 5..10`）、`y = 0`（`x = 6..9`），圣诞红 `#FFD93848` + 高光 `#FFFF6B73` + 暗部 `#FFA61F2E`；
    - 右侧白毛球：`x = 11..12`、`y = 1..2`，当 `IsSpeaking && MouthOpenLevel >= 2` 时毛球上抬 `1` 格（`y = 0..1`），说话时微微轻晃；
  - 自定义上传头像与兜底复古麦克风保持原样不遮挡。

---

### 模块 E：角落极简小圣诞树彩蛋 + 局部圣诞微标图标

#### 1. 左下角极简小圣诞树（`ChristmasTreeBadge`）

- **落位与尺寸（Review 精调防频谱底缘碰撞）**：
  - `ClockStage` 高 `168px`，两侧频谱 `Height="118"` 居中占 `y = 25..143`，底缘留白为 `25px`（`y = 143..168`）；
  - 将 `ChristmasTreeBadge` 置于 `StageRoot` 内 `LyricsLayer` 之后（与 `EnvironmentIndicators` 同级，守住 `ClockStageLyricsCoexistenceTests` 索引断言），`HorizontalAlignment="Left" VerticalAlignment="Bottom" Margin="16,0,0,4"`，透明命中热区 `24×24px`，树体绘制区 `18×20px`（稳稳落在频谱下方空白带内，与右下天气齐平、零遮挡）。
- **视觉与动效**：
  - 三层极简冷杉剪影（Dark `#FF2E7D57`/`#FF3D996B`，Light `#FF1B6B46`/`#FF268558`）+ 树干 + 树顶 `3px` 暖金星 + 树身 4 颗 `1.8px` 暖金/浆果红微光灯珠；
  - 2.8s 周期错峰柔和呼吸，受 `EnableStarfield` 与窗口视觉活跃共同门控（关闭动效时常亮静态，零定时器）。
- **交互与路由隔离**：
  - `Cursor="Hand"` + 双语 Tooltip（`点一下摇落雪花` / `Click to shake snow`）+ `AutomationProperties.Name`；
  - 在 `Tapped` 处理器调用 `Starfield.TriggerSnowGust()` 并置 **`e.Handled = true`**，同时透明 `24×24` 背景吸收命中，绝不冒泡触发频谱切样式或中栏切歌词。

#### 2. 局部圣诞微标图标（克制替换 + 兼容既有测试与 Avalonia 优先级）

保留播放/暂停/切歌/随机/循环/搜索/专注/遥控/设置/资料库等高频核心工具图标的清晰骨架，仅微调 3 处语义天然契合的图标：

| 位置 | 实现要点（Review 补洞） | 视觉效果 |
| :--- | :--- | :--- |
| [TitleBar.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/TitleBar.axaml#L10) 左上标识 | **保留**原 `10×10` `Border`（`IsVisible="{Binding !IsWinterTheme, FallbackValue=True}"`），同格 `Grid` 叠放 `12×12` 六瓣雪花 `Path`（`IsVisible="{Binding IsWinterTheme, FallbackValue=False}"`）。保证无 `DataContext` 的 `AccentPaletteTests.Apply_UpdatesDynamicResourceConsumer_InRealView` 100% 兼容 | 常态保持圆点；冬日主题切换为精致六瓣雪花 |
| [MainWindow.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/MainWindow.axaml#L220) 睡眠定时 | `SleepTimerButton` 内改用 `<Grid>` 互斥显隐常规月牙与冬夜雪星月牙双 `<Path>`（均命中既有 `Button#SleepTimerButton Path` 与 `.active` 样式选择器） | 保留月牙 100% 辨识度，右上角多一颗极简四角雪星 |
| [PlayerDeck.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/PlayerDeck.axaml#L197) & [CompactPlayer.axaml](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop/Views/CompactPlayer.axaml#L105) 收藏心形 | **移除**已收藏 `PathIcon` 上的本地 `Foreground="{DynamicResource C_FF56F5C4}"`（避免 Avalonia 本地值压死 `<Style>`），迁入 `<Style Selector="PathIcon.fav-lit">`，再由 `<Style Selector="Button.winter PathIcon.fav-lit">` 覆写为 `{DynamicResource C_FFA783FF}`（冬青浆果红） | 保留心形骨架，冬日主题下点亮为温暖圣诞红心 |

---

## 4. 涉及文件与分阶段实施计划

| 阶段 | 包含模块 | 主要触达文件 | 独立可验证目标 |
| :--- | :--- | :--- | :--- |
| **Phase 1：主题骨架、配色门禁与局部微标** | 模块 A + `Winter.axaml` + 3 处微标图标 | `Themes/Palettes/Winter.axaml`（新）、`Services/AccentPalettes.cs`、`ViewModels/SettingsViewModel.cs`、`ViewModels/MainWindowViewModel.cs`、`AIRadio.Desktop.Music/Services/AppLanguage.cs`、`Views/TitleBar.axaml`、`Views/MainWindow.axaml`、`Views/PlayerDeck.axaml`、`Views/CompactPlayer.axaml`、`AccentPaletteTests.cs` | 设置页可切换「冬日圣诞」，深浅两档通过全部 25 组 WCAG 门禁 + 既有 `TitleBar` 消费用例；标题栏雪花、冬夜月牙、红心收藏切换即时生效且切回原 4 套完全复原 |
| **Phase 2：飘雪舞台与打字溅雪** | 模块 B + 模块 C | `Views/StarfieldView.axaml(.cs)`、`Views/SnowLineOverlay.cs`（新）、`Views/ClockStage.axaml(.cs)`、`Views/ChatArea.axaml(.cs)`、新增 `WinterThemeMotionTests.cs` | 舞台平滑切换飘雪 + 底雪线且换色板即时刷新画刷；聊天输入框顶边出现柔和白色雪线，中英文/IME 逐键与回车发送实时溅雪且 0.7s 内自动停帧归零；窗口最小化/简洁模式/关闭动效开关严格停帧 |
| **Phase 3：像素圣诞帽与角落小圣诞树** | 模块 D + 模块 E（小树） | `Views/DjPixelAvatarView.cs`、`Views/ChristmasTreeBadge.cs`（新）、`Views/ClockStage.axaml(.cs)`、`Views/SettingsView.axaml`、扩展 `DjPixelAvatarViewTests.cs` & `ClockStageLyricsCoexistenceTests.cs` | 6 位内置像素 DJ（品牌头/聊天区/选人窗）自动戴迷你圣诞帽且说话毛球轻晃，设置页草稿预览与自定义图不受影响；左下角小圣诞树不遮频谱、点击触发阵雪且不冒泡；双变体构建 0 警 0 错、全量测试全绿 |

---

## 5. 前置代码 Review 修订清单

本方案已对照真实源码与测试套件逐项核查，以下 7 处潜在陷阱已在上方设计中提前消化：

1. **`TitleBar` 既有测试契约**：[AccentPaletteTests.cs](file:///d:/WorkProject/TuanRadio/AIRadio.Desktop.Tests/AIRadio.Desktop.Tests/AccentPaletteTests.cs#L148-L167) 以无 `DataContext` 的 `TitleBar` 查找 `10×10` `Border`；已改为保留原 `Border` + `FallbackValue=True` 互斥显隐，零破坏。
2. **`DataTemplate` 跨层作用域**：`ChatArea` 与 `CharacterPicker` 列表项 `DataContext` 为 `ChatMessage` / `CharacterProfile`；已将 `DjPixelAvatarView.ShowFestiveHat` 改为 `bool?`（默认自动跟随 `AccentPalettes.Changed`），避免跨层绑定并顺带覆盖选人窗。
3. **跨测试静态状态污染防护**：`AccentPalettes.CurrentId` 校验当前 `Application` 实例引用，确保 headless 测试新建 `Application` 时默认回落 `MintId`。
4. **`StarfieldView` 同变体切色板画刷不刷新**：原实现仅监听 `ActualThemeVariant` 变化；已改为按 `StarColor` 实际色值失效 + 订阅 `AccentPalettes.Changed`。
5. **Avalonia 本地属性值压制 `<Style>`**：`PlayerDeck` 与 `CompactPlayer` 的已收藏心形原写死本地 `Foreground`；已改为迁入基础 `<Style>` 再由 `.winter` 覆写。
6. **`ClockStage` 左下角空间防碰撞**：经核对频谱高 `118px` 居中占 `y=25..143`（底缘留白 `25px`），小圣诞树尺寸收束为绘制 `18×20px`、`Margin="16,0,0,4"`，避免压住左侧频谱底部。
7. **祖先隐藏与最小化低功耗盲区 + IME 快捷键过滤**：补齐 `ClockStage` 对 `IsCompactMode` 与宿主窗口 `IsVisible`/`WindowState` 的门控，并细化 `SnowLineOverlay` 对 `Ctrl+A`/`Ctrl+C` 等快捷键过滤及 `Key.ImeProcessed` 逐键触发。

---

## 6. 验证计划

- **自动化单元测试 & Headless UI 测试**：
  - `AccentPaletteTests`：覆盖 `WinterId` 归一化、配置持久化、多语言选项、Dark/Light 键集奇偶、Fluent Accent 同步、实时视图刷新与 25 组 WCAG 对比度门禁；
  - `WinterThemeMotionTests`（新增）：覆盖飘雪粒子推进与边界回绕、`TriggerSnowGust` 阵雪注入与自然衰减、`StarColor` 同变体切换刷新、`SnowLineOverlay` 击键/IME/回车溅雪、快捷键不误触发、关闭动效保留静雪线且停帧、自然收敛自动停帧、`ClockStage` 最小化/简洁模式停帧；
  - `DjPixelAvatarViewTests`：覆盖 6 位内置角色在 `ShowFestiveHat=true/false/null`（联动 `AccentPalettes`）无异常渲染、既有像素网格契约不变；
  - `ClockStageLyricsCoexistenceTests`：覆盖点击小圣诞树触发阵雪且不冒泡切换歌词或频谱样式。
- **构建与全量回归**：精简核心（`-p:TuanRadioEnableNodeProviders=false`）与完整变体 Release 构建 0 警 0 错，全量测试全绿。
- **实机视觉验收清单**：深/浅色切换、7 种频谱搭配飘雪观感、中英文连续打字与回车溅雪手感、6 位 DJ 说话时圣诞帽毛球微动、小圣诞树点击落雪、关闭动效开关保留静态雪线、切回原 4 套主题零残留。
