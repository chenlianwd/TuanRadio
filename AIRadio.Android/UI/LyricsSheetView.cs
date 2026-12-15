using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;

namespace AIRadio.Android.UI;

/// <summary>
/// 整页歌词：盖在电台页上面的一页，按时间点亮当前行并让它保持在正中，点一行就从那一行接着唱。
/// 点右上角的按钮、或在标题栏上向上滑收起。歌词列表自己要竖向滚动，所以收起的手势只认标题栏那一条。
/// </summary>
public sealed class LyricsSheetView : UserControl
{
    private readonly TextBlock _titleText = new()
    {
        FontSize = 14,
        FontWeight = FontWeight.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly TextBlock _artistText = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _closeButton;
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
    };
    // 头尾各垫半屏：第一行和最后一行也能滚到正中
    private readonly Border _topSpacer = new();
    private readonly Border _bottomSpacer = new();
    private readonly StackPanel _lines = new() { Spacing = 16 };
    private readonly StackPanel _content;
    private readonly List<Border> _lineBlocks = [];
    private LyricResult? _lyrics;
    private int _activeIndex = -1;
    private bool _open;
    private bool _pendingCenter;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "amber");

    /// <summary>用户要收起这一页。</summary>
    public event Action? CloseRequested;

    /// <summary>用户点了某一行，要从这个时间接着唱。</summary>
    public event Action<TimeSpan>? SeekRequested;

    public bool IsOpen => _open;

    public LyricsSheetView()
    {
        _closeButton = new Button
        {
            Content = "∨",
            FontSize = 16,
            Padding = new Thickness(14, 6),
            CornerRadius = new CornerRadius(999),
        };
        _closeButton.Click += (_, _) => Close();
        AutomationProperties.SetName(_closeButton, AppLanguage.T("收起歌词", "Collapse lyrics"));

        var heading = new StackPanel { Spacing = 2, Children = { _titleText, _artistText } };
        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(14, 10, 14, 6),
            Children = { _closeButton, heading }
        };
        Grid.SetColumn(heading, 1);
        var header = new Border
        {
            Background = Brushes.Transparent,
            Child = headerRow
        };
        header.GestureRecognizers.Add(new StageSwipeGestureRecognizer(
            _ => { },
            direction =>
            {
                if (direction < 0)
                    Close();
            },
            () => true));

        _content = new StackPanel
        {
            Margin = new Thickness(24, 0, 24, 0),
            Children = { _topSpacer, _lines, _bottomSpacer }
        };
        _scroll.Content = _content;
        _scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty && e.NewValue is Size viewport)
            {
                _topSpacer.Height = _bottomSpacer.Height = Math.Max(0, viewport.Height / 2);
                if (_pendingCenter && viewport.Height > 0)
                    Dispatcher.UIThread.Post(CenterActive, DispatcherPriority.Background);
            }
            else if (e.Property == ScrollViewer.ExtentProperty && _pendingCenter && _scroll.Viewport.Height > 0)
            {
                Dispatcher.UIThread.Post(CenterActive, DispatcherPriority.Background);
            }
        };

        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children = { header, _scroll }
        };
        Grid.SetRow(_scroll, 1);
        IsVisible = false;
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        Background = palette.BrushBackdrop;
        _closeButton.Background = palette.BrushGlassChip;
        _closeButton.Foreground = palette.BrushTextPrimary;
        _closeButton.BorderBrush = palette.BrushGlassBorder;
        _closeButton.BorderThickness = new Thickness(1);
        _titleText.Foreground = palette.BrushTextPrimary;
        _artistText.Foreground = palette.BrushTextSecondary;
        for (var i = 0; i < _lineBlocks.Count; i++)
            StyleLine(_lineBlocks[i], active: i == _activeIndex);
    }

    internal void ApplyLanguage()
        => AutomationProperties.SetName(_closeButton, AppLanguage.T("收起歌词", "Collapse lyrics"));

    /// <summary>展开这一页。</summary>
    public void Open(LyricResult lyrics, string title, string artist)
    {
        if (!_open)
        {
            // 收起再展开时从头点亮：上一次亮的那一行已经过去了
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

        _open = false;
        IsVisible = false;
        CloseRequested?.Invoke();
    }

    /// <summary>位置更新：该亮的行换人了就换过来，并把它滚到正中。</summary>
    public void UpdatePosition(TimeSpan position)
    {
        if (!_open || _lyrics is null)
            return;

        var index = LyricsSheetLayout.ActiveIndex(_lyrics.Lines, position);
        if (index == _activeIndex)
            return;

        SetActive(index);
    }

    private void Rebuild(LyricResult lyrics)
    {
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
            var block = new Border { Background = Brushes.Transparent, Child = text };
            var time = line.Time;
            // 用点按而不是按下：手指落在一行上拖动列表时不该触发跳转
            block.Tapped += (_, _) => SeekRequested?.Invoke(time);
            StyleLine(block, active: false);
            _lines.Children.Add(block);
            _lineBlocks.Add(block);
        }
    }

    private void SetActive(int index)
    {
        if (_activeIndex >= 0 && _activeIndex < _lineBlocks.Count)
            StyleLine(_lineBlocks[_activeIndex], active: false);
        _activeIndex = index;
        if (index < 0)
            return;

        StyleLine(_lineBlocks[index], active: true);
        _pendingCenter = true;
        // 行的位置要等排好版才量得到：等这一帧排完再滚
        Dispatcher.UIThread.Post(() => CenterActive(), DispatcherPriority.Background);
    }

    private void CenterActive()
    {
        if (!_open || _activeIndex < 0 || _activeIndex >= _lineBlocks.Count)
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
        _scroll.Offset = new Vector(0, offset);
    }

    private void StyleLine(Border block, bool active)
    {
        var text = (TextBlock)block.Child!;
        text.FontSize = active ? 18 : 15;
        text.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        text.Foreground = active ? _palette.BrushAccent : _palette.BrushTextSecondary;
    }
}
