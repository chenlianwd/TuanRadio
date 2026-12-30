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
    private const int PreparationLifetimeMs = 20_000;
    private sealed record PreparedTrack(int Generation, Track Track, long PreparedAt, TrackUrlResolution Resolution);
    private readonly object _preparationGate = new();
    private CancellationTokenSource? _preparing;
    private Track? _preparationTarget;
    private string? _preparationSource;
    private PreparedTrack? _prepared;
    private volatile bool _continuous;
    private volatile bool _fadeEnding;
    private volatile bool _levelVolume;
    private volatile float _endingRatio = 1;
    private volatile float _trackGain = 1;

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

    internal static double FadeInGain(double progress, float target) => progress * target;

    internal static float TailGain(long duration, long position) =>
        duration < 10000 || position <= 0 || position > duration ? 1 :
            Math.Clamp((duration - position) / 2000f, 0.04f, 1);

    private void DiscardPreparation()
    {
        lock (_preparationGate)
        {
            _prepared = null;
            _preparationTarget = null;
            _preparationSource = null;
            if (_preparing != null) _ = CancelPlaybackWorkAsync(_preparing);
            _preparing = null;
        }
    }

    // Only obtain a same-source resolution. No media is opened or played before
    // the normal end-of-track, sleep timer and queue checks have completed.
    internal async Task PrepareNextAsync(int generation)
    {
        var broker = _sessionBroker;
        if (!Continuous || IsDisposed || broker == null || generation != Volatile.Read(ref _playRequestId) ||
            _shuffle || _repeatMode == "single") return;
        Track next;
        lock (_contextGate)
        {
            if (_playbackQueueIndex < 0 || _playbackQueueIndex >= _playbackQueue.Count) return;
            var index = _playbackQueueIndex + 1;
            if (index == _playbackQueue.Count)
            {
                if (_repeatMode != "list" || index == 1) return;
                index = 0;
            }
            next = _playbackQueue[index].Track;
        }
        if (next.IsLiveStream || next.IsPodcastEpisode || next.IsPreviewStream ||
            !string.IsNullOrWhiteSpace(next.FilePath) || next.SourceId is not { } id ||
            ProviderTrackRef.FromSourceId(id) is not { } source ||
            !(source.ProviderId is "audius" or "jamendo" || MusicSourceBroker.IsPluginTrack(id)) ||
            !broker.IsProviderEnabled(source.ProviderId)) return;
        CancellationTokenSource timeout;
        lock (_preparationGate)
        {
            if (!Continuous || IsDisposed || generation != Volatile.Read(ref _playRequestId) || broker != _sessionBroker)
                return;
            // 相同目标失败后不随进度轮询重试。临时插播或长暂停导致已备地址过期时可以重新准备。
            if (ReferenceEquals(next, _preparationTarget) && id == _preparationSource &&
                (_prepared == null || Environment.TickCount64 - _prepared.PreparedAt <= PreparationLifetimeMs)) return;
            if (_preparing != null) _ = CancelPlaybackWorkAsync(_preparing);
            timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _preparing = timeout;
            _prepared = null;
            _preparationTarget = next;
            _preparationSource = id;
        }
        try
        {
            var query = new OnlineTrack
            {
                Id = id, Title = next.Title, Artist = next.Artist, Album = next.Album,
                DurationMs = (long)next.Duration.TotalMilliseconds,
                ProviderMetadata = new Dictionary<string, string>(next.ProviderMetadata, StringComparer.OrdinalIgnoreCase)
            };
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await broker.ResolveExactEditionAsync(query, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            if (result == null || result.FellBack || result.IsPreview || result.Track.ToSourceId() != id ||
                !Continuous || IsDisposed || generation != Volatile.Read(ref _playRequestId)) return;
            var resolved = new TrackUrlResolution(result.Url, id, result.ProviderMetadata, result.Codec,
                result.BitrateKbps, false, result.Headers) { PluginGrant = result.Grant };
            lock (_preparationGate)
                if (_preparing == timeout && !timeout.IsCancellationRequested)
                    _prepared = new PreparedTrack(generation, next, Environment.TickCount64, resolved);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug("Queue preparation skipped: {Kind}", ex.GetType().Name);
        }
        finally
        {
            lock (_preparationGate)
                if (_preparing == timeout) _preparing = null;
            timeout.Dispose();
        }
    }

    private void TakePreparation(Track target, int generation)
    {
        PreparedTrack? pending;
        lock (_preparationGate)
        {
            pending = _prepared;
            _prepared = null;
        }
        if (pending == null || !Continuous || pending.Generation != generation ||
            !ReferenceEquals(target, pending.Track) || target.SourceId != pending.Resolution.SourceId ||
            !string.IsNullOrWhiteSpace(target.FilePath) || Environment.TickCount64 - pending.PreparedAt > PreparationLifetimeMs ||
            ProviderTrackRef.FromSourceId(target.SourceId) is not { } source ||
            _sessionBroker?.IsProviderEnabled(source.ProviderId) != true) return;
        var resolution = pending.Resolution;
        if (MusicSourceBroker.IsPluginTrack(target.SourceId) &&
            resolution.PluginGrant?.ValidFor(target.SourceId, resolution.Url) != true) return;
        ApplyTrackUrlResolution(target, resolution);
    }
}
