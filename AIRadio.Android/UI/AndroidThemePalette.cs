using Avalonia;
using Avalonia.Media;

namespace AIRadio.Android.UI;

/// <summary>
/// Android 端深/浅双色 + 5 套复古主题的 iOS 液态玻璃（Liquid Glass）视觉色板。
/// 通过多层渐变氛围背景、半透明毛玻璃面、对角高光折射描边与柔和悬浮投影营造液态玻璃质感，
/// 全程纯 GPU 渐变/Alpha 合成，不引入高开销整屏模糊，保持中低端机流畅帧率。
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
    Color StarTint,
    Color LiveBadge)
{
    public static readonly IReadOnlyList<(string Key, string NameZh, string NameEn)> AccentPresets =
    [
        ("blue", "极光午夜", "Midnight Aurora"),
        ("violet", "星云霓虹", "Nebula Neon"),
        ("emerald", "翡翠黑胶", "Emerald Vinyl"),
        ("amber", "暖金黑胶", "Warm Champagne"),
        ("winter", "冬日圣诞", "Winter Frost"),
    ];

    public static (Color Primary, Color Secondary) SwatchColors(string key) => key.Trim().ToLowerInvariant() switch
    {
        "violet" => (Color.Parse("#8B5CF6"), Color.Parse("#EC4899")),
        "emerald" => (Color.Parse("#10B981"), Color.Parse("#06B6D4")),
        "amber" => (Color.Parse("#EAB308"), Color.Parse("#F59E0B")),
        "winter" => (Color.Parse("#EF4444"), Color.Parse("#16A34A")),
        _ => (Color.Parse("#38BDF8"), Color.Parse("#6366F1")),
    };

    public static AndroidThemePalette Resolve(bool isDark, string? accentKey)
    {
        var key = (accentKey ?? "blue").Trim().ToLowerInvariant();
        var (name, accentDark, secondaryDark, peakDark, accentLight, secondaryLight, starDark, starLight) = key switch
        {
            "emerald" => ("翡翠黑胶", "#10B981", "#06B6D4", "#34D399", "#059669", "#0891B2", "#A7F3D0", "#065F46"),
            "violet" => ("星云霓虹", "#8B5CF6", "#D946EF", "#F472B6", "#7C3AED", "#C026D3", "#E9D5FF", "#581C87"),
            "amber" => ("暖金黑胶", "#EAB308", "#F59E0B", "#FEF08A", "#B45309", "#D97706", "#FDE68A", "#92400E"),
            "winter" => ("冬日圣诞", "#EF4444", "#16A34A", "#FACC15", "#DC2626", "#15803D", "#F8FAFC", "#991B1B"),
            _ => ("极光午夜", "#3B82F6", "#6366F1", "#38BDF8", "#2563EB", "#4F46E5", "#BAE6FD", "#1E40AF"),
        };

        if (isDark)
        {
            var stageBg = key == "winter" ? "#0B1624" : "#0A1020";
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
                TextMuted: Color.Parse("#94A3B8"),
                Accent: Color.Parse(accentDark),
                AccentSecondary: Color.Parse(secondaryDark),
                AccentForeground: key is "amber" or "emerald" ? Color.Parse("#080D14") : Colors.White,
                Peak: Color.Parse(peakDark),
                StarTint: Color.Parse(starDark),
                LiveBadge: Color.Parse("#4ADE80"));
        }

        return new AndroidThemePalette(
            key,
            name,
            IsDark: false,
            PageBackground: Color.Parse("#EEF3FA"),
            SurfaceBackground: Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF),
            SurfaceElevated: Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF),
            StageBackground: Color.Parse(key == "winter" ? "#132238" : "#111A2E"),
            BorderColor: Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF),
            TextPrimary: Color.Parse("#0F172A"),
            TextSecondary: Color.Parse("#334155"),
            TextMuted: Color.Parse("#64748B"),
            Accent: Color.Parse(accentLight),
            AccentSecondary: Color.Parse(secondaryLight),
            AccentForeground: Colors.White,
            Peak: Color.Parse("#38BDF8"),
            StarTint: Color.Parse(starDark),
            LiveBadge: Color.Parse("#16A34A"));
    }

    public SolidColorBrush BrushPage => new(PageBackground);
    public SolidColorBrush BrushSurface => new(SurfaceBackground);
    public SolidColorBrush BrushElevated => new(SurfaceElevated);
    public SolidColorBrush BrushStage => new(StageBackground);
    public SolidColorBrush BrushBorder => new(BorderColor);
    public SolidColorBrush BrushTextPrimary => new(TextPrimary);
    public SolidColorBrush BrushTextSecondary => new(TextSecondary);
    public SolidColorBrush BrushTextMuted => new(TextMuted);
    public SolidColorBrush BrushAccent => new(Accent);
    public SolidColorBrush BrushAccentSecondary => new(AccentSecondary);
    public SolidColorBrush BrushAccentFg => new(AccentForeground);
    public SolidColorBrush BrushPeak => new(Peak);
    public SolidColorBrush BrushLive => new(LiveBadge);

    /// <summary>液态玻璃底层氛围背景：深邃极光渐变（暗色）或珠光云雾渐变（浅色），融入当前主题色光晕。</summary>
    public IBrush BrushBackdrop => IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(Color.Parse("#090F1E"), Accent, 0.14), 0.0),
                new GradientStop(Color.Parse("#0B1120"), 0.42),
                new GradientStop(Blend(Color.Parse("#080D1A"), AccentSecondary, 0.11), 0.78),
                new GradientStop(Color.Parse("#060912"), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(Color.Parse("#E9F1FC"), Accent, 0.07), 0.0),
                new GradientStop(Color.Parse("#F5F8FD"), 0.48),
                new GradientStop(Blend(Color.Parse("#E6EEF9"), AccentSecondary, 0.09), 1.0)
            }
        };

    /// <summary>液态玻璃卡片面：上亮下柔的半透明折射渐变。</summary>
    public IBrush BrushGlassCard => IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.2, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0x14, 0xE2, 0xEC, 0xFF), 0.45),
                new GradientStop(Color.FromArgb(0x0E, 0xC8, 0xDA, 0xFF), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.2, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0xBE, 0xF8, 0xFB, 0xFF), 0.55),
                new GradientStop(Color.FromArgb(0xAE, 0xEE, 0xF4, 0xFD), 1.0)
            }
        };

    /// <summary>折叠组内部次级玻璃区：更轻盈的层次感，避免嵌套卡片显得厚重。</summary>
    public IBrush BrushGlassSubtle => IsDark
        ? new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF))
        : new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));

    /// <summary>悬浮底栏与迷你播放器专用高密度玻璃面，保证滚过内容时依然清晰易读。</summary>
    public IBrush BrushGlassDock => IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xDC, 0x1E, 0x29, 0x3D), 0.0),
                new GradientStop(Color.FromArgb(0xEA, 0x10, 0x17, 0x26), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), 0.0),
                new GradientStop(Color.FromArgb(0xE0, 0xEE, 0xF4, 0xFC), 1.0)
            }
        };

    /// <summary>液态玻璃标志性的左上→右下高光折射描边（Fresnel 边沿高光）。</summary>
    public IBrush BrushGlassBorder => IsDark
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
    public IBrush BrushGlassChip => IsDark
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
    public IBrush BrushAccentGlass => new LinearGradientBrush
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

    /// <summary>告警/提示条与高亮横幅用的克制毛玻璃底面，避免大面积浑浊色块。</summary>
    public IBrush BrushWarningTint => IsDark
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x2A, Accent.R, Accent.G, Accent.B), 0.0),
                new GradientStop(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF), 0.55),
                new GradientStop(Color.FromArgb(0x1C, AccentSecondary.R, AccentSecondary.G, AccentSecondary.B), 1.0)
            }
        }
        : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x22, Accent.R, Accent.G, Accent.B), 0.0),
                new GradientStop(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF), 0.6),
                new GradientStop(Color.FromArgb(0x18, AccentSecondary.R, AccentSecondary.G, AccentSecondary.B), 1.0)
            }
        };

    /// <summary>带主题色轻描边的高亮卡边沿。</summary>
    public IBrush BrushAccentBorder => new SolidColorBrush(Color.FromArgb(IsDark ? (byte)0x5C : (byte)0x48, Accent.R, Accent.G, Accent.B));

    /// <summary>分组设置列表内的 1px 细分割线。</summary>
    public IBrush BrushDivider => new SolidColorBrush(IsDark
        ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)
        : Color.FromArgb(0x1A, 0x0F, 0x17, 0x2A));

    /// <summary>分段选择器（Segmented Control）凹槽底色。</summary>
    public IBrush BrushSegmentedTrack => new SolidColorBrush(IsDark
        ? Color.FromArgb(0x38, 0x05, 0x08, 0x12)
        : Color.FromArgb(0x16, 0x0F, 0x17, 0x2A));

    /// <summary>玻璃卡片的轻量化投影（小半径低开销，保证 120Hz 列表滚动不掉帧）。</summary>
    public BoxShadows GlassShadow => IsDark
        ? new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 3, Blur = 8, Spread = -2, Color = Color.FromArgb(0x38, 0x00, 0x00, 0x00) })
        : new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 4, Blur = 10, Spread = -2, Color = Color.FromArgb(0x16, 0x0F, 0x17, 0x2A) });

    /// <summary>悬浮底部 Dock 的立体投影。</summary>
    public BoxShadows DockShadow => IsDark
        ? new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 8, Blur = 18, Spread = -3, Color = Color.FromArgb(0x66, 0x00, 0x00, 0x00) })
        : new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 8, Blur = 18, Spread = -3, Color = Color.FromArgb(0x22, 0x0F, 0x17, 0x2A) });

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
