using Android.Content;
using Java.Nio;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Audio;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Platform;

/// <summary>
/// 把播放器解码出来的 PCM 抄一份给频谱（设计文档 §4.3 的做法）。渲染器工厂只把音频输出换成
/// 包了一层的那个，解码、重采样、变速、输出都不变，也不需要录音权限。
/// 抄在交给输出之前：交出去以后解码器可能已经把这块缓冲收回去了。
/// </summary>
internal static class AndroidSpectrumTap
{
    /// <summary>建一个「音频输出带旁路」的渲染器工厂，其余渲染器与默认工厂相同。</summary>
    public static IRenderersFactory CreateRenderersFactory(Context context, PcmSpectrumInput input)
        => new TappingRenderersFactory(context, input);

    // Media3 的 PCM 编码常量换成两端共用的那一份。不认识的、以及不是 PCM 的（压缩直出）都返回 None，
    // 这一路就不采样，舞台照旧用模拟波形
    internal static PcmSampleFormat ToSampleFormat(int pcmEncoding) => pcmEncoding switch
    {
        C.EncodingPcm8bit => PcmSampleFormat.Unsigned8Bit,
        C.EncodingPcm16bit => PcmSampleFormat.Int16Bit,
        C.EncodingPcm24bit => PcmSampleFormat.Int24Bit,
        C.EncodingPcm32bit => PcmSampleFormat.Int32Bit,
        C.EncodingPcmFloat => PcmSampleFormat.Float32,
        C.EncodingPcmDouble => PcmSampleFormat.Float64,
        _ => PcmSampleFormat.None,
    };
}

internal sealed class TappingRenderersFactory : DefaultRenderersFactory
{
    private readonly PcmSpectrumInput _input;

    public TappingRenderersFactory(Context context, PcmSpectrumInput input) : base(context)
        => _input = input;

    protected override IAudioSink? BuildAudioSink(
        Context? context,
        bool enableFloatOutput,
        bool enableAudioOutputPlaybackParams)
    {
        var sink = base.BuildAudioSink(context, enableFloatOutput, enableAudioOutputPlaybackParams);
        return sink is null ? null : new TappingAudioSink(sink, _input);
    }
}

/// <summary>包住真正的音频输出：每个缓冲先抄一份给频谱，再原样交出去。</summary>
internal sealed class TappingAudioSink : ForwardingAudioSink
{
    private readonly PcmSpectrumInput _input;
    private byte[] _copy = new byte[4096];
    private int _channels;
    private PcmSampleFormat _format;

    public TappingAudioSink(IAudioSink sink, PcmSpectrumInput input) : base(sink)
        => _input = input;

    public override void Configure(AudioSinkAudioSinkConfig? configuration)
    {
        var format = configuration?.Format;
        _channels = format?.ChannelCount ?? 0;
        _format = format is null ? PcmSampleFormat.None : AndroidSpectrumTap.ToSampleFormat(format.PcmEncoding);
        _input.Reset();
        base.Configure(configuration);
    }

    public override bool HandleBuffer(ByteBuffer? buffer, long presentationTimeUs, int encodedAccessUnitCount)
    {
        if (buffer is not null && _format != PcmSampleFormat.None && _channels > 0 && _input.Accepting)
        {
            var length = buffer.Remaining();
            if (length > _copy.Length)
                _copy = new byte[length];
            // 从当前位置整块读出来，再把位置拨回去：后面的输出照常从原处读
            var position = buffer.Position();
            buffer.Get(_copy, 0, length);
            buffer.Position(position);
            _input.Push(_copy.AsSpan(0, length), _channels, _format);
        }

        return base.HandleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount);
    }

    public override void Flush()
    {
        _input.Reset();
        base.Flush();
    }
}
