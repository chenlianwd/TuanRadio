using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Runtime;
using AndroidX.Core.Content;
using AndroidX.Media3.Session;
using Avalonia.Android;
using AIRadio.Android.Services;
using Google.Common.Util.Concurrent;
using Media3Controller = AndroidX.Media3.Session.MediaController;

namespace AIRadio.Android;

[Activity(
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    Theme = "@style/Theme.AppCompat.DayNight.NoActionBar",
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity<App>
{
    private IListenableFuture? _controllerFuture;
    private Media3Controller? _controller;

    protected override void OnStart()
    {
        base.OnStart();

        var host = AndroidRadioHost.GetOrCreate(this);
        (Avalonia.Application.Current as App)?.AttachHost(host);
        BindMediaService();
    }

    protected override void OnStop()
    {
        (Avalonia.Application.Current as App)?.DetachHost();
        ReleaseController();
        base.OnStop();
    }

    private void BindMediaService()
    {
        if (_controllerFuture is not null)
            return;

        try
        {
            var serviceClass = Java.Lang.Class.FromType(typeof(TuanRadioMediaService));
            using var component = new ComponentName(this, serviceClass);
            using var token = new SessionToken(this, component);
            using var builder = new Media3Controller.Builder(this, token);
            var future = _controllerFuture = builder.BuildAsync();
            var executor = ContextCompat.GetMainExecutor(this);
            future?.AddListener(new Java.Lang.Runnable(() =>
            {
                if (!ReferenceEquals(_controllerFuture, future))
                    return;

                try
                {
                    _controller = future.Get()?.JavaCast<Media3Controller>();
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Warn("TuanRadioAndroid", $"MediaController connect failed: {ex.GetType().Name}");
                }
            }), executor);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"BindMediaService failed: {ex.GetType().Name}");
        }
    }

    private void ReleaseController()
    {
        if (_controllerFuture is { } future)
        {
            _controllerFuture = null;
            Media3Controller.ReleaseFuture(future);
        }
        _controller = null;
    }
}
