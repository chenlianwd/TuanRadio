using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests;

public class BatchRematchTests
{
    private static OnlineTrack Song(string id, string artist = "Singer", string album = "Album", long duration = 180000)
        => new() { Id = id, Title = "Song", Artist = artist, Album = album, DurationMs = duration };

    [Fact]
    public void ConfidenceRequiresUniqueConsistentMetadata()
    {
        var original = Song("netease:old").ToTrack("");
        var row = new RematchRow(original, LegacyTrackMatch.FromTrack(original)!);
        var choice = Song("audius:1", duration: 185000);
        row.Complete(new([choice, choice, Song("kugou:old")], []));
        Assert.Same(choice, row.Recommended);
        Assert.Null(row.Selected);
        choice.ProviderMetadata["version"] = "Live";
        row.Complete(new([choice], []));
        Assert.Null(row.Recommended);
        choice.ProviderMetadata.Clear();
        row.Complete(new([choice, Song("audius:2", "")], []));
        Assert.Null(row.Recommended);
        row.Complete(new([choice, Song("audius:2")], []));
        Assert.Null(row.Recommended);
        foreach (var track in new[] { Song("audius:1", ""), Song("audius:2", "Other"),
            Song("audius:3", album: "Live"), Song("audius:4", duration: 0), Song("audius:5", duration: 185001) })
        {
            row.Complete(new([track], []));
            Assert.Null(row.Recommended);
        }
        row.Complete(new([choice], [new SourceSearchStatus("Other", "timeout", 0, null)]));
        Assert.Null(row.Recommended);
    }

    [Fact]
    public async Task PauseDiscardsLateResultAndResumeSkipsCompletedRows()
    {
        var broker = new Mock<IMusicSourceBroker>();
        var late = new TaskCompletionSource<SearchOutcome>();
        var found = new SearchOutcome([Song("audius:1")], []);
        broker.SetupSequence(x => x.SearchAcrossProvidersWithReportAsync("Song Singer", 10, "audius", It.IsAny<CancellationToken>()))
            .ReturnsAsync(found).Returns(late.Task).ReturnsAsync(new SearchOutcome([], [])).ReturnsAsync(found);
        using var batch = new BatchRematch([Song("netease:1").ToTrack(""), Song("kugou:2").ToTrack("")],
            broker.Object, "audius", "", (_, _) => Task.FromResult(false), TimeSpan.Zero);
        var task = batch.SearchAsync();
        batch.Pause();
        late.SetResult(found);
        await task;
        Assert.True(batch.Rows[0].Searched);
        Assert.False(batch.Rows[1].Searched);
        batch.SelectRecommended();
        await batch.SearchAsync();
        Assert.True(batch.Rows[1].Retryable);
        await batch.SearchAsync(true);
        Assert.NotNull(batch.Rows[1].Recommended);
        Assert.NotNull(batch.Rows[0].Selected);
        batch.Rows[0].Choose(null, skip: true);
        batch.SelectRecommended();
        Assert.Null(batch.Rows[0].Selected);
        Assert.NotNull(batch.Rows[1].Selected);
        batch.Rows[0].Choose(null);
        batch.SelectRecommended();
        Assert.NotNull(batch.Rows[0].Selected);
        broker.Raise(b => b.ProviderConfigurationChanged += null, EventArgs.Empty);
        Assert.True(batch.Closed);
    }

    [Fact]
    public async Task PreviewAndFailedCommitKeepSelectionForRetry()
    {
        var broker = new Mock<IMusicSourceBroker>();
        var choice = Song("audius:1");
        var resolved = new ResolveTrackResult("https://example.invalid/song", new("audius", "1"), "Audius", new Dictionary<string,string>());
        broker.SetupSequence(b => b.ResolveTrackAsync(It.IsAny<OnlineTrack>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(resolved with { IsPreview = true }).ReturnsAsync(resolved with { FellBack = true })
            .ReturnsAsync(resolved).ReturnsAsync(resolved);
        int writes = 0;
        using var batch = new BatchRematch([Song("netease:1").ToTrack("")], broker.Object, null, "",
            (_, _) => Task.FromResult(++writes == 2), TimeSpan.Zero);
        var row = Assert.Single(batch.Rows);
        row.Complete(new([choice], []));
        batch.SelectRecommended();
        await batch.SaveAsync();
        await batch.SaveAsync();
        Assert.Equal(0, writes);
        await batch.SaveAsync();
        Assert.False(row.Saved);
        Assert.Same(choice, row.Selected);
        await batch.SaveAsync();
        await batch.SaveAsync();
        Assert.True(row.Saved);
        Assert.Equal(2, writes);
    }

    [Fact]
    public async Task LargeBatchPauseResumeRetryDeselectAndIdempotentSavePreservesOriginals()
    {
        var originals = Enumerable.Range(1, 18)
            .Select(i => new OnlineTrack
            {
                Id = (i % 2 == 0 ? "netease:" : "kugou:") + i,
                Title = $"Song {i}",
                Artist = $"Artist {i}",
                Album = $"Album {i}",
                DurationMs = 180_000
            }.ToTrack(""))
            .ToList();
        var originalSnapshots = originals.Select(t => (t.SourceId, t.Title, t.Artist)).ToArray();

        int searchCalls = 0;
        var pauseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstPassFailsEven = true;

        var broker = new Mock<IMusicSourceBroker>();
        broker.Setup(b => b.SearchAcrossProvidersWithReportAsync(It.IsAny<string>(), 10, null, It.IsAny<CancellationToken>()))
            .Returns<string, int, string?, CancellationToken>(async (query, _, _, ct) =>
            {
                var call = Interlocked.Increment(ref searchCalls);
                var num = int.Parse(query.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
                if (call == 5)
                {
                    pauseGate.TrySetResult();
                    await pauseRelease.Task.WaitAsync(ct);
                }
                if (firstPassFailsEven && num % 4 == 0)
                    return new SearchOutcome([], []);
                var cand = new OnlineTrack
                {
                    Id = $"audius:new-{num}",
                    Title = $"Song {num}",
                    Artist = $"Artist {num}",
                    Album = $"Album {num}",
                    DurationMs = 180_000
                };
                return new SearchOutcome([cand], []);
            });
        broker.Setup(b => b.ResolveTrackAsync(It.IsAny<OnlineTrack>(), true, It.IsAny<CancellationToken>()))
            .Returns<OnlineTrack, bool, CancellationToken>((track, _, _) => Task.FromResult<ResolveTrackResult?>(
                new ResolveTrackResult($"https://example.invalid/{track.Id}.mp3",
                    ProviderTrackRef.FromSourceId(track.Id)!, "Audius", new Dictionary<string, string>())));

        var committedIds = new List<string>();
        using var batch = new BatchRematch(originals, broker.Object, null, "Library",
            (editions, _) =>
            {
                foreach (var e in editions) committedIds.Add(e.Candidate.Id);
                return Task.FromResult(true);
            }, TimeSpan.Zero);

        // 1. Start large batch, pause mid-way (at item 5).
        var searchTask = batch.SearchAsync();
        await pauseGate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        batch.Pause();
        pauseRelease.SetResult();
        await searchTask;
        Assert.Equal(4, batch.Rows.Count(r => r.Searched));

        // 2. Resume completes the remaining 14 items without re-searching the first 4.
        await batch.SearchAsync();
        Assert.All(batch.Rows, r => Assert.True(r.Searched));
        var retryableBefore = batch.Rows.Count(r => r.Retryable);
        Assert.Equal(4, retryableBefore); // 4, 8, 12, 16

        // 3. Retry unmatched fills the 4 previously unmatched rows.
        firstPassFailsEven = false;
        await batch.SearchAsync(retry: true);
        Assert.Equal(0, batch.Rows.Count(r => r.Retryable));
        Assert.All(batch.Rows, r => Assert.NotNull(r.Recommended));

        // 4. Select strong matches -> Deselect all -> verify cleared -> re-select first 6 and save.
        batch.SelectRecommended();
        Assert.Equal(18, batch.Rows.Count(r => r.Selected != null));
        foreach (var row in batch.Rows) row.Choose(null);
        Assert.Equal(0, batch.Rows.Count(r => r.Selected != null));

        foreach (var row in batch.Rows.Take(6)) row.Choose(row.Recommended);
        await batch.SaveAsync();
        Assert.Equal(6, committedIds.Count);
        Assert.Equal(6, batch.Rows.Count(r => r.Saved));

        // 5. Saving again with remaining selections must NOT re-write already-saved 6 items, and originals stay untouched!
        batch.SelectRecommended();
        Assert.Equal(12, batch.Rows.Count(r => r.Selected != null));
        await batch.SaveAsync();
        Assert.Equal(18, committedIds.Count);
        Assert.Equal(18, committedIds.Distinct().Count());
        Assert.All(batch.Rows, r => Assert.True(r.Saved));
        await batch.SaveAsync();
        Assert.Equal(18, committedIds.Count);
        Assert.Equal(originalSnapshots, originals.Select(t => (t.SourceId, t.Title, t.Artist)).ToArray());
    }
}
