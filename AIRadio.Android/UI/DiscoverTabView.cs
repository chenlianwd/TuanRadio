using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 发现页签：整合全音源搜歌（网易云/酷狗/开放曲库）、播放队列、HTTPS 网络电台与播客订阅单集（含 AI 速读）。
/// </summary>
public sealed class DiscoverTabView : UserControl
{
    private readonly Button[] _subTabButtons = new Button[4];
    private readonly Control[] _subTabPanels = new Control[4];

    // 搜歌子页
    private readonly TextBox _searchBox;
    private readonly TextBlock _searchStatus;
    private readonly StackPanel _searchList;
    private readonly Button _loadKugouPlaylistsButton;
    private readonly TextBlock _libraryStatus;
    private readonly Button _pickLibraryButton;
    private readonly Button _rescanLibraryButton;
    private readonly Button _clearLibraryButton;
    private readonly Button _localSearchButton;
    private readonly Button _favoritesButton;
    private readonly Button _lastLocalTrackButton;

    // 队列子页
    private readonly TextBlock _queueSummary;
    private readonly StackPanel _queueList;

    // 网络电台子页
    private readonly TextBox _radioSearchBox;
    private readonly TextBox _customStationNameBox;
    private readonly TextBox _customStationUrlBox;
    private readonly TextBlock _radioStatus;
    private readonly StackPanel _radioList;

    // 播客子页
    private readonly TextBox _podcastUrlBox;
    private readonly TextBlock _podcastStatus;
    private readonly StackPanel _podcastFeedsPanel;
    private readonly StackPanel _podcastEpisodesPanel;

    // 大模型写完之前，同一期的速读重复点按不重复生成
    private readonly HashSet<string> _digestingEpisodes = new(StringComparer.OrdinalIgnoreCase);
    private AndroidRadioHost? _host;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "amber");
    private readonly UiLabels _labels = new();
    private int _activeSubTab;
    private bool _libraryBusy;
    private string? _libraryError;
    private bool _showingFavorites;
    private bool _radioShowingSearch;
    private int _searchVersion;
    private int _musicSourcesVersion;
    private const int LocalPageSize = 20;

    public DiscoverTabView()
    {
        // 子页签标签随界面语言，见 ApplyLanguage
        var subTabGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            ColumnSpacing = 6
        };
        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            var btn = new Button
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 7),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                FontSize = 12
            };
            btn.Click += (_, _) => SwitchSubTab(idx);
            _subTabButtons[i] = btn;
            Grid.SetColumn(btn, i);
            subTabGrid.Children.Add(btn);
        }

        // 1. 搜歌面板
        _searchBox = new TextBox();
        _labels.Register(() => _searchBox.Watermark =
            AppLanguage.T("搜索本地与在线歌曲或歌手…", "Search local and online songs or artists…"));
        var searchBtn = MakeLocalizedButton(() => AppLanguage.T("搜索", "Search"), () => _ = DoSearchAsync());
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _searchBox, searchBtn } };
        Grid.SetColumn(_searchBox, 0);
        Grid.SetColumn(searchBtn, 1);

        _loadKugouPlaylistsButton = MakeLocalizedButton(() => AppLanguage.T("同步我的酷狗歌单", "Sync my Kugou playlists"), () => _ = LoadKugouPlaylistsAsync());
        _searchStatus = new TextBlock { FontSize = 12, Text = AppLanguage.T("输入关键词开始跨源搜歌。", "Type a keyword to search across sources.") };
        _searchList = new StackPanel { Spacing = 8 };
        _libraryStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _pickLibraryButton = MakeLocalizedButton(() => AppLanguage.T("选择音乐目录", "Choose music folder"), () => _ = UpdateLocalLibraryAsync(LibraryAction.Pick));
        _rescanLibraryButton = MakeLocalizedButton(() => AppLanguage.T("重扫目录", "Rescan folder"), () => _ = UpdateLocalLibraryAsync(LibraryAction.Rescan));
        _clearLibraryButton = MakeLocalizedButton(() => AppLanguage.T("移除目录", "Remove folder"), () => _ = UpdateLocalLibraryAsync(LibraryAction.Remove));
        _localSearchButton = MakeLocalizedButton(() => AppLanguage.T("仅搜本地", "Local only"), () => _ = SearchLocalLibraryAsync());
        _favoritesButton = MakeLocalizedButton(() => AppLanguage.T("收藏", "Favorites"), () => _ = ShowFavoritesAsync());
        _lastLocalTrackButton = MakeLocalizedButton(() => AppLanguage.T("播放上次的本地歌曲", "Play last local track"), () => _ = PlayLastLocalTrackAsync());
        var libraryActions = new WrapPanel
        {
            ItemSpacing = 6,
            LineSpacing = 6,
            Children = { _pickLibraryButton, _rescanLibraryButton, _clearLibraryButton, _localSearchButton, _favoritesButton }
        };
        _subTabPanels[0] = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Children = { searchRow, libraryActions, _libraryStatus, _lastLocalTrackButton,
                    _loadKugouPlaylistsButton, _searchStatus, _searchList }
            }
        };

        // 2. 队列面板
        _queueSummary = new TextBlock { FontSize = 12 };
        var clearQueueBtn = MakeLocalizedButton(() => AppLanguage.T("清空队列", "Clear queue"), () =>
        {
            _host?.ClearPlaybackQueue();
            RefreshQueue();
        });
        var queueHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { _queueSummary, clearQueueBtn } };
        Grid.SetColumn(_queueSummary, 0);
        Grid.SetColumn(clearQueueBtn, 1);
        _queueList = new StackPanel { Spacing = 6 };
        _subTabPanels[1] = new ScrollViewer
        {
            Content = new StackPanel { Spacing = 10, Children = { queueHeader, _queueList } }
        };

        // 3. 网络电台面板
        _radioSearchBox = new TextBox();
        _labels.Register(() => _radioSearchBox.Watermark = AppLanguage.T(
            "搜索全球公开 HTTPS 电台（如 jazz / lofi）...", "Search public HTTPS stations worldwide (e.g. jazz / lofi)..."));
        var radioSearchBtn = MakeLocalizedButton(() => AppLanguage.T("搜索电台", "Search stations"), () => _ = SearchRadioStationsAsync());
        var radioSearchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _radioSearchBox, radioSearchBtn } };
        Grid.SetColumn(_radioSearchBox, 0);
        Grid.SetColumn(radioSearchBtn, 1);

        _customStationNameBox = new TextBox();
        _labels.Register(() => _customStationNameBox.Watermark = AppLanguage.T("自定义台名", "Custom station name"));
        _customStationUrlBox = new TextBox();
        _labels.Register(() => _customStationUrlBox.Watermark = AppLanguage.T("https://... 音频流地址", "https://... audio stream URL"));
        var addStationBtn = MakeLocalizedButton(() => AppLanguage.T("添加自定义电台", "Add custom station"), () => _ = AddCustomStationAsync());
        _radioStatus = new TextBlock { FontSize = 12, Text = AppLanguage.T("精选 HTTPS 网络电台（点击即播）", "Featured HTTPS stations (tap to play)") };
        _radioList = new StackPanel { Spacing = 8 };
        _subTabPanels[2] = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Children = { radioSearchRow, _customStationNameBox, _customStationUrlBox, addStationBtn, _radioStatus, _radioList }
            }
        };

        // 4. 播客面板
        _podcastUrlBox = new TextBox();
        _labels.Register(() => _podcastUrlBox.Watermark = AppLanguage.T("输入播客 RSS 订阅链接（https://...）", "Podcast RSS feed URL (https://...)"));
        var addPodcastBtn = MakeLocalizedButton(() => AppLanguage.T("订阅", "Subscribe"), () => _ = AddPodcastFeedAsync());
        var podcastRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _podcastUrlBox, addPodcastBtn } };
        Grid.SetColumn(_podcastUrlBox, 0);
        Grid.SetColumn(addPodcastBtn, 1);

        _podcastStatus = new TextBlock { FontSize = 12, Text = AppLanguage.T("点选下方播客订阅加载单集列表。", "Tap a subscription below to load its episodes.") };
        _podcastFeedsPanel = new StackPanel { Spacing = 8 };
        _podcastEpisodesPanel = new StackPanel { Spacing = 8 };
        _subTabPanels[3] = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Children = { podcastRow, _podcastStatus, _podcastFeedsPanel, _podcastEpisodesPanel }
            }
        };

        var panelHost = new Grid();
        foreach (var p in _subTabPanels)
            panelHost.Children.Add(p);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 10,
            Margin = new Thickness(14, 10, 14, 12),
            Children = { subTabGrid, panelHost }
        };
        Grid.SetRow(subTabGrid, 0);
        Grid.SetRow(panelHost, 1);

        Content = root;
        ApplyLanguage();
        SwitchSubTab(0);
    }

    public void Attach(AndroidRadioHost host)
    {
        _host = host;
        Refresh();
    }

    public void Detach() => _host = null;

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _searchStatus.Foreground = palette.BrushTextMuted;
        _libraryStatus.Foreground = palette.BrushTextSecondary;
        _queueSummary.Foreground = palette.BrushTextMuted;
        _radioStatus.Foreground = palette.BrushTextMuted;
        _podcastStatus.Foreground = palette.BrushTextMuted;
        UpdateSubTabStyles();
        Refresh();
    }

    // 静态文案按当前语言重跑；电台与播客订阅列表清空后由 Refresh 按新语言重建。
    // 一次性的搜索结果与已加载的单集保留当时的语言，下次操作后更新，对应的提示行也随之保留。
    internal void ApplyLanguage()
    {
        _labels.Apply();
        var subTabLabels = new[]
        {
            AppLanguage.T("搜歌", "Search"),
            AppLanguage.T("队列", "Queue"),
            AppLanguage.T("电台", "Radio"),
            AppLanguage.T("播客", "Podcasts")
        };
        for (var i = 0; i < _subTabButtons.Length; i++)
            _subTabButtons[i].Content = subTabLabels[i];
        if (_searchList.Children.Count == 0)
            _searchStatus.Text = AppLanguage.T("输入关键词开始跨源搜歌。", "Type a keyword to search across sources.");
        // 电台搜索结果与搜歌结果一样保留当时的语言；当前显示精选列表时才按新语言重建
        if (!_radioShowingSearch)
        {
            _radioStatus.Text = AppLanguage.T("精选 HTTPS 网络电台（点击即播）", "Featured HTTPS stations (tap to play)");
            _radioList.Children.Clear();
        }
        if (_podcastEpisodesPanel.Children.Count == 0)
            _podcastStatus.Text = AppLanguage.T("点选下方播客订阅加载单集列表。", "Tap a subscription below to load its episodes.");
        _podcastFeedsPanel.Children.Clear();
        Refresh();
    }

    public void Refresh()
    {
        if (_host is null)
            return;

        if (_musicSourcesVersion != _host.MusicSourcesVersion)
        {
            _musicSourcesVersion = _host.MusicSourcesVersion;
            _searchVersion++;
            _searchList.Children.Clear();
            _searchStatus.Text = AppLanguage.T("输入关键词开始跨源搜歌。", "Type a keyword to search across sources.");
            _showingFavorites = false;
        }
        _loadKugouPlaylistsButton.IsVisible = _host.KugouPlaylists.IsLoggedIn && _host.MusicBroker.IsProviderEnabled("kugou");
        RefreshLocalLibrary(_host);
        RefreshQueue();
        if (_activeSubTab == 2 && _radioList.Children.Count == 0)
            _ = LoadDefaultRadioStationsAsync();
        if (_activeSubTab == 3 && _podcastFeedsPanel.Children.Count == 0)
            _ = LoadPodcastFeedsAsync();
    }

    private void SwitchSubTab(int index)
    {
        _activeSubTab = index;
        for (var i = 0; i < _subTabPanels.Length; i++)
            _subTabPanels[i].IsVisible = i == index;
        UpdateSubTabStyles();

        if (index == 1) RefreshQueue();
        else if (index == 2 && _radioList.Children.Count == 0) _ = LoadDefaultRadioStationsAsync();
        else if (index == 3 && _podcastFeedsPanel.Children.Count == 0) _ = LoadPodcastFeedsAsync();
    }

    private void UpdateSubTabStyles()
    {
        for (var i = 0; i < _subTabButtons.Length; i++)
        {
            var active = i == _activeSubTab;
            _subTabButtons[i].Background = active ? _palette.BrushAccent : _palette.BrushSurface;
            _subTabButtons[i].Foreground = active ? _palette.BrushAccentFg : _palette.BrushTextPrimary;
            _subTabButtons[i].BorderBrush = active ? _palette.BrushAccent : _palette.BrushBorder;
            _subTabButtons[i].BorderThickness = new Thickness(1);
        }
    }

    private async Task DoSearchAsync()
    {
        if (_host is not { } host)
            return;
        var query = _searchBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query))
            return;
        var version = ++_searchVersion;
        _showingFavorites = false;

        _searchStatus.Text = AppLanguage.T($"正在搜索「{query}」...", $"Searching for “{query}”...");
        _searchList.Children.Clear();

        var results = await host.SearchOpenCatalogAsync(query);
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _searchVersion || !ReferenceEquals(_host, host))
                return;
            _searchStatus.Text = results.Count == 0
                ? AppLanguage.T("未找到结果，请换个关键词或检查网络。", "No results. Try another keyword or check the network.")
                : AppLanguage.T($"共找到 {results.Count} 首曲目：", $"Found {results.Count} tracks:");
            RenderOnlineTrackList(host, results);
        });
    }

    private void RefreshLocalLibrary(AndroidRadioHost host)
    {
        var selected = host.LocalLibrary.DocumentFolder is not null;
        _pickLibraryButton.IsEnabled = _rescanLibraryButton.IsEnabled = _clearLibraryButton.IsEnabled = !_libraryBusy;
        _rescanLibraryButton.IsVisible = _clearLibraryButton.IsVisible = selected;
        var enabled = host.LocalMusicEnabled;
        _localSearchButton.IsEnabled = enabled;
        _lastLocalTrackButton.IsVisible = enabled && host.LastLocalTrack is not null;
        if (_libraryBusy)
            return;
        _libraryStatus.Text = _libraryError ?? host.LocalFolderRecoveryError ?? (enabled switch
        {
            false => AppLanguage.T("本地曲库已停用，可在设置中开启。", "Local library is off. Enable it in Settings."),
            true when selected => AppLanguage.T($"本地曲库 · {host.LocalLibrary.TrackCount} 首", $"Local library · {host.LocalLibrary.TrackCount} tracks"),
            _ => AppLanguage.T("可以选择手机上的音乐目录。", "You can choose a music folder on this phone.")
        });
    }

    private enum LibraryAction { Pick, Rescan, Remove }

    private async Task UpdateLocalLibraryAsync(LibraryAction action)
    {
        if (_host is not { } host || _libraryBusy)
            return;
        var version = _searchVersion;
        _libraryError = null;
        _libraryBusy = true;
        RefreshLocalLibrary(host);
        try
        {
            if (action == LibraryAction.Pick)
            {
                _libraryStatus.Text = AppLanguage.T("请选择音乐目录。", "Choose a music folder.");
                if (!await host.PickLocalMusicFolderAsync())
                {
                    _libraryStatus.Text = string.Empty;
                    return;
                }
            }
            else if (action == LibraryAction.Rescan)
            {
                _libraryStatus.Text = AppLanguage.T("正在更新本地曲库…", "Updating the local library…");
                await host.RescanLocalMusicFolderAsync();
            }
            else
            {
                await host.RemoveLocalMusicFolderAsync();
            }

            _libraryStatus.Text = string.Empty;
            if (version == _searchVersion)
                await SearchLocalLibraryAsync();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or Java.Lang.SecurityException)
        {
            _libraryError = AppLanguage.T("目录读取权限已失效，请重新选择音乐目录。", "Folder access has expired. Choose the music folder again.");
        }
        catch (Exception)
        {
            _libraryError = AppLanguage.T("无法读取或保存音乐目录，请检查目录是否仍可访问。",
                "The music folder couldn't be read or saved. Check that it's still accessible.");
        }
        finally
        {
            _libraryBusy = false;
            RefreshLocalLibrary(host);
        }
    }

    private async Task SearchLocalLibraryAsync(int offset = 0, string? query = null)
    {
        if (_host is not { LocalMusicEnabled: true } host)
            return;
        var version = ++_searchVersion;
        _showingFavorites = false;
        query ??= _searchBox.Text?.Trim() ?? string.Empty;
        var results = await Task.Run(() =>
            host.LocalLibrary.SearchPageAsync(query, offset, LocalPageSize + 1, CancellationToken.None));
        if (version != _searchVersion || !ReferenceEquals(_host, host))
            return;
        var count = Math.Min(results.Count, LocalPageSize);
        _searchStatus.Text = count == 0
            ? AppLanguage.T("本地曲库没有匹配曲目。", "No matching tracks in the local library.")
            : AppLanguage.T($"本地曲目 · 第 {offset + 1}–{offset + count} 首", $"Local tracks · {offset + 1}–{offset + count}");
        RenderOnlineTrackList(host, results.Take(count).ToArray());
        AddLocalPageControls(offset, results.Count > LocalPageSize, next => _ = SearchLocalLibraryAsync(next, query));
    }

    // 收藏列表：在线收藏按收藏时间倒序，本地收藏按歌名接在后面。在线收藏在后台读出，读完再列
    private async Task ShowFavoritesAsync()
    {
        if (_host is not { } host)
            return;
        var version = ++_searchVersion;
        _showingFavorites = true;
        await host.OnlineFavoritesReady;
        if (version == _searchVersion && ReferenceEquals(_host, host))
            ShowFavorites(0);
    }

    private void ShowFavorites(int offset)
    {
        if (_host is not { } host)
            return;
        var tracks = host.GetOnlineFavorites().ToList();
        if (host.LocalMusicEnabled)
            tracks.AddRange(host.GetLocalFavorites());
        _searchStatus.Text = tracks.Count == 0
            ? AppLanguage.T("还没有收藏的歌曲。", "No favorite tracks yet.")
            : AppLanguage.T($"收藏 · {tracks.Count} 首", $"Favorites · {tracks.Count}");
        RenderOnlineTrackList(host, tracks.Skip(offset).Take(LocalPageSize).ToArray());
        AddLocalPageControls(offset, tracks.Count > offset + LocalPageSize, ShowFavorites);
    }

    // 收藏列表里增删后整页重列；其他列表里只刷新这一行的心形
    private async Task ToggleOnlineFavoriteAsync(AndroidRadioHost host, OnlineTrack track, Action refreshRow)
    {
        await host.ToggleOnlineFavoriteAsync(track);
        if (!ReferenceEquals(_host, host))
            return;
        if (_showingFavorites)
            ShowFavorites(0);
        else
            refreshRow();
    }

    private void AddLocalPageControls(int offset, bool hasNext, Action<int> goTo)
    {
        if (offset == 0 && !hasNext)
            return;
        var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (offset > 0)
            pages.Children.Add(MakeCompactButton(AppLanguage.T("上一页", "Previous"), () => goTo(offset - LocalPageSize)));
        if (hasNext)
            pages.Children.Add(MakeCompactButton(AppLanguage.T("下一页", "Next"), () => goTo(offset + LocalPageSize)));
        _searchList.Children.Insert(0, pages);
    }

    private async Task PlayLastLocalTrackAsync()
    {
        if (_host is { LocalMusicEnabled: true, LastLocalTrack: { } track } host &&
            await host.PlayOnlineTrackAsync(track) == TrackSelectionResult.Unavailable)
            _searchStatus.Text = AppLanguage.T(
                "本地歌曲已移除或无法访问，请重扫目录或重新授权。",
                "This local track is missing or inaccessible. Rescan the folder or re-authorize access.");
    }

    private async Task LoadKugouPlaylistsAsync()
    {
        if (_host is not { } host || !host.KugouPlaylists.IsLoggedIn)
            return;
        var version = ++_searchVersion;
        _showingFavorites = false;

        _searchStatus.Text = AppLanguage.T("正在同步酷狗云端歌单...", "Syncing Kugou cloud playlists...");
        try
        {
            var playlists = await host.KugouPlaylists.GetUserPlaylistsAsync();
            Dispatcher.UIThread.Post(() =>
            {
                if (version != _searchVersion || !ReferenceEquals(_host, host))
                    return;
                _searchList.Children.Clear();
                _searchStatus.Text = AppLanguage.T(
                    $"已同步 {playlists.Count} 个酷狗歌单（点选加载曲目）：",
                    $"Synced {playlists.Count} Kugou playlists (tap one to load its tracks):");
                foreach (var pl in playlists)
                {
                    var captured = pl;
                    var btn = MakeRowCard($"♫ {captured.Name}", AppLanguage.T($"共 {captured.TrackCount} 首", $"{captured.TrackCount} tracks"),
                        AppLanguage.T("打开", "Open"), async () =>
                    {
                        var playlistVersion = ++_searchVersion;
                        _searchStatus.Text = AppLanguage.T($"正在加载歌单「{captured.Name}」...", $"Loading playlist “{captured.Name}”...");
                        var tracks = await host.KugouPlaylists.GetPlaylistTracksAsync(captured.Id, captured.TrackCount);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (playlistVersion != _searchVersion || !ReferenceEquals(_host, host))
                                return;
                            _searchStatus.Text = AppLanguage.T(
                                $"歌单「{captured.Name}」共 {tracks.Count} 首：",
                                $"Playlist “{captured.Name}” has {tracks.Count} tracks:");
                            RenderOnlineTrackList(host, tracks);
                        });
                    });
                    _searchList.Children.Add(btn);
                }
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (version == _searchVersion && ReferenceEquals(_host, host))
                    _searchStatus.Text = AppLanguage.T($"酷狗歌单加载失败：{ex.Message}", $"Couldn't load Kugou playlists: {ex.Message}");
            });
        }
    }

    private void RenderOnlineTrackList(AndroidRadioHost host, IReadOnlyList<OnlineTrack> tracks)
    {
        _searchList.Children.Clear();
        foreach (var item in tracks.Take(LocalPageSize))
        {
            var captured = item;
            var local = host.LocalLibrary.FindTrack(captured.Id) is not null;
            var tag = string.IsNullOrWhiteSpace(captured.Source) ? string.Empty : $"[{AppLanguage.MusicSourceName(captured.Source)}] ";
            var playBtn = MakeCompactButton(AppLanguage.T("▶ 播放", "▶ Play"), async () =>
            {
                if (await host.PlayOnlineTrackAsync(captured) == TrackSelectionResult.Unavailable)
                    _searchStatus.Text = local
                        ? AppLanguage.T(
                            "本地歌曲已移除或无法访问，请重扫目录或重新授权。",
                            "This local track is missing or inaccessible. Rescan the folder or re-authorize access.")
                        : AppLanguage.T(
                            "这首歌暂时无法播放，可能已下架或音源已停用。",
                            "This track can't be played right now. It may have been removed or its music source is off.");
            });
            playBtn.Background = _palette.BrushAccent;
            playBtn.Foreground = _palette.BrushAccentFg;
            var queueBtn = MakeCompactButton(AppLanguage.T("+ 队列", "+ Queue"), () => _ = host.EnqueueOnlineTrackAsync(captured));
            var playNextBtn = MakeCompactButton(AppLanguage.T("插播", "Play next"), () => _ = host.PlayOnlineTrackNextAsync(captured));

            var title = new TextBlock { Text = $"{tag}{captured.Title}", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = _palette.BrushTextPrimary, TextWrapping = TextWrapping.Wrap };
            var sub = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(captured.Artist) ? AppLanguage.T("未知艺术家", "Unknown artist") : captured.Artist,
                FontSize = 11,
                Foreground = _palette.BrushTextMuted
            };
            var textStack = new StackPanel { Spacing = 2, Children = { title, sub } };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { queueBtn, playNextBtn, playBtn } };

            // 本地歌曲的收藏记在本地曲库，在线歌曲的收藏另存一份
            var favorite = new Button { Padding = new Thickness(7, 6), FontSize = 14 };
            void RefreshFavorite()
            {
                var saved = local ? host.IsLocalFavorite(captured.Id) : host.IsOnlineFavorite(captured.Id);
                favorite.Content = saved ? "♥" : "♡";
                Avalonia.Automation.AutomationProperties.SetName(favorite,
                    AppLanguage.T(saved ? "取消收藏" : "收藏歌曲", saved ? "Remove favorite" : "Favorite track"));
            }
            RefreshFavorite();
            favorite.Click += (_, _) =>
            {
                if (local)
                {
                    host.ToggleLocalFavorite(captured.Id);
                    if (_showingFavorites)
                        ShowFavorites(0);
                    else
                        RefreshFavorite();
                }
                else
                    _ = ToggleOnlineFavoriteAsync(host, captured, RefreshFavorite);
            };
            actions.Children.Insert(0, favorite);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { textStack, actions } };
            Grid.SetColumn(textStack, 0);
            Grid.SetColumn(actions, 1);

            _searchList.Children.Add(new Border
            {
                Background = _palette.BrushSurface,
                BorderBrush = _palette.BrushBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8),
                Child = grid
            });
        }
    }

    private void RefreshQueue()
    {
        if (_host is not { } host)
            return;

        _queueList.Children.Clear();
        var list = host.Audio.PlaybackQueue;
        var current = host.Audio.CurrentTrack;
        var currentIndex = host.Audio.PlaybackQueueIndex;
        _queueSummary.Text = list.Count == 0
            ? AppLanguage.T("当前播放队列为空。", "The play queue is empty.")
            : AppLanguage.T($"播放队列共 {list.Count} 首（点击切换）", $"{list.Count} tracks in the queue (tap to switch)");
        for (var i = 0; i < list.Count; i++)
        {
            var idx = i;
            var track = list[i];
            var isCurrent = currentIndex == idx && (ReferenceEquals(current, track) ||
                (current?.SourceId is { } currentId && currentId == track.SourceId));
            List<Button>? queueButtons = null;
            if (!isCurrent)
            {
                // 正在播放的那一首留在原位：紧挨它下面的不能上移，最末的不能下移
                queueButtons =
                [
                    MakeQueueIconButton("▲", AppLanguage.T("上移", "Move up"),
                        () => host.MovePlaybackQueueItem(idx, idx - 1), enabled: idx > 0 && idx - 1 != currentIndex),
                    MakeQueueIconButton("▼", AppLanguage.T("下移", "Move down"),
                        () => host.MovePlaybackQueueItem(idx, idx + 1), enabled: idx < list.Count - 1),
                    MakeQueueIconButton("✕", AppLanguage.T("移除", "Remove from queue"), () => host.RemovePlaybackQueueItem(idx))
                ];
            }
            var card = MakeRowCard(
                (isCurrent ? "♪ " : $"{idx + 1}. ") + track.Title,
                track.DisplayArtist,
                isCurrent && host.Audio.IsPlaying
                    ? AppLanguage.T("在播", "Playing")
                    : isCurrent && host.CanResumePlaybackSession ? AppLanguage.T("续播", "Resume") : AppLanguage.T("播放", "Play"),
                async () =>
                {
                    if (isCurrent && host.CanResumePlaybackSession)
                        await host.PlayAsync();
                    else
                        host.Audio.StartPlaybackContext(list, idx);
                },
                extraButtons: queueButtons);
            _queueList.Children.Add(card);
        }
    }

    // 队列行里的单字按钮：窄屏上省宽度，读屏靠自动化名称
    private Button MakeQueueIconButton(string glyph, string automationName, Action onClick, bool enabled = true)
    {
        var btn = MakeCompactButton(glyph, () =>
        {
            onClick();
            RefreshQueue();
        });
        btn.Padding = new Thickness(7, 6);
        btn.IsEnabled = enabled;
        Avalonia.Automation.AutomationProperties.SetName(btn, automationName);
        return btn;
    }

    private async Task LoadDefaultRadioStationsAsync()
    {
        if (_host is not { } host)
            return;

        var custom = await host.CustomRadio.LoadStationsAsync();
        Dispatcher.UIThread.Post(() =>
        {
            _radioShowingSearch = false;
            _radioList.Children.Clear();
            foreach (var st in custom)
            {
                var captured = st;
                _radioList.Children.Add(MakeRowCard($"★ {captured.Name}", captured.StreamUrl, AppLanguage.T("调台", "Tune in"), () =>
                {
                    host.PlayRadioStation(captured, userConfigured: true);
                    return Task.CompletedTask;
                }));
            }
            foreach (var preset in AndroidRadioHost.VerifiedHttpsStations)
            {
                var captured = preset;
                _radioList.Children.Add(MakeRowCard(captured.Name, $"{captured.Genre} · HTTPS Live", AppLanguage.T("调台", "Tune in"), () =>
                {
                    host.PlayCuratedStation(captured.Name, captured.StreamUrl);
                    return Task.CompletedTask;
                }));
            }
        });
    }

    private async Task SearchRadioStationsAsync()
    {
        if (_host is not { } host)
            return;
        var keyword = _radioSearchBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(keyword))
        {
            await LoadDefaultRadioStationsAsync();
            return;
        }

        _radioStatus.Text = AppLanguage.T($"正在搜索 HTTPS 电台「{keyword}」...", $"Searching HTTPS stations for “{keyword}”...");
        var stations = await host.RadioBrowser.SearchStationsAsync(keyword, CancellationToken.None);
        var httpsOnly = stations
            .Where(s => s.StreamUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Take(15)
            .ToList();

        Dispatcher.UIThread.Post(() =>
        {
            _radioShowingSearch = httpsOnly.Count > 0;
            _radioList.Children.Clear();
            _radioStatus.Text = httpsOnly.Count == 0
                ? AppLanguage.T("未找到 HTTPS 电台，可尝试下方精选电台。", "No HTTPS stations found. Try the featured stations below.")
                : AppLanguage.T($"找到 {httpsOnly.Count} 个 HTTPS 电台：", $"Found {httpsOnly.Count} HTTPS stations:");
            foreach (var st in httpsOnly)
            {
                var captured = st;
                _radioList.Children.Add(MakeRowCard(captured.Name, $"{captured.Country} · {captured.Codec} {captured.Bitrate}k", AppLanguage.T("调台", "Tune in"), () =>
                {
                    host.PlayRadioStation(captured);
                    return Task.CompletedTask;
                }));
            }
        });
    }

    private async Task AddCustomStationAsync()
    {
        if (_host is not { } host)
            return;
        var name = _customStationNameBox.Text?.Trim();
        var url = _customStationUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            _radioStatus.Text = AppLanguage.T("Android 端仅允许添加 HTTPS 音频流地址。", "Only HTTPS audio stream URLs can be added on Android.");
            return;
        }

        await host.CustomRadio.AddStationAsync(new RadioStation
        {
            Name = string.IsNullOrWhiteSpace(name) ? url : name,
            StreamUrl = url,
            Tags = "自定义电台"
        });
        _customStationNameBox.Text = string.Empty;
        _customStationUrlBox.Text = string.Empty;
        _radioStatus.Text = AppLanguage.T("已保存自定义 HTTPS 电台。", "Custom HTTPS station saved.");
        await LoadDefaultRadioStationsAsync();
    }

    private async Task LoadPodcastFeedsAsync()
    {
        if (_host is not { } host)
            return;

        var feeds = await host.Podcasts.LoadFeedsAsync();
        Dispatcher.UIThread.Post(() =>
        {
            _podcastFeedsPanel.Children.Clear();
            foreach (var feed in feeds)
            {
                var captured = feed;
                _podcastFeedsPanel.Children.Add(MakeRowCard(
                    $"🎙 {captured.Title}",
                    captured.DisplaySubTitle,
                    AppLanguage.T("加载单集", "Load episodes"),
                    () => LoadPodcastEpisodesAsync(captured)));
            }
        });
    }

    private async Task AddPodcastFeedAsync()
    {
        if (_host is not { } host)
            return;
        var rssUrl = _podcastUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(rssUrl) || !rssUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            _podcastStatus.Text = AppLanguage.T("请输入有效的 HTTPS 播客 RSS 地址。", "Enter a valid HTTPS podcast RSS URL.");
            return;
        }

        _podcastStatus.Text = AppLanguage.T("正在解析 RSS 订阅源...", "Parsing the RSS feed...");
        var parsed = await host.PodcastRss.FetchFeedAsync(rssUrl, forceRefresh: true);
        if (!parsed.IsSuccess || parsed.Feed == null)
        {
            Dispatcher.UIThread.Post(() => _podcastStatus.Text = AppLanguage.T(
                $"解析失败：{parsed.ErrorMessage ?? "RSS 格式无效"}",
                $"Couldn't parse the feed: {parsed.ErrorMessage ?? "invalid RSS format"}"));
            return;
        }

        await host.Podcasts.AddOrUpdateFeedAsync(parsed.Feed);
        Dispatcher.UIThread.Post(() =>
        {
            _podcastUrlBox.Text = string.Empty;
            _podcastStatus.Text = AppLanguage.T(
                $"已订阅「{parsed.Feed.Title}」（{parsed.Episodes.Count} 期单集）",
                $"Subscribed to “{parsed.Feed.Title}” ({parsed.Episodes.Count} episodes)");
            RenderPodcastEpisodes(host, parsed.Episodes);
        });
        await LoadPodcastFeedsAsync();
    }

    private async Task LoadPodcastEpisodesAsync(PodcastFeed feed)
    {
        if (_host is not { } host)
            return;

        Dispatcher.UIThread.Post(() => _podcastStatus.Text =
            AppLanguage.T($"正在拉取「{feed.Title}」单集...", $"Fetching episodes of “{feed.Title}”..."));
        var result = await host.PodcastRss.FetchFeedAsync(feed.RssUrl);
        if (!result.IsSuccess)
        {
            Dispatcher.UIThread.Post(() => _podcastStatus.Text = AppLanguage.T(
                $"拉取失败：{result.ErrorMessage ?? "网络超时"}",
                $"Couldn't fetch the feed: {result.ErrorMessage ?? "timed out"}"));
            return;
        }

        foreach (var ep in result.Episodes)
        {
            var prog = await host.Podcasts.GetEpisodeProgressAsync(ep.EpisodeKey);
            if (prog != null)
            {
                ep.ResumePositionMs = prog.PositionMs;
                ep.IsCompleted = prog.IsCompleted;
            }
        }

        Dispatcher.UIThread.Post(() =>
        {
            _podcastStatus.Text = AppLanguage.T(
                $"「{feed.Title}」共 {result.Episodes.Count} 期：",
                $"“{feed.Title}” has {result.Episodes.Count} episodes:");
            RenderPodcastEpisodes(host, result.Episodes);
        });
    }

    private void RenderPodcastEpisodes(AndroidRadioHost host, IReadOnlyList<PodcastEpisode> episodes)
    {
        _podcastEpisodesPanel.Children.Clear();
        foreach (var ep in episodes.Take(15))
        {
            var captured = ep;
            var meta = string.IsNullOrWhiteSpace(captured.DisplayProgressBadge)
                ? captured.DisplayMeta
                : $"{captured.DisplayMeta} · {captured.DisplayProgressBadge}";
            var digestButton = MakeCompactButton(AppLanguage.T("AI 速读", "AI digest"), () => _ = DigestEpisodeAsync(captured));
            _podcastEpisodesPanel.Children.Add(MakeRowCard(captured.Title, meta, AppLanguage.T("▶ 收听", "▶ Listen"), () =>
            {
                host.PlayPodcastEpisode(captured);
                return Task.CompletedTask;
            }, digestButton));
        }
    }

    // 进度与结果都写在上面的状态行；速读正文进气泡并朗读，DJ 卡片同步显示
    private async Task DigestEpisodeAsync(PodcastEpisode episode)
    {
        if (_host is not { } host || !_digestingEpisodes.Add(episode.EpisodeKey))
            return;

        _podcastStatus.Text = AppLanguage.T("正在生成这期的速读…", "Writing a digest for this episode…");
        try
        {
            var (done, message) = await host.DigestPodcastEpisodeAsync(episode);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_host, host))
                    return;
                _podcastStatus.Text = done
                    ? AppLanguage.T(
                        $"「{episode.Title}」：{message}",
                        $"“{episode.Title}”: {message}")
                    : message;
            });
        }
        finally
        {
            _digestingEpisodes.Remove(episode.EpisodeKey);
        }
    }

    // leadingButton 放在主操作左边，给行里多一个动作（播客单集的 AI 速读）；extraButtons 再往左依次排
    private Border MakeRowCard(string titleText, string subtitleText, string actionLabel, Func<Task> onAction,
        Button? leadingButton = null, IReadOnlyList<Button>? extraButtons = null)
    {
        var title = new TextBlock { Text = titleText, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = _palette.BrushTextPrimary, TextWrapping = TextWrapping.Wrap };
        var sub = new TextBlock { Text = subtitleText, FontSize = 11, Foreground = _palette.BrushTextMuted, TextWrapping = TextWrapping.Wrap };
        var btn = MakeCompactButton(actionLabel, () => _ = onAction());
        btn.Background = _palette.BrushElevated;
        btn.Foreground = _palette.BrushTextPrimary;
        btn.BorderBrush = _palette.BrushBorder;
        btn.BorderThickness = new Thickness(1);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { btn } };
        if (leadingButton is not null)
        {
            StyleAsSecondary(leadingButton);
            actions.Children.Insert(0, leadingButton);
        }
        if (extraButtons is not null)
        {
            // 倒序插到最前面，行里从左到右仍是传入的顺序
            for (var i = extraButtons.Count - 1; i >= 0; i--)
            {
                StyleAsSecondary(extraButtons[i]);
                actions.Children.Insert(0, extraButtons[i]);
            }
        }

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { new StackPanel { Spacing = 2, Children = { title, sub } }, actions }
        };
        Grid.SetColumn((Control)grid.Children[0], 0);
        Grid.SetColumn(actions, 1);

        return new Border
        {
            Background = _palette.BrushSurface,
            BorderBrush = _palette.BrushBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8),
            Child = grid
        };
    }

    private void StyleAsSecondary(Button button)
    {
        button.Background = _palette.BrushElevated;
        button.Foreground = _palette.BrushTextPrimary;
        button.BorderBrush = _palette.BrushBorder;
        button.BorderThickness = new Thickness(1);
    }

    // 构造时写死的按钮：登记取词委托，语言变化时整批重跑。列表行里的按钮每次重建，不走这里
    private Button MakeLocalizedButton(Func<string> text, Action onClick)
    {
        var btn = MakeCompactButton(text(), onClick);
        _labels.Register(() => btn.Content = text());
        return btn;
    }

    private static Button MakeCompactButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
