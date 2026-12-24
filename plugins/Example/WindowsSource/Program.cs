using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

if (args is ["--pack", var path])
{
    // A fresh development identity for each disposable demo. Never export the private key.
    using var key = RSA.Create(2048);
    var request = new CertificateRequest("CN=TuanRadio Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(7));
    byte[] manifest = """
        {"protocol":1,"providerId":"plugin.example","displayName":"Example","package":"fm.tuanradio.probe.source","version":1,"requested":15,"mediaHost":"media.example.invalid","loginHost":"login.example.invalid"}
        """u8.ToArray();
    var exe = File.ReadAllBytes(Environment.ProcessPath!);
    byte[] signed = [.. "TuanRadio.Plugin.v1"u8, .. SHA256.HashData(manifest), .. SHA256.HashData(exe)];
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    void Write(string name, byte[] bytes)
    {
        using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        entry.Write(bytes);
    }
    Write("plugin.json", manifest);
    Write("publisher.cer", cert.RawData);
    Write("plugin.exe", exe);
    Write("signature.bin", key.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
    Console.WriteLine(cert.GetCertHashString(HashAlgorithmName.SHA256));
    return;
}
if (args is not ["--music-pipe", var name]) return;
using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
    System.Security.Principal.TokenImpersonationLevel.Identification);
await pipe.ConnectAsync(5000);
var source = new ExampleSource();
while (await PipeFrames.ReadAsync(pipe, default) is { } frame)
    await PipeFrames.WriteAsync(pipe, source.Exchange(frame), default);
