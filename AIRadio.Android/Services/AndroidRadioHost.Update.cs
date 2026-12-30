using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

/// <summary>
/// 应用内检查更新。侧载包没有商店替它更新，应用自己发现新版本：电台页亮一条横幅，可以就在应用里把安装包下好、
/// 交给系统安装器，发布页是后备。这一段不依赖设备，核心库的测试工程直接编进来。
/// </summary>
public sealed partial class AndroidRadioHost
{
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly object _updateStateLock = new();
    private long _lastUpdateCheckMs;
    private int _updateCheckState; // 0 = 还没查过，1 = 查成了，2 = 没查成，3 = 正在查

    private readonly SemaphoreSlim _installGate = new(1, 1);
    private IAndroidUpdateInstaller? _installer;
    private volatile bool _windowActive;
    private int _installState;   // AndroidUpdateInstallState
    private int _installPercent; // 下载进度；不知道总大小时是 -1

    /// <summary>应用内下载、安装更新的进展，电台页横幅与设置页按它换文案和按钮。</summary>
    public AndroidUpdateInstallState UpdateInstallState => (AndroidUpdateInstallState)Volatile.Read(ref _installState);

    /// <summary>安装包下载了几成；没在下载或不知道总大小时没有意义。</summary>
    public int UpdateDownloadPercent => Volatile.Read(ref _installPercent);

    // 真机在启动时把系统那一套接进来；测试里是替身
    public void SetUpdateInstaller(IAndroidUpdateInstaller installer) => _installer = installer;

    /// <summary>
    /// 比现在新的 Android 版本；没查到或查不了时为 null。关掉过提示的版本仍在这里，
    /// 只是电台页不再为它亮横幅，设置页照常如实显示。
    /// </summary>
    public AndroidUpdateInfo? PendingUpdate { get; private set; }

    // 电台页的更新横幅：这个版本的提示没被关掉时才亮
    public bool ShowUpdateBanner
        => PendingUpdate?.LatestVersion is { } version && version != SettingsStore.Current.DismissedUpdateVersion;

    /// <summary>「自动检查更新」开关：关掉只停后台检查（启动与回到前台），手动检查照常，已有的提示也保留。</summary>
    public bool AutoCheckUpdates => SettingsStore.Current.AutoCheckUpdates;

    /// <summary>
    /// 新版本的更新内容（最多三条，每条一行），电台页点横幅与设置页显示。没有可显示的摘要时为空：
    /// 发布没写正文、提炼不出条目，或正文语言与界面对不上（这时只给版本与发布页）。
    /// </summary>
    public string UpdateNotesText
    {
        get
        {
            if (PendingUpdate?.ReleaseNotes is not { Count: > 0 } items
                || !new ReleaseNotes(items).MatchesUiLanguage(AppLanguage.Current))
                return string.Empty;
            return string.Join("\n", items.Select(item => "· " + item));
        }
    }

    /// <summary>
    /// 上一次检查没查成（断网、被限流）。之前已发现更新时状态行照旧说更新的事，
    /// 手动检查的地方拿这两样另外提示一次。
    /// </summary>
    public bool UpdateCheckFailed => Volatile.Read(ref _updateCheckState) == 2;

    public string UpdateCheckFailureText
        => AppLanguage.T("暂时查不到新版本，请检查网络后重试。", "Couldn't check for updates. Check the network and try again.");

    // 更新检查的一句话结果，电台页的横幅与设置页共用
    public string UpdateStatusText
    {
        get
        {
            if (PendingUpdate is { LatestVersion: { } version } pending)
            {
                return UpdateInstallState switch
                {
                    AndroidUpdateInstallState.Downloading => UpdateDownloadPercent >= 0
                        ? AppLanguage.T($"正在下载更新 {UpdateDownloadPercent}%…", $"Downloading the update {UpdateDownloadPercent}%…")
                        : AppLanguage.T("正在下载更新…", "Downloading the update…"),
                    AndroidUpdateInstallState.ReadyToInstall => AppLanguage.T("更新已下载，点「安装」继续。", "The update is downloaded. Tap Install to continue."),
                    AndroidUpdateInstallState.NeedsPermission => AppLanguage.T("安装更新需要先在系统设置里允许 TuanRadio 安装应用。", "To install updates, first let the system allow TuanRadio to install apps."),
                    AndroidUpdateInstallState.DownloadFailed => AppLanguage.T("更新包没下载成功，请检查网络与存储空间后重试。", "The update package didn't download. Check your network and storage, then retry."),
                    AndroidUpdateInstallState.LaunchFailed => AppLanguage.T("没能打开系统安装器，可前往发布页安装。", "The system installer couldn't open. Install from the release page instead."),
                    AndroidUpdateInstallState.PermissionSettingsFailed => AppLanguage.T("无法打开安装权限设置，请从发布页下载安装。", "Can't open install permissions. Download from the release page."),
                    AndroidUpdateInstallState.IntegrityFailed => AppLanguage.T("更新包校验失败，请重新下载。", "Package verification failed. Download again."),
                    AndroidUpdateInstallState.ChecksumUnavailable => AppLanguage.T("发布里没有这个安装包的校验信息，可前往发布页安装。", "The release has no checksum for this package. Install it from the release page."),
                    _ => pending.CanInstallInApp
                        ? AppLanguage.T($"发现新版本 {version}，点「更新」即可安装。", $"Version {version} is available. Tap Update to install.")
                        : AppLanguage.T($"发现新版本 {version}，可前往发布页安装。", $"Version {version} is available. Install it from the release page.")
                };
            }

            return Volatile.Read(ref _updateCheckState) switch
            {
                1 => AppLanguage.T("已是最新版本。", "You're up to date."),
                2 => UpdateCheckFailureText,
                3 => AppLanguage.T("正在检查更新…", "Checking for updates…"),
                // 自动检查关着、又还没手动查过时一直是这一句
                _ => AppLanguage.T("还没检查过，点「检查更新」查看。", "Not checked yet. Tap Check for updates.")
            };
        }
    }

    // 应用内检查更新：查不了（断网、被限流）不算故障。自动检查开着时启动查一次，回到前台时间隔六小时再查；
    // 手动检查不看间隔也不看开关。返回的话给设置页的状态行用。
    private static readonly long UpdateCheckIntervalMs = (long)TimeSpan.FromHours(6).TotalMilliseconds;

    public async Task<string> CheckForUpdateAsync(bool force = false)
    {
        // 已经有一次在查：手动检查等它出结果，后台的这次直接沿用上回的
        if (!await _updateGate.WaitAsync(force ? -1 : 0).ConfigureAwait(false))
            return UpdateStatusText;
        try
        {
            var last = Volatile.Read(ref _lastUpdateCheckMs);
            if (force || (SettingsStore.Current.AutoCheckUpdates
                          && (last == 0 || Environment.TickCount64 - last >= UpdateCheckIntervalMs)))
            {
                // 状态行先换成「正在检查」，查完再换成结果
                Volatile.Write(ref _updateCheckState, 3);
                if (force)
                {
                    // 手动检查时设置页正开着，要让那一行先变过来
                    NotifyUpdated();
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var info = await AndroidUpdateCheck.CheckAsync(_httpClient, AppVersion, timeout.Token).ConfigureAwait(false);
                Volatile.Write(ref _updateCheckState, info.Checked ? 1 : 2);
                // 查成才记时间：没查成（断网、被限流）不算查过，下次回到前台再试，不然六小时内不再自动重试
                if (info.Checked)
                {
                    Volatile.Write(ref _lastUpdateCheckMs, Environment.TickCount64);
                    // 换了一个版本在等：上一个版本的下载进展作废。正在下载的那一份不打断，下完自己作废——
                    // 这时把按钮露出来，点了却没有反应（下载还占着）
                    lock (_updateStateLock)
                    {
                        if (!SamePackage(PendingUpdate, info) && UpdateInstallState != AndroidUpdateInstallState.Downloading)
                            Volatile.Write(ref _installState, (int)AndroidUpdateInstallState.None);
                        PendingUpdate = info.LatestVersion is null ? null : info;
                    }
                    // 用不上的安装包顺手清掉（已经装上的那一版、或又出了更新的版本），缓存目录里不留几十兆
                    CleanUpdatePackages(info.LatestVersion);
                }
                // 没查成时上回查到的更新、下好的包与进展都留着：断网不能把已经知道的事冲掉
                AppendLog(!info.Checked
                    ? "Update check: unavailable"
                    : info.LatestVersion is not null ? $"Update available: {info.LatestVersion}" : "Update check: up to date");
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _updateCheckState, 2);
            AppendLog($"Update check failed: {ex.GetType().Name}");
        }
        finally
        {
            _updateGate.Release();
        }

        NotifyUpdated();
        return UpdateStatusText;
    }

    // 「自动检查更新」开关：先等设置读完再改，免得被读盘结果盖回去。打开时如果该查了（从没查过或已过间隔）就顺手查一次
    public async Task SetAutoCheckUpdatesAsync(bool enabled)
    {
        await _profileReady.ConfigureAwait(false);
        SettingsStore.Current.AutoCheckUpdates = enabled;
        NotifyUpdated();
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        if (enabled)
            _ = CheckForUpdateAsync();
    }

    // 关掉这个版本的更新横幅，之后出了更新的版本还会再亮。
    // 与检查串行：免得刚关掉，正在路上的那次检查又把它亮回来。
    public async Task DismissUpdateNoticeAsync()
    {
        await _updateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (PendingUpdate?.LatestVersion is { } version)
            {
                SettingsStore.Current.DismissedUpdateVersion = version;
                await SettingsStore.SaveAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _updateGate.Release();
        }

        NotifyUpdated();
    }

    // 点更新按钮时直接带去发布页的情况：发布里没有可下载的安装包、系统安装器打不开、
    // 安装权限设置打不开、发布里没有校验信息
    public bool UpdateGoesToReleasePage => PendingUpdate?.CanInstallInApp != true
        || UpdateInstallState is AndroidUpdateInstallState.LaunchFailed or AndroidUpdateInstallState.PermissionSettingsFailed
            or AndroidUpdateInstallState.ChecksumUnavailable;

    // 更新按钮上的字：随进展换成 更新 / 安装 / 去设置 / 重试 / 发布页。下载中按钮藏起来，进度写在状态那一行
    public string UpdateActionLabel => UpdateInstallState switch
    {
        AndroidUpdateInstallState.Downloading => string.Empty,
        AndroidUpdateInstallState.ReadyToInstall => AppLanguage.T("安装", "Install"),
        AndroidUpdateInstallState.NeedsPermission => AppLanguage.T("去设置", "Allow"),
        AndroidUpdateInstallState.DownloadFailed => AppLanguage.T("重试", "Retry"),
        AndroidUpdateInstallState.IntegrityFailed => AppLanguage.T("重新下载", "Download again"),
        AndroidUpdateInstallState.LaunchFailed or AndroidUpdateInstallState.PermissionSettingsFailed
            or AndroidUpdateInstallState.ChecksumUnavailable => AppLanguage.T("发布页", "Release page"),
        _ => PendingUpdate?.CanInstallInApp == true ? AppLanguage.T("更新", "Update") : AppLanguage.T("去下载", "Get it")
    };

    // 点了更新按钮：按进展做该做的事。发布里没有可下载的安装包、系统安装器打不开时，由界面带去发布页
    public async Task RunUpdateActionAsync()
    {
        switch (UpdateInstallState)
        {
            case AndroidUpdateInstallState.NeedsPermission:
                try
                {
                    if (_installer?.OpenInstallPermissionSettings() == true)
                        return;
                }
                catch (Exception ex)
                {
                    AppendLog($"Install permission settings failed: {ex.GetType().Name}");
                }
                Volatile.Write(ref _installState, (int)AndroidUpdateInstallState.PermissionSettingsFailed);
                NotifyUpdated();
                break;
            case AndroidUpdateInstallState.PermissionSettingsFailed:
            case AndroidUpdateInstallState.Downloading:
            case AndroidUpdateInstallState.LaunchFailed:
            case AndroidUpdateInstallState.ChecksumUnavailable:
                break;
            default:
                await InstallUpdateAsync().ConfigureAwait(false);
                break;
        }
    }

    // 应用内更新：把新版本的安装包下到缓存目录，交给系统安装器。已经下好的同一个版本不重复下载；
    // 下载完应用还在前台才接着弹安装器——在后台系统不让弹，等听众回来自己点「安装」。
    public async Task InstallUpdateAsync(bool forceDownload = false)
    {
        if (PendingUpdate is not { CanInstallInApp: true, ApkUrl: { } url, LatestVersion: { } version } update)
            return;

        // 已经有一次在下载：不重复下
        if (!await _installGate.WaitAsync(0).ConfigureAwait(false))
            return;
        try
        {
            var file = UpdatePackagePath(version);
            Volatile.Write(ref _installPercent, -1);
            Volatile.Write(ref _installState, (int)AndroidUpdateInstallState.Downloading);
            NotifyUpdated();
            var hash = update.ApkSha256 ?? await ReadChecksumAsync(update).ConfigureAwait(false);
            if (hash is null)
            {
                // 清单里没有这个包那一行：不是下载坏了，重下没用，带去发布页
                bool current;
                lock (_updateStateLock)
                {
                    current = SamePackage(update, PendingUpdate);
                    Volatile.Write(ref _installState, (int)(current
                        ? AndroidUpdateInstallState.ChecksumUnavailable : AndroidUpdateInstallState.None));
                }
                if (current) AppendLog("Update checksum is missing from the release");
                NotifyUpdated();
                return;
            }
            if (forceDownload || !await MatchesPackageAsync(file, update.ApkSize, hash).ConfigureAwait(false))
            {
                TryDeleteFile(file);
                await DownloadUpdateAsync(url, file, update.ApkSize, hash, forceDownload).ConfigureAwait(false);
            }
            if (!SamePackage(update, PendingUpdate))
            {
                TryDeleteFile(file);
                Volatile.Write(ref _installState, (int)AndroidUpdateInstallState.None);
                NotifyUpdated();
                return;
            }
            Volatile.Write(ref _installState, (int)AndroidUpdateInstallState.ReadyToInstall);
            if (_windowActive)
                LaunchUpdateInstaller(version);
            AppendLog($"Update package ready: {Path.GetFileName(file)}");
        }
        catch (Exception ex)
        {
            var failure = ex is InvalidDataException
                ? AndroidUpdateInstallState.IntegrityFailed : AndroidUpdateInstallState.DownloadFailed;
            Volatile.Write(ref _installState, (int)(SamePackage(update, PendingUpdate) ? failure : AndroidUpdateInstallState.None));
            AppendLog($"Update download failed: {ex.GetType().Name}");
        }
        finally
        {
            _installGate.Release();
        }

        NotifyUpdated();
    }

    // 下载途中这么久收不到新数据就按失败处理：共用的联网客户端只管到响应头，正文读多久它不管
    internal static TimeSpan UpdateDownloadStall { get; set; } = TimeSpan.FromSeconds(60);

    private async Task DownloadUpdateAsync(string url, string file, long? declaredSize, string hash, bool force)
    {
        var partial = file + "." + hash.ToLowerInvariant() + ".partial";
        var installer = _installer;
        try
        {
            installer?.ReportDownload(-1);
            var offset = !force && File.Exists(partial) ? new FileInfo(partial).Length : 0;
            if (offset >= declaredSize || offset > MaxUpdateBytes) offset = 0;
            if (offset == 0) TryDeleteFile(partial);
            using var stall = new CancellationTokenSource();
            for (;;)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("TuanRadio-Android");
                if (offset > 0) request.Headers.Range = new(offset, null);
                using var response = await _httpClient.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                var headers = response.Content.Headers;
                var range = headers.ContentRange;
                if (offset > 0 && ((int)response.StatusCode == 416 ||
                    ((int)response.StatusCode == 206 && (range?.Unit != "bytes" || range.From != offset ||
                        range.Length == null || range.To != range.Length - 1 ||
                        (declaredSize != null && range.Length != declaredSize) ||
                        (headers.ContentLength != null && headers.ContentLength != range.Length - offset)))))
                {
                    TryDeleteFile(partial);
                    offset = 0;
                    continue;
                }
                if ((int)response.StatusCode == 200) offset = 0;
                else if ((int)response.StatusCode != 206 || offset == 0)
                    throw new HttpRequestException($"Unexpected update response: {(int)response.StatusCode}.");

                var total = declaredSize ?? (offset > 0 ? range!.Length : headers.ContentLength);
                if (total > MaxUpdateBytes || (total != null && headers.ContentLength != null &&
                    total - offset != headers.ContentLength)) throw new IOException("Unexpected update size.");

                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                stall.CancelAfter(UpdateDownloadStall);
                await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                await using var target = new FileStream(partial, offset > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.None, 81920, useAsync: true);
                if (target.Length != offset) throw new IOException("Update prefix changed.");
                var buffer = new byte[81920];
                var done = offset;
                var lastPercent = -1;
                while (true)
                {
                    stall.CancelAfter(UpdateDownloadStall);
                    var read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (done + read > (total ?? MaxUpdateBytes))
                        throw new IOException("Update package exceeds declared size.");
                    await target.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                    done += read;
                    if (total is not > 0) continue;
                    var percent = (int)(done * 100 / total.Value);
                    if (percent == lastPercent) continue;
                    lastPercent = percent;
                    Volatile.Write(ref _installPercent, percent);
                    installer?.ReportDownload(percent);
                    NotifyUpdated();
                }
                if (total is { } size && done != size)
                    throw new IOException($"Update package is incomplete: {done} of {size} bytes.");
                break;
            }

            // Always verify the entire APK, including the prefix recovered from an earlier run.
            if (!await MatchesPackageAsync(partial, declaredSize, hash).ConfigureAwait(false))
            {
                TryDeleteFile(partial);
                throw new InvalidDataException("APK checksum mismatch.");
            }
            File.Move(partial, file, overwrite: true);
        }
        finally
        {
            installer?.EndDownload();
            if (File.Exists(partial) && new FileInfo(partial).Length == 0) TryDeleteFile(partial);
        }
    }

    private const long MaxUpdateBytes = 512L * 1024 * 1024;

    // 把下好的安装包交给系统安装器。系统还没放行「安装未知应用」时停在 NeedsPermission：听众去设置里打开、
    // 回到应用，回到前台那一下接着弹。包已经不在了（缓存被系统清掉）就回到起点，下次点「更新」重新下载
    private void LaunchUpdateInstaller(string version)
    {
        var file = UpdatePackagePath(version);
        if (!File.Exists(file))
        {
            Volatile.Write(ref _installState, (int)AndroidUpdateInstallState.None);
            return;
        }

        var state = AndroidUpdateInstallState.LaunchFailed;
        try
        {
            if (_installer is { } installer)
            {
                state = !installer.CanInstallPackages()
                    ? AndroidUpdateInstallState.NeedsPermission
                    : installer.LaunchInstaller(file)
                        ? AndroidUpdateInstallState.ReadyToInstall
                        : AndroidUpdateInstallState.LaunchFailed;
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Update installer failed: {ex.GetType().Name}");
        }

        Volatile.Write(ref _installState, (int)state);
    }

    // 回到前台：停在「等放行」那一步、而系统现在已经放行了，就接着弹安装器。
    // 设置页打不开之后听众可能自己找到并打开了权限，停在「设置打不开」那一步时也一样认。
    // 这两段由主文件在界面恢复与退到后台时调用
    internal void OnUpdateWindowResumed()
    {
        _windowActive = true;
        if (UpdateInstallState is not (AndroidUpdateInstallState.NeedsPermission or AndroidUpdateInstallState.PermissionSettingsFailed))
            return;
        try
        {
            if (_installer?.CanInstallPackages() == true)
                _ = InstallUpdateAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"Install permission check failed: {ex.GetType().Name}");
            Volatile.Write(ref _installState, (int)AndroidUpdateInstallState.PermissionSettingsFailed);
            NotifyUpdated();
        }
    }

    internal void OnUpdateWindowPaused() => _windowActive = false;

    private string UpdatePackagePath(string version)
        => Paths.GetCachePath("updates", $"TuanRadio-Android-{version}.apk");

    // 保留当前版本的可续传文件，旧版无摘要的半包不再使用。
    private void CleanUpdatePackages(string? keepVersion)
    {
        try
        {
            var dir = Paths.GetCachePath("updates");
            if (!Directory.Exists(dir))
                return;
            var keep = keepVersion is { } version ? Path.GetFileName(UpdatePackagePath(version)) : null;
            var downloading = _installGate.CurrentCount == 0;
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                var isPartial = path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase);
                var name = Path.GetFileName(path);
                var resumable = isPartial && keep != null && name.StartsWith(keep + ".", StringComparison.Ordinal)
                    && name.Length == keep.Length + 1 + 64 + ".partial".Length
                    && (PendingUpdate?.ApkSha256 is not { } known ||
                        name.AsSpan(keep.Length + 1, 64).Equals(known, StringComparison.OrdinalIgnoreCase));
                if (name != keep && !resumable && !(downloading && isPartial))
                    File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Update package cleanup failed: {ex.GetType().Name}");
        }
    }

    // 发布里登记了大小就拿它对：半截的包不算下好
    private static bool SamePackage(AndroidUpdateInfo? left, AndroidUpdateInfo? right)
        => left?.LatestVersion == right?.LatestVersion && left?.ApkUrl == right?.ApkUrl &&
           left?.ApkSha256 == right?.ApkSha256 && left?.ChecksumsUrl == right?.ChecksumsUrl;

    // 清单里没有这个安装包那一行时返回 null
    private async Task<string?> ReadChecksumAsync(AndroidUpdateInfo update)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, update.ChecksumsUrl);
        request.Headers.UserAgent.ParseAdd("TuanRadio-Android");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(64 * 1024, timeout.Token).ConfigureAwait(false);
        var manifest = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        foreach (var line in manifest.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.Length > 66 && line[64] == ' ' && line[65] is ' ' or '*' &&
                line[66..] == update.ApkName && AndroidUpdateCheck.ParseSha256(line[..64]) is { } hash)
                return hash;
        }
        return null;
    }

    private static async Task<bool> MatchesPackageAsync(string file, long? size, string expected)
    {
        if (!File.Exists(file) || (size.HasValue && new FileInfo(file).Length != size))
            return false;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var hash = await SHA256.HashDataAsync(stream).ConfigureAwait(false);
        return expected.Equals(Convert.ToHexString(hash), StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// 应用内安装更新需要的设备侧能力：问系统放行了「安装未知应用」没有、打开那一页设置、
/// 把下载好的安装包交给系统安装器。真机走 FileProvider 与系统设置页，测试里是替身。
/// </summary>
public interface IAndroidUpdateInstaller
{
    void ReportDownload(int percent) { }
    void EndDownload() { }
    bool CanInstallPackages();
    bool OpenInstallPermissionSettings();
    bool LaunchInstaller(string apkPath);
}

/// <summary>应用内下载、安装更新的进展。</summary>
public enum AndroidUpdateInstallState
{
    /// <summary>没在下载，也没有下好的包。</summary>
    None,
    Downloading,
    /// <summary>安装包下好了，交给系统安装器了，等听众在系统的安装确认里点「安装」。</summary>
    ReadyToInstall,
    /// <summary>系统还没放行本应用安装未知应用，要去设置里打开。</summary>
    NeedsPermission,
    /// <summary>安装包没下载成。</summary>
    DownloadFailed,
    /// <summary>包下好了，系统安装器打不开。</summary>
    LaunchFailed,
    PermissionSettingsFailed,
    IntegrityFailed,
    /// <summary>发布里没有这个安装包的校验信息（附件没带摘要、清单里也没有它那一行），核对不了下载的内容。</summary>
    ChecksumUnavailable
}
