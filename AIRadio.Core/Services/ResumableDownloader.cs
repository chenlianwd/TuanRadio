using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>一次下载进度快照。Remaining 在算不出来（速度为 0）时为空。</summary>
internal sealed record DownloadProgress(
    long BytesReceived,
    long TotalBytes,
    double Percent,
    double BytesPerSecond,
    TimeSpan? Remaining);

/// <summary>下载完成但大小或 SHA256 与固定清单不符：文件已删除，调用方应提示重新下载。</summary>
internal sealed class ChecksumMismatchException(string message) : Exception(message);

/// <summary>
/// 大文件断点续传下载，为 Ollama 便携包（1.7GB）而写。库里现有的下载都是一次性拷贝加固定超时
/// （yt-dlp 17MB、Node 30MB、Whisper 148MB），照抄到 1.7GB 上在慢速网络必然失败。
/// 要点：Range 续传、无总超时、停滞看门狗、自动重连、进度节流、下载完成后 SHA256 终验。
/// 传入的 HttpClient 必须把 Timeout 设为无限——总时长由停滞看门狗约束，而不是一个到点就作废的定时器。
/// </summary>
internal sealed class ResumableDownloader(HttpClient http)
{
    // internal 非只读：单测缩短它们来覆盖停滞、重试与进度节流分支
    internal static TimeSpan StallTimeout = TimeSpan.FromSeconds(90);
    internal static int MaxConsecutiveFailures = 3;
    internal static TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    internal static TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private const int BufferSize = 81920;

    /// <summary>
    /// 把 uri 下载到 partPath。中断（断网、停滞）时自动续传，连续失败到上限才抛出；
    /// 用户取消时原样抛出取消异常并保留已下载的部分，下次从断点继续。
    /// 只负责下载，不校验内容：调用方在下完后调 <see cref="VerifyAsync"/>，好让界面能显示「正在校验」。
    /// </summary>
    public async Task DownloadAsync(
        Uri uri,
        string partPath,
        long expectedSize,
        Action<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        var failures = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resumeFrom = GetResumableLength(partPath, expectedSize);
            if (resumeFrom == expectedSize)
                break;

            try
            {
                await DownloadSegmentAsync(uri, partPath, resumeFrom, expectedSize, progress, cancellationToken);
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // 断连、停滞超时、连接超时（HttpClient 的连接超时表现为没被调用方取消的取消异常）：接着续传。
                // ChecksumMismatchException 不在此列：清单都对不上，续传没有意义
                // 这一轮拿到了新数据就不算「连续」失败：慢但能走的连接停滞再多次也该接着走，
                // 不能累计到上限被掐断（1.7GB 在差网络上下一小时，停滞几次很常见）
                if (GetResumableLength(partPath, expectedSize) > resumeFrom)
                    failures = 0;
                else
                    failures++;
                if (failures > MaxConsecutiveFailures)
                    throw;
                await Task.Delay(RetryDelay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// 校验 partPath 的大小与 SHA256。不符时删除文件并抛出 <see cref="ChecksumMismatchException"/>——
    /// 坏文件不能留，否则下次进来会被当成「已经下完」直接进校验。
    /// </summary>
    public static async Task VerifyAsync(
        string partPath, long expectedSize, string expectedSha256, CancellationToken cancellationToken)
    {
        string actual;
        long length;
        using (var stream = new FileStream(
                   partPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                   BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            length = stream.Length;
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        }

        if (length == expectedSize &&
            string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            return;

        try { File.Delete(partPath); } catch (IOException) { }
        throw new ChecksumMismatchException($"SHA256 不符：期望 {expectedSha256}，实际 {actual}");
    }

    private static long GetResumableLength(string partPath, long expectedSize)
    {
        try
        {
            var info = new FileInfo(partPath);
            if (!info.Exists)
                return 0;
            // 比清单还大：多半是换版本前下了一半的旧文件，接着追加只会拼出坏包
            if (info.Length > expectedSize)
            {
                info.Delete();
                return 0;
            }
            return info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private async Task DownloadSegmentAsync(
        Uri uri,
        string partPath,
        long resumeFrom,
        long expectedSize,
        Action<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (resumeFrom > 0)
            request.Headers.Range = new RangeHeaderValue(resumeFrom, null);

        using var response = await SendAwaitingHeadersAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} while downloading {uri.GetLeftPart(UriPartial.Path)}");

        // 服务端不认 Range 时回 200 而不是 206：从头覆盖，不能接着往旧内容后面追加
        var resumed = resumeFrom > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        var start = resumed ? resumeFrom : 0;
        if (!resumed && response.Content.Headers.ContentLength is { } declared && declared != expectedSize)
        {
            // 契约是「不符即删」：留下的半截文件下次会接着续，拼出来的是另一个包
            try { File.Delete(partPath); } catch (IOException) { }
            throw new ChecksumMismatchException($"包大小与清单不符：清单 {expectedSize}，服务端 {declared}");
        }

        await using var output = new FileStream(
            partPath,
            start == 0 ? FileMode.Create : FileMode.Append,
            FileAccess.Write,
            FileShare.None,
            BufferSize,
            FileOptions.Asynchronous);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);

        var buffer = new byte[BufferSize];
        // 速度取最近 5 秒的滑动窗口；首样本取段起点，窗口太短时也有值可用
        var samples = new Queue<(long At, long Bytes)>();
        var startedAt = Stopwatch.GetTimestamp();
        samples.Enqueue((startedAt, start));
        var lastReportAt = 0L;
        long received = start;
        var total = resumed ? expectedSize : response.Content.Headers.ContentLength ?? expectedSize;
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        while (true)
        {
            // 每读到一段就重置看门狗；到点触发的是这个链接令牌，调用方的令牌没被取消
            stallCts.CancelAfter(StallTimeout);
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, stallCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 以下几句原因都会显示在向导里，随界面语言
                throw new IOException(AppLanguage.T(
                    $"下载停滞：{StallTimeout.TotalSeconds:0} 秒没有收到数据",
                    $"The download stalled: no data arrived for {StallTimeout.TotalSeconds:0} seconds"));
            }

            if (read == 0)
                break;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            received += read;

            var now = Stopwatch.GetTimestamp();
            samples.Enqueue((now, received));
            while (samples.Count > 2 && ElapsedSeconds(samples.Peek().At, now) > 5)
                samples.Dequeue();
            if (lastReportAt == 0 || ElapsedSeconds(lastReportAt, now) >= ProgressInterval.TotalSeconds)
            {
                lastReportAt = now;
                progress?.Invoke(BuildProgress(received, total, samples, now));
            }
        }

        await output.FlushAsync(cancellationToken);

        if (received != expectedSize)
            throw new HttpRequestException(AppLanguage.T(
                $"连接提前中断：{received}/{expectedSize} 字节",
                $"The connection closed early: {received} of {expectedSize} bytes received"));
        progress?.Invoke(BuildProgress(received, expectedSize, samples, Stopwatch.GetTimestamp()));
    }

    /// <summary>
    /// 发请求并等响应头，同样受停滞看门狗约束：HttpClient 的超时是无限的，连接超时只管握手——
    /// 代理把连接建起来之后静默断开（不回包也不关连接）时，没有这一道就会一直等下去。
    /// </summary>
    private async Task<HttpResponseMessage> SendAwaitingHeadersAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stallCts.CancelAfter(StallTimeout);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stallCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 到点的可能是看门狗（连上了却等不到响应头），也可能是 HttpClient 自己的连接超时。
            // 分开说：没有代理的机器上连不上服务器属于后一种，报成「停滞了 N 秒」会对不上
            throw new IOException(stallCts.IsCancellationRequested
                ? AppLanguage.T(
                    $"下载停滞：{StallTimeout.TotalSeconds:0} 秒内没有收到响应头",
                    $"The download stalled: no response within {StallTimeout.TotalSeconds:0} seconds")
                : AppLanguage.T("连接超时：服务器没有在限定时间内应答", "Connection timed out: the server did not answer in time"));
        }
    }

    private static DownloadProgress BuildProgress(
        long received, long total, Queue<(long At, long Bytes)> samples, long now)
    {
        var speed = 0.0;
        if (samples.Count >= 2)
        {
            var seconds = ElapsedSeconds(samples.Peek().At, now);
            if (seconds > 0.2)
                speed = (received - samples.Peek().Bytes) / seconds;
        }

        TimeSpan? remaining = speed > 0 && total > received
            ? TimeSpan.FromSeconds((total - received) / speed)
            : null;
        var percent = total > 0 ? Math.Clamp((double)received / total, 0, 1) : 0;
        return new DownloadProgress(received, total, percent, speed, remaining);
    }

    private static double ElapsedSeconds(long from, long to) => (double)(to - from) / Stopwatch.Frequency;
}
