using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

namespace AIRadio.Core.Tests;

public sealed class StationPlaybackTests
{
    [Fact]
    public async Task RecentListeningRanksLocallyBeforeProfileThresholdAndExpires()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var now = new DateTime(2026, 12, 31, 9, 0, 0);
            using var profile = new ListeningProfileService(SlowModel(), new FixedAppPaths(dir.FullName), () => now);
            await profile.LoadAsync(default);
            var station = new RecommendationService(SlowModel(), Catalog("A", "B", "C", "D"), profile);
            void Record(string artist, string title, ListeningEventType type) =>
                profile.RecordEvent(new() { Artist = artist, Title = title, Type = type });
            async Task<string> Order(string intent = "", bool favorite = false) =>
                string.Concat((await station.CreateProgramAsync(new()
                {
                    SkipLlm = true, UserIntent = intent,
                    Favorites = favorite ? [new Track { Artist = "B", Title = "Saved" }] : []
                })).Tracks.Select(t => t.Track.Artist));
            Record("A", "First", ListeningEventType.Skipped);
            Record("A", "First", ListeningEventType.Skipped);
            Assert.Equal("ABCD", await Order());
            Record("A", "Second", ListeningEventType.Skipped);
            Record("C", "Third", ListeningEventType.Completed);
            Record("D", "Fourth", ListeningEventType.Like);
            Assert.False(profile.GetSnapshot().MeetsInjectionThreshold);
            Assert.Equal("DCBA", await Order());
            Assert.Equal("ABCD", await Order("explicit request"));
            profile.Enabled = false;
            Assert.Equal("ABCD", await Order(favorite: true));
            profile.Enabled = true;
            now = now.AddHours(25);
            Assert.Equal("ABCD", await Order());
            Assert.Equal("BACD", await Order(favorite: true));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SpacingLooksAheadToAvoidStrandingTheSameArtistAtTheEnd()
    {
        var picks = new[] { "A", "B", "C", "C", "C" }.Select(a =>
            new RecommendedTrack { IsPlayable = true, Track = new() { Artist = a, Title = a } }).ToList();
        RecommendationService.SpaceArtists(picks, null, _ => false);
        Assert.Equal("CACBC", string.Concat(picks.Select(p => p.Track.Artist)));
        picks[0].Track.Title = "A (爵士)";
        picks[1].Track.Title = "B (Jazz)";
        picks[2].Track.Title = "C (Rock)";
        var three = picks.Take(3).ToList();
        three[2].Track.Artist = "D";
        RecommendationService.SpaceArtists(three, null, _ => false);
        Assert.Equal("CDA", string.Concat(three.Select(p => p.Track.Artist)));
    }

    [Theory]
    [InlineData("zh")]
    [InlineData("en")]
    public void MatchingTitlesDoNotImplyACover(string language)
    {
        var current = new Track { Title = "Echo", Artist = "Ada" };
        var next = new Track { Title = "Echo", Artist = "Bert" };
        var text = DJService.BuildFallbackIntroduction(new DJProfile { Language = language },
            current, next, DateTime.Today, null, 0).Text;
        Assert.Contains("Ada", text);
        Assert.Contains("Bert", text);
        Assert.Equal(2, text.Split("Echo").Length);
        Assert.DoesNotContain("翻唱", text);
        Assert.DoesNotContain("cover", text);
    }

    [Fact]
    public async Task ArtistListPersistsAndEditsOnlyTheSelectedDj()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            ListeningProfileService Open() => new(Mock.Of<ILLMService>(), new FixedAppPaths(dir.FullName));
            using (var first = Open())
            {
                await first.LoadAsync(default);
                Assert.True(first.RememberArtist("a", "One"));
                Assert.True(first.RememberArtist("b", "Other"));
                Assert.True(await first.TryFlushAsync(default));
            }
            using (var second = Open())
            {
                await second.LoadAsync(default);
                Assert.Equal(["One"], second.RememberedArtists("a"));
                Assert.True(second.RememberArtist("a", "Two"));
                Assert.True(second.RememberArtist("a", "ONE"));
                Assert.True(second.UpdateArtist("a", "Two", "Three"));
                Assert.False(second.UpdateArtist("a", "Two", "Stale"));
                Assert.False(second.UpdateArtist("a", "Three", "bad\nname"));
                Assert.Equal(["Three", "ONE"], second.RememberedArtists("a"));
                Assert.True(await second.TryFlushAsync(default));
            }
            using var third = Open();
            await third.LoadAsync(default);
            Assert.Equal(["Three", "ONE"], third.RememberedArtists("a"));
            Assert.True(third.UpdateArtist("a", "Three", null));
            Assert.Equal(["ONE"], third.RememberedArtists("a"));
            for (var i = 1; i < 8; i++) Assert.True(third.RememberArtist("a", $"Singer{i}"));
            Assert.False(third.RememberArtist("a", "Over limit"));
            Assert.True(third.RememberArtist("a", null));
            Assert.Empty(third.RememberedArtists("a"));
            Assert.Equal(["Other"], third.RememberedArtists("b"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DraftKeepsLockedSlotsAndDoesNotModifySource()
    {
        RadioProgram Picks(params string[] names) => new()
        {
            Tracks = names.Select(n => new RecommendedTrack { Track = new Track { Title = n }, IsPlayable = true }).ToList()
        };
        var source = Picks("A", "B", "C");
        var draft = new ProgramDraft(source);
        draft.Toggle(1);
        Assert.False(draft.Move(1, 1));
        Assert.True(draft.Move(0, 1));
        Assert.Equal(["C", "B", "A"], draft.Items.Select(p => p.Track.Title));
        Assert.Equal(1, draft.Replace(Picks("D")));
        Assert.Equal(["D", "B", "A"], draft.Items.Select(p => p.Track.Title));
        Assert.Equal(["A", "B", "C"], source.Tracks.Select(p => p.Track.Title));
        Assert.Equal(4, draft.Replace(Picks("E", "F", "G", "H", "I")));
        Assert.Equal(["E", "B", "F", "G", "H"], draft.Items.Select(p => p.Track.Title));
        foreach (var i in new[] { 0, 2, 3, 4 }) draft.Toggle(i);
        Assert.Equal(0, draft.AvailableSlots);
        Assert.Equal(0, draft.Replace(Picks("Z")));
    }

    [Fact]
    public async Task DraftRefreshSkipsQueueCurrentAndLockedTracksWithoutStartingPlayback()
    {
        static Track Song(string artist) => new() { SourceId = "audius:" + artist, Title = "Song " + artist, Artist = artist };
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.PlaybackQueue).Returns([Song("B")]);
        audio.SetupGet(a => a.CurrentTrack).Returns(Song("C"));
        var model = SlowModel();
        var station = new RecommendationService(model, Catalog("A", "B", "C", "D", "E"))
            { QueryTimeout = TimeSpan.FromMilliseconds(25) };
        var workspace = new LibraryWorkspace(new FixedAppPaths(Path.GetTempPath()), audio.Object, station,
            () => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException());
        var draft = new ProgramDraft(new RadioProgram
            { Tracks = [new RecommendedTrack { Track = Song("A"), IsPlayable = true }] });
        draft.Toggle(0);
        Assert.Equal(2, await workspace.RefreshDraftAsync(draft, default));
        Assert.Equal("A", draft.Items[0].Track.Artist);
        Assert.Equal(["D", "E"], draft.Items.Skip(1).Select(p => p.Track.Artist).Order());
        Assert.Equal(0, await workspace.RefreshDraftAsync(draft, default));
        Mock.Get(model).Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Once);
        Assert.Null(station.CurrentProgram);
        audio.Verify(a => a.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), It.IsAny<int>(),
            It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
        Assert.True(workspace.PlayDraft(draft));
        audio.Verify(a => a.StartPlaybackContext(It.Is<IEnumerable<Track>>(tracks =>
            tracks.SequenceEqual(draft.Items.Select(p => p.Track))), 0, false, It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task AutomaticProgramsAvoidDuplicateRecordingsAndAdjacentArtistsAcrossCatalogOrders()
    {
        var rows = new[] { ("One", "A"), ("One (Official Audio)", "A"), ("Two", "A"),
            ("Three", "B"), ("Four", "C"), ("Five", "D") };
        for (var offset = 0; offset < rows.Length; offset++)
        {
            var results = rows.Select((r, i) => new OnlineTrack
            {
                Id = $"audius:{i}", Source = "audius", Title = r.Item1, Artist = r.Item2
            }).ToList();
            var catalog = Mock.Get(Catalog());
            catalog.Setup(s => s.SearchAsync(It.IsAny<string>(), 8))
                .ReturnsAsync(results.Skip(offset).Concat(results.Take(offset)).ToList());
            var station = new RecommendationService(SlowModel(), catalog.Object);
            var program = await station.CreateProgramAsync(new()
            {
                SkipLlm = true, CurrentTrack = new() { Artist = "A", Title = "Before" }
            });
            var tracks = program.Tracks.Where(p => p.IsPlayable).Select(p => p.Track).ToArray();
            Assert.Equal(5, tracks.Length);
            Assert.Single(tracks, t => t.Title.StartsWith("One", StringComparison.Ordinal));
            Assert.Equal(4, tracks.Select(t => t.Artist).Distinct().Count());
            var artists = tracks.Select(t => t.Artist).Prepend("A").ToArray();
            Assert.DoesNotContain(artists.Zip(artists.Skip(1)), pair => pair.First == pair.Second);
        }
    }

    [Fact]
    public async Task AutomaticQueryBurstUsesOneCallAndTimeoutDoesNotSuppressIntroductions()
    {
        var model = new Mock<ILLMService>();
        model.SetupSequence(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ReturnsAsync("Signal singer")
            .ThrowsAsync(new TimeoutException())
            .ReturnsAsync("Here comes the next track.");
        var now = new DateTime(2026, 12, 31, 15, 0, 0);
        var station = new RecommendationService(model.Object, Catalog("A", "B"), profile: null, clock: () => now);
        async Task Burst()
        {
            for (int i = 0; i < 10; i++)
                Assert.Contains((await station.CreateProgramAsync(new())).Tracks, track => track.IsPlayable);
        }
        await Burst();
        model.Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Once);
        now = now.AddSeconds(45);
        await Burst();
        model.Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Exactly(2));
        var dj = new DJService(model.Object);
        await dj.GenerateTrackIntroductionAsync(null, new Track { Artist = "A", Title = "Signal" });
        model.Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Exactly(3));
    }

    [Fact]
    public async Task AutomaticQueriesReuseOnlyMatchingDjAndPrompt()
    {
        var dj = "a";
        var now = new DateTime(2026, 12, 31, 12, 0, 0);
        var model = new Mock<ILLMService>();
        model.Setup(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>())).ReturnsAsync("Singer Signal");
        var station = new RecommendationService(model.Object, Catalog("Singer"), profile: null, clock: () => now)
            { ActiveDjId = () => dj };
        var request = new RecommendationRequest { UserIntentKey = RecommendationIntentKeys.ContinueStation };
        await station.CreateProgramAsync(request);
        now = now.AddSeconds(44);
        await station.CreateProgramAsync(request);
        model.Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Once);
        now = now.AddSeconds(1);
        await station.CreateProgramAsync(request);
        now = now.AddSeconds(-1);
        await station.CreateProgramAsync(request);
        model.Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Exactly(3));
        dj = "b";
        await station.CreateProgramAsync(request);
        await station.CreateProgramAsync(new() { UserIntent = "Something else" });
        model.Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Exactly(5));
    }

    [Fact]
    public async Task IntroductionTimeoutSkipsNextModelAttemptButHonorsCancellation()
    {
        var model = SlowModel();
        var dj = new DJService(model) { IntroductionTimeout = TimeSpan.FromMilliseconds(25) };
        var first = new Track { Title = "Morning", Artist = "Singer", Album = "First record" };
        var next = new Track { Title = "Evening", Artist = "Singer", Album = "First record" };
        await dj.GenerateTrackIntroductionAsync(null, first);
        Assert.Contains("First record", (await dj.GenerateTrackIntroductionAsync(first, next)).Text);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dj.GenerateTrackIntroductionAsync(first, next, new CancellationToken(true)));
        Mock.Get(model).Verify(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Once);
    }

    private static ILLMService SlowModel()
    {
        var model = new Mock<ILLMService>();
        model.Setup(m => m.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .Returns(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        return model.Object;
    }

    private static IMusicSearchService Catalog(params string[] artists)
    {
        var search = new Mock<IMusicSearchService>();
        search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(artists.Select(a =>
            new OnlineTrack { Id = "audius:" + a, Title = "Song " + a, Artist = a, Source = "audius" }).ToList());
        search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/fixture.wav");
        return search.Object;
    }

    [Fact]
    public async Task StalledModelFallsBackAndUserCancellationStillWins()
    {
        var dj = new DJService(SlowModel()) { IntroductionTimeout = TimeSpan.FromMilliseconds(30) };
        var next = new Track { Title = "Test track", Artist = "Singer" };
        var intro = await dj.GenerateTrackIntroductionAsync(null, next).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(next.Title, intro.Text);
        var station = new RecommendationService(SlowModel(), Catalog("A", "B")) { QueryTimeout = TimeSpan.FromMilliseconds(30) };
        var first = await station.GetNextTrackAsync(new()).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(first);
        Assert.DoesNotContain(station.RemainingProgram()!.Tracks, t => t.Track.Id == first.Id);
        Assert.Equal(2, station.CurrentProgram!.Tracks.Count);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dj.GenerateTrackIntroductionAsync(null, next, cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => station.GetNextTrackAsync(new(), cancel.Token));
    }

    [Fact]
    public async Task LocalRankingUsesAffinityButKeepsAvoidedArtistAsLastResort()
    {
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(p => p.GetSnapshot()).Returns(new ListenerProfileSnapshot
        {
            TotalEventsIngested = 60,
            TopArtists = [new() { Artist = "Fav" }, new() { Artist = "Alpha" }, new() { Artist = "Beta" }],
            AvoidArtists = [new() { Artist = "Skipped" }]
        });
        var station = new RecommendationService(SlowModel(), Catalog("Skipped", "Other", "Fav"), profile.Object);
        var program = await station.CreateProgramAsync(new() { SkipLlm = true });
        Assert.Equal(new[] { "Fav", "Other", "Skipped" }, program.Tracks.Select(t => t.Track.Artist));
    }

    [Fact]
    public async Task RememberedArtistOnlyAffectsThatDjsAutomaticRanking()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var profile = new ListeningProfileService(Mock.Of<ILLMService>(), new FixedAppPaths(dir.FullName));
            await profile.LoadAsync(default);
            Assert.True(profile.RememberArtist("a", "Second"));
            var dj = "a";
            var station = new RecommendationService(SlowModel(), Catalog("First", "Second"), profile) { ActiveDjId = () => dj };
            async Task<string> First(string intent = "") =>
                (await station.CreateProgramAsync(new() { SkipLlm = true, UserIntent = intent })).Tracks[0].Track.Artist;
            Assert.Equal("Second", await First());
            Assert.Equal("First", await First("specific song"));
            dj = "b";
            Assert.Equal("First", await First());
            dj = "a";
            Assert.True(profile.RememberArtist("a", null));
            Assert.Equal("First", await First());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExplicitStyleLabelsAreSpacedWithoutPromotingRecentSongs()
    {
        RecommendedTrack Pick(string artist, string genre) => new()
            { IsPlayable = true, Track = new() { Artist = artist, Title = $"{artist} ({genre})" } };
        List<RecommendedTrack> set = [Pick("A", "Jazz"), Pick("B", "Jazz"), Pick("C", "Rock"), Pick("D", "Folk")];
        RecommendationService.SpaceArtists(set, null, t => t.Artist == "C");
        Assert.Equal(new[] { "A", "D", "B", "C" }, set.Select(t => t.Track.Artist));
    }

    [Fact]
    public void TransitionUsesSharedAlbumOnlyWhenKnown()
    {
        var current = new Track { Title = "Before", Artist = "Singer", Album = "Record X" };
        var next = new Track { Title = "After", Artist = "Singer", Album = "Record X" };
        var text = DJService.BuildFallbackIntroduction(new DJProfile(), current, next, DateTime.Today, null, 2).Text;
        Assert.Contains("Record X", text);
        Assert.Contains("Before", text);
        Assert.Contains("After", text);
    }

    [Fact]
    public void ListRepeatPreviewWrapsAndUsesQueueBeforeRecommendations()
    {
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.PlaybackQueue).Returns([new() { Title = "Start" }, new() { Title = "End" }]);
        audio.SetupGet(a => a.PlaybackQueueIndex).Returns(1);
        audio.SetupGet(a => a.RepeatMode).Returns("list");
        Assert.Contains("Start → End", StationCompanion.Preview(audio.Object, null));
    }

    [Theory]
    [InlineData("Under Cover")]
    [InlineData("Hey DJ")]
    public void TitleEndingInOrdinaryWordsDoesNotBecomeAVersion(string title)
    {
        var track = new OnlineTrack { Title = title, Artist = "Singer" };
        Assert.False(CandidateRanker.IsUnwantedVersion(track));
        track.ProviderMetadata["version"] = "Original";
        Assert.False(CandidateRanker.IsUnwantedVersion(track));
        track.ProviderMetadata["version"] = "Cover";
        Assert.True(CandidateRanker.IsUnwantedVersion(track));
    }

    [Theory]
    [InlineData("伴奏")]
    [InlineData("Cover")]
    [InlineData("DJ Remix")]
    public void SeparateVersionMetadataPreventsWrongFallbackAndDeduplication(string version)
    {
        var original = new OnlineTrack { Title = "Song", Artist = "Singer" };
        var alternate = new OnlineTrack { Title = "Song", Artist = "Singer" };
        alternate.ProviderMetadata["version"] = version;
        Assert.True(CandidateRanker.IsUnwantedVersion(alternate));
        Assert.True(CandidateRanker.ConflictsWithRecording(original, alternate));
        Assert.True(CandidateRanker.ConflictsWithRecording(alternate, original));
        Assert.Equal(2, CandidateRanker.DeduplicateTracks([original, alternate]).Count);
    }

    [Fact]
    public void LibraryFilterCombinesArtistAlbumAndTitleInAnyOrder()
    {
        LibrarySong Song(string id) => new("audius:" + id, "Blue morning", "Duo", "Night", 10000, null, null, null);
        var fav = Song("one");
        var library = new MusicLibraryIndex(LibraryBundle.Empty with { Favorites = [fav] }, [Song("two")]);
        Assert.Equal(fav, Assert.Single(library.Search(" NIGHT  morning duo ", true)));
        Assert.Equal(2, library.Search("duo blue", false).Length);
        Assert.Empty(library.Search("duo missing", false));
    }
}
