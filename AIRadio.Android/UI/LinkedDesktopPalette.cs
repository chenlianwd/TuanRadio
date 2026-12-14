namespace AIRadio.Desktop.Services;

public enum AccentBackdropMode
{
    Starfield,
    Snowfall,
}

public readonly record struct AccentThemeProfile(
    string Id,
    AccentBackdropMode BackdropMode,
    bool HasChristmasDecor);

/// <summary>
/// 像素头像控件与桌面共用同一份源码，它靠这个名字的类决定要不要戴圣诞帽、换主题时重画。
/// 桌面的同名类管的是主题字典；安卓的配色是另一套五款，界面换肤时把当前配色告诉这里，
/// 这里只回答「是不是冬日圣诞」。
/// </summary>
public static class AccentPalettes
{
    public static event Action<string>? Changed;

    public static AccentThemeProfile CurrentProfile { get; private set; } =
        new("amber", AccentBackdropMode.Starfield, HasChristmasDecor: false);

    public static void Apply(string? accentKey)
    {
        var isWinter = string.Equals(accentKey?.Trim(), "winter", StringComparison.OrdinalIgnoreCase);
        var key = isWinter ? "winter" : "amber";
        CurrentProfile = new AccentThemeProfile(
            key,
            isWinter ? AccentBackdropMode.Snowfall : AccentBackdropMode.Starfield,
            HasChristmasDecor: isWinter);
        Changed?.Invoke(key);
    }
}
