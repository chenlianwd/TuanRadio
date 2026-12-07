using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using AIRadio.Desktop.ViewModels;

namespace AIRadio.Desktop.Views;

public partial class SettingsView : UserControl
{
    private Window? _hostWindow;
    private bool _readingCloudSetupClipboard;

    public SettingsView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 「一键领取」靠窗口激活读剪贴板：用户在浏览器复制 Key 后切回本窗口时触发一次
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            _hostWindow = window;
            window.Activated += OnHostWindowActivated;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_hostWindow != null)
        {
            _hostWindow.Activated -= OnHostWindowActivated;
            _hostWindow = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHostWindowActivated(object? sender, EventArgs e)
    {
        // SettingsView 常驻主窗口视觉树（关闭设置弹层只改外层可见性）：
        // 仅在设置页实际可见时响应窗口激活，避免关闭设置后仍在后台读剪贴板
        if (!IsEffectivelyVisible)
            return;
        _ = ReadClipboardForCloudSetupAsync();
    }

    private async void OnCloudSetupReadClipboardClick(object? sender, RoutedEventArgs e)
        => await ReadClipboardForCloudSetupAsync();

    /// <summary>
    /// 把剪贴板文本交给向导。只有向导处于等待态、且文本形态像 API Key 时才会有后续动作，
    /// 其他内容不保存也不记录；剪贴板不可用（无界面环境、被别的进程占用）时静默跳过。
    /// </summary>
    internal async Task ReadClipboardForCloudSetupAsync()
    {
        if (_readingCloudSetupClipboard)
            return;
        if (DataContext is not SettingsViewModel { IsWaitingForCloudKey: true })
            return;

        _readingCloudSetupClipboard = true;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null)
                return;
            // TryGet：剪贴板被占用或没有文本时返回 null，不抛异常
            var text = await clipboard.TryGetTextAsync();
            if (DataContext is SettingsViewModel vm)
                await vm.TryCompleteCloudSetupFromClipboardAsync(text);
        }
        catch (Exception ex) { Serilog.Log.Debug(ex, "Could not read clipboard for AI setup"); }
        finally { _readingCloudSetupClipboard = false; }
    }

    private void OnModelPickerItemClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm &&
            sender is Control { DataContext: LlmModelOption option })
        {
            vm.SelectModel(option.ModelId);
            if (ModelPickerButton.Flyout is { } flyout)
                Avalonia.Threading.Dispatcher.UIThread.Post(flyout.Hide);
        }
    }

    private async void OnMusicProviderToggle(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is SettingsViewModel vm &&
                sender is ToggleSwitch { DataContext: MusicProviderOption option } toggle)
            {
                // Click 与 TwoWay 源更新的先后顺序不应决定持久化结果。
                option.Enabled = toggle.IsChecked == true;
                await vm.ApplyMusicProviderOptionsAsync();
            }
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Could not save music source selection"); }
    }

    private async void OnMusicProviderUp(object? sender, RoutedEventArgs e)
        => await MoveMusicProviderAsync(sender, -1);

    private async void OnMusicProviderDown(object? sender, RoutedEventArgs e)
        => await MoveMusicProviderAsync(sender, 1);

    private async System.Threading.Tasks.Task MoveMusicProviderAsync(object? sender, int direction)
    {
        try
        {
            if (DataContext is SettingsViewModel vm &&
                sender is Control { DataContext: MusicProviderOption option })
                await vm.MoveMusicProviderAsync(option.Id, direction);
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Could not save music source priority"); }
    }

    private async void OnChooseIdleAvatarClick(object? sender, RoutedEventArgs e)
        => await PickCustomAvatarAsync("idle");

    private async void OnChooseSpeakingAvatarClick(object? sender, RoutedEventArgs e)
        => await PickCustomAvatarAsync("speaking");

    private async void OnChooseBlinkAvatarClick(object? sender, RoutedEventArgs e)
        => await PickCustomAvatarAsync("blink");

    private async void OnCopySpeakingPromptClick(object? sender, RoutedEventArgs e)
        => await CopyAvatarFramePromptAsync("speaking");

    private async void OnCopyBlinkPromptClick(object? sender, RoutedEventArgs e)
        => await CopyAvatarFramePromptAsync("blink");

    private async System.Threading.Tasks.Task CopyAvatarFramePromptAsync(string slot)
    {
        try
        {
            if (DataContext is not SettingsViewModel vm)
                return;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null)
                return;

            var prompt = SettingsViewModel.GetAvatarFrameGenerationPrompt(slot);
            await clipboard.SetTextAsync(prompt);
            vm.NotifyAvatarPromptCopied(slot);
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Could not copy avatar prompt to clipboard"); }
    }

    private async System.Threading.Tasks.Task PickCustomAvatarAsync(string slot)
    {
        try
        {
            if (DataContext is not SettingsViewModel vm)
                return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null)
                return;

            var path = await FilePickerHelper.PickImageFileAsync(topLevel);
            if (!string.IsNullOrWhiteSpace(path))
                vm.ApplyCustomAvatarImage(slot, path);
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Could not pick avatar image"); }
    }

    private async void OnBrowseRefAudioClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not SettingsViewModel vm)
                return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null)
                return;

            var path = await FilePickerHelper.PickReferenceAudioFileAsync(topLevel);
            if (!string.IsNullOrWhiteSpace(path))
                vm.CharacterTtsRefAudioPath = path;
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Could not pick TTS reference audio"); }
    }

    private async void OnImportCharacterCardClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not SettingsViewModel vm)
                return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null)
                return;

            var path = await FilePickerHelper.PickCharacterCardToImportAsync(topLevel);
            if (!string.IsNullOrWhiteSpace(path))
                vm.ImportCharacterCard(path);
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Could not import character card"); }
    }

    private async void OnExportCharacterCardClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not SettingsViewModel vm)
                return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null)
                return;

            var suggested = vm.SelectedCharacter?.DisplayName ?? "custom-dj";
            var path = await FilePickerHelper.PickCharacterCardExportPathAsync(topLevel, suggested);
            if (!string.IsNullOrWhiteSpace(path))
                vm.ExportCharacterCard(path);
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Could not export character card"); }
    }
}
