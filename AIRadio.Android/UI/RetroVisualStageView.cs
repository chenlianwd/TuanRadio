using System.Diagnostics;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 安卓复古歌词舞台：全舞台半透明主题色频谱背景 + 星空粒子/冬日圣诞全套雪景特效 + 居中同步歌词（无歌词时显示歌名与歌手）。
/// 轻点舞台循环切换 6 种频谱样式（含关闭）并短暂提示样式名；左右滑动切歌；下拉展开整页歌词。
/// 冬日圣诞主题复用桌面端三层飘雪与积雪坡、顶沿暖光小灯串、左下可摇晃小圣诞树与雪地可交互像素雪橇犬。
/// 频谱优先用播放器解码出的 PCM 算出来的真实数据，拿不到时用模拟波形。
/// 支持前后台自动启停渲染器并跟随系统原生 VSync 刷新节奏。
/// </summary>
public sealed class RetroVisualStageView : UserControl
{
    public static readonly string[] SpectrumStyles = AndroidSpectrumStyles.All;

    private readonly Border _stageCard;
    private readonly StarfieldCanvas _starfield = new();
    private readonly StarfieldView _winterSnowfield = new()
    {
        IsSnowMode = false,
        IsVisible = false,
        IsHitTestVisible = false,
        RightSafeZoneWidth = 0,
    };
    private readonly FairyLightsOverlay _winterFairyLights = new()
    {
        VerticalAlignment = VerticalAlignment.Top,
        Height = 22,
        IsVisible = false,
    };
    private readonly ChristmasTreeBadge _winterTreeBadge = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(14, 0, 0, 6),
        IsVisible = false,
    };
    private readonly SnowDogBadge _winterSnowDog = new();
    private readonly Canvas _snowDogLayer;
    private readonly StackPanel _topBar;
    private readonly SpectrumRenderer _spectrum = new()
    {
        StyleName = "bars",
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };
    private readonly Border _spectrumBackdrop;
    private readonly TextBlock _statePill;
    private readonly Border _qualityBadgeFrame;
    private readonly TextBlock _qualityBadge;

    // 居中歌词 / 曲目展示层
    private readonly StackPanel _lyricsPanel;
    private readonly TextBlock _lyricPrev;
    private readonly TextBlock _lyricCurrent;
    private readonly TextBlock _lyricNext;

    // 轻点切换频谱时的短暂胶囊提示
    private readonly Border _spectrumToast;
    private readonly TextBlock _spectrumToastText;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };

    private readonly DispatcherTimer _renderTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly float[] _bands = new float[32];

    private LyricResult? _lyrics;
    private TimeSpan _position;
    private string _trackTitle = string.Empty;
    private string _trackArtist = string.Empty;
    private string _liveMeta = string.Empty;
    private bool _isPlaying;
    private bool _isBuffering;
    private bool _spectrumSettled;
    private bool _isWinterTheme;
    private bool _starfieldEnabled = true;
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
        var stageDots = new TextBlock
        {
            Text = BuildDotsText(),
            FontSize = 10,
            FontFamily = FontFamily.Parse("monospace"),
            Foreground = new SolidColorBrush(Color.FromArgb(20, 210, 225, 255)),
            IsHitTestVisible = false,
            ClipToBounds = true,
            Margin = new Thickness(8),
        };

        _spectrumBackdrop = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(4, 22, 4, 2),
            Opacity = 0.68,
            IsHitTestVisible = false,
            Child = _spectrum
        };

        // 柔和护眼暗幕：保留底部与中段频谱荧光通透感，同时确保叠在上面的三行歌词清晰可读
        var readabilityScrim = new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x46, 0x06, 0x0B, 0x16), 0.0),
                    new GradientStop(Color.FromArgb(0x64, 0x06, 0x0B, 0x16), 0.45),
                    new GradientStop(Color.FromArgb(0x42, 0x06, 0x0B, 0x16), 0.72),
                    new GradientStop(Color.FromArgb(0x10, 0x06, 0x0B, 0x16), 1.0),
                }
            }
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
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#E2E8F0")),
            VerticalAlignment = VerticalAlignment.Center
        };
        _qualityBadgeFrame = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(7, 2),
            Margin = new Thickness(8, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Child = _qualityBadge
        };

        _topBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(14, 10, 14, 0),
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Children = { _statePill, _qualityBadgeFrame }
        };

        _lyricPrev = new TextBlock
        {
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xCB, 0xD5, 0xE1)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        _lyricCurrent = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#F8FAFC")),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2
        };
        _lyricNext = new TextBlock
        {
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xCB, 0xD5, 0xE1)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        _lyricsPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 7,
            Margin = new Thickness(18, 34, 18, 26),
            IsHitTestVisible = false,
            Children = { _lyricPrev, _lyricCurrent, _lyricNext }
        };

        _spectrumToastText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#F8FAFC")),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _spectrumToast = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 14, 0),
            Padding = new Thickness(10, 3),
            CornerRadius = new CornerRadius(999),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0F, 0x17, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x94, 0xA3, 0xB8)),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            IsVisible = false,
            Child = _spectrumToastText
        };

        Canvas.SetLeft(_winterSnowDog, 120);
        Canvas.SetTop(_winterSnowDog, 190);
        _snowDogLayer = new Canvas
        {
            Background = null,
            IsVisible = false,
            Children = { _winterSnowDog }
        };

        _winterTreeBadge.TreeClicked += OnWinterTreeClicked;
        _winterSnowfield.DogPoseUpdated += OnDogPoseUpdated;
        _winterSnowDog.BreedSwitched += _ => _winterSnowfield.TriggerDogHappyHop();
        _winterSnowDog.DragStarted += (x, y) => _winterSnowfield.BeginDogDrag(x, y);
        _winterSnowDog.DragMoved += (x, y) => _winterSnowfield.UpdateDogDrag(x, y);
        _winterSnowDog.DragEnded += (x, y) => _winterSnowfield.EndDogDrag(x, y);
        _winterSnowDog.DragCancelled += () => _winterSnowfield.CancelDogDrag();

        var grid = new Grid
        {
            Height = 248,
            ClipToBounds = true,
            Children =
            {
                stageDots,
                _starfield,
                _spectrumBackdrop,
                readabilityScrim,
                _winterSnowfield,
                _winterFairyLights,
                _lyricsPanel,
                _topBar,
                _winterTreeBadge,
                _snowDogLayer,
                _spectrumToast
            }
        };

        // 舞台底色在深浅两种全局模式下都是深色夜空/冷杉玻璃，锁定 Dark 变体让飘雪、灯串、圣诞树与雪橇犬始终呈暖光/雪白高对比
        var stageThemeScope = new ThemeVariantScope
        {
            RequestedThemeVariant = ThemeVariant.Dark,
            Child = grid
        };

        _stageCard = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0B1020")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2B3548")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(22),
            ClipToBounds = true,
            Child = stageThemeScope
        };

        _renderTimer.Tick += (_, _) => StepFrame();
        _toastTimer.Tick += (_, _) => HideSpectrumToast();

        AttachedToVisualTree += (_, _) =>
        {
            _isAttached = true;
            SyncWinterVisuals();
            SyncTimers();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _isAttached = false;
            HideSpectrumToast();
            SyncWinterVisuals();
            SyncTimers();
        };

        // 左右滑切歌；向下拉展开整页歌词；轻点舞台循环切换频谱样式
        GestureRecognizers.Add(new StageSwipeGestureRecognizer(
            direction => Swiped?.Invoke(direction),
            direction =>
            {
                if (direction > 0)
                    PulledDown?.Invoke();
            },
            () => CanPullDown?.Invoke() ?? false,
            onTapped: OnStageTapped));

        Content = _stageCard;
        RenderLyricLines();
        ApplyVisualConfig("bars", true);
    }

    private static readonly SolidColorBrush ErrorStateBrush = new(Color.Parse("#F87171"));
    private static readonly SolidColorBrush IdleStateBrush = new(Color.Parse("#94A3B8"));
    private static readonly SolidColorBrush BufferingStateBrush = new(Color.Parse("#FBBF24"));
    private IBrush _liveStateBrush = new SolidColorBrush(Color.Parse("#4ADE80"));
    private RadioState _lastRadioState = RadioState.Idle;

    public static string GetSpectrumStyleLabel(string style) => style.Trim().ToLowerInvariant() switch
    {
        "mirror" => AppLanguage.T("镜像脉冲", "Mirror"),
        "wave" => AppLanguage.T("霓虹波形", "Wave"),
        "particles" => AppLanguage.T("星点粒子", "Particles"),
        "vfd" => AppLanguage.T("复古荧光", "VFD"),
        "aurora" => AppLanguage.T("极光微澜", "Aurora"),
        "off" => AppLanguage.T("关闭", "Off"),
        _ => AppLanguage.T("经典柱状", "Bars"),
    };

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _isWinterTheme = AndroidSpectrumStyles.IsWinterPalette(palette.Key);
        _stageCard.Background = palette.BrushStage;
        _stageCard.BorderBrush = palette.BrushGlassBorder;
        _stageCard.BoxShadow = palette.GlassShadow;
        _starfield.SetBaseColor(palette.StarTint);
        var topMargin = _isWinterTheme ? 22 : 10;
        _topBar.Margin = new Thickness(14, topMargin, 14, 0);
        _spectrumToast.Margin = new Thickness(0, topMargin, 14, 0);
        // 舞台始终为深色底，频谱一律采用高明度暗色系荧光色，浅色全局模式下也能清晰律动
        _spectrum.PrimaryBrush = palette.BrushStageAccent;
        _spectrum.SecondaryBrush = palette.BrushStageAccentSecondary;
        _spectrum.PeakBrush = palette.BrushStagePeak;
        _spectrumToast.BorderBrush = palette.BrushAccentBorder;
        _liveStateBrush = palette.BrushLive;
        ApplyStatePillBrush(_lastRadioState);
        _lyricCurrent.Foreground = new SolidColorBrush(Color.Parse("#F8FAFC"));
        SyncWinterVisuals();
        SyncTimers();
    }

    private void ApplyStatePillBrush(RadioState radioState)
    {
        if (_isBuffering && radioState != RadioState.Error)
        {
            _statePill.Foreground = BufferingStateBrush;
            return;
        }
        _statePill.Foreground = radioState switch
        {
            RadioState.Error => ErrorStateBrush,
            RadioState.Idle => IdleStateBrush,
            _ => _liveStateBrush
        };
    }

    internal void ApplyLanguage()
    {
        RenderLyricLines();
    }

    public void ApplyVisualConfig(string spectrumStyle, bool starfieldEnabled)
    {
        var fallback = _isWinterTheme ? AndroidSpectrumStyles.DefaultWinter : AndroidSpectrumStyles.DefaultRegular;
        _spectrumStyle = AndroidSpectrumStyles.Normalize(spectrumStyle, fallback);
        _starfieldEnabled = starfieldEnabled;

        var effectiveStars = !_isWinterTheme && _starfieldEnabled ? StarfieldCanvas.StandardStarCount : 0;
        _starfield.ActiveStarCount = effectiveStars;
        _starfield.IsVisible = effectiveStars > 0;

        _spectrum.StyleName = _spectrumStyle;
        var showSpectrum = !string.Equals(_spectrumStyle, "off", StringComparison.Ordinal);
        _spectrum.IsVisible = showSpectrum;
        _spectrumBackdrop.IsVisible = showSpectrum;
        _spectrumSettled = false;

        SyncWinterVisuals();
        SyncTimers();
    }

    public void UpdatePlaybackState(
        RadioState radioState,
        RadioSceneMode sceneMode,
        bool isPlaying,
        string? qualityText,
        string? liveMeta,
        string? trackTitle = null,
        string? trackArtist = null,
        bool isBuffering = false)
    {
        if (isPlaying && !_isPlaying)
            _spectrumSettled = false;
        _isPlaying = isPlaying;
        _isBuffering = isBuffering;
        _lastRadioState = radioState;
        _trackTitle = trackTitle?.Trim() ?? string.Empty;
        _trackArtist = trackArtist?.Trim() ?? string.Empty;
        _liveMeta = liveMeta?.Trim() ?? string.Empty;
        ApplyStatePillBrush(radioState);
        var stateLabel = isBuffering && radioState != RadioState.Error
            ? AppLanguage.T("缓冲中", "Buffering")
            : radioState switch
            {
                RadioState.Playing => "ON AIR",
                RadioState.Speaking => AppLanguage.T("主播播报", "DJ On Air"),
                RadioState.Curating => AppLanguage.T("选歌中", "Curating"),
                RadioState.Searching => AppLanguage.T("找歌中", "Tuning"),
                RadioState.Error => AppLanguage.T("连接异常", "Offline"),
                _ => AppLanguage.T("待机", "Standby")
            };
        var sceneLabel = sceneMode switch
        {
            RadioSceneMode.Focus => AppLanguage.T("专注", "Focus"),
            RadioSceneMode.Sleep => AppLanguage.T("伴眠", "Sleep"),
            _ => AppLanguage.T("日常", "Daily")
        };
        _statePill.Text = $"{stateLabel} · {sceneLabel}";
        var hasQuality = !string.IsNullOrWhiteSpace(qualityText);
        _qualityBadge.Text = hasQuality ? qualityText! : string.Empty;
        _qualityBadgeFrame.IsVisible = hasQuality;
        _winterSnowfield.IsTrackPlaying = isPlaying;
        RenderLyricLines();
        SyncTimers();
    }

    /// <summary>切歌时平滑重置雪坡厚度、脚印与雪橇犬位置，与桌面「一首歌一轮雪景」一致。</summary>
    public void OnTrackChanged()
    {
        if (_isWinterTheme && _winterSnowfield.IsSnowMode)
            _winterSnowfield.ResetSnowScene(smooth: true);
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
        if (_lyrics is { IsInstrumental: false, Lines.Count: > 0 })
            RenderLyricLines();
    }

    public void SetForegroundActive(bool active)
    {
        if (_isForeground == active)
            return;
        _isForeground = active;
        if (active)
            _lastTickTimestamp = 0;
        else
            HideSpectrumToast();
        SyncWinterVisuals();
        SyncTimers();
    }

    private void SyncWinterVisuals()
    {
        var motionEnabled = _starfieldEnabled;
        var suspended = !_isAttached || !_isForeground;

        if (!_isWinterTheme)
        {
            _winterSnowDog.ResetPointerTracking(notifyDragCancel: false);
            _winterSnowfield.CancelDogDrag();
            _winterSnowfield.IsSnowMode = false;
            _winterSnowfield.IsVisible = false;
            _winterSnowfield.IsAnimationSuspended = true;
            _snowDogLayer.IsVisible = false;
            _winterFairyLights.IsVisible = false;
            _winterFairyLights.IsAnimationSuspended = true;
            _winterTreeBadge.IsVisible = false;
            _winterTreeBadge.IsAnimationSuspended = true;
            return;
        }

        // 冬日圣诞由 StarfieldView 承接雪景，关闭轻量星点画布避免重复绘制
        _starfield.ActiveStarCount = 0;
        _starfield.IsVisible = false;

        var showSnowAndDog = _starfieldEnabled;
        if (suspended || !showSnowAndDog)
        {
            _winterSnowDog.ResetPointerTracking(notifyDragCancel: false);
            _winterSnowfield.CancelDogDrag();
        }

        _winterSnowfield.IsSnowMode = true;
        _winterSnowfield.IsTrackPlaying = _isPlaying;
        _winterSnowfield.IsVisible = showSnowAndDog;
        _winterSnowfield.IsAnimationSuspended = suspended;
        _snowDogLayer.IsVisible = showSnowAndDog;

        _winterFairyLights.IsVisible = true;
        _winterFairyLights.IsMotionEnabled = motionEnabled;
        _winterFairyLights.IsAnimationSuspended = suspended;

        _winterTreeBadge.IsVisible = true;
        _winterTreeBadge.IsMotionEnabled = motionEnabled;
        _winterTreeBadge.IsAnimationSuspended = suspended;
    }

    private void OnDogPoseUpdated(SnowDogPose pose)
    {
        Canvas.SetLeft(_winterSnowDog, pose.X - _winterSnowDog.Width * 0.5);
        Canvas.SetTop(_winterSnowDog, pose.GroundY - pose.HopOffsetY - _winterSnowDog.Height + 2.0);
        _winterSnowDog.UpdatePose(
            pose.FacingRight,
            pose.Action,
            pose.AnimFrame,
            0.0,
            pose.BuriedDepthPx,
            pose.ShakeOffsetX,
            pose.HasSnowDust);
    }

    private void OnWinterTreeClicked()
    {
        _winterFairyLights.TriggerFestiveFlash();
        if (!_winterSnowfield.IsVisible)
            return;
        if (_winterTreeBadge.TranslatePoint(
                new Point(_winterTreeBadge.Bounds.Width * 0.5, _winterTreeBadge.Bounds.Height * 0.5),
                _winterSnowfield) is { } origin)
        {
            _winterSnowfield.TriggerTreeSnowBurst(origin.X, origin.Y);
        }
        else
        {
            _winterSnowfield.TriggerSnowGust();
        }
    }

    /// <summary>接上真实频谱的来源（播放器解码出的 PCM 算出来的），每帧来取。</summary>
    public void SetSpectrumSource(PcmSpectrumSource? source) => _spectrumSource = source;

    private void OnStageTapped()
    {
        var idx = Array.FindIndex(SpectrumStyles, s => string.Equals(s, _spectrumStyle, StringComparison.OrdinalIgnoreCase));
        var next = SpectrumStyles[(idx + 1 + SpectrumStyles.Length) % SpectrumStyles.Length];
        ApplyVisualConfig(next, _starfieldEnabled);
        var label = GetSpectrumStyleLabel(next);
        ShowSpectrumToast(string.Equals(next, "off", StringComparison.Ordinal)
            ? AppLanguage.T("频谱已关闭", "Spectrum off")
            : AppLanguage.T($"频谱 · {label}", $"Spectrum · {label}"));
        SpectrumStyleCycled?.Invoke(next);
    }

    private void ShowSpectrumToast(string text)
    {
        _spectrumToastText.Text = text;
        _spectrumToast.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideSpectrumToast()
    {
        _toastTimer.Stop();
        _spectrumToast.IsVisible = false;
    }

    private void RenderLyricLines()
    {
        if (_lyrics is { IsInstrumental: false, Lines.Count: > 0 })
        {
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
            return;
        }

        // 无同步歌词时显示当前歌名与歌手，不显示多余时钟
        if (!string.IsNullOrWhiteSpace(_trackTitle))
        {
            var hasDistinctLiveMeta = !string.IsNullOrWhiteSpace(_liveMeta) &&
                !string.Equals(_liveMeta, _trackTitle, StringComparison.OrdinalIgnoreCase);

            if (_lyrics?.IsInstrumental == true)
            {
                _lyricPrev.Text = _trackArtist;
                _lyricCurrent.Text = _trackTitle;
                _lyricNext.Text = AppLanguage.T("纯音乐，请静静欣赏", "Instrumental, just enjoy the music");
            }
            else if (hasDistinctLiveMeta)
            {
                _lyricPrev.Text = _trackArtist;
                _lyricCurrent.Text = _trackTitle;
                _lyricNext.Text = $"♪ {_liveMeta}";
            }
            else
            {
                // 避免与下方播放卡机械复读相同的歌名与歌手，无同步歌词时展示柔和的电台氛围与手势提示
                _lyricPrev.Text = string.Empty;
                _lyricCurrent.Text = _isBuffering
                    ? AppLanguage.T("正在调谐音频流…", "Tuning into the stream…")
                    : _isPlaying
                        ? AppLanguage.T("♪ 聆听此刻", "♪ Enjoy the moment")
                        : AppLanguage.T("电台已就绪", "Station ready");
                _lyricNext.Text = AppLanguage.T("左右滑切歌 · 轻点舞台换频谱", "Swipe to skip · Tap stage for spectrum");
            }
            return;
        }

        _lyricPrev.Text = string.Empty;
        _lyricCurrent.Text = "TuanRadio FM";
        _lyricNext.Text = AppLanguage.T("轻点播放开启电台 · 轻点舞台切换频谱", "Tap play to tune in · Tap stage to switch spectrum");
    }

    private bool ShouldAnimate()
    {
        if (!_isAttached || !_isForeground)
            return false;
        if (_starfield.ActiveStarCount > 0 || (_isWinterTheme && _winterSnowfield.IsVisible))
            return true;
        return !string.Equals(_spectrum.StyleName, "off", StringComparison.Ordinal) && (_isPlaying || !_spectrumSettled);
    }

    private void SyncTimers()
    {
        var animate = ShouldAnimate();

        if (animate)
        {
            // 优先使用系统原生 TopLevel VSync（自动匹配当前屏幕刷新率），未挂入视觉树时回退定时器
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
        else
        {
            StopVsync();
            if (_renderTimer.IsEnabled)
                _renderTimer.Stop();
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
        if (!ShouldAnimate())
        {
            StopVsync();
            return;
        }

        StepFrame();

        if (generation == _vsyncGeneration && _vsyncActive && ShouldAnimate() &&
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
            ? 1.0 / 60.0
            : Math.Clamp((now - _lastTickTimestamp) / (double)Stopwatch.Frequency, 0.002, 0.12);
        _lastTickTimestamp = now;
        _simTime += dt;

        if (_isPlaying)
        {
            _spectrumSettled = false;
            // 有最近算出来的真实频谱就用它；没有（缓冲、不认识的编码、总开关关着）照旧用模拟波形
            if (_spectrumSource is null || !_spectrumSource.TryCopyBands(_bands))
                FillSimulatedSpectrum(_simTime, _bands);
        }
        else
        {
            // 帧率无关阻尼，保证 120Hz 与 30Hz 下的频谱回落手感一致；完全回落到底噪后停帧省电
            var decay = MathF.Exp((float)(-4.5 * dt));
            var settled = true;
            for (var i = 0; i < _bands.Length; i++)
            {
                var next = Math.Max(0.02f, _bands[i] * decay);
                _bands[i] = next;
                if (next > 0.022f)
                    settled = false;
            }
            _spectrumSettled = settled;
        }

        if (_isWinterTheme && _winterSnowfield.IsVisible)
            _winterSnowfield.PushSpectrum(_bands);
        else if (_starfield.ActiveStarCount > 0)
            _starfield.StepAndInvalidate(dt, _bands);

        if (!string.Equals(_spectrum.StyleName, "off", StringComparison.Ordinal))
            _spectrum.SetBands(_bands);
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
}
