using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 标题栏入口、更新卡片与设置页共用的一份状态：互斥、失败保留、待重启保护、
// 重启后从记录恢复提示再核实，以及开关与调度。
public sealed class UpdateSharedStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tuanradio-update-shared-{Guid.NewGuid():N}");
    private static readonly TimeSpan Shortly = TimeSpan.FromMilliseconds(500);

    public UpdateSharedStateTests()
    {
        AppLanguage.Apply("zh");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        AppLanguage.Apply("zh");
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch
        {
        }
    }

    // ───────────── 互斥 ─────────────

    [Fact]
    public async Task SettingsAndTitleBarClickedTogether_SendOnlyOneRequest()
    {
        var service = new FakeUpdateService();
        var gate = new TaskCompletionSource<AppUpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EnqueueCheck(_ => gate.Task);
        using var vm = CreateVm(service);

        var settingsClick = vm.UpdateActionCommand.Execute().FirstAsync().ToTask();
        var titleBarClick = vm.CheckForUpdatesCommand.Execute().FirstAsync().ToTask();

        Assert.Equal(1, service.CheckCalls);
        Assert.True(vm.IsUpdateChecking);
        Assert.Equal(UpdateNoticeState.Checking, vm.UpdateState);

        gate.SetResult(Installed("1.7.0"));
        await Task.WhenAll(settingsClick, titleBarClick);

        Assert.Equal(1, service.CheckCalls);
        Assert.Equal(UpdateNoticeState.UpdateAvailable, vm.UpdateState);
        Assert.False(vm.IsUpdateBusy);
    }

    [Fact]
    public async Task ManualClickWhileAutomaticCheckInFlight_JoinsIt_AndShowsItsFailure()
    {
        var service = new FakeUpdateService();
        var gate = new TaskCompletionSource<AppUpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EnqueueCheck(_ => gate.Task);
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);
        service.OnCheck = () => time.Record("check");

        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        // 自动检查已在途：这时候点开卡片只是跟着看
        Assert.Equal("check", time.NextEvent());
        Assert.Equal(1, service.CheckCalls);
        vm.NotifyUpdateDetailsOpened();
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();
        Assert.Equal(1, service.CheckCalls);

        gate.SetException(new HttpRequestException("offline"));
        // 回退等待的第一截
        Assert.Equal("delay:300000", time.NextEvent());

        // 有人在看，失败就得让他看见，并保留重试入口
        Assert.Equal(UpdateNoticeState.CheckFailed, vm.UpdateState);
        Assert.Contains("检查更新失败", vm.UpdateStatusText);
        Assert.Contains("网络连接失败", vm.UpdateStatusText);
        Assert.True(CanExecute(vm.CheckForUpdatesCommand));
        Assert.False(vm.HasUpdateAvailable);
    }

    [Fact]
    public async Task AutomaticFailureWithoutViewer_IsSilent()
    {
        var service = new FakeUpdateService();
        service.EnqueueCheck(_ => throw new HttpRequestException("offline"));
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);

        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal("delay:300000", time.NextEvent());

        Assert.Equal(1, service.CheckCalls);
        Assert.Equal(UpdateNoticeState.NotChecked, vm.UpdateState);
        Assert.Equal(string.Empty, vm.UpdateStatusText);
        Assert.False(vm.IsUpdateBusy);
        Assert.Equal(string.Empty, vm.UpdateTitleText);
        Assert.False(time.TryNextEvent(Shortly, out _));
    }

    [Fact]
    public async Task AutomaticSuccess_OnlyChangesState_DownloadsNothing()
    {
        var service = new FakeUpdateService();
        service.EnqueueCheck(_ => Task.FromResult(Installed("1.7.0")));
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);

        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal("delay:300000", time.NextEvent());

        Assert.Equal(UpdateNoticeState.UpdateAvailable, vm.UpdateState);
        Assert.True(vm.HasUpdateAvailable);
        Assert.Equal("更新", vm.UpdateTitleText);
        Assert.Equal(UpdateActionPhase.Download, vm.UpdatePhase);
        Assert.Equal(0, service.DownloadCalls);
        Assert.Equal(0, service.ApplyCalls);
        // 摘要只在用户展开详情时读取：自动查到新版不去请求
        Assert.Empty(((ScriptedNotes)vm.ReleaseNotesProvider).Requested);
    }

    // ───────────── 失败保留、成功清除 ─────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecheckFailure_KeepsThePreviousUpdateHint(bool httpTimeout)
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");

        service.EnqueueCheck(_ => throw (httpTimeout ? (Exception)new TaskCanceledException() : new TimeoutException()));
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();

        Assert.Equal(UpdateNoticeState.UpdateAvailable, vm.UpdateState);
        Assert.True(vm.HasUpdateAvailable);
        Assert.Equal(UpdateActionPhase.Download, vm.UpdatePhase);
        Assert.Equal("1.7.0", vm.UpdateTargetVersion);
        Assert.Equal("更新", vm.UpdateTitleText);
        Assert.Contains("仍显示上次发现的新版本 v1.7.0", vm.UpdateStatusText);
        Assert.Contains("连接超时", vm.UpdateStatusText);
        Assert.True(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
    }

    [Fact]
    public async Task RecheckThatSaysUpToDate_ClearsTheHint()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");

        service.EnqueueCheck(_ => Task.FromResult(UpToDate()));
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();

        Assert.Equal(UpdateNoticeState.UpToDate, vm.UpdateState);
        Assert.False(vm.HasUpdateAvailable);
        Assert.Equal(UpdateActionPhase.Check, vm.UpdatePhase);
        Assert.Equal(string.Empty, vm.UpdateTitleText);
        Assert.Equal(string.Empty, vm.UpdateTargetVersion);
        Assert.Contains("当前已是最新版本", vm.UpdateStatusText);
        Assert.False(CanExecute(vm.OpenUpdateReleasePageCommand));
    }

    // 界面线程上跑：迟到的结果落地的那一步（切回界面线程）在这里是同步执行的，核对不必等
    [AvaloniaFact]
    public async Task RecheckWithANewTarget_ReplacesTarget_AndDropsTheOldSummary()
    {
        var service = new FakeUpdateService();
        var notes = new ScriptedNotes();
        var oldNotes = new TaskCompletionSource<ReleaseNotes?>();
        notes.Scripts["1.7.0"] = () => oldNotes.Task;
        notes.Scripts["1.8.0"] = () => Task.FromResult<ReleaseNotes?>(new ReleaseNotes(new[] { "1.8.0 的更新内容" }));
        using var vm = CreateVm(service, notes);
        await FindAsync(vm, service, "1.7.0");

        vm.NotifyUpdateDetailsOpened();
        Assert.Equal(new[] { "1.7.0" }, notes.Requested);
        Assert.True(vm.IsLoadingUpdateSummary);

        service.EnqueueCheck(_ => Task.FromResult(Installed("1.8.0")));
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();
        Assert.Equal(new[] { "1.7.0", "1.8.0" }, notes.Requested);
        Assert.Equal("v1.6.0 → v1.8.0", vm.UpdateVersionLineText);

        // 旧目标的摘要迟到了：丢掉
        oldNotes.SetResult(new ReleaseNotes(new[] { "1.7.0 的更新内容" }));
        Assert.Equal("· 1.8.0 的更新内容", vm.UpdateSummaryText);
        Assert.True(vm.HasUpdateSummary);
        Assert.False(vm.IsLoadingUpdateSummary);
    }

    // 界面线程上跑：摘要落地的那一步（切回界面线程）在这里是同步执行的
    [AvaloniaFact]
    public async Task SummaryInTheOtherLanguage_IsLeftOut_TheUpdateItselfStays()
    {
        var service = new FakeUpdateService();
        var notes = new ScriptedNotes();
        notes.Scripts["1.7.0"] = () => Task.FromResult<ReleaseNotes?>(new ReleaseNotes(new[] { "新增标题栏更新提醒" }));
        using var vm = CreateVm(service, notes);
        await FindAsync(vm, service, "1.7.0");

        // 中文正文配英文界面：只显示版本与「查看完整更新日志」，提醒本身不受影响
        AppLanguage.Apply("en");
        try
        {
            vm.NotifyUpdateDetailsOpened();
            Assert.Equal(new[] { "1.7.0" }, notes.Requested);

            Assert.Equal(string.Empty, vm.UpdateSummaryText);
            Assert.False(vm.HasUpdateSummary);
            Assert.False(vm.IsLoadingUpdateSummary);
            Assert.True(vm.HasUpdateAvailable);
            Assert.Equal("1.7.0", vm.UpdateTargetVersion);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    // ───────────── 下载与重启 ─────────────

    [Fact]
    public async Task DownloadFailure_KeepsHint_ShowsReason_AndRetrySucceeds()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");

        service.OnDownload = (_, progress) =>
        {
            progress?.Invoke(40);
            return Task.FromException(new HttpRequestException(
                HttpRequestError.HttpProtocolError, "busy", null, HttpStatusCode.ServiceUnavailable));
        };
        await vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync();

        Assert.Equal(UpdateNoticeState.DownloadFailed, vm.UpdateState);
        Assert.True(vm.HasUpdateAvailable);
        Assert.Equal("更新", vm.UpdateTitleText);
        Assert.Equal("重试下载", vm.UpdatePrimaryActionText);
        Assert.Contains("更新包下载失败：HTTP 503", vm.UpdateStatusText);
        Assert.Equal(0, vm.UpdateDownloadPercent);
        Assert.False(vm.IsUpdateBusy);
        Assert.True(CanExecute(vm.CheckForUpdatesCommand));

        service.OnDownload = (_, progress) =>
        {
            progress?.Invoke(70);
            return Task.CompletedTask;
        };
        await vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync();

        Assert.Equal(UpdateNoticeState.ReadyToRestart, vm.UpdateState);
        Assert.Equal(UpdateActionPhase.RestartToApply, vm.UpdatePhase);
        Assert.Equal("重启更新", vm.UpdateTitleText);
        Assert.Equal("立即重启并更新", vm.UpdatePrimaryActionText);
        Assert.Contains("v1.7.0 已下载完成", vm.UpdateStatusText);
        Assert.Equal(0, vm.UpdateDownloadPercent);
    }

    [AvaloniaFact]
    public async Task LateProgressFromAFinishedDownload_DoesNotOverwriteTheNewOne()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");

        Action<int>? firstProgress = null;
        service.OnDownload = (_, progress) =>
        {
            firstProgress = progress;
            return Task.FromException(new HttpRequestException("network error"));
        };
        await vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync();

        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnDownload = (_, _) => second.Task;
        var retry = vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync().ToTask();
        Assert.True(vm.IsUpdateDownloading);
        Assert.Equal(0, vm.UpdateDownloadPercent);

        // 上一轮下载遗留的回调晚到：不能动这一轮的进度
        firstProgress?.Invoke(90);
        Assert.Equal(0, vm.UpdateDownloadPercent);
        Assert.Equal("0%", vm.UpdateTitleText);

        second.SetResult();
        await retry;
    }

    [Fact]
    public async Task ReadyToRestart_ProtectsTheDownloadedTarget()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");
        service.OnDownload = (_, _) => Task.CompletedTask;
        await vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync();
        Assert.Equal(UpdateNoticeState.ReadyToRestart, vm.UpdateState);

        // 不能再检查、不能再下载；版本对不上的重启指令也不执行
        Assert.False(CanExecute(vm.CheckForUpdatesCommand));
        Assert.False(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
        await vm.RestartToUpdateCommand.Execute("1.6.0");
        Assert.Equal(0, service.ApplyCalls);

        // 后台检查到点也跳过，不替换已下载的目标
        var time = await StartAsync(vm);
        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal("delay:300000", time.NextEvent());
        Assert.Equal(1, service.CheckCalls);
        Assert.Equal(UpdateNoticeState.ReadyToRestart, vm.UpdateState);

        await vm.RestartToUpdateCommand.Execute("1.7.0");
        Assert.Equal(1, service.ApplyCalls);
    }

    [Fact]
    public async Task DownloadIgnoresAVersionOtherThanTheOneShown()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");

        await vm.DownloadUpdateCommand.Execute("9.9.9");
        Assert.Equal(0, service.DownloadCalls);
        Assert.Equal(UpdateNoticeState.UpdateAvailable, vm.UpdateState);

        await vm.DownloadUpdateCommand.Execute("1.7.0");
        Assert.Equal(1, service.DownloadCalls);
    }

    [Fact]
    public async Task ApplyRestartFailure_FallsBackToTheReleasePage()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");
        service.OnDownload = (_, _) => Task.CompletedTask;
        await vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync();
        service.ThrowOnApply = true;

        await vm.UpdateActionCommand.Execute().FirstAsync();

        Assert.Equal(1, service.ApplyCalls);
        Assert.Equal(UpdateActionPhase.OpenReleasePage, vm.UpdatePhase);
        Assert.True(vm.ShowUpdateReleasePageAction);
        Assert.Equal("前往下载页", vm.UpdateActionButtonText);
        Assert.Equal("前往下载页", vm.UpdatePrimaryActionText);
        Assert.False(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
        Assert.Contains("应用更新失败", vm.UpdateStatusText);
        // 退回发布页是因为应用更新失败，不是免安装版：不说那句话；提示里写明原因
        Assert.False(vm.ShowUpdatePortableHint);
        Assert.Equal("应用更新失败，点击查看详情", vm.UpdateTitleToolTip);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("v1.7.0")]
    [InlineData("1.x")]
    public async Task CachedRecord_WithATargetThatIsNotAVersion_RestoresNoHint(string target)
    {
        // 目标不是程序会写下的版本写法（损坏或被改过）：不恢复提示，免得出现「发现新版本 vunknown」
        await WriteRecordAsync(new UpdateStateRecord(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), "1.6.0", true, target));
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);

        await StartAsync(vm);

        Assert.False(vm.HasUpdateAvailable);
        Assert.Equal(UpdateNoticeState.NotChecked, vm.UpdateState);
    }

    // 界面线程上跑：落状态的那一步排进界面队列，要在界面线程上排空
    [AvaloniaFact]
    public async Task AutomaticFailureInDownloadFailedState_KeepsThatStateWhenNobodyIsWatching()
    {
        var service = new FakeUpdateService();
        var time = new UpdateVirtualTime();
        using var vm = CreateVm(service);
        vm.UpdateUtcNow = time.UtcNow;
        vm.UpdateDelay = time.Delay;
        await FindAsync(vm, service, "1.7.0");
        service.OnDownload = (_, _) => throw new HttpRequestException("network error");
        await vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync();
        Assert.Equal(UpdateNoticeState.DownloadFailed, vm.UpdateState);

        // 上次成功之后过了 24 小时：自动检查到点、失败，而卡片没开着
        await vm.StartUpdateAutoCheckAsync();
        Assert.Equal("delay:300000", time.NextEvent());
        service.EnqueueCheck(_ => throw new HttpRequestException("offline"));
        time.WakeFor(TimeSpan.FromHours(24));
        // 检查结束、调度进入回退等待；走到这一步，落状态的那一步已经排进界面队列
        Assert.Equal("delay:300000", time.NextEvent());
        Dispatcher.UIThread.RunJobs();

        // 没人在看：状态原样留着，卡片上仍然可以重试下载
        Assert.Equal(UpdateNoticeState.DownloadFailed, vm.UpdateState);
        Assert.Equal("更新下载失败，点击查看详情", vm.UpdateTitleToolTip);
        Assert.True(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
    }

    [Fact]
    public async Task RecheckFailureAfterADownloadFailure_StillOffersTheDownloadRetry()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");
        service.OnDownload = (_, _) => throw new HttpRequestException("network error");
        await vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync();

        service.EnqueueCheck(_ => throw new TimeoutException());
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();

        // 有人在看：说明重新检查失败了；下载失败的状态与重试入口都还在
        Assert.Equal(UpdateNoticeState.DownloadFailed, vm.UpdateState);
        Assert.Contains("重新检查失败", vm.UpdateStatusText);
        Assert.Equal("重试下载", vm.UpdatePrimaryActionText);
        Assert.Equal("更新下载失败，点击查看详情", vm.UpdateTitleToolTip);
        Assert.True(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
    }

    [Fact]
    public async Task PortableBuild_OpensTheReleasePage_NeverDownloadsOrRestarts()
    {
        var service = new FakeUpdateService { IsInstalled = false };
        var opened = new List<string>();
        using var vm = CreateVm(service, opened: opened);
        service.EnqueueCheck(_ => Task.FromResult(Portable("1.7.0")));
        await vm.UpdateActionCommand.Execute().FirstAsync();

        Assert.Contains("v1.6.0（免安装版）", vm.AppVersionText);
        Assert.Equal(UpdateActionPhase.OpenReleasePage, vm.UpdatePhase);
        Assert.True(vm.ShowUpdateReleasePageAction);
        Assert.True(vm.ShowUpdatePortableHint);
        Assert.False(vm.ShowUpdateDownloadAction);
        Assert.False(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
        Assert.False(CanExecute(vm.RestartToUpdateCommand, "1.7.0"));

        await vm.OpenUpdateReleasePageCommand.Execute().FirstAsync();
        Assert.Equal(new[] { "https://github.com/chenlianwd/TuanRadio/releases/tag/v1.7.0" }, opened);
        Assert.Equal(0, service.DownloadCalls);
        Assert.Equal(0, service.ApplyCalls);
    }

    // ───────────── 重启后从记录恢复 ─────────────

    [Fact]
    public async Task CachedHint_IsRestoredOnStart_AndVerifiedWhenDetailsAreOpened()
    {
        var recordTime = new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
        await WriteRecordAsync(new UpdateStateRecord(recordTime, "1.6.0", true, "1.7.0"));
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);

        // 记录仍指向更高版本：立即恢复提示。它不是「已下载」的凭据——没有可下载的对象，先核实
        Assert.True(vm.HasUpdateAvailable);
        Assert.True(vm.IsUpdateTargetUnverified);
        Assert.Equal(UpdateNoticeState.UpdateAvailable, vm.UpdateState);
        Assert.Equal(UpdateActionPhase.Check, vm.UpdatePhase);
        Assert.Equal("更新", vm.UpdateTitleText);
        Assert.Equal("v1.6.0 → v1.7.0", vm.UpdateVersionLineText);
        Assert.Contains("v1.7.0", vm.UpdateTitleToolTip);
        Assert.Equal("核实更新", vm.UpdatePrimaryActionText);
        Assert.True(vm.ShowUpdateCheckAction);
        Assert.False(vm.ShowUpdateRecheckAction);
        Assert.False(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
        Assert.Contains("上次检查发现新版本 v1.7.0", vm.UpdateStatusText);
        Assert.False(vm.IsUpdateReadyToRestart);
        // 距上次成功才 2 小时：调度按到期时间等，不马上查
        Assert.Equal("delay:300000", time.NextEvent());
        Assert.Equal(0, service.CheckCalls);

        // 自动检查开着：展开详情就联网核实，成功后才允许下载
        service.EnqueueCheck(_ => Task.FromResult(Installed("1.7.0")));
        vm.NotifyUpdateDetailsOpened();
        Assert.Equal(1, service.CheckCalls);
        Assert.False(vm.IsUpdateTargetUnverified);
        Assert.Equal(UpdateActionPhase.Download, vm.UpdatePhase);
        Assert.Equal("下载并更新", vm.UpdatePrimaryActionText);
        Assert.True(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
        Assert.True(vm.ShowUpdateRecheckAction);
        Assert.True(vm.ShowUpdateChangelogAction);
        // 核实过了才读摘要
        Assert.Equal(new[] { "1.7.0" }, ((ScriptedNotes)vm.ReleaseNotesProvider).Requested);
    }

    [Fact]
    public async Task CachedHint_OnPortableBuild_OffersTheReleasePageWithoutVerifying()
    {
        await WriteRecordAsync(new UpdateStateRecord(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), "1.6.0", false, "1.7.0"));
        var service = new FakeUpdateService { IsInstalled = false };
        using var vm = CreateVm(service);
        await StartAsync(vm);

        Assert.True(vm.HasUpdateAvailable);
        Assert.True(vm.IsUpdateTargetUnverified);
        Assert.Equal(UpdateActionPhase.OpenReleasePage, vm.UpdatePhase);
        Assert.Equal("前往下载页", vm.UpdatePrimaryActionText);
        Assert.True(CanExecute(vm.OpenUpdateReleasePageCommand));
        Assert.True(vm.ShowUpdatePortableHint);
    }

    [Fact]
    public async Task CachedHint_WithAutoCheckOff_DoesNotGoOnlineUntilTheUserRechecks()
    {
        await WriteRecordAsync(new UpdateStateRecord(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), "1.6.0", true, "1.7.0"));
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        vm.AutoCheckUpdates = false;
        var time = await StartAsync(vm);

        Assert.True(vm.HasUpdateAvailable);
        vm.NotifyUpdateDetailsOpened();
        Assert.False(time.TryNextEvent(Shortly, out _));
        Assert.Equal(0, service.CheckCalls);

        service.EnqueueCheck(_ => throw new HttpRequestException("offline"));
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();
        // 核实失败：提示保留，标明是上次发现的版本，可以重试
        Assert.True(vm.HasUpdateAvailable);
        Assert.True(vm.IsUpdateTargetUnverified);
        Assert.False(CanExecute(vm.DownloadUpdateCommand, "1.7.0"));
        Assert.Contains("上次发现的新版本 v1.7.0", vm.UpdateStatusText);
        Assert.True(CanExecute(vm.CheckForUpdatesCommand));
    }

    [Fact]
    public async Task TurningAutoCheckOff_CancelsTheAutomaticCheckInFlight_WithoutLeavingAFailureBehind()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);

        // 没查过：30 秒后到期。自动检查挂在替身里，直到被取消
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EnqueueCheck(async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Installed("1.7.0");
        });
        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateNoticeState.Checking, vm.UpdateState);
        // 这时有人展开着卡片
        vm.NotifyUpdateDetailsOpened();

        // 关掉开关：在途的这一下被取消，界面回到检查前，不记成功时间，也不显示成检查失败
        vm.AutoCheckUpdates = false;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (vm.UpdateState == UpdateNoticeState.Checking && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(UpdateNoticeState.NotChecked, vm.UpdateState);
        Assert.Null(vm.LastUpdateCheckSuccessUtc);
        Assert.DoesNotContain("失败", vm.UpdateStatusText);
        Assert.True(CanExecute(vm.CheckForUpdatesCommand));

        // 手动检查不受影响；关着开关时不再调度
        service.EnqueueInstalledUpdate("1.8.0");
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();
        Assert.Equal("1.8.0", vm.UpdateTargetVersion);
        Assert.Equal(2, service.CheckCalls);
        Assert.False(time.TryNextEvent(Shortly, out _));
    }

    [Fact]
    public async Task Start_DoesNotReplaceATargetFoundBeforeTheRecordWasRead()
    {
        await WriteRecordAsync(new UpdateStateRecord(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), "1.6.0", true, "1.7.0"));
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = new UpdateVirtualTime();
        vm.UpdateUtcNow = time.UtcNow;
        vm.UpdateDelay = time.Delay;
        // 启动途中已经查到过更新的版本（记录里是 1.7.0）
        service.EnqueueInstalledUpdate("1.8.0");
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();
        Assert.Equal("1.8.0", vm.UpdateTargetVersion);

        await vm.StartUpdateAutoCheckAsync();

        // 手里的目标不让记录顶掉，也仍然是核实过、可下载的
        Assert.Equal("1.8.0", vm.UpdateTargetVersion);
        Assert.False(vm.IsUpdateTargetUnverified);
        Assert.True(CanExecute(vm.DownloadUpdateCommand, "1.8.0"));
        // 本次运行里成功过：成功时间以这次为准，不被记录里的旧时间拉回去
        Assert.Equal(time.Now, vm.LastUpdateCheckSuccessUtc);
    }

    [Fact]
    public async Task RestartCommand_IsIgnored_OutsideTheReadyState()
    {
        var service = new FakeUpdateService();
        service.EnqueueInstalledUpdate("1.7.0");
        using var vm = CreateVm(service);
        await vm.CheckForUpdatesCommand.Execute().FirstAsync();
        Assert.Equal(UpdateNoticeState.UpdateAvailable, vm.UpdateState);

        // 界面上这个按钮此时是禁用的；万一直接执行命令，也不能重启
        Assert.False(CanExecute(vm.RestartToUpdateCommand, "1.7.0"));
        await vm.RestartToUpdateCommand.Execute("1.7.0");
        Assert.Equal(0, service.ApplyCalls);
    }

    [Theory]
    [InlineData("1.5.0", true, "1.7.0", "delay:30000")]    // 客户端版本变了：整份记录作废 = 没检查过
    [InlineData("1.6.0", false, "1.7.0", "delay:30000")]   // 安装类型变了：同上
    [InlineData("1.6.0", true, "1.6.0", "delay:300000")]   // 目标不比现在高：没有提示，但两小时前查过，节流照旧
    [InlineData("1.6.0", true, null, "delay:300000")]
    public async Task CachedRecord_IsIgnored_WhenItNoLongerApplies(
        string clientVersion, bool installed, string? target, string firstDelay)
    {
        await WriteRecordAsync(new UpdateStateRecord(new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.Zero), clientVersion, installed, target));
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);

        Assert.False(vm.HasUpdateAvailable);
        Assert.Equal(UpdateNoticeState.NotChecked, vm.UpdateState);
        Assert.Equal(firstDelay, time.NextEvent());
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("{\"lastSuccessUtc\": \"yesterday\", \"clientVersion\": \"1.6.0\", \"isInstalled\": true, \"targetVersion\": \"1.7.0\"}")]
    public async Task CorruptRecord_IsTreatedAsNeverChecked(string content)
    {
        await File.WriteAllTextAsync(RecordPath, content);
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);

        Assert.False(vm.HasUpdateAvailable);
        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal("delay:300000", time.NextEvent());
        Assert.Equal(1, service.CheckCalls);
    }

    [Fact]
    public async Task RecordWithAnImpossibleTime_StillRestoresTheHint_ButSchedulesAsNeverChecked()
    {
        // 时间来自未来：节流当作没检查过（首次延迟后就会查）；
        // 客户端版本与安装类型仍然对得上，发现过的目标版本照常恢复成提示
        await WriteRecordAsync(new UpdateStateRecord(
            new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero), "1.6.0", true, "1.7.0"));
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);

        Assert.True(vm.HasUpdateAvailable);
        Assert.Equal("delay:30000", time.NextEvent());
    }

    [Fact]
    public async Task ManualCheck_OverridesTheInterval_AndWritesTheRecord()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);
        time.AdvanceTo(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero));

        // 调度还在首次等待里：手动检查照常立即发出
        Assert.Equal("delay:30000", time.NextEvent());
        await FindAsync(vm, service, "1.7.0");
        Assert.Equal(1, service.CheckCalls);

        var record = await ReadRecordAsync();
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero), record.LastSuccessUtc);
        Assert.Equal("1.6.0", record.ClientVersion);
        Assert.True(record.IsInstalled);
        Assert.Equal("1.7.0", record.TargetVersion);
    }

    // ───────────── 开关与调度 ─────────────

    [Fact]
    public async Task SwitchOff_StopsTheSchedule_SwitchOn_Resumes()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);
        Assert.Equal("delay:30000", time.NextEvent());

        vm.AutoCheckUpdates = false;
        Assert.False(time.TryNextEvent(Shortly, out _));
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal(0, service.CheckCalls);

        vm.AutoCheckUpdates = true;
        Assert.Equal("delay:30000", time.NextEvent());
    }

    [Fact]
    public async Task SwitchingOffWhileAnAutomaticRequestIsInFlight_IgnoresLateSuccessAndStopsScheduling()
    {
        var service = new FakeUpdateService();
        var gate = new TaskCompletionSource<AppUpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EnqueueCheck(_ => gate.Task);
        using var vm = CreateVm(service);
        var time = await StartAsync(vm);
        service.OnCheck = () => time.Record("check");

        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal("check", time.NextEvent());

        vm.AutoCheckUpdates = false;
        gate.SetResult(Installed("1.7.0"));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (vm.UpdateState == UpdateNoticeState.Checking && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(UpdateNoticeState.NotChecked, vm.UpdateState);
        Assert.Null(vm.LastUpdateCheckSuccessUtc);
        Assert.False(File.Exists(RecordPath));
        Assert.True(CanExecute(vm.CheckForUpdatesCommand));
        Assert.False(time.TryNextEvent(Shortly, out _));

        vm.AutoCheckUpdates = true;
        Assert.StartsWith("delay:", time.NextEvent());
        Assert.Equal(1, service.CheckCalls);
    }

    [Fact]
    public async Task AutomaticCheck_IsSkippedWhileDownloading()
    {
        var service = new FakeUpdateService();
        using var vm = CreateVm(service);
        await FindAsync(vm, service, "1.7.0");
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnDownload = (_, _) => download.Task;
        var downloading = vm.DownloadUpdateCommand.Execute("1.7.0").FirstAsync().ToTask();
        var time = await StartAsync(vm);

        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal("delay:300000", time.NextEvent());
        Assert.Equal(1, service.CheckCalls);
        Assert.Equal(UpdateNoticeState.Downloading, vm.UpdateState);

        download.SetResult();
        await downloading;
    }

    [Fact]
    public async Task Dispose_CancelsTheSchedule_AndIgnoresLateResults()
    {
        var service = new FakeUpdateService();
        var gate = new TaskCompletionSource<AppUpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EnqueueCheck(_ => gate.Task);
        var vm = CreateVm(service);
        var time = await StartAsync(vm);
        service.OnCheck = () => time.Record("check");
        Assert.Equal("delay:30000", time.NextEvent());
        time.Wake(TimeSpan.FromSeconds(30));
        Assert.Equal("check", time.NextEvent());
        Assert.Equal(1, service.CheckCalls);

        vm.Dispose();
        gate.SetResult(Installed("1.7.0"));
        Assert.False(time.TryNextEvent(Shortly, out _));
        Assert.False(File.Exists(RecordPath));
        Assert.False(CanExecute(vm.CheckForUpdatesCommand));
    }

    [Fact]
    public async Task AutoCheckUpdates_DefaultsOnForOldConfigs_AndExplicitOffPersists()
    {
        var service = new FakeUpdateService();
        var settingsPath = Path.Combine(_dir, "settings-old.json");
        await File.WriteAllTextAsync(settingsPath, "{ \"language\": \"zh\" }");
        using (var old = CreateVm(service, settingsPath: settingsPath))
        {
            Assert.True(old.AutoCheckUpdates);
            await old.LoadAsync();
            Assert.True(old.AutoCheckUpdates);
        }

        using (var off = CreateVm(service, settingsPath: settingsPath))
        {
            await off.LoadAsync();
            off.AutoCheckUpdates = false;
            await off.WaitForPendingUiSaveAsync();
            Assert.Contains("\"auto_check_updates\": false", await File.ReadAllTextAsync(settingsPath));
        }

        using (var restored = CreateVm(service, settingsPath: settingsPath))
        {
            await restored.LoadAsync();
            Assert.False(restored.AutoCheckUpdates);
        }
    }

    [Fact]
    public async Task LoadingTheSwitch_DoesNotSave_AndDoesNotCountAsAToggle()
    {
        var service = new FakeUpdateService();
        var settingsPath = Path.Combine(_dir, "settings-nosave.json");
        await File.WriteAllTextAsync(settingsPath, "{ \"auto_check_updates\": false }");
        using var vm = CreateVm(service, settingsPath: settingsPath);

        await vm.LoadAsync();
        await Task.Delay(100);

        Assert.False(vm.AutoCheckUpdates);
        // 加载读到旧值不算用户切换：不整页重写设置
        Assert.DoesNotContain("tts_enabled", await File.ReadAllTextAsync(settingsPath));
    }

    // ───────────── 宿主入口 ─────────────

    [Fact]
    public async Task HostStartsTheScheduleOnce_AndOnlyAfterItIsAsked()
    {
        var service = new FakeUpdateService();
        var main = CreateMain(service, out var time);
        try
        {
            // 构造与本地状态恢复都不起调度（那一步只做本地读取）
            await main.LoadLocalStateAsync();
            Assert.False(time.TryNextEvent(Shortly, out _));

            await main.StartUpdateAutoCheckAsync();
            Assert.Equal("delay:30000", time.NextEvent());
            await main.StartUpdateAutoCheckAsync();
            Assert.False(time.TryNextEvent(Shortly, out _));
        }
        finally
        {
            main.Dispose();
        }
    }

    // ───────────── 辅助 ─────────────

    // ReactiveCommand 的 CanExecute 是一条可观察流；界面上的按钮走的是 ICommand 这一面
    private static bool CanExecute(ICommand command, object? parameter = null) => command.CanExecute(parameter);

    private string RecordPath => Path.Combine(_dir, "update-state.json");

    private Task WriteRecordAsync(UpdateStateRecord record) => new UpdateStateStore(RecordPath).SaveAsync(record);

    private async Task<UpdateStateRecord> ReadRecordAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var record = new UpdateStateStore(RecordPath).Load();
            if (record != null)
                return record;
            await Task.Delay(20);
        }
        throw new TimeoutException("update-state.json was not written");
    }

    private static async Task FindAsync(SettingsViewModel vm, FakeUpdateService service, string version)
    {
        service.EnqueueCheck(_ => Task.FromResult(service.IsInstalled ? Installed(version) : Portable(version)));
        await vm.UpdateActionCommand.Execute().FirstAsync();
    }

    private static async Task<UpdateVirtualTime> StartAsync(SettingsViewModel vm)
    {
        var time = new UpdateVirtualTime();
        vm.UpdateUtcNow = time.UtcNow;
        vm.UpdateDelay = time.Delay;
        await vm.StartUpdateAutoCheckAsync();
        return time;
    }

    private SettingsViewModel CreateVm(
        FakeUpdateService service,
        ScriptedNotes? notes = null,
        List<string>? opened = null,
        string? settingsPath = null)
        => UpdateTestHost.CreateSettingsViewModel(
            service,
            settingsPath ?? Path.Combine(_dir, $"settings-{Guid.NewGuid():N}.json"),
            notes,
            url => opened?.Add(url));

    private MainWindowViewModel CreateMain(FakeUpdateService service, out UpdateVirtualTime time)
        => UpdateTestHost.CreateMainViewModel(service, _dir, out time);

    private static AppUpdateCheckResult Installed(string version) => UpdateTestHost.Installed(version);

    private static AppUpdateCheckResult Portable(string version) => UpdateTestHost.Portable(version);

    private static AppUpdateCheckResult UpToDate() => UpdateTestHost.UpToDate();
}
