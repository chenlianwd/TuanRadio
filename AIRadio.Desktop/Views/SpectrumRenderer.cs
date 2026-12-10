using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 低分配频谱绘制器：同一份 FFT 数据支持 8 种可视风格 + 关闭（off）——
/// 经典柱状（三色渐变+峰值帽+微倒影）、镜像脉冲（中轴+三色+玻璃倒影+对称峰值）、
/// 霓虹波形（平滑贝塞尔+三层发光+面积渐变+峰值包络）、星点粒子（能量三色+光晕+流星拖尾）、
/// 复古荧光（三段色+暗格底纹+峰值慢落）、模拟 VU 表（阻尼摆针+红区刻度+峰值灯）、
/// CRT 示波器（坐标网格+多帧余晖+双极荧光波形）、极光微澜（低矮半透丝带+波峰星芒，专为雪景与静谧聆听设计）。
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
    private const int CrtTrailCapacity = 5;
    private const int VuPeakHoldFrameCount = 12;
    private const float VuPeakFallStep = 0.022f;

    private float[] _bands = Array.Empty<float>();
    private float[] _peaks = Array.Empty<float>();
    private int[] _peakHoldFrames = Array.Empty<int>();

    // Analog VU 物理阻尼状态（在 SetBands 推进，避免 Render 触发额外加速）
    private float _vuNeedle;
    private float _vuPeakNeedle;
    private int _vuPeakHoldFrames;

    // CRT 示波器环形余晖历史（预分配，热路径零分配）
    private readonly float[][] _crtHistory = new float[CrtTrailCapacity][];
    private readonly double[] _crtHistoryPhases = new double[CrtTrailCapacity];
    private int _crtHistoryHead;
    private int _crtHistoryCount;
    private double _crtPhase;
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

    // VU 表缓存
    private LinearGradientBrush? _vuDialBgBrush;
    private Pen? _vuBezelPen;
    private Pen? _vuArcPrimaryPen;
    private Pen? _vuArcSecondaryPen;
    private Pen? _vuArcPeakPen;
    private Pen? _vuTickPrimaryPen;
    private Pen? _vuTickPeakPen;
    private Pen? _vuNeedleGlowPen;
    private Pen? _vuNeedlePeakGlowPen;
    private Pen? _vuNeedlePrimaryPen;
    private Pen? _vuNeedlePeakPen;
    private Pen? _vuPeakGhostPen;
    private SolidColorBrush? _vuPivotBrush;
    private SolidColorBrush? _vuLedOffBrush;
    private SolidColorBrush? _vuLedGlowBrush;
    private FormattedText? _vuBadgeText;
    private FormattedText? _vuDbLowText;
    private FormattedText? _vuDbZeroText;
    private FormattedText? _vuDbHighText;

    // CRT 示波器缓存
    private SolidColorBrush? _crtScreenBgBrush;
    private Pen? _crtBezelPen;
    private Pen? _crtGridPen;
    private Pen? _crtCrosshairPen;
    private Pen? _crtScanlinePen;
    private readonly Pen[] _crtTrailPens = new Pen[CrtTrailCapacity - 1];
    private Pen? _crtOuterGlowPen;
    private Pen? _crtMidGlowPen;
    private Pen? _crtCorePen;
    private Pen? _crtPeakCorePen;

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
            for (var h = 0; h < CrtTrailCapacity; h++)
                _crtHistory[h] = new float[data.Length];
            Array.Clear(_crtHistoryPhases);
            _crtHistoryHead = 0;
            _crtHistoryCount = 0;
        }
        Array.Copy(data, _bands, data.Length);

        // Peak Hold / VU 阻尼 / CRT 余晖均仅在数据推入时推进，避免 Render() 额外重绘加速物理变化
        double weightedSqSum = 0;
        double weightSum = 0;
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

            // 中低频权重更高，更贴近人耳响度与模拟 VU 表摆动感
            var pos = _bands.Length <= 1 ? 0.5 : i / (double)(_bands.Length - 1);
            var weight = 1.25 - 0.55 * pos;
            weightedSqSum += level * level * weight;
            weightSum += weight;
        }

        // 更新 Analog VU 阻尼指针与峰值针
        var rms = weightSum > 0 ? Math.Sqrt(weightedSqSum / weightSum) : 0;
        var vuTarget = (float)Math.Clamp(rms * 1.15 + maxLevel * 0.25, 0.0, 1.0);
        if (vuTarget >= _vuNeedle)
            _vuNeedle += (vuTarget - _vuNeedle) * 0.48f;
        else
            _vuNeedle += (vuTarget - _vuNeedle) * 0.18f;
        if (_vuNeedle < 0.003f && vuTarget < 0.003f)
            _vuNeedle = 0f;

        if (_vuNeedle >= _vuPeakNeedle)
        {
            _vuPeakNeedle = _vuNeedle;
            _vuPeakHoldFrames = VuPeakHoldFrameCount;
        }
        else if (_vuPeakHoldFrames > 0)
        {
            _vuPeakHoldFrames--;
        }
        else
        {
            _vuPeakNeedle = Math.Max(_vuNeedle, _vuPeakNeedle - VuPeakFallStep);
        }

        // 写入 CRT 余晖环形缓冲（先更新相位再连同本帧快照一起落槽，确保静音时历史帧相位不回跳）
        if (_bands.Length > 0)
        {
            if (maxLevel > 0.02f)
                _crtPhase = (_crtPhase + 0.34) % (Math.PI * 200);
            var slot = _crtHistory[_crtHistoryHead];
            for (var i = 0; i < _bands.Length; i++)
                slot[i] = Math.Clamp(_bands[i], 0f, 1f);
            _crtHistoryPhases[_crtHistoryHead] = _crtPhase;
            _crtHistoryHead = (_crtHistoryHead + 1) % CrtTrailCapacity;
            if (_crtHistoryCount < CrtTrailCapacity)
                _crtHistoryCount++;
        }

        if (!string.Equals(StyleName, "off", StringComparison.OrdinalIgnoreCase))
            InvalidateVisual();
    }

    /// <summary>测试钩子：headless 无法断言绘制输出，事件→SetBands 接线以此锚定。</summary>
    internal float[] Bands => _bands;

    /// <summary>测试钩子：观察 Peak Hold 峰值状态。</summary>
    internal float[] Peaks => _peaks;

    /// <summary>测试钩子：观察 Analog VU 阻尼指针状态。</summary>
    internal float VuLevel => _vuNeedle;

    /// <summary>测试钩子：观察 Analog VU 峰值保持指针状态。</summary>
    internal float VuPeakLevel => _vuPeakNeedle;

    /// <summary>测试钩子：观察 CRT 示波器余晖缓冲帧数。</summary>
    internal int CrtTrailCount => _crtHistoryCount;

    /// <summary>测试钩子：读取指定帧龄（0=最新）的 CRT 记录相位。</summary>
    internal double GetCrtTrailPhase(int age)
    {
        if (age < 0 || age >= _crtHistoryCount)
            return 0;
        var idx = (_crtHistoryHead - 1 - age + CrtTrailCapacity * 2) % CrtTrailCapacity;
        return _crtHistoryPhases[idx];
    }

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
            case "vu":
                DrawVu(context);
                break;
            case "crt":
                DrawCrt(context);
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

        // Analog VU 缓存
        _vuDialBgBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(WithAlpha(primaryBase, (byte)(_isLightTheme ? 18 : 16)), 0.0),
                new GradientStop(WithAlpha(secondary, (byte)(_isLightTheme ? 10 : 8)), 1.0)
            }
        };
        _vuBezelPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 92 : 76))), 1.0);
        _vuArcPrimaryPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 195 : 185))), 1.8, lineCap: PenLineCap.Round);
        _vuArcSecondaryPen = new Pen(new SolidColorBrush(WithAlpha(secondary, (byte)(_isLightTheme ? 215 : 210))), 2.1, lineCap: PenLineCap.Round);
        _vuArcPeakPen = new Pen(new SolidColorBrush(peak), 2.6, lineCap: PenLineCap.Round);
        _vuTickPrimaryPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 175 : 165))), 1.1, lineCap: PenLineCap.Round);
        _vuTickPeakPen = new Pen(new SolidColorBrush(peak), 1.35, lineCap: PenLineCap.Round);
        _vuNeedleGlowPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 58 : 72))), 4.0, lineCap: PenLineCap.Round);
        _vuNeedlePeakGlowPen = new Pen(new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 68 : 88))), 4.4, lineCap: PenLineCap.Round);
        _vuNeedlePrimaryPen = new Pen(new SolidColorBrush(_isLightTheme ? primaryBase : primaryLight), 1.9, lineCap: PenLineCap.Round);
        _vuNeedlePeakPen = new Pen(new SolidColorBrush(peak), 2.1, lineCap: PenLineCap.Round);
        _vuPeakGhostPen = new Pen(new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 120 : 112))), 1.1, lineCap: PenLineCap.Round);
        _vuPivotBrush = new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 190 : 180)));
        _vuLedOffBrush = new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 42 : 36)));
        _vuLedGlowBrush = new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 76 : 92)));

        var typeface = new Typeface("Consolas", FontStyle.Normal, FontWeight.SemiBold);
        var labelBrush = new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 185 : 170)));
        var peakLabelBrush = new SolidColorBrush(WithAlpha(peak, (byte)(_isLightTheme ? 220 : 215)));
        _vuBadgeText = new FormattedText("VU", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, labelBrush);
        _vuDbLowText = new FormattedText("-20", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, labelBrush);
        _vuDbZeroText = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, labelBrush);
        _vuDbHighText = new FormattedText("+3", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 8.5, peakLabelBrush);

        // CRT 示波器缓存
        _crtScreenBgBrush = new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 14 : 13)));
        _crtBezelPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 96 : 74))), 1.0);
        _crtGridPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 36 : 28))), 0.8);
        _crtCrosshairPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 68 : 54))), 1.0);
        _crtScanlinePen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 12 : 10))), 1.0);

        byte[] trailAlphas = _isLightTheme ? new byte[] { 24, 44, 72, 108 } : new byte[] { 22, 42, 72, 112 };
        for (var i = 0; i < CrtTrailCapacity - 1; i++)
        {
            var c = i < 2 ? secondary : primaryBase;
            _crtTrailPens[i] = new Pen(new SolidColorBrush(WithAlpha(c, trailAlphas[i])), 1.2 + i * 0.15, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        }
        _crtOuterGlowPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 44 : 54))), 6.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _crtMidGlowPen = new Pen(new SolidColorBrush(WithAlpha(primaryBase, (byte)(_isLightTheme ? 128 : 142))), 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _crtCorePen = new Pen(new SolidColorBrush(_isLightTheme ? primaryBase : BlendToWhite(primaryLight, 0.4)), 1.35, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        _crtPeakCorePen = new Pen(new SolidColorBrush(_isLightTheme ? peak : BlendToWhite(peak, 0.25)), 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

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

    private void DrawVu(DrawingContext context)
    {
        if (Bounds.Height < 32 || Bounds.Width < 24)
        {
            DrawVuCompact(context);
            return;
        }

        // 居中表盘窗口，避免超宽屏幕拉伸失真；同时做最小宽度保护
        var dialHeight = Math.Max(36, Bounds.Height - 6);
        var dialWidth = Math.Max(16, Math.Min(Bounds.Width - 4, dialHeight * 2.25));
        var dialX = (Bounds.Width - dialWidth) * 0.5;
        var dialY = (Bounds.Height - dialHeight) * 0.5;
        var dialRect = new Rect(dialX, dialY, dialWidth, dialHeight);

        context.DrawRectangle(_vuDialBgBrush!, _vuBezelPen!, dialRect, 8, 8);
        if (dialRect.Width <= 2 || dialRect.Height <= 2)
            return;

        using (context.PushClip(dialRect.Deflate(1)))
        {
            var cx = dialRect.X + dialRect.Width * 0.5;
            var pivotY = dialRect.Bottom + dialHeight * 0.24;
            var pivot = new Point(cx, pivotY);
            var arcRadius = Math.Min(dialHeight * 0.96, dialWidth * 0.62);

            const double minAngleDeg = -46.0;
            const double maxAngleDeg = 46.0;
            const double spanDeg = maxAngleDeg - minAngleDeg;

            // 三段刻度弧线：安全区（主色）→ 暖区（辅色）→ 过载红区（峰值色）
            DrawArcPolyline(context, pivot, arcRadius, minAngleDeg, minAngleDeg + spanDeg * 0.68, _vuArcPrimaryPen!, 20);
            DrawArcPolyline(context, pivot, arcRadius, minAngleDeg + spanDeg * 0.68, minAngleDeg + spanDeg * 0.80, _vuArcSecondaryPen!, 8);
            DrawArcPolyline(context, pivot, arcRadius, minAngleDeg + spanDeg * 0.80, maxAngleDeg, _vuArcPeakPen!, 10);

            // 刻度短线（15 格，主刻度更长）
            const int tickCount = 14;
            for (var t = 0; t <= tickCount; t++)
            {
                var frac = t / (double)tickCount;
                var deg = minAngleDeg + frac * spanDeg;
                var isMajor = t is 0 or 3 or 6 or 9 or 11 or 14;
                var innerR = arcRadius - (isMajor ? 9.5 : 5.5);
                var outerR = arcRadius + (isMajor ? 2.5 : 1.0);
                var pen = frac >= 0.78 ? _vuTickPeakPen! : _vuTickPrimaryPen!;
                context.DrawLine(pen, PolarPoint(pivot, innerR, deg), PolarPoint(pivot, outerR, deg));
            }

            // 表盘刻度字样（-20 / 0 / +3 / VU）
            if (dialHeight >= 60 && arcRadius >= 72)
            {
                var pLow = PolarPoint(pivot, arcRadius - 17, minAngleDeg + 2);
                context.DrawText(_vuDbLowText!, new Point(pLow.X - _vuDbLowText!.Width * 0.5, pLow.Y - _vuDbLowText.Height * 0.5));

                var pZero = PolarPoint(pivot, arcRadius - 17, minAngleDeg + spanDeg * 0.77);
                context.DrawText(_vuDbZeroText!, new Point(pZero.X - _vuDbZeroText!.Width * 0.5, pZero.Y - _vuDbZeroText.Height * 0.5));

                var pHigh = PolarPoint(pivot, arcRadius - 17, maxAngleDeg - 3);
                context.DrawText(_vuDbHighText!, new Point(pHigh.X - _vuDbHighText!.Width * 0.5, pHigh.Y - _vuDbHighText.Height * 0.5));
            }
            if (dialHeight >= 56)
            {
                var badgeX = cx - _vuBadgeText!.Width * 0.5;
                var badgeY = Math.Min(dialRect.Bottom - 20, Math.Max(pivotY - (arcRadius - 30), dialRect.Bottom - dialHeight * 0.30)) - _vuBadgeText.Height * 0.5;
                context.DrawText(_vuBadgeText, new Point(badgeX, badgeY));
            }

            // 右上角过载 PEAK 指示灯（表盘足够宽时绘制）
            if (dialWidth >= 48)
            {
                var ledCenter = new Point(dialRect.Right - 13, dialRect.Top + 12);
                var isOverload = _vuPeakNeedle >= 0.78f;
                if (isOverload)
                    context.DrawEllipse(_vuLedGlowBrush!, null, ledCenter, 6.0, 6.0);
                context.DrawEllipse(isOverload ? _peakSolidBrush! : _vuLedOffBrush!, null, ledCenter, 2.8, 2.8);
            }

            // 峰值保持虚影细针
            if (_vuPeakNeedle > _vuNeedle + 0.03f)
            {
                var peakDeg = minAngleDeg + _vuPeakNeedle * spanDeg;
                var peakTip = PolarPoint(pivot, arcRadius + 2.0, peakDeg);
                context.DrawLine(_vuPeakGhostPen!, pivot, peakTip);
            }

            // 主阻尼指针（带微辉光；入红区切峰值色与红光）
            var needleDeg = minAngleDeg + _vuNeedle * spanDeg;
            var needleTip = PolarPoint(pivot, arcRadius + 3.5, needleDeg);
            var inRedZone = _vuNeedle >= 0.78f;
            context.DrawLine(inRedZone ? _vuNeedlePeakGlowPen! : _vuNeedleGlowPen!, pivot, needleTip);
            context.DrawLine(inRedZone ? _vuNeedlePeakPen! : _vuNeedlePrimaryPen!, pivot, needleTip);

            // 底部表轴半圆压盖
            context.DrawEllipse(_vuPivotBrush!, null, new Point(cx, dialRect.Bottom + 2), 11, 11);
        }
    }

    private void DrawVuCompact(DrawingContext context)
    {
        if (Bounds.Width <= 2 || Bounds.Height <= 2)
            return;

        var pad = Bounds.Width > 6 && Bounds.Height > 6 ? 1.0 : 0.0;
        var dialRect = new Rect(pad, pad, Math.Max(1, Bounds.Width - pad * 2), Math.Max(1, Bounds.Height - pad * 2));
        context.DrawRectangle(_vuDialBgBrush!, _vuBezelPen!, dialRect, 4, 4);
        if (dialRect.Width <= 2 || dialRect.Height <= 2)
            return;

        using (context.PushClip(dialRect.Deflate(0.5)))
        {
            var pivot = new Point(dialRect.X + dialRect.Width * 0.5, dialRect.Bottom + 3);
            var r = Math.Min(dialRect.Height * 0.92, dialRect.Width * 0.44);
            const double minDeg = -50.0;
            const double maxDeg = 50.0;
            const double span = maxDeg - minDeg;

            DrawArcPolyline(context, pivot, r, minDeg, minDeg + span * 0.74, _vuArcPrimaryPen!, 10);
            DrawArcPolyline(context, pivot, r, minDeg + span * 0.74, maxDeg, _vuArcPeakPen!, 5);

            var deg = minDeg + _vuNeedle * span;
            var tip = PolarPoint(pivot, r + 1.5, deg);
            context.DrawLine(_vuNeedle >= 0.78f ? _vuNeedlePeakPen! : _vuNeedlePrimaryPen!, pivot, tip);
        }
    }

    private void DrawCrt(DrawingContext context)
    {
        var compact = Bounds.Height < 32;
        var pad = compact ? 0.5 : 2.0;
        var screenRect = new Rect(pad, pad, Math.Max(1, Bounds.Width - pad * 2), Math.Max(1, Bounds.Height - pad * 2));
        var corner = compact ? 3.5 : 7.0;

        context.DrawRectangle(_crtScreenBgBrush!, _crtBezelPen!, screenRect, corner, corner);
        if (screenRect.Width <= 2 || screenRect.Height <= 2)
            return;

        using (context.PushClip(screenRect.Deflate(1)))
        {
            var centerY = screenRect.Y + screenRect.Height * 0.5;
            var centerX = screenRect.X + screenRect.Width * 0.5;

            // 1. 示波器坐标网格与十字刻度
            if (!compact)
            {
                const int cols = 8;
                const int rows = 4;
                for (var c = 1; c < cols; c++)
                {
                    var gx = screenRect.X + screenRect.Width * c / cols;
                    context.DrawLine(c == cols / 2 ? _crtCrosshairPen! : _crtGridPen!, new Point(gx, screenRect.Top), new Point(gx, screenRect.Bottom));
                }
                for (var r = 1; r < rows; r++)
                {
                    var gy = screenRect.Y + screenRect.Height * r / rows;
                    context.DrawLine(r == rows / 2 ? _crtCrosshairPen! : _crtGridPen!, new Point(screenRect.Left, gy), new Point(screenRect.Right, gy));
                }

                // 中心水平轴精细短刻度
                const int subTicks = 32;
                for (var t = 1; t < subTicks; t++)
                {
                    var tx = screenRect.X + screenRect.Width * t / subTicks;
                    context.DrawLine(_crtCrosshairPen!, new Point(tx, centerY - 2.5), new Point(tx, centerY + 2.5));
                }

                // 极淡 CRT 扫描线
                for (var sy = screenRect.Top + 3; sy < screenRect.Bottom; sy += 4)
                    context.DrawLine(_crtScanlinePen!, new Point(screenRect.Left, sy), new Point(screenRect.Right, sy));
            }
            else
            {
                context.DrawLine(_crtCrosshairPen!, new Point(screenRect.Left, centerY), new Point(screenRect.Right, centerY));
                context.DrawLine(_crtGridPen!, new Point(centerX, screenRect.Top), new Point(centerX, screenRect.Bottom));
            }

            if (_bands.Length < 2 || _crtHistoryCount == 0)
                return;

            var maxAmp = screenRect.Height * (compact ? 0.38 : 0.40);
            var usableWidth = Math.Max(1, screenRect.Width - (compact ? 2 : 8));
            var startX = screenRect.X + (compact ? 1 : 4);
            var scratch = EnsurePointScratch(_bands.Length);

            // 2. 历史余晖轨迹（从最旧到次新逐步增亮，回放每帧写入时的精确相位）
            var oldestOffset = _crtHistoryCount - 1;
            var trailStart = compact ? Math.Min(oldestOffset, 2) : oldestOffset;
            for (var age = trailStart; age >= 1; age--)
            {
                var histIdx = (_crtHistoryHead - 1 - age + CrtTrailCapacity * 2) % CrtTrailCapacity;
                FillCrtTracePoints(_crtHistory[histIdx], scratch, startX, usableWidth, centerY, maxAmp, _crtHistoryPhases[histIdx]);
                var geom = BuildSmoothCurveGeometry(scratch, _bands.Length, closeToBaseY: null);
                var penIdx = Math.Clamp(CrtTrailCapacity - 1 - age, 0, _crtTrailPens.Length - 1);
                context.DrawGeometry(null, _crtTrailPens[penIdx], geom);
            }

            // 3. 当前激活荧光波形（三层阴极辉光）
            var latestIdx = (_crtHistoryHead - 1 + CrtTrailCapacity) % CrtTrailCapacity;
            var latestBands = _crtHistory[latestIdx];
            FillCrtTracePoints(latestBands, scratch, startX, usableWidth, centerY, maxAmp, _crtHistoryPhases[latestIdx]);
            var activeGeom = BuildSmoothCurveGeometry(scratch, _bands.Length, closeToBaseY: null);

            float maxEnergy = 0f;
            for (var i = 0; i < latestBands.Length; i++)
            {
                if (latestBands[i] > maxEnergy)
                    maxEnergy = latestBands[i];
            }

            if (compact)
            {
                context.DrawGeometry(null, _crtMidGlowPen!, activeGeom);
                context.DrawGeometry(null, maxEnergy > 0.82f ? _crtPeakCorePen! : _crtCorePen!, activeGeom);
            }
            else
            {
                context.DrawGeometry(null, _crtOuterGlowPen!, activeGeom);
                context.DrawGeometry(null, _crtMidGlowPen!, activeGeom);
                context.DrawGeometry(null, maxEnergy > 0.82f ? _crtPeakCorePen! : _crtCorePen!, activeGeom);

                // 高瞬态热点脉冲点
                if (maxEnergy > 0.72f)
                {
                    for (var i = 1; i < latestBands.Length - 1; i++)
                    {
                        if (latestBands[i] > 0.78f && latestBands[i] >= latestBands[i - 1] && latestBands[i] >= latestBands[i + 1])
                        {
                            context.DrawEllipse(_particleHaloBrushes[2], null, scratch[i], 5.0, 5.0);
                            context.DrawEllipse(_particleCoreBrushes[2], null, scratch[i], 1.8, 1.8);
                        }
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

    private static void FillCrtTracePoints(float[] values, Point[] target, double startX, double width, double centerY, double maxAmp, double phase)
    {
        var denom = Math.Max(1, values.Length - 1);
        for (var i = 0; i < values.Length; i++)
        {
            var x = startX + i * width / denom;
            var lvl = Math.Clamp(values[i], 0f, 1f);
            // 双极示波器调制：低频平滑大摆动、高频精细涟漪，静音时平滑归零贴合中轴
            var envelope = Math.Sin(i * Math.PI / denom);
            var carrier = Math.Sin(i * 1.45 + phase) * 0.76 + Math.Cos(i * 2.9 - phase * 0.6) * 0.24;
            var signed = lvl * carrier * (0.55 + 0.45 * envelope);
            var y = centerY - signed * maxAmp;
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
            var drift = Math.Sin(u * Math.PI * 2.2 + _crtPhase * 0.32) * (compact ? 0.5 : 1.4) * (0.35 + shaped);
            var primaryY = Math.Clamp(baseY - (compact ? 1.2 : 2.2) - shaped * maxAmp + drift, minY, baseY);
            _pointScratch[i] = new Point(x, primaryY);

            var secondaryAmp = shaped * 0.62;
            var secWave = Math.Cos(u * Math.PI * 2.8 - _crtPhase * 0.24) * (compact ? 0.45 : 1.8) * (0.25 + secondaryAmp);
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

    private static void DrawArcPolyline(DrawingContext context, Point pivot, double radius, double startDeg, double endDeg, IPen pen, int segments)
    {
        var prev = PolarPoint(pivot, radius, startDeg);
        for (var s = 1; s <= segments; s++)
        {
            var deg = startDeg + (endDeg - startDeg) * s / segments;
            var next = PolarPoint(pivot, radius, deg);
            context.DrawLine(pen, prev, next);
            prev = next;
        }
    }

    private static Point PolarPoint(Point center, double radius, double angleDegFromUp)
    {
        var rad = angleDegFromUp * Math.PI / 180.0;
        return new Point(center.X + radius * Math.Sin(rad), center.Y - radius * Math.Cos(rad));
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
