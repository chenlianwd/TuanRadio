using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

// 整句正好是一句播控说法（「暂停」「下一首」「继续播放」）：配不配模型都直接执行，不等模型发指令
public sealed class DjPlaybackControlTests
{
    // 认得出的：整句就是一句播控说法，可以带着客气话
    [Theory]
    [InlineData("暂停", DjPlaybackAction.Pause)]
    [InlineData("暂停播放", DjPlaybackAction.Pause)]
    [InlineData("暂停一下", DjPlaybackAction.Pause)]
    [InlineData("先暂停一下", DjPlaybackAction.Pause)]
    [InlineData("帮我暂停", DjPlaybackAction.Pause)]
    [InlineData("下一首", DjPlaybackAction.Next)]
    [InlineData("下一首歌", DjPlaybackAction.Next)]
    [InlineData("切歌", DjPlaybackAction.Next)]
    [InlineData("切到下一首", DjPlaybackAction.Next)]
    [InlineData("跳到下一首", DjPlaybackAction.Next)]
    [InlineData("继续播放", DjPlaybackAction.Resume)]
    [InlineData("恢复播放", DjPlaybackAction.Resume)]
    [InlineData("接着播放", DjPlaybackAction.Resume)]
    [InlineData("继续放", DjPlaybackAction.Resume)]
    [InlineData("接着放", DjPlaybackAction.Resume)]
    [InlineData("请继续播放", DjPlaybackAction.Resume)]
    public void WholeSentence_IsAControl(string text, DjPlaybackAction expected)
    {
        Assert.Equal(expected, DjChatIntentRules.TryParsePlaybackControl(text));
    }

    // 认不出的：光说「继续」多半是在回答 DJ 的提问；商量的、带问号的、否定的、带别的要求的都不算
    [Theory]
    [InlineData("继续")]
    [InlineData("接着")]
    [InlineData("能不能暂停")]
    [InlineData("暂停？")]
    [InlineData("可以继续播放吗")]
    [InlineData("别暂停")]
    [InlineData("先不要切歌")]
    [InlineData("暂停的话我就听不见了")]
    [InlineData("继续放周杰伦的歌")]
    [InlineData("下一首晴天")]
    [InlineData("放下一首夜曲")]
    [InlineData("暂停，谢谢")]
    [InlineData("")]
    [InlineData("   ")]
    public void AnythingElse_IsNotAControl(string text)
    {
        Assert.Null(DjChatIntentRules.TryParsePlaybackControl(text));
    }

    // 播控说法不是设置口令：同一句话不会被两边同时认走
    [Theory]
    [InlineData("暂停")]
    [InlineData("下一首")]
    [InlineData("继续播放")]
    public void ControlsAreNotSettingCommands(string text)
    {
        Assert.Empty(DjLocalSettingRules.Parse(text, 50));
    }

    // 本地认出以后 DJ 回的那一句
    [Theory]
    [InlineData(DjPlaybackAction.Pause, "好，先暂停。")]
    [InlineData(DjPlaybackAction.Next, "好，下一首。")]
    [InlineData(DjPlaybackAction.Resume, "好，接着放。")]
    public void ReplyMatchesTheAction(DjPlaybackAction action, string expected)
    {
        Assert.Equal(expected, DjChatIntentRules.DescribePlaybackControl(action));
    }
}
