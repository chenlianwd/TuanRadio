using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;

namespace AIRadio.Desktop.Services;

/// <summary>解码出来的 PCM 每个采样怎么存。</summary>
public enum PcmSampleFormat
{
    /// <summary>不是 PCM，或不认识的编码：这一路不采样。</summary>
    None = 0,
    Unsigned8Bit,
    Int16Bit,
    Int24Bit,
    Int32Bit,
    Float32,
    Float64,
}

/// <summary>
/// 由解码后的 PCM 算出来的频谱。平台把每个播放器的 PCM 接成一路，界面每帧来取；
/// <see cref="FreshForMs"/> 之内没有新数据（暂停、缓冲、不认识的编码）就取不到，界面照旧用模拟波形。
/// </summary>
public sealed class PcmSpectrumSource
{
    /// <summary>多久之内算出的频谱还算「现在的」，与桌面端回环采集的超时相同。</summary>
    public const long FreshForMs = 180;

    private readonly Func<long> _getTimestamp;
    private readonly object _gate = new();
    private readonly List<PcmSpectrumInput> _inputs = new();
    private volatile bool _enabled = true;

    public PcmSpectrumSource(Func<long>? getTimestamp = null)
        => _getTimestamp = getTimestamp ?? (() => Environment.TickCount64);

    /// <summary>关掉后各路不再收 PCM（播放线程上不做任何计算），界面也取不到。</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>接出一个新的入口，一个播放器一个，建播放器的时候调。</summary>
    public PcmSpectrumInput CreateInput()
    {
        var input = new PcmSpectrumInput(this);
        lock (_gate)
            _inputs.Add(input);
        return input;
    }

    internal long GetTimestamp() => _getTimestamp();

    /// <summary>
    /// 把各路最近的频谱并进 <paramref name="target"/>（逐段取较大者，DJ 说话时人声与音乐各算各的）。
    /// 每一路都太旧时返回 false，<paramref name="target"/> 不动。
    /// </summary>
    public bool TryCopyBands(Span<float> target)
    {
        if (target.Length != SpectrumFft.BandCount)
            throw new ArgumentException($"Expected {SpectrumFft.BandCount} bands, got {target.Length}.", nameof(target));
        if (!_enabled)
            return false;

        PcmSpectrumInput[] inputs;
        lock (_gate)
            inputs = _inputs.ToArray();

        var now = _getTimestamp();
        Span<float> merged = stackalloc float[SpectrumFft.BandCount];
        merged.Clear();
        var any = false;
        foreach (var input in inputs)
            any |= input.CopyIfFresh(now, merged);

        if (any)
            merged.CopyTo(target);
        return any;
    }
}

/// <summary>
/// 一路解码后的 PCM。播放线程把 PCM 送进来，凑满一次 FFT 的采样就算一组频谱，界面线程按帧来取。
/// 送与清空只在播放线程上调用，取在界面线程上调用；算出来的频谱发出去以后不再改。
/// </summary>
public sealed class PcmSpectrumInput
{
    private readonly PcmSpectrumSource _owner;
    private readonly float[] _buffer = new float[SpectrumFft.FftSize];
    private readonly SpectrumFft _fft = new();
    private int _bufferCount;
    private float[]? _bands;
    private long _bandsAtMs;

    internal PcmSpectrumInput(PcmSpectrumSource owner) => _owner = owner;

    /// <summary>现在收不收 PCM：总开关关着的时候平台层不必先抄一份出来。</summary>
    public bool Accepting => _owner.Enabled;

    /// <summary>送一段 PCM：声道交错、小端。末尾不足一帧的部分丢掉。</summary>
    public void Push(ReadOnlySpan<byte> pcm, int channels, PcmSampleFormat format)
    {
        var bytesPerSample = BytesPerSample(format);
        var frameSize = bytesPerSample * channels;
        if (!_owner.Enabled || frameSize <= 0)
            return;

        var frames = pcm.Length / frameSize;
        for (var frame = 0; frame < frames; frame++)
        {
            var frameOffset = frame * frameSize;
            float mono = 0;
            for (var channel = 0; channel < channels; channel++)
                mono += ReadSample(pcm, frameOffset + channel * bytesPerSample, format);

            _buffer[_bufferCount++] = mono / channels;
            if (_bufferCount >= _buffer.Length)
            {
                Publish();
                _bufferCount = 0;
            }
        }
    }

    /// <summary>播放器清空缓冲（暂停、换曲目）时调用：凑了一半的采样不再接着用。</summary>
    public void Reset() => _bufferCount = 0;

    private void Publish()
    {
        var bands = new float[SpectrumFft.BandCount];
        _fft.ComputeBands(_buffer, bands);
        Volatile.Write(ref _bands, bands);
        Interlocked.Exchange(ref _bandsAtMs, _owner.GetTimestamp());
    }

    internal bool CopyIfFresh(long nowMs, Span<float> target)
    {
        var bands = Volatile.Read(ref _bands);
        if (bands is null || nowMs - Interlocked.Read(ref _bandsAtMs) > PcmSpectrumSource.FreshForMs)
            return false;

        for (var i = 0; i < bands.Length; i++)
            target[i] = Math.Max(target[i], bands[i]);
        return true;
    }

    private static int BytesPerSample(PcmSampleFormat format) => format switch
    {
        PcmSampleFormat.Unsigned8Bit => 1,
        PcmSampleFormat.Int16Bit => 2,
        PcmSampleFormat.Int24Bit => 3,
        PcmSampleFormat.Int32Bit => 4,
        PcmSampleFormat.Float32 => 4,
        PcmSampleFormat.Float64 => 8,
        _ => 0,
    };

    private static float ReadSample(ReadOnlySpan<byte> pcm, int offset, PcmSampleFormat format) => format switch
    {
        PcmSampleFormat.Unsigned8Bit => (pcm[offset] - 128) / 128f,
        PcmSampleFormat.Int16Bit => BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(offset, 2)) / 32768f,
        PcmSampleFormat.Int24Bit => Read24Bit(pcm.Slice(offset, 3)),
        PcmSampleFormat.Int32Bit => BinaryPrimitives.ReadInt32LittleEndian(pcm.Slice(offset, 4)) / 2147483648f,
        PcmSampleFormat.Float32 => BinaryPrimitives.ReadSingleLittleEndian(pcm.Slice(offset, 4)),
        PcmSampleFormat.Float64 => (float)BinaryPrimitives.ReadDoubleLittleEndian(pcm.Slice(offset, 8)),
        _ => 0f,
    };

    private static float Read24Bit(ReadOnlySpan<byte> bytes)
    {
        var value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
        if ((value & 0x800000) != 0)
            value -= 1 << 24;
        return value / 8388608f;
    }
}
