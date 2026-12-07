using System;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using Serilog;

namespace AIRadio.Desktop.ViewModels;

/// <summary>「免费开启」向导本机路线的阶段。</summary>
public enum AiLocalSetupPhase
{
    /// <summary>没进入本机路线。</summary>
    None,
    /// <summary>正在检测本机环境。</summary>
    Probing,
    /// <summary>检测完成，等用户决定：开始部署、重新检测或返回。</summary>
    Ready,
    /// <summary>正在部署：下载、校验、解压、启动、拉模型。</summary>
    Deploying,
    /// <summary>部署完成，正在验证并保存。</summary>
    Verifying,
    /// <summary>上一次检测、部署或验证失败。</summary>
    Failed,
}

/// <summary>本机 Ollama 的现状。决定检测完成后显示哪一种说明与按钮。</summary>
public enum AiLocalEnvironment
{
    /// <summary>用户自己的 Ollama 正在运行，直接复用。</summary>
    ExternalRunning,
    /// <summary>装过 Ollama 但没开：可以自己启动后重新检测，或继续用播放器自带的运行时。</summary>
    InstalledIdle,
    /// <summary>本机没有 Ollama。</summary>
    Absent,
}

/// <summary>同步回调的进度报告器：服务层在后台线程上报告，这里不换线程，由调用方决定怎么上界面线程。</summary>
internal sealed class ActionProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>
/// 「免费开启 AI DJ」向导的本机路线：检测 → 下载并启动本地运行时、拉模型 → 验证并保存。
/// 与云端路线互斥，进入一条即退出另一条；验证保存与手动「测试连接」是同一条链路。
/// 下载、解压、子进程都在 IOllamaLocalSetup 里，这里只管状态机、进度与文案。
/// </summary>
public partial class SettingsViewModel
{
    internal const string LocalPresetId = "ollama";
    internal const string LocalEndpointId = "ollama";

    // 验证预算：首次请求要把模型加载进显存或内存，机械盘、纯 CPU 的机器上要几十秒。
    // internal 非只读：单测缩短它们来覆盖超时分支
    internal static TimeSpan LocalSetupVerifyBudget = TimeSpan.FromMinutes(3);
    // 卸载二次确认的有效期
    internal static TimeSpan LocalRemoveArmTimeout = TimeSpan.FromSeconds(5);

    private IOllamaLocalSetup? _ollamaLocalSetup;
    private CancellationTokenSource? _localSetupCts;
    // 部署代次：取消后迟到的进度与结果不得再改写界面
    private int _localSetupRunId;
    // 仅在真正启动新一轮部署时自增：用于区分「单纯被取消」与「取消后已启动新一轮」，防止旧轮收尾杀掉新轮服务
    private int _localDeploySessionId;
    private LocalEnvironmentReport? _localReport;
    // 上一次失败发生在哪一步，决定「重试」是重新检测还是重新部署
    private AiLocalSetupPhase _localFailedPhase;
    private Func<string>? _localStatusFactory;
    private Func<string>? _localProgressTextFactory;
    private int _localRemoveArmed;
    private int _localRemoveArmVersion;
    // 已安装运行时的占用字节数；文案随语言现算
    private long? _localRuntimeBytes;

    /// <summary>本地部署服务；为空时向导不提供本机路线（宿主没接线）。</summary>
    internal IOllamaLocalSetup? OllamaLocalSetup
    {
        get => _ollamaLocalSetup;
        set
        {
            _ollamaLocalSetup = value;
            LocalSetupAvailable = value != null;
            if (value != null)
                _ = RefreshLocalRuntimeInfoAsync();
        }
    }

    [Reactive] public partial bool LocalSetupAvailable { get; private set; }
    [Reactive] public partial AiLocalSetupPhase LocalSetupPhase { get; private set; }
    [Reactive] public partial AiLocalEnvironment LocalEnvironment { get; private set; }
    [Reactive] public partial bool IsLocalSetupActive { get; private set; }
    [Reactive] public partial bool IsLocalProbing { get; private set; }
    [Reactive] public partial bool IsLocalReady { get; private set; }
    [Reactive] public partial bool IsLocalDeploying { get; private set; }
    [Reactive] public partial bool IsLocalFailed { get; private set; }
    [Reactive] public partial bool IsLocalBusy { get; private set; }
    [Reactive] public partial bool IsLocalWaitingForUser { get; private set; }
    [Reactive] public partial bool IsLocalInstalledIdle { get; private set; }
    [Reactive] public partial bool CanStartLocalDeploy { get; private set; }
    [Reactive] public partial bool ShowLocalDeployButton { get; private set; }
    [Reactive] public partial bool ShowLocalRecheckButton { get; private set; }
    [Reactive] public partial bool ShowLocalProxyOption { get; private set; }
    /// <summary>用户勾没勾「下载模型时使用系统代理」。默认不勾：走不走代理由用户决定，播放器不替他切。</summary>
    [Reactive] public partial bool LocalPullThroughProxy { get; set; }
    [Reactive] public partial string LocalDeployButtonText { get; private set; } = string.Empty;
    [Reactive] public partial string LocalStatusText { get; private set; } = string.Empty;

    [Reactive] public partial string LocalGpuLine { get; private set; } = string.Empty;
    [Reactive] public partial string LocalMemoryLine { get; private set; } = string.Empty;
    [Reactive] public partial string LocalDiskLine { get; private set; } = string.Empty;
    [Reactive] public partial string LocalVerdictText { get; private set; } = string.Empty;
    [Reactive] public partial bool LocalVerdictOk { get; private set; }
    [Reactive] public partial bool LocalVerdictWarn { get; private set; }
    [Reactive] public partial bool LocalVerdictError { get; private set; }

    [Reactive] public partial string LocalProgressText { get; private set; } = string.Empty;
    [Reactive] public partial string LocalProgressDetail { get; private set; } = string.Empty;
    // 0 到 100，直接喂给进度条
    [Reactive] public partial double LocalProgressPercent { get; private set; }
    [Reactive] public partial bool IsLocalProgressIndeterminate { get; private set; }

    [Reactive] public partial bool LocalRuntimeInstalled { get; private set; }
    [Reactive] public partial bool IsRemovingLocalRuntime { get; private set; }
    [Reactive] public partial string LocalRuntimeSizeText { get; private set; } = string.Empty;
    [Reactive] public partial bool LocalRemoveArmed { get; private set; }
    [Reactive] public partial string LocalRemoveButtonText { get; private set; } = string.Empty;

    public ReactiveCommand<Unit, Unit> StartLocalSetupCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> RecheckLocalCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> DeployLocalCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> RetryLocalCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> CancelLocalSetupCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> BackLocalSetupCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> RemoveLocalRuntimeCommand { get; private set; } = null!;

    private void InitializeAiLocalSetup()
    {
        StartLocalSetupCommand = ReactiveCommand.CreateFromTask(RunLocalProbeAsync);
        RecheckLocalCommand = ReactiveCommand.CreateFromTask(RunLocalProbeAsync);
        // 验证与「测试连接」共用 IsTesting 互斥
        DeployLocalCommand = ReactiveCommand.CreateFromTask(
            DeployLocalAsync,
            this.WhenAnyValue(x => x.IsLocalReady, x => x.CanStartLocalDeploy, x => x.IsTesting, x => x.IsLocalDeploying)
                .Select(state => state.Item1 && state.Item2 && !state.Item3 && !state.Item4));
        RetryLocalCommand = ReactiveCommand.CreateFromTask(
            RetryLocalAsync,
            this.WhenAnyValue(x => x.IsLocalFailed, x => x.IsTesting, x => x.IsLocalDeploying)
                .Select(state => state.Item1 && !state.Item2 && !state.Item3));
        CancelLocalSetupCommand = ReactiveCommand.Create(CancelLocalSetup);
        BackLocalSetupCommand = ReactiveCommand.Create(ExitLocalSetup);
        // 命令体保持同步：CreateFromTask 执行期间的再次 Execute 会被忽略，确认点击将失效
        RemoveLocalRuntimeCommand = ReactiveCommand.Create(
            RemoveLocalRuntime,
            this.WhenAnyValue(x => x.IsLocalDeploying, x => x.IsRemovingLocalRuntime)
                .Select(state => !state.Item1 && !state.Item2));
        RefreshAiLocalSetupTexts();
    }

    /// <summary>进入或重新检测本机路线。退出正在进行的云端领取流程。</summary>
    private async Task RunLocalProbeAsync()
    {
        var setup = OllamaLocalSetup;
        if (setup == null || IsLocalDeploying)
            return;

        ResetCloudSetupForOtherRoute();
        DisarmLocalRemove();

        var runId = Interlocked.Increment(ref _localSetupRunId);
        var sessionId = Interlocked.Increment(ref _localDeploySessionId);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _localSetupCts = cts;
        SetLocalPhase(AiLocalSetupPhase.Probing);
        SetLocalStatus(() => AppLanguage.T("正在检测本机环境…", "Checking this PC…"));
        try
        {
            // 探测要探端口、读注册表与磁盘可用空间：放后台线程
            var report = await Task.Run(() => setup.ProbeAsync(cts.Token), cts.Token);
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;
            _localReport = report;
            ApplyLocalReport(report);
            SetLocalPhase(AiLocalSetupPhase.Ready);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;
            Log.Warning(ex, "Local AI setup could not probe this PC");
            FailLocalSetup(
                AiLocalSetupPhase.Probing,
                () => AppLanguage.T("检测本机环境失败，请重试。", "Couldn't check this PC — try again."));
        }
        finally
        {
            if (ReferenceEquals(_localSetupCts, cts))
                _localSetupCts = null;
        }
    }

    private async Task DeployLocalAsync()
    {
        var setup = OllamaLocalSetup;
        var report = _localReport;
        if (setup == null || report == null || IsTesting || IsLocalDeploying)
            return;

        var runId = Interlocked.Increment(ref _localSetupRunId);
        var sessionId = Interlocked.Increment(ref _localDeploySessionId);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _localSetupCts = cts;
        DisarmLocalRemove();
        LocalProgressPercent = 0;
        LocalProgressDetail = string.Empty;
        SetLocalProgress(() => AppLanguage.T("正在准备…", "Getting ready…"), null);
        SetLocalPhase(AiLocalSetupPhase.Deploying);

        // 回滚快照取服务的真实运行配置而不是表单（口径同云端路线）
        var previousConfig = _llmService.CurrentConfig;
        LocalDeployResult? result = null;
        // 只有本轮真的动过运行配置（验证那一步）才需要在收尾时还原
        var touchedRuntimeConfig = false;
        var saved = false;
        try
        {
            var progress = new ActionProgress<LocalDeployProgress>(p => OnLocalDeployProgress(runId, p));
            result = await Task.Run(() => setup.DeployAsync(progress, LocalPullThroughProxy, cts.Token), cts.Token);
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;

            // 下载可能很长：期间用户已经用别的方式配好了（卡片随之隐藏），这一轮就不能再去
            // 验证保存——那会把他刚保存的配置覆盖成本机的。拉起的服务由收尾统一收走
            if (IsAiConfigured)
            {
                ClearLocalSetup();
                return;
            }

            SetLocalProgress(() => AppLanguage.T("已就位，正在验证…", "In place — verifying…"), null);
            SetLocalPhase(AiLocalSetupPhase.Verifying);

            // 同步段（零 await）：套预设 → 写实际地址与模型 → 置托管标志。
            // 地址必须是托管服务的实际端口：预设默认值指向 11434，那里可能是用户自己的 Ollama
            ApplyLlmPreset(LocalPresetId);
            if (!string.Equals(SelectedEndpointId, LocalEndpointId, StringComparison.OrdinalIgnoreCase))
                SelectedEndpointId = LocalEndpointId;
            BaseUrl = result.LlmBaseUrl.AbsoluteUri;
            Model = result.Model;
            OllamaManagedRuntime = result.Managed;

            // 首次请求要把模型加载进显存或内存，预算比云端路线长
            cts.CancelAfter(LocalSetupVerifyBudget);
            touchedRuntimeConfig = true;
            saved = await TestConnectionAndSaveAsync(cts.Token);
            if (saved)
            {
                // 配置已生效：IsAiConfigured 随保存翻转为真，卡片整体隐藏；
                // 成功反馈由页底状态条的「连接成功并已保存」承担
                ClearLocalSetup();
                await RefreshLocalRuntimeInfoAsync();
                return;
            }
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;

            // 详情在页底状态条；这里给的是本机路线语境下的说法
            var failure = _lastConnectionTestFailure;
            if (failure != null)
            {
                FailLocalSetup(AiLocalSetupPhase.Verifying, () =>
                {
                    var localized = ApiFailureLocalization.ForCurrentLanguage(failure);
                    return AppLanguage.T(
                        $"运行时已就位，但模型没有回应：{localized.Title}。可以重试；反复失败的话建议改用云端免费方案。",
                        $"The runtime is in place, but the model did not respond: {localized.Title}. You can retry; if it keeps failing, the free cloud option is recommended.");
                });
            }
            else
            {
                FailLocalSetup(AiLocalSetupPhase.Verifying, () => AppLanguage.T(
                    "模型没有回应，未能开启。可以重试；反复失败的话建议改用云端免费方案。",
                    "The model did not respond, so it couldn't be enabled. You can retry; if it keeps failing, the free cloud option is recommended."));
            }
        }
        catch (LocalSetupException ex)
        {
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;
            // 失败那一刻的出路定下就不再变：用户随后勾上代理，只是为重试做准备，不改写上一次的失败原因
            var route = CurrentPullRoute();
            FailLocalSetup(AiLocalSetupPhase.Deploying, () => DescribeLocalDeployFailure(ex.Failure, ex.Detail, route));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
        {
            // 用户取消（代次已作废）时界面已由 CancelLocalSetup 复位；只有验证预算到期才提示超时
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;
            FailLocalSetup(AiLocalSetupPhase.Verifying, () => AppLanguage.T(
                "验证超时：模型没能在限定时间内回应。可以重试；仍然超时的话建议改用云端免费方案。",
                "Verification timed out: the model didn't respond in time. You can retry; if it times out again, the free cloud option is recommended."));
        }
        catch (Exception ex)
        {
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;
            // 理论上到不了：服务层的失败都归成带类别的那一种，验证方法内部也兜住了普通异常。
            // 留一道底线防向导卡在「部署中」
            Log.Warning(ex, "Local AI setup failed unexpectedly");
            FailLocalSetup(AiLocalSetupPhase.Deploying, () => AppLanguage.T(
                $"部署没能完成，请重试。{Suffix(ex.Message)}",
                $"Setup didn't finish — try again.{Suffix(ex.Message)}"));
        }
        finally
        {
            // 用户取消也会走到这里：回滚不按代次过滤
            if (!saved)
            {
                // 下载途中就被取消的话运行配置什么都没动，不需要还原；此时若用户已用别的方式
                // 配好，贸然还原成开始时的快照反而会冲掉他的配置
                if (touchedRuntimeConfig)
                    _llmService.Configure(previousConfig);
                // 托管标志不回滚，随表单留着：它说明的是表单里这个地址上的运行时归谁管。
                // 失败后用户若直接点「保存」，存出来的配置仍然自洽（下次启动会把运行时拉起来），
                // 而不是「地址在托管端口段、标志却是外部运行时」——那样 AI 会静默失效
                // 这一轮拉起的服务不留着占显存和端口；复用用户自己的 Ollama 时不动它。
                // 若取消后用户已立刻开始新一轮部署，不能在此把新轮服务杀掉
                if (result is { Managed: true } && sessionId == Volatile.Read(ref _localDeploySessionId))
                    await StopManagedServerQuietlyAsync(setup);
            }
            if (ReferenceEquals(_localSetupCts, cts))
                _localSetupCts = null;
        }
    }

    private async Task RetryLocalAsync()
    {
        // 检测阶段失败（或还没有检测结果）就重新检测；部署、验证阶段失败直接重新部署
        if (_localReport == null || _localFailedPhase == AiLocalSetupPhase.Probing)
            await RunLocalProbeAsync();
        else
            await DeployLocalAsync();
    }

    /// <summary>部署途中点「取消」：有检测结果就回到检测完成的状态，否则回到空闲态。已下载的部分保留。</summary>
    private void CancelLocalSetup()
    {
        Interlocked.Increment(ref _localSetupRunId);
        try { _localSetupCts?.Cancel(); } catch (ObjectDisposedException) { }
        DisarmLocalRemove();
        if (_localReport != null && LocalSetupPhase != AiLocalSetupPhase.Probing)
            RestoreLocalReady();
        else
            ClearLocalSetup();
    }

    /// <summary>「返回」：离开本机路线，回到两种方式并列的空闲态。</summary>
    private void ExitLocalSetup()
    {
        Interlocked.Increment(ref _localSetupRunId);
        try { _localSetupCts?.Cancel(); } catch (ObjectDisposedException) { }
        DisarmLocalRemove();
        ClearLocalSetup();
    }

    /// <summary>云端路线开始时调用：离开本机路线。</summary>
    private void ResetLocalSetupForOtherRoute()
    {
        Interlocked.Increment(ref _localSetupRunId);
        try { _localSetupCts?.Cancel(); } catch (ObjectDisposedException) { }
        DisarmLocalRemove();
        ClearLocalSetup();
    }

    private async Task StopManagedServerQuietlyAsync(IOllamaLocalSetup setup)
    {
        try
        {
            await setup.StopManagedServerAsync();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not stop the managed Ollama server after a failed setup");
        }
    }

    private void OnLocalDeployProgress(int runId, LocalDeployProgress progress)
    {
        if (runId != Volatile.Read(ref _localSetupRunId))
            return;
        // 服务层在后台线程上报告；属性变更切回界面线程（同歌词页取词结果回传）
        RxApp.MainThreadScheduler.Schedule(() =>
        {
            if (runId != Volatile.Read(ref _localSetupRunId))
                return;
            ApplyLocalDeployProgress(progress);
        });
    }

    private void ApplyLocalDeployProgress(LocalDeployProgress progress)
    {
        switch (progress.Stage)
        {
            case LocalDeployStage.DownloadRuntime:
                SetLocalProgress(() => AppLanguage.T("正在下载本地运行时…", "Downloading the local runtime…"), progress.Detail);
                break;
            case LocalDeployStage.VerifyPackage:
                SetLocalProgress(() => AppLanguage.T("正在校验下载的文件…", "Verifying the download…"), null);
                break;
            case LocalDeployStage.ExtractRuntime:
                SetLocalProgress(() => AppLanguage.T("正在解压…", "Extracting…"), null);
                break;
            case LocalDeployStage.StartServer:
                SetLocalProgress(() => AppLanguage.T("正在启动本地运行时…", "Starting the local runtime…"), null);
                break;
            case LocalDeployStage.DownloadModel:
                // 走代理要让人看得见：这是用户点了名才占用他的代理流量的
                SetLocalProgress(
                    () => LocalPullThroughProxy
                        ? AppLanguage.T("正在通过系统代理下载 AI 模型…", "Downloading the AI model through the system proxy…")
                        : AppLanguage.T("正在下载 AI 模型…", "Downloading the AI model…"),
                    DescribeModelPullStatus(progress.Detail));
                break;
            default:
                return;
        }
        var percent = progress.Percent;
        IsLocalProgressIndeterminate = percent is null;
        LocalProgressPercent = percent is { } value ? Math.Clamp(value, 0, 1) * 100 : 0;
    }

    // 模型拉取的服务端状态是英文技术词，只把几种能对上号的翻译出来，其余只显示百分比
    internal static string? DescribeModelPullStatus(string? status)
    {
        if (string.IsNullOrEmpty(status))
            return null;
        // 「writing manifest」同时带 writing 与 manifest：先认 writing
        if (status.Contains("writing", StringComparison.OrdinalIgnoreCase))
            return AppLanguage.T("正在写入…", "Writing…");
        if (status.Contains("verifying", StringComparison.OrdinalIgnoreCase))
            return AppLanguage.T("正在校验…", "Verifying…");
        if (status.Contains("manifest", StringComparison.OrdinalIgnoreCase))
            return AppLanguage.T("正在获取模型信息…", "Fetching model details…");
        return null;
    }

    private void SetLocalProgress(Func<string> textFactory, string? detail)
    {
        _localProgressTextFactory = textFactory;
        LocalProgressText = textFactory();
        LocalProgressDetail = detail ?? string.Empty;
    }

    private void SetLocalPhase(AiLocalSetupPhase phase)
    {
        LocalSetupPhase = phase;
        IsLocalSetupActive = phase != AiLocalSetupPhase.None;
        IsLocalProbing = phase == AiLocalSetupPhase.Probing;
        IsLocalReady = phase == AiLocalSetupPhase.Ready;
        IsLocalDeploying = phase is AiLocalSetupPhase.Deploying or AiLocalSetupPhase.Verifying;
        IsLocalFailed = phase == AiLocalSetupPhase.Failed;
        IsLocalBusy = IsLocalProbing || IsLocalDeploying;
        IsLocalWaitingForUser = IsLocalReady || IsLocalFailed;
        RefreshAiSetupIdleState();
        RefreshAiLocalSetupTexts();
    }

    private void ApplyLocalReport(LocalEnvironmentReport report)
    {
        // 选项没了（系统里没了代理，或者这次要复用用户自己的 Ollama）：勾选状态跟着清掉，不留一个看不见的「走代理」
        if (!report.SystemProxyAvailable)
            LocalPullThroughProxy = false;
        ApplyLocalHardwareLines(report);
        SetLocalStatus(() => DescribeLocalEnvironment(report));
    }

    // 硬件摘要只留检测快照，文案随语言现算；失败态不调这里——那时状态文字是失败原因
    private void ApplyLocalHardwareLines(LocalEnvironmentReport report)
    {
        var verdict = LocalRuntimeExpectation.Describe(report.Hardware, report.RequiredFreeBytes);
        LocalEnvironment = report.ExternalServer != null
            ? AiLocalEnvironment.ExternalRunning
            : report.InstalledButNotRunning
                ? AiLocalEnvironment.InstalledIdle
                : AiLocalEnvironment.Absent;
        IsLocalInstalledIdle = LocalEnvironment == AiLocalEnvironment.InstalledIdle;
        LocalGpuLine = verdict.GpuLine;
        LocalMemoryLine = verdict.MemoryLine;
        LocalDiskLine = verdict.DiskLine;
        LocalVerdictText = verdict.Text;
        LocalVerdictOk = verdict.Tone == VerdictTone.Ok;
        LocalVerdictWarn = verdict.Tone == VerdictTone.Warning;
        LocalVerdictError = verdict.Tone == VerdictTone.Error;
        CanStartLocalDeploy = verdict.EnoughDiskSpace;
    }

    private void RestoreLocalReady()
    {
        if (_localReport is { } report)
            ApplyLocalReport(report);
        SetLocalProgress(() => string.Empty, null);
        SetLocalPhase(AiLocalSetupPhase.Ready);
    }

    private void ClearLocalSetup()
    {
        _localReport = null;
        _localFailedPhase = AiLocalSetupPhase.None;
        LocalPullThroughProxy = false;
        SetLocalStatus(null);
        SetLocalProgress(() => string.Empty, null);
        SetLocalPhase(AiLocalSetupPhase.None);
    }

    private void FailLocalSetup(AiLocalSetupPhase failedPhase, Func<string> statusFactory)
    {
        _localFailedPhase = failedPhase;
        SetLocalProgress(() => string.Empty, null);
        SetLocalStatus(statusFactory);
        SetLocalPhase(AiLocalSetupPhase.Failed);
    }

    private void SetLocalStatus(Func<string>? factory)
    {
        _localStatusFactory = factory;
        LocalStatusText = factory?.Invoke() ?? string.Empty;
    }

    // 常驻文案随语言切换重算（由 _onLanguageChanged 调用）
    private void RefreshAiLocalSetupTexts()
    {
        if (_localStatusFactory != null)
            LocalStatusText = _localStatusFactory();
        if (_localProgressTextFactory != null)
            LocalProgressText = _localProgressTextFactory();
        // 硬件摘要的文案也是现算的：有检测快照就跟着语言重算
        if (_localReport is { } report)
            ApplyLocalHardwareLines(report);
        LocalDeployButtonText = LocalEnvironment == AiLocalEnvironment.InstalledIdle
            ? AppLanguage.T("继续下载", "Download anyway")
            : AppLanguage.T("开始部署", "Set up");
        ShowLocalDeployButton = IsLocalReady && CanStartLocalDeploy;
        // 「重新检测」：装了没开的情形下等用户自己启动；磁盘不足时清理完要重新读一次可用空间；
        // 部署阶段失败后环境可能变了（典型的是用户照提示打开了代理软件），重新检测才会出现对应的新选项
        var failedWhileDeploying = IsLocalFailed && _localFailedPhase == AiLocalSetupPhase.Deploying;
        ShowLocalRecheckButton = IsLocalReady && (IsLocalInstalledIdle || !CanStartLocalDeploy) || failedWhileDeploying;
        // 走不走代理由用户选：检测到系统代理时才给这个选项。失败后也留着，勾上再点重试即可
        ShowLocalProxyOption = _localReport is { SystemProxyAvailable: true } && (IsLocalReady || failedWhileDeploying);
        RefreshLocalRuntimeTexts();
    }

    private void RefreshLocalRuntimeTexts()
    {
        LocalRemoveArmed = Volatile.Read(ref _localRemoveArmed) != 0;
        LocalRemoveButtonText = LocalRemoveArmed
            ? AppLanguage.T("确认删除（不可恢复）", "Confirm delete (can't be undone)")
            : AppLanguage.T("删除…", "Delete…");
        LocalRuntimeSizeText = !LocalRuntimeInstalled
            ? string.Empty
            : _localRuntimeBytes is { } bytes
                ? DescribeLocalRuntimeSize(bytes)
                : AppLanguage.T("已安装，正在计算占用…", "Installed — calculating size…");
    }

    internal static string DescribeLocalRuntimeSize(long bytes)
        => AppLanguage.T(
            $"已安装，占用约 {LocalRuntimeExpectation.Gb(bytes)} GB",
            $"Installed — about {LocalRuntimeExpectation.Gb(bytes)} GB on disk");

    /// <summary>检测完成后的一句说明：本机现状加下载量与占用。容量口径与 Windows 资源管理器一致。</summary>
    internal static string DescribeLocalEnvironment(LocalEnvironmentReport report)
    {
        var needsRuntime = report.ExternalServer is null && !report.ManagedRuntimeInstalled;
        var modelGb = LocalRuntimeExpectation.Gb(OllamaRuntimePackage.ModelSizeBytes);
        var runtimeGb = LocalRuntimeExpectation.Gb(OllamaRuntimePackage.UncompressedBytes);
        var downloadGb = LocalRuntimeExpectation.Gb(
            (needsRuntime ? OllamaRuntimePackage.SizeBytes : 0) + OllamaRuntimePackage.ModelSizeBytes);
        var installedGb = LocalRuntimeExpectation.Gb(
            (report.ExternalServer is null ? OllamaRuntimePackage.UncompressedBytes : 0) + OllamaRuntimePackage.ModelSizeBytes);

        if (report.ExternalServer is { } external)
        {
            return AppLanguage.T(
                $"检测到本机正在运行 Ollama（版本 {external.Version}），直接使用它。模型约 {modelGb} GB，会下载到该 Ollama 的模型目录，已有则跳过。",
                $"Ollama is already running on this PC (version {external.Version}) and will be used as is. The model is about {modelGb} GB and goes into that Ollama's model folder (skipped if it's already there).");
        }

        if (report.InstalledButNotRunning)
        {
            return needsRuntime
                ? AppLanguage.T(
                    $"检测到本机已安装 Ollama 但没有运行。可以自己启动它后点「重新检测」，或继续下载播放器自带的独立运行时（多占约 {runtimeGb} GB）。",
                    $"Ollama is installed on this PC but not running. Start it yourself and click “Check again”, or continue with the player's own copy (about {runtimeGb} GB extra).")
                : AppLanguage.T(
                    "检测到本机已安装 Ollama 但没有运行。可以自己启动它后点「重新检测」，或继续使用播放器自带的独立运行时（已下载）。",
                    "Ollama is installed on this PC but not running. Start it yourself and click “Check again”, or continue with the player's own copy (already downloaded).");
        }

        return needsRuntime
            ? AppLanguage.T(
                $"需要下载约 {downloadGb} GB，安装后占用约 {installedGb} GB。",
                $"About {downloadGb} GB to download; about {installedGb} GB once installed.")
            : AppLanguage.T(
                $"运行时已下载，只需下载模型（约 {modelGb} GB），安装后共占用约 {installedGb} GB。",
                $"The runtime is already downloaded; only the model (about {modelGb} GB) is left. About {installedGb} GB once installed.");
    }

    /// <summary>模型下载失败时，用户手上有什么可用的出路。决定失败后给他哪一句下一步。</summary>
    internal enum LocalPullRoute
    {
        /// <summary>复用用户自己的 Ollama：它怎么出网由它自己决定。</summary>
        ExternalServer,
        /// <summary>托管运行时直连，系统里没有可用的代理。</summary>
        DirectOnly,
        /// <summary>托管运行时直连，系统里有代理：用户可以勾选后重试。</summary>
        DirectWithProxyOption,
        /// <summary>用户点名走系统代理，仍然失败。</summary>
        ThroughProxy,
    }

    /// <summary>
    /// 部署失败的原因，按类别给针对性的说法。detail 是服务层的补充信息（如模型服务端的原话）。
    /// 模型下载失败的说法还取决于用户有没有代理可用，见 modelPullRoute。
    /// </summary>
    internal static string DescribeLocalDeployFailure(
        LocalSetupFailure failure, string? detail, LocalPullRoute modelPullRoute = LocalPullRoute.DirectOnly)
    {
        var suffix = Suffix(detail);
        switch (failure)
        {
            case LocalSetupFailure.DiskSpace:
                return AppLanguage.T(
                    "磁盘空间不足，暂时无法部署。请清理出足够空间后重试。",
                    "Not enough disk space to set this up. Free some space and try again.");
            case LocalSetupFailure.Network:
                return AppLanguage.T(
                    $"下载失败，已下载的部分保留，重试会从断点继续。请检查网络；国内网络需要代理。{suffix}",
                    $"The download failed. What's already downloaded is kept, and retrying resumes from there. Check your network; a proxy is needed in mainland China.{suffix}");
            case LocalSetupFailure.ChecksumMismatch:
                return AppLanguage.T(
                    "下载的文件校验未通过，已删除。请重试；反复出现请检查网络或磁盘。",
                    "The downloaded file failed verification and was deleted. Try again; if it keeps happening, check your network or disk.");
            case LocalSetupFailure.ServerStart:
                return AppLanguage.T(
                    $"本地运行时没能启动。如果装有安全软件（如 360、电脑管家），请查看它的拦截记录并放行，然后重试。{suffix}",
                    $"The local runtime couldn't start. If security software (such as 360 or PC Manager) is installed, check its block log, allow the program and try again.{suffix}");
            case LocalSetupFailure.InstallFailed:
                // 原因不止一种（空间被占掉、新文件被安全软件占着），所以把补充信息带出去，不一口咬定空间不足
                return AppLanguage.T(
                    $"运行时文件没能写入：可能是磁盘空间不足，或新文件正被其它程序占用。请稍后重试。{suffix}",
                    $"The runtime files couldn't be written: the disk may be full, or another program may be using the new files. Try again in a moment.{suffix}");
            case LocalSetupFailure.ModelPull:
                return DescribeModelPullFailure(detail, modelPullRoute);
            case LocalSetupFailure.RemoveFailed:
                return AppLanguage.T(
                    $"删除失败，请先关闭正在使用它的程序后重试。{suffix}",
                    $"Couldn't delete it. Close anything that might be using it and try again.{suffix}");
            default:
                return AppLanguage.T(
                    $"部署没能完成，请重试。{suffix}",
                    $"Setup didn't finish — try again.{suffix}");
        }
    }

    // 走不走代理由用户决定，播放器不替他切：失败后的下一步取决于他有没有代理可用、这次是不是已经在走代理
    internal static string DescribeModelPullFailure(string? detail, LocalPullRoute route)
    {
        var suffix = Suffix(detail);
        switch (route)
        {
            case LocalPullRoute.ExternalServer:
                return AppLanguage.T(
                    $"模型下载失败。这是你自己安装的 Ollama 在下载，它怎么联网由它自己决定；请检查它的网络后重试。{suffix}",
                    $"The model download failed. Your own Ollama is doing the downloading and decides how to reach the network; check its connection and try again.{suffix}");
            case LocalPullRoute.ThroughProxy:
                return AppLanguage.T(
                    $"通过系统代理下载模型也失败了。请检查代理软件是否可用，或者取消勾选「下载模型时使用系统代理」改回直连再重试。{suffix}",
                    $"Downloading the model through the system proxy failed too. Check that your proxy app is working, or untick “Use the system proxy to download the model” to go back to a direct connection and retry.{suffix}");
            case LocalPullRoute.DirectWithProxyOption:
                return AppLanguage.T(
                    $"模型直连下载失败。运行时已经装好，重试不会重新下载它。可以勾选「下载模型时使用系统代理」后重试，这会占用代理流量。{suffix}",
                    $"The direct model download failed. The runtime is already in place, so retrying won't download it again. You can tick “Use the system proxy to download the model” and retry — this uses your proxy data.{suffix}");
            default:
                return AppLanguage.T(
                    $"模型下载失败。运行时已经装好，重试不会重新下载它。请检查网络；需要代理的话，先打开代理软件，再点「重新检测」。{suffix}",
                    $"The model download failed. The runtime is already in place, so retrying won't download it again. Check your network; if you need a proxy, turn on your proxy app first and then click “Check again”.{suffix}");
        }
    }

    private LocalPullRoute CurrentPullRoute()
        => _localReport?.ExternalServer != null ? LocalPullRoute.ExternalServer
           : LocalPullThroughProxy ? LocalPullRoute.ThroughProxy
           : _localReport is { SystemProxyAvailable: true } ? LocalPullRoute.DirectWithProxyOption
           : LocalPullRoute.DirectOnly;

    // 补充信息放在句尾的括号里；没有就不留一对空括号
    private static string Suffix(string? detail)
        => string.IsNullOrWhiteSpace(detail) ? string.Empty
           : AppLanguage.T($"（{detail.Trim()}）", $" ({detail.Trim()})");

    /// <summary>
    /// 删除播放器自带的本地运行时与模型。二次确认：首次点击武装、限时内再点执行，武装态经按钮文案表达。
    /// </summary>
    private void RemoveLocalRuntime()
    {
        var setup = OllamaLocalSetup;
        if (setup == null)
            return;

        if (Interlocked.CompareExchange(ref _localRemoveArmed, 1, 0) != 0)
        {
            // 已武装：第二次点击执行删除
            Interlocked.Exchange(ref _localRemoveArmed, 0);
            Interlocked.Increment(ref _localRemoveArmVersion);
            IsRemovingLocalRuntime = true;
            RefreshLocalRuntimeTexts();
            _ = RemoveLocalRuntimeCoreAsync(setup);
            return;
        }

        RefreshLocalRuntimeTexts();
        SetStatusMessage(() => AppLanguage.T(
            $"{LocalRemoveArmTimeout.TotalSeconds:0} 秒内再次点击以确认删除本地运行时与模型",
            $"Click again within {LocalRemoveArmTimeout.TotalSeconds:0} seconds to confirm deleting the local runtime and model"));
        var version = Interlocked.Increment(ref _localRemoveArmVersion);
        // 计时用默认调度器（MainThreadScheduler 在测试环境可能被替换为 Immediate，
        // Observable.Timer 的 dueTime 会被忽略而立即解除武装），回调再切回 UI 线程
        Observable.Timer(LocalRemoveArmTimeout)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                if (Volatile.Read(ref _localRemoveArmVersion) == version && Volatile.Read(ref _localRemoveArmed) != 0)
                {
                    Interlocked.Exchange(ref _localRemoveArmed, 0);
                    RefreshLocalRuntimeTexts();
                }
            });
    }

    private async Task RemoveLocalRuntimeCoreAsync(IOllamaLocalSetup setup)
    {
        try
        {
            try
            {
                await setup.RemoveManagedRuntimeAsync(_lifetimeCts.Token);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                Log.Warning(ex, "Could not remove the managed Ollama runtime");
                // 服务层把可展示的原因放在 Detail 里（Exception 的 Message 只是内部说明）
                var reason = ex is LocalSetupException { Detail: { } detail } ? detail : ex.Message;
                SetStatusMessage(() => DescribeLocalDeployFailure(LocalSetupFailure.RemoveFailed, reason));
                return;
            }

            if (Volatile.Read(ref _disposed) != 0)
                return;
            // 当前配置正用着这套运行时：删掉后它就不可用了，清空模型名回到未配置状态，向导卡片重新出现
            if (OllamaManagedRuntime)
            {
                if (NormalizeProvider(SelectedProvider) == "local" && OllamaRuntimePackage.IsManagedLlmUrl(BaseUrl))
                    Model = string.Empty;
                OllamaManagedRuntime = false;
                await SaveAsync();
            }
            if (Volatile.Read(ref _disposed) != 0)
                return;
            await RefreshLocalRuntimeInfoAsync();
            SetStatusMessage(() => AppLanguage.T("已删除本地运行时与模型。", "The local runtime and model were deleted."));
        }
        finally
        {
            // 整个收尾（含保存与重读占用）做完之前按钮保持不可点
            if (Volatile.Read(ref _disposed) == 0)
                IsRemovingLocalRuntime = false;
        }
    }

    private void DisarmLocalRemove()
    {
        if (Interlocked.Exchange(ref _localRemoveArmed, 0) == 0)
            return;
        Interlocked.Increment(ref _localRemoveArmVersion);
        RefreshLocalRuntimeTexts();
    }

    /// <summary>重读「本地运行时是否已安装」与占用。目录大小在后台算，不在界面线程遍历。</summary>
    internal async Task RefreshLocalRuntimeInfoAsync()
    {
        var setup = OllamaLocalSetup;
        if (setup == null)
            return;

        bool installed;
        try
        {
            installed = await Task.Run(() => setup.IsManagedRuntimeInstalled);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not tell whether the managed Ollama runtime is installed");
            return;
        }
        if (Volatile.Read(ref _disposed) != 0)
            return;

        LocalRuntimeInstalled = installed;
        if (!installed)
        {
            _localRuntimeBytes = null;
            RefreshLocalRuntimeTexts();
            return;
        }

        RefreshLocalRuntimeTexts();
        try
        {
            var bytes = await setup.GetManagedSizeBytesAsync(_lifetimeCts.Token);
            if (Volatile.Read(ref _disposed) != 0 || !LocalRuntimeInstalled)
                return;
            _localRuntimeBytes = bytes;
            RefreshLocalRuntimeTexts();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not measure the managed Ollama runtime");
        }
    }
}
