using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Text.Json;
using System.Text.RegularExpressions;
using Android.Content;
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
    private readonly CompositeDisposable _subscriptions = new();
    private readonly ConcurrentQueue<string> _eventLog = new();
    private readonly ConcurrentDictionary<string, LyricResult?> _lyricCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ChatMessage> _chatMessages = new();
    private readonly object _chatGate = new();
    private readonly HttpClient _httpClient;
    private readonly HttpClient _llmHttpClient;
    private IVoiceRecorderSession? _activeRecorder;
    private CancellationTokenSource? _lyricCts;
    private readonly SemaphoreSlim _weatherGate = new(1, 1);
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private long _lastUpdateCheckMs;
    private int _updateCheckState; // 0 = 还没查过，1 = 查成了，2 = 没查成
    private long _lastPodcastProgressTickMs;
    private long _trackSelectionVersion;
    private readonly Task _profileReady;
    private int _chatBusy;
    private int _disposed;

    public AndroidAppPaths Paths { get; }
    public AndroidSecureStorage SecureStorage { get; }
    public AndroidExternalLauncher ExternalLauncher { get; }
    public AndroidSettingsStore SettingsStore { get; }
    public AndroidPlatformBridge PlatformBridge { get; } = new();
    public AndroidVoiceRecorder VoiceRecorder { get; } = new();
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
    public KugouVerificationService KugouVerification { get; }
    public MusicSourceBroker MusicBroker { get; }
    public CustomRadioStorage CustomRadio { get; }
    public RadioBrowserClient RadioBrowser { get; }
    public PodcastStorage Podcasts { get; }
    public PodcastRssService PodcastRss { get; }
    public ListeningProfileService ListeningProfile { get; }
    public DJService Dj { get; }
    public RecommendationService Recommendation { get; }
    public SleepTimerService SleepTimer { get; }
    public SceneModeService SceneMode { get; }
    public PlaybackPreflightService Preflight { get; }
    public RadioOrchestrator Orchestrator { get; }

    public string LastDjLine { get; private set; } = string.Empty;
    public string LastLiveMetadata { get; private set; } = string.Empty;
    public LyricResult? CurrentLyrics { get; private set; }
    public bool IsSearching { get; private set; }
    public bool IsProcessing { get; private set; }
    public bool IsChatBusy => Volatile.Read(ref _chatBusy) != 0;
    public bool IsRecordingVoice => _activeRecorder != null;
    public bool IsTtsSpeaking { get; private set; }
    public bool HasFailure { get; private set; }
    public bool IsAiConfigured => Llm.IsConfigured();

    // 没配大模型时各处共用的指引：对话、点歌兜底和歌曲故事说的是同一句话
    private static string AiNotConfiguredHint => AppLanguage.T(
        "尚未配置 AI 大模型。请前往「设置」一键免费领取智谱 GLM，或填写你自己的 API Key。",
        "No AI model is configured yet. Go to Settings to claim a free Zhipu GLM key in one tap, or enter your own API key.");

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
    public event Action? ChatUpdated;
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
        var openSubsonic = new OpenSubsonicProvider(storage: SecureStorage);
        Audius = new AudiusProvider(storage: SecureStorage);
        var jamendo = new JamendoProvider(storage: SecureStorage);
        var soundCloud = new SoundCloudProvider(storage: SecureStorage);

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
        KugouVerification = new KugouVerificationService(_httpClient, ExternalLauncher);

        MusicBroker = MusicSourceBroker.CreateNative(
            Accounts,
            NeteaseApiClient,
            KugouApiClient,
            KugouVerification,
            preferredProviders: new IMusicProvider[] { LocalLibrary, openSubsonic },
            supplementalProviders: new IMusicProvider[] { Audius, jamendo, soundCloud },
            streamPolicy: StreamPolicy);
        ApplyMusicSources();

        CustomRadio = new CustomRadioStorage(Paths);
        RadioBrowser = new RadioBrowserClient();
        Podcasts = new PodcastStorage(Paths);
        PodcastRss = new PodcastRssService();

        ListeningProfile = new ListeningProfileService(Llm, Paths)
        {
            ChatLearningEnabled = SettingsStore.Current.ChatLearningEnabled
        };
        _profileReady = LoadSettingsAndProfileAsync(settingsLoaded);
        Dj = new DJService(Llm, Tts, MusicBroker, ListeningProfile);
        // 提示词里只列这个平台能通过对话改的设置；要在 DJ 第一次上岗（组装提示词）之前定下
        Dj.SetSettingCatalogProvider(BuildDjSettingCatalog);
        // 被问起这几项设置现在的值时以这里为准：每次对话现取，改了就跟着变
        Dj.SetSettingsContextProvider(BuildDjSettingsSummary);
        ApplyCharacterProfile(SettingsStore.Current.CharacterId, SettingsStore.Current.TtsEnabled);
        Recommendation = new RecommendationService(Llm, MusicBroker, ListeningProfile);

        PlaybackEngine = new AndroidPlaybackEngine(appContext);
        TtsOutput = new AndroidTtsOutput(appContext);
        Audio = new AudioService(PlaybackEngine, TtsOutput);
        Audio.IsMusicProviderEnabled = MusicBroker.IsProviderEnabled;
        _playbackSessionStore = new PlaybackSessionStore(Paths.GetAppDataPath("playback-session.json"));
        Audio.RestoredPlaybackUnavailable += OnRestoredPlaybackUnavailable;
        // 队列被核心改动时也保存：曲终耗尽后的清空既不换曲也不变状态，只看曲目与状态变化会漏存
        Audio.PlaybackQueueChanged += CheckpointPlaybackSession;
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
        Orchestrator.Start();

        _subscriptions.Add(Audio.TrackChanged.Subscribe(track =>
        {
            PlaybackSessionError = null;
            LastLiveMetadata = string.Empty;
            CurrentLyrics = null;
            LyricsUpdated?.Invoke();
            AppendLog(track is null ? "Track cleared" : $"Track: {track.Title} - {track.Artist}");
            if (!_restoringPlaybackSession && track is not null && !track.IsLiveStream && !track.IsPodcastEpisode)
                _ = LoadLyricsForTrackAsync(track);
            CheckpointPlaybackSession();
            NotifyUpdated();
        }));
        _subscriptions.Add(Audio.StateChanged.Subscribe(state =>
        {
            if (state == PlaybackState.Playing)
            {
                PlaybackSessionError = null;
                OnLocalTrackStarted(Audio.CurrentTrack);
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
            AppendLog($"Media: {info.Codec ?? "?"} {info.BitrateKbps?.ToString() ?? "?"}kbps");
            NotifyUpdated();
        }));

        _ = Task.Run(WritePlaybackSessionsAsync);
        _playbackSessionReady = LoadPlaybackSessionAsync();
        _storesReady = InitializeStoresAsync();
        AppendLog("AndroidRadioHost ready (AIRadio.Core + Native Providers + Media3)");

        // 天气只给 DJ 当背景：启动与回到前台时刷新，切语言时地名要换成新语言；更新检查跟着同一节奏
        WindowResumed += () =>
        {
            _ = RefreshWeatherAsync();
            _ = CheckForUpdateAsync();
        };
        _ = RefreshWeatherAsync();
        _ = CheckForUpdateAsync();
    }

    public IReadOnlyList<string> GetEventLogSnapshot() => _eventLog.ToArray();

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

    public IReadOnlyList<ChatMessage> GetChatMessagesSnapshot()
    {
        lock (_chatGate)
            return _chatMessages.ToArray();
    }

    public void NotifyWindowResumed() => WindowResumed?.Invoke();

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

    public async Task SelectCharacterAsync(string characterId)
    {
        var profile = CharacterProfile.Presets.FirstOrDefault(p =>
            string.Equals(p.Id, characterId, StringComparison.OrdinalIgnoreCase)) ?? CharacterProfile.Presets[0];
        SettingsStore.Current.CharacterId = profile.Id;
        ApplyCharacterProfile(profile.Id, SettingsStore.Current.TtsEnabled);
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        AppendLog($"DJ character: {profile.DisplayName}");
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    public async Task SetTtsEnabledAsync(bool enabled)
    {
        SettingsStore.Current.TtsEnabled = enabled;
        Dj.SetTtsEnabled(enabled);
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    public async Task UpdateAppearanceAsync(
        bool? isDark = null,
        string? accentPalette = null,
        string? spectrumStyle = null,
        bool? starfieldEnabled = null,
        int? visualTier = null,
        bool? dismissAiBanner = null)
    {
        var s = SettingsStore.Current;
        if (isDark.HasValue) s.IsDarkTheme = isDark.Value;
        if (!string.IsNullOrWhiteSpace(accentPalette)) s.AccentPalette = accentPalette;
        if (!string.IsNullOrWhiteSpace(spectrumStyle)) s.SpectrumStyle = spectrumStyle;
        if (starfieldEnabled.HasValue) s.StarfieldEnabled = starfieldEnabled.Value;
        if (visualTier.HasValue) s.VisualPerformanceTier = Math.Clamp(visualTier.Value, 0, 3);
        if (dismissAiBanner.HasValue) s.AiSetupPromptDismissed = dismissAiBanner.Value;

        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    public async Task<string> SendChatAsync(string userText, CancellationToken cancellationToken = default)
    {
        var trimmed = (userText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || Interlocked.CompareExchange(ref _chatBusy, 1, 0) != 0)
            return string.Empty;

        try
        {
            var selectionVersion = Audio.TrackSelectionVersion;
            AddChatMessage(new ChatMessage
            {
                Role = MessageRole.User,
                Content = trimmed,
                Timestamp = DateTime.Now
            });
            NotifyUpdated();

            if (ListeningProfile.ChatLearningEnabled)
            {
                await _profileReady.WaitAsync(cancellationToken).ConfigureAwait(false);
                ListeningProfile.RecordListenerChat(trimmed);
                _ = RefreshChatImpressionAsync();
            }

            if (!IsAiConfigured)
            {
                if (await TryRunLocalCommandAsync(trimmed, selectionVersion, cancellationToken).ConfigureAwait(false))
                    return string.Empty;

                var hint = AiNotConfiguredHint;
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    AuthorName = Dj.DjName,
                    AuthorId = Dj.DjId,
                    Content = hint,
                    Timestamp = DateTime.Now
                });
                return hint;
            }

            var rawReply = await Dj.GenerateChatResponseAsync(trimmed, cancellationToken).ConfigureAwait(false);
            if (Dj.LastChatFailure is not null)
            {
                // 调用失败也按本地规则接一手：明确的点歌照样执行，不把失败提示当成 DJ 的回复
                if (await TryRunLocalCommandAsync(trimmed, selectionVersion, cancellationToken).ConfigureAwait(false))
                    return string.Empty;
            }

            var reply = ReadDjReply(rawReply);

            // 先落实对话里要改的设置，再决定这句回复读不读：「别说话了」当轮就静默
            var settingNotice = await ApplyDjSettingChangesAsync(reply).ConfigureAwait(false);

            // 只含控制块的回复没有可显示的话（例如只回了一条暂停指令）
            var speech = Task.CompletedTask;
            if (!string.IsNullOrWhiteSpace(reply.DisplayText))
            {
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    AuthorName = Dj.DjName,
                    AuthorId = Dj.DjId,
                    Content = reply.DisplayText,
                    Timestamp = DateTime.Now
                });

                LastDjLine = reply.DisplayText;
                if (Dj.TtsEnabled)
                    speech = Orchestrator.SpeakDjTextAsync(reply.DisplayText, CancellationToken.None);
            }

            // 没改成、或这个版本改不了的设置，DJ 多半已经在上面说了「调好了」，得讲清楚实际没生效
            if (settingNotice is not null)
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.System,
                    Content = settingNotice,
                    Timestamp = DateTime.Now
                });

            // DJ 答应了放歌却漏发指令时，从听众原话补出来。调用失败时 DJ 说的是「再说一遍」，不补
            var command = reply.Command;
            if (Dj.LastChatFailure is null)
            {
                var patch = DjChatIntentRules.PatchOmittedCommand(
                    trimmed, reply.DisplayText, command, reply.HasSettingChanges);
                if (patch is not null)
                    command = patch.Command;
            }

            if (command is not null && !cancellationToken.IsCancellationRequested)
            {
                if (command.Action is DjPlaybackAction.Play or DjPlaybackAction.PlaySet or DjPlaybackAction.RecommendMore)
                {
                    // 整条点播只登记一次。在放行下一轮聊天前完成登记，保留模型回复期间的手动选曲。
                    var version = await ReservePlaybackSelectionAsync(selectionVersion, cancellationToken).ConfigureAwait(false);
                    if (version is null)
                        return reply.DisplayText;

                    selectionVersion = version.Value;
                }

                _ = Task.Run(() => ExecuteDjCommandAsync(command, speech, selectionVersion, trimmed), cancellationToken);
            }

            return reply.DisplayText;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return string.Empty;
        }
        catch (Exception ex)
        {
            var detail = FormatLlmError(ex);
            var err = AppLanguage.T($"回复失败：{detail}", $"Reply failed: {detail}");
            AddChatMessage(new ChatMessage
            {
                Role = MessageRole.System,
                Content = err,
                Timestamp = DateTime.Now
            });
            return err;
        }
        finally
        {
            Volatile.Write(ref _chatBusy, 0);
            NotifyUpdated();
        }
    }

    public async Task<(bool Started, string Message)> StartVoiceRecordingAsync(
        Func<VoiceCaptureResult, Task> onCaptured, CancellationToken cancellationToken)
    {
        if (VoiceTranscriptionSettings is null)
            return (false, AppLanguage.T("请先在设置中启用语音转写，也可以继续使用文字输入。",
                "Enable voice transcription in Settings first, or keep typing."));
        var granted = await PlatformBridge.EnsureRecordAudioPermissionAsync(_appContext)
            .WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!granted)
            return (false, AppLanguage.T("未获得麦克风权限，无法按住说话。", "Microphone permission was denied, so hold-to-talk is unavailable."));
        if (_activeRecorder != null)
            return (false, AppLanguage.T("上一段录音正在结束，请重新按住说话。", "The previous recording is still finishing. Press and hold again."));

        try
        {
            var wavPath = Paths.GetCachePath($"voice-{Guid.NewGuid():N}.wav");
            Audio.SetVoiceCaptureActive(true);
            _activeRecorder = VoiceRecorder.StartRecording(wavPath, result => AndroidUiDispatcher.Instance.Post(
                () => _ = CompleteVoiceRecordingAsync(result, onCaptured)));
            NotifyUpdated();
            return (true, AppLanguage.T("正在聆听，松手后转写…", "Listening… release to transcribe…"));
        }
        catch (Exception ex)
        {
            _activeRecorder = null;
            Audio.SetVoiceCaptureActive(false);
            return (false, AppLanguage.T($"录音启动失败：{ex.Message}", $"Couldn't start recording: {ex.Message}"));
        }
    }

    public int GetCurrentVoicePeakAmplitude() => _activeRecorder?.PeakAmplitude ?? 0;

    public void StopVoiceRecording()
    {
        var session = _activeRecorder;
        if (session == null)
            return;
        try
        {
            session.StopRecording();
        }
        catch
        {
            Audio.SetVoiceCaptureActive(false);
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
        Audio.PlayTrack(track);
        if (episode.HasResumePosition)
            Audio.Seek(TimeSpan.FromMilliseconds(episode.ResumePositionMs));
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
        string query, CancellationToken cancellationToken = default, int limit = 15)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<OnlineTrack>();

        IsSearching = true;
        HasFailure = false;
        NotifyUpdated();
        try
        {
            AppendLog($"Search: {query}");
            var results = await MusicBroker.SearchAsync(query.Trim(), limit).WaitAsync(cancellationToken).ConfigureAwait(false);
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

    public async Task SpeakTestNarrationAsync(CancellationToken cancellationToken = default)
    {
        var line = AppLanguage.T(
            $"这里是团子电台，我是 {Dj.DjName}，接下来继续为你播放好音乐。",
            $"This is TuanRadio FM. I'm {Dj.DjName}, and there's more great music coming your way.");
        LastDjLine = line;
        AppendLog("Requesting Edge TTS narration...");
        NotifyUpdated();
        await Orchestrator.SpeakDjTextAsync(line, cancellationToken).ConfigureAwait(false);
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

    // 取出气泡文本、播放指令和要改的设置。情绪标签、控制块和旧格式指令都不进气泡。
    private DjChatReply ReadDjReply(string rawReply)
    {
        if (string.IsNullOrWhiteSpace(rawReply))
            return new DjChatReply(string.Empty, null, Array.Empty<DjSettingChangeRequest>());

        var parsed = DjChatReplyParser.Parse(rawReply);

        // 旧格式 [PLAY: …] / [QUEUE: …]：提示词没教过，只为兼容保留，按单首点歌处理
        var command = parsed.Command;
        var legacy = PlayDirectiveRegex().Match(rawReply);
        if (command is null && legacy.Success && !string.IsNullOrWhiteSpace(legacy.Groups[1].Value))
        {
            command = new DjPlaybackCommand(
                DjPlaybackAction.Play, legacy.Groups[1].Value.Trim(), Array.Empty<string>(), 0);
        }

        // 只含指令的回复没有可显示的话：不回退到原文，否则指令会原样露进气泡
        return parsed with
        {
            DisplayText = AnyDirectiveRegex().Replace(parsed.DisplayText, string.Empty).Trim(),
            Command = command
        };
    }

    // 对话里能改的设置只有睡眠定时、DJ 说话开关和随机播放，取值的写法与桌面端共用一套。
    // DJ 提了要改设置却没全部落实时返回一句提示；没提、或全部落实时返回 null。
    private async Task<string?> ApplyDjSettingChangesAsync(DjChatReply reply)
    {
        if (!reply.SettingBlockSeen)
            return null;

        // 认不出要改什么也算没落实：DJ 多半已经在回复里说了「调好了」
        var allApplied = reply.SettingChanges.Count > 0;
        foreach (var change in reply.SettingChanges)
        {
            if (!await TryApplyDjSettingChangeAsync(change).ConfigureAwait(false))
                allApplied = false;
        }

        // 电台页的定时按钮靠状态刷新换文案
        NotifyUpdated();
        return allApplied ? null : AppLanguage.T(
            "有些设置没法通过对话修改，请在界面上手动调整。",
            "Some settings can't be changed from chat. Please change them on screen yourself.");
    }

    // 落实一项设置变更。这个版本改不了的、取值认不出的、落实途中出错的，都返回 false
    private async Task<bool> TryApplyDjSettingChangeAsync(DjSettingChangeRequest change)
    {
        try
        {
            switch (DjSettingValues.NormalizeKey(change.Key))
            {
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

    // 提示词“设置规则”里列给模型的条目：只列这个平台真能通过对话改的设置
    private static string BuildDjSettingCatalog()
        => """
- Only these keys are supported: sleep_timer (1-180 minutes|"end_of_track"|"off"), tts_enabled (bool), is_shuffled (bool).
- Every other setting (volume, repeat mode, themes, host, language and so on) cannot be changed from chat on this platform: NEVER emit set_pref for it; politely direct the listener to change it on screen.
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

    // 提示词里的「当前设置」：这三项现在的值与默认编排首数，写法与清单里教给模型的一致
    private string BuildDjSettingsSummary()
        => DjSettingValues.DescribeCurrentValues(
            SleepTimer.IsActive ? SleepTimer.Mode : SleepTimerMode.Disabled,
            SleepTimer.RemainingTime,
            Dj.TtsEnabled,
            Audio.IsShuffled,
            DjChatReplyParser.DefaultPlaySetSize);

    // 天气只给 DJ 当背景（开台、串场和聊天里能聊到）：按网络位置取，拿不到就不聊，也不提示。
    // 启动、回到前台和切换语言都会调用；同一时间只刷一次，服务里另有 30 分钟缓存。
    public async Task RefreshWeatherAsync(CancellationToken cancellationToken = default)
    {
        if (!await _weatherGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return;
        try
        {
            CurrentWeather = await Weather.GetWeatherAsync(null, null, null, cancellationToken).ConfigureAwait(false);
            Dj.UpdateWeatherSnapshot(CurrentWeather);
            AppendLog(CurrentWeather is null
                ? "Weather: unavailable"
                : $"Weather: {CurrentWeather.Kind} {CurrentWeather.TemperatureC:0}C {CurrentWeather.LocationName}");
        }
        finally
        {
            _weatherGate.Release();
        }
    }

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

    // 整条点播只登记一次选曲：在放行下一轮聊天前完成登记，保留这期间的手动选曲。
    // 期间用户已经另选过就登记不上（返回 null），这条指令不执行。
    private async Task<long?> ReservePlaybackSelectionAsync(long expectedVersion, CancellationToken cancellationToken)
    {
        await _playbackSessionReady.ConfigureAwait(false);
        long? reserved = null;
        await AndroidUiDispatcher.Instance.InvokeAsync(() =>
        {
            if (!cancellationToken.IsCancellationRequested)
                reserved = Audio.TryBeginTrackSelection(expectedVersion);
        }).ConfigureAwait(false);
        return reserved;
    }

    // 没有可用的大模型（没配置，或调用失败）时按本地规则点歌。规则在核心库、与桌面端共用：
    // 求推荐、编排一组、点歌依次认，认不出就不点。认出时回一句并交给后台执行，返回 true。
    private async Task<bool> TryRunLocalCommandAsync(string text, long selectionVersion, CancellationToken cancellationToken)
    {
        var command = DjChatIntentRules.BuildLocalPlaybackCommand(text, DjChatReplyParser.DefaultPlaySetSize);
        if (command is null)
            return false;

        // 裸歌名是弱命中：搜不到对得上的歌就不算点歌，免得闲聊里提到的名字把歌切了
        IReadOnlyList<OnlineTrack>? verifiedHits = null;
        if (command.RequiresConfidentMatch)
        {
            List<OnlineTrack> hits;
            try
            {
                hits = await MusicBroker.SearchAsync(command.Query!, 3, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return false;
            }

            verifiedHits = DjChatIntentRules.SelectConfidentCandidates(command.Query!, hits);
            if (verifiedHits.Count == 0)
                return false;
        }

        // 预检期间若听众另选了歌，放弃本次点播，不再说出已经失效的承诺。
        var version = await ReservePlaybackSelectionAsync(selectionVersion, cancellationToken).ConfigureAwait(false);
        if (version is not { } reserved)
            return true;

        var line = DescribeLocalCommand(command);
        AddChatMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorName = Dj.DjName,
            AuthorId = Dj.DjId,
            Content = line,
            Timestamp = DateTime.Now
        });
        LastDjLine = line;
        var speech = Dj.TtsEnabled ? Orchestrator.SpeakDjTextAsync(line, CancellationToken.None) : Task.CompletedTask;
        _ = Task.Run(() => ExecuteDjCommandAsync(command, speech, reserved, text, verifiedHits), cancellationToken);
        return true;
    }

    // 本地规则认出指令后 DJ 回的那一句，措辞与桌面端的本地兜底一致
    private static string DescribeLocalCommand(DjPlaybackCommand command)
    {
        var label = DjChatIntentRules.NormalizeSongQuery(command.Title ?? command.Query);
        return command.Action switch
        {
            DjPlaybackAction.RecommendMore => AppLanguage.T("好，换一首你没听过的。", "Sure, something you haven't heard."),
            DjPlaybackAction.PlaySet when command.FallbackKind == DjSetFallbackKind.Artist && command.Count <= 1
                => AppLanguage.T($"好，我来找{label}的歌。", $"OK, finding songs by {label}."),
            DjPlaybackAction.PlaySet when command.FallbackKind == DjSetFallbackKind.Artist
                => AppLanguage.T(
                    $"好，我来给你编排一组{label}的歌（{command.Count} 首）。",
                    $"OK, queuing a {command.Count}-song set by {label}."),
            DjPlaybackAction.PlaySet => AppLanguage.T(
                $"好，我来给你编排一组「{label}」（{command.Count} 首）。",
                $"OK, queuing a {command.Count}-track set for “{label}”."),
            _ => AppLanguage.T($"好，我来找《{label}》。", $"OK, let me find “{label}”."),
        };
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

        foreach (var rawQuery in itemQueries)
        {
            if (superseded || placed.Count >= count || !IsCurrent())
                break;

            var details = command.ItemDetails?.GetValueOrDefault(rawQuery);
            var item = isSet ? DjSetArtistMatcher.ResolveItem(rawQuery, details) : null;
            var query = item?.Query ?? rawQuery;
            if (string.IsNullOrWhiteSpace(query))
                continue;

            var clean = verifiedHits ?? (await SearchOpenCatalogAsync(query, CancellationToken.None, limit: 3)
                .ConfigureAwait(false)).Where(hit => !CandidateRanker.IsUnwantedVersion(hit, query)).ToList();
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

    private async Task LoadLyricsForTrackAsync(Track track)
    {
        var sourceId = track.SourceId ?? string.Empty;
        if (!sourceId.StartsWith("netease:", StringComparison.OrdinalIgnoreCase) || !MusicBroker.IsProviderEnabled("netease"))
            return;

        if (_lyricCache.TryGetValue(sourceId, out var cached))
        {
            if (ReferenceEquals(Audio.CurrentTrack, track))
            {
                CurrentLyrics = cached;
                LyricsUpdated?.Invoke();
            }
            return;
        }

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var prev = Interlocked.Exchange(ref _lyricCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        try
        {
            var songId = sourceId["netease:".Length..];
            var url = $"https://music.163.com/api/song/lyric?id={Uri.EscapeDataString(songId)}&lv=1&tv=1";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Android 14; Mobile) TuanRadio/0.2");
            using var resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return;

            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("nolyric", out var noLyric) && noLyric.ValueKind == JsonValueKind.True)
            {
                var inst = new LyricResult { IsInstrumental = true };
                _lyricCache[sourceId] = inst;
                if (ReferenceEquals(Audio.CurrentTrack, track))
                {
                    CurrentLyrics = inst;
                    LyricsUpdated?.Invoke();
                }
                return;
            }

            if (root.TryGetProperty("lrc", out var lrcObj) &&
                lrcObj.ValueKind == JsonValueKind.Object &&
                lrcObj.TryGetProperty("lyric", out var lrcText) &&
                lrcText.ValueKind == JsonValueKind.String)
            {
                var lines = LrcParser.Parse(lrcText.GetString());
                if (lines.Count > 0)
                {
                    var result = new LyricResult { Lines = lines };
                    _lyricCache[sourceId] = result;
                    if (ReferenceEquals(Audio.CurrentTrack, track))
                    {
                        CurrentLyrics = result;
                        LyricsUpdated?.Invoke();
                    }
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

    private void ApplyCharacterProfile(string characterId, bool ttsEnabled)
    {
        var preset = CharacterProfile.Presets.FirstOrDefault(p =>
            string.Equals(p.Id, characterId, StringComparison.OrdinalIgnoreCase)) ?? CharacterProfile.Presets[0];
        // 预置主播的双语人设按当前界面语言现取：缓存字段要等显式重排才跟随语言，
        // 而首次启动时语言在构造函数里就已定下，不会经过「语言变化」那一步
        Dj.Initialize(new DJProfile
        {
            Id = preset.Id,
            Name = preset.DisplayName,
            Description = AppLanguage.T(preset.DescriptionZh, preset.DescriptionEn),
            VoiceId = preset.VoiceId,
            TtsEnabled = ttsEnabled,
            SystemPrompt = AppLanguage.T(preset.PersonalityPromptZh, preset.PersonalityPromptEn),
            Language = AppLanguage.Current
        });
    }

    private void AddChatMessage(ChatMessage msg)
    {
        lock (_chatGate)
        {
            _chatMessages.Add(msg);
            if (_chatMessages.Count > 60)
                _chatMessages.RemoveAt(0);
        }
        ChatUpdated?.Invoke();
    }

    private async Task<TrackUrlResolution?> ResolveTrackUrlForAudioAsync(
        Track track,
        bool requireAlternative,
        CancellationToken cancellationToken)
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

        var resolved = requireAlternative
            ? await MusicBroker.ResolveAlternativeTrackAsync(online, cancellationToken).ConfigureAwait(false)
            : await MusicBroker.ResolveTrackAsync(online, forceRefresh: true, cancellationToken).ConfigureAwait(false);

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

    private async Task LoadSettingsAndProfileAsync(bool settingsLoaded)
    {
        if (!settingsLoaded)
        {
            await SettingsStore.LoadAsync().ConfigureAwait(false);
            ApplyMusicSources();
            ListeningProfile.ChatLearningEnabled = SettingsStore.Current.ChatLearningEnabled;
        }
        await ListeningProfile.LoadAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task InitializeStoresAsync()
    {
        try
        {
            await _profileReady.ConfigureAwait(false);
            var settings = SettingsStore.Current;
            // 兜底：启动时的同步预读失败而这里加载成功时，切到手动指定的语言
            RefreshLanguage();
            await LoadVoiceTranscriptionAsync().ConfigureAwait(false);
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

        StopVoiceRecording();
        _playbackSessionChanges.Writer.TryComplete();
        Audio.PlaybackQueueChanged -= CheckpointPlaybackSession;
        Audio.RestoredPlaybackUnavailable -= OnRestoredPlaybackUnavailable;
        try { _lyricCts?.Cancel(); _lyricCts?.Dispose(); } catch { }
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
        ListeningProfile.Dispose();
        _llmHttpClient.Dispose();
        _sttHttpClient.Dispose();
        _httpClient.Dispose();
        // 各服务收尾时的日志也要落盘，所以放在最后
        Log.CloseAndFlush();

        lock (SingletonGate)
        {
            if (ReferenceEquals(_instance, this))
                _instance = null;
        }
    }

    [GeneratedRegex(@"\[(?:PLAY|QUEUE)\s*:\s*([^\]]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex PlayDirectiveRegex();

    [GeneratedRegex(@"\[[A-Z_]+(?:\s*:[^\]]*)?\]", RegexOptions.IgnoreCase)]
    private static partial Regex AnyDirectiveRegex();
}
