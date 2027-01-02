using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// Windows 桌面端媒体播放引擎实现（基于 LibVLCSharp）。
/// 保留原有 LibVLC 全局串行初始化/销毁、旧 Media 延迟释放、HTTP 播放头与轨道信息采集机制。
/// </summary>
public sealed class LibVlcPlaybackEngine : IPlaybackEngine
{
    private static readonly object LibVlcLifecycleGate = new();
    private const int LocalMediaParseTimeoutMs = 2500;
    private const int NetworkMediaParseTimeoutMs = 8000;

    private readonly LibVLC _libVLC;
    private readonly MediaPlayer _player;
    private Media? _ownedMedia;
    private Task _mediaInfoTask = Task.CompletedTask;
    private PluginMediaInput? _pluginInput;
    internal System.Net.Http.HttpClient? PluginClient { get; init; }
    private readonly CancellationTokenSource _lifetimeCts = new();
    private int _currentGeneration;
    private int _disposed;

    public event Action<int>? Playing;
    public event Action<int>? Paused;
    public event Action<int>? Stopped;
    public event Action<int>? EncounteredError;
    public event Action<int>? EndReached;
    public event Action<int, string>? LiveMetadataChanged;
    public event Action<int, TrackMediaInfo>? MediaInfoParsed;

    public LibVlcPlaybackEngine() : this(Array.Empty<string>())
    {
    }

    internal LibVlcPlaybackEngine(params string[] options)
    {
        // LibVLC 的全局 native 初始化/销毁不是并发安全的；测试、重启窗口或
        // 多个宿主同时创建 AudioService 时必须串行化，否则会在 LibVLCNew 处直接
        // 触发 0xC0000005，而不是一个可捕获的托管异常。
        lock (LibVlcLifecycleGate)
        {
            Core.Initialize();
            _libVLC = new LibVLC(options);
            _player = new MediaPlayer(_libVLC);
        }

        _player.Playing += OnPlayerPlaying;
        _player.Paused += OnPlayerPaused;
        _player.Stopped += OnPlayerStopped;
        _player.EncounteredError += OnPlayerEncounteredError;
        _player.EndReached += OnPlayerEndReached;
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void OpenAndPlay(PlaybackMediaRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IsDisposed)
            return;

        Media? newMedia = null;
        var mediaAssigned = false;
        try
        {
            // 先停止旧媒体再推进代次：旧媒体 Stop() 触发的 Stopped 回调仍携带旧代次，
            // 可被 AudioService 代次守卫精准丢弃，不污染新曲目状态。
            Stop();
            _pluginInput?.Dispose();
            _pluginInput = null;
            if (request.PluginOrigin is { } allowed)
            {
                _pluginInput = new PluginMediaInput(new Uri(request.Source), allowed, PluginClient);
                newMedia = new Media(_libVLC, _pluginInput);
            }
            else newMedia = new Media(_libVLC, request.Source, request.IsUrl ? FromType.FromLocation : FromType.FromPath);
            if (request.IsUrl && request.PluginOrigin == null)
            {
                newMedia.AddOption(":network-caching=5000");
                newMedia.AddOption(":http-reconnect");
                foreach (var headerOption in MediaHttpOptions.Build(request.Headers))
                    newMedia.AddOption(headerOption);
            }

            if (request.ResumePositionMs is > 0)
            {
                var startSeconds = request.ResumePositionMs.Value / 1000.0;
                newMedia.AddOption(string.Create(CultureInfo.InvariantCulture, $":start-time={startSeconds:0.###}"));
            }

            if (request.IsLiveStream && request.IsUrl)
            {
                var mediaRef = newMedia;
                var generation = request.Generation;
                var title = request.TrackTitle;
                mediaRef.MetaChanged += (_, e) =>
                {
                    if (IsDisposed || generation != Volatile.Read(ref _currentGeneration))
                        return;
                    try
                    {
                        if (e.MetadataType is MetadataType.NowPlaying or MetadataType.Title)
                        {
                            var nowPlaying = mediaRef.Meta(MetadataType.NowPlaying);
                            var metaText = string.IsNullOrWhiteSpace(nowPlaying) ? mediaRef.Meta(MetadataType.Title) : nowPlaying;
                            if (!string.IsNullOrWhiteSpace(metaText))
                            {
                                var cleaned = PromptHygiene.StripControlMarkers(metaText).Trim();
                                if (!string.IsNullOrWhiteSpace(cleaned) &&
                                    !string.Equals(cleaned, title, StringComparison.OrdinalIgnoreCase))
                                {
                                    LiveMetadataChanged?.Invoke(generation, cleaned);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Debug(ex, "Failed to read live metadata for {Track}", title);
                    }
                };
            }

            Volatile.Write(ref _currentGeneration, request.Generation);
            _player.Media = newMedia;
            mediaAssigned = true;
            // Media getter 会另建包装，释放它不会释放上次 new Media 持有的引用。
            // 只在替换成功后交还旧实例，且须等异步轨道解析不再访问它。
            if (_ownedMedia != null)
                _ = DisposeMediaAfterDelayAsync(_ownedMedia, _mediaInfoTask, _lifetimeCts.Token);
            _ownedMedia = newMedia;
            _mediaInfoTask = Task.CompletedTask;
            _player.Play();

            if (request.CollectMediaInfo && !request.IsLiveStream && request.PluginOrigin == null)
                _mediaInfoTask = CollectTrackMediaInfoAsync(newMedia, request);
        }
        catch
        {
            if (!mediaAssigned)
            {
                try { newMedia?.Dispose(); } catch { }
            }
            throw;
        }
    }

    public void Play() => _player.Play();
    public void Pause() => _player.SetPause(true);
    public void Stop()
    {
        _pluginInput?.Cancel();
        _player.Stop();
    }
    public void Seek(long positionMs) => _player.Time = positionMs;
    public void SetRate(float rate) => _player.SetRate(rate);
    public void SetVolume(int volumePercent) => _player.Volume = Math.Clamp(volumePercent, 0, 100);
    public long GetPositionMs() => Math.Max(0, _player.Time);
    public long GetDurationMs() => Math.Max(0, _player.Length);

    private void OnPlayerPlaying(object? sender, EventArgs e)
    {
        if (!IsDisposed)
            Playing?.Invoke(Volatile.Read(ref _currentGeneration));
    }

    private void OnPlayerPaused(object? sender, EventArgs e)
    {
        if (!IsDisposed)
            Paused?.Invoke(Volatile.Read(ref _currentGeneration));
    }

    private void OnPlayerStopped(object? sender, EventArgs e)
    {
        if (!IsDisposed)
            Stopped?.Invoke(Volatile.Read(ref _currentGeneration));
    }

    private void OnPlayerEncounteredError(object? sender, EventArgs e)
    {
        if (!IsDisposed)
            EncounteredError?.Invoke(Volatile.Read(ref _currentGeneration));
    }

    private void OnPlayerEndReached(object? sender, EventArgs e)
    {
        if (!IsDisposed)
            EndReached?.Invoke(Volatile.Read(ref _currentGeneration));
    }

    private async Task CollectTrackMediaInfoAsync(Media media, PlaybackMediaRequest request)
    {
        try
        {
            var options = request.IsUrl ? MediaParseOptions.ParseNetwork : MediaParseOptions.ParseLocal;
            var timeoutMs = request.IsUrl ? NetworkMediaParseTimeoutMs : LocalMediaParseTimeoutMs;
            await media.Parse(options, timeoutMs, _lifetimeCts.Token);
            if (IsDisposed || request.Generation != Volatile.Read(ref _currentGeneration))
                return;

            var audioTrack = media.Tracks.FirstOrDefault(t => t.TrackType == TrackType.Audio);
            if (audioTrack.Codec == 0)
                return;

            var codec = MediaCodecNames.ToShortName(audioTrack.Codec);
            if (codec == null)
            {
                var description = media.CodecDescription(TrackType.Audio, audioTrack.Codec);
                codec = string.IsNullOrWhiteSpace(description) ? $"0x{audioTrack.Codec:X8}" : description;
            }

            var bitrateKbps = audioTrack.Bitrate > 0
                ? (int)Math.Round(audioTrack.Bitrate / 1000d)
                : (int?)null;
            var audio = audioTrack.Data.Audio;
            MediaInfoParsed?.Invoke(
                request.Generation,
                new TrackMediaInfo(
                    request.TrackId,
                    codec,
                    bitrateKbps,
                    audio.Rate > 0 ? (int)audio.Rate : null,
                    audio.Channels > 0 ? (int)audio.Channels : null));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Skipped collecting media info for {Track}", request.TrackTitle);
        }
    }

    private static async Task DisposeMediaAfterDelayAsync(Media media, Task parsing, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        await parsing.ConfigureAwait(false);
        try { media.Dispose(); } catch (Exception ex) { Log.Debug(ex, "Media release failed"); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCts.Cancel();
        _player.Playing -= OnPlayerPlaying;
        _player.Paused -= OnPlayerPaused;
        _player.Stopped -= OnPlayerStopped;
        _player.EncounteredError -= OnPlayerEncounteredError;
        _player.EndReached -= OnPlayerEndReached;

        Log.Information("Shutdown trace: audio player dispose entered, waiting for locks");
        var lockSw = System.Diagnostics.Stopwatch.StartNew();
        lock (LibVlcLifecycleGate)
        {
            lockSw.Stop();
            Log.Information("Shutdown trace: audio player locks acquired in {Ms}ms", lockSw.ElapsedMilliseconds);
            var stopSw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Stop();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "LibVLC player stop failed during shutdown");
            }
            finally
            {
                stopSw.Stop();
                Log.Information("Shutdown trace: libvlc player stopped in {Ms}ms (audio ends here)", stopSw.ElapsedMilliseconds);
            }

            try
            {
                if (_ownedMedia != null)
                    _ = DisposeMediaAfterDelayAsync(_ownedMedia, _mediaInfoTask, _lifetimeCts.Token);
                _ownedMedia = null;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "LibVLC current media dispose failed during shutdown");
            }

            try
            {
                _player.Dispose();
                _pluginInput?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "LibVLC player dispose failed during shutdown");
            }

            try
            {
                _libVLC.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "LibVLC instance dispose failed during shutdown");
            }
        }
    }
}
