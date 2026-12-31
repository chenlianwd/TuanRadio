using System.Collections.Generic;
using System.Linq;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class CandidateRankerTests
{
    private static OnlineTrack MakeTrack(string title, string artist, long durationMs = 240000, string source = "netease")
        => new()
        {
            Id = $"{source}:123",
            Title = title,
            Artist = artist,
            DurationMs = durationMs,
            Source = source
        };

    [Fact]
    public void ScoreFallbackCandidate_PenalizesInstrumental_WhenTargetIsNotInstrumental()
    {
        var target = MakeTrack("青花瓷", "周杰伦", 239000);
        var originalCand = MakeTrack("青花瓷", "周杰伦", 238000);
        var instCand = MakeTrack("青花瓷 (伴奏)", "周杰伦", 239000);

        var originalScore = CandidateRanker.ScoreFallbackCandidate(originalCand, target);
        var instScore = CandidateRanker.ScoreFallbackCandidate(instCand, target);

        Assert.True(originalScore > 0.85, $"Original score should be high, was {originalScore}");
        Assert.True(originalScore - instScore >= 0.5, $"Penalty should heavily dock instrumental ({originalScore} vs {instScore})");
    }

    [Fact]
    public void ScoreFallbackCandidate_DoesNotPenalizeInstrumental_WhenTargetIsInstrumental()
    {
        var target = MakeTrack("青花瓷 (伴奏)", "周杰伦", 239000);
        var instCand = MakeTrack("青花瓷 伴奏", "周杰伦", 239000);

        var score = CandidateRanker.ScoreFallbackCandidate(instCand, target);
        Assert.True(score > 0.80, $"Requested instrumental should receive high score, was {score}");
    }

    [Fact]
    public void ScoreFallbackCandidate_PenalizesCoverAndRemix_WhenTargetIsOriginal()
    {
        var target = MakeTrack("晴天", "周杰伦", 269000);
        var originalCand = MakeTrack("晴天", "周杰伦", 268000);
        var coverCand = MakeTrack("晴天 (Cover)", "网络歌手", 269000);
        var remixCand = MakeTrack("晴天 (DJ慢摇版)", "周杰伦", 269000);

        var origScore = CandidateRanker.ScoreFallbackCandidate(originalCand, target);
        var coverScore = CandidateRanker.ScoreFallbackCandidate(coverCand, target);
        var remixScore = CandidateRanker.ScoreFallbackCandidate(remixCand, target);

        Assert.True(origScore > coverScore + 0.4);
        Assert.True(origScore > remixScore + 0.4);
    }

    [Fact]
    public void ScoreFallbackCandidate_PenalizesDurationDeviation()
    {
        var target = MakeTrack("夜曲", "周杰伦", 226000);
        var closeCand = MakeTrack("夜曲", "周杰伦", 225000); // 1s 偏差
        var previewClip = MakeTrack("夜曲", "周杰伦", 30000); // 30s 试听片段，相差近200秒

        var closeScore = CandidateRanker.ScoreFallbackCandidate(closeCand, target);
        var previewScore = CandidateRanker.ScoreFallbackCandidate(previewClip, target);

        Assert.True(closeScore > previewScore + 0.15);
    }

    [Fact]
    public void ScoreFallbackCandidate_HandlesMultiArtistAndFeat()
    {
        var target = MakeTrack("千里之外", "周杰伦 / 费玉清", 255000);
        var featCand = MakeTrack("千里之外", "周杰伦 feat. 费玉清", 255000);
        var commaCand = MakeTrack("千里之外", "周杰伦, 费玉清", 255000);

        var featScore = CandidateRanker.ScoreFallbackCandidate(featCand, target);
        var commaScore = CandidateRanker.ScoreFallbackCandidate(commaCand, target);

        Assert.True(featScore > 0.90, $"feat score was {featScore}");
        Assert.True(commaScore > 0.90, $"comma score was {commaScore}");
    }

    [Theory]
    [InlineData("晴天 (伴奏)", "周杰伦", true)]
    [InlineData("晴天 [Instrumental]", "周杰伦", true)]
    [InlineData("晴天 (Karaoke)", "周杰伦", true)]
    [InlineData("晴天 (纯音乐)", "周杰伦", true)]
    [InlineData("晴天 (Cover)", "张三", true)]
    [InlineData("晴天 (翻唱)", "李四", true)]
    [InlineData("晴天 (DJ版)", "周杰伦", true)]
    [InlineData("晴天 (加速版)", "周杰伦", true)]
    [InlineData("晴天", "周杰伦", false)]
    [InlineData("夜曲", "周杰伦", false)]
    public void IsUnwantedVersion_IdentifiesUnwantedTagsCorrectly(string title, string artist, bool expectedUnwanted)
    {
        var track = MakeTrack(title, artist);
        var result = CandidateRanker.IsUnwantedVersion(track, "晴天");
        Assert.Equal(expectedUnwanted, result);
    }

    [Fact]
    public void RankSearchResults_PutsOriginalBeforeInstrumentalAndCover()
    {
        var original = MakeTrack("晴天", "周杰伦", 269000);
        var instrumental = MakeTrack("晴天 (伴奏)", "周杰伦", 269000);
        var cover = MakeTrack("晴天 (Cover)", "翻唱歌手", 269000);

        var list = new List<OnlineTrack> { instrumental, cover, original };
        var ranked = CandidateRanker.RankSearchResults(list, "周杰伦 晴天");

        Assert.Equal(original.Title, ranked[0].Title);
        Assert.Equal(original.Artist, ranked[0].Artist);
    }

    [Fact]
    public void DeduplicateTracks_RemovesLooseDuplicates()
    {
        var list = new List<OnlineTrack>
        {
            MakeTrack("七里香", "周杰伦", 299000, "netease"),
            MakeTrack("七里香 (Live)", "周杰伦", 305000, "kugou"),
            MakeTrack("夜曲", "周杰伦", 226000, "netease"),
        };

        var deduped = CandidateRanker.DeduplicateTracks(list);
        // 七里香与七里香(Live)标题宽松等同且歌手等同，去重只保留第1个
        Assert.Equal(2, deduped.Count);
        Assert.Equal("七里香", deduped[0].Title);
        Assert.Equal("夜曲", deduped[1].Title);
    }

    [Fact]
    public void IsUnwantedVersion_DoesNotFalsePositiveOnDjArtistOrLegitTitles()
    {
        // 艺术家名字包含 DJ（如 DJ Okawari、DJ Snake）不能被误判为非预期混音版
        var djTrack = MakeTrack("Flower Dance", "DJ Okawari");
        Assert.False(CandidateRanker.IsUnwantedVersion(djTrack, "Flower Dance"));

        var snakeTrack = MakeTrack("Turn Down for What", "DJ Snake, Lil Jon");
        Assert.False(CandidateRanker.IsUnwantedVersion(snakeTrack, "Turn Down for What"));

        // 包含常规英文词汇 Live 或 Cover 的正统歌曲不能被误判
        var liveTrack = MakeTrack("Live Forever", "Oasis");
        Assert.False(CandidateRanker.IsUnwantedVersion(liveTrack, "Oasis"));

        var coverTrack = MakeTrack("Cover Me", "Bruce Springsteen");
        Assert.False(CandidateRanker.IsUnwantedVersion(coverTrack, "Bruce Springsteen"));
    }

    [Fact]
    public void ScoreSearchResult_DoesNotPenalizeLegitLiveOrCoverTitles()
    {
        var liveTrack = MakeTrack("Live Forever", "Oasis");
        var normalTrack = MakeTrack("Wonderwall", "Oasis");

        var liveScore = CandidateRanker.ScoreSearchResult(liveTrack, "Oasis Live Forever");
        var normalScore = CandidateRanker.ScoreSearchResult(normalTrack, "Oasis Wonderwall");

        // 两个正统搜索评分均应保持在较高水平，不能受到 0.30/0.60 负向惩罚
        Assert.True(liveScore > 0.80, $"Live Forever score should be high, was {liveScore}");
        Assert.True(normalScore > 0.80, $"Wonderwall score should be high, was {normalScore}");
    }

    [Fact]
    public void ScoreSearchResult_ContainmentTitle_RewardsExplainedRatio()
    {
        // "歌手+歌名"查询下所有正常候选标题都是查询的子串，恒定地板会把标题维度压成常数
        //（"Love" 与 "Love Story" 完全并列，只靠源优先级定胜负）。包含分必须随解释比例单调。
        var fullTitle = MakeTrack("Love Story", "Taylor Swift");
        var fragment = MakeTrack("Love", "Taylor Swift");

        Assert.True(
            CandidateRanker.ScoreSearchResult(fullTitle, "Taylor Swift Love Story") >
            CandidateRanker.ScoreSearchResult(fragment, "Taylor Swift Love Story") + 0.05,
            "完整歌名候选应排在同歌手的短标题碎片之前");
    }

    [Fact]
    public void ScoreSearchResult_ContainmentStillBeatsNonContained()
    {
        // 包含关系的下限（0.55）仍须明显高于走 Dice 相似度的非包含候选
        var exact = MakeTrack("晴天", "周杰伦");
        var padded = MakeTrack("晴天与她的小故事", "周杰伦");

        Assert.True(
            CandidateRanker.ScoreSearchResult(exact, "周杰伦 晴天") >
            CandidateRanker.ScoreSearchResult(padded, "周杰伦 晴天") + 0.05,
            "包含匹配的标题应稳定排在部分字重合的非包含标题之前");
    }

    [Fact]
    public void FullWidthTitles_MatchHalfWidth_AfterFolding()
    {
        // 全角字母/数字标题（日系与部分接口常见）折叠后应可与半角跨源匹配
        Assert.True(MusicIdentity.IsSameSongLoose("Ｌｏｖｅ Ｓｔｏｒｙ", "Taylor Swift", "Love Story", "Taylor Swift"));
        Assert.True(MusicIdentity.IsSameMusicIdentity("Ｌｏｖｅ Ｓｔｏｒｙ", "Taylor Swift", "Love Story", "Taylor Swift"));

        var half = MakeTrack("Love Story", "Taylor Swift", source: "netease");
        var full = MakeTrack("Ｌｏｖｅ Ｓｔｏｒｙ", "Taylor Swift", source: "kugou");
        Assert.Single(CandidateRanker.DeduplicateTracks(new List<OnlineTrack> { half, full }));
    }

    [Theory]
    [InlineData("晴天 (音乐节现场)", true)]
    [InlineData("歌名（Live 2026）", true)]
    [InlineData("City (Liverpool)", false)]
    [InlineData("晴天 音乐节版", true)]
    [InlineData("音乐节", false)]
    [InlineData("我们的音乐节", false)]
    public void HasLiveTag_RequiresFestivalVersionMarker(string title, bool expected)
        => Assert.Equal(expected, CandidateRanker.HasLiveTag($"{title} 周杰伦"));

    // AIGC 艺人（实机观测"优聚AIGC漫音"等账号批量产同名曲冒充原唱）在搜索与
    // 回退两路径都降权；查询/目标自身含 AIGC（用户主动点播）不罚
    [Fact]
    public void ScoreSearchResult_AigcArtist_RankedBelowCleanCounterpart()
    {
        var clean = MakeTrack("港风青春回忆", "陈奕迅");
        var aigc = MakeTrack("港风青春回忆", "优聚AIGC漫音");

        var cleanScore = CandidateRanker.ScoreSearchResult(clean, "陈奕迅 港风青春回忆");
        var aigcScore = CandidateRanker.ScoreSearchResult(aigc, "陈奕迅 港风青春回忆");

        Assert.True(cleanScore > aigcScore + 0.5,
            $"AIGC 候选应被显著降权（{cleanScore} vs {aigcScore}）");
    }

    [Fact]
    public void ScoreFallbackCandidate_AigcCandidate_Penalized()
    {
        var target = MakeTrack("港风青春回忆", "陈奕迅");
        var cleanCand = MakeTrack("港风青春回忆", "陈奕迅", 240000, "kugou");
        var aigcCand = MakeTrack("港风青春回忆", "优聚AIGC漫音", 240000, "kugou");

        var cleanScore = CandidateRanker.ScoreFallbackCandidate(cleanCand, target);
        var aigcScore = CandidateRanker.ScoreFallbackCandidate(aigcCand, target);

        Assert.True(cleanScore - aigcScore >= 0.5,
            $"AIGC 候选应被显著降权（{cleanScore} vs {aigcScore}）");
    }

    [Fact]
    public void ScoreSearchResult_AigcInQuery_IsNotPenalized()
    {
        // 用户主动点名 AIGC 艺人时豁免惩罚：同候选在含艺人名的查询下分数应显著高于
        // 常规查询（后者吃 -0.60；若豁免失效，分差只剩 artistSim 差异 < 0.35）
        var aigcCand = MakeTrack("白玫瑰", "优聚AIGC漫音");

        var withAigcQuery = CandidateRanker.ScoreSearchResult(aigcCand, "优聚AIGC漫音 白玫瑰");
        var plainQuery = CandidateRanker.ScoreSearchResult(aigcCand, "白玫瑰");

        Assert.True(withAigcQuery > plainQuery + 0.4,
            $"查询主动含 AIGC 艺人时不应惩罚（{withAigcQuery} vs {plainQuery}）");
    }

    [Fact]
    public void FocusInstrumentalScoring_ExemptsPureInstrumental_WhileStillBlockingInstBacking()
    {
        var pureZh = MakeTrack("夜的钢琴曲 (纯音乐)", "石进");
        var instBacking = MakeTrack("晴天 (Inst.)", "周杰伦");

        // 默认排序对无词搜索词的纯音乐施加 -0.70 惩罚；专注排序放行纯音乐，但仍对 (Inst.) 伴奏施罚
        var defaultPureScore = CandidateRanker.ScoreSearchResult(pureZh, "石进 夜的钢琴曲");
        var focusPureScore = CandidateRanker.ScoreSearchResult(pureZh, "石进 夜的钢琴曲", allowPureInstrumental: true);
        Assert.True(focusPureScore > defaultPureScore + 0.5,
            $"allowPureInstrumental=true 时不应扣除纯音乐 -0.70 分（{focusPureScore} vs {defaultPureScore}）");

        Assert.True(CandidateRanker.IsUnwantedVersion(instBacking, "晴天", allowPureInstrumental: true));
        var focusInstScore = CandidateRanker.ScoreSearchResult(instBacking, "周杰伦 晴天", allowPureInstrumental: true);
        Assert.True(focusInstScore < 0.3, $"(Inst.) 伴奏在专注模式下仍应吃满 -0.70 扣分，实得 {focusInstScore}");
    }
}
