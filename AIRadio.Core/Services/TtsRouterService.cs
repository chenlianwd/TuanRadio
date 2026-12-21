using System;
using System.Collections.Generic;
using System.IO;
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
/// 多引擎 TTS 路由器：
/// - 默认走免费内置的 EdgeTtsService；
/// - 支持按主播配置路由至 OpenAI 兼容 TTS（含硅基流动 CosyVoice / Kokoro / ChatTTS 等）、
///   GPT-SoVITS v2 本地 HTTP API 或 Fish Audio API；
/// - 所有外部 API Key 经 ISecureStorage 读取，日志对端点 URL 脱敏；
/// - 外部服务不可用时支持自动回退 Edge TTS，保证电台播报不中断。
/// </summary>
public sealed class TtsRouterService : ITtsService, IDisposable
{
    public const int MaxAudioResponseBytes = 15 * 1024 * 1024;
    private static readonly TimeSpan ExternalSynthesisTimeout = TimeSpan.FromSeconds(35);
    public const string DefaultFishAudioBaseUrl = "https://api.fish.audio";

    private readonly ITtsService _edgeTts;
    private readonly HttpClient _httpClient;
    private readonly ISecureStorage? _secureStorage;
    private int _disposed;

    public bool FallbackToEdgeEnabled { get; set; } = true;

    /// <summary>最近一次外部 TTS 触发自动回退时的简短用户可读提示（成功走外部或 Edge 原生调用时清零）。</summary>
    public string? LastFallbackNotice { get; private set; }

    public bool IsSleepMode
    {
        get => _edgeTts is EdgeTtsService edge && edge.IsSleepMode;
        set
        {
            if (_edgeTts is EdgeTtsService edge)
                edge.IsSleepMode = value;
        }
    }

    public TtsRouterService(
        HttpClient httpClient,
        ISecureStorage? secureStorage = null,
        ITtsService? edgeTts = null)
    {
        _httpClient = httpClient;
        _secureStorage = secureStorage;
        _edgeTts = edgeTts ?? new EdgeTtsService(httpClient);
    }

    public Task<byte[]> SynthesizeAsync(string text, string voiceId, string emotion = "neutral")
        => SynthesizeAsync(text, voiceId, emotion, CancellationToken.None);

    public Task<byte[]> SynthesizeAsync(string text, string voiceId, string emotion, CancellationToken cancellationToken)
    {
        LastFallbackNotice = null;
        return _edgeTts.SynthesizeAsync(text, voiceId, emotion, cancellationToken);
    }

    public async Task<byte[]> SynthesizeAsync(TtsSynthesisRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Text) || Volatile.Read(ref _disposed) != 0)
            return Array.Empty<byte>();

        IsSleepMode = request.IsSleepMode;
        LastFallbackNotice = null;

        var custom = request.CustomTts;
        var engine = TtsEngineKinds.Normalize(custom?.Engine);
        var effectiveVoiceId = string.IsNullOrWhiteSpace(request.VoiceId) ? "female-shaonv" : request.VoiceId;
        var effectivePitch = CharacterTtsConfig.ClampEdgePitch(
            request.EdgePitchHz != 0 ? request.EdgePitchHz : (custom?.EdgePitchHz ?? 0));
        var effectiveRate = CharacterTtsConfig.ClampEdgeRate(
            request.EdgeRatePct != 0 ? request.EdgeRatePct : (custom?.EdgeRatePct ?? 0));

        if (custom == null || !TtsEngineKinds.IsExternal(engine))
        {
            return await SynthesizeWithEdgeAsync(
                request.Text,
                effectiveVoiceId,
                request.Emotion,
                request.IsSleepMode,
                effectivePitch,
                effectiveRate,
                cancellationToken);
        }

        try
        {
            return await SynthesizeExternalAsync(request, custom, engine, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            throw;
        }
        catch (Exception ex) when (request.AllowFallbackToEdge && FallbackToEdgeEnabled)
        {
            var safeEndpoint = SanitizeUrlForLog(custom.BaseUrl);
            Log.Warning(ex, "External TTS ({Engine}, {Endpoint}) failed; falling back to Edge TTS", engine, safeEndpoint);
            LastFallbackNotice = AppLanguage.T(
                $"外部语音（{GetEngineDisplayName(engine)}）暂不可用，已临时回退 Edge TTS。",
                $"External voice ({GetEngineDisplayName(engine)}) is unavailable; fell back to Edge TTS.");

            return await SynthesizeWithEdgeAsync(
                request.Text,
                effectiveVoiceId,
                request.Emotion,
                request.IsSleepMode,
                effectivePitch,
                effectiveRate,
                cancellationToken);
        }
    }

    private Task<byte[]> SynthesizeWithEdgeAsync(
        string text,
        string voiceId,
        string emotion,
        bool isSleepMode,
        int edgePitchHz,
        int edgeRatePct,
        CancellationToken cancellationToken)
    {
        if (edgePitchHz == 0 && edgeRatePct == 0 && _edgeTts is not EdgeTtsService)
            return _edgeTts.SynthesizeAsync(text, voiceId, emotion, cancellationToken);

        return _edgeTts.SynthesizeAsync(new TtsSynthesisRequest
        {
            Text = text,
            VoiceId = voiceId,
            Emotion = emotion,
            IsSleepMode = isSleepMode,
            EdgePitchHz = edgePitchHz,
            EdgeRatePct = edgeRatePct
        }, cancellationToken);
    }

    public Task<IReadOnlyList<VoiceOption>> GetVoicesAsync()
        => _edgeTts.GetVoicesAsync();

    internal static string GetEngineDisplayName(string engine) => TtsEngineKinds.Normalize(engine) switch
    {
        TtsEngineKinds.OpenAiCompatible => "OpenAI TTS",
        TtsEngineKinds.GptSovits => "GPT-SoVITS",
        TtsEngineKinds.FishAudio => "Fish Audio",
        _ => "Edge TTS"
    };

    internal static Uri BuildValidatedEndpoint(string engine, string? rawBaseUrl)
    {
        var normalized = TtsEngineKinds.Normalize(engine);
        var baseText = rawBaseUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(baseText) && normalized == TtsEngineKinds.FishAudio)
            baseText = DefaultFishAudioBaseUrl;

        if (!Uri.TryCreate(baseText, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(baseUri.Host))
        {
            throw new InvalidOperationException(AppLanguage.T(
                "语音服务地址无效，请填写以 http:// 或 https:// 开头的完整地址。",
                "Invalid TTS endpoint URL. Please provide a full http:// or https:// URL."));
        }

        var builder = new UriBuilder(baseUri) { Fragment = string.Empty };
        var path = (builder.Path ?? string.Empty).TrimEnd('/');
        builder.Path = normalized switch
        {
            TtsEngineKinds.OpenAiCompatible =>
                path.EndsWith("/audio/speech", StringComparison.OrdinalIgnoreCase)
                    ? path
                    : $"{path}/audio/speech",
            TtsEngineKinds.GptSovits =>
                path.EndsWith("/tts", StringComparison.OrdinalIgnoreCase)
                    ? path
                    : $"{path}/tts",
            TtsEngineKinds.FishAudio =>
                path.EndsWith("/v1/tts", StringComparison.OrdinalIgnoreCase)
                    ? path
                    : $"{path}/v1/tts",
            _ => string.IsNullOrEmpty(path) ? "/" : path
        };

        return builder.Uri;
    }

    internal static string SanitizeUrlForLog(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return "(empty)";
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return "(invalid-url)";
        return uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}"
            : $"{uri.Scheme}://{uri.Host}:{uri.Port}{uri.AbsolutePath}";
    }

    private async Task<byte[]> SynthesizeExternalAsync(
        TtsSynthesisRequest request,
        CharacterTtsConfig config,
        string engine,
        CancellationToken cancellationToken)
    {
        var endpoint = BuildValidatedEndpoint(engine, config.BaseUrl);
        var apiKey = await ResolveApiKeyAsync(request, config);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            if (HasNonAscii(apiKey))
            {
                throw new InvalidOperationException(AppLanguage.T(
                    "语音服务 API Key 包含非 ASCII 字符，请检查后重新粘贴。",
                    "The TTS API key contains non-ASCII characters; please re-paste it."));
            }
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        // Fish Audio 官方云端通过 HTTP Header "model" 区分付费与免费档（如 s3-pro-free / s3-pro）；
        // 留空时不发送，兼容本地自建 Fish Speech API Server。
        if (engine == TtsEngineKinds.FishAudio && !string.IsNullOrWhiteSpace(config.Model))
        {
            var fishModel = config.Model.Trim();
            if (HasNonAscii(fishModel))
            {
                throw new InvalidOperationException(AppLanguage.T(
                    "Fish Audio 模型名称包含非法字符，请仅使用英文、数字、点或连字符（如 s3-pro-free）。",
                    "The Fish Audio model header contains invalid characters (e.g. use s3-pro-free)."));
            }
            req.Headers.TryAddWithoutValidation("model", fishModel);
        }

        var speed = Math.Clamp(config.Speed <= 0 ? 1.0 : config.Speed, 0.5, 2.0);
        if (request.IsSleepMode)
            speed = Math.Max(0.5, Math.Round(speed * 0.90, 2));

        string payloadJson = engine switch
        {
            TtsEngineKinds.OpenAiCompatible => BuildOpenAiPayload(request.Text, config, speed),
            TtsEngineKinds.GptSovits => BuildGptSovitsPayload(request.Text, config, speed),
            TtsEngineKinds.FishAudio => BuildFishAudioPayload(request.Text, config),
            _ => throw new NotSupportedException($"Unsupported TTS engine: {engine}")
        };

        req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ExternalSynthesisTimeout);

        using var response = await _httpClient.SendAsync(
            req,
            HttpCompletionOption.ResponseHeadersRead,
            timeoutCts.Token);

        if (!response.IsSuccessStatusCode)
        {
            var errSnippet = await ReadBoundedTextSnippetAsync(response.Content, 300, apiKey, timeoutCts.Token);
            throw new HttpRequestException(
                $"TTS {engine} returned HTTP {(int)response.StatusCode}: {errSnippet}",
                null,
                response.StatusCode);
        }

        var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
            contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            var errSnippet = await ReadBoundedTextSnippetAsync(response.Content, 300, apiKey, timeoutCts.Token);
            throw new InvalidOperationException($"TTS {engine} returned non-audio content ({contentType}): {errSnippet}");
        }

        if (response.Content.Headers.ContentLength is long declaredLen && declaredLen > MaxAudioResponseBytes)
            throw new InvalidOperationException("TTS audio response exceeded the 15 MB size limit.");

        var audio = await ReadBoundedBytesAsync(response.Content, MaxAudioResponseBytes, timeoutCts.Token);
        if (audio.Length == 0)
            throw new TtsEmptyAudioException($"TTS {engine} returned empty audio.");

        return audio;
    }

    private async Task<string?> ResolveApiKeyAsync(TtsSynthesisRequest request, CharacterTtsConfig config)
    {
        if (request.UseApiKeyOverride)
            return string.IsNullOrWhiteSpace(request.ApiKeyOverride) ? null : request.ApiKeyOverride.Trim();

        if (!string.IsNullOrWhiteSpace(request.ApiKeyOverride))
            return request.ApiKeyOverride.Trim();

        if (_secureStorage != null && !string.IsNullOrWhiteSpace(config.ApiKeySlot))
        {
            var stored = await _secureStorage.GetApiKeyAsync(config.ApiKeySlot);
            if (!string.IsNullOrWhiteSpace(stored))
                return stored.Trim();
        }

        return null;
    }

    private static string BuildOpenAiPayload(string text, CharacterTtsConfig config, double speed)
    {
        var model = string.IsNullOrWhiteSpace(config.Model) ? "tts-1" : config.Model.Trim();
        var voice = string.IsNullOrWhiteSpace(config.Voice) ? "alloy" : config.Voice.Trim();
        return JsonSerializer.Serialize(new OpenAiTtsRequest
        {
            Model = model,
            Input = text,
            Voice = voice,
            ResponseFormat = "mp3",
            Speed = speed
        }, CoreRelaxedJsonContext.Relaxed.OpenAiTtsRequest);
    }

    private static string BuildGptSovitsPayload(string text, CharacterTtsConfig config, double speed)
    {
        var refAudio = config.RefAudioPath?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(refAudio))
        {
            throw new InvalidOperationException(AppLanguage.T(
                "GPT-SoVITS 需要填写参考音频文件路径（ref_audio_path）。",
                "GPT-SoVITS requires a reference audio file path (ref_audio_path)."));
        }

        var promptLang = string.IsNullOrWhiteSpace(config.PromptLang) ? "zh" : config.PromptLang.Trim();
        var textLang = string.IsNullOrWhiteSpace(config.TextLang) ? "auto" : config.TextLang.Trim();
        var promptText = config.PromptText?.Trim() ?? string.Empty;

        return JsonSerializer.Serialize(new GptSovitsTtsRequest
        {
            Text = text,
            TextLang = textLang,
            RefAudioPath = refAudio,
            PromptLang = promptLang,
            PromptText = promptText,
            MediaType = "wav",
            StreamingMode = false,
            SpeedFactor = speed
        }, CoreRelaxedJsonContext.Relaxed.GptSovitsTtsRequest);
    }

    private static string BuildFishAudioPayload(string text, CharacterTtsConfig config)
    {
        var referenceId = config.Voice?.Trim() ?? string.Empty;
        return JsonSerializer.Serialize(new FishAudioTtsRequest
        {
            Text = text,
            ReferenceId = string.IsNullOrEmpty(referenceId) ? null : referenceId,
            Format = "mp3",
            Normalize = true
        }, CoreRelaxedJsonContext.Relaxed.FishAudioTtsRequest);
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException("TTS audio response exceeded the 15 MB size limit.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static async Task<string> ReadBoundedTextSnippetAsync(
        HttpContent content,
        int maxChars,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await ReadBoundedBytesAsync(content, 4096, cancellationToken);
            var text = Encoding.UTF8.GetString(bytes);
            if (ApiFailureInfo.TryReadServerMessage(text, out var message))
                text = message;
            // 先脱敏再截断，否则分界处可能留下部分密钥。
            text = ApiFailureInfo.RedactSecret(text, apiKey).Replace('\r', ' ').Replace('\n', ' ').Trim();
            return text.Length <= maxChars ? text : text[..maxChars];
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool HasNonAscii(string value)
    {
        foreach (var ch in value)
        {
            if (ch > 0x7F || char.IsControl(ch))
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_edgeTts is IDisposable disposable)
            disposable.Dispose();
    }

    internal sealed class OpenAiTtsRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; init; } = string.Empty;

        [JsonPropertyName("input")]
        public string Input { get; init; } = string.Empty;

        [JsonPropertyName("voice")]
        public string Voice { get; init; } = string.Empty;

        [JsonPropertyName("response_format")]
        public string ResponseFormat { get; init; } = "mp3";

        [JsonPropertyName("speed")]
        public double Speed { get; init; } = 1.0;
    }

    internal sealed class GptSovitsTtsRequest
    {
        [JsonPropertyName("text")]
        public string Text { get; init; } = string.Empty;

        [JsonPropertyName("text_lang")]
        public string TextLang { get; init; } = "auto";

        [JsonPropertyName("ref_audio_path")]
        public string RefAudioPath { get; init; } = string.Empty;

        [JsonPropertyName("prompt_lang")]
        public string PromptLang { get; init; } = "zh";

        [JsonPropertyName("prompt_text")]
        public string PromptText { get; init; } = string.Empty;

        [JsonPropertyName("media_type")]
        public string MediaType { get; init; } = "wav";

        [JsonPropertyName("streaming_mode")]
        public bool StreamingMode { get; init; }

        [JsonPropertyName("speed_factor")]
        public double SpeedFactor { get; init; } = 1.0;
    }

    internal sealed class FishAudioTtsRequest
    {
        [JsonPropertyName("text")]
        public string Text { get; init; } = string.Empty;

        [JsonPropertyName("reference_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReferenceId { get; init; }

        [JsonPropertyName("format")]
        public string Format { get; init; } = "mp3";

        [JsonPropertyName("normalize")]
        public bool Normalize { get; init; } = true;
    }
}
