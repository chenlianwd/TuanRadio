using System.Net;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.NativeProviders.Contracts;
using Moq;

namespace AIRadio.Core.Tests.Android;

// 发现页电台与播客两个子页背后的宿主入口：自定义电台的探测保存、收藏、播放列表导入、流派，
// 退订与 OPML 导入导出。取流地址一律要过协议策略（只收 HTTPS）
public sealed class AndroidRadioHostStationsPodcastsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-Stations-");
    private readonly HttpClient _client = new(new NotFoundHandler());

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private AndroidRadioHost Create()
        => new(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);

    private static RadioStation Station(string uuid, string name, string url = "https://radio.example/stream")
        => new() { StationUuid = uuid, Name = name, StreamUrl = url };

    // 添加自定义电台：非 HTTPS 不收；探测不通不保存，听众坚持时可以跳过探测；
    // 探测通过带着台名、编码与码率回来；地址重复不算成功
    [Fact]
    public async Task CustomStation_ProbesBeforeSavingAndAllowsOverride()
    {
        using var host = Create();
        await host.Ready;

        Assert.Equal(StationSaveOutcome.NotHttps, (await host.SaveCustomStationAsync("台", "http://example.com/a.mp3")).Outcome);

        host.StationProbeMock.Setup(probe => probe.ProbeAsync("https://example.com/a.mp3", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StreamProbeResult(false, null, null, null, null, false, "timeout"));
        var unreachable = await host.SaveCustomStationAsync("台", "https://example.com/a.mp3");
        Assert.Equal(StationSaveOutcome.Unreachable, unreachable.Outcome);
        Assert.Equal("timeout", unreachable.Detail);
        Assert.Empty(await host.CustomRadio.LoadStationsAsync());

        var forced = await host.SaveCustomStationAsync("台", "https://example.com/a.mp3", skipProbe: true);
        Assert.Equal(StationSaveOutcome.Saved, forced.Outcome);

        host.StationProbeMock.Setup(probe => probe.ProbeAsync("https://example.com/b.mp3", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StreamProbeResult(true, "Jazz FM", "AAC", 128, "jazz", false, null));
        var saved = await host.SaveCustomStationAsync(string.Empty, "https://example.com/b.mp3");
        Assert.Equal(StationSaveOutcome.Saved, saved.Outcome);
        Assert.Equal("Jazz FM · AAC · 128 kbps", saved.Detail);
        Assert.False(saved.LooksLikeFile);

        var stations = await host.CustomRadio.LoadStationsAsync();
        // 最近添加的排在最前
        Assert.Equal(new[] { "https://example.com/b.mp3", "https://example.com/a.mp3" }, stations.Select(station => station.StreamUrl));
        // 没填台名时用探测到的台名；填了就用填的。探测到的编码与码率一起存下
        Assert.Equal("Jazz FM", stations[0].Name);
        Assert.Equal("AAC", stations[0].Codec);
        Assert.Equal(128, stations[0].Bitrate);
        Assert.Equal("台", stations[1].Name);
        Assert.True(stations.All(station => station.IsCustom));

        Assert.Equal(StationSaveOutcome.Duplicate,
            (await host.SaveCustomStationAsync("再来", "https://example.com/b.mp3", skipProbe: true)).Outcome);

        // 修改时编号不变；跳过探测的话编码与码率沿用原先记下的
        var edited = await host.SaveCustomStationAsync("改名", "https://example.com/b.mp3", existingUuid: stations[0].StationUuid, skipProbe: true);
        Assert.Equal(StationSaveOutcome.Saved, edited.Outcome);
        Assert.Equal(StationSaveOutcome.Duplicate, (await host.SaveCustomStationAsync(
            "改成别人的地址", "https://example.com/a.mp3/", existingUuid: stations[0].StationUuid, skipProbe: true)).Outcome);
        var after = await host.CustomRadio.LoadStationsAsync();
        Assert.Equal(new[] { stations[0].StationUuid, stations[1].StationUuid }, after.Select(station => station.StationUuid));
        Assert.Equal("改名", after[0].Name);
        Assert.Equal("AAC", after[0].Codec);
        Assert.Equal(128, after[0].Bitrate);
    }

    // 修改自定义电台不改编号；删掉后收藏里的那一条也跟着撤，重启后都不再出现
    [Fact]
    public async Task CustomStation_EditKeepsIdentityAndDeleteRemovesFavorite()
    {
        string uuid;
        using (var host = Create())
        {
            await host.Ready;
            Assert.Equal(StationSaveOutcome.Saved,
                (await host.SaveCustomStationAsync("旧名", "https://example.com/a.mp3", skipProbe: true)).Outcome);
            uuid = (await host.CustomRadio.LoadStationsAsync())[0].StationUuid;
            Assert.True(await host.ToggleFavoriteStationAsync(Station(uuid, "旧名", "https://example.com/a.mp3")));

            // 要改的那台已经不在了：不去探测，直接回「没找到」
            host.StationProbeMock.Setup(probe => probe.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("must not probe"));
            Assert.Equal(StationSaveOutcome.NotFound,
                (await host.SaveCustomStationAsync("x", "https://example.com/c.mp3", existingUuid: "custom-nope")).Outcome);

            host.StationProbeMock.Setup(probe => probe.ProbeAsync("https://example.com/a.mp3", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StreamProbeResult(true, null, null, null, null, true, null));
            var edited = await host.SaveCustomStationAsync("新名", "https://example.com/a.mp3", existingUuid: uuid);
            Assert.Equal(StationSaveOutcome.Saved, edited.Outcome);
            Assert.True(edited.LooksLikeFile);
        }

        using (var reloaded = Create())
        {
            await reloaded.Ready;
            // 电台收藏是在后台读的，Ready 不等它：读完再查，不然查到的是「还没收藏」
            await reloaded.StationFavoritesReady;
            var only = Assert.Single(await reloaded.CustomRadio.LoadStationsAsync());
            Assert.Equal(uuid, only.StationUuid);
            Assert.Equal("新名", only.Name);
            Assert.True(reloaded.IsFavoriteStation(uuid));

            Assert.True(await reloaded.DeleteCustomStationAsync(uuid));
            Assert.False(await reloaded.DeleteCustomStationAsync(uuid));
            Assert.False(reloaded.IsFavoriteStation(uuid));
        }

        using var last = Create();
        await last.Ready;
        await last.StationFavoritesReady;
        Assert.False(last.IsFavoriteStation(uuid));
        Assert.Empty(await last.CustomRadio.LoadStationsAsync());
    }

    // 电台收藏：非 HTTPS 的不收，再点一次取消，最近收藏的排最前，重启后读得回来
    [Fact]
    public async Task StationFavorites_ToggleNewestFirstAndReload()
    {
        using (var host = Create())
        {
            await host.Ready;
            Assert.False(await host.ToggleFavoriteStationAsync(Station("x", "X", "http://radio.example/stream")));
            Assert.True(await host.ToggleFavoriteStationAsync(Station("1", "A")));
            Assert.True(await host.ToggleFavoriteStationAsync(Station("2", "B")));
            Assert.Equal(new[] { "2", "1" }, host.GetFavoriteStations().Select(station => station.StationUuid));
            Assert.True(host.IsFavoriteStation("1"));

            Assert.False(await host.ToggleFavoriteStationAsync(Station("2", "B")));
            Assert.False(host.IsFavoriteStation("2"));
            Assert.Equal("A", Assert.Single(host.GetFavoriteStations()).Name);
        }

        using var reloaded = Create();
        await reloaded.StationFavoritesReady;
        Assert.Equal("A", Assert.Single(reloaded.GetFavoriteStations()).Name);
    }

    // 导入播放列表：只收 HTTPS，非 HTTPS、文件里重复的都计入没导入的个数
    [Fact]
    public async Task StationPlaylist_ImportsHttpsOnly()
    {
        const string m3u = "#EXTM3U\n#EXTINF:-1,Jazz\nhttps://example.com/jazz\n#EXTINF:-1,Plain\nhttp://example.com/plain\n#EXTINF:-1,Again\nhttps://example.com/jazz\n";
        using var host = Create();
        await host.Ready;

        var result = await host.ImportStationPlaylistAsync(m3u);
        Assert.Equal(1, result.Imported);
        Assert.Equal(2, result.Skipped);

        var only = Assert.Single(await host.CustomRadio.LoadStationsAsync());
        Assert.Equal("Jazz", only.Name);
        Assert.Equal("https://example.com/jazz", only.StreamUrl);

        // 已经导入过的再导一次：这一条也算没导入
        var again = await host.ImportStationPlaylistAsync(m3u);
        Assert.Equal(0, again.Imported);
        Assert.Equal(3, again.Skipped);
    }

    // 按流派取电台只留 HTTPS 的；接口出错时按没有处理
    [Fact]
    public async Task StationCategory_KeepsHttpsOnlyAndSwallowsFailures()
    {
        using var host = Create();
        await host.Ready;
        host.RadioBrowserMock.Setup(browser => browser.GetStationsByCategoryAsync("jazz", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<RadioStation>
            {
                Station("1", "A", "https://example.com/a"),
                Station("2", "B", "http://example.com/b"),
                Station("3", "C", "https://example.com/c")
            });

        var stations = await host.LoadStationCategoryAsync("jazz");
        Assert.Equal(new[] { "https://example.com/a", "https://example.com/c" }, stations.Select(station => station.StreamUrl));

        // 再多也只留三十个
        host.RadioBrowserMock.Setup(browser => browser.GetStationsByCategoryAsync("top", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 40).Select(i => Station(i.ToString(), i.ToString())).ToList());
        Assert.Equal(30, (await host.LoadStationCategoryAsync("top")).Count);

        host.RadioBrowserMock.Setup(browser => browser.GetStationsByCategoryAsync("news", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException());
        Assert.Empty(await host.LoadStationCategoryAsync("news"));
    }

    // 搜电台与流派一样只留 HTTPS 的，最多十五个；接口出错时按没搜到处理
    [Fact]
    public async Task StationSearch_KeepsHttpsOnlyAndSwallowsFailures()
    {
        using var host = Create();
        await host.Ready;
        host.RadioBrowserMock.Setup(browser => browser.SearchStationsAsync("jazz", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 20)
                .Select(i => Station(i.ToString(), i.ToString(), i % 2 == 0 ? "https://example.com/a" : "http://example.com/b"))
                .ToList());

        var stations = await host.SearchRadioStationsAsync("jazz");
        Assert.Equal(10, stations.Count);
        Assert.All(stations, station => Assert.StartsWith("https://", station.StreamUrl));

        // 再多也只留十五个
        host.RadioBrowserMock.Setup(browser => browser.SearchStationsAsync("top", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 30).Select(i => Station(i.ToString(), i.ToString())).ToList());
        Assert.Equal(15, (await host.SearchRadioStationsAsync("top")).Count);

        host.RadioBrowserMock.Setup(browser => browser.SearchStationsAsync("news", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException());
        Assert.Empty(await host.SearchRadioStationsAsync("news"));
    }

    // 退订只删这一条订阅，重启后不再出现（首次启动自带的精选订阅不受影响）；没订阅过的退不掉
    [Fact]
    public async Task Podcast_UnsubscribeRemovesFeedAcrossRestart()
    {
        var feed = new PodcastFeed { FeedId = "custom-x", Title = "X", RssUrl = "https://example.com/x.xml" };
        using (var host = Create())
        {
            await host.Ready;
            Assert.True(await host.Podcasts.AddOrUpdateFeedAsync(feed));
            Assert.Contains(await host.Podcasts.LoadFeedsAsync(), item => item.RssUrl == feed.RssUrl);
            Assert.False(await host.UnsubscribePodcastAsync("https://example.com/none.xml"));
            Assert.True(await host.UnsubscribePodcastAsync(feed.RssUrl));
        }

        using var reloaded = Create();
        await reloaded.Ready;
        Assert.DoesNotContain(await reloaded.Podcasts.LoadFeedsAsync(), item => item.RssUrl == feed.RssUrl);
    }

    // OPML 导入：只收 HTTPS，已经订阅过的算重复，地址不合规的算拦截，解析不了时带回原因；
    // 导出带得走全部订阅（首次启动自带精选订阅，所以一开始就有可导出的内容。
    // 文件里重复的地址由解析器自己去掉，不计数）
    [Fact]
    public async Task PodcastOpml_ImportsHttpsOnlyAndExportsAll()
    {
        const string opml =
            """<?xml version="1.0" encoding="UTF-8"?><opml version="2.0"><head><title>Subs</title></head><body><outline text="A" type="rss" xmlUrl="https://example.com/a.xml"/><outline text="B" type="rss" xmlUrl="http://example.com/b.xml"/><outline text="C" type="rss" xmlUrl="https://example.com/a.xml"/><outline text="D" type="rss" xmlUrl="https://example.com/d.xml"/><outline text="E" type="rss" xmlUrl="ftp://example.com/e.xml"/></body></opml>""";
        using var host = Create();
        await host.Ready;
        Assert.NotNull(await host.ExportPodcastOpmlAsync());

        Assert.True(await host.Podcasts.AddOrUpdateFeedAsync(
            new PodcastFeed { FeedId = "custom-d", Title = "D", RssUrl = "https://example.com/d.xml" }));
        var result = await host.ImportPodcastOpmlAsync(opml);
        Assert.Null(result.Error);
        Assert.Equal(1, result.Imported);
        // D 已经订阅过
        Assert.Equal(1, result.Duplicates);
        // B 是 http，E 的协议解析器不收
        Assert.Equal(2, result.Blocked);

        var export = await host.ExportPodcastOpmlAsync();
        Assert.NotNull(export);
        Assert.Contains("https://example.com/a.xml", export);
        Assert.Contains("https://example.com/d.xml", export);
        Assert.DoesNotContain("http://example.com/b.xml", export);

        Assert.NotNull((await host.ImportPodcastOpmlAsync("<opml")).Error);
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class MemoryStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _data = [];
        public Task<string?> GetApiKeyAsync(string service) => Task.FromResult(_data.GetValueOrDefault(service));
        public Task SaveApiKeyAsync(string service, string value)
        {
            _data[service] = value;
            return Task.CompletedTask;
        }
        public void DeleteApiKey(string service) => _data.Remove(service);
    }
}
