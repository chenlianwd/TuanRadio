using AIRadio.Android.Platform;

namespace AIRadio.Core.Tests.Android;

public sealed class PlaybackFocusStateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownModeDefersAutomaticResumeUntilNormalUnlessUserPaused(bool manualPause)
    {
        var focus = new PlaybackFocusState();
        focus.Suspend();
        Assert.False(focus.Gain(callActive: null));
        Assert.True(focus.WaitingForCallEnd);
        Assert.False(focus.EndCall(callActive: null));
        if (manualPause) focus.Reset();
        Assert.Equal(!manualPause, focus.EndCall(callActive: false));
        Assert.False(focus.EndCall());
    }

    [Fact]
    public void CallWatchStopsOnManualPauseAndDoesNotOverrideFocusLoss()
    {
        var focus = new PlaybackFocusState();
        focus.SuspendForCall();
        focus.Suspend();
        Assert.True(focus.WaitingForCallEnd);
        Assert.False(focus.EndCall());
        Assert.False(focus.WaitingForCallEnd);
        Assert.True(focus.PendingResume);
        focus.Reset();
        Assert.False(focus.Gain());
        Assert.False(focus.EndCall());
    }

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
    public void CallWithoutFocusCallback_ResumesOnlyOnce()
    {
        var focus = new PlaybackFocusState();
        Assert.False(focus.EndCall());
        focus.SuspendForCall();
        focus.SuspendForCall();
        Assert.True(focus.EndCall());
        Assert.False(focus.EndCall());
        Assert.False(focus.Gain());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CallAndFocusLoss_WaitForBothToClear(bool callFirst, bool gainFirst)
    {
        var focus = new PlaybackFocusState();
        if (callFirst) focus.SuspendForCall();
        focus.Suspend();
        if (!callFirst) focus.SuspendForCall();

        Assert.False(gainFirst ? focus.Gain() : focus.EndCall());
        Assert.True(focus.PendingResume);
        Assert.True(gainFirst ? focus.EndCall() : focus.Gain());
        Assert.False(focus.PendingResume);
    }

    [Fact]
    public void GainBeforeCallNotification_DefersResumeUntilNormalMode()
    {
        var focus = new PlaybackFocusState();
        focus.Suspend();
        Assert.False(focus.Gain(callActive: true));
        Assert.True(focus.PendingResume);
        focus.SuspendForCall();
        Assert.True(focus.EndCall());
        Assert.False(focus.EndCall());
    }

    [Fact]
    public void StaleCallEndDuringAnotherCall_KeepsResumePending()
    {
        var focus = new PlaybackFocusState();
        focus.SuspendForCall();
        Assert.False(focus.EndCall(callActive: true));
        Assert.True(focus.PendingResume);
        Assert.True(focus.EndCall());
    }

    [Fact]
    public void GainDuringCall_DoesNotRestartManuallyPausedPlayback()
    {
        var focus = new PlaybackFocusState();
        focus.Suspend();
        focus.Reset();
        Assert.False(focus.Gain(callActive: true));
        Assert.False(focus.EndCall());
    }

    [Fact]
    public void PauseOrDisconnectDuringCall_CancelsResume()
    {
        var focus = new PlaybackFocusState();
        focus.SuspendForCall();
        focus.Suspend();
        focus.Reset();
        Assert.False(focus.PendingResume);
        Assert.False(focus.Gain());
        Assert.False(focus.EndCall());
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
