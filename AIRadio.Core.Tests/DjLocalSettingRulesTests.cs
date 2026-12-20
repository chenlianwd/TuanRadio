using System.Text.Json;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class DjLocalSettingRulesTests
{
    // 认得出的口令：一句话 → 各项的「键=值」
    [Theory]
    [InlineData("音量调到30", "volume=30")]
    [InlineData("音量大一点", "volume=65")]
    [InlineData("音量小一点", "volume=35")]
    [InlineData("静音", "volume=0")]
    [InlineData("音量调到最大", "volume=100")]
    [InlineData("音量调到最大，单曲循环", "volume=100|repeat_mode=\"single\"")]
    // 常见说法：音量调大 / 调小一点，带着客气话的静音
    [InlineData("音量调小一点", "volume=35")]
    [InlineData("音量调大一点", "volume=65")]
    [InlineData("帮我静音", "volume=0")]
    [InlineData("请静音", "volume=0")]
    [InlineData("定时30分钟", "sleep_timer=30")]
    [InlineData("定时 30 分钟", "sleep_timer=30")]
    [InlineData("定时30", "sleep_timer=30")]
    [InlineData("定时半小时", "sleep_timer=30")]
    [InlineData("设置定时器为45分钟", "sleep_timer=45")]
    [InlineData("定时一个半小时", "sleep_timer=90")]
    [InlineData("定时十五分钟", "sleep_timer=15")]
    [InlineData("定时一百二十分钟", "sleep_timer=120")]
    [InlineData("定时两个小时", "sleep_timer=120")]
    [InlineData("定时两个半小时", "sleep_timer=150")]
    [InlineData("定时3小时", "sleep_timer=180")]
    [InlineData("定时200分钟", "sleep_timer=180")]
    [InlineData("90分钟后关掉", "sleep_timer=90")]
    [InlineData("两个小时后停止播放", "sleep_timer=120")]
    [InlineData("播完这首歌就停止", "sleep_timer=\"end_of_track\"")]
    [InlineData("这一首播完后别放了", "sleep_timer=\"end_of_track\"")]
    [InlineData("取消定时", "sleep_timer=false")]
    [InlineData("关闭睡眠定时器", "sleep_timer=false")]
    [InlineData("别定时了", "sleep_timer=false")]
    [InlineData("定时取消", "sleep_timer=false")]
    [InlineData("单曲循环", "repeat_mode=\"single\"")]
    [InlineData("帮我设成单曲循环吧", "repeat_mode=\"single\"")]
    [InlineData("循环这首歌", "repeat_mode=\"single\"")]
    [InlineData("列表循环", "repeat_mode=\"list\"")]
    [InlineData("开循环", "repeat_mode=\"list\"")]
    [InlineData("顺序播放", "repeat_mode=\"none\"")]
    [InlineData("别循环了", "repeat_mode=\"none\"")]
    [InlineData("不要单曲循环了", "repeat_mode=\"none\"")]
    [InlineData("切到电台模式", "repeat_mode=\"radio\"")]
    [InlineData("电台模式", "repeat_mode=\"radio\"")]
    [InlineData("开电台模式", "repeat_mode=\"radio\"")]
    [InlineData("AI电台连播", "repeat_mode=\"radio\"")]
    [InlineData("随机播放", "is_shuffled=true")]
    [InlineData("开启随机", "is_shuffled=true")]
    [InlineData("打乱播放", "is_shuffled=true")]
    [InlineData("关闭随机", "is_shuffled=false")]
    [InlineData("不要随机播放了", "is_shuffled=false")]
    [InlineData("深色模式", "theme_mode=\"dark\"")]
    [InlineData("切换到夜间模式", "theme_mode=\"dark\"")]
    [InlineData("浅色模式", "theme_mode=\"light\"")]
    [InlineData("白天模式", "theme_mode=\"light\"")]
    [InlineData("跟随系统", "theme_mode=\"system\"")]
    [InlineData("自动深浅色", "theme_mode=\"system\"")]
    [InlineData("音量调到30，定时30分钟", "volume=30|sleep_timer=30")]
    [InlineData("单曲循环，声音小一点", "volume=35|repeat_mode=\"single\"")]
    [InlineData("深色模式，谢谢", "theme_mode=\"dark\"")]
    [InlineData("定时30分钟，谢谢", "sleep_timer=30")]
    // 把要改的那样东西点名出来：「把循环模式改成单曲循环」「把主题切换成深色」
    [InlineData("把循环模式改成单曲循环", "repeat_mode=\"single\"")]
    [InlineData("帮我把循环改成单曲循环", "repeat_mode=\"single\"")]
    [InlineData("把循环设置为列表循环", "repeat_mode=\"list\"")]
    [InlineData("循环模式改为顺序播放", "repeat_mode=\"none\"")]
    [InlineData("把循环切换成电台模式", "repeat_mode=\"radio\"")]
    [InlineData("循环模式列表循环", "repeat_mode=\"list\"")]
    [InlineData("把主题改成深色模式", "theme_mode=\"dark\"")]
    [InlineData("把外观切换成浅色", "theme_mode=\"light\"")]
    [InlineData("把主题设为跟随系统", "theme_mode=\"system\"")]
    [InlineData("把定时设成半小时", "sleep_timer=30")]
    [InlineData("把睡眠定时设为30分钟", "sleep_timer=30")]
    [InlineData("把随机播放打开", "is_shuffled=true")]
    [InlineData("把随机关掉", "is_shuffled=false")]
    [InlineData("帮我换一位主播", "character_id=\"下一位主播\"")]
    [InlineData("把主播换成 Aster", "character_id=\"Aster\"")]
    [InlineData("把界面语言改成英文", "language=\"en\"")]
    [InlineData("切换到中文", "language=\"zh\"")]
    [InlineData("界面语言跟随系统", "language=\"system\"")]
    [InlineData("关闭聊天学习", "chat_learning_enabled=false")]
    [InlineData("开启学习我的口味", "listener_profile_enabled=true")]
    [InlineData("把换源策略改成音质优先", "music_source_policy=\"quality\"")]
    [InlineData("切换到稳定优先", "music_source_policy=\"stability\"")]
    [InlineData("把酷狗音乐关掉", "music_provider_enabled={\"provider\":\"kugou\",\"enabled\":false}")]
    [InlineData("开启网易云音源", "music_provider_enabled={\"provider\":\"netease\",\"enabled\":true}")]
    public void Parse_RecognizesPlainCommands(string text, string expected)
        => Assert.Equal(expected, Describe(DjLocalSettingRules.Parse(text, 50)));

    [Fact]
    public void SongRequest_CorrectsVolumePromiseButKeepsQuestionsAndPlaybackText()
    {
        const string text = "我想听周杰伦的歌，声音大一点";
        const string line = "好的，马上为您播放周杰伦的歌曲，并且将音量调大。请享受音乐吧！";
        var reply = DjChatReplyParser.Parse(line);
        Assert.Equal("好的，马上为您播放周杰伦的歌曲，音量保持不变。请享受音乐吧！",
            reply.RespectSongRequest(text).DisplayText);
        Assert.Equal(line, reply.RespectSongRequest("音量大一点").DisplayText);
        var question = DjChatReplyParser.Parse("音量调大一点？这就放晴天。");
        Assert.Equal(question.DisplayText, question.RespectSongRequest(text).DisplayText);
    }

    [Fact]
    public void Parse_RelativeVolumeStartsFromTheCurrentVolume()
    {
        Assert.Equal("volume=0", Describe(DjLocalSettingRules.Parse("音量小一点", 10)));
        Assert.Equal("volume=100", Describe(DjLocalSettingRules.Parse("音量调大", 95)));
    }

    [Fact]
    public void Parse_SameSettingSaidTwiceKeepsTheFirstAndStopsAtThree()
    {
        var requests = DjLocalSettingRules.Parse("单曲循环，列表循环，随机播放，深色模式，定时10分钟", 50);

        Assert.Equal("repeat_mode=\"single\"|is_shuffled=true|theme_mode=\"dark\"", Describe(requests));
        Assert.Equal(DjLocalSettingRules.MaxRequests, requests.Count);
    }

    // 不同的音源各算一项；同一个音源说了两遍取头一个
    [Fact]
    public void Parse_DifferentSourcesAreSeparateRequests_WhileTheSameSourceIsSaidOnce()
    {
        Assert.Equal(
            "music_provider_enabled={\"provider\":\"kugou\",\"enabled\":false}"
            + "|music_provider_enabled={\"provider\":\"netease\",\"enabled\":true}",
            Describe(DjLocalSettingRules.Parse("关闭酷狗音乐，开启网易云音乐", 50)));
        Assert.Equal(
            "music_provider_enabled={\"provider\":\"kugou\",\"enabled\":false}",
            Describe(DjLocalSettingRules.Parse("关闭酷狗音乐，把酷狗打开", 50)));
    }

    [Theory]
    [InlineData("定时是多久？")]
    [InlineData("能不能帮我换一位主播")]
    [InlineData("别换主播")]
    [InlineData("如果换主播的话")]
    [InlineData("打开酷狗音乐看看")]
    [InlineData("我喜欢音质优先")]
    [InlineData("换一位主播，放一首晴天")]
    [InlineData("请问，深色模式")]
    [InlineData("如果明天下雨，单曲循环")]
    [InlineData("单曲循环，下一首")]
    [InlineData("音量调到30，放一首晴天")]
    [InlineData("声音能大一点吗")]
    [InlineData("我觉得声音大一点更好")]
    [InlineData("音量最大会伤耳朵吗")]
    [InlineData("定时30分钟？")]             // 问句：带着问号的哪怕说得明确也不改
    [InlineData("定时30分钟?")]
    [InlineData("音量调到30？")]
    [InlineData("定时0分钟")]
    [InlineData("能不能单曲循环")]
    [InlineData("单曲循环可以吗")]
    [InlineData("要不要随机播放")]
    [InlineData("什么是单曲循环")]
    [InlineData("我喜欢单曲循环")]
    [InlineData("一直单曲循环挺好的")]
    [InlineData("随机")]
    [InlineData("电台")]
    [InlineData("放一首《单曲循环》")]
    [InlineData("这首歌是随机播放的吗")]
    [InlineData("我半小时后停止工作")]
    [InlineData("定时半分钟")]
    [InlineData("定时多少分钟")]
    [InlineData("音量调大了吗")]
    [InlineData("现在音量50%刚刚好")]
    [InlineData("不要调音量")]
    [InlineData("今天天气怎么样")]
    [InlineData("推荐几首有点吵的歌")]          // 「有点吵」说的是歌
    [InlineData("来几首轻音乐，音量调到30")]    // 在要一组歌：音量那半句不认，宁可漏改
    [InlineData("我想听周杰伦的歌，声音大一点")]  // 在点歌：要的是歌，声音那半句不认
    [InlineData("放一首晴天，单曲循环")]
    [InlineData("放一首稻香，定时30分钟")]
    [InlineData("打开电台")]                    // 多半是想听电台，不是在改循环模式
    [InlineData("打开AI电台")]
    [InlineData("回到电台")]
    [InlineData("开启AI电台")]
    [InlineData("开电台")]
    [InlineData("切到电台")]
    [InlineData("音量调小一点的话我会听不清")]  // 只是在假设
    [InlineData("如果太吵了就把音量调小")]
    [InlineData("自动")]
    [InlineData("顺序")]
    [InlineData("系统默认")]
    [InlineData("定个30分钟")]
    [InlineData("30分钟后")]
    [InlineData("切换到下一首")]
    [InlineData("顺序播放下一首")]
    [InlineData("来一首循环")]
    [InlineData("随机来一首")]
    [InlineData("取消静音")]
    // 点名出来的说法只在整句正好是口令时才算
    [InlineData("循环模式")]
    [InlineData("播放模式")]
    [InlineData("把循环")]
    [InlineData("主题")]
    [InlineData("主题自动")]                      // 「自动」仍要带着动词才认
    [InlineData("能不能把循环模式改成单曲循环")]
    [InlineData("把循环模式改成单曲循环？")]
    [InlineData("我喜欢把循环模式改成单曲循环")]
    [InlineData("把周杰伦的歌改成摇滚")]
    [InlineData("定时器")]
    [InlineData("把定时")]
    [InlineData("")]
    [InlineData(null)]
    public void Parse_LeavesQuestionsChitchatAndAmbiguousPhrasesAlone(string? text)
        => Assert.Empty(DjLocalSettingRules.Parse(text, 50));

    [Fact]
    public void Parse_ALongRamblingSentenceIsNotACommand()
        => Assert.Empty(DjLocalSettingRules.Parse(new string('啊', 62) + "，单曲循环", 50));

    [Fact]
    public void DescribeOutcome_SaysWhatHappened()
    {
        var item = new ChatSettingActionItem(
            "volume", DjSettingRiskTier.Low, () => "音量", value => value?.ToString() ?? string.Empty, 50, 30, null, wasApplied: true);
        var applied = new ChatSettingActionGroup([item], ChatSettingGroupState.Applied);
        var pending = new ChatSettingActionGroup([item], ChatSettingGroupState.PendingConfirm);

        Assert.Equal("好，已经调好了。", DjLocalSettingRules.DescribeOutcome(new DjSettingExecutionOutcome(applied, null, [])));
        Assert.Equal("这一项要先确认一下。", DjLocalSettingRules.DescribeOutcome(new DjSettingExecutionOutcome(null, pending, [])));
        Assert.Equal("这项设置没改成。", DjLocalSettingRules.DescribeOutcome(new DjSettingExecutionOutcome(null, null, ["系统不允许调节音量。"])));
        Assert.Equal("现在本来就是这样的。", DjLocalSettingRules.DescribeOutcome(DjSettingExecutionOutcome.Empty));
    }

    private static string Describe(IReadOnlyList<DjSettingChangeRequest> requests)
        => string.Join("|", requests.Select(request =>
            request.Key + "=" + (request.RawValue.ValueKind == JsonValueKind.String
                ? "\"" + request.RawValue.GetString() + "\""
                : request.RawValue.GetRawText())));
}
