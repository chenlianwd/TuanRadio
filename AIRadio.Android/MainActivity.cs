using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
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
        // 系统语言变化会重建 Activity：回到前台时重新解析界面语言
        host.RefreshLanguage();
        host.PlatformBridge.AttachActivity(this);
        (Avalonia.Application.Current as App)?.AttachHost(host);
        (Avalonia.Application.Current as App)?.SetForegroundActive(true);
        BindMediaService();
    }

    protected override void OnResume()
    {
        base.OnResume();
        var host = AndroidRadioHost.GetOrCreate(this);
        host.PlatformBridge.AttachActivity(this);
        (Avalonia.Application.Current as App)?.SetForegroundActive(true);
        host.NotifyWindowResumed();
    }

    protected override void OnPause()
    {
        (Avalonia.Application.Current as App)?.SetForegroundActive(false);
        base.OnPause();
    }

    protected override void OnStop()
    {
        var host = AndroidRadioHost.GetOrCreate(this);
        host.CheckpointPlaybackSession();
        (Avalonia.Application.Current as App)?.SetForegroundActive(false);
        (Avalonia.Application.Current as App)?.DetachHost();
        host.PlatformBridge.DetachActivity(this);
        ReleaseController();
        base.OnStop();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
#pragma warning disable CA1416
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
#pragma warning restore CA1416
        AndroidRadioHost.GetOrCreate(this).PlatformBridge.OnRequestPermissionsResult(this, requestCode, grantResults);
    }

    // 清单里声明了深浅色变化不重建 Activity：跟随系统时由宿主记下新的深浅色并通知换肤
    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        AndroidRadioHost.GetOrCreate(this).ApplySystemDarkMode();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        var host = AndroidRadioHost.GetOrCreate(this);
        _ = host.HandleLocalFolderResultAsync(requestCode, resultCode, data);
        _ = host.ReadPickedTextFileResultAsync(requestCode, resultCode, data);
        _ = host.ReadPickedFileBytesResultAsync(requestCode, resultCode, data);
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
