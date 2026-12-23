using System;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 设置页五个标签共用一个滚动容器（只切可见页）：切页要回到目标页顶部，
// 不能沿用前一页的滚动位置（2026-12-19 验收：收听画像向下滚过后切到 AI 服务，新页顶部被截掉）。
public class SettingsPageScrollResetTests
{
    // 画像归纳写得很长，收听画像页才稳定高过视口（没有画像内容时它不到一屏，滚不动）
    private static readonly string LongDigest = string.Concat(Enumerable.Repeat("测试归纳。", 400));

    private static void ShowProfileCard(SettingsViewModel vm)
    {
        vm.ProfileHasCard = true;
        vm.ProfileHasDigest = true;
        vm.ProfileDigestText = LongDigest;
    }

    [AvaloniaFact]
    public void SwitchingNav_ScrollsTargetPageToTop()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var theme = new FluentTheme();
        var app = Application.Current!;
        app.Styles.Add(theme);
        try
        {
            // 设置页单独放进一个矮窗口：五页都比视口高、都滚得动，切页前后的滚动位置才有可比性
            ShowProfileCard(vm.SettingsVM);
            var view = new SettingsView { DataContext = vm.SettingsVM };
            window = new Window { Content = view, Width = 800, Height = 220 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var scroller = view.FindControl<ScrollViewer>("PagesScroller")
                ?? throw new InvalidOperationException("PagesScroller not found");

            var pageHeights = new double[5];
            for (var i = 0; i < pageHeights.Length; i++)
            {
                vm.SettingsVM.TabIndex = i;
                Dispatcher.UIThread.RunJobs();
                pageHeights[i] = scroller.Extent.Height;
            }
            Assert.True(pageHeights.All(height => height > scroller.Viewport.Height),
                $"有页面没有高过视口、滚不动：各页高度 {string.Join("/", pageHeights)}，视口 {scroller.Viewport.Height}");

            void ScrollCurrentPageDown()
            {
                scroller.Offset = new Vector(0, scroller.Extent.Height);
                Dispatcher.UIThread.RunJobs();
                Assert.True(scroller.Offset.Y > 0);
            }

            // 验收场景：收听画像向下滚，再切到 AI 服务——直接看到新页顶部
            vm.SettingsVM.TabIndex = 4;
            Dispatcher.UIThread.RunJobs();
            ScrollCurrentPageDown();
            vm.SettingsVM.ShowAiTabCommand.Execute().Subscribe();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, scroller.Offset.Y);

            // 来回切换：从任一页滚下去再切走，目标页都从顶部开始（五页都当过来源与目标）
            foreach (var (from, to) in new[] { (0, 4), (4, 1), (1, 3), (3, 2), (2, 0), (0, 2), (2, 4) })
            {
                vm.SettingsVM.TabIndex = from;
                Dispatcher.UIThread.RunJobs();
                ScrollCurrentPageDown();

                vm.SettingsVM.TabIndex = to;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, scroller.Offset.Y);
            }
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void SwitchingNav_InsideMainWindow_ScrollsTargetPageToTop()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var theme = new FluentTheme();
        var app = Application.Current!;
        app.Styles.Add(theme);
        try
        {
            // 线上的接法：设置页挂在主窗口里，DataContext 经绑定送达
            window = new MainWindow { DataContext = vm, Width = 800, Height = 720, IsExplicitExit = true };
            window.Show();
            vm.IsSettingsOpen = true;
            Dispatcher.UIThread.RunJobs();

            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var scroller = view.FindControl<ScrollViewer>("PagesScroller")
                ?? throw new InvalidOperationException("PagesScroller not found");

            // 打开设置会重算画像卡片（没有画像服务时收起）：之后再把卡片摆出来，收听画像页才滚得动
            ShowProfileCard(vm.SettingsVM);

            foreach (var (from, to) in new[] { (4, 0), (2, 1), (3, 2), (2, 4) })
            {
                vm.SettingsVM.TabIndex = from;
                Dispatcher.UIThread.RunJobs();
                scroller.Offset = new Vector(0, scroller.Extent.Height);
                Dispatcher.UIThread.RunJobs();
                Assert.True(scroller.Offset.Y > 0,
                    $"第 {from} 页没有高过视口、滚不动（{scroller.Extent.Height} / {scroller.Viewport.Height}）");

                vm.SettingsVM.TabIndex = to;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, scroller.Offset.Y);
            }
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
