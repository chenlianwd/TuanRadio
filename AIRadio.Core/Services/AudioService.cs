using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;
using PlaybackState = AIRadio.Desktop.Models.PlaybackState;

namespace AIRadio.Desktop.Services;

public sealed record TrackUrlResolution(
    string Url,
    string? SourceId,
    IReadOnlyDictionary<string, string>? ProviderMetadata = null,
    string? Codec = null,
    int? BitrateKbps = null,
    bool IsPreview = false,
    AIRadio.Desktop.Services.Music.PlaybackHeaders? Headers = null)
{
    internal Music.PluginGrant? PluginGrant { get; init; }
}

/// <summary>LibVLC 解析得到的实际播放轨道技术信息；采集尽力而为，任何字段可为空。</summary>
public sealed record TrackMediaInfo(
    string TrackId,
    string? Codec,
    int? BitrateKbps = null,
    int? SampleRateHz = null,
    int? Channels = null);

public partial class AudioService : IAudioService, IDisposable
{
    private static Func<IRadioSoundFxService?, (IPlaybackEngine Engine, ITtsOutput TtsOutput, IRadioSoundFxService SoundFx, ISpectrumSource Spectrum)>? _defaultPlatformBackendFactory;

    private readonly IPlaybackEngine _engine;
    private readonly ITtsOutput _ttsOutput;
    private readonly IRadioSoundFxService _soundFxService;
    private readonly ISpectrumSource _spectrumSource;
    private readonly Subject<float[]> _spectrumSubject = new();
    private readonly Subject<Track?> _trackChangedSubject = new();
    private readonly Subject<PlaybackState> _stateChangedSubject = new();
    private readonly Subject<TimeSpan> _positionChangedSubject = new();
    private readonly Subject<Track?> _trackEndedSubject = new();
    private readonly Subject<Track?> _naturalTrackCompletedSubject = new();
    private readonly Subject<string> _ttsErrorSubject = new();
    private readonly Subject<PlaybackRecoveryNotice> _playbackRecoverySubject = new();
    private readonly Subject<TrackMediaInfo> _trackMediaInfoSubject = new();
    private readonly Subject<string?> _liveMetadataSubject = new();
    private readonly Subject<float> _playbackRateSubject = new();
    private readonly Subject<bool> _nextAdvancePendingSubject = new();
    private int _nextAdvancePending;
    private CancellationTokenSource? _activeNextCallbackCts;
    private CancellationTokenSource? _radioAdvanceCts;
    private float _podcastPlaybackRate = 1.0f;
    private float _effectivePlaybackRate = 1.0f;
    private readonly AutomaticSkipGuard _automaticSkipGuard = new();
    private readonly List<Track> _playlist = new();
    // UI 线程（增删/清空）与后台续播线程（NextAsync 追加）并发访问 _playlist/_currentIndex，
    // 无同步的检查-使用间隙会抛越界异常
    private readonly object _playlistGate = new();
    private readonly object _contextGate = new();
    private readonly object _playbackIntentGate = new();
    private sealed class PlaybackQueueEntry(Track track)
    {
        public Track Track { get; } = track;
    }

    private readonly List<PlaybackQueueEntry> _playbackQueue = new();
    private readonly HashSet<Track> _transientContextTracks = new();
    private int _playbackQueueIndex = -1;
    private string _playbackContextName = string.Empty;
    private long _playbackIntentVersion;
    private long _trackSelectionVersion;
    private int _currentIndex = -1;
    private volatile bool _shuffle;
    private string _repeatMode = "radio";
    // 关闭循环 + 随机的本轮已播集合（引用相等，持 _playlistGate 读写）：
    // 未播尽不重复、播尽即停；切循环/随机、手动选歌、重载歌单时清空
    private readonly HashSet<Track> _sequentialShufflePlayed = new();
    // 随机播放按队列项记录已播状态，重复入列的同一曲目各有独立位置（持 _contextGate 读写）。
    private readonly HashSet<PlaybackQueueEntry> _contextShufflePlayed = new();
    // 切换随机或循环会重置本轮已播记录，队列未换时仍可沿实际播放历史回退。
    private readonly LinkedList<PlaybackQueueEntry> _contextPlaybackHistory = new();
    // 通过 PlayNextInQueue（+1）紧贴当前曲之后插入的待优先播曲目数（持 _contextGate 读写）：
    // 即使开启随机，用户显式插播的下一首也必须先按插入顺序兑现，再恢复随机抽取
    private int _playNextPendingCount;
    private Func<Track?, bool>? _beforeAutoAdvanceCallback;
    private string _speechMixMode = "duck";
    private volatile bool _resumeAfterTts;
    private int _ttsPausedRequest;
    private bool _ttsWasPlayingWhenMusicPaused;
    private readonly object _ttsStateGate = new();
    private int _ttsSessionId;
    private readonly System.Threading.Timer _positionTimer;
    private long _lastPositionMs;
    private int _positionCallbackActive;
    private int _positionOverlapWarningLogged;
    private long _trackStartedAtMs;
    private int _earlyEndRetryCount;
    private int _playbackErrorRetryCount;
    // 恢复总预算截止时刻（TickCount64）；0 表示当前曲目尚未进入恢复流程
    private long _recoveryDeadlineMs;
    private long _recoveryPositionMs;
    // 恢复后的播放开始时刻；稳定播放达到阈值后，下一次独立故障才获得新预算
    private long _recoveryPlaybackStartedAtMs;
    private int _playRequestId;
    private int _recoveryScheduled;
    internal sealed record RetrySnapshot(int Generation, bool ChangedSource, long? ResumeMs);
    private RetrySnapshot? _lastRetry;
    internal RetrySnapshot? LastRetry => Volatile.Read(ref _lastRetry) is { } retry &&
        retry.Generation == Volatile.Read(ref _playRequestId) && CurrentTrack != null ? retry : null;
    private int _disposed;
    private readonly Random _rng = new();
    private PlaybackState _currentState = PlaybackState.Stopped;
    private readonly IDisposable _ttsDuckSub;
    private readonly IDisposable _ttsPauseSub;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _nativeCallbackGate = new();
    private readonly object _playerOperationGate = new();
    private readonly SemaphoreSlim _nextGate = new(1, 1);
    // -1=无待补跑；>=0 为"持门期间有新切歌请求"置位时的 _playRequestId 快照
    private int _nextRequestedWhileGateHeld = -1;
    private readonly object _ttsOperationGate = new();
    private readonly ManualResetEventSlim _nativeCallbacksDrained = new(initialState: true);
    private int _activeNativeCallbacks;
    private int _nativeCleanupStarted;
    private int _managedCleanupCompleted;
    private readonly object _volumeGate = new();
    private int _pendingPlayerVolume = -1;
    private bool _volumeDrainRunning;
    private Task? _shutdownTtsCleanupTask;

    // Crossfade
    private float _userVolume = 0.8f;
    private const double CrossfadeSeconds = 2.0;
    private const float TtsDuckVolumeRatio = 0.35f;
    private const float VoiceCaptureDuckVolumeRatio = 0.12f;
    private volatile bool _isVoiceCaptureActive;
    private static readonly TimeSpan PlaybackCallbackReleaseDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan UrlRefreshTimeout = TimeSpan.FromSeconds(8);
    // 后台预刷新新鲜度窗口：刚解析的 URL（首播 ToTrack(result) 或刷新回写）无需再同源解析，
    // 省一次后台 CDN 请求与 forceRefresh 缓存逐出；窗口远小于 CDN 签名 URL 常见有效期。
    // 回退结果保守地不标记新鲜（ToTrack 重载），仍由后台刷新对实际生效源再校验一次
    private static readonly TimeSpan FreshResolveSkipWindow = TimeSpan.FromMinutes(2);
    // 收缩点：若诊断显示在线采集与音源风控/播放故障相关，置 false 后仅本地文件采集，声明值兜底
    private const bool CollectMediaInfoForOnlineTracks = true;
    // 0.4：单曲恢复总预算（刷新当前源 + 替代源共享）；到期后明确进入下一首，
    // 避免"内层每步 8s、多步叠加"突破 12s 的整体恢复门禁
    private static readonly TimeSpan RecoveryTotalBudget = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RecoverySuccessStability = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NativeCleanupTimeout = TimeSpan.FromSeconds(2);
    // 推荐链路（LLM+多源搜索）挂起时的硬超时兜底，避免 _nextGate 被长期占用导致电台静默停播
    private static readonly TimeSpan NextCallbackTimeout = TimeSpan.FromSeconds(60);
    private bool _isFading;
    private readonly System.Threading.Timer _fadeTimer;
    private Func<CancellationToken, Task<Track?>>? _nextCallback;

    public IReadOnlyList<Track> PlaybackQueue
    {
        get { lock (_contextGate) return _playbackQueue.Select(entry => entry.Track).ToArray(); }
    }

    internal int PlaybackQueueCount
    {
        get { lock (_contextGate) return _playbackQueue.Count; }
    }

    public int PlaybackQueueIndex
    {
        get { lock (_contextGate) return _playbackQueueIndex; }
    }

    public string PlaybackContextName
    {
        get { lock (_contextGate) return _playbackContextName; }
    }

    public bool TryGetRemainingPlaybackContextTracks(out IReadOnlyList<Track> remaining)
    {
        lock (_contextGate)
        {
            if (_playbackQueue.Count == 0 || _playbackQueueIndex < 0 || _playbackQueueIndex >= _playbackQueue.Count)
            {
                remaining = Array.Empty<Track>();
                return true;
            }

            if (_shuffle && _repeatMode != "list")
            {
                var unplayed = new List<Track>(_playbackQueue.Count);
                for (var i = 0; i < _playbackQueue.Count; i++)
                {
                    if (i != _playbackQueueIndex && !_contextShufflePlayed.Contains(_playbackQueue[i]))
                        unplayed.Add(_playbackQueue[i].Track);
                }
                remaining = unplayed;
                return true;
            }

            var remainingCount = _playbackQueue.Count - 1 - _playbackQueueIndex;
            if (remainingCount <= 0)
            {
                remaining = Array.Empty<Track>();
                return true;
            }

            var sequential = new List<Track>(remainingCount);
            for (var i = _playbackQueueIndex + 1; i < _playbackQueue.Count; i++)
                sequential.Add(_playbackQueue[i].Track);
            remaining = sequential;
            return true;
        }
    }

    internal enum EarlyEndRecoveryAction
    {
        RefreshCurrentSource,
        TryAlternativeSource,
        Advance
    }

    public bool IsPlaying => !IsDisposed && _currentState == PlaybackState.Playing;
    public TimeSpan CurrentPosition => IsDisposed
        ? TimeSpan.Zero
        : TimeSpan.FromMilliseconds(GetLastKnownPositionMs());
    public TimeSpan Duration => IsDisposed ? TimeSpan.Zero : CurrentTrack?.Duration ?? TimeSpan.Zero;
    public float Volume
    {
        get => _userVolume;
        set
        {
            _userVolume = Math.Clamp(value, 0f, 1f);
            if (IsDisposed)
                return;

            // TTS 播报或录音期间调整音量不打破 duck 电平，恢复全音量由对应结束路径负责
            if (!_isFading)
                QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio() * 100));

            _ttsOutput.SetVolume(_userVolume);
            _soundFxService.Volume = _userVolume;
        }
    }

    public Track? CurrentTrack
    {
        get
        {
            lock (_playlistGate)
            {
                return _currentIndex >= 0 && _currentIndex < _playlist.Count ? _playlist[_currentIndex] : null;
            }
        }
    }

    public IReadOnlyList<Track> Playlist
    {
        get
        {
            // 返回快照：直接暴露 live 列表会让 UI 枚举与后台 AddTracks 交错
            lock (_playlistGate)
            {
                return _playlist.ToArray();
            }
        }
    }
    public bool IsShuffled => _shuffle;
    public string RepeatMode => _repeatMode;
    public float PlaybackRate => Volatile.Read(ref _effectivePlaybackRate);
    public float PodcastPlaybackRate => Volatile.Read(ref _podcastPlaybackRate);

    public IObservable<float[]> SpectrumData => _spectrumSubject.AsObservable();
    public IObservable<Track?> TrackChanged => _trackChangedSubject.AsObservable();
    public IObservable<PlaybackState> StateChanged => _stateChangedSubject.AsObservable();
    public IObservable<TimeSpan> PositionChanged => _positionChangedSubject.AsObservable();
    public IObservable<Track?> TrackEnded => _trackEndedSubject.AsObservable();
    internal event Action<Track, int>? RadioTrackEnded;
    /// <summary>
    /// 播放队列的内容被改动（加入或清空，含播完耗尽后的清空）。在持锁的同步段内发出，订阅方只做非阻塞通知。
    /// </summary>
    internal event Action? PlaybackQueueChanged;
    public IObservable<Track?> NaturalTrackCompleted => _naturalTrackCompletedSubject.AsObservable();
    public IObservable<PlaybackRecoveryNotice> PlaybackRecoveryNotices => _playbackRecoverySubject.AsObservable();
    public IObservable<TrackMediaInfo> TrackMediaInfo => _trackMediaInfoSubject.AsObservable();
    public IObservable<string?> LiveMetadataChanged => _liveMetadataSubject.AsObservable();
    public IObservable<float> PlaybackRateChanged => _playbackRateSubject.AsObservable();
    public IObservable<bool> NextAdvancePending => _nextAdvancePendingSubject.AsObservable();
    public IObservable<bool> TtsStateChanged => _ttsStateSubject.AsObservable();
    public IObservable<string> TtsError => _ttsErrorSubject.AsObservable();

    /// <summary>TTS 播放链实时峰值（0..1，WaveOutEvent 播放线程触发，仅轻量计算）。</summary>
    public event Action<float>? TtsLevelChanged;

    public void SetUrlResolver(Func<string, Task<string?>> resolver)
    {
        if (!IsDisposed)
            _urlResolver = resolver;
    }

    public void SetSpeechMixMode(string mode)
    {
        if (!IsDisposed)
            _speechMixMode = mode == "pause" ? "pause" : "duck";
    }

    public void SetVoiceCaptureActive(bool active)
    {
        if (IsDisposed || _isVoiceCaptureActive == active)
            return;

        _isVoiceCaptureActive = active;
        if (!_isFading)
            QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio() * 100));
    }

    private float GetEffectiveVolumeRatio(bool speechStarting = false)
    {
        var duck = _isVoiceCaptureActive ? VoiceCaptureDuckVolumeRatio :
            (speechStarting || IsTtsPlaybackActive) && _speechMixMode != "pause" ? TtsDuckVolumeRatio : 1.0f;
        return duck * (_levelVolume ? _trackGain : 1) * _endingRatio;
    }

    public bool IsRadioSoundFxEnabled
    {
        get => _soundFxService.IsEnabled;
        set => _soundFxService.IsEnabled = value;
    }

    public void PlayRadioSoundFx(RadioFxKind kind)
    {
        if (IsDisposed)
            return;
        _soundFxService.PlayFx(kind);
    }

    /// <summary>注册平台默认音频后端工厂（桌面宿主模块初始化时调用）。</summary>
    internal static void RegisterDefaultPlatformBackend(
        Func<IRadioSoundFxService?, (IPlaybackEngine Engine, ITtsOutput TtsOutput, IRadioSoundFxService SoundFx, ISpectrumSource Spectrum)> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Volatile.Write(ref _defaultPlatformBackendFactory, factory);
    }

    private static (IPlaybackEngine Engine, ITtsOutput TtsOutput, IRadioSoundFxService SoundFx, ISpectrumSource Spectrum)
        CreateDefaultBackend(IRadioSoundFxService? soundFxService)
    {
        var factory = Volatile.Read(ref _defaultPlatformBackendFactory);
        if (factory != null)
            return factory(soundFxService);

        return (
            new NullPlaybackEngine(),
            new NullTtsOutput(),
            soundFxService ?? new NullRadioSoundFxService(),
            new NullSpectrumSource());
    }

    public AudioService(IRadioSoundFxService? soundFxService = null)
        : this(CreateDefaultBackend(soundFxService))
    {
    }

    private AudioService((IPlaybackEngine Engine, ITtsOutput TtsOutput, IRadioSoundFxService SoundFx, ISpectrumSource Spectrum) backend)
        : this(backend.Engine, backend.TtsOutput, backend.SoundFx, backend.Spectrum)
    {
    }

    public AudioService(
        IPlaybackEngine playbackEngine,
        ITtsOutput ttsOutput,
        IRadioSoundFxService? soundFxService = null,
        ISpectrumSource? spectrumSource = null)
    {
        _engine = playbackEngine ?? throw new ArgumentNullException(nameof(playbackEngine));
        _ttsOutput = ttsOutput ?? throw new ArgumentNullException(nameof(ttsOutput));
        _soundFxService = soundFxService ?? new NullRadioSoundFxService();
        _spectrumSource = spectrumSource ?? new NullSpectrumSource();
        _soundFxService.Volume = _userVolume;

        _engine.Playing += OnEnginePlaying;
        _engine.Paused += OnEnginePaused;
        _engine.Stopped += OnEngineStopped;
        _engine.EncounteredError += OnEngineEncounteredError;
        _engine.EndReached += OnEngineEndReached;
        _engine.LiveMetadataChanged += OnEngineLiveMetadataChanged;
        _engine.MediaInfoParsed += OnEngineMediaInfoParsed;

        _ttsOutput.LevelChanged += OnTtsOutputLevelChanged;
        _ttsOutput.PlaybackStopped += OnTtsOutputPlaybackStopped;

        // 优先使用平台频谱源；仅在播放态启用视觉兜底，避免频谱区域冻结在最小高度。
        _spectrumSource.SetPlaybackActiveProvider(() => _currentState == PlaybackState.Playing);
        if (_spectrumSource is IOutputResumeMonitor monitor)
            monitor.PrepareRecovery = PrepareOutputRecovery;
        _spectrumSource.SpectrumReady += OnSpectrumReady;
        _spectrumSource.Start();

        // Duck main player volume when TTS is speaking
        _ttsDuckSub = _ttsStateSubject.Subscribe(ttsPlaying =>
        {
            if (IsDisposed)
                return;

            if (ttsPlaying)
            {
                if (_speechMixMode == "pause" && (_currentState == PlaybackState.Playing || _resumeAfterTts))
                {
                    var shouldPauseMusic = _currentState == PlaybackState.Playing;
                    if (shouldPauseMusic) _ttsPausedRequest = Volatile.Read(ref _playRequestId);
                    _resumeAfterTts = true;
                    if (shouldPauseMusic)
                        TryPlayerOperation(() => _engine.Pause());
                }
                else
                {
                    _resumeAfterTts = false;
                    // 开始通知先于语音设备启动，此时 IsPlaying 还未更新。
                    QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio(speechStarting: true) * 100));
                }
            }
            else
            {
                if (_speechMixMode == "pause" && _resumeAfterTts)
                {
                    var pausedRequest = _ttsPausedRequest;
                    _resumeAfterTts = false;
                    TryPlayerOperation(() =>
                    {
                        // 切歌或停止后，迟到的播报结束通知不能启动新一轮播放。
                        if (pausedRequest == Volatile.Read(ref _playRequestId) &&
                            _currentState is PlaybackState.Playing or PlaybackState.Paused)
                            _engine.Play();
                    });
                }

                if (!_isFading)
                    QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio() * 100));
            }
        });

        _fadeTimer = new System.Threading.Timer(_ => DoFadeStep(), null, Timeout.Infinite, Timeout.Infinite);
        _positionTimer = new System.Threading.Timer(_ => EmitPosition(), null, 500, 500);

        // Pause TTS when music is paused, resume when music plays
        _ttsPauseSub = _stateChangedSubject.Subscribe(state =>
        {
            if (IsDisposed)
                return;

            if (state == PlaybackState.Paused)
            {
                // pause 串场模式下音乐暂停由 TTS 自己发起（先 OnNext(true) 再开播语音），
                // 引擎 Paused 事件晚于 TTS 启动到达；此时反手暂停 TTS 会让两者
                // 互相等待对方恢复（音乐等 tts=false，TTS 等音乐 Playing），双双卡死。
                if (_resumeAfterTts)
                    return;

                bool shouldPause;
                lock (_ttsStateGate)
                {
                    _ttsWasPlayingWhenMusicPaused = _ttsOutput.IsPlaying;
                    shouldPause = _ttsWasPlayingWhenMusicPaused;
                }

                if (shouldPause)
                {
                    _ttsOutput.Pause();
                }
            }
            else if (state == PlaybackState.Playing)
            {
                bool shouldResume;
                lock (_ttsStateGate)
                {
                    shouldResume = _ttsWasPlayingWhenMusicPaused;
                    _ttsWasPlayingWhenMusicPaused = false;
                }

                if (shouldResume)
                    _ttsOutput.Resume();
            }
        });
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private bool IsTtsPlaybackActive => _ttsOutput.IsPlaying;

    private bool IsStaleGeneration(int generation)
        => generation != 0 && generation != Volatile.Read(ref _playRequestId);

    private long GetLastKnownPositionMs() => Math.Max(0, Interlocked.Read(ref _lastPositionMs));

    private void QueuePlayerVolume(int volume)
    {
        if (IsDisposed)
            return;

        var shouldStartDrain = false;
        lock (_volumeGate)
        {
            if (IsDisposed)
                return;

            _pendingPlayerVolume = Math.Clamp(volume, 0, 100);
            if (_volumeDrainRunning)
                Monitor.Pulse(_volumeGate);
            else
            {
                _volumeDrainRunning = true;
                shouldStartDrain = true;
            }
        }

        if (shouldStartDrain)
        {
            _ = Task.Factory.StartNew(
                DrainPlayerVolume,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    private void DrainPlayerVolume()
    {
        while (true)
        {
            int volume;
            lock (_volumeGate)
            {
                // 淡入和压低音量会连续下发多次更新。短暂复用同一个后台线程，
                // 空闲后退出，避免每个音量步进都创建一组线程和系统句柄。
                if (!IsDisposed && _pendingPlayerVolume < 0)
                    Monitor.Wait(_volumeGate, TimeSpan.FromSeconds(2));
                if (IsDisposed || _pendingPlayerVolume < 0)
                {
                    _pendingPlayerVolume = -1;
                    _volumeDrainRunning = false;
                    return;
                }

                volume = _pendingPlayerVolume;
                _pendingPlayerVolume = -1;
            }

            if (!TryEnterNativeCallback())
                continue;

            try
            {
                // 音量请求在专用后台线程串行执行；即使底层播放引擎调用异常或变慢，
                // 也不会把 UI 线程和定时器线程一起拖住。
                lock (_playerOperationGate)
                {
                    if (!IsDisposed)
                        _engine.SetVolume(volume);
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                    Log.Debug(ex, "LibVLC volume update failed");
            }
            finally
            {
                ExitNativeCallback();
            }
        }
    }

    private bool TryEnterNativeCallback()
    {
        lock (_nativeCallbackGate)
        {
            if (IsDisposed || Volatile.Read(ref _nativeCleanupStarted) != 0)
                return false;

            if (_activeNativeCallbacks++ == 0)
                _nativeCallbacksDrained.Reset();

            return true;
        }
    }

    private void ExitNativeCallback()
    {
        lock (_nativeCallbackGate)
        {
            if (_activeNativeCallbacks <= 0)
                return;

            _activeNativeCallbacks--;
            if (_activeNativeCallbacks == 0)
                _nativeCallbacksDrained.Set();
        }
    }

    private bool TryPlayerOperation(Action operation)
    {
        if (!TryEnterNativeCallback())
            return false;

        try
        {
            lock (_playerOperationGate)
            {
                if (IsDisposed)
                    return false;

                operation();
                return true;
            }
        }
        finally
        {
            ExitNativeCallback();
        }
    }

    private void BeginNativeCleanup()
    {
        lock (_nativeCallbackGate)
        {
            Volatile.Write(ref _nativeCleanupStarted, 1);
            if (_activeNativeCallbacks == 0)
                _nativeCallbacksDrained.Set();
        }
    }

    private void CompleteManagedCleanup()
    {
        if (Interlocked.Exchange(ref _managedCleanupCompleted, 1) != 0)
            return;

        _fadeTimer.Dispose();
        _positionTimer.Dispose();
        _spectrumSubject.Dispose();
        _trackChangedSubject.Dispose();
        _stateChangedSubject.Dispose();
        _positionChangedSubject.Dispose();
        _trackEndedSubject.Dispose();
        _naturalTrackCompletedSubject.Dispose();
        _playbackRecoverySubject.Dispose();
        _trackMediaInfoSubject.Dispose();
        _liveMetadataSubject.Dispose();
        _playbackRateSubject.Dispose();
        _nextAdvancePendingSubject.Dispose();
        _ttsStateSubject.Dispose();
        _ttsErrorSubject.Dispose();
        // 不释放 _lifetimeCts：后台延迟任务（重试/续播/旧 Media 释放）在 IsDisposed 检查
        // 之后才读 Token，释放 CTS 会把 ObjectDisposedException 抛进 fire-and-forget 任务。
        // 普通 CTS 不含定时器资源，交给 finalizer 回收即可。
        _nativeCallbacksDrained.Dispose();
    }

    internal RecentMusicHistory? RecentMusic { get; init; }
    private int _lastRecordedGeneration = int.MinValue;
    private int _startedGeneration = int.MinValue;
    internal bool CurrentRequestStarted => IsPlaying &&
        Volatile.Read(ref _startedGeneration) == Volatile.Read(ref _playRequestId);
    internal long PlaybackIntent => Volatile.Read(ref _playbackIntentVersion);

    private void OnEnginePlaying(int generation)
    {
        if (IsDisposed || IsStaleGeneration(generation))
            return;

        var activeGeneration = Volatile.Read(ref _playRequestId);
        if (RecentMusic is { } history && CurrentTrack is { } played &&
            (generation == 0 || generation == activeGeneration) && !IsStaleGeneration(activeGeneration) &&
            Interlocked.Exchange(ref _lastRecordedGeneration, activeGeneration) != activeGeneration)
            history.Record(played);

        if (Volatile.Read(ref _sessionStart) is { } saved && ReferenceEquals(CurrentTrack, saved.Track))
            Interlocked.CompareExchange(ref _sessionStart, null, saved);
        Volatile.Write(ref _startedGeneration, activeGeneration);
        SetState(PlaybackState.Playing);
        MarkRecoveryPlaybackStarted();
        var requestId = Volatile.Read(ref _playRequestId);
        var targetRate = Volatile.Read(ref _effectivePlaybackRate);
        // 严禁在底层引擎事件回调线程同步调用 SetRate，改为后台安全补设确保网络流起播后维持目标倍速。
        // 核对与写入放在同一把播放锁里：切歌恰好插在两步之间时，上一首的倍速会落到新一首上
        ThreadPool.QueueUserWorkItem(_ =>
        {
            TryPlayerOperation(() =>
            {
                if (requestId != Volatile.Read(ref _playRequestId))
                    return;
                var latestRate = Volatile.Read(ref _effectivePlaybackRate);
                if (Math.Abs(latestRate - targetRate) > 0.001f)
                    targetRate = latestRate;
                _engine.SetRate(targetRate);
            });
        });
    }

    private void OnEnginePaused(int generation)
    {
        if (IsDisposed || IsStaleGeneration(generation))
            return;
        SetState(PlaybackState.Paused);
    }

    private void OnEngineStopped(int generation)
    {
        if (IsDisposed || IsStaleGeneration(generation))
            return;
        SetState(PlaybackState.Stopped);
    }

    private void OnEngineLiveMetadataChanged(int generation, string metadata)
    {
        if (IsDisposed || IsStaleGeneration(generation))
            return;
        _liveMetadataSubject.OnNext(metadata);
    }

    private void OnEngineMediaInfoParsed(int generation, TrackMediaInfo info)
    {
        if (IsDisposed || IsStaleGeneration(generation))
            return;
        _trackMediaInfoSubject.OnNext(info);
    }

    private void OnEngineEncounteredError(int generation)
    {
        if (IsDisposed || IsStaleGeneration(generation))
            return;

        Track? track;
        int index;
        lock (_playlistGate)
        {
            // index 与 track 必须同锁快照：分开读会在并发增删时失配，
            // 把旧 index 喂给重试/推进逻辑导致守卫误判
            index = _currentIndex;
            track = index >= 0 && index < _playlist.Count ? _playlist[index] : null;
        }
        var requestId = generation != 0 ? generation : Volatile.Read(ref _playRequestId);
        Log.Warning("Playback error on track: {Track}", track?.Title);
        SetState(PlaybackState.Stopped);
        if (track == null || index < 0)
            return;

        // 与早停恢复同构的三级阶梯：刷新当前源 → 替代音源 → 推进下一首。
        // 缺少 Advance 出口时，第二次错误后既不重试也不推进，电台会静默停摆。
        EnsureRecoveryDeadline();
        if (IsRecoveryBudgetExhausted())
        {
            Log.Warning("Recovery budget exhausted after playback error on {Track}; advancing", track.Title);
            ScheduleNextTrack(requestId, "recovery budget exhausted after playback error");
            return;
        }

        var recoveryAction = GetRecoveryActionForTrack(track, _playbackErrorRetryCount);
        _playbackErrorRetryCount++;
        if (recoveryAction == EarlyEndRecoveryAction.RefreshCurrentSource)
        {
            SchedulePlaybackRetry(index, requestId, "playback error");
        }
        else if (recoveryAction == EarlyEndRecoveryAction.TryAlternativeSource)
        {
            ScheduleAlternativeSourceRetry(index, track, requestId);
        }
        else
        {
            Log.Warning("Repeated playback error on {Track}; advancing to next track", track.Title);
            ScheduleNextTrack(requestId, "repeated playback error");
        }
    }

    // 兼容既有反射测试入口（RepeatModeRemediationTests.SimulateNaturalEnd）
    private void OnPlayerEndReached(object? sender, EventArgs e)
        => OnEngineEndReached(Volatile.Read(ref _playRequestId));

    private void OnEngineEndReached(int generation)
    {
        if (IsDisposed || IsStaleGeneration(generation) || SuppressEarlyTrackEnd())
            return;

        SetState(PlaybackState.Ended);
        // 底层引擎的事件回调中不能同步 Stop/Play；延迟到回调返回后再处理续播。
        var requestId = generation != 0 ? generation : Volatile.Read(ref _playRequestId);
        long endReachedIntentVersion;
        lock (_playbackIntentGate)
        {
            endReachedIntentVersion = _playbackIntentVersion;
        }
        ScheduleAfterPlaybackCallback(requestId, () =>
        {
            // In radio mode, hand off to MainWindowViewModel's TrackEnded handler
            // to keep AudioService playlist and PlaylistVM in sync.
            if (IsDisposed)
                return;

            // 延迟窗口内版本被推进时，只有 _nextGate 被占用（NextAsync 推荐链在途、
            // 即将接管播放）才作废旧续播；仅队列类操作推进版本（PlayNextInQueue 等，
            // 当前无调用方）不接管播放，误杀会让电台模式自动续播静默停摆。
            // CurrentCount 是瞬时快照，够用于此判定
            if (!IsCurrentPlaybackIntent(endReachedIntentVersion) && _nextGate.CurrentCount == 0)
                return;

            var completedTrack = CurrentTrack;
            _naturalTrackCompletedSubject.OnNext(completedTrack);

            // 睡眠定时「播完当前曲后停止」等前置拦截：必须在单曲循环/上下文/列表循环续播前同步裁决，
            // 否则这些分支不会发射 TrackEnded，会导致停播失效。
            if (_beforeAutoAdvanceCallback?.Invoke(completedTrack) == true)
            {
                Log.Information("Auto-advance intercepted after natural completion of {Track}", completedTrack?.Title);
                return;
            }

            if (_repeatMode == "single")
            {
                if (TryReplayCurrentTrackForSingleLoop(completedTrack))
                    return;
            }
            else if (TryAdvancePlaybackContextCore(allowWrap: _repeatMode == "list", clearOnExhausted: true, out var hadContext, requestId))
            {
                return;
            }
            else if (_repeatMode == "radio")
            {
                // 电台链路可观测：自然结束经 TrackEnded 交由 VM 推荐串场（无此日志=被上下文/单曲循环旁路）
                Log.Debug("Radio track ended; handing off to auto-radio handler for {Track}", completedTrack?.Title);
                _trackEndedSubject.OnNext(completedTrack);
                if (completedTrack is not null)
                    RadioTrackEnded?.Invoke(completedTrack, requestId);
            }
            else if (_repeatMode == "list" && !hadContext)
            {
                Next();
            }
            else if (_repeatMode == "none" && !hadContext)
            {
                // 关闭循环（顺序播放）：无上下文时沿主歌单顺序播完剩余曲目，到达末尾后再自然停止，
                // 与有播放上下文时的耗尽即止语义保持一致。
                bool advanced;
                lock (_playbackIntentGate)
                {
                    advanced = TryPlayNextCanonicalTrack(allowWrap: false);
                }
                if (!advanced)
                    OnTrackEndReached();
            }
            else
            {
                OnTrackEndReached();
            }
        }, naturalEnd: true);
    }

    private void OnSpectrumReady(float[] data)
    {
        if (!IsDisposed)
            _spectrumSubject.OnNext(data);
    }

    private void SetState(PlaybackState state)
    {
        if (IsDisposed)
            return;

        _currentState = state;
        _stateChangedSubject.OnNext(state);
    }

    private void OnTrackEndReached()
    {
        if (IsDisposed)
            return;

        var now = Environment.TickCount64;
        if (now - _lastAdvanceMs < 500) return; // debounce rapid re-entry
        _lastAdvanceMs = now;

        // Notify subscribers (auto-radio handler) BEFORE repeat-mode logic
        _trackEndedSubject.OnNext(CurrentTrack);

        // 单曲循环和列表循环已在 EndReached 回调的播放上下文分支处理。
        // "radio" and "none" mode: emit TrackEnded for handler to manage.
        // Auto-radio handler fires and selects/plays the next track.
        // If no handler is active, player naturally stays at end.
    }

    public void LoadTracks(IEnumerable<Track> tracks)
        => LoadTracks(tracks, selectFirst: true);

    public void LoadTracks(IEnumerable<Track> tracks, bool selectFirst)
    {
        if (IsDisposed)
            return;

        CancelPendingPlayback();
        ResetAutomaticSkipGuard();
        ClearPlaybackContext();
        lock (_playlistGate)
        {
            _playlist.Clear();
            _transientContextTracks.Clear();
            _playlist.AddRange(tracks);
            _currentIndex = selectFirst && _playlist.Count > 0 ? 0 : -1;
            _sequentialShufflePlayed.Clear();
        }
        NotifyTrackChanged();
    }

    public void LoadFiles(IEnumerable<string> filePaths)
    {
        if (IsDisposed)
            return;

        CancelPendingPlayback();
        ResetAutomaticSkipGuard();
        ClearPlaybackContext();
        var tracks = new List<Track>();
        foreach (var path in filePaths)
        {
            tracks.Add(Track.FromFile(path));
        }
        lock (_playlistGate)
        {
            _playlist.Clear();
            _transientContextTracks.Clear();
            _playlist.AddRange(tracks);
            _currentIndex = _playlist.Count > 0 ? 0 : -1;
            _sequentialShufflePlayed.Clear();
        }
        NotifyTrackChanged();
    }

    public void AddTracks(IEnumerable<Track> tracks)
    {
        if (IsDisposed)
            return;

        var shouldNotify = false;
        lock (_playlistGate)
        {
            foreach (var track in tracks)
            {
                var transientIndex = _playlist.FindIndex(item =>
                    _transientContextTracks.Contains(item) && IsSameTrackIdentity(item, track));
                if (transientIndex >= 0)
                {
                    var transient = _playlist[transientIndex];
                    if (string.IsNullOrWhiteSpace(track.FilePath))
                        track.FilePath = transient.FilePath;
                    _playlist[transientIndex] = track;
                    _transientContextTracks.Remove(transient);
                }
                else
                {
                    _playlist.Add(track);
                }
            }
            if (_currentIndex < 0 && _playlist.Count > 0)
            {
                _currentIndex = 0;
                shouldNotify = true;
            }
        }

        if (shouldNotify)
            NotifyTrackChanged();
    }

    public void RemoveTrack(Track track)
    {
        if (IsDisposed)
            return;

        var shouldStop = false;
        lock (_playlistGate)
        {
            var index = _playlist.IndexOf(track);
            if (index < 0) return;

            _playlist.RemoveAt(index);
            _transientContextTracks.Remove(track);
            if (index < _currentIndex) _currentIndex--;
            else if (index == _currentIndex)
            {
                if (_currentIndex >= _playlist.Count) _currentIndex = _playlist.Count - 1;
                shouldStop = true;
            }
        }

        if (shouldStop)
        {
            Stop();
            ResetAutomaticSkipGuard();
            NotifyTrackChanged();
        }
    }

    public void ClearPlaylist()
    {
        if (IsDisposed)
            return;

        Stop();
        ResetAutomaticSkipGuard();
        ClearPlaybackContext();
        lock (_playlistGate)
        {
            _playlist.Clear();
            _transientContextTracks.Clear();
            _currentIndex = -1;
        }
        NotifyTrackChanged();
    }

    public void MoveTrack(int oldIndex, int newIndex)
    {
        if (IsDisposed)
            return;

        lock (_playlistGate)
        {
            // canonical 投影：主列表里非瞬态槽位的原始位置序列。上下文/队列播放的瞬态曲
            // 寄居在主列表但不在 PlaylistViewModel.Tracks 里，索引语义必须以投影坐标为准
            var canonicalSlots = new List<int>(_playlist.Count);
            for (var i = 0; i < _playlist.Count; i++)
            {
                if (!_transientContextTracks.Contains(_playlist[i]))
                    canonicalSlots.Add(i);
            }

            if (oldIndex < 0 || oldIndex >= canonicalSlots.Count ||
                newIndex < 0 || newIndex >= canonicalSlots.Count ||
                oldIndex == newIndex)
                return;

            var current = _currentIndex >= 0 && _currentIndex < _playlist.Count
                ? _playlist[_currentIndex]
                : null;

            var realOld = canonicalSlots[oldIndex];
            var track = _playlist[realOld];
            _playlist.RemoveAt(realOld);
            // 插入位 = 原目标 canonical 元素的原始终点：newIndex < oldIndex 时插在它之前、
            // newIndex > oldIndex 时（移除已使其前移一位）恰好插在它之后——两种方向统一
            // 落点均为 canonical newIndex，且瞬态曲不参与计数
            _playlist.Insert(canonicalSlots[newIndex], track);

            // 引用恢复当前索引：槽位数学在瞬态曲交错时易错，IndexOf 按引用精确回写
            if (current != null)
                _currentIndex = _playlist.IndexOf(current);
        }
    }

    internal bool CanRetryStoppedTrack => !IsDisposed && _currentState == PlaybackState.Stopped &&
        _automaticSkipGuard.IsBlocked && CurrentTrack != null;

    internal bool RetryStoppedTrack(Track expected, long intent)
    {
        lock (_playbackIntentGate)
        {
            if (intent != _playbackIntentVersion || !CanRetryStoppedTrack ||
                !ReferenceEquals(CurrentTrack, expected)) return false;
            Play();
            return true;
        }
    }

    public void Play()
    {
        if (IsDisposed)
            return;

        ResetAutomaticSkipGuard();

        if (_currentState == PlaybackState.Playing) return;
        InvalidateTrackSelection();

        if (CurrentTrack == null)
        {
            CancellationTokenSource? supersededNextCts = null;
            lock (_playbackIntentGate)
            {
                if (!TryAdvancePlaybackContextCore(allowWrap: false, clearOnExhausted: true, out _))
                {
                    Track target;
                    lock (_playlistGate)
                    {
                        var canonical = _playlist.Where(track => !_transientContextTracks.Contains(track) && !track.IsLiveStream).ToList();
                        if (canonical.Count == 0)
                            return;
                        target = canonical[_shuffle ? _rng.Next(canonical.Count) : 0];
                        _sequentialShufflePlayed.Clear();
                    }
                    ClearPlaybackContextCore();
                    PlayTrackInstance(target, isContextTrack: false);
                }
                _playbackIntentVersion++;
                supersededNextCts = DetachActiveNextCallbackUnsafe();
            }
            CancelSupersededNextCallback(supersededNextCts);
            return;
        }

        if (_currentState == PlaybackState.Paused)
        {
            TryPlayerOperation(() => _engine.Play());
        }
        else
        {
            PlayTrack(_currentIndex);
        }
    }

    public void Pause()
    {
        if (!IsDisposed)
        {
            InvalidateTrackSelection();
            _resumeAfterTts = false;
            if (HasRestoredPlayback)
                CancelPendingPlayback();
            TryPlayerOperation(() => _engine.Pause());
        }
    }

    public void Stop()
    {
        if (IsDisposed)
            return;

        CancelPendingPlayback();
        TryPlayerOperation(() => _engine.Stop());
        SetState(PlaybackState.Stopped);
    }

    public void Seek(TimeSpan position)
    {
        if (IsDisposed || CurrentTrack?.IsLiveStream == true)
            return;
        if (_currentState == PlaybackState.Playing || _currentState == PlaybackState.Paused)
        {
            var positionMs = Math.Max(0, (long)position.TotalMilliseconds);
            if (TryPlayerOperation(() => _engine.Seek(positionMs)))
            {
                SetEndingRatio(1);
                Interlocked.Exchange(ref _lastPositionMs, positionMs);
                if (CurrentTrack is { IsPodcastEpisode: true } podTrack)
                {
                    lock (podTrack.ProviderMetadata)
                    {
                        podTrack.ProviderMetadata["resume_ms"] = positionMs.ToString(CultureInfo.InvariantCulture);
                    }
                }
                if (!IsDisposed)
                    _positionChangedSubject.OnNext(TimeSpan.FromMilliseconds(positionMs));
            }
        }
    }

    public void SeekRelative(TimeSpan offset)
    {
        if (IsDisposed || CurrentTrack == null || CurrentTrack.IsLiveStream)
            return;
        if (_currentState != PlaybackState.Playing && _currentState != PlaybackState.Paused)
            return;

        var target = ComputeRelativeSeekTarget(CurrentPosition, Duration, offset);
        Seek(target);
    }

    public void SetPlaybackRate(float rate)
    {
        if (IsDisposed)
            return;

        var normalized = NormalizePlaybackRate(rate);
        Volatile.Write(ref _podcastPlaybackRate, normalized);
        var isPodcast = CurrentTrack?.IsPodcastEpisode == true;
        var target = isPodcast ? normalized : 1.0f;
        ApplyEffectivePlaybackRate(target, applyToPlayer: isPodcast);
    }

    internal static float NormalizePlaybackRate(float rate)
    {
        if (float.IsNaN(rate) || float.IsInfinity(rate) || rate <= 0f)
            return 1.0f;
        return MathF.Round(Math.Clamp(rate, 0.5f, 2.5f), 2);
    }

    internal static TimeSpan ComputeRelativeSeekTarget(TimeSpan current, TimeSpan duration, TimeSpan offset)
    {
        var raw = current + offset;
        if (raw <= TimeSpan.Zero)
            return TimeSpan.Zero;

        if (duration > TimeSpan.Zero)
        {
            var maxTarget = duration > TimeSpan.FromSeconds(1)
                ? duration - TimeSpan.FromSeconds(1)
                : duration;
            if (raw > maxTarget)
                return maxTarget;
        }

        return raw;
    }

    private void ApplyEffectivePlaybackRate(float targetRate, bool applyToPlayer)
    {
        var previous = Volatile.Read(ref _effectivePlaybackRate);
        Volatile.Write(ref _effectivePlaybackRate, targetRate);
        if (applyToPlayer)
            TryPlayerOperation(() => _engine.SetRate(targetRate));
        if (!IsDisposed && Math.Abs(previous - targetRate) > 0.001f)
            _playbackRateSubject.OnNext(targetRate);
    }

    public void Shuffle()
    {
        if (!IsDisposed)
        {
            // 维持全类统一锁序：_contextGate -> _playlistGate，避免切换随机与上下文推进并发竞态
            lock (_contextGate)
            {
                lock (_playlistGate)
                {
                    _shuffle = !_shuffle;
                    _sequentialShufflePlayed.Clear();
                }
                _contextShufflePlayed.Clear();
            }
        }
    }

    public void SetShuffle(bool shuffled)
    {
        if (!IsDisposed)
        {
            lock (_contextGate)
            {
                lock (_playlistGate)
                {
                    if (_shuffle == shuffled)
                        return;
                    _shuffle = shuffled;
                    _sequentialShufflePlayed.Clear();
                }
                _contextShufflePlayed.Clear();
            }
        }
    }

    public static string NormalizeRepeatMode(string? mode)
    {
        var normalized = mode?.Trim().ToLowerInvariant();
        return normalized is "radio" or "list" or "single" or "none" ? normalized : "radio";
    }

    public void SetRepeatMode(string mode)
    {
        if (IsDisposed)
            return;

        mode = NormalizeRepeatMode(mode);
        var previous = _repeatMode;
        _repeatMode = mode;
        if (previous == mode)
            return;

        InterruptRadioAdvance();
        Log.Information("Repeat mode changed: {Previous} -> {Mode}", previous, mode);
        lock (_contextGate)
        {
            lock (_playlistGate)
                _sequentialShufflePlayed.Clear();
            _contextShufflePlayed.Clear();
        }
        if (mode == "radio")
        {
            // 切入电台模式即由 DJ 接管后续选曲：残留的播放上下文（如歌单队列）会在
            // 曲目结束时优先于电台推荐推进，让串场/推荐静默失效
            ClearPlaybackContextCore();
            Log.Information("Radio mode engaged; playback context cleared for DJ takeover");
        }
    }

    public void SetNextCallback(Func<CancellationToken, Task<Track?>>? callback)
    {
        if (!IsDisposed)
            _nextCallback = callback;
    }

    public void SetBeforeAutoAdvanceCallback(Func<Track?, bool>? callback)
    {
        if (!IsDisposed)
            _beforeAutoAdvanceCallback = callback;
    }

    public void Next()
    {
        if (IsDisposed)
            return;
        InterruptRadioAdvance();
        InvalidateTrackSelection();

        ResetAutomaticSkipGuard();
        _ = NextAsync();
    }

    private async Task NextAsync()
    {
        if (IsDisposed)
            return;

        if (!await _nextGate.WaitAsync(0).ConfigureAwait(false))
        {
            // 推荐回调在途（持门最长约 2 分钟）时到达的切歌请求不能静默丢弃：
            // 登记"期间有新请求"及其发起时的播放请求号，持门方结束后补跑一次
            Interlocked.Exchange(ref _nextRequestedWhileGateHeld, Volatile.Read(ref _playRequestId));
            return;
        }

        try
        {
            long intentVersion;
            bool hadContext;
            lock (_playbackIntentGate)
            {
                intentVersion = ++_playbackIntentVersion;
                if (TryAdvancePlaybackContextCore(
                    allowWrap: _repeatMode == "list",
                    clearOnExhausted: _repeatMode == "radio",
                    out hadContext))
                    return;
            }

            var nextCallback = _nextCallback;
            if (_repeatMode == "radio" && nextCallback != null)
            {
                // 推荐回调不回到 UI 线程执行：网络推荐完成后避免在 Avalonia UI 线程
                // 上做 LibVLC 原生 Stop/Media/Play 同步调用。
                // 超时令牌同时传给回调与 WaitAsync：回调方贯穿令牌即可真正取消底层
                // LLM/搜索请求（不再白跑到自身预算），不贯穿则退化为只放弃等待
                SetNextAdvancePending(true);
                Track? track;
                try
                {
                    track = await InvokeNextCallbackAsync(nextCallback, intentVersion, isRetry: false)
                        .ConfigureAwait(false);

                    if (IsDisposed || !IsCurrentPlaybackIntent(intentVersion)) return;

                    if (track != null)
                    {
                        var currentSnapshot = CurrentTrack;
                        if (currentSnapshot != null && currentSnapshot.FilePath == track.FilePath)
                        {
                            var retry = await InvokeNextCallbackAsync(nextCallback, intentVersion, isRetry: true)
                                .ConfigureAwait(false);
                            if (IsDisposed || !IsCurrentPlaybackIntent(intentVersion)) return;
                            if (retry != null && retry.FilePath != track.FilePath)
                                track = retry;
                        }
                    }
                }
                finally
                {
                    SetNextAdvancePending(false);
                }

                if (IsDisposed || !IsCurrentPlaybackIntent(intentVersion)) return;

                if (track != null)
                {
                    lock (_playbackIntentGate)
                    {
                        if (IsDisposed || intentVersion != _playbackIntentVersion) return;
                        ClearPlaybackContextCore();
                        // 推荐曲以瞬态身份播放：不进主歌单不落盘（电台播过的歌由 ❤️ 显式收藏），
                        // 曲终回归电台推荐链；同曲已在歌单时 FindTrackIndex 会复用既有实例
                        PlayTrackInstance(track, isContextTrack: true);
                    }
                }
                else
                {
                    lock (_playbackIntentGate)
                    {
                        if (intentVersion != _playbackIntentVersion) return;
                        PlayNextCanonicalTrack();
                    }
                }
                return;
            }

            // 会话队列已经播放到末尾时，关闭/单曲模式不应意外跳进全局资料库。
            if (hadContext)
                return;

            lock (_playbackIntentGate)
            {
                if (intentVersion != _playbackIntentVersion) return;
                TryPlayNextCanonicalTrack(allowWrap: _repeatMode != "none");
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Next failed");
        }
        finally
        {
            _nextGate.Release();
            // 标志置位后若已发生新播放（requestId 变化）则丢弃补跑：新曲已接管，
            // 补跑会把刚开播的曲切掉（错误恢复触发的自动 Next 与慢推荐碰撞时的多跳一首）
            var requestAtFlag = Interlocked.Exchange(ref _nextRequestedWhileGateHeld, -1);
            if (!IsDisposed && requestAtFlag >= 0 && requestAtFlag == Volatile.Read(ref _playRequestId))
                _ = NextAsync();
        }
    }

    public void Previous()
    {
        if (IsDisposed)
            return;

        ResetAutomaticSkipGuard();
        CancellationTokenSource? supersededNextCts = null;
        try
        {
            lock (_playbackIntentGate)
            {
                _playbackIntentVersion++;
                _trackSelectionVersion++;
                supersededNextCts = DetachActiveNextCallbackUnsafe();
                try
                {
                    var (count, currentIndex) = SnapshotPlaylist();
                    if (count == 0) return;

                    if (GetLastKnownPositionMs() > 3000 && CurrentTrack?.IsLiveStream != true)
                    {
                        if (_currentState == PlaybackState.Playing || _currentState == PlaybackState.Paused)
                        {
                            Seek(TimeSpan.Zero);
                            return;
                        }

                        // Stopped/Ended 态下 Seek 的状态门禁不放行：退化为重播当前曲目，
                        // 保证“上一首 >3s 回开头”在这两个状态（自然播完/停止后）仍然生效。
                        // 显式重播从头开始：恢复到待机时记下的断点只留给「续播」
                        Volatile.Write(ref _sessionStart, null);
                        if (TryMovePlaybackContext(0))
                            return;

                        var currentTrack = CurrentTrack;
                        if (currentTrack != null)
                        {
                            PlayTrackInstance(currentTrack, isContextTrack: false);
                            return;
                        }
                    }

                    if (TryMovePlaybackContext(-1))
                        return;

                    PlayPreviousCanonicalTrack();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Previous failed");
                }
            }
        }
        finally
        {
            CancelSupersededNextCallback(supersededNextCts);
        }
    }

    public void PlayAtIndex(int index)
    {
        if (IsDisposed) return;
        ResetAutomaticSkipGuard();
        CancellationTokenSource? supersededNextCts;
        lock (_playbackIntentGate)
        {
            _playbackIntentVersion++;
            _trackSelectionVersion++;
            supersededNextCts = DetachActiveNextCallbackUnsafe();
            Track? target;
            lock (_playlistGate)
                target = index >= 0 && index < _playlist.Count ? _playlist[index] : null;
            if (target != null)
            {
                lock (_playlistGate)
                    _sequentialShufflePlayed.Clear();
                ClearPlaybackContextCore();
                PlayTrackInstance(target, isContextTrack: false);
            }
        }
        CancelSupersededNextCallback(supersededNextCts);
    }

    public void PlayTrack(Track track)
        => PlayTrackForRadioOrUser(track, expectedGeneration: null);

    // 自动开台只观察当前意图，不占用手动选歌。排队和插播只更新播放意图版本。
    internal readonly record struct OpeningGuard(long Selection, long Intent);

    internal OpeningGuard? CaptureOpening()
    {
        lock (_playbackIntentGate)
        {
            if (IsDisposed || CurrentTrack != null || HasRestoredPlayback) return null;
            lock (_contextGate)
                return _playbackQueue.Count == 0 ? new OpeningGuard(_trackSelectionVersion, _playbackIntentVersion) : null;
        }
    }

    internal bool TryPlayOpening(Track track, OpeningGuard guard, string? contextName)
        => contextName == null
            ? PlayTrackForRadioOrUser(track, null, guard.Selection, guard.Intent).HasValue
            : StartPlaybackContextCore([track], 0, false, contextName, guard.Selection, guard.Intent);

    internal long BeginTrackSelection()
        => BeginTrackSelection(expectedVersion: null)!.Value;

    internal long? TryBeginTrackSelection(long expectedVersion)
        => BeginTrackSelection(expectedVersion);

    private long? BeginTrackSelection(long? expectedVersion)
    {
        CancellationTokenSource? supersededNextCts;
        long selectionVersion;
        lock (_playbackIntentGate)
        {
            if (expectedVersion is { } version && (IsDisposed || version != _trackSelectionVersion))
                return null;

            selectionVersion = ++_trackSelectionVersion;
            InterruptRadioAdvance();
            _playbackIntentVersion++;
            supersededNextCts = DetachActiveNextCallbackUnsafe();
        }
        CancelSupersededNextCallback(supersededNextCts);
        return selectionVersion;
    }

    internal bool IsCurrentTrackSelection(long version)
    {
        lock (_playbackIntentGate)
            return !IsDisposed && version == _trackSelectionVersion;
    }

    internal QueueAppendGuard? TryPlayTrackSelection(Track track, long version)
        => PlayTrackForRadioOrUser(track, expectedGeneration: null, expectedSelectionVersion: version);

    private void InvalidateTrackSelection()
    {
        lock (_playbackIntentGate)
            _trackSelectionVersion++;
    }

    // 手动 Next 也要等电台编排的互斥锁，必须在进入推荐回调之前打断旧串场。
    internal CancellationToken RadioAdvanceToken
    {
        get
        {
            var token = LazyInitializer.EnsureInitialized(ref _radioAdvanceCts).Token;
            return IsDisposed || _nextGate.CurrentCount == 0 ? new CancellationToken(true) : token;
        }
    }

    private void InterruptRadioAdvance()
    {
        // 播放锁内不直接执行网络或语音的取消回调。
        var pending = Interlocked.Exchange(ref _radioAdvanceCts, null);
        if (pending != null) _ = CancelPlaybackWorkAsync(pending);
    }

    private static async Task CancelPlaybackWorkAsync(CancellationTokenSource pending)
    {
        try { await pending.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException ex) { Log.Warning(ex, "Playback cancellation callback failed"); }
    }

    internal bool IsRadioAdvanceCurrent(int generation)
        => !IsDisposed && !IsStaleGeneration(generation) && _repeatMode == "radio" && _nextGate.CurrentCount != 0;

    internal bool TryAdvanceRadio(Track? track, int generation)
        => PlayTrackForRadioOrUser(track, generation).HasValue;

    internal readonly record struct QueueAppendGuard(long IntentVersion, Track? CurrentTrack);

    private QueueAppendGuard? PlayTrackForRadioOrUser(Track? track, int? expectedGeneration,
        long? expectedSelectionVersion = null, long? expectedIntent = null)
    {
        CancellationTokenSource? supersededNextCts;
        QueueAppendGuard guard;
        lock (_playbackIntentGate)
        {
            if (IsDisposed || expectedSelectionVersion is { } version && version != _trackSelectionVersion ||
                expectedIntent is { } intent && intent != _playbackIntentVersion)
                return null;
            if (expectedGeneration is { } generation)
            {
                if (!IsRadioAdvanceCurrent(generation))
                    return null;
                if (TryAdvancePlaybackContextCore(allowWrap: false, clearOnExhausted: true, out _))
                    return new QueueAppendGuard(_playbackIntentVersion, CurrentTrack);
            }

            if (track == null)
                return null;
            ResetAutomaticSkipGuard();
            var intentVersion = ++_playbackIntentVersion;
            if (expectedGeneration is null)
                _trackSelectionVersion++;
            supersededNextCts = DetachActiveNextCallbackUnsafe();
            lock (_playlistGate)
                _sequentialShufflePlayed.Clear();
            ClearPlaybackContextCore();
            // 直播电台流不得作为常驻曲目写入主歌单：标记为瞬态，切回歌曲时自动清理
            lock (_playerOperationGate)
            {
                PlayTrackInstance(track, isContextTrack: track.IsLiveStream);
                guard = new QueueAppendGuard(intentVersion, CurrentTrack);
            }
        }
        CancelSupersededNextCallback(supersededNextCts);
        return guard;
    }

    public void StartPlaybackContext(IEnumerable<Track> tracks, int startIndex = 0, bool shuffle = false, string? contextName = null)
        => StartPlaybackContextCore(tracks, startIndex, shuffle, contextName, expectedSelectionVersion: null);

    internal bool PlayQueueSelection(IReadOnlyList<Track> queue, int index, long expectedIntent)
        => (uint)index < (uint)queue.Count &&
            StartPlaybackContextCore(queue, index, false, PlaybackContextName, null, expectedIntent);

    internal void ResumeHandoff(Track[] tracks, long positionMs, string name) =>
        StartPlaybackContextCore(tracks, 0, false, name, null, resumeMs: NormalizeSessionPosition(tracks[0], positionMs));

    private bool StartPlaybackContextCore(IEnumerable<Track> tracks, int startIndex, bool shuffle, string? contextName,
        long? expectedSelectionVersion, long? expectedIntent = null, long? resumeMs = null)
    {
        if (IsDisposed) return false;
        var items = tracks.Where(track => track != null).ToList();
        if (items.Count == 0) return false;

        startIndex = Math.Clamp(startIndex, 0, items.Count - 1);
        if (shuffle)
        {
            items = items.OrderBy(_ => _rng.Next()).ToList();
            startIndex = 0;
        }

        CancellationTokenSource? supersededNextCts;
        lock (_playbackIntentGate)
        {
            if (IsDisposed || expectedSelectionVersion is { } version && version != _trackSelectionVersion ||
                expectedIntent is { } intent && intent != _playbackIntentVersion)
                return false;

            ResetAutomaticSkipGuard();
            _playbackIntentVersion++;
            _trackSelectionVersion++;
            supersededNextCts = DetachActiveNextCallbackUnsafe();
            ClearPlaybackContextCore();
            lock (_contextGate)
            {
                _playbackQueue.AddRange(items.Select(track => new PlaybackQueueEntry(track)));
                _playbackQueueIndex = startIndex;
                _playbackContextName = contextName ?? string.Empty;
                PlaybackQueueChanged?.Invoke();
            }
            Log.Information(
                "Playback context started: {Name} ({Count} tracks from index {StartIndex}, shuffle={Shuffle})",
                contextName ?? "<unnamed>", items.Count, startIndex, shuffle);
            PlayTrackInstance(items[startIndex], isContextTrack: true, resumeMs);
        }
        CancelSupersededNextCallback(supersededNextCts);
        return true;
    }

    public void PlayOneShot(Track track, string? contextName = null)
    {
        if (IsDisposed || track == null) return;
        // 单元素上下文：曲目以瞬态身份播放，曲终由 TryAdvancePlaybackContext 的单元素护栏
        // （列表循环）或非 wrap 耗尽（电台/顺序）回落到各模式既有分支
        StartPlaybackContext(new[] { track }, startIndex: 0, shuffle: false, contextName);
    }

    internal bool TryPlayOneShot(Track track, long selectionVersion, string? contextName = null)
        => StartPlaybackContextCore([track], startIndex: 0, shuffle: false, contextName,
            expectedSelectionVersion: selectionVersion);

    public void PlayNextInQueue(Track track)
    {
        if (IsDisposed || track == null) return;
        lock (_playbackIntentGate)
        {
            _playbackIntentVersion++;
            lock (_contextGate)
            {
                if (_playbackQueue.Count == 0)
                {
                    var current = CurrentTrack;
                    if (current != null)
                    {
                        _playbackQueue.Add(new PlaybackQueueEntry(current));
                        _playbackQueueIndex = 0;
                    }
                }
                var insertAt = Math.Clamp(_playbackQueueIndex + 1, 0, _playbackQueue.Count);
                _playbackQueue.Insert(insertAt, new PlaybackQueueEntry(track));
                DiscardPreparation();
                _playNextPendingCount++;
                PlaybackQueueChanged?.Invoke();
            }
        }
    }

    public void AddToQueue(Track track)
    {
        if (IsDisposed || track == null) return;
        lock (_playbackIntentGate)
            AppendToQueueCore(track);
    }

    internal QueueAppendGuard? TryAppendToQueue(Track track, QueueAppendGuard guard)
    {
        lock (_playbackIntentGate)
        lock (_playerOperationGate)
        {
            if (!CanAppendToQueue(guard))
                return null;

            return new QueueAppendGuard(AppendToQueueCore(track), guard.CurrentTrack);
        }
    }

    internal bool IsCurrentQueueAppend(QueueAppendGuard guard)
    {
        lock (_playbackIntentGate)
            return CanAppendToQueue(guard);
    }

    private bool CanAppendToQueue(QueueAppendGuard guard)
        => !IsDisposed && guard.IntentVersion == _playbackIntentVersion && ReferenceEquals(guard.CurrentTrack, CurrentTrack);

    private long AppendToQueueCore(Track track)
    {
        var intentVersion = ++_playbackIntentVersion;
        lock (_contextGate)
        {
            if (_playbackQueue.Count == 0)
            {
                var current = CurrentTrack;
                if (current != null)
                {
                    _playbackQueue.Add(new PlaybackQueueEntry(current));
                    _playbackQueueIndex = 0;
                }
            }
            _playbackQueue.Add(new PlaybackQueueEntry(track));
            PlaybackQueueChanged?.Invoke();
        }
        return intentVersion;
    }

    public void ClearPlaybackContext()
    {
        lock (_playbackIntentGate)
        {
            _playbackIntentVersion++;
            ClearPlaybackContextCore();
        }
    }

    public bool RemovePlaybackQueueItem(int index)
        => RemovePlaybackQueueItem(index, null);

    internal bool RemovePlaybackQueueItem(int index, long? expectedIntent)
    {
        if (IsDisposed) return false;
        lock (_playbackIntentGate)
        lock (_contextGate)
        {
            // 正在播放的那一首留在队列里：移除它等于切歌，走显式的切歌入口
            if (expectedIntent.HasValue && expectedIntent.Value != _playbackIntentVersion) return false;
            if ((uint)index >= (uint)_playbackQueue.Count || index == _playbackQueueIndex)
                return false;
            var removed = _playbackQueue[index];
            _playbackQueue.RemoveAt(index);
            _contextShufflePlayed.Remove(removed);
            _contextPlaybackHistory.Remove(removed);
            if (index < _playbackQueueIndex)
                _playbackQueueIndex--;
            else if (index - _playbackQueueIndex <= _playNextPendingCount)
                _playNextPendingCount--;
            _playbackIntentVersion++;
            PlaybackQueueChanged?.Invoke();
        }
        return true;
    }

    public bool MovePlaybackQueueItem(int oldIndex, int newIndex)
        => MovePlaybackQueueItem(oldIndex, newIndex, null);

    internal bool MovePlaybackQueueItem(int oldIndex, int newIndex, long? expectedIntent)
    {
        if (IsDisposed) return false;
        lock (_playbackIntentGate)
        lock (_contextGate)
        {
            if (expectedIntent.HasValue && expectedIntent.Value != _playbackIntentVersion) return false;
            if ((uint)oldIndex >= (uint)_playbackQueue.Count || oldIndex == _playbackQueueIndex)
                return false;
            newIndex = Math.Clamp(newIndex, 0, _playbackQueue.Count - 1);
            if (newIndex == oldIndex) return false;

            var entry = _playbackQueue[oldIndex];
            var wasPending = oldIndex > _playbackQueueIndex &&
                             oldIndex - _playbackQueueIndex <= _playNextPendingCount;
            var current = _playbackQueueIndex;
            _playbackQueue.RemoveAt(oldIndex);
            _playbackQueue.Insert(newIndex, entry);
            // 当前曲在挪动方向上被挤动一位
            if (oldIndex < current && newIndex >= current)
                _playbackQueueIndex--;
            else if (oldIndex > current && newIndex <= current)
                _playbackQueueIndex++;

            // 插播窗口是当前曲之后连续的待优先曲目。普通曲目挪进窗口要一并优先，插播曲目挪出窗口
            // 就不再优先：窗口里的曲目始终先于随机抽取，窗口外的顺序以用户挪动的为准
            var inWindowNow = _playbackQueueIndex < newIndex &&
                              newIndex - _playbackQueueIndex <= _playNextPendingCount;
            if (wasPending != inWindowNow)
                _playNextPendingCount += wasPending ? -1 : 1;
            _playbackIntentVersion++;
            PlaybackQueueChanged?.Invoke();
        }
        return true;
    }

    private void ClearPlaybackContextCore()
    {
        lock (_contextGate)
            ClearPlaybackQueue();
        RemoveInactiveTransientTracks(keep: CurrentTrack);
    }

    // 调用方须持 _contextGate。
    private void ClearPlaybackQueue()
    {
        _playbackQueue.Clear();
        _playbackQueueIndex = -1;
        _playbackContextName = string.Empty;
        _contextShufflePlayed.Clear();
        _contextPlaybackHistory.Clear();
        _playNextPendingCount = 0;
        PlaybackQueueChanged?.Invoke();
    }

    private bool TryReplayCurrentTrackForSingleLoop(Track? completedTrack)
    {
        int replayIndex;
        Track? targetTrack;
        lock (_playbackIntentGate)
        {
            lock (_playlistGate)
            {
                if (_currentIndex >= 0 && _currentIndex < _playlist.Count)
                {
                    replayIndex = _currentIndex;
                    targetTrack = _playlist[_currentIndex];
                }
                else if (completedTrack != null)
                {
                    replayIndex = FindTrackIndexUnsafe(completedTrack);
                    targetTrack = replayIndex >= 0 ? _playlist[replayIndex] : null;
                }
                else
                {
                    return false;
                }
            }

            if (targetTrack == null || replayIndex < 0)
                return false;

            // 播客单曲循环必须从头开始：同步移除 resume_ms，避免 UI 线程异步结算尚未执行时带着旧断点重播。
            if (targetTrack.IsPodcastEpisode)
            {
                lock (targetTrack.ProviderMetadata)
                {
                    targetTrack.ProviderMetadata.Remove("resume_ms");
                }
            }

            PlayTrack(replayIndex);
            return true;
        }
    }

    private int FindTrackIndexUnsafe(Track track)
    {
        for (var i = 0; i < _playlist.Count; i++)
        {
            if (ReferenceEquals(_playlist[i], track) || IsSameTrackIdentity(_playlist[i], track))
                return i;
        }
        return -1;
    }

    private bool TryAdvancePlaybackContext(bool allowWrap, out bool hadContext)
        => TryAdvancePlaybackContextCore(allowWrap, clearOnExhausted: true, out hadContext);

    private bool TryAdvancePlaybackContextCore(bool allowWrap, bool clearOnExhausted, out bool hadContext, int? completedGeneration = null)
    {
        Track? next = null;
        lock (_contextGate)
        {
            hadContext = _playbackQueue.Count > 0;
            if (!hadContext) return false;

            int nextIndex;
            if (_playNextPendingCount > 0 && _playbackQueueIndex + 1 < _playbackQueue.Count)
            {
                // 用户显式通过 +1 插播的曲目优先于随机抽取。
                _playNextPendingCount--;
                nextIndex = _playbackQueueIndex + 1;
            }
            else if (_shuffle && allowWrap && _playbackQueue.Count > 1)
            {
                nextIndex = PickRandomOtherIndex(_playbackQueue.Count, _playbackQueueIndex);
            }
            else if (_shuffle && !allowWrap)
            {
                // 非列表循环只抽取未播过的队列项，播尽后按当前模式处理上下文。
                var unplayed = new List<int>(_playbackQueue.Count);
                for (var i = 0; i < _playbackQueue.Count; i++)
                {
                    if (i != _playbackQueueIndex && !_contextShufflePlayed.Contains(_playbackQueue[i]))
                        unplayed.Add(i);
                }

                if (unplayed.Count == 0)
                {
                    if (clearOnExhausted)
                        ClearPlaybackQueue();
                    return false;
                }

                nextIndex = unplayed[_rng.Next(unplayed.Count)];
            }
            else
            {
                nextIndex = _playbackQueueIndex + 1;
                if (nextIndex >= _playbackQueue.Count)
                {
                    // 单元素队列 wrap 只会重播自己：主歌单有可回落曲目时视为耗尽（列表循环回主歌单、
                    // 手动 Next 进主歌单），主歌单为空时保持 wrap 兜底，防单曲瞬态 + 空歌单静默停摆
                    if (!allowWrap || (_playbackQueue.Count == 1 && HasCanonicalTrack()))
                    {
                        // 非 wrap 耗尽维持 hadContext=true（手动 Next 不跳资料库的既有语义）；
                        // 单元素 wrap 护栏则按无上下文回落（列表循环回主歌单）
                        hadContext = !allowWrap;
                        if (clearOnExhausted || allowWrap)
                            ClearPlaybackQueue();
                        return false;
                    }
                    nextIndex = 0;
                }
            }

            if (_playbackQueueIndex >= 0 && _playbackQueueIndex != nextIndex)
            {
                var current = _playbackQueue[_playbackQueueIndex];
                if (_shuffle)
                    _contextShufflePlayed.Add(current);
                RememberContextPlayback(current);
            }
            _playbackQueueIndex = nextIndex;
            next = _playbackQueue[nextIndex].Track;
            Log.Debug("Advancing playback context '{Name}' to index {Index}", _playbackContextName, nextIndex);
        }
        TakePreparation(next, completedGeneration ?? Volatile.Read(ref _playRequestId));
        PlayTrackInstance(next, isContextTrack: true);
        return true;
    }

    /// <summary>主歌单（canonical，除瞬态上下文曲外）是否还有曲目。调用方须持 _contextGate。</summary>
    private bool HasCanonicalTrack()
    {
        lock (_playlistGate)
            return _playlist.Any(track => !_transientContextTracks.Contains(track) && !track.IsLiveStream);
    }

    // 调用方须持 _contextGate。列表循环可无限续播，历史最多保留一轮队列长度。
    private void RememberContextPlayback(PlaybackQueueEntry entry)
    {
        _contextPlaybackHistory.AddLast(entry);
        if (_contextPlaybackHistory.Count > _playbackQueue.Count)
            _contextPlaybackHistory.RemoveFirst();
    }

    private bool TryMovePlaybackContext(int offset)
    {
        Track? target = null;
        lock (_contextGate)
        {
            if (_playbackQueue.Count == 0 || _playbackQueueIndex < 0) return false;
            var previous = _contextPlaybackHistory.Last;
            var index = Math.Clamp(_playbackQueueIndex + offset, 0, _playbackQueue.Count - 1);
            if (_shuffle && offset < 0)
                index = previous == null ? _playbackQueueIndex : _playbackQueue.IndexOf(previous.Value);

            if (index != _playbackQueueIndex)
            {
                var current = _playbackQueue[_playbackQueueIndex];
                if (_shuffle)
                    _contextShufflePlayed.Add(current);
                if (offset < 0 && previous?.Value == _playbackQueue[index])
                    _contextPlaybackHistory.RemoveLast();
                else
                    RememberContextPlayback(current);
                _playNextPendingCount = 0;
            }

            _playbackQueueIndex = index;
            target = _playbackQueue[index].Track;
        }
        PlayTrackInstance(target, isContextTrack: true);
        return true;
    }

    private void PlayTrackInstance(Track track, bool isContextTrack, long? resumeMs = null)
    {
        RemoveInactiveTransientTracks(keep: track);
        var index = FindTrackIndex(track);
        if (index < 0)
        {
            index = AddTracksAndReturnLastIndex(new[] { track });
            if (isContextTrack)
            {
                lock (_playlistGate)
                    _transientContextTracks.Add(track);
            }
        }
        lock (_playerOperationGate)
        {
            // 选曲与切歌可能复用曲库里的同一实例。只有原地续播或重试才沿用待恢复的位置。
            Volatile.Write(ref _sessionStart, null);
            PlayTrackCore(index, handoffPositionMs: resumeMs);
        }
    }

    private bool IsCurrentPlaybackIntent(long intentVersion)
    {
        lock (_playbackIntentGate)
            return intentVersion == _playbackIntentVersion;
    }

    private void PlayNextCanonicalTrack()
        => TryPlayNextCanonicalTrack(allowWrap: true);

    private bool TryPlayNextCanonicalTrack(bool allowWrap)
    {
        Track? target;
        lock (_playlistGate)
        {
            var canonical = _playlist.Where(track => !_transientContextTracks.Contains(track) && !track.IsLiveStream).ToList();
            if (canonical.Count == 0) return false;
            var current = CurrentTrackUnsafe();
            var currentIndex = current == null ? -1 : canonical.FindIndex(track => IsSameTrackIdentity(track, current));

            int nextIndex;
            if (_shuffle && allowWrap)
            {
                nextIndex = PickRandomOtherIndex(canonical.Count, currentIndex);
            }
            else if (_shuffle)
            {
                // 关闭循环 + 随机：当前曲记入已播，只在未播曲目中抽取，播尽返回 false 停止
                if (currentIndex >= 0)
                    _sequentialShufflePlayed.Add(canonical[currentIndex]);
                var unplayed = new List<int>(canonical.Count);
                for (var i = 0; i < canonical.Count; i++)
                {
                    if (i != currentIndex && !_sequentialShufflePlayed.Contains(canonical[i]))
                        unplayed.Add(i);
                }
                if (unplayed.Count == 0)
                    return false;
                nextIndex = unplayed[_rng.Next(unplayed.Count)];
            }
            else if (allowWrap)
            {
                nextIndex = (currentIndex + 1 + canonical.Count) % canonical.Count;
            }
            else
            {
                // 不回绕（关闭循环）：顺序推进到主歌单末尾后返回 false 停止播放
                nextIndex = currentIndex + 1;
                if (nextIndex < 0 || nextIndex >= canonical.Count)
                    return false;
            }

            target = canonical[nextIndex];
        }
        ClearPlaybackContextCore();
        PlayTrackInstance(target, isContextTrack: false);
        return true;
    }

    private int PickRandomOtherIndex(int count, int currentIndex)
    {
        if (count <= 1)
            return 0;
        if (currentIndex < 0 || currentIndex >= count)
            return _rng.Next(count);
        var pick = _rng.Next(count - 1);
        return pick >= currentIndex ? pick + 1 : pick;
    }

    private void PlayPreviousCanonicalTrack()
    {
        Track? target;
        lock (_playlistGate)
        {
            var canonical = _playlist.Where(track => !_transientContextTracks.Contains(track) && !track.IsLiveStream).ToList();
            if (canonical.Count == 0) return;
            var current = CurrentTrackUnsafe();
            var currentIndex = current == null ? 0 : canonical.FindIndex(track => IsSameTrackIdentity(track, current));
            if (currentIndex < 0) currentIndex = 0;
            // 关闭循环不回绕：已在第一首时保持当前曲，与「下一首到末尾不绕回首曲」对称
            if (_repeatMode == "none" && currentIndex <= 0)
                return;
            target = canonical[(currentIndex - 1 + canonical.Count) % canonical.Count];
        }
        ClearPlaybackContextCore();
        PlayTrackInstance(target, isContextTrack: false);
    }

    private void RemoveInactiveTransientTracks(Track? keep)
    {
        lock (_playlistGate)
        {
            for (var index = _playlist.Count - 1; index >= 0; index--)
            {
                var item = _playlist[index];
                if (!_transientContextTracks.Contains(item) || ReferenceEquals(item, keep))
                    continue;

                _playlist.RemoveAt(index);
                _transientContextTracks.Remove(item);
                if (index < _currentIndex)
                    _currentIndex--;
                else if (index == _currentIndex)
                    _currentIndex = -1;
            }
        }
    }

    private Track? CurrentTrackUnsafe()
        => _currentIndex >= 0 && _currentIndex < _playlist.Count ? _playlist[_currentIndex] : null;

    private static bool IsSameTrackIdentity(Track left, Track right)
    {
        if (!string.IsNullOrWhiteSpace(left.SourceId) &&
            string.Equals(left.SourceId, right.SourceId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(left.FilePath) &&
            string.Equals(left.FilePath, right.FilePath, StringComparison.Ordinal))
            return true;
        return !string.IsNullOrWhiteSpace(left.Id) &&
               string.Equals(left.Id, right.Id, StringComparison.Ordinal);
    }

    private (int Count, int CurrentIndex) SnapshotPlaylist()
    {
        lock (_playlistGate)
        {
            return (_playlist.Count, _currentIndex);
        }
    }

    private int AddTracksAndReturnLastIndex(IEnumerable<Track> tracks)
    {
        var shouldNotify = false;
        int lastIndex;
        lock (_playlistGate)
        {
            _playlist.AddRange(tracks);
            if (_currentIndex < 0 && _playlist.Count > 0)
            {
                // 调用方（PlayTrackInstance）随即播放尾项：置 lastIndex 让先行的通知就携带正确曲目。
                // 置 0 会在"瞬态移除把 _currentIndex 归 -1"的窗口里发一次指向 _playlist[0] 的错误通知
                // （电台稳态换曲每次必经：PlayerVM 标题闪跳、站点上下文误推一次）
                _currentIndex = _playlist.Count - 1;
                shouldNotify = true;
            }
            lastIndex = _playlist.Count - 1;
        }

        if (shouldNotify)
            NotifyTrackChanged();
        return lastIndex;
    }

    private int FindTrackIndex(Track track)
    {
        lock (_playlistGate)
        {
            for (int i = 0; i < _playlist.Count; i++)
            {
                var item = _playlist[i];
                // 引用优先：列表存在同一曲目多份时，定位到用户实际点的那一份，
                // 而不是 SourceId/FilePath 全表首个匹配
                if (ReferenceEquals(item, track))
                    return i;
                if (!string.IsNullOrWhiteSpace(track.SourceId) && item.SourceId == track.SourceId)
                    return i;
                if (!string.IsNullOrWhiteSpace(track.FilePath) && item.FilePath == track.FilePath)
                    return i;
            }
        }

        return -1;
    }

    private void PlayTrack(int index, bool isRetry = false, bool skipUrlRefresh = false, bool? changedSource = null)
    {
        lock (_playerOperationGate)
        {
            PlayTrackCore(index, isRetry, skipUrlRefresh, changedSource: changedSource);
        }
    }

    private Action? PrepareOutputRecovery()
    {
        var generation = Volatile.Read(ref _playRequestId);
        var selection = Volatile.Read(ref _trackSelectionVersion);
        if (!IsPlaying)
            return null;

        return () =>
        {
            lock (_playerOperationGate)
            {
                // 暂停指令可能已发出，但底层 Paused 回调还未到达。
                if (!IsPlaying || selection != Volatile.Read(ref _trackSelectionVersion) ||
                    generation != Volatile.Read(ref _playRequestId) ||
                    CurrentTrack is not { } track)
                    return;

                // 唤醒后解码时钟可能仍在走，输出却一直静音。沿用当前地址和进度重开一次；
                // 插件曲目使用一次性授权，唤醒重开需重新申请有效授权后再从原进度续播。
                var position = track.IsLiveStream ? 0 : GetLastKnownPositionMs();
                var skipRefresh = !Music.MusicSourceBroker.IsPluginTrack(track.SourceId);
                PlayTrackCore(_currentIndex, isRetry: true, skipUrlRefresh: skipRefresh, resumeAfterWakeMs: position);
            }
        };
    }

    private void PlayTrackCore(int index, bool isRetry = false, bool skipUrlRefresh = false,
        long? resumeAfterWakeMs = null, long? handoffPositionMs = null, bool? changedSource = null)
    {
        Track track;
        lock (_playlistGate)
        {
            if (IsDisposed || index < 0 || index >= _playlist.Count) return;

            _currentIndex = index; // 确保 CurrentTrack 在 NotifyTrackChanged 时正确
            track = _playlist[index];
        }

        var requestId = Interlocked.Increment(ref _playRequestId);
        InterruptRadioAdvance();
        DiscardPreparation();
        Interlocked.Exchange(ref _recoveryScheduled, 0);
        // 接力与重启续播共用起播保护。绑定实际播放的曲目，首次取流失败时保留位置等待重试。
        if (handoffPositionMs is long position)
            Volatile.Write(ref _sessionStart, new SessionStart(track, position));
        var saved = Volatile.Read(ref _sessionStart);
        if (saved is not null && !ReferenceEquals(saved.Track, track))
        {
            Interlocked.CompareExchange(ref _sessionStart, null, saved);
            saved = null;
        }
        Interlocked.Exchange(ref _lastPositionMs, resumeAfterWakeMs ?? saved?.PositionMs ?? 0);
        _trackStartedAtMs = Environment.TickCount64;
        if (!isRetry)
        {
            CancelPendingSlowRecovery();
            _earlyEndRetryCount = 0;
            _playbackErrorRetryCount = 0;
            // 新曲目正常开播：清零上一首的恢复预算锚点
            Volatile.Write(ref _recoveryDeadlineMs, 0);
            Volatile.Write(ref _recoveryPositionMs, 0);
            Volatile.Write(ref _recoveryPlaybackStartedAtMs, 0);
            _liveMetadataSubject.OnNext(null);
        }
        try
        {
            string filePath = track.FilePath;
            if (LegacyMusicData.IsUnavailable(track.SourceId))
            {
                // Keep the original queue slot. Never use a stale URL or search again by title.
                TryPlayerOperation(() => _engine.Stop());
                SetState(PlaybackState.Stopped);
                track.SetPlaybackFailure(Music.PlaybackFailureKind.SourceUnavailable);
                NotifyTrackChanged();
                var notice = _automaticSkipGuard.Record(track.Title, "source unavailable");
                _playbackRecoverySubject.OnNext(notice with { IsBlocked = true, Message = LegacyMusicData.MissingMessage });
                return;
            }

            // Online tracks may have stale URLs — always refresh before playing to avoid 403.
            // Fire-and-forget refresh only applies when we're in a retry path; normal
            // playback must await the fresh URL so we don't play with an expired link.
            // 队列和预排节目单都可能保留旧直链。禁用音源后先重新解析，不能边播旧地址边刷新。
            var disabledSource = IsMusicProviderEnabled is { } enabled &&
                !track.IsLiveStream && !track.IsPodcastEpisode &&
                ProviderTrackRef.FromSourceId(track.SourceId) is { } source && !enabled(source.ProviderId);
            var pluginTrack = Music.MusicSourceBroker.IsPluginTrack(track.SourceId);
            var needsGrant = pluginTrack && track.PluginGrant?.ValidFor(track.SourceId, filePath) != true;
            if ((disabledSource || needsGrant) && (skipUrlRefresh || _trackUrlResolver == null))
            {
                // 刷新在途时音源也可能被关掉；不反复重试同一地址。
                if (!isRetry)
                    TryPlayerOperation(() => _engine.Stop());
                SetState(PlaybackState.Stopped);
                ScheduleNextTrack(requestId, disabledSource ? "music source disabled" : "plugin authorization expired");
                return;
            }
            if (!skipUrlRefresh &&
                !string.IsNullOrEmpty(track.SourceId) &&
                (_urlResolver != null || _trackUrlResolver != null))
            {
                var isOnlineUrl = filePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                  filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                // 文档曲目 ID 保持稳定，目录重新授权后同一曲目可能使用另一条内容 URI。
                if (disabledSource || needsGrant || isRetry || string.IsNullOrWhiteSpace(filePath) || filePath.StartsWith("content://", StringComparison.Ordinal))
                {
                    // 恢复歌单的在线曲目（FilePath 懒解析）非重试点播时旧曲可能仍在出声：
                    // 先停播放器再进刷新流程，避免最长 8s 的"声音与 Stopped 状态/新曲信息不一致"
                    if (!isRetry)
                        TryPlayerOperation(() => _engine.Stop());
                    SetState(PlaybackState.Stopped);
                    NotifyTrackChanged();
                    _ = RefreshAndPlayTrackCoreAsync(index, track, requestId, isRetry, resumeAfterWakeMs, changedSource);
                    return;
                }
                // For online tracks with an existing URL, refresh the URL in the background
                // to get a fresh link, but still play immediately with the current URL.
                // Only skip if the URL looks like a local file path; freshly resolved
                // tracks (ResolvedAtUtc within window) skip the redundant background resolve.
                if (!pluginTrack && isOnlineUrl && !track.IsLiveStream && !track.IsPodcastEpisode && !IsRecentlyResolved(track))
                {
                    _ = RefreshTrackUrlAsync(track, requestId);
                }
            }

            var isUrl = filePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                     || filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            // Validate URL to prevent playing arbitrary or malformed URLs
            if (isUrl && (!Uri.TryCreate(filePath, UriKind.Absolute, out var uri) ||
                          (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                Log.Warning("Invalid or unsupported URL for track {Track}", track.Title);
                // 不能在持有 _playerOperationGate 时同步 Next()：NextAsync 会取 _playbackIntentGate，
                // 与播放入口"先 intent 后 playerOp"的顺序构成 AB-BA 死锁。
                ScheduleNextTrack(requestId, "invalid or unsupported track URL");
                return;
            }

            long? resumePositionMs = track.IsLiveStream ? null : resumeAfterWakeMs ?? saved?.PositionMs;
            if (resumeAfterWakeMs is null && saved is null && TryBuildPodcastStartTimeOption(track, out var parsedResumeMs, out _))
            {
                resumePositionMs = parsedResumeMs;
                Interlocked.Exchange(ref _lastPositionMs, parsedResumeMs);
            }

            bool userConfiguredRadio;
            lock (track.ProviderMetadata)
                userConfiguredRadio = track.IsLiveStream && track.ProviderMetadata.TryGetValue("custom_station", out var custom)
                    && string.Equals(custom, "true", StringComparison.OrdinalIgnoreCase);

            var grant = pluginTrack ? track.PluginGrant : null;
            var request = new PlaybackMediaRequest(
                Generation: requestId,
                TrackId: track.Id,
                TrackTitle: track.Title,
                Source: filePath,
                IsUrl: isUrl,
                IsLiveStream: track.IsLiveStream,
                ResumePositionMs: resumePositionMs,
                Headers: pluginTrack ? null : track.PlaybackHeaders,
                CollectMediaInfo: !isUrl || CollectMediaInfoForOnlineTracks,
                TrackArtist: track.Artist,
                TrackAlbum: track.Album,
                IsPodcastEpisode: track.IsPodcastEpisode,
                IsUserConfiguredRadio: userConfiguredRadio)
            {
                MusicProviderId = ProviderTrackRef.FromSourceId(track.SourceId)?.ProviderId,
                PluginOrigin = grant == null ? null : grant.AllowsRequest
            };

            if (pluginTrack && grant?.TryConsume(track.SourceId, filePath) != true)
            {
                if (!isRetry)
                    TryPlayerOperation(() => _engine.Stop());
                SetState(PlaybackState.Stopped);
                ScheduleNextTrack(requestId, "plugin authorization expired");
                return;
            }
            _endingRatio = 1;
            _trackGain = GainFor(track);
            // 刷新直链会创建新请求。只记录最终交给引擎的代次和断点，包括播客书签。
            Volatile.Write(ref _lastRetry, changedSource is bool changed
                ? new RetrySnapshot(requestId, changed, request.ResumePositionMs) : null);
            if (!TryPlayerOperation(() => _engine.OpenAndPlay(request)))
            {
                return;
            }

            ApplyEffectivePlaybackRate(
                track.IsPodcastEpisode ? Volatile.Read(ref _podcastPlaybackRate) : 1.0f,
                applyToPlayer: true);
            NotifyTrackChanged();
            if (Continuous && !FadeEnding && !track.IsLiveStream && !track.IsPodcastEpisode)
            {
                _fadeTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _isFading = false;
                QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio() * 100));
            }
            else
            {
                QueuePlayerVolume(0);
                StartFadeIn();
            }
            Log.Information("Playing: {Track}", track);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to play track: {Track}", track);
            // 同上：锁外延迟派发，避免与播放入口形成反向锁序。
            ScheduleNextTrack(requestId, "play track failed");
        }
    }

    private bool SuppressEarlyTrackEnd()
    {
        if (IsDisposed)
            return true;

        var track = CurrentTrack;
        if (track == null || !LooksLikeEarlyEnd(track))
            return false;

        if (_currentIndex < 0)
            return true;

        EnsureRecoveryDeadline();
        if (IsRecoveryBudgetExhausted())
        {
            Log.Warning(
                "Recovery budget exhausted for {Track}; advancing to next track",
                track.Title);
            ScheduleNextTrack(
                Volatile.Read(ref _playRequestId),
                "recovery budget exhausted");
            return true;
        }

        var recoveryAction = GetRecoveryActionForTrack(track, _earlyEndRetryCount);
        _earlyEndRetryCount++;
        if (recoveryAction == EarlyEndRecoveryAction.RefreshCurrentSource)
        {
            Log.Warning(
                "Ignoring early end for {Track} at {Position}/{Duration}; retrying current track",
                track.Title,
                TimeSpan.FromMilliseconds(GetLastKnownPositionMs()),
                track.Duration);
            SchedulePlaybackRetry(
                _currentIndex,
                Volatile.Read(ref _playRequestId),
                "early end");
        }
        else if (recoveryAction == EarlyEndRecoveryAction.TryAlternativeSource)
        {
            Log.Warning(
                "Repeated early end for {Track} at {Position}/{Duration}; trying another source",
                track.Title,
                TimeSpan.FromMilliseconds(GetLastKnownPositionMs()),
                track.Duration);
            ScheduleAlternativeSourceRetry(
                _currentIndex,
                track,
                Volatile.Read(ref _playRequestId));
        }
        else
        {
            Log.Warning(
                "Ignoring repeated early end for {Track} at {Position}/{Duration}; advancing to next track",
                track.Title,
                TimeSpan.FromMilliseconds(GetLastKnownPositionMs()),
                track.Duration);
            ScheduleNextTrack(
                Volatile.Read(ref _playRequestId),
                "repeated early end");
        }

        return true;
    }

    internal static bool TryBuildPodcastStartTimeOption(Track track, out long resumeMs, out string option)
    {
        resumeMs = 0;
        option = string.Empty;
        if (!track.IsPodcastEpisode)
            return false;

        string? raw;
        lock (track.ProviderMetadata)
        {
            if (!track.ProviderMetadata.TryGetValue("resume_ms", out raw))
                return false;
        }
        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 3000)
        {
            return false;
        }

        // 若记录的断点已非常接近已知总时长尾部，直接从头播放以免瞬时触发 EndReached
        if (track.Duration > TimeSpan.Zero && parsed >= (long)track.Duration.TotalMilliseconds - 5000)
            return false;

        resumeMs = parsed;
        option = $":start-time={(parsed / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)}";
        return true;
    }

    internal static EarlyEndRecoveryAction GetRecoveryActionForTrack(Track track, int completedRecoveryCount)
    {
        // An engine error cannot distinguish a denied stream from a transport failure.
        if (Music.MusicSourceBroker.IsPluginTrack(track.SourceId)) return EarlyEndRecoveryAction.Advance;
        var action = GetEarlyEndRecoveryAction(completedRecoveryCount);
        if ((track.IsLiveStream || track.IsPodcastEpisode) && action == EarlyEndRecoveryAction.TryAlternativeSource)
            return EarlyEndRecoveryAction.Advance;
        return action;
    }

    internal static EarlyEndRecoveryAction GetEarlyEndRecoveryAction(int completedRecoveryCount)
        => completedRecoveryCount switch
        {
            <= 0 => EarlyEndRecoveryAction.RefreshCurrentSource,
            1 => EarlyEndRecoveryAction.TryAlternativeSource,
            _ => EarlyEndRecoveryAction.Advance
        };

    /// <summary>首次恢复动作触发时锚定总预算；PlayTrackCore(!isRetry) 重置。</summary>
    internal void EnsureRecoveryDeadline()
    {
        TryCompleteRecoveryAfterStablePlayback();
        if (Volatile.Read(ref _recoveryDeadlineMs) != 0)
            return;

        Volatile.Write(ref _recoveryPlaybackStartedAtMs, 0);
        // 直播显示的是本次连接时长，重连后从零计时，不能与上次连接比较。
        Volatile.Write(ref _recoveryPositionMs, CurrentTrack?.IsLiveStream == true ? 0 : GetLastKnownPositionMs());
        var deadline = Environment.TickCount64 + (long)RecoveryTotalBudget.TotalMilliseconds;
        Interlocked.CompareExchange(ref _recoveryDeadlineMs, deadline, 0);
    }

    internal bool IsRecoveryBudgetExhausted()
    {
        var deadline = Volatile.Read(ref _recoveryDeadlineMs);
        return deadline > 0 && deadline - Environment.TickCount64 <= 0;
    }

    /// <summary>未进入恢复流程（0）时不收紧；恢复流程中按剩余总预算截断单步超时。</summary>
    internal TimeSpan CapByRecoveryBudget(TimeSpan timeout)
    {
        var deadline = Volatile.Read(ref _recoveryDeadlineMs);
        if (deadline <= 0)
            return timeout;

        var remaining = deadline - Environment.TickCount64;
        if (remaining <= 0)
            return TimeSpan.Zero;
        return remaining < timeout.TotalMilliseconds
            ? TimeSpan.FromMilliseconds(remaining)
            : timeout;
    }

    /// <summary>
    /// LibVLC 已确认重新进入 Playing，开始记录恢复后的稳定播放时间。
    /// 不能立即清空 deadline，否则几百毫秒内再次失败会错误获得一整轮新预算。
    /// </summary>
    internal void MarkRecoveryPlaybackStarted(long? nowMs = null)
    {
        if (Volatile.Read(ref _recoveryDeadlineMs) != 0)
            Volatile.Write(ref _recoveryPlaybackStartedAtMs, nowMs ?? Environment.TickCount64);
    }

    /// <summary>稳定播放达到阈值后结束旧恢复会话；下一次故障可重新锚定总预算。</summary>
    internal bool TryCompleteRecoveryAfterStablePlayback(long? nowMs = null)
    {
        var startedAt = Volatile.Read(ref _recoveryPlaybackStartedAtMs);
        if (startedAt == 0 ||
            (nowMs ?? Environment.TickCount64) - startedAt < RecoverySuccessStability.TotalMilliseconds)
        {
            return false;
        }

        // 重开后可能只是重播了同一个损坏片段。只有越过故障点才恢复重试次数。
        var failurePosition = Volatile.Read(ref _recoveryPositionMs);
        if (failurePosition > 0 && GetLastKnownPositionMs() <= failurePosition) return false;
        if (Interlocked.CompareExchange(ref _recoveryPlaybackStartedAtMs, 0, startedAt) != startedAt)
            return false;
        Interlocked.Exchange(ref _recoveryDeadlineMs, 0);
        // 新一次独立断流仍应先在当前源续播，不能沿用上一次的失败次数。
        Interlocked.Exchange(ref _playbackErrorRetryCount, 0);
        Interlocked.Exchange(ref _earlyEndRetryCount, 0);
        return true;
    }

    private bool LooksLikeEarlyEnd(Track track)
    {
        if (track.IsLiveStream)
            return true;

        var durationMs = track.Duration.TotalMilliseconds;
        if (durationMs < 90_000)
            return false;

        var positionMs = GetLastKnownPositionMs();
        // 唤醒续播或拖到曲尾后，开播时间很短也能正常播完。只有拿不到进度才按时间兜底。
        if (positionMs > 0)
            return durationMs - positionMs > 15_000;

        var elapsedMs = Environment.TickCount64 - _trackStartedAtMs;
        return elapsedMs > 0 &&
               elapsedMs < 60_000 &&
               durationMs - elapsedMs > 30_000;
    }

    /// <summary>
    /// 后台恢复路径的守护检查。必须持 _playlistGate 快照访问列表：
    /// 在 Task.Run/await 之后的线程池线程上无锁读 _playlist，会与 UI 增删竞态抛
    /// ArgumentOutOfRangeException，并把“继续播当前曲”错误放大成“跳过当前曲”。
    /// </summary>
    private bool IsPlaylistEntryAt(int index, Track track)
    {
        lock (_playlistGate)
        {
            return index >= 0 &&
                   index < _playlist.Count &&
                   ReferenceEquals(_playlist[index], track);
        }
    }

    private async System.Threading.Tasks.Task RefreshTrackUrlAsync(Track track, int requestId)
    {
        try
        {
            var resolution = await ResolveUrlWithTimeoutAsync(track);
            if (resolution != null &&
                requestId == Volatile.Read(ref _playRequestId) &&
                IsPlaylistEntryAt(_currentIndex, track))
            {
                // 播放器此刻仍持有旧媒体；后台预刷新只能更新同源 URL。
                // 跨源候选留给播放失败后的重试路径，避免曲目身份提前变成尚未播出的来源。
                if (!string.IsNullOrWhiteSpace(resolution.SourceId) &&
                    !string.Equals(track.SourceId, resolution.SourceId, StringComparison.Ordinal))
                    return;
                var changed = ApplyTrackUrlResolution(track, resolution);
                if (changed)
                    Log.Debug("Refreshed URL for track {Track}", track.Title);
            }
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            // 应用关闭时取消未完成的 URL 刷新，不再记录为播放故障。
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to refresh URL for {Track}", track.Title);
        }
    }

    private System.Threading.Tasks.Task RefreshAndPlayTrackAsync(
        int index,
        Track track,
        int requestId,
        bool isRetry)
        => RefreshAndPlayTrackCoreAsync(index, track, requestId, isRetry, resumeAfterWakeMs: null);

    private async System.Threading.Tasks.Task RefreshAndPlayTrackCoreAsync(
        int index,
        Track track,
        int requestId,
        bool isRetry,
        long? resumeAfterWakeMs,
        bool? changedSource = null)
    {
        try
        {
            var resolution = await ResolveUrlWithTimeoutAsync(track);
            lock (_playerOperationGate)
            {
                // Even a custom resolver must not change the identity of a plugin item.
                if (Music.MusicSourceBroker.IsPluginTrack(track.SourceId) &&
                    (resolution?.SourceId != track.SourceId ||
                     resolution?.PluginGrant?.ValidFor(track.SourceId, resolution.Url) != true))
                    resolution = null;
                if (resolution != null &&
                    requestId == Volatile.Read(ref _playRequestId) &&
                    IsPlaylistEntryAt(index, track))
                {
                    if (changedSource.HasValue && ChangesSource(track, resolution))
                        changedSource = true;
                    if (ResetRecoveryPositionIfTimelineChanged(track, resolution))
                        resumeAfterWakeMs = null;
                    if (ApplyTrackUrlResolution(track, resolution))
                        Log.Debug("Refreshed URL before play for track {Track}", track.Title);
                    PlayTrackCore(index, isRetry, skipUrlRefresh: true, resumeAfterWakeMs: resumeAfterWakeMs,
                        changedSource: changedSource);
                    return;
                }
            }

            if (TryStartSlowBackgroundRecovery(index, track, requestId, "play URL unavailable"))
                return;
            ScheduleNextTrack(requestId, "play URL unavailable");
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            // 应用关闭时取消未完成的 URL 刷新，不再安排下一首。
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to refresh URL before play for {Track}", track.Title);
            ScheduleNextTrack(requestId, "play URL refresh failed");
        }
    }

    private async Task<TrackUrlResolution?> ResolveUrlWithTimeoutAsync(Track track)
    {
        using var resolverCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var timeout = CapByRecoveryBudget(UrlRefreshTimeout);
        if (timeout <= TimeSpan.Zero)
        {
            Log.Warning("Recovery budget exhausted before refreshing URL for {SourceId}", track.SourceId);
            return null;
        }

        try
        {
            var cancellationToken = _lifetimeCts.Token;
            if (_trackUrlResolver != null)
            {
                return await _trackUrlResolver(track, resolverCts.Token)
                    .WaitAsync(timeout, cancellationToken)
                    .ConfigureAwait(false);
            }

            var url = await _urlResolver!(track.SourceId!)
                .WaitAsync(timeout, cancellationToken)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(url)
                ? null
                : new TrackUrlResolution(url, track.SourceId);
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            return null;
        }
        catch (TimeoutException)
        {
            resolverCts.Cancel();
            Log.Warning(
                "Refreshing play URL timed out after {Seconds}s for {SourceId}",
                timeout.TotalSeconds,
                track.SourceId);
            return null;
        }
    }

    private async Task<TrackUrlResolution?> ResolveAlternativeUrlWithTimeoutAsync(Track track)
    {
        var resolver = _fallbackTrackUrlResolver;
        if (resolver == null)
            return null;

        using var resolverCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var timeout = CapByRecoveryBudget(UrlRefreshTimeout);
        if (timeout <= TimeSpan.Zero)
        {
            Log.Warning("Recovery budget exhausted before resolving alternative URL for {SourceId}", track.SourceId);
            return null;
        }

        try
        {
            return await resolver(track, resolverCts.Token)
                .WaitAsync(timeout, _lifetimeCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            return null;
        }
        catch (TimeoutException)
        {
            resolverCts.Cancel();
            Log.Warning(
                "Resolving alternative play URL timed out after {Seconds}s for {SourceId}",
                timeout.TotalSeconds,
                track.SourceId);
            return null;
        }
    }

    private void SchedulePlaybackRetry(int index, int requestId, string reason)
    {
        if (IsDisposed || Interlocked.CompareExchange(ref _recoveryScheduled, 1, 0) != 0)
            return;

        var retryTrack = CurrentTrack;
        var resume = RetryPosition(retryTrack, GetLastKnownPositionMs());
        var cancellationToken = _lifetimeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                // Ensure the VLC callback has fully returned before calling Stop/Play.
                await Task.Delay(PlaybackCallbackReleaseDelay, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested || IsDisposed)
                    return;
                if (requestId != Volatile.Read(ref _playRequestId))
                    return; // 新播放已接管，旧重试作废
                if (index != Volatile.Read(ref _currentIndex))
                {
                    // 播放列表并发增删导致索引漂移：播放器已停，静默丢弃重试会让电台停摆，
                    // 兜底推进下一首（新播放接管的情况已被上面的 requestId 守卫排除）
                    Log.Information("Playback retry index drifted from {Index}; advancing instead", index);
                    ScheduleNextTrack(requestId, "playback retry index drifted");
                    return;
                }
                Log.Information("Retrying track {TrackIndex} after {Reason}", index, reason);
                lock (_playerOperationGate)
                {
                    if (IsDisposed || requestId != Volatile.Read(ref _playRequestId) ||
                        retryTrack == null || !IsPlaylistEntryAt(index, retryTrack)) return;
                    PlayTrackCore(index, isRetry: true, resumeAfterWakeMs: resume, changedSource: false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 应用关闭时取消排队的重试。
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Scheduled playback retry failed for track index {TrackIndex}", index);
                ScheduleNextTrack(requestId, "scheduled retry failed");
            }
            finally
            {
                Volatile.Write(ref _recoveryScheduled, 0);
            }
        });
    }

    private void ScheduleAlternativeSourceRetry(int index, Track track, int requestId)
    {
        if (_fallbackTrackUrlResolver == null)
        {
            ScheduleNextTrack(requestId, "alternative source resolver unavailable");
            return;
        }

        if (IsDisposed || Interlocked.CompareExchange(ref _recoveryScheduled, 1, 0) != 0)
            return;

        var cancellationToken = _lifetimeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PlaybackCallbackReleaseDelay, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested || IsDisposed)
                    return;
                if (requestId != Volatile.Read(ref _playRequestId))
                    return; // 新播放已接管，旧恢复作废
                if (index != Volatile.Read(ref _currentIndex) || !IsPlaylistEntryAt(index, track))
                {
                    // 索引漂移或曲目已被替换：与 SchedulePlaybackRetry 同理兜底推进，避免静默停摆
                    Log.Information("Alternative source retry index drifted from {Index}; advancing instead", index);
                    ScheduleNextTrack(requestId, "alternative source retry index drifted");
                    return;
                }

                var previousUrl = track.FilePath;
                var previousSourceId = track.SourceId;
                var resolution = await ResolveAlternativeUrlWithTimeoutAsync(track).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested || IsDisposed)
                    return;
                if (requestId != Volatile.Read(ref _playRequestId))
                    return; // 新播放已接管，旧恢复作废
                if (index != Volatile.Read(ref _currentIndex) || !IsPlaylistEntryAt(index, track))
                {
                    // 解析耗期间索引漂移：同样兜底推进，避免恢复死路
                    Log.Information("Alternative source resolution index drifted from {Index}; advancing instead", index);
                    ScheduleNextTrack(requestId, "alternative source resolution index drifted");
                    return;
                }

                var sourceChanged = !string.IsNullOrWhiteSpace(resolution?.SourceId) &&
                    !string.Equals(previousSourceId, resolution.SourceId, StringComparison.Ordinal);
                var urlChanged = resolution != null &&
                    !string.Equals(previousUrl, resolution.Url, StringComparison.Ordinal);
                if (resolution != null && (sourceChanged || urlChanged))
                {
                    lock (_playerOperationGate)
                    {
                        if (IsDisposed || requestId != Volatile.Read(ref _playRequestId) ||
                            !IsPlaylistEntryAt(index, track)) return;
                        // 同一录音仅轮换直链时保留断点。换版本或切到试听时不能套用旧时间轴。
                        var resume = ResetRecoveryPositionIfTimelineChanged(track, resolution)
                            ? null : RetryPosition(track, GetLastKnownPositionMs());
                        ApplyTrackUrlResolution(track, resolution);
                        Log.Information("Retrying {Track} with alternative source {SourceId}", track.Title, track.SourceId);
                        PlayTrackCore(index, isRetry: true, skipUrlRefresh: true, resumeAfterWakeMs: resume, changedSource: sourceChanged);
                    }
                    return;
                }

                if (TryStartSlowBackgroundRecovery(index, track, requestId, "alternative source unavailable"))
                    return;
                ScheduleNextTrack(requestId, "alternative source unavailable");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 应用关闭时取消替代音源解析。
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Alternative source recovery failed for {Track}", track.Title);
                ScheduleNextTrack(requestId, "alternative source recovery failed");
            }
            finally
            {
                Volatile.Write(ref _recoveryScheduled, 0);
            }
        });
    }

    private static bool IsRecentlyResolved(Track track)
        => track.ResolvedAtUtc is { } resolvedAt &&
           DateTimeOffset.UtcNow - resolvedAt <= FreshResolveSkipWindow;

    private static bool ChangesSource(Track track, TrackUrlResolution resolution)
        => !string.IsNullOrWhiteSpace(resolution.SourceId) && resolution.SourceId != track.SourceId;

    private bool ResetRecoveryPositionIfTimelineChanged(Track track, TrackUrlResolution resolution)
    {
        if (track.IsPreviewStream == resolution.IsPreview && !ChangesSource(track, resolution))
            return false;

        // 新时间轴不必越过旧故障点，仍须稳定播放才能重置重试预算。
        Volatile.Write(ref _recoveryPositionMs, 0);
        // 首次起播前换源或切换试听版本时，保留失败保护，但不能沿用旧时间轴的断点。
        if (Volatile.Read(ref _sessionStart) is { } saved && ReferenceEquals(saved.Track, track))
            Interlocked.CompareExchange(ref _sessionStart, saved with { PositionMs = 0 }, saved);
        return true;
    }

    private static bool ApplyTrackUrlResolution(Track track, TrackUrlResolution resolution)
    {
        var resolvedSourceId = string.IsNullOrWhiteSpace(resolution.SourceId)
            ? track.SourceId
            : resolution.SourceId;
        var changed = !string.Equals(track.FilePath, resolution.Url, StringComparison.Ordinal) ||
                      !string.Equals(track.SourceId, resolvedSourceId, StringComparison.Ordinal) ||
                      (resolution.ProviderMetadata != null &&
                       !track.ProviderMetadata.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                           .SequenceEqual(
                               resolution.ProviderMetadata.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)));
        track.FilePath = resolution.Url;
        track.SourceId = resolvedSourceId;
        track.DeclaredCodec = resolution.Codec;
        track.DeclaredBitrateKbps = resolution.BitrateKbps;
        track.IsPreviewStream = resolution.IsPreview;
        track.PlaybackHeaders = resolution.Headers;
        track.PluginGrant = resolution.PluginGrant;
        // 刷新本身即一次新解析：标记新鲜，播放时跳过后台同源预刷新
        track.ResolvedAtUtc = DateTimeOffset.UtcNow;
        if (resolution.ProviderMetadata != null)
            track.ProviderMetadata = new Dictionary<string, string>(
                resolution.ProviderMetadata,
                StringComparer.OrdinalIgnoreCase);
        return changed;
    }

    private void ScheduleNextTrack(int requestId, string reason)
    {
        ScheduleAfterPlaybackCallback(requestId, () =>
        {
            if (IsDisposed || requestId != Volatile.Read(ref _playRequestId))
                return;

            if (HasRestoredPlayback)
            {
                lock (_playbackIntentGate)
                {
                    if (requestId != Volatile.Read(ref _playRequestId))
                        return;
                    if (Volatile.Read(ref _sessionStart) is { } saved && ReferenceEquals(CurrentTrack, saved.Track))
                    {
                        Stop();
                        RestoredPlaybackUnavailable?.Invoke(saved.Track);
                        return;
                    }
                }
            }

            var notice = _automaticSkipGuard.Record(CurrentTrack?.Title ?? "unknown", reason);
            _playbackRecoverySubject.OnNext(notice);
            if (notice.IsBlocked)
            {
                Log.Error(
                    "Automatic playback advance blocked after {Count} consecutive failures: {Reasons}",
                    notice.ConsecutiveFailures,
                    string.Join(" | ", notice.RecentFailures));
                Stop();
                return;
            }

            Log.Warning(
                "Advancing after playback recovery failed ({Count}/{Limit}): {Reason}",
                notice.ConsecutiveFailures,
                AutomaticSkipGuard.FailureLimit,
                reason);
            _ = NextAsync();
        });
    }

    private void ResetAutomaticSkipGuard()
    {
        if (_automaticSkipGuard.Reset() && !IsDisposed)
        {
            _playbackRecoverySubject.OnNext(new PlaybackRecoveryNotice(
                false,
                0,
                string.Empty,
                Array.Empty<string>()));
        }
    }

    private void ScheduleAfterPlaybackCallback(int requestId, Action action, bool naturalEnd = false)
    {
        if (IsDisposed)
            return;

        var cancellationToken = _lifetimeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var delay = naturalEnd && Continuous ? TimeSpan.FromMilliseconds(15) : PlaybackCallbackReleaseDelay;
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested &&
                    !IsDisposed &&
                    requestId == Volatile.Read(ref _playRequestId))
                    action();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 应用关闭时取消延迟续播。
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Deferred playback action failed");
            }
        });
    }

    private async Task<Track?> InvokeNextCallbackAsync(
        Func<CancellationToken, Task<Track?>> nextCallback,
        long intentVersion,
        bool isRetry)
    {
        using var callbackCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        callbackCts.CancelAfter(NextCallbackTimeout);
        lock (_playbackIntentGate)
        {
            if (IsDisposed || intentVersion != _playbackIntentVersion)
                return null;
            _activeNextCallbackCts = callbackCts;
        }

        try
        {
            return await nextCallback(callbackCts.Token)
                .WaitAsync(callbackCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (IsDisposed || !IsCurrentPlaybackIntent(intentVersion))
            {
                Serilog.Log.Debug("Radio next callback superseded by newer playback intent");
                return null;
            }
            if (isRetry)
                Serilog.Log.Warning("Radio next callback retry timed out");
            else
                Serilog.Log.Warning("Radio next callback timed out after {Seconds}s; falling back to playlist rotation", NextCallbackTimeout.TotalSeconds);
            return null;
        }
        catch (TimeoutException)
        {
            if (isRetry)
                Serilog.Log.Warning("Radio next callback retry timed out");
            else
                Serilog.Log.Warning("Radio next callback timed out after {Seconds}s; falling back to playlist rotation", NextCallbackTimeout.TotalSeconds);
            return null;
        }
        finally
        {
            lock (_playbackIntentGate)
            {
                if (ReferenceEquals(_activeNextCallbackCts, callbackCts))
                    _activeNextCallbackCts = null;
            }
        }
    }

    private CancellationTokenSource? DetachActiveNextCallbackUnsafe()
    {
        var cts = _activeNextCallbackCts;
        _activeNextCallbackCts = null;
        return cts;
    }

    private void CancelSupersededNextCallback(CancellationTokenSource? cts)
    {
        if (cts == null)
            return;
        SetNextAdvancePending(false);
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void SetNextAdvancePending(bool pending)
    {
        var next = pending ? 1 : 0;
        if (Interlocked.Exchange(ref _nextAdvancePending, next) == next)
            return;
        if (!IsDisposed)
            _nextAdvancePendingSubject.OnNext(pending);
    }

    private void CancelPendingPlayback()
    {
        // 停止/换列表必须连在途电台推荐一并作废：NextAsync 回调完成后只校验意图版本，
        // 不校验 requestId（PlayTrackCore 入场会铸造新 requestId），不递增则停止后
        // 迟到的推荐仍会开播。切模式经 SetRepeatMode→ClearPlaybackContextCore 的
        // "不作废在途推荐"语义不受影响（该路径不经此处）
        CancellationTokenSource? supersededNextCts;
        lock (_playbackIntentGate)
        {
            Interlocked.Increment(ref _playRequestId);
            DiscardPreparation();
            InterruptRadioAdvance();
            Volatile.Write(ref _recoveryScheduled, 0);
            _playbackIntentVersion++;
            _trackSelectionVersion++;
            supersededNextCts = DetachActiveNextCallbackUnsafe();
        }
        CancelPendingSlowRecovery();
        CancelSupersededNextCallback(supersededNextCts);
    }

    private void StartFadeIn()
    {
        _isFading = true;
        _fadeStepStart = Environment.TickCount64;
        _fadeTimer.Change(33, 33); // ~30fps
    }

    private long _fadeStepStart;
    private long _lastAdvanceMs;
    private Func<string, Task<string?>>? _urlResolver;
    private Func<Track, CancellationToken, Task<TrackUrlResolution?>>? _trackUrlResolver;
    private Func<Track, CancellationToken, Task<TrackUrlResolution?>>? _fallbackTrackUrlResolver;
    private Func<Track, CancellationToken, Task<TrackUrlResolution?>>? _slowFallbackTrackUrlResolver;
    private CancellationTokenSource? _slowRecoveryCts;
    internal TimeSpan SlowRecoveryTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public void SetSlowFallbackTrackUrlResolver(Func<Track, CancellationToken, Task<TrackUrlResolution?>> resolver)
    {
        if (!IsDisposed)
            _slowFallbackTrackUrlResolver = resolver;
    }

    private void CancelPendingSlowRecovery()
    {
        var previous = Interlocked.Exchange(ref _slowRecoveryCts, null);
        if (previous == null)
            return;
        try { previous.Cancel(); } catch { }
        try { previous.Dispose(); } catch { }
    }

    private bool TryStartSlowBackgroundRecovery(int index, Track track, int requestId, string fallbackFailureReason)
    {
        if (Music.MusicSourceBroker.IsPluginTrack(track.SourceId)) return false;
        var resolver = _slowFallbackTrackUrlResolver;
        if (resolver == null ||
            IsDisposed ||
            track.IsLiveStream ||
            track.IsPodcastEpisode ||
            string.IsNullOrWhiteSpace(track.SourceId) ||
            requestId != Volatile.Read(ref _playRequestId))
        {
            return false;
        }

        var slowCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var previous = Interlocked.Exchange(ref _slowRecoveryCts, slowCts);
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }

        // 在后台慢源解析前复制快照，严禁在结果尚未通过请求代次校验前改写共享 Track 实例
        var trackSnapshot = new Track
        {
            Id = track.Id,
            SourceId = track.SourceId,
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            Duration = track.Duration,
            ProviderMetadata = new Dictionary<string, string>(
                track.ProviderMetadata,
                StringComparer.OrdinalIgnoreCase)
        };

        _ = Task.Run(async () =>
        {
            var timedOut = false;
            var cancelledBeforeDispose = false;
            var failureReason = fallbackFailureReason;
            try
            {
                var resolution = await resolver(trackSnapshot, slowCts.Token)
                    .WaitAsync(SlowRecoveryTimeout, slowCts.Token)
                    .ConfigureAwait(false);
                if (resolution != null && !string.IsNullOrWhiteSpace(resolution.Url))
                {
                    var recovered = false;
                    lock (_playbackIntentGate)
                    {
                        if (!slowCts.IsCancellationRequested &&
                            !IsDisposed &&
                            requestId == Volatile.Read(ref _playRequestId) &&
                            IsPlaylistEntryAt(index, track))
                        {
                            var changedSource = ChangesSource(track, resolution);
                            ResetRecoveryPositionIfTimelineChanged(track, resolution);
                            ApplyTrackUrlResolution(track, resolution);
                            ResetAutomaticSkipGuard();
                            recovered = true;
                            Log.Information(
                                "Slow background recovery resolved {Track} via {SourceId}",
                                track.Title,
                                track.SourceId);
                            PlayTrack(index, isRetry: true, skipUrlRefresh: true, changedSource: changedSource);
                        }
                    }

                    if (recovered)
                        return;
                }
            }
            catch (OperationCanceledException) when (slowCts.IsCancellationRequested || IsDisposed)
            {
            }
            catch (TimeoutException)
            {
                timedOut = true;
                failureReason = "slow source recovery timed out";
                slowCts.Cancel();
                Log.Debug("Slow background recovery timed out for {Track}", trackSnapshot.Title);
            }
            catch (Exception ex)
            {
                failureReason = "slow source recovery failed";
                Log.Debug(ex, "Slow background recovery failed for {Track}", trackSnapshot.Title);
            }
            finally
            {
                cancelledBeforeDispose = slowCts.IsCancellationRequested;
                if (ReferenceEquals(Interlocked.CompareExchange(ref _slowRecoveryCts, null, slowCts), slowCts))
                    slowCts.Dispose();
            }

            if (!IsDisposed &&
                requestId == Volatile.Read(ref _playRequestId) &&
                (!cancelledBeforeDispose || timedOut))
            {
                ScheduleNextTrack(requestId, failureReason);
            }
        });
        return true;
    }

    internal Func<string, bool>? IsMusicProviderEnabled { get; set; }

    private readonly object _sessionBrokerGate = new();
    private Music.MusicSourceBroker? _sessionBroker;

    public void BindMusicSessions(Music.MusicSourceBroker broker)
    {
        lock (_sessionBrokerGate)
        {
            if (IsDisposed) return;
            if (_sessionBroker != null)
            {
                _sessionBroker.SessionInvalidated -= OnSessionInvalidated;
                _sessionBroker.ProviderConfigurationChanged -= OnProviderConfigurationChanged;
            }
            _sessionBroker = broker;
            DiscardPreparation();
            broker.SessionInvalidated += OnSessionInvalidated;
            broker.ProviderConfigurationChanged += OnProviderConfigurationChanged;
        }
    }

    private void OnProviderConfigurationChanged(object? sender, EventArgs args) => DiscardPreparation();

    private void OnSessionInvalidated(string provider)
    {
        DiscardPreparation();
        if (!Music.MusicSourceBroker.IsPluginTrack(provider)) return;
        lock (_playbackIntentGate)
        {
            if (CurrentTrack?.SourceId?.StartsWith(provider + ":", StringComparison.OrdinalIgnoreCase) == true)
                Stop();
        }
    }

    public void SetTrackUrlResolver(Func<Track, CancellationToken, Task<TrackUrlResolution?>> resolver)
    {
        if (!IsDisposed)
            _trackUrlResolver = resolver;
    }

    public void SetTrackUrlResolver(Func<Track, Task<string?>> resolver)
    {
        SetTrackUrlResolver(async (track, _) =>
        {
            var url = await resolver(track).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(url)
                ? null
                : new TrackUrlResolution(url, track.SourceId);
        });
    }

    public void SetFallbackTrackUrlResolver(Func<Track, CancellationToken, Task<TrackUrlResolution?>> resolver)
    {
        if (!IsDisposed)
            _fallbackTrackUrlResolver = resolver;
    }

    private void DoFadeStep()
    {
        if (!TryEnterNativeCallback())
            return;

        try
        {
            var elapsed = (Environment.TickCount64 - _fadeStepStart) / 1000.0;
            var progress = Math.Clamp(elapsed / CrossfadeSeconds, 0.0, 1.0);

            // 按实际目标音量淡入，避免音量均衡或 DJ 压低让淡入提前结束。
            var effectiveProgress = FadeInGain(progress, GetEffectiveVolumeRatio());
            QueuePlayerVolume((int)(_userVolume * effectiveProgress * 100));
            if (progress >= 1.0)
            {
                _isFading = false;
                QueuePlayerVolume((int)(_userVolume * GetEffectiveVolumeRatio() * 100));
                _fadeTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
        finally
        {
            ExitNativeCallback();
        }
    }

    private void NotifyTrackChanged()
    {
        if (!IsDisposed)
            _trackChangedSubject.OnNext(CurrentTrack);
    }

    internal void EmitPosition()
    {
        if (Interlocked.Exchange(ref _positionCallbackActive, 1) != 0)
        {
            if (Interlocked.Exchange(ref _positionOverlapWarningLogged, 1) == 0)
                Log.Warning("Skipping overlapping position callback; LibVLC position query is still running");
            return;
        }

        if (!TryEnterNativeCallback())
        {
            Volatile.Write(ref _positionCallbackActive, 0);
            return;
        }

        try
        {
            // 暂停时保留上次成功查询的位置，不再额外进入 LibVLC 原生调用。
            if (_currentState != PlaybackState.Playing)
                return;

            long pos;
            int generation;
            long remaining = 0;
            bool positionChanged;
            lock (_playerOperationGate)
            {
                if (IsDisposed || _currentState != PlaybackState.Playing)
                    return;

                var track = CurrentTrack;
                generation = Volatile.Read(ref _playRequestId);
                pos = track?.IsLiveStream == true
                    ? Math.Max(0, Environment.TickCount64 - _trackStartedAtMs)
                    : Math.Max(0, _engine.GetPositionMs());
                // 唤醒或断流前引擎可能短暂拿不到进度。主动拖回开头由 Seek 同步清零。
                if (pos == 0 && GetLastKnownPositionMs() > 0) return;
                if ((Continuous || FadeEnding) && track is { IsLiveStream: false, IsPodcastEpisode: false, IsPreviewStream: false })
                {
                    var duration = _engine.GetDurationMs();
                    if (FadeEnding) SetEndingRatio(TailGain(duration, pos));
                    if (duration <= 0) duration = (long)track.Duration.TotalMilliseconds;
                    remaining = duration - pos;
                }
                positionChanged = pos != Interlocked.Read(ref _lastPositionMs);
                if (positionChanged)
                {
                    Interlocked.Exchange(ref _lastPositionMs, pos);
                    if (track is { IsPodcastEpisode: true } podTrack)
                    {
                        lock (podTrack.ProviderMetadata)
                            podTrack.ProviderMetadata["resume_ms"] = pos.ToString(CultureInfo.InvariantCulture);
                    }
                }
            }
            if (positionChanged)
            {
                _positionChangedSubject.OnNext(TimeSpan.FromMilliseconds(pos));
                if (Continuous && remaining is > 0 and <= 12_000)
                    _ = PrepareNextAsync(generation);
            }

            if (pos >= RecoverySuccessStability.TotalMilliseconds ||
                Environment.TickCount64 - _trackStartedAtMs >= RecoverySuccessStability.TotalMilliseconds)
            {
                ResetAutomaticSkipGuard();
                TryCompleteRecoveryAfterStablePlayback();
            }

            // Let LibVLC EndReached decide when a track is really over.
            // Some online sources report unstable duration and can otherwise fade out far too early.
        }
        catch (Exception ex) when (IsDisposed)
        {
            Log.Debug(ex, "Ignoring position update during audio shutdown");
        }
        catch (Exception ex)
        {
            // System.Threading.Timer 会吞掉回调异常，这里不接住的话进度更新静默中断且无日志
            Log.Warning(ex, "Position update failed");
        }
        finally
        {
            ExitNativeCallback();
            Volatile.Write(ref _positionCallbackActive, 0);
            Volatile.Write(ref _positionOverlapWarningLogged, 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sessionBrokerGate)
        {
            if (_sessionBroker != null)
            {
                _sessionBroker.SessionInvalidated -= OnSessionInvalidated;
                _sessionBroker.ProviderConfigurationChanged -= OnProviderConfigurationChanged;
                _sessionBroker = null;
            }
        }
        lock (_volumeGate) Monitor.Pulse(_volumeGate);
        // 先切断所有会触碰原生播放器的入口。尤其是位置定时器必须在
        // WASAPI/LibVLC 释放前停止，否则关闭期间会不断堆积 get_Time 线程。
        CancelPendingPlayback();
        _lifetimeCts.Cancel();
        _nextCallback = null;
        _urlResolver = null;
        _trackUrlResolver = null;
        _fallbackTrackUrlResolver = null;
        _slowFallbackTrackUrlResolver = null;
        _currentState = PlaybackState.Stopped;
        _isFading = false;

        try { _fadeTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        try { _positionTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }

        _ttsDuckSub.Dispose();
        _ttsPauseSub.Dispose();

        // NAudio 的 Stop/Dispose 也可能等待设备线程，不能再从 Avalonia 关闭线程
        // 同步调用（音效的 WaveOutEvent 同理，不能例外）。后台任务会被原生清理
        // 流程统一等待；即使超过 UI 的等待上限，资源稍后恢复时仍会继续完成清理。
        _shutdownTtsCleanupTask = Task.Factory.StartNew(
            () =>
            {
                StopTtsInternal(notifyState: false);
                try { _ttsOutput.Dispose(); } catch (Exception ex) { Log.Debug(ex, "TTS output dispose failed during shutdown"); }
                _soundFxService?.Dispose();
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        _engine.Playing -= OnEnginePlaying;
        _engine.Paused -= OnEnginePaused;
        _engine.Stopped -= OnEngineStopped;
        _engine.EncounteredError -= OnEngineEncounteredError;
        _engine.EndReached -= OnEngineEndReached;
        _engine.LiveMetadataChanged -= OnEngineLiveMetadataChanged;
        _engine.MediaInfoParsed -= OnEngineMediaInfoParsed;
        _ttsOutput.LevelChanged -= OnTtsOutputLevelChanged;
        _ttsOutput.PlaybackStopped -= OnTtsOutputPlaybackStopped;
        _spectrumSource.SpectrumReady -= OnSpectrumReady;
        BeginNativeCleanup();

        // LibVLC 和 WASAPI 都可能在原生 Dispose 中等待设备/回调线程。
        // 将它们放入后台专用线程，并设置上限，不能再阻塞 Avalonia 关闭线程。
        var nativeCleanup = Task.Factory.StartNew(
            DisposeNativeResourcesAndComplete,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        if (!nativeCleanup.Wait(NativeCleanupTimeout))
            Log.Warning("Audio native resources did not finish disposing within {Seconds}s; shutdown will continue", NativeCleanupTimeout.TotalSeconds);
    }

    private void DisposeNativeResourcesAndComplete()
    {
        // 有原生调用卡住时，绝不能为了清理而并发 Dispose LibVLC；这会把卡死升级为
        // 原生崩溃。UI 只等待有限时间，但后台清理会继续等待回调真正退出，避免回调
        // 在 2 秒后恢复时永久错过释放机会。
        if (!_nativeCallbacksDrained.Wait(NativeCleanupTimeout))
        {
            Log.Warning(
                "Audio native callback did not drain within {Seconds}s; cleanup will continue in background",
                NativeCleanupTimeout.TotalSeconds);
            _nativeCallbacksDrained.Wait();
            Log.Information("Audio native callbacks drained; resuming deferred cleanup");
        }

        try
        {
            DisposeNativeResources();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unexpected audio native cleanup failure");
        }
        finally
        {
            CompleteManagedCleanup();
        }
    }

    private void DisposeNativeResources()
    {
        var playerCleanup = Task.Factory.StartNew(
            DisposePlayerResources,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        var spectrumCleanup = Task.Factory.StartNew(
            DisposeSpectrumResources,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        // Playing callbacks have drained. Include their pending writes in the existing bounded shutdown.
        var historyCleanup = RecentMusic?.DrainAsync() ?? Task.CompletedTask;
        var ttsCleanup = _shutdownTtsCleanupTask;
        Task[] cleanupTasks = ttsCleanup == null
            ? new[] { playerCleanup, spectrumCleanup, historyCleanup }
            : new[] { playerCleanup, spectrumCleanup, ttsCleanup, historyCleanup };

        try
        {
            Task.WaitAll(cleanupTasks);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "One or more audio native cleanup tasks failed");
        }
    }

    private void DisposePlayerResources()
    {
        lock (_playerOperationGate)
        {
            try
            {
                _engine.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Playback engine dispose failed during shutdown");
            }
        }
    }

    private void DisposeSpectrumResources()
    {
        try
        {
            _spectrumSource.Dispose();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Spectrum source dispose failed during shutdown");
        }
    }

    private readonly Subject<bool> _ttsStateSubject = new();

    public void PlayTtsAudio(byte[] audioData)
    {
        lock (_ttsOperationGate)
        {
            PlayTtsAudioCore(audioData);
        }
    }

    private void PlayTtsAudioCore(byte[] audioData)
    {
        if (IsDisposed)
            return;

        try
        {
            StopTtsInternalCore(notifyState: false);
            var ext = DetectTtsAudioExtension(audioData);
            var sessionId = Interlocked.Increment(ref _ttsSessionId);

            if (IsDisposed)
            {
                StopTtsInternalCore(notifyState: false);
                return;
            }

            if (IsRadioSoundFxEnabled)
            {
                _soundFxService.PlayFx(RadioFxKind.TuningSweep);
            }

            _ttsStateSubject.OnNext(true);
            _ttsOutput.Start(audioData, ext, sessionId, _userVolume);

            if (IsDisposed)
            {
                StopTtsInternalCore(notifyState: false);
            }
        }
        catch (Exception ex)
        {
            StopTtsInternalCore(notifyState: false);
            if (!IsDisposed)
            {
                _ttsStateSubject.OnNext(false);
                _ttsErrorSubject.OnNext(AppLanguage.T(
                    "语音播放设备不可用，请检查系统默认输出设备或关闭语音播报。",
                    "The voice playback device is unavailable. Check the default output device or turn off voice playback."));
            }
            Log.Warning(ex, "Failed to play TTS audio");
        }
    }

    internal static string DetectTtsAudioExtension(byte[] audioData)
    {
        if (audioData != null && audioData.Length >= 12)
        {
            if (audioData[0] == (byte)'R' && audioData[1] == (byte)'I' &&
                audioData[2] == (byte)'F' && audioData[3] == (byte)'F' &&
                audioData[8] == (byte)'W' && audioData[9] == (byte)'A' &&
                audioData[10] == (byte)'V' && audioData[11] == (byte)'E')
            {
                return ".wav";
            }

            if (audioData[0] == (byte)'O' && audioData[1] == (byte)'g' &&
                audioData[2] == (byte)'g' && audioData[3] == (byte)'S')
            {
                return ".ogg";
            }

            if (audioData[0] == (byte)'f' && audioData[1] == (byte)'L' &&
                audioData[2] == (byte)'a' && audioData[3] == (byte)'C')
            {
                return ".flac";
            }
        }

        return ".mp3";
    }

    private void OnTtsOutputLevelChanged(float level)
    {
        if (!IsDisposed)
            TtsLevelChanged?.Invoke(level);
    }

    private void OnTtsOutputPlaybackStopped(int sessionId, Exception? exception)
    {
        if (IsDisposed)
            return;

        lock (_ttsStateGate)
        {
            // StopTtsInternal increments _ttsSessionId so any late callback from an older
            // session cannot corrupt a newer TTS session.
            if (_ttsSessionId != sessionId)
                return;

            _ttsWasPlayingWhenMusicPaused = false;
        }

        if (!IsDisposed)
            _ttsStateSubject.OnNext(false);
    }

    public void StopTts()
    {
        if (IsDisposed)
            return;

        StopTtsInternal(notifyState: true);
        Log.Information("TTS playback stopped");
    }

    private void StopTtsInternal(bool notifyState)
    {
        lock (_ttsOperationGate)
        {
            StopTtsInternalCore(notifyState);
        }
    }

    private void StopTtsInternalCore(bool notifyState)
    {
        lock (_ttsStateGate)
        {
            Interlocked.Increment(ref _ttsSessionId);
            _ttsWasPlayingWhenMusicPaused = false;
        }

        _ttsOutput.Stop();

        if (notifyState && !IsDisposed)
            _ttsStateSubject.OnNext(false);
    }
}
