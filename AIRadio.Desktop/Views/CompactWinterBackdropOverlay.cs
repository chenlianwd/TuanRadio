using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 冬日圣诞主题简洁模式卡片背景与顶沿微装饰叠层（IsHitTestVisible=False，零命中与布局干扰）：
/// - 顶沿柔和暖光/霜气渐变光晕 + 起伏薄积雪檐（深浅模式双套对比度，自动贴合卡片 12px 圆角）；
/// - 顶沿三段轻垂迷你暖光圣诞小灯串（9 颗香槟金/浆果红/霜白/冷杉绿微灯珠，错峰呼吸）；
/// - 底层 16 颗极轻低透明度飘雪粒子，确保两行文字与按钮高可读；
/// - 隐藏、非简洁模式、最小化或关闭背景动效时自动停帧（0 FPS / 0 CPU），静态模式保留薄雪檐与常亮微灯串。
/// </summary>
public sealed class CompactWinterBackdropOverlay : Control
{
    public static readonly StyledProperty<bool> IsMotionEnabledProperty =
        AvaloniaProperty.Register<CompactWinterBackdropOverlay, bool>(nameof(IsMotionEnabled), true);

    public static readonly StyledProperty<bool> IsAnimationSuspendedProperty =
        AvaloniaProperty.Register<CompactWinterBackdropOverlay, bool>(nameof(IsAnimationSuspended), false);

    private const int FlakeCount = 16;
    private const int BulbCount = 9;
    private const double HorizontalInset = 10.0;
    private const double CornerTaperWidth = 14.0;

    private static readonly ImmutableSolidColorBrush DarkFlakeBrush = new(Color.Parse("#FFF2FAFF"));
    private static readonly ImmutableSolidColorBrush LightFlakeBrush = new(Color.Parse("#FF4E7C99"));

    private static readonly ImmutableSolidColorBrush DarkSnowShadowBrush = new(Color.Parse("#2608120E"));
    private static readonly ImmutableSolidColorBrush LightSnowShadowBrush = new(Color.Parse("#384B728A"));
    private static readonly ImmutablePen DarkSnowEdgePen = new(new ImmutableSolidColorBrush(Color.Parse("#55FFFFFF")), 0.7);
    private static readonly ImmutablePen LightSnowEdgePen = new(new ImmutableSolidColorBrush(Color.Parse("#525B849E")), 0.8);

    private static readonly ImmutablePen DarkWirePen = new(new ImmutableSolidColorBrush(Color.Parse("#487A9688")), 0.9);
    private static readonly ImmutablePen LightWirePen = new(new ImmutableSolidColorBrush(Color.Parse("#5A5D7A6C")), 0.9);
    private static readonly ImmutableSolidColorBrush DarkSocketBrush = new(Color.Parse("#FF3A4D44"));
    private static readonly ImmutableSolidColorBrush LightSocketBrush = new(Color.Parse("#FF4E665A"));

    private static readonly ImmutableSolidColorBrush[] DarkBulbBrushes =
    {
        new(Color.Parse("#FFFFDC82")), // 香槟暖金
        new(Color.Parse("#FFFF6B73")), // 冬青浆果红
        new(Color.Parse("#FFEBF7FF")), // 霜雪暖白
        new(Color.Parse("#FF6CE6B2")), // 冷杉翡翠绿
    };

    private static readonly ImmutableSolidColorBrush[] DarkHaloBrushes =
    {
        new(Color.Parse("#36FFD87A")),
        new(Color.Parse("#30FF636B")),
        new(Color.Parse("#2CEBF7FF")),
        new(Color.Parse("#2C6CE6B2")),
    };

    private static readonly ImmutableSolidColorBrush[] LightBulbBrushes =
    {
        new(Color.Parse("#FFD99512")),
        new(Color.Parse("#FFC82438")),
        new(Color.Parse("#FF4E86A8")),
        new(Color.Parse("#FF1B7D50")),
    };

    private static readonly ImmutableSolidColorBrush[] LightHaloBrushes =
    {
        new(Color.Parse("#24D99512")),
        new(Color.Parse("#20C82438")),
        new(Color.Parse("#1E4E86A8")),
        new(Color.Parse("#201B7D50")),
    };

    private static readonly ImmutableLinearGradientBrush DarkTopGlowBrush = new(
        new[]
        {
            new ImmutableGradientStop(0, Color.Parse("#18F5CE7E")),
            new ImmutableGradientStop(0.55, Color.Parse("#08F5CE7E")),
            new ImmutableGradientStop(1, Color.Parse("#00F5CE7E")),
        },
        startPoint: new RelativePoint(0.5, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(0.5, 1, RelativeUnit.Relative));

    private static readonly ImmutableLinearGradientBrush LightTopGlowBrush = new(
        new[]
        {
            new ImmutableGradientStop(0, Color.Parse("#22BBD9EA")),
            new ImmutableGradientStop(0.55, Color.Parse("#0DBBD9EA")),
            new ImmutableGradientStop(1, Color.Parse("#00BBD9EA")),
        },
        startPoint: new RelativePoint(0.5, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(0.5, 1, RelativeUnit.Relative));

    private static readonly ImmutableLinearGradientBrush DarkSnowBodyBrush = new(
        new[]
        {
            new ImmutableGradientStop(0, Color.Parse("#EEF5FBFF")),
            new ImmutableGradientStop(1, Color.Parse("#C4D6EAF7")),
        },
        startPoint: new RelativePoint(0.5, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(0.5, 1, RelativeUnit.Relative));

    private static readonly ImmutableLinearGradientBrush LightSnowBodyBrush = new(
        new[]
        {
            new ImmutableGradientStop(0, Color.Parse("#FFFFFFFF")),
            new ImmutableGradientStop(1, Color.Parse("#F2E1EEF6")),
        },
        startPoint: new RelativePoint(0.5, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(0.5, 1, RelativeUnit.Relative));

    private readonly SnowFlake[] _flakes = new SnowFlake[FlakeCount];
    private readonly Random _rng = new(1226);

    private DispatcherTimer? _timer;
    private StreamGeometry? _snowCapGeometry;
    private StreamGeometry? _snowShadowGeometry;
    private StreamGeometry? _wireGeometry;
    private double _geometryBuiltWidth;
    private double _flakesBuiltWidth;
    private double _flakesBuiltHeight;
    private double _elapsedSeconds;
    private bool _isAttached;

    static CompactWinterBackdropOverlay()
    {
        AffectsRender<CompactWinterBackdropOverlay>(IsMotionEnabledProperty, IsAnimationSuspendedProperty);
    }

    public CompactWinterBackdropOverlay()
    {
        IsHitTestVisible = false;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty ||
                e.Property == IsMotionEnabledProperty ||
                e.Property == IsAnimationSuspendedProperty)
            {
                SyncTimerState();
                InvalidateVisual();
            }
        };
    }

    public bool IsMotionEnabled
    {
        get => GetValue(IsMotionEnabledProperty);
        set => SetValue(IsMotionEnabledProperty, value);
    }

    public bool IsAnimationSuspended
    {
        get => GetValue(IsAnimationSuspendedProperty);
        set => SetValue(IsAnimationSuspendedProperty, value);
    }

    internal bool IsTimerRunning => _timer?.IsEnabled == true;
    internal int ActiveFlakeCount => IsMotionEnabled ? FlakeCount : 0;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        EnsureTimer();
        SyncTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        _timer?.Stop();
    }

    private void EnsureTimer()
    {
        if (_timer != null)
            return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += OnTick;
    }

    private void SyncTimerState()
    {
        if (_timer == null)
            return;
        var shouldRun = _isAttached && IsVisible && IsMotionEnabled && !IsAnimationSuspended;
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

    private void OnTick(object? sender, EventArgs e)
    {
        var width = Bounds.Width > 40 ? Bounds.Width : 372.0;
        var height = Bounds.Height > 20 ? Bounds.Height : 88.0;
        StepFrame(0.04, width, height);
        InvalidateVisual();
    }

    internal void StepFrame(double dtSeconds, double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;
        EnsureFlakes(width, height);
        _elapsedSeconds += dtSeconds;

        for (var i = 0; i < _flakes.Length; i++)
        {
            ref var f = ref _flakes[i];
            f.Y += f.SpeedY * dtSeconds;
            f.X += (f.DriftX + Math.Sin(_elapsedSeconds * f.SwayFreq + f.Phase) * f.SwayAmp) * dtSeconds;

            if (f.Y > height + 3.0)
            {
                f.Y = -2.0 - _rng.NextDouble() * 6.0;
                f.X = _rng.NextDouble() * width;
            }
            if (f.X < -4.0)
                f.X = width + 3.0;
            else if (f.X > width + 4.0)
                f.X = -3.0;
        }
    }

    private void EnsureFlakes(double width, double height)
    {
        if (_flakesBuiltWidth > 0 &&
            Math.Abs(_flakesBuiltWidth - width) < 4.0 &&
            Math.Abs(_flakesBuiltHeight - height) < 4.0)
            return;

        _flakesBuiltWidth = width;
        _flakesBuiltHeight = height;
        for (var i = 0; i < _flakes.Length; i++)
        {
            _flakes[i] = new SnowFlake
            {
                X = _rng.NextDouble() * width,
                Y = _rng.NextDouble() * height,
                Radius = 0.85 + _rng.NextDouble() * 0.9,
                SpeedY = 8.5 + _rng.NextDouble() * 10.5,
                DriftX = 1.6 + _rng.NextDouble() * 2.4,
                SwayAmp = 4.0 + _rng.NextDouble() * 6.0,
                SwayFreq = 0.75 + _rng.NextDouble() * 0.85,
                Phase = _rng.NextDouble() * Math.PI * 2.0,
                Opacity = 0.22 + _rng.NextDouble() * 0.34,
            };
        }
    }

    private static double SampleSnowDepth(double x, double width)
    {
        var usable = width - HorizontalInset * 2.0;
        if (usable <= 0)
            return 0;
        var localX = x - HorizontalInset;
        var u = Math.Clamp(localX / usable, 0.0, 1.0);

        var leftTaper = Math.Clamp(localX / CornerTaperWidth, 0.0, 1.0);
        var rightTaper = Math.Clamp((usable - localX) / CornerTaperWidth, 0.0, 1.0);
        var taper = Math.Min(leftTaper, rightTaper);
        taper = taper * taper * (3.0 - 2.0 * taper);

        var ridge = 2.45
            + 0.75 * Math.Sin(u * Math.PI * 5.0 + 0.4)
            + 0.40 * Math.Cos(u * Math.PI * 11.0 + 1.1);
        return Math.Max(0.0, ridge * taper);
    }

    private static double SampleWireY(double normX)
    {
        // 三段轻盈浅弧（顶边 1.0..4.0px），确保灯泡与光晕完整落在行 1 按钮上方净空带内
        var seg = (normX * 3.0) % 1.0;
        var sag = 4.0 * seg * (1.0 - seg);
        return 1.0 + sag * 3.0;
    }

    private void EnsureTopGeometries(double width)
    {
        if (_snowCapGeometry != null && Math.Abs(width - _geometryBuiltWidth) < 1.5)
            return;

        _geometryBuiltWidth = width;
        var startX = HorizontalInset;
        var endX = Math.Max(startX + 4.0, width - HorizontalInset);
        const int steps = 56;

        var cap = new StreamGeometry();
        using (var ctx = cap.Open())
        {
            ctx.BeginFigure(new Point(startX, 0), isFilled: true);
            ctx.LineTo(new Point(endX, 0));
            for (var i = steps; i >= 0; i--)
            {
                var x = startX + (endX - startX) * (i / (double)steps);
                ctx.LineTo(new Point(x, SampleSnowDepth(x, width)));
            }
            ctx.EndFigure(isClosed: true);
        }
        _snowCapGeometry = cap;

        var shadow = new StreamGeometry();
        using (var ctx = shadow.Open())
        {
            ctx.BeginFigure(new Point(startX, 0.8), isFilled: true);
            ctx.LineTo(new Point(endX, 0.8));
            for (var i = steps; i >= 0; i--)
            {
                var x = startX + (endX - startX) * (i / (double)steps);
                ctx.LineTo(new Point(x, SampleSnowDepth(x, width) + 1.15));
            }
            ctx.EndFigure(isClosed: true);
        }
        _snowShadowGeometry = shadow;

        var wire = new StreamGeometry();
        using (var ctx = wire.Open())
        {
            const int wireSteps = 42;
            var wireSpan = endX - startX;
            ctx.BeginFigure(new Point(startX, SampleWireY(0)), isFilled: false);
            for (var i = 1; i <= wireSteps; i++)
            {
                var u = i / (double)wireSteps;
                ctx.LineTo(new Point(startX + u * wireSpan, SampleWireY(u)));
            }
            ctx.EndFigure(isClosed: false);
        }
        _wireGeometry = wire;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 40 || height <= 20)
            return;

        var isLight = ActualThemeVariant == ThemeVariant.Light;

        // 1. 顶部氛围微光层
        var glowHeight = Math.Min(30.0, height * 0.42);
        context.DrawRectangle(isLight ? LightTopGlowBrush : DarkTopGlowBrush, null, new Rect(0, 0, width, glowHeight));

        // 2. 底层轻盈飘雪（关闭动效时隐藏，保持极净静态观感）
        if (IsMotionEnabled)
        {
            EnsureFlakes(width, height);
            var flakeBrush = isLight ? LightFlakeBrush : DarkFlakeBrush;
            for (var i = 0; i < _flakes.Length; i++)
            {
                ref readonly var f = ref _flakes[i];
                using (context.PushOpacity(f.Opacity))
                {
                    context.DrawEllipse(flakeBrush, null, new Point(f.X, f.Y), f.Radius, f.Radius);
                }
            }
        }

        // 3. 顶沿薄积雪檐（含轻微立体投影，浅色卡片同样清晰可读）
        EnsureTopGeometries(width);
        context.DrawGeometry(isLight ? LightSnowShadowBrush : DarkSnowShadowBrush, null, _snowShadowGeometry!);
        context.DrawGeometry(
            isLight ? LightSnowBodyBrush : DarkSnowBodyBrush,
            isLight ? LightSnowEdgePen : DarkSnowEdgePen,
            _snowCapGeometry!);

        // 4. 顶沿迷你暖光圣诞小灯串
        context.DrawGeometry(null, isLight ? LightWirePen : DarkWirePen, _wireGeometry!);

        var socketBrush = isLight ? LightSocketBrush : DarkSocketBrush;
        var bulbPalette = isLight ? LightBulbBrushes : DarkBulbBrushes;
        var haloPalette = isLight ? LightHaloBrushes : DarkHaloBrushes;
        var animate = IsMotionEnabled && !IsAnimationSuspended;
        var startX = HorizontalInset;
        var span = Math.Max(4.0, width - HorizontalInset * 2.0);

        for (var i = 0; i < BulbCount; i++)
        {
            var u = (i + 0.5) / BulbCount;
            var bx = startX + u * span;
            var wy = SampleWireY(u);
            var by = wy + 1.8;
            var colorIdx = i % bulbPalette.Length;

            var pulse = animate
                ? 0.50 + 0.50 * Math.Sin(_elapsedSeconds * 1.85 + i * 1.05)
                : 0.78;
            var intensity = Math.Clamp(0.45 + 0.55 * pulse, 0.0, 1.0);

            context.DrawRectangle(socketBrush, null, new Rect(bx - 0.85, wy - 0.25, 1.7, 1.3), 0.3, 0.3);

            var haloR = isLight ? 2.8 : 3.4;
            using (context.PushOpacity(intensity))
            {
                context.DrawEllipse(haloPalette[colorIdx], null, new Point(bx, by), haloR, haloR);
            }

            using (context.PushOpacity(0.62 + 0.38 * intensity))
            {
                context.DrawEllipse(bulbPalette[colorIdx], null, new Point(bx, by), 1.45, 1.65);
            }
        }
    }

    private struct SnowFlake
    {
        public double X;
        public double Y;
        public double Radius;
        public double SpeedY;
        public double DriftX;
        public double SwayAmp;
        public double SwayFreq;
        public double Phase;
        public double Opacity;
    }
}
