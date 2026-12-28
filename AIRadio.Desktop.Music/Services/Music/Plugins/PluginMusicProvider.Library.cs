using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services.Music;

internal sealed record PluginPage<T>(IReadOnlyList<T> Items, string? NextCursor, long Generation);
internal sealed record PluginLyrics(bool IsInstrumental, string? Lyrics, string? TranslatedLyrics, string? Attribution);

internal sealed class PluginLibraryException(Status status) : Exception("Plugin library request rejected")
{
    internal Status Reason { get; } = status;
}

internal sealed partial class PluginMusicProvider
{
    private string? _accountSession;
    private readonly SemaphoreSlim _accountGate = new(1, 1);
    private int _disabled;
    private int _revoked;
    private int _signingOut;
    private bool IsDisabled => Volatile.Read(ref _disabled) != 0 || Volatile.Read(ref _revoked) != 0;
    internal bool IsSuspended => IsDisabled || Volatile.Read(ref _signingOut) != 0;

    // Broker preferences may re-enable a source, but cannot restore a revoked platform binding.
    internal void Revoke()
    {
        if (Interlocked.Exchange(ref _revoked, 1) == 0)
            InvalidateSession();
    }

    internal void SetEnabled(bool enabled)
    {
        if (Interlocked.Exchange(ref _disabled, enabled ? 0 : 1) == 0 && !enabled)
            InvalidateSession();
    }

    internal async Task<AccountInfo> AccountAsync(Operation operation, CancellationToken token,
        string? challenge = null)
    {
        if (!Granted.HasFlag(Capability.Account) ||
            operation is not (Operation.Account or Operation.BeginLogin or Operation.PollLogin or
                Operation.CancelLogin or Operation.SignOut) ||
            (operation is Operation.PollLogin or Operation.CancelLogin && !ValidId(challenge)))
            throw new InvalidOperationException("Unsupported account operation");
        var generation = Generation;
        await _accountGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsDisabled)
                throw new OperationCanceledException("Plugin disabled");
            if (operation != Operation.SignOut && generation != Generation)
                throw new OperationCanceledException();
            if (operation == Operation.SignOut)
            {
                Volatile.Write(ref _signingOut, 1);
                _accountSession = null;
                InvalidateSession();
            }
            var reply = await SendAsync(operation, challenge ?? "", 0, token).ConfigureAwait(false);
            var account = reply.Account;
            if (reply.Status != Status.Ok || account == null || !Enum.IsDefined(account.State) ||
                account.DisplayName is { Length: > 128 } || account.DisplayName?.Any(char.IsControl) == true ||
                (account.State == LoginState.SignedIn && !ValidId(account.Session)) ||
                (operation == Operation.SignOut && account.State != LoginState.SignedOut) ||
                (operation == Operation.CancelLogin && account.State == LoginState.SignedIn))
                throw new InvalidDataException("Invalid account response");

            if (account.State is LoginState.Waiting or LoginState.Confirming)
            {
                if (!ValidId(account.Challenge) ||
                    (operation == Operation.PollLogin && account.Challenge != challenge) ||
                    (operation == Operation.BeginLogin && account.QrUrl == null))
                    throw new InvalidDataException("Invalid challenge");
            }
            if (account.QrUrl is { } url)
            {
                if (account.State is not (LoginState.Waiting or LoginState.Confirming) ||
                    System.Text.Encoding.UTF8.GetByteCount(url) > 271 || HasUnsafeUriChars(url) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                    !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    !uri.IdnHost.Equals(_binding.LoginHost, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid login origin");
                var canonicalQr = uri.AbsoluteUri;
                if (System.Text.Encoding.UTF8.GetByteCount(canonicalQr) > 271)
                    throw new InvalidDataException("Invalid login origin");
                account = account with { QrUrl = canonicalQr };
            }

            if (account.State is LoginState.SignedIn or LoginState.SignedOut)
            {
                var session = account.State == LoginState.SignedIn ? account.Session : null;
                if (_accountSession != session)
                {
                    _accountSession = session;
                    InvalidateSession();
                }
            }
            return account;
        }
        finally
        {
            Volatile.Write(ref _signingOut, 0);
            _accountGate.Release();
        }
    }

    private async Task ExpireSessionAsync(long generation, CancellationToken token)
    {
        // A late rejection must not invalidate a more recent login.
        await _accountGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Generation != generation) throw new OperationCanceledException();
            _accountSession = null;
            InvalidateSession();
        }
        finally { _accountGate.Release(); }
    }

    private async Task<Reply> ReadPageAsync(Operation op, string id, string? cursor, long generation,
        CancellationToken token, bool forceRefresh = false)
    {
        if (!Granted.HasFlag(Capability.Playlists) || (cursor != null && !ValidId(cursor)) ||
            (op == Operation.Tracks && !ValidId(id))) throw new InvalidOperationException("Unsupported playlist request");
        if (Generation != generation) throw new OperationCanceledException();
        var reply = await SendAsync(op, id, MusicProtocol.MaxSongs, token, cursor,
            refresh: forceRefresh ? true : null).ConfigureAwait(false);
        if (Generation != generation || reply.Generation != generation) throw new OperationCanceledException();
        if (reply.Status == Status.SignIn)
            await ExpireSessionAsync(generation, token).ConfigureAwait(false);
        if (reply.Status is Status.SignIn or Status.Verification or Status.Region or Status.Missing or Status.Unavailable)
            throw new PluginLibraryException(reply.Status);
        if (reply.Status != Status.Ok || (reply.NextCursor is { } next && (!ValidId(next) || next == cursor)))
            throw new InvalidDataException("Invalid page");
        return reply;
    }

    internal async Task<PluginPage<Playlist>> PlaylistsAsync(string? cursor, long generation, CancellationToken token,
        bool forceRefresh = false)
    {
        var reply = await ReadPageAsync(Operation.Playlists, "", cursor, generation, token, forceRefresh).ConfigureAwait(false);
        if (reply.Lists is not { Length: <= MusicProtocol.MaxSongs } lists ||
            lists.Any(p => p == null || !ValidId(p.Id) || string.IsNullOrWhiteSpace(p.Title) ||
                p.Title.Length > 512 || p.Title.Any(char.IsControl)))
            throw new InvalidDataException("Invalid playlist");
        return new(lists, reply.NextCursor, generation);
    }

    internal async Task<PluginPage<OnlineTrack>> TracksAsync(string playlist, string? cursor, long generation,
        CancellationToken token, bool forceRefresh = false)
    {
        var reply = await ReadPageAsync(Operation.Tracks, playlist, cursor, generation, token, forceRefresh).ConfigureAwait(false);
        return new(ReadSongs(reply, MusicProtocol.MaxSongs), reply.NextCursor, generation);
    }

    private const int MaxLyricsChars = 64 * 1024;

    internal async Task<PluginLyrics?> LyricsAsync(string trackId, CancellationToken token)
    {
        if (!Granted.HasFlag(Capability.Lyrics) || IsSuspended || !ValidId(trackId))
            return null;
        try
        {
            var reply = await SendAsync(Operation.Lyrics, trackId, 0, token).ConfigureAwait(false);
            if (reply.Status != Status.Ok)
                return null;
            var attribution = SanitizeAttribution(reply.Attribution);
            if (reply.IsInstrumental == true)
                return new PluginLyrics(true, null, null, attribution);
            if (!ValidLyricsText(reply.Lyrics))
                return null;
            var translated = ValidLyricsText(reply.TranslatedLyrics) ? reply.TranslatedLyrics : null;
            return new PluginLyrics(false, reply.Lyrics, translated, attribution);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal async Task<Uri?> ArtworkAsync(string trackId, CancellationToken token)
    {
        if (!Granted.HasFlag(Capability.Artwork) || IsSuspended || IsOfflineCheck || !ValidId(trackId))
            return null;
        try
        {
            var reply = await SendAsync(Operation.Artwork, trackId, 0, token).ConfigureAwait(false);
            if (reply.Status != Status.Ok ||
                reply.CoverUrl is not { Length: > 0 and <= 2048 } rawUrl ||
                HasUnsafeUriChars(rawUrl) ||
                !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                !Allows(uri))
            {
                return null;
            }
            return new Uri(uri.AbsoluteUri);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool ValidLyricsText(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           value.Length <= MaxLyricsChars &&
           value.IndexOf('\0') < 0;

    private static string? SanitizeAttribution(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var clean = value.Trim();
        return clean.Length <= 256 && !clean.Any(char.IsControl) ? clean : null;
    }
}
