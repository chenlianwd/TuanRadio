using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 冬日圣诞主题舞台左下角极简小圣诞树徽标（与右下角天气指示器镜像对称）：
/// - 透明 24×24 命中热区，内绘 18×20 三层冷杉剪影 + 顶星 + 4 颗极慢错峰呼吸微灯珠；
/// - 点击触发 TreeClicked（摇落舞台一阵微雪）并吞掉 Tapped 事件防止冒泡误切歌词/频谱；
/// - 受 IsVisible / IsMotionEnabled / IsAnimationSuspended 门控，静态态 0 定时器开销。
/// </summary>
public sealed class ChristmasTreeBadge : Control
{
    public static readonly StyledProperty<bool> IsMotionEnabledProperty =
        AvaloniaProperty.Register<ChristmasTreeBadge, bool>(nameof(IsMotionEnabled), true);

    public static readonly StyledProperty<bool> IsAnimationSuspendedProperty =
        AvaloniaProperty.Register<ChristmasTreeBadge, bool>(nameof(IsAnimationSuspended), false);

    private static readonly ImmutableSolidColorBrush DarkTreeBackBrush = new(Color.Parse("#FF236647"));
    private static readonly ImmutableSolidColorBrush DarkTreeFrontBrush = new(Color.Parse("#FF2F845C"));
    private static readonly ImmutableSolidColorBrush LightTreeBackBrush = new(Color.Parse("#FF185B3C"));
    private static readonly ImmutableSolidColorBrush LightTreeFrontBrush = new(Color.Parse("#FF237A51"));
    private static readonly ImmutableSolidColorBrush TrunkBrush = new(Color.Parse("#FF7A5338"));
    private static readonly ImmutableSolidColorBrush StarGoldBrush = new(Color.Parse("#FFFFDF80"));
    private static readonly ImmutableSolidColorBrush StarHaloBrush = new(Color.Parse("#44FFE28A"));
    private static readonly ImmutableSolidColorBrush LightStarGoldBrush = new(Color.Parse("#FFD49316"));
    private static readonly ImmutableSolidColorBrush DarkRedOrnamentBrush = new(Color.Parse("#FFFF6E73"));
    private static readonly ImmutableSolidColorBrush DarkGoldOrnamentBrush = new(Color.Parse("#FFF5CE7E"));
    private static readonly ImmutableSolidColorBrush LightRedOrnamentBrush = new(Color.Parse("#FFC42336"));
    private static readonly ImmutableSolidColorBrush LightGoldOrnamentBrush = new(Color.Parse("#FFD99512"));
    private static readonly ImmutableSolidColorBrush SnowPuffDarkBrush = new(Color.Parse("#FFF4FAFF"));
    private static readonly ImmutableSolidColorBrush SnowPuffLightBrush = new(Color.Parse("#FF6C8A9E"));

    private const double ShakeDurationSeconds = 0.58;

    private static readonly (double X, double Y, bool IsRed, double Phase)[] Ornaments =
    {
        (10.3, 9.2, false, 0.0),
        (13.8, 12.6, true, 1.55),
        (9.2, 16.2, true, 3.10),
        (14.5, 16.7, false, 4.65),
    };

    private static readonly (double Dx, double Dy, double R)[] ShakePuffs =
    {
        (-6.5, -5.5, 1.3),
        (6.8, -4.8, 1.4),
        (-8.2, 1.2, 1.2),
        (8.4, 0.8, 1.3),
        (-4.0, -9.2, 1.1),
        (5.0, -8.5, 1.2),
    };

    private Cursor? _handCursor;
    private StreamGeometry? _bottomTierGeometry;
    private StreamGeometry? _midTierGeometry;
    private StreamGeometry? _topTierGeometry;
    private StreamGeometry? _topStarGeometry;
    private DispatcherTimer? _timer;
    private double _phaseSeconds;
    private double _wobbleRemainingSeconds;
    private bool _isAttached;

    public event Action? TreeClicked;

    static ChristmasTreeBadge()
    {
        AffectsRender<ChristmasTreeBadge>(IsMotionEnabledProperty, IsAnimationSuspendedProperty);
    }

    public ChristmasTreeBadge()
    {
        Width = 24;
        Height = 24;
        ClipToBounds = false;
        SyncCursor();

        AddHandler(InputElement.PointerPressedEvent, OnBadgePointerPressed, RoutingStrategies.Bubble);
        AddHandler(Gestures.TappedEvent, (_, e) => e.Handled = true, RoutingStrategies.Bubble);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty ||
                e.Property == IsMotionEnabledProperty ||
                e.Property == IsAnimationSuspendedProperty)
            {
                if (!IsVisible || !IsMotionEnabled || IsAnimationSuspended)
                    _wobbleRemainingSeconds = 0;
                if (e.Property == IsMotionEnabledProperty)
                    SyncCursor();
                SyncTimerState();
                InvalidateVisual();
            }
        };
    }

    private void SyncCursor()
        => Cursor = IsMotionEnabled ? (_handCursor ??= new Cursor(StandardCursorType.Hand)) : Cursor.Default;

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
    internal bool IsShaking => _wobbleRemainingSeconds > 0;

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
        _wobbleRemainingSeconds = 0;
        _timer?.Stop();
    }

    internal void InvokeClick()
    {
        if (IsMotionEnabled && !IsAnimationSuspended)
        {
            _wobbleRemainingSeconds = ShakeDurationSeconds;
            EnsureTimer();
            SyncTimerState();
        }
        TreeClicked?.Invoke();
        InvalidateVisual();
    }

    private void OnBadgePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        e.Handled = true;
        InvokeClick();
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
        _phaseSeconds += 0.033;
        if (_wobbleRemainingSeconds > 0)
            _wobbleRemainingSeconds = Math.Max(0, _wobbleRemainingSeconds - 0.033);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width > 0 ? Bounds.Width : Width;
        var h = Bounds.Height > 0 ? Bounds.Height : Height;
        if (w <= 0 || h <= 0)
            return;

        // 透明命中底面：确保 24×24 热区任意点都可点击且阻断下层频谱命中
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var shakeProgress = _wobbleRemainingSeconds > 0
            ? 1.0 - _wobbleRemainingSeconds / ShakeDurationSeconds
            : 0.0;
        var shakeDecay = _wobbleRemainingSeconds > 0
            ? _wobbleRemainingSeconds / ShakeDurationSeconds
            : 0.0;

        // 以树干底部 (12, 21.5) 为支点做明显弹性左右摇摆（±15° 阻尼摆动 + 轻微挤压回弹）
        var tiltRad = _wobbleRemainingSeconds > 0
            ? Math.Sin(shakeProgress * Math.PI * 5.0) * (15.0 * Math.PI / 180.0) * shakeDecay
            : 0.0;
        var bounceScale = _wobbleRemainingSeconds > 0
            ? 1.0 + Math.Sin(shakeProgress * Math.PI * 3.0) * 0.08 * shakeDecay
            : 1.0;

        var pivot = new Point(12.0, 21.5);
        var transform = Matrix.CreateTranslation(-pivot.X, -pivot.Y)
            * Matrix.CreateScale(1.0 / bounceScale, bounceScale)
            * Matrix.CreateRotation(tiltRad)
            * Matrix.CreateTranslation(pivot.X, pivot.Y);

        var isLight = ActualThemeVariant == ThemeVariant.Light;
        using (context.PushTransform(transform))
        {
            var backBrush = isLight ? LightTreeBackBrush : DarkTreeBackBrush;
            var frontBrush = isLight ? LightTreeFrontBrush : DarkTreeFrontBrush;

            // 树干
            context.DrawRectangle(TrunkBrush, null, new Rect(10.6, 18.8, 2.8, 2.7), 0.8, 0.8);

            EnsureGeometries();

            // 三层极简冷杉剪影（底→中→顶，惰性实例缓存零热路径分配且规避静态渲染平台初始化顺序风险）
            context.DrawGeometry(backBrush, null, _bottomTierGeometry!);
            context.DrawGeometry(frontBrush, null, _midTierGeometry!);
            context.DrawGeometry(backBrush, null, _topTierGeometry!);

            // 树顶暖金小星（摇晃时亮度和光晕同步放大闪烁）
            var starHaloRadius = _wobbleRemainingSeconds > 0 ? 3.0 + 1.8 * shakeDecay : 3.0;
            if (!isLight || _wobbleRemainingSeconds > 0)
                context.DrawEllipse(StarHaloBrush, null, new Point(12.0, 3.6), starHaloRadius, starHaloRadius);
            context.DrawGeometry(isLight ? LightStarGoldBrush : StarGoldBrush, null, _topStarGeometry!);

            // 4 颗慢速错峰呼吸小灯珠（摇树时集体提亮闪烁）
            var animate = IsMotionEnabled && !IsAnimationSuspended;
            var redBrush = isLight ? LightRedOrnamentBrush : DarkRedOrnamentBrush;
            var goldBrush = isLight ? LightGoldOrnamentBrush : DarkGoldOrnamentBrush;
            for (var i = 0; i < Ornaments.Length; i++)
            {
                var (ox, oy, isRed, phase) = Ornaments[i];
                var pulse = _wobbleRemainingSeconds > 0
                    ? 1.0
                    : animate
                        ? 0.50 + 0.50 * Math.Sin(_phaseSeconds * 2.2 + phase)
                        : 0.82;
                var opacity = Math.Clamp(0.42 + 0.58 * pulse, 0.0, 1.0);
                var r = _wobbleRemainingSeconds > 0 ? 1.15 + 0.45 * shakeDecay : 1.15;
                using (context.PushOpacity(opacity))
                {
                    context.DrawEllipse(isRed ? redBrush : goldBrush, null, new Point(ox, oy), r, r);
                }
            }
        }

        // 点击树冠瞬间的贴身抖雪星点（从树枝向外轻散）
        if (_wobbleRemainingSeconds > 0)
        {
            var puffBrush = isLight ? SnowPuffLightBrush : SnowPuffDarkBrush;
            var spread = 0.25 + shakeProgress * 1.15;
            var puffAlpha = Math.Clamp(shakeDecay * 0.95, 0.0, 0.95);
            using (context.PushOpacity(puffAlpha))
            {
                for (var i = 0; i < ShakePuffs.Length; i++)
                {
                    var (dx, dy, r) = ShakePuffs[i];
                    var px = 12.0 + dx * spread;
                    var py = 12.0 + dy * spread + shakeProgress * shakeProgress * 5.0;
                    context.DrawEllipse(puffBrush, null, new Point(px, py), r, r);
                }
            }
        }
    }

    private void EnsureGeometries()
    {
        _bottomTierGeometry ??= CreateTierGeometry(12.0, 11.8, 4.6, 19.0, 19.4, 19.0);
        _midTierGeometry ??= CreateTierGeometry(12.0, 7.8, 6.4, 14.3, 17.6, 14.3);
        _topTierGeometry ??= CreateTierGeometry(12.0, 4.3, 8.2, 9.9, 15.8, 9.9);
        _topStarGeometry ??= CreateStarGeometry(12.0, 3.6, 2.1, 0.85);
    }

    private static StreamGeometry CreateTierGeometry(
        double tx, double ty,
        double lx, double ly,
        double rx, double ry)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(tx, ty), isFilled: true);
            ctx.LineTo(new Point(rx, ry));
            ctx.LineTo(new Point(lx, ly));
            ctx.EndFigure(isClosed: true);
        }
        return g;
    }

    private static StreamGeometry CreateStarGeometry(double cx, double cy, double outerR, double innerR)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(cx, cy - outerR), isFilled: true);
            ctx.LineTo(new Point(cx + innerR, cy - innerR));
            ctx.LineTo(new Point(cx + outerR, cy));
            ctx.LineTo(new Point(cx + innerR, cy + innerR));
            ctx.LineTo(new Point(cx, cy + outerR));
            ctx.LineTo(new Point(cx - innerR, cy + innerR));
            ctx.LineTo(new Point(cx - outerR, cy));
            ctx.LineTo(new Point(cx - innerR, cy - innerR));
            ctx.EndFigure(isClosed: true);
        }
        return g;
    }
}
