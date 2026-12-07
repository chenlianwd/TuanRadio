using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 播放器自己拉起的 <c>ollama serve</c>：固定用独立端口与独立模型目录，与用户自己装的 Ollama 互不干扰。
/// 治理方式照 MusicApiServer：启动互斥、就绪探测、绑定 kill-on-close 作业对象、
/// 释放时先关作业句柄再后台 Kill（关闭线程绝不同步 Kill 整棵进程树）。
/// 进程意外退出后清掉记录，下次确保运行时会重新拉起。
/// </summary>
internal sealed class OllamaManagedServer : IDisposable
{
    // internal 非只读：单测缩短它，避免为「始终就绪不了」的分支等满 15 秒
    internal static TimeSpan ReadyTimeout = TimeSpan.FromSeconds(15);

    private readonly IOllamaApiClient _api;
    private readonly Func<Uri?> _proxyResolver;
    private readonly Func<ProcessStartInfo, Process>? _processFactory;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly object _processGate = new();
    private Process? _process;
    private KillOnCloseJob? _childJob;
    private int _disposed;
    // 在跑的进程带没带代理：同一个端口换了这个设置要重启才生效
    private bool _runningUseProxy;

    public OllamaManagedServer(
        IOllamaApiClient api,
        Func<Uri?>? proxyResolver = null,
        Func<ProcessStartInfo, Process>? processFactory = null)
    {
        _api = api;
        _proxyResolver = proxyResolver ?? ResolveSystemProxy;
        _processFactory = processFactory;
    }

    public bool IsRunning
    {
        get
        {
            lock (_processGate)
            {
                try { return _process is { HasExited: false }; }
                catch { return false; }
            }
        }
    }

    /// <summary>当前在跑的托管服务端口；没在跑时为 null。</summary>
    public int? Port { get; private set; }

    /// <summary>系统里有没有可交给子进程的代理。</summary>
    public bool CanUseProxy => _proxyResolver() != null;

    /// <summary>累计拉起过几个进程。调用方拿前后值一比，就知道「这一轮有没有自己拉起进程」。</summary>
    public int LaunchCount { get; private set; }

    /// <summary>
    /// 确保托管服务在 port 上就绪，返回根地址。已在跑、端口与代理设置都一致时直接返回。
    /// useProxy 决定把不把系统代理交给子进程：托管服务平时只需要应答本机，一律按直连启动。
    /// 只有用户点名要走系统代理拉模型时才带上——代理流量可能是付费的，走不走由用户决定，播放器不替他切。
    /// </summary>
    public async Task<Uri> EnsureStartedAsync(
        string exePath, string modelsDir, int port, bool useProxy, CancellationToken cancellationToken)
    {
        await _startGate.WaitAsync(cancellationToken);
        // 本轮是不是自己拉起的进程：只有自己拉的才归自己收。进来时就在跑的服务（应用启动时拉起的）
        // 被调用方的取消波及，不能跟着一起停掉
        var launchedHere = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var root = OllamaRuntimePackage.RootUri(port);
            if (Port == port && _runningUseProxy == useProxy && IsRunning &&
                await _api.ProbeAsync(root, cancellationToken) != null)
                return root;

            // 端口或代理设置不同，或进程还在但答不上话：先收干净再拉
            Stop();

            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "serve",
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // 服务端输出 UTF-8；不声明则按系统 ANSI 代码页解码出乱码
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var (name, value) in BuildEnvironment(port, modelsDir, useProxy ? _proxyResolver() : null))
                startInfo.Environment[name] = value;

            Process process;
            bool jobCreated;
            bool jobAssigned = false;
            lock (_processGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                process = Launch(startInfo);
                _process = process;
                Port = port;
                _runningUseProxy = useProxy;
                LaunchCount++;
                launchedHere = true;
                // 在同一把锁里建作业对象并绑定，防止 Dispose 在刚拉起后穿插进来导致新作业句柄泄漏
                var job = _childJob ??= KillOnCloseJob.TryCreate();
                jobCreated = job != null;
                if (job != null)
                    jobAssigned = job.TryAssign(process);
            }

            // 强杀（停止调试/任务管理器）不再留孤儿：作业对象 kill-on-close 绑定父子生命周期；
            // 创建/绑定失败仅降级（可留孤儿），不阻断启动
            if (!jobCreated)
                Log.Warning("Managed Ollama server could not create a kill-on-close job; force-killing the app may leave an orphan process");
            else if (!jobAssigned)
                Log.Warning("Managed Ollama server process could not be bound to the parent lifetime job");
            process.Exited += OnProcessExited;

            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < ReadyTimeout)
            {
                if (await _api.ProbeAsync(root, cancellationToken) is { } info)
                {
                    Log.Information("Managed Ollama server ready on port {Port} (version {Version})", port, info.Version);
                    return root;
                }
                if (HasExited(process))
                    break;
                await Task.Delay(250, cancellationToken);
            }

            Stop();
            // 这句话会作为失败原因显示在向导里，随界面语言
            throw new TimeoutException(AppLanguage.T(
                $"本地运行时在 {ReadyTimeout.TotalSeconds:0} 秒内没有就绪",
                $"The local runtime did not become ready within {ReadyTimeout.TotalSeconds:0} seconds"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (launchedHere)
                Stop();
            throw;
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// 子进程的环境变量。Ollama 只认环境变量，不读系统代理设置。
    /// 不带代理时要把继承来的代理变量清空：子进程默认继承本进程的整套环境变量。
    /// </summary>
    internal static IReadOnlyDictionary<string, string> BuildEnvironment(int port, string modelsDir, Uri? proxy)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OLLAMA_HOST"] = $"127.0.0.1:{port}",
            ["OLLAMA_MODELS"] = modelsDir,
            ["OLLAMA_NO_CLOUD"] = "1",
            ["OLLAMA_KEEP_ALIVE"] = OllamaRuntimePackage.KeepAlive,
        };
        if (proxy != null)
        {
            var address = proxy.GetLeftPart(UriPartial.Authority);
            environment["HTTPS_PROXY"] = address;
            environment["HTTP_PROXY"] = address;
            environment["NO_PROXY"] = "localhost,127.0.0.1";
        }
        else
        {
            // 有的机器不把代理写在系统设置里，而是设成环境变量（开发机、公司电脑常见）。原样继承的话，
            // 用户没勾「使用系统代理」模型照样走代理，「不勾 = 直连」就不作数了。空值等于没设
            environment["HTTPS_PROXY"] = string.Empty;
            environment["HTTP_PROXY"] = string.Empty;
        }
        return environment;
    }

    /// <summary>
    /// 用户系统里为访问模型库而用的代理地址（供注入子进程）；没配代理、被列为不走代理或读取失败时为 null。
    /// .NET 的 HttpClient 默认读系统代理，Ollama 子进程不会，所以要显式传过去。
    /// 地址完全取自系统设置（环境变量优先），不预设端口，也不预设是本机回环：别的代理软件、公司网关、
    /// 带账号密码的、自动配置脚本（PAC）都取得到，系统设置改了会跟着变。
    /// 取不到的一种：系统代理只写了 SOCKS 条目（socks=主机:端口）。.NET 自己不认这种写法，按没有代理处理。
    /// </summary>
    public static Uri? ResolveSystemProxy()
    {
        try
        {
            var target = new Uri("https://registry.ollama.ai/");
            var proxy = HttpClient.DefaultProxy;
            if (proxy == null || proxy.IsBypassed(target))
                return null;
            // 没配代理时 GetProxy 返回目标地址本身
            var address = proxy.GetProxy(target);
            return address == null || address == target ? null : address;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not resolve the system proxy for the managed Ollama server");
            return null;
        }
    }

    public void Stop()
    {
        var process = DetachProcess();
        Port = null;
        if (process != null)
            TerminateProcess(process);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 先摘除并关 job 句柄——内核 kill-on-close 立即终止全部绑定进程，不经过 .NET 的整树轮询路径
        // （关闭线程同步 Kill 整树在调试器下实测阻塞 8~12 秒）；Kill 降级为后台兜底
        KillOnCloseJob? job;
        Process? process;
        lock (_processGate)
        {
            job = _childJob;
            _childJob = null;
            process = _process;
            _process = null;
        }
        job?.Dispose();
        Port = null;
        if (process != null)
        {
            _ = Task.Factory.StartNew(
                () => TerminateProcess(process),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    private Process Launch(ProcessStartInfo startInfo)
    {
        if (_processFactory != null)
            return _processFactory(startInfo);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                Log.Debug("Ollama: {Line}", SensitiveDataSanitizer.Sanitize(e.Data));
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                Log.Warning("Ollama ERR: {Line}", SensitiveDataSanitizer.Sanitize(e.Data));
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        var process = sender as Process;
        if (process == null)
            return;
        lock (_processGate)
        {
            // 已被 Stop/Dispose 收走的进程：退出是预期的，由那边收尾，这里不插手
            if (!ReferenceEquals(_process, process))
                return;
            // 仍归我们管的进程自己退了：清掉记录，下次确保运行时会重新拉起
            _process = null;
            Port = null;
        }
        try
        {
            process.Exited -= OnProcessExited;
            Log.Warning("Managed Ollama server exited unexpectedly with code {Code}", process.ExitCode);
            process.Dispose();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Error while handling managed Ollama server exit");
        }
    }

    private Process? DetachProcess()
    {
        lock (_processGate)
        {
            var process = _process;
            _process = null;
            return process;
        }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private void TerminateProcess(Process process)
    {
        try
        {
            process.Exited -= OnProcessExited;
            if (!HasExited(process))
            {
                // ollama serve 会再拉起推理子进程（llama-server），必须整棵树一起结束
                process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(1000))
                    Log.Debug("Managed Ollama server has not exited within 1s after kill");
                Log.Information("Managed Ollama server stopped");
            }
        }
        catch (Exception ex)
        {
            // 关闭可能与启动取消、进程自行退出、句柄回收竞态
            Log.Debug(ex, "Error stopping the managed Ollama server");
        }
        finally
        {
            process.Dispose();
        }
    }
}
