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

    [Fact]
    public async Task KugouVerificationService_UsesInjectedExternalLauncher_AndFailsFastWithoutLauncher()
    {
        var openedUrls = new List<string>();
        var launcher = new Mock<IExternalLauncher>();
        launcher.Setup(x => x.TryOpenUrl(It.IsAny<string>()))
            .Callback<string>(url => openedUrls.Add(url))
            .Returns(true);

        var probeCalls = 0;
        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/song/url"))
            {
                probeCalls++;
                var body = probeCalls == 1
                    ? """{"status":2,"errcode":20028,"ssaCode":"EVT_001"}"""
                    : """{"status":1,"url":["https://cdn.example.com/a.mp3"]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
            if (path.Contains("/verify/bridge/start"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":1,"data":{"sessionId":"SES_123"}}""", Encoding.UTF8, "application/json")
                };
            }
            if (path.Contains("/verify/bridge/info"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":1,"data":{"v_type":1}}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var svc = new KugouVerificationService(http, launcher.Object)
        {
            VerifyInitialDelay = TimeSpan.FromMilliseconds(5),
            VerifyPollInterval = TimeSpan.FromMilliseconds(5),
            VerifyWaitBudget = TimeSpan.FromSeconds(2)
        };

        var openedCallbackFired = false;
        var outcome = await svc.RunVerificationAsync(
            "token=abc; userid=1",
            "HASH123",
            CancellationToken.None,
            () => openedCallbackFired = true);

        Assert.Equal(KugouVerifyOutcome.Verified, outcome);
        Assert.True(openedCallbackFired);
        Assert.Single(openedUrls);
        Assert.Contains("SES_123", openedUrls[0]);

        // 未注入外链打开器时快速失败，不拉起系统浏览器进程
        probeCalls = 0;
        var headlessSvc = new KugouVerificationService(http)
        {
            VerifyInitialDelay = TimeSpan.FromMilliseconds(5),
            VerifyPollInterval = TimeSpan.FromMilliseconds(5),
            VerifyWaitBudget = TimeSpan.FromSeconds(2)
        };
        var headlessOutcome = await headlessSvc.RunVerificationAsync(
            "token=abc; userid=1",
            "HASH123",
            CancellationToken.None);
        Assert.Equal(KugouVerifyOutcome.Failed, headlessOutcome);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
