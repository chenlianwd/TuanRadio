using System;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>冬日雪地可切换的四款经典雪橇犬品种。</summary>
public enum SnowDogBreed
{
    Samoyed = 0,
    Shiba = 1,
    Malamute = 2,
    Husky = 3,
}

/// <summary>
/// 雪地小狗的行为姿态：
/// - 生态循环（严格连续生物力学过渡：走↔站↔坐↔躺↔雪地打滚）；
/// - 鼠标拖拽互动（拎起悬空 → 坠落 → 栽进雪坑[翘尾/探头] → 钻出洞口 → 甩雪）。
/// </summary>
public enum SnowDogAction
{
    Standing = 0,
    Running = 1,
    Sitting = 2,
    Lying = 3,
    Rolling = 4,
    Held = 5,
    Falling = 6,
    BuriedTailUp = 7,
    BuriedHeadPeek = 8,
    Emerging = 9,
    Shaking = 10,
}

/// <summary>
/// 冬日圣诞主题舞台雪地上的可交互像素雪橇犬（萨摩耶 / 柴犬 / 阿拉斯加 / 哈士奇）：
/// - 14×10 复古像素立绘，支持 5 种日常生态动作与 6 种拖拽/砸雪坑互动动作；
/// - 自身仅占 26×22 透明命中区，放在透明穿透 Canvas 内由 StarfieldView 实时驱动 2D 位置与姿态（零额外定时器）；
/// - 左键轻点切换 4 种雪橇犬，按住拖动可拎起放到雪地任意位置或从高空丢下砸出雪洞，绝不干扰舞台其他区域点击。
/// </summary>
public sealed class SnowDogBadge : Control
{
    public static readonly StyledProperty<SnowDogBreed> BreedProperty =
        AvaloniaProperty.Register<SnowDogBadge, SnowDogBreed>(nameof(Breed), SnowDogBreed.Samoyed);

    private const int SpriteCols = 14;
    private const int SpriteRows = 10;
    private const double PixelCell = 1.5;
    private const double SpriteWidth = SpriteCols * PixelCell;   // 21.0px
    private const double SpriteHeight = SpriteRows * PixelCell;  // 15.0px

    // 14×10 像素雪橇犬（默认朝右，向左跑时水平镜像）：
    // A=耳尖/深帽, B=主毛色, C=背影/深色斑, M=脸/胸/腹浅毛, E=眼睛, N=鼻尖,
    // S=圣诞红围巾, G=围巾金纹, T=尾巴主色, K=小爪子
    private static readonly string[] RunFrame0 =
    [
        ".........A..A.",
        ".TT.....ABBBBA",
        "T..T....BBECBM",
        ".T......MMMMMN",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMM..",
        "..BBMMMMMM....",
        "...M....M.....",
        "..M......M....",
        "..K......K....",
    ];

    private static readonly string[] RunFrame1 =
    [
        ".........A..A.",
        "..TT....ABBBBA",
        ".T..T...BBECBM",
        "..T.....MMMMMN",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMM..",
        "..BBMMMMMM....",
        "....M..M......",
        "....M..M......",
        "....K..K......",
    ];

    private static readonly string[] StandWag0 =
    [
        ".........A..A.",
        ".TT.....ABBBBA",
        "T..T....BBECBM",
        ".T......MMMMMN",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMM..",
        "..BBMMMMMM....",
        "...M....M.....",
        "...M....M.....",
        "...K....K.....",
    ];

    private static readonly string[] StandWag1 =
    [
        ".........A..A.",
        "..TT....ABBBBA",
        ".T......BBECBM",
        "..T.....MMMMMN",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMM..",
        "..BBMMMMMM....",
        "...M....M.....",
        "...M....M.....",
        "...K....K.....",
    ];

    // 坐下：挺胸端坐、后腿收在雪地上、尾巴左右轻扫
    private static readonly string[] SitFrame0 =
    [
        "........A..A..",
        ".......ABBBBA.",
        ".......BBECBM.",
        ".......MMMMMN.",
        ".....CBBSSGS..",
        "....BBBBSSMM..",
        ".TT.BBBMMMM...",
        "T..TBBBM..M...",
        ".T..BBMM..M...",
        "....KKMM..K...",
    ];

    private static readonly string[] SitFrame1 =
    [
        "........A..A..",
        ".......ABBBBA.",
        ".......BBECBM.",
        ".......MMMMMN.",
        ".....CBBSSGS..",
        "....BBBBSSMM..",
        "..TTBBBMMMM...",
        ".T..BBBM..M...",
        "..T.BBMM..M...",
        "....KKMM..K...",
    ];

    // 趴躺：惬意伏在雪地上、前爪向前伸出、尾巴尖轻晃呼吸
    private static readonly string[] LieFrame0 =
    [
        "..............",
        "..............",
        "..............",
        ".........A..A.",
        "........ABBBBA",
        ".TT.....BBECBM",
        "T..CBBBBMMMMMN",
        "..BBBBBBSSGS..",
        "..BBMMMMSSMMK.",
        "..KKMMMMMMKK..",
    ];

    private static readonly string[] LieFrame1 =
    [
        "..............",
        "..............",
        "..............",
        ".........A..A.",
        ".T......ABBBBA",
        "..T.....BBECBM",
        "...CBBBBMMMMMN",
        "..BBBBBBSSGS..",
        "..BBMMMMSSMMK.",
        "..KKMMMMMMKK..",
    ];

    // 雪地翻身打滚（4 帧连续：侧倾 → 四脚朝天晃爪 A → 四脚朝天晃爪 B → 侧倾回正）
    private static readonly string[] RollFrame0 =
    [
        "..............",
        "..............",
        "..............",
        ".....K...K....",
        "....M..A..A...",
        "..TTBBABBBBA..",
        ".T.CBBBBECBM..",
        "..BBBBSSGSMMN.",
        "...BBMMMMMM...",
        "....CBBBB.....",
    ];

    private static readonly string[] RollFrame1 =
    [
        "..............",
        "..............",
        "...K..K..K....",
        "...M..M..M....",
        "..MMMMMMMM.A..",
        ".TBBBBSSGSBBA.",
        "..CBBBBBECBM..",
        "...BBBBMMMMN..",
        "....CBBBB.....",
        "..............",
    ];

    private static readonly string[] RollFrame2 =
    [
        "..............",
        "..............",
        "....K..K..K...",
        "....M..M..M...",
        "..MMMMMMMM..A.",
        "..BBBBSSGSBBA.",
        ".TCBBBBBECBM..",
        "...BBBBMMMMN..",
        "....CBBBB.....",
        "..............",
    ];

    private static readonly string[] RollFrame3 =
    [
        "..............",
        "..............",
        "..............",
        "....K...K.....",
        ".....M.A..A...",
        ".TT.BBABBBBA..",
        "..TCBBBBECBM..",
        "..BBBBSSGSMMN.",
        "...BBMMMMMM...",
        "....CBBBB.....",
    ];

    // 被鼠标拎在空中（2 帧四爪悬空轻微扑腾 + 尾巴轻摇）
    private static readonly string[] HeldFrame0 =
    [
        ".........A..A.",
        "........ABBBBA",
        ".TT.....BBECBM",
        "T..T....MMMMMN",
        "..CBBBBBSSGS..",
        "...BBBBBSSMM..",
        "...BBMMMMM....",
        "..M..M...M..M.",
        ".K....M.M....K",
        "......K.K.....",
    ];

    private static readonly string[] HeldFrame1 =
    [
        ".........A..A.",
        "........ABBBBA",
        "..TT....BBECBM",
        ".T..T...MMMMMN",
        "..CBBBBBSSGS..",
        "...BBBBBSSMM..",
        "...BBMMMMM....",
        "...M.M...M.M..",
        "..K..M...M..K.",
        ".....K...K....",
    ];

    // 高空松手自由落体（2 帧四爪外张、耳尾上扬）
    private static readonly string[] FallFrame0 =
    [
        ".T......A....A",
        "T.T.....ABBBBA",
        ".T......BBECBM",
        "........MMMMMN",
        "..CBBBBBSSGS..",
        ".KBBBBBBSSMMK.",
        "..MBBMMMMMMM..",
        ".K..M.....M..K",
        "..............",
        "..............",
    ];

    private static readonly string[] FallFrame1 =
    [
        "..T......A..A.",
        ".T.T....ABBBBA",
        "..T.....BBECBM",
        "........MMMMMN",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMM..",
        ".KMBBMMMMMMMK.",
        "..M.........M.",
        ".K...........K",
        "..............",
    ];

    // 栽进雪洞变体 A：一头栽进洞里，只露圆屁股、乱蹬的后爪与左右狂摇的翘尾
    private static readonly string[] BuriedTailUpFrame0 =
    [
        "..............",
        "......TT......",
        ".....T..T.....",
        "......T..K....",
        "....K.CBBM....",
        "....MCBBBBM...",
        "...WBBBBBBMW..",
        "...WBBBBMMMW..",
        "....WMMMMMW...",
        "..............",
    ];

    private static readonly string[] BuriedTailUpFrame1 =
    [
        "..............",
        ".......TT.....",
        "......T..T....",
        "....K..T......",
        "....MCBB.K....",
        "...MCBBBBM....",
        "...WBBBBBBMW..",
        "...WBBBBMMMW..",
        "....WMMMMMW...",
        "..............",
    ];

    // 栽进雪洞变体 B：整只陷进洞里，洞口露出两只小耳朵、沾雪头顶与左右张望的眼睛
    private static readonly string[] BuriedHeadPeekFrame0 =
    [
        "..............",
        "..............",
        ".....WW.......",
        "....A.WW.A....",
        "...ABBBBBBA...",
        "...BBEBBECB...",
        "...MMMMMMMM...",
        "....MMNNMM....",
        "...WSSGGSSW...",
        "..............",
    ];

    private static readonly string[] BuriedHeadPeekFrame1 =
    [
        "..............",
        "..............",
        ".......WW.....",
        "....A.WW.A....",
        "...ABBBBBBA...",
        "...BCEBBEBB...",
        "...MMMMMMMM...",
        "....MMNNMM....",
        "...WSSGGSSW...",
        "..............",
    ];

    // 扭身钻出雪洞（2 帧前爪扒洞沿爬出，头顶与背脊沾着蓬松雪块 W）
    private static readonly string[] EmergeFrame0 =
    [
        "........WW....",
        "........A..A..",
        ".TT....ABBBBA.",
        "T..T...BBECBM.",
        ".T.WW..MMMMMN.",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMMK.",
        "..BBMMMMMM.M..",
        "...M.....K....",
        "...K..........",
    ];

    private static readonly string[] EmergeFrame1 =
    [
        ".........WW...",
        ".........A..A.",
        "..TT....ABBBBA",
        ".T..T...BBECBM",
        "..TWW...MMMMMN",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMM..",
        "..BBMMMMMM.K..",
        "...M.....M....",
        "...K.....K....",
    ];

    // 高频抖毛甩雪（3 帧交替左右甩身）
    private static readonly string[] ShakeFrame0 =
    [
        "........A...A.",
        "TT.....ABBBBA.",
        ".T.....BBECBM.",
        ".......MMMMMN.",
        ".CBBBBBBSSGS..",
        ".BBBBBBBSSMM..",
        "..BBMMMMMM....",
        "..M.....M.....",
        "..M.....M.....",
        "..K.....K.....",
    ];

    private static readonly string[] ShakeFrame1 =
    [
        "..........A..A",
        "..TT.....ABBBA",
        ".T..T....BECBM",
        "..T......MMMMN",
        "...CBBBBSSGS..",
        "...BBBBBSSMM..",
        "...BBMMMMM....",
        "....M....M....",
        "....M....M....",
        "....K....K....",
    ];

    private static readonly string[] ShakeFrame2 =
    [
        ".........A..A.",
        ".TT.....ABBBBA",
        "T..T....BBECBM",
        ".T......MMMMMN",
        "..CBBBBBSSGS..",
        "..BBBBBBSSMM..",
        "..BBMMMMMM....",
        "...M....M.....",
        "...M....M.....",
        "...K....K.....",
    ];

    private sealed class BreedPalette
    {
        public required ImmutableSolidColorBrush Ear { get; init; }
        public required ImmutableSolidColorBrush Coat { get; init; }
        public required ImmutableSolidColorBrush Shade { get; init; }
        public required ImmutableSolidColorBrush Mask { get; init; }
        public required ImmutableSolidColorBrush Tail { get; init; }
        public required ImmutableSolidColorBrush Eye { get; init; }
        public required ImmutableSolidColorBrush Nose { get; init; }
        public required ImmutableSolidColorBrush Paw { get; init; }
    }

    private static readonly ImmutableSolidColorBrush ScarfRedBrush = new(Color.Parse("#FFE43B4D"));
    private static readonly ImmutableSolidColorBrush ScarfGoldBrush = new(Color.Parse("#FFF5CE7E"));
    private static readonly ImmutableSolidColorBrush LightScarfRedBrush = new(Color.Parse("#FFC41E32"));
    private static readonly ImmutableSolidColorBrush LightScarfGoldBrush = new(Color.Parse("#FFD99512"));
    // 沾在毛发上的冰晶白雪点（略带冷冰蓝，确保在白色萨摩耶与深色毛皮上同样清晰）
    private static readonly ImmutableSolidColorBrush SnowDustBrush = new(Color.Parse("#FFCBEBFF"));
    private static readonly ImmutableSolidColorBrush LightSnowDustBrush = new(Color.Parse("#FFB2DDF7"));
    private const double DragStartThresholdPx = 4.5;

    private static readonly BreedPalette SamoyedPalette = new()
    {
        Ear = new(Color.Parse("#FFDCE6F0")),
        Coat = new(Color.Parse("#FFFFFCFA")),
        Shade = new(Color.Parse("#FFBFD0DF")),
        Mask = new(Color.Parse("#FFFFFEFC")),
        Tail = new(Color.Parse("#FFEAF2F8")),
        Eye = new(Color.Parse("#FF1F242E")),
        Nose = new(Color.Parse("#FF1B1F28")),
        Paw = new(Color.Parse("#FFB6C8D8")),
    };

    private static readonly BreedPalette ShibaPalette = new()
    {
        Ear = new(Color.Parse("#FFB8621E")),
        Coat = new(Color.Parse("#FFE08E3E")),
        Shade = new(Color.Parse("#FFBD6B24")),
        Mask = new(Color.Parse("#FFFFF4E2")),
        Tail = new(Color.Parse("#FFE08E3E")),
        Eye = new(Color.Parse("#FF1F1916")),
        Nose = new(Color.Parse("#FF1C1614")),
        Paw = new(Color.Parse("#FFEBD6BA")),
    };

    private static readonly BreedPalette MalamutePalette = new()
    {
        Ear = new(Color.Parse("#FF332D30")),
        Coat = new(Color.Parse("#FF4C4549")),
        Shade = new(Color.Parse("#FF2C2629")),
        Mask = new(Color.Parse("#FFFFFAF4")),
        Tail = new(Color.Parse("#FF5E565B")),
        Eye = new(Color.Parse("#FF2B1C14")),
        Nose = new(Color.Parse("#FF181416")),
        Paw = new(Color.Parse("#FFE2DCD6")),
    };

    private static readonly BreedPalette HuskyPalette = new()
    {
        Ear = new(Color.Parse("#FF3E4C5C")),
        Coat = new(Color.Parse("#FF748496")),
        Shade = new(Color.Parse("#FF495869")),
        Mask = new(Color.Parse("#FFF5F9FC")),
        Tail = new(Color.Parse("#FF6B7C8E")),
        Eye = new(Color.Parse("#FF4AD4FF")), // 哈士奇标志性冰蓝眼
        Nose = new(Color.Parse("#FF1B2028")),
        Paw = new(Color.Parse("#FFD5DFE8")),
    };

    private Cursor? _handCursor;
    private bool _facingRight = true;
    private SnowDogAction _action = SnowDogAction.Standing;
    private int _animFrame;
    private double _hopOffsetY;
    private double _buriedDepthPx;
    private double _shakeOffsetX;
    private bool _hasSnowDust;
    private bool _subscribedLanguage;
    private bool _isPointerDown;
    private bool _isDragging;
    private Point _pressCanvasPos;
    private double _grabOffsetX;
    private double _grabOffsetY;

    public event Action<SnowDogBreed>? BreedSwitched;
    public event Action<double, double>? DragStarted;
    public event Action<double, double>? DragMoved;
    public event Action<double, double>? DragEnded;
    public event Action? DragCancelled;

    static SnowDogBadge()
    {
        AffectsRender<SnowDogBadge>(BreedProperty);
    }

    public SnowDogBadge()
    {
        Width = 26;
        Height = 22;
        ClipToBounds = false;
        Cursor = _handCursor ??= new Cursor(StandardCursorType.Hand);

        AddHandler(InputElement.PointerPressedEvent, OnDogPointerPressed, RoutingStrategies.Bubble);
        AddHandler(InputElement.PointerMovedEvent, OnDogPointerMoved, RoutingStrategies.Bubble);
        AddHandler(InputElement.PointerReleasedEvent, OnDogPointerReleased, RoutingStrategies.Bubble);
        AddHandler(InputElement.PointerCaptureLostEvent, OnDogPointerCaptureLost, RoutingStrategies.Bubble);
        AddHandler(Gestures.TappedEvent, (_, e) => e.Handled = true, RoutingStrategies.Bubble);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == BreedProperty)
                RefreshAccessibilityName();
            else if (e.Property == IsVisibleProperty && !IsVisible)
                CancelPointerTracking(notifyDragCancel: true);
        };
        RefreshAccessibilityName();
    }

    public SnowDogBreed Breed
    {
        get => GetValue(BreedProperty);
        set => SetValue(BreedProperty, value);
    }

    internal SnowDogAction CurrentAction => _action;
    internal bool IsDragging => _isDragging;
    internal double BuriedDepthPx => _buriedDepthPx;
    internal bool HasSnowDust => _hasSnowDust;

    private TopLevel? _hostTopLevel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_subscribedLanguage)
        {
            AppLanguage.Changed += OnLanguageChanged;
            _subscribedLanguage = true;
        }
        var topLevel = TopLevel.GetTopLevel(this);
        if (!ReferenceEquals(_hostTopLevel, topLevel))
        {
            if (_hostTopLevel != null)
                _hostTopLevel.Closed -= OnTopLevelClosed;
            _hostTopLevel = topLevel;
            if (_hostTopLevel != null)
                _hostTopLevel.Closed += OnTopLevelClosed;
        }
        RefreshAccessibilityName();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachLanguageAndPointer();
    }

    private void OnTopLevelClosed(object? sender, EventArgs e) => DetachLanguageAndPointer();

    private void DetachLanguageAndPointer()
    {
        CancelPointerTracking(notifyDragCancel: true);
        if (_subscribedLanguage)
        {
            AppLanguage.Changed -= OnLanguageChanged;
            _subscribedLanguage = false;
        }
        if (_hostTopLevel != null)
        {
            _hostTopLevel.Closed -= OnTopLevelClosed;
            _hostTopLevel = null;
        }
    }

    public void UpdatePose(
        bool facingRight,
        SnowDogAction action,
        int animFrame,
        double hopOffsetY,
        double buriedDepthPx = 0.0,
        double shakeOffsetX = 0.0,
        bool hasSnowDust = false)
    {
        var changed = _facingRight != facingRight
            || _action != action
            || _animFrame != animFrame
            || Math.Abs(_hopOffsetY - hopOffsetY) > 0.15
            || Math.Abs(_buriedDepthPx - buriedDepthPx) > 0.15
            || Math.Abs(_shakeOffsetX - shakeOffsetX) > 0.12
            || _hasSnowDust != hasSnowDust;
        _facingRight = facingRight;
        _action = action;
        _animFrame = animFrame;
        _hopOffsetY = hopOffsetY;
        _buriedDepthPx = buriedDepthPx;
        _shakeOffsetX = shakeOffsetX;
        _hasSnowDust = hasSnowDust;
        if (changed)
            InvalidateVisual();
    }

    internal SnowDogBreed CycleBreed()
    {
        var next = (SnowDogBreed)(((int)Breed + 1) % 4);
        Breed = next;
        BreedSwitched?.Invoke(next);
        return next;
    }

    private void OnDogPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        _isPointerDown = true;
        _isDragging = false;

        var host = Parent as Visual ?? this;
        _pressCanvasPos = e.GetPosition(host);
        var currentCenterX = GetCanvasCenterX();
        var currentFootY = GetCanvasFootY();
        _grabOffsetX = _pressCanvasPos.X - currentCenterX;
        _grabOffsetY = _pressCanvasPos.Y - currentFootY;
        e.Pointer.Capture(this);
    }

    private void OnDogPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPointerDown)
            return;

        var host = Parent as Visual ?? this;
        var currentPos = e.GetPosition(host);
        if (!e.GetCurrentPoint(host).Properties.IsLeftButtonPressed)
        {
            CancelPointerTracking(notifyDragCancel: true);
            return;
        }

        e.Handled = true;
        var targetCenterX = currentPos.X - _grabOffsetX;
        var targetFootY = currentPos.Y - _grabOffsetY;

        if (!_isDragging)
        {
            var dx = currentPos.X - _pressCanvasPos.X;
            var dy = currentPos.Y - _pressCanvasPos.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < DragStartThresholdPx)
                return;

            _isDragging = true;
            DragStarted?.Invoke(targetCenterX, targetFootY);
            return;
        }

        DragMoved?.Invoke(targetCenterX, targetFootY);
    }

    private void OnDogPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPointerDown)
            return;

        e.Handled = true;
        var wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;

        if (Equals(e.Pointer.Captured, this))
            e.Pointer.Capture(null);

        if (wasDragging)
        {
            var host = Parent as Visual ?? this;
            var releasePos = e.GetPosition(host);
            DragEnded?.Invoke(releasePos.X - _grabOffsetX, releasePos.Y - _grabOffsetY);
        }
        else
        {
            CycleBreed();
        }
    }

    private void OnDogPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CancelPointerTracking(notifyDragCancel: true);
    }

    internal void ResetPointerTracking(bool notifyDragCancel = true)
    {
        CancelPointerTracking(notifyDragCancel);
    }

    private void CancelPointerTracking(bool notifyDragCancel)
    {
        var wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;
        if (wasDragging && notifyDragCancel)
            DragCancelled?.Invoke();
    }

    private double GetCanvasCenterX()
    {
        var left = Canvas.GetLeft(this);
        var w = Bounds.Width > 0 ? Bounds.Width : Width;
        return (double.IsNaN(left) ? 0.0 : left) + w * 0.5;
    }

    private double GetCanvasFootY()
    {
        var top = Canvas.GetTop(this);
        var h = Bounds.Height > 0 ? Bounds.Height : Height;
        // 与 ClockStage.OnDogPoseUpdated 的 Canvas.Top = GroundY - HopOffsetY - Height + 2.0 互逆
        return (double.IsNaN(top) ? 0.0 : top) + h - 2.0 - _hopOffsetY;
    }

    private void OnLanguageChanged()
    {
        // 语言变化的通知不一定来自界面线程（别的线程切换语言时这里还挂着）：回到自己所在的线程再改
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnLanguageChanged);
            return;
        }
        if (_subscribedLanguage)
            RefreshAccessibilityName();
    }

    private void RefreshAccessibilityName()
    {
        var name = Breed switch
        {
            SnowDogBreed.Shiba => AppLanguage.T("柴犬", "Shiba Inu"),
            SnowDogBreed.Malamute => AppLanguage.T("阿拉斯加", "Alaskan Malamute"),
            SnowDogBreed.Husky => AppLanguage.T("哈士奇", "Siberian Husky"),
            _ => AppLanguage.T("萨摩耶", "Samoyed"),
        };
        // 不设可见 Tooltip 保持舞台洁净，让用户自行发现彩蛋；仅保留屏幕阅读器无障碍名
        ToolTip.SetTip(this, null);
        Avalonia.Automation.AutomationProperties.SetName(this, name);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width > 0 ? Bounds.Width : Width;
        var h = Bounds.Height > 0 ? Bounds.Height : Height;
        if (w <= 0 || h <= 0)
            return;

        // 透明命中底面：仅在 26×22 小狗自身热区吸收点击与拖拽
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var palette = ResolvePalette(Breed);
        var isLight = ActualThemeVariant == ThemeVariant.Light;
        var rows = SelectSpriteRows(_action, _animFrame);

        var offsetX = (w - SpriteWidth) * 0.5 + _shakeOffsetX;
        var offsetY = h - SpriteHeight - 1.5 - _hopOffsetY + _buriedDepthPx;

        IDisposable? clipScope = null;
        if (_buriedDepthPx > 0.05)
        {
            // 陷进雪洞时在洞口雪面基线处裁切下半身，即使雪坡较薄也能真实呈现“掉进雪里再钻出”
            var clipBottom = h - 1.2;
            clipScope = context.PushClip(new Rect(-8.0, -32.0, w + 16.0, clipBottom + 32.0));
        }

        try
        {
            for (var y = 0; y < SpriteRows; y++)
            {
                var row = rows[y];
                var py = offsetY + y * PixelCell;
                for (var x = 0; x < SpriteCols; x++)
                {
                    var key = row[x];
                    if (key == '.')
                        continue;
                    var brush = ResolvePixelBrush(key, palette, isLight);
                    if (brush is null)
                        continue;
                    var drawCol = _facingRight ? x : (SpriteCols - 1 - x);
                    var px = offsetX + drawCol * PixelCell;
                    context.DrawRectangle(brush, null, new Rect(px, py, PixelCell, PixelCell));
                }
            }

            // 钻出洞口后若尚未甩干净（含“先跳出再甩雪”空中阶段与甩雪前半段），在头顶与背脊叠画冰白雪点
            if (_hasSnowDust && _action is not (SnowDogAction.BuriedTailUp or SnowDogAction.BuriedHeadPeek or SnowDogAction.Emerging))
            {
                var dustBrush = isLight ? LightSnowDustBrush : SnowDustBrush;
                ReadOnlySpan<(int Col, int Row)> dustSpots = [(10, 0), (11, 0), (4, 3), (5, 3), (6, 4)];
                for (var i = 0; i < dustSpots.Length; i++)
                {
                    var (col, rowIdx) = dustSpots[i];
                    var drawCol = _facingRight ? col : (SpriteCols - 1 - col);
                    var px = offsetX + drawCol * PixelCell;
                    var py = offsetY + rowIdx * PixelCell;
                    context.DrawRectangle(dustBrush, null, new Rect(px, py, PixelCell, PixelCell));
                }
            }
        }
        finally
        {
            clipScope?.Dispose();
        }
    }

    private static string[] SelectSpriteRows(SnowDogAction action, int frame) => action switch
    {
        SnowDogAction.Running => (frame & 1) == 0 ? RunFrame0 : RunFrame1,
        SnowDogAction.Sitting => (frame & 1) == 0 ? SitFrame0 : SitFrame1,
        SnowDogAction.Lying => (frame & 1) == 0 ? LieFrame0 : LieFrame1,
        SnowDogAction.Rolling => (Math.Abs(frame) % 4) switch
        {
            0 => RollFrame0,
            1 => RollFrame1,
            2 => RollFrame2,
            _ => RollFrame3,
        },
        SnowDogAction.Held => (frame & 1) == 0 ? HeldFrame0 : HeldFrame1,
        SnowDogAction.Falling => (frame & 1) == 0 ? FallFrame0 : FallFrame1,
        SnowDogAction.BuriedTailUp => (frame & 1) == 0 ? BuriedTailUpFrame0 : BuriedTailUpFrame1,
        SnowDogAction.BuriedHeadPeek => (frame & 1) == 0 ? BuriedHeadPeekFrame0 : BuriedHeadPeekFrame1,
        SnowDogAction.Emerging => (frame & 1) == 0 ? EmergeFrame0 : EmergeFrame1,
        SnowDogAction.Shaking => (Math.Abs(frame) % 3) switch
        {
            0 => ShakeFrame0,
            1 => ShakeFrame1,
            _ => ShakeFrame2,
        },
        _ => (frame & 1) == 0 ? StandWag0 : StandWag1,
    };

    private static BreedPalette ResolvePalette(SnowDogBreed breed) => breed switch
    {
        SnowDogBreed.Shiba => ShibaPalette,
        SnowDogBreed.Malamute => MalamutePalette,
        SnowDogBreed.Husky => HuskyPalette,
        _ => SamoyedPalette,
    };

    private static ImmutableSolidColorBrush? ResolvePixelBrush(char key, BreedPalette p, bool isLight) => key switch
    {
        'A' => p.Ear,
        'B' => p.Coat,
        'C' => p.Shade,
        'M' => p.Mask,
        'T' => p.Tail,
        'E' => p.Eye,
        'N' => p.Nose,
        'K' => p.Paw,
        'S' => isLight ? LightScarfRedBrush : ScarfRedBrush,
        'G' => isLight ? LightScarfGoldBrush : ScarfGoldBrush,
        'W' => isLight ? LightSnowDustBrush : SnowDustBrush,
        _ => null,
    };
}
