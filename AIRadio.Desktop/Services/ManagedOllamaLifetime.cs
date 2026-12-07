using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 应用启动与退出时，对「播放器自带的本地大模型运行时」要做的事。从 App 里拿出来，
/// 是因为 App 是 Avalonia 的单例应用类，测试里造不出来；启动流程与两条退出路径都只调这里。
/// </summary>
internal static class ManagedOllamaLifetime
{
    /// <summary>
    /// 启动时要不要把托管运行时拉起来：配置得是本地模型、带托管标志、地址与模型名齐全。
    /// 复用用户自己装的 Ollama 时不带托管标志，那里有没有服务在跑不归播放器管。
    /// </summary>
    public static bool ShouldStart(
        bool managedRuntime,
        string? provider,
        string? model,
        string? baseUrl,
        [NotNullWhen(true)] out Uri? llmBaseUrl)
    {
        llmBaseUrl = null;
        if (!managedRuntime)
            return false;
        if (provider?.Trim().ToLowerInvariant() is not ("local" or "ollama"))
            return false;
        if (string.IsNullOrWhiteSpace(model))
            return false;
        return Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out llmBaseUrl);
    }

    /// <summary>
    /// 启动：按设置把托管运行时拉起来，并在后台预热模型（开台欢迎语只有 4 秒预算）。
    /// 任何失败只记日志：界面上表现为连接失败，不阻断后续启动。调用方取消原样抛出。
    /// </summary>
    public static async Task StartAsync(
        IServiceProvider? services,
        bool managedRuntime,
        string? provider,
        string? model,
        string? baseUrl,
        CancellationToken cancellationToken)
    {
        if (services?.GetService<IOllamaLocalSetup>() is not { } setup)
            return;
        if (!ShouldStart(managedRuntime, provider, model, baseUrl, out var llmBaseUrl))
            return;

        try
        {
            await setup.EnsureRunningForStartupAsync(llmBaseUrl, model!.Trim(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(
                ex,
                "The managed Ollama runtime did not start; local AI features stay unavailable until it is set up again");
        }
    }

    /// <summary>
    /// 退出：停掉播放器拉起的运行时。正常退出与更新重启都要调——后者不经 DI 容器释放，
    /// 漏了就只能靠作业对象在进程退出时兜底。
    /// </summary>
    public static void Stop(IServiceProvider? services)
    {
        try
        {
            if (services?.GetService<OllamaManagedServer>() is { } server)
                server.Dispose();
            Log.Information("Shutdown trace: managed Ollama server stopped");
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Early managed Ollama stop failed");
        }
    }
}
