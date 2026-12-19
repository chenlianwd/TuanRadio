using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Contracts;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 酷狗音乐：经本地 KuGouMusicApi 代理（server-kugou 目录，37251 端口）。
/// 酷狗的搜索与播放接口均已强制登录态（token+userid+dfid），
/// 未登录时本源直接报业务异常，登录后由设置页扫码写入 MusicAccountStore。
/// </summary>
public class KugouMusicService : IMusicSearchService
{
    private const string ProxyBase = "http://127.0.0.1:37251";
    // 无 token 入口（两参重载固定 CancellationToken.None）下退避累计不可中断：
    // 上限压到 5 次（累计约 7.5s），避免本地代理未启动时串行烧完 22.5s
    private const int MaxTransientRetries = 5;
    private static readonly TimeSpan CredentialRefreshFailureCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AuthRefreshCooldown = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _credentialGate = new(1, 1);
    private long _credentialRefreshNotBeforeMs;
    private long _authRefreshNotBeforeMs;
    private readonly HttpClient? _httpClient;
    private readonly IKugouApiClient? _nativeClient;
    private readonly StreamTransportPolicy? _streamPolicy;
    private readonly MusicAccountStore? _accounts;
    private readonly KugouAccountService _accountService;
    private readonly KugouVerificationService? _verification;

    public string Name => "酷狗音乐";

    public KugouMusicService(HttpClient httpClient, MusicAccountStore? accounts = null,
        KugouVerificationService? verification = null)
    {
        _httpClient = httpClient;
        _accounts = accounts;
        _verification = verification;
        _accountService = new KugouAccountService(httpClient, ProxyBase);
        if (_accounts != null)
            _accounts.KugouCredentialChanged += OnKugouCredentialChanged;
    }

    public KugouMusicService(
        IKugouApiClient nativeClient,
        MusicAccountStore? accounts = null,
        KugouVerificationService? verification = null,
        StreamTransportPolicy? streamPolicy = null)
    {
        _nativeClient = nativeClient ?? throw new ArgumentNullException(nameof(nativeClient));
        _accounts = accounts;
        _verification = verification;
        _streamPolicy = streamPolicy;
        _accountService = new KugouAccountService(_nativeClient);
        if (_accounts != null)
            _accounts.KugouCredentialChanged += OnKugouCredentialChanged;
    }

    private void OnKugouCredentialChanged(object? sender, EventArgs e)
    {
        // 扫码、退出或手动刷新都代表一次新的账号意图，旧会话的退避不能继续阻挡它。
        Volatile.Write(ref _credentialRefreshNotBeforeMs, 0);
        Volatile.Write(ref _authRefreshNotBeforeMs, 0);
    }

    public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
        => SearchAsync(keyword, limit, CancellationToken.None);

    public async Task<List<OnlineTrack>> SearchAsync(
        string keyword,
        int limit,
        CancellationToken cancellationToken)
    {
        var cookie = _accounts?.KugouCookie;
        if (string.IsNullOrEmpty(cookie))
        {
            // 播放接口同样要求登录，未登录时搜索结果必然不可播，直接透传原因避免误导
            throw new MusicSourceBusinessException(AppLanguage.T(
                "酷狗未登录，请在设置的音源账号中扫码登录",
                "Kugou is not signed in. Scan the QR code under Music accounts in Settings."),
                MusicSourceFailureKind.NotSignedIn);
        }

        try
        {
            cookie = await EnsureCredentialAsync(cookie, cancellationToken);
            HttpStatusCode httpStatusCode;
            string body;
            if (_nativeClient != null)
            {
                var nativeRes = await SendNativeWithTransientRetryAsync(
                    () => _nativeClient.SearchAsync(keyword, page: 1, pageSize: limit, cookie: cookie, cancellationToken: cancellationToken),
                    cancellationToken);
                httpStatusCode = nativeRes.StatusCode;
                body = nativeRes.BodyJson;
            }
            else
            {
                var url = $"{ProxyBase}/search?keywords={Uri.EscapeDataString(keyword)}&pagesize={limit}";
                using var response = await SendWithTransientRetryAsync(
                    () => BuildRequest(url, cookie), cancellationToken);
                httpStatusCode = response.StatusCode;
                body = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var status = TryGetInt32(root, "status") ?? -1;

            // HTTP 失败属于传输故障，即使响应体碰巧带有业务字段，也必须交给聚合层熔断。
            if (!IsSuccessStatusCode(httpStatusCode))
                EnsureSuccessStatusCode(httpStatusCode);

            if (status != 1)
            {
                var errorCode = TryGetInt32(root, "error_code", "code") ?? -1;
                var error = GetFlexibleText(root, "error", "error_msg", "message", "msg");
                var safeError = SensitiveDataSanitizer.Sanitize(error) ?? error;
                throw new MusicSourceBusinessException(AppLanguage.T(
                    $"酷狗接口业务状态异常(status={status},error={errorCode})：{safeError ?? "未知错误"}，登录态或本地代理可能失效",
                    $"Kugou returned an unexpected status (status={status}, error={errorCode}): {safeError ?? "unknown error"}; the sign-in or local proxy may be invalid"),
                    // 20028 是风控滑块验证（对应 KugouVerificationService 的挑战分类），其余按登录态/代理失效归类
                    errorCode == 20028 ? MusicSourceFailureKind.RiskControl : MusicSourceFailureKind.AuthExpired);
            }

            var tracks = new List<OnlineTrack>();
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                // v3 移动端形状为 data.info[]（小写字段），v2 网页形状为 data.lists[]（大写字段）
                JsonElement list = default;
                var hasList = false;
                if (data.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Array)
                {
                    list = info;
                    hasList = true;
                }
                else if (data.TryGetProperty("lists", out var lists) && lists.ValueKind == JsonValueKind.Array)
                {
                    list = lists;
                    hasList = true;
                }

                if (hasList)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        try
                        {
                            var track = ParseTrack(item);
                            if (track != null)
                                tracks.Add(track);
                        }
                        catch (Exception ex)
                        {
                            Log.Debug(ex, "Skipped malformed Kugou search item");
                        }
                    }
                }
            }

            return tracks;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not MusicSourceBusinessException)
        {
            Log.Warning(ex, "Kugou search failed");
            // 传输/协议故障必须交给聚合层计入熔断；返回空集合会被误记为成功。
            throw;
        }
    }

    public Task<string?> GetPlayUrlAsync(string trackId)
        => GetPlayUrlAsync(trackId, CancellationToken.None);

    public Task<string?> GetPlayUrlAsync(string trackId, CancellationToken cancellationToken)
        => GetPlayUrlCoreAsync(
            trackId,
            providerMetadata: null,
            attemptAuth: true,
            attemptLegacy: true,
            cancellationToken);

    public async Task<string?> GetPlayUrlAsync(OnlineTrack track, CancellationToken cancellationToken)
    {
        var hashes = new[]
            {
                StripSourcePrefix(track.Id),
                GetMetadata(track.ProviderMetadata, "hash_std"),
                GetMetadata(track.ProviderMetadata, "hash_128")
            }
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // 所有稳定 hash 先走当前 Auth 主链；只有整组失败后，才允许主 hash 进入一次旧接口。
        foreach (var hash in hashes)
        {
            var playUrl = await GetPlayUrlCoreAsync(
                hash!,
                track.ProviderMetadata,
                attemptAuth: true,
                attemptLegacy: false,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(playUrl))
                return playUrl;
        }

        return hashes.Length == 0
            ? null
            : await GetPlayUrlCoreAsync(
                hashes[0]!,
                track.ProviderMetadata,
                attemptAuth: false,
                attemptLegacy: true,
                cancellationToken);
    }

    private async Task<string?> GetPlayUrlCoreAsync(
        string trackId,
        IReadOnlyDictionary<string, string>? providerMetadata,
        bool attemptAuth,
        bool attemptLegacy,
        CancellationToken cancellationToken)
    {
        var hash = StripSourcePrefix(trackId);
        var storedCookie = _accounts?.KugouCookie;
        if (string.IsNullOrEmpty(storedCookie))
        {
            Log.Information("Kugou play url skipped: not logged in ({Hash})", hash);
            return null;
        }

        try
        {
            var cookie = await EnsureCredentialAsync(storedCookie, cancellationToken);

            if (attemptAuth)
            {
                var authResult = await TryAuthRouteAsync(hash, providerMetadata, cookie, cancellationToken);
                if (!string.IsNullOrWhiteSpace(authResult.Url))
                    return authResult.Url;

                if (authResult.AuthExpired)
                {
                    var refreshed = await TryRefreshExpiredAuthAsync(cookie, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(refreshed))
                    {
                        cookie = refreshed;
                        authResult = await TryAuthRouteAsync(hash, providerMetadata, cookie, cancellationToken);
                        if (!string.IsNullOrWhiteSpace(authResult.Url))
                            return authResult.Url;
                    }
                }
            }

            if (attemptLegacy)
            {
                if (_nativeClient != null)
                {
                    var albumId = ParsePositiveInt64(GetMetadata(providerMetadata, "album_id"));
                    var albumAudioId = ParsePositiveInt64(GetMetadata(providerMetadata, "album_audio_id"));
                    return (await TryGetPlayUrlNativeAsync(
                        () => _nativeClient.GetSongUrlAsync(hash, "128", albumId, albumAudioId, cookie, cancellationToken),
                        hash,
                        "legacy",
                        cancellationToken)).Url;
                }

                var legacyUrl = BuildPlayUrl(hash, providerMetadata, useAuth: false);
                return (await TryGetPlayUrlAsync(legacyUrl, cookie, hash, "legacy", cancellationToken)).Url;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Kugou get play url failed for {Hash}", hash);
            // null 仅表示正常业务下无可播地址，异常则交给聚合层计入音源健康状态。
            throw;
        }
    }

    private readonly record struct PlayUrlAttemptResult(string? Url, bool AuthExpired);

    private async Task<PlayUrlAttemptResult> TryAuthRouteAsync(
        string hash,
        IReadOnlyDictionary<string, string>? providerMetadata,
        string cookie,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_nativeClient != null)
            {
                var albumId = ParsePositiveInt64(GetMetadata(providerMetadata, "album_id"));
                var albumAudioId = ParsePositiveInt64(GetMetadata(providerMetadata, "album_audio_id"));
                return await TryGetPlayUrlNativeAsync(
                    () => _nativeClient.GetSongUrlAuthMergeAsync(hash, "128", albumId, albumAudioId, cookie, cancellationToken),
                    hash,
                    "auth",
                    cancellationToken);
            }

            var authUrl = BuildPlayUrl(hash, providerMetadata, useAuth: true);
            return await TryGetPlayUrlAsync(authUrl, cookie, hash, "auth", cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            // 授权这一步只是新链路的入口：上游偶发的 403、5xx（多半回的是 HTML 错误页，连 JSON 都解析不了）、
            // 请求超时，都不代表旧接口也取不到。记一笔后当作这条路没走通，由调用方照旧去试旧接口；旧接口也失败时异常照常往上抛。
            // 调用方自己取消的照常往上抛，不算超时
            if (ex is JsonException)
                Log.Information("Kugou auth route returned a non-JSON body for {Hash}", hash);
            else if (ex is HttpRequestException http)
                Log.Information("Kugou auth route unavailable for {Hash}: {Status}", hash, http.StatusCode);
            else
                Log.Information("Kugou auth route timed out for {Hash}", hash);
            return new PlayUrlAttemptResult(null, false);
        }
    }

    private async Task<PlayUrlAttemptResult> TryGetPlayUrlAsync(
        string url,
        string cookie,
        string hash,
        string route,
        CancellationToken cancellationToken)
    {
        using var response = await SendWithTransientRetryAsync(
            () => BuildRequest(url, cookie), cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return ProcessPlayUrlResponse(response.StatusCode, body, headerSsaCode: null, hash, route);
    }

    private async Task<PlayUrlAttemptResult> TryGetPlayUrlNativeAsync(
        Func<Task<KugouApiResponse>> call,
        string hash,
        string route,
        CancellationToken cancellationToken)
    {
        var response = await SendNativeWithTransientRetryAsync(call, cancellationToken);
        return ProcessPlayUrlResponse(response.StatusCode, response.BodyJson, response.SsaCode, hash, route);
    }

    private PlayUrlAttemptResult ProcessPlayUrlResponse(
        HttpStatusCode httpStatusCode,
        string body,
        string? headerSsaCode,
        string hash,
        string route)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var status = TryGetInt32(root, "status") ?? -1;
        var errorCode = TryGetInt32(root, "error_code", "errcode", "code");
        var error = GetFlexibleText(root, "error", "error_msg", "message", "msg");

        var shape = KugouVerificationService.ClassifyPlayUrlResponse(
            root, out var challengeEventId, out _);
        if (challengeEventId == null && !string.IsNullOrWhiteSpace(headerSsaCode))
        {
            challengeEventId = headerSsaCode;
            shape = KugouVerificationService.KugouPlayUrlShape.Challenge;
        }
        if (shape == KugouVerificationService.KugouPlayUrlShape.Challenge)
        {
            if (challengeEventId == null)
                Log.Information(
                    "Kugou {Route} play URL suspected risk-control challenge for {Hash}: errcode={Errcode} error={Error}",
                    route, hash, errorCode ?? -1, SensitiveDataSanitizer.Sanitize(error) ?? error);
            _verification?.RecordChallenge(new KugouChallenge(challengeEventId, hash));
        }

        if (!IsSuccessStatusCode(httpStatusCode))
            EnsureSuccessStatusCode(httpStatusCode);

        if (status != 1)
        {
            var dataText = root.TryGetProperty("data", out var errData) && errData.ValueKind == JsonValueKind.String
                ? errData.GetString()
                : null;
            var displayError = error ?? dataText;
            Log.Information(
                "Kugou {Route} play URL rejected for {Hash}: http={HttpStatus} status={Status} errorCode={ErrorCode} error={Error} data={Data}",
                route,
                hash,
                (int)httpStatusCode,
                status,
                errorCode ?? -1,
                SensitiveDataSanitizer.Sanitize(displayError) ?? displayError,
                DescribeData(root));
            var authExpired = string.Equals(route, "auth", StringComparison.Ordinal) &&
                (errorCode == 35007 ||
                 (!string.IsNullOrEmpty(dataText) && dataText.Contains("authorization expired", StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrEmpty(error) &&
                  (error.Contains("authorization expired", StringComparison.OrdinalIgnoreCase) ||
                   error.Contains("获取 auth 和 open_time 失败", StringComparison.Ordinal))));
            return new PlayUrlAttemptResult(null, authExpired);
        }

        if (root.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    var playUrl = ExtractPlayUrl(item, _streamPolicy);
                    if (playUrl != null)
                        return new PlayUrlAttemptResult(playUrl, false);
                }
            }
            else if (data.ValueKind == JsonValueKind.Object)
            {
                var playUrl = ExtractPlayUrl(data, _streamPolicy);
                if (playUrl != null)
                    return new PlayUrlAttemptResult(playUrl, false);
            }
        }

        // Auth 链（/tracker/v5/url）成功时把直链放在根级 url[]/backupUrl[]，没有 data 包装。
        var rootPlayUrl = ExtractPlayUrl(root, _streamPolicy);
        if (rootPlayUrl != null)
            return new PlayUrlAttemptResult(rootPlayUrl, false);

        Log.Information("Kugou {Route} play URL response contains no usable URL for {Hash}: data={Data}",
            route, hash, DescribeData(root));
        return new PlayUrlAttemptResult(null, false);
    }

    private static string BuildPlayUrl(
        string hash,
        IReadOnlyDictionary<string, string>? providerMetadata,
        bool useAuth)
    {
        var route = useAuth ? "/song/url/auth/merge" : "/song/url";
        var url = $"{ProxyBase}{route}?hash={Uri.EscapeDataString(hash)}" +
                  $"&quality=128&timestamp={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        url = AppendPositiveNumber(url, "album_id", GetMetadata(providerMetadata, "album_id"));
        url = AppendPositiveNumber(url, "album_audio_id", GetMetadata(providerMetadata, "album_audio_id"));
        return url;
    }

    private static string AppendPositiveNumber(string url, string name, string? value)
        => long.TryParse(value, out var number) && number > 0
            ? $"{url}&{name}={number}"
            : url;

    private static string? GetMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string key)
        => metadata != null && metadata.TryGetValue(key, out var value)
            ? value
            : null;

    private static string StripSourcePrefix(string trackId)
    {
        var separator = trackId.IndexOf(':');
        return separator >= 0 ? trackId[(separator + 1)..] : trackId;
    }

    /// <summary>
    /// 酷狗登录态不进 URL：代理 server.js 会把 Authorization 头按 cookie 解析合并，
    /// Cookie 走 header 可避免进入日志、URL 缓存键与诊断输出。
    /// </summary>
    private static HttpRequestMessage BuildRequest(string url, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", cookie);
        return request;
    }

    private async Task<string> EnsureCredentialAsync(
        string storedCookie,
        CancellationToken cancellationToken)
    {
        var needsFullSession = ShouldRefreshCompleteSession(storedCookie);
        if ((!needsFullSession && KugouCookieCodec.HasUsableDfid(storedCookie)) || _accounts == null)
            return storedCookie;

        await _credentialGate.WaitAsync(cancellationToken);
        try
        {
            // 可能已有另一个播放请求完成了补齐。
            var baseline = _accounts.KugouCookie;
            var current = baseline ?? storedCookie;
            needsFullSession = ShouldRefreshCompleteSession(current);
            if (!needsFullSession && KugouCookieCodec.HasUsableDfid(current))
                return current;

            var enriched = _accounts.IsLoaded
                ? await _accountService.RefreshCredentialAsync(current, cancellationToken: cancellationToken)
                : await _accountService.EnsureDfidCookieAsync(current, cancellationToken);
            if (string.IsNullOrWhiteSpace(enriched))
            {
                DeferCompleteSessionRefresh();
                return current;
            }

            if (_accounts.IsLoaded &&
                (KugouCookieCodec.NeedsSessionRefresh(enriched) ||
                 string.IsNullOrWhiteSpace(KugouCookieCodec.Get(enriched, "auth"))))
            {
                DeferCompleteSessionRefresh();
            }
            else
            {
                Volatile.Write(ref _credentialRefreshNotBeforeMs, 0);
            }

            // 网络补齐期间用户可能重新扫码登录：store 值一旦变化就不再回写旧 token+dfid，
            // 否则会把刚写入的新登录态整个覆盖掉。
            var latest = _accounts.KugouCookie;
            if (!string.Equals(latest, baseline, StringComparison.Ordinal))
            {
                Log.Information("Kugou credential changed during session enrichment; keeping the newer stored value");
                return latest ?? current;
            }

            try
            {
                await _accounts.SetKugouCookieAsync(enriched);
            }
            catch (Exception ex)
            {
                // 播放不应因凭据持久化失败而被阻断；本次请求仍使用已补齐的 Cookie。
                Log.Warning(ex, "Failed to persist refreshed Kugou session credential");
            }

            return enriched;
        }
        finally
        {
            _credentialGate.Release();
        }
    }

    private bool ShouldRefreshCompleteSession(string cookie)
        => _accounts?.IsLoaded == true &&
           Environment.TickCount64 >= Volatile.Read(ref _credentialRefreshNotBeforeMs) &&
           (KugouCookieCodec.NeedsSessionRefresh(cookie) ||
            string.IsNullOrWhiteSpace(KugouCookieCodec.Get(cookie, "auth")));

    private async Task<string?> TryRefreshExpiredAuthAsync(
        string failedCookie,
        CancellationToken cancellationToken)
    {
        if (_accounts == null)
            return null;

        await _credentialGate.WaitAsync(cancellationToken);
        try
        {
            var baseline = _accounts.KugouCookie;
            var current = baseline ?? failedCookie;
            if (string.IsNullOrWhiteSpace(current))
                return null;

            var failedAuth = KugouCookieCodec.Get(failedCookie, "auth");
            var currentAuth = KugouCookieCodec.Get(current, "auth");
            if (!string.IsNullOrWhiteSpace(currentAuth) &&
                !string.Equals(currentAuth, failedAuth, StringComparison.Ordinal))
            {
                return current;
            }

            var nowMs = Environment.TickCount64;
            if (nowMs < Volatile.Read(ref _authRefreshNotBeforeMs))
                return null;

            var cooldownUntil = nowMs + (long)AuthRefreshCooldown.TotalMilliseconds;
            Volatile.Write(ref _authRefreshNotBeforeMs, cooldownUntil);

            var refreshed = await _accountService.RefreshCredentialAsync(
                current,
                forceDeviceRegistration: false,
                forceSessionRefresh: true,
                cancellationToken);
            if (string.IsNullOrWhiteSpace(refreshed))
                return null;

            var refreshedAuth = KugouCookieCodec.Get(refreshed, "auth");
            if (string.IsNullOrWhiteSpace(refreshedAuth) ||
                string.Equals(refreshedAuth, failedAuth, StringComparison.Ordinal))
            {
                return null;
            }

            var latest = _accounts.KugouCookie;
            if (!string.Equals(latest, baseline, StringComparison.Ordinal))
            {
                Log.Information("Kugou credential changed during expired-auth refresh; keeping the newer stored value");
                return latest;
            }

            try
            {
                await _accounts.SetKugouCookieAsync(refreshed);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to persist refreshed Kugou auth credential");
            }

            // 自身保存触发的 KugouCredentialChanged 会清零冷却；回填短冷却，防止上游异常时连续重试风暴。
            Volatile.Write(ref _authRefreshNotBeforeMs, cooldownUntil);
            Log.Information("Kugou expired auth refreshed; retrying play URL");
            return refreshed;
        }
        finally
        {
            _credentialGate.Release();
        }
    }

    private void DeferCompleteSessionRefresh()
        => Volatile.Write(
            ref _credentialRefreshNotBeforeMs,
            Environment.TickCount64 + (long)CredentialRefreshFailureCooldown.TotalMilliseconds);

    private static long ParsePositiveInt64(string? value)
        => long.TryParse(value, out var number) && number > 0 ? number : 0;

    private static bool IsSuccessStatusCode(HttpStatusCode statusCode)
        => (int)statusCode is >= 200 and < 300;

    private static void EnsureSuccessStatusCode(HttpStatusCode statusCode)
    {
        if (!IsSuccessStatusCode(statusCode))
            throw new HttpRequestException($"Kugou HTTP status {(int)statusCode}", inner: null, statusCode);
    }

    private async Task<KugouApiResponse> SendNativeWithTransientRetryAsync(
        Func<Task<KugouApiResponse>> call,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call().ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (
                attempt < MaxTransientRetries &&
                ex.StatusCode == null)
            {
                // 网络抖动时有限重试
            }

            await Task.Delay(GetRetryDelay(attempt), cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendWithTransientRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = requestFactory();
                return await _httpClient!.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex) when (
                attempt < MaxTransientRetries &&
                ex.StatusCode == null)
            {
                // 本地 Node 代理启动期间可能暂时拒绝连接；等待后重建请求。
            }

            await Task.Delay(GetRetryDelay(attempt), cancellationToken);
        }
    }

    private static TimeSpan GetRetryDelay(int attempt)
        => TimeSpan.FromMilliseconds(Math.Min(3000, 500 * (attempt + 1)));

    private static int? TryGetInt32(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number))
                return number;
        }

        return null;
    }

    private static string? GetFlexibleText(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
                continue;

            if (value.ValueKind == JsonValueKind.String)
                return value.GetString();
            if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                return value.ToString();
        }

        return null;
    }

    private static string DescribeData(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data))
            return "missing";
        if (data.ValueKind == JsonValueKind.Array)
            return $"array[{data.GetArrayLength()}]";
        return data.ValueKind.ToString().ToLowerInvariant();
    }

    private static OnlineTrack? ParseTrack(JsonElement item)
    {
        string? hash = GetString(item, "FileHash", "hash");
        if (string.IsNullOrEmpty(hash))
            return null;

        // 登录态 complexsearch v3 的歌名在 OriSongName（净歌名）；
        // FileName 是"歌手 - 歌名"展示格式，作为兜底并剥掉前缀与扩展名
        var title = GetString(item, "OriSongName", "SongName", "songname")
                    ?? ParseTitleFromFileName(GetString(item, "FileName"));
        if (string.IsNullOrEmpty(title))
            return null;

        var singer = GetString(item, "SingerName", "singername") ?? "";
        var album = GetString(item, "AlbumName", "album_name") ?? "";
        var durationSec = GetInt32(item, "Duration", "duration");

        // 同步保存专辑/音频标识与备用音质哈希（对齐 KugouPlaylistService 与 PlaybackSessionStore），
        // 避免冷启恢复续播或主哈希风控时缺少 album_audio_id / hash_128 导致无法取流
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddMetadata(metadata, "album_id", GetFlexibleText(item, "AlbumID", "album_id", "albumid", "AlbumId"));
        AddMetadata(metadata, "album_audio_id", GetFlexibleText(item, "Audioid", "album_audio_id", "album_audioid", "MixSongID", "MixSongId", "mixsongid"));
        AddMetadata(metadata, "hash_std", GetString(item, "HQFileHash", "SQFileHash", "hash_std", "HashStd"));
        AddMetadata(metadata, "hash_128", GetString(item, "FileHash", "hash_128", "Hash128"));

        return new OnlineTrack
        {
            Id = "kugou:" + hash,
            Title = title,
            Artist = singer,
            Album = album,
            DurationMs = durationSec * 1000L,
            Source = "酷狗",
            ProviderMetadata = metadata
        };
    }

    private static void AddMetadata(Dictionary<string, string> target, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            target[key] = value.Trim();
    }

    private static string? ParseTitleFromFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return null;

        var name = fileName;
        var dash = name.IndexOf(" - ", StringComparison.Ordinal);
        if (dash >= 0)
            name = name[(dash + 3)..];
        var dot = name.LastIndexOf('.');
        if (dot > 0)
            name = name[..dot];
        name = name.Trim();
        return name.Length == 0 ? null : name;
    }

    private static string? GetString(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var value = el.GetString();
                if (!string.IsNullOrEmpty(value))
                    return value;
            }
        }
        return null;
    }

    private static int GetInt32(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var el) &&
                el.ValueKind == JsonValueKind.Number &&
                el.TryGetInt32(out var value))
                return value;
        }
        return 0;
    }

    internal static string? ExtractPlayUrl(JsonElement item)
        => ExtractPlayUrl(item, policy: null);

    internal static string? ExtractPlayUrl(JsonElement item, StreamTransportPolicy? policy)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;

        if (item.TryGetProperty("url", out var urlEl))
        {
            if (urlEl.ValueKind == JsonValueKind.String)
            {
                var normalized = NormalizePlayUrl(urlEl.GetString(), policy);
                if (normalized != null)
                    return normalized;
            }
            else if (urlEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var url in urlEl.EnumerateArray())
                {
                    if (url.ValueKind == JsonValueKind.String)
                    {
                        var normalized = NormalizePlayUrl(url.GetString(), policy);
                        if (normalized != null)
                            return normalized;
                    }
                }
            }
        }

        if (item.TryGetProperty("urls", out var urlsEl) && urlsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var url in urlsEl.EnumerateArray())
            {
                if (url.ValueKind == JsonValueKind.String)
                {
                    var normalized = NormalizePlayUrl(url.GetString(), policy);
                    if (normalized != null)
                        return normalized;
                }
            }
        }

        if (item.TryGetProperty("url_backup", out var backupEl) && backupEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var url in backupEl.EnumerateArray())
            {
                if (url.ValueKind == JsonValueKind.String)
                {
                    var normalized = NormalizePlayUrl(url.GetString(), policy);
                    if (normalized != null)
                        return normalized;
                }
            }
        }

        if (item.TryGetProperty("backupUrl", out var camelBackupEl) && camelBackupEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var url in camelBackupEl.EnumerateArray())
            {
                if (url.ValueKind == JsonValueKind.String)
                {
                    var normalized = NormalizePlayUrl(url.GetString(), policy);
                    if (normalized != null)
                        return normalized;
                }
            }
        }

        return null;
    }

    private static string? NormalizePlayUrl(string? candidate, StreamTransportPolicy? policy)
    {
        if (!IsHttpUrl(candidate))
            return null;
        if (policy == null)
            return candidate;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return null;

        var decision = policy.Evaluate(uri);
        if (decision.IsAllowed && decision.EffectiveUri != null)
            return decision.EffectiveUri.AbsoluteUri;

        Log.Warning("Kugou play URL rejected by transport policy: scheme={Scheme} host={Host} decision={Decision}",
            uri.Scheme, uri.Host, decision.Kind);
        return null;
    }

    private static bool IsHttpUrl(string? url)
        => url is not null &&
           (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
}
