using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

// 播放器解码出的 PCM 怎么变成频谱：凑满一次 FFT 才出一组、多久算过期、多路怎么并、各种编码怎么读
public sealed class PcmSpectrumSourceTests
{
    private const int Size = SpectrumFft.FftSize;
    private const int Bands = SpectrumFft.BandCount;

    private long _now = 100_000;
    private float[] _target = Enumerable.Repeat(-1f, Bands).ToArray();

    private PcmSpectrumSource CreateSource() => new(() => _now);

    [Fact]
    public void NoData_ReturnsFalseAndLeavesTheTargetAlone()
    {
        var source = CreateSource();
        source.CreateInput();

        Assert.False(source.TryCopyBands(_target));
        Assert.All(_target, value => Assert.Equal(-1f, value));
    }

    [Fact]
    public void LessThanOneWindow_PublishesNothing()
    {
        var source = CreateSource();
        var input = source.CreateInput();

        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(amplitude: 0.8f)[..(Size - 1)]), 1, PcmSampleFormat.Int16Bit);

        Assert.False(source.TryCopyBands(_target));
    }

    [Fact]
    public void OneWindow_PublishesBands()
    {
        var source = CreateSource();
        var input = source.CreateInput();

        // 末尾多出的半个采样（1 个字节）不成一帧，丢掉，也不出错
        var pcm = Encode(PcmSampleFormat.Int16Bit, Tone(0.8f));
        input.Push([.. pcm, 0xAB], 1, PcmSampleFormat.Int16Bit);

        Assert.True(source.TryCopyBands(_target));
        Assert.Contains(_target, value => value > 0.6f);
        Assert.DoesNotContain(_target, value => value < 0f);
    }

    [Fact]
    public void TwoWindowsInOnePush_PublishesTheSecond()
    {
        var source = CreateSource();
        var input = source.CreateInput();

        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), 1, PcmSampleFormat.Int16Bit);
        input.Push(Encode(PcmSampleFormat.Int16Bit, [.. Tone(0.8f), .. new float[Size]]), 1, PcmSampleFormat.Int16Bit);

        Assert.True(source.TryCopyBands(_target));
        Assert.All(_target, value => Assert.Equal(0f, value));
    }

    [Fact]
    public void Freshness_Lasts180Milliseconds()
    {
        var source = CreateSource();
        var input = source.CreateInput();
        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), 1, PcmSampleFormat.Int16Bit);

        _now += 179;
        Assert.True(source.TryCopyBands(_target));

        _now += 2;
        Assert.False(source.TryCopyBands(_target));
    }

    [Fact]
    public void Disabled_ReturnsFalseEvenWhenFreshAndIgnoresPushedAudio()
    {
        var source = CreateSource();
        var input = source.CreateInput();
        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), 1, PcmSampleFormat.Int16Bit);
        source.Enabled = false;

        Assert.False(source.TryCopyBands(_target));

        // 关着的时候送进来一整段：不算。原先那一组也过期了，所以重新打开以后什么都取不到
        _now += 200;
        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), 1, PcmSampleFormat.Int16Bit);
        source.Enabled = true;
        Assert.False(source.TryCopyBands(_target));
    }

    [Fact]
    public void Reset_DropsTheHalfCollectedSamples()
    {
        var source = CreateSource();
        var input = source.CreateInput();
        var silence = new float[Size];

        // 凑了 1000 个采样时清空；再送 24 个凑不满一组，什么也不该发出来
        input.Push(Encode(PcmSampleFormat.Int16Bit, silence[..1000]), 1, PcmSampleFormat.Int16Bit);
        input.Reset();
        input.Push(Encode(PcmSampleFormat.Int16Bit, silence[..24]), 1, PcmSampleFormat.Int16Bit);
        Assert.False(source.TryCopyBands(_target));

        // 凑满一组才发
        input.Push(Encode(PcmSampleFormat.Int16Bit, silence[..1000]), 1, PcmSampleFormat.Int16Bit);
        Assert.True(source.TryCopyBands(_target));
    }

    [Fact]
    public void TwoInputs_WithAudioInTheSameBand_TakeTheLargerNotTheSum()
    {
        var source = CreateSource();
        var loud = source.CreateInput();
        var quiet = source.CreateInput();
        loud.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), 1, PcmSampleFormat.Int16Bit);
        quiet.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.1f)), 1, PcmSampleFormat.Int16Bit);
        var onlyLoud = BandsOf(Tone(0.8f));

        Assert.True(source.TryCopyBands(_target));
        Assert.Equal(onlyLoud, _target);
    }

    [Fact]
    public void Stereo_ChannelsAreAveraged()
    {
        var source = CreateSource();
        var tone = Tone(0.8f);
        var input = source.CreateInput();

        // 左右反相：平均下来是静音
        var opposite = new float[Size * 2];
        for (var i = 0; i < Size; i++)
        {
            opposite[2 * i] = tone[i];
            opposite[2 * i + 1] = -tone[i];
        }
        input.Push(Encode(PcmSampleFormat.Int16Bit, opposite), 2, PcmSampleFormat.Int16Bit);
        Assert.True(source.TryCopyBands(_target));
        Assert.All(_target, value => Assert.Equal(0f, value));

        // 左右同相：与单声道一模一样
        var same = new float[Size * 2];
        for (var i = 0; i < Size; i++)
        {
            same[2 * i] = tone[i];
            same[2 * i + 1] = tone[i];
        }
        input.Push(Encode(PcmSampleFormat.Int16Bit, same), 2, PcmSampleFormat.Int16Bit);
        Assert.True(source.TryCopyBands(_target));
        var mono = new float[Bands];
        var monoSource = CreateSource();
        monoSource.CreateInput().Push(Encode(PcmSampleFormat.Int16Bit, tone), 1, PcmSampleFormat.Int16Bit);
        Assert.True(monoSource.TryCopyBands(mono));
        Assert.Equal(mono, _target);
    }

    [Fact]
    public void UnknownFormat_IsIgnored()
    {
        var source = CreateSource();
        var input = source.CreateInput();

        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), 1, PcmSampleFormat.None);

        Assert.False(source.TryCopyBands(_target));
    }

    [Fact]
    public void NonPositiveChannelCount_IsIgnored()
    {
        var source = CreateSource();
        var input = source.CreateInput();

        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), 0, PcmSampleFormat.Int16Bit);
        input.Push(Encode(PcmSampleFormat.Int16Bit, Tone(0.8f)), -2, PcmSampleFormat.Int16Bit);

        Assert.False(source.TryCopyBands(_target));
    }

    [Theory]
    [InlineData(PcmSampleFormat.Unsigned8Bit)]
    [InlineData(PcmSampleFormat.Int16Bit)]
    [InlineData(PcmSampleFormat.Int24Bit)]
    [InlineData(PcmSampleFormat.Int32Bit)]
    [InlineData(PcmSampleFormat.Float32)]
    [InlineData(PcmSampleFormat.Float64)]
    public void EveryFormat_DecodesTheSameWaveform(PcmSampleFormat format)
    {
        var expected = new float[Bands];
        var reference = CreateSource();
        reference.CreateInput().Push(Encode(PcmSampleFormat.Float64, Tone(0.5f)), 1, PcmSampleFormat.Float64);
        Assert.True(reference.TryCopyBands(expected));

        var source = CreateSource();
        source.CreateInput().Push(Encode(format, Tone(0.5f)), 1, format);

        Assert.True(source.TryCopyBands(_target));
        for (var i = 0; i < Bands; i++)
            Assert.InRange(Math.Abs(_target[i] - expected[i]), 0f, 0.01f);
    }

    [Fact]
    public void TwoInputs_AreMergedBandByBandTakingTheLarger()
    {
        var source = CreateSource();
        var bass = source.CreateInput();
        var treble = source.CreateInput();
        bass.Push(Encode(PcmSampleFormat.Int16Bit, Sine(60, 0.9f)), 1, PcmSampleFormat.Int16Bit);
        treble.Push(Encode(PcmSampleFormat.Int16Bit, Sine(12000, 0.9f)), 1, PcmSampleFormat.Int16Bit);

        var onlyBass = BandsOf(Sine(60, 0.9f));
        var onlyTreble = BandsOf(Sine(12000, 0.9f));

        Assert.True(source.TryCopyBands(_target));
        for (var i = 0; i < Bands; i++)
            Assert.InRange(_target[i], Math.Max(onlyBass[i], onlyTreble[i]) - 1e-6f, Math.Max(onlyBass[i], onlyTreble[i]) + 1e-6f);
    }

    [Fact]
    public void TwoInputs_OneGoesStaleTheOtherKeepsGoing()
    {
        var source = CreateSource();
        var first = source.CreateInput();
        var second = source.CreateInput();
        first.Push(Encode(PcmSampleFormat.Int16Bit, Sine(60, 0.9f)), 1, PcmSampleFormat.Int16Bit);
        second.Push(Encode(PcmSampleFormat.Int16Bit, Sine(60, 0.9f)), 1, PcmSampleFormat.Int16Bit);
        var onlyBass = BandsOf(Sine(60, 0.9f));
        var onlyTreble = BandsOf(Sine(12000, 0.9f));

        // 第一路不再有新数据，第二路换成高频：两路都还在新鲜期内，逐段取较大者
        _now += 100;
        second.Push(Encode(PcmSampleFormat.Int16Bit, Sine(12000, 0.9f)), 1, PcmSampleFormat.Int16Bit);
        Assert.True(source.TryCopyBands(_target));
        for (var i = 0; i < Bands; i++)
            Assert.Equal(Math.Max(onlyBass[i], onlyTreble[i]), _target[i]);

        // 又过了 100 毫秒：第一路过了期，只剩第二路的
        _now += 100;
        Assert.True(source.TryCopyBands(_target));
        Assert.Equal(onlyTreble, _target);

        _now += 100;
        Assert.False(source.TryCopyBands(_target));
    }

    [Fact]
    public void WrongTargetLength_IsRejected()
    {
        var source = CreateSource();

        Assert.Throws<ArgumentException>(() => source.TryCopyBands(new float[Bands + 1]));
    }

    private float[] BandsOf(float[] samples)
    {
        var bands = new float[Bands];
        var source = CreateSource();
        source.CreateInput().Push(Encode(PcmSampleFormat.Int16Bit, samples), 1, PcmSampleFormat.Int16Bit);
        Assert.True(source.TryCopyBands(bands));
        return bands;
    }

    // 采样率取 48000：与 FFT 的分段用例一致
    private static float[] Tone(float amplitude) => Sine(1000, amplitude);

    private static float[] Sine(float frequencyHz, float amplitude)
    {
        var samples = new float[Size];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = amplitude * MathF.Sin(2 * MathF.PI * frequencyHz * i / 48000f);
        return samples;
    }

    // 按 Media3 解码器输出的样子编码：小端、8 位无符号、其余有符号或浮点
    private static byte[] Encode(PcmSampleFormat format, float[] samples)
    {
        var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        foreach (var sample in samples)
        {
            switch (format)
            {
                case PcmSampleFormat.Unsigned8Bit:
                    writer.Write((byte)Math.Clamp(Math.Round(sample * 128 + 128), 0, 255));
                    break;
                case PcmSampleFormat.Int16Bit:
                    writer.Write((short)Math.Clamp(Math.Round(sample * 32768), short.MinValue, short.MaxValue));
                    break;
                case PcmSampleFormat.Int24Bit:
                    var v24 = (int)Math.Clamp(Math.Round(sample * 8388608), -8388608, 8388607);
                    writer.Write((byte)v24);
                    writer.Write((byte)(v24 >> 8));
                    writer.Write((byte)(v24 >> 16));
                    break;
                case PcmSampleFormat.Int32Bit:
                    writer.Write((int)Math.Clamp(Math.Round(sample * 2147483648d), int.MinValue, int.MaxValue));
                    break;
                case PcmSampleFormat.Float32:
                    writer.Write(sample);
                    break;
                case PcmSampleFormat.Float64:
                    writer.Write((double)sample);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(format));
            }
        }
        writer.Flush();
        return stream.ToArray();
    }
}
