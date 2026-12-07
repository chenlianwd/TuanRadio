using System;
using System.Diagnostics;
using System.Reflection;
using System.Reactive.Concurrency;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using ReactiveUI;
using Serilog;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 应用对「播放器自带的本地运行时」的接线：启动时按设置决定拉不拉，两条退出路径都把它停掉。
// App 是 Avalonia 的单例应用类，测试里用绕过构造函数的实例加反射注入依赖
// （字段注入手法同 MusicApiServerShutdownTests）；判定与容错本体在 ManagedOllamaLifetime，单独直测。
public class ManagedOllamaLifetimeTests
{
    private const string ManagedUrl = "http://127.0.0.1:11440/v1";

    /// <summary>只认一种服务类型的容器替身。故意不实现 IDisposable：退出路径上只能靠显式的那一停。</summary>
    private sealed class SingleServiceProvider(Type registeredType, object instance) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == registeredType ? instance : null;
    }

    private sealed class NoApi : IOllamaApiClient
    {
        public Task<OllamaServerInfo?> ProbeAsync(Uri rootUrl, CancellationToken cancellationToken)
            => Task.FromResult<OllamaServerInfo?>(null);

        public Task<bool> HasModelAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
            => Task.FromResult(false);

        public Task PullAsync(
            Uri rootUrl, string model, Action<OllamaPullProgress>? progress, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task WarmUpAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private static Process StartStub() =>
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 60 127.0.0.1 > nul",
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;

    private static void Cleanup(Process process)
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

    /// <summary>一台「正在跑着托管进程」的服务：桩进程与作业对象照生产的字段注入进去。</summary>
    private static (OllamaManagedServer Server, Process Process) CreateRunningServer()
    {
        var server = new OllamaManagedServer(new NoApi());
        var job = KillOnCloseJob.TryCreate();
        Assert.NotNull(job);
        var process = StartStub();
        Assert.True(job!.TryAssign(process));
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(OllamaManagedServer).GetField("_process", flags)!.SetValue(server, process);
        typeof(OllamaManagedServer).GetField("_childJob", flags)!.SetValue(server, job);
        return (server, process);
    }

    private static App CreateApp(IServiceProvider? services, MainWindowViewModel? mainVm)
    {
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(App).GetField("_serviceProvider", flags)!.SetValue(app, services);
        typeof(App).GetField("_mainVm", flags)!.SetValue(app, mainVm);
        typeof(App).GetField("_lifetimeCts", flags)!.SetValue(app, new CancellationTokenSource());
        return app;
    }

    [Theory]
    [InlineData(true, "local", "qwen3.5:4b", ManagedUrl, true)]
    [InlineData(true, " OLLAMA ", "qwen3.5:4b", ManagedUrl, true)]
    // 复用用户自己装的 Ollama：不带托管标志，那里有没有服务在跑不归播放器管
    [InlineData(false, "local", "qwen3.5:4b", "http://127.0.0.1:11434/v1", false)]
    [InlineData(true, "openai", "glm-4.7-flash", "https://open.bigmodel.cn/api/paas/v4", false)]
    [InlineData(true, "local", "", ManagedUrl, false)]
    [InlineData(true, "local", "qwen3.5:4b", "", false)]
    [InlineData(true, "local", "qwen3.5:4b", "不是地址", false)]
    public void ShouldStart_RequiresTheManagedFlag_ALocalProvider_AModelAndAnAddress(
        bool managed, string? provider, string? model, string? baseUrl, bool expected)
    {
        var shouldStart = ManagedOllamaLifetime.ShouldStart(managed, provider, model, baseUrl, out var url);

        Assert.Equal(expected, shouldStart);
        Assert.Equal(expected ? new Uri(ManagedUrl) : null, url);
    }

    [Fact]
    public async Task StartAsync_SwallowsStartupFailures_ButPassesCancellationThrough()
    {
        var setup = new AiSetupLocalTests.FakeLocalSetup { StartupError = new InvalidOperationException("boom") };
        var services = new SingleServiceProvider(typeof(IOllamaLocalSetup), setup);

        // 运行时起不来只记日志：开台照常，AI 功能表现为连接失败
        await ManagedOllamaLifetime.StartAsync(services, true, "local", "qwen3.5:4b", ManagedUrl, CancellationToken.None);
        Assert.Equal(1, setup.StartupCalls);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        setup.StartupError = new OperationCanceledException(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ManagedOllamaLifetime.StartAsync(services, true, "local", "qwen3.5:4b", ManagedUrl, cts.Token));
    }

    [Fact]
    public async Task StartAsync_WithoutTheSetupService_DoesNothing()
        => await ManagedOllamaLifetime.StartAsync(null, true, "local", "qwen3.5:4b", ManagedUrl, CancellationToken.None);

    [AvaloniaFact]
    public async Task StartupHook_WithAManagedConfig_StartsTheRuntime_WithTheConfiguredAddressAndModel()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        try
        {
            var setup = new AiSetupLocalTests.FakeLocalSetup();
            var app = CreateApp(new SingleServiceProvider(typeof(IOllamaLocalSetup), setup), vm);
            var settings = vm.SettingsVM;
            settings.OllamaManagedRuntime = true;
            settings.SelectedProvider = "local";
            settings.Model = " qwen3.5:4b ";
            settings.BaseUrl = ManagedUrl;

            await app.EnsureManagedOllamaAsync(CancellationToken.None);

            Assert.Equal(1, setup.StartupCalls);
            Assert.Equal(new Uri(ManagedUrl), setup.StartupUrl);
            Assert.Equal("qwen3.5:4b", setup.StartupModel);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaTheory]
    // 不带托管标志（复用用户自己的 Ollama）、配置的是云端、缺模型名或缺地址：都不去拉
    [InlineData(false, "local", "qwen3.5:4b", ManagedUrl)]
    [InlineData(true, "openai", "glm-4.7-flash", "https://open.bigmodel.cn/api/paas/v4")]
    [InlineData(true, "local", "", ManagedUrl)]
    [InlineData(true, "local", "qwen3.5:4b", "")]
    public async Task StartupHook_OtherwiseLeavesTheRuntimeAlone(bool managed, string provider, string model, string baseUrl)
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        try
        {
            var setup = new AiSetupLocalTests.FakeLocalSetup();
            var app = CreateApp(new SingleServiceProvider(typeof(IOllamaLocalSetup), setup), vm);
            var settings = vm.SettingsVM;
            settings.OllamaManagedRuntime = managed;
            settings.SelectedProvider = provider;
            settings.Model = model;
            settings.BaseUrl = baseUrl;

            await app.EnsureManagedOllamaAsync(CancellationToken.None);

            Assert.Equal(0, setup.StartupCalls);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartupHook_WithoutSettings_DoesNothing()
    {
        var app = CreateApp(null, mainVm: null);

        await app.EnsureManagedOllamaAsync(CancellationToken.None);
    }

    [Fact]
    public void Stop_DisposesTheManagedServer_EndingItsProcess()
    {
        var (server, process) = CreateRunningServer();
        int pid = process.Id;
        try
        {
            ManagedOllamaLifetime.Stop(new SingleServiceProvider(typeof(OllamaManagedServer), server));

            Assert.True(WaitForProcessExit(pid, 5000), "播放器拉起的进程必须随停用收走");
            Assert.False(server.IsRunning);
        }
        finally
        {
            Cleanup(process);
        }
    }

    [Fact]
    public void Stop_WithoutTheManagedServer_DoesNothing()
    {
        ManagedOllamaLifetime.Stop(null);
        ManagedOllamaLifetime.Stop(new SingleServiceProvider(typeof(IOllamaLocalSetup), new AiSetupLocalTests.FakeLocalSetup()));
    }

    // 更新重启不经 DI 容器释放：这条路径漏了显式那一停，模型进程就只能等进程退出时由作业对象兜底
    [Fact]
    public void UpdateRestart_StopsTheManagedServer()
        => AssertExitPathStopsTheManagedServer("PrepareForUpdateRestart");

    [Fact]
    public void Shutdown_StopsTheManagedServer()
        => AssertExitPathStopsTheManagedServer("OnShutdownRequested");

    private static void AssertExitPathStopsTheManagedServer(string exitPath)
    {
        var (server, process) = CreateRunningServer();
        int pid = process.Id;
        var originalLogger = Log.Logger;
        try
        {
            // 容器替身不可释放：这条路径上只有显式的那一停能把进程收走
            var app = CreateApp(new SingleServiceProvider(typeof(OllamaManagedServer), server), mainVm: null);
            // 退出路径末尾会关掉并清空静态日志器：先换成一次性的，测完还原
            Log.Logger = new LoggerConfiguration().CreateLogger();

            var method = typeof(App).GetMethod(exitPath, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);
            var arguments = method!.GetParameters().Length == 0
                ? null
                : new object?[] { null, new ShutdownRequestedEventArgs() };
            method.Invoke(app, arguments);

            Assert.True(WaitForProcessExit(pid, 5000), $"{exitPath} 必须停掉播放器拉起的本地运行时");
        }
        finally
        {
            Log.Logger = originalLogger;
            Cleanup(process);
        }
    }
}
