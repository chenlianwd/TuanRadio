using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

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
