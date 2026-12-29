using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services.Music;

internal enum PluginStatus { Missing, Pairing, Conflict, Untrusted, Downgrade, NeedsConsent, Disabled, Ready, Connecting, Connected }
internal enum PluginFailure { Transport, Timeout, Identity, Protocol, Disconnected }
internal sealed record PluginListing(VerifiedPlugin Plugin, PluginStatus Status, Capability Available,
    Capability Granted = Capability.None, PluginFailure? Failure = null, int Attempts = 0,
    VerifiedPlugin? Previous = null)
{
    public bool CanRetryOnResume => Status == PluginStatus.Ready && Failure == PluginFailure.Transport && Attempts >= 3;
}

// One registry per host profile. Platform discovery supplies a complete snapshot, never live channels.
// Policy is independently provisioned by the host, not derived from the discovered manifests.
internal sealed partial class PluginRegistry : IDisposable
{
    // Only isolated builds supply reviewed publisher bindings. No runtime trust file or manifest opt-in.
    static partial void AddReviewedPublishers(List<PluginBinding> bindings);
    private static readonly Dictionary<string, PluginBinding> Reviewed = LoadReviewed();
    private static Dictionary<string, PluginBinding> LoadReviewed()
    {
        var bindings = new List<PluginBinding>();
        AddReviewedPublishers(bindings);
        return bindings.ToDictionary(b => b.ProviderId, StringComparer.OrdinalIgnoreCase);
    }

    internal static string? KnownPublisher(VerifiedPlugin item, PluginApproval? approval)
    {
        if (approval != null)
        {
            var previous = Binding(approval.Manifest, approval.SignerSha256);
            return item.Matches(previous) ? previous.Publisher : null;
        }
        return Reviewed.TryGetValue(item.Manifest.ProviderId, out var binding) && item.Matches(binding)
            ? binding.Publisher : null;
    }

    internal static Capability Reviewable(VerifiedPlugin item, PluginApproval? approval)
    {
        if (approval != null && (KnownPublisher(item, approval) == null || approval.Manifest.Version > item.Version))
            return Capability.None;
        if (Reviewed.TryGetValue(item.Manifest.ProviderId, out var binding))
            return item.Matches(binding) ? item.Available(binding) : Capability.None;
        return item.PlatformAllowed & item.Manifest.Requested & PluginManifest.Supported;
    }
    private readonly object _gate = new();
    private readonly string _file;
    private readonly bool _manual;
    private readonly Dictionary<string, PluginBinding> _policy;
    private readonly Dictionary<string, PluginApproval> _approvals = new();
    private readonly HashSet<string> _unsaved = new();
    private readonly Dictionary<string, VerifiedPlugin> _installed = new();
    private readonly Dictionary<string, Connection> _connections = new();
    private bool _disposed;

    private sealed class Connection
    {
        private int _closed;
        internal readonly CancellationTokenSource Stop = new();
        internal PluginMusicProvider? Provider;

        internal void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            // A failing observer or transport must not prevent other peers from being revoked.
            try { Provider?.Revoke(); }
            catch (Exception) { Serilog.Log.Warning("Plugin session cleanup failed"); }
            try { Stop.Cancel(); }
            catch (AggregateException) { Serilog.Log.Warning("Plugin transport cleanup failed"); }
        }
    }

    internal PluginRegistry(string file, IEnumerable<PluginBinding> policy, bool manualPairing = false)
    {
        _file = Path.GetFullPath(file);
        _policy = policy.ToDictionary(p => p.ProviderId, StringComparer.OrdinalIgnoreCase);
        _manual = manualPairing;
        if (_manual && _policy.Count != 0) throw new ArgumentException("Use one trust source");
        try
        {
            using var input = File.OpenRead(_file);
            if (input.Length > 256 * 1024) throw new InvalidDataException("Approval store too large");
            var entries = JsonSerializer.Deserialize(input, PluginJson.Strict.PluginApprovalArray)
                ?? throw new InvalidDataException("Missing approval data");
            foreach (var entry in entries)
            {
                if (entry?.Manifest?.IsValid() != true || entry.Selected == Capability.None ||
                    (entry.Selected & ~entry.Manifest.Requested) != 0 ||
                    (entry.AllowDj && !CanApproveDj(entry.Manifest, entry.Selected)) ||
                    !MusicProtocol.IsValidQuality(entry.PreferredQuality) ||
                    !_approvals.TryAdd(entry.Manifest.ProviderId, entry))
                    throw new InvalidDataException("Invalid plugin approval");
                if (_manual) _policy.Add(entry.Manifest.ProviderId, Binding(entry.Manifest, entry.SignerSha256));
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static PluginBinding Binding(PluginManifest m, string fingerprint) =>
        new(m.ProviderId, m.DisplayName, fingerprint, m.Package, m.MediaHost, PluginManifest.Supported, m.LoginHost);

    internal PluginApproval[] Approvals { get { lock (_gate) return _approvals.Values.ToArray(); } }
    internal PluginMusicProvider[] Connected
    {
        get { lock (_gate) return _connections.Values.Select(c => c.Provider).OfType<PluginMusicProvider>().ToArray(); }
    }

    // Host-only consent. A manifest or a successful handshake cannot opt the user in.
    internal static bool CanApproveDj(PluginManifest manifest, Capability selected) =>
        selected.HasFlag(Capability.Search | Capability.Resolve) &&
        !PluginMediaHostPolicy.IsOffline(manifest.MediaHost);

    internal static string? NormalizeQuality(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality)) return null;
        var clean = quality.Trim().ToLowerInvariant();
        if (clean == "auto") return null;
        if (clean is not ("standard" or "high" or "lossless"))
            throw new ArgumentOutOfRangeException(nameof(quality));
        return clean;
    }

    internal void Pair(VerifiedPlugin reviewed, string fingerprint, Capability selected, bool allowDj = false,
        string? preferredQuality = null)
    {
        var id = reviewed.Manifest.ProviderId;
        var binding = Binding(reviewed.Manifest, fingerprint);
        lock (_gate)
        {
            if (!_manual || _installed.GetValueOrDefault(id) != reviewed || !reviewed.Matches(binding) ||
                (_policy.TryGetValue(id, out var previous) && previous != binding))
                throw new UnauthorizedAccessException("Publisher mismatch");
            _policy[id] = binding;
            try { Approve(reviewed, selected, allowDj, preferredQuality); }
            catch
            {
                if (!_approvals.ContainsKey(id)) _policy.Remove(id);
                throw;
            }
        }
    }

    private PluginListing Inspect(VerifiedPlugin plugin)
    {
        var id = plugin.Manifest.ProviderId;
        var allowed = _manual ? Reviewable(plugin, null) : PluginManifest.Supported;
        if (_manual && Reviewed.ContainsKey(id) && allowed == Capability.None)
            return new(plugin, PluginStatus.Untrusted, Capability.None);
        if (_manual && !_policy.ContainsKey(id) && plugin.Matches(Binding(plugin.Manifest, plugin.SignerSha256)))
            return new(plugin, PluginStatus.Pairing, allowed);
        if (!_policy.TryGetValue(id, out var policy) || !plugin.Matches(policy))
            return new(plugin, PluginStatus.Untrusted, Capability.None);
        var available = plugin.Available(policy) & allowed;
        if (!_approvals.TryGetValue(id, out var approval))
            return new(plugin, PluginStatus.NeedsConsent, available);
        if (approval.Manifest.Version > plugin.Version)
            return new(plugin, PluginStatus.Downgrade, Capability.None);
        if (_unsaved.Contains(id) || approval.Manifest != plugin.Manifest || approval.SignerSha256 != plugin.SignerSha256 ||
            approval.Revision != plugin.Revision || (approval.Selected & ~available) != 0)
            return new(plugin, PluginStatus.NeedsConsent, available);
        var status = _connections.GetValueOrDefault(id) switch
        {
            null => PluginStatus.Ready,
            { Provider: null } => PluginStatus.Connecting,
            _ => PluginStatus.Connected
        };
        return new(plugin, approval.Enabled ? status : PluginStatus.Disabled, available,
            _connections.GetValueOrDefault(id)?.Provider?.Granted ?? Capability.None);
    }

    internal IReadOnlyList<PluginListing> Discover(IEnumerable<VerifiedPlugin> snapshot,
        IEnumerable<string>? reservedNames = null)
    {
        var plugins = snapshot.ToArray();
        static HashSet<string> Duplicates(IEnumerable<string> values) =>
            values.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
                .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = Duplicates(plugins.Select(p => p.Manifest.ProviderId));
        var packages = Duplicates(plugins.Select(p => p.Package));
        var names = Duplicates(plugins.Select(p => p.Manifest.DisplayName));
        if (reservedNames != null) names.UnionWith(reservedNames);
        var removed = new List<Connection>();
        var listings = new List<PluginListing>();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var previous = new Dictionary<string, VerifiedPlugin>(_installed);
            _installed.Clear();
            foreach (var plugin in plugins)
            {
                var id = plugin.Manifest.ProviderId;
                if (ids.Contains(id) || packages.Contains(plugin.Package) || names.Contains(plugin.Manifest.DisplayName))
                {
                    listings.Add(new(plugin, PluginStatus.Conflict, Capability.None));
                    continue;
                }
                if (previous.GetValueOrDefault(id) != plugin && _connections.Remove(id, out var changed))
                    removed.Add(changed);
                var listing = Inspect(plugin);
                listings.Add(listing);
                if (listing.Status != PluginStatus.Untrusted) _installed.Add(id, plugin);
            }
            foreach (var id in _connections.Keys.Except(_installed.Keys).ToArray())
                if (_connections.Remove(id, out var lost)) removed.Add(lost);
        }
        foreach (var connection in removed) connection.Close();
        return listings;
    }

    // Bind consent to the exact snapshot reviewed by the user, including update and domain changes.
    internal void Approve(VerifiedPlugin reviewed, Capability selected, bool allowDj = false,
        string? preferredQuality = null) =>
        Change(reviewed.Manifest.ProviderId, _ =>
        {
            var listing = Inspect(reviewed);
            var normalizedQuality = NormalizeQuality(preferredQuality);
            if (_installed.GetValueOrDefault(reviewed.Manifest.ProviderId) != reviewed ||
                listing.Status is PluginStatus.Downgrade or PluginStatus.Untrusted or PluginStatus.Pairing ||
                selected == Capability.None || (selected & ~listing.Available) != 0 ||
                (allowDj && !CanApproveDj(reviewed.Manifest, selected)))
                throw new UnauthorizedAccessException("Invalid plugin consent");
            return new(reviewed.Manifest, reviewed.SignerSha256, selected, _approvals.GetValueOrDefault(reviewed.Manifest.ProviderId)?.Enabled ?? true,
                reviewed.Revision, allowDj, normalizedQuality);
        });

    internal void SetQuality(string id, string? preferredQuality) => Change(id, current =>
    {
        if (current == null || PluginMediaHostPolicy.IsOffline(current.Manifest.MediaHost) ||
            !current.Selected.HasFlag(Capability.Resolve))
            throw new UnauthorizedAccessException("Plugin does not support quality preference");
        return current with { PreferredQuality = NormalizeQuality(preferredQuality) };
    });

    internal void SetEnabled(string id, bool enabled) => Change(id, current =>
    {
        if (current == null || (enabled && (!_installed.TryGetValue(id, out var plugin) ||
            Inspect(plugin).Status is not (PluginStatus.Disabled or PluginStatus.Ready or PluginStatus.Connecting or PluginStatus.Connected))))
            throw new UnauthorizedAccessException("Plugin requires consent");
        return current with { Enabled = enabled };
    });

    internal void Forget(string id) => Change(id, _ => null);

    private void Change(string id, Func<PluginApproval?, PluginApproval?> update)
    {
        Connection? old = null;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var current = _approvals.GetValueOrDefault(id);
                var next = update(current);
                if (next == current && !_unsaved.Contains(id)) return;
                _connections.Remove(id, out old);
                // Never leave a live session usable if saving a revocation fails.
                _unsaved.Add(id);
                var entries = _approvals.Values.Where(a => a.Manifest.ProviderId != id).ToList();
                if (next != null) entries.Add(next);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(entries.ToArray(), PluginJson.Strict.PluginApprovalArray);
                if (bytes.Length > 256 * 1024) throw new InvalidDataException("Approval store too large");
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                var tmp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tmp, bytes);
                    AtomicFile.Move(tmp, _file);
                }
                finally { File.Delete(tmp); }
                if (next == null)
                {
                    _approvals.Remove(id);
                    if (_manual) _policy.Remove(id);
                }
                else _approvals[id] = next;
                _unsaved.Remove(id);
            }
        }
        finally { old?.Close(); }
    }

    // The transport owner binds its lifetime to 'stop' and closes the peer on cancellation.
    internal async Task<PluginMusicProvider> ConnectAsync(string id,
        Func<VerifiedPlugin, CancellationToken, Task<IMusicChannel>> open, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var connection = new Connection();
        VerifiedPlugin plugin;
        PluginBinding binding;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_installed.TryGetValue(id, out plugin!) || Inspect(plugin).Status != PluginStatus.Ready ||
                !_connections.TryAdd(id, connection))
                throw new UnauthorizedAccessException("Plugin not ready");
            var approval = _approvals[id];
            binding = _policy[id] with { Allowed = approval.Selected, AllowDj = approval.AllowDj, PreferredQuality = approval.PreferredQuality };
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, connection.Stop.Token);
            timeout.CancelAfter(MusicProtocol.MaxTimeoutMs);
            timeout.Token.ThrowIfCancellationRequested();
            var channel = await open(plugin, connection.Stop.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            var provider = await PluginMusicProvider.ConnectAsync(binding, plugin.SignerSha256, plugin.Package,
                channel, timeout.Token).ConfigureAwait(false);
            if (provider.Granted == Capability.None) throw new InvalidDataException("No shared capabilities");
            lock (_gate)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (_connections.GetValueOrDefault(id) != connection) throw new OperationCanceledException();
                connection.Provider = provider;
                return provider;
            }
        }
        catch
        {
            lock (_gate)
                if (_connections.GetValueOrDefault(id) == connection) _connections.Remove(id);
            connection.Close();
            throw;
        }
    }

    // A late exit notification from a replaced process must not terminate the new session.
    internal void Disconnect(PluginMusicProvider provider)
    {
        var id = provider.Descriptor.Id;
        Connection? connection;
        lock (_gate)
        {
            if (!_connections.TryGetValue(id, out connection) || connection.Provider != provider) return;
            _connections.Remove(id);
        }
        connection.Close();
    }

    public void Dispose()
    {
        Connection[] connections;
        lock (_gate)
        {
            _disposed = true;
            connections = _connections.Values.ToArray();
            _connections.Clear();
        }
        foreach (var connection in connections) connection.Close();
    }
}
