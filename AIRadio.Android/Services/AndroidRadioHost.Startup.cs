using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private readonly Task _profileReady;

    private async Task LoadSettingsAndProfileAsync(bool settingsLoaded)
    {
        if (!settingsLoaded)
            await SettingsStore.LoadAsync().ConfigureAwait(false);
        ApplySystemDarkMode();
        ApplyMusicSources();
        ApplySpeechPreferences();
        Spectrum.Enabled = SettingsStore.Current.RealSpectrumEnabled;
        RefreshBackgroundPlaybackState();
        ListeningProfile.ChatLearningEnabled = SettingsStore.Current.ChatLearningEnabled;
        ListeningProfile.Enabled = SettingsStore.Current.ListeningProfileEnabled;
        await ListeningProfile.LoadAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // 「真实频谱」开关：关掉后播放线程不再为频谱做计算，舞台回到模拟波形
    public async Task SetRealSpectrumEnabledAsync(bool enabled)
    {
        Spectrum.Enabled = enabled;
        SettingsStore.Current.RealSpectrumEnabled = enabled;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    // 「学习我的口味」开关：关闭后停止记录收听习惯，DJ 与推荐暂不参考；已有的记录保留，重开即恢复
    public async Task SetListeningProfileEnabledAsync(bool enabled)
    {
        ListeningProfile.Enabled = enabled;
        SettingsStore.Current.ListeningProfileEnabled = enabled;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    public async Task SetChatLearningAsync(bool enabled)
    {
        await _profileReady.ConfigureAwait(false);
        ListeningProfile.ChatLearningEnabled = enabled;
        SettingsStore.Current.ChatLearningEnabled = enabled;
        NotifyUpdated();
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        if (!enabled)
            await ListeningProfile.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RefreshChatImpressionAsync()
    {
        await ListeningProfile.RefreshImpressionAsync(CancellationToken.None).ConfigureAwait(false);
        NotifyUpdated();
    }

    public async Task<(bool Started, string Message)> StartVoiceRecordingAsync(
        Func<VoiceCaptureResult, Task> onCaptured, CancellationToken cancellationToken)
    {
        if (VoiceTranscriptionSettings is null)
            return (false, AppLanguage.T("请先在设置中启用语音转写，也可以继续使用文字输入。",
                "Enable voice transcription in Settings first, or keep typing."));
        var granted = await RequestMicrophoneAsync()
            .WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!granted)
            return (false, AppLanguage.T("未获得麦克风权限，无法按住说话。", "Microphone permission was denied, so hold-to-talk is unavailable."));
        if (_activeRecorder != null)
            return (false, AppLanguage.T("上一段录音正在结束，请重新按住说话。", "The previous recording is still finishing. Press and hold again."));

        try
        {
            var wavPath = Paths.GetCachePath($"voice-{Guid.NewGuid():N}.wav");
            Audio.SetVoiceCaptureActive(true);
            _activeRecorder = VoiceRecorder.StartRecording(wavPath, result => Dispatcher.Post(
                () => _ = CompleteVoiceRecordingAsync(result, onCaptured)));
            NotifyUpdated();
            return (true, AppLanguage.T("正在聆听，松手后转写…", "Listening… release to transcribe…"));
        }
        catch (Exception ex)
        {
            _activeRecorder = null;
            Audio.SetVoiceCaptureActive(false);
            return (false, AppLanguage.T($"录音启动失败：{ex.Message}", $"Couldn't start recording: {ex.Message}"));
        }
    }
}
