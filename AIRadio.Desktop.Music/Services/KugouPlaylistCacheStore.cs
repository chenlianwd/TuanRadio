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
/// 缓存里的一档内容。读出来的那一刻离它存下过了多久放在 <see cref="Age"/>；
/// 旧版本的缓存文件里没有存下的时间，这时为 null，调用方当作不知道多旧来处理。
/// </summary>
public readonly record struct KugouCacheEntry<T>(IReadOnlyList<T> Items, DateTimeOffset? UpdatedAtUtc, TimeSpan? Age);

/// <summary>
/// 酷狗云端歌单与曲目列表的本地 JSON 持久化缓存（绑定 userid、不保存凭据或播放直链、原子写盘、损坏自愈）。
/// 歌单清单与每个歌单的曲目各自记着最后一次存下的时间，调用方据此判断还新不新鲜。
/// </summary>
public sealed class KugouPlaylistCacheStore : IDisposable
{
    internal sealed class KugouPlaylistCacheSnapshot
    {
        public int Version { get; set; } = 2;
        public string UserId { get; set; } = string.Empty;
        public DateTimeOffset UpdatedAtUtc { get; set; }

        /// <summary>歌单清单最后一次存下的时间；这个字段出现之前写下的缓存文件里没有它。</summary>
        public DateTimeOffset? PlaylistsUpdatedUtc { get; set; }
        public List<KugouPlaylistInfo> Playlists { get; set; } = new();

        /// <summary>每个歌单的曲目最后一次存下的时间。</summary>
        public Dictionary<string, DateTimeOffset> PlaylistTracksUpdatedUtc { get; set; } = new(StringComparer.Ordinal);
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
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private KugouPlaylistCacheSnapshot? _cached;
    private int _disposed;

    public KugouPlaylistCacheStore(IAppPaths paths, Func<DateTimeOffset>? clock = null)
        : this((paths ?? throw new ArgumentNullException(nameof(paths))).GetAppDataPath("kugou-playlists-cache.json"), clock)
    {
    }

    public KugouPlaylistCacheStore(string filePath, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <summary>读这个账号的歌单清单；没缓存、或者账号对不上时回 null。</summary>
    public async Task<KugouCacheEntry<KugouPlaylistInfo>?> LoadPlaylistsAsync(
        string? userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || Volatile.Read(ref _disposed) != 0)
            return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            // 空清单等于没缓存：调用方不该拿空列表当「加载好了」
            if (!string.Equals(snapshot.UserId, userId, StringComparison.Ordinal) ||
                snapshot.Playlists.Count == 0)
            {
                return null;
            }

            var playlists = snapshot.Playlists
                .Select(pl => new KugouPlaylistInfo
                {
                    Id = pl.Id,
                    Name = pl.Name,
                    TrackCount = pl.TrackCount
                })
                .ToList();
            return new KugouCacheEntry<KugouPlaylistInfo>(playlists, snapshot.PlaylistsUpdatedUtc, AgeOf(snapshot.PlaylistsUpdatedUtc));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>读这个账号某个歌单的曲目；没缓存、或者账号对不上时回 null。</summary>
    public async Task<KugouCacheEntry<OnlineTrack>?> LoadPlaylistTracksAsync(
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

            // 没记下时间的（这个字段出现之前存的）就是 null，不能把 DateTimeOffset 的默认值当成一个时间
            DateTimeOffset? updatedAtUtc = snapshot.PlaylistTracksUpdatedUtc.TryGetValue(playlistId, out var savedAt)
                ? savedAt
                : null;
            return new KugouCacheEntry<OnlineTrack>(cachedTracks.Select(ToOnlineTrack).ToList(), updatedAtUtc, AgeOf(updatedAtUtc));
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
                snapshot.PlaylistTracksUpdatedUtc.Clear();
            }
            else
            {
                var nextCounts = playlists.ToDictionary(pl => pl.Id, pl => pl.TrackCount, StringComparer.Ordinal);
                var staleIds = snapshot.PlaylistTracks.Keys
                    .Where(id => !nextCounts.TryGetValue(id, out var nextCount) ||
                                 (previousCounts.TryGetValue(id, out var prevCount) && prevCount != nextCount))
                    .ToList();
                foreach (var staleId in staleIds)
                {
                    snapshot.PlaylistTracks.Remove(staleId);
                    snapshot.PlaylistTracksUpdatedUtc.Remove(staleId);
                }
            }

            snapshot.UserId = userId;
            snapshot.UpdatedAtUtc = _clock();
            snapshot.PlaylistsUpdatedUtc = snapshot.UpdatedAtUtc;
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
                snapshot.PlaylistTracksUpdatedUtc.Clear();
                snapshot.UserId = userId;
            }

            var now = _clock();
            snapshot.UpdatedAtUtc = now;
            snapshot.PlaylistTracksUpdatedUtc[playlistId] = now;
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

    private TimeSpan? AgeOf(DateTimeOffset? updatedAtUtc)
        => updatedAtUtc is { } at ? _clock() - at : null;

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
                parsed.PlaylistTracksUpdatedUtc ??= new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
                if (parsed.Version < 2)
                {
                    // 旧曲目按文件哈希合并过不同专辑的条目。优先重取，离线时仍能读旧数据。
                    parsed.PlaylistTracksUpdatedUtc.Clear();
                    parsed.Version = 2;
                }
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
