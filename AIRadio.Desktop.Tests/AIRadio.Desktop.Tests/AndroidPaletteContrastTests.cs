using AIRadio.Contrast;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 安卓色板的对比度门禁：搭配清单与算法和 tools/contrast 的报告工具共用一份（文字 4.5:1、图形 3:1）。
/// 不在缺口表里的格子必须过线。缺口表里是深色档「非正文文字压在比卡片更亮的底上」的格子：
/// 胶囊芯片、提示条、卡片内次级区——要过 4.5 得把字弄得接近纯白，先锁住 2026-12-22 的现值，只许变好。
/// </summary>
public class AndroidPaletteContrastTests
{
    private const int AuditedRowsPerMode = 23;

    // (深色档, 配色, 行) → 现值
    private static readonly Dictionary<(bool IsDark, string Key, string Label), double> KnownGaps = new()
    {
        [(true, "blue", "次要文字 · 胶囊芯片")] = 4.12,
        [(true, "violet", "次要文字 · 胶囊芯片")] = 4.19,
        [(true, "emerald", "次要文字 · 胶囊芯片")] = 3.90,
        [(true, "amber", "次要文字 · 胶囊芯片")] = 3.72,
        [(true, "winter", "次要文字 · 胶囊芯片")] = 3.58,
        [(true, "amber", "次要文字 · 提示条")] = 4.28,
        [(true, "winter", "次要文字 · 提示条")] = 3.93,
        [(true, "emerald", "弱化文字 · 卡片内次级区")] = 4.43,
        [(true, "amber", "弱化文字 · 卡片内次级区")] = 4.20,
        [(true, "winter", "弱化文字 · 卡片内次级区")] = 4.03,
        [(true, "blue", "弱化文字 · 胶囊芯片")] = 3.75,
        [(true, "violet", "弱化文字 · 胶囊芯片")] = 3.81,
        [(true, "emerald", "弱化文字 · 胶囊芯片")] = 3.55,
        [(true, "amber", "弱化文字 · 胶囊芯片")] = 3.39,
        [(true, "winter", "弱化文字 · 胶囊芯片")] = 3.26,
        [(true, "emerald", "弱化文字 · 提示条")] = 4.35,
        [(true, "amber", "弱化文字 · 提示条")] = 3.90,
        [(true, "winter", "弱化文字 · 提示条")] = 3.59,
        [(true, "blue", "强调色文字 · 胶囊芯片")] = 3.59,
        [(true, "violet", "强调色文字 · 胶囊芯片")] = 3.81,
        [(true, "emerald", "强调色文字 · 胶囊芯片")] = 3.52,
        [(true, "amber", "强调色文字 · 胶囊芯片")] = 3.31,
        [(true, "winter", "强调色文字 · 胶囊芯片")] = 3.30,
        [(true, "blue", "错误文字 · 胶囊芯片")] = 3.60,
        [(true, "violet", "错误文字 · 胶囊芯片")] = 3.66,
        [(true, "emerald", "错误文字 · 胶囊芯片")] = 3.41,
        [(true, "amber", "错误文字 · 胶囊芯片")] = 3.25,
        [(true, "winter", "错误文字 · 胶囊芯片")] = 3.13,
    };

    [Fact]
    public void EveryAuditedPair_MeetsItsThreshold_OrAtLeastItsRecordedFloor()
    {
        var cells = AndroidPaletteContrast.Evaluate();

        Assert.Equal(AndroidPaletteContrast.PaletteKeys.Length * 2 * AuditedRowsPerMode, cells.Count);
        var problems = new List<string>();
        foreach (var cell in cells)
        {
            if (KnownGaps.TryGetValue((cell.IsDark, cell.PaletteKey, cell.Label), out var floor))
            {
                if (cell.Ratio + 0.005 < floor)
                    problems.Add($"{Describe(cell)}：{cell.Ratio:F2}，跌破缺口表里的现值 {floor:F2}");
            }
            else if (cell.Ratio < cell.Minimum)
            {
                problems.Add($"{Describe(cell)}：{cell.Ratio:F2}，不到 {cell.Minimum}");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void KnownGaps_OnlyListPairsThatStillFallShort()
    {
        var cells = AndroidPaletteContrast.Evaluate();

        // 过了线的格子要从缺口表里拿掉，交回给阈值看管，免得它以后又掉下去没人发现
        var stale = KnownGaps.Keys
            .Select(key => cells.Single(c => c.IsDark == key.IsDark && c.PaletteKey == key.Key && c.Label == key.Label))
            .Where(cell => cell.Ratio >= cell.Minimum)
            .Select(Describe)
            .ToList();

        Assert.Empty(stale);
    }

    private static string Describe(AndroidContrastCell cell)
        => $"{(cell.IsDark ? "深色档" : "浅色档")} · {cell.PaletteName} · {cell.Label}";
}
