using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

public enum WeatherKind
{
    Sunny,
    Cloudy,
    Overcast,
    Rain,
    Snow,
    Thunder,
    Fog,
    Unknown
}

/// <summary>当前天气快照（描述文案与图标由 VM 层按 Kind 本地化）。</summary>
public sealed record WeatherInfo(WeatherKind Kind, double TemperatureC, string LocationName);

/// <summary>地点候选（城市搜索与 IP 定位共用；Name 为标准城市名）。</summary>
public sealed record GeoPlace(string Name, string Admin, string Country, double Latitude, double Longitude)
{
    /// <summary>候选列表展示行：省/州, 国家（空段省略）。</summary>
    public string AdminLine
    {
        get
        {
            var admin = string.IsNullOrWhiteSpace(Admin) ? string.Empty : Admin.Trim();
            var country = string.IsNullOrWhiteSpace(Country) ? string.Empty : Country.Trim();
            return admin.Length == 0 ? country
                : country.Length == 0 ? admin
                : $"{admin}, {country}";
        }
    }
}

/// <summary>
/// 天气取数（docs/plans/2026-09-17-weather-calendar-design.md §3）：优先用已选地点的
/// 经纬度直取，其次城市名经 Open-Meteo geocoding 转坐标，否则 ip-api.com IP 粗定位；
/// Open-Meteo current 预报。纯展示增强：任一步失败返回 null 不抛，调用方隐藏图标即可。
/// </summary>
public interface IWeatherService
{
    /// <summary>
    /// 获取当前天气（30 分钟内存缓存）。latitude/longitude 在时跳过 geocoding 直取，
    /// 此时 city 仅作 LocationName 展示；两者皆空且 city 非空走 geocoding，全空走 IP 定位。
    /// </summary>
    Task<WeatherInfo?> GetWeatherAsync(string? city, double? latitude, double? longitude, CancellationToken cancellationToken);

    /// <summary>按名称搜索地点候选（Open-Meteo geocoding，≤5 条，显示语言跟随界面）；null=网络/解析失败，空列表=无匹配。</summary>
    Task<IReadOnlyList<GeoPlace>?> SearchPlacesAsync(string query, CancellationToken cancellationToken);

    /// <summary>按网络 IP 粗定位（ip-api，城市粒度）；失败返回 null。</summary>
    Task<GeoPlace?> LocateByIpAsync(CancellationToken cancellationToken);
}

public sealed class WeatherService : IWeatherService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(8);

    private readonly HttpClient _http;
    private readonly object _cacheGate = new();
    private string? _cacheKey;
    private WeatherInfo? _cached;
    private DateTime _cachedAt;

    public WeatherService(HttpClient http)
    {
        _http = http;
    }

    public async Task<WeatherInfo?> GetWeatherAsync(string? city, double? latitude, double? longitude, CancellationToken cancellationToken)
    {
        var lang = AppLanguage.Current == "en" ? "en" : "zh";
        var hasCoords = latitude is not null && longitude is not null;
        var cityKey = string.IsNullOrWhiteSpace(city) ? "$auto" : city.Trim();
        var key = hasCoords
            ? $"{lang}|geo:{latitude!.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)},{longitude!.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}|{cityKey}"
            : $"{lang}|{cityKey}";
        lock (_cacheGate)
        {
            if (_cached != null && _cacheKey == key && DateTime.Now - _cachedAt < CacheTtl)
                return _cached;
        }

        var result = await TryGetWeatherAsync(city, latitude, longitude, cancellationToken);
        if (result != null)
        {
            lock (_cacheGate)
            {
                _cacheKey = key;
                _cached = result;
                _cachedAt = DateTime.Now;
            }
        }
        return result;
    }

    private async Task<WeatherInfo?> TryGetWeatherAsync(string? city, double? latitude, double? longitude, CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(OverallTimeout);

            double lat, lon;
            string locationName;
            if (latitude is not null && longitude is not null)
            {
                // 已选地点自带坐标（设置页候选点选/定位落定）：跳过 geocoding 直取
                lat = latitude.Value;
                lon = longitude.Value;
                locationName = string.IsNullOrWhiteSpace(city) ? AppLanguage.T("当前位置", "Current location") : city.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(city))
            {
                var geo = await GeocodeAsync(city.Trim(), timeoutCts.Token);
                if (geo == null)
                    return null;
                (lat, lon, locationName) = geo.Value;
            }
            else
            {
                var located = await LocateByIpAsync(timeoutCts.Token);
                if (located == null)
                    return null;
                (lat, lon, locationName) = (located.Latitude, located.Longitude, located.Name);
            }

            var url = $"https://api.open-meteo.com/v1/forecast?latitude={lat.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}" +
                      $"&longitude={lon.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}" +
                      "&current=weather_code,temperature_2m&timezone=auto";
            using var response = await _http.GetAsync(url, timeoutCts.Token);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeoutCts.Token));
            if (!doc.RootElement.TryGetProperty("current", out var current))
                return null;

            var code = current.TryGetProperty("weather_code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
                ? codeEl.GetInt32()
                : -1;
            var temperature = current.TryGetProperty("temperature_2m", out var tempEl) && tempEl.ValueKind == JsonValueKind.Number
                ? tempEl.GetDouble()
                : double.NaN;

            return new WeatherInfo(MapKind(code), temperature, locationName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 天气是展示增强：失败静默（Log.Debug），下次刷新自动重试
            Serilog.Log.Debug(ex, "Weather fetch failed");
            return null;
        }
    }

    private async Task<(double Lat, double Lon, string Name)?> GeocodeAsync(string city, CancellationToken cancellationToken)
    {
        var places = await SearchPlacesAsync(city, cancellationToken);
        if (places is not { Count: > 0 })
            return null;
        var first = places[0];
        return (first.Latitude, first.Longitude, first.Name);
    }

    /// <summary>按名称搜索地点候选；查询语言跟随界面语言，当前语言无结果时跨语言回查并通过 id 取目标语言译名；null=网络/解析失败，空列表=无匹配。</summary>
    public async Task<IReadOnlyList<GeoPlace>?> SearchPlacesAsync(string query, CancellationToken cancellationToken)
    {
        var apiLang = AppLanguage.Current == "en" ? "en" : "zh";
        var primary = await SearchPlacesRawAsync(query, apiLang, cancellationToken);
        if (primary == null)
            return null;
        if (primary.Count > 0)
            return primary.Select(x => x.Place).ToList();

        // Open-Meteo v1/search 的 language 参数会过滤对应语种索引（例如 language=en 时查 "成都" 返回空）；
        // 用另一语种检索拿到 GeoNames id，再调 v1/get?id=...&language={apiLang} 取回目标语言地名。
        var fallbackLang = apiLang == "en" ? "zh" : "en";
        var fallback = await SearchPlacesRawAsync(query, fallbackLang, cancellationToken);
        if (fallback is not { Count: > 0 })
            return Array.Empty<GeoPlace>();

        var resolved = await Task.WhenAll(fallback.Select(async item =>
        {
            if (item.Id is { } id)
            {
                var localized = await GetPlaceByIdAsync(id, query, apiLang, cancellationToken);
                if (localized != null)
                    return localized;
            }
            return item.Place;
        }));
        return resolved;
    }

    private async Task<List<(int? Id, GeoPlace Place)>?> SearchPlacesRawAsync(string query, string apiLang, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(query)}&count=5&language={apiLang}";
            using var response = await _http.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array)
                return new List<(int? Id, GeoPlace Place)>();

            var places = new List<(int? Id, GeoPlace Place)>();
            foreach (var item in results.EnumerateArray())
            {
                if (ParseGeoPlace(item, query, normalizeSimplified: apiLang == "zh") is not { } parsed)
                    continue;
                places.Add(parsed);
            }
            return places;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Place search failed for {Query} ({Language})", query, apiLang);
            return null;
        }
    }

    private async Task<GeoPlace?> GetPlaceByIdAsync(int id, string fallbackQuery, string apiLang, CancellationToken cancellationToken)
    {
        try
        {
            var url = $"https://geocoding-api.open-meteo.com/v1/get?id={id}&language={apiLang}";
            using var response = await _http.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return ParseGeoPlace(doc.RootElement, fallbackQuery, normalizeSimplified: apiLang == "zh")?.Place;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Place lookup failed for id {Id} ({Language})", id, apiLang);
            return null;
        }
    }

    private static (int? Id, GeoPlace Place)? ParseGeoPlace(JsonElement item, string fallbackName, bool normalizeSimplified = false)
    {
        if (!item.TryGetProperty("latitude", out var lat) || lat.ValueKind != JsonValueKind.Number ||
            !item.TryGetProperty("longitude", out var lon) || lon.ValueKind != JsonValueKind.Number)
            return null;
        int? id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var idVal)
            ? idVal
            : null;
        var name = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString() ?? fallbackName
            : fallbackName;
        // admin1 是省/州，admin2 是市（与 name 大概率重复），取 admin1 + country 区分重名城市
        var admin = item.TryGetProperty("admin1", out var adminEl) && adminEl.ValueKind == JsonValueKind.String
            ? adminEl.GetString() ?? string.Empty
            : string.Empty;
        var country = item.TryGetProperty("country", out var countryEl) && countryEl.ValueKind == JsonValueKind.String
            ? countryEl.GetString() ?? string.Empty
            : string.Empty;
        if (normalizeSimplified)
        {
            name = NormalizeSimplifiedChinesePlace(name);
            admin = NormalizeSimplifiedChinesePlace(admin);
            country = NormalizeSimplifiedChinesePlace(country);
        }
        return (id, new GeoPlace(name, admin, country, lat.GetDouble(), lon.GetDouble()));
    }

    /// <summary>按网络 IP 粗定位（城市粒度）；失败返回 null。</summary>
    public async Task<GeoPlace?> LocateByIpAsync(CancellationToken cancellationToken)
    {
        GeoPlace? place = null;
        try
        {
            place = await LocateViaIpApiAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // 多半是 Android：那边关闭了明文流量，见下
            Serilog.Log.Debug(ex, "ip-api locate failed, falling back to ipwho.is");
        }

        return place ?? await LocateViaIpWhoAsync(cancellationToken);
    }

    // 明文 HTTP 是上游限制的明知取舍：ip-api 免费版仅支持 HTTP（HTTPS 需付费），
    // 暴露面为经未加密信道返回的 lat/lon/城市名（仅天气展示定位，无凭据）；
    // 中间人最多篡改天气定位的展示，不影响其余任何链路。
    // Android 关闭了明文流量，这一家在那边必然失败，所以定位不到时退到支持 HTTPS 的另一家。
    private async Task<GeoPlace?> LocateViaIpApiAsync(CancellationToken cancellationToken)
    {
        var lang = AppLanguage.Current == "en" ? "en" : "zh-CN";
        var url = $"http://ip-api.com/json?fields=status,lat,lon,city,regionName,country&lang={lang}";
        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = doc.RootElement;
        if (!root.TryGetProperty("status", out var status) ||
            status.GetString() != "success" ||
            !root.TryGetProperty("lat", out var lat) || lat.ValueKind != JsonValueKind.Number ||
            !root.TryGetProperty("lon", out var lon) || lon.ValueKind != JsonValueKind.Number)
            return null;

        string GetString(string prop) => root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
        var city = GetString("city");
        var region = GetString("regionName");
        var country = GetString("country");
        if (AppLanguage.Current != "en")
        {
            city = NormalizeSimplifiedChinesePlace(city);
            region = NormalizeSimplifiedChinesePlace(region);
            country = NormalizeSimplifiedChinesePlace(country);
        }
        return new GeoPlace(
            string.IsNullOrWhiteSpace(city) ? AppLanguage.T("当前位置", "Current location") : city,
            region,
            country,
            lat.GetDouble(),
            lon.GetDouble());
    }

    // 另一家支持 HTTPS 的 IP 定位：success 为真才带 latitude/longitude，地名默认英文，lang=zh-CN 时是中文
    private async Task<GeoPlace?> LocateViaIpWhoAsync(CancellationToken cancellationToken)
    {
        var url = AppLanguage.Current == "en" ? "https://ipwho.is/" : "https://ipwho.is/?lang=zh-CN";
        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = doc.RootElement;
        if (!root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("latitude", out var lat) || lat.ValueKind != JsonValueKind.Number ||
            !root.TryGetProperty("longitude", out var lon) || lon.ValueKind != JsonValueKind.Number)
            return null;

        string GetString(string prop) => root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
        var city = GetString("city");
        var region = GetString("region");
        var country = GetString("country");
        if (AppLanguage.Current != "en")
        {
            city = NormalizeSimplifiedChinesePlace(city);
            region = NormalizeSimplifiedChinesePlace(region);
            country = NormalizeSimplifiedChinesePlace(country);
        }
        return new GeoPlace(
            string.IsNullOrWhiteSpace(city) ? AppLanguage.T("当前位置", "Current location") : city,
            region,
            country,
            lat.GetDouble(),
            lon.GetDouble());
    }

    /// <summary>
    /// 上游地理编码（Open-Meteo GeoNames）与 IP 定位服务在中文模式下偶发返回繁体地名（如「臺北市」「廣東」「中國」）。
    /// 此处将常见地名中的繁体字规范为简体中文；无繁体字时零分配原样返回。
    /// </summary>
    internal static string NormalizeSimplifiedChinesePlace(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var firstChanged = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (ToSimplifiedPlaceChar(text[i]) != text[i])
            {
                firstChanged = i;
                break;
            }
        }
        if (firstChanged < 0)
            return text;

        var buffer = text.ToCharArray();
        for (var i = firstChanged; i < buffer.Length; i++)
            buffer[i] = ToSimplifiedPlaceChar(buffer[i]);
        return new string(buffer);
    }

    // 常用地名繁简对照表（覆盖国内及港澳台常见县市与主要海外译名，非全量繁简字库；
    // 需结合语境区分的多对一字如「著」「乾」刻意不纳入）
    private static char ToSimplifiedPlaceChar(char ch) => ch switch
    {
        '亞' => '亚', '產' => '产', '親' => '亲', '億' => '亿', '從' => '从', '倫' => '伦', '偉' => '伟',
        '傳' => '传', '傷' => '伤', '優' => '优', '儲' => '储', '內' => '内', '兩' => '两', '冊' => '册',
        '軍' => '军', '農' => '农', '凱' => '凯', '別' => '别', '創' => '创', '劃' => '划', '劇' => '剧',
        '劉' => '刘', '劍' => '剑', '劑' => '剂', '動' => '动', '務' => '务', '勝' => '胜', '勞' => '劳',
        '勢' => '势', '匯' => '汇', '區' => '区', '協' => '协', '華' => '华', '衛' => '卫', '廠' => '厂',
        '歷' => '历', '縣' => '县', '參' => '参', '雙' => '双', '發' => '发', '變' => '变', '敘' => '叙',
        '臺' => '台', '葉' => '叶', '號' => '号', '吳' => '吴', '員' => '员', '響' => '响', '啟' => '启',
        '單' => '单', '團' => '团', '園' => '园', '圍' => '围', '國' => '国', '圖' => '图', '愛' => '爱',
        '圓' => '圆', '聖' => '圣', '場' => '场', '塊' => '块', '堅' => '坚', '報' => '报', '塗' => '涂',
        '壽' => '寿', '夢' => '梦', '夾' => '夹', '奧' => '奥', '孫' => '孙', '學' => '学', '實' => '实',
        '寧' => '宁', '寬' => '宽', '寶' => '宝', '對' => '对', '導' => '导', '層' => '层', '岡' => '冈',
        '崗' => '岗', '島' => '岛', '峽' => '峡', '嵐' => '岚', '嶺' => '岭', '嶽' => '岳', '嶼' => '屿',
        '巖' => '岩', '師' => '师', '帶' => '带', '廣' => '广', '莊' => '庄', '慶' => '庆', '庫' => '库',
        '應' => '应', '廟' => '庙', '開' => '开', '異' => '异', '張' => '张', '強' => '强', '歸' => '归',
        '復' => '复', '懷' => '怀', '恆' => '恒', '憲' => '宪', '戰' => '战', '戶' => '户', '揚' => '扬',
        '撫' => '抚', '據' => '据', '數' => '数', '斷' => '断', '晉' => '晋', '曉' => '晓', '暉' => '晖',
        '暢' => '畅', '會' => '会', '東' => '东', '條' => '条', '楊' => '杨', '楓' => '枫', '業' => '业',
        '極' => '极', '樂' => '乐', '樓' => '楼', '標' => '标', '樞' => '枢', '樹' => '树', '橋' => '桥',
        '機' => '机', '橫' => '横', '櫻' => '樱', '歐' => '欧', '歡' => '欢', '歲' => '岁', '氣' => '气',
        '漢' => '汉', '澤' => '泽', '濟' => '济', '濱' => '滨', '濰' => '潍', '瀋' => '沈', '瀘' => '泸',
        '滄' => '沧', '涇' => '泾', '滬' => '沪', '溫' => '温', '湯' => '汤', '溝' => '沟', '準' => '准',
        '滿' => '满', '漁' => '渔', '漲' => '涨', '潛' => '潜', '潤' => '润', '潯' => '浔', '瀾' => '澜',
        '灣' => '湾', '烏' => '乌', '煙' => '烟', '煥' => '焕', '營' => '营', '爐' => '炉', '爲' => '为',
        '爾' => '尔', '牆' => '墙', '獨' => '独', '瑪' => '玛', '環' => '环', '瑤' => '瑶', '瓊' => '琼',
        '畢' => '毕', '畫' => '画', '當' => '当', '疊' => '叠', '盧' => '卢', '盤' => '盘', '眾' => '众',
        '碩' => '硕', '礦' => '矿', '碼' => '码', '磚' => '砖', '磯' => '矶', '礎' => '础', '禮' => '礼',
        '祿' => '禄', '禪' => '禅', '離' => '离', '穀' => '谷', '積' => '积', '穩' => '稳', '競' => '竞',
        '筆' => '笔', '築' => '筑', '簡' => '简', '粵' => '粤', '紅' => '红', '約' => '约', '級' => '级',
        '紀' => '纪', '納' => '纳', '純' => '纯', '細' => '细', '紹' => '绍', '終' => '终', '組' => '组',
        '經' => '经', '結' => '结', '統' => '统', '絲' => '丝', '綏' => '绥', '維' => '维', '綿' => '绵',
        '網' => '网', '綸' => '纶', '綠' => '绿', '緯' => '纬', '緬' => '缅', '編' => '编', '緣' => '缘',
        '總' => '总', '績' => '绩', '織' => '织', '繪' => '绘', '繼' => '继', '續' => '续', '羅' => '罗',
        '義' => '义', '習' => '习', '聯' => '联', '聲' => '声', '聽' => '听', '肅' => '肃', '騰' => '腾',
        '臨' => '临', '與' => '与', '興' => '兴', '舉' => '举', '舊' => '旧', '艦' => '舰', '節' => '节',
        '範' => '范', '萊' => '莱', '萬' => '万', '蒼' => '苍', '蓋' => '盖', '蓮' => '莲', '蔣' => '蒋',
        '蔭' => '荫', '蕩' => '荡', '蕪' => '芜', '蕭' => '萧', '薩' => '萨', '藍' => '蓝', '蘇' => '苏',
        '蘭' => '兰', '蘆' => '芦', '處' => '处', '閩' => '闽', '蠻' => '蛮', '衝' => '冲', '裝' => '装',
        '裡' => '里', '補' => '补', '見' => '见', '觀' => '观', '覺' => '觉', '覽' => '览', '譽' => '誉',
        '設' => '设', '許' => '许', '訪' => '访', '評' => '评', '詞' => '词', '試' => '试', '詩' => '诗',
        '誠' => '诚', '話' => '话', '詳' => '详', '語' => '语', '說' => '说', '調' => '调', '談' => '谈',
        '諾' => '诺', '讀' => '读', '讓' => '让', '豐' => '丰', '貝' => '贝', '貞' => '贞', '財' => '财',
        '貢' => '贡', '貨' => '货', '貫' => '贯', '貴' => '贵', '貿' => '贸', '賀' => '贺', '資' => '资',
        '賓' => '宾', '賞' => '赏', '賢' => '贤', '質' => '质', '賴' => '赖', '賽' => '赛', '贊' => '赞',
        '贛' => '赣', '趙' => '赵', '躍' => '跃', '車' => '车', '軒' => '轩', '載' => '载', '輔' => '辅',
        '輕' => '轻', '輝' => '辉', '輪' => '轮', '輸' => '输', '轉' => '转', '轄' => '辖', '辦' => '办',
        '邊' => '边', '遼' => '辽', '達' => '达', '遷' => '迁', '選' => '选', '遺' => '遗', '鄧' => '邓',
        '鄭' => '郑', '鄰' => '邻', '鄴' => '邺', '鄆' => '郓', '鄉' => '乡', '鄒' => '邹', '鄔' => '邬',
        '醫' => '医', '釋' => '释', '鐘' => '钟', '鋼' => '钢', '欽' => '钦', '鈞' => '钧', '鈴' => '铃',
        '鐵' => '铁', '銀' => '银', '銅' => '铜', '銘' => '铭', '鋁' => '铝', '鋒' => '锋', '錦' => '锦',
        '錫' => '锡', '錄' => '录', '鍾' => '钟', '鎮' => '镇', '鏡' => '镜', '鏈' => '链', '鑽' => '钻',
        '長' => '长', '門' => '门', '閃' => '闪', '閉' => '闭', '問' => '问', '閒' => '闲', '間' => '间',
        '閔' => '闵', '閘' => '闸', '閣' => '阁', '閱' => '阅', '閻' => '阎', '關' => '关', '陸' => '陆',
        '陽' => '阳', '陰' => '阴', '陳' => '陈', '陝' => '陕', '際' => '际', '隴' => '陇', '雜' => '杂',
        '難' => '难', '雲' => '云', '電' => '电', '霧' => '雾', '靈' => '灵', '靜' => '静', '韓' => '韩',
        '韻' => '韵', '頂' => '顶', '項' => '项', '順' => '顺', '須' => '须', '頌' => '颂', '領' => '领',
        '頭' => '头', '頻' => '频', '題' => '题', '額' => '额', '顏' => '颜', '願' => '愿', '類' => '类',
        '顧' => '顾', '顯' => '显', '風' => '风', '飄' => '飘', '飛' => '飞', '館' => '馆', '餘' => '余',
        '饒' => '饶', '馬' => '马', '馳' => '驰', '驅' => '驱', '駐' => '驻', '駝' => '驼', '駕' => '驾',
        '駿' => '骏', '騎' => '骑', '騷' => '骚', '驗' => '验', '驛' => '驿', '體' => '体', '髮' => '发',
        '鬱' => '郁', '魚' => '鱼', '魯' => '鲁', '鮮' => '鲜', '鮑' => '鲍', '鯉' => '鲤', '鯨' => '鲸',
        '鳥' => '鸟', '鳳' => '凤', '鳴' => '鸣', '鴉' => '鸦', '鴨' => '鸭', '鴻' => '鸿', '鵝' => '鹅',
        '鶴' => '鹤', '鷹' => '鹰', '鹽' => '盐', '麗' => '丽', '麥' => '麦', '黃' => '黄', '點' => '点',
        '黨' => '党', '齊' => '齐', '齡' => '龄', '龍' => '龙', '龔' => '龚', '龜' => '龟', '廈' => '厦',
        '紐' => '纽', '無' => '无', '連' => '连', '雞' => '鸡', '運' => '运', '棗' => '枣', '婁' => '娄',
        '隨' => '随', '鄖' => '郧', '頓' => '顿', '買' => '买', '裏' => '里', '兒' => '儿', '線' => '线',
        '衞' => '卫', '徵' => '征', '廳' => '厅',
        _ => ch
    };

    /// <summary>WMO weather code → 图标类别。</summary>
    internal static WeatherKind MapKind(int code) => code switch
    {
        0 => WeatherKind.Sunny,
        1 or 2 => WeatherKind.Cloudy,
        3 => WeatherKind.Overcast,
        45 or 48 => WeatherKind.Fog,
        >= 51 and <= 67 => WeatherKind.Rain,      // 毛毛雨/雨
        >= 71 and <= 77 => WeatherKind.Snow,
        >= 80 and <= 82 => WeatherKind.Rain,      // 阵雨
        85 or 86 => WeatherKind.Snow,             // 阵雪
        >= 95 and <= 99 => WeatherKind.Thunder,
        _ => WeatherKind.Unknown
    };
}
