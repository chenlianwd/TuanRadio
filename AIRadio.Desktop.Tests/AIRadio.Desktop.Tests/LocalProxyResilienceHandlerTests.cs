using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class LocalProxyResilienceHandlerTests
{
    private const int NeteasePort = 37250;
    private const int KugouPort = 37251;

    /// <summary>
    /// 脚本式内层 handler：按序消费步骤（异常=抛出，响应=返回），耗尽后重复最后一步。
    /// </summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly object[] _steps;
        public int Calls { get; private set; }

        public ScriptedHandler(params object[] steps) => _steps = steps;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var step = _steps[Math.Min(Calls, _steps.Length) - 1];
            return step is Exception exception
                ? Task.FromException<HttpResponseMessage>(exception)
                : Task.FromResult((HttpResponseMessage)step);
        }
    }

    private static HttpRequestException ConnectionRefused()
        => new("connection refused", new SocketException((int)SocketError.ConnectionRefused));

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK);

    private static HttpClient CreateClient(
        ScriptedHandler inner,
        Action<int> onResurrect,
        out ResurrectCounter counter,
        TimeSpan? cooldown = null,
        CancellationToken appLifetime = default)
    {
        counter = new ResurrectCounter();
        var captured = counter;
        var handler = new LocalProxyResilienceHandler(
            new[] { NeteasePort, KugouPort },
            (port, ct) =>
            {
                captured.Count++;
                onResurrect(port);
                return Task.CompletedTask;
            },
            appLifetime,
            inner,
            cooldown);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    internal sealed class ResurrectCounter
    {
        public int Count;
    }

    private static async Task AssertRefusedAsync(Func<Task<HttpResponseMessage>> request)
    {
        await Assert.ThrowsAsync<HttpRequestException>(request);
    }

    [Fact]
    public async Task SuccessOnFirstAttempt_DoesNotResurrect()
    {
        var inner = new ScriptedHandler(Ok());
        using var client = CreateClient(inner, _ => { }, out var counter);

        using var response = await client.GetAsync($"http://127.0.0.1:{NeteasePort}/search?keywords=t");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, inner.Calls);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task ConnectionRefused_ResurrectsAndRetriesOnce()
    {
        var inner = new ScriptedHandler(ConnectionRefused(), Ok());
        using var client = CreateClient(inner, _ => { }, out var counter);

        using var response = await client.GetAsync($"http://127.0.0.1:{KugouPort}/login/qr/check?key=k");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task RetryStillRefused_PropagatesAndEntersCooldown()
    {
        var inner = new ScriptedHandler(ConnectionRefused(), ConnectionRefused(), ConnectionRefused());
        using var client = CreateClient(inner, _ => { }, out var counter);

        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));
        Assert.Equal(2, inner.Calls);
        Assert.Equal(1, counter.Count);

        // 冷却期内：不再拉起，请求直接失败
        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));
        Assert.Equal(3, inner.Calls);
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task CooldownExpires_AllowsResurrectAgain()
    {
        var inner = new ScriptedHandler(
            ConnectionRefused(), ConnectionRefused(), ConnectionRefused(), ConnectionRefused(), Ok());
        using var client = CreateClient(inner, _ => { }, out var counter, cooldown: TimeSpan.FromMilliseconds(80));

        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));
        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));
        Assert.Equal(1, counter.Count);

        await Task.Delay(200);
        using var response = await client.GetAsync($"http://127.0.0.1:{NeteasePort}/search");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(5, inner.Calls);
        Assert.Equal(2, counter.Count);
    }

    [Fact]
    public void SystemTransport_UsesNativeDefaultProxy()
    {
        using var handler = new LocalProxyResilienceHandler(
            new[] { NeteasePort, KugouPort }, (_, _) => Task.CompletedTask, CancellationToken.None);

        var system = Assert.IsType<SocketsHttpHandler>(handler.InnerHandler);
        Assert.True(system.UseProxy);
        Assert.Null(system.Proxy);
    }

    [Theory]
    [InlineData("http://127.0.0.1:9999/weather")]
    [InlineData("http://music.example.test:37251/weather")]
    public async Task NonProxyEndpoint_UsesSystemTransportAndDoesNotResurrect(string url)
    {
        var loopback = new ScriptedHandler(Ok());
        var system = new ScriptedHandler(ConnectionRefused());
        var counter = new ResurrectCounter();
        using var client = new HttpClient(new LocalProxyResilienceHandler(
            new[] { NeteasePort, KugouPort },
            (_, _) =>
            {
                counter.Count++;
                return Task.CompletedTask;
            },
            CancellationToken.None,
            loopback,
            systemHandler: system));

        await AssertRefusedAsync(() => client.GetAsync(url));

        Assert.Equal(0, loopback.Calls);
        Assert.Equal(1, system.Calls);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task PostRequests_AreNotReplayed()
    {
        var inner = new ScriptedHandler(ConnectionRefused(), Ok());
        using var client = CreateClient(inner, _ => { }, out var counter);

        await AssertRefusedAsync(() => client.PostAsync(
            $"http://127.0.0.1:{KugouPort}/verify/bridge/report", new StringContent("x")));

        Assert.Equal(1, inner.Calls);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task HttpErrorStatus_PassesThroughWithoutResurrect()
    {
        var inner = new ScriptedHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var client = CreateClient(inner, _ => { }, out var counter);

        using var response = await client.GetAsync($"http://127.0.0.1:{KugouPort}/search?keywords=t");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, inner.Calls);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task ResurrectThrows_StillRetriesAndEntersCooldown()
    {
        var inner = new ScriptedHandler(ConnectionRefused(), ConnectionRefused(), ConnectionRefused());
        var counter = new ResurrectCounter();
        var handler = new LocalProxyResilienceHandler(
            new[] { NeteasePort, KugouPort },
            (_, _) =>
            {
                counter.Count++;
                throw new InvalidOperationException("spawn failed");
            },
            CancellationToken.None,
            inner,
            TimeSpan.FromMilliseconds(80));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{KugouPort}/search"));
        Assert.Equal(1, counter.Count);

        // 冷却内快速失败且不再触发已抛异常的拉起
        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{KugouPort}/search"));
        Assert.Equal(3, inner.Calls);
        Assert.Equal(1, counter.Count);
    }

    // 拉起超过消费方预算（Broker 8s/HttpClient 30s）时请求令牌先被取消：
    // 不得在已取消的令牌上重试（无意义请求+凭空多出的 TaskCanceledException 断点），
    // 回抛原始连接失败。.NET 在令牌已取消时会把 handler 抛出的异常包装为
    // TaskCanceledException（原始连接失败保留在 InnerException 链），属平台取消契约
    [Fact]
    public async Task RequestCancelledDuringResurrect_DoesNotRetryAndPreservesConnectFailure()
    {
        var inner = new ScriptedHandler(ConnectionRefused(), ConnectionRefused(), ConnectionRefused());
        var counter = new ResurrectCounter();
        var resurrectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResurrect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new LocalProxyResilienceHandler(
            new[] { NeteasePort, KugouPort },
            (_, _) =>
            {
                counter.Count++;
                resurrectEntered.SetResult();
                return releaseResurrect.Task;
            },
            CancellationToken.None,
            inner,
            TimeSpan.FromMilliseconds(200));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var requestCts = new CancellationTokenSource();

        var requestTask = client.GetAsync($"http://127.0.0.1:{NeteasePort}/search", requestCts.Token);
        await resurrectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await requestCts.CancelAsync();
        releaseResurrect.SetResult();

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => requestTask);
        Assert.True(ContainsRefusedSocket(thrown), $"connect failure not preserved: {thrown}");
        Assert.Equal(1, inner.Calls); // 已取消的令牌上不再发出重试

        // 拉起未证实成功：冷却内的后续请求直接失败，不再触发拉起
        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));
        Assert.Equal(2, inner.Calls);
        Assert.Equal(1, counter.Count);
    }

    private static bool ContainsRefusedSocket(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
                return true;
        }

        return false;
    }

    [Fact]
    public async Task AppLifetimeCancelled_DoesNotResurrect()
    {
        var inner = new ScriptedHandler(ConnectionRefused());
        using var appCts = new CancellationTokenSource();
        await appCts.CancelAsync();
        var counter = new ResurrectCounter();
        var handler = new LocalProxyResilienceHandler(
            new[] { NeteasePort, KugouPort },
            (_, _) =>
            {
                counter.Count++;
                return Task.CompletedTask;
            },
            appCts.Token,
            inner);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));

        Assert.Equal(1, inner.Calls);
        Assert.Equal(0, counter.Count);
    }

    // Node 冷启动常超消费方短预算：重试撞上 HttpClient 超时抛 TaskCanceledException 时
    // 不得让其逃逸（调试期表现为"用户代码未处理"断点），须按复活失败处理——进入冷却
    // 并回抛原始连接失败
    [Fact]
    public async Task RetryTimesOut_ThrowsOriginalConnectFailureAndEntersCooldown()
    {
        var retryTimeout = new TaskCanceledException("simulated HttpClient timeout", new TimeoutException());
        var inner = new ScriptedHandler(ConnectionRefused(), retryTimeout, ConnectionRefused());
        using var client = CreateClient(inner, _ => { }, out var counter);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));
        Assert.True(ContainsRefusedSocket(thrown), $"connect failure not preserved: {thrown}");
        Assert.Equal(2, inner.Calls);
        Assert.Equal(1, counter.Count);

        // 复活未证实成功：冷却内的后续请求直接失败，不再触发拉起
        await AssertRefusedAsync(() => client.GetAsync($"http://127.0.0.1:{NeteasePort}/search"));
        Assert.Equal(3, inner.Calls);
        Assert.Equal(1, counter.Count);
    }

    // 消费方在重试在途时取消（Broker 预算/HttpClient 超时先于复活完成）：与重试前取消
    // 同语义——回抛原始连接失败，消费方按"代理不可达"归类而非取消
    [Fact]
    public async Task RetryCancelledMidFlight_ThrowsOriginalConnectFailure()
    {
        var inner = new HangOnRetryHandler(ConnectionRefused());
        var counter = new ResurrectCounter();
        var handler = new LocalProxyResilienceHandler(
            new[] { NeteasePort, KugouPort },
            (_, _) =>
            {
                counter.Count++;
                return Task.CompletedTask;
            },
            CancellationToken.None,
            inner);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var requestCts = new CancellationTokenSource();

        var requestTask = client.GetAsync($"http://127.0.0.1:{NeteasePort}/search", requestCts.Token);
        await inner.RetryEntered.WaitAsync(TimeSpan.FromSeconds(2));
        await requestCts.CancelAsync();

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => requestTask);
        Assert.True(ContainsRefusedSocket(thrown), $"connect failure not preserved: {thrown}");
        Assert.Equal(2, inner.Calls);
        Assert.Equal(1, counter.Count);
    }

    /// <summary>
    /// 首次调用抛连接失败、重试调用挂起直到令牌取消的内层 handler，用于锚定重试在途取消语义。
    /// </summary>
    private sealed class HangOnRetryHandler : HttpMessageHandler
    {
        private readonly Exception _firstFailure;
        private readonly TaskCompletionSource _retryEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls { get; private set; }
        public Task RetryEntered => _retryEntered.Task;

        public HangOnRetryHandler(Exception firstFailure) => _firstFailure = firstFailure;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls == 1)
                throw _firstFailure;
            _retryEntered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
