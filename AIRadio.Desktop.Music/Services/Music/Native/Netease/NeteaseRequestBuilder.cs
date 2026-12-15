using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AIRadio.NativeProviders.Common;

namespace AIRadio.NativeProviders.Netease;

public sealed record NeteaseSessionContext(
    string DeviceId,
    string Wnmcid,
    string? AnonymousToken = null,
    string? OverrideNtesNuid = null,
    string? OverrideNmtid = null,
    string? OverrideRequestId = null,
    string? OverrideWeapiSecretKey = null)
{
    public static NeteaseSessionContext Create(INativeRuntime? runtime = null, string? anonymousToken = null)
    {
        var effectiveRuntime = runtime ?? SystemNativeRuntime.Shared;
        const string letters = "abcdefghijklmnopqrstuvwxyz";
        var prefix = new char[6];
        for (var i = 0; i < prefix.Length; i++)
            prefix[i] = letters[effectiveRuntime.NextInt(letters.Length)];

        var nowMs = effectiveRuntime.UtcNow.ToUnixTimeMilliseconds();
        var wnmcid = $"{new string(prefix)}.{nowMs.ToString(CultureInfo.InvariantCulture)}.01.0";
        return new NeteaseSessionContext(
            NeteaseCrypto.GenerateDeviceId(effectiveRuntime),
            wnmcid,
            anonymousToken);
    }
}

/// <summary>
/// Builds outbound NetEase Cloud Music HTTP requests matching NeteaseCloudMusicApi 4.32.0
/// <c>util/request.js</c> and individual module wrappers.
/// </summary>
public sealed class NeteaseRequestBuilder
{
    public const string Domain = "https://music.163.com";
    public const string ApiDomain = "https://interface.music.163.com";

    private const string WeapiUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 Edg/124.0.0.0";
    private const string ApiIphoneUserAgent =
        "NeteaseMusic 9.0.90/5038 (iPhone; iOS 16.2; zh_CN)";

    private static readonly JsonWriterOptions CompactJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    private static readonly IReadOnlyDictionary<string, OsProfile> OsProfiles =
        new Dictionary<string, OsProfile>(StringComparer.Ordinal)
        {
            ["pc"] = new("pc", "3.1.17.204416", "Microsoft-Windows-10-Professional-build-19045-64bit", "netease"),
            ["linux"] = new("linux", "1.2.1.0428", "Deepin 20.9", "netease"),
            ["android"] = new("android", "8.20.20.231215173437", "14", "xiaomi"),
            ["iphone"] = new("iPhone OS", "9.0.90", "16.2", "distribution"),
        };

    private readonly INativeRuntime _runtime;
    private readonly Func<NeteaseSessionContext> _sessionProvider;

    public NeteaseRequestBuilder(NeteaseSessionContext session, INativeRuntime? runtime = null)
        : this(() => session, runtime)
    {
    }

    public NeteaseRequestBuilder(Func<NeteaseSessionContext> sessionProvider, INativeRuntime? runtime = null)
    {
        _sessionProvider = sessionProvider ?? throw new ArgumentNullException(nameof(sessionProvider));
        _runtime = runtime ?? SystemNativeRuntime.Shared;
    }

    public NativeHttpRequestSpec BuildSearchRequest(
        string keywords,
        int limit = 20,
        int offset = 0,
        int type = 1,
        string? cookie = null)
    {
        return BuildEapiRequest(
            "/api/search/get",
            cookie,
            writer =>
            {
                writer.WriteString("s", keywords);
                writer.WriteNumber("type", type);
                writer.WriteNumber("limit", limit);
                writer.WriteNumber("offset", offset);
            });
    }

    public NativeHttpRequestSpec BuildSongUrlV1Request(
        string trackId,
        string level = "exhigh",
        string? cookie = null)
    {
        var normalizedId = StripNeteasePrefix(trackId);
        return BuildEapiRequest(
            "/api/song/enhance/player/url/v1",
            cookie,
            writer =>
            {
                writer.WriteString("ids", $"[{normalizedId}]");
                writer.WriteString("level", level);
                writer.WriteString("encodeType", "flac");
                if (string.Equals(level, "sky", StringComparison.Ordinal))
                    writer.WriteString("immerseType", "c51");
            });
    }

    public NativeHttpRequestSpec BuildCreateQrKeyRequest(string? cookie = null)
    {
        return BuildEapiRequest(
            "/api/login/qrcode/unikey",
            cookie,
            writer => writer.WriteNumber("type", 3));
    }

    public NativeHttpRequestSpec BuildCheckQrRequest(string unikey, string? cookie = null)
    {
        return BuildEapiRequest(
            "/api/login/qrcode/client/login",
            cookie,
            writer =>
            {
                writer.WriteString("key", unikey);
                writer.WriteNumber("type", 3);
            });
    }

    public NativeHttpRequestSpec BuildLoginStatusRequest(string? cookie = null)
    {
        return BuildWeapiRequest(
            "/api/w/nuser/account/get",
            cookie,
            _ => { });
    }

    public NativeHttpRequestSpec BuildRegisterAnonymousRequest(string deviceId)
    {
        var username = NeteaseCrypto.EncodeAnonymousUsername(deviceId);
        return BuildWeapiRequest(
            "/api/register/anonimous",
            cookie: null,
            writer => writer.WriteString("username", username));
    }

    public static string BuildQrLoginUrl(string unikey)
        => $"https://music.163.com/login?codekey={unikey}";

    public NativeHttpRequestSpec BuildEapiRequest(
        string uri,
        string? cookie,
        Action<Utf8JsonWriter> writeFields)
    {
        var session = _sessionProvider();
        var nowMs = _runtime.UtcNow.ToUnixTimeMilliseconds();
        var processedCookies = ProcessCookies(ParseCookieString(cookie), uri, session, nowMs);
        var csrfToken = processedCookies.TryGetValue("__csrf", out var csrf) ? csrf : string.Empty;

        var nowMsText = nowMs.ToString(CultureInfo.InvariantCulture);
        var buildVer = processedCookies.TryGetValue("buildver", out var bv) && !string.IsNullOrEmpty(bv)
            ? bv
            : (nowMsText.Length >= 10 ? nowMsText[..10] : nowMsText);
        var requestId = session.OverrideRequestId ?? GenerateRequestId(nowMs);

        var headerEntries = new List<KeyValuePair<string, string>>
        {
            new("osver", processedCookies["osver"]),
            new("deviceId", processedCookies["deviceId"]),
            new("os", processedCookies["os"]),
            new("appver", processedCookies["appver"]),
            new("versioncode", processedCookies.TryGetValue("versioncode", out var vc) && !string.IsNullOrEmpty(vc) ? vc : "140"),
            new("mobilename", processedCookies.TryGetValue("mobilename", out var mn) ? mn : string.Empty),
            new("buildver", buildVer),
            new("resolution", processedCookies.TryGetValue("resolution", out var res) && !string.IsNullOrEmpty(res) ? res : "1920x1080"),
            new("__csrf", csrfToken),
            new("channel", processedCookies["channel"]),
            new("requestId", requestId),
        };

        if (processedCookies.TryGetValue("MUSIC_U", out var musicU) && !string.IsNullOrEmpty(musicU))
            headerEntries.Add(new("MUSIC_U", musicU));
        if (processedCookies.TryGetValue("MUSIC_A", out var musicA) && !string.IsNullOrEmpty(musicA))
            headerEntries.Add(new("MUSIC_A", musicA));

        var payloadJson = BuildJsonObject(writer =>
        {
            writeFields(writer);
            writer.WriteBoolean("e_r", false);
            writer.WritePropertyName("header");
            writer.WriteStartObject();
            foreach (var (k, v) in headerEntries)
                writer.WriteString(k, v);
            writer.WriteEndObject();
        });

        var encryptedParams = NeteaseCrypto.EncryptEapi(uri, payloadJson);
        var url = ApiDomain + "/eapi/" + uri[5..];
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Cookie"] = FormatCookieEntries(headerEntries),
            ["User-Agent"] = ApiIphoneUserAgent,
        };

        return new NativeHttpRequestSpec
        {
            Method = HttpMethod.Post,
            Url = url,
            Headers = headers,
            Body = "params=" + NativeHttpRequestSpec.EncodeFormComponent(encryptedParams),
            ContentType = "application/x-www-form-urlencoded",
        };
    }

    public NativeHttpRequestSpec BuildWeapiRequest(
        string uri,
        string? cookie,
        Action<Utf8JsonWriter> writeFields)
    {
        var session = _sessionProvider();
        var nowMs = _runtime.UtcNow.ToUnixTimeMilliseconds();
        var processedCookies = ProcessCookies(ParseCookieString(cookie), uri, session, nowMs);
        var csrfToken = processedCookies.TryGetValue("__csrf", out var csrf) ? csrf : string.Empty;

        var payloadJson = BuildJsonObject(writer =>
        {
            writeFields(writer);
            writer.WriteBoolean("e_r", false);
            writer.WriteString("csrf_token", csrfToken);
        });

        var encrypted = session.OverrideWeapiSecretKey is { Length: 16 } fixedSecret
            ? NeteaseCrypto.EncryptWeapiWithSecretKey(payloadJson, fixedSecret)
            : NeteaseCrypto.EncryptWeapi(payloadJson, _runtime);

        var url = Domain + "/weapi/" + uri[5..];
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Cookie"] = FormatCookieEntries(processedCookies),
            ["Referer"] = Domain,
            ["User-Agent"] = WeapiUserAgent,
        };

        var body = "params=" + NativeHttpRequestSpec.EncodeFormComponent(encrypted.Params)
                   + "&encSecKey=" + NativeHttpRequestSpec.EncodeFormComponent(encrypted.EncSecKey);

        return new NativeHttpRequestSpec
        {
            Method = HttpMethod.Post,
            Url = url,
            Headers = headers,
            Body = body,
            ContentType = "application/x-www-form-urlencoded",
        };
    }

    internal static Dictionary<string, string> ParseCookieString(string? cookie)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cookie))
            return result;

        foreach (var part in cookie.Split(';'))
        {
            var segments = part.Split('=', 2);
            if (segments.Length == 2)
            {
                var key = segments[0].Trim();
                var value = segments[1].Trim();
                if (key.Length > 0)
                    result[key] = value;
            }
        }

        return result;
    }

    private Dictionary<string, string> ProcessCookies(
        Dictionary<string, string> rawCookie,
        string uri,
        NeteaseSessionContext session,
        long nowMs)
    {
        var generatedNuid = session.OverrideNtesNuid ?? RandomHexLower(32);
        var osKey = rawCookie.TryGetValue("os", out var rawOs) && OsProfiles.ContainsKey(rawOs) ? rawOs : "pc";
        var os = OsProfiles[osKey];

        // Preserve insertion order matching JS object spread `{ ...cookie, __remember_me: ..., ... }`.
        var processed = new Dictionary<string, string>(rawCookie, StringComparer.Ordinal);
        processed["__remember_me"] = "true";
        processed["ntes_kaola_ad"] = "1";
        processed["_ntes_nuid"] = GetNonEmptyOrDefault(rawCookie, "_ntes_nuid", generatedNuid);
        processed["_ntes_nnid"] = GetNonEmptyOrDefault(rawCookie, "_ntes_nnid", $"{generatedNuid},{nowMs.ToString(CultureInfo.InvariantCulture)}");
        processed["WNMCID"] = GetNonEmptyOrDefault(rawCookie, "WNMCID", session.Wnmcid);
        processed["WEVNSM"] = GetNonEmptyOrDefault(rawCookie, "WEVNSM", "1.0.0");
        processed["osver"] = GetNonEmptyOrDefault(rawCookie, "osver", os.OsVer);
        processed["deviceId"] = GetNonEmptyOrDefault(rawCookie, "deviceId", session.DeviceId);
        processed["os"] = GetNonEmptyOrDefault(rawCookie, "os", os.Os);
        processed["channel"] = GetNonEmptyOrDefault(rawCookie, "channel", os.Channel);
        processed["appver"] = GetNonEmptyOrDefault(rawCookie, "appver", os.AppVer);

        if (!uri.Contains("login", StringComparison.Ordinal))
        {
            processed["NMTID"] = session.OverrideNmtid ?? RandomHexLower(16);
        }

        if (!processed.TryGetValue("MUSIC_U", out var musicU) || string.IsNullOrEmpty(musicU))
        {
            processed["MUSIC_A"] = GetNonEmptyOrDefault(rawCookie, "MUSIC_A", session.AnonymousToken ?? string.Empty);
        }

        return processed;
    }

    private string GenerateRequestId(long nowMs)
    {
        var suffix = _runtime.NextInt(1000).ToString("D4", CultureInfo.InvariantCulture);
        return $"{nowMs.ToString(CultureInfo.InvariantCulture)}_{suffix}";
    }

    private string RandomHexLower(int byteCount)
    {
        Span<byte> buffer = stackalloc byte[byteCount];
        _runtime.FillRandomBytes(buffer);
        return Convert.ToHexString(buffer).ToLowerInvariant();
    }

    private static string GetNonEmptyOrDefault(Dictionary<string, string> dict, string key, string fallback)
        => dict.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val) ? val : fallback;

    private static string FormatCookieEntries(IEnumerable<KeyValuePair<string, string>> entries)
    {
        var parts = new List<string>();
        foreach (var (key, value) in entries)
        {
            parts.Add($"{NativeHttpRequestSpec.EncodeUriComponent(key)}={NativeHttpRequestSpec.EncodeUriComponent(value)}");
        }
        return string.Join("; ", parts);
    }

    private static string BuildJsonObject(Action<Utf8JsonWriter> writeProperties)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, CompactJsonOptions))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static string StripNeteasePrefix(string trackId)
    {
        const string prefix = "netease:";
        return trackId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trackId[prefix.Length..]
            : trackId;
    }

    private sealed record OsProfile(string Os, string AppVer, string OsVer, string Channel);
}
