using System.Text.Json;
using System.Text.Json.Serialization;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

internal sealed record AndroidSttConfiguration(string Endpoint, string Model, string ApiKey);

[JsonSerializable(typeof(AndroidSttConfiguration))]
internal sealed partial class AndroidSttJsonContext : JsonSerializerContext;

public sealed partial class AndroidRadioHost
{
    private const string SttCredentialSlot = "android_stt_configuration";
    private readonly HttpClient _sttHttpClient = CloudSttService.CreateHttpClient();
    private AndroidSttConfiguration? _sttConfiguration;

    public (string Endpoint, string Model)? VoiceTranscriptionSettings
        => Volatile.Read(ref _sttConfiguration) is { } config ? (config.Endpoint, config.Model) : null;

    public async Task<(bool Success, string Message)> SaveVoiceTranscriptionAsync(
        string address, string model, string apiKey)
    {
        address = address.Trim();
        model = model.Trim();
        apiKey = apiKey.Trim();
        if (!CloudSttService.TryGetEndpoint(address, out var endpoint) || string.IsNullOrEmpty(model))
            return (false, AppLanguage.T("请填写 HTTPS 转写接口和模型名称。", "Enter an HTTPS transcription endpoint and a model name."));

        var previous = Volatile.Read(ref _sttConfiguration);
        if (apiKey.Length == 0 && previous?.Endpoint == endpoint!.AbsoluteUri)
            apiKey = previous.ApiKey;
        if (apiKey.Length == 0 || apiKey.AsSpan().ContainsAny('\r', '\n'))
            return (false, AppLanguage.T("请填写该转写接口的 API Key。", "Enter the API key for this transcription endpoint."));

        var config = new AndroidSttConfiguration(endpoint!.AbsoluteUri, model, apiKey);
        try
        {
            await SecureStorage.SaveApiKeyAsync(
                SttCredentialSlot, JsonSerializer.Serialize(config, AndroidSttJsonContext.Default.AndroidSttConfiguration));
            Volatile.Write(ref _sttConfiguration, config);
            SettingsUpdated?.Invoke();
            return (true, AppLanguage.T(
                "语音转写已启用。按住说话后可在输入框检查识别结果。",
                "Voice transcription is enabled. After hold-to-talk, check the recognized text in the input box."));
        }
        catch (Exception)
        {
            return (false, AppLanguage.T("无法保存语音转写配置，请重试。", "Couldn't save the transcription settings. Try again."));
        }
    }

    public async Task<(bool Success, string Message)> EnableZhipuVoiceTranscriptionAsync()
    {
        var current = SettingsStore.Current;
        if (current.LlmPresetId != LlmProviderCatalog.FreeCloudPresetId ||
            current.LlmEndpointId != LlmProviderCatalog.FreeCloudEndpointId ||
            !string.Equals(current.LlmBaseUrl.TrimEnd('/'), CloudSttService.ZhipuBaseUrl, StringComparison.OrdinalIgnoreCase))
            return (false, AppLanguage.T("请先配置智谱标准 API，或填写独立的转写接口。",
                "Set up the Zhipu standard API first, or enter a separate transcription endpoint."));

        var preset = LlmProviderCatalog.FindPreset(current.LlmPresetId)!;
        var endpoint = LlmProviderCatalog.FindEndpoint(preset, current.LlmEndpointId)!;
        var key = await LoadSavedLlmApiKeyAsync(preset.Id, endpoint.CredentialDomain);
        if (string.IsNullOrWhiteSpace(key))
            return (false, AppLanguage.T("请先完成智谱免费开启向导，或填写独立的转写 API Key。",
                "Finish the free Zhipu setup wizard first, or enter a separate transcription API key."));
        return await SaveVoiceTranscriptionAsync(CloudSttService.ZhipuBaseUrl, CloudSttService.ZhipuModel, key);
    }

    public void DisableVoiceTranscription()
    {
        SecureStorage.DeleteApiKey(SttCredentialSlot);
        Volatile.Write(ref _sttConfiguration, null);
        SettingsUpdated?.Invoke();
    }

    public Task<string> TranscribeVoiceAsync(string path, CancellationToken cancellationToken)
    {
        var config = Volatile.Read(ref _sttConfiguration)
            ?? throw new InvalidOperationException("Voice transcription is not configured.");
        return new CloudSttService(_sttHttpClient)
            .TranscribeAsync(new Uri(config.Endpoint), config.Model, config.ApiKey, path, cancellationToken);
    }

    private async Task LoadVoiceTranscriptionAsync()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(Paths.CacheDirectory, "voice-*.wav"))
                DeleteVoiceRecording(path);
            DeleteVoiceRecording(Paths.GetCachePath("voice_capture.wav"));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var json = await SecureStorage.GetApiKeyAsync(SttCredentialSlot).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
            return;
        try
        {
            var config = JsonSerializer.Deserialize(json, AndroidSttJsonContext.Default.AndroidSttConfiguration);
            if (config is not null && !string.IsNullOrWhiteSpace(config.Endpoint) &&
                !string.IsNullOrWhiteSpace(config.Model) && !string.IsNullOrWhiteSpace(config.ApiKey) &&
                CloudSttService.TryGetEndpoint(config.Endpoint, out var endpoint))
                Volatile.Write(ref _sttConfiguration, config with { Endpoint = endpoint!.AbsoluteUri });
        }
        catch (JsonException)
        {
            AppendLog("Voice transcription configuration could not be loaded");
        }
    }

    private async Task CompleteVoiceRecordingAsync(VoiceCaptureResult result, Func<VoiceCaptureResult, Task> onCaptured)
    {
        var recorder = _activeRecorder;
        _activeRecorder = null;
        recorder?.Dispose();
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                Audio.SetVoiceCaptureActive(false);
                NotifyUpdated();
                await onCaptured(result);
            }
        }
        finally
        {
            DeleteVoiceRecording(result.WavFilePath);
        }
    }

    private static void DeleteVoiceRecording(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
