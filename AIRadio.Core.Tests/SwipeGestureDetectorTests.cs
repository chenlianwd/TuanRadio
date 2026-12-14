using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class SwipeGestureDetectorTests
{
    [Fact]
    public void HorizontalPressIsClaimedThenSwipedOnce()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(200, 100);

        Assert.Equal(SwipeMoveResult.None, detector.Move(196, 100));      // 还没走出起判距离
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(191, 104));
        Assert.Equal(-1, detector.Direction);
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(170, 108));   // 横向还不够长
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(144, 112));
        Assert.Equal(SwipeMoveResult.None, detector.Move(60, 112));       // 同一次按压不再重复判
        Assert.Equal(-1, detector.Direction);
        Assert.True(detector.Swiped);
    }

    [Fact]
    public void SwipeRightPointsTheOtherWay()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);

        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(109, 100));
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(156, 100));

        Assert.Equal(1, detector.Direction);
    }

    [Fact]
    public void OneLongJumpIsClaimedAndSwipedAtOnce()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);

        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(156, 100));
        Assert.Equal(1, detector.Direction);
    }

    [Fact]
    public void VerticalDominantPressIsLeftToScrolling()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);

        Assert.Equal(SwipeMoveResult.None, detector.Move(104, 110));      // 纵向占多：这是在滚动
        Assert.Equal(SwipeMoveResult.None, detector.Move(160, 112));      // 已经当成滚动，之后横向再远也不算

        Assert.Equal(0, detector.Direction);
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void EqualDriftIsClaimedAsASwipe()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);

        Assert.Equal(SwipeMoveResult.None, detector.Move(108, 108));      // 斜着走正好到起判距离，还不到
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(109, 109));
    }

    [Fact]
    public void DriftingVerticallyAfterTheClaimDoesNotCancel()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(110, 102));

        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(120, 150));
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(156, 150));
    }

    [Fact]
    public void GoingBackAfterTheClaimDoesNotSwipeTheOtherWay()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(110, 100));

        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(40, 100));    // 反方向走出再多也不算
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(44, 100));

        Assert.Equal(1, detector.Direction);
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void JitterWithinTheClaimDistanceIsNothing()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);

        Assert.Equal(SwipeMoveResult.None, detector.Move(104, 103));
        Assert.Equal(SwipeMoveResult.None, detector.Move(97, 98));
        detector.End();

        Assert.Equal(0, detector.Direction);
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void ReleasingRightAfterTheClaimIsNotASwipe()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(110, 100));
        detector.End();

        Assert.Equal(SwipeMoveResult.None, detector.Move(156, 100));
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void NextPressStartsFresh()
    {
        var detector = new SwipeGestureDetector();
        detector.Begin(100, 100);
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(156, 100));
        detector.End();

        detector.Begin(160, 100);
        Assert.Equal(SwipeMoveResult.None, detector.Move(165, 102));
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(151, 102));
        Assert.Equal(-1, detector.Direction);
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void MoveWithoutAPressIsIgnored()
    {
        var detector = new SwipeGestureDetector();

        Assert.Equal(SwipeMoveResult.None, detector.Move(200, 100));
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void ThresholdsAreConfigurable()
    {
        var detector = new SwipeGestureDetector(minDistance: 20, claimDistance: 5);
        detector.Begin(0, 0);

        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(6, 6));
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(15, 6));
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(25, 6));
    }

    // 竖向：整页歌词靠「在舞台上向下拉」展开，所以纵向也可以判成滑动，收不收由调用方当场说

    [Fact]
    public void AxisIsNoneUntilADirectionIsChosen()
    {
        var detector = new SwipeGestureDetector { AllowVertical = _ => true };
        Assert.Equal(SwipeAxis.None, detector.Axis);

        detector.Begin(100, 100);
        detector.Move(104, 100);
        Assert.Equal(SwipeAxis.None, detector.Axis);

        detector.Move(110, 100);
        Assert.Equal(SwipeAxis.Horizontal, detector.Axis);
    }

    [Fact]
    public void PullDownIsClaimedThenSwipedOnce()
    {
        var detector = new SwipeGestureDetector { AllowVertical = _ => true };
        detector.Begin(100, 100);

        Assert.Equal(SwipeMoveResult.None, detector.Move(103, 107));
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(101, 110));     // 纵向占多，调用方收了
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(1, 140));       // 左右漂得再多，只看竖向走了多远
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(1, 156));
        Assert.Equal(SwipeMoveResult.None, detector.Move(1, 220));         // 同一次按压不再重复判

        Assert.Equal(SwipeAxis.Vertical, detector.Axis);
        Assert.Equal(1, detector.Direction);
        Assert.True(detector.Swiped);
    }

    [Fact]
    public void SwipeUpPointsUp()
    {
        var detector = new SwipeGestureDetector { AllowVertical = _ => true };
        detector.Begin(100, 200);

        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(100, 190));
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(100, 144));

        Assert.Equal(SwipeAxis.Vertical, detector.Axis);
        Assert.Equal(-1, detector.Direction);
    }

    [Fact]
    public void DeclinedVerticalPressIsLeftToScrollingForGood()
    {
        // 只收向下的：向上的这一次让给页面，之后竖着、横着走再多也不算
        var detector = new SwipeGestureDetector { AllowVertical = direction => direction > 0 };
        detector.Begin(100, 100);

        Assert.Equal(SwipeMoveResult.None, detector.Move(100, 90));
        Assert.Equal(SwipeMoveResult.None, detector.Move(100, 20));
        Assert.Equal(SwipeMoveResult.None, detector.Move(180, 100));

        Assert.Equal(SwipeAxis.None, detector.Axis);
        Assert.Equal(0, detector.Direction);
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void VerticalIsAskedOnlyWhenTheDirectionIsChosen()
    {
        var asked = 0;
        var detector = new SwipeGestureDetector { AllowVertical = _ => { asked++; return true; } };
        detector.Begin(100, 100);

        detector.Move(104, 103);       // 还没走出起判距离：不问
        Assert.Equal(0, asked);
        detector.Move(100, 110);
        Assert.Equal(1, asked);
        detector.Move(100, 150);       // 收下以后不再问
        detector.Move(100, 160);
        Assert.Equal(1, asked);

        detector.End();                // 横向的按压不问
        detector.Begin(100, 100);
        detector.Move(156, 100);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void PullingBackUpAfterTheClaimIsNotAPullDown()
    {
        var detector = new SwipeGestureDetector { AllowVertical = _ => true };
        detector.Begin(100, 100);
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(100, 110));

        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(100, 40));     // 拉过了头又回到上面：不算

        Assert.Equal(1, detector.Direction);
        Assert.False(detector.Swiped);
    }

    [Fact]
    public void NextPressAsksAgain()
    {
        var allow = false;
        var detector = new SwipeGestureDetector { AllowVertical = _ => allow };
        detector.Begin(100, 100);
        Assert.Equal(SwipeMoveResult.None, detector.Move(100, 120));
        detector.End();

        allow = true;                  // 比如歌词这时候取到了
        detector.Begin(100, 100);
        Assert.Equal(SwipeMoveResult.Claimed, detector.Move(100, 110));
        Assert.Equal(SwipeMoveResult.Swiped, detector.Move(100, 160));
    }
}
