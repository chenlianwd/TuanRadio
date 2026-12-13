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
}
