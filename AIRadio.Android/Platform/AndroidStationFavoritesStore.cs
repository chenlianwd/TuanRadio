using System.Text.Json;
using System.Text.Json.Serialization;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Serilog;

namespace AIRadio.Android.Platform;

/// <summary>
/// 电台收藏的本地文件。只存电台编号、台名和取流地址等展示信息；地址在播放时照旧过协议校验。
/// </summary>
internal static class AndroidStationFavoritesStore
{
    private const string FileName = "favorite-stations.json";

    public static async Task<List<RadioStation>> LoadAsync(IAppPaths paths)
    {
        var path = paths.GetAppDataPath(FileName);
        try
        {
            if (!File.Exists(path))
                return [];

            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var records = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize(json, StationFavoritesJsonContext.Default.ListFavoriteStationRecord);
            return records?.Select(record => new RadioStation
                {
                    StationUuid = record.Uuid,
                    Name = record.Name,
                    StreamUrl = record.StreamUrl,
                    Tags = record.Tags ?? string.Empty,
                    Codec = string.IsNullOrWhiteSpace(record.Codec) ? "MP3" : record.Codec,
                    Bitrate = Math.Max(0, record.Bitrate)
                })
                .Where(station => !string.IsNullOrWhiteSpace(station.StationUuid) && !string.IsNullOrWhiteSpace(station.StreamUrl))
                .ToList() ?? [];
        }
        catch (Exception ex)
        {
            Log.Warning("Load station favorites warning: {ErrorType}", ex.GetType().Name);
            return [];
        }
    }

    public static async Task SaveAsync(IAppPaths paths, IReadOnlyList<RadioStation> favorites)
    {
        var path = paths.GetAppDataPath(FileName);
        var records = favorites.Select(station => new FavoriteStationRecord(
            station.StationUuid, station.Name, station.StreamUrl, station.Tags, station.Codec, station.Bitrate)).ToList();
        var json = JsonSerializer.Serialize(records, StationFavoritesJsonContext.Default.ListFavoriteStationRecord);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    internal sealed record FavoriteStationRecord(
        string Uuid,
        string Name,
        string StreamUrl,
        string? Tags,
        string? Codec,
        int Bitrate);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<AndroidStationFavoritesStore.FavoriteStationRecord>))]
internal sealed partial class StationFavoritesJsonContext : JsonSerializerContext;
