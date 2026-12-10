using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 冬日圣诞主题聊天输入框顶边白色雪线与打字溅雪叠层（IsHitTestVisible=False，零布局高度占用）：
/// - 常态紧贴输入框圆角顶沿呈现柔和起伏的白色积雪线；
/// - 打字（含 Windows 中文输入法 IME 逐键）与回车发送时，地面雪线产生弹簧微振并向输入框上方溅起细小雪粒；
/// - 静止后自动停止定时器（0 FPS / 0 CPU）；关闭背景动效开关时保留静态薄雪线、停帧清粒子。
/// </summary>
public sealed class SnowLineOverlay : Control
{
    public static readonly StyledProperty<bool> IsMotionEnabledProperty =
        AvaloniaProperty.Register<SnowLineOverlay, bool>(nameof(IsMotionEnabled), true);

    private const double SnowBaseY = 29.0;
    private const double HorizontalCornerInset = 5.0;
    private const double CornerTaperWidth = 10.0;
    private const double NodeSpacing = 10.0;
    private const int MinNodeCount = 16;
    private const int MaxNodeCount = 120;
    private const int MaxSplashParticles = 64;
    private const long TypingThrottleMs = 35;

    private readonly SplashParticle[] _particles = new SplashParticle[MaxSplashParticles];
    private readonly Random _rng = new(1225);

    private SnowNode[] _nodes = Array.Empty<SnowNode>();
    private double _builtWidth;
    private DispatcherTimer? _timer;
    private long _lastTypingTickMs;
    private bool _isAttached;
    private bool _brushCacheValid;
    private bool _cachedIsLight;

    private IBrush? _snowBodyBrush;
    private SolidColorBrush? _snowShadowBrush;
    private Pen? _snowTopEdgePen;
    private SolidColorBrush? _splashCoreLightBrush;
    private SolidColorBrush[] _splashBrushes = Array.Empty<SolidColorBrush>();

    static SnowLineOverlay()
    {
        AffectsRender<SnowLineOverlay>(IsMotionEnabledProperty);
    }

    public SnowLineOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;

        ActualThemeVariantChanged += (_, _) =>
        {
            _brushCacheValid = false;
            InvalidateVisual();
        };

        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && !IsVisible)
            {
                ResetMotion();
            }
            else if (e.Property == IsMotionEnabledProperty && !IsMotionEnabled)
            {
                ResetMotion();
                InvalidateVisual();
            }
            else if (e.Property == BoundsProperty)
            {
                EnsureNodes(Bounds.Width);
            }
        };
    }

    public bool IsMotionEnabled
    {
        get => GetValue(IsMotionEnabledProperty);
        set => SetValue(IsMotionEnabledProperty, value);
    }

    internal bool IsTimerRunning => _timer?.IsEnabled == true;

    internal int ActiveParticleCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _particles.Length; i++)
            {
                if (_particles[i].Active)
                    count++;
            }
            return count;
        }
    }

    internal double MaxNodeDisplacement
    {
        get
        {
            var max = 0.0;
            for (var i = 0; i < _nodes.Length; i++)
                max = Math.Max(max, Math.Abs(_nodes[i].Displacement));
            return max;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        EnsureNodes(Bounds.Width);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        ResetMotion();
    }

    /// <summary>过滤快捷键与纯导航键，保留普通字符、退格/空格、粘贴与 Windows 中文输入法逐键（Key.ImeProcessed）。</summary>
    internal static bool ShouldTriggerTypingSplash(Key key, KeyModifiers modifiers)
    {
        if (key == Key.Enter || key == Key.None)
            return false;

        if ((modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != KeyModifiers.None)
            return key == Key.V && modifiers == KeyModifiers.Control;

        return key switch
        {
            Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
                or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
                or Key.CapsLock or Key.NumLock or Key.Scroll
                or Key.Tab or Key.Escape
                or Key.Left or Key.Right or Key.Up or Key.Down
                or Key.Home or Key.End or Key.PageUp or Key.PageDown
                or Key.Insert or Key.PrintScreen or Key.Pause
                or >= Key.F1 and <= Key.F24 => false,
            _ => true,
        };
    }

    /// <summary>按光标前字符宽度保守估算溅雪水平像素位置，零布局测量开销。</summary>
    internal static double EstimateCaretX(string? text, int caretIndex, double boxWidth)
    {
        var maxX = Math.Max(14.0, boxWidth - 14.0);
        if (string.IsNullOrEmpty(text) || caretIndex <= 0)
            return Math.Clamp(18.0, 12.0, maxX);

        var count = Math.Min(caretIndex, text.Length);
        var x = 14.0;
        for (var i = 0; i < count; i++)
            x += text[i] <= 0x7F ? 7.6 : 13.5;

        return Math.Clamp(x, 12.0, maxX);
    }

    /// <summary>响应单次打字击键（带 35ms 节流防长按连发过密）。</summary>
    public void TriggerTypingSplash(double pixelX)
    {
        if (!IsVisible || !IsMotionEnabled)
            return;

        var now = Environment.TickCount64;
        if (now - _lastTypingTickMs < TypingThrottleMs)
            return;
        _lastTypingTickMs = now;

        EmitSplashAt(pixelX, count: 6, isSendBurst: false);
    }

    /// <summary>响应回车发送消息：沿雪线全宽抖落一簇轻盈雪雾。</summary>
    public void TriggerSendBurst()
    {
        if (!IsVisible || !IsMotionEnabled)
            return;

        var width = Bounds.Width > 24 ? Bounds.Width : 360.0;
        EnsureNodes(width);

        for (var i = 0; i < 14; i++)
        {
            var ratio = 0.08 + 0.84 * (i / 13.0);
            var px = ratio * width + (_rng.NextDouble() - 0.5) * 14.0;
            SpawnParticle(px, width, strong: true);
        }

        for (var i = 1; i < _nodes.Length - 1; i += 2)
            _nodes[i].Velocity -= 0.75 + _rng.NextDouble() * 0.55;

        StartMotionTimer();
        InvalidateVisual();
    }

    internal void EmitSplashAt(double pixelX, int count, bool isSendBurst)
    {
        if (!IsVisible || !IsMotionEnabled)
            return;

        var width = Bounds.Width > 24 ? Bounds.Width : 360.0;
        EnsureNodes(width);
        var clampedX = Math.Clamp(pixelX, 10.0, Math.Max(10.0, width - 10.0));

        for (var i = 0; i < count; i++)
            SpawnParticle(clampedX + (_rng.NextDouble() - 0.5) * 16.0, width, strong: isSendBurst);

        // 施加局部弹簧竖向冲量，形成地面雪线被敲震微跳的涟漪
        if (_nodes.Length >= 3)
        {
            var centerIdx = (int)Math.Round(clampedX / width * (_nodes.Length - 1));
            for (var d = -2; d <= 2; d++)
            {
                var idx = centerIdx + d;
                if (idx <= 0 || idx >= _nodes.Length - 1)
                    continue;
                var falloff = d == 0 ? 1.0 : d is -1 or 1 ? 0.62 : 0.28;
                _nodes[idx].Velocity -= (1.15 + _rng.NextDouble() * 0.45) * falloff;
            }
        }

        StartMotionTimer();
        InvalidateVisual();
    }

    public void ResetMotion()
    {
        _timer?.Stop();
        Array.Clear(_particles);
        for (var i = 0; i < _nodes.Length; i++)
        {
            _nodes[i].Displacement = 0;
            _nodes[i].Velocity = 0;
        }
    }

    private void StartMotionTimer()
    {
        if (!_isAttached || !IsVisible || !IsMotionEnabled)
            return;
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var stillActive = StepFrame();
        InvalidateVisual();
        if (!stillActive)
            _timer?.Stop();
    }

    /// <summary>推进一帧物理仿真；返回 true 表示仍有运动，false 表示已静止收敛可停帧。</summary>
    internal bool StepFrame()
    {
        var hasMotion = false;
        var width = Bounds.Width > 24 ? Bounds.Width : (_builtWidth > 24 ? _builtWidth : 360.0);
        EnsureNodes(width);

        // 1. 弹簧-质点雪线更新（含相邻节点耦合，传播轻微涟漪）
        if (_nodes.Length >= 3)
        {
            Span<double> nextDisp = _nodes.Length <= MaxNodeCount
                ? stackalloc double[_nodes.Length]
                : new double[_nodes.Length];

            for (var i = 1; i < _nodes.Length - 1; i++)
            {
                var dy = _nodes[i].Displacement;
                var vy = _nodes[i].Velocity;
                var neighborAvg = 0.5 * (_nodes[i - 1].Displacement + _nodes[i + 1].Displacement);
                var acc = -0.26 * dy - 0.19 * vy + 0.12 * (neighborAvg - dy);
                vy += acc;
                dy = Math.Clamp(dy + vy, -5.5, 2.2);
                _nodes[i].Velocity = vy;
                nextDisp[i] = dy;

                if (Math.Abs(dy) > 0.03 || Math.Abs(vy) > 0.03)
                    hasMotion = true;
            }

            for (var i = 1; i < _nodes.Length - 1; i++)
                _nodes[i].Displacement = hasMotion ? nextDisp[i] : 0;

            if (!hasMotion)
            {
                for (var i = 1; i < _nodes.Length - 1; i++)
                    _nodes[i].Velocity = 0;
            }
        }

        // 2. 飞溅雪粒抛物线更新
        for (var i = 0; i < _particles.Length; i++)
        {
            ref var p = ref _particles[i];
            if (!p.Active)
                continue;

            p.X += p.Vx;
            p.Y += p.Vy;
            p.Vx *= 0.985;
            p.Vy += 0.16;
            p.Age += 1.0;

            if (p.Y >= SnowBaseY - 1.0 && p.Vy > 0)
            {
                p.Active = false;
                continue;
            }

            if (p.Age > p.MaxAge || p.X < -6 || p.X > width + 6)
            {
                p.Active = false;
                continue;
            }

            hasMotion = true;
        }

        return hasMotion;
    }

    private void SpawnParticle(double x, double width, bool strong)
    {
        var slot = -1;
        for (var i = 0; i < _particles.Length; i++)
        {
            if (!_particles[i].Active)
            {
                slot = i;
                break;
            }
        }
        if (slot < 0)
            slot = _rng.Next(_particles.Length);

        var ridgeH = SampleBaseHeight(x, width);
        _particles[slot] = new SplashParticle
        {
            Active = true,
            X = Math.Clamp(x, 6.0, Math.Max(6.0, width - 6.0)),
            Y = SnowBaseY - ridgeH,
            Vx = (_rng.NextDouble() - 0.5) * (strong ? 2.6 : 2.1),
            Vy = -(strong ? 2.1 + _rng.NextDouble() * 2.0 : 1.8 + _rng.NextDouble() * 1.8),
            Radius = 1.0 + _rng.NextDouble() * 1.35,
            BaseAlpha = 0.72 + _rng.NextDouble() * 0.26,
            Age = 0,
            MaxAge = 36 + _rng.Next(18),
        };
    }

    private void EnsureNodes(double width)
    {
        if (width <= 20)
            return;
        if (_nodes.Length > 0 && Math.Abs(width - _builtWidth) < 2.0)
            return;

        _builtWidth = width;
        var startX = Math.Min(HorizontalCornerInset, width * 0.15);
        var span = Math.Max(10.0, width - startX * 2.0);
        var count = Math.Clamp((int)Math.Round(span / NodeSpacing) + 1, MinNodeCount, MaxNodeCount);
        _nodes = new SnowNode[count];
        for (var i = 0; i < count; i++)
        {
            var x = startX + span * i / (count - 1);
            _nodes[i] = new SnowNode
            {
                X = x,
                BaseHeight = SampleBaseHeight(x, width),
            };
        }
    }

    private static double SampleBaseHeight(double x, double width)
    {
        if (width <= 1)
            return 2.5;
        var startX = Math.Min(HorizontalCornerInset, width * 0.15);
        var span = Math.Max(1.0, width - startX * 2.0);
        var localX = Math.Clamp(x - startX, 0.0, span);
        var u = localX / span;
        // 确定性柔和积雪轮廓（类似 Antigravity 输入框上沿有机积雪起伏）
        var ridge = 2.6
            + 0.75 * Math.Sin(u * Math.PI * 5.0 + 0.4)
            + 0.50 * Math.Sin(u * Math.PI * 11.0 + 1.7)
            + 0.30 * Math.Sin(u * Math.PI * 19.0 + 2.9);

        // 两端贴合 TextBox CornerRadius=6 柔和收细至 0，避免方形底角探出圆角外
        var edgeDist = Math.Min(localX, span - localX);
        if (edgeDist < CornerTaperWidth)
        {
            var t = Math.Clamp(edgeDist / CornerTaperWidth, 0.0, 1.0);
            ridge *= t * t * (3.0 - 2.0 * t);
        }

        return Math.Clamp(ridge, 0.0, 4.6);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        if (width <= 20)
            return;

        EnsureNodes(width);
        EnsureBrushes();
        if (_snowBodyBrush == null || _nodes.Length < 2)
            return;

        // 0. 浅色模式下先在雪线底部画一层极柔和的冷蓝微投影，让白色积雪在浅底输入框上立体浮起
        if (_snowShadowBrush != null)
        {
            var shadowGeometry = new StreamGeometry();
            using (var ctx = shadowGeometry.Open())
            {
                var bottomY = SnowBaseY + 2.1;
                var last = _nodes.Length - 1;
                ctx.BeginFigure(new Point(_nodes[0].X, NodeTopY(0) + 1.2), isFilled: true);
                for (var i = 1; i < _nodes.Length; i++)
                {
                    var prevX = _nodes[i - 1].X;
                    var prevY = NodeTopY(i - 1) + 1.2;
                    var currX = _nodes[i].X;
                    var currY = NodeTopY(i) + 1.2;
                    ctx.QuadraticBezierTo(new Point(prevX, prevY), new Point((prevX + currX) * 0.5, (prevY + currY) * 0.5));
                }
                ctx.LineTo(new Point(_nodes[last].X, NodeTopY(last) + 1.2));
                ctx.LineTo(new Point(_nodes[last].X - 1.5, bottomY));
                ctx.LineTo(new Point(_nodes[0].X + 1.5, bottomY));
                ctx.EndFigure(isClosed: true);
            }
            context.DrawGeometry(_snowShadowBrush, null, shadowGeometry);
        }

        // 1. 绘制贴合输入框圆角顶沿的柔性白色积雪带（填充与上缘高光分离，两端收拢到零厚度贴合 CornerRadius=6）
        var fillGeometry = new StreamGeometry();
        using (var ctx = fillGeometry.Open())
        {
            var bottomY = SnowBaseY + 0.8;
            var last = _nodes.Length - 1;
            ctx.BeginFigure(new Point(_nodes[0].X, NodeTopY(0)), isFilled: true);

            for (var i = 1; i < _nodes.Length; i++)
            {
                var prevX = _nodes[i - 1].X;
                var prevY = NodeTopY(i - 1);
                var currX = _nodes[i].X;
                var currY = NodeTopY(i);
                var midX = (prevX + currX) * 0.5;
                var midY = (prevY + currY) * 0.5;
                ctx.QuadraticBezierTo(new Point(prevX, prevY), new Point(midX, midY));
            }

            ctx.LineTo(new Point(_nodes[last].X, NodeTopY(last)));
            ctx.LineTo(new Point(_nodes[last].X - 2.0, bottomY));
            ctx.LineTo(new Point(_nodes[0].X + 2.0, bottomY));
            ctx.EndFigure(isClosed: true);
        }
        context.DrawGeometry(_snowBodyBrush, null, fillGeometry);

        if (_snowTopEdgePen != null)
        {
            var crestGeometry = new StreamGeometry();
            using (var ctx = crestGeometry.Open())
            {
                ctx.BeginFigure(new Point(_nodes[0].X, NodeTopY(0)), isFilled: false);
                for (var i = 1; i < _nodes.Length; i++)
                {
                    var prevX = _nodes[i - 1].X;
                    var prevY = NodeTopY(i - 1);
                    var currX = _nodes[i].X;
                    var currY = NodeTopY(i);
                    var midX = (prevX + currX) * 0.5;
                    var midY = (prevY + currY) * 0.5;
                    ctx.QuadraticBezierTo(new Point(prevX, prevY), new Point(midX, midY));
                }
                var last = _nodes.Length - 1;
                ctx.LineTo(new Point(_nodes[last].X, NodeTopY(last)));
                ctx.EndFigure(isClosed: false);
            }
            context.DrawGeometry(null, _snowTopEdgePen, crestGeometry);
        }

        // 2. 绘制弹跳飞溅的细小雪粒（浅色下外圈清透冰晶蓝 + 较大粒叠纯白亮芯，清晰不发灰）
        for (var i = 0; i < _particles.Length; i++)
        {
            ref readonly var p = ref _particles[i];
            if (!p.Active)
                continue;
            var lifeFade = Math.Clamp(1.0 - p.Age / p.MaxAge, 0.0, 1.0);
            var alpha = p.BaseAlpha * lifeFade;
            var brush = PickSplashBrush(alpha);
            if (brush != null)
            {
                var center = new Point(p.X, p.Y);
                context.DrawEllipse(brush, null, center, p.Radius, p.Radius);
                if (_cachedIsLight && _splashCoreLightBrush != null && p.Radius >= 1.15 && alpha > 0.30)
                {
                    var innerR = p.Radius * 0.48;
                    context.DrawEllipse(_splashCoreLightBrush, null, center, innerR, innerR);
                }
            }
        }
    }

    private double NodeTopY(int index)
    {
        var top = SnowBaseY - _nodes[index].BaseHeight + _nodes[index].Displacement;
        return Math.Clamp(top, SnowBaseY - 9.5, SnowBaseY + 0.5);
    }

    private SolidColorBrush? PickSplashBrush(double alpha)
    {
        if (_splashBrushes.Length == 0)
            return null;
        var idx = (int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * (_splashBrushes.Length - 1));
        return idx <= 0 ? null : _splashBrushes[Math.Clamp(idx, 1, _splashBrushes.Length - 1)];
    }

    private void EnsureBrushes()
    {
        var isLight = ActualThemeVariant == ThemeVariant.Light;
        if (_brushCacheValid && _cachedIsLight == isLight)
            return;

        _cachedIsLight = isLight;
        if (isLight)
        {
            // 浅色档：顶部纯白受光面 + 底部淡冰蓝背光体积 + 柔和投影 + 清晰冰蓝描边，彻底告别白叠白
            _snowShadowBrush = new SolidColorBrush(Color.Parse("#364A6B82"));
            _snowBodyBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#FFFFFFFF"), 0.0),
                    new GradientStop(Color.Parse("#FFEBF4FA"), 0.62),
                    new GradientStop(Color.Parse("#FFD4E7F4"), 1.0),
                },
            };
            _snowTopEdgePen = new Pen(new SolidColorBrush(Color.Parse("#AA4A7290")), 1.05);
            _splashCoreLightBrush = new SolidColorBrush(Color.Parse("#DCFFFFFF"));
        }
        else
        {
            _snowShadowBrush = null;
            _snowBodyBrush = new SolidColorBrush(Color.Parse("#EAEFF7FF"));
            _snowTopEdgePen = new Pen(new SolidColorBrush(Color.Parse("#CCFFFFFF")), 0.9);
            _splashCoreLightBrush = null;
        }

        var splashColor = isLight ? Color.Parse("#FF3A6B8E") : Color.Parse("#FFF4FAFF");
        _splashBrushes = new SolidColorBrush[12];
        for (var i = 0; i < _splashBrushes.Length; i++)
        {
            var a = (byte)Math.Clamp(Math.Round(255.0 * i / (_splashBrushes.Length - 1)), 0, 255);
            _splashBrushes[i] = new SolidColorBrush(Color.FromArgb(a, splashColor.R, splashColor.G, splashColor.B));
        }

        _brushCacheValid = true;
    }

    private struct SnowNode
    {
        public double X;
        public double BaseHeight;
        public double Displacement;
        public double Velocity;
    }

    private struct SplashParticle
    {
        public bool Active;
        public double X, Y;
        public double Vx, Vy;
        public double Radius;
        public double BaseAlpha;
        public double Age;
        public double MaxAge;
    }
}
