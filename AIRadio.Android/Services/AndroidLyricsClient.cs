using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

/// <summary>
/// Android 端同步歌词拉取器（纯托管、无反射 JSON）：
/// - 网易云曲目直接走网易 /api/song/lyric；
/// - 酷狗曲目优先走酷狗公开 HTTPS 歌词接口（krcs.kugou.com + lyrics.kugou.com），
///   拿不到时按歌名+歌手走网易搜索兜底；
/// - 本地或其他音源曲目若带歌名，也尝试走网易按歌名+歌手兜底匹配。
/// 任意失败或超时返回 null，不中断主播放流程。
/// </summary>
internal static class AndroidLyricsClient
{
    private const long DurationToleranceMs = 5000;
    private const string BrowserUa = "Mozilla/5.0 (Linux; Android 14) TuanRadio/0.2";
    private static readonly Regex PunctuationRegex = new(@"[\s\p{P}\p{S}]+", RegexOptions.Compiled);
    private static readonly string[] PlaceholderMarkers =
    [
        "纯音乐，请欣赏",
        "纯音乐,请欣赏",
        "暂无歌词",
        "没有填词",
        "此歌曲为没有填词的纯音乐"
    ];

    public static async Task<LyricResult?> FetchAsync(
        HttpClient httpClient,
        Track track,
        bool neteaseEnabled,
        bool kugouEnabled,
        CancellationToken cancellationToken)
    {
        var sourceId = track.SourceId ?? string.Empty;
        if (AIRadio.Desktop.Services.Music.MusicSourceBroker.IsPluginTrack(sourceId)) return null;

        if (sourceId.StartsWith("netease:", StringComparison.OrdinalIgnoreCase))
        {
            if (!neteaseEnabled)
                return null;
            var songId = sourceId["netease:".Length..];
            return await FetchNeteaseByIdAsync(httpClient, songId, cancellationToken).ConfigureAwait(false);
        }

        if (sourceId.StartsWith("kugou:", StringComparison.OrdinalIgnoreCase) && kugouEnabled)
        {
            var hash = sourceId["kugou:".Length..];
            var kugou = await TryFetchKugouAsync(httpClient, hash, track, cancellationToken).ConfigureAwait(false);
            if (kugou is not null)
                return kugou;
        }

        // 酷狗未命中、本地或其它音源：只要有歌名且网易音源未停用，尝试按歌名+歌手在网易词库兜底
        if (neteaseEnabled && !string.IsNullOrWhiteSpace(track.Title))
        {
            return await TryFetchNeteaseByTitleAsync(httpClient, track, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    internal static async Task<LyricResult?> FetchNeteaseByIdAsync(
        HttpClient httpClient,
        string songId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(songId))
            return null;

        var url = $"https://music.163.com/api/song/lyric?id={Uri.EscapeDataString(songId)}&lv=1&tv=1";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com");
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
        using var resp = await httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseNeteaseLyricJson(body);
    }

    internal static LyricResult? ParseNeteaseLyricJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("code", out var codeEl) &&
                codeEl.ValueKind == JsonValueKind.Number &&
                codeEl.GetInt32() != 200)
                return null;

            var isInstrumental = (root.TryGetProperty("nolyric", out var nl) && nl.ValueKind == JsonValueKind.True) ||
                                 (root.TryGetProperty("pureMusic", out var pm) && pm.ValueKind == JsonValueKind.True);

            if (root.TryGetProperty("lrc", out var lrcObj) &&
                lrcObj.ValueKind == JsonValueKind.Object &&
                lrcObj.TryGetProperty("lyric", out var lrcText) &&
                lrcText.ValueKind == JsonValueKind.String)
            {
                var lines = LrcParser.Parse(lrcText.GetString());
                if (lines.Count > 0 && !IsPlaceholderOnly(lines))
                    return new LyricResult { Lines = lines };
            }

            return isInstrumental ? new LyricResult { IsInstrumental = true } : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<LyricResult?> TryFetchKugouAsync(
        HttpClient httpClient,
        string hash,
        Track track,
        CancellationToken cancellationToken)
    {
        try
        {
            var durationMs = Math.Max(0, (long)track.Duration.TotalMilliseconds);
            var keyword = string.IsNullOrWhiteSpace(track.Artist)
                ? (track.Title ?? string.Empty).Trim()
                : $"{track.Artist.Trim()} - {track.Title.Trim()}";

            var searchUrl = $"https://krcs.kugou.com/search?ver=1&man=yes&client=mobi" +
                            $"&keyword={Uri.EscapeDataString(keyword)}" +
                            $"&duration={durationMs}" +
                            $"&hash={Uri.EscapeDataString(hash)}";
            using var searchReq = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            searchReq.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var searchResp = await httpClient.SendAsync(searchReq, cancellationToken).ConfigureAwait(false);
            if (!searchResp.IsSuccessStatusCode)
                return null;

            var searchBody = await searchResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var candidate = PickKugouCandidate(searchBody, durationMs);
            if (candidate is null)
                return null;

            var dlUrl = $"https://lyrics.kugou.com/download?ver=1&client=pc" +
                        $"&id={Uri.EscapeDataString(candidate.Value.Id)}" +
                        $"&accesskey={Uri.EscapeDataString(candidate.Value.AccessKey)}" +
                        $"&fmt=lrc&charset=utf8";
            using var dlReq = new HttpRequestMessage(HttpMethod.Get, dlUrl);
            dlReq.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var dlResp = await httpClient.SendAsync(dlReq, cancellationToken).ConfigureAwait(false);
            if (!dlResp.IsSuccessStatusCode)
                return null;

            var dlBody = await dlResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseKugouDownloadJson(dlBody);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    internal static (string Id, string AccessKey)? PickKugouCandidate(string json, long expectedDurationMs)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
                return null;

            (string Id, string AccessKey)? fallback = null;
            foreach (var item in candidates.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                var key = item.TryGetProperty("accesskey", out var keyEl) && keyEl.ValueKind == JsonValueKind.String ? keyEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key))
                    continue;

                fallback ??= (id, key);
                if (expectedDurationMs <= 0)
                    return (id, key);

                if (item.TryGetProperty("duration", out var durEl) && durEl.ValueKind == JsonValueKind.Number && durEl.TryGetInt64(out var candDur))
                {
                    if (Math.Abs(candDur - expectedDurationMs) <= DurationToleranceMs)
                        return (id, key);
                }
            }
            return fallback;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static LyricResult? ParseKugouDownloadJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.String)
                return null;

            var b64 = contentEl.GetString();
            if (string.IsNullOrWhiteSpace(b64))
                return null;

            var bytes = Convert.FromBase64String(b64);
            var lrcText = Encoding.UTF8.GetString(bytes);
            var lines = LrcParser.Parse(lrcText);
            if (lines.Count == 0 || IsPlaceholderOnly(lines))
                return null;

            return new LyricResult { Lines = lines };
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }
    }

    private static async Task<LyricResult?> TryFetchNeteaseByTitleAsync(
        HttpClient httpClient,
        Track track,
        CancellationToken cancellationToken)
    {
        try
        {
            var keyword = string.IsNullOrWhiteSpace(track.Artist)
                ? track.Title.Trim()
                : $"{track.Title.Trim()} {track.Artist.Trim()}";
            var url = $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(keyword)}&type=1&limit=8";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com");
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var resp = await httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var songId = PickNeteaseSearchMatch(body, track.Title, track.Artist, (long)track.Duration.TotalMilliseconds);
            if (string.IsNullOrWhiteSpace(songId))
                return null;

            return await FetchNeteaseByIdAsync(httpClient, songId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    internal static string? PickNeteaseSearchMatch(string json, string title, string? artist, long expectedDurationMs)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(title))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array)
                return null;

            var normTitle = Normalize(title);
            var normArtists = SplitArtists(artist);

            foreach (var song in songs.EnumerateArray())
            {
                var id = song.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number
                    ? idEl.GetInt64().ToString()
                    : null;
                var name = song.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                    continue;

                if (!string.Equals(Normalize(name), normTitle, StringComparison.Ordinal))
                    continue;

                if (expectedDurationMs > 0 &&
                    song.TryGetProperty("duration", out var durEl) &&
                    durEl.ValueKind == JsonValueKind.Number &&
                    durEl.TryGetInt64(out var candDur) &&
                    candDur > 0 &&
                    Math.Abs(candDur - expectedDurationMs) > DurationToleranceMs)
                    continue;

                if (normArtists.Count > 0 &&
                    song.TryGetProperty("artists", out var artistsEl) &&
                    artistsEl.ValueKind == JsonValueKind.Array)
                {
                    var candArtists = new List<string>();
                    foreach (var a in artistsEl.EnumerateArray())
                    {
                        if (a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String)
                        {
                            var n = Normalize(an.GetString());
                            if (!string.IsNullOrEmpty(n))
                                candArtists.Add(n);
                        }
                    }

                    if (candArtists.Count > 0 && !candArtists.Any(ca => normArtists.Any(na =>
                            ca == na || ca.Contains(na, StringComparison.Ordinal) || na.Contains(ca, StringComparison.Ordinal))))
                        continue;
                }

                return id;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsPlaceholderOnly(IReadOnlyList<LyricLine> lines)
    {
        if (lines.Count > 3)
            return false;
        return lines.All(line =>
        {
            var text = line.Text.Trim();
            return string.IsNullOrEmpty(text) ||
                   PlaceholderMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
        });
    }

    private static string Normalize(string? text)
        => string.IsNullOrWhiteSpace(text) ? string.Empty : PunctuationRegex.Replace(text, string.Empty).ToLowerInvariant();

    private static List<string> SplitArtists(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return [];
        return artist.Split(['/', '、', ',', '&', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
    }
}
