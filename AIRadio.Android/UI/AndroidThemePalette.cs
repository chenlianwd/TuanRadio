using Avalonia.Media;

namespace AIRadio.Android.UI;

/// <summary>
/// Android 端深/浅双色 + 5 套桌面同款复古主题色板（琥珀/翡翠/午夜/星云/冬日圣诞）。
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
        ("amber", "复古琥珀", "Retro Amber"),
        ("emerald", "翡翠黑胶", "Emerald Vinyl"),
        ("blue", "午夜电波", "Midnight Radio"),
        ("violet", "星云霓虹", "Nebula Neon"),
        ("winter", "冬日圣诞", "Winter Christmas"),
    ];

    public static AndroidThemePalette Resolve(bool isDark, string? accentKey)
    {
        var key = (accentKey ?? "amber").Trim().ToLowerInvariant();
        var (name, accentDark, secondaryDark, peakDark, accentLight, secondaryLight, starDark, starLight) = key switch
        {
            "emerald" => ("翡翠黑胶", "#10B981", "#34D399", "#FBBF24", "#047857", "#059669", "#A7F3D0", "#065F46"),
            "blue" => ("午夜电波", "#3B82F6", "#60A5FA", "#F59E0B", "#1D4ED8", "#2563EB", "#BFDBFE", "#1E40AF"),
            "violet" => ("星云霓虹", "#A855F7", "#C084FC", "#F472B6", "#7E22CE", "#9333EA", "#E9D5FF", "#581C87"),
            "winter" => ("冬日圣诞", "#DC2626", "#16A34A", "#FACC15", "#B91C1C", "#15803D", "#F8FAFC", "#991B1B"),
            _ => ("复古琥珀", "#F59E0B", "#FB923C", "#FDE047", "#B45309", "#D97706", "#FDE68A", "#92400E"),
        };

        if (isDark)
        {
            var stageBg = key == "winter" ? "#0B1624" : "#0B1020";
            return new AndroidThemePalette(
                key,
                name,
                IsDark: true,
                PageBackground: Color.Parse("#0F1218"),
                SurfaceBackground: Color.Parse("#171C26"),
                SurfaceElevated: Color.Parse("#222938"),
                StageBackground: Color.Parse(stageBg),
                BorderColor: Color.Parse("#2B3548"),
                TextPrimary: Color.Parse("#F3F6FF"),
                TextSecondary: Color.Parse("#CBD5E1"),
                TextMuted: Color.Parse("#94A3B8"),
                Accent: Color.Parse(accentDark),
                AccentSecondary: Color.Parse(secondaryDark),
                AccentForeground: key is "amber" or "emerald" ? Color.Parse("#0B0F14") : Colors.White,
                Peak: Color.Parse(peakDark),
                StarTint: Color.Parse(starDark),
                LiveBadge: Color.Parse("#4ADE80"));
        }

        return new AndroidThemePalette(
            key,
            name,
            IsDark: false,
            PageBackground: Color.Parse("#F4F5F8"),
            SurfaceBackground: Color.Parse("#FFFFFF"),
            SurfaceElevated: Color.Parse("#EAEEF5"),
            StageBackground: Color.Parse(key == "winter" ? "#132238" : "#151D2E"),
            BorderColor: Color.Parse("#D5DCE7"),
            TextPrimary: Color.Parse("#111827"),
            TextSecondary: Color.Parse("#334155"),
            TextMuted: Color.Parse("#64748B"),
            Accent: Color.Parse(accentLight),
            AccentSecondary: Color.Parse(secondaryLight),
            AccentForeground: Colors.White,
            Peak: Color.Parse("#F59E0B"),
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
}
