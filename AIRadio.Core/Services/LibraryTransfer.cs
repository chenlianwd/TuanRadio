using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

// One connection per invitation. Both peers must choose complementary directions.
// Pairing material remains in memory and expires with the listening socket.
internal static class LibraryTransfer
{
    internal static bool Local(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (IPAddress.IsLoopback(ip) || b[0] == 10 ||
            b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31);
    }

    private static byte[] Pin(X509Certificate cert) => cert.GetCertHash(HashAlgorithmName.SHA256)[..16];

    internal static async Task<LibraryBundle?> ListenAsync(IPAddress ip, LibraryBundle? outgoing,
        Action<string> onInvite, CancellationToken token)
    {
        if (!Local(ip)) throw new ArgumentException(nameof(ip));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(3));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=TuanRadio", key, HashAlgorithmName.SHA256);
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel needs a provider-backed key. No certificate-store installation or persistent key flag.
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        X509Certificate2 LoadCertificate()
        {
            try { return X509CertificateLoader.LoadPkcs12(pfx, null); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
        using var certificate = LoadCertificate();
        using var listener = new TcpListener(ip, 0);
        listener.Start(1);
        var secret = RandomNumberGenerator.GetBytes(16);
        onInvite($"{listener.LocalEndpoint}/{Convert.ToHexString(Pin(certificate))}/{Convert.ToHexString(secret)}");
        using var socket = await listener.AcceptTcpClientAsync(lifetime.Token);
        listener.Stop();
        if (socket.Client.RemoteEndPoint is not IPEndPoint peer || !Local(peer.Address)) throw new InvalidDataException();
        using var tls = new SslStream(socket.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, lifetime.Token);
        byte[] presented = new byte[16];
        await tls.ReadExactlyAsync(presented, lifetime.Token);
        if (!CryptographicOperations.FixedTimeEquals(presented, secret)) throw new AuthenticationException();
        return await ExchangeAsync(tls, outgoing, lifetime.Token);
    }

    internal static async Task<LibraryBundle?> JoinAsync(string invite, LibraryBundle? outgoing, CancellationToken token)
    {
        var (address, pin, secret) = ParseInvite(invite);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        using var socket = new TcpClient();
        await socket.ConnectAsync(address, lifetime.Token);
        using var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) =>
            cert != null && CryptographicOperations.FixedTimeEquals(pin, Pin(cert)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "TuanRadio" }, lifetime.Token);
        await tls.WriteAsync(secret, lifetime.Token);
        return await ExchangeAsync(tls, outgoing, lifetime.Token);
    }

    // Some Chinese keyboards substitute punctuation or insert spaces after separators.
    internal static (IPEndPoint Address, byte[] Pin, byte[] Secret) ParseInvite(string invite)
    {
        if (invite.Length > 256) throw new InvalidDataException();
        var parts = invite.Trim().Replace('。', '.').Replace('．', '.').Replace('：', ':')
            .Replace('、', '/').Replace('／', '/').Replace(" ", "").Replace("　", "").Split('/');
        if (parts.Length != 3 || !IPEndPoint.TryParse(parts[0], out var address) || !Local(address.Address) ||
            address.Port < 1024 || parts[0] != address.ToString() || parts[1].Length != 32 || parts[2].Length != 32)
            throw new InvalidDataException();
        return (address, Convert.FromHexString(parts[1]), Convert.FromHexString(parts[2]));
    }

    private static async Task<LibraryBundle?> ExchangeAsync(Stream stream, LibraryBundle? outgoing, CancellationToken token)
    {
        byte[] header = new byte[4];
        var payload = outgoing?.Encode();
        BinaryPrimitives.WriteInt32BigEndian(header, payload?.Length ?? 0);
        await stream.WriteAsync(header, token);
        await stream.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (payload != null)
        {
            if (length != 0) throw new InvalidDataException();
            await stream.WriteAsync(payload, token);
            await stream.ReadExactlyAsync(header, token);
            if (BinaryPrimitives.ReadInt32BigEndian(header) != payload.Length) throw new InvalidDataException();
            return null;
        }
        if (length is <= 0 or > LibraryBundle.MaxBytes) throw new InvalidDataException();
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, token);
        var incoming = LibraryBundle.Decode(data);
        await stream.WriteAsync(header, token);
        return incoming;
    }
}
