using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private async Task<TrackUrlResolution?> ResolveStationForPlaybackAsync(Track track, CancellationToken cancellationToken)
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
        else if (uuid.StartsWith("curated:", StringComparison.Ordinal))
        {
            url = VerifiedHttpsStations.FirstOrDefault(station => $"curated:{station.Name}" == uuid).StreamUrl;
        }
        else
        {
            url = await RadioBrowser.ResolveStationUrlAsync(uuid, cancellationToken).ConfigureAwait(false);
        }

        var effectiveUrl = GetAllowedStreamUrl(url);
        return effectiveUrl is null ? null : new TrackUrlResolution(effectiveUrl, sourceId);
    }

    private async Task<TrackUrlResolution?> ResolvePodcastForPlaybackAsync(Track track, CancellationToken cancellationToken)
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

    private string? GetAllowedStreamUrl(string? url)
    {
        Uri.TryCreate(url, UriKind.Absolute, out var uri);
        var decision = StreamPolicy.Evaluate(uri);
        return decision.IsAllowed ? decision.EffectiveUri?.AbsoluteUri : null;
    }
}
