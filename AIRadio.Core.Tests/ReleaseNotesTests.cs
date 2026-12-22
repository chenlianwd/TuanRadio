using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

// 发布说明摘要与界面语言对不对得上：对不上时两端都只显示版本与发布页链接
public sealed class ReleaseNotesTests
{
    [Theory]
    [InlineData("zh", true)]
    [InlineData("en", false)]
    public void MatchesUiLanguage_ChineseBody(string uiLanguage, bool expected)
    {
        var notes = new ReleaseNotes(["新增标题栏更新提醒", "Fix sleep timer"]);

        Assert.Equal(expected, notes.MatchesUiLanguage(uiLanguage));
    }

    [Theory]
    [InlineData("zh", false)]
    [InlineData("en", true)]
    public void MatchesUiLanguage_EnglishOnlyBody(string uiLanguage, bool expected)
    {
        var notes = new ReleaseNotes(["Title bar update reminder", "Sleep timer fixes"]);

        Assert.Equal(expected, notes.MatchesUiLanguage(uiLanguage));
    }

    [Fact]
    public void Extract_PrefersTheChangelogSection_StripsMarkup_AndCapsAtThreeItems()
    {
        const string body = """
        TuanRadio v9.9.9
        ## 下载安装
        - 下载 `Setup.exe`
        ## 本版更新
        - **标题栏**提醒新版本，[详情](https://example.com)
        - 修复睡眠定时
        - <b>支持</b>深浅色
        - 第四条不显示
        """;

        var notes = ReleaseNotesExtractor.Extract(body);

        Assert.NotNull(notes);
        Assert.Equal(new[] { "标题栏提醒新版本，详情", "修复睡眠定时", "支持深浅色" }, notes!.Items);
        Assert.True(notes.MatchesUiLanguage("zh"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("## 本版更新\n- ![封面](https://example.com/a.png)")]
    public void Extract_NothingUsable_ReturnsNull(string? body)
        => Assert.Null(ReleaseNotesExtractor.Extract(body));
}
