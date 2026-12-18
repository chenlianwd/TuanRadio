using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Android.Services;

/// <summary>
/// Android 端在线歌曲专辑封面拉取器（纯 HTTPS、无反射 JSON、大小上限 512 KB）。
/// 优先按网易云曲目 ID 直接拉取封面，其余在线曲目在网易音源启用时按歌名+歌手匹配兜底；
/// 任何失败或超时静默返回 null，不影响主播放链路。
/// </summary>
internal static class AndroidCoverArtClient
{
    private const int MaxCoverBytes = 512 * 1024;
    private const string BrowserUa = "Mozilla/5.0 (Linux; Android 14) TuanRadio/0.2";

    public static async Task<byte[]?> FetchAsync(
        HttpClient httpClient,
        Track track,
        bool neteaseEnabled,
        CancellationToken cancellationToken)
    {
        if (track.IsLiveStream || track.IsPodcastEpisode || !neteaseEnabled)
            return null;

        var sourceId = track.SourceId ?? string.Empty;
        if (sourceId.StartsWith("local:", StringComparison.OrdinalIgnoreCase))
            return null;

        string? imageUrl = null;
        if (sourceId.StartsWith("netease:", StringComparison.OrdinalIgnoreCase))
        {
            var songId = sourceId["netease:".Length..];
            imageUrl = await TryResolveNeteasePicUrlByIdAsync(httpClient, songId, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(imageUrl) && !string.IsNullOrWhiteSpace(track.Title))
        {
            imageUrl = await TryResolveNeteasePicUrlByTitleAsync(httpClient, track, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(imageUrl))
            return null;

        return await DownloadImageBytesAsync(httpClient, NormalizeHttpsCoverUrl(imageUrl), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> TryResolveNeteasePicUrlByIdAsync(
        HttpClient httpClient,
        string songId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(songId))
            return null;
        try
        {
            var url = $"https://music.163.com/api/song/detail?ids=%5B{Uri.EscapeDataString(songId)}%5D";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com");
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var resp = await httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var song in songs.EnumerateArray())
            {
                if (song.TryGetProperty("album", out var album) &&
                    album.ValueKind == JsonValueKind.Object &&
                    album.TryGetProperty("picUrl", out var pic) &&
                    pic.ValueKind == JsonValueKind.String)
                {
                    var val = pic.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                        return val;
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<string?> TryResolveNeteasePicUrlByTitleAsync(
        HttpClient httpClient,
        Track track,
        CancellationToken cancellationToken)
    {
        try
        {
            var keyword = string.IsNullOrWhiteSpace(track.Artist)
                ? track.Title.Trim()
                : $"{track.Title.Trim()} {track.Artist.Trim()}";
            var url = $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(keyword)}&type=1&limit=6";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com");
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var resp = await httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var songId = AndroidLyricsClient.PickNeteaseSearchMatch(json, track.Title, track.Artist, (long)track.Duration.TotalMilliseconds);
            if (string.IsNullOrWhiteSpace(songId))
                return null;
            return await TryResolveNeteasePicUrlByIdAsync(httpClient, songId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string NormalizeHttpsCoverUrl(string rawUrl)
    {
        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed["http://".Length..];
        if (!trimmed.Contains("param=", StringComparison.OrdinalIgnoreCase))
            trimmed += trimmed.Contains('?') ? "&param=240y240" : "?param=240y240";
        return trimmed;
    }

    private static async Task<byte[]?> DownloadImageBytesAsync(
        HttpClient httpClient,
        string url,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
            if (resp.Content.Headers.ContentLength is > MaxCoverBytes)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxCoverBytes)
                    return null;
                ms.Write(buf, 0, read);
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}
