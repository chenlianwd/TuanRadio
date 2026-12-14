using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests;

// 两端共用的音色清单：语言过滤、回退顺序与试听台词。安卓端的设置页直接用它
public sealed class EdgeVoiceCatalogTests
{
    [Theory]
    [InlineData("zh", 13, "zh-HK-WanLungNeural")]
    [InlineData(null, 13, "zh-HK-WanLungNeural")]
    [InlineData("en", 15, "en-US-GuyNeural")]
    public void ForLanguage_OffersEnglishVoicesOnlyUnderEnglish(string? language, int expectedCount, string lastVoiceId)
    {
        var voices = EdgeVoiceCatalog.ForLanguage(language);

        Assert.Equal(expectedCount, voices.Count);
        Assert.Equal(EdgeVoiceCatalog.FirstVoiceId, voices[0].Id);
        // 英文界面多出英语两档，排在最后；中文界面里最后一档是粤语男声
        Assert.Equal(lastVoiceId, voices[^1].Id);
        Assert.Equal(language == "en", voices.Any(voice => voice.Id.StartsWith("en-", StringComparison.Ordinal)));
        Assert.Equal("zh-HK-WanLungNeural", voices[12].Id);
        Assert.All(voices, voice => Assert.False(string.IsNullOrWhiteSpace(voice.DisplayName)));
    }

    // 没有语种前缀的 Id 都当中文（内置旧音色就是这样的），空的也一样放行
    [Theory]
    [InlineData("female-shaonv", "zh", true)]
    [InlineData("en-US-AriaNeural", "en", true)]
    [InlineData("en-US-AriaNeural", "zh", false)]
    [InlineData("en-US-AriaNeural", null, false)]
    [InlineData("ja-JP-NanamiNeural", "en", false)]
    public void IsSupportedForLanguage_ChineseAlwaysEnglishOnlyUnderEnglish(string? voiceId, string? language, bool expected)
    {
        Assert.Equal(expected, EdgeVoiceCatalog.IsSupportedForLanguage(voiceId, language));
    }

    // 回退链：已保存音色 → 主播默认音色 → 清单第一档
    [Theory]
    [InlineData("female-yujie", "male-qn-jingying", "zh", "female-yujie")]
    [InlineData("en-US-GuyNeural", "female-yujie", "en", "en-US-GuyNeural")]
    // 中文界面下英语音色不再可用：退回主播默认音色
    [InlineData("en-US-GuyNeural", "female-yujie", "zh", "female-yujie")]
    // 主播默认音色也不可用：退到清单第一档
    [InlineData("en-US-GuyNeural", "en-US-GuyNeural", "zh", EdgeVoiceCatalog.FirstVoiceId)]
    // 没有已保存的音色（空串、空白都不算）：从主播默认音色起
    [InlineData(null, "male-qn-badao", "en", "male-qn-badao")]
    [InlineData("", "male-qn-badao", "en", "male-qn-badao")]
    [InlineData("  ", "male-qn-badao", "zh", "male-qn-badao")]
    [InlineData(null, null, "zh", EdgeVoiceCatalog.FirstVoiceId)]
    [InlineData(null, "", "en", EdgeVoiceCatalog.FirstVoiceId)]
    [InlineData("", "ja-JP-NanamiNeural", "en", EdgeVoiceCatalog.FirstVoiceId)]
    public void ResolveEffectiveVoice_FallsBackInOrder(string? saved, string? defaultVoice, string language, string expected)
    {
        Assert.Equal(expected, EdgeVoiceCatalog.ResolveEffectiveVoice(saved, defaultVoice, language));
    }

    [Fact]
    public void PreviewText_IsPerVoiceAndFallsBackForUnknown()
    {
        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            var zhTexts = EdgeVoiceCatalog.ForLanguage("en").Select(voice => EdgeVoiceCatalog.GetPreviewText(voice.Id)).ToList();
            // 每档一句，互不相同
            Assert.Equal(zhTexts.Count, zhTexts.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            var unknown = EdgeVoiceCatalog.GetPreviewText("no-such-voice");

            AppLanguage.Apply("en");
            var enTexts = EdgeVoiceCatalog.ForLanguage("en").Select(voice => EdgeVoiceCatalog.GetPreviewText(voice.Id)).ToList();

            Assert.Equal(zhTexts.Count, enTexts.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.NotEqual(unknown, EdgeVoiceCatalog.GetPreviewText("no-such-voice"));
            Assert.NotEqual(EdgeVoiceCatalog.GetPreviewText("female-shaonv"), EdgeVoiceCatalog.GetPreviewText("no-such-voice"));
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public void DisplayName_FollowsCurrentLanguage()
    {
        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            var zh = EdgeVoiceCatalog.ForLanguage("en").Single(voice => voice.Id == "female-shaonv").DisplayName;

            AppLanguage.Apply("en");
            var en = EdgeVoiceCatalog.ForLanguage("en").Single(voice => voice.Id == "female-shaonv").DisplayName;

            Assert.Equal("少女音", zh);
            Assert.Equal("Girl voice", en);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }
}
