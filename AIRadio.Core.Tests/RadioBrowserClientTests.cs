using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class RadioBrowserClientTests
{
    [Fact]
    public async Task CachedResultsStillHonorCancellation()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(SampleStationJson) }));
        using var client = new RadioBrowserClient(http);
        await client.GetStationsByCategoryAsync("top");
        await client.SearchStationsAsync("jazz");
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetStationsByCategoryAsync("top", cancellationToken: cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SearchStationsAsync("jazz", cancelled));
    }

    [Fact]
    public async Task DirectoryCacheSeparatesTagsFromSearchAndEvictsOldestAtCapacity()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            return new(HttpStatusCode.OK) { Content = new StringContent(SampleStationJson) };
        }));
        using var client = new RadioBrowserClient(http);
        await client.GetStationsByCategoryAsync("search:jazz");
        await client.SearchStationsAsync("jazz");
        Assert.Equal(2, calls);
        for (var i = 0; i < 99; i++)
            await client.SearchStationsAsync($"test-{i}");
        await client.SearchStationsAsync("test-98");
        Assert.Equal(101, calls);
        await client.GetStationsByCategoryAsync("search:jazz");
        Assert.Equal(102, calls);
    }

    [Fact]
    public async Task FailedSearchCanBeRetriedWithoutLoggingPrivateQuery()
    {
        var calls = 0;
        var diagnostics = new List<string>();
        using var http = new HttpClient(new Handler(req =>
        {
            if (++calls <= 2) throw new HttpRequestException(req.RequestUri!.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent(SampleStationJson) };
        }));
        using var client = new RadioBrowserClient(http, ["https://a.invalid", "https://b.invalid"]) { Diagnostic = diagnostics.Add };
        Assert.Empty(await client.SearchStationsAsync("private-query"));
        Assert.Single(await client.SearchStationsAsync("private-query"));
        Assert.Equal(3, calls);
        Assert.Equal(2, diagnostics.Count);
        Assert.DoesNotContain(diagnostics, line => line.Contains("private-query"));
    }

    [Fact]
    public async Task SlowCategoryMirror_IsCancelledWhenBackupReturnsStations()
    {
        using var handler = new SlowPrimaryHandler();
        using var http = new HttpClient(handler);
        using var client = new RadioBrowserClient(http, ["https://slow.invalid", "https://fast.invalid"]);
        Assert.Single(await client.GetStationsByCategoryAsync("top"));
        Assert.True(handler.BackupStartedBeforePrimaryCancellation);
        await handler.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class SlowPrimaryHandler : HttpMessageHandler
    {
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BackupStartedBeforePrimaryCancellation { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "slow.invalid")
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Cancelled.TrySetResult();
                    throw;
                }
            }
            BackupStartedBeforePrimaryCancellation = !Cancelled.Task.IsCompleted;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleStationJson) };
        }
    }

    [Fact]
    public async Task UnplayableCategory_IsFilteredBeforeMirrorChoiceAndCaching()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(req =>
        {
            calls++;
            var body = req.RequestUri!.Host == "plain.invalid"
                ? SampleStationJson.Replace("https://", "http://") : SampleStationJson;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }));
        using var client = new RadioBrowserClient(http, ["https://plain.invalid", "https://secure.invalid"])
        {
            StationFilter = station => station.StreamUrl.StartsWith("https://", StringComparison.Ordinal)
        };
        var result = await client.GetStationsByCategoryAsync("top");
        Assert.StartsWith("https://", Assert.Single(result).StreamUrl);
        Assert.Same(result, await client.GetStationsByCategoryAsync("top"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancelledCategory_DoesNotRetryOrCache()
    {
        using var cancel = new CancellationTokenSource();
        int calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            if (++calls == 1) cancel.Cancel();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleStationJson) };
        }));
        using var client = new RadioBrowserClient(http, ["https://a.invalid", "https://b.invalid"]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetStationsByCategoryAsync("top", cancellationToken: cancel.Token));
        Assert.Equal(1, calls);
        Assert.Single(await client.GetStationsByCategoryAsync("top"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ColdDirectory_RetriesTimedOutRoundOnlyOnce()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            if (++calls <= 2) throw new TaskCanceledException();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleStationJson) };
        }));
        using var client = new RadioBrowserClient(http, ["https://one.invalid", "https://two.invalid"]);
        Assert.Single(await client.GetStationsByCategoryAsync("top"));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task EmptyCategory_RetriesAndRemembersWorkingMirror()
    {
        var visited = new List<string>();
        using var http = new HttpClient(new Handler(req =>
        {
            visited.Add(req.RequestUri!.Host);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(req.RequestUri.Host == "empty.invalid" ? "[]" : SampleStationJson)
            };
        }));
        using var client = new RadioBrowserClient(http, ["https://empty.invalid", "https://ok.invalid"]);
        Assert.Single(await client.GetStationsByCategoryAsync("top"));
        Assert.Single(await client.GetStationsByCategoryAsync("jazz"));
        Assert.Equal(new[] { "empty.invalid", "ok.invalid", "ok.invalid" }, visited);
    }

    private const string SampleStationJson = """
        [
          {
            "stationuuid": "test-uuid-1",
            "name": "Lofi Beats &amp; Chill",
            "url": "http://stream.fallback.org/live",
            "url_resolved": "https://stream.example.com/lofi.mp3",
            "tags": "lofi,chillhop,beats",
            "country": "United States",
            "countrycode": "US",
            "codec": "MP3",
            "bitrate": 128,
            "votes": 120,
            "clickcount": 550,
            "lastcheckok": 1
          }
        ]
        """;

    [Fact]
    public async Task GetStationsByCategoryAsync_SuccessfulMirrorResponse_ParsesStationsAndCaches()
    {
        var callCount = 0;
        using var http = new HttpClient(new Handler(req =>
        {
            callCount++;
            Assert.Contains("/json/stations/bytag/lofi", req.RequestUri!.PathAndQuery);
            Assert.Equal("TuanRadio/1.0.1 (+https://github.com/chenlianwd/TuanRadio)",
                req.Headers.UserAgent.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleStationJson)
            };
        }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var result = await client.GetStationsByCategoryAsync("lofi", forceRefresh: false, CancellationToken.None);

        var station = Assert.Single(result);
        Assert.Equal("test-uuid-1", station.StationUuid);
        Assert.Equal("Lofi Beats & Chill", station.Name); // HTML decoded
        Assert.Equal("https://stream.example.com/lofi.mp3", station.StreamUrl);
        Assert.Equal("lofi,chillhop,beats", station.Tags);
        Assert.Equal("United States", station.Country);
        Assert.Equal("US", station.CountryCode);
        Assert.Equal("MP3", station.Codec);
        Assert.Equal(128, station.Bitrate);
        Assert.Equal("MP3 128k", station.DisplayQuality);
        Assert.Equal("United States · lofi,chillhop,beats", station.DisplayCountryAndTags);
        Assert.Equal(1, callCount);

        // 第二次获取同流派命中缓存，不触发网络请求
        var cachedResult = await client.GetStationsByCategoryAsync("lofi", forceRefresh: false, CancellationToken.None);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task GetStationsByCategoryAsync_PrimaryMirror500_RotatesToSecondaryMirror()
    {
        var visitedMirrors = new List<string>();
        using var http = new HttpClient(new Handler(req =>
        {
            var host = req.RequestUri!.Host;
            visitedMirrors.Add(host);
            if (host == "mirror1.invalid")
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleStationJson)
            };
        }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid", "https://mirror2.invalid"]);
        var result = await client.GetStationsByCategoryAsync("jazz", forceRefresh: true, CancellationToken.None);

        Assert.Single(result);
        Assert.Equal(2, visitedMirrors.Count);
        Assert.Equal("mirror1.invalid", visitedMirrors[0]);
        Assert.Equal("mirror2.invalid", visitedMirrors[1]);
    }

    [Fact]
    public async Task GetStationsByCategoryAsync_AllMirrorsFail_ReturnsEmptyWithoutHardcodedFallback()
    {
        using var http = new HttpClient(new Handler(_ =>
            throw new HttpRequestException("Network failure")));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid", "https://mirror2.invalid"]);
        var result = await client.GetStationsByCategoryAsync("classical", forceRefresh: true, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task SearchStationsAsync_ValidQuery_SendsCorrectSearchPathAndReturnsResults()
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Contains("/json/stations/search?name=BBC", req.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleStationJson)
            };
        }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var result = await client.SearchStationsAsync("BBC", CancellationToken.None);

        Assert.Single(result);
    }

    [Fact]
    public async Task SearchStationsAsync_WhenAllMirrorsFail_ReturnsEmptyWithoutHardcodedFallback()
    {
        using var http = new HttpClient(new Handler(_ =>
            throw new HttpRequestException("Network down")));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var result = await client.SearchStationsAsync("Jazz", CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ResolveStationUrlAsync_RetiredCuratedStation_ReturnsNullWithoutNetwork()
    {
        var networkCalled = false;
        using var http = new HttpClient(new Handler(_ =>
        {
            networkCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var url = await client.ResolveStationUrlAsync("curated-lofi-1", CancellationToken.None);

        Assert.False(networkCalled);
        Assert.Null(url);
    }

    [Fact]
    public async Task ParseStationElement_BlockedSomaFmHost_FilteredOut()
    {
        var json = """
            [
              {
                "stationuuid": "blocked-1",
                "name": "SomaFM Groove Salad",
                "url_resolved": "https://ice2.somafm.com/groovesalad-128-mp3",
                "codec": "MP3",
                "lastcheckok": 1
              },
              {
                "stationuuid": "allowed-1",
                "name": "Community Jazz",
                "url_resolved": "https://stream.example.org/jazz.mp3",
                "codec": "MP3",
                "lastcheckok": 1
              }
            ]
            """;
        using var http = new HttpClient(new Handler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var result = await client.GetStationsByCategoryAsync("top", forceRefresh: true, CancellationToken.None);

        var station = Assert.Single(result);
        Assert.Equal("allowed-1", station.StationUuid);
    }

    [Fact]
    public async Task ResolveStationUrlAsync_OnlineStation_ResolvesViaByUuidEndpoint()
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Contains("/json/stations/byuuid?uuids=online-uuid-42", req.RequestUri!.PathAndQuery);
            var json = """
                [
                  {
                    "stationuuid": "online-uuid-42",
                    "name": "Online Radio",
                    "url": "http://stream.fallback.org/live",
                    "url_resolved": "https://stream.resolved.org/live.mp3",
                    "codec": "MP3",
                    "lastcheckok": 1
                  }
                ]
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var url = await client.ResolveStationUrlAsync("online-uuid-42", CancellationToken.None);

        Assert.Equal("https://stream.resolved.org/live.mp3", url);
    }

    [Fact]
    public async Task ParseStationElement_IcyProtocol_NormalizedToHttp()
    {
        var json = """
            [
              {
                "stationuuid": "icy-1",
                "name": "Shoutcast ICY Stream",
                "url": "icy://shoutcast.example.com:8000/stream",
                "codec": "MP3",
                "lastcheckok": 1
              }
            ]
            """;
        using var http = new HttpClient(new Handler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var result = await client.GetStationsByCategoryAsync("top", forceRefresh: true, CancellationToken.None);

        var station = Assert.Single(result);
        Assert.Equal("http://shoutcast.example.com:8000/stream", station.StreamUrl);
    }

    [Fact]
    public async Task ParseStationElement_BrokenOrNonHttp_FilteredOut()
    {
        var json = """
            [
              {
                "stationuuid": "broken-1",
                "name": "Dead Stream",
                "url": "http://dead.example.com/stream",
                "lastcheckok": 0
              },
              {
                "stationuuid": "non-http-2",
                "name": "RTSP Stream",
                "url": "rtsp://camera.example.com/stream",
                "lastcheckok": 1
              },
              {
                "stationuuid": "valid-3",
                "name": "Healthy Stream",
                "url": "http://healthy.example.com/stream",
                "lastcheckok": 1
              }
            ]
            """;
        using var http = new HttpClient(new Handler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));

        using var client = new RadioBrowserClient(http, ["https://mirror1.invalid"]);
        var result = await client.GetStationsByCategoryAsync("top", forceRefresh: true, CancellationToken.None);

        var station = Assert.Single(result);
        Assert.Equal("valid-3", station.StationUuid);
    }

    [Fact]
    public void ToTrack_SetsCorrectLiveStreamProperties()
    {
        var station = new RadioStation
        {
            StationUuid = "uuid-abc-123",
            Name = "Jazz Lounge",
            StreamUrl = "https://jazz.example.com/live",
            Tags = "jazz, smooth, lounge",
            Country = "Switzerland",
            CountryCode = "CH",
            Codec = "AAC",
            Bitrate = 256
        };

        var track = station.ToTrack();

        Assert.True(track.IsLiveStream);
        Assert.Equal("radio-browser:uuid-abc-123", track.Id);
        Assert.Equal("radio-browser:uuid-abc-123", track.SourceId);
        Assert.Equal("Jazz Lounge", track.Title);
        Assert.Equal("Switzerland · jazz, smooth, lounge", track.Artist);
        Assert.Equal(TimeSpan.Zero, track.Duration);
        Assert.Equal("https://jazz.example.com/live", track.FilePath);
        Assert.Equal("AAC", track.DeclaredCodec);
        Assert.Equal(256, track.DeclaredBitrateKbps);
        Assert.NotNull(track.ResolvedAtUtc);
        Assert.Equal("true", track.ProviderMetadata["is_live"]);
        Assert.Equal("https://jazz.example.com/live", track.ProviderMetadata["stream_url"]);
        Assert.Equal("uuid-abc-123", track.ProviderMetadata["station_uuid"]);
    }

    [Fact]
    public void Track_IsLiveStream_TrueForRadioBrowserSourceIdOrMetadata()
    {
        var trackA = new Track { SourceId = "radio-browser:uuid-xyz" };
        Assert.True(trackA.IsLiveStream);

        var trackB = new Track();
        trackB.ProviderMetadata["is_live"] = "true";
        Assert.True(trackB.IsLiveStream);

        var trackC = new Track { SourceId = "netease:12345" };
        Assert.False(trackC.IsLiveStream);

        var trackD = new Track { SourceId = "local:D:\\music\\song.mp3" };
        Assert.False(trackD.IsLiveStream);
    }

    [Fact]
    public void AppLanguage_MusicSourceName_RadioBrowser()
    {
        AppLanguage.Apply("zh");
        Assert.Equal("网络电台", AppLanguage.MusicSourceName("radio-browser"));
        Assert.Equal("网络电台", AppLanguage.MusicSourceName("radio"));
        Assert.Equal("网络电台", AppLanguage.MusicSourceName("Internet Radio"));

        AppLanguage.Apply("en");
        Assert.Equal("Internet Radio", AppLanguage.MusicSourceName("radio-browser"));
        Assert.Equal("Internet Radio", AppLanguage.MusicSourceName("radio"));
        Assert.Equal("Internet Radio", AppLanguage.MusicSourceName("网络电台"));

        AppLanguage.Apply("zh"); // restore
    }

    [Theory]
    [InlineData("somafm.com", true)]
    [InlineData("ice2.somafm.com", true)]
    [InlineData("ICE1.SOMAFM.COM.", true)]
    [InlineData("stream.example.org", false)]
    [InlineData("notsomafm.com", false)]
    public void IsBlockedStationHost_RejectsSomaFmDomainsOnly(string host, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, RadioBrowserClient.IsBlockedStationHost(host));
    }

    [Fact]
    public async Task GetStationsByCategoryAsync_MirrorTimesOut_FailsOverToNextMirror()
    {
        var visited = new List<string>();
        using var http = new HttpClient(new Handler(req =>
        {
            visited.Add(req.RequestUri!.Host);
            if (req.RequestUri.Host == "slow.invalid")
            {
                // 模拟网络挂起/超时
                throw new TaskCanceledException("Mirror connection timed out");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleStationJson)
            };
        }));

        using var client = new RadioBrowserClient(http, ["https://slow.invalid", "https://fast.invalid"]);
        var result = await client.GetStationsByCategoryAsync("lofi", forceRefresh: true, CancellationToken.None);

        Assert.Single(result);
        Assert.Equal(new[] { "slow.invalid", "fast.invalid" }, visited);
    }

    [Theory]
    [InlineData("MP3", 128, "MP3 128k")]
    [InlineData("AAC", 64, "AAC 64k")]
    [InlineData("", 128, "128k")]
    [InlineData("UNKNOWN", 128, "128k")]
    [InlineData("unknown", 128, "128k")]
    [InlineData("MP3", 0, "")]
    [InlineData("UNKNOWN", 0, "")]
    [InlineData("unknown", 0, "")]
    [InlineData("", 0, "")]
    public void RadioStation_DisplayQuality_SanitizesAndHidesRedundantBadges(string codec, int bitrate, string expected)
    {
        var station = new RadioStation
        {
            StationUuid = "u1",
            Name = "Station",
            StreamUrl = "http://example.com/stream",
            Codec = codec,
            Bitrate = bitrate
        };

        Assert.Equal(expected, station.DisplayQuality);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
