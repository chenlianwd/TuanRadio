using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace TuanRadio.Plugins.Example;

// These two disposable test packages use the same development signer.
// The service also has a signature permission. Never trust a UID supplied in message data.
internal static class Peer
{
    public const string Host = "fm.tuanradio.probe.host";
    public const string Source = "fm.tuanradio.probe.source";
    public const string ServiceName = Source + ".ExampleService";
    public const string Permission = Source + ".BIND";

    public static bool Matches(Context context, string expected, int uid)
    {
        var pm = context.PackageManager!;
        var names = pm.GetPackagesForUid(uid);
        return names is [var name] && name == expected &&
            pm.CheckSignatures(Android.OS.Process.MyUid(), uid) == SignatureResult.Match;
    }

    public static Message Wrap(byte[] bytes)
    {
        var message = Message.Obtain() ?? throw new InvalidOperationException("Cannot create IPC message");
        message.Data!.PutByteArray("frame", bytes);
        return message;
    }
}
