using System.Reactive.Linq;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using Moq;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class UpgradeTests : IDisposable
{
    private readonly FixedAppPaths _paths = new(Directory.CreateTempSubdirectory("tuanradio-upgrade-").FullName);
    public void Dispose() => Directory.Delete(_paths.AppDataDirectory, recursive: true);

    [Fact]
    public async Task EmptyHostIsIdle()
    {
        var broker = new MusicSourceBroker();
        Assert.False(broker.HasReadySource);
        Assert.Empty(broker.GetProviderDescriptors());
        Assert.Empty(broker.Plugins);
        Assert.Empty(await broker.SearchAsync("sample"));
    }

    [Fact]
    public void DesktopStartupWithOnlyRetiredSourcesEnabledStaysIdle()
    {
        var services = new ServiceCollection();
        new AIRadio.Desktop.App().ConfigureServices(services);
        services.AddSingleton<IAppPaths>(_paths);
        services.AddSingleton(Mock.Of<ISecureStorage>());
        using var host = services.BuildServiceProvider();
        var broker = host.GetRequiredService<MusicSourceBroker>();
        Assert.Equal(new[] { "local", "opensubsonic", "audius", "jamendo" },
            broker.GetProviderDescriptors().Select(d => d.Id.ToLowerInvariant()));
        Assert.True(broker.HasReadySource);
        broker.ConfigureProviders(["netease", "kugou"], ["audius"]);
        Assert.False(broker.HasReadySource);
        Assert.False(broker.IsProviderEnabled("netease"));
        Assert.False(broker.IsProviderEnabled("kugou"));
    }

    [Theory]
    [InlineData("netease:123")]
    [InlineData("kugou:abc")]
    [InlineData("KuGou:ABC")]
    [InlineData("kuwo:4")]
    [InlineData("migu:5")]
    [InlineData("youtube:6")]
    [InlineData("soundcloud:7")]
    public async Task NoCachedUrlOrTitleFallback(string id)
    {
        var provider = new Mock<IMusicProvider>(MockBehavior.Strict);
        provider.SetupGet(x => x.Descriptor).Returns(new MusicProviderDescriptor("audius", "Audius"));
        var broker = new MusicSourceBroker(provider.Object);
        var song = new OnlineTrack { Id = id, Title = "sample", Artist = "test" };
        Assert.Null(await broker.GetPlayUrlAsync(id));
        Assert.Null(await broker.ResolveTrackAsync(song, true, default));
        Assert.Null(await broker.ResolveAlternativeTrackAsync(song, default));
        Assert.Null(await broker.ResolveSlowAlternativeTrackAsync(song, default));
        Assert.Equal(id, song.Id);
        Assert.DoesNotContain(provider.Invocations, i => i.Method.Name != "get_Descriptor");

        var engine = new Mock<IPlaybackEngine>();
        using var audio = new AudioService(engine.Object, new NullTtsOutput());
        var track = song.ToTrack("https://stale.invalid/song.mp3");
        audio.PlayTrack(track);
        Assert.True(SpinWait.SpinUntil(() => track.PlaybackFailure == PlaybackFailureKind.SourceUnavailable,
            TimeSpan.FromSeconds(3)));
        Assert.DoesNotContain(engine.Invocations, i => i.Method.Name == "OpenAndPlay");
    }

    [Fact]
    public async Task DesktopKeepsLegacyAndStructuredFavorites()
    {
        var path = _paths.GetAppDataPath("playlist.json");
        await File.WriteAllTextAsync(path, """
            {"Version":1,"Tracks":[
                {"Id":"a","Title":"first","IsFavorite":true,"SourceId":"netease:123","FilePath":"https://stale.invalid"},
                {"Id":"b","Title":"second","IsFavorite":true,"Provider":{"ProviderId":"kugou","TrackId":"abc","Metadata":{"album_id":"123"}}}
            ]}
            """);
        for (var i = 0; i < 2; i++)
        {
            using var audio = new AudioService(Mock.Of<IPlaybackEngine>(), new NullTtsOutput());
            using var vm = new PlaylistViewModel(audio, new MusicSourceBroker(), path);
            await vm.LoadAsync();
            Assert.Equal(new[] { "netease:123", "kugou:abc" }, vm.Tracks.Select(t => t.SourceId));
            Assert.Equal("123", vm.Tracks[1].ProviderMetadata["album_id"]);
            Assert.Equal(2, vm.Favorites.Count);
            Assert.All(vm.Tracks, t => Assert.Equal(PlaybackFailureKind.SourceUnavailable, t.PlaybackFailure));
            await vm.SaveAsync();
        }
        Assert.DoesNotContain("stale.invalid", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RematchDoesNotSaveAFallbackOrPreview(bool fallback, bool preview)
    {
        using var audio = new AudioService(Mock.Of<IPlaybackEngine>(), new NullTtsOutput());
        var broker = new Mock<IMusicSourceBroker>();
        var candidate = new OnlineTrack { Id = "audius:123", Title = "song" };
        broker.Setup(b => b.SearchAcrossProvidersWithReportAsync("song", 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome([candidate], []));
        broker.Setup(b => b.ResolveTrackAsync(It.IsAny<OnlineTrack>(), false, It.IsAny<CancellationToken>()))
            .Callback<OnlineTrack, bool, CancellationToken>((request, _, _) =>
            {
                request.Id = "audius:other";
                request.ProviderMetadata["test"] = "other";
            })
            .ReturnsAsync(new ResolveTrackResult("https://media.invalid/clip", new ProviderTrackRef("audius", "123"),
                "Audius", new Dictionary<string, string>(), FellBack: fallback, IsPreview: preview));
        using var vm = new PlaylistViewModel(audio, broker.Object, _paths.GetAppDataPath("playlist.json"));
        var original = new OnlineTrack { Id = "netease:old", Title = "song" }.ToTrack("");
        vm.Tracks.Add(original);
        await vm.RematchAsync(original);
        Assert.Same(candidate, Assert.Single(vm.SearchResults));
        await vm.SaveEditionCommand.Execute(candidate);
        broker.Verify(b => b.ResolveTrackAsync(It.IsAny<OnlineTrack>(), false, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("audius:123", candidate.Id);
        Assert.Empty(candidate.ProviderMetadata);
        Assert.Same(original, Assert.Single(vm.Tracks));
        Assert.False(audio.IsPlaying);
    }

    [Fact]
    public void PlayableEditionDoesNotReplaceOrToggleLegacyFavorite()
    {
        using var audio = new AudioService(Mock.Of<IPlaybackEngine>(), new NullTtsOutput());
        using var vm = new PlaylistViewModel(audio, new MusicSourceBroker(), _paths.GetAppDataPath("playlist.json"));
        var saved = new OnlineTrack { Id = "kugou:abc", Title = "test", Artist = "artist" };
        var legacy = saved.ToTrack("");
        legacy.IsFavorite = true;
        vm.Tracks.Add(legacy);
        var replacement = new OnlineTrack { Id = "audius:123", Title = saved.Title, Artist = saved.Artist };
        Assert.False(PlaylistViewModel.MatchesOnlineTrack(legacy, replacement));
        Assert.Null(vm.FindMatchingTrack(replacement.ToTrack("")));
        Assert.True(PlaylistViewModel.MatchesOnlineTrack(legacy, saved));
        Assert.Same(legacy, vm.FindMatchingTrack(saved.ToTrack("")));
    }

    [Fact]
    public async Task AndroidFavoritesSurviveSaveAndExplicitCredentialCleanup()
    {
        var path = _paths.GetAppDataPath("online-favorites.json");
        await File.WriteAllTextAsync(path, """
            [{"id":"kugou:abc","title":"test","artist":"artist","album":"demo","durationMs":1234,
              "source":"kugou","metadata":{"album_id":"42"}},{"id":"netease:123","title":"sample","source":"netease"}]
            """);
        var cache = _paths.GetAppDataPath("kugou-playlists-cache.json");
        await File.WriteAllTextAsync(cache, "sample");
        var storage = new Mock<ISecureStorage>(MockBehavior.Strict);
        var deleted = new List<string>();
        storage.As<ICredentialCleanup>().Setup(x => x.TryDeleteCredentials(It.IsAny<string[]>()))
            .Callback<string[]>(keys => deleted.AddRange(keys)).Returns(true);
        _ = new MusicAccountStore(storage.Object);
        await AndroidOnlineFavoritesStore.SaveAsync(_paths, await AndroidOnlineFavoritesStore.LoadAsync(_paths));
        Assert.Empty(deleted);
        Assert.True(File.Exists(cache));
        LegacyMusicData.ClearLocalAccounts(storage.Object, _paths);
        Assert.False(File.Exists(cache));
        Assert.Equal(new[]
        {
            "netease-cookie", "kugou-cookie", "kugou-device-v1", "kugou-dfid-owner-v1",
            "soundcloud-client-id-v1", "soundcloud-client-secret-v1"
        }, deleted);
        var saved = await AndroidOnlineFavoritesStore.LoadAsync(_paths);
        Assert.Equal(new[] { "kugou:abc", "netease:123" }, saved.Select(t => t.Id));
        Assert.Equal("42", saved[0].ProviderMetadata["album_id"]);
    }

    [Fact]
    public void CleanupPreservesCacheOnStorageFailureAndCanBeRetried()
    {
        var cache = _paths.GetAppDataPath("kugou-playlists-cache.json");
        File.WriteAllText(cache, "sample");
        var storage = new Mock<ISecureStorage>(MockBehavior.Strict);
        storage.As<ICredentialCleanup>().SetupSequence(x => x.TryDeleteCredentials(It.IsAny<string[]>()))
            .Returns(false).Returns(true).Returns(true);
        Assert.Throws<IOException>(() => LegacyMusicData.ClearLocalAccounts(storage.Object, _paths));
        Assert.True(File.Exists(cache));
        LegacyMusicData.ClearLocalAccounts(storage.Object, _paths);
        Assert.False(File.Exists(cache));
        LegacyMusicData.ClearLocalAccounts(storage.Object, _paths);
    }

    [Fact]
    public void KeepAbsentSourcePreferencesWhenEditingAvailableOnes()
    {
        string[] old = ["netease", "local", "kugou", "audius"];
        string[] visible = ["audius", "local"];
        Assert.Equal(new[] { "netease", "audius", "kugou", "local" }, LegacyMusicData.MergeOrder(old, visible));
        Assert.Equal(new[] { "kugou", "local" }, LegacyMusicData.MergeDisabled(["kugou", "audius"], visible, ["local"]));
    }

    [Fact]
    public void CleanupSucceedsWhenAppDataDirectoryDoesNotExistYet()
    {
        var missingDir = Path.Combine(_paths.AppDataDirectory, "not-created-yet");
        var missingPaths = new FixedAppPaths(missingDir);
        var storage = new Mock<ISecureStorage>(MockBehavior.Strict);
        storage.As<ICredentialCleanup>().Setup(x => x.TryDeleteCredentials(It.IsAny<string[]>())).Returns(true);
        LegacyMusicData.ClearLocalAccounts(storage.Object, missingPaths);
        Assert.False(Directory.Exists(missingDir));
    }

    [Fact]
    public async Task WindowsCredentialStorageDeletesTargetsAndKeepsOtherServices()
    {
        var storage = new WindowsSecureStorage();
        var tag = Guid.NewGuid().ToString("N");
        var delPresent = $"tuanradio-2b-del-{tag}";
        var delMissing = $"tuanradio-2b-missing-{tag}";
        var keepSibling = $"tuanradio-2b-keep-{tag}";
        try
        {
            await storage.SaveApiKeyAsync(delPresent, "legacy-secret-value");
            await storage.SaveApiKeyAsync(keepSibling, "sibling-secret-value");
            Assert.Equal("legacy-secret-value", await storage.GetApiKeyAsync(delPresent));
            Assert.Equal("sibling-secret-value", await storage.GetApiKeyAsync(keepSibling));

            // Deleting an existing target plus a missing target (ERROR_NOT_FOUND=1168) succeeds without touching siblings.
            Assert.True(storage.TryDeleteCredentials(delPresent, delMissing));
            Assert.Null(await storage.GetApiKeyAsync(delPresent));
            Assert.Equal("sibling-secret-value", await storage.GetApiKeyAsync(keepSibling));

            // Idempotent retry after deletion still returns true and keeps siblings untouched.
            Assert.True(storage.TryDeleteCredentials(delPresent, delMissing));
            Assert.Equal("sibling-secret-value", await storage.GetApiKeyAsync(keepSibling));
        }
        finally
        {
            storage.TryDeleteCredentials(delPresent, delMissing, keepSibling);
        }
    }

    [Fact]
    public void UpdateRestartMarkerConsumesPausedStateForMatchingVersionOnly()
    {
        var markerPath = _paths.GetAppDataPath("update-restart.json");
        var marker = new UpdateRestartMarker(markerPath);

        marker.Save("1.6.2", paused: true);
        Assert.True(File.Exists(markerPath));
        Assert.True(marker.TryConsume("1.6.2", out var paused));
        Assert.True(paused);
        Assert.False(File.Exists(markerPath));
        Assert.False(marker.TryConsume("1.6.2", out paused));
        Assert.False(paused);

        marker.Save("1.6.2", paused: true);
        Assert.False(marker.TryConsume("1.6.1", out paused));
        Assert.False(paused);
        Assert.False(File.Exists(markerPath));
    }

    [Fact]
    public async Task PublicHostMakesZeroLegacyNetworkRequestsOnIdleAndLegacyPlayback()
    {
        var seenUris = new List<string>();
        using var spyHttp = new HttpClient(new SpyHandler(seenUris));
        var services = new ServiceCollection();
        new AIRadio.Desktop.App().ConfigureServices(services);
        services.AddSingleton(spyHttp);
        services.AddSingleton<IAppPaths>(_paths);
        services.AddSingleton(Mock.Of<ISecureStorage>());
        using var host = services.BuildServiceProvider();

        var broker = host.GetRequiredService<MusicSourceBroker>();
        broker.ConfigureProviders(["netease", "kugou"], ["local", "opensubsonic", "audius", "jamendo"]);
        Assert.False(broker.HasReadySource);

        var lyrics = host.GetRequiredService<ILyricService>();
        var legacyTracks = new[]
        {
            new OnlineTrack { Id = "netease:123", Title = "Old NetEase", Artist = "Artist" },
            new OnlineTrack { Id = "kugou:abc", Title = "Old Kugou", Artist = "Artist", ProviderMetadata = new Dictionary<string, string> { ["album_id"] = "42" } },
            new OnlineTrack { Id = "kuwo:4", Title = "Old Kuwo", Artist = "Artist" },
            new OnlineTrack { Id = "migu:5", Title = "Old Migu", Artist = "Artist" },
            new OnlineTrack { Id = "youtube:6", Title = "Old YouTube", Artist = "Artist" },
            new OnlineTrack { Id = "soundcloud:7", Title = "Old SoundCloud", Artist = "Artist" }
        };

        foreach (var song in legacyTracks)
        {
            Assert.Null(await broker.GetPlayUrlAsync(song.Id));
            Assert.Null(await broker.ResolveTrackAsync(song, true, default));
            Assert.Null(await broker.ResolveAlternativeTrackAsync(song, default));
            Assert.Null(await broker.ResolveSlowAlternativeTrackAsync(song, default));
            Assert.Null(await lyrics.GetLyricsAsync(song.ToTrack(""), CancellationToken.None));
        }

        Assert.Empty(seenUris);
    }

    private sealed class SpyHandler(List<string> seenUris) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri)
                seenUris.Add(uri.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }
}
