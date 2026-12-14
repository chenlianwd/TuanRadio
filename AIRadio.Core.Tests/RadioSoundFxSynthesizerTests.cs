using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests;

// 两端共用的音效合成：桌面端经 NAudio 播放、安卓端经 AudioTrack 播放的都是这一份 PCM
public sealed class RadioSoundFxSynthesizerTests
{
    private const int Rate = RadioSoundFxSynthesizer.SampleRate;

    private static short Sample(byte[] pcm, int index)
        => (short)(pcm[2 * index] | (pcm[2 * index + 1] << 8));

    private static short Peak(byte[] pcm)
    {
        short peak = 0;
        for (var i = 0; i < pcm.Length / 2; i++)
            peak = Math.Max(peak, Math.Abs(Sample(pcm, i)));
        return peak;
    }

    [Theory]
    [InlineData(RadioFxKind.TuningSweep, 28224)]
    [InlineData(RadioFxKind.StationChime, 24696)]
    public void Pcm_IsMono16BitAt44100HzAndStartsFromSilence(RadioFxKind kind, int expectedBytes)
    {
        var pcm = RadioSoundFxSynthesizer.GetPcm(kind);

        Assert.Equal(44100, Rate);
        Assert.Equal(expectedBytes, pcm.Length);
        // 首样本与末样本都接近 0：防爆音、不留尾
        Assert.InRange(Math.Abs(Sample(pcm, 0)), 0, 50);
        Assert.InRange(Math.Abs(Sample(pcm, pcm.Length / 2 - 1)), 0, 100);
    }

    // 不是静音，也不削顶：扫频约 -18dB，台呼约 -20dB
    [Theory]
    [InlineData(RadioFxKind.TuningSweep, 6000)]
    [InlineData(RadioFxKind.StationChime, 5000)]
    public void Pcm_AudibleButNotClipping(RadioFxKind kind, int maxPeak)
    {
        var peak = Peak(RadioSoundFxSynthesizer.GetPcm(kind));

        Assert.InRange(peak, 1001, maxPeak);
    }

    [Fact]
    public void Sweep_FadesIn_ChimeDecays()
    {
        var sweep = RadioSoundFxSynthesizer.GetPcm(RadioFxKind.TuningSweep);
        var chime = RadioSoundFxSynthesizer.GetPcm(RadioFxKind.StationChime);

        // 扫频：起音 3ms 时还在淡入，远低于峰值；最后 20ms 已经淡出到很轻
        Assert.True(Math.Abs(Sample(sweep, (int)(0.003 * Rate))) < Peak(sweep) / 3);
        Assert.InRange(Peak(sweep[^(2 * (int)(0.020 * Rate))..]), 1, 1200);

        // 台呼：钟声衰减，靠后的样本远小于峰值
        var chimePeak = Peak(chime);
        Assert.True(Math.Abs(Sample(chime, chime.Length / 2 - 100)) < chimePeak / 10);
    }

    [Fact]
    public void Pcm_IsDeterministicAndDistinctPerEffect()
    {
        // 固定种子：两次合成拿到的是同一份波形
        Assert.Equal(RadioSoundFxSynthesizer.TuningSweep(), RadioSoundFxSynthesizer.GetPcm(RadioFxKind.TuningSweep));
        Assert.Equal(RadioSoundFxSynthesizer.StationChime(), RadioSoundFxSynthesizer.GetPcm(RadioFxKind.StationChime));
        Assert.NotEqual(RadioSoundFxSynthesizer.GetPcm(RadioFxKind.StationChime), RadioSoundFxSynthesizer.GetPcm(RadioFxKind.TuningSweep));
    }
}
