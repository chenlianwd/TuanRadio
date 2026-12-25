using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

internal enum TrackSelectionResult
{
    Superseded, Submitted, Unavailable, Restricted, PreviewOnly, SignIn, Timeout, MissingSource,
    Subscription, Purchase, Region, Rejected, Permission, OfflineAuthorized, PluginSignIn, PluginMissing
}

public sealed partial class AndroidRadioHost
{
    /// <summary>保留空集合占位；公开版不再硬编码第三方电台直链，改为依赖目录检索与用户自定义导入。</summary>
    public static readonly IReadOnlyList<(string Name, string Genre, string StreamUrl)> VerifiedHttpsStations = [];

    internal async Task<TrackUrlResolution?> ResolveStationForPlaybackAsync(Track track, CancellationToken cancellationToken)
    {
        if (track.SourceId is not { } sourceId ||
            !sourceId.StartsWith(RadioStation.SourcePrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var uuid = sourceId[RadioStation.SourcePrefix.Length..];
        string? url;
        if (uuid.StartsWith(RadioStation.CustomUuidPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var custom = await CustomRadio.LoadStationsAsync(cancellationToken).ConfigureAwait(false);
            url = custom.FirstOrDefault(station => station.StationUuid == uuid)?.StreamUrl;
        }
        else if (uuid.StartsWith("curated:", StringComparison.Ordinal) ||
                 uuid.StartsWith("curated-", StringComparison.OrdinalIgnoreCase))
        {
            url = null;
        }
        else
        {
            url = await RadioBrowser.ResolveStationUrlAsync(uuid, cancellationToken).ConfigureAwait(false);
        }

        var effectiveUrl = GetAllowedStreamUrl(url);
        return effectiveUrl is null ? null : new TrackUrlResolution(effectiveUrl, sourceId);
    }

    internal async Task<TrackUrlResolution?> ResolvePodcastForPlaybackAsync(Track track, CancellationToken cancellationToken)
    {
        if (track.SourceId is not { } sourceId ||
            !sourceId.StartsWith(PodcastFeed.SourcePrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        string? feedUrl;
        string? resume;
        string? feedId;
        var metadata = track.ProviderMetadata;
        lock (metadata)
        {
            metadata.TryGetValue("feed_url", out feedUrl);
            metadata.TryGetValue("resume_ms", out resume);
            metadata.TryGetValue(PlaybackSessionTrack.PodcastFeedIdKey, out feedId);
        }

        if (feedUrl is null && feedId is not null)
        {
            var feeds = await Podcasts.LoadFeedsAsync(cancellationToken).ConfigureAwait(false);
            feedUrl = feeds.FirstOrDefault(feed => PlaybackSessionTrack.GetPodcastFeedId(feed.RssUrl) == feedId)?.RssUrl;
        }
        if (GetAllowedStreamUrl(feedUrl) is not { } allowedFeedUrl)
            return null;

        var feedResult = await PodcastRss.FetchFeedAsync(allowedFeedUrl, ct: cancellationToken).ConfigureAwait(false);
        var key = sourceId[PodcastFeed.SourcePrefix.Length..];
        var episode = feedResult.Episodes.FirstOrDefault(episode => episode.EpisodeKey == key);
        if (episode is null || GetAllowedStreamUrl(episode.AudioUrl) is not { } url)
            return null;

        var updated = episode.ToTrack(startFromBeginning: true);
        if (resume is not null)
            updated.ProviderMetadata["resume_ms"] = resume;
        return new TrackUrlResolution(url, sourceId, updated.ProviderMetadata, updated.DeclaredCodec, updated.DeclaredBitrateKbps);
    }

    internal static TrackSelectionResult SelectionFailure(PlaybackFailureKind failure, bool plugin = false) => failure switch
    {
        PlaybackFailureKind.AuthRequired when plugin => TrackSelectionResult.PluginSignIn,
        PlaybackFailureKind.NotFound when plugin => TrackSelectionResult.PluginMissing,
        PlaybackFailureKind.SubscriptionRequired => TrackSelectionResult.Subscription,
        PlaybackFailureKind.PurchaseRequired => TrackSelectionResult.Purchase,
        PlaybackFailureKind.RegionRestricted => TrackSelectionResult.Region,
        PlaybackFailureKind.TransportRejected => TrackSelectionResult.Rejected,
        PlaybackFailureKind.PluginPermissionRequired => TrackSelectionResult.Permission,
        PlaybackFailureKind.OfflineAuthorized => TrackSelectionResult.OfflineAuthorized,
        PlaybackFailureKind.RiskVerificationRequired => TrackSelectionResult.Restricted,
        PlaybackFailureKind.PreviewOnly => TrackSelectionResult.PreviewOnly,
        PlaybackFailureKind.AuthRequired => TrackSelectionResult.SignIn,
        PlaybackFailureKind.Timeout => TrackSelectionResult.Timeout,
        _ => TrackSelectionResult.Unavailable
    };

    internal static string? SelectionFeedback(TrackSelectionResult result, bool local, string title) => result switch
    {
        TrackSelectionResult.Submitted or TrackSelectionResult.Superseded => null,
        TrackSelectionResult.MissingSource => LegacyMusicData.MissingMessage,
        _ when local => AppLanguage.T($"「{title}」本地文件无法访问，请检查目录。", $"“{title}” is inaccessible. Check the folder."),
        TrackSelectionResult.PluginSignIn => PluginPlaybackFeedback.Message(PlaybackFailureKind.AuthRequired),
        TrackSelectionResult.PluginMissing => PluginPlaybackFeedback.Message(PlaybackFailureKind.NotFound),
        TrackSelectionResult.Subscription => PluginPlaybackFeedback.Message(PlaybackFailureKind.SubscriptionRequired),
        TrackSelectionResult.Purchase => PluginPlaybackFeedback.Message(PlaybackFailureKind.PurchaseRequired),
        TrackSelectionResult.Region => PluginPlaybackFeedback.Message(PlaybackFailureKind.RegionRestricted),
        TrackSelectionResult.Rejected => PluginPlaybackFeedback.Message(PlaybackFailureKind.TransportRejected),
        TrackSelectionResult.Permission => PluginPlaybackFeedback.Message(PlaybackFailureKind.PluginPermissionRequired),
        TrackSelectionResult.OfflineAuthorized => PluginPlaybackFeedback.Message(PlaybackFailureKind.OfflineAuthorized),
        TrackSelectionResult.Restricted => PluginPlaybackFeedback.Message(PlaybackFailureKind.RiskVerificationRequired),
        TrackSelectionResult.PreviewOnly => AppLanguage.T(
            $"「{title}」当前仅提供试听，请选择其他音源版本。",
            $"Only a preview of “{title}” is available. Try another source."),
        TrackSelectionResult.SignIn => AppLanguage.T(
            "请在设置中登录音源账号，或选择其他音源。",
            "Sign in to the music service in Settings or try another source."),
        TrackSelectionResult.Timeout => AppLanguage.T(
            "连接音源超时，请检查网络后重试。",
            "The music source timed out. Check your connection and retry."),
        _ => AppLanguage.T($"「{title}」暂时无法播放，可尝试其他音源版本。", $"“{title}” can't be played right now. Try another source.")
    };
}
