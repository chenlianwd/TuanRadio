using System;
using System.Reactive.Linq;
using AIRadio.Desktop.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using ReactiveUI;

namespace AIRadio.Desktop.Views;

/// <summary>播放器面板。seek/volume 释放与左侧三连电平条微动在此处理（spec §5.5）。</summary>
public partial class PlayerDeck : UserControl
{
    private MainWindowViewModel? _boundVm;
    private IDisposable? _playingSub;
    private IDisposable? _scrubberModeSub;
    private IDisposable? _sleighProgressSub;
    private IDisposable? _trackChangeSub;
    private IDisposable? _compactModeSub;
    private Window? _hostWindow;
    private readonly double[] _meterLevels = [1.0, 1.0, 1.0];
    private bool _meterAtBaseline = true;
    private bool _isScrubberHovered;
    private bool _isScrubberFocused;
    private bool _isScrubberDragging;
    private IPointer? _capturedScrubberPointer;
    private bool _isVolumeHovered;
    private bool _isVolumeFocused;
    private bool _isVolumeDragging;
    private IPointer? _capturedVolumePointer;

    public PlayerDeck()
    {
        InitializeComponent();

        DataContextChanged += (_, _) => AttachViewModel(DataContext as MainWindowViewModel);
        AttachedToVisualTree += (_, _) =>
        {
            AttachHostWindow(TopLevel.GetTopLevel(this) as Window);
            AttachViewModel(DataContext as MainWindowViewModel);
            UpdateSleighSuspension();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            AttachHostWindow(null);
            ResetScrubberInteractionState(cancelSeek: true);
            ResetVolumeInteractionState();
            AttachViewModel(null);
        };
        PropertyChanged += (_, e) =>
        {
            // 切入简洁模式等隐藏宿主时复位悬停/拖拽态，避免切回后残留展开态
            if (e.Property == IsVisibleProperty)
            {
                if (!IsVisible)
                {
                    ResetScrubberInteractionState(cancelSeek: true);
                    ResetVolumeInteractionState();
                }
                UpdateSleighSuspension();
            }
        };

        // 边缝光带热区交互状态（悬停 / 获焦 / 拖拽）统一通过 DeckRoot.scrubber-active 样式类驱动
        ProgressScrubberHost.PointerEntered += (_, _) =>
        {
            _isScrubberHovered = true;
            UpdateScrubberVisualState();
        };
        ProgressScrubberHost.PointerExited += (_, _) =>
        {
            _isScrubberHovered = false;
            UpdateScrubberVisualState();
        };
        ProgressSlider.GotFocus += (_, _) =>
        {
            _isScrubberFocused = true;
            UpdateScrubberVisualState();
        };
        ProgressSlider.LostFocus += (_, _) =>
        {
            _isScrubberFocused = false;
            UpdateScrubberVisualState();
        };
        ProgressSlider.ValueChanged += OnProgressSliderValueChanged;
        ProgressSlider.KeyUp += OnProgressSliderKeyUp;

        // 隧道期由 ProgressSlider 统一接管点按直达、拖拽与指针捕获，避免与 Slider 内部
        // Track 拖拽双重写入；捕获持有者恒为 ProgressSlider 自身，Direct 路由的
        // PointerCaptureLostEvent 100% 送达
        ProgressSlider.AddHandler(
            InputElement.PointerPressedEvent,
            OnProgressSliderPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        ProgressSlider.AddHandler(
            InputElement.PointerMovedEvent,
            OnProgressSliderMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        ProgressSlider.AddHandler(
            InputElement.PointerReleasedEvent,
            OnProgressSliderReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        ProgressSlider.AddHandler(
            InputElement.PointerCaptureLostEvent,
            OnProgressSliderCaptureLost);

        // 音量区局部化显影（悬停 VolumeArea / 获焦 / 拖拽）由 VolumeArea.volume-active 驱动
        VolumeArea.PointerEntered += (_, _) =>
        {
            _isVolumeHovered = true;
            UpdateVolumeVisualState();
        };
        VolumeArea.PointerExited += (_, _) =>
        {
            _isVolumeHovered = false;
            UpdateVolumeVisualState();
        };
        VolumeSlider.GotFocus += (_, _) =>
        {
            _isVolumeFocused = true;
            UpdateVolumeVisualState();
        };
        VolumeSlider.LostFocus += (_, _) =>
        {
            _isVolumeFocused = false;
            UpdateVolumeVisualState();
        };
        VolumeSlider.AddHandler(
            InputElement.PointerPressedEvent,
            OnVolumeSliderPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        VolumeSlider.AddHandler(
            InputElement.PointerMovedEvent,
            OnVolumeSliderMoved,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        VolumeSlider.AddHandler(
            InputElement.PointerReleasedEvent,
            OnVolumeSliderReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        VolumeSlider.AddHandler(
            InputElement.PointerCaptureLostEvent,
            OnVolumeSliderCaptureLost);
    }

    private void AttachViewModel(MainWindowViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
            return;
        _playingSub?.Dispose();
        _playingSub = null;
        _scrubberModeSub?.Dispose();
        _scrubberModeSub = null;
        _sleighProgressSub?.Dispose();
        _sleighProgressSub = null;
        _trackChangeSub?.Dispose();
        _trackChangeSub = null;
        _compactModeSub?.Dispose();
        _compactModeSub = null;
        if (_boundVm != null)
            _boundVm.SpectrumVM.SpectrumReceived -= OnSpectrumReceived;
        _boundVm = vm;
        if (_boundVm != null)
        {
            _boundVm.SpectrumVM.SpectrumReceived += OnSpectrumReceived;
            // 暂停播放后音频服务可能立即停推频谱帧，显式监听 IsPlaying 归零复位，防止电平条冻结在半空
            _playingSub = _boundVm.PlayerVM.WhenAnyValue(x => x.IsPlaying)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(playing =>
                {
                    if (!playing)
                        ResetMeterToBaseline();
                });
            // 直播流或无总时长时隐藏调谐针、切换箭头光标并禁用拖拽
            _scrubberModeSub = _boundVm.PlayerVM
                .WhenAnyValue(x => x.IsLiveStream, x => x.TotalSeconds)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(state =>
                {
                    var (isLive, totalSeconds) = state;
                    var seekable = !isLive && totalSeconds > 0;
                    DeckRoot.Classes.Set("scrubber-live", !seekable);
                    if (WinterSleighOverlay != null)
                        WinterSleighOverlay.IsTrackSeekable = seekable;
                });
            // 驯鹿雪橇进度跟随当前播放秒数与总时长实时滑行
            _sleighProgressSub = _boundVm.PlayerVM
                .WhenAnyValue(x => x.CurrentSeconds, x => x.TotalSeconds)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(pos =>
                {
                    if (!_isScrubberDragging && WinterSleighOverlay != null)
                        WinterSleighOverlay.Progress = pos.Item2 > 0 ? pos.Item1 / pos.Item2 : 0;
                });
            // 拖拽中途发生切歌时立即取消当前拖拽态，避免松手把旧曲进度误 Seek 到新曲
            _trackChangeSub = _boundVm.PlayerVM.AudioService.TrackChanged
                ?.ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ => CancelActiveScrubberDrag(notifyVm: false));
            // 祖先 ShellCard 绑定 !IsCompactMode（PlayerDeck 自身 IsVisible 不变），
            // 切入简洁模式时主动复位悬停/获焦/拖拽态，避免切回标准模式后残留展开态
            _compactModeSub = _boundVm.WhenAnyValue(x => x.IsCompactMode)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(compact =>
                {
                    if (compact)
                    {
                        ResetScrubberInteractionState(cancelSeek: true);
                        ResetVolumeInteractionState();
                    }
                    UpdateSleighSuspension();
                });
        }
        else
        {
            DeckRoot.Classes.Set("scrubber-live", true);
            if (WinterSleighOverlay != null)
            {
                WinterSleighOverlay.IsTrackSeekable = false;
                WinterSleighOverlay.Progress = 0;
            }
        }
        UpdateSleighSuspension();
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

    private void OnHostWindowPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdateSleighSuspension();
    }

    private void UpdateSleighSuspension()
    {
        if (WinterSleighOverlay == null)
            return;
        var compact = _boundVm?.IsCompactMode == true;
        var hostHidden = _hostWindow != null
            && (!_hostWindow.IsVisible || _hostWindow.WindowState == WindowState.Minimized);
        WinterSleighOverlay.IsAnimationSuspended = compact || hostHidden;
    }

    private void UpdateScrubberVisualState()
    {
        var active = _isScrubberHovered || _isScrubberFocused || _isScrubberDragging;
        DeckRoot.Classes.Set("scrubber-active", active);
        if (WinterSleighOverlay != null)
            WinterSleighOverlay.IsScrubberActive = active;
    }

    private void CancelActiveScrubberDrag(bool notifyVm)
    {
        if (!_isScrubberDragging)
            return;
        _isScrubberDragging = false;
        ReleaseScrubberCapture();
        UpdateScrubberVisualState();
        if (notifyVm && DataContext is MainWindowViewModel vm)
            vm.PlayerVM.CancelSeek();
    }

    private void ResetScrubberInteractionState(bool cancelSeek)
    {
        _isScrubberHovered = false;
        _isScrubberFocused = false;
        if (_isScrubberDragging)
        {
            _isScrubberDragging = false;
            ReleaseScrubberCapture();
            if (cancelSeek && DataContext is MainWindowViewModel vm)
                vm.PlayerVM.CancelSeek();
        }
        UpdateScrubberVisualState();
    }

    private void ReleaseScrubberCapture()
    {
        var pointer = _capturedScrubberPointer;
        _capturedScrubberPointer = null;
        if (pointer != null && ReferenceEquals(pointer.Captured, ProgressSlider))
            pointer.Capture(null);
    }

    private void ResetMeterToBaseline()
    {
        if (_meterAtBaseline)
            return;
        _meterLevels[0] = 1.0;
        _meterLevels[1] = 1.0;
        _meterLevels[2] = 1.0;
        ApplyMeterScales();
        _meterAtBaseline = true;
    }

    private void OnSpectrumReceived(float[] data)
    {
        // 窗口最小化、隐藏托盘或切入简洁模式时零写入降耗
        if (!IsVisible || _boundVm is null || _boundVm.IsCompactMode ||
            TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Minimized })
            return;

        var isPlaying = _boundVm.PlayerVM.IsPlaying;
        if (!isPlaying || data.Length == 0)
        {
            if (_meterAtBaseline)
                return;

            var settled = true;
            for (var i = 0; i < 3; i++)
            {
                _meterLevels[i] += (1.0 - _meterLevels[i]) * 0.35;
                if (Math.Abs(_meterLevels[i] - 1.0) > 0.02)
                    settled = false;
                else
                    _meterLevels[i] = 1.0;
            }
            ApplyMeterScales();
            _meterAtBaseline = settled;
            return;
        }

        _meterAtBaseline = false;
        var third = Math.Max(1, data.Length / 3);
        var low = AverageSlice(data, 0, third);
        var mid = AverageSlice(data, third, Math.Min(data.Length, third * 2));
        var high = AverageSlice(data, Math.Min(data.Length - 1, third * 2), data.Length);

        var targets0 = 0.48 + low * 0.92;
        var targets1 = 0.42 + mid * 0.72;
        var targets2 = 0.52 + high * 1.05;

        _meterLevels[0] += (targets0 - _meterLevels[0]) * 0.40;
        _meterLevels[1] += (targets1 - _meterLevels[1]) * 0.40;
        _meterLevels[2] += (targets2 - _meterLevels[2]) * 0.40;
        ApplyMeterScales();
    }

    private static double AverageSlice(float[] data, int start, int end)
    {
        if (end <= start)
            return 0;
        double sum = 0;
        for (var i = start; i < end; i++)
            sum += Math.Clamp(data[i], 0f, 1f);
        return sum / (end - start);
    }

    private void ApplyMeterScales()
    {
        if (MiniMeterBar0?.RenderTransform is ScaleTransform s0)
            s0.ScaleY = Math.Clamp(_meterLevels[0], 0.35, 1.55);
        if (MiniMeterBar1?.RenderTransform is ScaleTransform s1)
            s1.ScaleY = Math.Clamp(_meterLevels[1], 0.35, 1.05);
        if (MiniMeterBar2?.RenderTransform is ScaleTransform s2)
            s2.ScaleY = Math.Clamp(_meterLevels[2], 0.35, 1.85);
    }

    private void OnProgressSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isScrubberDragging && DataContext is MainWindowViewModel vm)
        {
            vm.PlayerVM.UpdateSeekPreview(e.NewValue);
            if (WinterSleighOverlay != null && ProgressSlider.Maximum > 0)
                WinterSleighOverlay.Progress = e.NewValue / ProgressSlider.Maximum;
        }
    }

    private void OnProgressSliderKeyUp(object? sender, KeyEventArgs e)
    {
        if (_isScrubberDragging)
            return;
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down
            or Key.PageUp or Key.PageDown or Key.Home or Key.End))
            return;
        if (DataContext is MainWindowViewModel vm && !vm.PlayerVM.IsLiveStream && vm.PlayerVM.TotalSeconds > 0)
            vm.PlayerVM.SeekTo(ProgressSlider.Value);
    }

    private void OnProgressSliderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ProgressSlider).Properties.IsLeftButtonPressed)
            return;
        if (DataContext is not MainWindowViewModel vm)
            return;
        // 直播流或无总时长时禁止进入拖拽态，并拦截 Slider 原生点按防止无意义改值
        if (vm.PlayerVM.IsLiveStream || vm.PlayerVM.TotalSeconds <= 0)
        {
            e.Handled = true;
            return;
        }
        _isScrubberDragging = true;
        _capturedScrubberPointer = e.Pointer;
        e.Pointer.Capture(ProgressSlider);
        UpdateScrubberVisualState();
        vm.PlayerVM.StartSeek();
        UpdateSliderValueFromPointer(e.GetPosition(ProgressSlider).X, vm);
        vm.PlayerVM.UpdateSeekPreview(ProgressSlider.Value);
        e.Handled = true;
    }

    private void OnProgressSliderMoved(object? sender, PointerEventArgs e)
    {
        if (!_isScrubberDragging)
            return;
        if (DataContext is MainWindowViewModel vm)
            UpdateSliderValueFromPointer(e.GetPosition(ProgressSlider).X, vm);
        e.Handled = true;
    }

    private void UpdateSliderValueFromPointer(double pointerX, MainWindowViewModel vm)
    {
        if (vm.PlayerVM.IsLiveStream)
            return;
        var width = ProgressSlider.Bounds.Width;
        var span = ProgressSlider.Maximum - ProgressSlider.Minimum;
        if (width <= 0 || span <= 0)
            return;
        var ratio = Math.Clamp(pointerX / width, 0.0, 1.0);
        ProgressSlider.Value = ProgressSlider.Minimum + ratio * span;
    }

    private void OnProgressSliderReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isScrubberDragging)
            return;
        FinishScrubberDrag();
        e.Handled = true;
    }

    private void OnProgressSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // 正常松开时已清除 _isScrubberDragging；仅在系统打断拖拽丢失捕获时兜底提交并复位
        if (!_isScrubberDragging)
            return;
        _capturedScrubberPointer = null;
        FinishScrubberDrag();
    }

    private void FinishScrubberDrag()
    {
        _isScrubberDragging = false;
        ReleaseScrubberCapture();
        UpdateScrubberVisualState();
        if (DataContext is MainWindowViewModel vm)
            vm.PlayerVM.EndSeek(ProgressSlider.Value);
    }

    private void UpdateVolumeVisualState()
    {
        VolumeArea.Classes.Set("volume-active",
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
        if (pointer != null && ReferenceEquals(pointer.Captured, VolumeSlider))
            pointer.Capture(null);
    }

    private void OnVolumeSliderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(VolumeSlider).Properties.IsLeftButtonPressed)
            return;
        _isVolumeDragging = true;
        _capturedVolumePointer = e.Pointer;
        e.Pointer.Capture(VolumeSlider);
        UpdateVolumeVisualState();
        UpdateVolumeSliderFromPointer(e.GetPosition(VolumeSlider).X);
        e.Handled = true;
    }

    private void OnVolumeSliderMoved(object? sender, PointerEventArgs e)
    {
        if (!_isVolumeDragging)
            return;
        UpdateVolumeSliderFromPointer(e.GetPosition(VolumeSlider).X);
        e.Handled = true;
    }

    private void UpdateVolumeSliderFromPointer(double pointerX)
    {
        var width = VolumeSlider.Bounds.Width;
        var span = VolumeSlider.Maximum - VolumeSlider.Minimum;
        if (width <= 0 || span <= 0)
            return;
        var ratio = Math.Clamp(pointerX / width, 0.0, 1.0);
        // VolumeSlider.Value 已双向绑定 PlayerVM.Volume，直接写 Value 即可同步服务与百分比文本
        VolumeSlider.Value = VolumeSlider.Minimum + ratio * span;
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
}
