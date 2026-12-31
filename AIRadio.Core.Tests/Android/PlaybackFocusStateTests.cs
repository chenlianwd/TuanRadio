using AIRadio.Android.Platform;

namespace AIRadio.Core.Tests.Android;

public sealed class PlaybackFocusStateTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void FocusLossOnlySynthesizesPauseForPendingPlayback(bool requested, bool buffering, bool notify)
        => Assert.Equal(notify, PlaybackFocusState.NeedsPauseNotification(requested, buffering));

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.12f, 0.12f)]
    [InlineData(0.8f, 0.25f)]
    public void Duck_RespectsLatestVolumeUntilFocusReturns(float target, float expected)
    {
        var focus = new PlaybackFocusState();
        focus.Duck();
        focus.TargetVolume = target;
        Assert.Equal(expected, focus.Volume);
        Assert.False(focus.Gain());
        Assert.Equal(target, focus.Volume);
    }

    [Fact]
    public void Release_ClearsDuckAndPendingResumeForNextTrack()
    {
        var focus = new PlaybackFocusState { TargetVolume = 0.7f };
        focus.Duck();
        focus.Suspend();
        focus.Reset();
        Assert.Equal(0.7f, focus.Volume);
        Assert.False(focus.Gain());
    }

    [Fact]
    public void NewPlayDuringInterruption_KeepsDuckButConsumesPendingResume()
    {
        var focus = new PlaybackFocusState();
        focus.Duck();
        focus.Suspend();
        focus.OnPlayRequested();
        Assert.Equal(0.25f, focus.Volume);
        Assert.False(focus.Gain());
    }

    [Fact]
    public void TransientLoss_ResumesOnlyOnce()
    {
        var focus = new PlaybackFocusState();
        focus.Suspend();
        Assert.True(focus.Gain());
        Assert.False(focus.Gain());
    }
}
