using Android.Content;
using Android.Media;
using Android.OS;
using AndroidX.Core.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using NativeAudioAttributes = Android.Media.AudioAttributes;

namespace TuanRadio.AndroidSpike;

internal sealed class SessionAudioFocus : BroadcastReceiver, IPlayerListener
{
    private readonly Context _context;
    private readonly AudioManager _audioManager;
    private readonly IExoPlayer _music;
    private readonly NarrationPlayback _narration;
    private readonly PlaybackObserver _observer;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private AudioFocusRequestClass? _request;
    private FocusListener? _listener;
    private bool _registered;

    internal bool IsSuspended { get; private set; }
    internal event Action? Changed;

    internal SessionAudioFocus(Context context, IExoPlayer music, NarrationPlayback narration, PlaybackObserver observer)
    {
        _context = context;
        _audioManager = (AudioManager?)context.GetSystemService(Context.AudioService)
            ?? throw new InvalidOperationException("Android did not provide an audio manager.");
        _music = music;
        _narration = narration;
        _observer = observer;
    }

    internal void Attach()
    {
        using var filter = new IntentFilter(AudioManager.ActionAudioBecomingNoisy);
        ContextCompat.RegisterReceiver(_context, this, filter, ContextCompat.ReceiverNotExported);
        _registered = true;
        _music.AddListener(this);
        _observer.PlaybackFailedWhileSuspended += Pause;
    }

    internal void SetPlayWhenReady(bool play)
    {
        if (!play)
        {
            Pause();
        }
        else if (!IsSuspended && _music.MediaItemCount > 0 && RequestFocus())
        {
            PlayMusic();
        }
    }

    internal bool CanNarrate => _request is not null && !IsSuspended && _music.IsPlaying;

    private void PlayMusic()
    {
        if (_music.PlaybackState == SpikeMedia.Idle && !_observer.HasPendingRetry)
            _music.Prepare();
        else if (_music.PlaybackState == SpikeMedia.Ended)
            _music.SeekToDefaultPosition();

        if (_request is not null)
            _music.Play();
    }

    private bool RequestFocus()
    {
        if (_request is not null)
            return true;

        using var attributesBuilder = new NativeAudioAttributes.Builder();
        attributesBuilder.SetUsage(AudioUsageKind.Media);
        attributesBuilder.SetContentType(AudioContentType.Music);
        using var attributes = attributesBuilder.Build();
        var listener = new FocusListener(this);
        using var builder = new AudioFocusRequestClass.Builder(AudioFocus.Gain);
        builder.SetAudioAttributes(attributes!);
        builder.SetOnAudioFocusChangeListener(listener, _handler);
        builder.SetWillPauseWhenDucked(true);
        var request = builder.Build() ?? throw new InvalidOperationException("Android could not create a focus request.");
        if (_audioManager.RequestAudioFocus(request) != AudioFocusRequest.Granted)
        {
            request.Dispose();
            Android.Util.Log.Info(NarrationPlayback.LogTag, "系统未授予音频焦点");
            return false;
        }

        _request = request;
        _listener = listener;
        return true;
    }

    private void OnFocusChanged(FocusListener listener, AudioFocus focus)
    {
        if (!ReferenceEquals(listener, _listener))
            return;

        Android.Util.Log.Info(NarrationPlayback.LogTag, $"音频焦点 change={focus}");
        switch (focus)
        {
            case AudioFocus.Loss:
                Pause();
                break;
            case AudioFocus.LossTransient:
            case AudioFocus.LossTransientCanDuck:
                if (_music.PlayWhenReady)
                {
                    IsSuspended = true;
                    _observer.SuspendForAudioFocus();
                    _music.Pause();
                    _narration.Cancel(restoreImmediately: true);
                    Changed?.Invoke();
                }
                break;
            case AudioFocus.Gain when IsSuspended:
                IsSuspended = false;
                PlayMusic();
                _observer.EndAudioFocusSuspension(resumeMusic: true);
                Changed?.Invoke();
                break;
        }
    }

    private void Pause()
    {
        var wasSuspended = IsSuspended;
        IsSuspended = false;
        if (wasSuspended)
            _observer.EndAudioFocusSuspension(resumeMusic: false);
        _music.Pause();
        _narration.Cancel(restoreImmediately: true);
        AbandonFocus();
        if (wasSuspended)
            Changed?.Invoke();
    }

    private void AbandonFocus()
    {
        if (_request is not { } request)
            return;

        _request = null;
        _listener = null;
        _audioManager.AbandonAudioFocusRequest(request);
        request.Dispose();
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action == AudioManager.ActionAudioBecomingNoisy)
            Pause();
    }

    public void OnPlayWhenReadyChanged(bool playWhenReady, int reason)
    {
        // The S1 retry observer pauses music after the last retry or a terminal error.
        if (!playWhenReady && !IsSuspended)
        {
            _narration.Cancel(restoreImmediately: true);
            AbandonFocus();
        }
    }

    public void OnPlaybackStateChanged(int state)
    {
        if (state == SpikeMedia.Ended)
            Pause();
    }

    public void OnMediaItemTransition(MediaItem? mediaItem, int reason)
    {
        _narration.Cancel();
        if (mediaItem is null)
            Pause();
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        if (!isPlaying)
            _narration.Cancel(restoreImmediately: true);
    }

    internal void Release()
    {
        _observer.PlaybackFailedWhileSuspended -= Pause;
        _music.RemoveListener(this);
        if (_registered)
            _context.UnregisterReceiver(this);
        AbandonFocus();
        _handler.Dispose();
    }

    private sealed class FocusListener(SessionAudioFocus owner) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus focusChange) => owner.OnFocusChanged(this, focusChange);
    }
}
