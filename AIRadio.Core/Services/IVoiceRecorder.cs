using System;

namespace AIRadio.Desktop.Services;

/// <summary>一次按住说话录音会话结束后的产出快照（16 kHz / 16-bit / 单声道 WAV）。</summary>
public sealed record VoiceCaptureResult(
    string WavFilePath,
    long RecordedBytes,
    int PeakAmplitude,
    Exception? Error);

/// <summary>跨平台语音录制会话契约（Windows 由 NAudio 实现，Android 由 AudioRecord 实现）。</summary>
public interface IVoiceRecorderSession : IDisposable
{
    string WavFilePath { get; }
    long RecordedBytes { get; }
    int PeakAmplitude { get; }

    void StopRecording();
}

/// <summary>跨平台语音录制器工厂契约。</summary>
public interface IVoiceRecorder
{
    /// <summary>
    /// 启动新一轮 16 kHz 单声道 16-bit PCM WAV 录音并写入指定输出路径。
    /// <paramref name="onStopped"/> 在设备停止、WAV 封口并释放资源后触发一次（同步/异步触发均无竞态）。
    /// </summary>
    IVoiceRecorderSession StartRecording(string outputWavPath, Action<VoiceCaptureResult> onStopped);
}
