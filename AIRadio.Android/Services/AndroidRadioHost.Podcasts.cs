using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

// Error 非空表示文件解析不了；其余三项是解析成功后的计数
internal sealed record PodcastOpmlImportResult(int Imported, int Duplicates, int Blocked, string? Error);

public sealed partial class AndroidRadioHost
{
    private long _lastPodcastProgressTickMs;

    private async Task SavePodcastProgressAsync(TimeSpan position, bool flush = false)
    {
        try
        {
            var track = Audio.CurrentTrack;
            if (track is not { IsPodcastEpisode: true } || position.TotalMilliseconds <= 3000 ||
                !track.ProviderMetadata.TryGetValue("episode_key", out var key) || string.IsNullOrWhiteSpace(key))
                return;

            // 暂停时绕过宿主的五秒节流和存储层的批量写入，保留最后一次拖动的位置。
            var now = Environment.TickCount64;
            if (!flush && now - Volatile.Read(ref _lastPodcastProgressTickMs) < 5000)
                return;
            Volatile.Write(ref _lastPodcastProgressTickMs, now);
            var posMs = (long)position.TotalMilliseconds;
            var durMs = (long)Math.Max(0, track.Duration.TotalMilliseconds);
            await Podcasts.UpdateEpisodeProgressAsync(key, posMs, durMs,
                durMs > 0 && posMs >= durMs - 15_000, flushImmediately: flush).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppendLog($"Podcast progress update failed: {ex.GetType().Name}");
        }
    }

    // 退订：只删订阅，重启后不再出现
    public Task<bool> UnsubscribePodcastAsync(string rssUrl, CancellationToken cancellationToken = default)
        => Podcasts.RemoveFeedAsync(rssUrl, cancellationToken);

    // 从 OPML 导入订阅。只收 HTTPS 地址；已经订阅过的算重复，地址不合规的算拦截，分别计数。
    // 文件里重复的地址由解析器自己去掉，不计数
    internal async Task<PodcastOpmlImportResult> ImportPodcastOpmlAsync(string xml, CancellationToken cancellationToken = default)
    {
        var parsed = PodcastOpml.Parse(xml);
        if (!parsed.IsSuccess)
            return new(0, 0, 0, parsed.ErrorMessage ?? string.Empty);

        var existing = await Podcasts.LoadFeedsAsync(cancellationToken).ConfigureAwait(false);
        var existingUrls = new HashSet<string>(
            existing.Select(feed => feed.RssUrl.Trim()), StringComparer.OrdinalIgnoreCase);
        var candidates = new List<PodcastFeed>();
        var duplicates = 0;
        var blocked = parsed.SkippedInvalidCount;
        foreach (var item in parsed.Feeds)
        {
            if (existingUrls.Contains(item.RssUrl.Trim()) ||
                candidates.Any(feed => string.Equals(feed.RssUrl, item.RssUrl, StringComparison.OrdinalIgnoreCase)))
            {
                duplicates++;
                continue;
            }
            if (GetAllowedStreamUrl(item.RssUrl) is null)
            {
                blocked++;
                continue;
            }
            candidates.Add(new PodcastFeed
            {
                FeedId = PodcastFeed.CustomFeedPrefix + PodcastEpisode.BuildEpisodeKey(item.RssUrl, null, item.RssUrl),
                Title = item.Title,
                RssUrl = item.RssUrl,
                Category = item.Category,
                LastUpdatedUtc = DateTimeOffset.UtcNow
            });
        }

        var imported = await Podcasts.AddFeedsIfMissingAsync(candidates, cancellationToken).ConfigureAwait(false);
        return new(imported, duplicates, blocked, null);
    }

    // 把全部订阅导出成 OPML 文本。没订阅时返回 null
    public async Task<string?> ExportPodcastOpmlAsync(CancellationToken cancellationToken = default)
    {
        var feeds = await Podcasts.LoadFeedsAsync(cancellationToken).ConfigureAwait(false);
        return feeds.Count == 0 ? null : PodcastOpml.Export(feeds, "TuanRadio podcasts");
    }
}
