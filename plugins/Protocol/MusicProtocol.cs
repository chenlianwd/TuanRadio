using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace TuanRadio.Plugins;

// v1 pilot. Only the host supplies provider identity, deadlines and generation.
public enum Operation { Hello = 1, Search, Resolve, Account, BeginLogin, PollLogin, CancelLogin, SignOut, Playlists, Tracks, Lyrics, Artwork }
[Flags]
public enum Capability { None = 0, Search = 1, Resolve = 2, Account = 4, Playlists = 8, Lyrics = 16, Artwork = 32 }
public enum Status { Unknown, Ok, Missing, SignIn, Subscription, Purchase, Region, Preview, Verification, Unavailable }

public sealed record Request(int Version, Guid RequestId, long Generation, int TimeoutMs,
    Operation Operation, string Value = "", int Limit = 0, string? Cursor = null, string? Quality = null,
    bool? Refresh = null);

public sealed record Song(string Id, string Title, string Artist, string Album, long DurationMs,
    string? Version = null, string? Codec = null, int? BitrateKbps = null);
public sealed record Playlist(string Id, string Title);
public enum LoginState { SignedOut, Waiting, Confirming, SignedIn, Expired }
public sealed record AccountInfo(LoginState State, string? DisplayName = null, string? Challenge = null,
    string? QrUrl = null, string? Session = null);

public sealed record Reply(int Version, Guid RequestId, long Generation, Operation Operation, Status Status,
    string? Provider = null, Capability Capabilities = Capability.None, Song[]? Songs = null,
    string? MediaUrl = null, DateTimeOffset? ExpiresAt = null, AccountInfo? Account = null,
    Playlist[]? Lists = null, string? NextCursor = null,
    string? Codec = null, int? BitrateKbps = null, bool? IsPreview = null,
    string? Lyrics = null, string? TranslatedLyrics = null, bool? IsInstrumental = null,
    string? CoverUrl = null, string? Attribution = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Reply))]
internal partial class ProtocolJson : JsonSerializerContext;

public static class MusicProtocol
{
    public const int Version = 1;
    public const int MaxBytes = 128 * 1024;
    public const int MaxSongs = 50;
    public const int MaxTimeoutMs = 5000;

    private static byte[] Check(byte[] data) => data.Length is > 0 and <= MaxBytes
        ? data : throw new InvalidDataException("Invalid music message size");

    public static byte[] Encode(Request value) => Check(JsonSerializer.SerializeToUtf8Bytes(value, ProtocolJson.Default.Request));
    public static byte[] Encode(Reply value) => Check(JsonSerializer.SerializeToUtf8Bytes(value, ProtocolJson.Default.Reply));

    public static bool IsValidQuality(string? quality) =>
        quality is null or "auto" or "standard" or "high" or "lossless";

    public static Request ReadRequest(byte[] data)
    {
        var request = JsonSerializer.Deserialize(Check(data), ProtocolJson.Default.Request);
        if (request is not { Version: Version, TimeoutMs: > 0 and <= MaxTimeoutMs, Generation: > 0,
                Value.Length: <= 1024 } || request.RequestId == Guid.Empty || !Enum.IsDefined(request.Operation) ||
            request.Cursor is { Length: > 256 } || !IsValidQuality(request.Quality) ||
            (request.Operation is Operation.Search or Operation.Playlists or Operation.Tracks &&
                request.Limit is < 1 or > MaxSongs))
            throw new InvalidDataException("Invalid music request");
        return request;
    }

    public static Reply ReadReply(byte[] data, Request request)
    {
        var reply = JsonSerializer.Deserialize(Check(data), ProtocolJson.Default.Reply);
        if (reply == null || reply.Version != Version || reply.RequestId != request.RequestId ||
            reply.Generation != request.Generation || reply.Operation != request.Operation ||
            !Enum.IsDefined(reply.Status) || reply.Status == Status.Unknown)
            throw new InvalidDataException("Invalid music reply");
        return reply;
    }
}

// The caller supplies a transport already bound to a verified peer, never a path from a response.
public interface IMusicChannel
{
    Task<byte[]> ExchangeAsync(byte[] request, CancellationToken cancellationToken);
}
