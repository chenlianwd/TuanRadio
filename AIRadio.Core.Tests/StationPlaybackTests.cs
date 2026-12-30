using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

namespace AIRadio.Core.Tests;

public sealed class StationPlaybackTests
{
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
