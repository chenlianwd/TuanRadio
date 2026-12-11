using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services;

public partial class EdgeTtsService : ITtsService
{
    private const string VoiceListUrl = $"https://speech.platform.bing.com/consumer/speech/synthesize/readaloud/voices/list?trustedclienttoken={TrustedClientToken}";
    private readonly HttpClient _httpClient;
    private IReadOnlyList<VoiceOption>? _voiceCache;
    private readonly SemaphoreSlim _voiceCacheLock = new(1, 1);

    public EdgeTtsService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public Task<byte[]> SynthesizeAsync(TtsSynthesisRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null)
            return Task.FromResult(Array.Empty<byte>());

        return SynthesizeCoreAsync(
            request.Text,
            request.VoiceId,
            request.Emotion,
            CharacterTtsConfig.ClampEdgePitch(request.EdgePitchHz),
            CharacterTtsConfig.ClampEdgeRate(request.EdgeRatePct),
            request.IsSleepMode,
            cancellationToken);
    }

    public async Task<IReadOnlyList<VoiceOption>> GetVoicesAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Array.Empty<VoiceOption>();

        if (_voiceCache != null)
            return _voiceCache;

        var lockHeld = false;
        try
        {
            await _voiceCacheLock.WaitAsync(_lifetimeCts.Token);
            lockHeld = true;
            if (_voiceCache != null)
                return _voiceCache;

            var response = await _httpClient.GetStringAsync(VoiceListUrl, _lifetimeCts.Token);
            var voices = JsonSerializer.Deserialize(response, CoreCompactJsonContext.Default.ListEdgeVoice) ?? new();

            _voiceCache = voices
                .Where(v => v.Locale?.StartsWith("zh-") == true ||
                            v.Locale == "en-US" || v.Locale == "en-GB")
                .Select(v => new VoiceOption
                {
                    Id = v.ShortName ?? "",
                    DisplayName = v.FriendlyName ?? v.ShortName ?? ""
                })
                .OrderBy(v => v.DisplayName)
                .ToList();

            return _voiceCache;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            return Array.Empty<VoiceOption>();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to fetch Edge TTS voice list");
            return new List<VoiceOption>
            {
                new() { Id = "zh-CN-XiaoxiaoNeural", DisplayName = AppLanguage.T("晓晓（女声）", "Xiaoxiao (female)") },
                new() { Id = "zh-CN-YunxiNeural", DisplayName = AppLanguage.T("云希（男声）", "Yunxi (male)") },
                new() { Id = "zh-CN-YunjianNeural", DisplayName = AppLanguage.T("云健（男声）", "Yunjian (male)") }
            };
        }
        finally
        {
            if (lockHeld)
                _voiceCacheLock.Release();
        }
    }

    internal sealed class EdgeVoice
    {
        public string? ShortName { get; set; }
        public string? FriendlyName { get; set; }
        public string? Locale { get; set; }
    }
}
