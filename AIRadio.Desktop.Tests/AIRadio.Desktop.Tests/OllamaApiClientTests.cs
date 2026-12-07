using System.Net;
using System.Text;
using System.Text.Json;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

// Ollama 原生接口的最小客户端：探测只认像 Ollama 的响应、模型列表精确匹配标签、
// 拉取流逐行解析且进度只增不减、error 行带原话抛出、预热失败不抛、用户取消不被吞。
public class OllamaApiClientTests
{
    private static readonly Uri Root = new("http://127.0.0.1:11440");
    private const string Model = "qwen3.5:4b";

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new(HttpStatusCode.NotFound);
        public List<string> RequestBodies { get; } = new();
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            RequestBodies.Add(request.Content == null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            return Respond(request);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Lines(params string[] lines) => Json(string.Join("\n", lines));

    private static OllamaApiClient CreateClient(FakeHandler handler)
        => new(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });

    [Fact]
    public async Task Probe_RecognizesOllamaByItsVersionEndpoint()
    {
        var handler = new FakeHandler
        {
            Respond = _ => Json("""{"version":"0.40.21"}"""),
        };

        var info = await CreateClient(handler).ProbeAsync(Root, CancellationToken.None);

        Assert.Equal(new Uri("http://127.0.0.1:11440/"), info!.RootUrl);
        Assert.Equal("0.40.21", info.Version);
        Assert.Equal((HttpMethod.Get, "/api/version"), Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task Probe_ReturnsNull_WhenAnotherServiceAnswersOnThePort()
    {
        // 端口被别的程序占着：状态码是 200，但响应不像 Ollama
        var handler = new FakeHandler { Respond = _ => Json("<html>hello</html>") };

        Assert.Null(await CreateClient(handler).ProbeAsync(Root, CancellationToken.None));
    }

    [Fact]
    public async Task Probe_ReturnsNull_ForNonSuccessStatus()
    {
        var handler = new FakeHandler { Respond = _ => Json("{}", HttpStatusCode.NotFound) };

        Assert.Null(await CreateClient(handler).ProbeAsync(Root, CancellationToken.None));
    }

    [Fact]
    public async Task Probe_ReturnsNull_WhenNothingIsListening()
    {
        var handler = new FakeHandler { Respond = _ => throw new HttpRequestException("connection refused") };

        Assert.Null(await CreateClient(handler).ProbeAsync(Root, CancellationToken.None));
    }

    [Fact]
    public async Task Probe_PropagatesCallerCancellation_InsteadOfReportingNotFound()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler { Respond = _ => throw new OperationCanceledException(cts.Token) };
        cts.Cancel();

        // 取消若被当成「没检测到」，向导会继续往下走；用户按了取消就必须停
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateClient(handler).ProbeAsync(Root, cts.Token));
    }

    [Theory]
    [InlineData("""{"models":[{"name":"qwen3.5:4b"},{"name":"qwen3.5:9b"}]}""", true)]
    [InlineData("""{"models":[{"name":"qwen3.5:9b"}]}""", false)]
    [InlineData("""{"models":[]}""", false)]
    [InlineData("""{"models":"x"}""", false)]
    [InlineData("not json", false)]
    public async Task HasModel_RequiresTheExactTagToBeListed(string body, bool expected)
    {
        var handler = new FakeHandler { Respond = _ => Json(body) };

        Assert.Equal(expected, await CreateClient(handler).HasModelAsync(Root, Model, CancellationToken.None));
    }

    [Fact]
    public async Task Pull_AggregatesLayers_AndNeverLetsProgressRegress()
    {
        var handler = new FakeHandler
        {
            Respond = _ => Lines(
                """{"status":"pulling manifest"}""",
                """{"status":"pulling aaaa","digest":"sha256:aaaa","completed":50,"total":100}""",
                """{"status":"pulling aaaa","digest":"sha256:aaaa","completed":100,"total":100}""",
                // 第二层刚开始：按各层汇总会掉回去，界面上的进度条不能跟着倒退
                """{"status":"pulling bbbb","digest":"sha256:bbbb","completed":10,"total":300}""",
                """{"status":"verifying sha256 digest"}""",
                """{"status":"success"}"""),
        };
        var reports = new List<OllamaPullProgress>();

        await CreateClient(handler).PullAsync(Root, Model, reports.Add, CancellationToken.None);

        Assert.Equal(1.0, reports[^1].Percent);
        Assert.Equal("success", reports[^1].Status);
        Assert.Equal(0.5, Assert.Single(reports, r => r.Status == "pulling aaaa").Percent);
        for (var i = 1; i < reports.Count; i++)
            Assert.True(reports[i].Percent >= reports[i - 1].Percent, "进度不能回落");
        // 第一层下完、第二层刚起：进度停在 0.5，而不是被新层拉回到 0.275
        Assert.Equal(0.5, Assert.Single(reports, r => r.Status == "pulling bbbb").Percent);
    }

    [Fact]
    public async Task Pull_PostsTheModelWithStreamingEnabled()
    {
        var handler = new FakeHandler { Respond = _ => Lines("""{"status":"success"}""") };

        await CreateClient(handler).PullAsync(Root, Model, null, CancellationToken.None);

        Assert.Equal((HttpMethod.Post, "/api/pull"), Assert.Single(handler.Requests));
        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(Model, body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task Pull_ThrowsWithTheServerErrorVerbatim()
    {
        const string serverError = "pull model manifest: file does not exist";
        var handler = new FakeHandler
        {
            Respond = _ => Lines("""{"status":"pulling manifest"}""", $$"""{"error":"{{serverError}}"}"""),
        };

        var ex = await Assert.ThrowsAsync<OllamaException>(
            () => CreateClient(handler).PullAsync(Root, Model, null, CancellationToken.None));

        Assert.Equal(serverError, ex.Message);
    }

    [Fact]
    public async Task Pull_ReportsComplete_WhenTheStreamEndsWithoutASuccessLine()
    {
        var handler = new FakeHandler
        {
            Respond = _ => Lines("""{"status":"pulling aaaa","digest":"sha256:aaaa","completed":100,"total":100}"""),
        };
        var reports = new List<OllamaPullProgress>();

        await CreateClient(handler).PullAsync(Root, Model, reports.Add, CancellationToken.None);

        Assert.Equal(1.0, reports[^1].Percent);
        Assert.Equal("success", reports[^1].Status);
    }

    [Fact]
    public async Task Pull_Throws_WhenTheEndpointItselfFails()
    {
        var handler = new FakeHandler { Respond = _ => Json("{}", HttpStatusCode.NotFound) };

        var ex = await Assert.ThrowsAsync<OllamaException>(
            () => CreateClient(handler).PullAsync(Root, Model, null, CancellationToken.None));

        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task WarmUp_LoadsTheModelWithThePinnedIdleTimeout_AndSwallowsTransportFailures()
    {
        var handler = new FakeHandler { Respond = _ => throw new HttpRequestException("connection refused") };

        await CreateClient(handler).WarmUpAsync(Root, Model, CancellationToken.None);

        Assert.Equal((HttpMethod.Post, "/api/generate"), Assert.Single(handler.Requests));
        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal(Model, body.RootElement.GetProperty("model").GetString());
        // 只加载、不生成。让预热先生成一个 token 试过：小模型上第一次真实请求并没有变快，所以不这么做
        Assert.Equal(string.Empty, body.RootElement.GetProperty("prompt").GetString());
        Assert.Equal(OllamaRuntimePackage.KeepAlive, body.RootElement.GetProperty("keep_alive").GetString());
    }

    [Fact]
    public async Task WarmUp_StillPropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler { Respond = _ => throw new OperationCanceledException(cts.Token) };
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateClient(handler).WarmUpAsync(Root, Model, cts.Token));
    }
}
