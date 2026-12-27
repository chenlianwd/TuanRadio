using System.Net;
using System.Net.Http;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

namespace AIRadio.Core.Tests.Plugins;

public sealed class PluginArtworkServiceTests
{
    private static readonly PluginBinding Binding = new(
        ExampleSource.Id,
        "Example",
        "publisher",
        "package",
        "media.example.invalid",
        Capability.Search | Capability.Resolve | Capability.Account | Capability.Playlists | Capability.Lyrics | Capability.Artwork,
        "login.example.invalid");

    private sealed class StubChannel(Func<Request, Reply>? overrideReply = null) : IMusicChannel
    {
        private readonly ExampleSource _inner = new();
        public int ArtworkRequests { get; private set; }

        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken cancellationToken)
        {
            var request = MusicProtocol.ReadRequest(data);
            if (request.Operation == Operation.Artwork)
                ArtworkRequests++;
            if (overrideReply != null)
            {
                var custom = overrideReply(request);
                return Task.FromResult(MusicProtocol.Encode(custom));
            }
            if (request.Operation == Operation.Hello)
            {
                return Task.FromResult(MusicProtocol.Encode(new Reply(
                    MusicProtocol.Version,
                    request.RequestId,
                    request.Generation,
                    request.Operation,
                    Status.Ok,
                    Provider: ExampleSource.Id,
                    Capabilities: Binding.Allowed)));
            }
            return Task.FromResult(_inner.Exchange(data));
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return respond(request, cancellationToken);
        }
    }

    private static Track PluginTrack(string id = "tone") => new()
    {
        SourceId = $"{ExampleSource.Id}:{id}",
        Title = "Test Tone",
        Artist = "TuanRadio"
    };

    [Fact]
    public async Task FetchesControlledHttpsArtworkAndCachesUntilSessionInvalidated()
    {
        var channel = new StubChannel();
        var plugin = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true)
        };
        var handler = new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47])
            }));
        using var http = new HttpClient(handler);
        using var sut = new PluginArtworkService(broker, http);

        var first = await sut.GetArtworkAsync(PluginTrack(), default);
        var second = await sut.GetArtworkAsync(PluginTrack(), default);

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, first);
        Assert.Equal(first, second);
        Assert.Equal(1, channel.ArtworkRequests);
        Assert.Equal(1, handler.Requests);

        // 插件曲目 ID 区分大小写，不能把 tone 的封面误给另一首 TONE。
        Assert.Null(await sut.GetArtworkAsync(PluginTrack("TONE"), default));
        Assert.Equal(2, channel.ArtworkRequests);
        Assert.Equal(1, handler.Requests);

        // 会话变化（如退出登录/撤权）自动清理本源封面缓存
        var prompt = await plugin.AccountAsync(Operation.BeginLogin, default);
        await plugin.AccountAsync(Operation.PollLogin, default, prompt.Challenge);

        var third = await sut.GetArtworkAsync(PluginTrack(), default);
        Assert.Equal(first, third);
        Assert.Equal(3, channel.ArtworkRequests);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task RejectsNonPluginUngrantedAndValidatorBlockedTracksWithoutHttp()
    {
        var channel = new StubChannel();
        var withoutArtwork = Binding with { Allowed = Capability.Search | Capability.Resolve };
        var plugin = await PluginMusicProvider.ConnectAsync(withoutArtwork, "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true)
        };
        var handler = new StubHttpHandler((_, _) => throw new InvalidOperationException("Should not hit HTTP"));
        using var http = new HttpClient(handler);
        using var sut = new PluginArtworkService(broker, http);

        Assert.Null(await sut.GetArtworkAsync(new Track { SourceId = "local:1", Title = "Local" }, default));
        Assert.Null(await sut.GetArtworkAsync(new Track { SourceId = "audius:1", Title = "Audius" }, default));
        Assert.Null(await sut.GetArtworkAsync(PluginTrack(), default));
        Assert.Equal(0, channel.ArtworkRequests);
        Assert.Equal(0, handler.Requests);

        var grantedPlugin = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default);
        var blockedBroker = new MusicSourceBroker(grantedPlugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(false)
        };
        using var blockedSut = new PluginArtworkService(blockedBroker, http);
        Assert.Null(await blockedSut.GetArtworkAsync(PluginTrack(), default));
        Assert.Equal(1, channel.ArtworkRequests);
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task RejectsRedirectsAndOversizedPayloads()
    {
        var channel = new StubChannel();
        var plugin = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true)
        };

        var redirectHandler = new StubHttpHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://other.example.invalid/cover.png");
            return Task.FromResult(resp);
        });
        using (var redirectHttp = new HttpClient(redirectHandler))
        using (var sut = new PluginArtworkService(broker, redirectHttp))
        {
            Assert.Null(await sut.GetArtworkAsync(PluginTrack(), default));
            Assert.Equal(1, redirectHandler.Requests);
        }

        var oversizedHandler = new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[PluginArtworkService.MaxCoverBytes + 1])
            }));
        using (var oversizedHttp = new HttpClient(oversizedHandler))
        using (var sut = new PluginArtworkService(broker, oversizedHttp))
        {
            Assert.Null(await sut.GetArtworkAsync(PluginTrack(), default));
        }
    }

    [Fact]
    public async Task SessionChangeDuringValidationPreventsOldArtworkRequest()
    {
        var plugin = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", new StubChannel(), default);
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = async (_, _, token) =>
            {
                var login = await plugin.AccountAsync(Operation.BeginLogin, token);
                await plugin.AccountAsync(Operation.PollLogin, token, login.Challenge);
                return true;
            }
        };
        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var http = new HttpClient(handler);
        using var sut = new PluginArtworkService(broker, http);
        Assert.Null(await sut.GetArtworkAsync(PluginTrack(), default));
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task DiscardsInFlightArtworkWhenPluginIsRevokedMidDownload()
    {
        var channel = new StubChannel();
        var plugin = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true)
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            };
        });
        using var http = new HttpClient(handler);
        using var sut = new PluginArtworkService(broker, http);

        var loading = sut.GetArtworkAsync(PluginTrack(), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        plugin.Revoke();
        release.SetResult();

        Assert.Null(await loading);
    }
}
