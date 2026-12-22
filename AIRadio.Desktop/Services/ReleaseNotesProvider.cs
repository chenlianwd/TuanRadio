using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

public interface IReleaseNotesProvider
{
    /// <summary>按确切的桌面版本标签读取 Release 正文并提炼摘要；超时、限流、没有正文时返回 null。</summary>
    Task<ReleaseNotes?> GetAsync(string version, CancellationToken cancellationToken = default);
}

/// <summary>
/// 从本仓库对应版本的 GitHub Release 读取正文（按确切标签查询，不取 latest——安卓草稿与桌面标签共用一个仓库），
/// 再交给 <see cref="ReleaseNotesExtractor"/>（在核心库里，与安卓端共用）提炼摘要。
/// 只在用户展开已确认的新版详情时才请求，同一个目标版本在一次运行里只问一次。
/// </summary>
internal sealed class GitHubReleaseNotesProvider : IReleaseNotesProvider
{
    private readonly TimeSpan _fetchTimeout;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Task<ReleaseNotes?>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public GitHubReleaseNotesProvider(HttpClient http) : this(http, TimeSpan.FromSeconds(8))
    {
    }

    internal GitHubReleaseNotesProvider(HttpClient http, TimeSpan fetchTimeout)
    {
        _http = http;
        _fetchTimeout = fetchTimeout;
    }

    public async Task<ReleaseNotes?> GetAsync(string version, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        var key = version.Trim();
        while (true)
        {
            var fetch = _cache.GetOrAdd(key, FetchAsync);
            var notes = await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (notes != null)
                return notes;

            // 没取到就不留着，下次展开详情会再试。只移除自己等过的那一次：
            // 它可能在还没进表时就同步跑完了，也可能已被别人换成新的一次请求
            if (_cache.TryRemove(KeyValuePair.Create(key, fetch)))
                return null;
        }
    }

    private async Task<ReleaseNotes?> FetchAsync(string version)
    {
        try
        {
            return await FetchCoreAsync(version).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 取不到摘要不影响更新本身：卡片只显示版本与「查看完整更新日志」
            Log.Debug(ex, "Release notes request for v{Version} failed", version);
            return null;
        }
    }

    private async Task<ReleaseNotes?> FetchCoreAsync(string version)
    {
        using var timeout = new CancellationTokenSource(_fetchTimeout);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{AppUpdateService.ReleasesApiBaseUrl}/tags/v{Uri.EscapeDataString(version)}");
        // 单参的构造函数是「注释」而不是产品名，字符串不合法会直接抛异常；这里与检查更新用同一种写法
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TuanRadio", AppUpdateService.ResolveAssemblyVersion()));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            Log.Debug("Release notes request for v{Version} returned {Status}", version, (int)response.StatusCode);
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var body = doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("body", out var bodyElement)
                   && bodyElement.ValueKind == JsonValueKind.String
            ? bodyElement.GetString()
            : null;
        return ReleaseNotesExtractor.Extract(body);
    }
}
