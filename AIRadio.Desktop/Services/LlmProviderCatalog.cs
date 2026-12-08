using System;
using System.Collections.Generic;
using System.Linq;

namespace AIRadio.Desktop.Services;

/// <summary>单个预设服务商下可选接口端点（协议格式 / 区域 / 专属套餐入口）的定义。</summary>
public sealed record LlmEndpointSpec(
    string Id,
    string NameZh,
    string NameEn,
    string Protocol,
    string BaseUrl,
    IReadOnlyList<string> Models,
    string? HintZh = null,
    string? HintEn = null,
    // 必须留在末尾：12 个预设全按位置参数构造，中段插入会整体错位
    IReadOnlyList<string>? FreeModels = null,
    string? CredentialDomainOverride = null,
    string? KeyPageUrl = null)
{
    public string DisplayName => AppLanguage.T(NameZh, NameEn);

    public string Hint => string.IsNullOrEmpty(HintZh) && string.IsNullOrEmpty(HintEn)
        ? string.Empty
        : AppLanguage.T(HintZh ?? string.Empty, HintEn ?? string.Empty);

    /// <summary>
    /// 指定模型是否在免费清单内（仅收已核实免费的型号，供界面标注「免费」角标）。
    /// </summary>
    public bool IsFreeModel(string? modelId) =>
        FreeModels is { Count: > 0 } &&
        modelId != null &&
        FreeModels.Contains(modelId, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 凭据计费域标识：默认同服务商下通用 OpenAI/Anthropic 端点共享默认空域（""），
    /// Coding Plan 专属套餐（"coding"）、国际站（"intl"）或显式覆写的端点使用独立凭据域，
    /// 防止不同套餐/站点的 API Key 互相覆盖。
    /// </summary>
    public string CredentialDomain => string.IsNullOrWhiteSpace(CredentialDomainOverride)
        ? LlmProviderCatalog.ResolveCredentialDomain(Id)
        : CredentialDomainOverride.Trim();
}

/// <summary>主流大模型服务商预设定义（含多个兼容端点与常用模型清单）。</summary>
public sealed record LlmPresetSpec(
    string Id,
    string NameZh,
    string NameEn,
    IReadOnlyList<LlmEndpointSpec> Endpoints,
    bool IsCustom = false)
{
    public string DisplayName => AppLanguage.T(NameZh, NameEn);

    public bool HasFreeModel => Endpoints.Any(e => e.FreeModels is { Count: > 0 });

    public IReadOnlyList<string> FreeModelIds => Endpoints
        .Where(e => e.FreeModels is { Count: > 0 })
        .SelectMany(e => e.FreeModels!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}

/// <summary>内置大模型服务商目录、端点匹配与历史配置反推工具。</summary>
public static class LlmProviderCatalog
{
    public const string CustomId = "custom";

    /// <summary>
    /// 「免费开启」向导落定的云端配置：智谱通用 OpenAI 端点上的免费模型。
    /// 向导必须钉到通用端点：它要的是「模型标准 API」类型的 Key，与 Coding Plan 的套餐 Key
    /// 分开管理、互不通用；留有旧智谱档案的用户可能停在 Coding Plan 端点，标准 Key 在那个计费域必然鉴权失败。
    /// </summary>
    public const string FreeCloudPresetId = "zhipu";
    public const string FreeCloudEndpointId = "openai";
    /// <summary>
    /// 云端免费默认模型：实测 glm-4-flash 响应快（0.4~0.6s）且稳定；glm-4.7-flash 白天平台过载（1305）频繁，
    /// 保留在第二位并同样标注「免费」，供用户按需切换或作向导过载备选。
    /// </summary>
    public const string FreeCloudModelId = "glm-4-flash";
    /// <summary>智谱 API Keys 管理页；未登录会先跳到登录/注册。</summary>
    public const string FreeCloudKeyPageUrl = "https://bigmodel.cn/usercenter/proj-mgmt/apikeys";
    /// <summary>
    /// 首选免费模型平台过载时，向导改用它验证 Key 是否可用。只用于验证，不作为保存的型号。
    /// </summary>
    public const string FreeCloudFallbackModelId = "glm-4.7-flash";

    // 仅收「默认开启思考且已实测可关闭」的智谱通用端点型号，与界面免费清单解耦：
    // glm-4-flash 非思考型模型，不得向其注入多余的 thinking 字段
    private static readonly string[] ThinkingDisableModels = ["glm-4.7-flash"];

    /// <summary>
    /// 聊天请求体是否应显式关闭思考。仅对智谱通用端点白名单内且接口地址与官方一致的思考型免费模型生效：
    /// 同名模型走 Coding Plan 端点或自建中转时不在范围内。
    /// </summary>
    public static bool ShouldDisableThinking(string? baseUrl, string? model)
    {
        var endpoint = FindEndpoint(FindPreset(FreeCloudPresetId)!, FreeCloudEndpointId)!;
        var normalized = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        return normalized.Equals(endpoint.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(model) &&
               ThinkingDisableModels.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<LlmPresetSpec> All { get; } = new List<LlmPresetSpec>
    {
        new(
            "deepseek",
            "DeepSeek",
            "DeepSeek",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容",
                    "OpenAI-compatible",
                    "openai",
                    "https://api.deepseek.com/v1",
                    new[] { "deepseek-chat", "deepseek-reasoner" }),
                new(
                    "anthropic",
                    "Anthropic 兼容",
                    "Anthropic-compatible",
                    "anthropic",
                    "https://api.deepseek.com/anthropic",
                    new[] { "deepseek-chat", "deepseek-reasoner" })
            }),
        new(
            "zhipu",
            "智谱 GLM",
            "Zhipu GLM",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容（通用 · 含免费模型）",
                    "OpenAI-compatible (Standard · includes free models)",
                    "openai",
                    "https://open.bigmodel.cn/api/paas/v4",
                    // 首位即套用预设时的默认模型：glm-4-flash 实测最稳；glm-4.7-flash 紧随其后同样标「免费」。
                    // glm-4.5-flash 官方已安排下线（自动路由到 glm-4.7-flash），保留在列只为老用户芯片选中态不失配
                    new[] { "glm-4-flash", "glm-4.7-flash", "glm-4.5-flash", "glm-4.5-air", "glm-4.5", "glm-4.6", "glm-4.7", "glm-4-plus" },
                    "含免费模型 glm-4-flash（推荐，较稳定）、glm-4.7-flash（免费调用仍需智谱「模型标准 API」Key，Coding Plan 套餐 Key 不通用）",
                    "Includes free models glm-4-flash (recommended, steadier) and glm-4.7-flash (still requires a Zhipu “standard model API” key; Coding Plan keys don't work here)",
                    FreeModels: new[] { "glm-4-flash", "glm-4.7-flash" },
                    KeyPageUrl: FreeCloudKeyPageUrl),
                new(
                    "anthropic",
                    "Anthropic 兼容",
                    "Anthropic-compatible",
                    "anthropic",
                    "https://open.bigmodel.cn/api/anthropic",
                    new[] { "glm-4.7", "glm-4.6", "glm-4.5", "glm-4.5-air" },
                    "与通用端点独立保存 API Key；若使用 Coding Plan，请填写套餐专属 Key（免费模型 glm-4-flash / glm-4.7-flash 请切到「OpenAI 兼容（通用）」）",
                    "Stores its API key separately from the standard endpoint; use your Coding Plan key if subscribed (for free glm-4-flash / glm-4.7-flash, switch to OpenAI-compatible Standard)",
                    // 智谱的 Anthropic 兼容入口常用于 Coding Plan 套餐 Key，必须与通用 OpenAI 端点（免费/标准 Key）分槽保存
                    CredentialDomainOverride: "anthropic",
                    KeyPageUrl: FreeCloudKeyPageUrl),
                new(
                    "coding-openai",
                    "OpenAI 兼容（Coding Plan）",
                    "OpenAI-compatible (Coding Plan)",
                    "openai",
                    "https://open.bigmodel.cn/api/coding/paas/v4",
                    new[] { "glm-4.7", "glm-4.6", "glm-4.5" },
                    "需使用智谱 GLM Coding Plan 专属 API Key（免费模型 glm-4-flash / glm-4.7-flash 请切到「OpenAI 兼容（通用）」）",
                    "Requires a dedicated Zhipu GLM Coding Plan API key (for free glm-4-flash / glm-4.7-flash, switch to OpenAI-compatible Standard)",
                    KeyPageUrl: FreeCloudKeyPageUrl)
            }),
        new(
            "kimi",
            "Kimi (月之暗面)",
            "Kimi (Moonshot)",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容（国内）",
                    "OpenAI-compatible (China)",
                    "openai",
                    "https://api.moonshot.cn/v1",
                    new[] { "kimi-k2.5", "kimi-k2-turbo-preview", "kimi-k2-0905-preview", "moonshot-v1-8k", "moonshot-v1-32k" }),
                new(
                    "anthropic",
                    "Anthropic 兼容（国内）",
                    "Anthropic-compatible (China)",
                    "anthropic",
                    "https://api.moonshot.cn/anthropic",
                    new[] { "kimi-k2.5", "kimi-k2-turbo-preview", "kimi-k2-0905-preview" }),
                new(
                    "coding-anthropic",
                    "Anthropic 兼容（Kimi Code）",
                    "Anthropic-compatible (Kimi Code)",
                    "anthropic",
                    "https://api.kimi.com/coding",
                    new[] { "kimi-for-coding", "kimi-k2.5" },
                    "需使用 Kimi Code / 编程套餐专属 API Key",
                    "Requires a dedicated Kimi Code API key"),
                new(
                    "openai-intl",
                    "OpenAI 兼容（国际）",
                    "OpenAI-compatible (Global)",
                    "openai",
                    "https://api.moonshot.ai/v1",
                    new[] { "kimi-k2.5", "kimi-k2-turbo-preview", "kimi-k2-0905-preview" }),
                new(
                    "anthropic-intl",
                    "Anthropic 兼容（国际）",
                    "Anthropic-compatible (Global)",
                    "anthropic",
                    "https://api.moonshot.ai/anthropic",
                    new[] { "kimi-k2.5", "kimi-k2-turbo-preview", "kimi-k2-0905-preview" })
            }),
        new(
            "qwen",
            "通义千问 (百炼)",
            "Qwen (DashScope)",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容（通用）",
                    "OpenAI-compatible (Standard)",
                    "openai",
                    "https://dashscope.aliyuncs.com/compatible-mode/v1",
                    new[] { "qwen-plus", "qwen-turbo", "qwen-flash", "qwen-max", "qwen3-max" }),
                new(
                    "anthropic",
                    "Anthropic 兼容（通用）",
                    "Anthropic-compatible (Standard)",
                    "anthropic",
                    "https://dashscope.aliyuncs.com/apps/anthropic",
                    new[] { "qwen-plus", "qwen3-max", "qwen3-coder-plus" }),
                new(
                    "coding-openai",
                    "OpenAI 兼容（Coding Plan）",
                    "OpenAI-compatible (Coding Plan)",
                    "openai",
                    "https://coding.dashscope.aliyuncs.com/v1",
                    new[] { "qwen3-coder-plus", "qwen3.5-plus", "kimi-k2.5", "glm-4.7" },
                    "需使用阿里云百炼 Coding Plan 专属 API Key（sk-sp- 开头）",
                    "Requires an Alibaba DashScope Coding Plan API key (starts with sk-sp-)"),
                new(
                    "coding-anthropic",
                    "Anthropic 兼容（Coding Plan）",
                    "Anthropic-compatible (Coding Plan)",
                    "anthropic",
                    "https://coding.dashscope.aliyuncs.com/apps/anthropic",
                    new[] { "qwen3-coder-plus", "qwen3.5-plus", "kimi-k2.5", "glm-4.7" },
                    "需使用阿里云百炼 Coding Plan 专属 API Key（sk-sp- 开头）",
                    "Requires an Alibaba DashScope Coding Plan API key (starts with sk-sp-)")
            }),
        new(
            "minimax",
            "MiniMax",
            "MiniMax",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容（国内）",
                    "OpenAI-compatible (China)",
                    "openai",
                    "https://api.minimaxi.com/v1",
                    new[] { "MiniMax-M2.5", "MiniMax-M2.1", "MiniMax-Text-01" }),
                new(
                    "anthropic",
                    "Anthropic 兼容（国内）",
                    "Anthropic-compatible (China)",
                    "anthropic",
                    "https://api.minimaxi.com/anthropic",
                    new[] { "MiniMax-M2.5", "MiniMax-M2.1" }),
                new(
                    "openai-intl",
                    "OpenAI 兼容（国际）",
                    "OpenAI-compatible (Global)",
                    "openai",
                    "https://api.minimax.io/v1",
                    new[] { "MiniMax-M2.5", "MiniMax-M2.1" }),
                new(
                    "anthropic-intl",
                    "Anthropic 兼容（国际）",
                    "Anthropic-compatible (Global)",
                    "anthropic",
                    "https://api.minimax.io/anthropic",
                    new[] { "MiniMax-M2.5", "MiniMax-M2.1" })
            }),
        new(
            "siliconflow",
            "硅基流动",
            "SiliconFlow",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容（国内）",
                    "OpenAI-compatible (China)",
                    "openai",
                    "https://api.siliconflow.cn/v1",
                    new[] { "deepseek-ai/DeepSeek-V3", "deepseek-ai/DeepSeek-R1", "Qwen/Qwen3-8B", "Qwen/Qwen2.5-7B-Instruct", "zai-org/GLM-4.5-Air" }),
                new(
                    "openai-intl",
                    "OpenAI 兼容（国际）",
                    "OpenAI-compatible (Global)",
                    "openai",
                    "https://api.siliconflow.com/v1",
                    new[] { "deepseek-ai/DeepSeek-V3", "deepseek-ai/DeepSeek-R1", "Qwen/Qwen3-8B" })
            }),
        new(
            "doubao",
            "豆包 (火山方舟)",
            "Doubao (Volcengine Ark)",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容（北京）",
                    "OpenAI-compatible (Beijing)",
                    "openai",
                    "https://ark.cn-beijing.volces.com/api/v3",
                    new[] { "doubao-seed-1-6-250615", "doubao-1-5-pro-32k-250115", "doubao-1-5-lite-32k-250115" },
                    "也可直接输入火山方舟推理接入点 ID（如 ep-xxxx）",
                    "You can also type a Volcengine Ark endpoint ID (e.g. ep-xxxx)")
            }),
        new(
            "openai",
            "OpenAI",
            "OpenAI",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 官方",
                    "OpenAI Official",
                    "openai",
                    "https://api.openai.com/v1",
                    new[] { "gpt-4o-mini", "gpt-4.1-mini", "gpt-4.1", "gpt-4o" })
            }),
        new(
            "anthropic",
            "Anthropic (Claude)",
            "Anthropic (Claude)",
            new LlmEndpointSpec[]
            {
                new(
                    "anthropic",
                    "Anthropic 官方",
                    "Anthropic Official",
                    "anthropic",
                    "https://api.anthropic.com/v1",
                    new[] { "claude-sonnet-4-5", "claude-haiku-4-5", "claude-opus-4-5" })
            }),
        new(
            "gemini",
            "Google Gemini",
            "Google Gemini",
            new LlmEndpointSpec[]
            {
                new(
                    "openai",
                    "OpenAI 兼容",
                    "OpenAI-compatible",
                    "openai",
                    "https://generativelanguage.googleapis.com/v1beta/openai",
                    new[] { "gemini-2.5-flash", "gemini-2.5-pro", "gemini-2.0-flash" })
            }),
        new(
            "ollama",
            "本地模型 (Ollama)",
            "Local (Ollama / LM Studio)",
            new LlmEndpointSpec[]
            {
                new(
                    "ollama",
                    "Ollama 本地",
                    "Local Ollama",
                    "local",
                    "http://localhost:11434/v1",
                    Array.Empty<string>()),
                new(
                    "lmstudio",
                    "LM Studio 本地",
                    "Local LM Studio",
                    "local",
                    "http://localhost:1234/v1",
                    Array.Empty<string>())
            }),
        new(
            CustomId,
            "自定义",
            "Custom",
            Array.Empty<LlmEndpointSpec>(),
            IsCustom: true)
    };

    public static IReadOnlySet<string> NamedPresetIds { get; } = All
        .Where(p => !p.IsCustom)
        .Select(p => p.Id)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static LlmPresetSpec? FindPreset(string? presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId))
            return null;
        return All.FirstOrDefault(p => string.Equals(p.Id, presetId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static LlmEndpointSpec? FindEndpoint(LlmPresetSpec preset, string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return null;
        return preset.Endpoints.FirstOrDefault(e =>
            string.Equals(e.Id, endpointId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 根据服务商与端点 ID 解析凭据计费域：优先读取目录中该端点的显式覆写域，否则退回按端点 ID 规则推断。
    /// </summary>
    public static string ResolveCredentialDomain(string? presetId, string? endpointId)
    {
        if (!string.IsNullOrWhiteSpace(presetId) && !string.IsNullOrWhiteSpace(endpointId))
        {
            var preset = FindPreset(presetId);
            var endpoint = preset != null ? FindEndpoint(preset, endpointId) : null;
            if (endpoint != null)
                return endpoint.CredentialDomain;
        }
        return ResolveCredentialDomain(endpointId);
    }

    /// <summary>
    /// 根据端点 ID 解析凭据计费域：通用端点返回空串（沿用 <c>llm.preset.{id}</c> 主槽），
    /// Coding Plan 返回 <c>"coding"</c>，国际站返回 <c>"intl"</c>。
    /// </summary>
    public static string ResolveCredentialDomain(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return string.Empty;
        var trimmed = endpointId.Trim();
        if (trimmed.StartsWith("coding-", StringComparison.OrdinalIgnoreCase))
            return "coding";
        if (trimmed.EndsWith("-intl", StringComparison.OrdinalIgnoreCase))
            return "intl";
        return string.Empty;
    }

    /// <summary>
    /// 在服务商支持的端点中寻找匹配目标协议的端点，尽量保留当前端点变体语义（Coding Plan / 国际版 / 标准版）。
    /// </summary>
    public static LlmEndpointSpec? FindMatchingEndpointForProtocol(
        LlmPresetSpec preset,
        string protocol,
        string? currentEndpointId)
    {
        var candidates = preset.Endpoints
            .Where(e => string.Equals(e.Protocol, protocol, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(currentEndpointId))
        {
            var isCoding = currentEndpointId.StartsWith("coding-", StringComparison.OrdinalIgnoreCase);
            var isIntl = currentEndpointId.EndsWith("-intl", StringComparison.OrdinalIgnoreCase);

            if (isCoding)
            {
                var codingMatch = candidates.FirstOrDefault(e =>
                    e.Id.StartsWith("coding-", StringComparison.OrdinalIgnoreCase));
                if (codingMatch != null)
                    return codingMatch;
            }
            else if (isIntl)
            {
                var intlMatch = candidates.FirstOrDefault(e =>
                    e.Id.EndsWith("-intl", StringComparison.OrdinalIgnoreCase));
                if (intlMatch != null)
                    return intlMatch;
            }
            else
            {
                var standardMatch = candidates.FirstOrDefault(e =>
                    !e.Id.StartsWith("coding-", StringComparison.OrdinalIgnoreCase) &&
                    !e.Id.EndsWith("-intl", StringComparison.OrdinalIgnoreCase));
                if (standardMatch != null)
                    return standardMatch;
            }
        }

        return candidates[0];
    }

    /// <summary>归一化 Base URL 用于端点匹配：裁剪空白与尾斜杠，并剥离常见完整路径后缀。</summary>
    public static string NormalizeUrlForMatch(string? baseUrl)
    {
        var value = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (value.Length == 0)
            return string.Empty;

        if (value.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            value = value[..^17];
        else if (value.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
            value = value[..^12];
        else if (value.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            value = value[..^9];

        return value.TrimEnd('/');
    }

    /// <summary>根据旧版配置中的协议与 Base URL 反推对应服务商预设及端点。</summary>
    public static (string PresetId, string EndpointId) InferPresetFromConfig(string? provider, string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (CustomId, string.Empty);

        var normalized = NormalizeUrlForMatch(baseUrl);
        if (normalized.Length == 0)
            return (CustomId, string.Empty);

        var normalizedProvider = provider?.ToLowerInvariant() switch
        {
            "claude" or "anthropic" => "anthropic",
            "ollama" or "local" => "local",
            _ => "openai"
        };

        (string PresetId, string EndpointId)? anyProtocolMatch = null;

        foreach (var preset in All)
        {
            if (preset.IsCustom)
                continue;

            foreach (var endpoint in preset.Endpoints)
            {
                var endpointNormalized = NormalizeUrlForMatch(endpoint.BaseUrl);
                var isMatch = string.Equals(normalized, endpointNormalized, StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(endpoint.Protocol, "anthropic", StringComparison.OrdinalIgnoreCase) &&
                     !endpointNormalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(normalized, $"{endpointNormalized}/v1", StringComparison.OrdinalIgnoreCase));

                if (!isMatch)
                    continue;

                if (string.Equals(endpoint.Protocol, normalizedProvider, StringComparison.OrdinalIgnoreCase))
                    return (preset.Id, endpoint.Id);

                anyProtocolMatch ??= (preset.Id, endpoint.Id);
            }
        }

        if (anyProtocolMatch.HasValue)
            return anyProtocolMatch.Value;

        if (string.Equals(normalized, "https://api.deepseek.com", StringComparison.OrdinalIgnoreCase))
            return ("deepseek", "openai");
        if (string.Equals(normalized, "https://api.anthropic.com", StringComparison.OrdinalIgnoreCase))
            return ("anthropic", "anthropic");
        if (string.Equals(normalized, "https://api.openai.com", StringComparison.OrdinalIgnoreCase))
            return ("openai", "openai");
        if (string.Equals(normalized, "http://localhost:11434", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "http://127.0.0.1:11434", StringComparison.OrdinalIgnoreCase))
            return ("ollama", "ollama");
        if (string.Equals(normalized, "http://localhost:1234", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "http://127.0.0.1:1234", StringComparison.OrdinalIgnoreCase))
            return ("ollama", "lmstudio");

        return (CustomId, string.Empty);
    }
}
