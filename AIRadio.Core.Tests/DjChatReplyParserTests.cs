using System.Text.Json;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class DjChatReplyParserTests
{
    private const string PlayQingtian = """<cmd>{"action":"play","query":"晴天"}</cmd>""";
    private const string PlayDaoxiang = """<cmd>{"action":"play","query":"稻香"}</cmd>""";

    // ---------- 气泡文本 ----------

    [Fact]
    public void Parse_RepeatedOpeningTagAtEnd_HidesTheBlockWithoutExecutingIt()
    {
        const string raw = """好的，马上为您调整音量。现在开始播放周杰伦的歌曲。<cmd>{"action":"set_pref","changes":[{"key":"volume","value":100}]}<cmd>""";
        var parsed = DjChatReplyParser.Parse(raw);
        Assert.False(parsed.SettingBlockSeen);
        Assert.Empty(parsed.SettingChanges);
        Assert.Equal("好的，马上为您调整音量。现在开始播放周杰伦的歌曲。", parsed.DisplayText);
        Assert.Equal("好的，音量保持不变。现在开始播放周杰伦的歌曲。",
            parsed.RespectSongRequest("我想听周杰伦的歌，声音大一点").DisplayText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_EmptyReply_HasNothingToShow(string? reply)
    {
        var parsed = DjChatReplyParser.Parse(reply);

        Assert.Equal(string.Empty, parsed.DisplayText);
        Assert.Null(parsed.Command);
        Assert.False(parsed.HasSettingChanges);
        Assert.Equal("neutral", parsed.Emotion);
    }

    [Fact]
    public void Parse_PlainReply_KeepsTextAndRemovesEmotionTag()
    {
        var parsed = DjChatReplyParser.Parse("今晚想听点什么？[happy]");

        Assert.Equal("今晚想听点什么？", parsed.DisplayText);
        Assert.Null(parsed.Command);
        Assert.False(parsed.HasSettingChanges);
    }

    [Fact]
    public void Parse_RemovesControlBlockAndEmotionTagFromDisplayText()
    {
        var parsed = DjChatReplyParser.Parse("""这就安排！<cmd>{"action":"play","query":"周杰伦 晴天"}</cmd>稍等～[happy]""");

        Assert.Equal("这就安排！稍等～", parsed.DisplayText);
        Assert.Equal(DjPlaybackAction.Play, parsed.Command!.Action);
    }

    [Fact]
    public void Parse_RemovesEveryControlBlock()
    {
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"set_pref","changes":[{"key":"volume","value":50}]}</cmd>音量调好了，再来一首<cmd>{"action":"next"}</cmd>""");

        Assert.Equal("音量调好了，再来一首", parsed.DisplayText);
        Assert.True(parsed.HasSettingChanges);
        Assert.Equal(DjPlaybackAction.Next, parsed.Command!.Action);
    }

    [Fact]
    public void Parse_ControlBlockWithInvalidJson_IsStillRemoved()
    {
        var parsed = DjChatReplyParser.Parse("好的<cmd>{不是 JSON}</cmd>");

        Assert.Equal("好的", parsed.DisplayText);
        Assert.Null(parsed.Command);
        Assert.False(parsed.HasSettingChanges);
    }

    [Fact]
    public void Parse_EmotionTagMatchIgnoresCase()
    {
        var parsed = DjChatReplyParser.Parse("[HAPPY]好呀");

        Assert.Equal("好呀", parsed.DisplayText);
    }

    // 情绪标签不进气泡，但要留给主播头像：取回复里第一个，统一成小写
    [Theory]
    [InlineData("[HAPPY]好呀", "happy")]
    [InlineData("好呀[sad]", "sad")]
    [InlineData("[calm]先别急[angry]", "calm")]
    [InlineData("副歌从 [Verse] 之后开始", "neutral")]
    [InlineData("今晚想听点什么？", "neutral")]
    public void Parse_Emotion_ReportsFirstTagInLowercase(string reply, string expected)
    {
        var parsed = DjChatReplyParser.Parse(reply);

        Assert.Equal(expected, parsed.Emotion);
    }

    [Fact]
    public void Parse_KeepsBracketsThatAreNotEmotionTags()
    {
        const string text = "副歌从 [Verse] 之后开始，你听。";

        var parsed = DjChatReplyParser.Parse(text);

        Assert.Equal(text, parsed.DisplayText);
    }

    // ---------- 点歌 ----------

    [Fact]
    public void Parse_Play_TrimsQueryAndIgnoresActionCase()
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"  PLAY ","query":"  晴天  "}</cmd>""");

        var command = parsed.Command;
        Assert.NotNull(command);
        Assert.Equal(DjPlaybackAction.Play, command.Action);
        Assert.Equal("晴天", command.Query);
        Assert.Empty(command.Queries);
        Assert.Equal(0, command.Count);
    }

    [Theory]
    [InlineData("""<cmd>{"action":"play"}</cmd>""")]
    [InlineData("""<cmd>{"action":"play","query":"   "}</cmd>""")]
    // 非字符串的 query 不能当成点歌关键词
    [InlineData("""<cmd>{"action":"play","query":123}</cmd>""")]
    [InlineData("""<cmd>{"action":"play","query":["晴天"]}</cmd>""")]
    public void Parse_PlayWithoutUsableQuery_IsIgnored(string reply)
    {
        var parsed = DjChatReplyParser.Parse(reply);

        Assert.Equal(string.Empty, parsed.DisplayText);
        Assert.Null(parsed.Command);
    }

    // ---------- 一组点播 ----------

    [Fact]
    public void Parse_PlaySet_ReadsFallbackQueryTracksAndCount()
    {
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"play_set","title":"周董专场","query":"周杰伦","queries":["晴天","稻香","七里香"],"count":5}</cmd>""");

        Assert.Equal(string.Empty, parsed.DisplayText);
        AssertPlaySet(parsed.Command, "周杰伦", 5, "晴天", "稻香", "七里香");
    }

    [Theory]
    [InlineData("\"artist\":\"周杰伦\",\"count\":3", DjSetFallbackKind.Artist)]
    [InlineData("\"theme\":\"周杰伦\",\"count\":3", DjSetFallbackKind.Theme)]
    [InlineData("\"query\":\"周杰伦\",\"count\":3", DjSetFallbackKind.Unspecified)]
    [InlineData("\"query\":\"周杰伦\",\"artist\":\"其他歌手\",\"count\":3", DjSetFallbackKind.Unspecified)]
    [InlineData("\"query\":\"周杰伦\",\"artist\":\"周杰伦\",\"count\":3", DjSetFallbackKind.Artist)]
    [InlineData("\"query\":\"周杰伦\",\"artist\":\"其他歌手\",\"theme\":\"周杰伦\",\"count\":3", DjSetFallbackKind.Theme)]
    [InlineData("\"query\":\" \",\"artist\":\"周杰伦\",\"theme\":\"抒情\",\"count\":3", DjSetFallbackKind.Artist)]
    public void Parse_PlaySet_PreservesFallbackKindAndFieldPrecedence(string fields, DjSetFallbackKind kind)
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"play_set",""" + fields + "}</cmd>");

        AssertPlaySet(parsed.Command, "周杰伦", 3);
        Assert.Equal(kind, parsed.Command!.FallbackKind);
    }

    [Fact]
    public void Parse_PlaySet_ReadsTrackObjectsAndSkipsDuplicates()
    {
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"play_set","queries":[{"query":"晴天"},{"artist":"周杰伦","title":"七里香"},{"title":"稻香"},{"query":"晴天"},42,{"artist":"周杰伦"}]}</cmd>""");

        AssertPlaySet(parsed.Command, null, 3, "晴天", "周杰伦 七里香", "稻香");
        var details = Assert.IsAssignableFrom<IReadOnlyDictionary<string, DjSetItemDetails>>(parsed.Command!.ItemDetails);
        Assert.Equal(2, details.Count);
        Assert.Equal(new DjSetItemDetails("周杰伦", "七里香"), details["周杰伦 七里香"]);
        Assert.Equal(new DjSetItemDetails(null, "稻香"), details["稻香"]);
    }

    [Fact]
    public void Parse_PlaySet_PreservesStructuredDetailsForAnEarlierDuplicateQuery()
    {
        var parsed = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":["shape of you",{"query":"Shape of You","artist":"Ed Sheeran","title":"Shape of You"}]}</cmd>
            """);

        AssertPlaySet(parsed.Command, null, 5, "shape of you");
        var details = Assert.Single(parsed.Command!.ItemDetails!);
        Assert.Equal("shape of you", details.Key);
        Assert.Equal(new DjSetItemDetails("Ed Sheeran", "Shape of You"), details.Value);
    }

    [Fact]
    public void Parse_PlaySet_UsesFirstListThatHasTracks()
    {
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"play_set","queries":[],"tracks":["晴天"],"songs":["稻香"]}</cmd>""");

        // 只有一首时不足两首，首数回落到默认的 5
        AssertPlaySet(parsed.Command, null, 5, "晴天");
    }

    [Fact]
    public void Parse_PlaySet_CapsTracksAtTen()
    {
        var tracks = string.Join(",", Enumerable.Range(1, 12).Select(i => $"\"歌{i}\""));
        var parsed = DjChatReplyParser.Parse("<cmd>{\"action\":\"play_set\",\"queries\":[" + tracks + "]}</cmd>");

        Assert.Equal(10, parsed.Command!.Queries.Count);
        Assert.Equal(10, parsed.Command.Count);
    }

    [Fact]
    public void Parse_PlaySet_WithoutTracksOrQuery_IsIgnored()
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"play_set","count":5}</cmd>""");

        Assert.Null(parsed.Command);
    }

    // ---------- 首数 ----------

    [Theory]
    [InlineData("\"query\":\"周杰伦\"", 5)]
    // 明确列出的曲目不足两首时回落到默认首数
    [InlineData("\"query\":\"周杰伦\",\"queries\":[\"晴天\"]", 5)]
    [InlineData("\"queries\":[\"晴天\",\"稻香\",\"七里香\"]", 3)]
    [InlineData("\"query\":\"周杰伦\",\"count\":1", 2)]
    [InlineData("\"query\":\"周杰伦\",\"count\":99", 10)]
    // 首数不是整数时按没给处理
    [InlineData("\"query\":\"周杰伦\",\"count\":\"5\"", 5)]
    [InlineData("\"query\":\"周杰伦\",\"count\":5.5", 5)]
    public void Parse_PlaySet_ResolvesCount(string fields, int expected)
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"play_set",""" + fields + "}</cmd>");

        Assert.Equal(expected, parsed.Command!.Count);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(3, 3)]
    [InlineData(99, 10)]
    public void Parse_PlaySet_ClampsTheDefaultCount(int defaultPlaySetSize, int expected)
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"play_set","query":"周杰伦"}</cmd>""", defaultPlaySetSize);

        Assert.Equal(expected, parsed.Command!.Count);
    }

    [Theory]
    [InlineData("""{"action":"play_set","title":"周董专场","query":"周杰伦","count":3}""", "周董专场")]
    [InlineData("""{"action":"play_set","title":"   ","query":"周杰伦","count":3}""", null)]
    [InlineData("""{"action":"play_set","query":"周杰伦","count":3}""", null)]
    public void Parse_PlaySet_TitleIsOptional(string fields, string? expectedTitle)
    {
        var parsed = DjChatReplyParser.Parse("<cmd>" + fields + "</cmd>");

        Assert.Equal(expectedTitle, parsed.Command!.Title);
    }

    // ---------- 其它播放指令 ----------

    [Theory]
    [InlineData("next", DjPlaybackAction.Next)]
    [InlineData("pause", DjPlaybackAction.Pause)]
    [InlineData("resume", DjPlaybackAction.Resume)]
    [InlineData("recommend_more", DjPlaybackAction.RecommendMore)]
    public void Parse_SimplePlaybackAction_NeedsNoFields(string action, DjPlaybackAction expected)
    {
        var parsed = DjChatReplyParser.Parse($"<cmd>{{\"action\":\"{action}\"}}</cmd>");

        var command = parsed.Command;
        Assert.NotNull(command);
        Assert.Equal(expected, command.Action);
        Assert.Null(command.Query);
        Assert.Empty(command.Queries);
        Assert.Equal(0, command.Count);
    }

    [Fact]
    public void Parse_ChangeMood_TrimsMood()
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"change_mood","mood":"  calmer  "}</cmd>""");

        var command = parsed.Command;
        Assert.NotNull(command);
        Assert.Equal(DjPlaybackAction.ChangeMood, command.Action);
        Assert.Equal("calmer", command.Query);
    }

    [Fact]
    public void Parse_ChangeMoodWithoutMood_IsIgnored()
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"change_mood"}</cmd>""");

        Assert.Null(parsed.Command);
    }

    // ---------- 多条指令 ----------

    [Fact]
    public void Parse_SeveralPlainPlayBlocks_AreMergedIntoOneSet()
    {
        var parsed = DjChatReplyParser.Parse(PlayQingtian + PlayDaoxiang);

        AssertPlaySet(parsed.Command, null, 2, "晴天", "稻香");
        // 合并出来的一组没有名字
        Assert.Null(parsed.Command!.Title);
    }

    [Fact]
    public void Parse_SeveralPlayBlocks_SameQueryCountsOnce()
    {
        var parsed = DjChatReplyParser.Parse(PlayQingtian + """<cmd>{"action":"play","query":" 晴天 "}</cmd>""");

        Assert.Equal(DjPlaybackAction.Play, parsed.Command!.Action);
        Assert.Equal("晴天", parsed.Command.Query);
    }

    [Fact]
    public void Parse_MixedBlocks_FirstValidCommandWins()
    {
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"next"}</cmd>""" + PlayQingtian);

        var command = parsed.Command;
        Assert.NotNull(command);
        Assert.Equal(DjPlaybackAction.Next, command.Action);
    }

    [Fact]
    public void Parse_PlayBlocksAroundAnotherAction_AreNotMerged()
    {
        var parsed = DjChatReplyParser.Parse(PlayQingtian + """<cmd>{"action":"pause"}</cmd>""" + PlayDaoxiang);

        Assert.Equal(DjPlaybackAction.Play, parsed.Command!.Action);
        Assert.Equal("晴天", parsed.Command.Query);
    }

    [Fact]
    public void Parse_InvalidBlockDoesNotHideTheNextValidOne()
    {
        var parsed = DjChatReplyParser.Parse("<cmd>{坏块}</cmd>" + """<cmd>{"action":"next"}</cmd>""");

        Assert.Equal(DjPlaybackAction.Next, parsed.Command!.Action);
    }

    [Fact]
    public void Parse_PlaysAfterAnInvalidBlock_AreNotMerged()
    {
        // 坏块原本是什么无从得知（可能是别的指令），后面多条点歌不合并成组，只取首个有效的
        var parsed = DjChatReplyParser.Parse("<cmd>{坏块}</cmd>" + PlayQingtian + PlayDaoxiang);

        Assert.Equal(DjPlaybackAction.Play, parsed.Command!.Action);
        Assert.Equal("晴天", parsed.Command.Query);
    }

    // ---------- 设置类控制块 ----------

    [Theory]
    [InlineData("set_pref")]
    [InlineData("set_setting")]
    [InlineData("update_setting")]
    [InlineData("  SET_PREF ")]
    public void Parse_SettingBlock_IsFlaggedAndNeverBecomesAPlaybackCommand(string action)
    {
        var parsed = DjChatReplyParser.Parse(
            "<cmd>{\"action\":\"" + action + "\",\"changes\":[{\"key\":\"volume\",\"value\":50}]}</cmd>");

        Assert.Equal(string.Empty, parsed.DisplayText);
        Assert.True(parsed.SettingBlockSeen);
        Assert.True(parsed.HasSettingChanges);
        Assert.Null(parsed.Command);
    }

    [Theory]
    [InlineData("""{"action":"set_pref"}""")]                          // 没带要改什么
    [InlineData("""{"action":"set_pref","changes":"volume=50"}""")]    // changes 不是数组，也没有简写的键值
    [InlineData("""{"action":"set_pref","changes":[{"key":"volume"}]}""")]          // 缺 value
    [InlineData("""{"action":"set_pref","changes":[{"key":"  ","value":50}]}""")]   // 键是空白
    [InlineData("""{"action":"set_pref","changes":["volume",50]}""")]              // 数组里不是对象
    [InlineData("""{"action":"set_pref","changes":[{"setting":"volume","value":50}]}""")]   // 键名字写成了 setting
    [InlineData("""{"action":"set_pref","value":50}""")]              // 只有 value 没有 key
    public void Parse_SettingBlockWithoutReadableChanges_YieldsNothingToApply(string json)
    {
        // 块照样不进气泡，但认不出要改什么，一项变更都不产出（与桌面端一致）；
        // 「DJ 想改设置」这件事本身仍然记下，交给调用方决定要不要提示
        var parsed = DjChatReplyParser.Parse("好的<cmd>" + json + "</cmd>");

        Assert.Equal("好的", parsed.DisplayText);
        Assert.Empty(parsed.SettingChanges);
        Assert.False(parsed.HasSettingChanges);
        Assert.True(parsed.SettingBlockSeen);
        Assert.Null(parsed.Command);
    }

    [Fact]
    public void Parse_WithoutSettingBlock_DoesNotReportOne()
    {
        var parsed = DjChatReplyParser.Parse("好的<cmd>{不是 JSON}</cmd><cmd>{\"action\":\"pause\"}</cmd>[happy]");

        Assert.False(parsed.SettingBlockSeen);
        Assert.Equal(DjPlaybackAction.Pause, parsed.Command!.Action);
    }

    [Fact]
    public void Parse_ChangeList_SkipsEntriesThatAreNotObjectsAndReadsTheRest()
    {
        // 小模型会把某一项写成字符串：跳过它，后面的照常读
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"set_pref","changes":["volume = 50",{"key":"tts_enabled","value":false}]}</cmd>""");

        var change = Assert.Single(parsed.SettingChanges);
        Assert.Equal("tts_enabled", change.Key);
        Assert.Equal(JsonValueKind.False, change.RawValue.ValueKind);
    }

    // ---------- 设置变更的取法（键与原始值） ----------

    [Theory]
    [InlineData("set_pref")]
    [InlineData("set_setting")]
    [InlineData("update_setting")]
    public void Parse_SettingChanges_ReadsKeyAndRawValue(string action)
    {
        var parsed = DjChatReplyParser.Parse(
            "<cmd>{\"action\":\"" + action + "\",\"changes\":[{\"key\":\" volume \",\"value\":50},{\"key\":\"tts_enabled\",\"value\":\"off\"}]}</cmd>");

        Assert.Equal(2, parsed.SettingChanges.Count);
        Assert.Equal("volume", parsed.SettingChanges[0].Key);
        Assert.Equal(JsonValueKind.Number, parsed.SettingChanges[0].RawValue.ValueKind);
        Assert.Equal(50, parsed.SettingChanges[0].RawValue.GetInt32());
        Assert.Equal("tts_enabled", parsed.SettingChanges[1].Key);
        Assert.Equal(JsonValueKind.String, parsed.SettingChanges[1].RawValue.ValueKind);
        Assert.Equal("off", parsed.SettingChanges[1].RawValue.GetString());
    }

    [Fact]
    public void Parse_SettingValuesStayReadableAfterParsing_ObjectBoolAndNull()
    {
        // 取值是从解析用的文档里克隆出来的，文档释放后仍然读得到
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"set_pref","changes":[{"key":"music_provider_enabled","value":{"provider":"netease","enabled":true}},{"key":"weather_city","value":null}]}</cmd>""");

        Assert.Equal(2, parsed.SettingChanges.Count);
        var provider = parsed.SettingChanges[0].RawValue;
        Assert.Equal(JsonValueKind.Object, provider.ValueKind);
        Assert.Equal("netease", provider.GetProperty("provider").GetString());
        Assert.True(provider.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, parsed.SettingChanges[1].RawValue.ValueKind);
    }

    [Fact]
    public void Parse_SingleKeyShorthand_IsRead()
    {
        // 小模型简写：不带 changes 数组，直接写键值
        var parsed = DjChatReplyParser.Parse("""<cmd>{"action":"set_pref","key":"sleep_timer","value":"30m"}</cmd>""");

        var change = Assert.Single(parsed.SettingChanges);
        Assert.Equal("sleep_timer", change.Key);
        Assert.Equal("30m", change.RawValue.GetString());
    }

    [Fact]
    public void Parse_ChangesAreCappedAtThreePerTurn_AcrossBlocks()
    {
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"set_pref","changes":[{"key":"volume","value":50},{"key":"tts_enabled","value":false},{"key":"is_shuffled","value":true},{"key":"theme_mode","value":"dark"}]}</cmd>"""
            + """<cmd>{"action":"set_pref","key":"sleep_timer","value":30}</cmd>""");

        Assert.Equal(new[] { "volume", "tts_enabled", "is_shuffled" }, parsed.SettingChanges.Select(change => change.Key));
    }

    [Fact]
    public void Parse_UnreadableChangesDoNotUseUpTheCap()
    {
        // 缺键或缺取值的条目直接跳过，不占每轮三项的名额
        var parsed = DjChatReplyParser.Parse(
            """<cmd>{"action":"set_pref","changes":[{"key":"","value":1},{"value":2},{"key":"volume","value":50},{"key":"tts_enabled","value":false},{"key":"is_shuffled","value":true},{"key":"theme_mode","value":"dark"}]}</cmd>""");

        Assert.Equal(new[] { "volume", "tts_enabled", "is_shuffled" }, parsed.SettingChanges.Select(change => change.Key));
    }

    // ---------- 畸形输入 ----------

    [Theory]
    // 根不是对象
    [InlineData("""[{"action":"next"}]""")]
    [InlineData("\"next\"")]
    [InlineData("42")]
    [InlineData("null")]
    // 缺 action、action 不是字符串、不认识的 action
    [InlineData("{}")]
    [InlineData("""{"action":123}""")]
    [InlineData("""{"action":"fly_to_the_moon"}""")]
    [InlineData("{不是 JSON")]
    public void Parse_MalformedControlBlock_ProducesNoCommand(string json)
    {
        var parsed = DjChatReplyParser.Parse("<cmd>" + json + "</cmd>");

        Assert.Equal(string.Empty, parsed.DisplayText);
        Assert.Null(parsed.Command);
        Assert.False(parsed.HasSettingChanges);
    }

    private static void AssertPlaySet(DjPlaybackCommand? command, string? query, int count, params string[] queries)
    {
        Assert.NotNull(command);
        Assert.Equal(DjPlaybackAction.PlaySet, command.Action);
        Assert.Equal(query, command.Query);
        Assert.Equal(count, command.Count);
        Assert.Equal(queries, command.Queries);
    }
}
