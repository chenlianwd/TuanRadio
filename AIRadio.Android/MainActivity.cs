using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using Android.Runtime;
using AndroidX.Core.Content;
using AndroidX.Core.View;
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
    private global::Android.Views.View? _contentRoot;
    private ImeInsetsListener? _imeInsetsListener;
    private AppBackPressedCallback? _backCallback;
    private App? _subscribedApp;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestHighestRefreshRate();

        // Android 15/16（API 35/36）默认启用预测性返回，旧的 OnBackPressed 不再触发；
        // 用 AndroidX OnBackPressedCallback 按「是否存在二级页/整页歌词」动态启停拦截。
        _backCallback = new AppBackPressedCallback();
        OnBackPressedDispatcher.AddCallback(this, _backCallback);

        // Android 15/16（API 35/36）强制 Edge-to-Edge，单靠 AdjustResize 不会顶起底部输入框。
        // 挂在 android.R.id.content 上监听 IME insets（不干扰 DecorView 默认系统栏处理），
        // 并扣除系统 AdjustResize 已经收缩的底部差值，兼顾 Android 8–14 与 Android 15–16 不双重避让。
        _contentRoot = FindViewById(global::Android.Resource.Id.Content);
        if (_contentRoot is not null)
        {
            _imeInsetsListener = new ImeInsetsListener(this, _contentRoot);
            ViewCompat.SetOnApplyWindowInsetsListener(_contentRoot, _imeInsetsListener);
            ViewCompat.RequestApplyInsets(_contentRoot);
        }
    }

    protected override void OnDestroy()
    {
        if (_subscribedApp is not null)
        {
            _subscribedApp.CanHandleBackChanged -= OnAppCanHandleBackChanged;
            _subscribedApp = null;
        }
        _backCallback?.Remove();
        _backCallback = null;
        if (_contentRoot is not null)
        {
            ViewCompat.SetOnApplyWindowInsetsListener(_contentRoot, null);
            _contentRoot = null;
        }
        _imeInsetsListener = null;
        base.OnDestroy();
    }

    private sealed class ImeInsetsListener(MainActivity activity, global::Android.Views.View contentRoot)
        : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat? OnApplyWindowInsets(global::Android.Views.View? v, WindowInsetsCompat? insets)
        {
            if (insets is null)
                return null;
            var ime = insets.GetInsets(WindowInsetsCompat.Type.Ime());
            var sys = insets.GetInsets(WindowInsetsCompat.Type.SystemBars());
            var imeVisible = insets.IsVisible(WindowInsetsCompat.Type.Ime());
            var density = activity.Resources?.DisplayMetrics?.Density ?? 1f;
            if (density <= 0)
                density = 1f;
            var imeBottom = ime?.Bottom ?? 0;
            var sysBottom = sys?.Bottom ?? 0;
            var decorHeight = activity.Window?.DecorView?.Height ?? 0;
            var alreadyShrunkPx = decorHeight > 0 ? Math.Max(0, decorHeight - contentRoot.Bottom) : 0;
            var coveredBottomPx = Math.Max(sysBottom, alreadyShrunkPx);
            var extraBottomPx = imeVisible ? Math.Max(0, imeBottom - coveredBottomPx) : 0;
            var extraBottomDip = extraBottomPx / density;
            (Avalonia.Application.Current as App)?.SetKeyboardInset(extraBottomDip, imeVisible);
            return insets;
        }
    }

    protected override void OnStart()
    {
        base.OnStart();

        var host = AndroidRadioHost.GetOrCreate(this);
        // 系统语言变化会重建 Activity：回到前台时重新解析界面语言
        host.RefreshLanguage();
        host.PlatformBridge.AttachActivity(this);
        (Avalonia.Application.Current as App)?.AttachHost(host);
        (Avalonia.Application.Current as App)?.SetForegroundActive(true);
        SyncBackCallbackSubscription();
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

#pragma warning disable CA1422
    public override void OnBackPressed()
    {
        if (Avalonia.Application.Current is App app && app.TryHandleBack())
            return;
        base.OnBackPressed();
    }
#pragma warning restore CA1422

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        var host = AndroidRadioHost.GetOrCreate(this);
        _ = host.HandleLocalFolderResultAsync(requestCode, resultCode, data);
        _ = host.ReadPickedTextFileResultAsync(requestCode, resultCode, data);
        _ = host.ReadPickedFileBytesResultAsync(requestCode, resultCode, data);
    }

    private void SyncBackCallbackSubscription()
    {
        if (Avalonia.Application.Current is not App app)
            return;
        if (!ReferenceEquals(_subscribedApp, app))
        {
            if (_subscribedApp is not null)
                _subscribedApp.CanHandleBackChanged -= OnAppCanHandleBackChanged;
            _subscribedApp = app;
            app.CanHandleBackChanged += OnAppCanHandleBackChanged;
        }
        OnAppCanHandleBackChanged(app.CanHandleBack);
    }

    private void OnAppCanHandleBackChanged(bool canHandle)
    {
        if (_backCallback is not null)
            _backCallback.Enabled = canHandle;
    }

    private sealed class AppBackPressedCallback() : AndroidX.Activity.OnBackPressedCallback(false)
    {
        public override void HandleOnBackPressed()
        {
            if (Avalonia.Application.Current is App app && app.TryHandleBack())
                return;
            Enabled = false;
        }
    }

    private void RequestHighestRefreshRate()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(23) || Window is not { Attributes: { } attrs })
            return;

        try
        {
#pragma warning disable CA1422
            var display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager?.DefaultDisplay;
#pragma warning restore CA1422
            var current = display?.GetMode();
            var modes = display?.GetSupportedModes();
            if (current is null || modes is null || modes.Length == 0)
                return;

            var best = current;
            foreach (var mode in modes)
            {
                if (mode.PhysicalWidth == current.PhysicalWidth &&
                    mode.PhysicalHeight == current.PhysicalHeight &&
                    mode.RefreshRate > best.RefreshRate)
                {
                    best = mode;
                }
            }

            if (best.ModeId != current.ModeId && best.RefreshRate > current.RefreshRate + 1f)
            {
                attrs.PreferredDisplayModeId = best.ModeId;
                Window.Attributes = attrs;
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"RequestHighestRefreshRate skipped: {ex.GetType().Name}");
        }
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
