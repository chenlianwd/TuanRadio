using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

// Only created by an explicit user action. Never resolve an old ID or forward its URL or metadata.
internal sealed record LegacyTrackMatch(string Title, string Artist, long DurationMs)
{
    public string Query => string.IsNullOrEmpty(Artist) ? Title : $"{Title} {Artist}";

    public static LegacyTrackMatch? Create(string? id, string? title, string? artist, long durationMs)
    {
        if (!LegacyMusicData.IsUnavailable(id)) return null;
        return FromDisplayFields(title, artist, durationMs);
    }

    internal static LegacyTrackMatch? FromDisplayFields(string? title, string? artist, long durationMs)
    {
        if (string.IsNullOrWhiteSpace(title) || Unsafe(title)) return null;
        var singer = artist?.Trim() ?? "";
        if (singer is "未知艺术家" or "未知" or "Unknown artist" or "Unknown" || Unsafe(singer)) singer = "";
        return new(title.Trim(), singer, durationMs);

        static bool Unsafe(string text) => text.Contains("://", StringComparison.Ordinal) ||
            text.Contains('\\') || text.Any(char.IsControl) || LegacyMusicData.IsUnavailable(text.Trim());
    }

    public static LegacyTrackMatch? FromTrack(Track track)
        => Create(track.SourceId, track.Title, track.Artist, (long)track.Duration.TotalMilliseconds);

    // Stable ordering keeps provider preference for ties. No result is ever auto-selected.
    public IEnumerable<OnlineTrack> Rank(IEnumerable<OnlineTrack> candidates)
        => candidates.Where(t => !string.IsNullOrWhiteSpace(t.Id) && !LegacyMusicData.IsUnavailable(t.Id))
            .OrderByDescending(Score);

    private int Score(OnlineTrack candidate)
    {
        if (MusicIdentity.NormalizeMusicText(Title) != MusicIdentity.NormalizeMusicText(candidate.Title)) return 0;
        var artist = Artist.Length == 0 || string.IsNullOrWhiteSpace(candidate.Artist) ? 1 :
            MusicIdentity.NormalizeMusicText(Artist) == MusicIdentity.NormalizeMusicText(candidate.Artist) ? 2 : 0;
        var duration = DurationMs <= 0 || candidate.DurationMs <= 0 ? 1 :
            Math.Abs(DurationMs - candidate.DurationMs) <= 5000 ? 2 : 0;
        return 1 + artist * 3 + duration;
    }
}

// Retain stable identities for local records only. Never fall back by title for a retired source.
internal static class LegacyMusicData
{
    public static bool IsUnavailable(string? sourceId)
    {
        if (sourceId is { Length: > 0 } && sourceId.IndexOf(':') is > 0 and var end)
            return sourceId[..end].ToLowerInvariant() is "netease" or "kugou" or "kuwo" or "migu" or "youtube" or "soundcloud";
        return false;
    }

    public static string MissingMessage => AppLanguage.T(
        "此版本未提供原音源，已保留歌曲记录。请手动选择其他歌曲。",
        "This source is unavailable in this version. Your track is saved. Choose another track.");

    // Keep the slots of absent sources when the user reorders the available ones.
    public static string[] MergeOrder(IEnumerable<string> previous, IEnumerable<string> current)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var visible = current.Distinct(comparer).ToArray();
        var known = new HashSet<string>(visible, comparer);
        var result = new List<string>();
        int i = 0;
        foreach (var id in previous.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(comparer))
            result.Add(known.Contains(id) ? visible[i++] : id);
        result.AddRange(visible.Skip(i));
        return result.ToArray();
    }

    public static string[] MergeDisabled(IEnumerable<string> previous, IEnumerable<string> all, IEnumerable<string> disabled)
        => previous.Except(all, StringComparer.OrdinalIgnoreCase).Union(disabled, StringComparer.OrdinalIgnoreCase).ToArray();

    // Only called after local confirmation. Do not load or export the old values.
    public static void ClearLocalAccounts(ISecureStorage storage, IAppPaths paths)
    {
        if (storage is not ICredentialCleanup cleanup || !cleanup.TryDeleteCredentials(
                MusicAccountStore.NeteaseCredentialService, MusicAccountStore.KugouCredentialService,
                MusicAccountStore.KugouDeviceIdentityService, MusicAccountStore.KugouDfidOwnerService,
                MusicAccountStore.SoundCloudClientIdService, MusicAccountStore.SoundCloudClientSecretService))
            throw new IOException("Credential cleanup incomplete");
        var cachePath = paths.GetAppDataPath("kugou-playlists-cache.json");
        if (File.Exists(cachePath))
            File.Delete(cachePath);
    }
}
