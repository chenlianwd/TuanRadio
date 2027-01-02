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
    [InlineData(25, 1)]
    [InlineData(50, 3)]
    [InlineData(75, 4)]
    public async Task DiscoveryQuotaSurvivesCatalogRotation(int percent, int expectedNew)
    {
        var songs = Enumerable.Range(1, 8).Select(i => Song($"Song {i}", $"Artist {i}")).ToArray();
        for (var offset = 0; offset < songs.Length; offset++)
        {
            var results = songs.Skip(offset).Concat(songs.Take(offset)).ToList();
            _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(results);
            var station = new RecommendationService(_llm.Object, _search.Object);
            station.SetDiscovery(percent);
            var program = await station.CreateProgramAsync(new()
            {
                SkipLlm = true,
                Favorites = songs.Take(4).Select(s => new Track { Artist = s.Artist }).ToList()
            });
            var picks = program.Tracks.Where(p => p.IsPlayable).ToArray();
            Assert.Equal(5, picks.Length);
            Assert.Equal(new RecommendationService.SelectionStats(1, 5, 0, expectedNew, 0, 0), station.SessionSelection);
            Assert.Equal(5, picks.Select(p => p.Track.Title).Distinct().Count());
            Assert.Equal(expectedNew, picks.Count(p => p.SelectionBasis == "discovery"));
            Assert.Equal(5 - expectedNew, picks.Count(p => p.SelectionBasis == "familiar"));
        }
    }

    [Fact]
    public async Task FailedPrimaryIsReplacedByTheSameRecordingFromAnotherSourceOnce()
    {
        var attempts = 0;
        var primary = Song("Signal", "Singer");
        var backup = new OnlineTrack { Id = "jamendo:42", Source = "jamendo", Title = "Signal", Artist = "Singer" };
        primary.DjAlternatives = _ =>
        {
            attempts++;
            return Task.FromResult(new List<OnlineTrack> { backup, backup });
        };
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync([primary]);
        _search.Setup(s => s.GetPlayUrlAsync(primary.Id)).ReturnsAsync((string?)null);
        var pick = Assert.Single((await _service.CreateProgramAsync(new() { SkipLlm = true })).Tracks);
        Assert.True(pick.IsPlayable);
        Assert.Equal(backup.Id, pick.Track.SourceId);
        Assert.Equal(1, attempts);
        _search.Verify(s => s.GetPlayUrlAsync(backup.Id), Times.Once);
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
    [InlineData("今晚听点轻松的粤语老歌", StationTaste.GentleCantoneseClassics)]
    [InlineData("play upbeat cantonese songs", StationTaste.UpbeatCantonese)]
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
    public void DiscoveryExpiresAfterFourHoursAndResetLeavesTasteAlone()
    {
        var now = new DateTime(2026, 12, 31, 23, 0, 0);
        var station = new RecommendationService(_llm.Object, _search.Object, profile: null, clock: () => now);
        station.AdjustStation(StationTaste.Classics);
        station.StationFeedback("多探索新歌手", null);
        Assert.Equal(75, station.Discovery.Percent);
        Assert.Equal(now.AddHours(4), station.Discovery.Until);
        station.SetDiscovery(null);
        Assert.Null(station.Discovery.Percent);
        Assert.Equal(StationTaste.Classics, station.CurrentStationTaste);
        station.StationFeedback("均衡探索", null);
        now = now.AddHours(4);
        Assert.Null(station.Discovery.Percent);
        Assert.Null(station.Discovery.Until);
    }

    [Fact]
    public async Task FeedbackChangesRankingWithoutChangingManualSelection()
    {
        var request = new RecommendationRequest { SkipLlm = true, Favorites = [new() { Artist = "Beta" }] };
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync([Song("One", "Alpha"), Song("Two", "Beta")]);
        _service.StationFeedback("多听熟悉的歌手", null);
        var pick = Assert.Single((await _service.CreateOpeningProgramAsync(request, default)).Tracks);
        Assert.Equal("Beta", pick.Track.Artist);
        Assert.Equal("familiar", pick.SelectionBasis);
        _service.StationFeedback("最近别推荐这个歌手", pick.Track);
        Assert.Equal("Alpha", (await _service.GetOpeningTrackAsync(request, default))?.Artist);
        _service.StationFeedback("多来点类似的", pick.Track);
        Assert.Equal("Beta", (await _service.GetOpeningTrackAsync(request, default))?.Artist);
        var auto = _service.SessionSelection;
        Assert.Equal(1, auto.Preferred);
        Assert.Equal(1, auto.WithPreference);
        request.UserIntentKey = RecommendationIntentKeys.SimilarToCurrent;
        Assert.Equal("Alpha", Assert.Single((await _service.CreateOpeningProgramAsync(request, default)).Tracks).Track.Artist);
        Assert.Equal(auto, _service.SessionSelection);
    }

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
    public async Task AutomaticProgramKeepsOneStudioRecordingButPreservesLiveAndOtherArtists()
    {
        var studio = Song("Dawn", "Alpha");
        var edition = Song("Dawn (Official Audio)", "Alpha");
        var live = Song("Dawn (Live)", "Alpha");
        var other = new OnlineTrack { Id = "jamendo:other", Title = "Dawn", Artist = "Beta" };
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync([studio, edition, live, other]);
        var program = await _service.CreateProgramAsync(new RecommendationRequest { SkipLlm = true });
        Assert.Equal(3, program.Tracks.Count);
        foreach (var song in new[] { studio, live, other })
            Assert.Single(program.Tracks, x => x.IsPlayable && x.Track.SourceId == song.Id);
        _search.Verify(s => s.GetPlayUrlAsync(edition.Id), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedRecordingTriesAnotherSourceOnceAndLeavesOnlyOneEntry(bool backupWorks)
    {
        var primary = Song("Dawn", "Alpha");
        var backup = new OnlineTrack { Id = "jamendo:backup", Title = "Dawn", Artist = "Alpha" };
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync([primary, backup]);
        _search.Setup(s => s.GetPlayUrlAsync(primary.Id)).ReturnsAsync("");
        if (!backupWorks) _search.Setup(s => s.GetPlayUrlAsync(backup.Id)).ReturnsAsync("");
        var program = await _service.CreateProgramAsync(new RecommendationRequest { SkipLlm = true });
        var item = Assert.Single(program.Tracks);
        Assert.Equal(backupWorks, item.IsPlayable);
        Assert.Equal(backupWorks ? backup.Id : primary.Id, item.Track.SourceId);
        _search.Verify(s => s.GetPlayUrlAsync(primary.Id), Times.Once);
        _search.Verify(s => s.GetPlayUrlAsync(backup.Id), Times.Once);
    }

    [Fact]
    public async Task ExpiryDiscardsCurrentAndReadyPrefetchBeforeAutomaticPlayback()
    {
        var now = new DateTime(2026, 12, 29, 10, 0, 0);
        var station = new RecommendationService(_llm.Object, _search.Object, null, clock: () => now)
            { FavoriteArtistProvider = () => "FavoriteArtist" };
        var queries = new List<string>();
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync((string query, int _) =>
        {
            queries.Add(query);
            return new List<OnlineTrack> { Song($"Song{queries.Count}", "Alpha") };
        });
        var request = new RecommendationRequest { SkipLlm = true };
        station.AdjustStation(StationTaste.Cantonese);
        now += StationTasteRules.DefaultTtl - TimeSpan.FromMinutes(1);
        await station.CreateOpeningProgramAsync(request, default);
        Assert.True(await station.PrefetchNextProgramIfLowAsync(request));
        var expected = $"Song{queries.Count + 1}";
        now += TimeSpan.FromMinutes(1);
        Assert.Equal(expected, (await station.GetOpeningTrackAsync(request, default))?.Title);
        Assert.Contains("FavoriteArtist", queries.Last());
        Assert.False(station.HasPrefetchedProgram);
    }

    [Fact]
    public async Task ExpiryDuringSearchRebuildsBeforeReturning()
    {
        var now = new DateTime(2026, 12, 29);
        var station = new RecommendationService(_llm.Object, _search.Object, null, clock: () => now);
        station.AdjustStation(StationTaste.Classics);
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync((string query, int _) =>
        {
            now += StationTasteRules.DefaultTtl;
            return new List<OnlineTrack> { Song(query == StationTaste.Classics.Query() ? "Old" : "Fresh", "A") };
        });
        Assert.Equal("Fresh", (await station.GetOpeningTrackAsync(new() { SkipLlm = true }, default))?.Title);
    }

    [Fact]
    public async Task PreviewOfReadyProgramDoesNotConsumeNextSong()
    {
        var calls = 0;
        _search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(() =>
            new List<OnlineTrack> { Song($"Song{++calls}", "Alpha") });
        var request = new RecommendationRequest { SkipLlm = true };
        Assert.Equal("Song1", (await _service.GetOpeningTrackAsync(request, default))?.Title);
        Assert.True(await _service.PrefetchNextProgramIfLowAsync(request));
        var callsBeforePreview = calls;
        Assert.Equal("Song2", _service.RemainingProgram()!.Tracks.First().Track.Title);
        Assert.True(_service.HasPrefetchedProgram);
        Assert.Equal("Song2", (await _service.GetOpeningTrackAsync(request, default))?.Title);
        Assert.Equal(callsBeforePreview, calls);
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

    [Fact]
    public async Task TemporaryTaste_CoversCantoneseRelaxingReplaceCancelNaturalExpiryAndProfileIsolation()
    {
        var prevLang = AppLanguage.Current;
        AppLanguage.Apply("zh");
        try
        {
            Assert.Equal(StationTaste.Cantonese, StationTasteRules.Parse("今晚只听粤语"));
            Assert.Equal(StationTaste.Gentler, StationTasteRules.Parse("接下来轻松一点"));
            Assert.Equal(StationTaste.Default, StationTasteRules.Parse("恢复默认推荐"));
            Assert.Null(StationTasteRules.Parse("播放《今晚只听粤语》"));

            var now = new DateTime(2026, 12, 28, 21, 0, 0);
            // Strict profile mock: allows read-only GetSnapshot/RefreshDigestAsync; ANY write call would throw!
            var profile = new Mock<IListeningProfileService>(MockBehavior.Strict);
            profile.Setup(p => p.GetSnapshot()).Returns(new ListenerProfileSnapshot());
            profile.Setup(p => p.RefreshDigestAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

            var queries = new List<string>();
            var search = new Mock<IMusicSearchService>();
            search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8))
                .ReturnsAsync((string q, int _) =>
                {
                    queries.Add(q);
                    return [Song("Track-" + queries.Count, "Artist-" + queries.Count)];
                });
            search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/ok");

            var llmPrompts = new List<string>();
            var llm = new Mock<ILLMService>();
            llm.Setup(l => l.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
                .ReturnsAsync((string p, List<ChatMessage> _) => { llmPrompts.Add(p); return "陈奕迅 富士山下"; });

            var rec = new RecommendationService(llm.Object, search.Object, profile.Object, clock: () => now);
            var dj = new DJService(llm.Object, clock: () => now);

            // 1. "今晚只听粤语" activates Cantonese temporary taste.
            rec.AdjustStation(StationTaste.Cantonese);
            dj.UpdateStationTaste(StationTaste.Cantonese);
            Assert.Equal(StationTaste.Cantonese, rec.CurrentStationTaste);
            Assert.Equal(StationTaste.Cantonese, dj.GetActiveStationTaste());
            await rec.CreateOpeningProgramAsync(new RecommendationRequest { SkipLlm = true }, default);
            Assert.Equal(StationTaste.Cantonese.Query(), queries.Last());

            // 2. Replace with "接下来轻松一点" -> Gentler immediately overrides Cantonese.
            rec.AdjustStation(StationTaste.Gentler);
            dj.UpdateStationTaste(StationTaste.Gentler);
            Assert.Equal(StationTaste.Gentler, rec.CurrentStationTaste);
            await rec.CreateOpeningProgramAsync(new RecommendationRequest { SkipLlm = true }, default);
            Assert.Equal(StationTaste.Gentler.Query(), queries.Last());

            // 3. Explicit cancel restores default.
            rec.AdjustStation(StationTaste.Default);
            dj.UpdateStationTaste(StationTaste.Default);
            Assert.Equal(StationTaste.Default, rec.CurrentStationTaste);
            Assert.Equal(StationTaste.Default, dj.GetActiveStationTaste());

            // 4. Natural expiry after DefaultTtl (4 hours) clears both RecommendationService and DJService automatically.
            rec.AdjustStation(StationTaste.Cantonese);
            dj.UpdateStationTaste(StationTaste.Cantonese);
            now = now.Add(StationTasteRules.DefaultTtl).AddMinutes(1);
            Assert.Equal(StationTaste.Default, rec.CurrentStationTaste);
            Assert.Equal(StationTaste.Default, dj.GetActiveStationTaste());
            await rec.CreateOpeningProgramAsync(new RecommendationRequest { SkipLlm = true }, default);
            Assert.NotEqual(StationTaste.Cantonese.Query(), queries.Last());

            // Verify only read-only snapshot/refresh calls occurred and zero writes touched long-term profile.
            profile.Verify(p => p.GetSnapshot(), Times.AtLeastOnce);
            profile.Verify(p => p.RefreshDigestAsync(It.IsAny<CancellationToken>(), false), Times.AtLeastOnce);
            profile.VerifyNoOtherCalls();
        }
        finally
        {
            AppLanguage.Apply(prevLang);
        }
    }

    [Fact]
    public async Task PersonalizedPrograms_DifferentiateMorningCommuteLateNightHistoryFavoritesAndNewUser()
    {
        var prevLang = AppLanguage.Current;
        AppLanguage.Apply("zh");
        try
        {
            var queries = new List<string>();
            var search = new Mock<IMusicSearchService>();
            search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8))
                .ReturnsAsync((string q, int _) =>
                {
                    queries.Add(q);
                    return [Song("S-" + queries.Count, "Artist-" + queries.Count)];
                });
            search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/ok");

            // 1. Compare Morning, Commute, Late-Night contexts for a brand-new user (zero history & zero favorites).
            var newUserMorning = new RecommendationService(Mock.Of<ILLMService>(), search.Object, profile: null, clock: () => new DateTime(2026, 12, 28, 8, 0, 0));
            var morningProgram = await newUserMorning.CreateOpeningProgramAsync(new RecommendationRequest { SkipLlm = true }, default);
            Assert.Equal("morning", morningProgram.Context.TimeOfDay);
            Assert.Single(morningProgram.Tracks, t => t.IsPlayable);

            var newUserCommute = new RecommendationService(Mock.Of<ILLMService>(), search.Object, profile: null, clock: () => new DateTime(2026, 12, 28, 18, 15, 0));
            var commuteProgram = await newUserCommute.CreateOpeningProgramAsync(new RecommendationRequest { SkipLlm = true, UserIntent = "开车通勤" }, default);
            Assert.Equal("commute", commuteProgram.Context.Scene);
            Assert.Single(commuteProgram.Tracks, t => t.IsPlayable);

            var newUserLateNight = new RecommendationService(Mock.Of<ILLMService>(), search.Object, profile: null, clock: () => new DateTime(2026, 12, 29, 1, 30, 0));
            var lateNightProgram = await newUserLateNight.CreateOpeningProgramAsync(new RecommendationRequest { SkipLlm = true }, default);
            Assert.Equal("late-night", lateNightProgram.Context.TimeOfDay);
            Assert.Single(lateNightProgram.Tracks, t => t.IsPlayable);

            // 2. Favorites & recent history influence selection even without LLM.
            queries.Clear();
            var withFavs = new RecommendationService(Mock.Of<ILLMService>(), search.Object, profile: null, clock: () => new DateTime(2026, 12, 28, 20, 0, 0));
            await withFavs.CreateProgramAsync(new RecommendationRequest
            {
                SkipLlm = true,
                Favorites = [new Track { Title = "七里香", Artist = "周杰伦" }]
            });
            Assert.Contains(queries, q => q.Contains("周杰伦"));

            queries.Clear();
            var withHistory = new RecommendationService(Mock.Of<ILLMService>(), search.Object, profile: null, clock: () => new DateTime(2026, 12, 28, 20, 0, 0));
            withHistory.RecordPlayedTrack(new Track { Id = "h1", Title = "十年", Artist = "陈奕迅" });
            withHistory.RecordPlayedTrack(new Track { Id = "h2", Title = "红豆", Artist = "王菲" });
            await withHistory.CreateProgramAsync(new RecommendationRequest
            {
                SkipLlm = true,
                UserIntentKey = RecommendationIntentKeys.ContinueStation
            });
            Assert.Contains(queries, q => q.Contains("陈奕迅") && q.Contains("王菲"));
        }
        finally
        {
            AppLanguage.Apply(prevLang);
        }
    }

    [Fact]
    public async Task RecommendationDedup_RefillsSmallCatalogAndKeepsManualRequestsIntact()
    {
        var dir = Directory.CreateTempSubdirectory("rec-dedup-");
        try
        {
            var history = new RecentMusicHistory(new FixedAppPaths(dir.FullName));
            history.Record(new Track { SourceId = "audius:only", Title = "Only Song", Artist = "Solo Artist" });

            var search = new Mock<IMusicSearchService>();
            search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8))
                .ReturnsAsync([Song("Only Song", "Solo Artist")]);
            search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/only");

            var rec = new RecommendationService(Mock.Of<ILLMService>(), search.Object) { LocalHistory = history };
            // Small catalog: even when the sole candidate is in recent history, refill still produces a playable track.
            var smallProgram = await rec.CreateProgramAsync(new RecommendationRequest { SkipLlm = true });
            Assert.Single(smallProgram.Tracks, t => t.IsPlayable && t.Track.Title == "Only Song");

            // Manual explicit request for the same song is never suppressed by recent history.
            var manualProgram = await rec.CreateProgramAsync(new RecommendationRequest { SkipLlm = true, UserIntent = "Solo Artist Only Song" });
            Assert.Single(manualProgram.Tracks, t => t.IsPlayable && t.Track.Title == "Only Song");
            Assert.Equal(new RecommendationService.SelectionStats(1, 1, 1, 0, 0, 0), rec.SessionSelection);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
