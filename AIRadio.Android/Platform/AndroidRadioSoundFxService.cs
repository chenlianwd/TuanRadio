using Android.Media;
using AIRadio.Desktop.Services;
using Serilog;
using Encoding = Android.Media.Encoding;

namespace AIRadio.Android.Platform;

/// <summary>
/// 安卓端的调频音效：波形来自两端共用的合成，经 AudioTrack 按 44.1kHz、16 位、单声道播放。
/// 手机上没有可用的输出、或被别的应用占住时降级为静默，不影响主流程。
/// </summary>
public sealed class AndroidRadioSoundFxService : IRadioSoundFxService
{
    private float _volume = 0.8f;
    private int _disposed;

    public bool IsEnabled { get; set; } = true;

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    public byte[] GetSynthesizedPcm(RadioFxKind kind) => RadioSoundFxSynthesizer.GetPcm(kind);

    public void PlayFx(RadioFxKind kind)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0)
            return;

        var pcm = GetSynthesizedPcm(kind);
        if (pcm.Length == 0)
            return;

        // 调用方在播放线程上，建轨和等待都放到线程池
        ThreadPool.QueueUserWorkItem(_ => PlayPcm(pcm));
    }

    private void PlayPcm(byte[] pcm)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            // 绑定库把这几个方法的返回值标成了可能为空，逐句调用、不串成链
            var attributeBuilder = new AudioAttributes.Builder();
            attributeBuilder.SetUsage(AudioUsageKind.Media);
            attributeBuilder.SetContentType(AudioContentType.Music);
            var attributes = attributeBuilder.Build()!;
            var formatBuilder = new AudioFormat.Builder();
            formatBuilder.SetEncoding(Encoding.Pcm16bit);
            formatBuilder.SetSampleRate(RadioSoundFxSynthesizer.SampleRate);
            formatBuilder.SetChannelMask(ChannelOut.Mono);
            var format = formatBuilder.Build()!;
            // Static 模式：整段波形一次写进缓冲再放，适合几百毫秒的短音效
            using var track = new AudioTrack(attributes, format, pcm.Length, AudioTrackMode.Static, 0);
            if (track.State != AudioTrackState.Initialized)
                return;

            track.SetVolume(Math.Clamp(Volume, 0f, 1f));
            track.Write(pcm, 0, pcm.Length);
            track.Play();
            // 等它放完再释放：按字节数算时长，多留一点余量
            var durationMs = pcm.Length / 2 * 1000 / RadioSoundFxSynthesizer.SampleRate;
            Thread.Sleep(durationMs + 60);
        }
        catch (Exception ex)
        {
            // 没有输出设备、音频服务不可用等：只记一笔，不打断播放
            Log.Debug(ex, "Radio sound fx skipped on this device");
        }
    }

    public void Dispose() => Volatile.Write(ref _disposed, 1);
}
