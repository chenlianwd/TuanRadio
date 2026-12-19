using System.Text;
using AIRadio.Android.UI;
using Avalonia;
using Avalonia.Media;

// 安卓色板对比度报告：把每套配色 × 深浅两档里界面上实际会叠在一起的「前景 / 底色」算一遍。
// 搭配清单来自扫界面代码得到的「底色画刷 → 前景画刷」用法（pair-scan.pl）。
// 半透明的面按最不利情况合成（渐变的每一站都叠在下层的每一站上），取其中最低的比值。
// 阈值与桌面端的门禁一致：文字 4.5:1，图形 3:1。只出报告，不改颜色。

var report = BuildReport();
if (args.Length > 0)
{
    File.WriteAllText(args[0], report, new UTF8Encoding(false));
    Console.WriteLine($"written {args[0]}");
}
else
{
    Console.OutputEncoding = new UTF8Encoding(false);
    Console.Write(report);
}

static string BuildReport()
{
    string[] keys = ["blue", "violet", "emerald", "amber", "winter"];
    var output = new StringBuilder();
    output.AppendLine("# 安卓色板对比度");
    output.AppendLine();
    output.AppendLine("阈值与桌面端门禁一致：文字 4.5:1、图形 3:1；加粗的是不达标的。");
    output.AppendLine("半透明的面按最不利情况合成（渐变的每一站叠在下层的每一站上）后取最低值，所以比真机上肉眼看到的平均情况略差。");
    output.AppendLine("搭配取自界面代码里实际出现的「底色画刷 → 前景画刷」。");

    foreach (var isDark in new[] { true, false })
    {
        var palettes = keys.Select(key => AndroidThemePalette.Resolve(isDark, key)).ToList();
        var header = new List<string> { "前景 / 底", "要" };
        header.AddRange(palettes.Select(palette => palette.DisplayName));
        var rows = new List<List<string>>();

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
            var cells = new List<string> { label, minimum.ToString("0.0") };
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
                cells.Add(worst >= minimum ? worst.ToString("F2") : $"**{worst:F2}**");
            }

            rows.Add(cells);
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

        output.AppendLine();
        output.AppendLine($"## {(isDark ? "深色档" : "浅色档")}");
        output.AppendLine();
        output.AppendLine("| " + string.Join(" | ", header) + " |");
        output.AppendLine("|" + string.Join("|", header.Select(_ => " --- ")) + "|");
        foreach (var row in rows)
            output.AppendLine("| " + string.Join(" | ", row) + " |");
    }

    return output.ToString();
}

static List<Color> Layers(List<Color> top, List<Color> bottom)
    => top.SelectMany(foreground => bottom.Select(baseColor => Over(foreground, baseColor))).ToList();

static List<Color> Stops(IBrush brush)
    => brush is IGradientBrush gradient
        ? gradient.GradientStops.Select(stop => stop.Color).ToList()
        : [((ISolidColorBrush)brush).Color];

static Color Over(Color foreground, Color background)
{
    var alpha = foreground.A / 255.0;
    return Color.FromArgb(255,
        (byte)Math.Round(foreground.R * alpha + background.R * (1 - alpha)),
        (byte)Math.Round(foreground.G * alpha + background.G * (1 - alpha)),
        (byte)Math.Round(foreground.B * alpha + background.B * (1 - alpha)));
}

static double Ratio(Color a, Color b)
{
    var la = Luminance(a);
    var lb = Luminance(b);
    return la > lb ? (la + 0.05) / (lb + 0.05) : (lb + 0.05) / (la + 0.05);
}

static double Luminance(Color color)
{
    double Lin(double channel) => channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
    return 0.2126 * Lin(color.R / 255.0) + 0.7152 * Lin(color.G / 255.0) + 0.0722 * Lin(color.B / 255.0);
}
