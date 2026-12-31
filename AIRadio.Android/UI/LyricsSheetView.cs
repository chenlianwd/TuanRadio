using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 整页歌词：盖在电台页上面的一页，按时间点亮当前行并平滑滚至正中，点一行就从那一行接着唱。
/// 支持手动上下自由翻看（自动居中暂停 4.5 秒不抢回）、上下边缘柔和渐隐、标题栏下滑或点箭头收起，
/// 并内置轻量底部播控栏（上一首 / 播放暂停 / 下一首）。
/// </summary>
public sealed class LyricsSheetView : UserControl
{
    private static readonly Geometry ChevronDownGeometry = StreamGeometry.Parse("M7.41,8.59 L12,13.17 L16.59,8.59 L18,10 L12,16 L6,10 Z");
    private static readonly Geometry PlayGeometry = StreamGeometry.Parse("M8,5.14 L19,12 L8,18.86 Z");
    private static readonly Geometry PauseGeometry = StreamGeometry.Parse("M6.5,5 H10.5 V19 H6.5 Z M13.5,5 H17.5 V19 H13.5 Z");
    private static readonly Geometry PrevGeometry = StreamGeometry.Parse("M6,6 H8 V18 H6 Z M9.5,12 L18,6 V18 Z");
    private static readonly Geometry NextGeometry = StreamGeometry.Parse("M16,6 H18 V18 H16 Z M6,6 L14.5,12 L6,18 Z");

    private const long ManualScrollPauseMs = 4500;

    private readonly TextBlock _titleText = new()
    {
        FontSize = 15,
        FontWeight = FontWeight.Bold,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1
    };
    private readonly TextBlock _artistText = new()
    {
        FontSize = 12,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1
    };
    private readonly Button _closeButton;
    private readonly Button _follow = new()
    {
        IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 6),
        CornerRadius = new CornerRadius(20), Padding = new Thickness(16, 9), FontSize = 13
    };
    private bool _foreground = true;
    private readonly PathIcon _closeIcon;
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
    };
    private readonly Border _topFade = new() { Height = 44, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
    private readonly Border _bottomFade = new() { Height = 56, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };

    // 底部轻量播控栏
    private readonly Border _transportBar;
    private readonly Button _prevBtn;
    private readonly Button _playPauseBtn;
    private readonly PathIcon _playPauseIcon;
    private readonly Button _nextBtn;

    // 头尾各垫半屏：第一行和最后一行也能滚到正中
    private readonly Border _topSpacer = new();
    private readonly Border _bottomSpacer = new();
    private readonly StackPanel _lines = new() { Spacing = 18 };
    private readonly StackPanel _content;
    private readonly List<Border> _lineBlocks = [];
    private readonly DispatcherTimer _scrollAnimTimer;

    private LyricResult? _lyrics;
    private int _activeIndex = -1;
    private bool _open;
    private bool _pendingCenter;
    private double _targetScrollY;
    private long _manualScrollHoldUntilMs;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");

    /// <summary>用户要收起这一页。</summary>
    public event Action? CloseRequested;

    /// <summary>用户点了某一行，要从这个时间接着唱。</summary>
    public event Action<TimeSpan>? SeekRequested;

    public event Action? PreviousRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;

    public bool IsOpen => _open;

    public LyricsSheetView()
    {
        _closeIcon = new PathIcon
        {
            Data = ChevronDownGeometry,
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _closeButton = new Button
        {
            Content = _closeIcon,
            Width = 38,
            Height = 38,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(999),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _closeButton.Click += (_, _) => Close();
        AutomationProperties.SetName(_closeButton, AppLanguage.T("收起歌词", "Collapse lyrics"));

        var heading = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _titleText, _artistText } };
        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(14, 10, 14, 8),
            Children = { _closeButton, heading }
        };
        Grid.SetColumn(heading, 1);
        var header = new Border
        {
            Background = Brushes.Transparent,
            Child = headerRow
        };
        // 与左侧向下收起箭头一致：向下滑标题栏收起整页歌词
        header.GestureRecognizers.Add(new StageSwipeGestureRecognizer(
            direction =>
            {
                if (!_open || !_foreground) return;
                if (direction < 0) NextRequested?.Invoke();
                else PreviousRequested?.Invoke();
            },
            direction =>
            {
                if (direction > 0)
                    Close();
            },
            () => true));

        _content = new StackPanel
        {
            Margin = new Thickness(26, 0, 26, 0),
            Children = { _topSpacer, _lines, _bottomSpacer }
        };
        _scroll.Content = _content;
        // 手动滚动只认指针与滚轮。ScrollChanged 分不出是谁设的偏移：它在布局完成时才触发，
        // 那时自己设的滚动早已返回，拿它来判会把自动居中的每一拍都当成手动
        _scroll.AddHandler(InputElement.PointerPressedEvent, (_, _) => MarkManualScroll(), RoutingStrategies.Tunnel);
        _scroll.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(_scroll).Properties.IsLeftButtonPressed) MarkManualScroll();
        }, RoutingStrategies.Tunnel);
        _scroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => MarkManualScroll(), RoutingStrategies.Tunnel);
        _scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty && e.NewValue is Size viewport)
            {
                _topSpacer.Height = _bottomSpacer.Height = Math.Max(0, viewport.Height / 2);
                if (_pendingCenter && viewport.Height > 0)
                    Dispatcher.UIThread.Post(() => CenterActive(animate: false), DispatcherPriority.Background);
            }
            else if (e.Property == ScrollViewer.ExtentProperty && _pendingCenter && _scroll.Viewport.Height > 0)
            {
                Dispatcher.UIThread.Post(() => CenterActive(animate: false), DispatcherPriority.Background);
            }
        };

        _scrollAnimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnScrollAnimTick);
        _scrollAnimTimer.Stop();
        _follow.Click += (_, _) =>
        {
            ResumeFollowing();
            CenterActive(animate: true);
        };

        var scrollHost = new Grid
        {
            Children = { _scroll, _topFade, _bottomFade, _follow }
        };

        // 底部紧凑播控栏
        _prevBtn = MakeControlBtn(PrevGeometry, 20, 44, () => PreviousRequested?.Invoke());
        _playPauseIcon = new PathIcon
        {
            Data = PlayGeometry,
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _playPauseBtn = new Button
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _playPauseIcon
        };
        _playPauseBtn.Click += (_, _) => PlayPauseRequested?.Invoke();
        _nextBtn = MakeControlBtn(NextGeometry, 20, 44, () => NextRequested?.Invoke());

        var transportRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 26,
            Children = { _prevBtn, _playPauseBtn, _nextBtn }
        };
        _transportBar = new Border
        {
            Margin = new Thickness(14, 6, 14, 12),
            Padding = new Thickness(16, 10),
            CornerRadius = new CornerRadius(24),
            BorderThickness = new Thickness(1),
            Child = transportRow
        };

        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children = { header, scrollHost, _transportBar }
        };
        Grid.SetRow(scrollHost, 1);
        Grid.SetRow(_transportBar, 2);
        IsVisible = false;
    }

    private static Button MakeControlBtn(Geometry icon, double iconSize, double size, Action onClick)
    {
        var btn = new Button
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new PathIcon { Data = icon, Width = iconSize, Height = iconSize }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        Background = palette.BrushBackdrop;
        _closeButton.Background = palette.BrushGlassChip;
        _closeButton.Foreground = palette.BrushTextPrimary;
        _closeIcon.Foreground = palette.BrushTextPrimary;
        _closeButton.BorderBrush = palette.BrushGlassBorder;
        _closeButton.BorderThickness = new Thickness(1);
        _titleText.Foreground = palette.BrushTextPrimary;
        _artistText.Foreground = palette.BrushTextSecondary;

        var fadeBase = palette.PageBackground;
        var fadeSolid = Color.FromArgb(0xEE, fadeBase.R, fadeBase.G, fadeBase.B);
        var fadeClear = Color.FromArgb(0x00, fadeBase.R, fadeBase.G, fadeBase.B);
        _topFade.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(fadeSolid, 0), new GradientStop(fadeClear, 1) }
        };
        _bottomFade.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(fadeClear, 0), new GradientStop(fadeSolid, 1) }
        };

        _transportBar.Background = palette.BrushGlassCard;
        _transportBar.BorderBrush = palette.BrushGlassBorder;
        _transportBar.BoxShadow = palette.GlassShadow;

        StyleSecondaryIcon(_prevBtn, palette);
        StyleSecondaryIcon(_nextBtn, palette);
        StyleSecondaryIcon(_follow, palette);
        _playPauseBtn.Background = palette.BrushAccentGlass;
        _playPauseBtn.Foreground = palette.BrushAccentFg;
        _playPauseIcon.Foreground = palette.BrushAccentFg;
        _playPauseBtn.BorderThickness = new Thickness(0);

        for (var i = 0; i < _lineBlocks.Count; i++)
            StyleLine(_lineBlocks[i], active: i == _activeIndex);
    }

    private static void StyleSecondaryIcon(Button btn, AndroidThemePalette palette)
    {
        btn.Background = palette.BrushGlassChip;
        btn.Foreground = palette.BrushTextPrimary;
        btn.BorderBrush = palette.BrushGlassBorder;
        btn.BorderThickness = new Thickness(1);
        if (btn.Content is PathIcon icon)
            icon.Foreground = palette.BrushTextPrimary;
    }

    internal void ApplyLanguage()
    {
        _follow.Content = AppLanguage.T("回到当前行", "Follow lyrics");
        AutomationProperties.SetName(_closeButton, AppLanguage.T("收起歌词", "Collapse lyrics"));
        AutomationProperties.SetName(_prevBtn, AppLanguage.T("上一首", "Previous track"));
        AutomationProperties.SetName(_nextBtn, AppLanguage.T("下一首", "Next track"));
    }

    public void UpdatePlayingState(bool isPlaying)
    {
        _playPauseIcon.Data = isPlaying ? PauseGeometry : PlayGeometry;
        _playPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(2.5, 0, 0, 0);
        AutomationProperties.SetName(_playPauseBtn, isPlaying ? AppLanguage.T("暂停", "Pause") : AppLanguage.T("播放", "Play"));
    }

    /// <summary>展开这一页。</summary>
    public void Open(LyricResult lyrics, string title, string artist)
    {
        ResumeFollowing();
        if (!_open)
        {
            _open = true;
            IsVisible = true;
            Rebuild(lyrics);
        }
        Update(lyrics, title, artist);
    }

    /// <summary>开着的时候换歌或换了歌词：歌词换了就按新的重建各行。</summary>
    public void Update(LyricResult lyrics, string title, string artist)
    {
        if (!_open)
            return;

        if (!ReferenceEquals(lyrics, _lyrics))
            Rebuild(lyrics);
        _titleText.Text = title;
        _artistText.Text = artist;
    }

    public void Close()
    {
        if (!_open)
            return;

        _scrollAnimTimer.Stop();
        _open = false;
        IsVisible = false;
        _lyrics = null;
        _pendingCenter = false;
        _activeIndex = -1;
        _lines.Children.Clear();
        _lineBlocks.Clear();
        CloseRequested?.Invoke();
    }

    internal void SetForegroundActive(bool active)
    {
        if (_foreground == active) return;
        _foreground = active;
        if (!active) _scrollAnimTimer.Stop();
        else if (_open) CenterActive(animate: false);
    }

    /// <summary>位置更新：该亮的行换人了就换过来；用户手动浏览期间暂不抢回滚动。</summary>
    public void UpdatePosition(TimeSpan position)
    {
        if (!_open || _lyrics is null)
            return;

        var index = LyricsSheetLayout.ActiveIndex(_lyrics.Lines, position);
        if (_manualScrollHoldUntilMs != 0 && Environment.TickCount64 >= _manualScrollHoldUntilMs)
        {
            ResumeFollowing();
            if (index == _activeIndex) CenterActive(animate: true);
        }
        if (index == _activeIndex)
            return;

        SetActive(index, animate: _activeIndex >= 0);
    }

    private void MarkManualScroll()
    {
        _scrollAnimTimer.Stop();
        _manualScrollHoldUntilMs = Environment.TickCount64 + ManualScrollPauseMs;
        _follow.IsVisible = _activeIndex >= 0;
    }

    private void ResumeFollowing()
    {
        _manualScrollHoldUntilMs = 0;
        _follow.IsVisible = false;
    }

    private void Rebuild(LyricResult lyrics)
    {
        _scrollAnimTimer.Stop();
        ResumeFollowing();
        _pendingCenter = false;
        _scroll.Offset = default;
        _lyrics = lyrics;
        _activeIndex = -1;
        _lines.Children.Clear();
        _lineBlocks.Clear();
        foreach (var line in lyrics.Lines)
        {
            var text = new TextBlock
            {
                Text = line.Text,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            var block = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(6, 4),
                Child = text
            };
            var time = line.Time;
            // 用点按而不是按下：手指落在一行上拖动列表时不该触发跳转
            block.Tapped += (_, _) =>
            {
                ResumeFollowing();
                SeekRequested?.Invoke(time);
            };
            StyleLine(block, active: false);
            _lines.Children.Add(block);
            _lineBlocks.Add(block);
        }
    }

    private void SetActive(int index, bool animate)
    {
        if (_activeIndex >= 0 && _activeIndex < _lineBlocks.Count)
            StyleLine(_lineBlocks[_activeIndex], active: false);
        _activeIndex = index;
        if (index < 0)
            return;

        StyleLine(_lineBlocks[index], active: true);
        if (Environment.TickCount64 < _manualScrollHoldUntilMs)
            return;

        _pendingCenter = true;
        // 行的位置要等排好版才量得到：等这一帧排完再滚
        Dispatcher.UIThread.Post(() => CenterActive(animate), DispatcherPriority.Background);
    }

    private void CenterActive(bool animate)
    {
        if (!_foreground || !_open || _activeIndex < 0 || _activeIndex >= _lineBlocks.Count)
            return;
        if (Environment.TickCount64 < _manualScrollHoldUntilMs)
            return;
        if (_scroll.Viewport.Height <= 0 || _scroll.Extent.Height <= 0)
            return;

        var block = _lineBlocks[_activeIndex];
        // 相对整个滚动内容（含 _topSpacer）取纵坐标，避免少算半屏垫高导致高亮行落到底部边缘
        var top = block.TranslatePoint(new Point(0, 0), _content)?.Y;
        if (top is null)
            return;

        _pendingCenter = false;
        var offset = LyricsSheetLayout.CenterOffset(
            top.Value, block.Bounds.Height, _scroll.Viewport.Height, _scroll.Extent.Height);

        if (!animate || Math.Abs(_scroll.Offset.Y - offset) < 2)
        {
            _scrollAnimTimer.Stop();
            SetScrollOffset(offset);
        }
        else
        {
            _targetScrollY = offset;
            if (!_scrollAnimTimer.IsEnabled)
                _scrollAnimTimer.Start();
        }
    }

    private void OnScrollAnimTick(object? sender, EventArgs e)
    {
        if (!_open || Environment.TickCount64 < _manualScrollHoldUntilMs)
        {
            _scrollAnimTimer.Stop();
            return;
        }

        var current = _scroll.Offset.Y;
        var diff = _targetScrollY - current;
        if (Math.Abs(diff) < 1.2)
        {
            SetScrollOffset(_targetScrollY);
            _scrollAnimTimer.Stop();
            return;
        }

        SetScrollOffset(current + diff * 0.24);
    }

    private void SetScrollOffset(double y)
        => _scroll.Offset = new Vector(0, Math.Max(0, y));

    private void StyleLine(Border block, bool active)
    {
        var text = (TextBlock)block.Child!;
        text.FontSize = active ? 20 : 15;
        text.FontWeight = active ? FontWeight.Bold : FontWeight.Normal;
        text.Foreground = active ? _palette.BrushAccent : _palette.BrushTextMuted;
        text.Opacity = active ? 1.0 : 0.72;
    }
}
