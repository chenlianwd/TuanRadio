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
/// 发现页签：整合全音源搜歌（网易云/酷狗/开放曲库）、播放队列、HTTPS 网络电台与播客订阅单集。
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

    private AndroidRadioHost? _host;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "amber");
    private int _activeSubTab;
    private bool _libraryBusy;
    private string? _libraryError;
    private bool _showingFavorites;
    private int _searchVersion;
    private const int LocalPageSize = 20;

    public DiscoverTabView()
    {
        var labels = new[] { "搜歌", "队列", "电台", "播客" };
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
                Content = labels[i],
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
        _searchBox = new TextBox { Watermark = "搜索本地与在线歌曲或歌手…" };
        var searchBtn = MakeCompactButton("搜索", () => _ = DoSearchAsync());
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _searchBox, searchBtn } };
        Grid.SetColumn(_searchBox, 0);
        Grid.SetColumn(searchBtn, 1);

        _loadKugouPlaylistsButton = MakeCompactButton("同步我的酷狗歌单", () => _ = LoadKugouPlaylistsAsync());
        _searchStatus = new TextBlock { FontSize = 12, Text = "输入关键词开始跨源搜歌。" };
        _searchList = new StackPanel { Spacing = 8 };
        _libraryStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _pickLibraryButton = MakeCompactButton("选择音乐目录", () => _ = UpdateLocalLibraryAsync(LibraryAction.Pick));
        _rescanLibraryButton = MakeCompactButton("重扫目录", () => _ = UpdateLocalLibraryAsync(LibraryAction.Rescan));
        _clearLibraryButton = MakeCompactButton("移除目录", () => _ = UpdateLocalLibraryAsync(LibraryAction.Remove));
        var localSearchButton = MakeCompactButton("仅搜本地", () => _ = SearchLocalLibraryAsync());
        _favoritesButton = MakeCompactButton("本地收藏", ShowLocalFavorites);
        _lastLocalTrackButton = MakeCompactButton("播放上次的本地歌曲", () => _ = PlayLastLocalTrackAsync());
        var libraryActions = new WrapPanel
        {
            ItemSpacing = 6,
            LineSpacing = 6,
            Children = { _pickLibraryButton, _rescanLibraryButton, _clearLibraryButton, localSearchButton, _favoritesButton }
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
        _queueSummary = new TextBlock { FontSize = 12, Text = "当前队列为空。" };
        var clearQueueBtn = MakeCompactButton("清空队列", () =>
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
        _radioSearchBox = new TextBox { Watermark = "搜索全球公开 HTTPS 电台（如 jazz / lofi）..." };
        var radioSearchBtn = MakeCompactButton("搜索电台", () => _ = SearchRadioStationsAsync());
        var radioSearchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _radioSearchBox, radioSearchBtn } };
        Grid.SetColumn(_radioSearchBox, 0);
        Grid.SetColumn(radioSearchBtn, 1);

        _customStationNameBox = new TextBox { Watermark = "自定义台名" };
        _customStationUrlBox = new TextBox { Watermark = "https://... 音频流地址" };
        var addStationBtn = MakeCompactButton("添加自定义电台", () => _ = AddCustomStationAsync());
        _radioStatus = new TextBlock { FontSize = 12, Text = "精选 HTTPS 网络电台（点击即播）" };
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
        _podcastUrlBox = new TextBox { Watermark = "输入播客 RSS 订阅链接（https://...）" };
        var addPodcastBtn = MakeCompactButton("订阅", () => _ = AddPodcastFeedAsync());
        var podcastRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _podcastUrlBox, addPodcastBtn } };
        Grid.SetColumn(_podcastUrlBox, 0);
        Grid.SetColumn(addPodcastBtn, 1);

        _podcastStatus = new TextBlock { FontSize = 12, Text = "点选下方播客订阅加载单集列表。" };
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

    public void Refresh()
    {
        if (_host is null)
            return;

        _loadKugouPlaylistsButton.IsVisible = _host.KugouPlaylists.IsLoggedIn;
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

        _searchStatus.Text = $"正在搜索「{query}」...";
        _searchList.Children.Clear();

        var results = await host.SearchOpenCatalogAsync(query);
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _searchVersion || !ReferenceEquals(_host, host))
                return;
            _searchStatus.Text = results.Count == 0 ? "未找到结果，请换个关键词或检查网络。" : $"共找到 {results.Count} 首曲目：";
            RenderOnlineTrackList(host, results);
        });
    }

    private void RefreshLocalLibrary(AndroidRadioHost host)
    {
        var selected = host.LocalLibrary.DocumentFolder is not null;
        _pickLibraryButton.IsEnabled = _rescanLibraryButton.IsEnabled = _clearLibraryButton.IsEnabled = !_libraryBusy;
        _rescanLibraryButton.IsVisible = _clearLibraryButton.IsVisible = selected;
        _lastLocalTrackButton.IsVisible = host.LastLocalTrack is not null;
        if (!_libraryBusy)
            _libraryStatus.Text = _libraryError ?? host.LocalFolderRecoveryError ??
                (selected ? $"本地曲库 · {host.LocalLibrary.TrackCount} 首" : "可以选择手机上的音乐目录。");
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
                _libraryStatus.Text = "请选择音乐目录。";
                if (!await host.PickLocalMusicFolderAsync())
                {
                    _libraryStatus.Text = string.Empty;
                    return;
                }
            }
            else if (action == LibraryAction.Rescan)
            {
                _libraryStatus.Text = "正在更新本地曲库…";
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
            _libraryError = "目录读取权限已失效，请重新选择音乐目录。";
        }
        catch (Exception)
        {
            _libraryError = "无法读取或保存音乐目录，请检查目录是否仍可访问。";
        }
        finally
        {
            _libraryBusy = false;
            RefreshLocalLibrary(host);
        }
    }

    private async Task SearchLocalLibraryAsync(int offset = 0, string? query = null)
    {
        if (_host is not { } host)
            return;
        var version = ++_searchVersion;
        _showingFavorites = false;
        query ??= _searchBox.Text?.Trim() ?? string.Empty;
        var results = await Task.Run(() =>
            host.LocalLibrary.SearchPageAsync(query, offset, LocalPageSize + 1, CancellationToken.None));
        if (version != _searchVersion || !ReferenceEquals(_host, host))
            return;
        var count = Math.Min(results.Count, LocalPageSize);
        _searchStatus.Text = count == 0 ? "本地曲库没有匹配曲目。" : $"本地曲目 · 第 {offset + 1}–{offset + count} 首";
        RenderOnlineTrackList(host, results.Take(count).ToArray());
        AddLocalPageControls(offset, results.Count > LocalPageSize, next => _ = SearchLocalLibraryAsync(next, query));
    }

    private void ShowLocalFavorites() => ShowLocalFavorites(0);

    private void ShowLocalFavorites(int offset)
    {
        if (_host is not { } host)
            return;
        _searchVersion++;
        _showingFavorites = true;
        var tracks = host.GetLocalFavorites();
        _searchStatus.Text = tracks.Count == 0 ? "暂无可用的本地收藏。" : $"本地收藏 · {tracks.Count} 首";
        RenderOnlineTrackList(host, tracks.Skip(offset).Take(LocalPageSize).ToArray());
        AddLocalPageControls(offset, tracks.Count > offset + LocalPageSize, ShowLocalFavorites);
    }

    private void AddLocalPageControls(int offset, bool hasNext, Action<int> goTo)
    {
        if (offset == 0 && !hasNext)
            return;
        var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (offset > 0)
            pages.Children.Add(MakeCompactButton("上一页", () => goTo(offset - LocalPageSize)));
        if (hasNext)
            pages.Children.Add(MakeCompactButton("下一页", () => goTo(offset + LocalPageSize)));
        _searchList.Children.Insert(0, pages);
    }

    private async Task PlayLastLocalTrackAsync()
    {
        if (_host is { LastLocalTrack: { } track } host &&
            await host.PlayOnlineTrackAsync(track) == TrackSelectionResult.Unavailable)
            _searchStatus.Text = "本地歌曲已移除或无法访问，请重扫目录或重新授权。";
    }

    private async Task LoadKugouPlaylistsAsync()
    {
        if (_host is not { } host || !host.KugouPlaylists.IsLoggedIn)
            return;
        var version = ++_searchVersion;
        _showingFavorites = false;

        _searchStatus.Text = "正在同步酷狗云端歌单...";
        try
        {
            var playlists = await host.KugouPlaylists.GetUserPlaylistsAsync();
            Dispatcher.UIThread.Post(() =>
            {
                if (version != _searchVersion || !ReferenceEquals(_host, host))
                    return;
                _searchList.Children.Clear();
                _searchStatus.Text = $"已同步 {playlists.Count} 个酷狗歌单（点选加载曲目）：";
                foreach (var pl in playlists)
                {
                    var captured = pl;
                    var btn = MakeRowCard($"♫ {captured.Name}", $"共 {captured.TrackCount} 首", "打开", async () =>
                    {
                        var playlistVersion = ++_searchVersion;
                        _searchStatus.Text = $"正在加载歌单「{captured.Name}」...";
                        var tracks = await host.KugouPlaylists.GetPlaylistTracksAsync(captured.Id, captured.TrackCount);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (playlistVersion != _searchVersion || !ReferenceEquals(_host, host))
                                return;
                            _searchStatus.Text = $"歌单「{captured.Name}」共 {tracks.Count} 首：";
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
                    _searchStatus.Text = $"酷狗歌单加载失败：{ex.Message}";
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
            var tag = string.IsNullOrWhiteSpace(captured.Source) ? string.Empty : $"[{captured.Source}] ";
            var playBtn = MakeCompactButton("▶ 播放", async () =>
            {
                if (await host.PlayOnlineTrackAsync(captured) == TrackSelectionResult.Unavailable && local)
                    _searchStatus.Text = "本地歌曲已移除或无法访问，请重扫目录或重新授权。";
            });
            playBtn.Background = _palette.BrushAccent;
            playBtn.Foreground = _palette.BrushAccentFg;
            var queueBtn = MakeCompactButton("+ 队列", () => _ = host.EnqueueOnlineTrackAsync(captured));

            var title = new TextBlock { Text = $"{tag}{captured.Title}", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = _palette.BrushTextPrimary, TextWrapping = TextWrapping.Wrap };
            var sub = new TextBlock { Text = string.IsNullOrWhiteSpace(captured.Artist) ? "未知艺术家" : captured.Artist, FontSize = 11, Foreground = _palette.BrushTextMuted };
            var textStack = new StackPanel { Spacing = 2, Children = { title, sub } };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { queueBtn, playBtn } };
            if (local)
            {
                var favorite = new Button { Padding = new Thickness(7, 6), FontSize = 14 };
                void RefreshFavorite()
                {
                    var saved = host.IsLocalFavorite(captured.Id);
                    favorite.Content = saved ? "♥" : "♡";
                    Avalonia.Automation.AutomationProperties.SetName(favorite, saved ? "取消收藏" : "收藏歌曲");
                }
                RefreshFavorite();
                favorite.Click += (_, _) =>
                {
                    host.ToggleLocalFavorite(captured.Id);
                    if (_showingFavorites)
                        ShowLocalFavorites();
                    else
                        RefreshFavorite();
                };
                actions.Children.Insert(0, favorite);
            }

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
        _queueSummary.Text = list.Count == 0 ? "当前播放队列为空。" : $"播放队列共 {list.Count} 首（点击切换）";
        for (var i = 0; i < list.Count; i++)
        {
            var idx = i;
            var track = list[i];
            var isCurrent = currentIndex == idx && (ReferenceEquals(current, track) ||
                (current?.SourceId is { } currentId && currentId == track.SourceId));
            var card = MakeRowCard(
                (isCurrent ? "♪ " : $"{idx + 1}. ") + track.Title,
                track.DisplayArtist,
                isCurrent && host.Audio.IsPlaying ? "在播" : isCurrent && host.CanResumePlaybackSession ? "续播" : "播放",
                async () =>
                {
                    if (isCurrent && host.CanResumePlaybackSession)
                        await host.PlayAsync();
                    else
                        host.Audio.StartPlaybackContext(list, idx);
                });
            _queueList.Children.Add(card);
        }
    }

    private async Task LoadDefaultRadioStationsAsync()
    {
        if (_host is not { } host)
            return;

        var custom = await host.CustomRadio.LoadStationsAsync();
        Dispatcher.UIThread.Post(() =>
        {
            _radioList.Children.Clear();
            foreach (var st in custom)
            {
                var captured = st;
                _radioList.Children.Add(MakeRowCard($"★ {captured.Name}", captured.StreamUrl, "调台", () =>
                {
                    host.PlayRadioStation(captured, userConfigured: true);
                    return Task.CompletedTask;
                }));
            }
            foreach (var preset in AndroidRadioHost.VerifiedHttpsStations)
            {
                var captured = preset;
                _radioList.Children.Add(MakeRowCard(captured.Name, $"{captured.Genre} · HTTPS Live", "调台", () =>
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

        _radioStatus.Text = $"正在搜索 HTTPS 电台「{keyword}」...";
        var stations = await host.RadioBrowser.SearchStationsAsync(keyword, CancellationToken.None);
        var httpsOnly = stations
            .Where(s => s.StreamUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Take(15)
            .ToList();

        Dispatcher.UIThread.Post(() =>
        {
            _radioList.Children.Clear();
            _radioStatus.Text = httpsOnly.Count == 0
                ? "未找到 HTTPS 电台，可尝试下方精选电台。"
                : $"找到 {httpsOnly.Count} 个 HTTPS 电台：";
            foreach (var st in httpsOnly)
            {
                var captured = st;
                _radioList.Children.Add(MakeRowCard(captured.Name, $"{captured.Country} · {captured.Codec} {captured.Bitrate}k", "调台", () =>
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
            _radioStatus.Text = "Android 端仅允许添加 HTTPS 音频流地址。";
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
        _radioStatus.Text = "已保存自定义 HTTPS 电台。";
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
                    "加载单集",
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
            _podcastStatus.Text = "请输入有效的 HTTPS 播客 RSS 地址。";
            return;
        }

        _podcastStatus.Text = "正在解析 RSS 订阅源...";
        var parsed = await host.PodcastRss.FetchFeedAsync(rssUrl, forceRefresh: true);
        if (!parsed.IsSuccess || parsed.Feed == null)
        {
            Dispatcher.UIThread.Post(() => _podcastStatus.Text = $"解析失败：{parsed.ErrorMessage ?? "RSS 格式无效"}");
            return;
        }

        await host.Podcasts.AddOrUpdateFeedAsync(parsed.Feed);
        Dispatcher.UIThread.Post(() =>
        {
            _podcastUrlBox.Text = string.Empty;
            _podcastStatus.Text = $"已订阅「{parsed.Feed.Title}」（{parsed.Episodes.Count} 期单集）";
            RenderPodcastEpisodes(host, parsed.Episodes);
        });
        await LoadPodcastFeedsAsync();
    }

    private async Task LoadPodcastEpisodesAsync(PodcastFeed feed)
    {
        if (_host is not { } host)
            return;

        Dispatcher.UIThread.Post(() => _podcastStatus.Text = $"正在拉取「{feed.Title}」单集...");
        var result = await host.PodcastRss.FetchFeedAsync(feed.RssUrl);
        if (!result.IsSuccess)
        {
            Dispatcher.UIThread.Post(() => _podcastStatus.Text = $"拉取失败：{result.ErrorMessage ?? "网络超时"}");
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
            _podcastStatus.Text = $"「{feed.Title}」共 {result.Episodes.Count} 期：";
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
            _podcastEpisodesPanel.Children.Add(MakeRowCard(captured.Title, meta, "▶ 收听", () =>
            {
                host.PlayPodcastEpisode(captured);
                return Task.CompletedTask;
            }));
        }
    }

    private Border MakeRowCard(string titleText, string subtitleText, string actionLabel, Func<Task> onAction)
    {
        var title = new TextBlock { Text = titleText, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = _palette.BrushTextPrimary, TextWrapping = TextWrapping.Wrap };
        var sub = new TextBlock { Text = subtitleText, FontSize = 11, Foreground = _palette.BrushTextMuted, TextWrapping = TextWrapping.Wrap };
        var btn = MakeCompactButton(actionLabel, () => _ = onAction());
        btn.Background = _palette.BrushElevated;
        btn.Foreground = _palette.BrushTextPrimary;
        btn.BorderBrush = _palette.BrushBorder;
        btn.BorderThickness = new Thickness(1);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { new StackPanel { Spacing = 2, Children = { title, sub } }, btn }
        };
        Grid.SetColumn((Control)grid.Children[0], 0);
        Grid.SetColumn(btn, 1);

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
