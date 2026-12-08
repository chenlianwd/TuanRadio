using System;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace AIRadio.Desktop.Views;

/// <summary>冬日雪地可切换的四款经典雪橇犬品种。</summary>
public enum SnowDogBreed
{
    Samoyed = 0,
    Shiba = 1,
    Malamute = 2,
    Husky = 3,
}

/// <summary>雪地小狗的连续行为姿态（遵循真实生物力学过渡：走↔站↔坐↔躺↔雪地打滚）。</summary>
public enum SnowDogAction
{
    Standing = 0,
    Running = 1,
    Sitting = 2,
    Lying = 3,
    Rolling = 4,
}

/// <summary>
/// 冬日圣诞主题舞台雪地上的可点击像素雪橇犬（萨摩耶 / 柴犬 / 阿拉斯加 / 哈士奇）：
/// - 14×10 复古像素立绘，支持 5 种连续动作：小跑（2 帧）、站立摇尾（2 帧）、
///   坐下（2 帧）、趴躺（2 帧）、雪地翻身打滚（4 帧含四脚朝天晃爪）；
/// - 自身仅占 26×22 透明命中区，放在透明穿透 Canvas 内由 StarfieldView 实时驱动 2D 位置与姿态（零额外定时器）；
/// - 左键即刻响应快速连点切换 4 种雪橇犬并更新双语 Tooltip，绝不干扰舞台其他区域点击。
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
    private bool _subscribedLanguage;

    public event Action<SnowDogBreed>? BreedSwitched;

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
        AddHandler(Gestures.TappedEvent, (_, e) => e.Handled = true, RoutingStrategies.Bubble);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == BreedProperty)
                RefreshLocalizedTooltip();
        };
        RefreshLocalizedTooltip();
    }

    public SnowDogBreed Breed
    {
        get => GetValue(BreedProperty);
        set => SetValue(BreedProperty, value);
    }

    internal SnowDogAction CurrentAction => _action;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_subscribedLanguage)
        {
            AppLanguage.Changed += RefreshLocalizedTooltip;
            _subscribedLanguage = true;
        }
        RefreshLocalizedTooltip();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_subscribedLanguage)
        {
            AppLanguage.Changed -= RefreshLocalizedTooltip;
            _subscribedLanguage = false;
        }
    }

    public void UpdatePose(bool facingRight, SnowDogAction action, int animFrame, double hopOffsetY)
    {
        var changed = _facingRight != facingRight
            || _action != action
            || _animFrame != animFrame
            || Math.Abs(_hopOffsetY - hopOffsetY) > 0.15;
        _facingRight = facingRight;
        _action = action;
        _animFrame = animFrame;
        _hopOffsetY = hopOffsetY;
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
        CycleBreed();
    }

    private void RefreshLocalizedTooltip()
    {
        var tip = Breed switch
        {
            SnowDogBreed.Shiba => AppLanguage.T("柴犬 · 点一下换只雪橇犬", "Shiba Inu · Click to switch sled dog"),
            SnowDogBreed.Malamute => AppLanguage.T("阿拉斯加 · 点一下换只雪橇犬", "Alaskan Malamute · Click to switch sled dog"),
            SnowDogBreed.Husky => AppLanguage.T("哈士奇 · 点一下换只雪橇犬", "Siberian Husky · Click to switch sled dog"),
            _ => AppLanguage.T("萨摩耶 · 点一下换只雪橇犬", "Samoyed · Click to switch sled dog"),
        };
        ToolTip.SetTip(this, tip);
        Avalonia.Automation.AutomationProperties.SetName(this, tip);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width > 0 ? Bounds.Width : Width;
        var h = Bounds.Height > 0 ? Bounds.Height : Height;
        if (w <= 0 || h <= 0)
            return;

        // 透明命中底面：仅在 26×22 小狗自身热区吸收点击
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var palette = ResolvePalette(Breed);
        var isLight = ActualThemeVariant == ThemeVariant.Light;
        var rows = SelectSpriteRows(_action, _animFrame);

        var offsetX = (w - SpriteWidth) * 0.5;
        var offsetY = h - SpriteHeight - 1.5 - _hopOffsetY;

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
        _ => null,
    };
}
