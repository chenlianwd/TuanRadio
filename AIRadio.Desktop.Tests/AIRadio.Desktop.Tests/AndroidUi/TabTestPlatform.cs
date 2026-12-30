using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.Views;
using Moq;

// 仅用于无头测试。共用核心库测试宿主，下面补齐依赖 Android 设备的入口。
namespace AIRadio.Android.Platform
{
    internal static class AndroidHaptics
    {
        internal static void Tap() { }
        internal static void Tick() { }
    }
}

namespace Java.Lang
{
    internal sealed class SecurityException : Exception;
}

namespace AIRadio.Android.Services
{
    internal sealed record FreeCloudVerifyResult(bool Success, string Message, bool UsedFallbackModel = false);

    public sealed partial class AndroidRadioHost
    {
        internal string CurrentDisplayQuality => "";
        internal string LastLiveMetadata => "";
        internal LyricResult? CurrentLyrics { get; set; }
        internal RadioState CurrentRadioState => default;
        internal bool IsProcessing { get; set; }
        internal bool IsTtsSpeaking { get; set; }
        internal ISceneModeService SceneMode { get; } = Mock.Of<ISceneModeService>();
        internal ILLMService Llm { get; } = Mock.Of<ILLMService>();
        internal IExternalLauncher ExternalLauncher { get; } = Mock.Of<IExternalLauncher>();
        internal AndroidRadioHost PlatformBridge => this;
        internal AndroidRadioHost PlaybackEngine => this;
        internal bool IsBuffering => IsPlaybackBusy;
        internal bool TryShareText(string title, string text) => false;
        internal bool TryOpenPluginAppInfo(string packageName) => false;
        internal PluginManagementPanel.ICompanionLaunch? PrepareCompanion(VerifiedPlugin plugin) => null;
        internal event Action? WindowResumed;
        internal int ResumeListeners => WindowResumed?.GetInvocationList().Length ?? 0;
        internal void OpenUpdatePage() => throw new NotSupportedException();
        internal bool ShareDiagnosticsLog() => false;
        internal bool ShareCharacterCard(string id) => false;
        internal string? TryReadClipboard() => null;
        internal Task<string?> PickTextFileAsync(params string[] types) => Task.FromResult<string?>(null);
        internal Task<byte[]?> PickFileBytesAsync(int limit, params string[] types) => Task.FromResult<byte[]?>(null);
        internal Task<string?> LoadSavedLlmApiKeyAsync(string presetId, string endpoint) => Task.FromResult<string?>(null);
        internal Task<FreeCloudVerifyResult> VerifyAndSaveFreeCloudKeyAsync(string key) => throw new NotSupportedException();
        internal Task<(bool, string)> ConfigureAndSaveLlmAsync(string presetId, string endpointId, string protocol,
            string url, string model, string? key, bool test) => throw new NotSupportedException();

        internal string? LocalFolderRecoveryError => null;
        internal Task<bool> PickLocalMusicFolderAsync() => Task.FromResult(false);
        internal Task RemoveLocalMusicFolderAsync() => throw new NotSupportedException();
        internal Task RescanLocalMusicFolderAsync() => throw new NotSupportedException();
        internal IReadOnlyList<OnlineTrack> GetLocalFavorites() => [];
        internal bool IsLocalFavorite(string id) => false;
        internal void ToggleLocalFavorite(string id) => throw new NotSupportedException();
        internal bool SaveMatchedLocalFavorites(IReadOnlyList<string> ids) => false;
        internal LibraryWorkspace CreateWorkspace() => new(Paths, Audio, Recommendation,
            () => Task.FromResult(new LibraryBundle(1, [], [], [], new(false, false))),
            (_, _) => throw new NotSupportedException(), _ => throw new NotSupportedException());

        internal bool IsTrackFavorite(Track? track) => false;
        internal Task<bool> ToggleTrackFavoriteAsync(Track track) => throw new NotSupportedException();
        internal Task<TrackSelectionResult> StartAiRadioStationAsync() => throw new NotSupportedException();
        internal Task<TrackSelectionResult> PlayOnlineTrackAsync(OnlineTrack track) => throw new NotSupportedException();
        internal Task<TrackSelectionResult> PlayOnlineTrackListAsync(IReadOnlyList<OnlineTrack> tracks,
            int index, string? contextName) => throw new NotSupportedException();
        internal Task<bool> EnqueueOnlineTrackAsync(OnlineTrack track) => throw new NotSupportedException();
        internal Task<bool> PlayOnlineTrackNextAsync(OnlineTrack track) => throw new NotSupportedException();
        internal bool PlayPodcastEpisode(PodcastEpisode episode) => false;
        internal bool PlayRadioStation(RadioStation station, bool userConfigured = false) => false;
    }
}
