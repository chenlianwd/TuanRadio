using System;
using System.Reactive;
using System.Reactive.Linq;
using AIRadio.Desktop.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ReactiveUI;

namespace AIRadio.Desktop.Views;

/// <summary>简洁模式两行紧凑卡：行 1 拖动/双击还原，行 2 播放控制 + 微光进度条 + 迷你频谱（样式与主界面同步，点击循环）。</summary>
public partial class CompactPlayer : UserControl
{
    private const int MiniBandCount = 8;
    internal const double VolumeWheelStep = 0.05;
    private readonly float[] _miniBands = new float[MiniBandCount];
    private MainWindowViewModel? _currentVm;
    private IDisposable? _scrubberModeSub;
    private IDisposable? _sparkProgressSub;
    private IDisposable? _trackChangeSub;
    private Window? _hostWindow;
    private Point? _infoPressPos;
    private bool _infoPressed;
    private bool _lastInfoTappedToggle;
    private PointerPressedEventArgs? _lastPressedEventArgs;
    private TopLevel? _volumeWheelTopLevel;

    private bool _isProgressHovered;
    private bool _isProgressFocused;
    private bool _isProgressDragging;
    private IPointer? _capturedProgressPointer;

    private bool _isVolumeHovered;
    private bool _isVolumeFocused;
    private bool _isVolumeDragging;
    private IPointer? _capturedVolumePointer;

    public CompactPlayer()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachViewModel(DataContext as MainWindowViewModel);
        AttachedToVisualTree += (_, _) =>
        {
            AttachHostWindow(TopLevel.GetTopLevel(this) as Window);
            AttachViewModel(DataContext as MainWindowViewModel);
            UpdateWinterAnimationSuspension();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            AttachHostWindow(null);
            DetachVolumeWheelTopLevel();
            ResetProgressInteractionState(cancelSeek: true);
            ResetVolumeInteractionState();
            AttachViewModel(null);
            UpdateWinterAnimationSuspension();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
            {
                if (!IsVisible)
                {
                    ResetProgressInteractionState(cancelSeek: true);
                    ResetVolumeInteractionState();
                }
                UpdateWinterAnimationSuspension();
            }
        };

        // 进度条微光细轨交互状态（悬停 / 获焦 / 拖拽）统一通过 CompactProgressHost.scrubber-active 驱动
        CompactProgressHost.PointerEntered += (_, _) =>
        {
            _isProgressHovered = true;
            UpdateProgressVisualState();
        };
        CompactProgressHost.PointerExited += (_, _) =>
        {
            _isProgressHovered = false;
            UpdateProgressVisualState();
        };
        CompactProgressSlider.GotFocus += (_, _) =>
        {
            _isProgressFocused = true;
            UpdateProgressVisualState();
        };
        CompactProgressSlider.LostFocus += (_, _) =>
        {
            _isProgressFocused = false;
            UpdateProgressVisualState();
        };
        CompactProgressSlider.ValueChanged += OnProgressSliderValueChanged;
        CompactProgressSlider.KeyUp += OnProgressSliderKeyUp;

        // 隧道期由 CompactProgressSlider 统一接管点按直达、拖拽与指针捕获（同 PlayerDeck）
        CompactProgressSlider.AddHandler(
            InputElement.PointerPressedEvent,
            OnProgressSliderPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        CompactProgressSlider.AddHandler(
            InputElement.PointerMovedEvent,
            OnProgressSliderMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        CompactProgressSlider.AddHandler(
            InputElement.PointerReleasedEvent,
            OnProgressSliderReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        CompactProgressSlider.AddHandler(
            InputElement.PointerCaptureLostEvent,
            OnProgressSliderCaptureLost);

        // 音量弹层滑条同款微光显影与隧道期点击直达/拖拽
        CompactVolumePopupContent.PointerEntered += (_, _) =>
        {
            _isVolumeHovered = true;
            UpdateVolumeVisualState();
        };
        CompactVolumePopupContent.PointerExited += (_, _) =>
        {
            _isVolumeHovered = false;
            UpdateVolumeVisualState();
        };
        CompactVolumeSlider.GotFocus += (_, _) =>
        {
            _isVolumeFocused = true;
            UpdateVolumeVisualState();
        };
        CompactVolumeSlider.LostFocus += (_, _) =>
        {
            _isVolumeFocused = false;
            UpdateVolumeVisualState();
        };
        CompactVolumeSlider.AddHandler(
            InputElement.PointerPressedEvent,
            OnVolumeSliderPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        CompactVolumeSlider.AddHandler(
            InputElement.PointerMovedEvent,
            OnVolumeSliderMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        CompactVolumeSlider.AddHandler(
            InputElement.PointerReleasedEvent,
            OnVolumeSliderReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        CompactVolumeSlider.AddHandler(
            InputElement.PointerCaptureLostEvent,
            OnVolumeSliderCaptureLost);

        // 音量弹层展开时支持滚轮调音量：
        // - 弹层内容（独立 PopupRoot / OverlayLayer）隧道期拦截，避免 Slider 子元素抢占或冒泡回主树双倍步进；
        // - Popup 展开时 LightDismissOverlayLayer 会盖在主窗口之上，鼠标仍停在音量按钮或简洁卡上滚轮
        //   会绕过 CompactPlayer 直达 TopLevel，因此在弹层打开期间挂接宿主 TopLevel 冒泡期兜底，
        //   关闭或脱离视觉树时立即卸载。
        CompactVolumePopupContent.AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnVolumePopupPointerWheelChanged,
            RoutingStrategies.Tunnel);
        AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnHostVolumePointerWheelChanged,
            RoutingStrategies.Bubble);
        CompactVolumePopup.Opened += OnVolumePopupOpened;
        CompactVolumePopup.Closed += OnVolumePopupClosed;
    }

    private void AttachViewModel(MainWindowViewModel? vm)
    {
        if (ReferenceEquals(_currentVm, vm))
            return;

        _scrubberModeSub?.Dispose();
        _scrubberModeSub = null;
        _sparkProgressSub?.Dispose();
        _sparkProgressSub = null;
        _trackChangeSub?.Dispose();
        _trackChangeSub = null;

        if (_currentVm != null)
            _currentVm.SpectrumVM.SpectrumReceived -= OnSpectrumReceived;

        _currentVm = vm;
        if (_currentVm != null)
        {
            _currentVm.SpectrumVM.SpectrumReceived += OnSpectrumReceived;

            // 直播流或无总时长时隐藏调谐针、切换箭头光标并禁用拖拽
            _scrubberModeSub = _currentVm.PlayerVM
                .WhenAnyValue(x => x.IsLiveStream, x => x.TotalSeconds)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(state =>
                {
                    var (isLive, totalSeconds) = state;
                    var seekable = !isLive && totalSeconds > 0;
                    CompactProgressHost.Classes.Set("scrubber-live", !seekable);
                    if (CompactWinterProgressSpark != null)
                        CompactWinterProgressSpark.IsTrackSeekable = seekable;
                });

            // 冬日进度前沿星芒跟随播放秒数与总时长滑行
            _sparkProgressSub = _currentVm.PlayerVM
                .WhenAnyValue(x => x.CurrentSeconds, x => x.TotalSeconds)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(pos =>
                {
                    if (!_isProgressDragging && CompactWinterProgressSpark != null)
                        CompactWinterProgressSpark.Progress = pos.Item2 > 0 ? pos.Item1 / pos.Item2 : 0;
                });

            // 拖拽中途切歌时取消当前拖拽态，避免松手把旧曲进度误 Seek 到新曲
            _trackChangeSub = _currentVm.PlayerVM.AudioService.TrackChanged
                ?.ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ => CancelActiveProgressDrag(notifyVm: false));
        }
        else
        {
            CompactProgressHost.Classes.Set("scrubber-live", true);
            if (CompactWinterProgressSpark != null)
            {
                CompactWinterProgressSpark.IsTrackSeekable = false;
                CompactWinterProgressSpark.Progress = 0;
            }
        }
        UpdateWinterAnimationSuspension();
    }

    private void AttachHostWindow(Window? window)
    {
        if (ReferenceEquals(_hostWindow, window))
            return;
        if (_hostWindow != null)
            _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
        _hostWindow = window;
        if (_hostWindow != null)
            _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdateWinterAnimationSuspension();
    }

    private void UpdateWinterAnimationSuspension()
    {
        var hostHidden = _hostWindow != null
            && (!_hostWindow.IsVisible || _hostWindow.WindowState == WindowState.Minimized);
        var suspended = !IsVisible || hostHidden;
        if (CompactWinterBackdrop != null)
            CompactWinterBackdrop.IsAnimationSuspended = suspended;
        if (CompactWinterProgressSpark != null)
            CompactWinterProgressSpark.IsAnimationSuspended = suspended;
    }

    private void OnSpectrumReceived(float[] data)
    {
        // 本控件常驻可视树、标准模式下不可见：跳过隐藏状态的逐帧属性写
        if (!IsVisible)
            return;

        // SpectrumViewModel 已把事件切到 UI 线程；32 段降采样为 8 段（分组均值）——
        // 46px 宽内 32 柱会被钳到 2px 宽度下限相互重叠
        DownsampleBands(data, _miniBands);
        CompactSpectrum.SetBands(_miniBands);
    }

    /// <summary>把 FFT 频段降采样到迷你频谱段数（分组均值）。internal static 供测试直驱。</summary>
    internal static void DownsampleBands(float[] data, float[] target)
    {
        if (data.Length <= target.Length)
        {
            for (var i = 0; i < target.Length; i++)
                target[i] = i < data.Length ? data[i] : 0f;
            return;
        }

        for (var i = 0; i < target.Length; i++)
        {
            var start = i * data.Length / target.Length;
            var end = (i + 1) * data.Length / target.Length;
            float sum = 0;
            for (var j = start; j < end; j++)
                sum += data[j];
            target[i] = sum / (end - start);
        }
    }

    private void OnSpectrumTapped(object? sender, TappedEventArgs e)
    {
        // 与主舞台频谱列同一手势语义：点击循环样式（CycleSpectrumStyleCommand 内含持久化）
        if (DataContext is MainWindowViewModel vm)
            vm.CycleSpectrumStyleCommand.Execute(Unit.Default).Subscribe();
    }

    private bool IsVolumePopupOpen =>
        CompactVolumePopup.IsOpen || CompactVolumeButton.IsChecked == true;

    private void OnVolumePopupOpened(object? sender, EventArgs e)
    {
        AttachVolumeWheelTopLevel();
    }

    private void OnVolumePopupClosed(object? sender, EventArgs e)
    {
        DetachVolumeWheelTopLevel();
        ResetVolumeInteractionState();
    }

    private void AttachVolumeWheelTopLevel()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (ReferenceEquals(_volumeWheelTopLevel, topLevel))
            return;
        DetachVolumeWheelTopLevel();
        if (topLevel == null)
            return;
        topLevel.AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnHostVolumePointerWheelChanged,
            RoutingStrategies.Bubble);
        _volumeWheelTopLevel = topLevel;
    }

    private void DetachVolumeWheelTopLevel()
    {
        if (_volumeWheelTopLevel == null)
            return;
        _volumeWheelTopLevel.RemoveHandler(
            InputElement.PointerWheelChangedEvent,
            OnHostVolumePointerWheelChanged);
        _volumeWheelTopLevel = null;
    }

    private void OnVolumePopupPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled || !IsVolumePopupOpen)
            return;
        if (TryAdjustVolumeByWheel(e.Delta))
            e.Handled = true;
    }

    private void OnHostVolumePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled || !IsVisible || !IsVolumePopupOpen)
            return;
        if (TryAdjustVolumeByWheel(e.Delta))
            e.Handled = true;
    }

    private bool TryAdjustVolumeByWheel(Vector delta)
    {
        if (DataContext is not MainWindowViewModel vm)
            return false;
        if (!TryComputeWheelVolume(vm.PlayerVM.Volume, delta, out var nextVolume))
            return false;
        vm.PlayerVM.Volume = nextVolume;
        return true;
    }

    /// <summary>按滚轮增量计算目标音量（每格 5%，钳制在 [0, 1]）。internal static 供测试直驱。</summary>
    internal static bool TryComputeWheelVolume(float currentVolume, Vector delta, out float nextVolume)
    {
        if (!double.IsFinite(delta.X) || !double.IsFinite(delta.Y))
        {
            nextVolume = currentVolume;
            return false;
        }

        var wheelDelta = delta.Y != 0 ? delta.Y : delta.X;
        if (wheelDelta == 0)
        {
            nextVolume = currentVolume;
            return false;
        }

        var clampedCurrent = Math.Clamp((double)currentVolume, 0.0, 1.0);
        var rawNext = clampedCurrent + wheelDelta * VolumeWheelStep;
        var rounded = Math.Round(rawNext, 4, MidpointRounding.AwayFromZero);
        nextVolume = (float)Math.Clamp(rounded, 0.0, 1.0);
        return true;
    }

    private void UpdateProgressVisualState()
    {
        var active = _isProgressHovered || _isProgressFocused || _isProgressDragging;
        CompactProgressHost.Classes.Set("scrubber-active", active);
        if (CompactWinterProgressSpark != null)
            CompactWinterProgressSpark.IsScrubberActive = active;
    }

    private void CancelActiveProgressDrag(bool notifyVm)
    {
        if (!_isProgressDragging)
            return;
        _isProgressDragging = false;
        ReleaseProgressCapture();
        UpdateProgressVisualState();
        if (notifyVm && DataContext is MainWindowViewModel vm)
            vm.PlayerVM.CancelSeek();
    }

    private void ResetProgressInteractionState(bool cancelSeek)
    {
        _isProgressHovered = false;
        _isProgressFocused = false;
        if (_isProgressDragging)
        {
            _isProgressDragging = false;
            ReleaseProgressCapture();
            if (cancelSeek && DataContext is MainWindowViewModel vm)
                vm.PlayerVM.CancelSeek();
        }
        UpdateProgressVisualState();
    }

    private void ReleaseProgressCapture()
    {
        var pointer = _capturedProgressPointer;
        _capturedProgressPointer = null;
        if (pointer != null && ReferenceEquals(pointer.Captured, CompactProgressSlider))
            pointer.Capture(null);
    }

    private void OnProgressSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isProgressDragging && DataContext is MainWindowViewModel vm)
        {
            vm.PlayerVM.UpdateSeekPreview(e.NewValue);
            if (CompactWinterProgressSpark != null && CompactProgressSlider.Maximum > 0)
                CompactWinterProgressSpark.Progress = e.NewValue / CompactProgressSlider.Maximum;
        }
    }

    private void OnProgressSliderKeyUp(object? sender, KeyEventArgs e)
    {
        if (_isProgressDragging)
            return;
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down
            or Key.PageUp or Key.PageDown or Key.Home or Key.End))
            return;
        if (DataContext is MainWindowViewModel vm && !vm.PlayerVM.IsLiveStream && vm.PlayerVM.TotalSeconds > 0)
            vm.PlayerVM.SeekTo(CompactProgressSlider.Value);
    }

    private void OnProgressSliderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(CompactProgressSlider).Properties.IsLeftButtonPressed)
            return;
        if (DataContext is not MainWindowViewModel vm)
            return;
        // 直播流或无总时长时禁止进入拖拽态，并拦截 Slider 原生点按防止无意义改值
        if (vm.PlayerVM.IsLiveStream || vm.PlayerVM.TotalSeconds <= 0)
        {
            e.Handled = true;
            return;
        }
        _isProgressDragging = true;
        _capturedProgressPointer = e.Pointer;
        e.Pointer.Capture(CompactProgressSlider);
        UpdateProgressVisualState();
        vm.PlayerVM.StartSeek();
        UpdateProgressSliderFromPointer(e.GetPosition(CompactProgressSlider).X, vm);
        vm.PlayerVM.UpdateSeekPreview(CompactProgressSlider.Value);
        e.Handled = true;
    }

    private void OnProgressSliderMoved(object? sender, PointerEventArgs e)
    {
        if (!_isProgressDragging)
            return;
        if (DataContext is MainWindowViewModel vm)
            UpdateProgressSliderFromPointer(e.GetPosition(CompactProgressSlider).X, vm);
        e.Handled = true;
    }

    private void UpdateProgressSliderFromPointer(double pointerX, MainWindowViewModel vm)
    {
        if (vm.PlayerVM.IsLiveStream)
            return;
        var width = CompactProgressSlider.Bounds.Width;
        var span = CompactProgressSlider.Maximum - CompactProgressSlider.Minimum;
        if (width <= 0 || span <= 0)
            return;
        var ratio = Math.Clamp(pointerX / width, 0.0, 1.0);
        CompactProgressSlider.Value = CompactProgressSlider.Minimum + ratio * span;
    }

    private void OnProgressSliderReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isProgressDragging)
            return;
        FinishProgressDrag();
        e.Handled = true;
    }

    private void OnProgressSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isProgressDragging)
            return;
        _capturedProgressPointer = null;
        FinishProgressDrag();
    }

    private void FinishProgressDrag()
    {
        _isProgressDragging = false;
        ReleaseProgressCapture();
        UpdateProgressVisualState();
        if (DataContext is MainWindowViewModel vm)
            vm.PlayerVM.EndSeek(CompactProgressSlider.Value);
    }

    private void UpdateVolumeVisualState()
    {
        CompactVolumePopupContent.Classes.Set("volume-active",
            _isVolumeHovered || _isVolumeFocused || _isVolumeDragging);
    }

    private void ResetVolumeInteractionState()
    {
        _isVolumeHovered = false;
        _isVolumeFocused = false;
        if (_isVolumeDragging)
        {
            _isVolumeDragging = false;
            ReleaseVolumeCapture();
        }
        UpdateVolumeVisualState();
    }

    private void ReleaseVolumeCapture()
    {
        var pointer = _capturedVolumePointer;
        _capturedVolumePointer = null;
        if (pointer != null && ReferenceEquals(pointer.Captured, CompactVolumeSlider))
            pointer.Capture(null);
    }

    private void OnVolumeSliderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(CompactVolumeSlider).Properties.IsLeftButtonPressed)
            return;
        _isVolumeDragging = true;
        _capturedVolumePointer = e.Pointer;
        e.Pointer.Capture(CompactVolumeSlider);
        UpdateVolumeVisualState();
        UpdateVolumeSliderFromPointer(e.GetPosition(CompactVolumeSlider).X);
        e.Handled = true;
    }

    private void OnVolumeSliderMoved(object? sender, PointerEventArgs e)
    {
        if (!_isVolumeDragging)
            return;
        UpdateVolumeSliderFromPointer(e.GetPosition(CompactVolumeSlider).X);
        e.Handled = true;
    }

    private void UpdateVolumeSliderFromPointer(double pointerX)
    {
        var width = CompactVolumeSlider.Bounds.Width;
        var span = CompactVolumeSlider.Maximum - CompactVolumeSlider.Minimum;
        if (width <= 0 || span <= 0)
            return;
        var ratio = Math.Clamp(pointerX / width, 0.0, 1.0);
        CompactVolumeSlider.Value = CompactVolumeSlider.Minimum + ratio * span;
    }

    private void OnVolumeSliderReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isVolumeDragging)
            return;
        FinishVolumeDrag();
        e.Handled = true;
    }

    private void OnVolumeSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isVolumeDragging)
            return;
        _capturedVolumePointer = null;
        FinishVolumeDrag();
    }

    private void FinishVolumeDrag()
    {
        _isVolumeDragging = false;
        ReleaseVolumeCapture();
        UpdateVolumeVisualState();
    }

    private void OnDragAreaPressed(object? sender, PointerPressedEventArgs e)
    {
        // 命中行内按钮（收藏/置顶/展开/最小化/关闭）时不启动窗口拖动
        if (InteractionGuards.IsOverButton(e.Source))
            return;

        if (TopLevel.GetTopLevel(this) is Window window &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            try { window.BeginMoveDrag(e); }
            catch { /* 平台在部分状态下可能拒绝拖动 */ }
        }
    }

    private void OnTrackInfoPressed(object? sender, PointerPressedEventArgs e)
    {
        if (InteractionGuards.IsOverButton(e.Source))
            return;

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _infoPressPos = e.GetPosition(this);
            _infoPressed = true;
            _lastPressedEventArgs = e;
            // 不在此重置 _lastInfoTappedToggle：DoubleTapped 经 RouteFinished 在整条按下路由
            // 完成后才触发，若此处重置，OnExpandDoubleTapped 的撤销分支永远读到 false
            e.Handled = true;
        }
    }

    private void OnTrackInfoMoved(object? sender, PointerEventArgs e)
    {
        if (!_infoPressed || _infoPressPos == null)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _infoPressed = false;
            _lastPressedEventArgs = null;
            return;
        }

        var current = e.GetPosition(this);
        var distance = current - _infoPressPos.Value;
        if (Math.Abs(distance.X) > 4 || Math.Abs(distance.Y) > 4)
        {
            _infoPressed = false;
            var pressedArgs = _lastPressedEventArgs;
            _lastPressedEventArgs = null;
            if (pressedArgs != null && TopLevel.GetTopLevel(this) is Window window)
            {
                try { window.BeginMoveDrag(pressedArgs); }
                catch { /* 平台在部分状态下可能拒绝拖动 */ }
            }
        }
    }

    private void OnTrackInfoReleased(object? sender, PointerReleasedEventArgs e)
    {
        _lastPressedEventArgs = null;
        if (_infoPressed)
        {
            _infoPressed = false;
            _lastInfoTappedToggle = true;
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ToggleCompactLyricsCommand?.Execute().Subscribe();
            }
            e.Handled = true;
        }
    }

    private void OnTrackInfoCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _infoPressed = false;
        _lastPressedEventArgs = null;
    }

    private void OnExpandDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (InteractionGuards.IsOverButton(e.Source))
            return;

        e.Handled = true;

        if (DataContext is MainWindowViewModel vm && vm.IsCompactMode)
        {
            // 只撤销发生在本信息区上的双击（行内其余区域的双击不应吞掉早前单击的切换）
            if (_lastInfoTappedToggle && ReferenceEquals(e.Source, TrackInfoArea))
            {
                // 双击还原：撤销第 1 次单击造成的歌词切换
                vm.ToggleCompactLyricsCommand?.Execute().Subscribe();
                _lastInfoTappedToggle = false;
            }
            // 展开会隐藏本控件：清掉按压态，防止隐藏后路由异常的游离 release 再次切换歌词
            _infoPressed = false;
            _lastPressedEventArgs = null;
            vm.ToggleCompactModeCommand.Execute(System.Reactive.Unit.Default).Subscribe();
        }
    }

    private void OnMinimizeClicked(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            window.WindowState = WindowState.Minimized;
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            window.Close();
    }
}
