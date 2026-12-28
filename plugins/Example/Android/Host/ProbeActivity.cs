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
        var foregroundStarted = false;
        MediaSession? session = null;
        try
        {
            if (Intent?.GetBooleanExtra("lateReply", false) == true)
            {
                await TestLateReplyAsync(_stop.Token);
                label.Text = "PASS: late reply after cancellation";
                Log.Info("TuanPluginProbe", label.Text);
                return;
            }
            if (Intent?.GetBooleanExtra("dual", false) == true)
            {
                bool upgrade = Intent.GetBooleanExtra("upgrade", false);
                await Task.Run(() => TestDualAsync(upgrade, _stop.Token));
                label.Text = "PASS: dual plugins";
                Log.Info("TuanPluginProbe", label.Text);
                return;
            }
            if (Intent?.GetBooleanExtra("managed", false) == true)
            {
                await Task.Run(() => TestManagerAsync(_stop.Token));
                label.Text = "PASS: managed plugin";
                Log.Info("TuanPluginProbe", label.Text);
                return;
            }
            var channel = await BindAsync();
            StartForegroundService(service);
            foregroundStarted = true;
            await Probe.RunAsync(channel,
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
        finally
        {
            Disconnect();
            if (foregroundStarted) StopService(service);
        }
    }

    private async Task TestLateReplyAsync(CancellationToken token)
    {
        using var platform = new AIRadio.Android.Platform.AndroidPluginPlatform(this);
        var source = platform.Scan().Items.Single(item => item.Package == Peer.Source);
        if (!Peer.Matches(this, Peer.Source, PackageManager!.GetApplicationInfo(Peer.Source, 0)!.Uid))
            throw new UnauthorizedAccessException();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var channel = await platform.OpenAsync(source, lifetime.Cancel, lifetime.Token);
            // Send and cancel on the main looper, before it can dispatch the source's reply.
            using var cancel = new CancellationTokenSource();
            var request = new Request(MusicProtocol.Version, Guid.NewGuid(), 1, 5000, Operation.Hello);
            var first = channel.ExchangeAsync(MusicProtocol.Encode(request), cancel.Token);
            cancel.Cancel();
            try { await first; throw new InvalidDataException("Expected cancellation"); }
            catch (System.OperationCanceledException) when (!lifetime.IsCancellationRequested) { }

            // The sample service processes both messages in order. The next exchange must still work.
            var next = request with { RequestId = Guid.NewGuid() };
            var data = await channel.ExchangeAsync(MusicProtocol.Encode(next), lifetime.Token);
            if (MusicProtocol.ReadReply(data, next).Status != Status.Ok)
                throw new InvalidDataException("Handshake after cancellation");
        }
        finally { lifetime.Cancel(); }
    }

    private async Task TestDualAsync(bool upgrade, CancellationToken token)
    {
        var broker = new AIRadio.Desktop.Services.Music.MusicSourceBroker();
        var path = Path.Combine(CacheDir!.AbsolutePath, Guid.NewGuid().ToString("N") + ".json");
        using var manager = new AIRadio.Desktop.Services.Music.PluginManager(broker, path,
            new AIRadio.Android.Platform.AndroidPluginPlatform(this));
        await manager.RefreshAsync();
        var info = PackageManager!.GetPackageInfo(PackageName!, PackageInfoFlags.SigningCertificates)!;
        var signer = info.SigningInfo!.GetApkContentsSigners()!.Single();
        var pin = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(signer.ToByteArray()!));
        var fixtures = manager.Snapshot.Listings.Select(l => l.Plugin)
            .Where(p => p.SignerSha256 == pin && p.Manifest.MediaHost is ("media.example.invalid" or "offline.invalid") &&
                p.Manifest.DisplayName.EndsWith(" Offline", StringComparison.Ordinal))
            .OrderBy(p => p.Package, StringComparer.Ordinal).ToArray();
        if (fixtures.Length != 2) throw new InvalidDataException();
        if (upgrade)
        {
            var before = fixtures[0];
            if (!await manager.PairAsync(before, pin, Capability.Search)) throw new InvalidDataException();
            while (broker.Plugins.Count == 0) await Task.Delay(100, token);
            var active = broker.Plugins.Single();
            Log.Info("TuanPluginProbe", "upgrade ready " + before.Package);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var update = manager.Snapshot.Listings.SingleOrDefault(l => l.Plugin.Package == before.Package &&
                    l.Plugin.Version > before.Version && l.Plugin.SignerSha256 == pin &&
                    l.Plugin.Manifest.ProviderId == before.Manifest.ProviderId &&
                    l.Plugin.Manifest.MediaHost is ("media.example.invalid" or "offline.invalid") &&
                    l.Plugin.Manifest.LoginHost == "login.example.invalid");
                if (update != null)
                {
                    if (!active.IsSuspended || broker.Plugins.Count != 0 ||
                        await manager.EnableAsync(before.Manifest.ProviderId, true)) throw new InvalidDataException();
                    if (update.Status == AIRadio.Desktop.Services.Music.PluginStatus.Untrusted)
                    {
                        if (!await manager.ForgetAsync(before.Manifest.ProviderId)) throw new InvalidDataException();
                    }
                    else if (update.Status != AIRadio.Desktop.Services.Music.PluginStatus.NeedsConsent)
                        throw new InvalidDataException();
                    fixtures[0] = update.Plugin;
                    Log.Info("TuanPluginProbe", "PASS upgrade requires consent");
                    break;
                }
                await Task.Delay(100, token);
            }
        }
        await DualProbe.RunAsync(manager, broker, fixtures[0], pin, fixtures[1], pin,
            () => { Log.Info("TuanPluginProbe", "dual bound " + fixtures[0].Package); return Task.CompletedTask; }, token);
        File.Delete(path);
    }

    private async Task TestManagerAsync(CancellationToken token)
    {
        var broker = new AIRadio.Desktop.Services.Music.MusicSourceBroker();
        var path = Path.Combine(CacheDir!.AbsolutePath, Guid.NewGuid().ToString("N") + ".json");
        using var manager = new AIRadio.Desktop.Services.Music.PluginManager(broker, path,
            new AIRadio.Android.Platform.AndroidPluginPlatform(this));
        await manager.RefreshAsync();
        var row = manager.Snapshot.Listings.Single(l => l.Plugin.Package == Peer.Source);
        var info = PackageManager!.GetPackageInfo(PackageName!, PackageInfoFlags.SigningCertificates)!;
        var signer = info.SigningInfo!.GetApkContentsSigners()!.Single();
        var pin = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(signer.ToByteArray()!));
        if (!await manager.PairAsync(row.Plugin, pin, Capability.Search | Capability.Account))
            throw new InvalidDataException("Pairing");
        while (broker.Plugins.Count == 0) await Task.Delay(100, token);
        var original = broker.Plugins.Single();
        if ((await original.SearchAsync("tone", 1, token)).Count != 1) throw new InvalidDataException();
        Log.Info("TuanPluginProbe", "managed bound");
        while (broker.Plugins.Count == 0 || broker.Plugins.Single() == original) await Task.Delay(100, token);
        var next = broker.Plugins.Single();
        if (!original.IsSuspended || (await next.AccountAsync(Operation.Account, token)).State != LoginState.SignedOut)
            throw new InvalidDataException("Rebinding");
        await manager.ForgetAsync(row.Plugin.Manifest.ProviderId);
        if (broker.Plugins.Count != 0 || !next.IsSuspended) throw new InvalidDataException("Revocation");
        File.Delete(path);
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
            // The remote service may still hold ReplyTo after cancellation.
            var response = new Response(context, completion);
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
