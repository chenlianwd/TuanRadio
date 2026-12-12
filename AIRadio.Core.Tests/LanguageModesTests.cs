using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class LanguageModesTests
{
    [Theory]
    [InlineData(null, LanguageModes.System)]
    [InlineData("", LanguageModes.System)]
    [InlineData("   ", LanguageModes.System)]
    [InlineData("system", LanguageModes.System)]
    [InlineData(" SYSTEM ", LanguageModes.System)]
    [InlineData("zh", LanguageModes.Zh)]
    [InlineData("EN", LanguageModes.En)]
    [InlineData(" zh ", LanguageModes.Zh)]
    [InlineData("fr", LanguageModes.System)]
    [InlineData("dark", LanguageModes.System)]
    public void Normalize_KeepsManualChoicesAndFallsBackToSystem(string? mode, string expected)
    {
        Assert.Equal(expected, LanguageModes.Normalize(mode));
    }

    [Theory]
    [InlineData(LanguageModes.Zh, new[] { "en-US" }, LanguageModes.Zh)]
    [InlineData(LanguageModes.En, new[] { "zh-CN" }, LanguageModes.En)]
    // 手动选择按 Normalize 的口径识别：大小写与首尾空白不敏感
    [InlineData(" EN ", new[] { "zh-CN" }, LanguageModes.En)]
    public void Resolve_ManualChoiceWinsOverSystemLanguage(string mode, string[] systemLanguages, string expected)
    {
        Assert.Equal(expected, LanguageModes.Resolve(mode, systemLanguages));
    }

    [Theory]
    [InlineData("zh", LanguageModes.Zh)]
    [InlineData("zh-CN", LanguageModes.Zh)]
    [InlineData("zh-Hant-TW", LanguageModes.Zh)]
    [InlineData("zh-Hans-CN", LanguageModes.Zh)]
    [InlineData("zh_CN", LanguageModes.Zh)]
    [InlineData("en", LanguageModes.En)]
    [InlineData("en-US", LanguageModes.En)]
    [InlineData("en-GB", LanguageModes.En)]
    public void Resolve_SystemModeRecognizesLanguageVariants(string systemLanguage, string expected)
    {
        Assert.Equal(expected, LanguageModes.Resolve(LanguageModes.System, [systemLanguage]));
    }

    [Fact]
    public void Resolve_SystemModePicksFirstSupportedLanguageInPriorityOrder()
    {
        Assert.Equal(LanguageModes.En, LanguageModes.Resolve(LanguageModes.System, ["fr-FR", "en-GB", "zh-CN"]));
        Assert.Equal(LanguageModes.Zh, LanguageModes.Resolve(LanguageModes.System, ["zh-Hant-TW", "en-US"]));
        // 未设置过语言时等同跟随系统
        Assert.Equal(LanguageModes.En, LanguageModes.Resolve(null, ["ja-JP", "en-US"]));
    }

    [Theory]
    [InlineData("ja-JP")]
    [InlineData("fr-FR")]
    [InlineData("de")]
    public void Resolve_SystemModeFallsBackToChineseWhenNothingIsSupported(string systemLanguage)
    {
        Assert.Equal(LanguageModes.Zh, LanguageModes.Resolve(LanguageModes.System, [systemLanguage, ""]));
    }

    [Fact]
    public void Resolve_SystemModeWithoutSystemLanguagesFallsBackToChinese()
    {
        Assert.Equal(LanguageModes.Zh, LanguageModes.Resolve(LanguageModes.System, []));
    }
}
