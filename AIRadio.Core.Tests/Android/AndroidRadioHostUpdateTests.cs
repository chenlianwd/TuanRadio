using System.Net;
using System.Text.Json;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests.Android;

// 应用内检查更新：自动检查的开关、六小时间隔、手动检查不看开关、没查成不占间隔、关掉横幅、更新内容摘要随界面语言
public sealed class AndroidRadioHostUpdateTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-Update-");
    private readonly ScriptedHandler _handler = new();
    private readonly HttpClient _client;

    public AndroidRadioHostUpdateTests() => _client = new HttpClient(_handler);

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private AndroidRadioHost Create() => new(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);

    private string SettingsFile => Path.Combine(_dir.FullName, "android-settings.json");

    private void ServeReleases(params (string Tag, string? Body)[] releases)
        => _handler.On(AndroidUpdateCheck.ReleasesApiUrl, _ => ScriptedHandler.Json(ReleasesJson(releases)));

    // 等后台那一次检查把结果落到宿主上（打开开关时它不返回任务）
    private static async Task<AndroidUpdateInfo?> WaitForUpdateAsync(AndroidRadioHost host)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (host.PendingUpdate is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        return host.PendingUpdate;
    }

    [Fact]
    public async Task BackgroundCheck_IsSkippedWhenTheSwitchIsOff_ManualCheckStillWorks()
    {
        await File.WriteAllTextAsync(SettingsFile, """{"autoCheckUpdates":false}""");
        ServeReleases(("android-v1.0.0", null));
        using var host = Create();
        await host.Ready;
        Assert.False(host.AutoCheckUpdates);

        // 启动与回到前台走的是这一条：开关关着就不联网
        await host.CheckForUpdateAsync();
        Assert.Empty(_handler.Requests);
        Assert.Null(host.PendingUpdate);
        // 没查过就是没查过：状态行不能一直说「正在检查更新…」
        Assert.Equal(AppLanguage.T("还没检查过，点「检查更新」查看。", "Not checked yet. Tap Check for updates."), host.UpdateStatusText);

        // 设置页的「检查更新」不受开关影响，查到的新版照常亮横幅
        await host.CheckForUpdateAsync(force: true);
        Assert.Single(_handler.Requests);
        Assert.Equal("1.0.0", host.PendingUpdate?.LatestVersion);
        Assert.True(host.ShowUpdateBanner);
        // 发布里的附件没登记下载地址：应用内下不了，按钮退回到「去下载」（带去发布页）
        Assert.Null(host.PendingUpdate?.ApkUrl);
        Assert.Equal(AppLanguage.T("发现新版本 1.0.0，可前往发布页安装。", "Version 1.0.0 is available. Install it from the release page."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("去下载", "Get it"), host.UpdateActionLabel);
    }

    [Fact]
    public async Task WhenTheReleaseCarriesADownloadAddress_TheButtonOffersToUpdateInPlace()
    {
        _handler.On(AndroidUpdateCheck.ReleasesApiUrl,
            _ => ScriptedHandler.Json(ReleasesJson(withApkUrl: true, ("android-v1.0.0", null))));
        using var host = Create();
        await host.Ready;

        await host.CheckForUpdateAsync(force: true);

        Assert.Equal("https://github.com/o/r/releases/download/android-v1.0.0/TuanRadio-Android-v1.0.0-arm64.apk", host.PendingUpdate?.ApkUrl);
        Assert.Equal(1234, host.PendingUpdate?.ApkSize);
        Assert.Equal(AppLanguage.T("发现新版本 1.0.0，点「更新」即可安装。", "Version 1.0.0 is available. Tap Update to install."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("更新", "Update"), host.UpdateActionLabel);
    }

    [Fact]
    public async Task WhileACheckIsRunning_TheStatusSaysChecking()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.On(AndroidUpdateCheck.ReleasesApiUrl, async (_, _) =>
        {
            started.TrySetResult();
            await respond.Task;
            return ScriptedHandler.Json(ReleasesJson(("android-v1.0.0", null)));
        });
        using var host = Create();
        await host.Ready;

        var check = host.CheckForUpdateAsync(force: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AppLanguage.T("正在检查更新…", "Checking for updates…"), host.UpdateStatusText);

        respond.TrySetResult();
        await check;
        Assert.Equal("1.0.0", host.PendingUpdate?.LatestVersion);
    }

    [Fact]
    public async Task BackgroundCheck_RunsWhenTheSwitchIsOn_AndWaitsSixHoursBeforeTheNext()
    {
        ServeReleases(("android-v1.0.0", null));
        using var host = Create();
        await host.Ready;
        Assert.True(host.AutoCheckUpdates);

        await host.CheckForUpdateAsync();
        Assert.Single(_handler.Requests);
        Assert.True(host.ShowUpdateBanner);

        // 间隔没到：回到前台不再查
        await host.CheckForUpdateAsync();
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task SwitchingOff_PersistsAcrossRestarts_SwitchingBackOn_ChecksWhenDue()
    {
        ServeReleases(("android-v1.0.0", null));
        using (var host = Create())
        {
            await host.Ready;
            await host.SetAutoCheckUpdatesAsync(false);
            Assert.False(host.AutoCheckUpdates);
            Assert.Contains("\"autoCheckUpdates\": false", await File.ReadAllTextAsync(SettingsFile));
            await host.CheckForUpdateAsync();
            Assert.Empty(_handler.Requests);
        }

        using var again = Create();
        await again.Ready;
        Assert.False(again.AutoCheckUpdates);

        // 打开时该查了（从没查过）：顺手查一次，横幅亮起来
        await again.SetAutoCheckUpdatesAsync(true);
        Assert.True(again.AutoCheckUpdates);
        Assert.Equal("1.0.0", (await WaitForUpdateAsync(again))?.LatestVersion);
    }

    [Fact]
    public async Task SwitchingOff_DoesNotDropAnUpdateFoundEarlier()
    {
        ServeReleases(("android-v1.0.0", null));
        using var host = Create();
        await host.Ready;
        await host.CheckForUpdateAsync(force: true);
        Assert.True(host.ShowUpdateBanner);

        await host.SetAutoCheckUpdatesAsync(false);
        await host.CheckForUpdateAsync();
        Assert.Single(_handler.Requests);
        Assert.True(host.ShowUpdateBanner);
    }

    [Fact]
    public async Task UpdateNotes_FollowTheInterfaceLanguage()
    {
        ServeReleases(("android-v1.0.0", "## 本版更新\n- 新增标题栏更新提醒\n- 修复睡眠定时"));
        using var host = Create();
        await host.Ready;
        await host.CheckForUpdateAsync(force: true);
        Assert.Equal(new[] { "新增标题栏更新提醒", "修复睡眠定时" }, host.PendingUpdate?.ReleaseNotes);

        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            Assert.Equal("· 新增标题栏更新提醒\n· 修复睡眠定时", host.UpdateNotesText);

            // 中文正文配英文界面：对不上，只给版本与发布页
            AppLanguage.Apply("en");
            Assert.Equal(string.Empty, host.UpdateNotesText);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public async Task FailedCheck_DoesNotCountAgainstTheInterval_TheNextBackgroundCheckRetries()
    {
        // 第一次被限流，之后正常
        var served = new List<HttpStatusCode>();
        _handler.On(AndroidUpdateCheck.ReleasesApiUrl, _ =>
        {
            var status = served.Count == 0 ? HttpStatusCode.Forbidden : HttpStatusCode.OK;
            served.Add(status);
            return status == HttpStatusCode.Forbidden
                ? ScriptedHandler.Status(status)
                : ScriptedHandler.Json(ReleasesJson(("android-v1.0.0", null)));
        });
        using var host = Create();
        await host.Ready;

        var status1 = await host.CheckForUpdateAsync();
        Assert.Null(host.PendingUpdate);
        Assert.Equal(AppLanguage.T("暂时查不到新版本，请检查网络后重试。", "Couldn't check for updates. Check the network and try again."), status1);

        // 没查成不算查过：回到前台会再试，不用等六小时
        await host.CheckForUpdateAsync();
        Assert.Equal(new[] { HttpStatusCode.Forbidden, HttpStatusCode.OK }, served);
        Assert.Equal("1.0.0", host.PendingUpdate?.LatestVersion);
    }

    [Fact]
    public async Task DismissingTheBanner_HidesItForThatVersion_ANewerVersionBringsItBack()
    {
        ServeReleases(("android-v1.0.0", null));
        using var host = Create();
        await host.Ready;
        await host.CheckForUpdateAsync(force: true);
        Assert.True(host.ShowUpdateBanner);

        // 电台页靠状态刷新把横幅收起来：关掉以后要通知界面
        var updates = 0;
        host.StateUpdated += () => updates++;

        await host.DismissUpdateNoticeAsync();
        Assert.False(host.ShowUpdateBanner);
        Assert.Equal("1.0.0", host.PendingUpdate?.LatestVersion);
        Assert.True(updates > 0);

        // 关掉过提示的版本记在设置里：重启后这个版本仍不亮，设置页照常显示有新版本
        using (var same = Create())
        {
            await same.Ready;
            await same.CheckForUpdateAsync(force: true);
            Assert.Equal("1.0.0", same.PendingUpdate?.LatestVersion);
            Assert.False(same.ShowUpdateBanner);
        }

        // 出了更新的版本，横幅会再亮
        ServeReleases(("android-v1.0.0", null), ("android-v1.1.0", null));
        using var newer = Create();
        await newer.Ready;
        await newer.CheckForUpdateAsync(force: true);
        Assert.True(newer.ShowUpdateBanner);
    }

    // 发布列表接口给的附件：withApkUrl 为 true 时带下载地址与大小（应用内才能下载安装）
    private static string ReleasesJson(params (string Tag, string? Body)[] releases)
        => ReleasesJson(withApkUrl: false, releases);

    private static string ReleasesJson(bool withApkUrl, params (string Tag, string? Body)[] releases)
        => JsonSerializer.Serialize(releases.Select(release => new
        {
            tag_name = release.Tag,
            draft = false,
            prerelease = false,
            html_url = $"https://github.com/o/r/releases/tag/{release.Tag}",
            body = release.Body,
            assets = new[]
            {
                new
                {
                    name = $"TuanRadio-Android-{release.Tag["android-".Length..]}-arm64.apk",
                    size = 1234,
                    digest = "sha256:" + new string('a', 64),
                    browser_download_url = withApkUrl
                        ? $"https://github.com/o/r/releases/download/{release.Tag}/TuanRadio-Android-{release.Tag["android-".Length..]}-arm64.apk"
                        : null
                }
            }
        }));

    [Fact]
    public async Task ReleaseWithoutABody_LeavesTheSummaryEmpty()
    {
        ServeReleases(("android-v1.0.0", null));
        using var host = Create();
        await host.Ready;
        await host.CheckForUpdateAsync(force: true);

        Assert.Equal("1.0.0", host.PendingUpdate?.LatestVersion);
        Assert.Empty(host.PendingUpdate!.ReleaseNotes);
        Assert.Equal(string.Empty, host.UpdateNotesText);
    }

    private sealed class MemoryStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _data = [];
        public Task<string?> GetApiKeyAsync(string service) => Task.FromResult(_data.GetValueOrDefault(service));
        public Task SaveApiKeyAsync(string service, string value)
        {
            _data[service] = value;
            return Task.CompletedTask;
        }
        public void DeleteApiKey(string service) => _data.Remove(service);
    }
}
