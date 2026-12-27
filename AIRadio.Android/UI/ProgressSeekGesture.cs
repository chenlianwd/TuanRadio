using AIRadio.Desktop.Models;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AIRadio.Android.UI;

/// <summary>一次预览只属于按下时的曲目和指针。只有同一指针正常抬起才能提交。</summary>
internal sealed class ProgressSeekGesture
{
    private readonly Slider _slider;
    private readonly Func<Track?> _seekableTrack;
    private readonly Action<double> _preview;
    private readonly Action<bool> _finish;
    private IPointer? _pointer;
    private Track? _track;

    public ProgressSeekGesture(Slider slider, Func<Track?> seekableTrack, Action<double> preview, Action<bool> finish)
    {
        _slider = slider;
        _seekableTrack = seekableTrack;
        _preview = preview;
        _finish = finish;
        // 在 Slider 内部的 Track / Thumb 之前接管输入。失去捕获只在目标上直接派发。
        slider.AddHandler(InputElement.PointerPressedEvent, Pressed, RoutingStrategies.Tunnel);
        slider.AddHandler(InputElement.PointerMovedEvent, Moved, RoutingStrategies.Tunnel);
        slider.AddHandler(InputElement.PointerReleasedEvent, Released, RoutingStrategies.Tunnel);
        slider.AddHandler(InputElement.PointerCaptureLostEvent, Lost, RoutingStrategies.Direct, handledEventsToo: true);
    }

    public bool IsActive => _pointer is not null;

    public void CancelIfTrackChanged()
    {
        if (IsActive && !ReferenceEquals(_track, _seekableTrack()))
            Cancel();
    }

    public void Cancel() => Finish(false);

    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (IsActive || !_slider.IsEnabled || !e.GetCurrentPoint(_slider).Properties.IsLeftButtonPressed ||
            _seekableTrack() is not { } track)
            return;
        _pointer = e.Pointer;
        _track = track;
        e.Pointer.Capture(_slider);
        _preview(e.GetPosition(_slider).X);
    }

    private void Moved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer))
            return;
        e.Handled = true;
        _preview(e.GetPosition(_slider).X);
    }

    private void Released(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer))
            return;
        e.Handled = true;
        _preview(e.GetPosition(_slider).X);
        Finish(ReferenceEquals(_track, _seekableTrack()));
    }

    private void Lost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(e.Pointer, _pointer))
            Cancel();
    }

    private void Finish(bool commit)
    {
        if (_pointer is not { } pointer)
            return;
        _pointer = null;
        _track = null;
        if (pointer.Captured == _slider)
            pointer.Capture(null);
        _finish(commit);
    }
}
