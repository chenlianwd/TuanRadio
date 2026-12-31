using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;
using Path = Avalonia.Controls.Shapes.Path;

namespace AIRadio.Android.UI;

/// <summary>
/// Android 移动端复古电台主壳：顶部通透栏、4 页签切换（电台 / AI DJ / 发现 / 设置）、
/// 可拖动液态玻璃（Liquid Glass）悬浮底栏、跨页签迷你播控条与全局深浅色 + 5 套配色动态同步。
/// </summary>
public sealed class RadioShellView : UserControl
{
    private static readonly Geometry RadioTabIcon = StreamGeometry.Parse(
        "M12,10 C10.9,10 10,10.9 10,12 C10,13.1 10.9,14 12,14 C13.1,14 14,13.1 14,12 C14,10.9 13.1,10 12,10 Z " +
        "M8.46,15.54 L7.05,16.95 C5.78,15.68 5,13.93 5,12 C5,10.07 5.78,8.32 7.05,7.05 L8.46,8.46 C7.56,9.37 7,10.62 7,12 C7,13.38 7.56,14.63 8.46,15.54 Z " +
        "M15.54,8.46 L16.95,7.05 C18.22,8.32 19,10.07 19,12 C19,13.93 18.22,15.68 16.95,16.95 L15.54,15.54 C16.44,14.63 17,13.38 17,12 C17,10.62 16.44,9.37 15.54,8.46 Z " +
        "M5.64,18.36 L4.22,19.78 C2.23,17.79 1,15.04 1,12 C1,8.96 2.23,6.21 4.22,4.22 L5.64,5.64 C4.01,7.27 3,9.52 3,12 C3,14.48 4.01,16.73 5.64,18.36 Z " +
        "M18.36,5.64 L19.78,4.22 C21.77,6.21 23,8.96 23,12 C23,15.04 21.77,17.79 19.78,19.78 L18.36,18.36 C19.99,16.73 21,14.48 21,12 C21,9.52 19.99,7.27 18.36,5.64 Z");

    private static readonly Geometry AiDjTabIcon = StreamGeometry.Parse(
        "M10,2 L12.1,7.9 L18,10 L12.1,12.1 L10,18 L7.9,12.1 L2,10 L7.9,7.9 Z " +
        "M18.5,14 L19.5,16.5 L22,17.5 L19.5,18.5 L18.5,21 L17.5,18.5 L15,17.5 L17.5,16.5 Z");

    private static readonly Geometry DiscoverTabIcon = StreamGeometry.Parse(
        "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z " +
        "M12,20 C7.59,20 4,16.41 4,12 C4,7.59 7.59,4 12,4 C16.41,4 20,7.59 20,12 C20,16.41 16.41,20 12,20 Z " +
        "M16.24,7.76 L9.88,9.88 L7.76,16.24 L14.12,14.12 L16.24,7.76 Z " +
        "M12,13.1 C11.39,13.1 10.9,12.61 10.9,12 C10.9,11.39 11.39,10.9 12,10.9 C12.61,10.9 13.1,11.39 13.1,12 C13.1,12.61 12.61,13.1 12,13.1 Z");

    private static readonly Geometry SettingsTabIcon = StreamGeometry.Parse(
        "M19.14,12.94 C19.18,12.64 19.2,12.33 19.2,12 C19.2,11.67 19.18,11.36 19.14,11.06 L21.16,9.48 C21.34,9.34 21.39,9.07 21.28,8.87 L19.36,5.55 C19.24,5.34 18.99,5.26 18.77,5.34 L16.38,6.3 C15.88,5.92 15.34,5.6 14.76,5.36 L14.4,2.82 C14.36,2.58 14.16,2.4 13.91,2.4 H10.09 C9.84,2.4 9.64,2.58 9.6,2.82 L9.24,5.36 C8.66,5.6 8.12,5.92 7.62,6.3 L5.23,5.34 C5.01,5.26 4.76,5.34 4.64,5.55 L2.72,8.87 C2.6,9.08 2.66,9.34 2.84,9.48 L4.86,11.06 C4.82,11.36 4.8,11.67 4.8,12 C4.8,12.33 4.82,12.64 4.86,12.94 L2.84,14.52 C2.66,14.66 2.61,14.93 2.72,15.13 L4.64,18.45 C4.76,18.66 5.01,18.74 5.23,18.66 L7.62,17.7 C8.12,18.08 8.66,18.4 9.24,18.64 L9.6,21.18 C9.64,21.42 9.84,21.6 10.09,21.6 H13.91 C14.16,21.6 14.36,21.42 14.4,21.18 L14.76,18.64 C15.34,18.4 15.88,18.08 16.38,17.7 L18.77,18.66 C18.99,18.74 19.24,18.66 19.36,18.45 L21.28,15.13 C21.4,14.92 21.34,14.66 21.16,14.52 L19.14,12.94 Z " +
        "M12,15.6 C10.01,15.6 8.4,13.99 8.4,12 C8.4,10.01 10.01,8.4 12,8.4 C13.99,8.4 15.6,10.01 15.6,12 C15.6,13.99 13.99,15.6 12,15.6 Z");

    private static readonly Geometry MiniNoteIcon = StreamGeometry.Parse(
        "M12,3 V13.55 C11.41,13.21 10.73,13 10,13 C7.79,13 6,14.79 6,17 C6,19.21 7.79,21 10,21 C12.21,21 14,19.21 14,17 V7 H18 V3 H12 Z");
    private static readonly Geometry MiniPlayIcon = StreamGeometry.Parse("M8,5.14 L19,12 L8,18.86 Z");
    private static readonly Geometry MiniPauseIcon = StreamGeometry.Parse("M6.5,5 H10.5 V19 H6.5 Z M13.5,5 H17.5 V19 H13.5 Z");
    private static readonly Geometry MiniNextIcon = StreamGeometry.Parse("M16,6 H18 V18 H16 Z M6,6 L14.5,12 L6,18 Z");

    private static readonly Geometry[] NavIconGeometries = [RadioTabIcon, AiDjTabIcon, DiscoverTabIcon, SettingsTabIcon];

    private readonly Border _topBar;
    private readonly Path _winterSnowflakeIcon;
    private readonly Canvas _winterHollyEmblem;
    private readonly TextBlock _brandTitle;
    private readonly Border _aiStatusPill;
    private readonly Ellipse _aiStatusDot;
    private readonly TextBlock _aiStatusBadge;

    private readonly RadioTabView _radioTab = new();
    private ChatTabView? _chatTab;
    private int _refreshQueued;
    private DiscoverTabView? _discoverTab;
    private SettingsTabView? _settingsTab;
    private readonly Control?[] _tabs;
    private readonly Grid _contentHost = new();

    private readonly Border _miniPlayer;
    private readonly MiniPlayerButton _miniJump;
    private readonly PathIcon _miniNotePath;
    private readonly TextBlock _miniTitle;
    private readonly TextBlock _miniArtist = new()
    {
        FontSize = 11, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly Button _miniPlayPauseBtn;
    private readonly PathIcon _miniPlayPauseIcon;
    private readonly Button _miniNextBtn;
    private readonly PathIcon _miniNextIcon;

    private readonly Border _bottomNavBorder;
    private readonly Grid _navTrack;
    private readonly Border _navGlassLens;
    private readonly Border _navLensHighlight;
    private readonly TranslateTransform _lensTranslate = new();
    private readonly ScaleTransform _lensScale = new(1, 1);
    private readonly Border[] _navSlots = new Border[4];
    private readonly PathIcon[] _navIcons = new PathIcon[4];
    private readonly TextBlock[] _navTexts = new TextBlock[4];
    private readonly DispatcherTimer _lensAnimTimer;
    private readonly Border _keyboardSpacer;
    private readonly MobileOverlayHost _overlay = new();

    private AndroidRadioHost? _host;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");
    private int _activeTab;
    private readonly bool[] _tabDirty = [true, true, true, true];
    private int? _previewTab;
    private IPointer? _dockPointer;
    private readonly TranslateTransform _glintOffset = new();
    private long _lastLensTick;
    private bool _isDraggingDock;
    private double _pointerDownX;
    private double _lensX;
    private double _lensTargetX;
    private double _lensScaleX = 1.0;
    private double _lensScaleY = 1.0;
    private double _lensTargetScaleX = 1.0;
    private double _lensTargetScaleY = 1.0;
    private volatile bool _isForeground = true;
    private bool _keyboardVisible;
    private double _keyboardBottomDip;
    private string _appliedLanguage = string.Empty;
    private TopLevel? _attachedTopLevel;

    internal event Action<bool>? CanHandleBackChanged;
    internal bool CanHandleBack =>
        _overlay.IsSheetOpen ||
        (_activeTab == 0 && _radioTab.CanHandleBack) ||
        (_activeTab == 2 && _discoverTab?.CanHandleBack == true) ||
        (_activeTab == 3 && _settingsTab?.CanHandleBack == true);

    public RadioShellView()
    {
        _tabs = [_radioTab, null, null, null];
        _radioTab.SetOverlay(_overlay);
        _overlay.OpenStateChanged += NotifyCanHandleBack;
        _radioTab.OpenFreeAiSetupRequested += () =>
        {
            SwitchTab(3);
            _settingsTab?.ExpandFreeAiSetup();
        };
        _radioTab.OpenChatRequested += () => SwitchTab(1);
        _radioTab.StationUnavailable += ShowListeningOptions;
        _radioTab.RematchRequested += match =>
        {
            SwitchTab(2);
            _discoverTab?.Rematch(match);
        };
        _radioTab.BackStateChanged += NotifyCanHandleBack;

        // 顶部通透液态玻璃栏（冬日圣诞显示桌面同款雪花与双叶冬青浆果徽标）
        _winterSnowflakeIcon = new Path
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.7,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            IsVisible = false,
            Data = Geometry.Parse("M12,2 L12,22 M9.5,4.5 L12,7 L14.5,4.5 M9.5,19.5 L12,17 L14.5,19.5 M3.3,7 L20.7,17 M4.5,10.2 L7.6,9.5 L6.7,6.3 M19.5,13.8 L16.4,14.5 L17.3,17.7 M20.7,7 L3.3,17 M17.3,6.3 L16.4,9.5 L19.5,10.2 M6.7,17.7 L7.6,14.5 L4.5,13.8")
        };
        var hollyBerry1 = new Ellipse { Width = 2.8, Height = 2.8, Fill = new SolidColorBrush(Color.Parse("#FFEF4444")) };
        Canvas.SetLeft(hollyBerry1, 4.0);
        Canvas.SetTop(hollyBerry1, 4.8);
        var hollyBerry2 = new Ellipse { Width = 2.6, Height = 2.6, Fill = new SolidColorBrush(Color.Parse("#FFEF4444")) };
        Canvas.SetLeft(hollyBerry2, 6.2);
        Canvas.SetTop(hollyBerry2, 5.4);
        _winterHollyEmblem = new Canvas
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            IsVisible = false,
            Children =
            {
                new Path { Fill = new SolidColorBrush(Color.Parse("#FF2E8B57")), Data = Geometry.Parse("M6,6 C3.6,3.6 1.2,4.2 0.8,6.6 C2.6,8.2 4.6,8.0 6,6 Z") },
                new Path { Fill = new SolidColorBrush(Color.Parse("#FF3DA36B")), Data = Geometry.Parse("M6,6 C8.4,3.6 10.8,4.2 11.2,6.6 C9.4,8.2 7.4,8.0 6,6 Z") },
                hollyBerry1,
                hollyBerry2
            }
        };
        _brandTitle = new TextBlock
        {
            Text = "TuanRadio FM",
            FontSize = 19,
            FontWeight = FontWeight.Bold,
            LetterSpacing = -0.3,
            VerticalAlignment = VerticalAlignment.Center
        };
        _aiStatusDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        _aiStatusBadge = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _aiStatusPill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 4),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _aiStatusDot, _aiStatusBadge }
            }
        };
        _aiStatusPill.Tapped += (_, _) =>
        {
            if (_host?.IsAiConfigured == true)
            {
                SwitchTab(1);
            }
            else
            {
                SwitchTab(3);
                _settingsTab?.ExpandFreeAiSetup();
            }
        };
        var brandRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _winterSnowflakeIcon, _brandTitle, _winterHollyEmblem }
        };
        var topGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
            Children = { brandRow, _aiStatusPill }
        };
        Grid.SetColumn(brandRow, 0);
        Grid.SetColumn(_aiStatusPill, 1);

        _topBar = new Border
        {
            Padding = new Thickness(16, 10, 16, 6),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Child = topGrid
        };

        // 主内容区
        _contentHost.Children.Add(_radioTab);

        // 跨页签悬浮玻璃迷你播控条（全矢量图标）
        _miniNotePath = new PathIcon
        {
            Data = MiniNoteIcon,
            Width = 17,
            Height = 17,
            VerticalAlignment = VerticalAlignment.Center
        };
        _miniTitle = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var miniMetadata = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 1,
            Children = { _miniTitle, _miniArtist }
        };
        _miniJump = new MiniPlayerButton(miniMetadata, _miniNotePath);
        _miniJump.Click += (_, _) => SwitchTab(0);
        _miniJump.Swiped += direction =>
        {
            if (!_isForeground || !_miniJump.IsEffectivelyVisible || _host is not { } host) return;
            AndroidHaptics.Tap();
            if (direction < 0) host.Next();
            else host.Previous();
        };

        _miniPlayPauseIcon = new PathIcon
        {
            Data = MiniPlayIcon,
            Width = 17,
            Height = 17,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _miniPlayPauseBtn = new Button
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _miniPlayPauseIcon
        };
        _miniPlayPauseBtn.Click += async (_, _) =>
        {
            if (_host is not { } h) return;
            AndroidHaptics.Tap();
            // 缓冲中还没出声，但播放已经在进行：这时点一下是暂停
            if (h.Audio.IsPlaying || h.PlaybackEngine.IsBuffering) h.Pause(); else await h.PlayAsync();
        };

        _miniNextIcon = new PathIcon
        {
            Data = MiniNextIcon,
            Width = 17,
            Height = 17,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _miniNextBtn = new Button
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _miniNextIcon
        };
        _miniNextBtn.Click += (_, _) => _host?.Next();

        var miniGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8,
            Children = { _miniJump, _miniPlayPauseBtn, _miniNextBtn }
        };
        Grid.SetColumn(_miniJump, 0);
        Grid.SetColumn(_miniPlayPauseBtn, 1);
        Grid.SetColumn(_miniNextBtn, 2);

        _miniPlayer = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(29),
            Margin = new Thickness(14, 4, 14, 4),
            Padding = new Thickness(10, 4, 4, 4),
            BorderThickness = new Thickness(1),
            Child = miniGrid
        };

        _miniPlayer.SizeChanged += (_, _) => UpdateToastInset();

        // 可拖动液态玻璃（Liquid Glass）悬浮胶囊底栏：底层滑动玻璃透镜 + 4 枚矢量图标页签
        _navLensHighlight = new Border
        {
            Height = 24,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(22, 22, 12, 12),
            IsHitTestVisible = false
        };
        _navGlassLens = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(23),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            IsHitTestVisible = false,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = new TransformGroup { Children = { _lensScale, _lensTranslate } },
            Child = new Grid
            {
                Children =
                {
                    _navLensHighlight,
                    new Border
                    {
                        Width = 36, Height = 2, VerticalAlignment = VerticalAlignment.Top,
                        RenderTransform = _glintOffset,
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                            GradientStops =
                            {
                                new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
                                new GradientStop(Color.FromArgb(200, 255, 255, 255), 0.5),
                                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1)
                            }
                        }
                    }
                }
            }
        };

        var navItemsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            IsHitTestVisible = false
        };
        for (var i = 0; i < 4; i++)
        {
            var icon = new PathIcon
            {
                Data = NavIconGeometries[i],
                Width = 19,
                Height = 19,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var label = new TextBlock
            {
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var slot = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(4, 7),
                Child = new StackPanel
                {
                    Spacing = 3,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { icon, label }
                }
            };
            _navIcons[i] = icon;
            _navTexts[i] = label;
            _navSlots[i] = slot;
            Grid.SetColumn(slot, i);
            navItemsGrid.Children.Add(slot);
        }

        _lensAnimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnLensAnimTick);
        _lensAnimTimer.Stop();

        _navTrack = new Grid
        {
            Background = Brushes.Transparent,
            ClipToBounds = false,
            Children = { _navGlassLens, navItemsGrid }
        };
        _navTrack.SizeChanged += (_, _) => UpdateLensGeometry(snapImmediately: !_isDraggingDock && !_lensAnimTimer.IsEnabled);
        _navTrack.PointerPressed += OnDockPointerPressed;
        _navTrack.PointerMoved += OnDockPointerMoved;
        _navTrack.PointerReleased += OnDockPointerReleased;
        _navTrack.PointerCaptureLost += OnDockPointerCaptureLost;

        _bottomNavBorder = new Border
        {
            CornerRadius = new CornerRadius(29),
            Margin = new Thickness(14, 4, 14, 10),
            Padding = new Thickness(5),
            BorderThickness = new Thickness(1),
            ClipToBounds = false,
            Child = _navTrack
        };

        _keyboardSpacer = new Border { Height = 0, Background = Brushes.Transparent };

        var shell = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto"),
            Children = { _topBar, _contentHost, _miniPlayer, _bottomNavBorder, _keyboardSpacer }
        };
        Grid.SetRow(_topBar, 0);
        Grid.SetRow(_contentHost, 1);
        Grid.SetRow(_miniPlayer, 2);
        Grid.SetRow(_bottomNavBorder, 3);
        Grid.SetRow(_keyboardSpacer, 4);

        Content = new Grid { Children = { shell, _overlay } };
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        ApplyLanguage();
        ApplyTheme(_palette);
        SwitchTab(0);
    }

    private double SlotWidth => _navTrack.Bounds.Width > 0 ? _navTrack.Bounds.Width / 4.0 : 0;

    private int SlotFromX(double x)
    {
        var slotW = SlotWidth;
        if (slotW <= 0)
            return _activeTab;
        return Math.Clamp((int)Math.Floor(x / slotW), 0, 3);
    }

    private void OnDockPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_dockPointer is not null || SlotWidth <= 0 || !e.GetCurrentPoint(_navTrack).Properties.IsLeftButtonPressed)
            return;

        var pos = e.GetPosition(_navTrack);
        _dockPointer = e.Pointer;
        _isDraggingDock = false;
        _pointerDownX = pos.X;
        e.Pointer.Capture(_navTrack);
        _previewTab = SlotFromX(pos.X);
        _lensTargetX = _previewTab.Value * SlotWidth;
        _lensTargetScaleX = 1.03;
        _lensTargetScaleY = 1.05;
        UpdateNavStyles();
        StartLensAnimation();
        e.Handled = true;
    }

    private void OnDockPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _dockPointer))
            return;

        var pos = e.GetPosition(_navTrack);
        if (OutsideDock(pos))
        {
            if (_previewTab.HasValue)
            {
                ResetDockPreview();
                UpdateLensGeometry(snapImmediately: false);
            }
            e.Handled = true;
            return;
        }
        if (!_isDraggingDock && (!_previewTab.HasValue || Math.Abs(pos.X - _pointerDownX) >= 6))
        {
            _isDraggingDock = true;
            _navGlassLens.BoxShadow = _palette.LensDragShadow;
        }

        if (_isDraggingDock)
        {
            var slotW = SlotWidth;
            if (slotW > 0)
                _lensTargetX = Math.Clamp(pos.X - slotW * 0.5, 0, slotW * 3.0);
            _lensTargetScaleX = 1.04;
            _lensTargetScaleY = 1.08;
            var hovered = SlotFromX(pos.X);
            if (hovered != _previewTab)
            {
                _previewTab = hovered;
                AndroidHaptics.Tick();
                UpdateNavStyles();
            }
            StartLensAnimation();
            e.Handled = true;
        }
    }

    private bool OutsideDock(Point pos) => pos.Y < -24 || pos.Y > _navTrack.Bounds.Height + 24;

    private void OnDockPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _dockPointer))
            return;

        var pos = e.GetPosition(_navTrack);
        // 快速甩动时最后一次 Move 可能落后于抬手位置。纵向划出底栏允许取消。
        var cancel = OutsideDock(pos);
        var target = SlotFromX(pos.X);
        ResetDockPointer();
        if (cancel)
            UpdateLensGeometry(snapImmediately: false);
        else
            SwitchTab(target);
        e.Handled = true;
    }

    private void OnDockPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _dockPointer))
            return;
        ResetDockPointer();
        UpdateLensGeometry(snapImmediately: false);
    }

    private void ResetDockPointer()
    {
        var pointer = _dockPointer;
        _dockPointer = null;
        if (pointer?.Captured == _navTrack)
            pointer.Capture(null);
        ResetDockPreview();
    }

    private void ResetDockPreview()
    {
        _isDraggingDock = false;
        _previewTab = null;
        _navGlassLens.BoxShadow = _palette.LensShadow;
        _lensTargetScaleX = _lensTargetScaleY = 1;
        UpdateNavStyles();
    }

    private void UpdateLensGeometry(bool snapImmediately)
    {
        var slotW = SlotWidth;
        if (slotW <= 0)
            return;

        _navGlassLens.Width = slotW;
        if (!_isDraggingDock)
            _lensTargetX = (_previewTab ?? _activeTab) * slotW;

        if (snapImmediately)
        {
            _lensX = _lensTargetX;
            _lensScaleX = _lensTargetScaleX;
            _lensScaleY = _lensTargetScaleY;
            ApplyLensTransform();
        }
        else
        {
            StartLensAnimation();
        }
    }

    private void StartLensAnimation()
    {
        if (!_lensAnimTimer.IsEnabled && _isForeground && !_keyboardVisible)
        {
            _lastLensTick = Environment.TickCount64;
            _lensAnimTimer.Start();
        }
    }

    private void OnLensAnimTick(object? sender, EventArgs e)
    {
        // 按实际帧间隔收敛。移动时横向拉伸，靠近目标时恢复厚度。
        var now = Environment.TickCount64;
        var dt = Math.Clamp(now - _lastLensTick, 1, 64);
        _lastLensTick = now;
        var delta = _lensTargetX - _lensX;
        var stretch = Math.Min(1, Math.Abs(delta) / Math.Max(1, SlotWidth));
        var ease = 1 - Math.Exp(-dt / 40.0);
        _lensX += delta * (1 - Math.Exp(-dt / (_isDraggingDock ? 20.0 : 46.0)));
        _lensScaleX += (_lensTargetScaleX + stretch * 0.10 - _lensScaleX) * ease;
        _lensScaleY += (_lensTargetScaleY - stretch * 0.06 - _lensScaleY) * ease;

        var settled = Math.Abs(_lensTargetX - _lensX) < 0.25 &&
                      Math.Abs(_lensTargetScaleX - _lensScaleX) < 0.004 &&
                      Math.Abs(_lensTargetScaleY - _lensScaleY) < 0.004;
        if (settled)
        {
            _lensX = _lensTargetX;
            _lensScaleX = _lensTargetScaleX;
            _lensScaleY = _lensTargetScaleY;
            _lensAnimTimer.Stop();
        }

        ApplyLensTransform();
    }

    private void ApplyLensTransform()
    {
        _lensTranslate.X = _lensX;
        var travel = _lensX / Math.Max(1, SlotWidth * 3);
        _glintOffset.X = (0.5 - travel) * SlotWidth * 0.42
            + Math.Clamp((_lensTargetX - _lensX) * 0.25, -9, 9);
        _lensScale.ScaleX = _lensScaleX;
        _lensScale.ScaleY = _lensScaleY;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_attachedTopLevel is not null)
            _attachedTopLevel.BackRequested -= OnBackRequested;
        _attachedTopLevel = TopLevel.GetTopLevel(this);
        if (_attachedTopLevel is not null)
            _attachedTopLevel.BackRequested += OnBackRequested;
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        SuspendDock();
        if (_attachedTopLevel is not null)
        {
            _attachedTopLevel.BackRequested -= OnBackRequested;
            _attachedTopLevel = null;
        }
    }

    internal bool TryHandleBack()
    {
        if (_overlay.TryHandleBack())
        {
            NotifyCanHandleBack();
            return true;
        }

        if (_activeTab == 0 && _radioTab.TryHandleBack())
        {
            NotifyCanHandleBack();
            return true;
        }

        if (_activeTab == 2 && _discoverTab?.TryHandleBack() == true)
        {
            NotifyCanHandleBack();
            return true;
        }

        if (_activeTab == 3 && _settingsTab?.TryHandleBack() == true)
        {
            NotifyCanHandleBack();
            return true;
        }

        return false;
    }

    private void NotifyCanHandleBack() => CanHandleBackChanged?.Invoke(CanHandleBack);

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (TryHandleBack())
            e.Handled = true;
    }

    internal void Attach(AndroidRadioHost host)
    {
        if (ReferenceEquals(_host, host))
        {
            ApplyLanguage();
            RefreshAll();
            return;
        }

        Detach();
        _host = host;
        _host.StateUpdated += OnHostStateUpdated;
        _host.PositionUpdated += OnHostPositionUpdated;
        _host.LyricsUpdated += OnHostLyricsUpdated;
        _host.ChatUpdated += OnHostChatUpdated;
        _host.SettingsUpdated += OnHostSettingsUpdated;

        _radioTab.Attach(host);
        _chatTab?.Attach(host);
        _discoverTab?.Attach(host);
        _settingsTab?.Attach(host);

        ApplySettingsTheme();
        ApplyLanguage();
        RefreshAll();
        _ = RefreshWhenCharactersReadyAsync(host);
    }

    // 自定义主播在宿主构造时就开始读，界面挂上来时多半还没读完：读完补一次刷新，主播芯片里才有它们
    private async Task RefreshWhenCharactersReadyAsync(AndroidRadioHost host)
    {
        await host.CharactersReady;
        if (ReferenceEquals(_host, host))
            Dispatcher.UIThread.Post(RefreshAll);
    }

    internal void Detach()
    {
        if (_host is { } host)
        {
            host.StateUpdated -= OnHostStateUpdated;
            host.PositionUpdated -= OnHostPositionUpdated;
            host.LyricsUpdated -= OnHostLyricsUpdated;
            host.ChatUpdated -= OnHostChatUpdated;
            host.SettingsUpdated -= OnHostSettingsUpdated;
            _host = null;
        }

        _miniJump.Reset();
        _overlay.CloseSheet();
        _radioTab.Detach();
        _chatTab?.Detach();
        _discoverTab?.Detach();
        _settingsTab?.Detach();
    }

    private void SuspendDock()
    {
        _lensAnimTimer.Stop();
        ResetDockPointer();
        UpdateLensGeometry(snapImmediately: true);
    }

    internal void SetForegroundActive(bool active)
    {
        var resumed = active && !_isForeground;
        _isForeground = active;
        if (!active)
        {
            _miniJump.EndGesture();
            SuspendDock();
        }
        else
        {
            UpdateLensGeometry(snapImmediately: true);
        }
        _radioTab.SetForegroundActive(_isForeground && _activeTab == 0);
        _chatTab?.SetForegroundActive(_isForeground && _activeTab == 1);
        _settingsTab?.SetForegroundActive(_isForeground && _activeTab == 3);
        if (resumed) RefreshAll();
        if (active) RefreshVisiblePosition();
    }

    internal void SetKeyboardInset(double bottomDip, bool visible)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var clamped = visible ? Math.Max(0, bottomDip) : 0;
            if (_keyboardVisible == visible && Math.Abs(_keyboardBottomDip - clamped) < 0.5)
                return;
            _keyboardVisible = visible;
            if (visible) SuspendDock();
            _keyboardBottomDip = clamped;
            _keyboardSpacer.Height = clamped;
            _bottomNavBorder.IsVisible = !visible;
            if (!visible)
                UpdateLensGeometry(snapImmediately: true);
            _overlay.SetKeyboardInset(clamped);
            UpdateMiniPlayer();
            if (visible && _activeTab == 1)
                _chatTab?.ScrollToLatest();
        });
    }

    private void ShowListeningOptions()
    {
        if (_overlay.IsSheetOpen || _host is not { } host)
            return;

        var actions = new List<SheetAction>
        {
            new(AppLanguage.T("浏览网络电台", "Browse radio stations"),
                () => { SwitchTab(2); _discoverTab?.BrowseStations(); }, IsPrimary: true),
            new(AppLanguage.T("搜索歌曲", "Search for music"),
                () => { SwitchTab(2); _discoverTab?.BrowseMusic(local: false); })
        };
        if (host.LocalMusicEnabled)
            actions.Add(new(AppLanguage.T("打开本地音乐", "Open local music"),
                () => { SwitchTab(2); _discoverTab?.BrowseMusic(local: true); }));
        _overlay.ShowActions(AppLanguage.T("换个方式收听", "Choose what to play"),
            AppLanguage.T("这次没找到可播放的推荐。你可以自己选台或选歌。",
                "No playable recommendations this time. Pick a station or a song."), actions);
    }

    private void EnsureTab(int index)
    {
        if (index == 1 && _chatTab is null)
        {
            _chatTab = new ChatTabView();
            _chatTab.SetOverlay(_overlay);
            _chatTab.ApplyTheme(_palette);
            _chatTab.ApplyLanguage();
            if (_host is { } host) _chatTab.Attach(host);
            _tabs[1] = _chatTab;
            _contentHost.Children.Add(_chatTab);
        }
        if (index == 2 && _discoverTab is null)
        {
            _discoverTab = new DiscoverTabView();
            _discoverTab.SetOverlay(_overlay);
            _discoverTab.BackStateChanged += NotifyCanHandleBack;
            _discoverTab.ApplyTheme(_palette);
            _discoverTab.ApplyLanguage();
            if (_host is { } host) _discoverTab.Attach(host);
            _tabs[2] = _discoverTab;
            _contentHost.Children.Add(_discoverTab);
        }
        if (index == 3 && _settingsTab is null)
        {
            _settingsTab = new SettingsTabView();
            _settingsTab.SetOverlay(_overlay);
            _settingsTab.BackStateChanged += NotifyCanHandleBack;
            _settingsTab.ApplyTheme(_palette);
            _settingsTab.ApplyLanguage();
            if (_host is { } host) _settingsTab.Attach(host);
            _tabs[3] = _settingsTab;
            _contentHost.Children.Add(_settingsTab);
        }
    }

    private void SwitchTab(int index)
    {
        var target = Math.Clamp(index, 0, _tabs.Length - 1);
        if (target == 3 && _activeTab == 3)
        {
            _settingsTab?.TryHandleBack();
            _lensTargetX = _activeTab * SlotWidth;
            StartLensAnimation();
            UpdateNavStyles();
            return;
        }

        EnsureTab(target);
        _activeTab = target;
        for (var i = 0; i < _tabs.Length; i++)
            if (_tabs[i] is { } tab) tab.IsVisible = i == _activeTab;

        _radioTab.SetForegroundActive(_isForeground && _activeTab == 0);
        _chatTab?.SetForegroundActive(_isForeground && _activeTab == 1);
        _settingsTab?.SetForegroundActive(_isForeground && _activeTab == 3);
        if (_host is not null && _tabDirty[_activeTab])
            RefreshTab(_activeTab);
        _lensTargetX = _activeTab * SlotWidth;
        if (SlotWidth > 0)
            StartLensAnimation();
        UpdateNavStyles();
        UpdateMiniPlayer();
        RefreshVisiblePosition();
        NotifyCanHandleBack();
    }

    private void OnHostStateUpdated()
    {
        if (!_isForeground || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (_isForeground) RefreshAll();
        });
    }
    private void OnHostPositionUpdated()
    {
        if (_isForeground) Dispatcher.UIThread.Post(RefreshVisiblePosition);
    }

    private void RefreshVisiblePosition()
    {
        if (!_isForeground || _host is null) return;
        if (_activeTab == 0) _radioTab.RefreshPosition();
        else UpdateMiniPosition();
    }

    private void UpdateMiniPosition()
    {
        if (!_miniPlayer.IsVisible || _host is not { } host) return;
        _miniJump.SetPosition(host.Audio.CurrentPosition,
            host.Audio.CurrentTrack is { IsLiveStream: false } ? host.Audio.Duration : TimeSpan.Zero);
    }
    private void OnHostLyricsUpdated() => RefreshWhenVisible(0);
    private void OnHostChatUpdated() => RefreshWhenVisible(1);

    private void RefreshWhenVisible(int tab)
    {
        // 后台事件由回前台时的 RefreshAll 从宿主补齐。
        if (!_isForeground) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isForeground || _host is null) return;
            if (_activeTab != tab) _tabDirty[tab] = true;
            else if (tab == 0) _radioTab.RefreshLyrics();
            else _chatTab?.Refresh();
        });
    }
    private void OnHostSettingsUpdated() => Dispatcher.UIThread.Post(() =>
    {
        ApplyLanguage();
        ApplySettingsTheme();
        RefreshAll();
    });

    // 语言确实变了才重刷各页的静态文案：主题切换等设置更新不会触发重建
    private void ApplyLanguage()
    {
        if (_appliedLanguage == AppLanguage.Current)
            return;

        _appliedLanguage = AppLanguage.Current;
        var navLabels = new[]
        {
            AppLanguage.T("电台", "Radio"),
            AppLanguage.T("AI DJ", "AI DJ"),
            AppLanguage.T("发现", "Discover"),
            AppLanguage.T("设置", "Settings")
        };
        for (var i = 0; i < _navTexts.Length; i++)
        {
            _navTexts[i].Text = navLabels[i];
            AutomationProperties.SetName(_navSlots[i], navLabels[i]);
        }
        _radioTab.ApplyLanguage();
        _chatTab?.ApplyLanguage();
        _discoverTab?.ApplyLanguage();
        _settingsTab?.ApplyLanguage();
    }

    private void ApplySettingsTheme()
    {
        if (_host is not { } host)
            return;
        var s = host.SettingsStore.Current;
        var palette = AndroidThemePalette.Resolve(s.IsDarkTheme, s.AccentPalette);
        (Avalonia.Application.Current as App)?.ApplyPalette(palette);
        // 与桌面共用的像素头像靠它知道现在是不是冬日圣诞（要不要戴圣诞帽）
        AccentPalettes.Apply(s.AccentPalette);
        ApplyTheme(palette);
    }

    private void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        Background = palette.BrushBackdrop;

        var isWinter = AndroidSpectrumStyles.IsWinterPalette(palette.Key);
        _topBar.Background = Brushes.Transparent;
        _winterSnowflakeIcon.IsVisible = isWinter;
        _winterSnowflakeIcon.Stroke = palette.IsDark ? palette.BrushPeak : palette.BrushAccentSecondary;
        _winterHollyEmblem.IsVisible = isWinter;
        _brandTitle.Foreground = palette.BrushTextPrimary;
        _aiStatusPill.Background = palette.BrushGlassChip;
        _aiStatusPill.BorderBrush = palette.BrushGlassBorder;
        _aiStatusBadge.Foreground = palette.IsDark ? palette.BrushTextPrimary : palette.BrushTextSecondary;
        UpdateAiStatusDot();

        _miniPlayer.Background = palette.BrushGlassDock;
        _miniPlayer.BorderBrush = palette.BrushGlassBorder;
        _miniPlayer.BoxShadow = palette.GlassShadow;
        _miniJump.ApplyTheme(palette);
        _miniNotePath.Foreground = palette.BrushAccent;
        _miniTitle.Foreground = palette.BrushTextPrimary;
        _miniArtist.Foreground = palette.BrushTextSecondary;
        _miniPlayPauseBtn.Background = palette.BrushAccentGlass;
        _miniPlayPauseBtn.Foreground = palette.BrushAccentFg;
        _miniPlayPauseIcon.Foreground = palette.BrushAccentFg;
        _miniPlayPauseBtn.BorderThickness = new Thickness(0);
        _miniNextBtn.Background = palette.BrushGlassChip;
        _miniNextBtn.Foreground = palette.BrushTextPrimary;
        _miniNextIcon.Foreground = palette.BrushTextPrimary;
        _miniNextBtn.BorderBrush = palette.BrushGlassBorder;
        _miniNextBtn.BorderThickness = new Thickness(1);

        _bottomNavBorder.Background = palette.BrushGlassDock;
        _bottomNavBorder.BorderBrush = palette.BrushGlassBorder;
        _bottomNavBorder.BoxShadow = palette.DockShadow;

        _navGlassLens.Background = palette.BrushGlassLens;
        _navGlassLens.BorderBrush = palette.BrushGlassLensBorder;
        _navGlassLens.BoxShadow = _isDraggingDock ? palette.LensDragShadow : palette.LensShadow;
        _navLensHighlight.Background = palette.BrushGlassLensHighlight;

        _radioTab.ApplyTheme(palette);
        _chatTab?.ApplyTheme(palette);
        _discoverTab?.ApplyTheme(palette);
        _settingsTab?.ApplyTheme(palette);
        _overlay.ApplyTheme(palette);
        UpdateNavStyles();
    }

    private void UpdateAiStatusDot()
    {
        var active = _host?.IsAiConfigured == true;
        _aiStatusDot.Fill = active ? _palette.BrushLive : _palette.BrushTextMuted;
    }

    private void UpdateNavStyles()
    {
        var highlighted = _previewTab ?? _activeTab;
        // 深色透镜提亮了底面，标签用主文字色保证可读，图标保留主题色。
        var activeBrush = _palette.IsDark ? _palette.BrushTextPrimary : _palette.BrushAccent;
        var inactiveBrush = _palette.BrushTextSecondary;

        for (var i = 0; i < _navSlots.Length; i++)
        {
            var isHighlighted = i == highlighted;
            var fg = isHighlighted ? activeBrush : inactiveBrush;
            _navIcons[i].Foreground = isHighlighted ? _palette.BrushAccent : inactiveBrush;
            _navTexts[i].Foreground = fg;
            _navTexts[i].FontWeight = isHighlighted ? FontWeight.Bold : FontWeight.Medium;
        }
    }

    private void RefreshAll()
    {
        if (_host is not { } host)
            return;

        _aiStatusBadge.Text = host.IsAiConfigured ? $"AI · {host.Dj.DjName}" : AppLanguage.T("AI 待开启", "AI DJ off");
        UpdateAiStatusDot();
        // 仅立即刷新当前可见页签，其余 3 个隐藏页签打脏标记并在切入时懒刷新，避免切歌/播控触发全量后台重建
        for (var i = 0; i < _tabDirty.Length; i++)
            _tabDirty[i] = true;
        RefreshTab(_activeTab);
        UpdateMiniPlayer();
    }

    private void RefreshTab(int index)
    {
        if (index < 0 || index >= _tabDirty.Length)
            return;
        _tabDirty[index] = false;
        switch (index)
        {
            case 0: _radioTab.Refresh(); break;
            case 1: _chatTab?.Refresh(); break;
            case 2: _discoverTab?.Refresh(); break;
            case 3: _settingsTab?.Refresh(); break;
        }
    }

    private void UpdateToastInset() =>
        _overlay.SetMiniPlayerHeight(_miniPlayer.IsVisible ? _miniPlayer.Bounds.Height + _miniPlayer.Margin.Top + _miniPlayer.Margin.Bottom : 0);

    private void UpdateMiniPlayer()
    {
        if (_keyboardVisible || _host is not { } host || _activeTab == 0 || host.Audio.CurrentTrack is not { } track)
        {
            _miniJump.Reset();
            _miniPlayer.IsVisible = false;
            UpdateToastInset();
            return;
        }

        _miniPlayer.IsVisible = true;
        UpdateToastInset();
        _miniJump.ShowCover(track.CoverArt);
        UpdateMiniPosition();
        _miniTitle.Text = track.Title;
        _miniArtist.Text = track.DisplayArtist;
        _miniArtist.IsVisible = !string.IsNullOrWhiteSpace(_miniArtist.Text);
        // 出声了或引擎正缓冲着要出声，都按播放中显示（与点一下走暂停一致）
        var isPlaying = host.Audio.IsPlaying || host.PlaybackEngine.IsBuffering;
        AutomationProperties.SetName(_miniNextBtn, AppLanguage.T("下一首", "Next track"));
        AutomationProperties.SetName(_miniPlayPauseBtn, isPlaying ? AppLanguage.T("暂停", "Pause") : AppLanguage.T("播放", "Play"));
        _miniPlayPauseIcon.Data = isPlaying ? MiniPauseIcon : MiniPlayIcon;
        _miniPlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(1.5, 0, 0, 0);
    }
}
