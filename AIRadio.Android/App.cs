using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using AIRadio.Android.Services;
using AIRadio.Android.UI;

namespace AIRadio.Android;

public sealed class App : Avalonia.Application
{
    private RadioShellView? _view;
    private AndroidRadioHost? _pendingHost;

    internal event Action<bool>? CanHandleBackChanged;
    internal bool CanHandleBack => _view?.CanHandleBack ?? false;
    internal event Action<bool>? ThemeDarkChanged;
    internal bool IsDarkTheme { get; private set; } = true;

    internal bool TryHandleBack() => _view?.TryHandleBack() ?? false;

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        // 统一所有输入框圆角与柔和玻璃样式，消除浅色模式 FluentTheme 默认黑框割裂感
        Styles.Add(new Style(x => x.OfType<TextBox>())
        {
            Setters = { new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(14)) }
        });
        // 统一禁用态小按钮样式：保持轻透明玻璃质感，告别突兀的实心深灰圆
        Styles.Add(new Style(x => x.OfType<Avalonia.Controls.Button>().Class(":disabled"))
        {
            Setters =
            {
                new Setter(Visual.OpacityProperty, 0.36)
            }
        });
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            _view = new RadioShellView();
            _view.CanHandleBackChanged += canHandle => CanHandleBackChanged?.Invoke(canHandle);
            singleView.MainView = _view;
            if (_pendingHost is not null)
                _view.Attach(_pendingHost);
            CanHandleBackChanged?.Invoke(_view.CanHandleBack);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal void AttachHost(AndroidRadioHost host)
    {
        _pendingHost = host;
        _view?.Attach(host);
    }

    internal void DetachHost()
    {
        _view?.Detach();
    }

    internal void SetForegroundActive(bool active)
    {
        _pendingHost?.PlaybackEngine.SetForegroundActive(active);
        _view?.SetForegroundActive(active);
    }

    internal void SetKeyboardInset(double bottomDip, bool visible)
    {
        _view?.SetKeyboardInset(bottomDip, visible);
    }

    internal void ApplyThemeVariant(bool isDark)
    {
        IsDarkTheme = isDark;
        RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        ThemeDarkChanged?.Invoke(isDark);
    }

    internal void ApplyPalette(AndroidThemePalette palette)
    {
        IsDarkTheme = palette.IsDark;
        RequestedThemeVariant = palette.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        ThemeDarkChanged?.Invoke(palette.IsDark);
        Resources["SystemAccentColor"] = palette.Accent;
        Resources["ToggleSwitchFillOn"] = palette.BrushAccent;
        Resources["ToggleSwitchFillOnPointerOver"] = palette.BrushAccent;
        Resources["ToggleSwitchFillOnPressed"] = palette.BrushAccentSecondary;
        Resources["ToggleSwitchKnobFillOn"] = palette.BrushAccentFg;
        Resources["ToggleSwitchKnobFillOnPointerOver"] = palette.BrushAccentFg;
        Resources["ToggleSwitchKnobFillOnPressed"] = palette.BrushAccentFg;
        Resources["SliderTrackValueFill"] = palette.BrushAccent;
        Resources["SliderTrackValueFillPointerOver"] = palette.BrushAccent;
        Resources["SliderTrackValueFillPressed"] = palette.BrushAccentSecondary;
        Resources["SliderThumbBackground"] = palette.BrushAccent;
        Resources["SliderThumbBackgroundPointerOver"] = palette.BrushAccent;
        Resources["SliderThumbBackgroundPressed"] = palette.BrushAccentSecondary;
        // 统一 TextBox 柔和玻璃底与细边框，避免浅色模式下默认深灰轮廓割裂感
        var textBorder = new ImmutableSolidColorBrush(palette.IsDark
            ? Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x28, 0x0F, 0x17, 0x2A));
        var textBg = new ImmutableSolidColorBrush(palette.IsDark
            ? Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF));
        Resources["TextControlBorderBrush"] = textBorder;
        Resources["TextControlBorderBrushPointerOver"] = palette.BrushAccentBorder;
        Resources["TextControlBorderBrushFocused"] = palette.BrushAccent;
        Resources["TextControlBackground"] = textBg;
        Resources["TextControlBackgroundPointerOver"] = textBg;
        Resources["TextControlBackgroundFocused"] = new ImmutableSolidColorBrush(palette.IsDark
            ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
        // 禁用态按钮保留原毛玻璃底色，通过全局 :disabled Opacity 柔化，不再回退为突兀的实心深灰圆
        Resources["ButtonBackgroundDisabled"] = palette.BrushGlassChip;
        Resources["ButtonBorderBrushDisabled"] = palette.BrushGlassBorder;
        Resources["ButtonForegroundDisabled"] = palette.BrushTextMuted;
    }
}
