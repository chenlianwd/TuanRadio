using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AIRadio.Desktop.Services;

namespace TuanRadio.AndroidSpike;

internal enum NarrationState
{
    Idle,
    Synthesizing,
    Preparing,
    Playing,
    Completed,
    Cancelled,
    SynthesisFailed,
    PlaybackFailed
}

internal sealed class NarrationPlayback : Java.Lang.Object, IPlayerListener
{
    internal const string LogTag = "TuanRadioS2";
    private const string SampleUri = "asset:///s2-voice.wav";
    private const string DemoScript = "你正在收听团子电台。接下来请继续欣赏音乐，感谢你的收听。";
    private const float DuckedGain = 0.25f;
    private const int FadeMs = 200;

    private readonly IExoPlayer _music;
    private readonly IExoPlayer _voice;
    private readonly EdgeTtsService _tts = new();
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly Java.Lang.Runnable _fadeFrame;
    private CancellationTokenSource? _request;
    private NarrationDataSource? _dataSource;
    private bool _awaitingReady;
    private float _gain = 1f;
    private float _fadeFrom;
    private float _fadeTo = 1f;
    private long _fadeStartedAt;
    private Action? _afterFade;

    internal float MusicVolume { get; private set; }
    internal float MusicUnmuteVolume { get; private set; }
    internal event Action<NarrationState>? StateChanged;

    internal NarrationPlayback(IExoPlayer music, IExoPlayer voice)
    {
        _music = music;
        _voice = voice;
        MusicVolume = music.Volume;
        MusicUnmuteVolume = MusicVolume > 0f ? MusicVolume : 1f;
        _fadeFrame = new Java.Lang.Runnable(UpdateFade);
        _voice.AddListener(this);
    }

    internal void SetMusicVolume(float volume)
    {
        if (!float.IsFinite(volume))
            return;

        MusicVolume = Math.Clamp(volume, 0f, 1f);
        if (MusicVolume > 0f)
            MusicUnmuteVolume = MusicVolume;
        _music.Volume = MusicVolume * _gain;
    }

    internal void Start(bool synthesize)
    {
        Cancel();
        var request = _request = new CancellationTokenSource();
        if (synthesize)
        {
            StateChanged?.Invoke(NarrationState.Synthesizing);
            Android.Util.Log.Info(LogTag, "请求 Edge TTS 串场");
            _ = SynthesizeAsync(request);
        }
        else
        {
            Prepare(null);
        }
    }

    private async Task SynthesizeAsync(CancellationTokenSource request)
    {
        var token = request.Token;
        byte[]? mp3 = null;
        try
        {
            mp3 = await Task.Run(() => _tts.SynthesizeAsync(DemoScript, "zh-CN-XiaoxiaoNeural", "neutral", token), token)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested)
                return;

            Android.Util.Log.Warn(LogTag, $"Edge TTS 合成失败（{error.GetType().Name}）");
        }

        using var handler = new Handler(Looper.MainLooper!);
        handler.Post(() =>
        {
            // A replacement, track change or interruption can win while this callback is queued.
            if (!ReferenceEquals(_request, request))
                return;

            if (mp3 is not { Length: > 0 })
                Finish(NarrationState.SynthesisFailed);
            else if (!_music.IsPlaying)
                Cancel();
            else
                Prepare(mp3);
        });
    }

    private void Prepare(byte[]? mp3)
    {
        try
        {
            StateChanged?.Invoke(NarrationState.Preparing);
            _awaitingReady = true;
            if (mp3 is null)
            {
                using var item = MediaItem.FromUri(SampleUri);
                _voice.SetMediaItem(item);
            }
            else
            {
                using var item = MediaItem.FromUri("memory:///narration.mp3");
                var factory = _dataSource = new NarrationDataSource(mp3);
                using var sources = new ProgressiveMediaSource.Factory(factory);
                using var source = sources.CreateMediaSource(item);
                _voice.SetMediaSource(source);
            }

            _voice.Prepare();
        }
        catch (Java.Lang.RuntimeException error)
        {
            Android.Util.Log.Warn(LogTag, $"串场准备失败（{error.GetType().Name}）");
            Finish(NarrationState.PlaybackFailed);
        }
    }

    public void OnPlaybackStateChanged(int playbackState)
    {
        if (_request is null)
            return;

        if (playbackState == SpikeMedia.Ready && _awaitingReady)
        {
            _awaitingReady = false;
            FadeTo(DuckedGain, _voice.Play);
        }
        else if (playbackState == SpikeMedia.Ended)
        {
            Android.Util.Log.Info(LogTag, "串场结束，恢复音乐音量");
            Finish(NarrationState.Completed);
        }
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        if (isPlaying && _request is not null)
        {
            Android.Util.Log.Info(LogTag, "串场开始，音乐已压低");
            StateChanged?.Invoke(NarrationState.Playing);
        }
    }

    public void OnPlayerError(PlaybackException? error)
    {
        Android.Util.Log.Warn(LogTag, $"串场播放失败 code={error?.ErrorCode}");
        Finish(NarrationState.PlaybackFailed);
    }

    internal void Cancel(bool restoreImmediately = false) => Finish(NarrationState.Cancelled, restoreImmediately);

    private void Finish(NarrationState state, bool restoreImmediately = false)
    {
        if (_request is { } request)
        {
            _request = null;
            request.Cancel();
            request.Dispose();
            _awaitingReady = false;
            _voice.Pause();
            _voice.Stop();
            _voice.ClearMediaItems();
            // Media3 owns pending loader work. Let the Android GC bridge release the factory.
            GC.KeepAlive(_dataSource);
            _dataSource = null;
            StateChanged?.Invoke(state);
        }

        if (_gain == 1f && _fadeTo == 1f)
            return;

        if (restoreImmediately || !_music.IsPlaying || _gain == 1f)
        {
            _handler.RemoveCallbacks(_fadeFrame);
            _afterFade = null;
            _fadeTo = _gain = 1f;
            _music.Volume = MusicVolume;
        }
        else if (_fadeTo != 1f)
        {
            FadeTo(1f, null);
        }
    }

    private void FadeTo(float gain, Action? completed)
    {
        _handler.RemoveCallbacks(_fadeFrame);
        _fadeFrom = _gain;
        _fadeTo = gain;
        _fadeStartedAt = SystemClock.ElapsedRealtime();
        _afterFade = completed;
        UpdateFade();
    }

    private void UpdateFade()
    {
        var progress = Math.Clamp((SystemClock.ElapsedRealtime() - _fadeStartedAt) / (float)FadeMs, 0f, 1f);
        _gain = progress == 1f ? _fadeTo : _fadeFrom + (_fadeTo - _fadeFrom) * progress;
        _music.Volume = MusicVolume * _gain;
        if (progress < 1f)
        {
            _handler.PostDelayed(_fadeFrame, 16);
            return;
        }

        var completed = _afterFade;
        _afterFade = null;
        completed?.Invoke();
    }

    internal void Release()
    {
        Cancel(restoreImmediately: true);
        _voice.RemoveListener(this);
        _tts.Dispose();
        _fadeFrame.Dispose();
        _handler.Dispose();
    }

    private sealed class NarrationDataSource(byte[] mp3) : Java.Lang.Object, IDataSourceFactory
    {
        public IDataSource CreateDataSource() => new ByteArrayDataSource(mp3);
    }
}
