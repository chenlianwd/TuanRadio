using System;
using System.IO;

namespace AIRadio.Desktop.Services;

/// <summary>
/// Windows 桌面端应用目录实现（%APPDATA%\AIRadio 与 %LOCALAPPDATA%\AIRadio\cache）。
/// </summary>
public sealed class DesktopAppPaths : IAppPaths
{
    public static DesktopAppPaths Instance { get; } = new();

    public string AppDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AIRadio");

    public string CacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AIRadio",
        "cache");
}
