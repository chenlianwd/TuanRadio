using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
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
    private const string FileBaseName = "tuanradio-";
    private static int _crashHooksInstalled;

    public static string LogDirectory { get; private set; } = string.Empty;

    public static void Install(IAppPaths paths)
    {
        LogDirectory = paths.GetAppDataPath("logs");
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Sink(new RetainedFileLogSink(LogDirectory, FileBaseName, retainedFileCount: 10))
            .CreateLogger();

        if (Interlocked.Exchange(ref _crashHooksInstalled, 1) != 0)
            return;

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
    {
        if (!Directory.Exists(LogDirectory))
            return string.Empty;

        // 从最新的一份往旧读，装满为止；读完再按时间先后排回去
        var chunks = new List<string>();
        var total = 0;
        foreach (var file in Directory.EnumerateFiles(LogDirectory, FileBaseName + "*.log")
                     .OrderByDescending(name => name, StringComparer.Ordinal))
        {
            var text = ReadShared(file);
            if (text.Length > maxChars - total)
                text = text[..(maxChars - total)];
            chunks.Add(text);
            total += text.Length;
            if (total >= maxChars)
                break;
        }

        chunks.Reverse();
        return string.Concat(chunks);
    }

    // 接收器开着最新的一份，按读写共享方式打开才读得到
    private static string ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
