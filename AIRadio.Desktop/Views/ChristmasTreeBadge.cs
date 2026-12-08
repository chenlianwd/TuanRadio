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

    private static readonly (double X, double Y, bool IsRed, double Phase)[] Ornaments =
    {
        (10.3, 9.2, false, 0.0),
        (13.8, 12.6, true, 1.55),
        (9.2, 16.2, true, 3.10),
        (14.5, 16.7, false, 4.65),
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
        SyncCursor();

        AddHandler(Gestures.TappedEvent, OnBadgeTapped, RoutingStrategies.Bubble);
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
            _wobbleRemainingSeconds = 0.28;
        TreeClicked?.Invoke();
        InvalidateVisual();
    }

    private void OnBadgeTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        InvokeClick();
    }

    private void EnsureTimer()
    {
        if (_timer != null)
            return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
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
        _phaseSeconds += 0.08;
        if (_wobbleRemainingSeconds > 0)
            _wobbleRemainingSeconds = Math.Max(0, _wobbleRemainingSeconds - 0.08);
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

        var wobbleX = _wobbleRemainingSeconds > 0
            ? Math.Sin(_wobbleRemainingSeconds * 42.0) * 1.0 * (_wobbleRemainingSeconds / 0.28)
            : 0.0;

        using (context.PushTransform(Matrix.CreateTranslation(wobbleX, 0)))
        {
            var isLight = ActualThemeVariant == ThemeVariant.Light;
            var backBrush = isLight ? LightTreeBackBrush : DarkTreeBackBrush;
            var frontBrush = isLight ? LightTreeFrontBrush : DarkTreeFrontBrush;

            // 树干
            context.DrawRectangle(TrunkBrush, null, new Rect(10.6, 18.8, 2.8, 2.7), 0.8, 0.8);

            EnsureGeometries();

            // 三层极简冷杉剪影（底→中→顶，惰性实例缓存零热路径分配且规避静态渲染平台初始化顺序风险）
            context.DrawGeometry(backBrush, null, _bottomTierGeometry!);
            context.DrawGeometry(frontBrush, null, _midTierGeometry!);
            context.DrawGeometry(backBrush, null, _topTierGeometry!);

            // 树顶暖金小星
            if (!isLight)
                context.DrawEllipse(StarHaloBrush, null, new Point(12.0, 3.6), 3.0, 3.0);
            context.DrawGeometry(isLight ? LightStarGoldBrush : StarGoldBrush, null, _topStarGeometry!);

            // 4 颗慢速错峰呼吸小灯珠（静态模式柔和常亮，复用不可变画刷 + PushOpacity）
            var animate = IsMotionEnabled && !IsAnimationSuspended;
            var redBrush = isLight ? LightRedOrnamentBrush : DarkRedOrnamentBrush;
            var goldBrush = isLight ? LightGoldOrnamentBrush : DarkGoldOrnamentBrush;
            for (var i = 0; i < Ornaments.Length; i++)
            {
                var (ox, oy, isRed, phase) = Ornaments[i];
                var pulse = animate
                    ? 0.50 + 0.50 * Math.Sin(_phaseSeconds * 2.2 + phase)
                    : 0.82;
                var opacity = Math.Clamp(0.42 + 0.58 * pulse, 0.0, 1.0);
                using (context.PushOpacity(opacity))
                {
                    context.DrawEllipse(isRed ? redBrush : goldBrush, null, new Point(ox, oy), 1.15, 1.15);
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
