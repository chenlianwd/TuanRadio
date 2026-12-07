using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using Serilog;
using ReactiveCommand = ReactiveUI.ReactiveCommand;

namespace AIRadio.Desktop.ViewModels;

/// <summary>「免费开启」向导云端领取的阶段。</summary>
public enum AiCloudSetupPhase
{
    /// <summary>尚未开始。</summary>
    Idle,
    /// <summary>已打开 Key 页面，等用户复制后回到窗口。</summary>
    Waiting,
    /// <summary>正在验证并保存。</summary>
    Verifying,
    /// <summary>上一次验证失败。</summary>
    Failed
}

/// <summary>
/// 「免费开启 AI DJ」向导的云端路线：打开智谱 Key 页面 → 用户复制 Key → 回到窗口自动识别
/// （粘贴框兜底）→ 验证并保存。保存一律走 SaveAsync，与手动「测试连接」是同一条链路。
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>智谱 API Keys 管理页；未登录会先跳到登录/注册。</summary>
    internal const string FreeCloudKeyPageUrl = "https://bigmodel.cn/usercenter/proj-mgmt/apikeys";

    // 验证预算：一句问候在正常网络下几秒即回；挂起型失败底层会重试到约 93 秒，
    // 不能让用户对着「正在验证」等那么久。internal 非只读：单测缩短它来覆盖超时分支
    internal static TimeSpan CloudSetupVerifyBudget = TimeSpan.FromSeconds(60);

    // 智谱 Key 形态为「id.secret」两段字母数字。全串锚定加段长下限：3.14159、v1.4 之类
    // 的普通文本不得被当成 Key 拿去调用接口
    private static readonly Regex CloudApiKeyShape = new(
        @"^[A-Za-z0-9]{16,64}\.[A-Za-z0-9]{8,64}$",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private Func<string>? _cloudSetupStatusFactory;
    private CancellationTokenSource? _cloudSetupCts;
    // 验证代次：取消后迟到的结果（成功或失败）不得再改写界面
    private int _cloudSetupRunId;

    /// <summary>
    /// 已有可用的大模型配置。口径同 LLMService.IsConfigured：本地模型只需模型名，其余需要 Key。
    /// 初值为真——加载完成前按「已配置」处理，引导入口不会在加载窗口期闪现；
    /// 加载完成与 LLM 字段保存时重算。
    /// </summary>
    [Reactive] public partial bool IsAiConfigured { get; private set; } = true;

    /// <summary>设置页 AI 服务页顶部的向导卡片：未配置时显示。</summary>
    [Reactive] public partial bool ShowAiSetupCard { get; private set; }

    /// <summary>两条路线都没进入：卡片空闲态，云端与本机两个入口并列。</summary>
    [Reactive] public partial bool IsAiSetupIdle { get; private set; } = true;

    [Reactive] public partial AiCloudSetupPhase CloudSetupPhase { get; private set; }
    [Reactive] public partial bool IsCloudSetupIdle { get; private set; } = true;
    [Reactive] public partial bool IsWaitingForCloudKey { get; private set; }
    [Reactive] public partial bool IsCloudSetupVerifying { get; private set; }
    [Reactive] public partial bool IsCloudSetupFailed { get; private set; }
    [Reactive] public partial string CloudSetupStatusText { get; private set; } = string.Empty;
    [Reactive] public partial string CloudSetupVerifyButtonText { get; private set; } = AppLanguage.T("验证并开启", "Verify & enable");
    // Key 不回显（PasswordChar）：与设置页 API Key 输入框同口径
    [Reactive] public partial string CloudSetupKeyInput { get; set; } = string.Empty;

    public ReactiveCommand<Unit, Unit> StartCloudSetupCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> CompleteCloudSetupCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> CancelCloudSetupCommand { get; private set; } = null!;

    private void InitializeAiSetup()
    {
        StartCloudSetupCommand = ReactiveCommand.Create(StartCloudSetup);
        // 向导验证与「测试连接」按钮共用 IsTesting 互斥，两条路径不会同时打接口
        CompleteCloudSetupCommand = ReactiveCommand.CreateFromTask(
            CompleteCloudSetupFromInputAsync,
            this.WhenAnyValue(x => x.IsTesting, x => x.IsCloudSetupVerifying)
                .Select(state => !state.Item1 && !state.Item2));
        CancelCloudSetupCommand = ReactiveCommand.Create(CancelCloudSetup);
        RefreshAiSetupTexts();
    }

    /// <summary>
    /// 从未做过任何大模型配置的安装，出厂即选中智谱的免费模型——用户只需粘贴 Key。
    /// 「从未配置」按加载后的有效状态判定，而不是看键是否存在：用过播放器其它功能的用户，
    /// 设置文件里早已带着默认的空 LLM 字段，他们正是这批引导的目标人群。
    /// </summary>
    private void ApplyFactoryLlmDefaultIfUntouched()
    {
        if (!_settingsStateLoaded)
            return;

        var untouched =
            string.Equals(ActivePresetId, LlmProviderCatalog.CustomId, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(Model) &&
            string.IsNullOrWhiteSpace(ApiKey) &&
            string.IsNullOrWhiteSpace(BaseUrl) &&
            _llmPresetProfiles.Count == 0;
        if (!untouched)
            return;

        ApplyLlmPreset(LlmProviderCatalog.FreeCloudPresetId);
        // 出厂套用保持静默：引导由向导卡片承担，不占页底状态条
        ClearStatusMessage();
    }

    private void RefreshIsAiConfigured()
    {
        var configured = !string.IsNullOrWhiteSpace(Model) &&
                         (!RequiresApiKey(SelectedProvider) || !string.IsNullOrWhiteSpace(ApiKey));
        IsAiConfigured = configured;
        ShowAiSetupCard = !configured;
        // 配置成功即清除「忽略提示」：以后再变回未配置时重新提示
        if (configured)
            AiSetupPromptDismissed = false;
    }

    /// <summary>空闲态 = 云端与本机两条路线都没进入。两边的阶段 setter 都会调到这里。</summary>
    private void RefreshAiSetupIdleState()
        => IsAiSetupIdle = IsCloudSetupIdle && LocalSetupPhase == AiLocalSetupPhase.None;

    /// <summary>本机路线开始时调用：离开云端领取流程（正在验证的那一轮按代次作废并回滚）。</summary>
    private void ResetCloudSetupForOtherRoute()
    {
        Interlocked.Increment(ref _cloudSetupRunId);
        try { _cloudSetupCts?.Cancel(); } catch (ObjectDisposedException) { }
        SetCloudSetupPhase(AiCloudSetupPhase.Idle);
        ClearCloudSetupStatus();
    }

    private void ClearStatusMessage()
    {
        _statusMessageFactory = null;
        StatusMessage = string.Empty;
    }

    /// <summary>智谱 API Key 的形态判断（剪贴板自动识别用）：去首尾空白后，全串为「两段字母数字、中间一个点」。</summary>
    internal static bool LooksLikeCloudApiKey(string? text)
    {
        var candidate = text?.Trim();
        return !string.IsNullOrEmpty(candidate) && CloudApiKeyShape.IsMatch(candidate);
    }

    private void StartCloudSetup()
    {
        // 路线互斥：进入云端领取流程即离开本机路线
        ResetLocalSetupForOtherRoute();
        OpenExternalUrl(FreeCloudKeyPageUrl);
        CloudSetupKeyInput = string.Empty;
        SetCloudSetupPhase(AiCloudSetupPhase.Waiting);
        // 智谱把 Key 按产品类型分开管理、互不通用：这里要的是「模型标准 API」的 Key，
        // 持有 Coding Plan 套餐 Key 的用户复制错类型必然失败
        SetCloudSetupStatus(() => AppLanguage.T(
            "已打开智谱页面。登录后创建 API Key（选「模型标准 API」类型，套餐 Key 不通用）并复制，回到这里会自动填入（只识别 Key 形态的文本）。",
            "The Zhipu page is open. Sign in, create an API key of the “standard model API” type (plan keys don’t work here) and copy it — it fills in automatically when you come back (only key-shaped text is read)."));
    }

    /// <summary>
    /// 窗口激活或用户点「我已复制」时读到的剪贴板文本：只在等待态、且形态像 Key 时才处理。
    /// 验证失败后阶段已离开等待态，仍留在剪贴板里的同一个坏 Key 不会被反复拿去打接口。
    /// 其他内容不保存、不记录。
    /// </summary>
    internal Task TryCompleteCloudSetupFromClipboardAsync(string? clipboardText)
    {
        if (!IsWaitingForCloudKey)
            return Task.CompletedTask;
        var candidate = clipboardText?.Trim();
        if (!LooksLikeCloudApiKey(candidate))
            return Task.CompletedTask;
        // 顺手填进粘贴框（不回显）：这一轮失败后，「验证并开启」可以直接用同一把 Key 重试，
        // 不必「重新领取」（会再开一次 Key 页面）或再粘贴一次；开启成功后清空
        CloudSetupKeyInput = candidate!;
        return RunCloudSetupAsync(candidate!);
    }

    private Task CompleteCloudSetupFromInputAsync()
    {
        var key = (CloudSetupKeyInput ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            SetCloudSetupStatus(() => AppLanguage.T("请先粘贴 API Key", "Paste the API key first"));
            return Task.CompletedTask;
        }
        // 粘贴框是用户显式提交的兜底通道：不卡形态，以实测为准
        return RunCloudSetupAsync(key);
    }

    private void CancelCloudSetup()
    {
        Interlocked.Increment(ref _cloudSetupRunId);
        try { _cloudSetupCts?.Cancel(); } catch (ObjectDisposedException) { }
        SetCloudSetupPhase(AiCloudSetupPhase.Idle);
        ClearCloudSetupStatus();
    }

    private async Task RunCloudSetupAsync(string key)
    {
        if (IsTesting || IsCloudSetupVerifying)
            return;

        var runId = Interlocked.Increment(ref _cloudSetupRunId);
        SetCloudSetupPhase(AiCloudSetupPhase.Verifying);
        SetCloudSetupStatus(() => AppLanguage.T("正在验证并保存…", "Verifying and saving…"));

        // 回滚快照取服务的真实运行配置，而不是表单：失败的这一轮会把 Key 留在表单里，下一轮若再失败，
        // 按表单回滚会把上一轮的坏 Key 写回运行配置——服务自此认为「已配置」，AI 点歌/串场从本地兜底
        // 变成反复鉴权失败。本轮没能连通并保存时在 finally 统一恢复
        var previousConfig = _llmService.CurrentConfig;

        // 同步段（零 await）：套预设 → 钉标准端点与官方地址 → 填 Key 与模型。中间不能有 await：
        // 旧档案 Key 的异步回填以「表单 Key 为空」为守卫，填 Key 必须在同一同步段内完成
        ApplyLlmPreset(LlmProviderCatalog.FreeCloudPresetId);
        if (!string.Equals(SelectedEndpointId, LlmProviderCatalog.FreeCloudEndpointId, StringComparison.OrdinalIgnoreCase))
            SelectedEndpointId = LlmProviderCatalog.FreeCloudEndpointId;
        var freeEndpoint = LlmProviderCatalog.FindEndpoint(
            LlmProviderCatalog.FindPreset(LlmProviderCatalog.FreeCloudPresetId)!,
            LlmProviderCatalog.FreeCloudEndpointId)!;
        BaseUrl = freeEndpoint.BaseUrl;
        ApiKey = key;
        Model = LlmProviderCatalog.FreeCloudModelId;

        // 上一轮若仍在收尾，由它自己的 using 释放；这里提前释放会让一个仍在使用的令牌源被释放
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _cloudSetupCts = cts;
        cts.CancelAfter(CloudSetupVerifyBudget);
        var saved = false;
        try
        {
            // 首选免费型号过载时改用备选型号验证（保存的仍是首选型号）：实测过载逐次随机，
            // 不兜底的话新用户十有六七第一次点验证就吃闭门羹
            saved = await TestConnectionAndSaveAsync(cts.Token, LlmProviderCatalog.FreeCloudFallbackModelId);
            if (runId != Volatile.Read(ref _cloudSetupRunId))
                return;
            if (saved)
            {
                // 配置已生效：IsAiConfigured 随保存翻转为真，卡片整体隐藏；
                // 成功反馈由页底状态条的「连接成功并已保存」承担
                CloudSetupKeyInput = string.Empty;
                SetCloudSetupPhase(AiCloudSetupPhase.Idle);
                ClearCloudSetupStatus();
                return;
            }

            SetCloudSetupPhase(AiCloudSetupPhase.Failed);
            var failure = _lastConnectionTestFailure;
            if (failure != null)
            {
                SetCloudSetupStatus(() =>
                {
                    var localized = ApiFailureLocalization.ForCurrentLanguage(failure);
                    return AppLanguage.T(
                        $"未能开启：{localized.Title}。{localized.RecoveryHint}",
                        $"Couldn't enable: {localized.Title} {localized.RecoveryHint}");
                });
            }
            else
            {
                // 前置校验未过或保存失败：详情在页底状态条
                SetCloudSetupStatus(() => AppLanguage.T(
                    "未能开启，详情见页面底部的提示。",
                    "Couldn't enable it — see the message at the bottom of this page."));
                }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
        {
            // 用户中止（代次已作废）时不改写界面；只有验证预算到期才提示超时
            if (runId != Volatile.Read(ref _cloudSetupRunId))
                return;
            SetCloudSetupPhase(AiCloudSetupPhase.Failed);
            SetCloudSetupStatus(() => AppLanguage.T(
                "验证超时。请检查网络（必要时开启代理）后重试。",
                "Verification timed out. Check your network (enable a proxy if needed) and try again."));
        }
        catch (Exception ex)
        {
            if (runId != Volatile.Read(ref _cloudSetupRunId))
                return;
            // 理论上到不了：验证方法内部已兜住普通异常。留一道底线防向导卡在「验证中」
            Log.Warning(ex, "AI setup wizard failed unexpectedly");
            SetCloudSetupPhase(AiCloudSetupPhase.Failed);
            SetCloudSetupStatus(() => AppLanguage.T(
                "未能开启，详情见页面底部的提示。",
                "Couldn't enable it — see the message at the bottom of this page."));
        }
        finally
        {
            // 用户中止也会走到这里：回滚不按代次过滤，否则取消后运行配置会停在未验证的 Key 上
            if (!saved)
                _llmService.Configure(previousConfig);
            if (ReferenceEquals(_cloudSetupCts, cts))
                _cloudSetupCts = null;
        }
    }

    private void SetCloudSetupPhase(AiCloudSetupPhase phase)
    {
        CloudSetupPhase = phase;
        IsCloudSetupIdle = phase == AiCloudSetupPhase.Idle;
        IsWaitingForCloudKey = phase == AiCloudSetupPhase.Waiting;
        IsCloudSetupVerifying = phase == AiCloudSetupPhase.Verifying;
        IsCloudSetupFailed = phase == AiCloudSetupPhase.Failed;
        RefreshAiSetupIdleState();
        RefreshAiSetupTexts();
    }

    private void SetCloudSetupStatus(Func<string> factory)
    {
        _cloudSetupStatusFactory = factory;
        CloudSetupStatusText = factory();
    }

    private void ClearCloudSetupStatus()
    {
        _cloudSetupStatusFactory = null;
        CloudSetupStatusText = string.Empty;
    }

    // 常驻文案随语言切换重算（由 _onLanguageChanged 调用）
    private void RefreshAiSetupTexts()
    {
        CloudSetupVerifyButtonText = IsCloudSetupVerifying
            ? AppLanguage.T("正在验证…", "Verifying…")
            : AppLanguage.T("验证并开启", "Verify & enable");
        if (_cloudSetupStatusFactory != null)
            CloudSetupStatusText = _cloudSetupStatusFactory();
    }
}
