using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 冬日圣诞主题歌曲进度条上方「复古像素驯鹿拉圣诞雪橇」叠层（IsHitTestVisible=False，零布局增高）：
/// - 24×10 复古像素立绘（礼物袋 + 圣诞老人红金雪橇 + 金色缰绳 + 红鼻发光鲁道夫驯鹿），
///   严格沿歌曲播放进度（0..1）平滑滑行，并在进度条悬停/拖拽上浮时同步抬升 4px；
/// - 播放中驯鹿四腿两帧小跑 + 轻微颠簸，身后洒出暖金与霜白微光星尘；
/// - 暂停且星尘消散后自动停止定时器（0 FPS / 0 CPU），直播流或无总时长自动隐藏。
/// </summary>
public sealed class SleighProgressOverlay : Control
{
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<SleighProgressOverlay, double>(nameof(Progress), 0.0);

    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<SleighProgressOverlay, bool>(nameof(IsPlaying), false);

    public static readonly StyledProperty<bool> IsScrubberActiveProperty =
        AvaloniaProperty.Register<SleighProgressOverlay, bool>(nameof(IsScrubberActive), false);

    public static readonly StyledProperty<bool> IsTrackSeekableProperty =
        AvaloniaProperty.Register<SleighProgressOverlay, bool>(nameof(IsTrackSeekable), false);

    public static readonly StyledProperty<bool> IsMotionEnabledProperty =
        AvaloniaProperty.Register<SleighProgressOverlay, bool>(nameof(IsMotionEnabled), true);

    public static readonly StyledProperty<bool> IsAnimationSuspendedProperty =
        AvaloniaProperty.Register<SleighProgressOverlay, bool>(nameof(IsAnimationSuspended), false);

    private const int SpriteCols = 24;
    private const int SpriteRows = 10;
    private const double PixelCell = 1.4;
    private const double SpriteWidth = SpriteCols * PixelCell;   // 33.6px
    private const double SpriteHeight = SpriteRows * PixelCell;  // 14.0px
    private const int TrailCapacity = 24;

    // 24×10 像素雪橇+驯鹿（朝右奔跑）：
    // W=白绒/胡子/尾, R=红帽/雪橇身, D=深红阴影, S=脸, E=绿礼物, G=金饰/雪橇板,
    // H=金色缰绳, B=驯鹿棕, L=驯鹿浅腹, A=鹿角, N=红鼻头, K=蹄/深轮廓
    private static readonly string[] Frame0Extended =
    [
        "....W..............A.A..",
        "...RRR..............A.A.",
        "...WWW.............AAA..",
        "..E.SW.............BBB..",
        ".EERWW....HHH.....BBBBBN",
        ".DRRRRRR...HH...BBBBBB..",
        "..RRRRRRR...H..WBBLLBB..",
        "...GGGGGG......BB...BB..",
        ".G..G..G......B.......B.",
        "..GGGGGGGG...K.........K",
    ];

    private static readonly string[] Frame1Tucked =
    [
        "....W..............A.A..",
        "...RRR..............A.A.",
        "...WWW.............AAA..",
        "..E.SW.............BBB..",
        ".EERWW....HHH.....BBBBBN",
        ".DRRRRRR...HH...BBBBBB..",
        "..RRRRRRR...H..WBBLLBB..",
        "...GGGGGG......BB...BB..",
        ".G..G..G........B...B...",
        "..GGGGGGGG.......K.K....",
    ];

    private static readonly ImmutableSolidColorBrush DarkRed = new(Color.Parse("#FFE43B4D"));
    private static readonly ImmutableSolidColorBrush DarkDeepRed = new(Color.Parse("#FFA61C2E"));
    private static readonly ImmutableSolidColorBrush DarkGold = new(Color.Parse("#FFF5CE7E"));
    private static readonly ImmutableSolidColorBrush DarkWhite = new(Color.Parse("#FFFFFBF5"));
    private static readonly ImmutableSolidColorBrush DarkSkin = new(Color.Parse("#FFF6CEB0"));
    private static readonly ImmutableSolidColorBrush DarkGift = new(Color.Parse("#FF42C480"));
    private static readonly ImmutableSolidColorBrush DarkReins = new(Color.Parse("#FFD9B266"));
    private static readonly ImmutableSolidColorBrush DarkDeer = new(Color.Parse("#FFC9854C"));
    private static readonly ImmutableSolidColorBrush DarkDeerLight = new(Color.Parse("#FFE7B47E"));
    private static readonly ImmutableSolidColorBrush DarkAntler = new(Color.Parse("#FFECD09C"));
    private static readonly ImmutableSolidColorBrush DarkHoof = new(Color.Parse("#FF3A241A"));
    private static readonly ImmutableSolidColorBrush RudolphNose = new(Color.Parse("#FFFF3B47"));
    private static readonly ImmutableSolidColorBrush RudolphNoseHalo = new(Color.Parse("#66FF4A58"));

    private static readonly ImmutableSolidColorBrush LightRed = new(Color.Parse("#FFC41E32"));
    private static readonly ImmutableSolidColorBrush LightDeepRed = new(Color.Parse("#FF8C1424"));
    private static readonly ImmutableSolidColorBrush LightGold = new(Color.Parse("#FFC78610"));
    private static readonly ImmutableSolidColorBrush LightWhite = new(Color.Parse("#FFFFFFFF"));
    private static readonly ImmutableSolidColorBrush LightSkin = new(Color.Parse("#FFEAB995"));
    private static readonly ImmutableSolidColorBrush LightGift = new(Color.Parse("#FF1C7E4B"));
    private static readonly ImmutableSolidColorBrush LightReins = new(Color.Parse("#FF9C6E1E"));
    private static readonly ImmutableSolidColorBrush LightDeer = new(Color.Parse("#FF9E5D28"));
    private static readonly ImmutableSolidColorBrush LightDeerLight = new(Color.Parse("#FFC88B52"));
    private static readonly ImmutableSolidColorBrush LightAntler = new(Color.Parse("#FF7D5224"));
    private static readonly ImmutableSolidColorBrush LightHoof = new(Color.Parse("#FF2B1B13"));

    private static readonly ImmutableSolidColorBrush DarkSparkGold = new(Color.Parse("#FFF5CE7E"));
    private static readonly ImmutableSolidColorBrush DarkSparkSnow = new(Color.Parse("#FFF2F8FF"));
    private static readonly ImmutableSolidColorBrush LightSparkGold = new(Color.Parse("#FFD08308"));
    private static readonly ImmutableSolidColorBrush LightSparkSnow = new(Color.Parse("#FF3C7196"));
    private static readonly ImmutableSolidColorBrush LightSpriteShadow = new(Color.Parse("#2C2E4A60"));

    private readonly TrailSpark[] _trail = new TrailSpark[TrailCapacity];
    private readonly Random _rng = new(1224);

    private DispatcherTimer? _timer;
    private double _elapsedSeconds;
    private double _sparkEmitAccum;
    private double _lastProgress = -1;
    private bool _isAttached;

    static SleighProgressOverlay()
    {
        AffectsRender<SleighProgressOverlay>(
            ProgressProperty,
            IsPlayingProperty,
            IsScrubberActiveProperty,
            IsTrackSeekableProperty,
            IsMotionEnabledProperty,
            IsAnimationSuspendedProperty);
    }

    public SleighProgressOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;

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
                    ClearTrail();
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
    internal int ActiveTrailCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _trail.Length; i++)
            {
                if (_trail[i].Active)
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
        ClearTrail();
        _timer?.Stop();
    }

    internal double ComputeSpriteLeft(double width)
    {
        if (width <= SpriteWidth + 4)
            return 2.0;
        // 以驯鹿红鼻接近进度条前沿对齐，同时钳制在容器内不裁边
        var rawLeft = Math.Clamp(Progress, 0.0, 1.0) * width - (SpriteWidth - 2.0);
        return Math.Clamp(rawLeft, 2.0, width - SpriteWidth - 2.0);
    }

    private void OnProgressChanged()
    {
        var current = Progress;
        if (_lastProgress >= 0 && Math.Abs(current - _lastProgress) > 0.012 &&
            (IsScrubberActive || IsPlaying) &&
            IsVisible && IsTrackSeekable && IsMotionEnabled && !IsAnimationSuspended)
        {
            // 拖拽或播放跳转进度时洒出两颗魔法星尘（暂停态切歌归零不误启定时器）
            var w = Bounds.Width > 40 ? Bounds.Width : 600.0;
            var left = ComputeSpriteLeft(w);
            var baseY = ComputeSpriteTop(Bounds.Height > 0 ? Bounds.Height : 24.0) + SpriteHeight - 2.0;
            SpawnTrailSpark(left + 3.0, baseY);
            SpawnTrailSpark(left + 6.0, baseY - 2.0);
            SyncTimerState();
        }
        _lastProgress = current;
    }

    private void ClearTrail()
    {
        Array.Clear(_trail);
        _sparkEmitAccum = 0;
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
        var shouldRun = canAnimate && (IsPlaying || ActiveTrailCount > 0);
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
        var w = Bounds.Width > 40 ? Bounds.Width : 600.0;
        var h = Bounds.Height > 0 ? Bounds.Height : 24.0;
        var stillActive = StepFrame(0.04, w, h);
        InvalidateVisual();
        if (!stillActive)
            _timer?.Stop();
    }

    internal bool StepFrame(double dtSeconds, double width, double height)
    {
        var frameScale = Math.Clamp(dtSeconds / 0.04, 0.25, 2.5);
        if (IsPlaying && IsMotionEnabled && !IsAnimationSuspended)
        {
            _elapsedSeconds += dtSeconds;
            _sparkEmitAccum += dtSeconds;
            if (_sparkEmitAccum >= 0.085)
            {
                _sparkEmitAccum = 0;
                var left = ComputeSpriteLeft(width);
                var baseY = ComputeSpriteTop(height) + SpriteHeight - 1.5;
                SpawnTrailSpark(left + 2.0, baseY);
            }
        }

        var anyTrail = false;
        for (var i = 0; i < _trail.Length; i++)
        {
            ref var s = ref _trail[i];
            if (!s.Active)
                continue;
            s.X += s.Vx * frameScale;
            s.Y += s.Vy * frameScale;
            s.Age += dtSeconds;
            if (s.Age >= s.MaxAge || s.X < -4 || s.X > width + 4)
            {
                s.Active = false;
                continue;
            }
            anyTrail = true;
        }

        var stillActive = (IsPlaying && IsVisible && IsTrackSeekable && IsMotionEnabled && !IsAnimationSuspended) || anyTrail;
        if (!stillActive)
            _timer?.Stop();
        return stillActive;
    }

    private void SpawnTrailSpark(double x, double y)
    {
        var slot = -1;
        for (var i = 0; i < _trail.Length; i++)
        {
            if (!_trail[i].Active)
            {
                slot = i;
                break;
            }
        }
        if (slot < 0)
            slot = _rng.Next(_trail.Length);

        _trail[slot] = new TrailSpark
        {
            Active = true,
            X = x + (_rng.NextDouble() - 0.5) * 3.0,
            Y = y + (_rng.NextDouble() - 0.5) * 4.0,
            Vx = -0.45 - _rng.NextDouble() * 0.55,
            Vy = -0.18 + (_rng.NextDouble() - 0.5) * 0.25,
            Radius = 0.85 + _rng.NextDouble() * 0.85,
            IsGold = _rng.Next(3) != 0,
            Age = 0,
            MaxAge = 0.42 + _rng.NextDouble() * 0.26,
        };
    }

    private double ComputeSpriteTop(double height)
    {
        // 静止态贴底边 2px 进度光带正上方，悬停/拖拽进度条抬升 4px 时同步上移 4px
        var lift = IsScrubberActive ? 4.5 : 0.5;
        return Math.Max(0, height - SpriteHeight - lift);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!IsTrackSeekable || Bounds.Width <= SpriteWidth + 8 || Bounds.Height <= 4)
            return;

        var isLight = ActualThemeVariant == ThemeVariant.Light;
        var width = Bounds.Width;
        var height = Bounds.Height;

        // 1. 雪橇身后渐隐暖金/霜白星尘
        var sparkGold = isLight ? LightSparkGold : DarkSparkGold;
        var sparkSnow = isLight ? LightSparkSnow : DarkSparkSnow;
        for (var i = 0; i < _trail.Length; i++)
        {
            ref readonly var s = ref _trail[i];
            if (!s.Active)
                continue;
            var alpha = Math.Clamp(1.0 - s.Age / s.MaxAge, 0.0, 1.0) * 0.85;
            using (context.PushOpacity(alpha))
            {
                context.DrawEllipse(s.IsGold ? sparkGold : sparkSnow, null, new Point(s.X, s.Y), s.Radius, s.Radius);
            }
        }

        // 2. 像素驯鹿拉圣诞雪橇（播放中两帧小跑 + 轻微上下颠簸；暂停乖乖立定）
        var running = IsPlaying && IsMotionEnabled && !IsAnimationSuspended;
        var strideFrame = running && ((int)(_elapsedSeconds / 0.15) % 2 == 1);
        var bobY = running && !strideFrame ? -0.9 : 0.0;
        var left = ComputeSpriteLeft(width);
        var top = ComputeSpriteTop(height) + bobY;
        var rows = strideFrame ? Frame1Tucked : Frame0Extended;

        // 鲁道夫红鼻柔光晕（位于 x=23, y=4）
        var noseX = left + 23.5 * PixelCell;
        var noseY = top + 4.5 * PixelCell;
        if (!isLight)
            context.DrawEllipse(RudolphNoseHalo, null, new Point(noseX, noseY), 3.0, 3.0);

        // 浅色模式下先绘制极轻柔像素底影，让圣诞老人白胡子/白帽檐与驯鹿轮廓在浅色进度栏上立体不发虚
        if (isLight)
        {
            for (var y = 0; y < SpriteRows; y++)
            {
                var row = rows[y];
                var py = top + y * PixelCell + 0.7;
                var x = 0;
                while (x < SpriteCols)
                {
                    if (row[x] == '.')
                    {
                        x++;
                        continue;
                    }
                    var start = x;
                    while (x < SpriteCols && row[x] != '.')
                        x++;
                    var px = left + start * PixelCell + 0.7;
                    var pw = (x - start) * PixelCell;
                    context.DrawRectangle(LightSpriteShadow, null, new Rect(px, py, pw, PixelCell));
                }
            }
        }

        for (var y = 0; y < SpriteRows; y++)
        {
            var row = rows[y];
            var py = top + y * PixelCell;
            var x = 0;
            while (x < SpriteCols)
            {
                var key = row[x];
                var start = x;
                while (x < SpriteCols && row[x] == key)
                    x++;
                if (key == '.')
                    continue;
                var brush = ResolvePixelBrush(key, isLight);
                if (brush is null)
                    continue;
                var px = left + start * PixelCell;
                var pw = (x - start) * PixelCell;
                context.DrawRectangle(brush, null, new Rect(px, py, pw, PixelCell));
            }
        }
    }

    private static ImmutableSolidColorBrush? ResolvePixelBrush(char key, bool isLight) => key switch
    {
        'R' => isLight ? LightRed : DarkRed,
        'D' => isLight ? LightDeepRed : DarkDeepRed,
        'G' => isLight ? LightGold : DarkGold,
        'W' => isLight ? LightWhite : DarkWhite,
        'S' => isLight ? LightSkin : DarkSkin,
        'E' => isLight ? LightGift : DarkGift,
        'H' => isLight ? LightReins : DarkReins,
        'B' => isLight ? LightDeer : DarkDeer,
        'L' => isLight ? LightDeerLight : DarkDeerLight,
        'A' => isLight ? LightAntler : DarkAntler,
        'K' => isLight ? LightHoof : DarkHoof,
        'N' => RudolphNose,
        _ => null,
    };

    private struct TrailSpark
    {
        public bool Active;
        public double X, Y;
        public double Vx, Vy;
        public double Radius;
        public bool IsGold;
        public double Age;
        public double MaxAge;
    }
}
