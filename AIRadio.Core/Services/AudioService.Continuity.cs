using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

public partial class AudioService
{
    private sealed record PreparedTrack(int Generation, int Epoch, Track Track, long PreparedAt, TrackUrlResolution Resolution);
    private PreparedTrack? _prepared;
    private volatile bool _continuous;
    private volatile bool _fadeEnding;
    private volatile bool _levelVolume;
    private volatile float _endingRatio = 1;
    private volatile float _trackGain = 1;
    private int _preparedGeneration = -1;
    private int _preparationEpoch;

    internal bool Continuous
    {
        get => _continuous;
        set
        {
            _continuous = value;
            if (!value) DiscardPreparation();
        }
    }
    internal bool FadeEnding
    {
        get => _fadeEnding;
        set
        {
            _fadeEnding = value;
            if (!value) SetEndingRatio(1);
        }
    }
    internal bool LevelVolume
    {
        get => _levelVolume;
        set
        {
            _levelVolume = value;
            if (!_isFading) QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio() * 100));
        }
    }

    internal static float GainFor(Track track)
    {
        if (track.IsLiveStream || track.IsPodcastEpisode ||
            !track.ProviderMetadata.TryGetValue("replaygain_track_gain", out var raw) || string.IsNullOrWhiteSpace(raw))
            return 1;
        var text = raw.Trim();
        if (text.EndsWith("dB", StringComparison.OrdinalIgnoreCase)) text = text[..^2].TrimEnd();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var db) && double.IsFinite(db)
            ? (float)Math.Pow(10, Math.Clamp(db, -18, 0) / 20) : 1;
    }

    internal static long? RetryPosition(Track? track, long position)
    {
        if (track == null || track.IsLiveStream || track.IsPreviewStream || track.IsPodcastEpisode || position < 2000 ||
            track.Duration.TotalMilliseconds <= position + 2000) return null;
        return position - 500;
    }

    private void SetEndingRatio(float value)
    {
        if (_endingRatio == value) return;
        _endingRatio = value;
        if (!_isFading) QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio() * 100));
    }

    internal static float TailGain(long duration, long position) =>
        duration < 10000 || position <= 0 || position > duration ? 1 :
            Math.Clamp((duration - position) / 2000f, 0.04f, 1);

    private void DiscardPreparation()
    {
        Interlocked.Increment(ref _preparationEpoch);
        Interlocked.Exchange(ref _prepared, null);
        Volatile.Write(ref _preparedGeneration, -1);
    }

    // Only obtain a same-source resolution. No media is opened or played before
    // the normal end-of-track, sleep timer and queue checks have completed.
    internal async Task PrepareNextAsync(int generation)
    {
        var epoch = Volatile.Read(ref _preparationEpoch);
        var broker = _sessionBroker;
        if (!Continuous || IsDisposed || broker == null || generation != Volatile.Read(ref _playRequestId) ||
            _shuffle || _repeatMode == "single" || Volatile.Read(ref _preparedGeneration) == generation) return;
        Track next;
        lock (_contextGate)
        {
            if (_playbackQueueIndex < 0 || _playbackQueueIndex + 1 >= _playbackQueue.Count) return;
            next = _playbackQueue[_playbackQueueIndex + 1].Track;
        }
        if (next.IsLiveStream || next.IsPodcastEpisode || next.IsPreviewStream ||
            !string.IsNullOrWhiteSpace(next.FilePath) || next.SourceId is not { } id ||
            ProviderTrackRef.FromSourceId(id) is not { } source ||
            !(source.ProviderId is "audius" or "jamendo" || MusicSourceBroker.IsPluginTrack(id)) ||
            !broker.IsProviderEnabled(source.ProviderId)) return;
        if (Interlocked.Exchange(ref _preparedGeneration, generation) == generation) return;
        try
        {
            var query = new OnlineTrack
            {
                Id = id, Title = next.Title, Artist = next.Artist, Album = next.Album,
                DurationMs = (long)next.Duration.TotalMilliseconds,
                ProviderMetadata = new Dictionary<string, string>(next.ProviderMetadata, StringComparer.OrdinalIgnoreCase)
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await broker.ResolveExactEditionAsync(query, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            if (result == null || result.FellBack || result.IsPreview || result.Track.ToSourceId() != id ||
                !Continuous || IsDisposed || generation != Volatile.Read(ref _playRequestId) ||
                epoch != Volatile.Read(ref _preparationEpoch)) return;
            var resolved = new TrackUrlResolution(result.Url, id, result.ProviderMetadata, result.Codec,
                result.BitrateKbps, false, result.Headers) { PluginGrant = result.Grant };
            Volatile.Write(ref _prepared, new PreparedTrack(generation, epoch, next, Environment.TickCount64, resolved));
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug("Queue preparation skipped: {Kind}", ex.GetType().Name);
        }
    }

    private void TakePreparation(Track target, int generation)
    {
        var pending = Interlocked.Exchange(ref _prepared, null);
        if (pending == null || !Continuous || pending.Generation != generation || pending.Epoch != Volatile.Read(ref _preparationEpoch) ||
            !ReferenceEquals(target, pending.Track) || target.SourceId != pending.Resolution.SourceId ||
            !string.IsNullOrWhiteSpace(target.FilePath) || Environment.TickCount64 - pending.PreparedAt > 20_000 ||
            ProviderTrackRef.FromSourceId(target.SourceId) is not { } source ||
            _sessionBroker?.IsProviderEnabled(source.ProviderId) != true) return;
        var resolution = pending.Resolution;
        if (MusicSourceBroker.IsPluginTrack(target.SourceId) &&
            resolution.PluginGrant?.ValidFor(target.SourceId, resolution.Url) != true) return;
        ApplyTrackUrlResolution(target, resolution);
    }
}
