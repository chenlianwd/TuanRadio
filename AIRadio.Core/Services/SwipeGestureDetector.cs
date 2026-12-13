using System;

namespace AIRadio.Desktop.Services;

/// <summary>一次移动之后这次按压的状态。</summary>
public enum SwipeMoveResult
{
    /// <summary>还没有变化。</summary>
    None,

    /// <summary>这次按压归左右滑（刚定成，或定成后还在等距离）：调用方据此接手这次按压，页面不再跟着滚动。</summary>
    Claimed,

    /// <summary>横向位移够了，这是一次滑动。</summary>
    Swiped,
}

/// <summary>
/// 触摸左右滑的判定。按下后第一次走出起判距离时定方向：横向占多就是滑动，纵向占多留给页面滚动；
/// 定成滑动后方向不再变，往那个方向走出足够的距离才算一次滑，一次按压至多判出一次。
/// 起判距离取页面的滚动起始距离，两边在同一段位移上比大小，先判的这边才有机会接手。
/// </summary>
public sealed class SwipeGestureDetector
{
    private readonly double _minDistance;
    private readonly double _claimDistance;
    private double _startX;
    private double _startY;
    private bool _tracking;
    private int _direction;
    private bool _swiped;

    /// <param name="minDistance">定成滑动后，往那个方向至少走出这么远才算一次滑。</param>
    /// <param name="claimDistance">位移超过这个距离时定方向。</param>
    public SwipeGestureDetector(double minDistance = 56, double claimDistance = 8)
    {
        _minDistance = minDistance;
        _claimDistance = claimDistance;
    }

    /// <summary>滑动方向：手指向左是 -1，向右是 1；还没定成滑动时为 0。</summary>
    public int Direction => _direction;

    /// <summary>这一次按压已经判出过滑动。</summary>
    public bool Swiped => _swiped;

    public void Begin(double x, double y)
    {
        _startX = x;
        _startY = y;
        _tracking = true;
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
                _tracking = false;
                return SwipeMoveResult.None;
            }

            _direction = Math.Sign(dx);
        }

        if (dx * _direction < _minDistance)
            return SwipeMoveResult.Claimed;

        _swiped = true;
        return SwipeMoveResult.Swiped;
    }

    /// <summary>按压结束或被别的控件接手，这一次不再判。</summary>
    public void End() => _tracking = false;
}
