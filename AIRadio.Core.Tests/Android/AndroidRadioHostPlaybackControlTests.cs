using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests.Android;

// 整句正好是一句播控说法（「暂停」「下一首」「继续播放」）：配不配模型都直接执行，不去问模型——
// 真机上手机断了网时，对 DJ 说「继续」只得到一句「信号飘了一下」
public sealed class AndroidRadioHostPlaybackControlTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");
    private readonly HttpClient _client = new();

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private async Task<AndroidRadioHost> CreateAsync()
    {
        var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);
        await host.Ready;

        return host;
    }

    // 配了大模型：整句是播控说法的直接下达，模型一次都不问
    [Theory]
    [InlineData("暂停", DjPlaybackAction.Pause, "好，先暂停。")]
    [InlineData("下一首", DjPlaybackAction.Next, "好，下一首。")]
    [InlineData("继续播放", DjPlaybackAction.Resume, "好，接着放。")]
    public async Task WithAModel_WholeSentenceRunsAtOnce_WithoutAskingTheModel(string text, DjPlaybackAction expected, string reply)
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;

        await host.SendChatAsync(text);

        var sent = await host.CommandSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, sent.Command.Action);
        Assert.Equal(reply, host.GetChatMessagesSnapshot()[^1].Content);
        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // 没配模型：同样直接下达，回的是同一句，不给「没配置大模型」的提示
    [Theory]
    [InlineData("暂停", DjPlaybackAction.Pause, "好，先暂停。")]
    [InlineData("下一首", DjPlaybackAction.Next, "好，下一首。")]
    [InlineData("继续播放", DjPlaybackAction.Resume, "好，接着放。")]
    public async Task WithoutAModel_WholeSentenceRunsAtOnce(string text, DjPlaybackAction expected, string reply)
    {
        using var host = await CreateAsync();
        Assert.False(host.IsAiConfigured);

        await host.SendChatAsync(text);

        var sent = await host.CommandSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, sent.Command.Action);
        Assert.Equal(reply, host.GetChatMessagesSnapshot()[^1].Content);
    }

    // 光说「继续」不算：它多半是在回答 DJ 的提问，配了模型时照旧问模型
    [Fact]
    public async Task WithAModel_BareContinueStillGoesToTheModel()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        host.DjMock.Setup(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的，接着来。[happy]");

        await host.SendChatAsync("继续");

        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync("继续", It.IsAny<CancellationToken>()), Times.Once);
    }

    // 带着别的要求的不算播控：「继续放周杰伦的歌」是点歌
    [Fact]
    public async Task WithAModel_SongRequestMentioningNextIsNotAControl()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        host.DjMock.Setup(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的，这就放。[happy]");

        await host.SendChatAsync("继续放周杰伦的歌");

        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync("继续放周杰伦的歌", It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class MemoryStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _data = [];

        public Task<string?> GetApiKeyAsync(string service) => Task.FromResult(_data.GetValueOrDefault(service));

        public Task SaveApiKeyAsync(string service, string value)
        {
            _data[service] = value;
            return Task.CompletedTask;
        }

        public void DeleteApiKey(string service) => _data.Remove(service);
    }
}
