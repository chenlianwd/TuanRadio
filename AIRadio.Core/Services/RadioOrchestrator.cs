using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 无 UI 依赖的电台编排服务（桌面宿主与 Android 前台 MediaSessionService 共用）：
/// 收敛状态派生、串场节奏判定、低水位后台预编排、睡眠定时播完拦截、自然曲终电台续播、
/// 切歌推荐回调以及 DJ TTS 串行播报。
/// </summary>
public sealed class RadioOrchestrator : IDisposable
{
    /// <summary>电台串场话密度：每 N 次换曲开口一次（对齐真实电台 4~5 首一开口节奏）。</summary>
    public const int TransitionSpeechInterval = 4;

    private readonly AudioService _audioService;
    private readonly IDJService _djService;
    private readonly IRecommendationService _recommendationService;
    private readonly ISleepTimerService _sleepTimerService;
    private readonly ISceneModeService? _sceneModeService;
    private readonly IListeningProfileService? _listeningProfileService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Func<DateTime> _clock;
    private readonly SemaphoreSlim _advanceGate = new(1, 1);
    private readonly SemaphoreSlim _ttsLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CompositeDisposable _subscriptions = new();

    private int _started;
    private int _disposed;
    private int _autoRadioAdvancing;
    private int _transitionsSinceLastSpeech;
    private int? _lastSpokenTimeBand;

    /// <summary>用户配置的串场间隔（0 = 仅开台说）。</summary>
    public int TransitionInterval { get; set; } = TransitionSpeechInterval;

    /// <summary>可选曲库归并钩子：推荐曲命中既有曲库条目时换回原实例以保留收藏标记。</summary>
    public Func<Track, Track?>? ResolveExistingTrack { get; set; }

    /// <summary>可选推荐请求构造钩子（桌面宿主可附带自定义场景/曲库快照）。</summary>
    public Func<Track?, IReadOnlyList<Track>?, RecommendationRequest>? RecommendationRequestFactory { get; set; }

    /// <summary>DJ 生成并准备播报文本时通知宿主（供 UI 聊天区或通知栏展示）。</summary>
    public event Action<string>? DjLineGenerated;

    /// <summary>新节目单生成或更新时通知宿主。</summary>
    public event Action<RadioProgram>? ProgramUpdated;

    public RadioOrchestrator(
        AudioService audioService,
        IDJService djService,
        IRecommendationService recommendationService,
        ISleepTimerService sleepTimerService,
        ISceneModeService? sceneModeService = null,
        IListeningProfileService? listeningProfileService = null,
        IUiDispatcher? uiDispatcher = null,
        Func<DateTime>? clock = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _djService = djService ?? throw new ArgumentNullException(nameof(djService));
        _recommendationService = recommendationService ?? throw new ArgumentNullException(nameof(recommendationService));
        _sleepTimerService = sleepTimerService ?? throw new ArgumentNullException(nameof(sleepTimerService));
        _sceneModeService = sceneModeService;
        _listeningProfileService = listeningProfileService;
        _uiDispatcher = uiDispatcher ?? UiDispatchers.Default;
        _clock = clock ?? (() => DateTime.Now);
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>状态派生纯函数：Error &gt; Speaking &gt; Searching &gt; Curating &gt; Playing &gt; Idle。</summary>
    public static RadioState DeriveRadioState(
        bool hasFailure,
        bool isSpeaking,
        bool isSearching,
        bool isProcessing,
        bool isPlaying)
        => hasFailure ? RadioState.Error
           : isSpeaking ? RadioState.Speaking
           : isSearching ? RadioState.Searching
           : isProcessing ? RadioState.Curating
           : isPlaying ? RadioState.Playing
           : RadioState.Idle;

    /// <summary>
    /// 串场节奏决策（决定权在应用层而非 LLM："说不说"可控可测，LLM 只负责"说什么"）：
    /// 开台必说；跨时间带的第一首开口报到；其余静默到 <paramref name="transitionInterval"/> 次换曲才再说。
    /// </summary>
    public static bool ShouldSpeakTransition(
        bool stationOpening,
        int transitionsSinceLastSpeech,
        int? lastSpokenTimeBand,
        int currentTimeBand,
        bool isSleepMode = false,
        TimeSpan remainingTime = default,
        TimeSpan targetDuration = default,
        RadioSceneMode sceneMode = RadioSceneMode.Default,
        int transitionInterval = TransitionSpeechInterval)
    {
        if (sceneMode == RadioSceneMode.Focus)
            return stationOpening;

        if (transitionInterval <= 0)
            return stationOpening;

        if (isSleepMode)
        {
            // 临界静默门限：min(3.0m, targetDuration * 0.2)，在临界时间内严格静默不打扰睡意
            if (targetDuration > TimeSpan.Zero && remainingTime > TimeSpan.Zero)
            {
                var silenceThreshold = TimeSpan.FromMinutes(Math.Min(3.0, targetDuration.TotalMinutes * 0.2));
                if (remainingTime <= silenceThreshold)
                    return false;
            }

            // 伴眠模式至少保持每 5 首一次的克制节奏；若用户调得更安静（如每 8 首），尊重用户偏好
            var sleepTransitionInterval = Math.Max(5, transitionInterval);
            return stationOpening
                   || (lastSpokenTimeBand is { } band && band != currentTimeBand)
                   || transitionsSinceLastSpeech >= sleepTransitionInterval;
        }

        return stationOpening
               || (lastSpokenTimeBand is { } prevBand && prevBand != currentTimeBand)
               || transitionsSinceLastSpeech >= transitionInterval;
    }

    /// <summary>
    /// 判定多曲播放上下文是否处于低水位（剩余 ≤ 1 首），并返回需传入推荐去重的剩余队列曲目。
    /// 返回 false 表示队列中至少还有 2 首未播，此时应推迟后台预编排。
    /// </summary>
    public static bool TryBuildLowWatermarkPrefetchExclusions(
        IAudioService audioService,
        out List<Track>? upcomingQueueTracks)
    {
        ArgumentNullException.ThrowIfNull(audioService);
        upcomingQueueTracks = null;

        var queue = audioService.PlaybackQueue;
        if (queue is not { Count: > 1 })
            return true;

        if (audioService.TryGetRemainingPlaybackContextTracks(out var remainingTracks))
        {
            if (remainingTracks.Count > 1)
                return false;

            if (remainingTracks.Count > 0)
                upcomingQueueTracks = remainingTracks.ToList();
            return true;
        }

        var queueIndex = audioService.PlaybackQueueIndex;
        if (queueIndex >= 0)
        {
            var remainingInQueue = queue.Count - 1 - queueIndex;
            if (remainingInQueue > 1)
                return false;

            if (remainingInQueue > 0)
            {
                upcomingQueueTracks = new List<Track>(remainingInQueue);
                for (var i = queueIndex + 1; i < queue.Count; i++)
                    upcomingQueueTracks.Add(queue[i]);
            }
        }

        return true;
    }

    /// <summary>
    /// 串行播报 DJ 文本并等待本次 TTS 真正播放完成（带 sawTtsPlaying 守卫防旧 TTS 迟到回调提前放行）。
    /// </summary>
    public static async Task SpeakDjTextAsync(
        IAudioService audioService,
        IDJService djService,
        SemaphoreSlim ttsLock,
        string text,
        Func<bool> isDisposed,
        CancellationToken cancellationToken,
        Action? onSpeechStarting = null,
        bool stopOnCancellation = false)
    {
        if (isDisposed() || !djService.TtsEnabled || string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            await ttsLock.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var speechData = await DjTtsInterop.GenerateSpeechAsync(djService, text, cancellationToken).ConfigureAwait(false);
                if (speechData is { Length: > 0 } && !isDisposed() && !cancellationToken.IsCancellationRequested)
                {
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    // 只有先见过本次 TTS 的 playing=true 才接受 false 完成，防止上一段 TTS 迟到的结束通知提前放行
                    var sawTtsPlaying = 0;
                    var sub = audioService.TtsStateChanged.Subscribe(playing =>
                    {
                        if (playing)
                        {
                            Volatile.Write(ref sawTtsPlaying, 1);
                        }
                        else if (Volatile.Read(ref sawTtsPlaying) == 1)
                        {
                            tcs.TrySetResult(true);
                        }
                    });
                    try
                    {
                        onSpeechStarting?.Invoke();
                        cancellationToken.ThrowIfCancellationRequested();
                        audioService.PlayTtsAudio(speechData);
                        if (Volatile.Read(ref sawTtsPlaying) == 1)
                        {
                            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || isDisposed())
                    {
                        if ((stopOnCancellation || onSpeechStarting != null) && !isDisposed() && Volatile.Read(ref sawTtsPlaying) == 1)
                            audioService.StopTts();
                    }
                    catch (TimeoutException)
                    {
                        Log.Warning("Timed out waiting for TTS playback to finish");
                    }
                    finally
                    {
                        sub.Dispose();
                    }
                }
            }
            finally
            {
                ttsLock.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || isDisposed())
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to speak DJ text");
        }
    }

    /// <summary>挂载全部电台编排回调与播放流订阅（幂等，供无 UI 宿主或 Android 前台服务调用）。</summary>
    public void Start()
    {
        if (IsDisposed || Interlocked.Exchange(ref _started, 1) != 0)
            return;

        _audioService.SetNextCallback(GetNextTrackAsync);
        _audioService.SetBeforeAutoAdvanceCallback(_ => _sleepTimerService.CheckAndConsumeEndOfTrack());

        _audioService.RadioTrackEnded += OnRadioTrackEnded;

        _subscriptions.Add(_audioService.TrackChanged
            .ObserveOn(_uiDispatcher.Scheduler)
            .Subscribe(track =>
            {
                if (IsDisposed)
                    return;

                _listeningProfileService?.NotifyTrackSwitched(track);
                if (track != null)
                {
                    _recommendationService.RecordPlayedTrack(track);
                    TriggerPrefetchIfLow(track);
                }
            }));

        _subscriptions.Add(_audioService.StateChanged
            .ObserveOn(_uiDispatcher.Scheduler)
            .Subscribe(state =>
            {
                if (IsDisposed)
                    return;

                if (state == PlaybackState.Playing && _audioService.CurrentTrack is { } playingTrack)
                    _listeningProfileService?.NotifyPlaybackStarted(playingTrack);
                else if (state == PlaybackState.Paused)
                    _listeningProfileService?.NotifyPlaybackPaused();
            }));

        _subscriptions.Add(_audioService.NaturalTrackCompleted
            .ObserveOn(_uiDispatcher.Scheduler)
            .Subscribe(track =>
            {
                if (!IsDisposed && track != null)
                    _listeningProfileService?.NotifyPlaybackEndedNaturally(track);
            }));

        _subscriptions.Add(_audioService.PositionChanged
            .ObserveOn(_uiDispatcher.Scheduler)
            .Subscribe(pos =>
            {
                if (!IsDisposed && _audioService.CurrentTrack is { } current)
                    _listeningProfileService?.NotifyPositionSampled(current, pos);
            }));
    }

    /// <summary>开台启动：生成初始推荐节目单并开播首曲，同时触发低水位预编排。</summary>
    public Task<bool> StartStationAsync(CancellationToken cancellationToken = default)
        => IsDisposed || cancellationToken.IsCancellationRequested
            ? Task.FromResult(false)
            : StartStationAsync(_audioService.BeginTrackSelection(), cancellationToken);

    internal async Task<bool> StartStationAsync(long selection, CancellationToken cancellationToken)
    {
        if (IsDisposed || !_audioService.IsCurrentTrackSelection(selection))
            return false;

        Start();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
        var token = linkedCts.Token;

        var baseline = _audioService.CurrentTrack;
        var request = BuildRecommendationRequest(baseline, null);
        var program = await CreateProgramCoreAsync(request, token).ConfigureAwait(false);
        if (IsDisposed || token.IsCancellationRequested || !_audioService.IsCurrentTrackSelection(selection)
            || !ReferenceEquals(baseline, _audioService.CurrentTrack))
            return false;

        ProgramUpdated?.Invoke(program);

        // 空节目单已经遍历完搜索词，避免 GetNextTrackAsync 立即重复整轮搜索。
        if (_recommendationService is RecommendationService && !program.Tracks.Any(t => t.IsPlayable))
            return false;

        var next = await RequestRecommendedTrackAsync(request, token).ConfigureAwait(false);
        if (next == null || IsDisposed || token.IsCancellationRequested || !ReferenceEquals(baseline, _audioService.CurrentTrack))
            return false;

        next = ResolveExistingTrack?.Invoke(next) ?? next;

        // 手动点歌仍在取流时 CurrentTrack 可能未变，提交播放必须与选择代次校验在同一把锁内。
        if (_audioService.TryPlayTrackSelection(next, selection) is not { CurrentTrack: { } playing } guard
            || !_audioService.IsCurrentQueueAppend(guard))
            return false;
        if (ShouldSpeakFor(stationOpening: true))
            _ = AnnounceOpeningAsync(playing, cancellationToken);
        TriggerPrefetchIfLow(playing);
        return true;
    }

    // 取流与开场语并行。单独持有生命周期令牌，避免开台返回后失去取消通知。
    internal Task AnnounceDailyAsync(Track track, string theme) =>
        ShouldSpeakFor(stationOpening: true) ? AnnounceOpeningAsync(track, default, theme) : Task.CompletedTask;

    private async Task AnnounceOpeningAsync(Track next, CancellationToken cancellationToken, string? theme = null)
    {
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
            var token = opening.Token;
            int speaking = 0;
            void CancelOpening()
            {
                try { opening.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            using var changed = _audioService.TrackChanged.Where(track => !ReferenceEquals(track, next))
                .Subscribe(_ => CancelOpening());
            // 语音已经开始后，交给音频服务处理暂停、恢复和压低音量。
            using var stopped = _audioService.StateChanged.Where(state => state != PlaybackState.Playing
                    && Volatile.Read(ref speaking) == 0)
                .Subscribe(_ => CancelOpening());
            var script = await GenerateTrackIntroductionAsync(null, next, token, theme).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(script.Text) && !IsDisposed && !token.IsCancellationRequested
                && ReferenceEquals(next, _audioService.CurrentTrack))
            {
                MarkTransitionSpoken();
                DjLineGenerated?.Invoke(script.Text);
                await SpeakDjTextAsync(_audioService, _djService, _ttsLock, script.Text,
                    () => IsDisposed, token, () => Volatile.Write(ref speaking, 1)).ConfigureAwait(false);
            }
        }

        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "Station opening announcement failed");
        }
    }

    /// <summary>供 AudioService 电台模式手动/自动 Next 回调拉取下一首推荐曲。</summary>
    public async Task<Track?> GetNextTrackAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed)
            return null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
        var token = linkedCts.Token;

        await _advanceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsDisposed)
                return null;

            await DjTtsInterop.StopTtsWithoutBlockingUiAsync(_audioService, token).ConfigureAwait(false);
            var current = _audioService.CurrentTrack;
            var request = BuildRecommendationRequest(current, null);
            var recommended = await RequestRecommendedTrackAsync(request, token).ConfigureAwait(false);
            if (IsDisposed || !TrackComparer.IsSameTrack(_audioService.CurrentTrack, current))
                return null;

            if (recommended != null)
            {
                recommended = ResolveExistingTrack?.Invoke(recommended) ?? recommended;
                TriggerPrefetchIfLow(recommended);
            }

            return IsDisposed ? null : recommended;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || IsDisposed)
        {
            return null;
        }
        finally
        {
            _advanceGate.Release();
        }
    }

    /// <summary>电台模式低水位后台预编排。</summary>
    public void TriggerPrefetchIfLow(Track? currentOverride = null)
    {
        if (IsDisposed || _lifetimeCts.IsCancellationRequested)
            return;
        if (!string.Equals(_audioService.RepeatMode, "radio", StringComparison.OrdinalIgnoreCase))
            return;

        var current = currentOverride ?? _audioService.CurrentTrack;
        if (current == null || current.IsLiveStream || current.IsPodcastEpisode ||
            LegacyMusicData.IsUnavailable(current.SourceId))
            return;
        if (_audioService.HasRestoredPlayback && !_audioService.IsPlaying)
            return;

        if (!TryBuildLowWatermarkPrefetchExclusions(_audioService, out var upcomingQueueTracks))
            return;

        var request = BuildRecommendationRequest(current, upcomingQueueTracks);
        _ = RunPrefetchAsync(request);
    }

    /// <summary>串行播报一段 DJ 文本。</summary>
    public Task SpeakDjTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
            return Task.CompletedTask;

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
        return SpeakAndDisposeCtsAsync(text, linkedCts);
    }

    private async Task SpeakAndDisposeCtsAsync(string text, CancellationTokenSource linkedCts)
    {
        using (linkedCts)
        {
            await SpeakDjTextAsync(_audioService, _djService, _ttsLock, text, () => IsDisposed, linkedCts.Token)
                .ConfigureAwait(false);
        }
    }

    private void OnRadioTrackEnded(Track track, int generation)
    {
        var interruption = _audioService.RadioAdvanceToken;
        _uiDispatcher.Post(() => _ = HandleAutoRadioTrackEndedAsync(track, generation, interruption));
    }

    internal async Task HandleAutoRadioTrackEndedAsync(Track current, int generation, CancellationToken? interruption = null)
    {
        using var advance = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCts.Token, interruption ?? _audioService.RadioAdvanceToken);
        var token = advance.Token;
        if (token.IsCancellationRequested || IsDisposed || !_audioService.IsRadioAdvanceCurrent(generation))
            return;

        if (_sleepTimerService.CheckAndConsumeEndOfTrack())
        {
            Log.Information("Sleep timer: stopped playback after track ended");
            return;
        }

        if (Interlocked.Exchange(ref _autoRadioAdvancing, 1) == 1)
            return;

        if (!string.Equals(_audioService.RepeatMode, "radio", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Exchange(ref _autoRadioAdvancing, 0);
            return;
        }

        try
        {
            await _advanceGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (IsDisposed || !_audioService.IsRadioAdvanceCurrent(generation))
                    return;

                _transitionsSinceLastSpeech++;
                await DjTtsInterop.StopTtsWithoutBlockingUiAsync(_audioService, token).ConfigureAwait(false);

                var request = BuildRecommendationRequest(current, null);
                var next = await RequestRecommendedTrackAsync(request, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (next == null)
                    next = PickPlaylistRotationFallback(current);

                if (IsDisposed || !_audioService.IsRadioAdvanceCurrent(generation))
                    return;

                if (next == null)
                {
                    _audioService.TryAdvanceRadio(null, generation);
                    return;
                }

                next = ResolveExistingTrack?.Invoke(next) ?? next;

                if (ShouldSpeakFor(stationOpening: false))
                {
                    var script = await GenerateTrackIntroductionAsync(current, next, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(script.Text) && !IsDisposed && _audioService.IsRadioAdvanceCurrent(generation))
                    {
                        MarkTransitionSpoken();
                        DjLineGenerated?.Invoke(script.Text);
                        await SpeakDjTextAsync(_audioService, _djService, _ttsLock, script.Text,
                            () => IsDisposed, token, stopOnCancellation: true)
                            .ConfigureAwait(false);
                    }
                }

                if (!token.IsCancellationRequested && !IsDisposed && _audioService.TryAdvanceRadio(next, generation))
                    TriggerPrefetchIfLow();
            }
            finally
            {
                _advanceGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || IsDisposed)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Headless radio auto continuation failed");
        }
        finally
        {
            Interlocked.Exchange(ref _autoRadioAdvancing, 0);
        }
    }

    private bool ShouldSpeakFor(bool stationOpening)
    {
        var sceneMode = _sceneModeService?.CurrentMode ?? RadioSceneMode.Default;
        var isSleepMode = _sceneModeService?.IsSleepMode ?? _sleepTimerService.IsActive;
        return ShouldSpeakTransition(
            stationOpening,
            _transitionsSinceLastSpeech,
            _lastSpokenTimeBand,
            DJService.GetTimeBand(_clock().Hour),
            isSleepMode: isSleepMode,
            remainingTime: _sleepTimerService.RemainingTime,
            targetDuration: _sleepTimerService.TargetDuration,
            sceneMode: sceneMode,
            transitionInterval: TransitionInterval);
    }

    private void MarkTransitionSpoken()
    {
        _transitionsSinceLastSpeech = 0;
        _lastSpokenTimeBand = DJService.GetTimeBand(_clock().Hour);
    }

    private Track? PickPlaylistRotationFallback(Track current)
    {
        var list = _audioService.Playlist;
        if (list.Count == 0)
            return null;

        for (var i = 0; i < list.Count; i++)
        {
            if (TrackComparer.IsSameTrack(list[i], current))
                return list[(i + 1) % list.Count];
        }

        return list[0];
    }

    private RecommendationRequest BuildRecommendationRequest(Track? current, IReadOnlyList<Track>? additionalExcluded)
    {
        if (RecommendationRequestFactory != null)
            return RecommendationRequestFactory(current, additionalExcluded);

        var excluded = new List<Track>();
        if (current != null)
            excluded.Add(current);
        if (additionalExcluded != null)
            excluded.AddRange(additionalExcluded);

        return new RecommendationRequest
        {
            UserIntentKey = RecommendationIntentKeys.ContinueStation,
            CurrentTrack = current,
            Playlist = _audioService.Playlist,
            RecentlyPlayed = _recommendationService.RecentlyPlayed,
            ExcludedTracks = excluded
        };
    }

    private Task<RadioProgram> CreateProgramCoreAsync(RecommendationRequest request, CancellationToken cancellationToken)
        => _recommendationService is RecommendationService svc
            ? svc.CreateOpeningProgramAsync(request, cancellationToken)
            : _recommendationService.CreateProgramAsync(request).WaitAsync(cancellationToken);

    private Task<Track?> RequestRecommendedTrackAsync(RecommendationRequest request, CancellationToken cancellationToken)
        => _recommendationService is RecommendationService svc
            ? svc.GetNextTrackAsync(request, cancellationToken)
            : _recommendationService.GetNextTrackAsync(request).WaitAsync(cancellationToken);

    private Task<DJScript> GenerateTrackIntroductionAsync(Track? current, Track next, CancellationToken cancellationToken, string? theme = null)
        => _djService is DJService dj
            ? dj.GenerateTrackIntroductionAsync(current, next, cancellationToken,
                theme ?? RecommendationService.TransitionTheme(_recommendationService.CurrentProgram, next))
            : _djService.GenerateTrackIntroductionAsync(current, next).WaitAsync(cancellationToken);

    private async Task RunPrefetchAsync(RecommendationRequest request)
    {
        try
        {
            var task = _recommendationService.PrefetchNextProgramIfLowAsync(request, _lifetimeCts.Token);
            if (task != null)
                await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested || IsDisposed)
        {
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Radio background program prefetch ignored after error");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCts.Cancel();
        _subscriptions.Dispose();
        _audioService.RadioTrackEnded -= OnRadioTrackEnded;
        if (Volatile.Read(ref _started) != 0)
        {
            _audioService.SetNextCallback(null);
            _audioService.SetBeforeAutoAdvanceCallback(null);
        }
    }
}
