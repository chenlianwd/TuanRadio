using System;

namespace AIRadio.Desktop.Models;

/// <summary>
/// 支持的 TTS 引擎协议标识。
/// </summary>
public static class TtsEngineKinds
{
    /// <summary>内置微软 Edge TTS（免费零配置，同时作为外部引擎失败时的默认回退）。</summary>
    public const string Edge = "edge";

    /// <summary>OpenAI 兼容 /audio/speech 协议（覆盖 OpenAI、硅基流动 CosyVoice、Kokoro-FastAPI、ChatTTS 等）。</summary>
    public const string OpenAiCompatible = "openai_compatible";

    /// <summary>GPT-SoVITS v2 本地 HTTP API（/tts，开源免费二次元/游戏角色声线克隆主力）。</summary>
    public const string GptSovits = "gpt_sovits";

    /// <summary>Fish Audio 云端或开源自建 API（/v1/tts）。</summary>
    public const string FishAudio = "fish_audio";

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Edge;

        return value.Trim().ToLowerInvariant() switch
        {
            OpenAiCompatible or "openai" => OpenAiCompatible,
            GptSovits or "gptsovits" or "gpt-sovits" => GptSovits,
            FishAudio or "fish" or "fish-audio" => FishAudio,
            _ => Edge
        };
    }

    public static bool IsExternal(string? value)
        => !string.Equals(Normalize(value), Edge, StringComparison.Ordinal);
}

/// <summary>
/// 自定义主播头像配置：支持写实原图、24×24 复古像素化开关以及可选多帧（张嘴/眨眼）口型联动。
/// </summary>
public class CharacterAvatarConfig
{
    /// <summary>是否启用复古像素风滤镜（false 保留原图，true 渲染为 24×24 最近邻像素风）。</summary>
    public bool Pixelate { get; set; }

    /// <summary>待机（闭嘴）头像文件名（单段相对文件名，存放于角色专属资产目录）。</summary>
    public string IdleImageFile { get; set; } = string.Empty;

    /// <summary>可选：说话（张嘴）帧文件名。</summary>
    public string SpeakingImageFile { get; set; } = string.Empty;

    /// <summary>可选：眨眼帧文件名。</summary>
    public string BlinkImageFile { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasCustomImage => !string.IsNullOrWhiteSpace(IdleImageFile);

    public CharacterAvatarConfig Clone() => new()
    {
        Pixelate = Pixelate,
        IdleImageFile = IdleImageFile,
        SpeakingImageFile = SpeakingImageFile,
        BlinkImageFile = BlinkImageFile
    };
}

/// <summary>
/// 主播专属外部 TTS 引擎参数（敏感 API Key 不存于此，仅保存安全存储槽位名）。
/// </summary>
public class CharacterTtsConfig
{
    public const int MinEdgePitchHz = -10;
    public const int MaxEdgePitchHz = 10;
    public const int MinEdgeRatePct = -25;
    public const int MaxEdgeRatePct = 25;

    public string Engine { get; set; } = TtsEngineKinds.Edge;
    public string BaseUrl { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    /// <summary>OpenAI 兼容接口的 voice 字段，或 Fish Audio 的 reference_id。</summary>
    public string Voice { get; set; } = string.Empty;
    /// <summary>GPT-SoVITS 本机参考音频路径（导出角色卡时强制剥离，导入时强制置空）。</summary>
    public string RefAudioPath { get; set; } = string.Empty;
    /// <summary>GPT-SoVITS 参考音频对应的文本内容。</summary>
    public string PromptText { get; set; } = string.Empty;
    public string PromptLang { get; set; } = "zh";
    public string TextLang { get; set; } = "auto";
    public double Speed { get; set; } = 1.0;
    /// <summary>Edge TTS 主播音调微调（Hz，范围 -10 到 +10，0 为默认）。</summary>
    public int EdgePitchHz { get; set; }
    /// <summary>Edge TTS 主播语速微调（%，范围 -25 到 +25，0 为默认）。</summary>
    public int EdgeRatePct { get; set; }
    /// <summary>ISecureStorage 密钥槽位名（例如 tts_char_custom_xxx），绝不存明文密钥。</summary>
    public string ApiKeySlot { get; set; } = string.Empty;

    public static int ClampEdgePitch(int value) => Math.Clamp(value, MinEdgePitchHz, MaxEdgePitchHz);
    public static int ClampEdgeRate(int value) => Math.Clamp(value, MinEdgeRatePct, MaxEdgeRatePct);

    public CharacterTtsConfig Clone() => new()
    {
        Engine = TtsEngineKinds.Normalize(Engine),
        BaseUrl = BaseUrl,
        Model = Model,
        Voice = Voice,
        RefAudioPath = RefAudioPath,
        PromptText = PromptText,
        PromptLang = string.IsNullOrWhiteSpace(PromptLang) ? "zh" : PromptLang,
        TextLang = string.IsNullOrWhiteSpace(TextLang) ? "auto" : TextLang,
        Speed = Math.Clamp(Speed <= 0 ? 1.0 : Speed, 0.5, 2.0),
        EdgePitchHz = ClampEdgePitch(EdgePitchHz),
        EdgeRatePct = ClampEdgeRate(EdgeRatePct),
        ApiKeySlot = ApiKeySlot
    };
}

/// <summary>
/// 结构化语音合成请求，供多引擎 TTS 路由器按主播绑定分发并在失败时平滑回退。
/// </summary>
public sealed class TtsSynthesisRequest
{
    public required string Text { get; init; }
    public string VoiceId { get; init; } = string.Empty;
    public string Emotion { get; init; } = "neutral";
    public bool IsSleepMode { get; init; }
    /// <summary>Edge TTS 音调微调（Hz，0 为不调整）。</summary>
    public int EdgePitchHz { get; init; }
    /// <summary>Edge TTS 语速微调（%，0 为不调整）。</summary>
    public int EdgeRatePct { get; init; }
    public CharacterTtsConfig? CustomTts { get; init; }
    /// <summary>试听未保存草稿时的临时 API Key（仅内存透传，不落盘不入日志）。</summary>
    public string? ApiKeyOverride { get; init; }
    /// <summary>为 true 时严格采用 ApiKeyOverride（即便为空也不回查 ISecureStorage 旧密钥）。</summary>
    public bool UseApiKeyOverride { get; init; }
    /// <summary>外部引擎失败时是否允许自动回退到 Edge TTS（试听外部引擎时可设 false 以便暴露真实报错）。</summary>
    public bool AllowFallbackToEdge { get; init; } = true;
}
