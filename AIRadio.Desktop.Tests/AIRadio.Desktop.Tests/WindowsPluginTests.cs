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

    [Fact]
    public void ContainerProfileSeparatesProvidersAndPublishersButSurvivesUpdates()
    {
        var manifest = new PluginManifest(1, "plugin.one", "First", "org.one", 1,
            Capability.Search, "media.example.invalid");
        var original = new VerifiedPlugin(manifest, manifest.Package, new string('A', 64), 1, Capability.Search);
        var profile = WindowsPluginContainer.ProfileName(original);
        Assert.Equal(profile, WindowsPluginContainer.ProfileName(original with
            { Version = 2, Manifest = manifest with { Version = 2 }, Revision = "new" }));
        Assert.NotEqual(profile, WindowsPluginContainer.ProfileName(original with { SignerSha256 = new string('B', 64) }));
        Assert.NotEqual(profile, WindowsPluginContainer.ProfileName(original with
            { Manifest = manifest with { ProviderId = "plugin.two" } }));
    }

    // 仅在临时目录中验包和替换，不启动插件，不读取用户配对或登录数据。
    [Fact]
    public async Task SignedUpgradeSurvivesRescanAndRestoresOriginalPackage()
    {
        var oldPath = Environment.GetEnvironmentVariable("TUANRADIO_UPGRADE_FROM");
        var newPath = Environment.GetEnvironmentVariable("TUANRADIO_UPGRADE_TO");
        if (oldPath == null && newPath == null)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Rescan", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            string Fixture(int version)
            {
                var path = Path.Combine(_root, $"{version}.bin");
                using var data = new MemoryStream();
                WritePackage(data, cert, rsa, version);
                File.WriteAllBytes(path, data.ToArray());
                return path;
            }
            oldPath = Fixture(1);
            newPath = Fixture(2);
        }
        Assert.NotNull(oldPath);
        Assert.NotNull(newPath);
        var original = WindowsPluginPlatform.Verify(oldPath);
        var update = WindowsPluginPlatform.Verify(newPath);
        Assert.True(update.Version > original.Version);
        Assert.Equal(WindowsPluginContainer.ProfileName(original), WindowsPluginContainer.ProfileName(update));
        using (var platform = new WindowsPluginPlatform(_root))
        {
            await using var first = File.OpenRead(oldPath);
            await platform.ImportAsync(first, default);
            await using var second = File.OpenRead(newPath);
            await platform.ImportAsync(second, default);
        }
        using var reopened = new WindowsPluginPlatform(_root);
        var scan = reopened.Scan();
        Assert.Equal(0, scan.Rejected);
        Assert.Equal(update, Assert.Single(scan.Items));
        Assert.Equal(original, scan.Backups![original.Manifest.ProviderId]);
        await using var downgrade = File.OpenRead(oldPath);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reopened.ImportAsync(downgrade, default));
        reopened.Restore(update, original);
        var restored = reopened.Scan();
        Assert.Equal(original, Assert.Single(restored.Items));
        Assert.Empty(restored.Backups!);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    public sealed class DualFactAttribute : FactAttribute
    {
        public DualFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("TUANRADIO_DUAL_A") == null)
                Skip = "Requires two signed offline packages and both signer pins";
        }
    }

    // 包着平台：记下第一个插件的管道，以及两份插件实际被拉起的先后
    private sealed class Capture(WindowsPluginPlatform platform) : IPluginPlatform
    {
        public WindowsPluginPipe? First;
        public string? FirstId;
        public readonly List<string> Opened = [];
        public event Action? Changed { add { } remove { } }
        public PluginScan Scan() => platform.Scan();
        public async Task<IMusicChannel> OpenAsync(VerifiedPlugin item, Action lost, CancellationToken lifetime)
        {
            Opened.Add(item.Manifest.ProviderId);
            var channel = await platform.OpenAsync(item, lost, lifetime);
            if (item.Manifest.ProviderId == FirstId) First = (WindowsPluginPipe)channel;
            return channel;
        }
        public void Dispose() { }
    }

    [DualFact]
    public Task TwoProcessesKeepIndependentAccountsAcrossFailureAndRevocation() => RunDualAsync(reverse: false);

    // 反序：第二个插件的进程先起来，隔离、断线与撤销的结果不变
    [DualFact]
    public Task TwoProcessesKeepIndependentAccountsAcrossFailureAndRevocation_WhenTheSecondStartsFirst() => RunDualAsync(reverse: true);

    private async Task RunDualAsync(bool reverse)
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
                capture.First!.ExchangeAsync([], default)), timeout.Token, secondFirst: reverse);
        // 反序那一轮要真的是第二个先起来，否则这一轮没测到要测的
        if (reverse) Assert.Equal(b.Manifest.ProviderId, capture.Opened[0]);
    }

    internal static MemoryStream Package(bool tamper, bool extra)
    {
        var output = new MemoryStream();
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        WritePackage(output, cert, rsa, 1, tamper, extra);
        return output;
    }

    private static void WritePackage(MemoryStream output, X509Certificate2 cert, RSA rsa, int version,
        bool tamper = false, bool extra = false, int protocol = 1, string mediaHost = "test.example.invalid")
    {
        byte[] json = System.Text.Encoding.UTF8.GetBytes($$"""
            {"protocol":{{protocol}},"providerId":"plugin.fixture","displayName":"Fixture","package":"test.fixture","version":{{version}},"requested":3,"mediaHost":"{{mediaHost}}"}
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
    public async Task ReviewCanBeCancelledAndCannotReplaceAChangedInstallationOrReenableDisabledSource()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Preview", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        MemoryStream PackageVersion(int version)
        {
            var stream = new MemoryStream();
            WritePackage(stream, cert, rsa, version);
            return stream;
        }
        var platform = new WindowsPluginPlatform(_root);
        using var one = PackageVersion(1);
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
        var approval = Assert.Single(manager.Snapshot.Approvals);
        using var two = PackageVersion(2);
        using (var cancel = await manager.PreviewAsync(two))
            Assert.Equal(original, Assert.Single(platform.Scan().Items));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        using var three = PackageVersion(3);
        using var stale = await manager.PreviewAsync(three);
        two.Position = 0;
        using var next = await manager.PreviewAsync(two);
        Assert.False(await manager.InstallAsync(next, approval, new string('0', 64), Capability.Search, false));
        Assert.Equal(original, Assert.Single(platform.Scan().Items));
        Assert.True(await manager.InstallAsync(next, approval, original.SignerSha256, Capability.Search, false));
        Assert.Equal(PluginStatus.Disabled, Assert.Single(manager.Snapshot.Listings).Status);
        Assert.Throws<UnauthorizedAccessException>(() => stale.Commit(default));
        Assert.Equal(next.Item, Assert.Single(platform.Scan().Items));
    }

    [Fact]
    public async Task ScanPreservesUnrelatedTemporaryFiles()
    {
        Directory.CreateDirectory(_root);
        var other = Path.Combine(_root, "notes.tmp");
        await File.WriteAllTextAsync(other, "keep");
        using var platform = new WindowsPluginPlatform(_root);
        platform.Scan();
        Assert.Equal("keep", await File.ReadAllTextAsync(other));
    }

    [Fact]
    public async Task AStagingPackageLeftByAKilledPreviewIsSwept_ButNotOneStillWaitingForTheUser()
    {
        var abandoned = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp");
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(abandoned, Package(false, false).ToArray());
        var platform = new WindowsPluginPlatform(_root);
        using var manager = new PluginManager(new MusicSourceBroker(), Path.Combine(_root, "state.json"), platform);

        // 下一次导入先清掉上一个进程留下的半截包，自己的临时包还在
        using var waiting = await manager.PreviewAsync(Package(false, false));
        Assert.False(File.Exists(abandoned));
        var held = Assert.Single(Directory.GetFiles(_root, "*.tmp"));

        // 又一个遗留的（比如别的实例崩了），随后的扫描照样清；等着用户确认的那个不动
        var other = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp");
        await File.WriteAllBytesAsync(other, new byte[16]);
        platform.Scan();
        Assert.False(File.Exists(other));
        Assert.Equal(held, Assert.Single(Directory.GetFiles(_root, "*.tmp")));

        // 持有的句柄不妨碍确认安装（新装走移动；升级走替换的那几条在别的用例里）
        Assert.True(await manager.InstallAsync(waiting, null, waiting.Item.SignerSha256, Capability.Search, false));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        Assert.Single(Directory.GetFiles(_root, "*.trplugin"));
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
        await Assert.ThrowsAsync<PluginCompatibilityException>(() => manager.PreviewAsync(incompatible));
        incompatible.Position = 0;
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

    // Another process holding the installed package without sharing delete: the swap cannot happen, and the
    // package, its approval and the on-disk state all stay exactly as they were
    [Fact]
    public async Task AFailedReplacementKeepsTheInstalledPackageAndItsApproval()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Swap", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        MemoryStream Make(int version)
        {
            var stream = new MemoryStream();
            WritePackage(stream, cert, rsa, version);
            return stream;
        }
        using var platform = new WindowsPluginPlatform(_root);
        using var one = Make(1);
        await platform.ImportAsync(one, default);
        var original = Assert.Single(platform.Scan().Items);
        using var manager = new PluginManager(new MusicSourceBroker(), Path.Combine(_root, "state.json"), platform);
        Assert.True(await manager.RefreshAsync());
        Assert.True(await manager.PairAsync(original, original.SignerSha256, Capability.Search));
        var path = Directory.GetFiles(_root, "*.trplugin").Single();
        var installed = File.ReadAllBytes(path);

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var two = Make(2);
            Assert.False(await manager.ImportAsync(two));
            Assert.Equal(installed, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(_root, "*.previous"));
            Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
            var listing = Assert.Single(manager.Snapshot.Listings);
            Assert.Equal(original, listing.Plugin);
            var approval = Assert.Single(manager.Snapshot.Approvals);
            Assert.Equal(original.Manifest.Version, approval.Manifest.Version);
            Assert.Equal(Capability.Search, approval.Selected);
        }

        // Once the other handle is gone the same update goes through
        using var again = Make(2);
        Assert.True(await manager.ImportAsync(again));
        Assert.NotEqual(installed, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_root, "*.previous"));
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

    // Starting and stopping the supervised process repeatedly must give back the pipe, the job and the process
    // every time: each exit is observed and the handle count settles back to where it was after warm-up.
    // HandleCount is read from a fresh Process each time (a cached instance keeps reporting its first value), and
    // the reading follows a GC: Process.WaitForExitAsync leaves one wait registration per call to its finalizer.
    [ProbeFact]
    public async Task RepeatedStartsReleaseThePipeTheJobAndTheProcess()
    {
        using var platform = new WindowsPluginPlatform(_root);
        await using var input = File.OpenRead(Environment.GetEnvironmentVariable("TUANRADIO_TEST_PLUGIN")!);
        await platform.ImportAsync(input, default);
        var plugin = Assert.Single(platform.Scan().Items);
        var round = 0;
        async Task Round()
        {
            var fail = ++round % 2 == 0;
            var disconnects = 0;
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var pipe = Assert.IsType<WindowsPluginPipe>(await platform.OpenAsync(plugin,
                () => Interlocked.Increment(ref disconnects), lifetime.Token));
            try
            {
                var hello = MusicProtocol.Encode(new Request(MusicProtocol.Version, Guid.NewGuid(), 1, 2000, Operation.Hello));
                var reply = MusicProtocol.ReadReply(await pipe.ExchangeAsync(hello, lifetime.Token), MusicProtocol.ReadRequest(hello));
                Assert.True(reply.Status == Status.Ok, $"Round {round}: {reply.Status}");
                if (fail)
                    await Assert.ThrowsAsync<InvalidDataException>(() => pipe.ExchangeAsync([], lifetime.Token));
            }
            finally
            {
                lifetime.Cancel();
                await pipe.Exit.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.True(disconnects == (fail ? 1 : 0), $"Round {round}: {disconnects} disconnect notifications");
        }
        async Task<int> Settled()
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var lowest = int.MaxValue;
            foreach (var _ in Enumerable.Range(0, 4))
            {
                await Task.Delay(150);
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                lowest = Math.Min(lowest, self.HandleCount);
            }
            return lowest;
        }
        await Round();
        await Round();
        foreach (var _ in Enumerable.Range(0, 8)) await Round();
        var early = await Settled();
        foreach (var _ in Enumerable.Range(0, 24)) await Round();
        var late = await Settled();
        Assert.True(late - early <= 4, $"Handle count grew from {early} to {late} after warm-up.");
    }

    [Fact]
    public async Task MultiSubdomainManifestImportAndDomainChangeRequireRePairing()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Allowlist", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        MemoryStream Make(int version, string mediaHost)
        {
            var stream = new MemoryStream();
            WritePackage(stream, cert, rsa, version, mediaHost: mediaHost);
            return stream;
        }

        using var platform = new WindowsPluginPlatform(_root);
        using var v1 = Make(1, "*.cdn.example.invalid,img.example.invalid");
        await platform.ImportAsync(v1, default);
        var installed = Assert.Single(platform.Scan().Items);
        Assert.Equal("*.cdn.example.invalid,img.example.invalid", installed.Manifest.MediaHost);

        using var manager = new PluginManager(new MusicSourceBroker(), Path.Combine(_root, "state.json"), platform);
        Assert.True(await manager.RefreshAsync());
        Assert.True(await manager.PairAsync(installed, installed.SignerSha256, Capability.Search | Capability.Resolve, preferredQuality: "high"));
        Assert.Equal("high", Assert.Single(manager.Snapshot.Approvals).PreferredQuality);

        // Expanding the declared media host list in v2 must mark the package Untrusted until forgotten and re-paired.
        using var v2 = Make(2, "*.cdn.example.invalid,img.example.invalid,*.extra.example.invalid");
        Assert.True(await manager.ImportAsync(v2));
        Assert.Equal(PluginStatus.Untrusted, Assert.Single(manager.Snapshot.Listings).Status);
    }

    public sealed class LiveDualFactAttribute : FactAttribute
    {
        public LiveDualFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("TUANRADIO_LIVE_DUAL_A") == null)
                Skip = "Requires two signed 0.5.0 live plugin packages and their signer pins";
        }
    }

    [LiveDualFact]
    public async Task DualLivePackagesVerifyMultiSubdomainPairingAndQualitySwitch()
    {
        using var platform = new WindowsPluginPlatform(_root);
        async Task<VerifiedPlugin> Load(string key)
        {
            string path = Environment.GetEnvironmentVariable("TUANRADIO_LIVE_DUAL_" + key)!;
            var item = WindowsPluginPlatform.Verify(path);
            await using var input = File.OpenRead(path);
            await platform.ImportAsync(input, default);
            return item;
        }

        var a = await Load("A");
        var b = await Load("B");
        var pinA = Environment.GetEnvironmentVariable("TUANRADIO_LIVE_DUAL_PIN_A")!;
        var pinB = Environment.GetEnvironmentVariable("TUANRADIO_LIVE_DUAL_PIN_B")!;

        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(_root, "state.json"), platform);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.True(await manager.RefreshAsync());

        Assert.True(await manager.PairAsync(a, pinA, a.Manifest.Requested, preferredQuality: "high"));
        Assert.True(await manager.PairAsync(b, pinB, b.Manifest.Requested, preferredQuality: "standard"));

        async Task<PluginMusicProvider> WaitConnected(string id, PluginMusicProvider? previous = null)
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                var found = broker.Plugins.SingleOrDefault(p => p.Descriptor.Id == id);
                if (found != null && found != previous) return found;
                await Task.Delay(50, cts.Token);
            }
        }

        var left = await WaitConnected(a.Manifest.ProviderId);
        var right = await WaitConnected(b.Manifest.ProviderId);
        Assert.Equal(a.Manifest.Requested, left.Granted);
        Assert.Equal(b.Manifest.Requested, right.Granted);
        Assert.Equal("high", left.PreferredQuality);
        Assert.Equal("standard", right.PreferredQuality);

        // Switching quality preference on A reconnects A with new quality while keeping B untouched.
        Assert.True(await manager.SetQualityAsync(a.Manifest.ProviderId, "lossless"));
        var leftLossless = await WaitConnected(a.Manifest.ProviderId, left);
        Assert.Equal("lossless", leftLossless.PreferredQuality);
        Assert.Same(right, broker.Plugins.Single(p => p.Descriptor.Id == b.Manifest.ProviderId));

        // Disabling and forgetting A leaves B active; then forget B cleanly.
        Assert.True(await manager.EnableAsync(a.Manifest.ProviderId, false));
        Assert.Single(broker.Plugins);
        Assert.True(await manager.ForgetAsync(a.Manifest.ProviderId));
        Assert.True(await manager.ForgetAsync(b.Manifest.ProviderId));
        Assert.Empty(broker.Plugins);
    }
}
