using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

namespace AIRadio.Core.Tests;

public sealed class RecentMusicHistoryTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("recent-music-");
    private RecentMusicHistory Open() => new(new FixedAppPaths(_dir.FullName));
    public void Dispose() => _dir.Delete(true);

    private static Track Song(string id) => new()
    {
        SourceId = id, Title = "Example", Artist = "Singer",
        FilePath = $"https://example.invalid/{id}?token=secret",
        ProviderMetadata = new() { ["album_id"] = "123", ["cookie"] = "secret" }
    };

    [Fact]
    public async Task ClosingImmediatelyAfterPlayingPersistsTheLastSong()
    {
        var store = Open();
        using (var audio = new AudioService(new Mock<IPlaybackEngine>().Object, new NullTtsOutput()) { RecentMusic = store })
            store.Record(Song("audius:last"));
        Assert.True(store.DrainAsync().IsCompleted);
        Assert.Equal("audius:last", Assert.Single(await Open().ReadAsync()).SourceId);
    }

    [Fact]
    public async Task OnlyCurrentPlayingEventRecordsAndResumeDoesNotUndoClear()
    {
        var store = Open();
        var engine = new Mock<IPlaybackEngine>();
        int generation = 0;
        engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
            .Callback<PlaybackMediaRequest>(r => generation = r.Generation);
        using var audio = new AudioService(engine.Object, new NullTtsOutput()) { RecentMusic = store };
        audio.PlayTrack(Song("audius:old"));
        int stale = generation;
        audio.PlayTrack(Song("audius:new"));
        Assert.NotEqual(stale, generation);
        engine.Raise(e => e.Playing += null, stale);
        Assert.Empty(await store.ReadAsync());
        engine.Raise(e => e.Playing += null, generation);
        Assert.Equal("audius:new", Assert.Single(await store.ReadAsync()).SourceId);
        await store.ClearAsync();
        engine.Raise(e => e.Playing += null, generation);
        Assert.Empty(await store.ReadAsync());
        Assert.Equal("audius:new", audio.CurrentTrack?.SourceId);
    }

    [Fact]
    public async Task ReloadKeepsNewestUniqueTracksAndNoStreamCredentials()
    {
        var store = Open();
        store.Record(Song("plugin.example:tone"));
        store.Record(Song("plugin.example:TONE"));
        store.Record(Song("local:123"));
        store.Record(Song("plugin.example:tone"));
        store.Record(Song("radio-browser:test"));
        store.Record(Song("podcast:test"));
        store.Record(Song("plugin.example:bad?token=secret"));
        var preview = Song("audius:preview");
        preview.IsPreviewStream = true;
        store.Record(preview);
        Assert.Equal(3, (await store.ReadAsync()).Length);
        var restored = await Open().ReadAsync();
        Assert.Equal(new[] { "plugin.example:tone", "local:123", "plugin.example:TONE" }, restored.Select(t => t.SourceId));
        Assert.Equal("123", restored[0].ProviderMetadata["album_id"]);
        Assert.Empty(restored[0].FilePath);
        Assert.DoesNotContain("secret", File.ReadAllText(Assert.Single(_dir.GetFiles()).FullName));
    }

    [Fact]
    public async Task BoundAndOrderedClearSurviveRestart()
    {
        var store = Open();
        for (int i = 0; i <= RecentMusicHistory.Limit; i++) store.Record(Song($"audius:{i}"));
        var tracks = await store.ReadAsync();
        Assert.Equal(RecentMusicHistory.Limit, tracks.Length);
        Assert.Equal("audius:1", tracks[^1].SourceId);
        store.Record(Song("audius:before"));
        var clear = store.ClearAsync();
        store.Record(Song("audius:after"));
        await clear;
        Assert.Single(await store.ReadAsync());
        Assert.Equal("audius:after", Assert.Single(await Open().ReadAsync()).SourceId);
    }

    [Fact]
    public async Task CorruptFileAndImportedPlaylistGuidNeverRestoreArbitraryPaths()
    {
        File.WriteAllText(Path.Combine(_dir.FullName, "recent-music.json"), "{");
        var store = Open();
        Assert.Empty(await store.ReadAsync());
        var track = new Track { Title = "Local", FilePath = Path.Combine(_dir.FullName, "private.mp3") };
        store.Record(track);
        Assert.Single(await store.ReadAsync());
        var saved = Assert.Single(await Open().ReadAsync());
        Assert.Null(saved.SourceId);
        Assert.Equal(track.Id, saved.Id);
        Assert.Empty(saved.FilePath);
        Assert.DoesNotContain("private.mp3", File.ReadAllText(Assert.Single(_dir.GetFiles()).FullName));
    }
}
