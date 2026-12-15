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

    public async Task UpdateAppearanceAsync(
        bool? isDark = null,
        string? accentPalette = null,
        string? spectrumStyle = null,
        bool? starfieldEnabled = null,
        int? visualTier = null,
        bool? dismissAiBanner = null)
    {
        var s = SettingsStore.Current;
        // 手动切深浅色就是选定固定的一档，不再跟随系统
        if (isDark.HasValue)
        {
            s.IsDarkTheme = isDark.Value;
            s.ThemeMode = isDark.Value ? AndroidThemeModes.Dark : AndroidThemeModes.Light;
        }

        var wasWinter = AndroidSpectrumStyles.IsWinterPalette(s.AccentPalette);
        if (!string.IsNullOrWhiteSpace(accentPalette))
        {
            var nextPalette = accentPalette.Trim().ToLowerInvariant();
            var isWinter = AndroidSpectrumStyles.IsWinterPalette(nextPalette);
            s.AccentPalette = nextPalette;

            // 与桌面一致：切入冬日圣诞默认切到极光微澜并保留原常规频谱，切出时无损还原
            if (wasWinter != isWinter && string.IsNullOrWhiteSpace(spectrumStyle))
            {
                if (isWinter)
                {
                    s.RegularSpectrumStyle = AndroidSpectrumStyles.Normalize(s.SpectrumStyle, AndroidSpectrumStyles.DefaultRegular);
                    s.SpectrumStyle = AndroidSpectrumStyles.Normalize(s.WinterSpectrumStyle, AndroidSpectrumStyles.DefaultWinter);
                }
                else
                {
                    s.WinterSpectrumStyle = AndroidSpectrumStyles.Normalize(s.SpectrumStyle, AndroidSpectrumStyles.DefaultWinter);
                    s.SpectrumStyle = AndroidSpectrumStyles.Normalize(s.RegularSpectrumStyle, AndroidSpectrumStyles.DefaultRegular);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(spectrumStyle))
        {
            var isWinterNow = AndroidSpectrumStyles.IsWinterPalette(s.AccentPalette);
            var fallback = isWinterNow ? AndroidSpectrumStyles.DefaultWinter : AndroidSpectrumStyles.DefaultRegular;
            var normalized = AndroidSpectrumStyles.Normalize(spectrumStyle, fallback);
            s.SpectrumStyle = normalized;
            if (isWinterNow)
                s.WinterSpectrumStyle = normalized;
            else
                s.RegularSpectrumStyle = normalized;
        }

        if (starfieldEnabled.HasValue) s.StarfieldEnabled = starfieldEnabled.Value;
        if (visualTier.HasValue) s.VisualPerformanceTier = Math.Clamp(visualTier.Value, 0, 3);
        if (dismissAiBanner.HasValue) s.AiSetupPromptDismissed = dismissAiBanner.Value;

        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }
}
