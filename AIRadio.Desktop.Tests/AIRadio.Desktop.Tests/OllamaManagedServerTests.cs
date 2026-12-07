using System.Diagnostics;
using System.Net;
using System.Reflection;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 托管子进程的生命周期：拉起时带全套环境变量、同端口已在跑不重复拉、就绪不了或等待中被取消都要把进程收走、
/// 释放时先关作业句柄（关闭线程不阻塞）。桩进程与反射注入手法照 MusicApiServerShutdownTests。
/// </summary>
public class OllamaManagedServerTests : IDisposable
{
    private static readonly TimeSpan ReadyTimeout = OllamaManagedServer.ReadyTimeout;

    public void Dispose() => OllamaManagedServer.ReadyTimeout = ReadyTimeout;

    private sealed class FakeApi : IOllamaApiClient
    {
        public Func<Uri, OllamaServerInfo?> Probe { get; set; } = _ => null;

        public Task<OllamaServerInfo?> ProbeAsync(Uri rootUrl, CancellationToken cancellationToken)
        {
            var info = Probe(rootUrl);
            // 真实实现在令牌取消时抛取消异常：探测回调可以借此模拟「探测途中被取消」
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(info);
        }

        public Task<bool> HasModelAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task PullAsync(
            Uri rootUrl, string model, Action<OllamaPullProgress>? progress, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task WarmUpAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private static Process StartStub()
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 > nul")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            },
            EnableRaisingEvents = true,
        };
        process.Start();
        return process;
    }

    private static void InjectProcess(OllamaManagedServer server, Process? process, KillOnCloseJob? job)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(OllamaManagedServer).GetField("_process", flags)!.SetValue(server, process);
        typeof(OllamaManagedServer).GetField("_childJob", flags)!.SetValue(server, job);
    }

    private static bool WaitForProcessExit(int pid, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }

    private static void CleanupProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"cleanup kill failed: {ex.Message}");
        }
        finally
        {
            process.Dispose();
        }
    }

    [Fact]
    public void Dispose_DoesNotBlock_AndTheJobCloseEndsTheProcess()
    {
        using var server = new OllamaManagedServer(new FakeApi());
        var job = KillOnCloseJob.TryCreate();
        Assert.NotNull(job);
        var process = StartStub();
        // pid 须在注入前读取：Dispose 内部会释放 Process 对象
        int pid = process.Id;
        try
        {
            Assert.True(job!.TryAssign(process));
            InjectProcess(server, process, job);

            var sw = Stopwatch.StartNew();
            server.Dispose();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 2000,
                $"Dispose blocked for {sw.ElapsedMilliseconds}ms; kill must not run on the shutdown thread");
            Assert.True(WaitForProcessExit(pid, 5000), "process should end via job close (or the background kill fallback)");
            Assert.False(server.IsRunning);
            Assert.Null(server.Port);
        }
        finally
        {
            CleanupProcess(process);
            job?.Dispose();
        }
    }

    [Fact]
    public void Dispose_WithoutJob_StillEndsTheProcessViaBackgroundKill()
    {
        using var server = new OllamaManagedServer(new FakeApi());
        var process = StartStub();
        int pid = process.Id;
        try
        {
            InjectProcess(server, process, job: null);

            server.Dispose();

            Assert.True(WaitForProcessExit(pid, 5000), "background kill fallback should end the process even without a job");
        }
        finally
        {
            CleanupProcess(process);
        }
    }

    [Fact]
    public void Stop_IsSynchronous()
    {
        // 部署失败与换端口都依赖同步语义：Stop 返回即进程已死
        using var server = new OllamaManagedServer(new FakeApi());
        var process = StartStub();
        int pid = process.Id;
        try
        {
            InjectProcess(server, process, job: null);

            server.Stop();

            Assert.True(WaitForProcessExit(pid, 3000), "Stop must synchronously terminate the process");
            Assert.False(server.IsRunning);
            Assert.Null(server.Port);
        }
        finally
        {
            CleanupProcess(process);
        }
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        using var server = new OllamaManagedServer(new FakeApi());
        server.Dispose();
        server.Dispose();
    }

    [Fact]
    public void BuildEnvironment_WithoutProxy_PinsHostModelsAndIdleTimeout()
    {
        var environment = OllamaManagedServer.BuildEnvironment(11440, @"C:\models", null);

        Assert.Equal("127.0.0.1:11440", environment["OLLAMA_HOST"]);
        Assert.Equal(@"C:\models", environment["OLLAMA_MODELS"]);
        Assert.Equal("1", environment["OLLAMA_NO_CLOUD"]);
        Assert.Equal("30m", environment["OLLAMA_KEEP_ALIVE"]);
        // 不带代理时把继承来的代理变量清成空值（空值等于没设）：子进程默认整套继承本进程的环境变量
        Assert.Equal(string.Empty, environment["HTTP_PROXY"]);
        Assert.Equal(string.Empty, environment["HTTPS_PROXY"]);
        Assert.False(environment.ContainsKey("NO_PROXY"));
    }

    [Theory]
    // 代理地址取自用户的系统设置，各人不同：本机回环的别的端口、公司网关（主机名、账号密码、不写端口）、IPv6。原样带过去
    [InlineData("http://127.0.0.1:7890/", "http://127.0.0.1:7890")]
    [InlineData("http://user:secret@proxy.corp.example:3128/", "http://user:secret@proxy.corp.example:3128")]
    [InlineData("http://proxy.corp.example/", "http://proxy.corp.example")]
    [InlineData("http://[::1]:7890/", "http://[::1]:7890")]
    public void BuildEnvironment_WithProxy_PassesItAlongForModelDownloads_ExceptForLoopback(
        string systemProxy, string expected)
    {
        var environment = OllamaManagedServer.BuildEnvironment(11440, @"C:\models", new Uri(systemProxy));

        // 去掉末尾斜杠：Ollama 把这个值原样塞进请求行的场景下，多一个斜杠就多一条错误路径
        Assert.Equal(expected, environment["HTTPS_PROXY"]);
        Assert.Equal(expected, environment["HTTP_PROXY"]);
        Assert.Equal("localhost,127.0.0.1", environment["NO_PROXY"]);
    }

    [Fact]
    public async Task EnsureStarted_LaunchesServeWithTheManagedEnvironment_AndEndsTheProcessOnDispose()
    {
        OllamaManagedServer.ReadyTimeout = TimeSpan.FromSeconds(5);
        var api = new FakeApi { Probe = root => new OllamaServerInfo(root, "0.40.21") };
        var startInfos = new List<ProcessStartInfo>();
        var pids = new List<int>();
        using var server = new OllamaManagedServer(
            api,
            proxyResolver: () => null,
            processFactory: info =>
            {
                startInfos.Add(info);
                var process = StartStub();
                pids.Add(process.Id);
                return process;
            });

        var root = await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);

        Assert.Equal(new Uri("http://127.0.0.1:11440/"), root);
        Assert.True(server.IsRunning);
        Assert.Equal(11440, server.Port);
        var startInfo = Assert.Single(startInfos);
        Assert.Equal(@"C:\runtime\ollama.exe", startInfo.FileName);
        Assert.Equal("serve", startInfo.Arguments);
        Assert.Equal(@"C:\runtime", startInfo.WorkingDirectory);
        Assert.False(startInfo.UseShellExecute);
        Assert.Equal("127.0.0.1:11440", startInfo.Environment["OLLAMA_HOST"]);
        Assert.Equal(@"C:\models", startInfo.Environment["OLLAMA_MODELS"]);
        Assert.Equal("1", startInfo.Environment["OLLAMA_NO_CLOUD"]);
        Assert.Equal("30m", startInfo.Environment["OLLAMA_KEEP_ALIVE"]);
        Assert.Equal(string.Empty, startInfo.Environment["HTTPS_PROXY"]);

        server.Dispose();
        Assert.True(WaitForProcessExit(Assert.Single(pids), 5000), "托管进程必须随播放器退出");
    }

    [Fact]
    public async Task NotUsingTheProxy_ClearsProxyVariablesInheritedFromThisProcess()
    {
        // 有的机器把代理设成环境变量，而不是写在系统设置里（开发机、公司电脑常见）。播放器进程带着它们启动时，
        // 子进程默认整套继承——不显式清掉的话，用户没勾「使用系统代理」模型照样走代理。
        // 实测（隔离实例 + 只数连接的假代理）：原样继承时假代理收到连接，置空后直连
        var previous = Environment.GetEnvironmentVariable("HTTPS_PROXY");
        Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://proxy.example:3128");
        var api = new FakeApi { Probe = root => new OllamaServerInfo(root, "0.40.21") };
        ProcessStartInfo? startInfo = null;
        using var server = new OllamaManagedServer(
            api,
            proxyResolver: () => new Uri("http://proxy.example:3128"),
            processFactory: info =>
            {
                startInfo = info;
                return StartStub();
            });
        try
        {
            await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);

            // 交给子进程的环境里，继承来的那一个值被空值盖掉了
            Assert.NotNull(startInfo);
            Assert.Equal(string.Empty, startInfo.Environment["HTTPS_PROXY"]);
            Assert.Equal(string.Empty, startInfo.Environment["HTTP_PROXY"]);
        }
        finally
        {
            // 本程序集禁用并行；用完还原，不波及后面的用例
            Environment.SetEnvironmentVariable("HTTPS_PROXY", previous);
        }
    }

    [Fact]
    public async Task EnsureStarted_SamePortAlreadyReady_DoesNotRelaunch()
    {
        var api = new FakeApi { Probe = root => new OllamaServerInfo(root, "0.40.21") };
        var launches = 0;
        using var server = new OllamaManagedServer(
            api, proxyResolver: () => null, processFactory: _ => { launches++; return StartStub(); });

        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);
        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);

        Assert.Equal(1, launches);
    }

    [Fact]
    public async Task EnsureStarted_DifferentPort_EndsTheOldProcessAndRelaunches()
    {
        var api = new FakeApi { Probe = root => new OllamaServerInfo(root, "0.40.21") };
        var pids = new List<int>();
        using var server = new OllamaManagedServer(
            api, proxyResolver: () => null,
            processFactory: _ =>
            {
                var process = StartStub();
                pids.Add(process.Id);
                return process;
            });

        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);
        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11441, useProxy: false, CancellationToken.None);

        Assert.Equal(2, pids.Count);
        Assert.True(WaitForProcessExit(pids[0], 5000), "换端口后旧进程不能留着占端口");
        Assert.Equal(11441, server.Port);
    }

    [Fact]
    public async Task EnsureStarted_NeverReady_EndsTheProcessAndThrows()
    {
        OllamaManagedServer.ReadyTimeout = TimeSpan.FromMilliseconds(300);
        var pids = new List<int>();
        using var server = new OllamaManagedServer(
            new FakeApi(), proxyResolver: () => null,
            processFactory: _ =>
            {
                var process = StartStub();
                pids.Add(process.Id);
                return process;
            });

        await Assert.ThrowsAsync<TimeoutException>(
            () => server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None));

        Assert.True(WaitForProcessExit(Assert.Single(pids), 5000), "就绪不了的进程必须收走");
        Assert.False(server.IsRunning);
        Assert.Null(server.Port);
    }

    [Fact]
    public async Task EnsureStarted_CancelledWhileWaiting_EndsTheProcessAndRethrows()
    {
        using var cts = new CancellationTokenSource();
        var pids = new List<int>();
        using var server = new OllamaManagedServer(
            new FakeApi { Probe = _ => { cts.Cancel(); return null; } },
            proxyResolver: () => null,
            processFactory: _ =>
            {
                var process = StartStub();
                pids.Add(process.Id);
                return process;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, cts.Token));

        Assert.True(WaitForProcessExit(Assert.Single(pids), 5000), "取消后进程必须收走");
        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task EnsureStarted_CancelledWhileRecheckingARunningServer_LeavesThatServerAlone()
    {
        // 应用启动时拉起的服务已经在跑；之后向导再调用一次，恰好在这时被取消（用户点了取消）。
        // 进程不是这一轮拉起的，不该跟着一起停掉——否则本次会话里 AI 会静默失效
        var api = new FakeApi { Probe = root => new OllamaServerInfo(root, "0.40.21") };
        var pids = new List<int>();
        using var server = new OllamaManagedServer(
            api, proxyResolver: () => null,
            processFactory: _ =>
            {
                var process = StartStub();
                pids.Add(process.Id);
                return process;
            });
        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);
        var pid = Assert.Single(pids);

        // 第二次调用进来时服务已在跑，只做一次确认探测；取消落在这次探测上
        using var cts = new CancellationTokenSource();
        api.Probe = root => { cts.Cancel(); return new OllamaServerInfo(root, "0.40.21"); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, cts.Token));

        Assert.True(server.IsRunning);
        Assert.Equal(11440, server.Port);
        Assert.False(WaitForProcessExit(pid, 500), "不是这一轮拉起的服务不能被取消波及");
        Assert.Single(pids);
    }

    [Fact]
    public async Task EnsureStarted_ProxyIsOptIn_AndSwitchingItRestartsTheServerOnTheSamePort()
    {
        // 托管服务平时只需要应答本机：不带代理启动。只有用户点名要走系统代理拉模型时才带着代理启动，端口不变。
        // 用户的代理流量可能是付费的，默认带上就是替他花流量
        var api = new FakeApi { Probe = root => new OllamaServerInfo(root, "0.40.21") };
        var startInfos = new List<ProcessStartInfo>();
        var pids = new List<int>();
        using var server = new OllamaManagedServer(
            api, proxyResolver: () => new Uri("http://proxy.example:3128"),
            processFactory: info =>
            {
                startInfos.Add(info);
                var process = StartStub();
                pids.Add(process.Id);
                return process;
            });
        Assert.True(server.CanUseProxy);

        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);
        Assert.Equal(string.Empty, Assert.Single(startInfos).Environment["HTTPS_PROXY"]);

        // 设置没变：不重启
        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: false, CancellationToken.None);
        Assert.Single(startInfos);

        await server.EnsureStartedAsync(@"C:\runtime\ollama.exe", @"C:\models", 11440, useProxy: true, CancellationToken.None);

        Assert.Equal(2, startInfos.Count);
        Assert.Equal("http://proxy.example:3128", startInfos[1].Environment["HTTPS_PROXY"]);
        Assert.True(WaitForProcessExit(pids[0], 5000), "换成带代理的配置后，不带代理的旧进程不能留着");
        Assert.Equal(11440, server.Port);
    }

    [Fact]
    public void CanUseProxy_IsFalseWhenTheSystemHasNoProxy()
    {
        using var server = new OllamaManagedServer(new FakeApi(), proxyResolver: () => null);

        Assert.False(server.CanUseProxy);
    }

    /// <summary>替身系统代理：对任何目标都答同一个地址，或者直接放行。</summary>
    private sealed class FixedProxy(Uri? address, bool bypassed) : IWebProxy
    {
        public Uri? GetProxy(Uri destination) => address;
        public bool IsBypassed(Uri host) => bypassed;
        public ICredentials? Credentials { get; set; }
    }

    [Theory]
    // 没有装代理软件：系统里什么都没有
    [InlineData(null, false, false)]
    // 系统把这个地址列为不走代理
    [InlineData("http://10.0.0.2:8080", true, false)]
    // 有的实现对不走代理的目标返回目标地址本身
    [InlineData("https://registry.ollama.ai/", false, false)]
    [InlineData("http://127.0.0.1:7890", false, true)]
    [InlineData("http://user:secret@proxy.corp.example:3128/", false, true)]
    [InlineData("http://proxy.corp.example/", false, true)]
    [InlineData("http://[::1]:7890/", false, true)]
    public void ResolveSystemProxy_TakesWhateverAddressTheSystemUsesForTheModelLibrary(
        string? answer, bool bypassed, bool expected)
    {
        var original = HttpClient.DefaultProxy;
        try
        {
            // 用户机器上的代理设置五花八门：只认「.NET 说访问模型库该用哪个地址」，
            // 不预设端口，也不预设是本机回环；没有代理就是没有
            HttpClient.DefaultProxy = new FixedProxy(answer == null ? null : new Uri(answer), bypassed);

            var proxy = OllamaManagedServer.ResolveSystemProxy();

            Assert.Equal(expected, proxy != null);
            if (expected)
                Assert.Equal(answer!.TrimEnd('/'), proxy!.GetLeftPart(UriPartial.Authority));
        }
        finally
        {
            HttpClient.DefaultProxy = original;
        }
    }
}
