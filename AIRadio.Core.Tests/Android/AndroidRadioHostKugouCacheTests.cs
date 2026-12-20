using System.Net;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.NativeProviders.Contracts;
using Moq;
using Xunit;

namespace AIRadio.Core.Tests.Android;

// 宿主的酷狗歌单缓存：按登录账号读、读完存；退出登录或换账号就清。
// 放得不久直接用；放久了先问酷狗，问不到手就拿旧的顶上。
// 歌单服务在宿主里是严格替身——读到缓存就不会碰到它，问到它就答 setup 里的内容
public sealed class AndroidRadioHostKugouCacheTests : IDisposable
{
    private const string PlaylistsJson =
        """{"status":1,"data":{"total":1,"info":[{"listid":"pl-1","name":"我的收藏","count":1}]}}""";
    private const string TracksJson =
        """{"status":1,"data":{"total":1,"info":[{"hash":"H1","songname":"夜曲","singername":"周杰伦","timelen":226000}]}}""";

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");

    public void Dispose() => _dir.Delete(true);

    private async Task<AndroidRadioHost> CreateAsync()
    {
        var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), new HttpClient());
        await host.Ready;
        return host;
    }

    // 让歌单服务像联网一样回答歌单和曲目（哪个歌单都答同一份）
    private static void LetTheServiceAnswer(AndroidRadioHost host)
    {
        host.KugouPlaylistsClient
            .Setup(c => c.GetUserPlaylistsAsync(1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, PlaylistsJson, Array.Empty<string>()));
        host.KugouPlaylistsClient
            .Setup(c => c.GetPlaylistTracksAsync(It.IsAny<string>(), 1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, TracksJson, Array.Empty<string>()));
    }

    // 让歌单服务一直不回答：默认是歌单清单那一路，tracks 为 true 是某个歌单的曲目那一路
    private static void LetTheServiceHang(AndroidRadioHost host, TaskCompletionSource<KugouApiResponse> answer, bool tracks = false)
    {
        if (tracks)
        {
            host.KugouPlaylistsClient
                .Setup(c => c.GetPlaylistTracksAsync(It.IsAny<string>(), 1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(() => answer.Task);
            return;
        }
        host.KugouPlaylistsClient
            .Setup(c => c.GetUserPlaylistsAsync(1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() => answer.Task);
    }

    // 酷狗当场回绝：登录过期时它就这样回（状态不是 1），歌单服务不等重试、立刻抛
    private static void LetTheServiceRefuseOnTheSpot(AndroidRadioHost host)
    {
        const string body = """{"status":0,"error_code":20010,"error":"请先登录"}""";
        host.KugouPlaylistsClient
            .Setup(c => c.GetUserPlaylistsAsync(1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, body, Array.Empty<string>()));
        host.KugouPlaylistsClient
            .Setup(c => c.GetPlaylistTracksAsync(It.IsAny<string>(), 1, 30, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KugouApiResponse(HttpStatusCode.OK, body, Array.Empty<string>()));
    }

    private static async Task SeedCacheAsync(AndroidRadioHost host, string userId)
    {
        await host.KugouPlaylistCache.SavePlaylistsAsync(userId,
        [
            new KugouPlaylistInfo { Id = "pl-1", Name = "通勤", TrackCount = 1 },
        ]);
        await host.KugouPlaylistCache.SavePlaylistTracksAsync(userId, "pl-1",
        [
            new OnlineTrack { Id = "kugou:H9", Title = "晴天", Artist = "周杰伦" },
        ]);
    }

    // 在宿主读缓存之前，先用「比时限还早」的时间往同一个文件里存一份：宿主读到的是放久了的缓存
    private async Task SeedStaleCacheAsync(string userId)
    {
        var file = new FixedAppPaths(_dir.FullName).GetAppDataPath("kugou-playlists-cache.json");
        using var backThen = new KugouPlaylistCacheStore(
            file, () => DateTimeOffset.UtcNow - AndroidRadioHost.KugouCacheMaxAge - TimeSpan.FromHours(1));
        await backThen.SavePlaylistsAsync(userId,
        [
            new KugouPlaylistInfo { Id = "pl-1", Name = "通勤", TrackCount = 1 },
        ]);
        await backThen.SavePlaylistTracksAsync(userId, "pl-1",
        [
            new OnlineTrack { Id = "kugou:H9", Title = "晴天", Artist = "周杰伦" },
        ]);
    }

    // 清缓存是不等待的：等到它真的清完
    private static async Task WaitUntilGoneAsync(AndroidRadioHost host, string userId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (await host.KugouPlaylistCache.LoadPlaylistsAsync(userId) is null)
                return;
            await Task.Delay(20);
        }
        Assert.Fail($"等了 5 秒，账号 {userId} 的歌单缓存还在");
    }

    [Fact]
    public async Task PlaylistsAndTracks_ComeFromTheCacheOfTheSignedInAccount()
    {
        using var host = await CreateAsync();
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedCacheAsync(host, "u1");

        var (playlists, state) = await host.GetKugouPlaylistsAsync();
        var (tracks, tracksState) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.Equal(KugouCacheState.FreshCache, state);
        Assert.Equal("通勤", Assert.Single(playlists).Name);
        Assert.Equal(KugouCacheState.FreshCache, tracksState);
        Assert.Equal("晴天", Assert.Single(tracks).Title);
        // 读缓存期间没有碰歌单服务
        Assert.Empty(host.KugouPlaylistsClient.Invocations);
    }

    // 曲目缓存里一首都没有也算读过：空歌单不必每次都去问
    [Fact]
    public async Task AnEmptyCachedTrackList_StillCountsAsCached()
    {
        using var host = await CreateAsync();
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await host.KugouPlaylistCache.SavePlaylistTracksAsync("u1", "pl-empty", []);

        var (tracks, state) = await host.GetKugouPlaylistTracksAsync("pl-empty", 0);

        Assert.Equal(KugouCacheState.FreshCache, state);
        Assert.Empty(tracks);
        Assert.Empty(host.KugouPlaylistsClient.Invocations);
    }

    [Fact]
    public async Task Refresh_OrSomethingNotCached_AskTheServiceInstead()
    {
        using var host = await CreateAsync();
        LetTheServiceAnswer(host);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedCacheAsync(host, "u1");

        // 曲目的刷新放在前面：刷新歌单会连带清掉曲目缓存，放在后面就分不清是「刷新没读缓存」还是「缓存已经没了」
        var (_, tracksState) = await host.GetKugouPlaylistTracksAsync("pl-1", 1, forceRefresh: true);
        var (_, uncachedState) = await host.GetKugouPlaylistTracksAsync("pl-2", 1);
        var (_, playlistsState) = await host.GetKugouPlaylistsAsync(forceRefresh: true);

        Assert.Equal(KugouCacheState.Network, playlistsState);
        Assert.Equal(KugouCacheState.Network, tracksState);
        Assert.Equal(KugouCacheState.Network, uncachedState);
        // 三次都问到了歌单服务
        Assert.True(host.KugouPlaylistsClient.Invocations.Count >= 3);
    }

    // 联网取回来的歌单与曲目写进缓存：下一次打开不用再问
    [Fact]
    public async Task WhatTheServiceReturned_IsSavedForTheNextTime()
    {
        using var host = await CreateAsync();
        LetTheServiceAnswer(host);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");

        var (playlists, state) = await host.GetKugouPlaylistsAsync(forceRefresh: true);
        var (tracks, tracksState) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.Equal(KugouCacheState.Network, state);
        Assert.Equal("我的收藏", Assert.Single(playlists).Name);
        Assert.Equal(KugouCacheState.Network, tracksState);
        Assert.Equal("夜曲", Assert.Single(tracks).Title);
        var serviceCalls = host.KugouPlaylistsClient.Invocations.Count;

        var (again, againState) = await host.GetKugouPlaylistsAsync();
        var (tracksAgain, tracksAgainState) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.Equal(KugouCacheState.FreshCache, againState);
        Assert.Equal("我的收藏", Assert.Single(again).Name);
        Assert.Equal(KugouCacheState.FreshCache, tracksAgainState);
        Assert.Equal("夜曲", Assert.Single(tracksAgain).Title);
        // 这一次没有再问歌单服务
        Assert.Equal(serviceCalls, host.KugouPlaylistsClient.Invocations.Count);
    }

    // 缓存里一个歌单都没有，等于没缓存：不能拿空列表当「加载好了」
    [Fact]
    public async Task AnEmptyCachedList_IsNotTreatedAsACacheHit()
    {
        using var host = await CreateAsync();
        LetTheServiceAnswer(host);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await host.KugouPlaylistCache.SavePlaylistsAsync("u1", []);

        var (playlists, state) = await host.GetKugouPlaylistsAsync();

        Assert.Equal(KugouCacheState.Network, state);
        Assert.Equal("我的收藏", Assert.Single(playlists).Name);
    }

    // 同一个账号的凭据刷新（启动时后台续期就会这样）缓存留着；退出登录或换了账号才清
    [Fact]
    public async Task SigningOutOrSwitchingAccounts_ClearsTheCache()
    {
        using var host = await CreateAsync();
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedCacheAsync(host, "u1");

        await host.Accounts.SetKugouCookieAsync("token=T2;userid=u1");
        var (kept, fromCache) = await host.GetKugouPlaylistsAsync();
        Assert.Equal(KugouCacheState.FreshCache, fromCache);
        Assert.Equal("通勤", Assert.Single(kept).Name);

        await host.Accounts.SetKugouCookieAsync("token=T3;userid=u2");
        await WaitUntilGoneAsync(host, "u1");

        await SeedCacheAsync(host, "u2");
        await host.Accounts.SetKugouCookieAsync(null);
        await WaitUntilGoneAsync(host, "u2");
    }

    // 凭据里没有账号编号时不去猜这是谁的缓存，也不往缓存里写
    [Fact]
    public async Task WithoutAnAccountId_TheCacheIsNeitherReadNorWritten()
    {
        using var host = await CreateAsync();
        LetTheServiceAnswer(host);
        await host.Accounts.SetKugouCookieAsync("token=T");
        await SeedCacheAsync(host, "u1");

        var (playlists, state) = await host.GetKugouPlaylistsAsync();
        var (tracks, tracksState) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.Equal(KugouCacheState.Network, state);
        Assert.Equal("我的收藏", Assert.Single(playlists).Name);
        Assert.Equal(KugouCacheState.Network, tracksState);
        Assert.Equal("夜曲", Assert.Single(tracks).Title);
        // u1 的缓存原样没动：没被读走，也没被别人的歌单覆盖
        var keptPlaylists = (await host.KugouPlaylistCache.LoadPlaylistsAsync("u1"))?.Items;
        var keptTracks = (await host.KugouPlaylistCache.LoadPlaylistTracksAsync("u1", "pl-1"))?.Items;
        Assert.NotNull(keptPlaylists);
        Assert.NotNull(keptTracks);
        Assert.Equal("通勤", Assert.Single(keptPlaylists).Name);
        Assert.Equal("晴天", Assert.Single(keptTracks).Title);
    }

    // 缓存放久了就不再直接用：问酷狗，问到手就换成新的，并且新的一份进了缓存
    [Fact]
    public async Task ACacheThatHasSatTooLong_IsReplacedByWhatTheServiceReturns()
    {
        using var host = await CreateAsync();
        LetTheServiceAnswer(host);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedStaleCacheAsync("u1");

        var (playlists, state) = await host.GetKugouPlaylistsAsync();
        var (tracks, tracksState) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.Equal(KugouCacheState.Network, state);
        Assert.Equal("我的收藏", Assert.Single(playlists).Name);
        Assert.Equal(KugouCacheState.Network, tracksState);
        Assert.Equal("夜曲", Assert.Single(tracks).Title);

        // 新的一份已经进缓存：再读一次不用问酷狗
        var serviceCalls = host.KugouPlaylistsClient.Invocations.Count;
        var (again, againState) = await host.GetKugouPlaylistsAsync();
        Assert.Equal(KugouCacheState.FreshCache, againState);
        Assert.Equal("我的收藏", Assert.Single(again).Name);
        Assert.Equal(serviceCalls, host.KugouPlaylistsClient.Invocations.Count);
    }

    // 放久了、酷狗当场回绝（登录过期就是这样的）：旧的先给出去，不报错
    [Fact]
    public async Task ACacheThatHasSatTooLong_IsShownWhenKugouRefusesOnTheSpot()
    {
        using var host = await CreateAsync();
        LetTheServiceRefuseOnTheSpot(host);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedStaleCacheAsync("u1");

        var started = DateTimeOffset.UtcNow;
        var (playlists, state) = await host.GetKugouPlaylistsAsync();
        var (tracks, tracksState) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.Equal(KugouCacheState.StaleCache, state);
        Assert.Equal("通勤", Assert.Single(playlists).Name);
        Assert.Equal(KugouCacheState.StaleCache, tracksState);
        Assert.Equal("晴天", Assert.Single(tracks).Title);
        // 是当场回绝就给了旧的，不是等满了自己的时限
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(3.5));
    }

    // 放久了、酷狗答得太慢：等一小会儿就先把旧的给出去；晚回来的那一份照样进缓存
    [Fact]
    public async Task ACacheThatHasSatTooLong_IsShownWhenKugouAnswersTooLate_AndTheLateAnswerIsStillCached()
    {
        using var host = await CreateAsync();
        var slow = new TaskCompletionSource<KugouApiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        LetTheServiceHang(host, slow);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedStaleCacheAsync("u1");

        var started = DateTimeOffset.UtcNow;
        var (playlists, state) = await host.GetKugouPlaylistsAsync();

        Assert.Equal(KugouCacheState.StaleCache, state);
        Assert.Equal("通勤", Assert.Single(playlists).Name);
        // 确实等过一小会儿，但没有一直等下去
        var waited = DateTimeOffset.UtcNow - started;
        Assert.True(waited >= TimeSpan.FromSeconds(3.5), $"只等了 {waited}");
        Assert.True(waited < TimeSpan.FromSeconds(20), $"等了 {waited}");

        slow.SetResult(new KugouApiResponse(HttpStatusCode.OK, PlaylistsJson, Array.Empty<string>()));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        IReadOnlyList<KugouPlaylistInfo>? cached;
        while (true)
        {
            cached = (await host.KugouPlaylistCache.LoadPlaylistsAsync("u1"))?.Items ?? [];
            if (cached is { Count: > 0 } && cached[0].Name != "通勤")
                break;
            Assert.True(DateTime.UtcNow < deadline, "等了 5 秒，晚回来的那一份还没写进缓存");
            await Task.Delay(20);
        }

        Assert.Equal("我的收藏", Assert.Single(cached).Name);
    }

    // 放久了、正等着酷狗的时候调用方不要了：照常报取消，不拿旧数据顶上
    [Fact]
    public async Task ACacheThatHasSatTooLong_IsNotHandedOut_WhenTheCallerCancelsWhileWaiting()
    {
        using var host = await CreateAsync();
        var slow = new TaskCompletionSource<KugouApiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        LetTheServiceHang(host, slow);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedStaleCacheAsync("u1");

        using var cts = new CancellationTokenSource();
        var pending = host.GetKugouPlaylistsAsync(cancellationToken: cts.Token);
        await Task.Delay(150);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    // 取的路上换了账号：旧账号那一份回来得再晚，也不往缓存里写（换了账号时缓存已经清过）
    [Fact]
    public async Task SwitchingAccountsWhileKugouIsAnswering_DoesNotSaveTheOldAccountsAnswer()
    {
        using var host = await CreateAsync();
        var slow = new TaskCompletionSource<KugouApiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        LetTheServiceHang(host, slow);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        // u1 原本有一份放久了的缓存：换账号会把它清掉，清完之后旧账号的答案才回来
        await SeedStaleCacheAsync("u1");

        var pending = host.GetKugouPlaylistsAsync();
        await host.Accounts.SetKugouCookieAsync("token=T3;userid=u2");
        await WaitUntilGoneAsync(host, "u1");
        slow.SetResult(new KugouApiResponse(HttpStatusCode.OK, PlaylistsJson, Array.Empty<string>()));

        var (playlists, state) = await pending;

        // 答案照常交给问的人：它问的时候登录的还是 u1
        Assert.Equal(KugouCacheState.Network, state);
        Assert.Equal("我的收藏", Assert.Single(playlists).Name);
        // 但旧账号的缓存没有被写回去，新账号的缓存也没被它占掉
        Assert.Null(await host.KugouPlaylistCache.LoadPlaylistsAsync("u1"));
        Assert.Null(await host.KugouPlaylistCache.LoadPlaylistsAsync("u2"));
        Assert.Null(await host.KugouPlaylistCache.LoadPlaylistTracksAsync("u2", "pl-1"));
    }

    // 同一件事换在曲目上
    [Fact]
    public async Task SwitchingAccountsWhileKugouIsAnsweringForTracks_DoesNotSaveTheOldAccountsAnswer()
    {
        using var host = await CreateAsync();
        var slow = new TaskCompletionSource<KugouApiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        LetTheServiceHang(host, slow, tracks: true);
        await host.Accounts.SetKugouCookieAsync("token=T;userid=u1");
        await SeedStaleCacheAsync("u1");

        var pending = host.GetKugouPlaylistTracksAsync("pl-1", 1);
        await host.Accounts.SetKugouCookieAsync("token=T3;userid=u2");
        await WaitUntilGoneAsync(host, "u1");
        slow.SetResult(new KugouApiResponse(HttpStatusCode.OK, TracksJson, Array.Empty<string>()));

        var (tracks, state) = await pending;

        Assert.Equal(KugouCacheState.Network, state);
        Assert.Equal("夜曲", Assert.Single(tracks).Title);
        Assert.Null(await host.KugouPlaylistCache.LoadPlaylistTracksAsync("u1", "pl-1"));
        Assert.Null(await host.KugouPlaylistCache.LoadPlaylistTracksAsync("u2", "pl-1"));
        Assert.Null(await host.KugouPlaylistCache.LoadPlaylistsAsync("u2"));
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
