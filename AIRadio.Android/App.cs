using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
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
        // 统一所有输入框圆角，与液态玻璃胶囊风格保持一致（个别页面如聊天栏可局部覆写）
        Styles.Add(new Style(x => x.OfType<TextBox>())
        {
            Setters = { new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(14)) }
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
    }
}
