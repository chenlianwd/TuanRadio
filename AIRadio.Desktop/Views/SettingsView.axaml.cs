using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AIRadio.Desktop.ViewModels;
using ReactiveUI;

namespace AIRadio.Desktop.Views;

public partial class SettingsView : UserControl
{
    private static readonly DataFormat<string> MusicProviderDragFormat =
        DataFormat.CreateStringApplicationFormat("AIRadio-Settings-MusicProviderIndex");
    private const double ProviderDragThreshold = 4;

    private Window? _hostWindow;
    private bool _readingCloudSetupClipboard;
    private Point? _providerDragOrigin;
    private bool _providerDragStarted;
    private int _providerDragOldIndex = -1;
    private Border? _providerDragRow;
    private IDisposable? _tabIndexSub;

    public SettingsView()
    {
        InitializeComponent();
        MusicAccountsHost.Children.Add(new LegacyMusicCleanupPanel(
            () => (DataContext as SettingsViewModel)?.AccountStorage,
            () => (DataContext as SettingsViewModel)?.AccountPaths));

        MusicProvidersHost.AddHandler(InputElement.PointerPressedEvent, OnMusicProviderPointerPressed, RoutingStrategies.Tunnel);
        MusicProvidersHost.AddHandler(InputElement.PointerMovedEvent, OnMusicProviderPointerMoved, RoutingStrategies.Tunnel);
        MusicProvidersHost.AddHandler(InputElement.PointerReleasedEvent, OnMusicProviderPointerReleased, RoutingStrategies.Tunnel);
        DragDrop.AddDragOverHandler(MusicProvidersHost, OnMusicProviderDragOver);
        DragDrop.AddDragLeaveHandler(MusicProvidersHost, OnMusicProviderDragLeave);
        DragDrop.AddDropHandler(MusicProvidersHost, OnMusicProviderDrop);

        DataContextChanged += (_, _) => BindPageIndexSubscription();
    }

    /// <summary>五页共用一个滚动容器：切页就滚回顶部，不把前一页的滚动位置带给下一页。</summary>
    private void BindPageIndexSubscription()
    {
        _tabIndexSub?.Dispose();
        _tabIndexSub = null;
        PluginLibraryHost.Children.Clear();
        PluginLibraryHost.IsVisible = false;

        if (DataContext is not SettingsViewModel vm)
            return;

        if (vm.PluginBroker is { } broker && vm.PluginAudio is { } audio &&
            (broker.PluginManager != null || broker.Plugins.Count > 0))
        {
            if (broker.PluginManager != null)
                PluginLibraryHost.Children.Add(new PluginManagementPanel(broker.PluginManager));
            PluginLibraryHost.Children.Add(new MusicPluginPanel(broker, audio));
            PluginLibraryHost.IsVisible = true;
        }
        _tabIndexSub = vm.WhenAnyValue(x => x.TabIndex)
            .Subscribe(_ => PagesScroller.Offset = default);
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
        ResetProviderDragState();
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

    // ==== 音源优先级拖拽排序 ====

    internal readonly record struct ProviderDropTarget(int RawInsertIndex, int TargetIndex, double IndicatorY);

    private void OnMusicProviderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ResetProviderDragState();
        if (!e.GetCurrentPoint(MusicProvidersHost).Properties.IsLeftButtonPressed)
            return;
        if (e.Source is not Visual source) return;
        // 开关与按钮点击不作为拖拽起点（includeSelf 防命中控件自身边距时漏判）
        if (source.FindAncestorOfType<ToggleSwitch>(includeSelf: true) != null ||
            source.FindAncestorOfType<Button>(includeSelf: true) != null)
            return;
        if (DataContext is not SettingsViewModel vm || vm.MusicProviders.Count < 2)
            return;

        var row = FindProviderRowBorder(source);
        if (row == null) return;
        var index = ResolveProviderRowIndex(row, vm);
        if (index < 0) return;

        _providerDragOldIndex = index;
        _providerDragOrigin = e.GetPosition(MusicProvidersHost);
        _providerDragRow = row;
    }

    private void OnMusicProviderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // 松手即清起点：无按键态的悬停移动不得发起拖拽
        ResetProviderDragState();
    }

    private async void OnMusicProviderPointerMoved(object? sender, PointerEventArgs e)
    {
        try
        {
            if (_providerDragOrigin is not { } origin || _providerDragStarted) return;
            if (_providerDragOldIndex < 0) return;
            if (!e.GetCurrentPoint(MusicProvidersHost).Properties.IsLeftButtonPressed)
            {
                ResetProviderDragState();
                return;
            }

            var position = e.GetPosition(MusicProvidersHost);
            if (Math.Abs(position.X - origin.X) < ProviderDragThreshold &&
                Math.Abs(position.Y - origin.Y) < ProviderDragThreshold)
                return;

            _providerDragStarted = true;
            _providerDragRow?.Classes.Add("dragging");

            var item = new DataTransferItem();
            item.Set(MusicProviderDragFormat, _providerDragOldIndex.ToString(CultureInfo.InvariantCulture));
            var transfer = new DataTransfer();
            transfer.Add(item);
            await DragDrop.DoDragDropAsync(e, transfer, DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Music provider drag failed");
        }
        finally
        {
            ResetProviderDragState();
        }
    }

    private void OnMusicProviderDragOver(object? sender, DragEventArgs e)
    {
        if (TryGetProviderDragIndex(e.DataTransfer, out var oldIndex) &&
            DataContext is SettingsViewModel vm &&
            vm.MusicProviders.Count >= 2 &&
            oldIndex >= 0 && oldIndex < vm.MusicProviders.Count)
        {
            e.DragEffects = DragDropEffects.Move;
            var rows = CollectMusicProviderRows();
            var target = ComputeMusicProviderDropTarget(
                rows, e.GetPosition(MusicProvidersHost).Y, oldIndex, vm.MusicProviders.Count);
            if (target.TargetIndex != oldIndex)
            {
                var indicatorHeight = MusicProviderDropIndicator.Height > 0 ? MusicProviderDropIndicator.Height : 2;
                var hostHeight = MusicProvidersHost.Bounds.Height > 0
                    ? MusicProvidersHost.Bounds.Height
                    : (rows.Count > 0 ? rows[^1].Top + rows[^1].Height : 0);
                var maxTop = Math.Max(0, hostHeight - indicatorHeight);
                var top = Math.Clamp(target.IndicatorY - indicatorHeight / 2.0, 0, maxTop);
                MusicProviderDropIndicator.Margin = new Thickness(4, top, 4, 0);
                MusicProviderDropIndicator.IsVisible = true;
            }
            else
            {
                MusicProviderDropIndicator.IsVisible = false;
            }
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            MusicProviderDropIndicator.IsVisible = false;
        }
        e.Handled = true;
    }

    private void OnMusicProviderDragLeave(object? sender, DragEventArgs e)
    {
        MusicProviderDropIndicator.IsVisible = false;
    }

    private async void OnMusicProviderDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        MusicProviderDropIndicator.IsVisible = false;
        try
        {
            if (DataContext is not SettingsViewModel vm || vm.MusicProviders.Count < 2) return;
            if (!TryGetProviderDragIndex(e.DataTransfer, out var oldIndex) ||
                oldIndex < 0 || oldIndex >= vm.MusicProviders.Count)
                return;

            var rows = CollectMusicProviderRows();
            var target = ComputeMusicProviderDropTarget(
                rows, e.GetPosition(MusicProvidersHost).Y, oldIndex, vm.MusicProviders.Count);
            if (target.TargetIndex != oldIndex)
                await vm.ReorderMusicProviderAsync(oldIndex, target.TargetIndex);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not save music source priority");
        }
    }

    private void ResetProviderDragState()
    {
        _providerDragRow?.Classes.Remove("dragging");
        _providerDragRow = null;
        _providerDragOrigin = null;
        _providerDragStarted = false;
        _providerDragOldIndex = -1;
        MusicProviderDropIndicator.IsVisible = false;
    }

    private static Border? FindProviderRowBorder(Visual source)
    {
        for (Visual? current = source; current != null; current = current.GetVisualParent())
        {
            if (current is Border border && border.Classes.Contains("provider-row"))
                return border;
        }
        return null;
    }

    private int ResolveProviderRowIndex(Border row, SettingsViewModel vm)
    {
        for (Visual? current = row; current != null && !ReferenceEquals(current, MusicProvidersList); current = current.GetVisualParent())
        {
            if (current is Control control)
            {
                var idx = MusicProvidersList.IndexFromContainer(control);
                if (idx >= 0) return idx;
            }
        }
        if (row.DataContext is MusicProviderOption option)
            return vm.MusicProviders.FindIndex(item => item.Id.Equals(option.Id, StringComparison.OrdinalIgnoreCase));
        return -1;
    }

    private List<(int Index, double Top, double Height)> CollectMusicProviderRows()
    {
        var rows = new List<(int Index, double Top, double Height)>();
        foreach (var container in MusicProvidersList.GetRealizedContainers())
        {
            var index = MusicProvidersList.IndexFromContainer(container);
            if (index < 0) continue;
            var topLeft = container.TranslatePoint(new Point(0, 0), MusicProvidersHost);
            if (topLeft is not { } point) continue;
            rows.Add((index, point.Y, container.Bounds.Height));
        }
        rows.Sort((a, b) => a.Index.CompareTo(b.Index));
        return rows;
    }

    private static bool TryGetProviderDragIndex(IDataTransfer transfer, out int index)
    {
        index = -1;
        foreach (var item in transfer.Items)
        {
            if (item.TryGetRaw(MusicProviderDragFormat) is string value &&
                int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                index = parsed;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 根据落点 Y 坐标计算插入槽位、移除源项后的目标索引与插入横线 Y 坐标（纯函数供直测）。
    /// </summary>
    internal static ProviderDropTarget ComputeMusicProviderDropTarget(
        IReadOnlyList<(int Index, double Top, double Height)> rows,
        double y,
        int oldIndex,
        int totalCount)
    {
        if (rows.Count == 0 || totalCount <= 0)
            return new ProviderDropTarget(0, Math.Clamp(oldIndex, 0, Math.Max(0, totalCount - 1)), 0);

        var rawInsertIndex = totalCount;
        double indicatorY = rows[^1].Top + rows[^1].Height;
        foreach (var (index, top, height) in rows)
        {
            if (y < top + height / 2.0)
            {
                rawInsertIndex = index;
                indicatorY = top;
                break;
            }
        }

        var targetIndex = rawInsertIndex - (oldIndex < rawInsertIndex ? 1 : 0);
        targetIndex = Math.Clamp(targetIndex, 0, totalCount - 1);
        return new ProviderDropTarget(rawInsertIndex, targetIndex, indicatorY);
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
