using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 双击 .trplugin 时系统会再启动一个本程序并带上文件路径。已在运行的那个实例通过这里收下路径，
/// 交给界面去审查（只审查，不自动安装）；冷启动时 <see cref="App"/> 自己从启动参数里取。
/// </summary>
internal sealed class PluginOpenRequest : IDisposable
{
    private const string DefaultEventName = @"Local\AIRadio.TuanRadio.PluginOpenRequest";
    private readonly string _directory;
    private readonly EventWaitHandle _signal;
    private readonly object _gate = new();
    private RegisteredWaitHandle? _registration;

    internal PluginOpenRequest(string appDataDirectory, string eventName = DefaultEventName)
    {
        _directory = Path.Combine(appDataDirectory, "plugin-open-requests");
        _signal = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
    }

    /// <summary>启动参数里第一个存在的 .trplugin；别的参数（含 Velopack 的钩子参数）不算。</summary>
    internal static string? FindPackage(IEnumerable<string> args) => args
        .Where(a => a.EndsWith(".trplugin", StringComparison.OrdinalIgnoreCase) && File.Exists(a))
        .Select(Path.GetFullPath)
        .FirstOrDefault();

    /// <summary>第二个实例：落下路径、敲一下信号，随后自己退出。</summary>
    internal void Send(string package)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, $"{DateTime.UtcNow.Ticks:D19}-{Guid.NewGuid():N}");
            // 先写完再原子发布，避免另一个实例读到半条路径。
            File.WriteAllText(path + ".tmp", package);
            File.Move(path + ".tmp", path + ".request");
            _signal.Set();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not forward plugin open request");
        }
    }

    /// <summary>第一个实例：后台等信号。启动前就已经落下的请求也照办。</summary>
    internal void Start(Action<string> open)
    {
        lock (_gate) Take(open);
        _registration = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) =>
        {
            lock (_gate) Take(open);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private void Take(Action<string> open)
    {
        try
        {
            if (!Directory.Exists(_directory)) return;
            // 自动重置事件可能合并多次通知，每次都取走全部已发布的请求。
            foreach (var path in Directory.GetFiles(_directory, "*.request").Order(StringComparer.Ordinal))
            {
                try
                {
                    var package = File.ReadAllText(path).Trim();
                    File.Delete(path);
                    if (Path.IsPathFullyQualified(package) &&
                        package.EndsWith(".trplugin", StringComparison.OrdinalIgnoreCase)) open(package);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "Could not read plugin open request");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not enumerate plugin open requests");
        }
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _signal.Dispose();
    }
}
