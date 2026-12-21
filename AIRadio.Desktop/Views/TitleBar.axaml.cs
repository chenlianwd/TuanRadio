using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AIRadio.Desktop.Views;

/// <summary>窗口标题栏。窗口 chrome（拖拽/双击最大化/min/close）通过 (Window)VisualRoot 访问宿主。</summary>
public partial class TitleBar : UserControl
{
    public TitleBar()
    {
        InitializeComponent();
        // Flyout 不是控件，开合事件在 XAML 里挂不上，只能在这里订阅
        var updateFlyout = (FlyoutBase)UpdateButton.Flyout!;
        updateFlyout.Opened += OnUpdateFlyoutOpened;
        updateFlyout.Closed += OnUpdateFlyoutClosed;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 标题栏内的按钮点击会冒泡到这里，拖动只应在非按钮区域启动
        if (InteractionGuards.IsOverButton(e.Source))
            return;

        if (VisualRoot is Window w && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            try { w.BeginMoveDrag(e); }
            catch { /* 平台在部分状态下可能拒绝拖动 */ }
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (InteractionGuards.IsOverButton(e.Source))
            return;

        if (VisualRoot is Window w)
            w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnMinimizeClicked(object? sender, RoutedEventArgs e)
    {
        if (VisualRoot is Window w)
            w.WindowState = WindowState.Minimized;
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e)
    {
        if (VisualRoot is Window w)
            w.Close();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // 标题栏隐藏（切到简洁模式）时卡片跟着收起：弹层不会自己关。只收起，不清除新版提醒
        if (change.Property == IsVisibleProperty && change.NewValue is false)
            UpdateButton.Flyout?.Hide();
    }

    // 更新卡片的开关只通知状态：点开可能顺带发起一次手动检查，收起什么都不做。
    // 外层按钮没有 Command，下载与重启只走卡片里的明确操作。
    private void OnUpdateFlyoutOpened(object? sender, EventArgs e)
    {
        if (DataContext is ViewModels.MainWindowViewModel vm)
            vm.SettingsVM.NotifyUpdateDetailsOpened();
    }

    private void OnUpdateFlyoutClosed(object? sender, EventArgs e)
    {
        if (DataContext is ViewModels.MainWindowViewModel vm)
            vm.SettingsVM.NotifyUpdateDetailsClosed();
    }

    // 「关闭」与「稍后再说」都只是收起。在 Click 里同步 Hide 会让同一个按钮上的 Command 失效
    // （见 SleepTimerFlyoutTests 的回归说明），所以这两个按钮只挂 Click、不挂 Command。
    private void OnUpdateCardDismissClicked(object? sender, RoutedEventArgs e) => UpdateButton.Flyout?.Hide();
}
