using System;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 舞台背景粒子自绘控件：
/// - 星空模式（默认 4 套主题）：55 颗上升星光随音频频谱脉动；
/// - 飘雪模式（冬日圣诞主题）：三层景深斜落雪花 + 音频低频微风联动 + 舞台底沿柔和薄雪线
///   + 角落小圣诞树点击触发的短暂阵雪（TriggerSnowGust）。
/// 纯 DrawingContext 绘制且预分配粒子与画刷桶，热路径零 UIElement 变更与低分配；
/// 受 IsVisible 与 IsAnimationSuspended（最小化/隐藏/简洁模式）双重门控停帧。
/// </summary>
public partial class StarfieldView : UserControl
{
    public static readonly StyledProperty<bool> IsSnowModeProperty =
        AvaloniaProperty.Register<StarfieldView, bool>(nameof(IsSnowMode), false);

    public static readonly StyledProperty<bool> IsAnimationSuspendedProperty =
        AvaloniaProperty.Register<StarfieldView, bool>(nameof(IsAnimationSuspended), false);

    private const int StarCount = 55;
    private const int SnowCount = 65;
    private const int GustCapacity = 20;
    private const int OpacityBucketCount = 16;
    private const double WeatherSafeRightWidth = 168.0;

    private readonly StarParticle[] _stars = new StarParticle[StarCount];
    private readonly SnowFlake[] _snow = new SnowFlake[SnowCount];
    private readonly SnowFlake[] _gustFlakes = new SnowFlake[GustCapacity];
    private readonly SolidColorBrush[] _particleBrushes = new SolidColorBrush[OpacityBucketCount];
    private readonly Random _rng = new(20261225);

    private DispatcherTimer? _timer;
    private float[] _spectrum = new float[32];
    private double _canvasW = 500;
    private double _canvasH = 168;
    private double _elapsedSeconds;
    private double _smoothedBass;
    private double _gustRemainingSeconds;
    private bool _starsInitialized;
    private bool _snowInitialized;
    private bool _isAttached;
    private bool _subscribedPalette;
    private bool _brushCacheValid;
    private Color _cachedBaseColor;
    private bool _cachedIsLight;
    private SolidColorBrush? _snowHaloBrush;
    private SolidColorBrush? _snowRidgeFillBrush;
    private Pen? _snowRidgeEdgePen;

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
                SyncTimerState();
            }
            else if (e.Property == IsSnowModeProperty)
            {
                _brushCacheValid = false;
                if (IsSnowMode)
                {
                    if (!_snowInitialized)
                        InitSnow(_canvasW, _canvasH);
                }
                else
                {
                    // 切出冬日主题时清空未播完的阵雪状态，避免再切回时重放旧阵雪
                    _gustRemainingSeconds = 0;
                    Array.Clear(_gustFlakes);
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

    internal bool IsTimerRunning => _timer?.IsEnabled == true;
    internal double GustRemainingSeconds => _gustRemainingSeconds;
    internal Color ResolvedParticleColor => _brushCacheValid ? _cachedBaseColor : ResolveStarColor();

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
        }

        _canvasW = width;
        _canvasH = height;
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

    /// <summary>角落小圣诞树彩蛋：注入持续约 2.5s 的微风阵雪，播完自动衰减回收。</summary>
    public void TriggerSnowGust()
    {
        if (!IsSnowMode || !IsVisible)
            return;

        EnsureParticlesInitialized();
        var w = Bounds.Width > 10 ? Bounds.Width : _canvasW;
        var h = Bounds.Height > 10 ? Bounds.Height : _canvasH;
        _gustRemainingSeconds = 2.6;

        for (var i = 0; i < _gustFlakes.Length; i++)
        {
            if (i >= 18)
                break;
            _gustFlakes[i] = new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w * 0.85,
                Y = -4 - _rng.NextDouble() * (h * 0.45),
                Radius = 1.2 + _rng.NextDouble() * 1.8,
                SpeedY = 1.05 + _rng.NextDouble() * 0.85,
                DriftX = 0.55 + _rng.NextDouble() * 0.55,
                SwayAmp = 0.25 + _rng.NextDouble() * 0.30,
                SwayFreq = 1.1 + _rng.NextDouble() * 1.1,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.45 + _rng.NextDouble() * 0.42,
                HasHalo = i % 3 == 0,
            };
        }

        SyncTimerState();
        InvalidateVisual();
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
        _snowInitialized = true;
    }

    private SnowFlake CreateSnowFlake(int index, double w, double h, bool randomY)
    {
        // 三层景深：45% 远景 / 38% 中景 / 17% 近景软光晕
        var tier = index < 29 ? 0 : index < 54 ? 1 : 2;
        return tier switch
        {
            0 => new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w,
                Y = randomY ? _rng.NextDouble() * h : -3 - _rng.NextDouble() * 12,
                Radius = 0.8 + _rng.NextDouble() * 0.5,
                SpeedY = 0.25 + _rng.NextDouble() * 0.20,
                DriftX = 0.06 + _rng.NextDouble() * 0.08,
                SwayAmp = 0.10 + _rng.NextDouble() * 0.12,
                SwayFreq = 0.65 + _rng.NextDouble() * 0.55,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.24 + _rng.NextDouble() * 0.16,
                HasHalo = false,
            },
            1 => new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w,
                Y = randomY ? _rng.NextDouble() * h : -4 - _rng.NextDouble() * 14,
                Radius = 1.35 + _rng.NextDouble() * 0.70,
                SpeedY = 0.50 + _rng.NextDouble() * 0.35,
                DriftX = 0.12 + _rng.NextDouble() * 0.12,
                SwayAmp = 0.20 + _rng.NextDouble() * 0.18,
                SwayFreq = 0.85 + _rng.NextDouble() * 0.65,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.42 + _rng.NextDouble() * 0.23,
                HasHalo = false,
            },
            _ => new SnowFlake
            {
                Active = true,
                X = _rng.NextDouble() * w,
                Y = randomY ? _rng.NextDouble() * h : -6 - _rng.NextDouble() * 16,
                Radius = 2.0 + _rng.NextDouble() * 0.90,
                SpeedY = 0.88 + _rng.NextDouble() * 0.45,
                DriftX = 0.18 + _rng.NextDouble() * 0.15,
                SwayAmp = 0.30 + _rng.NextDouble() * 0.22,
                SwayFreq = 1.05 + _rng.NextDouble() * 0.65,
                Phase = _rng.NextDouble() * Math.PI * 2,
                BaseOpacity = 0.62 + _rng.NextDouble() * 0.26,
                HasHalo = true,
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
            gustFactor = Math.Min(1.0, _gustRemainingSeconds / 1.2);
        }

        var windX = _smoothedBass * 0.42 + gustFactor * 0.55;
        var speedBoost = 1.0 + _smoothedBass * 0.18 + gustFactor * 0.25;
        var time = _elapsedSeconds;

        for (var i = 0; i < _snow.Length; i++)
        {
            ref var flake = ref _snow[i];
            var sway = Math.Sin(time * flake.SwayFreq + flake.Phase) * flake.SwayAmp;
            flake.X += (flake.DriftX + sway + windX) * frameScale;
            flake.Y += flake.SpeedY * speedBoost * frameScale;

            if (flake.Y > h - 1.5)
            {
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
            flake.X += (flake.DriftX + sway + gustFactor * 0.45) * frameScale;
            flake.Y += flake.SpeedY * frameScale;

            if (flake.Y > h - 1.5 || flake.X > w + 10)
            {
                if (_gustRemainingSeconds > 0.6)
                {
                    flake.Y = -4 - _rng.NextDouble() * 16;
                    flake.X = _rng.NextDouble() * w * 0.85;
                }
                else
                {
                    flake.Active = false;
                }
            }
        }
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
    }

    private void DrawSnowArray(DrawingContext context, SnowFlake[] array, double w, double h)
    {
        for (var i = 0; i < array.Length; i++)
        {
            ref readonly var flake = ref array[i];
            if (!flake.Active || flake.Y < -8 || flake.Y > h + 4 || flake.X < -8 || flake.X > w + 8)
                continue;

            // 临近底沿 12px 内柔和淡出融雪
            var bottomFade = flake.Y > h - 14 ? Math.Clamp((h - flake.Y) / 14.0, 0.0, 1.0) : 1.0;
            var opacity = flake.BaseOpacity * bottomFade;
            var center = new Point(flake.X, flake.Y);

            if (flake.HasHalo && _snowHaloBrush != null && opacity > 0.25)
                context.DrawEllipse(_snowHaloBrush, null, center, flake.Radius * 1.9, flake.Radius * 1.9);

            var brush = PickBrush(opacity);
            if (brush != null)
                context.DrawEllipse(brush, null, center, flake.Radius, flake.Radius);
        }
    }

    private void RenderBottomSnowRidge(DrawingContext context, double w, double h)
    {
        if (_snowRidgeFillBrush == null)
            return;

        const double step = 12.0;
        var fillGeometry = new StreamGeometry();
        using (var ctx = fillGeometry.Open())
        {
            ctx.BeginFigure(new Point(0, h), isFilled: true);
            ctx.LineTo(new Point(0, h - ComputeBottomRidgeHeight(0, w)));
            for (var x = step; x < w; x += step)
                ctx.LineTo(new Point(x, h - ComputeBottomRidgeHeight(x, w)));
            ctx.LineTo(new Point(w, h - ComputeBottomRidgeHeight(w, w)));
            ctx.LineTo(new Point(w, h));
            ctx.EndFigure(isClosed: true);
        }
        context.DrawGeometry(_snowRidgeFillBrush, null, fillGeometry);

        // 仅沿上缘雪脊描边，避免闭合几何在舞台底缘与两侧画出多余硬边线
        if (_snowRidgeEdgePen != null)
        {
            var crestGeometry = new StreamGeometry();
            using (var ctx = crestGeometry.Open())
            {
                ctx.BeginFigure(new Point(0, h - ComputeBottomRidgeHeight(0, w)), isFilled: false);
                for (var x = step; x < w; x += step)
                    ctx.LineTo(new Point(x, h - ComputeBottomRidgeHeight(x, w)));
                ctx.LineTo(new Point(w, h - ComputeBottomRidgeHeight(w, w)));
                ctx.EndFigure(isClosed: false);
            }
            context.DrawGeometry(null, _snowRidgeEdgePen, crestGeometry);
        }
    }

    internal static double ComputeBottomRidgeHeight(double x, double width)
    {
        if (width <= 1)
            return 2.0;
        var u = x / width;
        var baseHeight = 2.4
            + 0.85 * Math.Sin(u * Math.PI * 3.0 + 0.6)
            + 0.55 * Math.Sin(u * Math.PI * 7.0 + 1.8);
        // 右侧天气指示器区域平滑压低，避免遮挡天气文字
        var distFromRight = width - x;
        if (distFromRight < WeatherSafeRightWidth)
        {
            var t = Math.Clamp(distFromRight / WeatherSafeRightWidth, 0.0, 1.0);
            var smooth = t * t * (3.0 - 2.0 * t);
            baseHeight = 1.3 + (baseHeight - 1.3) * smooth;
        }
        return Math.Clamp(baseHeight, 1.2, 4.2);
    }

    private SolidColorBrush? PickBrush(double opacity)
    {
        var clamped = Math.Clamp(opacity, 0.0, 0.96);
        var bucket = (int)Math.Round(clamped * (OpacityBucketCount - 1));
        return bucket <= 0 ? null : _particleBrushes[Math.Clamp(bucket, 1, OpacityBucketCount - 1)];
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
            _particleBrushes[i] = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
        }

        _snowHaloBrush = new SolidColorBrush(Color.FromArgb(isLight ? (byte)36 : (byte)48, baseColor.R, baseColor.G, baseColor.B));
        _snowRidgeFillBrush = isLight
            ? new SolidColorBrush(Color.Parse("#F2FFFFFF"))
            : new SolidColorBrush(Color.Parse("#CCF2F8FF"));
        _snowRidgeEdgePen = isLight
            ? new Pen(new SolidColorBrush(Color.Parse("#556C8A9E")), 1.0)
            : new Pen(new SolidColorBrush(Color.Parse("#88FFFFFF")), 0.8);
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
    }
}
