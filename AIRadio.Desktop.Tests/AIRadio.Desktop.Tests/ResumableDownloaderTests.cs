using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 断点续传下载的行为锚定：首次不带 Range、有 .part 就续传、服务端不认 Range 从头覆盖、
/// 停滞与瞬时错误自动重连、用户取消保留断点、下完后大小与 SHA256 必须与清单一致。
/// 用例改写的静态超时在 Dispose 里还原；本测试程序集禁用了并行，互不干扰。
/// </summary>
public class ResumableDownloaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
    private readonly TimeSpan _stallTimeout = ResumableDownloader.StallTimeout;
    private readonly TimeSpan _retryDelay = ResumableDownloader.RetryDelay;
    private readonly TimeSpan _progressInterval = ResumableDownloader.ProgressInterval;
    private static readonly Uri PackageUri = new("https://example.test/pkg.zip");

    public ResumableDownloaderTests()
    {
        Directory.CreateDirectory(_dir);
        ResumableDownloader.RetryDelay = TimeSpan.FromMilliseconds(10);
    }

    public void Dispose()
    {
        ResumableDownloader.StallTimeout = _stallTimeout;
        ResumableDownloader.RetryDelay = _retryDelay;
        ResumableDownloader.ProgressInterval = _progressInterval;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string PartPath => Path.Combine(_dir, "pkg.zip.part");

    private static byte[] RandomBytes(int count) => RandomNumberGenerator.GetBytes(count);

    private static string Sha256Of(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static ResumableDownloader CreateDownloader(HttpMessageHandler handler)
        => new(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });

    private static bool IsMonotonic(IEnumerable<long> values)
    {
        long? previous = null;
        foreach (var value in values)
        {
            if (previous is { } p && value < p)
                return false;
            previous = value;
        }
        return true;
    }

    /// <summary>假下载服务端：按请求序号定制响应，认 Range，能模拟发一半就断。</summary>
    private sealed class FakeHandler(byte[] data) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string? LastRangeHeader { get; private set; }
        public bool SupportRange { get; init; } = true;
        public Func<int, HttpResponseMessage?>? Respond { get; init; }
        public Func<int, int?>? TruncateAt { get; init; }

        /// <summary>按请求序号指定「发多少字节之后停滞」；返回 null 的那一次照常发完。每次都按 Range 起点切。</summary>
        public Func<int, int?>? StallAfter { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Requests++;
            LastRangeHeader = request.Headers.Range?.ToString();
            if (Respond?.Invoke(index) is { } custom)
                return Task.FromResult(custom);

            var from = 0;
            if (SupportRange && request.Headers.Range?.Ranges.FirstOrDefault()?.From is { } start)
                from = (int)start;
            var slice = data[from..];
            var stallAfter = StallAfter?.Invoke(index);
            var limit = stallAfter ?? TruncateAt?.Invoke(index);
            var sent = limit is { } l && l < slice.Length ? l : slice.Length;
            HttpContent content = stallAfter is not null
                ? new StallingContent(slice[..sent])
                : new ByteArrayContent(slice[..sent]);
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = content,
            };
            if (from > 0)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, data.Length - 1, data.Length);
            else
                content.Headers.ContentLength = slice.Length;
            return Task.FromResult(response);
        }
    }

    /// <summary>连上了却一直不回响应头的服务端。</summary>
    private sealed class SilentHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("不应到达");
        }
    }

    /// <summary>写完 prefix 之后就不再有数据的响应体，用来触发停滞看门狗。</summary>
    private sealed class StallingContent(byte[] prefix) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(prefix);
            await Task.Delay(Timeout.Infinite);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new StallingStream(prefix));
    }

    private sealed class StallingStream(byte[] prefix) : MemoryStream(prefix)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length)
                return await base.ReadAsync(buffer, cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    /// <summary>按 chunkSize 分块、每块之间停顿 delay 的响应体，用来验证速度与剩余时间的估算。</summary>
    private sealed class PacedContent(byte[] data, int chunkSize, TimeSpan chunkDelay) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var offset = 0; offset < data.Length; offset += chunkSize)
            {
                await stream.WriteAsync(data.AsMemory(offset, Math.Min(chunkSize, data.Length - offset)));
                await Task.Delay(chunkDelay);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = data.Length;
            return true;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new PacedStream(data, chunkSize, chunkDelay));
    }

    private sealed class PacedStream(byte[] data, int chunkSize, TimeSpan chunkDelay) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= Length)
                return 0;
            if (Position > 0)
                await Task.Delay(chunkDelay, cancellationToken);
            var slice = new byte[Math.Min(chunkSize, buffer.Length)];
            var read = await base.ReadAsync(slice, cancellationToken);
            slice.AsMemory(0, read).CopyTo(buffer);
            return read;
        }
    }

    [Fact]
    public async Task FreshDownload_SendsNoRange_ReportsMonotonicProgress_AndPassesVerification()
    {
        var data = RandomBytes(300_000);
        var handler = new FakeHandler(data);
        var reports = new List<DownloadProgress>();

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, reports.Add, CancellationToken.None);
        await ResumableDownloader.VerifyAsync(PartPath, data.Length, Sha256Of(data), CancellationToken.None);

        Assert.Equal(1, handler.Requests);
        Assert.Null(handler.LastRangeHeader);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
        Assert.Equal(data.Length, reports[^1].BytesReceived);
        Assert.Equal(1.0, reports[^1].Percent);
        Assert.True(IsMonotonic(reports.Select(r => r.BytesReceived)), "已下载字节数不能回落");
    }

    [Fact]
    public async Task ExistingPartialFile_IsResumedWithARangeHeader()
    {
        var data = RandomBytes(200_000);
        var handler = new FakeHandler(data);
        await File.WriteAllBytesAsync(PartPath, data[..100_000]);

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

        Assert.Equal("bytes=100000-", handler.LastRangeHeader);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
    }

    [Fact]
    public async Task ServerIgnoringRange_RestartsFromScratchInsteadOfAppending()
    {
        var data = RandomBytes(50_000);
        var handler = new FakeHandler(data) { SupportRange = false };
        await File.WriteAllBytesAsync(PartPath, RandomBytes(20_000));

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

        // 旧内容若是被追加而不是覆盖，文件会比清单长。照抄「把 200 当续传」也会被终验拦下来重下，
        // 只是多绕一圈：这里的 1 次请求把「服务端不认 Range 就从头覆盖」钉在机制上
        Assert.Equal(1, handler.Requests);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
    }

    [Fact]
    public async Task PartialFileLargerThanManifest_IsDiscardedBeforeDownloading()
    {
        var data = RandomBytes(50_000);
        var handler = new FakeHandler(data);
        await File.WriteAllBytesAsync(PartPath, RandomBytes(80_000));

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

        Assert.Null(handler.LastRangeHeader);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
    }

    [Fact]
    public async Task ServerFileSizeDiffersFromManifest_FailsImmediatelyWithoutRetry()
    {
        var handler = new FakeHandler(RandomBytes(50_000));

        // 清单写 60000 字节，服务端只有 50000：多半是清单换了版本而服务端还是旧文件
        await Assert.ThrowsAsync<ChecksumMismatchException>(
            () => CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, 60_000, null, CancellationToken.None));

        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task ServerIgnoringRange_AndSizedDifferentlyFromTheManifest_DiscardsTheStalePartial()
    {
        var handler = new FakeHandler(RandomBytes(50_000)) { SupportRange = false };
        await File.WriteAllBytesAsync(PartPath, RandomBytes(20_000));

        // 「不符即删」在这一条路径上同样要成立：带着 Range 去续、服务端却不认 Range 又给了另一个大小。
        // 留着半截文件的话，界面已经说了「已删除」它却还在
        await Assert.ThrowsAsync<ChecksumMismatchException>(
            () => CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, 60_000, null, CancellationToken.None));

        Assert.Equal(1, handler.Requests);
        Assert.False(File.Exists(PartPath));
    }

    [Fact]
    public async Task Verify_DeletesTheFileAndThrows_WhenHashDiffers()
    {
        var data = RandomBytes(10_000);
        await File.WriteAllBytesAsync(PartPath, data);

        await Assert.ThrowsAsync<ChecksumMismatchException>(
            () => ResumableDownloader.VerifyAsync(PartPath, data.Length, new string('0', 64), CancellationToken.None));

        // 坏文件留着的话，下次进来会被当成「已经下完」直接进校验
        Assert.False(File.Exists(PartPath));
    }

    [Fact]
    public async Task UserCancellation_KeepsThePartialFileAndDoesNotRetry()
    {
        var data = RandomBytes(100_000);
        var handler = new FakeHandler(data)
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StallingContent(data[..40_000]) },
        };
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, _ => cts.Cancel(), cts.Token));

        Assert.Equal(1, handler.Requests);
        Assert.Equal(40_000, new FileInfo(PartPath).Length);
    }

    [Fact]
    public async Task Stall_IsTreatedAsTransient_AndResumedFromTheLastByte()
    {
        ResumableDownloader.StallTimeout = TimeSpan.FromMilliseconds(150);
        var data = RandomBytes(100_000);
        var handler = new FakeHandler(data)
        {
            Respond = index => index == 0
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StallingContent(data[..40_000]) }
                : null,
        };

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

        Assert.Equal(2, handler.Requests);
        Assert.Equal("bytes=40000-", handler.LastRangeHeader);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
    }

    [Fact]
    public async Task RepeatedStalls_FailOnlyAfterMaxConsecutiveFailures()
    {
        ResumableDownloader.StallTimeout = TimeSpan.FromMilliseconds(80);
        var handler = new FakeHandler(RandomBytes(1))
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StallingContent([]) },
        };

        await Assert.ThrowsAsync<IOException>(
            () => CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, 10_000, null, CancellationToken.None));

        Assert.Equal(1 + ResumableDownloader.MaxConsecutiveFailures, handler.Requests);
    }

    [Fact]
    public async Task StallsThatEachMadeProgress_DoNotAddUpToAFailure()
    {
        // 每次（除最后一次）都前进一段再停滞：慢但能走的连接。
        // 停滞次数超过重试上限也必须把文件下完——「连续失败」数的是没有任何进展的尝试
        ResumableDownloader.StallTimeout = TimeSpan.FromMilliseconds(80);
        var data = RandomBytes(100_000);
        var handler = new FakeHandler(data) { StallAfter = index => index <= 3 ? 20_000 : null };

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

        Assert.Equal(5, handler.Requests);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
    }

    [Fact]
    public async Task ServerNeverSendingHeaders_IsTreatedAsAStall_AndRetried()
    {
        // 代理把连接建起来之后静默断开：响应头永远不来。调用方令牌只做兜底，防止用例自身挂死
        ResumableDownloader.StallTimeout = TimeSpan.FromMilliseconds(80);
        var handler = new SilentHandler();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAsync<IOException>(
            () => CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, 10_000, null, guard.Token));

        Assert.Equal(1 + ResumableDownloader.MaxConsecutiveFailures, handler.Requests);
        Assert.False(File.Exists(PartPath));
        // 这一次确实是看门狗到点：报的是它的秒数
        Assert.Contains($"下载停滞：{ResumableDownloader.StallTimeout.TotalSeconds:0} 秒内没有收到响应头", ex.Message);
    }

    [Fact]
    public async Task ConnectTimeout_IsRetried_AndNotReportedAsAStall()
    {
        // 没有代理的机器上连不上服务器：连接超时。HttpClient 的连接超时也表现为「调用方没取消的取消异常」，
        // 和看门狗到点是同一种异常，要按原因分开说——停滞报的是看门狗的秒数，对不上连接超时
        var handler = new FakeHandler(RandomBytes(1))
        {
            Respond = _ => throw new OperationCanceledException("connect timeout"),
        };

        var ex = await Assert.ThrowsAsync<IOException>(
            () => CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, 10_000, null, CancellationToken.None));

        Assert.Equal(1 + ResumableDownloader.MaxConsecutiveFailures, handler.Requests);
        Assert.Contains("连接超时", ex.Message);
        Assert.DoesNotContain("停滞", ex.Message);
    }

    [Fact]
    public async Task TransientHttpError_IsRetried()
    {
        var data = RandomBytes(50_000);
        var handler = new FakeHandler(data)
        {
            Respond = index => index == 0 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null,
        };

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

        Assert.Equal(2, handler.Requests);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
    }

    [Fact]
    public async Task ConnectionClosingEarly_IsResumed()
    {
        var data = RandomBytes(100_000);
        // 第一次响应声明完整长度却只发 30000 字节就断
        var handler = new FakeHandler(data) { TruncateAt = index => index == 0 ? 30_000 : null };

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

        Assert.Equal(2, handler.Requests);
        Assert.Equal("bytes=30000-", handler.LastRangeHeader);
        Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
    }

    [Fact]
    public async Task ProgressReports_AreThrottledToTheProgressInterval()
    {
        // 300000 字节 = 3 个满缓冲（81920）+ 1 个尾块，共 4 次读到数据
        var data = RandomBytes(300_000);
        async Task<List<DownloadProgress>> RunAsync()
        {
            File.Delete(PartPath);
            var reports = new List<DownloadProgress>();
            await CreateDownloader(new FakeHandler(data))
                .DownloadAsync(PackageUri, PartPath, data.Length, reports.Add, CancellationToken.None);
            return reports;
        }

        ResumableDownloader.ProgressInterval = TimeSpan.Zero;
        var unthrottled = await RunAsync();
        ResumableDownloader.ProgressInterval = TimeSpan.FromMinutes(10);
        var throttled = await RunAsync();

        // 不节流：每次读到数据各报一次再加收尾一次；节流：首块与收尾
        Assert.Equal(5, unthrottled.Count);
        Assert.Equal(2, throttled.Count);
        Assert.Equal(1.0, throttled[^1].Percent);
    }

    [Fact]
    public async Task Progress_CarriesSpeedAndRemainingTime_OnceEnoughDataHasArrived()
    {
        // 5 块、每块之间停 300 毫秒：滑动窗口有足够的时间跨度可以估速
        var data = RandomBytes(5 * 81_920);
        var handler = new FakeHandler(data)
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new PacedContent(data, 81_920, TimeSpan.FromMilliseconds(300)),
            },
        };
        ResumableDownloader.ProgressInterval = TimeSpan.Zero;
        var reports = new List<DownloadProgress>();

        await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, reports.Add, CancellationToken.None);

        // 下载途中（还没到头）的进度必须带速度与剩余时间；收尾那一份已经没有剩余
        var midStream = reports.Where(r => r.BytesPerSecond > 0 && r.BytesReceived < r.TotalBytes).ToList();
        Assert.NotEmpty(midStream);
        Assert.All(midStream, r => Assert.NotNull(r.Remaining));
        var last = midStream[^1];
        // 300ms 一块 80KB ≈ 270KB/s；只拦量级，不卡具体数值（下限留足余量，重载的机器上估算会偏低）
        Assert.True(last.BytesPerSecond is > 20_000 and < 2_000_000, $"速度 {last.BytesPerSecond} B/s");
        Assert.True(last.Remaining!.Value.TotalSeconds is > 0 and < 5, $"剩余 {last.Remaining}");
        Assert.Equal(1.0, reports[^1].Percent);
        Assert.Null(reports[^1].Remaining);
    }

    [Fact]
    public async Task ProgressResetsFailureCounterCompletely_EvenWhenMaxConsecutiveFailuresIsZero()
    {
        var originalMax = ResumableDownloader.MaxConsecutiveFailures;
        ResumableDownloader.MaxConsecutiveFailures = 0;
        try
        {
            var data = RandomBytes(90_000);
            var handler = new FakeHandler(data)
            {
                // 前两次各发一段就断，但每次都有真实进展：连续零进展失败次数始终为 0，不应被 MaxConsecutiveFailures=0 掐断
                TruncateAt = index => index < 2 ? 30_000 : null,
            };

            await CreateDownloader(handler).DownloadAsync(PackageUri, PartPath, data.Length, null, CancellationToken.None);

            Assert.Equal(3, handler.Requests);
            Assert.Equal(data, await File.ReadAllBytesAsync(PartPath));
        }
        finally
        {
            ResumableDownloader.MaxConsecutiveFailures = originalMax;
        }
    }
}
