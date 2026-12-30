using System.Net;
using System.Text.Json;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests.Android;

// 应用内下载并安装更新：下载进度、交给系统安装器、系统没放行「安装未知应用」时停在半路并带去设置、
// 断点续传、连接停摆不干等、下好的包重启后复用、应用在后台时不抢着弹安装器
public sealed class AndroidRadioHostInstallTests : IDisposable
{
    private const int TotalBytes = 5 * 100_000;
    private const string ApkUrl =
        "https://github.com/o/r/releases/download/android-v1.0.0/TuanRadio-Android-v1.0.0-arm64.apk";

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-Install-");
    private readonly ScriptedHandler _handler = new();
    private readonly HttpClient _client;

    public AndroidRadioHostInstallTests() => _client = new HttpClient(_handler);

    public void Dispose()
    {
        AndroidRadioHost.UpdateDownloadStall = TimeSpan.FromSeconds(60);
        _client.Dispose();
        _dir.Delete(true);
    }

    private string PackagePath => Path.Combine(_dir.FullName, "cache", "updates", "TuanRadio-Android-1.0.0.apk");
    private string PackagesDir => Path.GetDirectoryName(PackagePath)!;

    // 发布里的安装包：带下载地址与大小（withApkUrl 为 false 时附件只有名字，应用内下不了）
    private static readonly string Digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        Enumerable.Repeat((byte)0xAB, TotalBytes).ToArray())).ToLowerInvariant();

    private void ServeRelease(string version = "1.0.0", bool withApkUrl = true)
        => _handler.On(AndroidUpdateCheck.ReleasesApiUrl, _ => ScriptedHandler.Json(JsonSerializer.Serialize(new[]
        {
            new
            {
                tag_name = $"android-v{version}",
                draft = false,
                prerelease = false,
                html_url = $"https://github.com/o/r/releases/tag/android-v{version}",
                body = (string?)null,
                assets = new[]
                {
                    new
                    {
                        name = $"TuanRadio-Android-v{version}-arm64.apk",
                        size = TotalBytes,
                        digest = "sha256:" + Digest,
                        browser_download_url = withApkUrl
                            ? $"https://github.com/o/r/releases/download/android-v{version}/TuanRadio-Android-v{version}-arm64.apk"
                            : null
                    }
                }
            }
        })));

    // 每个请求给一份新的正文：同一份 HttpContent 读过一次就不能再读
    private void ServePackage(Func<HttpContent> createContent)
        => _handler.On(ApkUrl, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = createContent() });

    private async Task<AndroidRadioHost> ReadyHostAsync(IAndroidUpdateInstaller installer)
    {
        var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);
        host.SetUpdateInstaller(installer);
        await host.Ready;
        await host.CheckForUpdateAsync(force: true);
        Assert.Equal("1.0.0", host.PendingUpdate?.LatestVersion);
        return host;
    }

    private int DownloadRequests()
        => _handler.Requests.Count(request => request.RequestUri?.AbsoluteUri == ApkUrl);

    // 等下载把半截文件写出来
    private async Task WaitForPartialFileAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Directory.GetFiles(PackagesDir, "*.partial").Length == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.NotEmpty(Directory.GetFiles(PackagesDir, "*.partial"));
    }

    [Fact]
    public async Task ADownloadThatFinishesAfterANewerVersionWasFound_IsDiscarded_AndTheNewVersionStartsFromScratch()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(5, 100_000) { ChunkDelayMs = 80 });
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        var download = host.InstallUpdateAsync();
        await WaitForPartialFileAsync();

        // 下载途中又出了更新的版本：检查先一步回来了
        ServeRelease(version: "1.1.0");
        await host.CheckForUpdateAsync(force: true);
        Assert.Equal("1.1.0", host.PendingUpdate?.LatestVersion);
        // 旧的那一份还在下：进展不提前回到起点（界面上下载中按钮是藏起的），这时点了也不另起一次下载
        Assert.Equal(AndroidUpdateInstallState.Downloading, host.UpdateInstallState);
        Assert.Equal(string.Empty, host.UpdateActionLabel);
        await host.RunUpdateActionAsync();
        Assert.Equal(AndroidUpdateInstallState.Downloading, host.UpdateInstallState);
        await download;

        // 下完的那一份作废：不留文件、不冒充新版本已下好，这一刻按钮才回到「更新」
        Assert.Equal("1.1.0", host.PendingUpdate?.LatestVersion);
        Assert.Equal(AndroidUpdateInstallState.None, host.UpdateInstallState);
        Assert.Equal(AppLanguage.T("更新", "Update"), host.UpdateActionLabel);
        Assert.Empty(Directory.GetFiles(PackagesDir));

        // 点「更新」下的是新版本
        const string newerApkUrl = "https://github.com/o/r/releases/download/android-v1.1.0/TuanRadio-Android-v1.1.0-arm64.apk";
        _handler.On(newerApkUrl, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ChunkedContent(1, TotalBytes) });
        await host.RunUpdateActionAsync();
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Equal(new[] { Path.Combine(PackagesDir, "TuanRadio-Android-1.1.0.apk") }, installer.Launched);
    }

    [Fact]
    public async Task Install_DownloadsThePackage_ReportsProgress_AndHandsItToTheInstaller()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(5, 100_000));
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        Assert.Equal(AppLanguage.T("发现新版本 1.0.0，点「更新」即可安装。", "Version 1.0.0 is available. Tap Update to install."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("更新", "Update"), host.UpdateActionLabel);

        // 下载期间界面每次被通知时记下进度
        var seen = new List<int>();
        host.StateUpdated += () => seen.Add(
            host.UpdateInstallState == AndroidUpdateInstallState.Downloading ? host.UpdateDownloadPercent : -1);

        await host.InstallUpdateAsync();

        var request = _handler.Requests.Single(sent => sent.RequestUri?.AbsoluteUri == ApkUrl);
        Assert.Contains("TuanRadio-Android", request.Headers.UserAgent.ToString());
        Assert.Equal(TotalBytes, new FileInfo(PackagePath).Length);
        Assert.Empty(Directory.GetFiles(PackagesDir, "*.partial"));
        Assert.Equal(new[] { PackagePath }, installer.Launched);
        // 进度一格一格走过：下到一半时界面被通知过，最后走到 100
        Assert.Contains(seen, percent => percent > 0 && percent < 100);
        Assert.Contains(100, seen);
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Equal(AppLanguage.T("更新已下载，点「安装」继续。", "The update is downloaded. Tap Install to continue."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("安装", "Install"), host.UpdateActionLabel);
    }

    [Fact]
    public async Task Install_WithoutTheInstallPermission_StopsThere_AndContinuesOnceAllowed()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller { CanInstall = false };
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();

        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.NeedsPermission, host.UpdateInstallState);
        Assert.Empty(installer.Launched);
        Assert.Equal(AppLanguage.T("安装更新需要先在系统设置里允许 TuanRadio 安装应用。", "To install updates, first let the system allow TuanRadio to install apps."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("去设置", "Allow"), host.UpdateActionLabel);

        // 点「去设置」：带去系统那一页
        await host.RunUpdateActionAsync();
        Assert.Equal(new[] { "install-permission" }, installer.Opened);

        // 回来了但还没放行：不弹安装器
        host.OnUpdateWindowPaused();
        host.OnUpdateWindowResumed();
        Assert.Empty(installer.Launched);

        // 放行后回到应用：接着弹安装器，包不用重下
        installer.CanInstall = true;
        host.OnUpdateWindowPaused();
        host.OnUpdateWindowResumed();
        await installer.LaunchedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { PackagePath }, installer.Launched);
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        var downloads = DownloadRequests();
        Assert.Equal(1, downloads);
    }

    [Fact]
    public async Task Install_WhileTheAppIsInBackground_LeavesTheInstallerForWhenTheUserComesBack()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        // 下载期间切到了别的应用
        host.OnUpdateWindowPaused();

        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Empty(installer.Launched);

        // 回来了：横幅上写着点「安装」，点了才弹
        host.OnUpdateWindowResumed();
        Assert.Empty(installer.Launched);
        await host.RunUpdateActionAsync();
        Assert.Equal(new[] { PackagePath }, installer.Launched);
    }

    [Fact]
    public async Task Install_WhenTheServerRefuses_ReportsIt_AndRetryStartsOver()
    {
        ServeRelease();
        var attempts = 0;
        _handler.On(ApkUrl, _ =>
        {
            attempts++;
            return attempts == 1
                ? ScriptedHandler.Status(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ChunkedContent(1, TotalBytes) };
        });
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();

        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.DownloadFailed, host.UpdateInstallState);
        Assert.False(File.Exists(PackagePath));
        Assert.Empty(installer.Launched);
        Assert.Equal(AppLanguage.T("更新包没下载成功，请检查网络与存储空间后重试。", "The update package didn't download. Check your network and storage, then retry."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("重试", "Retry"), host.UpdateActionLabel);
        // 提示还在：横幅照旧亮着
        Assert.True(host.ShowUpdateBanner);

        await host.RunUpdateActionAsync();
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Equal(new[] { PackagePath }, installer.Launched);
    }

    [Fact]
    public async Task Install_WhenTheConnectionDropsHalfway_ResumesAfterRestartAndVerifiesWholePackage()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(5, 100_000) { FailAfterChunks = 2 });
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();

        await host.InstallUpdateAsync();

        Assert.Equal(AndroidUpdateInstallState.DownloadFailed, host.UpdateInstallState);
        Assert.False(File.Exists(PackagePath));
        var length = new FileInfo(Assert.Single(Directory.GetFiles(PackagesDir, "*.partial"))).Length;
        Assert.InRange(length, 1, TotalBytes - 1);
        Assert.Empty(installer.Launched);
        Assert.Equal(1, installer.Ends);
        Assert.Equal(-1, installer.Progress.First());
        _handler.On(ApkUrl, request =>
        {
            Assert.Equal(length, request.Headers.Range?.Ranges.Single().From);
            var body = new ByteArrayContent(Enumerable.Repeat((byte)0xAB, TotalBytes - (int)length).ToArray());
            body.Headers.ContentRange = new(length, TotalBytes - 1, TotalBytes);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body };
        });
        using var restarted = await ReadyHostAsync(installer);
        restarted.OnUpdateWindowResumed();
        await restarted.InstallUpdateAsync();
        Assert.Equal(2, installer.Ends);
        Assert.Equal(100, installer.Progress.Last());
        Assert.Single(installer.Launched);
        Assert.Equal(TotalBytes, new FileInfo(PackagePath).Length);
        Assert.Empty(Directory.GetFiles(PackagesDir, "*.partial"));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(206)]
    [InlineData(416)]
    public async Task ResumeFallsBackToFullDownloadForIgnoredOrInvalidRanges(int status)
    {
        ServeRelease();
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        Directory.CreateDirectory(PackagesDir);
        File.WriteAllBytes(PackagePath + "." + Digest + ".partial", [0, 1, 2]);
        _handler.On(ApkUrl, request =>
        {
            if (request.Headers.Range == null || status == 200)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ChunkedContent(1, TotalBytes) };
            var content = new ByteArrayContent([0]);
            content.Headers.ContentRange = new(0, 0, TotalBytes);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        });
        await host.InstallUpdateAsync();
        Assert.Equal(status == 200 ? 1 : 2, DownloadRequests());
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
    }

    [Fact]
    public async Task ResumeRejectsCorruptPrefixEvenWhenTheSuffixIsValid()
    {
        ServeRelease();
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        Directory.CreateDirectory(PackagesDir);
        File.WriteAllBytes(PackagePath + "." + Digest + ".partial", [0]);
        _handler.On(ApkUrl, _ =>
        {
            var body = new ByteArrayContent(Enumerable.Repeat((byte)0xAB, TotalBytes - 1).ToArray());
            body.Headers.ContentRange = new(1, TotalBytes - 1, TotalBytes);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body };
        });
        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.IntegrityFailed, host.UpdateInstallState);
        Assert.Empty(installer.Launched);
        Assert.Empty(Directory.GetFiles(PackagesDir));
    }

    [Fact]
    public async Task Install_WhenTheConnectionEndsEarlyWithoutAnError_ReportsAFailedDownload()
    {
        AndroidRadioHost.UpdateDownloadStall = TimeSpan.FromSeconds(60);
        ServeRelease();
        // 连接干脆地断在 3 段之后：不报错，只是后面的数据没了
        ServePackage(() => new ChunkedContent(5, 100_000) { EndAfterChunks = 3 });
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();

        await host.InstallUpdateAsync();

        Assert.Equal(AndroidUpdateInstallState.DownloadFailed, host.UpdateInstallState);
        Assert.False(File.Exists(PackagePath));
        Assert.Single(Directory.GetFiles(PackagesDir, "*.partial"));
        Assert.Empty(installer.Launched);
    }

    [Fact]
    public async Task Install_WhenTheServerSendsNoLength_StillShowsProgressFromTheDeclaredSize()
    {
        ServeRelease();
        // 响应头里没有长度（一段一段给的）：进度按发布里登记的大小算
        ServePackage(() => new ChunkedContent(5, 100_000) { WithoutLength = true });
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowPaused();
        var seen = new List<int>();
        host.StateUpdated += () => seen.Add(
            host.UpdateInstallState == AndroidUpdateInstallState.Downloading ? host.UpdateDownloadPercent : -1);

        await host.InstallUpdateAsync();

        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Equal(TotalBytes, new FileInfo(PackagePath).Length);
        Assert.Contains(seen, percent => percent > 0 && percent < 100);
    }

    [Fact]
    public async Task Install_WhenTheServerSendsADifferentSizeThanTheReleaseDeclares_ReportsAFailedDownload()
    {
        ServeRelease();
        // 发布里登记的是 TotalBytes，服务器给的正文却短一截（长度头也这么说）：对不上，不算下成
        ServePackage(() => new ChunkedContent(4, 100_000));
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowPaused();

        await host.InstallUpdateAsync();

        Assert.Equal(AndroidUpdateInstallState.DownloadFailed, host.UpdateInstallState);
        Assert.False(Directory.Exists(PackagesDir) && Directory.EnumerateFiles(PackagesDir).Any());
    }

    [Fact]
    public async Task Install_WhenTheServerNeverAnswers_GivesUpWhenTheClientTimesOut()
    {
        ServeRelease();
        // 连响应头都不给：共用的联网客户端到点撒手（替身像真的处理器那样按令牌收场）
        _handler.On(ApkUrl, async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ChunkedContent(1, TotalBytes) };
        });
        var installer = new FakeInstaller();
        using var client = new HttpClient(_handler) { Timeout = TimeSpan.FromMilliseconds(300) };
        using var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), client);
        host.SetUpdateInstaller(installer);
        await host.Ready;
        await host.CheckForUpdateAsync(force: true);
        host.OnUpdateWindowPaused();

        await host.InstallUpdateAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AndroidUpdateInstallState.DownloadFailed, host.UpdateInstallState);
        Assert.False(File.Exists(PackagePath));
        Assert.Empty(installer.Launched);
    }

    [Fact]
    public async Task Install_WhenTheDownloadStalls_GivesUpInsteadOfHanging()
    {
        AndroidRadioHost.UpdateDownloadStall = TimeSpan.FromMilliseconds(300);
        ServeRelease();
        ServePackage(() => new ChunkedContent(5, 100_000) { StallAfterFirstChunk = true });
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();

        await host.InstallUpdateAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AndroidUpdateInstallState.DownloadFailed, host.UpdateInstallState);
        Assert.False(File.Exists(PackagePath));
        Assert.Single(Directory.GetFiles(PackagesDir, "*.partial"));
    }

    [Fact]
    public async Task Install_APackageDownloadedEarlierIsReusedAfterARestart_ABrokenOneIsDownloadedAgain()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        using (var first = await ReadyHostAsync(new FakeInstaller()))
        {
            first.OnUpdateWindowPaused();
            await first.InstallUpdateAsync();
        }

        // 重启后包还在缓存里：不再下载，直接交给安装器
        var second = new FakeInstaller();
        using (var again = await ReadyHostAsync(second))
        {
            again.OnUpdateWindowResumed();
            await again.InstallUpdateAsync();
            Assert.Equal(new[] { PackagePath }, second.Launched);
        }
        Assert.Equal(1, DownloadRequests());

        // 缓存里的包缺了一截：对不上公布的大小，重新下载
        using (var file = File.OpenWrite(PackagePath))
            file.SetLength(TotalBytes - 1);
        var third = new FakeInstaller();
        using (var onceMore = await ReadyHostAsync(third))
        {
            onceMore.OnUpdateWindowPaused();
            await onceMore.InstallUpdateAsync();
            Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, onceMore.UpdateInstallState);
        }
        Assert.Equal(2, DownloadRequests());
        Assert.Equal(TotalBytes, new FileInfo(PackagePath).Length);
    }

    [Fact]
    public async Task ANewerVersionFoundAfterAFailedDownload_StartsFromScratch()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(5, 100_000) { FailAfterChunks = 2 });
        using var host = await ReadyHostAsync(new FakeInstaller());
        host.OnUpdateWindowPaused();
        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.DownloadFailed, host.UpdateInstallState);

        // 下载失败期间出了更新的版本：换到新版本，按钮回到「更新」
        ServeRelease(version: "1.1.0");
        await host.CheckForUpdateAsync(force: true);

        Assert.Equal("1.1.0", host.PendingUpdate?.LatestVersion);
        Assert.Equal(AndroidUpdateInstallState.None, host.UpdateInstallState);
        Assert.Equal(AppLanguage.T("更新", "Update"), host.UpdateActionLabel);
    }

    [Fact]
    public async Task Install_WhenThePackageIsGoneByTheTimeOfTappingInstall_DownloadsAgainInTheSameTap()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);

        // 缓存被系统清掉了：点「安装」不用再点第二回，重新下好就交给安装器
        File.Delete(PackagePath);
        await host.RunUpdateActionAsync();

        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Equal(2, DownloadRequests());
        Assert.Equal(new[] { PackagePath, PackagePath }, installer.Launched);
    }

    [Fact]
    public async Task AFailedCheck_KeepsTheUpdateFoundEarlier_ItsProgressAndTheDownloadedPackage()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowPaused();
        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);

        // 下好了还没装，回到前台时断网了：已经知道的事不能被冲掉
        _handler.On(AndroidUpdateCheck.ReleasesApiUrl, _ => ScriptedHandler.Status(HttpStatusCode.ServiceUnavailable));
        await host.CheckForUpdateAsync(force: true);

        Assert.Equal("1.0.0", host.PendingUpdate?.LatestVersion);
        Assert.True(host.ShowUpdateBanner);
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Equal(AppLanguage.T("更新已下载，点「安装」继续。", "The update is downloaded. Tap Install to continue."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("安装", "Install"), host.UpdateActionLabel);
        Assert.True(File.Exists(PackagePath));
        // 状态行说不出「这次没查成」：设置页靠这个另外提示
        Assert.True(host.UpdateCheckFailed);
        Assert.Equal(AppLanguage.T("暂时查不到新版本，请检查网络后重试。", "Couldn't check for updates. Check the network and try again."), host.UpdateCheckFailureText);

        // 网络回来、查成了：还是这一版，进展照旧，不用重下
        ServeRelease();
        await host.CheckForUpdateAsync(force: true);
        Assert.False(host.UpdateCheckFailed);
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        host.OnUpdateWindowResumed();
        await host.RunUpdateActionAsync();
        Assert.Equal(new[] { PackagePath }, installer.Launched);
        Assert.Equal(1, DownloadRequests());
    }

    [Fact]
    public async Task Launch_WhenTheInstallerRefusesToOpen_SaysSoAndPointsToTheReleasePage()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller { LaunchResult = false };
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();

        await host.InstallUpdateAsync();

        Assert.Equal(AndroidUpdateInstallState.LaunchFailed, host.UpdateInstallState);
        Assert.Equal(AppLanguage.T("没能打开系统安装器，可前往发布页安装。", "The system installer couldn't open. Install from the release page instead."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("发布页", "Release page"), host.UpdateActionLabel);
        // 再点也不反复去弹
        await host.RunUpdateActionAsync();
        Assert.Equal(new[] { PackagePath }, installer.Launched);
    }

    [Fact]
    public async Task Install_StartedTwiceWhileDownloading_DownloadsOnce_AndPopsTheInstallerOnce()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(5, 100_000) { ChunkDelayMs = 40 });
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();

        var first = host.InstallUpdateAsync();
        var second = host.InstallUpdateAsync();
        await Task.WhenAll(first, second);

        Assert.Equal(1, DownloadRequests());
        Assert.Equal(new[] { PackagePath }, installer.Launched);
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
    }

    [Fact]
    public async Task ACheck_RemovesPackagesNoLongerNeeded_KeepsThePendingOneAndDownloadsInProgress()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        using (var first = await ReadyHostAsync(new FakeInstaller()))
        {
            first.OnUpdateWindowPaused();
            await first.InstallUpdateAsync();
        }

        // 升级完重启：已是最新，下过的包用不上了
        _handler.On(AndroidUpdateCheck.ReleasesApiUrl, _ => ScriptedHandler.Json("[]"));
        using (var current = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client))
        {
            await current.Ready;
            await current.CheckForUpdateAsync(force: true);
            Assert.Null(current.PendingUpdate);
            Assert.False(File.Exists(PackagePath));
        }

        // 另一个版本的包、还有应用下载途中被杀留下的半截文件躺在缓存里：查到新版本时只留新版本的那份
        File.WriteAllBytes(Path.Combine(PackagesDir, "TuanRadio-Android-0.9.0.apk"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(PackagesDir, "TuanRadio-Android-1.0.0.apk.partial"), [1]);
        ServeRelease();
        using (var stale = await ReadyHostAsync(new FakeInstaller()))
            Assert.Empty(Directory.GetFiles(PackagesDir));

        // 正在下载的半截文件不动：下载途中查了一次
        ServePackage(() => new ChunkedContent(5, 100_000) { ChunkDelayMs = 80 });
        var installer = new FakeInstaller();
        using var live = await ReadyHostAsync(installer);
        live.OnUpdateWindowPaused();
        var download = live.InstallUpdateAsync();
        await WaitForPartialFileAsync();
        // 下载在跑的时候缓存里还有：别的版本的整包、别的版本被杀的下载留下的半截文件
        File.WriteAllBytes(Path.Combine(PackagesDir, "TuanRadio-Android-0.9.0.apk"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(PackagesDir, "TuanRadio-Android-0.9.0.apk.partial"), [1]);
        await live.CheckForUpdateAsync(force: true);
        // 分不清哪一份半截文件是在途的：下载在跑时一律不动，整包照清
        Assert.Equal(
            new[] { "TuanRadio-Android-0.9.0.apk.partial", $"TuanRadio-Android-1.0.0.apk.{Digest}.partial" },
            PackageNames());
        await download;
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, live.UpdateInstallState);
        // 下载结束以后再查一次：用不上的半截文件这才清掉
        await live.CheckForUpdateAsync(force: true);
        Assert.Equal(new[] { Path.GetFileName(PackagePath) }, PackageNames());
    }

    private string[] PackageNames()
        => Directory.GetFiles(PackagesDir).Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray()!;

    // 像真的连接那样边到边给的安装包正文：每次读给一段（比下载缓冲大，进度才一格一格走）；
    // FailAfterChunks 之后断掉；Stall 之后不再给数据
    private sealed class ChunkedContent(int chunks, int chunkSize) : HttpContent
    {
        public int FailAfterChunks { get; init; } = -1;
        public bool StallAfterFirstChunk { get; init; }
        public int ChunkDelayMs { get; init; }
        public int EndAfterChunks { get; init; } = -1;
        // 响应头里不带长度
        public bool WithoutLength { get; init; }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new ChunkedStream(chunks, chunkSize, FailAfterChunks, StallAfterFirstChunk, ChunkDelayMs, EndAfterChunks));

        protected override bool TryComputeLength(out long length)
        {
            length = (long)chunks * chunkSize;
            return !WithoutLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException();
    }

    // FailAfterChunks 之后断掉（读的时候出错）；EndAfterChunks 之后干脆地结束（不报错，只是数据少了）；
    // Stall 之后不再给数据
    private sealed class ChunkedStream(int chunks, int chunkSize, int failAfterChunks, bool stall, int chunkDelayMs, int endAfterChunks) : Stream
    {
        private long _total = (long)chunks * chunkSize;
        private long _handed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            FailIfDue();
            var take = (int)Math.Min(count, Remaining());
            buffer.AsSpan(offset, take).Fill(0xAB);
            _handed += take;
            return take;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            FailIfDue();
            if (stall && _handed > 0)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            if (chunkDelayMs > 0 && Remaining() > 0)
                await Task.Delay(chunkDelayMs, cancellationToken);
            var take = (int)Math.Min(buffer.Length, Remaining());
            buffer.Span[..take].Fill(0xAB);
            _handed += take;
            return take;
        }

        private long Remaining()
        {
            var left = Math.Min(chunkSize, _total - _handed);
            if (endAfterChunks >= 0)
                left = Math.Min(left, (long)endAfterChunks * chunkSize - _handed);
            return Math.Max(0, left);
        }

        // 断在 failAfterChunks 段之后：已经交出去那么多字节，再要就断
        private void FailIfDue()
        {
            if (failAfterChunks >= 0 && _handed >= (long)failAfterChunks * chunkSize)
                throw new IOException("connection reset");
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task PermissionSettingsUnavailable_OffersReleasePage()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller { CanInstall = false, PermissionSettingsResult = false };
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        await host.InstallUpdateAsync();
        await host.RunUpdateActionAsync();
        Assert.Equal(AndroidUpdateInstallState.PermissionSettingsFailed, host.UpdateInstallState);
        Assert.Equal(AppLanguage.T("发布页", "Release page"), host.UpdateActionLabel);
        Assert.Empty(installer.Launched);
    }

    [Fact]
    public async Task PermissionTurnedOnElsewhere_AfterTheSettingsPageFailedToOpen_IsPickedUpWhenTheAppComesBack()
    {
        ServeRelease();
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller { CanInstall = false, PermissionSettingsResult = false };
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        await host.InstallUpdateAsync();
        await host.RunUpdateActionAsync();
        Assert.Equal(AndroidUpdateInstallState.PermissionSettingsFailed, host.UpdateInstallState);

        // 权限还没开时回到应用：不动
        host.OnUpdateWindowPaused();
        host.OnUpdateWindowResumed();
        Assert.Empty(installer.Launched);
        Assert.Equal(AndroidUpdateInstallState.PermissionSettingsFailed, host.UpdateInstallState);

        // 听众自己找到系统设置把权限打开了，再回到应用：接着弹安装器，包不用重下，也不用重启
        installer.CanInstall = true;
        host.OnUpdateWindowPaused();
        host.OnUpdateWindowResumed();
        await installer.LaunchedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { PackagePath }, installer.Launched);
        Assert.Equal(AndroidUpdateInstallState.ReadyToInstall, host.UpdateInstallState);
        Assert.Equal(1, DownloadRequests());
    }

    [Fact]
    public async Task CorruptDownload_NeverLaunches_ThenRetryRechecksCacheAndAllowsForcedDownload()
    {
        ServeRelease();
        ServePackage(() => new ByteArrayContent(new byte[TotalBytes]));
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        await host.InstallUpdateAsync();
        Assert.Equal(AndroidUpdateInstallState.IntegrityFailed, host.UpdateInstallState);
        Assert.Empty(Directory.GetFiles(PackagesDir));
        Assert.Empty(installer.Launched);

        ServePackage(() => new ChunkedContent(1, TotalBytes));
        await host.RunUpdateActionAsync();
        Assert.Single(installer.Launched);
        await File.WriteAllBytesAsync(PackagePath, new byte[TotalBytes]);
        await host.RunUpdateActionAsync();
        Assert.Equal(3, DownloadRequests());
        Assert.Equal(0xAB, File.ReadAllBytes(PackagePath)[0]);
        await host.InstallUpdateAsync(forceDownload: true);
        Assert.Equal(4, DownloadRequests());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manifest_MustMatchTheExactApkName(bool match)
    {
        const string sums = "https://github.com/o/r/releases/download/android-v1.0.0/SHA256SUMS.txt";
        _handler.On(AndroidUpdateCheck.ReleasesApiUrl, _ => ScriptedHandler.Json($$"""
            [{"tag_name":"android-v1.0.0","assets":[{"name":"app.apk","browser_download_url":"{{ApkUrl}}"},
              {"name":"SHA256SUMS.txt","browser_download_url":"{{sums}}"}]}]
            """));
        _handler.On(sums, _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{Digest}  other.apk\n" + (match ? $"{Digest}  app.apk\r\n" : ""))
        });
        ServePackage(() => new ChunkedContent(1, TotalBytes));
        var installer = new FakeInstaller();
        using var host = await ReadyHostAsync(installer);
        host.OnUpdateWindowResumed();
        await host.InstallUpdateAsync();
        Assert.Equal(match ? 1 : 0, installer.Launched.Count);
        Assert.Equal(match ? AndroidUpdateInstallState.ReadyToInstall : AndroidUpdateInstallState.ChecksumUnavailable,
            host.UpdateInstallState);
        if (match)
            return;
        // 清单里没有这个包那一行：不是下载坏了。不下载，也不让重下，直接带去发布页
        Assert.Equal(0, DownloadRequests());
        Assert.Equal(AppLanguage.T("发布里没有这个安装包的校验信息，可前往发布页安装。", "The release has no checksum for this package. Install it from the release page."), host.UpdateStatusText);
        Assert.Equal(AppLanguage.T("发布页", "Release page"), host.UpdateActionLabel);
        Assert.True(host.UpdateGoesToReleasePage);
        await host.RunUpdateActionAsync();
        Assert.Equal(0, DownloadRequests());
        Assert.Equal(AndroidUpdateInstallState.ChecksumUnavailable, host.UpdateInstallState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingChecksumForSupersededPackage_DoesNotRedirectNewUpdateToReleasePage(bool switchBeforeReply)
    {
        const string sums = "https://github.com/o/r/releases/download/android-v1.0.0/SHA256SUMS.txt";
        _handler.On(AndroidUpdateCheck.ReleasesApiUrl, _ => ScriptedHandler.Json($$"""
            [{"tag_name":"android-v1.0.0","assets":[{"name":"app.apk","browser_download_url":"{{ApkUrl}}"},
              {"name":"SHA256SUMS.txt","browser_download_url":"{{sums}}"}]}]
            """));
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.On(sums, (_, token) => pending.Task.WaitAsync(token));
        using var host = await ReadyHostAsync(new FakeInstaller());
        var install = host.InstallUpdateAsync();
        Assert.Contains(_handler.Requests, r => r.RequestUri?.AbsoluteUri == sums);
        ServeRelease("1.1.0");
        Task? recheck = null;
        if (switchBeforeReply)
            await host.CheckForUpdateAsync(force: true);
        else
        {
            // 缺少校验的状态刚发出，安装锁尚未释放时，另一轮检查已经发现新版。
            host.StateUpdated += OnMissingChecksum;
            void OnMissingChecksum()
            {
                if (host.UpdateInstallState != AndroidUpdateInstallState.ChecksumUnavailable) return;
                host.StateUpdated -= OnMissingChecksum;
                recheck = host.CheckForUpdateAsync(force: true);
            }
        }
        pending.SetResult(ScriptedHandler.Text($"{Digest}  other.apk"));
        await install;
        if (!switchBeforeReply)
        {
            Assert.NotNull(recheck);
            await recheck;
        }

        Assert.Equal("1.1.0", host.PendingUpdate?.LatestVersion);
        Assert.Equal(AndroidUpdateInstallState.None, host.UpdateInstallState);
        Assert.False(host.UpdateGoesToReleasePage);
        Assert.Equal(0, DownloadRequests());
    }

    private sealed class FakeInstaller : IAndroidUpdateInstaller
    {
        public bool CanInstall { get; set; } = true;
        public List<int> Progress { get; } = [];
        public int Ends { get; private set; }
        public void ReportDownload(int percent) => Progress.Add(percent);
        public void EndDownload() => Ends++;
        public bool LaunchResult { get; set; } = true;
        public List<string> Launched { get; } = [];
        public TaskCompletionSource LaunchedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Opened { get; } = [];

        public bool CanInstallPackages() => CanInstall;
        public bool PermissionSettingsResult { get; init; } = true;
        public bool OpenInstallPermissionSettings()
        {
            Opened.Add("install-permission");
            return PermissionSettingsResult;
        }
        public bool LaunchInstaller(string apkPath)
        {
            Launched.Add(apkPath);
            LaunchedSignal.TrySetResult();
            return LaunchResult;
        }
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
