using System;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

public enum ApiFailureKind
{
    None,
    MissingApiKey,
    Authentication,
    Timeout,
    Network,
    RateLimited,
    Server,
    InvalidResponse,
    Unknown
}

public sealed record ApiFailureInfo(
    ApiFailureKind Kind,
    string Title,
    string Detail,
    string RecoveryHint)
{
    /// <summary>
    /// 平台过载（服务端回「访问量过大」）。分类仍是限流，但它逐次随机、紧接着重试通常就成功，
    /// 重试策略据此决定是否重试；账户限流、套餐到期等没有这个标记。
    /// </summary>
    public bool IsPlatformOverload { get; init; }

    /// <summary>
    /// 套餐已到期（服务端回「套餐已到期」）。供界面切换语言时保留针对「套餐 Key 与通用 Key 不通用」的提示，
    /// 避免退化成通用的「请求过于频繁」。
    /// </summary>
    public bool IsPlanExpired { get; init; }

    /// <summary>
    /// 从服务端 JSON 错误体里提取并清洗后的原始错误摘要（如额度上限恢复时间、模型不存在等），
    /// 供设置页测试连接与向导在通用标题之外透出具体原因。
    /// </summary>
    public string? ServerMessage { get; init; }

    public static ApiFailureInfo FromException(Exception ex)
    {
        if (ex is LlmApiException apiEx)
            return apiEx.Failure;

        if (ex is TaskCanceledException or TimeoutException)
        {
            return new ApiFailureInfo(
                ApiFailureKind.Timeout,
                "AI 响应超时",
                "AI 服务在限定时间内没有返回，可能是网络较慢或服务繁忙。",
                "稍后重试，或检查网络代理和防火墙设置。");
        }

        if (ex is HttpRequestException)
        {
            return new ApiFailureInfo(
                ApiFailureKind.Network,
                "无法连接 AI 服务",
                "请求没有成功发送到 AI 服务，通常是网络、DNS、代理或 TLS 连接问题。",
                "检查网络后重试。");
        }

        // 只有 Edge TTS 走 ClientWebSocket，WebSocket 异常必为语音服务失败；
        // 不落 Unknown 兜底（会显示"AI 服务异常"+英文原文，误导排查方向）。
        // 文案经 AppLanguage.T 自带双语，ForCurrentLanguage 对已匹配当前语言的
        // 文案直接放行，不会被 Kind 级英文模板覆盖
        if (ex is WebSocketException)
        {
            return new ApiFailureInfo(
                ApiFailureKind.Network,
                AppLanguage.T("语音服务连接失败", "Voice service connection failed"),
                AppLanguage.T("与在线语音合成服务的连接没有建立成功（握手被拒绝或网络中断）。",
                    "The connection to the online voice service could not be established (handshake rejected or interrupted)."),
                AppLanguage.T("检查系统时间、网络与代理后重试；持续失败可在设置里暂时关闭语音播报。",
                    "Check the system clock, network and proxy, then retry. If it keeps failing, disable voice playback in Settings for now."));
        }

        // 合成请求被接受却没有产出声音：常见原因是音色读不了台词的语言（实测英语音色遇
        // 中文台词即如此）或服务端临时异常。同样不得落 Unknown 兜底，把语音问题显示成 AI 服务故障
        if (ex is TtsEmptyAudioException)
        {
            return new ApiFailureInfo(
                ApiFailureKind.InvalidResponse,
                AppLanguage.T("语音服务没有返回音频", "Voice service returned no audio"),
                AppLanguage.T("合成服务接受了请求但没有产出声音，常见原因是所选音色读不了这段台词的语言，或服务端临时异常。",
                    "The voice service accepted the request but produced no sound. Common causes are a voice that cannot read the language of the text, or a temporary service issue."),
                AppLanguage.T("在「设置 → 主播与语音」里换一个音色或检查语音配置后重试；持续失败可暂时关闭语音播报。",
                    "Try another voice or check the voice settings under Settings → Host & voice; if it keeps failing, disable voice playback in Settings for now."));
        }

        return new ApiFailureInfo(
            ApiFailureKind.Unknown,
            "AI 服务异常",
            string.IsNullOrWhiteSpace(ex.Message) ? "发生未知错误。" : ex.Message,
            "稍后重试，或查看日志获取详细原因。");
    }

    public static ApiFailureInfo FromStatusCode(HttpStatusCode statusCode, string responseBody, string? secretInUse = null)
    {
        var body = string.IsNullOrWhiteSpace(responseBody) ? "无响应内容" : responseBody.Trim();
        var hasServerMessage = TryReadServerMessage(body, out var rawServerMessage);
        // JSON 转义可能将同一把密钥拆开。先提取解码后的消息，再用于分类、提示和诊断。
        if (hasServerMessage)
            rawServerMessage = RedactSecret(rawServerMessage, secretInUse);
        body = hasServerMessage && !string.IsNullOrEmpty(secretInUse)
            ? rawServerMessage : RedactSecret(body, secretInUse);
        if (statusCode == (HttpStatusCode)429)
            return FromRateLimit(hasServerMessage, rawServerMessage);

        var serverMessage = hasServerMessage ? SanitizeServerMessage(rawServerMessage) : null;
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ApiFailureInfo(
                ApiFailureKind.Authentication,
                "API Key 无效或未授权",
                "AI 服务拒绝了请求，通常是 API Key 缺失、填错、过期，或账号没有对应接口权限。",
                // 「测试连接」通过即自动保存：不能提示「先保存再测试」，那等于教人把没验证过的 Key 存进去
                "打开设置页检查 API Key 是否完整有效，重新填写后点击测试连接，验证通过会自动保存。")
            {
                ServerMessage = serverMessage
            },
            var code when (int)code >= 500 => new ApiFailureInfo(
                ApiFailureKind.Server,
                "AI 服务暂时不可用",
                $"AI 服务返回 {(int)statusCode}，服务端没有正常处理请求。",
                "稍后重试。")
            {
                ServerMessage = serverMessage
            },
            _ => new ApiFailureInfo(
                ApiFailureKind.InvalidResponse,
                $"AI 请求失败 ({(int)statusCode})",
                $"服务返回错误：{body}",
                "检查设置和日志后重试。")
            {
                ServerMessage = serverMessage
            }
        };
    }

    // 429 不只表示「请求太快」：智谱把平台过载、套餐到期、欠费也编码成 429（2026-12-04 实测 1305 / 1309）。
    // 过载与套餐到期靠「等一会儿」「检查账号额度」都解决不了，按服务端原话分开提示；认不出的保留限流口径。
    // 按原话认而不按错误码认：数字码在不同服务商之间会重复。分类仍是限流，但平台过载带专门标记：
    // 它逐次随机、紧接着重试通常就成功，重试策略据此重试；鉴权、账户限流等其余 4xx 不重试
    private static ApiFailureInfo FromRateLimit(bool hasMessage, string serverMessage)
    {
        if (hasMessage && serverMessage.Contains("访问量过大", StringComparison.Ordinal))
            return PlatformOverload();

        if (hasMessage && serverMessage.Contains("套餐已到期", StringComparison.Ordinal))
            return PlanExpired(serverMessage);

        return new ApiFailureInfo(
            ApiFailureKind.RateLimited,
            "AI 服务请求过于频繁",
            hasMessage ? $"AI 服务返回限流：{serverMessage}" : "AI 服务返回限流，短时间内请求太多或额度不足。",
            "稍等一会儿再试，或检查账号额度。")
        {
            ServerMessage = hasMessage ? SanitizeServerMessage(serverMessage) : null
        };
    }

    internal static ApiFailureInfo PlatformOverload() => new(
        ApiFailureKind.RateLimited,
        AppLanguage.T("AI 服务当前繁忙", "The AI service is busy right now"),
        AppLanguage.T("模型当前访问量过大（平台过载），与请求频率无关。",
            "The model is overloaded on the provider's side, not because of your request rate."),
        AppLanguage.T("稍等片刻再重试。", "Wait a little and try again."))
    {
        IsPlatformOverload = true
    };

    // 智谱官方原文是「您的 GLM Coding Plan 套餐已到期」。实测一把有效的套餐 Key 调通用端点也得到这句
    // （两类 Key 分开管理、互不通用）：先提示另建通用 Key，续订排在后面，免得套餐并未到期的用户白花钱
    internal static ApiFailureInfo PlanExpired(string? serverMessage = null) => new(
        ApiFailureKind.RateLimited,
        AppLanguage.T("AI 服务套餐已到期", "The AI plan has expired"),
        AppLanguage.T(
            string.IsNullOrWhiteSpace(serverMessage) ? "服务商提示当前 API Key 关联的套餐已到期。" : serverMessage,
            "The provider reports that the plan tied to this API key has expired."),
        AppLanguage.T(
            "套餐 Key 与通用 Key 不通用：在通用接口上使用 Coding Plan 之类的套餐 Key 也会出现这个提示，请另建一把通用 Key；若套餐确实已到期，再前往控制台续订。",
            "Plan keys and standard keys aren't interchangeable: using a plan key (such as GLM Coding Plan) on the standard endpoint gives this error too. Create a standard key instead; renew only if the plan has really expired."))
    {
        IsPlanExpired = true,
        ServerMessage = SanitizeServerMessage(serverMessage)
    };

    private const int MaxServerMessageLength = 200;

    // 防止第三方中转在 401/403 报错原文中回显明文 API Key（输入框本身掩码显示）
    private static readonly Regex RedactBearerRegex = new(
        @"\bBearer\s+[A-Za-z0-9._\-]{8,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex RedactApiKeyRegex = new(
        @"\bsk-[A-Za-z0-9_\-]{8,}\b|\b[A-Za-z0-9]{16,64}\.[A-Za-z0-9]{8,64}\b",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    /// <summary>将服务端原始错误摘要折叠为单行、脱敏回显的密钥并截断上限，防止撑爆或泄露到设置页状态条。</summary>
    internal static string? SanitizeServerMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var collapsed = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0)
            return null;

        collapsed = RedactBearerRegex.Replace(collapsed, "Bearer [redacted]");
        collapsed = RedactApiKeyRegex.Replace(collapsed, "[redacted]");

        return collapsed.Length <= MaxServerMessageLength
            ? collapsed
            : collapsed[..MaxServerMessageLength] + "…";
    }

    private const int MinSecretLength = 8;

    /// <summary>
    /// 服务端可能在报错原话里回显这次请求实际使用的密钥，而它的形状未必在上面的规则里
    /// （只认 sk- 开头与「长串.短串」两种）：按原样先抹掉，界面提示和落盘日志才都带不出去。
    /// 不足 8 个字符的值不当作密钥，免得把请求编号之类的短字符串也抹掉。
    /// </summary>
    internal static string RedactSecret(string? text, string? secretInUse)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        if (string.IsNullOrEmpty(secretInUse) || secretInUse.Length < MinSecretLength)
            return text;

        text = text.Replace(secretInUse, "[redacted]", StringComparison.Ordinal);
        // 报错正文可能被截断在密钥中间：结尾若留着密钥开头的一段，一并抹掉
        for (var length = Math.Min(secretInUse.Length - 1, text.Length); length >= MinSecretLength; length--)
        {
            if (text.EndsWith(secretInUse[..length], StringComparison.Ordinal))
                return text[..^length] + "[redacted]";
        }

        return text;
    }

    /// <summary>读取错误体里服务端原话的常见形态：error 为字符串、error.message、顶层 message。读不出返回假。</summary>
    internal static bool TryReadServerMessage(string responseBody, out string message)
    {
        message = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                    message = error.GetString() ?? string.Empty;
                else if (error.ValueKind == JsonValueKind.Object &&
                         error.TryGetProperty("message", out var nested) &&
                         nested.ValueKind == JsonValueKind.String)
                    message = nested.GetString() ?? string.Empty;
            }
            else if (root.TryGetProperty("message", out var top) && top.ValueKind == JsonValueKind.String)
            {
                message = top.GetString() ?? string.Empty;
            }

            message = message.Trim();
            return message.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static ApiFailureInfo MissingApiKey() => new(
        ApiFailureKind.MissingApiKey,
        "未配置 AI 服务 API Key",
        "当前没有可用于 AI 回复和语音合成的 API Key。",
        "打开设置页填写 API Key，保存后再测试连接。");
}

public sealed class LlmApiException : Exception
{
    public ApiFailureInfo Failure { get; }

    // Detail 可能含服务端回显，界面从 Failure 取详细提示；记录异常时只带本地生成的标题。
    public LlmApiException(ApiFailureInfo failure)
        : base(failure.Title)
    {
        Failure = failure;
    }

    public LlmApiException(ApiFailureInfo failure, Exception innerException)
        : base(failure.Title, innerException)
    {
        Failure = failure;
    }
}
