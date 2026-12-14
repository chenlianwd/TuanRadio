using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;

namespace AIRadio.Android.Platform;

/// <summary>
/// 后台播放引导用到的系统状态与设置页：读省电模式、电池优化白名单与厂商，
/// 打开白名单对话框、白名单列表、厂商的自启动页与应用信息页。
/// 这些页面各家系统的入口不同、还随系统版本变，所以都按「挨个试、打不开换下一个」处理；
/// 判定规则与各家入口的名单在 <see cref="BackgroundPlaybackRules"/>。
/// </summary>
internal static class AndroidBatteryPages
{
    public static BackgroundPlaybackState ReadState(Context context)
    {
        var power = context.GetSystemService(Context.PowerService) as PowerManager;
        var exempt = false;
        try
        {
            exempt = power?.IsIgnoringBatteryOptimizations(context.PackageName) ?? false;
        }
        catch (Exception)
        {
            // 个别系统上这项查询会抛异常，按「没进白名单」算
        }

        return new BackgroundPlaybackState(
            power?.IsPowerSaveMode ?? false,
            exempt,
            Build.Manufacturer?.ToString() ?? string.Empty);
    }

    /// <summary>
    /// 按顺序试这一页能走的入口，第一个打得开的算数。
    /// 有界面在时从界面上开（不新建任务栈），没有时从应用上下文开。
    /// </summary>
    public static bool TryOpen(Activity? activity, Context appContext, BackgroundPlaybackPage page)
    {
        foreach (var intent in IntentsFor(appContext, page))
        {
            using (intent)
            {
                if (TryStart(activity, appContext, intent))
                    return true;
            }
        }

        return false;
    }

    // 每一页的入口与退路：白名单对话框打不开退到白名单列表，再退到应用信息；
    // 自启动页按厂商试已知的入口，都打不开也退到应用信息
    private static IEnumerable<Intent> IntentsFor(Context context, BackgroundPlaybackPage page)
    {
        using var packageUri = global::Android.Net.Uri.Parse("package:" + context.PackageName);
        if (page == BackgroundPlaybackPage.BatteryOptimizationRequest)
        {
            var request = new Intent(Settings.ActionRequestIgnoreBatteryOptimizations);
            request.SetData(packageUri);
            yield return request;
        }

        if (page is BackgroundPlaybackPage.BatteryOptimizationRequest or BackgroundPlaybackPage.BatteryOptimizationList)
            yield return new Intent(Settings.ActionIgnoreBatteryOptimizationSettings);

        if (page == BackgroundPlaybackPage.Autostart)
        {
            foreach (var component in BackgroundPlaybackRules.AutostartComponentsFor(Build.Manufacturer?.ToString()))
            {
                var separator = component.IndexOf('/');
                var intent = new Intent();
                intent.SetClassName(component[..separator], component[(separator + 1)..]);
                yield return intent;
            }
        }

        var details = new Intent(Settings.ActionApplicationDetailsSettings);
        details.SetData(packageUri);
        yield return details;
    }

    private static bool TryStart(Activity? activity, Context appContext, Intent intent)
    {
        try
        {
            if (activity is { IsFinishing: false, IsDestroyed: false })
            {
                activity.StartActivity(intent);
            }
            else
            {
                intent.AddFlags(ActivityFlags.NewTask);
                appContext.StartActivity(intent);
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
