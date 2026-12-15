using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.NativeProviders.Contracts;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>二维码登录会话：轮询键 + 二维码 PNG 位图。</summary>
public sealed record QrLoginSession(string Key, byte[] QrPng);

/// <summary>纯原生二维码登录会话：轮询键 + 可用于本地生成二维码或外链的登录 URL。</summary>
public sealed record QrLoginUrlSession(string Key, string LoginUrl);

/// <summary>二维码会话创建失败分类：区分本地代理不可达与上游接口异常，避免 UI 误报。</summary>
public enum QrSessionCreateFailure
{
    None,
    /// <summary>本地代理不可达（未启动、端口未监听或进程异常退出）。</summary>
    ServiceUnavailable,
    /// <summary>本地代理已响应，但上游接口报错、超时或返回体不符合预期。</summary>
    UpstreamFailed,
}

/// <summary>二维码创建结果：成功时携带会话，失败时标明原因分类。</summary>
public sealed record QrSessionCreateResult(
    QrLoginSession? Session,
    QrSessionCreateFailure Failure = QrSessionCreateFailure.None);

/// <summary>二维码轮询结果。Confirmed 时携带可用于后续请求的 cookie 字符串。</summary>
public sealed record QrPollResult(QrState State, string? Cookie = null);

public enum QrState
{
    Waiting,
    Scanned,
    Confirmed,
    Expired,
    Failed,
    /// <summary>本地代理不可达（未启动或进程死亡）——不是扫码或账号层面的失败。</summary>
    ServiceUnavailable
}

/// <summary>
/// 网易云账号扫码登录，走本地 NeteaseCloudMusicApi 代理：
/// /login/qr/key + /login/qr/create?qrimg=1 + /login/qr/check（801 待扫码 / 802 已扫码 / 803 成功）。
/// </summary>
public sealed class NeteaseAccountService
{
    private readonly HttpClient? _httpClient;
    private readonly string _baseUrl;
    private readonly INeteaseApiClient? _nativeClient;

    public NeteaseAccountService(HttpClient httpClient, string baseUrl = "http://127.0.0.1:37250")
    {
        _httpClient = httpClient;
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public NeteaseAccountService(INeteaseApiClient nativeClient)
    {
        _nativeClient = nativeClient ?? throw new ArgumentNullException(nameof(nativeClient));
        _baseUrl = string.Empty;
    }

    public async Task<QrLoginUrlSession?> CreateQrUrlSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_nativeClient == null)
            return null;

        try
        {
            var res = await _nativeClient.CreateQrKeyAsync(cancellationToken).ConfigureAwait(false);
            EnsureSuccessStatusCode(res.StatusCode);
            using var keyDoc = JsonDocument.Parse(res.BodyJson);
            if (!keyDoc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("unikey", out var unikeyEl))
                return null;

            var key = unikeyEl.GetString();
            if (string.IsNullOrEmpty(key))
                return null;

            return new QrLoginUrlSession(key, _nativeClient.BuildQrLoginUrl(key));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Netease native QR URL session creation failed");
            return null;
        }
    }

    public async Task<QrLoginSession?> CreateQrSessionAsync(CancellationToken cancellationToken = default)
        => (await CreateQrSessionWithResultAsync(cancellationToken)).Session;

    public async Task<QrSessionCreateResult> CreateQrSessionWithResultAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (_nativeClient != null)
                return new QrSessionCreateResult(null, QrSessionCreateFailure.UpstreamFailed);

            // timestamp 破缓存：本地代理对 200 响应按 URL 缓存 2 分钟，
            // 二维码会话类接口必须每次拿新数据
            var keyJson = await _httpClient!.GetStringAsync(
                $"{_baseUrl}/login/qr/key?timestamp={ClockStamp()}", cancellationToken);
            using var keyDoc = JsonDocument.Parse(keyJson);
            if (!keyDoc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("unikey", out var unikeyEl))
                return new QrSessionCreateResult(null, QrSessionCreateFailure.UpstreamFailed);

            var key = unikeyEl.GetString();
            if (string.IsNullOrEmpty(key))
                return new QrSessionCreateResult(null, QrSessionCreateFailure.UpstreamFailed);

            var createJson = await _httpClient.GetStringAsync(
                $"{_baseUrl}/login/qr/create?key={Uri.EscapeDataString(key)}&qrimg=1&timestamp={ClockStamp()}",
                cancellationToken);
            using var createDoc = JsonDocument.Parse(createJson);
            if (!createDoc.RootElement.TryGetProperty("data", out var createData) ||
                !createData.TryGetProperty("qrimg", out var qrimgEl))
                return new QrSessionCreateResult(null, QrSessionCreateFailure.UpstreamFailed);

            // qrimg 是 "data:image/png;base64,xxxx" 形式的 data URI
            var png = ParseDataUriImage(qrimgEl.GetString());
            return png == null
                ? new QrSessionCreateResult(null, QrSessionCreateFailure.UpstreamFailed)
                : new QrSessionCreateResult(new QrLoginSession(key, png), QrSessionCreateFailure.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (LocalProxyTransport.IsConnectFailure(ex))
        {
            Log.Warning(ex, "Netease QR session creation failed: local proxy unreachable");
            return new QrSessionCreateResult(null, QrSessionCreateFailure.ServiceUnavailable);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Netease QR session creation failed");
            return new QrSessionCreateResult(null, QrSessionCreateFailure.UpstreamFailed);
        }
    }

    public async Task<QrPollResult> CheckQrAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            string json;
            if (_nativeClient != null)
            {
                var res = await _nativeClient.CheckQrStatusAsync(key, cancellationToken).ConfigureAwait(false);
                EnsureSuccessStatusCode(res.StatusCode);
                json = res.BodyJson;
            }
            else
            {
                // 轮询接口同样要破缓存，否则第一次的"等待扫码"响应会被缓存 2 分钟
                json = await _httpClient!.GetStringAsync(
                    $"{_baseUrl}/login/qr/check?key={Uri.EscapeDataString(key)}&timestamp={ClockStamp()}",
                    cancellationToken);
            }
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("code", out var codeEl) ||
                !codeEl.TryGetInt32(out var code))
                return new QrPollResult(QrState.Failed);

            return code switch
            {
                801 => new QrPollResult(QrState.Waiting),
                802 => new QrPollResult(QrState.Scanned),
                803 => new QrPollResult(QrState.Confirmed,
                    doc.RootElement.TryGetProperty("cookie", out var cookieEl)
                        ? cookieEl.GetString()
                        : null),
                800 => new QrPollResult(QrState.Expired),
                _ => new QrPollResult(QrState.Failed)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (LocalProxyTransport.IsConnectFailure(ex))
        {
            // 传输层失败=本地代理不可达，与扫码/账号失败（Failed）区分开供 UI 诚实提示
            Log.Warning(ex, "Netease QR check failed: local proxy unreachable");
            return new QrPollResult(QrState.ServiceUnavailable);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Netease QR check failed");
            return new QrPollResult(QrState.Failed);
        }
    }

    /// <summary>用已保存的 cookie 查询昵称；失败返回 null（不抛异常，仅影响状态展示）。</summary>
    public async Task<string?> GetNicknameAsync(string cookie, CancellationToken cancellationToken = default)
        => (await GetAccountSnapshotAsync(cookie, cancellationToken)).Nickname;

    /// <summary>用已保存的 cookie 查询账号昵称与 VIP 权益等级；失败返回 IsValid=false。</summary>
    public async Task<NeteaseAccountSnapshot> GetAccountSnapshotAsync(
        string cookie,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string body;
            if (_nativeClient != null)
            {
                var res = await _nativeClient.GetLoginStatusAsync(cookie, cancellationToken).ConfigureAwait(false);
                EnsureSuccessStatusCode(res.StatusCode);
                body = res.BodyJson;
            }
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"{_baseUrl}/login/status?timestamp={ClockStamp()}");
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
                using var response = await _httpClient!.SendAsync(request, cancellationToken);
                response.EnsureSuccessStatusCode();
                body = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            using var doc = JsonDocument.Parse(body);

            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return new NeteaseAccountSnapshot(null, 0, false);

            string? nickname = null;
            var vipType = 0;
            if (data.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object)
            {
                if (profile.TryGetProperty("nickname", out var nick) && nick.ValueKind == JsonValueKind.String)
                    nickname = nick.GetString();
                if (profile.TryGetProperty("vipType", out var profileVip) && profileVip.TryGetInt32(out var pv))
                    vipType = pv;
            }
            if (vipType == 0 &&
                data.TryGetProperty("account", out var account) &&
                account.ValueKind == JsonValueKind.Object &&
                account.TryGetProperty("vipType", out var accountVip) &&
                accountVip.TryGetInt32(out var av))
            {
                vipType = av;
            }

            return new NeteaseAccountSnapshot(nickname, vipType, nickname != null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Netease login status check failed");
            return new NeteaseAccountSnapshot(null, 0, false);
        }
    }

    /// <summary>
    /// 规范化用户粘贴的网易云 Cookie 或裸 MUSIC_U 值，供扫码触发设备环境风控时的备选登录使用。
    /// 拒绝空串、控制字符与不含有效 MUSIC_U 的输入。
    /// </summary>
    public static string? NormalizeCookieInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();
        if (text.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            text = text["Cookie:".Length..].Trim();

        if (text.Length >= 2 &&
            ((text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\'')))
        {
            text = text[1..^1].Trim();
        }

        if (string.IsNullOrWhiteSpace(text))
            return null;

        foreach (var ch in text)
        {
            if (char.IsControl(ch))
                return null;
        }

        if (!text.Contains('='))
        {
            if (text.Contains(';') || text.Any(char.IsWhiteSpace) || text.Length < 16)
                return null;
            return $"MUSIC_U={text}";
        }

        var hasMusicU = false;
        var pairs = new List<string>();
        foreach (var segment in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = segment.Split('=', 2);
            if (kv.Length != 2)
                continue;
            var key = kv[0].Trim();
            var value = kv[1].Trim();
            if (key.Length == 0 || value.Length == 0)
                continue;
            if (string.Equals(key, "MUSIC_U", StringComparison.OrdinalIgnoreCase))
            {
                hasMusicU = true;
                pairs.Add($"MUSIC_U={value}");
            }
            else
            {
                pairs.Add($"{key}={value}");
            }
        }

        return hasMusicU ? string.Join("; ", pairs) : null;
    }

    private static void EnsureSuccessStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code < 200 || code >= 300)
            throw new HttpRequestException($"Netease native HTTP status {code}", inner: null, statusCode);
    }

    private static long ClockStamp() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal static byte[]? ParseDataUriImage(string? dataUri)
    {
        if (string.IsNullOrEmpty(dataUri))
            return null;

        var comma = dataUri.IndexOf(',');
        if (comma < 0 || !dataUri.Contains("base64", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            return Convert.FromBase64String(dataUri[(comma + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

public sealed record NeteaseAccountSnapshot(string? Nickname, int VipType, bool IsValid);
