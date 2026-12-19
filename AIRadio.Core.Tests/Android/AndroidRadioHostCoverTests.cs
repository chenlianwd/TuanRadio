using System.Collections.Concurrent;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

namespace AIRadio.Core.Tests.Android;

// 宿主给当前曲目补封面：什么时候取、取回来贴给谁、什么进缓存
public sealed class AndroidRadioHostCoverTests : IDisposable
{
    private const string DetailPath = "https://music.163.com/api/song/detail";
    private const string FeedUrl = "https://example.com/podcast/feed.xml";

    // 订阅记录没带图片地址时，取封面要去问的那份节目单
    private const string RssWithImage = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0" xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd"><channel>
        <title>新闻速递</title><itunes:image href="https://img.example.com/news.jpg" />
        <item><title>第一集</title><guid isPermaLink="false">e1</guid>
        <enclosure url="https://cdn.example.com/e1.mp3" type="audio/mpeg" length="1"/></item>
        </channel></rss>
        """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");
    private readonly ScriptedHandler _handler = new();
    private readonly HttpClient _client;

    public AndroidRadioHostCoverTests() => _client = new HttpClient(_handler);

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

    // 让一首已经解析出地址的歌成为当前曲目（与现有用例同一套替身引擎）
    private static async Task<Track> MakeCurrentAsync(AndroidRadioHost host, Track track)
    {
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.PlayTrack(track);
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(track, host.Audio.CurrentTrack);
        return track;
    }

    private static Task<Track> MakeCurrentAsync(AndroidRadioHost host, string sourceId, string title = "晴天", string artist = "周杰伦")
        => MakeCurrentAsync(host, new Track
        {
            Id = sourceId,
            SourceId = sourceId,
            Title = title,
            Artist = artist,
            // 地址各不相同：地址相同的话核心库会当成同一首，不换曲
            FilePath = $"https://cdn.example/{sourceId}.mp3"
        });

    private static PodcastEpisode Episode(string key, string feedUrl = FeedUrl) => new()
    {
        EpisodeKey = key,
        FeedUrl = feedUrl,
        FeedTitle = "深夜谈",
        Title = "第 " + key + " 集",
        AudioUrl = "https://cdn.example.com/" + key + ".mp3"
    };

    [Fact]
    public async Task Cover_IsPastedOnTheCurrentTrackThenReusedFromCache()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/42.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/42.jpg", _ => ScriptedHandler.Bytes(1, 2, 3));
        using var host = await CreateAsync();
        var track = await MakeCurrentAsync(host, "netease:42");
        var updates = 0;
        host.StateUpdated += () => updates++;

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Equal(new byte[] { 1, 2, 3 }, track.CoverArt);
        Assert.Equal(1, updates);
        Assert.Equal(2, _handler.Requests.Count);

        // 同一首歌再来一次：命中缓存，不再联网
        track.CoverArt = null;
        await host.LoadCoverArtForTrackAsync(track);
        Assert.Equal(new byte[] { 1, 2, 3 }, track.CoverArt);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(2, updates);
    }

    // 取图的这几秒里换了歌：图只进缓存，不贴给已经不是当前曲目的那一首
    [Fact]
    public async Task Cover_ArrivingAfterTheTrackChanged_IsCachedButNotPastedOnTheOldTrack()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/42.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/42.jpg", async (_, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return ScriptedHandler.Bytes(1, 2, 3);
        });
        using var host = await CreateAsync();
        var first = await MakeCurrentAsync(host, "netease:42");
        var updates = 0;
        host.StateUpdated += () => updates++;

        var loading = host.LoadCoverArtForTrackAsync(first);
        await _handler.WaitUntilRequestsAsync(2);
        var second = await MakeCurrentAsync(host, "netease:43");
        gate.SetResult();
        await loading;

        Assert.Null(first.CoverArt);
        Assert.Null(second.CoverArt);
        Assert.Equal(0, updates);

        // 回到这首歌时直接用缓存里的
        await MakeCurrentAsync(host, first);
        await host.LoadCoverArtForTrackAsync(first);
        Assert.Equal(new byte[] { 1, 2, 3 }, first.CoverArt);
        Assert.Equal(2, _handler.Requests.Count);
    }

    // 没取到的不进缓存：下一次换到这首歌还试
    [Fact]
    public async Task Cover_FetchFails_IsNotCachedAndIsTriedAgainNextTime()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/42.jpg"}}]}"""));
        using var host = await CreateAsync();
        var track = await MakeCurrentAsync(host, "netease:42");

        await host.LoadCoverArtForTrackAsync(track);
        await host.LoadCoverArtForTrackAsync(track);

        Assert.Null(track.CoverArt);
        Assert.Equal(4, _handler.Requests.Count);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("local")]
    [InlineData("already-has-cover")]
    [InlineData("no-title-no-id")]
    public async Task Cover_IsNotLookedUpFor_TracksItCannotHelpWith(string kind)
    {
        using var host = await CreateAsync();
        var track = kind switch
        {
            "live" => new Track { Id = "radio-browser:x", SourceId = "radio-browser:x", Title = "直播", FilePath = "https://cdn.example/live" },
            "local" => new Track { Id = "local:doc", SourceId = "local:doc", Title = "本地", FilePath = "content://doc" },
            "already-has-cover" => new Track { Id = "netease:42", SourceId = "netease:42", Title = "晴天", FilePath = "https://cdn.example/a.mp3", CoverArt = [9] },
            _ => new Track { Id = "", SourceId = "", Title = "", FilePath = "https://cdn.example/b.mp3" }
        };
        await MakeCurrentAsync(host, track);

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Empty(_handler.Requests);
        Assert.Equal(kind == "already-has-cover" ? new byte[] { 9 } : null, track.CoverArt);
    }

    // 封面只从网易云取：网易云音源停用时，别的音源的曲目不再去搜
    [Fact]
    public async Task Cover_OtherSourceTrackWithNeteaseOff_MakesNoRequest()
    {
        using var host = await CreateAsync();
        Assert.Null(await host.SetMusicSourceEnabledAsync("netease", false));
        var track = await MakeCurrentAsync(host, "audius:abc");

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Null(track.CoverArt);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Cover_OtherSourceTrackWithNeteaseOn_IsLookedUpByTitle()
    {
        _handler.On("https://music.163.com/api/search/get/web", _ => ScriptedHandler.Json(
            """{"result":{"songs":[{"id":7,"name":"晴天","artists":[{"name":"周杰伦"}]}]}}"""));
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/7.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/7.jpg", _ => ScriptedHandler.Bytes(5));
        using var host = await CreateAsync();
        var track = await MakeCurrentAsync(host, "audius:abc");

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Equal(new byte[] { 5 }, track.CoverArt);
    }

    // 播客单集用订阅里记的节目图片：同一台播客共用一张，按节目缓存；地址是 http 的按 https 取
    [Fact]
    public async Task Cover_PodcastEpisode_UsesTheFeedImageOncePerShow()
    {
        _handler.On("https://img.example.com/cover.jpg", _ => ScriptedHandler.Bytes(7));
        using var host = await CreateAsync();
        await host.Podcasts.AddFeedsIfMissingAsync(
        [
            new PodcastFeed { FeedId = "custom-night", Title = "深夜谈", RssUrl = FeedUrl, ImageUrl = "http://img.example.com/cover.jpg" }
        ]);
        var first = await MakeCurrentAsync(host, Episode("e1").ToTrack());

        await host.LoadCoverArtForTrackAsync(first);
        var second = await MakeCurrentAsync(host, Episode("e2").ToTrack());
        await host.LoadCoverArtForTrackAsync(second);

        Assert.Equal(new byte[] { 7 }, first.CoverArt);
        Assert.Equal(new byte[] { 7 }, second.CoverArt);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("https://img.example.com/cover.jpg", request.RequestUri!.AbsoluteUri);
        Assert.Equal("podcast:" + FeedUrl, AndroidRadioHost.ResolveCoverCacheKey(second));
    }

    // 没订阅记录就不取：地址不一定是播客源
    [Fact]
    public async Task Cover_PodcastEpisodeOfAnUnsubscribedFeed_MakesNoRequest()
    {
        using var host = await CreateAsync();
        var track = await MakeCurrentAsync(host, Episode("e1", "https://example.com/other.xml").ToTrack());

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Null(track.CoverArt);
        Assert.Empty(_handler.Requests);
    }

    // 订阅记录里没记节目图片（精选订阅、导入进来的订阅都是这样）：问一次订阅源，用源里的图片；
    // 同一台节目后面的单集直接用缓存，不再下载节目单
    [Fact]
    public async Task Cover_PodcastEpisode_FeedRecordedWithoutAnImage_TakesItFromTheFeedSource()
    {
        _handler.On(FeedUrl, _ => ScriptedHandler.Text(RssWithImage));
        _handler.On("https://img.example.com/news.jpg", _ => ScriptedHandler.Bytes(4, 4));
        using var host = await CreateAsync();
        await host.Podcasts.AddFeedsIfMissingAsync(
            [new PodcastFeed { FeedId = "curated-news", Title = "新闻速递", RssUrl = FeedUrl, IsCurated = true }]);
        var first = await MakeCurrentAsync(host, Episode("e1").ToTrack());

        await host.LoadCoverArtForTrackAsync(first);
        var second = await MakeCurrentAsync(host, Episode("e2").ToTrack());
        await host.LoadCoverArtForTrackAsync(second);

        Assert.Equal(new byte[] { 4, 4 }, first.CoverArt);
        Assert.Equal(new byte[] { 4, 4 }, second.CoverArt);
        Assert.Equal(
            new[] { FeedUrl, "https://img.example.com/news.jpg" },
            _handler.Requests.Select(request => request.RequestUri!.AbsoluteUri));
    }

    // 订阅记录与订阅源都没给图片：只问了那一次订阅源，不去猜图片地址
    [Fact]
    public async Task Cover_PodcastEpisode_FeedSourceHasNoImageEither_MakesNoImageRequest()
    {
        _handler.On(FeedUrl, _ => ScriptedHandler.Text("""
            <?xml version="1.0" encoding="UTF-8"?>
            <rss version="2.0"><channel><title>深夜谈</title>
            <item><title>第一集</title><guid isPermaLink="false">e1</guid>
            <enclosure url="https://cdn.example.com/e1.mp3" type="audio/mpeg" length="1"/></item>
            </channel></rss>
            """));
        using var host = await CreateAsync();
        await host.Podcasts.AddFeedsIfMissingAsync(
            [new PodcastFeed { FeedId = "curated-night", Title = "深夜谈", RssUrl = FeedUrl, IsCurated = true }]);
        var track = await MakeCurrentAsync(host, Episode("e1").ToTrack());

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Null(track.CoverArt);
        Assert.Equal(FeedUrl, Assert.Single(_handler.Requests).RequestUri!.AbsoluteUri);
    }

    // 冷启动恢复出来的单集只记了订阅编号（地址不落盘）：按编号找到订阅，不用等点了播放才有封面
    [Fact]
    public async Task Cover_PodcastEpisode_RestoredFromTheSession_FindsTheFeedByItsId()
    {
        _handler.On(FeedUrl, _ => ScriptedHandler.Text(RssWithImage));
        _handler.On("https://img.example.com/news.jpg", _ => ScriptedHandler.Bytes(4, 4));
        using var host = await CreateAsync();
        await host.Podcasts.AddFeedsIfMissingAsync(
            [new PodcastFeed { FeedId = "curated-news", Title = "新闻速递", RssUrl = FeedUrl, IsCurated = true }]);
        var saved = new PlaybackSessionSnapshot(PlaybackSessionSnapshot.CurrentVersion,
            PlaybackSessionTrack.Capture(Episode("e1").ToTrack()), 0, [], 0, "Podcast", "none", false, [], 0);
        Assert.True(host.Audio.TryRestorePlaybackSession(saved));
        var track = host.Audio.CurrentTrack!;
        Assert.DoesNotContain("feed_url", track.ProviderMetadata.Keys);

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Equal(new byte[] { 4, 4 }, track.CoverArt);
    }

    // 换歌会取消上一首还没取完的请求：上一首的图只请求过一次，取消后也不重试
    [Fact]
    public async Task Cover_NewTrackCancelsTheFetchOfThePreviousOne()
    {
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.On(DetailPath, request => ScriptedHandler.Json(request.RequestUri!.Query.Contains("42", StringComparison.Ordinal)
            ? """{"songs":[{"album":{"picUrl":"https://p1.music.126.net/42.jpg"}}]}"""
            : """{"songs":[{"album":{"picUrl":"https://p1.music.126.net/43.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/42.jpg", async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                firstCancelled.TrySetResult();
                throw;
            }
            return ScriptedHandler.Bytes(1);
        });
        _handler.On("https://p1.music.126.net/43.jpg", _ => ScriptedHandler.Bytes(2));
        using var host = await CreateAsync();
        var first = await MakeCurrentAsync(host, "netease:42");

        var loadingFirst = host.LoadCoverArtForTrackAsync(first);
        await _handler.WaitUntilRequestsAsync(2);
        var second = await MakeCurrentAsync(host, "netease:43");
        await host.LoadCoverArtForTrackAsync(second);

        Assert.Equal(new byte[] { 2 }, second.CoverArt);
        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loadingFirst);
        Assert.Null(first.CoverArt);
        Assert.Equal(4, _handler.Requests.Count);
    }

    // 贴封面要跳回界面线程：排队等着的这段时间里换了歌，也不能贴到那一首上
    [Fact]
    public async Task Cover_IsNotPastedWhenTheTrackChangedWhileWaitingForTheUiThread()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/42.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/42.jpg", _ => ScriptedHandler.Bytes(1));
        // 交给界面线程的动作先都不执行、排着；播放会话等处也会往这里排动作，所以全都记下
        var queued = new ConcurrentQueue<Action>();
        var ui = new Mock<IUiDispatcher>();
        ui.Setup(x => x.Post(It.IsAny<Action>())).Callback<Action>(action => action());
        ui.Setup(x => x.InvokeAsync(It.IsAny<Action>())).Returns<Action>(action =>
        {
            queued.Enqueue(action);
            return Task.CompletedTask;
        });
        using var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client, dispatcher: ui.Object);
        await host.Ready;
        var track = await MakeCurrentAsync(host, "netease:42");
        queued.Clear();

        await host.LoadCoverArtForTrackAsync(track);
        var pastes = queued.Count;
        await MakeCurrentAsync(host, "netease:43");
        foreach (var action in queued)
            action();

        Assert.True(pastes > 0);
        Assert.Null(track.CoverArt);
    }

    // 内存里最多留 48 张，满了整份清掉，不逐项淘汰
    [Fact]
    public async Task Cover_CacheIsClearedAsAWholeOnceFull()
    {
        _handler.On(DetailPath, request => ScriptedHandler.Json(
            "{\"songs\":[{\"album\":{\"picUrl\":\"https://p1.music.126.net/"
            + Uri.UnescapeDataString(request.RequestUri!.Query).Split('[', ']')[1]
            + ".jpg\"}}]}"));
        _handler.On("https://p1.music.126.net/", _ => ScriptedHandler.Bytes(1));
        using var host = await CreateAsync();
        async Task LoadAsync(int index)
        {
            var track = await MakeCurrentAsync(host, "netease:" + index);
            await host.LoadCoverArtForTrackAsync(track);
            Assert.Equal(new byte[] { 1 }, track.CoverArt);
        }
        // 拿一首不在播的新对象去探缓存：命中就不联网。重播老歌不行，核心库会沿用播放列表里那个已经贴过封面的对象
        async Task<int> ProbeAsync(int index)
        {
            var before = _handler.Requests.Count;
            await host.LoadCoverArtForTrackAsync(new Track { Id = "netease:" + index, SourceId = "netease:" + index, Title = "晴天", Artist = "周杰伦" });
            return _handler.Requests.Count - before;
        }

        for (var index = 0; index < 48; index++)
            await LoadAsync(index);
        Assert.Equal(0, await ProbeAsync(0));      // 还没满：第一首直接用缓存

        await LoadAsync(48);                       // 第 49 张进来：整份清掉
        Assert.Equal(2, await ProbeAsync(0));      // 第一首得重新取
        Assert.Equal(0, await ProbeAsync(48));     // 清掉以后只剩刚进来的这一张
    }

    // 订阅了好几台：用自己那台的图
    [Fact]
    public async Task Cover_PodcastEpisode_UsesItsOwnFeedsImage()
    {
        _handler.On("https://img.example.com/a.jpg", _ => ScriptedHandler.Bytes(1));
        _handler.On("https://img.example.com/b.jpg", _ => ScriptedHandler.Bytes(2));
        using var host = await CreateAsync();
        await host.Podcasts.AddFeedsIfMissingAsync(
        [
            new PodcastFeed { FeedId = "custom-a", Title = "甲", RssUrl = "https://example.com/a.xml", ImageUrl = "https://img.example.com/a.jpg" },
            new PodcastFeed { FeedId = "custom-b", Title = "乙", RssUrl = "https://example.com/b.xml", ImageUrl = "https://img.example.com/b.jpg" }
        ]);
        var track = await MakeCurrentAsync(host, Episode("b1", "https://example.com/b.xml").ToTrack());

        await host.LoadCoverArtForTrackAsync(track);

        Assert.Equal(new byte[] { 2 }, track.CoverArt);
        Assert.Equal("https://img.example.com/b.jpg", _handler.Requests.Single().RequestUri!.AbsoluteUri);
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
