using System;
using System.Threading.Tasks;
using Android.Runtime;
using AIRadio.Desktop.Services;
using Serilog;

namespace AIRadio.Android.Platform;

/// <summary>
/// 诊断日志落盘与崩溃记录：核心与音乐类库的 Serilog 日志写进应用私有目录，
/// 未处理异常在进程结束前记下来。只记录、不吞异常，进程照常结束。
/// </summary>
internal static class AndroidDiagnostics
{
    // 新前缀让试用版本写过的旧日志留在私有目录，避免把曾经记录的服务端响应带进分享内容。
    private const string FileBaseName = "tuanradio-diagnostics-";
    private static RetainedFileLogSink? _sink;

    public static void Install(IAppPaths paths)
    {
        // 宿主在单例锁内调用，即使重建宿主，文件接收器与异常钩子也沿用同一份。
        if (_sink is not null)
            return;

        var sink = new RetainedFileLogSink(paths.GetAppDataPath("logs"), FileBaseName, retainedFileCount: 10);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Sink(sink)
            .CreateLogger();
        _sink = sink;

        // 与桌面端一致：未观察的任务异常记下并标记已观察；未处理异常记为致命
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Fatal(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()),
                "Unhandled AppDomain exception");
        // Android 上未处理异常从这里出来。不改 Handled，进程照常结束
        AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
            Log.Fatal(e.Exception, "Unhandled Android exception");
    }

    /// <summary>按时间先后读出最近的日志，总量不超过 maxChars 个字符。</summary>
    public static string ReadRecentText(int maxChars)
        => _sink?.ReadRecentText(maxChars) ?? string.Empty;
}
