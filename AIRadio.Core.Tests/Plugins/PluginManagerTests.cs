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
        await Until(() => broker.Plugins.Count == 1 && broker.Plugins[0] != previous);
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
}
