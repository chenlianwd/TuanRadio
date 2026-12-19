using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Text.Json;
using Android.Content;
using Android.Content.Res;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Kugou;
using AIRadio.NativeProviders.Netease;
using Serilog;

namespace AIRadio.Android.Services;

public sealed record FreeCloudVerifyResult(
    bool Success,
    string Message,
    bool UsedFallbackModel = false);

internal enum TrackSelectionResult { Superseded, Submitted, Unavailable }

/// <summary>
/// 进程级 Android 电台核心运行时（由前台 MediaSessionService 持有生命周期，Activity 销毁不中断播放）。
/// 完整组装 AIRadio.Core、AIRadio.Desktop.Music（原生网易云/酷狗 + 开放曲库 + 网络电台 + 播客）与 Media3/AudioRecord。
/// </summary>
public sealed partial class AndroidRadioHost : IDisposable
{
    private static readonly object SingletonGate = new();
    private static AndroidRadioHost? _instance;

    /// <summary>经 HTTPS 实测验证的全链路 HTTPS 精选电台（零明文降级）。</summary>
    public static readonly IReadOnlyList<(string Name, string Genre, string StreamUrl)> VerifiedHttpsStations =
    [
        ("Radio Swiss Jazz", "Jazz", "https://stream.srg-ssr.ch/srgssr/rsj/mp3/128"),
        ("Radio Swiss Classic", "Classical", "https://stream.srg-ssr.ch/srgssr/rsc_de/mp3/128"),
        ("Radio Swiss Pop", "Pop", "https://stream.srg-ssr.ch/srgssr/rsp/mp3/128"),
        ("SomaFM Groove Salad", "Ambient", "https://ice1.somafm.com/groovesalad-128-mp3"),
        ("SomaFM Beat Blender", "Lofi", "https://ice2.somafm.com/beatblender-128-mp3"),
        ("SomaFM Secret Agent", "Lounge", "https://ice2.somafm.com/secretagent-128-mp3"),
    ];

    private readonly Context _appContext;
    private static IUiDispatcher Dispatcher => AndroidUiDispatcher.Instance;
    private readonly CompositeDisposable _subscriptions = new();
    private readonly ConcurrentQueue<string> _eventLog = new();
    private readonly ConcurrentDictionary<string, LyricResult?> _lyricCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte[]?> _coverCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _httpClient;
    private readonly HttpClient _llmHttpClient;

    private CancellationTokenSource? _lyricCts;
    private CancellationTokenSource? _coverCts;
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private long _lastUpdateCheckMs;
    private int _updateCheckState; // 0 = 还没查过，1 = 查成了，2 = 没查成
    private long _lastPodcastProgressTickMs;
    private long _trackSelectionVersion;
    private int _disposed;

    public AndroidAppPaths Paths { get; }
    public AndroidSecureStorage SecureStorage { get; }
    public AndroidExternalLauncher ExternalLauncher { get; }
    public AndroidSettingsStore SettingsStore { get; }
    public AndroidPlatformBridge PlatformBridge { get; } = new();
    /// <summary>由播放器解码出的 PCM 算出来的频谱，电台页的舞台每帧来取。</summary>
    public PcmSpectrumSource Spectrum { get; }
    public AndroidPlaybackEngine PlaybackEngine { get; }
    public AndroidTtsOutput TtsOutput { get; }
    public AudioService Audio { get; }
    public LLMService Llm { get; }
    public ITtsService Tts { get; }
    public WeatherService Weather { get; }
    public LocalLibraryProvider LocalLibrary { get; }
    public AudiusProvider Audius { get; }
    public MusicAccountStore Accounts { get; }
    public StreamTransportPolicy StreamPolicy { get; }
    public NativeNeteaseApiClient NeteaseApiClient { get; }
    public NativeKugouApiClient KugouApiClient { get; }
    public NeteaseAccountService NeteaseAccount { get; }
    public KugouAccountService KugouAccount { get; }
    public KugouPlaylistService KugouPlaylists { get; }
    public KugouPlaylistCacheStore KugouPlaylistCache { get; }
    public string? KugouAccountUserId => KugouCookieCodec.Get(Accounts.KugouCookie, "userid");
    public MusicSourceBroker MusicBroker { get; }
    public CustomRadioStorage CustomRadio { get; }
    public RadioBrowserClient RadioBrowser { get; }
    public PodcastStorage Podcasts { get; }
    public PodcastRssService PodcastRss { get; }
    public PodcastOpmlService PodcastOpml { get; }
    public PlaylistFileParser PlaylistParser { get; }
    public ListeningProfileService ListeningProfile { get; }
    public DJService Dj { get; }
    public RecommendationService Recommendation { get; }
    public SleepTimerService SleepTimer { get; }
    public SceneModeService SceneMode { get; }
    public PlaybackPreflightService Preflight { get; }
    public RadioOrchestrator Orchestrator { get; }

    public string LastLiveMetadata { get; private set; } = string.Empty;
    public LyricResult? CurrentLyrics { get; private set; }
    public TrackMediaInfo? CurrentMediaInfo { get; private set; }
    public bool IsSearching { get; private set; }
    public bool IsProcessing { get; private set; }
    public bool IsTtsSpeaking { get; private set; }
    public bool HasFailure { get; private set; }
    public bool IsAiConfigured => Llm.IsConfigured();

    /// <summary>当前曲目音质徽标：优先展示 ExoPlayer 实测编码/码率，尚未解出时以音源声明值兜底。</summary>
    public string CurrentDisplayQuality
    {
        get
        {
            var track = Audio.CurrentTrack;
            if (track is null)
                return string.Empty;

            if (CurrentMediaInfo is { } info &&
                (string.Equals(info.TrackId, track.Id, StringComparison.Ordinal) ||
                 string.Equals(info.TrackId, track.SourceId, StringComparison.Ordinal)))
            {
                var codec = string.IsNullOrWhiteSpace(info.Codec) ||
                            string.Equals(info.Codec, "UNKNOWN", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : info.Codec.Trim();
                if (info.BitrateKbps is > 0)
                    return string.IsNullOrEmpty(codec) ? $"{info.BitrateKbps.Value}k" : $"{codec} {info.BitrateKbps.Value}k";
                if (!string.IsNullOrEmpty(codec))
                    return codec;
            }

            return track.DisplayQuality;
        }
    }

    /// <summary>最近一次取到的天气，只给 DJ 当背景；取不到为 null。</summary>
    public WeatherInfo? CurrentWeather { get; private set; }

    /// <summary>安装包的版本号，与发布标签 android-v 后面那段一致。</summary>
    public string AppVersion { get; }

    /// <summary>
    /// 比现在新的 Android 版本；没查到或查不了时为 null。关掉过提示的版本仍在这里，
    /// 只是电台页不再为它亮横幅，设置页照常如实显示。
    /// </summary>
    public AndroidUpdateInfo? PendingUpdate { get; private set; }

    // 电台页的更新横幅：这个版本的提示没被关掉时才亮
    public bool ShowUpdateBanner
        => PendingUpdate?.LatestVersion is { } version && version != SettingsStore.Current.DismissedUpdateVersion;
    public string CurrentCharacterId => SettingsStore.Current.CharacterId;

    public RadioState CurrentRadioState => RadioOrchestrator.DeriveRadioState(
        HasFailure,
        IsTtsSpeaking,
        IsSearching,
        IsProcessing || IsChatBusy,
        Audio.IsPlaying);

    public event Action? StateUpdated;
    public event Action? PositionUpdated;
    public event Action? LyricsUpdated;
    public event Action? SettingsUpdated;
    public event Action? WindowResumed;

    public static AndroidRadioHost GetOrCreate(Context context)
    {
        lock (SingletonGate)
        {
            if (_instance is { _disposed: 0 })
                return _instance;

            _instance = new AndroidRadioHost(context.ApplicationContext ?? context);
            return _instance;
        }
    }

    private AndroidRadioHost(Context appContext)
    {
        _appContext = appContext;
        UiDispatchers.RegisterDefault(AndroidUiDispatcher.Instance);

        Paths = new AndroidAppPaths(appContext);
        // 诊断日志越早装上越好：后面各服务启动期间的日志和未处理异常都要有地方落
        AndroidDiagnostics.Install(Paths);
        SecureStorage = new AndroidSecureStorage(appContext);
        ExternalLauncher = new AndroidExternalLauncher(appContext);
        SettingsStore = new AndroidSettingsStore(Paths);
        var settingsLoaded = SettingsStore.TryPreload();
        // 语言变化通知统一经界面线程发出（核心服务也会订阅），须早于第一次应用语言
        AppLanguage.SetUiMarshal(AndroidUiDispatcher.Instance.Post);
        ResolveUiLanguage();

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _llmHttpClient = LLMService.CreateHttpClient();
        Llm = new LLMService(_llmHttpClient);
        Tts = new TtsRouterService(_httpClient, SecureStorage);
        Weather = new WeatherService(_httpClient);
        AppVersion = _appContext.PackageManager?.GetPackageInfo(_appContext.PackageName ?? string.Empty, 0)?.VersionName ?? string.Empty;

        _documentAccess = new AndroidLocalLibraryAccess(appContext);
        _libraryPreferences = appContext.GetSharedPreferences("tuanradio_local_library", FileCreationMode.Private)
            ?? throw new InvalidOperationException("Android SharedPreferences is unavailable.");
        LocalLibrary = new LocalLibraryProvider(Paths, _documentAccess);
        SourceCredentials = new AndroidSourceCredentials(SecureStorage);
        Audius = new AudiusProvider(storage: SecureStorage);

        Accounts = new MusicAccountStore(SecureStorage);
        StreamPolicy = new StreamTransportPolicy();
        NeteaseApiClient = new NativeNeteaseApiClient(_httpClient);
        KugouApiClient = new NativeKugouApiClient(
            _httpClient,
            () => ToKugouDeviceProfile(Accounts.KugouDevice),
            new KugouApiOptions(KugouPlatformMode.Standard, PreferHttpsForLegacyHttpEndpoints: true));
        NeteaseAccount = new NeteaseAccountService(NeteaseApiClient);
        KugouAccount = new KugouAccountService(KugouApiClient);
        KugouPlaylists = new KugouPlaylistService(Accounts, KugouApiClient);
        KugouPlaylistCache = new KugouPlaylistCacheStore(Paths);
        Accounts.KugouCredentialChanged += OnKugouCredentialChangedForCache;

        MusicBroker = CreateMusicBroker(Accounts, NeteaseApiClient, KugouApiClient, null, StreamPolicy);
        ApplyMusicSources();

        CustomRadio = new CustomRadioStorage(Paths);
        RadioBrowser = new RadioBrowserClient();
        Podcasts = new PodcastStorage(Paths);
        PodcastRss = new PodcastRssService();
        PodcastOpml = new PodcastOpmlService();
        PlaylistParser = new PlaylistFileParser();

        // 设置读出来时就把调频音效与外部语音回退两个开关落到这两个服务上，所以它们要先于设置加载建好
        // 频谱的两个入口分别接音乐与人声两个播放器
        Spectrum = new PcmSpectrumSource();
        PlaybackEngine = new AndroidPlaybackEngine(
            appContext,
            SourceCredentials.OpenSubsonic.IsAllowedMediaUri,
            Spectrum.CreateInput());
        PlaybackEngine.BufferingChanged += OnPlaybackEngineBufferingChanged;
        TtsOutput = new AndroidTtsOutput(appContext, Spectrum.CreateInput());
        Audio = new AudioService(PlaybackEngine, TtsOutput, new AndroidRadioSoundFxService());
        ListeningProfile = new ListeningProfileService(Llm, Paths);
        _profileReady = LoadSettingsAndProfileAsync(settingsLoaded);
        Dj = new DJService(Llm, Tts, MusicBroker, ListeningProfile);
        // 提示词里只列这个平台能通过对话改的设置；要在 DJ 第一次上岗（组装提示词）之前定下
        Dj.SetSettingCatalogProvider(BuildDjSettingCatalog);
        // 被问起这几项设置现在的值时以这里为准：每次对话现取，改了就跟着变
        Dj.SetSettingsContextProvider(BuildDjSettingsSummary);
        // 自定义主播在后台读；启动时选中的是自定义主播的话，等它读完由存储初始化那一步重新上岗
        _charactersReady = LoadCustomCharactersAsync();
        ApplyCharacterProfile(SettingsStore.Current.CharacterId, SettingsStore.Current.TtsEnabled);
        Recommendation = new RecommendationService(Llm, MusicBroker, ListeningProfile);

        _playbackSessionStore = new PlaybackSessionStore(Paths.GetAppDataPath("playback-session.json"));
        BindPlaybackSession();
        Audio.SetUrlResolver(id => MusicBroker.GetPlayUrlAsync(id));
        Audio.SetTrackUrlResolver((track, ct) => ResolveTrackUrlForAudioAsync(track, requireAlternative: false, ct));
        Audio.SetFallbackTrackUrlResolver((track, ct) => ResolveTrackUrlForAudioAsync(track, requireAlternative: true, ct));

        SleepTimer = new SleepTimerService(Audio, uiScheduler: AndroidUiDispatcher.Instance.Scheduler);
        SceneMode = new SceneModeService(SleepTimer, uiScheduler: AndroidUiDispatcher.Instance.Scheduler);
        Preflight = new PlaybackPreflightService(Audio, MusicBroker, uiDispatcher: AndroidUiDispatcher.Instance);

        Orchestrator = new RadioOrchestrator(
            Audio,
            Dj,
            Recommendation,
            SleepTimer,
            SceneMode,
            ListeningProfile,
            AndroidUiDispatcher.Instance);
        Orchestrator.DjLineGenerated += line =>
        {
            LastDjLine = line;
            AppendLog($"DJ: {line}");
            NotifyUpdated();
        };
        // 新排出一份能播的节目单时响一声台呼。自动续播每首都会把同一份节目单再报一次，按引用认，只响一次
        RadioProgram? chimedProgram = null;
        Orchestrator.ProgramUpdated += program =>
        {
            if (program is null || ReferenceEquals(program, chimedProgram) || !program.Tracks.Any(track => track.IsPlayable))
                return;
            chimedProgram = program;
            Audio.PlayRadioSoundFx(RadioFxKind.StationChime);
        };
        Orchestrator.Start();

        _subscriptions.Add(Audio.TrackChanged.Subscribe(track =>
        {
            PlaybackSessionError = null;
            LastLiveMetadata = string.Empty;
            CurrentMediaInfo = null;
            CurrentLyrics = null;
            LyricsUpdated?.Invoke();
            PushDjStationContext();
            AppendLog(track is null ? "Track cleared" : $"Track: {track.Title} - {track.Artist}");
            if (track is not null && !track.IsLiveStream && !track.IsPodcastEpisode)
            {
                _ = LoadLyricsForTrackAsync(track);
                if (track.CoverArt is null)
                    _ = LoadCoverArtForTrackAsync(track);
            }
            CheckpointPlaybackSession();
            NotifyUpdated();
        }));
        _subscriptions.Add(Audio.StateChanged.Subscribe(state =>
        {
            if (state == PlaybackState.Playing)
            {
                PlaybackSessionError = null;
                OnLocalTrackStarted(Audio.CurrentTrack);
                PushDjStationContext();
            }
            CheckpointPlaybackSession();
            AppendLog($"State: {state}");
            NotifyUpdated();
        }));
        _subscriptions.Add(Audio.PositionChanged.Subscribe(pos =>
        {
            PositionUpdated?.Invoke();
            if (!_restoringPlaybackSession)
                TrackPodcastProgressIfApplicable(pos);
            CheckpointPlaybackPosition();
        }));
        _subscriptions.Add(Audio.TtsStateChanged.Subscribe(speaking =>
        {
            IsTtsSpeaking = speaking;
            AppendLog(speaking ? "TTS: speaking (music ducked)" : "TTS: finished");
            NotifyUpdated();
        }));
        _subscriptions.Add(Audio.LiveMetadataChanged.Subscribe(meta =>
        {
            LastLiveMetadata = meta ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(meta))
                AppendLog($"Live: {meta}");
            NotifyUpdated();
        }));
        _subscriptions.Add(Audio.TrackMediaInfo.Subscribe(info =>
        {
            CurrentMediaInfo = info;
            AppendLog($"Media: {info.Codec ?? "?"} {info.BitrateKbps?.ToString() ?? "?"}kbps");
            NotifyUpdated();
        }));

        _ = Task.Run(WritePlaybackSessionsAsync);
        _playbackSessionReady = LoadPlaybackSessionAsync();
        _storesReady = InitializeStoresAsync();
        _onlineFavoritesReady = LoadOnlineFavoritesAsync();
        _stationFavoritesReady = LoadStationFavoritesAsync();
        AppendLog("AndroidRadioHost ready (AIRadio.Core + Native Providers + Media3)");

        // 天气只给 DJ 当背景：启动与回到前台时刷新，切语言时地名要换成新语言；更新检查跟着同一节奏
        WindowResumed += () =>
        {
            ApplySystemDarkMode();
            _ = RefreshWeatherAsync();
            _ = CheckForUpdateAsync();
        };
        _ = RefreshWeatherAsync();
        _ = CheckForUpdateAsync();
    }

    public IReadOnlyList<string> GetEventLogSnapshot() => _eventLog.ToArray();

    private IReadOnlyList<Track> GetRecentlyPlayedSnapshot()
        => Recommendation.RecentlyPlayed?.ToList() ?? [];

    // 带出这么多字符的落盘日志：够排查最近的问题，又不至于让分享面板卡顿
    private const int MaxSharedLogChars = 64 * 1024;

    // 把最近的落盘日志交给系统分享面板。没有日志或没有界面可弹时返回 false
    public bool ShareDiagnosticsLog()
    {
        var text = AndroidDiagnostics.ReadRecentText(MaxSharedLogChars);
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return PlatformBridge.TryShareText(AppLanguage.T("TuanRadio 诊断日志", "TuanRadio diagnostics log"), text);
    }

    public void NotifyWindowResumed()
    {
        WindowResumed?.Invoke();
    }

    public string? TryReadClipboard() => PlatformBridge.TryReadClipboardText(_appContext);

    public bool TryCopyClipboard(string label, string text) => PlatformBridge.TryCopyClipboardText(_appContext, label, text);

    public static string GetLlmApiKeySlot(string presetId, string credentialDomain)
    {
        var p = string.IsNullOrWhiteSpace(presetId) ? LlmProviderCatalog.CustomId : presetId.Trim().ToLowerInvariant();
        var d = string.IsNullOrWhiteSpace(credentialDomain) ? "default" : credentialDomain.Trim().ToLowerInvariant();
        return $"android_llm_key_{p}_{d}";
    }

    public async Task<string?> LoadSavedLlmApiKeyAsync(string presetId, string credentialDomain)
        => await SecureStorage.GetApiKeyAsync(GetLlmApiKeySlot(presetId, credentialDomain)).ConfigureAwait(false);

    public async Task<FreeCloudVerifyResult> VerifyAndSaveFreeCloudKeyAsync(
        string rawApiKey,
        CancellationToken cancellationToken = default)
    {
        var key = (rawApiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key))
            return new FreeCloudVerifyResult(false, AppLanguage.T("请先粘贴智谱 API Key。", "Paste your Zhipu API key first."));

        var preset = LlmProviderCatalog.FindPreset(LlmProviderCatalog.FreeCloudPresetId)!;
        var endpoint = LlmProviderCatalog.FindEndpoint(preset, LlmProviderCatalog.FreeCloudEndpointId)!;
        var previous = Llm.CurrentConfig;

        var primaryConfig = new LLMConfig
        {
            Provider = endpoint.Protocol,
            ApiKey = key,
            BaseUrl = endpoint.BaseUrl,
            Model = LlmProviderCatalog.FreeCloudModelId
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(60));

        try
        {
            Llm.Configure(primaryConfig);
            await Llm.ChatRawAsync("Reply OK.", cts.Token).ConfigureAwait(false);
            await PersistFreeCloudConfigAsync(preset.Id, endpoint, key).ConfigureAwait(false);
            return new FreeCloudVerifyResult(true, AppLanguage.T(
                $"已验证并开启智谱免费模型（{LlmProviderCatalog.FreeCloudModelId}）。",
                $"Verified and enabled the free Zhipu model ({LlmProviderCatalog.FreeCloudModelId})."));
        }
        catch (LlmApiException ex) when (ex.Failure.IsPlatformOverload)
        {
            // 首选模型遇到智谱 1305 平台过载时自动切换备选免费模型验证，保存仍保持首选模型
            try
            {
                Llm.Configure(new LLMConfig
                {
                    Provider = endpoint.Protocol,
                    ApiKey = key,
                    BaseUrl = endpoint.BaseUrl,
                    Model = LlmProviderCatalog.FreeCloudFallbackModelId
                });
                await Llm.ChatRawAsync("Reply OK.", cts.Token).ConfigureAwait(false);
                Llm.Configure(primaryConfig);
                await PersistFreeCloudConfigAsync(preset.Id, endpoint, key).ConfigureAwait(false);
                return new FreeCloudVerifyResult(
                    true,
                    AppLanguage.T(
                        $"已通过备选模型（{LlmProviderCatalog.FreeCloudFallbackModelId}）验证并开启智谱免费模型。",
                        $"Verified with the fallback model ({LlmProviderCatalog.FreeCloudFallbackModelId}) and enabled the free Zhipu model."),
                    UsedFallbackModel: true);
            }
            catch (Exception fallbackEx)
            {
                Llm.Configure(previous);
                return new FreeCloudVerifyResult(false, FormatLlmError(fallbackEx));
            }
        }
        catch (Exception ex)
        {
            Llm.Configure(previous);
            return new FreeCloudVerifyResult(false, FormatLlmError(ex));
        }
    }

    public async Task<(bool Success, string Message)> ConfigureAndSaveLlmAsync(
        string presetId,
        string endpointId,
        string protocol,
        string baseUrl,
        string model,
        string? apiKey,
        bool testBeforeSave,
        CancellationToken cancellationToken = default)
    {
        var preset = LlmProviderCatalog.FindPreset(presetId);
        var endpoint = preset != null ? LlmProviderCatalog.FindEndpoint(preset, endpointId) : null;
        var domain = endpoint?.CredentialDomain ?? string.Empty;
        var trimmedKey = (apiKey ?? string.Empty).Trim();
        var trimmedUrl = (baseUrl ?? string.Empty).Trim();
        var trimmedModel = (model ?? string.Empty).Trim();
        var effectiveProtocol = string.IsNullOrWhiteSpace(protocol) ? "openai" : protocol.Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(trimmedUrl) || string.IsNullOrWhiteSpace(trimmedModel))
            return (false, AppLanguage.T("请填写完整的接口地址与模型名称。", "Enter both the endpoint URL and the model name."));
        if (effectiveProtocol != "local" && string.IsNullOrWhiteSpace(trimmedKey))
            return (false, AppLanguage.T("云端服务需要填写 API Key。", "Cloud services require an API key."));

        var previous = Llm.CurrentConfig;
        var nextConfig = new LLMConfig
        {
            Provider = effectiveProtocol,
            ApiKey = trimmedKey,
            BaseUrl = trimmedUrl,
            Model = trimmedModel
        };

        try
        {
            Llm.Configure(nextConfig);
            if (testBeforeSave)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(45));
                await Llm.ChatRawAsync("Reply OK.", cts.Token).ConfigureAwait(false);
            }

            var slot = GetLlmApiKeySlot(presetId, domain);
            if (!string.IsNullOrEmpty(trimmedKey))
                await SecureStorage.SaveApiKeyAsync(slot, trimmedKey).ConfigureAwait(false);
            else
                SecureStorage.DeleteApiKey(slot);

            var s = SettingsStore.Current;
            s.LlmPresetId = presetId;
            s.LlmEndpointId = endpointId;
            s.LlmProtocol = effectiveProtocol;
            s.LlmBaseUrl = trimmedUrl;
            s.LlmModel = trimmedModel;
            s.AiSetupPromptDismissed = false;
            await SettingsStore.SaveAsync(cancellationToken).ConfigureAwait(false);

            AppendLog($"LLM configured: {presetId}/{trimmedModel}");
            SettingsUpdated?.Invoke();
            NotifyUpdated();
            return (true, testBeforeSave
                ? AppLanguage.T($"连接测试通过并已保存（{trimmedModel}）。", $"Connection test passed and saved ({trimmedModel}).")
                : AppLanguage.T($"配置已保存（{trimmedModel}）。", $"Configuration saved ({trimmedModel})."));
        }
        catch (Exception ex)
        {
            Llm.Configure(previous);
            return (false, FormatLlmError(ex));
        }
    }

    public async Task SetLanguageModeAsync(string mode)
    {
        SettingsStore.Current.LanguageMode = LanguageModes.Normalize(mode);
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        await AndroidUiDispatcher.Instance.InvokeAsync(RefreshLanguage).ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    /// <summary>
    /// 按设置与系统语言重新定下界面语言。语言变化时 DJ 按新语言重新上岗
    /// （它的聊天记忆与串场记忆随之清空，与桌面端切语言一致；在播等环境快照保留）。
    /// </summary>
    internal void RefreshLanguage()
    {
        if (!ResolveUiLanguage())
            return;

        // DJ 已不记得旧语言的最后一句，界面上不该继续显示
        LastDjLine = string.Empty;
        ApplyCharacterProfile(SettingsStore.Current.CharacterId, SettingsStore.Current.TtsEnabled);
        _ = RefreshWeatherAsync();
    }

    private bool ResolveUiLanguage()
    {
        var language = LanguageModes.Resolve(SettingsStore.Current.LanguageMode, GetSystemLanguages());
        if (AppLanguage.Current == language)
            return false;

        AppLanguage.Apply(language);
        return true;
    }

    private IReadOnlyList<string> GetSystemLanguages()
    {
        var locales = _appContext.Resources?.Configuration?.Locales;
        if (locales is null)
            return Array.Empty<string>();

        var tags = new string[locales.Size()];
        for (var i = 0; i < tags.Length; i++)
            tags[i] = locales.Get(i)?.ToLanguageTag() ?? string.Empty;
        return tags;
    }

    public async Task SetTtsEnabledAsync(bool enabled)
    {
        SettingsStore.Current.TtsEnabled = enabled;
        Dj.SetTtsEnabled(enabled);
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    // 按系统现在的深浅色对一次：跟随系统时实际显示的深浅以系统为准。
    // 启动加载设置后、回到前台时、系统切换深浅色时各调用一次
    public void ApplySystemDarkMode()
        => SetSystemDarkMode(IsSystemDarkMode(_appContext.Resources?.Configuration));

    private static bool IsSystemDarkMode(Configuration? configuration)
        => configuration is null || (configuration.UiMode & UiMode.NightMask) == UiMode.NightYes;

    // 自定义电台添加前的连通性探测，用到时才建
    private IRadioStreamProbeService? _stationProbe;
    private IRadioStreamProbeService StationProbe => _stationProbe ??= new RadioStreamProbeService(_httpClient);

    // 让用户从文件选择器选一个文本文件（播放列表、OPML），返回读出的内容；取消时为 null
    public Task<string?> PickTextFileAsync(params string[] mimeTypes) => PlatformBridge.PickTextFileAsync(mimeTypes);

    // 文件选择器的结果，由界面的入口转过来
    public Task ReadPickedTextFileResultAsync(int requestCode, Result resultCode, Intent? data)
        => PlatformBridge.ReadPickedTextFileResultAsync(_appContext, requestCode, resultCode, data);

    // 让用户从文件选择器选一个文件（头像图片、角色卡），按字节读回；取消时为 null
    public Task<byte[]?> PickFileBytesAsync(int maxBytes, params string[] mimeTypes)
        => PlatformBridge.PickFileBytesAsync(mimeTypes, maxBytes);

    public Task ReadPickedFileBytesResultAsync(int requestCode, Result resultCode, Intent? data)
        => PlatformBridge.ReadPickedFileBytesResultAsync(_appContext, requestCode, resultCode, data);

    // 把自定义主播导出成角色卡，经系统分享面板送出去。返回 false 表示没送出去
    public bool ShareCharacterCard(string characterId)
    {
        try
        {
            var path = ExportCharacterCardFile(characterId);
            return PlatformBridge.TryShareFile(_appContext, AppLanguage.T("导出主播角色卡", "Export host card"), path, "application/zip");
        }
        catch (Exception ex)
        {
            AppendLog($"Export character card failed: {ex.GetType().Name}");
            return false;
        }
    }

    public void PlayCuratedStation(string name, string streamUrl)
    {
        PlayRadioStation(new RadioStation
        {
            StationUuid = $"curated:{name}",
            Name = name,
            StreamUrl = streamUrl,
            Tags = "HTTPS Live"
        });
    }

    public bool PlayRadioStation(RadioStation station, bool userConfigured = false)
    {
        if (string.IsNullOrWhiteSpace(station.StreamUrl))
            return false;

        var effectiveUrl = station.StreamUrl.Trim();
        Uri.TryCreate(effectiveUrl, UriKind.Absolute, out var uri);
        var decision = StreamPolicy.Evaluate(uri);
        if (!decision.IsAllowed || decision.EffectiveUri == null)
        {
            HasFailure = true;
            AppendLog($"Radio stream rejected (non-HTTPS): {station.Name}");
            NotifyUpdated();
            return false;
        }
        effectiveUrl = decision.EffectiveUri.AbsoluteUri;
        // 选台时的扫频，与桌面端一致；DJ 开口前的那一声由播放服务自己放
        Audio.PlayRadioSoundFx(RadioFxKind.TuningSweep);

        HasFailure = false;
        var track = new Track
        {
            Id = string.IsNullOrWhiteSpace(station.StationUuid) ? $"radio:{station.Name}" : $"radio-browser:{station.StationUuid}",
            SourceId = string.IsNullOrWhiteSpace(station.StationUuid) ? $"radio:{station.Name}" : $"radio-browser:{station.StationUuid}",
            Title = station.Name,
            // 自定义电台存下的标签是中文展示文案，歌手一栏按当前界面语言取词
            Artist = station.IsCustom
                ? AppLanguage.T("自定义电台", "Custom station")
                : string.IsNullOrWhiteSpace(station.Tags) ? "TuanRadio HTTPS Live" : station.Tags,
            FilePath = effectiveUrl,
            DeclaredCodec = string.IsNullOrWhiteSpace(station.Codec) ? null : station.Codec.ToUpperInvariant(),
            DeclaredBitrateKbps = station.Bitrate > 0 ? station.Bitrate : null,
            ProviderMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["is_live"] = "true",
                ["stream_url"] = effectiveUrl
            }
        };
        if (userConfigured && station.IsCustom)
            track.ProviderMetadata["custom_station"] = "true";
        Audio.PlayTrack(track);
        AppendLog($"Tune live: {station.Name}");
        NotifyUpdated();
        return true;
    }

    public bool PlayPodcastEpisode(PodcastEpisode episode)
    {
        if (string.IsNullOrWhiteSpace(episode.AudioUrl))
            return false;

        Uri.TryCreate(episode.AudioUrl.Trim(), UriKind.Absolute, out var uri);
        var decision = StreamPolicy.Evaluate(uri);
        if (!decision.IsAllowed || decision.EffectiveUri == null)
        {
            HasFailure = true;
            AppendLog($"Podcast stream rejected (non-HTTPS): {episode.Title}");
            NotifyUpdated();
            return false;
        }

        HasFailure = false;
        var track = episode.ToTrack();
        track.FilePath = decision.EffectiveUri.AbsoluteUri;
        // 断点位置已随 episode.ToTrack() 写入 ProviderMetadata["resume_ms"]，
        // 由 AudioService 经 PlaybackMediaRequest.ResumePositionMs 在 ExoPlayer Prepare 前精准跳转，避免异步竞态。
        Audio.PlayTrack(track);
        AppendLog($"Play podcast: {episode.Title}");
        NotifyUpdated();
        return true;
    }

    public async Task StartAiRadioStationAsync(CancellationToken cancellationToken = default)
    {
        if (IsProcessing)
            return;

        HasFailure = false;
        IsProcessing = true;
        NotifyUpdated();
        AppendLog("Starting AI Radio station...");
        try
        {
            var ok = await Orchestrator.StartStationAsync(cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                AppendLog("No recommended track returned; falling back to verified HTTPS Jazz");
                var fallback = VerifiedHttpsStations[0];
                PlayCuratedStation(fallback.Name, fallback.StreamUrl);
            }
        }
        catch (Exception ex)
        {
            HasFailure = true;
            AppendLog($"Start station failed: {ex.GetType().Name}");
        }
        finally
        {
            IsProcessing = false;
            NotifyUpdated();
        }
    }

    public async Task<IReadOnlyList<OnlineTrack>> SearchOpenCatalogAsync(
        string query, CancellationToken cancellationToken = default, int limit = 15, string? providerId = null)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<OnlineTrack>();

        IsSearching = true;
        HasFailure = false;
        NotifyUpdated();
        try
        {
            AppendLog(string.IsNullOrWhiteSpace(providerId) ? $"Search: {query}" : $"Search [{providerId}]: {query}");
            await SourceCredentials.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            var results = await MusicBroker
                .SearchAcrossProvidersAsync(query.Trim(), limit, providerId, cancellationToken)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            AppendLog($"Search hits: {results.Count}");
            return results;
        }
        catch (Exception ex)
        {
            HasFailure = true;
            AppendLog($"Search failed: {ex.GetType().Name}");
            return Array.Empty<OnlineTrack>();
        }
        finally
        {
            IsSearching = false;
            NotifyUpdated();
        }
    }

    internal async Task<TrackSelectionResult> PlayOnlineTrackAsync(
        OnlineTrack onlineTrack, CancellationToken cancellationToken = default)
        => (await ResolveAndPlayOnlineTrackAsync(onlineTrack, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>
    /// 从歌单、收藏或本地曲库点播其中一首时，解析当前曲目立即起播，并把整份列表载入播放队列，
    /// 其余曲目保持懒解析，切到它们时由播放服务的地址解析器按需拉取直链。
    /// </summary>
    internal async Task<TrackSelectionResult> PlayOnlineTrackListAsync(
        IReadOnlyList<OnlineTrack> onlineTracks,
        int startIndex,
        string? contextName = null,
        CancellationToken cancellationToken = default)
    {
        if (onlineTracks is null || onlineTracks.Count == 0)
            return TrackSelectionResult.Unavailable;
        startIndex = Math.Clamp(startIndex, 0, onlineTracks.Count - 1);
        if (onlineTracks.Count == 1)
            return await PlayOnlineTrackAsync(onlineTracks[0], cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
            return TrackSelectionResult.Superseded;

        long? version = null;
        await AndroidUiDispatcher.Instance.InvokeAsync(() =>
        {
            version = _trackSelectionVersion = Audio.BeginTrackSelection();
            IsProcessing = true;
            HasFailure = false;
            NotifyUpdated();
        }).ConfigureAwait(false);
        if (version is not { } activeVersion)
            return TrackSelectionResult.Superseded;

        var selectedOnline = onlineTracks[startIndex];
        Track? resolvedTrack = null;
        Exception? error = null;
        try
        {
            resolvedTrack = await ResolveOnlineTrackToTrackAsync(selectedOnline, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var result = TrackSelectionResult.Superseded;
        await AndroidUiDispatcher.Instance.InvokeAsync(() =>
        {
            if (activeVersion != _trackSelectionVersion)
                return;

            IsProcessing = false;
            if (!cancellationToken.IsCancellationRequested && Audio.IsCurrentTrackSelection(activeVersion))
            {
                if (resolvedTrack is null)
                {
                    if (!Audio.IsPlaying)
                        HasFailure = true;
                    AppendLog(error is null
                        ? $"Resolve URL failed: {selectedOnline.Title}"
                        : $"Play online error: {error.GetType().Name}");
                    result = TrackSelectionResult.Unavailable;
                }
                else
                {
                    StartOnlineTrackListContext(onlineTracks, startIndex, resolvedTrack, contextName);
                    AppendLog($"Play list: {resolvedTrack.Title} ({onlineTracks.Count} tracks)");
                    result = TrackSelectionResult.Submitted;
                }
            }
            NotifyUpdated();
        }).ConfigureAwait(false);
        return result;
    }

    private async Task<(TrackSelectionResult Result, AudioService.QueueAppendGuard? QueueGuard)> ResolveAndPlayOnlineTrackAsync(
        OnlineTrack onlineTrack, CancellationToken cancellationToken, long? reservedSelection = null)
    {
        if (cancellationToken.IsCancellationRequested)
            return (TrackSelectionResult.Superseded, null);

        long? version = null;
        await AndroidUiDispatcher.Instance.InvokeAsync(() =>
        {
            if (reservedSelection is { } existingVersion && !Audio.IsCurrentTrackSelection(existingVersion))
                return;

            version = _trackSelectionVersion = reservedSelection ?? Audio.BeginTrackSelection();
            IsProcessing = true;
            HasFailure = false;
            NotifyUpdated();
        }).ConfigureAwait(false);
        if (version is not { } activeVersion)
            return (TrackSelectionResult.Superseded, null);

        Track? track = null;
        Exception? error = null;
        try
        {
            track = await ResolveOnlineTrackToTrackAsync(onlineTrack, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var result = TrackSelectionResult.Superseded;
        AudioService.QueueAppendGuard? queueGuard = null;
        await AndroidUiDispatcher.Instance.InvokeAsync(() =>
        {
            if (activeVersion != _trackSelectionVersion)
                return;

            IsProcessing = false;
            if (!cancellationToken.IsCancellationRequested && Audio.IsCurrentTrackSelection(activeVersion))
            {
                if (track is null)
                {
                    // 若当前仍有其他曲目/播客在正常播放，发现页横幅已提示本次点播失败，不把电台舞台误置为 ERROR。
                    if (!Audio.IsPlaying)
                        HasFailure = true;
                    AppendLog(error is null
                        ? $"Resolve URL failed: {onlineTrack.Title}"
                        : $"Play online error: {error.GetType().Name}");
                    result = TrackSelectionResult.Unavailable;
                }
                else if ((queueGuard = Audio.TryPlayTrackSelection(track, activeVersion)).HasValue)
                {
                    AppendLog($"Play online: {track.Title}");
                    result = TrackSelectionResult.Submitted;
                }
            }
            NotifyUpdated();
        }).ConfigureAwait(false);
        return (result, queueGuard);
    }

    public async Task<bool> EnqueueOnlineTrackAsync(OnlineTrack onlineTrack, CancellationToken cancellationToken = default)
    {
        try
        {
            var track = await ResolveOnlineTrackToTrackAsync(onlineTrack, cancellationToken).ConfigureAwait(false);
            if (track == null)
                return false;

            Audio.AddToQueue(track);
            ReportOnlineTrackQueued(track);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ReportOnlineTrackQueued(Track track)
    {
        CheckpointPlaybackSession();
        AppendLog($"Queued: {track.Title}");
        NotifyUpdated();
    }

    // 插播：解析后紧贴当前曲之后播放，先于队列里其余的待播歌曲
    public async Task<bool> PlayOnlineTrackNextAsync(OnlineTrack onlineTrack, CancellationToken cancellationToken = default)
    {
        try
        {
            var track = await ResolveOnlineTrackToTrackAsync(onlineTrack, cancellationToken).ConfigureAwait(false);
            if (track == null)
                return false;

            Audio.PlayNextInQueue(track);
            ReportOnlineTrackQueued(track);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<Track?> ResolveOnlineTrackToTrackAsync(OnlineTrack onlineTrack, CancellationToken cancellationToken)
    {
        var resolved = await MusicBroker.ResolveTrackAsync(onlineTrack, forceRefresh: false, cancellationToken).ConfigureAwait(false);
        if (resolved == null || string.IsNullOrWhiteSpace(resolved.Url))
            return null;

        var resolvedId = resolved.Track.ToSourceId();
        return new Track
        {
            Id = resolvedId,
            SourceId = resolvedId,
            Title = onlineTrack.Title,
            Artist = onlineTrack.Artist,
            Album = onlineTrack.Album,
            Duration = TimeSpan.FromMilliseconds(Math.Max(0, onlineTrack.DurationMs)),
            FilePath = resolved.Url,
            ResolvedAtUtc = resolved.FellBack ? null : DateTimeOffset.UtcNow,
            PlaybackHeaders = resolved.Headers,
            ProviderMetadata = resolved.ProviderMetadata is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(resolved.ProviderMetadata, StringComparer.OrdinalIgnoreCase),
            DeclaredCodec = resolved.Codec,
            DeclaredBitrateKbps = resolved.BitrateKbps,
            IsPreviewStream = resolved.IsPreview
        };
    }

    // 对话里可改的设置包括音量、循环模式、睡眠定时、DJ 播报开关和随机播放，取值与桌面端共用一套解析。
    // DJ 提了要改设置却没全部落实时返回一句提示；没提、或全部落实时返回 null。
    private async Task<string?> ApplyDjSettingChangesAsync(DjChatReply reply, string? userText = null)
    {
        var appliedVolumeFromPref = false;
        var failedNonVolumeCount = 0;
        var failedVolumeCount = 0;
        if (reply.SettingBlockSeen)
        {
            foreach (var change in reply.SettingChanges)
            {
                var isVolume = DjSettingValues.NormalizeKey(change.Key) == "volume";
                var applied = await TryApplyDjSettingChangeAsync(change).ConfigureAwait(false);
                if (applied)
                {
                    if (isVolume)
                        appliedVolumeFromPref = true;
                }
                else if (isVolume)
                {
                    failedVolumeCount++;
                }
                else
                {
                    failedNonVolumeCount++;
                }
            }
        }

        // 轻量模型常口头答应「已调好音量」却漏发 set_pref（或发了非标准值）：DJ 回复里声称调过了，才从听众原话补执行系统媒体音量调整。
        // 没声称的不补——听众聊歌时的「声音大一点」「声音小一点」不是指令
        var appliedVolumeFromFallback = false;
        if (!appliedVolumeFromPref)
        {
            var currentPct = GetSystemMediaVolumePercent();
            if (DjSettingValues.ShouldInferVolumeFallback(reply.DisplayText, userText, currentPct, out var inferredPct))
                appliedVolumeFromFallback = TrySetSystemMediaVolumePercent(currentPct, inferredPct);
        }

        if (!reply.SettingBlockSeen)
        {
            if (appliedVolumeFromFallback)
                NotifyUpdated();
            return null;
        }

        var allApplied = reply.SettingChanges.Count > 0
            && failedNonVolumeCount == 0
            && (failedVolumeCount == 0 || appliedVolumeFromFallback);

        // 电台页的定时按钮靠状态刷新换文案
        NotifyUpdated();
        return allApplied ? null : AppLanguage.T(
            "有些设置没法通过对话修改，请在界面上手动调整。",
            "Some settings can't be changed from chat. Please change them on screen yourself.");
    }

    // 落实一项设置变更。支持音量（联动系统媒体音量）、循环模式、睡眠定时、DJ 播报开关与随机播放
    private async Task<bool> TryApplyDjSettingChangeAsync(DjSettingChangeRequest change)
    {
        try
        {
            switch (DjSettingValues.NormalizeKey(change.Key))
            {
                case "volume":
                {
                    var currentPct = GetSystemMediaVolumePercent();
                    if (!DjSettingValues.TryParseVolumeTarget(change.RawValue, currentPct, out var targetPct))
                        return false;
                    return TrySetSystemMediaVolumePercent(currentPct, targetPct);
                }
                case "repeat_mode" when DjSettingValues.TryParseRepeatMode(change.RawValue, out var repeatMode):
                    SetPlaybackRepeatMode(repeatMode);
                    return true;
                case "sleep_timer" when DjSettingValues.TryParseSleepTimer(change.RawValue, out var timer):
                    if (timer.Mode == SleepTimerMode.EndOfTrack)
                        return SleepTimer.TryStartEndOfTrackTimer();

                    if (timer.Mode == SleepTimerMode.Duration)
                        SleepTimer.StartDurationTimer(TimeSpan.FromMinutes(timer.Minutes));
                    else
                        SleepTimer.CancelTimer();
                    return true;
                case "tts_enabled" when DjSettingValues.TryParseBool(change.RawValue, out var ttsEnabled):
                    if (ttsEnabled != Dj.TtsEnabled)
                        await SetTtsEnabledAsync(ttsEnabled).ConfigureAwait(false);
                    return true;
                case "is_shuffled" when DjSettingValues.TryParseBool(change.RawValue, out var shuffled):
                    SetPlaybackShuffle(shuffled);
                    return true;
                default:
                    return false;
            }
        }
        catch (Exception ex)
        {
            // 设置落实失败只算这一项没成，不能把 DJ 的回复也变成「回复失败」
            AppendLog($"DJ setting failed: {ex.GetType().Name}");
            return false;
        }
    }

    private int GetSystemMediaVolumePercent()
    {
        try
        {
            if (_appContext.GetSystemService(Context.AudioService) is not global::Android.Media.AudioManager am)
                return 50;
            var max = am.GetStreamMaxVolume(global::Android.Media.Stream.Music);
            if (max <= 0)
                return 50;
            var cur = am.GetStreamVolume(global::Android.Media.Stream.Music);
            return Math.Clamp((int)Math.Round(cur * 100.0 / max), 0, 100);
        }
        catch
        {
            return 50;
        }
    }

    private bool TrySetSystemMediaVolumePercent(int currentPct, int targetPct)
    {
        try
        {
            if (_appContext.GetSystemService(Context.AudioService) is not global::Android.Media.AudioManager am)
                return false;
            if (am.IsVolumeFixed)
                return false;
            var max = am.GetStreamMaxVolume(global::Android.Media.Stream.Music);
            if (max <= 0)
                return false;
            var cur = am.GetStreamVolume(global::Android.Media.Stream.Music);
            var nextIndex = DjSettingValues.ComputeTargetStreamIndex(cur, max, currentPct, targetPct);
            am.SetStreamVolume(
                global::Android.Media.Stream.Music,
                nextIndex,
                global::Android.Media.VolumeNotificationFlags.ShowUi);
            AppendLog($"Volume: {cur}/{max} -> {nextIndex}/{max} (target {targetPct}%)");
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"Volume change failed: {ex.GetType().Name}");
            return false;
        }
    }

    // 提示词“设置规则”里列给模型的条目：只列这个平台真能通过对话改的设置
    private static string BuildDjSettingCatalog()
        => """
- Only these keys are supported: volume (0-100|"+15"|"-15"|"up"|"down"|"mute"|"max"), repeat_mode ("radio"|"list"|"single"|"none"), sleep_timer (1-180 minutes|"end_of_track"|"off"), tts_enabled (bool), is_shuffled (bool).
- Every other setting (themes, host, language and so on) cannot be changed from chat on this platform: NEVER emit set_pref for it; politely direct the listener to change it on screen.
""";

    // DJ 的播放指令落到现成的播控能力上。speech 是这句回复的朗读，取推荐前要等它说完。
    private async Task ExecuteDjCommandAsync(
        DjPlaybackCommand command, Task speech, long selectionVersion, string userText,
        IReadOnlyList<OnlineTrack>? verifiedHits = null)
    {
        try
        {
            switch (command.Action)
            {
                case DjPlaybackAction.Play:
                case DjPlaybackAction.PlaySet:
                    await PlaySearchedTracksAsync(command, selectionVersion, userText, verifiedHits).ConfigureAwait(false);
                    break;
                case DjPlaybackAction.Next:
                    Next();
                    break;
                case DjPlaybackAction.Pause:
                    Pause();
                    break;
                case DjPlaybackAction.Resume:
                    await PlayAsync().ConfigureAwait(false);
                    break;
                case DjPlaybackAction.RecommendMore:
                    await PlayFreshRecommendationAsync(speech, selectionVersion).ConfigureAwait(false);
                    break;
                case DjPlaybackAction.ChangeMood:
                    ApplyRequestedMood(command.Query!);
                    break;
            }
        }
        catch (Exception ex)
        {
            AppendLog($"DJ command failed: {ex.GetType().Name}");
        }
    }

    // 提示词里的「当前设置」：音量、循环模式、定时、播报、随机与默认编排首数
    private string BuildDjSettingsSummary()
        => $"volume={GetSystemMediaVolumePercent()}%, repeat_mode={Audio.RepeatMode}, " +
           DjSettingValues.DescribeCurrentValues(
               SleepTimer.IsActive ? SleepTimer.Mode : SleepTimerMode.Disabled,
               SleepTimer.RemainingTime,
               Dj.TtsEnabled,
               Audio.IsShuffled,
               DjChatReplyParser.DefaultPlaySetSize);

    // 更新检查的一句话结果，电台页的横幅与设置页共用
    public string UpdateStatusText
    {
        get
        {
            if (PendingUpdate?.LatestVersion is { } version)
            {
                return AppLanguage.T(
                    $"发现新版本 {version}，可前往下载页安装。",
                    $"Version {version} is available. Open the download page to install.");
            }

            return Volatile.Read(ref _updateCheckState) switch
            {
                1 => AppLanguage.T("已是最新版本。", "You're up to date."),
                2 => AppLanguage.T("暂时查不到新版本，请检查网络后重试。", "Couldn't check for updates. Check the network and try again."),
                _ => AppLanguage.T("正在检查更新…", "Checking for updates…")
            };
        }
    }

    // 应用内检查更新：侧载包没有商店可更新，查到新版本只在电台页亮一条横幅，点开去发布页自己装。
    // 查不了（断网、被限流）不算故障。启动时查一次，回到前台时间隔六小时再查，手动检查不看间隔。
    // 返回的话给设置页的状态行用。
    private static readonly long UpdateCheckIntervalMs = (long)TimeSpan.FromHours(6).TotalMilliseconds;

    public async Task<string> CheckForUpdateAsync(bool force = false)
    {
        // 已经有一次在查：手动检查等它出结果，后台的这次直接沿用上回的
        if (!await _updateGate.WaitAsync(force ? -1 : 0).ConfigureAwait(false))
            return UpdateStatusText;
        try
        {
            var last = Volatile.Read(ref _lastUpdateCheckMs);
            if (force || last == 0 || Environment.TickCount64 - last >= UpdateCheckIntervalMs)
            {
                Volatile.Write(ref _lastUpdateCheckMs, Environment.TickCount64);
                if (force)
                {
                    // 手动检查：状态行先回到「正在检查」，查完再换成结果
                    Volatile.Write(ref _updateCheckState, 0);
                    NotifyUpdated();
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var info = await AndroidUpdateCheck.CheckAsync(_httpClient, AppVersion, timeout.Token).ConfigureAwait(false);
                Volatile.Write(ref _updateCheckState, info.Checked ? 1 : 2);
                PendingUpdate = info.LatestVersion is null ? null : info;
                AppendLog(info.LatestVersion is not null
                    ? $"Update available: {info.LatestVersion}"
                    : info.Checked ? "Update check: up to date" : "Update check: unavailable");
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _updateCheckState, 2);
            AppendLog($"Update check failed: {ex.GetType().Name}");
        }
        finally
        {
            _updateGate.Release();
        }

        NotifyUpdated();
        return UpdateStatusText;
    }

    public void OpenUpdatePage()
        => ExternalLauncher.TryOpenUrl(PendingUpdate?.ReleasePageUrl ?? AndroidUpdateCheck.ReleasesPageUrl);

    // 关掉这个版本的更新横幅，之后出了更新的版本还会再亮。
    // 与检查串行：免得刚关掉，正在路上的那次检查又把它亮回来。
    public async Task DismissUpdateNoticeAsync()
    {
        await _updateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (PendingUpdate?.LatestVersion is { } version)
            {
                SettingsStore.Current.DismissedUpdateVersion = version;
                await SettingsStore.SaveAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _updateGate.Release();
        }

        NotifyUpdated();
    }

    // 按关键词搜歌并播起来：逐首关键词各取一个结果，不够首数时用兜底关键词（歌手或主题）回填。
    // 第一首解析出来就开播，其余解析一首入队一首，听众不用等整组搜完。
    private async Task PlaySearchedTracksAsync(DjPlaybackCommand command, long selectionVersion, string userText,
        IReadOnlyList<OnlineTrack>? verifiedHits)
    {
        var isSet = command.Action == DjPlaybackAction.PlaySet;
        IReadOnlyList<string> itemQueries = isSet ? command.Queries : [command.Query!];
        var count = isSet ? command.Count : 1;
        var fallback = isSet ? DjSetArtistMatcher.ResolveFallback(command.Query, command.FallbackKind, userText) : null;
        var placed = new List<OnlineTrack>();
        var superseded = false;
        AudioService.QueueAppendGuard? queueGuard = null;

        bool IsCurrent() => queueGuard is { } guard
            ? Audio.IsCurrentQueueAppend(guard)
            : Audio.IsCurrentTrackSelection(selectionVersion);

        // 把这一首播上或入队。返回 false 表示这首没被采纳，或者听众已经另选了别的
        async Task<bool> PlaceAsync(OnlineTrack hit)
        {
            if (!IsCurrent())
            {
                superseded = true;
                return false;
            }

            if (queueGuard is { } guard)
            {
                Track? track;
                try
                {
                    track = await ResolveOnlineTrackToTrackAsync(hit, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    return false;
                }
                if (track is null)
                    return false;

                // 取流完成后由播放服务同时检查首曲和队列归属，并提交追加。
                queueGuard = Audio.TryAppendToQueue(track, guard);
                if (queueGuard is null)
                {
                    superseded = true;
                    return false;
                }

                ReportOnlineTrackQueued(track);
            }
            else
            {
                var (result, submittedGuard) = await ResolveAndPlayOnlineTrackAsync(
                    hit, CancellationToken.None, selectionVersion).ConfigureAwait(false);
                if (result != TrackSelectionResult.Submitted)
                {
                    superseded = result == TrackSelectionResult.Superseded;
                    return false;
                }
                queueGuard = submittedGuard;
            }

            placed.Add(hit);
            return true;
        }

        // 同一条关键词说了几遍（「周杰伦和林俊杰的歌」轮着排）只搜一次
        var searched = new Dictionary<string, List<OnlineTrack>>();
        foreach (var rawQuery in itemQueries)
        {
            if (superseded || placed.Count >= count || !IsCurrent())
                break;

            var details = command.ItemDetails?.GetValueOrDefault(rawQuery);
            var item = isSet ? DjSetArtistMatcher.ResolveItem(rawQuery, details) : null;
            var query = item?.Query ?? rawQuery;
            if (string.IsNullOrWhiteSpace(query))
                continue;

            IReadOnlyList<OnlineTrack> clean;
            if (verifiedHits is not null)
                clean = verifiedHits;
            else if (searched.TryGetValue(query, out var found))
                clean = found;
            else
            {
                var fresh = (await SearchOpenCatalogAsync(query, CancellationToken.None, limit: 3).ConfigureAwait(false))
                    .Where(hit => !CandidateRanker.IsUnwantedVersion(hit, query)).ToList();
                searched[query] = fresh;
                clean = fresh;
            }

            var candidates = item is not null
                ? DjSetArtistMatcher.SelectItemCandidates(rawQuery, item, fallback?.ArtistHint, clean, details)
                : clean;
            foreach (var hit in candidates)
            {
                if (IsDuplicateTrack(hit, placed))
                    continue;
                // 一条关键词只取一个结果；这首解析不出来就换下一个结果
                if (await PlaceAsync(hit).ConfigureAwait(false) || superseded)
                    break;
            }
        }

        if (!superseded && placed.Count < count && fallback is not null &&
            !string.IsNullOrWhiteSpace(fallback.Query) && IsCurrent())
        {
            var hits = await SearchOpenCatalogAsync(fallback.Query).ConfigureAwait(false);
            var clean = hits.Where(hit => !CandidateRanker.IsUnwantedVersion(hit, fallback.Query)).ToList();
            var candidates = DjSetArtistMatcher.OrderFallbackCandidates(fallback, clean);
            foreach (var hit in candidates)
            {
                if (superseded || placed.Count >= count)
                    break;
                if (IsDuplicateTrack(hit, placed))
                    continue;
                await PlaceAsync(hit).ConfigureAwait(false);
            }
        }

        if (placed.Count == 0 && !superseded && Audio.IsCurrentTrackSelection(selectionVersion))
        {
            AddChatMessage(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = AppLanguage.T("没找到这首歌，换个关键词试试？", "Couldn't find that track; try another keyword?"),
                Timestamp = DateTime.Now
            });
        }
    }

    // 同一首歌在不同音源下编号不同，再按歌名加歌手认一次
    private static bool IsDuplicateTrack(OnlineTrack hit, IReadOnlyList<OnlineTrack> placed)
        => placed.Any(track =>
            track.Id == hit.Id ||
            (string.Equals(track.Title.Trim(), hit.Title.Trim(), StringComparison.OrdinalIgnoreCase) &&
             string.Equals(track.Artist.Trim(), hit.Artist.Trim(), StringComparison.OrdinalIgnoreCase)));

    // 推荐一首新歌。编排器取下一首推荐时会先停掉正在播的语音，所以等这句回复说完再取。
    private async Task PlayFreshRecommendationAsync(Task speech, long selectionVersion)
    {
        try
        {
            await speech.ConfigureAwait(false);
        }
        catch
        {
            // 朗读失败不影响取推荐
        }

        if (!Audio.IsCurrentTrackSelection(selectionVersion))
            return;

        var recommended = await Orchestrator.GetNextTrackAsync(CancellationToken.None).ConfigureAwait(false);
        if (recommended is null)
        {
            if (!Audio.IsCurrentTrackSelection(selectionVersion))
                return;

            AddChatMessage(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = AppLanguage.T(
                    "暂时没找到新的可播放推荐。你可以给我一个风格或歌手关键词，我继续帮你找。",
                    "No new playable recommendations right now. Give me a genre or artist keyword and I'll keep looking."),
                Timestamp = DateTime.Now
            });
            return;
        }

        var submitted = false;
        await AndroidUiDispatcher.Instance.InvokeAsync(() =>
            submitted = Audio.TryPlayOneShot(recommended, selectionVersion)).ConfigureAwait(false);
        if (!submitted)
            return;

        AddChatMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            Content = AppLanguage.T(
                $"给你推荐《{recommended.Title}》 - {recommended.DisplayArtist}。",
                $"Here's a pick for you: \"{recommended.Title}\" - {recommended.DisplayArtist}."),
            Timestamp = DateTime.Now
        });
    }

    private void ApplyRequestedMood(string mood)
    {
        Recommendation.SetMoodBias(mood);
        AddChatMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            Content = AppLanguage.T(
                $"我会把接下来的推荐调成 {mood} 一点。",
                $"I'll tune the next picks toward {mood}."),
            Timestamp = DateTime.Now
        });
    }

    private const int LyricCacheCapacity = 128;
    private const int CoverCacheCapacity = 48;

    private void OnPlaybackEngineBufferingChanged(bool buffering)
    {
        _engineBuffering = buffering;
        NotifyUpdated();
    }

    public bool IsTrackFavorite(Track? track)
    {
        if (!DjFeedbackRules.IsSong(track))
            return false;
        var id = ResolveFavoriteId(track);
        if (string.IsNullOrWhiteSpace(id))
            return false;
        return id.StartsWith("local:", StringComparison.OrdinalIgnoreCase)
            ? IsLocalFavorite(id)
            : IsOnlineFavorite(id);
    }

    /// <summary>
    /// 统一电台页红心与「我的收藏」：线上/本地曲目切换收藏并落盘，收藏成功时顺带向 DJ 画像上报喜欢信号。
    /// </summary>
    public async Task<bool> ToggleTrackFavoriteAsync(Track track)
    {
        if (!DjFeedbackRules.IsSong(track))
            return false;
        var id = ResolveFavoriteId(track);
        if (string.IsNullOrWhiteSpace(id))
            return false;

        bool saved;
        if (id.StartsWith("local:", StringComparison.OrdinalIgnoreCase))
        {
            ToggleLocalFavorite(id);
            saved = IsLocalFavorite(id);
            NotifyUpdated();
        }
        else
        {
            var colon = id.IndexOf(':');
            var source = colon > 0 ? id[..colon] : string.Empty;
            var online = new OnlineTrack
            {
                Id = id,
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                DurationMs = (long)Math.Max(0, track.Duration.TotalMilliseconds),
                Source = source,
                ProviderMetadata = new Dictionary<string, string>(track.ProviderMetadata, StringComparer.OrdinalIgnoreCase)
            };
            saved = await ToggleOnlineFavoriteAsync(online).ConfigureAwait(false);
        }

        if (saved)
            SendTrackFeedback(MusicFeedbackAction.Like);
        return saved;
    }

    private static string ResolveFavoriteId(Track track)
        => !string.IsNullOrWhiteSpace(track.SourceId) ? track.SourceId.Trim() : track.Id.Trim();

    private async Task LoadCoverArtForTrackAsync(Track track)
    {
        if (track.IsLiveStream || track.IsPodcastEpisode || track.CoverArt is not null)
            return;
        if (track.SourceId?.StartsWith("local:", StringComparison.OrdinalIgnoreCase) == true)
            return;

        var cacheKey = !string.IsNullOrWhiteSpace(track.SourceId)
            ? track.SourceId
            : !string.IsNullOrWhiteSpace(track.Title)
                ? $"{track.Title}|{track.Artist}"
                : string.Empty;
        if (string.IsNullOrWhiteSpace(cacheKey))
            return;

        if (_coverCache.TryGetValue(cacheKey, out var cached))
        {
            if (ReferenceEquals(Audio.CurrentTrack, track))
            {
                await AndroidUiDispatcher.Instance.InvokeAsync(() =>
                {
                    if (ReferenceEquals(Audio.CurrentTrack, track) && track.CoverArt is null)
                    {
                        track.CoverArt = cached;
                        NotifyUpdated();
                    }
                }).ConfigureAwait(false);
            }
            return;
        }

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var prev = Interlocked.Exchange(ref _coverCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        try
        {
            var bytes = await AndroidCoverArtClient.FetchAsync(
                _httpClient,
                track,
                neteaseEnabled: MusicBroker.IsProviderEnabled("netease"),
                cts.Token).ConfigureAwait(false);

            if (bytes is not { Length: > 0 })
                return;

            // 没拉到的不进缓存：下次换到这首歌还试
            if (_coverCache.Count >= CoverCacheCapacity)
                _coverCache.Clear();
            _coverCache[cacheKey] = bytes;

            if (ReferenceEquals(Audio.CurrentTrack, track))
            {
                await AndroidUiDispatcher.Instance.InvokeAsync(() =>
                {
                    if (ReferenceEquals(Audio.CurrentTrack, track) && track.CoverArt is null)
                    {
                        track.CoverArt = bytes;
                        NotifyUpdated();
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            global::Android.Util.Log.Debug("TuanRadioAndroid", $"Cover art fetch skipped: {ex.GetType().Name}");
        }
    }

    private async Task LoadLyricsForTrackAsync(Track track)
    {
        if (track.IsLiveStream || track.IsPodcastEpisode)
            return;

        var cacheKey = !string.IsNullOrWhiteSpace(track.SourceId)
            ? track.SourceId
            : !string.IsNullOrWhiteSpace(track.Title)
                ? $"{track.Title}|{track.Artist}"
                : string.Empty;
        if (string.IsNullOrWhiteSpace(cacheKey))
            return;

        if (_lyricCache.TryGetValue(cacheKey, out var cached))
        {
            if (ReferenceEquals(Audio.CurrentTrack, track))
            {
                CurrentLyrics = cached;
                LyricsUpdated?.Invoke();
            }
            return;
        }

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var prev = Interlocked.Exchange(ref _lyricCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        try
        {
            var result = await AndroidLyricsClient.FetchAsync(
                _httpClient,
                track,
                neteaseEnabled: MusicBroker.IsProviderEnabled("netease"),
                kugouEnabled: MusicBroker.IsProviderEnabled("kugou"),
                cts.Token).ConfigureAwait(false);

            if (result is not null)
            {
                if (_lyricCache.Count >= LyricCacheCapacity)
                    _lyricCache.Clear();
                _lyricCache[cacheKey] = result;
                if (ReferenceEquals(Audio.CurrentTrack, track))
                {
                    CurrentLyrics = result;
                    LyricsUpdated?.Invoke();
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            global::Android.Util.Log.Debug("TuanRadioAndroid", $"Lyrics fetch skipped: {ex.GetType().Name}");
        }
    }

    private void TrackPodcastProgressIfApplicable(TimeSpan position)
    {
        var track = Audio.CurrentTrack;
        if (track is null || !track.IsPodcastEpisode)
            return;
        if (!track.ProviderMetadata.TryGetValue("episode_key", out var key) || string.IsNullOrWhiteSpace(key))
            return;
        var posMs = (long)Math.Max(0, position.TotalMilliseconds);
        var durMs = (long)Math.Max(0, Audio.Duration.TotalMilliseconds);
        if (posMs > 3000)
        {
            var nowMs = Environment.TickCount64;
            var prevMs = Volatile.Read(ref _lastPodcastProgressTickMs);
            if (nowMs - prevMs < 5000)
                return;
            Volatile.Write(ref _lastPodcastProgressTickMs, nowMs);

            var isCompleted = durMs > 0 && posMs >= durMs - 15_000;
            _ = Podcasts.UpdateEpisodeProgressAsync(key, posMs, durMs, isCompleted);
        }
    }

    private async Task PersistFreeCloudConfigAsync(string presetId, LlmEndpointSpec endpoint, string key)
    {
        var slot = GetLlmApiKeySlot(presetId, endpoint.CredentialDomain);
        await SecureStorage.SaveApiKeyAsync(slot, key).ConfigureAwait(false);

        var s = SettingsStore.Current;
        s.LlmPresetId = presetId;
        s.LlmEndpointId = endpoint.Id;
        s.LlmProtocol = endpoint.Protocol;
        s.LlmBaseUrl = endpoint.BaseUrl;
        s.LlmModel = LlmProviderCatalog.FreeCloudModelId;
        s.AiSetupPromptDismissed = false;
        await SettingsStore.SaveAsync().ConfigureAwait(false);

        AppendLog($"Free cloud AI enabled ({LlmProviderCatalog.FreeCloudModelId})");
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    private async Task<TrackUrlResolution?> ResolveTrackUrlForAudioAsync(
        Track track,
        bool requireAlternative,
        CancellationToken cancellationToken)
    {
        BeginPlaybackResolve();
        try
        {
            if (track.IsLiveStream)
                return requireAlternative ? null : await ResolveStationForPlaybackAsync(track, cancellationToken).ConfigureAwait(false);
            if (track.IsPodcastEpisode)
                return requireAlternative ? null : await ResolvePodcastForPlaybackAsync(track, cancellationToken).ConfigureAwait(false);
            if (requireAlternative && track.SourceId?.StartsWith("local:", StringComparison.OrdinalIgnoreCase) == true)
                return null;

            var online = new OnlineTrack
            {
                Id = string.IsNullOrWhiteSpace(track.SourceId) ? track.Id : track.SourceId,
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                DurationMs = (long)Math.Max(0, track.Duration.TotalMilliseconds),
                ProviderMetadata = track.ProviderMetadata
            };

            ResolveTrackResult? resolved;
            if (requireAlternative)
            {
                resolved = await MusicBroker.ResolveAlternativeTrackAsync(online, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var outcome = await MusicBroker.ResolveTrackDetailedAsync(online, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                resolved = outcome.Track;
                _lastPlaybackResolveFailure = outcome.Failure;
                if (resolved is null || string.IsNullOrWhiteSpace(resolved.Url))
                    AppendLog($"Resolve failed ({online.Id}): {outcome.Failure}");
            }

            if (resolved == null || string.IsNullOrWhiteSpace(resolved.Url))
                return null;

            return new TrackUrlResolution(
                resolved.Url,
                resolved.Track.ToSourceId(),
                resolved.ProviderMetadata,
                resolved.Codec,
                resolved.BitrateKbps,
                resolved.IsPreview,
                resolved.Headers);
        }
        finally
        {
            EndPlaybackResolve();
        }
    }

    private static KugouDeviceProfile ToKugouDeviceProfile(KugouDeviceIdentity identity)
        => KugouDeviceProfile.FromRawGuid(
            identity.DeviceGuid,
            identity.DeviceDev,
            mac: null,
            webGl: identity.DeviceWebGl);

    private static string FormatLlmError(Exception ex)
    {
        if (ex is not LlmApiException apiEx)
            return ex.Message;

        // 底层较早生成的中文文案按当前界面语言重建，避免泄漏到英文界面
        var failure = ApiFailureLocalization.ForCurrentLanguage(apiEx.Failure);
        return AppLanguage.Current == "en"
            ? $"{failure.Title}: {failure.Detail}"
            : $"{failure.Title}：{failure.Detail}";
    }

    private async Task InitializeStoresAsync()
    {
        try
        {
            await _profileReady.ConfigureAwait(false);
            await SourceCredentials.Ready.ConfigureAwait(false);
            var settings = SettingsStore.Current;
            // 兜底：启动时的同步预读失败而这里加载成功时，切到手动指定的语言
            RefreshLanguage();
            // 自定义主播读完再让 DJ 上岗：启动时选中的可能正是自定义的那位
            await _charactersReady.ConfigureAwait(false);
            ApplyCharacterProfile(settings.CharacterId, settings.TtsEnabled);
            // 播客倍速记着上次的档位；只对播客单集生效
            Audio.SetPlaybackRate(settings.PodcastPlaybackRate);

            var preset = LlmProviderCatalog.FindPreset(settings.LlmPresetId);
            var endpoint = preset != null ? LlmProviderCatalog.FindEndpoint(preset, settings.LlmEndpointId) : null;
            var savedKey = await LoadSavedLlmApiKeyAsync(settings.LlmPresetId, endpoint?.CredentialDomain ?? string.Empty).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(savedKey) || settings.LlmProtocol == "local")
            {
                Llm.Configure(new LLMConfig
                {
                    Provider = settings.LlmProtocol,
                    ApiKey = savedKey ?? string.Empty,
                    BaseUrl = settings.LlmBaseUrl,
                    Model = settings.LlmModel
                });
            }

            await Accounts.LoadAsync().ConfigureAwait(false);
            // 若酷狗已登录，启动后在后台刷新登录态与 auth 授权（与桌面端口径一致，避免跨天 auth 过期）
            if (!string.IsNullOrEmpty(Accounts.KugouCookie))
                _ = WarmupKugouSessionAsync(Accounts.KugouCookie);
            await LocalLibrary.LoadAsync().ConfigureAwait(false);
            MigrateLocalTrackPreferences();
            await ResumeLocalFolderImportAsync().ConfigureAwait(false);
            SettingsUpdated?.Invoke();
            NotifyUpdated();
        }
        catch (Exception ex)
        {
            AppendLog($"Store init warning: {ex.GetType().Name}");
        }
    }

    private string? _lastCachedKugouUserId;

    private void OnKugouCredentialChangedForCache(object? sender, EventArgs e)
    {
        var currentUserId = KugouAccountUserId;
        if (string.IsNullOrWhiteSpace(currentUserId) ||
            (!string.IsNullOrWhiteSpace(_lastCachedKugouUserId) &&
             !string.Equals(_lastCachedKugouUserId, currentUserId, StringComparison.Ordinal)))
        {
            _lastCachedKugouUserId = currentUserId;
            _ = KugouPlaylistCache.ClearAsync();
        }
        else if (!string.IsNullOrWhiteSpace(currentUserId))
        {
            _lastCachedKugouUserId = currentUserId;
        }
    }

    public async Task<(IReadOnlyList<KugouPlaylistInfo> Playlists, bool FromCache)> GetKugouPlaylistsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var userId = KugouAccountUserId;
        if (!string.IsNullOrWhiteSpace(userId))
            _lastCachedKugouUserId = userId;

        if (!forceRefresh && !string.IsNullOrWhiteSpace(userId))
        {
            var cached = await KugouPlaylistCache.LoadPlaylistsAsync(userId, cancellationToken).ConfigureAwait(false);
            if (cached is { Count: > 0 })
                return (cached, true);
        }

        var playlists = await KugouPlaylists.GetUserPlaylistsAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            try
            {
                await KugouPlaylistCache.SavePlaylistsAsync(
                    userId, playlists, clearTrackCache: forceRefresh, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to persist Kugou playlist list cache");
            }
        }

        return (playlists, false);
    }

    public async Task<(IReadOnlyList<OnlineTrack> Tracks, bool FromCache)> GetKugouPlaylistTracksAsync(
        string playlistId,
        int expectedTrackCount,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var userId = KugouAccountUserId;
        if (!forceRefresh && !string.IsNullOrWhiteSpace(userId))
        {
            var cached = await KugouPlaylistCache.LoadPlaylistTracksAsync(userId, playlistId, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
                return (cached, true);
        }

        var tracks = await KugouPlaylists.GetPlaylistTracksAsync(playlistId, expectedTrackCount, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            try
            {
                await KugouPlaylistCache.SavePlaylistTracksAsync(
                    userId, playlistId, tracks, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to persist Kugou playlist tracks cache");
            }
        }

        return (tracks, false);
    }

    private async Task WarmupKugouSessionAsync(string baselineCookie)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var refreshed = await KugouAccount.RefreshCredentialAsync(
                baselineCookie,
                forceDeviceRegistration: false,
                forceSessionRefresh: true,
                cts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(refreshed) &&
                !string.Equals(refreshed, baselineCookie, StringComparison.Ordinal) &&
                string.Equals(Accounts.KugouCookie, baselineCookie, StringComparison.Ordinal))
            {
                await Accounts.SetKugouCookieAsync(refreshed).ConfigureAwait(false);
                AppendLog("Kugou session refreshed in background");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Kugou warmup skipped: {ex.GetType().Name}");
        }
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _eventLog.Enqueue(line);
        while (_eventLog.Count > 40)
            _eventLog.TryDequeue(out _);
        global::Android.Util.Log.Info("TuanRadioAndroid", line);
        // 运行日志同时落盘：内存里只留 40 行，进程一退就没了
        Log.Information("{EventLog}", message);
    }

    private void NotifyUpdated() => StateUpdated?.Invoke();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        PlaybackEngine.BufferingChanged -= OnPlaybackEngineBufferingChanged;
        _playbackSessionChanges.Writer.TryComplete();
        UnbindPlaybackSession();
        try { _lyricCts?.Cancel(); _lyricCts?.Dispose(); } catch { }
        try { _coverCts?.Cancel(); _coverCts?.Dispose(); } catch { }
        _subscriptions.Dispose();
        Orchestrator.Dispose();
        Preflight.Dispose();
        SceneMode.Dispose();
        SleepTimer.Dispose();
        Audio.Dispose();
        (Tts as IDisposable)?.Dispose();
        PodcastRss.Dispose();
        Podcasts.Dispose();
        RadioBrowser.Dispose();
        CustomRadio.Dispose();
        Accounts.KugouCredentialChanged -= OnKugouCredentialChangedForCache;
        KugouPlaylistCache.Dispose();
        ListeningProfile.Dispose();
        _llmHttpClient.Dispose();
        _httpClient.Dispose();
        // 各服务收尾时的日志也要落盘，所以放在最后
        Log.CloseAndFlush();

        lock (SingletonGate)
        {
            if (ReferenceEquals(_instance, this))
                _instance = null;
        }
    }

}
