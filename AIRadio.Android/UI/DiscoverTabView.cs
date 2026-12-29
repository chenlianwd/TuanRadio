using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;
using PluginManagementPanel = AIRadio.Desktop.Views.PluginManagementPanel;

namespace AIRadio.Android.UI;

/// <summary>
/// 发现页签：三段式内容浏览（音乐 / 电台 / 播客）。
/// 播放队列已收归电台播放页抽屉；单曲整行点击即播、更多操作收进底部抽屉。
/// </summary>
public sealed partial class DiscoverTabView : UserControl
{
    private readonly Button[] _subTabButtons = new Button[3];
    private readonly Border _subTabBar;
    private readonly Control[] _subTabPanels = new Control[3];

    // 1. 音乐子页（搜歌 + 我的歌单/本地/收藏）
    private readonly TextBox _searchBox;
    private readonly StackPanel _sourceFilterRow;
    private readonly StackPanel _quickShortcutsRow;
    private readonly ContentControl _platforms = new() { IsVisible = false };
    private readonly Button _platformButton;
    private PluginManagementPanel? _management;
    private PluginManagementPanel.PermissionDraft[]? _platformDrafts;
    private readonly HashSet<(string Package, long Version)> _announced = new();
    private readonly Button _favoritesShortcutBtn;
    private readonly Button _recentShortcutBtn;
    private readonly Button _dailyShortcutBtn;
    private readonly Button _localShortcutBtn;
    private readonly Border _searchAlertBanner;
    private readonly TextBlock _searchAlertText;
    private readonly Grid _listHeaderBar;
    private readonly TextBlock _searchStatus;
    private readonly StackPanel _listHeaderActions;
    private readonly StackPanel _searchList;

    // 3. 播客子页（一级：我的订阅；二级：单集列表；添加 RSS 与 OPML 收进底部抽屉）
    private readonly Grid _podcastFeedsView;
    private readonly TextBlock _podcastFeedsTitle;
    private readonly Button _podcastAddBtn;
    private readonly TextBlock _podcastStatus;
    private readonly StackPanel _podcastFeedsPanel;

    private readonly Grid _podcastEpisodesView;
    private readonly Button _podcastBackBtn;
    private readonly TextBlock _podcastEpisodesTitle;
    private readonly Button _podcastUnsubscribeBtn;
    private readonly TextBlock _podcastEpisodeStatus;
    private readonly StackPanel _podcastEpisodesPanel;

    private readonly HashSet<string> _digestingEpisodes = new(StringComparer.OrdinalIgnoreCase);
    private PodcastFeed? _activePodcastFeed;
    private AndroidRadioHost? _host;
    private MobileOverlayHost? _overlay;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");
    private readonly UiLabels _labels = new();
    private readonly List<Button> _staticSecondaryButtons = [];
    private readonly Button _searchPrimaryButton;

    private enum MusicViewMode { Search, LocalLibrary, Favorites, Recent, Daily }

    private int _activeSubTab;
    private MusicViewMode _musicViewMode = MusicViewMode.Search;
    private bool _libraryBusy;
    private string? _libraryError;
    private int _searchVersion;
    private CancellationTokenSource? _catalogRequest;

    private void CancelCatalogRequest()
    {
        var previous = _catalogRequest;
        _catalogRequest = null;
        previous?.Cancel();
    }
    private bool _canRetrySearch;
    private LegacyTrackMatch? _match;
    private string SearchActionText => _canRetrySearch ? AppLanguage.T("重试", "Retry") : AppLanguage.T("搜索", "Search");

    private void SetSearchRetry(bool enabled)
    {
        _canRetrySearch = enabled;
        _searchPrimaryButton.Content = SearchActionText;
    }
    private int _musicSourcesVersion;
    private string? _selectedSearchProviderId;
    private string? _sourceFilterSignature;
    private string? _lastSearchQuery;
    private long _lastSearchTicks;
    private const int LocalPageSize = 20;
    private const int MaxOnlineSearchRenderCount = 30;
    private const int PlaylistRenderChunkSize = 40;

    internal event Action? BackStateChanged;
    internal bool CanHandleBack =>
        (_activeSubTab == 0 && _platforms.IsVisible) ||
        (_activeSubTab == 2 && _activePodcastFeed is not null);

    public DiscoverTabView()
    {
        var subTabGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 4
        };
        for (var i = 0; i < 3; i++)
        {
            var idx = i;
            var btn = new Button
            {
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(8, 8),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold
            };
            btn.Click += (_, _) => SwitchSubTab(idx);
            _subTabButtons[i] = btn;
            Grid.SetColumn(btn, i);
            subTabGrid.Children.Add(btn);
        }
        _subTabBar = new Border
        {
            CornerRadius = new CornerRadius(22),
            Padding = new Thickness(5),
            BorderThickness = new Thickness(1),
            Child = subTabGrid
        };

        // —— 1. 音乐面板 ——
        _searchBox = new TextBox { CornerRadius = new CornerRadius(16) };
        _labels.Register(() => _searchBox.Watermark =
            AppLanguage.T("搜索歌曲、歌手或专辑…", "Search songs, artists, or albums…"));
        var clearSearchBtn = new Button
        {
            Content = "×",
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(999),
            FontSize = 14,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            Focusable = false,
            IsVisible = false
        };
        clearSearchBtn.Click += (_, _) => _searchBox.Text = string.Empty;
        _searchBox.TextChanged += (_, _) => clearSearchBtn.IsVisible = !string.IsNullOrEmpty(_searchBox.Text);
        // 放进输入框自带的右侧槽位：文字区会给它让位，不会压到 × 底下
        _searchBox.InnerRightContent = clearSearchBtn;
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = DoSearchAsync();
            }
        };
        var searchBtn = MakeLocalizedButton(() => SearchActionText, () => _ = DoSearchAsync(force: _canRetrySearch), registerSecondary: false);
        _searchPrimaryButton = searchBtn;
        _searchBox.TextChanged += (_, _) =>
        {
            if (_musicViewMode != MusicViewMode.Search || _lastSearchQuery == null ||
                _lastSearchQuery == $"{_selectedSearchProviderId ?? "*"}|{_searchBox.Text?.Trim()}") return;
            _lastSearchQuery = null;
            _match = null;
            ShowSearchPrompt();
        };
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _searchBox, searchBtn } };
        Grid.SetColumn(_searchBox, 0);
        Grid.SetColumn(searchBtn, 1);

        _sourceFilterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var sourceFilterScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _sourceFilterRow
        };

        _favoritesShortcutBtn = MakeLocalizedButton(() => AppLanguage.T("♥ 我的收藏", "♥ Favorites"), () => _ = ShowFavoritesAsync());
        _recentShortcutBtn = MakeLocalizedButton(() => AppLanguage.T("最近播放", "Recent"), () => _ = ShowRecentAsync());
        _dailyShortcutBtn = MakeLocalizedButton(() => AppLanguage.T("每日与同步", "Daily & sync"), ShowDaily);
        _platformButton = MakeLocalizedButton(PlatformButtonText, () =>
        {
            if (_platforms.IsVisible) ClosePlatforms();
            else OpenPlatforms();
        });
        _localShortcutBtn = MakeLocalizedButton(() => AppLanguage.T("📁 本地音乐", "📁 Local music"), () => _ = OpenLocalLibraryViewAsync());
        _quickShortcutsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _favoritesShortcutBtn, _recentShortcutBtn, _dailyShortcutBtn, _localShortcutBtn }
        };
        var shortcutsScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _quickShortcutsRow
        };

        _searchAlertText = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap };
        _searchAlertBanner = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9),
            Child = _searchAlertText
        };

        _searchStatus = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        _listHeaderActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        _listHeaderBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { _searchStatus, _listHeaderActions }
        };
        Grid.SetColumn(_searchStatus, 0);
        Grid.SetColumn(_listHeaderActions, 1);

        _searchList = new StackPanel { Spacing = 8 };
        _subTabPanels[0] = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Children = { searchRow, sourceFilterScroller, shortcutsScroller, _platformButton, _platforms, _searchAlertBanner, _listHeaderBar, _searchList }
            }
        };

        // —— 2. 电台面板（见 DiscoverTabView.Radio.cs） ——
        _subTabPanels[1] = BuildRadioPanel();

        // —— 3. 播客面板（一级订阅列表 + 二级单集页） ——
        _podcastFeedsTitle = new TextBlock { FontSize = 14, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
        _labels.Register(() => _podcastFeedsTitle.Text = AppLanguage.T("我的订阅", "Subscriptions"));
        _podcastAddBtn = MakeLocalizedButton(() => AppLanguage.T("＋ 添加", "＋ Add"), OpenAddPodcastSheet);
        var podcastHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { _podcastFeedsTitle, _podcastAddBtn }
        };
        Grid.SetColumn(_podcastFeedsTitle, 0);
        Grid.SetColumn(_podcastAddBtn, 1);

        _podcastStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _podcastFeedsPanel = new StackPanel { Spacing = 8 };
        _podcastFeedsView = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 8,
            Children =
            {
                podcastHeader,
                new ScrollViewer
                {
                    Content = new StackPanel { Spacing = 8, Children = { _podcastStatus, _podcastFeedsPanel } }
                }
            }
        };
        Grid.SetRow((Control)_podcastFeedsView.Children[1], 1);

        _podcastBackBtn = MakeLocalizedButton(() => AppLanguage.T("← 订阅", "← Back"), ClosePodcastEpisodes);
        _podcastEpisodesTitle = new TextBlock
        {
            FontSize = 14.5,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        _podcastUnsubscribeBtn = MakeLocalizedButton(() => AppLanguage.T("退订", "Unsubscribe"), PromptUnsubscribeActivePodcast);
        var episodeHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8,
            Children = { _podcastBackBtn, _podcastEpisodesTitle, _podcastUnsubscribeBtn }
        };
        Grid.SetColumn(_podcastBackBtn, 0);
        Grid.SetColumn(_podcastEpisodesTitle, 1);
        Grid.SetColumn(_podcastUnsubscribeBtn, 2);

        _podcastEpisodeStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _podcastEpisodesPanel = new StackPanel { Spacing = 8 };
        _podcastEpisodesView = new Grid
        {
            IsVisible = false,
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 8,
            Children =
            {
                episodeHeader,
                new ScrollViewer
                {
                    Content = new StackPanel { Spacing = 8, Children = { _podcastEpisodeStatus, _podcastEpisodesPanel } }
                }
            }
        };
        Grid.SetRow((Control)_podcastEpisodesView.Children[1], 1);

        _subTabPanels[2] = new Grid { Children = { _podcastFeedsView, _podcastEpisodesView } };

        var panelHost = new Grid();
        foreach (var p in _subTabPanels)
            panelHost.Children.Add(p);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 10,
            Margin = new Thickness(14, 10, 14, 12),
            Children = { _subTabBar, panelHost }
        };
        Grid.SetRow(_subTabBar, 0);
        Grid.SetRow(panelHost, 1);

        Content = root;
        ApplyLanguage();
        SwitchSubTab(0);
    }

    internal void SetOverlay(MobileOverlayHost overlay) => _overlay = overlay;

    internal bool TryHandleBack()
    {
        if (_activeSubTab == 0 && _platforms.IsVisible) { ClosePlatforms(); return true; }
        if (_activeSubTab == 2 && _activePodcastFeed is not null)
        {
            ClosePodcastEpisodes();
            return true;
        }
        return false;
    }

    public void Attach(AndroidRadioHost host)
    {
        if (_host?.MusicBroker.PluginManager is { } old) old.Changed -= PlatformsChanged;
        _host = host;
        _platformButton.IsVisible = host.MusicBroker.PluginManager != null;
        if (host.MusicBroker.PluginManager is { } manager)
        {
            manager.Changed += PlatformsChanged;
            if (_platformDrafts != null) OpenPlatforms();
            PlatformsChanged();
        }
        _platformDrafts = null;
        Refresh();
    }

    private string PlatformButtonText()
    {
        var items = _host?.MusicBroker.PluginManager?.Snapshot.Listings;
        if (items?.Any(e => e.Status is PluginStatus.Pairing or PluginStatus.NeedsConsent) == true)
            return AppLanguage.T("＋ 添加音乐平台 / 我的歌单 · 待确认", "＋ Add platform / My playlists · Review");
        if (items?.Any(e => e.CanRetryOnResume) == true)
            return AppLanguage.T("＋ 添加音乐平台 / 我的歌单 · 连接失败", "＋ Add platform / My playlists · Retry");
        return AppLanguage.T("＋ 添加音乐平台 / 我的歌单", "＋ Add platform / My playlists");
    }

    private void PlatformsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_host?.MusicBroker.PluginManager is not { } manager) return;
        _platformButton.Content = PlatformButtonText();
        int count = 0;
        foreach (var entry in manager.Snapshot.Listings)
            if (entry.Status is PluginStatus.Pairing or PluginStatus.NeedsConsent &&
                _announced.Add((entry.Plugin.Package, entry.Plugin.Version))) count++;
        if (count > 0 && !_platforms.IsVisible)
            _overlay?.ShowToast(AppLanguage.T("发现待连接的音乐平台，请在「发现 → 音乐」查看。",
                "Music platforms need confirmation. See Discover → Music."));
    });

    private void OpenPlatforms()
    {
        if (_host is not { } host || host.MusicBroker.PluginManager is not { } manager) return;
        _management = new PluginManagementPanel(manager, host.TryOpenPluginAppInfo, expanded: true,
            prepareCompanion: host.PrepareCompanion, drafts: _platformDrafts);
        var content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                _management,
                new AIRadio.Desktop.Views.MusicPluginPanel(host.MusicBroker, host.Audio)
            }
        };
        content.Loaded += (_, _) =>
        {
            if (_platforms.Content == content && _activeSubTab == 0 && _subTabPanels[0] is ScrollViewer scroll)
                scroll.Offset = new Vector(0, _platforms.Bounds.Y);
        };
        _platforms.Content = content;
        _platforms.IsVisible = true;
        BackStateChanged?.Invoke();
    }

    private void ClosePlatforms()
    {
        _platforms.IsVisible = false;
        _platforms.Content = null;
        _management = null;
        BackStateChanged?.Invoke();
    }

    public void Detach()
    {
        if (_host?.MusicBroker.PluginManager is { } manager) manager.Changed -= PlatformsChanged;
        // OnStop detaches the host when opening a companion. Attach may detach again.
        if (_management != null) _platformDrafts = _management.CaptureDrafts();
        ClosePlatforms();
        _host = null;
        _searchVersion++;
        _musicSourcesVersion = -1;
        _lastSearchQuery = null;
        CancelCatalogRequest();
        CancelRadioRequest();
        _radioLoadedCategory = null;
        _radioShowingSearch = false;
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _searchStatus.Foreground = palette.BrushTextMuted;
        _radioStatus.Foreground = palette.BrushTextMuted;
        _podcastFeedsTitle.Foreground = palette.BrushTextPrimary;
        _podcastStatus.Foreground = palette.BrushTextMuted;
        _podcastEpisodesTitle.Foreground = palette.BrushTextPrimary;
        _podcastEpisodeStatus.Foreground = palette.BrushTextMuted;
        _searchAlertBanner.Background = palette.BrushWarningTint;
        _searchAlertBanner.BorderBrush = palette.BrushAccent;
        _searchAlertText.Foreground = palette.BrushTextPrimary;
        _searchPrimaryButton.Background = palette.BrushAccentGlass;
        _searchPrimaryButton.Foreground = palette.BrushAccentFg;
        _searchPrimaryButton.BorderThickness = new Thickness(0);
        foreach (var btn in _staticSecondaryButtons)
            StyleAsSecondary(btn);
        _sourceFilterSignature = null;
        RebuildRadioCategories();
        UpdateSubTabStyles();
        UpdateShortcutStyles();
        Refresh();
    }

    internal void ApplyLanguage()
    {
        _labels.Apply();
        var subTabLabels = new[]
        {
            AppLanguage.T("音乐", "Music"),
            AppLanguage.T("电台", "Radio"),
            AppLanguage.T("播客", "Podcasts")
        };
        for (var i = 0; i < _subTabButtons.Length; i++)
            _subTabButtons[i].Content = subTabLabels[i];
        if (_searchList.Children.Count == 0 && _musicViewMode == MusicViewMode.Search)
            _searchStatus.Text = AppLanguage.T("输入歌名或歌手开始搜索", "Search by song or artist");
        ApplyRadioLanguage();
        if (_musicViewMode == MusicViewMode.Recent) _ = ShowRecentAsync();
        if (_musicViewMode == MusicViewMode.Daily)
            foreach (var panel in _searchList.Children.OfType<AIRadio.Desktop.Views.ListeningPanel>())
                panel.ApplyLanguage();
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
            _sourceFilterSignature = null;
            _searchVersion++;
            CancelCatalogRequest();
            _searchList.Children.Clear();
            _listHeaderActions.Children.Clear();
            _searchAlertBanner.IsVisible = false;
            _musicViewMode = MusicViewMode.Search;
            SetSearchRetry(false);
            _match = null;
            _lastSearchQuery = null;
            _searchStatus.Text = AppLanguage.T("输入歌名或歌手开始搜索", "Search by song or artist");
            BackStateChanged?.Invoke();
        }

        RebuildSourceFilterChips(_host);

        UpdateShortcutStyles();
        if (_activeSubTab == 1) _ = EnsureRadioListAsync();
        if (_activeSubTab == 2 && _podcastFeedsPanel.Children.Count == 0)
            _ = LoadPodcastFeedsAsync();
    }

    internal void BrowseStations() => SwitchSubTab(1);

    internal void Rematch(LegacyTrackMatch match)
    {
        SwitchSubTab(0);
        _lastSearchQuery = null;
        _searchBox.Text = match.Query;
        _match = match;
        _ = DoSearchAsync(force: true);
    }

    internal void BrowseMusic(bool local)
    {
        SwitchSubTab(0);
        if (local)
            _ = OpenLocalLibraryViewAsync();
        else
        {
            if (_musicViewMode != MusicViewMode.Search)
                ShowSearchPrompt();
            _searchBox.Focus();
        }
    }

    private void ShowSearchPrompt()
    {
        _searchVersion++;
        SetMusicViewMode(MusicViewMode.Search);
        _searchAlertBanner.IsVisible = false;
        _listHeaderActions.Children.Clear();
        _searchList.Children.Clear();
        var providerId = _selectedSearchProviderId;
        _searchStatus.Text = AppLanguage.T(
            $"在「{(providerId is null ? "全部音源" : SourceName(providerId))}」中搜索歌曲",
            $"Search in {(providerId is null ? "all sources" : SourceName(providerId))}");
    }

    private void SwitchSubTab(int index)
    {
        _activeSubTab = index;
        for (var i = 0; i < _subTabPanels.Length; i++)
            _subTabPanels[i].IsVisible = i == index;
        UpdateSubTabStyles();

        if (index == 1) _ = EnsureRadioListAsync();
        else if (index == 2 && _podcastFeedsPanel.Children.Count == 0) _ = LoadPodcastFeedsAsync();
        BackStateChanged?.Invoke();
    }

    private void UpdateSubTabStyles()
    {
        _subTabBar.Background = _palette.BrushGlassDock;
        _subTabBar.BorderBrush = _palette.BrushGlassBorder;
        _subTabBar.BoxShadow = _palette.GlassShadow;
        for (var i = 0; i < _subTabButtons.Length; i++)
        {
            var active = i == _activeSubTab;
            _subTabButtons[i].Background = active ? _palette.BrushAccentGlass : Brushes.Transparent;
            _subTabButtons[i].Foreground = active ? _palette.BrushAccentFg : _palette.BrushTextSecondary;
            _subTabButtons[i].BorderThickness = new Thickness(0);
        }
    }

    private void UpdateShortcutStyles()
    {
        StyleShortcut(_favoritesShortcutBtn, _musicViewMode == MusicViewMode.Favorites);
        StyleShortcut(_recentShortcutBtn, _musicViewMode == MusicViewMode.Recent);
        StyleShortcut(_dailyShortcutBtn, _musicViewMode == MusicViewMode.Daily);
        StyleShortcut(_localShortcutBtn, _musicViewMode == MusicViewMode.LocalLibrary);
    }

    private void StyleShortcut(Button btn, bool active)
    {
        btn.Background = active ? _palette.BrushAccentGlass : _palette.BrushGlassChip;
        btn.Foreground = active ? _palette.BrushAccentFg : _palette.BrushTextPrimary;
        btn.BorderBrush = active ? _palette.BrushAccent : _palette.BrushGlassBorder;
        btn.BorderThickness = new Thickness(1);
    }

    private void SetMusicViewMode(MusicViewMode mode)
    {
        CancelCatalogRequest();
        _musicViewMode = mode;
        if (mode != MusicViewMode.Search) _match = null;
        SetSearchRetry(false);
        UpdateShortcutStyles();
        BackStateChanged?.Invoke();
    }

    private string SourceName(string id) =>
        _host?.MusicBroker.Plugins.FirstOrDefault(p =>
            string.Equals(p.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase))?.Descriptor.DisplayName
        ?? AppLanguage.MusicSourceName(id);

    private void RebuildSourceFilterChips(AndroidRadioHost host)
    {
        var enabled = host.GetMusicSources()
            .Where(item => item.Enabled && host.IsMusicSourceAvailable(item.Descriptor.Id))
            .Select(item => item.Descriptor.Id)
            .ToList();
        if (_selectedSearchProviderId is not null &&
            !enabled.Contains(_selectedSearchProviderId, StringComparer.OrdinalIgnoreCase))
            _selectedSearchProviderId = null;

        var sig = $"{AppLanguage.Current}|{_palette.Key}|{_palette.IsDark}|{_selectedSearchProviderId}|{string.Join(",", enabled)}";
        if (sig == _sourceFilterSignature)
            return;
        _sourceFilterSignature = sig;

        _sourceFilterRow.Children.Clear();
        void AddChip(string label, string? providerId)
        {
            var active = string.Equals(_selectedSearchProviderId, providerId, StringComparison.OrdinalIgnoreCase);
            var chip = new Button
            {
                Content = label,
                FontSize = 11.5,
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(12, 5),
                Background = active ? _palette.BrushAccentGlass : _palette.BrushGlassChip,
                Foreground = active ? _palette.BrushAccentFg : _palette.BrushTextSecondary,
                BorderBrush = active ? _palette.BrushAccent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            chip.Click += (_, _) =>
            {
                _selectedSearchProviderId = providerId;
                _sourceFilterSignature = null;
                RebuildSourceFilterChips(host);
                if (!string.IsNullOrWhiteSpace(_searchBox.Text))
                    _ = DoSearchAsync(force: true);
                else if (string.Equals(providerId, "local", StringComparison.OrdinalIgnoreCase))
                    _ = OpenLocalLibraryViewAsync();
                else
                    ShowSearchPrompt();
            };
            _sourceFilterRow.Children.Add(chip);
        }

        AddChip(AppLanguage.T("全部音源", "All"), null);
        foreach (var id in enabled)
            AddChip(SourceName(id), id);
    }

    private async Task DoSearchAsync(bool force = false)
    {
        if (_host is not { } host)
            return;
        var query = _searchBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query))
            return;

        var now = Environment.TickCount64;
        var dedupeKey = $"{_selectedSearchProviderId ?? "*"}|{query}";
        if (!force && string.Equals(_lastSearchQuery, dedupeKey, StringComparison.Ordinal) && now - _lastSearchTicks < 450)
            return;
        _lastSearchQuery = dedupeKey;
        _lastSearchTicks = now;

        var version = ++_searchVersion;
        SetMusicViewMode(MusicViewMode.Search);
        _searchAlertBanner.IsVisible = false;
        _listHeaderActions.Children.Clear();

        var scopeLabel = string.IsNullOrWhiteSpace(_selectedSearchProviderId)
            ? AppLanguage.T("全部音源", "all sources")
            : SourceName(_selectedSearchProviderId);
        _searchStatus.Text = AppLanguage.T($"正在搜索「{query}」…", $"Searching “{query}”…");
        _searchList.Children.Clear();

        var match = _match?.Query == query ? _match : null;
        using var request = _catalogRequest = new CancellationTokenSource();
        SearchOutcome outcome;
        try
        {
            outcome = await host.SearchOpenCatalogAsync(query, _selectedSearchProviderId, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        finally
        {
            if (ReferenceEquals(request, _catalogRequest)) _catalogRequest = null;
        }
        if (request.IsCancellationRequested || version != _searchVersion) return;
        var results = match?.Rank(outcome.Tracks).ToList() ?? outcome.Tracks;
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _searchVersion || !ReferenceEquals(_host, host))
                return;
            SetSearchRetry(outcome.CanRetry);
            if (outcome.PrimaryIssue is { } issue)
            {
                _searchAlertText.Text = SourceStatusText.Format(issue, hasCaptchaEntry: false);
                _searchAlertBanner.IsVisible = true;
            }
            _searchStatus.Text = outcome.IsIncomplete
                ? outcome.Report.Count == 0
                    ? AppLanguage.T("没有可用音源，请到设置检查音源或导入本地音乐。", "No sources available. Check sources in Settings or import local music.")
                    : AppLanguage.T("搜索未完成，请检查音源。", "Search incomplete. Check your sources.")
                : results.Count == 0
                ? AppLanguage.T("没有找到相关歌曲，换个关键词或音源试试。", "No matches found. Try another keyword or source.")
                : results.Count > MaxOnlineSearchRenderCount
                    ? AppLanguage.T($"展示前 {MaxOnlineSearchRenderCount} / 共 {results.Count} 首曲目 · {scopeLabel}", $"Showing {MaxOnlineSearchRenderCount} of {results.Count} results · {scopeLabel}")
                    : AppLanguage.T($"找到 {results.Count} 首曲目 · {scopeLabel}", $"{results.Count} results · {scopeLabel}");
            if (match != null && results.Count > 0)
                _searchStatus.Text += AppLanguage.T(" · 核对版本后点 ♡ 收藏，或点 ⋯ 加入队列。原记录保留。",
                    " · Check the version, then tap ♡ to save or ⋯ to queue. Original kept.");
            RenderOnlineTrackList(host, results, playAsListContext: false, contextName: null);
        });
    }

    private async Task OpenLocalLibraryViewAsync()
    {
        if (_host is not { } host)
            return;
        SetMusicViewMode(MusicViewMode.LocalLibrary);
        _searchAlertBanner.IsVisible = false;

        if (!host.LocalMusicEnabled)
        {
            _searchVersion++;
            _listHeaderActions.Children.Clear();
            _searchList.Children.Clear();
            _searchStatus.Text = AppLanguage.T("本地音乐未开启，可在「设置 → 音源」中打开。", "Local music is off. Enable it in Settings → Sources.");
            return;
        }

        if (host.LocalLibrary.DocumentFolder is null)
        {
            _searchVersion++;
            _listHeaderActions.Children.Clear();
            _searchList.Children.Clear();
            _searchStatus.Text = AppLanguage.T("尚未选择本地音乐目录", "No local music folder selected");
            var pickBtn = MakeCompactButton(AppLanguage.T("选择音乐目录", "Choose folder"), () => _ = UpdateLocalLibraryAsync(LibraryAction.Pick));
            pickBtn.Background = _palette.BrushAccentGlass;
            pickBtn.Foreground = _palette.BrushAccentFg;
            pickBtn.BorderThickness = new Thickness(0);
            _searchList.Children.Add(pickBtn);
            return;
        }

        await SearchLocalLibraryAsync(offset: 0, query: string.Empty);
    }

    private void OpenLocalLibraryManageSheet()
    {
        if (_host is not { } host || _overlay is null)
            return;

        var selected = host.LocalLibrary.DocumentFolder is not null;
        var subtitle = _libraryError ?? host.LocalFolderRecoveryError ?? (selected
            ? AppLanguage.T($"已索引 {host.LocalLibrary.TrackCount} 首本地歌曲", $"{host.LocalLibrary.TrackCount} local tracks indexed")
            : AppLanguage.T("选择一个手机文件夹作为本地曲库", "Choose a folder on your device for local music"));

        var actions = new List<SheetAction>
        {
            new(AppLanguage.T(selected ? "更换音乐目录" : "选择音乐目录", selected ? "Change music folder" : "Choose music folder"),
                () => _ = UpdateLocalLibraryAsync(LibraryAction.Pick), IsPrimary: !selected)
        };
        if (selected)
        {
            actions.Add(new(AppLanguage.T("重新扫描目录", "Rescan folder"), () => _ = UpdateLocalLibraryAsync(LibraryAction.Rescan)));
            actions.Add(new(AppLanguage.T("移除本地目录", "Remove folder"), () =>
            {
                _overlay.ShowConfirm(
                    AppLanguage.T("移除本地目录", "Remove local folder"),
                    AppLanguage.T("仅移除软件内的目录索引，不会删除手机里的音频文件。", "Only removes the index in the app. Your audio files won't be deleted."),
                    AppLanguage.T("移除", "Remove"),
                    () => _ = UpdateLocalLibraryAsync(LibraryAction.Remove));
            }, IsDestructive: true));
        }

        _overlay.ShowActions(AppLanguage.T("本地曲库管理", "Local library"), subtitle, actions);
    }

    private enum LibraryAction { Pick, Rescan, Remove }

    private async Task UpdateLocalLibraryAsync(LibraryAction action)
    {
        if (_host is not { } host || _libraryBusy)
            return;
        var version = _searchVersion;
        _libraryError = null;
        _libraryBusy = true;
        try
        {
            if (action == LibraryAction.Pick)
            {
                if (!await host.PickLocalMusicFolderAsync())
                    return;
                _overlay?.ShowToast(AppLanguage.T($"已载入 {host.LocalLibrary.TrackCount} 首本地歌曲", $"Loaded {host.LocalLibrary.TrackCount} local tracks"));
            }
            else if (action == LibraryAction.Rescan)
            {
                _overlay?.ShowToast(AppLanguage.T("正在扫描本地音乐…", "Scanning local music…"));
                await host.RescanLocalMusicFolderAsync();
                _overlay?.ShowToast(AppLanguage.T($"扫描完成 · {host.LocalLibrary.TrackCount} 首", $"Scan complete · {host.LocalLibrary.TrackCount} tracks"));
            }
            else
            {
                await host.RemoveLocalMusicFolderAsync();
                _overlay?.ShowToast(AppLanguage.T("已移除本地目录", "Local folder removed"));
            }

            if (version == _searchVersion && _musicViewMode == MusicViewMode.LocalLibrary)
                await OpenLocalLibraryViewAsync();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or Java.Lang.SecurityException)
        {
            _libraryError = AppLanguage.T("目录权限已失效，请重新选择音乐目录。", "Folder access expired. Choose the folder again.");
            _overlay?.ShowToast(_libraryError);
        }
        catch (Exception)
        {
            _libraryError = AppLanguage.T("读取音乐目录失败，请确认目录可访问。", "Couldn't read the music folder.");
            _overlay?.ShowToast(_libraryError);
        }
        finally
        {
            _libraryBusy = false;
        }
    }

    private async Task SearchLocalLibraryAsync(int offset = 0, string? query = null)
    {
        if (_host is not { LocalMusicEnabled: true } host)
            return;
        var version = ++_searchVersion;
        SetMusicViewMode(MusicViewMode.LocalLibrary);
        query ??= _searchBox.Text?.Trim() ?? string.Empty;
        var results = await Task.Run(() =>
            host.LocalLibrary.SearchPageAsync(query, offset, LocalPageSize + 1, CancellationToken.None));
        if (version != _searchVersion || !ReferenceEquals(_host, host))
            return;

        _listHeaderActions.Children.Clear();
        var manageBtn = MakeCompactButton(AppLanguage.T("管理目录", "Folder"), OpenLocalLibraryManageSheet);
        StyleAsSecondary(manageBtn);
        _listHeaderActions.Children.Add(manageBtn);

        var count = Math.Min(results.Count, LocalPageSize);
        var pageItems = results.Take(count).ToArray();
        _searchStatus.Text = count == 0
            ? AppLanguage.T("本地曲库没有匹配曲目", "No matching local tracks")
            : AppLanguage.T($"本地音乐 · 共 {host.LocalLibrary.TrackCount} 首（第 {offset + 1}–{offset + count} 首）",
                $"Local music · {host.LocalLibrary.TrackCount} total ({offset + 1}–{offset + count})");
        RenderOnlineTrackList(host, pageItems, playAsListContext: true, contextName: AppLanguage.T("本地音乐", "Local music"));
        AddPageControls(offset, results.Count > LocalPageSize, next => _ = SearchLocalLibraryAsync(next, query));
    }

    private void ShowDaily()
    {
        if (_host is not { } host) return;
        ++_searchVersion;
        SetMusicViewMode(MusicViewMode.Daily);
        _searchAlertBanner.IsVisible = false;
        _listHeaderActions.Children.Clear();
        _searchList.Children.Clear();
        _searchStatus.Text = "";
        _searchList.Children.Add(new AIRadio.Desktop.Views.ListeningPanel(host.CreateWorkspace()));
    }

    private async Task ShowRecentAsync(bool clear = false)
    {
        if (_host is not { } host || host.Audio.RecentMusic is not { } history) return;
        var version = ++_searchVersion;
        SetMusicViewMode(MusicViewMode.Recent);
        _searchAlertBanner.IsVisible = false;
        _listHeaderActions.Children.Clear();
        _searchList.Children.Clear();
        _searchStatus.Text = AppLanguage.T("正在读取播放记录…", "Loading history…");
        bool Current() => version == _searchVersion && ReferenceEquals(_host, host) && _musicViewMode == MusicViewMode.Recent;
        try
        {
            if (clear) await history.ClearAsync();
            var snapshot = await history.ReadAsync();
            if (!Current()) return;
            var rows = snapshot.Where(t => t.SourceId != null).Select(t => new OnlineTrack
            {
                Id = t.SourceId!, Title = t.Title, Artist = t.Artist, Album = t.Album,
                Source = ProviderTrackRef.FromSourceId(t.SourceId)!.ProviderId,
                DurationMs = (long)t.Duration.TotalMilliseconds, ProviderMetadata = t.ProviderMetadata
            }).ToArray();
            _searchStatus.Text = rows.Length == 0
                ? AppLanguage.T("听过的歌曲会显示在这里。", "Songs you play will appear here.")
                : AppLanguage.T($"最近播放 · {rows.Length} 首", $"Recently played · {rows.Length}");
            if (rows.Length > 0 && _overlay is { } overlay)
            {
                var button = MakeCompactButton(AppLanguage.T("清空记录", "Clear history"), () =>
                    overlay.ShowConfirm(AppLanguage.T("清空最近播放？", "Clear recent music?"),
                        AppLanguage.T("仅清除此设备的播放记录，保留收藏和队列。", "Only history on this device will be cleared. Favorites and queue will stay."),
                        AppLanguage.T("清空", "Clear"), () => { if (Current()) _ = ShowRecentAsync(clear: true); }));
                StyleAsSecondary(button);
                _listHeaderActions.Children.Add(button);
            }
            void Page(int offset)
            {
                if (!Current()) return;
                RenderOnlineTrackList(host, rows.Skip(offset).Take(LocalPageSize).ToArray(), false, null);
                AddPageControls(offset, rows.Length > offset + LocalPageSize, Page);
            }
            Page(0);
        }
        catch (Exception)
        {
            if (Current()) _searchStatus.Text = AppLanguage.T("无法更新播放记录，请重试。", "Could not update history. Try again.");
        }
    }

    private async Task ShowFavoritesAsync()
    {
        if (_host is not { } host)
            return;
        var version = ++_searchVersion;
        SetMusicViewMode(MusicViewMode.Favorites);
        _searchAlertBanner.IsVisible = false;
        _listHeaderActions.Children.Clear();
        await host.OnlineFavoritesReady;
        if (version == _searchVersion && ReferenceEquals(_host, host))
            ShowFavorites(0);
    }

    private void ShowFavorites(int offset)
    {
        if (_host is not { } host)
            return;
        var tracks = host.GetOnlineFavorites().ToList();
        _listHeaderActions.Children.Clear();
        var originals = tracks.Where(t => LegacyMusicData.IsUnavailable(t.Id))
            .Select(t => t.ToTrack(string.Empty)).Where(t => t.CanRematch).ToArray();
        if (originals.Length > 0 && _overlay is { } overlay)
        {
            var button = MakeCompactButton(AppLanguage.T($"批量匹配 · {originals.Length}", $"Find versions · {originals.Length}"),
                () => MobileBatchRematch.Show(overlay, host, originals, false, _selectedSearchProviderId,
                    _selectedSearchProviderId is { } id ? SourceName(id) : null, () =>
                    {
                        if (ReferenceEquals(_host, host) && _musicViewMode == MusicViewMode.Favorites) ShowFavorites(0);
                    }));
            StyleAsSecondary(button);
            _listHeaderActions.Children.Add(button);
        }
        if (host.LocalMusicEnabled)
            tracks.AddRange(host.GetLocalFavorites());
        _searchStatus.Text = tracks.Count == 0
            ? AppLanguage.T("还没有收藏的歌曲，点击任意歌曲的心形即可收藏。", "No favorite tracks yet. Tap the heart on any song to save it.")
            : AppLanguage.T($"我的收藏 · {tracks.Count} 首", $"Favorites · {tracks.Count}");
        if (originals.Length > 0 && host.MusicBroker.Plugins.Count == 0)
            _searchStatus.Text += AppLanguage.T(" · 原收藏已保留。可先添加音乐平台，再匹配歌曲版本。",
                " · Favorites retained. Add a platform to find new versions.");
        var pageItems = tracks.Skip(offset).Take(LocalPageSize).ToArray();
        RenderOnlineTrackList(host, pageItems, playAsListContext: true, contextName: AppLanguage.T("我的收藏", "Favorites"));
        AddPageControls(offset, tracks.Count > offset + LocalPageSize, ShowFavorites);
    }

    private async Task ToggleOnlineFavoriteAsync(AndroidRadioHost host, OnlineTrack track, Action refreshRow)
    {
        var saved = await host.ToggleOnlineFavoriteAsync(track);
        if (!ReferenceEquals(_host, host))
            return;
        _overlay?.ShowToast(saved
            ? AppLanguage.T("已收藏歌曲", "Added to favorites")
            : AppLanguage.T("已取消收藏", "Removed from favorites"));
        if (_musicViewMode == MusicViewMode.Favorites)
            ShowFavorites(0);
        else
            refreshRow();
    }

    private void AddPageControls(int offset, bool hasNext, Action<int> goTo)
    {
        if (offset == 0 && !hasNext)
            return;
        var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (offset > 0)
        {
            var prev = MakeCompactButton(AppLanguage.T("上一页", "Previous"), () => goTo(offset - LocalPageSize));
            StyleAsSecondary(prev);
            pages.Children.Add(prev);
        }
        if (hasNext)
        {
            var next = MakeCompactButton(AppLanguage.T("下一页", "Next"), () => goTo(offset + LocalPageSize));
            StyleAsSecondary(next);
            pages.Children.Add(next);
        }
        _searchList.Children.Add(pages);
    }


    private void RenderOnlineTrackList(
        AndroidRadioHost host,
        IReadOnlyList<OnlineTrack> tracks,
        bool playAsListContext,
        string? contextName,
        int renderLimit = PlaylistRenderChunkSize)
    {
        _searchList.Children.Clear();
        var limit = playAsListContext ? Math.Min(tracks.Count, renderLimit) : Math.Min(tracks.Count, MaxOnlineSearchRenderCount);
        for (var i = 0; i < limit; i++)
        {
            var index = i;
            var captured = tracks[i];
            var local = host.LocalLibrary.FindTrack(captured.Id) is not null;
            var sourceLabel = string.IsNullOrWhiteSpace(captured.Source) ? string.Empty : AppLanguage.MusicSourceName(captured.Source);
            var artistText = string.IsNullOrWhiteSpace(captured.Artist)
                ? AppLanguage.T("未知艺术家", "Unknown artist")
                : captured.Artist;
            var metaParts = new List<string>(3) { artistText };
            if (_match != null && captured.DurationMs > 0)
                metaParts.Add(captured.DisplayDuration);
            if (!string.IsNullOrEmpty(sourceLabel))
                metaParts.Add(sourceLabel);
            if (!string.IsNullOrEmpty(captured.LicenseLabel))
                metaParts.Add(captured.LicenseLabel);
            var subText = string.Join(" · ", metaParts);

            var titleBlock = new TextBlock
            {
                Text = captured.Title,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = _palette.BrushTextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var subBlock = new TextBlock
            {
                Text = subText,
                FontSize = 11.5,
                Foreground = _palette.BrushTextMuted,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var textStack = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { titleBlock, subBlock }
            };

            var favoriteBtn = new Button
            {
                Padding = new Thickness(9, 6),
                FontSize = 14,
                CornerRadius = new CornerRadius(999),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            void RefreshFavorite()
            {
                var saved = local ? host.IsLocalFavorite(captured.Id) : host.IsOnlineFavorite(captured.Id);
                favoriteBtn.Content = saved ? "♥" : "♡";
                favoriteBtn.Foreground = saved ? _palette.BrushAccent : _palette.BrushTextMuted;
                AutomationProperties.SetName(favoriteBtn,
                    AppLanguage.T(saved ? "取消收藏" : "收藏歌曲", saved ? "Remove favorite" : "Favorite track"));
            }
            RefreshFavorite();
            favoriteBtn.Click += (_, e) =>
            {
                e.Handled = true;
                if (local)
                {
                    host.ToggleLocalFavorite(captured.Id);
                    var saved = host.IsLocalFavorite(captured.Id);
                    _overlay?.ShowToast(saved
                        ? AppLanguage.T("已收藏歌曲", "Added to favorites")
                        : AppLanguage.T("已取消收藏", "Removed from favorites"));
                    if (_musicViewMode == MusicViewMode.Favorites)
                        ShowFavorites(0);
                    else
                        RefreshFavorite();
                }
                else
                {
                    _ = ToggleOnlineFavoriteAsync(host, captured, RefreshFavorite);
                }
            };

            async Task PlayThisTrackAsync()
            {
                var searchVersion = _searchVersion;
                _searchAlertBanner.IsVisible = false;
                _overlay?.ShowToast(AppLanguage.T($"正在准备「{captured.Title}」", $"Preparing “{captured.Title}”"));
                var outcome = playAsListContext
                    ? await host.PlayOnlineTrackListAsync(tracks, index, contextName)
                    : await host.PlayOnlineTrackAsync(captured);
                if (AndroidRadioHost.SelectionFeedback(outcome, local, captured.Title) is { } msg)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (searchVersion != _searchVersion || !ReferenceEquals(host, _host)) return;
                        _searchAlertText.Text = msg;
                        _searchAlertBanner.IsVisible = true;
                        _overlay?.ShowToast(msg);
                    });
                }
            }

            var moreBtn = new Button
            {
                Content = "⋯",
                Padding = new Thickness(9, 5),
                FontSize = 15,
                CornerRadius = new CornerRadius(999),
                Background = Brushes.Transparent,
                Foreground = _palette.BrushTextMuted,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(moreBtn, AppLanguage.T("更多操作", "More options"));
            moreBtn.Click += (_, e) =>
            {
                e.Handled = true;
                if (_overlay is null)
                    return;
                var saved = local ? host.IsLocalFavorite(captured.Id) : host.IsOnlineFavorite(captured.Id);
                var sheetActions = new List<SheetAction>
                {
                    new(AppLanguage.T("立即播放", "Play now"), () => _ = PlayThisTrackAsync(), IsPrimary: true),
                    new(AppLanguage.T("下一首播放", "Play next"), () => _ = QueueTrackSafeAsync(host, captured, playNext: true)),
                    new(AppLanguage.T("加入播放队列", "Add to queue"), () => _ = QueueTrackSafeAsync(host, captured, playNext: false)),
                    new(
                        AppLanguage.T(saved ? "取消收藏" : "收藏歌曲", saved ? "Remove favorite" : "Add to favorites"),
                        () =>
                        {
                            if (local)
                            {
                                host.ToggleLocalFavorite(captured.Id);
                                if (_musicViewMode == MusicViewMode.Favorites) ShowFavorites(0); else RefreshFavorite();
                            }
                            else
                            {
                                _ = ToggleOnlineFavoriteAsync(host, captured, RefreshFavorite);
                            }
                        })
                };
                if (captured.AttributionUrl is { } attributionUrl)
                {
                    var label = string.IsNullOrEmpty(sourceLabel)
                        ? AppLanguage.T("查看曲目原页", "Open track page")
                        : AppLanguage.T($"查看原页（{sourceLabel}）", $"Open track page ({sourceLabel})");
                    sheetActions.Add(new(label, () => host.ExternalLauncher.TryOpenUrl(attributionUrl)));
                }
                if (captured.LicenseUrl is { } licenseUrl)
                {
                    var licenseTitle = string.IsNullOrEmpty(captured.LicenseLabel)
                        ? AppLanguage.T("查看许可协议", "View license")
                        : AppLanguage.T($"查看许可协议（{captured.LicenseLabel}）", $"View license ({captured.LicenseLabel})");
                    sheetActions.Add(new(licenseTitle, () => host.ExternalLauncher.TryOpenUrl(licenseUrl)));
                }
                _overlay.ShowActions(captured.Title, subText, sheetActions);
            };

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { favoriteBtn }
            };
            if (LegacyTrackMatch.Create(captured.Id, captured.Title, captured.Artist, captured.DurationMs) is { } legacy)
            {
                var find = MakeCompactButton(AppLanguage.T("重新匹配", "Find versions"), () => Rematch(legacy));
                StyleAsSecondary(find);
                actions.Children.Add(find);
            }
            else actions.Children.Add(moreBtn);

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8,
                Children = { textStack, actions }
            };
            Grid.SetColumn(textStack, 0);
            Grid.SetColumn(actions, 1);

            var card = new Border
            {
                Background = _palette.BrushGlassCard,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(18),
                BoxShadow = _palette.GlassShadow,
                Padding = new Thickness(14, 11),
                Child = grid
            };
            card.Tapped += (_, e) =>
            {
                if (MobileOverlayHost.IsFromButton(e))
                    return;
                _ = PlayThisTrackAsync();
            };
            _searchList.Children.Add(card);
        }

        if (playAsListContext && tracks.Count > limit)
        {
            var remaining = tracks.Count - limit;
            var moreBtn = MakeCompactButton(
                AppLanguage.T($"展开更多（还有 {remaining} 首）", $"Show more ({remaining} left)"),
                () => RenderOnlineTrackList(host, tracks, playAsListContext: true, contextName: contextName, renderLimit: limit + PlaylistRenderChunkSize));
            moreBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            moreBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            StyleAsSecondary(moreBtn);
            _searchList.Children.Add(moreBtn);
        }
    }

    private async Task QueueTrackSafeAsync(AndroidRadioHost host, OnlineTrack track, bool playNext)
    {
        if (LegacyMusicData.IsUnavailable(track.Id))
        {
            _overlay?.ShowToast(LegacyMusicData.MissingMessage);
            return;
        }
        try
        {
            var ok = playNext
                ? await host.PlayOnlineTrackNextAsync(track)
                : await host.EnqueueOnlineTrackAsync(track);
            _overlay?.ShowToast(ok
                ? AppLanguage.T(playNext ? "已设为下一首播放" : "已加入播放队列", playNext ? "Set to play next" : "Added to queue")
                : AppLanguage.T("暂时无法加入队列", "Couldn't add to queue"));
        }
        catch
        {
            _overlay?.ShowToast(AppLanguage.T("暂时无法加入队列", "Couldn't add to queue"));
        }
    }

    // —— 播客 ——

    private void OpenAddPodcastSheet()
    {
        if (_host is not { } host || _overlay is null)
            return;

        var urlBox = new TextBox
        {
            Watermark = AppLanguage.T("粘贴播客 RSS 订阅链接…", "Paste podcast RSS feed URL…"),
            CornerRadius = new CornerRadius(14)
        };
        var statusText = new TextBlock
        {
            FontSize = 12,
            Foreground = _palette.BrushTextMuted,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        var subBtn = new Button
        {
            Content = AppLanguage.T("订阅播客", "Subscribe"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 11),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Background = _palette.BrushAccentGlass,
            Foreground = _palette.BrushAccentFg,
            BorderThickness = new Thickness(0)
        };
        subBtn.Click += async (_, _) =>
        {
            var rssUrl = urlBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(rssUrl) || !rssUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                statusText.Text = AppLanguage.T("请输入有效的 https:// 播客 RSS 地址。", "Enter a valid https:// podcast RSS URL.");
                statusText.IsVisible = true;
                return;
            }
            subBtn.IsEnabled = false;
            statusText.Text = AppLanguage.T("正在解析订阅源…", "Adding subscription…");
            statusText.IsVisible = true;
            try
            {
                var parsed = await host.PodcastRss.FetchFeedAsync(rssUrl, forceRefresh: true);
                if (!parsed.IsSuccess || parsed.Feed is null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        statusText.Text = AppLanguage.T("解析失败，请检查订阅链接是否正确。", "Couldn't parse this feed URL.");
                        subBtn.IsEnabled = true;
                    });
                    return;
                }
                await host.Podcasts.AddOrUpdateFeedAsync(parsed.Feed);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_host, host))
                        return;
                    _overlay.CloseSheet();
                    _overlay.ShowToast(AppLanguage.T($"已订阅「{parsed.Feed.Title}」", $"Subscribed to “{parsed.Feed.Title}”"));
                    _ = LoadPodcastFeedsAsync();
                    OpenPodcastEpisodes(parsed.Feed, parsed.Episodes);
                });
            }
            catch
            {
                Dispatcher.UIThread.Post(() =>
                {
                    statusText.Text = AppLanguage.T("订阅失败，请稍后重试。", "Subscription failed. Try again later.");
                    subBtn.IsEnabled = true;
                });
            }
        };

        var importBtn = MakeCompactButton(AppLanguage.T("导入 OPML", "Import OPML"), () =>
        {
            _overlay.CloseSheet();
            _ = ImportPodcastOpmlAsync();
        });
        var exportBtn = MakeCompactButton(AppLanguage.T("导出 OPML", "Export OPML"), () =>
        {
            _overlay.CloseSheet();
            _ = ExportPodcastOpmlAsync();
        });
        StyleAsSecondary(importBtn);
        StyleAsSecondary(exportBtn);

        var opmlRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 8,
            Children = { importBtn, exportBtn }
        };
        importBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        importBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
        exportBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        exportBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(importBtn, 0);
        Grid.SetColumn(exportBtn, 1);

        var body = new StackPanel
        {
            Spacing = 10,
            Children = { urlBox, subBtn, statusText, new Border { Height = 1, Background = _palette.BrushDivider, Margin = new Thickness(0, 4) }, opmlRow }
        };
        _overlay.ShowSheet(AppLanguage.T("添加播客", "Add podcast"), body);
    }

    private async Task LoadPodcastFeedsAsync()
    {
        if (_host is not { } host)
            return;

        var feeds = await host.Podcasts.LoadFeedsAsync();
        Dispatcher.UIThread.Post(() =>
        {
            _podcastFeedsPanel.Children.Clear();
            _podcastStatus.Text = feeds.Count == 0
                ? AppLanguage.T("还没有订阅播客，点右上角「＋ 添加」订阅喜欢的节目。", "No subscriptions yet. Tap “+ Add” to subscribe.")
                : AppLanguage.T($"共 {feeds.Count} 个订阅节目", $"{feeds.Count} subscriptions");
            foreach (var feed in feeds)
            {
                var captured = feed;
                _podcastFeedsPanel.Children.Add(MakeNavigableCard(
                    $"🎙 {captured.Title}",
                    captured.DisplaySubTitle,
                    () => _ = LoadPodcastEpisodesAsync(captured)));
            }
        });
    }

    private async Task LoadPodcastEpisodesAsync(PodcastFeed feed)
    {
        if (_host is not { } host)
            return;

        _activePodcastFeed = feed;
        _podcastEpisodesTitle.Text = feed.Title;
        _podcastEpisodeStatus.Text = AppLanguage.T("正在加载单集…", "Loading episodes…");
        _podcastEpisodesPanel.Children.Clear();
        _podcastFeedsView.IsVisible = false;
        _podcastEpisodesView.IsVisible = true;
        BackStateChanged?.Invoke();

        var result = await host.PodcastRss.FetchFeedAsync(feed.RssUrl);
        if (!result.IsSuccess)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_activePodcastFeed?.RssUrl == feed.RssUrl)
                    _podcastEpisodeStatus.Text = AppLanguage.T("加载失败，请检查网络后重试。", "Couldn't load episodes. Check your network.");
            });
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
            if (_activePodcastFeed?.RssUrl == feed.RssUrl)
                OpenPodcastEpisodes(feed, result.Episodes);
        });
    }

    private void OpenPodcastEpisodes(PodcastFeed feed, IReadOnlyList<PodcastEpisode> episodes)
    {
        if (_host is not { } host)
            return;
        _activePodcastFeed = feed;
        _podcastEpisodesTitle.Text = feed.Title;
        _podcastFeedsView.IsVisible = false;
        _podcastEpisodesView.IsVisible = true;
        _podcastEpisodeStatus.Text = AppLanguage.T($"共 {episodes.Count} 期单集（点击即听）", $"{episodes.Count} episodes (tap to listen)");
        RenderPodcastEpisodes(host, episodes);
        BackStateChanged?.Invoke();
    }

    private void ClosePodcastEpisodes()
    {
        _activePodcastFeed = null;
        _podcastEpisodesView.IsVisible = false;
        _podcastFeedsView.IsVisible = true;
        BackStateChanged?.Invoke();
    }

    private void PromptUnsubscribeActivePodcast()
    {
        if (_host is not { } host || _activePodcastFeed is not { } feed)
            return;
        if (_overlay is null)
        {
            _ = CompleteUnsubscribeAsync(host, feed);
            return;
        }

        _overlay.ShowConfirm(
            AppLanguage.T("退订播客", "Unsubscribe"),
            AppLanguage.T($"确定退订「{feed.Title}」吗？", $"Unsubscribe from “{feed.Title}”?"),
            AppLanguage.T("退订", "Unsubscribe"),
            () => _ = CompleteUnsubscribeAsync(host, feed));
    }

    private async Task CompleteUnsubscribeAsync(AndroidRadioHost host, PodcastFeed feed)
    {
        var removed = await host.UnsubscribePodcastAsync(feed.RssUrl);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            if (_activePodcastFeed?.RssUrl == feed.RssUrl)
                ClosePodcastEpisodes();
            _overlay?.ShowToast(removed
                ? AppLanguage.T($"已退订「{feed.Title}」", $"Unsubscribed from “{feed.Title}”")
                : AppLanguage.T("这台播客已不在订阅中", "Already unsubscribed"));
        });
        await LoadPodcastFeedsAsync();
    }

    private async Task ImportPodcastOpmlAsync()
    {
        if (_host is not { } host)
            return;
        string? content = null;
        PodcastOpmlImportResult? result = null;
        string? failure = null;
        try
        {
            content = await host.PickTextFileAsync("text/x-opml", "application/xml", "text/xml", "text/plain", "application/octet-stream");
            if (content is not null)
                result = await host.ImportPodcastOpmlAsync(content);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        if (content is null && failure is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            if (failure is not null || result?.Error is not null)
            {
                _overlay?.ShowToast(AppLanguage.T("OPML 导入失败，请检查文件格式。", "Couldn't import OPML file."));
                return;
            }
            var msg = result!.Imported > 0
                ? AppLanguage.T($"已导入 {result.Imported} 个播客订阅", $"Imported {result.Imported} podcasts")
                : AppLanguage.T("没有新的播客可导入", "No new podcasts to import");
            _overlay?.ShowToast(msg);
            _podcastFeedsPanel.Children.Clear();
            _ = LoadPodcastFeedsAsync();
        });
    }

    private async Task ExportPodcastOpmlAsync()
    {
        if (_host is not { } host)
            return;
        var opml = await host.ExportPodcastOpmlAsync();
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            if (opml is null)
                _overlay?.ShowToast(AppLanguage.T("还没有可导出的订阅", "No subscriptions to export"));
            else if (!host.PlatformBridge.TryShareText(AppLanguage.T("TuanRadio 播客订阅", "TuanRadio podcasts"), opml))
                _overlay?.ShowToast(AppLanguage.T("无法打开系统分享面板", "System share sheet unavailable"));
        });
    }

    private void RenderPodcastEpisodes(AndroidRadioHost host, IReadOnlyList<PodcastEpisode> episodes)
    {
        _podcastEpisodesPanel.Children.Clear();
        foreach (var ep in episodes.Take(30))
        {
            var captured = ep;
            var meta = string.IsNullOrWhiteSpace(captured.DisplayProgressBadge)
                ? captured.DisplayMeta
                : $"{captured.DisplayMeta} · {captured.DisplayProgressBadge}";

            var digestBtn = MakeCompactButton(AppLanguage.T("AI 速读", "AI digest"), () => _ = DigestEpisodeAsync(captured));
            StyleAsSecondary(digestBtn);

            var title = new TextBlock
            {
                Text = captured.Title,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = _palette.BrushTextPrimary,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2
            };
            var sub = new TextBlock
            {
                Text = meta,
                FontSize = 11.5,
                Foreground = _palette.BrushTextMuted,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 10,
                Children = { new StackPanel { Spacing = 3, Children = { title, sub } }, digestBtn }
            };
            Grid.SetColumn((Control)grid.Children[0], 0);
            Grid.SetColumn(digestBtn, 1);

            var card = new Border
            {
                Background = _palette.BrushGlassCard,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(18),
                BoxShadow = _palette.GlassShadow,
                Padding = new Thickness(14, 11),
                Child = grid
            };
            card.Tapped += (_, e) =>
            {
                if (MobileOverlayHost.IsFromButton(e))
                    return;
                host.PlayPodcastEpisode(captured);
                _overlay?.ShowToast(AppLanguage.T($"正在收听：{captured.Title}", $"Playing: {captured.Title}"));
            };
            _podcastEpisodesPanel.Children.Add(card);
        }
    }

    private async Task DigestEpisodeAsync(PodcastEpisode episode)
    {
        if (_host is not { } host || !_digestingEpisodes.Add(episode.EpisodeKey))
            return;

        _overlay?.ShowToast(AppLanguage.T("正在生成 AI 速读…", "Generating AI digest…"));
        try
        {
            var (done, message) = await host.DigestPodcastEpisodeAsync(episode);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_host, host))
                    return;
                _overlay?.ShowToast(done
                    ? AppLanguage.T("AI 速读已就绪，DJ 正在播报", "AI digest ready — DJ is reading it out")
                    : message);
            });
        }
        finally
        {
            _digestingEpisodes.Remove(episode.EpisodeKey);
        }
    }

    private Border MakeNavigableCard(string titleText, string subtitleText, Action onTap)
    {
        var title = new TextBlock
        {
            Text = titleText,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = _palette.BrushTextPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var sub = new TextBlock
        {
            Text = subtitleText,
            FontSize = 11.5,
            Foreground = _palette.BrushTextMuted,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var chevron = new TextBlock
        {
            Text = "›",
            FontSize = 18,
            Foreground = _palette.BrushTextMuted,
            VerticalAlignment = VerticalAlignment.Center
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
            Children = { new StackPanel { Spacing = 3, Children = { title, sub } }, chevron }
        };
        Grid.SetColumn((Control)grid.Children[0], 0);
        Grid.SetColumn(chevron, 1);

        var card = new Border
        {
            Background = _palette.BrushGlassCard,
            BorderBrush = _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            BoxShadow = _palette.GlassShadow,
            Padding = new Thickness(14, 12),
            Child = grid
        };
        card.Tapped += (_, _) => onTap();
        return card;
    }

    private void StyleAsSecondary(Button button)
    {
        button.Background = _palette.BrushGlassChip;
        button.Foreground = _palette.BrushTextPrimary;
        button.BorderBrush = _palette.BrushGlassBorder;
        button.BorderThickness = new Thickness(1);
    }

    private Button MakeLocalizedButton(Func<string> text, Action onClick, bool registerSecondary = true)
    {
        var btn = MakeCompactButton(text(), onClick);
        _labels.Register(() => btn.Content = text());
        if (registerSecondary)
            _staticSecondaryButtons.Add(btn);
        return btn;
    }

    private static Button MakeCompactButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(12, 6),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
