using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

internal enum LocalDeployStage
{
    DownloadRuntime,
    VerifyPackage,
    ExtractRuntime,
    StartServer,
    DownloadModel,
}

/// <summary>部署进度。Percent 取 0 到 1，不适用的阶段为 null；Detail 是速度、剩余时间等服务端状态等补充。</summary>
internal sealed record LocalDeployProgress(LocalDeployStage Stage, double? Percent, string? Detail);

internal enum LocalSetupFailure
{
    DiskSpace,
    Network,
    ChecksumMismatch,
    ServerStart,
    ModelPull,
    RemoveFailed,

    /// <summary>运行时文件写不进去或整理不了：空间在下载途中被占掉，或新文件正被别的程序占着。</summary>
    InstallFailed,
}

/// <summary>本地部署失败。界面按 Failure 给出针对性的提示，Detail 是可展示给用户的补充信息。</summary>
internal sealed class LocalSetupException(LocalSetupFailure failure, string message, string? detail = null)
    : Exception(message)
{
    public LocalSetupFailure Failure { get; } = failure;
    public string? Detail { get; } = detail;
}

/// <summary>
/// 探测结果：本机 Ollama 的现状、硬件、磁盘够不够。SystemProxyAvailable 是系统里有没有可供托管运行时
/// 使用的代理；复用用户自己的 Ollama 时为假，它怎么出网由它自己决定。
/// </summary>
internal sealed record LocalEnvironmentReport(
    OllamaServerInfo? ExternalServer,
    bool InstalledButNotRunning,
    bool ManagedRuntimeInstalled,
    HardwareSnapshot Hardware,
    long RequiredFreeBytes,
    bool EnoughDiskSpace,
    bool SystemProxyAvailable = false);

/// <summary>部署结果：大模型配置要用的地址（带 /v1）、模型标签、是否由播放器托管运行时。</summary>
internal sealed record LocalDeployResult(Uri LlmBaseUrl, string Model, bool Managed);

internal interface IOllamaLocalSetup : IDisposable
{
    Task<LocalEnvironmentReport> ProbeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 部署：有外部 Ollama 在跑就复用，否则装好并启动托管运行时；随后确保模型在位。
    /// pullThroughProxy 是托管运行时拉模型时带不带系统代理。走不走代理由用户决定，这里不替他切；
    /// 复用外部 Ollama 时不起作用。
    /// 失败时抛 LocalSetupException；这一轮拉起的服务会停掉，已下载的文件保留。
    /// </summary>
    Task<LocalDeployResult> DeployAsync(
        IProgress<LocalDeployProgress>? progress, bool pullThroughProxy, CancellationToken cancellationToken);

    /// <summary>应用启动时确保配置地址上的服务在跑，并在后台预热模型。任何失败只记日志。</summary>
    Task EnsureRunningForStartupAsync(Uri llmBaseUrl, string model, CancellationToken cancellationToken);

    Task StopManagedServerAsync();

    bool IsManagedRuntimeInstalled { get; }

    Task<long> GetManagedSizeBytesAsync(CancellationToken cancellationToken);

    Task RemoveManagedRuntimeAsync(CancellationToken cancellationToken);
}

/// <summary>查本机有没有装过 Ollama（只找可执行文件，不启动任何进程）。</summary>
internal static class OllamaInstallDetector
{
    public static bool IsInstalled() => FindExecutable() != null;

    public static string? FindExecutable()
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var defaultInstall = Path.Combine(localAppData, "Programs", "Ollama", "ollama.exe");
            if (File.Exists(defaultInstall))
                return defaultInstall;

            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), "ollama.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
                {
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not look for an existing Ollama install");
        }

        return null;
    }
}

/// <summary>
/// 本地 Ollama 全自动部署的编排：探测 → 下载 → 校验 → 解压 → 启动 → 拉模型。
/// 协作者全部由构造参数传入；生产组装走 <see cref="CreateDefault"/>，测试传替身。
/// </summary>
internal sealed class OllamaLocalSetup : IOllamaLocalSetup
{
    private readonly string _rootDir;
    private readonly OllamaManagedServer _server;
    private readonly IOllamaApiClient _api;
    private readonly IHardwareProbe _hardware;
    private readonly ResumableDownloader _downloader;
    private readonly Func<bool> _isOllamaInstalled;
    private readonly Func<int, int, int> _findFreePort;
    private readonly Uri _downloadUri;
    private readonly long _packageSize;
    private readonly string _packageSha256;
    // 部署、启动自启与卸载串行化：取消部署后用户立刻重试或删除时，必须等上一轮释放文件句柄与临时目录
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    /// <summary>
    /// 末尾三个包参数默认取固定清单；单测传小文件的地址、大小与校验值，免得为了跑用例去下 1.7GB。
    /// </summary>
    public OllamaLocalSetup(
        string rootDir,
        OllamaManagedServer server,
        IOllamaApiClient api,
        IHardwareProbe hardware,
        ResumableDownloader downloader,
        Func<bool> isOllamaInstalled,
        Func<int, int, int> findFreePort,
        Uri? downloadUri = null,
        long packageSizeBytes = 0,
        string? packageSha256 = null)
    {
        _rootDir = rootDir;
        _server = server;
        _api = api;
        _hardware = hardware;
        _downloader = downloader;
        _isOllamaInstalled = isOllamaInstalled;
        _findFreePort = findFreePort;
        _downloadUri = downloadUri ?? OllamaRuntimePackage.DownloadUri;
        _packageSize = packageSizeBytes > 0 ? packageSizeBytes : OllamaRuntimePackage.SizeBytes;
        _packageSha256 = packageSha256 ?? OllamaRuntimePackage.Sha256;
    }

    /// <summary>生产组装。子进程管理器由调用方持有：它的释放挂在应用的两条退出路径上。</summary>
    public static OllamaLocalSetup CreateDefault(OllamaManagedServer server)
    {
        var api = new OllamaApiClient(OllamaApiClient.CreateLoopbackClient());
        return new OllamaLocalSetup(
            OllamaRuntimePackage.DefaultRootDir,
            server,
            api,
            HardwareProbeDefaults.Create(),
            new ResumableDownloader(CreateDownloadClient()),
            OllamaInstallDetector.IsInstalled,
            PortFinder.FindFirstFree);
    }

    /// <summary>
    /// 下载专用客户端：默认走系统代理（用户裁决：不做镜像，走系统代理），不设总超时——
    /// 1.7GB 在慢速网络下必然超过任何固定时长，总时长由下载器的停滞看门狗约束。真实下载用例与生产共用。
    /// </summary>
    internal static HttpClient CreateDownloadClient()
        => new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    public bool IsManagedRuntimeInstalled => File.Exists(OllamaRuntimePackage.RuntimeExePath(_rootDir));

    public async Task<LocalEnvironmentReport> ProbeAsync(CancellationToken cancellationToken)
    {
        var external = await _api.ProbeAsync(
            OllamaRuntimePackage.RootUri(OllamaRuntimePackage.DefaultExternalPort), cancellationToken);
        var installedButNotRunning = external is null && _isOllamaInstalled();
        var managedInstalled = IsManagedRuntimeInstalled;
        var required = OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: external is null && !managedInstalled);
        var hardware = _hardware.Probe(_rootDir);
        return new LocalEnvironmentReport(
            external,
            installedButNotRunning,
            managedInstalled,
            hardware,
            required,
            // 读不到可用空间时不拦：宁可放行后在写入时失败，也不因为一个读数把路堵死
            hardware.TargetFreeBytes <= 0 || hardware.TargetFreeBytes >= required,
            // 读系统代理可能要问系统组件，放在这个后台探测里做，向导只读结果
            external is null && _server.CanUseProxy);
    }

    public async Task<LocalDeployResult> DeployAsync(
        IProgress<LocalDeployProgress>? progress, bool pullThroughProxy, CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            return await DeployCoreAsync(progress, pullThroughProxy, cancellationToken);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<LocalDeployResult> DeployCoreAsync(
        IProgress<LocalDeployProgress>? progress, bool pullThroughProxy, CancellationToken cancellationToken)
    {
        var report = await ProbeAsync(cancellationToken);
        if (!report.EnoughDiskSpace)
            throw new LocalSetupException(LocalSetupFailure.DiskSpace, "磁盘空间不足");

        Uri root;
        bool managed;
        // 这一轮自己拉起过进程的话，失败时要把服务收走——包括进来时服务已在跑、
        // 后来为了走代理又重启的那一次
        var launchesBefore = _server.LaunchCount;
        if (report.ExternalServer is { } external)
        {
            root = external.RootUrl;
            managed = false;
        }
        else
        {
            if (!report.ManagedRuntimeInstalled)
                await InstallRuntimeAsync(progress, cancellationToken);

            // 托管服务已在托管端口段上运行时优先复用同一端口：直接调 _findFreePort 会因为该端口
            // 正被自己监听而跳到下一个端口，导致无故重启，甚至在取消时把原本就正常在跑的服务停掉
            var port = _server.IsRunning &&
                       _server.Port is { } runningPort &&
                       OllamaRuntimePackage.IsManagedPort(runningPort)
                ? runningPort
                : _findFreePort(OllamaRuntimePackage.ManagedPortStart, OllamaRuntimePackage.ManagedPortCount);
            if (port == 0)
                throw new LocalSetupException(LocalSetupFailure.ServerStart, "没有可用的托管端口");

            progress?.Report(new LocalDeployProgress(LocalDeployStage.StartServer, null, null));
            try
            {
                // 托管服务平时只需要应答本机，一律按直连启动；只有用户点名要走系统代理拉模型，才带着代理启动
                root = await _server.EnsureStartedAsync(
                    OllamaRuntimePackage.RuntimeExePath(_rootDir),
                    OllamaRuntimePackage.ModelsDir(_rootDir),
                    port,
                    useProxy: pullThroughProxy,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new LocalSetupException(
                    LocalSetupFailure.ServerStart, "托管运行时启动失败", ex.Message);
            }

            managed = true;
        }

        try
        {
            if (!await _api.HasModelAsync(root, OllamaRuntimePackage.ModelTag, cancellationToken))
            {
                progress?.Report(new LocalDeployProgress(LocalDeployStage.DownloadModel, 0, null));
                try
                {
                    if (managed && !pullThroughProxy)
                        await PullModelDirectAsync(root, progress, cancellationToken);
                    else
                        // 用户点名走代理那一次是最后一招，不设停滞看门狗：拉多久由用户取消决定。
                        // 用户自己的 Ollama：它怎么出网是它的事，照直拉
                        await _api.PullAsync(root, OllamaRuntimePackage.ModelTag, pull => ReportPull(progress, pull), cancellationToken);
                }
                catch (Exception ex) when (ex is OllamaException or HttpRequestException or IOException)
                {
                    // 拉取途中与本机服务的连接断了，同样算模型下载失败，不让它落进兜底文案
                    throw new LocalSetupException(LocalSetupFailure.ModelPull, "模型下载失败", ex.Message);
                }
            }
        }
        catch
        {
            // 外部 Ollama 不是我们的，不动
            if (_server.LaunchCount != launchesBefore)
                _server.Stop();
            throw;
        }

        WarmUpInBackground(root, OllamaRuntimePackage.ModelTag);
        return new LocalDeployResult(
            OllamaRuntimePackage.LlmUri(root.Port), OllamaRuntimePackage.ModelTag, managed);
    }

    // 直连拉模型途中多久没有新进度就当直连不通。internal 非只读：单测缩短它
    internal static TimeSpan PullStallTimeout = TimeSpan.FromSeconds(90);

    private static void ReportPull(IProgress<LocalDeployProgress>? progress, OllamaPullProgress pull)
        => progress?.Report(new LocalDeployProgress(LocalDeployStage.DownloadModel, pull.Percent, pull.Status));

    /// <summary>
    /// 直连拉模型。走不走代理由用户在向导里决定，这里不替他切：直连报错就照实报失败，由向导给出下一步。
    /// 但有一种情形流不会报错、只是再没有新进度（网络被丢包）：到点当作直连不通，不能停在「正在下载」上。
    /// </summary>
    private async Task PullModelDirectAsync(
        Uri root, IProgress<LocalDeployProgress>? progress, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(PullStallTimeout);
        try
        {
            await _api.PullAsync(
                root, OllamaRuntimePackage.ModelTag,
                pull =>
                {
                    stall.CancelAfter(PullStallTimeout);
                    ReportPull(progress, pull);
                },
                stall.Token);
        }
        catch (OperationCanceledException) when (stall.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // 停滞没有原话可带，单独说清楚
            throw new LocalSetupException(
                LocalSetupFailure.ModelPull, "模型下载失败",
                AppLanguage.T(
                    "模型库直连长时间没有进度",
                    "The direct connection to the model library stopped making progress"));
        }
    }

    public async Task EnsureRunningForStartupAsync(
        Uri llmBaseUrl, string model, CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (OllamaRuntimePackage.TryGetRootUri(llmBaseUrl) is not { } root || root.Port <= 0)
                return;

            // 配置地址上已经有服务在答（用户自己的 Ollama 抢先起了，或上次没退干净被复用）：直接用
            if (await _api.ProbeAsync(root, cancellationToken) != null)
            {
                WarmUpInBackground(root, model);
                return;
            }

            // 只在托管端口段上代为拉起：配置地址若是手改到别处（例如自己那套 Ollama 的 11434），
            // 那里没在跑也不该由播放器去起——托管运行时的模型目录里未必有那个地址上原本可用的模型
            if (!OllamaRuntimePackage.IsManagedPort(root.Port))
            {
                Log.Debug(
                    "Configured local endpoint {Root} is outside the managed port range; the managed runtime is not started for it",
                    root);
                return;
            }

            var exePath = OllamaRuntimePackage.RuntimeExePath(_rootDir);
            if (!File.Exists(exePath))
            {
                Log.Warning(
                    "Managed Ollama runtime is missing at {Path}; AI features stay unavailable until it is set up again",
                    exePath);
                return;
            }

            // 启动自启不需要出网（要拉模型是向导的事）：一律直连，不占用户的代理流量
            await _server.EnsureStartedAsync(
                exePath, OllamaRuntimePackage.ModelsDir(_rootDir), root.Port, useProxy: false, cancellationToken);
            WarmUpInBackground(root, model);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public Task StopManagedServerAsync()
    {
        _server.Stop();
        return Task.CompletedTask;
    }

    public Task<long> GetManagedSizeBytesAsync(CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(_rootDir))
                    return 0L;
                // 文件可能在遍历途中被删（部署、清理并发）：跳过继续加
                return new DirectoryInfo(_rootDir)
                    .EnumerateFiles("*", SearchOption.AllDirectories)
                    .Sum(file =>
                    {
                        try { return file.Length; }
                        catch (FileNotFoundException) { return 0L; }
                        catch (IOException) { return 0L; }
                    });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0L;
            }
        }, cancellationToken);

    public async Task RemoveManagedRuntimeAsync(CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            _server.Stop();
            if (!Directory.Exists(_rootDir))
                return;

            try
            {
                await DeleteDirectoryWithRetryAsync(_rootDir, cancellationToken);
                Log.Information("Managed Ollama runtime removed from {Dir}", _rootDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalSetupException(LocalSetupFailure.RemoveFailed, "删除本地运行时失败", ex.Message);
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    // 进程刚停，或安全软件正在扫刚解出来的文件时，句柄与文件映射可能还没放干净：稍等再删
    private static async Task DeleteDirectoryWithRetryAsync(string dir, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 10)
            {
                await Task.Delay(300, cancellationToken);
            }
        }
    }

    public void Dispose()
    {
        // 子进程与 HttpClient 归各自的持有者管，这里没有需要释放的东西
    }

    private async Task InstallRuntimeAsync(
        IProgress<LocalDeployProgress>? progress, CancellationToken cancellationToken)
    {
        var partPath = OllamaRuntimePackage.ZipPartPath(_rootDir);
        var zipPath = OllamaRuntimePackage.ZipPath(_rootDir);

        // 上一轮在解压前被打断：包已经下好并改了名。校验通过就挪回断点文件的位置，下面的流程会直接解压，
        // 不再下一遍 1.7GB；校验不过的坏文件由校验那一步自己删掉（不符即删），照常重新下载——
        // 不会每次重试都先白算一遍哈希
        if (File.Exists(zipPath))
        {
            try
            {
                await ResumableDownloader.VerifyAsync(zipPath, _packageSize, _packageSha256, cancellationToken);
                File.Move(zipPath, partPath, overwrite: true);
            }
            catch (ChecksumMismatchException)
            {
            }
            catch (IOException)
            {
            }
        }

        progress?.Report(new LocalDeployProgress(LocalDeployStage.DownloadRuntime, 0, null));
        try
        {
            await _downloader.DownloadAsync(
                _downloadUri, partPath, _packageSize,
                download => progress?.Report(new LocalDeployProgress(
                    LocalDeployStage.DownloadRuntime, download.Percent, DescribeDownload(download))),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ChecksumMismatchException ex)
        {
            throw new LocalSetupException(LocalSetupFailure.ChecksumMismatch, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new LocalSetupException(LocalSetupFailure.Network, ex.Message);
        }

        progress?.Report(new LocalDeployProgress(LocalDeployStage.VerifyPackage, null, null));
        try
        {
            await ResumableDownloader.VerifyAsync(
                partPath, _packageSize, _packageSha256, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ChecksumMismatchException ex)
        {
            throw new LocalSetupException(LocalSetupFailure.ChecksumMismatch, ex.Message);
        }

        // 先解到旁边的临时目录，全部成功再换名：半截目录不会被当成「已安装」
        var runtimeDir = OllamaRuntimePackage.RuntimeDir(_rootDir);
        var stagingDir = runtimeDir + ".new";
        progress?.Report(new LocalDeployProgress(LocalDeployStage.ExtractRuntime, 0, null));
        try
        {
            File.Move(partPath, zipPath, overwrite: true);

            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            Directory.CreateDirectory(stagingDir);
            await SafeZipExtractor.ExtractAsync(
                zipPath, stagingDir,
                ratio => progress?.Report(new LocalDeployProgress(LocalDeployStage.ExtractRuntime, ratio, null)),
                cancellationToken);
            if (!File.Exists(Path.Combine(stagingDir, "ollama.exe")))
                throw new InvalidDataException("压缩包里没有 ollama.exe");

            // 正在跑的旧运行时先停掉，否则文件被占用、目录删不掉。刚停的进程和安全软件都可能还占着文件，稍等再删
            _server.Stop();
            if (Directory.Exists(runtimeDir))
                await DeleteDirectoryWithRetryAsync(runtimeDir, cancellationToken);
            Directory.Move(stagingDir, runtimeDir);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            // 校验值对得上却不该是这个内容：按「文件不对」处理，坏压缩包不留
            try { File.Delete(zipPath); } catch (IOException) { }
            throw new LocalSetupException(LocalSetupFailure.ChecksumMismatch, "压缩包内容与预期不符", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 整理下载文件或解压时写不进去：多半是空间在下载途中被别的东西占掉了，也可能是新文件正被安全软件占着。
            // 原因不止一种，不能一口咬定「磁盘空间不足」；补充信息带出去，用户和排查的人看得到真实原因
            throw new LocalSetupException(LocalSetupFailure.InstallFailed, "安装运行时失败", ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                    Directory.Delete(stagingDir, recursive: true);
            }
            // 清理失败不能盖住真正的原因（比如用户取消）；残留的临时目录下次解压前会再删一遍
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        try { File.Delete(zipPath); } catch (IOException) { }
    }

    // 速度与剩余时间：1.2 MB/s · 剩余约 6 分钟。刚起步算不出来时只报已下载的量；数字与单位不分语言
    internal static string DescribeDownload(DownloadProgress download)
    {
        var parts = new List<string>(2);
        if (download.BytesPerSecond > 0)
        {
            var mbPerSecond = download.BytesPerSecond / 1024 / 1024;
            parts.Add(mbPerSecond >= 1
                ? $"{mbPerSecond.ToString("0.#", CultureInfo.InvariantCulture)} MB/s"
                : $"{download.BytesPerSecond / 1024:0} KB/s");
        }
        if (download.Remaining is { } remaining)
        {
            var minutes = (int)Math.Ceiling(remaining.TotalMinutes);
            parts.Add(remaining.TotalHours >= 1
                ? AppLanguage.T(
                    $"剩余约 {remaining.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} 小时",
                    $"about {remaining.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} h left")
                : AppLanguage.T($"剩余约 {minutes} 分钟", $"about {minutes} min left"));
        }
        else
        {
            parts.Add(AppLanguage.T(
                $"已下载 {LocalRuntimeExpectation.Gb(download.BytesReceived)} GB",
                $"{LocalRuntimeExpectation.Gb(download.BytesReceived)} GB downloaded"));
        }
        return string.Join(" · ", parts);
    }

    // 预热只为省掉首次回复的加载时间；失败就失败，真正用到时照样会加载
    private void WarmUpInBackground(Uri root, string model)
        => _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                await _api.WarmUpAsync(root, model, timeout.Token);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Ollama warm-up did not complete for {Model}", model);
            }
        });
}
