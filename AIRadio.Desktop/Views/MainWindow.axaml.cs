using System;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using ReactiveUI;

namespace AIRadio.Desktop.Views;

public partial class MainWindow : Window, IDisposable
{
    private const double CompactWidth = 384;
    private const double CompactHeight = 100;
    private const double StandardMinWidth = 700;
    private const double StandardMinHeight = 700;

    private ViewModels.MainWindowViewModel? _activeVm;
    private Border? _avatarBorder;
    private DjPixelAvatarView? _avatarPixelView;
    private Action<string, string>? _djVisualCueHandler;
    private Action<float>? _ttsLevelHandler;
    private IDisposable? _speakingSub;
    private IDisposable? _emotionSub;
    private IDisposable? _characterSub;
    private IDisposable? _blinkClockSub;
    private IDisposable? _closeConfirmSub;
    private CancellationTokenSource? _mouthCts;
    private CancellationTokenSource? _blinkCts;
    private volatile float _ttsTargetLevel;
    private float _mouthSmoothed;
    private IDisposable? _compactModeSub;
    private IDisposable? _compactTopmostSub;
    private WindowBoundsSnapshot? _standardBounds;
    private readonly List<DispatcherTimer> _iconReassertTimers = [];

    // 任务栏按钮图标在窗口可见后才向窗口线程同步拉取；启动期 UI 线程若被卡住
    // （调试器符号加载、冷启动 IO），拉取超时后任务栏画灰色占位方块且不会重试，
    // 用户须最小化/还原才能恢复。可见后延时两次重发图标（新 WindowIcon 实例触发
    // WM_SETICON 与 Avalonia 自带的任务栏重绘提示）即可免点击自愈；图标内容相同，
    // 正常启动下重发无视觉变化。internal 供测试锚定两档（短档速愈+长档兜慢启动）。
    internal static readonly TimeSpan[] IconReassertDelays =
    [
        TimeSpan.FromSeconds(1.5),
        TimeSpan.FromSeconds(6)
    ];

    private readonly record struct WindowBoundsSnapshot(double Width, double Height, PixelPoint Position, WindowState State);

    public MainWindow()
    {
        InitializeComponent();
        InputFocusRelease.Attach(this);
        _avatarBorder = this.FindControl<Border>("AvatarBorder");
        _avatarPixelView = this.FindControl<DjPixelAvatarView>("AvatarPixelView");
        Opened += OnOpenedScheduleTaskbarIconReassert;
        PropertyChanged += OnWindowVisualStateChanged;

        DataContextChanged += (_, _) =>
        {
            if (DataContext is ViewModels.MainWindowViewModel vm)
            {
                if (_activeVm != null)
                {
                    _compactModeSub?.Dispose();
                    _compactModeSub = null;
                    _compactTopmostSub?.Dispose();
                    _compactTopmostSub = null;
                    _speakingSub?.Dispose();
                    _speakingSub = null;
                    _emotionSub?.Dispose();
                    _emotionSub = null;
                    _characterSub?.Dispose();
                    _characterSub = null;
                    _blinkClockSub?.Dispose();
                    _blinkClockSub = null;
                    _closeConfirmSub?.Dispose();
                    _closeConfirmSub = null;
                    StopSpeechMouthLoop();
                    StopBlink();
                    if (_djVisualCueHandler != null)
                    {
                        _activeVm.ChatVM.DjVisualCue -= _djVisualCueHandler;
                        _activeVm.DjVisualCue -= _djVisualCueHandler;
                    }
                    if (_ttsLevelHandler != null)
                    {
                        _activeVm.ChatVM.TtsLevelChanged -= _ttsLevelHandler;
                    }
                    _activeVm.RequestHideWindow -= OnRequestHideWindow;
                    _activeVm.RequestExitWindow -= OnRequestExitWindow;
                }

                _activeVm = vm;
                vm.RequestHideWindow += OnRequestHideWindow;
                vm.RequestExitWindow += OnRequestExitWindow;
                _djVisualCueHandler = OnDjVisualCue;
                vm.ChatVM.DjVisualCue += _djVisualCueHandler;
                vm.DjVisualCue += _djVisualCueHandler;
                _ttsLevelHandler = OnTtsLevelChanged;
                vm.ChatVM.TtsLevelChanged += _ttsLevelHandler;

                // 说话中像素头像嘴型随 TTS 播放链真实音量实时开合；闲置期自然眨眼
                _speakingSub = vm.ChatVM.WhenAnyValue(x => x.IsSpeaking)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => UpdateAvatarVisualLoops());

                // 聊天/串场情绪同步驱动像素头像眉眼与表情
                _emotionSub = vm.ChatVM.WhenAnyValue(x => x.DjEmotion)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(emotion => ApplyAvatarEmotion(emotion));

                // 切换主播时重置表情与口型，避免上一位主播的残留状态落在新主播脸上
                _characterSub = vm.WhenAnyValue(x => x.SelectedCharacter)
                    .Skip(1)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ =>
                    {
                        StopBlink();
                        if (_avatarPixelView != null)
                        {
                            _avatarPixelView.Emotion = "neutral";
                            _avatarPixelView.MouthOpenLevel = 0;
                        }
                    });

                // 复用 MainWindowViewModel 既有 1Hz 时钟触发自然眨眼（零额外常驻定时器，随 vm.Dispose 自动终止）
                _blinkClockSub = vm.WhenAnyValue(x => x.Now)
                    .Skip(1)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(now => MaybeTriggerNaturalBlink(now.Second));

                // 关闭确认窗弹出时暂停像素动效、点击取消后对称恢复正在进行的说话口型
                _closeConfirmSub = vm.WhenAnyValue(x => x.IsCloseConfirmOpen)
                    .Skip(1)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => UpdateAvatarVisualLoops());

                // 简洁模式切换时收缩/还原窗口尺寸并同步视觉活跃门控；订阅先于 InitializeAsync 的模式恢复
                _compactModeSub = vm.WhenAnyValue(x => x.IsCompactMode)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(compact =>
                    {
                        ApplyCompactMode(compact);
                        UpdateAvatarVisualLoops();
                    });

                // 简洁模式下置顶开关变化时实时生效（标准模式不置顶）
                _compactTopmostSub = vm.SettingsVM.WhenAnyValue(x => x.CompactModeTopmost)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(topmost =>
                    {
                        if (vm.IsCompactMode)
                            Topmost = topmost;
                    });

                // Keep search explicit. Auto-search can leave the UI waiting on a
                // partial keyword while the user is still typing.
            }
        };
    }

    private void ApplyCompactMode(bool compact)
    {
        if (compact)
        {
            // 保存标准模式边界以便还原；最大化状态先回到正常态才能收缩
            _standardBounds = new WindowBoundsSnapshot(Width, Height, Position, WindowState);
            WindowState = WindowState.Normal;
            MinWidth = CompactWidth;
            MinHeight = CompactHeight;
            Width = CompactWidth;
            Height = CompactHeight;
            Topmost = _activeVm is { SettingsVM.CompactModeTopmost: true };
        }
        else
        {
            Topmost = false;
            MinWidth = StandardMinWidth;
            MinHeight = StandardMinHeight;
            if (_standardBounds is { } bounds)
            {
                Width = bounds.Width;
                Height = bounds.Height;
                Position = bounds.Position;
                if (bounds.State == WindowState.Maximized)
                    WindowState = WindowState.Maximized;
            }
        }
    }

    private void OnOpenedScheduleTaskbarIconReassert(object? sender, EventArgs e)
    {
        Opened -= OnOpenedScheduleTaskbarIconReassert;
        foreach (var delay in IconReassertDelays)
        {
            var timer = new DispatcherTimer { Interval = delay };
            var pending = true;
            timer.Tick += (_, _) =>
            {
                if (!pending) return;
                pending = false;
                timer.Stop();
                ReassertTaskbarIcon();
            };
            timer.Start();
            _iconReassertTimers.Add(timer);
        }
    }

    // internal 供 headless 测试直驱（同 OnDjVisualCue 手法）；Avalonia 属性值按引用
    // 比较，新实例必然穿透 styled property 的相等短路、重发到平台层
    internal void ReassertTaskbarIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://AIRadio/Assets/airadio.ico"));
            Icon = new WindowIcon(stream);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Taskbar icon reassert failed");
        }
    }

    private void OnDismissOverlayPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is ViewModels.MainWindowViewModel vm)
        {
            vm.CloseOverlays();
            e.Handled = true;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is ViewModels.MainWindowViewModel vm)
        {
            // 简洁模式下 Esc 优先用于还原标准模式
            if (vm.IsCompactMode)
                vm.ToggleCompactModeCommand.Execute(Unit.Default).Subscribe();
            else
                vm.CloseOverlays();
            e.Handled = true;
        }
    }

    private bool _bouncing;

    // internal 供 headless 测试直驱（事件订阅接线由 DataContextChanged 建立，同 ClockStage.RouteStageTap 手法）
    internal async void OnDjVisualCue(string expression, string motion)
    {
        ApplyAvatarEmotion(expression);
        if (_bouncing) return; // 串场/TTS 分段触发快于动画时长时避免多段 bounce 并发交错闪烁
        if (_avatarBorder is Border border)
        {
            try
            {
                _bouncing = true;
                await Animations.PlayBounceAsync(border);
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "DJ avatar bounce animation failed");
            }
            finally
            {
                _bouncing = false;
            }
        }
    }

    private void ApplyAvatarEmotion(string? emotion)
    {
        if (_avatarPixelView == null)
            return;
        _avatarPixelView.Emotion = DjPixelAvatarView.NormalizeEmotion(emotion);
    }

    public bool IsExplicitExit { get; set; }

    private void OnRequestHideWindow() => Hide();

    private void OnRequestExitWindow()
    {
        IsExplicitExit = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (IsExplicitExit)
        {
            base.OnClosing(e);
            return;
        }

        if (DataContext is ViewModels.MainWindowViewModel vm)
        {
            var action = vm.SettingsVM.CloseAction;
            var prompted = vm.SettingsVM.HasPromptedCloseAction;

            if (action == "exit")
            {
                base.OnClosing(e);
                return;
            }

            if (action == "tray" && prompted)
            {
                e.Cancel = true;
                vm.CloseOverlays();
                Hide();
                return;
            }

            // 首次关闭或设置为每次询问：弹出确认浮层（若处于简洁模式先切回标准模式以展示浮层）
            if (vm.IsCompactMode)
                vm.IsCompactMode = false;
            e.Cancel = true;
            vm.CloseDialogIsTray = action != "exit";
            vm.CloseDialogIsExit = action == "exit";
            vm.CloseDialogRemember = !prompted;
            vm.CloseOverlays();
            vm.IsCloseConfirmOpen = true;
            StopSpeechMouthLoop();
            StopBlink();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    // 播放线程调用：只写目标值，UI 侧由口型循环轮询消费，不触碰控件；非说话期忽略杂散峰值
    internal void OnTtsLevelChanged(float level)
    {
        if (_activeVm?.ChatVM.IsSpeaking == true)
            _ttsTargetLevel = Math.Clamp(level, 0f, 1f);
    }

    /// <summary>视觉活跃门控：窗口可见、未最小化、未弹出关闭确认且处于标准模式时才运转像素头像口型与眨眼动效。</summary>
    internal bool IsAvatarVisualActive
        => IsVisible
           && WindowState != WindowState.Minimized
           && (_activeVm == null || (!_activeVm.IsCompactMode && !_activeVm.IsCloseConfirmOpen && !_activeVm.IsDisposed));

    private void OnWindowVisualStateChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty)
            UpdateAvatarVisualLoops();
    }

    private void UpdateAvatarVisualLoops()
    {
        var speaking = _activeVm?.ChatVM.IsSpeaking ?? false;
        var visualActive = IsAvatarVisualActive;

        // 1. TTS 音量口型同步仅在说话且视觉活跃时运行
        if (speaking && visualActive)
            StartSpeechMouthLoop();
        else
            StopSpeechMouthLoop();

        // 2. 隐藏/最小化/简洁模式立即收起进行中的单次眨眼
        if (!visualActive)
            StopBlink();
    }

    private void StartSpeechMouthLoop()
    {
        if (_avatarPixelView is not DjPixelAvatarView avatar)
            return;
        if (_mouthCts is { IsCancellationRequested: false })
            return;
        _mouthCts?.Dispose();
        _mouthCts = new CancellationTokenSource();
        _mouthSmoothed = 0f;
        _ = RunSpeechMouthLoopAsync(avatar, _mouthCts.Token);
    }

    private void StopSpeechMouthLoop()
    {
        _mouthCts?.Cancel();
        _mouthCts?.Dispose();
        _mouthCts = null;
        _ttsTargetLevel = 0f;
        _mouthSmoothed = 0f;
        if (_avatarPixelView is DjPixelAvatarView avatar)
            avatar.MouthOpenLevel = 0;
    }

    // 说话期口型同步：目标取播放链实时峰值（γ=0.5 抬高轻声字音的可感对比），30fps
    // 快速趋近并经四档滞回映射（0 闭 / 1 微张 / 2 半开 / 3 大张），句间停顿自然回落闭嘴
    private async Task RunSpeechMouthLoopAsync(DjPixelAvatarView avatar, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!IsAvatarVisualActive || _activeVm?.ChatVM.IsSpeaking != true)
                {
                    StopSpeechMouthLoop();
                    return;
                }
                var target = (float)Math.Sqrt(Math.Clamp(_ttsTargetLevel, 0f, 1f));
                _mouthSmoothed += (target - _mouthSmoothed) * 0.45f;
                var nextLevel = DjPixelAvatarView.ComputeMouthLevel(_mouthSmoothed, avatar.MouthOpenLevel);
                if (avatar.MouthOpenLevel != nextLevel)
                    avatar.MouthOpenLevel = nextLevel;
                await Task.Delay(33, token);
            }
        }
        catch (OperationCanceledException)
        {
            // 停止说话的闭嘴复位由 StopSpeechMouthLoop 负责
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "TTS avatar lip-sync loop failed");
        }
    }

    // 非均匀秒表（间隔 4–6 秒），复用现有 1Hz 时钟秒针触发单次 130ms 自然眨眼，无常驻额外定时器
    private static bool IsNaturalBlinkSecond(int second) => second is 3 or 8 or 14 or 19 or 24 or 30 or 35 or 41 or 46 or 52 or 57;

    private void MaybeTriggerNaturalBlink(int second)
    {
        if (!IsNaturalBlinkSecond(second) || !IsAvatarVisualActive || _avatarPixelView is not DjPixelAvatarView avatar)
            return;
        if (_blinkCts is { IsCancellationRequested: false })
            return;
        _blinkCts?.Dispose();
        var cts = new CancellationTokenSource();
        _blinkCts = cts;
        _ = RunSingleBlinkAsync(avatar, cts);
    }

    private async Task RunSingleBlinkAsync(DjPixelAvatarView avatar, CancellationTokenSource cts)
    {
        try
        {
            avatar.IsBlinking = true;
            await Task.Delay(130, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "DJ avatar blink failed");
        }
        finally
        {
            avatar.IsBlinking = false;
            if (ReferenceEquals(_blinkCts, cts))
            {
                _blinkCts = null;
                cts.Dispose();
            }
        }
    }

    private void StopBlink()
    {
        _blinkCts?.Cancel();
        _blinkCts?.Dispose();
        _blinkCts = null;
        if (_avatarPixelView is DjPixelAvatarView avatar)
            avatar.IsBlinking = false;
    }

    private void OnSleepTimerOptionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Button.OnClick 先触发 Click 事件再执行 Command；若同步 Hide() 会拆离 Flyout
        // 导致 Button.Command 绑定失效而跳过 SetSleepTimerCommand。推迟到当前点击管线结束后收起。
        Dispatcher.UIThread.Post(() =>
        {
            if (SleepTimerButton?.Flyout is { IsOpen: true } flyout)
                flyout.Hide();
        });
    }

    private void OnWebRemoteSettingsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (WebRemoteButton?.Flyout is { IsOpen: true } flyout)
                flyout.Hide();
        });
    }

    public void Dispose()
    {
        PropertyChanged -= OnWindowVisualStateChanged;
        _compactModeSub?.Dispose();
        _compactTopmostSub?.Dispose();
        _speakingSub?.Dispose();
        _emotionSub?.Dispose();
        _characterSub?.Dispose();
        _blinkClockSub?.Dispose();
        _closeConfirmSub?.Dispose();
        foreach (var timer in _iconReassertTimers) timer.Stop();
        _iconReassertTimers.Clear();
        StopSpeechMouthLoop();
        StopBlink();
        if (_activeVm != null)
        {
            if (_djVisualCueHandler != null)
            {
                _activeVm.ChatVM.DjVisualCue -= _djVisualCueHandler;
                _activeVm.DjVisualCue -= _djVisualCueHandler;
            }
            if (_ttsLevelHandler != null)
            {
                _activeVm.ChatVM.TtsLevelChanged -= _ttsLevelHandler;
            }
            _activeVm.RequestHideWindow -= OnRequestHideWindow;
            _activeVm.RequestExitWindow -= OnRequestExitWindow;
        }
    }
}
