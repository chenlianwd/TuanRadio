using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private readonly SemaphoreSlim _weatherGate = new(1, 1);

    // 天气只给 DJ 当背景（开台、串场和聊天里能聊到）：按设置里选的城市取，没选就按网络位置取，
    // 拿不到就不聊，也不提示。启动、回到前台和切换语言都会调用；同一时间只刷一次，服务里另有 30 分钟缓存。
    public Task RefreshWeatherAsync(CancellationToken cancellationToken = default)
        => RefreshWeatherCoreAsync(waitForRunningRefresh: false, cancellationToken);

    private async Task RefreshWeatherCoreAsync(bool waitForRunningRefresh, CancellationToken cancellationToken)
    {
        if (!await _weatherGate.WaitAsync(waitForRunningRefresh ? -1 : 0, cancellationToken).ConfigureAwait(false))
            return;
        try
        {
            var settings = SettingsStore.Current;
            CurrentWeather = await Weather.GetWeatherAsync(
                settings.WeatherCity, settings.WeatherLatitude, settings.WeatherLongitude, cancellationToken).ConfigureAwait(false);
            Dj.UpdateWeatherSnapshot(CurrentWeather);
            AppendLog(CurrentWeather is null
                ? "Weather: unavailable"
                : $"Weather: {CurrentWeather.Kind} {CurrentWeather.TemperatureC:0}C {CurrentWeather.LocationName}");
        }
        finally
        {
            _weatherGate.Release();
        }
    }

    public Task<IReadOnlyList<GeoPlace>?> SearchWeatherPlacesAsync(string query, CancellationToken cancellationToken = default)
        => Weather.SearchPlacesAsync(query, cancellationToken);

    // 选定 DJ 聊天气用的城市（传 null 恢复按网络位置），记进设置后立刻按新城市刷新
    public async Task SetWeatherPlaceAsync(GeoPlace? place, CancellationToken cancellationToken = default)
    {
        var settings = SettingsStore.Current;
        settings.WeatherCity = place?.Name;
        settings.WeatherLatitude = place?.Latitude;
        settings.WeatherLongitude = place?.Longitude;
        await SettingsStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        await RefreshWeatherCoreAsync(waitForRunningRefresh: true, cancellationToken).ConfigureAwait(false);
        NotifyUpdated();
    }

    // 设置页显示的城市：选了城市显示城市名，没选显示自动定位，定位到的地名跟在后面
    public string WeatherPlaceText
    {
        get
        {
            if (SettingsStore.Current.WeatherCity is { Length: > 0 } city)
                return city;
            var located = CurrentWeather?.LocationName;
            return string.IsNullOrWhiteSpace(located)
                ? AppLanguage.T("自动定位", "Auto")
                : AppLanguage.T($"自动定位（{located}）", $"Auto ({located})");
        }
    }
}
