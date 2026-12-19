using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class PodcastRssServiceTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int RequestCount { get; private set; }

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(_responder(request));
        }
    }

    private static async Task<PodcastFeedParseResult> FetchXmlAsync(string xml, string url)
    {
        using var client = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml")
        }));
        using var service = new PodcastRssService(client, (_, _) => Task.FromResult(true));
        return await service.FetchFeedAsync(url);
    }

    [Fact]
    public async Task Feed_WithWhitespaceBeforeXmlDeclaration_RemainsReadable()
    {
        var result = await FetchXmlAsync("\r\n \t\uFEFF<?xml version='1.0'?><rss><channel><title>Test</title></channel></rss>",
            "https://example.com/rss");
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal("Test", result.Feed?.Title);
    }

    [Fact]
    public async Task ParseFeedXml_ParsesRss20_StripsHtmlAndParsesDurations()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rss version="2.0" xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd" xmlns:content="http://purl.org/rss/1.0/modules/content/">
              <channel>
                <title>极客FM</title>
                <itunes:author>主播A</itunes:author>
                <description><![CDATA[<p>科技与<b>生活</b></p>]]></description>
                <item>
                  <title>EP 101: AI 电台架构</title>
                  <guid>ep-101</guid>
                  <pubDate>Tue, 10 Nov 2026 08:00:00 +0800</pubDate>
                  <itunes:duration>01:02:30</itunes:duration>
                  <content:encoded><![CDATA[<p>第一段内容。</p><p>第二段 <strong>重点</strong> &amp; 笔记。</p>]]></content:encoded>
                  <enclosure url="https://cdn.example.com/audio/ep101.mp3" type="audio/mpeg" length="123456"/>
                </item>
                <item>
                  <title>EP 100: 秒数时长测试</title>
                  <guid>ep-100</guid>
                  <itunes:duration>2720</itunes:duration>
                  <itunes:summary>简短摘要</itunes:summary>
                  <enclosure url="https://cdn.example.com/audio/ep100.m4a" type="audio/mp4"/>
                </item>
                <item>
                  <title>恶意本地回环附件应被跳过</title>
                  <guid>ep-bad</guid>
                  <enclosure url="http://127.0.0.1:8080/evil.mp3" type="audio/mpeg"/>
                </item>
              </channel>
            </rss>
            """;

        var result = await FetchXmlAsync(xml, "https://example.com/rss.xml");

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Feed);
        Assert.Equal("极客FM", result.Feed!.Title);
        Assert.Equal("主播A", result.Feed.Author);
        Assert.Equal("科技与 生活", result.Feed.Description);
        Assert.Equal(2, result.Episodes.Count);

        var ep1 = result.Episodes[0];
        Assert.Equal("EP 101: AI 电台架构", ep1.Title);
        Assert.Equal(new TimeSpan(1, 2, 30), ep1.Duration);
        Assert.Equal("MP3", ep1.Codec);
        Assert.Contains("第一段内容。", ep1.Summary);
        Assert.Contains("重点 & 笔记。", ep1.Summary);
        Assert.DoesNotContain("<p>", ep1.Summary);

        var ep2 = result.Episodes[1];
        Assert.Equal(TimeSpan.FromSeconds(2720), ep2.Duration);
        Assert.Equal("AAC", ep2.Codec);

        // 普通数学/符号比较中的尖括号不应被误认为 HTML 标签删除
        Assert.Equal("a < b > c", PodcastRssService.StripHtml("&lt;p&gt;a &lt; b &gt; c&lt;/p&gt;"));
    }

    [Fact]
    public async Task ParseFeedXml_ParsesAtomFeed()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <title>Atom Tech Talk</title>
              <author><name>Host B</name></author>
              <entry>
                <id>atom-1</id>
                <title>Episode One</title>
                <updated>2026-11-11T12:00:00Z</updated>
                <summary>Atom summary text.</summary>
                <link rel="enclosure" href="https://cdn.example.com/ep1.ogg" type="audio/ogg"/>
              </entry>
            </feed>
            """;

        var result = await FetchXmlAsync(xml, "https://example.com/atom.xml");

        Assert.True(result.IsSuccess);
        Assert.Equal("Atom Tech Talk", result.Feed!.Title);
        Assert.Single(result.Episodes);
        Assert.Equal("Episode One", result.Episodes[0].Title);
        Assert.Equal("OGG", result.Episodes[0].Codec);
        Assert.Equal("Atom summary text.", result.Episodes[0].Summary);
    }

    [Fact]
    public async Task ParseFeedXml_RejectsDtdXxePayload()
    {
        var xxe = """
            <?xml version="1.0"?>
            <!DOCTYPE rss [
              <!ENTITY xxe SYSTEM "file:///c:/windows/win.ini">
            ]>
            <rss version="2.0"><channel><title>&xxe;</title></channel></rss>
            """;

        var result = await FetchXmlAsync(xxe, "https://example.com/xxe.xml");

        Assert.False(result.IsSuccess);
        Assert.Empty(result.Episodes);
    }

    [Theory]
    [InlineData("http://127.0.0.1/feed.xml")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://localhost:3000/feed.xml")]
    [InlineData("ftp://example.com/feed.xml")]
    public async Task FetchFeedAsync_BlocksLoopbackMetadataAndUnsafeSchemes(string badUrl)
    {
        using var handler = new StubHttpHandler(_ => throw new InvalidOperationException("Should not issue HTTP request"));
        using var client = new HttpClient(handler);
        using var service = new PodcastRssService(client);

        var result = await service.FetchFeedAsync(badUrl);

        Assert.False(result.IsSuccess);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task FetchFeedAsync_BlocksUnsafeRedirectTarget()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://public.example.com/rss")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
                resp.Headers.Location = new Uri("http://127.0.0.1:37250/internal.xml");
                return resp;
            }
            throw new InvalidOperationException("Must not follow redirect to loopback");
        });
        using var client = new HttpClient(handler);
        using var service = new PodcastRssService(client, uriValidator: MediaUriPolicy.ValidateCustomRadioAsync);

        // 注入仅允许 public.example.com 的测试解析器，避免单元测试依赖真实公网 DNS
        using var deterministicService = new PodcastRssService(
            client,
            uriValidator: (uri, ct) => uri.Host == "public.example.com"
                ? Task.FromResult(true)
                : MediaUriPolicy.ValidateCustomRadioAsync(uri, ct));

        var result = await deterministicService.FetchFeedAsync("https://public.example.com/rss");

        Assert.False(result.IsSuccess);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task FetchFeedAsync_CachesResultsAndSupportsForceRefresh()
    {
        var rssXml = """
            <rss version="2.0"><channel><title>Cache Test</title>
              <item><title>Ep 1</title><enclosure url="https://cdn.example.com/1.mp3" type="audio/mpeg"/></item>
            </channel></rss>
            """;

        using var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(rssXml, Encoding.UTF8, "application/rss+xml")
            });
        using var client = new HttpClient(handler);
        using var service = new PodcastRssService(client, (_, _) => Task.FromResult(true));

        var first = await service.FetchFeedAsync("https://example.com/rss");
        var second = await service.FetchFeedAsync("https://example.com/rss");
        var forced = await service.FetchFeedAsync("https://example.com/rss", forceRefresh: true);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.True(forced.IsSuccess);
        Assert.Equal(2, handler.RequestCount);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task LargeFeed_StopsAfterFiftyPlayableEpisodes(bool atom, bool knownLength)
    {
        var body = new StringBuilder(atom
            ? "<feed xmlns='http://www.w3.org/2005/Atom'><title>Test</title>"
            : "<rss><channel><title>Test</title>");
        body.Append(atom ? "<entry/>" : "<item/>");
        for (var i = 1; i <= 50; i++)
            body.Append(atom
                ? $"<entry><title>第{i}集</title><link rel='enclosure' href='https://cdn.example.com/{i}.mp3'/></entry>"
                : $"<item><title>第{i}集</title><enclosure url='https://cdn.example.com/{i}.mp3'/></item>");
        body.Append(' ', PodcastRssService.MaxFeedBytes);
        body.Append(atom ? "</feed>" : "</channel></rss>");
        using var stream = new MeasuredStream(Encoding.UTF8.GetBytes(body.ToString()));
        using var handler = new StubHttpHandler(_ =>
        {
            var content = new StreamContent(stream);
            if (!knownLength)
                content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var client = new HttpClient(handler);
        using var service = new PodcastRssService(client, (_, _) => Task.FromResult(true));
        var result = await service.FetchFeedAsync("https://example.com/large.xml");
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(50, result.Episodes.Count);
        Assert.Equal("第50集", result.Episodes[49].Title);
        Assert.InRange(stream.BytesRead, 1, 128 * 1024);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task FeedBudget_RequiresCompleteXmlWhenPageIsNotFull(int extraBytes, bool success)
    {
        const string start = "<rss><channel><title>Test</title>";
        const string end = "</channel></rss>";
        var result = await FetchXmlAsync(start + new string(' ',
            PodcastRssService.MaxFeedBytes - start.Length - end.Length + extraBytes) + end, "https://example.com/rss");
        Assert.Equal(success, result.IsSuccess);
    }

    [Fact]
    public async Task IncompleteFeed_DoesNotCacheAPartialPage()
    {
        const string xml = "<rss><channel><item><title>A</title><enclosure url='https://cdn.example.com/a.mp3'/></item>";
        using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(xml)
        });
        using var client = new HttpClient(handler);
        using var service = new PodcastRssService(client, (_, _) => Task.FromResult(true));
        for (var i = 0; i < 2; i++)
            Assert.False((await service.FetchFeedAsync("https://example.com/rss")).IsSuccess);
        Assert.Equal(2, handler.RequestCount);
    }

    private sealed class MeasuredStream(byte[] data) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (CanRead)
                BytesRead = Position;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task FetchFeedAsync_RejectsResponseExceedingMaxBytes()
    {
        var oversized = new byte[PodcastRssService.MaxFeedBytes + 1024];
        using var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(oversized)
            });
        using var client = new HttpClient(handler);
        using var service = new PodcastRssService(client, (_, _) => Task.FromResult(true));

        var result = await service.FetchFeedAsync("https://example.com/huge.xml");

        Assert.False(result.IsSuccess);
    }
}
