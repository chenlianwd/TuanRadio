using Android.App;
using Android.Content;
using Android.Content.Res;

namespace AIRadio.Android.Platform;

/// <summary>
/// 让应用自己的界面模式（Android 的夜间模式）跟设置里的深浅色一致，Android 12 起有效。
/// 系统是深色而应用选「浅色」时，有的系统（Flyme）不肯把状态栏图标换成深色；
/// 把应用自己的界面模式也设成浅色之后它才认。「跟随系统」时交还给系统。
/// </summary>
internal static class AndroidAppNightMode
{
    // 系统没有给读回的接口，自己记下上一次设的值，没变就不再设
    private static UiNightMode? _applied;

    public static void Apply(string? themeMode)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31))
            return;
        if (Application.Context.GetSystemService(Context.UiModeService) is not UiModeManager manager)
            return;
        var nightMode = AndroidThemeModes.Normalize(themeMode) switch
        {
            AndroidThemeModes.Dark => UiNightMode.Yes,
            AndroidThemeModes.Light => UiNightMode.No,
            _ => UiNightMode.Auto
        };
        if (_applied == nightMode)
            return;
        manager.SetApplicationNightMode((int)nightMode);
        _applied = nightMode;
    }

    // 系统现在是深色还是浅色。系统有明确的设置时以它为准，不受上面那条应用自己的设置影响；
    // 系统交给自动或定时切换时才读当前配置（这时应用多半也是跟随系统，配置就是系统的）
    public static bool SystemIsDark(Context? context)
    {
        if (context?.GetSystemService(Context.UiModeService) is UiModeManager manager)
        {
            if (manager.NightMode == UiNightMode.Yes)
                return true;
            if (manager.NightMode == UiNightMode.No)
                return false;
        }
        return context?.Resources?.Configuration is not { } configuration
               || (configuration.UiMode & UiMode.NightMask) == UiMode.NightYes;
    }
}
