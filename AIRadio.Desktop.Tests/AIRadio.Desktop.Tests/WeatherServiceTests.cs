using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class WeatherServiceTests
{
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<string>> _routes;
        public List<string> Requests { get; } = new();

        public RoutingHandler(Dictionary<string, Func<string>> routes)
            => _routes = routes;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            lock (Requests)
            {
                Requests.Add(url);
            }

            var route = _routes.FirstOrDefault(kv => url.Contains(kv.Key, StringComparison.Ordinal));
            if (route.Key == null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{}")
                });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(route.Value())
            });
        }
    }

    [Fact]
    public async Task GetWeatherAsync_CityGeocodesThenFetchesForecast_AndCachesForRepeatCalls()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["geocoding-api.open-meteo.com/v1/search"] =
                () => "{\"results\":[{\"latitude\":31.23,\"longitude\":121.47,\"name\":\"上海\"}]}",
            ["api.open-meteo.com/v1/forecast"] =
                () => "{\"current\":{\"weather_code\":61,\"temperature_2m\":18.5}}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var weather = await service.GetWeatherAsync("上海", null, null, CancellationToken.None);
        var weatherAgain = await service.GetWeatherAsync("上海", null, null, CancellationToken.None);

        Assert.NotNull(weather);
        Assert.Equal(WeatherKind.Rain, weather.Kind);
        Assert.Equal(18.5, weather.TemperatureC);
        Assert.Equal("上海", weather.LocationName);
        // 第二次命中缓存：geocoding + forecast 各只请求一次
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(weather, weatherAgain);
    }

    [Fact]
    public async Task GetWeatherAsync_CoordinatesSkipGeocoding_AndUseCityAsDisplayName()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["api.open-meteo.com/v1/forecast"] =
                () => "{\"current\":{\"weather_code\":0,\"temperature_2m\":22.0}}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var weather = await service.GetWeatherAsync("成都", 30.6667, 104.0667, CancellationToken.None);

        Assert.NotNull(weather);
        Assert.Equal("成都", weather!.LocationName);
        Assert.Equal(WeatherKind.Sunny, weather.Kind);
        // 只有 forecast 一次请求：坐标直取不碰 geocoding
        Assert.Single(handler.Requests);
        Assert.Contains("latitude=30.6667", handler.Requests[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchPlacesAsync_ParsesCandidates_WithAdminAndCountry()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["geocoding-api.open-meteo.com/v1/search"] =
                () => "{\"results\":[" +
                      "{\"name\":\"成都\",\"admin1\":\"四川\",\"country\":\"中国\",\"latitude\":30.67,\"longitude\":104.07}," +
                      "{\"name\":\"成都\",\"admin1\":\"江西\",\"country\":\"中国\",\"latitude\":26.98,\"longitude\":114.21}]}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var places = await service.SearchPlacesAsync("成都", CancellationToken.None);

        Assert.NotNull(places);
        Assert.Equal(2, places!.Count);
        Assert.Equal("成都", places[0].Name);
        Assert.Equal("四川", places[0].Admin);
        Assert.Equal("中国", places[0].Country);
        Assert.Equal(30.67, places[0].Latitude);
        // 展示行：省, 国家
        Assert.Equal("四川, 中国", places[0].AdminLine);
        Assert.Equal("江西, 中国", places[1].AdminLine);
    }

    [Fact]
    public async Task SearchPlacesAndIpLocate_NormalizesTraditionalChinesePlaceNamesToSimplified()
    {
        AppLanguage.Apply("zh");
        try
        {
            var handler = new RoutingHandler(new Dictionary<string, Func<string>>
            {
                ["geocoding-api.open-meteo.com/v1/search"] =
                    () => "{\"results\":[" +
                          "{\"name\":\"臺北市\",\"admin1\":\"臺灣\",\"country\":\"中國\",\"latitude\":25.04,\"longitude\":121.56}," +
                          "{\"name\":\"廣州市\",\"admin1\":\"廣東省\",\"country\":\"中國\",\"latitude\":23.13,\"longitude\":113.26}," +
                          "{\"name\":\"無錫市\",\"admin1\":\"江蘇省\",\"country\":\"中國\",\"latitude\":31.49,\"longitude\":120.31}," +
                          "{\"name\":\"大連市\",\"admin1\":\"遼寧省\",\"country\":\"中國\",\"latitude\":38.91,\"longitude\":121.61}," +
                          "{\"name\":\"華盛頓\",\"admin1\":\"哥倫比亞特區\",\"country\":\"美國\",\"latitude\":38.90,\"longitude\":-77.04}," +
                          "{\"name\":\"孟買\",\"admin1\":\"馬哈拉施特拉邦\",\"country\":\"印度\",\"latitude\":19.08,\"longitude\":72.88}]}",
                ["ipwho.is/"] =
                    () => "{\"success\":true,\"latitude\":22.32,\"longitude\":114.17,\"city\":\"香港特別行政區\",\"region\":\"香港特別行政區\",\"country\":\"中國\"}",
            });
            using var client = new HttpClient(handler);
            var service = new WeatherService(client);

            var places = await service.SearchPlacesAsync("广州", CancellationToken.None);
            Assert.NotNull(places);
            Assert.Equal(6, places!.Count);
            Assert.Equal("台北市", places[0].Name);
            Assert.Equal("台湾, 中国", places[0].AdminLine);
            Assert.Equal("广州市", places[1].Name);
            Assert.Equal("广东省, 中国", places[1].AdminLine);
            Assert.Equal("无锡市", places[2].Name);
            Assert.Equal("江苏省, 中国", places[2].AdminLine);
            Assert.Equal("大连市", places[3].Name);
            Assert.Equal("辽宁省, 中国", places[3].AdminLine);
            Assert.Equal("华盛顿", places[4].Name);
            Assert.Equal("哥伦比亚特区, 美国", places[4].AdminLine);
            Assert.Equal("孟买", places[5].Name);
            Assert.Equal("马哈拉施特拉邦, 印度", places[5].AdminLine);

            var located = await service.LocateByIpAsync(CancellationToken.None);
            Assert.NotNull(located);
            Assert.Equal("香港特别行政区", located!.Name);
            Assert.Equal("香港特别行政区", located.Admin);
            Assert.Equal("中国", located.Country);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public async Task SearchPlacesAsync_NoMatch_ReturnsEmptyList_FailureReturnsNull()
    {
        var noMatch = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["geocoding-api.open-meteo.com/v1/search"] = () => "{\"results\":[]}",
        });
        using (var clientNoMatch = new HttpClient(noMatch))
        {
            var noMatchResult = await new WeatherService(clientNoMatch)
                .SearchPlacesAsync("不存在的城市xyz", CancellationToken.None);
            Assert.NotNull(noMatchResult);
            Assert.Empty(noMatchResult!);
        }

        // 未命中路由 → 404 → EnsureSuccessStatusCode 抛 → 网络失败语义 null
        var failed = new RoutingHandler(new Dictionary<string, Func<string>>());
        using (var clientFailed = new HttpClient(failed))
        {
            Assert.Null(await new WeatherService(clientFailed)
                .SearchPlacesAsync("成都", CancellationToken.None));
        }
    }

    [Fact]
    public async Task LocateByIpAsync_ReturnsPlaceWithAdmin()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["ip-api.com/json"] =
                () => "{\"status\":\"success\",\"lat\":30.66,\"lon\":104.06,\"city\":\"成都\",\"regionName\":\"四川\",\"country\":\"China\"}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var place = await service.LocateByIpAsync(CancellationToken.None);

        Assert.NotNull(place);
        Assert.Equal("成都", place!.Name);
        Assert.Equal("四川", place.Admin);
        Assert.Equal(30.66, place.Latitude);
        Assert.Equal(104.06, place.Longitude);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocateByIpAsync_FallsBackToHttpsProviderWhenIpApiDoesNotDeliver(bool ipApiReportsFailure)
    {
        // Android 关闭了明文流量，ip-api 在那边要么连不上、要么定位不到：退到支持 HTTPS 的另一家
        var routes = new Dictionary<string, Func<string>>
        {
            ["ipwho.is/"] =
                () => "{\"success\":true,\"latitude\":30.67,\"longitude\":104.07,\"city\":\"成都\",\"region\":\"四川\",\"country\":\"中国\"}",
        };
        if (ipApiReportsFailure)
            routes["ip-api.com/json"] = () => "{\"status\":\"fail\",\"message\":\"private range\"}";
        var handler = new RoutingHandler(routes);
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var place = await service.LocateByIpAsync(CancellationToken.None);

        Assert.NotNull(place);
        Assert.Equal("成都", place!.Name);
        Assert.Equal("四川", place.Admin);
        Assert.Equal(30.67, place.Latitude);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task LocateByIpAsync_IpApiStillComesFirst()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["ip-api.com/json"] =
                () => "{\"status\":\"success\",\"lat\":30.66,\"lon\":104.06,\"city\":\"成都\",\"regionName\":\"四川\",\"country\":\"China\"}",
            ["ipwho.is/"] =
                () => "{\"success\":true,\"latitude\":1,\"longitude\":1,\"city\":\"别处\"}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var place = await service.LocateByIpAsync(CancellationToken.None);

        Assert.Equal("成都", place!.Name);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LocateByIpAsync_FallbackFollowsInterfaceLanguage()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["ipwho.is/"] = () => "{\"success\":true,\"latitude\":30.67,\"longitude\":104.07,\"city\":\"Chengdu\"}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        AppLanguage.Apply("en");
        try
        {
            Assert.NotNull(await service.LocateByIpAsync(CancellationToken.None));
            AppLanguage.Apply("zh");
            Assert.NotNull(await service.LocateByIpAsync(CancellationToken.None));
        }
        finally
        {
            AppLanguage.Apply("zh");
        }

        // 每轮两个请求：先试 ip-api（未配路由、必然失败），再走另一家；只看后者的语言参数
        Assert.Equal(4, handler.Requests.Count);
        Assert.DoesNotContain("lang=", handler.Requests[1]);
        Assert.Contains("lang=zh-CN", handler.Requests[3]);
    }

    [Fact]
    public async Task LocateByIpAsync_FallbackRejectsUnsuccessfulAnswer()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["ipwho.is/"] = () => "{\"success\":false,\"message\":\"ratelimited\"}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        Assert.Null(await service.LocateByIpAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetWeatherAsync_EmptyCityLocatesByIp()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["ip-api.com/json"] =
                () => "{\"status\":\"success\",\"lat\":39.9,\"lon\":116.4,\"city\":\"北京\"}",
            ["api.open-meteo.com/v1/forecast"] =
                () => "{\"current\":{\"weather_code\":0,\"temperature_2m\":25.1}}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var weather = await service.GetWeatherAsync(null, null, null, CancellationToken.None);

        Assert.NotNull(weather);
        Assert.Equal(WeatherKind.Sunny, weather.Kind);
        Assert.Equal("北京", weather.LocationName);
    }

    [Fact]
    public async Task GetWeatherAsync_IpLocationFails_ReturnsNullWithoutThrowing()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["ip-api.com/json"] = () => "{\"status\":\"fail\"}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        var weather = await service.GetWeatherAsync("  ", null, null, CancellationToken.None);

        Assert.Null(weather);
    }

    [Fact]
    public async Task GetWeatherAsync_UnknownCity_ReturnsNull()
    {
        var handler = new RoutingHandler(new Dictionary<string, Func<string>>
        {
            ["geocoding-api.open-meteo.com/v1/search"] = () => "{\"results\":[]}",
        });
        using var client = new HttpClient(handler);
        var service = new WeatherService(client);

        Assert.Null(await service.GetWeatherAsync("不存在的城市xyz", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task GetWeatherAsync_CacheKeyIsolatesLanguages_ReQueriesOnLanguageChange()
    {
        AppLanguage.Apply("zh");
        try
        {
            var handler = new RoutingHandler(new Dictionary<string, Func<string>>
            {
                ["geocoding-api.open-meteo.com/v1/search"] = () => AppLanguage.Current == "en"
                    ? "{\"results\":[{\"name\":\"Chengdu\",\"latitude\":30.67,\"longitude\":104.07}]}"
                    : "{\"results\":[{\"name\":\"成都\",\"latitude\":30.67,\"longitude\":104.07}]}",
                ["api.open-meteo.com/v1/forecast"] =
                    () => "{\"current\":{\"weather_code\":2,\"temperature_2m\":18.0}}",
            });
            using var client = new HttpClient(handler);
            var service = new WeatherService(client);

            var zhWeather = await service.GetWeatherAsync("成都", null, null, CancellationToken.None);
            Assert.NotNull(zhWeather);
            Assert.Equal("成都", zhWeather.LocationName);
            Assert.Equal(2, handler.Requests.Count);

            AppLanguage.Apply("en");
            var enWeather = await service.GetWeatherAsync("Chengdu", null, null, CancellationToken.None);
            Assert.NotNull(enWeather);
            Assert.Equal("Chengdu", enWeather.LocationName);
            Assert.Equal(4, handler.Requests.Count);

            // 同城市同坐标在 en 下再次请求也必须与 zh 缓存键隔离
            var enCoords = await service.GetWeatherAsync("Chengdu", 30.67, 104.07, CancellationToken.None);
            Assert.NotNull(enCoords);
            Assert.Equal("Chengdu", enCoords.LocationName);
            AppLanguage.Apply("zh");
            var zhCoords = await service.GetWeatherAsync("成都", 30.67, 104.07, CancellationToken.None);
            Assert.NotNull(zhCoords);
            Assert.Equal("成都", zhCoords.LocationName);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public async Task GetWeatherAsync_CoordsWithEmptyCity_UsesLocalizedCurrentLocationFallback()
    {
        AppLanguage.Apply("en");
        try
        {
            var handler = new RoutingHandler(new Dictionary<string, Func<string>>
            {
                ["api.open-meteo.com/v1/forecast"] =
                    () => "{\"current\":{\"weather_code\":0,\"temperature_2m\":20.0}}",
            });
            using var client = new HttpClient(handler);
            var service = new WeatherService(client);

            var enWeather = await service.GetWeatherAsync("  ", 30.67, 104.07, CancellationToken.None);
            Assert.NotNull(enWeather);
            Assert.Equal("Current location", enWeather.LocationName);

            AppLanguage.Apply("zh");
            var zhWeather = await service.GetWeatherAsync("  ", 30.67, 104.07, CancellationToken.None);
            Assert.NotNull(zhWeather);
            Assert.Equal("当前位置", zhWeather.LocationName);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public async Task LocateByIpAsync_SendsLanguageQueryParam()
    {
        AppLanguage.Apply("en");
        try
        {
            var handler = new RoutingHandler(new Dictionary<string, Func<string>>
            {
                ["ip-api.com/json"] =
                    () => "{\"status\":\"success\",\"lat\":30.67,\"lon\":104.07,\"city\":\"Chengdu\",\"regionName\":\"Sichuan\",\"country\":\"China\"}",
            });
            using var client = new HttpClient(handler);
            var service = new WeatherService(client);

            var enPlace = await service.LocateByIpAsync(CancellationToken.None);
            Assert.NotNull(enPlace);
            Assert.Contains("lang=en", handler.Requests[0]);

            AppLanguage.Apply("zh");
            var zhPlace = await service.LocateByIpAsync(CancellationToken.None);
            Assert.NotNull(zhPlace);
            Assert.Contains("lang=zh-CN", handler.Requests[1]);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public async Task SearchPlacesAsync_ChineseQueryInEnglishMode_FallsBackToZhAndResolvesViaGet()
    {
        AppLanguage.Apply("en");
        try
        {
            using var client = new HttpClient(new LambdaHandler(url =>
            {
                if (url.Contains("v1/search") && url.Contains("language=en"))
                    return "{\"generationtime_ms\":0.15}";
                if (url.Contains("v1/search") && url.Contains("language=zh"))
                    return "{\"results\":[{\"id\":1815286,\"name\":\"成都\",\"latitude\":30.66667,\"longitude\":104.06667,\"admin1\":\"四川\",\"country\":\"中国\"}]}";
                if (url.Contains("v1/get") && url.Contains("id=1815286") && url.Contains("language=en"))
                    return "{\"id\":1815286,\"name\":\"Chengdu\",\"latitude\":30.66667,\"longitude\":104.06667,\"admin1\":\"Sichuan\",\"country\":\"China\"}";
                return "{}";
            }));
            var service = new WeatherService(client);

            var places = await service.SearchPlacesAsync("成都", CancellationToken.None);

            Assert.NotNull(places);
            var place = Assert.Single(places);
            Assert.Equal("Chengdu", place.Name);
            Assert.Equal("Sichuan", place.Admin);
            Assert.Equal("China", place.Country);
            Assert.Equal(30.66667, place.Latitude, 4);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public async Task GetWeatherAsync_SameCoordsDifferentCityName_DoesNotReturnStaleCachedName()
    {
        AppLanguage.Apply("en");
        try
        {
            var handler = new RoutingHandler(new Dictionary<string, Func<string>>
            {
                ["api.open-meteo.com/v1/forecast"] =
                    () => "{\"current\":{\"weather_code\":3,\"temperature_2m\":17.0}}",
            });
            using var client = new HttpClient(handler);
            var service = new WeatherService(client);

            var initial = await service.GetWeatherAsync("成都", 30.67, 104.07, CancellationToken.None);
            Assert.NotNull(initial);
            Assert.Equal("成都", initial.LocationName);

            var relocalized = await service.GetWeatherAsync("Chengdu", 30.67, 104.07, CancellationToken.None);
            Assert.NotNull(relocalized);
            Assert.Equal("Chengdu", relocalized.LocationName);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    private sealed class LambdaHandler : HttpMessageHandler
    {
        private readonly Func<string, string> _respond;
        public LambdaHandler(Func<string, string> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = _respond(request.RequestUri?.AbsoluteUri ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }
    }

    [Theory]
    [InlineData(0, WeatherKind.Sunny)]
    [InlineData(2, WeatherKind.Cloudy)]
    [InlineData(3, WeatherKind.Overcast)]
    [InlineData(45, WeatherKind.Fog)]
    [InlineData(61, WeatherKind.Rain)]
    [InlineData(80, WeatherKind.Rain)]
    [InlineData(73, WeatherKind.Snow)]
    [InlineData(86, WeatherKind.Snow)]
    [InlineData(95, WeatherKind.Thunder)]
    [InlineData(42, WeatherKind.Unknown)]
    public void MapKind_WmoCodes(int code, WeatherKind expected)
        => Assert.Equal(expected, WeatherService.MapKind(code));
}

public class WeatherViewModelTests
{
    private sealed class FakeWeatherService : IWeatherService
    {
        public WeatherInfo? Result { get; set; }

        public Task<WeatherInfo?> GetWeatherAsync(string? city, double? latitude, double? longitude, CancellationToken cancellationToken)
            => Task.FromResult(Result);

        public Task<System.Collections.Generic.IReadOnlyList<GeoPlace>?> SearchPlacesAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<System.Collections.Generic.IReadOnlyList<GeoPlace>?>(null);

        public Task<GeoPlace?> LocateByIpAsync(CancellationToken cancellationToken)
            => Task.FromResult<GeoPlace?>(null);
    }

    [Fact]
    public async Task RefreshWeather_WithResult_ShowsGlyphAndTooltip()
    {
        var weather = new FakeWeatherService
        {
            Result = new WeatherInfo(WeatherKind.Snow, -3.4, "哈尔滨")
        };
        using var vm = new WeatherViewModel(weather, ImmediateScheduler.Instance);

        await vm.RefreshWeatherAsync("哈尔滨");

        Assert.True(vm.IsWeatherVisible);
        Assert.Equal("❄", vm.WeatherGlyph);
        Assert.Equal(AppLanguage.T("雪 -3°C", "Snow -3°C"), vm.WeatherCompactText);
        Assert.Contains("哈尔滨", vm.WeatherTooltip);
        Assert.Contains("雪", vm.WeatherTooltip);
        Assert.Contains("-3°C", vm.WeatherTooltip);
        // 设置页回显与 Tooltip 同源
        Assert.Equal(vm.WeatherTooltip, vm.WeatherSummary);
    }

    [Fact]
    public async Task RefreshWeather_WithoutResult_HidesIconAndShowsPlaceholderSummary()
    {
        var weather = new FakeWeatherService { Result = null };
        using var vm = new WeatherViewModel(weather, ImmediateScheduler.Instance);

        await vm.RefreshWeatherAsync(null);

        Assert.False(vm.IsWeatherVisible);
        Assert.Equal(string.Empty, vm.WeatherGlyph);
        Assert.Equal(string.Empty, vm.WeatherCompactText);
        Assert.Equal(string.Empty, vm.WeatherTooltip);
        Assert.Equal(AppLanguage.T("暂未获取", "Not fetched yet"), vm.WeatherSummary);
    }

    [Fact]
    public async Task RefreshWeather_NaNTemperature_OmitsTemperatureInCompactTextAndTooltip()
    {
        var weather = new FakeWeatherService
        {
            Result = new WeatherInfo(WeatherKind.Sunny, double.NaN, "上海")
        };
        using var vm = new WeatherViewModel(weather, ImmediateScheduler.Instance);

        await vm.RefreshWeatherAsync("上海");

        Assert.True(vm.IsWeatherVisible);
        Assert.Equal("☀", vm.WeatherGlyph);
        Assert.Equal(AppLanguage.T("晴", "Clear"), vm.WeatherCompactText);
        Assert.DoesNotContain("NaN", vm.WeatherCompactText);
        Assert.DoesNotContain("°C", vm.WeatherCompactText);
        Assert.DoesNotContain("NaN", vm.WeatherTooltip);
        Assert.DoesNotContain("°C", vm.WeatherTooltip);
    }

    [Fact]
    public async Task RebuildTooltips_UpdatesCompactTextAndTooltipForLanguageSwitch()
    {
        var originalLanguage = AppLanguage.Current;
        AppLanguage.Apply("zh");
        try
        {
            var weather = new FakeWeatherService
            {
                Result = new WeatherInfo(WeatherKind.Cloudy, 22.1, "成都")
            };
            using var vm = new WeatherViewModel(weather, ImmediateScheduler.Instance);

            await vm.RefreshWeatherAsync("成都");
            Assert.Equal("多云 22°C", vm.WeatherCompactText);
            Assert.Equal("成都 · 多云 22°C", vm.WeatherTooltip);

            AppLanguage.Apply("en");
            vm.RebuildTooltips();

            Assert.Equal("Partly cloudy 22°C", vm.WeatherCompactText);
            Assert.Equal("成都 · Partly cloudy 22°C", vm.WeatherTooltip);
        }
        finally
        {
            AppLanguage.Apply(originalLanguage);
        }
    }
}
