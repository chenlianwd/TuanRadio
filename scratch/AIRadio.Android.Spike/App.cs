using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace TuanRadio.AndroidSpike;

public sealed class App : Avalonia.Application
{
    private PlaybackView? _view;
    private MainActivity? _activity;

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime lifetime)
        {
            _view = new PlaybackView();
            lifetime.MainView = _view;
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal void AttachPlayback(MainActivity activity)
    {
        _activity = activity;
        _view?.SetForegroundActive(true);
        _view?.Connect();
    }

    internal void DetachPlayback(MainActivity activity)
    {
        if (_activity != activity)
            return;

        _activity = null;
        _view?.SetForegroundActive(false);
        _view?.Disconnect();
    }
}
