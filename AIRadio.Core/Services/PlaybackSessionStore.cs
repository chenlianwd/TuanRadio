using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

internal sealed record PlaybackSessionSnapshot(
    int Version, PlaybackSessionTrack? Current, long PositionMs, PlaybackSessionTrack[] Queue, int QueueIndex,
    string QueueName, string RepeatMode, bool IsShuffled, int[] PlayedQueueIndices, int PriorityQueueCount)
{
    public const int CurrentVersion = 1;
}

internal sealed record PlaybackSessionTrack(
    string SourceId, string Title, string Artist, string Album, long DurationMs, Dictionary<string, string> Metadata)
{
    private const long MaxTimeMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
    internal const string PodcastFeedIdKey = "session_feed_id";
    private static readonly string[] ResolverKeys =
        ["album_id", "album_audio_id", "hash_std", "hash_128", "suffix", "transcodedSuffix", "transcodedBitRate"];

    public static PlaybackSessionTrack? Capture(Track? track)
    {
        if (track is null || !IsSourceId(track.SourceId))
            return null;

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var current = track.ProviderMetadata;
        lock (current)
        {
            foreach (var key in ResolverKeys)
                CopySafeValue(current, metadata, key);
            if (track.IsPodcastEpisode)
            {
                if (current.TryGetValue("feed_url", out var feedUrl) && GetPodcastFeedId(feedUrl) is { } feedId)
                    metadata[PodcastFeedIdKey] = feedId;
                else
                    CopySafeValue(current, metadata, PodcastFeedIdKey);
            }
        }

        return new PlaybackSessionTrack(track.SourceId!, track.Title, track.Artist, track.Album,
            (long)Math.Max(0, track.Duration.TotalMilliseconds), metadata);
    }

    public Track? CreateTrack()
    {
        if (!IsSourceId(SourceId))
            return null;

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Metadata is not null)
        {
            foreach (var key in ResolverKeys)
                CopySafeValue(Metadata, metadata, key);
            if (SourceId.StartsWith(PodcastFeed.SourcePrefix, StringComparison.OrdinalIgnoreCase))
                CopySafeValue(Metadata, metadata, PodcastFeedIdKey);
        }
        if (SourceId.StartsWith(PodcastFeed.SourcePrefix, StringComparison.OrdinalIgnoreCase))
            metadata["episode_key"] = SourceId[PodcastFeed.SourcePrefix.Length..];
        if (SourceId.StartsWith(RadioStation.SourcePrefix + RadioStation.CustomUuidPrefix, StringComparison.OrdinalIgnoreCase))
            metadata["custom_station"] = "true";

        return new Track
        {
            Id = SourceId,
            SourceId = SourceId,
            Title = Title ?? string.Empty,
            Artist = Artist ?? string.Empty,
            Album = Album ?? string.Empty,
            Duration = TimeSpan.FromMilliseconds(Math.Clamp(DurationMs, 0, MaxTimeMs)),
            ProviderMetadata = metadata
        };
    }

    internal static string? GetPodcastFeedId(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)))
            : null;

    private static bool IsSourceId(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return false;
        var separator = sourceId.IndexOf(':');
        return separator > 0 && separator < sourceId.Length - 1 && !sourceId.Contains("://", StringComparison.Ordinal);
    }

    private static void CopySafeValue(Dictionary<string, string> source, Dictionary<string, string> target, string key)
    {
        // 这些音源参数是编码、哈希或数字标识。播放地址及鉴权头由音源在下次播放时重新生成。
        if (!source.TryGetValue(key, out var value) || value is not { Length: > 0 and <= 128 })
            return;
        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
                return;
        }
        target[key] = value;
    }
}

[JsonSerializable(typeof(PlaybackSessionSnapshot))]
internal sealed partial class PlaybackSessionJsonContext : JsonSerializerContext;

internal sealed class PlaybackSessionStore(string path)
{
    public async Task<PlaybackSessionSnapshot?> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            var session = await JsonSerializer.DeserializeAsync(stream,
                PlaybackSessionJsonContext.Default.PlaybackSessionSnapshot, cancellationToken).ConfigureAwait(false);
            return session is { Version: PlaybackSessionSnapshot.CurrentVersion, Queue: not null } ? session : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The Android host is the only writer and drains change notifications serially.
    public async Task SaveAsync(PlaybackSessionSnapshot session, CancellationToken cancellationToken = default)
    {
        var temporary = path + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, session,
                    PlaybackSessionJsonContext.Default.PlaybackSessionSnapshot, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
