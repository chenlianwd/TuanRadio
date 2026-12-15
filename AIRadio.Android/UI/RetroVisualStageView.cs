using System.Diagnostics;
using System.Globalization;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 复古电台双模舞台：时钟/点阵/星空/9种频谱 + 同步歌词视图切换，舞台上左右滑动切歌、下拉展开整页歌词。
/// 频谱优先用播放器解码出的 PCM 算出来的真实数据，拿不到时用模拟波形。
/// 支持前后台自动启停渲染器与性能档位降级（高刷 VSync / 60 / 30 FPS / 静态）。
/// </summary>
public sealed class RetroVisualStageView : UserControl
{
    public static readonly string[] SpectrumStyles =
        ["bars", "mirror", "wave", "particles", "vfd", "vu", "crt", "aurora", "off"];

    private readonly Border _stageCard;
    private readonly StarfieldCanvas _starfield = new();
    private readonly SpectrumRenderer _spectrum = new()
    {
        StyleName = "bars",
        Height = 56,
    };
    private readonly TextBlock _statePill;
    private readonly TextBlock _qualityBadge;
    private readonly Button _modeToggleButton;
    private readonly Button _spectrumCycleButton;

    // 时钟模式层
    private readonly StackPanel _clockPanel;
    private readonly TextBlock _clockTime;
    private readonly TextBlock _clockDate;
    private readonly TextBlock _liveTicker;

    // 歌词模式层
    private readonly StackPanel _lyricsPanel;
    private readonly TextBlock _lyricPrev;
    private readonly TextBlock _lyricCurrent;
    private readonly TextBlock _lyricNext;

    private readonly DispatcherTimer _renderTimer = new();
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly float[] _bands = new float[32];

    private LyricResult? _lyrics;
    private TimeSpan _position;
    private bool _isPlaying;
    private bool _lyricsMode;
    private bool _starfieldEnabled = true;
    private int _visualTier; // 0 = 跟随屏幕高刷 VSync（最高 120Hz+）
    private string _spectrumStyle = "bars";
    private bool _isForeground = true;
    private bool _isAttached;
    private int _vsyncGeneration;
    private bool _vsyncActive;
    private long _lastTickTimestamp;
    private double _simTime;
    private PcmSpectrumSource? _spectrumSource;

    public event Action<string>? SpectrumStyleCycled;

    /// <summary>在舞台上左右滑了一下：手指向左是 -1，向右是 1。</summary>
    public event Action<int>? Swiped;

    /// <summary>在舞台上向下拉了一下：把整页歌词展开。</summary>
    public event Action? PulledDown;

    /// <summary>这一次下拉算不算数（有歌词、页面在最上面）。定方向的那一刻问一次，不算就让页面照常滚动。</summary>
    public Func<bool>? CanPullDown { get; set; }

    public RetroVisualStageView()
    {
        var clockDots = new TextBlock
        {
            Text = BuildDotsText(),
            FontSize = 10,
            FontFamily = FontFamily.Parse("monospace"),
            Foreground = new SolidColorBrush(Color.FromArgb(24, 210, 225, 255)),
            IsHitTestVisible = false,
            ClipToBounds = true,
            Margin = new Thickness(8),
        };

        _statePill = new TextBlock
        {
            Text = "ON AIR · IDLE",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#4ADE80")),
            VerticalAlignment = VerticalAlignment.Center
        };

        _qualityBadge = new TextBlock
        {
            Text = string.Empty,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.Parse("#93C5FD")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        _modeToggleButton = MakeMiniChip(AppLanguage.T("歌词", "Lyrics"), ToggleLyricsMode);
        _spectrumCycleButton = MakeMiniChip(AppLanguage.T("频谱: bars", "Spectrum: bars"), CycleSpectrumStyle);

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(12, 10, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        var leftMeta = new StackPanel { Orientation = Orientation.Horizontal, Children = { _statePill, _qualityBadge } };
        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _spectrumCycleButton, _modeToggleButton }
        };
        Grid.SetColumn(leftMeta, 0);
        Grid.SetColumn(rightActions, 1);
        topBar.Children.Add(leftMeta);
        topBar.Children.Add(rightActions);

        _clockTime = new TextBlock
        {
            FontSize = 42,
            FontWeight = FontWeight.SemiBold,
            FontFamily = FontFamily.Parse("monospace"),
            Foreground = new SolidColorBrush(Color.Parse("#F8FAFC")),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _clockDate = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _liveTicker = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#FDE68A")),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 320,
            Margin = new Thickness(0, 4, 0, 0),
        };
        _clockPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Margin = new Thickness(12, 16, 12, 52),
            Children = { _clockTime, _clockDate, _liveTicker }
        };

        _lyricPrev = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#7C8DA8")),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 1
        };
        _lyricCurrent = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#F8FAFC")),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2
        };
        _lyricNext = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#7C8DA8")),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 1
        };
        _lyricsPanel = new StackPanel
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 6,
            Margin = new Thickness(16, 22, 16, 56),
            Children = { _lyricPrev, _lyricCurrent, _lyricNext }
        };

        var spectrumWrap = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 0, 12, 8),
            IsHitTestVisible = false,
            Child = _spectrum
        };

        var grid = new Grid
        {
            Height = 212,
            ClipToBounds = true,
            Children =
            {
                clockDots,
                _starfield,
                _clockPanel,
                _lyricsPanel,
                spectrumWrap,
                topBar
            }
        };

        _stageCard = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0B1020")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2B3548")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            ClipToBounds = true,
            Child = grid
        };

        _renderTimer.Tick += (_, _) => StepFrame();
        _clockTimer.Tick += (_, _) => UpdateClockText();

        AttachedToVisualTree += (_, _) => { _isAttached = true; SyncTimers(); };
        DetachedFromVisualTree += (_, _) => { _isAttached = false; SyncTimers(); };

        // 左右滑切歌；向下拉展开整页歌词，能不能拉由电台页当场回答（没有歌词时让页面照常滚动）
        GestureRecognizers.Add(new StageSwipeGestureRecognizer(
            direction => Swiped?.Invoke(direction),
            direction =>
            {
                if (direction > 0)
                    PulledDown?.Invoke();
            },
            () => CanPullDown?.Invoke() ?? false));

        Content = _stageCard;
        UpdateClockText();
        ApplyVisualConfig("bars", true, 1);
    }

    private static readonly SolidColorBrush ErrorStateBrush = new(Color.Parse("#F87171"));
    private static readonly SolidColorBrush IdleStateBrush = new(Color.Parse("#94A3B8"));
    private IBrush _liveStateBrush = new SolidColorBrush(Color.Parse("#4ADE80"));
    private RadioState _lastRadioState = RadioState.Idle;

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _stageCard.Background = palette.BrushStage;
        _stageCard.BorderBrush = palette.BrushBorder;
        _starfield.SetBaseColor(palette.StarTint);
        _starfield.SnowfallMode = palette.Key == "winter";
        _spectrum.PrimaryBrush = palette.BrushAccent;
        _spectrum.SecondaryBrush = palette.BrushAccentSecondary;
        _spectrum.PeakBrush = palette.BrushPeak;
        _liveStateBrush = palette.BrushLive;
        ApplyStatePillBrush(_lastRadioState);
        _lyricCurrent.Foreground = new SolidColorBrush(Color.Parse("#F8FAFC"));
    }

    private void ApplyStatePillBrush(RadioState radioState)
    {
        _statePill.Foreground = radioState switch
        {
            RadioState.Error => ErrorStateBrush,
            RadioState.Idle => IdleStateBrush,
            _ => _liveStateBrush
        };
    }

    // 模式按钮的文字只在切换时赋值；其余文案与时钟日期都随 RadioTabView.Refresh 重取
    internal void ApplyLanguage()
    {
        _modeToggleButton.Content = _lyricsMode ? AppLanguage.T("时钟", "Clock") : AppLanguage.T("歌词", "Lyrics");
        UpdateClockText();
    }

    public void ApplyVisualConfig(string spectrumStyle, bool starfieldEnabled, int visualTier)
    {
        _spectrumStyle = SpectrumStyles.Contains(spectrumStyle, StringComparer.OrdinalIgnoreCase)
            ? spectrumStyle.ToLowerInvariant()
            : "bars";
        _starfieldEnabled = starfieldEnabled;
        _visualTier = Math.Clamp(visualTier, 0, 3);

        var isStatic = _visualTier == 3;
        var starCount = _visualTier switch
        {
            0 => StarfieldCanvas.StandardStarCount,
            1 => StarfieldCanvas.StandardStarCount,
            2 => StarfieldCanvas.LowPowerStarCount,
            _ => 0
        };
        var effectiveStars = !isStatic && _starfieldEnabled ? starCount : 0;
        _starfield.ActiveStarCount = effectiveStars;
        _starfield.IsVisible = effectiveStars > 0;

        var activeStyle = isStatic ? "off" : _spectrumStyle;
        _spectrum.StyleName = activeStyle;
        _spectrum.IsVisible = !string.Equals(activeStyle, "off", StringComparison.Ordinal);
        _spectrumCycleButton.Content = AppLanguage.T($"频谱: {activeStyle}", $"Spectrum: {activeStyle}");

        _renderTimer.Interval = _visualTier switch
        {
            0 => TimeSpan.FromMilliseconds(8),
            1 => TimeSpan.FromMilliseconds(16),
            2 => TimeSpan.FromMilliseconds(33),
            _ => TimeSpan.FromMilliseconds(1000),
        };

        SyncTimers();
    }

    public void UpdatePlaybackState(RadioState radioState, RadioSceneMode sceneMode, bool isPlaying, string? qualityText, string? liveMeta)
    {
        _isPlaying = isPlaying;
        _lastRadioState = radioState;
        ApplyStatePillBrush(radioState);
        var sceneLabel = sceneMode switch
        {
            RadioSceneMode.Focus => AppLanguage.T("专注", "Focus"),
            RadioSceneMode.Sleep => AppLanguage.T("伴眠", "Sleep"),
            _ => AppLanguage.T("日常", "Daily")
        };
        _statePill.Text = $"{radioState.ToString().ToUpperInvariant()} · {sceneLabel}";
        _qualityBadge.Text = string.IsNullOrWhiteSpace(qualityText) ? string.Empty : qualityText;
        _liveTicker.Text = string.IsNullOrWhiteSpace(liveMeta) ? string.Empty : $"♪ {liveMeta}";
        SyncTimers();
    }

    public void UpdateLyrics(LyricResult? lyrics, TimeSpan position)
    {
        _lyrics = lyrics;
        _position = position;
        RenderLyricLines();
    }

    public void UpdatePosition(TimeSpan position)
    {
        _position = position;
        if (_lyricsMode)
            RenderLyricLines();
    }

    public void SetForegroundActive(bool active)
    {
        if (_isForeground == active)
            return;
        _isForeground = active;
        if (active)
        {
            _lastTickTimestamp = 0;
            UpdateClockText();
        }
        SyncTimers();
    }

    /// <summary>接上真实频谱的来源（播放器解码出的 PCM 算出来的），每帧来取。</summary>
    public void SetSpectrumSource(PcmSpectrumSource? source) => _spectrumSource = source;

    private void ToggleLyricsMode()
    {
        _lyricsMode = !_lyricsMode;
        _clockPanel.IsVisible = !_lyricsMode;
        _lyricsPanel.IsVisible = _lyricsMode;
        _modeToggleButton.Content = _lyricsMode ? AppLanguage.T("时钟", "Clock") : AppLanguage.T("歌词", "Lyrics");
        if (_lyricsMode)
            RenderLyricLines();
    }

    private void CycleSpectrumStyle()
    {
        var idx = Array.FindIndex(SpectrumStyles, s => string.Equals(s, _spectrumStyle, StringComparison.OrdinalIgnoreCase));
        var next = SpectrumStyles[(idx + 1 + SpectrumStyles.Length) % SpectrumStyles.Length];
        ApplyVisualConfig(next, _starfieldEnabled, _visualTier);
        SpectrumStyleCycled?.Invoke(next);
    }

    private void RenderLyricLines()
    {
        if (_lyrics == null)
        {
            _lyricPrev.Text = string.Empty;
            _lyricCurrent.Text = AppLanguage.T("暂无同步歌词", "No synced lyrics yet");
            _lyricNext.Text = AppLanguage.T("播放歌曲时自动匹配同步歌词", "Synced lyrics load automatically when available");
            return;
        }

        if (_lyrics.IsInstrumental || _lyrics.Lines.Count == 0)
        {
            _lyricPrev.Text = string.Empty;
            _lyricCurrent.Text = AppLanguage.T("纯音乐，请静静欣赏", "Instrumental, just enjoy the music");
            _lyricNext.Text = string.Empty;
            return;
        }

        var lines = _lyrics.Lines;
        var active = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Time <= _position)
                active = i;
            else
                break;
        }

        _lyricPrev.Text = active > 0 ? lines[active - 1].Text : string.Empty;
        _lyricCurrent.Text = lines[active].Text;
        _lyricNext.Text = active + 1 < lines.Count ? lines[active + 1].Text : string.Empty;
    }

    private bool ShouldAnimate()
        => _isAttached && _isForeground &&
           _visualTier != 3 &&
           (_starfield.ActiveStarCount > 0 || !string.Equals(_spectrum.StyleName, "off", StringComparison.Ordinal));

    private void SyncTimers()
    {
        var running = _isAttached && _isForeground;
        var animate = ShouldAnimate();

        if (animate && _visualTier == 0)
        {
            // 高刷档位优先使用 TopLevel VSync（原生支持 90Hz/120Hz/144Hz），未挂入视觉树时回退定时器
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is not null)
            {
                if (_renderTimer.IsEnabled)
                    _renderTimer.Stop();
                if (!_vsyncActive)
                {
                    _lastTickTimestamp = 0;
                    _vsyncActive = true;
                    var gen = ++_vsyncGeneration;
                    topLevel.RequestAnimationFrame(_ => OnVsyncFrame(gen));
                }
            }
            else
            {
                StopVsync();
                if (!_renderTimer.IsEnabled)
                {
                    _lastTickTimestamp = 0;
                    _renderTimer.Start();
                }
            }
        }
        else if (animate)
        {
            StopVsync();
            if (!_renderTimer.IsEnabled)
            {
                _lastTickTimestamp = 0;
                _renderTimer.Start();
            }
        }
        else
        {
            StopVsync();
            if (_renderTimer.IsEnabled)
                _renderTimer.Stop();
        }

        if (running)
        {
            if (!_clockTimer.IsEnabled)
                _clockTimer.Start();
        }
        else if (_clockTimer.IsEnabled)
        {
            _clockTimer.Stop();
        }
    }

    private void StopVsync()
    {
        if (!_vsyncActive)
            return;
        _vsyncActive = false;
        _vsyncGeneration++;
    }

    private void OnVsyncFrame(int generation)
    {
        if (generation != _vsyncGeneration || !_vsyncActive)
            return;
        if (!ShouldAnimate() || _visualTier != 0)
        {
            StopVsync();
            return;
        }

        StepFrame();

        if (generation == _vsyncGeneration && _vsyncActive && ShouldAnimate() && _visualTier == 0 &&
            TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(_ => OnVsyncFrame(generation));
        }
        else
        {
            StopVsync();
        }
    }

    private void StepFrame()
    {
        var now = Stopwatch.GetTimestamp();
        var dt = _lastTickTimestamp == 0
            ? (_visualTier == 0 ? 1.0 / 120.0 : _renderTimer.Interval.TotalSeconds)
            : Math.Clamp((now - _lastTickTimestamp) / (double)Stopwatch.Frequency, 0.002, 0.12);
        _lastTickTimestamp = now;
        _simTime += dt;

        if (_isPlaying)
        {
            // 有最近算出来的真实频谱就用它；没有（缓冲、不认识的编码、总开关关着）照旧用模拟波形
            if (_spectrumSource is null || !_spectrumSource.TryCopyBands(_bands))
                FillSimulatedSpectrum(_simTime, _bands);
        }
        else
        {
            // 帧率无关阻尼，保证 120Hz 与 30Hz 下的频谱回落手感一致
            var decay = MathF.Exp((float)(-4.5 * dt));
            for (var i = 0; i < _bands.Length; i++)
                _bands[i] = Math.Max(0.02f, _bands[i] * decay);
        }

        if (_starfield.ActiveStarCount > 0)
            _starfield.StepAndInvalidate(dt, _bands);

        if (!string.Equals(_spectrum.StyleName, "off", StringComparison.Ordinal))
            _spectrum.SetBands(_bands);
    }

    private void UpdateClockText()
    {
        var now = DateTime.Now;
        _clockTime.Text = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        // 星期几跟随界面语言；系统文化与界面语言同语种时沿用系统文化（保留地区写法）
        var culture = CultureInfo.CurrentCulture;
        if (!string.Equals(culture.TwoLetterISOLanguageName, AppLanguage.Current, StringComparison.OrdinalIgnoreCase))
            culture = CultureInfo.GetCultureInfo(AppLanguage.Current == "en" ? "en-US" : "zh-CN");
        _clockDate.Text = now.ToString("yyyy-MM-dd · ddd", culture);
    }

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
            target[i] = (float)Math.Clamp(0.10 + envelope + beat * 0.18 + wave, 0.04, 1.0);
        }
    }

    private static string BuildDotsText()
    {
        var line = string.Join("  ", Enumerable.Repeat(".", 34));
        return string.Join(Environment.NewLine, Enumerable.Repeat(line, 11));
    }

    private static Button MakeMiniChip(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(140, 30, 41, 59)),
            Foreground = new SolidColorBrush(Color.Parse("#E2E8F0")),
            BorderThickness = new Thickness(0)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
