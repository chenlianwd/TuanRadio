using System;
using System.Runtime.InteropServices;
using System.Threading;
using AIRadio.Desktop.Models;
using Avalonia.Threading;
using NAudio.CoreAudioApi;
using Serilog;

namespace AIRadio.Desktop.Services;

// 独立于频谱开关。切换设备时先等待默认端点稳定，避免短暂断开误暂停。
internal sealed class OutputLossGuard : IDisposable
{
    private readonly IAudioService _audio;
    private readonly MMDeviceEnumerator _devices = new();
    private readonly SpectrumAnalyzer.OutputChangeListener _listener;
    private readonly IDisposable _states;
    private int _version;
    private volatile bool _disposed;

    private OutputLossGuard(IAudioService audio)
    {
        _audio = audio;
        _listener = new(Schedule);
        _states = audio.StateChanged.Subscribe(state =>
        {
            if (state == PlaybackState.Playing) Schedule();
            else Interlocked.Increment(ref _version);
        });
        try
        {
            Marshal.ThrowExceptionForHR(_devices.RegisterEndpointNotificationCallback(_listener));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static OutputLossGuard? Start(IAudioService audio)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return new(audio); }
        catch (Exception ex)
        {
            Log.Warning(ex, "Output monitoring unavailable");
            return null;
        }
    }

    private void Schedule()
    {
        var version = Interlocked.Increment(ref _version);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || version != Volatile.Read(ref _version)) return;
            DispatcherTimer.RunOnce(() =>
            {
                if (_disposed || version != Volatile.Read(ref _version)) return;
                try
                {
                    Check(_audio, () => _devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia),
                        () => !_disposed && version == Volatile.Read(ref _version));
                }
                catch (Exception ex) { Log.Warning(ex, "Could not verify audio output"); }
            }, TimeSpan.FromSeconds(1.5));
        });
    }

    internal static void Check(IAudioService audio, Func<bool> hasOutput, Func<bool>? stillCurrent = null)
    {
        if (!audio.IsPlaying) return;
        var track = audio.CurrentTrack;
        if (hasOutput() || stillCurrent?.Invoke() == false || !audio.IsPlaying ||
            !ReferenceEquals(track, audio.CurrentTrack)) return;
        audio.Pause();
        Log.Information("Paused playback after losing default audio output");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _states.Dispose();
        try { _devices.UnregisterEndpointNotificationCallback(_listener); }
        catch (Exception ex) { Log.Debug(ex, "Output monitoring already disconnected"); }
        _listener.Dispose();
        _devices.Dispose();
    }
}
