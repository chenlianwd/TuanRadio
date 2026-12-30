using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests;

public sealed class ContinuityTests
{
    [Theory]
    [InlineData(1f)]
    [InlineData(0.5f)]
    [InlineData(0.35f)]
    [InlineData(0.12f)]
    [InlineData(0f)]
    public void FadeIn_ReachesAdjustedVolumeOnlyAtTheEnd(float target)
    {
        Assert.Equal(0d, AudioService.FadeInGain(0, target));
        Assert.Equal(target / 2d, AudioService.FadeInGain(0.5, target));
        Assert.Equal((double)target, AudioService.FadeInGain(1, target));
    }

    private static LibrarySong Song(string id, string artist, string album) =>
        new("audius:" + id, id, artist, album, 180000, null, null, null);

    [Fact]
    public void LocalLibrarySeparatesNamesakesAndRanksByAlbumArtistAndSharedList()
    {
        var song = Song("one", "Singer", "First");
        var album = Song("two", "singer", "First");
        var artist = Song("three", "Singer", "Second");
        var together = Song("four", "Other", "Third");
        var unrelated = Song("five", "Other", "First");
        var data = LibraryBundle.Empty with
        {
            Favorites = [album, song],
            Lists = [new("Mix", [together, song])]
        };
        var library = new MusicLibraryIndex(data, [artist, unrelated, album]);
        Assert.Equal(5, library.Songs.Length);
        Assert.True(library.IsFavorite(album));
        Assert.False(library.IsFavorite(artist));
        Assert.Equal(MusicLibraryIndex.Album(song), MusicLibraryIndex.Album(album));
        Assert.NotEqual(MusicLibraryIndex.Album(song), MusicLibraryIndex.Album(unrelated));
        Assert.Equal(new[] { album, artist, together }, library.Related(song));
    }

    [Fact]
    public async Task DeviceFavoritesStayLocalAndLibraryCanBrowseUnplayedFiles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var audio = new Mock<IAudioService>();
            audio.SetupGet(a => a.Playlist).Returns([]);
            audio.SetupGet(a => a.PlaybackQueue).Returns([]);
            var favorite = Song("one", "Ada", "First") with { Id = "local:one" };
            var index = Path.Combine(dir.FullName, "index.json");
            var file = Path.Combine(dir.FullName, "two.wav");
            await File.WriteAllBytesAsync(file, []);
            await File.WriteAllTextAsync(index, System.Text.Json.JsonSerializer.Serialize(new LocalLibraryProvider.LocalLibraryIndex
            {
                Entries = [new("two", file, "Two", "Ada", "Second", 60000) { ReplayGain = "-6" }]
            }));
            var provider = new LocalLibraryProvider(index);
            await provider.LoadAsync();
            var workspace = new LibraryWorkspace(new FixedAppPaths(dir.FullName), audio.Object,
                new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
                () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask)
            {
                DeviceFavorites = () => [favorite.Online().ToTrack("")], LocalLibrary = provider
            };
            var library = await workspace.BrowseMusicAsync(default);
            Assert.True(library.IsFavorite(favorite));
            var other = Assert.Single(library.Related(favorite));
            Assert.Equal("Two", other.Title);
            Assert.True((await workspace.ExportSnapshotAsync()).IsEmpty);
            var result = await new MusicSourceBroker(provider).ResolveExactEditionAsync(other.Online(), default);
            Assert.Equal("-6", result?.ProviderMetadata["replaygain_track_gain"]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ExplicitMemoryIsScopedByDjPersistsAndClearsWithChatLearning()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            ListeningProfileService Open() => new(Mock.Of<ILLMService>(), new FixedAppPaths(dir.FullName));
            var audio = new Mock<IAudioService>();
            audio.SetupGet(a => a.CurrentTrack).Returns(Song("one", "Ada", "Album").Online().ToTrack(""));
            using (var first = Open())
            {
                await first.LoadAsync(default);
                Assert.NotNull(await StationCompanion.ReplyAsync("记住我喜欢这位歌手", "a", first, audio.Object, null));
                Assert.Equal("Ada", first.RememberedArtist("a"));
                Assert.Null(first.RememberedArtist("b"));
                Assert.False(first.RememberArtist("b", "https://private.invalid"));
                await first.FlushAsync(default);
            }
            using (var second = Open())
            {
                await second.LoadAsync(default);
                Assert.Contains("Ada", StationCompanion.Welcome(second, "a", DateTime.Now));
                second.ChatLearningEnabled = false;
                Assert.False(second.RememberArtist("b", "New"));
                await second.FlushAsync(default);
            }
            using var third = Open();
            await third.LoadAsync(default);
            Assert.Null(third.RememberedArtist("a"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task MemoryAcknowledgementWaitsForDiskAndForgetSurvivesImmediately()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "profile.json");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var profile = new ListeningProfileService(Mock.Of<ILLMService>(), file, null, async (path, json, token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                await File.WriteAllTextAsync(path, json, token);
            });
            await profile.LoadAsync(default);
            var audio = new Mock<IAudioService>();
            audio.SetupGet(a => a.CurrentTrack).Returns(new Track { Artist = "Ada" });
            var reply = StationCompanion.ReplyAsync("remember this artist", "a", profile, audio.Object, null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(reply.IsCompleted);
            release.TrySetResult();
            Assert.NotNull(await reply);
            async Task<string?> ReadDisk()
            {
                using var reader = new ListeningProfileService(Mock.Of<ILLMService>(), file);
                await reader.LoadAsync(default);
                return reader.RememberedArtist("a");
            }
            Assert.Equal("Ada", await ReadDisk());
            Assert.NotNull(await StationCompanion.ReplyAsync("forget my artist", "a", profile, audio.Object, null));
            Assert.Null(await ReadDisk());
            using var broken = new ListeningProfileService(Mock.Of<ILLMService>(), file, null,
                (_, _, _) => throw new IOException());
            await broken.LoadAsync(default);
            Assert.Equal(AppLanguage.T("未能确认本机记忆已保存，请重试。", "Could not confirm the change was saved. Please retry."),
                await StationCompanion.ReplyAsync("remember this artist", "a", broken, audio.Object, null));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ProgramPreviewDoesNotPromiseAnOrderDuringShuffle()
    {
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.PlaybackQueue).Returns([new() { Title = "Previous" }, new() { Title = "Upcoming" }]);
        audio.SetupGet(a => a.PlaybackQueueIndex).Returns(0);
        Assert.Contains("Upcoming", StationCompanion.Preview(audio.Object, null));
        audio.SetupGet(a => a.IsShuffled).Returns(true);
        Assert.DoesNotContain("Upcoming", StationCompanion.Preview(audio.Object, null));
    }

    [Fact]
    public void LevelingNeverBoostsAndUnknownDurationsDoNotFade()
    {
        var track = new Track { Duration = TimeSpan.FromMinutes(3) };
        foreach (var gain in new[] { "+5 dB", "NaN", "-Infinity", "?" })
        {
            track.ProviderMetadata["replaygain_track_gain"] = gain;
            Assert.Equal(1f, AudioService.GainFor(track));
        }
        track.ProviderMetadata["replaygain_track_gain"] = "-6 dB";
        Assert.InRange(AudioService.GainFor(track), .50f, .51f);
        Assert.Equal(1f, AudioService.TailGain(0, 12000));
        Assert.Equal(.5f, AudioService.TailGain(180000, 179000));
        Assert.Equal(1f, AudioService.TailGain(180000, 150000));
        Assert.Equal(39500L, AudioService.RetryPosition(track, 40000));
        Assert.Null(AudioService.RetryPosition(track, 179000));
        track.ProviderMetadata["is_live"] = "true";
        Assert.Null(AudioService.RetryPosition(track, 40000));
    }

    [Fact]
    public async Task PlayerErrorReopensSameSongNearLastPosition()
    {
        var engine = new Mock<IPlaybackEngine>();
        var first = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r =>
        {
            if (!first.TrySetResult(r)) retry.TrySetResult(r);
        });
        engine.Setup(e => e.GetPositionMs()).Returns(40000);
        using var audio = new AudioService(engine.Object, Mock.Of<ITtsOutput>());
        audio.StartPlaybackContext([new Track
        {
            Title = "Demo", FilePath = "https://example.invalid/demo", Duration = TimeSpan.FromMinutes(3)
        }]);
        var request = await first.Task.WaitAsync(TimeSpan.FromSeconds(3));
        engine.Raise(e => e.Playing += null, request.Generation);
        audio.Seek(TimeSpan.FromSeconds(40));
        engine.Raise(e => e.EncounteredError += null, request.Generation);
        var resumed = await retry.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(request.Source, resumed.Source);
        Assert.Equal(39500L, resumed.ResumePositionMs);
    }

    [Fact]
    public async Task QueueInsertionCancelsPendingPreparationAndReusesTheNewTarget()
    {
        var engine = new Mock<IPlaybackEngine>();
        var provider = new Mock<IMusicProvider>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new ProviderTrackRef("audius", "old");
        provider.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("audius", "Audius"));
        provider.Setup(p => p.ResolveAsync(It.IsAny<ProviderTrackRef>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (ProviderTrackRef source, IReadOnlyDictionary<string, string>? _, CancellationToken token) =>
            {
                if (source == old)
                {
                    started.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { cancelled.TrySetResult(); }
                }
                return MediaResolutionResult.Playable(new ResolvedMedia(source, new Uri("https://example.invalid/new")));
            });
        using var audio = new AudioService(engine.Object, Mock.Of<ITtsOutput>()) { Continuous = true };
        audio.BindMusicSessions(new MusicSourceBroker(provider.Object)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true)
        });
        var original = Song("old", "Artist", "Record").Online().ToTrack("");
        var inserted = Song("new", "Artist", "Record").Online().ToTrack("");
        audio.StartPlaybackContext([new Track { FilePath = "file.wav", Title = "First" }, original]);
        var request = (PlaybackMediaRequest)engine.Invocations.Single(x => x.Method.Name == nameof(IPlaybackEngine.OpenAndPlay)).Arguments[0];
        var pending = audio.PrepareNextAsync(request.Generation);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        audio.PlayNextInQueue(inserted);
        await audio.PrepareNextAsync(request.Generation);
        await Task.WhenAll(cancelled.Task, pending).WaitAsync(TimeSpan.FromSeconds(3));
        audio.Next();
        Assert.Same(inserted, audio.CurrentTrack);
        Assert.Equal("https://example.invalid/new", inserted.FilePath);
        Assert.Empty(original.FilePath);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false, true)]
    public async Task PreparationDoesNotStartPlaybackAndRespectsSleepStop(bool stop, bool manual, bool toggleSource, bool wrap = false)
    {
        var engine = new Mock<IPlaybackEngine>();
        var provider = new Mock<IMusicProvider>();
        provider.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("audius", "Audius"));
        provider.Setup(p => p.ResolveAsync(It.IsAny<ProviderTrackRef>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MediaResolutionResult.Playable(new ResolvedMedia(new ProviderTrackRef("audius", "two"),
                new Uri("https://example.invalid/two"))));
        var started = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r =>
        {
            if (!started.TrySetResult(r)) next.TrySetResult(r);
        });
        using var audio = new AudioService(engine.Object, Mock.Of<ITtsOutput>()) { Continuous = true };
        var broker = new MusicSourceBroker(provider.Object)
        {
            MediaUriValidator = (_, uri, _) => Task.FromResult(uri.AbsoluteUri == "https://example.invalid/two")
        };
        audio.BindMusicSessions(broker);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.SetBeforeAutoAdvanceCallback(_ => { end.TrySetResult(); return stop; });
        var track = Song("two", "Other", "Record").Online().ToTrack("");
        var first = new Track { Title = "First", FilePath = "first.wav" };
        if (wrap) audio.SetRepeatMode("list");
        audio.StartPlaybackContext(wrap ? [track, first] : [first, track], wrap ? 1 : 0);
        var generation = (await started.Task.WaitAsync(TimeSpan.FromSeconds(3))).Generation;
        await audio.PrepareNextAsync(generation);
        await audio.PrepareNextAsync(generation);
        provider.Verify(p => p.ResolveAsync(It.IsAny<ProviderTrackRef>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(track.FilePath);
        Assert.False(next.Task.IsCompleted);
        if (toggleSource)
        {
            broker.ConfigureProviders([], ["audius"]);
            broker.ConfigureProviders([], []);
            audio.SetTrackUrlResolver((t, _) => Task.FromResult<TrackUrlResolution?>(
                new("https://example.invalid/fresh", t.SourceId)));
        }
        if (manual) audio.Next();
        else
        {
            engine.Raise(e => e.EndReached += null, generation);
            await end.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        if (stop) Assert.False(next.Task.IsCompleted);
        else Assert.Equal(toggleSource ? "https://example.invalid/fresh" : "https://example.invalid/two",
            (await next.Task.WaitAsync(TimeSpan.FromSeconds(3))).Source);
    }
}
