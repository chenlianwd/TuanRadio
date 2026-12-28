using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

namespace AIRadio.Core.Tests;

public sealed class StationTasteTests
{
    private readonly Mock<IMusicSearchService> _search = new();
    private readonly Mock<ILLMService> _llm = new();
    private readonly RecommendationService _service;
    private static OnlineTrack Song(string title, string artist) =>
        new() { Id = "audius:" + title, Title = title, Artist = artist, Source = "audius" };

    public StationTasteTests()
    {
        _service = new(_llm.Object, _search.Object);
        _search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/test");
    }

    [Theory]
    [InlineData("播放《多来点老歌》")]
    [InlineData("播放《换点轻松的》")]
    [InlineData("不要多放点老歌")]
    [InlineData("不要换点轻松的")]
    [InlineData("多来点老歌，再把音量调低")]
    [InlineData("来点轻松的，顺便下一首")]
    [InlineData("为什么今天别放这么伤感的？")]
    [InlineData("听一首老歌")]
    [InlineData("来一首提神的歌")]
    public void SpecificRequestsAreNotIntercepted(string text) => Assert.Null(StationTasteRules.Parse(text));

    [Theory]
    [InlineData("来点老歌", StationTaste.Classics)]
    [InlineData("classic oldies!", StationTaste.Classics)]
    [InlineData("少放点悲伤的", StationTaste.Brighter)]
    [InlineData("play something cheerful.", StationTaste.Brighter)]
    [InlineData("换点轻松的。", StationTaste.Gentler)]
    [InlineData("something relaxing", StationTaste.Gentler)]
    [InlineData("提神一点！", StationTaste.Upbeat)]
    [InlineData("来点节奏感强的", StationTaste.Upbeat)]
    [InlineData("play something upbeat", StationTaste.Upbeat)]
    [InlineData("恢复默认", StationTaste.Default)]
    [InlineData("back to normal", StationTaste.Default)]
    [InlineData("clear preference", StationTaste.Default)]
    internal void NaturalPhrasesMapToExpectedStationTaste(string text, StationTaste expected) =>
        Assert.Equal(expected, StationTasteRules.Parse(text));

    [Fact]
    public async Task ArtistsAreSpacedWithoutExtraRequestsOrLosingSmallCatalogs()
    {
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(
            [Song("One", "Alpha"), Song("Two", "ALPHA"), Song("Three", "Beta"), Song("Four", "Beta")]);
        var program = await _service.CreateProgramAsync(new() { SkipLlm = true });
        Assert.Equal(new[] { "Alpha", "Beta", "ALPHA", "Beta" }, program.Tracks.Select(t => t.Track.Artist));
        _search.Verify(s => s.SearchAsync(It.IsAny<string>(), 8), Times.Once);
        _search.Verify(s => s.GetPlayUrlAsync(It.IsAny<string>()), Times.Exactly(4));
    }

    [Fact]
    public async Task AutomaticOpeningChangesArtistButExplicitSimilarityKeepsOriginalOrder()
    {
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync([Song("One", "Ａlpha"), Song("Two", "Beta")]);
        var request = new RecommendationRequest { SkipLlm = true, CurrentTrack = new() { Title = "Start", Artist = "alpha" } };
        Assert.Equal("Two", Assert.Single((await _service.CreateOpeningProgramAsync(request, default)).Tracks).Track.Title);
        request.UserIntentKey = RecommendationIntentKeys.SimilarToCurrent;
        Assert.Equal("One", Assert.Single((await _service.CreateOpeningProgramAsync(request, default)).Tracks).Track.Title);
    }

    [Fact]
    public async Task SwitchDuringForegroundSearchDropsStaleResultAndResetRestoresPreviousMood()
    {
        var pending = new TaskCompletionSource<List<OnlineTrack>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.SetMoodBias("calm");
        var calls = new List<string>();
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).Returns((string query, int _) =>
        {
            calls.Add(query);
            return calls.Count == 1 ? pending.Task : Task.FromResult(new List<OnlineTrack> { Song("Fresh", "Beta") });
        });
        var request = new RecommendationRequest { SkipLlm = true };
        var opening = _service.CreateOpeningProgramAsync(request, default);
        Assert.Single(calls);
        _service.AdjustStation(StationTaste.Classics);
        pending.SetResult([Song("Old", "Alpha")]);
        Assert.Equal("Fresh", Assert.Single((await opening).Tracks).Track.Title);
        Assert.Equal(StationTaste.Classics.Query(), calls[1]);
        _service.AdjustStation(StationTaste.Default);
        Assert.Null(_service.CurrentProgram);
        await _service.CreateOpeningProgramAsync(request, default);
        Assert.Equal(calls[0], calls[2]);
    }

    [Fact]
    public async Task CrossSourceEditionIsDeferredButOtherArtistsAndLiveRecordingsStayDistinct()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var history = new RecentMusicHistory(new FixedAppPaths(dir.FullName));
            history.Record(new Track { SourceId = "jamendo:1", Title = "Dawn", Artist = "Alpha" });
            var station = new RecommendationService(_llm.Object, _search.Object) { LocalHistory = history };
            var request = new RecommendationRequest { SkipLlm = true, CurrentTrack = new() { Artist = "Other" } };
            var edition = Song("Dawn (Official Audio)", "Alpha");
            var live = Song("Dawn (Live)", "Alpha");
            _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync([edition, live]);
            var first = await station.CreateOpeningProgramAsync(request, default);
            Assert.Equal(live.Title, Assert.Single(first.Tracks).Track.Title);
            await history.ClearAsync();
            var reset = await station.CreateOpeningProgramAsync(request, default);
            Assert.Equal(edition.Title, Assert.Single(reset.Tracks).Track.Title);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ChangingTasteDiscardsReadyPrefetchAndLatestPreferenceWins()
    {
        var request = new RecommendationRequest { SkipLlm = true };
        var queries = new List<string>();
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync((string query, int _) =>
        {
            queries.Add(query);
            return new List<OnlineTrack> { Song($"Song{queries.Count}", "Alpha") };
        });
        await _service.CreateOpeningProgramAsync(request, default);
        Assert.True(await _service.PrefetchNextProgramIfLowAsync(request));
        _service.AdjustStation(StationTaste.Classics);
        _service.AdjustStation(StationTaste.Upbeat);
        var next = await _service.GetOpeningTrackAsync(request, default);
        Assert.Equal(StationTaste.Upbeat.Query(), queries.Last());
        Assert.Equal("Song3", next?.Title);
    }

    [Fact]
    public async Task TasteSurvivesFocusAndDoesNotAffectExplicitRequests()
    {
        var calls = new List<string>();
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync((string query, int _) =>
        {
            calls.Add(query);
            return new List<OnlineTrack> { Song("Fresh", "Beta") };
        });
        _service.UpdateSceneMode(RadioSceneMode.Focus);
        _service.AdjustStation(StationTaste.Classics);
        await _service.CreateOpeningProgramAsync(new() { SkipLlm = true }, default);
        _service.UpdateSceneMode(RadioSceneMode.Default);
        await _service.CreateOpeningProgramAsync(new() { SkipLlm = true, UserIntent = "specific" }, default);
        await _service.CreateOpeningProgramAsync(new() { SkipLlm = true }, default);
        Assert.NotEqual(StationTaste.Classics.Query(), calls[0]);
        Assert.NotEqual(StationTaste.Classics.Query(), calls[1]);
        Assert.Equal(StationTaste.Classics.Query(), calls[2]);
    }

    [Fact]
    public async Task BrighterPreferenceReachesModelAndFiltersSadTitlesBeforeResolution()
    {
        _service.AdjustStation(StationTaste.Brighter);
        _llm.Setup(l => l.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>())).ReturnsAsync("example");
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(
            [Song("悲伤故事", "A"), Song("Sad Song", "B"), Song("Morning", "C")]);
        var program = await _service.CreateOpeningProgramAsync(new(), default);
        Assert.Equal("Morning", Assert.Single(program.Tracks).Track.Title);
        _llm.Verify(l => l.ChatAsync(It.Is<string>(prompt => prompt.Contains(StationTaste.Brighter.Hint())),
            It.IsAny<List<ChatMessage>>()), Times.Once);
        _search.Verify(s => s.GetPlayUrlAsync(It.IsAny<string>()), Times.Once);
    }
}
