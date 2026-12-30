using AIRadio.Desktop.Services;

namespace AIRadio.Android.UI;

/// <summary>整页歌词的几条纯规则：哪一行该亮、滚到哪里、什么时候能展开。</summary>
internal static class LyricsSheetLayout
{
    /// <summary>现在唱到哪一行：最后一个时间不晚于当前位置的行；第一行还没到时为 -1。</summary>
    public static int ActiveIndex(IReadOnlyList<LyricLine> lines, TimeSpan position)
    {
        int lo = 0, hi = lines.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (lines[mid].Time <= position) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    /// <summary>让这一行落在可视区正中时的滚动位置；内容不够长、或到了头尾时不越过能滚的范围。</summary>
    public static double CenterOffset(double lineTop, double lineHeight, double viewportHeight, double extentHeight)
        => Math.Clamp(lineTop + lineHeight / 2 - viewportHeight / 2, 0, Math.Max(0, extentHeight - viewportHeight));

    /// <summary>有带时间的歌词才值得展开；纯音乐或没取到歌词时展开是一页空的。</summary>
    public static bool CanShow(LyricResult? lyrics)
        => lyrics is { IsInstrumental: false } && lyrics.Lines.Count > 0;
}
