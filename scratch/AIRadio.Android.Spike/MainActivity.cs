using Android.App;
using Android.Content.PM;
using Android.Views;
using Avalonia.Android;

namespace TuanRadio.AndroidSpike;

[Activity(
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    Theme = "@style/Theme.AppCompat.DayNight.NoActionBar",
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity<App>
{
    protected override void OnStart()
    {
        base.OnStart();
        (Avalonia.Application.Current as App)?.AttachPlayback(this);
    }

    protected override void OnStop()
    {
        (Avalonia.Application.Current as App)?.DetachPlayback(this);
        base.OnStop();
    }
}
