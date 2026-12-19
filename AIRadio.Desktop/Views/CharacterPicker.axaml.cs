using System;
using System.Linq;
using System.Reactive.Linq;
using AIRadio.Desktop.Converters;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;

namespace AIRadio.Desktop.Views;

public partial class CharacterPicker : UserControl
{
    private ItemsControl? _cardsControl;
    private IDisposable? _selectionSub;
    private IDisposable? _openSub;

    public CharacterPicker()
    {
        InitializeComponent();
        _cardsControl = this.FindControl<ItemsControl>("CharacterCardsItemsControl");
        DataContextChanged += (_, _) => RebindSelectionSync();
        ActualThemeVariantChanged += (_, _) => RefreshCardAccentBrushes();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DisposeSubscriptions();
    }

    private void RebindSelectionSync()
    {
        DisposeSubscriptions();
        if (DataContext is not MainWindowViewModel vm)
            return;

        _selectionSub = vm.WhenAnyValue(x => x.SelectedCharacter)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => ScheduleSyncCards());

        _openSub = vm.WhenAnyValue(x => x.IsCharacterPickerOpen)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(open =>
            {
                if (open)
                    ScheduleSyncCards();
            });
    }

    private void ScheduleSyncCards()
    {
        SyncSelectedCard();
        RefreshCardAccentBrushes();
        // 首次展开时 ItemsControl 子项可能在同一布局帧内才物化，顺延一次确保 .selected 与色档落到新生成按钮上
        Dispatcher.UIThread.Post(() =>
        {
            SyncSelectedCard();
            RefreshCardAccentBrushes();
        }, DispatcherPriority.Loaded);
    }

    // 名片可能在弹层打开后的调度回调之后才生成，也可能复用已有容器。
    private void OnCardDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Button card && DataContext is MainWindowViewModel vm)
            SetSelected(card, vm.SelectedCharacter?.Id);
    }

    private static void SetSelected(Button card, string? selectedId)
        => card.Classes.Set("selected", card.DataContext is CharacterProfile profile &&
            string.Equals(profile.Id, selectedId, StringComparison.OrdinalIgnoreCase));

    private void SyncSelectedCard()
    {
        if (_cardsControl == null || DataContext is not MainWindowViewModel vm || !vm.IsCharacterPickerOpen)
            return;

        var selectedId = vm.SelectedCharacter?.Id;
        foreach (var btn in _cardsControl.GetVisualDescendants().OfType<Button>())
        {
            if (!btn.Classes.Contains("dj-card"))
                continue;
            SetSelected(btn, selectedId);
        }
    }

    // 单值 IValueConverter 不会随运行期深/浅主题切换自动重算，按本控件 ActualThemeVariant 同步刷新 WCAG 色档
    private void RefreshCardAccentBrushes()
    {
        if (_cardsControl == null)
            return;

        var isLight = ActualThemeVariant == ThemeVariant.Light;
        foreach (var btn in _cardsControl.GetVisualDescendants().OfType<Button>())
        {
            if (!btn.Classes.Contains("dj-card") || btn.CommandParameter is not CharacterProfile profile)
                continue;

            var accentLookup = string.IsNullOrWhiteSpace(profile.AccentKey) ? profile.Id : profile.AccentKey;
            var brush = CharacterAccentConverter.GetAccentBrush(accentLookup, isLight);
            foreach (var title in btn.GetVisualDescendants().OfType<TextBlock>())
            {
                if (title.Classes.Contains("dj-card-name"))
                    title.Foreground = brush;
            }
        }
    }

    private void DisposeSubscriptions()
    {
        _selectionSub?.Dispose();
        _selectionSub = null;
        _openSub?.Dispose();
        _openSub = null;
    }
}
