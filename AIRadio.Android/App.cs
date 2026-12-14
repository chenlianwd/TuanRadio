using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using AIRadio.Android.Services;
using AIRadio.Android.UI;

namespace AIRadio.Android;

public sealed class App : Avalonia.Application
{
    private RadioShellView? _view;
    private AndroidRadioHost? _pendingHost;

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            _view = new RadioShellView();
            singleView.MainView = _view;
            if (_pendingHost is not null)
                _view.Attach(_pendingHost);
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
        RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
    }
}
