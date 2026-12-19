using System.Net;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;

namespace AIRadio.Core.Tests.Android;

// 封面拉取器：只走 HTTPS、带大小上限；失败与超时都不抛给调用方，调用方自己取消的除外
public sealed class AndroidCoverArtClientTests : IDisposable
{
    private const string DetailPath = "https://music.163.com/api/song/detail";
    private const string SearchPath = "https://music.163.com/api/search/get/web";

    private readonly ScriptedHandler _handler = new();
    private readonly HttpClient _client;

    public AndroidCoverArtClientTests() => _client = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(10) };

    public void Dispose() => _client.Dispose();

    private static Track OnlineTrack(string sourceId, string title = "晴天", string artist = "周杰伦", double durationMs = 0) => new()
    {
        Id = sourceId,
        SourceId = sourceId,
        Title = title,
        Artist = artist,
        FilePath = "https://cdn.example/song.mp3",
        Duration = TimeSpan.FromMilliseconds(durationMs)
    };

    [Theory]
    [InlineData("live")]
    [InlineData("podcast")]
    [InlineData("local")]
    [InlineData("netease-off")]
    public async Task FetchAsync_SkipsTracksItCannotHelpWith_NothingSent(string kind)
    {
        var track = kind switch
        {
            "live" => new Track { Id = "radio-browser:x", SourceId = "radio-browser:x", Title = "直播" },
            "podcast" => new Track { Id = "podcast:feed|ep", SourceId = "podcast:feed|ep", Title = "单集" },
            "local" => new Track { Id = "local:doc", SourceId = "local:doc", Title = "本地" },
            _ => OnlineTrack("audius:1")
        };

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, track, neteaseEnabled: kind != "netease-off", CancellationToken.None);

        Assert.Null(bytes);
        Assert.Empty(_handler.Requests);
    }

    // 网易云音源停用时，连网易云自己的曲目也不取：整张封面都只从网易云来
    [Fact]
    public async Task FetchAsync_NeteaseTrackIsSkippedToo_WhenTheNeteaseSourceIsOff()
    {
        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: false, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task FetchAsync_NeteaseTrack_LooksUpByIdThenDownloadsTheUpgradedHttpsImage()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json(
            """{"songs":[{"id":42,"name":"晴天","album":{"picUrl":"http://p1.music.126.net/cover.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/cover.jpg", _ => ScriptedHandler.Bytes(1, 2, 3));

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        Assert.Equal(2, _handler.Requests.Count);

        var detail = _handler.Requests[0];
        Assert.Equal(DetailPath, detail.RequestUri!.GetLeftPart(UriPartial.Path));
        Assert.Contains("42", detail.RequestUri.Query);
        Assert.Equal(new Uri("https://music.163.com"), new Uri(detail.Headers.GetValues("Referer").Single()));
        Assert.False(string.IsNullOrWhiteSpace(detail.Headers.UserAgent.ToString()));

        var image = _handler.Requests[1];
        Assert.Equal("https://p1.music.126.net/cover.jpg?param=240y240", image.RequestUri!.AbsoluteUri);
    }

    // 地址里已经带了大小的，不再叠一个
    [Fact]
    public async Task FetchAsync_ImageAddressAlreadySized_IsNotAppendedAgain()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json(
            """{"songs":[{"album":{"picUrl":"https://p1.music.126.net/cover.jpg?param=500y500"}}]}"""));
        _handler.On("https://p1.music.126.net/cover.jpg", _ => ScriptedHandler.Bytes(4));

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Equal(new byte[] { 4 }, bytes);
        Assert.Equal("https://p1.music.126.net/cover.jpg?param=500y500", _handler.Requests[1].RequestUri!.AbsoluteUri);
    }

    // 其他音源的曲目：按「歌名 歌手」在网易云搜一条对得上的，再按编号取
    [Fact]
    public async Task FetchAsync_OtherSourceTrack_SearchesByTitleAndArtistThenFollowsTheMatch()
    {
        _handler.On(SearchPath, _ => ScriptedHandler.Json(
            """{"result":{"songs":[{"id":7,"name":"晴天","duration":269000,"artists":[{"name":"周杰伦"}]}]}}"""));
        _handler.On(DetailPath, _ => ScriptedHandler.Json(
            """{"songs":[{"id":7,"album":{"picUrl":"https://p1.music.126.net/7.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/7.jpg", _ => ScriptedHandler.Bytes(9));

        var bytes = await AndroidCoverArtClient.FetchAsync(
            _client, OnlineTrack("audius:abc", durationMs: 269000), neteaseEnabled: true, CancellationToken.None);

        Assert.Equal(new byte[] { 9 }, bytes);
        Assert.Equal(3, _handler.Requests.Count);
        Assert.Equal(SearchPath, _handler.Requests[0].RequestUri!.GetLeftPart(UriPartial.Path));
        Assert.Contains("s=%E6%99%B4%E5%A4%A9%20%E5%91%A8%E6%9D%B0%E4%BC%A6", _handler.Requests[0].RequestUri!.Query);
        Assert.Contains("7", _handler.Requests[1].RequestUri!.Query);
    }

    [Fact]
    public async Task FetchAsync_OtherSourceTrack_NoMatchingSong_StopsAfterTheSearch()
    {
        _handler.On(SearchPath, _ => ScriptedHandler.Json("""{"result":{"songs":[{"id":8,"name":"夜曲","artists":[{"name":"周杰伦"}]}]}}"""));

        var bytes = await AndroidCoverArtClient.FetchAsync(
            _client, OnlineTrack("audius:abc"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Single(_handler.Requests);
    }

    [Theory]
    [InlineData("ftp://p1.music.126.net/x.jpg")]
    [InlineData("//p1.music.126.net/x.jpg")]
    [InlineData("p1.music.126.net/x.jpg")]
    public async Task FetchAsync_ImageAddressIsNotHttps_NothingDownloaded(string picUrl)
    {
        // 按编号拿到了地址，只是它不是 https：不再按歌名去搜，也不下载
        _handler.On(DetailPath, _ => ScriptedHandler.Json("{\"songs\":[{\"album\":{\"picUrl\":\"" + picUrl + "\"}}]}"));

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Single(_handler.Requests);
    }

    // 按编号没取到（上游拒绝，或返回里没有封面）：接着按歌名搜一条对得上的
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FetchAsync_DetailRejected_FallsBackToTheTitleSearch(HttpStatusCode status)
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Status(status));

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(
            new[] { DetailPath, SearchPath },
            _handler.Requests.Select(request => request.RequestUri!.GetLeftPart(UriPartial.Path)));
    }

    // 上游偶发回的是 HTML 错误页
    [Fact]
    public async Task FetchAsync_DetailBodyIsNotJson_FallsBackToTheTitleSearch()
    {
        _handler.On(DetailPath, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>403</html>") });

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task FetchAsync_DetailHasNoCover_FallsBackToTheTitleSearch()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"id":42,"album":{}}]}"""));

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task FetchAsync_ImageLargerThanTheLimitByContentLength_IsNotRead()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/big.jpg"}}]}"""));
        var image = new ProbeStream();
        _handler.On("https://p1.music.126.net/big.jpg", _ =>
        {
            var content = new StreamContent(image);
            // 报出来的长度就超限：一个字节都不该读
            content.Headers.ContentLength = 600 * 1024;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.False(image.WasRead);
    }

    // 没报 Content-Length、边下边超限的也一样拒收
    [Fact]
    public async Task FetchAsync_ImageGrowsPastTheLimitWhileStreaming_IsDiscarded()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/big.jpg"}}]}"""));
        var content = new StreamContent(new UnknownLengthStream(600 * 1024));
        _handler.On("https://p1.music.126.net/big.jpg", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        // 报不出长度，才轮到边下边看
        Assert.Null(content.Headers.ContentLength);

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
    }

    [Fact]
    public async Task FetchAsync_EmptyImage_ReturnsNull()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/empty.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/empty.jpg", _ => ScriptedHandler.Bytes());

        var bytes = await AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, CancellationToken.None);

        Assert.Null(bytes);
    }

    // 调用方取消不算「失败」：照常抛出取消，不被吞成 null
    [Fact]
    public async Task FetchAsync_CancelledByCaller_ThrowsCancellation()
    {
        _handler.On(DetailPath, _ => ScriptedHandler.Json("""{"songs":[{"album":{"picUrl":"https://p1.music.126.net/slow.jpg"}}]}"""));
        _handler.On("https://p1.music.126.net/slow.jpg", async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ScriptedHandler.Bytes(1);
        });
        using var cts = new CancellationTokenSource();

        var fetching = AndroidCoverArtClient.FetchAsync(_client, OnlineTrack("netease:42"), neteaseEnabled: true, cts.Token);
        await _handler.WaitUntilRequestsAsync(2);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetching);
    }

    [Fact]
    public async Task FetchImageAsync_UsesTheGivenAddressOverHttps()
    {
        _handler.On("https://img.example.com/cover.jpg", _ => ScriptedHandler.Bytes(7, 7));

        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, " http://img.example.com/cover.jpg ", CancellationToken.None);

        Assert.Equal(new byte[] { 7, 7 }, bytes);
        Assert.Equal("https://img.example.com/cover.jpg", _handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task FetchImageAsync_NotAnHttpsSchemeAfterUpgrade_ReturnsNullWithoutRequest()
    {
        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, "ftp://img.example.com/cover.jpg", CancellationToken.None);

        Assert.Null(bytes);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task FetchImageAsync_ServerFails_ReturnsNull()
    {
        _handler.On("https://img.example.com/cover.jpg", _ => ScriptedHandler.Status(HttpStatusCode.InternalServerError));

        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, "https://img.example.com/cover.jpg", CancellationToken.None);

        Assert.Null(bytes);
    }

    [Fact]
    public async Task FetchImageAsync_ConnectionFails_ReturnsNull()
    {
        _handler.On("https://img.example.com/cover.jpg", async (_, ct) =>
        {
            await Task.Yield();
            throw new HttpRequestException("boom");
        });

        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, "https://img.example.com/cover.jpg", CancellationToken.None);

        Assert.Null(bytes);
    }

    [Fact]
    public async Task FetchImageAsync_CancelledByCaller_ThrowsCancellation()
    {
        _handler.On("https://img.example.com/cover.jpg", async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ScriptedHandler.Bytes(1);
        });
        using var cts = new CancellationTokenSource();

        var fetching = AndroidCoverArtClient.FetchImageAsync(_client, "https://img.example.com/cover.jpg", cts.Token);
        await _handler.WaitUntilRequestsAsync(1);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetching);
    }

    // 报不出长度的流（内存流本来报得出，这里遮掉）：响应里没有 Content-Length
    private sealed class UnknownLengthStream(int length)
        : MemoryStream(Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray())
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    // 记下有没有人读过
    private sealed class ProbeStream : MemoryStream
    {
        public bool WasRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            WasRead = true;
            return base.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
