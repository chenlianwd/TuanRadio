using Android.Content;
using Android.Media;
using Android.OS;
using AndroidX.Core.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AIRadio.Desktop.Services;
using NativeAudioAttributes = Android.Media.AudioAttributes;
using Media3AudioAttributes = AndroidX.Media3.Common.AudioAttributes;
using MediaMetadata = AndroidX.Media3.Common.MediaMetadata;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android Media3 ExoPlayer 媒体播放引擎实现（实现 AIRadio.Core 的 IPlaybackEngine）。
/// 严格保证所有 ExoPlayer 调用在 MainLooper 执行，集成音频焦点、拔耳机防外放、HTTPS 防降级重定向与代次防串台。
/// </summary>
public sealed class AndroidPlaybackEngine : Java.Lang.Object, IPlaybackEngine, IPlayerListener
{
    private const string LogTag = "TuanRadioEngine";
    // Media3 Player.STATE_* 常量
    internal const int StateIdle = 1;
    internal const int StateBuffering = 2;
    internal const int StateReady = 3;
    internal const int StateEnded = 4;

    private readonly Context _context;
    private readonly Func<Uri, bool> _allowedPrivateStream;
    private readonly AudioManager _audioManager;
    private readonly Handler _mainHandler = new(Looper.MainLooper!);
    private readonly IExoPlayer _player;
    private readonly NoisyReceiver _noisyReceiver;
    private readonly Java.Lang.Runnable _positionPollRunnable;
    private readonly Java.Lang.Runnable _callCheck;
    private readonly HttpClient _publicMediaClient = AndroidCheckedMediaDataSource.CreateClient(allowPrivateNetwork: false);
    private readonly HttpClient _customRadioClient = AndroidCheckedMediaDataSource.CreateClient(allowPrivateNetwork: true);

    private AudioFocusRequestClass? _focusRequest;
    private FocusListener? _focusListener;
    private readonly CallModeListener? _callModeListener;
    private bool _noisyRegistered;
    private readonly PlaybackFocusState _focus = new();
    private volatile bool _isBuffering;
    private int _currentGeneration;
    private string _currentTrackId = string.Empty;
    private string _currentTrackTitle = string.Empty;
    private bool _currentIsLiveStream;
    private bool _mediaInfoEmitted;
    private long _cachedPositionMs;
    private long _cachedDurationMs;
    private int _disposed;

    public bool IsBuffering => _isBuffering;

    public event Action<int>? Playing;
    public event Action<int>? Paused;
    public event Action<int>? Stopped;
    public event Action<int>? EncounteredError;
    public event Action<int>? EndReached;
    public event Action<int, string>? LiveMetadataChanged;
    public event Action<int, TrackMediaInfo>? MediaInfoParsed;
    public event Action<bool>? BufferingChanged;

    internal IExoPlayer UnderlyingPlayer => _player;

    public AndroidPlaybackEngine(
        Context context,
        Func<Uri, bool> allowedPrivateStream,
        PcmSpectrumInput? spectrumInput = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _allowedPrivateStream = allowedPrivateStream;
        _context = context.ApplicationContext ?? context;
        _audioManager = (AudioManager?)_context.GetSystemService(Context.AudioService)
            ?? throw new InvalidOperationException("Android AudioManager is unavailable.");

        using var http = new DefaultHttpDataSource.Factory();
        http.SetAllowCrossProtocolRedirects(false);
        using var dataSource = new DefaultDataSource.Factory(_context, http);
        using var mediaSources = new DefaultMediaSourceFactory(dataSource);
        using var builder = new ExoPlayerBuilder(_context);
        builder.SetMediaSourceFactory(mediaSources);
        builder.SetAudioAttributes(Media3AudioAttributes.Default, false);
        // 频谱要的是解码出来的 PCM：只把音频输出换成带旁路的那个，解码与输出照默认
        if (spectrumInput is not null)
            builder.SetRenderersFactory(AndroidSpectrumTap.CreateRenderersFactory(_context, spectrumInput));
        _player = builder.Build() ?? throw new InvalidOperationException("Media3 failed to build ExoPlayer.");
        _callCheck = new Java.Lang.Runnable(CheckCallOnMain);
        _positionPollRunnable = new Java.Lang.Runnable(PollPositionOnMain);
        _player.AddListener(this);

        _noisyReceiver = new NoisyReceiver(this);
        using var filter = new IntentFilter(AudioManager.ActionAudioBecomingNoisy);
        ContextCompat.RegisterReceiver(_context, _noisyReceiver, filter, ContextCompat.ReceiverNotExported);
        _noisyRegistered = true;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            // 部分系统切入通话模式时会记下失焦，却不向播放器分发回调。
            try
            {
                var listener = new CallModeListener(this);
                _audioManager.AddOnModeChangedListener(_context.MainExecutor!, listener);
                _callModeListener = listener;
            }
            catch (Java.Lang.RuntimeException ex)
            {
                global::Android.Util.Log.Warn(LogTag, $"Call mode listener unavailable: {ex.GetType().Name}");
            }
        }
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void OpenAndPlay(PlaybackMediaRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IsDisposed)
            return;

        RunOnMain(() =>
        {
            if (IsDisposed)
                return;

            // 先停旧媒体再推进代次：旧媒体 Stop 期间的回调携带旧代次，可被 AudioService 丢弃
            _player.Stop();
            Volatile.Write(ref _currentGeneration, request.Generation);
            _currentTrackId = request.TrackId;
            _currentTrackTitle = request.TrackTitle;
            _currentIsLiveStream = request.IsLiveStream;
            _mediaInfoEmitted = false;
            Interlocked.Exchange(ref _cachedPositionMs, request.ResumePositionMs ?? 0);
            Interlocked.Exchange(ref _cachedDurationMs, 0);
            SetBuffering(true);

            try
            {
                using var metadataBuilder = new MediaMetadata.Builder();
                metadataBuilder.SetTitle(request.TrackTitle);
                if (!string.IsNullOrWhiteSpace(request.TrackArtist))
                    metadataBuilder.SetArtist(request.TrackArtist);
                if (!string.IsNullOrWhiteSpace(request.TrackAlbum))
                    metadataBuilder.SetAlbumTitle(request.TrackAlbum);
                using var itemBuilder = new MediaItem.Builder();
                itemBuilder.SetUri(request.Source);
                itemBuilder.SetMediaId(request.TrackId);
                itemBuilder.SetMediaMetadata(metadataBuilder.Build()!);
                using var item = itemBuilder.Build()!;

                var privateMusic = string.Equals(request.MusicProviderId, "opensubsonic", StringComparison.OrdinalIgnoreCase);
                if (request.PluginOrigin != null)
                {
                    var factory = new AndroidCheckedMediaDataSource.Factory(_publicMediaClient, request.PluginOrigin);
                    using var mediaSourceFactory = new DefaultMediaSourceFactory(factory);
                    using var source = mediaSourceFactory.CreateMediaSource(item);
                    _player.SetMediaSource(source);
                }
                else if (request.IsUrl && (request.IsLiveStream || request.IsPodcastEpisode || privateMusic))
                {
                    // 私有曲库仅允许当前配置的 stream 端点，逐跳复查，撤销后拒绝旧队列直链。
                    var client = privateMusic || (request.IsUserConfiguredRadio && !request.IsPodcastEpisode)
                        ? _customRadioClient : _publicMediaClient;
                    var factory = new AndroidCheckedMediaDataSource.Factory(client, privateMusic ? _allowedPrivateStream : null);
                    using var mediaSourceFactory = new DefaultMediaSourceFactory(factory);
                    using var source = mediaSourceFactory.CreateMediaSource(item);
                    _player.SetMediaSource(source);
                }
                else if (request.IsUrl)
                {
                    using var http = new DefaultHttpDataSource.Factory();
                    http.SetAllowCrossProtocolRedirects(false);
                    var props = BuildHttpProperties(request.Headers, out var userAgent);
                    if (!string.IsNullOrWhiteSpace(userAgent))
                        http.SetUserAgent(userAgent);
                    if (props.Count > 0)
                        http.SetDefaultRequestProperties(props);

                    using var ds = new DefaultDataSource.Factory(_context, http);
                    using var mediaSourceFactory = new DefaultMediaSourceFactory(ds);
                    using var source = mediaSourceFactory.CreateMediaSource(item);
                    _player.SetMediaSource(source);
                }
                else
                {
                    _player.SetMediaItem(item);
                }

                if (request.ResumePositionMs is > 0)
                    _player.SeekTo(request.ResumePositionMs.Value);

                // 先保留这次选曲和进度。系统拒绝焦点时不取流、不换源或跳歌，
                // 等用户再次点播放，由 Play 重新申请焦点并准备当前媒体。
                if (!RequestAudioFocusOnMain())
                {
                    _player.Pause();
                    SetBuffering(false);
                    global::Android.Util.Log.Warn(LogTag, "Audio focus denied; keeping selection paused");
                    Paused?.Invoke(request.Generation);
                    return;
                }

                _player.Prepare();
                _focus.OnPlayRequested();
                _player.Play();
                SyncBufferingAfterPlay();
            }
            catch (Exception ex)
            {
                SetBuffering(false);
                AbandonAudioFocusOnMain();
                global::Android.Util.Log.Warn(LogTag, $"OpenAndPlay failed: {ex.GetType().Name}");
                EncounteredError?.Invoke(request.Generation);
            }
        });
    }

    public void Play()
    {
        if (IsDisposed)
            return;

        RunOnMain(() =>
        {
            if (IsDisposed || _player.MediaItemCount == 0)
                return;

            if (!RequestAudioFocusOnMain())
                return;

            if (_player.PlaybackState == StateIdle)
                _player.Prepare();
            else if (_player.PlaybackState == StateEnded)
                _player.SeekToDefaultPosition();

            _focus.OnPlayRequested();
            _player.Play();
            SyncBufferingAfterPlay();
        });
    }

    public void Pause()
    {
        if (IsDisposed)
            return;

        RunOnMain(() =>
        {
            if (IsDisposed)
                return;

            PauseOnMain(releaseFocus: true);
        });
    }

    private void PauseOnMain(bool releaseFocus)
    {
        // 在缓冲阶段还没出声，Media3 不会发出 IsPlaying 从真到假的通知。
        var notify = PlaybackFocusState.NeedsPauseNotification(_player.PlayWhenReady,
            _player.PlaybackState == StateBuffering);
        var generation = Volatile.Read(ref _currentGeneration);
        if (_player.IsPlaying)
            Interlocked.Exchange(ref _cachedPositionMs, Math.Max(0, _player.CurrentPosition));
        SetBuffering(false);
        _player.Pause();
        if (releaseFocus) AbandonAudioFocusOnMain();
        if (notify) Paused?.Invoke(generation);
    }

    public void Stop()
    {
        if (IsDisposed)
            return;

        RunOnMain(() =>
        {
            if (IsDisposed)
                return;

            SetBuffering(false);
            _player.Stop();
            AbandonAudioFocusOnMain();
        });
    }

    public void Seek(long positionMs)
    {
        if (IsDisposed)
            return;

        var clamped = Math.Max(0, positionMs);
        Interlocked.Exchange(ref _cachedPositionMs, clamped);
        RunOnMain(() =>
        {
            if (!IsDisposed)
                _player.SeekTo(clamped);
        });
    }

    public void SetRate(float rate)
    {
        if (IsDisposed)
            return;

        var safeRate = Math.Clamp(float.IsFinite(rate) && rate > 0f ? rate : 1.0f, 0.5f, 2.5f);
        RunOnMain(() =>
        {
            if (!IsDisposed)
                _player.SetPlaybackSpeed(safeRate);
        });
    }

    public void SetVolume(int volumePercent)
    {
        if (IsDisposed)
            return;

        var gain = Math.Clamp(volumePercent, 0, 100) / 100f;
        RunOnMain(() =>
        {
            if (IsDisposed)
                return;
            _focus.TargetVolume = gain;
            _player.Volume = _focus.Volume;
        });
    }

    public long GetPositionMs() => Math.Max(0, Interlocked.Read(ref _cachedPositionMs));
    public long GetDurationMs() => Interlocked.Read(ref _cachedDurationMs);

    public void OnIsPlayingChanged(bool isPlaying)
    {
        if (IsDisposed)
            return;

        // Media3 在主线程通知。暂停、缓冲和待机时无需定时唤醒读取进度。
        _mainHandler.RemoveCallbacks(_positionPollRunnable);
        var gen = Volatile.Read(ref _currentGeneration);
        if (isPlaying)
        {
            PollPositionOnMain();
            SetBuffering(false);
            Playing?.Invoke(gen);
        }
        else if (_player.PlaybackState == StateReady && !_player.PlayWhenReady)
        {
            SetBuffering(false);
            Paused?.Invoke(gen);
        }
    }

    public void OnPlaybackStateChanged(int playbackState)
    {
        if (IsDisposed)
            return;

        var gen = Volatile.Read(ref _currentGeneration);
        if (playbackState == StateBuffering)
        {
            SetBuffering(_player.PlayWhenReady);
        }
        else if (playbackState == StateReady)
        {
            SetBuffering(false);
        }
        else if (playbackState == StateEnded)
        {
            SetBuffering(false);
            AbandonAudioFocusOnMain();
            EndReached?.Invoke(gen);
        }
        else if (playbackState == StateIdle)
        {
            SetBuffering(false);
            Stopped?.Invoke(gen);
        }
    }

    public void OnPlayerError(PlaybackException? error)
    {
        if (IsDisposed)
            return;

        SetBuffering(false);
        global::Android.Util.Log.Warn(LogTag, $"ExoPlayer error code={error?.ErrorCode} msg={error?.Message}");
        AbandonAudioFocusOnMain();
        EncounteredError?.Invoke(Volatile.Read(ref _currentGeneration));
    }

    private void SetBuffering(bool buffering)
    {
        if (_isBuffering == buffering)
            return;
        _isBuffering = buffering;
        BufferingChanged?.Invoke(buffering);
    }

    // 刚表示了「要播」：还停在缓冲态就把缓冲标志补上。
    // Prepare 会在返回前同步派发缓冲回调，那时 PlayWhenReady 还是上一首留下的值，回调里读不准
    private void SyncBufferingAfterPlay()
    {
        if (_player.PlaybackState == StateBuffering)
            SetBuffering(true);
    }

    public void OnMediaMetadataChanged(MediaMetadata? mediaMetadata)
    {
        if (IsDisposed || !_currentIsLiveStream || mediaMetadata is null)
            return;

        var raw = mediaMetadata.Title?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var cleaned = PromptHygiene.StripControlMarkers(raw).Trim();
        if (!string.IsNullOrWhiteSpace(cleaned) &&
            !string.Equals(cleaned, _currentTrackTitle, StringComparison.OrdinalIgnoreCase))
        {
            LiveMetadataChanged?.Invoke(Volatile.Read(ref _currentGeneration), cleaned);
        }
    }

    public void OnTracksChanged(Tracks? tracks)
    {
        if (IsDisposed || _mediaInfoEmitted || _currentIsLiveStream || tracks is null)
            return;

        var groups = tracks.Groups;
        if (groups is null)
            return;

        var groupCount = groups.Size();
        for (var i = 0; i < groupCount; i++)
        {
            if (groups.Get(i) is not Tracks.Group group || group.Type != C.TrackTypeAudio || !group.IsSelected)
                continue;

            for (var t = 0; t < group.Length; t++)
            {
                if (!group.IsTrackSelected(t))
                    continue;

                var format = group.GetTrackFormat(t);
                if (format is null)
                    continue;

                _mediaInfoEmitted = true;
                var codec = NormalizeMimeToCodec(format.SampleMimeType);
                int? bitrateKbps = format.Bitrate > 0 ? (int)Math.Round(format.Bitrate / 1000d) : null;
                int? sampleRate = format.SampleRate > 0 ? format.SampleRate : null;
                int? channels = format.ChannelCount > 0 ? format.ChannelCount : null;
                MediaInfoParsed?.Invoke(
                    Volatile.Read(ref _currentGeneration),
                    new TrackMediaInfo(_currentTrackId, codec, bitrateKbps, sampleRate, channels));
                return;
            }
        }
    }

    private bool _foreground;

    internal void SetForegroundActive(bool active)
    {
        if (IsDisposed || active == _foreground) return;
        _foreground = active;
        if (!active || !_player.IsPlaying) return;
        _mainHandler.RemoveCallbacks(_positionPollRunnable);
        PollPositionOnMain();
    }

    private void PollPositionOnMain()
    {
        if (IsDisposed)
            return;

        try
        {
            if (!_player.IsPlaying) return;
            Interlocked.Exchange(ref _cachedPositionMs, Math.Max(0, _player.CurrentPosition));
            Interlocked.Exchange(ref _cachedDurationMs, Math.Max(0, _player.Duration));
        }
        catch { }

        if (!IsDisposed)
            _mainHandler.PostDelayed(_positionPollRunnable, _foreground ? 400 : 1000);
    }

    private Mode? ReadMode()
    {
        try { return _audioManager.Mode; }
        catch (Java.Lang.RuntimeException) { return null; }
    }

    private bool? IsCallActive => ReadMode() switch
    {
        Mode.Normal => false,
        Mode.InCall or Mode.InCommunication => true,
        _ => null
    };

    // 老系统没有模式监听器，部分设备也会漏发模式或焦点回调。
    private void CheckCallOnMain()
    {
        if (IsDisposed || _focusRequest == null) return;
        if (ReadMode() is { } mode && (mode is Mode.InCall or Mode.InCommunication || _focus.WaitingForCallEnd))
            OnCallModeChanged((int)mode);
        if (!IsDisposed && _focusRequest != null)
            _mainHandler.PostDelayed(_callCheck, 2000);
    }

    private bool RequestAudioFocusOnMain()
    {
        if (IsCallActive == true)
        {
            AbandonAudioFocusOnMain();
            return false;
        }
        if (_focusRequest is not null)
            return true;

        using var attrBuilder = new NativeAudioAttributes.Builder();
        attrBuilder.SetUsage(AudioUsageKind.Media);
        attrBuilder.SetContentType(AudioContentType.Music);
        using var attrs = attrBuilder.Build();
        var listener = new FocusListener(this);
        using var builder = new AudioFocusRequestClass.Builder(AudioFocus.Gain);
        builder.SetAudioAttributes(attrs!);
        builder.SetOnAudioFocusChangeListener(listener, _mainHandler);
        builder.SetWillPauseWhenDucked(false);
        var req = builder.Build();
        if (req is null)
            return false;

        if (_audioManager.RequestAudioFocus(req) != AudioFocusRequest.Granted)
        {
            req.Dispose();
            return false;
        }

        _focusRequest = req;
        _focusListener = listener;
        _mainHandler.PostDelayed(_callCheck, 2000);
        return true;
    }

    private void AbandonAudioFocusOnMain()
    {
        if (_focusRequest is not { } req)
            return;

        _mainHandler.RemoveCallbacks(_callCheck);
        _focus.Reset();
        _player.Volume = _focus.Volume;
        _focusRequest = null;
        _focusListener = null;
        try { _audioManager.AbandonAudioFocusRequest(req); } catch { }
        req.Dispose();
    }

    private void OnCallModeChanged(int mode)
    {
        if (IsDisposed || _focusRequest is null)
            return;

        if ((Mode)mode is Mode.InCall or Mode.InCommunication)
        {
            if (_player.PlayWhenReady || _focus.PendingResume)
                _focus.SuspendForCall();
            if (_player.PlayWhenReady)
                PauseOnMain(releaseFocus: false);
        }
        // 回调在主线程排队期间，系统可能已进入下一次通话。
        else if ((Mode)mode == Mode.Normal && _focus.PendingResume && _focus.EndCall(IsCallActive))
        {
            _player.Play();
            SyncBufferingAfterPlay();
        }
    }

    private void OnAudioFocusChanged(FocusListener listener, AudioFocus focus)
    {
        if (IsDisposed || !ReferenceEquals(listener, _focusListener))
            return;

        switch (focus)
        {
            case AudioFocus.Loss:
                PauseOnMain(releaseFocus: true);
                break;
            case AudioFocus.LossTransient:
                if (_player.PlayWhenReady || _focus.PendingResume)
                    _focus.Suspend();
                if (_player.PlayWhenReady)
                    PauseOnMain(releaseFocus: false);
                break;
            case AudioFocus.LossTransientCanDuck:
                if (_player.PlayWhenReady)
                {
                    _focus.Duck();
                    _player.Volume = _focus.Volume;
                }
                break;
            case AudioFocus.Gain:
                var resume = _focus.Gain(IsCallActive);
                _player.Volume = _focus.Volume;
                if (resume)
                {
                    _player.Play();
                    SyncBufferingAfterPlay();
                }
                break;
        }
    }

    private void OnBecomingNoisy()
    {
        if (!IsDisposed)
            Pause();
    }

    private void RunOnMain(Action action)
    {
        if (ReferenceEquals(Looper.MyLooper(), Looper.MainLooper))
            action();
        else
            _mainHandler.Post(action);
    }

    private static Dictionary<string, string> BuildHttpProperties(
        AIRadio.Desktop.Services.Music.PlaybackHeaders? headers,
        out string? userAgent)
    {
        userAgent = null;
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
            return props;

        if (!string.IsNullOrWhiteSpace(headers.UserAgent) && !ContainsCrlf(headers.UserAgent))
            userAgent = headers.UserAgent.Trim();
        if (headers.Referer is not null)
            props["Referer"] = headers.Referer.AbsoluteUri;
        if (!string.IsNullOrWhiteSpace(headers.Cookie) && !ContainsCrlf(headers.Cookie))
            props["Cookie"] = headers.Cookie.Trim();

        return props;
    }

    private static bool ContainsCrlf(string value)
        => value.Contains('\r') || value.Contains('\n');

    private static string? NormalizeMimeToCodec(string? mime) => mime?.ToLowerInvariant() switch
    {
        "audio/mpeg" => "MP3",
        "audio/mp4a-latm" or "audio/aac" => "AAC",
        "audio/flac" => "FLAC",
        "audio/opus" => "OPUS",
        "audio/vorbis" => "OGG",
        "audio/raw" => "PCM",
        null or "" => null,
        _ => mime.Replace("audio/", string.Empty, StringComparison.OrdinalIgnoreCase).ToUpperInvariant()
    };

    private void RunOnMainAndWait(Action action)
    {
        if (ReferenceEquals(Looper.MyLooper(), Looper.MainLooper))
        {
            action();
            return;
        }

        using var done = new ManualResetEventSlim(false);
        // AudioService already bounds the UI thread's wait. Never release the listener's
        // Java peer while a posted RemoveListener is still waiting on that same looper.
        if (!_mainHandler.Post(() =>
        {
            try { action(); }
            finally { done.Set(); }
        })) return;
        done.Wait();
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (disposing)
        {
            _publicMediaClient.Dispose();
            _customRadioClient.Dispose();
            // 等待主线程完成 RemoveListener 与 ExoPlayer 释放，再由 base.Dispose 释放本对象 Java peer
            RunOnMainAndWait(() =>
            {
                _mainHandler.RemoveCallbacks(_positionPollRunnable);
                _player.RemoveListener(this);
                if (OperatingSystem.IsAndroidVersionAtLeast(31) && _callModeListener != null)
                {
                    try { _audioManager.RemoveOnModeChangedListener(_callModeListener); } catch { }
                }
                if (_noisyRegistered)
                {
                    _noisyRegistered = false;
                    try { _context.UnregisterReceiver(_noisyReceiver); } catch { }
                }
                AbandonAudioFocusOnMain();
                try { _player.Stop(); } catch { }
                try { _player.Release(); } catch { }
                _player.Dispose();
                _callCheck.Dispose();
                _positionPollRunnable.Dispose();
                _noisyReceiver.Dispose();
                _mainHandler.Dispose();
            });
        }

        base.Dispose(disposing);
    }

    private sealed class CallModeListener(AndroidPlaybackEngine owner)
        : Java.Lang.Object, AudioManager.IOnModeChangedListener
    {
        public void OnModeChanged(int mode) => owner.OnCallModeChanged(mode);
    }

    private sealed class FocusListener(AndroidPlaybackEngine owner)
        : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus focusChange) => owner.OnAudioFocusChanged(this, focusChange);
    }

    private sealed class NoisyReceiver(AndroidPlaybackEngine owner) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == AudioManager.ActionAudioBecomingNoisy)
                owner.OnBecomingNoisy();
        }
    }
}
