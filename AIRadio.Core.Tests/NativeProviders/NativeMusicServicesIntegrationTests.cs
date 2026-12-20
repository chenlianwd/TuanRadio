using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Contracts;
using AIRadio.NativeProviders.Kugou;
using Moq;
using Xunit;

namespace AIRadio.Core.Tests.NativeProviders;

public sealed class NativeMusicServicesIntegrationTests
{
    private sealed class InMemorySecureStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

        public Task SaveApiKeyAsync(string serviceName, string apiKey)
        {
            _store[serviceName] = apiKey;
            return Task.CompletedTask;
        }

        public Task<string?> GetApiKeyAsync(string serviceName)
            => Task.FromResult(_store.TryGetValue(serviceName, out var value) ? value : null);

        public void DeleteApiKey(string serviceName) => _store.Remove(serviceName);
    }

    [Fact]
    public async Task KugouPlaylist_PreservesDifferentAlbumEntriesAcrossPagesButStopsOnRepeatedPage()
    {
        var store = new MusicAccountStore(new InMemorySecureStorage());
        await store.LoadAsync();
        await store.SetKugouCookieAsync("token=test;userid=1001");
        var api = new Mock<IKugouApiClient>(MockBehavior.Strict);
        string[] pages =
        [
            """{"hash":"ABC","songname":"同一首歌","album_audio_id":11}""",
            """{"audio_info":{"hash":"abc","songname":"同一首歌","mixsongid":22}}""",
            """{"hash":"DEF","songname":"另一首歌"}""",
            """{"hash":"def","songname":"另一首歌"}"""
        ];
        for (int i = 0; i < pages.Length; i++)
        {
            var page = i + 1;
            api.Setup(c => c.GetPlaylistTracksAsync("pl", page, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK,
                    "{\"status\":1,\"data\":{\"info\":[" + pages[i] + "]}}", []));
        }

        var tracks = await new KugouPlaylistService(store, api.Object).GetPlaylistTracksAsync("pl");

        Assert.Equal(new[] { "kugou:ABC", "kugou:abc", "kugou:DEF" }, tracks.Select(t => t.Id));
        Assert.Equal("11", tracks[0].ProviderMetadata!["album_audio_id"]);
        Assert.Equal("22", tracks[1].ProviderMetadata!["album_audio_id"]);
        Assert.Equal(4, api.Invocations.Count);
    }

    [Theory]
    [InlineData(-460, PlaybackFailureKind.RiskVerificationRequired)]
    [InlineData(404, PlaybackFailureKind.NotFound)]
    public async Task NeteasePlayback_DistinguishesRestrictedNetworkFromMissingSong(int code, PlaybackFailureKind expected)
    {
        var api = new Mock<INeteaseApiClient>(MockBehavior.Strict);
        api.Setup(c => c.RegisterAnonymousAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, """{"code":200}""", []));
        api.Setup(c => c.GetSongUrlV1Async("42", "exhigh", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, $$"""{"code":{{code}}}""", []));
        var service = new NeteaseMusicService(null, api.Object, new StreamTransportPolicy());
        var broker = new MusicSourceBroker(new MusicSearchServiceAdapter(service));
        var outcome = await broker.ResolveTrackDetailedAsync(
            new OnlineTrack { Id = "netease:42", Title = "测试" }, true, CancellationToken.None);

        Assert.Null(outcome.Track);
        Assert.Equal(expected, outcome.Failure);
    }

    [Fact]
    public async Task NativeNetease_ExplicitSearchAllowsColdSessionToFinishAfterThreeSeconds()
    {
        var api = new Mock<INeteaseApiClient>(MockBehavior.Strict);
        api.Setup(c => c.RegisterAnonymousAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken token) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(3150), token);
                return new NeteaseApiResponse(HttpStatusCode.OK, """{"code":200}""", []);
            });
        api.Setup(c => c.SearchAsync("coldplay", 15, 0, 1, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK,
                """{"code":200,"result":{"songs":[{"id":42,"name":"Yellow","artists":[{"name":"Coldplay"}]}]}}""", []));
        var broker = MusicSourceBroker.CreateNative(null, api.Object, Mock.Of<IKugouApiClient>());

        var results = await broker.SearchAcrossProvidersAsync("coldplay", 15, "netease", CancellationToken.None);

        Assert.Equal("Yellow", Assert.Single(results).Title);
    }

    [Fact]
    public async Task NeteaseMusicService_NativeSearch_RegistersAnonymousOnceWhenNoUserCookie()
    {
        var mockClient = new Mock<INeteaseApiClient>(MockBehavior.Strict);
        mockClient.Setup(c => c.RegisterAnonymousAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(
                HttpStatusCode.OK,
                """{"code":200,"cookie":"MUSIC_A=anon_token"}""",
                new[] { "MUSIC_A=anon_token" }));
        mockClient.Setup(c => c.SearchAsync("晴天", 10, 0, 1, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(
                HttpStatusCode.OK,
                """{"code":200,"result":{"songs":[{"id":186016,"name":"晴天","duration":269000,"artists":[{"name":"周杰伦"}],"album":{"name":"叶惠美"}}]}}""",
                Array.Empty<string>()));

        var service = new NeteaseMusicService(accounts: null, mockClient.Object, new StreamTransportPolicy());

        var first = await service.SearchAsync("晴天", 10, CancellationToken.None);
        var second = await service.SearchAsync("晴天", 10, CancellationToken.None);

        Assert.Single(first);
        Assert.Equal("netease:186016", first[0].Id);
        Assert.Equal("周杰伦", first[0].Artist);
        Assert.Single(second);
        mockClient.Verify(c => c.RegisterAnonymousAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NeteaseMusicService_NativeResolvePlayInfo_UpgradesCdnHttpToHttpsAndRejectsUnwhitelistedCleartext()
    {
        var mockClient = new Mock<INeteaseApiClient>(MockBehavior.Strict);
        mockClient.Setup(c => c.RegisterAnonymousAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, """{"code":200}""", Array.Empty<string>()));
        mockClient.Setup(c => c.GetSongUrlV1Async("netease:186016", "exhigh", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(
                HttpStatusCode.OK,
                """{"code":200,"data":[{"id":186016,"url":"http://m701.music.126.net/abc/song.mp3","type":"mp3","br":320000}]}""",
                Array.Empty<string>()));
        mockClient.Setup(c => c.GetSongUrlV1Async("netease:999", "exhigh", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(
                HttpStatusCode.OK,
                """{"code":200,"data":[{"id":999,"url":"http://cleartext.untrusted.example/song.mp3","type":"mp3","br":128000}]}""",
                Array.Empty<string>()));

        var service = new NeteaseMusicService(accounts: null, mockClient.Object, new StreamTransportPolicy());

        var upgraded = await service.ResolvePlayInfoAsync(new OnlineTrack { Id = "netease:186016" }, CancellationToken.None);
        Assert.NotNull(upgraded);
        Assert.Equal("https://m701.music.126.net/abc/song.mp3", upgraded!.Url);
        Assert.Equal("MP3", upgraded.Codec);
        Assert.Equal(320, upgraded.BitrateKbps);

        var rejected = await service.ResolvePlayInfoAsync(new OnlineTrack { Id = "netease:999" }, CancellationToken.None);
        Assert.NotNull(rejected);
        Assert.Null(rejected!.Url);
    }

    [Fact]
    public async Task KugouMusicService_NativePlayUrl_UpgradesHttpsFallsThroughCleartextAndPropagatesSsaChallenge()
    {
        var storage = new InMemorySecureStorage();
        var accounts = new MusicAccountStore(storage);
        await accounts.LoadAsync();
        await accounts.SetKugouCookieAsync("token=tk1;userid=1001;dfid=valid_dfid;t1=t1val;vip_type=6;auth=authval");

        var mockClient = new Mock<IKugouApiClient>(MockBehavior.Strict);
        mockClient.Setup(c => c.GetSongUrlAuthMergeAsync("ABCD", "128", 12, 34, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(
                HttpStatusCode.OK,
                """{"status":1,"url":["http://untrusted.example/a.mp3","http://fs.tx.kugou.com/stream/123.mp3"]}""",
                Array.Empty<string>()));
        mockClient.Setup(c => c.GetSongUrlAuthMergeAsync("RISK", "128", 0, 0, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(
                HttpStatusCode.OK,
                """{"status":2,"errcode":20028}""",
                Array.Empty<string>(),
                SsaCode: "evt-20028"));
        mockClient.Setup(c => c.GetSongUrlAsync("RISK", "128", 0, 0, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(
                HttpStatusCode.OK,
                """{"status":2,"errcode":20028}""",
                Array.Empty<string>(),
                SsaCode: "evt-20028"));

        using var http = new HttpClient();
        var verification = new KugouVerificationService(http);
        KugouChallenge? capturedChallenge = null;
        verification.ChallengeDetected += c => capturedChallenge = c;

        var service = new KugouMusicService(mockClient.Object, accounts, verification, new StreamTransportPolicy());

        var track = new OnlineTrack
        {
            Id = "kugou:ABCD",
            ProviderMetadata = new Dictionary<string, string>
            {
                ["album_id"] = "12",
                ["album_audio_id"] = "34"
            }
        };
        var playUrl = await service.GetPlayUrlAsync(track, CancellationToken.None);
        Assert.Equal("https://fs.tx.kugou.com/stream/123.mp3", playUrl);

        var riskUrl = await service.GetPlayUrlAsync("kugou:RISK", CancellationToken.None);
        Assert.Null(riskUrl);
        Assert.NotNull(capturedChallenge);
        Assert.Equal("evt-20028", capturedChallenge!.EventId);
        Assert.Equal("RISK", capturedChallenge.Hash);
    }

    // 原生链路：授权这一步被上游拒绝（风控 403、临时 5xx，回的可能是 HTML 错误页）时不直接抛出，照旧去试旧接口
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{\"status\":0,\"error\":\"denied\"}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"status\":0,\"error\":\"denied\"}")]
    [InlineData(HttpStatusCode.Forbidden, "<html><body>403 Forbidden</body></html>")]
    [InlineData(HttpStatusCode.BadGateway, "<html><body>502 Bad Gateway</body></html>")]
    public async Task KugouMusicService_NativeAuthRouteHttpError_FallsBackToLegacyRoute(HttpStatusCode authStatus, string authBody)
    {
        var storage = new InMemorySecureStorage();
        var accounts = new MusicAccountStore(storage);
        await accounts.LoadAsync();
        await accounts.SetKugouCookieAsync("token=tk1;userid=1001;dfid=valid_dfid;t1=t1val;vip_type=6;auth=authval");

        var mockClient = new Mock<IKugouApiClient>(MockBehavior.Strict);
        mockClient.Setup(c => c.GetSongUrlAuthMergeAsync("ABCD", "128", 12, 34, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(authStatus, authBody, Array.Empty<string>()));
        mockClient.Setup(c => c.GetSongUrlAsync("ABCD", "128", 12, 34, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(
                HttpStatusCode.OK,
                """{"status":1,"url":["https://fs.tx.kugou.com/stream/123.mp3"]}""",
                Array.Empty<string>()));
        var service = new KugouMusicService(mockClient.Object, accounts, null, new StreamTransportPolicy());
        var track = new OnlineTrack
        {
            Id = "kugou:ABCD",
            ProviderMetadata = new Dictionary<string, string>
            {
                ["album_id"] = "12",
                ["album_audio_id"] = "34"
            }
        };

        var playUrl = await service.GetPlayUrlAsync(track, CancellationToken.None);

        Assert.Equal("https://fs.tx.kugou.com/stream/123.mp3", playUrl);
        mockClient.Verify(
            c => c.GetSongUrlAsync("ABCD", "128", 12, 34, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task NeteaseAndKugouAccountAndPlaylistServices_WorkNativelyWithoutProxy()
    {
        var neteaseMock = new Mock<INeteaseApiClient>(MockBehavior.Strict);
        neteaseMock.Setup(c => c.CreateQrKeyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, """{"code":200,"data":{"unikey":"key-123"}}""", Array.Empty<string>()));
        neteaseMock.Setup(c => c.BuildQrLoginUrl("key-123"))
            .Returns("https://music.163.com/login?codekey=key-123");
        neteaseMock.Setup(c => c.CheckQrStatusAsync("key-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, """{"code":803,"cookie":"MUSIC_U=abc"}""", Array.Empty<string>()));
        neteaseMock.Setup(c => c.GetLoginStatusAsync("MUSIC_U=abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, """{"data":{"profile":{"nickname":"团子听众","vipType":11}}}""", Array.Empty<string>()));

        var neteaseAccount = new NeteaseAccountService(neteaseMock.Object);
        var qrSession = await neteaseAccount.CreateQrUrlSessionAsync();
        Assert.NotNull(qrSession);
        Assert.Equal("key-123", qrSession!.Key);
        Assert.Equal("https://music.163.com/login?codekey=key-123", qrSession.LoginUrl);

        var poll = await neteaseAccount.CheckQrAsync("key-123");
        Assert.Equal(QrState.Confirmed, poll.State);
        Assert.Equal("MUSIC_U=abc", poll.Cookie);

        var snapshot = await neteaseAccount.GetAccountSnapshotAsync("MUSIC_U=abc");
        Assert.True(snapshot.IsValid);
        Assert.Equal("团子听众", snapshot.Nickname);
        Assert.Equal(11, snapshot.VipType);

        var kugouMock = new Mock<IKugouApiClient>(MockBehavior.Strict);
        kugouMock.Setup(c => c.RefreshLoginTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, """{"status":1,"data":{"token":"tk2","userid":"1001","t1":"new_t1","vip_type":6}}""", Array.Empty<string>()));
        kugouMock.Setup(c => c.RegisterDeviceAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, """{"status":1,"data":{"dfid":"dfid_99"}}""", Array.Empty<string>()));
        kugouMock.Setup(c => c.GetUserVerifyAuthAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, """{"status":1,"data":{"auth":"auth_99"}}""", Array.Empty<string>()));
        kugouMock.Setup(c => c.GetUserPlaylistsAsync(1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, """{"status":1,"data":{"total":1,"info":[{"listid":"pl-1","name":"我的收藏","count":1}]}}""", Array.Empty<string>()));
        kugouMock.Setup(c => c.GetPlaylistTracksAsync("pl-1", 1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, """{"status":1,"data":{"total":1,"info":[{"hash":"H1","songname":"夜曲","singername":"周杰伦","timelen":226000}]}}""", Array.Empty<string>()));

        var kugouAccount = new KugouAccountService(kugouMock.Object);
        var enriched = await kugouAccount.RefreshCredentialAsync("token=tk1;userid=1001");
        Assert.NotNull(enriched);
        Assert.Contains("t1=new_t1", enriched!);
        Assert.Contains("dfid=dfid_99", enriched);
        Assert.Contains("auth=auth_99", enriched);

        var storage = new InMemorySecureStorage();
        var store = new MusicAccountStore(storage);
        await store.LoadAsync();
        await store.SetKugouCookieAsync(enriched);

        var playlistService = new KugouPlaylistService(store, kugouMock.Object);
        var playlists = await playlistService.GetUserPlaylistsAsync();
        Assert.Single(playlists);
        Assert.Equal("pl-1", playlists[0].Id);

        var tracks = await playlistService.GetPlaylistTracksAsync("pl-1");
        Assert.Single(tracks);
        Assert.Equal("kugou:H1", tracks[0].Id);
        Assert.Equal("夜曲", tracks[0].Title);
    }

    [Fact]
    public async Task MusicSourceBroker_CreateNative_AggregatesNativeProvidersAndResetsCacheOnCredentialChange()
    {
        var storage = new InMemorySecureStorage();
        var accounts = new MusicAccountStore(storage);
        await accounts.LoadAsync();

        var neteaseUrlCalls = 0;
        var neteaseMock = new Mock<INeteaseApiClient>(MockBehavior.Strict);
        neteaseMock.Setup(c => c.RegisterAnonymousAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, """{"code":200}""", Array.Empty<string>()));
        neteaseMock.Setup(c => c.SearchAsync("稻香", It.IsAny<int>(), 0, 1, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(
                HttpStatusCode.OK,
                """{"code":200,"result":{"songs":[{"id":185811,"name":"稻香","duration":223000,"artists":[{"name":"周杰伦"}],"album":{"name":"魔杰座"}}]}}""",
                Array.Empty<string>()));
        neteaseMock.Setup(c => c.GetSongUrlV1Async("185811", "exhigh", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                neteaseUrlCalls++;
                return new NeteaseApiResponse(
                    HttpStatusCode.OK,
                    $$"""{"code":200,"data":[{"id":185811,"url":"http://m701.music.126.net/v{{neteaseUrlCalls}}.mp3","type":"mp3","br":320000}]}""",
                    Array.Empty<string>());
            });

        var kugouMock = new Mock<IKugouApiClient>(MockBehavior.Loose);

        using var fakeProbeClient = new HttpClient(new AIRadio.NativeProviders.Tests.RecordingHttpMessageHandler(
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)));
        var broker = MusicSourceBroker.CreateNative(
            accounts,
            neteaseMock.Object,
            kugouMock.Object,
            streamPolicy: new StreamTransportPolicy());
        broker.RedirectGuard = new PlaybackRedirectGuard(fakeProbeClient);
        broker.MediaUriValidator = (scope, uri, token) => MediaUriPolicy.ValidateAsync(
            scope, uri, (_, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.20") }), token);

        var search = await broker.SearchWithReportAsync("稻香", 5, CancellationToken.None);
        Assert.Single(search.Tracks);
        Assert.Equal("netease:185811", search.Tracks[0].Id);
        // Primary playability probe ran once during search
        Assert.Equal(1, neteaseUrlCalls);

        // 首次解析写入 Broker 缓存
        var firstResolve = await broker.ResolveTrackAsync(search.Tracks[0], forceRefresh: false, CancellationToken.None);
        Assert.NotNull(firstResolve);
        Assert.Equal("https://m701.music.126.net/v2.mp3", firstResolve!.Url);
        Assert.Equal(2, neteaseUrlCalls);

        // 缓存命中不重复请求上游
        var cachedResolve = await broker.ResolveTrackAsync(search.Tracks[0], forceRefresh: false, CancellationToken.None);
        Assert.NotNull(cachedResolve);
        Assert.Equal("https://m701.music.126.net/v2.mp3", cachedResolve!.Url);
        Assert.Equal(2, neteaseUrlCalls);

        // 账号变更必须清空网易解析缓存并携带新 Cookie 重解析
        await accounts.SetNeteaseCookieAsync("MUSIC_U=vip_cookie");
        var afterLoginResolve = await broker.ResolveTrackAsync(search.Tracks[0], forceRefresh: false, CancellationToken.None);
        Assert.NotNull(afterLoginResolve);
        Assert.Equal("https://m701.music.126.net/v3.mp3", afterLoginResolve!.Url);
        Assert.Equal(3, neteaseUrlCalls);
        neteaseMock.Verify(
            c => c.GetSongUrlV1Async("185811", "exhigh", "MUSIC_U=vip_cookie", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void KugouRequestBuilder_DynamicDeviceProvider_ReflectsLoadedDeviceIdentity()
    {
        var current = KugouDeviceProfile.FromRawGuid("11111111111111111111111111111111", "DEV0000001");
        var builder = new KugouRequestBuilder(
            () => current,
            new KugouApiOptions(KugouPlatformMode.Standard, PreferHttpsForLegacyHttpEndpoints: true));

        var before = builder.BuildSearchRequest("test", cookie: "token=t;userid=1");
        Assert.Equal(current.Mid, before.QueryParams["mid"]);

        current = KugouDeviceProfile.FromRawGuid("22222222222222222222222222222222", "DEV0000002");
        var after = builder.BuildSearchRequest("test", cookie: "token=t;userid=1");
        Assert.Equal(current.Mid, after.QueryParams["mid"]);
        Assert.NotEqual(before.QueryParams["mid"], after.QueryParams["mid"]);
    }
}
