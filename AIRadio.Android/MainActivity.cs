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
    Theme = "@style/Theme.TuanRadio",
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
    private AndroidRadioHost? _nightModeHost;
    private static int _starts;
    private static long _lastStopped;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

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
            _subscribedApp.ThemeDarkChanged -= OnAppThemeDarkChanged;
            _subscribedApp = null;
        }
        if (_nightModeHost is not null)
        {
            _nightModeHost.SettingsUpdated -= OnHostSettingsUpdated;
            _nightModeHost = null;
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

    [System.Runtime.Versioning.SupportedOSPlatform("android30.0")]
    private static void LogPreviousExit()
    {
        try
        {
            var app = global::Android.App.Application.Context;
            if (app.GetSystemService(ActivityService) is not ActivityManager manager) return;
            var exits = manager.GetHistoricalProcessExitReasons(null, 0, 8);
            var previous = exits?.Where(x => x.ProcessName == app.PackageName)
                .MaxBy(x => x.Timestamp);
            if (previous != null)
                Serilog.Log.Information("Last main process exit pid={Pid} reason={Reason} status={Status} timestampMs={Timestamp}",
                    previous.Pid, previous.Reason, previous.Status, previous.Timestamp);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("Process exit history unavailable ({ErrorType})", ex.GetType().Name);
        }
    }

    protected override void OnStart()
    {
        base.OnStart();

        var host = AndroidRadioHost.GetOrCreate(this);
        var start = System.Threading.Interlocked.Increment(ref _starts);
        var stopped = System.Threading.Interlocked.Exchange(ref _lastStopped, 0);
        Serilog.Log.Information("Activity started pid={Pid} start={Start} backgroundMs={BackgroundMs}",
            System.Environment.ProcessId, start, stopped == 0 ? -1L : SystemClock.ElapsedRealtime() - stopped);
        if (start == 1 && OperatingSystem.IsAndroidVersionAtLeast(30))
            _ = Task.Run(LogPreviousExit);

        // 系统语言变化会重建 Activity：回到前台时重新解析界面语言
        host.RefreshLanguage();
        host.PlatformBridge.AttachActivity(this);
        AIRadio.Android.Platform.AndroidHaptics.Attach(this);
        (Avalonia.Application.Current as App)?.AttachHost(host);
        (Avalonia.Application.Current as App)?.SetForegroundActive(true);
        SyncNightModeSubscription(host);
        ApplySystemBarsAppearance(host.SettingsStore.Current.IsDarkTheme);
        SyncBackCallbackSubscription();
        BindMediaService();
    }

    // 应用自己的界面模式跟着设置里的深浅色走（见 AndroidAppNightMode）：设置一变就同步
    private void SyncNightModeSubscription(AndroidRadioHost host)
    {
        if (ReferenceEquals(_nightModeHost, host))
            return;
        if (_nightModeHost is not null)
            _nightModeHost.SettingsUpdated -= OnHostSettingsUpdated;
        _nightModeHost = host;
        host.SettingsUpdated += OnHostSettingsUpdated;
        OnHostSettingsUpdated();
    }

    private void OnHostSettingsUpdated()
        => AIRadio.Android.Platform.AndroidAppNightMode.Apply(_nightModeHost?.ThemeMode);

    protected override void OnResume()
    {
        base.OnResume();
        var host = AndroidRadioHost.GetOrCreate(this);
        host.PlatformBridge.AttachActivity(this);
        AIRadio.Android.Platform.AndroidHaptics.Attach(this);
        (Avalonia.Application.Current as App)?.SetForegroundActive(true);
        host.NotifyWindowResumed();
        ApplySystemBarsAppearance(host.SettingsStore.Current.IsDarkTheme);
    }

    protected override void OnPause()
    {
        AndroidRadioHost.GetOrCreate(this).NotifyWindowPaused();
        (Avalonia.Application.Current as App)?.SetForegroundActive(false);
        base.OnPause();
    }

    protected override void OnStop()
    {
        System.Threading.Interlocked.Exchange(ref _lastStopped, SystemClock.ElapsedRealtime());
        Serilog.Log.Information("Activity stopped pid={Pid} finishing={Finishing} changingConfig={ChangingConfig}",
            System.Environment.ProcessId, IsFinishing, IsChangingConfigurations);
        var host = AndroidRadioHost.GetOrCreate(this);
        host.CheckpointPlaybackSession();
        (Avalonia.Application.Current as App)?.SetForegroundActive(false);
        (Avalonia.Application.Current as App)?.DetachHost();
        host.PlatformBridge.DetachActivity(this);
        AIRadio.Android.Platform.AndroidHaptics.Detach(this);
        ReleaseController();
        base.OnStop();
    }

    // 清单里声明了深浅色变化不重建 Activity：跟随系统时由宿主记下新的深浅色并通知换肤
    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        var host = AndroidRadioHost.GetOrCreate(this);
        host.ApplySystemDarkMode();
        ApplySystemBarsAppearance(host.SettingsStore.Current.IsDarkTheme);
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
            {
                _subscribedApp.CanHandleBackChanged -= OnAppCanHandleBackChanged;
                _subscribedApp.ThemeDarkChanged -= OnAppThemeDarkChanged;
            }
            _subscribedApp = app;
            app.CanHandleBackChanged += OnAppCanHandleBackChanged;
            app.ThemeDarkChanged += OnAppThemeDarkChanged;
        }
        OnAppCanHandleBackChanged(app.CanHandleBack);
        OnAppThemeDarkChanged(AndroidRadioHost.GetOrCreate(this).SettingsStore.Current.IsDarkTheme);
    }

    private void OnAppCanHandleBackChanged(bool canHandle)
    {
        if (_backCallback is not null)
            _backCallback.Enabled = canHandle;
    }

    private void OnAppThemeDarkChanged(bool isDark)
        => ApplySystemBarsAppearance(isDark);

    // 随应用内深浅色主题同步状态栏与导航栏图标前景色，避免浅色模式下状态栏出现白字白底
    private void ApplySystemBarsAppearance(bool isDark)
    {
        if (Window is not { } window || window.DecorView is not { } decorView)
            return;
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed)
                return;
            var controller = WindowCompat.GetInsetsController(window, decorView);
            if (controller is null)
                return;
            controller.AppearanceLightStatusBars = !isDark;
            controller.AppearanceLightNavigationBars = !isDark;
        });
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
