using AIRadio.Android.UI;
using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests.Android;

// 整页歌词的几条规则：唱到哪一行、滚到哪里、什么时候能展开
public sealed class LyricsSheetLayoutTests
{
    private static readonly LyricLine[] Lines =
    [
        new(TimeSpan.FromSeconds(5), "first"),
        new(TimeSpan.FromSeconds(9), "second"),
        new(TimeSpan.FromSeconds(20), "third"),
    ];

    [Fact]
    public void ActiveIndex_AtDuplicateTimestampSelectsLastMatchingLine()
    {
        var lines = Enumerable.Range(0, 10000).Select(i => new LyricLine(TimeSpan.FromSeconds(i / 2), "")).ToArray();
        Assert.Equal(6001, LyricsSheetLayout.ActiveIndex(lines, TimeSpan.FromSeconds(3000)));
        Assert.Equal(1, LyricsSheetLayout.ActiveIndex(lines, TimeSpan.Zero));
    }

    [Fact]
    public void ActiveIndex_FollowsThePlayPosition()
    {
        Assert.Equal(-1, LyricsSheetLayout.ActiveIndex(Lines, TimeSpan.Zero));            // 前奏还没唱
        Assert.Equal(0, LyricsSheetLayout.ActiveIndex(Lines, TimeSpan.FromSeconds(5)));   // 正好到第一行
        Assert.Equal(0, LyricsSheetLayout.ActiveIndex(Lines, TimeSpan.FromSeconds(8.9)));
        Assert.Equal(1, LyricsSheetLayout.ActiveIndex(Lines, TimeSpan.FromSeconds(9)));
        Assert.Equal(2, LyricsSheetLayout.ActiveIndex(Lines, TimeSpan.FromSeconds(100))); // 唱完了停在最后一行
        Assert.Equal(-1, LyricsSheetLayout.ActiveIndex([], TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void CenterOffset_PutsTheLineInTheMiddleOfTheViewport()
    {
        // 可视区 600 高：离内容顶 400、高 40 的一行，正中在 420，滚到 120 才落在 300
        Assert.Equal(120, LyricsSheetLayout.CenterOffset(lineTop: 400, lineHeight: 40, viewportHeight: 600, extentHeight: 3000));
    }

    [Fact]
    public void CenterOffset_NeverLeavesTheScrollableRange()
    {
        // 内容比可视区短：不滚
        Assert.Equal(0, LyricsSheetLayout.CenterOffset(100, 20, 600, 300));
        // 头上几行：不滚到负数
        Assert.Equal(0, LyricsSheetLayout.CenterOffset(10, 20, 600, 3000));
        // 最后一行：最多滚到底
        Assert.Equal(2400, LyricsSheetLayout.CenterOffset(2900, 80, 600, 3000));
    }

    [Fact]
    public void CanShow_NeedsTimedLyrics()
    {
        Assert.False(LyricsSheetLayout.CanShow(null));
        Assert.False(LyricsSheetLayout.CanShow(new LyricResult()));
        Assert.False(LyricsSheetLayout.CanShow(new LyricResult { Lines = [] }));

        // 标着纯音乐的，哪怕带着几行说明文字，也不展开
        Assert.False(LyricsSheetLayout.CanShow(new LyricResult { IsInstrumental = true, Lines = Lines }));
        Assert.True(LyricsSheetLayout.CanShow(new LyricResult { Lines = Lines }));
    }
}
