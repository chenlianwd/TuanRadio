using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services.Music;

// Host policy is provisioned independently of the plugin's self-description.
// Pilot IDs cannot claim built-in sources or their saved account data.
internal sealed record PluginBinding(string ProviderId, string DisplayName, string Publisher,
    string Package, string MediaHost, Capability Allowed, string? LoginHost = null, bool AllowDj = false,
    string? PreferredQuality = null);

// In-memory only. A queued item may outlive its account, its URL or the entire plugin.
internal sealed class PluginGrant(PluginMusicProvider owner, long generation, TimeProvider clock,
    DateTimeOffset expiresAt, string sourceId, string url)
{
    private int _used;
    internal bool IsCurrentForDj => owner.CanUseForDj && owner.Generation == generation;

    internal bool ValidFor(string? source, string path) =>
        source == sourceId && path == url && Volatile.Read(ref _used) == 0 &&
        clock.GetUtcNow() < expiresAt && owner.Generation == generation;

    internal bool TryConsume(string? source, string path) =>
        ValidFor(source, path) && Interlocked.Exchange(ref _used, 1) == 0;

    // A consumed grant covers only this playback's network opens, including seeks and redirects.
    internal bool AllowsRequest(Uri uri) => Volatile.Read(ref _used) == 1 &&
        owner.Generation == generation && !owner.IsSuspended && clock.GetUtcNow() < expiresAt &&
        uri.IsAbsoluteUri && owner.Allows(uri);
}

internal sealed partial class PluginMusicProvider : IMusicProvider
{
    private static readonly TimeSpan MaxGrantLifetime = TimeSpan.FromMinutes(15);
    private sealed record SessionState(long Generation, CancellationTokenSource Cts);

    private readonly IMusicChannel _channel;
    private readonly PluginBinding _binding;
    private readonly TimeProvider _clock;
    private readonly object _sessionGate = new();
    private Capability _granted;
    private SessionState _sessionState = new(1, new CancellationTokenSource());
    internal long Generation => Volatile.Read(ref _sessionState).Generation;
    internal void InvalidateSession()
    {
        SessionState previous;
        lock (_sessionGate)
        {
            previous = _sessionState;
            _sessionState = new SessionState(previous.Generation + 1, new CancellationTokenSource());
        }
        previous.Cts.Cancel();
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }
    internal event EventHandler? SessionChanged;
    internal Capability Granted => _granted;
    internal bool CanPlaySearchResults => !IsSuspended && !IsOfflineCheck &&
        Granted.HasFlag(Capability.Search | Capability.Resolve);
    internal bool CanUseForDj => _binding.AllowDj && CanPlaySearchResults;
    internal bool IsOfflineCheck => PluginMediaHostPolicy.IsOffline(_binding.MediaHost);
    internal string Publisher => _binding.Publisher;
    internal string? PreferredQuality => _binding.PreferredQuality;
    public MusicProviderDescriptor Descriptor { get; }

    private PluginMusicProvider(PluginBinding binding, IMusicChannel channel, TimeProvider clock)
    {
        _binding = binding;
        _channel = channel;
        _clock = clock;
        // Explicit searches may have to initialize the plugin's network session on first use.
        Descriptor = new(binding.ProviderId, binding.DisplayName, ProviderNetworkScope.PublicInternet,
            SearchBudget: TimeSpan.FromMilliseconds(MusicProtocol.MaxTimeoutMs));
    }

    // Both observed values must come from the platform/installer, never from Hello.
    internal static async Task<PluginMusicProvider> ConnectAsync(PluginBinding binding, string observedPublisher,
        string observedPackage, IMusicChannel channel, CancellationToken token, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(binding.Publisher) || string.IsNullOrWhiteSpace(binding.Package) ||
            binding.Publisher != observedPublisher || binding.Package != observedPackage ||
            !binding.ProviderId.StartsWith("plugin.", StringComparison.Ordinal) ||
            !ValidId(binding.ProviderId) || binding.ProviderId.Length <= "plugin.".Length ||
            string.IsNullOrWhiteSpace(binding.DisplayName) ||
            !PluginMediaHostPolicy.IsValidMediaHostSpec(binding.MediaHost) ||
            (binding.LoginHost != null && !PluginMediaHostPolicy.IsExactHost(binding.LoginHost)) ||
            !MusicProtocol.IsValidQuality(binding.PreferredQuality))
            throw new UnauthorizedAccessException("Plugin binding mismatch");
        var provider = new PluginMusicProvider(binding, channel, clock ?? TimeProvider.System);
        var hello = await provider.SendAsync(Operation.Hello, "", 0, token).ConfigureAwait(false);
        if (hello.Provider != binding.ProviderId || hello.Status != Status.Ok)
            throw new InvalidDataException("Unexpected plugin identity");
        provider._granted = hello.Capabilities & binding.Allowed & PluginManifest.Supported;
        return provider;
    }

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private async Task<Reply> SendAsync(Operation operation, string value, int limit, CancellationToken token,
        string? cursor = null, string? quality = null, bool? refresh = null)
    {
        token.ThrowIfCancellationRequested();
        var state = Volatile.Read(ref _sessionState);
        if (operation != Operation.SignOut && Volatile.Read(ref _signingOut) != 0)
            throw new OperationCanceledException("Plugin signing out");
        if (IsDisabled) throw new OperationCanceledException("Plugin disabled");
        var request = new Request(MusicProtocol.Version, Guid.NewGuid(), state.Generation,
            MusicProtocol.MaxTimeoutMs, operation, value, limit, cursor, quality, refresh);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, state.Cts.Token);
        timeout.Token.ThrowIfCancellationRequested();
        timeout.CancelAfter(request.TimeoutMs);
        var bytes = await _channel.ExchangeAsync(MusicProtocol.Encode(request), timeout.Token)
            .WaitAsync(timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        if (request.Generation != Generation) throw new OperationCanceledException("Plugin session changed");
        return MusicProtocol.ReadReply(bytes, request);
    }

    public async Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken cancellationToken)
    {
        if (!_granted.HasFlag(Capability.Search) || limit <= 0 || string.IsNullOrWhiteSpace(keyword) ||
            keyword.Length > 1024) return [];
        limit = Math.Min(limit, MusicProtocol.MaxSongs);
        var reply = await SendAsync(Operation.Search, keyword, limit, cancellationToken).ConfigureAwait(false);
        // Use only the status code. Never surface a plugin's payload as diagnostic text.
        return reply.Status switch
        {
            Status.Ok => ReadSongs(reply, limit),
            Status.Missing => [],
            Status.SignIn => throw new MusicSourceBusinessException("Plugin sign-in required", MusicSourceFailureKind.PluginSignIn),
            Status.Verification => throw new MusicSourceBusinessException("Plugin verification required", MusicSourceFailureKind.PluginVerification),
            Status.Region => throw new MusicSourceBusinessException("Plugin region restriction", MusicSourceFailureKind.PluginRegion),
            // Offline companions also return Unavailable. Offer retry without diagnosing a broken API.
            Status.Unavailable => throw new MusicSourceBusinessException("Plugin search unavailable", MusicSourceFailureKind.Unknown),
            _ => throw new MusicSourceBusinessException("Plugin search unavailable", MusicSourceFailureKind.ApiBroken)
        };
    }

    private List<OnlineTrack> ReadSongs(Reply reply, int limit)
    {
        if (reply.Songs == null || reply.Songs.Length > limit) throw new InvalidDataException("Invalid plugin page");
        var tracks = new List<OnlineTrack>();
        foreach (var song in reply.Songs)
        {
            if (song == null || !ValidId(song.Id) || string.IsNullOrWhiteSpace(song.Title) ||
                song.Title.Length > 512 || song.Artist is not { Length: <= 512 } ||
                song.Album is not { Length: <= 512 } || song.DurationMs is < 0 or > 86400000 ||
                song.Title.Any(char.IsControl) || song.Artist.Any(char.IsControl) || song.Album.Any(char.IsControl))
                throw new InvalidDataException("Invalid plugin track");
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(song.Version))
            {
                var version = song.Version.Trim();
                if (version.Length > 128 || version.Any(char.IsControl))
                    throw new InvalidDataException("Invalid plugin track version");
                metadata["version"] = version;
            }
            if (SanitizeCodec(song.Codec) is { } songCodec)
                metadata["codec"] = songCodec;
            if (SanitizeBitrate(song.BitrateKbps) is { } songBitrate)
                metadata["bitrate"] = songBitrate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tracks.Add(new OnlineTrack
            {
                Id = Descriptor.Id + ":" + song.Id, Source = Descriptor.DisplayName, Title = song.Title,
                Artist = song.Artist, Album = song.Album, DurationMs = song.DurationMs,
                ProviderMetadata = metadata
            });
        }
        return tracks;
    }

    internal static bool HasUnsafeUriChars(string value)
    {
        foreach (var c in value)
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')
                return true;
        return false;
    }

    internal bool Allows(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        PluginMediaHostPolicy.Matches(uri.IdnHost, _binding.MediaHost);

    public async Task<MediaResolutionResult> ResolveAsync(ProviderTrackRef track,
        IReadOnlyDictionary<string, string>? providerMetadata, CancellationToken cancellationToken)
    {
        if (!_granted.HasFlag(Capability.Resolve))
            return MediaResolutionResult.Failed(Descriptor.Id, PlaybackFailureKind.PluginPermissionRequired);
        if (track.ProviderId != Descriptor.Id || !ValidId(track.TrackId))
            return MediaResolutionResult.Failed(Descriptor.Id, PlaybackFailureKind.TransportRejected);
        var quality = _binding.PreferredQuality is "standard" or "high" or "lossless"
            ? _binding.PreferredQuality : null;
        var reply = await SendAsync(Operation.Resolve, track.TrackId, 0, cancellationToken, quality: quality).ConfigureAwait(false);
        if (reply.Status == Status.SignIn)
            await ExpireSessionAsync(reply.Generation, cancellationToken).ConfigureAwait(false);
        if (reply.Status != Status.Ok)
            return MediaResolutionResult.Failed(Descriptor.Id, reply.Status switch
            {
                Status.Preview => PlaybackFailureKind.PreviewOnly,
                Status.Region => PlaybackFailureKind.RegionRestricted,
                Status.Subscription => PlaybackFailureKind.SubscriptionRequired,
                Status.SignIn => PlaybackFailureKind.AuthRequired,
                Status.Verification => PlaybackFailureKind.RiskVerificationRequired,
                Status.Purchase => PlaybackFailureKind.PurchaseRequired,
                Status.Missing => PlaybackFailureKind.NotFound,
                _ => PlaybackFailureKind.SourceUnavailable
            });
        if (reply.IsPreview == true)
            return MediaResolutionResult.Failed(Descriptor.Id, PlaybackFailureKind.PreviewOnly);
        var now = _clock.GetUtcNow();
        if (reply.MediaUrl is not { Length: > 0 and <= 2048 } rawUrl || HasUnsafeUriChars(rawUrl) ||
            !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || !Allows(uri) ||
            reply.ExpiresAt is not { } expiry || expiry <= now)
            return MediaResolutionResult.Failed(Descriptor.Id, PlaybackFailureKind.TransportRejected);
        var maxExpiry = now + MaxGrantLifetime;
        // The reserved offline marker is never converted to media, probed, cached or sent to an engine.
        if (IsOfflineCheck)
        {
            const string prefix = "https://offline.invalid/grant/";
            return MediaResolutionResult.Failed(Descriptor.Id,
                expiry <= maxExpiry && rawUrl.Length == prefix.Length + 32 &&
                rawUrl.StartsWith(prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(rawUrl[prefix.Length..], "N", out _)
                    ? PlaybackFailureKind.OfflineAuthorized : PlaybackFailureKind.TransportRejected);
        }
        if (expiry > maxExpiry) expiry = maxExpiry;
        var canonical = new Uri(uri.AbsoluteUri);
        var codec = SanitizeCodec(reply.Codec);
        var bitrate = SanitizeBitrate(reply.BitrateKbps);
        return MediaResolutionResult.Playable(new ResolvedMedia(
            track, canonical, expiry, Codec: codec, BitrateKbps: bitrate)
        {
            Grant = new PluginGrant(this, reply.Generation, _clock, expiry, track.ToSourceId(), canonical.OriginalString)
        });
    }

    internal static string? SanitizeCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
            return null;
        var clean = codec.Trim().ToUpperInvariant();
        if (clean.Length is < 1 or > 32)
            return null;
        return clean.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '.') ? clean : null;
    }

    internal static int? SanitizeBitrate(int? bitrateKbps)
        => bitrateKbps is > 0 and <= 10_000 ? bitrateKbps : null;
}
