using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

namespace AIRadio.Core.Tests;

public sealed class ListeningUpgradeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("listening-");
    private FixedAppPaths Paths => new(_dir.FullName);
    private static LibrarySong Example => new("audius:1", "Song", "Singer", "", 1000, null, null, null);

    [Fact]
    public void ExplicitRematchIncludesOnlyPortablePicksWithSafeDisplayFields()
    {
        var broker = Mock.Of<AIRadio.Desktop.Services.Music.IMusicSourceBroker>();
        var ws = new LibraryWorkspace(Paths, Mock.Of<IAudioService>(),
            new RecommendationService(Mock.Of<ILLMService>(), broker),
            () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        using var batch = ws.Rematch([Example, Example with { Id = "local:1" },
            Example with { Title = "https://example.invalid/private" }]);
        Assert.NotNull(batch);
        Assert.Equal("Song Singer", Assert.Single(batch.Rows).Match.Query);
    }

    [Fact]
    public async Task PortableHandoffIncludesProgressAndRemainingQueueWithoutPrivateTracks()
    {
        var audio = new Mock<IAudioService>();
        var first = Example.Online().ToTrack("");
        var next = (Example with { Id = "audius:2" }).Online().ToTrack("");
        var local = (Example with { Id = "local:private" }).Online().ToTrack("");
        audio.SetupGet(a => a.PlaybackQueue).Returns([next, first, local, next, first]);
        audio.SetupGet(a => a.PlaybackQueueIndex).Returns(1);
        audio.SetupGet(a => a.CurrentTrack).Returns(first);
        audio.SetupGet(a => a.CurrentPosition).Returns(TimeSpan.FromMilliseconds(550));
        var ws = new LibraryWorkspace(Paths, audio.Object,
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        await ws.SaveHandoffAsync();
        var bundle = LibraryBundle.Decode((await ws.ExportSnapshotAsync()).Encode());
        var list = Assert.Single(bundle.Lists);
        Assert.Equal(550L, list.ResumeMs);
        Assert.Equal(new[] { "audius:1", "audius:2", "audius:1" }, list.Songs.Select(t => t.Id));
        Assert.Throws<InvalidDataException>(() => (bundle with { Lists = [list with { ResumeMs = -1 }] }).Encode());
    }

    [Fact]
    public async Task WeeklyRecapUsesOnlyRetainedLocalEventsAndHonorsLearningSwitch()
    {
        var now = new DateTime(2026, 12, 29, 13, 0, 0);
        using var profile = new ListeningProfileService(Mock.Of<ILLMService>(), Paths, () => now);
        await profile.LoadAsync(default);
        profile.Enabled = true;
        profile.RecordEvent(new() { Type = ListeningEventType.Played, Time = now.AddDays(-7), Artist = "Old" });
        profile.RecordEvent(new() { Type = ListeningEventType.Played, Time = now.AddDays(-6), Artist = "Recent" });
        Assert.Contains("Recent × 1", profile.WeeklyRecap());
        Assert.Contains(AppLanguage.T("收听 1 天", "Listening days: 1"), profile.WeeklyRecap());
        Assert.DoesNotContain("Old", profile.WeeklyRecap());
        profile.Enabled = false;
        Assert.DoesNotContain("Recent", profile.WeeklyRecap());
    }

    [Fact]
    public async Task SceneUsesChosenThemeWithoutReplacingActiveProgram()
    {
        var search = new Mock<IMusicSearchService>();
        search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(
            (string q, int _) => new List<OnlineTrack> { new() { Id = "audius:1", Title = q, Artist = "Group" } });
        search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/song");
        var service = new RecommendationService(Mock.Of<ILLMService>(), search.Object);
        var active = await service.CreateOpeningProgramAsync(new() { SkipLlm = true }, default);
        var scene = await service.BuildSceneAsync("Rainy jazz", default);
        Assert.Equal("Rainy jazz", scene.Tracks.First().Track.Title);
        Assert.Same(active, service.CurrentProgram);
    }

    [Fact]
    public async Task DailyOpeningWaitsForPlaybackAndDropsSupersededThemes()
    {
        var audio = new Mock<IAudioService>();
        using var changes = new System.Reactive.Subjects.Subject<Track?>();
        using var states = new System.Reactive.Subjects.Subject<PlaybackState>();
        var playing = false;
        var target = Example.Online().ToTrack("");
        audio.SetupGet(a => a.TrackChanged).Returns(changes);
        audio.SetupGet(a => a.StateChanged).Returns(states);
        audio.SetupGet(a => a.CurrentTrack).Returns(() => target);
        audio.SetupGet(a => a.IsPlaying).Returns(() => playing);
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = new LibraryWorkspace(Paths, audio.Object,
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask,
            (track, theme) => { opened.TrySetResult(theme); return Task.CompletedTask; });
        await workspace.PlayAsync(Example, "morning");
        target = Example.Online().ToTrack("");
        changes.OnNext(target);
        await workspace.PlayAsync(Example, "evening");
        states.OnNext(PlaybackState.Stopped);
        Assert.False(opened.Task.IsCompleted);
        playing = true;
        states.OnNext(PlaybackState.Playing);
        Assert.Equal("evening", await opened.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void PortableDataOmitsLocalPathsHeadersAndCredentialsAndRejectsFutureFormats()
    {
        var tracks = new[]
        {
            new Track { SourceId = "local:123", FilePath = "private" },
            new Track { SourceId = "opensubsonic:123" },
            new Track { SourceId = "audius:1", Title = "Song", Artist = "Singer", Duration = TimeSpan.FromSeconds(1),
                FilePath = "https://example.invalid/?secret", ProviderMetadata = new() { ["cookie"] = "private" } }
        };
        var bundle = LibraryBundle.Empty with { Favorites = LibrarySong.Export(tracks) };
        var decoded = LibraryBundle.Decode(bundle.Encode());
        Assert.Equal(Example, Assert.Single(decoded.Favorites));
        Assert.True(decoded.Additions(bundle).IsEmpty);
        Assert.Throws<InvalidDataException>(() => (bundle with { Version = 5 }).Encode());
        Assert.Throws<InvalidDataException>(() => (bundle with { Favorites = [Example with { Id = "local:123" }] }).Encode());
        Assert.Throws<InvalidDataException>(() => LibraryBundle.Decode(new byte[LibraryBundle.MaxBytes + 1]));
        Assert.Throws<System.Text.Json.JsonException>(() => LibraryBundle.Decode("{\"secret\":1}"u8.ToArray()));
    }

    [Fact]
    public void MissingPreferenceCannotSilentlyDisableSpeech()
    {
        var json = """{"Version":1,"Favorites":[],"Lists":[],"Hosts":[],"Preferences":{"RadioFx":true}}""";
        Assert.Throws<System.Text.Json.JsonException>(() => LibraryBundle.Decode(System.Text.Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public async Task SavingQueueCannotShadowAnExistingPlaylistInBackup()
    {
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.PlaybackQueue).Returns([Example.Online().ToTrack("")]);
        var original = new LibraryList("Mix", [Example with { Id = "audius:original" }]);
        var workspace = new LibraryWorkspace(Paths, audio.Object,
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(LibraryBundle.Empty with { Lists = [original] }),
            (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidDataException>(() => workspace.SaveQueueAsync("mix"));
        Assert.Equal(original.Songs, Assert.Single((await workspace.ExportSnapshotAsync()).Lists).Songs);
    }

    [Fact]
    public async Task FailedImportRollsBackAlreadyAppliedCategories()
    {
        var applied = new List<string>();
        var workspace = new LibraryWorkspace(Paths, Mock.Of<IAudioService>(),
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(LibraryBundle.Empty), (_, undo) =>
            {
                applied.Add("hosts");
                undo.Push(() => { applied.Clear(); return Task.CompletedTask; });
                throw new IOException();
            }, _ => Task.CompletedTask);
        var data = LibraryBundle.Empty with { Lists = [new("Mix", [Example])] };
        await Assert.ThrowsAsync<IOException>(() => workspace.CommitAsync(data, null));
        Assert.Empty(applied);
        Assert.Empty(await workspace.Library.ReadAsync());
    }

    [Fact]
    public async Task LocalOnlyNamesStillBlockImportAndStaleRemovalCannotDeleteReplacement()
    {
        var workspace = new LibraryWorkspace(Paths, Mock.Of<IAudioService>(),
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        var local = new LibraryList("Mix", [Example with { Id = "local:123" }]);
        await workspace.Library.UpdateAsync(_ => [local]);
        var incoming = LibraryBundle.Empty with { Lists = [new("mix", [Example])] };
        Assert.True(incoming.Additions(await workspace.MergeSnapshotAsync()).IsEmpty);
        Assert.Empty((await workspace.ExportSnapshotAsync()).Lists);
        await workspace.Library.UpdateAsync(_ => [new("Mix", [Example])]);
        await Assert.ThrowsAsync<LibraryChangedException>(() => workspace.Library.RemoveAsync(local));
        var replacement = Assert.Single(await workspace.Library.ReadAsync());
        Assert.Equal(Example, Assert.Single(replacement.Songs));
        await workspace.Library.RemoveAsync(replacement);
        Assert.Empty(await workspace.Library.ReadAsync());
    }

    [Fact]
    public async Task PreferenceChangeAfterPreviewRejectsMergeBeforeApplyingAnyCategory()
    {
        var current = LibraryBundle.Empty with { Preferences = new(true, false) };
        var workspace = new LibraryWorkspace(Paths, Mock.Of<IAudioService>(),
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(current), (_, _) => throw new IOException(), _ => Task.CompletedTask);
        var incoming = LibraryBundle.Empty with { Preferences = new(false, false), Favorites = [Example] };
        await Assert.ThrowsAsync<LibraryChangedException>(() => workspace.CommitAsync(incoming, new(true, true)));
    }

    [Fact]
    public void PairingCodeRejectsAmbiguousAddressesAndNonHexCharacters()
    {
        var field = new string('a', 32);
        Assert.Throws<InvalidDataException>(() => LibraryTransfer.ParseInvite($"127.1:3456/{field}/{field}"));
        Assert.Throws<InvalidDataException>(() => LibraryTransfer.ParseInvite($"8.8.8.8:3456/{field}/{field}"));
        Assert.Throws<FormatException>(() => LibraryTransfer.ParseInvite($"127.0.0.1:3456/{field}/拼{field[1..]}"));
        Assert.Throws<InvalidDataException>(() => LibraryTransfer.ParseInvite(new string(' ', 257)));
    }

    [Fact]
    public async Task RevokedInvitationClosesListener()
    {
        using var stop = new CancellationTokenSource();
        string? code = null;
        var listener = LibraryTransfer.ListenAsync(System.Net.IPAddress.Loopback, LibraryBundle.Empty,
            value => { code = value; stop.Cancel(); }, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listener);
        Assert.NotNull(code);
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() => LibraryTransfer.JoinAsync(code, null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => LibraryTransfer.JoinAsync("https://example.invalid", null, default));
    }

    public void Dispose() => _dir.Delete(true);

    [Fact]
    public async Task DailySlotsRetainPriorListsAndNeverStoreUrls()
    {
        var library = new ListeningLibrary(Paths);
        var day = new DateTime(2026, 12, 27);
        var hours = new List<int>();
        Task<RadioProgram> Generate(DateTime when, CancellationToken token)
        {
            hours.Add(when.Hour);
            return Task.FromResult(new RadioProgram { Tracks = [new() { IsPlayable = true, Track =
                new Track { SourceId = $"audius:{hours.Count}", Title = "Test", FilePath = "https://invalid/?secret" } }] });
        }
        await library.DailyAsync(day, false, false, Generate, default);
        await new ListeningLibrary(Paths).DailyAsync(day, false, false, Generate, default);
        await library.DailyAsync(day, false, true, Generate, default);
        await library.DailyAsync(day, true, false, Generate, default);
        await library.DailyAsync(day.AddDays(1), true, false, Generate, default);
        Assert.Null(await library.DailyAsync(day, true, true, (_, _) => Task.FromResult(new RadioProgram()), default));
        Assert.Equal(new[] { 8, 8, 20, 20 }, hours);
        Assert.Equal(4, (await library.ReadAsync()).Length);
        var manual = new LibraryList("2026-12-27 AM favorites", (await library.ReadAsync())[0].Songs);
        await library.UpdateAsync(all => [manual, .. all]);
        for (int i = 1; i <= 29; i++)
            await library.DailyAsync(day.AddDays(i), false, false, Generate, default);
        var retained = await library.ReadAsync();
        Assert.Equal(28, retained.Count(l => l.Generated));
        Assert.Equal(manual.Name, Assert.Single(retained, l => !l.Generated).Name);
        Assert.DoesNotContain("secret", File.ReadAllText(Assert.Single(_dir.GetFiles()).FullName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransferRejectsMatchingDirectionsAndAllowsFreshPairing(bool bothSend)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var data = LibraryBundle.Empty with { Preferences = new(true, false) };
        var outgoing = bothSend ? data : null;
        var ip = System.Net.IPAddress.Loopback;
        var invite = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = LibraryTransfer.ListenAsync(ip, outgoing, invite.SetResult, stop.Token);
        var client = LibraryTransfer.JoinAsync(await invite.Task.WaitAsync(stop.Token), outgoing, stop.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => server);
        await Assert.ThrowsAsync<InvalidDataException>(() => client);

        var retry = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server = LibraryTransfer.ListenAsync(ip, data, retry.SetResult, stop.Token);
        var code = await retry.Task.WaitAsync(stop.Token);
        Assert.NotEqual(await invite.Task, code);
        var received = await LibraryTransfer.JoinAsync(code, null, stop.Token);
        Assert.Null(await server);
        Assert.Equal(data.Preferences, received?.Preferences);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransferIsBidirectionalAndRequiresPreview(bool send)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var invite = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var data = LibraryBundle.Empty with { Preferences = new(true, false) };
        var server = LibraryTransfer.ListenAsync(System.Net.IPAddress.Loopback, send ? data : null, invite.SetResult, stop.Token);
        var code = await invite.Task.WaitAsync(stop.Token);
        if (send) code = code.Replace(".", "。 ").Replace(':', '：').Replace("/", "、 ");
        var client = LibraryTransfer.JoinAsync(code, send ? null : data, stop.Token);
        await Task.WhenAll(server, client);
        Assert.Equal(data.Preferences, (await server ?? await client)!.Preferences);
        Assert.False(File.Exists(Paths.GetAppDataPath("listening-library.json")));
    }

    [Theory]
    [InlineData(1, "audius:old")]
    [InlineData(2, "audius:new")]
    [InlineData(3, "audius:other")]
    public async Task OpeningSoftlyRanksLocalHistoryAndDoesNotAddRequests(int scenario, string expected)
    {
        var old = new OnlineTrack { Id = "audius:old", Title = "Song", Artist = "Singer" };
        var results = new List<OnlineTrack> { old };
        if (scenario == 2) results.Add(new() { Id = "audius:new", Title = "Another", Artist = "Singer" });
        if (scenario == 3) results.Add(new() { Id = "audius:other", Title = "Song", Artist = "Different" });
        var history = new RecentMusicHistory(Paths);
        history.Record(old.ToTrack(""));
        Assert.Single(await history.ReadAsync());
        var search = new Mock<IMusicSearchService>();
        search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(results);
        search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/song");
        var service = new RecommendationService(Mock.Of<ILLMService>(), search.Object) { LocalHistory = new(Paths) };
        var request = new RecommendationRequest { SkipLlm = true };
        var program = await service.CreateOpeningProgramAsync(request, default);
        Assert.Equal(expected, Assert.Single(program.Tracks).Track.SourceId);
        search.Verify(s => s.SearchAsync(It.IsAny<string>(), 8), Times.Once);
        search.Verify(s => s.GetPlayUrlAsync(It.IsAny<string>()), Times.Once);
        Assert.Empty(service.RecentlyPlayed);
        await service.LocalHistory.ClearAsync();
        Assert.Equal("audius:old", Assert.Single((await service.CreateOpeningProgramAsync(request, default)).Tracks).Track.SourceId);
    }

    [Fact]
    public async Task DailyNoteDistinguishesWeekdayAndWeekendAndLegacyJsonWithoutNoteDecodesCleanly()
    {
        var library = new ListeningLibrary(Paths);
        var weekday = new DateTime(2026, 12, 28); // Monday
        var weekend = new DateTime(2026, 12, 27); // Sunday

        Task<RadioProgram> Generate(DateTime when, CancellationToken _) =>
            Task.FromResult(new RadioProgram
            {
                Context = new ListeningContext { Mood = RecommendationService.BuildDailyMoodBias(when) },
                Tracks = [new() { IsPlayable = true, Track = new Track { SourceId = $"audius:{when:yyyyMMddHH}", Title = "T", Artist = "A" } }]
            });

        var weekdayAm = await library.DailyAsync(weekday, false, false, Generate, default);
        var weekendAm = await library.DailyAsync(weekend, false, false, Generate, default);
        var weekdayPm = await library.DailyAsync(weekday, true, false, Generate, default);
        var weekendPm = await library.DailyAsync(weekend, true, false, Generate, default);

        Assert.NotNull(weekdayAm?.Note);
        Assert.NotNull(weekendAm?.Note);
        Assert.NotNull(weekdayPm?.Note);
        Assert.NotNull(weekendPm?.Note);
        Assert.NotEqual(weekdayAm!.Note, weekendAm!.Note);
        Assert.NotEqual(weekdayPm!.Note, weekendPm!.Note);
        Assert.Equal("calm", RecommendationService.BuildDailyMoodBias(weekday.AddHours(20)));
        Assert.Equal("calm", RecommendationService.BuildDailyMoodBias(weekend.AddHours(8)));
        Assert.NotEqual(RecommendationService.BuildDailyMoodBias(weekday.AddHours(8)),
            RecommendationService.BuildDailyMoodBias(weekend.AddHours(8)));

        // Legacy JSON without Note field must decode cleanly under UnmappedMemberHandling.Disallow
        var legacyJson = """{"Version":1,"Favorites":[],"Lists":[{"Name":"2026-12-26 AM","Songs":[{"Id":"audius:1","Title":"Song","Artist":"Singer","Album":"","Duration":1000,"AlbumId":null,"Attribution":null,"License":null}],"Generated":true}],"Hosts":[],"Preferences":null}""";
        var decoded = LibraryBundle.Decode(System.Text.Encoding.UTF8.GetBytes(legacyJson));
        Assert.Null(Assert.Single(decoded.Lists).Note);
    }

    [Fact]
    public void BackupRejectsCorruptedJsonOversizedNotesAndNonPublicLinks()
    {
        var oversizedNoteList = new LibraryList("Mix", [Example], true, new string('x', 161));
        Assert.Throws<InvalidDataException>(() => (LibraryBundle.Empty with { Lists = [oversizedNoteList] }).Encode());
        var controlCharNoteList = new LibraryList("Mix", [Example], true, "line1\nline2");
        Assert.Throws<InvalidDataException>(() => (LibraryBundle.Empty with { Lists = [controlCharNoteList] }).Encode());
        Assert.Throws<System.Text.Json.JsonException>(() => LibraryBundle.Decode("{not-json"u8.ToArray()));

        var badAttribution = Example with { Attribution = "https://example.invalid/track?token=abc" };
        Assert.Throws<InvalidDataException>(() => (LibraryBundle.Empty with { Favorites = [badAttribution] }).Encode());

        var badLicense = Example with { License = "https://example.invalid/license#secret" };
        Assert.Throws<InvalidDataException>(() => (LibraryBundle.Empty with { Favorites = [badLicense] }).Encode());
    }
}
