using System.Collections.Concurrent;
using System.Reactive.Disposables;
using Android.Content;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Kugou;
using AIRadio.NativeProviders.Netease;

namespace AIRadio.Android.Services;

/// <summary>
/// 进程级 Android 电台核心运行时（由前台 MediaSessionService 持有生命周期，Activity 销毁不中断播放）。
/// 直接组装 AIRadio.Core 与 AIRadio.Desktop.Music 跨平台服务栈。
/// </summary>
public sealed class AndroidRadioHost : IDisposable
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
    ];

    private readonly CompositeDisposable _subscriptions = new();
    private readonly ConcurrentQueue<string> _eventLog = new();
    private readonly HttpClient _httpClient;
    private readonly HttpClient _llmHttpClient;
    private int _disposed;

    public AndroidAppPaths Paths { get; }
    public AndroidSecureStorage SecureStorage { get; }
    public AndroidExternalLauncher ExternalLauncher { get; }
    public AndroidPlaybackEngine PlaybackEngine { get; }
    public AndroidTtsOutput TtsOutput { get; }
    public AudioService Audio { get; }
    public LLMService Llm { get; }
    public ITtsService Tts { get; }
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
    public ListeningProfileService ListeningProfile { get; }
    public DJService Dj { get; }
    public RecommendationService Recommendation { get; }
    public SleepTimerService SleepTimer { get; }
    public SceneModeService SceneMode { get; }
    public PlaybackPreflightService Preflight { get; }
    public RadioOrchestrator Orchestrator { get; }

    public string LastDjLine { get; private set; } = string.Empty;
    public string LastLiveMetadata { get; private set; } = string.Empty;
    public bool IsSearching { get; private set; }
    public bool IsProcessing { get; private set; }
    public bool IsTtsSpeaking { get; private set; }
    public bool HasFailure { get; private set; }

    public RadioState CurrentRadioState => RadioOrchestrator.DeriveRadioState(
        HasFailure,
        IsTtsSpeaking,
        IsSearching,
        IsProcessing,
        Audio.IsPlaying);

    public event Action? StateUpdated;
    public event Action? PositionUpdated;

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
        UiDispatchers.RegisterDefault(AndroidUiDispatcher.Instance);

        Paths = new AndroidAppPaths(appContext);
        SecureStorage = new AndroidSecureStorage(appContext);
        ExternalLauncher = new AndroidExternalLauncher(appContext);

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _llmHttpClient = LLMService.CreateHttpClient();
        Llm = new LLMService(_llmHttpClient);
        Tts = new TtsRouterService(_httpClient, SecureStorage);

        LocalLibrary = new LocalLibraryProvider(Paths);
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

        ListeningProfile = new ListeningProfileService(Llm, Paths);
        Dj = new DJService(Llm, Tts, MusicBroker, ListeningProfile);
        Recommendation = new RecommendationService(Llm, MusicBroker, ListeningProfile);

        PlaybackEngine = new AndroidPlaybackEngine(appContext);
        TtsOutput = new AndroidTtsOutput(appContext);
        Audio = new AudioService(PlaybackEngine, TtsOutput);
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
            LastLiveMetadata = string.Empty;
            AppendLog(track is null ? "Track cleared" : $"Track: {track.Title} - {track.Artist}");
            NotifyUpdated();
        }));
        _subscriptions.Add(Audio.StateChanged.Subscribe(state =>
        {
            AppendLog($"State: {state}");
            NotifyUpdated();
        }));
        _subscriptions.Add(Audio.PositionChanged.Subscribe(_ => PositionUpdated?.Invoke()));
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
            AppendLog($"Media: {info.Codec ?? "?"} {info.BitrateKbps?.ToString() ?? "?"}kbps {info.SampleRateHz?.ToString() ?? "?"}Hz");
            NotifyUpdated();
        }));

        _ = InitializeStoresAsync();
        AppendLog("AndroidRadioHost ready (AIRadio.Core + Media3)");
    }

    public IReadOnlyList<string> GetEventLogSnapshot() => _eventLog.ToArray();

    public void PlayCuratedStation(string name, string streamUrl)
    {
        HasFailure = false;
        var track = new Track
        {
            Id = $"radio:{name}",
            SourceId = $"radio:{name}",
            Title = name,
            Artist = "TuanRadio HTTPS Live",
            FilePath = streamUrl,
            ProviderMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["is_live"] = "true",
                ["stream_url"] = streamUrl
            }
        };
        Audio.PlayTrack(track);
        AppendLog($"Tune live: {name}");
        NotifyUpdated();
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
                // 若当前无可用在线推荐结果，先回退到首个已验证 HTTPS 精选台保证开声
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

    public async Task<IReadOnlyList<OnlineTrack>> SearchOpenCatalogAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<OnlineTrack>();

        IsSearching = true;
        HasFailure = false;
        NotifyUpdated();
        try
        {
            AppendLog($"Search: {query}");
            var results = await MusicBroker.SearchAsync(query.Trim(), 10).WaitAsync(cancellationToken).ConfigureAwait(false);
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

    public async Task PlayOnlineTrackAsync(OnlineTrack onlineTrack, CancellationToken cancellationToken = default)
    {
        IsProcessing = true;
        HasFailure = false;
        NotifyUpdated();
        try
        {
            var resolved = await MusicBroker.ResolveTrackAsync(onlineTrack, forceRefresh: false, cancellationToken).ConfigureAwait(false);
            if (resolved == null || string.IsNullOrWhiteSpace(resolved.Url))
            {
                HasFailure = true;
                AppendLog($"Resolve URL failed: {onlineTrack.Title}");
                return;
            }

            var resolvedId = resolved.Track.ToSourceId();
            var track = new Track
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
            Audio.PlayTrack(track);
            AppendLog($"Play online ({resolved.SourceName}): {track.Title}");
        }
        catch (Exception ex)
        {
            HasFailure = true;
            AppendLog($"Play online error: {ex.GetType().Name}");
        }
        finally
        {
            IsProcessing = false;
            NotifyUpdated();
        }
    }

    public async Task SpeakTestNarrationAsync(CancellationToken cancellationToken = default)
    {
        var line = "欢迎收听团子电台 Android 独立版，接下来继续为你播放好音乐。";
        LastDjLine = line;
        AppendLog("Requesting Edge TTS narration...");
        NotifyUpdated();
        await Orchestrator.SpeakDjTextAsync(line, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TrackUrlResolution?> ResolveTrackUrlForAudioAsync(
        Track track,
        bool requireAlternative,
        CancellationToken cancellationToken)
    {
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

    private async Task InitializeStoresAsync()
    {
        try
        {
            await Accounts.LoadAsync().ConfigureAwait(false);
            await LocalLibrary.LoadAsync().ConfigureAwait(false);
            await ListeningProfile.LoadAsync(CancellationToken.None).ConfigureAwait(false);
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
    }

    private void NotifyUpdated() => StateUpdated?.Invoke();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _subscriptions.Dispose();
        Orchestrator.Dispose();
        Preflight.Dispose();
        SceneMode.Dispose();
        SleepTimer.Dispose();
        Audio.Dispose();
        (Tts as IDisposable)?.Dispose();
        ListeningProfile.Dispose();
        _llmHttpClient.Dispose();
        _httpClient.Dispose();

        lock (SingletonGate)
        {
            if (ReferenceEquals(_instance, this))
                _instance = null;
        }
    }
}
