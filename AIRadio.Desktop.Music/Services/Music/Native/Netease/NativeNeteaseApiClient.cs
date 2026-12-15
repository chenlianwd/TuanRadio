using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Contracts;

namespace AIRadio.NativeProviders.Netease;

/// <summary>
/// Pure C# implementation of <see cref="INeteaseApiClient"/> talking directly to NetEase Cloud Music
/// HTTPS endpoints without requiring the local Node proxy.
/// </summary>
public sealed partial class NativeNeteaseApiClient : INeteaseApiClient
{
    private static readonly JsonWriterOptions CompactJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    private readonly HttpClient _httpClient;
    private readonly NeteaseRequestBuilder _requestBuilder;
    private readonly object _sessionGate = new();
    private readonly SemaphoreSlim _anonymousGate = new(1, 1);
    private NeteaseSessionContext _session;

    public NativeNeteaseApiClient(
        HttpClient httpClient,
        NeteaseSessionContext? session = null,
        INativeRuntime? runtime = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        var effectiveRuntime = runtime ?? SystemNativeRuntime.Shared;
        _session = session ?? NeteaseSessionContext.Create(effectiveRuntime);
        _requestBuilder = new NeteaseRequestBuilder(GetSessionSnapshot, effectiveRuntime);
    }

    public NeteaseSessionContext CurrentSession => GetSessionSnapshot();

    public async Task<NeteaseApiResponse> RegisterAnonymousAsync(CancellationToken cancellationToken = default)
    {
        var session = GetSessionSnapshot();
        var spec = _requestBuilder.BuildRegisterAnonymousRequest(session.DeviceId);
        var raw = await SendAsync(spec, cancellationToken).ConfigureAwait(false);

        var joinedCookie = string.Join(';', raw.SetCookies);
        var parsedCookies = NeteaseRequestBuilder.ParseCookieString(joinedCookie);
        if (parsedCookies.TryGetValue("MUSIC_A", out var musicA) && !string.IsNullOrEmpty(musicA))
        {
            lock (_sessionGate)
            {
                _session = _session with { AnonymousToken = musicA };
            }
        }

        var wrappedBody = InjectCookieFieldIfCode200(raw.BodyJson, joinedCookie);
        return raw with { BodyJson = wrappedBody };
    }

    public async Task<NeteaseApiResponse> SearchAsync(
        string keywords,
        int limit = 20,
        int offset = 0,
        int type = 1,
        string? cookie = null,
        CancellationToken cancellationToken = default)
    {
        var spec = _requestBuilder.BuildSearchRequest(keywords, limit, offset, type, cookie);
        return await SendAsync(spec, cancellationToken).ConfigureAwait(false);
    }

    public async Task<NeteaseApiResponse> GetSongUrlV1Async(
        string trackId,
        string level = "exhigh",
        string? cookie = null,
        CancellationToken cancellationToken = default)
    {
        var spec = _requestBuilder.BuildSongUrlV1Request(trackId, level, cookie);
        return await SendAsync(spec, cancellationToken).ConfigureAwait(false);
    }

    public async Task<NeteaseApiResponse> CreateQrKeyAsync(CancellationToken cancellationToken = default)
    {
        // 对齐桌面端 NeteaseCloudMusicApi 启动时预注册匿名会话的流程：
        // 扫码前先完成一次 /register/anonimous 获取与当前 deviceId 绑定的 MUSIC_A，
        // 避免无匿名凭证的裸 deviceId 直接申请二维码触发网易云“设备环境异常”风控。
        await EnsureAnonymousSessionAsync(cancellationToken).ConfigureAwait(false);
        var spec = _requestBuilder.BuildCreateQrKeyRequest();
        var raw = await SendAsync(spec, cancellationToken).ConfigureAwait(false);
        var wrapped = WrapQrKeyResponse(raw.BodyJson);
        return new NeteaseApiResponse(HttpStatusCode.OK, wrapped, raw.SetCookies);
    }

    private async Task EnsureAnonymousSessionAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(GetSessionSnapshot().AnonymousToken))
            return;

        await _anonymousGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrEmpty(GetSessionSnapshot().AnonymousToken))
                return;

            await RegisterAnonymousAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 匿名注册失败时不阻断后续扫码请求，交由主请求返回真实网络/上游状态。
        }
        finally
        {
            _anonymousGate.Release();
        }
    }

    public string BuildQrLoginUrl(string unikey)
        => NeteaseRequestBuilder.BuildQrLoginUrl(unikey);

    public async Task<NeteaseApiResponse> CheckQrStatusAsync(
        string unikey,
        CancellationToken cancellationToken = default)
    {
        var spec = _requestBuilder.BuildCheckQrRequest(unikey);
        var raw = await SendAsync(spec, cancellationToken).ConfigureAwait(false);
        var joinedCookie = string.Join(';', raw.SetCookies);
        var merged = InjectCookieProperty(raw.BodyJson, joinedCookie);
        return new NeteaseApiResponse(HttpStatusCode.OK, merged, raw.SetCookies);
    }

    public async Task<NeteaseApiResponse> GetLoginStatusAsync(
        string cookie,
        CancellationToken cancellationToken = default)
    {
        var spec = _requestBuilder.BuildLoginStatusRequest(cookie);
        var raw = await SendAsync(spec, cancellationToken).ConfigureAwait(false);
        var wrapped = WrapLoginStatusIfCode200(raw.BodyJson);
        return raw with { BodyJson = wrapped };
    }

    private NeteaseSessionContext GetSessionSnapshot()
    {
        lock (_sessionGate)
            return _session;
    }

    private async Task<NeteaseApiResponse> SendAsync(
        NativeHttpRequestSpec spec,
        CancellationToken cancellationToken)
    {
        using var request = spec.ToHttpRequestMessage();
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var cookies = ExtractNormalizedSetCookies(response);
        return new NeteaseApiResponse(response.StatusCode, body, cookies);
    }

    internal static IReadOnlyList<string> ExtractNormalizedSetCookies(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var raw in values)
        {
            // Mirrors NeteaseCloudMusicApi util/request.js: x.replace(/\s*Domain=[^(;|$)]+;*/, '')
            result.Add(DomainAttributeRegex().Replace(raw, string.Empty));
        }
        return result;
    }

    private static string WrapQrKeyResponse(string upstreamJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(upstreamJson);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, CompactJsonOptions))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("data");
                doc.RootElement.WriteTo(writer);
                writer.WriteNumber("code", 200);
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (JsonException)
        {
            return upstreamJson;
        }
    }

    private static string WrapLoginStatusIfCode200(string upstreamJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(upstreamJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("code", out var codeEl) ||
                codeEl.ValueKind != JsonValueKind.Number ||
                codeEl.GetInt32() != 200)
            {
                return upstreamJson;
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, CompactJsonOptions))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("data");
                doc.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (JsonException)
        {
            return upstreamJson;
        }
    }

    private static string InjectCookieFieldIfCode200(string upstreamJson, string cookie)
    {
        try
        {
            using var doc = JsonDocument.Parse(upstreamJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("code", out var codeEl) ||
                codeEl.ValueKind != JsonValueKind.Number ||
                codeEl.GetInt32() != 200)
            {
                return upstreamJson;
            }

            return InjectCookieProperty(doc.RootElement, cookie);
        }
        catch (JsonException)
        {
            return upstreamJson;
        }
    }

    private static string InjectCookieProperty(string upstreamJson, string cookie)
    {
        try
        {
            using var doc = JsonDocument.Parse(upstreamJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? InjectCookieProperty(doc.RootElement, cookie)
                : upstreamJson;
        }
        catch (JsonException)
        {
            return upstreamJson;
        }
    }

    private static string InjectCookieProperty(JsonElement root, string cookie)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, CompactJsonOptions))
        {
            writer.WriteStartObject();
            foreach (var prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, "cookie", StringComparison.Ordinal))
                    continue;
                prop.WriteTo(writer);
            }
            writer.WriteString("cookie", cookie);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    [GeneratedRegex(@"\s*Domain=[^(;|$)]+;*")]
    private static partial Regex DomainAttributeRegex();
}
