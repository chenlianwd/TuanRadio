using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Contracts;
using Serilog;

namespace AIRadio.Desktop.Services;

public class NeteaseMusicService : IMusicSearchService
{
    private readonly HttpClient? _httpClient;
    private readonly string _baseUrl;
    private readonly MusicAccountStore? _accounts;
    private readonly INeteaseApiClient? _nativeClient;
    private readonly StreamTransportPolicy? _streamPolicy;
    private readonly SemaphoreSlim _anonymousGate = new(1, 1);
    private volatile bool _anonymousRegistered;

    public string Name => "网易云音乐";

    public NeteaseMusicService(
        HttpClient httpClient,
        MusicAccountStore? accounts = null,
        string baseUrl = "http://127.0.0.1:37250")
    {
        _httpClient = httpClient;
        _accounts = accounts;
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public NeteaseMusicService(
        MusicAccountStore? accounts,
        INeteaseApiClient nativeClient,
        StreamTransportPolicy? streamPolicy = null)
    {
        _accounts = accounts;
        _nativeClient = nativeClient ?? throw new ArgumentNullException(nameof(nativeClient));
        _streamPolicy = streamPolicy;
        _baseUrl = string.Empty;
    }

    public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
        => SearchAsync(keyword, limit, CancellationToken.None);

    public async Task<List<OnlineTrack>> SearchAsync(
        string keyword,
        int limit,
        CancellationToken cancellationToken)
    {
        try
        {
            string response;
            if (_nativeClient != null)
            {
                var userCookie = _accounts?.NeteaseCookie;
                await EnsureNativeAnonymousSessionAsync(userCookie, cancellationToken).ConfigureAwait(false);
                var nativeResponse = await _nativeClient.SearchAsync(
                    keyword,
                    limit,
                    offset: 0,
                    type: 1,
                    cookie: userCookie,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                EnsureSuccessStatusCode(nativeResponse.StatusCode);
                response = nativeResponse.BodyJson;
            }
            else
            {
                var url = $"{_baseUrl}/search?keywords={Uri.EscapeDataString(keyword)}&limit={limit}";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                // 本地代理按 URL 缓存 2 分钟，而登录态走的是请求头：登录前后同一关键词的
                // 结果集不同（VIP 可见性/排序），带 cookie 时必须绕过缓存
                if (!string.IsNullOrEmpty(_accounts?.NeteaseCookie))
                    request.Headers.TryAddWithoutValidation("x-apicache-bypass", "true");
                ApplyLoginCookie(request);
                using var searchResponse = await _httpClient!.SendAsync(request, cancellationToken);
                searchResponse.EnsureSuccessStatusCode();
                response = await searchResponse.Content.ReadAsStringAsync(cancellationToken);
            }
            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (!root.TryGetProperty("code", out var codeEl) ||
                codeEl.ValueKind != JsonValueKind.Number ||
                codeEl.GetInt32() != 200)
                throw new MusicSourceBusinessException(AppLanguage.T(
                    $"网易接口业务码异常({(codeEl.ValueKind == JsonValueKind.Number ? codeEl.GetInt32() : -1)})，本地代理或鉴权可能失效",
                    $"NetEase returned an unexpected business code ({(codeEl.ValueKind == JsonValueKind.Number ? codeEl.GetInt32() : -1)}); the local proxy or authentication may be invalid"),
                    MusicSourceFailureKind.AuthExpired);

            // result:null（JsonValueKind.Null 时 TryGetProperty 抛 InvalidOperationException）
            // 或 songs 非数组会被聚合层误判为传输故障熔断主源：与播放路径同口径做形状防御
            if (!root.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("songs", out var songs) ||
                songs.ValueKind != JsonValueKind.Array)
                return new List<OnlineTrack>();

            var tracks = new List<OnlineTrack>();

            foreach (var song in songs.EnumerateArray())
            {
                try
                {
                    // 占位艺人存空串交给 DisplayArtist 本地化：写死语言值会被持久化，
                    // 切回另一语言后白名单不认，永远显示错误语言的"Unknown/未知"
                    var artistName = string.Empty;
                    if (song.TryGetProperty("artists", out var artists) &&
                        artists.GetArrayLength() > 0 &&
                        artists[0].TryGetProperty("name", out var nameEl))
                    {
                        artistName = nameEl.GetString() ?? string.Empty;
                    }

                    var albumName = "";
                    if (song.TryGetProperty("album", out var album) &&
                        album.TryGetProperty("name", out var albumEl))
                    {
                        albumName = albumEl.GetString() ?? "";
                    }

                    tracks.Add(new OnlineTrack
                    {
                        Id = "netease:" + (song.TryGetProperty("id", out var idEl) ? idEl.GetInt64().ToString() : "0"),
                        Title = song.TryGetProperty("name", out var titleEl) ? titleEl.GetString() ?? "" : "",
                        Artist = artistName,
                        Album = albumName,
                        DurationMs = song.TryGetProperty("duration", out var durEl) ? durEl.GetInt64() : 0,
                        Source = "网易"
                    });
                }
                catch (Exception ex)
                {
                    // 非官方接口字段变类型是常态：单条畸形条目只跳过自身，不让整源结果作废
                    Log.Debug(ex, "Skipped malformed Netease search item");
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
            Log.Warning(ex, "Netease search failed");
            // 传输/协议故障必须交给聚合层计入熔断；返回空集合会被误记为成功。
            throw;
        }
    }

    public Task<string?> GetPlayUrlAsync(string trackId)
        => GetPlayUrlAsync(trackId, CancellationToken.None);

    public async Task<string?> GetPlayUrlAsync(string trackId, CancellationToken cancellationToken)
        => (await ResolvePlayInfoCoreAsync(trackId, cancellationToken).ConfigureAwait(false))?.Url;

    /// <summary>
    /// 富解析（IMusicSearchService.ResolvePlayInfoAsync 契约）：非 null 即"已解析"，
    /// Url 为空表示本次无可播地址——调用方不得再回退字符串路径（防同一 API 双重请求）。
    /// </summary>
    public Task<ResolvedPlayInfo?> ResolvePlayInfoAsync(OnlineTrack track, CancellationToken cancellationToken)
        => ResolvePlayInfoCoreAsync(track.Id, cancellationToken);

    private async Task<ResolvedPlayInfo?> ResolvePlayInfoCoreAsync(string trackId, CancellationToken cancellationToken)
    {
        try
        {
            string responseText;
            if (_nativeClient != null)
            {
                var userCookie = _accounts?.NeteaseCookie;
                await EnsureNativeAnonymousSessionAsync(userCookie, cancellationToken).ConfigureAwait(false);
                var nativeResponse = await _nativeClient.GetSongUrlV1Async(
                    trackId,
                    level: "exhigh",
                    cookie: userCookie,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                EnsureSuccessStatusCode(nativeResponse.StatusCode);
                responseText = nativeResponse.BodyJson;
            }
            else
            {
                var url = $"{_baseUrl}/song/url/v1?id={Uri.EscapeDataString(trackId)}&level=exhigh";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                // 播放地址是带签名的临时 CDN 链接，重试时不能复用本地 API 的 2 分钟缓存。
                request.Headers.TryAddWithoutValidation("x-apicache-bypass", "true");
                // 登录后带上账号 cookie：VIP 账号可解锁 fee=1 歌曲的完整播放地址
                ApplyLoginCookie(request);
                using var response = await _httpClient!.SendAsync(request, cancellationToken);
                response.EnsureSuccessStatusCode();
                responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;

            // HTTP 200 也可能是网络环境被上游拒绝。沿用已有业务失败分类，让聚合层继续换源。
            if (root.TryGetProperty("code", out var status) && status.ValueKind == JsonValueKind.Number &&
                status.TryGetInt32(out var businessCode) && businessCode == -460)
                throw new MusicSourceBusinessException(AppLanguage.T(
                    "网易云暂时限制了当前网络的播放请求，请稍后重试。",
                    "NetEase temporarily restricted playback on this network. Try again later."),
                    MusicSourceFailureKind.RiskControl);

            // 与搜索路径同口径的形状防御：code 非数字或 data 非数组（旧接口返回单对象/null）
            // 会抛 InvalidOperationException，被上游按传输故障熔断
            if (!root.TryGetProperty("code", out var codeEl) ||
                codeEl.ValueKind != JsonValueKind.Number ||
                codeEl.GetInt32() != 200)
                return new ResolvedPlayInfo(null);

            if (root.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
            {
                var first = data[0];
                if (IsTrialOrRestricted(first))
                {
                    Log.Information("Netease returned a trial-only stream for {Id}; trying another source", trackId);
                    throw new MusicSourceBusinessException(AppLanguage.T(
                        "网易云当前账号仅获得试听片段，正在尝试其他音源",
                        "NetEase returned a preview for this account; trying another source"),
                        MusicSourceFailureKind.PreviewOnly);
                }

                if (first.TryGetProperty("url", out var urlEl))
                {
                    // 与酷狗/YouTube 同口径：非 http(s) 值不得流入 LibVLC
                    var playUrl = urlEl.GetString();
                    if (!IsHttpUrl(playUrl))
                        return new ResolvedPlayInfo(null);

                    if (_streamPolicy != null)
                    {
                        if (!Uri.TryCreate(playUrl, UriKind.Absolute, out var parsedUri))
                            return new ResolvedPlayInfo(null);

                        var decision = _streamPolicy.Evaluate(parsedUri);
                        if (!decision.IsAllowed || decision.EffectiveUri == null)
                        {
                            Log.Information(
                                "Netease stream URL rejected by transport policy ({Kind}) for {Id}",
                                decision.Kind,
                                trackId);
                            return new ResolvedPlayInfo(null);
                        }

                        playUrl = decision.EffectiveUri.AbsoluteUri;
                    }

                    // type/br 是上游声明的编码与码率（bps）：仅作展示兜底，实际以 LibVLC 解析为准
                    var codec = first.TryGetProperty("type", out var typeEl) &&
                                typeEl.ValueKind == JsonValueKind.String
                        ? typeEl.GetString()?.Trim().ToUpperInvariant()
                        : null;
                    var bitrateKbps = first.TryGetProperty("br", out var brEl) &&
                                      brEl.ValueKind == JsonValueKind.Number &&
                                      brEl.TryGetInt32(out var br) && br > 0
                        ? br / 1000
                        : (int?)null;
                    if (string.IsNullOrEmpty(codec)) codec = null;
                    return new ResolvedPlayInfo(playUrl, codec, bitrateKbps);
                }
            }

            return new ResolvedPlayInfo(null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Netease get play url failed for {Id}", trackId);
            // null 仅表示正常业务下无可播地址，异常则交给聚合层计入音源健康状态。
            throw;
        }
    }

    private async Task EnsureNativeAnonymousSessionAsync(string? userCookie, CancellationToken cancellationToken)
    {
        if (_nativeClient == null || !string.IsNullOrEmpty(userCookie) || _anonymousRegistered)
            return;

        await _anonymousGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_anonymousRegistered || !string.IsNullOrEmpty(_accounts?.NeteaseCookie))
                return;

            try
            {
                var res = await _nativeClient.RegisterAnonymousAsync(cancellationToken).ConfigureAwait(false);
                if ((int)res.StatusCode is >= 200 and < 300)
                    _anonymousRegistered = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 匿名注册失败不阻断本次请求：部分接口允许无 MUSIC_A 访问，下次请求可再次尝试注册
                Log.Debug(ex, "Netease native anonymous registration failed; continuing without MUSIC_A");
            }
        }
        finally
        {
            _anonymousGate.Release();
        }
    }

    private static void EnsureSuccessStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code < 200 || code >= 300)
            throw new HttpRequestException($"Netease native HTTP status {code}", inner: null, statusCode);
    }

    private void ApplyLoginCookie(HttpRequestMessage request)
    {
        // 本地代理会解析请求头 Cookie 传给上游接口；HttpURLConnection 式 CookieContainer
        // 会因 Set-Cookie 的 Secure 标记在 http://127.0.0.1 上拒收，因此手动透传
        var cookie = _accounts?.NeteaseCookie;
        if (!string.IsNullOrEmpty(cookie))
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
    }

    private static bool IsHttpUrl(string? url)
        => url is not null &&
           (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private static bool IsTrialOrRestricted(JsonElement item)
    {
        if (item.TryGetProperty("freeTrialInfo", out var trialInfo) &&
            trialInfo.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (!item.TryGetProperty("freeTrialPrivilege", out var privilege) ||
            privilege.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return TryGetPositiveInt32(privilege, "listenType") ||
               TryGetPositiveInt32(privilege, "cannotListenReason");
    }

    private static bool TryGetPositiveInt32(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var number) &&
           number > 0;
}
