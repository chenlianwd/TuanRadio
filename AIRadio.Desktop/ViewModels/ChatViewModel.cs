using ReactiveUI;
using ReactiveUI.SourceGenerators;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using ReactiveCommand = ReactiveUI.ReactiveCommand;

namespace AIRadio.Desktop.ViewModels;

public partial class ChatViewModel : ViewModelBase, IDisposable
{
    private readonly IDJService _djService;
    private readonly IAudioService _audioService;
    private readonly IMusicSearchService _musicSearchService;
    private readonly ISttService _sttService;
    private readonly IRecommendationService? _recommendationService;
    private readonly IListeningProfileService? _listeningProfile;
    private readonly IDisposable _ttsSub;
    private readonly IDisposable _ttsCommandSub;
    // DJ 指令的统一串行执行队列（Concat）：多条来源（TTS 结束/失败兑现、新消息承诺兑现）共用
    private readonly System.Reactive.Subjects.Subject<string> _commandQueue = new();
    private readonly IDisposable _commandQueueSub;
    private readonly IDisposable _ttsErrorSub;
    private readonly IDisposable _stateSub;
    private readonly IDisposable _sttProgressSub;
    private readonly Action _onLanguageChanged;
    private string? _pendingCommand;
    // 指令挂起后、对应 TTS 真实开播（PlayTtsAudio 同步发出 true）前置位；
    // 只有见过本次开播的 false 才允许消费指令，防陈旧结束通知提前切歌
    private bool _pendingCommandSpeechStarted;
    private Track? _pendingRecommendedTrack;

    private RecordingSession? _activeRecording;
    // 跨平台语音录制器注入点（优先使用；未注入时退回桌面 NAudio 实现并尊重 RecordingDeviceFactory）
    internal IVoiceRecorder? VoiceRecorder { get; set; }
    // 录音设备注入点：headless 测试注入假设备，避免触碰真实麦克风（会打开设备直到进程退出）
    internal Func<IWaveIn>? RecordingDeviceFactory { get; set; }
    // 「未配置」首次撞上闲聊时请求主窗口打开向导（主窗口赋值；会话内只触发一次）
    internal Action? AiSetupRequested { get; set; }
    internal Action? StationTasteChanged { get; set; }
    // AI DJ 对话式设置控制器（由 MainWindowViewModel 注入；null 时仅解析不执行）
    internal IDjSettingController? SettingController { get; set; }
    private int EffectiveDefaultCuratedSetSize => Math.Clamp(
        SettingController?.CuratedSetSize ?? DefaultCuratedSetSize,
        MinCuratedSetSize,
        MaxCuratedSetSize);
    private int _aiSetupPromptShownThisSession;
    // 最短录音时长与有效音量门限（internal 供测试覆盖，默认防误触点击与静音幻觉）
    internal TimeSpan MinRecordingDuration { get; set; } = TimeSpan.FromMilliseconds(300);
    internal int MinRecordedBytes { get; set; } = 3200; // 16kHz 16-bit mono 约 100ms
    internal int MinPeakAmplitude { get; set; } = 180;
    internal TimeSpan MaxRecordingDuration { get; set; } = TimeSpan.FromSeconds(60);
    private bool _isPlayingSong;
    private bool _sendAfterHoldToTalk;
    // 对话模式空识别后待 IsRecognizing 复位再重启监听：识别未结束时直接调
    // StartListening 会被其 IsRecognizing 早退否决，监听循环就此中断
    private bool _restartConversationListening;
    private const int MaxChatMessages = 200;
    private const string PlaySetCommandPrefix = "play_set:";
    // 一组点播的首数上下限与解析器共用一份（控制块在核心库解析）
    private const int DefaultCuratedSetSize = DjChatReplyParser.DefaultPlaySetSize;
    private const int MinCuratedSetSize = DjChatReplyParser.MinPlaySetSize;
    private const int MaxCuratedSetSize = DjChatReplyParser.MaxPlaySetSize;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private int _disposed;
    [Reactive] public partial bool HasFailure { get; set; }
    private bool _isStatusNoticeDismissed;
    // 保留未本地化的原始失败信息，语言切换时按当前语言重译常驻/可召回通知
    private ApiFailureInfo? _failureInfo;
    private SttProgress _lastSttProgress = new(SttStage.Idle);
    private IDisposable? _statusAutoDismissSub;

    private sealed class RecordingSession
    {
        public IVoiceRecorderSession? RecorderSession { get; set; }
        public required string WavPath { get; init; }
        public long StartTimestamp { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
        public volatile bool CancelRequested;
        public volatile bool StopInitiated;
        public Timer? MaxDurationTimer;
    }

    public ObservableCollection<ChatMessage> Messages { get; } = new();

    [Reactive] public partial string InputText { get; set; } = string.Empty;
    [Reactive] public partial bool IsProcessing { get; set; }
    [Reactive] public partial bool IsListening { get; set; }
    [Reactive] public partial bool IsCancellingVoice { get; set; }
    [Reactive] public partial bool IsRecognizing { get; set; }
    [Reactive] public partial string RecognizingStatusText { get; set; } = string.Empty;
    [Reactive] public partial bool IsSpeaking { get; set; }
    [Reactive] public partial bool IsConversationMode { get; set; }
    [Reactive] public partial string DjEmotion { get; set; } = "neutral";
    [Reactive] public partial string StatusHeadline { get; set; } = string.Empty;
    [Reactive] public partial string StatusDetail { get; set; } = string.Empty;
    [Reactive] public partial string StatusRecoveryHint { get; set; } = string.Empty;
    [Reactive] public partial bool ShowStatusNotice { get; set; }
    [Reactive] public partial bool ShowStatusRecall { get; set; }

    public event Action<string, string>? DjVisualCue; // expression, motion

    /// <summary>TTS 播放链实时峰值转发（AudioService 播放线程 → MainWindow 说话徽章辉光）。</summary>
    public event Action<float>? TtsLevelChanged;

    private void OnTtsLevelFromService(float level) => TtsLevelChanged?.Invoke(level);

    public ReactiveCommand<Unit, Unit> SendMessageCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleVoiceInputCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleConversationModeCommand { get; }
    public ReactiveCommand<Unit, Unit> DismissStatusNoticeCommand { get; }
    public ReactiveCommand<Unit, Unit> RestoreStatusNoticeCommand { get; }
    public ReactiveCommand<ChatSettingActionGroup, Unit> ConfirmSettingGroupCommand { get; }
    public ReactiveCommand<ChatSettingActionGroup, Unit> CancelSettingGroupCommand { get; }
    public ReactiveCommand<ChatSettingActionGroup, Unit> RevertSettingGroupCommand { get; }

    public ChatViewModel(IDJService djService, IAudioService audioService, IMusicSearchService musicSearchService, ISttService sttService, IRecommendationService? recommendationService = null, IListeningProfileService? listeningProfile = null)
    {
        _djService = djService;
        _audioService = audioService;
        _musicSearchService = musicSearchService;
        _sttService = sttService;
        _recommendationService = recommendationService;
        _listeningProfile = listeningProfile;

        SendMessageCommand = ReactiveCommand.CreateFromTask(
            SendMessageAsync,
            this.WhenAnyValue(x => x.IsProcessing)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Select(p => !p));

        ToggleVoiceInputCommand = ReactiveCommand.Create(ToggleVoiceInput);
        ToggleConversationModeCommand = ReactiveCommand.Create(ToggleConversationMode);
        DismissStatusNoticeCommand = ReactiveCommand.Create(DismissStatusNotice);
        RestoreStatusNoticeCommand = ReactiveCommand.Create(RestoreStatusNotice);
        ConfirmSettingGroupCommand = ReactiveCommand.CreateFromTask<ChatSettingActionGroup>(async group =>
        {
            if (group != null && SettingController != null)
                await SettingController.ConfirmGroupAsync(group, _lifetimeCts.Token);
        });
        CancelSettingGroupCommand = ReactiveCommand.Create<ChatSettingActionGroup>(group =>
        {
            if (group != null)
                SettingController?.CancelGroup(group);
        });
        RevertSettingGroupCommand = ReactiveCommand.CreateFromTask<ChatSettingActionGroup>(async group =>
        {
            if (group != null && SettingController != null)
                await SettingController.RevertGroupAsync(group, _lifetimeCts.Token);
        });

        // Listen for TTS completion to play song AFTER TTS finishes
        _ttsSub = _audioService.TtsStateChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(playing =>
            {
                IsSpeaking = playing;
                RefreshStatus();
            });

        _audioService.TtsLevelChanged += OnTtsLevelFromService;

        // Handle pending command after TTS ends (separate subscription to avoid async void).
        // pending 在语音生成的网络等待期间就已挂上，期间任何别的 TTS 结束通知（如上一段
        // DJ 串场播完、StopTts 收尾）都不得提前触发切歌：必须等本次播报真实开播过
        // 指令执行统一走 _commandQueue（Concat 串行化）：TTS 结束消费、TTS 失败兑现、
        // 新消息到达时的承诺兑现三条来源共用，避免相邻指令并发执行互相覆盖切歌
        _commandQueueSub = _commandQueue
            .Select(cmd => Observable.FromAsync(() => ExecuteCommandAsync(cmd)))
            .Concat()
            .Subscribe(
                _ => { },
                ex => Log.Warning(ex, "Command queue subscription failed"));

        _ttsCommandSub = _audioService.TtsStateChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Where(playing => !playing && _pendingCommand != null && _pendingCommandSpeechStarted)
            .Subscribe(_ =>
            {
                var cmd = _pendingCommand!;
                _pendingCommand = null;
                _pendingCommandSpeechStarted = false;
                _commandQueue.OnNext(cmd);
            });

        _ttsErrorSub = _audioService.TtsError
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(message =>
            {
                SetFailureNotice(new ApiFailureInfo(
                    ApiFailureKind.InvalidResponse,
                    AppLanguage.T("语音播放失败", "Voice playback failed"),
                    message,
                    AppLanguage.T("可以在设置里暂时关闭语音播报，或检查系统默认音频输出设备。", "You can turn off voice playback in Settings for now, or check the default audio output device.")));

                // TTS failed — still execute pending command so user action is not lost.
                // 与消费订阅同门：只处理"本次播报已开播"的失败，避免陈旧错误吞掉挂起指令
                if (_pendingCommand != null && _pendingCommandSpeechStarted)
                {
                    var cmd = _pendingCommand;
                    _pendingCommand = null;
                    _pendingCommandSpeechStarted = false;
                    _commandQueue.OnNext(cmd);
                }
            });

        // Listen for track end to restart listening in conversation mode
        _stateSub = _audioService.StateChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(state =>
            {
                if (IsConversationMode && !IsProcessing && !IsListening &&
                    state == Models.PlaybackState.Ended)
                {
                    StartListening();
                }
            });

        RecognizingStatusText = AppLanguage.Get("S_Transcribing");
        _sttProgressSub = (_sttService.ProgressChanged ?? Observable.Empty<SttProgress>())
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(progress =>
            {
                _lastSttProgress = progress;
                RecognizingStatusText = FormatSttProgressText(progress);
            });

        _onLanguageChanged = () =>
        {
            foreach (var message in Messages)
                message.RefreshLocalization();
            if (HasFailure && _failureInfo != null)
            {
                var localized = ApiFailureLocalization.ForCurrentLanguage(_failureInfo);
                StatusHeadline = localized.Title;
                StatusDetail = localized.Detail;
                StatusRecoveryHint = localized.RecoveryHint;
            }
            RecognizingStatusText = FormatSttProgressText(_lastSttProgress);
            RefreshStatus();
        };
        AppLanguage.Changed += _onLanguageChanged;
    }

    public void AddAssistantMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        AddMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            Content = text
        });
    }

    private void AddMessage(ChatMessage message)
    {
        // 助手气泡署当前 DJ 实名与稳定 ID：入列时落快照，历史气泡保留发言时的名字与像素头像，
        // 切换主播不回溯改名/变脸；署名为空（DJ 名不可得）时回退通用"AI 主播"标签与兜底麦克风头像
        if (message.Role == MessageRole.Assistant)
        {
            if (string.IsNullOrWhiteSpace(message.AuthorName))
            {
                var author = _djService.DjName;
                if (!string.IsNullOrWhiteSpace(author))
                    message.AuthorName = author;
            }
            if (string.IsNullOrWhiteSpace(message.AuthorId))
            {
                var authorId = _djService.DjId;
                if (!string.IsNullOrWhiteSpace(authorId))
                    message.AuthorId = authorId;
            }
        }
        Messages.Add(message);
        // UI 集合不设上限会让长电台会话内存缓慢膨胀、语言切换的全量刷新越来越慢
        while (Messages.Count > MaxChatMessages)
            Messages.RemoveAt(0);
    }

    /// <summary>将对话记录格式化为带发言人前缀的纯文本（供「复制全部对话」写入剪贴板）。</summary>
    public static string FormatConversation(IEnumerable<ChatMessage> messages)
    {
        if (messages == null)
            return string.Empty;

        return string.Join(
            Environment.NewLine + Environment.NewLine,
            messages
                .Where(m => m != null && !string.IsNullOrWhiteSpace(m.Content))
                .Select(m => string.IsNullOrWhiteSpace(m.SenderName)
                    ? m.Content.Trim()
                    : $"{m.SenderName}: {m.Content.Trim()}"));
    }

    private void ToggleVoiceInput()
    {
        if (IsConversationMode)
        {
            IsConversationMode = false;
            StopListening();
            return;
        }
        if (IsListening)
            StopListening();
        else
            StartListening();
    }

    /// <summary>
    /// 按住说话开始。返回是否真正开始录音：AI 回复中/识别中被拒时必须让调用方知道，
    /// 否则按压视觉照常出现却始终没有识别，用户会当成"按住说话坏了"。
    /// </summary>
    public bool BeginHoldToTalk()
    {
        if (IsListening || IsRecognizing || IsProcessing)
        {
            Log.Information(
                "Hold-to-talk rejected: listening={IsListening} recognizing={IsRecognizing} processing={IsProcessing}",
                IsListening, IsRecognizing, IsProcessing);
            return false;
        }

        _sendAfterHoldToTalk = true;
        StartListening();
        if (!IsListening)
            _sendAfterHoldToTalk = false;
        return IsListening;
    }

    public void EndHoldToTalk()
    {
        IsCancellingVoice = false;
        if (IsListening)
            StopListening(cancel: false);
    }

    /// <summary>取消本次按住说话：丢弃录音文件，不进入识别与发送链路。</summary>
    public void CancelHoldToTalk()
    {
        IsCancellingVoice = false;
        _sendAfterHoldToTalk = false;
        if (IsListening)
            StopListening(cancel: true);
    }

    private void ToggleConversationMode()
    {
        if (IsConversationMode)
        {
            IsConversationMode = false;
            StopListening(cancel: true);
        }
        else
        {
            IsConversationMode = true;
            StartListening();
        }
    }

    private static string FormatSttProgressText(SttProgress progress) => progress.Stage switch
    {
        SttStage.DownloadingModel when progress.DownloadProgress is { } p =>
            AppLanguage.T(
                $"正在下载语音模型 ({Math.Clamp((int)Math.Round(p * 100), 0, 100)}%)…",
                $"Downloading speech model ({Math.Clamp((int)Math.Round(p * 100), 0, 100)}%)…"),
        SttStage.DownloadingModel =>
            AppLanguage.T("正在下载语音模型…", "Downloading speech model…"),
        SttStage.LoadingModel =>
            AppLanguage.T("正在加载语音模型…", "Loading speech model…"),
        _ => AppLanguage.Get("S_Transcribing")
    };

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Avalonia.Application.Current == null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private void StartListening()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // 识别进行中不允许重启录音：旧识别完成回调会按旧结果覆盖输入框并可能重复自动发送
        if (IsRecognizing)
            return;

        string? wavPath = null;
        RecordingSession? session = null;
        try
        {
            // 按住说话即刻打断正在播报的 DJ TTS 并压低背景音乐，避免外放回声污染识别
            _audioService.StopTts();
            _audioService.SetVoiceCaptureActive(true);

            wavPath = Path.Combine(Path.GetTempPath(), $"stt_{Guid.NewGuid():N}.wav");
            session = new RecordingSession
            {
                WavPath = wavPath
            };
            _activeRecording = session;

            var recorder = VoiceRecorder ?? new NaudioVoiceRecorder(RecordingDeviceFactory);
            session.RecorderSession = recorder.StartRecording(wavPath, result =>
            {
                session.MaxDurationTimer?.Dispose();
                session.MaxDurationTimer = null;

                if (ReferenceEquals(_activeRecording, session))
                    _activeRecording = null;

                _audioService.SetVoiceCaptureActive(false);

                if (Volatile.Read(ref _disposed) != 0)
                {
                    TryDeleteFile(session.WavPath);
                    return;
                }

                if (session.CancelRequested)
                {
                    TryDeleteFile(session.WavPath);
                    _ = RunOnUiThreadAsync(() =>
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            return;
                        IsListening = false;
                        IsCancellingVoice = false;
                        IsRecognizing = false;
                        _sendAfterHoldToTalk = false;
                        RefreshStatus();
                    });
                    return;
                }

                if (result.Error != null)
                {
                    Log.Warning(result.Error, "Mic recording stopped unexpectedly");
                    TryDeleteFile(session.WavPath);
                    _ = RunOnUiThreadAsync(() =>
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            return;
                        IsListening = false;
                        IsCancellingVoice = false;
                        IsRecognizing = false;
                        _sendAfterHoldToTalk = false;
                        SetFailureNotice(new ApiFailureInfo(
                            ApiFailureKind.Unknown,
                            AppLanguage.T("录音意外中断", "Recording interrupted"),
                            AppLanguage.T("麦克风连接意外断开或录音设备出错。", "The microphone disconnected or encountered an error during recording."),
                            AppLanguage.T("请检查麦克风设备连接后重试。", "Check your microphone connection and try again.")));
                    });
                    return;
                }

                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(session.StartTimestamp);
                var recordedBytes = result.RecordedBytes;
                var peakAmplitude = result.PeakAmplitude;

                var tooShort = elapsed < MinRecordingDuration || recordedBytes < MinRecordedBytes;
                var tooQuiet = !tooShort && peakAmplitude < MinPeakAmplitude;
                if (tooShort || tooQuiet)
                {
                    Log.Information(
                        "Skipping STT for {Reason}: elapsed={ElapsedMs}ms bytes={Bytes} peak={Peak}",
                        tooShort ? "short-press" : "silence",
                        (int)elapsed.TotalMilliseconds,
                        recordedBytes,
                        peakAmplitude);
                    TryDeleteFile(session.WavPath);
                    _ = RunOnUiThreadAsync(() =>
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            return;
                        IsListening = false;
                        IsCancellingVoice = false;
                        IsRecognizing = false;
                        _sendAfterHoldToTalk = false;
                        if (tooShort)
                        {
                            SetFailureNotice(new ApiFailureInfo(
                                ApiFailureKind.InvalidResponse,
                                AppLanguage.T("说话时间太短", "Recording too short"),
                                AppLanguage.T("按住麦克风按钮说话后再松开，轻触不会触发识别。", "Hold the microphone button while speaking, then release."),
                                AppLanguage.T("按住按钮说一句话后再松开。", "Press and hold the button while speaking.")));
                        }
                        else
                        {
                            SetFailureNotice(new ApiFailureInfo(
                                ApiFailureKind.InvalidResponse,
                                AppLanguage.T("未检测到声音", "No sound detected"),
                                AppLanguage.T("录音中没有采集到明显人声。", "No clear voice audio was captured."),
                                AppLanguage.T("请检查麦克风是否静音、系统输入音量或默认录音设备。", "Check that your microphone is not muted and is set as the default input device.")));
                        }
                    });
                    return;
                }

                if (!session.StopInitiated)
                {
                    // 设备在用户松手前自行停止且录到了有效音频：主动切到识别态避免界面滞留录音中
                    _ = RunOnUiThreadAsync(() =>
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            return;
                        IsListening = false;
                        IsCancellingVoice = false;
                        IsRecognizing = true;
                        RecognizingStatusText = AppLanguage.Get("S_Transcribing");
                        RefreshStatus();
                    });
                }

                _ = RecognizeFromWavAsync(session.WavPath, _lifetimeCts.Token).ContinueWith(
                    t => Log.Warning(t.Exception, "RecognizeFromWav failed"),
                    TaskContinuationOptions.OnlyOnFaulted);
            });

            if (MaxRecordingDuration > TimeSpan.Zero && MaxRecordingDuration != Timeout.InfiniteTimeSpan)
            {
                session.MaxDurationTimer = new Timer(_ =>
                {
                    if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(_activeRecording, session))
                        return;
                    _ = RunOnUiThreadAsync(() =>
                    {
                        if (Volatile.Read(ref _disposed) == 0 && ReferenceEquals(_activeRecording, session) && IsListening)
                        {
                            Log.Information("Max recording duration reached ({Seconds}s); auto-stopping", MaxRecordingDuration.TotalSeconds);
                            EndHoldToTalk();
                        }
                    });
                }, null, MaxRecordingDuration, Timeout.InfiniteTimeSpan);
            }

            // 开启新一轮语音输入即翻篇旧失败通知，避免用户随后取消录音时旧提示复活
            _statusAutoDismissSub?.Dispose();
            _statusAutoDismissSub = null;
            HasFailure = false;
            _failureInfo = null;
            _isStatusNoticeDismissed = false;

            IsListening = true;
            IsCancellingVoice = false;
            IsRecognizing = false;
            RefreshStatus();
            Log.Information("Mic recording started");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to start mic recording");
            _audioService.SetVoiceCaptureActive(false);
            if (session != null)
            {
                session.MaxDurationTimer?.Dispose();
                session.MaxDurationTimer = null;
                try { session.RecorderSession?.Dispose(); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(wavPath))
                TryDeleteFile(wavPath);
            if (session != null && ReferenceEquals(_activeRecording, session))
                _activeRecording = null;
            IsListening = false;
            IsCancellingVoice = false;
            IsRecognizing = false;
            SetFailureNotice(new ApiFailureInfo(
                ApiFailureKind.Unknown,
                AppLanguage.T("无法启动麦克风", "Unable to start microphone"),
                AppLanguage.T("未能打开系统录音设备，可能未接入麦克风或系统隐私权限未允许访问。", "Could not open a recording device. No microphone may be connected or microphone permission is denied."),
                AppLanguage.T("检查麦克风连接及 Windows 设置 → 隐私和安全性 → 麦克风权限后重试。", "Check your microphone connection and Windows Settings → Privacy & security → Microphone, then retry.")));
        }
    }

    private void StopListening(bool cancel = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var session = _activeRecording;
        if (session == null)
        {
            // 设备已提前断开清理：直接复位，切忌把 IsRecognizing 置 true 导致永久卡死
            IsListening = false;
            IsCancellingVoice = false;
            _audioService.SetVoiceCaptureActive(false);
            RefreshStatus();
            return;
        }

        try
        {
            session.MaxDurationTimer?.Dispose();
            session.MaxDurationTimer = null;
            if (cancel)
                session.CancelRequested = true;
            session.StopInitiated = true;

            // 先切换状态再调 StopRecording()：防止同步触发 RecordingStopped 的实现反向覆盖 IsRecognizing
            IsListening = false;
            IsCancellingVoice = false;
            if (!cancel)
            {
                IsRecognizing = true;
                RecognizingStatusText = AppLanguage.Get("S_Transcribing");
            }
            _audioService.SetVoiceCaptureActive(false);
            RefreshStatus();

            session.RecorderSession?.StopRecording();
            Log.Information(cancel ? "Mic recording cancelled" : "Mic recording stopped");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error stopping mic");
            _audioService.SetVoiceCaptureActive(false);
            IsListening = false;
            IsCancellingVoice = false;
            IsRecognizing = false;
            RefreshStatus();
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to delete temp file");
        }
    }

    private async Task RecognizeFromWavAsync(string wavPath, CancellationToken cancellationToken)
    {
        try
        {
            var text = await _sttService.TranscribeAsync(wavPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(text))
            {
                // Whisper base 中文同音错误率高，原始文本进点歌/搜索链路前先纠错（失败回退原文）
                var corrected = await _djService.CorrectTranscriptionAsync(text, cancellationToken);
                if (!string.IsNullOrWhiteSpace(corrected) && corrected != text)
                {
                    Log.Information("Transcript corrected: {Raw} -> {Corrected}", text, corrected);
                    text = corrected;
                }

                var sendAfterRecognition = false;
                await RunOnUiThreadAsync(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;

                    InputText = text;
                    sendAfterRecognition = IsConversationMode || _sendAfterHoldToTalk;
                });
                Log.Information("Speech recognized: {Text}", text);

                // Hold-to-talk should feel like talking to the DJ directly.
                if (sendAfterRecognition)
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            return;

                        if (IsProcessing)
                        {
                            // AI 仍在回复：拦住并发发送（Execute 不检查 canExecute），
                            // 识别文本留在输入框，当前回复结束后可手动发送
                            return;
                        }

                        SendMessageCommand.Execute().Subscribe(
                            _ => { },
                            error => Log.Warning(error, "Voice message send failed"));
                    });
                }
            }
            else
            {
                var sttFailure = _sttService.LastFailure;
                Log.Warning("No speech recognized (hasFailure={HasFailure})", sttFailure != null);
                await RunOnUiThreadAsync(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;

                    if (sttFailure != null)
                    {
                        SetFailureNotice(sttFailure);
                    }
                    else if (IsConversationMode)
                    {
                        _restartConversationListening = true; // 复位 IsRecognizing 后由 finally 重启
                    }
                    else
                    {
                        SetFailureNotice(new ApiFailureInfo(
                            ApiFailureKind.InvalidResponse,
                            AppLanguage.T("未识别到清晰语音", "No clear speech recognized"),
                            AppLanguage.T("未能从这段录音中识别出有效文字。", "Could not recognize any clear speech from the recording."),
                            AppLanguage.T("请靠近麦克风清晰说话后重试。", "Move closer to the microphone and try speaking clearly again.")));
                    }
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Debug("Speech recognition cancelled");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Speech recognition failed");
            var failure = ApiFailureInfo.FromException(ex);
            await RunOnUiThreadAsync(() =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                SetFailureNotice(failure);
            });
        }
        finally
        {
            try
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;

                    IsRecognizing = false;
                    _lastSttProgress = new SttProgress(SttStage.Idle);
                    RecognizingStatusText = AppLanguage.Get("S_Transcribing");
                    RefreshStatus();
                    _sendAfterHoldToTalk = false;
                    if (_restartConversationListening && IsConversationMode)
                    {
                        _restartConversationListening = false;
                        StartListening();
                    }
                });
            }
            catch (Exception ex) { Log.Debug(ex, "Failed to update STT state during shutdown"); }
            TryDeleteFile(wavPath);
        }
    }

    private async Task SendMessageAsync()
    {
        // 语音自动发送经 Execute() 进入，不经过 canExecute：这里必须自防重入，
        // 否则与进行中的请求并发——双份 LLM 交错、TTS 互相截断、挂起状态被后到者清空
        if (IsProcessing)
            return;
        if (string.IsNullOrWhiteSpace(InputText)) return;

        var userMsg = new ChatMessage
        {
            Role = MessageRole.User,
            Content = InputText
        };
        AddMessage(userMsg);
        var text = InputText;
        InputText = string.Empty;
        // 听众性格画像喂料：用户消息是最直接的性格信号（点歌 vs 闲聊、语气、话题），入库由
        // 服务端统一消毒截断。点歌短路/LLM 失败路径同样喂——与 _lastListenerTopic 只记成功
        // 路径不同：那怕兜底回声污染 DJ 输出，这是聚合统计；语音路径经纠错后写回输入框，
        // 天然记录纠错版。归纳触发由服务内部水位/退避把关（微秒级检查，每次调用无害）。
        var taste = _recommendationService is RecommendationService ? StationTasteRules.Parse(text) : null;
        var stationFeedback = _recommendationService is RecommendationService && RecommendationService.IsStationFeedback(text);
        var companionReply = StationCompanion.ReplyAsync(text, _djService.DjId, _listeningProfile, _audioService,
            () => _recommendationService is RecommendationService radio ? radio.RemainingProgram() : _recommendationService?.CurrentProgram);
        IsProcessing = true;
        RefreshStatus();
        // 上一轮 DJ 已承诺的播放动作不能随新消息静默丢弃：说"播放晴天"后在播报期间
        // 追加消息是常见交互，此时立即兑现承诺（TTS 马上会被停止，不再等播报结束）
        if (_pendingCommand != null)
        {
            var cmd = _pendingCommand;
            _pendingCommand = null;
            _pendingCommandSpeechStarted = false;
            if (cmd != "play_recommended")
                _pendingRecommendedTrack = null; // play_recommended 由 PlayPendingRecommendedTrack 自行消费
            // 经统一指令队列串行执行：直接 fire-and-forget 会与后续指令并发，
            // 被 _isPlayingSong 守卫静默吞掉（用户要 B 听到 A）
            _commandQueue.OnNext(cmd);
        }
        else
        {
            _pendingRecommendedTrack = null;
        }
        // 上一轮播报未结束就发新消息时，门会残留 true：不在新一轮开头复位会让
        // "先见 true"门失效，语音生成窗口内的陈旧 TTS 结束通知又会提前消费新指令
        _pendingCommandSpeechStarted = false;

        try
        {
            var note = await companionReply;
            if (taste == null && !stationFeedback && note == null)
            {
                _listeningProfile?.RecordListenerChat(text);
                _ = _listeningProfile?.RefreshImpressionAsync(_lifetimeCts.Token);
            }
            await DjTtsInterop.StopTtsWithoutBlockingUiAsync(_audioService, _lifetimeCts.Token);

            if (note != null)
            {
                AddAssistantMessage(note);
                return;
            }
            if (stationFeedback && _recommendationService is RecommendationService engine)
            {
                var feedback = engine.StationFeedback(text, _audioService.CurrentTrack);
                StationTasteChanged?.Invoke();
                await RespondWithCommandAsync(feedback, null, "happy");
                return;
            }
            if (taste is { } preference && _recommendationService is RecommendationService station)
            {
                var reply = station.AdjustStation(preference);
                if (_djService is DJService djService)
                    djService.UpdateStationTaste(preference);
                StationTasteChanged?.Invoke();
                await RespondWithCommandAsync(reply, null, "happy");
                return;
            }

            // 整句正好是一句播控说法（「暂停」「下一首」「继续播放」）的，配不配模型都直接执行，不等模型发指令：
            // 没网络或模型不稳时照样能控制播放。光说「继续」不算，照旧交给模型
            if (DjChatIntentRules.TryParsePlaybackControl(text) is { } control)
            {
                // 播控先入队，语音只播回执，避免等合成或播报结束才暂停、切歌。
                _commandQueue.OnNext(EncodePlaybackCommand(new DjPlaybackCommand(control, null, Array.Empty<string>(), 0))!);
                await RespondWithCommandAsync(DjChatIntentRules.DescribePlaybackControl(control), null, "happy");
                return;
            }

            // 未配置大模型时：保留本地规则快速通道（泛推荐、编排多首与点歌），确保零 Key 用户基础播放器功能可用
            if (!_djService.IsLlmConfigured)
            {
                if (IsFreshRecommendationRequest(text))
                {
                    await RecommendFreshTrackAsync();
                    return;
                }

                // 几句常用的设置口令（音量、静音、定时、循环、深浅色）不用等大模型：先落实；
                // 这句话要还认得出点歌，照旧往下走，回执跟在同一句回复里
                var localSettings = await TryApplyLocalSettingCommandsAsync(text);

                if (TryParseSetRequest(text, out var localSet, out var localSetIsArtist, EffectiveDefaultCuratedSetSize))
                {
                    var displayText = FormatLocalSetRequestDisplayText(localSet, localSetIsArtist);
                    await RespondWithCommandAsync(displayText, EncodePlaySetCommand(localSet), "happy", localSettings);
                    return;
                }

                if (TryParseSongRequest(text, out var songQuery, out var requiresConfidentMatch, out var isArtistRequest, out var parsedArtist, out var parsedTitle) &&
                    (!requiresConfidentMatch || await HasConfidentSongMatchAsync(songQuery)))
                {
                    var (finalArtist, finalTitle) = await VerifyArtistAndTitleWithSearchAsync(songQuery, isArtistRequest, parsedArtist, parsedTitle);
                    var displayText = FormatLocalSongRequestDisplayText(isArtistRequest, finalArtist, finalTitle, songQuery);
                    var playCommand = isArtistRequest
                        ? $"play_artist:{songQuery}"
                        : $"play:{songQuery}";
                    await RespondWithCommandAsync(displayText, playCommand, "happy", localSettings);
                    return;
                }

                if (localSettings is { } applied)
                {
                    await RespondWithCommandAsync(DjLocalSettingRules.DescribeOutcome(applied), null, "happy", applied);
                    return;
                }
            }

            // 配了大模型时，整句正好是本地设置口令的（「单曲循环」「定时30分钟」「音量调到30」）直接落实，不等模型发设置块：
            // 免费向导默认的轻量模型常口头答应「已设置」却漏发。口令规则在点歌的句子里本来就认不出，点歌照旧交给模型
            var plainSetting = await TryApplyLocalSettingCommandsAsync(text);
            if (plainSetting is { } plainApplied)
            {
                await RespondWithCommandAsync(DjLocalSettingRules.DescribeOutcome(plainApplied), null, "happy", plainApplied);
                return;
            }

            // 其余表达交给大模型理解并生成回复。
            var response = await _djService.GenerateChatResponseAsync(text, _lifetimeCts.Token);
            if (_djService.LastChatFailure is { } chatFailure)
            {
                // 弹性容灾：大模型服务故障（如网络抖动或本地服务离线）时，按本地规则降级挽救；
                // 泛推荐仅走非 LLM 推荐链路并在拿到可播曲目时接管，避免二次请求故障模型或掩盖真实错误
                if (IsFreshRecommendationRequest(text))
                {
                    var fallbackRecommended = await FetchFreshRecommendationAsync(allowLlm: false);
                    if (fallbackRecommended != null)
                    {
                        Log.Warning("LLM chat failed, falling back to local recommendation: {Track}", fallbackRecommended);
                        _pendingRecommendedTrack = fallbackRecommended;
                        await RespondWithCommandAsync(FormatRecommendationDisplayText(fallbackRecommended), "play_recommended", "calm");
                        return;
                    }
                }

                var localSettings = await TryApplyLocalSettingCommandsAsync(text);

                if (TryParseSetRequest(text, out var fallbackSet, out var fallbackSetIsArtist, EffectiveDefaultCuratedSetSize))
                {
                    Log.Warning("LLM chat failed, falling back to local set request: {Query}", fallbackSet.Query);
                    var fallbackText = FormatLocalSetRequestDisplayText(fallbackSet, fallbackSetIsArtist);
                    await RespondWithCommandAsync(fallbackText, EncodePlaySetCommand(fallbackSet), "calm", localSettings);
                    return;
                }

                // 与本地快速通道同构：bare title 弱命中必须过 confident 预检，防闲聊被误降级切歌
                if (TryParseSongRequest(text, out var fallbackQuery, out var fallbackRequiresConfident, out var fallbackIsArtist, out var fbArtist, out var fbTitle) &&
                    (!fallbackRequiresConfident || await HasConfidentSongMatchAsync(fallbackQuery)))
                {
                    Log.Warning("LLM chat failed, falling back to local song request: {Query}", fallbackQuery);
                    var (fbFinalArtist, fbFinalTitle) = await VerifyArtistAndTitleWithSearchAsync(fallbackQuery, fallbackIsArtist, fbArtist, fbTitle);
                    var fallbackText = FormatLocalSongRequestDisplayText(fallbackIsArtist, fbFinalArtist, fbFinalTitle, fallbackQuery);
                    var fallbackCmd = fallbackIsArtist ? $"play_artist:{fallbackQuery}" : $"play:{fallbackQuery}";
                    await RespondWithCommandAsync(fallbackText, fallbackCmd, "calm", localSettings);
                    return;
                }

                if (localSettings is { } applied)
                {
                    await RespondWithCommandAsync(DjLocalSettingRules.DescribeOutcome(applied), null, "calm", applied);
                    return;
                }

                AddFailureMessage(AppLanguage.T("AI 回复失败", "AI reply failed"), chatFailure);
                SetFailureNotice(chatFailure);
                return;
            }

            // 未配置大模型：提示可免费开启。会话内首次自动打开向导（录音中不打断），之后只留
            // 气泡与状态条——入口另有状态栏的「免费开启」横幅
            if (response.StartsWith("请先在设置中配置", StringComparison.Ordinal) ||
                response.StartsWith("Configure the AI service", StringComparison.OrdinalIgnoreCase))
            {
                AddMessage(new ChatMessage
                {
                    Role = MessageRole.System,
                    Content = AppLanguage.T("AI 功能还没开启，可以免费启用。", "AI features aren't enabled yet — you can enable them for free.")
                });
                var openSetup = !IsListening &&
                                Interlocked.CompareExchange(ref _aiSetupPromptShownThisSession, 1, 0) == 0;
                if (openSetup)
                    AiSetupRequested?.Invoke();
                SetFailureNotice(new ApiFailureInfo(
                    ApiFailureKind.MissingApiKey,
                    AppLanguage.T("AI 服务未配置", "AI service not configured"),
                    AppLanguage.T("开启后即可与 AI DJ 对话，并获得按口味推荐的节目。",
                        "Once enabled you can chat with the AI DJ and get programs picked to your taste."),
                    openSetup
                        ? AppLanguage.T("已为你打开设置页：可以一键领取免费 Key，或选择在本机离线运行。",
                            "Settings is open — get a free key, or choose to run offline on this PC.")
                        : AppLanguage.T("点击状态栏的「免费开启」即可。",
                            "Click “Enable free” in the status bar.")));
                return;
            }

            var defaultSetSize = EffectiveDefaultCuratedSetSize;
            var parsed = ParseDjResponse(response, defaultSetSize, text);
            var command = parsed.Command;
            var hasSettingChanges = parsed.ResolvedSettingChanges.Count > 0;

            // 先于 TTS 决策执行低风险设置变更（中风险封装为待确认卡片不立即改动）：
            // 确保如 "闭嘴/关语音" 当轮立即静默、"开语音" 当轮立刻开口、主题/音量/定时即说即生效
            DjSettingExecutionOutcome? settingOutcome = null;
            if (hasSettingChanges && SettingController != null)
            {
                settingOutcome = await SettingController.ProcessRequestsAsync(
                    parsed.ResolvedSettingChanges,
                    _lifetimeCts.Token);
            }

            // 虚假承诺自愈（规则在核心库，与 Android 共用）：大模型在台词中答应播放/编排/推歌但漏带 <cmd> 控制块，
            // 或对明确“编排一组”只发了单曲点歌时，从听众原话补出该执行的指令。台词不得含拒绝语义
            // （LLM 已明确说"找不到/无法"时不得推翻其判断强制切歌）；本轮带了设置变更时不补，
            // 免得模型在处理设置时，原话里提到的歌名被当成了点歌。
            var patch = DjChatIntentRules.PatchOmittedCommand(
                text, parsed.DisplayText, parsed.PlaybackCommand, hasSettingChanges, defaultSetSize);
            if (patch is not null)
            {
                command = EncodeCommandPatch(patch);
                Log.Information("Heuristically patched omitted {Action} command for user request: {Query}",
                    patch.Command.Action, patch.Command.Query ?? string.Empty);
            }

            // 听众明明在拒绝某首歌（"别放晴天了"），模型点的却正是被拒的那一首：不执行，在回复下面说明。
            // DJ 顺势换一首别的歌不受影响。判定规则在核心库，与 Android 共用
            if (DjChatIntentRules.PlaysRefusedSong(text, patch?.Command ?? parsed.PlaybackCommand, _audioService.CurrentTrack?.Title))
            {
                command = null;
                var notice = AppLanguage.T(
                    "听上去你并不想听这首歌，这次没有点播。",
                    "Sounds like you didn't want that song, so it wasn't queued.");
                settingOutcome = settingOutcome is null
                    ? new DjSettingExecutionOutcome(null, null, [notice])
                    : settingOutcome with { Notices = [..settingOutcome.Notices, notice] };
            }

            // 大模型请求推荐时前置解析曲目并合并为单气泡单播报，避免先播台词再追加模板消息与二次 TTS
            if (command == "recommend_more")
            {
                var recommended = await FetchFreshRecommendationAsync();
                if (recommended == null)
                {
                    AddMessage(new ChatMessage
                    {
                        Role = MessageRole.Assistant,
                        Content = AppLanguage.T(
                            "暂时没找到新的可播放推荐。你可以给我一个风格或歌手关键词，我继续帮你找。",
                            "No new playable recommendations right now. Give me a genre or artist keyword and I'll keep looking."),
                        AppliedSettings = settingOutcome?.AppliedGroup,
                        PendingSettings = settingOutcome?.PendingConfirmGroup,
                        SettingNotices = settingOutcome is { Notices.Count: > 0 } ? settingOutcome.Notices : null
                    });
                    return;
                }

                _pendingRecommendedTrack = recommended;
                var displayText = FormatLlmRecommendationDisplayText(parsed.DisplayText, recommended);
                await RespondWithCommandAsync(displayText, "play_recommended", parsed.Emotion, settingOutcome);
                return;
            }

            await RespondWithCommandAsync(parsed.DisplayText, command, parsed.Emotion, settingOutcome);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            Log.Debug("Chat request cancelled during shutdown");
        }
        catch (Exception ex)
        {
            var failure = ApiFailureLocalization.ForCurrentLanguage(ApiFailureInfo.FromException(ex));
            AddMessage(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = AppLanguage.T($"AI 回复失败：{failure.Title}。{failure.RecoveryHint}", $"AI reply failed: {failure.Title}. {failure.RecoveryHint}")
            });
            SetFailureNotice(failure);
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                IsProcessing = false;
                RefreshStatus();
            }
        }
    }

    private async Task RespondWithCommandAsync(
        string displayText,
        string? command,
        string emotion,
        DjSettingExecutionOutcome? settingOutcome = null)
    {
        AddMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            Content = displayText,
            AppliedSettings = settingOutcome?.AppliedGroup,
            PendingSettings = settingOutcome?.PendingConfirmGroup,
            SettingNotices = settingOutcome is { Notices.Count: > 0 } ? settingOutcome.Notices : null
        });
        DjEmotion = emotion;
        DjVisualCue?.Invoke(MapExpression(DjEmotion), MapMotion(DjEmotion));

        // 先判定“是否真的会播报”：指令只在确实会播报时挂到 TTS 结束后执行，否则立即执行。
        // 否则空白文案（如纯 emoji 回复）会让 _pendingCommand 悬挂，直到稍后任意一次
        // TTS 结束被陈旧消费（在错误时机切歌）。
        var ttsText = StripEmoji(displayText);
        var willSpeak = _djService.TtsEnabled && !string.IsNullOrWhiteSpace(ttsText);

        if (command != null && !willSpeak)
            _commandQueue.OnNext(command);
        else if (command != null)
            _pendingCommand = command;

        if (willSpeak)
        {
            var speechData = await DjTtsInterop.GenerateSpeechAsync(_djService, ttsText, _lifetimeCts.Token);
            if (speechData is { Length: > 0 })
            {
                // PlayTtsAudio 全同步：此刻 true 已发出，置位后消费订阅只会接受本次播报的结束
                _pendingCommandSpeechStarted = true;
                _audioService.PlayTtsAudio(speechData);
            }
            else
            {
                if (_djService.LastTtsFailure is { } speechFailure)
                    SetFailureNotice(speechFailure);
                else
                    SetFailureNotice(new ApiFailureInfo(
                        ApiFailureKind.InvalidResponse,
                        AppLanguage.T("语音生成失败", "Voice generation failed"),
                        AppLanguage.T("语音服务没有返回可播放的音频数据。", "The voice service returned no playable audio."),
                        AppLanguage.T("检查 API Key、账号权限和 TTS 额度后重试。", "Check the API key, account permissions and TTS quota, then retry.")));
                Log.Warning("TTS returned empty audio");
                if (_pendingCommand != null)
                {
                    var cmd = _pendingCommand;
                    _pendingCommand = null;
                    _pendingCommandSpeechStarted = false;
                    _commandQueue.OnNext(cmd);
                }
            }
        }
    }

    // internal 供测试直驱（同 RouteStageTap 手法）：ObserveOn(MainThreadScheduler)
    // 在无 dispatcher 的纯 Fact 下派发不定，时序等待测不出真实语义
    internal void RefreshStatus()
    {
        if (HasFailure && !IsProcessing && !IsSpeaking && !IsRecognizing && !IsListening)
        {
            ShowStatusNotice = !_isStatusNoticeDismissed;
            ShowStatusRecall = _isStatusNoticeDismissed;
            return;
        }

        // 过程态（AI 回复/生成语音/TTS 播报）不再弹通知：播报反馈由品牌头徽章
        // 辉光呼吸与底部状态栏 SPEAKING 承担；进入新一轮交互即翻篇旧失败，
        // 防其过程结束后经首个分支复活
        if (IsProcessing || IsSpeaking)
        {
            HasFailure = false;
            _failureInfo = null;
            _isStatusNoticeDismissed = false;
        }
        ShowStatusNotice = false;
        ShowStatusRecall = false;
    }

    private void SetFailureNotice(ApiFailureInfo failure)
    {
        _failureInfo = failure;
        failure = ApiFailureLocalization.ForCurrentLanguage(failure);
        HasFailure = true;
        _isStatusNoticeDismissed = false;
        StatusHeadline = failure.Title;
        StatusDetail = failure.Detail;
        StatusRecoveryHint = failure.RecoveryHint;
        ShowStatusNotice = true;
        ShowStatusRecall = false;
        ScheduleStatusNoticeAutoDismiss();
    }

    private void DismissStatusNotice()
    {
        if (string.IsNullOrWhiteSpace(StatusHeadline))
            return;

        _isStatusNoticeDismissed = true;
        ShowStatusNotice = false;
        ShowStatusRecall = HasFailure;
    }

    private void RestoreStatusNotice()
    {
        if (string.IsNullOrWhiteSpace(StatusHeadline))
            return;

        _isStatusNoticeDismissed = false;
        ShowStatusNotice = true;
        ShowStatusRecall = false;
    }

    private void ScheduleStatusNoticeAutoDismiss()
    {
        _statusAutoDismissSub?.Dispose();
        _statusAutoDismissSub = Observable
            .Timer(TimeSpan.FromSeconds(6), RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (HasFailure && ShowStatusNotice)
                    DismissStatusNotice();
            });
    }

    private void AddFailureMessage(string prefix, ApiFailureInfo failure)
    {
        failure = ApiFailureLocalization.ForCurrentLanguage(failure);
        AddMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            Content = AppLanguage.T(
                $"{prefix}：{failure.Title}。{failure.RecoveryHint}",
                $"{prefix}: {failure.Title}. {failure.RecoveryHint}")
        });
    }

    public static DjResponse ParseDjResponse(string response)
        => ParseDjResponse(response, DefaultCuratedSetSize);

    public static DjResponse ParseDjResponse(string response, int defaultCuratedSetSize, string? userText = null)
    {
        // 控制块的取法在核心库（桌面与 Android 共用）：控制块一律不进气泡，调整设置的块取出变更，
        // 播放的块取首个解析成功的指令，多条纯点歌合并成一组
        var reply = DjChatReplyParser.Parse(response, defaultCuratedSetSize).RespectSongRequest(userText);

        var emotion = "neutral";
        var emotionMatch = Regex.Match(response, @"\[(happy|sad|calm|neutral|angry|surprised)\]", RegexOptions.IgnoreCase);
        if (emotionMatch.Success)
            emotion = emotionMatch.Groups[1].Value.ToLowerInvariant();

        return new DjResponse(
            reply.DisplayText,
            EncodePlaybackCommand(reply.Command, userText),
            emotion,
            reply.HasSettingChanges ? reply.SettingChanges : null)
        {
            PlaybackCommand = reply.Command
        };
    }

    // 核心库给的是结构化指令，这边的指令队列按编码后的字符串传递
    private static string? EncodePlaybackCommand(DjPlaybackCommand? command, string? userText = null)
    {
        if (command is null)
            return null;

        return command.Action switch
        {
            DjPlaybackAction.Play => $"play:{command.Query}",
            DjPlaybackAction.PlaySet => EncodePlaySetCommand(
                new CuratedSetCommand(command.Title, command.Query, command.Queries, command.Count)
                {
                    FallbackKind = command.FallbackKind,
                    ItemDetails = command.ItemDetails,
                    ListenerText = userText,
                }),
            DjPlaybackAction.ChangeMood => $"change_mood:{command.Query}",
            DjPlaybackAction.Next => "next",
            DjPlaybackAction.Pause => "pause",
            DjPlaybackAction.Resume => "resume",
            DjPlaybackAction.RecommendMore => "recommend_more",
            _ => null,
        };
    }

    // 补出来的点歌若是「某位歌手的歌」，检索时优先取这位歌手的
    private static string? EncodeCommandPatch(DjCommandPatch patch)
        => patch.Command.Action == DjPlaybackAction.Play && patch.PreferArtistMatch
            ? $"play_artist:{patch.Command.Query}"
            : EncodePlaybackCommand(patch.Command);

    internal static string EncodePlaySetCommand(CuratedSetCommand setCommand)
        => PlaySetCommandPrefix + JsonSerializer.Serialize(setCommand);

    internal static bool TryParsePlaySetCommand(string? command, out CuratedSetCommand setCommand)
    {
        setCommand = default!;
        if (string.IsNullOrWhiteSpace(command) ||
            !command.StartsWith(PlaySetCommandPrefix, StringComparison.Ordinal))
            return false;

        try
        {
            var payload = command[PlaySetCommandPrefix.Length..];
            var parsed = JsonSerializer.Deserialize<CuratedSetCommand>(payload);
            if (parsed == null)
                return false;

            var queries = (parsed.Queries ?? Array.Empty<string>())
                .Where(q => !string.IsNullOrWhiteSpace(q))
                .Select(q => q.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxCuratedSetSize)
                .ToList();
            var query = string.IsNullOrWhiteSpace(parsed.Query) ? null : parsed.Query.Trim();
            if (queries.Count == 0 && query == null)
                return false;

            var title = string.IsNullOrWhiteSpace(parsed.Title) ? null : parsed.Title.Trim();
            var count = Math.Clamp(
                parsed.Count > 0 ? parsed.Count : (queries.Count >= MinCuratedSetSize ? queries.Count : DefaultCuratedSetSize),
                MinCuratedSetSize,
                MaxCuratedSetSize);
            setCommand = parsed with { Title = title, Query = query, Queries = queries, Count = count };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<bool> HasConfidentSongMatchAsync(string query)
    {
        try
        {
            // A bare title may be private conversation. Keep the confidence check off plugins.
            var results = _musicSearchService is MusicSourceBroker broker
                ? await broker.SearchAsync(query, 3, _lifetimeCts.Token)
                : await SearchMusicAsync(query, 3, _lifetimeCts.Token);
            return results.Count > 0 && IsConfidentMusicMatch(query, results[0]);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to preflight song request: {Query}", query);
            return false;
        }
    }

    private async Task<Track?> FetchFreshRecommendationAsync(bool allowLlm = true)
    {
        var current = _audioService.CurrentTrack ?? _audioService.Playlist.LastOrDefault();
        var recentlyPlayed = GetRecentlyPlayedSnapshot();
        if (current != null)
        {
            current.Tag = new RecommendationContext
            {
                Favorites = _audioService.Playlist.Where(t => t.IsFavorite).ToList(),
                RecentlyPlayed = recentlyPlayed,
                ExcludedTracks = _audioService.Playlist.Concat(recentlyPlayed).ToList()
            };
        }

        // 节目单推荐优先（会话级氛围偏好在节目单路径生效），失败/无结果再回退 DJ 单曲推荐
        Track? recommended = null;
        try
        {
            recommended = await RequestProgramRecommendationAsync(current, skipLlm: !allowLlm, _lifetimeCts.Token);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Program recommendation failed for chat request, falling back to DJ single-track");
        }

        if (recommended == null && allowLlm)
            recommended = await DjTtsInterop.RequestDjRecommendationAsync(_djService, current, _lifetimeCts.Token);

        return recommended;
    }

    private async Task RecommendFreshTrackAsync()
    {
        var recommended = await FetchFreshRecommendationAsync();
        if (recommended == null)
        {
            AddMessage(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = AppLanguage.T(
                    "暂时没找到新的可播放推荐。你可以给我一个风格或歌手关键词，我继续帮你找。",
                    "No new playable recommendations right now. Give me a genre or artist keyword and I'll keep looking.")
            });
            return;
        }

        // 插播即瞬态播放（不写主歌单不落盘），经 pending 机制在 TTS 播完后切歌，与 play: 指令行为一致
        _pendingRecommendedTrack = recommended;
        await RespondWithCommandAsync(FormatRecommendationDisplayText(recommended), "play_recommended", "happy");
    }

    private static string FormatRecommendationDisplayText(Track recommended)
        => AppLanguage.T(
            $"给你推荐《{recommended.Title}》 - {recommended.DisplayArtist}。",
            $"Here's a pick for you: \"{recommended.Title}\" - {recommended.DisplayArtist}.");

    private static string FormatLlmRecommendationDisplayText(string llmDisplayText, Track recommended)
    {
        if (string.IsNullOrWhiteSpace(llmDisplayText))
            return FormatRecommendationDisplayText(recommended);

        var trimmed = llmDisplayText.Trim();
        var title = recommended.Title?.Trim();
        if (!string.IsNullOrWhiteSpace(title) &&
            ((title.Length >= 2 && trimmed.Contains(title, StringComparison.OrdinalIgnoreCase)) ||
             trimmed.Contains($"《{title}》", StringComparison.OrdinalIgnoreCase) ||
             trimmed.Contains($"\"{title}\"", StringComparison.OrdinalIgnoreCase)))
            return trimmed;

        var trackLine = AppLanguage.T(
            $"《{recommended.Title}》 - {recommended.DisplayArtist}",
            $"\"{recommended.Title}\" - {recommended.DisplayArtist}");
        return $"{trimmed}\n{trackLine}";
    }

    private void PlayPendingRecommendedTrack()
    {
        var track = _pendingRecommendedTrack;
        _pendingRecommendedTrack = null;
        if (track == null) return;

        // 插播单曲：同曲已在歌单时 PlayOneShot 内部会复用既有实例
        _audioService.PlayOneShot(track, AppLanguage.T("推荐", "Recommendation"));
    }

    private Task<Track?> RequestProgramRecommendationAsync(
        Track? current,
        bool skipLlm,
        CancellationToken cancellationToken)
    {
        if (_recommendationService == null)
            return Task.FromResult<Track?>(null);

        var recentlyPlayed = GetRecentlyPlayedSnapshot();
        var request = new RecommendationRequest
        {
            UserIntentKey = RecommendationIntentKeys.ContinueStation,
            CurrentTrack = current,
            Favorites = _audioService.Playlist.Where(t => t.IsFavorite).ToList(),
            Playlist = _audioService.Playlist.ToList(),
            RecentlyPlayed = recentlyPlayed,
            ExcludedTracks = _audioService.Playlist.Concat(recentlyPlayed).ToList(),
            SkipLlm = skipLlm
        };

        return _recommendationService is RecommendationService recommendationService
            ? recommendationService.GetNextTrackAsync(request, cancellationToken)
            : _recommendationService.GetNextTrackAsync(request).WaitAsync(cancellationToken);
    }

    private List<Track> GetRecentlyPlayedSnapshot()
        => _recommendationService?.RecentlyPlayed?.ToList() ?? new List<Track>();

    // 认意图的规则（求推荐、编排一组、点歌）在核心库，桌面与 Android 共用；下面几层只是转发
    internal static bool IsFreshRecommendationRequest(string text)
        => DjChatIntentRules.IsFreshRecommendationRequest(text);

    internal static bool TryParseSetRequest(
        string text,
        out CuratedSetCommand setCommand,
        out bool isArtistRequest,
        int defaultCount = DefaultCuratedSetSize)
    {
        // 一句话里连着点了几样（「放一首晴天，再来一首夜曲」）：按说的顺序排成一组
        if (DjChatIntentRules.TryBuildChainedRequests(text, defaultCount) is { } chained)
        {
            setCommand = new CuratedSetCommand(chained.Title, chained.Query, chained.Queries, chained.Count)
            {
                FallbackKind = chained.FallbackKind,
            };
            isArtistRequest = chained.FallbackKind == DjSetFallbackKind.Artist;
            return true;
        }

        var request = DjChatIntentRules.TryParseSetRequest(text, defaultCount);
        if (request is null)
        {
            setCommand = default!;
            isArtistRequest = false;
            return false;
        }

        isArtistRequest = request.IsArtistRequest;
        setCommand = new CuratedSetCommand(request.Title, request.Query, request.ItemQueries ?? Array.Empty<string>(), request.Count)
        {
            FallbackKind = request.IsArtistRequest ? DjSetFallbackKind.Artist : DjSetFallbackKind.Unspecified,
        };
        return true;
    }

    // 几句常用的设置口令按本地规则改，规则在核心库、与 Android 共用。
    // 没配模型、模型调用失败、配了模型但这句正好是整句口令，三种情况都走这里。
    // 认出来的交给对话改设置的处理流程：低风险直接改，气泡里带回执、可撤销。没认出来返回 null
    private async Task<DjSettingExecutionOutcome?> TryApplyLocalSettingCommandsAsync(string text)
    {
        if (SettingController is null)
            return null;

        var requests = DjLocalSettingRules.Parse(text, (int)Math.Round(Math.Clamp(_audioService.Volume, 0f, 1f) * 100f));
        if (requests.Count == 0)
            return null;
        return await SettingController.ProcessRequestsAsync(requests, _lifetimeCts.Token);
    }

    private static string FormatLocalSetRequestDisplayText(CuratedSetCommand setCommand, bool isArtistRequest)
    {
        var label = CleanDisplayPunctuation(setCommand.Title ?? setCommand.Query);
        if (isArtistRequest)
            return AppLanguage.T(
                $"好，我来给你编排一组{label}的歌（{setCommand.Count} 首）。",
                $"OK, queuing a {setCommand.Count}-song set by {label}.");

        return AppLanguage.T(
            $"好，我来给你编排一组「{label}」（{setCommand.Count} 首）。",
            $"OK, queuing a {setCommand.Count}-track set for \"{label}\".");
    }

    private static bool TryParseSongRequest(
        string text,
        out string query,
        out bool requiresConfidentMatch,
        out bool isArtistRequest)
        => TryParseSongRequest(text, out query, out requiresConfidentMatch, out isArtistRequest, out _, out _);

    private static bool TryParseSongRequest(
        string text,
        out string query,
        out bool requiresConfidentMatch,
        out bool isArtistRequest,
        out string? parsedArtist,
        out string? parsedTitle)
    {
        var request = DjChatIntentRules.TryParseSongRequest(text);
        query = request?.Query ?? string.Empty;
        requiresConfidentMatch = request is { RequiresConfidentMatch: true };
        isArtistRequest = request is { IsArtistRequest: true };
        parsedArtist = request?.Artist;
        parsedTitle = request?.Title;
        return request is not null;
    }

    private static string NormalizeMusicSearchQuery(string query, out bool isArtistRequest)
        => NormalizeMusicSearchQuery(query, out isArtistRequest, out _, out _);

    private static string NormalizeMusicSearchQuery(
        string query,
        out bool isArtistRequest,
        out string? parsedArtist,
        out string? parsedTitle)
    {
        var normalized = DjChatIntentRules.NormalizeSearchQuery(query);
        isArtistRequest = normalized.IsArtistRequest;
        parsedArtist = normalized.Artist;
        parsedTitle = normalized.Title;
        return normalized.Query;
    }

    private async Task<(string? artist, string? title)> VerifyArtistAndTitleWithSearchAsync(
        string query,
        bool isArtistRequest,
        string? candidateArtist,
        string? candidateTitle)
    {
        if (isArtistRequest || string.IsNullOrWhiteSpace(candidateArtist) || string.IsNullOrWhiteSpace(candidateTitle))
            return (candidateArtist, candidateTitle);

        try
        {
            var results = await SearchMusicAsync(query, 3, _lifetimeCts.Token);
            if (results.Count > 0)
            {
                var top = results[0];
                var normalizedTopTitle = NormalizeForMusicCompare(top.Title);
                var rawCombined = NormalizeForMusicCompare(candidateArtist + "的" + candidateTitle);
                // 如果搜索结果第一名的标题直接包含了整个短语（例如搜索出来标题就是《夏天的风》），说明"夏天的风"本身就是完整歌名，绝非歌手+歌名
                if (normalizedTopTitle.Equals(rawCombined, StringComparison.OrdinalIgnoreCase) ||
                    normalizedTopTitle.Contains(rawCombined, StringComparison.OrdinalIgnoreCase))
                {
                    return (null, StripArtistPrefixFromTitle(top.Title, top.Artist));
                }

                // 如果搜索结果的歌手匹配 candidateArtist，歌曲名匹配 candidateTitle，强化证实了歌手与歌名的有效性。
                // 空 Artist 门禁：任意串 Contains("") 恒真，top.Artist 缺失时不得视为"证实"
                // （部分音源把 "歌手 - 歌名" 整串塞进 Title 而 Artist 留空，误证实会把歌手名包进书名号）
                var normalizedTopArtist = NormalizeForMusicCompare(top.Artist);
                if (normalizedTopArtist.Length > 0 &&
                    (normalizedTopArtist.Contains(NormalizeForMusicCompare(candidateArtist), StringComparison.OrdinalIgnoreCase) ||
                     NormalizeForMusicCompare(candidateArtist).Contains(normalizedTopArtist, StringComparison.OrdinalIgnoreCase)))
                {
                    return (top.Artist, StripArtistPrefixFromTitle(top.Title, top.Artist));
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Artist and title verification skipped due to search error");
        }

        return (candidateArtist, candidateTitle);
    }

    /// <summary>
    /// 剥离拼接格式标题（"歌手 - 歌名"/"歌手：歌名"）中的歌手前缀，防文案把歌手名包进书名号。
    /// 仅在 artist 非空且 title 确以其开头并后随分隔符时剥离，否则原样返回。
    /// </summary>
    internal static string StripArtistPrefixFromTitle(string title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return title;

        var prefix = artist.Trim();
        if (prefix.Length == 0 || !title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return title;

        var rest = title[prefix.Length..].TrimStart();
        if (rest.Length > 0 && " -—–:：·".IndexOf(rest[0]) >= 0)
            return rest[1..].TrimStart();
        return title;
    }

    private static string FormatLocalSongRequestDisplayText(
        bool isArtistRequest,
        string? artist,
        string? title,
        string rawQuery)
    {
        if (isArtistRequest)
        {
            var artistName = !string.IsNullOrWhiteSpace(artist) ? CleanDisplayPunctuation(artist) : CleanDisplayPunctuation(rawQuery);
            return AppLanguage.T($"好，我来找{artistName}的歌。", $"OK, finding songs by {artistName}.");
        }

        var cleanTitle = CleanDisplayPunctuation(title);
        var cleanArtist = CleanDisplayPunctuation(artist);

        if (!string.IsNullOrWhiteSpace(cleanArtist) && !string.IsNullOrWhiteSpace(cleanTitle))
        {
            return AppLanguage.T($"好，我来找{cleanArtist}的《{cleanTitle}》。", $"OK, let me find \"{cleanTitle}\" by {cleanArtist}.");
        }

        var songName = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : CleanDisplayPunctuation(rawQuery);
        return AppLanguage.T($"好，我来找《{songName}》。", $"OK, let me find \"{songName}\".");
    }

    private static string CleanDisplayPunctuation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return Regex.Replace(text.Trim(), @"^[\s""'“”‘’《<]+|[\s""'“”‘’》>。.!！]+$", "").Trim();
    }

    private static string NormalizeSongQuery(string text)
        => DjChatIntentRules.NormalizeSongQuery(text);

    private static bool IsConfidentMusicMatch(string query, OnlineTrack track)
        => DjChatIntentRules.IsConfidentMusicMatch(query, track);

    private static string NormalizeForMusicCompare(string? value)
        => DjChatIntentRules.NormalizeForMusicCompare(value);

    private static string StripEmoji(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // First strip emotion tags like [happy] [neutral] etc
        text = Regex.Replace(text, @"\[(happy|sad|calm|neutral|angry|surprised)\]", "", RegexOptions.IgnoreCase);

        var sb = new System.Text.StringBuilder(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            // 孤立代理项（畸形 UTF-16，LLM 输出经 JSON 转义可产生）会让 ConvertToUtf32 抛
            // ArgumentException，整轮回复被当失败处理；这里原样保留，不参与码点过滤
            if (char.IsSurrogate(element[0]) && !char.IsSurrogatePair(element, 0))
            {
                sb.Append(element);
                continue;
            }
            var codePoint = char.ConvertToUtf32(element, 0);
            // Skip emoji and symbol ranges
            if (IsFilteredCodePoint(codePoint)) continue;
            sb.Append(element);
        }
        return sb.ToString().Trim();
    }

    private static bool IsFilteredCodePoint(int codePoint) =>
        codePoint is >= 0x1F600 and <= 0x1F64F || // emoticons
        codePoint is >= 0x1F300 and <= 0x1F5FF || // symbols & pictographs
        codePoint is >= 0x1F680 and <= 0x1F6FF || // transport & map
        codePoint is >= 0x1F900 and <= 0x1F9FF || // supplemental
        codePoint is >= 0x1FA00 and <= 0x1FA6F || // chess symbols
        codePoint is >= 0x1FA70 and <= 0x1FAFF || // extended-A
        codePoint is >= 0x2600 and <= 0x26FF ||   // misc symbols
        codePoint is >= 0x2700 and <= 0x27BF ||   // dingbats
        codePoint is >= 0xFE00 and <= 0xFE0F ||   // variation selectors
        codePoint == 0x200D ||                    // zero-width joiner
        codePoint is >= 0xE0020 and <= 0xE007F;   // tag characters

    private async Task ExecuteCommandAsync(string command)
    {
        try
        {
            if (TryParsePlaySetCommand(command, out var setCommand))
            {
                await PlaySetAsync(setCommand);
            }
            else if (command.StartsWith("play_artist:", StringComparison.OrdinalIgnoreCase))
            {
                var query = command["play_artist:".Length..].Trim();
                await PlaySongAsync(query, preferArtistMatch: true);
            }
            else if (command.StartsWith("play:"))
            {
                var query = command["play:".Length..].Trim();
                await PlaySongAsync(query);
            }
            else if (command == "next")
            {
                _audioService.Next();
            }
            else if (command == "pause")
            {
                _audioService.Pause();
            }
            else if (command == "resume")
            {
                _audioService.Play();
            }
            else if (command == "recommend_more")
            {
                await RecommendFreshTrackAsync();
            }
            else if (command == "play_recommended")
            {
                PlayPendingRecommendedTrack();
            }
            else if (command.StartsWith("change_mood:", StringComparison.OrdinalIgnoreCase))
            {
                var mood = command["change_mood:".Length..].Trim();
                // 会话级氛围偏好：真正影响后续节目单的意图检测与搜索词。
                // 画像事件按契约存归一化结果（原始 LLM 文本超长时会进 MoodUsage 键
                // 拼进 digest 提示词，造成语义漂移），展示文案仍用用户可见的原文
                var normalizedMood = _recommendationService?.SetMoodBias(mood);
                // 长期画像记 mood 历史（仅聊天指令走 MoodSet；CALM/FIRE 按钮走 Calmer/Energetic 事件）
                if (_listeningProfile != null && !string.IsNullOrWhiteSpace(normalizedMood))
                    _listeningProfile.RecordEvent(new ListeningEventData
                    {
                        Type = ListeningEventType.MoodSet,
                        Detail = normalizedMood,
                    });
                AddMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    Content = string.IsNullOrWhiteSpace(mood)
                        ? AppLanguage.T("我会调整接下来的推荐方向。", "I'll adjust what I play next.")
                        : AppLanguage.T($"我会把接下来的推荐调成 {mood} 一点。", $"I'll tune the next picks toward {mood}.")
                });
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to execute DJ command: {Command}", command);
        }
    }

    private async Task PlaySongAsync(string query, bool preferArtistMatch = false)
    {
        if (_isPlayingSong) return;
        _isPlayingSong = true;
        try
        {
            var searchQuery = NormalizeMusicSearchQuery(query, out var normalizedArtistRequest);
            preferArtistMatch |= normalizedArtistRequest;
            Log.Information("DJ play request: {Query}", searchQuery);

            var results = await SearchMusicAsync(searchQuery, 5, _lifetimeCts.Token);
            Log.Debug("DJ search returned {Count} results", results.Count);
            if (results.Count == 0)
            {
                AddMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    Content = AppLanguage.T("没找到这首歌，换个关键词试试？", "Couldn't find that track; try another keyword?")
                });
                return;
            }

            Track? playableTrack = null;
            await TryCandidatesAsync(results);
            if (playableTrack == null && results[0].DjAlternatives is { } alternatives)
            {
                var backups = await alternatives(_lifetimeCts.Token);
                if (backups.Count > 0) await TryCandidatesAsync(backups);
            }

            async Task TryCandidatesAsync(List<OnlineTrack> batch)
            {
                var primaryTrack = SelectBestTrack(searchQuery, batch, preferArtistMatch);
                // 候选曲目级联解析：首选最佳匹配，其余候选按搜索顺序顺延兜底，防首选为 VIP 灰阶歌曲导致点歌中断。
                // 上限 3 条 + 相关性粗筛：每条候选最坏一次 8s 解析请求（灰歌是业务结果不触发熔断），
                // 全量顺延既拖慢响应（串行独占指令队列）又会播出与点歌无关的结果
                const int MaxPlayableCandidates = 3;
                var candidates = new List<OnlineTrack> { primaryTrack };
                candidates.AddRange(batch
                    .Where(r => !string.Equals(r.Id, primaryTrack.Id, StringComparison.Ordinal))
                    .Where(r => IsConfidentMusicMatch(searchQuery, r))
                    .Take(MaxPlayableCandidates - 1));

                foreach (var candidate in candidates)
                {
                    Log.Debug("DJ resolving candidate track: {Track} ({Id})...", candidate.Title, candidate.Id);
                    var resolved = await ResolvePlayableTrackAsync(candidate, _lifetimeCts.Token);
                    if (resolved != null)
                    {
                        playableTrack = resolved;
                        break;
                    }
                    Log.Warning("Track {Track} ({Id}) was not playable, trying next candidate...", candidate.Title, candidate.Id);
                }
            }
            if (playableTrack == null)
            {
                AddMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    Content = AppLanguage.T("这首歌暂时无法播放，换一首吧？", "That track can't be played right now; try another?")
                });
                return;
            }

            // 点歌 = 插播单曲（瞬态，不写主歌单不落盘）：同曲已在歌单时 PlayOneShot 内部
            // 会复用既有实例；想留存由用户 ❤️ 收藏转正
            _audioService.PlayOneShot(playableTrack, AppLanguage.T("点歌", "Request"));
            Log.Information("DJ track play initiated: {Track}", playableTrack);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            Log.Debug("DJ play request cancelled during shutdown");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PlaySongAsync failed for query: {Query}", query);
        }
        finally
        {
            _isPlayingSong = false;
        }
    }

    private async Task PlaySetAsync(CuratedSetCommand setCommand)
    {
        if (_isPlayingSong) return;
        _isPlayingSong = true;
        try
        {
            var targetCount = Math.Clamp(setCommand.Count, MinCuratedSetSize, MaxCuratedSetSize);
            var candidateCap = Math.Min(targetCount + 3, MaxCuratedSetSize + 3);
            var candidates = new List<OnlineTrack>();
            var firstTrackBackups = new List<OnlineTrack>();
            var fallback = DjSetArtistMatcher.ResolveFallback(setCommand.Query, setCommand.FallbackKind, setCommand.ListenerText);

            // 1. 先按 LLM 给出的具体曲目清单逐条搜索（高命中率、能精准选出歌手代表作）
            foreach (var rawItemQuery in setCommand.Queries)
            {
                if (candidates.Count >= targetCount)
                    break;

                var details = setCommand.ItemDetails?.GetValueOrDefault(rawItemQuery);
                var item = DjSetArtistMatcher.ResolveItem(rawItemQuery, details);
                var itemQuery = item.Query;
                if (string.IsNullOrWhiteSpace(itemQuery))
                    continue;

                try
                {
                    var results = await SearchMusicAsync(itemQuery, 3, _lifetimeCts.Token);
                    if (results.Count == 0)
                        continue;

                    var clean = results
                        .Where(r => !CandidateRanker.IsUnwantedVersion(r, itemQuery))
                        .ToList();
                    var available = clean.Count > 0 ? clean : results;
                    var pool = DjSetArtistMatcher.SelectItemCandidates(
                        rawItemQuery, item, fallback.ArtistHint, available, details);
                    if (pool.Count == 0)
                    {
                        Log.Debug("DJ set item dropped, no result matches artist: {Query}", itemQuery);
                        continue;
                    }

                    var best = SelectBestDistinctTrack(itemQuery, pool, item.IsArtistRequest, candidates);
                    if (best == null)
                        continue;

                    var isFirst = candidates.Count == 0;
                    candidates.Add(best);
                    if (isFirst)
                    {
                        // 起播首选仍走逐首匹配，同曲别名留给首曲取流失败时重试。
                        var aliases = DjSetArtistMatcher.FindSameSongAliases(best, fallback.ArtistHint, available);
                        firstTrackBackups.AddRange(aliases.Concat(pool.Where(r => IsConfidentMusicMatch(itemQuery, r)))
                            .Where(r => !string.Equals(r.Id, best.Id, StringComparison.OrdinalIgnoreCase))
                            .DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                            .Take(2));
                    }
                }
                catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "DJ set item search failed for query: {Query}", itemQuery);
                }
            }

            // 2. 仅在候选仍不足目标首数时，才用主题/歌手兜底词回填（避免显式曲目已满编时多打一次冗余搜索）
            if (candidates.Count < targetCount && !string.IsNullOrWhiteSpace(fallback.Query))
            {
                var fallbackQuery = fallback.Query;
                try
                {
                    var fetchLimit = Math.Clamp(targetCount * 3, 10, 20);
                    var results = await SearchMusicAsync(fallbackQuery, fetchLimit, _lifetimeCts.Token);
                    var clean = results
                        .Where(r => !CandidateRanker.IsUnwantedVersion(r, fallbackQuery))
                        .ToList();
                    var ordered = DjSetArtistMatcher.OrderFallbackCandidates(
                        fallback, clean.Count > 0 ? clean : results);
                    foreach (var item in ordered)
                    {
                        if (candidates.Count >= candidateCap)
                            break;
                        if (IsDuplicateSetCandidate(item, candidates))
                            continue;
                        candidates.Add(item);
                    }
                }
                catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "DJ set fallback search failed for query: {Query}", fallbackQuery);
                }
            }

            if (candidates.Count == 0)
            {
                AddMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    Content = AppLanguage.T("没找到这组相关的歌曲，换个歌手或风格试试？", "Couldn't find tracks for that set; try another artist or mood?")
                });
                return;
            }

            // 3. 首曲前置解析确认可播（防 VIP 灰阶导致开播即失败）；其余曲目置空 FilePath
            //    交由 AudioService 在推进时懒解析新鲜链接（兼顾起播速度与长队列链接时效）
            const int MaxFirstTrackAttempts = 5;
            var firstResolveOrder = new List<OnlineTrack>();
            var queuedResolveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddResolveCandidate(OnlineTrack track)
            {
                if (queuedResolveIds.Add(track.Id))
                    firstResolveOrder.Add(track);
            }
            AddResolveCandidate(candidates[0]);
            foreach (var backup in firstTrackBackups)
                AddResolveCandidate(backup);
            foreach (var rest in candidates.Skip(1))
                AddResolveCandidate(rest);

            Track? firstPlayable = null;
            OnlineTrack? firstResolvedSource = null;
            var failedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var attempts = 0;
            foreach (var candidate in firstResolveOrder)
            {
                if (attempts >= MaxFirstTrackAttempts)
                    break;
                attempts++;
                Log.Debug("DJ set resolving opening track: {Track} ({Id})...", candidate.Title, candidate.Id);
                var resolved = await ResolvePlayableTrackAsync(candidate, _lifetimeCts.Token);
                if (resolved != null)
                {
                    firstPlayable = resolved;
                    firstResolvedSource = candidate;
                    break;
                }
                failedIds.Add(candidate.Id);
                Log.Warning("DJ set track {Track} ({Id}) was not playable, trying next candidate...", candidate.Title, candidate.Id);
            }

            if (firstPlayable == null && candidates[0].DjAlternatives is { } alternatives)
            {
                var backups = await alternatives(_lifetimeCts.Token);
                var original = candidates[0];
                foreach (var backup in backups.Where(t => MusicIdentity.IsSameMusicIdentity(
                    original.Title, original.Artist, t.Title, t.Artist)).Take(2))
                {
                    firstPlayable = await ResolvePlayableTrackAsync(backup, _lifetimeCts.Token);
                    if (firstPlayable == null) continue;
                    firstResolvedSource = backup;
                    break;
                }
            }

            if (firstPlayable == null)
            {
                AddMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    Content = AppLanguage.T("这组歌暂时无法播放，换个歌手或风格试试？", "Couldn't play any tracks from that set right now; try another artist or mood?")
                });
                return;
            }

            var queueTracks = new List<Track> { firstPlayable };
            var includedOnline = new List<OnlineTrack>();
            if (firstResolvedSource != null)
                includedOnline.Add(firstResolvedSource);

            foreach (var candidate in candidates)
            {
                if (queueTracks.Count >= targetCount)
                    break;
                if (!candidate.IsCurrentDjResult || failedIds.Contains(candidate.Id))
                    continue;
                if (IsDuplicateSetCandidate(candidate, includedOnline))
                    continue;

                includedOnline.Add(candidate);
                queueTracks.Add(candidate.ToTrack(string.Empty));
            }

            var contextName = CleanDisplayPunctuation(setCommand.Title ?? setCommand.Query);
            if (string.IsNullOrWhiteSpace(contextName))
                contextName = AppLanguage.T("AI 编排歌单", "AI Curated Set");

            if (queueTracks.Count == 1)
            {
                _audioService.PlayOneShot(queueTracks[0], contextName);
                Log.Information("DJ curated set fell back to single track: {Track}", queueTracks[0]);
                return;
            }

            // 多曲编排 = 会话级播放上下文（瞬态，不写主歌单不落盘）：顺序播完本组后
            // 自动按当前模式回落（电台模式自然回归 DJ 推荐，列表循环在本组内循环）
            _audioService.StartPlaybackContext(queueTracks, startIndex: 0, shuffle: false, contextName: contextName);
            AddMessage(new ChatMessage
            {
                Role = MessageRole.System,
                Content = FormatCuratedSetQueueNotice(contextName, queueTracks)
            });
            Log.Information("DJ curated set started: {Name} ({Count} tracks)", contextName, queueTracks.Count);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            Log.Debug("DJ play_set request cancelled during shutdown");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PlaySetAsync failed for query: {Query}", setCommand.Query ?? setCommand.Title);
        }
        finally
        {
            _isPlayingSong = false;
        }
    }

    private static OnlineTrack? SelectBestDistinctTrack(
        string query,
        IReadOnlyList<OnlineTrack> results,
        bool preferArtistMatch,
        IReadOnlyList<OnlineTrack> existing)
    {
        var distinct = results
            .Where(r => !IsDuplicateSetCandidate(r, existing))
            .ToList();
        if (distinct.Count == 0)
            return null;
        return SelectBestTrack(query, distinct, preferArtistMatch);
    }

    private static bool IsDuplicateSetCandidate(
        OnlineTrack candidate,
        IReadOnlyList<OnlineTrack> existing)
    {
        var candTitle = NormalizeForMusicCompare(StripVersionSuffixForDedupe(candidate.Title));
        var candArtist = NormalizeForMusicCompare(candidate.Artist);
        foreach (var item in existing)
        {
            if (string.Equals(item.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
                return true;

            var itemTitle = NormalizeForMusicCompare(StripVersionSuffixForDedupe(item.Title));
            if (candTitle.Length == 0 || itemTitle.Length == 0 ||
                !string.Equals(candTitle, itemTitle, StringComparison.OrdinalIgnoreCase))
                continue;

            var itemArtist = NormalizeForMusicCompare(item.Artist);
            if (string.Equals(candArtist, itemArtist, StringComparison.OrdinalIgnoreCase))
                return true;

            // 专题/歌手编排内避免同一首歌的 Live/Remaster/不同别名版重复入列
            if (candTitle.Length >= 2)
                return true;
        }
        return false;
    }

    private static string StripVersionSuffixForDedupe(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var stripped = Regex.Replace(title, @"\s*[\(\[（【][^)\]）】]{1,40}[\)\]）】]\s*$", string.Empty);
        stripped = Regex.Replace(stripped, @"\s*[-—–]\s*(?:live|remaster(?:ed)?|acoustic|ver\.?|version|版本).*$", string.Empty, RegexOptions.IgnoreCase);
        return stripped.Trim();
    }

    private static string FormatCuratedSetQueueNotice(string contextName, IReadOnlyList<Track> tracks)
    {
        var header = AppLanguage.T(
            $"已编排「{contextName}」播放队列（{tracks.Count} 首）：",
            $"Queued \"{contextName}\" ({tracks.Count} tracks):");
        var lines = tracks.Select((t, i) =>
        {
            var artist = string.IsNullOrWhiteSpace(t.Artist) ? string.Empty : $" - {t.Artist}";
            return $"{i + 1}. {t.Title}{artist}";
        });
        return header + Environment.NewLine + string.Join(Environment.NewLine, lines);
    }

    private static OnlineTrack SelectBestTrack(
        string query,
        IReadOnlyList<OnlineTrack> results,
        bool preferArtistMatch)
    {
        if (!preferArtistMatch)
            return results[0];

        var normalizedQuery = NormalizeForMusicCompare(query);
        if (normalizedQuery.Length >= 2)
        {
            var artists = results
                .Select(track => (Track: track, Artist: NormalizeForMusicCompare(track.Artist)))
                .Where(candidate => candidate.Artist.Length > 0)
                .ToList();
            var artistMatch = artists
                .FirstOrDefault(candidate => candidate.Artist.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase))
                .Track
                ?? artists
                    .FirstOrDefault(candidate => candidate.Artist.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
                    .Track
                ?? artists
                    .FirstOrDefault(candidate => normalizedQuery.Contains(candidate.Artist, StringComparison.OrdinalIgnoreCase))
                    .Track;

            if (artistMatch != null)
                return artistMatch;
        }

        return results[0];
    }

    private Task<System.Collections.Generic.List<OnlineTrack>> SearchMusicAsync(
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        if (_musicSearchService is MusicSourceBroker broker)
            return broker.SearchDjRequestAsync(query, limit, cancellationToken);

        if (_musicSearchService is IMusicSourceBroker multi)
            return multi.SearchAsync(query, limit, cancellationToken);

        return _musicSearchService.SearchAsync(query, limit)
            .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
    }

    /// <summary>
    /// 解析并构造可播放 Track：broker 路径拿完整 ResolveTrackResult（首播即携带播放头/声明值，
    /// 非 broker 兜底只有 URL）。
    /// </summary>
    private async Task<Track?> ResolvePlayableTrackAsync(
        OnlineTrack track,
        CancellationToken cancellationToken)
    {
        if (_musicSearchService is IMusicSourceBroker multi)
        {
            var resolution = await multi.ResolveTrackAsync(track, forceRefresh: false, cancellationToken);
            return resolution == null ? null : track.ToTrack(resolution);
        }

        var url = await _musicSearchService.GetPlayUrlAsync(track.Id)
            .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return string.IsNullOrWhiteSpace(url) ? null : track.ToTrack(url);
    }

    private static string MapExpression(string emotion) => emotion switch
    {
        "happy" => "smile",
        "sad" => "droopy",
        "angry" => "droopy",
        "surprised" => "smile",
        _ => "idle"
    };

    private static string MapMotion(string emotion) => emotion switch
    {
        "happy" => "wave",
        "surprised" => "wave",
        "sad" => "nod",
        "angry" => "nod",
        _ => "idle"
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetimeCts.Cancel();
        _ttsSub.Dispose();
        _audioService.TtsLevelChanged -= OnTtsLevelFromService;
        _ttsCommandSub.Dispose();
        _commandQueueSub.Dispose();
        _commandQueue.Dispose();
        _ttsErrorSub.Dispose();
        _stateSub.Dispose();
        _sttProgressSub.Dispose();
        AppLanguage.Changed -= _onLanguageChanged;
        _statusAutoDismissSub?.Dispose();

        _audioService.SetVoiceCaptureActive(false);
        var session = Interlocked.Exchange(ref _activeRecording, null);
        if (session != null)
        {
            session.MaxDurationTimer?.Dispose();
            session.MaxDurationTimer = null;
            try { session.RecorderSession?.Dispose(); } catch (Exception ex) { Log.Debug(ex, "Failed to dispose recording session during shutdown"); }
            TryDeleteFile(session.WavPath);
        }
    }
}

public sealed record DjResponse(
    string DisplayText,
    string? Command,
    string Emotion,
    IReadOnlyList<DjSettingChangeRequest>? SettingChanges = null)
{
    /// <summary>指令的结构化形式；Command 是它编码后交给指令队列的字符串。</summary>
    public DjPlaybackCommand? PlaybackCommand { get; init; }

    public IReadOnlyList<DjSettingChangeRequest> ResolvedSettingChanges =>
        SettingChanges ?? Array.Empty<DjSettingChangeRequest>();
}

internal sealed record CuratedSetCommand(
    string? Title,
    string? Query,
    IReadOnlyList<string> Queries,
    int Count)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DjSetFallbackKind FallbackKind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, DjSetItemDetails>? ItemDetails { get; init; }

    // 听众这句原话：模型只给了通用检索词时，靠它认出这是不是某位歌手的专场
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ListenerText { get; init; }
}
