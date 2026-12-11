using Android.App;
using Android.Content.PM;
using Avalonia.Android;

namespace TuanRadio.AndroidSpike;

[Activity(
    MainLauncher = true,
    Exported = true,
    Theme = "@style/Theme.AppCompat.DayNight.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity<App>
{
    protected override void OnStop()
    {
        (Avalonia.Application.Current as App)?.StopPlayback();
        base.OnStop();
    }
}
