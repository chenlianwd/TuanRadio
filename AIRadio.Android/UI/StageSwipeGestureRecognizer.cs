using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.VisualTree;
using Button = Avalonia.Controls.Button;

namespace AIRadio.Android.UI;

/// <summary>
/// 舞台上的左右滑。页面自己的滚动识别器在竖向偏移超过系统触摸容差时就会接手这次触摸，
/// 所以这里在同一段位移上先比方向：横向占多就接手（接手后页面这一次不再滚动），纵向占多就让给页面。
/// 普通的指针事件处理器拦不住识别器，只有识别器之间才有先后。
/// </summary>
internal sealed class StageSwipeGestureRecognizer : GestureRecognizer
{
    private readonly Action<int> _onSwiped;
    private SwipeGestureDetector? _detector;
    private IPointer? _tracking;

    public StageSwipeGestureRecognizer(Action<int> onSwiped) => _onSwiped = onSwiped;

    protected override void PointerPressed(PointerPressedEventArgs e)
    {
        // 一次只跟一根手指；从按钮上起手的不算，按钮照常响应点按
        if (_tracking is not null || StartsInsideButton(e.Source))
            return;

        _detector ??= new SwipeGestureDetector(claimDistance: ScrollStartDistance());
        _tracking = e.Pointer;
        var position = e.GetPosition(null);
        _detector.Begin(position.X, position.Y);
    }

    protected override void PointerMoved(PointerEventArgs e)
    {
        if (e.Pointer != _tracking || _detector is null)
            return;

        var position = e.GetPosition(null);
        var result = _detector.Move(position.X, position.Y);
        if (result == SwipeMoveResult.None)
            return;

        // 重复调用没有副作用；接手之后这次的移动和抬起只送到这里
        Capture(e.Pointer);
        if (result == SwipeMoveResult.Swiped)
            _onSwiped(_detector.Direction);
    }

    protected override void PointerReleased(PointerReleasedEventArgs e) => End(e.Pointer);

    protected override void PointerCaptureLost(IPointer pointer) => End(pointer);

    private void End(IPointer pointer)
    {
        if (pointer != _tracking)
            return;

        _tracking = null;
        _detector?.End();
    }

    private static bool StartsInsideButton(object? source)
        => source is Visual visual && (visual is Button || visual.FindAncestorOfType<Button>() is not null);

    // 与页面滚动取同一个起判距离（系统触摸容差）：两边在同一段位移上比方向，舞台在内层先判。
    // 按下时从所在窗口的平台设置里取，取不到按通用的 8
    private int ScrollStartDistance()
    {
        var tapSize = Target is Visual target
            ? TopLevel.GetTopLevel(target)?.PlatformSettings?.GetTapSize(PointerType.Touch).Height ?? 16
            : 16;
        return Math.Max(1, (int)(tapSize / 2));
    }
}
