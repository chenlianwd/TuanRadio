using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Moq;
using ReactiveUI;
using System.Reactive;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 「免费开启 AI DJ」向导的本机路线：检测三分支、与云端路线互斥、部署进度、验证保存与回滚、
// 托管标志落盘、卸载两步确认。本地部署服务用替身，全程不联网、不起进程。
// 本类的进度用例要求界面调度器同步执行：报告发生在后台线程上，回调里要立刻读到界面状态。
public class AiSetupLocalTests : IDisposable
{
    private readonly Mock<ILLMService> _mockLlm = new();
    // 替身的「当前运行配置」：向导失败时按它回滚
    private LLMConfig _runningConfig = new();
    private Dictionary<string, string> _slots = new(StringComparer.Ordinal);
    // 在 ResetStorage() 内赋值，构造函数看不到
    private Mock<ISecureStorage> _mockStorage = null!;
    private readonly string _dir;
    private readonly TimeSpan _verifyBudget = SettingsViewModel.LocalSetupVerifyBudget;
    private readonly TimeSpan _armTimeout = SettingsViewModel.LocalRemoveArmTimeout;
    private readonly IScheduler _originalScheduler = RxApp.MainThreadScheduler;
    private readonly string _originalLanguage = AppLanguage.Current;

    public AiSetupLocalTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        ResetStorage();
        _mockLlm.Setup(x => x.Configure(It.IsAny<LLMConfig>())).Callback<LLMConfig>(c => _runningConfig = c);
        _mockLlm.SetupGet(x => x.CurrentConfig).Returns(() => _runningConfig);
        SetupChatReply("你好！");
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        AppLanguage.Apply("zh");
    }

    public void Dispose()
    {
        SettingsViewModel.LocalSetupVerifyBudget = _verifyBudget;
        SettingsViewModel.LocalRemoveArmTimeout = _armTimeout;
        RxApp.MainThreadScheduler = _originalScheduler;
        AppLanguage.Apply(_originalLanguage);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // 内存版凭据库。多场景共用的测试在每个场景前重建：保存时镜像进旧单槽「llm」的 Key
    // 会被后续场景按既有的迁移回退逻辑取用，串场景
    private void ResetStorage()
    {
        _slots = new Dictionary<string, string>(StringComparer.Ordinal);
        _mockStorage = new Mock<ISecureStorage>();
        _mockStorage.Setup(s => s.GetApiKeyAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => _slots.TryGetValue(key, out var val) ? val : null);
        _mockStorage.Setup(s => s.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string key, string val) =>
            {
                _slots[key] = val;
                return Task.CompletedTask;
            });
        _mockStorage.Setup(s => s.DeleteApiKey(It.IsAny<string>()))
            .Callback((string key) => _slots.Remove(key));
    }

    private void SetupChatReply(string reply)
        => _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reply);

    /// <summary>让验证请求一直等到令牌取消：用来覆盖「部署途中/验证途中取消」与「验证超时」。</summary>
    private void HangChatUntilCancelled()
        => _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .Returns<string, List<ChatMessage>, CancellationToken>(async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return "never";
            });

    private string SettingsFile(string name = "settings.json")
    {
        Directory.CreateDirectory(_dir);
        return Path.Combine(_dir, name);
    }

    /// <summary>加载完成后进入本机路线并停在「检测完成」。</summary>
    private async Task<SettingsViewModel> CreateReadyVmAsync(
        FakeLocalSetup setup, LocalEnvironmentReport? report = null, string settingsName = "settings.json")
    {
        setup.Report = report ?? FakeLocalSetup.Absent();
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, SettingsFile(settingsName), openExternalUrl: _ => { });
        vm.OllamaLocalSetup = setup;
        await vm.LoadAsync();
        await vm.StartLocalSetupCommand.Execute().FirstAsync();
        return vm;
    }

    private async Task DeployAsync(SettingsViewModel vm)
        => await vm.DeployLocalCommand.Execute().FirstAsync();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "等待条件超时");
    }

    /// <summary>
    /// 等命令恢复可点。命令自己刚执行完的那一刻，「执行中」的落定还要在调度器上再走一步，
    /// 紧接着读会读到旧值——只在读「刚结束的那条命令」的可执行状态时需要等。
    /// </summary>
    private static async Task<bool> WaitForCanExecuteAsync(IReactiveCommand<Unit, Unit> command)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await command.CanExecute.FirstAsync())
                return true;
            await Task.Delay(20);
        }
        return false;
    }

    private static JsonElement ReadSettings(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.Clone();
    }

    private static HardwareSnapshot Hardware(long freeBytes = 500L << 30)
        => new(
            [new VideoAdapterInfo("NVIDIA GeForce RTX 5060", VideoAdapterVendor.Nvidia, 8L << 30)],
            32L << 30,
            "C:",
            freeBytes);

    /// <summary>本地部署服务的替身，界面用例也复用。</summary>
    internal sealed class FakeLocalSetup : IOllamaLocalSetup
    {
        /// <summary>检测报告；默认「本机没有 Ollama、磁盘充足」，省得每个用例都设一遍。</summary>
        public LocalEnvironmentReport Report { get; set; } = Absent();
        public LocalDeployResult Result { get; set; } = ManagedResult();
        public Exception? ProbeError { get; set; }
        public Exception? DeployError { get; set; }
        public Exception? RemoveError { get; set; }

        /// <summary>部署期间执行的回调；抛出的异常就是部署失败。</summary>
        public Func<IProgress<LocalDeployProgress>, CancellationToken, Task<LocalDeployResult>>? OnDeploy { get; set; }
        public bool Installed { get; set; }
        public long SizeBytes { get; set; }

        public int ProbeCalls { get; private set; }
        public int DeployCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int RemoveCalls { get; private set; }

        public static LocalDeployResult ManagedResult()
            => new(new Uri("http://127.0.0.1:11440/v1"), "qwen3.5:4b", Managed: true);

        public static LocalEnvironmentReport Absent(long freeBytes = 500L << 30)
        {
            var required = OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: true);
            return new LocalEnvironmentReport(null, false, false, Hardware(freeBytes), required, freeBytes >= required);
        }

        /// <summary>检测到系统里有代理的「本机没有 Ollama」。</summary>
        public static LocalEnvironmentReport AbsentWithProxy(long freeBytes = 500L << 30)
            => Absent(freeBytes) with { SystemProxyAvailable = true };

        public static LocalEnvironmentReport External(long freeBytes = 500L << 30)
        {
            var required = OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: false);
            return new LocalEnvironmentReport(
                new OllamaServerInfo(OllamaRuntimePackage.RootUri(11434), "0.40.8"),
                false, false, Hardware(freeBytes), required, freeBytes >= required);
        }

        public static LocalEnvironmentReport InstalledIdle(long freeBytes = 500L << 30)
        {
            var required = OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: true);
            return new LocalEnvironmentReport(null, true, false, Hardware(freeBytes), required, freeBytes >= required);
        }

        public Task<LocalEnvironmentReport> ProbeAsync(CancellationToken cancellationToken)
        {
            ProbeCalls++;
            if (ProbeError != null)
                throw ProbeError;
            return Task.FromResult(Report!);
        }

        /// <summary>最近一次部署有没有被要求走系统代理拉模型。</summary>
        public bool LastPullThroughProxy { get; private set; }

        public Task<LocalDeployResult> DeployAsync(
            IProgress<LocalDeployProgress>? progress, bool pullThroughProxy, CancellationToken cancellationToken)
        {
            DeployCalls++;
            LastPullThroughProxy = pullThroughProxy;
            if (DeployError != null)
                throw DeployError;
            if (OnDeploy != null)
                return OnDeploy(progress!, cancellationToken);
            // 托管路线部署完，运行时就算装好了（卸载行据此出现）
            if (Result.Managed)
                Installed = true;
            return Task.FromResult(Result);
        }

        /// <summary>启动自启那一步抛出的异常（模拟运行时起不来）。</summary>
        public Exception? StartupError { get; set; }
        public int StartupCalls { get; private set; }
        public Uri? StartupUrl { get; private set; }
        public string? StartupModel { get; private set; }

        public Task EnsureRunningForStartupAsync(Uri llmBaseUrl, string model, CancellationToken cancellationToken)
        {
            StartupCalls++;
            StartupUrl = llmBaseUrl;
            StartupModel = model;
            if (StartupError != null)
                throw StartupError;
            return Task.CompletedTask;
        }

        public Task StopManagedServerAsync()
        {
            StopCalls++;
            return Task.CompletedTask;
        }

        public bool IsManagedRuntimeInstalled => Installed;

        public Task<long> GetManagedSizeBytesAsync(CancellationToken cancellationToken)
            => Task.FromResult(SizeBytes);

        public Task RemoveManagedRuntimeAsync(CancellationToken cancellationToken)
        {
            RemoveCalls++;
            if (RemoveError != null)
                throw RemoveError;
            Installed = false;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task LocalRoute_IsOfferedOnlyWhenTheHostWiredTheSetupService()
    {
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, SettingsFile(), openExternalUrl: _ => { });
        Assert.False(vm.LocalSetupAvailable);

        vm.OllamaLocalSetup = new FakeLocalSetup();
        Assert.True(vm.LocalSetupAvailable);
    }

    [Fact]
    public async Task Start_ProbesTheMachine_AndStopsAtReady_WithAnHonestHardwareSummary()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);

        Assert.Equal(1, setup.ProbeCalls);
        Assert.Equal(0, setup.DeployCalls);
        Assert.Equal(AiLocalSetupPhase.Ready, vm.LocalSetupPhase);
        Assert.Equal(AiLocalEnvironment.Absent, vm.LocalEnvironment);
        Assert.True(vm.IsLocalReady);
        Assert.False(vm.IsLocalBusy);
        Assert.True(vm.IsLocalWaitingForUser);
        Assert.True(vm.IsLocalSetupActive);
        // 进入本机路线后，空闲态的两个入口整行让位
        Assert.False(vm.IsAiSetupIdle);
        // 显卡、内存、磁盘三行加一句结论，都来自检测快照
        Assert.Contains("RTX 5060", vm.LocalGpuLine);
        Assert.Contains("8.0", vm.LocalGpuLine);
        Assert.Contains("32", vm.LocalMemoryLine);
        Assert.Contains("C:", vm.LocalDiskLine);
        Assert.Contains("流畅", vm.LocalVerdictText);
        Assert.True(vm.LocalVerdictOk);
        Assert.False(vm.LocalVerdictWarn);
        Assert.False(vm.LocalVerdictError);
        // 下载量与占用按固定清单现算
        Assert.Contains("4.7", vm.LocalStatusText);
        Assert.Contains("5.3", vm.LocalStatusText);
        Assert.True(vm.ShowLocalDeployButton);
        Assert.False(vm.ShowLocalRecheckButton);
        Assert.Equal("开始部署", vm.LocalDeployButtonText);
        Assert.True(await vm.DeployLocalCommand.CanExecute.FirstAsync());
    }

    [Fact]
    public async Task Start_MovesDiskSpaceToTheRecheckButton_AndHidesDeploy_WhenTheDiskIsShort()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup, FakeLocalSetup.Absent(freeBytes: 1L << 30));

        Assert.Equal(AiLocalSetupPhase.Ready, vm.LocalSetupPhase);
        Assert.False(vm.CanStartLocalDeploy);
        Assert.False(vm.ShowLocalDeployButton);
        Assert.True(vm.ShowLocalRecheckButton);
        Assert.True(vm.LocalVerdictError);
        Assert.Contains("磁盘空间不足", vm.LocalVerdictText);
        Assert.False(await vm.DeployLocalCommand.CanExecute.FirstAsync());

        // 清理出空间后点「重新检测」：重新读一次可用空间，部署入口出现
        setup.Report = FakeLocalSetup.Absent();
        await vm.RecheckLocalCommand.Execute().FirstAsync();

        Assert.Equal(2, setup.ProbeCalls);
        Assert.True(vm.ShowLocalDeployButton);
        Assert.True(vm.LocalVerdictOk);
        Assert.True(await vm.DeployLocalCommand.CanExecute.FirstAsync());
    }

    [Fact]
    public async Task Probe_RunningExternalOllama_IsReused_AsIs()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup, FakeLocalSetup.External());

        Assert.Equal(AiLocalEnvironment.ExternalRunning, vm.LocalEnvironment);
        Assert.Contains("0.40.8", vm.LocalStatusText);
        // 复用不需要下载运行时，也不用等用户自己启动什么
        Assert.DoesNotContain("多占约", vm.LocalStatusText);
        Assert.False(vm.ShowLocalRecheckButton);
        Assert.True(vm.ShowLocalDeployButton);
        Assert.Equal("开始部署", vm.LocalDeployButtonText);
    }

    [Fact]
    public async Task Probe_InstalledButIdle_OffersRecheck_AndContinuingWithTheBundledRuntime()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup, FakeLocalSetup.InstalledIdle());

        Assert.Equal(AiLocalEnvironment.InstalledIdle, vm.LocalEnvironment);
        Assert.True(vm.IsLocalInstalledIdle);
        Assert.Contains("重新检测", vm.LocalStatusText);
        Assert.Contains("2.2", vm.LocalStatusText);
        Assert.True(vm.ShowLocalRecheckButton);
        Assert.True(vm.ShowLocalDeployButton);
        Assert.Equal("继续下载", vm.LocalDeployButtonText);
    }

    [Fact]
    public async Task Probe_WhenTheBundledRuntimeIsAlreadyDownloaded_SaysOnlyTheModelIsLeft()
    {
        var report = FakeLocalSetup.Absent() with { ManagedRuntimeInstalled = true };
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup, report);

        Assert.Contains("只需下载模型", vm.LocalStatusText);
        Assert.DoesNotContain("4.7", vm.LocalStatusText);
    }

    [Fact]
    public async Task Probe_Failure_LeadsToFailed_WithRetryReprobing()
    {
        var setup = new FakeLocalSetup { ProbeError = new InvalidOperationException("registry exploded") };
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, SettingsFile(), openExternalUrl: _ => { });
        vm.OllamaLocalSetup = setup;
        await vm.LoadAsync();

        await vm.StartLocalSetupCommand.Execute().FirstAsync();

        Assert.Equal(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
        Assert.True(vm.IsLocalFailed);
        Assert.Contains("检测本机环境失败", vm.LocalStatusText);

        setup.ProbeError = null;
        setup.Report = FakeLocalSetup.Absent();
        await vm.RetryLocalCommand.Execute().FirstAsync();

        Assert.Equal(2, setup.ProbeCalls);
        Assert.Equal(AiLocalSetupPhase.Ready, vm.LocalSetupPhase);
    }

    [Fact]
    public async Task Back_LeavesTheLocalRoute_AndReturnsToTheIdleEntryRow()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);

        await vm.BackLocalSetupCommand.Execute().FirstAsync();

        Assert.Equal(AiLocalSetupPhase.None, vm.LocalSetupPhase);
        Assert.False(vm.IsLocalSetupActive);
        Assert.True(vm.IsAiSetupIdle);
        Assert.Equal(string.Empty, vm.LocalStatusText);
    }

    [Fact]
    public async Task EnteringTheLocalRoute_LeavesTheCloudRoute()
    {
        var setup = new FakeLocalSetup();
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, SettingsFile(), openExternalUrl: _ => { });
        vm.OllamaLocalSetup = setup;
        await vm.LoadAsync();
        await vm.StartCloudSetupCommand.Execute().FirstAsync();
        Assert.True(vm.IsWaitingForCloudKey);

        await vm.StartLocalSetupCommand.Execute().FirstAsync();

        Assert.True(vm.IsCloudSetupIdle);
        Assert.False(vm.IsWaitingForCloudKey);
        Assert.Equal(string.Empty, vm.CloudSetupStatusText);
        Assert.False(vm.IsAiSetupIdle);
    }

    [Fact]
    public async Task EnteringTheCloudRoute_LeavesTheLocalRoute()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);

        await vm.StartCloudSetupCommand.Execute().FirstAsync();

        Assert.Equal(AiLocalSetupPhase.None, vm.LocalSetupPhase);
        Assert.False(vm.IsLocalSetupActive);
        Assert.True(vm.IsWaitingForCloudKey);
        Assert.False(vm.IsAiSetupIdle);
    }

    [Fact]
    public async Task Deploy_Succeeds_AppliesThePresetWithTheActualAddress_Saves_AndPersistsTheManagedFlag()
    {
        var setup = new FakeLocalSetup { SizeBytes = 5_700_000_000 };
        var file = SettingsFile();
        setup.Report = FakeLocalSetup.Absent();
        using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, file, openExternalUrl: _ => { }))
        {
            vm.OllamaLocalSetup = setup;
            await vm.LoadAsync();
            await vm.StartLocalSetupCommand.Execute().FirstAsync();

            await DeployAsync(vm);

            Assert.Equal(1, setup.DeployCalls);
            // 套 Ollama 预设，地址是托管服务的实际端口而不是预设默认的 11434
            Assert.Equal("ollama", vm.ActivePresetId);
            Assert.Equal("ollama", vm.SelectedEndpointId);
            Assert.Equal("http://127.0.0.1:11440/v1", vm.BaseUrl);
            Assert.Equal("qwen3.5:4b", vm.Model);
            Assert.True(vm.OllamaManagedRuntime);
            // 运行配置随保存生效，卡片隐藏，本机路线复位
            Assert.Equal("local", _runningConfig.Provider);
            Assert.Equal("http://127.0.0.1:11440/v1", _runningConfig.BaseUrl);
            Assert.Equal("qwen3.5:4b", _runningConfig.Model);
            Assert.True(vm.IsAiConfigured);
            Assert.False(vm.ShowAiSetupCard);
            Assert.Equal(AiLocalSetupPhase.None, vm.LocalSetupPhase);
            Assert.False(vm.IsTesting);
            // 成功的服务留着；占用重新读一遍，卸载行可以出现
            Assert.Equal(0, setup.StopCalls);
            Assert.True(vm.LocalRuntimeInstalled);
            Assert.Contains("5.3", vm.LocalRuntimeSizeText);
            Assert.Contains("连接成功并已保存", vm.StatusMessage);
        }

        // 落盘：地址、模型与托管标志。下次启动据此把运行时拉起来
        var saved = ReadSettings(file);
        Assert.True(saved.GetProperty("ollama_managed_runtime").GetBoolean());
        Assert.Equal("http://127.0.0.1:11440/v1", saved.GetProperty("llm_base_url").GetString());
        Assert.Equal("qwen3.5:4b", saved.GetProperty("llm_model").GetString());

        using var reloaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, file, openExternalUrl: _ => { });
        await reloaded.LoadAsync();
        Assert.True(reloaded.OllamaManagedRuntime);
        Assert.Equal("http://127.0.0.1:11440/v1", reloaded.BaseUrl);
        Assert.Equal("qwen3.5:4b", reloaded.Model);
    }

    [Fact]
    public async Task Deploy_ReusingTheUsersOwnOllama_DoesNotFlagTheRuntimeAsManaged()
    {
        var file = SettingsFile();
        var setup = new FakeLocalSetup
        {
            Result = new LocalDeployResult(new Uri("http://127.0.0.1:11434/v1"), "qwen3.5:4b", Managed: false),
        };
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, file, openExternalUrl: _ => { });
        vm.OllamaLocalSetup = setup;
        await vm.LoadAsync();
        await vm.StartLocalSetupCommand.Execute().FirstAsync();

        await DeployAsync(vm);

        Assert.False(vm.OllamaManagedRuntime);
        Assert.Equal("http://127.0.0.1:11434/v1", vm.BaseUrl);
        Assert.False(ReadSettings(file).GetProperty("ollama_managed_runtime").GetBoolean());
    }

    [Fact]
    public async Task Deploy_ReportsEachStage_WithPercentAndDetail()
    {
        var seen = new List<(string Text, double Percent, string Detail, bool Indeterminate)>();
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);
        // 报告发生在后台线程上；界面调度器已换成同步执行，报完立刻能读到界面状态
        setup.OnDeploy = (progress, _) =>
        {
            foreach (var item in new[]
                     {
                         new LocalDeployProgress(LocalDeployStage.DownloadRuntime, 0.25, "1.5 MB/s · 剩余约 6 分钟"),
                         new LocalDeployProgress(LocalDeployStage.VerifyPackage, null, null),
                         new LocalDeployProgress(LocalDeployStage.ExtractRuntime, 0.5, null),
                         new LocalDeployProgress(LocalDeployStage.StartServer, null, null),
                         new LocalDeployProgress(LocalDeployStage.DownloadModel, 1.0, "verifying sha256 digest"),
                     })
            {
                progress.Report(item);
                seen.Add((vm.LocalProgressText, vm.LocalProgressPercent, vm.LocalProgressDetail, vm.IsLocalProgressIndeterminate));
            }
            return Task.FromResult(FakeLocalSetup.ManagedResult());
        };

        await DeployAsync(vm);

        Assert.Equal(
            new[]
            {
                ("正在下载本地运行时…", 25.0, "1.5 MB/s · 剩余约 6 分钟", false),
                ("正在校验下载的文件…", 0.0, "", true),
                ("正在解压…", 50.0, "", false),
                ("正在启动本地运行时…", 0.0, "", true),
                ("正在下载 AI 模型…", 100.0, "正在校验…", false),
            },
            seen.ToArray());
    }

    [Fact]
    public async Task Deploy_VerifyFailure_RollsBack_AndStopsTheServerStartedHere()
    {
        // 验证那一刻的运行配置：先证明它确实换成了本机的，回滚才有意义
        LLMConfig? runningAtVerify = null;
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .Callback<string, List<ChatMessage>, CancellationToken>((_, _, _) => runningAtVerify = _runningConfig)
            .ThrowsAsync(new HttpRequestException("connection refused"));
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);
        // 加载会按表单重设运行配置：快照要在加载之后、部署之前取
        var previous = _runningConfig;

        await DeployAsync(vm);

        Assert.Equal(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
        Assert.True(vm.IsLocalFailed);
        Assert.Contains("模型没有回应", vm.LocalStatusText);
        // 运行配置回到验证前；表单（连同托管标志）留在本机预设上，重试直接再验
        Assert.NotNull(runningAtVerify);
        Assert.Equal("local", runningAtVerify!.Provider);
        Assert.NotEqual(previous, runningAtVerify);
        Assert.Equal(previous, _runningConfig);
        Assert.True(vm.OllamaManagedRuntime);
        Assert.False(vm.IsAiConfigured);
        Assert.Equal(1, setup.StopCalls);
        Assert.False(vm.IsTesting);
        Assert.True(await vm.RetryLocalCommand.CanExecute.FirstAsync());

        // 重试：重新部署（服务层会跳过已下载的部分）并再验一次
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("你好！");
        await vm.RetryLocalCommand.Execute().FirstAsync();

        Assert.Equal(2, setup.DeployCalls);
        Assert.True(vm.IsAiConfigured);
        Assert.True(vm.OllamaManagedRuntime);
    }

    [Fact]
    public async Task Deploy_VerifyFailure_ReusingTheUsersOwnOllama_DoesNotStopIt()
    {
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));
        var setup = new FakeLocalSetup
        {
            Result = new LocalDeployResult(new Uri("http://127.0.0.1:11434/v1"), "qwen3.5:4b", Managed: false),
        };
        using var vm = await CreateReadyVmAsync(setup);

        await DeployAsync(vm);

        Assert.Equal(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
        Assert.Equal(0, setup.StopCalls);
    }

    // 失败类别用名字而不是枚举：公开测试方法的参数不能是 internal 类型。
    // detailShown：这一类要不要把服务层的补充信息原样带出来
    [Theory]
    [InlineData("Network", "HTTP 503", true, "断点")]
    // 校验未通过（以及纯函数那条用例里的磁盘空间不足）对用户是自足的结论，不带技术细节
    [InlineData("ChecksumMismatch", "SHA256 不符", false, "校验未通过")]
    [InlineData("ServerStart", "没有就绪", true, "安全软件")]
    [InlineData("ModelPull", "pull model manifest: file does not exist", true, "模型下载失败")]
    // 文件写不进去的原因不止空间不足一种：真实原因要带出去，不能一口咬定让用户白清理
    [InlineData("InstallFailed", "being used by another process", true, "没能写入")]
    public async Task Deploy_Failure_GivesACategorySpecificReason_AndRetryRedeploys(
        string failureName, string detail, bool detailShown, string expectedPhrase)
    {
        var failure = Enum.Parse<LocalSetupFailure>(failureName);
        var setup = new FakeLocalSetup { DeployError = new LocalSetupException(failure, "x", detail) };
        using var vm = await CreateReadyVmAsync(setup);

        await DeployAsync(vm);

        Assert.Equal(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
        Assert.Contains(expectedPhrase, vm.LocalStatusText);
        if (detailShown)
            Assert.Contains($"（{detail}）", vm.LocalStatusText);
        else
            Assert.DoesNotContain(detail, vm.LocalStatusText);
        // 部署阶段就失败：运行配置没动过，什么都没启动
        Assert.Equal(0, setup.StopCalls);
        Assert.False(vm.IsTesting);

        setup.DeployError = null;
        await vm.RetryLocalCommand.Execute().FirstAsync();

        Assert.Equal(2, setup.DeployCalls);
        Assert.True(vm.IsAiConfigured);
    }

    [Fact]
    public async Task Deploy_CancelledDuringDownload_ReturnsToReady_AndKeepsTheReport()
    {
        // 先等替身真的开始「下载」再取消：取消若赶在线程池把任务跑起来之前，任务会直接作废、
        // 替身根本不会被调用——那是另一种情形，不能用「替身收到了取消」来断言
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setup = new FakeLocalSetup
        {
            OnDeploy = async (_, token) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    cancelObserved.TrySetResult();
                }
                // 模拟服务层被取消后的返回：什么都没部署成
                return await Task.FromException<LocalDeployResult>(new OperationCanceledException(token));
            },
        };
        using var vm = await CreateReadyVmAsync(setup);

        var deploying = DeployAsync(vm);
        Assert.True(vm.IsLocalDeploying);
        Assert.True(vm.IsLocalBusy);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.CancelLocalSetupCommand.Execute().FirstAsync();
        await deploying.WaitAsync(TimeSpan.FromSeconds(10));
        // 取消确实传到了服务层
        await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 回到检测完成的状态：再点「开始部署」就从断点继续，不用重新检测
        Assert.Equal(AiLocalSetupPhase.Ready, vm.LocalSetupPhase);
        Assert.True(vm.IsLocalReady);
        Assert.True(vm.ShowLocalDeployButton);
        Assert.Contains("4.7", vm.LocalStatusText);
        Assert.Equal(string.Empty, vm.LocalProgressText);
        Assert.True(await WaitForCanExecuteAsync(vm.DeployLocalCommand), "取消收尾后部署入口要恢复可点");
        Assert.False(vm.IsTesting);
    }

    [Fact]
    public async Task Deploy_CancelledDuringVerify_RollsBack_AndStopsTheServer()
    {
        HangChatUntilCancelled();
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);
        var previous = _runningConfig;

        var deploying = DeployAsync(vm);
        // 阶段先翻成「验证中」、随后才置测试互斥位：等后者，它标志着验证请求已经发出
        await WaitUntilAsync(() => vm.IsTesting);
        Assert.Equal(AiLocalSetupPhase.Verifying, vm.LocalSetupPhase);

        await vm.CancelLocalSetupCommand.Execute().FirstAsync();
        await deploying.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AiLocalSetupPhase.Ready, vm.LocalSetupPhase);
        Assert.Equal(previous, _runningConfig);
        // 运行配置回滚；托管标志随表单留着（见验证失败后手动保存的用例）
        Assert.True(vm.OllamaManagedRuntime);
        Assert.Equal(1, setup.StopCalls);
        Assert.False(vm.IsTesting);
        Assert.True(await WaitForCanExecuteAsync(vm.DeployLocalCommand), "取消收尾后部署入口要恢复可点");
    }

    [Fact]
    public async Task Deploy_VerifyTimesOut_ReportsTimeout_AndRollsBack()
    {
        SettingsViewModel.LocalSetupVerifyBudget = TimeSpan.FromMilliseconds(200);
        HangChatUntilCancelled();
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);
        var previous = _runningConfig;

        await DeployAsync(vm);

        Assert.Equal(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
        Assert.Contains("验证超时", vm.LocalStatusText);
        Assert.Equal(previous, _runningConfig);
        Assert.True(vm.OllamaManagedRuntime);
        Assert.False(vm.IsAiConfigured);
        Assert.Equal(1, setup.StopCalls);
        Assert.False(vm.IsTesting);
    }

    [Fact]
    public async Task Deploy_VerifyFailure_SavingManuallyAfterwards_KeepsTheManagedFlagConsistentWithTheAddress()
    {
        // 验证失败后表单留在本机预设上。用户不点重试、直接点底部的「保存」时，存出来的配置必须自洽：
        // 地址在托管端口段，托管标志就得是真的——否则下次启动不会把运行时拉起来，AI 静默失效
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));
        const string settingsName = "manual-save.json";
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup, settingsName: settingsName);

        await DeployAsync(vm);
        Assert.Equal(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
        await vm.SaveCommand.Execute().FirstAsync();

        var saved = ReadSettings(SettingsFile(settingsName));
        Assert.Equal("local", saved.GetProperty("llm_provider").GetString());
        Assert.Equal("http://127.0.0.1:11440/v1", saved.GetProperty("llm_base_url").GetString());
        Assert.True(saved.GetProperty("ollama_managed_runtime").GetBoolean());
    }

    [Fact]
    public async Task Deploy_DoesNotOverrideAConfigurationSavedManuallyDuringTheDownload()
    {
        // 下载很长，用户等不及，自己在下面填好云端配置点了保存：卡片随之隐藏。
        // 下载下完之后不能再去验证保存——那会把他刚保存的配置覆盖成本机的
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setup = new FakeLocalSetup
        {
            OnDeploy = async (_, _) =>
            {
                await released.Task;
                return FakeLocalSetup.ManagedResult();
            },
        };
        using var vm = await CreateReadyVmAsync(setup);
        var deploying = DeployAsync(vm);
        await WaitUntilAsync(() => setup.DeployCalls == 1);

        vm.SelectedProvider = "openai";
        vm.ApiKey = "manually-entered-key";
        vm.Model = "glm-4.7-flash";
        vm.BaseUrl = "https://open.bigmodel.cn/api/paas/v4";
        await vm.SaveCommand.Execute().FirstAsync();
        Assert.True(vm.IsAiConfigured);
        Assert.False(vm.ShowAiSetupCard);
        var cloudConfig = _runningConfig;

        released.TrySetResult();
        await deploying.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(cloudConfig, _runningConfig);
        Assert.True(vm.IsAiConfigured);
        Assert.Equal("glm-4.7-flash", vm.Model);
        Assert.False(vm.OllamaManagedRuntime);
        // 这一轮拉起的服务用不上了，收走
        Assert.Equal(1, setup.StopCalls);
        Assert.Equal(AiLocalSetupPhase.None, vm.LocalSetupPhase);
        Assert.False(vm.IsTesting);
    }

    [Fact]
    public async Task Deploy_AndRemove_AreMutuallyExclusive()
    {
        var setup = new FakeLocalSetup { Installed = true };
        using var vm = await CreateReadyVmAsync(setup);
        await vm.RefreshLocalRuntimeInfoAsync();
        Assert.True(await vm.RemoveLocalRuntimeCommand.CanExecute.FirstAsync());

        var deploying = DeployAsync(vm);
        Assert.False(await vm.DeployLocalCommand.CanExecute.FirstAsync());
        Assert.False(await vm.RemoveLocalRuntimeCommand.CanExecute.FirstAsync());
        await deploying.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(await vm.RemoveLocalRuntimeCommand.CanExecute.FirstAsync());
    }

    // detailShown：这一类要不要把补充信息原样带出来（带出来时放在句尾括号里）
    [Theory]
    [InlineData("Network", "HTTP 503", true, "断点")]
    // 没有补充信息时不留一对空括号
    [InlineData("Network", null, false, "断点")]
    // 校验未通过与磁盘空间不足是自足的结论，不带技术细节
    [InlineData("ChecksumMismatch", "x", false, "已删除")]
    [InlineData("DiskSpace", "x", false, "磁盘空间不足")]
    [InlineData("ServerStart", "没有就绪", true, "安全软件")]
    // 文件写不进去的原因不止空间不足一种，真实原因带出去
    [InlineData("InstallFailed", "being used by another process", true, "没能写入")]
    // 模型服务端的原话要能到界面上
    [InlineData("ModelPull", "file does not exist", true, "模型下载失败")]
    [InlineData("RemoveFailed", "being used by another process", true, "删除失败")]
    public void DescribeLocalDeployFailure_SpeaksToTheCategory_AndPassesTheDetailThrough(
        string failureName, string? detail, bool detailShown, string mustContain)
    {
        var failure = Enum.Parse<LocalSetupFailure>(failureName);
        var text = SettingsViewModel.DescribeLocalDeployFailure(failure, detail);

        Assert.Contains(mustContain, text);
        if (!detailShown)
        {
            if (detail != null)
                Assert.DoesNotContain(detail, text);
            return;
        }

        Assert.Contains($"（{detail}）", text);
        // 英文界面用英文括号：全角括号混在英文句子里很扎眼
        AppLanguage.Apply("en");
        var english = SettingsViewModel.DescribeLocalDeployFailure(failure, detail);
        AppLanguage.Apply("zh");
        Assert.Contains($" ({detail})", english);
        Assert.DoesNotContain("（", english);
    }

    [Theory]
    [InlineData("verifying sha256 digest", "正在校验…")]
    [InlineData("pulling manifest", "正在获取模型信息…")]
    [InlineData("writing manifest", "正在写入…")]
    // 对不上号的技术状态只显示百分比，不把英文原词丢给用户
    [InlineData("pulling 8ab488cfb091", null)]
    [InlineData("success", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void DescribeModelPullStatus_TranslatesOnlyWhatItCanExplain(string? status, string? expected)
        => Assert.Equal(expected, SettingsViewModel.DescribeModelPullStatus(status));

    [Fact]
    public async Task ProxyOption_IsOfferedOnlyWhenASystemProxyIsDetected_AndOffByDefault()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);

        // 没有代理软件的机器：没有这个选项，部署一律直连
        Assert.False(vm.ShowLocalProxyOption);
        Assert.False(vm.LocalPullThroughProxy);

        setup.Report = FakeLocalSetup.AbsentWithProxy();
        await vm.RecheckLocalCommand.Execute().FirstAsync();
        Assert.True(vm.ShowLocalProxyOption);
        Assert.False(vm.LocalPullThroughProxy);
        // 直连太慢的用户可以取消后勾上重来：选项在「检测完成」的状态下就在
        Assert.Equal(AiLocalSetupPhase.Ready, vm.LocalSetupPhase);

        vm.LocalPullThroughProxy = true;
        // 重新检测发现要复用用户自己的 Ollama：选项消失，勾选状态也跟着清掉，不留一个看不见的「走代理」
        setup.Report = FakeLocalSetup.External();
        await vm.RecheckLocalCommand.Execute().FirstAsync();
        Assert.False(vm.ShowLocalProxyOption);
        Assert.False(vm.LocalPullThroughProxy);
    }

    [Fact]
    public async Task Deploy_GoesThroughTheProxy_OnlyWhenTheUserTickedTheOption_AndTheFailureTextFollows()
    {
        // 走不走代理由用户决定，播放器不替他切。失败后的下一步取决于他手上有什么
        var setup = new FakeLocalSetup
        {
            DeployError = new LocalSetupException(LocalSetupFailure.ModelPull, "x", "dial tcp: i/o timeout"),
        };
        using var vm = await CreateReadyVmAsync(setup, FakeLocalSetup.AbsentWithProxy());

        await DeployAsync(vm);

        // 没勾：照常直连，失败后告诉他可以勾选重试
        Assert.False(setup.LastPullThroughProxy);
        Assert.Contains("模型直连下载失败", vm.LocalStatusText);
        Assert.Contains("下载模型时使用系统代理", vm.LocalStatusText);
        Assert.Contains("（dial tcp: i/o timeout）", vm.LocalStatusText);
        // 失败后选项还在，旁边多了「重新检测」
        Assert.True(vm.ShowLocalProxyOption);
        Assert.True(vm.ShowLocalRecheckButton);

        // 勾上之后：上一次失败的原因不能被改写成「走代理也失败」
        vm.LocalPullThroughProxy = true;
        AppLanguage.Apply("en");
        Assert.Contains("You can tick", vm.LocalStatusText);
        Assert.DoesNotContain("failed too", vm.LocalStatusText);
        AppLanguage.Apply("zh");

        await vm.RetryLocalCommand.Execute().FirstAsync();

        Assert.Equal(2, setup.DeployCalls);
        Assert.True(setup.LastPullThroughProxy);
        // 已经在走代理还失败：让他检查代理软件，或者取消勾选改回直连
        Assert.Contains("通过系统代理下载模型也失败了", vm.LocalStatusText);
    }

    [Fact]
    public async Task Deploy_ThroughTheProxy_SaysSoInTheProgressText()
    {
        // 走代理占的是用户的流量，进度文字要让人看得出来
        var seen = new List<string>();
        var setup = new FakeLocalSetup { Report = FakeLocalSetup.AbsentWithProxy() };
        using var vm = await CreateReadyVmAsync(setup);
        vm.LocalPullThroughProxy = true;
        setup.OnDeploy = (progress, _) =>
        {
            progress.Report(new LocalDeployProgress(LocalDeployStage.DownloadModel, 0.5, null));
            seen.Add(vm.LocalProgressText);
            return Task.FromResult(FakeLocalSetup.ManagedResult());
        };

        await DeployAsync(vm);

        Assert.Equal("正在通过系统代理下载 AI 模型…", Assert.Single(seen));
    }

    [Fact]
    public async Task ProxyChoice_SurvivesACancel_ButIsForgottenWhenLeavingTheRoute()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setup = new FakeLocalSetup
        {
            OnDeploy = async (_, token) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    cancelObserved.TrySetResult();
                }
                return await Task.FromException<LocalDeployResult>(new OperationCanceledException(token));
            },
        };
        using var vm = await CreateReadyVmAsync(setup, FakeLocalSetup.AbsentWithProxy());
        vm.LocalPullThroughProxy = true;

        // 取消后回到「检测完成」：勾选还在，重试不用重新勾
        var deploying = DeployAsync(vm);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.CancelLocalSetupCommand.Execute().FirstAsync();
        await deploying.WaitAsync(TimeSpan.FromSeconds(10));
        await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.LocalPullThroughProxy);
        Assert.True(vm.ShowLocalProxyOption);
        Assert.True(await WaitForCanExecuteAsync(vm.DeployLocalCommand));

        // 离开本机路线：下一次进来重新选
        await vm.BackLocalSetupCommand.Execute().FirstAsync();
        Assert.False(vm.LocalPullThroughProxy);
    }

    // 路线用名字而不是枚举：公开测试方法的参数不能是 internal 类型。
    // mustNotContain：下一步不能把用户指到他没有的东西上
    [Theory]
    // 没有代理可用：先解决网络；打开代理软件后要重新检测，选项才会出现
    [InlineData("DirectOnly", "重新检测", "系统代理")]
    // 有代理可用：不替他切，告诉他可以勾选后重试，并说明会占用代理流量
    [InlineData("DirectWithProxyOption", "占用代理流量", "重新检测")]
    // 已经点名走代理还失败：让他检查代理软件，或者取消勾选改回直连
    [InlineData("ThroughProxy", "取消勾选", "可以勾选")]
    // 复用用户自己的 Ollama：它怎么出网不归播放器管，不能让人白去找代理
    [InlineData("ExternalServer", "由它自己决定", "重新检测")]
    public void DescribeModelPullFailure_GivesTheNextStep_ForWhatTheUserHasAvailable(
        string routeName, string mustContain, string mustNotContain)
    {
        var route = Enum.Parse<SettingsViewModel.LocalPullRoute>(routeName);

        var text = SettingsViewModel.DescribeModelPullFailure("dial tcp: i/o timeout", route);

        Assert.Contains(mustContain, text);
        Assert.DoesNotContain(mustNotContain, text);
        Assert.Contains("（dial tcp: i/o timeout）", text);
    }

    [Fact]
    public async Task Remove_RequiresASecondClick_AndReportsWhenDone()
    {
        var setup = new FakeLocalSetup { Installed = true, SizeBytes = 2_400_000_000 };
        using var vm = await CreateReadyVmAsync(setup);
        await vm.RefreshLocalRuntimeInfoAsync();
        Assert.Equal("删除…", vm.LocalRemoveButtonText);

        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();

        Assert.Equal(0, setup.RemoveCalls);
        Assert.True(vm.LocalRemoveArmed);
        Assert.Equal("确认删除（不可恢复）", vm.LocalRemoveButtonText);

        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await WaitUntilAsync(() => setup.RemoveCalls == 1);
        await WaitUntilAsync(() => !vm.IsRemovingLocalRuntime);

        Assert.False(vm.LocalRemoveArmed);
        Assert.Equal("删除…", vm.LocalRemoveButtonText);
        Assert.False(vm.LocalRuntimeInstalled);
        Assert.Contains("已删除本地运行时与模型", vm.StatusMessage);
    }

    [Fact]
    public async Task Remove_ArmingExpires_AndANewClickRearmsInsteadOfDeleting()
    {
        SettingsViewModel.LocalRemoveArmTimeout = TimeSpan.FromMilliseconds(80);
        var setup = new FakeLocalSetup { Installed = true };
        using var vm = await CreateReadyVmAsync(setup);
        await vm.RefreshLocalRuntimeInfoAsync();

        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        Assert.True(vm.LocalRemoveArmed);
        // 定时回调先撤销确认状态，紧接着更新按钮。两者都完成后再模拟下一次点击。
        await WaitUntilAsync(() => !vm.LocalRemoveArmed && vm.LocalRemoveButtonText == "删除…");
        Assert.Equal("删除…", vm.LocalRemoveButtonText);

        // 超时后的点击只算新一轮的武装
        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();

        Assert.True(vm.LocalRemoveArmed);
        Assert.Equal(0, setup.RemoveCalls);
    }

    [Fact]
    public async Task Remove_WhenTheManagedRuntimeIsInUse_ClearsTheModel_AndReturnsToUnconfigured()
    {
        var file = SettingsFile();
        var setup = new FakeLocalSetup { Installed = true };
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, file, openExternalUrl: _ => { });
        vm.OllamaLocalSetup = setup;
        await vm.LoadAsync();
        await vm.StartLocalSetupCommand.Execute().FirstAsync();
        await DeployAsync(vm);
        Assert.True(vm.IsAiConfigured);

        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await WaitUntilAsync(() => setup.RemoveCalls == 1);
        await WaitUntilAsync(() => !vm.IsRemovingLocalRuntime && !vm.IsAiConfigured);

        // 这份配置已经不可用了：清空模型名并保存，向导卡片重新出现
        Assert.Equal(string.Empty, vm.Model);
        Assert.False(vm.OllamaManagedRuntime);
        Assert.True(vm.ShowAiSetupCard);
        var saved = ReadSettings(file);
        Assert.False(saved.GetProperty("ollama_managed_runtime").GetBoolean());
        Assert.Equal(string.Empty, saved.GetProperty("llm_model").GetString());
    }

    [Fact]
    public async Task Remove_KeepsTheActiveCloudConfig_AndOnlyClearsTheFlag()
    {
        var setup = new FakeLocalSetup { Installed = true };
        using var vm = await CreateReadyVmAsync(setup);
        await DeployAsync(vm);
        Assert.True(vm.OllamaManagedRuntime);
        // 之后换用云端服务并保存：托管标志仍留在设置里，卸载时一并清掉
        vm.SelectedProvider = "openai";
        vm.ApiKey = "roundtrip-key";
        vm.Model = "glm-4.7-flash";
        vm.BaseUrl = "https://open.bigmodel.cn/api/paas/v4";
        await vm.SaveCommand.Execute().FirstAsync();

        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await WaitUntilAsync(() => setup.RemoveCalls == 1);
        await WaitUntilAsync(() => !vm.IsRemovingLocalRuntime);

        Assert.Equal("glm-4.7-flash", vm.Model);
        Assert.True(vm.IsAiConfigured);
        Assert.False(vm.OllamaManagedRuntime);
    }

    [Fact]
    public async Task Remove_Failure_IsReported_WithoutThrowing()
    {
        var setup = new FakeLocalSetup
        {
            Installed = true,
            RemoveError = new LocalSetupException(LocalSetupFailure.RemoveFailed, "x", "being used by another process"),
        };
        using var vm = await CreateReadyVmAsync(setup);
        await vm.RefreshLocalRuntimeInfoAsync();

        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await WaitUntilAsync(() => !vm.IsRemovingLocalRuntime);

        Assert.Equal(1, setup.RemoveCalls);
        Assert.Contains("删除失败", vm.StatusMessage);
        Assert.Contains("being used by another process", vm.StatusMessage);
        Assert.True(vm.LocalRuntimeInstalled);
    }

    [Fact]
    public async Task RuntimeInfo_FollowsWhatIsInstalled()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);

        await vm.RefreshLocalRuntimeInfoAsync();
        Assert.False(vm.LocalRuntimeInstalled);
        Assert.Equal(string.Empty, vm.LocalRuntimeSizeText);

        setup.Installed = true;
        setup.SizeBytes = OllamaRuntimePackage.UncompressedBytes + OllamaRuntimePackage.ModelSizeBytes;
        await vm.RefreshLocalRuntimeInfoAsync();

        Assert.True(vm.LocalRuntimeInstalled);
        Assert.Equal("已安装，占用约 5.3 GB", vm.LocalRuntimeSizeText);
    }

    [Fact]
    public async Task Texts_FollowTheLanguageSwitch_WithoutReprobing()
    {
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup);

        AppLanguage.Apply("en");

        Assert.Equal(1, setup.ProbeCalls);
        Assert.Equal(AiLocalSetupPhase.Ready, vm.LocalSetupPhase);
        Assert.Contains("RTX 5060", vm.LocalGpuLine);
        Assert.Contains("GPU:", vm.LocalGpuLine);
        Assert.Contains("RAM:", vm.LocalMemoryLine);
        Assert.Contains("Should run smoothly", vm.LocalVerdictText);
        Assert.Contains("About 4.7 GB to download", vm.LocalStatusText);
        Assert.Equal("Set up", vm.LocalDeployButtonText);
    }

    [Fact]
    public async Task LightweightUiSave_DoesNotPersistUnsavedManagedFlagDraft()
    {
        var file = SettingsFile();
        var setup = new FakeLocalSetup();
        using var vm = await CreateReadyVmAsync(setup, settingsName: Path.GetFileName(file));
        // 先落盘一份初始设置（ollama_managed_runtime = false）
        await vm.SaveCommand.Execute().FirstAsync();
        Assert.False(ReadSettings(file).GetProperty("ollama_managed_runtime").GetBoolean());

        // 本机部署成功但验证失败：表单草稿保留托管标志，但并未保存
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("model failed"));
        await DeployAsync(vm);
        Assert.Equal(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
        Assert.True(vm.OllamaManagedRuntime);

        // 触发轻量 UI 保存（如切主题/关横幅）：等待异步写盘落定后再读盘，避免与 File.Replace 并发抢锁
        vm.AiSetupPromptDismissed = true;
        vm.RequestUiStateSave();
        await vm.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var saved = ReadSettings(file);
        Assert.True(saved.GetProperty("ai_setup_prompt_dismissed").GetBoolean());
        Assert.False(saved.GetProperty("ollama_managed_runtime").GetBoolean());
    }

    [Fact]
    public async Task Save_ClearsManagedFlag_WhenSwitchingToExternalOllama_SoRemoveKeepsExternalModel()
    {
        var file = SettingsFile();
        var setup = new FakeLocalSetup { Installed = true };
        using var vm = await CreateReadyVmAsync(setup, settingsName: Path.GetFileName(file));
        await DeployAsync(vm);
        Assert.True(vm.OllamaManagedRuntime);

        // 改用用户自己的 11434 外部 Ollama 并保存：托管标志应同步归零
        vm.BaseUrl = "http://127.0.0.1:11434/v1";
        vm.Model = "llama3:8b";
        await vm.SaveCommand.Execute().FirstAsync();
        Assert.False(vm.OllamaManagedRuntime);
        Assert.False(ReadSettings(file).GetProperty("ollama_managed_runtime").GetBoolean());

        // 随后删除播放器自带运行时：不得误清空外部 Ollama 的模型名
        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await vm.RemoveLocalRuntimeCommand.Execute().FirstAsync();
        await WaitUntilAsync(() => setup.RemoveCalls == 1);
        await WaitUntilAsync(() => !vm.IsRemovingLocalRuntime);

        Assert.Equal("llama3:8b", vm.Model);
        Assert.True(vm.IsAiConfigured);
    }

    [Fact]
    public async Task CancelThenImmediateRedeploy_OldRunCleanupDoesNotStopNewRunServer()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<LocalDeployResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;
        var setup = new FakeLocalSetup();
        setup.OnDeploy = async (_, _) =>
        {
            var current = Interlocked.Increment(ref call);
            if (current == 1)
            {
                firstEntered.TrySetResult();
                return await releaseFirst.Task;
            }
            secondStarted.TrySetResult();
            return FakeLocalSetup.ManagedResult();
        };
        using var vm = await CreateReadyVmAsync(setup);

        var firstRun = DeployAsync(vm);
        await firstEntered.Task;

        // 取消第一轮后立即开始第二轮部署
        await vm.CancelLocalSetupCommand.Execute().FirstAsync();
        var secondRun = DeployAsync(vm);
        await secondStarted.Task;
        await secondRun;

        // 第一轮此时才从 DeployAsync 返回 Managed=true：它的收尾不能把第二轮已经配好的服务停掉
        releaseFirst.TrySetResult(FakeLocalSetup.ManagedResult());
        await firstRun;

        Assert.Equal(0, setup.StopCalls);
        Assert.True(vm.IsAiConfigured);
    }

    [Fact]
    public async Task Dispose_WhileDeploying_SwallowsLifetimeCancellationWithoutEnteringFailedPhase()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setup = new FakeLocalSetup();
        setup.OnDeploy = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return FakeLocalSetup.ManagedResult();
        };
        var vm = await CreateReadyVmAsync(setup);

        var deployTask = DeployAsync(vm);
        await entered.Task;
        vm.Dispose();
        await deployTask;

        Assert.NotEqual(AiLocalSetupPhase.Failed, vm.LocalSetupPhase);
    }
}
