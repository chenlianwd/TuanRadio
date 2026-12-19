using System.Net;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.NativeProviders.Contracts;
using Moq;
using Xunit;

namespace AIRadio.Core.Tests.Android;

// 宿主的酷狗歌单缓存：按登录账号读、读完存；退出登录或换账号就清。
// 歌单服务在宿主里是严格替身——读到缓存就不会碰到它，问到它就抛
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

        var (playlists, fromCache) = await host.GetKugouPlaylistsAsync();
        var (tracks, tracksFromCache) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.True(fromCache);
        Assert.Equal("通勤", Assert.Single(playlists).Name);
        Assert.True(tracksFromCache);
        Assert.Equal("晴天", Assert.Single(tracks).Title);
        // 读缓存期间没有碰歌单服务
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
        var (_, tracksFromCache) = await host.GetKugouPlaylistTracksAsync("pl-1", 1, forceRefresh: true);
        var (_, uncachedFromCache) = await host.GetKugouPlaylistTracksAsync("pl-2", 1);
        var (_, playlistsFromCache) = await host.GetKugouPlaylistsAsync(forceRefresh: true);

        Assert.False(playlistsFromCache);
        Assert.False(tracksFromCache);
        Assert.False(uncachedFromCache);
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

        var (playlists, fromCache) = await host.GetKugouPlaylistsAsync(forceRefresh: true);
        var (tracks, tracksFromCache) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.False(fromCache);
        Assert.Equal("我的收藏", Assert.Single(playlists).Name);
        Assert.False(tracksFromCache);
        Assert.Equal("夜曲", Assert.Single(tracks).Title);
        var serviceCalls = host.KugouPlaylistsClient.Invocations.Count;

        var (again, againFromCache) = await host.GetKugouPlaylistsAsync();
        var (tracksAgain, tracksAgainFromCache) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.True(againFromCache);
        Assert.Equal("我的收藏", Assert.Single(again).Name);
        Assert.True(tracksAgainFromCache);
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

        var (playlists, fromCache) = await host.GetKugouPlaylistsAsync();

        Assert.False(fromCache);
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
        Assert.True(fromCache);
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

        var (playlists, fromCache) = await host.GetKugouPlaylistsAsync();
        var (tracks, tracksFromCache) = await host.GetKugouPlaylistTracksAsync("pl-1", 1);

        Assert.False(fromCache);
        Assert.Equal("我的收藏", Assert.Single(playlists).Name);
        Assert.False(tracksFromCache);
        Assert.Equal("夜曲", Assert.Single(tracks).Title);
        // u1 的缓存原样没动：没被读走，也没被别人的歌单覆盖
        Assert.Equal("通勤", Assert.Single((await host.KugouPlaylistCache.LoadPlaylistsAsync("u1"))!).Name);
        Assert.Equal("晴天", Assert.Single((await host.KugouPlaylistCache.LoadPlaylistTracksAsync("u1", "pl-1"))!).Title);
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
