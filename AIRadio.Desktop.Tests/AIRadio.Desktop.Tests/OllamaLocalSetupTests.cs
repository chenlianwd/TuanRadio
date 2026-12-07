using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 本地部署编排：探测三分支、复用外部服务不碰运行时包、全新安装的完整阶段序列、
// 断点续传、磁盘不足不放行、每一步失败后的清理、取消保留断点、启动自启、卸载。
// 下载源是内存里的一个小 zip（包参数经构造接缝传入），子进程用 cmd 桩，全程不联网。
public class OllamaLocalSetupTests
{
    private const int ManagedPort = OllamaRuntimePackage.ManagedPortStart;
    private const long PlentyOfDisk = 500L << 30;
    private static readonly Uri DownloadUri = new("https://example.test/pkg.zip");
    // 用例启动时的原始超时（本程序集禁用并行，取到的就是生产值），Fixture 释放时还原
    private static readonly TimeSpan OriginalRetryDelay = ResumableDownloader.RetryDelay;
    private static readonly TimeSpan OriginalReadyTimeout = OllamaManagedServer.ReadyTimeout;
    private static readonly TimeSpan OriginalPullStallTimeout = OllamaLocalSetup.PullStallTimeout;

    private sealed class FakeApi : IOllamaApiClient
    {
        /// <summary>11434 上的外部 Ollama（用户自己装的）。</summary>
        public OllamaServerInfo? External { get; set; }

        /// <summary>托管端口上有没有服务在答。</summary>
        public bool ManagedReady { get; set; }

        public HashSet<string> Models { get; } = new(StringComparer.Ordinal);

        /// <summary>替换拉取行为：参数是进度回调与调用方令牌（直连停滞时被取消的就是它）。</summary>
        public Func<Action<OllamaPullProgress>, CancellationToken, Task>? OnPull { get; set; }
        public int PullCalls { get; private set; }

        public Task<OllamaServerInfo?> ProbeAsync(Uri rootUrl, CancellationToken cancellationToken)
        {
            if (rootUrl.Port == OllamaRuntimePackage.DefaultExternalPort && External != null)
                return Task.FromResult<OllamaServerInfo?>(External);
            if (rootUrl.Port == ManagedPort && ManagedReady)
                return Task.FromResult<OllamaServerInfo?>(new OllamaServerInfo(rootUrl, "0.40.21"));
            return Task.FromResult<OllamaServerInfo?>(null);
        }

        public Task<bool> HasModelAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
            => Task.FromResult(Models.Contains(model));

        public async Task PullAsync(
            Uri rootUrl, string model, Action<OllamaPullProgress>? progress, CancellationToken cancellationToken)
        {
            PullCalls++;
            if (OnPull != null)
            {
                await OnPull(progress!, cancellationToken);
                return;
            }
            progress?.Invoke(new OllamaPullProgress(0.5, "pulling aaaa"));
            Models.Add(model);
            progress?.Invoke(new OllamaPullProgress(1, "success"));
        }

        public Task WarmUpAsync(Uri rootUrl, string model, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FakeHardware(long freeBytes) : IHardwareProbe
    {
        public HardwareSnapshot Probe(string targetDirectory)
            => new(
                [new VideoAdapterInfo("NVIDIA GeForce RTX 5060", VideoAdapterVendor.Nvidia, 8L << 30)],
                32L << 30,
                "C:",
                freeBytes);
    }

    /// <summary>认 Range 的假下载源，只提供一个内存里的 zip；可按请求序号插入故障。</summary>
    private sealed class RangeHandler(byte[] data) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string? LastRangeHeader { get; private set; }
        public Func<int, HttpResponseMessage?>? Respond { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Requests++;
            LastRangeHeader = request.Headers.Range?.ToString();
            if (Respond?.Invoke(index) is { } custom)
                return Task.FromResult(custom);

            var from = request.Headers.Range?.Ranges.FirstOrDefault()?.From is { } start ? (int)start : 0;
            var content = new ByteArrayContent(data[from..]);
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = content,
            };
            if (from > 0)
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(
                    from, data.Length - 1, data.Length);
            else
                content.Headers.ContentLength = data.Length;
            return Task.FromResult(response);
        }
    }

    private sealed class Recorder : IProgress<LocalDeployProgress>
    {
        public List<LocalDeployProgress> Items { get; } = new();
        public LocalDeployStage[] Stages => Items.Select(item => item.Stage).Distinct().ToArray();

        public void Report(LocalDeployProgress value) => Items.Add(value);
    }

    /// <summary>收到第一份带进度的下载报告就取消：模拟用户在下载途中点「取消」。</summary>
    private sealed class CancelOnFirstDownloadByte(CancellationTokenSource cts) : IProgress<LocalDeployProgress>
    {
        public LocalDeployProgress? FirstByte { get; private set; }

        public void Report(LocalDeployProgress value)
        {
            if (value.Stage == LocalDeployStage.DownloadRuntime && value.Percent is > 0)
            {
                FirstByte = value;
                cts.Cancel();
            }
        }
    }

    private static byte[] BuildPackageZip(bool withExecutable = true)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (withExecutable)
                Write(archive, "ollama.exe", "this is not a real executable, it is only a placeholder for tests");
            Write(archive, "lib/ollama/cpu.dll", new string('x', 40_000));
            Write(archive, "lib/ollama/gpu/cuda.dll", new string('y', 20_000));
        }
        return stream.ToArray();
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        using var entry = archive.CreateEntry(name).Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        entry.Write(bytes, 0, bytes.Length);
    }

    private static Process StartStub()
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 > nul")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            },
            EnableRaisingEvents = true,
        };
        process.Start();
        return process;
    }

    private static bool WaitForProcessExit(int pid, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly OllamaManagedServer _server;
        private readonly HttpClient _http;

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        public FakeApi Api { get; } = new();
        public RangeHandler Handler { get; }
        public OllamaLocalSetup Setup { get; }
        public bool OllamaInstalled { get; set; }
        public bool ServerRunning => _server.IsRunning;

        /// <summary>系统里配的代理；默认没有。</summary>
        public Uri? Proxy { get; set; }

        /// <summary>拉起桩进程之后托管端口才开始应答：用来验证「没人应答 → 拉起 → 就绪」这条真实顺序。</summary>
        public bool ReadyOnlyAfterLaunch { get; set; }

        // pid 而不是 Process：托管服务在停止时会释放 Process 对象，之后再访问属性会抛
        public List<int> LaunchedPids { get; } = new();
        public List<ProcessStartInfo> StartInfos { get; } = new();
        public byte[] Zip { get; }

        public Fixture(
            long freeBytes = PlentyOfDisk,
            string? packageSha256 = null,
            HttpStatusCode downloadStatus = HttpStatusCode.OK,
            bool packageWithoutExecutable = false,
            Func<int, int, int>? findFreePort = null)
        {
            Directory.CreateDirectory(Root);
            Zip = BuildPackageZip(withExecutable: !packageWithoutExecutable);
            Func<int, HttpResponseMessage?>? fault = downloadStatus == HttpStatusCode.OK
                ? null
                : _ => new HttpResponseMessage(downloadStatus);
            Handler = new RangeHandler(Zip) { Respond = fault };
            ResumableDownloader.RetryDelay = TimeSpan.FromMilliseconds(10);
            _http = new HttpClient(Handler) { Timeout = Timeout.InfiniteTimeSpan };
            _server = new OllamaManagedServer(Api, proxyResolver: () => Proxy, processFactory: info =>
            {
                StartInfos.Add(info);
                var process = StartStub();
                LaunchedPids.Add(process.Id);
                if (ReadyOnlyAfterLaunch)
                    Api.ManagedReady = true;
                return process;
            });
            Setup = new OllamaLocalSetup(
                Root,
                _server,
                Api,
                new FakeHardware(freeBytes),
                new ResumableDownloader(_http),
                isOllamaInstalled: () => OllamaInstalled,
                findFreePort: findFreePort ?? ((_, _) => ManagedPort),
                downloadUri: DownloadUri,
                packageSizeBytes: Zip.Length,
                packageSha256: packageSha256 ?? Convert.ToHexStringLower(SHA256.HashData(Zip)));
        }

        public void Dispose()
        {
            _server.Dispose();
            _http.Dispose();
            ResumableDownloader.RetryDelay = OriginalRetryDelay;
            OllamaManagedServer.ReadyTimeout = OriginalReadyTimeout;
            OllamaLocalSetup.PullStallTimeout = OriginalPullStallTimeout;
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Probe_DistinguishesRunningExternal_InstalledIdle_AndAbsent()
    {
        using var f = new Fixture();

        // 什么都没有：预算要把运行时也算进去
        var absent = await f.Setup.ProbeAsync(CancellationToken.None);
        Assert.Null(absent.ExternalServer);
        Assert.False(absent.InstalledButNotRunning);
        Assert.False(absent.ManagedRuntimeInstalled);
        Assert.Equal(OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: true), absent.RequiredFreeBytes);
        Assert.True(absent.EnoughDiskSpace);

        // 装过但没开
        f.OllamaInstalled = true;
        var idle = await f.Setup.ProbeAsync(CancellationToken.None);
        Assert.Null(idle.ExternalServer);
        Assert.True(idle.InstalledButNotRunning);

        // 正在运行：不算「装了没开」，预算只算模型
        f.Api.External = new OllamaServerInfo(OllamaRuntimePackage.RootUri(11434), "0.40.8");
        var running = await f.Setup.ProbeAsync(CancellationToken.None);
        Assert.Equal("0.40.8", running.ExternalServer!.Version);
        Assert.False(running.InstalledButNotRunning);
        Assert.Equal(OllamaRuntimePackage.RequiredFreeBytes(needsRuntime: false), running.RequiredFreeBytes);
    }

    [Fact]
    public async Task Probe_FlagsInsufficientDiskSpace()
    {
        using var f = new Fixture(freeBytes: 1L << 30);

        var report = await f.Setup.ProbeAsync(CancellationToken.None);

        Assert.False(report.EnoughDiskSpace);
        Assert.NotEmpty(report.Hardware.Adapters);
    }

    [Fact]
    public async Task Probe_ReportsWhetherAManagedPullCouldUseTheSystemProxy()
    {
        // 向导据此决定给不给「下载模型时使用系统代理」这个选项
        using var f = new Fixture();

        // 没有代理软件的机器：没有这个选项
        Assert.False((await f.Setup.ProbeAsync(CancellationToken.None)).SystemProxyAvailable);

        f.Proxy = new Uri("http://proxy.example:3128");
        Assert.True((await f.Setup.ProbeAsync(CancellationToken.None)).SystemProxyAvailable);

        // 复用用户自己的 Ollama：它怎么出网由它自己决定，这个选项不适用
        f.Api.External = new OllamaServerInfo(OllamaRuntimePackage.RootUri(11434), "0.40.8");
        Assert.False((await f.Setup.ProbeAsync(CancellationToken.None)).SystemProxyAvailable);
    }

    [Fact]
    public async Task Deploy_ReusesARunningExternalServer_AndNeverTouchesTheRuntimePackage()
    {
        using var f = new Fixture();
        f.Api.External = new OllamaServerInfo(OllamaRuntimePackage.RootUri(11434), "0.40.8");
        f.Api.Models.Add(OllamaRuntimePackage.ModelTag);
        var recorder = new Recorder();

        var result = await f.Setup.DeployAsync(recorder, pullThroughProxy: false, CancellationToken.None);

        Assert.Equal(new Uri("http://127.0.0.1:11434/v1"), result.LlmBaseUrl);
        Assert.Equal("qwen3.5:4b", result.Model);
        Assert.False(result.Managed, "别人的 Ollama 不归播放器托管，退出时不该去停它");
        Assert.Empty(recorder.Items);
        Assert.Equal(0, f.Handler.Requests);
        Assert.Empty(f.LaunchedPids);
        Assert.Equal(0, f.Api.PullCalls);
        Assert.False(f.Setup.IsManagedRuntimeInstalled);
    }

    [Fact]
    public async Task Deploy_ReusesExternalServer_ButPullsTheModelWhenItIsMissing()
    {
        using var f = new Fixture();
        f.Api.External = new OllamaServerInfo(OllamaRuntimePackage.RootUri(11434), "0.40.8");
        var recorder = new Recorder();

        var result = await f.Setup.DeployAsync(recorder, pullThroughProxy: false, CancellationToken.None);

        Assert.False(result.Managed);
        Assert.Equal(1, f.Api.PullCalls);
        Assert.Equal(new[] { LocalDeployStage.DownloadModel }, recorder.Stages);
        Assert.Equal(1, recorder.Items[^1].Percent);
        Assert.Equal(0, f.Handler.Requests);
    }

    [Fact]
    public async Task Deploy_ReusingTheUsersOwnOllama_IgnoresTheProxyChoice()
    {
        // 用户自己的 Ollama 怎么出网由它自己决定：勾了也不替它带代理，更不会去起托管服务
        using var f = new Fixture();
        f.Api.External = new OllamaServerInfo(OllamaRuntimePackage.RootUri(11434), "0.40.8");

        var result = await f.Setup.DeployAsync(null, pullThroughProxy: true, CancellationToken.None);

        Assert.False(result.Managed);
        Assert.Equal(1, f.Api.PullCalls);
        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Deploy_OnAMachineWithoutOllama_DownloadsExtractsStartsAndPulls()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        var recorder = new Recorder();

        var result = await f.Setup.DeployAsync(recorder, pullThroughProxy: false, CancellationToken.None);

        Assert.True(result.Managed);
        Assert.Equal(OllamaRuntimePackage.LlmUri(ManagedPort), result.LlmBaseUrl);
        Assert.Equal("qwen3.5:4b", result.Model);
        Assert.Equal(
            new[]
            {
                LocalDeployStage.DownloadRuntime,
                LocalDeployStage.VerifyPackage,
                LocalDeployStage.ExtractRuntime,
                LocalDeployStage.StartServer,
                LocalDeployStage.DownloadModel,
            },
            recorder.Stages);
        Assert.True(f.Setup.IsManagedRuntimeInstalled);
        Assert.True(File.Exists(Path.Combine(OllamaRuntimePackage.RuntimeDir(f.Root), "lib", "ollama", "cpu.dll")));
        // 压缩包、断点文件、临时目录都不留
        Assert.Empty(Directory.GetFileSystemEntries(OllamaRuntimePackage.DownloadsDir(f.Root)));
        Assert.False(Directory.Exists(OllamaRuntimePackage.RuntimeDir(f.Root) + ".new"));

        var download = recorder.Items.Where(item => item.Stage == LocalDeployStage.DownloadRuntime).ToList();
        Assert.Equal(0, download[0].Percent);
        Assert.Equal(1, download[^1].Percent);
        Assert.Equal(1, recorder.Items[^1].Percent);

        var startInfo = Assert.Single(f.StartInfos);
        Assert.Equal("serve", startInfo.Arguments);
        Assert.Equal($"127.0.0.1:{ManagedPort}", startInfo.Environment["OLLAMA_HOST"]);
        Assert.Equal(OllamaRuntimePackage.ModelsDir(f.Root), startInfo.Environment["OLLAMA_MODELS"]);
    }

    [Fact]
    public async Task Deploy_ResumesAPartiallyDownloadedPackage()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        var half = f.Zip.Length / 2;
        var partPath = OllamaRuntimePackage.ZipPartPath(f.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        await File.WriteAllBytesAsync(partPath, f.Zip[..half]);

        await f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None);

        Assert.Equal($"bytes={half}-", f.Handler.LastRangeHeader);
        Assert.True(f.Setup.IsManagedRuntimeInstalled);
    }

    [Fact]
    public async Task Deploy_SkipsTheDownload_WhenTheManagedRuntimeIsAlreadyInstalled()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        Directory.CreateDirectory(OllamaRuntimePackage.RuntimeDir(f.Root));
        await File.WriteAllTextAsync(OllamaRuntimePackage.RuntimeExePath(f.Root), "already here");
        var recorder = new Recorder();

        var result = await f.Setup.DeployAsync(recorder, pullThroughProxy: false, CancellationToken.None);

        Assert.True(result.Managed);
        Assert.Equal(0, f.Handler.Requests);
        Assert.Equal(new[] { LocalDeployStage.StartServer, LocalDeployStage.DownloadModel }, recorder.Stages);
    }

    [Fact]
    public async Task Deploy_WhenNoManagedPortIsFree_ReportsServerStart_AndStartsNothing()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        var setup = new OllamaLocalSetup(
            f.Root, new OllamaManagedServer(f.Api), f.Api, new FakeHardware(PlentyOfDisk),
            new ResumableDownloader(new HttpClient(f.Handler)), () => false, (_, _) => 0,
            DownloadUri, f.Zip.Length, Convert.ToHexStringLower(SHA256.HashData(f.Zip)));

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ServerStart, ex.Failure);
        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Deploy_ReusesTheDownloadedPackage_LeftBehindByAnInterruptedExtraction()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        // 解压前被打断的那一轮：包已下好、已改名，没来得及解压
        Directory.CreateDirectory(OllamaRuntimePackage.DownloadsDir(f.Root));
        await File.WriteAllBytesAsync(OllamaRuntimePackage.ZipPath(f.Root), f.Zip);

        await f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None);

        Assert.Equal(0, f.Handler.Requests);
        Assert.True(f.Setup.IsManagedRuntimeInstalled);
        Assert.False(File.Exists(OllamaRuntimePackage.ZipPath(f.Root)));
    }

    [Fact]
    public async Task Deploy_WhenTheLeftoverPackageIsCorrupt_DownloadsItAgain()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        Directory.CreateDirectory(OllamaRuntimePackage.DownloadsDir(f.Root));
        await File.WriteAllBytesAsync(OllamaRuntimePackage.ZipPath(f.Root), new byte[100]);

        await f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None);

        Assert.Equal(1, f.Handler.Requests);
        Assert.Null(f.Handler.LastRangeHeader);
        Assert.True(f.Setup.IsManagedRuntimeInstalled);
    }

    [Fact]
    public async Task Deploy_WhenThePackageHasNoExecutable_ReportsChecksum_AndLeavesNothingBehind()
    {
        // 校验值对得上、内容却不对：只可能是清单填错了。坏包不能留，更不能被当成已安装
        using var f = new Fixture(packageWithoutExecutable: true);
        f.Api.ManagedReady = true;

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ChecksumMismatch, ex.Failure);
        Assert.False(f.Setup.IsManagedRuntimeInstalled);
        Assert.False(File.Exists(OllamaRuntimePackage.ZipPath(f.Root)));
        Assert.False(Directory.Exists(OllamaRuntimePackage.RuntimeDir(f.Root) + ".new"));
        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Deploy_LeavesNoCorruptLeftoverPackageBehind_WhenTheRetryDownloadFails()
    {
        // 坏包由校验那一步删掉（不符即删）。这一条把它钉在编排层面：这一轮下载又失败之后，坏包不能还在，
        // 否则用户下次重试时又得先对它白算一遍哈希
        using var f = new Fixture(downloadStatus: HttpStatusCode.ServiceUnavailable);
        Directory.CreateDirectory(OllamaRuntimePackage.DownloadsDir(f.Root));
        await File.WriteAllBytesAsync(OllamaRuntimePackage.ZipPath(f.Root), new byte[100]);

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.Network, ex.Failure);
        Assert.False(File.Exists(OllamaRuntimePackage.ZipPath(f.Root)));
    }

    [Fact]
    public async Task Deploy_WhenRuntimeFilesCannotBeWritten_ReportsInstallFailure_NotDiskSpace()
    {
        // 解压目录的位置被一个同名文件占着：这是「文件写不进去」，不是「磁盘空间不足」。
        // 说成空间不足，用户照着提示去清理永远无效；真实原因要随补充信息带出去
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        await File.WriteAllTextAsync(OllamaRuntimePackage.RuntimeDir(f.Root) + ".new", "occupied");

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.InstallFailed, ex.Failure);
        Assert.False(string.IsNullOrWhiteSpace(ex.Detail));
        Assert.False(f.Setup.IsManagedRuntimeInstalled);
        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Deploy_RetriesDeletingTheOldRuntimeDirectory_WhileAFileIsStillHeld()
    {
        // 旧运行时目录里缺了可执行文件（残留），要重新解压。目录里有个文件被别的程序短暂占着
        // （进程刚停、安全软件在扫新文件）：稍等再删，不该直接报失败
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        var oldDir = OllamaRuntimePackage.RuntimeDir(f.Root);
        Directory.CreateDirectory(Path.Combine(oldDir, "lib", "ollama"));
        var heldPath = Path.Combine(oldDir, "lib", "ollama", "stale.dll");
        await File.WriteAllTextAsync(heldPath, "stale");
        using var held = new FileStream(heldPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var releaser = Task.Run(async () => { await Task.Delay(900); held.Dispose(); });

        await f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None);

        await releaser;
        Assert.True(f.Setup.IsManagedRuntimeInstalled);
        Assert.False(File.Exists(heldPath));
        Assert.Equal(1, f.Api.PullCalls);
    }

    [Fact]
    public async Task Deploy_RefusesOnLowDiskSpace_BeforeTouchingTheNetwork()
    {
        using var f = new Fixture(freeBytes: 1L << 30);
        f.Api.ManagedReady = true;

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.DiskSpace, ex.Failure);
        Assert.Equal(0, f.Handler.Requests);
        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Deploy_WhenTheDownloadKeepsFailing_ReportsNetworkFailure_AndStartsNothing()
    {
        using var f = new Fixture(downloadStatus: HttpStatusCode.ServiceUnavailable);

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.Network, ex.Failure);
        Assert.Equal(1 + ResumableDownloader.MaxConsecutiveFailures, f.Handler.Requests);
        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Deploy_WhenThePackageFailsVerification_ReportsChecksum_AndLeavesNoBadFileBehind()
    {
        using var f = new Fixture(packageSha256: new string('0', 64));
        f.Api.ManagedReady = true;

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ChecksumMismatch, ex.Failure);
        Assert.Empty(f.LaunchedPids);
        Assert.False(f.Setup.IsManagedRuntimeInstalled);
        // 坏文件留着的话，重试会被当成「已经下完」
        Assert.False(File.Exists(OllamaRuntimePackage.ZipPartPath(f.Root)));
    }

    [Fact]
    public async Task Deploy_WhenTheServerNeverBecomesReady_ReportsServerStart_AndKeepsTheDownloadedRuntime()
    {
        OllamaManagedServer.ReadyTimeout = TimeSpan.FromMilliseconds(300);
        using var f = new Fixture();

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ServerStart, ex.Failure);
        Assert.False(string.IsNullOrEmpty(ex.Detail));
        Assert.True(WaitForProcessExit(Assert.Single(f.LaunchedPids), 5000), "就绪不了的进程必须收走");
        Assert.False(f.ServerRunning);
        // 运行时已经下好了：重试不该再下 1.7GB
        Assert.True(f.Setup.IsManagedRuntimeInstalled);
    }

    [Fact]
    public async Task Deploy_WhenTheModelPullFails_StopsTheServerStartedHere_AndKeepsTheRuntime()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        f.Api.OnPull = (_, _) => throw new OllamaException("pull model manifest: file does not exist");

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ModelPull, ex.Failure);
        // 服务端原话要能到界面上
        Assert.Equal("pull model manifest: file does not exist", ex.Detail);
        Assert.False(f.ServerRunning);
        Assert.True(WaitForProcessExit(Assert.Single(f.LaunchedPids), 5000), "失败后不留着进程占显存和端口");
        Assert.True(f.Setup.IsManagedRuntimeInstalled);
    }

    [Fact]
    public async Task Deploy_PullsTheModelDirectly_EvenWhenASystemProxyIsConfigured()
    {
        // 走不走代理由用户决定：系统里配了代理也不默认交给托管服务（代理流量可能是付费的）
        using var f = new Fixture();
        f.Proxy = new Uri("http://proxy.example:3128");
        f.Api.ManagedReady = true;

        await f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None);

        // 交给托管服务的环境里代理变量是空值（空值等于没设）：没勾就直连，继承自播放器进程的也不带走
        Assert.Equal(string.Empty, Assert.Single(f.StartInfos).Environment["HTTPS_PROXY"]);
        Assert.Equal(1, f.Api.PullCalls);
        Assert.Contains(OllamaRuntimePackage.ModelTag, f.Api.Models);
    }

    [Fact]
    public async Task Deploy_WhenTheDirectPullFails_AndAProxyExists_ReportsTheFailure_WithoutSwitchingToIt()
    {
        // 播放器不替用户切代理：直连报错就照实报失败，由向导告诉用户可以勾选代理后重试
        using var f = new Fixture();
        f.Proxy = new Uri("http://proxy.example:3128");
        f.Api.ManagedReady = true;
        f.Api.OnPull = (_, _) => throw new OllamaException("pull model manifest: dial tcp: i/o timeout");

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ModelPull, ex.Failure);
        Assert.Equal(1, f.Api.PullCalls);
        var startInfo = Assert.Single(f.StartInfos);
        Assert.Equal(string.Empty, startInfo.Environment["HTTPS_PROXY"]);
        Assert.False(f.ServerRunning);
    }

    [Fact]
    public async Task Deploy_WhenTheUserOptsIntoTheProxy_StartsTheServerWithIt_AndPullsOnce()
    {
        // 用户在向导里勾了「使用系统代理」：托管服务一开始就带着代理启动，不再先试直连
        using var f = new Fixture();
        f.Proxy = new Uri("http://proxy.example:3128");
        f.Api.ManagedReady = true;

        var result = await f.Setup.DeployAsync(null, pullThroughProxy: true, CancellationToken.None);

        Assert.True(result.Managed);
        Assert.Equal("http://proxy.example:3128", Assert.Single(f.StartInfos).Environment["HTTPS_PROXY"]);
        Assert.Equal(1, f.Api.PullCalls);
        Assert.Contains(OllamaRuntimePackage.ModelTag, f.Api.Models);
    }

    [Fact]
    public async Task Deploy_ThroughTheProxy_HasNoStallWatchdog_BecauseTheUserChoseThisRoute()
    {
        // 用户点名走代理是最后一招：慢也要拉完，拉多久由用户取消决定，不再按「没有新进度」替他判失败。
        // 看门狗若也管这一段，200 毫秒后就会变成「模型下载失败」；这里要一直等到用例自己叫停
        OllamaLocalSetup.PullStallTimeout = TimeSpan.FromMilliseconds(200);
        using var f = new Fixture();
        f.Proxy = new Uri("http://proxy.example:3128");
        f.Api.ManagedReady = true;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        f.Api.OnPull = async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: true, guard.Token));

        Assert.False(f.ServerRunning);
    }

    [Fact]
    public async Task Deploy_WhenTheDirectPullStalls_AndAProxyExists_ReportsTheFailure_WithoutSwitchingToIt()
    {
        // 直连途中被丢包：流不会报错，只是再没有新进度。到点当作直连不通，同样不替用户切到代理
        OllamaLocalSetup.PullStallTimeout = TimeSpan.FromMilliseconds(200);
        using var f = new Fixture();
        f.Proxy = new Uri("http://proxy.example:3128");
        f.Api.ManagedReady = true;
        // 调用方令牌只做兜底：看门狗若不生效，用例在 10 秒后以取消异常失败，而不是挂死
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        f.Api.OnPull = async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token);

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, guard.Token));

        Assert.Equal(LocalSetupFailure.ModelPull, ex.Failure);
        Assert.Equal("模型库直连长时间没有进度", ex.Detail);
        Assert.Equal(1, f.Api.PullCalls);
        Assert.Single(f.StartInfos);
        Assert.False(f.ServerRunning);
    }

    [Fact]
    public async Task Deploy_WhenTheDirectPullStalls_AndThereIsNoProxy_ReportsModelPullFailure()
    {
        // 流不会报错、只是再没有新进度：到点照实报「模型下载失败」，不停在「正在下载 AI 模型」上
        OllamaLocalSetup.PullStallTimeout = TimeSpan.FromMilliseconds(200);
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        f.Api.OnPull = async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token);

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, guard.Token));

        Assert.Equal(LocalSetupFailure.ModelPull, ex.Failure);
        Assert.Equal(1, f.Api.PullCalls);
        Assert.False(f.ServerRunning);
    }

    [Fact]
    public async Task Deploy_WhenTheDirectPullDrops_AndThereIsNoProxy_ReportsTheOriginalMessage()
    {
        // 不是停滞而是连接被断开：带出的必须是系统的原话，不能套「长时间没有进度」
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        f.Api.OnPull = (_, _) => throw new HttpRequestException("connection refused");

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ModelPull, ex.Failure);
        Assert.Equal("connection refused", ex.Detail);
        Assert.False(f.ServerRunning);
    }

    [Fact]
    public async Task Deploy_WhenThePullThroughTheProxyFails_StopsTheServerThatWasRestartedHere()
    {
        // 进来时服务已经在跑（应用启动时拉起的，不带代理）；用户点名走代理后，它被换成带代理的重启了一次。
        // 重启的那个也是这一轮拉起的，失败后同样要收走，不能因为「进来时就在跑」而留下
        using var f = new Fixture { ReadyOnlyAfterLaunch = true, Proxy = new Uri("http://proxy.example:3128") };
        Directory.CreateDirectory(OllamaRuntimePackage.RuntimeDir(f.Root));
        await File.WriteAllTextAsync(OllamaRuntimePackage.RuntimeExePath(f.Root), "placeholder");
        await f.Setup.EnsureRunningForStartupAsync(OllamaRuntimePackage.LlmUri(ManagedPort), "qwen3.5:4b", CancellationToken.None);
        Assert.True(f.ServerRunning);
        Assert.Equal(string.Empty, Assert.Single(f.StartInfos).Environment["HTTPS_PROXY"]);
        f.Api.OnPull = (_, _) => throw new OllamaException("pull model manifest: file does not exist");

        await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: true, CancellationToken.None));

        Assert.Equal(2, f.LaunchedPids.Count);
        Assert.Equal("http://proxy.example:3128", f.StartInfos[1].Environment["HTTPS_PROXY"]);
        Assert.False(f.ServerRunning);
        Assert.All(f.LaunchedPids, pid => Assert.True(WaitForProcessExit(pid, 5000), "失败后不留着进程占端口"));
    }

    [Fact]
    public async Task Deploy_WhenThePullThroughTheProxyDrops_TheConnection_ReportsModelPullFailure()
    {
        // 走代理这一次失败同样归成「模型下载失败」，带上原话
        using var f = new Fixture();
        f.Proxy = new Uri("http://proxy.example:3128");
        f.Api.ManagedReady = true;
        f.Api.OnPull = (_, _) => throw new IOException("connection reset by peer");

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: true, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ModelPull, ex.Failure);
        Assert.Equal("connection reset by peer", ex.Detail);
        Assert.Equal(1, f.Api.PullCalls);
        Assert.False(f.ServerRunning);
    }

    [Fact]
    public async Task Deploy_ReusesExternalServer_ReportsModelPullFailure_WhenTheConnectionDrops()
    {
        // 用户自己的 Ollama 在拉取途中断了连接：归类要和别的拉取失败一致，且不去动托管服务
        using var f = new Fixture();
        f.Api.External = new OllamaServerInfo(OllamaRuntimePackage.RootUri(11434), "0.40.8");
        f.Api.OnPull = (_, _) => throw new IOException("connection reset by peer");

        var ex = await Assert.ThrowsAsync<LocalSetupException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None));

        Assert.Equal(LocalSetupFailure.ModelPull, ex.Failure);
        Assert.Equal("connection reset by peer", ex.Detail);
        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Deploy_CancelledDuringDownload_KeepsThePartialFile_AndStartsNothing()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        using var cts = new CancellationTokenSource();
        var recorder = new CancelOnFirstDownloadByte(cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => f.Setup.DeployAsync(recorder, pullThroughProxy: false, cts.Token));

        Assert.NotNull(recorder.FirstByte);
        Assert.Empty(f.LaunchedPids);
        Assert.False(f.Setup.IsManagedRuntimeInstalled);
        // 已下载的部分留着，下次从断点继续
        Assert.Equal(f.Zip.Length, new FileInfo(OllamaRuntimePackage.ZipPartPath(f.Root)).Length);
    }

    [Fact]
    public async Task EnsureRunningForStartup_DoesNothing_WhenTheConfiguredAddressAlreadyAnswers()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;

        await f.Setup.EnsureRunningForStartupAsync(OllamaRuntimePackage.LlmUri(ManagedPort), "qwen3.5:4b", CancellationToken.None);

        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task EnsureRunningForStartup_LaunchesTheManagedRuntime_WhenNothingAnswers()
    {
        // 启动自启不需要出网：系统里配了代理也不交给它，不占用户的代理流量
        using var f = new Fixture { ReadyOnlyAfterLaunch = true, Proxy = new Uri("http://proxy.example:3128") };
        Directory.CreateDirectory(OllamaRuntimePackage.RuntimeDir(f.Root));
        await File.WriteAllTextAsync(OllamaRuntimePackage.RuntimeExePath(f.Root), "placeholder");

        await f.Setup.EnsureRunningForStartupAsync(OllamaRuntimePackage.LlmUri(ManagedPort), "qwen3.5:4b", CancellationToken.None);

        var startInfo = Assert.Single(f.StartInfos);
        Assert.Equal($"127.0.0.1:{ManagedPort}", startInfo.Environment["OLLAMA_HOST"]);
        Assert.Equal(string.Empty, startInfo.Environment["HTTPS_PROXY"]);
        Assert.True(f.ServerRunning);
    }

    [Theory]
    // 云端地址不归本地部署管；运行时被手动删掉：只记日志，界面表现为连接失败
    [InlineData("https://api.openai.com/v1")]
    [InlineData("http://127.0.0.1:11440/v1")]
    public async Task EnsureRunningForStartup_DoesNothing_ForCloudAddressesOrMissingRuntime(string llmBaseUrl)
    {
        using var f = new Fixture();

        await f.Setup.EnsureRunningForStartupAsync(new Uri(llmBaseUrl), "qwen3.5:4b", CancellationToken.None);

        Assert.Empty(f.LaunchedPids);
    }

    [Theory]
    // 用户把地址手改成托管端口段之外（典型是自己那套 Ollama 的 11434）：没在跑也不代为拉起
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("http://127.0.0.1:11439/v1")]
    [InlineData("http://127.0.0.1:11460/v1")]
    public async Task EnsureRunningForStartup_DoesNotStartTheManagedRuntime_OutsideTheManagedPortRange(string llmBaseUrl)
    {
        using var f = new Fixture { ReadyOnlyAfterLaunch = true };
        Directory.CreateDirectory(OllamaRuntimePackage.RuntimeDir(f.Root));
        await File.WriteAllTextAsync(OllamaRuntimePackage.RuntimeExePath(f.Root), "placeholder");

        await f.Setup.EnsureRunningForStartupAsync(new Uri(llmBaseUrl), "qwen3.5:4b", CancellationToken.None);

        Assert.Empty(f.LaunchedPids);
    }

    [Fact]
    public async Task Remove_StopsTheServer_AndDeletesTheWholeDirectory()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        await f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None);
        Assert.True(f.ServerRunning);

        await f.Setup.RemoveManagedRuntimeAsync(CancellationToken.None);

        Assert.False(Directory.Exists(f.Root));
        Assert.False(f.Setup.IsManagedRuntimeInstalled);
        Assert.False(f.ServerRunning);
        Assert.True(WaitForProcessExit(Assert.Single(f.LaunchedPids), 5000));
    }

    [Fact]
    public async Task Remove_WhenNothingIsInstalled_DoesNotThrow()
    {
        using var f = new Fixture();

        await f.Setup.RemoveManagedRuntimeAsync(CancellationToken.None);

        Assert.False(Directory.Exists(f.Root));
    }

    [Fact]
    public async Task GetManagedSize_SumsEveryFileUnderTheRoot()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.Combine(f.Root, "models", "blobs", "sha256-abc"));
        Directory.CreateDirectory(Path.Combine(f.Root, "runtime"));
        await File.WriteAllBytesAsync(Path.Combine(f.Root, "models", "blobs", "sha256-abc", "x"), new byte[3000]);
        await File.WriteAllBytesAsync(Path.Combine(f.Root, "runtime", "ollama.exe"), new byte[500]);

        Assert.Equal(3500, await f.Setup.GetManagedSizeBytesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetManagedSize_IsZero_WhenNothingWasEverInstalled()
    {
        using var f = new Fixture();

        Assert.Equal(0, await f.Setup.GetManagedSizeBytesAsync(CancellationToken.None));
    }

    [Fact]
    public void DescribeDownload_ShowsSpeedAndRemainingTime()
    {
        // 数字与单位在两种界面语言下相同；整句文案随语言生成，不在单测里锚定
        var withEstimate = OllamaLocalSetup.DescribeDownload(new DownloadProgress(
            BytesReceived: 600L << 20,
            TotalBytes: OllamaRuntimePackage.SizeBytes,
            Percent: 0.3,
            BytesPerSecond: 1.5 * 1024 * 1024,
            Remaining: TimeSpan.FromMinutes(6)));

        Assert.Contains("1.5 MB/s", withEstimate);
        Assert.Contains("6", withEstimate);
    }

    [Fact]
    public void DescribeDownload_ShowsKilobytesPerSecondOnASlowLine()
    {
        var slow = OllamaLocalSetup.DescribeDownload(new DownloadProgress(
            1, OllamaRuntimePackage.SizeBytes, 0, 300 * 1024, TimeSpan.FromMinutes(59)));

        Assert.Contains("300 KB/s", slow);
        Assert.Contains("59", slow);
    }

    [Fact]
    public void DescribeDownload_SwitchesToHours_WhenMoreThanAnHourRemains()
    {
        var verySlow = OllamaLocalSetup.DescribeDownload(new DownloadProgress(
            1, OllamaRuntimePackage.SizeBytes, 0, 100 * 1024, TimeSpan.FromMinutes(150)));

        // 「150 分钟」不如「2.5 小时」直观
        Assert.Contains("2.5", verySlow);
    }

    [Fact]
    public void DescribeDownload_ShowsTheDownloadedAmount_WhenNoEstimateIsPossibleYet()
    {
        var justStarted = OllamaLocalSetup.DescribeDownload(
            new DownloadProgress(2L << 30, OllamaRuntimePackage.SizeBytes, 1, 0, null));

        Assert.Contains("2.0 GB", justStarted);
    }

    [Fact]
    public async Task Deploy_ReusesRunningManagedPort_EvenWhenPortFinderWouldSkipIt_AndCancellationLeavesItRunning()
    {
        // 真实 PortFinder 在 11440 正被托管服务自身监听时会跳过它返回 11441；
        // DeployAsync 必须优先复用当前已运行的托管端口，不无故重启，且取消拉模型时不把原有服务停掉
        var portFinderCalls = 0;
        using var f = new Fixture(
            findFreePort: (_, _) =>
            {
                portFinderCalls++;
                return ManagedPort + 1;
            })
        {
            ReadyOnlyAfterLaunch = true,
        };
        Directory.CreateDirectory(OllamaRuntimePackage.RuntimeDir(f.Root));
        await File.WriteAllTextAsync(OllamaRuntimePackage.RuntimeExePath(f.Root), "placeholder");
        await f.Setup.EnsureRunningForStartupAsync(OllamaRuntimePackage.LlmUri(ManagedPort), "qwen3.5:4b", CancellationToken.None);
        Assert.True(f.ServerRunning);
        Assert.Single(f.LaunchedPids);

        using var cts = new CancellationTokenSource();
        f.Api.OnPull = (_, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => f.Setup.DeployAsync(null, pullThroughProxy: false, cts.Token));

        Assert.Equal(0, portFinderCalls);
        Assert.Single(f.LaunchedPids);
        Assert.True(f.ServerRunning);
    }

    [Fact]
    public async Task DeployAndRemove_AreSerialized_SoRemoveWaitsUntilDeployFinishes()
    {
        using var f = new Fixture();
        f.Api.ManagedReady = true;
        var enteredPull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Api.OnPull = async (_, _) =>
        {
            enteredPull.TrySetResult();
            await allowFinish.Task;
            f.Api.Models.Add(OllamaRuntimePackage.ModelTag);
        };

        var deployTask = f.Setup.DeployAsync(null, pullThroughProxy: false, CancellationToken.None);
        await enteredPull.Task;

        var removeTask = f.Setup.RemoveManagedRuntimeAsync(CancellationToken.None);
        await Task.Delay(80);
        // 部署尚未退出前，卸载必须等待门控，不得中途删掉正在使用的目录
        Assert.False(removeTask.IsCompleted);
        Assert.True(f.Setup.IsManagedRuntimeInstalled);

        allowFinish.TrySetResult();
        await deployTask;
        await removeTask;

        Assert.False(f.Setup.IsManagedRuntimeInstalled);
        Assert.False(f.ServerRunning);
    }
}
