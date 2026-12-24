using Android.App;
using Android.Content;
using Android.OS;

namespace TuanRadio.Plugins.Example;

[Service(Name = Peer.ServiceName, Exported = true, Permission = Peer.Permission)]
public class ExampleService : Service
{
    private Requests? _handler;
    private Messenger? _endpoint;

    public override IBinder? OnBind(Intent? intent) =>
        (_endpoint ??= new Messenger(_handler ??= new Requests(this))).Binder;

    public override void OnDestroy()
    {
        _endpoint?.Dispose();
        _endpoint = null;
        _handler?.Dispose();
        _handler = null;
        base.OnDestroy();
    }

    private sealed class Requests(Context context) : Handler(Looper.MainLooper!)
    {
        private readonly ExampleSource _source = new();
        public override void HandleMessage(Message msg)
        {
            if (!(Peer.Matches(context, Peer.Host, msg.SendingUid) ||
                  Peer.Matches(context, "fm.tuanradio.android", msg.SendingUid) ||
                  Peer.Matches(context, "fm.tuanradio.testhost", msg.SendingUid)) || msg.ReplyTo is not { } receiver ||
                msg.Data?.GetByteArray("frame") is not { Length: > 0 and <= MusicProtocol.MaxBytes } data) return;
            // The demo performs only bounded, in-memory catalogue operations.
            try { receiver.Send(Peer.Wrap(_source.Exchange(data))); }
            catch (System.Text.Json.JsonException) { }
            catch (InvalidDataException) { }
            catch (RemoteException) { }
        }
    }
}

// The public discovery endpoint checks the actual calling UID and host signer on every message.
[Service(Name = Peer.Source + ".MusicPluginService", Exported = true)]
[IntentFilter(["fm.tuanradio.music.BIND_V1"])]
public sealed class MusicPluginService : ExampleService { }
