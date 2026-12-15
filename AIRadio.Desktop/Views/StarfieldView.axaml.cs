using System;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>雪地小狗高空砸入雪坑时的随机栽洞画面变体。</summary>
public enum SnowDogBuriedVariant
{
    TailUp = 0,
    HeadPeek = 1,
}

/// <summary>雪地小狗从雪洞钻出后的随机甩雪顺序。</summary>
public enum SnowDogShakeOrder
{
    ShakeInHoleThenJump = 0,
    JumpOutThenShake = 1,
}

/// <summary>雪地小狗在舞台 2D 雪面坐标系下的实时位置与姿态快照。</summary>
public readonly record struct SnowDogPose(
    double X,
    double GroundY,
    bool FacingRight,
    SnowDogAction Action,
    int AnimFrame,
    double HopOffsetY,
    double BuriedDepthPx = 0.0,
    double ShakeOffsetX = 0.0,
    bool HasSnowDust = false);

/// <summary>
/// 舞台背景粒子自绘控件：
/// - 星空模式（默认 4 套主题）：55 颗上升星光随音频频谱脉动；
/// - 飘雪模式（冬日圣诞主题）：三层景深斜落雪花（近景缓转六角冰晶）+ 音频低频微风联动
///   + 随落雪真实增厚并按切歌/满载平滑回落的起伏双层雪坡 + 雪地小狗跑动踩雪脚印
///   + 角落小圣诞树点击触发的树冠抖雪爆发与全舞台阵雪。
/// 纯 DrawingContext 绘制且预分配粒子与画刷桶，热路径零 UIElement 变更与低分配；
/// 受 IsVisible 与 IsAnimationSuspended（最小化/隐藏/简洁模式）双重门控停帧。
/// </summary>
public partial class StarfieldView : UserControl
{
    public static readonly StyledProperty<bool> IsSnowModeProperty =
        AvaloniaProperty.Register<StarfieldView, bool>(nameof(IsSnowMode), false);

    public static readonly StyledProperty<bool> IsAnimationSuspendedProperty =
        AvaloniaProperty.Register<StarfieldView, bool>(nameof(IsAnimationSuspended), false);

    public static readonly StyledProperty<bool> IsTrackPlayingProperty =
        AvaloniaProperty.Register<StarfieldView, bool>(nameof(IsTrackPlaying), false);

    private const int StarCount = 55;
    private const int SnowCount = 68;
    private const int GustCapacity = 40;
    private const int TreeBurstCapacity = 72;
    private const int FootprintCapacity = 64;
    private const int SnowHoleCapacity = 8;
    private const int OpacityBucketCount = 16;
    private const int SnowGroundSamples = 84;
    private const double WeatherSafeRightWidth = 176.0;
    private const double MaxMainSnowDepth = 27.0;
    private const double MaxWeatherSnowDepth = 7.0;
    private const double SaturationResetDelaySeconds = 24.0;
    private const double DogMinX = 54.0;
    private const double DogMinDepthRatio = 0.16;
    private const double DogMaxDepthRatio = 0.88;
    internal const double DogHighDropThresholdPx = 36.0;

    private readonly StarParticle[] _stars = new StarParticle[StarCount];
    private readonly SnowFlake[] _snow = new SnowFlake[SnowCount];
    private readonly SnowFlake[] _gustFlakes = new SnowFlake[GustCapacity];
    private readonly TreeBurstParticle[] _treeBurst = new TreeBurstParticle[TreeBurstCapacity];
    private readonly SnowFootprint[] _footprints = new SnowFootprint[FootprintCapacity];
    private readonly SnowHole[] _snowHoles = new SnowHole[SnowHoleCapacity];
    private readonly double[] _snowDepth = new double[SnowGroundSamples];
    private readonly double[] _snowDepthScratch = new double[SnowGroundSamples];
    private readonly SolidColorBrush[] _particleBrushes = new SolidColorBrush[OpacityBucketCount];
    private readonly Pen[] _crystalPens = new Pen[OpacityBucketCount];
    private readonly Random _rng = new(20261225);

    private DispatcherTimer? _timer;
    private float[] _spectrum = new float[32];
    private double _canvasW = 500;
    private double _canvasH = 168;
    private double _elapsedSeconds;
    private double _smoothedBass;
    private double _gustRemainingSeconds;
    private bool _isMeltingReset;
    private double _saturatedSeconds;

    // 雪地小狗 2D 位置与连续行为状态机（严禁运行期瞬移）
    private double _dogX = 160.0;
    private double _dogDepthRatio = 0.52;
    private double _dogTargetX = 240.0;
    private double _dogTargetDepthRatio = 0.45;
    private bool _dogFacingRight = true;
    private SnowDogAction _dogAction = SnowDogAction.Standing;
    private SnowDogAction _dogPostureGoal = SnowDogAction.Running;
    private double _dogStateTimer = 0.8;
    private double _dogAnimAccum;
    private int _dogAnimFrame;
    private int _dogRollStep;
    private int _dogRunsSinceRoll;
    private double _dogDistanceSincePrint;
    private bool _dogNextLeftStep;
    private double _dogHopY;
    private double _dogHopVel;
    private bool _dogHasExplicitTarget;

    // 鼠标拖拽与高空砸洞互动状态机（与日常生态循环解耦，结束时平滑回到 Standing）
    private DogInteractPhase _dogInteractPhase = DogInteractPhase.None;
    private bool _dogFallTriggersCrater;
    private double _dogFallTargetX;
    private double _dogFallVx;
    private SnowDogBuriedVariant _dogBuriedVariant = SnowDogBuriedVariant.TailUp;
    private SnowDogShakeOrder _dogShakeOrder = SnowDogShakeOrder.ShakeInHoleThenJump;
    private double _dogInteractElapsed;
    private double _dogBuriedDepthPx;
    private double _dogShakeOffsetX;
    private bool _dogHasSnowDust;
    private bool _dogBuriedMidKickDone;
    private bool _dogEmergeMidKickDone;
    private double _dogPopStartX;
    private double _dogPopTargetX;
    private double _dogPopStartDepth;
    private double _dogPopTargetDepth;
    private double _dogShakeEmitAccum;
    private double _dogLastDragX;

    private bool _starsInitialized;
    private bool _snowInitialized;
    private bool _isAttached;
    private bool _subscribedPalette;
    private bool _brushCacheValid;
    private Color _cachedBaseColor;
    private bool _cachedIsLight;
    private SolidColorBrush? _snowHaloBrush;
    private SolidColorBrush? _snowBackHillBrush;
    private SolidColorBrush? _snowRidgeFillBrush;
    private SolidColorBrush? _footprintBrush;
    private SolidColorBrush? _snowHoleOuterBrush;
    private SolidColorBrush? _snowHoleCoreBrush;
    private Pen? _snowHoleRimPen;
    private Pen? _snowRidgeEdgePen;

    public event Action<SnowDogPose>? DogPoseUpdated;

    static StarfieldView()
    {
        AffectsRender<StarfieldView>(IsSnowModeProperty);
    }

    public StarfieldView()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) =>
        {
            _brushCacheValid = false;
            InvalidateVisual();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty || e.Property == IsAnimationSuspendedProperty)
            {
                if (!IsVisible)
                    CancelDogDrag();
                SyncTimerState();
            }
            else if (e.Property == IsSnowModeProperty)
            {
                _brushCacheValid = false;
                if (IsSnowMode)
                {
                    if (!_snowInitialized)
                        InitSnow(_canvasW, _canvasH);
                    PublishDogPose();
                }
                else
                {
                    // 切出冬日主题时清空未播完的阵雪、树冠抖雪、脚印与积雪增长，避免再切回时残留旧状态
                    _gustRemainingSeconds = 0;
                    _isMeltingReset = false;
                    _saturatedSeconds = 0;
                    Array.Clear(_gustFlakes);
                    Array.Clear(_treeBurst);
                    Array.Clear(_footprints);
                    Array.Clear(_snowHoles);
                    if (_snowInitialized)
                    {
                        InitSnowGround(_canvasW);
                        ResetDogPosition(_canvasW);
                    }
                    if (!_starsInitialized)
                        InitStars(_canvasW, _canvasH);
                }
                InvalidateVisual();
            }
        };
    }

    public bool IsSnowMode
    {
        get => GetValue(IsSnowModeProperty);
        set => SetValue(IsSnowModeProperty, value);
    }

    public bool IsAnimationSuspended
    {
        get => GetValue(IsAnimationSuspendedProperty);
        set => SetValue(IsAnimationSuspendedProperty, value);
    }

    public bool IsTrackPlaying
    {
        get => GetValue(IsTrackPlayingProperty);
        set => SetValue(IsTrackPlayingProperty, value);
    }

    /// <summary>右侧安全区宽度（桌面用于避让右下角天气指示器，默认 176px；移动端无右下天气时可设为 0 让雪坡与小狗铺满全宽）。</summary>
    public double RightSafeZoneWidth { get; set; } = WeatherSafeRightWidth;

    internal bool IsTimerRunning => _timer?.IsEnabled == true;
    internal double GustRemainingSeconds => _gustRemainingSeconds;
    internal bool IsMeltingReset => _isMeltingReset;
    internal double DogX => _dogX;
    internal double DogDepthRatio => _dogDepthRatio;
    internal double DogHopY => _dogHopY;
    internal double DogBuriedDepthPx => _dogBuriedDepthPx;
    internal bool DogHasSnowDust => _dogHasSnowDust;
    internal SnowDogAction DogAction => _dogAction;
    internal bool IsDogInteracting => _dogInteractPhase != DogInteractPhase.None;
    internal SnowDogBuriedVariant LastBuriedVariant => _dogBuriedVariant;
    internal SnowDogShakeOrder LastShakeOrder => _dogShakeOrder;
    internal SnowDogBuriedVariant? ForcedBuriedVariant { get; set; }
    internal SnowDogShakeOrder? ForcedShakeOrder { get; set; }
    internal Color ResolvedParticleColor => _brushCacheValid ? _cachedBaseColor : ResolveStarColor();

    internal int ActiveSnowHoleCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _snowHoles.Length; i++)
            {
                if (_snowHoles[i].Active)
                    count++;
            }
            return count;
        }
    }

    internal int ActiveFootprintCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _footprints.Length; i++)
            {
                if (_footprints[i].Active)
                    count++;
            }
            return count;
        }
    }

    internal double MaxSnowX
    {
        get
        {
            var max = 0.0;
            for (var i = 0; i < _snow.Length; i++)
                max = Math.Max(max, _snow[i].X);
            return max;
        }
    }

    internal int ActiveGustFlakeCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _gustFlakes.Length; i++)
            {
                if (_gustFlakes[i].Active)
                    count++;
            }
            return count;
        }
    }

    internal int ActiveTreeBurstCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _treeBurst.Length; i++)
            {
                if (_treeBurst[i].Active)
                    count++;
            }
            return count;
        }
    }

    internal double AverageMainSnowDepth
    {
        get
        {
            EnsureParticlesInitialized();
            var mainEnd = Math.Max(1, (int)(SnowGroundSamples * 0.72));
            double sum = 0;
            for (var i = 0; i < mainEnd; i++)
                sum += _snowDepth[i];
            return sum / mainEnd;
        }
    }

    internal double MaxGroundSnowDepth
    {
        get
        {
            EnsureParticlesInitialized();
            double max = 0;
            for (var i = 0; i < _snowDepth.Length; i++)
                max = Math.Max(max, _snowDepth[i]);
            return max;
        }
    }

    internal double WeatherZoneSnowDepth
    {
        get
        {
            EnsureParticlesInitialized();
            return _snowDepth[SnowGroundSamples - 2];
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        if (!_subscribedPalette)
        {
            AccentPalettes.Changed += OnAccentPaletteChanged;
            _subscribedPalette = true;
        }
        EnsureParticlesInitialized();
        EnsureTimer();
        SyncTimerState();
        if (IsSnowMode)
            PublishDogPose();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        _timer?.Stop();
        if (_subscribedPalette)
        {
            AccentPalettes.Changed -= OnAccentPaletteChanged;
            _subscribedPalette = false;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
            RescaleParticlesIfNeeded(Bounds.Width, Bounds.Height);
    }

    private void RescaleParticlesIfNeeded(double width, double height)
    {
        if (width <= 10 || height <= 10)
            return;

        if (!_starsInitialized && !_snowInitialized)
        {
            _canvasW = width;
            _canvasH = height;
            return;
        }

        var scaleX = _canvasW > 10 ? width / _canvasW : 1.0;
        var scaleY = _canvasH > 10 ? height / _canvasH : 1.0;
        if (Math.Abs(scaleX - 1.0) < 0.01 && Math.Abs(scaleY - 1.0) < 0.01)
            return;

        if (_starsInitialized)
        {
            for (var i = 0; i < _stars.Length; i++)
            {
                _stars[i].X = Math.Clamp(_stars[i].X * scaleX, 0, width);
                _stars[i].Y = Math.Clamp(_stars[i].Y * scaleY, 0, height);
            }
        }
        if (_snowInitialized)
        {
            for (var i = 0; i < _snow.Length; i++)
            {
                _snow[i].X = Math.Clamp(_snow[i].X * scaleX, 0, width);
                _snow[i].Y = Math.Clamp(_snow[i].Y * scaleY, 0, height);
            }
            for (var i = 0; i < _gustFlakes.Length; i++)
            {
                if (_gustFlakes[i].Active)
                    _gustFlakes[i].X = Math.Clamp(_gustFlakes[i].X * scaleX, 0, width);
            }
            for (var i = 0; i < _treeBurst.Length; i++)
            {
                if (_treeBurst[i].Active)
                    _treeBurst[i].X = Math.Clamp(_treeBurst[i].X * scaleX, 0, width);
            }
            for (var i = 0; i < _footprints.Length; i++)
            {
                if (_footprints[i].Active)
                    _footprints[i].X = Math.Clamp(_footprints[i].X * scaleX, 0, width);
            }
            for (var i = 0; i < _snowHoles.Length; i++)
            {
                if (_snowHoles[i].Active)
                    _snowHoles[i].X = Math.Clamp(_snowHoles[i].X * scaleX, 0, width);
            }
            var (minX, maxX) = GetDogBounds(width);
            _dogX = _dogInteractPhase == DogInteractPhase.Dragged
                ? Math.Clamp(_dogX * scaleX, 16.0, Math.Max(16.0, width - 16.0))
                : Math.Clamp(_dogX * scaleX, minX, maxX);
            _dogTargetX = Math.Clamp(_dogTargetX * scaleX, minX, maxX);
            _dogFallTargetX = Math.Clamp(_dogFallTargetX * scaleX, minX, maxX);
            _dogPopStartX = Math.Clamp(_dogPopStartX * scaleX, minX, maxX);
            _dogPopTargetX = Math.Clamp(_dogPopTargetX * scaleX, minX, maxX);
            ClampSnowGroundToCaps(width);
        }

        _canvasW = width;
        _canvasH = height;
        if (IsSnowMode)
            PublishDogPose();
    }

    private void OnAccentPaletteChanged(string _)
    {
        _brushCacheValid = false;
        if (Dispatcher.UIThread.CheckAccess())
            InvalidateVisual();
        else
            Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
    }

    public void PushSpectrum(float[] data)
    {
        if (data is { Length: > 0 })
            _spectrum = data;
    }

    /// <summary>角落小圣诞树彩蛋（默认左下角树冠位置）：树冠抖雪爆发 + 全舞台微风阵雪。</summary>
    public void TriggerSnowGust()
    {
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        TriggerTreeSnowBurst(28.0, Math.Max(20.0, h - 18.0));
    }

    /// <summary>以指定小圣诞树中心为原点立刻抖落一簇蓬松雪粒，并掀起全舞台阵雪。</summary>
    public void TriggerTreeSnowBurst(double originX, double originY)
    {
        if (!IsSnowMode || !IsVisible)
            return;

        EnsureParticlesInitialized();
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        _gustRemainingSeconds = Math.Min(4.5, Math.Max(_gustRemainingSeconds, 0) + 3.2);

        // 1. 树冠即时抖雪爆发（点下去首帧立刻在树周围炸开可见，落回地面顺带增厚树脚雪丘）
        var spawned = 0;
        for (var i = 0; i < _treeBurst.Length && spawned < 26; i++)
        {
            if (_treeBurst[i].Active)
                continue;
            _treeBurst[i] = CreateTreeBurstParticle(originX, originY);
            spawned++;
        }
        // 连续狂点时覆盖最老槽位保证每次点击都有干脆爆发
        for (var i = 0; spawned < 26 && i < _treeBurst.Length; i++)
        {
            _treeBurst[i] = CreateTreeBurstParticle(originX, originY);
            spawned++;
        }

        // 2. 全舞台大颗粒风雪阵（部分直接生成在舞台上缘可见区，不等屏幕外慢慢飘入）
        for (var i = 0; i < 36 && i < _gustFlakes.Length; i++)
        {
            var startVisible = i < 18;
            _gustFlakes[i] = new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w * 0.92,
                Y = startVisible ? _rng.NextDouble() * (h * 0.42) : -4 - _rng.NextDouble() * (h * 0.35),
                Radius = 1.6 + _rng.NextDouble() * 1.9,
                SpeedY = 1.25 + _rng.NextDouble() * 0.95,
                DriftX = 0.85 + _rng.NextDouble() * 0.75,
                SwayAmp = 0.30 + _rng.NextDouble() * 0.35,
                SwayFreq = 1.2 + _rng.NextDouble() * 1.1,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.58 + _rng.NextDouble() * 0.36,
                HasHalo = i % 2 == 0,
                IsCrystal = i % 3 == 0,
                Rotation = _rng.NextDouble() * Math.PI,
                SpinSpeed = (_rng.NextDouble() - 0.5) * 0.055,
            };
        }

        // 给树脚雪丘立刻轻垫一点落雪感，若小狗未处于拖拽/砸洞演出则吸引它开心跑过去看雪
        DepositSnow(originX + 6.0, w, 0.35);
        if (_dogInteractPhase == DogInteractPhase.None)
        {
            _dogHopVel = Math.Max(_dogHopVel, 2.7);
            var (minX, maxX) = GetDogBounds(w);
            _dogTargetX = Math.Clamp(minX + 10.0 + _rng.NextDouble() * 54.0, minX, maxX);
            _dogTargetDepthRatio = DogMinDepthRatio + _rng.NextDouble() * (DogMaxDepthRatio - DogMinDepthRatio);
            _dogHasExplicitTarget = true;
            _dogFacingRight = _dogTargetX >= _dogX;
            _dogPostureGoal = SnowDogAction.Running;
            if (_dogAction == SnowDogAction.Running)
            {
                _dogStateTimer = 3.2;
            }
            else if (_dogAction == SnowDogAction.Standing)
            {
                _dogAction = SnowDogAction.Running;
                _dogStateTimer = 3.2;
            }
            else
            {
                // 正在坐/躺/打滚时缩短当前过渡等待，顺滑一步步起身再跑向树下
                _dogStateTimer = Math.Min(_dogStateTimer, 0.28);
            }
        }

        SyncTimerState();
        PublishDogPose();
        InvalidateVisual();
    }

    /// <summary>
    /// 切歌或歌曲结束时重置雪地与脚印：
    /// smooth=true 时用 ~2s 柔和融雪平复并淡出旧脚印，**严禁瞬移小狗位置**（保持当前 2D 坐标自然衔接下一首）。
    /// </summary>
    public void ResetSnowScene(bool smooth = true)
    {
        EnsureParticlesInitialized();
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        _saturatedSeconds = 0;
        if (smooth)
        {
            _isMeltingReset = true;
            _dogDistanceSincePrint = 0;
        }
        else
        {
            _isMeltingReset = false;
            Array.Clear(_footprints);
            Array.Clear(_snowHoles);
            InitSnowGround(w);
            ResetDogPosition(w);
        }
        if (IsSnowMode)
            PublishDogPose();
        InvalidateVisual();
    }

    /// <summary>点击小狗切换雪橇犬品种时的欢快蹦跳与碎雪反馈。</summary>
    public void TriggerDogHappyHop()
    {
        if (!IsSnowMode || !IsVisible || _dogInteractPhase != DogInteractPhase.None)
            return;

        EnsureParticlesInitialized();
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        _dogHopVel = 3.1;
        var groundY = ComputeDogGroundY(_dogX, _dogDepthRatio, w, h);
        SpawnPawSnowKick(_dogX, groundY, count: 6, speedScale: 1.35);
        PublishDogPose();
        InvalidateVisual();
    }

    /// <summary>鼠标按住并拖离阈值后进入拎起态，小狗跟随指针在雪地与空中自由移动。</summary>
    public void BeginDogDrag(double stageX, double stageFootY)
    {
        if (!IsSnowMode || !IsVisible)
            return;

        EnsureParticlesInitialized();
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;

        _dogInteractPhase = DogInteractPhase.Dragged;
        _dogAction = SnowDogAction.Held;
        _dogAnimFrame = 0;
        _dogAnimAccum = 0;
        _dogInteractElapsed = 0;
        _dogHopVel = 0;
        _dogFallVx = 0;
        _dogBuriedDepthPx = 0;
        _dogShakeOffsetX = 0;
        _dogHasSnowDust = false;
        _dogHasExplicitTarget = false;
        _dogLastDragX = _dogX;

        ApplyDogDragPosition(stageX, stageFootY, w, h);
        PublishDogPose(w, h);
        InvalidateVisual();
    }

    /// <summary>持续拖拽小狗，支持放到雪地任意纵深或拎至舞台高空。</summary>
    public void UpdateDogDrag(double stageX, double stageFootY)
    {
        if (!IsSnowMode || !IsVisible)
            return;
        if (_dogInteractPhase != DogInteractPhase.Dragged)
        {
            BeginDogDrag(stageX, stageFootY);
            return;
        }

        EnsureParticlesInitialized();
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        ApplyDogDragPosition(stageX, stageFootY, w, h);
        PublishDogPose(w, h);
        InvalidateVisual();
    }

    /// <summary>松开鼠标：贴雪面则稳稳放下，低空则轻巧落地，高空则自由落体砸出大雪洞并触发钻洞甩雪跳出。</summary>
    public void EndDogDrag(double stageX, double stageFootY)
    {
        if (!IsSnowMode || !IsVisible || _dogInteractPhase != DogInteractPhase.Dragged)
            return;

        EnsureParticlesInitialized();
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        ApplyDogDragPosition(stageX, stageFootY, w, h);

        var (minX, maxX) = GetDogBounds(w);
        if (_dogHopY <= 2.5)
        {
            _dogX = Math.Clamp(_dogX, minX, maxX);
            _dogHopY = 0;
            _dogHopVel = 0;
            var groundY = ComputeDogGroundY(_dogX, _dogDepthRatio, w, h);
            IndentSnow(_dogX, w, 0.25);
            SpawnPawSnowKick(_dogX, groundY, count: 3, speedScale: 0.78);
            FinishDogInteractionToStanding();
        }
        else
        {
            _dogFallTriggersCrater = _dogHopY >= DogHighDropThresholdPx;
            _dogFallTargetX = Math.Clamp(_dogX, minX, maxX);
            // 若在树/天气安全区上方松手，估算坠落时间并在下落途中顺滑滑入安全雪地落点
            var estFrames = Math.Max(4.0, Math.Sqrt(2.0 * _dogHopY / 0.72));
            _dogFallVx = Math.Abs(_dogFallTargetX - _dogX) > 0.5
                ? (_dogFallTargetX - _dogX) / estFrames
                : 0.0;
            _dogInteractPhase = DogInteractPhase.Falling;
            _dogAction = SnowDogAction.Falling;
            _dogHopVel = 0;
            _dogAnimFrame = 0;
            _dogAnimAccum = 0;
            _dogInteractElapsed = 0;
        }

        PublishDogPose(w, h);
        InvalidateVisual();
    }

    /// <summary>拖动途中失焦/取消捕获/隐藏时安全释放小狗，绝不卡在空中悬停态。</summary>
    public void CancelDogDrag()
    {
        if (_dogInteractPhase != DogInteractPhase.Dragged)
            return;

        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        if (!IsSnowMode || !IsVisible)
        {
            var (minX, maxX) = GetDogBounds(w);
            _dogX = Math.Clamp(_dogX, minX, maxX);
            FinishDogInteractionToStanding();
            PublishDogPose(w, h);
            return;
        }

        var currentFootY = ComputeDogGroundY(_dogX, _dogDepthRatio, w, h) - _dogHopY;
        EndDogDrag(_dogX, currentFootY);
    }

    private void ApplyDogDragPosition(double stageX, double stageFootY, double width, double height)
    {
        var (minX, maxX) = GetDogBounds(width);
        var airX = Math.Clamp(stageX, 16.0, Math.Max(16.0, width - 16.0));
        var clampedFootY = Math.Clamp(stageFootY, 22.0, Math.Max(22.0, height - 2.0));

        var localDepth = SampleSnowDepthAt(Math.Clamp(airX, minX, maxX), width);
        var snowTopY = height - Math.Max(8.0, localDepth) + 2.0;
        var snowBottomY = height - 2.2;

        // 贴雪面拖动时直接限制在雪地安全区（避开左下树与右下天气读数），消除松手横向弹回瞬移；
        // 拎到空中则允许更宽的水平活动范围，松手下落途中平滑滑回安全雪地区
        var nextX = clampedFootY >= snowTopY ? Math.Clamp(stageX, minX, maxX) : airX;

        if (Math.Abs(nextX - _dogLastDragX) > 0.8)
        {
            _dogFacingRight = nextX > _dogLastDragX;
            _dogLastDragX = nextX;
        }

        _dogX = nextX;

        if (clampedFootY >= snowTopY)
        {
            // 位于雪地平面内：精准映射到任意 2D 纵深位置
            var span = Math.Max(2.0, snowBottomY - snowTopY);
            _dogDepthRatio = Math.Clamp((clampedFootY - snowTopY) / span, DogMinDepthRatio, DogMaxDepthRatio);
            _dogHopY = 0.0;
        }
        else
        {
            // 拎到雪地上方空中：选定雪坡中部落点纵深，记录真实离地高度用于自由落体与高空砸洞判定
            _dogDepthRatio = 0.48;
            var targetGroundY = ComputeDogGroundY(nextX, _dogDepthRatio, width, height);
            _dogHopY = Math.Max(0.0, targetGroundY - clampedFootY);
        }
    }

    private TreeBurstParticle CreateTreeBurstParticle(double originX, double originY)
    {
        var angle = -Math.PI * (0.14 + _rng.NextDouble() * 0.72); // 斜向上扇形散开（偏右扬入舞台）
        var speed = 1.6 + _rng.NextDouble() * 2.8;
        return new TreeBurstParticle
        {
            Active = true,
            X = originX + (_rng.NextDouble() - 0.5) * 18.0,
            Y = originY - 2.0 - _rng.NextDouble() * 12.0,
            Vx = Math.Cos(angle) * speed + 0.55,
            Vy = Math.Sin(angle) * speed - 0.65,
            Radius = 1.3 + _rng.NextDouble() * 1.7,
            BaseOpacity = 0.75 + _rng.NextDouble() * 0.23,
            Age = 0,
            MaxAge = 44 + _rng.Next(26),
            HasHalo = _rng.Next(3) == 0,
        };
    }

    private void EnsureTimer()
    {
        if (_timer != null)
            return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += OnTick;
    }

    private void SyncTimerState()
    {
        if (_timer == null)
            return;
        var shouldRun = _isAttached && IsVisible && !IsAnimationSuspended;
        if (shouldRun)
        {
            if (!_timer.IsEnabled)
                _timer.Start();
        }
        else if (_timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    private void EnsureParticlesInitialized()
    {
        if (_starsInitialized && _snowInitialized)
            return;
        if (Bounds.Width > 10) _canvasW = Bounds.Width;
        if (Bounds.Height > 10) _canvasH = Bounds.Height;
        if (!_starsInitialized)
            InitStars(_canvasW, _canvasH);
        if (!_snowInitialized)
            InitSnow(_canvasW, _canvasH);
    }

    private void InitStars(double w, double h)
    {
        for (var i = 0; i < _stars.Length; i++)
        {
            _stars[i] = new StarParticle
            {
                X = _rng.NextDouble() * w,
                Y = _rng.NextDouble() * h,
                SpeedX = (_rng.NextDouble() - 0.5) * 0.15,
                SpeedY = -0.08 - _rng.NextDouble() * 0.25,
                BaseSize = 1.0 + _rng.NextDouble() * 2.0,
                BaseOpacity = 0.08 + _rng.NextDouble() * 0.20,
                BandIndex = _rng.Next(32),
                Phase = _rng.NextDouble() * Math.PI * 2,
                CurrentOpacity = 0.15,
                CurrentSize = 1.5,
            };
        }
        _starsInitialized = true;
    }

    private void InitSnow(double w, double h)
    {
        for (var i = 0; i < _snow.Length; i++)
            _snow[i] = CreateSnowFlake(i, w, h, randomY: true);
        Array.Clear(_gustFlakes);
        Array.Clear(_treeBurst);
        Array.Clear(_footprints);
        Array.Clear(_snowHoles);
        _isMeltingReset = false;
        _saturatedSeconds = 0;
        InitSnowGround(w);
        ResetDogPosition(w);
        _snowInitialized = true;
    }

    private (double MinX, double MaxX) GetDogBounds(double width)
    {
        var safeRight = Math.Max(0.0, RightSafeZoneWidth);
        var maxX = Math.Max(DogMinX + 24.0, width - safeRight - 18.0);
        return (DogMinX, maxX);
    }

    private void ResetDogPosition(double width)
    {
        var (minX, maxX) = GetDogBounds(width);
        _dogX = minX + _rng.NextDouble() * Math.Max(1.0, (maxX - minX) * 0.72);
        _dogDepthRatio = DogMinDepthRatio + _rng.NextDouble() * (DogMaxDepthRatio - DogMinDepthRatio);
        _dogTargetX = _dogX;
        _dogTargetDepthRatio = _dogDepthRatio;
        _dogHasExplicitTarget = false;
        _dogFacingRight = _rng.Next(2) == 0;
        _dogAction = SnowDogAction.Standing;
        _dogPostureGoal = IsTrackPlaying ? SnowDogAction.Running : SnowDogAction.Lying;
        _dogStateTimer = 0.65;
        _dogAnimFrame = 0;
        _dogRollStep = 0;
        _dogRunsSinceRoll = 0;
        _dogDistanceSincePrint = 0;
        _dogHopY = 0;
        _dogHopVel = 0;
        _dogInteractPhase = DogInteractPhase.None;
        _dogFallTriggersCrater = false;
        _dogFallVx = 0;
        _dogInteractElapsed = 0;
        _dogBuriedDepthPx = 0;
        _dogShakeOffsetX = 0;
        _dogHasSnowDust = false;
        _dogBuriedMidKickDone = false;
        _dogEmergeMidKickDone = false;
        _dogShakeEmitAccum = 0;
    }

    private double ComputeDogGroundY(double x, double depthRatio, double width, double height)
    {
        var localDepth = SampleSnowDepthAt(x, width);
        var topY = height - Math.Max(8.0, localDepth) + 2.0;
        var bottomY = height - 2.2;
        return topY + Math.Clamp(depthRatio, 0.0, 1.0) * Math.Max(2.0, bottomY - topY);
    }

    private void InitSnowGround(double w)
    {
        var width = Math.Max(100.0, w);
        for (var i = 0; i < SnowGroundSamples; i++)
        {
            var x = width * i / (SnowGroundSamples - 1);
            _snowDepth[i] = ComputeBottomRidgeHeight(x, width, RightSafeZoneWidth);
        }
    }

    private void ClampSnowGroundToCaps(double w)
    {
        var width = Math.Max(100.0, w);
        for (var i = 0; i < SnowGroundSamples; i++)
        {
            var x = width * i / (SnowGroundSamples - 1);
            var cap = ComputeSnowDepthCap(x, width, RightSafeZoneWidth);
            if (_snowDepth[i] > cap)
                _snowDepth[i] = cap;
        }
    }

    private SnowFlake CreateSnowFlake(int index, double w, double h, bool randomY)
    {
        // 三层景深：44% 远景 / 38% 中景 / 18% 近景软光晕
        var tier = index < 30 ? 0 : index < 56 ? 1 : 2;
        return tier switch
        {
            0 => new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w,
                Y = randomY ? _rng.NextDouble() * h : -3 - _rng.NextDouble() * 12,
                Radius = 0.8 + _rng.NextDouble() * 0.5,
                SpeedY = 0.28 + _rng.NextDouble() * 0.22,
                DriftX = 0.06 + _rng.NextDouble() * 0.08,
                SwayAmp = 0.12 + _rng.NextDouble() * 0.12,
                SwayFreq = 0.65 + _rng.NextDouble() * 0.55,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.26 + _rng.NextDouble() * 0.16,
                HasHalo = false,
            },
            1 => new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w,
                Y = randomY ? _rng.NextDouble() * h : -4 - _rng.NextDouble() * 14,
                Radius = 1.35 + _rng.NextDouble() * 0.70,
                SpeedY = 0.52 + _rng.NextDouble() * 0.36,
                DriftX = 0.12 + _rng.NextDouble() * 0.12,
                SwayAmp = 0.22 + _rng.NextDouble() * 0.18,
                SwayFreq = 0.85 + _rng.NextDouble() * 0.65,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.44 + _rng.NextDouble() * 0.24,
                HasHalo = false,
            },
            _ => new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w,
                Y = randomY ? _rng.NextDouble() * h : -6 - _rng.NextDouble() * 16,
                Radius = 2.2 + _rng.NextDouble() * 1.0,
                SpeedY = 0.90 + _rng.NextDouble() * 0.46,
                DriftX = 0.18 + _rng.NextDouble() * 0.16,
                SwayAmp = 0.32 + _rng.NextDouble() * 0.22,
                SwayFreq = 1.05 + _rng.NextDouble() * 0.65,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.66 + _rng.NextDouble() * 0.26,
                HasHalo = true,
                IsCrystal = true,
                Rotation = _rng.NextDouble() * Math.PI,
                SpinSpeed = (_rng.NextDouble() - 0.5) * 0.038,
            },
        };
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        StepFrame(0.033, w, h);
        InvalidateVisual();
    }

    internal void StepFrame(double dtSeconds, double width, double height)
    {
        RescaleParticlesIfNeeded(width, height);
        EnsureParticlesInitialized();

        var frameScale = Math.Clamp(dtSeconds / 0.033, 0.25, 2.5);
        _elapsedSeconds += dtSeconds;

        if (IsSnowMode)
            StepSnow(dtSeconds, frameScale, _canvasW, _canvasH);
        else
            StepStars(frameScale, _canvasW, _canvasH);
    }

    private void StepStars(double frameScale, double w, double h)
    {
        var time = _elapsedSeconds;
        for (var i = 0; i < _stars.Length; i++)
        {
            ref var star = ref _stars[i];
            var bandVal = star.BandIndex < _spectrum.Length ? _spectrum[star.BandIndex] : 0f;
            var pulse = 0.5 + 0.5 * Math.Sin(time * 1.5 + star.Phase);
            var targetOpacity = star.BaseOpacity + bandVal * 0.60 + pulse * 0.05;
            var targetSize = star.BaseSize + bandVal * 3.0;

            star.CurrentOpacity += (targetOpacity - star.CurrentOpacity) * 0.12;
            star.CurrentSize += (targetSize - star.CurrentSize) * 0.10;

            star.X += (star.SpeedX + bandVal * 0.30 * Math.Sin(time + star.Phase)) * frameScale;
            star.Y += star.SpeedY * frameScale;

            if (star.Y < -5) { star.Y = h + 5; star.X = _rng.NextDouble() * w; }
            if (star.X < -5) star.X = w + 5;
            if (star.X > w + 5) star.X = -5;
        }
    }

    private void StepSnow(double dtSeconds, double frameScale, double w, double h)
    {
        // 低频微风平滑包络（前 6 段），克制起伏不刺眼
        double bassSum = 0;
        var bassBins = Math.Min(6, _spectrum.Length);
        for (var i = 0; i < bassBins; i++)
            bassSum += Math.Clamp(_spectrum[i], 0f, 1f);
        var targetBass = bassBins > 0 ? bassSum / bassBins : 0;
        _smoothedBass += (targetBass - _smoothedBass) * 0.08;

        var gustFactor = 0.0;
        if (_gustRemainingSeconds > 0)
        {
            _gustRemainingSeconds = Math.Max(0, _gustRemainingSeconds - dtSeconds);
            gustFactor = Math.Min(1.0, _gustRemainingSeconds / 1.4);
        }

        var windX = _smoothedBass * 0.42 + gustFactor * 1.05;
        var speedBoost = 1.0 + _smoothedBass * 0.18 + gustFactor * 0.38;
        var time = _elapsedSeconds;

        for (var i = 0; i < _snow.Length; i++)
        {
            ref var flake = ref _snow[i];
            var sway = Math.Sin(time * flake.SwayFreq + flake.Phase) * flake.SwayAmp;
            flake.X += (flake.DriftX + sway + windX) * frameScale;
            flake.Y += flake.SpeedY * speedBoost * frameScale;
            if (flake.IsCrystal)
                flake.Rotation += flake.SpinSpeed * frameScale;

            var groundY = h - SampleSnowDepthAt(flake.X, w);
            if (flake.Y >= groundY)
            {
                // 每颗落地雪花按体积让落点附近积雪真实生长一点点
                DepositSnow(flake.X, w, 0.09 + flake.Radius * 0.06);
                flake.Y = -4 - _rng.NextDouble() * 12;
                flake.X = _rng.NextDouble() * w;
            }
            if (flake.X > w + 6) flake.X = -6;
            if (flake.X < -6) flake.X = w + 6;
        }

        for (var i = 0; i < _gustFlakes.Length; i++)
        {
            ref var flake = ref _gustFlakes[i];
            if (!flake.Active)
                continue;
            var sway = Math.Sin(time * flake.SwayFreq + flake.Phase) * flake.SwayAmp;
            flake.X += (flake.DriftX + sway + gustFactor * 0.85) * frameScale;
            flake.Y += flake.SpeedY * frameScale;
            if (flake.IsCrystal)
                flake.Rotation += flake.SpinSpeed * frameScale;

            var groundY = h - SampleSnowDepthAt(flake.X, w);
            if (flake.Y >= groundY || flake.X > w + 10)
            {
                if (flake.Y >= groundY)
                    DepositSnow(flake.X, w, 0.14 + flake.Radius * 0.06);

                if (_gustRemainingSeconds > 0.7)
                {
                    flake.Y = -4 - _rng.NextDouble() * 16;
                    flake.X = _rng.NextDouble() * w * 0.90;
                }
                else
                {
                    flake.Active = false;
                }
            }
        }

        // 树冠抖落雪粒抛物线推进：落回雪面直接增厚树周雪堆
        for (var i = 0; i < _treeBurst.Length; i++)
        {
            ref var p = ref _treeBurst[i];
            if (!p.Active)
                continue;

            p.X += p.Vx * frameScale;
            p.Y += p.Vy * frameScale;
            p.Vx *= Math.Pow(0.982, frameScale);
            p.Vy += 0.13 * frameScale;
            p.Age += frameScale;

            var groundY = h - SampleSnowDepthAt(p.X, w);
            if (p.Y >= groundY && p.Vy > 0)
            {
                DepositSnow(p.X, w, 0.16);
                p.Active = false;
                continue;
            }
            if (p.Age > p.MaxAge || p.X < -8 || p.X > w + 8)
                p.Active = false;
        }

        RelaxSnowGround(w);
        StepFootprints(dtSeconds);
        StepSnowHoles(dtSeconds);
        StepSnowRecovery(dtSeconds, w);
        StepSnowDog(dtSeconds, frameScale, w, h);
    }

    private void StepSnowRecovery(double dtSeconds, double width)
    {
        if (_isMeltingReset)
        {
            var maxDelta = 0.0;
            var factor = Math.Clamp(dtSeconds * 2.1, 0.02, 0.35);
            for (var i = 0; i < SnowGroundSamples; i++)
            {
                var x = width * i / (SnowGroundSamples - 1);
                var baseline = ComputeBottomRidgeHeight(x, width, RightSafeZoneWidth);
                var delta = _snowDepth[i] - baseline;
                if (Math.Abs(delta) > 0.05)
                {
                    _snowDepth[i] -= delta * factor;
                    maxDelta = Math.Max(maxDelta, Math.Abs(_snowDepth[i] - baseline));
                }
                else
                {
                    _snowDepth[i] = baseline;
                }
            }
            if (maxDelta <= 0.25 && ActiveSnowHoleCount == 0)
                _isMeltingReset = false;
            return;
        }

        // 长曲/单曲循环兜底：主区积雪接近饱和并保持一段时间后，自动柔和吹平回落再重新缓慢积雪
        var mainEnd = Math.Max(1, (int)(SnowGroundSamples * 0.72));
        double depthSum = 0;
        double capSum = 0;
        for (var i = 0; i < mainEnd; i++)
        {
            var x = width * i / (SnowGroundSamples - 1);
            depthSum += _snowDepth[i];
            capSum += ComputeSnowDepthCap(x, width, RightSafeZoneWidth);
        }

        if (capSum > 0 && depthSum / capSum >= 0.92)
        {
            _saturatedSeconds += dtSeconds;
            if (_saturatedSeconds >= SaturationResetDelaySeconds)
            {
                _saturatedSeconds = 0;
                _isMeltingReset = true;
            }
        }
        else
        {
            _saturatedSeconds = Math.Max(0, _saturatedSeconds - dtSeconds * 0.5);
        }
    }

    private void StepFootprints(double dtSeconds)
    {
        var ageRate = _isMeltingReset ? 16.0 : 1.0;
        for (var i = 0; i < _footprints.Length; i++)
        {
            ref var fp = ref _footprints[i];
            if (!fp.Active)
                continue;
            fp.Age += dtSeconds * ageRate;
            if (fp.Age >= fp.MaxAge)
                fp.Active = false;
        }
    }

    private void StepSnowHoles(double dtSeconds)
    {
        var ageRate = _isMeltingReset ? 24.0 : 1.0;
        for (var i = 0; i < _snowHoles.Length; i++)
        {
            ref var hole = ref _snowHoles[i];
            if (!hole.Active)
                continue;
            hole.Age += dtSeconds * ageRate;
            if (hole.Age >= hole.MaxAge)
                hole.Active = false;
        }
    }

    private void StepSnowDog(double dtSeconds, double frameScale, double width, double height)
    {
        var (minX, maxX) = GetDogBounds(width);
        if (_dogInteractPhase != DogInteractPhase.None)
        {
            StepDogInteraction(dtSeconds, frameScale, minX, maxX, width, height);
            PublishDogPose(width, height);
            return;
        }

        _dogX = Math.Clamp(_dogX, minX, maxX);
        _dogDepthRatio = Math.Clamp(_dogDepthRatio, DogMinDepthRatio, DogMaxDepthRatio);

        // 蹦跳物理（切品种/摇树触发）
        if (_dogHopY > 0 || _dogHopVel > 0)
        {
            _dogHopY += _dogHopVel * frameScale;
            _dogHopVel -= 0.42 * frameScale;
            if (_dogHopY <= 0)
            {
                _dogHopY = 0;
                _dogHopVel = 0;
            }
        }

        // 播放暂停时温柔引导小狗逐步 跑→站→坐→躺 歇息；重新播放后逐步 躺→坐→站→跑 起身或先打个滚
        if (!IsTrackPlaying)
        {
            _dogPostureGoal = SnowDogAction.Lying;
            if (_dogAction == SnowDogAction.Running)
            {
                _dogAction = SnowDogAction.Standing;
                _dogStateTimer = 0.7;
                _dogAnimFrame = 0;
            }
        }

        _dogStateTimer -= dtSeconds;

        switch (_dogAction)
        {
            case SnowDogAction.Running:
                StepDogRunning(dtSeconds, minX, maxX, width, height);
                break;

            case SnowDogAction.Standing:
                StepDogSimpleAnim(dtSeconds, 0.34);
                if (_dogStateTimer <= 0)
                {
                    if (_dogPostureGoal == SnowDogAction.Running && IsTrackPlaying)
                    {
                        BeginDogRun(minX, maxX);
                    }
                    else
                    {
                        // 连续过渡：站 → 坐
                        _dogAction = SnowDogAction.Sitting;
                        _dogAnimFrame = 0;
                        if (_dogPostureGoal == SnowDogAction.Sitting)
                        {
                            // 抵达「坐下」目标：安坐片刻后顺滑起身继续跑
                            _dogPostureGoal = SnowDogAction.Running;
                            _dogStateTimer = 1.8 + _rng.NextDouble() * 1.6;
                        }
                        else
                        {
                            // 途经坐姿去躺/打滚，停顿更轻快自然
                            _dogStateTimer = IsTrackPlaying ? 0.65 : 1.0;
                        }
                    }
                }
                break;

            case SnowDogAction.Sitting:
                StepDogSimpleAnim(dtSeconds, 0.40);
                if (_dogStateTimer <= 0)
                {
                    if (_dogPostureGoal == SnowDogAction.Running && IsTrackPlaying)
                    {
                        // 连续过渡：坐 → 站（下一拍再跑）
                        _dogAction = SnowDogAction.Standing;
                        _dogAnimFrame = 0;
                        _dogStateTimer = 0.45;
                    }
                    else
                    {
                        // 连续过渡：坐 → 躺
                        _dogAction = SnowDogAction.Lying;
                        _dogAnimFrame = 0;
                        if (_dogPostureGoal == SnowDogAction.Lying && IsTrackPlaying)
                        {
                            // 抵达「趴躺」目标：惬意休息后经由坐→站顺滑起身
                            _dogPostureGoal = SnowDogAction.Running;
                            _dogStateTimer = 1.8 + _rng.NextDouble() * 1.6;
                        }
                        else if (_dogPostureGoal == SnowDogAction.Rolling && IsTrackPlaying)
                        {
                            // 途经趴躺准备翻身打滚
                            _dogStateTimer = 0.75 + _rng.NextDouble() * 0.45;
                        }
                        else
                        {
                            _dogStateTimer = 2.5;
                        }
                    }
                }
                break;

            case SnowDogAction.Lying:
                StepDogSimpleAnim(dtSeconds, 0.52);
                if (_dogStateTimer <= 0)
                {
                    if (!IsTrackPlaying)
                    {
                        // 暂停态保持惬意趴在雪地里休息
                        _dogStateTimer = 2.5;
                    }
                    else if (_dogPostureGoal == SnowDogAction.Lying)
                    {
                        // 刚从暂停恢复播放：直接决定翻身打滚或顺滑起身（避免 躺→坐→躺 折返）
                        if (_rng.NextDouble() < 0.42)
                        {
                            _dogPostureGoal = SnowDogAction.Rolling;
                            _dogAction = SnowDogAction.Rolling;
                            _dogRollStep = 0;
                            _dogRunsSinceRoll = 0;
                            _dogAnimFrame = 0;
                            _dogAnimAccum = 0;
                            _dogStateTimer = 2.2;
                            StampSnowRollMark(_dogX, _dogDepthRatio, width, height);
                        }
                        else
                        {
                            _dogPostureGoal = SnowDogAction.Running;
                            _dogAction = SnowDogAction.Sitting;
                            _dogAnimFrame = 0;
                            _dogStateTimer = 0.55;
                        }
                    }
                    else if (_dogPostureGoal == SnowDogAction.Rolling)
                    {
                        // 连续过渡：躺 → 雪地翻身打滚（连续 6 拍：侧倾→仰躺A→仰躺B→仰躺A→仰躺B→回侧倾）
                        _dogAction = SnowDogAction.Rolling;
                        _dogRollStep = 0;
                        _dogRunsSinceRoll = 0;
                        _dogAnimFrame = 0;
                        _dogAnimAccum = 0;
                        _dogStateTimer = 2.2;
                        StampSnowRollMark(_dogX, _dogDepthRatio, width, height);
                    }
                    else
                    {
                        // 连续过渡：躺 → 坐（再逐步起身）
                        _dogAction = SnowDogAction.Sitting;
                        _dogAnimFrame = 0;
                        _dogStateTimer = 0.55;
                    }
                }
                break;

            case SnowDogAction.Rolling:
                StepDogRolling(dtSeconds, width, height);
                break;
        }

        PublishDogPose(width, height);
    }

    private void StepDogSimpleAnim(double dtSeconds, double interval)
    {
        _dogAnimAccum += dtSeconds;
        if (_dogAnimAccum >= interval)
        {
            _dogAnimAccum = 0;
            _dogAnimFrame ^= 1;
        }
    }

    private void StepDogRunning(double dtSeconds, double minX, double maxX, double width, double height)
    {
        // 在 2D 雪地平面（X 左右 + DepthRatio 上下坡）平滑斜向奔跑，单帧步长受限绝不瞬移
        var localSpanY = Math.Max(6.0, SampleSnowDepthAt(_dogX, width) - 4.0);
        var dx = _dogTargetX - _dogX;
        var dyPx = (_dogTargetDepthRatio - _dogDepthRatio) * localSpanY;
        var distPx = Math.Sqrt(dx * dx + dyPx * dyPx);

        var speedPxPerSec = 28.0 + _smoothedBass * 10.0;
        var maxStep = speedPxPerSec * dtSeconds;

        if (Math.Abs(dx) > 1.0)
            _dogFacingRight = dx > 0;

        if (distPx <= maxStep + 1.5 || _dogStateTimer <= 0)
        {
            if (distPx <= maxStep + 1.5)
            {
                _dogX = Math.Clamp(_dogTargetX, minX, maxX);
                _dogDepthRatio = Math.Clamp(_dogTargetDepthRatio, DogMinDepthRatio, DogMaxDepthRatio);
            }
            _dogHasExplicitTarget = false;
            _dogAction = SnowDogAction.Standing;
            _dogAnimFrame = 0;
            _dogStateTimer = 0.9 + _rng.NextDouble() * 1.1;

            // 决定接下来是继续撒欢、坐下歇会、躺着还是雪地打滚（全部经由站→坐→躺连续过渡，连续多次未打滚时保底来一次）
            if (_dogRunsSinceRoll >= 3)
            {
                _dogPostureGoal = SnowDogAction.Rolling;
            }
            else
            {
                var roll = _rng.NextDouble();
                _dogPostureGoal = roll switch
                {
                    < 0.30 => SnowDogAction.Running,
                    < 0.52 => SnowDogAction.Sitting,
                    < 0.70 => SnowDogAction.Lying,
                    _ => SnowDogAction.Rolling,
                };
            }
            if (_dogPostureGoal != SnowDogAction.Rolling)
                _dogRunsSinceRoll++;
            return;
        }

        var moveRatio = maxStep / distPx;
        _dogX = Math.Clamp(_dogX + dx * moveRatio, minX, maxX);
        _dogDepthRatio = Math.Clamp(_dogDepthRatio + (_dogTargetDepthRatio - _dogDepthRatio) * moveRatio, DogMinDepthRatio, DogMaxDepthRatio);

        _dogDistanceSincePrint += maxStep;
        if (_dogDistanceSincePrint >= 12.0)
        {
            _dogDistanceSincePrint = 0;
            LeaveDogFootprint(_dogX, _dogDepthRatio, width, height);
        }

        StepDogSimpleAnim(dtSeconds, 0.14);
    }

    private void StepDogRolling(double dtSeconds, double width, double height)
    {
        // 连续 6 拍打滚序列：0(侧倾) → 1(四脚朝天A) → 2(四脚朝天B) → 1(A) → 2(B) → 3(侧倾回正) → 回到 Lying
        ReadOnlySpan<int> rollFrames = [0, 1, 2, 1, 2, 3];
        _dogAnimAccum += dtSeconds;
        if (_dogAnimAccum >= 0.30)
        {
            _dogAnimAccum = 0;
            _dogRollStep++;
            if (_dogRollStep >= rollFrames.Length)
            {
                // 打滚结束：先落回趴躺缓一口气，再经由坐→站顺滑起身跑动
                _dogAction = SnowDogAction.Lying;
                _dogPostureGoal = SnowDogAction.Running;
                _dogAnimFrame = 0;
                _dogStateTimer = 0.75;
                return;
            }
            _dogAnimFrame = rollFrames[_dogRollStep];
            if (_dogAnimFrame is 1 or 2)
            {
                // 每次四脚朝天扭动都在雪地里扬起一簇蓬松碎雪
                var gy = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);
                SpawnPawSnowKick(_dogX, gy, count: 4, speedScale: 1.05);
            }
        }
    }

    private void BeginDogRun(double minX, double maxX)
    {
        if (!_dogHasExplicitTarget)
        {
            var span = Math.Max(24.0, maxX - minX);
            var candidateX = minX + _rng.NextDouble() * span;
            if (Math.Abs(candidateX - _dogX) < Math.Min(65.0, span * 0.30))
                candidateX = _dogX > (minX + maxX) * 0.5 ? minX + span * 0.22 : maxX - span * 0.22;
            _dogTargetX = Math.Clamp(candidateX, minX, maxX);

            // 上下纵深也随机变化（偏向与当前深浅拉开距离，呈现明显的 2D 斜向跑动）
            var candidateDepth = DogMinDepthRatio + _rng.NextDouble() * (DogMaxDepthRatio - DogMinDepthRatio);
            if (Math.Abs(candidateDepth - _dogDepthRatio) < 0.22)
                candidateDepth = _dogDepthRatio > 0.5 ? DogMinDepthRatio + 0.08 : DogMaxDepthRatio - 0.08;
            _dogTargetDepthRatio = Math.Clamp(candidateDepth, DogMinDepthRatio, DogMaxDepthRatio);
        }

        _dogHasExplicitTarget = false;
        _dogFacingRight = _dogTargetX >= _dogX;
        _dogAction = SnowDogAction.Running;
        _dogAnimFrame = 0;
        _dogStateTimer = 2.8 + _rng.NextDouble() * 2.8;
    }

    private void LeaveDogFootprint(double dogX, double depthRatio, double width, double height)
    {
        var pawX = dogX + (_dogFacingRight ? -4.5 : 4.5);
        var slot = AcquireFootprintSlot();
        _dogNextLeftStep = !_dogNextLeftStep;
        var jitterDepth = Math.Clamp(depthRatio + (_dogNextLeftStep ? -0.05 : 0.05), 0.10, 0.94);

        _footprints[slot] = new SnowFootprint
        {
            Active = true,
            X = Math.Clamp(pawX, 12.0, Math.Max(12.0, width - 12.0)),
            DepthRatio = jitterDepth,
            IsRollMark = false,
            Age = 0,
            MaxAge = 34.0,
        };

        // 真实踩雪微压痕 + 后脚跟溅起两颗细碎雪粒
        IndentSnow(pawX, width, 0.24);
        var groundY = ComputeDogGroundY(pawX, jitterDepth, width, height);
        SpawnPawSnowKick(pawX, groundY, count: 2, speedScale: 0.72);
    }

    private void StampSnowRollMark(double dogX, double depthRatio, double width, double height)
    {
        var slot = AcquireFootprintSlot();
        _footprints[slot] = new SnowFootprint
        {
            Active = true,
            X = Math.Clamp(dogX, 16.0, Math.Max(16.0, width - 16.0)),
            DepthRatio = Math.Clamp(depthRatio, 0.14, 0.90),
            IsRollMark = true,
            Age = 0,
            MaxAge = 38.0,
        };
        IndentSnow(dogX, width, 0.45);
        var groundY = ComputeDogGroundY(dogX, depthRatio, width, height);
        SpawnPawSnowKick(dogX, groundY, count: 5, speedScale: 1.15);
    }

    private int AcquireFootprintSlot()
    {
        var oldestIdx = 0;
        var oldestAge = -1.0;
        for (var i = 0; i < _footprints.Length; i++)
        {
            if (!_footprints[i].Active)
                return i;
            if (_footprints[i].Age > oldestAge)
            {
                oldestAge = _footprints[i].Age;
                oldestIdx = i;
            }
        }
        return oldestIdx;
    }

    private void IndentSnow(double x, double width, double amount)
    {
        if (width <= 1)
            return;
        var idx = (int)Math.Round(Math.Clamp(x / width, 0.0, 1.0) * (SnowGroundSamples - 1));
        for (var d = -1; d <= 1; d++)
        {
            var i = idx + d;
            if (i < 0 || i >= SnowGroundSamples)
                continue;
            var factor = d == 0 ? 1.0 : 0.45;
            _snowDepth[i] = Math.Max(2.2, _snowDepth[i] - amount * factor);
        }
    }

    private void SpawnPawSnowKick(double x, double y, int count, double speedScale)
    {
        var dirBack = _dogFacingRight ? -1.0 : 1.0;
        for (var k = 0; k < count; k++)
        {
            var slot = -1;
            for (var i = 0; i < _treeBurst.Length; i++)
            {
                if (!_treeBurst[i].Active)
                {
                    slot = i;
                    break;
                }
            }
            if (slot < 0)
                return;

            _treeBurst[slot] = new TreeBurstParticle
            {
                Active = true,
                X = x + (_rng.NextDouble() - 0.5) * 4.0,
                Y = y - 1.0,
                Vx = (dirBack * (0.45 + _rng.NextDouble() * 0.95) + (_rng.NextDouble() - 0.5) * 0.5) * speedScale,
                Vy = -(1.1 + _rng.NextDouble() * 1.3) * speedScale,
                Radius = 0.9 + _rng.NextDouble() * 0.85,
                BaseOpacity = 0.72 + _rng.NextDouble() * 0.24,
                Age = 0,
                MaxAge = 18 + _rng.Next(12),
                HasHalo = false,
            };
        }
    }

    private void StepDogInteraction(
        double dtSeconds,
        double frameScale,
        double minX,
        double maxX,
        double width,
        double height)
    {
        _dogInteractElapsed += dtSeconds;

        switch (_dogInteractPhase)
        {
            case DogInteractPhase.Dragged:
                _dogAction = SnowDogAction.Held;
                _dogBuriedDepthPx = 0;
                _dogShakeOffsetX = 0;
                StepDogSimpleAnim(dtSeconds, 0.16);
                break;

            case DogInteractPhase.Falling:
            {
                _dogAction = SnowDogAction.Falling;
                StepDogSimpleAnim(dtSeconds, 0.11);

                if (Math.Abs(_dogFallVx) > 0.01)
                {
                    var nextX = _dogX + _dogFallVx * frameScale;
                    if ((_dogFallVx > 0 && nextX >= _dogFallTargetX) || (_dogFallVx < 0 && nextX <= _dogFallTargetX))
                    {
                        _dogX = _dogFallTargetX;
                        _dogFallVx = 0;
                    }
                    else
                    {
                        _dogX = nextX;
                    }
                }

                _dogHopVel = Math.Max(-14.0, _dogHopVel - 0.72 * frameScale);
                _dogHopY += _dogHopVel * frameScale;

                if (_dogHopY <= 0)
                {
                    _dogHopY = 0;
                    _dogHopVel = 0;
                    _dogFallVx = 0;
                    _dogX = Math.Clamp(_dogX, minX, maxX);
                    var groundY = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);

                    if (!_dogFallTriggersCrater)
                    {
                        IndentSnow(_dogX, width, 0.35);
                        SpawnPawSnowKick(_dogX, groundY, count: 5, speedScale: 0.95);
                        FinishDogInteractionToStanding();
                    }
                    else
                    {
                        CarveSnowCrater(_dogX, width);
                        AddSnowHole(_dogX, _dogDepthRatio, width);
                        // 砸坑后雪深下凹，重新采样以对齐洞口位置
                        var craterY = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);
                        SpawnCraterSplash(_dogX, craterY, count: 22);

                        _dogBuriedVariant = ForcedBuriedVariant
                            ?? (_rng.Next(2) == 0 ? SnowDogBuriedVariant.TailUp : SnowDogBuriedVariant.HeadPeek);
                        _dogShakeOrder = ForcedShakeOrder
                            ?? (_rng.Next(2) == 0 ? SnowDogShakeOrder.ShakeInHoleThenJump : SnowDogShakeOrder.JumpOutThenShake);

                        _dogInteractPhase = DogInteractPhase.Buried;
                        _dogAction = _dogBuriedVariant == SnowDogBuriedVariant.TailUp
                            ? SnowDogAction.BuriedTailUp
                            : SnowDogAction.BuriedHeadPeek;
                        _dogInteractElapsed = 0;
                        _dogAnimFrame = 0;
                        _dogAnimAccum = 0;
                        _dogBuriedDepthPx = 2.2;
                        _dogShakeOffsetX = 0;
                        _dogHasSnowDust = true;
                        _dogBuriedMidKickDone = false;
                        _dogEmergeMidKickDone = false;
                    }
                }
                break;
            }

            case DogInteractPhase.Buried:
            {
                _dogAction = _dogBuriedVariant == SnowDogBuriedVariant.TailUp
                    ? SnowDogAction.BuriedTailUp
                    : SnowDogAction.BuriedHeadPeek;
                StepDogSimpleAnim(dtSeconds, 0.17);
                _dogBuriedDepthPx = 2.2;
                _dogShakeOffsetX = Math.Sin(_dogInteractElapsed * 18.0) * 0.65;

                if (!_dogBuriedMidKickDone && _dogInteractElapsed >= 0.34)
                {
                    _dogBuriedMidKickDone = true;
                    var gy = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);
                    SpawnShakeSnowSpray(_dogX, gy - 4.0, count: 4, speedScale: 0.78);
                }

                if (_dogInteractElapsed >= 0.72)
                {
                    // 在雪洞里转身准备钻出
                    if (_dogBuriedVariant == SnowDogBuriedVariant.TailUp)
                        _dogFacingRight = !_dogFacingRight;
                    _dogInteractPhase = DogInteractPhase.Emerging;
                    _dogAction = SnowDogAction.Emerging;
                    _dogInteractElapsed = 0;
                    _dogAnimFrame = 0;
                    _dogAnimAccum = 0;
                    _dogBuriedDepthPx = 7.4;
                    _dogHasSnowDust = true;
                    _dogEmergeMidKickDone = false;
                }
                break;
            }

            case DogInteractPhase.Emerging:
            {
                const double emergeDuration = 0.56;
                var progress = Math.Clamp(_dogInteractElapsed / emergeDuration, 0.0, 1.0);
                _dogAction = SnowDogAction.Emerging;
                StepDogSimpleAnim(dtSeconds, 0.14);
                _dogBuriedDepthPx = 7.4 * (1.0 - progress);
                _dogShakeOffsetX = Math.Sin(progress * Math.PI * 3.0) * 1.05 * (1.0 - progress * 0.45);
                _dogHasSnowDust = true;

                if (!_dogEmergeMidKickDone && progress >= 0.48)
                {
                    _dogEmergeMidKickDone = true;
                    var gy = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);
                    SpawnShakeSnowSpray(_dogX, gy - 5.0, count: 4, speedScale: 0.85);
                }

                if (_dogInteractElapsed >= emergeDuration)
                {
                    _dogBuriedDepthPx = 0;
                    _dogShakeOffsetX = 0;
                    if (_dogShakeOrder == SnowDogShakeOrder.ShakeInHoleThenJump)
                    {
                        BeginDogShakingPhase(DogInteractPhase.ShakingInHole);
                    }
                    else
                    {
                        BeginDogPopOutPhase(minX, maxX, width, height);
                    }
                }
                break;
            }

            case DogInteractPhase.ShakingInHole:
            {
                const double shakeDuration = 0.68;
                StepDogShakingVisuals(dtSeconds, width, height, buriedDepthPx: 1.0, shakeAmplitude: 1.85);
                if (_dogInteractElapsed >= shakeDuration)
                {
                    _dogHasSnowDust = false;
                    _dogShakeOffsetX = 0;
                    _dogBuriedDepthPx = 0;
                    BeginDogPopOutPhase(minX, maxX, width, height);
                }
                break;
            }

            case DogInteractPhase.PoppingOut:
            {
                const double popDuration = 0.44;
                var t = Math.Clamp(_dogInteractElapsed / popDuration, 0.0, 1.0);
                _dogAction = SnowDogAction.Running;
                _dogAnimFrame = 0;
                _dogBuriedDepthPx = 0;
                _dogShakeOffsetX = 0;
                _dogX = Math.Clamp(_dogPopStartX + (_dogPopTargetX - _dogPopStartX) * t, minX, maxX);
                _dogDepthRatio = Math.Clamp(_dogPopStartDepth + (_dogPopTargetDepth - _dogPopStartDepth) * t, DogMinDepthRatio, DogMaxDepthRatio);
                _dogHopY = Math.Sin(t * Math.PI) * 16.0;

                if (t >= 1.0)
                {
                    _dogHopY = 0;
                    _dogHopVel = 0;
                    var landY = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);
                    SpawnPawSnowKick(_dogX, landY, count: 5, speedScale: 1.05);
                    LeaveDogFootprint(_dogX, _dogDepthRatio, width, height);

                    if (_dogShakeOrder == SnowDogShakeOrder.JumpOutThenShake)
                    {
                        BeginDogShakingPhase(DogInteractPhase.ShakingAfterJump);
                    }
                    else
                    {
                        FinishDogInteractionToStanding();
                    }
                }
                break;
            }

            case DogInteractPhase.ShakingAfterJump:
            {
                const double shakeDuration = 0.68;
                StepDogShakingVisuals(dtSeconds, width, height, buriedDepthPx: 0.0, shakeAmplitude: 1.95);
                if (_dogInteractElapsed >= shakeDuration)
                {
                    _dogHasSnowDust = false;
                    _dogShakeOffsetX = 0;
                    FinishDogInteractionToStanding();
                }
                break;
            }
        }
    }

    private void BeginDogShakingPhase(DogInteractPhase phase)
    {
        _dogInteractPhase = phase;
        _dogAction = SnowDogAction.Shaking;
        _dogInteractElapsed = 0;
        _dogAnimFrame = 0;
        _dogAnimAccum = 0;
        _dogShakeEmitAccum = 0;
        _dogHasSnowDust = true;
    }

    private void StepDogShakingVisuals(double dtSeconds, double width, double height, double buriedDepthPx, double shakeAmplitude)
    {
        _dogAction = SnowDogAction.Shaking;
        _dogBuriedDepthPx = buriedDepthPx;
        _dogShakeOffsetX = Math.Sin(_dogInteractElapsed * 44.0) * shakeAmplitude;

        _dogAnimAccum += dtSeconds;
        if (_dogAnimAccum >= 0.075)
        {
            _dogAnimAccum = 0;
            _dogAnimFrame = (_dogAnimFrame + 1) % 3;
        }

        if (_dogInteractElapsed >= 0.42)
            _dogHasSnowDust = false;

        _dogShakeEmitAccum += dtSeconds;
        if (_dogInteractElapsed < 0.48 && _dogShakeEmitAccum >= 0.11)
        {
            _dogShakeEmitAccum = 0;
            var gy = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);
            SpawnShakeSnowSpray(_dogX, gy - 7.5, count: 4, speedScale: 1.15);
        }
    }

    private void BeginDogPopOutPhase(double minX, double maxX, double width, double height)
    {
        _dogInteractPhase = DogInteractPhase.PoppingOut;
        _dogAction = SnowDogAction.Running;
        _dogInteractElapsed = 0;
        _dogAnimFrame = 0;
        _dogAnimAccum = 0;
        _dogBuriedDepthPx = 0;
        _dogShakeOffsetX = 0;

        _dogPopStartX = Math.Clamp(_dogX, minX, maxX);
        _dogPopStartDepth = Math.Clamp(_dogDepthRatio, DogMinDepthRatio, DogMaxDepthRatio);

        // 优先往更宽敞的一侧纵身跳出雪坑，确保与洞口明显拉开距离且不越界
        var spaceRight = maxX - _dogPopStartX;
        var spaceLeft = _dogPopStartX - minX;
        var jumpDir = spaceRight >= 28.0 && spaceLeft >= 28.0
            ? (_dogFacingRight ? 1.0 : -1.0)
            : (spaceRight >= spaceLeft ? 1.0 : -1.0);
        var jumpDist = 18.0 + _rng.NextDouble() * 8.0;
        _dogPopTargetX = Math.Clamp(_dogPopStartX + jumpDir * jumpDist, minX, maxX);
        _dogPopTargetDepth = Math.Clamp(
            _dogPopStartDepth + (_dogPopStartDepth > 0.55 ? -0.14 : 0.14),
            DogMinDepthRatio,
            DogMaxDepthRatio);
        _dogFacingRight = _dogPopTargetX >= _dogPopStartX;

        var gy = ComputeDogGroundY(_dogPopStartX, _dogPopStartDepth, width, height);
        SpawnPawSnowKick(_dogPopStartX, gy, count: 5, speedScale: 1.15);
    }

    private void FinishDogInteractionToStanding()
    {
        _dogInteractPhase = DogInteractPhase.None;
        _dogAction = SnowDogAction.Standing;
        _dogPostureGoal = IsTrackPlaying ? SnowDogAction.Running : SnowDogAction.Lying;
        _dogStateTimer = IsTrackPlaying ? 0.85 : 1.1;
        _dogAnimFrame = 0;
        _dogAnimAccum = 0;
        _dogInteractElapsed = 0;
        _dogBuriedDepthPx = 0;
        _dogShakeOffsetX = 0;
        _dogHasSnowDust = false;
        _dogHopY = 0;
        _dogHopVel = 0;
        _dogFallVx = 0;
        _dogDistanceSincePrint = 0;
    }

    private void CarveSnowCrater(double x, double width)
    {
        if (width <= 1)
            return;
        var center = (int)Math.Round(Math.Clamp(x / width, 0.0, 1.0) * (SnowGroundSamples - 1));
        for (var d = -5; d <= 5; d++)
        {
            var idx = center + d;
            if (idx < 0 || idx >= SnowGroundSamples)
                continue;

            var absD = Math.Abs(d);
            if (absD <= 2)
            {
                // 砸出明显的凹坑中心
                var dent = absD switch
                {
                    0 => 7.2,
                    1 => 5.4,
                    _ => 2.6,
                };
                _snowDepth[idx] = Math.Max(2.4, _snowDepth[idx] - dent);
            }
            else
            {
                // 洞口两侧堆起被砸飞挤开的隆起雪沿
                var sampleX = width * idx / (SnowGroundSamples - 1);
                var cap = ComputeSnowDepthCap(sampleX, width, RightSafeZoneWidth);
                var rim = absD == 3 ? 2.4 : absD == 4 ? 1.5 : 0.7;
                _snowDepth[idx] = Math.Min(cap, _snowDepth[idx] + rim);
            }
        }
    }

    private void AddSnowHole(double x, double depthRatio, double width)
    {
        var slot = AcquireSnowHoleSlot();
        _snowHoles[slot] = new SnowHole
        {
            Active = true,
            X = Math.Clamp(x, 18.0, Math.Max(18.0, width - 18.0)),
            DepthRatio = Math.Clamp(depthRatio, DogMinDepthRatio, DogMaxDepthRatio),
            RadiusX = 10.6 + _rng.NextDouble() * 1.8,
            RadiusY = 3.9 + _rng.NextDouble() * 0.7,
            Age = 0,
            MaxAge = 42.0,
        };
    }

    private int AcquireSnowHoleSlot()
    {
        var oldestIdx = 0;
        var oldestAge = -1.0;
        for (var i = 0; i < _snowHoles.Length; i++)
        {
            if (!_snowHoles[i].Active)
                return i;
            if (_snowHoles[i].Age > oldestAge)
            {
                oldestAge = _snowHoles[i].Age;
                oldestIdx = i;
            }
        }
        return oldestIdx;
    }

    private void SpawnCraterSplash(double x, double y, int count)
    {
        var spawned = 0;
        for (var i = 0; i < _treeBurst.Length && spawned < count; i++)
        {
            if (_treeBurst[i].Active)
                continue;
            _treeBurst[i] = CreateCraterSplashParticle(x, y);
            spawned++;
        }
        for (var i = 0; spawned < count && i < _treeBurst.Length; i++)
        {
            _treeBurst[i] = CreateCraterSplashParticle(x, y);
            spawned++;
        }
    }

    private TreeBurstParticle CreateCraterSplashParticle(double x, double y)
    {
        // 从洞口向左右和斜上方呈大扇形炸开蓬松雪团
        var angle = -Math.PI * (0.10 + _rng.NextDouble() * 0.80);
        var speed = 1.8 + _rng.NextDouble() * 3.1;
        return new TreeBurstParticle
        {
            Active = true,
            X = x + (_rng.NextDouble() - 0.5) * 14.0,
            Y = y - 1.5 - _rng.NextDouble() * 4.0,
            Vx = Math.Cos(angle) * speed,
            Vy = Math.Sin(angle) * speed - 0.8,
            Radius = 1.2 + _rng.NextDouble() * 1.65,
            BaseOpacity = 0.78 + _rng.NextDouble() * 0.20,
            Age = 0,
            MaxAge = 28 + _rng.Next(20),
            HasHalo = _rng.Next(3) == 0,
        };
    }

    private void SpawnShakeSnowSpray(double x, double y, int count, double speedScale)
    {
        for (var k = 0; k < count; k++)
        {
            var slot = -1;
            for (var i = 0; i < _treeBurst.Length; i++)
            {
                if (!_treeBurst[i].Active)
                {
                    slot = i;
                    break;
                }
            }
            if (slot < 0)
                return;

            var side = (k & 1) == 0 ? -1.0 : 1.0;
            _treeBurst[slot] = new TreeBurstParticle
            {
                Active = true,
                X = x + (_rng.NextDouble() - 0.5) * 10.0,
                Y = y + (_rng.NextDouble() - 0.5) * 5.0,
                Vx = side * (1.2 + _rng.NextDouble() * 1.9) * speedScale,
                Vy = -(0.85 + _rng.NextDouble() * 1.55) * speedScale,
                Radius = 0.95 + _rng.NextDouble() * 0.95,
                BaseOpacity = 0.78 + _rng.NextDouble() * 0.20,
                Age = 0,
                MaxAge = 18 + _rng.Next(12),
                HasHalo = false,
            };
        }
    }

    private void PublishDogPose()
    {
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        PublishDogPose(w, h);
    }

    private void PublishDogPose(double width, double height)
    {
        if (DogPoseUpdated == null)
            return;
        var groundY = ComputeDogGroundY(_dogX, _dogDepthRatio, width, height);
        DogPoseUpdated.Invoke(new SnowDogPose(
            _dogX,
            groundY,
            _dogFacingRight,
            _dogAction,
            _dogAnimFrame,
            _dogHopY,
            _dogBuriedDepthPx,
            _dogShakeOffsetX,
            _dogHasSnowDust));
    }

    private void DepositSnow(double x, double width, double amount)
    {
        if (width <= 1 || amount <= 0 || _isMeltingReset)
            return;
        var norm = Math.Clamp(x / width, 0.0, 1.0);
        var center = (int)Math.Round(norm * (SnowGroundSamples - 1));

        // 高斯扩散核（半径 3 格）模拟蓬松雪丘自然隆起，绝不形成锯齿尖刺
        for (var d = -3; d <= 3; d++)
        {
            var idx = center + d;
            if (idx < 0 || idx >= SnowGroundSamples)
                continue;
            var weight = d switch
            {
                0 => 1.0,
                -1 or 1 => 0.72,
                -2 or 2 => 0.36,
                _ => 0.14,
            };
            var sampleX = width * idx / (SnowGroundSamples - 1);
            var baseline = ComputeBottomRidgeHeight(sampleX, width, RightSafeZoneWidth);
            var cap = ComputeSnowDepthCap(sampleX, width, RightSafeZoneWidth);
            // 按可生长区间归一化余量：新雪阶段保持鲜明生长，接近封顶时柔和趋平
            var headroom = Math.Clamp((cap - _snowDepth[idx]) / Math.Max(1.0, cap - baseline), 0.0, 1.0);
            _snowDepth[idx] = Math.Min(cap, _snowDepth[idx] + amount * weight * (0.25 + 0.75 * headroom));
        }
    }

    private void RelaxSnowGround(double width)
    {
        // 每帧极轻微安息角平滑扩散，使积雪始终维持自然蓬松的柔美雪坡曲线
        _snowDepthScratch[0] = _snowDepth[0];
        _snowDepthScratch[SnowGroundSamples - 1] = _snowDepth[SnowGroundSamples - 1];
        for (var i = 1; i < SnowGroundSamples - 1; i++)
        {
            var avg = 0.25 * _snowDepth[i - 1] + 0.50 * _snowDepth[i] + 0.25 * _snowDepth[i + 1];
            var sampleX = width * i / (SnowGroundSamples - 1);
            var cap = ComputeSnowDepthCap(sampleX, width, RightSafeZoneWidth);
            _snowDepthScratch[i] = Math.Min(cap, _snowDepth[i] + (avg - _snowDepth[i]) * 0.06);
        }
        Array.Copy(_snowDepthScratch, _snowDepth, SnowGroundSamples);
    }

    private double SampleSnowDepthAt(double x, double width)
    {
        if (width <= 1)
            return 4.0;
        var pos = Math.Clamp(x / width, 0.0, 1.0) * (SnowGroundSamples - 1);
        var lo = (int)Math.Floor(pos);
        var hi = Math.Min(SnowGroundSamples - 1, lo + 1);
        var frac = pos - lo;
        return _snowDepth[lo] + (_snowDepth[hi] - _snowDepth[lo]) * frac;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 2 || h <= 2)
            return;

        RescaleParticlesIfNeeded(w, h);
        EnsureParticlesInitialized();
        EnsureBrushes();

        if (IsSnowMode)
        {
            RenderSnow(context, w, h);
            RenderBottomSnowRidge(context, w, h);
            RenderSnowHoles(context, w, h);
            RenderFootprints(context, w, h);
        }
        else
        {
            RenderStars(context);
        }
    }

    private void RenderStars(DrawingContext context)
    {
        for (var i = 0; i < _stars.Length; i++)
        {
            ref readonly var star = ref _stars[i];
            var r = Math.Max(0.4, star.CurrentSize * 0.5);
            var brush = PickBrush(star.CurrentOpacity);
            if (brush != null)
                context.DrawEllipse(brush, null, new Point(star.X + r, star.Y + r), r, r);
        }
    }

    private void RenderSnow(DrawingContext context, double w, double h)
    {
        DrawSnowArray(context, _snow, w, h);
        DrawSnowArray(context, _gustFlakes, w, h);
        DrawTreeBurst(context, w, h);
    }

    private void DrawSnowArray(DrawingContext context, SnowFlake[] array, double w, double h)
    {
        for (var i = 0; i < array.Length; i++)
        {
            ref readonly var flake = ref array[i];
            if (!flake.Active || flake.Y < -8 || flake.Y > h + 4 || flake.X < -8 || flake.X > w + 8)
                continue;

            var groundY = h - SampleSnowDepthAt(flake.X, w);
            var bottomFade = flake.Y > groundY - 10 ? Math.Clamp((groundY - flake.Y + 4.0) / 14.0, 0.0, 1.0) : 1.0;
            var opacity = flake.BaseOpacity * bottomFade;
            var center = new Point(flake.X, flake.Y);

            if (flake.HasHalo && _snowHaloBrush != null && opacity > 0.25)
                context.DrawEllipse(_snowHaloBrush, null, center, flake.Radius * 1.9, flake.Radius * 1.9);

            if (flake.IsCrystal)
            {
                var pen = PickCrystalPen(opacity);
                if (pen != null)
                    DrawCrystalFlake(context, pen, center, flake.Radius * 1.55, flake.Rotation);
            }
            else
            {
                var brush = PickBrush(opacity);
                if (brush != null)
                    context.DrawEllipse(brush, null, center, flake.Radius, flake.Radius);
            }
        }
    }

    private static void DrawCrystalFlake(DrawingContext context, Pen pen, Point center, double armLen, double rotation)
    {
        // 三条 60° 交叉主轴 + 六个极简冰晶分叉，前景缓转呈现精致雪花结晶
        for (var k = 0; k < 3; k++)
        {
            var angle = rotation + k * (Math.PI / 3.0);
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            var p1 = new Point(center.X - cos * armLen, center.Y - sin * armLen);
            var p2 = new Point(center.X + cos * armLen, center.Y + sin * armLen);
            context.DrawLine(pen, p1, p2);

            // 仅在较大晶粒上画极小短叉保持清晰不糊
            if (armLen >= 3.4)
            {
                var branchDist = armLen * 0.56;
                var branchLen = armLen * 0.34;
                for (var dir = -1; dir <= 1; dir += 2)
                {
                    var bx = center.X + dir * cos * branchDist;
                    var by = center.Y + dir * sin * branchDist;
                    var bOrigin = new Point(bx, by);
                    var aLeft = angle + (dir > 0 ? 0.65 : Math.PI + 0.65);
                    var aRight = angle + (dir > 0 ? -0.65 : Math.PI - 0.65);
                    context.DrawLine(pen, bOrigin, new Point(bx + Math.Cos(aLeft) * branchLen, by + Math.Sin(aLeft) * branchLen));
                    context.DrawLine(pen, bOrigin, new Point(bx + Math.Cos(aRight) * branchLen, by + Math.Sin(aRight) * branchLen));
                }
            }
        }
    }

    private void DrawTreeBurst(DrawingContext context, double w, double h)
    {
        for (var i = 0; i < _treeBurst.Length; i++)
        {
            ref readonly var p = ref _treeBurst[i];
            if (!p.Active || p.X < -8 || p.X > w + 8 || p.Y < -8 || p.Y > h + 4)
                continue;

            var lifeFade = Math.Clamp(1.0 - p.Age / p.MaxAge, 0.0, 1.0);
            var opacity = p.BaseOpacity * lifeFade;
            var center = new Point(p.X, p.Y);

            if (p.HasHalo && _snowHaloBrush != null && opacity > 0.25)
                context.DrawEllipse(_snowHaloBrush, null, center, p.Radius * 2.0, p.Radius * 2.0);

            var brush = PickBrush(opacity);
            if (brush != null)
                context.DrawEllipse(brush, null, center, p.Radius, p.Radius);
        }
    }

    private void RenderBottomSnowRidge(DrawingContext context, double w, double h)
    {
        if (_snowRidgeFillBrush == null)
            return;

        // 1. 远景淡雾雪坡（略高且相位错开，营造有景深的冬夜雪丘而非扁平直线）
        if (_snowBackHillBrush != null)
        {
            var backGeo = new StreamGeometry();
            using (var ctx = backGeo.Open())
            {
                ctx.BeginFigure(new Point(0, h), isFilled: true);
                ctx.LineTo(new Point(0, h - ComputeBackHillHeight(0, w)));
                for (var i = 1; i < SnowGroundSamples; i++)
                {
                    var prevX = w * (i - 1) / (SnowGroundSamples - 1);
                    var prevY = h - ComputeBackHillHeight(prevX, w);
                    var currX = w * i / (SnowGroundSamples - 1);
                    var currY = h - ComputeBackHillHeight(currX, w);
                    ctx.QuadraticBezierTo(
                        new Point(prevX, prevY),
                        new Point((prevX + currX) * 0.5, (prevY + currY) * 0.5));
                }
                ctx.LineTo(new Point(w, h - ComputeBackHillHeight(w, w)));
                ctx.LineTo(new Point(w, h));
                ctx.EndFigure(isClosed: true);
            }
            context.DrawGeometry(_snowBackHillBrush, null, backGeo);
        }

        // 2. 前景真实动态积雪层（随飘雪落点平滑增厚）
        var fillGeometry = new StreamGeometry();
        using (var ctx = fillGeometry.Open())
        {
            ctx.BeginFigure(new Point(0, h), isFilled: true);
            ctx.LineTo(new Point(0, h - _snowDepth[0]));
            for (var i = 1; i < SnowGroundSamples; i++)
            {
                var prevX = w * (i - 1) / (SnowGroundSamples - 1);
                var prevY = h - _snowDepth[i - 1];
                var currX = w * i / (SnowGroundSamples - 1);
                var currY = h - _snowDepth[i];
                ctx.QuadraticBezierTo(
                    new Point(prevX, prevY),
                    new Point((prevX + currX) * 0.5, (prevY + currY) * 0.5));
            }
            ctx.LineTo(new Point(w, h - _snowDepth[SnowGroundSamples - 1]));
            ctx.LineTo(new Point(w, h));
            ctx.EndFigure(isClosed: true);
        }
        context.DrawGeometry(_snowRidgeFillBrush, null, fillGeometry);

        // 3. 仅沿上缘雪脊描柔光高光边，不在底边与两侧画多余硬线
        if (_snowRidgeEdgePen != null)
        {
            var crestGeometry = new StreamGeometry();
            using (var ctx = crestGeometry.Open())
            {
                ctx.BeginFigure(new Point(0, h - _snowDepth[0]), isFilled: false);
                for (var i = 1; i < SnowGroundSamples; i++)
                {
                    var prevX = w * (i - 1) / (SnowGroundSamples - 1);
                    var prevY = h - _snowDepth[i - 1];
                    var currX = w * i / (SnowGroundSamples - 1);
                    var currY = h - _snowDepth[i];
                    ctx.QuadraticBezierTo(
                        new Point(prevX, prevY),
                        new Point((prevX + currX) * 0.5, (prevY + currY) * 0.5));
                }
                ctx.LineTo(new Point(w, h - _snowDepth[SnowGroundSamples - 1]));
                ctx.EndFigure(isClosed: false);
            }
            context.DrawGeometry(null, _snowRidgeEdgePen, crestGeometry);
        }
    }

    private void RenderSnowHoles(DrawingContext context, double w, double h)
    {
        if (_snowHoleOuterBrush == null || _snowHoleCoreBrush == null)
            return;

        for (var i = 0; i < _snowHoles.Length; i++)
        {
            ref readonly var hole = ref _snowHoles[i];
            if (!hole.Active || hole.X < 6 || hole.X > w - 6)
                continue;

            var fade = Math.Clamp(1.0 - hole.Age / hole.MaxAge, 0.0, 1.0);
            if (fade <= 0.04)
                continue;

            var py = Math.Min(h - 2.2, ComputeDogGroundY(hole.X, hole.DepthRatio, w, h));
            var shrink = 0.58 + 0.42 * fade;
            var rx = hole.RadiusX * shrink;
            var ry = hole.RadiusY * shrink;
            var center = new Point(hole.X, py);

            using (context.PushOpacity(fade * 0.94))
            {
                // 外缘微隆亮白雪圈 + 洞内冷暗斜壁 + 洞底深影，营造立体砸坑质感
                context.DrawEllipse(_snowHoleOuterBrush, _snowHoleRimPen, center, rx, ry);
                context.DrawEllipse(_snowHoleCoreBrush, null, new Point(hole.X, py + ry * 0.14), rx * 0.72, ry * 0.68);
            }
        }
    }

    private void RenderFootprints(DrawingContext context, double w, double h)
    {
        if (_footprintBrush == null)
            return;

        for (var i = 0; i < _footprints.Length; i++)
        {
            ref readonly var fp = ref _footprints[i];
            if (!fp.Active || fp.X < 4 || fp.X > w - 4)
                continue;

            var depth = SampleSnowDepthAt(fp.X, w);
            if (depth < 2.2)
                continue;

            var py = Math.Min(h - 1.4, ComputeDogGroundY(fp.X, fp.DepthRatio, w, h));
            var fade = Math.Clamp(1.0 - fp.Age / fp.MaxAge, 0.0, 1.0);
            var alpha = fade * 0.85;
            if (alpha <= 0.04)
                continue;

            using (context.PushOpacity(alpha))
            {
                if (fp.IsRollMark)
                {
                    // 打滚留下的雪窝浅印
                    context.DrawEllipse(_footprintBrush, null, new Point(fp.X, py), 5.6, 2.2);
                }
                else
                {
                    // 迷你小狗梅花脚印（掌垫 + 两枚小趾点），分布在 2D 雪面各处
                    context.DrawEllipse(_footprintBrush, null, new Point(fp.X, py), 1.8, 1.05);
                    context.DrawEllipse(_footprintBrush, null, new Point(fp.X - 1.2, py - 1.1), 0.65, 0.55);
                    context.DrawEllipse(_footprintBrush, null, new Point(fp.X + 1.2, py - 1.1), 0.65, 0.55);
                }
            }
        }
    }

    private double ComputeBackHillHeight(double x, double width)
    {
        if (width <= 1)
            return 6.0;
        var u = x / width;
        var currentFront = SampleSnowDepthAt(x, width);
        var wave = 3.2
            + 2.4 * Math.Sin(u * Math.PI * 2.5 + 1.4)
            + 1.4 * Math.Sin(u * Math.PI * 5.2 + 0.3);
        var target = currentFront + Math.Max(1.0, wave);
        var cap = ComputeSnowDepthCap(x, width, RightSafeZoneWidth) + 3.5;
        return Math.Clamp(target, 2.2, cap);
    }

    internal static double ComputeSnowDepthCap(double x, double width, double rightSafeWidth = WeatherSafeRightWidth)
    {
        if (width <= 1)
            return MaxMainSnowDepth;
        var u = Math.Clamp(x / width, 0.0, 1.0);
        // 封顶本身呈自然山丘轮廓（22..27px），为 2D 雪地平面提供充足纵深空间
        var mainCap = 24.2
            + 2.0 * Math.Sin(u * Math.PI * 2.6 + 0.5)
            + 0.9 * Math.Sin(u * Math.PI * 6.2 + 2.1);

        // 右侧天气指示器下方平滑压低，绝不遮挡天气文本
        var distFromRight = width - x;
        if (rightSafeWidth > 0 && distFromRight < rightSafeWidth)
        {
            var t = Math.Clamp(distFromRight / rightSafeWidth, 0.0, 1.0);
            var smooth = t * t * (3.0 - 2.0 * t);
            return MaxWeatherSnowDepth + (mainCap - MaxWeatherSnowDepth) * smooth;
        }
        return Math.Clamp(mainCap, 19.0, MaxMainSnowDepth);
    }

    /// <summary>初始初雪坡高度：开场即具可上下漫步的 2D 雪地纵深，随后随飘雪继续堆高。</summary>
    internal static double ComputeBottomRidgeHeight(double x, double width, double rightSafeWidth = WeatherSafeRightWidth)
    {
        if (width <= 1)
            return 12.0;
        var u = Math.Clamp(x / width, 0.0, 1.0);
        var baseHeight = 14.2
            + 2.4 * Math.Sin(u * Math.PI * 2.8 + 0.35)
            + 1.1 * Math.Sin(u * Math.PI * 6.4 + 1.9);

        var distFromRight = width - x;
        if (rightSafeWidth > 0 && distFromRight < rightSafeWidth)
        {
            var t = Math.Clamp(distFromRight / rightSafeWidth, 0.0, 1.0);
            var smooth = t * t * (3.0 - 2.0 * t);
            baseHeight = 3.5 + (baseHeight - 3.5) * smooth;
        }
        return Math.Clamp(baseHeight, 3.2, 18.0);
    }

    private SolidColorBrush? PickBrush(double opacity)
    {
        var clamped = Math.Clamp(opacity, 0.0, 0.96);
        var bucket = (int)Math.Round(clamped * (OpacityBucketCount - 1));
        return bucket <= 0 ? null : _particleBrushes[Math.Clamp(bucket, 1, OpacityBucketCount - 1)];
    }

    private Pen? PickCrystalPen(double opacity)
    {
        var clamped = Math.Clamp(opacity, 0.0, 0.96);
        var bucket = (int)Math.Round(clamped * (OpacityBucketCount - 1));
        return bucket <= 0 ? null : _crystalPens[Math.Clamp(bucket, 1, OpacityBucketCount - 1)];
    }

    private Color ResolveStarColor()
    {
        if (this.TryFindResource("StarColor", ActualThemeVariant, out var res))
        {
            if (res is Color color)
                return color;
            if (res is ISolidColorBrush solid)
                return solid.Color;
        }
        return ActualThemeVariant == ThemeVariant.Light
            ? Color.Parse("#FF4C4557")
            : Colors.White;
    }

    private void EnsureBrushes()
    {
        var baseColor = ResolveStarColor();
        var isLight = ActualThemeVariant == ThemeVariant.Light;
        if (_brushCacheValid && _cachedBaseColor == baseColor && _cachedIsLight == isLight)
            return;

        _cachedBaseColor = baseColor;
        _cachedIsLight = isLight;

        for (var i = 0; i < OpacityBucketCount; i++)
        {
            var alpha = (byte)Math.Clamp(Math.Round(255.0 * i / (OpacityBucketCount - 1)), 0, 255);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
            _particleBrushes[i] = brush;
            _crystalPens[i] = new Pen(brush, 0.95, lineCap: PenLineCap.Round);
        }

        _snowHaloBrush = new SolidColorBrush(Color.FromArgb(isLight ? (byte)42 : (byte)56, baseColor.R, baseColor.G, baseColor.B));
        _snowBackHillBrush = isLight
            ? new SolidColorBrush(Color.Parse("#669CB5C7"))
            : new SolidColorBrush(Color.Parse("#44D4E8FA"));
        _snowRidgeFillBrush = isLight
            ? new SolidColorBrush(Color.Parse("#F5FFFFFF"))
            : new SolidColorBrush(Color.Parse("#D8EEF7FF"));
        _footprintBrush = isLight
            ? new SolidColorBrush(Color.Parse("#995C788C"))
            : new SolidColorBrush(Color.Parse("#946E90A8"));
        _snowHoleOuterBrush = isLight
            ? new SolidColorBrush(Color.Parse("#B8587488"))
            : new SolidColorBrush(Color.Parse("#CC1A2D40"));
        _snowHoleCoreBrush = isLight
            ? new SolidColorBrush(Color.Parse("#CC3A5366"))
            : new SolidColorBrush(Color.Parse("#E60A1420"));
        _snowHoleRimPen = isLight
            ? new Pen(new SolidColorBrush(Color.Parse("#DCFFFFFF")), 1.3)
            : new Pen(new SolidColorBrush(Color.Parse("#C8EEF7FF")), 1.3);
        _snowRidgeEdgePen = isLight
            ? new Pen(new SolidColorBrush(Color.Parse("#6E6C8A9E")), 1.0)
            : new Pen(new SolidColorBrush(Color.Parse("#B2FFFFFF")), 1.0);
        _brushCacheValid = true;
    }

    private struct StarParticle
    {
        public double X, Y;
        public double SpeedX, SpeedY;
        public double BaseSize, BaseOpacity;
        public int BandIndex;
        public double Phase;
        public double CurrentOpacity;
        public double CurrentSize;
    }

    private struct SnowFlake
    {
        public bool Active;
        public double X, Y;
        public double Radius;
        public double SpeedY;
        public double DriftX;
        public double SwayAmp;
        public double SwayFreq;
        public double Phase;
        public double BaseOpacity;
        public bool HasHalo;
        public bool IsCrystal;
        public double Rotation;
        public double SpinSpeed;
    }

    private struct TreeBurstParticle
    {
        public bool Active;
        public double X, Y;
        public double Vx, Vy;
        public double Radius;
        public double BaseOpacity;
        public double Age;
        public double MaxAge;
        public bool HasHalo;
    }

    private enum DogInteractPhase
    {
        None = 0,
        Dragged = 1,
        Falling = 2,
        Buried = 3,
        Emerging = 4,
        ShakingInHole = 5,
        PoppingOut = 6,
        ShakingAfterJump = 7,
    }

    private struct SnowFootprint
    {
        public bool Active;
        public double X;
        public double DepthRatio;
        public bool IsRollMark;
        public double Age;
        public double MaxAge;
    }

    private struct SnowHole
    {
        public bool Active;
        public double X;
        public double DepthRatio;
        public double RadiusX;
        public double RadiusY;
        public double Age;
        public double MaxAge;
    }
}
