using System.Threading.Channels;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private readonly PlaybackSessionStore _playbackSessionStore;
    private readonly PlaybackSessionGate _sessionGate = new();
    private readonly Task _playbackSessionReady;
    private readonly Channel<bool> _playbackSessionChanges = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private volatile bool _playbackSessionLoaded;
    private bool _restoringPlaybackSession;
    private long _nextPlaybackCheckpoint;

    public bool CanResumePlaybackSession => Audio.HasRestoredPlayback;
    public string? PlaybackSessionError { get; private set; }

    // 与桌面端同一组档位
    public static readonly float[] PodcastPlaybackRates = [0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f];

    public async Task PlayAsync()
    {
        long version = 0;
        // 选曲版本与其他播控命令一起按到达顺序记下：之后的停止或切歌仍能让这次播放作废
        RunTransportCommand(() => version = Audio.TrackSelectionVersion);
        await _playbackSessionReady.ConfigureAwait(false);
        await _storesReady.ConfigureAwait(false);
        await AndroidUiDispatcher.Instance.InvokeAsync(() =>
        {
            if (!Audio.IsCurrentTrackSelection(version))
                return;
            PlaybackSessionError = null;
            Audio.Play();
            NotifyUpdated();
        }).ConfigureAwait(false);
    }

    public void Previous() => RunTransportCommand(Audio.Previous);

    public void Next() => RunTransportCommand(Audio.Next);

    public void Pause() => RunTransportCommand(Audio.Pause);

    public void Stop() => RunTransportCommand(Audio.Stop);

    public void SeekPlayback(TimeSpan position)
    {
        RunTransportCommand(() =>
        {
            Audio.Seek(position);
            CheckpointPlaybackSession();
        });
    }

    // 播客快进快退：相对当前位置跳，越界由播放服务夹到头尾
    public void SeekPlaybackRelative(TimeSpan offset)
    {
        RunTransportCommand(() =>
        {
            Audio.SeekRelative(offset);
            CheckpointPlaybackSession();
        });
    }

    // 六档倍速循环一档，记进设置，下次开播客还是这个速度
    public async Task CyclePodcastPlaybackRateAsync()
    {
        var index = Array.IndexOf(PodcastPlaybackRates, Audio.PodcastPlaybackRate);
        var rate = PodcastPlaybackRates[(index + 1) % PodcastPlaybackRates.Length];
        Audio.SetPlaybackRate(rate);
        SettingsStore.Current.PodcastPlaybackRate = rate;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        NotifyUpdated();
    }

    public void ClearPlaybackQueue()
    {
        RunTransportCommand(() =>
        {
            Audio.ClearPlaybackContext();
            CheckpointPlaybackSession();
            NotifyUpdated();
        });
    }

    public void TogglePlaybackShuffle()
    {
        RunTransportCommand(() =>
        {
            Audio.SetShuffle(!Audio.IsShuffled);
            CheckpointPlaybackSession();
            NotifyUpdated();
        });
    }

    public void SetPlaybackShuffle(bool enabled)
    {
        RunTransportCommand(() =>
        {
            if (Audio.IsShuffled == enabled)
                return;
            Audio.SetShuffle(enabled);
            CheckpointPlaybackSession();
            NotifyUpdated();
        });
    }

    // 会话恢复完成前到达的播控命令排到恢复之后执行，并与界面、系统播控同在主线程
    private void RunTransportCommand(Action command)
        => _sessionGate.Run(() => AndroidUiDispatcher.Instance.Post(command));

    internal void CheckpointPlaybackSession()
    {
        if (_playbackSessionLoaded)
            _playbackSessionChanges.Writer.TryWrite(true);
    }

    private void CheckpointPlaybackPosition()
    {
        var now = Environment.TickCount64;
        var next = Volatile.Read(ref _nextPlaybackCheckpoint);
        if (now >= next && Interlocked.CompareExchange(ref _nextPlaybackCheckpoint, now + 3000, next) == next)
            CheckpointPlaybackSession();
    }

    private async Task LoadPlaybackSessionAsync()
    {
        try
        {
            var saved = await _playbackSessionStore.LoadAsync().ConfigureAwait(false);
            if (saved is not null)
            {
                await AndroidUiDispatcher.Instance.InvokeAsync(() =>
                {
                    _restoringPlaybackSession = true;
                    try
                    {
                        Audio.TryRestorePlaybackSession(saved);
                    }
                    finally
                    {
                        _restoringPlaybackSession = false;
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Playback session load failed: {ex.GetType().Name}");
        }
        finally
        {
            // 回到主线程放行：排队的播控与界面、系统播控在同一线程按到达顺序执行
            await AndroidUiDispatcher.Instance.InvokeAsync(() =>
            {
                _playbackSessionLoaded = true;
                try
                {
                    _sessionGate.Open();
                }
                catch (Exception ex)
                {
                    // 不能让排队命令的异常带崩会话加载，否则之后的续播每次都会重抛
                    AppendLog($"Deferred transport command failed: {ex.GetType().Name}");
                }
            }).ConfigureAwait(false);
            CheckpointPlaybackSession();
        }
    }

    private async Task WritePlaybackSessionsAsync()
    {
        await foreach (var _ in _playbackSessionChanges.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            try
            {
                var snapshot = Audio.CapturePlaybackSession();
                await _playbackSessionStore.SaveAsync(snapshot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Playback session save failed: {ex.GetType().Name}");
            }
        }
    }

    private void OnRestoredPlaybackUnavailable(Track track)
    {
        AndroidUiDispatcher.Instance.Post(() =>
        {
            if (!ReferenceEquals(Audio.CurrentTrack, track) || !Audio.HasRestoredPlayback)
                return;
            HasFailure = true;
            PlaybackSessionError = track.SourceId?.StartsWith("local:", StringComparison.OrdinalIgnoreCase) == true
                ? AppLanguage.T(
                    "本地歌曲已移除或无法访问。重新授权后可重试，也可以切到下一首。",
                    "This local track is missing or inaccessible. Re-authorize access and retry, or skip to the next track.")
                : AppLanguage.T(
                    "上次的音源暂时无法播放。可以重试，或切到下一首。",
                    "The previous source can't be played right now. Retry, or skip to the next track.");
            NotifyUpdated();
        });
    }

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
