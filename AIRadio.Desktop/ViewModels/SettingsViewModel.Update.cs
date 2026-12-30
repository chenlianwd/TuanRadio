using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using Serilog;

namespace AIRadio.Desktop.ViewModels;

/// <summary>设置页「版本与更新」按钮状态机阶段。</summary>
public enum UpdateActionPhase
{
    Check,
    Download,
    OpenReleasePage,
    RestartToApply
}

/// <summary>
/// 标题栏更新入口与更新详情卡片的状态。设置页按钮的下一个动作仍由 <see cref="UpdateActionPhase"/> 决定，
/// 两处看到的是同一份状态。
/// </summary>
public enum UpdateNoticeState
{
    /// <summary>还没检查过。</summary>
    NotChecked,
    /// <summary>有请求在途（可能带着上一次发现的版本）。</summary>
    Checking,
    /// <summary>最近一次检查确认已是最新。</summary>
    UpToDate,
    /// <summary>手动检查失败，且没有可用的旧结果。</summary>
    CheckFailed,
    /// <summary>有新版本（含重启后从记录恢复、尚未核实的）。</summary>
    UpdateAvailable,
    /// <summary>正在下载。</summary>
    Downloading,
    /// <summary>下载失败，更新提示保留。</summary>
    DownloadFailed,
    /// <summary>已下载，等用户确认重启。</summary>
    ReadyToRestart,
}

public partial class SettingsViewModel
{
    private const string UpdateStateFileName = "update-state.json";

    private readonly IAppUpdateService _appUpdate;
    // 唯一的待更新对象。Verified 为 false 表示它是重启后从记录恢复的，没有可下载的对象，要先联网核实
    private AppUpdateCheckResult? _pendingUpdate;
    private bool _pendingUpdateVerified;
    // 应用更新并重启失败过：两处的下一步都退回「前往下载页」
    private bool _updateApplyFailed;
    private Func<string>? _updateStatusFactory;
    private Exception? _updateFailure;
    // 检查与下载共用的一道闸（0 = 空闲）：自动检查从后台线程发起，互斥不能只靠界面上的忙碌标志
    private int _updateRequestGate;
    // 检查 / 下载的代次：迟到的旧结果与旧进度不覆盖新一轮
    private int _updateOperation;
    // 这一轮检查有没有用户正看着（手动发起的，或点开时恰好在途）：失败时要让他看见
    private bool _updateCheckWatched;
    // 上次成功检查（手动成功也算）的 UTC 刻度（0 = 从没成功过）；跨启动从记录恢复，后台线程要读
    private long _lastUpdateCheckSuccessTicks;
    private UpdateStateStore? _updateStateStore;
    private UpdateAutoCheckScheduler? _updateAutoCheckScheduler;
    private bool _updateAutoCheckStarted;
    private IDisposable? _autoCheckToggleSub;
    private bool _loadingAutoCheckUpdates;
    // 更新详情卡片是否展开（标题栏弹层的开合通知）：摘要只在展开时读取
    private bool _updateDetailsOpen;
    // 已经读过摘要的目标版本与内容（内容为 null 表示读过但确实没有，或语言对不上）
    private string? _updateSummaryVersion;
    private ReleaseNotes? _updateSummaryNotes;
    private int _updateSummaryOperation;

    /// <summary>测试替换：更新功能看到的「现在」与「等待」，调度靠它们跑虚拟时间。</summary>
    internal Func<DateTimeOffset> UpdateUtcNow { get; set; } = () => DateTimeOffset.UtcNow;
    internal Func<TimeSpan, CancellationToken, Task> UpdateDelay { get; set; } = Task.Delay;
    internal IReleaseNotesProvider ReleaseNotesProvider { get; set; } = null!;

    // 版本与更新状态
    [Reactive] public partial string AppVersionText { get; private set; } = string.Empty;
    [Reactive] public partial string UpdateActionButtonText { get; private set; } = string.Empty;
    [Reactive] public partial string UpdateStatusText { get; private set; } = string.Empty;
    [Reactive] public partial bool IsUpdateBusy { get; private set; }
    [Reactive] public partial bool IsUpdateDownloading { get; private set; }
    [Reactive] public partial int UpdateDownloadPercent { get; private set; }
    [Reactive] public partial UpdateActionPhase UpdatePhase { get; private set; } = UpdateActionPhase.Check;

    /// <summary>自动检查更新，默认开启。关掉只停自动检查，手动检查与已有提醒都保留。</summary>
    [Reactive] public partial bool AutoCheckUpdates { get; set; } = true;

    [Reactive] public partial UpdateNoticeState UpdateState { get; private set; } = UpdateNoticeState.NotChecked;
    /// <summary>手里有一个待更新目标（不论来自本次检查还是重启后的记录）。</summary>
    [Reactive] public partial bool HasUpdateAvailable { get; private set; }
    [Reactive] public partial bool IsUpdateChecking { get; private set; }
    [Reactive] public partial bool IsUpdateReadyToRestart { get; private set; }
    /// <summary>待更新目标是重启后从记录恢复的，还没在本机核实过。</summary>
    [Reactive] public partial bool IsUpdateTargetUnverified { get; private set; }
    [Reactive] public partial bool CanStartUpdateDownload { get; private set; }
    [Reactive] public partial string UpdateTitleText { get; private set; } = string.Empty;
    /// <summary>标题栏入口的完整提示，同时是读屏名称。</summary>
    [Reactive] public partial string UpdateTitleToolTip { get; private set; } = string.Empty;
    [Reactive] public partial string UpdateVersionLineText { get; private set; } = string.Empty;
    /// <summary>待更新目标的版本号，卡片上的操作带着它执行，执行前核对。</summary>
    [Reactive] public partial string UpdateTargetVersion { get; private set; } = string.Empty;
    [Reactive] public partial string UpdateSummaryText { get; private set; } = string.Empty;
    [Reactive] public partial bool HasUpdateSummary { get; private set; }
    [Reactive] public partial bool IsLoadingUpdateSummary { get; private set; }

    // 更新详情卡片：主操作跟着阶段走，其余操作按有无待更新目标显隐
    [Reactive] public partial string UpdatePrimaryActionText { get; private set; } = string.Empty;
    [Reactive] public partial bool ShowUpdateCheckAction { get; private set; } = true;
    [Reactive] public partial bool ShowUpdateDownloadAction { get; private set; }
    [Reactive] public partial bool ShowUpdateReleasePageAction { get; private set; }
    [Reactive] public partial bool ShowUpdateRestartAction { get; private set; }
    /// <summary>「重新检查」：有目标、且主操作不是检查本身的时候出现。</summary>
    [Reactive] public partial bool ShowUpdateRecheckAction { get; private set; }
    /// <summary>「查看完整更新日志」：应用内更新的两种阶段出现；便携版的主操作本来就是打开发布页。</summary>
    [Reactive] public partial bool ShowUpdateChangelogAction { get; private set; }
    /// <summary>「免安装版请前往发布页」：只在目标不能在应用内安装时出现，应用更新失败后退回发布页时不说这句。</summary>
    [Reactive] public partial bool ShowUpdatePortableHint { get; private set; }
    // 标题栏入口的图标：常态与待重启是「刷新」，有新版是「↑」，下载中是「↓」
    [Reactive] public partial bool ShowUpdateRefreshIcon { get; private set; } = true;
    [Reactive] public partial bool ShowUpdateUpIcon { get; private set; }
    [Reactive] public partial bool ShowUpdateDownIcon { get; private set; }

    public ReactiveCommand<Unit, Unit> UpdateActionCommand { get; private set; } = null!;
    /// <summary>只检查，不下载、不重启：标题栏入口、卡片的「重新检查」与失败重试都走这里。</summary>
    public ReactiveCommand<Unit, Unit> CheckForUpdatesCommand { get; private set; } = null!;
    public ReactiveCommand<string?, Unit> DownloadUpdateCommand { get; private set; } = null!;
    public ReactiveCommand<string?, Unit> RestartToUpdateCommand { get; private set; } = null!;
    /// <summary>打开待更新目标的发布页：卡片的「查看完整更新日志」与「前往下载页」。</summary>
    public ReactiveCommand<Unit, Unit> OpenUpdateReleasePageCommand { get; private set; } = null!;

    private void InitializeUpdate(HttpClient http)
    {
        ReleaseNotesProvider = new GitHubReleaseNotesProvider(http);
        _updateStateStore = new UpdateStateStore(Path.Combine(_settingsDir, UpdateStateFileName));
        _updateAutoCheckScheduler = new UpdateAutoCheckScheduler(
            () => UpdateUtcNow(),
            (delay, token) => UpdateDelay(delay, token),
            // 调度只在开关开着时跑；下载中、待重启或有请求在途时由检查入口自己跳过
            token => RunUpdateCheckAsync(automatic: true, token),
            () => LastUpdateCheckSuccessUtc,
            ex => Log.Debug(ex, "Automatic update check threw"));

        UpdateActionCommand = ReactiveCommand.CreateFromTask(
            ExecuteUpdateActionAsync,
            this.WhenAnyValue(x => x.IsUpdateBusy).Select(busy => !busy));
        // 检查中、下载中、待重启都不能再发起检查：保护已下载的目标
        CheckForUpdatesCommand = ReactiveCommand.CreateFromTask(
            ExecuteManualUpdateCheckAsync,
            this.WhenAnyValue(x => x.IsUpdateBusy, x => x.IsUpdateReadyToRestart)
                .Select(state => !state.Item1 && !state.Item2));
        DownloadUpdateCommand = ReactiveCommand.CreateFromTask<string?>(
            ExecuteDownloadUpdateAsync,
            this.WhenAnyValue(x => x.CanStartUpdateDownload));
        RestartToUpdateCommand = ReactiveCommand.Create<string?>(
            ExecuteRestartToUpdate,
            this.WhenAnyValue(x => x.IsUpdateReadyToRestart));
        OpenUpdateReleasePageCommand = ReactiveCommand.Create(
            OpenPendingUpdateReleasePage,
            this.WhenAnyValue(x => x.HasUpdateAvailable));

        // Skip(1)：构造时的初值不算；加载读到旧值的那一次由 _loadingAutoCheckUpdates 挡住
        _autoCheckToggleSub = this.WhenAnyValue(x => x.AutoCheckUpdates)
            .Skip(1)
            .Subscribe(_ =>
            {
                if (_loadingAutoCheckUpdates)
                    return;
                RequestUiStateSave();
                RefreshUpdateAutoCheckScheduling();
            });
    }

    // ───────────── 设置页按钮：按阶段执行 ─────────────

    private async Task ExecuteUpdateActionAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || IsUpdateBusy)
            return;

        switch (UpdatePhase)
        {
            case UpdateActionPhase.Check:
                await ExecuteManualUpdateCheckAsync();
                break;

            case UpdateActionPhase.Download:
                await RunUpdateDownloadAsync(UpdateTargetVersion);
                break;

            case UpdateActionPhase.OpenReleasePage:
                OpenPendingUpdateReleasePage();
                break;

            case UpdateActionPhase.RestartToApply:
                ExecuteRestartToUpdate(UpdateTargetVersion);
                break;
        }
    }

    // ───────────── 检查 ─────────────

    /// <summary>手动检查：已有请求在途就只跟着看它的结果，不重复发。</summary>
    private async Task ExecuteManualUpdateCheckAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (IsUpdateChecking || Volatile.Read(ref _updateRequestGate) != 0)
        {
            Volatile.Write(ref _updateCheckWatched, true);
            return;
        }

        await RunUpdateCheckAsync(automatic: false);
    }

    /// <summary>
    /// 检查的公共部分。手动与自动共用这道闸，同一时刻只会有一个请求在途；
    /// 待重启时不发起检查，不替换已下载的目标。
    /// </summary>
    private async Task<AutoCheckOutcome> RunUpdateCheckAsync(bool automatic, CancellationToken autoCheckToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || IsUpdateReadyToRestart
            || Interlocked.CompareExchange(ref _updateRequestGate, 1, 0) != 0)
        {
            return AutoCheckOutcome.Skipped;
        }

        var operation = Interlocked.Increment(ref _updateOperation);
        var stateBefore = UpdateState;
        RunOnUiThread(() =>
        {
            if (IsCurrentUpdateOperation(operation))
                SetUpdateState(UpdateNoticeState.Checking);
        });

        try
        {
            // 自动检查跟着调度走，关掉开关时释放请求闸门。
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, autoCheckToken);
            var result = await _appUpdate.CheckForUpdatesAsync(linked.Token);
            // 即使底层忽略取消并返回成功，关掉自动检查后也不再保存或展示这次结果。
            linked.Token.ThrowIfCancellationRequested();

            // 释放后才到达的结果不再落任何状态
            if (Volatile.Read(ref _disposed) != 0)
                return AutoCheckOutcome.Skipped;

            // 成功（不论有没有新版）就记时间：调度据此排下一次。先记再回界面线程，
            // 调度拿到结果时成功时间已经就位
            var now = UpdateUtcNow();
            Interlocked.Exchange(ref _lastUpdateCheckSuccessTicks, now.UtcTicks);
            _ = PersistUpdateStateAsync(new UpdateStateRecord(
                now,
                _appUpdate.CurrentVersion,
                _appUpdate.IsInstalled,
                result.HasUpdate ? result.LatestVersion : null));
            RunOnUiThread(() => ApplyUpdateCheckResult(result, operation));
            return AutoCheckOutcome.Succeeded;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return AutoCheckOutcome.Skipped;
        }
        catch (Exception) when (autoCheckToken.IsCancellationRequested)
        {
            // 关掉开关取消了在途的自动检查：不算失败也不算成功（不记成功时间），界面回到检查前
            RunOnUiThread(() => ApplyUpdateCheckCancelled(operation, stateBefore));
            return AutoCheckOutcome.Skipped;
        }
        catch (Exception ex)
        {
            // 失败那一刻有没有人在看：手动发起的，或请求在途时点开了卡片。其余的自动失败只记日志
            var failureIsVisible = !automatic || Volatile.Read(ref _updateCheckWatched);
            if (failureIsVisible)
                Log.Warning(ex, "App update check failed");
            else
                Log.Debug(ex, "Automatic app update check failed");
            RunOnUiThread(() => ApplyUpdateCheckFailure(operation, stateBefore, failureIsVisible, ex));
            return AutoCheckOutcome.Failed;
        }
    }

    private void ApplyUpdateCheckResult(AppUpdateCheckResult result, int operation)
    {
        if (!IsCurrentUpdateOperation(operation))
            return;

        Interlocked.Exchange(ref _updateRequestGate, 0);
        Volatile.Write(ref _updateCheckWatched, false);
        _updateFailure = null;
        _updateApplyFailed = false;

        if (!result.HasUpdate)
        {
            // 明确已是最新才清除提示
            _pendingUpdate = null;
            _pendingUpdateVerified = false;
            ClearUpdateSummary();
            SetUpdateState(UpdateNoticeState.UpToDate);
            var current = _appUpdate.CurrentVersion;
            SetUpdateStatus(() => AppLanguage.T(
                $"当前已是最新版本（v{current}）",
                $"You're up to date (v{current})"));
            return;
        }

        var targetChanged = !string.Equals(
                AppUpdateService.NormalizeVersionString(_pendingUpdate?.LatestVersion),
                AppUpdateService.NormalizeVersionString(result.LatestVersion),
                StringComparison.OrdinalIgnoreCase)
            || _pendingUpdate?.CanInstallInApp != result.CanInstallInApp;
        _pendingUpdate = result;
        _pendingUpdateVerified = true;
        if (targetChanged)
            ClearUpdateSummary();
        SetUpdateState(UpdateNoticeState.UpdateAvailable);

        var latest = result.LatestVersion ?? _appUpdate.CurrentVersion;
        if (result.CanInstallInApp)
        {
            SetUpdateStatus(() => AppLanguage.T(
                $"发现新版本 v{latest}，可直接在应用内下载更新",
                $"New version v{latest} available for in-app update"));
        }
        else
        {
            SetUpdateStatus(() => AppLanguage.T(
                $"发现新版本 v{latest}（免安装版请前往发布页下载更新）",
                $"New version v{latest} available on the release page"));
        }

        LoadUpdateSummaryIfShown();
    }

    private void ApplyUpdateCheckFailure(int operation, UpdateNoticeState stateBefore, bool failureIsVisible, Exception error)
    {
        if (!IsCurrentUpdateOperation(operation))
            return;

        Interlocked.Exchange(ref _updateRequestGate, 0);
        Volatile.Write(ref _updateCheckWatched, false);

        // 网络失败不改变手里的结果：回到检查前的状态（手里有目标时可能正是「下载失败」，提示里还写着可以重试）；
        // 没有可用结果的手动失败才显示成「检查失败」。没人看着的自动失败只记日志，状态文字也不动
        SetUpdateState(HasUpdateAvailable || !failureIsVisible ? stateBefore : UpdateNoticeState.CheckFailed);
        if (!failureIsVisible)
            return;

        _updateFailure = error;
        if (HasUpdateAvailable)
        {
            // 不把失败显示成已最新：目标保留，标明是上次发现的
            var latest = _pendingUpdate?.LatestVersion ?? _appUpdate.CurrentVersion;
            SetUpdateStatus(() => AppLanguage.T(
                $"重新检查失败（{DescribeUpdateFailure(_updateFailure)}），仍显示上次发现的新版本 v{latest}",
                $"Re-check failed ({DescribeUpdateFailure(_updateFailure)}); still showing v{latest} from the last check"));
            return;
        }

        SetUpdateStatus(() => AppLanguage.T(
            $"检查更新失败：{DescribeUpdateFailure(_updateFailure)}，请检查网络或稍后重试",
            $"Update check failed: {DescribeUpdateFailure(_updateFailure)}; check your network and try again"));
    }

    // 在途的自动检查被取消（关掉了开关）：回到检查前的状态，不记成功时间，也不当成失败
    private void ApplyUpdateCheckCancelled(int operation, UpdateNoticeState stateBefore)
    {
        if (!IsCurrentUpdateOperation(operation))
            return;

        Interlocked.Exchange(ref _updateRequestGate, 0);
        Volatile.Write(ref _updateCheckWatched, false);
        SetUpdateState(stateBefore);
    }

    // ───────────── 下载与重启 ─────────────

    private async Task ExecuteDownloadUpdateAsync(string? expectedVersion)
    {
        // 只在卡片显示的是「可下载」的两个阶段才执行；目标还是不是卡片上显示的那个版本，由下载入口核对
        if (UpdateState is not (UpdateNoticeState.UpdateAvailable or UpdateNoticeState.DownloadFailed))
            return;

        await RunUpdateDownloadAsync(expectedVersion);
    }

    private async Task RunUpdateDownloadAsync(string? expectedVersion)
    {
        if (_pendingUpdate == null)
        {
            SetUpdateState(UpdateNoticeState.NotChecked);
            return;
        }

        var target = _pendingUpdate;
        if (!string.Equals(target.LatestVersion, expectedVersion, StringComparison.OrdinalIgnoreCase))
            return;
        if (Interlocked.CompareExchange(ref _updateRequestGate, 1, 0) != 0)
            return;

        var operation = Interlocked.Increment(ref _updateOperation);
        RunOnUiThread(() =>
        {
            if (IsCurrentUpdateOperation(operation))
                SetUpdateState(UpdateNoticeState.Downloading);
        });
        try
        {
            await _appUpdate.DownloadUpdatesAsync(
                target,
                percent => RunOnUiThread(() => ApplyUpdateDownloadProgress(operation, percent)),
                _lifetimeCts.Token);

            RunOnUiThread(() => ApplyUpdateDownloadCompleted(operation));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "App update download failed");
            RunOnUiThread(() => ApplyUpdateDownloadFailed(operation, ex));
        }
    }

    private void ApplyUpdateDownloadProgress(int operation, int percent)
    {
        if (!IsCurrentUpdateOperation(operation) || UpdateState != UpdateNoticeState.Downloading)
            return;

        var clamped = Math.Clamp(percent, 0, 100);
        if (clamped == UpdateDownloadPercent)
            return;
        UpdateDownloadPercent = clamped;
        RefreshUpdateTexts();
    }

    private void ApplyUpdateDownloadCompleted(int operation)
    {
        if (!IsCurrentUpdateOperation(operation) || UpdateState != UpdateNoticeState.Downloading)
            return;

        Interlocked.Exchange(ref _updateRequestGate, 0);
        _updateFailure = null;
        SetUpdateState(UpdateNoticeState.ReadyToRestart);
        var latest = _pendingUpdate?.LatestVersion ?? _appUpdate.CurrentVersion;
        SetUpdateStatus(() => AppLanguage.T(
            $"v{latest} 已下载完成，点击按钮重启即可完成更新",
            $"v{latest} downloaded; click to restart and finish updating"));
    }

    private void ApplyUpdateDownloadFailed(int operation, Exception error)
    {
        if (!IsCurrentUpdateOperation(operation) || UpdateState != UpdateNoticeState.Downloading)
            return;

        Interlocked.Exchange(ref _updateRequestGate, 0);
        _updateFailure = error;
        SetUpdateState(UpdateNoticeState.DownloadFailed);
        SetUpdateStatus(() => AppLanguage.T(
            $"更新包下载失败：{DescribeUpdateFailure(_updateFailure)}，请稍后重试",
            $"Failed to download update: {DescribeUpdateFailure(_updateFailure)}; please try again"));
    }

    /// <summary>只在待重启阶段执行，且必须还是卡片上显示的那个版本。</summary>
    private void ExecuteRestartToUpdate(string? expectedVersion)
    {
        if (_pendingUpdate == null || UpdateState != UpdateNoticeState.ReadyToRestart)
            return;
        if (!string.Equals(expectedVersion, UpdateTargetVersion, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            // 重启前的清理由更新服务负责
            _appUpdate.ApplyUpdatesAndRestart(_pendingUpdate);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to apply update and restart");
            _updateApplyFailed = true;
            SetUpdateState(UpdateNoticeState.UpdateAvailable);
            SetUpdateStatus(() => AppLanguage.T(
                "应用更新失败，请前往下载页手动获取最新版",
                "Failed to apply update; please download the latest release manually"));
        }
    }

    private void OpenPendingUpdateReleasePage()
    {
        // 待更新目标只带着本仓库发布页的地址；打开外链的入口本身也只放行 HTTPS
        if (_pendingUpdate != null)
            OpenExternalUrl(_pendingUpdate.ReleasePageUrl);
    }

    // ───────────── 更新详情卡片 ─────────────

    /// <summary>标题栏的更新卡片展开了。只改变状态与读取摘要，不下载、不重启。</summary>
    internal void NotifyUpdateDetailsOpened()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _updateDetailsOpen = true;

        if (IsUpdateChecking)
        {
            Volatile.Write(ref _updateCheckWatched, true);
            return;
        }

        // 还没查过、确认过是最新、或上次手动查失败：点开就手动查一次，卡片里原位出结果
        if (UpdateState is UpdateNoticeState.NotChecked or UpdateNoticeState.UpToDate or UpdateNoticeState.CheckFailed)
        {
            _ = ExecuteManualUpdateCheckAsync();
            return;
        }

        // 重启后恢复的提示没有可下载的对象：自动检查开着就先联网核实，关着就等用户点「重新检查」
        if (IsUpdateTargetUnverified)
        {
            if (AutoCheckUpdates)
                _ = ExecuteManualUpdateCheckAsync();
            return;
        }

        LoadUpdateSummaryIfShown();
    }

    internal void NotifyUpdateDetailsClosed() => _updateDetailsOpen = false;

    private void LoadUpdateSummaryIfShown()
    {
        if (!_updateDetailsOpen || !_pendingUpdateVerified)
            return;

        var version = _pendingUpdate?.LatestVersion;
        // 只读已确认（本次运行里检查出来）的目标；同一个版本只读一次，没有也记作读过
        if (string.IsNullOrWhiteSpace(version) || string.Equals(_updateSummaryVersion, version, StringComparison.OrdinalIgnoreCase))
            return;

        _ = LoadUpdateSummaryAsync(version.Trim());
    }

    private async Task LoadUpdateSummaryAsync(string version)
    {
        var operation = Interlocked.Increment(ref _updateSummaryOperation);
        IsLoadingUpdateSummary = true;

        ReleaseNotes? notes = null;
        try
        {
            notes = await ReleaseNotesProvider.GetAsync(version, _lifetimeCts.Token);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // 摘要与下载相互独立：取不到就只显示版本与「查看完整更新日志」
            Log.Debug(ex, "Release notes for v{Version} are unavailable", version);
        }

        RunOnUiThread(() => ApplyUpdateSummary(version, operation, notes));
    }

    private void ApplyUpdateSummary(string version, int operation, ReleaseNotes? notes)
    {
        // 目标换过的话代次已经作废（换目标时会递增）：旧目标的摘要不会落到新目标上
        if (Volatile.Read(ref _disposed) != 0 || operation != Volatile.Read(ref _updateSummaryOperation))
            return;

        IsLoadingUpdateSummary = false;
        _updateSummaryVersion = version;
        _updateSummaryNotes = notes;
        SetUpdateSummaryText(FormatUpdateSummary(notes));
    }

    private string FormatUpdateSummary(ReleaseNotes? notes)
    {
        if (notes == null || !notes.MatchesUiLanguage(AppLanguage.Current))
            return string.Empty;
        return string.Join("\n", notes.Items.Select(item => "· " + item));
    }

    private void SetUpdateSummaryText(string text)
    {
        UpdateSummaryText = text;
        HasUpdateSummary = text.Length > 0;
    }

    private void ClearUpdateSummary()
    {
        // 作废在途的读取：换目标后旧结果不再落到界面上
        Interlocked.Increment(ref _updateSummaryOperation);
        _updateSummaryVersion = null;
        _updateSummaryNotes = null;
        IsLoadingUpdateSummary = false;
        SetUpdateSummaryText(string.Empty);
    }

    // ───────────── 自动检查：启动、记录与调度 ─────────────

    /// <summary>
    /// 更新自动检查的唯一启动点（幂等）：在设置加载成功后由宿主调用一次。读回上次的记录——
    /// 仍指向更高版本就立即恢复提示——再按开关起调度。
    /// </summary>
    internal async Task StartUpdateAutoCheckAsync(CancellationToken cancellationToken = default)
    {
        if (_updateAutoCheckStarted || Volatile.Read(ref _disposed) != 0)
            return;
        _updateAutoCheckStarted = true;

        UpdateStateRecord? record;
        try
        {
            record = await Task.Run(() => _updateStateStore!.Load(), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // 退出途中被取消：调度不必再起
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
            return;

        var current = _appUpdate.CurrentVersion;
        // 客户端版本或安装类型变了，旧记录作废
        var usable = record != null
                     && string.Equals(record.ClientVersion, current, StringComparison.OrdinalIgnoreCase)
                     && record.IsInstalled == _appUpdate.IsInstalled;
        // 本次运行里已经成功检查过（读记录之前用户手动查过）：成功时间以这次为准，不被记录拉回去
        if (Interlocked.Read(ref _lastUpdateCheckSuccessTicks) == 0)
        {
            Interlocked.Exchange(
                ref _lastUpdateCheckSuccessTicks,
                usable ? record!.LastSuccessUtc.UtcTicks : 0L);
        }

        // 记录不是「已下载」的凭据：只恢复提示，绝不恢复下载进度或待重启状态。
        // 手里已经有目标（下载中、待重启，或本次运行里刚查出来的）时更不能拿记录去顶掉它；
        // 目标不像版本号的记录（损坏或被改过）同样不认
        if (_pendingUpdate == null && usable && IsVersionLike(record!.TargetVersion)
                                    && AppUpdateService.CompareVersionStrings(record.TargetVersion, current) > 0)
        {
            RestoreCachedUpdateHint(record.TargetVersion);
        }

        RefreshUpdateAutoCheckScheduling();
    }

    // 只认程序自己会写下的写法：数字与点号，可带预发布后缀（1.7.0-beta.1）；不带 v 前缀——
    // 恢复提示时直接拼「v{版本}」与发布页地址
    private static bool IsVersionLike([NotNullWhen(true)] string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return Version.TryParse(text.Trim().Split('-')[0], out _);
    }

    private void RefreshUpdateAutoCheckScheduling()
    {
        if (!_updateAutoCheckStarted || Volatile.Read(ref _disposed) != 0)
            return;

        if (AutoCheckUpdates)
            _updateAutoCheckScheduler!.Start();
        else
            _updateAutoCheckScheduler!.Stop();
    }

    private void RestoreCachedUpdateHint(string version)
    {
        var installed = _appUpdate.IsInstalled;
        _pendingUpdate = new AppUpdateCheckResult(
            HasUpdate: true,
            LatestVersion: version,
            ReleasePageUrl: $"{AppUpdateService.ReleasesPageUrl}/tag/v{version}",
            CanInstallInApp: installed);
        _pendingUpdateVerified = false;
        ClearUpdateSummary();
        SetUpdateState(UpdateNoticeState.UpdateAvailable);
        SetUpdateStatus(() => installed
            ? AppLanguage.T(
                $"上次检查发现新版本 v{version}，核实后即可在应用内更新",
                $"New version v{version} was found at the last check — verify to update in the app")
            : AppLanguage.T(
                $"上次检查发现新版本 v{version}，请前往发布页下载",
                $"New version v{version} was found at the last check — download it from the release page"));
    }

    private async Task PersistUpdateStateAsync(UpdateStateRecord record)
    {
        try
        {
            await _updateStateStore!.SaveAsync(record);
        }
        catch (Exception ex)
        {
            // 记录写不进去不影响本次结果：下次成功会再写
            Log.Debug(ex, "Update state record could not be written");
        }
    }

    private void DisposeUpdate()
    {
        _updateAutoCheckScheduler?.Stop();
        _autoCheckToggleSub?.Dispose();
    }

    // ───────────── 状态落到界面 ─────────────

    /// <summary>最近一次成功检查的时刻；0 表示从没成功过。测试读取，后台线程也会读，所以走原子读。</summary>
    internal DateTimeOffset? LastUpdateCheckSuccessUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastUpdateCheckSuccessTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    private bool IsCurrentUpdateOperation(int operation)
        => Volatile.Read(ref _disposed) == 0 && operation == Volatile.Read(ref _updateOperation);

    private bool CanDownloadPendingUpdate()
        => !_updateApplyFailed
           && _pendingUpdateVerified
           && _pendingUpdate is { CanInstallInApp: true, InternalUpdateInfo: not null };

    // 只在界面线程上调用
    private void SetUpdateState(UpdateNoticeState state)
    {
        UpdateState = state;
        HasUpdateAvailable = _pendingUpdate != null;

        UpdatePhase = state switch
        {
            UpdateNoticeState.Downloading or UpdateNoticeState.DownloadFailed => UpdateActionPhase.Download,
            UpdateNoticeState.ReadyToRestart => UpdateActionPhase.RestartToApply,
            UpdateNoticeState.UpdateAvailable when _updateApplyFailed => UpdateActionPhase.OpenReleasePage,
            UpdateNoticeState.UpdateAvailable when CanDownloadPendingUpdate() => UpdateActionPhase.Download,
            UpdateNoticeState.UpdateAvailable when _pendingUpdate?.CanInstallInApp != true => UpdateActionPhase.OpenReleasePage,
            // 安装版但还没有可下载的对象：先核实
            UpdateNoticeState.UpdateAvailable => UpdateActionPhase.Check,
            _ => UpdateActionPhase.Check,
        };

        IsUpdateBusy = state is UpdateNoticeState.Checking or UpdateNoticeState.Downloading;
        RefreshUpdateTexts();
    }

    private void SetUpdateStatus(Func<string> factory)
    {
        _updateStatusFactory = factory;
        UpdateStatusText = factory();
    }

    private void RefreshUpdateTexts()
    {
        var ver = _appUpdate.CurrentVersion;
        AppVersionText = _appUpdate.IsInstalled
            ? AppLanguage.T($"TuanRadio FM v{ver}（安装版）", $"TuanRadio FM v{ver} (Installed)")
            : AppLanguage.T($"TuanRadio FM v{ver}（免安装版）", $"TuanRadio FM v{ver} (Portable)");

        IsUpdateDownloading = UpdateState == UpdateNoticeState.Downloading;
        if (!IsUpdateDownloading && UpdateDownloadPercent != 0)
            UpdateDownloadPercent = 0;

        if (IsUpdateBusy)
        {
            UpdateActionButtonText = IsUpdateDownloading
                ? AppLanguage.T($"正在下载 {UpdateDownloadPercent}%…", $"Downloading {UpdateDownloadPercent}%…")
                : AppLanguage.T("正在检查…", "Checking…");
        }
        else
        {
            UpdateActionButtonText = UpdatePhase switch
            {
                UpdateActionPhase.Download => AppLanguage.T("下载并更新", "Download & update"),
                UpdateActionPhase.OpenReleasePage => AppLanguage.T("前往下载页", "Open download page"),
                UpdateActionPhase.RestartToApply => AppLanguage.T("立即重启并更新", "Restart to update"),
                _ => AppLanguage.T("检查更新", "Check for updates")
            };
        }

        RefreshUpdatePresentation();
    }

    private void RefreshUpdatePresentation()
    {
        var current = _appUpdate.CurrentVersion;
        var target = _pendingUpdate?.LatestVersion;
        var downloading = UpdateState == UpdateNoticeState.Downloading;

        IsUpdateChecking = UpdateState == UpdateNoticeState.Checking;
        IsUpdateReadyToRestart = UpdateState == UpdateNoticeState.ReadyToRestart;
        IsUpdateTargetUnverified = HasUpdateAvailable && !_pendingUpdateVerified;
        CanStartUpdateDownload = (UpdateState is UpdateNoticeState.UpdateAvailable or UpdateNoticeState.DownloadFailed)
                                 && CanDownloadPendingUpdate();
        UpdateTargetVersion = target ?? string.Empty;

        UpdateTitleText = downloading
            ? $"{UpdateDownloadPercent}%"
            : IsUpdateReadyToRestart
                ? AppLanguage.T("重启更新", "Restart to update")
                : HasUpdateAvailable
                    ? AppLanguage.T("更新", "Update")
                    : string.Empty;
        UpdateTitleToolTip = BuildUpdateTitleToolTip(current, target);
        UpdateVersionLineText = HasUpdateAvailable
            ? $"v{current} → v{target}"
            : AppLanguage.T($"当前版本 v{current}", $"Current version v{current}");

        UpdatePrimaryActionText = UpdateState switch
        {
            UpdateNoticeState.Downloading => AppLanguage.T($"正在下载 {UpdateDownloadPercent}%", $"Downloading {UpdateDownloadPercent}%"),
            UpdateNoticeState.DownloadFailed => AppLanguage.T("重试下载", "Retry download"),
            // 安装版恢复的提示要先核实才有可下载的对象，这一步就是卡片的主操作；便携版的主操作是打开发布页
            UpdateNoticeState.UpdateAvailable when IsUpdateTargetUnverified && UpdatePhase == UpdateActionPhase.Check
                => AppLanguage.T("核实更新", "Verify update"),
            _ => UpdateActionButtonText,
        };

        ShowUpdateCheckAction = UpdatePhase == UpdateActionPhase.Check;
        ShowUpdateDownloadAction = UpdatePhase == UpdateActionPhase.Download;
        ShowUpdateReleasePageAction = UpdatePhase == UpdateActionPhase.OpenReleasePage;
        ShowUpdateRestartAction = UpdatePhase == UpdateActionPhase.RestartToApply;
        ShowUpdateRecheckAction = HasUpdateAvailable && UpdatePhase != UpdateActionPhase.Check;
        ShowUpdateChangelogAction = ShowUpdateDownloadAction || ShowUpdateRestartAction;
        ShowUpdatePortableHint = ShowUpdateReleasePageAction && _pendingUpdate?.CanInstallInApp != true;
        ShowUpdateDownIcon = downloading;
        ShowUpdateUpIcon = HasUpdateAvailable && !downloading && !IsUpdateReadyToRestart;
        ShowUpdateRefreshIcon = !ShowUpdateDownIcon && !ShowUpdateUpIcon;
    }

    // 提示同时是读屏名称，说的必须是「点这个入口会发生什么」：入口只负责展开卡片，
    // 重启、重试下载、打开发布页都是卡片里的明确操作
    private string BuildUpdateTitleToolTip(string current, string? target)
    {
        if (IsUpdateDownloading)
            return AppLanguage.T($"正在下载更新 {UpdateDownloadPercent}%", $"Downloading update {UpdateDownloadPercent}%");
        if (IsUpdateReadyToRestart)
            return AppLanguage.T("更新已下载，点击查看详情", "Update downloaded — click to view details");
        if (IsUpdateChecking)
            return AppLanguage.T("正在检查更新…", "Checking for updates…");

        if (HasUpdateAvailable)
        {
            if (_updateApplyFailed)
                return AppLanguage.T("应用更新失败，点击查看详情", "Failed to apply the update — click to view details");
            if (UpdateState == UpdateNoticeState.DownloadFailed)
                return AppLanguage.T("更新下载失败，点击查看详情", "Update download failed — click to view details");
            return AppLanguage.T($"发现新版本 v{target}，点击查看", $"New version v{target} available — click to view");
        }

        return UpdateState switch
        {
            UpdateNoticeState.UpToDate => AppLanguage.T(
                $"已是最新版本（v{current}），点击重新检查",
                $"You're up to date (v{current}) — click to check again"),
            UpdateNoticeState.CheckFailed => AppLanguage.T(
                "检查更新失败，点击重试", "Update check failed — click to retry"),
            _ => AppLanguage.T("检查更新", "Check for updates"),
        };
    }

    private void RefreshUpdateLocalization()
    {
        RefreshUpdateTexts();
        if (_updateStatusFactory != null)
            UpdateStatusText = _updateStatusFactory();
        // 语言变了，摘要合不合适要重新判断（中文正文配英文界面时只留版本与链接）
        SetUpdateSummaryText(FormatUpdateSummary(_updateSummaryNotes));
    }

    private static string DescribeUpdateFailure(Exception? error)
    {
        var inner = error is AggregateException aggregate ? aggregate.GetBaseException() : error;
        if (inner is HttpRequestException { StatusCode: not null } http)
            return $"HTTP {(int)http.StatusCode}";

        return inner switch
        {
            HttpRequestException => AppLanguage.T("网络连接失败", "network error"),
            TimeoutException or OperationCanceledException => AppLanguage.T("连接超时", "timed out"),
            _ => FirstLine(inner?.Message),
        };
    }

    private static string FirstLine(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return AppLanguage.T("未知原因", "unknown error");
        var line = message.Split('\n')[0].Trim();
        return line.Length <= 80 ? line : line[..79] + "…";
    }
}
