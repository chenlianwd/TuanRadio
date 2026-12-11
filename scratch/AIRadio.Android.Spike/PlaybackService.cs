using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Concurrent.Futures;
using AndroidX.Lifecycle;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.Session;
using Google.Common.Util.Concurrent;

namespace TuanRadio.AndroidSpike;

[Service(Exported = true, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
[IntentFilter(new[] { "androidx.media3.session.MediaSessionService" })]
public sealed class PlaybackService : MediaSessionService
{
    private IExoPlayer? _player;
    private IExoPlayer? _voice;
    private NarrationPlayback? _narration;
    private SessionAudioFocus? _focus;
    private SessionPlayer? _sessionPlayer;
    private MediaSession? _session;
    private PlaybackObserver? _observer;
    private StreamTransferLog? _streamLog;
    private MediaUriResolver? _uriResolver;
    private TransportCallback? _callback;
    private ServiceLifecycle? _lifecycle;

    public override MediaSession? OnGetSession(MediaSession.ControllerInfo? controllerInfo)
    {
        if (controllerInfo is null || (controllerInfo.Uid != Android.OS.Process.MyUid() && !controllerInfo.IsTrusted))
            return null;

        if (_session is not null)
            return _session;

        try
        {
            // Let Media3 initialize its service binder before creating the session in this callback.
            var lifecycle = Lifecycle ?? throw new InvalidOperationException("The media service has no lifecycle.");
            _lifecycle ??= new ServiceLifecycle(this);
            lifecycle.AddObserver(_lifecycle);
            return _session = CreateSession();
        }
        catch (Exception error) when (error is Java.Lang.RuntimeException or InvalidOperationException)
        {
            ReleasePlayback();
            Android.Util.Log.Warn(PlaybackObserver.LogTag, $"播放服务初始化失败（{error.GetType().Name}）");
            return null;
        }
    }

    private MediaSession CreateSession()
    {
        _streamLog = new StreamTransferLog();
        using var http = new DefaultHttpDataSource.Factory();
        http.SetAllowCrossProtocolRedirects(false);
        http.SetTransferListener(_streamLog);
        using var dataSource = new DefaultDataSource.Factory(this, http);
        _uriResolver = new MediaUriResolver();
        using var guardedDataSource = new ResolvingDataSource.Factory(dataSource, _uriResolver);
        using var mediaSources = new DefaultMediaSourceFactory(guardedDataSource);
        using var playerBuilder = new ExoPlayerBuilder(this);
        playerBuilder.SetMediaSourceFactory(mediaSources);
        playerBuilder.SetAudioAttributes(AudioAttributes.Default, false);
        _player = playerBuilder.Build() ?? throw new InvalidOperationException("Media3 could not create the player.");

        _observer = new PlaybackObserver(_player);
        _player.AddListener(_observer);

        using var speechAttributesBuilder = new AudioAttributes.Builder();
        speechAttributesBuilder.SetContentType(C.AudioContentTypeSpeech);
        using var speechAttributes = speechAttributesBuilder.Build();
        using var voiceBuilder = new ExoPlayerBuilder(this);
        voiceBuilder.SetAudioAttributes(speechAttributes, false);
        _voice = voiceBuilder.Build() ?? throw new InvalidOperationException("Media3 could not create the narration player.");
        _narration = new NarrationPlayback(_player, _voice);
        _focus = new SessionAudioFocus(this, _player, _narration, _observer);
        _focus.Attach();

        using var openApp = new Intent(this, typeof(MainActivity));
        openApp.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        using var sessionActivity = PendingIntent.GetActivity(this, 0, openApp, PendingIntentFlags.Immutable);
        _sessionPlayer = new SessionPlayer(_player, _focus, _narration);
        using var sessionBuilder = new MediaSession.Builder(this, _sessionPlayer);
        sessionBuilder.SetShowPlayButtonIfPlaybackIsSuppressedBuilder(false);
        if (sessionActivity is not null)
            sessionBuilder.SetSessionActivity(sessionActivity);

        _callback = new TransportCallback(_focus, _narration);
        sessionBuilder.SetCallback(_callback);
        var session = sessionBuilder.Build() ?? throw new InvalidOperationException("Media3 could not create the session.");
        _narration.StateChanged += PublishNarrationState;
        Android.Util.Log.Info(PlaybackObserver.LogTag, "播放服务已开启");
        return session;
    }

    private void PublishNarrationState(NarrationState state)
    {
        if (_session is not { } session)
            return;

        using var extras = new Bundle();
        extras.PutInt(NarrationStateKey, (int)state);
        session.SessionExtras = extras;
    }

    private void ReleasePlayback()
    {
        if (_observer is { } observer)
        {
            _observer = null;
            _player?.RemoveListener(observer);
            observer.Stop();
            observer.Dispose();
        }

        if (_session is { } session)
        {
            _session = null;
            session.Release();
            session.Dispose();
        }

        _sessionPlayer?.Detach();

        _focus?.Release();
        _focus?.Dispose();
        _focus = null;

        if (_narration is { } narration)
        {
            _narration = null;
            narration.StateChanged -= PublishNarrationState;
            narration.Release();
            narration.Dispose();
        }

        if (_voice is { } voice)
        {
            _voice = null;
            voice.Release();
            voice.Dispose();
        }

        if (_player is { } player)
        {
            _player = null;
            if (_sessionPlayer is { } sessionPlayer)
            {
                _sessionPlayer = null;
                // Release through the forwarding player. Media3 also releases its wrapped player.
                sessionPlayer.Release();
                sessionPlayer.Dispose();
            }
            else
            {
                player.Release();
            }
            player.Dispose();
        }

        _callback?.Dispose();
        _callback = null;
        _streamLog?.Dispose();
        _streamLog = null;
        _uriResolver?.Dispose();
        _uriResolver = null;
    }

    private sealed class ServiceLifecycle(PlaybackService service) : Java.Lang.Object, IDefaultLifecycleObserver
    {
        public void OnDestroy(ILifecycleOwner? owner) => service.ReleasePlayback();
    }

    private sealed class SessionPlayer : ForwardingSimpleBasePlayer
    {
        // Media3's PLAY_WHEN_READY_CHANGE_REASON_USER_REQUEST.
        private const int UserRequest = 1;
        private readonly IPlayer _music;
        private readonly SessionAudioFocus _focus;
        private readonly NarrationPlayback _narration;

        internal SessionPlayer(IPlayer music, SessionAudioFocus focus, NarrationPlayback narration) : base(music)
        {
            _music = music;
            _focus = focus;
            _narration = narration;
            _focus.Changed += InvalidateState;
        }

        internal void Detach() => _focus.Changed -= InvalidateState;

        protected override State? GetState()
        {
            var state = base.GetState();
            using var builder = state?.BuildUpon();
            if (builder is null)
                return state;

            builder.SetVolume(_narration.MusicVolume);
            builder.SetUnmuteVolume(_narration.MusicUnmuteVolume);
            if (_focus.IsSuspended)
            {
                // Keep the pause action available while the underlying player is temporarily paused.
                builder.SetPlayWhenReady(true, UserRequest);
                builder.SetPlaybackSuppressionReason(SpikeMedia.TransientFocusLoss);
            }

            return builder.Build();
        }

        protected override IListenableFuture? HandleSetVolume(float volume, int volumeOperation)
        {
            // For mute/unmute, Media3 passes zero or the logical unmute volume, respectively.
            _narration.SetMusicVolume(volume);
            return CompletedFuture.Create();
        }

        protected override IListenableFuture? HandleSetPlayWhenReady(bool playWhenReady)
        {
            _focus.SetPlayWhenReady(playWhenReady);
            return CompletedFuture.Create();
        }

        protected override IListenableFuture? HandleStop()
        {
            _focus.SetPlayWhenReady(false);
            _music.Stop();
            return CompletedFuture.Create();
        }
    }

    internal const string SampleNarration = "fm.tuanradio.androidspike.PLAY_SAMPLE_NARRATION";
    internal const string EdgeNarration = "fm.tuanradio.androidspike.PLAY_EDGE_NARRATION";
    internal const string CancelNarration = "fm.tuanradio.androidspike.CANCEL_NARRATION";
    internal const string NarrationStateKey = "fm.tuanradio.androidspike.NARRATION_STATE";

    private sealed class TransportCallback(SessionAudioFocus focus, NarrationPlayback narration)
        : Java.Lang.Object, MediaSession.ICallback
    {
        private const int ChangeMediaItemsCommand = 20;
        private const int SetMediaItemCommand = 31;

        public MediaSession.ConnectionResult? OnConnect(MediaSession? session, MediaSession.ControllerInfo? controller)
        {
            if (session is null || controller is null)
                return MediaSession.ConnectionResult.Reject();

            var localController = controller.Uid == Android.OS.Process.MyUid();
            if (!localController && !controller.IsTrusted)
                return MediaSession.ConnectionResult.Reject();

            using var result = new MediaSession.ConnectionResult.AcceptedResultBuilder(session, controller);
            if (localController)
            {
                using var commands = MediaSession.ConnectionResult.DefaultSessionCommands?.BuildUpon()
                    ?? throw new InvalidOperationException("Media3 did not provide session commands.");
                foreach (var action in new[] { SampleNarration, EdgeNarration, CancelNarration })
                {
                    using var command = new SessionCommand(action, Bundle.Empty);
                    commands.Add(command);
                }

                using var voiceCommands = commands.Build();
                result.SetAvailableSessionCommands(voiceCommands);
            }
            else
            {
                using var commands = MediaSession.ConnectionResult.DefaultPlayerCommands?.BuildUpon()
                    ?? throw new InvalidOperationException("Media3 did not provide transport commands.");
                commands.Remove(ChangeMediaItemsCommand);
                commands.Remove(SetMediaItemCommand);
                using var transport = commands.Build();
                result.SetAvailablePlayerCommands(transport);
            }

            return result.Build();
        }

        public IListenableFuture? OnCustomCommand(MediaSession? session, MediaSession.ControllerInfo? controller,
            SessionCommand? command, Bundle? args)
        {
            var result = SessionResult.ResultSuccess;
            if (controller?.Uid != Android.OS.Process.MyUid())
                result = SessionResult.ResultErrorPermissionDenied;
            else if (command?.CustomAction == CancelNarration)
                narration.Cancel();
            else if (command?.CustomAction is not (SampleNarration or EdgeNarration))
                result = SessionResult.ResultErrorNotSupported;
            else if (!focus.CanNarrate)
                result = SessionResult.ResultErrorInvalidState;
            else
                narration.Start(command.CustomAction == EdgeNarration);

            using var reply = new SessionResult(result);
            return CompletedFuture.Create(reply);
        }

        public IListenableFuture? OnCustomCommand(MediaSession? session, MediaSession.ControllerInfo? controller,
            SessionCommand? command, Bundle? args, MediaSession.IProgressReporter? progressReporter) =>
            OnCustomCommand(session, controller, command, args);
    }

    private sealed class CompletedFuture(Java.Lang.Object? value) : Java.Lang.Object, CallbackToFutureAdapter.IResolver
    {
        internal static IListenableFuture? Create(Java.Lang.Object? value = null)
        {
            using var resolver = new CompletedFuture(value);
            return CallbackToFutureAdapter.GetFuture(resolver);
        }

        public Java.Lang.Object? AttachCompleter(CallbackToFutureAdapter.Completer? completer)
        {
            completer?.Set(value);
            return null;
        }
    }

    private sealed class MediaUriResolver : Java.Lang.Object, ResolvingDataSource.IResolver
    {
        public DataSpec ResolveDataSpec(DataSpec? dataSpec) =>
            dataSpec?.Uri is { } uri && SpikeMedia.IsAllowedLocation(uri.ToString())
                ? dataSpec
                : throw new Java.IO.IOException("Unsupported media URI.");
    }
}
