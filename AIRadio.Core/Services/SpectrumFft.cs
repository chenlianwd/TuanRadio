using System;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 把一段单声道采样变成 32 段频谱：汉宁窗、FFT，再按对数分成低频窄、高频宽的频段，
/// 映射到 0 到 1。两端共用，不依赖平台。
/// </summary>
public sealed class SpectrumFft
{
    public const int BandCount = 32;
    public const int FftSize = 1024;

    private readonly double[] _real = new double[FftSize];
    private readonly double[] _imaginary = new double[FftSize];

    // 对数频段边界只依赖 FftSize/BandCount，预计算避免每帧 64 次 Math.Pow
    private static readonly int[] BandEdges = BuildBandEdges();

    private static int[] BuildBandEdges()
    {
        var half = FftSize / 2;
        var edges = new int[BandCount + 1];
        for (var b = 0; b <= BandCount; b++)
            edges[b] = (int)Math.Floor(Math.Pow(half, b / (double)BandCount));
        // 对数曲线在低频端会量化出相同整数（512^(1/32) < 2），若不强制严格递增，
        // 最左侧多个频段会重复覆盖同一个 bin，对应频谱条数值永远完全相同。
        for (var b = 1; b <= BandCount; b++)
            edges[b] = Math.Max(edges[b], edges[b - 1] + 1);
        return edges;
    }

    /// <summary>
    /// <paramref name="samples"/> 要恰好 <see cref="FftSize"/> 个采样，<paramref name="bands"/> 要恰好
    /// <see cref="BandCount"/> 长。不是线程安全的：一路 PCM 用一个实例。
    /// </summary>
    public void ComputeBands(ReadOnlySpan<float> samples, Span<float> bands)
    {
        if (samples.Length != FftSize)
            throw new ArgumentException($"Expected {FftSize} samples, got {samples.Length}.", nameof(samples));
        if (bands.Length != BandCount)
            throw new ArgumentException($"Expected {BandCount} bands, got {bands.Length}.", nameof(bands));

        var re = _real;
        var im = _imaginary;
        Array.Clear(im);
        for (var i = 0; i < FftSize; i++)
        {
            var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)); // Hann 窗
            re[i] = samples[i] * w;
        }
        Fft(re, im);

        var half = FftSize / 2;
        for (var b = 0; b < BandCount; b++)
        {
            // 对数频率分组（低频窄、高频宽），边界来自预计算表
            var lo = BandEdges[b];
            var hi = BandEdges[b + 1];
            if (hi <= lo) hi = lo + 1;
            double sum = 0;
            for (var k = lo; k < hi && k < half; k++)
                sum += Math.Sqrt(re[k] * re[k] + im[k] * im[k]);

            // FFT 幅度先除以采样点数，再映射到 -60dB..0dB，避免不同音量下
            // 频谱条全部挤在最小高度或全部直接顶满。
            var averageMagnitude = sum / (hi - lo) * 2 / FftSize;
            var decibels = 20 * Math.Log10(Math.Max(averageMagnitude, 1e-6));
            bands[b] = (float)Math.Clamp((decibels + 60) / 60, 0, 1);
        }
    }

    /// <summary>radix-2 Cooley-Tukey FFT（in-place，re/im 长度需 2 的幂）。</summary>
    private static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            var wRe = Math.Cos(ang);
            var wIm = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double curRe = 1, curIm = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    var tRe = curRe * re[i + k + len / 2] - curIm * im[i + k + len / 2];
                    var tIm = curRe * im[i + k + len / 2] + curIm * re[i + k + len / 2];
                    re[i + k + len / 2] = re[i + k] - tRe;
                    im[i + k + len / 2] = im[i + k] - tIm;
                    re[i + k] += tRe;
                    im[i + k] += tIm;
                    var nRe = curRe * wRe - curIm * wIm;
                    curIm = curRe * wIm + curIm * wRe;
                    curRe = nRe;
                }
            }
        }
    }
}
