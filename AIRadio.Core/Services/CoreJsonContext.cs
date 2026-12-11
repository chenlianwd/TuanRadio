using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 核心域默认（紧凑）JSON 源生成上下文：覆盖 LLM 请求体与 Edge TTS 音色列表，消除裁剪警告（IL2026）。
/// </summary>
[JsonSerializable(typeof(LLMService.OpenAiChatRequest))]
[JsonSerializable(typeof(LLMService.AnthropicMessagesRequest))]
[JsonSerializable(typeof(List<EdgeTtsService.EdgeVoice>))]
internal sealed partial class CoreCompactJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 核心域非转义（UnsafeRelaxedJsonEscaping）JSON 源生成上下文：覆盖外部 TTS 请求体，避免中文被转义。
/// </summary>
[JsonSerializable(typeof(TtsRouterService.OpenAiTtsRequest))]
[JsonSerializable(typeof(TtsRouterService.GptSovitsTtsRequest))]
[JsonSerializable(typeof(TtsRouterService.FishAudioTtsRequest))]
internal sealed partial class CoreRelaxedJsonContext : JsonSerializerContext
{
    public static CoreRelaxedJsonContext Relaxed { get; } = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

/// <summary>
/// 收听画像持久化（缩进 + 枚举字符串化）JSON 源生成上下文，与既有 listener_profile.json 格式完全兼容。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ListeningProfileService.ListenerProfileData))]
internal sealed partial class CoreProfileJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 自定义主播与角色卡清单（缩进 + snake_case + 大小写不敏感）JSON 源生成上下文。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CustomCharacterStore.CustomCharacterFilePayload))]
[JsonSerializable(typeof(CharacterCardArchiveService.CharacterCardManifest))]
internal sealed partial class CoreSnakeCaseJsonContext : JsonSerializerContext
{
}
