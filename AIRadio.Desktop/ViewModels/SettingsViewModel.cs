using ReactiveUI;
using ReactiveUI.SourceGenerators;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia.Media;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ReactiveCommand = ReactiveUI.ReactiveCommand;

namespace AIRadio.Desktop.ViewModels;

/// <summary>国内/本地主流大模型快捷预置项。</summary>
public sealed class LlmPresetOption : ReactiveObject
{
    private bool _isSelected;
    private readonly IReadOnlyList<string>? _freeModelIds;

    public string Id { get; }
    public string DisplayName { get; }
    public string Provider { get; }
    public string BaseUrl { get; }
    public string DefaultModel { get; }
    /// <summary>该服务商预置下有官方定价页核实的免费模型。</summary>
    public bool HasFreeModel { get; }
    // 服务商芯片标注「含免费」而非「免费」，避免付费/套餐用户误以为整个服务商仅剩免费版
    public string FreeBadgeText => HasFreeModel ? AppLanguage.T("含免费", "Free tier") : string.Empty;
    /// <summary>悬停提示明确指明具体免费模型名与所在端点，无免费模型时为 null（不弹出空白 ToolTip）。</summary>
    public string? FreeBadgeTooltip => HasFreeModel && _freeModelIds is { Count: > 0 }
        ? AppLanguage.T(
            $"包含免费模型：{string.Join("、", _freeModelIds)}（在通用端点下可选）",
            $"Includes free model(s): {string.Join(", ", _freeModelIds)} (available under the Standard endpoint)")
        : null;

    public bool IsSelected
    {
        get => _isSelected;
        set => this.RaiseAndSetIfChanged(ref _isSelected, value);
    }

    public LlmPresetOption(
        string id,
        string displayName,
        string provider,
        string baseUrl,
        string defaultModel,
        bool isSelected = false,
        bool hasFreeModel = false,
        IReadOnlyList<string>? freeModelIds = null)
    {
        Id = id;
        DisplayName = displayName;
        Provider = provider;
        BaseUrl = baseUrl;
        DefaultModel = defaultModel;
        HasFreeModel = hasFreeModel;
        _freeModelIds = freeModelIds;
        _isSelected = isSelected;
    }
}

/// <summary>模型快速选择或列表枚举条目。</summary>
public sealed class LlmModelOption : ReactiveObject
{
    private bool _isSelected;

    public string ModelId { get; }
    public bool IsRemote { get; }
    /// <summary>官方定价页核实的免费模型（随当前端点的免费清单）。</summary>
    public bool IsFree { get; }
    public string FreeBadgeText => IsFree ? AppLanguage.T("免费", "Free") : string.Empty;
    // 语言切换时列表整体重建，计算属性无需单独变更通知
    public string SourceLabel => IsFree
        ? AppLanguage.T("免费", "Free")
        : IsRemote
            ? AppLanguage.T("远端", "Live")
            : AppLanguage.T("推荐", "Preset");

    public bool IsSelected
    {
        get => _isSelected;
        set => this.RaiseAndSetIfChanged(ref _isSelected, value);
    }

    public LlmModelOption(string modelId, bool isSelected = false, bool isRemote = false, bool isFree = false)
    {
        ModelId = modelId;
        _isSelected = isSelected;
        IsRemote = isRemote;
        IsFree = isFree;
    }
}

public sealed class MusicProviderOption : ReactiveObject
{
    private bool _enabled;
    private bool _needsQrLogin;
    public string Id { get; }
    public string DisplayName => AppLanguage.MusicSourceName(Id);
    public bool Enabled
    {
        get => _enabled;
        set => this.RaiseAndSetIfChanged(ref _enabled, value);
    }

    public bool NeedsQrLogin
    {
        get => _needsQrLogin;
        internal set
        {
            if (_needsQrLogin == value)
                return;
            _needsQrLogin = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(StatusBadge));
            this.RaisePropertyChanged(nameof(HasStatusBadge));
        }
    }

    public string StatusBadge => _needsQrLogin ? AppLanguage.T("需扫码", "QR required") : string.Empty;
    public bool HasStatusBadge => _needsQrLogin;

    public MusicProviderOption(string id, bool enabled)
    {
        Id = id;
        _enabled = enabled;
    }

    public void RefreshLanguage()
    {
        this.RaisePropertyChanged(nameof(DisplayName));
        this.RaisePropertyChanged(nameof(StatusBadge));
        this.RaisePropertyChanged(nameof(HasStatusBadge));
    }
}

/// <summary>「不爱听的歌」展示条目（Title/Artist 供移除回传，DisplayText 供列表渲染）。</summary>
public sealed record ProfileBlacklistItem(string Title, string Artist, string DisplayText);

/// <summary>设置页「版本与更新」按钮状态机阶段。</summary>
public enum UpdateActionPhase
{
    Check,
    Download,
    OpenReleasePage,
    RestartToApply
}

public partial class SettingsViewModel : ViewModelBase, IDisposable
{
#if TUANRADIO_SLIM_CORE
    public bool HasExperimentalProviders => false;
#else
    public bool HasExperimentalProviders => true;
#endif
    private const string LlmCredentialService = "llm";
    private const string LegacyMinimaxCredentialService = "minimax";
    private const string WebRemoteTokenCredentialService = "web-remote-token-v1";
    private static readonly HashSet<string> MigratedSecretDiskKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "web_remote_token"
    };
    private readonly ILLMService _llmService;
    private readonly ISecureStorage _secureStorage;
    private readonly string _settingsDir;
    private readonly string _settingsFile;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly object _uiSaveQueueLock = new();
    private bool _uiSaveRunning;
    private bool _uiSavePending;
    private Task _uiSaveTask = Task.CompletedTask;
    private readonly object _diskIoLock = new();
    private Task _inFlightDiskIoTask = Task.CompletedTask;
    private string? _persistedWebRemoteToken;
    private bool _webRemoteTokenDirty;
    private readonly IDisposable _selectedCharacterSub;
    private readonly IDisposable _selectedYtdlpBrowserSub;
    private readonly IDisposable _openSubsonicQualitySub;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private bool _isLoading;
    private readonly MusicAccountStore _accounts;
    private readonly NeteaseAccountService _neteaseAccount;
    private readonly KugouAccountService _kugouAccount;
    private readonly KugouVerificationService? _kugouVerification;
    private readonly IListeningProfileService? _listeningProfile;
    private readonly IRecommendationService? _recommendationService;
    private readonly IMusicSearchService? _musicSearch;
    private readonly OpenSubsonicProvider? _openSubsonic;
    private readonly AudiusProvider? _audius;
    private readonly JamendoProvider? _jamendo;
    private readonly SoundCloudProvider? _soundCloud;
    private readonly LocalLibraryProvider? _localLibrary;
    private readonly IWeatherService _weather;
    // 音色试听：合成与播放都复用生产链（null 时试听按钮静默无动作）
    private readonly ITtsService? _tts;
    private readonly IAudioService? _audio;
    private readonly IDisposable _weatherCitySearchSub;
    // 已落定地点的标准名（加载/点选/定位写入）：手输文本与它一致视为确认态，
    // 不弹联想不清坐标；改写为不同文本才触发搜索（节流回调晚于程序赋值，
    // 标志位拦不住，只能按内容判断）
    private string? _selectedWeatherPlaceName;
    // 语言切换/启动本地化改写 WeatherCity 时的一次性抑制值（非确认态也避免 300ms 节流回调清除坐标或弹联想）
    private string? _suppressedWeatherSearchText;
    // 联想请求代次：迟到的旧结果不覆盖新一轮输入
    private int _weatherSearchEpoch;
    // 语言本地化重查代次：不受 confirmed-city 节流自检干扰，只在用户清空/改输/再次切换语言/点选时作废
    private int _weatherRelocalizeEpoch;
    private Func<string>? _audiusStatusFactory;
    private Func<string>? _jamendoStatusFactory;
    private Func<string>? _soundCloudStatusFactory;
    private Func<string>? _openSubsonicStatusFactory;
    private NeteaseAccountSnapshot? _lastNeteaseSnapshot;
    private KugouAccountSnapshot? _lastKugouSnapshot;
    private readonly IDisposable _listenerProfileToggleSub;
    private readonly IDisposable _localModelSettingsSub;
    private readonly IDisposable _llmProfileSwapSub;
    private readonly IDisposable _llmWatermarkSub;
    private readonly IDisposable _llmEndpointSub;
    private readonly IDisposable _llmModelSelectionSub;
    private int _localModelsEpoch;
    private int _activeUserModelFetchEpoch;
    private CancellationTokenSource? _modelFetchCts;
    private bool _isSwappingLlm;
    private Func<string>? _modelFetchStatusFactory;
    private bool _loadingProfileToggle;
    private int _listenerProfileResetArmed;
    private int _resetArmVersion;
    private Func<string>? _sourceDiagnosticsFactory;
    private bool _kugouVerifyRunning;
    private bool _neteaseQrRunning;
    private bool _kugouQrRunning;
    private bool _loadingYtdlpBrowser;
    private bool _loadingOpenSubsonicQuality;
    private bool _loadingMusicSourcePolicy;
    private readonly IDisposable _musicSourcePolicySub;
    private bool _loadingThemeMode;
    private bool _syncingThemeMode;
    private readonly IDisposable? _themeModeSub;
    private readonly IDisposable? _isDarkModeSyncSub;
    private bool _loadingAccentPalette;
    private readonly IDisposable _accentPaletteSub;
    private readonly IDisposable _spectrumStyleTrackSub;
    private string _lastAppliedPaletteId = AccentPalettes.MintId;
    private string _regularSpectrumStyle = DefaultRegularSpectrumStyle;
    private string _winterSpectrumStyle = DefaultWinterSpectrumStyle;
    private bool _syncingSpectrumStyle;
    public const string DefaultRegularSpectrumStyle = "bars";
    public const string DefaultWinterSpectrumStyle = "aurora";
    public const string OffSpectrumStyle = "off";
    private bool _ytdlpCookieNoticeShown;
    private readonly IDisposable _selectedLanguageSub;
    public const int DefaultCuratedSetSize = 5;
    public const int MinCuratedSetSize = 2;
    public const int MaxCuratedSetSize = 10;
    public const int DefaultDjTransitionInterval = 4;
    public const int MinDjTransitionInterval = 0;
    public const int MaxDjTransitionInterval = 10;

    private bool _loadingCloseAction;
    private readonly IDisposable _closeActionSub;
    private bool _loadingCuratedSetSize;
    private readonly IDisposable _curatedSetSizeSub;
    private bool _loadingDjTransitionInterval;
    private readonly IDisposable _djTransitionIntervalSub;
    private bool _loadingWebRemote;
    private readonly IDisposable _webRemoteToggleSub;
    private readonly IDisposable _webRemoteTokenSub;
    // 常驻文案/选项列表随语言切换重建；静态事件必须持委托在 Dispose 退订
    private readonly Action _onLanguageChanged;
    private readonly EventHandler _onKugouCredentialChanged;
    private string? _lastCharacterSignature;
    private bool _lastSaveSucceeded;
    // 本会话是否完整跑完过一次设置加载（LoadCoreAsync try 尾部置位，异常中断会跳过）：
    // SaveAsync 据此拒绝在"从未加载/加载异常"状态下把 VM 默认值整体覆盖到盘上已有配置
    private bool _settingsStateLoaded;
    private Func<string>? _statusMessageFactory;
    private Func<string>? _neteaseAccountStatusFactory;
    private Func<string>? _kugouAccountStatusFactory;
    private Func<string>? _updateStatusFactory;
    private Func<string>? _voicePreviewStatusFactory;
    private readonly IAppUpdateService _appUpdate;
    // 打开外部链接的注入点：宿主可在构造时指定（默认调系统浏览器）；测试在构造后替换，
    // 避免界面用例真的弹出浏览器（同聊天区录音设备注入点的手法）
    internal Action<string> OpenExternalUrl { get; set; }
    private AppUpdateCheckResult? _pendingUpdate;
    private int _disposed;
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIRadio");

    /// <summary>应用真实使用的用户配置路径；仅生产组合根允许落在这里，测试必须显式传临时路径。</summary>
    public static readonly string DefaultSettingsFile = Path.Combine(SettingsDir, "settings.json");

    // Per-character overrides: character id → (voiceId, personalityPrompt)
    private readonly Dictionary<string, (string VoiceId, string Personality)> _overrides = new();
    // Per-character built-in Edge prosody overrides: character id → (pitchHz, ratePct)
    private readonly Dictionary<string, (int PitchHz, int RatePct)> _voiceProsodyOverrides = new(StringComparer.OrdinalIgnoreCase);

    [Reactive] public partial string ApiKey { get; set; } = string.Empty;
    [Reactive] public partial string SelectedProvider { get; set; } = "openai";
    [Reactive] public partial string BaseUrl { get; set; } = string.Empty;
    /// <summary>Base URL 输入框水印：显示当前服务的内置默认地址（留空即用它）。</summary>
    [Reactive] public partial string BaseUrlWatermark { get; private set; } = string.Empty;
    /// <summary>模型名输入框水印：按服务给示例；本地模型提示输入任意字符可弹出列表（纯点击不弹）。</summary>
    [Reactive] public partial string ModelWatermark { get; private set; } = string.Empty;
    [Reactive] public partial string Model { get; set; } = string.Empty;
    /// <summary>本地模型不需要 API Key：选中时隐藏 Key 输入框（判定与 RequiresApiKey 同源）。</summary>
    [Reactive] public partial bool LlmNeedsApiKey { get; set; } = true;




    /// <summary>单个 LLM 服务的独立配置档案；ApiKey 是会话缓存，跨会话权威来源=凭据管理器专槽。</summary>
    private sealed class LlmProfile
    {
        public string BaseUrl { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string ApiKey { get; set; } = string.Empty;
    }

    /// <summary>单个预设服务商的独立配置档案（记住端点、协议、地址、模型与会话 Key）。</summary>
    private sealed record LlmPresetProfile(
        string EndpointId,
        string Provider,
        string BaseUrl,
        string Model,
        string ApiKey);

    // llm_profiles 键白名单（服务 Id 与下拉三选项一致；未知键丢弃防 NormalizeProvider
    // 兜底把手编/未来版本的键并进 openai 档案）
    private static readonly string[] LlmProfileKeys = { "openai", "anthropic", "local" };
    // WindowsSecureStorage blob 上限 2560 字节（Unicode 编码即 2 字节/字符）
    private const int MaxLlmKeyLength = 1280;
    // 每服务档案：不可变字典整体换新（COW）——切换处理器在 _saveGate 外修改、保存序列化
    // 在 Task.Run 内枚举，引用整体替换避免并发枚举异常；ApiKey 不进 json 只进凭据专槽
    private Dictionary<string, LlmProfile> _llmProfiles = new();
    private Dictionary<string, LlmPresetProfile> _llmPresetProfiles = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _llmPresetDomainKeys = new(StringComparer.OrdinalIgnoreCase);
    // 当前字段内容归属的服务（切换处理器与 LoadCoreAsync 尾部双点维护）
    private string _lastProvider = "openai";

    /// <summary>当前选中的服务商预设 Id（"custom" 表示纯自定义模式）。</summary>
    [Reactive] public partial string ActivePresetId { get; set; } = LlmProviderCatalog.CustomId;
    /// <summary>当前预设服务商下可选的接口端点列表（OpenAI 兼容 / Anthropic 兼容 / Coding Plan 等）。</summary>
    [Reactive] public partial List<VoiceOption> PresetEndpoints { get; set; } = new();
    /// <summary>当前预设服务商下选中的端点 Id。</summary>
    [Reactive] public partial string SelectedEndpointId { get; set; } = string.Empty;
    [Reactive] public partial bool HasMultiplePresetEndpoints { get; private set; }
    [Reactive] public partial string EndpointHint { get; private set; } = string.Empty;
    [Reactive] public partial bool HasEndpointHint { get; private set; }
    [Reactive] public partial string ActiveKeyPageUrl { get; private set; } = string.Empty;
    [Reactive] public partial bool HasActiveKeyPageUrl { get; private set; }
    [Reactive] public partial string KeyPageLinkText { get; private set; } = string.Empty;

    /// <summary>远端/本机拉取到的模型列表（保留兼容既有调用方与单测）。</summary>
    [Reactive] public partial List<string> LocalModels { get; set; } = new();
    /// <summary>合并远端拉取与当前预设推荐模型后的去重模型名列表。</summary>
    [Reactive] public partial List<string> AvailableModels { get; set; } = new();
    /// <summary>供模型选择器弹层展示的模型条目列表。</summary>
    [Reactive] public partial List<LlmModelOption> AvailableModelOptions { get; set; } = new();
    /// <summary>供模型输入区下方快捷点选的推荐/可用模型芯片列表。</summary>
    [Reactive] public partial List<LlmModelOption> QuickModelOptions { get; set; } = new();
    [Reactive] public partial bool HasAvailableModels { get; private set; }
    [Reactive] public partial bool HasQuickModelOptions { get; private set; }
    [Reactive] public partial bool IsFetchingModels { get; private set; }
    [Reactive] public partial string RefreshModelsButtonText { get; private set; } = AppLanguage.T("拉取模型", "Fetch models");
    [Reactive] public partial string ModelFetchStatus { get; private set; } = string.Empty;
    [Reactive] public partial bool HasModelFetchStatus { get; private set; }
    [Reactive] public partial string StatusMessage { get; set; } = string.Empty;
    [Reactive] public partial bool IsTesting { get; set; }
    [Reactive] public partial string TestConnectionButtonText { get; set; } = AppLanguage.T("测试连接", "Test");
    [Reactive] public partial bool TtsEnabled { get; set; } = true;
    [Reactive] public partial bool IsDarkMode { get; set; } = true;
    [Reactive] public partial string SelectedThemeMode { get; set; } = ThemeModes.Dark;
    [Reactive] public partial bool EnableStarfield { get; set; } = true;
    [Reactive] public partial string SelectedSpectrumStyle { get; set; } = "bars";
    [Reactive] public partial bool CompactModeTopmost { get; set; } = true;
    [Reactive] public partial bool CompactShowLyrics { get; set; } = true;
    [Reactive] public partial string CloseAction { get; set; } = "tray";
    [Reactive] public partial bool HasPromptedCloseAction { get; set; } = false;
    /// <summary>用户点 × 关掉过状态栏的「免费开启」提示；配置成功后自动清除，之后再变为未配置会重新提示。</summary>
    [Reactive] public partial bool AiSetupPromptDismissed { get; set; } = false;
    /// <summary>
    /// 当前的大模型配置用的是播放器自己拉起的本地运行时（而不是用户自己装的 Ollama）。
    /// 应用启动时据此把运行时拉起来；退出时停掉它。
    /// </summary>
    [Reactive] public partial bool OllamaManagedRuntime { get; set; }
    [Reactive] public partial bool RadioSoundFxEnabled { get; set; } = true;
    /// <summary>DJ 默认编排歌单首数（2..10，默认 5）：供聊天多曲编排与设置页双向同步。</summary>
    [Reactive] public partial int CuratedSetSize { get; set; } = DefaultCuratedSetSize;
    /// <summary>DJ 自动串场频率（0=关闭自动串场，1..10=每 N 首自动串场一次，默认 4）。</summary>
    [Reactive] public partial int DjTransitionInterval { get; set; } = DefaultDjTransitionInterval;
    [Reactive] public partial bool SleepTimerCloseApp { get; set; }
    [Reactive] public partial float PodcastPlaybackRate { get; set; } = 1.0f;
    [Reactive] public partial string RepeatMode { get; set; } = "radio";
    [Reactive] public partial bool IsShuffled { get; set; }
    [Reactive] public partial bool StartInCompactMode { get; set; }
    [Reactive] public partial bool ShowLyricsInStage { get; set; }
    [Reactive] public partial bool ListenerProfileEnabled { get; set; } = true;
    [Reactive] public partial bool WebRemoteEnabled { get; set; }
    [Reactive] public partial int WebRemotePort { get; set; } = Services.WebRemote.LanAddressResolver.DefaultPort;
    [Reactive] public partial string WebRemotePortText { get; set; } = "37260";
    [Reactive] public partial string WebRemoteToken { get; set; } = string.Empty;
    // 天气城市：留空时按 IP 自动定位（见 WeatherService）
    [Reactive] public partial string WeatherCity { get; set; } = string.Empty;
    /// <summary>已选地点纬度：点选候选/定位写入，手输城市名清空（回退 geocoding）。</summary>
    [Reactive] public partial double? WeatherLatitude { get; private set; }
    /// <summary>已选地点经度：与 WeatherLatitude 成对。</summary>
    [Reactive] public partial double? WeatherLongitude { get; private set; }
    /// <summary>城市搜索联想候选（手输触发，点选后清空）。</summary>
    [Reactive] public partial IReadOnlyList<GeoPlace> WeatherCitySuggestions { get; private set; }
        = Array.Empty<GeoPlace>();
    /// <summary>手输搜索完成且零匹配（文本非空、未落定）。</summary>
    [Reactive] public partial bool WeatherCityNoMatch { get; private set; }
    /// <summary>城市搜索网络失败（可重试）。</summary>
    [Reactive] public partial bool WeatherCitySearchFailed { get; private set; }
    /// <summary>定位按钮运行态（防重入）。</summary>
    [Reactive] public partial bool IsWeatherLocating { get; private set; }
    [Reactive] public partial string OpenSubsonicServerUrl { get; set; } = string.Empty;
    [Reactive] public partial string OpenSubsonicUsername { get; set; } = string.Empty;
    [Reactive] public partial string OpenSubsonicPassword { get; set; } = string.Empty;
    [Reactive] public partial string OpenSubsonicStatus { get; set; } = string.Empty;
    [Reactive] public partial string SelectedOpenSubsonicQuality { get; set; } = "auto";
    [Reactive] public partial string SelectedMusicSourcePolicy { get; set; } = "coverage";
    [Reactive] public partial string SelectedAccentPalette { get; set; } = AccentPalettes.MintId;
    [Reactive] public partial bool IsConnectingOpenSubsonic { get; set; }
    /// <summary>私有曲库区块折叠态：永远默认折叠（不随配置变化），设置弹层每次打开时重置。</summary>
    [Reactive] public partial bool IsOpenSubsonicExpanded { get; set; }
    /// <summary>Audius 区块折叠态：同私有曲库（零配置即用，Key 是可选增强），永远默认折叠。</summary>
    [Reactive] public partial bool IsAudiusExpanded { get; set; }
    /// <summary>Jamendo 区块折叠态：同私有曲库（需填写 Client ID 后启用），永远默认折叠。</summary>
    [Reactive] public partial bool IsJamendoExpanded { get; set; }
    /// <summary>SoundCloud 区块折叠态：同私有曲库（需填写 Client ID 与 Client Secret 后启用），永远默认折叠。</summary>
    [Reactive] public partial bool IsSoundCloudExpanded { get; set; }
    /// <summary>YouTube(yt-dlp) 区块折叠态：同私有曲库（国内默认不可达，登录态是高级配置），永远默认折叠。</summary>
    [Reactive] public partial bool IsYtdlpExpanded { get; set; }
    [Reactive] public partial string AudiusApiKeyInput { get; set; } = string.Empty;
    [Reactive] public partial string AudiusStatus { get; set; } = string.Empty;
    [Reactive] public partial string JamendoClientIdInput { get; set; } = string.Empty;
    [Reactive] public partial string JamendoStatus { get; set; } = string.Empty;
    [Reactive] public partial string SoundCloudClientIdInput { get; set; } = string.Empty;
    [Reactive] public partial string SoundCloudClientSecretInput { get; set; } = string.Empty;
    [Reactive] public partial string SoundCloudStatus { get; set; } = string.Empty;
    // 清除画像的二次确认态：首次点击进入确认，5 秒内再点执行
    [Reactive] public partial string ResetProfileButtonText { get; set; } = AppLanguage.T("清除收听画像", "Clear listening profile");
    // 「DJ 对你的印象」展示卡（数据源 GetSnapshot 现算，四态见 RefreshProfileCard）
    [Reactive] public partial bool ProfileHasCard { get; set; }
    [Reactive] public partial string ProfileEmptyHint { get; set; } = string.Empty;
    [Reactive] public partial bool ProfileHasDigest { get; set; }
    [Reactive] public partial string ProfileDigestText { get; set; } = string.Empty;
    [Reactive] public partial string ProfileDigestMeta { get; set; } = string.Empty;
    [Reactive] public partial bool ProfileHasStyleTags { get; set; }
    // 标签/特质列表必须整体换新 List 实例（同黑名单条目：就地 Clear+AddRange 绑定不刷新）
    [Reactive] public partial List<string> ProfileStyleTagItems { get; set; } = new();
    [Reactive] public partial bool ProfileHasPersonaTraits { get; set; }
    [Reactive] public partial List<string> ProfilePersonaTraitItems { get; set; } = new();
    [Reactive] public partial bool ProfileHasLanguageMix { get; set; }
    [Reactive] public partial string ProfileLanguageMixText { get; set; } = string.Empty;
    [Reactive] public partial bool ProfileHasTimeBandPreferences { get; set; }
    [Reactive] public partial string ProfileTimeBandSummaryText { get; set; } = string.Empty;
    [Reactive] public partial bool ProfileHasImpression { get; set; }
    [Reactive] public partial string ProfileImpressionText { get; set; } = string.Empty;
    [Reactive] public partial string ProfileImpressionMeta { get; set; } = string.Empty;
    [Reactive] public partial bool ProfileHasImpressionTraits { get; set; }
    [Reactive] public partial List<string> ProfileImpressionTraitItems { get; set; } = new();
    [Reactive] public partial bool ProfileHasTopArtists { get; set; }
    [Reactive] public partial string ProfileTopArtistsText { get; set; } = string.Empty;
    // 行内只列歌手名，收听次数收进 Tooltip（印象优先：卡片不是数据报表）
    [Reactive] public partial string ProfileTopArtistsDetail { get; set; } = string.Empty;
    [Reactive] public partial bool ProfileHasAvoidArtists { get; set; }
    [Reactive] public partial string ProfileAvoidArtistsText { get; set; } = string.Empty;
    [Reactive] public partial bool ProfileHasBlacklist { get; set; }
    // 重新归纳执行中（禁用按钮，canExecute 与 IsEnabled 双保险同 DiagnoseSources）
    [Reactive] public partial bool IsRegeneratingDigest { get; set; }
    // 黑名单条目必须整体换新 List 实例（同 MusicProviders：就地 Clear+AddRange 绑定不刷新）
    [Reactive] public partial List<ProfileBlacklistItem> ProfileBlacklistItems { get; set; } = new();
    // 音源逐源连接诊断结果（随语言切换重建）
    [Reactive] public partial string SourceDiagnosticsText { get; set; } = string.Empty;
    [Reactive] public partial bool IsDiagnosingSources { get; set; }
    [Reactive] public partial string DiagnoseSourcesButtonText { get; set; } = AppLanguage.T("音源连接诊断", "Diagnose music sources");
    [Reactive] public partial string SpeechMixMode { get; set; } = "duck";
    [Reactive] public partial string SelectedLanguage { get; set; } = "zh"; // "zh" or "en"

    // 设置页侧边导航当前页：0=AI 服务, 1=音乐音源, 2=主播与语音, 3=外观与通用, 4=收听画像。
    // 瞬态 UI 状态，不持久化到 settings.json。
    [Reactive] public partial int TabIndex { get; set; }

    // 音源账号（网易扫码/酷狗扫码/yt-dlp cookies）
    [Reactive] public partial string NeteaseAccountStatus { get; set; } = FormatNeteaseSignedOutStatus();
    [Reactive] public partial IImage? NeteaseQrImage { get; set; }
    [Reactive] public partial bool IsNeteaseQrVisible { get; set; }
    [Reactive] public partial string KugouAccountStatus { get; set; } = FormatKugouSignedOutStatus();
    [Reactive] public partial IImage? KugouQrImage { get; set; }
    [Reactive] public partial bool IsKugouQrVisible { get; set; }
    [Reactive] public partial VoiceOption? SelectedYtdlpBrowser { get; set; }
    // 首次启用浏览器 Cookies 的隐私提示（每次会话提示一次）
    [Reactive] public partial string YtdlpCookieNotice { get; set; } = string.Empty;
    [Reactive] public partial bool IsYtdlpCookieNoticeVisible { get; set; }

    // Character customization（每实例独立副本，避免静态 Presets 的 PropertyChanged 跨窗口/跨线程泄漏到已释放视图）
    public ObservableCollection<CharacterProfile> Characters { get; } = new(CharacterProfile.CreatePresets());
    /// <summary>当前电台生效的 DJ 主播 ID（持久化到 settings.json；设置页下拉 SelectedCharacter 仅在显式保存时提交至此）。</summary>
    [Reactive] public partial string SelectedCharacterId { get; set; } = CharacterProfile.Presets[0].Id;
    [Reactive] public partial CharacterProfile? SelectedCharacter { get; set; }
    [Reactive] public partial VoiceOption? CharacterVoice { get; set; }
    [Reactive] public partial string CharacterPersonality { get; set; } = string.Empty;

    // 依赖语言的选项列表：语言切换时整体换新实例。
    // 不能就地 Clear+AddRange：绑定重读到同一 List 实例会被 Avalonia 按相等性去重，
    // ItemsSource 不会重新赋值，下拉项将停留旧语言。
    [Reactive] public partial List<VoiceOption> Voices { get; set; } = new();

    /// <summary>音色试听运行态（防重入，canExecute 联动禁用按钮）。</summary>
    [Reactive] public partial bool IsPreviewingVoice { get; private set; }
    /// <summary>音色试听失败提示；成功或未试听为空。空文本的 TextBlock 仍占一行字高
    /// （Avalonia 空串建空文本行），与同页音源诊断状态行先例一致。</summary>
    [Reactive] public partial string VoicePreviewStatus { get; private set; } = string.Empty;

    // 语言名按 i18n 惯例保留母语写法，不随界面语言重建
    public List<VoiceOption> Languages { get; } = new()
    {
        new() { Id = "zh", DisplayName = "中文" },
        new() { Id = "en", DisplayName = "English" },
    };

    [Reactive] public partial List<LlmPresetOption> LlmPresets { get; set; } = new();
    public ReactiveCommand<string, Unit> ApplyLlmPresetCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshModelsCommand { get; }
    public ReactiveCommand<string, Unit> SelectModelCommand { get; }

    [Reactive] public partial List<VoiceOption> LlmProviders { get; set; } = new();

    [Reactive] public partial List<VoiceOption> SpeechMixModes { get; set; } = new();
    [Reactive] public partial List<VoiceOption> CuratedSetSizeOptions { get; set; } = new();
    [Reactive] public partial List<VoiceOption> DjTransitionIntervalOptions { get; set; } = new();

    public string CuratedSetSizeId
    {
        get => NormalizeCuratedSetSize(CuratedSetSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                CuratedSetSize = NormalizeCuratedSetSize(parsed);
        }
    }

    public string DjTransitionIntervalId
    {
        get => NormalizeDjTransitionInterval(DjTransitionInterval).ToString(System.Globalization.CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                DjTransitionInterval = NormalizeDjTransitionInterval(parsed);
        }
    }

    [Reactive] public partial List<VoiceOption> SpectrumStyles { get; set; } = new();

    [Reactive] public partial List<VoiceOption> YtdlpBrowsers { get; set; } = new();
    [Reactive] public partial List<MusicProviderOption> MusicProviders { get; set; } = new();
    [Reactive] public partial List<VoiceOption> OpenSubsonicQualities { get; set; } = new();
    [Reactive] public partial List<VoiceOption> MusicSourcePolicies { get; set; } = new();
    [Reactive] public partial List<VoiceOption> ThemeModeOptions { get; set; } = new();
    [Reactive] public partial List<VoiceOption> AccentPaletteOptions { get; set; } = new();
    [Reactive] public partial List<VoiceOption> CloseActionOptions { get; set; } = new();

    // 版本与更新状态
    [Reactive] public partial string AppVersionText { get; private set; } = string.Empty;
    [Reactive] public partial string UpdateActionButtonText { get; private set; } = string.Empty;
    [Reactive] public partial string UpdateStatusText { get; private set; } = string.Empty;
    [Reactive] public partial bool IsUpdateBusy { get; private set; }
    [Reactive] public partial bool IsUpdateDownloading { get; private set; }
    [Reactive] public partial int UpdateDownloadPercent { get; private set; }
    [Reactive] public partial UpdateActionPhase UpdatePhase { get; private set; } = UpdateActionPhase.Check;

    public ReactiveCommand<Unit, Unit> TestConnectionCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenActiveKeyPageCommand { get; }
    public ReactiveCommand<Unit, Unit> UpdateActionCommand { get; }
    // 音色试听：合成走与 DJ 开口同链的风格 Id 映射，播放走真实 TTS 通道（听到即所得）
    public ReactiveCommand<Unit, Unit> PreviewVoiceCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetListenerProfileCommand { get; }
    public ReactiveCommand<ProfileBlacklistItem, Unit> RemoveBlacklistItemCommand { get; }
    public ReactiveCommand<Unit, Unit> RegenerateDigestCommand { get; }
    public ReactiveCommand<Unit, Unit> DiagnoseSourcesCommand { get; }
    public ReactiveCommand<Unit, Unit> ConnectOpenSubsonicCommand { get; }
    public ReactiveCommand<Unit, Unit> DisconnectOpenSubsonicCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveAudiusApiKeyCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearAudiusApiKeyCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveJamendoClientIdCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearJamendoClientIdCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveSoundCloudCredentialsCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearSoundCloudCredentialsCommand { get; }
    public ReactiveCommand<GeoPlace, Unit> SelectWeatherCityCommand { get; }
    public ReactiveCommand<Unit, Unit> LocateWeatherCityCommand { get; }
    public ReactiveCommand<Unit, Unit> NeteaseQrLoginCommand { get; }
    public ReactiveCommand<Unit, Unit> NeteaseLogoutCommand { get; }
    public ReactiveCommand<Unit, Unit> KugouQrLoginCommand { get; }
    public ReactiveCommand<Unit, Unit> KugouLogoutCommand { get; }
    public ReactiveCommand<Unit, Unit> KugouVerifyCommand { get; }

    // 设置页侧边导航切页命令（同 PlaylistViewModel.ShowPlaylistCommand 族的无参切 tab 模式）
    public ReactiveCommand<Unit, Unit> ShowAiTabCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowMusicTabCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowHostTabCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowAppearanceTabCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowProfileTabCommand { get; }

    // 主题/简洁模式等无关 UI 状态的自动保存：不写 LLM 配置、不动凭据，
    // 磁盘上已有的 llm_* 字段原样保留
    public ReactiveCommand<Unit, Unit> SaveUiStateCommand { get; }

    // Notify MainWindow when character settings change so it can re-apply
    public event Action? CharacterSettingsChanged;

    public SettingsViewModel(
        ILLMService llmService,
        ISecureStorage secureStorage,
        string settingsFile,
        MusicAccountStore? accountStore = null,
        System.Net.Http.HttpClient? httpClient = null,
        KugouVerificationService? kugouVerification = null,
        IListeningProfileService? listeningProfile = null,
        IMusicSearchService? musicSearch = null,
        OpenSubsonicProvider? openSubsonic = null,
        AudiusProvider? audius = null,
        IRecommendationService? recommendationService = null,
        IWeatherService? weatherService = null,
        ITtsService? ttsService = null,
        IAudioService? audioService = null,
        IAppUpdateService? appUpdateService = null,
        Action<string>? openExternalUrl = null,
        JamendoProvider? jamendo = null,
        SoundCloudProvider? soundCloud = null,
        LocalLibraryProvider? localLibrary = null,
        ICustomCharacterStore? customCharacterStore = null)
    {
        _llmService = llmService;
        _secureStorage = secureStorage;
        _settingsFile = settingsFile;
        _settingsDir = Path.GetDirectoryName(_settingsFile) ?? SettingsDir;
        _accounts = accountStore ?? new MusicAccountStore(secureStorage);
        var http = httpClient ?? new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _weather = weatherService ?? new WeatherService(http);
        _neteaseAccount = new NeteaseAccountService(http);
        _kugouAccount = new KugouAccountService(http);
        _kugouVerification = kugouVerification;
        _listeningProfile = listeningProfile;
        _recommendationService = recommendationService;
        _musicSearch = musicSearch;
        _openSubsonic = openSubsonic;
        _audius = audius;
        _jamendo = jamendo;
        _soundCloud = soundCloud;
        _localLibrary = localLibrary;
        _tts = ttsService;
        _audio = audioService;
        _appUpdate = appUpdateService ?? new AppUpdateService(http);
        OpenExternalUrl = openExternalUrl ?? OpenExternalUrlSafe;
        InitializeCustomCharacters(customCharacterStore);
        RefreshUpdateTexts();
        SetNeteaseAccountStatus(FormatNeteaseSignedOutStatus);
        SetKugouAccountStatus(FormatKugouSignedOutStatus);
        _onKugouCredentialChanged = (_, _) => RunOnUiThread(RefreshMusicProviderBadges);
        _accounts.KugouCredentialChanged += _onKugouCredentialChanged;

        TestConnectionCommand = ReactiveCommand.CreateFromTask(TestConnectionAsync);
        OpenActiveKeyPageCommand = ReactiveCommand.Create(() =>
        {
            if (!string.IsNullOrWhiteSpace(ActiveKeyPageUrl))
                OpenExternalUrl(ActiveKeyPageUrl);
        });
        UpdateActionCommand = ReactiveCommand.CreateFromTask(
            ExecuteUpdateActionAsync,
            this.WhenAnyValue(x => x.IsUpdateBusy).Select(busy => !busy));
        PreviewVoiceCommand = ReactiveCommand.CreateFromTask(
            PreviewVoiceAsync,
            this.WhenAnyValue(x => x.IsPreviewingVoice).Select(running => !running));
        SaveCommand = ReactiveCommand.CreateFromTask(() => SaveAsync());
        ResetListenerProfileCommand = ReactiveCommand.Create(ResetListenerProfile);
        RemoveBlacklistItemCommand = ReactiveCommand.Create<ProfileBlacklistItem>(RemoveBlacklistItem);
        RegenerateDigestCommand = ReactiveCommand.CreateFromTask(
            RegenerateDigestAsync,
            this.WhenAnyValue(x => x.IsRegeneratingDigest).Select(running => !running));
        DiagnoseSourcesCommand = ReactiveCommand.CreateFromTask(
            DiagnoseSourcesAsync,
            this.WhenAnyValue(x => x.IsDiagnosingSources).Select(running => !running));
        ConnectOpenSubsonicCommand = ReactiveCommand.CreateFromTask(ConnectOpenSubsonicAsync);
        DisconnectOpenSubsonicCommand = ReactiveCommand.Create(DisconnectOpenSubsonic);
        SaveAudiusApiKeyCommand = ReactiveCommand.CreateFromTask(SaveAudiusApiKeyAsync);
        ClearAudiusApiKeyCommand = ReactiveCommand.Create(ClearAudiusApiKey);
        SaveJamendoClientIdCommand = ReactiveCommand.CreateFromTask(SaveJamendoClientIdAsync);
        ClearJamendoClientIdCommand = ReactiveCommand.Create(ClearJamendoClientId);
        SaveSoundCloudCredentialsCommand = ReactiveCommand.CreateFromTask(SaveSoundCloudCredentialsAsync);
        ClearSoundCloudCredentialsCommand = ReactiveCommand.Create(ClearSoundCloudCredentials);
        SelectWeatherCityCommand = ReactiveCommand.Create<GeoPlace>(SelectWeatherCity);
        LocateWeatherCityCommand = ReactiveCommand.CreateFromTask(
            LocateWeatherCityAsync,
            this.WhenAnyValue(x => x.IsWeatherLocating).Select(running => !running));

        // 天气城市联想：手输节流后搜 geocoding 候选；程序赋值（点选/定位/加载）靠
        // _selectedWeatherPlaceName 内容守卫兜住（节流回调晚于程序赋值，标志位拦不住）
        _weatherCitySearchSub = this.WhenAnyValue(x => x.WeatherCity)
            .Skip(1)
            .Throttle(TimeSpan.FromMilliseconds(300), RxApp.TaskpoolScheduler)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(text => _ = HandleWeatherCityTypedAsync(text));

        // 切换服务=换档案：当前字段存回旧服务、载入新服务自己的 Key/地址/模型。
        // 只改表单字段不触碰运行中服务配置（ConfigureLlm 仅发生在保存/测试连接，
        // 电台可能正在播）；加载期赋值被 _isLoading 屏蔽，归属对齐由 LoadCoreAsync
        // 尾部和解负责。订阅顺序相对 _localModelSettingsSub 无约束：本地模型枚举的
        // 代次入口预递增（RefreshLocalModelsAsync 首行）会作废切换引发的旧端点枚举。
        _llmProfileSwapSub = this.WhenAnyValue(x => x.SelectedProvider)
            .Skip(1)
            .Subscribe(provider =>
            {
                if (_isLoading || _isSwappingLlm)
                    return;
                var to = NormalizeProvider(provider);
                if (to == _lastProvider)
                    return;
                HandleProviderChanged(to);
            });

        _llmEndpointSub = this.WhenAnyValue(x => x.SelectedEndpointId)
            .Skip(1)
            .Subscribe(endpointId =>
            {
                if (_isLoading || _isSwappingLlm || string.IsNullOrWhiteSpace(endpointId))
                    return;
                var activeSpec = LlmProviderCatalog.FindPreset(ActivePresetId);
                if (activeSpec == null || activeSpec.IsCustom)
                    return;
                var endpoint = LlmProviderCatalog.FindEndpoint(activeSpec, endpointId);
                if (endpoint == null)
                    return;
                ApplyPresetEndpointCore(activeSpec, endpoint);
            });

        _llmModelSelectionSub = this.WhenAnyValue(x => x.Model)
            .Skip(1)
            .Subscribe(_ => UpdateSelectedModelFlags());

        // provider/地址/Key 任一变化即清空旧候选并作废在途结果（云端模型列表经
        // Bearer/x-api-key 鉴权，Key 从档案回填晚到也要重拉）；防抖，避免逐字输入
        // 地址/Key 时打出一串 HTTP 请求。加载期赋值被屏蔽，LoadCoreAsync 尾部显式补拉一次。
        _localModelSettingsSub = this.WhenAnyValue(x => x.SelectedProvider, x => x.BaseUrl, x => x.ApiKey)
            .Skip(1)
            .Subscribe(settings =>
            {
                if (_isLoading || _isSwappingLlm)
                    return;
                LocalModels = new();
                ClearModelFetchStatus();
                RebuildModelChoices();
                _ = RefreshLocalModelsAsync(debounce: true);
            });

        // 水印纯展示、只随服务走：无加载守卫（幂等赋值），语言切换由
        // RebuildLocalizedOptionLists 内的重算兜底
        _llmWatermarkSub = this.WhenAnyValue(x => x.SelectedProvider)
            .Subscribe(_ =>
            {
                UpdateBaseUrlWatermark();
                UpdateModelWatermark();
            });

        // 主题/简洁模式等无关 UI 状态的自动保存：不写 LLM 配置、不动凭据，
        // 磁盘上已有的 llm_* 字段原样保留；即发即弃触发请优先调用 RequestUiStateSave() 以合并连续请求
        SaveUiStateCommand = ReactiveCommand.CreateFromTask(() => SaveAsync(persistLlmFields: false));

        // Skip(1)：避免构造/加载赋值触发自动保存；加载期赋值由 _loadingProfileToggle 屏蔽
        _listenerProfileToggleSub = this.WhenAnyValue(x => x.ListenerProfileEnabled)
            .Skip(1)
            .Subscribe(enabled =>
            {
                if (_loadingProfileToggle)
                    return;
                if (_listeningProfile != null)
                    _listeningProfile.Enabled = enabled;
                RefreshProfileCard();
                RequestUiStateSave();
            });
        _webRemoteToggleSub = this.WhenAnyValue(x => x.WebRemoteEnabled)
            .Skip(1)
            .Subscribe(enabled =>
            {
                if (_loadingWebRemote)
                    return;
                _ = enabled;
                RequestUiStateSave();
            });
        _webRemoteTokenSub = this.WhenAnyValue(x => x.WebRemoteToken)
            .Skip(1)
            .Subscribe(_ =>
            {
                if (!_loadingWebRemote)
                    _webRemoteTokenDirty = true;
            });
        NeteaseQrLoginCommand = ReactiveCommand.CreateFromTask(() => RunNeteaseQrLoginAsync());
        NeteaseLogoutCommand = ReactiveCommand.CreateFromTask(() => LogoutNeteaseAsync());
        ApplyLlmPresetCommand = ReactiveCommand.Create<string>(ApplyLlmPreset);
        RefreshModelsCommand = ReactiveCommand.CreateFromTask(
            () => RefreshLocalModelsAsync(debounce: false, userInitiated: true),
            this.WhenAnyValue(x => x.IsFetchingModels).Select(busy => !busy));
        SelectModelCommand = ReactiveCommand.Create<string>(SelectModel);
        InitializeAiSetup();
        InitializeAiLocalSetup();
        ShowAiTabCommand = ReactiveCommand.Create(() => { TabIndex = 0; });
        ShowMusicTabCommand = ReactiveCommand.Create(() => { TabIndex = 1; });
        ShowHostTabCommand = ReactiveCommand.Create(() => { TabIndex = 2; });
        ShowAppearanceTabCommand = ReactiveCommand.Create(() => { TabIndex = 3; });
        ShowProfileTabCommand = ReactiveCommand.Create(() => { TabIndex = 4; RefreshProfileCard(); });
        KugouQrLoginCommand = ReactiveCommand.CreateFromTask(() => RunKugouQrLoginAsync());
        KugouLogoutCommand = ReactiveCommand.CreateFromTask(() => LogoutKugouAsync());
        KugouVerifyCommand = ReactiveCommand.CreateFromTask(() => RunKugouVerifyAsync());

        // When character selection changes, load its overrides
        _selectedCharacterSub = this.WhenAnyValue(x => x.SelectedCharacter)
            .Where(c => c != null)
            .Subscribe(c => LoadCharacterOverrides(c!));

        // 初始填充选项列表（依赖当前语言），必须在默认选中赋值之前完成
        CharacterProfile.RefreshLocalizedPresets();
        RefreshOwnCharactersLocalization();
        RebuildLocalizedOptionLists();

        // 默认选中必须在订阅之前完成，否则构造即触发一次无意义（且有副作用）的自动保存
        SelectedYtdlpBrowser = YtdlpBrowsers[0];
        // Skip(1)：WhenAnyValue 订阅时会立刻发射当前值，跳过它避免构造期触发自动保存
        _selectedYtdlpBrowserSub = this.WhenAnyValue(x => x.SelectedYtdlpBrowser)
            .Skip(1)
            .Where(b => b != null)
            .Subscribe(b =>
            {
                _accounts.YtdlpCookieBrowser = b!.Id;
                UpdateYtdlpCookieNotice(b.Id);
                if (_loadingYtdlpBrowser)
                    return;
                // 用户切换浏览器时跟随保存，不触碰 LLM 字段与凭据
                RequestUiStateSave();
            });

        _openSubsonicQualitySub = this.WhenAnyValue(x => x.SelectedOpenSubsonicQuality)
            .Skip(1)
            .Subscribe(id =>
            {
                if (id is not ("auto" or "original" or "data-saver"))
                    return;
                if (_openSubsonic != null)
                    _openSubsonic.Quality = ParseOpenSubsonicQuality(id);
                if (!_loadingOpenSubsonicQuality)
                    RequestUiStateSave();
            });
        _musicSourcePolicySub = this.WhenAnyValue(x => x.SelectedMusicSourcePolicy)
            .Skip(1)
            .Subscribe(id =>
            {
                if (id is not ("coverage" or "stability" or "quality"))
                    return;
                if (_musicSearch is IMusicSourceBroker broker)
                    broker.SourcePolicy = ParseMusicSourcePolicy(id);
                if (!_loadingMusicSourcePolicy)
                    RequestUiStateSave();
            });
        // 外观主题：切换即生效并跟随保存（加载期赋值由 _loadingThemeMode 屏蔽）
        _themeModeSub = this.WhenAnyValue(x => x.SelectedThemeMode)
            .Skip(1)
            .Subscribe(mode =>
            {
                if (_loadingThemeMode)
                    return;
                var normalized = ThemeModes.Normalize(mode);
                _syncingThemeMode = true;
                try
                {
                    if (Avalonia.Application.Current is { } app)
                    {
                        app.RequestedThemeVariant = ThemeModes.ToThemeVariant(normalized);
                        IsDarkMode = ThemeModes.ResolveIsDarkMode(app, normalized);
                    }
                    else
                    {
                        IsDarkMode = normalized != ThemeModes.Light;
                    }
                }
                finally
                {
                    _syncingThemeMode = false;
                }
                RequestUiStateSave();
            });
        // 兼容单设 IsDarkMode 的旧调用路径（如单测或快捷指令）：
        // 仅在非跟随系统模式、且非主题模式同步期间生效，避免破坏跟随系统语义或循环倒灌
        _isDarkModeSyncSub = this.WhenAnyValue(x => x.IsDarkMode)
            .Skip(1)
            .Subscribe(dark =>
            {
                if (_loadingThemeMode || _syncingThemeMode) return;
                if (SelectedThemeMode == ThemeModes.System) return;
                var target = dark ? ThemeModes.Dark : ThemeModes.Light;
                if (SelectedThemeMode != target)
                {
                    SelectedThemeMode = target;
                }
            });
        // 频谱样式槽位同步：常规主题共享 _regularSpectrumStyle，冬日圣诞拥有独立偏好 _winterSpectrumStyle；
        // 忽略 null/空值，防止切换界面语言重建 ComboBox 选项源时短暂回写 null 覆写槽位
        _spectrumStyleTrackSub = this.WhenAnyValue(x => x.SelectedSpectrumStyle)
            .Skip(1)
            .Subscribe(style =>
            {
                if (_syncingSpectrumStyle || _loadingAccentPalette || string.IsNullOrWhiteSpace(style))
                    return;
                var normalized = NormalizeSpectrumStyle(style);
                if (AccentPalettes.Normalize(SelectedAccentPalette) == AccentPalettes.WinterId)
                    _winterSpectrumStyle = normalized;
                else
                    _regularSpectrumStyle = normalized;
            });
        // 配色主题：切换即生效并跟随保存（加载期赋值由 _loadingAccentPalette 屏蔽，
        // 启动恢复由 MainWindowViewModel.LoadLocalStateAsync 统一 Apply）。
        // 切入冬日圣诞自动切至其独立低干扰频谱偏好（默认极光微澜），切回其他主题自动还原常规频谱，互不冲掉。
        _accentPaletteSub = this.WhenAnyValue(x => x.SelectedAccentPalette)
            .Skip(1)
            .Subscribe(id =>
            {
                if (_loadingAccentPalette || string.IsNullOrWhiteSpace(id))
                    return;
                var normalized = AccentPalettes.Normalize(id);
                var wasWinter = _lastAppliedPaletteId == AccentPalettes.WinterId;
                var isWinter = normalized == AccentPalettes.WinterId;
                if (wasWinter != isWinter)
                {
                    if (isWinter)
                        _regularSpectrumStyle = NormalizeSpectrumStyle(SelectedSpectrumStyle);
                    else
                        _winterSpectrumStyle = NormalizeSpectrumStyle(SelectedSpectrumStyle);

                    _lastAppliedPaletteId = normalized;
                    var targetStyle = isWinter ? _winterSpectrumStyle : _regularSpectrumStyle;
                    if (!string.Equals(SelectedSpectrumStyle, targetStyle, StringComparison.OrdinalIgnoreCase))
                    {
                        _syncingSpectrumStyle = true;
                        try
                        {
                            SelectedSpectrumStyle = targetStyle;
                        }
                        finally
                        {
                            _syncingSpectrumStyle = false;
                        }
                    }
                }
                else
                {
                    _lastAppliedPaletteId = normalized;
                }
                AccentPalettes.Apply(Avalonia.Application.Current, normalized);
                RequestUiStateSave();
            });
        // 界面显示语言严格跟随本选项：加载读到旧值与用户切换时都经 Apply 生效
        _selectedLanguageSub = this.WhenAnyValue(x => x.SelectedLanguage)
            .Skip(1)
            .Subscribe(language => AppLanguage.Apply(language));

        _closeActionSub = this.WhenAnyValue(x => x.CloseAction)
            .Skip(1)
            .Subscribe(action =>
            {
                if (!_loadingCloseAction)
                    RequestUiStateSave();
            });

        _curatedSetSizeSub = this.WhenAnyValue(x => x.CuratedSetSize)
            .Skip(1)
            .Subscribe(size =>
            {
                var normalized = NormalizeCuratedSetSize(size);
                if (normalized != size)
                {
                    CuratedSetSize = normalized;
                    return;
                }
                this.RaisePropertyChanged(nameof(CuratedSetSizeId));
                if (!_loadingCuratedSetSize)
                    RequestUiStateSave();
            });

        _djTransitionIntervalSub = this.WhenAnyValue(x => x.DjTransitionInterval)
            .Skip(1)
            .Subscribe(interval =>
            {
                var normalized = NormalizeDjTransitionInterval(interval);
                if (normalized != interval)
                {
                    DjTransitionInterval = normalized;
                    return;
                }
                this.RaisePropertyChanged(nameof(DjTransitionIntervalId));
                if (!_loadingDjTransitionInterval)
                    RequestUiStateSave();
            });

        // 语言切换时刷新常驻文案与选项列表显示名（静态事件，Dispose 退订）
        _onLanguageChanged = () =>
        {
            TestConnectionButtonText = AppLanguage.T("测试连接", "Test");
            RefreshModelsButtonText = IsFetchingModels
                ? AppLanguage.T("拉取中...", "Fetching...")
                : AppLanguage.T("拉取模型", "Fetch models");
            DiagnoseSourcesButtonText = AppLanguage.T("音源连接诊断", "Diagnose music sources");
            ResetProfileButtonText = Volatile.Read(ref _listenerProfileResetArmed) != 0
                ? AppLanguage.T("再次点击确认清除", "Click again to confirm")
                : AppLanguage.T("清除收听画像", "Clear listening profile");
            // 展示卡的「更新于」与四态提示是 VM 拼串，随语言重建
            RefreshProfileCard();
            CharacterProfile.RefreshLocalizedPresets();
            RefreshOwnCharactersLocalization();
            RelocalizeCharacterPersonality();
            if (_statusMessageFactory != null)
                StatusMessage = _statusMessageFactory();
            if (_neteaseAccountStatusFactory != null)
                NeteaseAccountStatus = _neteaseAccountStatusFactory();
            if (_kugouAccountStatusFactory != null)
                KugouAccountStatus = _kugouAccountStatusFactory();
            if (_sourceDiagnosticsFactory != null)
                SourceDiagnosticsText = _sourceDiagnosticsFactory();
            if (_openSubsonicStatusFactory != null)
                OpenSubsonicStatus = _openSubsonicStatusFactory();
            if (_audiusStatusFactory != null)
                AudiusStatus = _audiusStatusFactory();
            if (_jamendoStatusFactory != null)
                JamendoStatus = _jamendoStatusFactory();
            if (_soundCloudStatusFactory != null)
                SoundCloudStatus = _soundCloudStatusFactory();
            RefreshUpdateTexts();
            if (_updateStatusFactory != null)
                UpdateStatusText = _updateStatusFactory();
            if (_voicePreviewStatusFactory != null)
                VoicePreviewStatus = _voicePreviewStatusFactory();
            if (_modelFetchStatusFactory != null)
            {
                ModelFetchStatus = _modelFetchStatusFactory();
                HasModelFetchStatus = !string.IsNullOrEmpty(ModelFetchStatus);
            }
            if (IsYtdlpCookieNoticeVisible && SelectedYtdlpBrowser is { Id.Length: > 0 } browser)
                YtdlpCookieNotice = BuildYtdlpCookieNotice(browser.Id);
            RebuildLocalizedOptionLists();
            foreach (var option in MusicProviders) option.RefreshLanguage();
            RefreshAiSetupTexts();
            RefreshAiLocalSetupTexts();
            _ = RelocalizeWeatherCityAsync(onlyWhenScriptMismatches: false);
        };
        AppLanguage.Changed += _onLanguageChanged;

        // Default selection
        SelectedCharacter = Characters[0];
        RebuildMusicProviders(Array.Empty<string>(), Array.Empty<string>());
    }

    private void RebuildMusicProviders(IReadOnlyList<string> orderedIds, IReadOnlyCollection<string> disabledIds)
    {
        if (_musicSearch is not IMusicSourceBroker broker) return;
        var order = orderedIds.Select((id, index) => (id, index))
            .Where(item => !string.IsNullOrWhiteSpace(item.id))
            .GroupBy(item => item.id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
        var disabled = new HashSet<string>(disabledIds, StringComparer.OrdinalIgnoreCase);
        MusicProviders = broker.GetProviderDescriptors()
            .Select((descriptor, index) => (descriptor, index))
            .OrderBy(item => order.TryGetValue(item.descriptor.Id, out var rank) ? rank : int.MaxValue)
            .ThenBy(item => item.index)
            .Select(item => new MusicProviderOption(item.descriptor.Id, !disabled.Contains(item.descriptor.Id)))
            .ToList();
        broker.ConfigureProviders(MusicProviders.Select(item => item.Id).ToArray(),
            MusicProviders.Where(item => !item.Enabled).Select(item => item.Id).ToArray());
        RefreshMusicProviderBadges();
    }

    public bool IsKugouProviderEnabled
        => HasExperimentalProviders &&
           MusicProviders.Any(item => item.Id.Equals("Kugou", StringComparison.OrdinalIgnoreCase) && item.Enabled);

    private void RefreshMusicProviderBadges()
    {
        var kugouNeedsQr = HasExperimentalProviders && string.IsNullOrEmpty(_accounts.KugouCookie);
        foreach (var option in MusicProviders)
        {
            option.NeedsQrLogin = kugouNeedsQr &&
                                  option.Enabled &&
                                  option.Id.Equals("Kugou", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Avalonia.Application.Current != null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                    action();
            });
            return;
        }

        action();
    }

    private static string FormatNeteaseSignedOutStatus()
        => AppLanguage.T(
            "未登录 · 仅免费曲库",
            "Not signed in · free catalog");

    private static string FormatKugouSignedOutStatus()
        => AppLanguage.T(
            "未登录 · 未生效",
            "Not signed in · inactive");

    public async Task ApplyMusicProviderOptionsAsync()
    {
        if (_musicSearch is not IMusicSourceBroker broker) return;
        broker.ConfigureProviders(MusicProviders.Select(item => item.Id).ToArray(),
            MusicProviders.Where(item => !item.Enabled).Select(item => item.Id).ToArray());
        RefreshMusicProviderBadges();
        await SaveAsync(persistLlmFields: false);
    }

    public async Task MoveMusicProviderAsync(string id, int direction)
    {
        var index = MusicProviders.FindIndex(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        var target = index + direction;
        if (index < 0 || target < 0 || target >= MusicProviders.Count) return;
        await ReorderMusicProviderAsync(index, target);
    }

    /// <summary>按起止索引重排音源优先级并立即同步到 Broker 与持久化配置。</summary>
    public async Task ReorderMusicProviderAsync(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= MusicProviders.Count) return;
        newIndex = Math.Clamp(newIndex, 0, MusicProviders.Count - 1);
        if (oldIndex == newIndex) return;
        var reordered = MusicProviders.ToList();
        var moved = reordered[oldIndex];
        reordered.RemoveAt(oldIndex);
        reordered.Insert(newIndex, moved);
        MusicProviders = reordered;
        await ApplyMusicProviderOptionsAsync();
    }

    private static string NormalizeOpenSubsonicQuality(string? id)
        => id is "original" or "data-saver" ? id : "auto";

    private static string NormalizeMusicSourcePolicy(string? id)
        => id is "stability" or "quality" ? id : "coverage";

    private static MusicSourcePolicy ParseMusicSourcePolicy(string? id)
        => id switch
        {
            "stability" => MusicSourcePolicy.Stability,
            "quality" => MusicSourcePolicy.Quality,
            _ => MusicSourcePolicy.Coverage
        };

    private static OpenSubsonicQuality ParseOpenSubsonicQuality(string? id)
        => id switch
        {
            "original" => OpenSubsonicQuality.Original,
            "data-saver" => OpenSubsonicQuality.DataSaver,
            _ => OpenSubsonicQuality.Automatic
        };

    /// <summary>按当前预设端点/协议与语言重算 Base URL 水印（显示对应默认地址）。</summary>
    private void UpdateBaseUrlWatermark()
    {
        var endpoint = GetActiveEndpointSpec();
        var url = endpoint != null && !string.IsNullOrWhiteSpace(endpoint.BaseUrl)
            ? endpoint.BaseUrl
            : LLMService.GetDefaultBaseUrl(SelectedProvider);
        BaseUrlWatermark = AppLanguage.T($"Base URL；留空使用 {url}", $"Base URL; leave empty for {url}");
    }

    /// <summary>按当前预设端点/协议与语言重算模型名水印（示例文案；本地模型提示下拉手势）。</summary>
    private void UpdateModelWatermark()
    {
        var normalized = NormalizeProvider(SelectedProvider);
        if (normalized == "local")
        {
            ModelWatermark = AppLanguage.T("模型名称，输入任意字符列出本机模型", "Model name; type any character to list local models");
            return;
        }

        var endpoint = GetActiveEndpointSpec();
        if (endpoint != null && endpoint.Models.Count > 0)
        {
            var sample = string.Join(" / ", endpoint.Models.Take(2));
            ModelWatermark = AppLanguage.T($"模型名称，例如 {sample}", $"Model name, e.g. {sample}");
            return;
        }

        ModelWatermark = normalized switch
        {
            "anthropic" => AppLanguage.T("模型名称，例如 claude-sonnet-4-5", "Model name, e.g. claude-sonnet-4-5"),
            _ => AppLanguage.T("模型名称，例如 gpt-4o-mini / deepseek-chat", "Model name, e.g. gpt-4o-mini / deepseek-chat"),
        };
    }

    private void UpdateEndpointHint()
    {
        var endpoint = GetActiveEndpointSpec();
        var hint = endpoint?.Hint ?? string.Empty;
        EndpointHint = hint;
        HasEndpointHint = !string.IsNullOrEmpty(hint);

        var keyUrl = endpoint?.KeyPageUrl ?? string.Empty;
        ActiveKeyPageUrl = keyUrl;
        HasActiveKeyPageUrl = !string.IsNullOrEmpty(keyUrl);
        KeyPageLinkText = !HasActiveKeyPageUrl
            ? string.Empty
            : endpoint?.FreeModels is { Count: > 0 }
                ? AppLanguage.T("免费获取 API Key ↗", "Get free API key ↗")
                : AppLanguage.T("前往获取 API Key ↗", "Get API key ↗");
    }

    /// <summary>
    /// 重建依赖语言的选项列表；按 Id 保留既有选择，被当前语言过滤掉的选中音色回退到
    /// 编辑目标主播的默认音色。浏览器与 LLM 选择重建不触发自动保存或档案切换。
    /// </summary>
    private void RebuildLocalizedOptionLists()
    {
        var voiceId = CharacterVoice?.Id;
        Voices = new List<VoiceOption>
        {
            new() { Id = "male-qn-qingse", DisplayName = AppLanguage.T("青涩男声", "Soft male") },
            new() { Id = "male-qn-jingying", DisplayName = AppLanguage.T("精英男声", "Elite male") },
            new() { Id = "male-qn-badao", DisplayName = AppLanguage.T("霸道男声", "Bold male") },
            new() { Id = "female-shaonv", DisplayName = AppLanguage.T("少女音", "Girl voice") },
            new() { Id = "female-yujie", DisplayName = AppLanguage.T("知性女声", "Refined female") },
            new() { Id = "female-chengshu", DisplayName = AppLanguage.T("成熟女声", "Grown female") },
            new() { Id = "zh-CN-YunxiaNeural", DisplayName = AppLanguage.T("少年男声（云夏）", "Youthful male (Yunxia)") },
            new() { Id = "zh-CN-liaoning-XiaobeiNeural", DisplayName = AppLanguage.T("东北女声（晓北）", "Northeastern female (Xiaobei)") },
            new() { Id = "zh-CN-shaanxi-XiaoniNeural", DisplayName = AppLanguage.T("陕西女声（晓妮）", "Shaanxi female (Xiaoni)") },
            new() { Id = "zh-TW-HsiaoChenNeural", DisplayName = AppLanguage.T("台湾女声（晓臻）", "Taiwan female (HsiaoChen)") },
            new() { Id = "zh-TW-YunJheNeural", DisplayName = AppLanguage.T("台湾男声（云哲）", "Taiwan male (YunJhe)") },
            new() { Id = "zh-HK-HiuGaaiNeural", DisplayName = AppLanguage.T("粤语女声（晓佳）", "Cantonese female (HiuGaai)") },
            new() { Id = "zh-HK-WanLungNeural", DisplayName = AppLanguage.T("粤语男声（云龙）", "Cantonese male (WanLung)") },
            new() { Id = "en-US-AriaNeural", DisplayName = AppLanguage.T("英语女声（Aria）", "English female (Aria)") },
            new() { Id = "en-US-GuyNeural", DisplayName = AppLanguage.T("英语男声（Guy）", "English male (Guy)") },
        }
            // 英语音色只在英文界面（DJ 说英文）下提供，见 VoiceSupportedForLanguage
            .Where(voice => VoiceSupportedForLanguage(voice.Id, SelectedLanguage))
            .ToList();
        if (voiceId != null)
            // 回退到主播默认音色而不是列表第一项：与 DJ 实际使用的音色保持一致
            CharacterVoice = Voices.FirstOrDefault(v => v.Id == voiceId)
                ?? Voices.FirstOrDefault(v => v.Id == SelectedCharacter?.VoiceId)
                ?? Voices[0];

        RebuildCustomCharacterLocalizedOptions();

        var wasSwapping = _isSwappingLlm;
        _isSwappingLlm = true;
        try
        {
            var activeEndpointId = SelectedEndpointId;
            var activeProvider = NormalizeProvider(SelectedProvider);

            LlmPresets = LlmProviderCatalog.All.Select(spec =>
            {
                var firstEndpoint = spec.Endpoints.FirstOrDefault();
                return new LlmPresetOption(
                    spec.Id,
                    spec.DisplayName,
                    firstEndpoint?.Protocol ?? "openai",
                    firstEndpoint?.BaseUrl ?? string.Empty,
                    firstEndpoint?.Models.FirstOrDefault() ?? string.Empty,
                    isSelected: string.Equals(spec.Id, ActivePresetId, StringComparison.OrdinalIgnoreCase),
                    hasFreeModel: spec.HasFreeModel,
                    freeModelIds: spec.FreeModelIds);
            }).ToList();

            var activeSpec = LlmProviderCatalog.FindPreset(ActivePresetId);
            if (activeSpec != null && !activeSpec.IsCustom)
            {
                PresetEndpoints = activeSpec.Endpoints
                    .Select(e => new VoiceOption { Id = e.Id, DisplayName = e.DisplayName })
                    .ToList();
                HasMultiplePresetEndpoints = PresetEndpoints.Count > 1;
                SelectedEndpointId = activeSpec.Endpoints.Any(e => string.Equals(e.Id, activeEndpointId, StringComparison.OrdinalIgnoreCase))
                    ? activeEndpointId
                    : (activeSpec.Endpoints.FirstOrDefault()?.Id ?? string.Empty);
                this.RaisePropertyChanged(nameof(SelectedEndpointId));
            }
            else
            {
                PresetEndpoints = new List<VoiceOption>();
                HasMultiplePresetEndpoints = false;
                SelectedEndpointId = string.Empty;
            }

            LlmProviders = new List<VoiceOption>
            {
                new() { Id = "openai", DisplayName = AppLanguage.T("OpenAI 兼容格式", "OpenAI-compatible") },
                new() { Id = "anthropic", DisplayName = AppLanguage.T("Anthropic 兼容格式", "Anthropic-compatible") },
                new() { Id = "local", DisplayName = AppLanguage.T("本地模型", "Local model") },
            };
            SelectedProvider = activeProvider;
            this.RaisePropertyChanged(nameof(SelectedProvider));
        }
        finally
        {
            _isSwappingLlm = wasSwapping;
        }

        UpdateBaseUrlWatermark();
        UpdateModelWatermark();
        UpdateEndpointHint();
        RebuildModelChoices();

        SpeechMixModes = new List<VoiceOption>
        {
            new() { Id = "duck", DisplayName = AppLanguage.T("说话时降低音乐音量", "Duck volume while speaking") },
            new() { Id = "pause", DisplayName = AppLanguage.T("说话时暂停音乐", "Pause music while speaking") },
        };

        CuratedSetSizeOptions = Enumerable.Range(MinCuratedSetSize, MaxCuratedSetSize - MinCuratedSetSize + 1)
            .Select(n => new VoiceOption
            {
                Id = n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DisplayName = n == DefaultCuratedSetSize
                    ? AppLanguage.T($"{n} 首（默认）", $"{n} tracks (default)")
                    : AppLanguage.T($"{n} 首", $"{n} tracks")
            })
            .ToList();
        this.RaisePropertyChanged(nameof(CuratedSetSizeId));

        DjTransitionIntervalOptions = Enumerable.Range(MinDjTransitionInterval, MaxDjTransitionInterval - MinDjTransitionInterval + 1)
            .Select(n => new VoiceOption
            {
                Id = n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DisplayName = n switch
                {
                    0 => AppLanguage.T("关闭自动串场（仅聊天/点歌说话）", "Off (speak only in chat/requests)"),
                    1 => AppLanguage.T("每首都串场", "Every track"),
                    DefaultDjTransitionInterval => AppLanguage.T($"每 {n} 首串场（默认）", $"Every {n} tracks (default)"),
                    _ => AppLanguage.T($"每 {n} 首串场", $"Every {n} tracks")
                }
            })
            .ToList();
        this.RaisePropertyChanged(nameof(DjTransitionIntervalId));

        var savedSpectrumStyle = NormalizeSpectrumStyle(SelectedSpectrumStyle);
        _syncingSpectrumStyle = true;
        try
        {
            SpectrumStyles = new List<VoiceOption>
            {
                new() { Id = "bars", DisplayName = AppLanguage.T("经典柱状", "Classic bars") },
                new() { Id = "mirror", DisplayName = AppLanguage.T("镜像脉冲", "Mirrored pulse") },
                new() { Id = "wave", DisplayName = AppLanguage.T("霓虹波形", "Neon wave") },
                new() { Id = "particles", DisplayName = AppLanguage.T("星点粒子", "Star particles") },
                new() { Id = "vfd", DisplayName = AppLanguage.T("复古荧光", "Retro VFD") },
                new() { Id = "vu", DisplayName = AppLanguage.T("模拟 VU 表", "Analog VU") },
                new() { Id = "crt", DisplayName = AppLanguage.T("CRT 示波器", "CRT scope") },
                new() { Id = "aurora", DisplayName = AppLanguage.T("极光微澜", "Aurora glow") },
                new() { Id = "off", DisplayName = AppLanguage.T("关闭", "Off") },
            };
            SelectedSpectrumStyle = savedSpectrumStyle;
        }
        finally
        {
            _syncingSpectrumStyle = false;
        }

        OpenSubsonicQualities = new List<VoiceOption>
        {
            new() { Id = "auto", DisplayName = AppLanguage.T("自动", "Automatic") },
            new() { Id = "original", DisplayName = AppLanguage.T("原始音质", "Original quality") },
            new() { Id = "data-saver", DisplayName = AppLanguage.T("省流量（最高 128 kbps）", "Data saver (up to 128 kbps)") },
        };
        MusicSourcePolicies = new List<VoiceOption>
        {
            new() { Id = "coverage", DisplayName = AppLanguage.T("覆盖优先", "Coverage first") },
            new() { Id = "stability", DisplayName = AppLanguage.T("稳定优先", "Stability first") },
            new() { Id = "quality", DisplayName = AppLanguage.T("音质优先", "Quality first") },
        };
        ThemeModeOptions = new List<VoiceOption>
        {
            new() { Id = ThemeModes.System, DisplayName = AppLanguage.T("跟随系统", "Follow system") },
            new() { Id = ThemeModes.Dark, DisplayName = AppLanguage.T("深色", "Dark") },
            new() { Id = ThemeModes.Light, DisplayName = AppLanguage.T("浅色", "Light") },
        };
        var savedAccentPalette = AccentPalettes.Normalize(SelectedAccentPalette);
        _loadingAccentPalette = true;
        try
        {
            AccentPaletteOptions = AccentPalettes.AllIds.Select(id => new VoiceOption
            {
                Id = id,
                DisplayName = id switch
                {
                    AccentPalettes.AmberId => AppLanguage.T("暖琥珀", "Amber"),
                    AccentPalettes.SynthwaveId => AppLanguage.T("蒸汽波紫", "Synthwave"),
                    AccentPalettes.IceId => AppLanguage.T("冰蓝", "Ice Blue"),
                    AccentPalettes.WinterId => AppLanguage.T("冬日圣诞", "Winter Christmas"),
                    _ => AppLanguage.T("薄荷绿", "Mint"),
                },
            }).ToList();
            SelectedAccentPalette = savedAccentPalette;
        }
        finally
        {
            _loadingAccentPalette = false;
        }

        CloseActionOptions = new List<VoiceOption>
        {
            new() { Id = "tray", DisplayName = AppLanguage.T("最小化到系统托盘", "Minimize to system tray") },
            new() { Id = "exit", DisplayName = AppLanguage.T("退出软件", "Exit application") },
            new() { Id = "ask", DisplayName = AppLanguage.T("每次询问", "Always ask") },
        };
        var browserId = SelectedYtdlpBrowser?.Id;
        _loadingYtdlpBrowser = true;
        try
        {
            YtdlpBrowsers = new List<VoiceOption>
            {
                new() { Id = "", DisplayName = AppLanguage.T("不使用", "Don't use") },
                new() { Id = "chrome", DisplayName = "Chrome" },
                new() { Id = "edge", DisplayName = "Edge" },
                new() { Id = "firefox", DisplayName = "Firefox" },
                new() { Id = "brave", DisplayName = "Brave" },
                new() { Id = "chromium", DisplayName = "Chromium" },
                new() { Id = "opera", DisplayName = "Opera" },
                new() { Id = "vivaldi", DisplayName = "Vivaldi" },
            };
            SelectedYtdlpBrowser = YtdlpBrowsers.FirstOrDefault(b => b.Id == browserId) ?? YtdlpBrowsers[0];
        }
        finally
        {
            _loadingYtdlpBrowser = false;
        }
    }

    /// <summary>
    /// 首次（每次会话一次）从"不使用"切到具体浏览器时展示隐私提示：
    /// 明确浏览器 Cookie 只在本机用于 yt-dlp 播放请求，不写入日志。
    /// </summary>
    private void UpdateYtdlpCookieNotice(string browserId)
    {
        if (string.IsNullOrEmpty(browserId))
        {
            YtdlpCookieNotice = string.Empty;
            IsYtdlpCookieNoticeVisible = false;
            return;
        }

        if (_ytdlpCookieNoticeShown)
            return;

        _ytdlpCookieNoticeShown = true;
        YtdlpCookieNotice = BuildYtdlpCookieNotice(browserId);
        IsYtdlpCookieNoticeVisible = true;
    }

    private static string BuildYtdlpCookieNotice(string browserId)
        => AppLanguage.T(
            $"隐私提示：已启用 {browserId} 浏览器 Cookies。yt-dlp 仅在本机读取该浏览器的 YouTube 登录态用于播放请求，Cookies 不会上传、记录或写入日志。",
            $"Privacy notice: {browserId} browser cookies enabled. yt-dlp only reads this browser's YouTube sign-in locally for playback requests; cookies are never uploaded, logged or stored in logs.");

    private void RelocalizeCharacterPersonality()
    {
        CharacterPersonality = CharacterProfile.LocalizeBuiltInPersonality(CharacterPersonality);
        if (SelectedCharacter != null && _overrides.TryGetValue(SelectedCharacter.Id, out var current))
        {
            _overrides[SelectedCharacter.Id] = (
                current.VoiceId,
                CharacterProfile.LocalizeBuiltInPersonality(current.Personality));
        }
    }

    private void SetStatusMessage(Func<string> messageFactory)
    {
        _statusMessageFactory = messageFactory;
        StatusMessage = messageFactory();
    }

    private void SetNeteaseAccountStatus(Func<string> messageFactory)
    {
        _neteaseAccountStatusFactory = messageFactory;
        NeteaseAccountStatus = messageFactory();
    }

    private void SetKugouAccountStatus(Func<string> messageFactory)
    {
        _kugouAccountStatusFactory = messageFactory;
        KugouAccountStatus = messageFactory();
    }

    /// <summary>打开设置时将主播编辑表单对齐到当前生效主播，丢弃上次关闭前未保存的切换或草稿。</summary>
    public void SyncCharacterEditor(CharacterProfile? activeCharacter)
    {
        var targetId = activeCharacter?.Id ?? SelectedCharacterId;
        var target = Characters.FirstOrDefault(c =>
            string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase)) ?? Characters[0];

        if (!ReferenceEquals(SelectedCharacter, target))
            SelectedCharacter = target;
        else
            LoadCharacterOverrides(target);
    }

    private void LoadCharacterOverrides(CharacterProfile character)
    {
        if (character.IsCustom)
        {
            CharacterVoice = Voices.Find(v => v.Id == character.VoiceId) ?? Voices[0];
            CharacterPersonality = character.PersonalityPrompt;
            LoadCustomCharacterEditorDraft(character);
            return;
        }

        if (_overrides.TryGetValue(character.Id, out var ov))
        {
            CharacterVoice = Voices.Find(v => v.Id == ov.VoiceId) ?? Voices.Find(v => v.Id == character.VoiceId) ?? Voices[0];
            var personality = CharacterProfile.LocalizeBuiltInPersonality(ov.Personality);
            _overrides[character.Id] = (ov.VoiceId, personality);
            CharacterPersonality = personality;
        }
        else
        {
            CharacterVoice = Voices.Find(v => v.Id == character.VoiceId) ?? Voices[0];
            CharacterPersonality = character.PersonalityPrompt;
        }

        LoadCustomCharacterEditorDraft(character);
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // 与 SaveAsync 同门互斥：加载的多个 await 之间属性逐步赋值，而窗口在加载完成前
        // 已可交互——此期间的自动保存（切主题/浏览器/退出简洁模式）会把半加载状态连同
        // 尚未读入的角色覆盖整体写盘，角色语音/人设配置丢失
        await _saveGate.WaitAsync(_lifetimeCts.Token);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            await LoadCoreAsync(cancellationToken);
            if (Volatile.Read(ref _disposed) != 0)
                return;

            // 出厂默认必须等 LoadCoreAsync 返回：它全程置 _isLoading，而 ApplyLlmPreset 首行
            // 见 _isLoading 即静默返回，挂在加载流程内部会成为死代码
            ApplyFactoryLlmDefaultIfUntouched();
            RefreshIsAiConfigured();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task LoadCoreAsync(CancellationToken cancellationToken)
    {
        _isLoading = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 旧单槽 Key：仅作为 active 服务专槽为空时的迁移回退来源（见下方档案装配）
            var legacyKey = await _secureStorage.GetApiKeyAsync(LlmCredentialService);

            string[] savedMusicOrder = Array.Empty<string>();
            string[] disabledMusicProviders = Array.Empty<string>();
            Dictionary<string, LlmProfile>? parsedProfiles = null;
            Dictionary<string, LlmPresetProfile>? parsedPresetProfiles = null;
            string? diskActivePreset = null;
            string? legacyWebRemoteToken = null;
            var diskActiveProvider = NormalizeProvider(SelectedProvider);
            using var doc = await OpenSettingsDocumentAsync(cancellationToken);
            if (doc != null)
            {
                var root = doc.RootElement;

                if (root.TryGetProperty("llm_provider", out var provider))
                    SelectedProvider = NormalizeProvider(provider.GetString());
                // 紧跟赋值捕获盘上 active：后续 await 间隙的用户下拉切换不改变字段内容的归属基准
                diskActiveProvider = NormalizeProvider(SelectedProvider);

                if (root.TryGetProperty("llm_base_url", out var baseUrl))
                    BaseUrl = baseUrl.GetString() ?? string.Empty;

                if (root.TryGetProperty("llm_model", out var model))
                    Model = model.GetString() ?? string.Empty;

                if (root.TryGetProperty("llm_active_preset", out var activePresetEl) &&
                    activePresetEl.ValueKind == JsonValueKind.String)
                    diskActivePreset = NormalizePresetId(activePresetEl.GetString());

                // 其余服务的档案（active 服务以扁平字段为权威，兼容旧版/手编 json）；
                // 键白名单+逐项 String 过滤：坏档案只丢自己，不拖垮其余字段加载
                parsedProfiles = ParseLlmProfiles(root);
                parsedPresetProfiles = ParseLlmPresetProfiles(root);

                if (root.TryGetProperty("language", out var lang))
                    SelectedLanguage = lang.GetString() ?? "zh";

                if (root.TryGetProperty("tts_enabled", out var tts))
                    TtsEnabled = tts.GetBoolean();

                _loadingThemeMode = true;
                if (root.TryGetProperty("theme_mode", out var themeModeProp) && themeModeProp.GetString() is { } tm)
                {
                    SelectedThemeMode = ThemeModes.Normalize(tm);
                }
                else if (root.TryGetProperty("is_dark_mode", out var dark))
                {
                    SelectedThemeMode = dark.GetBoolean() ? ThemeModes.Dark : ThemeModes.Light;
                }
                else
                {
                    SelectedThemeMode = ThemeModes.Dark;
                }
                IsDarkMode = ThemeModes.ResolveIsDarkMode(Avalonia.Application.Current, SelectedThemeMode);
                _loadingThemeMode = false;



                if (root.TryGetProperty("enable_starfield", out var starfield))
                    EnableStarfield = starfield.GetBoolean();

                _regularSpectrumStyle = root.TryGetProperty("spectrum_style", out var spectrumStyle)
                    ? NormalizeSpectrumStyle(spectrumStyle.GetString())
                    : DefaultRegularSpectrumStyle;
                _winterSpectrumStyle = root.TryGetProperty("winter_spectrum_style", out var winterSpectrumStyle)
                    ? NormalizeSpectrumStyle(winterSpectrumStyle.GetString())
                    : DefaultWinterSpectrumStyle;

                if (root.TryGetProperty("accent_palette", out var accentPalette))
                {
                    _loadingAccentPalette = true;
                    SelectedAccentPalette = AccentPalettes.Normalize(accentPalette.GetString());
                    _loadingAccentPalette = false;
                }
                _lastAppliedPaletteId = AccentPalettes.Normalize(SelectedAccentPalette);

                _syncingSpectrumStyle = true;
                try
                {
                    SelectedSpectrumStyle = _lastAppliedPaletteId == AccentPalettes.WinterId
                        ? _winterSpectrumStyle
                        : _regularSpectrumStyle;
                }
                finally
                {
                    _syncingSpectrumStyle = false;
                }

                if (root.TryGetProperty("compact_mode_topmost", out var compactTopmost))
                    CompactModeTopmost = compactTopmost.GetBoolean();

                if (root.TryGetProperty("compact_show_lyrics", out var compactLyrics))
                    CompactShowLyrics = compactLyrics.GetBoolean();

                if (root.TryGetProperty("close_action", out var closeAct))
                {
                    _loadingCloseAction = true;
                    CloseAction = NormalizeCloseAction(closeAct.GetString());
                    _loadingCloseAction = false;
                }
                if (root.TryGetProperty("has_prompted_close_action", out var promptedClose))
                    HasPromptedCloseAction = promptedClose.GetBoolean();
                if (root.TryGetProperty("ai_setup_prompt_dismissed", out var aiSetupDismissed))
                    AiSetupPromptDismissed = aiSetupDismissed.GetBoolean();
                if (root.TryGetProperty("ollama_managed_runtime", out var managedRuntime))
                    OllamaManagedRuntime = managedRuntime.GetBoolean();

                if (root.TryGetProperty("radio_sound_fx_enabled", out var radioFx))
                    RadioSoundFxEnabled = radioFx.GetBoolean();

                if (root.TryGetProperty("curated_set_size", out var curatedSetEl) &&
                    curatedSetEl.ValueKind == JsonValueKind.Number &&
                    curatedSetEl.TryGetInt32(out var parsedSetSize))
                {
                    _loadingCuratedSetSize = true;
                    CuratedSetSize = NormalizeCuratedSetSize(parsedSetSize);
                    _loadingCuratedSetSize = false;
                    this.RaisePropertyChanged(nameof(CuratedSetSizeId));
                }

                if (root.TryGetProperty("dj_transition_interval", out var transitionIntervalEl) &&
                    transitionIntervalEl.ValueKind == JsonValueKind.Number &&
                    transitionIntervalEl.TryGetInt32(out var parsedInterval))
                {
                    _loadingDjTransitionInterval = true;
                    DjTransitionInterval = NormalizeDjTransitionInterval(parsedInterval);
                    _loadingDjTransitionInterval = false;
                    this.RaisePropertyChanged(nameof(DjTransitionIntervalId));
                }

                if (root.TryGetProperty("sleep_timer_close_app", out var sleepTimerCloseApp))
                    SleepTimerCloseApp = sleepTimerCloseApp.GetBoolean();

                if (root.TryGetProperty("podcast_playback_rate", out var podRateProp) && podRateProp.TryGetSingle(out var podRate))
                    PodcastPlaybackRate = AudioService.NormalizePlaybackRate(podRate);

                if (root.TryGetProperty("repeat_mode", out var repeatModeProp) && repeatModeProp.ValueKind == JsonValueKind.String)
                    RepeatMode = AudioService.NormalizeRepeatMode(repeatModeProp.GetString());

                if (root.TryGetProperty("is_shuffled", out var shuffledProp) &&
                    (shuffledProp.ValueKind == JsonValueKind.True || shuffledProp.ValueKind == JsonValueKind.False))
                {
                    IsShuffled = shuffledProp.GetBoolean();
                }

                if (root.TryGetProperty("start_in_compact_mode", out var startCompact))
                    StartInCompactMode = startCompact.GetBoolean();

                if (root.TryGetProperty("show_lyrics_in_stage", out var showLyrics))
                    ShowLyricsInStage = showLyrics.GetBoolean();

                if (root.TryGetProperty("listener_profile_enabled", out var listenerProfile))
                {
                    // 加载期赋值只同步内存态，不触发跟随保存
                    _loadingProfileToggle = true;
                    ListenerProfileEnabled = listenerProfile.GetBoolean();
                    _loadingProfileToggle = false;
                }

                _loadingWebRemote = true;
                if (root.TryGetProperty("web_remote_enabled", out var webRemoteEnabled))
                    WebRemoteEnabled = webRemoteEnabled.GetBoolean();
                if (root.TryGetProperty("web_remote_port", out var webRemotePort) && webRemotePort.TryGetInt32(out var wrPort))
                {
                    WebRemotePort = Math.Clamp(wrPort, 1024, 65535);
                    WebRemotePortText = WebRemotePort.ToString();
                }
                if (root.TryGetProperty("web_remote_token", out var webRemoteToken))
                    legacyWebRemoteToken = webRemoteToken.GetString();
                _loadingWebRemote = false;

                if (root.TryGetProperty("weather_city", out var weatherCity))
                {
                    WeatherCity = weatherCity.GetString() ?? string.Empty;
                    // 城市名即落定态：手输同名文本不弹联想；坐标键存在则取数时直用（旧配置缺坐标回退 geocoding）
                    _selectedWeatherPlaceName = WeatherCity;
                }
                if (root.TryGetProperty("weather_latitude", out var weatherLat) && weatherLat.ValueKind == JsonValueKind.Number)
                    WeatherLatitude = weatherLat.GetDouble();
                if (root.TryGetProperty("weather_longitude", out var weatherLon) && weatherLon.ValueKind == JsonValueKind.Number)
                    WeatherLongitude = weatherLon.GetDouble();

                if (root.TryGetProperty("music_provider_order", out var musicOrder) &&
                    musicOrder.ValueKind == JsonValueKind.Array)
                    savedMusicOrder = musicOrder.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString() ?? string.Empty).ToArray();
                if (root.TryGetProperty("music_provider_disabled", out var disabledSources) &&
                    disabledSources.ValueKind == JsonValueKind.Array)
                    disabledMusicProviders = disabledSources.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString() ?? string.Empty).ToArray();

                if (root.TryGetProperty("open_subsonic_quality", out var quality) &&
                    quality.ValueKind == JsonValueKind.String)
                {
                    _loadingOpenSubsonicQuality = true;
                    SelectedOpenSubsonicQuality = NormalizeOpenSubsonicQuality(quality.GetString());
                    _loadingOpenSubsonicQuality = false;
                }
                if (root.TryGetProperty("music_source_policy", out var sourcePolicy) &&
                    sourcePolicy.ValueKind == JsonValueKind.String)
                {
                    _loadingMusicSourcePolicy = true;
                    SelectedMusicSourcePolicy = NormalizeMusicSourcePolicy(sourcePolicy.GetString());
                    if (_musicSearch is IMusicSourceBroker policyBroker)
                        policyBroker.SourcePolicy = ParseMusicSourcePolicy(SelectedMusicSourcePolicy);
                    _loadingMusicSourcePolicy = false;
                }
                if (root.TryGetProperty("speech_mix_mode", out var speechMode))
                    SpeechMixMode = speechMode.GetString() == "pause" ? "pause" : "duck";

                if (root.TryGetProperty("ytdlp_cookie_browser", out var browserEl))
                {
                    var browserId = browserEl.GetString() ?? "";
                    // 加载期赋值只同步内存态，不触发跟随保存
                    _loadingYtdlpBrowser = true;
                    SelectedYtdlpBrowser = YtdlpBrowsers.Find(b => b.Id == browserId) ?? YtdlpBrowsers[0];
                    _loadingYtdlpBrowser = false;
                }

                LoadCustomCharactersIntoCollection();

                if (root.TryGetProperty("external_tts_fallback_to_edge", out var fallbackEl))
                    ExternalTtsFallbackToEdge = fallbackEl.GetBoolean();
                if (_tts is TtsRouterService router)
                    router.FallbackToEdgeEnabled = ExternalTtsFallbackToEdge;

                SelectedCharacterId = root.TryGetProperty("selected_character_id", out var selectedCharElem) &&
                    selectedCharElem.ValueKind == JsonValueKind.String
                    ? NormalizeCharacterIdForInstance(selectedCharElem.GetString())
                    : CharacterProfile.Presets[0].Id;

                if (root.TryGetProperty("character_overrides", out var ovElem))
                {
                    foreach (var prop in ovElem.EnumerateObject())
                    {
                        var voiceId = prop.Value.TryGetProperty("voice_id", out var v) ? v.GetString() ?? "" : "";
                        var personality = prop.Value.TryGetProperty("personality", out var p) ? p.GetString() ?? "" : "";
                        _overrides[prop.Name] = (voiceId, CharacterProfile.LocalizeBuiltInPersonality(personality));

                        var pitch = prop.Value.TryGetProperty("edge_pitch_hz", out var ep) && ep.TryGetInt32(out var epVal)
                            ? CharacterTtsConfig.ClampEdgePitch(epVal)
                            : 0;
                        var rate = prop.Value.TryGetProperty("edge_rate_pct", out var er) && er.TryGetInt32(out var erVal)
                            ? CharacterTtsConfig.ClampEdgeRate(erVal)
                            : 0;
                        if (pitch != 0 || rate != 0)
                            _voiceProsodyOverrides[prop.Name] = (pitch, rate);
                        else
                            _voiceProsodyOverrides.Remove(prop.Name);
                    }
                }
            }
            else
            {
                LoadCustomCharactersIntoCollection();
            }

            RebuildMusicProviders(savedMusicOrder, disabledMusicProviders);

            var secureWebRemoteToken = await _secureStorage.GetApiKeyAsync(WebRemoteTokenCredentialService);
            string resolvedWebRemoteToken;
            if (!string.IsNullOrWhiteSpace(secureWebRemoteToken))
            {
                resolvedWebRemoteToken = secureWebRemoteToken.Trim();
                _persistedWebRemoteToken = resolvedWebRemoteToken;
            }
            else if (!string.IsNullOrWhiteSpace(legacyWebRemoteToken))
            {
                resolvedWebRemoteToken = legacyWebRemoteToken.Trim();
                await _secureStorage.SaveApiKeyAsync(WebRemoteTokenCredentialService, resolvedWebRemoteToken);
                _persistedWebRemoteToken = resolvedWebRemoteToken;
            }
            else
            {
                resolvedWebRemoteToken = Services.WebRemote.LanAddressResolver.GenerateAccessToken();
                _persistedWebRemoteToken = null;
            }

            _loadingWebRemote = true;
            WebRemoteToken = resolvedWebRemoteToken;
            _webRemoteTokenDirty = false;
            _loadingWebRemote = false;

            // 画像开关初值在设置加载完成后同步给服务（主窗口加载路径也会再同步一次）
            if (_listeningProfile != null)
                _listeningProfile.Enabled = ListenerProfileEnabled;

            // Align settings editor selection with persisted active character and apply overrides
            SelectedCharacter = Characters.FirstOrDefault(c =>
                string.Equals(c.Id, SelectedCharacterId, StringComparison.OrdinalIgnoreCase)) ?? Characters[0];
            if (SelectedCharacter != null)
                LoadCharacterOverrides(SelectedCharacter);

            // active 服务档案装配：扁平字段为权威；Key 专槽优先、旧单槽回退（唯一回退点）。
            // 回退命中即同步镜像写专槽完成一次性迁移——同步 await 在 _saveGate 内顺序化，
            // 消除与用户随后保存写同槽的竞态
            var resolvedPresetId = diskActivePreset;
            var resolvedEndpointId = string.Empty;
            if (string.IsNullOrEmpty(resolvedPresetId))
            {
                var inferred = LlmProviderCatalog.InferPresetFromConfig(diskActiveProvider, BaseUrl);
                resolvedPresetId = inferred.PresetId;
                resolvedEndpointId = inferred.EndpointId;
            }
            else if (!string.Equals(resolvedPresetId, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase))
            {
                var diskSpec = LlmProviderCatalog.FindPreset(resolvedPresetId);
                if (diskSpec == null ||
                    diskSpec.IsCustom ||
                    !diskSpec.Endpoints.Any(e => string.Equals(e.Protocol, diskActiveProvider, StringComparison.OrdinalIgnoreCase)))
                {
                    // 盘上手改配置出现预设与协议矛盾（如 llm_active_preset=deepseek 但 llm_provider=local）：
                    // 优先按 (provider, baseUrl) 重新反推；若仍不兼容则回退 custom，保持三元组自洽
                    var inferred = LlmProviderCatalog.InferPresetFromConfig(diskActiveProvider, BaseUrl);
                    var inferredSpec = LlmProviderCatalog.FindPreset(inferred.PresetId);
                    if (inferredSpec != null &&
                        !inferredSpec.IsCustom &&
                        inferredSpec.Endpoints.Any(e => string.Equals(e.Protocol, diskActiveProvider, StringComparison.OrdinalIgnoreCase)))
                    {
                        resolvedPresetId = inferred.PresetId;
                        resolvedEndpointId = inferred.EndpointId;
                    }
                    else
                    {
                        resolvedPresetId = LlmProviderCatalog.CustomId;
                        resolvedEndpointId = string.Empty;
                    }
                }
            }

            var presetProfiles = parsedPresetProfiles ??
                new Dictionary<string, LlmPresetProfile>(StringComparer.OrdinalIgnoreCase);
            var profiles = parsedProfiles ?? new Dictionary<string, LlmProfile>();
            var domainKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string? activeKey = null;
            if (string.Equals(resolvedPresetId, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase))
            {
                activeKey = await _secureStorage.GetApiKeyAsync(LlmCredentialSlot(diskActiveProvider));
                if (string.IsNullOrEmpty(activeKey) && !string.IsNullOrEmpty(legacyKey))
                {
                    activeKey = legacyKey;
                    try
                    {
                        await _secureStorage.SaveApiKeyAsync(LlmCredentialSlot(diskActiveProvider), activeKey);
                    }
                    catch (Exception migrateEx)
                    {
                        Log.Debug(migrateEx, "Legacy LLM key slot migration failed");
                    }
                }

                var activeProfile = new LlmProfile { BaseUrl = BaseUrl, Model = Model };
                if (!string.IsNullOrEmpty(activeKey))
                {
                    activeProfile.ApiKey = activeKey;
                    ApiKey = activeKey;
                }
                profiles[diskActiveProvider] = activeProfile;
            }
            else
            {
                var presetSpec = LlmProviderCatalog.FindPreset(resolvedPresetId)!;
                if (string.IsNullOrEmpty(resolvedEndpointId))
                {
                    var inferred = LlmProviderCatalog.InferPresetFromConfig(diskActiveProvider, BaseUrl);
                    if (string.Equals(inferred.PresetId, presetSpec.Id, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(inferred.EndpointId))
                    {
                        resolvedEndpointId = inferred.EndpointId;
                    }
                    else if (presetProfiles.TryGetValue(presetSpec.Id, out var savedPreset) &&
                             !string.IsNullOrEmpty(savedPreset.EndpointId) &&
                             LlmProviderCatalog.FindEndpoint(presetSpec, savedPreset.EndpointId) is { } savedEp &&
                             string.Equals(savedEp.Protocol, diskActiveProvider, StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedEndpointId = savedEp.Id;
                    }
                    else
                    {
                        resolvedEndpointId = (LlmProviderCatalog.FindMatchingEndpointForProtocol(presetSpec, diskActiveProvider, null)
                                              ?? presetSpec.Endpoints.FirstOrDefault())?.Id ?? string.Empty;
                    }
                }

                if (RequiresApiKey(diskActiveProvider))
                {
                    var activeSlot = LlmPresetCredentialSlot(presetSpec.Id, resolvedEndpointId);
                    activeKey = await _secureStorage.GetApiKeyAsync(activeSlot);
                    if (string.IsNullOrEmpty(activeKey))
                    {
                        var migratedKey = string.Empty;
                        var defaultPresetSlot = LlmPresetCredentialSlot(presetSpec.Id);
                        var migratedFromDefaultPresetSlot = false;
                        if (!string.Equals(activeSlot, defaultPresetSlot, StringComparison.OrdinalIgnoreCase))
                        {
                            migratedKey = await _secureStorage.GetApiKeyAsync(defaultPresetSlot);
                            migratedFromDefaultPresetSlot = !string.IsNullOrEmpty(migratedKey);
                        }
                        if (string.IsNullOrEmpty(migratedKey))
                            migratedKey = await _secureStorage.GetApiKeyAsync(LlmCredentialSlot(diskActiveProvider));
                        if (string.IsNullOrEmpty(migratedKey))
                            migratedKey = legacyKey;
                        if (!string.IsNullOrEmpty(migratedKey))
                        {
                            activeKey = migratedKey;
                            try
                            {
                                await _secureStorage.SaveApiKeyAsync(activeSlot, activeKey);
                                // 端点显式从默认主槽拆出独立域（如智谱 Anthropic 兼容）时，迁走后清理默认槽里的旧副本，
                                // 避免用户随后切去通用 OpenAI 端点时把套餐 Key 异步回填出来（回滚旧版仍可由 llm.{provider}/llm 槽兜底）
                                var resolvedEndpoint = LlmProviderCatalog.FindEndpoint(presetSpec, resolvedEndpointId);
                                if (migratedFromDefaultPresetSlot &&
                                    !string.IsNullOrWhiteSpace(resolvedEndpoint?.CredentialDomainOverride))
                                {
                                    _secureStorage.DeleteApiKey(defaultPresetSlot);
                                }
                            }
                            catch (Exception migrateEx)
                            {
                                Log.Debug(migrateEx, "Legacy LLM key migration to preset slot failed");
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(activeKey))
                    {
                        ApiKey = activeKey;
                        domainKeys[activeSlot] = activeKey;
                    }
                }

                presetProfiles[presetSpec.Id] = new LlmPresetProfile(
                    resolvedEndpointId,
                    diskActiveProvider,
                    BaseUrl,
                    Model,
                    activeKey ?? string.Empty);
            }

            _llmProfiles = profiles;
            _llmPresetProfiles = presetProfiles;
            _llmPresetDomainKeys = domainKeys;
            ActivePresetId = resolvedPresetId;
            SelectedEndpointId = resolvedEndpointId;
            _lastProvider = diskActiveProvider;

            ConfigureLlm();

            // 账号昵称查询依赖本地音乐代理，就绪后由 RefreshAccountStatusAsync 刷新；
            // 加载期只按 cookie 有无恢复基础状态，避免误显示"未登录"，也不发网络请求
            if (!string.IsNullOrEmpty(_accounts.NeteaseCookie))
                SetNeteaseAccountStatus(() => AppLanguage.T("已登录", "Signed in"));
            if (!string.IsNullOrEmpty(_accounts.KugouCookie))
                SetKugouAccountStatus(() => AppLanguage.T("已登录", "Signed in"));

            if (_audius != null)
            {
                try
                {
                    await _audius.LoadAsync(cancellationToken);
                    SetAudiusStatus(_audius.HasApiKey
                        ? () => AppLanguage.T("API Key 已安全保存", "API Key saved securely")
                        : () => AppLanguage.T("公开无 Key 模式", "Public mode without an API Key"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning("Audius API Key could not be loaded: {Type}", ex.GetType().Name);
                    SetAudiusStatus(() => AppLanguage.T("API Key 读取失败", "Could not load API Key"));
                }
            }

            if (_jamendo != null)
            {
                try
                {
                    await _jamendo.LoadAsync(cancellationToken);
                    SetJamendoStatus(_jamendo.HasClientId
                        ? () => AppLanguage.T("Client ID 已安全保存", "Client ID saved securely")
                        : () => AppLanguage.T("未配置", "Not configured"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning("Jamendo Client ID could not be loaded: {Type}", ex.GetType().Name);
                    SetJamendoStatus(() => AppLanguage.T("Client ID 读取失败", "Could not load Client ID"));
                }
            }

            if (_soundCloud != null)
            {
                try
                {
                    await _soundCloud.LoadAsync(cancellationToken);
                    SetSoundCloudStatus(_soundCloud.HasCredentials
                        ? () => AppLanguage.T("凭据已安全保存", "Credentials saved securely")
                        : () => AppLanguage.T("未配置", "Not configured"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning("SoundCloud credentials could not be loaded: {Type}", ex.GetType().Name);
                    SetSoundCloudStatus(() => AppLanguage.T("凭据读取失败", "Could not load credentials"));
                }
            }

            if (_openSubsonic != null)
            {
                try
                {
                    await _openSubsonic.LoadAsync(cancellationToken);
                    OpenSubsonicServerUrl = _openSubsonic.ServerUrl;
                    OpenSubsonicUsername = _openSubsonic.Username;
                    if (_openSubsonic.IsConfigured)
                        SetOpenSubsonicStatus(() => AppLanguage.T("已配置私有曲库", "Private library configured"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning(ex, "OpenSubsonic configuration could not be loaded");
                    SetOpenSubsonicStatus(() => AppLanguage.T("私有曲库配置读取失败", "Could not load private library configuration"));
                }
            }

            // 加载完成即建立角色签名基线：启动后的第一次无关保存（主题/简洁模式）不会误触发事件
            _lastCharacterSignature = BuildCharacterSignature();

            // 字段内容归属对齐：加载 await 窗口被用户切过下拉时（切换订阅被 _isLoading
            // 屏蔽、字段仍是盘上 active 的值），以盘上 active 为存回归属基准重放一次换档，
            // 治愈"下拉指着新服务、字段还是旧服务配置"的错位——归属基准必须是盘上值而非
            // SelectedProvider 现值，否则旧服务配置会被写进新服务档案并随保存持久化
            var tailProvider = NormalizeProvider(SelectedProvider);
            if (tailProvider != _lastProvider)
                HandleProviderChanged(tailProvider, triggerModelRefresh: false);
            _lastProvider = NormalizeProvider(SelectedProvider);
            LlmNeedsApiKey = RequiresApiKey(_lastProvider);
            SyncPresetChromeUi();

            // 此时 llm_* 全部字段已读取完，补拉模型候选（加载期赋值被 _isLoading 屏蔽；
            // 云端 Key 从凭据槽回填晚到时由 ApiKey 触发源自动重拉）
            _ = RefreshLocalModelsAsync();

            // 若磁盘保存的天气城市名与当前界面语言文字不匹配（例如英文界面下仍保存着"成都"），按当前语言异步刷新显示名
            _ = RelocalizeWeatherCityAsync(onlyWhenScriptMismatches: true);

            // 必须是 try 的最后一条语句：加载流程完整跑完才放行保存；中途任何异常都会
            // 跳过本语句，让 SaveAsync 的加载守卫把停留在半加载/全默认态的 VM 挡在写盘
            // 之外。盘上文件缺失/损坏读到 null 也算跑完（损坏时无数据可保）；已知缺口：
            // 文件被杀软/同步工具瞬时锁住读不出时同样算跑完，守卫不会拦下随后的保存
            _settingsStateLoaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load settings");
        }
        finally
        {
            _isLoading = false;
        }
    }

    public (string VoiceId, string Personality)? GetOverride(string characterId)
    {
        return _overrides.TryGetValue(characterId, out var ov) ? ov : null;
    }

    public (int PitchHz, int RatePct) GetVoiceProsodyOverride(string characterId)
    {
        if (string.IsNullOrWhiteSpace(characterId))
            return (0, 0);
        return _voiceProsodyOverrides.TryGetValue(characterId, out var prosody)
            ? prosody
            : (0, 0);
    }

    // Edge 神经音色不能跨语种朗读（实测英语音色遇中文台词返回空音频，日语音色把中文念成
    // 日文）。DJ 只说中文或英文：英语音色只在英文界面提供，其它语种的音色一律不用；
    // 中文音色读英文台词可行，两种界面语言下都保留
    internal static bool VoiceSupportedForLanguage(string? voiceId, string? language)
    {
        // 音色 Id 形如 zh-CN-XiaoxiaoNeural / en-US-AriaNeural，首段是语种；
        // 内置旧音色（female-shaonv 等）没有语种前缀，都是中文
        var voiceLanguage = voiceId is { Length: > 2 } && voiceId[2] == '-'
            ? voiceId[..2].ToLowerInvariant()
            : "zh";
        return voiceLanguage == "zh"
               || (voiceLanguage == "en" && string.Equals(language, "en", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 主播在当前界面语言下实际生效的音色，回退链与设置页编辑表单一致：
    /// 已保存音色 → 主播默认音色 → 首个可用音色。DJ 取音色必须走这里：切换界面语言后，
    /// 旧配置里的英语音色（或已移除的其它语种音色）不再可用，直接沿用会让 DJ 念不出声或乱读。
    /// </summary>
    public string ResolveEffectiveVoiceId(CharacterProfile character)
    {
        var ov = character.IsCustom ? null : GetOverride(character.Id);
        var voiceId = ov?.VoiceId ?? character.VoiceId;
        if (VoiceSupportedForLanguage(voiceId, SelectedLanguage))
            return voiceId;

        var fallback = ov != null ? character.VoiceId : Voices[0].Id;
        return VoiceSupportedForLanguage(fallback, SelectedLanguage) ? fallback : Voices[0].Id;
    }

    private async Task ConnectOpenSubsonicAsync()
    {
        if (_openSubsonic == null) return;
        IsConnectingOpenSubsonic = true;
        SetOpenSubsonicStatus(() => AppLanguage.T("正在测试私有曲库连接…", "Testing private library connection…"));
        try
        {
            await _openSubsonic.ConnectAsync(OpenSubsonicServerUrl, OpenSubsonicUsername,
                OpenSubsonicPassword, _lifetimeCts.Token);
            OpenSubsonicPassword = string.Empty;
            SetOpenSubsonicStatus(() => AppLanguage.T("连接成功，配置已安全保存", "Connected; configuration saved securely"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Warning("OpenSubsonic connection test failed: {Type}", ex.GetType().Name);
            SetOpenSubsonicStatus(() => AppLanguage.T("连接失败，请检查地址、账号和网络", "Connection failed; check server, credentials and network"));
        }
        finally { IsConnectingOpenSubsonic = false; }
    }

    private void DisconnectOpenSubsonic()
    {
        if (_openSubsonic == null) return;
        try
        {
            _openSubsonic.Disconnect();
            OpenSubsonicPassword = string.Empty;
            SetOpenSubsonicStatus(() => AppLanguage.T("已断开私有曲库", "Private library disconnected"));
        }
        catch (Exception ex)
        {
            Log.Warning("OpenSubsonic disconnect failed: {Type}", ex.GetType().Name);
            SetOpenSubsonicStatus(() => AppLanguage.T("断开失败，请重试", "Could not disconnect; try again"));
        }
    }

    private async Task SaveAudiusApiKeyAsync()
    {
        if (_audius == null) return;
        if (string.IsNullOrWhiteSpace(AudiusApiKeyInput))
        {
            SetAudiusStatus(() => AppLanguage.T("请输入 Audius API Key", "Enter an Audius API Key"));
            return;
        }
        try
        {
            await _audius.SaveApiKeyAsync(AudiusApiKeyInput, _lifetimeCts.Token);
            AudiusApiKeyInput = string.Empty;
            SetAudiusStatus(() => AppLanguage.T("API Key 已安全保存", "API Key saved securely"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning("Audius API Key save failed: {Type}", ex.GetType().Name);
            SetAudiusStatus(() => AppLanguage.T("保存失败，请检查 Key 并重试", "Could not save the API Key; check it and retry"));
        }
    }

    private void ClearAudiusApiKey()
    {
        if (_audius == null) return;
        try
        {
            _audius.ClearApiKey();
            AudiusApiKeyInput = string.Empty;
            SetAudiusStatus(() => AppLanguage.T("已切换到公开无 Key 模式", "Switched to public mode without an API Key"));
        }
        catch (Exception ex)
        {
            Log.Warning("Audius API Key clear failed: {Type}", ex.GetType().Name);
            SetAudiusStatus(() => AppLanguage.T("清除失败，请重试", "Could not clear the API Key; try again"));
        }
    }

    private async Task SaveJamendoClientIdAsync()
    {
        if (_jamendo == null) return;
        if (string.IsNullOrWhiteSpace(JamendoClientIdInput))
        {
            SetJamendoStatus(() => AppLanguage.T("请输入 Jamendo Client ID", "Enter a Jamendo Client ID"));
            return;
        }
        try
        {
            await _jamendo.SaveClientIdAsync(JamendoClientIdInput, _lifetimeCts.Token);
            JamendoClientIdInput = string.Empty;
            SetJamendoStatus(() => AppLanguage.T("Client ID 已安全保存", "Client ID saved securely"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning("Jamendo Client ID save failed: {Type}", ex.GetType().Name);
            SetJamendoStatus(() => AppLanguage.T("保存失败，请检查 Client ID 并重试", "Could not save the Client ID; check it and retry"));
        }
    }

    private void ClearJamendoClientId()
    {
        if (_jamendo == null) return;
        try
        {
            _jamendo.ClearClientId();
            JamendoClientIdInput = string.Empty;
            SetJamendoStatus(() => AppLanguage.T("未配置", "Not configured"));
        }
        catch (Exception ex)
        {
            Log.Warning("Jamendo Client ID clear failed: {Type}", ex.GetType().Name);
            SetJamendoStatus(() => AppLanguage.T("清除失败，请重试", "Could not clear the Client ID; try again"));
        }
    }

    private async Task SaveSoundCloudCredentialsAsync()
    {
        if (_soundCloud == null) return;
        if (string.IsNullOrWhiteSpace(SoundCloudClientIdInput) ||
            string.IsNullOrWhiteSpace(SoundCloudClientSecretInput))
        {
            SetSoundCloudStatus(() => AppLanguage.T(
                "请输入 SoundCloud Client ID 与 Client Secret",
                "Enter both SoundCloud Client ID and Client Secret"));
            return;
        }
        try
        {
            await _soundCloud.SaveCredentialsAsync(
                SoundCloudClientIdInput,
                SoundCloudClientSecretInput,
                _lifetimeCts.Token);
            SoundCloudClientIdInput = string.Empty;
            SoundCloudClientSecretInput = string.Empty;
            SetSoundCloudStatus(() => AppLanguage.T("凭据已安全保存", "Credentials saved securely"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning("SoundCloud credentials save failed: {Type}", ex.GetType().Name);
            SetSoundCloudStatus(() => AppLanguage.T(
                "保存失败，请检查 Client ID 与 Client Secret 并重试",
                "Could not save credentials; check Client ID and Client Secret and retry"));
        }
    }

    private void ClearSoundCloudCredentials()
    {
        if (_soundCloud == null) return;
        try
        {
            _soundCloud.ClearCredentials();
            SoundCloudClientIdInput = string.Empty;
            SoundCloudClientSecretInput = string.Empty;
            SetSoundCloudStatus(() => AppLanguage.T("未配置", "Not configured"));
        }
        catch (Exception ex)
        {
            Log.Warning("SoundCloud credentials clear failed: {Type}", ex.GetType().Name);
            SetSoundCloudStatus(() => AppLanguage.T("清除失败，请重试", "Could not clear credentials; try again"));
        }
    }

    /// <summary>手输城市文本（节流后）：弃坐标回到自由文本路径并弹联想候选；空文本回 IP 定位。直测入口。</summary>
    internal async Task HandleWeatherCityTypedAsync(string? text)
    {
        var query = text?.Trim() ?? string.Empty;
        WeatherCitySuggestions = Array.Empty<GeoPlace>();
        WeatherCityNoMatch = false;
        WeatherCitySearchFailed = false;

        if (query.Length == 0)
        {
            // 清空回到 IP 自动定位；bump 代次作废在途搜索，防迟到结果在清空后弹候选
            _ = Interlocked.Increment(ref _weatherSearchEpoch);
            _ = Interlocked.Increment(ref _weatherRelocalizeEpoch);
            _selectedWeatherPlaceName = null;
            _suppressedWeatherSearchText = null;
            WeatherLatitude = null;
            WeatherLongitude = null;
            return;
        }
        // 加载/点选/定位落定的标准名原样保留：确认态不弹联想；同样作废在途搜索
        if (string.Equals(query, _selectedWeatherPlaceName, StringComparison.Ordinal))
        {
            _suppressedWeatherSearchText = null;
            _ = Interlocked.Increment(ref _weatherSearchEpoch);
            return;
        }
        // 语言自动本地化改写（未确认自由文本场景）：跳过一次联想与清坐标，仅消费本轮赋值
        if (!string.IsNullOrEmpty(_suppressedWeatherSearchText) &&
            string.Equals(query, _suppressedWeatherSearchText, StringComparison.Ordinal))
        {
            _suppressedWeatherSearchText = null;
            _ = Interlocked.Increment(ref _weatherSearchEpoch);
            return;
        }
        _suppressedWeatherSearchText = null;
        _ = Interlocked.Increment(ref _weatherRelocalizeEpoch);

        // 改写为不同文本：坐标作废（自由文本经 geocoding 解析），由用户点选候选升级回坐标直取
        WeatherLatitude = null;
        WeatherLongitude = null;

        var epoch = ++_weatherSearchEpoch;
        IReadOnlyList<GeoPlace>? places;
        try
        {
            places = await _weather.SearchPlacesAsync(query, _lifetimeCts.Token);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        if (_disposed != 0 || epoch != Volatile.Read(ref _weatherSearchEpoch))
            return;
        if (places == null)
        {
            WeatherCitySearchFailed = true;
            return;
        }
        if (places.Count == 0)
        {
            WeatherCityNoMatch = true;
            return;
        }
        WeatherCitySuggestions = places;
    }

    /// <summary>点选联想候选：落定标准名 + 坐标并跟随保存（同主题切换即存语义）。</summary>
    private void SelectWeatherCity(GeoPlace place) => ApplyWeatherPlace(place);

    private async Task LocateWeatherCityAsync()
    {
        if (IsWeatherLocating)
            return;
        IsWeatherLocating = true;
        try
        {
            GeoPlace? place = null;
            try
            {
                place = await _weather.LocateByIpAsync(_lifetimeCts.Token);
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
                return;
            }
            if (place == null)
            {
                SetStatusMessage(() => AppLanguage.T("定位失败，请直接搜索城市名", "Could not locate; search for a city instead"));
                return;
            }
            var located = place;
            ApplyWeatherPlace(located);
            SetStatusMessage(() => AppLanguage.T($"已定位：{located.Name}", $"Located: {located.Name}"));
        }
        catch (Exception ex)
        {
            Log.Warning("Weather IP locate failed: {Type}", ex.GetType().Name);
            SetStatusMessage(() => AppLanguage.T("定位失败，请直接搜索城市名", "Could not locate; search for a city instead"));
        }
        finally
        {
            IsWeatherLocating = false;
        }
    }

    private void ApplyWeatherPlace(GeoPlace place)
    {
        _ = Interlocked.Increment(ref _weatherRelocalizeEpoch);
        _suppressedWeatherSearchText = null;
        WeatherCity = place.Name;
        _selectedWeatherPlaceName = place.Name;
        WeatherLatitude = place.Latitude;
        WeatherLongitude = place.Longitude;
        WeatherCitySuggestions = Array.Empty<GeoPlace>();
        WeatherCityNoMatch = false;
        WeatherCitySearchFailed = false;
        RequestUiStateSave();
    }

    /// <summary>
    /// 语言切换或启动加载后按当前界面语言刷新已配置的城市显示名（例如 "成都" ↔ "Chengdu"）：
    /// 保留原有经纬度并抑制联想弹窗；查询失败或无匹配时保持原值不动。
    /// </summary>
    internal async Task RelocalizeWeatherCityAsync(bool onlyWhenScriptMismatches)
    {
        if (_disposed != 0)
            return;
        var currentCity = WeatherCity?.Trim();
        if (string.IsNullOrEmpty(currentCity))
            return;

        var targetLang = AppLanguage.Current == "en" ? "en" : "zh";
        if (onlyWhenScriptMismatches)
        {
            var hasCjk = ContainsCjk(currentCity);
            if ((targetLang == "en" && !hasCjk) || (targetLang == "zh" && hasCjk))
                return;
        }

        if (string.Equals(currentCity, "当前位置", StringComparison.Ordinal) ||
            string.Equals(currentCity, "Current location", StringComparison.OrdinalIgnoreCase))
        {
            var fallback = AppLanguage.T("当前位置", "Current location");
            if (!string.Equals(currentCity, fallback, StringComparison.Ordinal))
                ApplyRelocalizedWeatherCity(currentCity, fallback);
            return;
        }

        var relocalizeEpoch = Interlocked.Increment(ref _weatherRelocalizeEpoch);
        IReadOnlyList<GeoPlace>? places;
        try
        {
            places = await _weather.SearchPlacesAsync(currentCity, _lifetimeCts.Token);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Weather city relocalization failed");
            return;
        }

        if (_disposed != 0 ||
            places == null ||
            places.Count == 0 ||
            !string.Equals(WeatherCity?.Trim(), currentCity, StringComparison.Ordinal) ||
            !string.Equals(AppLanguage.Current == "en" ? "en" : "zh", targetLang, StringComparison.Ordinal) ||
            relocalizeEpoch != Volatile.Read(ref _weatherRelocalizeEpoch))
        {
            return;
        }

        GeoPlace? matched = null;
        if (WeatherLatitude is { } lat && WeatherLongitude is { } lon)
        {
            matched = places
                .Select(p => (Place: p, DistSq: (p.Latitude - lat) * (p.Latitude - lat) + (p.Longitude - lon) * (p.Longitude - lon)))
                .Where(x => x.DistSq <= 1.0)
                .OrderBy(x => x.DistSq)
                .Select(x => x.Place)
                .FirstOrDefault();
        }
        matched ??= places[0];

        var localizedName = matched.Name?.Trim();
        if (string.IsNullOrEmpty(localizedName) || string.Equals(localizedName, currentCity, StringComparison.Ordinal))
            return;

        ApplyRelocalizedWeatherCity(currentCity, localizedName);
    }

    private void ApplyRelocalizedWeatherCity(string previousCity, string localizedName)
    {
        if (string.Equals(_selectedWeatherPlaceName, previousCity, StringComparison.Ordinal))
            _selectedWeatherPlaceName = localizedName;
        else
            _suppressedWeatherSearchText = localizedName;
        WeatherCity = localizedName;
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '\u4e00' and <= '\u9fff')
                return true;
        }
        return false;
    }

    private void SetAudiusStatus(Func<string> factory)
    {
        _audiusStatusFactory = factory;
        AudiusStatus = factory();
    }

    private void SetJamendoStatus(Func<string> factory)
    {
        _jamendoStatusFactory = factory;
        JamendoStatus = factory();
    }

    private void SetSoundCloudStatus(Func<string> factory)
    {
        _soundCloudStatusFactory = factory;
        SoundCloudStatus = factory();
    }

    private void SetOpenSubsonicStatus(Func<string> factory)
    {
        _openSubsonicStatusFactory = factory;
        OpenSubsonicStatus = factory();
    }

    private void SetVoicePreviewStatus(Func<string> factory)
    {
        _voicePreviewStatusFactory = factory;
        VoicePreviewStatus = factory();
    }

    private void ClearVoicePreviewStatus()
    {
        _voicePreviewStatusFactory = null;
        VoicePreviewStatus = string.Empty;
    }

    /// <summary>
    /// 音源逐源连接诊断：聚合服务对每个源做 limit 1 轻量探测，结果按结构化分类渲染
    /// （复用搜索状态行的 FormatSourceStatus，含未登录/风控/接口失效等恢复建议）。
    /// </summary>
    private async Task DiagnoseSourcesAsync()
    {
        if (_musicSearch is not IMusicSourceBroker multi)
        {
            SetSourceDiagnostics(() => AppLanguage.T(
                "聚合音源服务不可用。", "The aggregated music service is unavailable."));
            return;
        }

        IsDiagnosingSources = true;
        try
        {
            if (HasExperimentalProviders)
                await RefreshAccountStatusAsync();
            var report = (await multi.DiagnoseAsync(_lifetimeCts.Token)).ToList();
            var health = multi.GetHealthSnapshots()
                .ToDictionary(item => item.SourceName, StringComparer.OrdinalIgnoreCase);
            var activeIds = MusicProviders.Where(p => p.Enabled)
                .Select(p => p.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var descriptorByName = multi.GetProviderDescriptors()
                .ToDictionary(d => d.DisplayName, StringComparer.OrdinalIgnoreCase);
            var manifest = ProviderManifest.LoadFromBaseDirectory();
            // 文案在工厂里现算：语言切换时经 _onLanguageChanged 重建成当前语言
            SetSourceDiagnostics(() =>
            {
                var sourceLines = report.Count == 0
                    ? AppLanguage.T("没有可诊断的音源。", "No music sources to diagnose.")
                    : string.Join("\n", report.Select(item =>
                    {
                        var lines = new List<string> { PlaylistViewModel.FormatSourceStatus(item) };
                        if (health.TryGetValue(item.Name, out var snapshot))
                            lines.Add("  " + FormatSourceHealth(snapshot));
                        var providerId = descriptorByName.TryGetValue(item.Name, out var desc)
                            ? desc.Id
                            : item.Name;
                        var enabled = descriptorByName.Count == 0 || MusicProviders.Count == 0 || activeIds.Contains(providerId);
                        var detail = FormatProviderDiagnosticDetail(providerId, enabled, manifest);
                        if (!string.IsNullOrWhiteSpace(detail))
                            lines.Add("  " + SensitiveDataSanitizer.Sanitize(detail));
                        return string.Join("\n", lines);
                    }));
                if (!HasExperimentalProviders) return sourceLines;
                return sourceLines + "\n" + AppLanguage.T("网易云账号：", "NetEase account: ") +
                    NeteaseAccountStatus + "\n" +
                    AppLanguage.T("酷狗账号：", "Kugou account: ") + KugouAccountStatus;
            });
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Source diagnostics failed");
            SetSourceDiagnostics(() => AppLanguage.T("诊断失败，请稍后重试。", "Diagnostics failed; try again later."));
        }
        finally
        {
            IsDiagnosingSources = false;
        }
    }

    private void SetSourceDiagnostics(Func<string> factory)
    {
        _sourceDiagnosticsFactory = factory;
        SourceDiagnosticsText = factory();
    }

    private static string FormatSourceHealth(SourceHealthSnapshot snapshot)
    {
        var search = snapshot.LastSearchSuccessUtc?.ToLocalTime().ToString("g") ??
            AppLanguage.T("无记录", "none");
        var resolution = snapshot.LastResolutionSuccessUtc?.ToLocalTime().ToString("g") ??
            AppLanguage.T("无记录", "none");
        var circuit = snapshot.CircuitRemaining > TimeSpan.Zero
            ? AppLanguage.T($"熔断 {Math.Ceiling(snapshot.CircuitRemaining.TotalSeconds):0} 秒",
                $"circuit open {Math.Ceiling(snapshot.CircuitRemaining.TotalSeconds):0}s")
            : AppLanguage.T("熔断关闭", "circuit closed");
        return AppLanguage.T(
            $"近 20 条记录 {snapshot.RecentSuccessCount}/{snapshot.RecentRequestCount} 次接口正常响应；搜索成功 {search}；播放解析成功 {resolution}；{circuit}",
            $"Valid API responses {snapshot.RecentSuccessCount}/{snapshot.RecentRequestCount} in recent 20 records; search success {search}; media resolution success {resolution}; {circuit}");
    }

    private string FormatProviderDiagnosticDetail(string providerId, bool enabled, ProviderManifest manifest)
    {
        var enabledLabel = enabled
            ? AppLanguage.T("启用状态：已启用", "Enabled: yes")
            : AppLanguage.T("启用状态：已停用", "Enabled: no");
        var specific = providerId.Trim().ToLowerInvariant() switch
        {
            "local" => FormatLocalDiagnostics(),
            "opensubsonic" => FormatOpenSubsonicDiagnostics(),
            "audius" => FormatAudiusDiagnostics(),
            "jamendo" => FormatJamendoDiagnostics(),
            "soundcloud" => FormatSoundCloudDiagnostics(),
            "netease" => FormatNeteaseDiagnostics(manifest),
            "kugou" => FormatKugouDiagnostics(manifest),
            "youtube" => FormatYouTubeDiagnostics(),
            _ => string.Empty
        };
        return string.IsNullOrWhiteSpace(specific) ? enabledLabel : $"{enabledLabel}；{specific}";
    }

    private string FormatLocalDiagnostics()
    {
        if (_localLibrary == null)
            return AppLanguage.T("本地曲库就绪", "local library ready");
        var count = _localLibrary.TrackCount;
        return AppLanguage.T($"已索引 {count} 首本地曲目", $"{count} local track(s) indexed");
    }

    private string FormatOpenSubsonicDiagnostics()
    {
        if (_openSubsonic == null || !_openSubsonic.IsConfigured)
            return AppLanguage.T("账号：未配置服务器", "account: server not configured");
        var quality = NormalizeOpenSubsonicQuality(SelectedOpenSubsonicQuality);
        return AppLanguage.T($"账号：已配置私有服务器；传输音质：{quality}", $"account: private server configured; quality: {quality}");
    }

    private string FormatAudiusDiagnostics()
        => _audius?.HasApiKey == true
            ? AppLanguage.T("账号：已配置 API Key", "account: API Key configured")
            : AppLanguage.T("账号：公开无 Key 模式", "account: public no-key mode");

    private string FormatJamendoDiagnostics()
        => _jamendo?.IsConfigured == true
            ? AppLanguage.T("账号：已配置 Client ID", "account: Client ID configured")
            : AppLanguage.T("账号：未配置 Client ID", "account: Client ID not configured");

    private string FormatSoundCloudDiagnostics()
        => _soundCloud?.IsConfigured == true
            ? AppLanguage.T("账号：已配置 OAuth 凭据", "account: OAuth credentials configured")
            : AppLanguage.T("账号：未配置 Client ID / Secret", "account: Client ID & Secret not configured");

    private string FormatNeteaseDiagnostics(ProviderManifest manifest)
    {
        var accountPart = string.IsNullOrEmpty(_accounts.NeteaseCookie)
            ? AppLanguage.T("账号：未登录（仅免费曲库）；权益：无会员", "account: signed out (free catalog only); rights: free")
            : _lastNeteaseSnapshot is { IsValid: true } snap
                ? (snap.VipType > 0
                    ? AppLanguage.T($"账号：{snap.Nickname}；权益：黑胶 VIP（类型 {snap.VipType}）", $"account: {snap.Nickname}; rights: Vinyl VIP (type {snap.VipType})")
                    : AppLanguage.T($"账号：{snap.Nickname}；权益：免费账号（付费曲目仅试听）", $"account: {snap.Nickname}; rights: free tier (VIP tracks preview-only)"))
                : AppLanguage.T("账号：登录态待刷新或已失效", "account: session expired or unverified");

        var proxyVer = FormatBundledVersion(
            "NeteaseCloudMusicApi",
            manifest.EvaluateNetease(),
            MusicApiServer.ReadBundledProxyVersion("server", "NeteaseCloudMusicApi"));
        var nodeSummary = EnvironmentManager.GetNodeRuntimeSummary();
        return AppLanguage.T(
            $"{accountPart}；版本：{proxyVer}（{nodeSummary}）",
            $"{accountPart}; version: {proxyVer} ({nodeSummary})");
    }

    private string FormatKugouDiagnostics(ProviderManifest manifest)
    {
        string accountPart;
        if (string.IsNullOrEmpty(_accounts.KugouCookie))
        {
            accountPart = AppLanguage.T("账号：未登录；权益：未激活", "account: signed out; rights: inactive");
        }
        else if (_lastKugouSnapshot != null)
        {
            var rights = _lastKugouSnapshot.VipType > 0
                ? AppLanguage.T($"会员类型 {_lastKugouSnapshot.VipType}", $"VIP type {_lastKugouSnapshot.VipType}")
                : AppLanguage.T("免费账号", "free tier");
            var authState = _lastKugouSnapshot.HasAuth
                ? AppLanguage.T("播放授权就绪", "auth ready")
                : AppLanguage.T("播放授权未就绪", "auth pending");
            accountPart = AppLanguage.T($"账号：已登录；权益：{rights}（{authState}）", $"account: signed in; rights: {rights} ({authState})");
        }
        else
        {
            accountPart = AppLanguage.T("账号：已登录（权益待刷新）", "account: signed in (rights unverified)");
        }

        var dfidReady = _accounts.HasKugouDfid;
        var devicePart = dfidReady
            ? AppLanguage.T("设备：稳定设备身份与 dfid 已注册", "device: stable identity & dfid registered")
            : AppLanguage.T("设备：稳定设备身份已就绪（dfid 待注册）", "device: stable identity ready (dfid pending)");

        string riskPart;
        if (_kugouVerification == null)
        {
            riskPart = AppLanguage.T("风控：无验证记录", "risk: no challenge recorded");
        }
        else
        {
            var risk = _kugouVerification.GetRiskStatus();
            riskPart = risk.VerificationInProgress
                ? AppLanguage.T("风控：滑块验证进行中", "risk: verification in progress")
                : risk.HasRecentChallenge
                    ? (risk.AutoTriggerCooldownRemaining > TimeSpan.Zero
                        ? AppLanguage.T($"风控：近期命中 20028（自动弹窗冷却 {Math.Ceiling(risk.AutoTriggerCooldownRemaining.TotalSeconds):0} 秒）",
                            $"risk: recent 20028 challenge (auto-prompt cooldown {Math.Ceiling(risk.AutoTriggerCooldownRemaining.TotalSeconds):0}s)")
                        : AppLanguage.T("风控：近期命中 20028，可点击滑块验证", "risk: recent 20028 challenge; captcha available"))
                    : AppLanguage.T("风控：正常", "risk: clear");
        }

        var proxyVer = FormatBundledVersion(
            "KuGouMusicApi",
            manifest.EvaluateKugou(),
            MusicApiServer.ReadBundledProxyVersion("server-kugou"));
        var nodeSummary = EnvironmentManager.GetNodeRuntimeSummary();
        return AppLanguage.T(
            $"{accountPart}；{devicePart}；{riskPart}；版本：{proxyVer}（{nodeSummary}）",
            $"{accountPart}; {devicePart}; {riskPart}; version: {proxyVer} ({nodeSummary})");
    }

    /// <summary>
    /// 随包 Node 代理版本文案：优先取构建清单，清单缺失时回退读包内 package.json；
    /// 两者都没有则如实显示“未知”，不再臆造默认版本号。
    /// </summary>
    internal static string FormatBundledVersion(string label, ProviderVersionReport report, string? packageJsonFallback)
    {
        var installed = report.InstalledVersion ?? (string.IsNullOrWhiteSpace(packageJsonFallback) ? null : packageJsonFallback.Trim());
        if (installed == null)
        {
            return AppLanguage.T(
                $"{label} 未知（缺少随包组件清单）",
                $"{label} unknown (bundled component manifest missing)");
        }

        return string.Equals(installed, report.ExpectedVersion, StringComparison.Ordinal)
            ? AppLanguage.T($"{label} {installed}（固定版本）", $"{label} {installed} (pinned)")
            : AppLanguage.T(
                $"{label} {installed}（与固定版本 {report.ExpectedVersion} 不一致）",
                $"{label} {installed} (differs from pinned {report.ExpectedVersion})");
    }

    private string FormatYouTubeDiagnostics()
    {
        var hasBrowserCookie = !string.IsNullOrWhiteSpace(_accounts.YtdlpCookieBrowser);
        var accountRisk = hasBrowserCookie
            ? AppLanguage.T($"账号/风控：已启用 {_accounts.YtdlpCookieBrowser} 浏览器 Cookie", $"account/risk: {_accounts.YtdlpCookieBrowser} browser cookies enabled")
            : AppLanguage.T("账号/风控：匿名模式（未配置浏览器 Cookie，可能触发人机验证）", "account/risk: anonymous mode (no browser cookies; bot check may occur)");

        var status = YtdlpManager.GetStatus();
        string versionPart;
        if (!status.Installed)
        {
            versionPart = AppLanguage.T(
                $"版本：yt-dlp 未安装（固定版本 {YtdlpManager.PinnedVersion}）",
                $"version: yt-dlp not installed (pinned {YtdlpManager.PinnedVersion})");
        }
        else if (!status.MeetsMinimumSupportedVersion)
        {
            versionPart = AppLanguage.T(
                $"版本：yt-dlp {status.Version ?? "未知"}（低于最低支持版本 {YtdlpManager.MinimumSupportedVersion}，需更新至 {YtdlpManager.PinnedVersion}）",
                $"version: yt-dlp {status.Version ?? "unknown"} (below minimum {YtdlpManager.MinimumSupportedVersion}; update to {YtdlpManager.PinnedVersion})");
        }
        else if (!string.Equals(status.Version, YtdlpManager.PinnedVersion, StringComparison.Ordinal))
        {
            versionPart = AppLanguage.T(
                $"版本：yt-dlp {status.Version}（有可用更新：{YtdlpManager.PinnedVersion}）",
                $"version: yt-dlp {status.Version} (update available: {YtdlpManager.PinnedVersion})");
        }
        else
        {
            versionPart = AppLanguage.T(
                $"版本：yt-dlp {status.Version}（已是固定版本）",
                $"version: yt-dlp {status.Version} (up to date)");
        }

        return $"{accountRisk}；{versionPart}";
    }

    /// <summary>
    /// 刷新「DJ 对你的印象」展示卡。四态：服务未注入 → 整卡隐藏；学习暂停（开关关，GetSnapshot
    /// 此时返回 Empty）→ 暂停提示；快照无可见内容 → 冷启动提示；有任一内容 → 卡片（digest 段空时
    /// 由占位词条兜底，不给「还不太了解你」的虚假归因）。GetSnapshot 为 ≤1000 事件的现算聚合，
    /// 同步开销可忽略。
    /// </summary>
    public void RefreshProfileCard()
    {
        if (_listeningProfile == null || !ListenerProfileEnabled)
        {
            ProfileHasCard = false;
            ProfileEmptyHint = _listeningProfile == null
                ? string.Empty
                : AppLanguage.T("学习已暂停，画像保留在本机", "Learning paused; profile kept on this device");
            ClearProfileCardSections();
            return;
        }

        var snapshot = _listeningProfile.GetSnapshot();
        var hasDigest = !string.IsNullOrWhiteSpace(snapshot.Digest?.Text);
        var hasTopArtists = snapshot.TopArtists.Count > 0;
        var hasBlacklist = snapshot.DislikeBlacklist.Count > 0;
        var hasLanguageMix = snapshot.LanguageDistribution.Count > 0;
        var hasTimeBandPreferences = snapshot.TimeBandPreferences.Count > 0;
        // 性格印象与口味是独立水位（8 条消息 vs 30 事件）：只聊天不收听的新用户
        // 攒出印象时卡片也必须可见，否则印象段恰好在它的目标场景不可达
        var hasImpression = !string.IsNullOrWhiteSpace(snapshot.Impression?.Text);
        if (!hasDigest && !hasTopArtists && !hasBlacklist && !hasImpression &&
            !hasLanguageMix && !hasTimeBandPreferences)
        {
            ProfileHasCard = false;
            ProfileEmptyHint = AppLanguage.T(
                "还不太了解你——多听几首、多聊几句，DJ 慢慢就懂了",
                "The DJ doesn't know you well yet — keep listening and chatting");
            ClearProfileCardSections();
            return;
        }

        ProfileHasCard = true;
        ProfileEmptyHint = string.Empty;
        ProfileHasDigest = hasDigest;
        ProfileDigestText = hasDigest ? snapshot.Digest!.Text : string.Empty;
        ProfileDigestMeta = hasDigest
            ? AppLanguage.T(
                $"更新于 {snapshot.Digest!.GeneratedAt:yyyy/M/d}",
                $"Updated {snapshot.Digest.GeneratedAt:yyyy/M/d}")
            : string.Empty;
        var styleTags = snapshot.Digest?.StyleTags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList() ?? new List<string>();
        ProfileHasStyleTags = styleTags.Count > 0;
        ProfileStyleTagItems = styleTags;

        // 听歌习惯特质文案跟随界面语言（DJ 注入侧走人设语言，两语言域是既有分工）
        var isUiEn = AppLanguage.Current == "en";
        var personaTraits = snapshot.PersonaTraits
            .Select(t => ListeningPersona.TraitText(t, isUiEn))
            .ToList();
        ProfileHasPersonaTraits = personaTraits.Count > 0;
        ProfilePersonaTraitItems = personaTraits;

        ProfileHasLanguageMix = hasLanguageMix;
        ProfileLanguageMixText = hasLanguageMix
            ? ListeningPersona.FormatLanguageMix(snapshot.LanguageDistribution, isUiEn, " · ")
            : string.Empty;

        var bandColon = isUiEn ? ": " : "：";
        var bandItems = hasTimeBandPreferences
            ? ListeningPersona.TimeBandOrder
                .Where(snapshot.TimeBandPreferences.ContainsKey)
                .Select(b =>
                {
                    var pref = snapshot.TimeBandPreferences[b];
                    var summary = ListeningPersona.FormatTimeBandSummary(pref, isUiEn);
                    return string.IsNullOrEmpty(summary)
                        ? string.Empty
                        : $"{ListeningPersona.TimeBandLabel(b, isUiEn)}{bandColon}{summary}";
                })
                .Where(s => s.Length > 0)
                .ToList()
            : new List<string>();
        ProfileHasTimeBandPreferences = bandItems.Count > 0;
        ProfileTimeBandSummaryText = bandItems.Count > 0
            ? string.Join(" / ", bandItems)
            : string.Empty;

        ProfileHasImpression = hasImpression;
        ProfileImpressionText = hasImpression ? snapshot.Impression!.Text : string.Empty;
        ProfileImpressionMeta = hasImpression
            ? AppLanguage.T(
                $"更新于 {snapshot.Impression!.GeneratedAt:yyyy/M/d}",
                $"Updated {snapshot.Impression.GeneratedAt:yyyy/M/d}")
            : string.Empty;
        var impressionTraits = hasImpression
            ? snapshot.Impression!.Traits.Where(t => !string.IsNullOrWhiteSpace(t)).ToList()
            : new List<string>();
        ProfileHasImpressionTraits = impressionTraits.Count > 0;
        ProfileImpressionTraitItems = impressionTraits;

        var artistSeparator = AppLanguage.T("、", ", ");
        ProfileHasTopArtists = hasTopArtists;
        ProfileTopArtistsText = string.Join(artistSeparator, snapshot.TopArtists.Take(5).Select(a => a.Artist));
        ProfileTopArtistsDetail = string.Join(artistSeparator, snapshot.TopArtists.Take(5)
            .Select(a => a.PlayCount > 0 ? $"{a.Artist} ×{a.PlayCount}" : a.Artist));
        ProfileHasAvoidArtists = snapshot.AvoidArtists.Count > 0;
        ProfileAvoidArtistsText = string.Join(artistSeparator, snapshot.AvoidArtists.Select(a => a.Artist));
        ProfileHasBlacklist = hasBlacklist;
        // 黑名单条目必有非空歌手（构建条件），空标题（合法黑名单键）显示歌手即可
        ProfileBlacklistItems = snapshot.DislikeBlacklist
            .Select(x => new ProfileBlacklistItem(
                x.Title, x.Artist,
                string.IsNullOrWhiteSpace(x.Title) ? x.Artist : $"{x.Title} - {x.Artist}"))
            .ToList();
    }

    /// <summary>复位卡片分区展示态：早退分支不留陈旧标志（隐藏态也与快照一致）。</summary>
    private void ClearProfileCardSections()
    {
        ProfileHasDigest = false;
        ProfileDigestText = string.Empty;
        ProfileDigestMeta = string.Empty;
        ProfileHasStyleTags = false;
        ProfileStyleTagItems = new();
        ProfileHasPersonaTraits = false;
        ProfilePersonaTraitItems = new();
        ProfileHasLanguageMix = false;
        ProfileLanguageMixText = string.Empty;
        ProfileHasTimeBandPreferences = false;
        ProfileTimeBandSummaryText = string.Empty;
        ProfileHasImpression = false;
        ProfileImpressionText = string.Empty;
        ProfileImpressionMeta = string.Empty;
        ProfileHasImpressionTraits = false;
        ProfileImpressionTraitItems = new();
        ProfileHasTopArtists = false;
        ProfileTopArtistsText = string.Empty;
        ProfileTopArtistsDetail = string.Empty;
        ProfileHasAvoidArtists = false;
        ProfileAvoidArtistsText = string.Empty;
        ProfileHasBlacklist = false;
        ProfileBlacklistItems = new();
    }

    private void RemoveBlacklistItem(ProfileBlacklistItem item)
    {
        if (_listeningProfile == null || item is null)
            return;
        var removed = _listeningProfile.RemoveDislikeEvents(item.Title, item.Artist);
        var sessionRemoved = _recommendationService?.RemoveDislikeFeedback(item.Title, item.Artist) == true;
        RefreshProfileCard();
        // 两处都无匹配（陈旧条目）时仅刷新，不发「已移除」的假确认。
        if (removed || sessionRemoved)
            SetStatusMessage(() => AppLanguage.T("已移除，DJ 不再回避它", "Removed — the DJ won't avoid it anymore"));
    }

    private async Task RegenerateDigestAsync()
    {
        if (_listeningProfile == null)
            return;
        IsRegeneratingDigest = true;
        try
        {
            var before = _listeningProfile.GetSnapshot();
            var beforeDigestText = before.Digest?.Text;
            var beforeDigestAt = before.Digest?.GeneratedAt;
            var beforeImpressionText = before.Impression?.Text;
            var beforeImpressionAt = before.Impression?.GeneratedAt;
            // 双归纳（口味 digest + 性格印象）串行 force：按钮统一管两段
            await _listeningProfile.RefreshDigestAsync(_lifetimeCts.Token, force: true);
            await _listeningProfile.RefreshImpressionAsync(_lifetimeCts.Token, force: true);
            var after = _listeningProfile.GetSnapshot();
            RefreshProfileCard();
            // 两段各自独立判定（Text+GeneratedAt 双字段对比，消除「输出逐字相同」的假阴性）：
            // digest 的 force 不跳 30 事件门槛、印象的 force 要求有聊天素材——冷启动用户
            // 的 digest 静默 no-op 时，印象变化也算成功，防「归纳未完成」对成功路径说谎
            var digestChanged = !string.Equals(beforeDigestText, after.Digest?.Text, StringComparison.Ordinal) ||
                                beforeDigestAt != after.Digest?.GeneratedAt;
            var impressionChanged = !string.Equals(beforeImpressionText, after.Impression?.Text, StringComparison.Ordinal) ||
                                    beforeImpressionAt != after.Impression?.GeneratedAt;
            SetStatusMessage(() =>
                digestChanged || impressionChanged
                    ? AppLanguage.T("已重新归纳", "Regenerated")
                    : AppLanguage.T("归纳未完成——稍后再试或检查 AI 服务", "Summary not updated — try again later or check the AI service"));
        }
        finally
        {
            IsRegeneratingDigest = false;
        }
    }

    /// <summary>
    /// 清除收听画像：二次确认（首次点击武装、5 秒内再点执行），武装态经按钮文案表达。
    /// 命令体保持同步、延时解除武装走 UI 调度器上的 Timer：CreateFromTask 执行期间的
    /// 再次 Execute 会被 ReactiveCommand 忽略，确认点击将失效。
    /// </summary>
    private void ResetListenerProfile()
    {
        if (_listeningProfile == null)
        {
            SetStatusMessage(() => AppLanguage.T("收听画像服务不可用", "Listening profile service unavailable"));
            return;
        }

        if (Interlocked.CompareExchange(ref _listenerProfileResetArmed, 1, 0) != 0)
        {
            // 已武装：第二次点击执行清除
            Interlocked.Increment(ref _resetArmVersion);
            Interlocked.Exchange(ref _listenerProfileResetArmed, 0);
            _listeningProfile.Reset();
            ResetProfileButtonText = AppLanguage.T("清除收听画像", "Clear listening profile");
            SetStatusMessage(() => AppLanguage.T("收听画像已清除", "Listening profile cleared"));
            RefreshProfileCard();
            return;
        }

        ResetProfileButtonText = AppLanguage.T("再次点击确认清除", "Click again to confirm");
        SetStatusMessage(() => AppLanguage.T("5 秒内再次点击以确认清除收听画像", "Click again within 5 seconds to confirm"));
        var version = Interlocked.Increment(ref _resetArmVersion);
        // 计时用默认调度器（MainThreadScheduler 在测试环境可能被替换为 Immediate，
        // Observable.Timer 的 dueTime 会被忽略而立即解除武装），回调再切回 UI 线程
        Observable.Timer(TimeSpan.FromSeconds(5))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return; // Dispose 后的一次性计时到期：不再触碰已释放 VM 的状态
                if (Volatile.Read(ref _resetArmVersion) == version && Volatile.Read(ref _listenerProfileResetArmed) != 0)
                {
                    Interlocked.Exchange(ref _listenerProfileResetArmed, 0);
                    ResetProfileButtonText = AppLanguage.T("清除收听画像", "Clear listening profile");
                }
            });
    }

    /// <summary>优先读 settings.json，损坏或读不了时回退 .bak；两者都不可用返回 null，调用方按默认值运行。</summary>
    private async Task<JsonDocument?> OpenSettingsDocumentAsync(CancellationToken cancellationToken)
    {
        foreach (var path in new[] { _settingsFile, _settingsFile + ".bak" })
        {
            if (!File.Exists(path))
                continue;
            try
            {
                var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                return JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                Log.Warning(ex, "Settings file {Path} is corrupt", path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Settings file {Path} is unreadable", path);
            }
        }
        return null;
    }

    private string BuildCharacterSignature()
        => JsonSerializer.Serialize(new
        {
            language = SelectedLanguage,
            fallbackToEdge = ExternalTtsFallbackToEdge,
            overrides = _overrides
                .OrderBy(kv => kv.Key)
                .Select(kv => new
                {
                    id = kv.Key,
                    kv.Value.VoiceId,
                    kv.Value.Personality,
                    pitch = GetVoiceProsodyOverride(kv.Key).PitchHz,
                    rate = GetVoiceProsodyOverride(kv.Key).RatePct
                }),
            custom = Characters
                .Where(c => c.IsCustom)
                .OrderBy(c => c.Id)
                .Select(c => new
                {
                    c.Id,
                    c.DisplayName,
                    c.Description,
                    c.AccentKey,
                    c.VoiceId,
                    c.PersonalityPrompt,
                    pixelate = c.Avatar?.Pixelate ?? false,
                    idle = c.Avatar?.IdleImageFile ?? "",
                    speaking = c.Avatar?.SpeakingImageFile ?? "",
                    blink = c.Avatar?.BlinkImageFile ?? "",
                    engine = c.TtsConfig?.Engine ?? TtsEngineKinds.Edge,
                    baseUrl = c.TtsConfig?.BaseUrl ?? "",
                    model = c.TtsConfig?.Model ?? "",
                    voice = c.TtsConfig?.Voice ?? "",
                    refAudio = c.TtsConfig?.RefAudioPath ?? "",
                    promptText = c.TtsConfig?.PromptText ?? "",
                    promptLang = c.TtsConfig?.PromptLang ?? "zh",
                    textLang = c.TtsConfig?.TextLang ?? "auto",
                    speed = c.TtsConfig?.Speed ?? 1.0,
                    edgePitchHz = c.TtsConfig?.EdgePitchHz ?? 0,
                    edgeRatePct = c.TtsConfig?.EdgeRatePct ?? 0
                })
        });

    /// <summary>
    /// 枚举模型候选填充下拉（本地 Ollama /api/tags 或 OpenAI /models、云端 /models 按 Key 鉴权）；
    /// 失败静默保持空列表，手填模型名兜底。
    /// </summary>
    private async Task RefreshLocalModelsAsync(bool debounce = false, bool userInitiated = false)
    {
        // 代次守卫：快速来回切换 provider 时两次枚举并发，HTTP 完成序不定，
        // 旧结果晚到不得覆盖新结果（同歌词 generation 卫兵惯例）
        var epoch = ++_localModelsEpoch;
        // 三字段同点快照保证单次请求的字段组合一致；命名预设下 BaseUrl 留空回退当前端点默认地址，
        // 避免与 BaseUrlWatermark 冲突并防止将当前厂商 Key 误发至 OpenAI/Anthropic 官方域名
        var provider = SelectedProvider;
        var baseUrl = GetEffectiveBaseUrl();
        var apiKey = ApiKey;
        var normalized = NormalizeProvider(provider);

        var previousCts = Interlocked.Exchange(ref _modelFetchCts, null);
        if (previousCts != null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }

        if (userInitiated)
        {
            if (normalized != "local" && string.IsNullOrWhiteSpace(apiKey))
            {
                IsFetchingModels = false;
                RefreshModelsButtonText = AppLanguage.T("拉取模型", "Fetch models");
                SetModelFetchStatus(() => AppLanguage.T(
                    "请先输入 API Key 后再拉取模型列表",
                    "Enter your API key first to fetch models"));
                return;
            }

            _activeUserModelFetchEpoch = epoch;
            IsFetchingModels = true;
            RefreshModelsButtonText = AppLanguage.T("拉取中...", "Fetching...");
            ClearModelFetchStatus();
        }
        else if (IsFetchingModels)
        {
            // 后台自动刷新（切换预设/端点/编辑地址）抢占在途手动拉取时，立即释放按钮禁用态
            _activeUserModelFetchEpoch = 0;
            IsFetchingModels = false;
            RefreshModelsButtonText = AppLanguage.T("拉取模型", "Fetch models");
        }

        using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _modelFetchCts = fetchCts;

        try
        {
            if (debounce)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350), fetchCts.Token);
                if (epoch != _localModelsEpoch)
                    return;
            }
            // 端点从 VM 字段显式传入，不在此 ConfigureLlm——
            // 翻看 provider 下拉不能改变运行中服务的聊天配置（电台可能正在播）
            var models = await _llmService.ListModelsAsync(provider, baseUrl, apiKey, fetchCts.Token);
            if (epoch != _localModelsEpoch || fetchCts.IsCancellationRequested)
                return;
            var sorted = (models ?? Enumerable.Empty<string>())
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                .ToList();
            LocalModels = sorted;
            RebuildModelChoices();

            if (userInitiated)
            {
                if (sorted.Count > 0)
                {
                    var count = sorted.Count;
                    SetModelFetchStatus(() => AppLanguage.T(
                        $"已获取 {count} 个可用模型",
                        $"Fetched {count} available models"));
                }
                else if (normalized == "local")
                {
                    SetModelFetchStatus(() => AppLanguage.T(
                        "未检测到可用模型，请确认本地服务已启动或直接手动输入模型名",
                        "No local models found; make sure the local service is running or enter a model name manually"));
                }
                else
                {
                    SetModelFetchStatus(() => AppLanguage.T(
                        "该服务商暂未返回模型列表，可直接选择推荐模型或手动输入",
                        "No models returned by this endpoint; pick a recommended model or enter one manually"));
                }
            }
        }
        catch (OperationCanceledException) when (fetchCts.IsCancellationRequested || _lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Model enumeration failed in settings");
            if (userInitiated && epoch == _localModelsEpoch)
            {
                SetModelFetchStatus(() => AppLanguage.T(
                    "模型列表拉取失败，可直接选择推荐模型或手动输入",
                    "Failed to fetch models; pick a recommended model or enter one manually"));
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _modelFetchCts, null, fetchCts);
            if (userInitiated && _activeUserModelFetchEpoch == epoch)
            {
                _activeUserModelFetchEpoch = 0;
                IsFetchingModels = false;
                RefreshModelsButtonText = AppLanguage.T("拉取模型", "Fetch models");
            }
        }
    }

    private async Task TestConnectionAsync()
        => await TestConnectionAndSaveAsync(CancellationToken.None);

    // 最近一次连接验证的失败详情；前置校验未过或保存失败时为 null（那两种情况详情在状态条）
    private ApiFailureInfo? _lastConnectionTestFailure;
    // 最近一次验证是否改用了备选型号（首选型号平台过载）
    private bool _lastVerificationUsedFallback;

    /// <summary>
    /// 用一句问候验证当前表单配置可连通，成功则保存。「测试连接」按钮与「免费开启」向导
    /// 共用这一条链路：IsTesting 互斥、状态文案、保存入口完全一致。返回是否已连通并保存；
    /// 调用方取消（向导超时）原样抛出，由调用方给出针对性文案。
    /// <paramref name="overloadFallbackModel"/>：首选型号平台过载时改用它再验一次，仅向导传入。
    /// 手动「测试连接」测的就是表单选定的型号，不传。备选型号只进运行配置、不进表单，保存的仍是首选型号。
    /// </summary>
    internal async Task<bool> TestConnectionAndSaveAsync(
        CancellationToken cancellationToken,
        string? overloadFallbackModel = null)
    {
        _lastConnectionTestFailure = null;
        _lastVerificationUsedFallback = false;
        if (IsTesting)
            return false;
        if (RequiresApiKey(SelectedProvider) && string.IsNullOrWhiteSpace(ApiKey))
        {
            SetStatusMessage(() => AppLanguage.T("请先输入 API Key", "Enter your API key first"));
            return false;
        }
        // Trim 先行：尾缀全角空格（U+3000）属可修剪空白，不应误判为非法字符；
        // NormalizeLlmInputs 在 try 内才执行，此处的校验必须自带 Trim
        if (!string.IsNullOrWhiteSpace(ApiKey) && !IsPrintableAscii(ApiKey.Trim()))
        {
            SetStatusMessage(() => AppLanguage.T(
                "API Key 含非 ASCII 字符（复制时可能混入中文或全角符号），请重新粘贴",
                "The API key contains non-ASCII characters (likely pasted Chinese or full-width symbols); please re-paste it"));
            return false;
        }
        if (string.IsNullOrWhiteSpace(Model))
        {
            SetStatusMessage(() => AppLanguage.T("请先输入模型名称", "Enter a model name first"));
            return false;
        }

        IsTesting = true;
        TestConnectionButtonText = AppLanguage.T("正在测试...", "Testing...");
        SetStatusMessage(() => AppLanguage.T("正在测试连接...", "Testing connection..."));
        try
        {
            NormalizeLlmInputs();
            ConfigureLlm(ApiKey);
            var result = await VerifyReachabilityAsync(cancellationToken, overloadFallbackModel);
            var resultPreview = result[..Math.Min(50, result.Length)];
            // 调用方已取消（向导被用户中止或超时）：连通也不落盘
            cancellationToken.ThrowIfCancellationRequested();
            await SaveAsync();
            if (_lastSaveSucceeded)
            {
                var fallbackNote = _lastVerificationUsedFallback
                    ? AppLanguage.T("（首选模型当前繁忙，已用备选模型验证）",
                        " (the preferred model was busy, verified with a backup model)")
                    : string.Empty;
                SetStatusMessage(() => AppLanguage.T(
                    $"连接成功并已保存{fallbackNote}：{resultPreview}...",
                    $"Connected and saved{fallbackNote}: {resultPreview}..."));
            }
            return _lastSaveSucceeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failure = ApiFailureInfo.FromException(ex);
            _lastConnectionTestFailure = failure;
            Log.Error(ex, "AI service API error");
            SetStatusMessage(() => ApiFailureLocalization.FormatWithPrefix("连接失败", "Connection failed", failure));
            return false;
        }
        finally
        {
            IsTesting = false;
            TestConnectionButtonText = AppLanguage.T("测试连接", "Test");
        }
    }

    /// <summary>
    /// 用一句问候验证运行配置可连通。首选型号平台过载且调用方给了备选型号时，
    /// 只把运行配置里的型号换成备选再验一次：免费模型的过载逐次随机，不能让用户因为某个型号繁忙就开不了。
    /// </summary>
    private async Task<string> VerifyReachabilityAsync(CancellationToken cancellationToken, string? overloadFallbackModel)
    {
        var greeting = AppLanguage.T("你好，请用一句话回复", "Hello, reply in one sentence");
        try
        {
            return await _llmService.ChatAsync(greeting, new List<ChatMessage>(), cancellationToken);
        }
        catch (LlmApiException ex) when (ex.Failure.IsPlatformOverload && overloadFallbackModel != null)
        {
            var primaryConfig = _llmService.CurrentConfig;
            _llmService.Configure(primaryConfig with { Model = overloadFallbackModel });
            try
            {
                var reply = await _llmService.ChatAsync(greeting, new List<ChatMessage>(), cancellationToken);
                _lastVerificationUsedFallback = true;
                return reply;
            }
            finally
            {
                _llmService.Configure(primaryConfig);
            }
        }
    }

    /// <summary>
    /// 试听当前选中音色：风格 Id 直接进 SynthesizeAsync，与 DJ 开口同链
    /// （内部映射真实 Edge 音色并叠加基线韵律）；播放走真实 TTS 通道，
    /// 音乐压低/说话辉光/调频音效全部联动——听到即所得。
    /// </summary>
    private async Task PreviewVoiceAsync()
    {
        var voice = CharacterVoice;
        if (voice == null || _tts == null || _audio == null)
            return;

        ClearVoicePreviewStatus();
        var isExternalPreview = SelectedCharacter is { IsCustom: true } &&
            TtsEngineKinds.IsExternal(CharacterTtsEngine) &&
            _tts is TtsRouterService;
        try
        {
            IsPreviewingVoice = true;
            // 短预算取消透传进 SynthesizeAsync（内部链接令牌），最坏不占 Edge WS 锁长挂
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(25));
            byte[] audio;
            if (isExternalPreview &&
                SelectedCharacter is { IsCustom: true } customChar &&
                _tts is TtsRouterService router)
            {
                audio = await router.SynthesizeAsync(BuildDraftPreviewRequest(customChar, voice), cts.Token);
            }
            else if (CharacterEdgePitchHz != 0 || CharacterEdgeRatePct != 0)
            {
                audio = await _tts.SynthesizeAsync(new TtsSynthesisRequest
                {
                    Text = GetVoicePreviewText(voice.Id),
                    VoiceId = voice.Id,
                    Emotion = "neutral",
                    IsSleepMode = false,
                    EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(CharacterEdgePitchHz),
                    EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(CharacterEdgeRatePct)
                }, cts.Token);
            }
            else
            {
                audio = await _tts.SynthesizeAsync(GetVoicePreviewText(voice.Id), voice.Id, "neutral", cts.Token);
            }
            if (audio.Length <= 0)
            {
                SetVoicePreviewStatus(() => AppLanguage.T(
                    "试听失败：语音服务没有返回音频。",
                    "Preview failed: the voice service returned no audio."));
            }
            else
            {
                // 播放启动失败不外抛（PlayTtsAudio 内部消化、只经 TtsError 通道广播，
                // 常规展示 UI 在设置弹层之下被遮住）：PlayTtsAudio 全同步，失败即已
                // 同步 OnNext——播放窗口内订阅一次捕获，落回试听状态行
                string? playbackError = null;
                var errorSub = _audio.TtsError.Take(1).Subscribe(message => playbackError = message);
                try
                {
                    _audio.PlayTtsAudio(audio);
                }
                finally
                {
                    errorSub.Dispose();
                }
                if (playbackError != null)
                {
                    ClearVoicePreviewStatus();
                    VoicePreviewStatus = playbackError;
                }
            }
        }
        catch (OperationCanceledException)
        {
            SetVoicePreviewStatus(() => AppLanguage.T(
                "试听超时或已取消，请稍后重试。",
                "Preview timed out or was canceled; try again later."));
        }
        catch (InvalidOperationException ex) when (isExternalPreview)
        {
            var detail = ex.Message;
            SetVoicePreviewStatus(() => AppLanguage.T($"试听失败：{detail}", $"Preview failed: {detail}"));
        }
        catch (System.Net.Http.HttpRequestException ex) when (isExternalPreview)
        {
            var status = ex.StatusCode.HasValue ? $"HTTP {(int)ex.StatusCode.Value}" : ex.Message;
            SetVoicePreviewStatus(() => AppLanguage.T($"试听失败：{status}", $"Preview failed: {status}"));
        }
        catch (Exception ex)
        {
            var failureInfo = ApiFailureInfo.FromException(ex);
            SetVoicePreviewStatus(() =>
            {
                var failure = ApiFailureLocalization.ForCurrentLanguage(failureInfo);
                return AppLanguage.T($"试听失败：{failure.Title}", $"Preview failed: {failure.Title}");
            });
        }
        finally
        {
            IsPreviewingVoice = false;
        }
    }

    /// <summary>
    /// 每档音色一句专属介绍语：展示各自声线气质、时间中立不预设时段，
    /// 经 AppLanguage.T 双语；未知 Id 回落通用句。
    /// </summary>
    internal static string GetVoicePreviewText(string voiceId) => voiceId switch
    {
        "female-shaonv" => AppLanguage.T(
            "哇，欢迎回来！我就是你的电台 DJ，准备好把心情调到最亮了吗？",
            "Welcome back! I'm your radio DJ — ready to turn the mood all the way up?"),
        "female-yujie" => AppLanguage.T(
            "欢迎回来，我是你的电台 DJ。世界有点吵，我们把音量调到刚刚好。",
            "Welcome back, I'm your radio DJ. The world is a bit loud — let's set the volume just right."),
        "female-chengshu" => AppLanguage.T(
            "好久不见，我是你的电台 DJ。这一首歌，送给认真生活的你。",
            "Good to have you back. I'm your radio DJ, and this one goes out to you."),
        "male-qn-qingse" => AppLanguage.T(
            "嗨，你好呀！我是新来的实习 DJ，第一期节目，请多多关照。",
            "Hi there! I'm the new intern DJ — go easy on me, it's my first show!"),
        "male-qn-jingying" => AppLanguage.T(
            "欢迎收听，我是你的电台 DJ。节奏由我掌控，你只管交给耳朵。",
            "Welcome. I'm your radio DJ — I set the pace, you just lend me your ears."),
        "male-qn-badao" => AppLanguage.T(
            "别换台，这个频道我说了算。我是你的电台 DJ，现在，听我的。",
            "Don't touch that dial — this channel plays by my rules. I'm your radio DJ. Now, listen."),
        "zh-CN-YunxiaNeural" => AppLanguage.T(
            "哈喽！我是活力满满的少年电台 DJ，挑一首好歌，咱们这就出发吧！",
            "Hey! I'm your upbeat young radio DJ — let's queue up a great track and roll!"),
        "zh-CN-liaoning-XiaobeiNeural" => AppLanguage.T(
            "哎呀来啦！我是你的东北电台 DJ，啥烦心事儿都先放放，咱边听歌边唠嗑！",
            "Hey there! I'm your warm Northeastern radio DJ — put your worries aside and enjoy the music!"),
        "zh-CN-shaanxi-XiaoniNeural" => AppLanguage.T(
            "你好呀！我是爽朗的电台 DJ，好歌已经备齐了，舒舒服服听起来吧。",
            "Hello! I'm your cheerful radio DJ — the playlist is ready, sit back and tune in."),
        "zh-TW-HsiaoChenNeural" => AppLanguage.T(
            "哈囉，歡迎收聽！我是你的電台 DJ，讓溫柔的旋律陪你度過這段時光。",
            "Hello and welcome! I'm your radio DJ, bringing gentle melodies to keep you company."),
        "zh-TW-YunJheNeural" => AppLanguage.T(
            "你好，歡迎回到這個頻道。我是你的電台 DJ，接下來放一首輕鬆的好歌給你。",
            "Hello, welcome back to the station. I'm your radio DJ — next up is an easygoing favorite."),
        "zh-HK-HiuGaaiNeural" => AppLanguage.T(
            "哈囉，歡迎收聽！我係你嘅電台 DJ，放鬆心情，一齊聽首靚歌啦。",
            "Hello and welcome! I'm your Cantonese radio DJ — relax and enjoy a lovely song together."),
        "zh-HK-WanLungNeural" => AppLanguage.T(
            "你好，歡迎返到呢個頻道。我係你嘅電台 DJ，而家同你分享下一首好歌。",
            "Hello, welcome back. I'm your Cantonese radio DJ, sharing the next great track with you."),
        "en-US-AriaNeural" =>
            "Hey there! I'm Aria, your radio DJ — sit back, relax, and enjoy the music on air.",
        "en-US-GuyNeural" =>
            "Welcome to the station. I'm Guy, your radio DJ, spinning handpicked tracks just for you.",
        _ => AppLanguage.T(
            "你好，我是你的电台 DJ，很高兴在这里遇见你。",
            "Hi, I'm your radio DJ — great to have you here."),
    };

    /// <summary>刷新音源账号昵称状态；依赖本地音乐代理已就绪，代理启动完成后调用。</summary>
    public async Task RefreshAccountStatusAsync()
    {
        try
        {
            if (!string.IsNullOrEmpty(_accounts.NeteaseCookie))
            {
                var neteaseSnap = await _neteaseAccount.GetAccountSnapshotAsync(_accounts.NeteaseCookie!, _lifetimeCts.Token);
                _lastNeteaseSnapshot = neteaseSnap;
                SetNeteaseAccountStatus(() => neteaseSnap.IsValid
                    ? (neteaseSnap.VipType > 0
                        ? AppLanguage.T($"已登录：{neteaseSnap.Nickname}（黑胶 VIP）", $"Signed in: {neteaseSnap.Nickname} (Vinyl VIP)")
                        : AppLanguage.T($"已登录：{neteaseSnap.Nickname}（免费账号）", $"Signed in: {neteaseSnap.Nickname} (Free tier)"))
                    : AppLanguage.T("已登录（昵称获取失败，登录态可能过期）", "Signed in (nickname unavailable; login may have expired)"));
            }
            else
            {
                _lastNeteaseSnapshot = null;
            }

            if (!string.IsNullOrEmpty(_accounts.KugouCookie))
            {
                var baseline = _accounts.KugouCookie!;
                var refreshed = await _kugouAccount.RefreshCredentialAsync(
                    baseline,
                    forceSessionRefresh: true,
                    cancellationToken: _lifetimeCts.Token) ?? baseline;
                // 刷新期间（数秒级网络往返）用户可能登出/重新扫码：store 值一旦变化就
                // 不再回写旧会话，否则会把登出/新登录静默覆盖（与播放路径同口径）
                var latest = _accounts.KugouCookie;
                if (!string.Equals(latest, baseline, StringComparison.Ordinal))
                {
                    Log.Information("Kugou credential changed during status refresh; keeping the newer stored value");
                    if (latest == null)
                    {
                        // 刷新期间用户登出：按登出口径显示，不拿旧会话再查快照
                        _lastKugouSnapshot = null;
                        SetKugouAccountStatus(FormatKugouSignedOutStatus);
                        RefreshMusicProviderBadges();
                        return;
                    }
                    refreshed = latest;
                }
                else if (!string.Equals(baseline, refreshed, StringComparison.Ordinal))
                {
                    await _accounts.SetKugouCookieAsync(refreshed);
                }

                var snapshot = await _kugouAccount.GetAccountSnapshotAsync(refreshed, _lifetimeCts.Token);
                _lastKugouSnapshot = snapshot;
                SetKugouAccountStatus(() => BuildKugouAccountStatus(snapshot));
            }
            else
            {
                _lastKugouSnapshot = null;
            }
            RefreshMusicProviderBadges();
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Account status refresh failed");
        }
    }

    private async Task RunNeteaseQrLoginAsync()
    {
        if (_neteaseQrRunning)
            return;
        _neteaseQrRunning = true;
        try
        {
            SetNeteaseAccountStatus(() => AppLanguage.T("正在获取二维码...", "Fetching QR code..."));
            var createResult = await _neteaseAccount.CreateQrSessionWithResultAsync(_lifetimeCts.Token);
            var session = createResult.Session;
            if (session == null)
            {
                if (createResult.Failure == QrSessionCreateFailure.ServiceUnavailable)
                {
                    SetNeteaseAccountStatus(() => AppLanguage.T(
                        "二维码创建失败：本地音乐服务未就绪，请稍后重试",
                        "Failed to create QR code: local music service not ready, try again later"));
                }
                else
                {
                    SetNeteaseAccountStatus(() => AppLanguage.T(
                        "二维码创建失败：网易云接口暂不可用或网络超时，请稍后重试",
                        "Failed to create QR code: NetEase API unavailable or timed out, try again later"));
                }
                return;
            }

            SetNeteaseQrImage(CreateBitmap(session.QrPng));
            IsNeteaseQrVisible = true;
            SetNeteaseAccountStatus(() => AppLanguage.T("请用网易云音乐 App 扫码", "Scan with the NetEase Cloud Music app"));

            for (int i = 0; i < 100; i++)
            {
                await Task.Delay(1500, _lifetimeCts.Token);
                var result = await _neteaseAccount.CheckQrAsync(session.Key, _lifetimeCts.Token);
                switch (result.State)
                {
                    case QrState.Waiting:
                        break;
                    case QrState.Scanned:
                        SetNeteaseAccountStatus(() => AppLanguage.T("已扫码，请在手机上确认", "Scanned; confirm on your phone"));
                        break;
                    case QrState.Confirmed when !string.IsNullOrEmpty(result.Cookie):
                        await _accounts.SetNeteaseCookieAsync(result.Cookie!);
                        IsNeteaseQrVisible = false;
                        SetNeteaseQrImage(null);
                        var neteaseSnap = await _neteaseAccount.GetAccountSnapshotAsync(result.Cookie!, _lifetimeCts.Token);
                        _lastNeteaseSnapshot = neteaseSnap;
                        SetNeteaseAccountStatus(() => neteaseSnap.IsValid
                            ? (neteaseSnap.VipType > 0
                                ? AppLanguage.T($"已登录：{neteaseSnap.Nickname}（黑胶 VIP）", $"Signed in: {neteaseSnap.Nickname} (Vinyl VIP)")
                                : AppLanguage.T($"已登录：{neteaseSnap.Nickname}（免费账号）", $"Signed in: {neteaseSnap.Nickname} (Free tier)"))
                            : AppLanguage.T("已登录：未知昵称", "Signed in: unknown"));
                        return;
                    case QrState.Expired:
                        SetNeteaseAccountStatus(() => AppLanguage.T("二维码已过期，请重新扫码", "QR code expired; scan again"));
                        return;
                    case QrState.ServiceUnavailable:
                        SetNeteaseAccountStatus(() => AppLanguage.T(
                            "本地音乐服务不可用，请稍后重试或重启应用",
                            "Local music service is unavailable; retry later or restart the app"));
                        return;
                    default:
                        SetNeteaseAccountStatus(() => AppLanguage.T("登录失败：接口返回异常，请重试", "Login failed: unexpected API response, try again"));
                        return;
                }
            }
            SetNeteaseAccountStatus(() => AppLanguage.T("等待扫码超时，请重试", "Timed out waiting for the scan; try again"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Netease QR login failed");
            // 异常消息可能携带含 QR key/userid 的请求 URL：进 UI 前统一脱敏
            var detail = Services.SensitiveDataSanitizer.Sanitize(ex.Message);
            SetNeteaseAccountStatus(() => AppLanguage.T($"登录失败：{detail}", $"Login failed: {detail}"));
        }
        finally
        {
            _neteaseQrRunning = false;
        }
    }

    private async Task RunKugouQrLoginAsync()
    {
        if (_kugouQrRunning)
            return;
        _kugouQrRunning = true;
        try
        {
            SetKugouAccountStatus(() => AppLanguage.T("正在获取二维码...", "Fetching QR code..."));
            var createResult = await _kugouAccount.CreateQrSessionWithResultAsync(_lifetimeCts.Token);
            var session = createResult.Session;
            if (session == null)
            {
                if (createResult.Failure == QrSessionCreateFailure.ServiceUnavailable)
                {
                    SetKugouAccountStatus(() => AppLanguage.T(
                        "二维码创建失败：本地酷狗服务未就绪，请稍后重试",
                        "Failed to create QR code: local Kugou service not ready, try again later"));
                }
                else
                {
                    SetKugouAccountStatus(() => AppLanguage.T(
                        "二维码创建失败：酷狗接口暂不可用或网络超时，请稍后重试",
                        "Failed to create QR code: Kugou API unavailable or timed out, try again later"));
                }
                return;
            }

            SetKugouQrImage(CreateBitmap(session.QrPng));
            IsKugouQrVisible = true;
            SetKugouAccountStatus(() => AppLanguage.T("请用酷狗音乐 App 扫码", "Scan with the Kugou Music app"));

            for (int i = 0; i < 100; i++)
            {
                await Task.Delay(1500, _lifetimeCts.Token);
                var result = await _kugouAccount.CheckQrAsync(session.Key, _lifetimeCts.Token);
                switch (result.State)
                {
                    case QrState.Waiting:
                        break;
                    case QrState.Scanned:
                        SetKugouAccountStatus(() => AppLanguage.T("已扫码，请在手机上确认", "Scanned; confirm on your phone"));
                        break;
                    case QrState.Confirmed when !string.IsNullOrEmpty(result.Cookie):
                        await _accounts.SetKugouCookieAsync(result.Cookie!);
                        IsKugouQrVisible = false;
                        SetKugouQrImage(null);
                        var snapshot = await _kugouAccount.GetAccountSnapshotAsync(
                            result.Cookie!, _lifetimeCts.Token);
                        _lastKugouSnapshot = snapshot;
                        SetKugouAccountStatus(() => BuildKugouAccountStatus(snapshot));
                        return;
                    case QrState.Expired:
                        SetKugouAccountStatus(() => AppLanguage.T("二维码已过期，请重新扫码", "QR code expired; scan again"));
                        return;
                    case QrState.ServiceUnavailable:
                        SetKugouAccountStatus(() => AppLanguage.T(
                            "本地酷狗服务不可用，请稍后重试或重启应用",
                            "Local Kugou service is unavailable; retry later or restart the app"));
                        return;
                    default:
                        SetKugouAccountStatus(() => AppLanguage.T("登录失败：接口返回异常，请重试", "Login failed: unexpected API response, try again"));
                        return;
                }
            }
            SetKugouAccountStatus(() => AppLanguage.T("等待扫码超时，请重试", "Timed out waiting for the scan; try again"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Kugou QR login failed");
            var detail = Services.SensitiveDataSanitizer.Sanitize(ex.Message);
            SetKugouAccountStatus(() => AppLanguage.T($"登录失败：{detail}", $"Login failed: {detail}"));
        }
        finally
        {
            _kugouQrRunning = false;
        }
    }

    private static string BuildKugouAccountStatus(KugouAccountSnapshot snapshot)
    {
        var account = snapshot.Nickname ?? AppLanguage.T("未知昵称", "unknown");
        if (snapshot.Nickname == null)
        {
            return AppLanguage.T(
                "登录态验证失败，请重新扫码或检查酷狗代理",
                "Sign-in validation failed; scan again or check the Kugou proxy");
        }

        if (!snapshot.HasAuth)
        {
            return AppLanguage.T(
                $"账号有效：{account}（播放授权未就绪，请稍后重试或重新扫码）",
                $"Account valid: {account} (playback authorization is not ready; retry later or scan again)");
        }

        if (snapshot.VipType > 0)
        {
            return AppLanguage.T(
                $"已登录：{account}（会员类型 {snapshot.VipType}）",
                $"Signed in: {account} (VIP type {snapshot.VipType})");
        }

        return AppLanguage.T(
            $"已登录：{account}（免费账号）",
            $"Signed in: {account} (Free tier)");
    }

    private async Task LogoutNeteaseAsync()
    {
        await _accounts.SetNeteaseCookieAsync(null);
        _lastNeteaseSnapshot = null;
        IsNeteaseQrVisible = false;
        SetNeteaseQrImage(null);
        SetNeteaseAccountStatus(FormatNeteaseSignedOutStatus);
    }

    /// <summary>
    /// 酷狗滑块验证（手动入口）：先校验登录态（token 过期时滑块解决不了），
    /// 再探测风控状态；命中挑战则经会话桥打开浏览器验证页并轮询等待恢复。
    /// </summary>
    private async Task RunKugouVerifyAsync()
    {
        var verification = _kugouVerification;
        if (verification == null || _kugouVerifyRunning)
            return;
        _kugouVerifyRunning = true;
        try
        {
            var cookie = _accounts.KugouCookie;
            if (string.IsNullOrEmpty(cookie))
            {
                SetKugouAccountStatus(() => AppLanguage.T("酷狗未登录，请先扫码登录", "Kugou is not signed in; scan the QR code first"));
                return;
            }

            if (!verification.TryBeginManual())
            {
                SetKugouAccountStatus(() => AppLanguage.T("已有验证进行中，请稍候", "A verification is already running; wait a moment"));
                return;
            }

            try
            {
                // token 有效性预检：过期（如 20018）时昵称拿不到，滑块也无法恢复播放
                var nickname = await _kugouAccount.GetNicknameAsync(cookie, _lifetimeCts.Token);
                if (string.IsNullOrEmpty(nickname))
                {
                    SetKugouAccountStatus(() => AppLanguage.T(
                        "登录态校验失败，请重新扫码登录",
                        "Sign-in check failed; please scan the QR code again"));
                    return;
                }

                var probeHash = verification.LastChallenge?.Hash;
                var probe = await verification.DetectChallengeAsync(cookie, probeHash, _lifetimeCts.Token);
                if (probe.Status == KugouProbeStatus.Playable)
                {
                    SetKugouAccountStatus(() => AppLanguage.T("无需验证，酷狗当前可正常获取播放地址", "No verification needed; Kugou playback URLs work"));
                    return;
                }
                if (probe.Challenge?.EventId == null)
                {
                    SetKugouAccountStatus(() => AppLanguage.T(
                        "未能获取验证会话（可能需重新登录或稍后再试）",
                        "Could not obtain a verification session; re-login or retry later"));
                    return;
                }

                var outcome = await verification.RunVerificationAsync(
                    cookie,
                    probe.Challenge.Hash,
                    _lifetimeCts.Token,
                    () => SetKugouAccountStatus(() => AppLanguage.T(
                        "已打开验证页面，请在浏览器完成滑块验证…",
                        "Verification page opened; complete the slider in your browser...")));

                SetKugouAccountStatus(outcome switch
                {
                    KugouVerifyOutcome.Verified => () => AppLanguage.T("验证成功，酷狗播放已恢复", "Verified; Kugou playback recovered"),
                    KugouVerifyOutcome.VerifiedButUnavailable => () => AppLanguage.T(
                        "验证已完成；若歌曲仍不可播，可能需要 VIP 或重新登录",
                        "Verification done; if tracks stay unplayable, VIP or re-login may be required"),
                    KugouVerifyOutcome.NeedsRelogin => () => AppLanguage.T(
                        "酷狗要求重新确认登录身份，请重新扫码登录",
                        "Kugou asks to re-confirm your identity; please scan the QR code again"),
                    KugouVerifyOutcome.Timeout => () => AppLanguage.T("等待验证超时，可重试", "Timed out waiting for verification; retry"),
                    _ => () => AppLanguage.T("验证未完成，可重试", "Verification not completed; retry"),
                });
            }
            finally
            {
                verification.EndVerification();
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Kugou verification failed");
            var detail = Services.SensitiveDataSanitizer.Sanitize(ex.Message);
            SetKugouAccountStatus(() => AppLanguage.T($"验证失败：{detail}", $"Verification failed: {detail}"));
        }
        finally
        {
            _kugouVerifyRunning = false;
        }
    }

    private async Task LogoutKugouAsync()
    {
        await _accounts.SetKugouCookieAsync(null);
        _lastKugouSnapshot = null;
        IsKugouQrVisible = false;
        SetKugouQrImage(null);
        SetKugouAccountStatus(FormatKugouSignedOutStatus);
    }

    private static IImage? CreateBitmap(byte[] png)
    {
        try
        {
            using var stream = new MemoryStream(png);
            return new Avalonia.Media.Imaging.Bitmap(stream);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to decode QR image");
            return null;
        }
    }

    private void SetNeteaseQrImage(IImage? image)
    {
        // Bitmap 持非托管内存：覆盖/置空前 Dispose 旧图，仅靠终结器回收会随反复扫码累积
        (NeteaseQrImage as IDisposable)?.Dispose();
        NeteaseQrImage = image;
    }

    private void SetKugouQrImage(IImage? image)
    {
        (KugouQrImage as IDisposable)?.Dispose();
        KugouQrImage = image;
    }

    /// <summary>
    /// 请求一次轻量 UI 状态持久化（不写 LLM 字段与凭据）。
    /// 若已有 UI 保存任务在途，则合并登记一次挂起保存并在当前轮结束后补写最新状态，
    /// 避免 ReactiveCommand 执行期 CanExecute=false 导致连续快速操作静默丢变更。
    /// </summary>
    public void RequestUiStateSave()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_uiSaveQueueLock)
        {
            if (_uiSaveRunning)
            {
                _uiSavePending = true;
                return;
            }
            _uiSaveRunning = true;
            _uiSaveTask = RunCoalescedUiStateSaveAsync();
        }
    }

    /// <summary>等待当前已入队的后台 UI 状态合并保存循环全部落盘完成（供测试与确定性收尾使用）。</summary>
    internal async Task WaitForPendingUiSaveAsync()
    {
        while (true)
        {
            Task task;
            lock (_uiSaveQueueLock)
            {
                if (!_uiSaveRunning)
                    return;
                task = _uiSaveTask;
            }
            await task;
        }
    }

    private async Task RunCoalescedUiStateSaveAsync()
    {
        while (true)
        {
            try
            {
                if (Volatile.Read(ref _disposed) == 0)
                    await SaveAsync(persistLlmFields: false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unexpected failure in coalesced UI state save");
            }

            lock (_uiSaveQueueLock)
            {
                if (!_uiSavePending || Volatile.Read(ref _disposed) != 0)
                {
                    _uiSaveRunning = false;
                    _uiSavePending = false;
                    return;
                }
                _uiSavePending = false;
            }
        }
    }

    private async Task SaveAsync(bool persistLlmFields = true)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _lastSaveSucceeded = false;
        var gateHeld = false;
        try
        {
            await _saveGate.WaitAsync(_lifetimeCts.Token);
            gateHeld = true;
            if (Volatile.Read(ref _disposed) != 0)
                return;

            // 加载守卫：本会话从未完整加载过设置（从未调用/加载异常中断）而盘上已有
            // 配置时，VM 里是默认值——全量覆盖会把用户配置整体抹掉。自动保存静默
            // 跳过保住盘上文件；显式保存额外给出状态提示。全新安装（盘上无文件）
            // 与加载完成不受影响（盘上损坏读到 null 亦放行——无数据可保）。
            if (!_settingsStateLoaded && File.Exists(_settingsFile))
            {
                Log.Warning("Settings save skipped: settings were never loaded this session; keeping on-disk copy");
                if (persistLlmFields)
                    SetStatusMessage(() => AppLanguage.T(
                        "设置尚未从磁盘加载，已阻止保存以防覆盖现有配置，请重启应用",
                        "Settings were never loaded from disk; save blocked to protect existing config. Please restart the app"));
                return;
            }

            if (persistLlmFields)
            {
                NormalizeLlmInputs();
            }

            // 仅显式保存时捕获设置页选中的主播及音色/人设表单草稿；
            // 实际提交延迟到 Key 预检和写盘均成功后，避免保存失败污染内存状态。
            // 轻量 UI 状态保存（主题/简洁模式/切主播等）不得偷偷落盘未提交草稿或触发 CharacterSettingsChanged。
            var committedCharacter = persistLlmFields ? SelectedCharacter : null;
            var committedVoice = persistLlmFields ? CharacterVoice : null;
            var committedPersonality = persistLlmFields ? CharacterPersonality : string.Empty;
            var committedEdgePitchHz = persistLlmFields ? CharacterTtsConfig.ClampEdgePitch(CharacterEdgePitchHz) : 0;
            var committedEdgeRatePct = persistLlmFields ? CharacterTtsConfig.ClampEdgeRate(CharacterEdgeRatePct) : 0;

            string providerToWrite, baseUrlToWrite, modelToWrite, activePresetToWrite;
            bool managedRuntimeToWrite;
            Dictionary<string, object>? profilesToWrite;
            Dictionary<string, object>? presetProfilesToWrite;
            if (persistLlmFields)
            {
                var activePreset = NormalizePresetId(ActivePresetId);
                var activeProvider = NormalizeProvider(SelectedProvider);
                var isCustomActive = string.Equals(activePreset, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase);

                providerToWrite = activeProvider;
                baseUrlToWrite = BaseUrl;
                modelToWrite = Model;
                activePresetToWrite = activePreset;
                // 切去云端服务或把本地地址改成外部 Ollama 时，自动清掉托管标志；
                // 避免后续卸载本地运行时误把用户自己的外部模型名清空
                if (OllamaManagedRuntime &&
                    (activeProvider != "local" || !OllamaRuntimePackage.IsManagedLlmUrl(baseUrlToWrite)))
                {
                    OllamaManagedRuntime = false;
                }
                managedRuntimeToWrite = OllamaManagedRuntime;
                // active 服务以归一化后的字段值覆盖快照（字典本体不回写——切换处理器是
                // 唯一写者，档案与扁平的暂时性不一致由"加载扁平权威+切走存回自愈"兜底）
                profilesToWrite = BuildLlmProfilesSnapshot(
                    activeProvider, baseUrlToWrite, modelToWrite, overwriteActive: isCustomActive);
                presetProfilesToWrite = BuildLlmPresetProfilesSnapshot(
                    activePreset, SelectedEndpointId, activeProvider, baseUrlToWrite, modelToWrite);

                // Key 预检（须在 NormalizeLlmInputs 之后：全角空格尾缀已被 Trim）：
                // 当前服务的字段值与其余服务/预设的档案缓存统一过 ASCII/长度校验，全部通过
                // 后才统一写槽——坏 Key 一旦入存，运行期 LLM 调用会以 HttpRequestException
                //（"Request headers must contain only ASCII characters"）失败且被归类成
                // 网络问题误导排查；超长 Key 会让 CredWrite 中途抛异常留下半写状态
                var slotWrites = new List<(string Slot, string Key)>();
                foreach (var providerId in LlmProfileKeys)
                {
                    var rawKey = (isCustomActive && providerId == activeProvider)
                        ? ApiKey
                        : GetProfile(providerId).ApiKey;
                    if (!TryValidateLlmKey(rawKey, out var key))
                        return;
                    // local 服务不需要 Key，不建专槽（空档案天然跳过）
                    if (key.Length > 0 && providerId != "local")
                        slotWrites.Add((LlmCredentialSlot(providerId), key));
                }

                var presetSlotCandidates = new Dictionary<string, string>(
                    _llmPresetDomainKeys,
                    StringComparer.OrdinalIgnoreCase);
                foreach (var presetId in LlmProviderCatalog.NamedPresetIds)
                {
                    var isCurrentPreset = !isCustomActive &&
                                          string.Equals(presetId, activePreset, StringComparison.OrdinalIgnoreCase);
                    if (isCurrentPreset)
                    {
                        if (activeProvider != "local")
                            presetSlotCandidates[LlmPresetCredentialSlot(presetId, SelectedEndpointId)] = ApiKey;
                    }
                    else if (_llmPresetProfiles.TryGetValue(presetId, out var presetProfile))
                    {
                        var presetProvider = NormalizeProvider(presetProfile.Provider);
                        var slot = LlmPresetCredentialSlot(presetId, presetProfile.EndpointId);
                        if (presetProvider != "local" && !presetSlotCandidates.ContainsKey(slot))
                            presetSlotCandidates[slot] = presetProfile.ApiKey;
                    }
                }

                foreach (var (slot, rawKey) in presetSlotCandidates)
                {
                    if (!TryValidateLlmKey(rawKey, out var key))
                        return;
                    if (key.Length > 0)
                        slotWrites.Add((slot, key));
                }

                // 旧单槽镜像写当前服务的 Key：回滚到旧版仍可用，也是存量测试锚定的契约
                if (!TryValidateLlmKey(ApiKey, out var activeTrimmedKey))
                    return;
                if (activeTrimmedKey.Length > 0 && activeProvider != "local")
                    slotWrites.Add((LlmCredentialService, activeTrimmedKey));

                foreach (var (slot, key) in slotWrites)
                    await _secureStorage.SaveApiKeyAsync(slot, key);
                // ApiKey 为空时保留凭据管理器里的旧 key：自动保存路径随时可能触发保存，
                // 把空值视为"未填写"而不是"要清除"
                _secureStorage.DeleteApiKey(LegacyMinimaxCredentialService);
                ConfigureLlm();
                // 「已配置」口径的另一个重算点（加载完成是第一个）：紧跟运行配置生效，
                // 且早于下方 settingsData 装配——配置成功顺带清除的「忽略提示」标记
                // 要随这次写盘一起落盘
                RefreshIsAiConfigured();
            }
            else
            {
                var persisted = await StartReadPersistedLlmFieldsAsync();
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                providerToWrite = persisted?.Provider ?? SelectedProvider;
                baseUrlToWrite = persisted?.BaseUrl ?? BaseUrl;
                modelToWrite = persisted?.Model ?? Model;
                activePresetToWrite = persisted?.ActivePreset ??
                    LlmProviderCatalog.InferPresetFromConfig(providerToWrite, baseUrlToWrite).PresetId;
                // 轻量 UI 保存不得把未保存的托管标志草稿提前落盘，口径同上方其余 llm_* 字段
                managedRuntimeToWrite = persisted?.OllamaManagedRuntime ?? OllamaManagedRuntime;
                // 盘上 llm_profiles 与 llm_preset_profiles 原样透传，不从内存档案重建（内存含未保存的切换存回态）
                profilesToWrite = persisted?.Profiles;
                if (profilesToWrite == null)
                    profilesToWrite = BuildLlmProfilesSnapshot(
                        NormalizeProvider(providerToWrite), baseUrlToWrite, modelToWrite, overwriteActive: true);
                presetProfilesToWrite = persisted?.PresetProfiles ?? new Dictionary<string, object>();
            }

            Directory.CreateDirectory(_settingsDir);
            if (committedCharacter is { IsCustom: true })
                await CommitCustomCharacterDraftAsync(committedCharacter);

            var selectedCharacterIdToWrite = NormalizeCharacterIdForInstance(
                committedCharacter != null ? committedCharacter.Id : SelectedCharacterId);
            var overridesSnapshot = new Dictionary<string, (string VoiceId, string Personality)>(_overrides);
            var prosodySnapshot = new Dictionary<string, (int PitchHz, int RatePct)>(_voiceProsodyOverrides, StringComparer.OrdinalIgnoreCase);
            if (committedCharacter != null && !committedCharacter.IsCustom && committedVoice != null)
            {
                overridesSnapshot[committedCharacter.Id] = (committedVoice.Id, committedPersonality);
                if (committedEdgePitchHz != 0 || committedEdgeRatePct != 0)
                    prosodySnapshot[committedCharacter.Id] = (committedEdgePitchHz, committedEdgeRatePct);
                else
                    prosodySnapshot.Remove(committedCharacter.Id);
            }

            var overridesJson = new Dictionary<string, object>();
            foreach (var kv in overridesSnapshot)
            {
                if (prosodySnapshot.TryGetValue(kv.Key, out var pr) && (pr.PitchHz != 0 || pr.RatePct != 0))
                {
                    overridesJson[kv.Key] = new
                    {
                        voice_id = kv.Value.VoiceId,
                        personality = kv.Value.Personality,
                        edge_pitch_hz = pr.PitchHz,
                        edge_rate_pct = pr.RatePct
                    };
                }
                else
                {
                    overridesJson[kv.Key] = new { voice_id = kv.Value.VoiceId, personality = kv.Value.Personality };
                }
            }

            if (int.TryParse(WebRemotePortText?.Trim(), out var parsedPort) && parsedPort >= 1024 && parsedPort <= 65535)
                WebRemotePort = parsedPort;
            else
                WebRemotePortText = WebRemotePort.ToString();
            if (string.IsNullOrWhiteSpace(WebRemoteToken))
                WebRemoteToken = Services.WebRemote.LanAddressResolver.GenerateAccessToken();
            var tokenChanged = !string.Equals(WebRemoteToken, _persistedWebRemoteToken, StringComparison.Ordinal);
            if ((persistLlmFields || WebRemoteEnabled || _webRemoteTokenDirty) && tokenChanged)
            {
                await _secureStorage.SaveApiKeyAsync(WebRemoteTokenCredentialService, WebRemoteToken);
                _persistedWebRemoteToken = WebRemoteToken;
                _webRemoteTokenDirty = false;
            }

            var activePaletteToWrite = AccentPalettes.Normalize(SelectedAccentPalette);
            if (activePaletteToWrite == AccentPalettes.WinterId)
                _winterSpectrumStyle = NormalizeSpectrumStyle(SelectedSpectrumStyle);
            else
                _regularSpectrumStyle = NormalizeSpectrumStyle(SelectedSpectrumStyle);

            var settingsData = new
            {
                llm_provider = providerToWrite,
                llm_base_url = baseUrlToWrite,
                llm_model = modelToWrite,
                llm_active_preset = activePresetToWrite,
                llm_profiles = profilesToWrite,
                llm_preset_profiles = presetProfilesToWrite,
                tts_enabled = TtsEnabled,
                external_tts_fallback_to_edge = ExternalTtsFallbackToEdge,
                theme_mode = ThemeModes.Normalize(SelectedThemeMode),
                is_dark_mode = IsDarkMode,
                enable_starfield = EnableStarfield,
                spectrum_style = NormalizeSpectrumStyle(_regularSpectrumStyle),
                winter_spectrum_style = NormalizeSpectrumStyle(_winterSpectrumStyle),
                accent_palette = activePaletteToWrite,
                compact_mode_topmost = CompactModeTopmost,
                compact_show_lyrics = CompactShowLyrics,
                close_action = NormalizeCloseAction(CloseAction),
                has_prompted_close_action = HasPromptedCloseAction,
                ai_setup_prompt_dismissed = AiSetupPromptDismissed,
                ollama_managed_runtime = managedRuntimeToWrite,
                radio_sound_fx_enabled = RadioSoundFxEnabled,
                curated_set_size = NormalizeCuratedSetSize(CuratedSetSize),
                dj_transition_interval = NormalizeDjTransitionInterval(DjTransitionInterval),
                sleep_timer_close_app = SleepTimerCloseApp,
                podcast_playback_rate = AudioService.NormalizePlaybackRate(PodcastPlaybackRate),
                repeat_mode = AudioService.NormalizeRepeatMode(RepeatMode),
                is_shuffled = IsShuffled,
                start_in_compact_mode = StartInCompactMode,
                show_lyrics_in_stage = ShowLyricsInStage,
                listener_profile_enabled = ListenerProfileEnabled,
                web_remote_enabled = WebRemoteEnabled,
                web_remote_port = WebRemotePort,
                weather_city = WeatherCity,
                weather_latitude = WeatherLatitude,
                weather_longitude = WeatherLongitude,
                speech_mix_mode = SpeechMixMode,
                language = SelectedLanguage,
                ytdlp_cookie_browser = _accounts.YtdlpCookieBrowser ?? "",
                open_subsonic_quality = NormalizeOpenSubsonicQuality(SelectedOpenSubsonicQuality),
                music_source_policy = NormalizeMusicSourcePolicy(SelectedMusicSourcePolicy),
                music_provider_order = MusicProviders.Select(item => item.Id).ToArray(),
                music_provider_disabled = MusicProviders.Where(item => !item.Enabled)
                    .Select(item => item.Id).ToArray(),
                selected_character_id = selectedCharacterIdToWrite,
                character_overrides = overridesJson
            };
            // Settings stored as plaintext JSON in %APPDATA%; API key is in Windows Credential Manager.
            // 序列化与写盘移出 UI 线程：主题切换等 UI 事件触发的保存不得挂住界面
            var settingsFile = _settingsFile;
            Task writeTask;
            lock (_diskIoLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                writeTask = Task.Run(() =>
                {
                    var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
                    var json = JsonSerializer.Serialize(settingsData, jsonOptions);
                    json = MergeWithUnknownDiskKeys(settingsFile, json, jsonOptions);
                    var tempPath = settingsFile + ".tmp";
                    File.WriteAllText(tempPath, json);
                    // 旧配置轮转为 .bak：settings.json 被外部进程覆盖或写坏时留有恢复途径；
                    // .bak 被占用等备份失败只降级为直接覆盖，不能阻塞保存
                    if (File.Exists(settingsFile))
                    {
                        try
                        {
                            File.Replace(tempPath, settingsFile, settingsFile + ".bak");
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Log.Warning(ex, "Failed to rotate settings backup, overwriting directly");
                            File.Move(tempPath, settingsFile, overwrite: true);
                        }
                    }
                    else
                        File.Move(tempPath, settingsFile);
                }, _lifetimeCts.Token);
                _inFlightDiskIoTask = writeTask;
            }
            await writeTask;

            if (Volatile.Read(ref _disposed) != 0)
                return;

            var selectedCharacterChanged = false;
            if (committedCharacter != null)
            {
                selectedCharacterChanged = !string.Equals(SelectedCharacterId, selectedCharacterIdToWrite, StringComparison.OrdinalIgnoreCase);
                SelectedCharacterId = selectedCharacterIdToWrite;
                if (!committedCharacter.IsCustom && committedVoice != null)
                {
                    _overrides[committedCharacter.Id] = (committedVoice.Id, committedPersonality);
                    if (committedEdgePitchHz != 0 || committedEdgeRatePct != 0)
                        _voiceProsodyOverrides[committedCharacter.Id] = (committedEdgePitchHz, committedEdgeRatePct);
                    else
                        _voiceProsodyOverrides.Remove(committedCharacter.Id);
                }
            }

            // 角色相关设置（显式切换主播/语言/TTS/覆盖项）未变化时不触发 CharacterSettingsChanged：
            // 该事件会让 MainWindowViewModel 重新 Initialize DJ 并清空聊天历史，
            // 主题/简洁模式/顶栏切主播的轻量持久化不应带来这个副作用
            var characterSignature = BuildCharacterSignature();
            var characterSettingsChanged = selectedCharacterChanged || characterSignature != _lastCharacterSignature;
            _lastCharacterSignature = characterSignature;

            if (characterSettingsChanged)
                CharacterSettingsChanged?.Invoke();
            _lastSaveSucceeded = true;
            SetStatusMessage(() => AppLanguage.T("设置已保存", "Settings saved"));
            Log.Information("Settings saved to {Path}", _settingsFile);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            // 关闭时取消排队保存，避免 Dispose 后继续写盘。
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save settings");
            SetStatusMessage(() => AppLanguage.T($"保存失败：{ex.Message}", $"Save failed: {ex.Message}"));
        }
        finally
        {
            if (gateHeld)
                _saveGate.Release();
        }
    }

    /// <summary>
    /// 把本次保存负载与盘上配置合并：盘上存在而负载缺失的键原样带回。
    /// 保存是全量覆盖写，构建只写它认识的键——运行过更新的构建后回退时，本构建
    /// 的全量保存会把新版本写入的键整个删除，回新版本后即以默认值固化。合并让
    /// 携带本逻辑的构建在作为旧方降级运行时保住未知键；更旧构建（无合并逻辑）
    /// 已造成的删键不在盘上，无从回填、不在此列。盘上内容不可解析时按整体覆盖
    /// 处理（加载侧 OpenSettingsDocumentAsync 已就损坏告警）。
    /// </summary>
    private static string MergeWithUnknownDiskKeys(string settingsFile, string payloadJson, JsonSerializerOptions options)
    {
        try
        {
            if (!File.Exists(settingsFile))
                return payloadJson;
            if (JsonNode.Parse(File.ReadAllText(settingsFile)) is not JsonObject existing ||
                JsonNode.Parse(payloadJson) is not JsonObject fresh)
                return payloadJson;
            foreach (var key in existing.Select(kv => kv.Key).ToArray())
            {
                if (MigratedSecretDiskKeys.Contains(key))
                    continue;
                if (!fresh.ContainsKey(key))
                    fresh[key] = existing[key]?.DeepClone();
            }
            return fresh.ToJsonString(options);
        }
        catch (JsonException)
        {
            return payloadJson;
        }
    }

    /// <summary>盘上 LLM 字段的透传载体；Profiles/PresetProfiles 为 null 表示盘上无对应对象。</summary>
    private sealed record PersistedLlmState(
        string Provider,
        string BaseUrl,
        string Model,
        string? ActivePreset,
        bool OllamaManagedRuntime,
        Dictionary<string, object>? Profiles,
        Dictionary<string, object>? PresetProfiles);

    private Task<PersistedLlmState?> StartReadPersistedLlmFieldsAsync()
    {
        lock (_diskIoLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Task.FromCanceled<PersistedLlmState?>(new CancellationToken(true));

            var readTask = ReadPersistedLlmFieldsAsync();
            _inFlightDiskIoTask = readTask;
            return readTask;
        }
    }

    private async Task<PersistedLlmState?> ReadPersistedLlmFieldsAsync()
    {
        try
        {
            if (!File.Exists(_settingsFile))
                return null;

            var json = await File.ReadAllTextAsync(_settingsFile, _lifetimeCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Dictionary<string, object>? profiles = null;
            // 与 ParseLlmProfiles 同套白名单/过滤规则；值必须在此作用域内提取成纯
            // 字符串（JsonElement 不能随 using doc 销毁跨作用域使用）
            if (root.TryGetProperty("llm_profiles", out var profilesEl) &&
                profilesEl.ValueKind == JsonValueKind.Object)
            {
                profiles = new Dictionary<string, object>();
                foreach (var entry in profilesEl.EnumerateObject())
                {
                    if (!LlmProfileKeys.Contains(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    profiles[entry.Name] = new
                    {
                        base_url = entry.Value.TryGetProperty("base_url", out var baseUrl) &&
                                   baseUrl.ValueKind == JsonValueKind.String ? baseUrl.GetString() ?? "" : "",
                        model = entry.Value.TryGetProperty("model", out var model) &&
                                model.ValueKind == JsonValueKind.String ? model.GetString() ?? "" : ""
                    };
                }
            }

            Dictionary<string, object>? presetProfiles = null;
            if (root.TryGetProperty("llm_preset_profiles", out var presetProfilesEl) &&
                presetProfilesEl.ValueKind == JsonValueKind.Object)
            {
                presetProfiles = new Dictionary<string, object>();
                foreach (var entry in presetProfilesEl.EnumerateObject())
                {
                    if (!LlmProviderCatalog.NamedPresetIds.Contains(entry.Name) ||
                        entry.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    presetProfiles[entry.Name] = new
                    {
                        endpoint_id = entry.Value.TryGetProperty("endpoint_id", out var ep) &&
                                      ep.ValueKind == JsonValueKind.String ? ep.GetString() ?? "" : "",
                        provider = entry.Value.TryGetProperty("provider", out var pv) &&
                                   pv.ValueKind == JsonValueKind.String ? NormalizeProvider(pv.GetString()) : "openai",
                        base_url = entry.Value.TryGetProperty("base_url", out var baseUrl) &&
                                   baseUrl.ValueKind == JsonValueKind.String ? baseUrl.GetString() ?? "" : "",
                        model = entry.Value.TryGetProperty("model", out var model) &&
                                model.ValueKind == JsonValueKind.String ? model.GetString() ?? "" : ""
                    };
                }
            }

            var activePreset = root.TryGetProperty("llm_active_preset", out var ap) &&
                               ap.ValueKind == JsonValueKind.String
                ? NormalizePresetId(ap.GetString())
                : null;

            var managedRuntime = root.TryGetProperty("ollama_managed_runtime", out var mr) &&
                                 mr.ValueKind == JsonValueKind.True;

            return new PersistedLlmState(
                root.TryGetProperty("llm_provider", out var p) ? NormalizeProvider(p.GetString()) : "openai",
                root.TryGetProperty("llm_base_url", out var b) ? b.GetString() ?? string.Empty : string.Empty,
                root.TryGetProperty("llm_model", out var m) ? m.GetString() ?? string.Empty : string.Empty,
                activePreset,
                managedRuntime,
                profiles,
                presetProfiles);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read persisted LLM fields, falling back to current values");
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCts.Cancel();
        var fetchCts = Interlocked.Exchange(ref _modelFetchCts, null);
        if (fetchCts != null)
        {
            try { fetchCts.Cancel(); } catch (ObjectDisposedException) { }
            fetchCts.Dispose();
        }
        _selectedCharacterSub.Dispose();
        DisposeCustomCharacters();
        _selectedYtdlpBrowserSub.Dispose();
        _openSubsonicQualitySub.Dispose();
        _musicSourcePolicySub.Dispose();
        _themeModeSub?.Dispose();
        _isDarkModeSyncSub?.Dispose();
        _accentPaletteSub.Dispose();
        _spectrumStyleTrackSub.Dispose();
        _weatherCitySearchSub.Dispose();
        _selectedLanguageSub.Dispose();
        _closeActionSub.Dispose();
        _curatedSetSizeSub.Dispose();
        _djTransitionIntervalSub.Dispose();
        _webRemoteToggleSub.Dispose();
        _webRemoteTokenSub.Dispose();
        _listenerProfileToggleSub.Dispose();
        _localModelSettingsSub.Dispose();
        _llmProfileSwapSub.Dispose();
        _llmWatermarkSub.Dispose();
        _llmEndpointSub.Dispose();
        _llmModelSelectionSub.Dispose();
        AppLanguage.Changed -= _onLanguageChanged;
        _accounts.KugouCredentialChanged -= _onKugouCredentialChanged;
        Task diskIoTask;
        lock (_diskIoLock)
        {
            diskIoTask = _inFlightDiskIoTask;
        }
        try
        {
            // 纯后台文件读写任务不回切任何 SynchronizationContext（UI 线程调用 Dispose 也不会死锁）；
            // 必须等待在途 Task.Run / 读盘彻底结束，避免返回后立刻删临时文件或重开时触发占用冲突。
            if (!diskIoTask.Wait(TimeSpan.FromSeconds(5)))
                Log.Warning("Settings disk I/O still in flight during shutdown; last change may be lost");
        }
        catch (AggregateException)
        {
        }
        // 给在途 SaveAsync 一个短窗口退出：改完设置立即关窗时最后一次保存
        // 可能停在 gate/写盘的 await 上，被取消吞掉后静默丢变更
        try
        {
            if (!_saveGate.Wait(TimeSpan.FromMilliseconds(500)))
                Log.Warning("Settings save still in flight during shutdown; last change may be lost");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string LlmCredentialSlot(string provider) => $"{LlmCredentialService}.{provider}";
    private static string LlmPresetCredentialSlot(string presetId, string? endpointId = null)
    {
        var normalizedPreset = presetId.Trim().ToLowerInvariant();
        var domain = LlmProviderCatalog.ResolveCredentialDomain(presetId, endpointId);
        return string.IsNullOrEmpty(domain)
            ? $"{LlmCredentialService}.preset.{normalizedPreset}"
            : $"{LlmCredentialService}.preset.{normalizedPreset}.{domain}";
    }

    private bool TryValidateLlmKey(string? rawKey, out string trimmed)
    {
        trimmed = (rawKey ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return true;

        if (!IsPrintableAscii(trimmed))
        {
            SetStatusMessage(() => AppLanguage.T(
                "API Key 含非 ASCII 字符（复制时可能混入中文或全角符号），请重新粘贴",
                "The API key contains non-ASCII characters (likely pasted Chinese or full-width symbols); please re-paste it"));
            return false;
        }

        if (trimmed.Length > MaxLlmKeyLength)
        {
            SetStatusMessage(() => AppLanguage.T(
                $"API Key 过长（上限 {MaxLlmKeyLength} 字符），请检查是否粘贴了错误内容",
                $"The API key is too long (limit {MaxLlmKeyLength} characters); please check the pasted content"));
            return false;
        }

        return true;
    }

    /// <summary>
    /// 构建 llm_profiles 的序列化快照（键名小写下划线：序列化无命名策略，
    /// PascalCase 会与加载白名单键分裂致档案静默清空）。快照是独立新对象，
    /// 不回写字典本体（切换处理器保持唯一写者）。
    /// </summary>
    private Dictionary<string, object> BuildLlmProfilesSnapshot(
        string activeProvider,
        string baseUrl,
        string model,
        bool overwriteActive)
    {
        var snapshot = new Dictionary<string, object>();
        foreach (var kv in _llmProfiles)
            snapshot[kv.Key] = new { base_url = kv.Value.BaseUrl ?? string.Empty, model = kv.Value.Model ?? string.Empty };
        if (overwriteActive)
            snapshot[activeProvider] = new { base_url = baseUrl ?? string.Empty, model = model ?? string.Empty };
        return snapshot;
    }

    private Dictionary<string, object> BuildLlmPresetProfilesSnapshot(
        string activePreset,
        string activeEndpointId,
        string activeProvider,
        string activeBaseUrl,
        string activeModel)
    {
        var snapshot = new Dictionary<string, object>();
        foreach (var kv in _llmPresetProfiles)
        {
            if (!LlmProviderCatalog.NamedPresetIds.Contains(kv.Key))
                continue;
            snapshot[kv.Key] = new
            {
                endpoint_id = kv.Value.EndpointId ?? string.Empty,
                provider = NormalizeProvider(kv.Value.Provider),
                base_url = kv.Value.BaseUrl ?? string.Empty,
                model = kv.Value.Model ?? string.Empty
            };
        }

        if (!string.Equals(activePreset, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase) &&
            LlmProviderCatalog.NamedPresetIds.Contains(activePreset))
        {
            snapshot[activePreset] = new
            {
                endpoint_id = activeEndpointId ?? string.Empty,
                provider = NormalizeProvider(activeProvider),
                base_url = activeBaseUrl ?? string.Empty,
                model = activeModel ?? string.Empty
            };
        }

        return snapshot;
    }

    /// <summary>解析盘上 llm_profiles：键白名单+逐项 String 过滤，坏档案只丢自己。</summary>
    private static Dictionary<string, LlmProfile>? ParseLlmProfiles(JsonElement root)
    {
        if (!root.TryGetProperty("llm_profiles", out var profilesEl) ||
            profilesEl.ValueKind != JsonValueKind.Object)
            return null;
        var profiles = new Dictionary<string, LlmProfile>();
        foreach (var entry in profilesEl.EnumerateObject())
        {
            if (!LlmProfileKeys.Contains(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object)
                continue;
            profiles[entry.Name] = new LlmProfile
            {
                BaseUrl = entry.Value.TryGetProperty("base_url", out var baseUrl) &&
                          baseUrl.ValueKind == JsonValueKind.String ? baseUrl.GetString() ?? "" : "",
                Model = entry.Value.TryGetProperty("model", out var model) &&
                        model.ValueKind == JsonValueKind.String ? model.GetString() ?? "" : ""
            };
        }
        return profiles;
    }

    /// <summary>解析盘上 llm_preset_profiles：服务商 Id 白名单+逐项 String 过滤。</summary>
    private static Dictionary<string, LlmPresetProfile>? ParseLlmPresetProfiles(JsonElement root)
    {
        if (!root.TryGetProperty("llm_preset_profiles", out var profilesEl) ||
            profilesEl.ValueKind != JsonValueKind.Object)
            return null;

        var profiles = new Dictionary<string, LlmPresetProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in profilesEl.EnumerateObject())
        {
            if (!LlmProviderCatalog.NamedPresetIds.Contains(entry.Name) ||
                entry.Value.ValueKind != JsonValueKind.Object)
                continue;

            var spec = LlmProviderCatalog.FindPreset(entry.Name);
            if (spec == null || spec.IsCustom)
                continue;

            var endpointId = entry.Value.TryGetProperty("endpoint_id", out var epEl) &&
                             epEl.ValueKind == JsonValueKind.String
                ? epEl.GetString() ?? string.Empty
                : string.Empty;
            var provider = entry.Value.TryGetProperty("provider", out var provEl) &&
                           provEl.ValueKind == JsonValueKind.String
                ? NormalizeProvider(provEl.GetString())
                : (LlmProviderCatalog.FindEndpoint(spec, endpointId)?.Protocol
                   ?? spec.Endpoints.FirstOrDefault()?.Protocol
                   ?? "openai");
            var baseUrl = entry.Value.TryGetProperty("base_url", out var baseUrlEl) &&
                          baseUrlEl.ValueKind == JsonValueKind.String
                ? baseUrlEl.GetString() ?? string.Empty
                : string.Empty;
            var model = entry.Value.TryGetProperty("model", out var modelEl) &&
                        modelEl.ValueKind == JsonValueKind.String
                ? modelEl.GetString() ?? string.Empty
                : string.Empty;

            profiles[spec.Id] = new LlmPresetProfile(endpointId, provider, baseUrl, model, string.Empty);
        }

        return profiles;
    }

    private LlmProfile GetProfile(string provider) =>
        _llmProfiles.TryGetValue(provider, out var profile) ? profile : new LlmProfile();

    // 档案字典整体换新（COW）：旧字典实例不被修改，保存序列化线程枚举的快照永不撕裂
    private void UpdateProfile(string provider, LlmProfile profile) =>
        _llmProfiles = new Dictionary<string, LlmProfile>(_llmProfiles) { [provider] = profile };

    private void UpdatePresetProfile(string presetId, LlmPresetProfile profile) =>
        _llmPresetProfiles = new Dictionary<string, LlmPresetProfile>(_llmPresetProfiles, StringComparer.OrdinalIgnoreCase)
        {
            [presetId] = profile
        };

    private void UpdatePresetDomainKey(string slot, string key) =>
        _llmPresetDomainKeys = new Dictionary<string, string>(_llmPresetDomainKeys, StringComparer.OrdinalIgnoreCase)
        {
            [slot] = key ?? string.Empty
        };

    private static string NormalizePresetId(string? presetId)
    {
        var found = LlmProviderCatalog.FindPreset(presetId);
        return found != null ? found.Id : LlmProviderCatalog.CustomId;
    }

    private LlmEndpointSpec? GetActiveEndpointSpec()
    {
        if (string.Equals(ActivePresetId, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase))
            return null;
        var preset = LlmProviderCatalog.FindPreset(ActivePresetId);
        if (preset == null || preset.IsCustom)
            return null;
        return LlmProviderCatalog.FindEndpoint(preset, SelectedEndpointId) ?? preset.Endpoints.FirstOrDefault();
    }

    private void UpdateSelectedPresetChipFlags()
    {
        foreach (var item in LlmPresets)
            item.IsSelected = string.Equals(item.Id, ActivePresetId, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateSelectedModelFlags()
    {
        var current = (Model ?? string.Empty).Trim();
        foreach (var item in QuickModelOptions)
            item.IsSelected = !string.IsNullOrEmpty(current) &&
                              string.Equals(item.ModelId, current, StringComparison.OrdinalIgnoreCase);
        foreach (var item in AvailableModelOptions)
            item.IsSelected = !string.IsNullOrEmpty(current) &&
                              string.Equals(item.ModelId, current, StringComparison.OrdinalIgnoreCase);
    }

    private void SetModelFetchStatus(Func<string> messageFactory)
    {
        _modelFetchStatusFactory = messageFactory;
        ModelFetchStatus = messageFactory();
        HasModelFetchStatus = !string.IsNullOrEmpty(ModelFetchStatus);
    }

    private void ClearModelFetchStatus()
    {
        _modelFetchStatusFactory = null;
        ModelFetchStatus = string.Empty;
        HasModelFetchStatus = false;
    }

    public void SelectModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return;
        Model = modelId.Trim();
    }

    private void RebuildModelChoices()
    {
        var currentModel = (Model ?? string.Empty).Trim();
        var endpoint = GetActiveEndpointSpec();
        var remoteModels = LocalModels ?? new List<string>();
        var recommendedModels = endpoint?.Models ?? Array.Empty<string>();

        var mergedIds = new List<string>();
        var mergedOptions = new List<LlmModelOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in remoteModels)
        {
            var trimmed = id?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !seen.Add(trimmed))
                continue;
            mergedIds.Add(trimmed);
            mergedOptions.Add(new LlmModelOption(
                trimmed,
                isSelected: !string.IsNullOrEmpty(currentModel) &&
                            string.Equals(trimmed, currentModel, StringComparison.OrdinalIgnoreCase),
                isRemote: true,
                isFree: endpoint?.IsFreeModel(trimmed) == true));
        }

        foreach (var id in recommendedModels)
        {
            var trimmed = id?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !seen.Add(trimmed))
                continue;
            mergedIds.Add(trimmed);
            mergedOptions.Add(new LlmModelOption(
                trimmed,
                isSelected: !string.IsNullOrEmpty(currentModel) &&
                            string.Equals(trimmed, currentModel, StringComparison.OrdinalIgnoreCase),
                isRemote: false,
                isFree: endpoint?.IsFreeModel(trimmed) == true));
        }

        AvailableModels = mergedIds;
        AvailableModelOptions = mergedOptions;
        HasAvailableModels = mergedIds.Count > 0;

        var quickSource = recommendedModels.Count > 0
            ? recommendedModels.Take(8)
            : remoteModels.Take(6);
        var quickList = new List<LlmModelOption>();
        var quickSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in quickSource)
        {
            var trimmed = id?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !quickSeen.Add(trimmed))
                continue;
            quickList.Add(new LlmModelOption(
                trimmed,
                isSelected: !string.IsNullOrEmpty(currentModel) &&
                            string.Equals(trimmed, currentModel, StringComparison.OrdinalIgnoreCase),
                isRemote: recommendedModels.Count == 0,
                isFree: endpoint?.IsFreeModel(trimmed) == true));
        }
        QuickModelOptions = quickList;
        HasQuickModelOptions = quickList.Count > 0;
    }

    private void SyncPresetChromeUi()
    {
        var wasSwapping = _isSwappingLlm;
        _isSwappingLlm = true;
        try
        {
            var activeSpec = LlmProviderCatalog.FindPreset(ActivePresetId);
            if (activeSpec != null && !activeSpec.IsCustom)
            {
                var currentEpId = SelectedEndpointId;
                PresetEndpoints = activeSpec.Endpoints
                    .Select(e => new VoiceOption { Id = e.Id, DisplayName = e.DisplayName })
                    .ToList();
                HasMultiplePresetEndpoints = PresetEndpoints.Count > 1;
                SelectedEndpointId = activeSpec.Endpoints.Any(e =>
                    string.Equals(e.Id, currentEpId, StringComparison.OrdinalIgnoreCase))
                    ? currentEpId
                    : (activeSpec.Endpoints.FirstOrDefault()?.Id ?? string.Empty);
                this.RaisePropertyChanged(nameof(SelectedEndpointId));
            }
            else
            {
                PresetEndpoints = new List<VoiceOption>();
                HasMultiplePresetEndpoints = false;
                SelectedEndpointId = string.Empty;
            }

            UpdateSelectedPresetChipFlags();
        }
        finally
        {
            _isSwappingLlm = wasSwapping;
        }

        UpdateBaseUrlWatermark();
        UpdateModelWatermark();
        UpdateEndpointHint();
        RebuildModelChoices();
    }

    private void SaveCurrentFormToActiveProfile()
    {
        var currentProvider = _lastProvider;
        if (string.Equals(ActivePresetId, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase))
        {
            UpdateProfile(currentProvider, new LlmProfile
            {
                BaseUrl = BaseUrl ?? string.Empty,
                Model = Model ?? string.Empty,
                ApiKey = ApiKey ?? string.Empty
            });
        }
        else
        {
            var epId = SelectedEndpointId ?? string.Empty;
            var key = ApiKey ?? string.Empty;
            UpdatePresetProfile(ActivePresetId, new LlmPresetProfile(
                epId,
                currentProvider,
                BaseUrl ?? string.Empty,
                Model ?? string.Empty,
                key));
            if (RequiresApiKey(currentProvider))
                UpdatePresetDomainKey(LlmPresetCredentialSlot(ActivePresetId, epId), key);
        }
    }

    private void HandleProviderChanged(string to, bool triggerModelRefresh = true)
    {
        if (!string.Equals(ActivePresetId, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase) &&
            LlmProviderCatalog.FindPreset(ActivePresetId) is { IsCustom: false } activeSpec)
        {
            var matchingEndpoint = LlmProviderCatalog.FindMatchingEndpointForProtocol(activeSpec, to, SelectedEndpointId);
            if (matchingEndpoint != null)
            {
                ApplyPresetEndpointCore(activeSpec, matchingEndpoint, triggerModelRefresh);
                return;
            }

            // 当前预设不支持目标协议：先存回当前预设档案，再切换回自定义模式下对应协议档案
            SaveCurrentFormToActiveProfile();
            var wasSwapping = _isSwappingLlm;
            _isSwappingLlm = true;
            try
            {
                ActivePresetId = LlmProviderCatalog.CustomId;
                UpdateSelectedPresetChipFlags();
                PresetEndpoints = new List<VoiceOption>();
                HasMultiplePresetEndpoints = false;
                SelectedEndpointId = string.Empty;

                var target = GetProfile(to);
                BaseUrl = target.BaseUrl;
                Model = target.Model;
                if (!string.IsNullOrEmpty(target.ApiKey))
                {
                    ApiKey = target.ApiKey;
                }
                else
                {
                    ApiKey = string.Empty;
                    if (RequiresApiKey(to))
                        _ = LoadProfileKeyFromSlotAsync(to);
                }

                _lastProvider = to;
                LlmNeedsApiKey = RequiresApiKey(to);
            }
            finally
            {
                _isSwappingLlm = wasSwapping;
            }

            UpdateBaseUrlWatermark();
            UpdateModelWatermark();
            UpdateEndpointHint();
            LocalModels = new();
            ClearModelFetchStatus();
            RebuildModelChoices();
            if (triggerModelRefresh)
                _ = RefreshLocalModelsAsync(debounce: true);
            return;
        }

        SwapLlmProfile(_lastProvider, to);
        _lastProvider = to;
        UpdateBaseUrlWatermark();
        UpdateModelWatermark();
        UpdateEndpointHint();
        RebuildModelChoices();
    }

    private void ApplyPresetEndpointCore(LlmPresetSpec spec, LlmEndpointSpec endpoint, bool triggerModelRefresh = true)
    {
        var allSpecModels = spec.Endpoints
            .SelectMany(e => e.Models)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var previousEndpointId = _llmPresetProfiles.TryGetValue(spec.Id, out var previousProfile)
            ? previousProfile.EndpointId
            : SelectedEndpointId;
        var oldSlot = LlmPresetCredentialSlot(spec.Id, previousEndpointId);
        var newSlot = LlmPresetCredentialSlot(spec.Id, endpoint.Id);
        if (RequiresApiKey(_lastProvider))
            UpdatePresetDomainKey(oldSlot, ApiKey ?? string.Empty);

        var wasSwapping = _isSwappingLlm;
        _isSwappingLlm = true;
        try
        {
            var targetProtocol = NormalizeProvider(endpoint.Protocol);
            SelectedEndpointId = endpoint.Id;
            SelectedProvider = targetProtocol;
            _lastProvider = targetProtocol;
            LlmNeedsApiKey = RequiresApiKey(targetProtocol);
            BaseUrl = endpoint.BaseUrl;

            var trimmedModel = (Model ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmedModel))
            {
                Model = endpoint.Models.FirstOrDefault() ?? string.Empty;
            }
            else if (endpoint.Models.Count > 0 &&
                     !endpoint.Models.Contains(trimmedModel, StringComparer.OrdinalIgnoreCase) &&
                     allSpecModels.Contains(trimmedModel))
            {
                Model = endpoint.Models[0];
            }

            if (!string.Equals(oldSlot, newSlot, StringComparison.OrdinalIgnoreCase))
            {
                if (_llmPresetDomainKeys.TryGetValue(newSlot, out var cachedDomainKey) &&
                    !string.IsNullOrEmpty(cachedDomainKey))
                {
                    ApiKey = cachedDomainKey;
                }
                else
                {
                    ApiKey = string.Empty;
                    if (LlmNeedsApiKey)
                        _ = LoadPresetKeyFromSlotAsync(spec.Id, endpoint.Id);
                }
            }

            if (LlmNeedsApiKey)
                UpdatePresetDomainKey(newSlot, ApiKey ?? string.Empty);

            UpdatePresetProfile(spec.Id, new LlmPresetProfile(
                endpoint.Id,
                targetProtocol,
                BaseUrl ?? string.Empty,
                Model ?? string.Empty,
                ApiKey ?? string.Empty));
        }
        finally
        {
            _isSwappingLlm = wasSwapping;
        }

        UpdateBaseUrlWatermark();
        UpdateModelWatermark();
        UpdateEndpointHint();
        LocalModels = new();
        ClearModelFetchStatus();
        RebuildModelChoices();
        if (triggerModelRefresh)
            _ = RefreshLocalModelsAsync(debounce: true);
    }

    /// <summary>
    /// 应用主流大模型服务商预置：切换预设时保留旧服务商/自定义档案，并恢复目标服务商各自配置与 Key。
    /// 只改表单字段与档案缓存，不触碰运行中服务配置。
    /// </summary>
    private void ApplyLlmPreset(string? presetId)
    {
        if (_isLoading || string.IsNullOrWhiteSpace(presetId))
            return;

        var spec = LlmProviderCatalog.FindPreset(presetId);
        if (spec == null)
            return;

        SaveCurrentFormToActiveProfile();

        var wasSwapping = _isSwappingLlm;
        _isSwappingLlm = true;
        try
        {
            ActivePresetId = spec.Id;
            UpdateSelectedPresetChipFlags();

            if (spec.IsCustom)
            {
                PresetEndpoints = new List<VoiceOption>();
                HasMultiplePresetEndpoints = false;
                SelectedEndpointId = string.Empty;

                var customTarget = GetProfile(_lastProvider);
                BaseUrl = customTarget.BaseUrl;
                Model = customTarget.Model;
                if (!string.IsNullOrEmpty(customTarget.ApiKey))
                {
                    ApiKey = customTarget.ApiKey;
                }
                else
                {
                    ApiKey = string.Empty;
                    if (RequiresApiKey(_lastProvider))
                        _ = LoadProfileKeyFromSlotAsync(_lastProvider);
                }
                LlmNeedsApiKey = RequiresApiKey(_lastProvider);
            }
            else
            {
                PresetEndpoints = spec.Endpoints
                    .Select(e => new VoiceOption { Id = e.Id, DisplayName = e.DisplayName })
                    .ToList();
                HasMultiplePresetEndpoints = PresetEndpoints.Count > 1;

                if (_llmPresetProfiles.TryGetValue(spec.Id, out var saved))
                {
                    var endpoint = LlmProviderCatalog.FindEndpoint(spec, saved.EndpointId)
                                   ?? LlmProviderCatalog.FindMatchingEndpointForProtocol(spec, NormalizeProvider(saved.Provider), null)
                                   ?? spec.Endpoints[0];
                    var targetProvider = NormalizeProvider(string.IsNullOrWhiteSpace(saved.Provider)
                        ? endpoint.Protocol
                        : saved.Provider);
                    var targetSlot = LlmPresetCredentialSlot(spec.Id, endpoint.Id);
                    var savedSlot = LlmPresetCredentialSlot(spec.Id, saved.EndpointId);
                    var resolvedKey = _llmPresetDomainKeys.TryGetValue(targetSlot, out var domainKey) && !string.IsNullOrEmpty(domainKey)
                        ? domainKey
                        : (string.Equals(targetSlot, savedSlot, StringComparison.OrdinalIgnoreCase) ? saved.ApiKey : string.Empty);
                    SelectedEndpointId = endpoint.Id;
                    SelectedProvider = targetProvider;
                    _lastProvider = targetProvider;
                    LlmNeedsApiKey = RequiresApiKey(targetProvider);
                    BaseUrl = saved.BaseUrl;
                    Model = saved.Model;
                    if (!string.IsNullOrEmpty(resolvedKey))
                    {
                        ApiKey = resolvedKey;
                        if (LlmNeedsApiKey)
                            UpdatePresetDomainKey(targetSlot, resolvedKey);
                    }
                    else
                    {
                        ApiKey = string.Empty;
                        if (LlmNeedsApiKey)
                            _ = LoadPresetKeyFromSlotAsync(spec.Id, endpoint.Id);
                    }
                }
                else
                {
                    var endpoint = spec.Endpoints[0];
                    var targetProvider = NormalizeProvider(endpoint.Protocol);
                    var targetSlot = LlmPresetCredentialSlot(spec.Id, endpoint.Id);
                    SelectedEndpointId = endpoint.Id;
                    SelectedProvider = targetProvider;
                    _lastProvider = targetProvider;
                    LlmNeedsApiKey = RequiresApiKey(targetProvider);
                    BaseUrl = endpoint.BaseUrl;
                    Model = endpoint.Models.FirstOrDefault() ?? string.Empty;
                    if (_llmPresetDomainKeys.TryGetValue(targetSlot, out var domainKey) && !string.IsNullOrEmpty(domainKey))
                    {
                        ApiKey = domainKey;
                    }
                    else
                    {
                        ApiKey = string.Empty;
                        if (LlmNeedsApiKey)
                            _ = LoadPresetKeyFromSlotAsync(spec.Id, endpoint.Id);
                    }
                }

                // 同步写入档案缓存，防止异步凭据回填晚到时冲掉新填入的 BaseUrl/Model
                UpdatePresetProfile(spec.Id, new LlmPresetProfile(
                    SelectedEndpointId,
                    _lastProvider,
                    BaseUrl ?? string.Empty,
                    Model ?? string.Empty,
                    ApiKey ?? string.Empty));
            }
        }
        finally
        {
            _isSwappingLlm = wasSwapping;
        }

        UpdateBaseUrlWatermark();
        UpdateModelWatermark();
        UpdateEndpointHint();
        LocalModels = new();
        ClearModelFetchStatus();
        RebuildModelChoices();
        _ = RefreshLocalModelsAsync(debounce: true);

        // 引导提示（随语言动态刷新）
        var targetId = spec.Id;
        if (spec.IsCustom)
        {
            SetStatusMessage(() => AppLanguage.T(
                "已切换到自定义配置，可自由选择协议格式并填写接口地址与模型",
                "Switched to Custom configuration; choose a protocol format and enter your endpoint and model"));
        }
        else if (_lastProvider == "local")
        {
            SetStatusMessage(() => AppLanguage.T(
                "已切到本地模型预置，确保 Ollama / LM Studio 已运行后点击测试或保存",
                "Applied local model preset; make sure Ollama / LM Studio is running locally, then Test or Save"));
        }
        else
        {
            SetStatusMessage(() =>
            {
                var currentPreset = LlmPresets.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
                var name = currentPreset?.DisplayName ?? targetId;
                return AppLanguage.T(
                    $"已填入 {name} 预置配置，填入 API Key 后点击测试或保存即可生效",
                    $"Applied {name} preset; enter your API key, then Test or Save");
            });
        }
    }

    private void SwapLlmProfile(string from, string to)
    {
        UpdateProfile(from, new LlmProfile
        {
            BaseUrl = BaseUrl ?? string.Empty,
            Model = Model ?? string.Empty,
            ApiKey = ApiKey ?? string.Empty
        });
        var target = GetProfile(to);
        BaseUrl = target.BaseUrl;
        Model = target.Model;
        if (!string.IsNullOrEmpty(target.ApiKey))
        {
            ApiKey = target.ApiKey;
        }
        else
        {
            // 本会话首次切到该服务且缓存为空：从凭据专槽回填（不回退旧 llm 单槽——
            // 那里镜像的是上次保存时 active 服务的 Key，回退会把 A 服务的 Key 串进 B 服务）
            ApiKey = string.Empty;
            _ = LoadProfileKeyFromSlotAsync(to);
        }
        LlmNeedsApiKey = RequiresApiKey(to);
    }

    /// <summary>
    /// 从凭据专槽回填表单 Key 字段。双守卫：回填时 SelectedProvider 仍是发起服务
    /// 且用户尚未手输才应用；ISecureStorage 无取消令牌，Dispose 后靠 _disposed 早退。
    /// </summary>
    private async Task LoadProfileKeyFromSlotAsync(string provider)
    {
        try
        {
            var key = await _secureStorage.GetApiKeyAsync(LlmCredentialSlot(provider));
            if (Volatile.Read(ref _disposed) != 0)
                return;
            if (!string.Equals(ActivePresetId, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase))
                return;
            if (!string.Equals(NormalizeProvider(SelectedProvider), provider, StringComparison.Ordinal))
                return;
            if (string.IsNullOrEmpty(key) || !string.IsNullOrEmpty(ApiKey))
                return;
            var cached = GetProfile(provider);
            if (string.IsNullOrEmpty(cached.ApiKey))
                UpdateProfile(provider, new LlmProfile
                {
                    BaseUrl = cached.BaseUrl,
                    Model = cached.Model,
                    ApiKey = key
                });
            ApiKey = key;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to load per-provider LLM key from credential slot");
        }
    }

    /// <summary>
    /// 从预设服务商凭据专槽回填表单 Key 字段。三守卫：回填时 ActivePresetId 与凭据计费域仍匹配且用户尚未手输。
    /// </summary>
    private async Task LoadPresetKeyFromSlotAsync(string presetId, string? endpointId = null)
    {
        try
        {
            var targetSlot = LlmPresetCredentialSlot(presetId, endpointId);
            var key = await _secureStorage.GetApiKeyAsync(targetSlot);
            if (Volatile.Read(ref _disposed) != 0)
                return;
            if (!string.Equals(ActivePresetId, presetId, StringComparison.OrdinalIgnoreCase))
                return;
            var activeSlot = LlmPresetCredentialSlot(ActivePresetId, SelectedEndpointId);
            if (!string.Equals(activeSlot, targetSlot, StringComparison.OrdinalIgnoreCase))
                return;
            if (string.IsNullOrEmpty(key) || !string.IsNullOrEmpty(ApiKey))
                return;
            UpdatePresetDomainKey(targetSlot, key);
            if (_llmPresetProfiles.TryGetValue(presetId, out var cached) && string.IsNullOrEmpty(cached.ApiKey))
                UpdatePresetProfile(presetId, cached with { ApiKey = key });
            ApiKey = key;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to load per-preset LLM key from credential slot");
        }
    }

    /// <summary>
    /// 解析当前生效的 Base URL：若用户显式输入非空地址则取用户输入；
    /// 若留空且当前处于命名服务商预设，则回退该预设当前端点的内置默认地址（与 BaseUrlWatermark 承诺一致），
    /// 防止命名预设留空时被 LLMService 兜底发往 OpenAI/Anthropic 官方域名。
    /// </summary>
    private string GetEffectiveBaseUrl()
    {
        var trimmed = (BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(trimmed))
            return trimmed;
        var endpoint = GetActiveEndpointSpec();
        if (endpoint != null && !string.IsNullOrWhiteSpace(endpoint.BaseUrl))
            return endpoint.BaseUrl.Trim().TrimEnd('/');
        return string.Empty;
    }

    private void ConfigureLlm(string? apiKeyOverride = null)
    {
        _llmService.Configure(new LLMConfig
        {
            Provider = NormalizeProvider(SelectedProvider),
            ApiKey = (apiKeyOverride ?? ApiKey ?? string.Empty).Trim(),
            BaseUrl = GetEffectiveBaseUrl(),
            Model = (Model ?? string.Empty).Trim()
        });
    }

    private void NormalizeLlmInputs()
    {
        ApiKey = (ApiKey ?? string.Empty).Trim();
        BaseUrl = (BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        Model = (Model ?? string.Empty).Trim();
    }

    /// <summary>
    /// API Key 会原样进入 HTTP 请求头（Authorization/x-api-key），HttpClient 拒绝
    /// 非 ASCII 头；可打印 ASCII 0x20–0x7E 之外（含中文、全角符号、控制字符）一律拦截。
    /// </summary>
    private static bool IsPrintableAscii(string value) =>
        value.All(ch => ch >= ' ' && ch <= '~');

    private static string NormalizeProvider(string? provider) => provider?.ToLowerInvariant() switch
    {
        "claude" or "anthropic" => "anthropic",
        "ollama" or "local" => "local",
        _ => "openai"
    };

    private static string NormalizeSpectrumStyle(string? style) => style?.ToLowerInvariant() switch
    {
        "mirror" => "mirror",
        "wave" => "wave",
        "particles" => "particles",
        "vfd" => "vfd",
        "vu" => "vu",
        "crt" => "crt",
        "aurora" => "aurora",
        "off" => "off",
        _ => "bars"
    };

    internal static int NormalizeCuratedSetSize(int value)
        => Math.Clamp(value, MinCuratedSetSize, MaxCuratedSetSize);

    internal static int NormalizeDjTransitionInterval(int value)
        => Math.Clamp(value, MinDjTransitionInterval, MaxDjTransitionInterval);

    /// <summary>供 DJ 设置控制器异步校验并解析城市名（走既有 IWeatherService 地理编码）。</summary>
    internal async Task<GeoPlace?> ResolveWeatherCityForDjAsync(string city, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(city))
            return null;
        var places = await _weather.SearchPlacesAsync(city.Trim(), cancellationToken);
        return places is { Count: > 0 } ? places[0] : null;
    }

    /// <summary>供 DJ 设置控制器应用已确认地点，或还原历史 (city, lat, lon) 快照（清空即恢复 IP 自动定位）。</summary>
    internal void ApplyWeatherLocationFromDj(string? city, double? latitude, double? longitude)
    {
        _ = Interlocked.Increment(ref _weatherRelocalizeEpoch);
        _suppressedWeatherSearchText = null;
        var normalizedCity = string.IsNullOrWhiteSpace(city) ? string.Empty : city.Trim();
        WeatherCity = normalizedCity;
        _selectedWeatherPlaceName = normalizedCity;
        WeatherLatitude = normalizedCity.Length == 0 ? null : latitude;
        WeatherLongitude = normalizedCity.Length == 0 ? null : longitude;
        WeatherCitySuggestions = Array.Empty<GeoPlace>();
        WeatherCityNoMatch = false;
        WeatherCitySearchFailed = false;
        RequestUiStateSave();
    }

    /// <summary>供 DJ 设置控制器切换单个音源启停（至少保留 1 个启用源，防搜歌全瘫痪）。</summary>
    internal async Task<(bool Applied, bool PreviousEnabled, string? ErrorMessage)> SetMusicProviderEnabledFromDjAsync(
        string providerId,
        bool enabled)
    {
        var option = MusicProviders.FirstOrDefault(p =>
            string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));
        if (option == null)
        {
            return (false, false, AppLanguage.T(
                $"未找到音源「{providerId}」",
                $"Music source \"{providerId}\" was not found"));
        }

        var previous = option.Enabled;
        if (previous == enabled)
            return (false, previous, null);

        if (!enabled && MusicProviders.Count(p => p.Enabled) <= 1)
        {
            return (false, previous, AppLanguage.T(
                "至少需要保留一个启用的音源，未能关闭最后一个音源。",
                "At least one music source must remain enabled."));
        }

        option.Enabled = enabled;
        await ApplyMusicProviderOptionsAsync();
        return (true, previous, null);
    }

    /// <summary>
    /// 供 DJ 设置控制器调整指定主播的内置 Edge 语速/音调并轻量持久化（不触发 CharacterSettingsChanged 重置对话历史）。
    /// </summary>
    internal bool SetVoiceProsodyFromDj(CharacterProfile character, int pitchHz, int ratePct)
    {
        if (character == null)
            return false;

        var clampedPitch = CharacterTtsConfig.ClampEdgePitch(pitchHz);
        var clampedRate = CharacterTtsConfig.ClampEdgeRate(ratePct);

        if (character.IsCustom)
        {
            character.TtsConfig ??= new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.Edge,
                ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(character.Id)
            };
            character.TtsConfig.EdgePitchHz = clampedPitch;
            character.TtsConfig.EdgeRatePct = clampedRate;
            PersistCustomCharacters();
        }
        else
        {
            if (!_overrides.ContainsKey(character.Id))
                _overrides[character.Id] = (character.VoiceId, character.PersonalityPrompt);
            if (clampedPitch != 0 || clampedRate != 0)
                _voiceProsodyOverrides[character.Id] = (clampedPitch, clampedRate);
            else
                _voiceProsodyOverrides.Remove(character.Id);
        }

        if (SelectedCharacter != null &&
            string.Equals(SelectedCharacter.Id, character.Id, StringComparison.OrdinalIgnoreCase))
        {
            CharacterEdgePitchHz = clampedPitch;
            CharacterEdgeRatePct = clampedRate;
        }

        // 对齐签名，避免轻量持久化时触发 CharacterSettingsChanged 进而清空当前 DJ 聊天历史
        _lastCharacterSignature = BuildCharacterSignature();
        RequestUiStateSave();
        return true;
    }

    internal static string NormalizeCloseAction(string? action) => action?.ToLowerInvariant() switch
    {
        "exit" => "exit",
        "ask" => "ask",
        _ => "tray"
    };

    private void RefreshOwnCharactersLocalization()
    {
        foreach (var profile in Characters)
            profile.RefreshLocalizedText();
    }

    internal static string NormalizeCharacterId(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var matched = CharacterProfile.Presets.Find(c =>
                string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched != null)
                return matched.Id;
        }
        return CharacterProfile.Presets[0].Id;
    }

    private static bool RequiresApiKey(string provider)
        => !string.Equals(NormalizeProvider(provider), "local", StringComparison.OrdinalIgnoreCase);

    private void SetUpdateStatus(Func<string> factory)
    {
        _updateStatusFactory = factory;
        UpdateStatusText = factory();
    }

    private void RefreshUpdateTexts()
    {
        var ver = _appUpdate.CurrentVersion;
        AppVersionText = _appUpdate.IsInstalled
            ? AppLanguage.T($"TuanRadio FM v{ver}（安装版）", $"TuanRadio FM v{ver} (Installed)")
            : AppLanguage.T($"TuanRadio FM v{ver}（免安装版）", $"TuanRadio FM v{ver} (Portable)");

        IsUpdateDownloading = IsUpdateBusy && UpdatePhase == UpdateActionPhase.Download;
        if (!IsUpdateDownloading && UpdateDownloadPercent != 0)
            UpdateDownloadPercent = 0;

        if (IsUpdateBusy)
        {
            UpdateActionButtonText = UpdatePhase == UpdateActionPhase.Download
                ? AppLanguage.T($"正在下载 {UpdateDownloadPercent}%…", $"Downloading {UpdateDownloadPercent}%…")
                : AppLanguage.T("正在检查…", "Checking…");
            return;
        }

        UpdateActionButtonText = UpdatePhase switch
        {
            UpdateActionPhase.Download => AppLanguage.T("下载并更新", "Download & update"),
            UpdateActionPhase.OpenReleasePage => AppLanguage.T("前往下载页", "Open download page"),
            UpdateActionPhase.RestartToApply => AppLanguage.T("立即重启并更新", "Restart to update"),
            _ => AppLanguage.T("检查更新", "Check for updates")
        };
    }

    private async Task ExecuteUpdateActionAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || IsUpdateBusy)
            return;

        switch (UpdatePhase)
        {
            case UpdateActionPhase.Check:
                await RunUpdateCheckAsync();
                break;

            case UpdateActionPhase.Download:
                await RunUpdateDownloadAsync();
                break;

            case UpdateActionPhase.OpenReleasePage:
                var url = _pendingUpdate?.ReleasePageUrl ?? AppUpdateService.ReleasesPageUrl;
                OpenExternalUrl(url);
                break;

            case UpdateActionPhase.RestartToApply:
                if (_pendingUpdate != null)
                {
                    try
                    {
                        _appUpdate.ApplyUpdatesAndRestart(_pendingUpdate);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Failed to apply update and restart");
                        SetUpdateStatus(() => AppLanguage.T(
                            "应用更新失败，请前往下载页手动获取最新版",
                            "Failed to apply update; please download the latest release manually"));
                        UpdatePhase = UpdateActionPhase.OpenReleasePage;
                        RefreshUpdateTexts();
                    }
                }
                break;
        }
    }

    private async Task RunUpdateCheckAsync()
    {
        IsUpdateBusy = true;
        RefreshUpdateTexts();
        try
        {
            var result = await _appUpdate.CheckForUpdatesAsync(_lifetimeCts.Token);
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (result.HasUpdate)
            {
                _pendingUpdate = result;
                var latestVer = result.LatestVersion ?? _appUpdate.CurrentVersion;
                if (result.CanInstallInApp)
                {
                    UpdatePhase = UpdateActionPhase.Download;
                    SetUpdateStatus(() => AppLanguage.T(
                        $"发现新版本 v{latestVer}，可直接在应用内下载更新",
                        $"New version v{latestVer} available for in-app update"));
                }
                else
                {
                    UpdatePhase = UpdateActionPhase.OpenReleasePage;
                    SetUpdateStatus(() => AppLanguage.T(
                        $"发现新版本 v{latestVer}（免安装版请前往发布页下载更新）",
                        $"New version v{latestVer} available on the release page"));
                }
            }
            else
            {
                _pendingUpdate = null;
                UpdatePhase = UpdateActionPhase.Check;
                var curVer = _appUpdate.CurrentVersion;
                SetUpdateStatus(() => AppLanguage.T(
                    $"当前已是最新版本（v{curVer}）",
                    $"You're up to date (v{curVer})"));
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "App update check failed");
            UpdatePhase = UpdateActionPhase.Check;
            SetUpdateStatus(() => AppLanguage.T(
                "检查更新失败，请检查网络或稍后重试",
                "Update check failed; check your network and try again"));
        }
        finally
        {
            IsUpdateBusy = false;
            RefreshUpdateTexts();
        }
    }

    private async Task RunUpdateDownloadAsync()
    {
        if (_pendingUpdate == null)
        {
            UpdatePhase = UpdateActionPhase.Check;
            RefreshUpdateTexts();
            return;
        }

        IsUpdateBusy = true;
        UpdateDownloadPercent = 0;
        RefreshUpdateTexts();
        try
        {
            await _appUpdate.DownloadUpdatesAsync(
                _pendingUpdate,
                percent =>
                {
                    UpdateDownloadPercent = Math.Clamp(percent, 0, 100);
                    RefreshUpdateTexts();
                },
                _lifetimeCts.Token);

            if (Volatile.Read(ref _disposed) != 0)
                return;

            var latestVer = _pendingUpdate.LatestVersion ?? _appUpdate.CurrentVersion;
            UpdatePhase = UpdateActionPhase.RestartToApply;
            SetUpdateStatus(() => AppLanguage.T(
                $"v{latestVer} 已下载完成，点击按钮重启即可完成更新",
                $"v{latestVer} downloaded; click to restart and finish updating"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "App update download failed");
            UpdatePhase = UpdateActionPhase.Download;
            SetUpdateStatus(() => AppLanguage.T(
                "更新包下载失败，请稍后重试",
                "Failed to download update; please try again"));
        }
        finally
        {
            IsUpdateBusy = false;
            RefreshUpdateTexts();
        }
    }

    private static void OpenExternalUrlSafe(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open external release page: {Url}", uri.AbsoluteUri);
        }
    }
}
