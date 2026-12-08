using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 冬日圣诞主题舞台顶沿暖光圣诞小灯串（IsHitTestVisible=False，位于频谱与时钟上方 0..16px 净空带）：
/// - 轻垂三段弧形暗线 + 13 颗香槟金/浆果红/霜白/冷杉绿迷你复古灯泡与柔和光晕；
/// - 缓慢错峰呼吸，点击左下角小圣诞树时同步触发从左向右扫过的欢快闪烁波（TriggerFestiveFlash）；
/// - 关闭背景动效或最小化/简洁模式时停帧并保持柔和静态常亮，零后台耗电。
/// </summary>
public sealed class FairyLightsOverlay : Control
{
    public static readonly StyledProperty<bool> IsMotionEnabledProperty =
        AvaloniaProperty.Register<FairyLightsOverlay, bool>(nameof(IsMotionEnabled), true);

    public static readonly StyledProperty<bool> IsAnimationSuspendedProperty =
        AvaloniaProperty.Register<FairyLightsOverlay, bool>(nameof(IsAnimationSuspended), false);

    private const int BulbCount = 13;
    private const double FlashDurationSeconds = 1.45;

    private static readonly ImmutableSolidColorBrush DarkWireBrush = new(Color.Parse("#447A9688"));
    private static readonly ImmutableSolidColorBrush LightWireBrush = new(Color.Parse("#555D7A6C"));
    private static readonly ImmutableSolidColorBrush SocketDarkBrush = new(Color.Parse("#FF3A4D44"));
    private static readonly ImmutableSolidColorBrush SocketLightBrush = new(Color.Parse("#FF4E665A"));

    private static readonly ImmutableSolidColorBrush[] DarkBulbBrushes =
    {
        new(Color.Parse("#FFFFDC82")), // 香槟暖金
        new(Color.Parse("#FFFF6B73")), // 冬青浆果红
        new(Color.Parse("#FFEBF7FF")), // 霜雪暖白
        new(Color.Parse("#FF6CE6B2")), // 冷杉翡翠绿
    };

    private static readonly ImmutableSolidColorBrush[] DarkHaloBrushes =
    {
        new(Color.Parse("#38FFD87A")),
        new(Color.Parse("#34FF636B")),
        new(Color.Parse("#30EBF7FF")),
        new(Color.Parse("#306CE6B2")),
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

    private Pen? _darkWirePen;
    private Pen? _lightWirePen;
    private StreamGeometry? _wireGeometry;
    private double _wireBuiltWidth;
    private DispatcherTimer? _timer;
    private double _elapsedSeconds;
    private double _flashRemainingSeconds;
    private bool _isAttached;

    static FairyLightsOverlay()
    {
        AffectsRender<FairyLightsOverlay>(IsMotionEnabledProperty, IsAnimationSuspendedProperty);
    }

    public FairyLightsOverlay()
    {
        IsHitTestVisible = false;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty ||
                e.Property == IsMotionEnabledProperty ||
                e.Property == IsAnimationSuspendedProperty)
            {
                if (!IsVisible || !IsMotionEnabled || IsAnimationSuspended)
                    _flashRemainingSeconds = 0;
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
    internal bool IsFlashing => _flashRemainingSeconds > 0;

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
        _flashRemainingSeconds = 0;
        _timer?.Stop();
    }

    /// <summary>摇圣诞树联动彩蛋：从左到右扫过一轮温暖闪亮波。</summary>
    public void TriggerFestiveFlash()
    {
        if (!IsVisible || !IsMotionEnabled || IsAnimationSuspended)
            return;
        _flashRemainingSeconds = FlashDurationSeconds;
        EnsureTimer();
        SyncTimerState();
        InvalidateVisual();
    }

    private void EnsureTimer()
    {
        if (_timer != null)
            return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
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
        _elapsedSeconds += 0.05;
        if (_flashRemainingSeconds > 0)
            _flashRemainingSeconds = Math.Max(0, _flashRemainingSeconds - 0.05);
        InvalidateVisual();
    }

    private static double SampleWireY(double normX)
    {
        // 三段轻盈垂挂弧线（x=0, 1/3, 2/3, 1 处贴顶固定，中间垂落约 9px）
        var seg = (normX * 3.0) % 1.0;
        var sag = 4.0 * seg * (1.0 - seg);
        return 1.5 + sag * 8.2;
    }

    private void EnsureWireGeometry(double width)
    {
        if (_wireGeometry != null && Math.Abs(width - _wireBuiltWidth) < 2.0)
            return;

        _wireBuiltWidth = width;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            const int steps = 48;
            ctx.BeginFigure(new Point(0, SampleWireY(0)), isFilled: false);
            for (var i = 1; i <= steps; i++)
            {
                var u = i / (double)steps;
                ctx.LineTo(new Point(u * width, SampleWireY(u)));
            }
            ctx.EndFigure(isClosed: false);
        }
        _wireGeometry = g;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        if (width <= 40)
            return;

        EnsureWireGeometry(width);
        var isLight = ActualThemeVariant == ThemeVariant.Light;
        var wirePen = isLight
            ? (_lightWirePen ??= new Pen(LightWireBrush, 1.0))
            : (_darkWirePen ??= new Pen(DarkWireBrush, 1.0));
        context.DrawGeometry(null, wirePen, _wireGeometry!);

        var socketBrush = isLight ? SocketLightBrush : SocketDarkBrush;
        var bulbPalette = isLight ? LightBulbBrushes : DarkBulbBrushes;
        var haloPalette = isLight ? LightHaloBrushes : DarkHaloBrushes;
        var animate = IsMotionEnabled && !IsAnimationSuspended;
        var flashProgress = _flashRemainingSeconds > 0
            ? 1.0 - _flashRemainingSeconds / FlashDurationSeconds
            : -1.0;

        for (var i = 0; i < BulbCount; i++)
        {
            var u = (i + 0.5) / BulbCount;
            var bx = u * width;
            var wy = SampleWireY(u);
            var by = wy + 3.0;

            var colorIdx = i % bulbPalette.Length;
            var basePulse = animate
                ? 0.50 + 0.50 * Math.Sin(_elapsedSeconds * 1.9 + i * 0.95)
                : 0.78;

            // 摇树闪烁波：从左到右逐颗扫亮
            var flashBoost = 0.0;
            if (flashProgress >= 0)
            {
                var dist = Math.Abs(u - flashProgress * 1.25);
                if (dist < 0.28)
                    flashBoost = Math.Cos(dist / 0.28 * Math.PI * 0.5);
            }

            var intensity = Math.Clamp(0.45 + 0.55 * basePulse + flashBoost * 0.65, 0.0, 1.0);
            var haloR = (isLight ? 4.4 : 6.0) + flashBoost * 2.4;

            // 小灯座
            context.DrawRectangle(socketBrush, null, new Rect(bx - 1.1, wy - 0.3, 2.2, 1.8), 0.4, 0.4);

            // 外柔光晕
            using (context.PushOpacity(intensity))
            {
                context.DrawEllipse(haloPalette[colorIdx], null, new Point(bx, by), haloR, haloR);
            }

            // 玻璃小灯泡
            var bulbR = 2.0 + flashBoost * 0.45;
            using (context.PushOpacity(0.58 + 0.42 * intensity))
            {
                context.DrawEllipse(bulbPalette[colorIdx], null, new Point(bx, by), bulbR, bulbR * 1.15);
            }
        }
    }
}
