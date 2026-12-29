using System;

namespace AIRadio.Desktop.Services;

/// <summary>平台播放引擎打开媒体的请求快照，携带代次号以隔离快速切歌时的迟到回调。</summary>
public sealed record PlaybackMediaRequest(
    int Generation,
    string TrackId,
    string TrackTitle,
    string Source,
    bool IsUrl,
    bool IsLiveStream,
    long? ResumePositionMs,
    AIRadio.Desktop.Services.Music.PlaybackHeaders? Headers,
    bool CollectMediaInfo,
    string? TrackArtist = null,
    string? TrackAlbum = null,
    bool IsPodcastEpisode = false,
    bool IsUserConfiguredRadio = false)
{
    public string? MusicProviderId { get; init; }
    internal Func<Uri, bool>? PluginOrigin { get; init; }
}

/// <summary>
/// 跨平台媒体播放引擎契约（Windows 由 LibVLC 实现，Android 由 Media3 ExoPlayer 实现）。
/// 所有事件携带对应媒体请求的代次号（Generation），供 AudioService 丢弃快速切歌后的陈旧回调。
/// </summary>
public interface IPlaybackEngine : IDisposable
{
    event Action<int>? Playing;
    event Action<int>? Paused;
    event Action<int>? Stopped;
    event Action<int>? EncounteredError;
    event Action<int>? EndReached;
    event Action<int, string>? LiveMetadataChanged;
    event Action<int, TrackMediaInfo>? MediaInfoParsed;

    void OpenAndPlay(PlaybackMediaRequest request);
    void Play();
    void Pause();
    void Stop();
    void Seek(long positionMs);
    void SetRate(float rate);
    void SetVolume(int volumePercent);
    long GetPositionMs();
    // Unknown or live durations must never trigger an early fade.
    long GetDurationMs() => 0;
}

/// <summary>无硬件占位播放引擎（仅用于核心层无音频硬件的单元测试）。</summary>
public sealed class NullPlaybackEngine : IPlaybackEngine
{
    public event Action<int>? Playing { add { } remove { } }
    public event Action<int>? Paused { add { } remove { } }
    public event Action<int>? Stopped { add { } remove { } }
    public event Action<int>? EncounteredError { add { } remove { } }
    public event Action<int>? EndReached { add { } remove { } }
    public event Action<int, string>? LiveMetadataChanged { add { } remove { } }
    public event Action<int, TrackMediaInfo>? MediaInfoParsed { add { } remove { } }

    public void OpenAndPlay(PlaybackMediaRequest request) { }
    public void Play() { }
    public void Pause() { }
    public void Stop() { }
    public void Seek(long positionMs) { }
    public void SetRate(float rate) { }
    public void SetVolume(int volumePercent) { }
    public long GetPositionMs() => 0;
    public void Dispose() { }
}
