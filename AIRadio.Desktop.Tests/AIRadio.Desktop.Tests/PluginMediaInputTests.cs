using System.Net;
using System.Net.Http.Headers;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class PluginMediaInputTests
{
    private static readonly Uri Source = new("https://media.example.invalid/song");
    private sealed class Handler(byte[] bytes) : HttpMessageHandler
    {
        internal string Target = "/audio";
        internal int Requests;
        internal int Redirects;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Requests);
            if (request.RequestUri!.AbsolutePath == "/song")
            {
                Interlocked.Increment(ref Redirects);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri(Source, Target) }
                });
            }
            var start = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            var response = new HttpResponseMessage(start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes, start, bytes.Length - start)
            };
            if (start > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, bytes.Length - 1, bytes.Length);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public void RechecksRedirectAndSeekAndStopsOnExpiredGrant()
    {
        var handler = new Handler(new byte[2048]);
        using var client = new HttpClient(handler);
        bool valid = true;
        using var input = new PluginMediaInput(Source, u => valid && u.Host == Source.Host, client);
        Assert.True(input.Open(out var size));
        Assert.Equal(2048UL, size);
        Assert.True(input.Seek(32));
        handler.Target = "https://other.invalid/track";
        Assert.False(input.Seek(64));
        Assert.Equal(5, handler.Requests);
        valid = false;
        Assert.False(input.Seek(128));
        Assert.Equal(5, handler.Requests);
    }

    [Fact]
    public async Task LibVlcDecodesGuardedBytesAndCanSwitchBackToLocalMedia()
    {
        var dir = Directory.CreateTempSubdirectory("plugin-silence-");
        try
        {
            var path = AudioServiceMediaInfoTests.WriteSilenceWav(Path.Combine(dir.FullName, "silence.wav"), 3000);
            var handler = new Handler(File.ReadAllBytes(path));
            using var client = new HttpClient(handler);
            using var player = new LibVlcPlaybackEngine("--aout=dummy") { PluginClient = client };
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Playing += generation => (generation == 1 ? first : second).TrySetResult();
            player.OpenAndPlay(new(1, "demo", "Demo", Source.AbsoluteUri, true, false, null, null, true)
                { PluginOrigin = u => u.Host == Source.Host });
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(handler.Redirects > 0);
            player.OpenAndPlay(new(2, "local", "Silence", path, false, false, null, null, false));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { dir.Delete(true); }
    }
}
