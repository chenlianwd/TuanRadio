using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Lifecycle;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.Session;

namespace TuanRadio.AndroidSpike;

[Service(Exported = true, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
[IntentFilter(new[] { "androidx.media3.session.MediaSessionService" })]
public sealed class PlaybackService : MediaSessionService
{
    private IExoPlayer? _player;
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
        playerBuilder.SetAudioAttributes(AudioAttributes.Default, true);
        playerBuilder.SetHandleAudioBecomingNoisy(true);
        _player = playerBuilder.Build() ?? throw new InvalidOperationException("Media3 could not create the player.");

        _observer = new PlaybackObserver(_player);
        _player.AddListener(_observer);

        using var openApp = new Intent(this, typeof(MainActivity));
        openApp.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        using var sessionActivity = PendingIntent.GetActivity(this, 0, openApp, PendingIntentFlags.Immutable);
        _sessionPlayer = new SessionPlayer(_player);
        using var sessionBuilder = new MediaSession.Builder(this, _sessionPlayer);
        if (sessionActivity is not null)
            sessionBuilder.SetSessionActivity(sessionActivity);

        _callback = new TransportCallback();
        sessionBuilder.SetCallback(_callback);
        var session = sessionBuilder.Build() ?? throw new InvalidOperationException("Media3 could not create the session.");
        Android.Util.Log.Info(PlaybackObserver.LogTag, "播放服务已开启");
        return session;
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

        if (_player is { } player)
        {
            _player = null;
            player.Release();
            player.Dispose();
        }

        _sessionPlayer?.Dispose();
        _sessionPlayer = null;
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

    private sealed class SessionPlayer(IPlayer player) : ForwardingPlayer(player)
    {
        public override void Stop()
        {
            // ExoPlayer retains playWhenReady when stopped. Clear it before stopping the session.
            base.Pause();
            base.Stop();
        }
    }

    private sealed class TransportCallback : Java.Lang.Object, MediaSession.ICallback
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
            if (!localController)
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
    }

    private sealed class MediaUriResolver : Java.Lang.Object, ResolvingDataSource.IResolver
    {
        public DataSpec ResolveDataSpec(DataSpec? dataSpec) =>
            dataSpec?.Uri is { } uri && SpikeMedia.IsAllowedLocation(uri.ToString())
                ? dataSpec
                : throw new Java.IO.IOException("Unsupported media URI.");
    }
}
