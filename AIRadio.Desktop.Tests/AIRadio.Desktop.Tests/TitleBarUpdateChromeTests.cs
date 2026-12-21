using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 标题栏更新入口的周边（无头界面）：卡片的外观与落点、语言切换、键盘焦点环、收起的途径、
// 点入口不触发窗口手势、设置页的开关，以及重启后恢复的提示。
public sealed class TitleBarUpdateChromeTests
{
    [AvaloniaFact]
    public void Card_UsesTheSharedFlyoutLook_AndOpensBelowTheButtonInsideTheWindow()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.Service.EnqueueInstalledUpdate("1.7.0");
        host.OpenCardByClicking();

        // 弹层在另一棵视觉树里：外观要确实落得到它身上，与睡眠定时、Web 遥控两个弹层同一套底与描边
        var presenter = host.CardPresenter;
        Assert.Contains("update-flyout", presenter.Classes);
        Assert.Equal(10, presenter.CornerRadius.TopLeft);
        Assert.Equal(host.ColorOf("C_FC0E0E15"), TitleBarUpdateTestHost.BrushColor(presenter.Background));
        Assert.Equal(host.ColorOf("C_667B7898"), TitleBarUpdateTestHost.BrushColor(presenter.BorderBrush));

        var primary = host.PrimaryButton;
        Assert.Equal(host.AccentColor, TitleBarUpdateTestHost.BrushColor(primary.Background));
        Assert.Equal(6, primary.CornerRadius.TopLeft);
        Assert.Equal(host.ColorOf("C_FF07070B"), TitleBarUpdateTestHost.BrushColor(primary.Foreground));
        var later = host.LaterButton;
        Assert.Equal(6, later.CornerRadius.TopLeft);
        Assert.Equal(host.ColorOf("C_667B7898"), TitleBarUpdateTestHost.BrushColor(later.BorderBrush));

        AssertOpensBelowTheButtonInsideTheWindow(host);

        // 窗口收到最窄（最小宽度 700）时再展开一次：卡片仍整张落在窗口里（展开中的卡片不会跟着窗口重排）
        host.ClickCardButton(host.LaterButton);
        host.Window.Width = 700;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(700d, host.Window.Bounds.Width);
        host.OpenCardByClicking();
        AssertOpensBelowTheButtonInsideTheWindow(host);
    }

    [AvaloniaFact]
    public void LanguageSwitch_RetitlesTitleBarAndCardInPlace()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.Service.EnqueueInstalledUpdate("1.7.0");
        host.OpenCardByClicking();
        var english = AppLanguage.GetStringTable("en");

        host.SwitchLanguage("en");

        Assert.Equal("Update", host.TitleBarControl<TextBlock>("UpdateButtonText").Text);
        Assert.Equal("New version v1.7.0 available — click to view", ToolTip.GetTip(host.UpdateButton));
        Assert.Equal("New version v1.7.0 available — click to view", AutomationProperties.GetName(host.UpdateButton));
        Assert.Contains(english["S_UpdateTitle"], host.CardTexts);
        Assert.Contains(english["S_UpdateLater"], host.CardTexts);
        Assert.Contains(english["S_UpdateFullChangelog"], host.CardTexts);
        Assert.Equal("Download & update", host.PrimaryButton.Content);
        Assert.Contains("New version v1.7.0 available for in-app update", host.CardTexts);

        host.SwitchLanguage("zh");

        Assert.Equal("更新", host.TitleBarControl<TextBlock>("UpdateButtonText").Text);
        Assert.Contains(AppLanguage.Get("S_UpdateTitle"), host.CardTexts);
        Assert.Equal("下载并更新", host.PrimaryButton.Content);
    }

    [AvaloniaFact]
    public void KeyboardFocus_ShowsTheFocusRing_OnTheUpdateButton()
    {
        using var host = TitleBarUpdateTestHost.Create();
        var ring = host.TitleBarControl<Border>("UpdateFocusRing");
        Assert.False(ring.IsVisible);

        // 一路按 Tab 能走到更新入口；键盘到的焦点画出焦点环
        var reached = false;
        for (var i = 0; i < 20 && !reached; i++)
        {
            host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            reached = host.UpdateButton.IsFocused;
        }

        Assert.True(reached, "按 Tab 走不到更新入口");
        Assert.True(ring.IsVisible);

        // 焦点离开后环消失
        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(host.UpdateButton.IsFocused);
        Assert.False(ring.IsVisible);

        // 用指针点出来的焦点不画环：鼠标用户不需要它
        host.UpdateButton.Focus(NavigationMethod.Pointer);
        Dispatcher.UIThread.RunJobs();
        Assert.True(host.UpdateButton.IsFocused);
        Assert.False(ring.IsVisible);
    }

    [AvaloniaFact]
    public void Esc_ClickOutside_CloseButtonAndCompactMode_CloseTheCard_KeepTheHint()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.Service.EnqueueInstalledUpdate("1.7.0");

        host.OpenCardByClicking();
        host.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(host.Flyout.IsOpen);

        host.OpenCardByClicking();
        host.ClickAt(new Point(300, 15));
        Assert.False(host.Flyout.IsOpen);

        host.OpenCardByClicking();
        host.ClickCardButton(host.TitleBarControl<Button>("UpdateCardCloseButton"));
        Assert.False(host.Flyout.IsOpen);

        host.OpenCardByClicking();
        host.Vm.IsCompactMode = true;
        Dispatcher.UIThread.RunJobs();
        Assert.False(host.Flyout.IsOpen);
        Assert.False(host.TitleBar.IsVisible);
        host.Vm.IsCompactMode = false;
        Dispatcher.UIThread.RunJobs();

        // 收起过这么多次：提示一直在，也没有重新检查过
        Assert.Equal(1, host.Service.CheckCalls);
        Assert.Equal(UpdateNoticeState.UpdateAvailable, host.Settings.UpdateState);
        Assert.Contains("has-update", host.UpdateButton.Classes);
        Assert.Equal("更新", host.TitleBarControl<TextBlock>("UpdateButtonText").Text);
    }

    [AvaloniaFact]
    public void PointerOnTheUpdateButton_DoesNotDragOrMaximizeTheWindow()
    {
        using var host = TitleBarUpdateTestHost.Create();

        // 对照：双击标题栏的空白处是最大化，说明无头环境里窗口手势确实走到了
        var titlePoint = host.TitleTextCenter;
        host.ClickAt(titlePoint);
        host.ClickAt(titlePoint);
        Assert.Equal(WindowState.Maximized, host.Window.WindowState);
        host.Window.WindowState = WindowState.Normal;
        Dispatcher.UIThread.RunJobs();

        // 双击更新入口：只是开合卡片，窗口状态不变
        host.Service.EnqueueInstalledUpdate("1.7.0");
        var center = host.UpdateButtonCenter;
        host.ClickAt(center);
        host.ClickAt(center);
        Assert.Equal(WindowState.Normal, host.Window.WindowState);
        Assert.Equal(1, host.Service.CheckCalls);
    }

    [AvaloniaFact]
    public void SettingsToggle_BindsBothWays_AndCarriesTheExplanation()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.ShowSettings();
        var settingsView = host.Window.GetVisualDescendants().OfType<SettingsView>().Single();
        var toggle = settingsView.FindControl<ToggleSwitch>("AutoCheckUpdatesToggle")!;
        Assert.True(toggle.IsChecked);
        var texts = settingsView.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains(AppLanguage.Get("S_AutoCheckUpdates"), texts);
        Assert.Contains(AppLanguage.Get("S_AutoCheckUpdatesHint"), texts);

        toggle.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(host.Settings.AutoCheckUpdates);

        host.Settings.AutoCheckUpdates = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(toggle.IsChecked);
    }

    [AvaloniaFact]
    public async Task RestoredHint_ShowsTheVerifyHint_AndRechecksOnlyWhenAllowed()
    {
        // 先成功检查一次，让记录落盘；后面两个窗口接着用同一个目录，相当于重启
        string dir;
        using (var first = TitleBarUpdateTestHost.Create())
        {
            first.Service.EnqueueInstalledUpdate("1.7.0");
            first.OpenCardByClicking();
            dir = first.Dir;
            await WaitForAsync(() => File.Exists(first.StateRecordPath));
        }

        // 自动检查关着：重启后恢复提示，但不联网，等用户点卡片里的「核实更新」
        using (var second = TitleBarUpdateTestHost.Create(dir))
        {
            second.Settings.AutoCheckUpdates = false;
            await second.Settings.StartUpdateAutoCheckAsync();
            Assert.Equal(UpdateNoticeState.UpdateAvailable, second.Settings.UpdateState);
            Assert.True(second.Settings.IsUpdateTargetUnverified);
            Assert.Contains("has-update", second.UpdateButton.Classes);

            second.OpenCardByClicking();
            Assert.Equal(0, second.Service.CheckCalls);
            Assert.Contains(AppLanguage.Get("S_UpdateVerifyHint"), second.CardTexts);
            Assert.Contains("上次检查发现新版本 v1.7.0，核实后即可在应用内更新", second.CardTexts);
            Assert.Equal("核实更新", second.PrimaryButton.Content);
            Assert.True(ReferenceEquals(second.PrimaryButton.Command, second.Settings.CheckForUpdatesCommand));

            second.Service.EnqueueInstalledUpdate("1.7.0");
            second.ClickCardButton(second.PrimaryButton);
            Assert.Equal(1, second.Service.CheckCalls);
            Assert.False(second.Settings.IsUpdateTargetUnverified);
            Assert.Equal("下载并更新", second.PrimaryButton.Content);
        }

        // 自动检查开着：重启后第一次展开卡片就先联网核实
        using (var third = TitleBarUpdateTestHost.Create(dir))
        {
            await third.Settings.StartUpdateAutoCheckAsync();
            Assert.True(third.Settings.IsUpdateTargetUnverified);
            third.Service.EnqueueInstalledUpdate("1.7.0");
            third.OpenCardByClicking();
            Assert.Equal(1, third.Service.CheckCalls);
            Assert.False(third.Settings.IsUpdateTargetUnverified);
            Assert.Equal("下载并更新", third.PrimaryButton.Content);
        }
    }

    private static void AssertOpensBelowTheButtonInsideTheWindow(TitleBarUpdateTestHost host)
    {
        var windowOrigin = host.Window.PointToScreen(default);
        var buttonBottomRight = host.UpdateButton.PointToScreen(
            new Point(host.UpdateButton.Bounds.Width, host.UpdateButton.Bounds.Height));
        var presenter = host.CardPresenter;
        var cardOrigin = presenter.PointToScreen(default);
        var cardWidth = presenter.Bounds.Width;

        Assert.True(cardOrigin.Y >= buttonBottomRight.Y, $"卡片跑到了按钮上方：卡片 {cardOrigin}，按钮下缘 {buttonBottomRight}");
        Assert.True(cardOrigin.X + cardWidth <= windowOrigin.X + host.Window.Bounds.Width, "卡片伸出了窗口右缘");
        Assert.True(cardOrigin.X >= windowOrigin.X, "卡片伸出了窗口左缘");
        // 卡片右缘与入口按钮的右缘对齐，向左展开
        Assert.InRange(cardOrigin.X + cardWidth - buttonBottomRight.X, -1.5, 1.5);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(condition(), "等待条件超时");
    }
}
