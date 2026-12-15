using System.Text.RegularExpressions;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Image = Avalonia.Controls.Image;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页签：免费开启 AI DJ 向导、12 家大模型多端点配置、网易云/酷狗原生扫码登录、
/// 音源顺序与启停、深浅色三态与 5 套主题、主播与音色、自定义主播编辑器、
/// 视觉性能、后台播放与省电、诊断日志、天气城市、收听画像与版本更新。
/// </summary>
public sealed partial class SettingsTabView : UserControl
{
    private readonly Border _freeCard;
    private readonly TextBlock _freeHeaderTitle;
    private readonly TextBlock _freeHeaderSummary;
    private readonly TextBlock _freeHeaderChevron;
    private readonly StackPanel _freeBody;
    private bool _freeExpanded;
    private readonly TextBox _freeKeyBox;
    private readonly TextBlock _freeStatusText;
    private readonly Button _freeGetKeyBtn;
    private readonly Button _freeVerifyBtn;

    private readonly Border _llmCard;
    private readonly WrapPanel _presetWrap;
    private readonly WrapPanel _endpointWrap;
    private readonly WrapPanel _modelWrap;
    private readonly TextBox _baseUrlBox;
    private readonly TextBox _modelBox;
    private readonly TextBox _apiKeyBox;
    private readonly TextBlock _llmStatusText;
    private readonly Button _llmTestSaveBtn;
    private readonly Button _fetchModelsBtn;
    private readonly Border _sttCard;
    private readonly TextBox _sttUrlBox;
    private readonly TextBox _sttModelBox;
    private readonly TextBox _sttKeyBox;
    private readonly TextBlock _sttStatusText;
    private readonly Button _sttSaveBtn;
    private readonly Button _sttZhipuBtn;
    private readonly Button _sttDisableBtn;

    private readonly Border _accountsCard;
    private readonly TextBlock _neteaseStatusText;
    private readonly TextBlock _neteaseQrHintText;
    private readonly Border _neteaseQrFrame;
    private readonly Image _neteaseQrImage;
    private readonly StackPanel _neteaseQrActions;
    private readonly Button _neteaseLoginBtn;
    private readonly Button _neteaseCookieToggleBtn;
    private readonly Button _neteaseLogoutBtn;
    private readonly StackPanel _neteaseCookiePanel;
    private readonly TextBox _neteaseCookieBox;
    private readonly Button _neteaseCookieSubmitBtn;
    private readonly TextBlock _kugouStatusText;
    private readonly Image _kugouQrImage;
    private readonly Button _kugouLoginBtn;
    private readonly Button _kugouLogoutBtn;

    private readonly Border _themeCard;
    private readonly TextBlock _themeModeCaption;
    private readonly Border _themeModeBar;
    private readonly TextBlock _accentCaption;
    private readonly Grid _accentGrid;
    private readonly TextBlock _tierCaption;
    private readonly Border _tierBar;
    private readonly ToggleSwitch _starfieldSwitch;
    private readonly ToggleSwitch _realSpectrumSwitch;
    private readonly ToggleSwitch _ttsSwitch;
    private readonly TextBlock _languageCaption;
    private readonly Border _languageBar;

    private readonly Border _logCard;
    private readonly TextBlock _logText;
    private readonly Button _shareLogBtn;

    private readonly Border _sourcesCard;
    private readonly StackPanel _sourcesList;
    private readonly TextBlock _sourcesStatusText;
    private readonly Button _diagnoseBtn;
    private readonly TextBlock _diagnoseText;
    private readonly Border _sourcePolicyBar;
    private readonly Border _profileCard;
    private readonly StackPanel _profileSections;
    private readonly TextBlock _profileStatusText;
    private readonly Button _regenerateProfileBtn;
    private readonly ToggleSwitch _tasteLearningSwitch;
    private readonly ToggleSwitch _chatLearningSwitch;
    private readonly Border _versionCard;
    private readonly TextBlock _versionText;
    private readonly TextBlock _updateStatusText;
    private readonly Button _checkUpdateBtn;
    private readonly Button _openUpdatePageBtn;

    private readonly UiLabels _labels = new();
    private readonly List<Button> _extraSecondaryButtons = [];
    private readonly List<Border> _dividers = [];
    private readonly List<TextBlock> _rowTitles = [];
    private readonly List<TextBlock> _rowSubtitles = [];
    private readonly List<SettingsGroup> _groups = [];
    private SettingsGroup _aiGroup = null!;
    private SettingsGroup _sourcesGroup = null!;
    private SettingsGroup _charactersGroup = null!;
    private SettingsGroup _appearanceGroup = null!;
    private SettingsGroup _contextGroup = null!;
    private SettingsGroup _systemGroup = null!;

    private AndroidRadioHost? _host;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");
    private bool _syncingSwitches;
    private string? _llmChipsSignature;
    private string? _appearanceControlsSignature;
    private string _selectedPresetId = LlmProviderCatalog.FreeCloudPresetId;
    private string _selectedEndpointId = LlmProviderCatalog.FreeCloudEndpointId;
    private string _selectedProtocol = "openai";
    private bool _awaitingFreeKeyClipboard;
    private string? _activeNeteaseQrUrl;
    private Bitmap? _neteaseQrBitmap;
    private Bitmap? _kugouQrBitmap;
    private CancellationTokenSource? _neteaseQrCts;
    private CancellationTokenSource? _kugouQrCts;
    private (string Endpoint, string Model)? _displayedSttSettings;

    private sealed class SettingsGroup
    {
        public required Border Card { get; init; }
        public required TextBlock Title { get; init; }
        public required TextBlock Summary { get; init; }
        public required TextBlock Chevron { get; init; }
        public required Control Body { get; init; }
        public bool Expanded { get; set; }
    }

    public SettingsTabView()
    {
        // 1. 免费开启 AI DJ 向导卡片（默认收起成清爽单行高亮条，点击展开三步引导）
        _freeHeaderTitle = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        _labels.Register(() => _freeHeaderTitle.Text = AppLanguage.T("✦ 免费开启 AI DJ", "✦ Set up AI DJ for free"));
        _freeHeaderSummary = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _freeHeaderChevron = new TextBlock
        {
            Text = "›",
            FontSize = 18,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0)
        };
        var freeHeaderGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { new StackPanel { Spacing = 2, Children = { _freeHeaderTitle, _freeHeaderSummary } }, _freeHeaderChevron }
        };
        Grid.SetColumn(_freeHeaderChevron, 1);

        var freeDesc = MakeNote(() => AppLanguage.T(
            "无需付费订阅，登录智谱开放平台创建「模型标准 API」Key（非 Coding Plan 套餐 Key），粘贴下方即可验证并加密保存。",
            "No paid subscription needed. Sign in to Zhipu Open Platform, create a Model Standard API key (not a Coding Plan key), paste it below, and it will be verified and stored encrypted."));
        _freeGetKeyBtn = MakeButton(() => AppLanguage.T("1. 前往智谱领取免费 Key", "1. Get a free key from Zhipu"), OnOpenFreeKeyPage);
        _freeKeyBox = new TextBox { PasswordChar = '•' };
        _freeVerifyBtn = MakeButton(() => AppLanguage.T("3. 验证并免费开启", "3. Verify and enable for free"), () => _ = OnVerifyFreeKeyAsync());
        _freeStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _freeBody = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(14, 0, 14, 14),
            IsVisible = false,
            Children = { freeDesc, _freeGetKeyBtn, _freeKeyBox, _freeVerifyBtn, _freeStatusText }
        };
        var freeHeaderBtn = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(16, 13),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = freeHeaderGrid
        };
        freeHeaderBtn.Click += (_, _) => SetFreeAiExpanded(!_freeExpanded);
        _freeCard = new Border
        {
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { freeHeaderBtn, _freeBody } }
        };

        // 2. 多服务商多端点大模型配置
        var llmHeader = MakeSectionTitle(() => AppLanguage.T("大模型服务配置（12 家预设 / 自定义）", "AI model service (12 presets / custom)"));
        _presetWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        _endpointWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        _modelWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        _baseUrlBox = new TextBox();
        _modelBox = new TextBox();
        _apiKeyBox = new TextBox { PasswordChar = '•' };
        // 拉到的清单只对当时那个服务地址有效
        _fetchModelsBtn = MakeButton(() => AppLanguage.T("拉取模型列表", "Fetch model list"), () => _ = FetchLlmModelsAsync());
        _baseUrlBox.TextChanged += (_, _) => DropFetchedModels();
        var modelTools = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_fetchModelsBtn, 1);
        modelTools.Children.Add(MakeNote(() => AppLanguage.T(
            "模型：点下面的型号，或先拉取清单。也可以直接手填", "Model: tap one below, or fetch the list first. Typing one also works")));
        modelTools.Children.Add(_fetchModelsBtn);
        _llmTestSaveBtn = MakeButton(() => AppLanguage.T("测试连接并保存", "Test connection and save"), () => _ = OnSaveLlmAsync(testFirst: true));
        var llmSaveOnlyBtn = MakeButton(() => AppLanguage.T("直接保存配置", "Save without testing"), () => _ = OnSaveLlmAsync(testFirst: false));
        _extraSecondaryButtons.Add(llmSaveOnlyBtn);
        _llmStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var llmBtnRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 8,
            Children = { _llmTestSaveBtn, llmSaveOnlyBtn }
        };
        Grid.SetColumn(_llmTestSaveBtn, 0);
        Grid.SetColumn(llmSaveOnlyBtn, 1);

        _llmCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children = { llmHeader, _presetWrap, _endpointWrap, modelTools, _modelWrap, _baseUrlBox, _modelBox, _apiKeyBox, llmBtnRow, _llmStatusText }
        });

        var sttDescription = MakeNote(() => AppLanguage.T(
            "启用后，按住说话的录音将上传到所选转写服务，单次最多 30 秒。语音转写的权限与费用由服务商单独计算。",
            "When enabled, hold-to-talk recordings are uploaded to the transcription service you choose, up to 30 seconds each. Permission and billing for transcription are handled separately by the provider."));
        _sttUrlBox = new TextBox();
        _sttModelBox = new TextBox();
        _sttKeyBox = new TextBox { PasswordChar = '•' };
        _sttStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _sttSaveBtn = MakeButton(() => AppLanguage.T("保存并启用", "Save and enable"), () => _ = SaveSttSettingsAsync(useZhipu: false));
        _sttZhipuBtn = MakeButton(() => AppLanguage.T("使用当前智谱标准 API Key", "Use the current Zhipu standard API key"), () => _ = SaveSttSettingsAsync(useZhipu: true));
        _sttDisableBtn = MakeButton(() => AppLanguage.T("关闭转写", "Turn off transcription"), () =>
        {
            _host?.DisableVoiceTranscription();
            _sttStatusText.Text = AppLanguage.T("已关闭语音转写。", "Voice transcription is off.");
            Refresh();
        });
        _sttCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("语音转写", "Voice transcription")), sttDescription, _sttZhipuBtn, _sttUrlBox, _sttModelBox, _sttKeyBox,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { _sttSaveBtn, _sttDisableBtn } },
                _sttStatusText
            }
        });

        // 3. 音源账号管理（网易云 + 酷狗原生扫码）
        var accountsHeader = MakeSectionTitle(() => AppLanguage.T("音源账号管理（纯原生直连，无需代理）", "Music source accounts (native direct connection, no proxy needed)"));
        // 账号状态行的初值：挂载后由 RefreshAccountStatusAsync 按实际登录状态改写
        _neteaseStatusText = new TextBlock
        {
            Text = AppLanguage.T("网易云音乐：未登录（匿名可搜歌）", "NetEase Cloud Music: not signed in (anonymous search works)"),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        _neteaseLoginBtn = MakeButton(() => AppLanguage.T("网易云扫码登录", "Sign in to NetEase with QR code"), () => _ = StartNeteaseQrLoginAsync());
        _neteaseLogoutBtn = MakeButton(() => AppLanguage.T("退出网易云", "Sign out of NetEase"), () => _ = LogoutNeteaseAsync());
        _neteaseCookieBox = new TextBox { PasswordChar = '•' };
        _neteaseCookieSubmitBtn = MakeButton(() => AppLanguage.T("验证并保存 Cookie", "Verify and save cookie"), () => _ = SaveNeteaseCookieAsync());
        _extraSecondaryButtons.Add(_neteaseCookieSubmitBtn);
        _neteaseCookiePanel = new StackPanel
        {
            Spacing = 6,
            IsVisible = false,
            Children =
            {
                MakeNote(() => AppLanguage.T(
                    "若扫码提示「设备环境异常」（常见于代理或海外网络），可在浏览器登录 music.163.com 后复制 MUSIC_U 值或完整 Cookie 粘贴到此处验证登录。",
                    "If QR sign-in is blocked by NetEase risk checks (common on VPN/overseas networks), sign in at music.163.com in a browser and paste the MUSIC_U value or full cookie here.")),
                _neteaseCookieBox,
                _neteaseCookieSubmitBtn
            }
        };
        _neteaseCookieToggleBtn = MakeButton(() => AppLanguage.T("Cookie 登录", "Sign in with cookie"), () =>
        {
            _neteaseCookiePanel.IsVisible = !_neteaseCookiePanel.IsVisible;
        });
        _extraSecondaryButtons.Add(_neteaseCookieToggleBtn);
        _neteaseQrHintText = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _neteaseQrImage = new Image { Width = 176, Height = 176 };
        _neteaseQrFrame = new Border
        {
            IsVisible = false,
            Background = Brushes.White,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _neteaseQrImage
        };
        var copyNeteaseUrlBtn = MakeButton(() => AppLanguage.T("复制登录链接", "Copy sign-in link"), () =>
        {
            if (_host != null && !string.IsNullOrEmpty(_activeNeteaseQrUrl))
            {
                _host.TryCopyClipboard("NetEase Login URL", _activeNeteaseQrUrl);
                _neteaseQrHintText.Text = AppLanguage.T(
                    "已复制登录链接，可发给另一设备或用网易云 App 扫码确认。",
                    "Sign-in link copied. Send it to another device or confirm with the NetEase app.");
            }
        });
        var openNeteaseUrlBtn = MakeButton(() => AppLanguage.T("在浏览器打开", "Open in browser"), () =>
        {
            if (_host != null && !string.IsNullOrEmpty(_activeNeteaseQrUrl))
                _host.ExternalLauncher.TryOpenUrl(_activeNeteaseQrUrl);
        });
        _extraSecondaryButtons.Add(copyNeteaseUrlBtn);
        _extraSecondaryButtons.Add(openNeteaseUrlBtn);
        _neteaseQrActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            IsVisible = false,
            Children = { copyNeteaseUrlBtn, openNeteaseUrlBtn }
        };
        var neteaseRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6, Children = { _neteaseLoginBtn, _neteaseCookieToggleBtn, _neteaseLogoutBtn } };

        _kugouStatusText = new TextBlock
        {
            Text = AppLanguage.T("酷狗音乐：未登录", "Kugou Music: not signed in"),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        _kugouLoginBtn = MakeButton(() => AppLanguage.T("酷狗扫码登录", "Sign in to Kugou with QR code"), () => _ = StartKugouQrLoginAsync());
        _kugouLogoutBtn = MakeButton(() => AppLanguage.T("退出酷狗", "Sign out of Kugou"), () => _ = LogoutKugouAsync());
        _kugouQrImage = new Image { Width = 176, Height = 176, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center };
        var kugouRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6, Children = { _kugouLoginBtn, _kugouLogoutBtn } };

        _accountsCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                accountsHeader,
                _neteaseStatusText,
                neteaseRow,
                _neteaseCookiePanel,
                _neteaseQrFrame,
                _neteaseQrHintText,
                _neteaseQrActions,
                _kugouStatusText,
                kugouRow,
                _kugouQrImage
            }
        });

        // 4. 音源顺序与启停。行与策略芯片在 RefreshMusicSources 里按当前设置重建
        _sourcesList = new StackPanel { Spacing = 6 };
        _sourcesStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        // 诊断的结果是当时取的词，换语言后保留，再点一次才换
        _diagnoseBtn = MakeButton(DiagnoseButtonText, () => _ = ToggleDiagnoseAsync());
        _diagnoseText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _sourcePolicyBar = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(3) };
        _sourcesCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("音源顺序与启停", "Music sources")),
                MakeNote(() => AppLanguage.T(
                    "按住每行左侧 ☰ 上下拖动即可调整优先级；关闭开关后不再搜索该音源，至少保留一个。",
                    "Drag the ☰ handle on the left to reorder priority. Turning a source off stops new searches from it. Keep at least one source on.")),
                _sourcesList,
                _sourcesStatusText,
                MakeNote(() => AppLanguage.T(
                    "逐个音源搜一次，看哪个连不上。要等几秒到几十秒，会走一点流量。",
                    "Searches once per source to see which ones are unreachable. Takes a few seconds to a minute and uses a little data.")),
                _diagnoseBtn,
                _diagnoseText,
                MakeNote(() => AppLanguage.T("换源回退策略", "Fallback strategy")),
                _sourcePolicyBar,
                BuildCredentialEditor()
            }
        });

        // 5. 外观、视觉性能与播报（分段控制器 + 圆形色板 + 标准开关行，告别按钮墙）
        _themeModeCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium };
        _labels.Register(() => _themeModeCaption.Text = AppLanguage.T("深浅色模式", "Appearance"));
        _themeModeBar = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(3) };

        _accentCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, Margin = new Thickness(0, 4, 0, 0) };
        _labels.Register(() => _accentCaption.Text = AppLanguage.T("主题配色", "Accent color"));
        _accentGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*"), ColumnSpacing = 4 };

        _tierCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, Margin = new Thickness(0, 4, 0, 0) };
        _labels.Register(() => _tierCaption.Text = AppLanguage.T("舞台刷新率", "Stage refresh rate"));
        _tierBar = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(3) };

        _languageCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, Margin = new Thickness(0, 4, 0, 0) };
        _labels.Register(() => _languageCaption.Text = AppLanguage.T("界面与 DJ 语言", "UI & DJ language"));
        _languageBar = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(3) };

        var starfieldRow = MakeSwitchRow(
            () => AppLanguage.T("星空粒子背景", "Starfield backdrop"),
            () => AppLanguage.T("随节拍流动的微光粒子", "Beat-reactive star particles"),
            enabled => { if (_host is { } h) _ = h.UpdateAppearanceAsync(starfieldEnabled: enabled); },
            out _starfieldSwitch);
        var realSpectrumRow = MakeSwitchRow(
            () => AppLanguage.T("真实音频频谱", "Live PCM spectrum"),
            () => AppLanguage.T("实时解析播放器音频流", "Analyzed from live decoded audio"),
            enabled => { if (_host is { } h) _ = h.SetRealSpectrumEnabledAsync(enabled); },
            out _realSpectrumSwitch);
        var ttsRow = MakeSwitchRow(
            () => AppLanguage.T("AI DJ 语音播报", "AI DJ voice announcements"),
            () => AppLanguage.T("开台与换歌时语音串场", "Spoken interludes between songs"),
            enabled => { if (_host is { } h) _ = h.SetTtsEnabledAsync(enabled); },
            out _ttsSwitch);

        _themeCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _themeModeCaption, _themeModeBar,
                _accentCaption, _accentGrid,
                _tierCaption, _tierBar,
                _languageCaption, _languageBar,
                MakeDivider(),
                starfieldRow,
                MakeDivider(),
                realSpectrumRow,
                MakeDivider(),
                ttsRow
            }
        });

        // 6. 运行日志
        var logHeader = MakeSectionTitle(() => AppLanguage.T("运行诊断日志", "Diagnostics log"));
        logHeader.VerticalAlignment = VerticalAlignment.Center;
        // 这里只显示最近十几行；完整的日志已落盘，可以分享出去
        _shareLogBtn = MakeButton(
            () => AppLanguage.T("分享诊断日志", "Share diagnostics log"),
            () => _host?.ShareDiagnosticsLog());
        var logHeaderRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { logHeader, _shareLogBtn }
        };
        Grid.SetColumn(_shareLogBtn, 1);
        _logText = new TextBlock
        {
            FontSize = 11,
            FontFamily = FontFamily.Parse("monospace"),
            TextWrapping = TextWrapping.Wrap
        };
        _logCard = WrapCard(new StackPanel { Spacing = 6, Children = { logHeaderRow, _logText } });

        // 7. 收听画像。各段在 RefreshProfile 里按画像现状重建
        _regenerateProfileBtn = MakeButton(() => AppLanguage.Get("S_ProfileRegenerateDigest"), () => _ = RegenerateProfileDigestAsync());
        var profileHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { MakeSectionTitle(() => AppLanguage.Get("S_ProfileCardTitle")), _regenerateProfileBtn } };
        Grid.SetColumn(_regenerateProfileBtn, 1);
        _profileSections = new StackPanel { Spacing = 6 };
        _profileStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var tasteLearningRow = MakeSwitchRow(
            () => AppLanguage.T("学习我的听歌口味", "Learn my music taste"),
            () => AppLanguage.T("本地记录偏好用于 DJ 推荐", "Saved locally for DJ recommendations"),
            enabled => { if (_host is { } h) _ = h.SetListeningProfileEnabledAsync(enabled); },
            out _tasteLearningSwitch);
        var chatLearningRow = MakeSwitchRow(
            () => AppLanguage.T("从聊天归纳性格印象", "Learn from chats"),
            () => AppLanguage.T("暂存最多 20 条片段交由 AI 归纳", "Uses up to 20 chat excerpts locally"),
            enabled => { if (_host is { } h) _ = h.SetChatLearningAsync(enabled); },
            out _chatLearningSwitch);
        _profileCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                profileHeader, _profileSections, _profileStatusText,
                MakeDivider(),
                tasteLearningRow,
                MakeDivider(),
                chatLearningRow,
                MakeNote(() => AppLanguage.T(
                    "关闭聊天归纳会清除画像中的聊天片段与印象，保留听歌偏好。",
                    "Turning chat learning off clears chat excerpts and personality impressions while keeping your music preferences."))
            }
        });

        // 8. 天气城市，放在收听画像前面：都是 DJ 了解听众的背景
        _weatherCard = BuildWeatherCard();

        // 9. 版本与更新
        _versionText = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _updateStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _checkUpdateBtn = MakeButton(() => AppLanguage.T("检查更新", "Check for updates"), () => _ = CheckForUpdateNowAsync());
        _openUpdatePageBtn = MakeButton(() => AppLanguage.T("去下载", "Get it"), () => _host?.OpenUpdatePage());
        var versionRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, Children = { _versionText, _checkUpdateBtn, _openUpdatePageBtn } };
        Grid.SetColumn(_checkUpdateBtn, 1);
        Grid.SetColumn(_openUpdatePageBtn, 2);
        _versionCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children = { MakeSectionTitle(() => AppLanguage.T("版本与更新", "Version and updates")), versionRow, _updateStatusText }
        });

        // 主播与音色，以及自定义主播编辑器（编辑器平时收着）；后台播放与省电
        (_characterCard, _characterEditorCard) = BuildCharacterCards();
        _playbackCard = BuildPlaybackCard();

        // 按 6 组折叠液态玻璃卡片归类，默认全部收起，只展示清爽标题与当前状态摘要
        _aiGroup = MakeCollapsibleGroup(
            () => AppLanguage.T("✦ AI 模型与语音转写", "✦ AI Model & Transcription"),
            _llmCard, _sttCard);
        _sourcesGroup = MakeCollapsibleGroup(
            () => AppLanguage.T("♪ 音源账号与排序", "♪ Music Sources & Accounts"),
            _accountsCard, _sourcesCard);
        _charactersGroup = MakeCollapsibleGroup(
            () => AppLanguage.T("🎙 主播与音色", "🎙 Hosts & Voices"),
            _characterCard, _characterEditorCard);
        _appearanceGroup = MakeCollapsibleGroup(
            () => AppLanguage.T("◐ 外观、语言与视觉", "◐ Appearance, Language & Visuals"),
            _themeCard);
        _contextGroup = MakeCollapsibleGroup(
            () => AppLanguage.T("☁ 天气与收听画像", "☁ Weather & Listening Profile"),
            _weatherCard, _profileCard);
        _systemGroup = MakeCollapsibleGroup(
            () => AppLanguage.T("⚙ 后台播放、日志与更新", "⚙ Background Playback, Logs & Updates"),
            _playbackCard, _logCard, _versionCard);

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(14, 10, 14, 24),
                Spacing = 10,
                Children =
                {
                    _freeCard,
                    _aiGroup.Card,
                    _sourcesGroup.Card,
                    _charactersGroup.Card,
                    _appearanceGroup.Card,
                    _contextGroup.Card,
                    _systemGroup.Card
                }
            }
        };
        ApplyLanguage();
    }

    public void Attach(AndroidRadioHost host)
    {
        if (_host != null)
            _host.WindowResumed -= OnWindowResumed;
        _host = host;
        _host.WindowResumed += OnWindowResumed;
        ResetCredentialEditor();
        SyncFormFromSettings(host);
        Refresh();
        _ = RefreshAccountStatusAsync();
    }

    public void Detach()
    {
        if (_host != null)
            _host.WindowResumed -= OnWindowResumed;
        _host = null;
        // 诊断还在跑的话收掉，别让它对着已经离开的页面写结果
        _diagnosisCts?.Cancel();
        ResetCredentialEditor();
    }

    public void ExpandFreeAiSetup()
    {
        SetFreeAiExpanded(true);
    }

    private void SetFreeAiExpanded(bool expanded)
    {
        _freeExpanded = expanded;
        _freeBody.IsVisible = expanded;
        _freeHeaderChevron.Text = expanded ? "⌄" : "›";
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _freeCard.Background = palette.BrushWarningTint;
        _freeCard.BorderBrush = palette.BrushAccentBorder;
        _freeCard.CornerRadius = new CornerRadius(22);
        _freeCard.BoxShadow = palette.GlassShadow;
        _freeHeaderTitle.Foreground = palette.BrushTextPrimary;
        _freeHeaderSummary.Foreground = palette.BrushTextSecondary;
        _freeHeaderChevron.Foreground = palette.BrushTextMuted;

        foreach (var group in _groups)
        {
            group.Card.Background = palette.BrushGlassCard;
            group.Card.BorderBrush = palette.BrushGlassBorder;
            group.Card.BoxShadow = palette.GlassShadow;
            group.Title.Foreground = palette.BrushTextPrimary;
            group.Summary.Foreground = palette.BrushTextMuted;
            group.Chevron.Foreground = palette.BrushTextMuted;
        }

        foreach (var card in new[] { _llmCard, _sttCard, _accountsCard, _themeCard, _characterCard, _characterEditorCard, _playbackCard, _logCard, _sourcesCard, _weatherCard, _profileCard, _versionCard })
        {
            card.Background = palette.BrushGlassSubtle;
            card.BorderBrush = palette.BrushGlassBorder;
            card.CornerRadius = new CornerRadius(16);
        }
        foreach (var divider in _dividers)
            divider.Background = palette.BrushDivider;
        foreach (var title in _rowTitles)
            title.Foreground = palette.BrushTextPrimary;
        foreach (var subtitle in _rowSubtitles)
            subtitle.Foreground = palette.BrushTextMuted;

        ApplyCharacterTheme(palette);
        ApplyPlaybackTheme(palette);

        StylePrimary(_freeVerifyBtn, palette);
        StylePrimary(_llmTestSaveBtn, palette);
        StyleSecondary(_fetchModelsBtn, palette);
        StyleSecondary(_diagnoseBtn, palette);
        _diagnoseText.Foreground = palette.BrushTextPrimary;
        StylePrimary(_sttSaveBtn, palette);
        StylePrimary(_credentialSave, palette);
        StyleSecondary(_credentialClear, palette);
        _credentialStatus.Foreground = palette.BrushAccent;
        RefreshCredentialEditor();
        StyleSecondary(_sttZhipuBtn, palette);
        StyleSecondary(_sttDisableBtn, palette);
        StyleSecondary(_freeGetKeyBtn, palette);
        StyleSecondary(_neteaseLoginBtn, palette);
        StyleSecondary(_neteaseLogoutBtn, palette);
        StyleSecondary(_kugouLoginBtn, palette);
        StyleSecondary(_kugouLogoutBtn, palette);
        StyleSecondary(_shareLogBtn, palette);
        StyleSecondary(_weatherAutoBtn, palette);
        StyleSecondary(_regenerateProfileBtn, palette);
        StyleSecondary(_checkUpdateBtn, palette);
        StyleSecondary(_openUpdatePageBtn, palette);
        foreach (var extra in _extraSecondaryButtons)
            StyleSecondary(extra, palette);

        _freeStatusText.Foreground = palette.BrushAccent;
        _llmStatusText.Foreground = palette.BrushAccent;
        _sttStatusText.Foreground = palette.BrushAccent;
        _sourcesStatusText.Foreground = palette.BrushAccent;
        _profileStatusText.Foreground = palette.BrushAccent;
        _updateStatusText.Foreground = palette.BrushAccent;
        _versionText.Foreground = palette.BrushTextPrimary;
        // 音源行与画像各段是按建出来时的颜色画的，换主题后重建
        _sourcesSignature = _profileSignature = _llmChipsSignature = _appearanceControlsSignature = null;
        _neteaseStatusText.Foreground = palette.BrushTextPrimary;
        _neteaseQrHintText.Foreground = palette.BrushTextSecondary;
        _kugouStatusText.Foreground = palette.BrushTextPrimary;
        _languageCaption.Foreground = palette.BrushTextSecondary;
        _themeModeCaption.Foreground = palette.BrushTextSecondary;
        _accentCaption.Foreground = palette.BrushTextSecondary;
        _tierCaption.Foreground = palette.BrushTextSecondary;
        _weatherPlaceText.Foreground = palette.BrushTextPrimary;
        _weatherStatusText.Foreground = palette.BrushTextMuted;
        _logText.Foreground = palette.BrushTextMuted;

        RebuildPresetAndAccentChips();
    }

    // 静态文案按当前语言重跑；水印与账号状态行在别处赋值，这里一并重取
    internal void ApplyLanguage()
    {
        _labels.Apply();
        RefreshCredentialEditor();
        ApplyCharacterLanguage();
        _freeKeyBox.Watermark = AppLanguage.T(
            "2. 粘贴智谱 API Key（返回应用自动检测剪贴板）",
            "2. Paste your Zhipu API key (detected from the clipboard when you return)");
        _baseUrlBox.Watermark = AppLanguage.T(
            "API Base URL（如 https://api.openai.com/v1）", "API base URL (e.g. https://api.openai.com/v1)");
        _modelBox.Watermark = AppLanguage.T("模型名称", "Model name");
        _apiKeyBox.Watermark = AppLanguage.T("API Key（加密存入 Android Keystore）", "API key (stored encrypted in Android Keystore)");
        _sttUrlBox.Watermark = AppLanguage.T("OpenAI 兼容 HTTPS 转写地址", "OpenAI-compatible HTTPS transcription endpoint");
        _sttModelBox.Watermark = AppLanguage.T("转写模型", "Transcription model");
        _weatherSearchBox.Watermark = AppLanguage.T("输入城市名", "Enter a city name");
        _neteaseCookieBox.Watermark = AppLanguage.T("粘贴 MUSIC_U 值或完整 Cookie", "Paste MUSIC_U value or full cookie");
        // 音源行、画像各段与版本行里的字是建的时候取的词，换语言后重建
        _sourcesSignature = _profileSignature = _llmChipsSignature = _appearanceControlsSignature = null;
        Refresh();
        _ = RefreshAccountStatusAsync();
    }

    public void Refresh()
    {
        if (_host is not { } host)
            return;

        var s = host.SettingsStore.Current;
        _freeHeaderSummary.Text = host.IsAiConfigured
            ? AppLanguage.T("已配置 AI 服务 · 点击可重新领取智谱免费 Key", "AI configured · tap to switch to a free Zhipu key")
            : AppLanguage.T("智谱 GLM 标准 API · 免费额度一键验证", "Zhipu GLM standard API · quick free setup");

        _syncingSwitches = true;
        try
        {
            _starfieldSwitch.IsChecked = s.StarfieldEnabled;
            _realSpectrumSwitch.IsChecked = s.RealSpectrumEnabled;
            _ttsSwitch.IsChecked = s.TtsEnabled;
            _tasteLearningSwitch.IsChecked = host.ListeningProfile.Enabled;
            _chatLearningSwitch.IsChecked = host.ListeningProfile.ChatLearningEnabled;
        }
        finally
        {
            _syncingSwitches = false;
        }

        var sttSettings = host.VoiceTranscriptionSettings;
        _sttDisableBtn.IsVisible = sttSettings is not null;
        // 水印每次重设：切换界面语言后它不会随设置变化而重新赋值
        _sttKeyBox.Watermark = sttSettings is null
            ? AppLanguage.T("转写 API Key", "Transcription API key")
            : AppLanguage.T("同一接口留空可沿用已保存的 Key", "Leave blank to keep the saved key for this endpoint");
        if (sttSettings != _displayedSttSettings)
        {
            _displayedSttSettings = sttSettings;
            _sttUrlBox.Text = sttSettings?.Endpoint;
            _sttModelBox.Text = sttSettings?.Model;
            _sttKeyBox.Text = string.Empty;
        }

        _neteaseLogoutBtn.IsVisible = !string.IsNullOrEmpty(host.Accounts.NeteaseCookie);
        _kugouLogoutBtn.IsVisible = !string.IsNullOrEmpty(host.Accounts.KugouCookie);

        var logs = host.GetEventLogSnapshot();
        _logText.Text = string.Join(Environment.NewLine, logs.Reverse().Take(12));
        _versionText.Text = AppLanguage.T($"当前版本 {host.AppVersion}", $"Version {host.AppVersion}");
        _updateStatusText.Text = host.UpdateStatusText;
        _openUpdatePageBtn.IsVisible = host.PendingUpdate is not null;
        _weatherPlaceText.Text = host.WeatherPlaceText;
        _weatherAutoBtn.IsVisible = s.WeatherCity is not null;
        RefreshMusicSources(host);
        RefreshProfile(host);
        RefreshCharacters(host);
        RefreshPlayback(host);
        RefreshGroupSummaries(host);
        RebuildPresetAndAccentChips();
    }

    private void RefreshGroupSummaries(AndroidRadioHost host)
    {
        var s = host.SettingsStore.Current;
        var preset = LlmProviderCatalog.FindPreset(s.LlmPresetId);
        var modelLabel = string.IsNullOrWhiteSpace(s.LlmModel)
            ? AppLanguage.T("未配置模型", "Not configured")
            : $"{preset?.DisplayName ?? s.LlmPresetId} · {s.LlmModel}";
        var sttLabel = host.VoiceTranscriptionSettings is not null
            ? AppLanguage.T("转写已开", "STT on")
            : AppLanguage.T("转写已关", "STT off");
        _aiGroup.Summary.Text = $"{modelLabel} · {sttLabel}";

        var enabledSources = host.GetMusicSources().Count(item => item.Enabled);
        var accounts = new List<string>();
        if (!string.IsNullOrEmpty(host.Accounts.NeteaseCookie))
            accounts.Add(AppLanguage.T("网易云已登录", "NetEase signed in"));
        if (!string.IsNullOrEmpty(host.Accounts.KugouCookie))
            accounts.Add(AppLanguage.T("酷狗已登录", "Kugou signed in"));
        var accountSummary = accounts.Count > 0 ? string.Join(" / ", accounts) : AppLanguage.T("未登录账号", "No account signed in");
        _sourcesGroup.Summary.Text = AppLanguage.T(
            $"{accountSummary} · {enabledSources} 个音源开启",
            $"{accountSummary} · {enabledSources} sources on");

        var fxLabel = s.RadioSoundFxEnabled ? AppLanguage.T("调频音效开", "FX on") : AppLanguage.T("调频音效关", "FX off");
        _charactersGroup.Summary.Text = $"{host.Dj.DjName} · {fxLabel}";

        var themeMode = host.ThemeMode switch
        {
            AndroidThemeModes.System => AppLanguage.T("跟随系统", "System"),
            AndroidThemeModes.Light => AppLanguage.T("浅色", "Light"),
            _ => AppLanguage.T("深色", "Dark")
        };
        var accentPreset = AndroidThemePalette.AccentPresets.FirstOrDefault(p => p.Key == s.AccentPalette);
        var accentName = string.IsNullOrEmpty(accentPreset.Key)
            ? _palette.DisplayName
            : AppLanguage.T(accentPreset.NameZh, accentPreset.NameEn);
        var tierLabel = s.VisualPerformanceTier switch
        {
            0 => AppLanguage.T("高刷 120Hz", "120Hz"),
            1 => "60Hz",
            2 => "30Hz",
            _ => AppLanguage.T("静态", "Static")
        };
        _appearanceGroup.Summary.Text = $"{themeMode} · {accentName} · {tierLabel}";

        var tasteLabel = host.ListeningProfile.Enabled ? AppLanguage.T("口味学习开", "Taste learning on") : AppLanguage.T("口味学习关", "Taste learning off");
        _contextGroup.Summary.Text = $"{host.WeatherPlaceText} · {tasteLabel}";

        var powerLabel = host.ShowBackgroundPlaybackBanner
            ? AppLanguage.T("建议放开省电限制", "Battery restriction detected")
            : AppLanguage.T("后台权限正常", "Background ready");
        _systemGroup.Summary.Text = $"{powerLabel} · v{host.AppVersion}";
    }

    private async Task SaveSttSettingsAsync(bool useZhipu)
    {
        if (_host is not { } host)
            return;

        _sttSaveBtn.IsEnabled = _sttZhipuBtn.IsEnabled = _sttDisableBtn.IsEnabled = false;
        try
        {
            var (success, message) = useZhipu
                ? await host.EnableZhipuVoiceTranscriptionAsync()
                : await host.SaveVoiceTranscriptionAsync(
                    _sttUrlBox.Text ?? string.Empty, _sttModelBox.Text ?? string.Empty, _sttKeyBox.Text ?? string.Empty);
            if (success)
                _sttKeyBox.Text = string.Empty;
            _sttStatusText.Text = message;
            Refresh();
        }
        finally
        {
            _sttSaveBtn.IsEnabled = _sttZhipuBtn.IsEnabled = _sttDisableBtn.IsEnabled = true;
        }
    }

    private void SyncFormFromSettings(AndroidRadioHost host)
    {
        var s = host.SettingsStore.Current;
        _selectedPresetId = s.LlmPresetId;
        _selectedEndpointId = s.LlmEndpointId;
        _selectedProtocol = s.LlmProtocol;
        _baseUrlBox.Text = s.LlmBaseUrl;
        _modelBox.Text = s.LlmModel;
        _ = LoadApiKeyIntoFormAsync(host, _selectedPresetId, _selectedEndpointId);
    }

    private async Task LoadApiKeyIntoFormAsync(AndroidRadioHost host, string presetId, string endpointId)
    {
        var preset = LlmProviderCatalog.FindPreset(presetId);
        var endpoint = preset != null ? LlmProviderCatalog.FindEndpoint(preset, endpointId) : null;
        var saved = await host.LoadSavedLlmApiKeyAsync(presetId, endpoint?.CredentialDomain ?? string.Empty);
        Dispatcher.UIThread.Post(() => _apiKeyBox.Text = saved ?? string.Empty);
    }

    private void RebuildPresetAndAccentChips()
    {
        var typedModel = _modelBox.Text?.Trim() ?? string.Empty;
        var fetchedSig = _fetchedModels is null ? string.Empty : string.Join(",", _fetchedModels.Take(MaxFetchedModelChips));
        var llmSig = string.Join('\u0001',
            _selectedPresetId, _selectedEndpointId, typedModel, fetchedSig,
            AppLanguage.Current, _palette.Key, _palette.IsDark.ToString());
        if (llmSig != _llmChipsSignature)
        {
            _llmChipsSignature = llmSig;
            _presetWrap.Children.Clear();
            foreach (var preset in LlmProviderCatalog.All)
            {
                var captured = preset;
                var isSelected = string.Equals(captured.Id, _selectedPresetId, StringComparison.OrdinalIgnoreCase);
                var label = captured.HasFreeModel
                    ? AppLanguage.T($"{captured.DisplayName} · 免费", $"{captured.DisplayName} · Free")
                    : captured.DisplayName;
                var btn = MakeChip(label, isSelected, () => SelectPreset(captured));
                _presetWrap.Children.Add(btn);
            }

            _endpointWrap.Children.Clear();
            _modelWrap.Children.Clear();
            var activePreset = LlmProviderCatalog.FindPreset(_selectedPresetId);
            if (activePreset != null)
            {
                foreach (var ep in activePreset.Endpoints)
                {
                    var capturedEp = ep;
                    var isSelected = string.Equals(capturedEp.Id, _selectedEndpointId, StringComparison.OrdinalIgnoreCase);
                    _endpointWrap.Children.Add(MakeChip(capturedEp.DisplayName, isSelected, () => SelectEndpoint(activePreset, capturedEp)));
                }

                var activeEndpoint = LlmProviderCatalog.FindEndpoint(activePreset, _selectedEndpointId) ?? activePreset.Endpoints.FirstOrDefault();
                if (activeEndpoint != null)
                {
                    // 拉取过清单就用清单（手填的模型不在清单里也放在最前），否则用预设的推荐型号
                    IReadOnlyList<string> models = _fetchedModels is { } fetched && typedModel.Length > 0 && !fetched.Contains(typedModel, StringComparer.OrdinalIgnoreCase)
                        ? [typedModel, .. fetched]
                        : _fetchedModels ?? activeEndpoint.Models;
                    foreach (var model in models.Take(_fetchedModels is null ? 6 : MaxFetchedModelChips))
                    {
                        var capturedModel = model;
                        var isFree = activeEndpoint.IsFreeModel(capturedModel);
                        var isSelected = string.Equals(typedModel, capturedModel, StringComparison.OrdinalIgnoreCase);
                        _modelWrap.Children.Add(MakeChip(
                            isFree ? AppLanguage.T($"{capturedModel} · 免费", $"{capturedModel} · Free") : capturedModel,
                            isSelected, () =>
                        {
                            _modelBox.Text = capturedModel;
                            RebuildPresetAndAccentChips();
                        }));
                    }
                }
            }
        }

        var activeAccent = _host?.SettingsStore.Current.AccentPalette ?? "blue";
        var activeThemeMode = _host?.ThemeMode ?? AndroidThemeModes.Dark;
        var activeTier = _host?.SettingsStore.Current.VisualPerformanceTier ?? 0;
        var activeLanguageMode = LanguageModes.Normalize(_host?.SettingsStore.Current.LanguageMode);
        var appearanceSig = string.Join('\u0001',
            activeAccent, activeThemeMode, activeTier.ToString(), activeLanguageMode,
            AppLanguage.Current, _palette.Key, _palette.IsDark.ToString());
        if (appearanceSig == _appearanceControlsSignature)
            return;
        _appearanceControlsSignature = appearanceSig;

        // 圆形渐变色板选择器（替代 5 个椭圆文字按钮）
        _accentGrid.Children.Clear();
        for (var i = 0; i < AndroidThemePalette.AccentPresets.Count; i++)
        {
            var (key, name, nameEn) = AndroidThemePalette.AccentPresets[i];
            var capturedKey = key;
            var selected = string.Equals(capturedKey, activeAccent, StringComparison.OrdinalIgnoreCase);
            var (c1, c2) = AndroidThemePalette.SwatchColors(capturedKey);
            var dot = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(999),
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(c1, 0), new GradientStop(c2, 1) }
                }
            };
            var ring = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(2),
                BorderThickness = new Thickness(2),
                BorderBrush = selected ? _palette.BrushTextPrimary : Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = dot
            };
            var labelText = new TextBlock
            {
                Text = AppLanguage.T(name, nameEn),
                FontSize = 10,
                FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = selected ? _palette.BrushTextPrimary : _palette.BrushTextMuted,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var swatchBtn = new Button
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Children = { ring, labelText } }
            };
            swatchBtn.Click += (_, _) =>
            {
                if (_host is { } h)
                    _ = h.UpdateAppearanceAsync(accentPalette: capturedKey);
            };
            Grid.SetColumn(swatchBtn, i);
            _accentGrid.Children.Add(swatchBtn);
        }

        // 深浅色分段控件
        PopulateSegmentedBar(_themeModeBar,
        [
            (AppLanguage.T("跟随系统", "System"), activeThemeMode == AndroidThemeModes.System, () => { if (_host is { } h) _ = h.SetThemeModeAsync(AndroidThemeModes.System); }),
            (AppLanguage.T("浅色", "Light"), activeThemeMode == AndroidThemeModes.Light, () => { if (_host is { } h) _ = h.SetThemeModeAsync(AndroidThemeModes.Light); }),
            (AppLanguage.T("深色", "Dark"), activeThemeMode == AndroidThemeModes.Dark, () => { if (_host is { } h) _ = h.SetThemeModeAsync(AndroidThemeModes.Dark); })
        ]);

        // 视觉帧率分段控件（高刷 VSync / 60Hz / 30Hz / 静态）
        PopulateSegmentedBar(_tierBar,
        [
            (AppLanguage.T("高刷", "120Hz"), activeTier == 0, () => { if (_host is { } h) _ = h.UpdateAppearanceAsync(visualTier: 0); }),
            ("60Hz", activeTier == 1, () => { if (_host is { } h) _ = h.UpdateAppearanceAsync(visualTier: 1); }),
            ("30Hz", activeTier == 2, () => { if (_host is { } h) _ = h.UpdateAppearanceAsync(visualTier: 2); }),
            (AppLanguage.T("静态", "Static"), activeTier == 3, () => { if (_host is { } h) _ = h.UpdateAppearanceAsync(visualTier: 3); })
        ]);

        // 语言分段控件
        PopulateSegmentedBar(_languageBar,
        [
            (AppLanguage.T("跟随系统", "System"), activeLanguageMode == LanguageModes.System, () => { if (_host is { } h) _ = h.SetLanguageModeAsync(LanguageModes.System); }),
            ("中文", activeLanguageMode == LanguageModes.Zh, () => { if (_host is { } h) _ = h.SetLanguageModeAsync(LanguageModes.Zh); }),
            ("English", activeLanguageMode == LanguageModes.En, () => { if (_host is { } h) _ = h.SetLanguageModeAsync(LanguageModes.En); })
        ]);
    }

    private void SelectPreset(LlmPresetSpec preset)
    {
        _fetchedModels = null;
        _selectedPresetId = preset.Id;
        var ep = preset.Endpoints.FirstOrDefault();
        if (ep != null)
            SelectEndpoint(preset, ep);
        else
            RebuildPresetAndAccentChips();
    }

    private void SelectEndpoint(LlmPresetSpec preset, LlmEndpointSpec endpoint)
    {
        _fetchedModels = null;
        _selectedEndpointId = endpoint.Id;
        _selectedProtocol = endpoint.Protocol;
        _baseUrlBox.Text = endpoint.BaseUrl;
        if (endpoint.Models.Count > 0)
            _modelBox.Text = endpoint.Models[0];
        if (_host is { } host)
            _ = LoadApiKeyIntoFormAsync(host, preset.Id, endpoint.Id);
        RebuildPresetAndAccentChips();
    }

    private void OnOpenFreeKeyPage()
    {
        if (_host is not { } host)
            return;

        _awaitingFreeKeyClipboard = true;
        host.ExternalLauncher.TryOpenUrl(LlmProviderCatalog.FreeCloudKeyPageUrl);
        _freeStatusText.Text = AppLanguage.T(
            "已打开智谱 API Keys 页面。创建并复制「模型标准 API」Key 后切回本应用将自动填入。",
            "The Zhipu API keys page is open. Create and copy a Model Standard API key, then switch back here and it will be filled in automatically.");
        _freeStatusText.IsVisible = true;
    }

    private void OnWindowResumed()
    {
        if (!_awaitingFreeKeyClipboard || _host is not { } host)
            return;

        var clip = host.TryReadClipboard();
        if (!string.IsNullOrWhiteSpace(clip) && LooksLikeApiKey(clip))
        {
            _awaitingFreeKeyClipboard = false;
            Dispatcher.UIThread.Post(() =>
            {
                _freeKeyBox.Text = clip;
                _freeStatusText.Text = AppLanguage.T(
                    "已从剪贴板识别到 API Key，点击「验证并免费开启」即可完成配置。",
                    "API key detected from the clipboard. Tap “Verify and enable for free” to finish.");
                _freeStatusText.IsVisible = true;
            });
        }
    }

    private async Task OnVerifyFreeKeyAsync()
    {
        if (_host is not { } host)
            return;

        _freeVerifyBtn.IsEnabled = false;
        _freeStatusText.Text = AppLanguage.T("正在验证智谱免费模型连接...", "Verifying the free Zhipu model connection...");
        _freeStatusText.IsVisible = true;
        try
        {
            var result = await host.VerifyAndSaveFreeCloudKeyAsync(_freeKeyBox.Text ?? string.Empty);
            Dispatcher.UIThread.Post(() =>
            {
                if (result.Success)
                {
                    _awaitingFreeKeyClipboard = false;
                    _freeKeyBox.Text = string.Empty;
                    _freeStatusText.Text = string.Empty;
                    _freeStatusText.IsVisible = false;
                    SyncFormFromSettings(host);
                    Refresh();
                }
                else
                {
                    _freeStatusText.Text = result.Message;
                    _freeStatusText.IsVisible = !string.IsNullOrWhiteSpace(result.Message);
                }
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _freeVerifyBtn.IsEnabled = true);
        }
    }

    private async Task OnSaveLlmAsync(bool testFirst)
    {
        if (_host is not { } host)
            return;

        _llmTestSaveBtn.IsEnabled = false;
        _llmStatusText.Text = testFirst
            ? AppLanguage.T("正在测试连接...", "Testing connection...")
            : AppLanguage.T("正在保存配置...", "Saving configuration...");
        try
        {
            var (ok, msg) = await host.ConfigureAndSaveLlmAsync(
                _selectedPresetId,
                _selectedEndpointId,
                _selectedProtocol,
                _baseUrlBox.Text ?? string.Empty,
                _modelBox.Text ?? string.Empty,
                _apiKeyBox.Text,
                testFirst);
            Dispatcher.UIThread.Post(() =>
            {
                _llmStatusText.Text = msg;
                if (ok)
                    Refresh();
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _llmTestSaveBtn.IsEnabled = true);
        }
    }

    private async Task RefreshAccountStatusAsync()
    {
        if (_host is not { } host)
            return;

        var neteaseCookie = host.Accounts.NeteaseCookie;
        if (!string.IsNullOrEmpty(neteaseCookie))
        {
            var snap = await host.NeteaseAccount.GetAccountSnapshotAsync(neteaseCookie);
            Dispatcher.UIThread.Post(() =>
            {
                var neteaseVip = snap.VipType > 0 ? " · VIP" : string.Empty;
                _neteaseStatusText.Text = snap.IsValid
                    ? AppLanguage.T(
                        $"网易云音乐：已登录（{snap.Nickname}{neteaseVip}）",
                        $"NetEase Cloud Music: signed in ({snap.Nickname}{neteaseVip})")
                    : AppLanguage.T("网易云音乐：已保存凭据（状态待刷新）", "NetEase Cloud Music: credentials saved (status pending)");
            });
        }
        else
        {
            Dispatcher.UIThread.Post(() => _neteaseStatusText.Text =
                AppLanguage.T("网易云音乐：未登录（匿名可搜歌）", "NetEase Cloud Music: not signed in (anonymous search works)"));
        }

        var kugouCookie = host.Accounts.KugouCookie;
        if (_kugouQrCts != null)
            return;
        if (!string.IsNullOrEmpty(kugouCookie))
        {
            var snap = await host.KugouAccount.GetAccountSnapshotAsync(kugouCookie);
            Dispatcher.UIThread.Post(() =>
            {
                if (_kugouQrCts != null || !string.Equals(host.Accounts.KugouCookie, kugouCookie, StringComparison.Ordinal))
                    return;
                var name = string.IsNullOrWhiteSpace(snap.Nickname) ? AppLanguage.T("已登录", "signed in") : snap.Nickname;
                var kugouVip = snap.VipType > 0 ? " · VIP" : string.Empty;
                _kugouStatusText.Text = AppLanguage.T($"酷狗音乐：{name}{kugouVip}", $"Kugou Music: {name}{kugouVip}");
            });
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_kugouQrCts == null && string.IsNullOrEmpty(host.Accounts.KugouCookie))
                    _kugouStatusText.Text = AppLanguage.T("酷狗音乐：未登录", "Kugou Music: not signed in");
            });
        }
    }

    private async Task StartNeteaseQrLoginAsync()
    {
        if (_host is not { } host)
            return;

        CancelNeteaseQrPolling();
        using var cts = _neteaseQrCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _neteaseQrActions.IsVisible = false;
        _neteaseQrFrame.IsVisible = false;
        SetNeteaseQrBitmap(null);
        _neteaseQrHintText.IsVisible = true;
        _neteaseQrHintText.Text = AppLanguage.T("正在向网易云申请登录会话...", "Requesting a sign-in session from NetEase...");

        try
        {
            var session = await host.NeteaseAccount.CreateQrUrlSessionAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (session == null)
            {
                Dispatcher.UIThread.Post(() => _neteaseQrHintText.Text =
                    AppLanguage.T("创建网易云登录会话失败，请检查网络。", "Couldn't create a NetEase sign-in session. Check the network."));
                return;
            }

            _activeNeteaseQrUrl = session.LoginUrl;
            var qrBitmap = QrCodeBitmapRenderer.Render(session.LoginUrl);
            Dispatcher.UIThread.Post(() =>
            {
                SetNeteaseQrBitmap(qrBitmap);
                _neteaseQrFrame.IsVisible = qrBitmap is not null;
                _neteaseQrHintText.Text = AppLanguage.T(
                    "请用另一台设备的网易云 App 扫上方二维码（等待扫码中…）。若网易云提示设备环境异常，请先关闭代理重试或改用上方「Cookie 登录」。",
                    "Scan the QR code above with the NetEase app on another device (waiting…). If NetEase blocks it due to network/device risk checks, disable VPN or use “Sign in with cookie” above.");
                _neteaseQrActions.IsVisible = true;
            });

            while (true)
            {
                await Task.Delay(2200, cts.Token);
                var poll = await host.NeteaseAccount.CheckQrAsync(session.Key, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (poll.State == QrState.Scanned)
                {
                    Dispatcher.UIThread.Post(() => _neteaseQrHintText.Text =
                        AppLanguage.T("已扫码，请在网易云 App 内点击确认登录...", "Scanned. Confirm the sign-in in the NetEase app..."));
                }
                else if (poll.State == QrState.Confirmed && !string.IsNullOrWhiteSpace(poll.Cookie))
                {
                    await host.Accounts.SetNeteaseCookieAsync(poll.Cookie);
                    Dispatcher.UIThread.Post(() =>
                    {
                        _neteaseQrHintText.Text = AppLanguage.T("网易云登录成功，凭据已加密保存！", "Signed in to NetEase. Credentials are stored encrypted.");
                        _neteaseQrActions.IsVisible = false;
                        _neteaseQrFrame.IsVisible = false;
                        SetNeteaseQrBitmap(null);
                        Refresh();
                    });
                    await RefreshAccountStatusAsync();
                    return;
                }
                else if (poll.State is QrState.Expired or QrState.Failed)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        _neteaseQrHintText.Text = AppLanguage.T("登录二维码已过期或失败，请重新点击登录。", "The sign-in QR code expired or failed. Tap sign-in again.");
                        _neteaseQrActions.IsVisible = false;
                        _neteaseQrFrame.IsVisible = false;
                        SetNeteaseQrBitmap(null);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (ReferenceEquals(_neteaseQrCts, cts))
            {
                _neteaseQrHintText.Text = AppLanguage.T("登录已超时，请重新点击登录。", "Sign-in timed out. Tap sign-in again.");
                _neteaseQrActions.IsVisible = false;
                _neteaseQrFrame.IsVisible = false;
                SetNeteaseQrBitmap(null);
            }
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _neteaseQrHintText.Text = AppLanguage.T($"网易云登录异常：{ex.Message}", $"NetEase sign-in error: {ex.Message}");
                _neteaseQrActions.IsVisible = false;
            });
        }
        finally
        {
            if (ReferenceEquals(_neteaseQrCts, cts))
                _neteaseQrCts = null;
        }
    }

    private async Task SaveNeteaseCookieAsync()
    {
        if (_host is not { } host)
            return;

        var normalized = NeteaseAccountService.NormalizeCookieInput(_neteaseCookieBox.Text);
        _neteaseQrHintText.IsVisible = true;
        if (normalized is null)
        {
            _neteaseQrHintText.Text = AppLanguage.T(
                "未识别到有效的 MUSIC_U，请粘贴浏览器中的 MUSIC_U 值或包含 MUSIC_U= 的完整 Cookie。",
                "No valid MUSIC_U found. Paste the MUSIC_U value or a full cookie containing MUSIC_U=.");
            return;
        }

        _neteaseCookieSubmitBtn.IsEnabled = false;
        _neteaseQrHintText.Text = AppLanguage.T("正在验证网易云 Cookie...", "Verifying NetEase cookie...");
        try
        {
            var snap = await host.NeteaseAccount.GetAccountSnapshotAsync(normalized);
            if (!snap.IsValid)
            {
                Dispatcher.UIThread.Post(() => _neteaseQrHintText.Text = AppLanguage.T(
                    "Cookie 无效或已过期，请确认已复制最新登录后的 MUSIC_U。",
                    "The cookie is invalid or expired. Make sure you copied a fresh MUSIC_U after signing in."));
                return;
            }

            CancelNeteaseQrPolling();
            await host.Accounts.SetNeteaseCookieAsync(normalized);
            Dispatcher.UIThread.Post(() =>
            {
                _neteaseCookieBox.Text = string.Empty;
                _neteaseCookiePanel.IsVisible = false;
                _neteaseQrActions.IsVisible = false;
                _neteaseQrFrame.IsVisible = false;
                SetNeteaseQrBitmap(null);
                _neteaseQrHintText.Text = AppLanguage.T("网易云 Cookie 登录成功，凭据已加密保存！", "Signed in to NetEase with cookie. Credentials are stored encrypted.");
                Refresh();
            });
            await RefreshAccountStatusAsync();
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _neteaseCookieSubmitBtn.IsEnabled = true);
        }
    }

    private async Task LogoutNeteaseAsync()
    {
        if (_host is not { } host)
            return;
        CancelNeteaseQrPolling();
        await host.Accounts.SetNeteaseCookieAsync(null);
        Dispatcher.UIThread.Post(() =>
        {
            _neteaseQrHintText.IsVisible = false;
            _neteaseQrActions.IsVisible = false;
            Refresh();
        });
        await RefreshAccountStatusAsync();
    }

    private async Task StartKugouQrLoginAsync()
    {
        if (_host is not { } host)
            return;

        CancelKugouQrPolling();
        using var cts = _kugouQrCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _kugouQrImage.IsVisible = false;
        SetKugouQrBitmap(null);
        _kugouStatusText.Text = AppLanguage.T("正在获取酷狗登录二维码...", "Fetching the Kugou sign-in QR code...");

        try
        {
            var createResult = await host.KugouAccount.CreateQrSessionWithResultAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (createResult.Session == null)
            {
                Dispatcher.UIThread.Post(() => _kugouStatusText.Text =
                    AppLanguage.T("酷狗二维码获取失败，请稍后重试。", "Couldn't fetch the Kugou QR code. Try again later."));
                return;
            }

            var session = createResult.Session;
            Dispatcher.UIThread.Post(() =>
            {
                using var ms = new MemoryStream(session.QrPng);
                SetKugouQrBitmap(new Bitmap(ms));
                _kugouQrImage.IsVisible = true;
                _kugouStatusText.Text = AppLanguage.T("请使用酷狗音乐 App 扫描下方二维码登录...", "Scan the QR code below with the Kugou Music app to sign in...");
            });

            while (true)
            {
                await Task.Delay(2200, cts.Token);
                var poll = await host.KugouAccount.CheckQrAsync(session.Key, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (poll.State == QrState.Scanned)
                {
                    Dispatcher.UIThread.Post(() => _kugouStatusText.Text =
                        AppLanguage.T("酷狗已扫码，请在手机确认登录...", "Kugou scanned. Confirm the sign-in on your phone..."));
                }
                else if (poll.State == QrState.Confirmed && !string.IsNullOrWhiteSpace(poll.Cookie))
                {
                    await host.Accounts.SetKugouCookieAsync(poll.Cookie);
                    Dispatcher.UIThread.Post(() =>
                    {
                        _kugouQrImage.IsVisible = false;
                        SetKugouQrBitmap(null);
                        _kugouStatusText.Text = AppLanguage.T("酷狗登录成功，完整会话已加密保存！", "Signed in to Kugou. The session is stored encrypted.");
                        Refresh();
                    });
                    await RefreshAccountStatusAsync();
                    return;
                }
                else if (poll.State is QrState.Expired or QrState.Failed)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        _kugouQrImage.IsVisible = false;
                        SetKugouQrBitmap(null);
                        _kugouStatusText.Text = AppLanguage.T("酷狗二维码已过期或失败，请重试。", "The Kugou QR code expired or failed. Try again.");
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (ReferenceEquals(_kugouQrCts, cts))
            {
                _kugouQrImage.IsVisible = false;
                SetKugouQrBitmap(null);
                _kugouStatusText.Text = AppLanguage.T("登录已超时，请重新点击登录。", "Sign-in timed out. Tap sign-in again.");
            }
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _kugouQrImage.IsVisible = false;
                SetKugouQrBitmap(null);
                _kugouStatusText.Text = AppLanguage.T($"酷狗登录异常：{ex.Message}", $"Kugou sign-in error: {ex.Message}");
            });
        }
        finally
        {
            if (ReferenceEquals(_kugouQrCts, cts))
                _kugouQrCts = null;
        }
    }

    private async Task LogoutKugouAsync()
    {
        if (_host is not { } host)
            return;
        CancelKugouQrPolling();
        await host.Accounts.SetKugouCookieAsync(null);
        Dispatcher.UIThread.Post(() =>
        {
            _kugouQrImage.IsVisible = false;
            SetKugouQrBitmap(null);
            Refresh();
        });
        await RefreshAccountStatusAsync();
    }

    private Grid MakeSwitchRow(Func<string> titleFactory, Func<string>? subtitleFactory, Action<bool> onChanged, out ToggleSwitch toggle)
    {
        var title = new TextBlock { FontSize = 13, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap };
        _labels.Register(() => title.Text = titleFactory());
        _rowTitles.Add(title);

        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(title);
        if (subtitleFactory is not null)
        {
            var subtitle = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
            _labels.Register(() => subtitle.Text = subtitleFactory());
            _rowSubtitles.Add(subtitle);
            textStack.Children.Add(subtitle);
        }

        var sw = new ToggleSwitch
        {
            OnContent = null,
            OffContent = null,
            MinWidth = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        sw.IsCheckedChanged += (_, _) =>
        {
            if (!_syncingSwitches)
                onChanged(sw.IsChecked == true);
        };
        toggle = sw;

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(0, 2),
            Children = { textStack, sw }
        };
        Grid.SetColumn(textStack, 0);
        Grid.SetColumn(sw, 1);
        return row;
    }

    private Border MakeDivider()
    {
        var border = new Border { Height = 1, Margin = new Thickness(0, 2) };
        _dividers.Add(border);
        return border;
    }

    private void PopulateSegmentedBar(Border container, (string Label, bool Selected, Action OnClick)[] items)
    {
        container.Background = _palette.BrushSegmentedTrack;
        var grid = new Grid { ColumnSpacing = 3 };
        for (var i = 0; i < items.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var (label, selected, onClick) = items[i];
            var btn = new Button
            {
                Content = label,
                FontSize = 12,
                FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(4, 7),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Background = selected ? _palette.BrushAccentGlass : Brushes.Transparent,
                Foreground = selected ? _palette.BrushAccentFg : _palette.BrushTextSecondary
            };
            btn.Click += (_, _) => onClick();
            Grid.SetColumn(btn, i);
            grid.Children.Add(btn);
        }
        container.Child = grid;
    }

    private void SetNeteaseQrBitmap(Bitmap? next)
    {
        var previous = _neteaseQrBitmap;
        _neteaseQrBitmap = next;
        _neteaseQrImage.Source = next;
        previous?.Dispose();
    }

    private void SetKugouQrBitmap(Bitmap? next)
    {
        var previous = _kugouQrBitmap;
        _kugouQrBitmap = next;
        _kugouQrImage.Source = next;
        previous?.Dispose();
    }

    private void CancelNeteaseQrPolling()
    {
        var pending = _neteaseQrCts;
        _neteaseQrCts = null;
        pending?.Cancel();
    }

    private void CancelKugouQrPolling()
    {
        var pending = _kugouQrCts;
        _kugouQrCts = null;
        pending?.Cancel();
    }

    private static bool LooksLikeApiKey(string text)
        => text.Length is >= 24 and <= 200 &&
           !text.Contains(' ') &&
           !text.Contains('\n') &&
           ApiKeyShapeRegex().IsMatch(text);

    private SettingsGroup MakeCollapsibleGroup(Func<string> titleFactory, params Control[] sections)
    {
        var title = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        _labels.Register(() => title.Text = titleFactory());
        var summary = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var chevron = new TextBlock
        {
            Text = "›",
            FontSize = 18,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0)
        };

        var headerText = new StackPanel { Spacing = 2, Children = { title, summary } };
        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { headerText, chevron }
        };
        Grid.SetColumn(headerText, 0);
        Grid.SetColumn(chevron, 1);

        var body = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(12, 0, 12, 12),
            IsVisible = false
        };
        foreach (var section in sections)
            body.Children.Add(section);

        var headerBtn = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(16, 14),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = headerGrid
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { headerBtn, body } }
        };

        var group = new SettingsGroup
        {
            Card = card,
            Title = title,
            Summary = summary,
            Chevron = chevron,
            Body = body,
            Expanded = false
        };
        headerBtn.Click += (_, _) =>
        {
            group.Expanded = !group.Expanded;
            group.Body.IsVisible = group.Expanded;
            group.Chevron.Text = group.Expanded ? "⌄" : "›";
        };
        _groups.Add(group);
        return group;
    }

    private Button MakeChip(string text, bool selected, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(11, 5),
            Background = selected ? _palette.BrushAccentGlass : _palette.BrushGlassChip,
            Foreground = selected ? _palette.BrushAccentFg : _palette.BrushTextPrimary,
            BorderBrush = selected ? _palette.BrushAccent : _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private TextBlock MakeSectionTitle(Func<string> text)
    {
        var block = new TextBlock { FontSize = 14, FontWeight = FontWeight.Bold };
        _labels.Register(() => block.Text = text());
        return block;
    }

    private TextBlock MakeNote(Func<string> text)
    {
        var block = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _labels.Register(() => block.Text = text());
        return block;
    }

    private static Border WrapCard(Control content) => new()
    {
        CornerRadius = new CornerRadius(16),
        Padding = new Thickness(14),
        BorderThickness = new Thickness(1),
        Child = content
    };

    private Button MakeButton(Func<string> text, Action onClick)
    {
        var btn = new Button
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(13, 8),
            FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        _labels.Register(() => btn.Content = text());
        return btn;
    }

    private static void StylePrimary(Button btn, AndroidThemePalette p)
    {
        btn.Background = p.BrushAccentGlass;
        btn.Foreground = p.BrushAccentFg;
        btn.BorderThickness = new Thickness(0);
    }

    private static void StyleSecondary(Button btn, AndroidThemePalette p)
    {
        btn.Background = p.BrushGlassChip;
        btn.Foreground = p.BrushTextPrimary;
        btn.BorderBrush = p.BrushGlassBorder;
        btn.BorderThickness = new Thickness(1);
    }

    [GeneratedRegex(@"^[A-Za-z0-9._\-]{24,200}$")]
    private static partial Regex ApiKeyShapeRegex();
}
