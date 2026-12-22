using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace AIRadio.Android.UI;

/// <summary>
/// Android 端深/浅双色 + 5 套复古主题的 iOS 液态玻璃（Liquid Glass）视觉色板。
/// 通过多层渐变氛围背景、半透明毛玻璃面、对角高光折射描边与柔和悬浮投影营造液态玻璃质感，
/// 全程纯 GPU 渐变/Alpha 合成并按 (IsDark, Key) 缓存全部画刷实例，消除列表与刷新时的重复对象分配。
/// </summary>
public sealed record AndroidThemePalette(
    string Key,
    string DisplayName,
    bool IsDark,
    Color PageBackground,
    Color SurfaceBackground,
    Color SurfaceElevated,
    Color StageBackground,
    Color BorderColor,
    Color TextPrimary,
    Color TextSecondary,
    Color TextMuted,
    Color Accent,
    Color AccentSecondary,
    Color AccentForeground,
    Color Peak,
    Color StageAccent,
    Color StageAccentSecondary,
    Color StagePeak,
    Color StarTint,
    Color LiveBadge,
    Color Danger)
{
    private static readonly ConcurrentDictionary<(bool IsDark, string Key), AndroidThemePalette> PaletteCache = new();

    // 名称表在设置模型里（纯数据）：对话改设置的回执也要按当前语言写出配色名称，那一层不编界面
    public static readonly IReadOnlyList<(string Key, string NameZh, string NameEn)> AccentPresets = AIRadio.Android.Platform.AndroidAccentPalettes.Presets;

    public static (Color Primary, Color Secondary) SwatchColors(string key) => key.Trim().ToLowerInvariant() switch
    {
        "violet" => (Color.Parse("#8B5CF6"), Color.Parse("#EC4899")),
        "emerald" => (Color.Parse("#10B981"), Color.Parse("#06B6D4")),
        "amber" => (Color.Parse("#EAB308"), Color.Parse("#F59E0B")),
        "winter" => (Color.Parse("#EBC474"), Color.Parse("#1B6B46")),
        _ => (Color.Parse("#38BDF8"), Color.Parse("#6366F1")),
    };

    public static AndroidThemePalette Resolve(bool isDark, string? accentKey)
    {
        var key = (accentKey ?? "blue").Trim().ToLowerInvariant();
        if (key is not ("blue" or "violet" or "emerald" or "amber" or "winter"))
            key = "blue";
        return PaletteCache.GetOrAdd((isDark, key), static tuple => CreatePalette(tuple.IsDark, tuple.Key));
    }

    private static AndroidThemePalette CreatePalette(bool isDark, string key)
    {
        // 深色档的界面强调色（accentOnDark / secondaryOnDark）比舞台用的提亮：
        // 中等明度的强调色压在深色玻璃上，当文字看不清（对比度不到 4.5:1）；舞台里的频谱照旧用饱和的那一版
        var (name, accentDark, secondaryDark, peakDark, accentOnDark, secondaryOnDark, accentLight, secondaryLight, peakLight, starDark) = key switch
        {
            "emerald" => ("翡翠黑胶", "#10B981", "#06B6D4", "#34D399", "#5EE0B0", "#06B6D4", "#065F46", "#0E7490", "#0D9488", "#A7F3D0"),
            "violet" => ("星云霓虹", "#8B5CF6", "#D946EF", "#F472B6", "#CFC3FE", "#D946EF", "#6D28D9", "#C026D3", "#D946EF", "#E9D5FF"),
            "amber" => ("暖金黑胶", "#EAB308", "#F59E0B", "#FEF08A", "#FBBF24", "#F59E0B", "#92400E", "#B45309", "#D97706", "#FDE68A"),
            // 冬日圣诞：深色走壁炉暖香槟金、浅色走冷杉松绿，纯同类色层次，彻底告别红配绿按钮冲突
            "winter" => ("冬日圣诞", "#F0C674", "#D3943E", "#FFE7B3", "#F0C674", "#D3943E", "#1B6B46", "#278259", "#C43043", "#F4F9FF"),
            _ => ("极光午夜", "#3B82F6", "#6366F1", "#38BDF8", "#9FCAFD", "#818CF8", "#1D4ED8", "#4F46E5", "#0284C7", "#BAE6FD"),
        };

        // 复古舞台始终是深色夜空/冷杉玻璃底，舞台内频谱一律采用高明度暗色系荧光色，避免浅色全局模式下频谱过暗隐形
        var stageAccent = Color.Parse(accentDark);
        var stageSecondary = Color.Parse(secondaryDark);
        var stagePeak = Color.Parse(peakDark);

        if (isDark)
        {
            var stageBg = key == "winter" ? "#081512" : "#0A1020";
            return new AndroidThemePalette(
                key,
                name,
                IsDark: true,
                PageBackground: Color.Parse("#070B14"),
                SurfaceBackground: Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
                SurfaceElevated: Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF),
                StageBackground: Color.Parse(stageBg),
                BorderColor: Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF),
                TextPrimary: Color.Parse("#F8FAFC"),
                TextSecondary: Color.Parse("#CBD5E1"),
                // 弱化文字与错误文字要能在玻璃卡片上过 4.5:1（2026-12-22 按对比度报告提亮）
                TextMuted: Color.Parse("#C0CCDA"),
                Accent: Color.Parse(accentOnDark),
                AccentSecondary: Color.Parse(secondaryOnDark),
                AccentForeground: Color.Parse("#141008"),
                Peak: stagePeak,
                StageAccent: stageAccent,
                StageAccentSecondary: stageSecondary,
                StagePeak: stagePeak,
                StarTint: Color.Parse(starDark),
                LiveBadge: Color.Parse("#4ADE80"),
                Danger: Color.Parse("#FFB4AB"));
        }

        return new AndroidThemePalette(
            key,
            name,
            IsDark: false,
            PageBackground: Color.Parse("#EEF3FA"),
            SurfaceBackground: Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF),
            SurfaceElevated: Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF),
            StageBackground: Color.Parse(key == "winter" ? "#0F211C" : "#111A2E"),
            BorderColor: Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF),
            TextPrimary: Color.Parse("#0F172A"),
            TextSecondary: Color.Parse("#334155"),
            // 浅色档反过来：强调色、弱化文字与错误文字压暗一档，落在页面上就过 4.5:1
            TextMuted: Color.Parse("#475569"),
            Accent: Color.Parse(accentLight),
            AccentSecondary: Color.Parse(secondaryLight),
            AccentForeground: Colors.White,
            Peak: Color.Parse(peakLight),
            StageAccent: stageAccent,
            StageAccentSecondary: stageSecondary,
            StagePeak: stagePeak,
            StarTint: Color.Parse(starDark),
            LiveBadge: Color.Parse("#16A34A"),
            Danger: Color.Parse("#B91C1C"));
    }

    private IBrush? _brushPage;
    private IBrush? _brushSurface;
    private IBrush? _brushElevated;
    private IBrush? _brushStage;
    private IBrush? _brushBorder;
    private IBrush? _brushTextPrimary;
    private IBrush? _brushTextSecondary;
    private IBrush? _brushTextMuted;
    private IBrush? _brushAccent;
    private IBrush? _brushAccentSecondary;
    private IBrush? _brushAccentFg;
    private IBrush? _brushPeak;
    private IBrush? _brushStageAccent;
    private IBrush? _brushStageAccentSecondary;
    private IBrush? _brushStagePeak;
    private IBrush? _brushLive;
    private IBrush? _brushDanger;
    private IBrush? _brushBackdrop;
    private IBrush? _brushGlassCard;
    private IBrush? _brushGlassSubtle;
    private IBrush? _brushGlassDock;
    private IBrush? _brushGlassLens;
    private IBrush? _brushGlassLensBorder;
    private IBrush? _brushGlassLensHighlight;
    private IBrush? _brushGlassBorder;
    private IBrush? _brushGlassChip;
    private IBrush? _brushAccentGlass;
    private IBrush? _brushWarningTint;
    private IBrush? _brushAccentBorder;
    private IBrush? _brushDivider;
    private IBrush? _brushSegmentedTrack;
    private BoxShadows? _glassShadow;
    private BoxShadows? _dockShadow;
    private BoxShadows? _lensShadow;
    private BoxShadows? _lensDragShadow;
    private BoxShadows? _accentGlowShadow;

    public IBrush BrushPage => _brushPage ??= new ImmutableSolidColorBrush(PageBackground);
    public IBrush BrushSurface => _brushSurface ??= new ImmutableSolidColorBrush(SurfaceBackground);
    public IBrush BrushElevated => _brushElevated ??= new ImmutableSolidColorBrush(SurfaceElevated);
    public IBrush BrushStage => _brushStage ??= new ImmutableSolidColorBrush(StageBackground);
    public IBrush BrushBorder => _brushBorder ??= new ImmutableSolidColorBrush(BorderColor);
    public IBrush BrushTextPrimary => _brushTextPrimary ??= new ImmutableSolidColorBrush(TextPrimary);
    public IBrush BrushTextSecondary => _brushTextSecondary ??= new ImmutableSolidColorBrush(TextSecondary);
    public IBrush BrushTextMuted => _brushTextMuted ??= new ImmutableSolidColorBrush(TextMuted);
    public IBrush BrushAccent => _brushAccent ??= new ImmutableSolidColorBrush(Accent);
    public IBrush BrushAccentSecondary => _brushAccentSecondary ??= new ImmutableSolidColorBrush(AccentSecondary);
    public IBrush BrushAccentFg => _brushAccentFg ??= new ImmutableSolidColorBrush(AccentForeground);
    public IBrush BrushPeak => _brushPeak ??= new ImmutableSolidColorBrush(Peak);
    public IBrush BrushStageAccent => _brushStageAccent ??= new ImmutableSolidColorBrush(StageAccent);
    public IBrush BrushStageAccentSecondary => _brushStageAccentSecondary ??= new ImmutableSolidColorBrush(StageAccentSecondary);
    public IBrush BrushStagePeak => _brushStagePeak ??= new ImmutableSolidColorBrush(StagePeak);
    public IBrush BrushLive => _brushLive ??= new ImmutableSolidColorBrush(LiveBadge);
    public IBrush BrushDanger => _brushDanger ??= new ImmutableSolidColorBrush(Danger);

    // 深色档的环境色（氛围背景、底栏、滑块透镜、提示条）用舞台那版饱和强调色：
    // 界面强调色提亮之后，环境光保持原来的深浅，压在上面的字也不会跟着变淡
    /// <summary>液态玻璃底层氛围背景：深邃极光渐变（暗色）或珠光云雾渐变（浅色），融入当前主题色光晕。</summary>
    public IBrush BrushBackdrop => _brushBackdrop ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(Color.Parse("#091020"), StageAccent, 0.17), 0.0),
                new GradientStop(Color.Parse("#0A101E"), 0.44),
                new GradientStop(Blend(Color.Parse("#070C18"), StageAccentSecondary, 0.13), 0.80),
                new GradientStop(Color.Parse("#050811"), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(Color.Parse("#EAF1FC"), Accent, 0.08), 0.0),
                new GradientStop(Color.Parse("#F6F9FE"), 0.48),
                new GradientStop(Blend(Color.Parse("#E5EDF9"), AccentSecondary, 0.10), 1.0)
            }
        };

    /// <summary>液态玻璃卡片面：上亮下柔的半透明折射渐变。</summary>
    public IBrush BrushGlassCard => _brushGlassCard ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.2, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x16, 0xE2, 0xEC, 0xFF), 0.45),
                new GradientStop(Color.FromArgb(0x10, 0xC8, 0xDA, 0xFF), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.2, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0xC8, 0xF8, 0xFB, 0xFF), 0.55),
                new GradientStop(Color.FromArgb(0xB8, 0xEE, 0xF4, 0xFD), 1.0)
            }
        };

    /// <summary>折叠组内部次级玻璃区：更轻盈的层次感，避免嵌套卡片显得厚重。</summary>
    public IBrush BrushGlassSubtle => _brushGlassSubtle ??= IsDark
        ? new ImmutableSolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF))
        : new ImmutableSolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));

    /// <summary>悬浮底栏与迷你播放器专用高通透玻璃面，兼顾折射通透感与文字可读性。</summary>
    public IBrush BrushGlassDock => _brushGlassDock ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(Color.FromArgb(0xCC, 0x1D, 0x28, 0x3D), StageAccent, 0.07), 0.0),
                new GradientStop(Color.FromArgb(0xDD, 0x0E, 0x15, 0x24), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xDE, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0xCC, 0xEB, 0xF2, 0xFC), 1.0)
            }
        };

    /// <summary>可拖动液态玻璃滑块胶囊底面（模拟 iOS Liquid Glass 折射透镜）。</summary>
    public IBrush BrushGlassLens => _brushGlassLens ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.85, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF), StageAccent, 0.28), 0.0),
                new GradientStop(Blend(Color.FromArgb(0x2C, 0xD8, 0xE6, 0xFF), StageAccent, 0.24), 0.52),
                new GradientStop(Blend(Color.FromArgb(0x36, 0xC6, 0xDC, 0xFF), StageAccentSecondary, 0.22), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.85, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Blend(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF), Accent, 0.06), 0.55),
                new GradientStop(Blend(Color.FromArgb(0xE8, 0xF2, 0xF7, 0xFF), Accent, 0.12), 1.0)
            }
        };

    /// <summary>液态玻璃透镜的 Fresnel 高光折射边沿。</summary>
    public IBrush BrushGlassLensBorder => _brushGlassLensBorder ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xA8, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x52, StageAccent.R, StageAccent.G, StageAccent.B), 0.5),
                new GradientStop(Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x48, Accent.R, Accent.G, Accent.B), 0.55),
                new GradientStop(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF), 1.0)
            }
        };

    /// <summary>液态玻璃透镜顶部的弧面镜面反光层。</summary>
    public IBrush BrushGlassLensHighlight => _brushGlassLensHighlight ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.62)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.58)
            }
        };

    /// <summary>液态玻璃标志性的左上→右下高光折射描边（Fresnel 边沿高光）。</summary>
    public IBrush BrushGlassBorder => _brushGlassBorder ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x64, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), 0.45),
                new GradientStop(Color.FromArgb(0x16, 0xB8, 0xD0, 0xFF), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x78, 0xB4, 0xC6, 0xE2), 0.55),
                new GradientStop(Color.FromArgb(0x5A, 0x94, 0xAB, 0xCE), 1.0)
            }
        };

    /// <summary>半透明胶囊按钮/芯片底面。</summary>
    public IBrush BrushGlassChip => _brushGlassChip ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0xB4, 0xE6, 0xEE, 0xFA), 1.0)
            }
        };

    /// <summary>带顶部高光的主题强调液态玻璃按钮。</summary>
    public IBrush BrushAccentGlass => _brushAccentGlass ??= new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Blend(Accent, Colors.White, IsDark ? 0.22 : 0.16), 0.0),
            new GradientStop(Accent, 0.55),
            new GradientStop(AccentSecondary, 1.0)
        }
    };

    /// <summary>告警/提示条与高亮选中卡用的柔和同色系玻璃底面，消除浅色模式下的白色眩光断层。</summary>
    public IBrush BrushWarningTint => _brushWarningTint ??= IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x2A, StageAccent.R, StageAccent.G, StageAccent.B), 0.0),
                new GradientStop(Color.FromArgb(0x18, StageAccent.R, StageAccent.G, StageAccent.B), 0.55),
                new GradientStop(Color.FromArgb(0x20, StageAccentSecondary.R, StageAccentSecondary.G, StageAccentSecondary.B), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), Accent, 0.14), 0.0),
                new GradientStop(Blend(Color.FromArgb(0xEA, 0xFF, 0xFF, 0xFF), Accent, 0.08), 0.55),
                new GradientStop(Blend(Color.FromArgb(0xEE, 0xF5, 0xF9, 0xFF), AccentSecondary, 0.13), 1.0)
            }
        };

    /// <summary>带主题色轻描边的高亮卡边沿。</summary>
    public IBrush BrushAccentBorder => _brushAccentBorder ??= new ImmutableSolidColorBrush(Color.FromArgb(IsDark ? (byte)0x5C : (byte)0x48, Accent.R, Accent.G, Accent.B));

    /// <summary>分组设置列表内的 1px 细分割线。</summary>
    public IBrush BrushDivider => _brushDivider ??= new ImmutableSolidColorBrush(IsDark
        ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)
        : Color.FromArgb(0x1A, 0x0F, 0x17, 0x2A));

    /// <summary>分段选择器（Segmented Control）凹槽底色。</summary>
    public IBrush BrushSegmentedTrack => _brushSegmentedTrack ??= new ImmutableSolidColorBrush(IsDark
        ? Color.FromArgb(0x38, 0x05, 0x08, 0x12)
        : Color.FromArgb(0x16, 0x0F, 0x17, 0x2A));

    /// <summary>玻璃卡片的轻量化投影（小半径低开销，保证 120Hz 列表滚动不掉帧）。</summary>
    public BoxShadows GlassShadow => _glassShadow ??= IsDark
        ? new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 3, Blur = 8, Spread = -2, Color = Color.FromArgb(0x38, 0x00, 0x00, 0x00) })
        : new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 4, Blur = 10, Spread = -2, Color = Color.FromArgb(0x16, 0x0F, 0x17, 0x2A) });

    /// <summary>悬浮底部 Dock 的立体投影。</summary>
    public BoxShadows DockShadow => _dockShadow ??= IsDark
        ? new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 8, Blur = 20, Spread = -3, Color = Color.FromArgb(0x6E, 0x00, 0x00, 0x00) })
        : new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 8, Blur = 20, Spread = -3, Color = Color.FromArgb(0x24, 0x0F, 0x17, 0x2A) });

    /// <summary>液态玻璃滑块静止时的轻悬浮阴影。</summary>
    public BoxShadows LensShadow => _lensShadow ??= IsDark
        ? new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 3, Blur = 10, Spread = -1, Color = Color.FromArgb(0x48, 0x00, 0x00, 0x00) })
        : new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 3, Blur = 10, Spread = -1, Color = Color.FromArgb(0x22, 0x0F, 0x17, 0x2A) });

    /// <summary>手指拖动液态玻璃滑块时的抬升立体阴影。</summary>
    public BoxShadows LensDragShadow => _lensDragShadow ??= IsDark
        ? new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 6, Blur = 16, Spread = 0, Color = Color.FromArgb(0x60, StageAccent.R, StageAccent.G, StageAccent.B) })
        : new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 6, Blur = 16, Spread = -1, Color = Color.FromArgb(0x36, Accent.R, Accent.G, Accent.B) });

    /// <summary>主播放按钮的柔和主题光晕阴影。</summary>
    public BoxShadows AccentGlowShadow => _accentGlowShadow ??= IsDark
        ? new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 6, Blur = 18, Spread = -2, Color = Color.FromArgb(0x66, Accent.R, Accent.G, Accent.B) })
        : new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 6, Blur = 16, Spread = -2, Color = Color.FromArgb(0x48, Accent.R, Accent.G, Accent.B) });

    private static Color Blend(Color baseColor, Color tint, double amount)
    {
        var t = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromArgb(
            baseColor.A,
            (byte)Math.Round(baseColor.R + (tint.R - baseColor.R) * t),
            (byte)Math.Round(baseColor.G + (tint.G - baseColor.G) * t),
            (byte)Math.Round(baseColor.B + (tint.B - baseColor.B) * t));
    }
}
