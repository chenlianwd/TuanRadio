using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 本地音乐代理（127.0.0.1:37250/37251）的连接级自愈。代理进程死亡——典型为启动时
/// 复用的孤儿代理在会话中途退出，或自有进程崩溃——会让请求以"连接被拒绝/重置"失败，
/// 且 StartAsync 只在应用启动时执行一次，整个会话将永久失联。此 handler 挂在共享
/// HttpClient 上：回环音乐代理端口走直连，其他请求交给 .NET 的系统代理处理器。
/// 捕获本地代理连接级失败后，先触发对应 MusicApiServer 重新拉起
/// 再重试一次；重试仍失败（连接拒绝/重置、超时或取消）则进入短冷却，冷却期内直接失败，
/// 避免每次请求都付出完整的拉起等待。仅重放 GET/HEAD——带请求体的请求无法安全重发。
/// </summary>
internal sealed class LocalProxyResilienceHandler : DelegatingHandler
{
    private static readonly TimeSpan DefaultResurrectCooldown = TimeSpan.FromSeconds(30);

    private readonly IReadOnlyCollection<int> _proxyPorts;
    private readonly Func<int, CancellationToken, Task> _resurrectAsync;
    private readonly CancellationToken _appLifetime;
    private readonly TimeSpan _resurrectCooldown;
    private readonly HttpMessageInvoker _loopbackTransport;
    private readonly ConcurrentDictionary<int, DateTimeOffset> _cooldownUntil = new();

    public LocalProxyResilienceHandler(
        IReadOnlyCollection<int> proxyPorts,
        Func<int, CancellationToken, Task> resurrectAsync,
        CancellationToken appLifetime,
        HttpMessageHandler? loopbackHandler = null,
        TimeSpan? resurrectCooldown = null,
        HttpMessageHandler? systemHandler = null)
    {
        _proxyPorts = proxyPorts;
        _resurrectAsync = resurrectAsync;
        _appLifetime = appLifetime;
        _resurrectCooldown = resurrectCooldown ?? DefaultResurrectCooldown;
        // 保留 .NET 原生系统代理，包括 Windows 配置的多个代理地址及其故障切换。
        InnerHandler = systemHandler ?? new SocketsHttpHandler();
        // 两个代理的桌面 API 直接返回数据，禁止重定向让直连通道始终留在回环。
        _loopbackTransport = new HttpMessageInvoker(loopbackHandler ?? new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { IsLoopback: true } uri || !_proxyPorts.Contains(uri.Port))
            return await base.SendAsync(request, cancellationToken);

        if (!IsReplayable(request))
            return await _loopbackTransport.SendAsync(request, cancellationToken);

        var port = uri.Port;
        try
        {
            return await _loopbackTransport.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex) when (LocalProxyTransport.IsConnectFailure(ex) && CanResurrect(port, cancellationToken))
        {
            Log.Information(
                "Local music proxy on port {Port} is unreachable; restarting it and retrying once", port);
            try
            {
                // 用应用级令牌而非请求令牌：请求被取消也不应中止已开始的拉起
                await _resurrectAsync(port, _appLifetime);
            }
            catch (Exception resurrectEx)
            {
                Log.Debug(resurrectEx, "Music proxy resurrect attempt failed for port {Port}", port);
            }

            // 拉起期间请求令牌可能已被取消（HttpClient 超时/消费方预算）：已取消的令牌上重试
            // 只会立刻抛 TaskCanceledException，回抛原始连接失败让消费方按"代理不可达"归类
            if (cancellationToken.IsCancellationRequested)
            {
                _cooldownUntil[port] = DateTimeOffset.UtcNow + _resurrectCooldown;
                throw;
            }

            try
            {
                var response = await _loopbackTransport.SendAsync(request, cancellationToken);
                _cooldownUntil.TryRemove(port, out _);
                return response;
            }
            catch (Exception retryEx) when (
                retryEx is HttpRequestException retryConnect && LocalProxyTransport.IsConnectFailure(retryConnect)
                || retryEx is OperationCanceledException)
            {
                _cooldownUntil[port] = DateTimeOffset.UtcNow + _resurrectCooldown;
                // 重试以超时/取消告终同样视为复活失败（Node 冷启动常超消费方短预算）：
                // 回抛原始连接失败供消费方按"代理不可达"归类，不让重试链凭空
                // 抛出的 TaskCanceledException 逃逸成取消语义
                ExceptionDispatchInfo.Capture(ex).Throw();
                throw;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _loopbackTransport.Dispose();
        base.Dispose(disposing);
    }

    private bool CanResurrect(int port, CancellationToken requestCancellationToken)
        => !requestCancellationToken.IsCancellationRequested
           && !_appLifetime.IsCancellationRequested
           && (!_cooldownUntil.TryGetValue(port, out var until) || DateTimeOffset.UtcNow >= until);

    private static bool IsReplayable(HttpRequestMessage request)
        => request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
}
