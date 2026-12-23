using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>酷狗云端歌单的只读摘要。</summary>
public sealed class KugouPlaylistInfo
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int TrackCount { get; init; }
}

public interface IKugouPlaylistService
{
    bool IsLoggedIn { get; }
    Task<IReadOnlyList<KugouPlaylistInfo>> GetUserPlaylistsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OnlineTrack>> GetPlaylistTracksAsync(
        string playlistId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 可利用远端歌单声明的歌曲总数优化分页的实现。单纯实现
/// <see cref="IKugouPlaylistService"/> 的插件仍走原有串行兼容路径。
/// </summary>
public interface IKugouPlaylistTrackPageLoader
{
    Task<IReadOnlyList<OnlineTrack>> GetPlaylistTracksAsync(
        string playlistId,
        int expectedTrackCount,
        CancellationToken cancellationToken = default);
}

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

public static class PlaylistCacheLabel
{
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
