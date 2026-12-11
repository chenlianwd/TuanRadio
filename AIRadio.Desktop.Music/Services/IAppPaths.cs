using System;
using System.IO;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 跨平台应用目录契约：隔离 Windows %APPDATA% 与 Android FilesDir/CacheDir 路径差异。
/// </summary>
public interface IAppPaths
{
    /// <summary>用户持久配置、歌单、画像、自定义主播、本地曲库/播客/自定义电台索引的根目录。</summary>
    string AppDataDirectory { get; }

    /// <summary>可重建缓存目录（封面缓存、临时下载等）。</summary>
    string CacheDirectory { get; }
}

public static class AppPathsExtensions
{
    /// <summary>组合并返回 AppDataDirectory 下的子路径。</summary>
    public static string GetAppDataPath(this IAppPaths paths, params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0)
            return paths.AppDataDirectory;

        var parts = new string[segments.Length + 1];
        parts[0] = paths.AppDataDirectory;
        Array.Copy(segments, 0, parts, 1, segments.Length);
        return Path.Combine(parts);
    }

    /// <summary>组合并返回 CacheDirectory 下的子路径。</summary>
    public static string GetCachePath(this IAppPaths paths, params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0)
            return paths.CacheDirectory;

        var parts = new string[segments.Length + 1];
        parts[0] = paths.CacheDirectory;
        Array.Copy(segments, 0, parts, 1, segments.Length);
        return Path.Combine(parts);
    }
}

/// <summary>
/// 固定目录实现（供 Android 宿主绑定 Context.FilesDir/CacheDir 及单元测试注入临时目录）。
/// </summary>
public sealed class FixedAppPaths : IAppPaths
{
    public string AppDataDirectory { get; }
    public string CacheDirectory { get; }

    public FixedAppPaths(string appDataDirectory, string? cacheDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        AppDataDirectory = appDataDirectory;
        CacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? Path.Combine(appDataDirectory, "cache")
            : cacheDirectory;
    }
}
