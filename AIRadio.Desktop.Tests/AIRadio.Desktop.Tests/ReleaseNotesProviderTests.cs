using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 发布说明摘要：按确切的桌面标签读取 Release 正文，提炼「本版更新」下的纯文本；
// 取不到就是没有，卡片退回只显示版本与链接。
public sealed class ReleaseNotesProviderTests
{
    // 结构照 release.yml 里的发布正文
    private const string SampleBody = """
        TuanRadio v1.6.0 — 复古 AI 电台播放器（Windows 桌面）

        ## 下载安装
        - **一键安装版（推荐）**：下载 `TuanRadio-win-Setup.exe` 双击即可无感安装。
        - 最低系统要求：Windows 10 2004 及以上。

        ## 本版更新（自 v1.5.2）
        - **简洁模式**：进度条与音量滑条改为微光细轨、悬停出调谐针。
        - **多源搜索**：并行查询已启用的音源，详情见 [更新说明](https://example.com/notes)。
        - 修复：切歌后上一首的倍速带到下一首；搜索中切换音源筛选卡住；超过 5 MB 的播客节目单订阅不了；只选一个较慢的音源搜索时要等三十秒。
        - 安全：AI 服务的报错里若回显了 API Key，不再带进失败提示。

        ## 主要功能
        复古收音机界面（时钟/歌词双模舞台）· 应用内差分升级

        ## 许可证
        GPL-3.0-only
        """;

    [Fact]
    public void Extract_TakesUpToThreeItemsUnderChangelogHeading_AndStripsMarkdown()
    {
        var notes = ReleaseNotesExtractor.Extract(SampleBody);

        Assert.NotNull(notes);
        var items = Assert.IsType<ReleaseNotes>(notes).Items;
        Assert.Equal(3, items.Count);
        // 取的是「本版更新」小节，不是前面的「下载安装」
        Assert.Equal("简洁模式：进度条与音量滑条改为微光细轨、悬停出调谐针。", items[0]);
        // 链接只留文字
        Assert.Equal("多源搜索：并行查询已启用的音源，详情见 更新说明。", items[1]);
        // 过长的一条截短
        Assert.StartsWith("修复：切歌后上一首的倍速带到下一首", items[2]);
        Assert.EndsWith("…", items[2]);
        Assert.True(ReleaseNotesExtractor.MaxItemLength == 64 && items[2].Length == 64, items[2]);
        Assert.All(items, item => Assert.DoesNotContain("**", item));
        Assert.All(items, item => Assert.DoesNotContain("http", item));
    }

    [Fact]
    public void Extract_FindsChangelogHeading_RegardlessOfHeadingLevelOrSuffix()
    {
        const string body = "### 本版更新\n- 第一条\n- 第二条";
        Assert.Equal(new[] { "第一条", "第二条" }, ReleaseNotesExtractor.Extract(body)!.Items);
    }

    [Fact]
    public void Extract_WithoutChangelogHeading_FallsBackToLeadParagraph()
    {
        const string body = "本次是维护版本。\n第二行说明。\n\n## 下载\n- 安装说明不该出现";

        Assert.Equal(new[] { "本次是维护版本。", "第二行说明。" }, ReleaseNotesExtractor.Extract(body)!.Items);
    }

    [Fact]
    public void Extract_StopsAtNextHeading_AndSkipsCodeBlocks()
    {
        const string body = """
            ## 本版更新
            ```cmd
            certutil -hashfile TuanRadio-win-Setup.exe SHA256
            ```
            - 真正的更新内容
            ## 下载安装
            - 不属于本版更新
            """;

        Assert.Equal(new[] { "真正的更新内容" }, ReleaseNotesExtractor.Extract(body)!.Items);
    }

    [Fact]
    public void Extract_RemovesImagesHtmlAndDecodesEntities()
    {
        const string body = "## 本版更新\n- ![封面](https://img.example/a.png) 新版<br/>界面见 <b>这里</b> &amp; 更多 <img src=\"x\">";

        Assert.Equal(new[] { "新版 界面见 这里 & 更多" }, ReleaseNotesExtractor.Extract(body)!.Items);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t")]
    [InlineData("# 只有标题\n## 没有内容")]
    [InlineData("## 本版更新\n")]
    [InlineData("## 本版更新\n- ![只剩图片](https://img.example/a.png)\n- <p></p>")]
    [InlineData("```\ncode only\n```")]
    public void Extract_ReturnsNull_WhenNothingUsable(string? body)
    {
        Assert.Null(ReleaseNotesExtractor.Extract(body));
    }

    [Fact]
    public void Extract_TruncatesLongItems_WithoutSplittingSurrogatePairs()
    {
        var longText = new string('字', 100);
        var notes = ReleaseNotesExtractor.Extract("## 本版更新\n- " + longText)!;

        var item = Assert.Single(notes.Items);
        Assert.Equal(64, item.Length);
        Assert.EndsWith("…", item);

        // 表情占两个字符单元：截短后不能留下不成对的高位代理
        var emoji = string.Concat(System.Linq.Enumerable.Repeat("😀", 50));
        var cut = Assert.Single(ReleaseNotesExtractor.Extract("## 本版更新\n- " + emoji)!.Items);
        Assert.EndsWith("…", cut);
        Assert.False(char.IsHighSurrogate(cut[^2]), cut);
    }

    // ───────────── 经 HTTP 读取 ─────────────

    [Fact]
    public async Task GetAsync_QueriesTheExactDesktopTag_AndCachesPerVersion()
    {
        var handler = new RecordingHandler(Reply(HttpStatusCode.OK, WrapBody(SampleBody)));
        using var http = new HttpClient(handler);
        var provider = new GitHubReleaseNotesProvider(http, TimeSpan.FromSeconds(5));

        var notes = await provider.GetAsync("1.2.3");
        var again = await provider.GetAsync("1.2.3");
        var other = await provider.GetAsync("1.8.0");

        Assert.Equal(3, notes!.Items.Count);
        Assert.Same(notes, again);
        Assert.Equal(3, other!.Items.Count);

        // 按确切版本标签查询：不取 latest，也不会与安卓的标签混用
        Assert.Equal(
            new[]
            {
                "https://api.github.com/repos/chenlianwd/TuanRadio/releases/tags/v1.2.3",
                "https://api.github.com/repos/chenlianwd/TuanRadio/releases/tags/v1.8.0",
            },
            handler.RequestUris);

        var request = Assert.Single(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/v1.2.3", StringComparison.Ordinal));
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Contains("TuanRadio", request.Headers.UserAgent.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("application/vnd.github+json", request.Headers.Accept.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]     // 限流
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GetAsync_ReturnsNull_OnErrorStatus_AndRetriesOnNextOpen(HttpStatusCode status)
    {
        var calls = 0;
        var handler = new RecordingHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(JsonResponse(status, "{}"));
        });
        using var http = new HttpClient(handler);
        var provider = new GitHubReleaseNotesProvider(http, TimeSpan.FromSeconds(5));

        Assert.Null(await provider.GetAsync("1.2.3"));
        Assert.Null(await provider.GetAsync("1.2.3"));
        // 没取到不留着：每次展开详情都会再试
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetAsync_ReturnsNull_OnErrorStatus_EvenIfABodyIsPresent()
    {
        using var http = new HttpClient(new RecordingHandler(Reply(HttpStatusCode.Forbidden, WrapBody(SampleBody))));
        var provider = new GitHubReleaseNotesProvider(http, TimeSpan.FromSeconds(5));

        // 出错的状态码即使带着正文也不采信
        Assert.Null(await provider.GetAsync("1.2.3"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{}")]
    [InlineData("""{"body": ""}""")]
    [InlineData("""{"body": ["不是字符串"]}""")]
    public async Task GetAsync_ReturnsNull_WhenBodyIsUnusable(string json)
    {
        using var http = new HttpClient(new RecordingHandler(Reply(HttpStatusCode.OK, json)));
        var provider = new GitHubReleaseNotesProvider(http, TimeSpan.FromSeconds(5));

        Assert.Null(await provider.GetAsync("1.2.3"));
    }

    [Fact]
    public async Task GetAsync_CallerCancellation_StopsWaiting_WithoutCancellingTheSharedFetch()
    {
        var respond = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new RecordingHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return respond.Task;
        });
        using var http = new HttpClient(handler);
        var provider = new GitHubReleaseNotesProvider(http, TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();

        var waiting = provider.GetAsync("1.2.3", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        // 共用的那次请求不跟着调用方取消：回答到了照样收下，之后再取不必重发
        respond.SetResult(JsonResponse(HttpStatusCode.OK, WrapBody(SampleBody)));
        Assert.Equal(3, (await provider.GetAsync("1.2.3"))!.Items.Count);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GetAsync_TimesOut_ReturnsNull()
    {
        var handler = new RecordingHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            return JsonResponse(HttpStatusCode.OK, WrapBody(SampleBody));
        });
        using var http = new HttpClient(handler);
        var provider = new GitHubReleaseNotesProvider(http, TimeSpan.FromMilliseconds(60));

        Assert.Null(await provider.GetAsync("1.2.3"));
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Reply(
        HttpStatusCode status, string json)
        => (_, _) => Task.FromResult(JsonResponse(status, json));

    // GitHub 的接口把正文包在 JSON 的 body 字段里
    private static string WrapBody(string markdown) => JsonSerializer.Serialize(new { body = markdown });

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<HttpRequestMessage> _requests = new();

        public RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => Respond = respond;

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; }

        public string[] RequestUris
        {
            get
            {
                lock (_gate)
                    return _requests.Select(r => r.RequestUri!.AbsoluteUri).ToArray();
            }
        }

        public HttpRequestMessage[] Requests
        {
            get
            {
                lock (_gate)
                    return _requests.ToArray();
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate)
                _requests.Add(request);
            return Respond(request, cancellationToken);
        }
    }
}
