using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    // 酷狗歌单与歌单曲目的本地缓存：缓存本身（落盘）在 KugouPlaylistCacheStore，读取的规则
    // （按账号、时限、过期回退）在 KugouPlaylistCachePolicy，与桌面端共用；这里只把「问酷狗」接到服务上
    public string? KugouAccountUserId => KugouCookieCodec.Get(Accounts.KugouCookie, "userid");

    /// <summary>缓存存下之后多久之内直接用、不问酷狗。</summary>
    public static readonly TimeSpan KugouCacheMaxAge = KugouPlaylistCachePolicy.DefaultMaxAge;

    private void OnKugouCredentialChangedForCache(object? sender, EventArgs e)
        => KugouCachePolicy.NotifyAccountChanged();

    public Task<(IReadOnlyList<KugouPlaylistInfo> Playlists, KugouCacheState State)> GetKugouPlaylistsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
        => KugouCachePolicy.GetPlaylistsAsync(KugouPlaylists.GetUserPlaylistsAsync, forceRefresh, cancellationToken);

    public Task<(IReadOnlyList<OnlineTrack> Tracks, KugouCacheState State)> GetKugouPlaylistTracksAsync(
        string playlistId,
        int expectedTrackCount,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
        => KugouCachePolicy.GetTracksAsync(
            playlistId,
            ct => KugouPlaylists.GetPlaylistTracksAsync(playlistId, expectedTrackCount, ct),
            forceRefresh,
            cancellationToken);
}
