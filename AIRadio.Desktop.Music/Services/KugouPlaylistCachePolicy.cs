using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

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

/// <summary>
/// 酷狗歌单与歌单曲目的读取规则，两端共用：按登录账号分开存，退出登录或换了账号就清掉；
/// 缓存存下之后六小时之内直接用、不问酷狗；放久了先问酷狗，最多等四秒，
/// 等不到或被回绝就先把旧的给出来。缓存本身（落盘）在 <see cref="KugouPlaylistCacheStore"/>，
/// 这里只管「现在登录的是谁、要不要读缓存、读完存不存」。
/// </summary>
public sealed class KugouPlaylistCachePolicy
{
    /// <summary>缓存存下之后多久之内直接用、不问酷狗。</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromHours(6);

    // 缓存放得太久、手里还有旧的可给时，最多问酷狗这么久；等不到先把旧的给界面
    public static readonly TimeSpan DefaultStaleWait = TimeSpan.FromSeconds(4);

    private readonly KugouPlaylistCacheStore _store;
    private readonly Func<string?> _userId;
    private string? _lastSeenUserId;
    private readonly object _orderGate = new();
    private long _nextRequest;
    private long _listRevision;
    private readonly Dictionary<string, long> _trackRevisions = new(StringComparer.Ordinal);

    /// <param name="store">缓存本身。</param>
    /// <param name="userId">现在登录的酷狗账号；没登录时回空。</param>
    public KugouPlaylistCachePolicy(KugouPlaylistCacheStore store, Func<string?> userId)
    {
        _store = store;
        _userId = userId;
    }

    /// <summary>登录状态变了（登录、续期、换账号、退出登录）时告诉它：退出登录或换了账号就清掉缓存。</summary>
    public void NotifyAccountChanged()
    {
        lock (_orderGate)
        {
            var current = _userId();
            if (string.IsNullOrWhiteSpace(current) ||
                (_lastSeenUserId != null && current != _lastSeenUserId))
            {
                _listRevision = ++_nextRequest;
                _trackRevisions.Clear();
                _ = _store.ClearAsync();
            }
            _lastSeenUserId = current;
        }
    }

    private (string? UserId, long Request) BeginRead()
    {
        lock (_orderGate)
        {
            var userId = _userId();
            _lastSeenUserId ??= userId;
            return (userId, ++_nextRequest);
        }
    }

    /// <param name="askKugou">问酷狗要歌单清单。</param>
    /// <param name="forceRefresh">不读缓存，一定问酷狗；问到手连同缓存里的曲目一起换掉。</param>
    public async Task<(IReadOnlyList<KugouPlaylistInfo> Items, KugouCacheState State)> GetPlaylistsAsync(
        Func<CancellationToken, Task<IReadOnlyList<KugouPlaylistInfo>>> askKugou,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var (userId, request) = BeginRead();

        // 缓存里一个歌单都没有时存储自己回 null：空列表不当「加载好了」
        var cached = !forceRefresh && !string.IsNullOrWhiteSpace(userId)
            ? await _store.LoadPlaylistsAsync(userId, cancellationToken).ConfigureAwait(false)
            : null;

        return await FromCacheOrKugouAsync(cached, async ct =>
        {
            var playlists = await askKugou(ct).ConfigureAwait(false);
            await PersistAsync(userId, request, null, ct, () =>
                _store.SavePlaylistsAsync(userId!, playlists, clearTrackCache: forceRefresh, ct: ct)).ConfigureAwait(false);

            return playlists;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <param name="askKugou">问酷狗要这个歌单的曲目。</param>
    /// <param name="forceRefresh">不读缓存，一定问酷狗。</param>
    public async Task<(IReadOnlyList<OnlineTrack> Items, KugouCacheState State)> GetTracksAsync(
        string playlistId,
        Func<CancellationToken, Task<IReadOnlyList<OnlineTrack>>> askKugou,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var (userId, request) = BeginRead();
        var cached = !forceRefresh && !string.IsNullOrWhiteSpace(userId)
            ? await _store.LoadPlaylistTracksAsync(userId, playlistId, cancellationToken).ConfigureAwait(false)
            : null;

        return await FromCacheOrKugouAsync(cached, async ct =>
        {
            var tracks = await askKugou(ct).ConfigureAwait(false);
            await PersistAsync(userId, request, playlistId, ct, () =>
                _store.SavePlaylistTracksAsync(userId!, playlistId, tracks, ct: ct)).ConfigureAwait(false);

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
        if (cached is { Age: { } age } && age <= DefaultMaxAge)
            return (cached.Value.Items, KugouCacheState.FreshCache);

        var answer = askKugou(cancellationToken);
        if (cached is not { } old)
            return (await answer.ConfigureAwait(false), KugouCacheState.Network);

        var answered = await Task.WhenAny(answer, Task.Delay(DefaultStaleWait, cancellationToken)).ConfigureAwait(false) == answer;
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

    // 在同一把锁内判断顺序并排入存储层的串行写队列，不持锁等待磁盘。
    // 清单更新可能淘汰曲目，晚到的旧曲目不能再把它们填回去。
    private async Task PersistAsync(string? userId, long request, string? playlistId,
        CancellationToken ct, Func<Task> save)
    {
        try
        {
            Task pending;
            lock (_orderGate)
            {
                if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(userId) ||
                    userId != _userId() || request <= _listRevision)
                    return;

                if (playlistId == null)
                {
                    _listRevision = request;
                    foreach (var key in new List<string>(_trackRevisions.Keys))
                        if (_trackRevisions[key] <= request)
                            _trackRevisions.Remove(key);
                }
                else
                {
                    if (_trackRevisions.TryGetValue(playlistId, out var newer) && request <= newer)
                        return;
                    _trackRevisions[playlistId] = request;
                }
                pending = save();
            }
            await pending.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to persist Kugou playlist cache");
        }
    }

    /// <summary>
    /// 从缓存里读出来的歌单与曲目，在提示里标一声「· 缓存」：它可能不是最新的，要最新的点「刷新」。
    /// 提示以句号收尾的，标在句号前面。
    /// </summary>
    public static string WithCacheMark(string text, KugouCacheState state)
    {
        if (state == KugouCacheState.Network)
            return text;

        var endsWithPeriod = text.EndsWith("。", StringComparison.Ordinal) || text.EndsWith(".", StringComparison.Ordinal);
        var head = endsWithPeriod ? text[..^1] : text;
        var tail = endsWithPeriod ? text[^1..] : string.Empty;
        return AppLanguage.T($"{head} · 缓存{tail}", $"{head} · cached{tail}");
    }
}

/// <summary>带本地缓存的酷狗歌单读取：除原样转发的两份读取外，还告诉调用方结果是不是从缓存来的。</summary>
public interface ICachedKugouPlaylistService : IKugouPlaylistService
{
    Task<(IReadOnlyList<KugouPlaylistInfo> Playlists, KugouCacheState State)> GetPlaylistsAsync(
        bool forceRefresh,
        CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<OnlineTrack> Tracks, KugouCacheState State)> GetTracksAsync(
        string playlistId,
        int expectedTrackCount,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 给酷狗歌单服务套上本地缓存（规则在 <see cref="KugouPlaylistCachePolicy"/>），桌面端用；
/// 安卓端由宿主按同一套规则自己接。登录状态一变就告诉规则：退出登录或换了账号清掉缓存。
/// </summary>
public sealed class CachedKugouPlaylistService : ICachedKugouPlaylistService, IKugouPlaylistTrackPageLoader, IDisposable
{
    private readonly IKugouPlaylistService _inner;
    private readonly MusicAccountStore _accounts;
    private readonly KugouPlaylistCacheStore _store;
    private readonly KugouPlaylistCachePolicy _policy;

    public CachedKugouPlaylistService(IKugouPlaylistService inner, MusicAccountStore accounts, string cacheFilePath)
    {
        _inner = inner;
        _accounts = accounts;
        _store = new KugouPlaylistCacheStore(cacheFilePath);
        _policy = new KugouPlaylistCachePolicy(_store, () => KugouCookieCodec.Get(accounts.KugouCookie, "userid"));
        accounts.KugouCredentialChanged += OnKugouCredentialChanged;
    }

    public bool IsLoggedIn => _inner.IsLoggedIn;

    public Task<IReadOnlyList<KugouPlaylistInfo>> GetUserPlaylistsAsync(CancellationToken cancellationToken = default)
        => ItemsOf(GetPlaylistsAsync(forceRefresh: false, cancellationToken));

    Task<IReadOnlyList<OnlineTrack>> IKugouPlaylistService.GetPlaylistTracksAsync(
        string playlistId,
        CancellationToken cancellationToken)
        => ItemsOf(GetTracksAsync(playlistId, expectedTrackCount: 0, cancellationToken));

    Task<IReadOnlyList<OnlineTrack>> IKugouPlaylistTrackPageLoader.GetPlaylistTracksAsync(
        string playlistId,
        int expectedTrackCount,
        CancellationToken cancellationToken)
        => ItemsOf(GetTracksAsync(playlistId, expectedTrackCount, cancellationToken));

    public Task<(IReadOnlyList<KugouPlaylistInfo> Playlists, KugouCacheState State)> GetPlaylistsAsync(
        bool forceRefresh,
        CancellationToken cancellationToken = default)
        => _policy.GetPlaylistsAsync(_inner.GetUserPlaylistsAsync, forceRefresh, cancellationToken);

    public Task<(IReadOnlyList<OnlineTrack> Tracks, KugouCacheState State)> GetTracksAsync(
        string playlistId,
        int expectedTrackCount,
        CancellationToken cancellationToken = default)
        => _policy.GetTracksAsync(
            playlistId,
            ct => _inner is IKugouPlaylistTrackPageLoader pageLoader
                ? pageLoader.GetPlaylistTracksAsync(playlistId, expectedTrackCount, ct)
                : _inner.GetPlaylistTracksAsync(playlistId, ct),
            cancellationToken: cancellationToken);

    public void Dispose()
    {
        _accounts.KugouCredentialChanged -= OnKugouCredentialChanged;
        _store.Dispose();
    }

    private void OnKugouCredentialChanged(object? sender, EventArgs e) => _policy.NotifyAccountChanged();

    private static async Task<IReadOnlyList<T>> ItemsOf<T>(Task<(IReadOnlyList<T> Items, KugouCacheState State)> read)
        => (await read.ConfigureAwait(false)).Items;
}
