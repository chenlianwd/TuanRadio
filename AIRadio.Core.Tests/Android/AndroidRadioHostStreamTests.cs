using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests.Android;

// 电台与播客开播前重新解析地址：各自从哪里取、什么地址会被拒
public sealed class AndroidRadioHostStreamTests : IDisposable
{
    private const string FeedUrl = "https://example.com/podcast/feed.xml";

    private const string Rss = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0"><channel><title>深夜谈</title>
        <item><title>第一集</title><guid isPermaLink="false">ep-1</guid>
        <enclosure url="https://cdn.example.com/e1.mp3" type="audio/mpeg" length="1"/></item>
        </channel></rss>
        """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");
    private readonly ScriptedHandler _handler = new();
    private readonly HttpClient _client;

    public AndroidRadioHostStreamTests() => _client = new HttpClient(_handler);

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private async Task<AndroidRadioHost> CreateAsync()
    {
        var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);
        await host.Ready;
        return host;
    }

    private static Track StationTrack(string uuid) => new()
    {
        Id = RadioStation.SourcePrefix + uuid,
        SourceId = RadioStation.SourcePrefix + uuid,
        Title = "电台",
        ProviderMetadata = new Dictionary<string, string> { ["is_live"] = "true" }
    };

    [Fact]
    public async Task Station_NotAStationTrack_IsNotResolved()
    {
        using var host = await CreateAsync();
        var track = new Track { Id = "netease:1", SourceId = "netease:1", Title = "歌" };

        Assert.Null(await host.ResolveStationForPlaybackAsync(track, CancellationToken.None));
    }

    [Fact]
    public async Task Station_Custom_ResolvesToItsOwnStream()
    {
        using var host = await CreateAsync();
        var saved = await host.SaveCustomStationAsync("我的电台", "https://stream.example.com/live.mp3", skipProbe: true);
        Assert.Equal(StationSaveOutcome.Saved, saved.Outcome);
        var station = Assert.Single(await host.CustomRadio.LoadStationsAsync());

        var resolution = await host.ResolveStationForPlaybackAsync(StationTrack(station.StationUuid), CancellationToken.None);

        Assert.Equal("https://stream.example.com/live.mp3", resolution!.Url);
        Assert.Equal(RadioStation.SourcePrefix + station.StationUuid, resolution.SourceId);
    }

    [Fact]
    public async Task Station_Curated_ResolvesFromTheBuiltInList()
    {
        using var host = await CreateAsync();
        var uuid = "curated:" + AndroidRadioHost.VerifiedHttpsStations[0].Name;

        var resolution = await host.ResolveStationForPlaybackAsync(StationTrack(uuid), CancellationToken.None);

        Assert.Equal(AndroidRadioHost.VerifiedHttpsStations[0].StreamUrl, resolution!.Url);
    }

    [Fact]
    public async Task Station_CuratedNameNotInTheBuiltInList_IsRejected()
    {
        using var host = await CreateAsync();

        var resolution = await host.ResolveStationForPlaybackAsync(StationTrack("curated:不存在的电台"), CancellationToken.None);

        Assert.Null(resolution);
    }

    [Fact]
    public async Task Station_FromTheDirectory_ResolvesThroughTheDirectory()
    {
        using var host = await CreateAsync();
        host.RadioBrowserMock
            .Setup(r => r.ResolveStationUrlAsync("abc-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://dir.example.com/stream");

        var resolution = await host.ResolveStationForPlaybackAsync(StationTrack("abc-1"), CancellationToken.None);

        Assert.Equal("https://dir.example.com/stream", resolution!.Url);
    }

    // 目录给的是明文地址：不播
    [Fact]
    public async Task Station_DirectoryGivesAPlainHttpAddress_IsRejected()
    {
        using var host = await CreateAsync();
        host.RadioBrowserMock
            .Setup(r => r.ResolveStationUrlAsync("abc-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync("http://dir.example.com/stream");

        var resolution = await host.ResolveStationForPlaybackAsync(StationTrack("abc-1"), CancellationToken.None);

        Assert.Null(resolution);
    }

    [Fact]
    public async Task Podcast_NotAPodcastTrack_IsNotResolved()
    {
        using var host = await CreateAsync();
        var track = new Track { Id = "netease:1", SourceId = "netease:1", Title = "歌" };

        Assert.Null(await host.ResolvePodcastForPlaybackAsync(track, CancellationToken.None));
    }

    // 开播前按订阅地址重新读一遍节目单，找到这一集现在的地址；断点位置原样带回
    [Fact]
    public async Task Podcast_ResolvesTheEpisodeAddressAndKeepsTheResumePosition()
    {
        _handler.On(FeedUrl, _ => ScriptedHandler.Text(Rss));
        using var host = await CreateAsync();
        var episode = Assert.Single((await host.PodcastRss.FetchFeedAsync(FeedUrl)).Episodes);
        var track = episode.ToTrack();
        track.ProviderMetadata["resume_ms"] = "30000";

        var resolution = await host.ResolvePodcastForPlaybackAsync(track, CancellationToken.None);

        Assert.Equal("https://cdn.example.com/e1.mp3", resolution!.Url);
        Assert.Equal(track.SourceId, resolution.SourceId);
        Assert.Equal("30000", resolution.ProviderMetadata!["resume_ms"]);
        // 抓过的节目单在有效期内直接用缓存，不再联网
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task Podcast_PlainHttpFeed_IsRejectedWithoutARequest()
    {
        using var host = await CreateAsync();
        var track = Episode("http://example.com/feed.xml").ToTrack();

        var resolution = await host.ResolvePodcastForPlaybackAsync(track, CancellationToken.None);

        Assert.Null(resolution);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Podcast_PlainHttpAudioAddress_IsRejected()
    {
        // 曲目要从节目单里解析出来的那一集生成：编号才对得上，才轮到去判地址
        _handler.On(FeedUrl, _ => ScriptedHandler.Text(Rss.Replace("https://cdn.example.com", "http://cdn.example.com", StringComparison.Ordinal)));
        using var host = await CreateAsync();
        var episode = Assert.Single((await host.PodcastRss.FetchFeedAsync(FeedUrl)).Episodes);
        Assert.StartsWith("http://", episode.AudioUrl);

        var resolution = await host.ResolvePodcastForPlaybackAsync(episode.ToTrack(), CancellationToken.None);

        Assert.Null(resolution);
    }

    // 这集已经从节目单里拿掉了
    [Fact]
    public async Task Podcast_EpisodeNoLongerInTheFeed_IsRejected()
    {
        _handler.On(FeedUrl, _ => ScriptedHandler.Text(Rss));
        using var host = await CreateAsync();
        var track = Episode(FeedUrl).ToTrack();
        track.Id = track.SourceId = PodcastFeed.SourcePrefix + "gone";

        var resolution = await host.ResolvePodcastForPlaybackAsync(track, CancellationToken.None);

        Assert.Null(resolution);
    }

    // 恢复快照里的曲目只带节目的稳定编号、不带订阅地址：按编号在订阅里找
    [Fact]
    public async Task Podcast_TrackOnlyCarriesTheStableFeedId_FindsTheSubscribedFeed()
    {
        _handler.On(FeedUrl, _ => ScriptedHandler.Text(Rss));
        using var host = await CreateAsync();
        await host.Podcasts.AddFeedsIfMissingAsync(
            [new PodcastFeed { FeedId = "custom-night", Title = "深夜谈", RssUrl = FeedUrl }]);
        var episode = Assert.Single((await host.PodcastRss.FetchFeedAsync(FeedUrl)).Episodes);
        var track = episode.ToTrack();
        track.ProviderMetadata.Remove("feed_url");
        track.ProviderMetadata[PlaybackSessionTrack.PodcastFeedIdKey] = PlaybackSessionTrack.GetPodcastFeedId(FeedUrl)!;

        var resolution = await host.ResolvePodcastForPlaybackAsync(track, CancellationToken.None);

        Assert.Equal("https://cdn.example.com/e1.mp3", resolution!.Url);
    }

    [Fact]
    public async Task Podcast_TrackCarriesNeitherFeedAddressNorKnownFeedId_IsRejectedWithoutARequest()
    {
        using var host = await CreateAsync();
        var track = Episode(FeedUrl).ToTrack();
        track.ProviderMetadata.Remove("feed_url");
        track.ProviderMetadata[PlaybackSessionTrack.PodcastFeedIdKey] = PlaybackSessionTrack.GetPodcastFeedId("https://example.com/never-subscribed.xml")!;

        var resolution = await host.ResolvePodcastForPlaybackAsync(track, CancellationToken.None);

        Assert.Null(resolution);
        Assert.Empty(_handler.Requests);
    }

    private static PodcastEpisode Episode(string feedUrl) => new()
    {
        EpisodeKey = "ep-1",
        FeedUrl = feedUrl,
        FeedTitle = "深夜谈",
        Title = "第一集",
        AudioUrl = "https://cdn.example.com/e1.mp3"
    };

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

    [Theory]
    [InlineData(PlaybackFailureKind.PreviewOnly, "试听", "preview")]
    [InlineData(PlaybackFailureKind.OfflineAuthorized, "离线授权通过", "Offline authorization passed")]
    [InlineData(PlaybackFailureKind.PluginPermissionRequired, "播放权限", "playback permission")]
    [InlineData(PlaybackFailureKind.SubscriptionRequired, "会员", "subscription")]
    [InlineData(PlaybackFailureKind.PurchaseRequired, "购买", "purchase")]
    [InlineData(PlaybackFailureKind.RegionRestricted, "地区", "region")]
    [InlineData(PlaybackFailureKind.TransportRejected, "无效", "Invalid")]
    [InlineData(PlaybackFailureKind.RiskVerificationRequired, "限制", "restricted")]
    [InlineData(PlaybackFailureKind.AuthRequired, "登录", "Sign in")]
    [InlineData(PlaybackFailureKind.Timeout, "超时", "timed out")]
    [InlineData(PlaybackFailureKind.NotFound, "无法播放", "played right now")]
    public void Selection_ShowsReasonOnlyForUnsuccessfulOnlineRequests(PlaybackFailureKind failure, string zh, string en)
    {
        var result = AndroidRadioHost.SelectionFailure(failure);
        Assert.Contains(AppLanguage.T(zh, en), AndroidRadioHost.SelectionFeedback(result, false, "A"));
        Assert.Contains(AppLanguage.T("目录", "folder"), AndroidRadioHost.SelectionFeedback(result, true, "A"));
        Assert.Null(AndroidRadioHost.SelectionFeedback(TrackSelectionResult.Submitted, false, "A"));
        Assert.Null(AndroidRadioHost.SelectionFeedback(TrackSelectionResult.Superseded, false, "A"));
    }
}
