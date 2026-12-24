using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class WindowsPluginTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("music-import-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static MemoryStream Package(bool tamper, bool extra)
    {
        var output = new MemoryStream();
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        byte[] json = """
            {"protocol":1,"providerId":"plugin.fixture","displayName":"Fixture","package":"test.fixture","version":1,"requested":1,"mediaHost":"test.example.invalid"}
            """u8.ToArray();
        byte[] image = [1, 2, 3];
        byte[] signed = [.. "TuanRadio.Plugin.v1"u8, .. SHA256.HashData(json), .. SHA256.HashData(image)];
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            void Add(string name, byte[] data)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(data);
            }
            Add("plugin.json", json);
            Add("plugin.exe", tamper ? [4, 5, 6] : image);
            Add("publisher.cer", cert.RawData);
            Add("signature.bin", rsa.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            if (extra) Add("../other.exe", image);
        }
        output.Position = 0;
        return output;
    }

    [Fact]
    public async Task ImportRejectsTamperingSidecarsAndSignerReplacement()
    {
        using var platform = new WindowsPluginPlatform(_root);
        using var original = Package(false, false);
        await platform.ImportAsync(original, default);
        var entry = Assert.Single(platform.Scan().Items);
        using var tampered = Package(true, false);
        using var extra = Package(false, true);
        using var swapped = Package(false, false);
        await Assert.ThrowsAsync<InvalidDataException>(() => platform.ImportAsync(tampered, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => platform.ImportAsync(extra, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => platform.ImportAsync(swapped, default));
        Assert.Equal(entry, Assert.Single(platform.Scan().Items));
        Assert.Single(Directory.GetFiles(_root));
        Assert.Throws<UnauthorizedAccessException>(() => platform.Remove(entry with { Revision = "changed" }));
        platform.Remove(entry);
        Assert.Empty(platform.Scan().Items);
    }

    public sealed class ProbeFactAttribute : FactAttribute
    {
        public ProbeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("TUANRADIO_TEST_PLUGIN") == null)
                Skip = "Requires the signed WindowsSource test package and its fingerprint";
        }
    }

    [ProbeFact]
    public async Task SignedFixtureRunsInSupervisedPipeAndStopsOnRevoke()
    {
        using var platform = new WindowsPluginPlatform(_root);
        await using var input = File.OpenRead(Environment.GetEnvironmentVariable("TUANRADIO_TEST_PLUGIN")!);
        await platform.ImportAsync(input, default);
        var plugin = Assert.Single(platform.Scan().Items);
        var fingerprint = Environment.GetEnvironmentVariable("TUANRADIO_TEST_SIGNER")!;
        Assert.Equal(fingerprint, plugin.SignerSha256);
        var binding = new PluginBinding("plugin.example", "Example", fingerprint, "fm.tuanradio.probe.source",
            "media.example.invalid", PluginManifest.Supported, "login.example.invalid");
        using var registry = new PluginRegistry(Path.Combine(_root, "test.json"), [binding]);
        registry.Discover([plugin]);
        registry.Approve(plugin, Capability.Search | Capability.Account);
        WindowsPluginPipe? pipe = null;
        var provider = await registry.ConnectAsync(binding.ProviderId, async (p, ct) =>
        {
            pipe = Assert.IsType<WindowsPluginPipe>(await platform.OpenAsync(p, () => { }, ct));
            return pipe;
        }, default);
        Assert.Single(await provider.SearchAsync("tone", 1, default));
        Assert.Equal(LoginState.SignedOut, (await provider.AccountAsync(Operation.Account, default)).State);
        registry.Forget(binding.ProviderId);
        Assert.True(provider.IsSuspended);
        await pipe!.Exit.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
