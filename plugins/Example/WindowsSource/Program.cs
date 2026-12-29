using System.IO.Compression;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

// The build property ExamplePluginRole picks the identity: single (default) is the test-tone sample;
// first / second are the two offline fixtures the dual-plugin acceptance probe runs against.
var role = typeof(ExampleSource).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .FirstOrDefault(attribute => attribute.Key == "ExamplePluginRole")?.Value ?? "single";

if (args is ["--pack", var path])
{
    // A fresh development identity for each disposable demo. Never export the private key.
    using var key = RSA.Create(2048);
    var request = new CertificateRequest("CN=TuanRadio Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(7));
    byte[] manifest = Encoding.UTF8.GetBytes(role switch
    {
        "first" => """{"protocol":1,"providerId":"plugin.example.first","displayName":"Example First","package":"fm.tuanradio.probe.first","version":1,"requested":61,"mediaHost":"media.example.invalid","loginHost":"login.example.invalid"}""",
        "second" => """{"protocol":1,"providerId":"plugin.example.second","displayName":"Example Second","package":"fm.tuanradio.probe.second","version":1,"requested":63,"mediaHost":"offline.invalid","loginHost":"login.example.invalid"}""",
        _ => """{"protocol":1,"providerId":"plugin.example","displayName":"Example","package":"fm.tuanradio.probe.source","version":1,"requested":15,"mediaHost":"media.example.invalid","loginHost":"login.example.invalid"}"""
    });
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
// Both fixture roles answer the same way; only the identity they report differs
Func<byte[], byte[]> exchange = role is "first" or "second" ? new DualFixtureSource(role).Exchange : new ExampleSource().Exchange;
while (await PipeFrames.ReadAsync(pipe, default) is { } frame)
    await PipeFrames.WriteAsync(pipe, exchange(frame), default);
