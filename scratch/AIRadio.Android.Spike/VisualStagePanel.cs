using System.Diagnostics;
using System.Globalization;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;

namespace TuanRadio.AndroidSpike;

internal enum VisualPerformanceTier
{
    Standard60 = 0,
    Balanced30 = 1,
    LowPower20 = 2,
    StaticOff = 3,
}

/// <summary>
/// S5 visual performance prototype: retro clock stage + starfield + desktop SpectrumRenderer
/// driven by simulated 32-band spectrum, with tier degradation switches and live FPS/power telemetry.
/// </summary>
internal sealed class VisualStagePanel : UserControl
{
    private static readonly string[] SpectrumStyles =
        ["bars", "mirror", "wave", "particles", "vfd", "vu", "crt", "aurora", "off"];

    private readonly StarfieldCanvas _starfield = new();
    private readonly SpectrumRenderer _spectrum = new()
    {
        StyleName = "bars",
        Height = 62,
        PrimaryBrush = new SolidColorBrush(Color.Parse("#4EA8FF")),
        SecondaryBrush = new SolidColorBrush(Color.Parse("#7C6CFF")),
        PeakBrush = new SolidColorBrush(Color.Parse("#FFB84D")),
    };
    private readonly FrameProbeOverlay _frameProbe = new();
    private readonly TextBlock _clockTime = new()
    {
        FontSize = 40,
        FontWeight = FontWeight.SemiBold,
        FontFamily = FontFamily.Parse("monospace"),
        Foreground = new SolidColorBrush(Color.Parse("#F3F6FF")),
        HorizontalAlignment = HorizontalAlignment.Center,
    };
    private readonly TextBlock _clockDate = new()
    {
        FontSize = 12,
        Foreground = new SolidColorBrush(Color.Parse("#8EA2C8")),
        HorizontalAlignment = HorizontalAlignment.Center,
    };
    private readonly TextBlock _stageBadge = new()
    {
        FontSize = 11,
        Foreground = new SolidColorBrush(Color.Parse("#6BE6A8")),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 8, 12, 0),
    };
    private readonly TextBlock _metricsText = new()
    {
        FontSize = 12,
        FontFamily = FontFamily.Parse("monospace"),
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly Button _tierButton;
    private readonly Button _styleButton;
    private readonly Button _starToggleButton;
    private readonly VisualPerformanceMeter _meter = new();
    private readonly DispatcherTimer _renderTimer = new();
    private readonly DispatcherTimer _clockAndMetricsTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly float[] _bands = new float[32];

    private VisualPerformanceTier _tier = VisualPerformanceTier.Balanced30;
    private int _styleIndex;
    private bool _starfieldEnabled = true;
    private bool _isForeground = true;
    private bool _isAttached;
    private long _lastTickTimestamp;
    private double _simTime;
    private int _metricsTickCounter;

    public VisualStagePanel()
    {
        _frameProbe.Rendered = _meter.RecordRenderedFrame;

        var dotsField = BuildClockDotsText();
        var clockDots = new TextBlock
        {
            Text = dotsField,
            FontSize = 10,
            FontFamily = FontFamily.Parse("monospace"),
            Foreground = new SolidColorBrush(Color.FromArgb(26, 200, 220, 255)),
            IsHitTestVisible = false,
            ClipToBounds = true,
            Margin = new Thickness(8),
        };

        var clockStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Margin = new Thickness(0, 0, 0, 44),
            Children = { _clockTime, _clockDate },
        };

        var spectrumContainer = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 0, 12, 10),
            Child = _spectrum,
        };

        var stageGrid = new Grid
        {
            Height = 204,
            ClipToBounds = true,
            Children =
            {
                clockDots,
                _starfield,
                _stageBadge,
                clockStack,
                spectrumContainer,
                _frameProbe,
            },
        };

        var stageCard = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0B1020")),
            BorderBrush = new SolidColorBrush(Color.Parse("#223152")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Child = stageGrid,
        };

        _tierButton = new Button();
        _tierButton.Click += (_, _) => CycleTier();

        _styleButton = new Button();
        _styleButton.Click += (_, _) => CycleSpectrumStyle();

        _starToggleButton = new Button();
        _starToggleButton.Click += (_, _) => ToggleStarfield();

        var resetButton = new Button { Content = "重置采样" };
        resetButton.Click += (_, _) =>
        {
            _meter.Reset();
            RefreshMetrics(logToLogcat: true);
        };

        var logButton = new Button { Content = "记录日志" };
        logButton.Click += (_, _) => RefreshMetrics(logToLogcat: true);

        _renderTimer.Tick += (_, _) => StepVisualFrame();
        _clockAndMetricsTimer.Tick += (_, _) =>
        {
            UpdateClockText();
            _metricsTickCounter++;
            // Log every 5 seconds while active so long-run tests capture steady-state telemetry automatically.
            RefreshMetrics(logToLogcat: _metricsTickCounter % 10 == 0);
        };

        AttachedToVisualTree += (_, _) =>
        {
            _isAttached = true;
            SyncTimers();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _isAttached = false;
            SyncTimers();
        };

        Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                stageCard,
                new WrapPanel
                {
                    Children = { _tierButton, _styleButton, _starToggleButton, resetButton, logButton },
                },
                _metricsText,
            },
        };

        UpdateClockText();
        ApplyTierAndControls(resetMeter: true);
    }

    internal void SetForegroundActive(bool active)
    {
        if (_isForeground == active)
            return;

        _isForeground = active;
        if (active)
        {
            _lastTickTimestamp = 0;
            _meter.NotifyResume();
            UpdateClockText();
        }

        SyncTimers();
    }

    private void CycleTier()
    {
        FlushCurrentMetricsToLogcat();
        _tier = (VisualPerformanceTier)(((int)_tier + 1) % 4);
        ApplyTierAndControls(resetMeter: true);
    }

    private void CycleSpectrumStyle()
    {
        FlushCurrentMetricsToLogcat();
        _styleIndex = (_styleIndex + 1) % SpectrumStyles.Length;
        _spectrum.StyleName = SpectrumStyles[_styleIndex];
        ApplyTierAndControls(resetMeter: true);
    }

    private void ToggleStarfield()
    {
        FlushCurrentMetricsToLogcat();
        _starfieldEnabled = !_starfieldEnabled;
        ApplyTierAndControls(resetMeter: true);
    }

    private void FlushCurrentMetricsToLogcat()
    {
        var snap = _meter.GetSnapshot();
        if (snap.TotalFrames > 0 || _tier == VisualPerformanceTier.StaticOff)
            _meter.LogSnapshot(GetTierShortTag(_tier), _spectrum.StyleName, _starfield.ActiveStarCount > 0, snap);
    }

    private void ApplyTierAndControls(bool resetMeter)
    {
        var isStatic = _tier == VisualPerformanceTier.StaticOff;
        var starCount = _tier switch
        {
            VisualPerformanceTier.Standard60 => StarfieldCanvas.StandardStarCount,
            VisualPerformanceTier.Balanced30 => StarfieldCanvas.StandardStarCount,
            VisualPerformanceTier.LowPower20 => StarfieldCanvas.LowPowerStarCount,
            _ => 0,
        };
        var effectiveStars = !isStatic && _starfieldEnabled ? starCount : 0;
        _starfield.ActiveStarCount = effectiveStars;
        _starfield.IsVisible = effectiveStars > 0;

        var activeStyle = isStatic ? "off" : SpectrumStyles[_styleIndex];
        _spectrum.StyleName = activeStyle;
        _spectrum.IsVisible = !string.Equals(activeStyle, "off", StringComparison.Ordinal);

        _renderTimer.Interval = _tier switch
        {
            VisualPerformanceTier.Standard60 => TimeSpan.FromMilliseconds(16),
            VisualPerformanceTier.Balanced30 => TimeSpan.FromMilliseconds(33),
            VisualPerformanceTier.LowPower20 => TimeSpan.FromMilliseconds(50),
            _ => TimeSpan.FromMilliseconds(1000),
        };

        _tierButton.Content = $"性能档：{GetTierLabel(_tier)}";
        _styleButton.Content = $"频谱：{SpectrumStyles[_styleIndex]}";
        _starToggleButton.Content = _starfieldEnabled ? "星空：开" : "星空：关";
        _stageBadge.Text = $"S5 · {GetTierShortTag(_tier)} · {effectiveStars}★ · {activeStyle}";

        if (resetMeter)
            _meter.Reset();

        SyncTimers();
        RefreshMetrics(logToLogcat: true);
    }

    private void SyncTimers()
    {
        var running = _isAttached && _isForeground;
        var animate = running &&
            _tier != VisualPerformanceTier.StaticOff &&
            (_starfield.ActiveStarCount > 0 || !string.Equals(_spectrum.StyleName, "off", StringComparison.Ordinal));

        if (animate)
        {
            if (!_renderTimer.IsEnabled)
            {
                _lastTickTimestamp = 0;
                _renderTimer.Start();
            }
        }
        else if (_renderTimer.IsEnabled)
        {
            _renderTimer.Stop();
        }

        if (running)
        {
            if (!_clockAndMetricsTimer.IsEnabled)
                _clockAndMetricsTimer.Start();
        }
        else if (_clockAndMetricsTimer.IsEnabled)
        {
            _clockAndMetricsTimer.Stop();
        }
    }

    private void StepVisualFrame()
    {
        var now = Stopwatch.GetTimestamp();
        var dtSeconds = _lastTickTimestamp == 0
            ? _renderTimer.Interval.TotalSeconds
            : Math.Clamp((now - _lastTickTimestamp) / (double)Stopwatch.Frequency, 0.004, 0.12);
        _lastTickTimestamp = now;
        _simTime += dtSeconds;

        FillSimulatedSpectrum(_simTime, _bands);

        if (_starfield.ActiveStarCount > 0)
            _starfield.StepAndInvalidate(dtSeconds, _bands);

        if (!string.Equals(_spectrum.StyleName, "off", StringComparison.Ordinal))
            _spectrum.SetBands(_bands);

        _frameProbe.InvalidateVisual();
    }

    private void UpdateClockText()
    {
        var now = DateTime.Now;
        _clockTime.Text = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        _clockDate.Text = now.ToString("yyyy-MM-dd · ddd", CultureInfo.CurrentCulture);
    }

    private void RefreshMetrics(bool logToLogcat)
    {
        var snap = _meter.GetSnapshot();
        var bat = snap.BatteryPercent is int pct ? $"{pct}%" : "--";
        var cur = snap.CurrentMilliamps is double ma ? $"{ma:0.0}mA" : "--";
        var hasAnimation = _tier != VisualPerformanceTier.StaticOff &&
            (_starfield.ActiveStarCount > 0 || !string.Equals(_spectrum.StyleName, "off", StringComparison.Ordinal));
        if (!hasAnimation)
        {
            _metricsText.Text = $"静态基线（无动画） · 时长 {snap.Elapsed:mm\\:ss} · 电量 {bat} · 电流 {cur}";
        }
        else
        {
            _metricsText.Text =
                $"FPS {snap.RecentFps:0.0} | 均 {snap.AverageFrameMs:0.1}ms | P95 {snap.P95FrameMs:0.1}ms | <30帧 {snap.Sub30Ratio * 100:0.0}%\n" +
                $"采样 {snap.TotalFrames} 帧 ({snap.Elapsed:mm\\:ss}) · 电量 {bat} · 电流 {cur}";
        }

        if (logToLogcat)
            _meter.LogSnapshot(GetTierShortTag(_tier), _spectrum.StyleName, _starfield.ActiveStarCount > 0, snap);
    }

    /// <summary>
    /// Matches desktop SpectrumAnalyzer.CreateFallbackSpectrum(double) with zero per-frame allocation.
    /// </summary>
    private static void FillSimulatedSpectrum(double time, float[] target)
    {
        var beat = 0.5 + 0.5 * Math.Sin(time * 3.2);
        var bassPulse = Math.Pow(Math.Max(0, Math.Sin(time * 5.8)), 2);
        var midPulse = 0.5 + 0.5 * Math.Sin(time * 2.1 + Math.Sin(time * 0.7));
        var treblePulse = 0.2 + 0.2 * (0.5 + 0.5 * Math.Sin(time * 8.7));

        for (var i = 0; i < target.Length; i++)
        {
            var band = i / (double)(target.Length - 1);
            var envelope = band < 0.25
                ? 0.55 * bassPulse
                : band < 0.7
                    ? 0.38 * midPulse
                    : 0.24 * treblePulse;
            var wave = 0.24 * Math.Sin(time * (7 + band * 12) + i * 0.55);
            target[i] = (float)Math.Clamp(0.12 + envelope + beat * 0.18 + wave, 0.04, 1.0);
        }
    }

    private static string BuildClockDotsText()
    {
        var line = string.Join("  ", Enumerable.Repeat(".", 36));
        return string.Join(Environment.NewLine, Enumerable.Repeat(line, 12));
    }

    private static string GetTierLabel(VisualPerformanceTier tier) => tier switch
    {
        VisualPerformanceTier.Standard60 => "标准 60FPS",
        VisualPerformanceTier.Balanced30 => "均衡 30FPS",
        VisualPerformanceTier.LowPower20 => "省电 20FPS",
        _ => "静态关闭",
    };

    private static string GetTierShortTag(VisualPerformanceTier tier) => tier switch
    {
        VisualPerformanceTier.Standard60 => "60fps",
        VisualPerformanceTier.Balanced30 => "30fps",
        VisualPerformanceTier.LowPower20 => "20fps",
        _ => "static",
    };

    private sealed class FrameProbeOverlay : Control
    {
        public Action? Rendered { get; set; }

        public FrameProbeOverlay()
        {
            IsHitTestVisible = false;
            Width = 1;
            Height = 1;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            Rendered?.Invoke();
        }
    }
}
