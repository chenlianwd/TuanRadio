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
    private volatile PlaybackFailureKind _lastPlaybackResolveFailure;
    private IDisposable? _trackFailureResetSub;
    private IDisposable? _recoverySub;
    public string? PlaybackRecoveryMessage { get; private set; }
    private IDisposable? _stateFailureResetSub;
    private IDisposable? _podcastPositionSub;

    public bool CanResumePlaybackSession => Audio.HasRestoredPlayback;
    public string? PlaybackSessionError { get; private set; }

    private void BindPlaybackSession()
    {
        Audio.IsMusicProviderEnabled = IsPlayableSource;
        Audio.RestoredPlaybackUnavailable += OnRestoredPlaybackUnavailable;
        // 曲终耗尽后的清空既不换曲也不变状态，单独订阅队列变化。
        Audio.PlaybackQueueChanged += CheckpointPlaybackSession;
        _recoverySub = Audio.PlaybackRecoveryNotices.Subscribe(notice =>
        {
            var message = notice.IsBlocked ? notice.Message : null;
            if (PlaybackRecoveryMessage == message) return;
            PlaybackRecoveryMessage = message;
            NotifyUpdated();
        });
        // 新曲目切换或进入播放态后立即清除上一轮遗留的失败标记，避免舞台长期卡在 ERROR。
        _trackFailureResetSub = Audio.TrackChanged.Subscribe(track =>
        {
            if (track is not null)
                HasFailure = false;
        });
        _podcastPositionSub = Audio.PositionChanged.Subscribe(pos =>
        {
            if (!_restoringPlaybackSession)
                _ = SavePodcastProgressAsync(pos);
        });
        _stateFailureResetSub = Audio.StateChanged.Subscribe(state =>
        {
            if (state == PlaybackState.Paused && !_restoringPlaybackSession)
                _ = SavePodcastProgressAsync(Audio.CurrentPosition, flush: true);
            if (state == PlaybackState.Playing)
            {
                HasFailure = false;
                PlaybackSessionError = null;
                // 已经出声，还在途的取流只是后台刷新
                _resolveStartedBeforePlayback = false;
            }
        });
    }

    private void UnbindPlaybackSession()
    {
        _recoverySub?.Dispose();
        _recoverySub = null;
        _trackFailureResetSub?.Dispose();
        _trackFailureResetSub = null;
        _podcastPositionSub?.Dispose();
        _podcastPositionSub = null;
        _stateFailureResetSub?.Dispose();
        _stateFailureResetSub = null;
        Audio.PlaybackQueueChanged -= CheckpointPlaybackSession;
        Audio.RestoredPlaybackUnavailable -= OnRestoredPlaybackUnavailable;
    }

    // 与桌面端同一组档位
    public static readonly float[] PodcastPlaybackRates = [0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f];

    // 「忙」= 正在等开播：引擎在缓冲且要出声，或者有一次取流在途、而它开始时还没出声。
    // 带着旧直链边播边后台刷新地址也走取流回调，但那不挡播放：出声之后，在途的取流一律不算。
    private int _activePlaybackResolveCount;
    private volatile bool _resolveStartedBeforePlayback;
    private volatile bool _engineBuffering;

    public bool IsPlaybackBusy => _engineBuffering ||
                                  (Volatile.Read(ref _activePlaybackResolveCount) > 0 && _resolveStartedBeforePlayback);

    // 取流在途或引擎在缓冲时再点播放，核心库会重新取流或重头开播，把在途的那次打断：这时丢掉这一次
    private void TryEnterPlaybackResolve(ref bool entered)
    {
        if (IsPlaybackBusy)
        {
            entered = false;
            return;
        }
        BeginPlaybackResolve();
        entered = true;
    }

    private void BeginPlaybackResolve()
    {
        if (!Audio.IsPlaying)
            _resolveStartedBeforePlayback = true;
        if (Interlocked.Increment(ref _activePlaybackResolveCount) == 1)
            NotifyUpdated();
    }

    private void EndPlaybackResolve()
    {
        if (Interlocked.Decrement(ref _activePlaybackResolveCount) <= 0)
        {
            Volatile.Write(ref _activePlaybackResolveCount, 0);
            NotifyUpdated();
        }
    }

    public async Task PlayAsync()
    {
        var entered = true;
        TryEnterPlaybackResolve(ref entered);
        if (!entered)
            return;
        try
        {
            long version = 0;
            // 选曲版本与其他播控命令一起按到达顺序记下：之后的停止或切歌仍能让这次播放作废
            RunTransportCommand(() => version = Audio.TrackSelectionVersion);
            await _playbackSessionReady.ConfigureAwait(false);
            await _storesReady.ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!Audio.IsCurrentTrackSelection(version))
                    return;
                _lastPlaybackResolveFailure = PlaybackFailureKind.None;
                PlaybackSessionError = null;
                Audio.Play();
                NotifyUpdated();
            }).ConfigureAwait(false);
        }
        finally
        {
            EndPlaybackResolve();
        }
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
        await SetPodcastPlaybackRateAsync(rate).ConfigureAwait(false);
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

    internal static Track CreateLazyOnlineTrack(OnlineTrack onlineTrack)
    {
        var sourceId = onlineTrack.Id.Contains(':') || string.IsNullOrWhiteSpace(onlineTrack.Source)
            ? onlineTrack.Id
            : $"{onlineTrack.Source}:{onlineTrack.Id}";
        return new Track
        {
            Id = sourceId,
            SourceId = sourceId,
            Title = onlineTrack.Title,
            Artist = onlineTrack.Artist,
            Album = onlineTrack.Album,
            Duration = TimeSpan.FromMilliseconds(Math.Max(0, onlineTrack.DurationMs)),
            FilePath = string.Empty,
            ProviderMetadata = onlineTrack.ProviderMetadata is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(onlineTrack.ProviderMetadata, StringComparer.OrdinalIgnoreCase)
        };
    }

    internal void StartOnlineTrackListContext(
        IReadOnlyList<OnlineTrack> onlineTracks,
        int startIndex,
        Track resolvedStartTrack,
        string? contextName)
    {
        var contextTracks = new List<Track>(onlineTracks.Count);
        for (var i = 0; i < onlineTracks.Count; i++)
        {
            contextTracks.Add(i == startIndex
                ? resolvedStartTrack
                : CreateLazyOnlineTrack(onlineTracks[i]));
        }
        Audio.StartPlaybackContext(contextTracks, startIndex, shuffle: false, contextName: contextName);
        CheckpointPlaybackSession();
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

    // 循环模式四档循环：电台模式 → 列表循环 → 单曲循环 → 关闭循环，随播放会话一起保存
    public void CyclePlaybackRepeat()
    {
        RunTransportCommand(() =>
        {
            Audio.SetRepeatMode(NextRepeatMode(Audio.RepeatMode));
            CheckpointPlaybackSession();
            NotifyUpdated();
        });
    }

    public void SetPlaybackRepeatMode(string mode)
    {
        var normalized = AudioService.NormalizeRepeatMode(mode);
        RunTransportCommand(() =>
        {
            if (string.Equals(Audio.RepeatMode, normalized, StringComparison.Ordinal))
                return;
            Audio.SetRepeatMode(normalized);
            CheckpointPlaybackSession();
            NotifyUpdated();
        });
    }

    public static string NextRepeatMode(string current) => current switch
    {
        "radio" => "list",
        "list" => "single",
        "single" => "none",
        _ => "radio",
    };

    // 队列逐首移除与挪动。正在播放的那一首不参与：核心库会拒绝，界面也不给它按钮。
    // 队列变化由订阅统一触发会话保存，这里只负责刷新界面
    public void RemovePlaybackQueueItem(int index, long? expectedIntent = null)
    {
        RunTransportCommand(() =>
        {
            Audio.RemovePlaybackQueueItem(index, expectedIntent);
            NotifyUpdated();
        });
    }

    public void MovePlaybackQueueItem(int oldIndex, int newIndex, long? expectedIntent = null)
    {
        RunTransportCommand(() =>
        {
            Audio.MovePlaybackQueueItem(oldIndex, newIndex, expectedIntent);
            NotifyUpdated();
        });
    }

    // 会话恢复完成前到达的播控命令排到恢复之后执行，并与界面、系统播控同在主线程
    private void RunTransportCommand(Action command)
        => _sessionGate.Run(() => Dispatcher.Post(command));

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
                await Dispatcher.InvokeAsync(() =>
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
            await Dispatcher.InvokeAsync(() =>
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
        Dispatcher.Post(() =>
        {
            if (!ReferenceEquals(Audio.CurrentTrack, track) || !Audio.HasRestoredPlayback)
                return;
            HasFailure = true;
            PlaybackSessionError = track.SourceId?.StartsWith("local:", StringComparison.OrdinalIgnoreCase) == true
                ? AppLanguage.T(
                    "本地歌曲已移除或无法访问。重新授权后可重试，也可以切到下一首。",
                    "This local track is missing or inaccessible. Re-authorize access and retry, or skip to the next track.")
                : MusicSourceBroker.IsPluginTrack(track.SourceId)
                    ? PluginPlaybackFeedback.Message(_lastPlaybackResolveFailure)
                : _lastPlaybackResolveFailure switch
                {
                    PlaybackFailureKind.AuthRequired => AppLanguage.T(
                        "音源登录态可能已失效，请前往「设置 → 账号」重新登录，或切到下一首。",
                        "Your music account session may have expired. Sign in again in Settings → Accounts, or skip to the next track."),
                    PlaybackFailureKind.RiskVerificationRequired => AppLanguage.T(
                        "音源暂时触发风控验证，请稍后重试，或切到下一首。",
                        "This source triggered a security check. Try again later, or skip to the next track."),
                    PlaybackFailureKind.Timeout => AppLanguage.T(
                        "音源连接超时，请检查网络后重试，或切到下一首。",
                        "The music source timed out. Check your connection and retry, or skip to the next track."),
                    PlaybackFailureKind.RegionRestricted => AppLanguage.T(
                        "当前网络地区暂时受限，无法播放该音源，可以切到下一首。",
                        "This source isn't available in your current network region. Skip to the next track."),
                    _ => AppLanguage.T(
                        "上次的音源暂时无法播放。可以重试，或切到下一首。",
                        "The previous source can't be played right now. Retry, or skip to the next track.")
                };
            NotifyUpdated();
        });
    }
}
