using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 严格原源隔离的插件歌词服务：仅当当前曲目来自已启用且已授权 Lyrics 能力的音乐插件时，
/// 按曲目原 ID 向该插件请求歌词与可选翻译；绝不跨源搜索，也绝不发送本地或其他音源的歌名。
/// </summary>
public sealed class PluginLyricService : ILyricService
{
    internal const int MaxLyricLines = 500;
    private static readonly TimeSpan TranslationMatchTolerance = TimeSpan.FromMilliseconds(250);

    private readonly MusicSourceBroker _broker;

    public PluginLyricService(MusicSourceBroker broker)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
    }

    public async Task<LyricResult?> GetLyricsAsync(Track track, CancellationToken cancellationToken)
    {
        if (track is null || track.IsLiveStream || track.IsPodcastEpisode)
            return null;
        if (!MusicSourceBroker.IsPluginTrack(track.SourceId))
            return null;
        if (ProviderTrackRef.FromSourceId(track.SourceId) is not { } trackRef)
            return null;

        if (!_broker.IsProviderEnabled(trackRef.ProviderId))
            return null;

        var plugin = _broker.Plugins.FirstOrDefault(p =>
            string.Equals(p.Descriptor.Id, trackRef.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null || !plugin.Granted.HasFlag(Capability.Lyrics))
            return null;

        var payload = await plugin.LyricsAsync(trackRef.TrackId, cancellationToken).ConfigureAwait(false);
        if (payload is null)
            return null;
        if (payload.IsInstrumental)
            return new LyricResult { IsInstrumental = true };

        var primary = LrcParser.Parse(payload.Lyrics);
        if (primary.Count == 0)
            return null;

        if (primary.Count > MaxLyricLines)
            primary.RemoveRange(MaxLyricLines, primary.Count - MaxLyricLines);

        var translated = LrcParser.Parse(payload.TranslatedLyrics);
        if (translated.Count > 0)
        {
            if (translated.Count > MaxLyricLines)
                translated.RemoveRange(MaxLyricLines, translated.Count - MaxLyricLines);
            primary = MergeTranslations(primary, translated);
        }

        return new LyricResult { Lines = primary };
    }

    private static List<LyricLine> MergeTranslations(List<LyricLine> primary, List<LyricLine> translated)
    {
        var merged = new List<LyricLine>(primary.Count);
        var tIndex = 0;
        foreach (var line in primary)
        {
            while (tIndex < translated.Count &&
                   translated[tIndex].Time < line.Time - TranslationMatchTolerance)
            {
                tIndex++;
            }

            if (tIndex < translated.Count &&
                Math.Abs((translated[tIndex].Time - line.Time).TotalMilliseconds) <= TranslationMatchTolerance.TotalMilliseconds &&
                !string.Equals(translated[tIndex].Text, line.Text, StringComparison.Ordinal))
            {
                merged.Add(new LyricLine(line.Time, line.Text + "\n" + translated[tIndex].Text));
                tIndex++;
            }
            else
            {
                merged.Add(line);
            }
        }
        return merged;
    }
}
