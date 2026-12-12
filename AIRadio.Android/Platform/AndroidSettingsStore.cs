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
