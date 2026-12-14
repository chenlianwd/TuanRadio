using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

// FFT 分段是从桌面的回环分析里原样搬出来的，那边没有直接测过这一步；这里按输入信号核对分出来的频段
public sealed class SpectrumFftTests
{
    private const int Size = SpectrumFft.FftSize;

    [Fact]
    public void Silence_GivesAllBandsZero()
    {
        var bands = Compute(new float[Size]);

        Assert.Equal(SpectrumFft.BandCount, bands.Length);
        Assert.All(bands, value => Assert.Equal(0f, value));
    }

    [Fact]
    public void Sine_PutsItsEnergyInOneBand()
    {
        var bands = Compute(Sine(frequencyHz: 1000, amplitude: 1f));

        var peak = IndexOfMax(bands);
        Assert.True(bands[peak] > 0.6f, $"peak band {peak} = {bands[peak]}");
        // 汉宁窗把能量摊到左右相邻的频点上；除了峰和它紧挨着的两段，其余都该贴着底
        for (var i = 0; i < bands.Length; i++)
        {
            if (Math.Abs(i - peak) > 1)
                Assert.True(bands[i] < 0.05f, $"band {i} = {bands[i]}");
        }
    }

    [Fact]
    public void HigherTone_PeaksInAHigherBand()
    {
        var low = Compute(Sine(120, 0.8f));
        var mid = Compute(Sine(1200, 0.8f));
        var high = Compute(Sine(12000, 0.8f));

        var lowPeak = IndexOfMax(low);
        var midPeak = IndexOfMax(mid);
        var highPeak = IndexOfMax(high);
        Assert.True(lowPeak < midPeak, $"{lowPeak} < {midPeak}");
        Assert.True(midPeak < highPeak, $"{midPeak} < {highPeak}");
        // 对数分段：每高十倍频程，峰往右挪十来段
        Assert.InRange(midPeak - lowPeak, 8, 20);
        Assert.InRange(highPeak - midPeak, 8, 20);
    }

    [Fact]
    public void ConstantInput_OnlyLiftsTheLowestBand()
    {
        var bands = Compute(Constant(0.5f));

        // 直流在第 0 个频点上，分段从第 1 个起；最低那一段看到的是汉宁窗漏过去的那一点
        Assert.InRange(bands[0], 0.7f, 0.9f);
        for (var i = 1; i < bands.Length; i++)
            Assert.True(bands[i] < 0.05f, $"band {i} = {bands[i]}");
    }

    [Fact]
    public void AdjacentLowBins_LandInAdjacentBands()
    {
        // 46.875 Hz 的整数倍正好落在第 1、2、3、4 个频点上：各占一段，不挤在同一段里
        var peaks = new int[4];
        for (var k = 1; k <= 4; k++)
            peaks[k - 1] = IndexOfMax(Compute(Sine(46.875f * k, 0.9f)));

        Assert.Equal(new[] { 0, 1, 2, 3 }, peaks);
    }

    [Fact]
    public void WideBand_ReportsTheLevelPerBin()
    {
        // 12000 Hz 落在第 256 个频点，所在的频段有 51 个频点。按频点取平均，这段的值该在 0.4 上下；
        // 要是把整段加起来，就会接近满格
        var bands = Compute(Sine(12000, 0.9f));

        Assert.True(bands[28] > 0.3f && bands[28] < 0.5f, $"band 28 = {bands[28]}");
    }

    [Fact]
    public void LouderSignal_GivesHigherOrEqualBands()
    {
        var quiet = Compute(Sine(3000, 0.05f));
        var loud = Compute(Sine(3000, 0.9f));

        for (var i = 0; i < SpectrumFft.BandCount; i++)
            Assert.True(loud[i] >= quiet[i], $"band {i}: {loud[i]} < {quiet[i]}");
        Assert.True(loud[IndexOfMax(loud)] > quiet[IndexOfMax(quiet)] + 0.3f);
    }

    [Fact]
    public void RepeatedCalls_ReuseTheInstanceWithoutLeakingThePreviousFrame()
    {
        var fft = new SpectrumFft();
        var bands = new float[SpectrumFft.BandCount];

        fft.ComputeBands(Sine(8000, 1f), bands);
        fft.ComputeBands(new float[Size], bands);

        Assert.All(bands, value => Assert.Equal(0f, value));
    }

    [Fact]
    public void WrongLengths_AreRejected()
    {
        var fft = new SpectrumFft();

        Assert.Throws<ArgumentException>(() => fft.ComputeBands(new float[Size - 1], new float[SpectrumFft.BandCount]));
        Assert.Throws<ArgumentException>(() => fft.ComputeBands(new float[Size], new float[SpectrumFft.BandCount - 1]));
    }

    // 采样率取 48000：每个频点宽 46.9 Hz，1000 Hz 落在第 21 个频点附近
    private static float[] Compute(float[] samples)
    {
        var bands = new float[SpectrumFft.BandCount];
        new SpectrumFft().ComputeBands(samples, bands);
        return bands;
    }

    private static float[] Constant(float value)
    {
        var samples = new float[Size];
        Array.Fill(samples, value);
        return samples;
    }

    private static float[] Sine(float frequencyHz, float amplitude)
    {
        var samples = new float[Size];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = amplitude * MathF.Sin(2 * MathF.PI * frequencyHz * i / 48000f);
        return samples;
    }

    private static int IndexOfMax(float[] values)
    {
        var index = 0;
        for (var i = 1; i < values.Length; i++)
        {
            if (values[i] > values[index])
                index = i;
        }
        return index;
    }
}
