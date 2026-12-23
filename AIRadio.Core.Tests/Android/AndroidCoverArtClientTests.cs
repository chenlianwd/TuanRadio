using System.Net;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;

namespace AIRadio.Core.Tests.Android;

// 封面拉取器：只走 HTTPS、带大小上限；失败与超时都不抛给调用方，调用方自己取消的除外
public sealed class AndroidCoverArtClientTests : IDisposable
{
    private readonly ScriptedHandler _handler = new();
    private readonly HttpClient _client;

    public AndroidCoverArtClientTests() => _client = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(10) };

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task FetchImageAsync_UsesTheGivenAddressOverHttps()
    {
        _handler.On("https://img.example.com/cover.jpg", _ => ScriptedHandler.Bytes(7, 7));

        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, " http://img.example.com/cover.jpg ", CancellationToken.None);

        Assert.Equal(new byte[] { 7, 7 }, bytes);
        Assert.Equal("https://img.example.com/cover.jpg", _handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task FetchImageAsync_NotAnHttpsSchemeAfterUpgrade_ReturnsNullWithoutRequest()
    {
        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, "ftp://img.example.com/cover.jpg", CancellationToken.None);

        Assert.Null(bytes);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task FetchImageAsync_ServerFails_ReturnsNull()
    {
        _handler.On("https://img.example.com/cover.jpg", _ => ScriptedHandler.Status(HttpStatusCode.InternalServerError));

        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, "https://img.example.com/cover.jpg", CancellationToken.None);

        Assert.Null(bytes);
    }

    [Fact]
    public async Task FetchImageAsync_ConnectionFails_ReturnsNull()
    {
        _handler.On("https://img.example.com/cover.jpg", async (_, ct) =>
        {
            await Task.Yield();
            throw new HttpRequestException("boom");
        });

        var bytes = await AndroidCoverArtClient.FetchImageAsync(_client, "https://img.example.com/cover.jpg", CancellationToken.None);

        Assert.Null(bytes);
    }

    [Fact]
    public async Task FetchImageAsync_CancelledByCaller_ThrowsCancellation()
    {
        _handler.On("https://img.example.com/cover.jpg", async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ScriptedHandler.Bytes(1);
        });
        using var cts = new CancellationTokenSource();

        var fetching = AndroidCoverArtClient.FetchImageAsync(_client, "https://img.example.com/cover.jpg", cts.Token);
        await _handler.WaitUntilRequestsAsync(1);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetching);
    }

    // 报不出长度的流（内存流本来报得出，这里遮掉）：响应里没有 Content-Length
    private sealed class UnknownLengthStream(int length)
        : MemoryStream(Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray())
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    // 记下有没有人读过
    private sealed class ProbeStream : MemoryStream
    {
        public bool WasRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            WasRead = true;
            return base.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
