using System.Diagnostics;
using Android.Content;
using Android.OS;

namespace TuanRadio.AndroidSpike;

internal readonly record struct VisualPerfSnapshot(
    double RecentFps,
    double AverageFrameMs,
    double P95FrameMs,
    double Sub30Ratio,
    long TotalFrames,
    TimeSpan Elapsed,
    int? BatteryPercent,
    double? CurrentMilliamps);

/// <summary>
/// Tracks actual UI Render() cadence (not timer ticks) with a fixed ring buffer
/// so sampling adds zero per-frame heap allocations on low-end devices.
/// </summary>
internal sealed class VisualPerformanceMeter
{
    public const string LogTag = "TuanRadioS5";
    private const int WindowCapacity = 120;
    private const double Sub30ThresholdMs = 33.4;

    private readonly double[] _frameIntervalsMs = new double[WindowCapacity];
    private readonly double[] _sortScratch = new double[WindowCapacity];
    private readonly BatteryManager? _batteryManager;
    private int _head;
    private int _count;
    private long _lastFrameTicks;
    private long _sessionStartTicks;
    private long _totalFrames;
    private long _sub30Frames;
    private double _windowSumMs;

    public VisualPerformanceMeter()
    {
        _sessionStartTicks = Stopwatch.GetTimestamp();
        try
        {
            var context = Android.App.Application.Context;
            _batteryManager = context.GetSystemService(Context.BatteryService) as BatteryManager;
        }
        catch (Java.Lang.RuntimeException)
        {
            _batteryManager = null;
        }
    }

    public void Reset()
    {
        Array.Clear(_frameIntervalsMs);
        _head = 0;
        _count = 0;
        _lastFrameTicks = 0;
        _sessionStartTicks = Stopwatch.GetTimestamp();
        _totalFrames = 0;
        _sub30Frames = 0;
        _windowSumMs = 0;
    }

    /// <summary>Called when rendering resumes after backgrounding so idle gap is not counted as a giant frame drop.</summary>
    public void NotifyResume()
    {
        _lastFrameTicks = 0;
    }

    public void RecordRenderedFrame()
    {
        var now = Stopwatch.GetTimestamp();
        if (_sessionStartTicks == 0)
            _sessionStartTicks = now;

        if (_lastFrameTicks != 0)
        {
            var dtMs = (now - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;
            // Ignore multi-second stalls caused by app pause/background resume.
            if (dtMs is > 0.1 and < 2000.0)
            {
                if (_count == WindowCapacity)
                    _windowSumMs -= _frameIntervalsMs[_head];
                else
                    _count++;

                _frameIntervalsMs[_head] = dtMs;
                _windowSumMs += dtMs;
                _head = (_head + 1) % WindowCapacity;

                _totalFrames++;
                if (dtMs > Sub30ThresholdMs)
                    _sub30Frames++;
            }
        }

        _lastFrameTicks = now;
    }

    public VisualPerfSnapshot GetSnapshot()
    {
        double avgMs = 0;
        double fps = 0;
        double p95Ms = 0;
        if (_count > 0)
        {
            avgMs = _windowSumMs / _count;
            if (avgMs > 0)
                fps = 1000.0 / avgMs;

            Array.Copy(_frameIntervalsMs, _sortScratch, _count);
            Array.Sort(_sortScratch, 0, _count);
            var p95Index = Math.Clamp((int)Math.Ceiling(_count * 0.95) - 1, 0, _count - 1);
            p95Ms = _sortScratch[p95Index];
        }

        var sub30Ratio = _totalFrames > 0 ? (double)_sub30Frames / _totalFrames : 0;
        var elapsed = _sessionStartTicks != 0
            ? TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - _sessionStartTicks) / (double)Stopwatch.Frequency)
            : TimeSpan.Zero;

        var (batteryPct, currentMa) = ReadBatteryTelemetry();
        return new VisualPerfSnapshot(fps, avgMs, p95Ms, sub30Ratio, _totalFrames, elapsed, batteryPct, currentMa);
    }

    public void LogSnapshot(string tierName, string spectrumStyle, bool starfieldEnabled, VisualPerfSnapshot snapshot)
    {
        var batteryText = snapshot.BatteryPercent is int pct ? $"{pct}%" : "--";
        var currentText = snapshot.CurrentMilliamps is double ma ? $"{ma:0.0}mA" : "--";
        Android.Util.Log.Info(
            LogTag,
            $"tier={tierName} style={spectrumStyle} stars={(starfieldEnabled ? 1 : 0)} " +
            $"fps={snapshot.RecentFps:0.0} avgMs={snapshot.AverageFrameMs:0.1} p95Ms={snapshot.P95FrameMs:0.1} " +
            $"sub30={snapshot.Sub30Ratio * 100:0.0}% frames={snapshot.TotalFrames} elapsed={snapshot.Elapsed:mm\\:ss} " +
            $"bat={batteryText} current={currentText}");
    }

    private (int? Percent, double? CurrentMa) ReadBatteryTelemetry()
    {
        if (_batteryManager is null)
            return (null, null);

        int? percent = null;
        double? currentMa = null;
        try
        {
            var cap = _batteryManager.GetIntProperty((int)BatteryProperty.Capacity);
            if (cap is >= 0 and <= 100)
                percent = cap;

            // Android reports BatteryProperty.CurrentNow in microamperes (sign varies by vendor).
            var microAmps = _batteryManager.GetIntProperty((int)BatteryProperty.CurrentNow);
            if (microAmps != int.MinValue && microAmps != 0)
                currentMa = Math.Abs(microAmps) / 1000.0;
        }
        catch (Java.Lang.RuntimeException)
        {
            // Keep null telemetry on devices restricting battery properties.
        }

        return (percent, currentMa);
    }
}
