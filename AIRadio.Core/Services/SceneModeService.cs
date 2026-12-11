using System;
using System.ComponentModel;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

public sealed class SceneModeService : ISceneModeService
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private readonly ISleepTimerService _sleepTimer;
    private readonly IScheduler _uiScheduler;
    private readonly CompositeDisposable _disposables = new();
    private readonly Subject<RadioSceneMode> _modeChangedSubject = new();

    private RadioSceneMode? _manualMode;
    private RadioSceneMode _currentMode = RadioSceneMode.Default;
    private bool _wasSleepTimerActive;
    private bool _isDisposed;

    public SceneModeService(
        ISleepTimerService sleepTimer,
        IScheduler? uiScheduler = null)
    {
        _sleepTimer = sleepTimer ?? throw new ArgumentNullException(nameof(sleepTimer));
        _uiScheduler = uiScheduler ?? UiDispatchers.Default.Scheduler;
        _wasSleepTimerActive = _sleepTimer.IsActive;

        // 订阅睡眠定时器属性变化（IsActive 驱动伴眠模式；新开启睡眠定时时自动接管专注模式）
        _disposables.Add(Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                h => _sleepTimer.PropertyChanged += h,
                h => _sleepTimer.PropertyChanged -= h)
            .Where(e => string.IsNullOrEmpty(e.EventArgs.PropertyName) || e.EventArgs.PropertyName == nameof(ISleepTimerService.IsActive))
            .ObserveOn(_uiScheduler)
            .Subscribe(_ =>
            {
                var isActiveNow = _sleepTimer.IsActive;
                if (!_wasSleepTimerActive && isActiveNow && _manualMode == RadioSceneMode.Focus)
                {
                    _manualMode = null;
                }
                _wasSleepTimerActive = isActiveNow;
                EvaluateMode();
            }));

        EvaluateMode();
    }

    public RadioSceneMode CurrentMode
    {
        get => _currentMode;
        private set
        {
            if (_currentMode != value)
            {
                _currentMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSleepMode));
                OnPropertyChanged(nameof(IsFocusMode));
                _modeChangedSubject.OnNext(value);
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public bool IsSleepMode => CurrentMode == RadioSceneMode.Sleep;

    public bool IsFocusMode => CurrentMode == RadioSceneMode.Focus;

    public IObservable<RadioSceneMode> ModeChanged => _modeChangedSubject.AsObservable();

    public void SetManualMode(RadioSceneMode? mode)
    {
        if (_isDisposed) return;
        _manualMode = mode;
        EvaluateMode();
    }

    private void EvaluateMode()
    {
        if (_isDisposed) return;

        RadioSceneMode calculated;
        if (_manualMode.HasValue)
        {
            calculated = _manualMode.Value;
        }
        else if (_sleepTimer.IsActive)
        {
            calculated = RadioSceneMode.Sleep;
        }
        else
        {
            calculated = RadioSceneMode.Default;
        }

        CurrentMode = calculated;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _disposables.Dispose();
        _modeChangedSubject.OnCompleted();
        _modeChangedSubject.Dispose();
    }
}
