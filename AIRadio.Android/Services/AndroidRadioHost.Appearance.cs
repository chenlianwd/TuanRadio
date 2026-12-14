using AIRadio.Android.Platform;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private volatile bool _systemIsDark = true;

    /// <summary>
    /// 设置里生效的深浅色档位（AndroidThemeModes）。界面按 IsDarkTheme 取色：
    /// 那一项始终是实际显示的深浅，跟随系统时随系统变。
    /// </summary>
    public string ThemeMode => AndroidThemeModes.Resolve(SettingsStore.Current);

    // 系统的深浅色变了（或刚读出来）：跟随系统时实际显示的深浅跟着变并通知换肤，
    // 固定深色或浅色时不受影响
    public void SetSystemDarkMode(bool isDark)
    {
        _systemIsDark = isDark;
        if (ThemeMode != AndroidThemeModes.System || SettingsStore.Current.IsDarkTheme == isDark)
            return;
        SettingsStore.Current.IsDarkTheme = isDark;
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    // 选一档深浅色。跟随系统时按系统现在的深浅色显示；选固定的一档后不再跟着系统变
    public async Task SetThemeModeAsync(string mode)
    {
        mode = AndroidThemeModes.Normalize(mode);
        var settings = SettingsStore.Current;
        settings.ThemeMode = mode;
        settings.IsDarkTheme = mode == AndroidThemeModes.Light ? false
            : mode == AndroidThemeModes.Dark ? true
            : _systemIsDark;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }
}
