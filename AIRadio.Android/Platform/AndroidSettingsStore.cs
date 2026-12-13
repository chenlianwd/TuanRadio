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
    public bool AiSetupPromptDismissed { get; set; }

    // LLM 非敏感端点配置（API Key 独立存 AndroidSecureStorage）
    public string LlmPresetId { get; set; } = LlmProviderCatalog.FreeCloudPresetId;
    public string LlmEndpointId { get; set; } = LlmProviderCatalog.FreeCloudEndpointId;
    public string LlmProtocol { get; set; } = "openai";
    public string LlmBaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";
    public string LlmModel { get; set; } = LlmProviderCatalog.FreeCloudModelId;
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
    /// 启动时同步预读界面语言设置。其余设置仍在后台异步加载（晚于首帧），但语言必须赶在界面
    /// 构建之前定下，否则手动指定的语言会先闪一帧系统语言。只取语言一项，读不到或读不懂时
    /// 保持默认，完整加载随后照常进行。
    /// </summary>
    public void PreloadLanguageMode()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;

            var json = File.ReadAllText(_filePath);
            var loaded = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize(json, AndroidSettingsJsonContext.Default.AndroidAppSettings);
            if (loaded is not null)
                Current.LanguageMode = loaded.LanguageMode;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"Preload language warning: {ex.GetType().Name}");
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
