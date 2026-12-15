using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 低分配频谱绘制器：同一份 FFT 数据支持 6 种可视风格 + 关闭（off）——
/// 经典柱状（三色渐变+峰值帽+微倒影）、镜像脉冲（中轴+三色+玻璃倒影+对称峰值）、
/// 霓虹波形（平滑贝塞尔+三层发光+面积渐变+峰值包络）、星点粒子（能量三色+光晕+流星拖尾）、
/// 复古荧光（三段色+暗格底纹+峰值慢落）、极光微澜（低矮半透丝带+波峰星芒，专为雪景与静谧聆听设计）。
/// </summary>
public sealed class SpectrumRenderer : Control
{
    public static readonly StyledProperty<string> StyleNameProperty =
        AvaloniaProperty.Register<SpectrumRenderer, string>(nameof(StyleName), "bars");

    public static readonly StyledProperty<IBrush?> PrimaryBrushProperty =
        AvaloniaProperty.Register<SpectrumRenderer, IBrush?>(nameof(PrimaryBrush));

    public static readonly StyledProperty<IBrush?> SecondaryBrushProperty =
        AvaloniaProperty.Register<SpectrumRenderer, IBrush?>(nameof(SecondaryBrush));

    public static readonly StyledProperty<IBrush?> PeakBrushProperty =
        AvaloniaProperty.Register<SpectrumRenderer, IBrush?>(nameof(PeakBrush));

    private const int PeakHoldFrameCount = 8;
    private const float PeakFallStep = 0.035f;
    private const int LevelBrushBuckets = 16;

    private float[] _bands = Array.Empty<float>();
    private float[] _peaks = Array.Empty<float>();
    private int[] _peakHoldFrames = Array.Empty<int>();

    // 极光丝带相位与预分配绘制缓冲（热路径零分配）
    private double _auroraPhase;
    private Point[] _pointScratch = Array.Empty<Point>();
    private Point[] _auroraSecondaryScratch = Array.Empty<Point>();
    private float[] _auroraSmoothScratch = Array.Empty<float>();

    // 调色板派生画刷/画笔缓存：按提取出的实际颜色值失效，确保运行时切换色板或深浅主题即时生效
    private bool _cacheValid;
    private Color _cachedPrimaryLight;
    private Color _cachedPrimaryBase;
    private Color _cachedSecondary;
    private Color _cachedPeak;
    private bool _isLightTheme;

    private readonly LinearGradientBrush[] _barLevelBrushes = new LinearGradientBrush[LevelBrushBuckets];
    private readonly LinearGradientBrush[] _mirrorLowerBrushes = new LinearGradientBrush[LevelBrushBuckets];
    private readonly SolidColorBrush[] _reflectionBrushes = new SolidColorBrush[3];

    private SolidColorBrush? _primaryLightBrush;
    private SolidColorBrush? _secondarySolidBrush;
    private SolidColorBrush? _peakSolidBrush;
    private SolidColorBrush? _peakDimBrush;
    private SolidColorBrush? _secondaryDimBrush;
    private SolidColorBrush? _primaryDimBrush;

    private SolidColorBrush? _vfdUnlitBrush;
    private SolidColorBrush? _vfdPeakGlowBrush;
    private Pen? _axisRailPen;

    // 波形缓存
    private LinearGradientBrush? _waveAreaBrush;
    private Pen? _waveOuterGlowPen;
    private Pen? _waveMidGlowPen;
    private Pen? _waveCorePen;
    private Pen? _wavePeakEnvelopePen;
    private Pen? _waveCompactGlowPen;
    private Pen? _waveCompactCorePen;

    // 粒子缓存（0=primary, 1=secondary, 2=peak）
    private readonly SolidColorBrush[] _particleHaloBrushes = new SolidColorBrush[3];
    private readonly SolidColorBrush[] _particleMidBrushes = new SolidColorBrush[3];
    private readonly SolidColorBrush[] _particleCoreBrushes = new SolidColorBrush[3];
    private readonly Pen[] _particleTrailPens = new Pen[3];
    private SolidColorBrush? _particleFloorDotBrush;

        // 极光微澜（aurora）低干扰柔光缓存
    private LinearGradientBrush? _auroraAreaBrush;
    private Pen? _auroraOuterGlowPen;
    private Pen? _auroraCorePen;
    private Pen? _auroraSecondaryPen;
    private Pen? _auroraCompactCorePen;
    private SolidColorBrush? _auroraSparkHaloBrush;
    private SolidColorBrush? _auroraSparkCoreBrush;

    static SpectrumRenderer()
    {
        AffectsRender<SpectrumRenderer>(StyleNameProperty, PrimaryBrushProperty, SecondaryBrushProperty, PeakBrushProperty);
    }

    public string StyleName
    {
        get => GetValue(StyleNameProperty);
        set => SetValue(StyleNameProperty, value);
    }

    public IBrush? PrimaryBrush
    {
        get => GetValue(PrimaryBrushProperty);
        set => SetValue(PrimaryBrushProperty, value);
    }

    public IBrush? SecondaryBrush
    {
        get => GetValue(SecondaryBrushProperty);
        set => SetValue(SecondaryBrushProperty, value);
    }

    public IBrush? PeakBrush
    {
        get => GetValue(PeakBrushProperty);
        set => SetValue(PeakBrushProperty, value);
    }

    public void SetBands(float[] data)
    {
        if (_bands.Length != data.Length)
        {
            _bands = new float[data.Length];
            _peaks = new float[data.Length];
            _peakHoldFrames = new int[data.Length];
            _pointScratch = new Point[data.Length];
            _auroraSecondaryScratch = new Point[data.Length];
            _auroraSmoothScratch = new float[data.Length];
        }
        Array.Copy(data, _bands, data.Length);

        // Peak Hold 与极光流动相位仅在数据推入时推进，避免 Render() 额外重绘加速物理变化
        float maxLevel = 0f;

        for (var i = 0; i < _bands.Length; i++)
        {
            var level = Math.Clamp(_bands[i], 0f, 1f);
            if (level > maxLevel)
                maxLevel = level;

            if (level >= _peaks[i])
            {
                _peaks[i] = level;
                _peakHoldFrames[i] = PeakHoldFrameCount;
            }
            else if (_peakHoldFrames[i] > 0)
            {
                _peakHoldFrames[i]--;
            }
            else
            {
                _peaks[i] = Math.Max(level, _peaks[i] - PeakFallStep);
            }
        }

        if (_bands.Length > 0 && maxLevel > 0.02f)
            _auroraPhase = (_auroraPhase + 0.34) % (Math.PI * 200);

        if (!string.Equals(StyleName, "off", StringComparison.OrdinalIgnoreCase))
            InvalidateVisual();
    }

    /// <summary>测试钩子：headless 无法断言绘制输出，事件→SetBands 接线以此锚定。</summary>
    internal float[] Bands => _bands;

    /// <summary>测试钩子：观察 Peak Hold 峰值状态。</summary>
    internal float[] Peaks => _peaks;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (string.Equals(StyleName, "off", StringComparison.OrdinalIgnoreCase))
            return;
        if (_bands.Length == 0 || Bounds.Width <= 0 || Bounds.Height <= 0 || PrimaryBrush == null)
            return;

        EnsurePaletteCache();

        switch (StyleName)
        {
            case "mirror":
                DrawMirror(context);
                break;
            case "wave":
                DrawWave(context);
                break;
            case "particles":
                DrawParticles(context);
                break;
            case "vfd":
                DrawVfd(context);
                break;
            case "aurora":
                DrawAurora(context);
                break;
            default:
                DrawBars(context);
                break;
        }
    }

    private void EnsurePaletteCache()
    {
        ExtractPrimaryColors(PrimaryBrush!, out var primaryLight, out var primaryBase);
        var secondary = ExtractSolidColor(SecondaryBrush) ?? primaryBase;
        var peak = ExtractSolidColor(PeakBrush) ?? secondary;

        if (_cacheValid &&
            primaryLight == _cachedPrimaryLight &&
            primaryBase == _cachedPrimaryBase &&
            secondary == _cachedSecondary &&
            peak == _cachedPeak)
        {
            return;
        }

        _cacheValid = true;
        _cachedPrimaryLight = primaryLight;
        _cachedPrimaryBase = primaryBase;
        _cachedSecondary = secondary;
        _cachedPeak = peak;

        var lum = 0.299 * primaryBase.R + 0.587 * primaryBase.G + 0.114 * primaryBase.B;
        _isLightTheme = lum < 140;

        _primaryLightBrush = new SolidColorBrush(primaryLight);
        _secondarySolidBrush = new SolidColorBrush(secondary);
        _peakSolidBrush = new SolidColorBrush(peak);
        _primaryDimBrush = new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 120 : 105)));
        _secondaryDimBrush = new SolidColorBrush(WithAlpha(secondary, (byte)(_isLightTheme ? 130 : 115)));
        _peakDimBrush = new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 140 : 120)));

        // 按画布绝对高度分桶构建三色渐变：矮柱保持主色，冲高才过渡到辅色与峰值色
        for (var b = 0; b < LevelBrushBuckets; b++)
        {
            var ratio = (b + 1) / (double)LevelBrushBuckets;
            _barLevelBrushes[b] = BuildTriColorBarBrush(ratio, primaryBase, primaryLight, secondary, peak, alphaScale: 1.0, invertVertical: false);
            _mirrorLowerBrushes[b] = BuildTriColorBarBrush(ratio, primaryBase, primaryLight, secondary, peak, alphaScale: _isLightTheme ? 0.52 : 0.48, invertVertical: true);
        }

        var reflAlpha = (byte)(_isLightTheme ? 38 : 42);
        _reflectionBrushes[0] = new SolidColorBrush(WithAlpha(primaryBase, reflAlpha));
        _reflectionBrushes[1] = new SolidColorBrush(WithAlpha(secondary, reflAlpha));
        _reflectionBrushes[2] = new SolidColorBrush(WithAlpha(peak, reflAlpha));

        _vfdUnlitBrush = new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 24 : 18)));
        _vfdPeakGlowBrush = new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 52 : 64)));
        _axisRailPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 72 : 62))), 1);

        // 波形缓存
        _waveAreaBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(WithAlpha(secondary, (byte)(_isLightTheme ? 66 : 76)), 0.0),
                new GradientStop(WithAlpha(primaryBase, (byte)(_isLightTheme ? 42 : 48)), 0.55),
                new GradientStop(WithAlpha(primaryBase, 0), 1.0)
            }
        };
        _waveOuterGlowPen = new Pen(new SolidColorBrush(WithAlpha(secondary, (byte)(_isLightTheme ? 42 : 52))), 7.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _waveMidGlowPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 108 : 118))), 3.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _waveCorePen = new Pen(new SolidColorBrush(_isLightTheme ? primaryBase : primaryLight), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _wavePeakEnvelopePen = new Pen(new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 105 : 95))), 1.15, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _waveCompactGlowPen = new Pen(new SolidColorBrush(WithAlpha(secondary, (byte)(_isLightTheme ? 78 : 88))), 3.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _waveCompactCorePen = new Pen(new SolidColorBrush(_isLightTheme ? primaryBase : primaryLight), 1.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        // 粒子缓存（三色 × 3 层光晕 + 拖尾）
        var tierColors = new[] { primaryBase, secondary, peak };
        var tierCores = new[]
        {
            _isLightTheme ? primaryBase : primaryLight,
            _isLightTheme ? secondary : BlendToWhite(secondary, 0.45),
            _isLightTheme ? peak : BlendToWhite(peak, 0.35)
        };
        for (var t = 0; t < 3; t++)
        {
            _particleHaloBrushes[t] = new SolidColorBrush(WithAlpha(tierColors[t], (byte)(_isLightTheme ? 38 : 44)));
            _particleMidBrushes[t] = new SolidColorBrush(WithAlpha(tierColors[t], (byte)(_isLightTheme ? 112 : 122)));
            _particleCoreBrushes[t] = new SolidColorBrush(tierCores[t]);
            _particleTrailPens[t] = new Pen(new SolidColorBrush(WithAlpha(tierColors[t], (byte)(_isLightTheme ? 78 : 88))), 1.25, lineCap: PenLineCap.Round);
        }
        _particleFloorDotBrush = new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 66 : 56)));

        // 极光微澜（aurora）缓存：低饱和半透无框，把舞台视觉主位让给雪景/星空与时钟
        var auroraRibbonTint = _isLightTheme ? secondary : BlendToWhite(secondary, 0.35);
        _auroraAreaBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(WithAlpha(primaryBase, (byte)(_isLightTheme ? 42 : 44)), 0.0),
                new GradientStop(WithAlpha(secondary, (byte)(_isLightTheme ? 20 : 22)), 0.52),
                new GradientStop(WithAlpha(primaryBase, 0), 1.0)
            }
        };
        _auroraOuterGlowPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 32 : 38))), 4.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _auroraCorePen = new Pen(new SolidColorBrush(WithAlpha(_isLightTheme ? primaryBase : primaryLight, (byte)(_isLightTheme ? 155 : 148))), 1.25, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _auroraSecondaryPen = new Pen(new SolidColorBrush(WithAlpha(auroraRibbonTint, (byte)(_isLightTheme ? 92 : 88))), 1.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _auroraCompactCorePen = new Pen(new SolidColorBrush(WithAlpha(_isLightTheme ? primaryBase : primaryLight, (byte)(_isLightTheme ? 168 : 165))), 1.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _auroraSparkHaloBrush = new SolidColorBrush(WithAlpha(primaryLight, (byte)(_isLightTheme ? 42 : 50)));
        _auroraSparkCoreBrush = new SolidColorBrush(WithAlpha(_isLightTheme ? primaryBase : BlendToWhite(primaryLight, 0.45), (byte)(_isLightTheme ? 175 : 185)));
    }

    private void DrawBars(DrawingContext context)
    {
        var compact = Bounds.Height < 32;
        var slot = Bounds.Width / _bands.Length;
        var width = Math.Max(2, slot * 0.68);
        var radius = Math.Min(width / 2, compact ? 1.5 : 2.5);
        var baseY = compact ? Bounds.Height : Bounds.Height * 0.86;
        var maxBarHeight = Math.Max(4, baseY - 3);

        if (!compact)
            context.DrawLine(_axisRailPen!, new Point(0, baseY + 0.5), new Point(Bounds.Width, baseY + 0.5));

        for (var i = 0; i < _bands.Length; i++)
        {
            var level = Level(i);
            var height = (compact ? 2.0 : 3.0) + level * (maxBarHeight - (compact ? 2.0 : 3.0));
            var x = i * slot + (slot - width) / 2;
            var barTop = baseY - height;
            var brush = GetBarBucketBrush(level, mirroredLower: false);
            context.DrawRectangle(brush, null, new Rect(x, barTop, width, height), radius, radius);

            // 大视图底部玻璃倒影
            if (!compact && level > 0.03)
            {
                var reflHeight = Math.Min(Bounds.Height - baseY - 1, height * 0.20);
                if (reflHeight > 1)
                {
                    var reflBrush = _reflectionBrushes[EnergyTier(level)];
                    context.DrawRectangle(reflBrush, null, new Rect(x, baseY + 1.5, width, reflHeight), 1, 1);
                }
            }

            // 悬空 Peak Hold 峰值帽
            if (i < _peaks.Length && _peaks[i] > 0.04f)
            {
                var peakH = (compact ? 2.0 : 3.0) + _peaks[i] * (maxBarHeight - (compact ? 2.0 : 3.0));
                var capHeight = compact ? 1.5 : 2.5;
                var capY = Math.Max(0, baseY - peakH - (compact ? 1.5 : 3.0));
                context.DrawRectangle(TierSolidBrush(_peaks[i]), null, new Rect(x, capY, width, capHeight), 1, 1);
            }
        }
    }

    private void DrawMirror(DrawingContext context)
    {
        var compact = Bounds.Height < 32;
        var slot = Bounds.Width / _bands.Length;
        var width = Math.Max(2, slot * 0.62);
        var radius = Math.Min(width / 2, compact ? 1.5 : 2.5);
        var center = Bounds.Height * 0.5;
        var maxHalf = Math.Max(2, center - (compact ? 2.0 : 5.0));

        context.DrawLine(_axisRailPen!, new Point(0, center), new Point(Bounds.Width, center));

        for (var i = 0; i < _bands.Length; i++)
        {
            var level = Level(i);
            var halfHeight = (compact ? 1.5 : 2.5) + level * (maxHalf - (compact ? 1.5 : 2.5));
            var x = i * slot + (slot - width) / 2;

            // 上半部主能量柱（三色随能量向上扩散）
            var upperBrush = GetBarBucketBrush(level, mirroredLower: false);
            context.DrawRectangle(upperBrush, null, new Rect(x, center - halfHeight - 0.5, width, halfHeight), radius, radius);

            // 下半部玻璃镜面倒影（垂直翻转+半透明）
            var lowerBrush = GetBarBucketBrush(level, mirroredLower: true);
            context.DrawRectangle(lowerBrush, null, new Rect(x, center + 0.5, width, halfHeight), radius, radius);

            // 上下对称 Peak Hold 峰值帽
            if (i < _peaks.Length && _peaks[i] > 0.05f)
            {
                var peakHalf = (compact ? 1.5 : 2.5) + _peaks[i] * (maxHalf - (compact ? 1.5 : 2.5));
                var capH = compact ? 1.2 : 2.0;
                var upperPeakY = Math.Max(0, center - peakHalf - capH - 1.5);
                context.DrawRectangle(TierSolidBrush(_peaks[i]), null, new Rect(x, upperPeakY, width, capH), 1, 1);

                if (!compact)
                {
                    var lowerPeakY = Math.Min(Bounds.Height - capH, center + peakHalf + 1.5);
                    context.DrawRectangle(TierDimBrush(_peaks[i]), null, new Rect(x, lowerPeakY, width, capH), 1, 1);
                }
            }
        }
    }

    private void DrawWave(DrawingContext context)
    {
        if (_bands.Length < 2)
            return;

        var compact = Bounds.Height < 32;
        var baseY = compact ? Bounds.Height - 1.5 : Bounds.Height * 0.88;
        var ampHeight = compact ? Bounds.Height * 0.72 : Bounds.Height * 0.74;

        var scratch = EnsurePointScratch(_bands.Length);

        // 先基于峰值构造包络线，再复用同一缓冲填充实时波形（避免热路径每帧分配 Point[]）
        StreamGeometry? peakCurve = null;
        if (!compact && _peaks.Length == _bands.Length)
        {
            FillWavePoints(_peaks, scratch, baseY, ampHeight);
            peakCurve = BuildSmoothCurveGeometry(scratch, _bands.Length, closeToBaseY: null, minY: 1.0, maxY: baseY);
        }

        FillWavePoints(_bands, scratch, baseY, ampHeight);
        var liveCurve = BuildSmoothCurveGeometry(scratch, _bands.Length, closeToBaseY: null, minY: 1.0, maxY: baseY);
        var areaGeometry = BuildSmoothCurveGeometry(scratch, _bands.Length, closeToBaseY: baseY, minY: 1.0, maxY: baseY);

        // 1. 曲线下方渐变填充
        context.DrawGeometry(_waveAreaBrush!, null, areaGeometry);

        // 2. 顶部峰值包络残影线（仅大视图）
        if (peakCurve != null)
            context.DrawGeometry(null, _wavePeakEnvelopePen!, peakCurve);

        // 3. 多层真发光霓虹曲线
        if (compact)
        {
            context.DrawGeometry(null, _waveCompactGlowPen!, liveCurve);
            context.DrawGeometry(null, _waveCompactCorePen!, liveCurve);
        }
        else
        {
            context.DrawLine(_axisRailPen!, new Point(0, baseY), new Point(Bounds.Width, baseY));
            context.DrawGeometry(null, _waveOuterGlowPen!, liveCurve);
            context.DrawGeometry(null, _waveMidGlowPen!, liveCurve);
            context.DrawGeometry(null, _waveCorePen!, liveCurve);

            // 4. 高能量波峰点缀峰值火花
            for (var i = 1; i < _bands.Length - 1; i++)
            {
                var lvl = Level(i);
                if (lvl > 0.72 && lvl >= Level(i - 1) && lvl >= Level(i + 1))
                {
                    var pt = scratch[i];
                    var tier = EnergyTier(lvl);
                    context.DrawEllipse(_particleHaloBrushes[tier], null, pt, 5.5, 5.5);
                    context.DrawEllipse(_particleCoreBrushes[tier], null, pt, 2.0, 2.0);
                }
            }
        }
    }

    private void DrawParticles(DrawingContext context)
    {
        var compact = Bounds.Height < 32;
        var slot = Bounds.Width / _bands.Length;
        var floorY = Bounds.Height - (compact ? 2.5 : 5.0);
        var travel = Math.Max(2, floorY - (compact ? 2.5 : 8.0));

        for (var i = 0; i < _bands.Length; i++)
        {
            var cx = i * slot + slot / 2;
            var level = Level(i);
            var liveY = floorY - level * travel;
            var tier = EnergyTier(level);

            // 底部暗星座锚点（静音时仍具星空地平线感）
            if (!compact)
                context.DrawEllipse(_particleFloorDotBrush!, null, new Point(cx, floorY), 1.0, 1.0);

            // 垂直流星光丝拖尾：串联当前粒子与悬空峰值，或短尾落向基线
            var peakLevel = i < _peaks.Length ? _peaks[i] : level;
            var peakY = floorY - peakLevel * travel;
            if (!compact && level > 0.04)
            {
                var tailBottom = Math.Min(floorY, liveY + Math.Max(8.0, level * travel * 0.34));
                context.DrawLine(_particleTrailPens[tier], new Point(cx, liveY), new Point(cx, tailBottom));
            }
            if (peakLevel > level + 0.04f)
            {
                var peakTier = EnergyTier(peakLevel);
                context.DrawLine(_particleTrailPens[peakTier], new Point(cx, peakY), new Point(cx, liveY));
                if (!compact)
                {
                    // 悬浮慢落峰值星芒
                    context.DrawEllipse(_particleHaloBrushes[peakTier], null, new Point(cx, peakY), 3.4, 3.4);
                    context.DrawEllipse(_particleCoreBrushes[peakTier], null, new Point(cx, peakY), 1.3, 1.3);
                }
            }

            // 三层发光星点（外晕 + 中光 + 亮核）
            var radius = compact ? (1.1 + level * 1.4) : (1.5 + level * 2.8);
            var center = new Point(cx, liveY);
            context.DrawEllipse(_particleHaloBrushes[tier], null, center, radius * 2.1, radius * 2.1);
            context.DrawEllipse(_particleMidBrushes[tier], null, center, radius * 1.25, radius * 1.25);
            context.DrawEllipse(_particleCoreBrushes[tier], null, center, Math.Max(0.9, radius * 0.62), Math.Max(0.9, radius * 0.62));
        }
    }

    private void DrawVfd(DrawingContext context)
    {
        var slot = Bounds.Width / _bands.Length;
        var width = Math.Max(2, slot * 0.72);
        var compact = Bounds.Height < 32;
        var segHeight = compact ? 2.0 : 3.0;
        var segGap = compact ? 1.0 : 2.0;
        var step = segHeight + segGap;
        var totalSegments = Math.Max(1, (int)Math.Floor((Bounds.Height + segGap) / step));
        var midBrush = SecondaryBrush ?? PrimaryBrush!;
        var peakBrush = PeakBrush ?? midBrush;

        for (var i = 0; i < _bands.Length; i++)
        {
            var x = i * slot + (slot - width) / 2;
            var level = Level(i);
            var litCount = (int)Math.Round(level * totalSegments);
            if (level > 0.02 && litCount == 0)
                litCount = 1;

            // 大视图补充熄灭荧光暗格底纹，还原真实 VFD 玻璃管质感
            if (!compact)
            {
                for (var s = litCount; s < totalSegments; s++)
                {
                    var y = Bounds.Height - (s + 1) * step + segGap;
                    if (y < 0)
                        break;
                    context.DrawRectangle(_vfdUnlitBrush!, null, new Rect(x, y, width, segHeight), 1, 1);
                }
            }

            for (var s = 0; s < litCount; s++)
            {
                var ratio = (s + 1) / (double)totalSegments;
                var brush = ratio > 0.85
                    ? peakBrush
                    : ratio > 0.65
                        ? midBrush
                        : PrimaryBrush!;
                var y = Bounds.Height - (s + 1) * step + segGap;
                if (y < 0)
                    break;
                context.DrawRectangle(brush, null, new Rect(x, y, width, segHeight), 1, 1);
            }

            if (i < _peaks.Length && _peaks[i] > 0.04f)
            {
                var peakIdx = Math.Clamp((int)Math.Round(_peaks[i] * totalSegments) - 1, 0, totalSegments - 1);
                if (peakIdx >= litCount)
                {
                    var py = Bounds.Height - (peakIdx + 1) * step + segGap;
                    if (py >= 0)
                    {
                        if (!compact)
                            context.DrawRectangle(_vfdPeakGlowBrush!, null, new Rect(x - 1, py - 1, width + 2, segHeight + 2), 1.5, 1.5);
                        context.DrawRectangle(peakBrush, null, new Rect(x, py, width, segHeight), 1, 1);
                    }
                }
            }
        }
    }

    private Point[] EnsurePointScratch(int length)
    {
        if (_pointScratch.Length < length)
            _pointScratch = new Point[length];
        return _pointScratch;
    }

    private void FillWavePoints(float[] values, Point[] target, double baseY, double ampHeight)
    {
        var denom = Math.Max(1, values.Length - 1);
        for (var i = 0; i < values.Length; i++)
        {
            var x = i * Bounds.Width / denom;
            var v = Math.Clamp(values[i], 0f, 1f);
            var y = baseY - v * ampHeight;
            target[i] = new Point(x, y);
        }
    }

    private static StreamGeometry BuildSmoothCurveGeometry(Point[] pts, int count, double? closeToBaseY, double? minY = null, double? maxY = null)
    {
        var geom = new StreamGeometry();
        using var gc = geom.Open();
        if (count == 0)
            return geom;

        if (closeToBaseY.HasValue)
        {
            gc.BeginFigure(new Point(pts[0].X, closeToBaseY.Value), isFilled: true);
            gc.LineTo(pts[0]);
        }
        else
        {
            gc.BeginFigure(pts[0], isFilled: false);
        }

        // Catmull-Rom 转三次贝塞尔，保留峰谷的同时彻底消除折线锯齿
        for (var i = 0; i < count - 1; i++)
        {
            var p0 = i > 0 ? pts[i - 1] : pts[i];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < count ? pts[i + 2] : p2;

            var cp1Y = p1.Y + (p2.Y - p0.Y) / 6.0;
            var cp2Y = p2.Y - (p3.Y - p1.Y) / 6.0;
            if (minY.HasValue && maxY.HasValue)
            {
                cp1Y = Math.Clamp(cp1Y, minY.Value, maxY.Value);
                cp2Y = Math.Clamp(cp2Y, minY.Value, maxY.Value);
            }

            var cp1 = new Point(p1.X + (p2.X - p0.X) / 6.0, cp1Y);
            var cp2 = new Point(p2.X - (p3.X - p1.X) / 6.0, cp2Y);
            gc.CubicBezierTo(cp1, cp2, p2);
        }

        if (closeToBaseY.HasValue)
        {
            gc.LineTo(new Point(pts[count - 1].X, closeToBaseY.Value));
            gc.EndFigure(isClosed: true);
        }
        else
        {
            gc.EndFigure(isClosed: false);
        }

        return geom;
    }

    /// <summary>
    /// 极光微澜（aurora）：低矮、半透、无硬框的轻盈双层丝带 + 稀疏波峰微光。
    /// 垂直占用克制在画布下 38% 区域，为冬日飘雪、六角冰晶、顶沿彩灯与雪地小狗留足通透净空。
    /// </summary>
    private void DrawAurora(DrawingContext context)
    {
        var count = _bands.Length;
        if (count < 2)
            return;

        var compact = Bounds.Height < 32;
        var w = Bounds.Width;
        var h = Bounds.Height;
        var baseY = compact ? h - 2.0 : h - 8.0;
        var maxAmp = compact ? Math.Max(4.0, h - 5.0) : Math.Max(14.0, h * 0.34);
        var minY = compact ? 1.5 : h - maxAmp - 10.0;
        var denom = count - 1;

        // 3 点加权平滑：消除锯齿感，呈现流动极光的柔缓起伏
        for (var i = 0; i < count; i++)
        {
            var prev = i > 0 ? Level(i - 1) : Level(i);
            var curr = Level(i);
            var next = i + 1 < count ? Level(i + 1) : curr;
            var smoothed = prev * 0.24 + curr * 0.52 + next * 0.24;
            var u = i / (double)denom;
            // 柔和钟形端衰减，让极光丝带两端自然隐入空气中
            var edgeFade = Math.Sin(u * Math.PI);
            var shaped = smoothed * (0.28 + 0.72 * Math.Pow(edgeFade, 0.65));
            _auroraSmoothScratch[i] = (float)shaped;

            var x = u * w;
            var drift = Math.Sin(u * Math.PI * 2.2 + _auroraPhase * 0.32) * (compact ? 0.5 : 1.4) * (0.35 + shaped);
            var primaryY = Math.Clamp(baseY - (compact ? 1.2 : 2.2) - shaped * maxAmp + drift, minY, baseY);
            _pointScratch[i] = new Point(x, primaryY);

            var secondaryAmp = shaped * 0.62;
            var secWave = Math.Cos(u * Math.PI * 2.8 - _auroraPhase * 0.24) * (compact ? 0.45 : 1.8) * (0.25 + secondaryAmp);
            var secondaryY = Math.Clamp(baseY - (compact ? 0.8 : 1.4) - secondaryAmp * maxAmp + secWave, minY, baseY);
            _auroraSecondaryScratch[i] = new Point(x, secondaryY);
        }

        // 1. 底层极轻极光幕布渐变
        var areaGeom = BuildSmoothCurveGeometry(_pointScratch, count, baseY, minY, baseY);
        context.DrawGeometry(_auroraAreaBrush!, null, areaGeom);

        // 2. 交错副丝带（轻薄半透）
        var secondaryGeom = BuildSmoothCurveGeometry(_auroraSecondaryScratch, count, null, minY, baseY);
        context.DrawGeometry(null, _auroraSecondaryPen!, secondaryGeom);

        // 3. 主极光丝带（柔光晕 + 纤细芯线）
        var mainGeom = BuildSmoothCurveGeometry(_pointScratch, count, null, minY, baseY);
        if (compact)
        {
            context.DrawGeometry(null, _auroraCompactCorePen!, mainGeom);
            return;
        }

        context.DrawGeometry(null, _auroraOuterGlowPen!, mainGeom);
        context.DrawGeometry(null, _auroraCorePen!, mainGeom);

        // 4. 稀疏波峰微光星芒（最多 4 颗，点到即止不抢飘雪视线）
        var sparksDrawn = 0;
        var step = Math.Max(2, count / 7);
        for (var i = 1; i < count - 1 && sparksDrawn < 4; i += step)
        {
            var e = _auroraSmoothScratch[i];
            if (e < 0.34f)
                continue;
            var pt = _pointScratch[i];
            var haloR = 2.6 + e * 2.2;
            var coreR = 0.95 + e * 0.7;
            context.DrawEllipse(_auroraSparkHaloBrush!, null, pt, haloR, haloR);
            context.DrawEllipse(_auroraSparkCoreBrush!, null, pt, coreR, coreR);
            sparksDrawn++;
        }
    }

    private LinearGradientBrush GetBarBucketBrush(double level, bool mirroredLower)
    {
        var idx = Math.Clamp((int)Math.Floor(level * LevelBrushBuckets), 0, LevelBrushBuckets - 1);
        return mirroredLower ? _mirrorLowerBrushes[idx] : _barLevelBrushes[idx];
    }

    private static int EnergyTier(double level) => level > 0.82 ? 2 : level > 0.58 ? 1 : 0;

    private IBrush TierSolidBrush(double level) => level > 0.82 ? _peakSolidBrush! : level > 0.58 ? _secondarySolidBrush! : _primaryLightBrush!;

    private IBrush TierDimBrush(double level) => level > 0.82 ? _peakDimBrush! : level > 0.58 ? _secondaryDimBrush! : _primaryDimBrush!;

    private static LinearGradientBrush BuildTriColorBarBrush(
        double heightRatio,
        Color primaryBase,
        Color primaryLight,
        Color secondary,
        Color peak,
        double alphaScale,
        bool invertVertical)
    {
        Color Scale(Color c) => Color.FromArgb((byte)Math.Clamp((int)Math.Round(c.A * alphaScale), 0, 255), c.R, c.G, c.B);
        var stops = new GradientStops();

        // 顶端色由画布绝对高度 heightRatio 决定，保证矮柱只显主色、高柱才现辅色与峰值红
        if (heightRatio <= 0.55)
        {
            var topColor = LerpColor(primaryBase, primaryLight, heightRatio / 0.55);
            stops.Add(new GradientStop(Scale(topColor), 0.0));
            stops.Add(new GradientStop(Scale(primaryBase), 1.0));
        }
        else if (heightRatio <= 0.82)
        {
            var topColor = LerpColor(primaryLight, secondary, (heightRatio - 0.55) / 0.27);
            var midStop = Math.Clamp((heightRatio - 0.55) / heightRatio, 0.05, 0.90);
            stops.Add(new GradientStop(Scale(topColor), 0.0));
            stops.Add(new GradientStop(Scale(primaryLight), midStop));
            stops.Add(new GradientStop(Scale(primaryBase), 1.0));
        }
        else
        {
            var topColor = LerpColor(secondary, peak, (heightRatio - 0.82) / 0.18);
            var secStop = Math.Clamp((heightRatio - 0.82) / heightRatio, 0.05, 0.55);
            var priStop = Math.Clamp((heightRatio - 0.55) / heightRatio, secStop + 0.08, 0.92);
            stops.Add(new GradientStop(Scale(topColor), 0.0));
            stops.Add(new GradientStop(Scale(secondary), secStop));
            stops.Add(new GradientStop(Scale(primaryLight), priStop));
            stops.Add(new GradientStop(Scale(primaryBase), 1.0));
        }

        return new LinearGradientBrush
        {
            StartPoint = invertVertical ? new RelativePoint(0, 1, RelativeUnit.Relative) : new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = invertVertical ? new RelativePoint(0, 0, RelativeUnit.Relative) : new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = stops
        };
    }

    private static void ExtractPrimaryColors(IBrush brush, out Color light, out Color baseColor)
    {
        if (brush is IGradientBrush gb && gb.GradientStops.Count > 0)
        {
            light = gb.GradientStops[0].Color;
            baseColor = gb.GradientStops[^1].Color;
            return;
        }
        if (brush is ISolidColorBrush sb)
        {
            baseColor = sb.Color;
            light = BlendToWhite(sb.Color, 0.35);
            return;
        }
        baseColor = Color.FromRgb(86, 245, 196);
        light = Color.FromRgb(185, 255, 232);
    }

    private static Color? ExtractSolidColor(IBrush? brush) => brush switch
    {
        ISolidColorBrush sb => sb.Color,
        IGradientBrush gb when gb.GradientStops.Count > 0 => gb.GradientStops[0].Color,
        _ => null
    };

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    private static Color LerpColor(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * k),
            (byte)Math.Round(a.R + (b.R - a.R) * k),
            (byte)Math.Round(a.G + (b.G - a.G) * k),
            (byte)Math.Round(a.B + (b.B - a.B) * k));
    }

    private static Color BlendToWhite(Color c, double amount) => LerpColor(c, Colors.White, amount);

    private double Level(int index) => Math.Clamp(_bands[index], 0f, 1f);
}
