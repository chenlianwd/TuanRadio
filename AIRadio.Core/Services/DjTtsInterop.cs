using System;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 跨端共用的 DJ/TTS 互操作（安全无阻塞停止 TTS、带取消令牌的单曲推荐与语音合成）。
/// </summary>
public static class DjTtsInterop
{
    public static async Task StopTtsWithoutBlockingUiAsync(
        IAudioService audioService,
        CancellationToken cancellationToken)
    {
        var stopTask = Task.Factory.StartNew(
            audioService.StopTts,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        try
        {
            await stopTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
        catch (TimeoutException)
        {
            Serilog.Log.Warning("TTS stop did not complete within 2 seconds; continuing without blocking UI");
        }
    }

    public static Task<Track?> RequestDjRecommendationAsync(
        IDJService djService,
        Track? current,
        CancellationToken cancellationToken)
        => djService is DJService dj
            ? dj.RecommendNextTrackAsync(current, cancellationToken)
            : djService.RecommendNextTrackAsync(current).WaitAsync(cancellationToken);

    public static Task<byte[]?> GenerateSpeechAsync(
        IDJService djService,
        string text,
        CancellationToken cancellationToken)
        => djService is DJService dj
            ? dj.GenerateSpeechAsync(text, cancellationToken)
            : djService.GenerateSpeechAsync(text).WaitAsync(cancellationToken);
}
