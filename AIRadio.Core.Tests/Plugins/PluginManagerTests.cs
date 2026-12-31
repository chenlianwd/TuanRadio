using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

namespace AIRadio.Core.Tests.Plugins;

public sealed class PluginManagerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("manager-").FullName;
    private string Store => Path.Combine(_dir, "trust.json");
    private const string Id = "plugin.example";
    private static readonly string Pin = new('B', 64);
    private static readonly VerifiedPlugin Item = new(
        new(1, Id, "Example", "com.example", 1, Capability.Search | Capability.Resolve, "media.example.invalid"),
        "com.example", Pin, 1, PluginManifest.Supported, "original");

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Platform : IPluginPlatform, IMusicChannel
    {
        public PluginScan Current = new([Item]);
        public Action? Lose;
        public int Starts;
        public bool Fail;
        public TaskCompletionSource<IMusicChannel>? Delayed;
        public CancellationToken Lifetime;
        public event Action? Changed;
        public void Notify() => Changed?.Invoke();
        public PluginScan Scan() => Current;
        public Task<IMusicChannel> OpenAsync(VerifiedPlugin item, Action lost, CancellationToken lifetime)
        {
            Lifetime = lifetime;
            Lose = lost;
            Interlocked.Increment(ref Starts);
            if (Fail) throw new IOException();
            return Delayed?.Task ?? Task.FromResult<IMusicChannel>(this);
        }
        public Task<byte[]> ExchangeAsync(byte[] request, CancellationToken token)
            => Task.FromResult(ExampleSource.Handle(request));
        public void Dispose() { }
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(15, timeout.Token);
    }

    [Fact]
    public async Task ManualPinPersistsAndRestoresOnlyTheReviewedBinary()
    {
        var platform = new Platform();
        var broker = new MusicSourceBroker();
        using (var manager = new PluginManager(broker, Store, platform))
        {
            Assert.True(await manager.RefreshAsync());
            Assert.Equal(PluginStatus.Pairing, manager.Snapshot.Listings.Single().Status);
            Assert.False(await manager.PairAsync(Item, new string('A', 64), Capability.Search));
            Assert.False(await manager.PairAsync(Item, Pin, Capability.Account));
            Assert.Equal(0, platform.Starts);
            Assert.True(await manager.PairAsync(Item, Pin, Capability.Search));
            await Until(() => broker.Plugins.Count == 1);
            Assert.Equal(Capability.Search, broker.Plugins.Single().Granted);
            Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, Id, default));
        }
        Assert.Empty(broker.Plugins);
        Assert.True(platform.Lifetime.IsCancellationRequested);
        using var restored = new PluginManager(broker, Store, platform);
        await restored.RefreshAsync();
        await Until(() => broker.Plugins.Count == 1);
        platform.Current = new([Item with { Revision = "new" }]);
        platform.Notify();
        await Until(() => restored.Snapshot.Listings.Single().Status == PluginStatus.NeedsConsent);
        Assert.Empty(broker.Plugins);
        Assert.False(await restored.PairAsync(Item, Pin, Capability.Search));
        platform.Current = new([Item with { SignerSha256 = new string('A', 64) }]);
        await restored.RefreshAsync();
        Assert.Equal(PluginStatus.Untrusted, restored.Snapshot.Listings.Single().Status);
        Assert.False(await restored.PairAsync(platform.Current.Items[0], new string('A', 64), Capability.Search));
        Assert.Equal(2, platform.Starts);
    }

    [Fact]
    public async Task ForegroundReturnRetriesExhaustedBindingOnceAndRespectsDisable()
    {
        var platform = new Platform { Fail = true };
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Store, platform);
        await manager.RefreshAsync();
        await manager.PairAsync(Item, Pin, Capability.Search);
        await Until(() => manager.Snapshot.Listings.Single().Attempts == 3);
        await manager.RefreshOnResumeAsync();
        await Until(() => platform.Starts == 4 && manager.Snapshot.Listings.Single().Status == PluginStatus.Ready);
        await manager.RefreshAsync();
        Assert.Equal(4, platform.Starts);
        platform.Fail = false;
        await manager.RefreshOnResumeAsync();
        await Until(() => broker.Plugins.Count == 1);
        Assert.Equal(5, platform.Starts);
        await manager.RefreshOnResumeAsync();
        Assert.Equal(5, platform.Starts);
        await manager.EnableAsync(Id, false);
        await manager.RefreshOnResumeAsync();
        Assert.Empty(broker.Plugins);
        Assert.Equal(5, platform.Starts);
    }

    [Fact]
    public async Task RecoveryIsBoundedAndManualRetryRestoresSourcePreferences()
    {
        var platform = new Platform { Fail = true };
        var broker = new MusicSourceBroker();
        broker.ConfigureProviders([], [Id]);
        using var manager = new PluginManager(broker, Store, platform);
        await manager.RefreshAsync();
        await manager.PairAsync(Item, Pin, Capability.Search);
        await Until(() => platform.Starts == 3 && manager.Snapshot.Listings.Single().Status == PluginStatus.Ready);
        Assert.Equal(PluginFailure.Transport, manager.Snapshot.Listings.Single().Failure);
        Assert.Equal(3, manager.Snapshot.Listings.Single().Attempts);
        platform.Fail = false;
        await manager.RefreshAsync();
        Assert.Equal(3, platform.Starts);
        await manager.RetryAsync(Id);
        await Until(() => broker.Plugins.Count == 1);
        var previous = broker.Plugins.Single();
        Assert.False(broker.IsProviderEnabled(Id));
        broker.ConfigureProviders([], []);
        var lose = platform.Lose!;
        lose();
        await Until(() => broker.Plugins is [var current] && current != previous);
        Assert.True(previous.IsSuspended);
        Assert.True(broker.IsProviderEnabled(Id));
        lose();
        await manager.EnableAsync(Id, false);
        Assert.Empty(broker.Plugins);
        Assert.Equal(PluginStatus.Disabled, manager.Snapshot.Listings.Single().Status);
        Assert.Equal(5, platform.Starts);
    }

    [Fact]
    public async Task ForgetDuringOpenCancelsTransportAndLeavesNoRetry()
    {
        var platform = new Platform { Delayed = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Store, platform);
        await manager.RefreshAsync();
        await manager.PairAsync(Item, Pin, Capability.Search);
        await Until(() => platform.Starts == 1);
        await manager.ForgetAsync(Id);
        Assert.True(platform.Lifetime.IsCancellationRequested);
        platform.Delayed.SetResult(platform);
        await manager.RefreshAsync();
        Assert.Empty(broker.Plugins);
        Assert.Equal(PluginStatus.Pairing, manager.Snapshot.Listings.Single().Status);
        Assert.Empty(manager.Snapshot.Approvals);
    }

    [Fact]
    public async Task BadStoreDoesNotOverwriteConsentOrBlockOtherSources()
    {
        var platform = new Platform();
        var broker = new MusicSourceBroker();
        File.WriteAllText(Store, "broken");
        using var manager = new PluginManager(broker, Store, platform);
        Assert.False(await manager.RefreshAsync());
        Assert.True(manager.Snapshot.StorageError);
        Assert.Equal("broken", File.ReadAllText(Store));
        Assert.Equal(0, platform.Starts);
    }

    private sealed class MultiPlatform : IPluginPlatform
    {
        public PluginScan Current = new([]);
        public readonly Dictionary<string, int> Starts = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Action> Lose = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Func<VerifiedPlugin, Action, CancellationToken, Task<IMusicChannel>>> Handlers = new(StringComparer.Ordinal);
        public event Action? Changed;
        public void Notify() => Changed?.Invoke();
        public PluginScan Scan() => Current;
        public Task<IMusicChannel> OpenAsync(VerifiedPlugin item, Action lost, CancellationToken lifetime)
        {
            var id = item.Manifest.ProviderId;
            lock (Starts) Starts[id] = Starts.GetValueOrDefault(id) + 1;
            lock (Lose) Lose[id] = lost;
            return Handlers[id](item, lost, lifetime);
        }
        public void Dispose() { }
    }

    private sealed class RecordingChannel(string providerId) : IMusicChannel
    {
        public readonly List<Request> Requests = [];
        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken token)
        {
            var req = MusicProtocol.ReadRequest(data);
            lock (Requests) Requests.Add(req);
            var reply = new Reply(req.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
            return Task.FromResult(MusicProtocol.Encode(req.Operation switch
            {
                Operation.Hello => reply with { Provider = providerId, Capabilities = Capability.Search | Capability.Resolve },
                Operation.Search => reply with { Songs = [new Song("track-1", "Tone " + providerId, "Artist", "Album", 180000)] },
                Operation.Resolve => reply with
                {
                    MediaUrl = $"https://media.example.invalid/{providerId}/{req.Quality ?? "auto"}.flac",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    Codec = req.Quality == "lossless" ? "FLAC" : "MP3",
                    BitrateKbps = req.Quality == "lossless" ? 960 : 320
                },
                _ => reply
            }));
        }
    }

    [Fact]
    public async Task ExceptionRecoveryCoversTimeoutProcessExitResumeAndDisable()
    {
        var mode = "timeout";
        var channel = new RecordingChannel(Id);
        var platform = new MultiPlatform { Current = new([Item]) };
        platform.Handlers[Id] = (_, _, _) => mode switch
        {
            "timeout" => Task.FromException<IMusicChannel>(new TimeoutException("handshake timed out")),
            "transport" => Task.FromException<IMusicChannel>(new IOException("bind blocked")),
            _ => Task.FromResult<IMusicChannel>(channel)
        };
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Store, platform);
        await manager.RefreshAsync();
        await manager.PairAsync(Item, Pin, Capability.Search | Capability.Resolve);

        // Timeout exhaustion allows one foreground attempt but no new retry loop.
        await Until(() => manager.Snapshot.Listings.Single() is { Status: PluginStatus.Ready, Attempts: 3, Failure: PluginFailure.Timeout });
        Assert.Equal(3, platform.Starts[Id]);
        await manager.RefreshAsync();
        Assert.Equal(3, platform.Starts[Id]);
        await manager.RefreshOnResumeAsync();
        await Until(() => manager.Snapshot.Listings.Single() is { Status: PluginStatus.Ready, Attempts: 4 });
        await manager.RefreshOnResumeAsync();
        Assert.Equal(4, platform.Starts[Id]);
        mode = "ok";
        await manager.RetryAsync(Id);
        await Until(() => broker.Plugins.Count == 1);
        Assert.Equal(5, platform.Starts[Id]);

        // 2. Three consecutive process exits exhaust auto-retries with Disconnected failure; manual retry recovers.
        for (int i = 0; i < 3; i++)
        {
            var current = broker.Plugins.Single();
            var startsBefore = platform.Starts[Id];
            platform.Lose[Id]();
            if (i < 2)
                await Until(() => broker.Plugins is [var next] && next != current && platform.Starts[Id] > startsBefore);
        }
        await Until(() => manager.Snapshot.Listings.Single() is { Status: PluginStatus.Ready, Attempts: 3, Failure: PluginFailure.Disconnected });
        Assert.Empty(broker.Plugins);
        var startsAtExhaust = platform.Starts[Id];
        await manager.RefreshOnResumeAsync();
        Assert.Equal(startsAtExhaust, platform.Starts[Id]); // Do not restart a crash loop.
        await manager.RetryAsync(Id);
        await Until(() => broker.Plugins.Count == 1);

        // 3. Transport failure exhaustion gets exactly one retry on foreground resume, and Disable stops all connects.
        mode = "transport";
        platform.Lose[Id]();
        await Until(() => manager.Snapshot.Listings.Single() is { Status: PluginStatus.Ready, Attempts: 3, Failure: PluginFailure.Transport });
        var beforeResume = platform.Starts[Id];
        await manager.RefreshOnResumeAsync();
        await Until(() => platform.Starts[Id] == beforeResume + 1 && manager.Snapshot.Listings.Single().Status == PluginStatus.Ready);
        mode = "ok";
        await manager.EnableAsync(Id, false);
        Assert.Equal(PluginStatus.Disabled, manager.Snapshot.Listings.Single().Status);
        await manager.RefreshAsync();
        await manager.RefreshOnResumeAsync();
        Assert.Empty(broker.Plugins);
        Assert.Equal(beforeResume + 1, platform.Starts[Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DualPluginIsolationAcrossImportOrdersAndFailures(bool reverseOrder)
    {
        var pinA = new string('A', 64);
        var pinB = new string('C', 64);
        var itemA = new VerifiedPlugin(
            new(1, "plugin.alpha", "Alpha", "com.alpha", 1, Capability.Search | Capability.Resolve, "media.example.invalid"),
            "com.alpha", pinA, 1, PluginManifest.Supported, "r1");
        var itemB = new VerifiedPlugin(
            new(1, "plugin.beta", "Beta", "com.beta", 1, Capability.Search | Capability.Resolve, "media.example.invalid"),
            "com.beta", pinB, 1, PluginManifest.Supported, "r1");
        var items = reverseOrder ? new[] { itemB, itemA } : new[] { itemA, itemB };

        var modeA = "ok";
        var hangA = new TaskCompletionSource<IMusicChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chanA = new RecordingChannel("plugin.alpha");
        var chanB = new RecordingChannel("plugin.beta");
        var platform = new MultiPlatform { Current = new(items) };
        platform.Handlers["plugin.alpha"] = (_, _, ct) => modeA switch
        {
            "hang" => hangA.Task.WaitAsync(ct),
            "timeout" => Task.FromException<IMusicChannel>(new TimeoutException("alpha timeout")),
            _ => Task.FromResult<IMusicChannel>(chanA)
        };
        platform.Handlers["plugin.beta"] = (_, _, _) => Task.FromResult<IMusicChannel>(chanB);

        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Store, platform);
        await manager.RefreshAsync();

        // Pair in the chosen order with distinct quality preferences.
        if (reverseOrder)
        {
            Assert.True(await manager.PairAsync(itemB, pinB, Capability.Search | Capability.Resolve, preferredQuality: "high"));
            Assert.True(await manager.PairAsync(itemA, pinA, Capability.Search | Capability.Resolve, preferredQuality: "standard"));
        }
        else
        {
            Assert.True(await manager.PairAsync(itemA, pinA, Capability.Search | Capability.Resolve, preferredQuality: "standard"));
            Assert.True(await manager.PairAsync(itemB, pinB, Capability.Search | Capability.Resolve, preferredQuality: "high"));
        }
        await Until(() => broker.Plugins.Count == 2);

        async Task AssertBetaHealthy(string expectedQuality)
        {
            var beta = Assert.Single(broker.Plugins, p => p.Descriptor.Id == "plugin.beta");
            Assert.Equal(expectedQuality, beta.PreferredQuality);
            var results = await broker.SearchAcrossProvidersAsync("tone", 5, "plugin.beta", default);
            Assert.Single(results);
            var resolved = await beta.ResolveAsync(new ProviderTrackRef("plugin.beta", "track-1"), null, default);
            Assert.NotNull(resolved.Media);
            Assert.Equal(expectedQuality, chanB.Requests.Last(r => r.Operation == Operation.Resolve).Quality);
        }

        await AssertBetaHealthy("high");
        var betaGenBefore = broker.Plugins.Single(p => p.Descriptor.Id == "plugin.beta").Generation;

        // 1. Alpha times out repeatedly -> Beta stays connected, searchable, resolvable with intact quality preference.
        modeA = "timeout";
        platform.Lose["plugin.alpha"]();
        await Until(() => manager.Snapshot.Listings.Single(l => l.Plugin.Manifest.ProviderId == "plugin.alpha") is
            { Status: PluginStatus.Ready, Attempts: 3, Failure: PluginFailure.Timeout });
        Assert.Equal(betaGenBefore, broker.Plugins.Single(p => p.Descriptor.Id == "plugin.beta").Generation);
        await AssertBetaHealthy("high");

        // 2. Alpha hangs on reconnect while Beta updates quality to lossless -> Beta reconnects cleanly without waiting on Alpha.
        modeA = "hang";
        await manager.RetryAsync("plugin.alpha");
        await Until(() => manager.Snapshot.Listings.Single(l => l.Plugin.Manifest.ProviderId == "plugin.alpha").Status == PluginStatus.Connecting);
        Assert.True(await manager.SetQualityAsync("plugin.beta", "lossless"));
        await Until(() => broker.Plugins.Any(p => p.Descriptor.Id == "plugin.beta" && p.PreferredQuality == "lossless"));
        await AssertBetaHealthy("lossless");

        // 3. Disabling Alpha cancels its pending hang and leaves Beta completely intact.
        Assert.True(await manager.EnableAsync("plugin.alpha", false));
        Assert.Equal(PluginStatus.Disabled, manager.Snapshot.Listings.Single(l => l.Plugin.Manifest.ProviderId == "plugin.alpha").Status);
        await AssertBetaHealthy("lossless");
        Assert.Equal("standard", manager.Snapshot.Approvals.Single(a => a.Manifest.ProviderId == "plugin.alpha").PreferredQuality);
        Assert.Equal("lossless", manager.Snapshot.Approvals.Single(a => a.Manifest.ProviderId == "plugin.beta").PreferredQuality);
    }
}
