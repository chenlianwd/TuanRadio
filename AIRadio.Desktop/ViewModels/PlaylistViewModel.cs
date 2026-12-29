using ReactiveUI;
using ReactiveUI.SourceGenerators;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Serilog;
using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ReactiveCommand = ReactiveUI.ReactiveCommand;

namespace AIRadio.Desktop.ViewModels;

public partial class PlaylistViewModel : ViewModelBase, IDisposable
{
    private readonly IAudioService _audioService;
    private readonly IMusicSearchService _musicSearchService;
    private readonly IKugouPlaylistService? _kugouPlaylistService;
    private readonly LocalLibraryProvider? _localLibrary;
    private readonly IRadioBrowserService? _radioBrowserService;
    private readonly ICustomRadioStorage? _customRadioStorage;
    private readonly IRadioStreamProbeService? _radioStreamProbeService;
    private readonly IPlaylistFileParser? _playlistFileParser;
    private readonly IPodcastRssService? _podcastRssService;
    private readonly IPodcastStorage? _podcastStorage;
    private readonly IPodcastOpmlService _podcastOpmlService;
    private Func<Uri, CancellationToken, Task<bool>> _podcastAudioUriValidator = MediaUriPolicy.ValidateCustomRadioAsync;
    private List<PodcastEpisode> _allPodcastEpisodes = new();
    private bool _podcastFeedsLoaded;
    private bool _suppressPodcastSelectionLoad;
    private long _podcastLoadGeneration;
    private Func<string>? _podcastStatusFactory;
    private IReadOnlyList<RadioStation> _customStationsCache = [];
    private bool _customStationsCacheLoaded;
    private string _currentCategoryKey = "lofi";
    private readonly string _playlistDir;
    private readonly string _playlistFile;
    private readonly Func<string, string, Task> _writeAllTextAsync;
    private readonly bool _customWriter;
    private readonly CancellationTokenSource _lifetimeCts = new();
    // 常驻按钮文案随语言切换重置；静态事件必须持委托在 Dispose 退订
    private readonly Action _onLanguageChanged;
    private readonly EventHandler _onProviderConfigChanged;
    private readonly IDisposable _searchTextSub;
    private readonly IDisposable _libraryFilterSub;
    private readonly IDisposable _nowPlayingSub;
    private Track? _nowPlayingListTrack;
    private int _clearPlaylistArmed;
    private int _clearPlaylistArmVersion;
    private int _disposed;
    private bool _isLoading;
    private bool _isSearching;
    private CancellationTokenSource? _activeSearchCts;
    private CancellationTokenSource? _slowSearchCts;
    private long _searchGeneration;
    private Func<string>? _searchStatusFactory;
    private Func<string>? _kugouStatusFactory;
    // 酷狗状态行当前是不是「正在播放」提示：是才跟着切歌 / 随机开关重算；
    // 其余提示（读取结果、插播回执、失败）保持不动
    private bool _kugouStatusIsNowPlaying;
    // 在播的酷狗歌单是不是用「随机播放」起的播：队列已被播放核打乱，
    // 全局随机关着时后面按打乱后的顺序走，不是按歌单原序
    private bool _kugouNowPlayingContextShuffled;
    // 现在看着的这份歌单曲目是不是从本地缓存读出来的：曲目汇总重算（切歌退回汇总、切语言）时标着「缓存」
    private KugouCacheState _kugouTracksFromCache = KugouCacheState.Network;
    private Func<string>? _localLibraryStatusFactory;
    private Func<string>? _radioStatusFactory;
    private readonly IDisposable _selectedKugouPlaylistSub;
    private readonly IDisposable _kugouFilterSub;
    private readonly IDisposable _kugouSortSub;
    private bool _suppressKugouSortApply;
    private readonly IDisposable _selectedSyncedPlaylistSub;
    private readonly IDisposable _favoriteFilterSub;
    private readonly IDisposable _favoriteSortSub;
    private readonly IDisposable _podcastFilterSub;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource _kugouAccount = new();
    private readonly SemaphoreSlim _kugouGate = new(1, 1);
    private readonly HashSet<string> _favoriteIds = new();
    // 读取到旧版歌单时记录原版本：首次成功写入当前格式前保留一代备份，之后清零保证幂等
    private int? _pendingLegacyVersion;
    // 读取到未来版本歌单时置位：拒绝本会话内任何回写，防止未知字段被旧版格式静默删除
    private bool _futureFormatSkipped;
    private static readonly string DefaultPlaylistDir = DesktopAppPaths.Instance.AppDataDirectory;

    /// <summary>应用真实使用的播放列表路径；仅生产组合根允许落在这里，测试必须显式传临时路径。</summary>
    public static readonly string DefaultPlaylistFile = DesktopAppPaths.Instance.GetAppDataPath("playlist.json");

    public ObservableCollection<Track> Tracks { get; } = new();
    public ObservableCollection<Track> Favorites { get; } = new();
    public ObservableCollection<OnlineTrack> SearchResults { get; } = new();
    public ObservableCollection<KugouPlaylistInfo> KugouPlaylists { get; } = new();
    public ObservableCollection<OnlineTrack> KugouPlaylistTracks { get; } = new();
    public ObservableCollection<OnlineTrack> FilteredKugouPlaylistTracks { get; } = new();
    public ObservableCollection<KugouSortOption> KugouSortOptions { get; } = new();
    public ObservableCollection<SyncedPlaylistInfo> SyncedPlaylists { get; } = new();
    public ObservableCollection<RadioCategoryItem> RadioCategories { get; } = new();
    public ObservableCollection<RadioStation> RadioStations { get; } = new();
    public ObservableCollection<PodcastFeed> PodcastFeeds { get; } = new();
    public ObservableCollection<PodcastEpisode> PodcastEpisodes { get; } = new();
    internal IReadOnlyList<PodcastEpisode> AllPodcastEpisodes => _allPodcastEpisodes;
    internal IReadOnlyList<RadioStation> CustomStationsCache => _customStationsCache;
    internal string CurrentRadioCategoryKey => _currentCategoryKey;
    public event Action<PodcastEpisode>? PodcastDigestRequested;
    public ObservableCollection<Track> VisibleLibraryTracks { get; } = new();
    public ObservableCollection<Track> VisibleFavoriteTracks { get; } = new();
    public ObservableCollection<Track> FavoriteStations { get; } = new();
    public ObservableCollection<FavoriteSortOption> FavoriteSortOptions { get; } = new();
    /// <summary>主歌单多选结果（OneWayToSource 绑定 ListBox.SelectedItems，控件侧写入）。</summary>
    public ObservableCollection<Track> SelectedLibraryTracks { get; } = new();
    /// <summary>主列表内当前在播曲本体（宽松匹配落标）；列表无在播曲时为 null。定位按钮消费。</summary>
    public Track? NowPlayingListTrack => _nowPlayingListTrack;
    /// <summary>可见序与主序一致（未启用同步歌单视图且无过滤词）时才允许拖拽排序。</summary>
    public bool CanReorderLibrary
        => SelectedSyncedPlaylist == null && string.IsNullOrWhiteSpace(LibraryFilterText);

    [Reactive] public partial string SearchText { get; set; } = string.Empty;
    [Reactive] public partial string LibraryFilterText { get; set; } = string.Empty;
    [Reactive] public partial string ClearPlaylistButtonText { get; set; } = AppLanguage.T("清空歌单", "Clear playlist");
    [Reactive] public partial bool IsSearching { get; set; }
    [Reactive] public partial bool HasSearchStatus { get; set; }
    [Reactive] public partial string SearchStatusMessage { get; set; } = string.Empty;
    [Reactive] public partial string? PlaybackPermissionProvider { get; private set; }
    [Reactive] public partial bool HasKugouNotSignedInSearchHint { get; private set; }
    [Reactive] public partial string SearchButtonText { get; set; } = AppLanguage.T("搜索", "Search");
    private bool _canRetrySearch;
    private LegacyTrackMatch? _match;
    private Track? _matchOriginal;
    private SyncedPlaylistInfo? _matchPlaylist;
    [Reactive] public partial bool IsRematching { get; private set; }
    [Reactive] public partial string RematchHint { get; private set; } = string.Empty;
    private string SearchActionText => _canRetrySearch ? AppLanguage.T("重试", "Retry") : AppLanguage.T("搜索", "Search");
    [Reactive] public partial string LocalLibraryStatus { get; set; } = string.Empty;
    [Reactive] public partial bool IsLocalLibraryScanning { get; set; }
    [Reactive] public partial KugouPlaylistInfo? SelectedKugouPlaylist { get; set; }
    [Reactive] public partial bool IsKugouLoading { get; set; }
    [Reactive] public partial bool HasKugouPlaylists { get; set; }
    [Reactive] public partial bool HasKugouPlaylistTracks { get; set; }
    [Reactive] public partial bool HasKugouStatus { get; set; }
    [Reactive] public partial string KugouStatusMessage { get; set; } = string.Empty;
    [Reactive] public partial OnlineTrack? SelectedKugouTrack { get; set; }
    [Reactive] public partial int KugouImportedCount { get; set; }
    [Reactive] public partial string KugouFilterText { get; set; } = string.Empty;
    [Reactive] public partial KugouSortOption? SelectedKugouSortOption { get; set; }
    [Reactive] public partial SyncedPlaylistInfo? SelectedSyncedPlaylist { get; set; }
    [Reactive] public partial bool HasSyncedPlaylists { get; set; }
    [Reactive] public partial int TabIndex { get; set; } // 0=列表, 1=收藏, 3=节目单, 4=酷狗歌单, 5=网络电台, 6=播客
    [Reactive] public partial PodcastFeed? SelectedPodcastFeed { get; set; }
    [Reactive] public partial string PodcastFilterText { get; set; } = string.Empty;
    [Reactive] public partial bool IsPodcastLoading { get; set; }
    [Reactive] public partial bool HasPodcastEpisodes { get; set; }
    [Reactive] public partial bool HasPodcastFeeds { get; set; }
    [Reactive] public partial string PodcastStatusMessage { get; set; } = string.Empty;
    [Reactive] public partial bool IsPodcastSubscribeOpen { get; set; }
    [Reactive] public partial bool IsPodcastOpmlMode { get; set; }
    [Reactive] public partial string PodcastRssUrlInput { get; set; } = string.Empty;
    [Reactive] public partial string PodcastSubscribeError { get; set; } = string.Empty;
    [Reactive] public partial bool IsSubscribingPodcast { get; set; }
    [Reactive] public partial string PodcastOpmlStatusText { get; set; } = string.Empty;
    [Reactive] public partial bool PodcastOpmlIsWarning { get; set; }
    [Reactive] public partial bool IsImportingPodcastOpml { get; set; }
    [Reactive] public partial RadioCategoryItem? SelectedRadioCategory { get; set; }
    [Reactive] public partial string RadioSearchText { get; set; } = string.Empty;
    [Reactive] public partial string RadioStatusMessage { get; set; } = string.Empty;
    [Reactive] public partial bool IsRadioLoading { get; set; }
    [Reactive] public partial bool HasRadioStations { get; set; }

    // 自定义电台内嵌添加/编辑/导入面板状态（独立生命周期，不受分类切换与语言重置影响）
    [Reactive] public partial bool IsCustomStationPanelOpen { get; set; }
    [Reactive] public partial bool IsCustomImportMode { get; set; }
    [Reactive] public partial bool IsEditingCustomStation { get; set; }
    [Reactive] public partial string? EditingCustomStationUuid { get; set; }
    [Reactive] public partial string CustomStationUrl { get; set; } = string.Empty;
    [Reactive] public partial string CustomStationName { get; set; } = string.Empty;
    [Reactive] public partial string CustomStationTags { get; set; } = string.Empty;
    [Reactive] public partial string CustomStationCodec { get; set; } = "MP3";
    [Reactive] public partial string CustomStationBitrateText { get; set; } = string.Empty;
    [Reactive] public partial bool IsProbingStream { get; set; }
    [Reactive] public partial string ProbeStatusText { get; set; } = string.Empty;
    [Reactive] public partial bool ProbeIsWarning { get; set; }
    [Reactive] public partial string ImportSummaryText { get; set; } = string.Empty;
    [Reactive] public partial bool HasImportPreview { get; set; }
    public ObservableCollection<RadioStation> ImportPreviewStations { get; } = new();
    [Reactive] public partial string FavoriteFilterText { get; set; } = string.Empty;
    [Reactive] public partial FavoriteSortOption? SelectedFavoriteSortOption { get; set; }
    [Reactive] public partial int FavoriteSubTabIndex { get; set; } // 0=歌曲, 1=电台, 2=最近播放
    [Reactive] public partial bool IsFavoriteSongsSubTab { get; set; } = true;
    [Reactive] public partial bool HasVisibleFavoriteTracks { get; set; }
    [Reactive] public partial bool HasFavoriteStations { get; set; }
    [Reactive] public partial string FavoriteSongStatusMessage { get; set; } = string.Empty;
    [Reactive] public partial string FavoriteStationStatusMessage { get; set; } = string.Empty;
    [Reactive] public partial string FavoriteSongsTabTitle { get; set; } = AppLanguage.T("歌曲 (0)", "Songs (0)");
    [Reactive] public partial string FavoriteStationsTabTitle { get; set; } = AppLanguage.T("电台 (0)", "Radio (0)");

    public ReactiveCommand<int, Unit> SetFavoriteSubTabCommand { get; }
    public ReactiveCommand<string?, Unit> OpenExternalUrlCommand { get; }
    internal Action<string> OpenExternalUrl { get; set; } = OpenExternalUrlSafe;

    public ReactiveCommand<Unit, Unit> SearchRadioStationsCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshRadioStationsCommand { get; }
    public ReactiveCommand<RadioStation, Unit> PlayRadioStationCommand { get; }
    public ReactiveCommand<RadioStation, Unit> FavoriteRadioStationCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenAddCustomStationCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseCustomStationPanelCommand { get; }
    public ReactiveCommand<Unit, Unit> SwitchToManualAddModeCommand { get; }
    public ReactiveCommand<Unit, Unit> SwitchToFileImportModeCommand { get; }
    public ReactiveCommand<Unit, Unit> ProbeCustomStreamCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveCustomStationOnlyCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveAndPlayCustomStationCommand { get; }
    public ReactiveCommand<Unit, Unit> ConfirmImportCustomStationsCommand { get; }
    public ReactiveCommand<RadioStation, Unit> EditCustomStationCommand { get; }
    public ReactiveCommand<RadioStation, Unit> DeleteCustomStationCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshPodcastCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenPodcastSubscribeCommand { get; }
    public ReactiveCommand<Unit, Unit> ClosePodcastSubscribeCommand { get; }
    public ReactiveCommand<Unit, Unit> SwitchToPodcastSubscribeModeCommand { get; }
    public ReactiveCommand<Unit, Unit> SwitchToPodcastOpmlModeCommand { get; }
    public ReactiveCommand<Unit, Unit> SubscribePodcastCommand { get; }
    public ReactiveCommand<Unit, Unit> UnsubscribePodcastCommand { get; }
    public ReactiveCommand<PodcastEpisode, Unit> PlayPodcastEpisodeCommand { get; }
    public ReactiveCommand<PodcastEpisode, Unit> PlayPodcastFromStartCommand { get; }
    public ReactiveCommand<PodcastEpisode, Unit> DigestPodcastEpisodeCommand { get; }

    public ReactiveCommand<Track, Unit> RemoveTrackCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveSelectedTracksCommand { get; }
    public ReactiveCommand<Unit, Unit> FavoriteSelectedTracksCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearPlaylistCommand { get; }
    [Reactive] public partial List<SearchSourceFilterOption> SearchSourceFilters { get; set; } = new();
    [Reactive] public partial bool HasMultipleSearchSources { get; set; }
    [Reactive] public partial string? SelectedSearchProviderId { get; set; }

    public ReactiveCommand<SearchSourceFilterOption, Unit> SelectSearchSourceFilterCommand { get; }
    public ReactiveCommand<Unit, Unit> SearchCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowPlaylistCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowFavoritesCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> PlayOnlineCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> AddOnlineCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> SaveEditionCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> PlaySearchNextCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> AddSearchToQueueCommand { get; }
    public ReactiveCommand<Track, Unit> ToggleFavoriteCommand { get; }
    public ReactiveCommand<Track, Unit> PlayFavoriteCommand { get; }
    public ReactiveCommand<Track, Unit> PlayFromLibraryCommand { get; }
    public ReactiveCommand<Track, Unit> PlayTrackNextCommand { get; }
    public ReactiveCommand<Track, Unit> EnqueueTrackCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshKugouPlaylistsCommand { get; }
    public ReactiveCommand<Unit, Unit> ImportKugouPlaylistCommand { get; }
    public ReactiveCommand<Unit, Unit> PlayKugouPlaylistCommand { get; }
    public ReactiveCommand<Unit, Unit> ShuffleKugouPlaylistCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> PlayKugouTrackCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> PlayKugouNextCommand { get; }
    public ReactiveCommand<OnlineTrack, Unit> AddKugouToQueueCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowAllLibraryTracksCommand { get; }

    public PlaylistViewModel(
        IAudioService audioService,
        IMusicSearchService musicSearchService,
        string? playlistFile = null,
        Func<string, string, Task>? writeAllTextAsync = null,
        IKugouPlaylistService? kugouPlaylistService = null,
        LocalLibraryProvider? localLibrary = null,
        IRadioBrowserService? radioBrowserService = null,
        ICustomRadioStorage? customRadioStorage = null,
        IRadioStreamProbeService? radioStreamProbeService = null,
        IPlaylistFileParser? playlistFileParser = null,
        IPodcastRssService? podcastRssService = null,
        IPodcastStorage? podcastStorage = null,
        IPodcastOpmlService? podcastOpmlService = null)
    {
        _audioService = audioService;
        _musicSearchService = musicSearchService;
        _kugouPlaylistService = kugouPlaylistService;
        _localLibrary = localLibrary;
        _radioBrowserService = radioBrowserService;
        _customRadioStorage = customRadioStorage;
        _radioStreamProbeService = radioStreamProbeService;
        _playlistFileParser = playlistFileParser;
        _podcastRssService = podcastRssService;
        _podcastStorage = podcastStorage;
        _podcastOpmlService = podcastOpmlService ?? new PodcastOpmlService();
        _playlistFile = playlistFile ?? DefaultPlaylistFile;
        _playlistDir = Path.GetDirectoryName(_playlistFile) ?? DefaultPlaylistDir;
        _customWriter = writeAllTextAsync != null;
        _writeAllTextAsync = writeAllTextAsync ?? ((path, contents) => File.WriteAllTextAsync(path, contents));

        RemoveTrackCommand = ReactiveCommand.Create<Track>(track =>
        {
            RemoveTrackCore(track);
            _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
        });

        RemoveSelectedTracksCommand = ReactiveCommand.Create(() =>
        {
            var selected = SelectedLibraryTracks.Where(Tracks.Contains).ToList();
            if (selected.Count == 0) return;
            foreach (var track in selected)
                RemoveTrackCore(track, refreshView: false);
            ApplyLibraryPlaylistFilter();
            SelectedLibraryTracks.Clear();
            _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
            var removedCount = selected.Count;
        });

        FavoriteSelectedTracksCommand = ReactiveCommand.Create(() =>
        {
            var selected = SelectedLibraryTracks.Where(Tracks.Contains).ToList();
            var added = 0;
            foreach (var track in selected)
            {
                if (_favoriteIds.Contains(track.Id)) continue;
                _favoriteIds.Add(track.Id);
                track.IsFavorite = true;
                if (!Favorites.Contains(track))
                    Favorites.Add(track);
                ApplyFavoriteFilterAndSort();
                added++;
            }
            if (added > 0)
                _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
            var addedCount = added;
            SetLocalLibraryStatus(addedCount > 0
                ? () => AppLanguage.T($"已收藏 {addedCount} 首。", $"Favorited {addedCount} track(s).")
                : () => AppLanguage.T("所选歌曲都已在收藏中。", "All selected tracks are already favorites."));
        });

        // 清空为破坏性操作（连带清收藏与同步歌单映射）：5 秒内再点一次确认，
        // 逐字复用 SettingsViewModel.ResetListenerProfile 的武装模式——命令体必须同步
        // （CreateFromTask 执行期间的再次 Execute 会被忽略，确认点击会失效）
        ClearPlaylistCommand = ReactiveCommand.Create(() =>
        {
            if (Interlocked.CompareExchange(ref _clearPlaylistArmed, 1, 0) != 0)
            {
                Interlocked.Increment(ref _clearPlaylistArmVersion);
                Interlocked.Exchange(ref _clearPlaylistArmed, 0);
                ClearPlaylistButtonText = AppLanguage.T("清空歌单", "Clear playlist");
                ClearPlaylistCore();
                return;
            }

            ClearPlaylistButtonText = AppLanguage.T("再次点击确认", "Click again to confirm");
            SetLocalLibraryStatus(() => AppLanguage.T(
                "将清空歌单、收藏与同步歌单，5 秒内再次点击确认。",
                "This clears the playlist, favorites and synced playlists. Click again within 5 seconds to confirm."));
            var version = Interlocked.Increment(ref _clearPlaylistArmVersion);
            // Timer 用默认调度器（测试环境 MainThreadScheduler 可能是 Immediate，dueTime 会被忽略），
            // 回调再切回 UI 线程；版本号防 stale 解除
            Observable.Timer(TimeSpan.FromSeconds(5))
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ =>
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    if (version != Volatile.Read(ref _clearPlaylistArmVersion)) return;
                    if (Interlocked.CompareExchange(ref _clearPlaylistArmed, 0, 1) == 1)
                        ClearPlaylistButtonText = AppLanguage.T("清空歌单", "Clear playlist");
                });
        });

        ShowPlaylistCommand = ReactiveCommand.Create(() =>
        {
            TabIndex = 0;
        });

        ShowFavoritesCommand = ReactiveCommand.Create(() =>
        {
            TabIndex = 1;
        });

        SelectSearchSourceFilterCommand = ReactiveCommand.CreateFromTask<SearchSourceFilterOption>(async option =>
        {
            if (option is null) return;
            var changed = !string.Equals(SelectedSearchProviderId, option.ProviderId, StringComparison.OrdinalIgnoreCase);
            SelectedSearchProviderId = option.ProviderId;
            RefreshSearchSourceFilters();
            if (changed)
            {
                if (!string.IsNullOrWhiteSpace(SearchText))
                    await SearchAsync();
                else
                    CancelActiveSearch();
            }
        });

        _onProviderConfigChanged = (_, _) =>
        {
            void Refresh()
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                RefreshSearchSourceFilters();
                if (IsRematching)
                {
                    EndRematch();
                    SetSearchStatus(() => AppLanguage.T("音源已更改，请重新匹配。", "Sources changed. Find versions again."));
                    return;
                }
                if (!_isSearching && !_canRetrySearch && Volatile.Read(ref _slowSearchCts) == null) return;
                CancelActiveSearch();
                SetSearchStatus(() => AppLanguage.T("音源已更改，请重新搜索。", "Sources changed. Search again."));
            }
            if (Avalonia.Application.Current != null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                Avalonia.Threading.Dispatcher.UIThread.Post(Refresh);
            else Refresh();
        };
        if (_musicSearchService is Services.Music.IMusicSourceBroker filterBroker)
            filterBroker.ProviderConfigurationChanged += _onProviderConfigChanged;
        RefreshSearchSourceFilters();

        SearchCommand = ReactiveCommand.CreateFromTask(SearchAsync);
        RefreshKugouPlaylistsCommand = ReactiveCommand.CreateFromTask(
            () => LoadKugouPlaylistsAsync(force: true));
        ImportKugouPlaylistCommand = ReactiveCommand.CreateFromTask(ImportSelectedKugouPlaylistAsync);
        PlayKugouPlaylistCommand = ReactiveCommand.Create(() =>
        {
            var ordered = GetOrderedKugouPlaylistTracks();
            if (ordered.Count == 0) return;
            var startIndex = _audioService.IsShuffled ? Random.Shared.Next(ordered.Count) : 0;
            StartKugouPlayback(ordered, startIndex, shuffle: false);
        });
        ShuffleKugouPlaylistCommand = ReactiveCommand.Create(() =>
        {
            var ordered = GetOrderedKugouPlaylistTracks();
            StartKugouPlayback(ordered, 0, shuffle: true);
        });
        PlayKugouTrackCommand = ReactiveCommand.Create<OnlineTrack>(track =>
        {
            var ordered = GetOrderedKugouPlaylistTracks();
            var index = ordered.IndexOf(track);
            if (index >= 0) StartKugouPlayback(ordered, index, shuffle: false);
        });
        PlayKugouNextCommand = ReactiveCommand.Create<OnlineTrack>(track =>
        {
            _audioService.PlayNextInQueue(track.ToTrack(string.Empty));
            SetKugouStatus(() => AppLanguage.T($"《{track.Title}》将在下一首播放。", $"\"{track.Title}\" will play next."));
        });
        AddKugouToQueueCommand = ReactiveCommand.Create<OnlineTrack>(track =>
        {
            _audioService.AddToQueue(track.ToTrack(string.Empty));
            SetKugouStatus(() => AppLanguage.T($"已将《{track.Title}》加入队列末尾。", $"Added \"{track.Title}\" to the end of the queue."));
        });
        ShowAllLibraryTracksCommand = ReactiveCommand.Create(() => { SelectedSyncedPlaylist = null; });

        PlayOnlineCommand = ReactiveCommand.CreateFromTask<OnlineTrack>(PlayOnlineAsync);

        PlaySearchNextCommand = ReactiveCommand.Create<OnlineTrack>(track =>
        {
            _audioService.PlayNextInQueue(track.ToTrack(string.Empty));
            SetSearchStatus(() => AppLanguage.T($"《{track.Title}》将在下一首播放。", $"\"{track.Title}\" will play next."));
        });
        AddSearchToQueueCommand = ReactiveCommand.Create<OnlineTrack>(track =>
        {
            _audioService.AddToQueue(track.ToTrack(string.Empty));
            SetSearchStatus(() => AppLanguage.T($"已将《{track.Title}》加入队列末尾。", $"Added \"{track.Title}\" to the end of the queue."));
        });

        SaveEditionCommand = ReactiveCommand.CreateFromTask<OnlineTrack>(SaveEditionAsync);
        AddOnlineCommand = ReactiveCommand.CreateFromTask<OnlineTrack>(async track =>
        {
            CancelActiveSearch();
            try
            {
                SetSearchStatus(() => AppLanguage.T($"正在添加《{track.Title}》...", $"Adding \"{track.Title}\"..."));
                if (await CheckOfflineOrUnapprovedAsync(track)) return;
                var t = await ResolvePlayableTrackAsync(track);
                if (t == null)
                {
                    SetSearchStatus(() => AppLanguage.T("这首歌暂时无法获取播放地址，换一个结果试试。", "Couldn't get a playable URL for this track; try another result."));
                    return;
                }

                // Check if already in playlist (stable identity, not the temporary URL)
                var existing = Tracks.FirstOrDefault(existingTrack => MatchesOnlineTrack(existingTrack, track));
                if (existing != null)
                {
                    SetSearchStatus(() => AppLanguage.T("这首歌已经在播放列表里了。", "Already in the playlist."));
                    return;
                }

                Tracks.Add(t);
                _audioService.AddTracks(new[] { t });
                // 在播曲经此入库时 AddTracks 的合并不发 TrackChanged（仅歌单从空填充的
                // 首次通知例外，与订阅重算幂等），补发一次标记确保落标（同 AddExternalTrack）
                UpdateNowPlayingMarker(_audioService.CurrentTrack);
                // 保存失败必须可见：与 ImportKugouPlaylistAsync 同口径，否则磁盘满/文件
                // 被占用时用户看到"已添加"，重启后静默丢失
                var saveSucceeded = await TrySaveAsync();
                SetSearchStatus(() => saveSucceeded
                    ? AppLanguage.T($"已添加《{track.Title}》。", $"Added \"{track.Title}\".")
                    : AppLanguage.T($"已添加《{track.Title}》到本会话，但保存失败；请重试添加。",
                        $"Added \"{track.Title}\" for this session, but saving failed; retry."));
            }
            catch (OperationCanceledException)
            {
                // 关闭窗口等场景的取消，不需要用户可见的错误提示
            }
            catch (Exception ex)
            {
                // ReactiveCommand 异常若无订阅者会落入 RxApp.DefaultExceptionHandler 直接抛出
                Log.Warning(ex, "Failed to add online track {Title}", track.Title);
                SetSearchStatus(() => AppLanguage.T($"添加《{track.Title}》失败，请稍后重试。", $"Failed to add \"{track.Title}\"; try again later."));
            }
        });

        ToggleFavoriteCommand = ReactiveCommand.Create<Track>(track =>
        {
            if (track == null || track.IsPodcastEpisode)
                return;

            var playlistTrack = FindMatchingTrack(track)
                ?? Favorites.FirstOrDefault(t =>
                    (!string.IsNullOrWhiteSpace(track.Id) && string.Equals(t.Id, track.Id, StringComparison.OrdinalIgnoreCase)) ||
                    MusicIdentity.IsSameSource(t.SourceId, track.SourceId))
                ?? track;
            if (!playlistTrack.IsLiveStream && !Tracks.Contains(playlistTrack))
                Tracks.Add(playlistTrack);

            if (_favoriteIds.Contains(playlistTrack.Id))
            {
                _favoriteIds.Remove(playlistTrack.Id);
                playlistTrack.IsFavorite = false;
                track.IsFavorite = false;
                Favorites.Remove(playlistTrack);
                for (var i = Favorites.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(Favorites[i].Id, playlistTrack.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        Favorites[i].IsFavorite = false;
                        Favorites.RemoveAt(i);
                    }
                }
            }
            else
            {
                _favoriteIds.Add(playlistTrack.Id);
                playlistTrack.IsFavorite = true;
                track.IsFavorite = true;
                if (!Favorites.Contains(playlistTrack))
                    Favorites.Add(playlistTrack);
            }
            ApplyFavoriteFilterAndSort();
            var stationInList = RadioStations.FirstOrDefault(s =>
                string.Equals(RadioStation.SourcePrefix + s.StationUuid, playlistTrack.Id, StringComparison.OrdinalIgnoreCase));
            if (stationInList != null)
                stationInList.IsFavorite = playlistTrack.IsFavorite;
            _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
        });

        PlayFavoriteCommand = ReactiveCommand.Create<Track>(track =>
        {
            if (track.IsLiveStream)
            {
                // 直播电台必须走瞬态播放上下文，避免混入主歌单并在后续随机/切歌时被抽中
                _audioService.PlayOneShot(track, AppLanguage.T("网络电台", "Internet Radio"));
                return;
            }

            var songsOnly = VisibleFavoriteTracks.Where(t => !t.IsLiveStream).ToList();
            if (songsOnly.Count == 0)
                songsOnly = Favorites.Where(t => !t.IsLiveStream).ToList();

            var startIndex = songsOnly.IndexOf(track);
            if (startIndex < 0)
                startIndex = 0;
            _audioService.StartPlaybackContext(songsOnly, startIndex, shuffle: false,
                AppLanguage.T("收藏", "Favorites"));
        });

        // 主歌单行内 ▶ 承接原"点行即播"（多选模式下点行=选中，不再触发播放）
        PlayFromLibraryCommand = ReactiveCommand.Create<Track>(track =>
        {
            if (Tracks.Contains(track))
                _audioService.PlayTrack(track);
        });

        // 下一首播/加队列：主歌单与收藏行共用（收藏曲必在主歌单内）
        PlayTrackNextCommand = ReactiveCommand.Create<Track>(track =>
        {
            _audioService.PlayNextInQueue(track);
            var nextTitle = track.Title;
            SetLocalLibraryStatus(() => AppLanguage.T($"《{nextTitle}》将在下一首播放。", $"\"{nextTitle}\" will play next."));
        });
        EnqueueTrackCommand = ReactiveCommand.Create<Track>(track =>
        {
            _audioService.AddToQueue(track);
            var queuedTitle = track.Title;
            SetLocalLibraryStatus(() => AppLanguage.T($"已将《{queuedTitle}》加入队列末尾。", $"Added \"{queuedTitle}\" to the end of the queue."));
        });

        // 在播标记：TrackChanged 可能从 LibVLC 事件线程触发，必须编组回 UI 线程再改 UI 态
        _nowPlayingSub = _audioService.TrackChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(track =>
            {
                UpdateNowPlayingMarker(track);
                RefreshKugouNowPlayingHint();
            });

        _libraryFilterSub = this.WhenAnyValue(x => x.LibraryFilterText)
            .Throttle(TimeSpan.FromMilliseconds(120), RxApp.MainThreadScheduler)
            .Subscribe(_ => ApplyLibraryPlaylistFilter());

        // 选择云端歌单后按需读取曲目；Switch 会取消仍在进行的上一个选择，避免旧响应覆盖新选择。
        _selectedKugouPlaylistSub = this.WhenAnyValue(x => x.SelectedKugouPlaylist)
            .WhereNotNull()
            .Select(playlist => Observable.FromAsync(cancellationToken =>
                LoadKugouPlaylistTracksAsync(playlist, cancellationToken)))
            .Switch()
            .Subscribe(_ => { }, ex => Log.Warning(ex, "Kugou playlist selection stream failed"));

        RebuildKugouSortOptions();

        _kugouFilterSub = this.WhenAnyValue(x => x.KugouFilterText)
            .Throttle(TimeSpan.FromMilliseconds(120), RxApp.MainThreadScheduler)
            .Subscribe(_ => ApplyKugouFilterAndSort());
        _kugouSortSub = this.WhenAnyValue(x => x.SelectedKugouSortOption)
            .Subscribe(_ =>
            {
                if (!_suppressKugouSortApply)
                    ApplyKugouFilterAndSort();
            });
        _selectedSyncedPlaylistSub = this.WhenAnyValue(x => x.SelectedSyncedPlaylist)
            .Subscribe(_ => ApplyLibraryPlaylistFilter());

        SearchRadioStationsCommand = ReactiveCommand.CreateFromTask(SearchRadioStationsAsync);
        RefreshRadioStationsCommand = ReactiveCommand.CreateFromTask(() =>
        {
            var key = SelectedRadioCategory?.Key ?? "lofi";
            return LoadRadioStationsByCategoryAsync(key, force: true);
        });
        PlayRadioStationCommand = ReactiveCommand.Create<RadioStation>(PlayRadioStation);
        OpenExternalUrlCommand = ReactiveCommand.Create<string?>(url =>
        {
            if (TrackAttribution.TryNormalizeHttpUrl(url, out var normalized))
                OpenExternalUrl(normalized);
        });
        FavoriteRadioStationCommand = ReactiveCommand.Create<RadioStation>(FavoriteRadioStation);
        OpenAddCustomStationCommand = ReactiveCommand.Create(OpenAddCustomStationPanel);
        CloseCustomStationPanelCommand = ReactiveCommand.Create(CloseCustomStationPanel);
        SwitchToManualAddModeCommand = ReactiveCommand.Create(() => { IsCustomImportMode = false; });
        SwitchToFileImportModeCommand = ReactiveCommand.Create(() => { IsCustomImportMode = true; });
        ProbeCustomStreamCommand = ReactiveCommand.CreateFromTask(ProbeCustomStreamAsync);
        SaveCustomStationOnlyCommand = ReactiveCommand.CreateFromTask(() => SaveCustomStationAsync(playAfterSave: false));
        SaveAndPlayCustomStationCommand = ReactiveCommand.CreateFromTask(() => SaveCustomStationAsync(playAfterSave: true));
        ConfirmImportCustomStationsCommand = ReactiveCommand.CreateFromTask(ConfirmImportCustomStationsAsync);
        EditCustomStationCommand = ReactiveCommand.Create<RadioStation>(OpenEditCustomStationPanel);
        DeleteCustomStationCommand = ReactiveCommand.CreateFromTask<RadioStation>(DeleteCustomStationAsync);
        RefreshPodcastCommand = ReactiveCommand.CreateFromTask(() =>
            SelectedPodcastFeed != null ? LoadPodcastEpisodesAsync(SelectedPodcastFeed, forceRefresh: true) : LoadInitialPodcastsAsync());
        OpenPodcastSubscribeCommand = ReactiveCommand.Create(OpenPodcastSubscribePanel);
        ClosePodcastSubscribeCommand = ReactiveCommand.Create(ClosePodcastSubscribePanel);
        SwitchToPodcastSubscribeModeCommand = ReactiveCommand.Create(() =>
        {
            IsPodcastOpmlMode = false;
            PodcastSubscribeError = string.Empty;
            PodcastOpmlStatusText = string.Empty;
            PodcastOpmlIsWarning = false;
        });
        SwitchToPodcastOpmlModeCommand = ReactiveCommand.Create(() =>
        {
            IsPodcastOpmlMode = true;
            PodcastSubscribeError = string.Empty;
            PodcastOpmlStatusText = string.Empty;
            PodcastOpmlIsWarning = false;
        });
        SubscribePodcastCommand = ReactiveCommand.CreateFromTask(SubscribePodcastAsync);
        UnsubscribePodcastCommand = ReactiveCommand.CreateFromTask(UnsubscribeCurrentPodcastAsync);
        PlayPodcastEpisodeCommand = ReactiveCommand.CreateFromTask<PodcastEpisode>(ep => PlayPodcastEpisodeAsync(ep, fromStart: false));
        PlayPodcastFromStartCommand = ReactiveCommand.CreateFromTask<PodcastEpisode>(ep => PlayPodcastEpisodeAsync(ep, fromStart: true));
        DigestPodcastEpisodeCommand = ReactiveCommand.Create<PodcastEpisode>(ep => PodcastDigestRequested?.Invoke(ep));

        SetFavoriteSubTabCommand = ReactiveCommand.Create<int>(idx => FavoriteSubTabIndex = idx);
        PlayRecentCommand = ReactiveCommand.Create<Track>(PlayRecent);
        ClearRecentCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (!ConfirmRecentClear) { ConfirmRecentClear = true; return; }
            ConfirmRecentClear = false;
            await RefreshRecentAsync(clear: true);
        });
        CancelRecentClearCommand = ReactiveCommand.Create(() => { ConfirmRecentClear = false; });
        this.WhenAnyValue(x => x.TabIndex, x => x.FavoriteSubTabIndex).Subscribe(tabs =>
        {
            ConfirmRecentClear = false;
            if (TabIndex == 1 && FavoriteSubTabIndex == 2) _ = RefreshRecentAsync();
        });
        this.WhenAnyValue(x => x.FavoriteSubTabIndex)
            .Subscribe(idx => IsFavoriteSongsSubTab = idx == 0);
        this.WhenAnyValue(x => x.TabIndex, x => x.IsFavoriteSongsSubTab)
            .Subscribe(_ => RefreshBatchLabel());

        RebuildFavoriteSortOptions();

        _favoriteFilterSub = this.WhenAnyValue(x => x.FavoriteFilterText)
            .Throttle(TimeSpan.FromMilliseconds(120), RxApp.MainThreadScheduler)
            .Subscribe(_ => ApplyFavoriteFilterAndSort());

        _favoriteSortSub = this.WhenAnyValue(x => x.SelectedFavoriteSortOption)
            .Subscribe(_ => ApplyFavoriteFilterAndSort());

        _podcastFilterSub = this.WhenAnyValue(x => x.PodcastFilterText)
            .Throttle(TimeSpan.FromMilliseconds(120), RxApp.MainThreadScheduler)
            .Subscribe(_ => ApplyPodcastFilter());

        this.WhenAnyValue(x => x.SelectedPodcastFeed)
            .Subscribe(feed =>
            {
                if (_suppressPodcastSelectionLoad || feed == null)
                    return;
                _ = LoadPodcastEpisodesAsync(feed);
            });

        PopulateRadioCategories();
        SelectedRadioCategory = RadioCategories.FirstOrDefault(c => c.Key == "lofi") ?? RadioCategories.FirstOrDefault();
        _currentCategoryKey = SelectedRadioCategory?.Key ?? "lofi";

        this.WhenAnyValue(x => x.SelectedRadioCategory)
            .WhereNotNull()
            .Skip(1)
            .Subscribe(category =>
            {
                if (category.Key == _currentCategoryKey)
                    return;
                _currentCategoryKey = category.Key;
                RadioSearchText = string.Empty;
                _ = LoadRadioStationsByCategoryAsync(category.Key);
            });

        // Auto-save when tracks change (skip during initial load)
        Tracks.CollectionChanged += OnTracksChanged;

        _onLanguageChanged = () =>
        {
            this.RaisePropertyChanged(nameof(RecentTitle));
            this.RaisePropertyChanged(nameof(DailyLabel));
            this.RaisePropertyChanged(nameof(RecentClearLabel));
            this.RaisePropertyChanged(nameof(RecentConfirmLabel));
            if (TabIndex == 1 && FavoriteSubTabIndex == 2) _ = RefreshRecentAsync();
            foreach (var track in Tracks)
                track.RefreshLocalization();
            foreach (var track in Favorites)
                track.RefreshLocalization();
            // OnlineTrack 无 INPC：搜索结果按新语言重绑（酷狗曲目列表由下方 ApplyKugouFilterAndSort 重建）
            RebindOnlineTracks(SearchResults);
            // 搜索进行中保留"搜索中..."文案，结束后由 finally 按新语言复位
            if (IsRematching) UpdateRematchHint();
            if (!IsSearching)
                SearchButtonText = SearchActionText;
            if (_searchStatusFactory != null)
                SearchStatusMessage = _searchStatusFactory();
            if (_kugouStatusFactory != null)
                KugouStatusMessage = _kugouStatusFactory();
            ClearPlaylistButtonText = Volatile.Read(ref _clearPlaylistArmed) == 1
                ? AppLanguage.T("再次点击确认", "Click again to confirm")
                : AppLanguage.T("清空歌单", "Clear playlist");
            if (_localLibraryStatusFactory != null)
                LocalLibraryStatus = _localLibraryStatusFactory();
            if (_radioStatusFactory != null)
                RadioStatusMessage = _radioStatusFactory();
            if (_podcastStatusFactory != null)
                PodcastStatusMessage = _podcastStatusFactory();
            foreach (var episode in _allPodcastEpisodes)
                episode.RefreshLocalization();
            PopulateRadioCategories();
            RebuildKugouSortOptions();
            ApplyKugouFilterAndSort();
            RebuildFavoriteSortOptions();
            ApplyFavoriteFilterAndSort();
            RefreshSearchSourceFilters();
        };
        AppLanguage.Changed += _onLanguageChanged;
        _searchTextSub = this.WhenAnyValue(x => x.SearchText).Skip(1)
            .Subscribe(_ =>
            {
                if (IsRematching) EndRematch();
                if (!_isSearching && !_canRetrySearch && Volatile.Read(ref _slowSearchCts) == null) return;
                CancelActiveSearch();
                SetSearchStatus(() => AppLanguage.T(
                    "搜索词已更改，请重新搜索。", "Query changed; search again."));
            });
    }

    /// <summary>清空并重添同一批 OnlineTrack：触发集合通知让行模板重新读取计算型显示属性。</summary>
    private static void RebindOnlineTracks(System.Collections.ObjectModel.ObservableCollection<OnlineTrack> collection)
    {
        if (collection.Count == 0)
            return;

        var snapshot = collection.ToList();
        collection.Clear();
        foreach (var item in snapshot)
            collection.Add(item);
    }

    private void OnTracksChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        ApplyLibraryPlaylistFilter();
        if (Volatile.Read(ref _disposed) == 0 && !_isLoading)
            _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// 多步状态清理期间抑制 Tracks 变更触发的自动保存，由调用方在清理完成后统一保存一次，
    /// 避免中间不一致快照（如已删曲目但收藏/同步歌单未清理）落盘。
    /// </summary>
    private void MutateWithoutAutosave(Action mutate)
    {
        // 加载期间 OnTracksChanged 已被 LoadAsync 摘除：这里不能再 += 回去，
        // 否则 LoadAsync 收尾再次 += 会造成双订阅（每次变更双倍过滤/保存）
        if (_isLoading)
        {
            mutate();
            return;
        }

        Tracks.CollectionChanged -= OnTracksChanged;
        try
        {
            mutate();
        }
        finally
        {
            Tracks.CollectionChanged += OnTracksChanged;
            ApplyFavoriteFilterAndSort();
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || _isLoading)
            return;

        _isLoading = true;
        var loadCompleted = false;
        _futureFormatSkipped = false;
        // 加载的 await 窗口内窗口已可见可交互：记录进入加载时的快照，
        // 应用文件数据后把窗口内新增的曲目/收藏合并回来，否则被 Clear 静默丢弃并固化
        var tracksAtLoadStart = Tracks.ToList();
        var favoriteIdsAtLoadStart = _favoriteIds.ToHashSet();
        Tracks.CollectionChanged -= OnTracksChanged;
        try
        {
            if (!File.Exists(_playlistFile))
            {
                loadCompleted = true;
                return;
            }

            var json = await File.ReadAllTextAsync(_playlistFile, cancellationToken);
            var data = JsonSerializer.Deserialize<PlaylistData>(json);
            if (data == null || data.Tracks == null)
                return;

            if (data.Version > PlaylistData.CurrentVersion)
            {
                // 未来格式不能由旧版应用降级回写，否则未知字段会被静默删除。
                // 本会话内随后的任何自动保存也必须拒绝，否则首个列表操作就会覆盖未来格式文件。
                Log.Warning(
                    "Playlist version {Version} is newer than supported version {CurrentVersion}; loading skipped and saves disabled for this session",
                    data.Version,
                    PlaylistData.CurrentVersion);
                _futureFormatSkipped = true;
                return;
            }

            // 旧格式在内存中一次性迁移为当前版本；首次成功回写前由 SaveAsync 留一代对应版本的备份。
            // 无 Version 字段的历史文件视为 v1。
            if (data.Version < PlaylistData.CurrentVersion)
                _pendingLegacyVersion = Math.Max(1, data.Version);

            // 必须在 Clear 之前捕获窗口内新增的收藏：Clear 之后差集恒为空，窗口内点收藏会被静默回滚
            var lateFavoriteIds = _favoriteIds.Where(id => !favoriteIdsAtLoadStart.Contains(id)).ToList();
            _favoriteIds.Clear();
            if (data.FavoriteIds != null && data.FavoriteIds.Count > 0)
            {
                foreach (var id in data.FavoriteIds)
                    _favoriteIds.Add(id);
            }
            else
            {
                // Backward compat: load from legacy IsFavorite field
                foreach (var item in data.Tracks)
                    if (item.IsFavorite && !string.IsNullOrEmpty(item.Id))
                        _favoriteIds.Add(item.Id);
            }

            // 窗口内（读取/反序列化期间）新增的曲目：合并回放，避免丢更新（收藏差集已在 Clear 前捕获）
            var lateAddedTracks = Tracks.Where(t => !tracksAtLoadStart.Contains(t)).ToList();

            Tracks.Clear();
            Favorites.Clear();
        ApplyFavoriteFilterAndSort();
            SyncedPlaylists.Clear();
            // 旧实例全部换血：在播标记指向的实例即将失效，清除防幽灵高亮
            if (_nowPlayingListTrack != null)
            {
                _nowPlayingListTrack.IsNowPlaying = false;
                _nowPlayingListTrack = null;
            }

            foreach (var playlist in data.SyncedPlaylists ?? new List<SyncedPlaylistData>())
            {
                if (string.IsNullOrWhiteSpace(playlist.ProviderId) ||
                    string.IsNullOrWhiteSpace(playlist.RemoteId))
                    continue;
                SyncedPlaylists.Add(new SyncedPlaylistInfo
                {
                    Id = playlist.Id,
                    ProviderId = playlist.ProviderId,
                    RemoteId = playlist.RemoteId,
                    Name = playlist.Name,
                    TrackSourceIds = (playlist.TrackSourceIds ?? new List<string>())
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    LastSyncedAt = playlist.LastSyncedAt
                });
            }

            foreach (var item in data.Tracks)
            {
                var sourceId = ResolvePersistedSourceId(item);
                if (!string.IsNullOrEmpty(sourceId))
                {
                    // 在线曲目：磁盘上的 FilePath 可能是过期签名直链，读取时即丢弃，播放前懒解析
                    var track = new Track
                    {
                        Id = item.Id,
                        Title = item.Title,
                        Artist = item.Artist,
                        Album = item.Album,
                        Duration = TimeSpan.FromMilliseconds(item.DurationMs),
                        FilePath = string.Empty,
                        SourceId = sourceId,
                        ProviderMetadata = item.Provider?.Metadata == null
                            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(item.Provider.Metadata, StringComparer.OrdinalIgnoreCase),
                        IsFavorite = _favoriteIds.Contains(item.Id) || item.IsFavorite
                    };
                    if (LegacyMusicData.IsUnavailable(sourceId))
                        track.SetPlaybackFailure(Services.Music.PlaybackFailureKind.SourceUnavailable);
                    if (track.ProviderMetadata.TryGetValue("codec", out var codecVal) && !string.IsNullOrWhiteSpace(codecVal))
                        track.DeclaredCodec = codecVal.ToUpperInvariant();
                    if (track.ProviderMetadata.TryGetValue("bitrate", out var brVal) && int.TryParse(brVal, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var br) && br > 0)
                        track.DeclaredBitrateKbps = br;
                    if (track.IsLiveStream && track.ProviderMetadata.TryGetValue("stream_url", out var su) && !string.IsNullOrWhiteSpace(su))
                        track.FilePath = su;
                    // 仅存在于 legacy IsFavorite 字段的收藏要并入 _favoriteIds：保存侧只看它，
                    // 否则先显示为已收藏、首次保存即被静默清除（空 Id 与 legacy 回填路径同口径排除）
                    if (track.IsFavorite && !string.IsNullOrEmpty(track.Id))
                        _favoriteIds.Add(track.Id);
                    Tracks.Add(track);
                    if (track.IsFavorite)
                        Favorites.Add(track);
                }
                else if (!string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath))
                {
                    var track = new Track
                    {
                        Id = item.Id,
                        Title = item.Title,
                        Artist = item.Artist,
                        Album = item.Album,
                        Duration = TimeSpan.FromMilliseconds(item.DurationMs),
                        FilePath = item.FilePath,
                        IsFavorite = _favoriteIds.Contains(item.Id) || item.IsFavorite
                    };
                    // 同上：legacy 收藏并入 _favoriteIds，保证显示与持久化同一数据源
                    if (track.IsFavorite && !string.IsNullOrEmpty(track.Id))
                        _favoriteIds.Add(track.Id);
                    Tracks.Add(track);
                    if (track.IsFavorite)
                        Favorites.Add(track);
                }
            }

            // 合并加载窗口内新增的曲目/收藏（按既有宽松口径查重，避免与文件数据重复入列）
            foreach (var late in lateAddedTracks)
            {
                if (FindMatchingTrack(late) != null)
                    continue;
                Tracks.Add(late);
                if (late.IsFavorite && !Favorites.Contains(late))
                    Favorites.Add(late);
            }
            foreach (var id in lateFavoriteIds)
                _favoriteIds.Add(id);

            HasSyncedPlaylists = SyncedPlaylists.Count > 0;
            ApplyLibraryPlaylistFilter();

            if (Tracks.Count > 0)
            {
                // 启动恢复歌单保持待机态（不把第 1 首预填为当前显示曲），由开台推荐或用户点播决定首播曲
                _audioService.LoadTracks(Tracks, selectFirst: false);
                Log.Information("Loaded {Count} tracks from playlist", Tracks.Count);
            }
            loadCompleted = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load playlist");
        }
        finally
        {
            _isLoading = false;
            Tracks.CollectionChanged += OnTracksChanged;
            ApplyFavoriteFilterAndSort();
            if (loadCompleted && Volatile.Read(ref _disposed) == 0)
                _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted); // save once after load completes
        }
    }

    /// <summary>还原持久化的音源身份：v2 优先 Provider，v1 回退 SourceId 兼容字段。</summary>
    private static string? ResolvePersistedSourceId(PlaylistTrack item)
    {
        if (item.Provider != null && !string.IsNullOrEmpty(item.Provider.TrackId))
        {
            return string.IsNullOrEmpty(item.Provider.ProviderId)
                ? item.Provider.TrackId
                : $"{item.Provider.ProviderId}:{item.Provider.TrackId}";
        }

        return string.IsNullOrWhiteSpace(item.SourceId) ? null : item.SourceId;
    }

    internal async Task SaveAsync()
    {
        await TrySaveAsync();
    }

    /// <summary>保存当前播放列表并返回是否真正落盘，供需要向用户反馈结果的操作使用。</summary>
    private async Task<bool> TrySaveAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        var gateHeld = false;
        try
        {
            await _saveGate.WaitAsync(_lifetimeCts.Token);
            gateHeld = true;
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            // 加载到未来版本歌单的会话：任何回写都会把未知字段静默删掉，必须整会话拒绝保存
            if (_futureFormatSkipped)
            {
                Log.Warning("Playlist save skipped: file uses a newer format than this app supports");
                return false;
            }

            // 快照必须在保存 gate 内生成：SemaphoreSlim 不保证 FIFO 唤醒，
            // gate 外生成的快照可能以"旧数据后写"覆盖新一次保存
            var data = new PlaylistData
            {
                Version = PlaylistData.CurrentVersion,
                Tracks = Tracks
                    .Concat(Favorites.Where(f =>
                        f.IsLiveStream &&
                        !Tracks.Any(t => string.Equals(t.Id, f.Id, StringComparison.OrdinalIgnoreCase))))
                    .Select(ToPlaylistTrack)
                    .ToList(),
                FavoriteIds = _favoriteIds.ToList(),
                SyncedPlaylists = SyncedPlaylists.Select(playlist => new SyncedPlaylistData
                {
                    Id = playlist.Id,
                    ProviderId = playlist.ProviderId,
                    RemoteId = playlist.RemoteId,
                    Name = playlist.Name,
                    TrackSourceIds = playlist.TrackSourceIds.ToList(),
                    LastSyncedAt = playlist.LastSyncedAt
                }).ToList()
            };
            var json = await Task.Run(
                () => JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }),
                _lifetimeCts.Token);

            // 快照已在 UI 线程生成（顺序性见上）；序列化与写盘移出 UI 线程——数千曲库
            // 或杀软扫描锁文件时，同步 IO 挂在 UI 线程上每次列表变更都会造成可感知卡顿
            var playlistDir = _playlistDir;
            var playlistFile = _playlistFile;
            if (_customWriter)
            {
                await _writeAllTextAsync(playlistFile, json);
            }
            else
            {
                // 先写同目录临时文件，再替换正式文件，避免应用退出/磁盘异常时留下半份 JSON。
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(playlistDir);
                    KeepLegacyBackupOrThrow();
                    var tempPath = playlistFile + ".tmp";
                    File.WriteAllText(tempPath, json);
                    AtomicFile.Move(tempPath, playlistFile);
                }, _lifetimeCts.Token);
            }

            Log.Debug("Playlist saved: {Count} tracks, {FavCount} favorites", data.Tracks.Count, data.FavoriteIds.Count);
            return true;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // 关闭时取消排队保存，避免 Dispose 后继续写盘。
            return false;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to save playlist");
            return false;
        }
        finally
        {
            if (gateHeld)
                _saveGate.Release();
        }
    }

    private PlaylistTrack ToPlaylistTrack(Track t)
    {
        var isOnline = !string.IsNullOrWhiteSpace(t.SourceId);
        PlaylistProviderRef? provider = null;
        if (isOnline)
        {
            var parsed = ProviderTrackRef.FromSourceId(t.SourceId);
            provider = new PlaylistProviderRef
            {
                ProviderId = parsed?.ProviderId ?? string.Empty,
                TrackId = parsed?.TrackId ?? t.SourceId!,
                Metadata = new Dictionary<string, string>(t.ProviderMetadata, StringComparer.OrdinalIgnoreCase)
            };
        }

        return new PlaylistTrack
        {
            Id = t.Id,
            Provider = provider,
            Title = t.Title,
            Artist = t.Artist,
            Album = t.Album,
            DurationMs = (long)t.Duration.TotalMilliseconds,
            // 在线曲目不落盘临时直链：签名 URL 会过期且可能泄露凭据；本地曲目保存稳定路径
            FilePath = isOnline ? string.Empty : t.FilePath,
            IsOnline = isOnline,
            IsFavorite = _favoriteIds.Contains(t.Id)
        };
    }

    /// <summary>
    /// 旧格式首次回写前保留一代原版本备份（供手动降级旧版本时恢复）。
    /// 只有备份成功后才清零标记；首选路径不可写时回退到带时间戳的备份名，
    /// 避免首选备份路径持续失败导致整个会话的保存被静默阻断。
    /// </summary>
    private void KeepLegacyBackupOrThrow()
    {
        if (_pendingLegacyVersion is not { } legacyVersion)
            return;

        if (File.Exists(_playlistFile))
        {
            var versionLabel = $"v{legacyVersion}";
            try
            {
                File.Copy(_playlistFile, $"{_playlistFile}.{versionLabel}.bak", overwrite: true);
            }
            catch (Exception ex)
            {
                var fallbackPath = $"{_playlistFile}.{versionLabel}.{DateTime.Now:yyyyMMddHHmmss}.bak";
                File.Copy(_playlistFile, fallbackPath, overwrite: true);
                Log.Warning(
                    ex,
                    "Primary {Version} backup path failed; wrote timestamped backup {Path}",
                    versionLabel,
                    fallbackPath);
            }
        }

        _pendingLegacyVersion = null;
    }

    private async Task<bool> CheckOfflineOrUnapprovedAsync(OnlineTrack track)
    {
        if (!MusicSourceBroker.IsPluginTrack(track.Id) || _musicSearchService is not MusicSourceBroker broker)
            return false;
        var plugin = broker.Plugins.FirstOrDefault(p => track.Id.StartsWith(p.Descriptor.Id + ":", StringComparison.OrdinalIgnoreCase));
        if (plugin == null || (!plugin.IsOfflineCheck && plugin.Granted.HasFlag(TuanRadio.Plugins.Capability.Resolve)))
            return false;
        var generation = Interlocked.Read(ref _searchGeneration);
        try
        {
            var outcome = await broker.ResolveTrackDetailedAsync(track, true, _lifetimeCts.Token);
            if (generation == Interlocked.Read(ref _searchGeneration) && Volatile.Read(ref _disposed) == 0)
                SetSearchStatus(() => PluginPlaybackFeedback.Message(outcome.Failure),
                    playbackProvider: outcome.Failure == PlaybackFailureKind.PluginPermissionRequired &&
                        broker.PluginManager?.Snapshot.Listings.Any(e => e.Plugin.Manifest.ProviderId == plugin.Descriptor.Id &&
                            e.Status == PluginStatus.Connected && e.Available.HasFlag(TuanRadio.Plugins.Capability.Resolve) &&
                            !e.Granted.HasFlag(TuanRadio.Plugins.Capability.Resolve)) == true ? plugin.Descriptor.Id : null);
        }
        catch (OperationCanceledException) { }
        return true;
    }

    private async Task PlayOnlineAsync(OnlineTrack track)
    {
        CancelActiveSearch();
        if (await CheckOfflineOrUnapprovedAsync(track)) return;

        // 搜索结果点播 = 会话级播放上下文（同酷狗歌单语义）：从点击项起连播整个结果列表，
        // 曲终按模式回落（列表循环在列表内循环、电台模式播完回归 DJ）。曲目以瞬态身份播放，
        // 不写主歌单不落盘；想留存用行内「+」或播放器 ❤️。空 FilePath 由播放核懒解析，
        // 不可播结果经自愈链自动跳到下一个结果。
        var startIndex = SearchResults.IndexOf(track);
        if (startIndex < 0)
        {
            Log.Debug("Play online track {Id} not found in current search results; starting from index 0", track.Id);
            startIndex = 0;
        }
        var tracks = SearchResults.Select(item => item.ToTrack(string.Empty)).ToList();
        if (tracks.Count == 0) return;

        _audioService.StartPlaybackContext(tracks, startIndex, shuffle: false,
            AppLanguage.T("搜索结果", "Search results"));
        var continueShuffled = _audioService.IsShuffled;
        SetSearchStatus(() => continueShuffled
            ? AppLanguage.T($"正在播放《{track.Title}》，后续将随机播放搜索结果。",
                $"Now playing \"{track.Title}\"; continuing in shuffle order.")
            : AppLanguage.T($"正在播放《{track.Title}》，后续按搜索结果顺序播放。",
                $"Now playing \"{track.Title}\"; continuing in search result order."));
    }

    /// <summary>
    /// 在线曲目重复判定：同源稳定身份（SourceId）或标准化同曲（跨源换源后仍视为同一首）。
    /// 临时 URL 刷新后会变化，不参与判定。
    /// </summary>
    internal static bool MatchesOnlineTrack(Track track, OnlineTrack online)
    {
        if (string.IsNullOrWhiteSpace(track.SourceId))
            return false;

        return MusicIdentity.IsSameSource(track.SourceId, online.Id) ||
               (!RequiresExactSource(track.SourceId) && !RequiresExactSource(online.Id) &&
                MusicIdentity.IsSameSongLoose(track.Title, track.Artist, online.Title, online.Artist) &&
                AreDurationsCompatible(track.Duration, TimeSpan.FromMilliseconds(online.DurationMs)));
    }

    // A user can save a playable edition while keeping an unavailable favorite.
    // Never toggle an unrelated favorite just because title and duration match.
    private static bool RequiresExactSource(string? id)
        => LegacyMusicData.IsUnavailable(id) || Services.Music.MusicSourceBroker.IsPluginTrack(id);

    private async Task<(List<OnlineTrack> Tracks, IReadOnlyList<Services.SourceSearchStatus> Report)> SearchMusicAsync(
        string keyword,
        int limit,
        CancellationToken cancellationToken)
    {
        if (_musicSearchService is Services.Music.IMusicSourceBroker multi)
        {
            // 用作用域报告：并发搜索（电台推荐/DJ 点歌）不会覆盖本次搜索的逐源状态。
            var outcome = await multi.SearchAcrossProvidersWithReportAsync(keyword, limit, SelectedSearchProviderId, cancellationToken);
            return (outcome.Tracks, outcome.Report);
        }

        var tracks = await _musicSearchService.SearchAsync(keyword, limit, cancellationToken);
        return (tracks, Array.Empty<Services.SourceSearchStatus>());
    }

    /// <summary>
    /// 解析并构造可播放 Track：broker 路径拿完整 ResolveTrackResult（首播即携带播放头/声明值，
    /// 非 broker 兜底只有 URL）。
    /// </summary>
    private async Task<Track?> ResolvePlayableTrackAsync(OnlineTrack track, bool exactOnly = false)
    {
        if (_musicSearchService is Services.Music.IMusicSourceBroker multi)
        {
            var request = exactOnly ? track.CopyForResolution() : track;
            var resolution = exactOnly && multi is MusicSourceBroker broker
                ? await broker.ResolveExactEditionAsync(request, _lifetimeCts.Token)
                : await multi.ResolveTrackAsync(request, forceRefresh: false, _lifetimeCts.Token);
            if (resolution == null || string.IsNullOrWhiteSpace(resolution.Url)) return null;
            if (exactOnly && (resolution.FellBack || resolution.IsPreview ||
                !string.Equals(track.Id, resolution.Track.ToSourceId(), StringComparison.Ordinal))) return null;
            return request.ToTrack(resolution);
        }

        var url = await _musicSearchService.GetPlayUrlAsync(track.Id);
        return string.IsNullOrWhiteSpace(url) ? null : track.ToTrack(url);
    }

    public void RefreshSearchSourceFilters()
    {
        if (_musicSearchService is not Services.Music.IMusicSourceBroker broker)
        {
            SearchSourceFilters = new List<SearchSourceFilterOption>();
            HasMultipleSearchSources = false;
            return;
        }

        var descriptors = broker.GetProviderDescriptors() ?? Array.Empty<Services.Music.MusicProviderDescriptor>();
        var enabled = descriptors
            .Where(d => broker.IsProviderEnabled(d.Id))
            .ToList();

        if (SelectedSearchProviderId is not null &&
            !enabled.Any(d => string.Equals(d.Id, SelectedSearchProviderId, StringComparison.OrdinalIgnoreCase)))
            SelectedSearchProviderId = null;

        if (enabled.Count <= 1)
        {
            SearchSourceFilters = new List<SearchSourceFilterOption>();
            HasMultipleSearchSources = false;
            return;
        }

        var list = new List<SearchSourceFilterOption>(enabled.Count + 1)
        {
            new(null, AppLanguage.T("全部音源", "All sources"), SelectedSearchProviderId is null)
        };
        foreach (var d in enabled)
        {
            var isSelected = string.Equals(SelectedSearchProviderId, d.Id, StringComparison.OrdinalIgnoreCase);
            list.Add(new SearchSourceFilterOption(d.Id, d.LocalizedName, isSelected));
        }
        SearchSourceFilters = list;
        HasMultipleSearchSources = true;
    }

    internal void ResetKugouAccount()
    {
        var previous = _kugouAccount;
        _kugouAccount = new();
        previous.Cancel();
        previous.Dispose();
        SelectedKugouPlaylist = null;
        KugouPlaylists.Clear();
        KugouPlaylistTracks.Clear();
        FilteredKugouPlaylistTracks.Clear();
        HasKugouPlaylists = HasKugouPlaylistTracks = false;
        KugouImportedCount = 0;
        _kugouTracksFromCache = KugouCacheState.Network;
        _kugouNowPlayingContextShuffled = false;
        SetKugouStatus(() => string.Empty);
    }

    public async Task LoadKugouPlaylistsAsync(bool force = false)
    {
        if (_kugouPlaylistService == null)
        {
            SetKugouStatus(() => AppLanguage.T(
                "酷狗歌单服务未启用。",
                "Kugou playlists are not available."));
            return;
        }

        if (!_kugouPlaylistService.IsLoggedIn)
        {
            ResetKugouAccount();
            SetKugouStatus(() => AppLanguage.T(
                "请先在设置的音源账号中登录酷狗。",
                "Sign in to Kugou under Music accounts in Settings first."));
            return;
        }

        if (!force && KugouPlaylists.Count > 0)
            return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, _kugouAccount.Token);
        var cancellationToken = linkedCts.Token;
        var gateHeld = false;
        try
        {
            await _kugouGate.WaitAsync(cancellationToken);
            gateHeld = true;
            IsKugouLoading = true;
            SetKugouStatus(() => AppLanguage.T("正在同步酷狗歌单...", "Syncing Kugou playlists..."));

            var (playlists, fromCache) = _kugouPlaylistService is ICachedKugouPlaylistService cachedService
                ? await cachedService.GetPlaylistsAsync(force, cancellationToken)
                : (await _kugouPlaylistService.GetUserPlaylistsAsync(cancellationToken), KugouCacheState.Network);
            cancellationToken.ThrowIfCancellationRequested();
            SelectedKugouPlaylist = null;
            KugouPlaylistTracks.Clear();
            FilteredKugouPlaylistTracks.Clear();
            KugouPlaylists.Clear();
            _kugouTracksFromCache = KugouCacheState.Network;
            foreach (var playlist in playlists)
                KugouPlaylists.Add(playlist);

            HasKugouPlaylists = KugouPlaylists.Count > 0;
            HasKugouPlaylistTracks = false;
            if (KugouPlaylists.Count == 0)
            {
                SetKugouStatus(() => AppLanguage.T(
                    "该酷狗账号暂时没有可同步的歌单。",
                    "This Kugou account has no playlists to sync."));
                return;
            }

            SetKugouStatus(() => PlaylistCacheLabel.WithCacheMark(AppLanguage.T(
                $"已同步 {KugouPlaylists.Count} 个酷狗歌单。",
                $"Synced {KugouPlaylists.Count} Kugou playlist(s)."), fromCache));
            SelectedKugouPlaylist = KugouPlaylists[0];
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            // 服务内部 3 分钟总预算到点（非用户取消）：给出超时专属提示而不是通用失败
            SetKugouStatus(() => AppLanguage.T(
                "同步超时（超过 3 分钟总预算），请稍后重试。",
                "Sync timed out (3-minute budget). Please retry later."));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load Kugou playlists");
            SetKugouStatus(() => AppLanguage.T(
                "同步酷狗歌单失败，请检查登录状态和网络后重试。",
                "Couldn't sync Kugou playlists. Check the sign-in and network, then retry."));
        }
        finally
        {
            // 只有自己持门置位过才复位：取消路径（gateHeld=false）无条件复位会
            // 提前熄灭另一路仍在持门加载的指示器
            if (gateHeld)
                IsKugouLoading = false;
            if (gateHeld)
                _kugouGate.Release();
        }
    }

    private async Task LoadKugouPlaylistTracksAsync(
        KugouPlaylistInfo playlist,
        CancellationToken selectionCancellationToken)
    {
        if (_kugouPlaylistService == null)
            return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCts.Token,
            _kugouAccount.Token, selectionCancellationToken);
        var cancellationToken = linkedCts.Token;
        var gateHeld = false;
        try
        {
            await _kugouGate.WaitAsync(cancellationToken);
            gateHeld = true;
            IsKugouLoading = true;
            KugouPlaylistTracks.Clear();
            FilteredKugouPlaylistTracks.Clear();
            HasKugouPlaylistTracks = false;
            SetKugouStatus(() => AppLanguage.T(
                $"正在读取《{playlist.Name}》...",
                $"Loading \"{playlist.Name}\"..."));

            var (tracks, tracksFromCache) = _kugouPlaylistService is ICachedKugouPlaylistService cachedTracks
                ? await cachedTracks.GetTracksAsync(playlist.Id, playlist.TrackCount, cancellationToken)
                : (_kugouPlaylistService is IKugouPlaylistTrackPageLoader pageLoader
                    ? await pageLoader.GetPlaylistTracksAsync(playlist.Id, playlist.TrackCount, cancellationToken)
                    : await _kugouPlaylistService.GetPlaylistTracksAsync(playlist.Id, cancellationToken),
                  KugouCacheState.Network);
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(SelectedKugouPlaylist?.Id, playlist.Id, StringComparison.Ordinal))
                return;

            KugouPlaylistTracks.Clear();
            foreach (var track in tracks)
                KugouPlaylistTracks.Add(track);
            _kugouTracksFromCache = tracksFromCache;
            ApplyKugouFilterAndSort();
            RefreshKugouImportedCount();
            HasKugouPlaylistTracks = KugouPlaylistTracks.Count > 0;
            // 重新选中正在播的这张歌单（刷新歌单、切走再切回）：接着报当前曲，不停在曲目汇总
            if (KugouPlaylistTracks.Count > 0 && IsKugouPlaylistPlaying(playlist) && _audioService.CurrentTrack is { } current)
                ShowKugouNowPlaying(current);
            else
                ShowKugouTracksSummary(playlist);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            // 服务内部 3 分钟总预算到点（非用户切换/取消）：给出超时专属提示
            SetKugouStatus(() => AppLanguage.T(
                $"读取《{playlist.Name}》超时（超过 3 分钟总预算），请稍后重试。",
                $"Timed out loading \"{playlist.Name}\" (3-minute budget). Try again later."));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load Kugou playlist tracks for {PlaylistId}", playlist.Id);
            SetKugouStatus(() => AppLanguage.T(
                $"读取《{playlist.Name}》失败，请稍后重试。",
                $"Couldn't load \"{playlist.Name}\"; try again later."));
        }
        finally
        {
            // 取消路径（gateHeld=false）不能无条件复位：会提前熄灭另一路仍在持门加载的指示器
            if (gateHeld)
                IsKugouLoading = false;
            if (gateHeld)
                _kugouGate.Release();
        }
    }

    private async Task ImportSelectedKugouPlaylistAsync()
    {
        var playlist = SelectedKugouPlaylist;
        if (playlist == null || KugouPlaylistTracks.Count == 0)
        {
            SetKugouStatus(() => AppLanguage.T(
                "请先选择一个包含歌曲的酷狗歌单。",
                "Choose a Kugou playlist that contains tracks first."));
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, _kugouAccount.Token);
        var gateHeld = false;
        try
        {
            await _kugouGate.WaitAsync(linked.Token);
            gateHeld = true;
            IsKugouLoading = true;
            linked.Token.ThrowIfCancellationRequested();
            var imported = new List<Track>();
            foreach (var online in KugouPlaylistTracks)
            {
                // 重新同步必须补齐修复前已导入曲目的音源参数；否则重复过滤会让存量曲目
                // 永远停留在只有 hash、没有 album_id/备用 hash 的不可播状态。
                var existingProviderTrack = Tracks.FirstOrDefault(track =>
                    !string.IsNullOrWhiteSpace(track.SourceId) &&
                    MusicIdentity.IsSameSource(track.SourceId, online.Id));
                if (existingProviderTrack != null)
                {
                    MergeProviderMetadata(existingProviderTrack, online);
                    continue;
                }

                if (!Tracks.Any(track => MatchesOnlineTrack(track, online)))
                    imported.Add(online.ToTrack(string.Empty));
            }
            var skipped = KugouPlaylistTracks.Count - imported.Count;

            if (imported.Count > 0)
            {
                // 批量导入只保存一次；在线地址保持为空，首次播放时由现有解析器按 kugou:hash 获取。
                Tracks.CollectionChanged -= OnTracksChanged;
                try
                {
                    foreach (var track in imported)
                        Tracks.Add(track);
                }
                finally
                {
                    Tracks.CollectionChanged += OnTracksChanged;
                    ApplyFavoriteFilterAndSort();
                }

                _audioService.AddTracks(imported);
            }

            UpsertSyncedKugouPlaylist(playlist, KugouPlaylistTracks);
            ApplyLibraryPlaylistFilter();

            // 即使本轮全部判为重复也要重试落盘：上一轮可能已经加入内存，但写盘失败。
            var saveSucceeded = await TrySaveAsync();
            linked.Token.ThrowIfCancellationRequested();
            if (!saveSucceeded)
            {
                if (_lifetimeCts.IsCancellationRequested)
                    return;

                SetKugouStatus(() => AppLanguage.T(
                    $"已导入 {imported.Count} 首到当前会话，但保存失败；请重试导入。",
                    $"Imported {imported.Count} track(s) for this session, but saving failed; retry the import."));
                return;
            }

            RefreshKugouImportedCount();

            SetKugouStatus(() => skipped == 0
                ? AppLanguage.T(
                    $"已将《{playlist.Name}》同步为本地歌单，新增 {imported.Count} 首。",
                    $"Synced \"{playlist.Name}\" as a local playlist; added {imported.Count} track(s).")
                : AppLanguage.T(
                    $"已同步本地歌单《{playlist.Name}》：新增 {imported.Count} 首，保留 {skipped} 首已有歌曲。",
                    $"Synced local playlist \"{playlist.Name}\": added {imported.Count}, kept {skipped} existing track(s)."));
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to import Kugou playlist {PlaylistId}", playlist.Id);
            SetKugouStatus(() => AppLanguage.T(
                $"导入《{playlist.Name}》失败，请稍后重试。",
                $"Couldn't import \"{playlist.Name}\"; try again later."));
        }
        finally
        {
            // 取消路径（gateHeld=false）不能无条件复位：会提前熄灭另一路仍在持门加载的指示器
            if (gateHeld)
                IsKugouLoading = false;
            if (gateHeld)
                _kugouGate.Release();
        }
    }

    private void StartKugouPlayback(IReadOnlyList<OnlineTrack> orderedTracks, int startIndex, bool shuffle)
    {
        var playlist = SelectedKugouPlaylist;
        if (playlist == null || orderedTracks.Count == 0) return;

        var tracks = orderedTracks.Select(track => track.ToTrack(string.Empty)).ToList();
        _audioService.StartPlaybackContext(tracks, startIndex, shuffle, KugouContextName(playlist));
        _kugouNowPlayingContextShuffled = shuffle;
        if (shuffle)
        {
            // 随机起播的第一首由播放核抽取，这里先不点名；起播通知一到就换成点名当前曲的提示
            SetKugouStatus(() => AppLanguage.T($"正在随机播放《{playlist.Name}》。", $"Shuffling \"{playlist.Name}\"."));
            _kugouStatusIsNowPlaying = true;
        }
        else
        {
            ShowKugouNowPlaying(tracks[Math.Clamp(startIndex, 0, tracks.Count - 1)]);
        }
    }

    /// <summary>酷狗歌单播放上下文的名字：播放核靠它认出「在播的是不是这张歌单」。</summary>
    private static string KugouContextName(KugouPlaylistInfo playlist) => $"酷狗 · {playlist.Name}";

    private bool IsKugouPlaylistPlaying(KugouPlaylistInfo? playlist)
        => playlist != null &&
           string.Equals(_audioService.PlaybackContextName, KugouContextName(playlist), StringComparison.Ordinal);

    /// <summary>
    /// 酷狗歌单的「正在播放」提示：点名当前曲，后续顺序读播放核的随机开关现况
    /// （语言切换重算时也读现况，不停在起播那一刻的模式）。全局随机关着时再分两种：
    /// 用「随机播放」起的播，后面按打乱后的顺序走；否则按歌单原序。
    /// </summary>
    private void ShowKugouNowPlaying(Track track)
    {
        SetKugouStatus(() => _audioService.IsShuffled
            ? AppLanguage.T($"正在播放《{track.Title}》，后续将随机播放歌单。", $"Playing \"{track.Title}\" and continuing in shuffle order.")
            : _kugouNowPlayingContextShuffled
                ? AppLanguage.T($"正在播放《{track.Title}》，后续按打乱后的顺序播放。", $"Playing \"{track.Title}\" and continuing in shuffled order.")
                : AppLanguage.T($"正在播放《{track.Title}》，后续按歌单顺序播放。", $"Playing \"{track.Title}\" and continuing in playlist order."));
        _kugouStatusIsNowPlaying = true;
    }

    /// <summary>
    /// 按播放核的现况重算酷狗歌单的「正在播放」提示：切歌（下一首 / 上一首 / 随机抽取 / 曲终续播）、
    /// 随机开关与循环模式变化后各调一次。歌单还在播就换成当前曲，已换别的来源（主歌单、DJ 接管、
    /// 切到电台模式）就回落成曲目汇总。状态行当前不是这类提示（读取结果、插播回执、失败）时什么都不动。
    /// </summary>
    public void RefreshKugouNowPlayingHint()
    {
        if (!_kugouStatusIsNowPlaying) return;

        if (_audioService.CurrentTrack is { } current && IsKugouPlaylistPlaying(SelectedKugouPlaylist))
            ShowKugouNowPlaying(current);
        else if (SelectedKugouPlaylist is { } playlist)
            ShowKugouTracksSummary(playlist);
    }

    private void RefreshKugouImportedCount()
    {
        KugouImportedCount = KugouPlaylistTracks.Count(online =>
            Tracks.Any(track => MatchesOnlineTrack(track, online)));
    }

    private void UpsertSyncedKugouPlaylist(
        KugouPlaylistInfo remote,
        IEnumerable<OnlineTrack> remoteTracks)
    {
        var mapping = SyncedPlaylists.FirstOrDefault(item =>
            string.Equals(item.ProviderId, "kugou", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.RemoteId, remote.Id, StringComparison.Ordinal));
        if (mapping == null)
        {
            mapping = new SyncedPlaylistInfo
            {
                Id = $"kugou-playlist:{remote.Id}",
                ProviderId = "kugou",
                RemoteId = remote.Id
            };
            SyncedPlaylists.Add(mapping);
        }

        mapping.Name = remote.Name;
        var known = new HashSet<string>(mapping.TrackSourceIds, StringComparer.OrdinalIgnoreCase);
        foreach (var sourceId in remoteTracks.Select(track => track.Id))
        {
            if (known.Add(sourceId))
                mapping.TrackSourceIds.Add(sourceId);
        }
        mapping.LastSyncedAt = DateTimeOffset.UtcNow;
        mapping.RefreshTrackCount();
        HasSyncedPlaylists = SyncedPlaylists.Count > 0;
    }

    private static void MergeProviderMetadata(Track existing, OnlineTrack remote)
    {
        foreach (var (key, value) in remote.ProviderMetadata)
        {
            if (!string.IsNullOrWhiteSpace(value))
                existing.ProviderMetadata[key] = value;
        }
    }

    private void RemoveTrackFromSyncedPlaylists(Track track)
    {
        if (string.IsNullOrWhiteSpace(track.SourceId)) return;
        foreach (var playlist in SyncedPlaylists)
        {
            if (playlist.TrackSourceIds.RemoveAll(id =>
                    string.Equals(id, track.SourceId, StringComparison.OrdinalIgnoreCase)) > 0)
                playlist.RefreshTrackCount();
        }
    }

    private void ApplyLibraryPlaylistFilter()
    {
        var sourceIds = SelectedSyncedPlaylist == null
            ? null
            : new HashSet<string>(SelectedSyncedPlaylist.TrackSourceIds, StringComparer.OrdinalIgnoreCase);
        var keyword = LibraryFilterText.Trim();
        VisibleLibraryTracks.Clear();
        foreach (var track in Tracks)
        {
            if (sourceIds != null &&
                (string.IsNullOrWhiteSpace(track.SourceId) || !sourceIds.Contains(track.SourceId)))
                continue;
            if (keyword.Length > 0 &&
                !track.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                !track.Artist.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                !track.Album.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                continue;
            VisibleLibraryTracks.Add(track);
        }
        RefreshBatchLabel();
    }

    /// <summary>移除单曲的完整清理（列表/收藏/同步歌单/收藏 id 与可见视图），不含落盘；单删/批删共用。</summary>
    private void RemoveTrackCore(Track track, bool refreshView = true)
    {
        _audioService.RemoveTrack(track);
        // 抑制 Tracks.Remove 触发的自动保存：此刻 _favoriteIds/SyncedPlaylists 尚未清理，
        // 中间快照若恰逢崩溃/第二次保存失败会残留孤儿数据；由调用方统一保存
        MutateWithoutAutosave(() =>
        {
            Tracks.Remove(track);
            // 同步收藏视图：删除的曲目留在 Favorites 里会成为不可播的幽灵条目
            if (Favorites.Contains(track))
                Favorites.Remove(track);
        });
        if (track.IsNowPlaying)
        {
            track.IsNowPlaying = false;
            if (ReferenceEquals(_nowPlayingListTrack, track))
                _nowPlayingListTrack = null;
        }
        _favoriteIds.Remove(track.Id);
        RemoveTrackFromSyncedPlaylists(track);
        // 批量路径逐曲重建可见列表是 O(n²)：由调用方收尾统一重建一次
        if (refreshView)
            ApplyLibraryPlaylistFilter();
    }

    private void ClearPlaylistCore()
    {
        _audioService.ClearPlaylist();
        MutateWithoutAutosave(Tracks.Clear);
        // 收藏从属于播放列表：清空后重载时收藏本来就会随之消失，这里同步清理避免幽灵条目和脏持久化
        Favorites.Clear();
        ApplyFavoriteFilterAndSort();
        _favoriteIds.Clear();
        SyncedPlaylists.Clear();
        SelectedSyncedPlaylist = null;
        HasSyncedPlaylists = false;
        SelectedLibraryTracks.Clear();
        ApplyLibraryPlaylistFilter();
        SetLocalLibraryStatus(() => AppLanguage.T("已清空歌单。", "Playlist cleared."));
        _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// 在播标记维护：在播实例可能是瞬态副本/换源实例，经 FindMatchingTrack 宽松匹配
    /// 落到主歌单内的本体（与 MainWindowViewModel 心形推送同款手法）。
    /// </summary>
    private void UpdateNowPlayingMarker(Track? track)
    {
        if (_nowPlayingListTrack != null)
            _nowPlayingListTrack.IsNowPlaying = false;
        _nowPlayingListTrack = null;
        if (track == null) return;

        var match = FindMatchingTrack(track);
        if (match != null)
        {
            match.IsNowPlaying = true;
            _nowPlayingListTrack = match;
        }
    }

    /// <summary>
    /// 拖拽排序入口：索引为可见序坐标（仅在 CanReorderLibrary 时可见序=主序），
    /// newIndex 为移除拖拽项后的插入位（与 AudioService.MoveTrack 的最终位语义一致）。
    /// </summary>
    public void MoveVisibleTrack(int oldIndex, int newIndex)
    {
        if (!CanReorderLibrary) return;
        if (oldIndex < 0 || oldIndex >= Tracks.Count ||
            newIndex < 0 || newIndex >= Tracks.Count ||
            oldIndex == newIndex)
            return;

        MutateWithoutAutosave(() =>
        {
            var track = Tracks[oldIndex];
            Tracks.RemoveAt(oldIndex);
            Tracks.Insert(newIndex, track);
        });
        _audioService.MoveTrack(oldIndex, newIndex);
        ApplyLibraryPlaylistFilter();
        _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>复制到剪贴板的曲目信息文本（歌名 - 歌手；歌手缺省时仅歌名）。</summary>
    internal static string FormatTrackInfo(string title, string? artist)
        => string.IsNullOrWhiteSpace(artist) ? title : $"{title} - {artist}";

    private void RebuildKugouSortOptions()
    {
        var currentKind = SelectedKugouSortOption?.Kind ?? KugouSortKind.DefaultOrder;
        _suppressKugouSortApply = true;
        try
        {
            KugouSortOptions.Clear();
            KugouSortOptions.Add(new KugouSortOption(KugouSortKind.DefaultOrder, AppLanguage.T("默认顺序", "Default Order")));
            KugouSortOptions.Add(new KugouSortOption(KugouSortKind.ReverseOrder, AppLanguage.T("倒序", "Reverse Order")));
            KugouSortOptions.Add(new KugouSortOption(KugouSortKind.TitleAsc, AppLanguage.T("歌曲名 (A-Z)", "Title (A-Z)")));
            KugouSortOptions.Add(new KugouSortOption(KugouSortKind.ArtistAsc, AppLanguage.T("歌手名 (A-Z)", "Artist (A-Z)")));

            SelectedKugouSortOption = KugouSortOptions.FirstOrDefault(o => o.Kind == currentKind)
                                      ?? KugouSortOptions[0];
        }
        finally
        {
            _suppressKugouSortApply = false;
        }
    }

    private List<OnlineTrack> GetOrderedKugouPlaylistTracks()
    {
        var sortKind = SelectedKugouSortOption?.Kind ?? KugouSortKind.DefaultOrder;
        IEnumerable<OnlineTrack> ordered = sortKind switch
        {
            KugouSortKind.ReverseOrder => KugouPlaylistTracks.Reverse(),
            KugouSortKind.TitleAsc => KugouPlaylistTracks.OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase),
            KugouSortKind.ArtistAsc => KugouPlaylistTracks.OrderBy(t => t.DisplayArtist, StringComparer.CurrentCultureIgnoreCase),
            _ => KugouPlaylistTracks
        };
        return ordered.ToList();
    }

    public void ApplyKugouFilterAndSort()
    {
        var keyword = (KugouFilterText ?? string.Empty).Trim();
        var ordered = GetOrderedKugouPlaylistTracks();
        FilteredKugouPlaylistTracks.Clear();
        foreach (var track in ordered)
        {
            if (keyword.Length == 0 ||
                (!string.IsNullOrEmpty(track.Title) && track.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(track.Artist) && track.Artist.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(track.Album) && track.Album.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                FilteredKugouPlaylistTracks.Add(track);
        }
    }

    internal async Task RematchAsync(Track original)
    {
        if (LegacyTrackMatch.FromTrack(original) is not { } match ||
            (!Tracks.Contains(original) && !Favorites.Contains(original))) return;
        EndRematch();
        SearchText = match.Query;
        SearchResults.Clear();
        _match = match;
        _matchOriginal = original;
        _matchPlaylist = TabIndex == 0 && SelectedSyncedPlaylist is { } playlist &&
            playlist.TrackSourceIds.Contains(original.SourceId!, StringComparer.OrdinalIgnoreCase) ? playlist : null;
        IsRematching = true;
        UpdateRematchHint();
        await SearchAsync();
    }

    private void UpdateRematchHint()
    {
        RematchHint = _matchOriginal?.IsFavorite == true
            ? AppLanguage.T("请核对歌手和版本。另存后也会收藏新版，原记录保留。",
                "Check the artist and version. Saving also favorites the new version and keeps the original.")
            : AppLanguage.T("请核对歌手和版本。另存新版会保留原记录。",
                "Check the artist and version. Saving keeps the original entry.");
    }

    internal void EndRematch()
    {
        if (!IsRematching) return;
        CancelActiveSearch();
        _match = null;
        _matchOriginal = null;
        _matchPlaylist = null;
        IsRematching = false;
        RematchHint = string.Empty;
        SearchResults.Clear();
        SetSearchStatus(() => string.Empty);
    }

    private async Task SaveEditionAsync(OnlineTrack candidate)
    {
        if (_matchOriginal is not { } original || !SearchResults.Contains(candidate) ||
            LegacyMusicData.IsUnavailable(candidate.Id)) return;
        var generation = Interlocked.Read(ref _searchGeneration);
        bool Current() => generation == Interlocked.Read(ref _searchGeneration) &&
            ReferenceEquals(original, _matchOriginal) && Volatile.Read(ref _disposed) == 0;
        try
        {
            if (await CheckOfflineOrUnapprovedAsync(candidate) || !Current()) return;
            var resolved = await ResolvePlayableTrackAsync(candidate, exactOnly: true);
            if (!Current()) return;
            if (resolved == null)
            {
                SetSearchStatus(() => AppLanguage.T("该版本暂时无法播放，请选择其他版本。",
                    "This version is unavailable. Choose another version."));
                return;
            }
            if (!Tracks.Contains(original) && !Favorites.Contains(original)) return;
            var saved = Tracks.FirstOrDefault(t => MusicIdentity.IsSameSource(t.SourceId, candidate.Id));
            if (saved == null)
            {
                saved = resolved;
                Tracks.Add(saved);
                _audioService.AddTracks([saved]);
                UpdateNowPlayingMarker(_audioService.CurrentTrack);
            }
            if (original.IsFavorite && _favoriteIds.Add(saved.Id))
            {
                saved.IsFavorite = true;
                if (!Favorites.Contains(saved)) Favorites.Add(saved);
                ApplyFavoriteFilterAndSort();
            }
            if (_matchPlaylist is { } list && SyncedPlaylists.Contains(list) &&
                list.TrackSourceIds.Contains(original.SourceId!, StringComparer.OrdinalIgnoreCase) &&
                !list.TrackSourceIds.Contains(candidate.Id, StringComparer.OrdinalIgnoreCase))
            {
                list.TrackSourceIds.Add(candidate.Id);
                list.RefreshTrackCount();
                ApplyLibraryPlaylistFilter();
            }
            var persisted = await TrySaveAsync();
            if (Current()) SetSearchStatus(() => persisted
                ? AppLanguage.T($"已另存《{candidate.Title}》，原记录保留。", $"Saved “{candidate.Title}”. Original kept.")
                : AppLanguage.T("仅本次会话有效，写入失败，请重试。", "Saved for this session only. Retry saving."));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Warning("Saving another edition failed ({Kind})", ex.GetType().Name);
            if (Current()) SetSearchStatus(() => AppLanguage.T("另存失败，请重试。", "Could not save. Try again."));
        }
    }

    private async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchText)) return;

        CancelActiveSearch(resetUiState: false);
        var generation = Interlocked.Read(ref _searchGeneration);
        var query = SearchText.Trim();
        if (IsRematching) SearchResults.Clear();
        var searchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var searchToken = searchCts.Token;
        var replacedCts = Interlocked.Exchange(ref _activeSearchCts, searchCts);
        if (replacedCts != null)
        {
            try { replacedCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        _isSearching = true;
        IsSearching = true;
        HasKugouNotSignedInSearchHint = false;
        SearchButtonText = AppLanguage.T("搜索中...", "Searching...");
        SetSearchStatus(() => AppLanguage.T($"正在搜索“{query}”...", $"Searching \"{query}\"..."));
        try
        {
            var (results, report) = await SearchMusicAsync(query, 20, searchToken);
            if (generation != Interlocked.Read(ref _searchGeneration) || Volatile.Read(ref _disposed) != 0)
                return;
            SearchResults.Clear();
            if (_match != null) results = _match.Rank(results).ToList();
            foreach (var track in results)
                SearchResults.Add(track);
            HasKugouNotSignedInSearchHint = report.Any(status =>
                status.FailureKind == MusicSourceFailureKind.NotSignedIn && IsKugouSourceName(status.Name));
            if (results.Count == 0 && SelectedSearchProviderId is null && _musicSearchService is Services.Music.IMusicSourceBroker broker)
            {
                SetSearchStatus(() => AppLanguage.T(
                    $"快速音源未找到“{query}”，正在后台尝试慢源。",
                    $"No fast-source results for \"{query}\"; checking slow sources in the background."), preserveKugouHint: true);
                var slowCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
                Interlocked.Exchange(ref _slowSearchCts, slowCts);
                _ = SearchSlowAndPublishAsync(broker, query, 20, generation, report, slowCts);
            }
            else
                PublishSearchReport(new SearchOutcome(results, report));
            Log.Information("Search '{Query}' returned {Count} fast result(s)", query, results.Count);
        }
        catch (OperationCanceledException) when (searchToken.IsCancellationRequested)
        {
            // 生命周期关闭、切换音源筛选或新搜索取代上一次请求，均不属于业务失败
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Search failed");
            if (generation == Interlocked.Read(ref _searchGeneration) && Volatile.Read(ref _disposed) == 0)
                SetSearchStatus(() => AppLanguage.T("搜索失败，请检查网络后重试。", "Search failed. Check your connection and retry."), canRetry: true);
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeSearchCts, null, searchCts);
            searchCts.Dispose();
            if (generation == Interlocked.Read(ref _searchGeneration) && Volatile.Read(ref _disposed) == 0)
            {
                _isSearching = false;
                IsSearching = false;
                SearchButtonText = SearchActionText;
            }
        }
    }

    private async Task SearchSlowAndPublishAsync(Services.Music.IMusicSourceBroker broker,
        string query, int limit, long generation,
        IReadOnlyList<Services.SourceSearchStatus> fastReport, CancellationTokenSource source)
    {
        try
        {
            var outcome = await broker.SearchSlowWithReportAsync(query, limit, source.Token);
            if (source.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 ||
                generation != Interlocked.Read(ref _searchGeneration) ||
                !string.Equals(SearchText.Trim(), query, StringComparison.Ordinal))
                return;
            SearchResults.Clear();
            if (_match != null) outcome = outcome with { Tracks = _match.Rank(outcome.Tracks).ToList() };
            foreach (var track in outcome.Tracks)
                SearchResults.Add(track);
            var combinedReport = fastReport.Concat(outcome.Report).ToArray();
            PublishSearchReport(outcome with { Report = combinedReport });
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Slow music search failed");
            if (generation == Interlocked.Read(ref _searchGeneration) && Volatile.Read(ref _disposed) == 0)
                SetSearchStatus(() => AppLanguage.T(
                    "慢源搜索失败，请稍后重试。", "Slow-source search failed; try again later."), canRetry: true);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _slowSearchCts, null, source), source))
                source.Dispose();
        }
    }

    private void CancelActiveSearch(bool resetUiState = true)
    {
        Interlocked.Increment(ref _searchGeneration);
        var active = Interlocked.Exchange(ref _activeSearchCts, null);
        if (active != null)
        {
            try { active.Cancel(); } catch (ObjectDisposedException) { }
        }
        var previous = Interlocked.Exchange(ref _slowSearchCts, null);
        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }
        if (resetUiState && _isSearching && Volatile.Read(ref _disposed) == 0)
        {
            _isSearching = false;
            IsSearching = false;
            SearchButtonText = AppLanguage.T("搜索", "Search");
        }
    }

    /// <summary>构造搜索状态消息：透传各音源成功/超时/失败（子项目 5）。</summary>
    private void PublishSearchReport(SearchOutcome outcome)
        => SetSearchStatus(() => BuildSearchStatusMessage(outcome), preserveKugouHint: true, canRetry: outcome.CanRetry);

    private static string BuildSearchStatusMessage(SearchOutcome outcome)
    {
        var totalCount = outcome.Tracks.Count;
        var report = outcome.Report;
        if (report.Count == 0)
            return totalCount == 0
                ? AppLanguage.T(
                    "没有可用结果。请换个关键词，或到设置检查音源。",
                    "No results. Try another keyword or check your sources in Settings.")
                : AppLanguage.T($"找到 {totalCount} 个结果。", $"Found {totalCount} result(s).");

        var perSource = string.Join(AppLanguage.T("；", "; "), report.Select(FormatSourceStatus));
        if (outcome.IsIncomplete)
            return AppLanguage.T($"搜索未完成。{perSource}", $"Search incomplete. {perSource}");
        return totalCount == 0
            ? AppLanguage.T($"未找到结果。{perSource}", $"No results. {perSource}")
            : AppLanguage.T($"找到 {totalCount} 个结果。{perSource}", $"Found {totalCount} result(s). {perSource}");
    }

    internal static string FormatSourceStatus(Services.SourceSearchStatus status)
        => SourceStatusText.Format(status);

    /// <summary>写搜索状态行并登记工厂委托（语言切换时按新语言重算，code-behind 复制反馈共用）。</summary>
    internal void SetSearchStatus(Func<string> messageFactory, bool preserveKugouHint = false, bool canRetry = false,
        string? playbackProvider = null)
    {
        PlaybackPermissionProvider = playbackProvider;
        _canRetrySearch = canRetry;
        if (!IsSearching) SearchButtonText = SearchActionText;
        _searchStatusFactory = messageFactory;
        SearchStatusMessage = messageFactory();
        if (!preserveKugouHint)
            HasKugouNotSignedInSearchHint = false;
        HasSearchStatus = !string.IsNullOrWhiteSpace(SearchStatusMessage);
    }

    public void ClearKugouNotSignedInSearchHint()
        => HasKugouNotSignedInSearchHint = false;

    private static bool IsKugouSourceName(string? name)
        => !string.IsNullOrWhiteSpace(name) &&
           name.Trim().ToLowerInvariant() is "酷狗音乐" or "酷狗" or "kugou" or "kugou music";

    private void SetKugouStatus(Func<string> messageFactory)
    {
        _kugouStatusFactory = messageFactory;
        KugouStatusMessage = messageFactory();
        HasKugouStatus = !string.IsNullOrWhiteSpace(KugouStatusMessage);
        _kugouStatusIsNowPlaying = false;
    }

    /// <summary>所选歌单曲目的读取结果汇总：歌单不在播时的常态提示，「正在播放」提示退出时也回落到这里。</summary>
    private void ShowKugouTracksSummary(KugouPlaylistInfo playlist)
    {
        var unavailable = Math.Max(0, playlist.TrackCount - KugouPlaylistTracks.Count);
        SetKugouStatus(() => PlaylistCacheLabel.WithCacheMark(KugouPlaylistTracks.Count == 0
            ? AppLanguage.T("这个歌单里没有可导入的歌曲。", "This playlist has no importable tracks.")
            : AppLanguage.T(
                unavailable == 0
                    ? $"《{playlist.Name}》共读取 {KugouPlaylistTracks.Count} 首，其中 {KugouImportedCount} 首已导入。"
                    : $"《{playlist.Name}》读取 {KugouPlaylistTracks.Count}/{playlist.TrackCount} 首，{unavailable} 首暂不可用，其中 {KugouImportedCount} 首已导入。",
                unavailable == 0
                    ? $"Loaded {KugouPlaylistTracks.Count} track(s) from \"{playlist.Name}\"; {KugouImportedCount} already imported."
                    : $"Loaded {KugouPlaylistTracks.Count}/{playlist.TrackCount} from \"{playlist.Name}\"; {unavailable} unavailable, {KugouImportedCount} already imported."),
            _kugouTracksFromCache));
    }

    public void AddExternalTrack(Track track)
    {
        var existing = FindMatchingTrack(track);
        if (existing != null)
        {
            if (track.IsFavorite || _favoriteIds.Contains(existing.Id))
            {
                existing.IsFavorite = true;
                _favoriteIds.Add(existing.Id);
                if (!Favorites.Contains(existing))
                    Favorites.Add(existing);
                _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
            }
            return;
        }

        Tracks.Add(track);
        _audioService.AddTracks(new[] { track });
        // 瞬态在播曲经此转正：AddTracks 合并替换不发 TrackChanged，补发一次标记防整首播着却不高亮
        UpdateNowPlayingMarker(_audioService.CurrentTrack);
        if (_favoriteIds.Contains(track.Id) && !Favorites.Contains(track))
            Favorites.Add(track);
        TabIndex = 0;
        _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
    }

    internal Track? FindMatchingTrack(Track track)
    {
        // 引用优先（同 AudioService.FindTrackIndex 语义）：库内存在同曲多份时定位到
        // 用户实际点/在播的那一份，而非按 SourceId/宽松匹配撞上的第一份
        var byReference = Tracks.FirstOrDefault(t => ReferenceEquals(t, track));
        if (byReference != null)
            return byReference;

        var exactOnly = RequiresExactSource(track.SourceId);
        return Tracks.FirstOrDefault(t =>
        {
            if (MusicIdentity.IsSameSource(t.SourceId, track.SourceId)) return true;
            if (exactOnly || RequiresExactSource(t.SourceId)) return false;
            return (!string.IsNullOrWhiteSpace(track.FilePath) && t.FilePath == track.FilePath) ||
                   (!string.IsNullOrWhiteSpace(track.Id) && t.Id == track.Id) ||
                   (!string.IsNullOrWhiteSpace(t.SourceId) &&
                    !string.IsNullOrWhiteSpace(track.SourceId) &&
                    MusicIdentity.IsSameSongLoose(t.Title, t.Artist, track.Title, track.Artist) &&
                    AreDurationsCompatible(t.Duration, track.Duration));
        });
    }

    private static bool AreDurationsCompatible(TimeSpan left, TimeSpan right)
    {
        if (left <= TimeSpan.Zero || right <= TimeSpan.Zero)
            return true;

        return Math.Abs((left - right).TotalSeconds) <= 8;
    }

    public void AddFiles(string[] filePaths)
    {
        var added = AddFilesCore(filePaths);
        _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
        if (_localLibrary != null && added.Count > 0)
            _ = _localLibrary.AddFilesAsync(added.Select(track => track.FilePath))
                .ContinueWith(t => Log.Warning(t.Exception, "Local library index failed"),
                    TaskContinuationOptions.OnlyOnFaulted);
    }

    public async Task AddFilesAndIndexAsync(string[] filePaths, CancellationToken cancellationToken = default)
    {
        var added = AddFilesCore(filePaths);
        if (added.Count == 0) return;
        IsLocalLibraryScanning = true;
        try
        {
            var save = SaveAsync();
            var index = _localLibrary == null
                ? Task.FromResult(0)
                : _localLibrary.AddFilesAsync(added.Select(track => track.FilePath), cancellationToken);
            await Task.WhenAll(save, index);
            if (_localLibrary != null)
            {
                var count = index.Result;
                SetLocalLibraryStatus(() => FormatLocalLibraryCount(count));
            }
        }
        finally { IsLocalLibraryScanning = false; }
    }

    private List<Track> AddFilesCore(string[] filePaths)
    {
        var added = new List<Track>();
        foreach (var path in filePaths)
        {
            var track = Track.FromFile(path);
            if (Tracks.Any(t => t.FilePath == track.FilePath))
                continue;

            Tracks.Add(track);
            added.Add(track);
        }

        if (added.Count > 0)
            _audioService.AddTracks(added);

        TabIndex = 0;
        return added;
    }

    public async Task AddLocalFolderAsync(string folder, CancellationToken cancellationToken = default)
    {
        if (_localLibrary == null) return;
        IsLocalLibraryScanning = true;
        try
        {
            var count = await _localLibrary.AddFolderAsync(folder, cancellationToken);
            SetLocalLibraryStatus(() => FormatLocalLibraryCount(count));
        }
        finally { IsLocalLibraryScanning = false; }
    }

    public async Task RescanLocalLibraryAsync(CancellationToken cancellationToken = default)
    {
        if (_localLibrary == null) return;
        IsLocalLibraryScanning = true;
        try
        {
            var count = await _localLibrary.RescanAsync(cancellationToken);
            SetLocalLibraryStatus(() => FormatLocalLibraryCount(count));
        }
        finally { IsLocalLibraryScanning = false; }
    }

    private void SetLocalLibraryStatus(Func<string> factory)
    {
        _localLibraryStatusFactory = factory;
        LocalLibraryStatus = factory();
    }

    private void SetRadioStatus(Func<string> factory)
    {
        _radioStatusFactory = factory;
        RadioStatusMessage = factory();
    }

    private void ClearRadioStatus()
    {
        _radioStatusFactory = null;
        RadioStatusMessage = string.Empty;
    }

    private static string FormatLocalLibraryCount(int count)
        => AppLanguage.T($"本地曲库已收录 {count} 首", $"Local library: {count} tracks");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCts.Cancel();
        CancelActiveSearch();
        _libraryFilterSub.Dispose();
        _nowPlayingSub.Dispose();
        _selectedKugouPlaylistSub.Dispose();
        _kugouAccount.Dispose();
        _kugouFilterSub.Dispose();
        _kugouSortSub?.Dispose();
        _selectedSyncedPlaylistSub.Dispose();
        _searchTextSub.Dispose();
        _favoriteFilterSub?.Dispose();
        _favoriteSortSub?.Dispose();
        _podcastFilterSub.Dispose();
        Tracks.CollectionChanged -= OnTracksChanged;
        AppLanguage.Changed -= _onLanguageChanged;
        if (_musicSearchService is Services.Music.IMusicSourceBroker filterBroker)
            filterBroker.ProviderConfigurationChanged -= _onProviderConfigChanged;
    }

    private static void OpenExternalUrlSafe(string url)
    {
        if (!TrackAttribution.TryNormalizeHttpUrl(url, out var normalized))
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = normalized,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    private void PopulateRadioCategories()
    {
        var selectedKey = SelectedRadioCategory?.Key ?? "lofi";
        RadioCategories.Clear();
        RadioCategories.Add(new RadioCategoryItem("favorites", AppLanguage.T("★ 我的收藏", "★ My Favorites")));
        RadioCategories.Add(new RadioCategoryItem("custom", AppLanguage.Get("S_CustomRadioCategory")));
        RadioCategories.Add(new RadioCategoryItem("lofi", AppLanguage.T("Lofi 低保真", "Lofi")));
        RadioCategories.Add(new RadioCategoryItem("jazz", AppLanguage.T("爵士", "Jazz")));
        RadioCategories.Add(new RadioCategoryItem("classical", AppLanguage.T("古典", "Classical")));
        RadioCategories.Add(new RadioCategoryItem("synthwave", AppLanguage.T("合成波", "Synthwave")));
        RadioCategories.Add(new RadioCategoryItem("pop", AppLanguage.T("流行", "Pop")));
        RadioCategories.Add(new RadioCategoryItem("news", AppLanguage.T("新闻资讯", "News")));
        RadioCategories.Add(new RadioCategoryItem("chinese", AppLanguage.T("中文电台", "Chinese")));
        RadioCategories.Add(new RadioCategoryItem("top", AppLanguage.T("热门榜单", "Top Hits")));
        SelectedRadioCategory = RadioCategories.FirstOrDefault(c => c.Key == selectedKey) ?? RadioCategories.FirstOrDefault();
    }

    public async Task LoadInitialRadioStationsAsync()
    {
        if (RadioStations.Count > 0)
            return;

        var key = SelectedRadioCategory?.Key ?? "lofi";
        await LoadRadioStationsByCategoryAsync(key);
    }

    internal async Task EnsureCustomStationsLoadedAsync()
    {
        if (_customRadioStorage == null || _customStationsCacheLoaded)
            return;

        _customStationsCache = await _customRadioStorage.LoadStationsAsync(_lifetimeCts.Token);
        _customStationsCacheLoaded = true;
    }

    internal async Task SelectAndLoadRadioCategoryAsync(string categoryKey, bool force = false)
    {
        var target = RadioCategories.FirstOrDefault(c =>
            string.Equals(c.Key, categoryKey, StringComparison.OrdinalIgnoreCase));
        var normalizedKey = target?.Key ?? categoryKey;
        _currentCategoryKey = normalizedKey;
        RadioSearchText = string.Empty;
        if (target != null && !ReferenceEquals(SelectedRadioCategory, target))
            SelectedRadioCategory = target;

        await LoadRadioStationsByCategoryAsync(normalizedKey, force);
    }

    public async Task LoadRadioStationsByCategoryAsync(string category, bool force = false)
    {
        _currentCategoryKey = category;
        if (string.Equals(category, "favorites", StringComparison.OrdinalIgnoreCase))
        {
            RadioStations.Clear();
            var favoriteStationTracks = Favorites.Where(t => t.IsLiveStream).ToList();
            foreach (var t in favoriteStationTracks)
            {
                var uuid = t.SourceId?.StartsWith(RadioStation.SourcePrefix, StringComparison.OrdinalIgnoreCase) == true
                    ? t.SourceId[RadioStation.SourcePrefix.Length..]
                    : t.Id;
                RadioStations.Add(new RadioStation
                {
                    StationUuid = uuid,
                    Name = t.Title,
                    StreamUrl = t.FilePath ?? string.Empty,
                    Tags = t.Artist ?? string.Empty,
                    Codec = t.DeclaredCodec ?? "MP3",
                    Bitrate = t.DeclaredBitrateKbps ?? 0,
                    IsFavorite = true
                });
            }
            HasRadioStations = RadioStations.Count > 0;
            if (HasRadioStations)
                ClearRadioStatus();
            else
                SetRadioStatus(() => AppLanguage.T("暂无收藏电台，可在其他流派中点击爱心收藏。", "No favorite radio stations yet. Favorite some stations first."));
            return;
        }

        if (string.Equals(category, "custom", StringComparison.OrdinalIgnoreCase))
        {
            await LoadCustomStationsIntoListAsync();
            return;
        }

        if (_radioBrowserService == null)
        {
            SetRadioStatus(() => AppLanguage.T("电台服务未初始化", "Radio service not initialized"));
            HasRadioStations = false;
            return;
        }

        IsRadioLoading = true;
        SetRadioStatus(() => AppLanguage.T("正在连接全球电台网络...", "Connecting to global radio network..."));
        try
        {
            var stations = await _radioBrowserService.GetStationsByCategoryAsync(category, forceRefresh: force, _lifetimeCts.Token);
            RadioStations.Clear();
            foreach (var s in stations)
            {
                s.IsFavorite = _favoriteIds.Contains(RadioStation.SourcePrefix + s.StationUuid);
                RadioStations.Add(s);
            }
            HasRadioStations = RadioStations.Count > 0;
            if (HasRadioStations)
                ClearRadioStatus();
            else
                SetRadioStatus(() => AppLanguage.T(
                    "暂无可用电台，请稍后重试，或切到「自定义」添加 / 导入 M3U、PLS 电台。",
                    "No stations available right now. Retry later or switch to Custom to add or import M3U/PLS streams."));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load radio stations for category {Category}", category);
            SetRadioStatus(() => AppLanguage.T("电台加载失败，请检查网络后重试", "Failed to load stations; check network and retry"));
            HasRadioStations = false;
        }
        finally
        {
            IsRadioLoading = false;
        }
    }

    public async Task SearchRadioStationsAsync()
    {
        var query = RadioSearchText.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            var key = SelectedRadioCategory?.Key ?? "lofi";
            await LoadRadioStationsByCategoryAsync(key);
            return;
        }

        // 确保自定义电台缓存已加载，便于搜索置顶聚合
        if (_customRadioStorage != null && !_customStationsCacheLoaded)
        {
            _customStationsCache = await _customRadioStorage.LoadStationsAsync(_lifetimeCts.Token);
            _customStationsCacheLoaded = true;
        }

        var matchedCustom = _customStationsCache
            .Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        s.Tags.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (string.Equals(SelectedRadioCategory?.Key, "custom", StringComparison.OrdinalIgnoreCase) || _radioBrowserService == null)
        {
            RadioStations.Clear();
            foreach (var s in matchedCustom)
            {
                s.IsFavorite = _favoriteIds.Contains(RadioStation.SourcePrefix + s.StationUuid);
                RadioStations.Add(s);
            }
            HasRadioStations = RadioStations.Count > 0;
            if (HasRadioStations)
                ClearRadioStatus();
            else
                SetRadioStatus(() => AppLanguage.T($"未找到与“{query}”相关的自定义电台", $"No custom stations found for \"{query}\""));
            return;
        }

        IsRadioLoading = true;
        SetRadioStatus(() => AppLanguage.T($"正在搜索“{query}”...", $"Searching for \"{query}\"..."));
        try
        {
            var remoteStations = await _radioBrowserService.SearchStationsAsync(query, _lifetimeCts.Token);
            RadioStations.Clear();
            foreach (var s in matchedCustom.Concat(remoteStations))
            {
                s.IsFavorite = _favoriteIds.Contains(RadioStation.SourcePrefix + s.StationUuid);
                RadioStations.Add(s);
            }
            HasRadioStations = RadioStations.Count > 0;
            if (HasRadioStations)
                ClearRadioStatus();
            else
                SetRadioStatus(() => AppLanguage.T($"未找到与“{query}”相关的电台", $"No stations found for \"{query}\""));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to search radio stations for {Query}", query);
            SetRadioStatus(() => AppLanguage.T("搜索失败，请重试", "Search failed; try again"));
            HasRadioStations = false;
        }
        finally
        {
            IsRadioLoading = false;
        }
    }

    private async Task LoadCustomStationsIntoListAsync()
    {
        if (_customRadioStorage == null)
        {
            RadioStations.Clear();
            HasRadioStations = false;
            SetRadioStatus(() => AppLanguage.Get("S_NoCustomStations"));
            return;
        }

        IsRadioLoading = true;
        try
        {
            var stations = await _customRadioStorage.LoadStationsAsync(_lifetimeCts.Token);
            _customStationsCache = stations;
            _customStationsCacheLoaded = true;
            RadioStations.Clear();
            foreach (var s in stations)
            {
                s.IsFavorite = _favoriteIds.Contains(RadioStation.SourcePrefix + s.StationUuid);
                RadioStations.Add(s);
            }
            HasRadioStations = RadioStations.Count > 0;
            if (HasRadioStations)
                ClearRadioStatus();
            else
                SetRadioStatus(() => AppLanguage.Get("S_NoCustomStations"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load custom radio stations");
            RadioStations.Clear();
            HasRadioStations = false;
            SetRadioStatus(() => AppLanguage.Get("S_NoCustomStations"));
        }
        finally
        {
            IsRadioLoading = false;
        }
    }

    private void OpenAddCustomStationPanel()
    {
        IsEditingCustomStation = false;
        EditingCustomStationUuid = null;
        IsCustomImportMode = false;
        CustomStationUrl = string.Empty;
        CustomStationName = string.Empty;
        CustomStationTags = string.Empty;
        CustomStationCodec = "MP3";
        CustomStationBitrateText = string.Empty;
        ProbeStatusText = string.Empty;
        ProbeIsWarning = false;
        ImportPreviewStations.Clear();
        HasImportPreview = false;
        ImportSummaryText = string.Empty;
        IsCustomStationPanelOpen = true;
    }

    private void OpenEditCustomStationPanel(RadioStation? station)
    {
        if (station == null || !station.IsCustom)
            return;

        IsEditingCustomStation = true;
        EditingCustomStationUuid = station.StationUuid;
        IsCustomImportMode = false;
        CustomStationUrl = station.StreamUrl;
        CustomStationName = station.Name;
        CustomStationTags = station.Tags;
        CustomStationCodec = string.IsNullOrWhiteSpace(station.Codec) ? "MP3" : station.Codec;
        CustomStationBitrateText = station.Bitrate > 0
            ? station.Bitrate.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        ProbeStatusText = string.Empty;
        ProbeIsWarning = false;
        IsCustomStationPanelOpen = true;
    }

    private void CloseCustomStationPanel()
    {
        IsCustomStationPanelOpen = false;
        IsEditingCustomStation = false;
        EditingCustomStationUuid = null;
        ProbeStatusText = string.Empty;
        ProbeIsWarning = false;
        ImportPreviewStations.Clear();
        HasImportPreview = false;
        ImportSummaryText = string.Empty;
    }

    public async Task ProbeCustomStreamAsync()
    {
        var url = CustomStationUrl.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            ProbeIsWarning = true;
            ProbeStatusText = AppLanguage.T("请输入流地址后再探测", "Enter a stream URL first");
            return;
        }

        if (_radioStreamProbeService == null)
        {
            ProbeIsWarning = true;
            ProbeStatusText = AppLanguage.T("探测服务不可用", "Probe service unavailable");
            return;
        }

        IsProbingStream = true;
        ProbeIsWarning = false;
        ProbeStatusText = AppLanguage.Get("S_Probing");
        try
        {
            var result = await _radioStreamProbeService.ProbeAsync(url, _lifetimeCts.Token);
            if (!string.IsNullOrWhiteSpace(result.Codec))
                CustomStationCodec = result.Codec;
            if (result.BitrateKbps is > 0)
                CustomStationBitrateText = result.BitrateKbps.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(CustomStationName) && !string.IsNullOrWhiteSpace(result.StationName))
                CustomStationName = result.StationName;
            if (string.IsNullOrWhiteSpace(CustomStationTags) && !string.IsNullOrWhiteSpace(result.Tags))
                CustomStationTags = result.Tags;

            if (result.Success)
            {
                if (result.LooksLikeStaticFile)
                {
                    ProbeIsWarning = true;
                    ProbeStatusText = AppLanguage.T(
                        "⚠ 探测到固定大小音频文件，可能非 24/7 直播流",
                        "⚠ Static audio file detected; may not be a 24/7 live stream");
                }
                else
                {
                    ProbeIsWarning = false;
                    var quality = result.BitrateKbps is > 0
                        ? $"{result.Codec ?? "STREAM"} {result.BitrateKbps}k"
                        : (result.Codec ?? "STREAM");
                    ProbeStatusText = AppLanguage.T($"✓ 探测成功 · {quality}", $"✓ Probe OK · {quality}");
                }
            }
            else
            {
                ProbeIsWarning = true;
                ProbeStatusText = $"⚠ {result.ErrorMessage ?? AppLanguage.T("探测失败，仍可手动保存", "Probe failed; you can still save manually")}";
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "ProbeCustomStreamAsync error");
            ProbeIsWarning = true;
            ProbeStatusText = AppLanguage.T("⚠ 探测失败，仍可手动保存", "⚠ Probe failed; you can still save manually");
        }
        finally
        {
            IsProbingStream = false;
        }
    }

    public async Task SaveCustomStationAsync(bool playAfterSave)
    {
        var url = CustomStationUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ProbeIsWarning = true;
            ProbeStatusText = AppLanguage.T("请输入有效的 http:// 或 https:// 流地址", "Enter a valid http:// or https:// stream URL");
            return;
        }

        if (!await MediaUriPolicy.ValidateCustomRadioAsync(uri, _lifetimeCts.Token))
        {
            ProbeIsWarning = true;
            ProbeStatusText = AppLanguage.T("该地址被安全策略拒绝", "Address blocked by security policy");
            return;
        }

        var name = CustomStationName.Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = uri.Host;

        var tags = CustomStationTags.Trim();
        var codec = string.IsNullOrWhiteSpace(CustomStationCodec)
            ? (RadioStreamProbeService.InferCodecFromUrl(uri) ?? "MP3")
            : CustomStationCodec.Trim().ToUpperInvariant();
        var bitrate = int.TryParse(CustomStationBitrateText.Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var parsedBitrate) && parsedBitrate > 0
            ? Math.Min(parsedBitrate, 9999)
            : 0;

        if (_customRadioStorage == null)
            return;

        RadioStation savedStation;
        if (IsEditingCustomStation && !string.IsNullOrWhiteSpace(EditingCustomStationUuid))
        {
            var existing = _customStationsCache.FirstOrDefault(s =>
                string.Equals(s.StationUuid, EditingCustomStationUuid, StringComparison.OrdinalIgnoreCase));
            savedStation = new RadioStation
            {
                StationUuid = EditingCustomStationUuid,
                Name = name,
                StreamUrl = uri.AbsoluteUri,
                Tags = string.IsNullOrWhiteSpace(tags) ? "Custom" : tags,
                Codec = codec,
                Bitrate = bitrate,
                IsFavorite = existing?.IsFavorite ?? _favoriteIds.Contains(RadioStation.SourcePrefix + EditingCustomStationUuid)
            };

            await _customRadioStorage.UpdateStationAsync(savedStation, _lifetimeCts.Token);

            // 四级级联更新：同步收藏夹持久化实体
            var sourceId = RadioStation.SourcePrefix + savedStation.StationUuid;
            var favTrack = Favorites.FirstOrDefault(t => string.Equals(t.Id, sourceId, StringComparison.OrdinalIgnoreCase));
            if (favTrack != null)
            {
                favTrack.Title = savedStation.Name;
                favTrack.Artist = savedStation.DisplayCountryAndTags;
                favTrack.FilePath = savedStation.StreamUrl;
                favTrack.DeclaredCodec = savedStation.Codec;
                favTrack.DeclaredBitrateKbps = savedStation.Bitrate > 0 ? savedStation.Bitrate : null;
                favTrack.ProviderMetadata["stream_url"] = savedStation.StreamUrl;
                favTrack.ProviderMetadata["tags"] = savedStation.Tags;
                favTrack.ProviderMetadata["codec"] = savedStation.Codec;
                favTrack.ProviderMetadata["bitrate"] = savedStation.Bitrate > 0
                    ? savedStation.Bitrate.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : string.Empty;
                ApplyFavoriteFilterAndSort();
                _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        else
        {
            savedStation = new RadioStation
            {
                StationUuid = RadioStation.CreateCustomUuid(),
                Name = name,
                StreamUrl = uri.AbsoluteUri,
                Tags = string.IsNullOrWhiteSpace(tags) ? "Custom" : tags,
                Codec = codec,
                Bitrate = bitrate
            };

            var added = await _customRadioStorage.AddStationAsync(savedStation, _lifetimeCts.Token);
            if (!added)
            {
                ProbeIsWarning = true;
                ProbeStatusText = AppLanguage.T("该电台地址已存在于自定义列表中", "This stream URL already exists");
                return;
            }
        }

        CloseCustomStationPanel();

        var customCategory = RadioCategories.FirstOrDefault(c => string.Equals(c.Key, "custom", StringComparison.OrdinalIgnoreCase));
        if (customCategory != null && !string.Equals(SelectedRadioCategory?.Key, "custom", StringComparison.OrdinalIgnoreCase))
        {
            _currentCategoryKey = "custom";
            RadioSearchText = string.Empty;
            SelectedRadioCategory = customCategory;
        }
        await LoadCustomStationsIntoListAsync();

        if (playAfterSave)
        {
            PlayRadioStation(savedStation);
        }
    }

    public async Task DeleteCustomStationAsync(RadioStation? station)
    {
        if (station == null || !station.IsCustom || _customRadioStorage == null)
            return;

        await _customRadioStorage.RemoveStationAsync(station.StationUuid, _lifetimeCts.Token);

        // 级联删除收藏夹关联项
        var sourceId = RadioStation.SourcePrefix + station.StationUuid;
        if (_favoriteIds.Remove(sourceId))
        {
            var favTrack = Favorites.FirstOrDefault(t => string.Equals(t.Id, sourceId, StringComparison.OrdinalIgnoreCase));
            if (favTrack != null)
                Favorites.Remove(favTrack);
            ApplyFavoriteFilterAndSort();
            _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
        }

        // 若曾意外残留于主歌单，一并移除
        var libraryTrack = Tracks.FirstOrDefault(t => string.Equals(t.Id, sourceId, StringComparison.OrdinalIgnoreCase));
        if (libraryTrack != null)
        {
            RemoveTrackCore(libraryTrack);
            _ = SaveAsync().ContinueWith(t => Log.Warning(t.Exception, "SaveAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
        }

        RadioStations.Remove(station);
        _customStationsCache = _customStationsCache
            .Where(s => !string.Equals(s.StationUuid, station.StationUuid, StringComparison.OrdinalIgnoreCase))
            .ToList();
        HasRadioStations = RadioStations.Count > 0;
        if (!HasRadioStations && string.Equals(SelectedRadioCategory?.Key, "custom", StringComparison.OrdinalIgnoreCase))
            SetRadioStatus(() => AppLanguage.Get("S_NoCustomStations"));
    }

    public async Task LoadImportPlaylistFileAsync(string filePath)
    {
        if (_playlistFileParser == null || string.IsNullOrWhiteSpace(filePath))
            return;

        var result = await _playlistFileParser.ParseFileAsync(filePath, _lifetimeCts.Token);
        ImportPreviewStations.Clear();
        foreach (var s in result.Stations)
            ImportPreviewStations.Add(s);

        HasImportPreview = ImportPreviewStations.Count > 0;
        if (result.Stations.Count == 0 && result.WasTruncated)
        {
            ImportSummaryText = AppLanguage.T("播放列表文件过大（上限 5 MB）", "Playlist file is too large (max 5 MB)");
        }
        else if (result.Stations.Count == 0)
        {
            ImportSummaryText = AppLanguage.T("未在文件中识别到有效的 http/https 电台流", "No valid http/https streams found in file");
        }
        else if (result.WasTruncated)
        {
            ImportSummaryText = result.SkippedCount > 0
                ? AppLanguage.T(
                    $"已识别 {result.Stations.Count} 个电台（超限已截断，跳过 {result.SkippedCount} 个无效项）",
                    $"Found {result.Stations.Count} station(s) (truncated at limit, skipped {result.SkippedCount})")
                : AppLanguage.T(
                    $"已识别 {result.Stations.Count} 个电台（超限已截断）",
                    $"Found {result.Stations.Count} station(s) (truncated at limit)");
        }
        else
        {
            ImportSummaryText = result.SkippedCount > 0
                ? AppLanguage.T(
                    $"已识别 {result.Stations.Count} 个有效电台（跳过 {result.SkippedCount} 个无效/重复项）",
                    $"Found {result.Stations.Count} valid station(s) (skipped {result.SkippedCount})")
                : AppLanguage.T(
                    $"已识别 {result.Stations.Count} 个有效电台",
                    $"Found {result.Stations.Count} valid station(s)");
        }
    }

    public async Task ConfirmImportCustomStationsAsync()
    {
        if (_customRadioStorage == null || ImportPreviewStations.Count == 0)
            return;

        var importedCount = await _customRadioStorage.AddStationsAsync(ImportPreviewStations.ToList(), _lifetimeCts.Token);
        CloseCustomStationPanel();

        var customCategory = RadioCategories.FirstOrDefault(c => string.Equals(c.Key, "custom", StringComparison.OrdinalIgnoreCase));
        if (customCategory != null && !string.Equals(SelectedRadioCategory?.Key, "custom", StringComparison.OrdinalIgnoreCase))
        {
            _currentCategoryKey = "custom";
            RadioSearchText = string.Empty;
            SelectedRadioCategory = customCategory;
        }
        await LoadCustomStationsIntoListAsync();

        if (importedCount > 0)
        {
            ClearRadioStatus();
        }
        else
        {
            SetRadioStatus(() => AppLanguage.T("导入的电台均已存在，未新增重复项", "All stations already exist; no duplicates added"));
        }
    }

    private void PlayRadioStation(RadioStation station)
    {
        _audioService.PlayRadioSoundFx(RadioFxKind.TuningSweep);

        var tracks = RadioStations.Select(s => s.ToTrack()).ToList();
        var startIndex = RadioStations.IndexOf(station);
        if (startIndex < 0) startIndex = 0;

        foreach (var t in tracks)
        {
            if (_favoriteIds.Contains(t.Id))
                t.IsFavorite = true;
        }

        _audioService.StartPlaybackContext(tracks, startIndex, shuffle: false,
            AppLanguage.T("网络电台", "Internet Radio"));
    }

    public async Task LoadInitialPodcastsAsync()
    {
        if (_podcastFeedsLoaded && PodcastFeeds.Count > 0)
            return;

        if (_podcastStorage == null)
        {
            PodcastFeeds.Clear();
            HasPodcastFeeds = false;
            SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyFeeds"));
            return;
        }

        var feeds = await _podcastStorage.LoadFeedsAsync(_lifetimeCts.Token);
        _podcastFeedsLoaded = true;
        _suppressPodcastSelectionLoad = true;
        try
        {
            PodcastFeeds.Clear();
            foreach (var feed in feeds)
                PodcastFeeds.Add(feed);
            HasPodcastFeeds = PodcastFeeds.Count > 0;
            SelectedPodcastFeed = PodcastFeeds.FirstOrDefault();
        }
        finally
        {
            _suppressPodcastSelectionLoad = false;
        }

        if (SelectedPodcastFeed != null)
        {
            await LoadPodcastEpisodesAsync(SelectedPodcastFeed);
        }
        else
        {
            _allPodcastEpisodes.Clear();
            PodcastEpisodes.Clear();
            HasPodcastEpisodes = false;
            SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyFeeds"));
        }
    }

    internal async Task SelectAndLoadPodcastFeedAsync(PodcastFeed feed, bool forceRefresh = false)
    {
        _suppressPodcastSelectionLoad = true;
        try
        {
            if (!ReferenceEquals(SelectedPodcastFeed, feed))
                SelectedPodcastFeed = feed;
        }
        finally
        {
            _suppressPodcastSelectionLoad = false;
        }

        await LoadPodcastEpisodesAsync(feed, forceRefresh);
    }

    public async Task LoadPodcastEpisodesAsync(PodcastFeed feed, bool forceRefresh = false)
    {
        if (_podcastRssService == null)
        {
            HasPodcastEpisodes = false;
            SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyEpisodes"));
            return;
        }

        var gen = Interlocked.Increment(ref _podcastLoadGeneration);
        IsPodcastLoading = true;
        SetPodcastStatus(() => AppLanguage.Get("S_PodcastLoading"));
        try
        {
            var result = await _podcastRssService.FetchFeedAsync(feed.RssUrl, forceRefresh, _lifetimeCts.Token);
            if (gen != Volatile.Read(ref _podcastLoadGeneration) || Volatile.Read(ref _disposed) != 0)
                return;

            if (!result.IsSuccess)
            {
                _allPodcastEpisodes.Clear();
                PodcastEpisodes.Clear();
                HasPodcastEpisodes = false;
                var err = result.ErrorMessage;
                SetPodcastStatus(() => string.IsNullOrWhiteSpace(err) ? AppLanguage.Get("S_PodcastEmptyEpisodes") : err);
                return;
            }

            if (_podcastStorage != null)
            {
                foreach (var ep in result.Episodes)
                {
                    var progress = await _podcastStorage.GetEpisodeProgressAsync(ep.EpisodeKey, _lifetimeCts.Token);
                    if (progress != null)
                    {
                        ep.ResumePositionMs = progress.PositionMs;
                        ep.IsCompleted = progress.IsCompleted;
                    }
                }
            }

            if (gen != Volatile.Read(ref _podcastLoadGeneration) || Volatile.Read(ref _disposed) != 0)
                return;

            _allPodcastEpisodes = result.Episodes.ToList();
            ApplyPodcastFilter();
            if (HasPodcastEpisodes)
                ClearPodcastStatus();
            else
                SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyEpisodes"));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load podcast episodes for {Url}", SensitiveDataSanitizer.SanitizeUrlForLog(feed.RssUrl));
            _allPodcastEpisodes.Clear();
            PodcastEpisodes.Clear();
            HasPodcastEpisodes = false;
            SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyEpisodes"));
        }
        finally
        {
            if (gen == Volatile.Read(ref _podcastLoadGeneration))
                IsPodcastLoading = false;
        }
    }

    private void OpenPodcastSubscribePanel()
    {
        PodcastRssUrlInput = string.Empty;
        PodcastSubscribeError = string.Empty;
        PodcastOpmlStatusText = string.Empty;
        PodcastOpmlIsWarning = false;
        IsPodcastOpmlMode = false;
        IsPodcastSubscribeOpen = true;
    }

    private void ClosePodcastSubscribePanel()
    {
        IsPodcastSubscribeOpen = false;
        PodcastSubscribeError = string.Empty;
        PodcastOpmlStatusText = string.Empty;
        PodcastOpmlIsWarning = false;
    }

    private void ReplacePodcastFeeds(IReadOnlyList<PodcastFeed> feeds, string? preferredRssUrl = null)
    {
        _suppressPodcastSelectionLoad = true;
        try
        {
            PodcastFeeds.Clear();
            foreach (var f in feeds)
                PodcastFeeds.Add(f);
            HasPodcastFeeds = PodcastFeeds.Count > 0;
            SelectedPodcastFeed = string.IsNullOrWhiteSpace(preferredRssUrl)
                ? PodcastFeeds.FirstOrDefault()
                : PodcastFeeds.FirstOrDefault(f =>
                    string.Equals(f.RssUrl, preferredRssUrl, StringComparison.OrdinalIgnoreCase))
                    ?? PodcastFeeds.FirstOrDefault();
        }
        finally
        {
            _suppressPodcastSelectionLoad = false;
        }
    }

    public async Task SubscribePodcastAsync()
    {
        if (_podcastRssService == null || _podcastStorage == null)
            return;

        var url = PodcastRssUrlInput.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            PodcastSubscribeError = AppLanguage.Get("S_PodcastInvalidUrl");
            return;
        }

        IsSubscribingPodcast = true;
        PodcastSubscribeError = string.Empty;
        try
        {
            var result = await _podcastRssService.FetchFeedAsync(url, forceRefresh: true, _lifetimeCts.Token);
            if (!result.IsSuccess || result.Feed == null)
            {
                PodcastSubscribeError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? AppLanguage.Get("S_PodcastInvalidUrl")
                    : result.ErrorMessage;
                return;
            }

            await _podcastStorage.AddOrUpdateFeedAsync(result.Feed, _lifetimeCts.Token);
            var feeds = await _podcastStorage.LoadFeedsAsync(_lifetimeCts.Token);
            _podcastFeedsLoaded = true;
            ReplacePodcastFeeds(feeds, result.Feed.RssUrl);

            foreach (var ep in result.Episodes)
            {
                var progress = await _podcastStorage.GetEpisodeProgressAsync(ep.EpisodeKey, _lifetimeCts.Token);
                if (progress != null)
                {
                    ep.ResumePositionMs = progress.PositionMs;
                    ep.IsCompleted = progress.IsCompleted;
                }
            }

            _allPodcastEpisodes = result.Episodes.ToList();
            ApplyPodcastFilter();
            if (HasPodcastEpisodes)
                ClearPodcastStatus();
            else
                SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyEpisodes"));
            IsPodcastSubscribeOpen = false;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Subscribe podcast failed for {Url}", SensitiveDataSanitizer.SanitizeUrlForLog(url));
            PodcastSubscribeError = AppLanguage.Get("S_PodcastInvalidUrl");
        }
        finally
        {
            IsSubscribingPodcast = false;
        }
    }

    public async Task ImportOpmlFileAsync(string filePath)
    {
        if (_podcastStorage == null || string.IsNullOrWhiteSpace(filePath) || IsImportingPodcastOpml)
            return;

        IsImportingPodcastOpml = true;
        PodcastOpmlIsWarning = false;
        PodcastOpmlStatusText = string.Empty;
        try
        {
            if (!File.Exists(filePath))
            {
                PodcastOpmlIsWarning = true;
                PodcastOpmlStatusText = AppLanguage.T("未找到所选 OPML 文件", "Selected OPML file not found");
                return;
            }

            var info = new FileInfo(filePath);
            if (info.Length > PodcastOpmlService.MaxOpmlChars)
            {
                PodcastOpmlIsWarning = true;
                PodcastOpmlStatusText = AppLanguage.T("OPML 文件超过 5 MB 大小上限", "OPML file exceeds 5 MB limit");
                return;
            }

            var xml = await File.ReadAllTextAsync(filePath, _lifetimeCts.Token);
            var parsed = _podcastOpmlService.Parse(xml);
            if (!parsed.IsSuccess)
            {
                PodcastOpmlIsWarning = true;
                PodcastOpmlStatusText = parsed.ErrorMessage
                    ?? AppLanguage.T("OPML 解析失败", "Failed to parse OPML file");
                return;
            }

            if (parsed.Feeds.Count == 0)
            {
                PodcastOpmlIsWarning = true;
                PodcastOpmlStatusText = AppLanguage.T("OPML 文件中未找到有效的播客订阅地址", "No valid podcast feeds found in OPML");
                return;
            }

            var existingFeeds = await _podcastStorage.LoadFeedsAsync(_lifetimeCts.Token);
            var existingUrls = new HashSet<string>(
                existingFeeds
                    .Select(f => Uri.TryCreate(f.RssUrl.Trim(), UriKind.Absolute, out var eu) ? eu.AbsoluteUri : f.RssUrl.Trim())
                    .Where(u => !string.IsNullOrEmpty(u)),
                StringComparer.OrdinalIgnoreCase);

            var candidates = new List<PodcastFeed>();
            var duplicateCount = 0;
            var blockedCount = parsed.SkippedInvalidCount;

            foreach (var item in parsed.Feeds)
            {
                if (existingUrls.Contains(item.RssUrl))
                {
                    duplicateCount++;
                    continue;
                }

                if (!Uri.TryCreate(item.RssUrl, UriKind.Absolute, out var uri) ||
                    !await _podcastAudioUriValidator(uri, _lifetimeCts.Token))
                {
                    blockedCount++;
                    continue;
                }

                candidates.Add(new PodcastFeed
                {
                    FeedId = PodcastFeed.CustomFeedPrefix + PodcastEpisode.BuildEpisodeKey(item.RssUrl, null, item.RssUrl),
                    Title = item.Title,
                    RssUrl = item.RssUrl,
                    Category = item.Category,
                    LastUpdatedUtc = DateTimeOffset.UtcNow
                });
            }

            var importedCount = candidates.Count > 0
                ? await _podcastStorage.AddFeedsIfMissingAsync(candidates, _lifetimeCts.Token)
                : 0;
            if (candidates.Count > importedCount)
                duplicateCount += candidates.Count - importedCount;

            var refreshedFeeds = await _podcastStorage.LoadFeedsAsync(_lifetimeCts.Token);
            _podcastFeedsLoaded = true;
            var preferredUrl = importedCount > 0 ? candidates[0].RssUrl : SelectedPodcastFeed?.RssUrl;
            ReplacePodcastFeeds(refreshedFeeds, preferredUrl);

            if (importedCount > 0 && SelectedPodcastFeed != null)
                await LoadPodcastEpisodesAsync(SelectedPodcastFeed);

            PodcastOpmlIsWarning = importedCount == 0;
            PodcastOpmlStatusText = BuildOpmlImportSummary(importedCount, duplicateCount, blockedCount);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "OPML import failed for {Path}", filePath);
            PodcastOpmlIsWarning = true;
            PodcastOpmlStatusText = AppLanguage.T("OPML 导入失败，请检查文件编码与格式", "OPML import failed; check file encoding and format");
        }
        finally
        {
            IsImportingPodcastOpml = false;
        }
    }

    public async Task ExportOpmlFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        try
        {
            var feeds = _podcastStorage != null
                ? await _podcastStorage.LoadFeedsAsync(_lifetimeCts.Token)
                : PodcastFeeds.ToList();

            if (feeds.Count == 0)
            {
                PodcastOpmlIsWarning = true;
                PodcastOpmlStatusText = AppLanguage.Get("S_PodcastOpmlNoFeeds");
                return;
            }

            var xml = _podcastOpmlService.Export(feeds);
            await _writeAllTextAsync(filePath, xml);
            PodcastOpmlIsWarning = false;
            PodcastOpmlStatusText = AppLanguage.T(
                $"已导出 {feeds.Count} 个播客订阅至 OPML 文件。",
                $"Exported {feeds.Count} podcast feed(s) to OPML.");
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "OPML export failed for {Path}", filePath);
            PodcastOpmlIsWarning = true;
            PodcastOpmlStatusText = AppLanguage.T("导出 OPML 文件失败", "Failed to export OPML file");
        }
    }

    private static string BuildOpmlImportSummary(int imported, int duplicates, int blockedOrInvalid)
    {
        var details = new List<string>(2);
        if (duplicates > 0)
            details.Add(AppLanguage.T($"跳过 {duplicates} 个重复", $"{duplicates} duplicate(s) skipped"));
        if (blockedOrInvalid > 0)
            details.Add(AppLanguage.T($"忽略 {blockedOrInvalid} 个无效/受限链接", $"{blockedOrInvalid} invalid/blocked"));

        var head = AppLanguage.T($"已导入 {imported} 个播客订阅", $"Imported {imported} podcast feed(s)");
        return details.Count > 0 ? $"{head}（{string.Join("，", details)}）" : head;
    }

    public async Task UnsubscribeCurrentPodcastAsync()
    {
        if (_podcastStorage == null || SelectedPodcastFeed == null)
            return;

        var removedUrl = SelectedPodcastFeed.RssUrl;
        await _podcastStorage.RemoveFeedAsync(removedUrl, _lifetimeCts.Token);
        var feeds = await _podcastStorage.LoadFeedsAsync(_lifetimeCts.Token);
        ReplacePodcastFeeds(feeds);

        if (SelectedPodcastFeed != null)
        {
            await LoadPodcastEpisodesAsync(SelectedPodcastFeed);
        }
        else
        {
            _allPodcastEpisodes.Clear();
            PodcastEpisodes.Clear();
            HasPodcastEpisodes = false;
            SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyFeeds"));
        }
    }

    private void ApplyPodcastFilter()
    {
        var keyword = PodcastFilterText.Trim();
        var filtered = string.IsNullOrEmpty(keyword)
            ? _allPodcastEpisodes
            : _allPodcastEpisodes.Where(ep =>
                (!string.IsNullOrEmpty(ep.Title) && ep.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(ep.Summary) && ep.Summary.Contains(keyword, StringComparison.OrdinalIgnoreCase)));

        PodcastEpisodes.Clear();
        foreach (var ep in filtered)
            PodcastEpisodes.Add(ep);
        HasPodcastEpisodes = PodcastEpisodes.Count > 0;
        if (!HasPodcastEpisodes && !IsPodcastLoading && HasPodcastFeeds)
            SetPodcastStatus(() => AppLanguage.Get("S_PodcastEmptyEpisodes"));
        else if (HasPodcastEpisodes)
            ClearPodcastStatus();
    }

    internal void SetPodcastAudioUriValidatorForTests(Func<Uri, CancellationToken, Task<bool>> validator)
        => _podcastAudioUriValidator = validator ?? MediaUriPolicy.ValidateCustomRadioAsync;

    public Task PlayPodcastEpisodeAsync(PodcastEpisode episode, bool fromStart = false)
        => TryPlayPodcastEpisodeAsync(episode, fromStart);

    internal async Task<bool> TryPlayPodcastEpisodeAsync(PodcastEpisode episode, bool fromStart = false)
    {
        if (episode == null)
            return false;

        if (!Uri.TryCreate(episode.AudioUrl, UriKind.Absolute, out var audioUri) ||
            !await _podcastAudioUriValidator(audioUri, _lifetimeCts.Token))
        {
            SetPodcastStatus(() => AppLanguage.T("播客音频地址被安全策略拒绝", "Podcast audio URL blocked by security policy"));
            return false;
        }

        var snapshot = PodcastEpisodes.ToList();
        var validated = await Task.WhenAll(snapshot.Select(async ep =>
        {
            if (ReferenceEquals(ep, episode))
                return (Episode: ep, Allowed: true);
            if (!Uri.TryCreate(ep.AudioUrl, UriKind.Absolute, out var epUri))
                return (Episode: ep, Allowed: false);
            try
            {
                return (Episode: ep, Allowed: await _podcastAudioUriValidator(epUri, _lifetimeCts.Token));
            }
            catch
            {
                return (Episode: ep, Allowed: false);
            }
        }));

        var safeEpisodes = validated.Where(x => x.Allowed).Select(x => x.Episode).ToList();
        var tracks = safeEpisodes.Select(ep => ep.ToTrack(startFromBeginning: fromStart && ReferenceEquals(ep, episode))).ToList();
        var startIndex = safeEpisodes.IndexOf(episode);
        if (startIndex < 0)
        {
            tracks = [episode.ToTrack(startFromBeginning: fromStart)];
            startIndex = 0;
        }

        _audioService.StartPlaybackContext(tracks, startIndex, shuffle: false,
            AppLanguage.T("播客节目", "Podcast"));
        return true;
    }

    public void SyncPodcastEpisodeProgress(string episodeKey, long positionMs, bool isCompleted)
    {
        var match = _allPodcastEpisodes.FirstOrDefault(ep =>
            string.Equals(ep.EpisodeKey, episodeKey, StringComparison.OrdinalIgnoreCase));
        if (match == null)
            return;

        match.IsCompleted = isCompleted;
        match.ResumePositionMs = isCompleted ? 0 : positionMs;
    }

    private void SetPodcastStatus(Func<string> factory)
    {
        _podcastStatusFactory = factory;
        PodcastStatusMessage = factory();
    }

    private void ClearPodcastStatus()
    {
        _podcastStatusFactory = null;
        PodcastStatusMessage = string.Empty;
    }


    private void RebuildFavoriteSortOptions()
    {
        var currentKind = SelectedFavoriteSortOption?.Kind ?? FavoriteSortKind.DateAddedDesc;
        FavoriteSortOptions.Clear();
        FavoriteSortOptions.Add(new FavoriteSortOption(FavoriteSortKind.DateAddedDesc, AppLanguage.T("最新收藏", "Recently Added")));
        FavoriteSortOptions.Add(new FavoriteSortOption(FavoriteSortKind.TitleAsc, AppLanguage.T("歌曲名 (A-Z)", "Title (A-Z)")));
        FavoriteSortOptions.Add(new FavoriteSortOption(FavoriteSortKind.ArtistAsc, AppLanguage.T("歌手名 (A-Z)", "Artist (A-Z)")));
        FavoriteSortOptions.Add(new FavoriteSortOption(FavoriteSortKind.DurationDesc, AppLanguage.T("时长从长到短", "Duration (Longest)")));
        FavoriteSortOptions.Add(new FavoriteSortOption(FavoriteSortKind.DurationAsc, AppLanguage.T("时长从短到长", "Duration (Shortest)")));

        SelectedFavoriteSortOption = FavoriteSortOptions.FirstOrDefault(o => o.Kind == currentKind)
                                     ?? FavoriteSortOptions[0];
    }

    public void ApplyFavoriteFilterAndSort()
    {
        var songs = Favorites.Where(t => !t.IsLiveStream && !t.IsPodcastEpisode).ToList();
        var stations = Favorites.Where(t => t.IsLiveStream).ToList();

        FavoriteSongsTabTitle = $"{AppLanguage.T("歌曲", "Songs")} ({songs.Count})";
        FavoriteStationsTabTitle = $"{AppLanguage.T("电台", "Radio")} ({stations.Count})";

        var keyword = FavoriteFilterText.Trim();
        IEnumerable<Track> songQuery = songs;
        if (keyword.Length > 0)
        {
            songQuery = songQuery.Where(t =>
                (!string.IsNullOrEmpty(t.Title) && t.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(t.Artist) && t.Artist.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(t.Album) && t.Album.Contains(keyword, StringComparison.OrdinalIgnoreCase)));
        }

        var sortKind = SelectedFavoriteSortOption?.Kind ?? FavoriteSortKind.DateAddedDesc;
        IEnumerable<Track> sortedSongs = sortKind switch
        {
            FavoriteSortKind.TitleAsc => songQuery.OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase),
            FavoriteSortKind.ArtistAsc => songQuery.OrderBy(t => t.DisplayArtist, StringComparer.CurrentCultureIgnoreCase),
            FavoriteSortKind.DurationDesc => songQuery.OrderByDescending(t => t.Duration),
            FavoriteSortKind.DurationAsc => songQuery.OrderBy(t => t.Duration),
            _ => songQuery.Reverse()
        };

        var filteredSongList = sortedSongs.ToList();
        VisibleFavoriteTracks.Clear();
        foreach (var track in filteredSongList)
            VisibleFavoriteTracks.Add(track);

        HasVisibleFavoriteTracks = VisibleFavoriteTracks.Count > 0;
        RefreshBatchLabel();
        if (songs.Count == 0)
        {
            FavoriteSongStatusMessage = AppLanguage.T("暂无收藏歌曲，在播放或搜索时点击爱心即可收藏。", "No favorite songs yet. Click the heart icon while playing or searching to add favorites.");
        }
        else if (VisibleFavoriteTracks.Count == 0)
        {
            FavoriteSongStatusMessage = AppLanguage.T("未找到匹配的收藏歌曲。", "No matching favorite songs found.");
        }
        else
        {
            FavoriteSongStatusMessage = string.Empty;
        }

        FavoriteStations.Clear();
        foreach (var station in stations.AsEnumerable().Reverse())
            FavoriteStations.Add(station);

        HasFavoriteStations = FavoriteStations.Count > 0;
        FavoriteStationStatusMessage = HasFavoriteStations
            ? string.Empty
            : AppLanguage.T("暂无收藏电台，可在网络电台(📻)中点击爱心收藏常用频道。", "No favorite radio stations yet. Click the heart icon in Internet Radio (📻) to favorite stations.");
    }

    private void FavoriteRadioStation(RadioStation station)
    {
        var track = station.ToTrack();
        ToggleFavoriteCommand.Execute(track).Subscribe();
        if (string.Equals(SelectedRadioCategory?.Key, "favorites", StringComparison.OrdinalIgnoreCase))
        {
            _ = LoadRadioStationsByCategoryAsync("favorites");
        }
    }
}

public enum KugouSortKind
{
    DefaultOrder,
    ReverseOrder,
    TitleAsc,
    ArtistAsc
}

public sealed class KugouSortOption
{
    public KugouSortKind Kind { get; }
    public string DisplayName { get; }
    public KugouSortOption(KugouSortKind kind, string displayName)
    {
        Kind = kind;
        DisplayName = displayName;
    }
    public override string ToString() => DisplayName;
}

public enum FavoriteSortKind
{
    DateAddedDesc,
    TitleAsc,
    ArtistAsc,
    DurationDesc,
    DurationAsc
}

public sealed class FavoriteSortOption
{
    public FavoriteSortKind Kind { get; }
    public string DisplayName { get; }
    public FavoriteSortOption(FavoriteSortKind kind, string displayName)
    {
        Kind = kind;
        DisplayName = displayName;
    }
    public override string ToString() => DisplayName;
}

public sealed class RadioCategoryItem
{
    public string Key { get; }
    public string DisplayName { get; }
    public RadioCategoryItem(string key, string displayName)
    {
        Key = key;
        DisplayName = displayName;
    }
    public override string ToString() => DisplayName;
}


// ObservableCollection lacks FindIndex; used by MainWindowViewModel and ChatViewModel
public static class ObservableCollectionExtensions
{
    public static int FindIndex<T>(this ObservableCollection<T> collection, Func<T, bool> predicate)
    {
        for (int i = 0; i < collection.Count; i++)
        {
            if (predicate(collection[i])) return i;
        }
        return -1;
    }
}

// DTOs for JSON deserialization — mutable setters required by JsonSerializer
internal class PlaylistData
{
    public const int CurrentVersion = 3;

    /// <summary>歌单格式版本；v1 文件没有该字段，反序列化后为 0。</summary>
    public int Version { get; set; }
    public List<PlaylistTrack> Tracks { get; set; } = new();
    public List<string> FavoriteIds { get; set; } = new();
    public List<SyncedPlaylistData> SyncedPlaylists { get; set; } = new();
}

public sealed class SyncedPlaylistInfo : System.ComponentModel.INotifyPropertyChanged
{
    private string _name = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string RemoteId { get; set; } = string.Empty;
    public string Name
    {
        get => _name;
        set
        {
            if (value == _name) return;
            _name = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Name)));
        }
    }
    public List<string> TrackSourceIds { get; set; } = new();
    public DateTimeOffset LastSyncedAt { get; set; }
    public int TrackCount => TrackSourceIds.Count;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshTrackCount()
        => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TrackCount)));
}

internal sealed class SyncedPlaylistData
{
    public string Id { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string RemoteId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<string> TrackSourceIds { get; set; } = new();
    public DateTimeOffset LastSyncedAt { get; set; }
}

internal class PlaylistTrack
{
    public string Id { get; set; } = "";
    public PlaylistProviderRef? Provider { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public long DurationMs { get; set; }
    /// <summary>本地曲目保存稳定文件路径；在线曲目恒为空（临时直链不落盘）。</summary>
    public string FilePath { get; set; } = "";
    /// <summary>v1 读取兼容字段；v2 起写入只使用 Provider。</summary>
    public string? SourceId { get; set; }
    public bool IsOnline { get; set; }
    public bool IsFavorite { get; set; }
}

public sealed record SearchSourceFilterOption(string? ProviderId, string DisplayName, bool IsSelected);

internal class PlaylistProviderRef
{
    public string ProviderId { get; set; } = "";
    public string TrackId { get; set; } = "";
    public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
