using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services.Music;

internal sealed record PluginSnapshot(PluginListing[] Listings, PluginApproval[] Approvals,
    int Rejected, bool StorageError = false, int Incompatible = 0);

// Serializes package snapshots and durable changes off the UI thread. Opening a transport does
// not hold the queue: a disable, uninstall or shutdown can cancel a pending handshake.
internal sealed class PluginManager : IDisposable
{
    private readonly IPluginPlatform _platform;
    private readonly MusicSourceBroker _broker;
    private readonly string _file;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, PluginFailure> _failures = new();
    private readonly Dictionary<string, object> _waiting = new();
    private PluginRegistry? _registry;
    private PluginScan _scan = new([]);
    private int _scheduled;
    private int _disposed;
    internal event Action? Changed;
    private volatile PluginSnapshot _snapshot = new([], [], 0);
    internal PluginSnapshot Snapshot => _snapshot;
    internal bool CanImport => _platform is IPluginImporter;

    internal PluginManager(MusicSourceBroker broker, string file, IPluginPlatform platform)
    {
        _broker = broker;
        _file = file;
        _platform = platform;
        _platform.Changed += ScheduleRefresh;
        broker.PluginManager = this;
    }

    private void ScheduleRefresh()
    {
        if (Interlocked.Exchange(ref _scheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(350).ConfigureAwait(false);
            Interlocked.Exchange(ref _scheduled, 0);
            await RefreshAsync().ConfigureAwait(false);
        });
    }

    internal Task<bool> RefreshAsync() => RunAsync(null, true);

    // Some Android launchers allow binding only after the user opens the companion.
    // A foreground transition gets one attempt, without restarting the automatic retry loop.
    internal Task<bool> RefreshOnResumeAsync() => RunAsync(() =>
    {
        foreach (var row in _snapshot.Listings)
            // One extra chance after a slow start. Never reopen an exhausted crash loop.
            if (row.CanRetryOnResume ||
                row is { Status: PluginStatus.Ready, Failure: PluginFailure.Timeout, Attempts: 3 })
                _waiting.Remove(row.Plugin.Manifest.ProviderId);
        return Task.CompletedTask;
    }, true);
    internal Task<bool> ImportAsync(Stream input) => RunAsync(async () =>
    {
        await ((IPluginImporter)_platform).ImportAsync(input, _stop.Token).ConfigureAwait(false);
    }, true);

    internal Task<IPluginPreview> PreviewAsync(Stream input) =>
        Task.Run(async () =>
        {
            await _gate.WaitAsync(_stop.Token).ConfigureAwait(false);
            try { return await ((IPluginImporter)_platform).PreviewAsync(input, _stop.Token).ConfigureAwait(false); }
            finally { _gate.Release(); }
        });

    internal Task<bool> InstallAsync(IPluginPreview preview, PluginApproval? previous, string fingerprint,
        Capability selected, bool dj) => RunAsync(() =>
    {
        var plugin = preview.Item;
        var id = plugin.Manifest.ProviderId;
        var approval = _registry!.Approvals.SingleOrDefault(a => a.Manifest.ProviderId == id);
        var available = PluginRegistry.Reviewable(plugin, approval);
        var scan = _platform.Scan();
        var reserved = _broker.GetProviderDescriptors().Where(d => !d.Id.StartsWith("plugin.", StringComparison.Ordinal))
            .Select(d => d.DisplayName).ToArray();
        if (approval != previous || fingerprint != plugin.SignerSha256 || selected == Capability.None ||
            (selected & ~available) != 0 || (dj && !PluginRegistry.CanApproveDj(plugin.Manifest, selected)) ||
            reserved.Contains(plugin.Manifest.DisplayName, StringComparer.OrdinalIgnoreCase) ||
            scan.Items.Any(p => p != preview.Current && (p.Package.Equals(plugin.Package, StringComparison.OrdinalIgnoreCase) ||
                p.Manifest.DisplayName.Equals(plugin.Manifest.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                p.Manifest.ProviderId.Equals(id, StringComparison.OrdinalIgnoreCase))))
            throw new UnauthorizedAccessException();
        preview.Commit(_stop.Token);
        // Exact revision matching keeps an interrupted update inactive until approved or restored.
        _scan = _platform.Scan();
        _registry.Discover(_scan.Items, reserved);
        _registry.Pair(plugin, fingerprint, selected, dj, approval?.PreferredQuality);
        _failures.Remove(id);
        _waiting.Remove(id);
        _restarts.Remove(id);
        return Task.CompletedTask;
    }, true);

    internal Task<bool> PairAsync(VerifiedPlugin item, string fingerprint, Capability selected, bool allowDj = false,
        string? preferredQuality = null) =>
        ModifyAsync(item.Manifest.ProviderId, r => r.Pair(item, fingerprint, selected, allowDj, preferredQuality));
    internal Task<bool> SetQualityAsync(string id, string? preferredQuality) =>
        ModifyAsync(id, r => r.SetQuality(id, preferredQuality));
    internal Task<bool> ForgetAsync(string id) => ModifyAsync(id, r => r.Forget(id));
    internal Task<bool> RestoreAsync(VerifiedPlugin item, VerifiedPlugin previous) => RunAsync(() =>
    {
        var id = item.Manifest.ProviderId;
        if (_platform is not IPluginRecovery recovery || _scan.Backups?.GetValueOrDefault(id) != previous ||
            !_scan.Items.Contains(item)) throw new UnauthorizedAccessException();
        recovery.Restore(item, previous);
        // A user-confirmed recovery must never run the old binary with the newer grant.
        _registry!.Forget(id);
        return Task.CompletedTask;
    }, true);
    internal Task<bool> RemoveAsync(VerifiedPlugin item) => RunAsync(() =>
    {
        if (_registry!.Approvals.Any(a => a.Manifest.ProviderId == item.Manifest.ProviderId))
            throw new InvalidOperationException("Forget the pairing first");
        ((IPluginImporter)_platform).Remove(item);
        return Task.CompletedTask;
    }, true);
    internal Task<bool> EnableAsync(string id, bool enabled) => ModifyAsync(id, r => r.SetEnabled(id, enabled));
    internal Task<bool> RetryAsync(string id) => ModifyAsync(id, _ => { });

    private Task<bool> ModifyAsync(string id, Action<PluginRegistry> change) => RunAsync(() =>
    {
        change(_registry!);
        _failures.Remove(id);
        _restarts.Remove(id);
        _waiting.Remove(id);
        return Task.CompletedTask;
    }, false);

    private Task<bool> RunAsync(Func<Task>? change, bool scan) => Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stop.IsCancellationRequested) return false;
            _registry ??= new PluginRegistry(_file, [], manualPairing: true);
            bool success = true;
            try { if (change != null) await change().ConfigureAwait(false); }
            catch (Exception) { success = false; }
            if (scan)
            {
                try { _scan = _platform.Scan(); }
                catch (Exception) { _scan = new([], 1); success = false; }
            }
            Publish(_registry);
            return success;
        }
        catch (Exception)
        {
            _registry?.Dispose();
            _registry = null;
            _waiting.Clear();
            _broker.ReplacePlugins([]);
            _failures.Clear();
            _restarts.Clear();
            _snapshot = new([], [], 0, true);
            Changed?.Invoke();
            return false;
        }
        finally { _gate.Release(); }
    });

    private void Publish(PluginRegistry registry)
    {
        var reserved = _broker.GetProviderDescriptors().Where(d => !d.Id.StartsWith("plugin.", StringComparison.Ordinal))
            .Select(d => d.DisplayName);
        var approvals = registry.Approvals;
        var listings = registry.Discover(_scan.Items, reserved).ToList();
        foreach (var entry in approvals)
        {
            var manifest = entry.Manifest;
            if (!listings.Any(l => l.Plugin.Manifest.ProviderId == manifest.ProviderId))
                listings.Add(new(new(manifest, manifest.Package, entry.SignerSha256, manifest.Version,
                    Capability.None, entry.Revision), PluginStatus.Missing, Capability.None));
        }
        _broker.ReplacePlugins(registry.Connected);
        foreach (var pending in _waiting.Keys.ToArray())
            if (!listings.Any(l => l.Plugin.Manifest.ProviderId == pending &&
                l.Status is PluginStatus.Connecting or PluginStatus.Connected or PluginStatus.Ready))
            {
                _waiting.Remove(pending);
                _restarts.Remove(pending);
                _failures.Remove(pending);
            }
        for (int i = 0; i < listings.Count; i++)
        {
            var row = listings[i];
            var id = row.Plugin.Manifest.ProviderId;
            if (_scan.Backups?.GetValueOrDefault(id) is { } backup)
                listings[i] = row = row with { Previous = backup };
            if (_failures.TryGetValue(id, out var error) && row.Status is PluginStatus.Ready or PluginStatus.Connecting)
                listings[i] = row = row with { Failure = error, Attempts = _restarts.GetValueOrDefault(id) };
            if (row.Status != PluginStatus.Ready || _waiting.ContainsKey(id) || _stop.IsCancellationRequested) continue;
            var ticket = _waiting[id] = new object();
            listings[i] = row with { Status = PluginStatus.Connecting };
            _ = ConnectAsync(registry, id, ticket);
        }
        _snapshot = new(listings.ToArray(), approvals, _scan.Rejected, Incompatible: _scan.Incompatible);
        Changed?.Invoke();
    }

    private async Task ConnectAsync(PluginRegistry registry, string id, object ticket)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken lifetime = default;
        PluginMusicProvider? provider = null;
        var connectingAt = Environment.TickCount64;
        var failure = PluginFailure.Disconnected;
        try
        {
            provider = await registry.ConnectAsync(id, (plugin, stop) =>
            {
                lifetime = stop;
                return Task.Run(() => _platform.OpenAsync(plugin, () => lost.TrySetResult(), stop), stop);
            }, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex switch
            {
                OperationCanceledException or TimeoutException => PluginFailure.Timeout,
                UnauthorizedAccessException => PluginFailure.Identity,
                InvalidDataException or System.Text.Json.JsonException => PluginFailure.Protocol,
                _ => PluginFailure.Transport
            };
        }
        var active = provider;
        var started = Environment.TickCount64;
        if (active != null)
        {
            await RunAsync(() =>
            {
                if (registry == _registry && registry.Connected.Contains(active))
                {
                    _waiting.Remove(id);
                    if (_restarts.GetValueOrDefault(id) >= 3) _restarts.Remove(id);
                    if (_failures.Remove(id))
                        Serilog.Log.Information("Plugin {PluginId} reconnected in {ElapsedMs} ms",
                            id, Environment.TickCount64 - connectingAt);
                }
                return Task.CompletedTask;
            }, false).ConfigureAwait(false);
            try { await lost.Task.WaitAsync(lifetime).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        int attempt = 0;
        await RunAsync(() =>
        {
            if (registry != _registry || (active == null ? _waiting.GetValueOrDefault(id) != ticket :
                !registry.Connected.Contains(active))) return Task.CompletedTask;
            if (active != null) registry.Disconnect(active);
            if (Environment.TickCount64 - started > 60000) _restarts.Remove(id);
            _waiting[id] = ticket;
            attempt = _restarts[id] = _restarts.GetValueOrDefault(id) + 1;
            _failures[id] = failure;
            Serilog.Log.Warning("Plugin {PluginId} {Failure} attempt={Attempt} handshakeMs={HandshakeMs} connectedMs={ConnectedMs} retryMs={RetryMs}",
                id, failure, attempt, started - connectingAt, active == null ? 0L : Environment.TickCount64 - started,
                attempt <= 2 ? 500 * attempt : -1);
            return Task.CompletedTask;
        }, false).ConfigureAwait(false);
        if (attempt is < 1 or > 2) return;
        try { await Task.Delay(500 * attempt, _stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        await RunAsync(() =>
        {
            if (_waiting.GetValueOrDefault(id) == ticket) _waiting.Remove(id);
            return Task.CompletedTask;
        }, true).ConfigureAwait(false);
    }

    private readonly Dictionary<string, int> _restarts = new();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _platform.Changed -= ScheduleRefresh;
        _stop.Cancel();
        _gate.Wait();
        try
        {
            _registry?.Dispose();
            _platform.Dispose();
            _broker.ReplacePlugins([]);
            _broker.PluginManager = null;
        }
        finally { _gate.Release(); }
    }
}
