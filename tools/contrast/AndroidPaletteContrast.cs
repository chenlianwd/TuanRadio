#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AIRadio.Android.UI;
using Avalonia.Media;

namespace AIRadio.Contrast;

/// <summary>一格对比度：某种前景落在某种底上，一套配色在深或浅一档里的最不利比值。</summary>
public sealed record AndroidContrastCell(
    bool IsDark,
    string PaletteKey,
    string PaletteName,
    string Label,
    double Minimum,
    double Ratio);

/// <summary>
/// 安卓色板的对比度核算：把每套配色 × 深浅两档里界面上实际会叠在一起的「前景 / 底色」算一遍。
/// 搭配清单来自扫界面代码得到的「底色画刷 → 前景画刷」用法（pair-scan.pl）。
/// 半透明的面按最不利情况合成（渐变的每一站都叠在下层的每一站上），取其中最低的比值。
/// 阈值与桌面端的门禁一致：文字 4.5:1，图形 3:1。报告工具与门禁用例共用这一份清单。
/// </summary>
public static class AndroidPaletteContrast
{
    public static readonly string[] PaletteKeys = ["blue", "violet", "emerald", "amber", "winter"];

    public static IReadOnlyList<AndroidContrastCell> Evaluate()
    {
        var cells = new List<AndroidContrastCell>();
        foreach (var isDark in new[] { true, false })
        {
            var palettes = PaletteKeys.Select(key => AndroidThemePalette.Resolve(isDark, key)).ToList();

            List<Color> Backgrounds(AndroidThemePalette palette, string kind)
            {
                var backdrop = Stops(palette.BrushBackdrop);
                var card = Layers(Stops(palette.BrushGlassCard), backdrop);
                var chip = Stops(palette.BrushGlassChip);
                return kind switch
                {
                    "page" => backdrop,
                    "card" => card,
                    "subtle" => Layers(Stops(palette.BrushGlassSubtle), card),
                    "chipOnCard" => Layers(chip, card),
                    "dock" => Layers(Stops(palette.BrushGlassDock), backdrop),
                    "warning" => Layers(Stops(palette.BrushWarningTint), card),
                    "button" => Stops(palette.BrushAccentGlass),
                    _ => throw new ArgumentException(kind),
                };
            }

            void Row(string label, string foreground, string background, double minimum)
            {
                foreach (var palette in palettes)
                {
                    var color = foreground switch
                    {
                        "primary" => palette.TextPrimary,
                        "secondary" => palette.TextSecondary,
                        "muted" => palette.TextMuted,
                        "accent" => palette.Accent,
                        "danger" => palette.Danger,
                        "buttonText" => palette.AccentForeground,
                        _ => throw new ArgumentException(foreground),
                    };
                    var worst = Backgrounds(palette, background).Min(baseColor => Ratio(color, baseColor));
                    cells.Add(new AndroidContrastCell(isDark, palette.Key, palette.DisplayName, label, minimum, worst));
                }
            }

            Row("正文 · 玻璃卡片", "primary", "card", 4.5);
            Row("正文 · 胶囊芯片", "primary", "chipOnCard", 4.5);
            Row("正文 · 提示条", "primary", "warning", 4.5);
            Row("正文 · 底栏", "primary", "dock", 4.5);
            Row("次要文字 · 玻璃卡片", "secondary", "card", 4.5);
            Row("次要文字 · 胶囊芯片", "secondary", "chipOnCard", 4.5);
            Row("次要文字 · 提示条", "secondary", "warning", 4.5);
            Row("弱化文字 · 页面", "muted", "page", 4.5);
            Row("弱化文字 · 玻璃卡片", "muted", "card", 4.5);
            Row("弱化文字 · 卡片内次级区", "muted", "subtle", 4.5);
            Row("弱化文字 · 胶囊芯片", "muted", "chipOnCard", 4.5);
            Row("弱化文字 · 提示条", "muted", "warning", 4.5);
            Row("强调色文字 · 页面", "accent", "page", 4.5);
            Row("强调色文字 · 玻璃卡片", "accent", "card", 4.5);
            Row("强调色文字 · 胶囊芯片", "accent", "chipOnCard", 4.5);
            Row("强调色文字 · 底栏", "accent", "dock", 4.5);
            Row("错误文字 · 页面", "danger", "page", 4.5);
            Row("错误文字 · 玻璃卡片", "danger", "card", 4.5);
            Row("错误文字 · 胶囊芯片", "danger", "chipOnCard", 4.5);
            Row("按钮文字 · 强调玻璃按钮", "buttonText", "button", 4.5);
            Row("强调色图形 / 图标 · 页面", "accent", "page", 3.0);
            Row("强调色图形 / 图标 · 玻璃卡片", "accent", "card", 3.0);
            Row("强调色图形 / 图标 · 胶囊芯片", "accent", "chipOnCard", 3.0);
        }

        return cells;
    }

    /// <summary>按深浅两档排成两张表；不达标的格子加粗。</summary>
    public static string Render(IEnumerable<AndroidContrastCell> cells)
    {
        var output = new StringBuilder();
        output.AppendLine("# 安卓色板对比度");
        output.AppendLine();
        output.AppendLine("阈值与桌面端门禁一致：文字 4.5:1、图形 3:1；加粗的是不达标的。");
        output.AppendLine("半透明的面按最不利情况合成（渐变的每一站叠在下层的每一站上）后取最低值，所以比真机上肉眼看到的平均情况略差。");
        output.AppendLine("搭配取自界面代码里实际出现的「底色画刷 → 前景画刷」。");

        var all = cells.ToList();
        foreach (var isDark in new[] { true, false })
        {
            var mode = all.Where(cell => cell.IsDark == isDark).ToList();
            var palettes = PaletteKeys.Select(key => mode.First(cell => cell.PaletteKey == key)).ToList();
            output.AppendLine();
            output.AppendLine($"## {(isDark ? "深色档" : "浅色档")}");
            output.AppendLine();
            output.AppendLine("| 前景 / 底 | 要 | " + string.Join(" | ", palettes.Select(palette => palette.PaletteName)) + " |");
            output.AppendLine("|" + string.Join("|", palettes.Select(_ => " --- ")) + "| --- | --- |");
            foreach (var labelGroup in mode.GroupBy(cell => cell.Label))
            {
                var row = labelGroup.OrderBy(cell => Array.IndexOf(PaletteKeys, cell.PaletteKey)).ToList();
                var values = row.Select(cell => cell.Ratio >= cell.Minimum ? cell.Ratio.ToString("F2") : $"**{cell.Ratio:F2}**");
                output.AppendLine($"| {labelGroup.Key} | {row[0].Minimum.ToString("0.0")} | " + string.Join(" | ", values) + " |");
            }
        }

        return output.ToString();
    }

    public static List<Color> Layers(List<Color> top, List<Color> bottom)
        => top.SelectMany(foreground => bottom.Select(baseColor => Over(foreground, baseColor))).ToList();

    public static List<Color> Stops(IBrush brush)
        => brush is IGradientBrush gradient
            ? gradient.GradientStops.Select(stop => stop.Color).ToList()
            : [((ISolidColorBrush)brush).Color];

    public static Color Over(Color foreground, Color background)
    {
        var alpha = foreground.A / 255.0;
        return Color.FromArgb(255,
            (byte)Math.Round(foreground.R * alpha + background.R * (1 - alpha)),
            (byte)Math.Round(foreground.G * alpha + background.G * (1 - alpha)),
            (byte)Math.Round(foreground.B * alpha + background.B * (1 - alpha)));
    }

    public static double Ratio(Color a, Color b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return la > lb ? (la + 0.05) / (lb + 0.05) : (lb + 0.05) / (la + 0.05);
    }

    public static double Luminance(Color color)
    {
        double Lin(double channel) => channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        return 0.2126 * Lin(color.R / 255.0) + 0.7152 * Lin(color.G / 255.0) + 0.0722 * Lin(color.B / 255.0);
    }
}
