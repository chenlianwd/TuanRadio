using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Contracts;
using Moq;

namespace AIRadio.Android.Services;

// 仅测试项目编译。用临时目录、同步调度和可控的播放/录音边界代替 Activity、Media3 及系统权限。
// 启动、恢复、设置、音源、对话入口均从 Android 工程链接。
public sealed partial class AndroidRadioHost : IDisposable
{
    internal AndroidRadioHost(IAppPaths paths, ISecureStorage storage, HttpClient client,
        INeteaseApiClient? netease = null, IUiDispatcher? dispatcher = null, bool preload = true,
        IReadOnlyList<PluginMusicProvider>? plugins = null)
    {
        Paths = paths;
        Dispatcher = dispatcher ?? ImmediateUiDispatcher.Instance;
        _storage = storage;
        SettingsStore = new AndroidSettingsStore(paths);
        LocalLibrary = new LocalLibraryProvider(paths);
        SourceCredentials = new AndroidSourceCredentials(storage, client);
        Audius = new AudiusProvider(client, storage);
        Accounts = new MusicAccountStore(storage);
        KugouPlaylists = new KugouPlaylistService(Accounts, KugouPlaylistsClient.Object);
        KugouPlaylistCache = new KugouPlaylistCacheStore(paths);
        KugouCachePolicy = new KugouPlaylistCachePolicy(KugouPlaylistCache, () => KugouAccountUserId);
        Accounts.KugouCredentialChanged += OnKugouCredentialChangedForCache;
        MusicBroker = CreateMusicBroker(Accounts, netease ?? Mock.Of<INeteaseApiClient>(),
            Mock.Of<IKugouApiClient>(), null, new StreamTransportPolicy(), plugins ?? []);
        ListeningProfile = new ListeningProfileService(Mock.Of<ILLMService>(), paths);
        // 与真实宿主同样的先后：设置加载时会把音效与回退两个开关落到 Audio 上
        Audio = new AudioService(Engine.Object, Mock.Of<ITtsOutput>());
        Audio.BindMusicSessions(MusicBroker);
        // 定时器是真的：对话改睡眠定时与撤销都落在它身上
        SleepTimer = new SleepTimerService(Audio, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        _profileReady = LoadSettingsAndProfileAsync(preload && SettingsStore.TryPreload());
        _playbackSessionStore = new PlaybackSessionStore(paths.GetAppDataPath("playback-session.json"));
        Podcasts = new PodcastStorage(paths);
        BindPlaybackSession();
        _playbackSessionReady = LoadPlaybackSessionAsync();
        _storesReady = Task.WhenAll(_profileReady, SourceCredentials.Ready);
        _onlineFavoritesReady = LoadOnlineFavoritesAsync();
        _stationFavoritesReady = LoadStationFavoritesAsync();
        _charactersReady = LoadCustomCharactersAsync();
        CustomRadio = new CustomRadioStorage(paths);
        PodcastRss = new PodcastRssService(client, (_, _) => Task.FromResult(true));
        _httpClient = client;
        Recommendation = new RecommendationService(Mock.Of<ILLMService>(), MusicBroker, ListeningProfile);
    }

    // 封面分部用的联网客户端；反馈行分部把「让编排器朗读」交到这里，测试里只记下念了什么
    private readonly HttpClient _httpClient;
    internal readonly RecommendationService Recommendation;
    internal readonly List<string> SpokenForTest = [];
    private Task SpeakDjTextAsync(string text, CancellationToken cancellationToken)
    {
        SpokenForTest.Add(text);
        return Task.CompletedTask;
    }
    private void Trace(string message) => Logs.Add(message);

    internal Task Ready => Task.WhenAll(_storesReady, _playbackSessionReady, _charactersReady);
    internal bool IsRestoring => _restoringPlaybackSession;
    internal string CurrentCharacterId => SettingsStore.Current.CharacterId;
    // 更新检查拿它与发布标签比大小；真机上取自安装包的版本号
    public string AppVersion { get; internal set; } = "0.2.0";
    private readonly Task _storesReady;
    private readonly IUiDispatcher Dispatcher;
    private readonly IAppPaths Paths;
    private readonly ISecureStorage _storage;
    private ISecureStorage SecureStorage => _storage;
    internal readonly AndroidSettingsStore SettingsStore;
    internal readonly MusicSourceBroker MusicBroker;
    private readonly LocalLibraryProvider LocalLibrary;
    private readonly AudiusProvider Audius;
    internal readonly ListeningProfileService ListeningProfile;
    internal readonly AudioService Audio;
    internal readonly Mock<IPlaybackEngine> Engine = new();
    // 引擎的缓冲通知与取流回调都在测试编不到的主文件里：这两个口子替它们写入「忙」的记账
    internal void SetEngineBuffering(bool buffering) => _engineBuffering = buffering;

    internal IDisposable HoldPlaybackResolve()
    {
        BeginPlaybackResolve();
        return new ReleaseOnDispose(EndPlaybackResolve);
    }

    private sealed class ReleaseOnDispose(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
    // DJ 与语音合成都是替身：主播分部要核对「让 DJ 怎么上岗」和「拿什么参数去合成」
    internal readonly Mock<IDJService> DjMock = new();
    internal IDJService Dj => DjMock.Object;
    internal readonly List<Track> RecentlyPlayedForTest = [];
    private IReadOnlyList<Track> GetRecentlyPlayedSnapshot() => RecentlyPlayedForTest.ToArray();
    internal readonly Mock<ITtsService> TtsMock = new();
    private ITtsService Tts => TtsMock.Object;
    internal readonly PcmSpectrumSource Spectrum = new();
    internal bool IsAiConfigured { get; set; }
    private RadioOrchestrator Orchestrator => throw new NotSupportedException();
    private int _disposed;
    internal bool HasFailure { get; set; }
    private void AppendLog(string message) => Logs.Add(message);
    internal readonly List<string> Logs = [];
    private void NotifyUpdated() => StateUpdated?.Invoke();
    internal event Action? StateUpdated;
    internal event Action? SettingsUpdated;

    // 测试里系统深浅色与天气服务都是可控的替身。系统深浅色在宿主启动时读一次，所以要在建实例之前设
    internal static bool SystemIsDark = true;
    internal void ApplySystemDarkMode() => SetSystemDarkMode(SystemIsDark);
    private IWeatherService Weather => WeatherService.Object;
    internal readonly Mock<IWeatherService> WeatherService = new();
    public WeatherInfo? CurrentWeather { get; private set; }

    // 电台与播客的存储落在临时目录；探测与电台浏览是可控的替身
    internal readonly CustomRadioStorage CustomRadio;
    internal readonly PodcastStorage Podcasts;
    internal readonly PodcastOpmlService PodcastOpml = new();
    // 抓播客节目单也走同一个联网替身
    internal readonly PodcastRssService PodcastRss;
    internal readonly PlaylistFileParser PlaylistParser = new();
    // 酷狗账号在内存安全存储里，歌单缓存在临时目录；与真实宿主一样，音源代理与歌单缓存共用同一个账号存储。
    // 歌单服务接的是严格替身：问到它就会抛，用例靠它分清「读了缓存」和「去问了网络」
    internal readonly MusicAccountStore Accounts;
    internal readonly Mock<IKugouApiClient> KugouPlaylistsClient = new(MockBehavior.Strict);
    internal readonly KugouPlaylistService KugouPlaylists;
    internal readonly KugouPlaylistCacheStore KugouPlaylistCache;
    internal readonly KugouPlaylistCachePolicy KugouCachePolicy;
    internal readonly StreamTransportPolicy StreamPolicy = new();
    internal readonly Mock<IRadioStreamProbeService> StationProbeMock = new();
    private IRadioStreamProbeService StationProbe => StationProbeMock.Object;
    internal readonly Mock<IRadioBrowserService> RadioBrowserMock = new();
    private IRadioBrowserService RadioBrowser => RadioBrowserMock.Object;

    internal readonly TaskCompletionSource<(DjPlaybackCommand Command, long Version, IReadOnlyList<OnlineTrack>? Hits)>
        CommandSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task ExecuteDjCommandAsync(DjPlaybackCommand command, Task speech, long version,
        string userText, IReadOnlyList<OnlineTrack>? verifiedHits = null)
    {
        CommandSent.TrySetResult((command, version, verifiedHits));
        return Task.CompletedTask;
    }

    // 对话改设置用到的两个设备侧能力：系统媒体音量与定时器。音量是内存里的替身
    internal readonly FakeMediaVolume MediaVolume = new();
    internal readonly SleepTimerService SleepTimer;
    // 切语言时宿主在界面线程上按新语言重排主播；这里只记下调用过几次
    internal int LanguageRefreshCount;
    private void RefreshLanguage() => LanguageRefreshCount++;
    private static string FormatLlmError(Exception ex) => ex.GetType().Name;

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _playbackSessionChanges.Writer.TryComplete();
        Accounts.KugouCredentialChanged -= OnKugouCredentialChangedForCache;
        KugouPlaylistCache.Dispose();
        UnbindPlaybackSession();
        SleepTimer.Dispose();
        Audio.Dispose();
        PodcastRss.Dispose();
        ListeningProfile.Dispose();
        Podcasts.Dispose();
        CustomRadio.Dispose();
    }
}

// 系统媒体音量的内存替身：能设成 0..100；音量被系统固定时设不了
internal sealed class FakeMediaVolume : IMediaVolumeControl
{
    private int _percent = 50;
    public bool IsFixed { get; set; }
    public int Percent => _percent;

    public bool TrySetPercent(int targetPercent)
    {
        if (IsFixed)
            return false;
        _percent = Math.Clamp(targetPercent, 0, 100);
        return true;
    }
}
