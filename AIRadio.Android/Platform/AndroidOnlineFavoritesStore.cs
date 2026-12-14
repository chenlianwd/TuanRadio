using System.Text.Json;
using System.Text.Json.Serialization;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Serilog;

namespace AIRadio.Android.Platform;

/// <summary>
/// 在线歌曲收藏的本地文件。只存音源编号、显示信息和解析播放地址要用的音源参数；
/// 播放地址在下次点播时重新解析，不落盘。
/// </summary>
internal static class AndroidOnlineFavoritesStore
{
    private const string FileName = "online-favorites.json";

    public static async Task<List<OnlineTrack>> LoadAsync(IAppPaths paths)
    {
        var path = paths.GetAppDataPath(FileName);
        try
        {
            if (!File.Exists(path))
                return [];

            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var records = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize(json, OnlineFavoritesJsonContext.Default.ListOnlineFavoriteRecord);
            return records?.Select(record => new OnlineTrack
                {
                    Id = record.Id,
                    Title = record.Title,
                    Artist = record.Artist,
                    Album = record.Album,
                    DurationMs = record.DurationMs,
                    Source = record.Source,
                    ProviderMetadata = record.Metadata ?? new(StringComparer.OrdinalIgnoreCase)
                })
                .Where(track => !string.IsNullOrWhiteSpace(track.Id))
                .ToList() ?? [];
        }
        catch (Exception ex)
        {
            Log.Warning("Load online favorites warning: {ErrorType}", ex.GetType().Name);
            return [];
        }
    }

    public static async Task SaveAsync(IAppPaths paths, IReadOnlyList<OnlineTrack> favorites)
    {
        var path = paths.GetAppDataPath(FileName);
        var records = favorites.Select(track => new OnlineFavoriteRecord(
            track.Id, track.Title, track.Artist, track.Album, track.DurationMs, track.Source, track.ProviderMetadata)).ToList();
        var json = JsonSerializer.Serialize(records, OnlineFavoritesJsonContext.Default.ListOnlineFavoriteRecord);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    internal sealed record OnlineFavoriteRecord(
        string Id,
        string Title,
        string Artist,
        string Album,
        long DurationMs,
        string Source,
        Dictionary<string, string>? Metadata);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<AndroidOnlineFavoritesStore.OnlineFavoriteRecord>))]
internal sealed partial class OnlineFavoritesJsonContext : JsonSerializerContext;
