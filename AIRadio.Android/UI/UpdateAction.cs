using AIRadio.Android.Services;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.UI;

/// <summary>
/// 电台页横幅、更新详情与设置页共用的「更新」按钮：按进展做该做的事（下载、安装、去设置、重试）。
/// 发布里没有可下载的安装包、或系统安装器打不开时退回到发布页；
/// 系统还没放行「安装未知应用」时弹一张说明卡，带听众去设置。
/// </summary>
internal static class UpdateAction
{
    public static async Task RunAsync(AndroidRadioHost host, MobileOverlayHost? overlay)
    {
        if (host.PendingUpdate?.CanInstallInApp != true ||
            host.UpdateInstallState is AndroidUpdateInstallState.LaunchFailed or AndroidUpdateInstallState.PermissionSettingsFailed)
        {
            host.OpenUpdatePage();
            return;
        }

        // 说明卡只在这一次点击刚停在「等放行」时弹；已经停在那一步再点「去设置」，直接去系统设置就好
        var before = host.UpdateInstallState;
        await host.RunUpdateActionAsync();
        if (before != AndroidUpdateInstallState.NeedsPermission
            && host.UpdateInstallState == AndroidUpdateInstallState.NeedsPermission
            && overlay is { } sheets)
        {
            sheets.ShowConfirm(
                AppLanguage.T("需要允许安装应用", "Allow app installs to continue"),
                AppLanguage.T(
                    "第一次在应用内更新，系统要你先允许 TuanRadio 安装应用。在设置里打开后回来，会接着安装。",
                    "The first in-app update needs your OK to let TuanRadio install apps. Turn it on in Settings, then come back and the install continues."),
                AppLanguage.T("去设置", "Allow"),
                () => _ = host.RunUpdateActionAsync(),
                isDestructive: false,
                cancelLabel: AppLanguage.T("稍后再说", "Later"));
        }
    }
}
