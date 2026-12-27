using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services.Music;

/// <summary>
/// Radio-Browser 开放网络电台客户端。
/// 具备官方集群多镜像故障感知、请求级自动容灾轮转与 15 分钟内存缓存；不内置硬编码第三方电台流。
/// </summary>
public sealed class RadioBrowserClient : IRadioBrowserService, IDisposable
{
    private const string UserAgent = "TuanRadio/1.0.1 (+https://github.com/chenlianwd/TuanRadio)";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(15);
    private const int MaxCacheEntries = 100;

    private static readonly string[] DefaultMirrors =
    [
        "https://de1.api.radio-browser.info",
        "https://fi1.api.radio-browser.info",
        "https://at1.api.radio-browser.info"
    ];

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly IReadOnlyList<string> _mirrors;
    public Action<string>? Diagnostic { get; init; }
    // 宿主先过滤不可播地址，避免把整页不可用的结果当作成功并缓存。
    public Func<RadioStation, bool>? StationFilter { get; init; }
    private int _mirrorIndex;
    private readonly OrderedDictionary<string, (DateTimeOffset CachedAt, IReadOnlyList<RadioStation> Stations)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public RadioBrowserClient(HttpClient? httpClient = null, IReadOnlyList<string>? mirrors = null)
    {
        _mirrors = mirrors is { Count: > 0 }
            ? mirrors.Select(m => m.TrimEnd('/')).ToArray()
            : DefaultMirrors;

        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            {
                Timeout = DefaultTimeout
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<IReadOnlyList<RadioStation>> GetStationsByCategoryAsync(
        string category,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var key = string.IsNullOrWhiteSpace(category) ? "top" : category.Trim().ToLowerInvariant();

        cancellationToken.ThrowIfCancellationRequested();
        var cacheKey = "category:" + key;
        if (!forceRefresh && GetCached(cacheKey) is { } cached)
            return cached;

        var path = MapCategoryPath(key);
        var stations = await FetchStationsWithMirrorFailoverAsync(path, cancellationToken, category: true).ConfigureAwait(false);

        if (stations != null && stations.Count > 0)
        {
            SetCache(cacheKey, stations);
            return stations;
        }

        // 所有镜像均不可达或返回空：不回退内置第三方流，返回空列表由界面引导重试或导入自定义电台
        Log.Warning("Radio-Browser mirrors unavailable for category '{Category}'; returning empty list", key);
        return Array.Empty<RadioStation>();
    }

    public async Task<IReadOnlyList<RadioStation>> SearchStationsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return await GetStationsByCategoryAsync("top", forceRefresh: false, cancellationToken).ConfigureAwait(false);

        var clean = query.Trim();
        var cacheKey = "search:" + clean.ToLowerInvariant();

        cancellationToken.ThrowIfCancellationRequested();
        if (GetCached(cacheKey) is { } cached)
            return cached;

        var path = $"/json/stations/search?name={Uri.EscapeDataString(clean)}&limit=40&order=clickcount&reverse=true&hidebroken=true";
        var stations = await FetchStationsWithMirrorFailoverAsync(path, cancellationToken).ConfigureAwait(false);

        if (stations != null && stations.Count > 0)
        {
            SetCache(cacheKey, stations);
            return stations;
        }

        // 所有镜像均不可达时返回空列表
        return Array.Empty<RadioStation>();
    }

    public async Task<string?> ResolveStationUrlAsync(
        string stationUuid,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stationUuid))
            return null;

        var cleanUuid = stationUuid.Trim();

        // 历史上硬编码的 curated-* 预置电台已随合规收口下线，不再解析硬编码直链
        if (cleanUuid.StartsWith("curated-", StringComparison.OrdinalIgnoreCase) ||
            cleanUuid.StartsWith("curated:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = $"/json/stations/byuuid?uuids={Uri.EscapeDataString(cleanUuid)}";
        var stations = await FetchStationsWithMirrorFailoverAsync(path, cancellationToken).ConfigureAwait(false);

        return stations?.FirstOrDefault()?.StreamUrl;
    }

    private static string MapCategoryPath(string category) => category switch
    {
        "chinese" => "/json/stations/bycountrycodeexact/CN?limit=40&order=clickcount&reverse=true&hidebroken=true",
        "top" => "/json/stations/topclick/40?hidebroken=true",
        _ => $"/json/stations/bytag/{Uri.EscapeDataString(category)}?limit=40&order=clickcount&reverse=true&hidebroken=true"
    };

    private async Task<IReadOnlyList<RadioStation>?> FetchStationsWithMirrorFailoverAsync(
        string relativePath,
        CancellationToken cancellationToken, bool category = false)
    {
        var first = Volatile.Read(ref _mirrorIndex);
        // 只对公开分类错峰试探，私人搜索词与单台解析仍按顺序请求。
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task<MirrorResult>>();
        var attempted = 0;
        var timedOut = false;
        while (attempted < _mirrors.Count || pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pending.Count == 0)
                StartNext();

            var response = Task.WhenAny(pending);
            if (category && attempted < _mirrors.Count)
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
                var winner = await Task.WhenAny(response, delay).ConfigureAwait(false);
                if (winner == delay)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    StartNext();
                    continue;
                }
            }
            var completed = await response.ConfigureAwait(false);
            pending.Remove(completed);
            var result = await completed.ConfigureAwait(false);
            timedOut |= result.TimedOut;
            var stations = result.Stations;
            cancellationToken.ThrowIfCancellationRequested();
            if (stations == null || (category && stations.Count == 0))
                continue;
            Volatile.Write(ref _mirrorIndex, result.Index);
            stop.Cancel();
            return stations;
        }
        // 手机冷启动 DNS 解析可能超过首轮预算。仅超时的分类请求再试一次。
        if (category && timedOut)
        {
            var retry = await FetchMirrorAsync(first, relativePath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return retry.Stations;
        }
        return null;

        void StartNext()
        {
            var index = (first + attempted++) % _mirrors.Count;
            pending.Add(FetchMirrorAsync(index, relativePath, stop.Token));
        }
    }

    private readonly record struct MirrorResult(int Index, IReadOnlyList<RadioStation>? Stations, bool TimedOut = false);

    private async Task<MirrorResult> FetchMirrorAsync(
        int index, string relativePath, CancellationToken cancellationToken)
    {
        var mirror = _mirrors[index];
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DefaultTimeout);
            var attemptToken = timeoutCts.Token;

            var uri = new Uri(mirror + relativePath);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

            using var response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                attemptToken).ConfigureAwait(false);

            if ((int)response.StatusCode is >= 300 and < 400)
                throw new HttpRequestException($"Redirect rejected for mirror {mirror}");

            response.EnsureSuccessStatusCode();

            await using var contentStream = await response.Content.ReadAsStreamAsync(attemptToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(contentStream, cancellationToken: attemptToken).ConfigureAwait(false);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Radio-Browser response root is not an array");

            var list = new List<RadioStation>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var station = ParseStationElement(item);
                if (station != null && (StationFilter == null || StationFilter(station)))
                    list.Add(station);
            }

            return new(index, list);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(index, null);
        }
        catch (Exception ex)
        {
            var reason = ex is HttpRequestException http ? http.HttpRequestError.ToString() : ex.GetType().Name;
            Diagnostic?.Invoke($"Radio directory {mirror}: {reason}");
            Log.Warning("Radio-Browser mirror {Mirror} failed: {Reason}", mirror, reason);
            return new(index, null, ex is OperationCanceledException);
        }
    }

    private IReadOnlyList<RadioStation>? GetCached(string key)
    {
        lock (_cache)
        {
            if (!_cache.TryGetValue(key, out var cached)) return null;
            if (DateTimeOffset.UtcNow - cached.CachedAt <= CacheDuration) return cached.Stations;
            _cache.Remove(key);
            return null;
        }
    }

    private void SetCache(string key, IReadOnlyList<RadioStation> stations)
    {
        lock (_cache)
        {
            // 刷新项移到末尾，按写入顺序淘汰，避免短时间内大量搜索突破容量。
            _cache.Remove(key);
            if (_cache.Count >= MaxCacheEntries)
                _cache.RemoveAt(0);
            _cache.Add(key, (DateTimeOffset.UtcNow, stations));
        }
    }

    private static RadioStation? ParseStationElement(JsonElement item)
    {
        var uuid = GetString(item, "stationuuid") ?? GetString(item, "changeuuid");
        var name = GetString(item, "name");
        var urlResolved = GetString(item, "url_resolved");
        var url = GetString(item, "url");

        if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(name))
            return null;

        // 优先使用已解析重定向直链，否则回退原始流地址
        var rawUrl = !string.IsNullOrWhiteSpace(urlResolved) ? urlResolved : url;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        rawUrl = rawUrl.Trim();
        // 协议清洗：Shoutcast icy:// 规范化为 http://
        if (rawUrl.StartsWith("icy://", StringComparison.OrdinalIgnoreCase))
            rawUrl = "http://" + rawUrl[6..];

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        if (IsBlockedStationHost(uri.Host))
        {
            return null;
        }

        // 过滤已知失效电台
        if (item.TryGetProperty("lastcheckok", out var checkEl) &&
            checkEl.TryGetInt32(out var check) && check == 0)
        {
            return null;
        }

        var bitrate = 0;
        if (item.TryGetProperty("bitrate", out var bitrateEl) && bitrateEl.TryGetInt32(out var br))
            bitrate = Math.Max(0, br);

        var votes = 0;
        if (item.TryGetProperty("votes", out var votesEl) && votesEl.TryGetInt32(out var vt))
            votes = Math.Max(0, vt);

        var clickCount = 0;
        if (item.TryGetProperty("clickcount", out var clickEl) && clickEl.TryGetInt32(out var cc))
            clickCount = Math.Max(0, cc);

        return new RadioStation
        {
            StationUuid = uuid.Trim(),
            Name = WebUtility.HtmlDecode(name).Trim(),
            StreamUrl = rawUrl,
            Tags = WebUtility.HtmlDecode(GetString(item, "tags") ?? string.Empty).Trim(),
            Country = WebUtility.HtmlDecode(GetString(item, "country") ?? string.Empty).Trim(),
            CountryCode = (GetString(item, "countrycode") ?? string.Empty).Trim(),
            Codec = (GetString(item, "codec") ?? "MP3").Trim(),
            Bitrate = bitrate,
            Votes = votes,
            ClickCount = clickCount
        };
    }

    internal static bool IsBlockedStationHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        var clean = host.Trim().TrimEnd('.');
        // SomaFM 明确禁止未经许可的第三方客户端嵌入或分发其直播流（含非商业开源项目）。
        return clean.Equals("somafm.com", StringComparison.OrdinalIgnoreCase) ||
               clean.EndsWith(".somafm.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsHttpClient)
            _http.Dispose();
    }
}
