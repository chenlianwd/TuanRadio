using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 酷狗云端歌单与曲目列表的本地 JSON 持久化缓存（绑定 userid、不保存凭据或播放直链、原子写盘、损坏自愈）。
/// </summary>
public sealed class KugouPlaylistCacheStore : IDisposable
{
    internal sealed class KugouPlaylistCacheSnapshot
    {
        public int Version { get; set; } = 1;
        public string UserId { get; set; } = string.Empty;
        public DateTimeOffset UpdatedAtUtc { get; set; }
        public List<KugouPlaylistInfo> Playlists { get; set; } = new();
        public Dictionary<string, List<CachedKugouTrack>> PlaylistTracks { get; set; } = new(StringComparer.Ordinal);
    }

    internal sealed class CachedKugouTrack
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string Album { get; set; } = string.Empty;
        public long DurationMs { get; set; }
        public string Source { get; set; } = string.Empty;
        public Dictionary<string, string>? ProviderMetadata { get; set; }
    }

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private KugouPlaylistCacheSnapshot? _cached;
    private int _disposed;

    public KugouPlaylistCacheStore(IAppPaths paths)
        : this((paths ?? throw new ArgumentNullException(nameof(paths))).GetAppDataPath("kugou-playlists-cache.json"))
    {
    }

    public KugouPlaylistCacheStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    public async Task<IReadOnlyList<KugouPlaylistInfo>?> LoadPlaylistsAsync(
        string? userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || Volatile.Read(ref _disposed) != 0)
            return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            if (!string.Equals(snapshot.UserId, userId, StringComparison.Ordinal) ||
                snapshot.Playlists.Count == 0)
            {
                return null;
            }

            return snapshot.Playlists
                .Select(pl => new KugouPlaylistInfo
                {
                    Id = pl.Id,
                    Name = pl.Name,
                    TrackCount = pl.TrackCount
                })
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OnlineTrack>?> LoadPlaylistTracksAsync(
        string? userId,
        string playlistId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(playlistId) ||
            Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            if (!string.Equals(snapshot.UserId, userId, StringComparison.Ordinal) ||
                !snapshot.PlaylistTracks.TryGetValue(playlistId, out var cachedTracks))
            {
                return null;
            }

            return cachedTracks.Select(ToOnlineTrack).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SavePlaylistsAsync(
        string? userId,
        IReadOnlyList<KugouPlaylistInfo> playlists,
        bool clearTrackCache = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(playlists);
        if (string.IsNullOrWhiteSpace(userId) || Volatile.Read(ref _disposed) != 0)
            return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            var previousCounts = string.Equals(snapshot.UserId, userId, StringComparison.Ordinal)
                ? snapshot.Playlists.ToDictionary(pl => pl.Id, pl => pl.TrackCount, StringComparer.Ordinal)
                : new Dictionary<string, int>(StringComparer.Ordinal);

            if (!string.Equals(snapshot.UserId, userId, StringComparison.Ordinal) || clearTrackCache)
            {
                snapshot.PlaylistTracks.Clear();
            }
            else
            {
                var nextCounts = playlists.ToDictionary(pl => pl.Id, pl => pl.TrackCount, StringComparer.Ordinal);
                var staleIds = snapshot.PlaylistTracks.Keys
                    .Where(id => !nextCounts.TryGetValue(id, out var nextCount) ||
                                 (previousCounts.TryGetValue(id, out var prevCount) && prevCount != nextCount))
                    .ToList();
                foreach (var staleId in staleIds)
                    snapshot.PlaylistTracks.Remove(staleId);
            }

            snapshot.UserId = userId;
            snapshot.UpdatedAtUtc = DateTimeOffset.UtcNow;
            snapshot.Playlists = playlists
                .Select(pl => new KugouPlaylistInfo
                {
                    Id = pl.Id,
                    Name = pl.Name,
                    TrackCount = pl.TrackCount
                })
                .ToList();

            await SaveCoreAsync(snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SavePlaylistTracksAsync(
        string? userId,
        string playlistId,
        IReadOnlyList<OnlineTrack> tracks,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(playlistId) ||
            Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            if (!string.Equals(snapshot.UserId, userId, StringComparison.Ordinal))
            {
                snapshot.Playlists.Clear();
                snapshot.PlaylistTracks.Clear();
                snapshot.UserId = userId;
            }

            snapshot.UpdatedAtUtc = DateTimeOffset.UtcNow;
            snapshot.PlaylistTracks[playlistId] = tracks.Select(FromOnlineTrack).ToList();
            await SaveCoreAsync(snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cached = new KugouPlaylistCacheSnapshot();
            if (File.Exists(_filePath))
            {
                try
                {
                    File.Delete(_filePath);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Failed to delete Kugou playlist cache file");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<KugouPlaylistCacheSnapshot> EnsureLoadedCoreAsync(CancellationToken ct)
    {
        if (_cached is not null)
            return _cached;

        if (!File.Exists(_filePath))
        {
            _cached = new KugouPlaylistCacheSnapshot();
            return _cached;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_filePath, ct).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize(json, MusicIndentedCamelJsonContext.Default.KugouPlaylistCacheSnapshot);
            if (parsed is not null)
            {
                parsed.Playlists ??= new List<KugouPlaylistInfo>();
                parsed.PlaylistTracks ??= new Dictionary<string, List<CachedKugouTrack>>(StringComparer.Ordinal);
                _cached = parsed;
                return _cached;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Kugou playlist cache file could not be read; starting with empty cache");
        }

        _cached = new KugouPlaylistCacheSnapshot();
        return _cached;
    }

    private async Task SaveCoreAsync(KugouPlaylistCacheSnapshot snapshot, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(snapshot, MusicIndentedCamelJsonContext.Default.KugouPlaylistCacheSnapshot);
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
            AtomicFile.Move(tempPath, _filePath);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }

            throw;
        }
    }

    private static CachedKugouTrack FromOnlineTrack(OnlineTrack track)
        => new()
        {
            Id = track.Id,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            DurationMs = track.DurationMs,
            Source = track.Source,
            ProviderMetadata = track.ProviderMetadata.Count == 0
                ? null
                : new Dictionary<string, string>(track.ProviderMetadata, StringComparer.OrdinalIgnoreCase)
        };

    private static OnlineTrack ToOnlineTrack(CachedKugouTrack track)
        => new()
        {
            Id = track.Id,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            DurationMs = track.DurationMs,
            Source = string.IsNullOrWhiteSpace(track.Source) ? "酷狗" : track.Source,
            ProviderMetadata = track.ProviderMetadata is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(track.ProviderMetadata, StringComparer.OrdinalIgnoreCase)
        };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gate.Dispose();
    }
}
