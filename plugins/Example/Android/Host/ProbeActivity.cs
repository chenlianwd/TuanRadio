using Android.App;
using Android.Content;
using Android.OS;
using Android.Widget;
using Android.Util;
using Android.Content.PM;
using AndroidX.Media3.Session;

namespace TuanRadio.Plugins.Example;

[Activity(Name = Peer.Host + ".ProbeActivity", MainLauncher = true, Exported = true)]
public sealed class ProbeActivity : Activity, IServiceConnection
{
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(35));
    private TaskCompletionSource<IBinder> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _bound;

    protected override async void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var label = new TextView(this) { Text = "Testing music IPC…" };
        SetContentView(label);
        var service = new Intent(this, typeof(ProbePlaybackService));
        MediaSession? session = null;
        try
        {
            StartForegroundService(service);
            await Probe.RunAsync(await BindAsync(),
                () =>
                {
                    var engine = new AIRadio.Android.Platform.AndroidPlaybackEngine(this, _ => false);
                    using var builder = new MediaSession.Builder(this, engine.UnderlyingPlayer);
                    session = builder.Build();
                    return engine;
                },
                line => Log.Info("TuanPluginProbe", line), _stop.Token, BindAsync, () => session?.Release());
            label.Text = "PASS: handshake, search, resolve, playback, pause, seek, resume, replay";
            Log.Info("TuanPluginProbe", label.Text);
        }
        catch (Exception ex)
        {
            if (!IsDestroyed)
            {
                label.Text = "FAIL: " + ex.GetType().Name;
                Log.Error("TuanPluginProbe", label.Text);
            }
        }
        finally { Disconnect(); StopService(service); }
    }

    private async Task<IMusicChannel> BindAsync()
    {
        Disconnect();
        _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var info = PackageManager!.GetApplicationInfo(Peer.Source, 0);
        if (info == null || !Peer.Matches(this, Peer.Source, info.Uid))
            throw new UnauthorizedAccessException();
        var intent = new Intent().SetComponent(new ComponentName(Peer.Source, Peer.ServiceName));
        _bound = BindService(intent, this, Bind.AutoCreate);
        if (!_bound)
        {
            try { UnbindService(this); } catch (Java.Lang.IllegalArgumentException) { }
            throw new IOException("Cannot bind");
        }
        var binder = await _ready.Task.WaitAsync(_stop.Token);
        _sourceMessenger?.Dispose();
        _sourceMessenger = new Messenger(binder);
        return new Channel(this, _sourceMessenger);
    }

    private Messenger? _sourceMessenger;

    private void Disconnect()
    {
        _sourceMessenger?.Dispose();
        _sourceMessenger = null;
        if (_bound) UnbindService(this);
        _bound = false;
    }

    public void OnServiceConnected(ComponentName? name, IBinder? service)
    {
        if (service != null && name?.PackageName == Peer.Source && name.ClassName == Peer.ServiceName)
            _ready.TrySetResult(service);
    }

    public void OnServiceDisconnected(ComponentName? name) =>
        Log.Info("TuanPluginProbe", "source disconnected");

    protected override void OnDestroy()
    {
        _stop.Cancel();
        Disconnect();
        base.OnDestroy();
    }

    private sealed class Channel(Context context, Messenger source) : IMusicChannel
    {
        public async Task<byte[]> ExchangeAsync(byte[] request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var response = new Response(context, completion);
            using var receiver = new Messenger(response);
            using var message = Peer.Wrap(request);
            message.ReplyTo = receiver;
            source.Send(message);
            return await completion.Task.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private sealed class Response(Context context, TaskCompletionSource<byte[]> completion) : Handler(Looper.MainLooper!)
    {
        public override void HandleMessage(Message msg)
        {
            if (Peer.Matches(context, Peer.Source, msg.SendingUid) &&
                msg.Data?.GetByteArray("frame") is { Length: > 0 and <= MusicProtocol.MaxBytes } data)
                completion.TrySetResult(data);
        }
    }
}

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
public sealed class ProbePlaybackService : Service
{
    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        const string id = "probe";
        var notifications = (NotificationManager)GetSystemService(NotificationService)!;
        notifications.CreateNotificationChannel(new NotificationChannel(id, "Playback", NotificationImportance.Low));
        using var builder = new Notification.Builder(this, id);
        builder.SetContentTitle("TuanRadio playback test");
        builder.SetSmallIcon(Android.Resource.Drawable.IcMediaPlay);
        StartForeground(1, builder.Build()!);
        return StartCommandResult.NotSticky;
    }
}
