using Android.Content;
using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AIRadio.Desktop.Services;
using Media3AudioAttributes = AndroidX.Media3.Common.AudioAttributes;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android 双 ExoPlayer 方案的人声输出实现（实现 AIRadio.Core 的 ITtsOutput）。
/// 通过 ByteArrayDataSource 内存直播合成音频字节，免临时文件落盘并严格按 sessionId 防串台。
/// </summary>
public sealed class AndroidTtsOutput : Java.Lang.Object, ITtsOutput, IPlayerListener
{
    private const string LogTag = "TuanRadioTts";

    private readonly Handler _mainHandler = new(Looper.MainLooper!);
    private readonly IExoPlayer _voicePlayer;
    private readonly object _stateGate = new();
    private MemoryDataSourceFactory? _activeDataSource;
    private int _activeSessionId;
    private volatile bool _isPlaying;
    private int _disposed;

    public bool IsPlaying => _isPlaying;

    public event Action<float>? LevelChanged;
    public event Action<int, Exception?>? PlaybackStopped;

    public AndroidTtsOutput(Context context, PcmSpectrumInput? spectrumInput = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var appContext = context.ApplicationContext ?? context;

        using var attrBuilder = new Media3AudioAttributes.Builder();
        attrBuilder.SetContentType(C.AudioContentTypeSpeech);
        using var attrs = attrBuilder.Build();
        using var builder = new ExoPlayerBuilder(appContext);
        builder.SetAudioAttributes(attrs!, false);
        // DJ 的声音也进频谱：和桌面端回环采集一样，说话时频谱跟着人声走
        if (spectrumInput is not null)
            builder.SetRenderersFactory(AndroidSpectrumTap.CreateRenderersFactory(appContext, spectrumInput));
        _voicePlayer = builder.Build() ?? throw new InvalidOperationException("Media3 failed to build TTS ExoPlayer.");
        _voicePlayer.AddListener(this);
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Start(byte[] audioData, string extension, int sessionId, float volume)
    {
        ArgumentNullException.ThrowIfNull(audioData);
        if (IsDisposed || audioData.Length == 0)
            return;

        lock (_stateGate)
        {
            _activeSessionId = sessionId;
            _isPlaying = true;
        }

        var safeExt = string.IsNullOrWhiteSpace(extension) ? ".mp3" : extension;
        var gain = Math.Clamp(volume, 0f, 1f);

        RunOnMain(() =>
        {
            if (IsDisposed)
                return;

            lock (_stateGate)
            {
                if (_activeSessionId != sessionId)
                    return;
            }

            try
            {
                _voicePlayer.Stop();
                _voicePlayer.ClearMediaItems();
                var factory = _activeDataSource = new MemoryDataSourceFactory(audioData);
                using var item = MediaItem.FromUri($"memory:///tts{safeExt}");
                using var sourceFactory = new ProgressiveMediaSource.Factory(factory);
                using var source = sourceFactory.CreateMediaSource(item);
                _voicePlayer.Volume = gain;
                _voicePlayer.SetMediaSource(source);
                _voicePlayer.Prepare();
                _voicePlayer.Play();
                LevelChanged?.Invoke(0.65f);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(LogTag, $"TTS ExoPlayer start failed: {ex.GetType().Name}");
                CompleteSession(sessionId, ex);
            }
        });
    }

    public void Pause()
    {
        if (IsDisposed)
            return;

        _isPlaying = false;
        LevelChanged?.Invoke(0f);
        RunOnMain(() =>
        {
            if (!IsDisposed)
                _voicePlayer.Pause();
        });
    }

    public void Resume()
    {
        if (IsDisposed)
            return;

        RunOnMain(() =>
        {
            if (!IsDisposed && _voicePlayer.MediaItemCount > 0)
            {
                _isPlaying = true;
                _voicePlayer.Play();
            }
        });
    }

    public void Stop()
    {
        lock (_stateGate)
        {
            _activeSessionId = 0;
            _isPlaying = false;
        }

        LevelChanged?.Invoke(0f);
        if (IsDisposed)
            return;

        RunOnMain(() =>
        {
            if (IsDisposed)
                return;

            try
            {
                _voicePlayer.Pause();
                _voicePlayer.Stop();
                _voicePlayer.ClearMediaItems();
            }
            catch { }

            GC.KeepAlive(_activeDataSource);
            _activeDataSource = null;
        });
    }

    public void SetVolume(float volume)
    {
        if (IsDisposed)
            return;

        var gain = Math.Clamp(volume, 0f, 1f);
        RunOnMain(() =>
        {
            if (!IsDisposed)
                _voicePlayer.Volume = gain;
        });
    }

    public void OnPlaybackStateChanged(int playbackState)
    {
        if (IsDisposed)
            return;

        if (playbackState == AndroidPlaybackEngine.StateEnded)
        {
            int sessionId;
            lock (_stateGate)
            {
                sessionId = _activeSessionId;
            }
            if (sessionId != 0)
                CompleteSession(sessionId, null);
        }
    }

    public void OnPlayerError(PlaybackException? error)
    {
        if (IsDisposed)
            return;

        int sessionId;
        lock (_stateGate)
        {
            sessionId = _activeSessionId;
        }
        if (sessionId != 0)
            CompleteSession(sessionId, new InvalidOperationException(error?.Message ?? "TTS playback error"));
    }

    private void CompleteSession(int sessionId, Exception? error)
    {
        lock (_stateGate)
        {
            if (_activeSessionId != sessionId)
                return;
            _activeSessionId = 0;
            _isPlaying = false;
        }

        LevelChanged?.Invoke(0f);
        RunOnMain(() =>
        {
            if (!IsDisposed)
            {
                try
                {
                    _voicePlayer.Stop();
                    _voicePlayer.ClearMediaItems();
                }
                catch { }
            }
            GC.KeepAlive(_activeDataSource);
            _activeDataSource = null;
        });

        Task.Run(() => PlaybackStopped?.Invoke(sessionId, error));
    }

    private void RunOnMain(Action action)
    {
        if (ReferenceEquals(Looper.MyLooper(), Looper.MainLooper))
            action();
        else
            _mainHandler.Post(action);
    }

    private void RunOnMainAndWait(Action action, TimeSpan timeout)
    {
        if (ReferenceEquals(Looper.MyLooper(), Looper.MainLooper))
        {
            action();
            return;
        }

        using var done = new ManualResetEventSlim(false);
        _mainHandler.Post(() =>
        {
            try { action(); }
            finally { done.Set(); }
        });
        done.Wait(timeout);
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            base.Dispose(disposing);
            return;
        }

        if (disposing)
        {
            Stop();
            // 等待主线程完成 RemoveListener 与 ExoPlayer 释放，再由 base.Dispose 释放本对象 Java peer
            RunOnMainAndWait(() =>
            {
                _voicePlayer.RemoveListener(this);
                try { _voicePlayer.Stop(); } catch { }
                try { _voicePlayer.Release(); } catch { }
                _voicePlayer.Dispose();
                _mainHandler.Dispose();
            }, TimeSpan.FromSeconds(2));
        }

        base.Dispose(disposing);
    }

    private sealed class MemoryDataSourceFactory(byte[] bytes) : Java.Lang.Object, IDataSourceFactory
    {
        public IDataSource CreateDataSource() => new ByteArrayDataSource(bytes);
    }
}
