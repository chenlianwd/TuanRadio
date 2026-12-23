using System;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using ReactiveUI;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 「在本机离线运行」路线的界面接线：空闲态的两个入口、本地面板各阶段的显隐、
// 进度条与上报的百分比绑定、代理勾选项的显隐与双向绑定、卸载行的显隐与两步确认文案。
// 弹层保持隐藏时断言的是绑定求值结果（同 AiSetupUiTests 手法）。
// 主窗口内部的大模型服务是宽松替身：验证那一步必然失败，正好用来走到「失败」态。
public class AiSetupLocalUiTests
{
    private static T Find<T>(SettingsView view, string name) where T : Control
        => view.FindControl<T>(name) ?? throw new InvalidOperationException($"{name} not found");

    private static async Task CompletionAsync(IObservable<Unit> execution)
        => await execution.FirstAsync();

    /// <summary>泵界面消息直到条件成立（有界）：后台上报的状态回到界面线程、再经绑定落到控件，都可能晚一拍。</summary>
    private static async Task SettleUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition(), "界面没有在限定时间内反映上报的状态");
    }

    private sealed class TestHost : IDisposable
    {
        public MainWindowViewModel Vm { get; }
        // 设置页只存在于主窗口里，普通窗口找不到它
        public MainWindow Window { get; } = new();
        private readonly IScheduler _originalScheduler;

        public TestHost()
        {
            // 调度器要在建 VM 之前换好：VM 构造时建立的订阅会当场记住它
            _originalScheduler = RxApp.MainThreadScheduler;
            RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
            Vm = ChatAreaMicButtonTests.CreateViewModel();
            Window.DataContext = Vm;
            Window.Show();
        }

        public SettingsView View
            => Window.FindDescendantOfType<SettingsView>() ?? throw new InvalidOperationException("SettingsView not found");

        public async Task LoadAsync()
        {
            await Vm.SettingsVM.LoadAsync();
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            Window.Close();
            Vm.Dispose();
            RxApp.MainThreadScheduler = _originalScheduler;
        }
    }

    [AvaloniaFact]
    public async Task IdleCard_OffersTheLocalRoute_OnlyWhenTheSetupServiceIsWired()
    {
        using var host = new TestHost();
        var view = host.View;
        await host.LoadAsync();

        var localEntry = Find<Button>(view, "LocalSetupStartButton");
        Assert.True(Find<StackPanel>(view, "AiSetupEntryRow").IsVisible);
        Assert.True(Find<Button>(view, "CloudSetupStartButton").IsVisible);
        Assert.False(localEntry.IsVisible);

        host.Vm.SettingsVM.OllamaLocalSetup = new AiSetupLocalTests.FakeLocalSetup();
        Dispatcher.UIThread.RunJobs();

        Assert.True(localEntry.IsVisible);
        // 没装过运行时：卸载行不出现
        Assert.False(Find<StackPanel>(view, "LocalRuntimeRow").IsVisible);
    }

    [AvaloniaFact]
    public async Task LocalRoute_ReadyThenFailed_ControlsFollowThePhase()
    {
        using var host = new TestHost();
        var view = host.View;
        await host.LoadAsync();
        host.Vm.SettingsVM.OllamaLocalSetup = new AiSetupLocalTests.FakeLocalSetup
        {
            Report = AiSetupLocalTests.FakeLocalSetup.Absent(),
        };

        await host.Vm.SettingsVM.StartLocalSetupCommand.Execute().FirstAsync();
        Dispatcher.UIThread.RunJobs();

        // 检测完成：入口整行让位，本地面板显示硬件摘要、开始部署与返回
        Assert.False(Find<StackPanel>(view, "AiSetupEntryRow").IsVisible);
        Assert.True(Find<StackPanel>(view, "LocalSetupPanel").IsVisible);
        Assert.True(Find<StackPanel>(view, "LocalHardwarePanel").IsVisible);
        Assert.True(Find<Button>(view, "LocalSetupDeployButton").IsVisible);
        Assert.True(Find<Button>(view, "LocalSetupBackButton").IsVisible);
        Assert.False(Find<Button>(view, "LocalSetupRecheckButton").IsVisible);
        Assert.False(Find<Button>(view, "LocalSetupCancelButton").IsVisible);
        Assert.False(Find<Button>(view, "LocalSetupRetryButton").IsVisible);
        Assert.False(Find<StackPanel>(view, "LocalProgressPanel").IsVisible);

        await host.Vm.SettingsVM.DeployLocalCommand.Execute().FirstAsync();
        Dispatcher.UIThread.RunJobs();

        // 验证失败：失败原因用错误色，重试与返回可见，硬件摘要与部署入口收起
        Assert.True(host.Vm.SettingsVM.IsLocalFailed);
        var status = Find<TextBlock>(view, "LocalSetupStatusTextBlock");
        Assert.Contains("error", status.Classes);
        Assert.False(string.IsNullOrEmpty(status.Text));
        Assert.True(Find<Button>(view, "LocalSetupRetryButton").IsVisible);
        Assert.True(Find<Button>(view, "LocalSetupBackButton").IsVisible);
        Assert.False(Find<StackPanel>(view, "LocalHardwarePanel").IsVisible);
        Assert.False(Find<Button>(view, "LocalSetupDeployButton").IsVisible);
        Assert.False(Find<StackPanel>(view, "LocalProgressPanel").IsVisible);

        await host.Vm.SettingsVM.BackLocalSetupCommand.Execute().FirstAsync();
        Dispatcher.UIThread.RunJobs();

        // 返回：回到两个入口并列的空闲态
        Assert.False(Find<StackPanel>(view, "LocalSetupPanel").IsVisible);
        Assert.True(Find<StackPanel>(view, "AiSetupEntryRow").IsVisible);
    }

    [AvaloniaFact]
    public async Task LocalRoute_InstalledIdle_OffersRecheckAndContinuingDownload()
    {
        using var host = new TestHost();
        var view = host.View;
        await host.LoadAsync();
        host.Vm.SettingsVM.OllamaLocalSetup = new AiSetupLocalTests.FakeLocalSetup
        {
            Report = AiSetupLocalTests.FakeLocalSetup.InstalledIdle(),
        };

        await host.Vm.SettingsVM.StartLocalSetupCommand.Execute().FirstAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.True(Find<Button>(view, "LocalSetupRecheckButton").IsVisible);
        Assert.True(Find<Button>(view, "LocalSetupDeployButton").IsVisible);
        Assert.Equal("继续下载", Find<Button>(view, "LocalSetupDeployButton").Content);
    }

    [AvaloniaFact]
    public async Task LocalRoute_OffersTheProxyCheckBox_OnlyWhenASystemProxyIsDetected_AndBindsBothWays()
    {
        using var host = new TestHost();
        var view = host.View;
        await host.LoadAsync();
        var setup = new AiSetupLocalTests.FakeLocalSetup { Report = AiSetupLocalTests.FakeLocalSetup.Absent() };
        host.Vm.SettingsVM.OllamaLocalSetup = setup;
        await host.Vm.SettingsVM.StartLocalSetupCommand.Execute().FirstAsync();
        Dispatcher.UIThread.RunJobs();

        // 没有代理软件的机器：没有这个勾选项
        var checkBox = Find<CheckBox>(view, "LocalUseProxyCheckBox");
        Assert.False(checkBox.IsVisible);

        setup.Report = AiSetupLocalTests.FakeLocalSetup.AbsentWithProxy();
        await host.Vm.SettingsVM.RecheckLocalCommand.Execute().FirstAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.True(checkBox.IsVisible);
        // 默认不勾：走不走代理由用户决定
        Assert.False(checkBox.IsChecked);
        // 用户在界面上勾（真实点击内部走的就是这一步）：要能写回状态机，单向绑定的话勾了等于没勾
        checkBox.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Dispatcher.UIThread.RunJobs();
        Assert.True(host.Vm.SettingsVM.LocalPullThroughProxy);
        // 状态机改了，界面跟着变
        host.Vm.SettingsVM.LocalPullThroughProxy = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(checkBox.IsChecked);
    }

    // 进度来自后台线程，界面状态必须回到界面线程再改：这里把界面调度器换成真正的界面调度器，
    // 上报后泵一轮消息再读控件
    [AvaloniaFact]
    public async Task LocalRoute_Deploying_ShowsProgress_BoundToTheReportedPercent()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = AvaloniaScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            await vm.SettingsVM.LoadAsync();
            vm.SettingsVM.OllamaLocalSetup = new AiSetupLocalTests.FakeLocalSetup
            {
                OnDeploy = async (progress, _) =>
                {
                    progress.Report(new LocalDeployProgress(LocalDeployStage.DownloadRuntime, 0.25, "1.5 MB/s · 剩余约 6 分钟"));
                    await release.Task;
                    return AiSetupLocalTests.FakeLocalSetup.ManagedResult();
                },
            };
            await vm.SettingsVM.StartLocalSetupCommand.Execute().FirstAsync();
            Dispatcher.UIThread.RunJobs();

            // Execute() 返回的是可观察的执行过程：包成任务，方便给它加超时
            var deploying = CompletionAsync(vm.SettingsVM.DeployLocalCommand.Execute());
            var bar = Find<ProgressBar>(view, "LocalSetupProgressBar");
            // 进度从后台线程上报，回到界面线程才改属性，属性再经绑定落到控件——每一步都可能晚一拍，
            // 等进度条真的显示出上报的值再断言
            await SettleUntilAsync(() => bar.Value == 25);

            Assert.True(vm.SettingsVM.IsLocalDeploying);
            Assert.True(Find<StackPanel>(view, "LocalProgressPanel").IsVisible);
            Assert.True(Find<Button>(view, "LocalSetupCancelButton").IsVisible);
            Assert.False(Find<Button>(view, "LocalSetupBackButton").IsVisible);
            Assert.False(Find<Button>(view, "LocalSetupDeployButton").IsVisible);
            Assert.Equal(25, bar.Value);
            Assert.False(bar.IsIndeterminate);
            Assert.Equal("正在下载本地运行时…", Find<TextBlock>(view, "LocalProgressTextBlock").Text);
            Assert.Equal("1.5 MB/s · 剩余约 6 分钟", Find<TextBlock>(view, "LocalProgressDetailTextBlock").Text);

            // 用户点取消：进行中面板收起，回到检测完成的状态
            await vm.SettingsVM.CancelLocalSetupCommand.Execute().FirstAsync();
            release.TrySetResult();
            await deploying.WaitAsync(TimeSpan.FromSeconds(10));
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.SettingsVM.IsLocalReady);
            Assert.False(Find<StackPanel>(view, "LocalProgressPanel").IsVisible);
            Assert.True(Find<Button>(view, "LocalSetupDeployButton").IsVisible);
        }
        finally
        {
            release.TrySetResult();
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public async Task LocalRuntimeRow_AppearsOnceInstalled_AndDeleteNeedsTwoClicks()
    {
        var originalTimeout = SettingsViewModel.LocalRemoveArmTimeout;
        SettingsViewModel.LocalRemoveArmTimeout = TimeSpan.FromMilliseconds(150);
        try
        {
            using var host = new TestHost();
            var view = host.View;
            await host.LoadAsync();
            host.Vm.SettingsVM.OllamaLocalSetup = new AiSetupLocalTests.FakeLocalSetup { Installed = true };
            await host.Vm.SettingsVM.RefreshLocalRuntimeInfoAsync();
            Dispatcher.UIThread.RunJobs();

            var row = Find<StackPanel>(view, "LocalRuntimeRow");
            var remove = Find<Button>(view, "LocalRuntimeRemoveButton");
            Assert.True(row.IsVisible);
            Assert.Equal("删除…", remove.Content);
            Assert.DoesNotContain("local-remove-armed", remove.Classes);

            // 第一次点击只武装：文案变成确认，并点出错误色
            await host.Vm.SettingsVM.RemoveLocalRuntimeCommand.Execute().FirstAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("确认删除（不可恢复）", remove.Content);
            Assert.Contains("local-remove-armed", remove.Classes);

            // 限时内没有第二次点击：自动解除武装
            for (var i = 0; i < 100 && host.Vm.SettingsVM.LocalRemoveArmed; i++)
                await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("local-remove-armed", remove.Classes);
            Assert.Equal("删除…", remove.Content);
        }
        finally
        {
            SettingsViewModel.LocalRemoveArmTimeout = originalTimeout;
        }
    }
}
