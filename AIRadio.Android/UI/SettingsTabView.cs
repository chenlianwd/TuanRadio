using System.Text.RegularExpressions;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Image = Avalonia.Controls.Image;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页签：采用移动端「一级分组目录 + 二级详情页」导航结构，按单主题清晰收纳设置项
/// （音源 / 账号 / AI 主播 / 外观 / 画像 / 关于），支持顶部返回箭头与系统返回键退回目录。
/// </summary>
public sealed partial class SettingsTabView : UserControl
{
    private static readonly Geometry BackArrowGeometry = StreamGeometry.Parse("M15.41,7.41 L14,6 L8,12 L14,18 L15.41,16.59 L10.83,12 Z");
    private static readonly Geometry ChevronRightGeometry = StreamGeometry.Parse("M9.29,6.71 L14.59,12 L9.29,17.29 L10.71,18.71 L17.41,12 L10.71,5.29 Z");
    private static readonly Geometry MusicSourcesIcon = StreamGeometry.Parse("M12,3 V13.55 C11.41,13.21 10.73,13 10,13 C7.79,13 6,14.79 6,17 C6,19.21 7.79,21 10,21 C12.21,21 14,19.21 14,17 V7 H18 V3 H12 Z");
    private static readonly Geometry AccountsIcon = StreamGeometry.Parse("M12,12 C14.76,12 17,9.76 17,7 C17,4.24 14.76,2 12,2 C9.24,2 7,4.24 7,7 C7,9.76 9.24,12 12,12 Z M12,14 C8.67,14 2,15.67 2,19 V21 H22 V19 C22,15.67 15.33,14 12,14 Z");
    private static readonly Geometry AiVoiceIcon = StreamGeometry.Parse("M12,14 C13.66,14 15,12.66 15,11 V5 C15,3.34 13.66,2 12,2 C10.34,2 9,3.34 9,5 V11 C9,12.66 10.34,14 12,14 Z M17,11 C17,13.76 14.76,16 12,16 C9.24,16 7,13.76 7,11 H5 C5,14.53 7.61,17.43 11,17.92 V21 H13 V17.92 C16.39,17.43 19,14.53 19,11 H17 Z");
    private static readonly Geometry AiModelIcon = StreamGeometry.Parse("M12,2 L14.4,9.6 L22,12 L14.4,14.4 L12,22 L9.6,14.4 L2,12 L9.6,9.6 Z");
    private static readonly Geometry AppearanceIcon = StreamGeometry.Parse("M12,3 C7.03,3 3,7.03 3,12 C3,16.97 7.03,21 12,21 C12.83,21 13.5,20.33 13.5,19.5 C13.5,19.11 13.35,18.76 13.11,18.49 C12.88,18.23 12.73,17.88 12.73,17.5 C12.73,16.67 13.4,16 14.23,16 H16 C18.76,16 21,13.76 21,11 C21,6.58 16.97,3 12,3 Z M6.5,12 C5.67,12 5,11.33 5,10.5 C5,9.67 5.67,9 6.5,9 C7.33,9 8,9.67 8,10.5 C8,11.33 7.33,12 6.5,12 Z M9.5,8 C8.67,8 8,7.33 8,6.5 C8,5.67 8.67,5 9.5,5 C10.33,5 11,5.67 11,6.5 C11,7.33 10.33,8 9.5,8 Z M14.5,8 C13.67,8 13,7.33 13,6.5 C13,5.67 13.67,5 14.5,5 C15.33,5 16,5.67 16,6.5 C16,7.33 15.33,8 14.5,8 Z M17.5,12 C16.67,12 16,11.33 16,10.5 C16,9.67 16.67,9 17.5,9 C18.33,9 19,9.67 19,10.5 C19,11.33 18.33,12 17.5,12 Z");
    private static readonly Geometry ProfileIcon = StreamGeometry.Parse("M12,21.35 L10.55,20.03 C5.4,15.36 2,12.28 2,8.5 C2,5.42 4.42,3 7.5,3 C9.24,3 10.91,3.81 12,5.09 C13.09,3.81 14.76,3 16.5,3 C19.58,3 22,5.42 22,8.5 C22,12.28 18.6,15.36 13.45,20.04 L12,21.35 Z");
    private static readonly Geometry AboutIcon = StreamGeometry.Parse("M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M13,17 H11 V11 H13 V17 Z M13,9 H11 V7 H13 V9 Z");

    private readonly ScrollViewer _homeScroll;
    private readonly Grid _subpageView;
    private readonly ScrollViewer _subpageScroll;
    private readonly Button _subpageBackBtn;
    private readonly PathIcon _subpageBackIcon;
    private readonly TextBlock _subpageTitleText;
    private readonly Border _subpageHeaderDivider;
    private readonly Border _freeQuickCard;
    private readonly TextBlock _freeQuickTitle;
    private readonly TextBlock _freeQuickSummary;
    private readonly PathIcon _freeQuickChevron;
    private readonly Border _primaryGroupCard;
    private readonly Border _systemGroupCard;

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
    private readonly TextBlock _llmHeaderSummary;
    private readonly TextBlock _llmHeaderChevron;
    private readonly StackPanel _llmAdvancedBody;
    private bool _llmAdvancedExpanded;
    private bool _llmUserToggled;
    private readonly StackPanel _presetRow;
    private readonly StackPanel _endpointRow;
    private readonly StackPanel _modelRow;
    private readonly TextBox _baseUrlBox;
    private readonly TextBox _modelBox;
    private readonly TextBox _apiKeyBox;
    private readonly TextBlock _llmStatusText;
    private readonly Button _llmTestSaveBtn;
    private readonly Button _llmSaveOnlyBtn;
    private readonly Button _fetchModelsBtn;

    private readonly Border _accountsCard;
#if !TUANRADIO_PUBLIC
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
    private readonly Border _kugouQrFrame;
    private readonly Image _kugouQrImage;
    private readonly Button _kugouLoginBtn;
    private readonly Button _kugouLogoutBtn;
#else
    private readonly AIRadio.Desktop.Views.LegacyMusicCleanupPanel _legacyCleanupPanel;
#endif

    private readonly Border _themeCard;
    private readonly TextBlock _themeModeCaption;
    private readonly Border _themeModeBar;
    private readonly TextBlock _accentCaption;
    private readonly Grid _accentGrid;
    private readonly TextBlock _spectrumStyleCaption;
    private readonly StackPanel _spectrumStyleRow;
    private readonly ToggleSwitch _starfieldSwitch;
    private readonly ToggleSwitch _ttsSwitch;
    private readonly TextBlock _languageCaption;
    private readonly Border _languageBar;

    private readonly Button _shareLogBtn;

    private readonly Border _sourcesCard;
    private readonly StackPanel _sourcesList;
    private readonly Button _diagnoseBtn;
    private readonly Border _sourcePolicyBar;
    private readonly Border _profileCard;
    private readonly StackPanel _profileSections;
    private readonly Button _regenerateProfileBtn;
    private readonly ToggleSwitch _tasteLearningSwitch;
    private readonly ToggleSwitch _chatLearningSwitch;
    private readonly ToggleSwitch _autoCheckSwitch;
    private readonly Border _versionCard;
    private readonly TextBlock _versionText;
    private readonly TextBlock _updateStatusText;
    private readonly TextBlock _updateNotesText;
    private readonly Button _checkUpdateBtn;
    private readonly Button _openUpdatePageBtn;
    private readonly Button _installUpdateBtn;
    private readonly Button _redownloadUpdateBtn;

    private readonly UiLabels _labels = new();
    private readonly List<Button> _extraSecondaryButtons = [];
    private readonly List<Border> _dividers = [];
    private readonly List<TextBlock> _rowTitles = [];
    private readonly List<TextBlock> _rowSubtitles = [];
    private readonly List<SettingsPage> _pages = [];
    private SettingsPage _sourcesPage = null!;
    private SettingsPage _accountsPage = null!;
    private SettingsPage _aiHostPage = null!;
    private SettingsPage _aiModelPage = null!;
    private SettingsPage _appearancePage = null!;
    private SettingsPage _profilePage = null!;
    private SettingsPage _aboutPage = null!;
    private SettingsPage? _activePage;
    private bool _isSettingsForeground;

    private AndroidRadioHost? _host;
    private MobileOverlayHost? _overlay;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");
    private bool _syncingSwitches;
    private string? _llmChipsSignature;
    private string? _appearanceControlsSignature;
#if !TUANRADIO_PUBLIC
    private string? _accountCookieSignature;
#endif
    private string _selectedPresetId = LlmProviderCatalog.FreeCloudPresetId;
    private string _selectedEndpointId = LlmProviderCatalog.FreeCloudEndpointId;
    private string _selectedProtocol = "openai";
    private bool _awaitingFreeKeyClipboard;
#if !TUANRADIO_PUBLIC
    private string? _activeNeteaseQrUrl;
    private Bitmap? _neteaseQrBitmap;
    private Bitmap? _kugouQrBitmap;
    private CancellationTokenSource? _neteaseQrCts;
    private CancellationTokenSource? _kugouQrCts;
#endif

    private sealed class SettingsPage
    {
        public required Func<string> TitleFactory { get; init; }
        public required TextBlock RowTitle { get; init; }
        public required TextBlock RowSummary { get; init; }
        public required Border IconBadge { get; init; }
        public required PathIcon Icon { get; init; }
        public required Color IconTint { get; init; }
        public required PathIcon Chevron { get; init; }
        public required Control Row { get; init; }
        public required StackPanel Content { get; init; }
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

        // 2. 多服务商多端点大模型配置（已配好时默认收起详细表单，保持页面清爽）
        var llmHeaderTitle = MakeSectionTitle(() => AppLanguage.T("自定义模型服务", "Custom AI service"));
        _llmHeaderSummary = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        _llmHeaderChevron = new TextBlock
        {
            Text = "›",
            FontSize = 18,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0)
        };
        var llmHeaderGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { new StackPanel { Spacing = 2, Children = { llmHeaderTitle, _llmHeaderSummary } }, _llmHeaderChevron }
        };
        Grid.SetColumn(_llmHeaderChevron, 1);
        var llmHeaderBtn = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 12),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = llmHeaderGrid
        };
        llmHeaderBtn.Click += (_, _) =>
        {
            _llmUserToggled = true;
            SetLlmAdvancedExpanded(!_llmAdvancedExpanded);
        };

        _presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _endpointRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _modelRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var presetScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _presetRow
        };
        var endpointScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _endpointRow
        };
        var modelScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _modelRow
        };

        _baseUrlBox = new TextBox();
        _modelBox = new TextBox();
        _apiKeyBox = new TextBox { PasswordChar = '•' };
        _fetchModelsBtn = MakeButton(() => AppLanguage.T("拉取模型列表", "Fetch models"), () => _ = FetchLlmModelsAsync());
        _baseUrlBox.TextChanged += (_, _) => DropFetchedModels();
        var modelTools = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_fetchModelsBtn, 1);
        modelTools.Children.Add(MakeNote(() => AppLanguage.T("选择或填写模型名称", "Pick or enter a model name")));
        modelTools.Children.Add(_fetchModelsBtn);
        _llmTestSaveBtn = MakeButton(() => AppLanguage.T("测试并保存", "Test and save"), () => _ = OnSaveLlmAsync(testFirst: true));
        _llmSaveOnlyBtn = MakeButton(() => AppLanguage.T("直接保存", "Save directly"), () => _ = OnSaveLlmAsync(testFirst: false));
        _extraSecondaryButtons.Add(_llmSaveOnlyBtn);
        _llmStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var llmBtnRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 8,
            Children = { _llmTestSaveBtn, _llmSaveOnlyBtn }
        };
        Grid.SetColumn(_llmTestSaveBtn, 0);
        Grid.SetColumn(_llmSaveOnlyBtn, 1);

        _llmAdvancedBody = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(14, 0, 14, 14),
            IsVisible = false,
            Children = { presetScroller, endpointScroller, modelTools, modelScroller, _baseUrlBox, _modelBox, _apiKeyBox, llmBtnRow, _llmStatusText }
        };
        _llmCard = new Border
        {
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { llmHeaderBtn, _llmAdvancedBody } }
        };

#if !TUANRADIO_PUBLIC
        // 3. 音乐账号（网易云 + 酷狗原生扫码）
        var accountsHeader = MakeSectionTitle(() => AppLanguage.T("音乐账号", "Music accounts"));
        // 账号状态行的初值：挂载后由 RefreshAccountStatusAsync 按实际登录状态改写
        _neteaseStatusText = new TextBlock
        {
            Text = AppLanguage.T("网易云音乐：未登录（匿名可搜歌）", "NetEase Cloud Music: not signed in (anonymous search works)"),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        _neteaseLoginBtn = MakeButton(() => AppLanguage.T("网易云扫码登录", "Sign in to NetEase with QR code"), () => _ = StartNeteaseQrLoginAsync());
        _neteaseLogoutBtn = MakeButton(() => AppLanguage.T("退出网易云", "Sign out of NetEase"), PromptLogoutNetease);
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
        _kugouLogoutBtn = MakeButton(() => AppLanguage.T("退出酷狗", "Sign out of Kugou"), PromptLogoutKugou);
        _kugouQrImage = new Image { Width = 176, Height = 176 };
        _kugouQrFrame = new Border
        {
            IsVisible = false,
            Background = Brushes.White,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _kugouQrImage
        };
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
                _kugouQrFrame
            }
        });
#else
        _legacyCleanupPanel = new AIRadio.Desktop.Views.LegacyMusicCleanupPanel(
            () => _host?.SecureStorage,
            () => _host?.Paths);
        _accountsCard = WrapCard(new StackPanel { Spacing = 10, Children =
        {
            MakeSectionTitle(() => AppLanguage.T("旧版音乐账号", "Previous music accounts")),
            _legacyCleanupPanel
        } });
#endif

        // 4. 音源顺序、凭据入口与偏好。凭据配置并入对应音源行，连通性诊断收进底部抽屉
        _sourcesList = new StackPanel { Spacing = 6 };
        _diagnoseBtn = MakeButton(() => AppLanguage.T("检测音源连通性", "Check source connectivity"), OpenDiagnoseSheet);
        _diagnoseBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _sourcePolicyBar = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(3) };
        _sourcesCard = WrapCard(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("音源优先级", "Music sources")),
                MakeNote(() => AppLanguage.T(
                    "拖动左侧 ☰ 调整搜索顺序；关闭开关则不再使用该音源。",
                    "Drag ☰ to reorder priority. Turn off sources you don't want to search.")),
                _sourcesList,
                MakeDivider(),
                MakeNote(() => AppLanguage.T("选歌偏好", "Selection preference")),
                _sourcePolicyBar,
                MakeDivider(),
                _diagnoseBtn
            }
        });

        // 5. 外观与动效（移除「真实音频频谱」工程开关，频谱样式改为单行横滑）
        _themeModeCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium };
        _labels.Register(() => _themeModeCaption.Text = AppLanguage.T("深浅色模式", "Appearance"));
        _themeModeBar = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(3) };

        _accentCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, Margin = new Thickness(0, 4, 0, 0) };
        _labels.Register(() => _accentCaption.Text = AppLanguage.T("主题配色", "Accent color"));
        _accentGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*"), ColumnSpacing = 4 };

        _spectrumStyleCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, Margin = new Thickness(0, 4, 0, 0) };
        _labels.Register(() => _spectrumStyleCaption.Text = AppLanguage.T("舞台频谱样式", "Stage spectrum style"));
        _spectrumStyleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var spectrumScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _spectrumStyleRow
        };

        _languageCaption = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, Margin = new Thickness(0, 4, 0, 0) };
        _labels.Register(() => _languageCaption.Text = AppLanguage.T("语言", "Language"));
        _languageBar = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(3) };

        var starfieldRow = MakeSwitchRow(
            () => AppLanguage.T("背景动效（星空 / 飘雪）", "Backdrop effects (Stars / Snow)"),
            () => AppLanguage.T("随节拍流动的微光粒子", "Beat-reactive star particles"),
            enabled => { if (_host is { } h) _ = h.UpdateAppearanceAsync(starfieldEnabled: enabled); },
            out _starfieldSwitch);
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
                _spectrumStyleCaption, spectrumScroller,
                _languageCaption, _languageBar,
                MakeDivider(),
                starfieldRow
            }
        });

        // 7. 收听画像（天气背景自动静默定位，不再在画像页展示手动城市表单）
        _regenerateProfileBtn = MakeButton(() => AppLanguage.Get("S_ProfileRegenerateDigest"), () => _ = RegenerateProfileDigestAsync());
        var profileHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { MakeSectionTitle(() => AppLanguage.Get("S_ProfileCardTitle")), _regenerateProfileBtn } };
        Grid.SetColumn(_regenerateProfileBtn, 1);
        _profileSections = new StackPanel { Spacing = 6 };
        var tasteLearningRow = MakeSwitchRow(
            () => AppLanguage.T("学习我的听歌口味", "Learn my music taste"),
            () => AppLanguage.T("本地记录偏好用于 DJ 推荐", "Saved locally for DJ recommendations"),
            enabled => { if (_host is { } h) _ = h.SetListeningProfileEnabledAsync(enabled); },
            out _tasteLearningSwitch);
        var chatLearningRow = MakeSwitchRow(
            () => AppLanguage.T("从聊天了解我的偏好", "Learn from chats"),
            () => AppLanguage.T("结合近期聊天让 DJ 更懂你", "Helps the DJ remember your vibe"),
            enabled => { if (_host is { } h) _ = h.SetChatLearningAsync(enabled); },
            out _chatLearningSwitch);
        _profileCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                profileHeader, _profileSections,
                MakeDivider(),
                tasteLearningRow,
                MakeDivider(),
                chatLearningRow,
                MakeNote(() => AppLanguage.T(
                    "关闭后将清除聊天印象，保留听歌偏好。",
                    "Turning this off clears chat impressions while keeping music preferences."))
            }
        });

        // 9. 版本与关于（移除裸露的 12 行英文诊断日志，保留「分享诊断日志」按需出口）
        _versionText = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _updateStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        // 新版本的更新内容（最多三条）：查到新版、且正文的语言与界面对得上才显示
        _updateNotesText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, LineHeight = 18, IsVisible = false };
        var autoCheckRow = MakeSwitchRow(
            () => AppLanguage.T("自动检查更新", "Check for updates automatically"),
            () => AppLanguage.T(
                "启动与回到前台时（间隔 6 小时）访问一次 GitHub 查看有没有新版本；关闭后仍可手动检查。",
                "Contacts GitHub at launch and when you come back to the app (every 6 hours) for new versions. You can still check manually when this is off."),
            enabled => { if (_host is { } h) _ = h.SetAutoCheckUpdatesAsync(enabled); },
            out _autoCheckSwitch);
        _checkUpdateBtn = MakeButton(() => AppLanguage.T("检查更新", "Check for updates"), () => _ = CheckForUpdateNowAsync());
        _openUpdatePageBtn = MakeButton(() => AppLanguage.T("发布页", "Release page"), () => _host?.OpenUpdatePage());
        // 应用内更新：随进展是 更新 / 安装 / 去设置 / 重试
        _installUpdateBtn = MakeButton(() => _host?.UpdateActionLabel ?? string.Empty, () => _ = RunUpdateActionAsync());
        _installUpdateBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _redownloadUpdateBtn = MakeButton(() => AppLanguage.T("重新下载更新包", "Download update again"),
            () => _ = _host?.InstallUpdateAsync(forceDownload: true));
        var versionRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8, Children = { _versionText, _checkUpdateBtn, _openUpdatePageBtn } };
        Grid.SetColumn(_checkUpdateBtn, 1);
        Grid.SetColumn(_openUpdatePageBtn, 2);
        _shareLogBtn = MakeButton(
            () => AppLanguage.T("导出诊断日志", "Share diagnostics log"),
            () => _host?.ShareDiagnosticsLog());
        _shareLogBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _versionCard = WrapCard(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("TuanRadio FM", "TuanRadio FM")),
                versionRow,
                _updateStatusText,
                _updateNotesText,
                _installUpdateBtn,
                _redownloadUpdateBtn,
                autoCheckRow,
                MakeDivider(),
                _shareLogBtn
            }
        });

        // AI 主播与自定义主播编辑器
        (_characterCard, _characterEditorCard) = BuildCharacterCards(ttsRow);

        // 一级页顶部的「免费开启 AI DJ」快捷入口条：点按进入「AI 主播」二级页并自动展开向导
        _freeQuickTitle = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        _labels.Register(() => _freeQuickTitle.Text = AppLanguage.T("✦ 免费开启 AI DJ", "✦ Set up AI DJ for free"));
        _freeQuickSummary = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        _freeQuickChevron = new PathIcon
        {
            Data = ChevronRightGeometry,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0)
        };
        var freeQuickGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { new StackPanel { Spacing = 2, Children = { _freeQuickTitle, _freeQuickSummary } }, _freeQuickChevron }
        };
        Grid.SetColumn(_freeQuickChevron, 1);
        var freeQuickBtn = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(16, 13),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = freeQuickGrid
        };
        freeQuickBtn.Click += (_, _) => ExpandFreeAiSetup();
        _freeQuickCard = new Border
        {
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            Child = freeQuickBtn
        };

        // 7 个职责单一的清晰设置页（将「主播与声音」和「AI 模型」拆开，告别超长混合页）
        _sourcesPage = CreateSettingsPage(
            () => AppLanguage.T("音源", "Sources"),
            MusicSourcesIcon, Color.Parse("#38BDF8"),
            _sourcesCard);
        _accountsPage = CreateSettingsPage(
            () => AppLanguage.T("账号", "Accounts"),
            AccountsIcon, Color.Parse("#10B981"),
            _accountsCard);
        _aiHostPage = CreateSettingsPage(
            () => AppLanguage.T("主播与声音", "Host & Voice"),
            AiVoiceIcon, Color.Parse("#A855F7"),
            _characterCard, _characterEditorCard);
        _aiModelPage = CreateSettingsPage(
            () => AppLanguage.T("AI 模型", "AI Model"),
            AiModelIcon, Color.Parse("#6366F1"),
            _freeCard, _llmCard);
        _appearancePage = CreateSettingsPage(
            () => AppLanguage.T("外观", "Appearance"),
            AppearanceIcon, Color.Parse("#EC4899"),
            _themeCard);
        _profilePage = CreateSettingsPage(
            () => AppLanguage.T("画像", "Profile"),
            ProfileIcon, Color.Parse("#F59E0B"),
            _profileCard);
        _aboutPage = CreateSettingsPage(
            () => AppLanguage.T("关于", "About"),
            AboutIcon, Color.Parse("#64748B"),
            _versionCard);

        _primaryGroupCard = WrapDirectoryCard([_sourcesPage, _accountsPage, _aiHostPage, _aiModelPage, _appearancePage]);
        _systemGroupCard = WrapDirectoryCard([_profilePage, _aboutPage]);

        _homeScroll = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(14, 10, 14, 24),
                Spacing = 12,
                Children = { _freeQuickCard, _primaryGroupCard, _systemGroupCard }
            }
        };

        // 二级页顶栏：返回按钮 + 当前分组标题（不随正文滚动）
        _subpageBackIcon = new PathIcon
        {
            Data = BackArrowGeometry,
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _subpageBackBtn = new Button
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _subpageBackIcon
        };
        _subpageBackBtn.Click += (_, _) => CloseSubpage();
        _labels.Register(() => AutomationProperties.SetName(_subpageBackBtn, AppLanguage.T("返回设置", "Back to settings")));

        _subpageTitleText = new TextBlock
        {
            FontSize = 17,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var subpageHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
            Margin = new Thickness(14, 6, 14, 8),
            Children = { _subpageBackBtn, _subpageTitleText }
        };
        Grid.SetColumn(_subpageBackBtn, 0);
        Grid.SetColumn(_subpageTitleText, 1);

        _subpageHeaderDivider = new Border { Height = 1, Margin = new Thickness(14, 0, 14, 0) };
        _dividers.Add(_subpageHeaderDivider);

        var subpageContentHost = new Grid { Margin = new Thickness(14, 12, 14, 24) };
        foreach (var page in _pages)
            subpageContentHost.Children.Add(page.Content);

        _subpageScroll = new ScrollViewer { Content = subpageContentHost };

        _subpageView = new Grid
        {
            IsVisible = false,
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children = { subpageHeader, _subpageHeaderDivider, _subpageScroll }
        };
        Grid.SetRow(subpageHeader, 0);
        Grid.SetRow(_subpageHeaderDivider, 1);
        Grid.SetRow(_subpageScroll, 2);

        Content = new Grid { Children = { _homeScroll, _subpageView } };
        ApplyLanguage();
    }

    internal void SetOverlay(MobileOverlayHost overlay) => _overlay = overlay;

    public void Attach(AndroidRadioHost host)
    {
        if (_host != null)
            _host.WindowResumed -= OnWindowResumed;
        _host = host;
        _host.WindowResumed += OnWindowResumed;
        _llmUserToggled = false;
        SetLlmAdvancedExpanded(false);
        SyncFormFromSettings(host);
        Refresh();
#if !TUANRADIO_PUBLIC
        _ = RefreshAccountStatusAsync();
#endif
        _ = RefreshWhenHostReadyAsync(host);
    }

    private async Task RefreshWhenHostReadyAsync(AndroidRadioHost host)
    {
        try
        {
            await host.SourceCredentials.Ready;
        }
        catch
        {
            return;
        }
        if (ReferenceEquals(_host, host))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_host, host))
                    return;
                if (!_llmUserToggled && host.IsAiConfigured)
                    SetLlmAdvancedExpanded(false);
                Refresh();
            });
        }
    }

    public void Detach()
    {
        if (_host != null)
            _host.WindowResumed -= OnWindowResumed;
        _host = null;
#if !TUANRADIO_PUBLIC
        _accountCookieSignature = null;
#endif
        UnlockPageScroll();
        CancelDiagnosisSafe();
#if !TUANRADIO_PUBLIC
        CancelNeteaseQrPolling();
        CancelKugouQrPolling();
        SetNeteaseQrBitmap(null);
        SetKugouQrBitmap(null);
        _neteaseQrFrame.IsVisible = false;
        _neteaseQrActions.IsVisible = false;
        _kugouQrFrame.IsVisible = false;
#endif
    }

    public void ExpandFreeAiSetup()
    {
        OpenSubpage(_aiModelPage);
        SetFreeAiExpanded(true);
    }

    internal event Action? BackStateChanged;
    internal bool CanHandleBack => _activePage is not null;

    internal bool TryHandleBack()
    {
        if (_activePage is null)
            return false;
        CloseSubpage();
        return true;
    }

    internal void SetForegroundActive(bool active)
    {
        _isSettingsForeground = active;
        SetCharacterPreviewForegroundActive(_isSettingsForeground && ReferenceEquals(_activePage, _aiHostPage));
    }

    private void OpenSubpage(SettingsPage page)
    {
        _activePage = page;
        foreach (var item in _pages)
            item.Content.IsVisible = ReferenceEquals(item, page);
        _subpageTitleText.Text = page.TitleFactory();
        _homeScroll.IsVisible = false;
        _subpageView.IsVisible = true;
        _subpageScroll.Offset = new Vector(0, 0);
        SetCharacterPreviewForegroundActive(_isSettingsForeground && ReferenceEquals(_activePage, _aiHostPage));
        BackStateChanged?.Invoke();
        Refresh();
    }

    private void CloseSubpage()
    {
        UnlockPageScroll();
#if TUANRADIO_PUBLIC
        _legacyCleanupPanel.ResetPending();
#endif
        if (_activePage is null)
            return;
        _activePage = null;
        foreach (var item in _pages)
            item.Content.IsVisible = false;
        _subpageView.IsVisible = false;
        _homeScroll.IsVisible = true;
        SetCharacterPreviewForegroundActive(false);
        BackStateChanged?.Invoke();
        Refresh();
    }

    private void SetFreeAiExpanded(bool expanded)
    {
        _freeExpanded = expanded;
        _freeBody.IsVisible = expanded;
        _freeHeaderChevron.Text = expanded ? "⌄" : "›";
    }

    private void SetLlmAdvancedExpanded(bool expanded)
    {
        _llmAdvancedExpanded = expanded;
        _llmAdvancedBody.IsVisible = expanded;
        _llmHeaderChevron.Text = expanded ? "⌄" : "›";
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _freeQuickCard.Background = palette.BrushWarningTint;
        _freeQuickCard.BorderBrush = palette.BrushAccentBorder;
        _freeQuickCard.BoxShadow = palette.GlassShadow;
        _freeQuickTitle.Foreground = palette.BrushTextPrimary;
        _freeQuickSummary.Foreground = palette.BrushTextSecondary;
        _freeQuickChevron.Foreground = palette.BrushTextMuted;

        _freeCard.Background = palette.BrushWarningTint;
        _freeCard.BorderBrush = palette.BrushAccentBorder;
        _freeCard.CornerRadius = new CornerRadius(20);
        _freeCard.BoxShadow = palette.GlassShadow;
        _freeHeaderTitle.Foreground = palette.BrushTextPrimary;
        _freeHeaderSummary.Foreground = palette.BrushTextSecondary;
        _freeHeaderChevron.Foreground = palette.BrushTextMuted;

        foreach (var directoryCard in new[] { _primaryGroupCard, _systemGroupCard })
        {
            directoryCard.Background = palette.BrushGlassCard;
            directoryCard.BorderBrush = palette.BrushGlassBorder;
            directoryCard.BoxShadow = palette.GlassShadow;
        }

        _subpageBackBtn.Background = palette.BrushGlassChip;
        _subpageBackBtn.BorderBrush = palette.BrushGlassBorder;
        _subpageBackBtn.BorderThickness = new Thickness(1);
        _subpageBackIcon.Foreground = palette.BrushTextPrimary;
        _subpageTitleText.Foreground = palette.BrushTextPrimary;

        foreach (var page in _pages)
        {
            page.RowTitle.Foreground = palette.BrushTextPrimary;
            page.RowSummary.Foreground = palette.BrushTextMuted;
            page.Chevron.Foreground = palette.BrushTextMuted;
            var tint = palette.IsDark ? page.IconTint : DarkenForLightMode(page.IconTint);
            page.IconBadge.Background = new SolidColorBrush(Color.FromArgb(palette.IsDark ? (byte)0x30 : (byte)0x1E, tint.R, tint.G, tint.B));
            page.Icon.Foreground = new SolidColorBrush(tint);
        }

        foreach (var card in new[] { _llmCard, _accountsCard, _themeCard, _characterCard, _characterEditorCard, _sourcesCard, _profileCard, _versionCard })
        {
            card.Background = palette.BrushGlassCard;
            card.BorderBrush = palette.BrushGlassBorder;
            card.CornerRadius = new CornerRadius(22);
            card.BoxShadow = palette.GlassShadow;
        }
        _llmHeaderSummary.Foreground = palette.BrushTextSecondary;
        _llmHeaderChevron.Foreground = palette.BrushTextMuted;
        foreach (var divider in _dividers)
            divider.Background = palette.BrushDivider;
        foreach (var title in _rowTitles)
            title.Foreground = palette.BrushTextPrimary;
        foreach (var subtitle in _rowSubtitles)
            subtitle.Foreground = palette.BrushTextMuted;

        ApplyCharacterTheme(palette);

        StylePrimary(_freeVerifyBtn, palette);
        StylePrimary(_llmTestSaveBtn, palette);
        StylePrimary(_installUpdateBtn, palette);
        StyleSecondary(_redownloadUpdateBtn, palette);
        StyleSecondary(_fetchModelsBtn, palette);
        StyleSecondary(_diagnoseBtn, palette);
        StyleSecondary(_freeGetKeyBtn, palette);
#if !TUANRADIO_PUBLIC
        StyleSecondary(_neteaseLoginBtn, palette);
        StyleSecondary(_neteaseLogoutBtn, palette);
        StyleSecondary(_kugouLoginBtn, palette);
        StyleSecondary(_kugouLogoutBtn, palette);
#else
        _legacyCleanupPanel.ExplanationText.Foreground = palette.BrushTextSecondary;
        StyleSecondary(_legacyCleanupPanel.StartButton, palette);
        StylePrimary(_legacyCleanupPanel.ConfirmButton, palette);
        StyleSecondary(_legacyCleanupPanel.CancelButton, palette);
#endif
        StyleSecondary(_shareLogBtn, palette);
        StyleSecondary(_regenerateProfileBtn, palette);
        StyleSecondary(_checkUpdateBtn, palette);
        StyleSecondary(_openUpdatePageBtn, palette);
        foreach (var extra in _extraSecondaryButtons)
            StyleSecondary(extra, palette);

        _freeStatusText.Foreground = palette.BrushAccent;
        _llmStatusText.Foreground = palette.BrushAccent;
        _updateStatusText.Foreground = palette.BrushAccent;
        _updateNotesText.Foreground = palette.BrushTextPrimary;
        _versionText.Foreground = palette.BrushTextPrimary;
        _sourcesSignature = _profileSignature = _llmChipsSignature = _appearanceControlsSignature = null;
#if !TUANRADIO_PUBLIC
        _neteaseStatusText.Foreground = palette.BrushTextPrimary;
        _neteaseQrHintText.Foreground = palette.BrushTextSecondary;
        _kugouStatusText.Foreground = palette.BrushTextPrimary;
#endif
        _languageCaption.Foreground = palette.BrushTextSecondary;
        _themeModeCaption.Foreground = palette.BrushTextSecondary;
        _accentCaption.Foreground = palette.BrushTextSecondary;
        _spectrumStyleCaption.Foreground = palette.BrushTextSecondary;

        RebuildPresetAndAccentChips();
    }

    // 静态文案按当前语言重跑；水印与账号状态行在别处赋值，这里一并重取
    internal void ApplyLanguage()
    {
        _labels.Apply();
        if (_activePage is not null)
            _subpageTitleText.Text = _activePage.TitleFactory();
        ApplyCharacterLanguage();
        _freeKeyBox.Watermark = AppLanguage.T(
            "2. 粘贴智谱 API Key（切回应用自动识别）",
            "2. Paste your Zhipu API key (auto-detected on return)");
        _baseUrlBox.Watermark = AppLanguage.T(
            "API Base URL（如 https://api.openai.com/v1）", "API base URL (e.g. https://api.openai.com/v1)");
        _modelBox.Watermark = AppLanguage.T("模型名称", "Model name");
        _apiKeyBox.Watermark = AppLanguage.T("API Key（本机加密保存）", "API key (stored encrypted)");
#if !TUANRADIO_PUBLIC
        _neteaseCookieBox.Watermark = AppLanguage.T("粘贴 MUSIC_U 值或完整 Cookie", "Paste MUSIC_U value or full cookie");
#else
        _legacyCleanupPanel.RefreshLabels();
#endif
        _sourcesSignature = _profileSignature = _llmChipsSignature = _appearanceControlsSignature = null;
        Refresh();
#if !TUANRADIO_PUBLIC
        _ = RefreshAccountStatusAsync();
#endif
    }

    public void Refresh()
    {
        if (_host is not { } host)
            return;

        var s = host.SettingsStore.Current;
        var freeSummary = host.IsAiConfigured
            ? AppLanguage.T("已配置 AI 服务 · 点击可重新领取智谱免费 Key", "AI configured · tap to switch to a free Zhipu key")
            : AppLanguage.T("智谱 GLM 标准 API · 免费额度一键验证", "Zhipu GLM standard API · quick free setup");
        _freeHeaderSummary.Text = freeSummary;
        _freeQuickSummary.Text = freeSummary;
        // 已配好 AI 后一级目录不再常驻免费引导大横幅，保留二级页入口供随时切换
        _freeQuickCard.IsVisible = !host.IsAiConfigured;

        _syncingSwitches = true;
        try
        {
            _starfieldSwitch.IsChecked = s.StarfieldEnabled;
            _ttsSwitch.IsChecked = s.TtsEnabled;
            _tasteLearningSwitch.IsChecked = host.ListeningProfile.Enabled;
            _chatLearningSwitch.IsChecked = host.ListeningProfile.ChatLearningEnabled;
            _autoCheckSwitch.IsChecked = s.AutoCheckUpdates;
        }
        finally
        {
            _syncingSwitches = false;
        }

#if !TUANRADIO_PUBLIC
        _neteaseLogoutBtn.IsVisible = !string.IsNullOrEmpty(host.Accounts.NeteaseCookie);
        _kugouLogoutBtn.IsVisible = !string.IsNullOrEmpty(host.Accounts.KugouCookie);
        var cookieSig = $"{host.Accounts.NeteaseCookie}\u0001{host.Accounts.KugouCookie}";
        if (!string.Equals(cookieSig, _accountCookieSignature, StringComparison.Ordinal))
        {
            _accountCookieSignature = cookieSig;
            if (!string.IsNullOrEmpty(host.Accounts.KugouCookie) && _kugouQrCts is null)
                _kugouStatusText.Text = AppLanguage.T("酷狗音乐：已登录", "Kugou Music: signed in");
            if (!string.IsNullOrEmpty(host.Accounts.NeteaseCookie) && _neteaseQrCts is null)
                _neteaseStatusText.Text = AppLanguage.T("网易云音乐：已登录", "NetEase Cloud Music: signed in");
            _ = RefreshAccountStatusAsync();
        }
#endif

        _versionText.Text = AppLanguage.T($"当前版本 {host.AppVersion}", $"Version {host.AppVersion}");
        _updateStatusText.Text = host.UpdateStatusText;
        var updateNotes = host.UpdateNotesText;
        _updateNotesText.Text = updateNotes;
        _updateNotesText.IsVisible = updateNotes.Length > 0;
        _openUpdatePageBtn.IsVisible = host.PendingUpdate is not null;
        // 下载中按钮藏起来，进度写在上面那一行
        _installUpdateBtn.IsVisible = host.PendingUpdate is not null
                                     && host.UpdateInstallState != AndroidUpdateInstallState.Downloading;
        _installUpdateBtn.Content = host.UpdateActionLabel;
        _redownloadUpdateBtn.IsVisible = host.PendingUpdate?.CanInstallInApp == true &&
            host.UpdateInstallState is AndroidUpdateInstallState.ReadyToInstall or AndroidUpdateInstallState.LaunchFailed;
        RefreshMusicSources(host);
        RefreshProfile(host);
        RefreshCharacters(host);
        RefreshGroupSummaries(host);
        RebuildPresetAndAccentChips();
    }

    // 「更新」按钮：下载、安装、去设置、重试都走这里
    private Task RunUpdateActionAsync()
        => _host is { } host ? UpdateAction.RunAsync(host, _overlay) : Task.CompletedTask;

    private void RefreshGroupSummaries(AndroidRadioHost host)
    {
        var s = host.SettingsStore.Current;

        var enabledSources = host.GetMusicSources().Count(item => item.Enabled);
        _sourcesPage.RowSummary.Text = AppLanguage.T(
            $"已开启 {enabledSources} 个音源",
            $"{enabledSources} active sources");

#if !TUANRADIO_PUBLIC
        var accounts = new List<string>();
        if (!string.IsNullOrEmpty(host.Accounts.NeteaseCookie))
            accounts.Add(AppLanguage.T("网易云", "NetEase"));
        if (!string.IsNullOrEmpty(host.Accounts.KugouCookie))
            accounts.Add(AppLanguage.T("酷狗", "Kugou"));
        _accountsPage.RowSummary.Text = accounts.Count > 0
            ? AppLanguage.T($"{string.Join(" / ", accounts)}已登录", $"{string.Join(" / ", accounts)} signed in")
            : AppLanguage.T("未登录音乐账号", "Not signed in");
#else
        _accountsPage.RowSummary.Text = AppLanguage.T("管理旧版本地凭据", "Manage previous local credentials");
#endif

        var preset = LlmProviderCatalog.FindPreset(s.LlmPresetId);
        var modelLabel = string.IsNullOrWhiteSpace(s.LlmModel)
            ? AppLanguage.T("未配置模型", "Not configured")
            : $"{preset?.DisplayName ?? s.LlmPresetId} · {s.LlmModel}";
        _aiHostPage.RowSummary.Text = s.TtsEnabled
            ? AppLanguage.T($"{host.Dj.DjName} · 语音播报开", $"{host.Dj.DjName} · Voice on")
            : AppLanguage.T($"{host.Dj.DjName} · 静音文字", $"{host.Dj.DjName} · Text only");
        _aiModelPage.RowSummary.Text = modelLabel;
        _llmHeaderSummary.Text = host.IsAiConfigured
            ? AppLanguage.T($"当前：{modelLabel} · 点击更换或调整", $"Active: {modelLabel} · tap to change")
            : AppLanguage.T("支持 OpenAI、DeepSeek、Claude、Gemini 等主流服务", "Supports OpenAI, DeepSeek, Claude, Gemini and more");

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
        _appearancePage.RowSummary.Text = $"{themeMode} · {accentName}";

        _profilePage.RowSummary.Text = host.ListeningProfile.Enabled
            ? AppLanguage.T("口味学习已开启", "Taste learning on")
            : AppLanguage.T("口味学习已关闭", "Taste learning off");

        _aboutPage.RowSummary.Text = host.PendingUpdate is { } pending
            ? AppLanguage.T($"v{host.AppVersion} · 新版本 {pending.LatestVersion}", $"v{host.AppVersion} · Update {pending.LatestVersion}")
            : $"v{host.AppVersion}";
    }

    private static bool IsAndroidSupportedLlmPreset(LlmPresetSpec preset)
        => preset.Endpoints.Any(ep => !string.Equals(ep.Protocol, "local", StringComparison.OrdinalIgnoreCase));

    private void SyncFormFromSettings(AndroidRadioHost host)
    {
        var s = host.SettingsStore.Current;
        var savedPreset = LlmProviderCatalog.FindPreset(s.LlmPresetId);
        if (savedPreset is not null && !IsAndroidSupportedLlmPreset(savedPreset))
        {
            _selectedPresetId = LlmProviderCatalog.FreeCloudPresetId;
            _selectedEndpointId = LlmProviderCatalog.FreeCloudEndpointId;
            _selectedProtocol = "openai";
            _baseUrlBox.Text = LlmProviderCatalog.FindEndpoint(
                LlmProviderCatalog.FindPreset(_selectedPresetId)!, _selectedEndpointId)?.BaseUrl ?? string.Empty;
            _modelBox.Text = LlmProviderCatalog.FreeCloudModelId;
        }
        else
        {
            _selectedPresetId = s.LlmPresetId;
            _selectedEndpointId = s.LlmEndpointId;
            _selectedProtocol = s.LlmProtocol;
            _baseUrlBox.Text = s.LlmBaseUrl;
            _modelBox.Text = s.LlmModel;
        }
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
            _presetRow.Children.Clear();
            foreach (var preset in LlmProviderCatalog.All.Where(IsAndroidSupportedLlmPreset))
            {
                var captured = preset;
                var isSelected = string.Equals(captured.Id, _selectedPresetId, StringComparison.OrdinalIgnoreCase);
                var label = captured.HasFreeModel
                    ? AppLanguage.T($"{captured.DisplayName} · 免费", $"{captured.DisplayName} · Free")
                    : captured.DisplayName;
                var btn = MakeChip(label, isSelected, () => SelectPreset(captured));
                _presetRow.Children.Add(btn);
            }

            _endpointRow.Children.Clear();
            _modelRow.Children.Clear();
            var activePreset = LlmProviderCatalog.FindPreset(_selectedPresetId);
            if (activePreset != null && IsAndroidSupportedLlmPreset(activePreset))
            {
                var cloudEndpoints = activePreset.Endpoints
                    .Where(ep => !string.Equals(ep.Protocol, "local", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var ep in cloudEndpoints)
                {
                    var capturedEp = ep;
                    var isSelected = string.Equals(capturedEp.Id, _selectedEndpointId, StringComparison.OrdinalIgnoreCase);
                    _endpointRow.Children.Add(MakeChip(capturedEp.DisplayName, isSelected, () => SelectEndpoint(activePreset, capturedEp)));
                }

                var activeEndpoint = cloudEndpoints.FirstOrDefault(ep => string.Equals(ep.Id, _selectedEndpointId, StringComparison.OrdinalIgnoreCase))
                                     ?? cloudEndpoints.FirstOrDefault();
                if (activeEndpoint != null)
                {
                    IReadOnlyList<string> models = _fetchedModels is { } fetched && typedModel.Length > 0 && !fetched.Contains(typedModel, StringComparer.OrdinalIgnoreCase)
                        ? [typedModel, .. fetched]
                        : _fetchedModels ?? activeEndpoint.Models;
                    foreach (var model in models.Take(_fetchedModels is null ? 6 : MaxFetchedModelChips))
                    {
                        var capturedModel = model;
                        var isFree = activeEndpoint.IsFreeModel(capturedModel);
                        var isSelected = string.Equals(typedModel, capturedModel, StringComparison.OrdinalIgnoreCase);
                        _modelRow.Children.Add(MakeChip(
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
        var activeSpectrumStyle = AndroidSpectrumStyles.Normalize(
            _host?.SettingsStore.Current.SpectrumStyle,
            AndroidSpectrumStyles.IsWinterPalette(activeAccent)
                ? AndroidSpectrumStyles.DefaultWinter
                : AndroidSpectrumStyles.DefaultRegular);
        var activeLanguageMode = LanguageModes.Normalize(_host?.SettingsStore.Current.LanguageMode);
        var appearanceSig = string.Join('\u0001',
            activeAccent, activeThemeMode, activeSpectrumStyle, activeLanguageMode,
            AppLanguage.Current, _palette.Key, _palette.IsDark.ToString());
        if (appearanceSig == _appearanceControlsSignature)
            return;
        _appearanceControlsSignature = appearanceSig;

        _spectrumStyleRow.Children.Clear();
        foreach (var style in RetroVisualStageView.SpectrumStyles)
        {
            var capturedStyle = style;
            var selected = string.Equals(capturedStyle, activeSpectrumStyle, StringComparison.OrdinalIgnoreCase);
            _spectrumStyleRow.Children.Add(MakeChip(
                RetroVisualStageView.GetSpectrumStyleLabel(capturedStyle),
                selected,
                () =>
                {
                    if (_host is { } h)
                        _ = h.UpdateAppearanceAsync(spectrumStyle: capturedStyle);
                }));
        }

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
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2
            };
            var swatchBtn = new Button
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Top,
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
        var ep = preset.Endpoints.FirstOrDefault(e => !string.Equals(e.Protocol, "local", StringComparison.OrdinalIgnoreCase));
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
                    SetFreeAiExpanded(false);
                    SetLlmAdvancedExpanded(false);
                    SyncFormFromSettings(host);
                    Refresh();
                    _overlay?.ShowToast(AppLanguage.T("AI DJ 已开启", "AI DJ enabled"));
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
        _llmSaveOnlyBtn.IsEnabled = false;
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
                {
                    SetLlmAdvancedExpanded(false);
                    Refresh();
                    _overlay?.ShowToast(AppLanguage.T("AI 模型配置已保存", "AI model saved"));
                }
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _llmTestSaveBtn.IsEnabled = true;
                _llmSaveOnlyBtn.IsEnabled = true;
            });
        }
    }

#if !TUANRADIO_PUBLIC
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
                Dispatcher.UIThread.Post(() =>
                {
                    _neteaseQrHintText.Text = AppLanguage.T("登录已超时，请重新点击登录。", "Sign-in timed out. Tap sign-in again.");
                    _neteaseQrActions.IsVisible = false;
                    _neteaseQrFrame.IsVisible = false;
                    SetNeteaseQrBitmap(null);
                });
            }
        }
        catch (Exception ex)
        {
            // 原话不进界面，异常类型记进诊断日志
            Serilog.Log.Warning("NetEase QR sign-in failed: {Error}", ex.GetType().Name);
            Dispatcher.UIThread.Post(() =>
            {
                _neteaseQrHintText.Text = AppLanguage.T("网易云登录异常，请检查网络后重试。", "NetEase sign-in failed. Check your network and try again.");
                _neteaseQrActions.IsVisible = false;
                _neteaseQrFrame.IsVisible = false;
                SetNeteaseQrBitmap(null);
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

    private void PromptLogoutNetease()
    {
        if (_overlay is null)
        {
            _ = LogoutNeteaseAsync();
            return;
        }
        _overlay.ShowConfirm(
            AppLanguage.T("退出网易云账号", "Sign out of NetEase"),
            AppLanguage.T("退出后将清除本机保存的网易云登录凭据。", "This removes your saved NetEase session from this device."),
            AppLanguage.T("退出登录", "Sign out"),
            () => _ = LogoutNeteaseAsync());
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
            _neteaseQrFrame.IsVisible = false;
            SetNeteaseQrBitmap(null);
            _overlay?.ShowToast(AppLanguage.T("已退出网易云账号", "Signed out of NetEase"));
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
        _kugouQrFrame.IsVisible = false;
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
                _kugouQrFrame.IsVisible = true;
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
                        _kugouQrFrame.IsVisible = false;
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
                        _kugouQrFrame.IsVisible = false;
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
                Dispatcher.UIThread.Post(() =>
                {
                    _kugouQrFrame.IsVisible = false;
                    SetKugouQrBitmap(null);
                    _kugouStatusText.Text = AppLanguage.T("登录已超时，请重新点击登录。", "Sign-in timed out. Tap sign-in again.");
                });
            }
        }
        catch (Exception ex)
        {
            // 原话不进界面，异常类型记进诊断日志
            Serilog.Log.Warning("Kugou QR sign-in failed: {Error}", ex.GetType().Name);
            Dispatcher.UIThread.Post(() =>
            {
                _kugouQrFrame.IsVisible = false;
                SetKugouQrBitmap(null);
                _kugouStatusText.Text = AppLanguage.T("酷狗登录异常，请检查网络后重试。", "Kugou sign-in failed. Check your network and try again.");
            });
        }
        finally
        {
            if (ReferenceEquals(_kugouQrCts, cts))
                _kugouQrCts = null;
        }
    }

    private void PromptLogoutKugou()
    {
        if (_overlay is null)
        {
            _ = LogoutKugouAsync();
            return;
        }
        _overlay.ShowConfirm(
            AppLanguage.T("退出酷狗账号", "Sign out of Kugou"),
            AppLanguage.T("退出后将清除本机保存的酷狗登录会话与歌单缓存。", "This removes your saved Kugou session and playlist cache from this device."),
            AppLanguage.T("退出登录", "Sign out"),
            () => _ = LogoutKugouAsync());
    }

    private async Task LogoutKugouAsync()
    {
        if (_host is not { } host)
            return;
        CancelKugouQrPolling();
        await host.Accounts.SetKugouCookieAsync(null);
        Dispatcher.UIThread.Post(() =>
        {
            _kugouQrFrame.IsVisible = false;
            SetKugouQrBitmap(null);
            _overlay?.ShowToast(AppLanguage.T("已退出酷狗账号", "Signed out of Kugou"));
            Refresh();
        });
        await RefreshAccountStatusAsync();
    }
#endif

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

        var sw = new SafeToggleSwitch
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

#if !TUANRADIO_PUBLIC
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
#endif

    private static bool LooksLikeApiKey(string text)
        => text.Length is >= 24 and <= 200 &&
           !text.Contains(' ') &&
           !text.Contains('\n') &&
           ApiKeyShapeRegex().IsMatch(text);

    private SettingsPage CreateSettingsPage(
        Func<string> titleFactory,
        Geometry iconGeometry,
        Color iconTint,
        params Control[] sections)
    {
        var icon = new PathIcon
        {
            Data = iconGeometry,
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var iconBadge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(11),
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon
        };

        var title = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        _labels.Register(() => title.Text = titleFactory());
        var summary = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var chevron = new PathIcon
        {
            Data = ChevronRightGeometry,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0)
        };

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { title, summary }
        };
        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 12,
            Children = { iconBadge, textStack, chevron }
        };
        Grid.SetColumn(iconBadge, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(chevron, 2);

        var rowBtn = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 13),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = rowGrid
        };

        var contentStack = new StackPanel
        {
            Spacing = 12,
            IsVisible = false
        };
        foreach (var section in sections)
            contentStack.Children.Add(section);

        var page = new SettingsPage
        {
            TitleFactory = titleFactory,
            RowTitle = title,
            RowSummary = summary,
            IconBadge = iconBadge,
            Icon = icon,
            IconTint = iconTint,
            Chevron = chevron,
            Row = rowBtn,
            Content = contentStack
        };
        rowBtn.Click += (_, _) => OpenSubpage(page);
        _pages.Add(page);
        return page;
    }

    private Border WrapDirectoryCard(IReadOnlyList<SettingsPage> pages)
    {
        var stack = new StackPanel { Spacing = 0 };
        for (var i = 0; i < pages.Count; i++)
        {
            if (i > 0)
            {
                var divider = new Border { Height = 1, Margin = new Thickness(62, 0, 14, 0) };
                _dividers.Add(divider);
                stack.Children.Add(divider);
            }
            stack.Children.Add(pages[i].Row);
        }

        return new Border
        {
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0, 4),
            ClipToBounds = true,
            Child = stack
        };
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

    private static Color DarkenForLightMode(Color c)
        => Color.FromArgb(c.A, (byte)(c.R * 0.78), (byte)(c.G * 0.78), (byte)(c.B * 0.78));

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
