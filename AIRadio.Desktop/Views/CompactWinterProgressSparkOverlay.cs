using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 冬日圣诞主题简洁模式进度条前沿微光星尘叠层（IsHitTestVisible=False，零布局增高）：
/// - 非悬停态在已播进度前沿缀一颗精致四角微光星芒（避免与悬停时的 3×10 调谐针视觉重叠）；
/// - 播放或拖拽进度时向后轻轻洒出暖金与霜白微光星尘，拖拽手感呼应主舞台驯鹿雪橇星轨；
/// - 暂停且星尘消散、关闭背景动效、隐藏或非可拖曲目时自动停止定时器（0 FPS / 0 CPU）。
/// </summary>
public sealed class CompactWinterProgressSparkOverlay : Control
{
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<CompactWinterProgressSparkOverlay, double>(nameof(Progress), 0.0);

    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<CompactWinterProgressSparkOverlay, bool>(nameof(IsPlaying), false);

    public static readonly StyledProperty<bool> IsScrubberActiveProperty =
        AvaloniaProperty.Register<CompactWinterProgressSparkOverlay, bool>(nameof(IsScrubberActive), false);

    public static readonly StyledProperty<bool> IsTrackSeekableProperty =
        AvaloniaProperty.Register<CompactWinterProgressSparkOverlay, bool>(nameof(IsTrackSeekable), false);

    public static readonly StyledProperty<bool> IsMotionEnabledProperty =
        AvaloniaProperty.Register<CompactWinterProgressSparkOverlay, bool>(nameof(IsMotionEnabled), true);

    public static readonly StyledProperty<bool> IsAnimationSuspendedProperty =
        AvaloniaProperty.Register<CompactWinterProgressSparkOverlay, bool>(nameof(IsAnimationSuspended), false);

    private const int SparkCapacity = 14;

    private static readonly ImmutableSolidColorBrush DarkStarCore = new(Color.Parse("#FFFFF6DC"));
    private static readonly ImmutableSolidColorBrush DarkStarRay = new(Color.Parse("#FFF5CE7E"));
    private static readonly ImmutableSolidColorBrush DarkStarHalo = new(Color.Parse("#4CF5CE7E"));
    private static readonly ImmutableSolidColorBrush DarkSparkGold = new(Color.Parse("#FFF5CE7E"));
    private static readonly ImmutableSolidColorBrush DarkSparkSnow = new(Color.Parse("#FFEBF7FF"));

    private static readonly ImmutableSolidColorBrush LightStarCore = new(Color.Parse("#FFFFFFFF"));
    private static readonly ImmutableSolidColorBrush LightStarRay = new(Color.Parse("#FFC9830A"));
    private static readonly ImmutableSolidColorBrush LightStarHalo = new(Color.Parse("#36D99512"));
    private static readonly ImmutableSolidColorBrush LightSparkGold = new(Color.Parse("#FFC9830A"));
    private static readonly ImmutableSolidColorBrush LightSparkSnow = new(Color.Parse("#FF2B7A58"));

    private readonly SparkParticle[] _sparks = new SparkParticle[SparkCapacity];
    private readonly Random _rng = new(1227);

    private StreamGeometry? _unitStarGeometry;
    private DispatcherTimer? _timer;
    private double _elapsedSeconds;
    private double _emitAccum;
    private double _lastProgress = -1;
    private bool _isAttached;

    static CompactWinterProgressSparkOverlay()
    {
        AffectsRender<CompactWinterProgressSparkOverlay>(
            ProgressProperty,
            IsPlayingProperty,
            IsScrubberActiveProperty,
            IsTrackSeekableProperty,
            IsMotionEnabledProperty,
            IsAnimationSuspendedProperty);
    }

    public CompactWinterProgressSparkOverlay()
    {
        IsHitTestVisible = false;
        // 严格裁切在进度条区域内，防止靠左播放/拖拽时星尘飘出覆盖左侧时间数字
        ClipToBounds = true;

        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty ||
                e.Property == IsPlayingProperty ||
                e.Property == IsTrackSeekableProperty ||
                e.Property == IsMotionEnabledProperty ||
                e.Property == IsAnimationSuspendedProperty)
            {
                if (!IsVisible || !IsTrackSeekable || !IsMotionEnabled || IsAnimationSuspended)
                    ClearSparks();
                SyncTimerState();
                InvalidateVisual();
            }
            else if (e.Property == ProgressProperty)
            {
                OnProgressChanged();
            }
        };
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, Math.Clamp(value, 0.0, 1.0));
    }

    public bool IsPlaying
    {
        get => GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public bool IsScrubberActive
    {
        get => GetValue(IsScrubberActiveProperty);
        set => SetValue(IsScrubberActiveProperty, value);
    }

    public bool IsTrackSeekable
    {
        get => GetValue(IsTrackSeekableProperty);
        set => SetValue(IsTrackSeekableProperty, value);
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

    internal int ActiveSparkCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _sparks.Length; i++)
            {
                if (_sparks[i].Active)
                    count++;
            }
            return count;
        }
    }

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
        ClearSparks();
        _timer?.Stop();
    }

    private void OnProgressChanged()
    {
        var current = Progress;
        if (_lastProgress >= 0 &&
            current > 0.008 &&
            Math.Abs(current - _lastProgress) > 0.015 &&
            (IsScrubberActive || IsPlaying) &&
            IsVisible && IsTrackSeekable && IsMotionEnabled && !IsAnimationSuspended)
        {
            var w = Bounds.Width > 12 ? Bounds.Width : 96.0;
            var cy = (Bounds.Height > 0 ? Bounds.Height : 22.0) * 0.5;
            var tipX = Math.Clamp(current, 0.0, 1.0) * w;
            if (tipX >= 2.0)
                SpawnSpark(tipX - 1.5, cy);
            if (tipX >= 4.0)
                SpawnSpark(tipX - 3.5, cy);
            SyncTimerState();
        }
        _lastProgress = current;
    }

    private void ClearSparks()
    {
        Array.Clear(_sparks);
        _emitAccum = 0;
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
        var canAnimate = _isAttached && IsVisible && IsTrackSeekable && IsMotionEnabled && !IsAnimationSuspended;
        var shouldRun = canAnimate && (IsPlaying || ActiveSparkCount > 0);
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
        var w = Bounds.Width > 12 ? Bounds.Width : 96.0;
        var h = Bounds.Height > 0 ? Bounds.Height : 22.0;
        var stillActive = StepFrame(0.04, w, h);
        InvalidateVisual();
        if (!stillActive)
            _timer?.Stop();
    }

    internal bool StepFrame(double dtSeconds, double width, double height)
    {
        if (IsPlaying && IsMotionEnabled && !IsAnimationSuspended && Progress > 0.008)
        {
            _elapsedSeconds += dtSeconds;
            _emitAccum += dtSeconds;
            if (_emitAccum >= 0.14)
            {
                _emitAccum = 0;
                var tipX = Math.Clamp(Progress, 0.0, 1.0) * width;
                SpawnSpark(tipX - 1.0, height * 0.5);
            }
        }

        var anyAlive = false;
        for (var i = 0; i < _sparks.Length; i++)
        {
            if (!_sparks[i].Active)
                continue;
            ref var p = ref _sparks[i];
            p.Age += dtSeconds;
            if (p.Age >= p.Lifetime)
            {
                p.Active = false;
                continue;
            }
            p.X += p.Vx * dtSeconds;
            p.Y += p.Vy * dtSeconds;
            if (p.X < 0 || p.X > width)
            {
                p.Active = false;
                continue;
            }
            anyAlive = true;
        }

        var stillActive = anyAlive || (IsPlaying && IsMotionEnabled && !IsAnimationSuspended);
        if (!stillActive)
            _timer?.Stop();
        return stillActive;
    }

    private void SpawnSpark(double x, double y)
    {
        var slot = -1;
        var oldestAge = -1.0;
        for (var i = 0; i < _sparks.Length; i++)
        {
            if (!_sparks[i].Active)
            {
                slot = i;
                break;
            }
            if (_sparks[i].Age > oldestAge)
            {
                oldestAge = _sparks[i].Age;
                slot = i;
            }
        }
        if (slot < 0)
            return;

        _sparks[slot] = new SparkParticle
        {
            Active = true,
            X = x,
            Y = y + (_rng.NextDouble() - 0.5) * 3.0,
            Vx = -12.0 - _rng.NextDouble() * 14.0,
            Vy = (_rng.NextDouble() - 0.5) * 11.0,
            Radius = 0.85 + _rng.NextDouble() * 0.65,
            Age = 0,
            Lifetime = 0.42 + _rng.NextDouble() * 0.28,
            IsGold = _rng.NextDouble() < 0.62,
        };
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (!IsTrackSeekable || width <= 8 || height <= 4)
            return;

        var isLight = ActualThemeVariant == ThemeVariant.Light;
        var goldBrush = isLight ? LightSparkGold : DarkSparkGold;
        var snowBrush = isLight ? LightSparkSnow : DarkSparkSnow;

        // 1. 尾迹微光星尘
        for (var i = 0; i < _sparks.Length; i++)
        {
            if (!_sparks[i].Active)
                continue;
            ref readonly var p = ref _sparks[i];
            var lifeRatio = Math.Clamp(1.0 - p.Age / p.Lifetime, 0.0, 1.0);
            var alpha = lifeRatio * lifeRatio * (isLight ? 0.85 : 0.92);
            var r = p.Radius * (0.45 + 0.55 * lifeRatio);
            using (context.PushOpacity(alpha))
            {
                context.DrawEllipse(p.IsGold ? goldBrush : snowBrush, null, new Point(p.X, p.Y), r, r);
            }
        }

        // 2. 静止态进度前沿四角星芒（悬停/拖拽激活时让位给 3×10 调谐针，避免双指针叠压）
        if (IsScrubberActive || Progress <= 0.005)
            return;

        var tipX = Math.Clamp(Math.Clamp(Progress, 0.0, 1.0) * width, 2.5, Math.Max(2.5, width - 2.5));
        var cy = height * 0.5;
        var twinkle = (IsPlaying && IsMotionEnabled && !IsAnimationSuspended)
            ? 0.82 + 0.18 * Math.Sin(_elapsedSeconds * 5.2)
            : 0.85;
        var arm = 3.1 * twinkle;

        var haloBrush = isLight ? LightStarHalo : DarkStarHalo;
        var rayBrush = isLight ? LightStarRay : DarkStarRay;
        var coreBrush = isLight ? LightStarCore : DarkStarCore;
        var unitStar = EnsureUnitStarGeometry();

        using (context.PushOpacity(0.75 * twinkle))
        {
            context.DrawEllipse(haloBrush, null, new Point(tipX, cy), 4.6, 4.6);
        }

        using (context.PushTransform(Matrix.CreateScale(arm, arm) * Matrix.CreateTranslation(tipX, cy)))
        {
            context.DrawGeometry(rayBrush, null, unitStar);
        }
        context.DrawEllipse(coreBrush, null, new Point(tipX, cy), 1.0, 1.0);
    }

    private StreamGeometry EnsureUnitStarGeometry()
    {
        if (_unitStarGeometry != null)
            return _unitStarGeometry;

        const double inner = 0.34;
        var star = new StreamGeometry();
        using (var ctx = star.Open())
        {
            ctx.BeginFigure(new Point(0, -1), isFilled: true);
            ctx.LineTo(new Point(inner, -inner));
            ctx.LineTo(new Point(1, 0));
            ctx.LineTo(new Point(inner, inner));
            ctx.LineTo(new Point(0, 1));
            ctx.LineTo(new Point(-inner, inner));
            ctx.LineTo(new Point(-1, 0));
            ctx.LineTo(new Point(-inner, -inner));
            ctx.EndFigure(isClosed: true);
        }
        _unitStarGeometry = star;
        return star;
    }

    private struct SparkParticle
    {
        public bool Active;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Radius;
        public double Age;
        public double Lifetime;
        public bool IsGold;
    }
}
