using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    /// <summary>经 HTTPS 实测验证的全链路 HTTPS 精选电台（零明文降级）。</summary>
    public static readonly IReadOnlyList<(string Name, string Genre, string StreamUrl)> VerifiedHttpsStations =
    [
        ("Radio Swiss Jazz", "Jazz", "https://stream.srg-ssr.ch/srgssr/rsj/mp3/128"),
        ("Radio Swiss Classic", "Classical", "https://stream.srg-ssr.ch/srgssr/rsc_de/mp3/128"),
        ("Radio Swiss Pop", "Pop", "https://stream.srg-ssr.ch/srgssr/rsp/mp3/128"),
        ("SomaFM Groove Salad", "Ambient", "https://ice1.somafm.com/groovesalad-128-mp3"),
        ("SomaFM Beat Blender", "Lofi", "https://ice2.somafm.com/beatblender-128-mp3"),
        ("SomaFM Secret Agent", "Lounge", "https://ice2.somafm.com/secretagent-128-mp3"),
    ];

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
}
