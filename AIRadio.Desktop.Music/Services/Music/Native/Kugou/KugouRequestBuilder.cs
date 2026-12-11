using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AIRadio.NativeProviders.Common;

namespace AIRadio.NativeProviders.Kugou;

public sealed record KugouPreparedRequest(
    NativeHttpRequestSpec Spec,
    string BaseUrl,
    string Path,
    IReadOnlyDictionary<string, string> QueryParams,
    string? EphemeralSecretKey = null);

/// <summary>
/// Builds outbound KuGou HTTP requests matching KuGouMusicApi 1.6.2 (bcf4b8a)
/// <c>util/request.js</c> and the 12 module routes used by TuanRadio.
/// </summary>
public sealed class KugouRequestBuilder
{
    public const string DefaultGatewayBaseUrl = "https://gateway.kugou.com";
    public const string LoginUserHttpsBaseUrl = "https://login-user.kugou.com";
    public const string UserServiceHttpsBaseUrl = "https://userservice.kugou.com";
    public const string VipHttpsBaseUrl = "https://kugouvip.kugou.com";
    public const string LegacyLoginTokenHttpBaseUrl = "http://login.user.kugou.com";
    public const string LegacyTrackerHttpBaseUrl = "http://trackercdngz.kugou.com";

    private const string DefaultUserAgent = "Android15-1070-11083-46-0-DiscoveryDRADProtocol-wifi";
    private const string LoginTokenKeyStandard = "90b8382a1bb4ccdcf063102053fd75b8";
    private const string LoginTokenIvStandard = "f063102053fd75b8";
    private const string LoginTokenKeyLite = "c24f74ca2820225badc01946dba4fdf7";
    private const string LoginTokenIvLite = "adc01946dba4fdf7";
    private const string LiteT2Key = "fd14b35e3f81af3817a20ae7adae7020";
    private const string LiteT2Iv = "17a20ae7adae7020";
    private const string LiteT1Key = "5e4ef500e9597fe004bd09a46d8add98";
    private const string LiteT1Iv = "04bd09a46d8add98";

    private static readonly string[] MagicQualities = ["piano", "acappella", "subwoofer", "ancient", "dj", "surnay"];

    private static readonly JsonWriterOptions CompactJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    private readonly Func<KugouDeviceProfile> _deviceProvider;
    private readonly KugouApiOptions _options;
    private readonly INativeRuntime _runtime;

    public KugouRequestBuilder(
        KugouDeviceProfile device,
        KugouApiOptions? options = null,
        INativeRuntime? runtime = null)
        : this(
            device is not null ? () => device : throw new ArgumentNullException(nameof(device)),
            options,
            runtime)
    {
    }

    public KugouRequestBuilder(
        Func<KugouDeviceProfile> deviceProvider,
        KugouApiOptions? options = null,
        INativeRuntime? runtime = null)
    {
        _deviceProvider = deviceProvider ?? throw new ArgumentNullException(nameof(deviceProvider));
        _options = options ?? new KugouApiOptions();
        _runtime = runtime ?? SystemNativeRuntime.Shared;
    }

    public KugouPreparedRequest BuildSearchRequest(
        string keywords,
        int page = 1,
        int pageSize = 30,
        string? cookie = null)
    {
        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["albumhide"] = "0",
            ["iscorrection"] = "1",
            ["keyword"] = keywords ?? string.Empty,
            ["nocollect"] = "0",
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["pagesize"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["platform"] = "AndroidFilter",
        };

        return BuildCoreRequest(
            HttpMethod.Get,
            DefaultGatewayBaseUrl,
            "/v3/search/song",
            extraParams,
            bodyJson: null,
            cookie: ParseCookieString(cookie),
            encryptType: "android",
            encryptKey: false,
            extraHeaders: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-router"] = "complexsearch.kugou.com",
            });
    }

    public KugouPreparedRequest BuildSongUrlRequest(
        string hash,
        string quality = "128",
        long albumId = 0,
        long albumAudioId = 0,
        string? cookie = null)
    {
        var isLite = _options.PlatformMode == KugouPlatformMode.Lite;
        var normalizedQuality = NormalizeQuality(quality);
        var cookieMap = EnsureFallbackDfid(ParseCookieString(cookie));

        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["album_id"] = albumId.ToString(CultureInfo.InvariantCulture),
            ["area_code"] = "1",
            ["hash"] = StripKugouPrefix(hash).ToLowerInvariant(),
            ["ssa_flag"] = "is_fromtrack",
            ["version"] = "11430",
            ["page_id"] = (isLite ? 967177915 : 151369488).ToString(CultureInfo.InvariantCulture),
            ["quality"] = normalizedQuality,
            ["album_audio_id"] = albumAudioId.ToString(CultureInfo.InvariantCulture),
            ["behavior"] = "play",
            ["pid"] = (isLite ? 411 : 2).ToString(CultureInfo.InvariantCulture),
            ["cmd"] = "26",
            ["pidversion"] = "3001",
            ["IsFreePart"] = "0",
            ["ppage_id"] = isLite ? "356753938,823673182,967485191" : "463467626,350369493,788954147",
            ["cdnBackup"] = "1",
            ["module"] = string.Empty,
            ["clientver"] = "11430",
        };

        return BuildCoreRequest(
            HttpMethod.Get,
            DefaultGatewayBaseUrl,
            "/v5/url",
            extraParams,
            bodyJson: null,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: true,
            extraHeaders: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-router"] = "trackercdn.kugou.com",
            });
    }

    public KugouPreparedRequest BuildSongAuthRequest(
        string hash,
        long albumAudioId = 0,
        string? auth = null,
        string? cookie = null)
    {
        var cookieMap = EnsureFallbackDfid(ParseCookieString(cookie));
        var effectiveAuth = !string.IsNullOrEmpty(auth)
            ? auth
            : cookieMap.TryGetValue("auth", out var cookieAuth) ? cookieAuth : string.Empty;

        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["authorization"] = effectiveAuth,
            ["module_id"] = "51",
            ["album_audio_id"] = albumAudioId.ToString(CultureInfo.InvariantCulture),
            ["clientver"] = "11561",
            ["hash"] = StripKugouPrefix(hash).ToLowerInvariant(),
        };

        return BuildCoreRequest(
            HttpMethod.Get,
            ResolveLegacyBaseUrl(LegacyTrackerHttpBaseUrl),
            "/v1/authorization",
            extraParams,
            bodyJson: null,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: false);
    }

    public KugouPreparedRequest BuildSongUrlAuthRequest(
        string hash,
        string trackAuth,
        long openTime,
        string quality = "128",
        long albumId = 0,
        long albumAudioId = 0,
        string? cookie = null)
    {
        var isLite = _options.PlatformMode == KugouPlatformMode.Lite;
        var cookieMap = EnsureFallbackDfid(ParseCookieString(cookie));

        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["album_id"] = albumId.ToString(CultureInfo.InvariantCulture),
            ["area_code"] = "1",
            ["module"] = string.Empty,
            ["hash"] = StripKugouPrefix(hash).ToLowerInvariant(),
            ["need_m"] = "0",
            ["ssa_flag"] = "is_fromtrack",
            ["version"] = "11430",
            ["open_time"] = openTime.ToString(CultureInfo.InvariantCulture),
            ["ptype"] = "0",
            ["need_ogg"] = "1",
            ["page_id"] = (isLite ? 967177915 : 151369488).ToString(CultureInfo.InvariantCulture),
            ["auth"] = trackAuth ?? string.Empty,
            ["mtype"] = "0",
            ["quality"] = NormalizeQuality(quality),
            ["album_audio_id"] = albumAudioId.ToString(CultureInfo.InvariantCulture),
            ["behavior"] = "play",
            ["pid"] = (isLite ? 411 : 2).ToString(CultureInfo.InvariantCulture),
            ["module_id"] = "51",
            ["cmd"] = "26",
            ["ppage_id"] = isLite ? "356753938,823673182,967485191" : "463467626,350369493,788954147",
            ["clientver"] = "11561",
            ["pidversion"] = "3001",
            ["cdnBackup"] = "1",
        };

        return BuildCoreRequest(
            HttpMethod.Get,
            DefaultGatewayBaseUrl,
            "/tracker/v5/url",
            extraParams,
            bodyJson: null,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: true);
    }

    public KugouPreparedRequest BuildPlaylistTracksRequest(
        string listId,
        int page = 1,
        int pageSize = 30,
        string? cookie = null)
    {
        var cookieMap = ParseCookieString(cookie);
        var userId = GetOrDefault(cookieMap, "userid", "0");
        var token = GetOrDefault(cookieMap, "token", "0");

        var bodyJson = BuildJsonObject(writer =>
        {
            writer.WriteString("listid", listId);
            writer.WriteString("userid", userId);
            writer.WriteNumber("area_code", 1);
            writer.WriteNumber("show_relate_goods", 0);
            writer.WriteNumber("pagesize", pageSize);
            writer.WriteNumber("allplatform", 1);
            writer.WriteNumber("show_cover", 1);
            writer.WriteNumber("type", 0);
            writer.WriteString("token", token);
            writer.WriteNumber("page", page);
        });

        return BuildCoreRequest(
            HttpMethod.Post,
            DefaultGatewayBaseUrl,
            "/v4/get_list_all_file",
            extraParams: null,
            bodyJson: bodyJson,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: false,
            extraHeaders: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-router"] = "cloudlist.service.kugou.com",
            },
            contentType: "application/json");
    }

    public KugouPreparedRequest BuildUserPlaylistsRequest(
        int page = 1,
        int pageSize = 30,
        string? cookie = null)
    {
        var cookieMap = ParseCookieString(cookie);
        var userId = GetOrDefault(cookieMap, "userid", "0");
        var token = GetOrDefault(cookieMap, "token", string.Empty);

        var bodyJson = BuildJsonObject(writer =>
        {
            writer.WriteString("userid", userId);
            writer.WriteString("token", token);
            writer.WriteNumber("total_ver", 979);
            writer.WriteNumber("type", 2);
            writer.WriteNumber("page", page);
            writer.WriteNumber("pagesize", pageSize);
        });

        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["plat"] = "1",
            ["userid"] = long.TryParse(userId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericUid)
                ? numericUid.ToString(CultureInfo.InvariantCulture)
                : "0",
            ["token"] = token,
        };

        return BuildCoreRequest(
            HttpMethod.Post,
            DefaultGatewayBaseUrl,
            "/v7/get_all_list",
            extraParams,
            bodyJson: bodyJson,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: false,
            extraHeaders: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-router"] = "cloudlist.service.kugou.com",
            },
            contentType: "application/json");
    }

    public KugouPreparedRequest BuildCreateQrKeyRequest(bool webType = false)
    {
        var platformAppId = KugouCrypto.GetDefaultAppId(_options.PlatformMode);
        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["appid"] = (webType ? 1014 : 1001).ToString(CultureInfo.InvariantCulture),
            ["type"] = "1",
            ["plat"] = "4",
            ["qrcode_txt"] = $"https://h5.kugou.com/apps/loginQRCode/html/index.html?appid={platformAppId}&",
            ["srcappid"] = KugouCrypto.SrcAppId.ToString(CultureInfo.InvariantCulture),
        };

        return BuildCoreRequest(
            HttpMethod.Get,
            LoginUserHttpsBaseUrl,
            "/v2/qrcode",
            extraParams,
            bodyJson: null,
            cookie: new Dictionary<string, string>(StringComparer.Ordinal),
            encryptType: "web",
            encryptKey: false);
    }

    public KugouPreparedRequest BuildCheckQrStatusRequest(string qrCodeKey)
    {
        var device = _deviceProvider();
        var platformAppId = KugouCrypto.GetDefaultAppId(_options.PlatformMode);
        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["plat"] = "4",
            ["appid"] = platformAppId.ToString(CultureInfo.InvariantCulture),
            ["srcappid"] = KugouCrypto.SrcAppId.ToString(CultureInfo.InvariantCulture),
            ["qrcode"] = qrCodeKey,
            ["dev"] = device.Dev,
        };

        return BuildCoreRequest(
            HttpMethod.Get,
            LoginUserHttpsBaseUrl,
            "/v2/get_userinfo_qrcode",
            extraParams,
            bodyJson: null,
            cookie: new Dictionary<string, string>(StringComparer.Ordinal),
            encryptType: "web",
            encryptKey: false,
            device: device);
    }

    public KugouPreparedRequest BuildRefreshLoginTokenRequest(
        string cookie,
        string? overrideTempKey = null)
    {
        var device = _deviceProvider();
        var isLite = _options.PlatformMode == KugouPlatformMode.Lite;
        var cookieMap = ParseCookieString(cookie);
        var nowMs = _runtime.UtcNow.ToUnixTimeMilliseconds();
        var nowSec = nowMs / 1000;
        var token = GetOrDefault(cookieMap, "token", string.Empty);
        var userId = GetOrDefault(cookieMap, "userid", "0");
        var dfid = GetOrDefault(cookieMap, "dfid", "-");

        var p3Plain = BuildJsonObject(writer =>
        {
            writer.WriteNumber("clienttime", nowSec);
            writer.WriteString("token", token);
        });
        var p3 = KugouCrypto.AesEncryptFixed(
            p3Plain,
            isLite ? LoginTokenKeyLite : LoginTokenKeyStandard,
            isLite ? LoginTokenIvLite : LoginTokenIvStandard);

        var tempKey = overrideTempKey ?? KugouCrypto.GenerateRandomString(16, _runtime).ToLowerInvariant();
        var encryptedEmptyParams = KugouCrypto.AesEncryptDerived("{}", tempKey);

        var pkPlain = BuildJsonObject(writer =>
        {
            writer.WriteNumber("clienttime_ms", nowMs);
            writer.WriteString("key", tempKey);
        });
        var pk = KugouCrypto.RsaRawZeroRightPaddedEncrypt(pkPlain, _options.PlatformMode);

        string? t1Encrypted = null;
        string? t2Encrypted = null;
        if (isLite)
        {
            var existingT1 = GetOrDefault(cookieMap, "t1", string.Empty);
            t1Encrypted = KugouCrypto.AesEncryptFixed(
                string.IsNullOrEmpty(existingT1) ? $"|{nowMs}" : $"{existingT1}|{nowMs}",
                LiteT1Key,
                LiteT1Iv);
            t2Encrypted = KugouCrypto.AesEncryptFixed(
                $"{device.Guid}|0f607264fc6318a92b9e13c65db7cd3c|{device.Mac}|{device.Dev}|{nowMs}",
                LiteT2Key,
                LiteT2Iv);
        }

        var bodyJson = BuildJsonObject(writer =>
        {
            writer.WriteString("dfid", dfid);
            writer.WriteString("p3", p3);
            writer.WriteNumber("plat", 1);
            if (isLite)
            {
                writer.WriteString("t1", t1Encrypted);
                writer.WriteString("t2", t2Encrypted);
            }
            else
            {
                writer.WriteNumber("t1", 0);
                writer.WriteNumber("t2", 0);
            }
            writer.WriteString("t3", "MCwwLDAsMCwwLDAsMCwwLDA=");
            writer.WriteString("pk", pk);
            writer.WriteString("params", encryptedEmptyParams);
            writer.WriteString("userid", userId);
            writer.WriteNumber("clienttime_ms", nowMs);
            if (isLite)
                writer.WriteString("dev", device.Dev);
        });

        var useGatewayHttps = _options.PreferHttpsForLegacyHttpEndpoints;
        var prepared = BuildCoreRequest(
            HttpMethod.Post,
            useGatewayHttps ? DefaultGatewayBaseUrl : LegacyLoginTokenHttpBaseUrl,
            "/v5/login_by_token",
            extraParams: null,
            bodyJson: bodyJson,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: false,
            extraHeaders: useGatewayHttps
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["x-router"] = "login.user.kugou.com" }
                : null,
            contentType: "application/json",
            device: device);

        return prepared with { EphemeralSecretKey = tempKey };
    }

    public KugouPreparedRequest BuildRegisterDeviceRequest(
        string? cookie = null,
        string? overridePlaylistAesKey = null,
        string? overrideRsaP = null)
    {
        var device = _deviceProvider();
        var cookieMap = ParseCookieString(cookie);
        var userId = GetOrDefault(cookieMap, "userid", "0");
        var token = GetOrDefault(cookieMap, "token", string.Empty);

        var deviceJson = BuildJsonObject(writer =>
        {
            writer.WriteNumber("availableRamSize", 4983533568L);
            writer.WriteNumber("availableRomSize", 48114719L);
            writer.WriteNumber("availableSDSize", 48114717L);
            writer.WriteString("basebandVer", string.Empty);
            writer.WriteNumber("batteryLevel", 100);
            writer.WriteNumber("batteryStatus", 3);
            writer.WriteString("brand", "Redmi");
            writer.WriteString("buildSerial", "unknown");
            writer.WriteString("device", "marble");
            writer.WriteString("imei", device.Guid);
            writer.WriteString("imsi", string.Empty);
            writer.WriteString("manufacturer", "Xiaomi");
            writer.WriteString("uuid", device.Guid);
            writer.WriteBoolean("accelerometer", false);
            writer.WriteString("accelerometerValue", string.Empty);
            writer.WriteBoolean("gravity", false);
            writer.WriteString("gravityValue", string.Empty);
            writer.WriteBoolean("gyroscope", false);
            writer.WriteString("gyroscopeValue", string.Empty);
            writer.WriteBoolean("light", false);
            writer.WriteString("lightValue", string.Empty);
            writer.WriteBoolean("magnetic", false);
            writer.WriteString("magneticValue", string.Empty);
            writer.WriteBoolean("orientation", false);
            writer.WriteString("orientationValue", string.Empty);
            writer.WriteBoolean("pressure", false);
            writer.WriteString("pressureValue", string.Empty);
            writer.WriteBoolean("step_counter", false);
            writer.WriteString("step_counterValue", string.Empty);
            writer.WriteBoolean("temperature", false);
            writer.WriteString("temperatureValue", string.Empty);
        });

        var aesResult = overridePlaylistAesKey != null
            ? KugouCrypto.PlaylistAesEncryptWithKey(deviceJson, overridePlaylistAesKey)
            : KugouCrypto.PlaylistAesEncrypt(deviceJson, _runtime);

        var pPayload = BuildJsonObject(writer =>
        {
            writer.WriteString("aes", aesResult.Key);
            if (userId == "0")
                writer.WriteNumber("uid", 0);
            else
                writer.WriteString("uid", userId);
            writer.WriteString("token", token);
        });
        var p = overrideRsaP ?? KugouCrypto.RsaPkcs1Encrypt(pPayload, _options.PlatformMode);

        var extraParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["part"] = "1",
            ["platid"] = "1",
            ["p"] = p,
        };

        var prepared = BuildCoreRequest(
            HttpMethod.Post,
            UserServiceHttpsBaseUrl,
            "/risk/v2/r_register_dev",
            extraParams,
            bodyJson: aesResult.CipherBase64,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: false,
            contentType: "text/plain",
            device: device);

        return prepared with { EphemeralSecretKey = aesResult.Key };
    }

    public KugouPreparedRequest BuildUserDetailRequest(string cookie)
    {
        var cookieMap = ParseCookieString(cookie);
        var token = GetOrDefault(cookieMap, "token", string.Empty);
        var userIdRaw = GetOrDefault(cookieMap, "userid", "0");
        _ = long.TryParse(userIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var userIdNum);
        var clientTimeSec = _runtime.UtcNow.ToUnixTimeSeconds();

        var pkPlain = BuildJsonObject(writer =>
        {
            writer.WriteString("token", token);
            writer.WriteNumber("clienttime", clientTimeSec);
        });
        var pk = KugouCrypto.RsaRawZeroRightPaddedEncrypt(pkPlain, _options.PlatformMode).ToUpperInvariant();

        var bodyJson = BuildJsonObject(writer =>
        {
            writer.WriteNumber("visit_time", clientTimeSec);
            writer.WriteNumber("usertype", 1);
            writer.WriteString("p", pk);
            writer.WriteNumber("userid", userIdNum);
        });

        return BuildCoreRequest(
            HttpMethod.Post,
            DefaultGatewayBaseUrl,
            "/v3/get_my_info",
            extraParams: new Dictionary<string, string>(StringComparer.Ordinal) { ["plat"] = "1" },
            bodyJson: bodyJson,
            cookie: cookieMap,
            encryptType: "android",
            encryptKey: false,
            extraHeaders: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-router"] = "usercenter.kugou.com",
            },
            contentType: "application/json");
    }

    public KugouPreparedRequest BuildUserVipDetailRequest(string cookie)
    {
        return BuildCoreRequest(
            HttpMethod.Get,
            VipHttpsBaseUrl,
            "/v1/get_union_vip",
            extraParams: new Dictionary<string, string>(StringComparer.Ordinal) { ["busi_type"] = "concept" },
            bodyJson: null,
            cookie: ParseCookieString(cookie),
            encryptType: "android",
            encryptKey: false);
    }

    public KugouPreparedRequest BuildUserVerifyRequest(string cookie)
    {
        return BuildCoreRequest(
            HttpMethod.Get,
            ResolveLegacyBaseUrl(LegacyTrackerHttpBaseUrl),
            "/v1/user_verify",
            extraParams: new Dictionary<string, string>(StringComparer.Ordinal) { ["module_id"] = "51" },
            bodyJson: null,
            cookie: ParseCookieString(cookie),
            encryptType: "android",
            encryptKey: false);
    }

    private KugouPreparedRequest BuildCoreRequest(
        HttpMethod method,
        string baseUrl,
        string path,
        IReadOnlyDictionary<string, string>? extraParams,
        string? bodyJson,
        IReadOnlyDictionary<string, string> cookie,
        string encryptType,
        bool encryptKey,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        string? contentType = null,
        KugouDeviceProfile? device = null)
    {
        var effectiveDevice = device ?? _deviceProvider();
        var dfid = GetOrDefault(cookie, "dfid", "-");
        var mid = effectiveDevice.Mid;
        var uuid = "-";
        var token = GetOrDefault(cookie, "token", string.Empty);
        var userId = GetOrDefault(cookie, "userid", string.Empty);
        var clientTime = _runtime.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dfid"] = dfid,
            ["mid"] = mid,
            ["uuid"] = uuid,
            ["appid"] = KugouCrypto.GetDefaultAppId(_options.PlatformMode).ToString(CultureInfo.InvariantCulture),
            ["clientver"] = KugouCrypto.GetDefaultClientVer(_options.PlatformMode).ToString(CultureInfo.InvariantCulture),
            ["clienttime"] = clientTime,
        };

        if (!string.IsNullOrEmpty(token))
            parameters["token"] = token;
        if (!string.IsNullOrEmpty(userId) && userId != "0")
            parameters["userid"] = userId;

        if (extraParams != null)
        {
            foreach (var (key, value) in extraParams)
                parameters[key] = value;
        }

        if (encryptKey)
        {
            var hash = parameters.TryGetValue("hash", out var h) ? h : string.Empty;
            var appId = int.TryParse(parameters["appid"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAppId)
                ? parsedAppId
                : KugouCrypto.GetDefaultAppId(_options.PlatformMode);
            var uid = parameters.TryGetValue("userid", out var u) ? u : null;
            parameters["key"] = KugouCrypto.SignKey(hash, parameters["mid"], uid, appId, _options.PlatformMode);
        }

        var signature = encryptType switch
        {
            "register" => KugouCrypto.SignatureRegisterParams(parameters),
            "web" => KugouCrypto.SignatureWebParams(parameters),
            _ => KugouCrypto.SignatureAndroidParams(parameters, bodyJson, _options.PlatformMode),
        };
        parameters["signature"] = signature;

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = DefaultUserAgent,
        };
        if (extraHeaders != null)
        {
            foreach (var (key, value) in extraHeaders)
                headers[key] = value;
        }
        headers["dfid"] = dfid;
        headers["clienttime"] = parameters["clienttime"];
        headers["mid"] = mid;
        headers["kg-rc"] = "1";
        headers["kg-thash"] = "5d816a0";
        headers["kg-rec"] = "1";
        headers["kg-rf"] = "B9EDA08A64250DEFFBCADDEE00F8F25F";

        var normalizedBase = baseUrl.TrimEnd('/');
        var queryString = string.Join(
            '&',
            parameters.Select(kvp =>
                $"{NativeHttpRequestSpec.EncodeUriComponent(kvp.Key)}={NativeHttpRequestSpec.EncodeUriComponent(kvp.Value)}"));
        var fullUrl = $"{normalizedBase}{path}?{queryString}";

        var spec = new NativeHttpRequestSpec
        {
            Method = method,
            Url = fullUrl,
            Headers = headers,
            Body = bodyJson,
            ContentType = contentType,
        };

        return new KugouPreparedRequest(spec, normalizedBase, path, parameters);
    }

    private string ResolveLegacyBaseUrl(string httpUrl)
        => _options.PreferHttpsForLegacyHttpEndpoints
            ? "https://" + httpUrl["http://".Length..]
            : httpUrl;

    private Dictionary<string, string> EnsureFallbackDfid(Dictionary<string, string> cookieMap)
    {
        if (!cookieMap.TryGetValue("dfid", out var existing) || string.IsNullOrWhiteSpace(existing))
            cookieMap["dfid"] = KugouCrypto.GenerateRandomString(24, _runtime);
        return cookieMap;
    }

    internal static Dictionary<string, string> ParseCookieString(string? cookie)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cookie))
            return result;

        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0)
                continue;
            var key = part[..idx].Trim();
            var value = part[(idx + 1)..].Trim();
            if (key.Length > 0 && value.Length > 0)
                result[key] = value;
        }

        return result;
    }

    private static string GetOrDefault(IReadOnlyDictionary<string, string> map, string key, string fallback)
        => map.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val) ? val : fallback;

    private static string NormalizeQuality(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
            return "128";
        return MagicQualities.Contains(quality, StringComparer.Ordinal)
            ? $"magic_{quality}"
            : quality;
    }

    private static string StripKugouPrefix(string trackId)
    {
        const string prefix = "kugou:";
        return trackId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trackId[prefix.Length..]
            : trackId;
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
}
