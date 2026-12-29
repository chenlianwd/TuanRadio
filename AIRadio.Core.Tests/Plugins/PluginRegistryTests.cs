using System.Text;
using System.Text.Json;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

namespace AIRadio.Core.Tests.Plugins;

public sealed class PluginRegistryTests : IDisposable
{
    private const string Id = ExampleSource.Id;
    private const string ManifestJson = """
        {"protocol":1,"providerId":"plugin.example","displayName":"Probe","package":"fm.test.probe",
         "version":2,"requested":3,"mediaHost":"media.example.invalid"}
        """;
    private static readonly PluginBinding Policy = new(Id, "Probe", new string('A', 64),
        "fm.test.probe", "media.example.invalid", Capability.Search | Capability.Resolve);
    [Fact]
    public void PreflightChecksProtocolAndCompanionBindingWithoutReplacingTrustChecks()
    {
        var a = new string('A', 64);
        var b = new string('B', 64);
        Assert.True(PluginCompatibility.MatchesHost(null, null, "host", a, b));
        Assert.True(PluginCompatibility.MatchesHost("host", "same", "host", a, a));
        Assert.False(PluginCompatibility.MatchesHost("host", "same", "host", a, b));
        Assert.False(PluginCompatibility.MatchesHost("other", a, "host", a, b));
        Assert.False(PluginCompatibility.MatchesHost("host", null, "host", a, b));
        Assert.True(PluginCompatibility.MatchesHost("host", a.ToLowerInvariant(), "host", a, b));
        Assert.Throws<PluginCompatibilityException>(() => PluginManifest.Parse(
            Encoding.UTF8.GetBytes(ManifestJson.Replace("\"protocol\":1", "\"protocol\":99")), preflight: true));
    }

    private static readonly VerifiedPlugin Installed = new(PluginManifest.Parse(Encoding.UTF8.GetBytes(ManifestJson)),
        Policy.Package, Policy.Publisher, 2, PluginManifest.Supported);
    private readonly string _dir = Directory.CreateTempSubdirectory("radio-plugin-").FullName;
    private string FileName => Path.Combine(_dir, "approvals.json");
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task DjOptInSurvivesRestartButNotRevocationOrNewApproval()
    {
        using (var registry = new PluginRegistry(FileName, [], manualPairing: true))
        {
            registry.Discover([Installed]);
            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.Pair(Installed, Policy.Publisher, Capability.Search, allowDj: true));
            registry.Pair(Installed, Policy.Publisher, Policy.Allowed);
            Assert.DoesNotContain("allowDj", File.ReadAllText(FileName));
            registry.Pair(Installed, Policy.Publisher, Policy.Allowed, allowDj: true);
        }
        using var next = new PluginRegistry(FileName, [], manualPairing: true);
        next.Discover([Installed]);
        var channel = new Channel();
        var live = await next.ConnectAsync(Id, channel.Open, default);
        Assert.True(live.CanUseForDj);
        next.Pair(Installed, Policy.Publisher, Policy.Allowed);
        Assert.False(live.CanUseForDj);
        Assert.False((await next.ConnectAsync(Id, channel.Open, default)).CanUseForDj);
        next.Pair(Installed, Policy.Publisher, Policy.Allowed, allowDj: true);
        var updated = Installed with { Revision = "updated" };
        Assert.Equal(PluginStatus.NeedsConsent, Assert.Single(next.Discover([updated])).Status);
        next.Pair(updated, Policy.Publisher, Policy.Allowed);
        Assert.False(Assert.Single(next.Approvals).AllowDj);
    }

    [Fact]
    public void ReservedNameRemainsVisibleButCannotBePaired()
    {
        using var registry = new PluginRegistry(FileName, [], manualPairing: true);
        var listing = Assert.Single(registry.Discover([Installed], ["PROBE"]));
        Assert.Equal(PluginStatus.Conflict, listing.Status);
        Assert.Equal(Capability.None, listing.Available);
        Assert.Throws<UnauthorizedAccessException>(() => registry.Pair(Installed, Policy.Publisher, Capability.Search));
        Assert.Equal(PluginStatus.Pairing, Assert.Single(registry.Discover([Installed])).Status);
    }

    private sealed class Channel : IMusicChannel
    {
        public CancellationToken Lifetime;
        public int Opens;
        public int Calls;
        public bool Fail;
        public Task<IMusicChannel> Open(VerifiedPlugin plugin, CancellationToken lifetime)
        {
            Opens++;
            Lifetime = lifetime;
            return Task.FromResult<IMusicChannel>(this);
        }
        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(Fail ? Array.Empty<byte>() : ExampleSource.Handle(data));
        }
    }

    [Theory]
    [InlineData("\"protocol\":1", "\"protocol\":2")]
    [InlineData("plugin.example", "netease")]
    [InlineData("plugin.example", "plugin..example")]
    [InlineData("media.example.invalid", "https://example.invalid")]
    [InlineData("media.example.invalid", "127.0.0.1")]
    [InlineData("media.example.invalid", "*.invalid")]
    [InlineData("media.example.invalid", "*.com")]
    [InlineData("media.example.invalid", "*.com.cn")]
    [InlineData("media.example.invalid", "*.co.uk")]
    [InlineData("media.example.invalid", "*.*.example.invalid")]
    [InlineData("media.example.invalid", "a.*.example.invalid")]
    [InlineData("media.example.invalid", "media.example.invalid,")]
    [InlineData("media.example.invalid", "media.example.invalid,MEDIA.example.invalid")]
    [InlineData("media.example.invalid", "media.example.invalid, img.example.invalid")]
    [InlineData("media.example.invalid", "offline.invalid,media.example.invalid")]
    [InlineData("media.example.invalid", "*.offline.invalid")]
    [InlineData("media.example.invalid", "app.localhost")]
    [InlineData("media.example.invalid", "*.local")]
    [InlineData("media.example.invalid", "svc.internal")]
    [InlineData("media.example.invalid", "host.home.arpa")]
    [InlineData("media.example.invalid", "a.ex.invalid,b.ex.invalid,c.ex.invalid,d.ex.invalid,e.ex.invalid,f.ex.invalid,g.ex.invalid,h.ex.invalid,i.ex.invalid")]
    [InlineData("Probe", " Probe ")]
    [InlineData("\"requested\":3", "\"requested\":64")]
    [InlineData("\"requested\":3", "\"requested\":4")]
    [InlineData("\"version\":2", "\"version\":0")]
    public void InvalidDeclarationsAreRejected(string original, string replacement)
    {
        var bytes = Encoding.UTF8.GetBytes(ManifestJson.Replace(original, replacement));
        Assert.Throws<InvalidDataException>(() => PluginManifest.Parse(bytes));
    }

    [Fact]
    public void ControlledMediaHostAllowlistValidatesAndRejectsWildcardLoginHost()
    {
        var validJson = ManifestJson.Replace(
            "\"mediaHost\":\"media.example.invalid\"",
            "\"mediaHost\":\"*.cdn.example.invalid,*.img.example.invalid,static.example.invalid\"");
        var parsed = PluginManifest.Parse(Encoding.UTF8.GetBytes(validJson));
        Assert.Equal("*.cdn.example.invalid,*.img.example.invalid,static.example.invalid", parsed.MediaHost);
        Assert.Equal("*.cdn.example.invalid, *.img.example.invalid, static.example.invalid",
            PluginMediaHostPolicy.FormatForDisplay(parsed.MediaHost));

        var wildcardLoginJson = ManifestJson
            .Replace("\"requested\":3", "\"requested\":7")
            .Replace("\"mediaHost\":\"media.example.invalid\"",
                "\"mediaHost\":\"*.cdn.example.invalid\",\"loginHost\":\"*.login.example.invalid\"");
        Assert.Throws<InvalidDataException>(() => PluginManifest.Parse(Encoding.UTF8.GetBytes(wildcardLoginJson)));

        var multiLoginJson = ManifestJson
            .Replace("\"requested\":3", "\"requested\":7")
            .Replace("\"mediaHost\":\"media.example.invalid\"",
                "\"mediaHost\":\"*.cdn.example.invalid\",\"loginHost\":\"a.example.invalid,b.example.invalid\"");
        Assert.Throws<InvalidDataException>(() => PluginManifest.Parse(Encoding.UTF8.GetBytes(multiLoginJson)));

        // Adding a host to an existing policy requires re-pairing rather than reusing prior approval.
        using var registry = new PluginRegistry(FileName, [Policy]);
        var expanded = Installed with
        {
            Manifest = Installed.Manifest with { MediaHost = "media.example.invalid,*.cdn.example.invalid" }
        };
        Assert.Equal(PluginStatus.Untrusted, Assert.Single(registry.Discover([expanded])).Status);
    }

    [Fact]
    public void ManifestRejectsAmbiguousAndUnexpectedInput()
    {
        foreach (var extra in new[] { "\"version\":7,", "\"command\":\"run\",", "\"trusted\":true," })
            Assert.Throws<JsonException>(() => PluginManifest.Parse(Encoding.UTF8.GetBytes(ManifestJson.Insert(1, extra))));
        Assert.Throws<InvalidDataException>(() => PluginManifest.Parse(new byte[8193]));
    }

    [Fact]
    public async Task DiscoveryDoesNotLaunchOrImplicitlyTrust()
    {
        var channel = new Channel();
        using var registry = new PluginRegistry(FileName, [Policy]);
        foreach (var mismatch in new[]
        {
            Installed with { SignerSha256 = new string('B', 64) },
            Installed with { Package = "another.package" },
            Installed with { Version = 3 },
            Installed with { Manifest = Installed.Manifest with { MediaHost = "another.invalid" } },
            Installed with { Manifest = Installed.Manifest with { DisplayName = "Local files" } },
        })
        {
            Assert.Equal(PluginStatus.Untrusted, Assert.Single(registry.Discover([mismatch])).Status);
            Assert.Throws<UnauthorizedAccessException>(() => registry.Approve(mismatch, Capability.Search));
        }
        Assert.Equal(PluginStatus.NeedsConsent, Assert.Single(registry.Discover([Installed])).Status);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.ConnectAsync(Id, channel.Open, default));
        Assert.Throws<UnauthorizedAccessException>(() => registry.Approve(Installed, Capability.None));
        Assert.Throws<UnauthorizedAccessException>(() => registry.Approve(Installed, Capability.Account));
        Assert.Equal(0, channel.Opens);
        Assert.False(File.Exists(FileName));
    }

    [Fact]
    public async Task ExplicitConsentSurvivesRestartAndIsBoundToPlatformAndUserLimits()
    {
        var channel = new Channel();
        using (var registry = new PluginRegistry(FileName, [Policy]))
        {
            registry.Discover([Installed]);
            registry.Approve(Installed, Capability.Search);
            registry.SetEnabled(Id, false);
        }
        using var next = new PluginRegistry(FileName, [Policy]);
        Assert.Equal(PluginStatus.Disabled, Assert.Single(next.Discover([Installed])).Status);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => next.ConnectAsync(Id, channel.Open, default));
        next.SetEnabled(Id, true);
        var provider = await next.ConnectAsync(Id, channel.Open, default);
        Assert.Equal(Capability.Search, provider.Granted);
        Assert.Single(await provider.SearchAsync("tone", 1, default));
        Assert.Equal(PluginStatus.Connected, Assert.Single(next.Discover([Installed])).Status);
        Assert.False(channel.Lifetime.IsCancellationRequested);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => next.ConnectAsync(Id, channel.Open, default));
        var limited = Installed with { PlatformAllowed = Capability.Resolve };
        Assert.Equal(PluginStatus.NeedsConsent, Assert.Single(next.Discover([limited])).Status);
        Assert.True(channel.Lifetime.IsCancellationRequested);
        Assert.Throws<UnauthorizedAccessException>(() => next.Approve(limited, Capability.Search));
        Assert.Throws<UnauthorizedAccessException>(() => next.Approve(Installed, Capability.Search));
        Assert.Equal(1, channel.Opens);
    }

    [Fact]
    public async Task ForgetRevokesExistingGrantAndBrokerCannotReenableStaleProvider()
    {
        using var registry = new PluginRegistry(FileName, [Policy]);
        var channel = new Channel();
        registry.Discover([Installed]);
        registry.Approve(Installed, Policy.Allowed);
        var provider = await registry.ConnectAsync(Id, channel.Open, default);
        var broker = new MusicSourceBroker(provider);
        var grant = new PluginGrant(provider, provider.Generation, TimeProvider.System,
            DateTimeOffset.UtcNow.AddMinutes(1), "track", "url");
        Assert.True(grant.ValidFor("track", "url"));
        registry.Forget(Id);
        broker.ConfigureProviders([], []);
        Assert.True(channel.Lifetime.IsCancellationRequested);
        Assert.False(grant.ValidFor("track", "url"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SearchAsync("test", 1, default));
        Assert.Equal(1, channel.Calls);
        using var restarted = new PluginRegistry(FileName, [Policy]);
        Assert.Equal(PluginStatus.NeedsConsent, Assert.Single(restarted.Discover([Installed])).Status);
    }

    [Fact]
    public async Task UpgradeRequiresReviewAndRejectsRollbackAndCollision()
    {
        using var registry = new PluginRegistry(FileName, [Policy]);
        registry.Discover([Installed]);
        registry.Approve(Installed, Policy.Allowed);
        var channel = new Channel();
        var active = await registry.ConnectAsync(Id, channel.Open, default);
        var upgrade = Installed with { Manifest = Installed.Manifest with { Version = 3 }, Version = 3 };
        Assert.Equal(PluginStatus.NeedsConsent, Assert.Single(registry.Discover([upgrade])).Status);
        Assert.True(active.IsSuspended);
        Assert.Throws<UnauthorizedAccessException>(() => registry.SetEnabled(Id, true));
        registry.Approve(upgrade, Capability.Search);
        Assert.Equal(PluginStatus.Downgrade, Assert.Single(registry.Discover([Installed])).Status);
        Assert.Throws<UnauthorizedAccessException>(() => registry.Approve(Installed, Capability.Search));
        Assert.All(registry.Discover([upgrade, upgrade]), p => Assert.Equal(PluginStatus.Conflict, p.Status));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.ConnectAsync(Id, channel.Open, default));
    }

    [Fact]
    public async Task RemovalWhileOpeningCannotPublishLateConnectionOrRemoveReplacement()
    {
        using var registry = new PluginRegistry(FileName, [Policy]);
        registry.Discover([Installed]);
        registry.Approve(Installed, Capability.Search);
        var delayed = new TaskCompletionSource<IMusicChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = registry.ConnectAsync(Id, (_, _) => delayed.Task, default);
        Assert.Equal(PluginStatus.Connecting, Assert.Single(registry.Discover([Installed])).Status);
        registry.Discover([]);
        registry.Discover([Installed]);
        var replacement = await registry.ConnectAsync(Id, new Channel().Open, default);
        var late = new Channel();
        delayed.SetResult(late);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, late.Calls);
        Assert.Equal(PluginStatus.Connected, Assert.Single(registry.Discover([Installed])).Status);
        Assert.False(replacement.IsSuspended);
    }

    [Fact]
    public async Task ReconnectIgnoresLateExitFromPreviousInstance()
    {
        using var registry = new PluginRegistry(FileName, [Policy]);
        registry.Discover([Installed]);
        registry.Approve(Installed, Capability.Search);
        var first = await registry.ConnectAsync(Id, new Channel().Open, default);
        registry.Disconnect(first);
        Assert.True(first.IsSuspended);
        var second = await registry.ConnectAsync(Id, new Channel().Open, default);
        registry.Disconnect(first);
        Assert.Single(await second.SearchAsync("tone", 1, default));
        Assert.Equal(PluginStatus.Connected, Assert.Single(registry.Discover([Installed])).Status);
    }

    [Fact]
    public async Task FailedRevocationWriteStopsSessionAndRequiresRetry()
    {
        using var registry = new PluginRegistry(FileName, [Policy]);
        registry.Discover([Installed]);
        registry.Approve(Installed, Capability.Search);
        var channel = new Channel();
        var provider = await registry.ConnectAsync(Id, channel.Open, default);
        File.Move(FileName, FileName + ".bak");
        Directory.CreateDirectory(FileName);
        var error = Record.Exception(() => registry.Forget(Id));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.True(provider.IsSuspended);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.ConnectAsync(Id, channel.Open, default));
        Directory.Delete(FileName);
        File.Move(FileName + ".bak", FileName);
        registry.Forget(Id);
        using var restarted = new PluginRegistry(FileName, [Policy]);
        Assert.Equal(PluginStatus.NeedsConsent, Assert.Single(restarted.Discover([Installed])).Status);
    }

    [Fact]
    public async Task RevocationCancelsPendingRequestsAndNotifiesBroker()
    {
        using var registry = new PluginRegistry(FileName, [Policy]);
        registry.Discover([Installed]);
        registry.Approve(Installed, Capability.Search);
        var channel = new DelayedSearch();
        var provider = await registry.ConnectAsync(Id, (_, _) => Task.FromResult<IMusicChannel>(channel), default);
        var broker = new MusicSourceBroker(provider);
        var invalidated = new List<string>();
        broker.SessionInvalidated += invalidated.Add;
        var pending = provider.SearchAsync("tone", 1, default);
        Assert.False(pending.IsCompleted);
        registry.Forget(Id);
        Assert.Equal(Id, Assert.Single(invalidated));
        Assert.True(channel.RequestToken.IsCancellationRequested);
        channel.Complete();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private sealed class DelayedSearch : IMusicChannel
    {
        private readonly TaskCompletionSource<byte[]> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[] _response = [];
        public CancellationToken RequestToken;
        public void Complete() => _reply.SetResult(_response);
        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken token)
        {
            var response = ExampleSource.Handle(data);
            if (MusicProtocol.ReadRequest(data).Operation == Operation.Hello) return Task.FromResult(response);
            _response = response;
            RequestToken = token;
            return _reply.Task;
        }
    }

    [Fact]
    public async Task FailedHandshakeReleasesTransportAndAllowsRetry()
    {
        using var registry = new PluginRegistry(FileName, [Policy]);
        registry.Discover([Installed]);
        registry.Approve(Installed, Capability.Search);
        var channel = new Channel { Fail = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.ConnectAsync(Id, channel.Open, default));
        Assert.True(channel.Lifetime.IsCancellationRequested);
        channel.Fail = false;
        var provider = await registry.ConnectAsync(Id, channel.Open, default);
        registry.SetEnabled(Id, false);
        Assert.True(provider.IsSuspended);
        Assert.True(channel.Lifetime.IsCancellationRequested);
    }

    [Fact]
    public void PreferredQualityPersistsAcrossRestartAndRejectsOfflineOrInvalidValues()
    {
        using (var registry = new PluginRegistry(FileName, [Policy]))
        {
            registry.Discover([Installed]);
            registry.Approve(Installed, Capability.Search | Capability.Resolve);
            registry.SetQuality(Id, "lossless");
            Assert.Equal("lossless", Assert.Single(registry.Approvals).PreferredQuality);
            Assert.Throws<ArgumentOutOfRangeException>(() => registry.SetQuality(Id, "ultra"));
        }

        using (var reloaded = new PluginRegistry(FileName, [Policy]))
        {
            Assert.Equal("lossless", Assert.Single(reloaded.Approvals).PreferredQuality);
            reloaded.SetQuality(Id, "auto");
            Assert.Null(Assert.Single(reloaded.Approvals).PreferredQuality);
            reloaded.Discover([Installed]);
            reloaded.Approve(Installed, Capability.Search);
            Assert.Throws<UnauthorizedAccessException>(() => reloaded.SetQuality(Id, "high"));
        }
    }
}
