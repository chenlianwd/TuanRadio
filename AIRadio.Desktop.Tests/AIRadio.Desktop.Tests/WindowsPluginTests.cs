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

    public sealed class DualFactAttribute : FactAttribute
    {
        public DualFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("TUANRADIO_DUAL_A") == null)
                Skip = "Requires two signed offline packages and both signer pins";
        }
    }

    private sealed class Capture(WindowsPluginPlatform platform) : IPluginPlatform
    {
        public WindowsPluginPipe? First;
        public string? FirstId;
        public event Action? Changed { add { } remove { } }
        public PluginScan Scan() => platform.Scan();
        public async Task<IMusicChannel> OpenAsync(VerifiedPlugin item, Action lost, CancellationToken lifetime)
        {
            var channel = await platform.OpenAsync(item, lost, lifetime);
            if (item.Manifest.ProviderId == FirstId) First = (WindowsPluginPipe)channel;
            return channel;
        }
        public void Dispose() { }
    }

    [DualFact]
    public async Task TwoProcessesKeepIndependentAccountsAcrossFailureAndRevocation()
    {
        using var platform = new WindowsPluginPlatform(_root);
        var capture = new Capture(platform);
        async Task<VerifiedPlugin> Load(string key)
        {
            string path = Environment.GetEnvironmentVariable("TUANRADIO_DUAL_" + key)!;
            var item = WindowsPluginPlatform.Verify(path);
            await using var input = File.OpenRead(path);
            await platform.ImportAsync(input, default);
            return item;
        }
        var a = await Load("A");
        var b = await Load("B");
        capture.FirstId = a.Manifest.ProviderId;
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(_root, "state.json"), capture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.True(await manager.RefreshAsync());
        await TuanRadio.Plugins.Example.DualProbe.RunAsync(manager, broker,
            a, Environment.GetEnvironmentVariable("TUANRADIO_DUAL_PIN_A")!,
            b, Environment.GetEnvironmentVariable("TUANRADIO_DUAL_PIN_B")!,
            () => Assert.ThrowsAsync<InvalidDataException>(() =>
                capture.First!.ExchangeAsync([], default)), timeout.Token);
    }

    private static MemoryStream Package(bool tamper, bool extra)
    {
        var output = new MemoryStream();
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        WritePackage(output, cert, rsa, 1, tamper, extra);
        return output;
    }

    private static void WritePackage(MemoryStream output, X509Certificate2 cert, RSA rsa, int version,
        bool tamper = false, bool extra = false, int protocol = 1)
    {
        byte[] json = System.Text.Encoding.UTF8.GetBytes($$"""
            {"protocol":{{protocol}},"providerId":"plugin.fixture","displayName":"Fixture","package":"test.fixture","version":{{version}},"requested":1,"mediaHost":"test.example.invalid"}
            """);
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
    }

    [Fact]
    public async Task UpdateRequiresConsentAndRecoveryRechecksBothPackagesAndClearsTrust()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Upgrade", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        MemoryStream Make(int version, int protocol = 1)
        {
            var stream = new MemoryStream();
            WritePackage(stream, cert, rsa, version, protocol: protocol);
            return stream;
        }
        var platform = new WindowsPluginPlatform(_root);
        using var one = Make(1);
        await platform.ImportAsync(one, default);
        var original = Assert.Single(platform.Scan().Items);
        var store = Path.Combine(_root, "state.json");
        using (var registry = new PluginRegistry(store, [], manualPairing: true))
        {
            registry.Discover([original]);
            registry.Pair(original, original.SignerSha256, Capability.Search);
            registry.SetEnabled(original.Manifest.ProviderId, false);
        }
        using var manager = new PluginManager(new MusicSourceBroker(), store, platform);
        Assert.True(await manager.RefreshAsync());
        using var incompatible = Make(2, 99);
        Assert.False(await manager.ImportAsync(incompatible));
        Assert.Equal(PluginStatus.Disabled, manager.Snapshot.Listings.Single().Status);
        using var two = Make(2);
        Assert.True(await manager.ImportAsync(two));
        var update = Assert.Single(manager.Snapshot.Listings);
        Assert.Equal(PluginStatus.NeedsConsent, update.Status);
        Assert.Equal(original, update.Previous);
        one.Position = 0;
        Assert.False(await manager.ImportAsync(one));
        var backup = Directory.GetFiles(_root, "*.previous").Single();
        File.WriteAllBytes(backup, [1, 2, 3]);
        Assert.False(await manager.RestoreAsync(update.Plugin, original));
        Assert.Equal(update.Plugin, Assert.Single(manager.Snapshot.Listings).Plugin);
        Assert.Single(manager.Snapshot.Approvals);
        File.WriteAllBytes(backup, one.ToArray());
        using var three = Make(3);
        Assert.True(await manager.ImportAsync(three));
        var newest = manager.Snapshot.Listings.Single();
        Assert.Equal(update.Plugin, newest.Previous);
        Assert.False(await manager.RestoreAsync(update.Plugin, original));
        Assert.True(await manager.RestoreAsync(newest.Plugin, update.Plugin));
        var restored = Assert.Single(manager.Snapshot.Listings);
        Assert.Equal(update.Plugin, restored.Plugin);
        Assert.Equal(PluginStatus.Pairing, restored.Status);
        Assert.Null(restored.Previous);
        Assert.Empty(manager.Snapshot.Approvals);
        Assert.Empty(Directory.GetFiles(_root, "*.previous"));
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
