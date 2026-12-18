using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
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

namespace AIRadio.Android.UI;

/// <summary>
/// 发现页的电台子页：单行横滑流派、搜台、收藏，以及底部抽屉式自定义电台管理。
/// </summary>
public sealed partial class DiscoverTabView
{
    private const string FeaturedCategory = "featured";
    private const string FavoriteCategory = "favorites";
    private const string CustomCategory = "custom";

    private static readonly (string Key, string Zh, string En)[] RadioCategories =
    [
        (FeaturedCategory, "精选", "Featured"),
        ("lofi", "Lofi", "Lofi"),
        ("jazz", "爵士", "Jazz"),
        ("classical", "古典", "Classical"),
        ("synthwave", "合成波", "Synthwave"),
        ("pop", "流行", "Pop"),
        ("news", "资讯", "News"),
        ("chinese", "中文", "Chinese"),
        ("top", "热门", "Top"),
        (FavoriteCategory, "★ 收藏", "★ Favorites"),
        (CustomCategory, "自定义", "Custom")
    ];

    private readonly ScrollViewer _radioScroller = new();
    private readonly StackPanel _radioCategoryRow = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly TextBox _radioSearchBox = new() { CornerRadius = new CornerRadius(16) };
    private readonly Grid _customActionsBar = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, IsVisible = false };
    private readonly TextBlock _radioStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _radioList = new() { Spacing = 8 };
    private string _radioCategory = FeaturedCategory;
    private string? _radioLoadedCategory;
    private bool _radioShowingSearch;
    private IReadOnlyList<RadioStation> _shownStations = [];
    private int _radioVersion;

    private Control BuildRadioPanel()
    {
        var categoryScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _radioCategoryRow
        };

        _labels.Register(() => _radioSearchBox.Watermark = AppLanguage.T(
            "搜索全球网络电台（如 jazz / lofi）…", "Search radio stations worldwide (e.g. jazz / lofi)…"));
        _radioSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = SearchRadioStationsAsync();
            }
        };
        var clearRadioSearchBtn = new Button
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
        clearRadioSearchBtn.Click += (_, _) =>
        {
            _radioSearchBox.Text = string.Empty;
            if (_radioShowingSearch)
                _ = LoadRadioCategoryAsync(_radioCategory);
        };
        _radioSearchBox.TextChanged += (_, _) => clearRadioSearchBtn.IsVisible = !string.IsNullOrEmpty(_radioSearchBox.Text);
        // 放进输入框自带的右侧槽位：文字区会给它让位，不会压到 × 底下
        _radioSearchBox.InnerRightContent = clearRadioSearchBtn;
        var searchBtn = MakeLocalizedButton(() => AppLanguage.T("搜索", "Search"), () => _ = SearchRadioStationsAsync());
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _radioSearchBox, searchBtn } };
        Grid.SetColumn(_radioSearchBox, 0);
        Grid.SetColumn(searchBtn, 1);

        var addCustomBtn = MakeLocalizedButton(() => AppLanguage.T("＋ 添加电台", "＋ Add station"), () => OpenCustomStationSheet(null));
        var importBtn = MakeLocalizedButton(() => AppLanguage.T("导入列表", "Import"), () => _ = ImportStationPlaylistAsync());
        var customButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { addCustomBtn, importBtn }
        };
        Grid.SetColumn(customButtons, 1);
        _customActionsBar.Children.Add(customButtons);

        _radioScroller.Content = new StackPanel
        {
            Spacing = 10,
            Children = { searchRow, categoryScroller, _customActionsBar, _radioStatus, _radioList }
        };
        return _radioScroller;
    }

    private Task EnsureRadioListAsync()
        => _radioShowingSearch || _radioLoadedCategory == _radioCategory
            ? Task.CompletedTask
            : LoadRadioCategoryAsync(_radioCategory);

    private void ApplyRadioLanguage()
    {
        RebuildRadioCategories();
        if (!_radioShowingSearch)
            _radioLoadedCategory = null;
    }

    private void RebuildRadioCategories()
    {
        _radioCategoryRow.Children.Clear();
        foreach (var (key, zh, en) in RadioCategories)
        {
            var selected = key == _radioCategory;
            var chip = new Button
            {
                Content = AppLanguage.T(zh, en),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(12, 5),
                Background = selected ? _palette.BrushAccentGlass : _palette.BrushGlassChip,
                Foreground = selected ? _palette.BrushAccentFg : _palette.BrushTextSecondary,
                BorderBrush = selected ? _palette.BrushAccent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            var capturedKey = key;
            chip.Click += (_, _) => _ = SelectRadioCategoryAsync(capturedKey);
            _radioCategoryRow.Children.Add(chip);
        }
    }

    private Task SelectRadioCategoryAsync(string category)
        => category == _radioCategory && !_radioShowingSearch ? Task.CompletedTask : LoadRadioCategoryAsync(category);

    private async Task LoadRadioCategoryAsync(string category, string? notice = null)
    {
        if (_host is not { } host)
            return;
        _radioCategory = category;
        _radioLoadedCategory = category;
        RebuildRadioCategories();
        _customActionsBar.IsVisible = category == CustomCategory;
        _radioStatus.Text = category == FeaturedCategory
            ? AppLanguage.T("精选电台（点击即听）", "Featured stations (tap to play)")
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
                ? AppLanguage.T("还没有自定义电台，点击「＋ 添加电台」或导入 M3U / PLS 播放列表。",
                    "No custom stations yet. Tap “+ Add station” or import an M3U / PLS list.")
                : AppLanguage.T($"共 {stations.Count} 个自定义电台", $"{stations.Count} custom stations");
        if (category == FavoriteCategory)
            return stations.Count == 0
                ? AppLanguage.T("还没有收藏的电台，点任意电台的心形即可收藏。",
                    "No favorite stations yet. Tap the heart on any station to save it.")
                : AppLanguage.T($"共 {stations.Count} 个收藏电台", $"{stations.Count} favorite stations");
        if (category == FeaturedCategory)
            return AppLanguage.T("精选电台（点击即听）", "Featured stations (tap to play)");
        return stations.Count == 0
            ? AppLanguage.T("这个流派暂时没有可用电台。", "No stations available in this genre right now.")
            : AppLanguage.T($"共 {stations.Count} 个电台", $"{stations.Count} stations");
    }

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
        _radioStatus.Text = AppLanguage.T($"正在搜索「{keyword}」…", $"Searching “{keyword}”…");
        _radioList.Children.Clear();
        var stations = await host.SearchRadioStationsAsync(keyword);
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _radioVersion || !ReferenceEquals(_host, host))
                return;
            _radioShowingSearch = true;
            _radioLoadedCategory = null;
            _radioStatus.Text = stations.Count == 0
                ? AppLanguage.T("没有找到匹配的电台。", "No matching stations found.")
                : AppLanguage.T($"找到 {stations.Count} 个电台", $"Found {stations.Count} stations");
            RenderRadioStations(stations, editable: false);
        });
    }

    private void RenderRadioStations(IReadOnlyList<RadioStation> stations, bool editable)
    {
        if (_host is not { } host)
            return;
        _shownStations = stations;
        _radioList.Children.Clear();
        foreach (var station in stations)
        {
            var captured = station;
            var isFav = host.IsFavoriteStation(captured.StationUuid);
            var favoriteBtn = new Button
            {
                Content = isFav ? "♥" : "♡",
                Padding = new Thickness(9, 6),
                FontSize = 14,
                CornerRadius = new CornerRadius(999),
                Background = Brushes.Transparent,
                Foreground = isFav ? _palette.BrushAccent : _palette.BrushTextMuted,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(favoriteBtn, AppLanguage.T("收藏电台 / 取消收藏", "Favorite / unfavorite station"));
            favoriteBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _ = ToggleStationFavoriteAsync(captured);
            };

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { favoriteBtn }
            };
            if (editable)
            {
                var editBtn = new Button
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
                AutomationProperties.SetName(editBtn, AppLanguage.T("编辑电台", "Edit station"));
                editBtn.Click += (_, e) =>
                {
                    e.Handled = true;
                    OpenCustomStationSheet(captured);
                };
                actions.Children.Add(editBtn);
            }

            var title = new TextBlock
            {
                Text = captured.IsCustom ? $"★ {captured.Name}" : captured.Name,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = _palette.BrushTextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var sub = new TextBlock
            {
                Text = StationSubtitle(captured),
                FontSize = 11.5,
                Foreground = _palette.BrushTextMuted,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8,
                Children = { new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, sub } }, actions }
            };
            Grid.SetColumn((Control)grid.Children[0], 0);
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
                if (host.PlayRadioStation(captured, userConfigured: captured.IsCustom))
                    _overlay?.ShowToast(AppLanguage.T($"正在调台：{captured.Name}", $"Tuning to {captured.Name}"));
            };
            _radioList.Children.Add(card);
        }
    }

    private static string StationSubtitle(RadioStation station)
    {
        if (station.IsCustom)
            return station.StreamUrl;
        var meta = string.Join(" · ", new[] { station.DisplayCountryAndTags, station.DisplayQuality }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        return meta.Length == 0 ? AppLanguage.T("网络直播电台", "Live radio") : meta;
    }

    private async Task ToggleStationFavoriteAsync(RadioStation station)
    {
        if (_host is not { } host)
            return;
        await host.ToggleFavoriteStationAsync(station);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            var fav = host.IsFavoriteStation(station.StationUuid);
            _overlay?.ShowToast(fav
                ? AppLanguage.T("已收藏电台", "Station favorited")
                : AppLanguage.T("已取消收藏", "Removed from favorites"));
            if (_radioLoadedCategory == FavoriteCategory)
                _ = LoadRadioCategoryAsync(FavoriteCategory);
            else
                RenderRadioStations(_shownStations, _radioLoadedCategory == CustomCategory);
        });
    }

    private void OpenCustomStationSheet(RadioStation? editing)
    {
        if (_host is not { } host || _overlay is null)
            return;

        var nameBox = new TextBox
        {
            Text = editing?.Name ?? string.Empty,
            Watermark = AppLanguage.T("台名（留空自动识别）", "Station name (optional)"),
            CornerRadius = new CornerRadius(14)
        };
        var urlBox = new TextBox
        {
            Text = editing?.StreamUrl ?? string.Empty,
            Watermark = AppLanguage.T("直播流地址（https://...）", "Stream URL (https://...)"),
            CornerRadius = new CornerRadius(14)
        };
        var statusText = new TextBlock
        {
            FontSize = 12,
            Foreground = _palette.BrushTextMuted,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        string? unreachableUrl = null;
        var saveBtn = new Button
        {
            Content = editing is null ? AppLanguage.T("添加电台", "Add station") : AppLanguage.T("保存修改", "Save changes"),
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
        urlBox.TextChanged += (_, _) =>
        {
            unreachableUrl = null;
            saveBtn.Content = editing is null ? AppLanguage.T("添加电台", "Add station") : AppLanguage.T("保存修改", "Save changes");
        };

        saveBtn.Click += async (_, _) =>
        {
            var name = nameBox.Text?.Trim() ?? string.Empty;
            var url = urlBox.Text?.Trim() ?? string.Empty;
            var saveAnyway = unreachableUrl is not null && string.Equals(unreachableUrl, url, StringComparison.OrdinalIgnoreCase);

            saveBtn.IsEnabled = false;
            statusText.Text = AppLanguage.T("正在校验地址…", "Checking stream…");
            statusText.IsVisible = true;
            try
            {
                var result = await host.SaveCustomStationAsync(name, url, editing?.StationUuid, saveAnyway);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_host, host))
                        return;
                    saveBtn.IsEnabled = true;
                    switch (result.Outcome)
                    {
                        case StationSaveOutcome.NotHttps:
                            statusText.Text = AppLanguage.T("出于安全限制，仅支持 https:// 开头的直播流地址。", "Only https:// stream URLs are supported.");
                            return;
                        case StationSaveOutcome.Unreachable:
                            unreachableUrl = url;
                            saveBtn.Content = AppLanguage.T("仍然保存", "Save anyway");
                            statusText.Text = AppLanguage.T("当前连不上这个地址；如确认无误可再点「仍然保存」。", "Stream couldn't be reached. Tap “Save anyway” if you're sure.");
                            return;
                        case StationSaveOutcome.Duplicate:
                            statusText.Text = AppLanguage.T("已经添加过这个地址的电台。", "A station with this address already exists.");
                            return;
                        case StationSaveOutcome.NotFound:
                            _overlay.CloseSheet();
                            _ = LoadRadioCategoryAsync(CustomCategory);
                            return;
                    }

                    _overlay.CloseSheet();
                    _overlay.ShowToast(AppLanguage.T($"已保存电台：{result.Detail ?? (name.Length > 0 ? name : url)}", "Station saved"));
                    _ = LoadRadioCategoryAsync(CustomCategory);
                });
            }
            catch
            {
                Dispatcher.UIThread.Post(() =>
                {
                    saveBtn.IsEnabled = true;
                    statusText.Text = AppLanguage.T("保存失败，请检查地址后重试。", "Couldn't save station.");
                });
            }
        };

        var stack = new StackPanel { Spacing = 10, Children = { nameBox, urlBox, saveBtn, statusText } };

        if (editing is not null)
        {
            var deleteBtn = new Button
            {
                Content = AppLanguage.T("删除电台", "Delete station"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 11),
                FontSize = 13,
                Background = _palette.BrushGlassChip,
                Foreground = _palette.BrushDanger,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            deleteBtn.Click += (_, _) =>
            {
                _overlay.ShowConfirm(
                    AppLanguage.T("删除自定义电台", "Delete station"),
                    AppLanguage.T($"确定删除「{editing.Name}」吗？", $"Delete “{editing.Name}”?"),
                    AppLanguage.T("删除", "Delete"),
                    () => _ = DeleteCustomStationSafeAsync(host, editing.StationUuid));
            };
            stack.Children.Add(deleteBtn);
        }

        _overlay.ShowSheet(
            editing is null ? AppLanguage.T("添加自定义电台", "Add custom station") : AppLanguage.T("编辑自定义电台", "Edit station"),
            stack);
    }

    private async Task DeleteCustomStationSafeAsync(AndroidRadioHost host, string stationUuid)
    {
        try
        {
            await host.DeleteCustomStationAsync(stationUuid);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_host, host))
                    return;
                _overlay?.ShowToast(AppLanguage.T("已删除电台", "Station deleted"));
                _ = LoadRadioCategoryAsync(CustomCategory);
            });
        }
        catch
        {
            _overlay?.ShowToast(AppLanguage.T("删除失败，请重试", "Couldn't delete station"));
        }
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
        if (content is null && failure is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;
            if (failure is not null)
            {
                _overlay?.ShowToast(AppLanguage.T("播放列表导入失败", "Playlist import failed"));
                return;
            }
            var msg = imported == 0
                ? AppLanguage.T("没有可导入的新电台", "No new stations to import")
                : AppLanguage.T($"已导入 {imported} 个电台", $"Imported {imported} stations");
            _overlay?.ShowToast(msg);
            _ = LoadRadioCategoryAsync(CustomCategory);
        });
    }
}
