using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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

namespace AIRadio.NativeProviders.Kugou;

/// <summary>
/// Pure C# implementation of <see cref="IKugouApiClient"/> communicating directly with KuGou
/// upstream endpoints, decrypting encrypted payloads (<c>login/token</c>, <c>register/dev</c>),
/// and propagating <c>ssa-code</c> risk-control challenge headers.
/// </summary>
public sealed partial class NativeKugouApiClient : IKugouApiClient
{
    private static readonly JsonWriterOptions CompactJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    private readonly HttpClient _httpClient;
    private readonly KugouRequestBuilder _requestBuilder;

    public NativeKugouApiClient(
        HttpClient httpClient,
        KugouDeviceProfile device,
        KugouApiOptions? options = null,
        INativeRuntime? runtime = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _requestBuilder = new KugouRequestBuilder(device, options, runtime);
    }

    public NativeKugouApiClient(
        HttpClient httpClient,
        Func<KugouDeviceProfile> deviceProvider,
        KugouApiOptions? options = null,
        INativeRuntime? runtime = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _requestBuilder = new KugouRequestBuilder(deviceProvider, options, runtime);
    }

    public Task<KugouApiResponse> SearchAsync(
        string keywords,
        int page = 1,
        int pageSize = 30,
        string? cookie = null,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildSearchRequest(keywords, page, pageSize, cookie), cancellationToken);

    public Task<KugouApiResponse> GetSongUrlAsync(
        string hash,
        string quality = "128",
        long albumId = 0,
        long albumAudioId = 0,
        string? cookie = null,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildSongUrlRequest(hash, quality, albumId, albumAudioId, cookie), cancellationToken);

    public async Task<KugouApiResponse> GetSongUrlAuthMergeAsync(
        string hash,
        string quality = "128",
        long albumId = 0,
        long albumAudioId = 0,
        string? cookie = null,
        CancellationToken cancellationToken = default)
    {
        var authPrepared = _requestBuilder.BuildSongAuthRequest(hash, albumAudioId, auth: null, cookie);
        var authRes = await SendJsonAsync(authPrepared, cancellationToken).ConfigureAwait(false);

        string? trackAuth = null;
        long openTime = 0;
        var hasUpstreamFailure = !IsSuccessStatusCode(authRes.StatusCode);
        try
        {
            using var doc = JsonDocument.Parse(authRes.BodyJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("status", out var statusEl) &&
                    statusEl.ValueKind == JsonValueKind.Number &&
                    statusEl.TryGetInt32(out var status) &&
                    status != 1)
                {
                    hasUpstreamFailure = true;
                }

                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    if (data.TryGetProperty("auth", out var authEl) && authEl.ValueKind == JsonValueKind.String)
                        trackAuth = authEl.GetString();
                    if (data.TryGetProperty("open_time", out var openEl))
                    {
                        if (openEl.ValueKind == JsonValueKind.Number && openEl.TryGetInt64(out var num))
                            openTime = num;
                        else if (openEl.ValueKind == JsonValueKind.String &&
                                 long.TryParse(openEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out num))
                            openTime = num;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Handled below as missing auth payload.
        }

        if (string.IsNullOrEmpty(trackAuth) || openTime <= 0)
        {
            // 上游返回明确失败（如 error_code=35007 authorization expired 或风控挑战）时保留原响应，
            // 供调用方触发 auth 刷新或风控分类，不再抹成通用错误。
            if (hasUpstreamFailure)
                return authRes;

            return new KugouApiResponse(
                HttpStatusCode.OK,
                """{"error":"获取 auth 和 open_time 失败","status":0}""",
                authRes.SetCookies,
                authRes.SsaCode);
        }

        var urlPrepared = _requestBuilder.BuildSongUrlAuthRequest(
            hash,
            trackAuth,
            openTime,
            quality,
            albumId,
            albumAudioId,
            cookie);
        return await SendJsonAsync(urlPrepared, cancellationToken).ConfigureAwait(false);
    }

    public Task<KugouApiResponse> GetUserPlaylistsAsync(
        int page = 1,
        int pageSize = 30,
        string? cookie = null,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildUserPlaylistsRequest(page, pageSize, cookie), cancellationToken);

    public Task<KugouApiResponse> GetPlaylistTracksAsync(
        string listId,
        int page = 1,
        int pageSize = 30,
        string? cookie = null,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildPlaylistTracksRequest(listId, page, pageSize, cookie), cancellationToken);

    public Task<KugouApiResponse> CreateQrKeyAsync(CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildCreateQrKeyRequest(), cancellationToken);

    public Task<KugouApiResponse> CheckQrStatusAsync(
        string qrCodeKey,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildCheckQrStatusRequest(qrCodeKey), cancellationToken);

    public async Task<KugouApiResponse> RefreshLoginTokenAsync(
        string cookie,
        CancellationToken cancellationToken = default)
    {
        var prepared = _requestBuilder.BuildRefreshLoginTokenRequest(cookie);
        var raw = await SendJsonAsync(prepared, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(prepared.EphemeralSecretKey))
            return raw;

        var mergedBody = MergeDecryptedSecuParams(raw.BodyJson, prepared.EphemeralSecretKey);
        return raw with { BodyJson = mergedBody };
    }

    public async Task<KugouApiResponse> RegisterDeviceAsync(
        string? cookie = null,
        CancellationToken cancellationToken = default)
    {
        var prepared = _requestBuilder.BuildRegisterDeviceRequest(cookie);
        using var request = prepared.Spec.ToHttpRequestMessage();
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var rawBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var cookies = ExtractCleanedCookies(response);
        var ssaCode = ExtractSsaCode(response);

        string decryptedJson;
        if (response.IsSuccessStatusCode && !string.IsNullOrEmpty(prepared.EphemeralSecretKey) && rawBytes.Length > 0)
        {
            try
            {
                decryptedJson = KugouCrypto.PlaylistAesDecrypt(Convert.ToBase64String(rawBytes), prepared.EphemeralSecretKey);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                decryptedJson = Encoding.UTF8.GetString(rawBytes);
            }
        }
        else
        {
            decryptedJson = Encoding.UTF8.GetString(rawBytes);
        }

        return new KugouApiResponse(response.StatusCode, decryptedJson, cookies, ssaCode);
    }

    public Task<KugouApiResponse> GetUserDetailAsync(
        string cookie,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildUserDetailRequest(cookie), cancellationToken);

    public Task<KugouApiResponse> GetUserVipDetailAsync(
        string cookie,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildUserVipDetailRequest(cookie), cancellationToken);

    public Task<KugouApiResponse> GetUserVerifyAuthAsync(
        string cookie,
        CancellationToken cancellationToken = default)
        => SendJsonAsync(_requestBuilder.BuildUserVerifyRequest(cookie), cancellationToken);

    private async Task<KugouApiResponse> SendJsonAsync(
        KugouPreparedRequest prepared,
        CancellationToken cancellationToken)
    {
        using var request = prepared.Spec.ToHttpRequestMessage();
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var cookies = ExtractCleanedCookies(response);
        var ssaCode = ExtractSsaCode(response);

        if (!string.IsNullOrEmpty(ssaCode))
            body = AttachSsaCode(body, ssaCode);

        return new KugouApiResponse(response.StatusCode, body, cookies, ssaCode);
    }

    internal static string MergeDecryptedSecuParams(string bodyJson, string tempKey)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("status", out var statusEl) ||
                statusEl.ValueKind != JsonValueKind.Number ||
                statusEl.GetInt32() != 1 ||
                !root.TryGetProperty("data", out var dataEl) ||
                dataEl.ValueKind != JsonValueKind.Object ||
                !dataEl.TryGetProperty("secu_params", out var secuEl) ||
                secuEl.ValueKind != JsonValueKind.String)
            {
                return bodyJson;
            }

            var secuHex = secuEl.GetString();
            if (string.IsNullOrEmpty(secuHex))
                return bodyJson;

            var decryptedText = KugouCrypto.AesDecryptDerived(secuHex, tempKey);
            JsonDocument? decryptedDoc = null;
            try
            {
                decryptedDoc = JsonDocument.Parse(decryptedText);
            }
            catch (JsonException)
            {
                // Non-JSON plain token string
            }

            using (decryptedDoc)
            {
                var overrideKeys = new HashSet<string>(StringComparer.Ordinal);
                if (decryptedDoc != null && decryptedDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in decryptedDoc.RootElement.EnumerateObject())
                        overrideKeys.Add(p.Name);
                }
                else
                {
                    overrideKeys.Add("token");
                }

                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream, CompactJsonOptions))
                {
                    writer.WriteStartObject();
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (!string.Equals(prop.Name, "data", StringComparison.Ordinal))
                        {
                            prop.WriteTo(writer);
                            continue;
                        }

                        writer.WritePropertyName("data");
                        writer.WriteStartObject();
                        foreach (var dp in dataEl.EnumerateObject())
                        {
                            if (!overrideKeys.Contains(dp.Name))
                                dp.WriteTo(writer);
                        }
                        if (decryptedDoc != null && decryptedDoc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var dp in decryptedDoc.RootElement.EnumerateObject())
                                dp.WriteTo(writer);
                        }
                        else
                        {
                            writer.WriteString("token", decryptedText);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }

                return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
            }
        }
        catch (Exception)
        {
            return bodyJson;
        }
    }

    private static string AttachSsaCode(string bodyJson, string ssaCode)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return bodyJson;

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, CompactJsonOptions))
            {
                writer.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!string.Equals(prop.Name, "ssaCode", StringComparison.Ordinal))
                        prop.WriteTo(writer);
                }
                writer.WriteString("ssaCode", ssaCode);
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch (JsonException)
        {
            return bodyJson;
        }
    }

    private static bool IsSuccessStatusCode(HttpStatusCode statusCode)
        => (int)statusCode is >= 200 and < 300;

    private static string? ExtractSsaCode(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("ssa-code", out var values))
            return values.FirstOrDefault();
        return null;
    }

    private static IReadOnlyList<string> ExtractCleanedCookies(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var raw in values)
        {
            var cleaned = CookieAttributeRegex().Replace(raw, string.Empty).Replace(";HttpOnly", string.Empty, StringComparison.Ordinal);
            result.Add(cleaned);
        }
        return result;
    }

    [GeneratedRegex(@"\s*(Domain|domain|path|expires)=[^(;|$)]+;*")]
    private static partial Regex CookieAttributeRegex();
}
