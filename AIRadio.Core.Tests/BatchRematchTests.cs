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
}
