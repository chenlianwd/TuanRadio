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

    [Fact]
    public void AllowsControlledSubdomainRedirectAndHandles200SeekAnd416Eof()
    {
        var data = Enumerable.Range(0, 1024).Select(i => (byte)(i % 251)).ToArray();
        var handler = new SubdomainRedirectHandler(data);
        using var client = new HttpClient(handler);
        var allowlist = "*.cdn.example.invalid";
        var source = new Uri("https://m1.cdn.example.invalid/song");

        using var input = new PluginMediaInput(source,
            u => u.Scheme == Uri.UriSchemeHttps && AIRadio.Desktop.Services.Music.PluginMediaHostPolicy.Matches(u.IdnHost, allowlist),
            client);

        Assert.True(input.Open(out var size));
        Assert.Equal(1024UL, size);

        // Redirect across subdomains inside allowlist with 200 OK fallback seek skips accurately.
        handler.IgnoreRange = true;
        Assert.True(input.Seek(200));
        var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(16);
        try
        {
            var read = input.Read(ptr, 16);
            Assert.Equal(16, read);
            var actual = new byte[16];
            System.Runtime.InteropServices.Marshal.Copy(ptr, actual, 0, 16);
            Assert.Equal(data[200..216], actual);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }

        // 416 at exact EOF completes cleanly without failing seek.
        handler.IgnoreRange = false;
        Assert.True(input.Seek(1024));

        // Redirect leaving the controlled subdomain allowlist is rejected.
        handler.RedirectTarget = new Uri("https://evil.example.invalid/audio");
        Assert.False(input.Seek(64));
    }

    private sealed class SubdomainRedirectHandler(byte[] bytes) : HttpMessageHandler
    {
        internal Uri RedirectTarget = new("https://edge.a.cdn.example.invalid/audio");
        internal bool IgnoreRange;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/song")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = RedirectTarget }
                });
            }

            var start = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            if (!IgnoreRange && start == bytes.Length)
            {
                var eof = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    Content = new ByteArrayContent([])
                };
                eof.Content.Headers.ContentRange = new ContentRangeHeaderValue(bytes.Length);
                return Task.FromResult(eof);
            }

            if (IgnoreRange || start == 0)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                };
                ok.Content.Headers.ContentLength = bytes.Length;
                return Task.FromResult(ok);
            }

            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes, start, bytes.Length - start)
            };
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, bytes.Length - 1, bytes.Length);
            return Task.FromResult(partial);
        }
    }
}
