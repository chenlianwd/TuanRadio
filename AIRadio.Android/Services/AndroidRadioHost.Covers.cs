using System.Collections.Concurrent;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;

namespace AIRadio.Android.Services;

// 给当前曲目补封面。这里不碰任何设备接口：界面线程调度（Dispatcher）与调试日志（Trace）
// 各是主文件里的一行接缝，所以这个分部在无设备的测试工程里也编得到。
public sealed partial class AndroidRadioHost
{
    // 内存里最多留这么多张封面；满了整份清掉，不逐项淘汰
    private const int CoverCacheCapacity = 48;
    private readonly ConcurrentDictionary<string, byte[]?> _coverCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _coverCts;

    /// <summary>
    /// 在线歌曲：网易云的曲目按编号直接取，其他音源的按「歌名 歌手」在网易云搜一条对得上的再取
    /// （网易云音源停用时不取）。播客单集：用订阅源自带的图片。只走 HTTPS，取不到不影响播放。
    /// 结果只贴回「现在仍是当前曲目」的那一首；没取到的不进缓存，下次换到这首歌还试。
    /// 换歌会取消上一次还没取完的请求。
    /// </summary>
    internal async Task LoadCoverArtForTrackAsync(Track track)
    {
        if (track.IsLiveStream || track.CoverArt is not null)
            return;
        if (track.SourceId?.StartsWith("local:", StringComparison.OrdinalIgnoreCase) == true)
            return;

        var cacheKey = ResolveCoverCacheKey(track);
        if (cacheKey is null)
            return;

        if (_coverCache.TryGetValue(cacheKey, out var cached))
        {
            await ApplyCoverAsync(track, cached).ConfigureAwait(false);
            return;
        }

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var prev = Interlocked.Exchange(ref _coverCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        try
        {
            var bytes = track.IsPodcastEpisode
                ? await LoadPodcastCoverBytesAsync(track, cts.Token).ConfigureAwait(false)
                : await LoadPluginCoverBytesAsync(track, cts.Token).ConfigureAwait(false);

            if (bytes is not { Length: > 0 })
                return;

            // 没拉到的不进缓存：下次换到这首歌还试
            if (_coverCache.Count >= CoverCacheCapacity)
                _coverCache.Clear();
            _coverCache[cacheKey] = bytes;

            await ApplyCoverAsync(track, bytes).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace($"Cover art fetch skipped: {ex.GetType().Name}");
        }
    }

    // 封面的缓存键：歌曲按音源编号，没有编号的按「歌名|歌手」；播客单集按节目——同一台播客单集共用一张图
    internal static string? ResolveCoverCacheKey(Track track)
    {
        if (track.IsPodcastEpisode)
        {
            string? feedUrl;
            lock (track.ProviderMetadata)
                track.ProviderMetadata.TryGetValue("feed_url", out feedUrl);
            if (!string.IsNullOrWhiteSpace(feedUrl))
                return PodcastFeed.SourcePrefix + feedUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(track.SourceId))
            return track.SourceId;
        return !string.IsNullOrWhiteSpace(track.Title) ? $"{track.Title}|{track.Artist}" : null;
    }

    // 贴回之前再确认一次：取图的这几秒里可能已经换了歌，或者别处已经给它贴上了封面
    private Task ApplyCoverAsync(Track track, byte[]? cover)
        => cover is { Length: > 0 } && ReferenceEquals(Audio.CurrentTrack, track)
            ? Dispatcher.InvokeAsync(() =>
            {
                if (cover is { Length: > 0 } && ReferenceEquals(Audio.CurrentTrack, track) && track.CoverArt is null)
                {
                    track.CoverArt = cover;
                    NotifyUpdated();
                }
            })
            : Task.CompletedTask;

    // 播客单集的封面：订阅里记着的节目图片。订阅没记（精选与导入进来的订阅不带图片地址）就问一次订阅源——
    // 解析服务自己有十分钟缓存，单集刚加载完就开播时不会重复下载。没订阅记录，或者两边都没有图片就不取
    private async Task<byte[]?> LoadPodcastCoverBytesAsync(Track track, CancellationToken cancellationToken)
    {
        string? feedUrl;
        string? feedId;
        lock (track.ProviderMetadata)
        {
            track.ProviderMetadata.TryGetValue("feed_url", out feedUrl);
            track.ProviderMetadata.TryGetValue(PlaybackSessionTrack.PodcastFeedIdKey, out feedId);
        }
        if (string.IsNullOrWhiteSpace(feedUrl) && string.IsNullOrEmpty(feedId))
            return null;

        var feeds = await Podcasts.LoadFeedsAsync(cancellationToken).ConfigureAwait(false);
        // 会话恢复出来的曲目只记了订阅编号（地址不落盘），按编号找
        var feed = feeds.FirstOrDefault(f => string.Equals(f.RssUrl, feedUrl, StringComparison.OrdinalIgnoreCase))
            ?? (string.IsNullOrWhiteSpace(feedUrl)
                ? feeds.FirstOrDefault(f => PlaybackSessionTrack.GetPodcastFeedId(f.RssUrl) == feedId)
                : null);
        if (feed is null)
            return null;

        var imageUrl = feed.ImageUrl;
        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            imageUrl = (await PodcastRss.FetchFeedAsync(feed.RssUrl, ct: cancellationToken).ConfigureAwait(false))
                .Feed?.ImageUrl;
        }
        return string.IsNullOrWhiteSpace(imageUrl)
            ? null
            : await AndroidCoverArtClient.FetchImageAsync(_httpClient, imageUrl, cancellationToken).ConfigureAwait(false);
    }

    internal void ClearCoverCacheForProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return;
        var prefix = providerId + ":";
        foreach (var key in _coverCache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                _coverCache.TryRemove(key, out _);
        }
    }

    // 仅向原源且已启用、已授权 Artwork 能力的插件请求本曲封面；严禁跨源或发送本地曲名。
    private async Task<byte[]?> LoadPluginCoverBytesAsync(Track track, CancellationToken cancellationToken)
    {
        if (!MusicSourceBroker.IsPluginTrack(track.SourceId) ||
            ProviderTrackRef.FromSourceId(track.SourceId) is not { } trackRef ||
            !MusicBroker.IsProviderEnabled(trackRef.ProviderId))
            return null;

        var plugin = MusicBroker.Plugins.FirstOrDefault(p =>
            string.Equals(p.Descriptor.Id, trackRef.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null || !plugin.Granted.HasFlag(Capability.Artwork))
            return null;

        var coverUri = await plugin.ArtworkAsync(trackRef.TrackId, cancellationToken).ConfigureAwait(false);
        if (coverUri is null)
            return null;

        if (!await MusicBroker.MediaUriValidator(ProviderNetworkScope.PublicInternet, coverUri, cancellationToken)
                .ConfigureAwait(false))
            return null;

        return await AndroidCoverArtClient.FetchPluginImageAsync(_httpClient, coverUri, cancellationToken)
            .ConfigureAwait(false);
    }
}
