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
        INeteaseApiClient? netease = null, IUiDispatcher? dispatcher = null, bool preload = true)
    {
        Paths = paths;
        Dispatcher = dispatcher ?? ImmediateUiDispatcher.Instance;
        _storage = storage;
        SettingsStore = new AndroidSettingsStore(paths);
        LocalLibrary = new LocalLibraryProvider(paths);
        SourceCredentials = new AndroidSourceCredentials(storage, client);
        Audius = new AudiusProvider(client, storage);
        MusicBroker = CreateMusicBroker(new MusicAccountStore(storage), netease ?? Mock.Of<INeteaseApiClient>(),
            Mock.Of<IKugouApiClient>(), null, new StreamTransportPolicy());
        ListeningProfile = new ListeningProfileService(Mock.Of<ILLMService>(), paths);
        // 与真实宿主同样的先后：设置加载时会把音效与回退两个开关落到 Audio 上
        Audio = new AudioService(Engine.Object, Mock.Of<ITtsOutput>());
        _profileReady = LoadSettingsAndProfileAsync(preload && SettingsStore.TryPreload());
        _playbackSessionStore = new PlaybackSessionStore(paths.GetAppDataPath("playback-session.json"));
        BindPlaybackSession();
        _playbackSessionReady = LoadPlaybackSessionAsync();
        _storesReady = Task.WhenAll(_profileReady, SourceCredentials.Ready);
        _onlineFavoritesReady = LoadOnlineFavoritesAsync();
        _stationFavoritesReady = LoadStationFavoritesAsync();
        _charactersReady = LoadCustomCharactersAsync();
        CustomRadio = new CustomRadioStorage(paths);
        Podcasts = new PodcastStorage(paths);
    }

    internal Task Ready => Task.WhenAll(_storesReady, _playbackSessionReady, _charactersReady);
    internal bool IsRestoring => _restoringPlaybackSession;
    internal string CurrentCharacterId => SettingsStore.Current.CharacterId;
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
    private void NotifyUpdated() { }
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
    internal readonly PlaylistFileParser PlaylistParser = new();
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

    private static Task<string?> ApplyDjSettingChangesAsync(DjChatReply reply) => Task.FromResult<string?>(null);
    private static string FormatLlmError(Exception ex) => ex.GetType().Name;
    internal (string Endpoint, string Model)? VoiceTranscriptionSettings { get; set; }
    private IVoiceRecorderSession? _activeRecorder;
    internal IVoiceRecorder VoiceRecorder { get; } = Mock.Of<IVoiceRecorder>();
    internal Func<Task<bool>> RequestMicrophoneAsync { get; set; } = () => Task.FromResult(false);
    private Task CompleteVoiceRecordingAsync(VoiceCaptureResult result, Func<VoiceCaptureResult, Task> captured)
        => captured(result);

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _playbackSessionChanges.Writer.TryComplete();
        UnbindPlaybackSession();
        Audio.Dispose();
        ListeningProfile.Dispose();
        Podcasts.Dispose();
        CustomRadio.Dispose();
    }
}
