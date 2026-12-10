using ReactiveUI;
using ReactiveUI.SourceGenerators;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using ReactiveCommand = ReactiveUI.ReactiveCommand;

namespace AIRadio.Desktop.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDisposable
{
#if TUANRADIO_SLIM_CORE
    public bool HasExperimentalProviders => false;
#else
    public bool HasExperimentalProviders => true;
#endif
    private readonly IAudioService _audioService;
    private readonly IDJService _djService;
    private readonly ILLMService _llmService;
    private readonly IMusicSearchService _musicSearchService;
    private readonly IRecommendationService _recommendationService;
    private readonly ISttService _sttService;
    private readonly IListeningProfileService? _listeningProfile;
    private readonly IRadioBrowserService? _radioBrowserService;
    private readonly IPodcastStorage? _podcastStorage;
    private readonly IPodcastTranscriptionService? _podcastTranscriptionService;
    private CancellationTokenSource? _podcastDigestCts;
    private string? _activePodcastEpisodeKey;
    private string _digestingEpisodeKey = string.Empty;
    private readonly IDisposable _trackEndedSub;
    private readonly IDisposable _naturalTrackCompletedSub;
    private readonly IDisposable _trackChangedSub;
    private readonly IDisposable? _profileTrackChangedSub;
    private readonly IDisposable _playbackHistorySub;
    private readonly IDisposable? _positionSampleSub;
    private readonly IDisposable _weatherCitySub;
    private readonly IDisposable _settingsOpenSub;
    private readonly IDisposable _libraryOpenSub;
    private readonly IDisposable? _playbackRecoverySub;
    private readonly IDisposable _clockSub;
    private readonly IDisposable _darkModePersistSub;
    private readonly IDisposable? _themeModeSub;
    private readonly IDisposable _compactLyricsSub;
    private readonly IDisposable _radioFxSub;
    private readonly IDisposable _languageSub;
    private readonly IDisposable _ttsEnabledSub;
    private readonly IDisposable _speechMixSub;
    private readonly IDisposable _spectrumStyleSub;
    private IDisposable? _studioLiveSub;
    private readonly ISleepTimerService _sleepTimerService;
    private readonly IDisposable _sleepTimerSub;
    private readonly IDisposable _sleepTimerCloseAppSub;
    private readonly Action<float> _onPodcastPlaybackRateChanged;
    private readonly Action<string> _onRepeatModeChanged;
    private readonly Action<bool> _onShuffleChanged;
    private readonly ISceneModeService _sceneModeService;
    private readonly IDisposable _sceneModeSub;
    private string? _preSleepMoodBias;
    private readonly Action _characterSettingsHandler;
    private readonly Action _onLanguageChanged;
    private readonly EventHandler _onKugouCredentialChanged;
    private readonly EventHandler? _onProviderConfigChanged;
    private readonly IDisposable _showKugouPromptSub;
    private readonly IDisposable _showAiSetupPromptSub;
    private readonly IDisposable _winterThemeSub;
    private readonly IDisposable _stageDarkSub;
    private int _kugouLoginPromptShownThisSession;
    private int _autoRadioAdvancing;
    private int _disposed;
    private readonly SemaphoreSlim _ttsLock = new(1, 1);
    // 串场话密度：自上次 DJ 开口以来的电台自动推进次数（自然结束续播链；含正在推进的这次）。
    // 手动切歌走 nextCallback 管线不经此计数（有意：跳过的歌不计入 DJ 节目节奏）。
    // 真实电台与 Spotify AI DJ 都是每 4~5 首才开口一次，每首歌必串场本身就是机器人感的来源
    private int _transitionsSinceLastSpeech;
    // 上次开口时的时间带（DJService.GetTimeBand，跨时段报到判定基准；null=节奏链尚未开过口）
    private int? _lastSpokenTimeBand;
    // 自然结束续播与手动 Next 的 nextCallback 两条推荐管线共用此门串行化，
    // 避免并发时双份推荐请求、双份加列表、双次切歌
    private readonly SemaphoreSlim _advanceGate = new(1, 1);
    private readonly SemaphoreSlim _programLoadGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly MusicAccountStore? _accountStore;
    private readonly KugouVerificationService? _kugouVerification;
    private readonly LocalLibraryProvider? _localLibrary;
    private readonly PlaybackPreflightService? _playbackPreflight;

    public PlayerViewModel PlayerVM { get; }
    public PlaylistViewModel PlaylistVM { get; }
    public ChatViewModel ChatVM { get; }
    public SettingsViewModel SettingsVM { get; }
    public SpectrumViewModel SpectrumVM { get; }
    public WeatherViewModel WeatherVM { get; }
    public LyricsViewModel LyricsVM { get; }
    internal IDjSettingController SettingController { get; }

    public System.Collections.ObjectModel.ObservableCollection<CharacterProfile> Characters => SettingsVM.Characters;

    public event Action<string, string>? DjVisualCue; // expression, motion

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    [Reactive] public partial bool IsSettingsOpen { get; set; }
    [Reactive] public partial bool IsLibraryOpen { get; set; }
    [Reactive] public partial bool IsSearchOpen { get; set; }
    [Reactive] public partial bool IsCharacterPickerOpen { get; set; }
    [Reactive] public partial bool IsCloseConfirmOpen { get; set; }
    [Reactive] public partial bool CloseDialogIsTray { get; set; } = true;
    [Reactive] public partial bool CloseDialogIsExit { get; set; } = false;
    [Reactive] public partial bool CloseDialogRemember { get; set; } = true;

    public event Action? RequestHideWindow;
    public event Action? RequestExitWindow;

    public ReactiveCommand<Unit, Unit> ConfirmCloseDialogCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCloseDialogCommand { get; }
    [Reactive] public partial CharacterProfile SelectedCharacter { get; set; }
    [Reactive] public partial bool IsDarkMode { get; set; } = true;
    /// <summary>冬日圣诞主题态：派生自 SettingsVM.SelectedAccentPalette，驱动飘雪/雪线/微标显隐。</summary>
    [Reactive] public partial bool IsWinterTheme { get; private set; }
    /// <summary>时钟舞台是否呈深色玻璃表窗态：全局深色或冬日圣诞浅色表窗均开启辉光与深色变体。</summary>
    [Reactive] public partial bool IsStageDark { get; private set; } = true;
    [Reactive] public partial bool IsCurrentFavorite { get; set; }
    [Reactive] public partial bool IsCompactMode { get; set; }
    [Reactive] public partial bool IsLyricsMode { get; set; }

    /// <summary>舞台点击切歌词与手型光标的守门：无在播曲目时不进空歌词层、光标不提示可点。
    /// 由 TrackChanged 事件流维护，与 _audioService.CurrentTrack 同步。</summary>
    [Reactive] public partial bool HasCurrentTrack { get; private set; }
    [Reactive] public partial RadioProgram? CurrentRadioProgram { get; set; }
    [Reactive] public partial bool HasCurrentRadioProgram { get; set; }
    [Reactive] public partial bool IsProgramLoading { get; set; }
    [Reactive] public partial string ProgramStatusText { get; set; } = AppLanguage.T(
        "打开节目单时，DJ 会按当前收听风格生成下一组候选歌曲。",
        "Open Program and the DJ will curate the next set from your current listening style.");
    [Reactive] public partial string PlaybackRecoveryMessage { get; private set; } = string.Empty;
    [Reactive] public partial bool HasPlaybackRecoveryFailure { get; private set; }
    [Reactive] public partial bool IsKugouLoginPromptVisible { get; private set; }
    [Reactive] public partial string KugouLoginPromptMessage { get; private set; } = string.Empty;
    [Reactive] public partial bool ShowKugouLoginPrompt { get; private set; }
    /// <summary>状态栏「免费开启 AI DJ」引导横幅：未配置且未被用户忽略时显示。</summary>
    [Reactive] public partial bool ShowAiSetupPrompt { get; private set; }
    [Reactive] public partial string AiSetupPromptMessage { get; private set; } = BuildAiSetupPromptMessage();
    [Reactive] public partial bool IsCompactLyricsVisible { get; private set; }

    /// <summary>当前时间，1s 推进，供 ClockStage 绑定（spec §5.5）。</summary>
    [Reactive] public partial DateTimeOffset Now { get; private set; } = DateTimeOffset.Now;
    [Reactive] public partial string LocalizedDayOfWeek { get; private set; } = string.Empty;
    [Reactive] public partial string LocalizedDate { get; private set; } = string.Empty;

    /// <summary>演播室 ON AIR 开麦红灯态：AI DJ 正在说话或听众正在按住录音。</summary>
    [Reactive] public partial bool IsStudioLive { get; private set; }

    /// <summary>时钟冒号 1Hz 呼吸节拍（偶数秒满亮、奇数秒柔和暗淡）。</summary>
    [Reactive] public partial bool IsClockColonDim { get; private set; }

    /// <summary>统一电台状态，由子 VM flags 派生（spec §5.2）。</summary>
    [ObservableAsProperty] public partial RadioState CurrentState { get; }

    /// <summary>状态派生纯函数：Error &gt; Speaking &gt; Searching &gt; Curating &gt; Playing &gt; Idle。</summary>
    public static RadioState DeriveRadioState(bool hasFailure, bool isSpeaking, bool isSearching, bool isProcessing, bool isPlaying)
        => hasFailure ? RadioState.Error
           : isSpeaking ? RadioState.Speaking
           : isSearching ? RadioState.Searching
           : isProcessing ? RadioState.Curating
           : isPlaying ? RadioState.Playing
           : RadioState.Idle;

    public ReactiveCommand<Unit, Unit> ToggleSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenMusicAccountSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> DismissKugouLoginPromptCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenAiSetupCommand { get; }
    public ReactiveCommand<Unit, Unit> DismissAiSetupPromptCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenPlaylistCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenFavoritesCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenSearchCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleSearchCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenProgramCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenKugouPlaylistsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenRadioStationsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenPodcastsCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshProgramCommand { get; }
    public ReactiveCommand<RecommendedTrack, Unit> PlayProgramTrackCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleCharacterPickerCommand { get; }
    public ReactiveCommand<CharacterProfile, Unit> SelectCharacterCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleThemeCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleCompactModeCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleLyricsModeCommand { get; }
    public ReactiveCommand<Unit, Unit> CycleSpectrumStyleCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleCompactTopmostCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleCompactLyricsCommand { get; }
    public ReactiveCommand<Unit, Unit> UseDarkThemeCommand { get; }
    public ReactiveCommand<Unit, Unit> UseLightThemeCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleCurrentFavoriteCommand { get; }
    public ReactiveCommand<Unit, Unit> DislikeCurrentTrackCommand { get; }
    public ReactiveCommand<Unit, Unit> SimilarToCurrentTrackCommand { get; }
    public ReactiveCommand<Unit, Unit> CalmerRecommendationCommand { get; }
    public ReactiveCommand<Unit, Unit> EnergeticRecommendationCommand { get; }
    public ReactiveCommand<Unit, Unit> TellSongStoryCommand { get; }
    [Reactive] public partial bool IsSleepTimerActive { get; private set; }
    [Reactive] public partial string SleepTimerDisplayStatus { get; private set; } = string.Empty;
    [Reactive] public partial string SleepTimerTooltip { get; private set; } = AppLanguage.Get("S_SleepTimer");
    [Reactive] public partial SleepTimerMode SleepTimerCurrentMode { get; private set; } = SleepTimerMode.Disabled;
    [Reactive] public partial int SleepTimerTargetMinutes { get; private set; }
    [Reactive] public partial bool CanStopAfterCurrentTrack { get; private set; }
    [Reactive] public partial string StopAfterCurrentTrackTooltip { get; private set; } = string.Empty;
    [Reactive] public partial bool SleepTimerCloseAppOnExpiry { get; set; }
    [Reactive] public partial RadioSceneMode CurrentSceneMode { get; private set; } = RadioSceneMode.Default;
    [Reactive] public partial bool IsSleepRadioMode { get; private set; }
    [Reactive] public partial bool IsFocusRadioMode { get; private set; }
    [Reactive] public partial string FocusModeTooltip { get; private set; } = AppLanguage.Get("S_FocusModeTooltipOff");
    public ReactiveCommand<Unit, Unit> ToggleFocusModeCommand { get; }
    public bool IsSleepTimerOption0Selected => SleepTimerCurrentMode == SleepTimerMode.Disabled;
    public bool IsSleepTimerOption15Selected => SleepTimerCurrentMode == SleepTimerMode.Duration && SleepTimerTargetMinutes == 15;
    public bool IsSleepTimerOption30Selected => SleepTimerCurrentMode == SleepTimerMode.Duration && SleepTimerTargetMinutes == 30;
    public bool IsSleepTimerOption45Selected => SleepTimerCurrentMode == SleepTimerMode.Duration && SleepTimerTargetMinutes == 45;
    public bool IsSleepTimerOption60Selected => SleepTimerCurrentMode == SleepTimerMode.Duration && SleepTimerTargetMinutes == 60;
    public bool IsSleepTimerOption90Selected => SleepTimerCurrentMode == SleepTimerMode.Duration && SleepTimerTargetMinutes == 90;
    public bool IsSleepTimerOptionTrackEndSelected => SleepTimerCurrentMode == SleepTimerMode.EndOfTrack;
    public ReactiveCommand<int, Unit> SetSleepTimerCommand { get; }

    public MainWindowViewModel(
        IAudioService audioService,
        IDJService djService,
        ILLMService llmService,
        ISecureStorage secureStorage,
        IMusicSearchService musicSearchService,
        ISttService sttService,
        string playlistFile,
        string settingsFile,
        IRecommendationService? recommendationService = null,
        MusicAccountStore? accountStore = null,
        System.Net.Http.HttpClient? httpClient = null,
        KugouVerificationService? kugouVerification = null,
        ILyricService? lyricService = null,
        IListeningProfileService? listeningProfile = null,
        IWeatherService? weatherService = null,
        LocalLibraryProvider? localLibrary = null,
        OpenSubsonicProvider? openSubsonic = null,
        AudiusProvider? audius = null,
        ITtsService? ttsService = null,
        IAppUpdateService? appUpdateService = null,
        IRadioBrowserService? radioBrowserService = null,
        ISleepTimerService? sleepTimerService = null,
        ISceneModeService? sceneModeService = null,
        ICustomRadioStorage? customRadioStorage = null,
        IRadioStreamProbeService? radioStreamProbeService = null,
        IPlaylistFileParser? playlistFileParser = null,
        IPodcastRssService? podcastRssService = null,
        IPodcastStorage? podcastStorage = null,
        Services.WebRemote.IWebRemoteService? webRemoteService = null,
        IPodcastOpmlService? podcastOpmlService = null,
        IPodcastTranscriptionService? podcastTranscriptionService = null,
        JamendoProvider? jamendo = null,
        SoundCloudProvider? soundCloud = null)
    {
        _audioService = audioService;
        _djService = djService;
        _sttService = sttService;
        _llmService = llmService;
        _musicSearchService = musicSearchService;
        _recommendationService = recommendationService ?? new RecommendationService(llmService, musicSearchService);
        _accountStore = accountStore;
        _kugouVerification = kugouVerification;
        _localLibrary = localLibrary;
        _radioBrowserService = radioBrowserService;
        _podcastStorage = podcastStorage;
        _podcastTranscriptionService = podcastTranscriptionService;
        _listeningProfile = listeningProfile;

        PlayerVM = new PlayerViewModel(_audioService);
        var kugouPlaylistService = accountStore != null && httpClient != null
            ? new KugouPlaylistService(httpClient, accountStore)
            : null;
        PlaylistVM = new PlaylistViewModel(
            _audioService,
            musicSearchService,
            playlistFile,
            kugouPlaylistService: kugouPlaylistService,
            localLibrary: localLibrary,
            radioBrowserService: radioBrowserService,
            customRadioStorage: customRadioStorage,
            radioStreamProbeService: radioStreamProbeService,
            playlistFileParser: playlistFileParser,
            podcastRssService: podcastRssService,
            podcastStorage: podcastStorage,
            podcastOpmlService: podcastOpmlService);
        PlaylistVM.PodcastDigestRequested += OnPodcastDigestRequested;
        if (musicSearchService is IMusicSourceBroker broker)
            _playbackPreflight = new PlaybackPreflightService(_audioService, broker, accountStore, openSubsonic);
        ChatVM = new ChatViewModel(_djService, _audioService, musicSearchService, sttService,
            recommendationService: _recommendationService, listeningProfile: listeningProfile);
        SettingsVM = new SettingsViewModel(_llmService, secureStorage, settingsFile, accountStore, httpClient, kugouVerification,
            listeningProfile, musicSearchService, openSubsonic, audius, recommendationService: _recommendationService,
            weatherService: weatherService, ttsService: ttsService, audioService: _audioService,
            appUpdateService: appUpdateService, jamendo: jamendo, soundCloud: soundCloud, localLibrary: localLibrary);
        SelectedCharacter = Characters[0];
        SpectrumVM = new SpectrumViewModel(_audioService);
        // 聊天区首次撞上「未配置」时自动打开向导（会话内一次）
        ChatVM.AiSetupRequested = OpenAiSetupFromChat;
        WeatherVM = new WeatherViewModel(
            weatherService ?? new WeatherService(httpClient ?? new System.Net.Http.HttpClient()));
        LyricsVM = new LyricsViewModel(
            _audioService,
            lyricService ?? new LyricService(httpClient ?? new System.Net.Http.HttpClient()));

        // 设置页城市/坐标变更即重新取天气（含清空回到 IP 定位）。
        // TextBox 逐键更新源：直接订阅会每个按键发一次请求，先节流；
        // 点选候选会连发 城市名+坐标 三次赋值，节流自动合并为一次
        _weatherCitySub = SettingsVM.WhenAnyValue(x => x.WeatherCity, x => x.WeatherLatitude, x => x.WeatherLongitude)
            .Skip(1)
            .Throttle(TimeSpan.FromMilliseconds(600), RxApp.TaskpoolScheduler)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(loc => _ = WeatherVM.RefreshWeatherAsync(loc.Item1, loc.Item2, loc.Item3));

        // 弹层打开即刷新画像展示卡：设置页 TabIndex 会话内不重置，重开可直落收听画像页
        // 而不走切页命令（那条路径上也挂了刷新，双保险不冲突）。
        // 可选音源配置区块（私有曲库/Audius/YouTube）同点重置折叠：默认态永远是折叠
        _settingsOpenSub = this.WhenAnyValue(x => x.IsSettingsOpen)
            .Subscribe(open =>
            {
                if (!open)
                {
                    SettingsVM.StopAvatarPreview();
                    SettingsVM.ClearAvatarPromptCopyStatus();
                    return;
                }

                SettingsVM.SyncCharacterEditor(SelectedCharacter);
                SettingsVM.RefreshProfileCard();
                SettingsVM.IsOpenSubsonicExpanded = false;
                SettingsVM.IsAudiusExpanded = false;
                SettingsVM.IsJamendoExpanded = false;
                SettingsVM.IsSoundCloudExpanded = false;
                SettingsVM.IsYtdlpExpanded = false;
                SettingsVM.IsMultiFrameAvatarExpanded = false;
                if (!SettingsVM.IsExternalTtsSelected)
                    SettingsVM.IsExternalTtsExpanded = false;
            });

        // 搜索已独立成浮层：曲库打开时若 TabIndex 仍停在旧搜索页签 2（例如刚执行过 SearchAsync），自动复位到播放列表
        _libraryOpenSub = this.WhenAnyValue(x => x.IsLibraryOpen)
            .Where(open => open)
            .Subscribe(_ =>
            {
                if (PlaylistVM.TabIndex == 2)
                    PlaylistVM.TabIndex = 0;
            });

        // 天气快照推给 DJ 串场的环境感知（时间/天气上下文，见 DJService.BuildTransitionPrompt）
        WeatherVM.WeatherSnapshotChanged += OnWeatherSnapshotChanged;

        // 酷狗 20028 风控：命中挑战时自动弹浏览器滑块验证（冷却限频），完成后播放自然恢复
        if (_kugouVerification != null)
            _kugouVerification.ChallengeDetected += OnKugouChallengeDetected;

        // Set URL resolver for re-fresh of online track URLs (prevents 403 from expired links)
        if (_audioService is Services.AudioService audioSvc)
        {
            audioSvc.SetUrlResolver(async id => await musicSearchService.GetPlayUrlAsync(id));
            audioSvc.SetTrackUrlResolver((track, cancellationToken) =>
                ResolveTrackUrlAsync(track, requireAlternative: false, cancellationToken));
            audioSvc.SetFallbackTrackUrlResolver((track, cancellationToken) =>
                ResolveTrackUrlAsync(track, requireAlternative: true, cancellationToken));
            audioSvc.SetSlowFallbackTrackUrlResolver((track, cancellationToken) =>
                ResolveTrackUrlAsync(track, requireAlternative: true, cancellationToken, slowOnly: true));
            audioSvc.SetNextCallback(GetNextTrackForAudioServiceAsync);
        }

        ToggleSettingsCommand = ReactiveCommand.Create(() =>
        {
            var next = !IsSettingsOpen;
            if (next)
                CloseTransientOverlays();
            IsSettingsOpen = next;
        });
        OpenMusicAccountSettingsCommand = ReactiveCommand.Create(OpenMusicAccountSettings);
        DismissKugouLoginPromptCommand = ReactiveCommand.Create(DismissKugouLoginPrompt);
        _showKugouPromptSub = this.WhenAnyValue(
                x => x.IsKugouLoginPromptVisible,
                x => x.HasPlaybackRecoveryFailure,
                (visible, hasFailure) => visible && !hasFailure)
            .Subscribe(show => ShowKugouLoginPrompt = show);
        OpenAiSetupCommand = ReactiveCommand.Create(OpenAiSetup);
        DismissAiSetupPromptCommand = ReactiveCommand.Create(DismissAiSetupPrompt);
        // 状态栏中格三条提示叠放（最小窗口宽度放不下并排）：AI 引导让位于酷狗登录引导与
        // 播放恢复错误。不改酷狗横幅自身的合成表达式——有既有测试锁定其语义
        _showAiSetupPromptSub = this.WhenAnyValue(
                x => x.SettingsVM.IsAiConfigured,
                x => x.SettingsVM.AiSetupPromptDismissed,
                x => x.ShowKugouLoginPrompt,
                x => x.HasPlaybackRecoveryFailure,
                (configured, dismissed, kugouPrompt, hasFailure) => !configured && !dismissed && !kugouPrompt && !hasFailure)
            .Subscribe(show => ShowAiSetupPrompt = show);
        _onKugouCredentialChanged = (_, _) => RunOnUiThread(() =>
        {
            if (!string.IsNullOrEmpty(_accountStore?.KugouCookie))
            {
                IsKugouLoginPromptVisible = false;
                PlaylistVM.ClearKugouNotSignedInSearchHint();
            }
        });
        if (_accountStore != null)
            _accountStore.KugouCredentialChanged += _onKugouCredentialChanged;
        if (_musicSearchService is IMusicSourceBroker configBroker)
        {
            _onProviderConfigChanged = (_, _) => RunOnUiThread(() =>
            {
                if (!SettingsVM.IsKugouProviderEnabled)
                    IsKugouLoginPromptVisible = false;
            });
            configBroker.ProviderConfigurationChanged += _onProviderConfigChanged;
        }
        ConfirmCloseDialogCommand = ReactiveCommand.Create(() =>
        {
            IsCloseConfirmOpen = false;
            var chosenAction = CloseDialogIsExit ? "exit" : "tray";
            if (CloseDialogRemember)
            {
                SettingsVM.CloseAction = chosenAction;
                SettingsVM.HasPromptedCloseAction = true;
                SettingsVM.RequestUiStateSave();
            }

            if (chosenAction == "exit")
                RequestExitWindow?.Invoke();
            else
                RequestHideWindow?.Invoke();
        });
        CancelCloseDialogCommand = ReactiveCommand.Create(() => { IsCloseConfirmOpen = false; });
        this.WhenAnyValue(x => x.CloseDialogIsTray)
            .Subscribe(tray => { if (tray && CloseDialogIsExit) CloseDialogIsExit = false; });
        this.WhenAnyValue(x => x.CloseDialogIsExit)
            .Subscribe(exit => { if (exit && CloseDialogIsTray) CloseDialogIsTray = false; });
        ToggleLibraryCommand = ReactiveCommand.Create(() =>
        {
            var next = !IsLibraryOpen;
            if (next)
                CloseTransientOverlays();
            IsLibraryOpen = next;
        });
        OpenPlaylistCommand = ReactiveCommand.Create(() => OpenLibraryTab(0));
        OpenFavoritesCommand = ReactiveCommand.Create(() => OpenLibraryTab(1));
        OpenSearchCommand = ReactiveCommand.Create(OpenSearchOverlay);
        ToggleSearchCommand = ReactiveCommand.Create(() =>
        {
            if (IsSearchOpen)
                IsSearchOpen = false;
            else
                OpenSearchOverlay();
        });
        OpenProgramCommand = ReactiveCommand.CreateFromTask(OpenProgramAsync);
        OpenKugouPlaylistsCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            OpenLibraryTab(4);
            await PlaylistVM.LoadKugouPlaylistsAsync();
        });
        OpenRadioStationsCommand = ReactiveCommand.Create(() =>
        {
            OpenLibraryTab(5);
            _ = PlaylistVM.LoadInitialRadioStationsAsync();
        });
        OpenPodcastsCommand = ReactiveCommand.Create(() =>
        {
            OpenLibraryTab(6);
            _ = PlaylistVM.LoadInitialPodcastsAsync();
        });
        RefreshProgramCommand = ReactiveCommand.CreateFromTask(() => LoadProgramAsync(force: true));
        PlayProgramTrackCommand = ReactiveCommand.Create<RecommendedTrack>(PlayProgramTrack);
        ToggleCharacterPickerCommand = ReactiveCommand.Create(() =>
        {
            var next = !IsCharacterPickerOpen;
            if (next)
                CloseTransientOverlays();
            IsCharacterPickerOpen = next;
        });
        ToggleThemeCommand = ReactiveCommand.Create(() =>
        {
            SettingsVM.SelectedThemeMode = SettingsVM.SelectedThemeMode switch
            {
                ThemeModes.System => ThemeModes.Dark,
                ThemeModes.Dark => ThemeModes.Light,
                _ => ThemeModes.System,
            };
        });
        ToggleCompactModeCommand = ReactiveCommand.Create(ToggleCompactMode);
        ToggleLyricsModeCommand = ReactiveCommand.Create(ToggleLyricsMode);
        CycleSpectrumStyleCommand = ReactiveCommand.Create(CycleSpectrumStyle);
        ToggleCompactTopmostCommand = ReactiveCommand.Create(() =>
        {
            SettingsVM.CompactModeTopmost = !SettingsVM.CompactModeTopmost;
            SettingsVM.RequestUiStateSave();
        });
        ToggleCompactLyricsCommand = ReactiveCommand.Create(() =>
        {
            SettingsVM.CompactShowLyrics = !SettingsVM.CompactShowLyrics;
            SettingsVM.RequestUiStateSave();
        });
        _compactLyricsSub = this.WhenAnyValue(
            x => x.SettingsVM.CompactShowLyrics,
            x => x.LyricsVM.HasCurrentLine,
            (show, hasLine) => show && hasLine)
            .Subscribe(visible => IsCompactLyricsVisible = visible);
        _radioFxSub = this.WhenAnyValue(x => x.SettingsVM.RadioSoundFxEnabled)
            .Subscribe(enabled => _audioService.IsRadioSoundFxEnabled = enabled);
        UseDarkThemeCommand = ReactiveCommand.Create(() => { SettingsVM.SelectedThemeMode = ThemeModes.Dark; });
        UseLightThemeCommand = ReactiveCommand.Create(() => { SettingsVM.SelectedThemeMode = ThemeModes.Light; });

        _sleepTimerService = sleepTimerService ?? new SleepTimerService(_audioService);
        _sceneModeService = sceneModeService ?? new SceneModeService(_sleepTimerService);

        SettingController = new DjSettingController(
            this,
            SettingsVM,
            PlayerVM,
            _audioService,
            _sleepTimerService,
            _sceneModeService,
            _djService);
        ChatVM.SettingController = SettingController;
        _djService.SetSettingsContextProvider(
            () => SettingController.BuildContextSummary(),
            () => SettingController.CuratedSetSize);

        _sceneModeSub = _sceneModeService.ModeChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(mode =>
            {
                var prevMode = CurrentSceneMode;
                CurrentSceneMode = mode;
                IsSleepRadioMode = mode == RadioSceneMode.Sleep;
                IsFocusRadioMode = mode == RadioSceneMode.Focus;
                _djService.UpdateSceneMode(mode);
                _recommendationService.UpdateSceneMode(mode);

                if (prevMode == RadioSceneMode.Default && mode != RadioSceneMode.Default)
                {
                    _preSleepMoodBias = _recommendationService.CurrentMoodBias;
                }

                if (mode == RadioSceneMode.Sleep)
                {
                    _recommendationService.SetMoodBias("calm");
                }
                else if (mode == RadioSceneMode.Focus)
                {
                    _recommendationService.SetMoodBias("focus");
                }
                else if (prevMode != RadioSceneMode.Default && mode == RadioSceneMode.Default)
                {
                    _recommendationService.SetMoodBias(_preSleepMoodBias);
                    _preSleepMoodBias = null;
                }

                UpdateSleepTimerTooltip();
                UpdateFocusModeTooltip();
            });

        ToggleFocusModeCommand = ReactiveCommand.Create(() =>
        {
            _sceneModeService.SetManualMode(IsFocusRadioMode ? null : RadioSceneMode.Focus);
        });

        SetSleepTimerCommand = ReactiveCommand.Create<int>(minutes =>
        {
            if (minutes == 0)
            {
                _sleepTimerService.CancelTimer();
            }
            else if (minutes == -1)
            {
                _sleepTimerService.StartEndOfTrackTimer();
            }
            else if (minutes > 0)
            {
                _sleepTimerService.StartDurationTimer(TimeSpan.FromMinutes(minutes));
            }
        });

        _sleepTimerService.RequestAppShutdown += OnSleepTimerRequestAppShutdown;

        _sleepTimerSub = Observable.FromEventPattern<System.ComponentModel.PropertyChangedEventHandler, System.ComponentModel.PropertyChangedEventArgs>(
                h => _sleepTimerService.PropertyChanged += h,
                h => _sleepTimerService.PropertyChanged -= h)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => UpdateSleepTimerState());

        _sleepTimerCloseAppSub = this.WhenAnyValue(x => x.SleepTimerCloseAppOnExpiry)
            .Skip(1)
            .Where(v => _sleepTimerService.CloseAppOnExpiry != v || SettingsVM.SleepTimerCloseApp != v)
            .Subscribe(v =>
            {
                _sleepTimerService.CloseAppOnExpiry = v;
                SettingsVM.SleepTimerCloseApp = v;
                SettingsVM.RequestUiStateSave();
            });

        _onPodcastPlaybackRateChanged = rate =>
        {
            if (IsDisposed) return;
            var normalized = AudioService.NormalizePlaybackRate(rate);
            if (Math.Abs(SettingsVM.PodcastPlaybackRate - normalized) > 0.005f)
            {
                SettingsVM.PodcastPlaybackRate = normalized;
                SettingsVM.RequestUiStateSave();
            }
        };
        PlayerVM.PodcastPlaybackRateChanged += _onPodcastPlaybackRateChanged;

        _onRepeatModeChanged = mode =>
        {
            if (IsDisposed) return;
            var normalized = AudioService.NormalizeRepeatMode(mode);
            if (!string.Equals(SettingsVM.RepeatMode, normalized, StringComparison.Ordinal))
            {
                SettingsVM.RepeatMode = normalized;
                SettingsVM.RequestUiStateSave();
            }
        };
        PlayerVM.RepeatModeChanged += _onRepeatModeChanged;

        _onShuffleChanged = shuffled =>
        {
            if (IsDisposed) return;
            if (SettingsVM.IsShuffled != shuffled)
            {
                SettingsVM.IsShuffled = shuffled;
                SettingsVM.RequestUiStateSave();
            }
        };
        PlayerVM.ShuffleChanged += _onShuffleChanged;

        // 同步拦截任意模式/上下文下的自然播完自动续播，使「播完当前曲后停止」在单曲/列表/歌单下均可靠生效
        _audioService.SetBeforeAutoAdvanceCallback(_ => _sleepTimerService.CheckAndConsumeEndOfTrack());

        UpdateCanStopAfterCurrentTrack(_audioService.CurrentTrack);
        UpdateSleepTimerState();
        UpdateFocusModeTooltip();

        // Apply initial theme variant + sync RequestedThemeVariant on change (spec §5.4.2)。
        // 窗口 Show 先于异步 LoadLocalStateAsync 完成：构造期同步预读持久化 theme_mode
        // 先行应用正确变体，消除浅色/跟随系统用户启动先深色再纠正的闪变窗口；
        // 预读失败或文件缺失静默回落默认 Dark，由后续加载统一纠正
        var initialThemeMode = ReadPersistedThemeMode(settingsFile) ?? ThemeModes.Dark;
        if (Avalonia.Application.Current is { } app0)
        {
            app0.RequestedThemeVariant = ThemeModes.ToThemeVariant(initialThemeMode);
            IsDarkMode = ThemeModes.ResolveIsDarkMode(app0, initialThemeMode);
            app0.ActualThemeVariantChanged += OnActualThemeVariantChanged;
        }
        else
        {
            IsDarkMode = ThemeModes.ResolveIsDarkMode(null, initialThemeMode);
        }
        SettingsVM.IsDarkMode = IsDarkMode;

        _themeModeSub = SettingsVM.WhenAnyValue(x => x.SelectedThemeMode)
            .Skip(1)
            .Subscribe(mode =>
            {
                if (Avalonia.Application.Current is { } app)
                {
                    app.RequestedThemeVariant = ThemeModes.ToThemeVariant(mode);
                    var dark = ThemeModes.ResolveIsDarkMode(app, mode);
                    IsDarkMode = dark;
                    SettingsVM.IsDarkMode = dark;
                }
                else
                {
                    var dark = ThemeModes.Normalize(mode) != ThemeModes.Light;
                    IsDarkMode = dark;
                    SettingsVM.IsDarkMode = dark;
                }
            });

        _darkModePersistSub = this.WhenAnyValue(x => x.IsDarkMode)
            .Skip(1)
            .Subscribe(isDark =>
            {
                if (SettingsVM.IsDarkMode != isDark)
                    SettingsVM.IsDarkMode = isDark;
            });
        ToggleCurrentFavoriteCommand = ReactiveCommand.Create(ToggleCurrentFavorite);
        DislikeCurrentTrackCommand = ReactiveCommand.Create(() => RecordCurrentTrackFeedback(MusicFeedbackAction.Dislike));
        SimilarToCurrentTrackCommand = ReactiveCommand.Create(() => RecordCurrentTrackFeedback(MusicFeedbackAction.Similar));
        CalmerRecommendationCommand = ReactiveCommand.Create(() => RecordCurrentTrackFeedback(MusicFeedbackAction.Calmer));
        EnergeticRecommendationCommand = ReactiveCommand.Create(() => RecordCurrentTrackFeedback(MusicFeedbackAction.Energetic));
        TellSongStoryCommand = ReactiveCommand.CreateFromTask(TellSongStoryAsync);
        SelectCharacterCommand = ReactiveCommand.Create<CharacterProfile>(character =>
        {
            SwitchCharacter(character, persist: true);
            _ = AnnounceCharacterGreetingAsync(_lifetimeCts.Token);
        });

        // Re-apply (and switch if changed in Settings) character when settings are saved
        _characterSettingsHandler = () =>
        {
            var target = Characters.FirstOrDefault(c =>
                string.Equals(c.Id, SettingsVM.SelectedCharacterId, StringComparison.OrdinalIgnoreCase))
                ?? SelectedCharacter;
            SwitchCharacter(target);
        };
        SettingsVM.CharacterSettingsChanged += _characterSettingsHandler;
        _languageSub = SettingsVM.WhenAnyValue(x => x.SelectedLanguage)
            .Skip(1)
            .Subscribe(_ => SwitchCharacter(SelectedCharacter));
        _ttsEnabledSub = SettingsVM.WhenAnyValue(x => x.TtsEnabled)
            .Skip(1)
            .Subscribe(enabled => _djService.SetTtsEnabled(enabled));
        _speechMixSub = SettingsVM.WhenAnyValue(x => x.SpeechMixMode)
            .Subscribe(mode => _audioService.SetSpeechMixMode(mode));
        _spectrumStyleSub = SettingsVM.WhenAnyValue(x => x.SelectedSpectrumStyle)
            .Subscribe(style => SpectrumVM.SelectedStyle = style);
        _onLanguageChanged = () =>
        {
            RefreshLocalizedProgramText();
            WeatherVM.RebuildTooltips();
            // IP 自动定位（城市留空）时不会触发 WeatherCity 变更；切换语言后按新语言重取定位城市名
            if (string.IsNullOrWhiteSpace(SettingsVM.WeatherCity))
                _ = WeatherVM.RefreshWeatherAsync(SettingsVM.WeatherCity, SettingsVM.WeatherLatitude, SettingsVM.WeatherLongitude);
            UpdateSleepTimerTooltip();
            UpdateFocusModeTooltip();
            UpdateSleepTimerState();
            UpdateCanStopAfterCurrentTrack(_audioService.CurrentTrack);
            if (IsKugouLoginPromptVisible)
                KugouLoginPromptMessage = BuildKugouLoginPromptMessage();
            AiSetupPromptMessage = BuildAiSetupPromptMessage();
            RefreshWebRemoteUiState();
            UpdateWebRemoteSnapshot(immediate: true);
        };
        AppLanguage.Changed += _onLanguageChanged;
        RefreshLocalizedClockText();

        // Whisper 默认 "auto" 自动检测中英文，不再强行绑定界面语言（避免中文界面说英文歌名被强转汉字）
        if (_sttService is WhisperSttService whisper)
        {
            whisper.Language = "auto";
        }

        _trackEndedSub = _audioService.TrackEnded
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(current =>
            {
                if (current == null) return;
                MarkPodcastEpisodeCompleted(current);
                _ = HandleAutoRadioTrackEndedAsync(current);
            });

        _naturalTrackCompletedSub = (_audioService.NaturalTrackCompleted ?? Observable.Empty<Track?>())
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(completed =>
            {
                if (completed == null) return;
                // 任意循环模式（单曲/列表/上下文/电台）自然播完均结算播客进度与收听画像，防止非电台模式漏记
                MarkPodcastEpisodeCompleted(completed);
                _listeningProfile?.NotifyPlaybackEndedNaturally(completed);
            });

        _trackChangedSub = _audioService.TrackChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(track =>
            {
                // 宽松回查：插播/点播的瞬态曲与歌单内同曲（跨源）不是同一实例，
                // 直接读实例标记会让已收藏的歌显示为未收藏
                IsCurrentFavorite = track != null &&
                    (PlaylistVM.FindMatchingTrack(track) ?? track).IsFavorite;
                HasCurrentTrack = track != null;
                UpdateCanStopAfterCurrentTrack(track);
                var nextPodcastKey = track is { IsPodcastEpisode: true } &&
                                     track.ProviderMetadata.TryGetValue("episode_key", out var epKey)
                    ? epKey
                    : null;
                if (_activePodcastEpisodeKey != null &&
                    !string.Equals(_activePodcastEpisodeKey, nextPodcastKey, StringComparison.OrdinalIgnoreCase))
                {
                    _ = _podcastStorage?.FlushAsync();
                }
                _activePodcastEpisodeKey = nextPodcastKey;
                PushStationContext();
                if (track != null && (_audioService.IsPlaying || _audioService.PlaybackQueue is { Count: > 1 }))
                    TriggerRadioProgramPrefetchIfLow(track);
            });

        // 跳过判定必须与 TrackChanged 发射同步评估：经 ObserveOn 派发到 UI 线程时，
        // 新曲的进度样本可能已把旧曲样本覆盖，导致漏记跳过。判定在服务内加锁，线程安全。
        _profileTrackChangedSub = _listeningProfile == null
            ? null
            : _audioService.TrackChanged
                .Subscribe(track => _listeningProfile.NotifyTrackSwitched(track));

        // TrackChanged 也会在载入列表、删除曲目和重试音源时触发；只有真正进入播放态
        // 才能算作已播放历史，避免尚未播放的歌曲污染 DJ 的风格上下文。
        _playbackHistorySub = _audioService.StateChanged
            .Subscribe(state =>
            {
                var current = _audioService.CurrentTrack;
                if (state == PlaybackState.Playing)
                {
                    if (current != null && !current.IsLiveStream && !current.IsPodcastEpisode)
                        _recommendationService.RecordPlayedTrack(current);
                    if (current != null)
                        _listeningProfile?.NotifyPlaybackStarted(current);
                    // 口味/印象归纳不再只靠节目单推荐触发：开播时顺带检查（内部自带水位/退避/互斥，调用廉价）
                    if (_listeningProfile != null && !_lifetimeCts.IsCancellationRequested)
                    {
                        _ = _listeningProfile.RefreshDigestAsync(_lifetimeCts.Token);
                        _ = _listeningProfile.RefreshImpressionAsync(_lifetimeCts.Token);
                    }
                    // 播放历史刚更新（RecordPlayedTrack），现场快照同步刷新
                    PushStationContext();
                    if (current != null && !current.IsLiveStream && !current.IsPodcastEpisode)
                        RunOnUiThread(() => TriggerRadioProgramPrefetchIfLow(current));
                }
                else if (state == PlaybackState.Paused || state == PlaybackState.Stopped)
                {
                    if (state == PlaybackState.Paused)
                        _listeningProfile?.NotifyPlaybackPaused();
                    if (current is { IsPodcastEpisode: true })
                        _ = _podcastStorage?.FlushAsync();
                }
            });

        // 跳过判定用的进度样本与播客断点进度同步：均按曲目身份绑定
        _positionSampleSub = (_listeningProfile == null && _podcastStorage == null)
            ? null
            : _audioService.PositionChanged
                .Subscribe(position =>
                {
                    var current = _audioService.CurrentTrack;
                    if (current == null)
                        return;

                    _listeningProfile?.NotifyPositionSampled(current, position);
                    if (_podcastStorage != null &&
                        current.IsPodcastEpisode &&
                        current.ProviderMetadata.TryGetValue("episode_key", out var epKey))
                    {
                        var posMs = (long)position.TotalMilliseconds;
                        if (posMs > 0)
                        {
                            var durationMs = current.Duration > TimeSpan.Zero
                                ? (long)current.Duration.TotalMilliseconds
                                : 0L;
                            lock (current.ProviderMetadata)
                            {
                                current.ProviderMetadata["resume_ms"] = posMs.ToString(CultureInfo.InvariantCulture);
                            }
                            _ = _podcastStorage.UpdateEpisodeProgressAsync(
                                epKey, posMs, durationMs, isCompleted: false, flushImmediately: false, _lifetimeCts.Token);
                            RxApp.MainThreadScheduler.Schedule(() =>
                                PlaylistVM.SyncPodcastEpisodeProgress(epKey, posMs, isCompleted: false));
                        }
                    }
                });

        _playbackRecoverySub = _audioService.PlaybackRecoveryNotices?
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notice =>
            {
                HasPlaybackRecoveryFailure = notice.IsBlocked;
                PlaybackRecoveryMessage = notice.Message;
                if (notice.ConsecutiveFailures > 0)
                    TryShowKugouLoginPrompt(_audioService.CurrentTrack);
            });

        // 统一电台状态机：从子 VM flags 派生 CurrentState（spec §5.2）。
        // 源生成器 OAPH 契约：ToProperty 返回的 helper 必须赋给生成的
        // _currentStateHelper 字段，getter 才能读到派生值（null 回退是初始占位）
        _currentStateHelper = this.WhenAnyValue(
                x => x.ChatVM.HasFailure,
                x => x.HasPlaybackRecoveryFailure,
                x => x.ChatVM.IsSpeaking,
                x => x.PlaylistVM.IsSearching,
                x => x.ChatVM.IsProcessing,
                x => x.PlayerVM.IsPlaying,
                (chatFailure, playbackFailure, speaking, searching, processing, playing) =>
                    DeriveRadioState(chatFailure || playbackFailure, speaking, searching, processing, playing))
            .ObserveOn(RxApp.MainThreadScheduler)
            .ToProperty(this, nameof(CurrentState));

        _studioLiveSub = this.WhenAnyValue(
                x => x.CurrentState,
                x => x.ChatVM.IsListening,
                (state, listening) => state == RadioState.Speaking || listening)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(live => IsStudioLive = live);

        _winterThemeSub = SettingsVM.WhenAnyValue(x => x.SelectedAccentPalette)
            .Select(id => AccentPalettes.GetProfile(id).HasChristmasDecor)
            .DistinctUntilChanged()
            .Subscribe(isWinter => IsWinterTheme = isWinter);

        _stageDarkSub = this.WhenAnyValue(
                x => x.IsDarkMode,
                x => x.IsWinterTheme,
                (dark, winter) => dark || winter)
            .DistinctUntilChanged()
            .Subscribe(stageDark => IsStageDark = stageDark);

        // 1s 时钟推进（spec §5.5）
        _clockSub = Observable.Interval(TimeSpan.FromSeconds(1))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => DispatchClockTick());

        InitializeWebRemote(webRemoteService);
    }

    private void DispatchClockTick()
    {
        if (IsDisposed)
            return;

        if (Avalonia.Application.Current != null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyClockTick);
            return;
        }

        ApplyClockTick();
    }

    private void ApplyClockTick()
    {
        if (IsDisposed)
            return;
        Now = DateTimeOffset.Now;
        IsClockColonDim = (Now.Second & 1) == 1;
        RefreshLocalizedClockText();
    }

    internal async Task<TrackUrlResolution?> ResolveTrackUrlAsync(
        Track track,
        bool requireAlternative,
        CancellationToken cancellationToken,
        bool slowOnly = false)
    {
        string sourceId = track.SourceId ?? track.Id ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sourceId))
            return null;
        if (sourceId.StartsWith(RadioStation.SourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (requireAlternative)
                return null;

            string? streamUrl = null;
            if (track.ProviderMetadata.TryGetValue("stream_url", out var su) && !string.IsNullOrWhiteSpace(su))
                streamUrl = su;
            else if (!string.IsNullOrWhiteSpace(track.FilePath) &&
                     (track.FilePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      track.FilePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                streamUrl = track.FilePath;

            if (string.IsNullOrWhiteSpace(streamUrl) && _radioBrowserService != null)
            {
                var stationUuid = sourceId.Substring(RadioStation.SourcePrefix.Length);
                if (!stationUuid.StartsWith(RadioStation.CustomUuidPrefix, StringComparison.OrdinalIgnoreCase))
                    streamUrl = await _radioBrowserService.ResolveStationUrlAsync(stationUuid, cancellationToken);
            }

            return string.IsNullOrWhiteSpace(streamUrl)
                ? null
                : new TrackUrlResolution(streamUrl, sourceId, track.ProviderMetadata);
        }
        if (track.IsPodcastEpisode ||
            sourceId.StartsWith(PodcastFeed.SourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (requireAlternative)
                return null;

            string? audioUrl = null;
            if (track.ProviderMetadata.TryGetValue("audio_url", out var au) && !string.IsNullOrWhiteSpace(au))
                audioUrl = au;
            else if (!string.IsNullOrWhiteSpace(track.FilePath) &&
                     (track.FilePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      track.FilePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                audioUrl = track.FilePath;

            if (string.IsNullOrWhiteSpace(audioUrl) ||
                !Uri.TryCreate(audioUrl, UriKind.Absolute, out var audioUri) ||
                !await MediaUriPolicy.ValidateCustomRadioAsync(audioUri, cancellationToken))
            {
                return null;
            }

            return new TrackUrlResolution(audioUrl, sourceId, track.ProviderMetadata);
        }
        if (_musicSearchService is not IMusicSourceBroker multi)
        {
            if (requireAlternative)
                return null;

            var directUrl = await _musicSearchService.GetPlayUrlAsync(sourceId, cancellationToken);
            if (string.IsNullOrWhiteSpace(directUrl))
            {
                TryShowKugouLoginPrompt(track);
                return null;
            }
            return new TrackUrlResolution(directUrl, sourceId, track.ProviderMetadata);
        }

        var onlineTrack = new OnlineTrack
        {
            Id = sourceId,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            DurationMs = (long)track.Duration.TotalMilliseconds,
            ProviderMetadata = new Dictionary<string, string>(
                track.ProviderMetadata,
                StringComparer.OrdinalIgnoreCase)
        };

        // AudioService 的 _trackUrlResolver 委托只在刷新/恢复语境被调用（重试前刷新、
        // 播放前后台换新直链），必须 forceRefresh 绕过缓存——否则重试会拿到刚失败的陈旧 URL
        string? url;
        ResolveTrackResult? resolved = null;
        if (slowOnly)
        {
            resolved = await multi.ResolveSlowAlternativeTrackAsync(onlineTrack, cancellationToken);
            url = resolved?.Url;
        }
        else if (requireAlternative)
        {
            resolved = await multi.ResolveAlternativeTrackAsync(onlineTrack, cancellationToken);
            url = resolved?.Url;
        }
        else
        {
            resolved = await multi.ResolveTrackAsync(onlineTrack, forceRefresh: true, cancellationToken);
            url = resolved?.Url;
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            TryShowKugouLoginPrompt(track);
            return null;
        }

        return new TrackUrlResolution(
                url,
                onlineTrack.Id,
                onlineTrack.ProviderMetadata,
                resolved?.Codec,
                resolved?.BitrateKbps,
                resolved?.IsPreview ?? false,
                resolved?.Headers);
    }

    private void ToggleCurrentFavorite()
    {
        var current = _audioService.CurrentTrack;
        if (current == null || current.IsPodcastEpisode) return;

        if (!current.IsLiveStream && !PlaylistVM.Tracks.Contains(current))
            PlaylistVM.AddExternalTrack(current);

        PlaylistVM.ToggleFavoriteCommand.Execute(current).Subscribe();
        // 命令内部切换的是列表内的匹配实例（与 current 可能不是同一引用），必须从匹配实例回读
        var favorited = PlaylistVM.FindMatchingTrack(current)?.IsFavorite ?? current.IsFavorite;
        IsCurrentFavorite = favorited;

        // 收藏即"喜欢"信号（原反馈行 LIKE 已并入心形）：正向反馈同时落会话与长期画像，
        // 推荐与 DJ 聊天两条消费链都会越来越偏向这类歌。取消收藏只动歌单不回撤画像
        // （事件为唯一事实不可撤回，听感影响随半衰期自然衰减）。
        if (!favorited)
            return;

        var trackId = current.SourceId;
        if (string.IsNullOrWhiteSpace(trackId))
            trackId = current.Id;
        if (!string.IsNullOrWhiteSpace(trackId))
            _recommendationService.RecordFeedback(new UserMusicFeedback
            {
                TrackId = trackId,
                Title = current.Title,
                Artist = current.Artist,
                Action = MusicFeedbackAction.Like
            });
        _listeningProfile?.RecordEvent(new ListeningEventData
        {
            Type = ListeningEventType.Like,
            Title = current.Title,
            Artist = current.Artist,
            SourceId = trackId ?? string.Empty
        });
        // 收藏不再刷聊天气泡（2026-10-22 用户反馈：模板文案每点必现、非 DJ 台词）——
        // 心形点亮/熄灭（强调绿）即即时反馈，与 NOPE 切歌/SIM 重排这类"结果不可见"的动作不同
    }

    internal void SetCurrentFavoriteFromDj(bool targetFavorite)
    {
        var current = _audioService.CurrentTrack;
        if (current == null || current.IsPodcastEpisode) return;
        if (IsCurrentFavorite == targetFavorite) return;
        ToggleCurrentFavorite();
    }

    internal void SetTrackFavoriteFromDj(Track track, bool targetFavorite)
    {
        if (track == null || track.IsPodcastEpisode) return;
        if (_audioService.CurrentTrack != null && TrackComparer.IsSameTrack(_audioService.CurrentTrack, track))
        {
            SetCurrentFavoriteFromDj(targetFavorite);
            return;
        }
        var matched = PlaylistVM.FindMatchingTrack(track) ?? track;
        if (matched.IsFavorite == targetFavorite) return;
        if (targetFavorite && !matched.IsLiveStream && !PlaylistVM.Tracks.Contains(matched))
            PlaylistVM.AddExternalTrack(matched);
        PlaylistVM.ToggleFavoriteCommand.Execute(matched).Subscribe();
    }

    internal void SetLyricsModeFromDj(bool show)
    {
        if (IsLyricsMode != show)
            IsLyricsMode = show;
        if (SettingsVM.ShowLyricsInStage != show)
            SettingsVM.ShowLyricsInStage = show;
        SettingsVM.RequestUiStateSave();
    }

    internal void SetCompactModeFromDj(bool compact)
    {
        if (IsCompactMode != compact)
            ToggleCompactMode();
    }

    internal void SwitchCharacterFromDj(CharacterProfile character)
    {
        SwitchCharacter(character, persist: true);
    }

    private void OpenLibraryTab(int tabIndex)
    {
        CloseTransientOverlays();
        PlaylistVM.TabIndex = tabIndex;
        IsLibraryOpen = true;
    }

    private void OpenSearchOverlay()
    {
        CloseTransientOverlays();
        IsSearchOpen = true;
    }

    private void OpenMusicAccountSettings()
    {
        DismissKugouLoginPrompt();
        CloseTransientOverlays();
        SettingsVM.TabIndex = 1;
        IsSettingsOpen = true;
    }

    private void DismissKugouLoginPrompt()
        => IsKugouLoginPromptVisible = false;

    // 状态栏「免费开启」横幅：打开设置并落在 AI 服务页（向导卡片就在该页顶部）
    private void OpenAiSetup()
    {
        CloseTransientOverlays();
        SettingsVM.TabIndex = 0;
        IsSettingsOpen = true;
    }

    private void DismissAiSetupPrompt()
    {
        SettingsVM.AiSetupPromptDismissed = true;
        SettingsVM.RequestUiStateSave();
    }

    private void OpenAiSetupFromChat()
    {
        if (IsDisposed)
            return;
        RunOnUiThread(OpenAiSetup);
    }

    private static string BuildAiSetupPromptMessage()
        => AppLanguage.T("AI 功能未开启，可免费启用", "AI features are off — enable for free");

    internal void TryShowKugouLoginPrompt(Track? failedTrack)
    {
        if (IsDisposed || !SettingsVM.HasExperimentalProviders)
            return;

        if (_accountStore == null || !string.IsNullOrEmpty(_accountStore.KugouCookie))
            return;

        if (!SettingsVM.IsKugouProviderEnabled)
            return;

        if (failedTrack != null &&
            (failedTrack.IsLiveStream ||
             failedTrack.IsPodcastEpisode ||
             (string.IsNullOrWhiteSpace(failedTrack.SourceId) && !string.IsNullOrWhiteSpace(failedTrack.FilePath))))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _kugouLoginPromptShownThisSession, 1, 0) != 0)
            return;

        RunOnUiThread(() =>
        {
            if (!string.IsNullOrEmpty(_accountStore?.KugouCookie))
                return;

            KugouLoginPromptMessage = BuildKugouLoginPromptMessage();
            IsKugouLoginPromptVisible = true;
        });
    }

    private static string BuildKugouLoginPromptMessage()
        => AppLanguage.T(
            "部分曲目受版权限制已跳过；扫码登录酷狗（免费账号即可）可扩充曲库",
            "Some tracks were skipped due to rights; sign in to Kugou (free account works) to expand playback");

    private void RunOnUiThread(Action action)
    {
        if (IsDisposed)
            return;

        if (Avalonia.Application.Current != null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsDisposed)
                    action();
            });
            return;
        }

        action();
    }

    private async Task OpenProgramAsync()
    {
        OpenLibraryTab(3);
        if (!HasCurrentRadioProgram)
            await LoadProgramAsync(force: false);
    }

    private async Task LoadProgramAsync(bool force, string? intentKey = null)
    {
        if (IsDisposed || (!force && HasCurrentRadioProgram))
            return;

        var gateAcquired = false;
        try
        {
            await _programLoadGate.WaitAsync(_lifetimeCts.Token);
            gateAcquired = true;

            if (IsDisposed || (!force && HasCurrentRadioProgram))
                return;

            IsProgramLoading = true;
            ProgramStatusText = AppLanguage.T("DJ 正在编排节目单…", "The DJ is curating your program...");
            var request = CreateRecommendationRequest(_audioService.CurrentTrack, intentKey);
            var program = _recommendationService is RecommendationService recommendationService
                ? await recommendationService.CreateProgramAsync(request, _lifetimeCts.Token)
                : await _recommendationService.CreateProgramAsync(request).WaitAsync(_lifetimeCts.Token);
            UpdateCurrentProgram(program);
            ProgramStatusText = HasCurrentRadioProgram
                ? string.Empty
                : AppLanguage.T("暂时没有找到可播放的候选歌曲，请稍后重新编排。", "No playable candidates were found. Try refreshing the program later.");
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested || IsDisposed)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load radio program");
            ProgramStatusText = AppLanguage.T("节目单生成失败，请检查 AI 与音源连接后重试。", "Program generation failed. Check the AI and music source connections and try again.");
        }
        finally
        {
            if (gateAcquired)
            {
                IsProgramLoading = false;
                _programLoadGate.Release();
            }
        }
    }

    private void PlayProgramTrack(RecommendedTrack item)
    {
        if (IsDisposed || item is not { IsPlayable: true } || string.IsNullOrWhiteSpace(item.Track.FilePath))
            return;

        // 节目单点播 = 插播单曲（瞬态，不写主歌单不落盘）：同曲已在歌单时复用既有实例，
        // 曲终回归电台推荐链
        _audioService.PlayOneShot(item.Track, AppLanguage.T("节目单", "Program"));
    }

    private RecommendationRequest CreateRecommendationRequest(
        Track? current,
        string? intentKey = null,
        IReadOnlyList<Track>? additionalExcluded = null)
    {
        var recentlyPlayed = GetRecentlyPlayedSnapshot();
        var excluded = additionalExcluded is { Count: > 0 }
            ? recentlyPlayed.Concat(additionalExcluded).ToList()
            : recentlyPlayed;
        intentKey ??= RecommendationIntentKeys.ContinueStation;
        return new RecommendationRequest
        {
            UserIntentKey = intentKey,
            UserIntent = intentKey == RecommendationIntentKeys.SimilarToCurrent
                ? AppLanguage.T("与当前歌曲气质相近", "similar in vibe to the current track")
                : string.Empty,
            CurrentTrack = current,
            Favorites = PlaylistVM.Favorites.ToList(),
            Playlist = PlaylistVM.Tracks.ToList(),
            RecentlyPlayed = recentlyPlayed,
            ExcludedTracks = excluded
        };
    }

    private List<Track> GetRecentlyPlayedSnapshot()
        => _recommendationService.RecentlyPlayed?.ToList() ?? new List<Track>();

    private void UpdateCurrentProgram(RadioProgram? program)
    {
        // 服务侧持有的节目单可能停留在旧语言（语言切换只重译了 VM 副本），
        // 进入 VM 前按当前语言统一重译，避免旧语言节目单经自动续播回灌并触发错误语言的 DJ 开场白
        if (program != null)
            RecommendationService.ApplyLocalization(program);
        // 引用门控：自动续播每首都会回灌服务侧当前节目单，只有真正新生成的那份才触发台呼
        var isNewProgram = program != null && !ReferenceEquals(program, CurrentRadioProgram);
        CurrentRadioProgram = program;
        HasCurrentRadioProgram = program?.Tracks.Any(track => track.IsPlayable) == true;
        if (isNewProgram && HasCurrentRadioProgram)
            _audioService.PlayRadioSoundFx(RadioFxKind.StationChime);
    }

    private void RefreshLocalizedProgramText()
    {
        RefreshLocalizedClockText();
        if (CurrentRadioProgram != null)
        {
            RecommendationService.ApplyLocalization(CurrentRadioProgram);
            // 链式绑定与 ItemsSource 都会对"同实例"短路，就地改字段不会重绘；
            // 换一份新 RadioProgram/新列表让标题与行容器整体重绑（RecommendedTrack 无 INPC）。
            CurrentRadioProgram = new RadioProgram
            {
                Title = CurrentRadioProgram.Title,
                Context = CurrentRadioProgram.Context,
                DjOpening = CurrentRadioProgram.DjOpening,
                Tracks = CurrentRadioProgram.Tracks
                    .Select(item => new RecommendedTrack
                    {
                        Track = item.Track,
                        Reason = item.Reason,
                        Tags = item.Tags.ToList(),
                        Score = item.Score,
                        Source = item.Source,
                        IsPlayable = item.IsPlayable,
                        PlayUrl = item.PlayUrl
                    })
                    .ToList()
            };
            foreach (var item in CurrentRadioProgram.Tracks)
                item.Track.RefreshLocalization();
        }

        ProgramStatusText = IsProgramLoading
            ? AppLanguage.T("DJ 正在编排节目单…", "The DJ is curating your program...")
            : HasCurrentRadioProgram
                ? string.Empty
                : IsProgramFailureText(ProgramStatusText)
                    ? AppLanguage.T("节目单生成失败，请检查 AI 与音源连接后重试。", "Program generation failed. Check the AI and music source connections and try again.")
                    : IsProgramEmptyText(ProgramStatusText)
                        ? AppLanguage.T("暂时没有找到可播放的候选歌曲，请稍后重新编排。", "No playable candidates were found. Try refreshing the program later.")
                        : AppLanguage.T(
                            "打开节目单时，DJ 会按当前收听风格生成下一组候选歌曲。",
                            "Open Program and the DJ will curate the next set from your current listening style.");
    }

    private void RefreshLocalizedClockText()
    {
        var culture = CultureInfo.GetCultureInfo(AppLanguage.Current == "en" ? "en-US" : "zh-CN");
        LocalizedDayOfWeek = Now.ToString("dddd", culture);
        LocalizedDate = Now.ToString("dd-MMM-yyyy", culture);
    }

    private static bool IsProgramFailureText(string value)
        => value.StartsWith("节目单生成失败", StringComparison.Ordinal) ||
           value.StartsWith("Program generation failed", StringComparison.OrdinalIgnoreCase);

    private static bool IsProgramEmptyText(string value)
        => value.StartsWith("暂时没有找到可播放", StringComparison.Ordinal) ||
           value.StartsWith("No playable candidates", StringComparison.OrdinalIgnoreCase);

    // 空闲引导（反馈行与 STORY 共用）：静默早退会被当成"按钮无效"
    private static string NoTrackGuidanceText => AppLanguage.T(
        "现在没有在播的歌，先点一首或让我开个台吧。",
        "Nothing is playing yet — pick a song or ask me to start the station.");

    private async Task TellSongStoryAsync()
    {
        if (IsDisposed)
            return;

        var current = _audioService.CurrentTrack;
        if (current == null)
        {
            ChatVM.AddAssistantMessage(NoTrackGuidanceText);
            return;
        }
        var story = await _djService.GenerateSongStoryAsync(current, _lifetimeCts.Token);
        if (IsDisposed)
            return;

        if (story.Lines.Count == 0)
        {
            // LLM 失败/未配置时静默返回同样会被当成"按钮无效"
            ChatVM.AddAssistantMessage(AppLanguage.T(
                "这首的故事暂时没组织好，稍后再试试。",
                "Couldn't piece together a story for this one — try again in a bit."));
            return;
        }
        var joined = string.Join(" ", story.Lines.Select(l => l.Text));
        ChatVM.AddAssistantMessage(joined);
        await SpeakDjTextAsync(joined);
    }

    private void MarkPodcastEpisodeCompleted(Track track)
    {
        if (!track.IsPodcastEpisode ||
            !track.ProviderMetadata.TryGetValue("episode_key", out var epKey))
        {
            return;
        }

        lock (track.ProviderMetadata)
        {
            track.ProviderMetadata["resume_ms"] = "0";
        }
        _ = _podcastStorage?.UpdateEpisodeProgressAsync(
            epKey, 0, (long)track.Duration.TotalMilliseconds, isCompleted: true, flushImmediately: true, _lifetimeCts.Token);
        PlaylistVM.SyncPodcastEpisodeProgress(epKey, 0, isCompleted: true);
    }

    private void OnPodcastDigestRequested(PodcastEpisode episode)
        => _ = DigestPodcastEpisodeAsync(episode);

    internal async Task DigestPodcastEpisodeAsync(PodcastEpisode episode)
    {
        if (IsDisposed || episode == null)
            return;

        var hasShownotes = !string.IsNullOrWhiteSpace(episode.Summary);
        var transcript = episode.TranscriptExcerpt;
        var canTranscribe = !hasShownotes
            && string.IsNullOrWhiteSpace(transcript)
            && _podcastTranscriptionService != null
            && !string.IsNullOrWhiteSpace(episode.AudioUrl);

        if (!hasShownotes && string.IsNullOrWhiteSpace(transcript) && !canTranscribe)
        {
            ChatVM.AddAssistantMessage(AppLanguage.Get("S_PodcastNoShownotes"));
            return;
        }

        _podcastDigestCts?.Cancel();
        _podcastDigestCts?.Dispose();
        var digestCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _podcastDigestCts = digestCts;

        _digestingEpisodeKey = episode.EpisodeKey;
        episode.IsDigesting = true;
        UpdateWebRemoteSnapshot(immediate: true);
        try
        {
            if (canTranscribe)
            {
                episode.IsTranscribing = true;
                try
                {
                    var feedLang = PlaylistVM.PodcastFeeds
                        .FirstOrDefault(f => string.Equals(f.RssUrl, episode.FeedUrl, StringComparison.OrdinalIgnoreCase))
                        ?.Language;
                    transcript = await _podcastTranscriptionService!.TranscribeExcerptAsync(
                        episode,
                        feedLang,
                        digestCts.Token);
                }
                finally
                {
                    episode.IsTranscribing = false;
                }

                if (IsDisposed || digestCts.IsCancellationRequested)
                    return;

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    ChatVM.AddAssistantMessage(AppLanguage.Get("S_PodcastTranscribeFailed"));
                    return;
                }

                episode.TranscriptExcerpt = transcript;
            }

            var script = hasShownotes
                ? await _djService.GeneratePodcastDigestAsync(episode, digestCts.Token)
                : await _djService.GeneratePodcastDigestAsync(episode, transcript, digestCts.Token);
            if (IsDisposed || digestCts.IsCancellationRequested)
                return;

            if (string.IsNullOrWhiteSpace(script.Text))
            {
                ChatVM.AddAssistantMessage(AppLanguage.Get(hasShownotes ? "S_PodcastNoShownotes" : "S_PodcastTranscribeFailed"));
                return;
            }

            ChatVM.AddAssistantMessage(script.Text);
            DjVisualCue?.Invoke(script.Expression, script.Motion);
            await SpeakDjTextAsync(script.Text);
        }
        catch (OperationCanceledException) when (digestCts.IsCancellationRequested || _lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Podcast digest failed for {Title}", episode.Title);
        }
        finally
        {
            episode.IsTranscribing = false;
            episode.IsDigesting = false;
            if (string.Equals(_digestingEpisodeKey, episode.EpisodeKey, StringComparison.OrdinalIgnoreCase))
            {
                _digestingEpisodeKey = string.Empty;
                UpdateWebRemoteSnapshot(immediate: true);
            }
        }
    }

    private void RecordCurrentTrackFeedback(MusicFeedbackAction action)
    {
        var current = _audioService.CurrentTrack;
        var trackId = current?.SourceId;
        if (string.IsNullOrWhiteSpace(trackId))
            trackId = current?.Id;
        if (string.IsNullOrWhiteSpace(trackId))
        {
            ChatVM.AddAssistantMessage(NoTrackGuidanceText);
            return;
        }

        _recommendationService.RecordFeedback(new UserMusicFeedback
        {
            TrackId = trackId,
            Title = current?.Title ?? string.Empty,
            Artist = current?.Artist ?? string.Empty,
            Action = action
        });

        // 长期画像同步记录同一信号（Calmer/Energetic 事件本身即 mood 信号，不另记 MoodSet）
        if (current != null && _listeningProfile != null)
        {
            var profileType = action switch
            {
                MusicFeedbackAction.Dislike => ListeningEventType.Dislike,
                MusicFeedbackAction.Similar => ListeningEventType.Similar,
                MusicFeedbackAction.Calmer => ListeningEventType.Calmer,
                MusicFeedbackAction.Energetic => ListeningEventType.Energetic,
                _ => (ListeningEventType?)null,
            };
            if (profileType.HasValue)
                _listeningProfile.RecordEvent(new ListeningEventData
                {
                    Type = profileType.Value,
                    Title = current.Title,
                    Artist = current.Artist,
                    SourceId = trackId,
                });
        }

        // CALM/FIRE 同步切换会话级氛围偏好（内部作废旧节目单缓存），让按钮立即影响下一首推荐
        if (action == MusicFeedbackAction.Calmer)
            _recommendationService.SetMoodBias("calm");
        else if (action == MusicFeedbackAction.Energetic)
            _recommendationService.SetMoodBias("energetic");

        // NOPE / CALM / FIRE 立即切歌：
        // - NOPE：没人会把不喜欢的歌听完；
        // - CALM / FIRE（"换安静一点" / "换燃一点"）：用户嫌当前曲目氛围不对，期望马上换歌而非听完当前曲目。
        // 单曲列表下 Next 会绕回重播本曲，切不动就只记录不切。
        // CALM/FIRE 只在电台模式立即切：Next 经推荐回调按新氛围取曲；列表/单曲模式下 Next
        // 只会顺延歌单下一首（与氛围无关），切了反而答非所问，只记偏好不切
        var wantsImmediateSwitch = action == MusicFeedbackAction.Dislike
            || (action is MusicFeedbackAction.Calmer or MusicFeedbackAction.Energetic
                && _audioService.RepeatMode == "radio");
        var skipRequested = wantsImmediateSwitch && CanSkipAwayFromCurrentTrack();
        if (skipRequested)
            _audioService.Next();

        // SIM 立即以当前歌为锚重排节目单（不打断在播曲目，歌单模式只更新节目单 tab）
        if (action == MusicFeedbackAction.Similar)
            _ = LoadProgramAsync(force: true, intentKey: RecommendationIntentKeys.SimilarToCurrent);

        // 每个动作给一句即时可见回应
        var ack = action switch
        {
            MusicFeedbackAction.Dislike => skipRequested
                ? AppLanguage.T(
                    "收到，这就跳过，本轮不再安排它。",
                    "Got it — skipping it now; benched for this session.")
                : AppLanguage.T(
                    "收到，本轮不再安排它。",
                    "Got it — benched for this session."),
            MusicFeedbackAction.Similar => AppLanguage.T(
                "收到，正在以这首为锚重新编排接下来的节目单。",
                "Got it — re-curating the upcoming program around this track."),
            MusicFeedbackAction.Calmer => skipRequested
                ? AppLanguage.T(
                    "好，这就换一首舒缓一点的。",
                    "Sure — switching to something calmer now.")
                : AppLanguage.T(
                    "好，接下来把氛围调得舒缓一点。",
                    "Sure — easing the vibe down from here."),
            MusicFeedbackAction.Energetic => skipRequested
                ? AppLanguage.T(
                    "收到，这就换一首燃一点的。",
                    "Got it — switching to something more energetic now.")
                : AppLanguage.T(
                    "收到，接下来往燃一点的方向调。",
                    "Got it — turning the energy up from here."),
            _ => string.Empty,
        };
        if (!string.IsNullOrEmpty(ack))
            ChatVM.AddAssistantMessage(ack);
    }

    /// <summary>
    /// NOPE 切歌前置判定：电台模式经推荐回调取曲（Dislike 已落会话避开）永远切得动；
    /// 列表模式下队列里除当前曲外还有别的曲目才切——单曲绕回会重播刚拉黑的歌。
    /// </summary>
    private bool CanSkipAwayFromCurrentTrack()
    {
        if (_audioService.RepeatMode == "radio")
            return true;

        var current = _audioService.CurrentTrack;
        return _audioService.Playlist.Any(track => !IsSameTrackIdentity(track, current));
    }

    private void SwitchCharacter(CharacterProfile character, bool persist = false)
    {
        if (character == null) return;
        SelectedCharacter = character;
        IsCharacterPickerOpen = false;

        if (persist && !string.Equals(SettingsVM.SelectedCharacterId, character.Id, StringComparison.OrdinalIgnoreCase))
        {
            SettingsVM.SelectedCharacterId = character.Id;
            if (!IsSettingsOpen)
                SettingsVM.SelectedCharacter = character;
            SettingsVM.RequestUiStateSave();
        }

        // Apply per-character overrides from settings if available
        var ov = character.IsCustom ? null : SettingsVM.GetOverride(character.Id);
        var voiceId = SettingsVM.ResolveEffectiveVoiceId(character);
        var personality = ov?.Personality ?? character.PersonalityPrompt;
        var prosody = character.IsCustom
            ? (PitchHz: character.TtsConfig?.EdgePitchHz ?? 0, RatePct: character.TtsConfig?.EdgeRatePct ?? 0)
            : SettingsVM.GetVoiceProsodyOverride(character.Id);

        _djService.Initialize(new DJProfile
        {
            Id = character.Id,
            Name = character.DisplayName,
            Description = character.Description,
            VoiceId = voiceId,
            TtsEnabled = SettingsVM.TtsEnabled,
            SystemPrompt = personality,
            Language = SettingsVM.SelectedLanguage,
            TtsConfig = character.IsCustom ? character.TtsConfig?.Clone() : null,
            EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(prosody.PitchHz),
            EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(prosody.RatePct)
        });

        Log.Information("Switched to character: {Name} (voice: {Voice})", character.DisplayName, voiceId);
    }

    // Parameterless ctor for designer/testing only; production uses DI with shared HttpClient singleton
    public MainWindowViewModel() : this(
        new AudioService(),
        new DJService(new LLMService(new System.Net.Http.HttpClient()), new EdgeTtsService(new System.Net.Http.HttpClient())),
        new LLMService(new System.Net.Http.HttpClient()),
        new WindowsSecureStorage(),
        new MusicSourceBroker(new System.Net.Http.HttpClient()),
        new WhisperSttService(),
        PlaylistViewModel.DefaultPlaylistFile,
        SettingsViewModel.DefaultSettingsFile)
    {
    }

    public async System.Threading.Tasks.Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await LoadLocalStateAsync(cancellationToken);
        await StartSessionAsync(cancellationToken);
    }

    /// <summary>本地状态恢复：设置/歌单/主题/简洁模式/角色，纯本地读取不依赖网络，先于音乐代理执行。</summary>
    public async System.Threading.Tasks.Task LoadLocalStateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;

        await SettingsVM.LoadAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;

        await PlaylistVM.LoadAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;

        if (_localLibrary != null)
        {
            await _localLibrary.LoadAsync(cancellationToken);
            // 补录 playlist.json 中尚未进入索引的本地文件；已有曲库时也不能漏掉旧导入项。
            var missingFiles = PlaylistVM.Tracks
                .Where(track => string.IsNullOrWhiteSpace(track.SourceId) &&
                                !string.IsNullOrWhiteSpace(track.FilePath) &&
                                System.IO.File.Exists(track.FilePath) &&
                                !_localLibrary.ContainsFile(track.FilePath))
                .Select(track => track.FilePath)
                .ToArray();
            if (missingFiles.Length > 0)
                await _localLibrary.AddFilesAsync(missingFiles, cancellationToken);
        }

        // 长期收听画像：本地文件读取失败按空画像运行，不阻塞启动；
        // 开关初值在 settings 加载完成后推送（DI 构造顺序不保证 settings 先就绪）
        if (_listeningProfile != null)
        {
            await _listeningProfile.LoadAsync(cancellationToken);
            _listeningProfile.Enabled = SettingsVM.ListenerProfileEnabled;
        }

        // 天气取数：设置页有城市时经城市订阅自动触发，这里只补 IP 定位路径的首次取数
        if (string.IsNullOrWhiteSpace(SettingsVM.WeatherCity))
            _ = WeatherVM.RefreshWeatherAsync(SettingsVM.WeatherCity);

        IsDarkMode = SettingsVM.IsDarkMode;
        // 启动恢复配色主题：与深浅模式同点落位（LoadCoreAsync 赋值被 _loadingAccentPalette
        // 屏蔽不会自动 Apply，这里统一补一次）
        AccentPalettes.Apply(Avalonia.Application.Current, SettingsVM.SelectedAccentPalette);
        // 启动时恢复上次的窗口模式（简洁/标准）与歌词模式
        IsCompactMode = SettingsVM.StartInCompactMode;
        IsLyricsMode = SettingsVM.ShowLyricsInStage;
        // Apply initial character (restore persisted selection, fallback to default Lumen)
        var restoredCharacter = Characters.FirstOrDefault(c =>
            string.Equals(c.Id, SettingsVM.SelectedCharacterId, StringComparison.OrdinalIgnoreCase))
            ?? Characters[0];
        SwitchCharacter(restoredCharacter);
        _audioService.SetSpeechMixMode(SettingsVM.SpeechMixMode);

        _sleepTimerService.CloseAppOnExpiry = SettingsVM.SleepTimerCloseApp;
        SleepTimerCloseAppOnExpiry = SettingsVM.SleepTimerCloseApp;
        _audioService.SetPlaybackRate(SettingsVM.PodcastPlaybackRate);
        PlayerVM.SyncPlaybackRateFromService();
        _audioService.SetRepeatMode(SettingsVM.RepeatMode);
        _audioService.SetShuffle(SettingsVM.IsShuffled);
        PlayerVM.SyncPlaybackModesFromService();
        await RestoreWebRemoteAfterLoadAsync(cancellationToken);
    }

    /// <summary>会话开场：账号状态刷新、欢迎语与开播推荐，依赖音源代理就绪。</summary>
    public async System.Threading.Tasks.Task StartSessionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;

        // 账号昵称刷新（网易/酷狗数次网络往返）与开台欢迎语并行执行，不阻塞欢迎语出场
        var accountRefreshTask = SettingsVM.RefreshAccountStatusAsync();

        // 在线曲目 v2 歌单不再持久化临时直链：播放前由 AudioService 懒解析，
        // 启动无需批量刷新 URL，避免可播前的额外等待
        await AnnounceWelcomeAsync(cancellationToken);
        await accountRefreshTask;
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed)
            return;
    }

    private void ToggleCompactMode()
    {
        IsCompactMode = !IsCompactMode;
        if (IsCompactMode)
            CloseOverlays();

        // 记住窗口模式，下次启动直接进入上次模式（复用主题切换的保存链路）
        SettingsVM.StartInCompactMode = IsCompactMode;
        SettingsVM.RequestUiStateSave();
    }

    private void ToggleLyricsMode()
    {
        IsLyricsMode = !IsLyricsMode;
        // 与简洁模式同款记忆链路：时钟舞台与歌词视图的偏好跨启动保留
        SettingsVM.ShowLyricsInStage = IsLyricsMode;
        SettingsVM.RequestUiStateSave();
    }

    /// <summary>舞台频谱点击：循环全部频谱样式（与设置页下拉同源），走 UI 状态保存链路持久化。</summary>
    private void CycleSpectrumStyle()
    {
        var styles = SettingsVM.SpectrumStyles;
        var current = styles.FindIndex(s => string.Equals(s.Id, SettingsVM.SelectedSpectrumStyle, StringComparison.OrdinalIgnoreCase));
        SettingsVM.SelectedSpectrumStyle = styles[(current + 1) % styles.Count].Id;
        SettingsVM.RequestUiStateSave();
    }

    private void CloseTransientOverlays()
    {
        IsSettingsOpen = false;
        IsLibraryOpen = false;
        IsSearchOpen = false;
        IsCharacterPickerOpen = false;
    }

    public void CloseOverlays()
    {
        CloseTransientOverlays();
        IsCloseConfirmOpen = false;
    }

    private async System.Threading.Tasks.Task AnnounceEmptyLibraryAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed || cancellationToken.IsCancellationRequested)
            return;

        var text = AppLanguage.T(
            "歌单还是空的。告诉我今天的心情，或者搜一首歌，我来帮你开台。",
            "No tracks yet. Tell me a mood or search a song, and I'll build today's station.");

        ChatVM.AddAssistantMessage(text);

        await SpeakDjTextAsync(text, cancellationToken);
        if (!IsDisposed && !cancellationToken.IsCancellationRequested &&
            PlaylistVM.Tracks.Count > 0 && !_audioService.IsPlaying)
            _audioService.Play();
    }

    /// <summary>开台欢迎语 LLM 生成预算：与首曲推荐预取并行执行，超时立即回退分角色兜底文案。</summary>
    private static readonly TimeSpan StartupWelcomeBudget = TimeSpan.FromSeconds(4);

    private async System.Threading.Tasks.Task AnnounceWelcomeAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed || cancellationToken.IsCancellationRequested)
            return;

        // 本地音源代理启动期间窗口已可交互：若用户已自行开播或已与 DJ 产生对话/反馈气泡，
        // 说明会话早已进入使用态，让位跳过开台欢迎语，避免在用户交互后马后炮重念欢迎词
        if (_audioService.IsPlaying || ChatVM.Messages.Count > 0)
            return;

        // 开台即播 DJ 推荐新歌：推荐搜索与欢迎语生成/TTS 并行，说完衔接介绍词开播。
        // LoadTracks(selectFirst: false) 后 CurrentTrack 为 null（未播放待机态），以它为开台基线：
        // staleness 守卫按"基线未被用户换掉"判定；预取挂独立 linked CTS 且延迟节目单播报副作用，
        // 避免预取先于欢迎语完成时向 ChatVM 写入开场白而误触发下方的用户交互让位检查
        var isEmptyPlaylist = PlaylistVM.Tracks.Count == 0;
        var initialCharacterId = SelectedCharacter.Id;
        var baseline = isEmptyPlaylist ? null : _audioService.CurrentTrack;
        using var prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var prefetched = GetRecommendedTrackAsync(baseline, prefetchCts.Token, deferProgramAnnouncement: true);

        var text = await ResolveStationWelcomeTextAsync(cancellationToken);

        // 等待 LLM 欢迎语期间用户可能已手动点歌、发起聊天或切换主播，再次让位并取消预取
        if (IsDisposed || cancellationToken.IsCancellationRequested || _audioService.IsPlaying ||
            ChatVM.Messages.Count > 0 || !string.Equals(SelectedCharacter.Id, initialCharacterId, StringComparison.OrdinalIgnoreCase))
        {
            prefetchCts.Cancel();
            return;
        }

        ChatVM.AddAssistantMessage(text);
        DjVisualCue?.Invoke("smile", "wave");

        await SpeakDjTextAsync(text, cancellationToken);
        if (IsDisposed || cancellationToken.IsCancellationRequested)
        {
            prefetchCts.Cancel();
            return;
        }

        var played = await StartStationPlaybackAsync(baseline, prefetched, prefetchCts, cancellationToken);
        if (isEmptyPlaylist && !played && !IsDisposed && !cancellationToken.IsCancellationRequested)
            await AnnounceEmptyLibraryAsync(cancellationToken);
    }

    private async System.Threading.Tasks.Task<string> ResolveStationWelcomeTextAsync(CancellationToken cancellationToken)
    {
        var character = SelectedCharacter;
        if (_djService.IsLlmConfigured)
        {
            try
            {
                using var welcomeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                welcomeCts.CancelAfter(StartupWelcomeBudget);
                var generated = await _djService.GenerateStationWelcomeAsync(welcomeCts.Token);
                if (!string.IsNullOrWhiteSpace(generated))
                    return generated.Trim();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                Log.Information("Startup welcome LLM generation exceeded {Budget:F0}s budget, falling back to character template",
                    StartupWelcomeBudget.TotalSeconds);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Startup welcome LLM generation failed, falling back to character template");
            }
        }

        return BuildFallbackWelcomeText(character, DateTime.Now);
    }

    internal static string BuildFallbackWelcomeText(CharacterProfile character, DateTime now)
    {
        var timeBand = DJService.GetTimeBand(now.Hour);
        var greetingZh = timeBand switch
        {
            0 => "早安",
            1 => "上午好",
            2 => "午后好",
            3 => "傍晚好",
            4 => "晚上好",
            _ => "夜深了"
        };
        var greetingEn = timeBand switch
        {
            0 or 1 => "Good morning",
            2 => "Good afternoon",
            3 or 4 => "Good evening",
            _ => "Late night already"
        };

        return character.Id switch
        {
            "haru" => AppLanguage.T(
                $"{greetingZh}！这里是 Lumen，电台已经上线啦。先深呼吸一下，今天的好心情交给音乐来点亮。",
                $"{greetingEn}! This is Lumen, and the station is live. Take a breath — let's brighten up the day with some great music."),
            "hiyori" => AppLanguage.T(
                $"{greetingZh}，我是 Aster。电台已经轻声上线，不急不躁，我在这里陪你慢慢听歌。",
                $"{greetingEn}, this is Aster. The station is softly on air — no rush at all, I'm here to keep you company."),
            "mao" => AppLanguage.T(
                $"{greetingZh}，这里是 Noir。频道已接通，话不多说，直接把耳朵留给挑好的声音。",
                $"{greetingEn}. Noir here. The channel is live — less talk, more carefully chosen sound."),
            "mark" => AppLanguage.T(
                $"{greetingZh}，老朋友！我是 Atlas，电台开张了。先歇会儿，下一首放什么包在我身上。",
                $"{greetingEn}, friend! Atlas on the mic — the station is open. Kick back and leave the next track to me."),
            "natori" => AppLanguage.T(
                $"{greetingZh}，我是 Sonnet。电台已经上线，无论此刻你在忙什么，我都认真陪你听一会儿歌。",
                $"{greetingEn}, I'm Sonnet. The station is live — whatever you're up to right now, I'm right here with you and the music."),
            "ren" => AppLanguage.T(
                $"{greetingZh}，这里是 Vega，频道正式上线。把音量推上去一点，我们直接开播。",
                $"{greetingEn}, Vega here — channel's live. Turn it up a notch, we're getting straight into the music."),
            _ => AppLanguage.T(
                $"{greetingZh}，这里是 {character.DisplayName}，电台已经上线。我会陪你听一会儿歌，也会按今天的心情帮你找下一首。",
                $"{greetingEn}, this is {character.DisplayName}. The station is online — I'll keep you company and tune the music to your mood.")
        };
    }

    /// <summary>开台推荐预取预算：欢迎语 TTS 已并行消化大半，超时不再等待，交给歌单轮换先出声。</summary>
    private static readonly TimeSpan StartupRecommendationBudget = TimeSpan.FromSeconds(15);

    /// <summary>开台播放：消费欢迎语期间预取的推荐并播放 DJ 挑的新歌；
    /// 推荐超预算或失败时沿 歌单轮换→歌单第 1 首 阶梯回退，保证开台总能出声。
    /// 返回是否真的开播（空歌单链路据此决定是否回落引导文案）。</summary>
    private async System.Threading.Tasks.Task<bool> StartStationPlaybackAsync(
        Track? baselineTrack,
        System.Threading.Tasks.Task<Track?> prefetchedRecommendation,
        CancellationTokenSource prefetchCts,
        CancellationToken cancellationToken)
    {
        // 用户已在播（如欢迎语前自己点了歌）：开台链让位不抢播，预取一并作废
        if (_audioService.IsPlaying)
        {
            prefetchCts.Cancel();
            return false;
        }

        var played = false;
        try
        {
            Track? recommended = null;
            try
            {
                recommended = await prefetchedRecommendation.WaitAsync(StartupRecommendationBudget);
            }
            catch (TimeoutException)
            {
                prefetchCts.Cancel();
                Log.Information(
                    "Startup recommendation exceeded {Budget:F0}s budget, falling back to playlist rotation",
                    StartupRecommendationBudget.TotalSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 预取自身 fault（真实服务几乎不可能）：留痕后照常走轮换阶梯
                Log.Warning(ex, "Startup recommendation prefetch failed");
            }

            if (recommended != null && !IsDisposed && !cancellationToken.IsCancellationRequested &&
                !_audioService.IsPlaying && IsSameTrack(_audioService.CurrentTrack, baselineTrack) &&
                _recommendationService.CurrentProgram?.Tracks.Any(t => t.IsPlayable) == true)
            {
                PublishCurrentProgramIfChanged();
            }

            // 开台必开口：stationOpening 标记走"第一首歌"开场并豁免静默节奏
            played = recommended != null && await PlayWithFreshRecommendation(baselineTrack, recommended, stationOpening: true);
            if (!played && !IsDisposed && !cancellationToken.IsCancellationRequested)
                played = await PlayWithPlaylistRotation(baselineTrack, stationOpening: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || IsDisposed)
        {
            // 应用关闭时取消开台播放。
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Startup station playback failed");
        }

        if (!played && !IsDisposed && !cancellationToken.IsCancellationRequested &&
            !_audioService.IsPlaying && PlaylistVM.Tracks.Count > 0)
        {
            _audioService.Play();
        }

        return played;
    }

    private async System.Threading.Tasks.Task AnnounceCharacterGreetingAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (IsDisposed || cancellationToken.IsCancellationRequested)
                return;

            var prompt = SettingsVM.SelectedLanguage == "en"
                ? "You have just taken over this radio station. Greet me in your own DJ personality and voice style. Do not mention settings."
                : "你刚刚接管这个电台。请用你的主播人设和语气，主动向我打个招呼，不要提到设置。";

            var response = await _djService.GenerateChatResponseAsync(prompt, cancellationToken);
            if (IsDisposed || cancellationToken.IsCancellationRequested)
                return;

            // LLM 失败/未配置时 GenerateChatResponseAsync 返回兜底文案并置 LastChatFailure：
            // 问候路径不能把兜底或“请先在设置中配置 AI 服务。”当角色台词播报
            if (_djService.LastChatFailure is { })
                return;

            var text = StripDjControlTags(response);
            if (string.IsNullOrWhiteSpace(text)) return;

            ChatVM.AddAssistantMessage(text);
            DjVisualCue?.Invoke("smile", "wave");

            await SpeakDjTextAsync(text, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || IsDisposed)
        {
            // 应用关闭时取消角色欢迎词。
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to generate character greeting");
        }
    }

    private async System.Threading.Tasks.Task HandleAutoRadioTrackEndedAsync(Track current)
    {
        if (IsDisposed)
            return;

        if (_sleepTimerService.CheckAndConsumeEndOfTrack())
        {
            Log.Information("Sleep timer: stopped playback after track ended");
            return;
        }

        if (Interlocked.Exchange(ref _autoRadioAdvancing, 1) == 1) return;
        if (_audioService.RepeatMode != "radio") { _autoRadioAdvancing = 0; return; }
        try
        {
            await _advanceGate.WaitAsync(_lifetimeCts.Token);
            try
            {
                // 等门期间手动 Next 可能已完成推进，本次自然结束续播作废
                if (IsDisposed || !IsSameTrack(_audioService.CurrentTrack, current))
                    return;

                // 换曲静默计数：在阶梯上游（推荐/轮换两档共用的入口）递增一次，
                // 两档决策读到同一状态；开口的档位会经 MarkTransitionSpoken 清零
                _transitionsSinceLastSpeech++;
                await DjTtsInterop.StopTtsWithoutBlockingUiAsync(_audioService, _lifetimeCts.Token);
                var success = await PlayWithFreshRecommendation(current);
                if (!success && !IsDisposed)
                    await PlayWithPlaylistRotation(current);
            }
            finally
            {
                _advanceGate.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested || IsDisposed)
        {
            // 关闭时取消尚未完成的推荐、串场和播放切换。
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Auto radio continuation failed");
        }
        finally
        {
            Interlocked.Exchange(ref _autoRadioAdvancing, 0);
        }
    }

    /// <summary>电台串场话密度：每 N 次换曲开口一次（对齐真实电台与 Spotify AI DJ 的 4~5 首一开口）。</summary>
    internal const int TransitionSpeechInterval = 4;

    /// <summary>
    /// 串场节奏决策（决定权在应用层而非 LLM："说不说"可控可测，LLM 只负责"说什么"）：
    /// 开台必说；跨时间带（如午后→傍晚）的第一首要开口报个到；其余静默到
    /// <see cref="TransitionSpeechInterval"/> 次换曲才再说。点歌/聊天的应答走聊天链路
    /// 天然必有回应，不经此调度。
    /// </summary>
    internal static bool ShouldSpeakTransition(
        bool stationOpening,
        int transitionsSinceLastSpeech,
        int? lastSpokenTimeBand,
        int currentTimeBand,
        bool isSleepMode = false,
        TimeSpan remainingTime = default,
        TimeSpan targetDuration = default,
        RadioSceneMode sceneMode = RadioSceneMode.Default,
        int transitionInterval = TransitionSpeechInterval)
    {
        if (sceneMode == RadioSceneMode.Focus)
            return stationOpening;

        if (transitionInterval <= 0)
            return stationOpening;

        if (isSleepMode)
        {
            // 临界静默门限：min(3.0m, targetDuration * 0.2)，在临界时间内严格静默不打扰睡意
            if (targetDuration > TimeSpan.Zero && remainingTime > TimeSpan.Zero)
            {
                var silenceThreshold = TimeSpan.FromMinutes(Math.Min(3.0, targetDuration.TotalMinutes * 0.2));
                if (remainingTime <= silenceThreshold)
                    return false;
            }

            // 伴眠模式至少保持每 5 首一次的克制节奏；若用户调得更安静（如每 8 首），尊重用户偏好
            var sleepTransitionInterval = Math.Max(5, transitionInterval);
            return stationOpening
                   || (lastSpokenTimeBand is { } band && band != currentTimeBand)
                   || transitionsSinceLastSpeech >= sleepTransitionInterval;
        }

        return stationOpening
               || (lastSpokenTimeBand is { } prevBand && prevBand != currentTimeBand)
               || transitionsSinceLastSpeech >= transitionInterval;
    }

    /// <summary>记录"本次开口"：清零静默计数并以当前时间带刷新跨时段判定基准。</summary>
    private void MarkTransitionSpoken()
    {
        _transitionsSinceLastSpeech = 0;
        _lastSpokenTimeBand = DJService.GetTimeBand(DateTime.Now.Hour);
    }

    private async System.Threading.Tasks.Task<bool> PlayWithFreshRecommendation(
        Track? current,
        Track? preloadedRecommendation = null,
        bool stationOpening = false)
    {
        if (IsDisposed)
            return false;

        var recommended = preloadedRecommendation ?? await GetRecommendedTrackAsync(current, _lifetimeCts.Token);
        if (IsDisposed || recommended == null)
        {
            Log.Information("Fresh recommendation returned null, falling back to playlist rotation");
            return false;
        }

        if (current != null && IsSameTrackIdentity(recommended, current))
        {
            var retry = await GetRecommendedTrackAsync(current, _lifetimeCts.Token);
            if (IsDisposed)
                return false;

            if (retry != null && !IsSameTrackIdentity(retry, current))
                recommended = retry;
        }

        // 先解析"实际会播的实例"再生成串场词：宽松命中歌单内同曲（同名不同版本）时实际会播
        // 既有条目——先生成后解析会让 DJ 念的歌手与播出的版本错位（实测反馈：开场白念 A 版歌手、
        // 实际播出 B 版）；未命中则以推荐实例本身插播（瞬态，不写主歌单）
        var announceTarget = ResolveRecommendedPlayable(recommended);
        if (announceTarget == null)
            return false;

        // 串场节奏：决策权在应用层（stationOpening/静默计数/跨时间带），LLM 只负责"说什么"。
        // 开台时给串场的"上一首"传 null——开台链的 current 是未播过的基线曲，只作 staleness 参照，
        // 直接传给串场会伪造"刚刚放完《基线曲》"（83ec2f4 的第一首歌分支自此在生产接线）
        var speak = ShouldSpeakTransition(
            stationOpening, _transitionsSinceLastSpeech, _lastSpokenTimeBand,
            DJService.GetTimeBand(DateTime.Now.Hour),
            IsSleepRadioMode,
            _sleepTimerService.RemainingTime,
            _sleepTimerService.TargetDuration,
            sceneMode: CurrentSceneMode,
            transitionInterval: SettingsVM.DjTransitionInterval);
        DJScript? script = speak
            ? await GenerateTrackIntroductionAsync(stationOpening ? null : current, announceTarget, _lifetimeCts.Token)
            : null;
        // IsPlaying 复查：介绍词生成/TTS 的长窗口内用户可能手动开播（全局播放键播的正是基线曲，
        // CurrentTrack 引用不变、staleness 拦不住），此时让位不抢播；电台链 EndReached 后恒 false 零影响。
        // 返回"是否真的开播"：stale/未播一律 false，开台链据此走兜底阶梯（电台链轮换同样被拦，行为等价）
        if (IsDisposed || _audioService.IsPlaying || !IsSameTrack(_audioService.CurrentTrack, current)) return false;

        if (script != null)
        {
            ChatVM.AddAssistantMessage(script.Text);
            DjVisualCue?.Invoke(script.Expression, script.Motion);
            await SpeakDjTextAsync(script.Text);
            MarkTransitionSpoken();
        }

        // 串场 TTS 窗口内歌单可能被增删：播放前重查实际可播实例（晚绑定语义保持），解析不到走兜底阶梯
        var playable = ResolveRecommendedPlayable(recommended);
        if (playable != null && !_audioService.IsPlaying && IsSameTrack(_audioService.CurrentTrack, current))
        {
            // 插播瞬态播放：不写主歌单不落盘，曲终回归电台推荐链
            _audioService.PlayOneShot(playable, AppLanguage.T("电台", "Radio"));
            TriggerRadioProgramPrefetchIfLow(playable);
            return true;
        }
        return false;
    }

    /// <summary>推荐曲的"实际会播实例"：严格身份命中优先，宽松回退与播放口径一致——
    /// 宽松同曲命中歌单内既有条目时复用它（串场念的版本与播出的版本一致）；
    /// 都未命中则回退推荐实例本身（瞬态插播），保证总有可播实例
    /// （否则会"return true 却不播放"且上层跳过轮换兜底 → 电台停播）。</summary>
    private Track? ResolveRecommendedPlayable(Track recommended)
        => PlaylistVM.Tracks.FirstOrDefault(t => IsSameTrackIdentity(t, recommended))
           ?? PlaylistVM.FindMatchingTrack(recommended)
           ?? recommended;

    /// <summary>返回是否真的调用了 PlayTrack 开播（staleness 守卫拦下或列表失效时为 false，由上层兜底）。</summary>
    private async System.Threading.Tasks.Task<bool> PlayWithPlaylistRotation(Track? current, bool stationOpening = false)
    {
        if (IsDisposed)
            return false;

        var pool = PlaylistVM.Tracks.Where(t => t != current).ToList();
        if (pool.Count == 0) return false;

        var next = RecommendationService.PickDiversifiedTrack(pool, current);
        if (next == null) return false;

        if (IsDisposed)
            return false;

        if (!PlaylistVM.Tracks.Contains(next))
            PlaylistVM.AddExternalTrack(next);

        if (PlaylistVM.Tracks.IndexOf(next) < 0) return false;

        // 同推荐档：开台按"第一首歌"开场 + 应用层节奏决策（计数在推荐/轮换阶梯上游统一递增，
        // 两档看到同一状态，接力时不会重复计数）
        var speak = ShouldSpeakTransition(
            stationOpening, _transitionsSinceLastSpeech, _lastSpokenTimeBand,
            DJService.GetTimeBand(DateTime.Now.Hour),
            IsSleepRadioMode,
            _sleepTimerService.RemainingTime,
            _sleepTimerService.TargetDuration,
            sceneMode: CurrentSceneMode,
            transitionInterval: SettingsVM.DjTransitionInterval);
        DJScript? script = speak
            ? await GenerateTrackIntroductionAsync(stationOpening ? null : current, next, _lifetimeCts.Token)
            : null;
        // 同推荐档：IsPlaying 复查防介绍词窗口内被抢播（开台链基线曲引用不变的竞态）
        if (IsDisposed || _audioService.IsPlaying || !IsSameTrack(_audioService.CurrentTrack, current)) return false;

        if (script != null)
        {
            ChatVM.AddAssistantMessage(script.Text);
            DjVisualCue?.Invoke(script.Expression, script.Motion);
            await SpeakDjTextAsync(script.Text);
            MarkTransitionSpoken();
        }

        // 串场期间列表可能被增删，旧索引会指向错误曲目，播放前必须重查
        var playable = PlaylistVM.Tracks.FirstOrDefault(t => IsSameTrack(t, next));
        if (playable != null && !IsDisposed && !_audioService.IsPlaying && IsSameTrack(_audioService.CurrentTrack, current))
        {
            _audioService.PlayTrack(playable);
            return true;
        }
        return false;
    }

    private void AttachRecommendationContext(Track? current)
    {
        if (current == null) return;

        var recentlyPlayed = GetRecentlyPlayedSnapshot();

        current.Tag = new RecommendationContext
        {
            Favorites = PlaylistVM.Favorites.ToList(),
            RecentlyPlayed = recentlyPlayed,
            ExcludedTracks = PlaylistVM.Tracks.Concat(recentlyPlayed).ToList()
        };
    }

    private void PublishCurrentProgramIfChanged()
    {
        var prevOpening = CurrentRadioProgram?.DjOpening;
        UpdateCurrentProgram(_recommendationService.CurrentProgram);
        // 新节目单的开场白作为 DJ 气泡推荐理由（去重，避免续播每首刷屏）
        if (CurrentRadioProgram != null && CurrentRadioProgram.DjOpening != prevOpening
            && !string.IsNullOrWhiteSpace(CurrentRadioProgram.DjOpening))
        {
            ChatVM.AddAssistantMessage(CurrentRadioProgram.DjOpening);
            // 开场白气泡与串场词同病：只在 UI 出现、聊天 LLM 看不见——记进现场记忆
            _djService.RememberOnAirLine(CurrentRadioProgram.DjOpening);
        }
    }

    private async System.Threading.Tasks.Task<Track?> GetRecommendedTrackAsync(
        Track? current,
        CancellationToken cancellationToken,
        bool deferProgramAnnouncement = false)
    {
        AttachRecommendationContext(current);
        var request = CreateRecommendationRequest(current);

        try
        {
            var recommended = await RequestRecommendedTrackAsync(request, cancellationToken);
            if (IsDisposed)
                return null;

            // 60 秒推荐超时被 AudioService 抛弃后它会自行做列表轮换兜底（当前曲目已变）：
            // 这条迟到管线不能再更新节目单/推开场白气泡，否则播出内容与 UI 错位。
            // 开台链超时后显式取消 linked token 走这里的取消分支，同理静默作废
            if (!IsSameTrack(_audioService.CurrentTrack, current))
                return null;

            if (!deferProgramAnnouncement)
                PublishCurrentProgramIfChanged();
            if (recommended != null)
                return recommended;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _lifetimeCts.IsCancellationRequested || IsDisposed)
        {
            // 滤波器须认传入令牌：开台预取的 linked CTS 取消后这里干净返回 null，
            // 否则 OCE 逃逸成 faulted task（无人 await）或误入下方 DJ 兜底白跑一轮
            return null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Program recommendation failed, falling back to DJ single-track recommendation");
        }

        try
        {
            var fallback = await DjTtsInterop.RequestDjRecommendationAsync(_djService, current, _lifetimeCts.Token);
            return IsDisposed ? null : fallback;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested || IsDisposed)
        {
            return null;
        }
    }

    private Task<Track?> GetNextTrackForAudioServiceAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return Task.FromResult<Track?>(null);

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            return GetNextTrackForAudioServiceCoreAsync(cancellationToken);

        var completion = new TaskCompletionSource<Track?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationRegistration = _lifetimeCts.Token.Register(
            () => completion.TrySetResult(null));
        // AudioService 的 60s 超时令牌到达即解除等待（底层推荐请求经 CoreAsync 贯穿同一令牌真正取消）
        var timeoutRegistration = cancellationToken.Register(
            () => completion.TrySetCanceled(cancellationToken));
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.TrySetResult(await GetNextTrackForAudioServiceCoreAsync(cancellationToken));
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested || IsDisposed)
            {
                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Audio next-track callback failed");
                completion.TrySetResult(null);
            }
            finally
            {
                cancellationRegistration.Dispose();
                timeoutRegistration.Dispose();
            }
        });
        return completion.Task;
    }

    private async Task<Track?> GetNextTrackForAudioServiceCoreAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return null;

        await _advanceGate.WaitAsync(cancellationToken);
        try
        {
            if (IsDisposed)
                return null;

            await DjTtsInterop.StopTtsWithoutBlockingUiAsync(_audioService, cancellationToken);
            var current = _audioService.CurrentTrack;
            AttachRecommendationContext(current);
            var recommended = await GetRecommendedTrackAsync(current, cancellationToken);
            if (IsDisposed || !IsSameTrack(_audioService.CurrentTrack, current))
                return null;

            // 推荐曲不再入主歌单（瞬态插播由 AudioService 侧 PlayTrackInstance(isContextTrack:true)
            // 落地）：宽松同曲命中歌单内既有条目时换回该实例，避免新实例不带收藏标记、
            // 正在播的歌在 UI 上显示为未收藏
            if (recommended != null)
            {
                var merged = PlaylistVM.FindMatchingTrack(recommended);
                if (merged != null)
                    recommended = merged;
                TriggerRadioProgramPrefetchIfLow(recommended);
            }

            return IsDisposed ? null : recommended;
        }
        finally
        {
            _advanceGate.Release();
        }
    }

    /// <summary>
    /// 电台模式低水位后台预编排：
    /// - 正在播多曲编排队列（如 AI 对话编排）且还剩 2 首及以上时不触发；
    /// - 播到编排队列或节目单的倒数第二首 / 最后一首时，提前在后台把下一组编排进双缓冲，
    ///   避免切到末尾时才现场等待 LLM + 音源搜索。
    /// </summary>
    private void TriggerRadioProgramPrefetchIfLow(Track? currentOverride = null)
    {
        if (IsDisposed || _lifetimeCts.IsCancellationRequested)
            return;
        if (!string.Equals(_audioService.RepeatMode, "radio", StringComparison.OrdinalIgnoreCase))
            return;

        var current = currentOverride ?? _audioService.CurrentTrack;
        if (current == null || current.IsLiveStream || current.IsPodcastEpisode)
            return;

        var queue = _audioService.PlaybackQueue;
        List<Track>? upcomingQueueTracks = null;
        if (queue is { Count: > 1 })
        {
            if (_audioService.TryGetRemainingPlaybackContextTracks(out var remainingTracks))
            {
                // 队列中至少还有 2 首未播时暂不预编排，留到倒数第二首再启动（随机模式下按实际未播集统计）
                if (remainingTracks.Count > 1)
                    return;

                if (remainingTracks.Count > 0)
                    upcomingQueueTracks = remainingTracks.ToList();
            }
            else
            {
                var queueIndex = _audioService.PlaybackQueueIndex;
                if (queueIndex >= 0)
                {
                    var remainingInQueue = queue.Count - 1 - queueIndex;
                    // 队列中至少还有 2 首未播时暂不预编排，留到倒数第二首再启动
                    if (remainingInQueue > 1)
                        return;

                    if (remainingInQueue > 0)
                    {
                        upcomingQueueTracks = new List<Track>(remainingInQueue);
                        for (var i = queueIndex + 1; i < queue.Count; i++)
                            upcomingQueueTracks.Add(queue[i]);
                    }
                }
            }
        }

        var request = CreateRecommendationRequest(current, additionalExcluded: upcomingQueueTracks);

        _ = RunRadioProgramPrefetchAsync(request);
    }

    private async Task RunRadioProgramPrefetchAsync(RecommendationRequest request)
    {
        try
        {
            var task = _recommendationService.PrefetchNextProgramIfLowAsync(request, _lifetimeCts.Token);
            if (task != null)
                await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested || IsDisposed)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Radio background program prefetch ignored after error");
        }
    }

    private Task<Track?> RequestRecommendedTrackAsync(
        RecommendationRequest request,
        CancellationToken cancellationToken)
        => _recommendationService is RecommendationService recommendationService
            ? recommendationService.GetNextTrackAsync(request, cancellationToken)
            : _recommendationService.GetNextTrackAsync(request).WaitAsync(cancellationToken);

    private Task<DJScript> GenerateTrackIntroductionAsync(
        Track? current,
        Track next,
        CancellationToken cancellationToken)
        => _djService is DJService djService
            ? djService.GenerateTrackIntroductionAsync(current, next, cancellationToken)
            : _djService.GenerateTrackIntroductionAsync(current, next).WaitAsync(cancellationToken);

    private void OnWeatherSnapshotChanged(WeatherInfo? weather)
        => _djService.UpdateWeatherSnapshot(weather);

    /// <summary>把"正在播什么 / 最近放过什么"推给 DJ 聊天链：聊天 LLM 需要现场感知才能接住
    /// "这首歌 / X 的版本"类指代（串场不进聊天历史，DJ 自己的广播发言靠服务内现场记忆注入）。</summary>
    private void PushStationContext()
        => _djService.UpdateStationContext(_audioService.CurrentTrack, GetRecentlyPlayedSnapshot());

    private static bool IsSameTrack(Track? left, Track? right) => TrackComparer.IsSameTrack(left, right);

    private static bool IsSameTrackIdentity(Track? left, Track? right) => TrackComparer.IsSameTrackIdentity(left, right);

    private static string StripDjControlTags(string text)
    {
        var cleaned = Regex.Replace(text, @"\[(happy|sad|calm|neutral|angry|surprised)\]", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<cmd>\s*\{.*?\}\s*</cmd>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return cleaned.Trim();
    }

    private async System.Threading.Tasks.Task SpeakDjTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (IsDisposed || !_djService.TtsEnabled || string.IsNullOrWhiteSpace(text)) return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCts.Token,
            cancellationToken);
        var token = linkedCts.Token;

        try
        {
            await _ttsLock.WaitAsync(token);
            token.ThrowIfCancellationRequested();

            try
            {
                var speechData = await DjTtsInterop.GenerateSpeechAsync(_djService, text, token);
                if (speechData is { Length: > 0 } && !IsDisposed && !token.IsCancellationRequested)
                {
                    var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>(
                        System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                    // 只有先见过本次 TTS 的 playing=true 才接受 false 完成：
                    // 防止上一段 TTS 迟到的结束通知把等待提前放行（下一首在 DJ 人声未播完时开播）
                    var sawTtsPlaying = 0;
                    var sub = _audioService.TtsStateChanged.Subscribe(playing =>
                    {
                        if (playing)
                        {
                            System.Threading.Volatile.Write(ref sawTtsPlaying, 1);
                        }
                        else if (System.Threading.Volatile.Read(ref sawTtsPlaying) == 1)
                        {
                            tcs.TrySetResult(true);
                        }
                    });
                    try
                    {
                        // PlayTtsAudio 全同步：成功时此刻已发过 true；未见 true 说明播放启动失败，不必等待
                        _audioService.PlayTtsAudio(speechData);
                        if (System.Threading.Volatile.Read(ref sawTtsPlaying) == 1)
                        {
                            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(60), token);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested || IsDisposed)
                    {
                        // 应用关闭时停止等待 TTS 播放完成。
                    }
                    catch (TimeoutException)
                    {
                        Log.Warning("Timed out waiting for TTS playback to finish");
                    }
                    finally
                    {
                        sub.Dispose();
                    }
                }
            }
            finally
            {
                _ttsLock.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || IsDisposed)
        {
            // 应用关闭时取消尚未开始的串场任务。
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to speak DJ text");
        }
    }

    /// <summary>
    /// 酷狗 20028 风控挑战回调：冷却与互斥通过后，后台运行验证流程
    /// （打开浏览器滑块页 + 轮询恢复）。不阻塞当前曲目的跳过/回退逻辑；
    /// 验证通过后后续曲目自然恢复播放。
    /// </summary>
    private void OnKugouChallengeDetected(KugouChallenge challenge)
    {
        var verification = _kugouVerification;
        if (verification == null || !verification.TryBeginAutoTrigger())
            return;

        var cookie = _accountStore?.KugouCookie;
        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await verification.RunVerificationAsync(cookie, challenge.Hash, _lifetimeCts.Token);
                Log.Information("Kugou risk-control verification finished: {Outcome} (hash {Hash})",
                    outcome, challenge.Hash);
            }
            catch (Exception ex)
            {
                // 无 catch 的 fire-and-forget 异常无人观察（.NET 默认不上抛不记日志），现场不可诊断
                Log.Warning(ex, "Kugou risk-control verification failed (hash {Hash})", challenge.Hash);
            }
            finally
            {
                verification.EndVerification();
            }
        });
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (SettingsVM.SelectedThemeMode == ThemeModes.System && Avalonia.Application.Current is { } app)
        {
            var isDark = app.ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light;
            IsDarkMode = isDark;
            SettingsVM.IsDarkMode = isDark;
        }
    }

    /// <summary>
    /// 构造期轻量预读持久化主题模式（键优先级与 SettingsViewModel.LoadAsync 一致：
    /// theme_mode 优先，回落 legacy is_dark_mode）。仅用于窗口 Show 前应用正确主题变体，
    /// 任何异常返回 null 交由后续全量加载纠正。
    /// </summary>
    internal static string? ReadPersistedThemeMode(string settingsFile)
    {
        try
        {
            if (!File.Exists(settingsFile))
                return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsFile));
            if (doc.RootElement.TryGetProperty("theme_mode", out var modeProp) &&
                modeProp.GetString() is { } mode)
                return ThemeModes.Normalize(mode);
            if (doc.RootElement.TryGetProperty("is_dark_mode", out var darkProp))
            {
                if (darkProp.ValueKind == System.Text.Json.JsonValueKind.True) return ThemeModes.Dark;
                if (darkProp.ValueKind == System.Text.Json.JsonValueKind.False) return ThemeModes.Light;
            }
            return null;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Theme mode pre-read failed for {File}; falling back to default", settingsFile);
            return null;
        }
    }

    private void OnSleepTimerRequestAppShutdown()
    {
        RxApp.MainThreadScheduler.Schedule(() => RequestExitWindow?.Invoke());
    }

    private void UpdateSleepTimerState()
    {
        IsSleepTimerActive = _sleepTimerService.IsActive;
        SleepTimerCurrentMode = _sleepTimerService.Mode;
        SleepTimerDisplayStatus = _sleepTimerService.DisplayStatus;
        if (_sleepTimerService.Mode == SleepTimerMode.Duration)
        {
            SleepTimerTargetMinutes = (int)Math.Round(_sleepTimerService.TargetDuration.TotalMinutes);
        }
        else
        {
            SleepTimerTargetMinutes = 0;
        }

        this.RaisePropertyChanged(nameof(IsSleepTimerOption0Selected));
        this.RaisePropertyChanged(nameof(IsSleepTimerOption15Selected));
        this.RaisePropertyChanged(nameof(IsSleepTimerOption30Selected));
        this.RaisePropertyChanged(nameof(IsSleepTimerOption45Selected));
        this.RaisePropertyChanged(nameof(IsSleepTimerOption60Selected));
        this.RaisePropertyChanged(nameof(IsSleepTimerOption90Selected));
        this.RaisePropertyChanged(nameof(IsSleepTimerOptionTrackEndSelected));

        UpdateSleepTimerTooltip();
    }

    private void UpdateSleepTimerTooltip()
    {
        if (IsSleepTimerActive)
        {
            if (_sleepTimerService.Mode == SleepTimerMode.EndOfTrack)
            {
                SleepTimerTooltip = AppLanguage.T("睡眠定时：本曲播完后停止播放", "Sleep Timer: stops after current track");
            }
            else
            {
                SleepTimerTooltip = string.Format(AppLanguage.Get("S_SleepTimerRemainingTip"), SleepTimerDisplayStatus);
            }
        }
        else
        {
            SleepTimerTooltip = AppLanguage.Get("S_SleepTimer");
        }
    }

    private void UpdateFocusModeTooltip()
    {
        FocusModeTooltip = AppLanguage.Get(IsFocusRadioMode ? "S_FocusModeTooltipOn" : "S_FocusModeTooltipOff");
    }

    private void UpdateCanStopAfterCurrentTrack(Track? track)
    {
        CanStopAfterCurrentTrack = track != null && !track.IsLiveStream;
        StopAfterCurrentTrackTooltip = CanStopAfterCurrentTrack
            ? AppLanguage.Get("S_SleepTimerEndOfTrack")
            : AppLanguage.Get("S_SleepTimerLiveStreamDisabledTip");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCts.Cancel();
        _podcastDigestCts?.Cancel();
        _podcastDigestCts?.Dispose();
        DisposeWebRemote();
        PlaylistVM.PodcastDigestRequested -= OnPodcastDigestRequested;
        _positionSampleSub?.Dispose();
        _trackEndedSub?.Dispose();
        _naturalTrackCompletedSub?.Dispose();
        _podcastStorage?.FlushBlocking();
        if (_kugouVerification != null)
            _kugouVerification.ChallengeDetected -= OnKugouChallengeDetected;
        // AudioService 已在 App.OnShutdownRequested 第一步先行释放（DI 容器
        // 随后的再次释放是幂等空转）。这里不能在 Avalonia 关闭线程同步 Stop
        // NAudio，否则设备线程异常时会再次把窗口关闭卡住。
        _trackChangedSub?.Dispose();
        _playbackPreflight?.Dispose();
        _profileTrackChangedSub?.Dispose();
        _playbackHistorySub?.Dispose();
        _playbackRecoverySub?.Dispose();
        _showKugouPromptSub?.Dispose();
        _showAiSetupPromptSub?.Dispose();
        // 释放后不再从聊天区弹出向导
        ChatVM.AiSetupRequested = null;
        if (_accountStore != null)
            _accountStore.KugouCredentialChanged -= _onKugouCredentialChanged;
        if (_musicSearchService is IMusicSourceBroker configBroker && _onProviderConfigChanged != null)
            configBroker.ProviderConfigurationChanged -= _onProviderConfigChanged;
        _darkModePersistSub?.Dispose();
        _themeModeSub?.Dispose();
        if (Avalonia.Application.Current is { } app)
        {
            app.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        }
        _compactLyricsSub?.Dispose();
        _radioFxSub?.Dispose();
        _languageSub?.Dispose();
        _ttsEnabledSub?.Dispose();
        _speechMixSub?.Dispose();
        _spectrumStyleSub?.Dispose();
        _studioLiveSub?.Dispose();
        _winterThemeSub?.Dispose();
        _stageDarkSub?.Dispose();
        AppLanguage.Changed -= _onLanguageChanged;
        _clockSub?.Dispose();
        _weatherCitySub.Dispose();
        _settingsOpenSub.Dispose();
        _libraryOpenSub.Dispose();
        if (WeatherVM != null)
            WeatherVM.WeatherSnapshotChanged -= OnWeatherSnapshotChanged;
        WeatherVM?.Dispose();
        _sleepTimerService.RequestAppShutdown -= OnSleepTimerRequestAppShutdown;
        _sleepTimerSub?.Dispose();
        _sleepTimerCloseAppSub?.Dispose();
        PlayerVM.PodcastPlaybackRateChanged -= _onPodcastPlaybackRateChanged;
        PlayerVM.RepeatModeChanged -= _onRepeatModeChanged;
        PlayerVM.ShuffleChanged -= _onShuffleChanged;
        _audioService.SetBeforeAutoAdvanceCallback(null);
        _sceneModeSub?.Dispose();
        _sceneModeService?.Dispose();
        _sleepTimerService?.Dispose();
        SettingsVM.CharacterSettingsChanged -= _characterSettingsHandler;
        PlayerVM?.Dispose();
        ChatVM?.Dispose();
        SpectrumVM?.Dispose();
        LyricsVM?.Dispose();
        PlaylistVM?.Dispose();
        SettingsVM?.Dispose();
    }
}
