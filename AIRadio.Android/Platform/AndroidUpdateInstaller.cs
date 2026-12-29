using Android.Content;
using Android.Provider;
using AndroidX.Core.Content;
using AIRadio.Android.Services;

namespace AIRadio.Android.Platform;

/// <summary>
/// 应用内安装更新的真机实现：安装包经清单里登记的 FileProvider 交给系统安装器。
/// 「允许安装未知应用」是系统的特殊权限，没有弹窗可申请，只能带听众去那一页设置。
/// </summary>
public sealed class AndroidUpdateInstaller(Context appContext, AndroidPlatformBridge bridge) : IAndroidUpdateInstaller
{
    public void ReportDownload(int percent) => UpdateDownloadService.Report(appContext, percent);
    public void EndDownload() => UpdateDownloadService.Finish(appContext);

    public bool CanInstallPackages()
        => appContext.PackageManager?.CanRequestPackageInstalls() == true;

    public bool OpenInstallPermissionSettings()
    {
        using var package = global::Android.Net.Uri.Parse($"package:{appContext.PackageName}");
        using var intent = new Intent(Settings.ActionManageUnknownAppSources, package);
        return bridge.TryStartActivity(intent, appContext);
    }

    public bool LaunchInstaller(string apkPath)
    {
        if (!File.Exists(apkPath))
            return false;

        // 安装器从当前界面启动：装完或按返回键都回到应用里
        var uri = FileProvider.GetUriForFile(appContext, $"{appContext.PackageName}.fileprovider", new Java.IO.File(apkPath));
        using var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, "application/vnd.android.package-archive");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        return bridge.TryStartActivity(intent, appContext);
    }
}
