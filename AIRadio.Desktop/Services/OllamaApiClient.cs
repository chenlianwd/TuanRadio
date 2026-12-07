using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>探测到的 Ollama 服务：原生接口的根地址与版本号。</summary>
internal sealed record OllamaServerInfo(Uri RootUrl, string Version);

/// <summary>模型拉取进度。Percent 取 0 到 1。新层出现时汇总值会回落，这里只报到目前为止的最大值。</summary>
internal sealed record OllamaPullProgress(double Percent, string Status);

/// <summary>Ollama 服务端返回的错误（拉取失败时 error 字段的原话）。</summary>
internal sealed class OllamaException(string message) : Exception(message);

internal interface IOllamaApiClient
{
    /// <summary>探测根地址上有没有 Ollama 在跑。连不上、状态码不对、响应不像 Ollama 都返回 null。</summary>
    Task<OllamaServerInfo?> ProbeAsync(Uri rootUrl, CancellationToken cancellationToken);

    Task<bool> HasModelAsync(Uri rootUrl, string model, CancellationToken cancellationToken);

    /// <summary>拉取模型；失败时抛 OllamaException，带服务端原话。progress 在下载线程上同步回调。</summary>
    Task PullAsync(Uri rootUrl, string model, Action<OllamaPullProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// 把模型加载进显存/内存（空提示词），尽力而为，任何失败都不抛。
    /// 它吃不掉「第一次真实请求」的一次性开销：实测正式模型加载完之后，第一次真正的生成还要再等几十秒，
    /// 第二次起恢复正常。试过让预热先生成一个 token，小模型上第一次请求并没有变快（0.37 秒对 0.36 秒），
    /// 所以没采用——这一段由向导的验证预算兜着。
    /// </summary>
    Task WarmUpAsync(Uri rootUrl, string model, CancellationToken cancellationToken);
}

/// <summary>
/// Ollama 原生接口（/api/*，不是大模型用的 /v1）的最小客户端。
/// 回环请求不走代理：系统代理若没把本机地址列为例外，会把发往 127.0.0.1 的请求也送进代理。
/// </summary>
internal sealed class OllamaApiClient(HttpClient http) : IOllamaApiClient
{
    // internal 非只读：单测缩短它们，避免为超时分支等待
    internal static TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(800);
    internal static TimeSpan ListTimeout = TimeSpan.FromSeconds(3);
    internal static TimeSpan WarmUpTimeout = TimeSpan.FromMinutes(3);
    internal static TimeSpan PullProgressInterval = TimeSpan.FromMilliseconds(120);

    public static HttpClient CreateLoopbackClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
        };
        // 流式拉取与首次模型加载都很久，不能让 HttpClient 的默认 100 秒超时把请求掐断
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<OllamaServerInfo?> ProbeAsync(Uri rootUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);
            using var response = await http.GetAsync(new Uri(rootUrl, "/api/version"), timeout.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            // 端口上可能是别的服务：响应体得像 Ollama 才认
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(version.GetString()))
                return null;
            return new OllamaServerInfo(rootUrl, version.GetString()!);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<bool> HasModelAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ListTimeout);
            using var response = await http.GetAsync(new Uri(rootUrl, "/api/tags"), timeout.Token);
            if (!response.IsSuccessStatusCode)
                return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("models", out var models) &&
                   models.ValueKind == JsonValueKind.Array &&
                   models.EnumerateArray().Any(item =>
                       item.ValueKind == JsonValueKind.Object &&
                       item.TryGetProperty("name", out var name) &&
                       name.ValueKind == JsonValueKind.String &&
                       string.Equals(name.GetString(), model, StringComparison.Ordinal));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task PullAsync(
        Uri rootUrl, string model, Action<OllamaPullProgress>? progress, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(rootUrl, "/api/pull"))
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { model, stream = true }), Encoding.UTF8, "application/json"),
        };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new OllamaException($"HTTP {(int)response.StatusCode} from /api/pull");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        // 每层各自报 completed/total；汇总口径是所有层的已完成之和除以总量之和
        var layers = new Dictionary<string, (long Completed, long Total)>(StringComparer.Ordinal);
        double reported = 0;
        var lastStatus = string.Empty;
        var lastReportAt = 0L;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException ex)
            {
                // 原话会显示在向导里，随界面语言
                throw new OllamaException(AppLanguage.T(
                    $"模型下载返回了无法解析的内容：{ex.Message}",
                    $"The model download returned something unreadable: {ex.Message}"));
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(error.GetString()))
                    throw new OllamaException(error.GetString()!);

                var status = root.ValueKind == JsonValueKind.Object &&
                             root.TryGetProperty("status", out var statusValue) &&
                             statusValue.ValueKind == JsonValueKind.String
                    ? statusValue.GetString() ?? string.Empty
                    : string.Empty;

                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("completed", out var completed) && completed.TryGetInt64(out var done) &&
                    root.TryGetProperty("total", out var totalValue) && totalValue.TryGetInt64(out var total) &&
                    total > 0)
                {
                    var key = root.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String
                        ? digest.GetString()!
                        : status;
                    layers[key] = (Math.Max(0, done), total);
                }

                var success = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
                var now = Stopwatch.GetTimestamp();
                if (success || status != lastStatus ||
                    lastReportAt == 0 ||
                    (double)(now - lastReportAt) / Stopwatch.Frequency >= PullProgressInterval.TotalSeconds)
                {
                    var computed = layers.Count == 0
                        ? 0
                        : (double)layers.Values.Sum(layer => layer.Completed) / layers.Values.Sum(layer => layer.Total);
                    reported = success ? 1 : Math.Max(reported, Math.Min(computed, 0.99));
                    progress?.Invoke(new OllamaPullProgress(reported, status));
                    lastStatus = status;
                    lastReportAt = now;
                }
            }
        }

        // 流正常走完就算完成：没有显式的 success 行时也把进度推到头
        if (reported < 1)
            progress?.Invoke(new OllamaPullProgress(1, "success"));
    }

    public async Task WarmUpAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(rootUrl, "/api/generate"))
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { model, prompt = string.Empty, keep_alive = OllamaRuntimePackage.KeepAlive }),
                    Encoding.UTF8, "application/json"),
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(WarmUpTimeout);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // 读到底才算加载完成：Ollama 在响应结束时才卸掉这次请求
            await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // 预热只为省掉首次回复的加载时间；失败就失败，真正用到时照样会加载
            Serilog.Log.Debug(ex, "Ollama warm-up did not complete for {Model}", model);
        }
    }
}
