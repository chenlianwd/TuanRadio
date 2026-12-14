using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>设置页的天气卡片：DJ 聊天气用的城市，搜索后点选，可以恢复自动定位。</summary>
public sealed partial class SettingsTabView
{
    private readonly Border _weatherCard;
    private readonly TextBlock _weatherPlaceText = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _weatherSearchBox = new();
    private readonly TextBlock _weatherStatusText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel _weatherResultsWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
    private Button _weatherAutoBtn = null!;
    private int _weatherSearchVersion;

    private Border BuildWeatherCard()
    {
        _weatherAutoBtn = MakeButton(() => AppLanguage.T("恢复自动定位", "Use auto location"), () =>
        {
            if (_host is { } host)
                _ = host.SetWeatherPlaceAsync(null);
        });
        var searchBtn = MakeButton(() => AppLanguage.T("搜索城市", "Search"), () => _ = SearchWeatherPlacesAsync());
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _weatherSearchBox, searchBtn } };
        Grid.SetColumn(_weatherSearchBox, 0);
        Grid.SetColumn(searchBtn, 1);
        return WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("DJ 聊天气用的天气", "Weather the DJ talks about")),
                MakeNote(() => AppLanguage.T(
                    "DJ 会在开台、串场和聊天里聊到天气。默认按网络位置估计，估计不准时可以在这里指定城市。",
                    "The DJ mentions the weather when opening up, between songs and in chat. By default it's estimated from your network location. Pick a city here if that's off.")),
                _weatherPlaceText,
                _weatherAutoBtn,
                searchRow,
                _weatherStatusText,
                _weatherResultsWrap
            }
        });
    }

    // 搜到的城市是候选，点选后才生效。结果与提示留在卡片里，宿主的例行刷新不改它们
    private async Task SearchWeatherPlacesAsync()
    {
        if (_host is not { } host)
            return;
        var query = _weatherSearchBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query))
            return;

        var version = ++_weatherSearchVersion;
        _weatherResultsWrap.Children.Clear();
        _weatherStatusText.Text = AppLanguage.T("正在搜索城市…", "Searching…");
        var places = await host.SearchWeatherPlacesAsync(query);
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _weatherSearchVersion || !ReferenceEquals(_host, host))
                return;

            if (places is null)
                _weatherStatusText.Text = AppLanguage.T("城市搜索失败，请检查网络后重试。", "Couldn't search cities. Check the network and try again.");
            else if (places.Count == 0)
                _weatherStatusText.Text = AppLanguage.T("没有找到这个城市，换个写法试试。", "No matching city. Try another spelling.");
            else
                _weatherStatusText.Text = AppLanguage.T("点选一个城市：", "Tap a city:");
            foreach (var place in places ?? Array.Empty<GeoPlace>())
            {
                var captured = place;
                _weatherResultsWrap.Children.Add(MakeChip(
                    string.IsNullOrWhiteSpace(captured.AdminLine) ? captured.Name : $"{captured.Name} · {captured.AdminLine}",
                    selected: false,
                    () =>
                    {
                        if (_host is { } current)
                            _ = SelectWeatherPlaceAsync(current, captured);
                    }));
            }
        });
    }

    private async Task SelectWeatherPlaceAsync(AndroidRadioHost host, GeoPlace place)
    {
        _weatherSearchVersion++;
        _weatherResultsWrap.Children.Clear();
        _weatherStatusText.Text = string.Empty;
        await host.SetWeatherPlaceAsync(place);
        if (ReferenceEquals(_host, host))
            Dispatcher.UIThread.Post(Refresh);
    }
}
