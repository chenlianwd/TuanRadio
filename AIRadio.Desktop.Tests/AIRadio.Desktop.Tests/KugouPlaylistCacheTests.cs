using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 桌面酷狗歌单的本地缓存：读取规则与安卓共用（那边经宿主入口有用例），
// 这里看的是桌面歌单页与主窗口接上之后的样子
public class KugouPlaylistCacheTests
{
    [Fact]
    public async Task FreshCache_IsUsedWithoutAskingKugou_AndTheStatusSaysSo()
    {
        AppLanguage.Apply("zh");
        var cacheFile = NewCacheFile();
        var accounts = await CreateLoggedInStoreAsync();
        var kugou = CreateLoggedInKugou(("7", "通勤", new[] { "甲", "乙" }));

        using (var first = new Session(cacheFile, accounts, kugou.Object))
        {
            await first.Vm.LoadKugouPlaylistsAsync();
            await WaitForTracksAsync(first.Vm, 2);
            Assert.Equal("《通勤》共读取 2 首，其中 0 首已导入。", first.Vm.KugouStatusMessage);
        }

        // 再开一次（相当于重启后第一次打开）：缓存还新鲜，不问酷狗，清单与曲目的提示里都标着「缓存」
        var statuses = new List<string>();
        using var second = new Session(cacheFile, accounts, kugou.Object);
        second.Vm.WhenAnyValue(x => x.KugouStatusMessage).Subscribe(statuses.Add);
        await second.Vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(second.Vm, 2);

        kugou.Verify(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Once);
        kugou.Verify(x => x.GetPlaylistTracksAsync("7", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("已同步 1 个酷狗歌单 · 缓存。", statuses);
        Assert.Equal("《通勤》共读取 2 首，其中 0 首已导入 · 缓存。", second.Vm.KugouStatusMessage);
    }

    [Fact]
    public async Task Refresh_AlwaysAsksKugou_AndReplacesWhatWasCached()
    {
        AppLanguage.Apply("zh");
        var cacheFile = NewCacheFile();
        var accounts = await CreateLoggedInStoreAsync();
        var served = new List<KugouPlaylistInfo> { new() { Id = "7", Name = "通勤", TrackCount = 2 } };
        var kugou = new Mock<IKugouPlaylistService>();
        kugou.SetupGet(x => x.IsLoggedIn).Returns(true);
        kugou.Setup(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => served.ToArray());
        SetupTracks(kugou, "7", "甲", "乙");

        using (var first = new Session(cacheFile, accounts, kugou.Object))
        {
            await first.Vm.LoadKugouPlaylistsAsync();
            await WaitForTracksAsync(first.Vm, 2);
        }

        // 酷狗那边多了一张歌单；再打开时先给缓存里的旧清单，「刷新」一定去问，问到手连曲目一起换成新的
        served.Add(new KugouPlaylistInfo { Id = "8", Name = "散步", TrackCount = 1 });
        SetupTracks(kugou, "8", "丙");
        using var second = new Session(cacheFile, accounts, kugou.Object);
        await second.Vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(second.Vm, 2);
        Assert.Single(second.Vm.KugouPlaylists);

        await second.Vm.RefreshKugouPlaylistsCommand.Execute().ToTask();
        await WaitUntilAsync(() => !second.Vm.IsKugouLoading && second.Vm.KugouPlaylists.Count == 2 && second.Vm.KugouPlaylistTracks.Count == 2);

        kugou.Verify(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        // 刷新过的歌单不再拿缓存里的旧曲目
        kugou.Verify(x => x.GetPlaylistTracksAsync("7", It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal("《通勤》共读取 2 首，其中 0 首已导入。", second.Vm.KugouStatusMessage);

        using var third = new Session(cacheFile, accounts, kugou.Object);
        await third.Vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(third.Vm, 2);
        Assert.Equal(2, third.Vm.KugouPlaylists.Count);
        kugou.Verify(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task StaleCache_WhenKugouFails_GivesTheOldListInsteadOfAnError()
    {
        AppLanguage.Apply("zh");
        var cacheFile = NewCacheFile();
        // 上次存下是七小时前，过了六小时的时限
        var sevenHoursAgo = DateTimeOffset.UtcNow - TimeSpan.FromHours(7);
        using (var seed = new KugouPlaylistCacheStore(cacheFile, () => sevenHoursAgo))
        {
            await seed.SavePlaylistsAsync("42", new[] { new KugouPlaylistInfo { Id = "7", Name = "通勤", TrackCount = 2 } });
            await seed.SavePlaylistTracksAsync("42", "7", new[]
            {
                new OnlineTrack { Id = "kugou:A", Title = "甲", Artist = "歌手", Source = "酷狗" },
                new OnlineTrack { Id = "kugou:B", Title = "乙", Artist = "歌手", Source = "酷狗" }
            });
        }

        var accounts = await CreateLoggedInStoreAsync();
        var kugou = new Mock<IKugouPlaylistService>();
        kugou.SetupGet(x => x.IsLoggedIn).Returns(true);
        kugou.Setup(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("offline"));
        kugou.Setup(x => x.GetPlaylistTracksAsync("7", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("offline"));

        using var session = new Session(cacheFile, accounts, kugou.Object);
        await session.Vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(session.Vm, 2);

        // 问过了（断网没问到手），旧的照给，提示里说明是缓存、不报失败
        kugou.Verify(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("通勤", Assert.Single(session.Vm.KugouPlaylists).Name);
        Assert.Equal("《通勤》共读取 2 首，其中 0 首已导入 · 缓存。", session.Vm.KugouStatusMessage);
    }

    [Fact]
    public async Task Tracks_AreAskedThroughThePagedLoader_WithTheDeclaredTrackCount()
    {
        var cacheFile = NewCacheFile();
        var accounts = await CreateLoggedInStoreAsync();
        // 线上的歌单服务另有一档读取：按歌单声明的歌曲总数分页。套上缓存之后总数要原样带过去
        var kugou = new Mock<IKugouPlaylistService>();
        kugou.SetupGet(x => x.IsLoggedIn).Returns(true);
        kugou.Setup(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new KugouPlaylistInfo { Id = "7", Name = "通勤", TrackCount = 95 } });
        var paged = kugou.As<IKugouPlaylistTrackPageLoader>();
        paged.Setup(x => x.GetPlaylistTracksAsync("7", 95, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new OnlineTrack { Id = "kugou:A", Title = "甲", Artist = "歌手", Source = "酷狗" } });

        using var session = new Session(cacheFile, accounts, kugou.Object);
        await session.Vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(session.Vm, 1);

        paged.Verify(x => x.GetPlaylistTracksAsync("7", 95, It.IsAny<CancellationToken>()), Times.Once);
        kugou.Verify(x => x.GetPlaylistTracksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RenewedSignInKeepsTheCache_SigningOutClearsIt()
    {
        var cacheFile = NewCacheFile();
        var accounts = await CreateLoggedInStoreAsync();
        var kugou = CreateLoggedInKugou(("7", "通勤", new[] { "甲", "乙" }));

        // 这一份一直开着，像线上的主窗口：登录状态的变化由它转告给缓存
        using var app = new Session(cacheFile, accounts, kugou.Object);
        await app.Vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(app.Vm, 2);

        // 同一个账号续了登录（凭据刷新）：缓存留着，别的窗口再开不问酷狗
        await accounts.SetKugouCookieAsync("token=NEW;userid=42");
        using (var renewed = new Session(cacheFile, accounts, kugou.Object))
        {
            await renewed.Vm.LoadKugouPlaylistsAsync();
            await WaitForTracksAsync(renewed.Vm, 2);
        }
        kugou.Verify(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Once);

        // 退出登录：缓存清掉，同一个账号再登录也要重新问
        await accounts.SetKugouCookieAsync(null);
        await accounts.SetKugouCookieAsync("token=AGAIN;userid=42");
        using (var again = new Session(cacheFile, accounts, kugou.Object))
        {
            await again.Vm.LoadKugouPlaylistsAsync();
            await WaitForTracksAsync(again.Vm, 2);
        }
        kugou.Verify(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task MainWindow_UsesTheCache_WhenItsFileIsGiven()
    {
        AppLanguage.Apply("zh");
        var directory = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var requests = 0;
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            requests++;
            var body = request.RequestUri!.AbsolutePath == "/user/playlist"
                ? """{"status":1,"data":{"info":[{"listid":123,"name":"我的歌单","count":1}]}}"""
                : """{"status":1,"data":{"songs":[{"hash":"ABC","filename":"歌手一 - 歌曲一.mp3","duration":123}]}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }));
        var accounts = new MusicAccountStore(new Mock<ISecureStorage>().Object);
        await accounts.SetKugouCookieAsync("token=SECRET;userid=42");
        var cacheFile = Path.Combine(directory, "kugou-playlists-cache.json");

        using (var first = CreateMainWindow(directory, accounts, client, cacheFile))
        {
            await first.PlaylistVM.LoadKugouPlaylistsAsync();
            await WaitForTracksAsync(first.PlaylistVM, 1);
        }
        var requestsAfterFirstOpen = requests;
        Assert.True(requestsAfterFirstOpen > 0);

        // 传了缓存文件的位置，主窗口给歌单页套上了缓存：再开一次一个请求都不发
        using var second = CreateMainWindow(directory, accounts, client, cacheFile);
        await second.PlaylistVM.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(second.PlaylistVM, 1);
        Assert.Equal(requestsAfterFirstOpen, requests);
        Assert.Equal("《我的歌单》共读取 1 首，其中 0 首已导入 · 缓存。", second.PlaylistVM.KugouStatusMessage);
    }

    [Fact]
    public async Task SameWindow_RenewalKeepsTracks_AccountChangeClearsThemAndRejectsLateResponses()
    {
        var file = NewCacheFile();
        var accounts = await CreateLoggedInStoreAsync();
        var block = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new DelegateHandler(async (request, token) =>
        {
            if (block)
            {
                started.TrySetResult();
                await finish.Task;
            }
            var body = request.RequestUri!.AbsolutePath == "/user/playlist"
                ? """{"status":1,"data":{"info":[{"listid":123,"name":"原账号","count":1}]}}"""
                : """{"status":1,"data":{"songs":[{"hash":"ABC","filename":"歌手 - 歌曲.mp3","duration":123}]}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }));
        using var window = CreateMainWindow(Path.GetDirectoryName(file)!, accounts, client, file);
        var vm = window.PlaylistVM;
        await vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(vm, 1);
        await accounts.SetKugouCookieAsync("token=renew;userid=42");
        Assert.Single(vm.KugouPlaylistTracks);
        block = true;
        var refresh = vm.LoadKugouPlaylistsAsync(force: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await accounts.SetKugouCookieAsync("token=other;userid=43");
        finish.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(vm.KugouPlaylists);
        Assert.Empty(vm.KugouPlaylistTracks);
        Assert.Empty(vm.FilteredKugouPlaylistTracks);
        Assert.Null(vm.SelectedKugouPlaylist);
        Assert.DoesNotContain("原账号", vm.KugouStatusMessage);
        block = false;
        await vm.LoadKugouPlaylistsAsync();
        await WaitForTracksAsync(vm, 1);
        await accounts.SetKugouCookieAsync(null);
        Assert.Empty(vm.KugouPlaylists);
        Assert.Empty(vm.KugouPlaylistTracks);
    }

    [Fact]
    public async Task LateResponses_CannotReplaceNewerListsOrTracks()
    {
        using var store = new KugouPlaylistCacheStore(NewCacheFile());
        var policy = new KugouPlaylistCachePolicy(store, () => "42");
        var list = new TaskCompletionSource<IReadOnlyList<KugouPlaylistInfo>>();
        var tracks = new TaskCompletionSource<IReadOnlyList<OnlineTrack>>();
        var oldList = policy.GetPlaylistsAsync(_ => list.Task, true);
        var oldTracks = policy.GetTracksAsync("1", _ => tracks.Task, true);
        await policy.GetPlaylistsAsync(_ => Task.FromResult<IReadOnlyList<KugouPlaylistInfo>>(
            [new() { Id = "1", Name = "新版" }]), true);
        tracks.SetResult([new() { Title = "已淘汰" }]);
        await oldTracks;
        Assert.Null(await store.LoadPlaylistTracksAsync("42", "1"));
        var late = new TaskCompletionSource<IReadOnlyList<OnlineTrack>>();
        var earlier = policy.GetTracksAsync("1", _ => late.Task, true);
        await policy.GetTracksAsync("1", _ => Task.FromResult<IReadOnlyList<OnlineTrack>>(
            [new() { Title = "新曲" }]), true);
        late.SetResult([new() { Title = "旧曲" }]);
        await earlier;
        list.SetResult([new() { Id = "2", Name = "旧版" }]);
        await oldList;
        Assert.Equal("新版", Assert.Single((await store.LoadPlaylistsAsync("42"))!.Value.Items).Name);
        Assert.Equal("新曲", Assert.Single((await store.LoadPlaylistTracksAsync("42", "1"))!.Value.Items).Title);
    }

    private static MainWindowViewModel CreateMainWindow(
        string directory, MusicAccountStore accounts, HttpClient client, string cacheFile)
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
        audio.Setup(x => x.SpectrumData).Returns(new Subject<float[]>());
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.Playlist).Returns(() => new List<Track>().AsReadOnly());
        return new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            Path.Combine(directory, "playlist.json"),
            settingsFile: Path.Combine(directory, "settings.json"),
            accountStore: accounts,
            httpClient: client,
            kugouPlaylistCacheFile: cacheFile);
    }

    private static async Task<MusicAccountStore> CreateLoggedInStoreAsync(string cookie = "token=SECRET;userid=42")
    {
        var store = new MusicAccountStore(new Mock<ISecureStorage>().Object);
        await store.SetKugouCookieAsync(cookie);
        return store;
    }

    private static Mock<IKugouPlaylistService> CreateLoggedInKugou(params (string Id, string Name, string[] Titles)[] playlists)
    {
        var kugou = new Mock<IKugouPlaylistService>();
        kugou.SetupGet(x => x.IsLoggedIn).Returns(true);
        kugou.Setup(x => x.GetUserPlaylistsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(playlists
                .Select(p => new KugouPlaylistInfo { Id = p.Id, Name = p.Name, TrackCount = p.Titles.Length })
                .ToArray());
        foreach (var (id, _, titles) in playlists)
            SetupTracks(kugou, id, titles);
        return kugou;
    }

    private static void SetupTracks(Mock<IKugouPlaylistService> kugou, string playlistId, params string[] titles)
        => kugou.Setup(x => x.GetPlaylistTracksAsync(playlistId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(titles.Select((title, index) => new OnlineTrack
            {
                Id = $"kugou:{playlistId}-{index + 1}",
                Title = title,
                Artist = "歌手",
                Source = "酷狗"
            }).ToArray());

    private static string NewCacheFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "kugou-playlists-cache.json");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>
    /// 等到曲目到齐、这一轮读取也收了尾：状态行是在曲目出现之后、收尾之前才换成最终文字的，
    /// 只等曲目条数会在机器忙时读到「正在读取…」。
    /// </summary>
    private static Task WaitForTracksAsync(PlaylistViewModel vm, int count)
        => WaitUntilAsync(() => !vm.IsKugouLoading && vm.KugouPlaylistTracks.Count == count);

    /// <summary>歌单页加上套了缓存的酷狗服务；用完两个一起收。</summary>
    private sealed class Session : IDisposable
    {
        private readonly CachedKugouPlaylistService _cache;

        public PlaylistViewModel Vm { get; }

        public Session(string cacheFile, MusicAccountStore accounts, IKugouPlaylistService inner)
        {
            _cache = new CachedKugouPlaylistService(inner, accounts, cacheFile);
            var audio = new Mock<IAudioService>();
            audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
            audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
            audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
            audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());
            var playlistFile = Path.Combine(Path.GetDirectoryName(cacheFile)!, "playlist.json");
            Vm = new PlaylistViewModel(audio.Object, new Mock<IMusicSearchService>().Object, playlistFile, kugouPlaylistService: _cache);
        }

        public void Dispose()
        {
            Vm.Dispose();
            _cache.Dispose();
        }
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
