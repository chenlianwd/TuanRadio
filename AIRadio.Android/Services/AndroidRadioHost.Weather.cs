using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private readonly SemaphoreSlim _weatherGate = new(1, 1);

    // 天气只给 DJ 当背景（开台、串场和聊天里能聊到）：按设置里选的城市取，没选就按网络位置取，
    // 拿不到就不聊，也不提示。启动、回到前台和切换语言都会调用；上一次还没刷完就直接跳过这一次，服务里另有 30 分钟缓存。
    public async Task RefreshWeatherAsync(CancellationToken cancellationToken = default)
    {
        if (!await _weatherGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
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
}
