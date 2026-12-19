using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Serilog;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    // 酷狗歌单与歌单曲目的本地缓存：按登录账号分开存，退出登录或换了账号就清掉。
    // 缓存本身（落盘、按曲目数失效）在音乐类库；这里只管「现在登录的是谁、要不要读缓存、读完存不存」
    public string? KugouAccountUserId => KugouCookieCodec.Get(Accounts.KugouCookie, "userid");

    private string? _lastCachedKugouUserId;

    private void OnKugouCredentialChangedForCache(object? sender, EventArgs e)
    {
        var currentUserId = KugouAccountUserId;
        if (string.IsNullOrWhiteSpace(currentUserId) ||
            (!string.IsNullOrWhiteSpace(_lastCachedKugouUserId) &&
             !string.Equals(_lastCachedKugouUserId, currentUserId, StringComparison.Ordinal)))
        {
            _lastCachedKugouUserId = currentUserId;
            _ = KugouPlaylistCache.ClearAsync();
        }
        else if (!string.IsNullOrWhiteSpace(currentUserId))
        {
            _lastCachedKugouUserId = currentUserId;
        }
    }

    public async Task<(IReadOnlyList<KugouPlaylistInfo> Playlists, bool FromCache)> GetKugouPlaylistsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var userId = KugouAccountUserId;
        if (!string.IsNullOrWhiteSpace(userId))
            _lastCachedKugouUserId = userId;

        if (!forceRefresh && !string.IsNullOrWhiteSpace(userId))
        {
            var cached = await KugouPlaylistCache.LoadPlaylistsAsync(userId, cancellationToken).ConfigureAwait(false);
            if (cached is { Count: > 0 })
                return (cached, true);
        }

        var playlists = await KugouPlaylists.GetUserPlaylistsAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            try
            {
                await KugouPlaylistCache.SavePlaylistsAsync(
                    userId, playlists, clearTrackCache: forceRefresh, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to persist Kugou playlist list cache");
            }
        }

        return (playlists, false);
    }

    public async Task<(IReadOnlyList<OnlineTrack> Tracks, bool FromCache)> GetKugouPlaylistTracksAsync(
        string playlistId,
        int expectedTrackCount,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var userId = KugouAccountUserId;
        if (!forceRefresh && !string.IsNullOrWhiteSpace(userId))
        {
            var cached = await KugouPlaylistCache.LoadPlaylistTracksAsync(userId, playlistId, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
                return (cached, true);
        }

        var tracks = await KugouPlaylists.GetPlaylistTracksAsync(playlistId, expectedTrackCount, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            try
            {
                await KugouPlaylistCache.SavePlaylistTracksAsync(
                    userId, playlistId, tracks, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to persist Kugou playlist tracks cache");
            }
        }

        return (tracks, false);
    }
}
