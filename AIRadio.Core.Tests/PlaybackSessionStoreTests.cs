using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Core.Tests;

public sealed class PlaybackSessionStoreTests
{
    [Fact]
    public async Task RoundTrip_PersistsStableSourceFieldsWithoutTemporaryUrlsOrCredentials()
    {
        var folder = Directory.CreateTempSubdirectory("tuanradio-playback-");
        try
        {
            var path = Path.Combine(folder.FullName, "playback-session.json");
            var store = new PlaybackSessionStore(path);
            var online = new Track
            {
                SourceId = "kugou:0123",
                Title = "Music",
                Duration = TimeSpan.FromMinutes(2),
                FilePath = "https://example.org/signed?secret=url",
                PlaybackHeaders = new PlaybackHeaders(Cookie: "private-cookie"),
                ProviderMetadata = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["album_id"] = "123",
                    ["album_audio_id"] = "456",
                    ["token"] = "private-token"
                }
            };
            var episode = new PodcastEpisode
            {
                EpisodeKey = "episode",
                Title = "Podcast",
                FeedUrl = "https://example.org/rss?secret=feed",
                AudioUrl = "https://example.org/enclosure?secret=audio"
            }.ToTrack();
            var saved = new PlaybackSessionSnapshot(PlaybackSessionSnapshot.CurrentVersion,
                PlaybackSessionTrack.Capture(online), 32_500,
                [PlaybackSessionTrack.Capture(online)!, PlaybackSessionTrack.Capture(episode)!],
                0, "Mix", "none", true, [], 0);

            await store.SaveAsync(saved);
            var json = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("secret=", json);
            Assert.DoesNotContain("private-cookie", json);
            Assert.DoesNotContain("private-token", json);

            var loaded = Assert.IsType<PlaybackSessionSnapshot>(await store.LoadAsync());
            Assert.Equal(32_500, loaded.PositionMs);
            Assert.Equal(0, loaded.QueueIndex);
            Assert.Equal("123", loaded.Current!.Metadata["album_id"]);
            Assert.Equal("456", loaded.Current.Metadata["album_audio_id"]);
            Assert.Equal("episode", loaded.Queue[1].CreateTrack()!.ProviderMetadata["episode_key"]);
            Assert.Equal(PlaybackSessionTrack.GetPodcastFeedId("https://example.org/rss?secret=feed"),
                loaded.Queue[1].Metadata[PlaybackSessionTrack.PodcastFeedIdKey]);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task AbortedSave_LeavesPreviousSessionReadable()
    {
        var folder = Directory.CreateTempSubdirectory("tuanradio-playback-");
        try
        {
            var path = Path.Combine(folder.FullName, "playback-session.json");
            var store = new PlaybackSessionStore(path);
            var snapshot = new PlaybackSessionSnapshot(PlaybackSessionSnapshot.CurrentVersion, null,
                0, [], -1, "First", "radio", false, [], 0);
            await store.SaveAsync(snapshot);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SaveAsync(snapshot with { QueueName = "Interrupted" }, cancellation.Token));

            Assert.Equal("First", (await store.LoadAsync())!.QueueName);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { folder.Delete(recursive: true); }
    }
}
