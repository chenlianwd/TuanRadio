using AIRadio.Desktop.Services;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class OutputLossGuardTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateDeviceProbeDoesNotPauseNewPlaybackOrSupersedeANewerCheck(bool changedTrack)
    {
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.IsPlaying).Returns(true);
        var track = new Models.Track();
        audio.SetupGet(a => a.CurrentTrack).Returns(() => track);
        var current = true;
        OutputLossGuard.Check(audio.Object, () =>
        {
            if (changedTrack) track = new Models.Track();
            else current = false;
            return false;
        }, () => current);
        audio.Verify(a => a.Pause(), Times.Never());
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void OnlyPausePlayingWithoutAnEndpoint(bool playing, bool available, bool pause)
    {
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.IsPlaying).Returns(playing);
        OutputLossGuard.Check(audio.Object, () => available);
        audio.Verify(a => a.Pause(), pause ? Times.Once() : Times.Never());
        audio.Verify(a => a.Play(), Times.Never());
    }
}
