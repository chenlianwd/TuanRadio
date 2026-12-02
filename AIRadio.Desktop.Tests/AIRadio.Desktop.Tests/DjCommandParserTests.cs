using AIRadio.Desktop.ViewModels;

namespace AIRadio.Desktop.Tests;

public class DjCommandParserTests
{
    [Fact]
    public void ParseResponse_SupportsJsonControlBlock()
    {
        var response = """
            我给你换一首更安静的。[calm]
            <cmd>{"action":"change_mood","mood":"calm"}</cmd>
            """;

        var parsed = ChatViewModel.ParseDjResponse(response);

        Assert.Equal("我给你换一首更安静的。", parsed.DisplayText);
        Assert.Equal("change_mood:calm", parsed.Command);
        Assert.Equal("calm", parsed.Emotion);
    }

    [Fact]
    public void ParseResponse_LegacyTailFormatIsNoLongerParsedAsCommand()
    {
        // 旧文本尾标格式已移除：协议只认 JSON 控制块，系统提示词自始只教学 JSON；
        // 模型若仍输出旧格式，按普通文本处理（不解析指令、不剥离文本）
        var parsed = ChatViewModel.ParseDjResponse("现在播放这首。[happy]【play:稻香】");

        Assert.Equal("现在播放这首。【play:稻香】", parsed.DisplayText);
        Assert.Null(parsed.Command);
        Assert.Equal("happy", parsed.Emotion);
    }

    [Fact]
    public void ParseResponse_SupportsPlaySetWithQueriesAndFallbackQuery()
    {
        var response = """
            这就给你排一组坂井泉水的经典曲目！[happy]
            <cmd>{"action":"play_set","title":"坂井泉水专场","query":"坂井泉水","queries":["ZARD 負けないで","ZARD 揺れる想い","ZARD マイ フレンド"],"count":3}</cmd>
            """;

        var parsed = ChatViewModel.ParseDjResponse(response);

        Assert.Equal("这就给你排一组坂井泉水的经典曲目！", parsed.DisplayText);
        Assert.Equal("happy", parsed.Emotion);
        Assert.True(ChatViewModel.TryParsePlaySetCommand(parsed.Command, out var setCmd));
        Assert.Equal("坂井泉水专场", setCmd.Title);
        Assert.Equal("坂井泉水", setCmd.Query);
        Assert.Equal(3, setCmd.Count);
        Assert.Equal(new[] { "ZARD 負けないで", "ZARD 揺れる想い", "ZARD マイ フレンド" }, setCmd.Queries);
    }

    [Fact]
    public void ParseResponse_SupportsPlaySetTrackObjectsAliasAndClampsCount()
    {
        var response = """
            安排好了！[calm]
            <cmd>{"action":"play_set","artist":"ZARD","tracks":[{"artist":"ZARD","title":"負けないで"},{"artist":"ZARD","title":"揺れる想い"}],"count":99}</cmd>
            """;

        var parsed = ChatViewModel.ParseDjResponse(response);

        Assert.True(ChatViewModel.TryParsePlaySetCommand(parsed.Command, out var setCmd));
        Assert.Equal("ZARD", setCmd.Query);
        Assert.Equal(10, setCmd.Count);
        Assert.Equal(new[] { "ZARD 負けないで", "ZARD 揺れる想い" }, setCmd.Queries);
    }

    [Fact]
    public void ParseResponse_PlaySetWithEmptyPayloadReturnsNull()
    {
        var parsed = ChatViewModel.ParseDjResponse("好的[neutral]<cmd>{\"action\":\"play_set\",\"queries\":[]}</cmd>");

        Assert.Equal("好的", parsed.DisplayText);
        Assert.Null(parsed.Command);
    }

    [Fact]
    public void ParseResponse_MultiplePlayBlocksMergeIntoPlaySet()
    {
        var response = """
            给你连排三首！[happy]
            <cmd>{"action":"play","query":"ZARD 負けないで"}</cmd>
            <cmd>{"action":"play","query":"ZARD 揺れる想い"}</cmd>
            <cmd>{"action":"play","query":"ZARD マイ フレンド"}</cmd>
            """;

        var parsed = ChatViewModel.ParseDjResponse(response);

        Assert.Equal("给你连排三首！", parsed.DisplayText);
        Assert.True(ChatViewModel.TryParsePlaySetCommand(parsed.Command, out var setCmd));
        Assert.Equal(3, setCmd.Count);
        Assert.Equal(new[] { "ZARD 負けないで", "ZARD 揺れる想い", "ZARD マイ フレンド" }, setCmd.Queries);
    }
}
