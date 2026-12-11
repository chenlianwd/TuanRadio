using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace TuanRadio.AndroidSpike;

public sealed class App : Avalonia.Application
{
    private PlaybackView? _view;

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

    internal void StopPlayback() => _view?.StopPlayback();
}
