using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;
using Serilog;

namespace AIRadio.Desktop.Services;

// 播放记录独立于推荐画像。仅保存可重新解析的身份，桌面导入文件用歌单 GUID 回查。
internal sealed class RecentMusicHistory(IAppPaths paths)
{
    internal const int Limit = 100;
    private const string Imported = "imported:";
    private readonly string _path = paths.GetAppDataPath("recent-music.json");
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private List<PlaybackSessionTrack>? _items;

    internal Task DrainAsync()
    {
        lock (_gate) return _tail;
    }

    // 每次操作排在前一次之后，避免后台写入覆盖稍后的清空。音频线程不等磁盘。
    private Task<T> Schedule<T>(Func<Task<T>> work)
    {
        lock (_gate)
        {
            var previous = _tail;
            var task = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                return await work().ConfigureAwait(false);
            });
            _tail = task.ContinueWith(t =>
            {
                if (t.IsFaulted) Log.Warning("Recent music operation failed: {Kind}", t.Exception!.GetBaseException().GetType().Name);
            }, TaskScheduler.Default);
            return task;
        }
    }

    private static bool Valid(string? id)
    {
        if (id is not { Length: > 2 and <= 512 } || ProviderTrackRef.FromSourceId(id) is not { } source)
            return false;
        if (source.ProviderId == "imported") return Guid.TryParseExact(source.TrackId, "D", out _);
        if (!source.ProviderId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
        return (source.ProviderId is "local" or "opensubsonic" or "jamendo" or "audius" || MusicSourceBroker.IsPluginTrack(id))
            && source.TrackId.Length > 0 && source.TrackId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    }

    internal void Record(Track track)
    {
        if (track.IsLiveStream || track.IsPodcastEpisode || track.IsPreviewStream) return;
        var entry = PlaybackSessionTrack.Capture(track);
        if (entry is null && string.IsNullOrEmpty(track.SourceId) && Guid.TryParseExact(track.Id, "D", out _)
            && Path.IsPathFullyQualified(track.FilePath))
            entry = new(Imported + track.Id, track.Title, track.Artist, track.Album, 0, new());
        if (entry is null || !Valid(entry.SourceId)) return;
        // 仅保留不含查询串的公开署名页与许可页，不复制临时音频地址或任意元数据。
        lock (track.ProviderMetadata)
        {
            foreach (var (key, url) in new[] { (TrackAttribution.UrlKey, track.AttributionUrl), (TrackAttribution.LicenseUrlKey, track.LicenseUrl) })
                if (url != null && !url.Contains('?') && !url.Contains('#')) entry.Metadata[key] = url;
        }
        _ = Schedule(async () =>
        {
            var items = await LoadAsync().ConfigureAwait(false);
            items.RemoveAll(t => t.SourceId == entry.SourceId);
            items.Insert(0, entry);
            if (items.Count > Limit) items.RemoveRange(Limit, items.Count - Limit);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            try
            {
                await using (var file = File.Create(temp))
                    await JsonSerializer.SerializeAsync(file, items, RecentMusicJson.Default.Entries).ConfigureAwait(false);
                File.Move(temp, _path, true);
            }
            finally { File.Delete(temp); }
            return true;
        });
    }

    private async Task<List<PlaybackSessionTrack>> LoadAsync()
    {
        if (_items != null) return _items;
        try
        {
            await using var file = File.OpenRead(_path);
            var entries = await JsonSerializer.DeserializeAsync(file, RecentMusicJson.Default.Entries).ConfigureAwait(false);
            return _items = (entries ?? []).Where(t => t != null && Valid(t.SourceId))
                .DistinctBy(t => t.SourceId).Take(Limit).ToList();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return _items = [];
        }
    }

    internal Task<Track[]> ReadAsync() => Schedule(async () =>
    {
        var items = await LoadAsync().ConfigureAwait(false);
        return items.Select(item =>
        {
            var track = item.CreateTrack()!;
            if (item.SourceId.StartsWith(Imported, StringComparison.Ordinal))
            {
                track.Id = item.SourceId[Imported.Length..];
                track.SourceId = null;
            }
            foreach (var key in new[] { TrackAttribution.UrlKey, TrackAttribution.LicenseUrlKey })
                if (item.Metadata?.TryGetValue(key, out var raw) == true && TrackAttribution.TryNormalizeHttpUrl(raw, out var url))
                    track.ProviderMetadata[key] = url;
            return track;
        }).ToArray();
    });

    internal Task ClearAsync() => Schedule(() =>
    {
        if (Directory.Exists(Path.GetDirectoryName(_path)))
        {
            File.Delete(_path + ".tmp");
            File.Delete(_path);
        }
        _items = [];
        return Task.FromResult(true);
    });
}

[JsonSerializable(typeof(List<PlaybackSessionTrack>), TypeInfoPropertyName = "Entries")]
internal sealed partial class RecentMusicJson : JsonSerializerContext;
