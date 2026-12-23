using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests;

public class AppPathsAndLauncherTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "AIRadio_AppPathsTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void FixedAppPaths_ResolvesAppDataAndCacheSegments()
    {
        var paths = new FixedAppPaths(_tempRoot);

        Assert.Equal(_tempRoot, paths.AppDataDirectory);
        Assert.Equal(Path.Combine(_tempRoot, "cache"), paths.CacheDirectory);
        Assert.Equal(Path.Combine(_tempRoot, "playlist.json"), paths.GetAppDataPath("playlist.json"));
        Assert.Equal(Path.Combine(_tempRoot, "characters", "c1"), paths.GetAppDataPath("characters", "c1"));
        Assert.Equal(Path.Combine(_tempRoot, "cache", "covers"), paths.GetCachePath("covers"));
    }

    [Fact]
    public async Task SharedStores_PersistIntoInjectedAppPathsDirectory()
    {
        var paths = new FixedAppPaths(_tempRoot);

        var customCharacters = new CustomCharacterStore(paths);
        Assert.Equal(Path.Combine(_tempRoot, "characters.json"), customCharacters.CharactersFilePath);
        Assert.Equal(Path.Combine(_tempRoot, "characters"), customCharacters.AssetsRootDirectory);

        using var radioStorage = new CustomRadioStorage(paths);
        var added = await radioStorage.AddStationAsync(new RadioStation
        {
            Name = "Test FM",
            StreamUrl = "https://example.com/live.mp3"
        });
        Assert.True(added);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "custom_stations.json")));

        using var podcastStorage = new PodcastStorage(paths);
        await podcastStorage.AddOrUpdateFeedAsync(new PodcastFeed
        {
            Title = "Test Cast",
            RssUrl = "https://example.com/feed.xml"
        });
        Assert.True(File.Exists(Path.Combine(_tempRoot, "podcasts.json")));

        var localLibrary = new LocalLibraryProvider(paths);
        await localLibrary.LoadAsync();
        Assert.Equal(0, localLibrary.TrackCount);

        using var profileService = new ListeningProfileService(new Mock<ILLMService>().Object, paths);
        await profileService.LoadAsync(CancellationToken.None);
        profileService.RecordEvent(new ListeningEventData
        {
            Type = ListeningEventType.Like,
            Title = "Song",
            Artist = "Artist"
        });
        await profileService.FlushAsync(CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "listener-profile.json")));
    }
}
