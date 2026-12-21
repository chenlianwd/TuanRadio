using System;
using System.Collections.Generic;
using System.IO;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Moq;

namespace AIRadio.Desktop.Tests;

/// <summary>更新的测试替身与工厂：不联网、不下载、不重启，行为全由用例编排。</summary>
internal static class UpdateTestHost
{
    private static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "update-ui");

    public static string NewTempDir()
    {
        var dir = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static SettingsViewModel CreateSettingsViewModel(
        IAppUpdateService service,
        string settingsPath,
        IReleaseNotesProvider? notes = null,
        Action<string>? openUrl = null)
        => new(
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            settingsPath,
            appUpdateService: service,
            openExternalUrl: openUrl ?? (_ => { }))
        {
            ReleaseNotesProvider = notes ?? new ScriptedNotes(),
        };

    /// <summary>与聊天区用例同一套假设备，只是多注入一个更新服务。</summary>
    public static MainWindowViewModel CreateMainViewModel(
        IAppUpdateService service,
        string dir,
        out UpdateVirtualTime time,
        IReleaseNotesProvider? notes = null,
        Action<string>? openUrl = null)
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
        audio.Setup(x => x.SpectrumData).Returns(new Subject<float[]>());
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.Playlist).Returns(() => new List<Track>().AsReadOnly());
        var main = new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            Path.Combine(dir, "playlist.json"),
            settingsFile: Path.Combine(dir, "settings.json"),
            appUpdateService: service);
        // 没显式启动之前调度不会跑；万一跑了也用虚拟时间，绝不真的计时后联网
        time = new UpdateVirtualTime();
        main.SettingsVM.UpdateUtcNow = time.UtcNow;
        main.SettingsVM.UpdateDelay = time.Delay;
        main.SettingsVM.ReleaseNotesProvider = notes ?? new ScriptedNotes();
        if (openUrl != null)
            main.SettingsVM.OpenExternalUrl = openUrl;
        return main;
    }

    public static AppUpdateCheckResult Installed(string version)
        => new(true, version, $"https://github.com/chenlianwd/TuanRadio/releases/tag/v{version}", true, new object());

    public static AppUpdateCheckResult Portable(string version)
        => new(true, version, $"https://github.com/chenlianwd/TuanRadio/releases/tag/v{version}", false);

    public static AppUpdateCheckResult UpToDate(bool installed = true)
        => new(false, "1.6.0", "https://github.com/chenlianwd/TuanRadio/releases", installed);
}

internal sealed class FakeUpdateService : IAppUpdateService
{
    private readonly Queue<Func<CancellationToken, Task<AppUpdateCheckResult>>> _checks = new();

    public bool IsInstalled { get; set; } = true;
    public string CurrentVersion { get; set; } = "1.6.0";
    public bool ThrowOnApply { get; set; }
    // 每次发起检查时通知：测试靠它知道后台的自动检查已经开始
    public Action? OnCheck { get; set; }
    public int CheckCalls { get; private set; }
    public int DownloadCalls { get; private set; }
    public int ApplyCalls { get; private set; }
    public AppUpdateCheckResult? LastApplied { get; private set; }
    public Func<AppUpdateCheckResult, Action<int>?, Task>? OnDownload { get; set; }

    public void EnqueueCheck(Func<CancellationToken, Task<AppUpdateCheckResult>> script) => _checks.Enqueue(script);

    public void EnqueueInstalledUpdate(string version) => EnqueueCheck(_ => Task.FromResult(UpdateTestHost.Installed(version)));

    public Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        CheckCalls++;
        OnCheck?.Invoke();
        return _checks.Dequeue()(cancellationToken);
    }

    public Task DownloadUpdatesAsync(
        AppUpdateCheckResult update,
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        DownloadCalls++;
        return OnDownload?.Invoke(update, progress) ?? Task.CompletedTask;
    }

    public void ApplyUpdatesAndRestart(AppUpdateCheckResult update)
    {
        ApplyCalls++;
        LastApplied = update;
        if (ThrowOnApply)
            throw new InvalidOperationException("update.exe refused to start");
    }
}

internal sealed class ScriptedNotes : IReleaseNotesProvider
{
    public Dictionary<string, Func<Task<ReleaseNotes?>>> Scripts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Requested { get; } = new();

    public Task<ReleaseNotes?> GetAsync(string version, CancellationToken cancellationToken = default)
    {
        Requested.Add(version);
        return Scripts.TryGetValue(version, out var script) ? script() : Task.FromResult<ReleaseNotes?>(null);
    }
}
