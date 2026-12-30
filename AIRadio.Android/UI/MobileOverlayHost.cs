using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

internal readonly record struct SheetAction(string Label, Action OnClick, bool IsPrimary = false, bool IsDestructive = false);

/// <summary>
/// 移动端全局交互浮层：统一承载底部抽屉（BottomSheet）、操作菜单、确认弹窗与轻量悬浮 Toast，
/// 替代散落在各页的按钮墙、内联二次确认与静态状态文字行。
/// </summary>
internal sealed class MobileOverlayHost : Grid
{
    private readonly Border _scrim;
    private readonly Border _sheetCard;
    private readonly TranslateTransform _sheetTranslate = new();
    private readonly Border _grabber;
    private readonly TextBlock _sheetTitle;
    private readonly ContentControl _sheetHeaderTrailing;
    private readonly Button _sheetCloseBtn;
    private readonly Border _sheetDivider;
    private readonly Border _sheetBodyHost;
    private readonly ScrollViewer _sheetScroll;
    private readonly Grid _sheetLayer;

    private double _playerHeight;
    private readonly Border _toastPill;
    private readonly TextBlock _toastText;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(2400) };

    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");
    private Action? _onClosed;
    private bool _sheetOpen;
    private double _keyboardBottomDip;
    private IPointer? _dragPointer;
    private double _dragStartY;
    private double _dragOffsetY;

    public bool IsSheetOpen => _sheetOpen;
    public event Action? OpenStateChanged;

    /// <summary>判断 Tapped 等冒泡事件是否源自卡片内部的 Button，防止点收藏/更多/删除时误触发整行点击。</summary>
    public static bool IsFromButton(RoutedEventArgs e)
        => e.Source is Visual visual && visual.FindAncestorOfType<Button>(includeSelf: true) is not null;

    public MobileOverlayHost()
    {
        IsHitTestVisible = true;

        _scrim = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _scrim.PointerPressed += (_, e) =>
        {
            CloseSheet();
            e.Handled = true;
        };

        _grabber = new Border
        {
            Width = 38,
            Height = 4,
            CornerRadius = new CornerRadius(999),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 6)
        };

        _sheetTitle = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _sheetHeaderTrailing = new ContentControl
        {
            VerticalAlignment = VerticalAlignment.Center
        };

        _sheetCloseBtn = new Button
        {
            Content = "×",
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            FontSize = 16,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _sheetCloseBtn.Click += (_, _) => CloseSheet();

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(18, 2, 14, 10),
            Children = { _sheetTitle, _sheetHeaderTrailing, _sheetCloseBtn }
        };
        Grid.SetColumn(_sheetTitle, 0);
        Grid.SetColumn(_sheetHeaderTrailing, 1);
        Grid.SetColumn(_sheetCloseBtn, 2);

        _sheetDivider = new Border { Height = 1, Margin = new Thickness(16, 0, 16, 0) };

        _sheetBodyHost = new Border
        {
            Padding = new Thickness(16, 12, 16, 34)
        };
        _sheetScroll = new ScrollViewer
        {
            Content = _sheetBodyHost,
            MaxHeight = 520
        };

        var headerDragZone = new StackPanel
        {
            Background = Brushes.Transparent,
            Children = { _grabber, headerGrid }
        };
        headerDragZone.PointerPressed += OnHeaderDragPressed;
        headerDragZone.PointerMoved += OnHeaderDragMoved;
        headerDragZone.PointerReleased += OnHeaderDragReleased;
        headerDragZone.PointerCaptureLost += OnHeaderDragCancelled;

        var sheetLayout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children = { headerDragZone, _sheetDivider, _sheetScroll }
        };
        Grid.SetRow(headerDragZone, 0);
        Grid.SetRow(_sheetDivider, 1);
        Grid.SetRow(_sheetScroll, 2);

        _sheetCard = new Border
        {
            CornerRadius = new CornerRadius(26, 26, 0, 0),
            BorderThickness = new Thickness(1, 1, 1, 0),
            Padding = new Thickness(0, 0, 0, 10),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RenderTransform = _sheetTranslate,
            Child = sheetLayout
        };

        _sheetLayer = new Grid
        {
            IsVisible = false,
            Children = { _scrim, _sheetCard }
        };

        _toastText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 300
        };
        _toastPill = new Border
        {
            IsVisible = false,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(20, 0, 20, 96),
            Padding = new Thickness(16, 9),
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1),
            Child = _toastText
        };

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastPill.IsVisible = false;
        };

        SizeChanged += (_, _) => UpdateMaxSheetHeight();
        DetachedFromVisualTree += (_, _) => _toastTimer.Stop();

        Children.Add(_sheetLayer);
        Children.Add(_toastPill);
        ApplyTheme(_palette);
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _scrim.Background = new SolidColorBrush(palette.IsDark
            ? Color.FromArgb(0xB0, 0x02, 0x05, 0x0C)
            : Color.FromArgb(0x70, 0x0F, 0x17, 0x2A));
        _sheetCard.Background = new SolidColorBrush(palette.IsDark
            ? Color.FromArgb(0xF6, 0x10, 0x16, 0x24)
            : Color.FromArgb(0xFA, 0xF6, 0xF9, 0xFE));
        _sheetCard.BorderBrush = palette.BrushGlassBorder;
        _sheetCard.BoxShadow = palette.DockShadow;
        _grabber.Background = palette.BrushDivider;
        _sheetTitle.Foreground = palette.BrushTextPrimary;
        _sheetDivider.Background = palette.BrushDivider;
        _sheetCloseBtn.Background = palette.BrushGlassChip;
        _sheetCloseBtn.Foreground = palette.BrushTextPrimary;
        _sheetCloseBtn.BorderBrush = palette.BrushGlassBorder;
        _sheetCloseBtn.BorderThickness = new Thickness(1);
        AutomationProperties.SetName(_sheetCloseBtn, AppLanguage.T("关闭", "Close"));

        _toastPill.Background = palette.BrushGlassDock;
        _toastPill.BorderBrush = palette.BrushAccentBorder;
        _toastPill.BoxShadow = palette.DockShadow;
        _toastText.Foreground = palette.BrushTextPrimary;
    }

    public void ShowSheet(string title, Control body, Control? headerTrailing = null, Action? onClosed = null)
    {
        _onClosed?.Invoke();
        _onClosed = onClosed;
        _sheetTitle.Text = title;
        _sheetHeaderTrailing.Content = headerTrailing;
        _sheetBodyHost.Child = body;
        _sheetScroll.Offset = new Vector(0, 0);
        ResetSheetDrag();
        UpdateMaxSheetHeight();
        _sheetLayer.IsVisible = true;
        if (!_sheetOpen)
        {
            _sheetOpen = true;
            OpenStateChanged?.Invoke();
        }
    }

    internal void ScrollSheetToTop() => _sheetScroll.Offset = default;

    public void UpdateSheetContent(string title, Control body, Control? headerTrailing = null)
    {
        if (!_sheetOpen)
            return;
        _sheetTitle.Text = title;
        _sheetHeaderTrailing.Content = headerTrailing;
        _sheetBodyHost.Child = body;
    }

    public void ShowActions(string title, string? subtitle, IReadOnlyList<SheetAction> actions)
    {
        var stack = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            stack.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = _palette.BrushTextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 0, 2, 4)
            });
        }

        foreach (var action in actions)
        {
            var captured = action;
            var btn = new Button
            {
                Content = captured.Label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 12),
                FontSize = 13.5,
                FontWeight = captured.IsPrimary ? FontWeight.SemiBold : FontWeight.Medium,
                Background = captured.IsPrimary ? _palette.BrushAccentGlass : _palette.BrushGlassChip,
                Foreground = captured.IsPrimary
                    ? _palette.BrushAccentFg
                    : captured.IsDestructive
                        ? _palette.BrushDanger
                        : _palette.BrushTextPrimary,
                BorderBrush = captured.IsPrimary ? Brushes.Transparent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(captured.IsPrimary ? 0 : 1)
            };
            btn.Click += (_, _) =>
            {
                CloseSheet();
                captured.OnClick();
            };
            stack.Children.Add(btn);
        }

        ShowSheet(title, stack);
    }

    // cancelLabel 留空时是「取消」；给不取消任何事、只是收起的场合换一个说法
    public void ShowConfirm(string title, string message, string confirmLabel, Action onConfirm, bool isDestructive = true,
        string? cancelLabel = null)
    {
        var msg = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Foreground = _palette.BrushTextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 2, 8)
        };

        var cancelBtn = new Button
        {
            Content = cancelLabel ?? AppLanguage.T("取消", "Cancel"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 11),
            FontSize = 13,
            Background = _palette.BrushGlassChip,
            Foreground = _palette.BrushTextPrimary,
            BorderBrush = _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1)
        };
        cancelBtn.Click += (_, _) => CloseSheet();

        var confirmBtn = new Button
        {
            Content = confirmLabel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 11),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Background = isDestructive
                ? new SolidColorBrush(Color.Parse("#DC2626"))
                : _palette.BrushAccentGlass,
            Foreground = isDestructive ? Brushes.White : _palette.BrushAccentFg,
            BorderThickness = new Thickness(0)
        };
        confirmBtn.Click += (_, _) =>
        {
            CloseSheet();
            onConfirm();
        };

        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 10,
            Children = { cancelBtn, confirmBtn }
        };
        Grid.SetColumn(cancelBtn, 0);
        Grid.SetColumn(confirmBtn, 1);

        var body = new StackPanel
        {
            Spacing = 10,
            Children = { msg, buttons }
        };
        ShowSheet(title, body);
    }

    public void CloseSheet()
    {
        if (!_sheetOpen)
            return;
        _sheetOpen = false;
        ResetSheetDrag();
        _sheetLayer.IsVisible = false;
        _sheetBodyHost.Child = null;
        _sheetHeaderTrailing.Content = null;
        var callback = _onClosed;
        _onClosed = null;
        callback?.Invoke();
        OpenStateChanged?.Invoke();
    }

    public bool TryHandleBack()
    {
        if (!_sheetOpen)
            return false;
        CloseSheet();
        return true;
    }

    public void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            _toastText.Text = message;
            _toastPill.IsVisible = true;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    public void SetKeyboardInset(double bottomDip)
    {
        var clamped = Math.Max(0, bottomDip);
        if (Math.Abs(_keyboardBottomDip - clamped) < 0.5)
            return;
        _keyboardBottomDip = clamped;
        _sheetCard.Margin = new Thickness(0, 0, 0, clamped);
        UpdateToastMargin();
        UpdateMaxSheetHeight();
    }

    public void SetMiniPlayerHeight(double height)
    {
        _playerHeight = height;
        UpdateToastMargin();
    }

    private void UpdateToastMargin() =>
        _toastPill.Margin = new Thickness(20, 0, 20, _keyboardBottomDip > 0 ? _keyboardBottomDip + 16 : 96 + _playerHeight);

    private void OnHeaderDragPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_sheetOpen || IsFromButton(e) || sender is not Control zone)
            return;
        _dragPointer = e.Pointer;
        _dragStartY = e.GetPosition(this).Y;
        _dragOffsetY = 0;
        e.Pointer.Capture(zone);
        e.Handled = true;
    }

    private void OnHeaderDragMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(_dragPointer, e.Pointer))
            return;
        var dy = e.GetPosition(this).Y - _dragStartY;
        _dragOffsetY = Math.Max(0, dy);
        _sheetTranslate.Y = _dragOffsetY;
        e.Handled = true;
    }

    private void OnHeaderDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(_dragPointer, e.Pointer))
            return;
        var shouldClose = _dragOffsetY >= 72;
        e.Pointer.Capture(null);
        ResetSheetDrag();
        e.Handled = true;
        if (shouldClose)
            CloseSheet();
    }

    private void OnHeaderDragCancelled(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragPointer is null)
            return;
        ResetSheetDrag();
    }

    private void ResetSheetDrag()
    {
        _dragPointer = null;
        _dragOffsetY = 0;
        _sheetTranslate.Y = 0;
    }

    private void UpdateMaxSheetHeight()
    {
        if (Bounds.Height > 0)
        {
            var available = Math.Max(220, Bounds.Height - _keyboardBottomDip);
            _sheetScroll.MaxHeight = Math.Max(160, available * 0.72);
        }
    }
}
