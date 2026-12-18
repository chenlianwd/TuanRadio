using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Runtime;
using AndroidX.Concurrent.Futures;
using AndroidX.Lifecycle;
using AndroidX.Media3.Common;
using AndroidX.Media3.Session;
using AIRadio.Desktop.Services;
using Google.Common.Util.Concurrent;

namespace AIRadio.Android.Services;

/// <summary>
/// 正式前台 Media3 MediaSessionService：
/// 托管系统通知栏/锁屏/蓝牙耳机媒体键，并将上一首/下一首/播放/暂停直接路由到 AIRadio.Core.AudioService，
/// 确保锁屏或 Activity 销毁后 AI 电台仍可持续推荐、串场与播报。
/// </summary>
[Service(Exported = true, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
[IntentFilter(new[] { "androidx.media3.session.MediaSessionService" })]
public sealed class TuanRadioMediaService : MediaSessionService
{
    // ForwardingSimpleBasePlayer 构造时会往进程单例 ExoPlayer 注册内部 PlayerListener，
    // MediaSession.Release() 不会摘除该监听；若随 Service 销毁就 Dispose 掉托管包装，
    // 下次 ExoPlayer 触发状态事件会经 JNI 回调到已释放 peer 导致 NotSupportedException 闪退。
    // 因此与 AndroidRadioHost / UnderlyingPlayer 共享同一个常驻包装实例，仅按会话启停同步监听。
    private static readonly object SharedPlayerGate = new();
    private static RadioSessionPlayer? _sharedSessionPlayer;

    private RadioSessionPlayer? _sessionPlayer;
    private MediaSession? _session;
    private ServiceLifecycle? _lifecycle;

    public override MediaSession? OnGetSession(MediaSession.ControllerInfo? controllerInfo)
    {
        if (controllerInfo is null || (controllerInfo.Uid != global::Android.OS.Process.MyUid() && !controllerInfo.IsTrusted))
            return null;

        if (_session is not null)
            return _session;

        try
        {
            var lifecycle = Lifecycle ?? throw new InvalidOperationException("MediaSessionService lifecycle unavailable.");
            if (_lifecycle is null)
            {
                _lifecycle = new ServiceLifecycle(this);
                lifecycle.AddObserver(_lifecycle);
            }
            return _session = CreateSession();
        }
        catch (Exception ex) when (ex is Java.Lang.RuntimeException or InvalidOperationException)
        {
            ReleaseSession();
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"MediaSession init failed: {ex.GetType().Name}");
            return null;
        }
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        // 从系统多任务界面划掉 App 时立即保存断点、停止音乐与串场播报并退出前台服务；
        // 切后台 / 按 Home / 锁屏不会触发 OnTaskRemoved，后台播放与锁屏播控不受影响。
        var host = _sessionPlayer?.Host ?? _sharedSessionPlayer?.Host;
        if (host is not null)
        {
            host.CheckpointPlaybackSession();
            host.Audio.Stop();
            host.Audio.StopTts();
        }

        try
        {
            StopForeground(StopForegroundFlags.Remove);
        }
        catch (Exception ex) when (ex is Java.Lang.RuntimeException or InvalidOperationException)
        {
            // Ignore if service was not in foreground.
        }

        ReleaseSession();
        StopSelf();
    }

    private MediaSession CreateSession()
    {
        var host = AndroidRadioHost.GetOrCreate(this);
        _sessionPlayer = GetOrCreateSessionPlayer(host);
        _sessionPlayer.AttachSession(this);

        using var openApp = new Intent(this, typeof(MainActivity));
        openApp.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        using var sessionActivity = PendingIntent.GetActivity(this, 0, openApp, PendingIntentFlags.Immutable);

        using var builder = new MediaSession.Builder(this, _sessionPlayer);
        if (sessionActivity is not null)
            builder.SetSessionActivity(sessionActivity);

        return builder.Build() ?? throw new InvalidOperationException("Failed to build MediaSession.");
    }

    private static RadioSessionPlayer GetOrCreateSessionPlayer(AndroidRadioHost host)
    {
        lock (SharedPlayerGate)
        {
            if (_sharedSessionPlayer is not null && ReferenceEquals(_sharedSessionPlayer.Host, host))
                return _sharedSessionPlayer;

            _sharedSessionPlayer?.DetachSession(owner: null);
            _sharedSessionPlayer = new RadioSessionPlayer(host);
            return _sharedSessionPlayer;
        }
    }

    private void ReleaseSession()
    {
        if (_lifecycle is { } lifecycle)
        {
            _lifecycle = null;
            try { Lifecycle?.RemoveObserver(lifecycle); } catch { }
        }

        if (_session is { } session)
        {
            _session = null;
            session.Release();
            session.Dispose();
        }

        if (_sessionPlayer is { } sessionPlayer)
        {
            _sessionPlayer = null;
            sessionPlayer.DetachSession(this);
        }
        // 电台宿主与共享 RadioSessionPlayer 随应用进程常驻，Activity 解绑或 Service 重建后不中断播放也不破坏 JNI peer。
    }

    private sealed class ServiceLifecycle(TuanRadioMediaService service) : Java.Lang.Object, IDefaultLifecycleObserver
    {
        public void OnDestroy(ILifecycleOwner? owner) => service.ReleaseSession();
    }

    private sealed class RadioSessionPlayer : ForwardingSimpleBasePlayer
    {
        private readonly object _sessionGate = new();
        private readonly AndroidRadioHost _host;
        private TuanRadioMediaService? _activeOwner;
        private int _sessionActive;
        private bool _subscribed;

        internal AndroidRadioHost Host => _host;

        internal RadioSessionPlayer(AndroidRadioHost host)
            : base(host.PlaybackEngine.UnderlyingPlayer)
        {
            _host = host;
        }

        internal void AttachSession(TuanRadioMediaService owner)
        {
            lock (_sessionGate)
            {
                _activeOwner = owner;
                Volatile.Write(ref _sessionActive, 1);
                if (!_subscribed)
                {
                    _host.StateUpdated += OnHostStateUpdated;
                    _subscribed = true;
                }
            }
            OnHostStateUpdated();
        }

        internal void DetachSession(TuanRadioMediaService? owner)
        {
            lock (_sessionGate)
            {
                // 若新 Service 实例已接管共享会话包装，旧 Service 的销毁回调不得反过来解绑新会话。
                if (owner is not null && !ReferenceEquals(_activeOwner, owner))
                    return;

                _activeOwner = null;
                Volatile.Write(ref _sessionActive, 0);
                if (_subscribed)
                {
                    _host.StateUpdated -= OnHostStateUpdated;
                    _subscribed = false;
                }
            }
            _host.CheckpointPlaybackSession();
        }

        private void OnHostStateUpdated()
        {
            if (Volatile.Read(ref _sessionActive) == 0)
                return;

            Android.Platform.AndroidUiDispatcher.Instance.Post(() =>
            {
                if (Volatile.Read(ref _sessionActive) != 0)
                    InvalidateState();
            });
        }

        protected override State? GetState()
        {
            var state = base.GetState();
            using var builder = state?.BuildUpon();
            if (builder is null)
                return state;

            var commands = state?.AvailableCommands?.BuildUpon()
                ?.Add(CommandSeekToNext)
                ?.Add(CommandSeekToNextMediaItem)
                ?.Add(CommandSeekToPrevious)
                ?.Add(CommandSeekToPreviousMediaItem)
                ?.Build();
            if (commands is not null)
                builder.SetAvailableCommands(commands);

            var track = _host.Audio.CurrentTrack;
            if (track is not null)
            {
                using var metaBuilder = new MediaMetadata.Builder();
                var displayTitle = string.IsNullOrWhiteSpace(_host.LastLiveMetadata) ? track.Title : _host.LastLiveMetadata;
                metaBuilder.SetTitle(displayTitle);
                metaBuilder.SetArtist(track.DisplayArtist);
                metaBuilder.SetAlbumTitle(string.IsNullOrWhiteSpace(track.Album) ? "TuanRadio FM" : track.Album);
                if (track.CoverArt is { Length: > 0 } artwork)
                    metaBuilder.SetArtworkData(artwork, Java.Lang.Integer.ValueOf(MediaMetadata.PictureTypeFrontCover));
                using var metadata = metaBuilder.Build()!;
                builder.SetPlaylistMetadata(metadata);

                var playlist = state?.Playlist;
                var currentIdx = state?.CurrentMediaItemIndex ?? -1;
                var itemCount = playlist?.Size() ?? 0;
                if (playlist is not null && currentIdx >= 0 && currentIdx < itemCount)
                {
                    var updatedList = new List<MediaItemData>(itemCount);
                    for (var i = 0; i < itemCount; i++)
                    {
                        var item = playlist.Get(i)?.JavaCast<MediaItemData>();
                        if (i == currentIdx && item is not null)
                        {
                            using var itemBuilder = item.BuildUpon();
                            if (itemBuilder is not null)
                            {
                                itemBuilder.SetMediaMetadata(metadata);
                                if (itemBuilder.Build() is { } built)
                                    updatedList.Add(built);
                                else
                                    updatedList.Add(item);
                            }
                            else
                            {
                                updatedList.Add(item);
                            }
                        }
                        else if (item is not null)
                        {
                            updatedList.Add(item);
                        }
                    }
                    if (updatedList.Count == itemCount)
                        builder.SetPlaylist(updatedList);
                }
            }

            return builder.Build();
        }

        protected override IListenableFuture? HandleSetPlayWhenReady(bool playWhenReady)
        {
            if (playWhenReady)
                _ = _host.PlayAsync();
            else
                _host.Pause();
            return CompletedFuture.Create();
        }

        protected override IListenableFuture? HandleStop()
        {
            _host.Stop();
            _host.Audio.StopTts();
            return CompletedFuture.Create();
        }

        // Media3 Player.COMMAND_SEEK_TO_* 标准命令号
        private const int CommandSeekToPreviousMediaItem = 6;
        private const int CommandSeekToPrevious = 7;
        private const int CommandSeekToNextMediaItem = 8;
        private const int CommandSeekToNext = 9;

        protected override IListenableFuture? HandleSeek(int mediaItemIndex, long positionMs, int seekCommand)
        {
            if (seekCommand is CommandSeekToNext or CommandSeekToNextMediaItem)
            {
                _host.Next();
                return CompletedFuture.Create();
            }

            if (seekCommand is CommandSeekToPrevious or CommandSeekToPreviousMediaItem)
            {
                _host.Previous();
                return CompletedFuture.Create();
            }

            if (positionMs >= 0)
                _host.SeekPlayback(TimeSpan.FromMilliseconds(positionMs));
            return CompletedFuture.Create();
        }
    }

    private sealed class CompletedFuture : Java.Lang.Object, IListenableFuture
    {
        private CompletedFuture() { }
        public static IListenableFuture Create() => new CompletedFuture();
        public bool Cancel(bool mayInterruptIfRunning) => false;
        public Java.Lang.Object? Get() => null;
        public Java.Lang.Object? Get(long timeout, Java.Util.Concurrent.TimeUnit? unit) => null;
        public bool IsCancelled => false;
        public bool IsDone => true;
        public void AddListener(Java.Lang.IRunnable? listener, Java.Util.Concurrent.IExecutor? executor)
        {
            if (listener is null)
                return;
            if (executor is not null)
                executor.Execute(listener);
            else
                listener.Run();
        }
    }
}
