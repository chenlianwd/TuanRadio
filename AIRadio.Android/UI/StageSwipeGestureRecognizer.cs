using System.Diagnostics;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.VisualTree;
using Button = Avalonia.Controls.Button;

namespace AIRadio.Android.UI;

/// <summary>
/// 一个控件上的左右滑、上下滑与轻点。页面自己的滚动识别器在竖向偏移超过系统触摸容差时就会接手这次触摸，
/// 所以这里在同一段位移上先比方向：横向占多就接手（接手后页面这一次不再滚动）；纵向占多默认让给页面，
/// 只有给了竖向的回调、并且当场问过「要不要」之后才留给这个控件；若按下后未滑出容差即抬起，则视为轻点。
/// 普通的指针事件处理器拦不住识别器，只有识别器之间才有先后。
/// </summary>
internal sealed class StageSwipeGestureRecognizer : GestureRecognizer
{
    private const long MaxTapDurationMs = 600;

    private readonly Action<int> _onSwiped;
    private readonly Action<int>? _onVertical;
    private readonly Func<bool>? _canVertical;
    private readonly Action? _onTapped;
    private SwipeGestureDetector? _detector;
    private IPointer? _tracking;
    private Point _pressPoint;
    private long _pressTimestamp;
    private double _tapThreshold = 8;
    private bool _movedPastTap;

    /// <param name="onSwiped">左右滑成了：手指向左是 -1，向右是 1。</param>
    /// <param name="onVertical">上下滑成了：手指向下是 1，向上是 -1。</param>
    /// <param name="canVertical">定方向的那一刻问一次：这次竖向的要不要留给这个控件。</param>
    /// <param name="onTapped">按下后未滑出触摸容差且短时间内抬起：视为轻点。</param>
    public StageSwipeGestureRecognizer(
        Action<int> onSwiped,
        Action<int>? onVertical = null,
        Func<bool>? canVertical = null,
        Action? onTapped = null)
    {
        _onSwiped = onSwiped;
        _onVertical = onVertical;
        _canVertical = canVertical;
        _onTapped = onTapped;
    }

    protected override void PointerPressed(PointerPressedEventArgs e)
    {
        // 一次只跟一根手指；从按钮或可交互冬日挂件（小圣诞树/雪橇犬）上起手的不算，让它们各自响应点按或拖拽
        if (_tracking is not null || StartsInsideInteractiveChild(e.Source))
            return;

        if (_detector is null)
        {
            _tapThreshold = ScrollStartDistance();
            _detector = new SwipeGestureDetector(claimDistance: _tapThreshold);
            if (_onVertical is not null)
                _detector.AllowVertical = _ => _canVertical?.Invoke() ?? true;
        }
        _tracking = e.Pointer;
        var position = e.GetPosition(null);
        _pressPoint = position;
        _pressTimestamp = Stopwatch.GetTimestamp();
        _movedPastTap = false;
        _detector.Begin(position.X, position.Y);
    }

    protected override void PointerMoved(PointerEventArgs e)
    {
        if (e.Pointer != _tracking || _detector is null)
            return;

        var position = e.GetPosition(null);
        if (Math.Max(Math.Abs(position.X - _pressPoint.X), Math.Abs(position.Y - _pressPoint.Y)) > _tapThreshold)
            _movedPastTap = true;

        var result = _detector.Move(position.X, position.Y);
        if (result == SwipeMoveResult.None)
            return;

        _movedPastTap = true;
        // 重复调用没有副作用；接手之后这次的移动和抬起只送到这里
        Capture(e.Pointer);
        if (result != SwipeMoveResult.Swiped)
            return;

        NotifySwipe(_detector.Axis, _detector.Direction);
    }

    private void NotifySwipe(SwipeAxis axis, int direction)
    {
        if (axis == SwipeAxis.Vertical) _onVertical?.Invoke(direction);
        else _onSwiped(direction);
    }

    protected override void PointerReleased(PointerReleasedEventArgs e)
    {
        if (e.Pointer != _tracking || _detector is null) return;
        // 快速滑动可能直到抬手才越过切歌距离。已触发过的手势不会重复触发。
        var last = e.GetPosition(null);
        if (_detector.Move(last.X, last.Y) == SwipeMoveResult.Swiped)
        {
            var axis = _detector.Axis;
            var direction = _detector.Direction;
            End(e.Pointer);
            e.Handled = true;
            NotifySwipe(axis, direction);
            return;
        }
        var shouldTap = false;
        if (e.Pointer == _tracking && _onTapped is not null && !_movedPastTap && _detector is { Swiped: false, Direction: 0 })
        {
            var position = e.GetPosition(null);
            var elapsedMs = (Stopwatch.GetTimestamp() - _pressTimestamp) * 1000.0 / Stopwatch.Frequency;
            var withinThreshold = Math.Max(Math.Abs(position.X - _pressPoint.X), Math.Abs(position.Y - _pressPoint.Y)) <= _tapThreshold;
            var insideTarget = Target is not Visual visual || new Rect(visual.Bounds.Size).Contains(e.GetPosition(visual));
            shouldTap = withinThreshold && insideTarget && elapsedMs <= MaxTapDurationMs;
        }

        End(e.Pointer);
        if (shouldTap)
            _onTapped!();
    }

    protected override void PointerCaptureLost(IPointer pointer)
    {
        if (pointer == _tracking)
            _movedPastTap = true;
        End(pointer);
    }

    private void End(IPointer pointer)
    {
        if (pointer != _tracking)
            return;

        _tracking = null;
        _detector?.End();
    }

    private static bool StartsInsideInteractiveChild(object? source)
        => source is Visual visual && (
            visual is Button or ChristmasTreeBadge or SnowDogBadge ||
            visual.FindAncestorOfType<Button>() is not null ||
            visual.FindAncestorOfType<ChristmasTreeBadge>() is not null ||
            visual.FindAncestorOfType<SnowDogBadge>() is not null);

    // 与页面滚动取同一个起判距离（系统触摸容差）：两边在同一段位移上比方向，这个控件在内层先判。
    // 按下时从所在窗口的平台设置里取，取不到按通用的 8
    private int ScrollStartDistance()
    {
        var tapSize = Target is Visual target
            ? TopLevel.GetTopLevel(target)?.PlatformSettings?.GetTapSize(PointerType.Touch).Height ?? 16
            : 16;
        return Math.Max(1, (int)(tapSize / 2));
    }
}
