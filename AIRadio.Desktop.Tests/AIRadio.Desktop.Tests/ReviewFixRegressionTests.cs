using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Moq;
using Moq.Protected;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 2026-09 全量审查修复的回归测试：外部 JSON 形状防御、指令解析边界、
/// 曲目身份匹配口径、SSML/参数转义与 LLM 空回复语义。
/// </summary>
public class ReviewFixRegressionTests
{
    // ---------- L-C1: ParseJsonCommand 的畸形 JSON 边界 ----------

    [Fact]
    public void ParseDjResponse_NullQuery_DoesNotProduceEmptyPlayCommand()
    {
        var response = ChatViewModel.ParseDjResponse("好的 <cmd>{\"action\":\"play\",\"query\":null}</cmd>");
        Assert.Null(response.Command);
    }

    [Fact]
    public void ParseDjResponse_NonStringQuery_DoesNotThrow()
    {
        // query 为数字时 GetString 会抛 InvalidOperationException，必须被形状检查拦下
        var response = ChatViewModel.ParseDjResponse("<cmd>{\"action\":\"play\",\"query\":123}</cmd>");
        Assert.Null(response.Command);
    }

    [Fact]
    public void ParseDjResponse_NonStringAction_DoesNotThrow()
    {
        var response = ChatViewModel.ParseDjResponse("<cmd>{\"action\":1}</cmd>");
        Assert.Null(response.Command);
    }

    [Fact]
    public void ParseDjResponse_EmptyQuery_DoesNotProduceEmptyPlayCommand()
    {
        var response = ChatViewModel.ParseDjResponse("<cmd>{\"action\":\"play\",\"query\":\"  \"}</cmd>");
        Assert.Null(response.Command);
    }

    [Fact]
    public void ParseDjResponse_ValidQuery_StillProducesCommand()
    {
        var response = ChatViewModel.ParseDjResponse("<cmd>{\"action\":\"play\",\"query\":\"晴天\"}</cmd>");
        Assert.Equal("play:晴天", response.Command);
    }

    // 模型偶发违规输出多个控制块：全部移除防泄漏进气泡，首块解析为命令
    [Fact]
    public void ParseDjResponse_MultipleBlocks_AllRemovedFirstParsed()
    {
        var response = ChatViewModel.ParseDjResponse(
            "好的马上了 <cmd>{\"action\":\"play\",\"query\":\"晴天\"}</cmd> 中间文案 <cmd>{\"action\":\"next\"}</cmd> 结尾");
        Assert.Equal("play:晴天", response.Command);
        Assert.Equal("好的马上了  中间文案  结尾", response.DisplayText);
    }

    // 首个播放块畸形不得连累后面的指令：模型偶发把第一个块写坏，后面的仍是有效指令
    [Fact]
    public void ParseDjResponse_InvalidFirstBlock_LaterCommandsStillWork()
    {
        var response = ChatViewModel.ParseDjResponse(
            "好的 <cmd>{坏块}</cmd> <cmd>{\"action\":\"play\",\"query\":\"晴天\"}</cmd>");
        Assert.Equal("play:晴天", response.Command);
        Assert.Equal("好的", response.DisplayText);
    }

    // 坏块之后的多条点歌不合并成一组：坏块原本是什么无从得知，只取首个有效的
    [Fact]
    public void ParseDjResponse_InvalidBlock_BreaksMergingOfLaterPlays()
    {
        var response = ChatViewModel.ParseDjResponse(
            "<cmd>{坏块}</cmd><cmd>{\"action\":\"play\",\"query\":\"晴天\"}</cmd><cmd>{\"action\":\"play\",\"query\":\"稻香\"}</cmd>");
        Assert.Equal("play:晴天", response.Command);
    }

    // query 值内含 "}" 的回归锚点：旧正则靠尾部 </cmd> 锚点回溯也能匹配完整 JSON
    // （并非修复动机，勿据此回退标记切取）；标记切取对普通花括号行为等价且更直白。
    // 值内含 "</cmd>" 字面量的极端形态两侧实现同限（需 JSON 感知扫描），由
    // PromptHygiene 元数据消毒前置斩断，不在此覆盖
    [Fact]
    public void ParseDjResponse_QueryWithClosingBrace_NotTruncated()
    {
        var response = ChatViewModel.ParseDjResponse(
            "<cmd>{\"action\":\"play\",\"query\":\"A}B\"}</cmd>");
        Assert.Equal("play:A}B", response.Command);
    }

    // ---------- L-P5: TrackComparer 大小写口径 ----------

    [Fact]
    public void TrackComparer_IsSameTrack_IgnoresSourceIdCase()
    {
        var left = new Track { Title = "A", SourceId = "kugou:ABC" };
        var right = new Track { Title = "B", SourceId = "kugou:abc" };
        Assert.True(TrackComparer.IsSameTrack(left, right));
        Assert.True(TrackComparer.IsSameTrackIdentity(left, right));
    }

    [Fact]
    public void TrackComparer_IsSameTrack_IgnoresFilePathCase()
    {
        var left = new Track { Title = "A", FilePath = @"C:\Music\Song.Mp3" };
        var right = new Track { Title = "B", FilePath = @"C:\music\song.mp3" };
        Assert.True(TrackComparer.IsSameTrack(left, right));
    }

    // ---------- L-P6: IsSameSongLoose 单边空 artist ----------

    [Fact]
    public void IsSameSongLoose_SingleEmptyArtist_NoLongerMatches()
    {
        // 单边 artist 缺失曾无条件判同曲：同名不同曲会被误合并（点歌被跳过）
        Assert.False(MusicIdentity.IsSameSongLoose("晴天", "", "晴天", "周杰伦"));
        Assert.False(MusicIdentity.IsSameSongLoose("晴天", "周杰伦", "晴天", ""));
    }

    [Fact]
    public void IsSameSongLoose_BothArtistsEmpty_StillMatchesByTitle()
    {
        Assert.True(MusicIdentity.IsSameSongLoose("晴天", "", "晴天", ""));
    }

    // ---------- L-I7: SSML voice 属性转义 ----------

    [Fact]
    public void BuildSsml_EscapesVoiceAttribute()
    {
        var ssml = EdgeTtsService.BuildSsml("正文", "zh-CN-Xiao'<&>Neural");
        Assert.DoesNotContain("name='zh-CN-Xiao'<&>Neural'", ssml);
        Assert.Contains("&apos;&lt;&amp;&gt;", ssml);
    }

    // ---------- M13/M14/L-M5: 音源 data:null 形状防御 ----------

    private static HttpClient CreateJsonClient(string json)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(json)
            });
        return new HttpClient(handler.Object) { BaseAddress = new Uri("http://127.0.0.1:1") };
    }

    [Fact]
    public async Task Kuwo_Search_WithDataNull_ReturnsEmptyInsteadOfThrowing()
    {
        var service = new KuwoMusicService(CreateJsonClient(@"{""code"":200,""data"":null}"));
        var tracks = await service.SearchAsync("测试", 5, CancellationToken.None);
        Assert.Empty(tracks);
    }

    [Fact]
    public async Task Kuwo_GetPlayUrl_WithDataNull_ReturnsNullInsteadOfThrowing()
    {
        var service = new KuwoMusicService(CreateJsonClient(@"{""code"":200,""data"":null}"));
        var url = await service.GetPlayUrlAsync("kuwo:123", CancellationToken.None);
        Assert.Null(url);
    }

    [Fact]
    public async Task Migu_Search_WithMusicsNull_ReturnsEmptyInsteadOfThrowing()
    {
        var service = new MiguMusicService(CreateJsonClient(@"{""musics"":null}"));
        var tracks = await service.SearchAsync("测试", 5, CancellationToken.None);
        Assert.Empty(tracks);
    }

    [Fact]
    public async Task Migu_GetPlayUrl_WithDataNull_ReturnsNullInsteadOfThrowing()
    {
        var service = new MiguMusicService(CreateJsonClient(@"{""data"":null}"));
        var url = await service.GetPlayUrlAsync("migu:123", CancellationToken.None);
        Assert.Null(url);
    }

    [Fact]
    public async Task Netease_GetPlayUrl_WithDataNull_ReturnsNullInsteadOfThrowing()
    {
        var service = new NeteaseMusicService(CreateJsonClient(@"{""code"":200,""data"":null}"), accounts: null);
        var url = await service.GetPlayUrlAsync("netease:123", CancellationToken.None);
        Assert.Null(url);
    }

    // ---------- L-I2/L-I3: LLM 空回复与未配置语义 ----------

    [Fact]
    public async Task LLMService_OpenAiNullContent_ThrowsInvalidResponse()
    {
        var service = new LLMService(CreateJsonClient(@"{""choices"":[{""message"":{""content"":null}}]}"));
        service.Configure(new LLMConfig
        {
            Provider = "local",
            BaseUrl = "http://localhost:11434/v1",
            Model = "llama3",
            ApiKey = string.Empty
        });

        await Assert.ThrowsAsync<LlmApiException>(() =>
            service.ChatAsync("你好", new List<ChatMessage>()));
    }

    [Fact]
    public async Task LLMService_ChatRawAsync_Unconfigured_ThrowsInsteadOfReturningPromptText()
    {
        var service = new LLMService(CreateJsonClient("{}"));
        await Assert.ThrowsAsync<LlmApiException>(() =>
            service.ChatRawAsync("生成关键词", CancellationToken.None));
    }
}
