using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 发现页的电台子页：按流派浏览、搜索、收藏，以及自定义电台的添加、修改、删除与播放列表导入。
/// </summary>
public sealed partial class DiscoverTabView
{
    private const string FeaturedCategory = "featured";
    private const string FavoriteCategory = "favorites";
    private const string CustomCategory = "custom";

    // 精选、八个流派、收藏、自定义。流派键与电台浏览服务的分类键一致，名称与桌面端一致
    private static readonly (string Key, string Zh, string En)[] RadioCategories =
    [
        (FeaturedCategory, "精选", "Featured"),
        ("lofi", "Lofi 低保真", "Lofi"),
        ("jazz", "爵士", "Jazz"),
        ("classical", "古典", "Classical"),
        ("synthwave", "合成波", "Synthwave"),
        ("pop", "流行", "Pop"),
        ("news", "新闻资讯", "News"),
        ("chinese", "中文电台", "Chinese"),
        ("top", "热门榜单", "Top Hits"),
        (FavoriteCategory, "★ 收藏", "★ Favorites"),
        (CustomCategory, "自定义", "Custom")
    ];

    private readonly ScrollViewer _radioScroller = new();
    private readonly WrapPanel _radioCategoryWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
    private readonly TextBox _radioSearchBox = new();
    private readonly StackPanel _customStationEditor = new() { Spacing = 8, IsVisible = false };
    private readonly TextBox _customStationNameBox = new();
    private readonly TextBox _customStationUrlBox = new();
    private readonly TextBlock _radioStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _radioList = new() { Spacing = 8 };
    private Button _saveStationBtn = null!;
    private Button _cancelStationEditBtn = null!;
    private Button _deleteStationBtn = null!;
    private string _radioCategory = FeaturedCategory;
    // 列表已经对应的流派。搜索结果不属于任何流派（记为空），保留到换流派或再次搜索为止
    private string? _radioLoadedCategory;
    private bool _radioShowingSearch;
    private IReadOnlyList<RadioStation> _shownStations = [];
    private string? _editingStationUuid;
    // 上一次探测不通的地址：地址没改再点一次保存，就跳过探测直接保存
    private string? _unreachableStationUrl;
    private bool _stationDeleteConfirmed;
    private int _radioVersion;

    private Control BuildRadioPanel()
    {
        _labels.Register(() => _radioSearchBox.Watermark = AppLanguage.T(
            "搜索全球公开 HTTPS 电台（如 jazz / lofi）...", "Search public HTTPS stations worldwide (e.g. jazz / lofi)..."));
        var searchBtn = MakeLocalizedButton(() => AppLanguage.T("搜索电台", "Search stations"), () => _ = SearchRadioStationsAsync());
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _radioSearchBox, searchBtn } };
        Grid.SetColumn(_radioSearchBox, 0);
        Grid.SetColumn(searchBtn, 1);

        _labels.Register(() => _customStationNameBox.Watermark = AppLanguage.T("台名（留空则用探测到的台名）", "Station name (blank = name detected by probing)"));
        _labels.Register(() => _customStationUrlBox.Watermark = AppLanguage.T("https://... 音频流地址", "https://... audio stream URL"));
        // 保存按钮的文字随状态变（添加 / 保存修改 / 仍然保存），所以登记的是整个编辑器的刷新
        _saveStationBtn = MakeCompactButton(string.Empty, () => _ = SaveCustomStationAsync());
        _cancelStationEditBtn = MakeCompactButton(string.Empty, ClearStationEditor);
        _deleteStationBtn = MakeCompactButton(string.Empty, () => _ = DeleteEditingStationAsync());
        var importBtn = MakeLocalizedButton(() => AppLanguage.T("导入播放列表", "Import playlist"), () => _ = ImportStationPlaylistAsync());
        var editorButtons = new WrapPanel
        {
            ItemSpacing = 6,
            LineSpacing = 6,
            Children = { _saveStationBtn, _cancelStationEditBtn, _deleteStationBtn, importBtn }
        };
        _customStationEditor.Children.Add(_customStationNameBox);
        _customStationEditor.Children.Add(_customStationUrlBox);
        _customStationEditor.Children.Add(editorButtons);
        _labels.Register(UpdateStationEditor);
        // 动过输入框，「确认删除」就收回去；改了地址，「仍然保存」也收回去，重新探测
        _customStationUrlBox.TextChanged += (_, _) => OnStationEditorInputChanged();
        _customStationNameBox.TextChanged += (_, _) => OnStationEditorInputChanged();
        UpdateStationEditor();

        _radioScroller.Content = new StackPanel
        {
            Spacing = 10,
            Children = { _radioCategoryWrap, searchRow, _customStationEditor, _radioStatus, _radioList }
        };
        return _radioScroller;
    }

    // 列表还没跟上所选流派时补一次加载。切换页签、回到前台、语言变化都走这里
    private Task EnsureRadioListAsync()
        => _radioShowingSearch || _radioLoadedCategory == _radioCategory
            ? Task.CompletedTask
            : LoadRadioCategoryAsync(_radioCategory);

    // 搜索结果与搜歌结果一样保留当时的语言；其余列表在下次刷新时按新语言重建
    private void ApplyRadioLanguage()
    {
        RebuildRadioCategories();
        if (!_radioShowingSearch)
            _radioLoadedCategory = null;
    }

    // 流派芯片每次重建：文字随语言，配色随主题
    private void RebuildRadioCategories()
    {
        _radioCategoryWrap.Children.Clear();
        foreach (var (key, zh, en) in RadioCategories)
        {
            var selected = key == _radioCategory;
            var chip = new Button
            {
                Content = AppLanguage.T(zh, en),
                FontSize = 11,
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(11, 5),
                Background = selected ? _palette.BrushAccentGlass : _palette.BrushGlassChip,
                Foreground = selected ? _palette.BrushAccentFg : _palette.BrushTextPrimary,
                BorderBrush = selected ? _palette.BrushAccent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            var capturedKey = key;
            chip.Click += (_, _) => _ = SelectRadioCategoryAsync(capturedKey);
            _radioCategoryWrap.Children.Add(chip);
        }
    }

    // 正在看搜索结果时点当前流派，回到流派列表
    private Task SelectRadioCategoryAsync(string category)
        => category == _radioCategory && !_radioShowingSearch ? Task.CompletedTask : LoadRadioCategoryAsync(category);

    // notice：加载完显示在状态行的一句结果（如「已导入 2 个电台」），不给就显示这一类的说明
    private async Task LoadRadioCategoryAsync(string category, string? notice = null)
    {
        if (_host is not { } host)
            return;
        _radioCategory = category;
        _radioLoadedCategory = category;
        ClearStationEditor();
        RebuildRadioCategories();
        _customStationEditor.IsVisible = category == CustomCategory;
        _radioStatus.Text = category == FeaturedCategory
            ? AppLanguage.T("精选 HTTPS 网络电台（点击即播）", "Featured HTTPS stations (tap to play)")
            : AppLanguage.T("正在加载…", "Loading…");
        _radioList.Children.Clear();

        var version = ++_radioVersion;
        IReadOnlyList<RadioStation> stations;
        if (category == FeaturedCategory)
            stations = FeaturedRadioStations();
        else if (category == CustomCategory)
            stations = await host.CustomRadio.LoadStationsAsync();
        else if (category == FavoriteCategory)
        {
            await host.StationFavoritesReady;
            stations = host.GetFavoriteStations();
        }
        else
            stations = await host.LoadStationCategoryAsync(category);

        Dispatcher.UIThread.Post(() =>
        {
            if (version != _radioVersion || !ReferenceEquals(_host, host))
                return;
            _radioShowingSearch = false;
            _radioStatus.Text = notice ?? CategoryStatus(category, stations);
            RenderRadioStations(stations, editable: category == CustomCategory);
        });
    }

    private static string CategoryStatus(string category, IReadOnlyList<RadioStation> stations)
    {
        if (category == CustomCategory)
            return stations.Count == 0
                ? AppLanguage.T("还没有自定义电台：填好地址点「添加自定义电台」，或导入 M3U / PLS 播放列表。",
                    "No custom stations yet: enter an address and tap “Add custom station”, or import an M3U / PLS playlist.")
                : AppLanguage.T($"共 {stations.Count} 个自定义电台。", $"{stations.Count} custom stations.");
        if (category == FavoriteCategory)
            return stations.Count == 0
                ? AppLanguage.T("还没有收藏的电台。在任意电台上点心形，它就会出现在这里。",
                    "No favorite stations yet. Tap the heart on any station to add it here.")
                : AppLanguage.T($"共 {stations.Count} 个收藏的电台：", $"{stations.Count} favorite stations:");
        if (category == FeaturedCategory)
            return AppLanguage.T("精选 HTTPS 网络电台（点击即播）", "Featured HTTPS stations (tap to play)");
        return stations.Count == 0
            ? AppLanguage.T("这个流派暂时没有可用的 HTTPS 电台。", "No HTTPS stations available in this genre right now.")
            : AppLanguage.T($"共 {stations.Count} 个 HTTPS 电台：", $"{stations.Count} HTTPS stations:");
    }

    // 精选电台是随包内置的几个固定地址。编号沿用调台时的写法，收藏后才对得上
    private static List<RadioStation> FeaturedRadioStations()
        => AndroidRadioHost.VerifiedHttpsStations
            .Select(preset => new RadioStation
            {
                StationUuid = $"curated:{preset.Name}",
                Name = preset.Name,
                StreamUrl = preset.StreamUrl,
                Tags = preset.Genre
            })
            .ToList();

    private async Task SearchRadioStationsAsync()
    {
        if (_host is not { } host)
            return;
        var keyword = _radioSearchBox.Text?.Trim();
        if (string.IsNullOrEmpty(keyword))
        {
            await LoadRadioCategoryAsync(_radioCategory);
            return;
        }

        var version = ++_radioVersion;
        _radioStatus.Text = AppLanguage.T($"正在搜索 HTTPS 电台「{keyword}」...", $"Searching HTTPS stations for “{keyword}”...");
        _radioList.Children.Clear();
        var stations = await host.SearchRadioStationsAsync(keyword);
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _radioVersion || !ReferenceEquals(_host, host))
                return;
            _radioShowingSearch = true;
            _radioLoadedCategory = null;
            _radioStatus.Text = stations.Count == 0
                ? AppLanguage.T("没有找到匹配的 HTTPS 电台。", "No matching HTTPS stations found.")
                : AppLanguage.T($"找到 {stations.Count} 个 HTTPS 电台：", $"Found {stations.Count} HTTPS stations:");
            RenderRadioStations(stations, editable: false);
        });
    }

    // editable：自定义电台的行多一个「编辑」，点进去可以改名、改地址或删除
    private void RenderRadioStations(IReadOnlyList<RadioStation> stations, bool editable)
    {
        if (_host is not { } host)
            return;
        _shownStations = stations;
        _radioList.Children.Clear();
        foreach (var station in stations)
        {
            var captured = station;
            var favoriteBtn = MakeCompactButton(HeartGlyph(host.IsFavoriteStation(captured.StationUuid)), () => _ = ToggleStationFavoriteAsync(captured));
            Avalonia.Automation.AutomationProperties.SetName(favoriteBtn,
                AppLanguage.T("收藏电台 / 取消收藏", "Favorite / unfavorite station"));
            Button[] extras = editable
                ? [favoriteBtn, MakeCompactButton(AppLanguage.T("编辑", "Edit"), () => BeginEditStation(captured))]
                : [favoriteBtn];
            _radioList.Children.Add(MakeRowCard(
                captured.IsCustom ? $"★ {captured.Name}" : captured.Name,
                StationSubtitle(captured),
                AppLanguage.T("调台", "Tune in"),
                () =>
                {
                    host.PlayRadioStation(captured, userConfigured: captured.IsCustom);
                    return Task.CompletedTask;
                },
                extraButtons: extras));
        }
    }

    private static string HeartGlyph(bool favorite) => favorite ? "♥" : "♡";

    // 自定义电台直接显示地址，方便核对；其余显示国家、标签与音质
    private static string StationSubtitle(RadioStation station)
    {
        if (station.IsCustom)
            return station.StreamUrl;
        var meta = string.Join(" · ", new[] { station.DisplayCountryAndTags, station.DisplayQuality }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        return meta.Length == 0 ? "HTTPS Live" : meta;
    }

    // 在收藏视图里操作后整列重来（最近收藏的排最前，取消的那行消失）；其余视图只换这一行的心形
    private async Task ToggleStationFavoriteAsync(RadioStation station)
    {
        if (_host is not { } host)
            return;
        await host.ToggleFavoriteStationAsync(station);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            if (_radioLoadedCategory == FavoriteCategory)
                _ = LoadRadioCategoryAsync(FavoriteCategory);
            else
                RenderRadioStations(_shownStations, _radioLoadedCategory == CustomCategory);
        });
    }

    private bool SaveAnywayRequested
        => _unreachableStationUrl is not null
            && string.Equals(_unreachableStationUrl, _customStationUrlBox.Text?.Trim(), StringComparison.OrdinalIgnoreCase);

    // 编辑器的按钮文字随状态变（添加 / 保存修改 / 仍然保存，删除要点两次），语言变化时也整批重跑
    private void UpdateStationEditor()
    {
        _saveStationBtn.Content = SaveAnywayRequested
            ? AppLanguage.T("仍然保存", "Save anyway")
            : _editingStationUuid is not null
                ? AppLanguage.T("保存修改", "Save changes")
                : AppLanguage.T("添加自定义电台", "Add custom station");
        _cancelStationEditBtn.Content = AppLanguage.T("取消", "Cancel");
        _deleteStationBtn.IsVisible = _editingStationUuid is not null;
        _deleteStationBtn.Content = _stationDeleteConfirmed
            ? AppLanguage.T("确认删除", "Confirm delete")
            : AppLanguage.T("删除", "Delete");
    }

    private void OnStationEditorInputChanged()
    {
        _stationDeleteConfirmed = false;
        UpdateStationEditor();
    }

    private void BeginEditStation(RadioStation station)
    {
        _editingStationUuid = station.StationUuid;
        _stationDeleteConfirmed = false;
        _unreachableStationUrl = null;
        _customStationNameBox.Text = station.Name;
        _customStationUrlBox.Text = station.StreamUrl;
        UpdateStationEditor();
        // 编辑器在列表上方，从下面一行点「编辑」进来时要滚回去
        _radioScroller.ScrollToHome();
    }

    // 取消或换流派：回到「添加」的样子
    private void ClearStationEditor()
    {
        _editingStationUuid = null;
        _stationDeleteConfirmed = false;
        _unreachableStationUrl = null;
        _customStationNameBox.Text = string.Empty;
        _customStationUrlBox.Text = string.Empty;
        UpdateStationEditor();
    }

    private async Task SaveCustomStationAsync()
    {
        if (_host is not { } host)
            return;
        var name = _customStationNameBox.Text?.Trim() ?? string.Empty;
        var url = _customStationUrlBox.Text?.Trim() ?? string.Empty;
        StationSaveResult? result = null;
        string? failure = null;
        try
        {
            result = await host.SaveCustomStationAsync(name, url, _editingStationUuid, SaveAnywayRequested);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            if (failure is not null)
            {
                _radioStatus.Text = AppLanguage.T($"保存失败：{failure}", $"Couldn't save: {failure}");
                return;
            }
            switch (result!.Outcome)
            {
                case StationSaveOutcome.NotHttps:
                    _radioStatus.Text = AppLanguage.T("只支持 HTTPS 音频流地址，请检查后重试。",
                        "Only HTTPS audio stream URLs are supported. Check the address and try again.");
                    return;
                case StationSaveOutcome.Unreachable:
                    // 地址没改再点一次就跳过探测：有些电台会挡探测，但播放器放得出来
                    _unreachableStationUrl = url;
                    UpdateStationEditor();
                    _radioStatus.Text = AppLanguage.T(
                        $"这个地址现在连不上（{result.Detail ?? "没有响应"}）。确认地址没错的话，再点一次「仍然保存」。",
                        $"This address isn't reachable now ({result.Detail ?? "no response"}). If the address is right, tap “Save anyway”.");
                    return;
                case StationSaveOutcome.Duplicate:
                    _radioStatus.Text = AppLanguage.T("已经有一台电台在用这个地址。", "Another station already uses this address.");
                    return;
                case StationSaveOutcome.NotFound:
                    _radioStatus.Text = AppLanguage.T("这台电台已经不在了。", "This station no longer exists.");
                    return;
            }

            var notice = AppLanguage.T($"已保存：{result.Detail ?? (name.Length > 0 ? name : url)}",
                $"Saved: {result.Detail ?? (name.Length > 0 ? name : url)}");
            if (result.LooksLikeFile)
            {
                notice += AppLanguage.T(" 这个地址更像一个音频文件，不是全天直播。",
                    " This address looks like an audio file rather than a 24/7 live stream.");
            }
            _ = LoadRadioCategoryAsync(CustomCategory, notice);
        });
    }

    private async Task DeleteEditingStationAsync()
    {
        if (_host is not { } host || _editingStationUuid is not { } uuid)
            return;
        // 误触只换一次按钮文字，再点一次才真删
        if (!_stationDeleteConfirmed)
        {
            _stationDeleteConfirmed = true;
            UpdateStationEditor();
            _radioStatus.Text = AppLanguage.T("再点一次「确认删除」移除这台电台。", "Tap “Confirm delete” again to remove this station.");
            return;
        }

        var removed = await host.DeleteCustomStationAsync(uuid);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            _ = LoadRadioCategoryAsync(CustomCategory, removed
                ? AppLanguage.T("已删除这台电台。", "Station removed.")
                : AppLanguage.T("这台电台已经不在了。", "This station no longer exists."));
        });
    }

    private async Task ImportStationPlaylistAsync()
    {
        if (_host is not { } host)
            return;
        string? content = null;
        var (imported, skipped) = (0, 0);
        string? failure = null;
        try
        {
            // 播放列表的格式五花八门，文件管理器给的类型也不统一，所以连纯文本与二进制流一起收
            content = await host.PickTextFileAsync(
                "audio/x-mpegurl", "audio/mpegurl", "application/mpegurl", "application/x-mpegurl",
                "audio/x-scpls", "application/pls+xml", "text/plain", "application/octet-stream");
            if (content is not null)
                (imported, skipped) = await host.ImportStationPlaylistAsync(content);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        // 用户取消选择时什么都不说；选了却读不出来（太大、打不开）要讲清楚
        if (content is null && failure is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            if (failure is not null)
            {
                _radioStatus.Text = AppLanguage.T($"导入失败：{failure}", $"Import failed: {failure}");
                return;
            }
            var notice = imported == 0
                ? AppLanguage.T("没有导入新的电台：文件里没有还没加过的 HTTPS 地址。",
                    "No new stations imported: the file has no HTTPS addresses that aren't already added.")
                : skipped > 0
                    ? AppLanguage.T($"已导入 {imported} 个电台，另有 {skipped} 个没导入（不是 HTTPS 或重复）。",
                        $"Imported {imported} stations; {skipped} were skipped (not HTTPS or duplicates).")
                    : AppLanguage.T($"已导入 {imported} 个电台。", $"Imported {imported} stations.");
            _ = LoadRadioCategoryAsync(CustomCategory, notice);
        });
    }
}
