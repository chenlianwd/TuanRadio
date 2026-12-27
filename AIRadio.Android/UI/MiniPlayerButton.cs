using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Button = Avalonia.Controls.Button;

namespace AIRadio.Android.UI;

// 只接管封面和歌曲文字区域。保留 Button 的键盘、读屏和 Click 行为。
internal sealed class MiniPlayerButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private readonly SwipeGestureDetector _swipe = new(minDistance: 48);
    private readonly Image _art = new() { Stretch = Stretch.UniformToFill };
    private readonly Border _cover;
    private readonly Border _rail;
    private readonly Border _fill;
    private readonly ScaleTransform _progress = new(0, 1);
    private readonly Control _fallback;
    private byte[]? _bytes;
    private IPointer? _pointer;
    private Point _start;
    private bool _moved;
    internal event Action<int>? Swiped;

    internal MiniPlayerButton(Control metadata, Control fallback)
    {
        _fallback = fallback;
        _cover = new Border
        {
            Width = 38, Height = 38, ClipToBounds = true, CornerRadius = new CornerRadius(12),
            Child = new Grid { Children = { fallback, _art } }
        };
        _fill = new Border
        {
            CornerRadius = new CornerRadius(1), RenderTransform = _progress,
            RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative)
        };
        _rail = new Border
        {
            IsVisible = false, Height = 2, VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(1), Child = _fill
        };
        var details = new Grid { Height = 42, Children = { metadata, _rail } };
        Grid.SetColumn(details, 1);
        Content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 9,
            Children = { _cover, details }
        };
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        DetachedFromVisualTree += (_, _) => Reset();
    }

    internal void ApplyTheme(AndroidThemePalette palette)
    {
        _cover.Background = palette.BrushGlassChip;
        _rail.Background = palette.BrushAccentBorder;
        _fill.Background = palette.BrushAccentGlass;
    }

    internal void ShowCover(byte[]? bytes)
    {
        if (ReferenceEquals(bytes, _bytes)) return;
        _bytes = bytes;
        var old = _art.Source as Bitmap;
        _art.Source = null;
        old?.Dispose();
        if (bytes is { Length: > 0 })
        {
            try
            {
                var size = SkiaSharp.SKBitmap.DecodeBounds(bytes);
                if (size.Width > 0 && size.Height > 0)
                {
                    using var stream = new MemoryStream(bytes, writable: false);
                    // 按长边缩放，避免细长封面被等比放大成超高位图。
                    _art.Source = size.Width >= size.Height
                        ? Bitmap.DecodeToWidth(stream, 112)
                        : Bitmap.DecodeToHeight(stream, 112);
                }
            }
            catch (Exception) { /* 无法解码时保留音符。 */ }
        }
        _fallback.IsVisible = _art.Source is null;
    }

    internal void SetPosition(TimeSpan position, TimeSpan duration)
    {
        _rail.IsVisible = duration > TimeSpan.Zero;
        _progress.ScaleX = _rail.IsVisible ? Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0, 1) : 0;
    }

    internal void Reset()
    {
        EndGesture();
        ShowCover(null);
        SetPosition(default, default);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (_pointer != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _pointer = e.Pointer;
        _start = e.GetPosition(this);
        _moved = false;
        _swipe.Begin(_start.X, _start.Y);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        e.Handled = true;
        TrackMove(e.GetPosition(this));
    }

    private void TrackMove(Point p)
    {
        _moved |= Math.Max(Math.Abs(p.X - _start.X), Math.Abs(p.Y - _start.Y)) > 8;
        _swipe.Move(p.X, p.Y);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        e.Handled = true;
        var p = e.GetPosition(this);
        TrackMove(p);
        var direction = _swipe.Direction;
        var swipe = _swipe.Swiped && (p.X - _start.X) * direction >= 48 && Math.Abs(p.Y - _start.Y) <= 32;
        var tap = !_moved && new Rect(Bounds.Size).Contains(p);
        EndGesture();
        if (swipe) Swiped?.Invoke(direction);
        else if (tap) OnClick();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pointer) EndGesture();
        base.OnPointerCaptureLost(e);
    }

    internal void EndGesture()
    {
        var pointer = _pointer;
        _pointer = null;
        _swipe.End();
        if (pointer?.Captured == this) pointer.Capture(null);
    }
}
