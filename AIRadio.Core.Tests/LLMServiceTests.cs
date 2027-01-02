using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;
using Moq.Protected;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class LLMServiceTests
{
    [Fact]
    public void UsageOnlyAddsValidCountsAndExplicitDollarAmounts()
    {
        var service = new LLMService(CreateMockHttpClient("{}"));
        using var data = System.Text.Json.JsonDocument.Parse("""
            [
              {"usage":{"prompt_tokens":12,"completion_tokens":4,"cost":7}},
              {"usage":{"input_tokens":8,"output_tokens":2,"cost_usd":0.003}},
              {"usage":{"input_tokens":3,"output_tokens":0,"cost":0.002,"currency":"USD"}},
              {"usage":{"input_tokens":1,"output_tokens":2,"cost":0.5,"currency":"\uD800"}},
              {"usage":{"input_tokens":-1,"output_tokens":2}},
              {"usage":{"input_tokens":2,"output_tokens":"?"}},
              {"usage":null}, {}
            ]
            """);
        foreach (var item in data.RootElement.EnumerateArray()) service.RecordUsage(item);
        Assert.Equal(new LLMService.Usage(0, 0, 0, 0, 4, 24, 8, 0.005m, 2), service.SessionUsage);
    }

    private static HttpClient CreateMockHttpClient(string responseJson, Action<HttpRequestMessage>? onRequest = null)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                 "SendAsync",
                 ItExpr.IsAny<HttpRequestMessage>(),
                 ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => onRequest?.Invoke(request))
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(responseJson)
            });

        return new HttpClient(handler.Object);
    }

    [Fact]
    public async Task ChatAsync_CallerCancellationIsCountedOnceAndSeparatelyFromFailure()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = CreateMockHttpClient("{}", _ =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        });
        var service = new LLMService(client);
        service.Configure(new LLMConfig { Provider = "local", BaseUrl = "http://localhost:11434/v1", Model = "demo" });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ChatAsync("hello", [], cancellation.Token));
        Assert.Equal(1, service.SessionUsage.Completed);
        Assert.Equal(1, service.SessionUsage.Cancelled);
        Assert.Equal(0, service.SessionUsage.Failed);
    }

    [Fact]
    public async Task ChatAsync_AllowsLocalModelWithoutApiKey()
    {
        var responseJson = @"{
            ""choices"": [{
                ""message"": {
                    ""content"": ""本地模型回复""
                }
            }],
            ""usage"": {""prompt_tokens"": 15, ""completion_tokens"": 6}
        }";
        var service = new LLMService(CreateMockHttpClient(responseJson));
        service.Configure(new LLMConfig
        {
            Provider = "local",
            BaseUrl = "http://localhost:11434/v1",
            Model = "llama3",
            ApiKey = string.Empty
        });

        var result = await service.ChatAsync("你好", new List<ChatMessage>());

        Assert.Equal("本地模型回复", result);
        Assert.Equal(15, service.SessionUsage.InputTokens);
        Assert.Equal(6, service.SessionUsage.OutputTokens);
        Assert.Equal(1, service.SessionUsage.Completed);
        Assert.Equal(0, service.SessionUsage.Failed);
        Assert.Equal(0, service.SessionUsage.Cancelled);
    }

    [Theory]
    [InlineData("https://api.kimi.com/coding/", "https://api.kimi.com/coding/v1/messages")]
    [InlineData("https://proxy.example/v1/", "https://proxy.example/v1/messages")]
    [InlineData("https://proxy.example/v1/messages", "https://proxy.example/v1/messages")]
    public async Task ChatAsync_AnthropicFormat_UsesNormalizedMessagesEndpointAndApiKeyHeader(
        string baseUrl,
        string expectedEndpoint)
    {
        HttpRequestMessage? capturedRequest = null;
        var service = new LLMService(CreateMockHttpClient(
            """{"content":[{"type":"thinking","thinking":"分析中"},{"type":"text","text":"第一段"},{"type":"text","text":"第二段"}]}""",
            request => capturedRequest = request));
        service.Configure(new LLMConfig
        {
            Provider = "anthropic",
            BaseUrl = baseUrl,
            Model = "claude-test",
            ApiKey = "  test-key  "
        });

        var result = await service.ChatAsync("hello", new List<ChatMessage>());

        Assert.Equal("第一段\n第二段", result);
        Assert.NotNull(capturedRequest);
        Assert.Equal(expectedEndpoint, capturedRequest!.RequestUri!.ToString());
        Assert.Null(capturedRequest.Headers.Authorization);
        Assert.Contains("test-key", capturedRequest.Headers.GetValues("x-api-key"));
    }

    [Fact]
    public async Task ChatAsync_AnthropicFormat_SkipsThinkingBlocksThatUseTextField()
    {
        var service = new LLMService(CreateMockHttpClient(
            """{"content":[{"type":"thinking","text":"内部推理"},{"type":"text","text":"正文"}]}"""));
        service.Configure(new LLMConfig
        {
            Provider = "anthropic",
            BaseUrl = "https://proxy.example/v1",
            Model = "claude-test",
            ApiKey = "k"
        });

        var result = await service.ChatAsync("hello", new List<ChatMessage>());

        Assert.Equal("正文", result);
    }

    private static LLMService CreateAnthropicService(string responseJson, Action<HttpRequestMessage>? onRequest = null)
        => new(CreateMockHttpClient(responseJson, onRequest));

    private static LLMConfig AnthropicConfig => new()
    {
        Provider = "anthropic",
        BaseUrl = "https://proxy.example/v1",
        Model = "glm-thinking",
        ApiKey = "k"
    };

    // 思考型模型把 max_tokens 烧在思考阶段：只有 thinking 块、无正文块，
    // 报错必须指向预算耗尽而不是误导性的"无法识别的格式"
    [Fact]
    public async Task ChatAsync_AnthropicFormat_ThinkingOnlyWithMaxTokensReportsBudgetFailure()
    {
        var original = AppLanguage.Current;
        LLMService service = CreateAnthropicService(
            """{"stop_reason":"max_tokens","content":[{"type":"thinking","thinking":"思考中"}]}""");
        try
        {
            AppLanguage.Apply("zh");
            service.Configure(AnthropicConfig);

            var ex = await Assert.ThrowsAsync<LlmApiException>(
                () => service.ChatAsync("hello", new List<ChatMessage>()));

            Assert.Contains("思考超限", ex.Failure.Title);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public async Task ChatAsync_AnthropicFormat_ThinkingOnlyWithoutMaxTokensReportsEmptyReply()
    {
        var original = AppLanguage.Current;
        LLMService service = CreateAnthropicService(
            """{"stop_reason":"end_turn","content":[{"type":"thinking","thinking":"思考中"}]}""");
        try
        {
            AppLanguage.Apply("zh");
            service.Configure(AnthropicConfig);

            var ex = await Assert.ThrowsAsync<LlmApiException>(
                () => service.ChatAsync("hello", new List<ChatMessage>()));

            Assert.Contains("空回复", ex.Failure.Title);
            Assert.Equal(1, service.SessionUsage.Completed);
            Assert.Equal(1, service.SessionUsage.Failed);
            Assert.Equal(0, service.SessionUsage.Cancelled);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public async Task ChatAsync_AnthropicFormat_SendsExpandedMaxTokens()
    {
        // 请求在 LLMService 内部 using 释放，body 须在发送前的回调里读出
        string? body = null;
        var service = CreateAnthropicService(
            """{"content":[{"type":"text","text":"正文"}]}""",
            request => body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        service.Configure(AnthropicConfig);

        await service.ChatAsync("hello", new List<ChatMessage>());

        Assert.NotNull(body);
        Assert.Contains("\"max_tokens\":2048", body);
    }

    [Fact]
    public void BuildMessages_PreservesPersonaSystemPromptWhenHistoryReachesCap()
    {
        var service = new LLMService(CreateMockHttpClient("{}"));

        // DJService 裁剪稳态：history[0] 人设 system + 10 对 user/assistant = 21 条
        var history = new List<ChatMessage>
        {
            new() { Role = MessageRole.System, Content = "PERSONA-AND-COMMAND-RULES" }
        };
        for (var i = 0; i < 20; i++)
            history.Add(new ChatMessage
            {
                Role = i % 2 == 0 ? MessageRole.User : MessageRole.Assistant,
                Content = $"msg{i}"
            });

        var messages = service.BuildMessages(history, "hello");

        // 人设 system + 最近 18 条（msg2..msg19，9 个完整对话轮）+ 本轮 user = 20；
        // 直接 TakeLast(20) 会丢掉人设，长对话后 DJ 角色与指令规则静默失效。
        // history 自带 system 时不再前置内置兜底"小音"（双人格指令冲突），全请求恰一条 system
        Assert.Equal(20, messages.Count);
        Assert.Equal("system", GetMessageRole(messages[0]));
        Assert.Equal("PERSONA-AND-COMMAND-RULES", GetMessageContent(messages[0]));
        Assert.Single(messages, m => GetMessageRole(m) == "system");
        Assert.DoesNotContain(messages, m => GetMessageContent(m)?.Contains("小音") == true);
        Assert.DoesNotContain(messages, m => GetMessageContent(m) == "msg0");
        Assert.DoesNotContain(messages, m => GetMessageContent(m) == "msg1");
        Assert.Contains(messages, m => GetMessageContent(m) == "msg2");

        // Anthropic 硬约束：首条非 system 消息必须是 user，否则整个请求 400
        var firstNonSystem = messages.First(m => GetMessageRole(m) != "system");
        Assert.Equal("user", GetMessageRole(firstNonSystem));
    }

    [Fact]
    public void BuildMessages_EmptyHistory_PrependsBuiltinPersona()
    {
        var service = new LLMService(CreateMockHttpClient("{}"));

        var messages = service.BuildMessages(new List<ChatMessage>(), "测试连接");

        // 空历史（连接测试、接口 mock 分支）仍前置内置兜底人设，提示词不至完全无人格语境
        Assert.Equal(2, messages.Count);
        Assert.Equal("system", GetMessageRole(messages[0]));
        Assert.Contains("DJ", GetMessageContent(messages[0]));
        Assert.Equal("user", GetMessageRole(messages[1]));
        Assert.Equal("测试连接", GetMessageContent(messages[1]));
    }

    [Fact]
    public void BuildRawMessages_DoesNotInjectDjPersona()
    {
        var service = new LLMService(CreateMockHttpClient("{}"));

        var messages = service.BuildRawMessages("生成搜索关键词");

        // 关键词生成等工具型调用不能带 DJ 人设：人设会让模型以 DJ 口吻回整段台词，
        // 台词碎片被调用方当成搜索词拿去搜歌
        Assert.Single(messages);
        Assert.Equal("user", GetMessageRole(messages[0]));
        Assert.Equal("生成搜索关键词", GetMessageContent(messages[0]));
        Assert.DoesNotContain(messages, m => GetMessageRole(m) == "system");
    }

    private static string? GetMessageContent(object message)
        => message.GetType().GetProperty("content")?.GetValue(message) as string;

    private static string? GetMessageRole(object message)
        => message.GetType().GetProperty("role")?.GetValue(message) as string;

    [Fact]
    public async Task ListModelsAsync_Local_ParsesNamesAndStripsV1Prefix()
    {
        string? requestedUrl = null;
        var responseJson = @"{""models"":[{""name"":""qwen3.5:9b""},{""name"":""qwen3.5:4b-16k""}]}";
        var service = new LLMService(CreateMockHttpClient(responseJson, r => requestedUrl = r.RequestUri?.ToString()));

        var models = await service.ListModelsAsync("local", baseUrl: null, apiKey: null, CancellationToken.None);

        // baseUrl 为空走本地默认端点；/api/tags 是 Ollama 原生 API：
        // 挂在根上，必须把 OpenAI 兼容层的 /v1 前缀剥掉
        Assert.Equal("http://localhost:11434/api/tags", requestedUrl);
        Assert.Equal(new[] { "qwen3.5:9b", "qwen3.5:4b-16k" }, models);
    }

    [Fact]
    public async Task ListModelsAsync_LocalCustomBaseUrlWithoutV1_QueriesRootDirectly()
    {
        string? requestedUrl = null;
        var service = new LLMService(CreateMockHttpClient(@"{""models"":[]}", r => requestedUrl = r.RequestUri?.ToString()));

        _ = await service.ListModelsAsync("local", baseUrl: "http://127.0.0.1:19999", apiKey: null, CancellationToken.None);

        Assert.Equal("http://127.0.0.1:19999/api/tags", requestedUrl);
    }

    [Fact]
    public async Task ListModelsAsync_OpenAI_QueriesModelsEndpointWithBearerAndParsesIds()
    {
        string? requestedUrl = null;
        string? authParameter = null;
        var service = new LLMService(CreateMockHttpClient(
            @"{""data"":[{""id"":""gpt-4o-mini""},{""id"":""deepseek-chat""}]}",
            r =>
            {
                requestedUrl = r.RequestUri?.ToString();
                authParameter = r.Headers.Authorization?.Parameter;
            }));

        var models = await service.ListModelsAsync("openai", baseUrl: null, apiKey: "sk-test", CancellationToken.None);

        Assert.Equal("https://api.openai.com/v1/models", requestedUrl);
        Assert.Equal("sk-test", authParameter);
        Assert.Equal(new[] { "gpt-4o-mini", "deepseek-chat" }, models);
    }

    [Fact]
    public async Task ListModelsAsync_Anthropic_UsesAnthropicHeadersAndBuildsV1Endpoint()
    {
        string? requestedUrl = null;
        string? apiKeyHeader = null;
        string? versionHeader = null;
        var service = new LLMService(CreateMockHttpClient(
            @"{""data"":[{""id"":""claude-sonnet-4-5""}]}",
            r =>
            {
                requestedUrl = r.RequestUri?.ToString();
                apiKeyHeader = r.Headers.TryGetValues("x-api-key", out var key) ? key.FirstOrDefault() : null;
                versionHeader = r.Headers.TryGetValues("anthropic-version", out var version) ? version.FirstOrDefault() : null;
            }));

        // 自定义 base 不含 /v1：与聊天端点同规则补全；limit=1000 防 20 条默认分页截断
        var models = await service.ListModelsAsync("anthropic", baseUrl: "https://proxy.example", apiKey: "ak-1", CancellationToken.None);

        Assert.Equal("https://proxy.example/v1/models?limit=1000", requestedUrl);
        Assert.Equal("ak-1", apiKeyHeader);
        Assert.Equal("2023-06-01", versionHeader);
        Assert.Equal(new[] { "claude-sonnet-4-5" }, models);
    }

    [Fact]
    public async Task ListModelsAsync_CloudWithoutKey_ReturnsEmptyWithoutRequest()
    {
        // 未配 Key 不发必 401 的请求，也不把 Key 缺失当错误打断设置页
        HttpRequestMessage? seen = null;
        var service = new LLMService(CreateMockHttpClient(@"{""data"":[{""id"":""x""}]}", r => seen = r));

        var models = await service.ListModelsAsync("openai", baseUrl: null, apiKey: "  ", CancellationToken.None);

        Assert.Empty(models);
        Assert.Null(seen);
    }

    [Fact]
    public async Task ListModelsAsync_FailureOrGarbage_ReturnsEmptyList()
    {
        // 服务未起/端点不认识/返回非 JSON：一律空列表静默降级，不打断设置页
        var service = new LLMService(CreateMockHttpClient("not json"));

        Assert.Empty(await service.ListModelsAsync("local", baseUrl: null, apiKey: null, CancellationToken.None));
        Assert.Empty(await service.ListModelsAsync("openai", baseUrl: null, apiKey: "sk-x", CancellationToken.None));
    }

    [Theory]
    [InlineData("local", true)]
    [InlineData("openai", false)]
    public async Task ChatAsync_ReasoningEffortNone_OnlyInjectedForLocalProvider(string provider, bool expectField)
    {
        // local（Ollama）不关思考 DJ 台词 16s；云端 OpenAI 兼容服务不认 none 会 400。
        // 条件写反或扩散到全部 provider 时此处必红
        string? body = null;
        var service = new LLMService(CreateMockHttpClient(
            """{"choices":[{"message":{"content":"ok"}}]}""",
            request => body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
        service.Configure(new LLMConfig { Provider = provider, Model = "m", ApiKey = "k" });

        await service.ChatAsync("hello", new List<ChatMessage>());

        Assert.NotNull(body);
        if (expectField)
            Assert.Contains("\"reasoning_effort\":\"none\"", body);
        else
            Assert.DoesNotContain("reasoning_effort", body);
    }

    /// <summary>磨蹭 delay 才回话的服务端；调用方取消时原样抛取消异常。</summary>
    private sealed class DelayingHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}]}"""),
            };
        }
    }

    [Fact]
    public async Task ChatAsync_LocalModel_IsNotCappedByTheCloudResponseTimeout()
    {
        // 本地模型首次请求要把模型加载进显存或内存，没有独立显卡的机器光加载就要十几秒到几十秒。
        // 云端那 30 秒若原样套在本地头上，向导给本地路线的验证预算就不作数，首次请求必超时。
        // 两个上限都调短：同一个慢服务端，云端到点报超时，本地等得到回话
        var cloudTimeout = LLMService.CloudResponseTimeout;
        var localTimeout = LLMService.LocalResponseTimeout;
        LLMService.CloudResponseTimeout = TimeSpan.FromMilliseconds(200);
        LLMService.LocalResponseTimeout = TimeSpan.FromSeconds(5);
        try
        {
            var slowServer = TimeSpan.FromMilliseconds(800);
            var cloud = new LLMService(new HttpClient(new DelayingHandler(slowServer)));
            cloud.Configure(new LLMConfig { Provider = "openai", Model = "m", ApiKey = "k" });
            var local = new LLMService(new HttpClient(new DelayingHandler(slowServer)));
            local.Configure(new LLMConfig { Provider = "local", Model = "m", BaseUrl = "http://127.0.0.1:11440/v1" });

            var failure = await Assert.ThrowsAsync<LlmApiException>(
                () => cloud.ChatAsync("hello", new List<ChatMessage>()));

            Assert.Equal(ApiFailureKind.Timeout, failure.Failure.Kind);
            Assert.Equal("ok", await local.ChatAsync("hello", new List<ChatMessage>()));
        }
        finally
        {
            LLMService.CloudResponseTimeout = cloudTimeout;
            LLMService.LocalResponseTimeout = localTimeout;
        }
    }

    [Theory]
    // 智谱标准端点 + 思考型免费白名单内的模型：注入关闭思考。该模型默认开启思考，一两句话也要先推理两三百 token
    [InlineData("https://open.bigmodel.cn/api/paas/v4", "glm-4.7-flash", true)]
    [InlineData("https://open.bigmodel.cn/api/paas/v4/", "GLM-4.7-FLASH", true)]
    // glm-4-flash 虽在免费清单内，但非思考型模型，不得注入 thinking 字段
    [InlineData("https://open.bigmodel.cn/api/paas/v4", "glm-4-flash", false)]
    // 不在清单内的型号可能是强制思考，不能注入
    [InlineData("https://open.bigmodel.cn/api/paas/v4", "glm-4.5-flash", false)]
    [InlineData("https://open.bigmodel.cn/api/paas/v4", "glm-5.4", false)]
    // 同名模型走别的地址（Coding Plan 端点、自建中转）不在范围内
    [InlineData("https://open.bigmodel.cn/api/coding/paas/v4", "glm-4.7-flash", false)]
    [InlineData("https://my-proxy.example/v1", "glm-4.7-flash", false)]
    public async Task ChatAsync_DisableThinking_OnlyForWhitelistedFreeModelOnItsEndpoint(
        string baseUrl, string model, bool expectField)
    {
        // 2026-12-04 实测：默认 3.5~10 秒，关闭后 0.8~2.4 秒且正文正常。条件写反或扩散到别的地址与型号时此处必红
        string? body = null;
        var service = new LLMService(CreateMockHttpClient(
            """{"choices":[{"message":{"content":"ok"}}]}""",
            request => body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
        service.Configure(new LLMConfig { Provider = "openai", BaseUrl = baseUrl, Model = model, ApiKey = "k" });

        await service.ChatAsync("hello", new List<ChatMessage>());

        Assert.NotNull(body);
        if (expectField)
            Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", body);
        else
            Assert.DoesNotContain("thinking", body);
    }

    [Theory]
    [InlineData("https://api.deepseek.com/v1", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/v1/chat/completions", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/v1/chat/completions/", "https://api.deepseek.com/v1/chat/completions")]
    public async Task ChatAsync_OpenAiFormat_FullChatCompletionsUrl_DoesNotDuplicatePath(
        string baseUrl,
        string expectedEndpoint)
    {
        HttpRequestMessage? capturedRequest = null;
        var service = new LLMService(CreateMockHttpClient(
            """{"choices":[{"message":{"content":"ok"}}]}""",
            request => capturedRequest = request));
        service.Configure(new LLMConfig
        {
            Provider = "openai",
            BaseUrl = baseUrl,
            Model = "deepseek-chat",
            ApiKey = "sk-test"
        });

        var result = await service.ChatAsync("hello", new List<ChatMessage>());

        Assert.Equal("ok", result);
        Assert.NotNull(capturedRequest);
        Assert.Equal(expectedEndpoint, capturedRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task ListModelsAsync_OpenAi_StripsChatCompletionsSuffix()
    {
        string? requestedUrl = null;
        var service = new LLMService(CreateMockHttpClient(
            """{"data":[{"id":"deepseek-chat"},{"id":"deepseek-chat"},{"id":"deepseek-reasoner"}]}""",
            request => requestedUrl = request.RequestUri?.ToString()));

        var models = await service.ListModelsAsync(
            "openai",
            baseUrl: "https://api.deepseek.com/v1/chat/completions/",
            apiKey: "sk-test",
            CancellationToken.None);

        Assert.Equal("https://api.deepseek.com/v1/models", requestedUrl);
        Assert.Equal(new[] { "deepseek-chat", "deepseek-reasoner" }, models);
    }

    [Fact]
    public async Task ListModelsAsync_Anthropic_StripsMessagesSuffix()
    {
        string? requestedUrl = null;
        var service = new LLMService(CreateMockHttpClient(
            """{"data":[{"id":"glm-4.7"}]}""",
            request => requestedUrl = request.RequestUri?.ToString()));

        var models = await service.ListModelsAsync(
            "anthropic",
            baseUrl: "https://open.bigmodel.cn/api/anthropic/v1/messages",
            apiKey: "ak-test",
            CancellationToken.None);

        Assert.Equal("https://open.bigmodel.cn/api/anthropic/v1/models?limit=1000", requestedUrl);
        Assert.Equal(new[] { "glm-4.7" }, models);
    }

    [Fact]
    public async Task ListModelsAsync_Local_FallsBackToOpenAiModelsEndpoint_WhenOllamaTagsNotFound()
    {
        var requestedUrls = new List<string>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                var url = request.RequestUri!.ToString();
                requestedUrls.Add(url);
                if (url.EndsWith("/api/tags", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"qwen2.5-coder-7b"},{"id":"llama-3.2-3b"}]}""")
                };
            });

        var service = new LLMService(new HttpClient(handler.Object));
        var models = await service.ListModelsAsync(
            "local",
            baseUrl: "http://localhost:1234/v1",
            apiKey: null,
            CancellationToken.None);

        Assert.Equal(new[] { "http://localhost:1234/api/tags", "http://localhost:1234/v1/models" }, requestedUrls);
        Assert.Equal(new[] { "qwen2.5-coder-7b", "llama-3.2-3b" }, models);
    }

    [Fact]
    public async Task ListModelsAsync_Local_DoesNotRetryOpenAiModelsEndpoint_WhenTransportConnectionFails()
    {
        var requestedUrls = new List<string>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                requestedUrls.Add(request.RequestUri!.ToString());
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection refused"));
            });

        var service = new LLMService(new HttpClient(handler.Object));
        var models = await service.ListModelsAsync(
            "local",
            baseUrl: "http://localhost:11434/v1",
            apiKey: null,
            CancellationToken.None);

        Assert.Empty(models);
        Assert.Equal(new[] { "http://localhost:11434/api/tags" }, requestedUrls);
    }

    [Fact]
    public async Task ListModelsAsync_CloudNonSuccessStatus_ReturnsEmpty()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"data":[{"id":"should-not-parse"}]}""")
            });

        var service = new LLMService(new HttpClient(handler.Object));
        var models = await service.ListModelsAsync("openai", "https://api.openai.com/v1", "sk-bad", CancellationToken.None);

        Assert.Empty(models);
    }

    [Fact]
    public void CreateHttpClient_HasInfiniteTimeout_SoLocalResponseTimeoutCanTakeEffect()
    {
        using var client = LLMService.CreateHttpClient();
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    [Fact]
    public void LoopbackBypassWebProxy_BypassesLoopback_AndForwardsExternalHosts()
    {
        var upstream = new WebProxy("http://proxy.example:3128") { BypassProxyOnLocal = false };
        var proxy = new LLMService.LoopbackBypassWebProxy(() => upstream);

        var loopbackIpv4 = new Uri("http://127.0.0.1:11440/v1/chat/completions");
        var loopbackName = new Uri("http://localhost:11434/v1/chat/completions");
        var external = new Uri("https://open.bigmodel.cn/api/paas/v4/chat/completions");

        Assert.True(proxy.IsBypassed(loopbackIpv4));
        Assert.Equal(loopbackIpv4, proxy.GetProxy(loopbackIpv4));
        Assert.True(proxy.IsBypassed(loopbackName));
        Assert.Equal(loopbackName, proxy.GetProxy(loopbackName));

        Assert.False(proxy.IsBypassed(external));
        Assert.Equal(new Uri("http://proxy.example:3128"), proxy.GetProxy(external));
    }
}
