using System;
using System.Diagnostics;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// Windows 桌面端外部链接打开实现（调用系统默认浏览器）。
/// </summary>
public sealed class DesktopExternalLauncher : IExternalLauncher
{
    public static DesktopExternalLauncher Instance { get; } = new();

    public bool TryOpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open external URL in desktop browser");
            return false;
        }
    }
}
