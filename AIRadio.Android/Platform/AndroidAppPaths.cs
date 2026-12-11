using Android.Content;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Platform;

/// <summary>Android 平台应用目录实现（映射至应用私有 FilesDir 与 CacheDir）。</summary>
public sealed class AndroidAppPaths : IAppPaths
{
    public string AppDataDirectory { get; }
    public string CacheDirectory { get; }

    public AndroidAppPaths(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var appContext = context.ApplicationContext ?? context;
        AppDataDirectory = Path.Combine(
            appContext.FilesDir?.AbsolutePath ?? throw new InvalidOperationException("Android FilesDir is unavailable."),
            "AIRadio");
        CacheDirectory = Path.Combine(
            appContext.CacheDir?.AbsolutePath ?? Path.Combine(AppDataDirectory, "cache"),
            "AIRadio");

        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(CacheDirectory);
    }
}
