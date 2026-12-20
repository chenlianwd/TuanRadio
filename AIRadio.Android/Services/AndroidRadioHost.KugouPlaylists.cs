using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Serilog;

namespace AIRadio.Android.Services;

/// <summary>一份歌单清单或一个歌单的曲目是从哪来的。</summary>
public enum KugouCacheState
{
    /// <summary>刚从酷狗取回来的。</summary>
    Network,

    /// <summary>缓存存下还没多久，没有问酷狗。</summary>
    FreshCache,

    /// <summary>缓存放了太久、问酷狗又没及时问到手，先把旧的给出来。</summary>
    StaleCache,
}

public sealed partial class AndroidRadioHost
{
    // 酷狗歌单与歌单曲目的本地缓存：按登录账号分开存，退出登录或换了账号就清掉。
    // 缓存本身（落盘、按曲目数失效）在音乐类库；这里只管「现在登录的是谁、要不要读缓存、读完存不存」
    public string? KugouAccountUserId => KugouCookieCodec.Get(Accounts.KugouCookie, "userid");

    /// <summary>缓存存下之后多久之内直接用、不问酷狗。</summary>
    public static readonly TimeSpan KugouCacheMaxAge = TimeSpan.FromHours(6);

    // 缓存放得太久、手里还有旧的可给时，最多问酷狗这么久；等不到先把旧的给界面
    private static readonly TimeSpan KugouStaleCacheWait = TimeSpan.FromSeconds(4);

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

    public async Task<(IReadOnlyList<KugouPlaylistInfo> Playlists, KugouCacheState State)> GetKugouPlaylistsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var userId = KugouAccountUserId;
        if (!string.IsNullOrWhiteSpace(userId))
            _lastCachedKugouUserId = userId;

        // 缓存里一个歌单都没有时存储自己回 null：空列表不当「加载好了」
        var cached = !forceRefresh && !string.IsNullOrWhiteSpace(userId)
            ? await KugouPlaylistCache.LoadPlaylistsAsync(userId, cancellationToken).ConfigureAwait(false)
            : null;

        return await FromCacheOrKugouAsync(cached, async ct =>
        {
            var playlists = await KugouPlaylists.GetUserPlaylistsAsync(ct).ConfigureAwait(false);
            if (StillSignedInAs(userId))
            {
                try
                {
                    await KugouPlaylistCache.SavePlaylistsAsync(
                        userId!, playlists, clearTrackCache: forceRefresh, ct: ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Failed to persist Kugou playlist list cache");
                }
            }

            return playlists;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<OnlineTrack> Tracks, KugouCacheState State)> GetKugouPlaylistTracksAsync(
        string playlistId,
        int expectedTrackCount,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var userId = KugouAccountUserId;
        var cached = !forceRefresh && !string.IsNullOrWhiteSpace(userId)
            ? await KugouPlaylistCache.LoadPlaylistTracksAsync(userId, playlistId, cancellationToken).ConfigureAwait(false)
            : null;

        return await FromCacheOrKugouAsync(cached, async ct =>
        {
            var tracks = await KugouPlaylists.GetPlaylistTracksAsync(playlistId, expectedTrackCount, ct).ConfigureAwait(false);
            if (StillSignedInAs(userId))
            {
                try
                {
                    await KugouPlaylistCache.SavePlaylistTracksAsync(
                        userId!, playlistId, tracks, ct: ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Failed to persist Kugou playlist tracks cache");
                }
            }

            return tracks;
        }, cancellationToken).ConfigureAwait(false);
    }

    // 还没放太久就直接用缓存；放了太久就问酷狗，问到手就换成新的。
    // 手里有过期的缓存时，酷狗没及时答上来或答不上来，都先把旧的给出去，总比空着强
    private async Task<(IReadOnlyList<T> Items, KugouCacheState State)> FromCacheOrKugouAsync<T>(
        KugouCacheEntry<T>? cached,
        Func<CancellationToken, Task<IReadOnlyList<T>>> askKugou,
        CancellationToken cancellationToken)
    {
        if (cached is { Age: { } age } && age <= KugouCacheMaxAge)
            return (cached.Value.Items, KugouCacheState.FreshCache);

        var answer = askKugou(cancellationToken);
        if (cached is not { } old)
            return (await answer.ConfigureAwait(false), KugouCacheState.Network);

        var answered = await Task.WhenAny(answer, Task.Delay(KugouStaleCacheWait, cancellationToken)).ConfigureAwait(false) == answer;
        if (!answered)
        {
            // 调用方不要这一次了：照常报取消，不拿旧数据顶上
            cancellationToken.ThrowIfCancellationRequested();
            // 这一份晚些回来照常写进缓存；出了错不让它变成没人观察的异常
            _ = answer.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return (old.Items, KugouCacheState.StaleCache);
        }

        try
        {
            return (await answer.ConfigureAwait(false), KugouCacheState.Network);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // 断网、登录过期、酷狗自己超时……都算没答上来
            return (old.Items, KugouCacheState.StaleCache);
        }
    }

    // 取的路上换了账号或退出了登录：这一次的结果不写，免得顶掉别的账号的缓存，
    // 或者把换账号时刚清掉的旧缓存又写回去
    private bool StillSignedInAs(string? userId)
        => !string.IsNullOrWhiteSpace(userId) &&
           string.Equals(KugouAccountUserId, userId, StringComparison.Ordinal);
}
