using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Android.Services;
using AIRadio.Android.UI;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Xunit;

namespace AIRadio.Core.Tests.Android;

public sealed class AndroidRealDeviceFixesTests
{
    [Fact]
    public async Task AndroidLyricsClient_FetchesKugouLyricsDirectly_WhenCandidateMatches()
    {
        var lrc = "[00:01.00]第一句歌词\n[00:05.50]第二句歌词";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(lrc));
        using var http = new HttpClient(new StubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://krcs.kugou.com/search", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "candidates": [
                    { "id": "wrong", "accesskey": "k0", "duration": 120000 },
                    { "id": "right", "accesskey": "k1", "duration": 254000 }
                  ]
                }
                """);
            }
            if (url.Contains("id=right") && url.Contains("accesskey=k1"))
                return Json($$"""{"content":"{{b64}}"}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var track = new Track
        {
            SourceId = "kugou:abc123",
            Title = "爱在记忆中找你",
            Artist = "林峯",
            Duration = TimeSpan.FromMilliseconds(254000)
        };

        var result = await AndroidLyricsClient.FetchAsync(http, track, neteaseEnabled: true, kugouEnabled: true, CancellationToken.None);

        Assert.NotNull(result);
        Assert.False(result!.IsInstrumental);
        Assert.Equal(2, result.Lines.Count);
        Assert.Equal("第一句歌词", result.Lines[0].Text);
        Assert.Equal("第二句歌词", result.Lines[1].Text);
    }

    [Fact]
    public async Task AndroidLyricsClient_FallsBackToNeteaseByTitleAndArtist_WhenKugouHasNoMatch()
    {
        using var http = new HttpClient(new StubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://krcs.kugou.com/search", StringComparison.Ordinal))
                return Json("""{"candidates":[]}""");
            if (url.StartsWith("https://music.163.com/api/search/get/web", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "result": {
                    "songs": [
                      { "id": 111, "name": "十年", "duration": 205000, "artists": [ { "name": "翻唱歌手" } ] },
                      { "id": 222, "name": "十年", "duration": 205500, "artists": [ { "name": "陈奕迅" } ] }
                    ]
                  }
                }
                """);
            }
            if (url.Contains("id=222"))
                return Json("""{"code":200,"lrc":{"lyric":"[00:10.00]如果那两个字没有颤抖\n[00:15.00]我不会发现我难受"}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var track = new Track
        {
            SourceId = "kugou:hash999",
            Title = "十年",
            Artist = "陈奕迅",
            Duration = TimeSpan.FromMilliseconds(205000)
        };

        var result = await AndroidLyricsClient.FetchAsync(http, track, neteaseEnabled: true, kugouEnabled: true, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(2, result!.Lines.Count);
        Assert.Equal("如果那两个字没有颤抖", result.Lines[0].Text);
    }

    [Fact]
    public void AndroidLyricsClient_IgnoresPlaceholderOnlyLyrics()
    {
        var placeholder = AndroidLyricsClient.ParseNeteaseLyricJson("""{"code":200,"lrc":{"lyric":"[00:00.00]暂无歌词"}}""");
        var instrumental = AndroidLyricsClient.ParseNeteaseLyricJson("""{"code":200,"nolyric":true}""");

        Assert.Null(placeholder);
        Assert.NotNull(instrumental);
        Assert.True(instrumental!.IsInstrumental);
    }

    [Fact]
    public void QrMatrixEncoder_EncodesNeteaseLoginUrlWithValidFinderAndTimingPatterns()
    {
        const string loginUrl = "https://music.163.com/login?codekey=0123456789abcdef0123456789abcdef";
        var matrix = QrMatrixEncoder.Encode(loginUrl);

        Assert.NotNull(matrix);
        var size = matrix!.GetLength(0);
        Assert.Equal(size, matrix.GetLength(1));
        Assert.Equal(33, size); // 67 bytes -> Version 4-L (33x33)

        // Check 3 finder pattern centers & outer corners
        Assert.True(matrix[3, 3]);
        Assert.True(matrix[0, 0]);
        Assert.True(matrix[3, size - 4]);
        Assert.True(matrix[size - 4, 3]);
        // Dark module at (col 8, row size - 8)
        Assert.True(matrix[size - 8, 8]);
        // Timing pattern alternates on row 6 / col 6
        Assert.True(matrix[6, 8]);
        Assert.False(matrix[6, 9]);
        Assert.True(matrix[8, 6]);
        Assert.False(matrix[9, 6]);
    }

    [Fact]
    public void QrMatrixEncoder_ReturnsNullForEmptyOrOversizedText()
    {
        Assert.Null(QrMatrixEncoder.Encode(string.Empty));
        Assert.Null(QrMatrixEncoder.Encode(new string('a', 300)));
    }

    [Fact]
    public async Task MusicSourceBroker_SearchAcrossProviders_InterleavesAllSourcesAndSupportsSingleFilter()
    {
        var kugou = new FakeSearchProvider("kugou", "酷狗音乐",
        [
            new OnlineTrack { Id = "k1", Source = "kugou", Title = "歌K1", Artist = "A" },
            new OnlineTrack { Id = "k2", Source = "kugou", Title = "歌K2", Artist = "A" }
        ]);
        var netease = new FakeSearchProvider("netease", "网易云音乐",
        [
            new OnlineTrack { Id = "n1", Source = "netease", Title = "歌N1", Artist = "A" },
            new OnlineTrack { Id = "n2", Source = "netease", Title = "歌N2", Artist = "A" }
        ]);

        var broker = new MusicSourceBroker(kugou, netease);

        // 全部音源：并行交错合并，不被第一位短路
        var all = await broker.SearchAcrossProvidersAsync("测试", 10, providerId: null, CancellationToken.None);
        Assert.Equal(new[] { "k1", "n1", "k2", "n2" }, all.Select(t => t.Id).ToArray());

        // 指定单个音源：只返回该源结果
        var onlyNetease = await broker.SearchAcrossProvidersAsync("测试", 10, providerId: "netease", CancellationToken.None);
        Assert.Equal(new[] { "n1", "n2" }, onlyNetease.Select(t => t.Id).ToArray());
    }

    [Fact]
    public async Task MusicSourceBroker_SearchAcrossProvidersWithReport_ReturnsInterleavedTracksAndPerSourceReport()
    {
        var kugou = new FakeSearchProvider("kugou", "酷狗音乐",
        [
            new OnlineTrack { Id = "k1", Source = "kugou", Title = "歌K1", Artist = "A" },
            new OnlineTrack { Id = "k2", Source = "kugou", Title = "歌K2", Artist = "A" }
        ]);
        var netease = new FakeSearchProvider("netease", "网易云音乐",
        [
            new OnlineTrack { Id = "n1", Source = "netease", Title = "歌N1", Artist = "A" }
        ]);

        var broker = new MusicSourceBroker(kugou, netease);

        var all = await broker.SearchAcrossProvidersWithReportAsync("测试", 10, providerId: null, CancellationToken.None);
        Assert.Equal(new[] { "k1", "n1", "k2" }, all.Tracks.Select(t => t.Id).ToArray());
        Assert.Equal(2, all.Report.Count);
        Assert.Contains(all.Report, r => r.Name == "酷狗音乐" && r.Status == "ok" && r.Count == 2);
        Assert.Contains(all.Report, r => r.Name == "网易云音乐" && r.Status == "ok" && r.Count == 1);

        var single = await broker.SearchAcrossProvidersWithReportAsync("测试", 10, providerId: "netease", CancellationToken.None);
        Assert.Equal(new[] { "n1" }, single.Tracks.Select(t => t.Id).ToArray());
        var singleReport = Assert.Single(single.Report);
        Assert.Equal("网易云音乐", singleReport.Name);
        Assert.Equal(1, singleReport.Count);
    }

    [Fact]
    public async Task AndroidRadioHost_MoveMusicSourceToIndex_ReordersAndClamps()
    {
        var dir = Directory.CreateTempSubdirectory("TuanRadio-Reorder-");
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        try
        {
            using var host = new AndroidRadioHost(new FixedAppPaths(dir.FullName), new InMemorySecureStorage(), client);
            await host.Ready;
            var before = host.GetMusicSources().Select(s => s.Descriptor.Id).ToList();
            Assert.True(before.Count >= 3);

            var lastId = before[^1];
            await host.MoveMusicSourceToIndexAsync(lastId, 0);
            var afterMoveTop = host.GetMusicSources().Select(s => s.Descriptor.Id).ToList();
            Assert.Equal(lastId, afterMoveTop[0]);

            // 超范围序号应夹到末尾而不抛异常
            await host.MoveMusicSourceToIndexAsync(lastId, 999);
            var afterMoveEnd = host.GetMusicSources().Select(s => s.Descriptor.Id).ToList();
            Assert.Equal(lastId, afterMoveEnd[^1]);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class FakeSearchProvider(string id, string name, List<OnlineTrack> hits) : IMusicProvider
    {
        public MusicProviderDescriptor Descriptor { get; } = new(id, name, ProviderNetworkScope.PublicInternet);

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken cancellationToken)
            => Task.FromResult(hits.Take(limit).ToList());

        public Task<MediaResolutionResult> ResolveAsync(
            ProviderTrackRef track,
            IReadOnlyDictionary<string, string>? providerMetadata,
            CancellationToken cancellationToken)
            => Task.FromResult(MediaResolutionResult.Playable(new ResolvedMedia(track, new Uri("https://example.com/stream.mp3"))));
    }

    private sealed class InMemorySecureStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public Task SaveApiKeyAsync(string service, string apiKey) { _values[service] = apiKey; return Task.CompletedTask; }
        public Task<string?> GetApiKeyAsync(string service) => Task.FromResult(_values.TryGetValue(service, out var v) ? v : null);
        public void DeleteApiKey(string service) => _values.Remove(service);
    }
}
