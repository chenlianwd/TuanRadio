using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// LLM 服务，支持 OpenAI 兼容、Anthropic 兼容和本地 OpenAI 兼容接口。
/// </summary>
public class LLMService : ILLMService
{
    // 思考型模型的推理 token 与正文共用 max_tokens：800 会被思考阶段烧光、
    // 正文块不生成（GLM 实机踩坑），2048 给短串场/台词留足余量；计费按实际
    // 生成量，上调上限不增加典型响应成本
    private const int MaxOutputTokens = 2048;

    // 单次对话的响应上限，与调用方令牌取先到者。云端 30 秒足够；本地模型（Ollama）首次请求要把模型
    // 加载进显存或内存，没有独立显卡的机器光加载就要十几秒到几十秒，每次回复也要十几秒到几十秒，
    // 照搬云端的上限会让首次请求必超时。向导给本地路线的验证预算也是经这里才作数。
    // internal 非只读：单测缩短它们来覆盖两个上限的差异
    internal static TimeSpan CloudResponseTimeout = TimeSpan.FromSeconds(30);
    internal static TimeSpan LocalResponseTimeout = TimeSpan.FromMinutes(3);

    private static readonly Dictionary<string, string> Providers = new()
    {
        ["openai"] = "https://api.openai.com/v1",
        ["anthropic"] = "https://api.anthropic.com/v1",
        ["local"] = "http://localhost:11434/v1"
    };

    private readonly HttpClient _httpClient;
    // 配置单字段原子发布：baseUrl/model/apiKey 一律从调用点捕获的 config 快照经
    // ResolveBaseUrl/内联派生，分多次读 _config 会看到切库瞬间的撕裂组合
    private volatile LLMConfig _config = new();

    private static string ResolveBaseUrl(LLMConfig config)
    {
        var baseUrl = (config.BaseUrl ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(baseUrl))
            return baseUrl.TrimEnd('/');
        return Providers.TryGetValue(config.Provider, out var fallback) ? fallback : Providers["openai"];
    }

    /// <summary>服务的内置默认 Base URL（设置页水印展示用）；未知服务按 openai 归一兜底。</summary>
    internal static string GetDefaultBaseUrl(string? provider)
        => Providers.TryGetValue(NormalizeProvider(provider), out var url) ? url : Providers["openai"];

    public LLMService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// 生产环境专用客户端：超时交给方法内的 CancellationTokenSource（云端 30 秒、本地 3 分钟、枚举 5/8 秒），
    /// 避免共用应用级 30 秒 HttpClient 把本地模型首次加载/推理在第 30 秒掐断并触发无效重试；
    /// 同时强制绕过回环地址代理，防止系统或环境变量代理拦截 127.0.0.1 本地模型请求。
    /// </summary>
    internal static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new LoopbackBypassWebProxy(() => HttpClient.DefaultProxy),
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal sealed class LoopbackBypassWebProxy(Func<IWebProxy?> innerFactory) : IWebProxy
    {
        public ICredentials? Credentials
        {
            get => innerFactory()?.Credentials;
            set
            {
                if (innerFactory() is { } inner)
                    inner.Credentials = value;
            }
        }

        public Uri? GetProxy(Uri destination)
            => destination.IsLoopback ? destination : innerFactory()?.GetProxy(destination);

        public bool IsBypassed(Uri host)
            => host.IsLoopback || (innerFactory()?.IsBypassed(host) ?? true);
    }

    public void Configure(LLMConfig config)
    {
        var provider = NormalizeProvider(config.Provider);
        var apiKey = (config.ApiKey ?? string.Empty).Trim();
        var baseUrl = (config.BaseUrl ?? string.Empty).Trim();
        var model = (config.Model ?? string.Empty).Trim();
        _config = config with
        {
            Provider = provider,
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            Model = model
        };
    }

    /// <summary>当前生效的运行配置：已归一化，原样传回 <see cref="Configure"/> 即等价恢复。</summary>
    public LLMConfig CurrentConfig => _config;

    public Task<string> ChatAsync(string userMessage, List<ChatMessage> history)
        => ChatAsync(userMessage, history, CancellationToken.None);

    /// <summary>
    /// 无 DJ 人设的原始调用：关键词生成等工具型调用需要纯指令输出。
    /// 走 ChatAsync 时 system 固定是 DJ 人设，模型会以 DJ 口吻回整段台词，
    /// 台词碎片会被调用方当成数据用（如搜索关键词）。
    /// </summary>
    public async Task<string> ChatRawAsync(string userMessage, CancellationToken cancellationToken)
    {
        // 未配置必须抛错而不是把提示文案当数据返回：本方法输出会被调用方直接当
        // 关键词/纠错结果使用（历史上正是"台词碎片被当搜索词"的事故来源）
        if (!IsConfigured())
            throw new LlmApiException(ApiFailureInfo.MissingApiKey());

        try
        {
            var messages = BuildRawMessages(userMessage);
            return await CallChatCompletionAsync(messages, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LlmApiException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning("LLM raw chat failed ({ExceptionType})", ex.GetType().Name);
            throw new LlmApiException(ApiFailureInfo.FromException(ex));
        }
    }

    /// <summary>
    /// 枚举可用模型（local=优先 Ollama GET /api/tags，非 Ollama 服务回退 OpenAI GET /models；
    /// openai 兼容=GET /models Bearer；anthropic=GET /models x-api-key）。尽力而为的 UI 增强：
    /// 云端未配 Key/服务不可达/端点不支持/任何失败一律返回空列表，由调用方静默降级为手填。
    /// </summary>
    public async Task<List<string>> ListModelsAsync(string? provider, string? baseUrl, string? apiKey, CancellationToken cancellationToken)
    {
        // 端点只从入参派生（空=该服务默认端点），绝不读服务的聊天配置快照：
        // 本方法由设置页在切换 provider 下拉时触发，不能有"翻看=改运行配置"的副作用
        var normalized = NormalizeProvider(provider);
        var effective = string.IsNullOrWhiteSpace(baseUrl)
            ? Providers[normalized]
            : baseUrl.Trim().TrimEnd('/');
        // 与聊天路径（Configure 后 Trim）一致：粘贴带首尾空白的 Key 不应让枚举先 401
        apiKey = apiKey?.Trim();
        // 云端模型接口需要 Key，缺失直接空列表（不发必 401 的请求）
        if (normalized != "local" && string.IsNullOrWhiteSpace(apiKey))
            return [];
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(normalized == "local" ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(8));

            if (normalized == "local")
            {
                // /v1 与 /chat/completions 是 OpenAI 兼容层路径，tags 属于 Ollama 原生 API，挂在根路径上
                var root = effective.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? effective[..^17].TrimEnd('/')
                    : effective;
                root = root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? root[..^3].TrimEnd('/')
                    : root;
                try
                {
                    using var ollamaReq = new HttpRequestMessage(HttpMethod.Get, $"{root}/api/tags");
                    using var ollamaResp = await _httpClient.SendAsync(
                        ollamaReq,
                        HttpCompletionOption.ResponseHeadersRead,
                        timeoutCts.Token);
                    if (ollamaResp.IsSuccessStatusCode)
                    {
                        var ollamaJson = await ollamaResp.Content.ReadAsStringAsync(timeoutCts.Token);
                        if (TryParseModelNames(ollamaJson, "models", "name", out var ollamaNames))
                            return ollamaNames;
                    }
                    // HTTP 收到响应但状态码非 2xx（如 LM Studio / vLLM / llama.cpp 无 /api/tags 返回 404/405）
                    // 或 JSON 非 Ollama 结构时，继续回退探测 OpenAI 兼容 /models
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // 传输层连接失败（如本地服务未启动 ConnectionRefused 或连接超时）直接放弃，
                    // 避免对同一死端口再次请求 /models 造成双倍连接超时等待
                    Log.Debug(ex, "Local /api/tags transport probe failed, skipping /models retry on unreachable host");
                    return [];
                }
            }

            var url = normalized == "anthropic"
                ? BuildAnthropicModelsEndpoint(effective)
                : BuildOpenAiModelsEndpoint(effective);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (normalized == "anthropic")
            {
                request.Headers.Add("x-api-key", apiKey);
                request.Headers.Add("anthropic-version", "2023-06-01");
            }
            else if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
                return [];
            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            return TryParseModelNames(json, "data", "id", out var names) ? names : [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            // 枚举失败不影响手填模型名，也不该打断设置页交互
            Log.Debug(ex, "Model enumeration failed");
            return [];
        }
    }

    private static bool TryParseModelNames(string json, string arrayProperty, string itemProperty, out List<string> names)
    {
        names = new List<string>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty(arrayProperty, out var list) || list.ValueKind != JsonValueKind.Array)
            return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.TryGetProperty(itemProperty, out var name) &&
                name.ValueKind == JsonValueKind.String &&
                name.GetString()?.Trim() is { Length: > 0 } value &&
                seen.Add(value))
            {
                names.Add(value);
            }
        }
        return true;
    }

    internal List<LlmMessagePayload> BuildRawMessages(string userMessage)
    {
        // 不注入 DJ 人设；Anthropic 首条非 system 消息必须是 user，此处无 system 直接以 user 开头
        return [new LlmMessagePayload("user", userMessage)];
    }

    public async Task<string> ChatAsync(
        string userMessage,
        List<ChatMessage> history,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured())
            return AppLanguage.T("请先在设置中配置 AI 服务。", "Configure the AI service in Settings first.");

        try
        {
            var messages = BuildMessages(history, userMessage);
            return await CallChatCompletionAsync(messages, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LlmApiException)
        {
            // 已带失败分类（如 InvalidResponse），不要二次包装丢失分类
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning("LLM chat failed ({ExceptionType})", ex.GetType().Name);
            throw new LlmApiException(ApiFailureInfo.FromException(ex));
        }
    }

    internal List<LlmMessagePayload> BuildMessages(List<ChatMessage> history, string userMessage)
    {
        var messages = new List<LlmMessagePayload>();

        // 内置兜底人设只服务空历史调用（连接测试、歌曲故事、接口 mock 分支——提示词全在
        // user 消息里，无 system 会完全无人格语境）。history 自带 system（DJ 聊天恒以角色
        // 人设开头）时不再前置：中文版"名叫小音"与所选角色名会形成双人格指令冲突。
        var hasOwnSystem = history.Count > 0 && history[0].Role == MessageRole.System;
        if (!hasOwnSystem)
        {
            messages.Add(new LlmMessagePayload("system", AppLanguage.T("你是一个中文电台 DJ，名叫小音。用温暖自然的语气和听众交流。", "You are an English-speaking AI radio DJ. Talk to listeners in a warm, natural tone.")));
        }

        // 历史满 21 条（DJService 裁剪上限 = system + 10 对）时，直接 TakeLast(20) 会丢掉
        // history[0] 的 DJ 人设/指令规则，长对话后角色静默退化为通用小音。
        // 取人设 + 最近 18 条（9 个完整对话轮），并防御性丢弃以 assistant 开头的尾部：
        // Anthropic 要求首条非 system 消息必须是 user，否则整个请求 400。
        IEnumerable<ChatMessage> recent = history;
        if (history.Count > 20)
        {
            var tail = history.Skip(history.Count - 18).ToList();
            while (tail.Count > 0 && tail[0].Role != MessageRole.User && tail[0].Role != MessageRole.System)
                tail.RemoveAt(0);
            recent = history.Take(1).Concat(tail);
        }

        foreach (var msg in recent)
        {
            var role = msg.Role switch
            {
                MessageRole.User => "user",
                MessageRole.Assistant => "assistant",
                MessageRole.System => "system",
                _ => "assistant"
            };
            messages.Add(new LlmMessagePayload(role, msg.Content));
        }

        messages.Add(new LlmMessagePayload("user", userMessage));
        return messages;
    }

    // Count logical completions, including all internal retries. Never retain prompt or response text.
    internal readonly record struct Usage(long Completed, long Failed, long Cancelled, long TotalMs,
        long Reported = 0, long InputTokens = 0, long OutputTokens = 0, decimal CostUsd = 0, long Priced = 0);

    // 仅累计服务端明确返回的用量。缺少币种时不将 cost 推断为美元。
    internal void RecordUsage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("usage", out var usage) ||
            usage.ValueKind != JsonValueKind.Object) return;

        long? Count(string key) => usage.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number &&
            n.TryGetInt32(out var value) && value >= 0 ? value : null;
        var input = Count("prompt_tokens") ?? Count("input_tokens");
        var output = Count("completion_tokens") ?? Count("output_tokens");
        if (input == null || output == null) return;
        static bool IsUsd(JsonElement currency)
        {
            if (currency.ValueKind != JsonValueKind.String) return false;
            // 不完整的 Unicode 转义可能在读取字符串时才报错。可选费用字段不能中断正常回复。
            try { return string.Equals(currency.GetString(), "USD", StringComparison.OrdinalIgnoreCase); }
            catch (InvalidOperationException) { return false; }
        }

        decimal? usd = null;
        if (usage.TryGetProperty("cost_usd", out var price) ||
            (usage.TryGetProperty("currency", out var currency) && IsUsd(currency) &&
             usage.TryGetProperty("cost", out price)))
        {
            if (price.ValueKind == JsonValueKind.Number && price.TryGetDecimal(out var amount) && amount is >= 0 and <= 1_000_000)
                usd = amount;
        }
        lock (_usageGate)
            _usage = _usage with { Reported = _usage.Reported + 1, InputTokens = _usage.InputTokens + input.Value,
                OutputTokens = _usage.OutputTokens + output.Value, CostUsd = _usage.CostUsd + (usd ?? 0),
                Priced = _usage.Priced + (usd.HasValue ? 1 : 0) };
    }
    private readonly object _usageGate = new();
    private Usage _usage;
    internal Usage SessionUsage { get { lock (_usageGate) return _usage; } }

    private async Task<string> CallChatCompletionAsync(
        List<LlmMessagePayload> messages, CancellationToken cancellationToken)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        bool succeeded = false, cancelled = false;
        try
        {
            var result = await CompleteAsync(messages, cancellationToken);
            succeeded = true;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            lock (_usageGate)
                _usage = _usage with { Completed = _usage.Completed + 1, Failed = _usage.Failed + (succeeded || cancelled ? 0 : 1),
                    Cancelled = _usage.Cancelled + (cancelled ? 1 : 0), TotalMs = _usage.TotalMs + elapsed };
        }
    }

    private async Task<string> CompleteAsync(
        List<LlmMessagePayload> messages,
        CancellationToken cancellationToken)
    {
        // 全部字段从同一次 config 快照派生：分多次读 _config 会看到"新 provider + 旧
        // baseUrl/model/apiKey"的撕裂组合（Configure 并发落在这几次读之间时）
        var config = _config;
        if (config.Provider == "anthropic")
            return await CallAnthropicApiAsync(messages, cancellationToken);

        var baseUrl = ResolveBaseUrl(config);
        var model = (config.Model ?? string.Empty).Trim();
        var apiKey = config.ApiKey;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(config.Provider == "local" ? LocalResponseTimeout : CloudResponseTimeout);

        return await RetryPolicy.ExecuteAsync(async cancellationToken =>
        {
            // local（Ollama）跑 Qwen 系思考模型时 DJ 台词会被 16s 隐式推理拖死；
            // Ollama 兼容层把 reasoning_effort=none 映射为关闭思考（实测 16s→0.7s），
            // 仅对 local 注入，云端 OpenAI 兼容服务不认这个取值会 400。
            // 留档：local≠必是 Ollama——严格校验未知字段的本地兼容层（vLLM 类）
            // 可能因此 400，届时再裁决按端点收窄或加开关，llama.cpp/LM Studio 已知容忍
            OpenAiChatRequest requestBody;
            if (config.Provider == "local")
            {
                requestBody = new OpenAiChatRequest
                {
                    Model = model,
                    Messages = messages,
                    MaxTokens = MaxOutputTokens,
                    Temperature = 0.8,
                    ReasoningEffort = "none"
                };
            }
            else if (LlmProviderCatalog.ShouldDisableThinking(baseUrl, model))
            {
                // 智谱免费模型默认开启思考：一两句话的 DJ 台词也要先推理两三百 token、耗时 3.5~10 秒，
                // 关闭后 0.8~2.4 秒且正文正常（2026-12-04 实测）。开台与串场只有几秒预算，等不起
                requestBody = new OpenAiChatRequest
                {
                    Model = model,
                    Messages = messages,
                    MaxTokens = MaxOutputTokens,
                    Temperature = 0.8,
                    Thinking = new LlmThinkingOption("disabled")
                };
            }
            else
            {
                requestBody = new OpenAiChatRequest
                {
                    Model = model,
                    Messages = messages,
                    MaxTokens = MaxOutputTokens,
                    Temperature = 0.8
                };
            }

            var json = JsonSerializer.Serialize(requestBody, CoreCompactJsonContext.Default.OpenAiChatRequest);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");

            using var request = new HttpRequestMessage(HttpMethod.Post, BuildOpenAiChatCompletionsEndpoint(baseUrl))
            {
                Content = content
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("LLM API error {StatusCode}", (int)response.StatusCode);
                throw new LlmApiException(ApiFailureInfo.FromStatusCode(response.StatusCode, responseJson, apiKey));
            }

            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            RecordUsage(root);

            // OpenAI format: choices[0].message.content
            if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var message) &&
                message.TryGetProperty("content", out var msgContent))
            {
                // content 为 null/空白（部分兼容网关的过滤/拒绝场景）按无效响应抛错，
                // 与 Anthropic 分支同口径：空串会被当合法台词写入历史并播报成空气泡
                var contentText = msgContent.ValueKind == JsonValueKind.String
                    ? msgContent.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(contentText))
                    throw new LlmApiException(new ApiFailureInfo(
                        ApiFailureKind.InvalidResponse,
                        "AI 返回了空回复",
                        "模型未返回任何正文内容（可能被内容过滤拦截）。",
                        "请重试，或检查模型/服务是否支持当前请求。"));
                return contentText;
            }

            Log.Warning("Unrecognized OpenAI chat completion response format");
            throw new LlmApiException(new ApiFailureInfo(
                ApiFailureKind.InvalidResponse,
                "AI 返回了无法识别的格式",
                "响应不是预期的 OpenAI chat/completions 结构。",
                "请检查设置中的模型名称与服务地址是否匹配，或稍后重试。"));
        }, timeoutCts.Token, maxRetries: 2);
    }

    private async Task<string> CallAnthropicApiAsync(
        List<LlmMessagePayload> messages,
        CancellationToken cancellationToken)
    {
        // Extract system message and convert to Claude format.
        // 多条 system 必须合并而不是相互覆盖（当前生产聊天恒单 system=角色人设；
        // BuildMessages 空历史兜底与角色人设不再并存，合并逻辑保留为防御）
        var systemParts = new List<string>();
        var claudeMessages = new List<LlmMessagePayload>();
        foreach (var msg in messages)
        {
            var role = string.IsNullOrEmpty(msg.role) ? "user" : msg.role;
            var msgContent = msg.content ?? string.Empty;
            if (role == "system")
            {
                if (!string.IsNullOrWhiteSpace(msgContent))
                    systemParts.Add(msgContent);
            }
            else
            {
                claudeMessages.Add(new LlmMessagePayload(role, msgContent));
            }
        }

        // 与 CallChatCompletionAsync 同理：单次快照派生，避免撕裂读
        var config = _config;
        var model = (config.Model ?? string.Empty).Trim();
        var baseUrl = ResolveBaseUrl(config);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CloudResponseTimeout);

        return await RetryPolicy.ExecuteAsync(async ct =>
        {
            // 无 system（如 ChatRawAsync 的纯指令调用）时整个省略字段：
            // 官方 API 把空串视为省略，但部分 Anthropic 兼容代理严格校验非空
            var systemText = string.Join("\n\n", systemParts);
            var requestBody = new AnthropicMessagesRequest
            {
                Model = model,
                System = systemText.Length == 0 ? null : systemText,
                Messages = claudeMessages,
                MaxTokens = MaxOutputTokens
            };

            var json = JsonSerializer.Serialize(requestBody, CoreCompactJsonContext.Default.AnthropicMessagesRequest);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");

            using var request = new HttpRequestMessage(HttpMethod.Post, BuildAnthropicMessagesEndpoint(baseUrl))
            {
                Content = content
            };
            request.Headers.Add("x-api-key", config.ApiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct);
            var responseJson = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("Anthropic API error {StatusCode}", (int)response.StatusCode);
                throw new LlmApiException(ApiFailureInfo.FromStatusCode(response.StatusCode, responseJson, config.ApiKey));
            }

            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            RecordUsage(root);

            // Anthropic 可能先返回 thinking 块，正文不一定是 content[0]。
            if (root.TryGetProperty("content", out var contentElement))
            {
                if (contentElement.ValueKind == JsonValueKind.String)
                    return contentElement.GetString() ?? "";

                if (contentElement.ValueKind == JsonValueKind.Array)
                {
                    var textParts = new List<string>();
                    foreach (var block in contentElement.EnumerateArray())
                    {
                        if (block.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(block.GetString()))
                        {
                            textParts.Add(block.GetString()!);
                        }

                        if (block.ValueKind == JsonValueKind.Object &&
                            block.TryGetProperty("text", out var text) &&
                            !string.IsNullOrWhiteSpace(text.GetString()))
                        {
                            // 部分 Anthropic 兼容服务以 {"type":"thinking","text":...} 形态输出推理过程，
                            // 思考文本不是播报正文，不能拼进 DJ 台词
                            var blockType = block.TryGetProperty("type", out var typeEl) &&
                                            typeEl.ValueKind == JsonValueKind.String
                                ? typeEl.GetString()
                                : null;
                            if (blockType is "thinking" or "redacted_thinking")
                                continue;

                            textParts.Add(text.GetString()!);
                        }
                    }

                    if (textParts.Count > 0)
                        return string.Join("\n", textParts);

                    // content 存在但没有任何正文块：思考型模型把 max_tokens 烧在思考阶段
                    // 是典型场景（GLM 等），与"结构不符"分开报，不再误导排查方向
                    var stopReason = root.TryGetProperty("stop_reason", out var stopReasonEl) &&
                                     stopReasonEl.ValueKind == JsonValueKind.String
                        ? stopReasonEl.GetString()
                        : null;
                    throw new LlmApiException(stopReason == "max_tokens"
                        ? new ApiFailureInfo(
                            ApiFailureKind.InvalidResponse,
                            AppLanguage.T("AI 思考超限未产出正文", "AI ran out of output budget while thinking"),
                            AppLanguage.T("模型的思考过程耗尽了输出上限（max_tokens），正文没有生成。",
                                "The model's reasoning consumed the entire output budget (max_tokens) before any text was generated."),
                            AppLanguage.T("请重试，或更换输出更紧凑的模型。",
                                "Try again, or switch to a more concise model."))
                        : new ApiFailureInfo(
                            ApiFailureKind.InvalidResponse,
                            AppLanguage.T("AI 返回了空回复", "AI returned an empty reply"),
                            AppLanguage.T("模型未返回任何正文内容（可能被内容过滤拦截）。",
                                "The model returned no body text (possibly blocked by content filtering)."),
                            AppLanguage.T("请重试，或检查模型/服务是否支持当前请求。",
                                "Try again, or check whether the model/service supports this request.")));
                }
            }

            Log.Warning("Unrecognized Anthropic response format");
            throw new LlmApiException(new ApiFailureInfo(
                ApiFailureKind.InvalidResponse,
                "AI 返回了无法识别的格式",
                "响应不是预期的 Anthropic messages 结构。",
                "请检查设置中的模型名称与服务地址是否匹配，或稍后重试。"));
        }, timeoutCts.Token, maxRetries: 2);
    }

    public bool IsConfigured()
    {
        var config = _config;
        var provider = config.Provider;
        if (provider is null)
            return false;

        if (string.IsNullOrWhiteSpace((config.Model ?? string.Empty).Trim()))
            return false;

        return provider.Equals("local", StringComparison.OrdinalIgnoreCase) ||
               !string.IsNullOrWhiteSpace(config.ApiKey);
    }

    private static string NormalizeProvider(string? provider) => provider?.ToLowerInvariant() switch
    {
        "claude" or "anthropic" => "anthropic",
        "ollama" or "local" => "local",
        _ => "openai"
    };

    internal static string BuildOpenAiChatCompletionsEndpoint(string baseUrl)
    {
        var normalized = baseUrl.Trim().TrimEnd('/');
        if (normalized.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return normalized;
        return $"{normalized}/chat/completions";
    }

    internal static string BuildOpenAiModelsEndpoint(string baseUrl)
    {
        var normalized = baseUrl.Trim().TrimEnd('/');
        if (normalized.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^17].TrimEnd('/');
        return $"{normalized}/models";
    }

    internal static string BuildAnthropicModelsEndpoint(string baseUrl)
    {
        var normalized = baseUrl.Trim().TrimEnd('/');
        if (normalized.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^9].TrimEnd('/');
        // limit=1000：官方 List Models 默认分页 20 条会静默截断候选（上限即 1000）
        return (normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{normalized}/models"
            : $"{normalized}/v1/models") + "?limit=1000";
    }

    private static string BuildAnthropicMessagesEndpoint(string baseUrl)
    {
        // Kimi 等兼容服务可能给出 /v1 的上一级 Base URL，标准 Anthropic 地址则通常已经包含 /v1。
        var normalized = baseUrl.TrimEnd('/');
        if (normalized.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            return normalized;
        if (normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{normalized}/messages";

        return $"{normalized}/v1/messages";
    }

    internal sealed record LlmMessagePayload(string role, string content);

    internal sealed record LlmThinkingOption(string type);

    internal sealed class OpenAiChatRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; init; } = string.Empty;

        [JsonPropertyName("messages")]
        public List<LlmMessagePayload> Messages { get; init; } = new();

        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; init; }

        [JsonPropertyName("temperature")]
        public double Temperature { get; init; }

        [JsonPropertyName("reasoning_effort")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReasoningEffort { get; init; }

        [JsonPropertyName("thinking")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LlmThinkingOption? Thinking { get; init; }
    }

    internal sealed class AnthropicMessagesRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; init; } = string.Empty;

        [JsonPropertyName("system")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? System { get; init; }

        [JsonPropertyName("messages")]
        public List<LlmMessagePayload> Messages { get; init; } = new();

        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; init; }
    }
}
