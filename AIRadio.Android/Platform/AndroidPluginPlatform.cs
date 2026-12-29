using Android.Content;
using Android.Content.PM;
using Android.OS;
using AIRadio.Desktop.Services.Music;
using System.Security.Cryptography;
using TuanRadio.Plugins;

namespace AIRadio.Android.Platform;

internal sealed class AndroidPluginPlatform : IPluginPlatform
{
    private const string ActionName = "fm.tuanradio.music.BIND_V1";
    private readonly Context _context;
    private readonly PackageManager _pm;
    private readonly Changes _changes;
    public event Action? Changed;

    public AndroidPluginPlatform(Context context)
    {
        _context = context.ApplicationContext ?? context;
        _pm = _context.PackageManager!;
        _changes = new Changes(() => Changed?.Invoke());
        using var filter = new IntentFilter();
        filter.AddAction(Intent.ActionPackageAdded!);
        filter.AddAction(Intent.ActionPackageRemoved!);
        filter.AddAction(Intent.ActionPackageReplaced!);
        filter.AddAction(Intent.ActionPackageChanged!);
        filter.AddDataScheme("package");
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            _context.RegisterReceiver(_changes, filter, ReceiverFlags.NotExported);
        else
            _context.RegisterReceiver(_changes, filter);
    }

    private sealed class Changes(Action notify) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => notify();
    }

    public void Dispose()
    {
        _context.UnregisterReceiver(_changes);
        _changes.Dispose();
    }

    private static string ServiceName(string package) => package + ".MusicPluginService";

    public PluginScan Scan()
    {
        using var intent = new Intent(ActionName);
        var entries = new List<VerifiedPlugin>();
        int rejected = 0;
        int incompatible = 0;
        foreach (var match in _pm.QueryIntentServices(intent, 0) ?? [])
        {
            var service = match.ServiceInfo;
            if (service?.PackageName is not { } package || service.Name != ServiceName(package) ||
                !service.Enabled || !service.Exported || package == _context.PackageName)
            {
                rejected++;
                continue;
            }
            try { entries.Add(Inspect(package).Identity); }
            catch (PluginCompatibilityException) { rejected++; incompatible++; }
            catch (Exception) { rejected++; } // A disappearing or malformed APK must not hide its peers.
        }
        return new(entries, rejected, Incompatible: incompatible);
    }

    private (VerifiedPlugin Identity, int Uid) Inspect(string package) => Inspect(_pm, package);

    internal static Intent? CompanionIntent(PackageManager pm, VerifiedPlugin reviewed)
    {
        if (Inspect(pm, reviewed.Package).Identity != reviewed) return null;
        var intent = pm.GetLaunchIntentForPackage(reviewed.Package);
        if (intent?.Component?.PackageName == reviewed.Package) return intent;
        intent?.Dispose();
        return null;
    }

    private static (VerifiedPlugin Identity, int Uid) Inspect(PackageManager pm, string package)
    {
        byte[] certificate;
        long version;
        long updated;
        int uid;
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            using var info = pm.GetPackageInfo(package, PackageInfoFlags.SigningCertificates)
                ?? throw new InvalidDataException();
            if (info.SigningInfo?.GetApkContentsSigners() is not [var signer])
                throw new UnauthorizedAccessException();
            certificate = signer.ToByteArray()!;
            version = info.LongVersionCode;
            updated = info.LastUpdateTime;
            uid = info.ApplicationInfo!.Uid;
        }
        else
        {
#pragma warning disable CS0618
            using var info = pm.GetPackageInfo(package, PackageInfoFlags.Signatures)
                ?? throw new InvalidDataException();
            if (info.Signatures is not [var signer]) throw new UnauthorizedAccessException();
            certificate = signer.ToByteArray()!;
            version = info.VersionCode;
            updated = info.LastUpdateTime;
            uid = info.ApplicationInfo!.Uid;
#pragma warning restore CS0618
        }
        if (uid == global::Android.OS.Process.MyUid() ||
            pm.GetPackagesForUid(uid) is not [var only] || only != package)
            throw new UnauthorizedAccessException();
        using var resources = pm.GetResourcesForApplication(package) ?? throw new InvalidDataException();
        using var asset = resources.Assets!.Open("tuanradio-plugin.json");
        var data = new byte[8193];
        var count = asset.ReadAtLeast(data, data.Length, false);
        var manifest = PluginManifest.Parse(data.AsSpan(0, count), preflight: true);
        if (manifest.Package != package || manifest.Version != version) throw new InvalidDataException();
        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate));
        using var app = pm.GetApplicationInfo(package, PackageInfoFlags.MetaData);
        var metadata = app?.MetaData;
        if (metadata != null && (metadata.ContainsKey("fm.tuanradio.host") || metadata.ContainsKey("fm.tuanradio.signer")))
        {
            var host = global::Android.App.Application.Context.PackageName!;
            var declaration = metadata.GetString("fm.tuanradio.signer");
            if (!OperatingSystem.IsAndroidVersionAtLeast(28) || declaration?.StartsWith("sha256:", StringComparison.Ordinal) != true)
                throw new PluginCompatibilityException();
            using var info = pm.GetPackageInfo(host, PackageInfoFlags.SigningCertificates);
            if (info?.SigningInfo?.GetApkContentsSigners() is not [var hostCertificate] ||
                !PluginCompatibility.MatchesHost(metadata.GetString("fm.tuanradio.host"), declaration[7..], host,
                    Convert.ToHexString(SHA256.HashData(hostCertificate.ToByteArray()!)), fingerprint))
                throw new PluginCompatibilityException();
        }
        return (new(manifest, package, fingerprint,
            version, PluginManifest.Supported, FormattableString.Invariant($"{uid}:{updated}")), uid);
    }

    public async Task<IMusicChannel> OpenAsync(VerifiedPlugin reviewed, Action disconnected, CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        var observed = Inspect(reviewed.Package);
        if (observed.Identity != reviewed) throw new UnauthorizedAccessException();
        using var component = new ComponentName(reviewed.Package, ServiceName(reviewed.Package));
        using var intent = new Intent(ActionName).SetComponent(component);
        var connection = new Connection(_context, reviewed.Package, observed.Uid, disconnected);
        try
        {
            if (!_context.BindService(intent, connection, Bind.AutoCreate)) throw new IOException("Cannot bind plugin");
            lifetime.Register(connection.Close);
            var binder = await connection.Ready.Task.WaitAsync(lifetime).ConfigureAwait(false);
            if (Inspect(reviewed.Package) != observed) throw new UnauthorizedAccessException();
            connection.Attach(binder);
            return connection;
        }
        catch
        {
            connection.Close();
            throw;
        }
    }

    private sealed class Connection(Context context, string package, int uid, Action disconnected)
        : Java.Lang.Object, IServiceConnection, IMusicChannel
    {
        internal TaskCompletionSource<IBinder> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _lost = new();
        private Messenger? _source;
        private int _closed;

        public void OnServiceConnected(ComponentName? name, IBinder? service)
        {
            if (name?.PackageName != package || name.ClassName != ServiceName(package) || service == null)
                Lost();
            else Ready.TrySetResult(service);
        }

        public void OnServiceDisconnected(ComponentName? name) => Lost();
        public void OnBindingDied(ComponentName? name) => Lost();
        public void OnNullBinding(ComponentName? name) => Lost();

        internal void Attach(IBinder binder)
        {
            lock (_lost)
            {
                _lost.Token.ThrowIfCancellationRequested();
                _source = new Messenger(binder);
            }
        }

        private void Lost()
        {
            if (Volatile.Read(ref _closed) != 0) return;
            Close();
            disconnected();
        }

        internal void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            Ready.TrySetCanceled();
            _lost.Cancel();
            lock (_lost)
            {
                _source?.Dispose();
                _source = null;
            }
            try { context.UnbindService(this); }
            catch (Java.Lang.IllegalArgumentException) { }
        }

        public async Task<byte[]> ExchangeAsync(byte[] request, CancellationToken token)
        {
            if (request.Length is 0 or > MusicProtocol.MaxBytes) throw new InvalidDataException();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lost.Token);
            // Android may still dispatch a reply after cancellation or a duplicate after success.
            // Let the Java peer own the Handler lifetime and detach only the managed request.
            var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new Response(uid, completion);
            using var receiver = new Messenger(handler);
            using var msg = Message.Obtain() ?? throw new IOException();
            msg.Data!.PutByteArray("frame", request);
            msg.ReplyTo = receiver;
            try
            {
                lock (_lost)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    _source!.Send(msg);
                }
                return await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (RemoteException) { Lost(); throw; }
            finally { handler.Detach(); }
        }
    }

    private sealed class Response(int uid, TaskCompletionSource<byte[]> completion) : Handler(Looper.MainLooper!)
    {
        private TaskCompletionSource<byte[]>? _pending = completion;
        internal void Detach() => Interlocked.Exchange(ref _pending, null);

        public override void HandleMessage(Message msg)
        {
            if (msg.SendingUid != uid) return;
            var pending = Interlocked.Exchange(ref _pending, null);
            if (pending == null) return;
            try
            {
                if (msg.Data?.GetByteArray("frame") is { Length: > 0 and <= MusicProtocol.MaxBytes } data)
                    pending.TrySetResult(data);
                else pending.TrySetException(new InvalidDataException());
            }
            catch (Java.Lang.RuntimeException) { pending.TrySetException(new InvalidDataException()); }
        }
    }
}
