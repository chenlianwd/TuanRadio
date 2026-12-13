using System.Text.Json;
using System.Text.Json.Serialization;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android 端非敏感偏好持久化模型（所有 API Key 与音源凭据均存 AndroidKeyStore，不进入此文件）。
/// </summary>
public sealed class AndroidAppSettings
{
    public int Version { get; set; } = 1;
    public bool IsDarkTheme { get; set; } = true;
    public string AccentPalette { get; set; } = "amber";
    public string SpectrumStyle { get; set; } = "bars";
    public bool StarfieldEnabled { get; set; } = true;
    public int VisualPerformanceTier { get; set; } = 1; // 1 = Balanced30
    public string LanguageMode { get; set; } = LanguageModes.System;
    public string CharacterId { get; set; } = "haru";
    public bool TtsEnabled { get; set; } = true;
    public bool ChatLearningEnabled { get; set; }
    public bool AiSetupPromptDismissed { get; set; }

    // LLM 非敏感端点配置（API Key 独立存 AndroidSecureStorage）
    public string LlmPresetId { get; set; } = LlmProviderCatalog.FreeCloudPresetId;
    public string LlmEndpointId { get; set; } = LlmProviderCatalog.FreeCloudEndpointId;
    public string LlmProtocol { get; set; } = "openai";
    public string LlmBaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";
    public string LlmModel { get; set; } = LlmProviderCatalog.FreeCloudModelId;

    // 播客倍速记住上次的档位，只对播客单集生效
    public float PodcastPlaybackRate { get; set; } = 1.0f;

    // 关掉过更新提示的那个版本；出了更新的版本还会再提示
    public string? DismissedUpdateVersion { get; set; }

    // 音源的顺序与启停：顺序里没写的音源排在后面，按默认顺序
    public List<string> MusicSourceOrder { get; set; } = new();
    public List<string> DisabledMusicSources { get; set; } = new();
    public string MusicSourcePolicy { get; set; } = "coverage";
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AndroidAppSettings))]
internal sealed partial class AndroidSettingsJsonContext : JsonSerializerContext
{
}

public sealed class AndroidSettingsStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AndroidAppSettings Current { get; private set; } = new();

    public AndroidSettingsStore(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _filePath = paths.GetAppDataPath("android-settings.json");
    }

    /// <summary>
    /// 启动时一次读出偏好，保证首帧语言和第一次搜索、播控使用相同的已保存设置。
    /// 读取失败时由后台初始化重试。
    /// </summary>
    public bool TryPreload()
    {
        try
        {
            if (!File.Exists(_filePath))
                return true;

            var json = File.ReadAllText(_filePath);
            var loaded = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize(json, AndroidSettingsJsonContext.Default.AndroidAppSettings);
            if (loaded is not null)
                Current = loaded;
            return true;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"Preload settings warning: {ex.GetType().Name}");
            return false;
        }
    }

    public async Task<AndroidAppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
                return Current;

            var json = await File.ReadAllTextAsync(_filePath, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var loaded = JsonSerializer.Deserialize(json, AndroidSettingsJsonContext.Default.AndroidAppSettings);
                if (loaded != null)
                    Current = loaded;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"Load settings warning: {ex.GetType().Name}");
        }
        finally
        {
            _gate.Release();
        }

        return Current;
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tmp = _filePath + ".tmp";
            var json = JsonSerializer.Serialize(Current, AndroidSettingsJsonContext.Default.AndroidAppSettings);
            await File.WriteAllTextAsync(tmp, json, cancellationToken).ConfigureAwait(false);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"Save settings warning: {ex.GetType().Name}");
        }
        finally
        {
            _gate.Release();
        }
    }
}
