using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using AIRadio.Desktop.ViewModels;

namespace AIRadio.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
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
