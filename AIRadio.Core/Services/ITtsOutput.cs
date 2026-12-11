using System;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 跨平台 TTS 人声输出契约（Windows 由 NAudio 实现，Android 由独立 ExoPlayer 实例实现）。
/// </summary>
public interface ITtsOutput : IDisposable
{
    /// <summary>当前是否正在播放 TTS 音频。</summary>
    bool IsPlaying { get; }

    /// <summary>播放链实时电平峰值（0..1，用于说话徽章辉光反馈）。</summary>
    event Action<float>? LevelChanged;

    /// <summary>指定会话自然播完或发生播放异常时触发（参数：sessionId，异常为空表示正常结束）。</summary>
    event Action<int, Exception?>? PlaybackStopped;

    /// <summary>准备并立即开始播放指定音频字节。</summary>
    void Start(byte[] audioData, string extension, int sessionId, float volume);

    void Pause();
    void Resume();
    void Stop();
    void SetVolume(float volume);
}

/// <summary>无硬件占位 TTS 输出实现。</summary>
public sealed class NullTtsOutput : ITtsOutput
{
    public bool IsPlaying => false;
    public event Action<float>? LevelChanged { add { } remove { } }
    public event Action<int, Exception?>? PlaybackStopped { add { } remove { } }

    public void Start(byte[] audioData, string extension, int sessionId, float volume) { }
    public void Pause() { }
    public void Resume() { }
    public void Stop() { }
    public void SetVolume(float volume) { }
    public void Dispose() { }
}
