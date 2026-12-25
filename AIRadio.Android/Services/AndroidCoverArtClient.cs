using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Android.Services;

/// <summary>
/// Android 端专辑封面拉取器（纯 HTTPS、无反射 JSON、大小上限 512 KB）。
/// 播客单集的节目图片按 <see cref="FetchImageAsync"/> 给的地址取；插件封面经 <see cref="AIRadio.Desktop.Services.PluginArtworkService"/> 独立拉取。
/// 任何失败或超时静默返回 null，不影响主播放链路。
/// </summary>
internal static class AndroidCoverArtClient
{
    private const int MaxCoverBytes = 512 * 1024;
    private const string BrowserUa = "Mozilla/5.0 (Linux; Android 14) TuanRadio/0.2";

    /// <summary>按地址取一张图（订阅里给播客记的节目图片）。给的是 http 时按 https 试；失败或超时返回 null。</summary>
    public static Task<byte[]?> FetchImageAsync(
        HttpClient httpClient,
        string imageUrl,
        CancellationToken cancellationToken)
        // 失败与超时在下载方法里已经兜住，这里不用再包一层
        => DownloadImageBytesAsync(httpClient, ToHttps(imageUrl), allowRedirect: true, cancellationToken);

    /// <summary>拉取受插件 MediaHost 约束的封面图：严禁降级 HTTP，严禁跟随重定向，大小封顶 512 KB。</summary>
    public static Task<byte[]?> FetchPluginImageAsync(
        HttpClient httpClient,
        Uri imageUri,
        CancellationToken cancellationToken)
    {
        if (!imageUri.IsAbsoluteUri ||
            !string.Equals(imageUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<byte[]?>(null);
        return DownloadImageBytesAsync(httpClient, imageUri.AbsoluteUri, allowRedirect: false, cancellationToken);
    }

    // 封面只走 HTTPS：订阅源给的 http 地址换成 https 再取
    private static string ToHttps(string rawUrl)
    {
        var trimmed = rawUrl.Trim();
        return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + trimmed["http://".Length..]
            : trimmed;
    }

    private static async Task<byte[]?> DownloadImageBytesAsync(
        HttpClient httpClient,
        string url,
        bool allowRedirect,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!allowRedirect)
            {
                if ((int)resp.StatusCode is >= 300 and < 400)
                    return null;
                var finalUri = resp.RequestMessage?.RequestUri;
                if (finalUri != null &&
                    (!string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(finalUri.IdnHost, uri.IdnHost, StringComparison.OrdinalIgnoreCase)))
                    return null;
            }
            if (!resp.IsSuccessStatusCode)
                return null;
            if (resp.Content.Headers.ContentLength is > MaxCoverBytes)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxCoverBytes)
                    return null;
                ms.Write(buf, 0, read);
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}
