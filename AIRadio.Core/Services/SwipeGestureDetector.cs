using System;

namespace AIRadio.Desktop.Services;

/// <summary>一次移动之后这次按压的状态。</summary>
public enum SwipeMoveResult
{
    /// <summary>还没有变化。</summary>
    None,

    /// <summary>这次按压归滑动（刚定成，或定成后还在等距离）：调用方据此接手这次按压，页面不再跟着滚动。</summary>
    Claimed,

    /// <summary>位移够了，这是一次滑动。</summary>
    Swiped,
}

/// <summary>这次按压定成了哪个方向的滑动。</summary>
public enum SwipeAxis
{
    /// <summary>还没定成滑动。</summary>
    None = 0,

    /// <summary>左右滑：手指向左是 -1，向右是 1。</summary>
    Horizontal,

    /// <summary>上下滑：手指向下是 1，向上是 -1。</summary>
    Vertical,
}

/// <summary>
/// 触摸滑动的判定。按下后第一次走出起判距离时定方向：横向占多就是左右滑，纵向占多默认留给页面滚动
/// （设了 <see cref="AllowVertical"/> 且它点头时纵向也算）；定成之后方向不再变，往那个方向走出足够的距离才算一次滑，
/// 一次按压至多判出一次。
/// 起判距离取页面的滚动起始距离，两边在同一段位移上比大小，先判的这边才有机会接手。
/// </summary>
public sealed class SwipeGestureDetector
{
    private readonly double _minDistance;
    private readonly double _claimDistance;
    private double _startX;
    private double _startY;
    private bool _tracking;
    private SwipeAxis _axis;
    private int _direction;
    private bool _swiped;

    /// <param name="minDistance">定成滑动后，往那个方向至少走出这么远才算一次滑。</param>
    /// <param name="claimDistance">位移超过这个距离时定方向。</param>
    public SwipeGestureDetector(double minDistance = 56, double claimDistance = 8)
    {
        _minDistance = minDistance;
        _claimDistance = claimDistance;
    }

    /// <summary>
    /// 纵向占多时收不收：参数是手指的方向（向下 1、向上 -1），返回 false 就让给页面滚动。
    /// 不设就一律让给页面。
    /// </summary>
    public Func<int, bool>? AllowVertical { get; set; }

    /// <summary>滑动方向：手指向左或向上是 -1，向右或向下是 1；还没定成滑动时为 0。</summary>
    public int Direction => _direction;

    /// <summary>定成了哪个方向的滑动。</summary>
    public SwipeAxis Axis => _axis;

    /// <summary>这一次按压已经判出过滑动。</summary>
    public bool Swiped => _swiped;

    public void Begin(double x, double y)
    {
        _startX = x;
        _startY = y;
        _tracking = true;
        _axis = SwipeAxis.None;
        _direction = 0;
        _swiped = false;
    }

    /// <summary>移动到一个新位置。</summary>
    public SwipeMoveResult Move(double x, double y)
    {
        if (!_tracking || _swiped)
            return SwipeMoveResult.None;

        var dx = x - _startX;
        var dy = y - _startY;
        if (_direction == 0)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) <= _claimDistance)
                return SwipeMoveResult.None;

            if (Math.Abs(dx) < Math.Abs(dy))
            {
                var direction = Math.Sign(dy);
                if (AllowVertical is null || !AllowVertical(direction))
                {
                    _tracking = false;
                    return SwipeMoveResult.None;
                }

                _axis = SwipeAxis.Vertical;
                _direction = direction;
            }
            else
            {
                _axis = SwipeAxis.Horizontal;
                _direction = Math.Sign(dx);
            }
        }

        var along = _axis == SwipeAxis.Vertical ? dy : dx;
        if (along * _direction < _minDistance)
            return SwipeMoveResult.Claimed;

        _swiped = true;
        return SwipeMoveResult.Swiped;
    }

    /// <summary>按压结束或被别的控件接手，这一次不再判。</summary>
    public void End() => _tracking = false;
}
