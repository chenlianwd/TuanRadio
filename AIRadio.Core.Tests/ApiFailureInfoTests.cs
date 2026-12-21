using System;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class ApiFailureInfoTests
{
    [Fact]
    public void FromException_TaskCanceled_ReturnsTimeout()
    {
        var result = ApiFailureInfo.FromException(new TaskCanceledException());
        Assert.Equal(ApiFailureKind.Timeout, result.Kind);
    }

    [Fact]
    public void FromException_TimeoutException_ReturnsTimeout()
    {
        var result = ApiFailureInfo.FromException(new TimeoutException());
        Assert.Equal(ApiFailureKind.Timeout, result.Kind);
    }

    [Fact]
    public void FromException_HttpRequestException_ReturnsNetwork()
    {
        var result = ApiFailureInfo.FromException(new HttpRequestException("Connection refused"));
        Assert.Equal(ApiFailureKind.Network, result.Kind);
    }

    [Fact]
    public void FromException_LlmApiException_ReturnsFailure()
    {
        var inner = new ApiFailureInfo(ApiFailureKind.Authentication, "Auth failed", "detail", "hint");
        var result = ApiFailureInfo.FromException(new LlmApiException(inner));
        Assert.Equal(ApiFailureKind.Authentication, result.Kind);
        Assert.Equal("Auth failed", result.Title);
    }

    [Fact]
    public void FromException_UnknownException_ReturnsUnknown()
    {
        var result = ApiFailureInfo.FromException(new InvalidOperationException("something broke"));
        Assert.Equal(ApiFailureKind.Unknown, result.Kind);
    }

    // Edge TTS 的 403 握手失败是 WebSocketException：不得落入 Unknown 兜底
    // 显示"AI 服务异常"+英文原文（把语音服务故障误导成 AI 服务故障）
    [Fact]
    public void FromException_WebSocketException_ReturnsVoiceServiceFailure()
    {
        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            var result = ApiFailureInfo.FromException(
                new WebSocketException("The server returned status code '403' when status code '101' was expected."));

            Assert.Equal(ApiFailureKind.Network, result.Kind);
            Assert.Equal("语音服务连接失败", result.Title);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public void FromException_WebSocketException_EnglishTitleSurvivesKindLocalization()
    {
        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("en");
            var result = ApiFailureInfo.FromException(new WebSocketException("handshake rejected"));

            // 自带双语的文案经 ForCurrentLanguage 应原样放行，不被 Network Kind 的
            // 英文模板（"Can't connect to the AI service"）覆盖
            var localized = ApiFailureLocalization.ForCurrentLanguage(result);
            Assert.Equal("Voice service connection failed", localized.Title);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    // 合成请求被接受却没有产出声音：不得落入 Unknown 兜底显示"AI 服务异常"
    [Fact]
    public void FromException_TtsEmptyAudioException_ReturnsVoiceServiceFailure()
    {
        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            var result = ApiFailureInfo.FromException(
                new TtsEmptyAudioException("Edge TTS returned empty audio after retry"));

            Assert.Equal(ApiFailureKind.InvalidResponse, result.Kind);
            Assert.Equal("语音服务没有返回音频", result.Title);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public void FromException_TtsEmptyAudioException_EnglishTitleSurvivesKindLocalization()
    {
        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("en");
            var result = ApiFailureInfo.FromException(new TtsEmptyAudioException("Edge TTS returned empty audio"));

            // 自带双语的文案经 ForCurrentLanguage 应原样放行，不被 InvalidResponse Kind 的
            // 英文模板（"Invalid AI service response"）覆盖
            var localized = ApiFailureLocalization.ForCurrentLanguage(result);
            Assert.Equal("Voice service returned no audio", localized.Title);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public void FromStatusCode_Unauthorized_ReturnsAuthentication()
    {
        var result = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized, "");
        Assert.Equal(ApiFailureKind.Authentication, result.Kind);
    }

    [Fact]
    public void FromStatusCode_Forbidden_ReturnsAuthentication()
    {
        var result = ApiFailureInfo.FromStatusCode(HttpStatusCode.Forbidden, "");
        Assert.Equal(ApiFailureKind.Authentication, result.Kind);
    }

    [Fact]
    public void FromStatusCode_TooManyRequests_ReturnsRateLimited()
    {
        var result = ApiFailureInfo.FromStatusCode((HttpStatusCode)429, "");
        Assert.Equal(ApiFailureKind.RateLimited, result.Kind);
    }

    // 429 不只是「请求太快」：智谱把平台过载、套餐到期也编码成 429（2026-12-04 实测 1305 / 1309）。
    // 这两种靠「等一会儿」「检查额度」都解决不了，必须按服务端原话分开提示
    [Fact]
    public void FromStatusCode_PlatformOverload_SaysBusyInsteadOfRateLimited()
    {
        var result = ApiFailureInfo.FromStatusCode((HttpStatusCode)429,
            "{\"error\":{\"code\":\"1305\",\"message\":\"该模型当前访问量过大，请您稍后再试\"}}");

        // 分类仍是限流，但带「平台过载」标记：重试策略据此重试（逐次随机，紧接着重试通常成功）
        Assert.Equal(ApiFailureKind.RateLimited, result.Kind);
        Assert.True(result.IsPlatformOverload);
        Assert.Equal("AI 服务当前繁忙", result.Title);
        Assert.Contains("与请求频率无关", result.Detail);
    }

    [Fact]
    public void FromStatusCode_PlatformOverload_StaysSpecificInEnglish()
    {
        var original = AppLanguage.Current;
        AppLanguage.Apply("en");
        try
        {
            var result = ApiFailureInfo.FromStatusCode((HttpStatusCode)429,
                "{\"error\":{\"code\":\"1305\",\"message\":\"该模型当前访问量过大，请您稍后再试\"}}");

            var localized = ApiFailureLocalization.ForCurrentLanguage(result);
            Assert.Equal("The AI service is busy right now", localized.Title);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    // 官方原文是「您的 GLM Coding Plan 套餐已到期」。2026-12-04 实测：一把有效的套餐 Key 调通用端点
    // 也得到这句（两类 Key 分开管理、互不通用）。只提示「去续订」会让套餐并未到期的用户白花钱，
    // 必须先点明套餐 Key 与通用 Key 不通用
    [Fact]
    public void FromStatusCode_ExpiredPlan_MentionsPlanKeysAreNotInterchangeable_BeforeRenewal()
    {
        var result = ApiFailureInfo.FromStatusCode((HttpStatusCode)429,
            "{\"error\":{\"code\":\"1309\",\"message\":\"您的GLM Coding Plan套餐已到期，暂无法使用，前往官方续订后即可恢复https://bigmodel.cn/claude-code。\"}}");

        Assert.Equal(ApiFailureKind.RateLimited, result.Kind);
        Assert.False(result.IsPlatformOverload);
        Assert.Equal("AI 服务套餐已到期", result.Title);
        Assert.Contains("不通用", result.RecoveryHint);
        Assert.Contains("续订", result.RecoveryHint);
        // 服务端原话带着续订入口，原样保留
        Assert.Contains("https://bigmodel.cn/claude-code", result.Detail);
    }

    // 「测试连接」通过即自动保存。提示「重新填写并保存后再测试」等于教人把没验证过的 Key 存进去，
    // 「免费开启」向导沿用这条提示时尤其如此：存进去的那一刻向导卡片与状态栏引导都会消失
    [Fact]
    public void FromStatusCode_InvalidKey_TellsUserToTestBeforeItSaves()
    {
        var result = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized,
            "{\"error\":{\"code\":\"1000\",\"message\":\"身份验证失败。\"}}");

        Assert.Equal(ApiFailureKind.Authentication, result.Kind);
        Assert.Contains("自动保存", result.RecoveryHint);
        Assert.DoesNotContain("并保存", result.RecoveryHint);

        var original = AppLanguage.Current;
        AppLanguage.Apply("en");
        try
        {
            var localized = ApiFailureLocalization.ForCurrentLanguage(result);
            Assert.Contains("saves automatically", localized.RecoveryHint);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public void FromStatusCode_AccountRateLimit_KeepsGenericWordingAndCarriesServerMessage()
    {
        var result = ApiFailureInfo.FromStatusCode((HttpStatusCode)429,
            "{\"error\":{\"code\":\"1302\",\"message\":\"您的账户已达到速率限制，请您控制请求频率\"}}");

        Assert.Equal(ApiFailureKind.RateLimited, result.Kind);
        Assert.False(result.IsPlatformOverload);
        Assert.Equal("AI 服务请求过于频繁", result.Title);
        Assert.Contains("您的账户已达到速率限制", result.Detail);
    }

    [Theory]
    [InlineData("{\"error\":\"Rate limit reached for requests\"}", "Rate limit reached for requests")]
    [InlineData("{\"message\":\"Too many requests\"}", "Too many requests")]
    [InlineData("{\"error\":{\"message\":\"quota exceeded\"}}", "quota exceeded")]
    [InlineData("<html>429</html>", null)]      // 非 JSON 响应：读不出原话就沿用固定文案
    [InlineData("", null)]
    public void FromStatusCode_RateLimit_ReadsServerMessageWhenPresent(string body, string? expectedMessage)
    {
        var result = ApiFailureInfo.FromStatusCode((HttpStatusCode)429, body);

        Assert.Equal(ApiFailureKind.RateLimited, result.Kind);
        if (expectedMessage is null)
            Assert.Equal("AI 服务返回限流，短时间内请求太多或额度不足。", result.Detail);
        else
            Assert.Equal($"AI 服务返回限流：{expectedMessage}", result.Detail);
    }

    [Fact]
    public void FromStatusCode_ServerError_ReturnsServer()
    {
        var result = ApiFailureInfo.FromStatusCode(HttpStatusCode.InternalServerError, "");
        Assert.Equal(ApiFailureKind.Server, result.Kind);
    }

    [Fact]
    public void FromStatusCode_BadRequest_ReturnsInvalidResponse()
    {
        var result = ApiFailureInfo.FromStatusCode(HttpStatusCode.BadRequest, "bad request");
        Assert.Equal(ApiFailureKind.InvalidResponse, result.Kind);
    }

    [Fact]
    public void MissingApiKey_ReturnsCorrectKind()
    {
        var result = ApiFailureInfo.MissingApiKey();
        Assert.Equal(ApiFailureKind.MissingApiKey, result.Kind);
    }

    [Fact]
    public void ForCurrentLanguage_PreservesPlatformOverloadAndPlanExpired_WhenLanguageSwitches()
    {
        var original = AppLanguage.Current;
        AppLanguage.Apply("zh");
        try
        {
            var overload = ApiFailureInfo.FromStatusCode((HttpStatusCode)429,
                "{\"error\":{\"code\":\"1305\",\"message\":\"该模型当前访问量过大，请您稍后再试\"}}");
            var expired = ApiFailureInfo.FromStatusCode((HttpStatusCode)429,
                "{\"error\":{\"code\":\"1309\",\"message\":\"您的GLM Coding Plan套餐已到期\"}}");

            AppLanguage.Apply("en");

            var localizedOverload = ApiFailureLocalization.ForCurrentLanguage(overload);
            Assert.True(localizedOverload.IsPlatformOverload);
            Assert.Equal("The AI service is busy right now", localizedOverload.Title);

            var localizedExpired = ApiFailureLocalization.ForCurrentLanguage(expired);
            Assert.True(localizedExpired.IsPlanExpired);
            Assert.Equal("The AI plan has expired", localizedExpired.Title);
            Assert.Contains("aren't interchangeable", localizedExpired.RecoveryHint);
            Assert.Equal("您的GLM Coding Plan套餐已到期", localizedExpired.ServerMessage);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public void FromStatusCode_ExtractsServerMessage_AndIgnoresNonJsonHtml()
    {
        var quotaBody = "{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"code\":\"1308\",\"message\":\"[1308][已达到 5 小时使用上限，2026-12-07 18:36:04 后可继续使用。]\"}}";
        var rateLimited = ApiFailureInfo.FromStatusCode((HttpStatusCode)429, quotaBody);
        Assert.Equal("[1308][已达到 5 小时使用上限，2026-12-07 18:36:04 后可继续使用。]", rateLimited.ServerMessage);

        var badRequest = ApiFailureInfo.FromStatusCode(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"Model glm-5.4 does not exist\"}}");
        Assert.Equal("Model glm-5.4 does not exist", badRequest.ServerMessage);

        var htmlError = ApiFailureInfo.FromStatusCode(HttpStatusCode.BadGateway, "<html><body>502 Bad Gateway</body></html>");
        Assert.Null(htmlError.ServerMessage);

        var multilineAndLong = "{\"error\":{\"message\":\"" + "line1\\n\\tline2 " + new string('x', 240) + "\"}}";
        var sanitized = ApiFailureInfo.FromStatusCode(HttpStatusCode.BadRequest, multilineAndLong).ServerMessage;
        Assert.NotNull(sanitized);
        Assert.DoesNotContain('\n', sanitized);
        Assert.StartsWith("line1 line2 ", sanitized);
        Assert.EndsWith("…", sanitized);
        Assert.Equal(201, sanitized!.Length);

        // 401/403 中转若回显明文 API Key，必须脱敏而不泄露到状态条；正常 URL/请求 ID 保持原样
        var echoedSk = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized,
            "{\"error\":{\"message\":\"Invalid API key: sk-proj-SecretKey1234567890\"}}").ServerMessage;
        Assert.Equal("Invalid API key: [redacted]", echoedSk);

        var echoedZhipu = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized,
            "{\"error\":{\"message\":\"Rejected key 0123456789abcdef0123456789abcdef.Fedcba9876543210\"}}").ServerMessage;
        Assert.Equal("Rejected key [redacted]", echoedZhipu);

        var echoedBearer = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized,
            "{\"error\":{\"message\":\"Bad header Bearer tok_1234567890abcdef\"}}").ServerMessage;
        Assert.Equal("Bad header Bearer [redacted]", echoedBearer);
    }

    [Fact]
    public void FromStatusCode_RemovesTheKeyInUseFromServerText_WhateverItsShape()
    {
        const string key = "AIzaKeyInUse38f6d2c1b3a54d6e8f0a1122";

        var unauthorized = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized,
            "{\"error\":{\"message\":\"Invalid key " + key + " for request req-7f3a9c\"}}", key);
        Assert.Equal("Invalid key [redacted] for request req-7f3a9c", unauthorized.ServerMessage);

        var limited = ApiFailureInfo.FromStatusCode(HttpStatusCode.TooManyRequests,
            "{\"error\":{\"message\":\"quota of " + key + " used up\"}}", key);
        Assert.Contains("[redacted]", limited.Detail);
        Assert.DoesNotContain(key, limited.Detail);

        var badRequest = ApiFailureInfo.FromStatusCode(HttpStatusCode.BadRequest,
            "{\"error\":{\"message\":\"bad model for " + key + "\"}}", key);
        Assert.DoesNotContain(key, badRequest.Detail);
        Assert.Contains("[redacted]", badRequest.Detail);

        // 过短的值不当作密钥：请求编号之类的短字符串原样保留
        var shortValue = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized,
            "{\"error\":{\"message\":\"Rejected request 1234567\"}}", "1234567");
        Assert.Equal("Rejected request 1234567", shortValue.ServerMessage);

        // 没给密钥时行为不变
        var untouched = ApiFailureInfo.FromStatusCode(HttpStatusCode.Unauthorized,
            "{\"error\":{\"message\":\"Invalid key " + key + "\"}}");
        Assert.Contains(key, untouched.ServerMessage);
    }

    [Fact]
    public void EscapedJsonEcho_IsRedactedAfterDecoding()
    {
        const string key = "fixture+example/token";
        const string json = """{"error":{"message":"Invalid fixture\u002Bexample\/token"}}""";
        var failure = ApiFailureInfo.FromStatusCode(HttpStatusCode.TooManyRequests, json, key);
        Assert.Equal("Invalid [redacted]", failure.ServerMessage);
        Assert.DoesNotContain(key, failure.Detail);
    }

    [Fact]
    public void RedactSecret_HandlesTruncatedEchoAndLeavesUnrelatedTextAlone()
    {
        const string key = "gsk_ttsFixture38f6d2c1b3a54d6e8f0a";

        // 正文被截断在密钥中间：结尾剩下的开头一段也抹掉
        var truncated = ("server echoed " + key)[..(14 + 20)];
        Assert.Equal("server echoed [redacted]", ApiFailureInfo.RedactSecret(truncated, key));
        // 剩下的开头太短（不足 8 个字符）时不当作密钥的残段
        Assert.Equal("server echoed gsk_tts", ApiFailureInfo.RedactSecret("server echoed gsk_tts", key));

        Assert.Equal("plain text", ApiFailureInfo.RedactSecret("plain text", key));
        Assert.Equal("plain text", ApiFailureInfo.RedactSecret("plain text", null));
        Assert.Equal(string.Empty, ApiFailureInfo.RedactSecret(null, key));
        // 大小写按原样比对：密钥区分大小写
        Assert.Equal("value " + key.ToUpperInvariant(), ApiFailureInfo.RedactSecret("value " + key.ToUpperInvariant(), key));
    }

    [Fact]
    public void FormatWithPrefix_IncludesServerMessageAcrossLanguages_AndOmitsParenthesesWhenAbsent()
    {
        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            var quota = ApiFailureInfo.FromStatusCode((HttpStatusCode)429,
                "{\"error\":{\"code\":\"1308\",\"message\":\"[1308][已达到 5 小时使用上限，18:36:04 后可继续使用]\"}}");

            var zh = ApiFailureLocalization.FormatWithPrefix("连接失败", "Connection failed", quota);
            Assert.Contains("连接失败：AI 服务请求过于频繁（[1308][已达到 5 小时使用上限，18:36:04 后可继续使用]）。", zh);
            Assert.Contains("稍等一会儿再试", zh);

            AppLanguage.Apply("en");
            var en = ApiFailureLocalization.FormatWithPrefix("连接失败", "Connection failed", quota);
            Assert.Contains("Connection failed: AI request rate limited ([1308][已达到 5 小时使用上限，18:36:04 后可继续使用]).", en);

            // 无服务端原文（例如网络超时或非 JSON HTML 报错）时不出现空括号
            var timeout = ApiFailureInfo.FromException(new TimeoutException());
            var enTimeout = ApiFailureLocalization.FormatWithPrefix("连接失败", "Connection failed", timeout);
            Assert.DoesNotContain("()", enTimeout);
            Assert.StartsWith("Connection failed: AI response timed out.", enTimeout);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }
}
