using AIRadio.Desktop.Services;
using NAudio.CoreAudioApi;
using System.Collections.Generic;
using System.Threading;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class SpectrumAnalyzerTests
{
    [Fact]
    public void Resume_RetriesSilentCaptureOnceEvenIfPlayerHasRecovered()
    {
        long now = 100;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, false, () => true);
        ((IOutputResumeMonitor)analyzer).PrepareRecovery = () => () => { };
        analyzer.PushCapturedSpectrumForTesting([0.5f]);
        analyzer.CheckResume(60000);
        now += 2000;
        analyzer.CheckResume(60000);
        Assert.False(analyzer.TakeCaptureRetry(5099));
        Assert.True(analyzer.TakeCaptureRetry(5100));
        Assert.False(analyzer.TakeCaptureRetry(12000));

        now = 15000;
        analyzer.CheckResume(120000);
        now += 2500;
        analyzer.PushCapturedSpectrumForTesting([0.5f]);
        Assert.False(analyzer.TakeCaptureRetry(20000));
    }

    [Fact]
    public void Resume_ExcludesOwnLoopbackSessionEvenWhenItHasSignal()
    {
        Assert.False(SpectrumAnalyzer.IsPlaybackSession("own-mix", "own-mix"));
        Assert.True(SpectrumAnalyzer.IsPlaybackSession("player", "own-mix"));
        Assert.False(SpectrumAnalyzer.IsPlaybackSession("", "own-mix"));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    public void Resume_PrefersPlayerSessionOverSystemMix(bool? player, bool systemSound, bool shouldRecover)
    {
        long now = 0;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, false, () => player);
        using var recovered = new ManualResetEventSlim();
        ((IOutputResumeMonitor)analyzer).PrepareRecovery = () => recovered.Set;
        analyzer.CheckResume(10000);
        if (systemSound)
            analyzer.PushCapturedSpectrumForTesting([0.8f]);
        now = 3100;
        analyzer.CheckResume(10000);
        Assert.Equal(shouldRecover, recovered.Wait(shouldRecover ? 2000 : 150));
    }

    [Fact]
    public void Resume_TransientMeterFailureDoesNotLetNotificationSoundMaskSilentPlayer()
    {
        long now = 0;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, false, () => now < 3000 ? false : null);
        using var recovered = new ManualResetEventSlim();
        ((IOutputResumeMonitor)analyzer).PrepareRecovery = () => recovered.Set;
        analyzer.CheckResume(10000);
        now = 1500;
        analyzer.CheckResume(10000);
        analyzer.PushCapturedSpectrumForTesting([0.9f]);
        now = 3100;
        analyzer.CheckResume(10000);
        Assert.True(recovered.Wait(2000));
    }

    [Fact]
    public void Resume_OnlyRecoversOnceWhenCaptureStaysSilent()
    {
        long now = 100;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, initializeCapture: false);
        using var recovered = new ManualResetEventSlim();
        int prepared = 0, attempts = 0;
        ((IOutputResumeMonitor)analyzer).PrepareRecovery = () =>
        {
            prepared++;
            return () => { Interlocked.Increment(ref attempts); recovered.Set(); };
        };
        analyzer.CheckResume(5);
        Assert.Equal(0, prepared);
        analyzer.CheckResume(20000);
        analyzer.PushCapturedSpectrumForTesting(new float[] { 0.4f });
        now += 3100;
        analyzer.CheckResume(20001);
        Assert.False(recovered.Wait(100));
        analyzer.CheckResume(40000);
        now += 2900;
        analyzer.CheckResume(40000);
        Assert.False(recovered.IsSet);
        now += 200;
        analyzer.CheckResume(40000);
        Assert.True(recovered.Wait(2000));
        analyzer.CheckResume(40000);
        Assert.Equal(1, attempts);
        Assert.Equal(2, prepared);
    }

    [Fact]
    public void Resume_SilentFramesRecoverOnce_QuietNonZeroFrameKeepsTheSession()
    {
        long now = 100;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, initializeCapture: false);
        using var recovered = new ManualResetEventSlim();
        int attempts = 0;
        ((IOutputResumeMonitor)analyzer).PrepareRecovery = () =>
            () => { Interlocked.Increment(ref attempts); recovered.Set(); };

        analyzer.CheckResume(0);
        analyzer.CheckResume(60000);
        analyzer.PushCapturedFrameForTesting(new float[SpectrumFft.FftSize]);
        now += 3100;
        analyzer.CheckResume(60001);
        Assert.True(recovered.Wait(2000));
        Assert.Equal(1, attempts);

        // 非零、但小到不显示频谱的采样：输出其实在工作，不该重开播放
        recovered.Reset();
        analyzer.CheckResume(120000);
        var frame = new float[SpectrumFft.FftSize];
        for (int i = 0; i < frame.Length; i++)
            frame[i] = 0.00002f * (float)Math.Sin(2 * Math.PI * 7 * i / frame.Length);
        analyzer.PushCapturedFrameForTesting(frame);
        now += 3100;
        analyzer.CheckResume(120001);
        Assert.False(recovered.Wait(150));
    }

    [Fact]
    public void Resume_ReopensCaptureEvenWhenDefaultDeviceDidNotChange()
    {
        using var changed = new AutoResetEvent(false);
        using var listener = new SpectrumAnalyzer.OutputChangeListener(() => changed.Set());
        listener.OnResume();
        Assert.True(changed.WaitOne(3000));
    }

    [Fact]
    public void QuietBluetoothFrame_ShowsItsActualFrequencyWithoutChangingNormalOrSilentFrames()
    {
        var samples = new float[SpectrumFft.FftSize];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = 0.00007772f * (float)Math.Sin(2 * Math.PI * 7 * i / samples.Length);
        SpectrumAnalyzer.BoostQuietFrame(samples);
        var bands = new float[SpectrumFft.BandCount];
        new SpectrumFft().ComputeBands(samples, bands);
        Assert.True(bands[6] > 0.08f);
        Assert.Equal(6, Array.IndexOf(bands, bands.Max()));

        float[] noise = [0, 1f / 32768, -1f / 32768];
        SpectrumAnalyzer.BoostQuietFrame(noise);
        Assert.Equal(new float[] { 0, 1f / 32768, -1f / 32768 }, noise);
        float[] normal = [0.1f, -0.4f];
        SpectrumAnalyzer.BoostQuietFrame(normal);
        Assert.Equal(new float[] { 0.1f, -0.4f }, normal);
    }

    [Fact]
    public void DefaultOutputChange_RebindsWithoutWaitingForCaptureToStop()
    {
        using var changed = new AutoResetEvent(false);
        using var listener = new SpectrumAnalyzer.OutputChangeListener(() => changed.Set());
        listener.OnDefaultDeviceChanged(DataFlow.Capture, Role.Multimedia, "mic");
        listener.OnDefaultDeviceChanged(DataFlow.Render, Role.Communications, "call");
        Assert.False(changed.WaitOne(650));
        listener.OnDefaultDeviceChanged(DataFlow.Render, Role.Console, "headphones");
        listener.OnDefaultDeviceChanged(DataFlow.Render, Role.Multimedia, "headphones");
        Assert.True(changed.WaitOne(3000));
        listener.OnDefaultDeviceChanged(DataFlow.Render, Role.Multimedia, "speaker");
        listener.Dispose();
        listener.OnDefaultDeviceChanged(DataFlow.Render, Role.Console, "late");
        Assert.False(changed.WaitOne(650));
    }

    [Fact]
    public void FallbackSpectrum_ProducesMovingValuesWithinDisplayRange()
    {
        var first = SpectrumAnalyzer.CreateFallbackSpectrum(0);
        var second = SpectrumAnalyzer.CreateFallbackSpectrum(0.5);

        Assert.Equal(32, first.Length);
        Assert.Equal(32, second.Length);
        Assert.All(first, value => Assert.InRange(value, 0.04f, 1f));
        Assert.All(second, value => Assert.InRange(value, 0.04f, 1f));
        Assert.NotEqual(first[0], second[0]);
    }

    [Fact]
    public void FallbackTick_DoesNotEmitWhenPlaybackIsInactive()
    {
        long now = 1_000;
        using var analyzer = new SpectrumAnalyzer(() => false, () => now, initializeCapture: false);
        var received = new List<float[]>();
        analyzer.SpectrumReady += received.Add;

        analyzer.RunFallbackTickForTesting();

        Assert.Empty(received);
    }

    [Fact]
    public void SilentCapturedFrame_DoesNotPreventFallback()
    {
        long now = 1_000;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, initializeCapture: false);
        var received = new List<float[]>();
        analyzer.SpectrumReady += received.Add;

        analyzer.PushCapturedSpectrumForTesting(new float[32]);
        analyzer.RunFallbackTickForTesting();

        Assert.Single(received);
        Assert.Contains(received[0], value => value > 0.04f);
    }

    [Fact]
    public void LowLevelCapturedFrame_DoesNotPreventFallback()
    {
        long now = 1_000;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, initializeCapture: false);
        var received = new List<float[]>();
        analyzer.SpectrumReady += received.Add;
        var lowLevelSpectrum = new float[32];
        Array.Fill(lowLevelSpectrum, 0.02f);

        analyzer.PushCapturedSpectrumForTesting(lowLevelSpectrum);
        analyzer.RunFallbackTickForTesting();

        Assert.Single(received);
        Assert.NotSame(lowLevelSpectrum, received[0]);
        Assert.Contains(received[0], value => value > 0.04f);
    }

    [Fact]
    public void MeaningfulCapturedFrame_SuppressesFallbackUntilTimeout()
    {
        long now = 1_000;
        using var analyzer = new SpectrumAnalyzer(() => true, () => now, initializeCapture: false);
        var received = new List<float[]>();
        analyzer.SpectrumReady += received.Add;
        var realSpectrum = new float[32];
        realSpectrum[4] = 0.5f;

        analyzer.PushCapturedSpectrumForTesting(realSpectrum);
        now += 100;
        analyzer.RunFallbackTickForTesting();

        Assert.Single(received);
        Assert.Same(realSpectrum, received[0]);

        now += 100;
        analyzer.RunFallbackTickForTesting();

        Assert.Equal(2, received.Count);
        Assert.NotSame(realSpectrum, received[1]);
    }

    [Fact]
    public void Start_EmitsFallbackWhenCaptureIsUnavailableAndPlaybackIsActive()
    {
        using var analyzer = new SpectrumAnalyzer(
            () => true,
            () => Environment.TickCount64,
            initializeCapture: false);
        using var received = new ManualResetEventSlim();
        analyzer.SpectrumReady += _ => received.Set();

        analyzer.Start();

        Assert.True(received.Wait(1_000));
    }

    [Fact]
    public void Dispose_PreventsFurtherFallbackPublication()
    {
        long now = 1_000;
        var analyzer = new SpectrumAnalyzer(() => true, () => now, initializeCapture: false);
        var received = new List<float[]>();
        analyzer.SpectrumReady += received.Add;

        analyzer.Dispose();
        analyzer.RunFallbackTickForTesting();

        Assert.Empty(received);
    }
}
