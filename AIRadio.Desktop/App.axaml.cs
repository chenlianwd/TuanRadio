using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using ReactiveUI;
using Serilog;

namespace AIRadio.Desktop;

public partial class App : Application
{
    private IServiceProvider? _serviceProvider;
    private PluginManager? _pluginManager;
    private MainWindowViewModel? _mainVm;
    private SmtcService? _smtcService;
    private OutputLossGuard? _outputLoss;
    private ThumbnailToolbarService? _thumbnailToolbar;
    private TrayIconService? _trayIconService;
    private IDisposable? _thumbnailFavoriteSub;
    private readonly UpdateRestartMarker _updateRestartMarker = new(UpdateRestartMarker.DefaultPath);
    private PluginOpenRequest? _pluginOpenRequest;
    private readonly System.Collections.Generic.Queue<string> _pendingPackages = new();
    private bool _reviewingPackage;
    private bool _windowOpened;
    private Task? _initializationTask;
    private readonly CancellationTokenSource _lifetimeCts = new();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void RegisterServices()
    {
        base.RegisterServices();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // MUST set before any ReactiveUI ViewModel is created
        RxApp.MainThreadScheduler = AvaloniaScheduler.Instance;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var appDataPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AIRadio");
            Directory.CreateDirectory(appDataPath);

            var logPath = Path.Combine(appDataPath, "logs", "airadio-.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Console()
                .WriteTo.File(logPath, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14)
                .CreateLogger();

            Log.Information("AI Radio starting...");

            // 界面文案宿主必须先于任何视图挂载；语言随后由设置加载时 Apply
            AppLanguageUi.Attach(this);

            // 全局兜底：未观察的任务异常标记已观察避免进程被撕掉，未处理域异常落日志便于事后排查
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Log.Error(e.Exception, "Unobserved task exception");
                e.SetObserved();
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Log.Fatal(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()),
                    "Unhandled AppDomain exception");

            try
            {
                var services = new ServiceCollection();
                ConfigureServices(services);
                _serviceProvider = services.BuildServiceProvider();

                var mainWindow = new Views.MainWindow();
                _mainVm = _serviceProvider.GetRequiredService<MainWindowViewModel>();
                mainWindow.DataContext = _mainVm;

                desktop.MainWindow = mainWindow;
                desktop.ShutdownRequested += OnShutdownRequested;
                _outputLoss = OutputLossGuard.Start(_serviceProvider.GetRequiredService<IAudioService>());
                // SMTC（系统媒体面板 + 耳机媒体键）挂载须待窗口 Show 后：Win32 HWND
                // 在 Show 时才创建，此处拿不到句柄；失败静默降级（同 KillOnCloseJob 语义）
                _smtcService = new SmtcService(
                    _serviceProvider.GetRequiredService<IAudioService>(),
                    _serviceProvider.GetRequiredService<PluginArtworkService>(),
                    _serviceProvider.GetRequiredService<Services.Music.MusicSourceBroker>());
                mainWindow.Opened += OnMainWindowOpenedForSmtc;
                // 任务栏悬停缩略图下方的媒体按钮行（上一首/播放暂停/下一首/心形收藏，
                // ITaskbarList3 Thumbnail Toolbar）：SMTC 无自定义按钮通道故走此路。
                // 心形点击转发主界面同款收藏命令；IsCurrentFavorite 变化驱动实/空心
                _thumbnailToolbar = new ThumbnailToolbarService(_serviceProvider.GetRequiredService<IAudioService>());
                _thumbnailToolbar.FavoritePressed += OnThumbnailFavoritePressed;
                _thumbnailFavoriteSub = _mainVm.WhenAnyValue(vm => vm.IsCurrentFavorite)
                    .Subscribe(liked => _thumbnailToolbar?.SetFavoriteState(liked));
                mainWindow.Opened += OnMainWindowOpenedForThumbnailToolbar;
                _trayIconService = new TrayIconService(_serviceProvider.GetRequiredService<IAudioService>(), _mainVm);
                mainWindow.Opened += OnMainWindowOpenedForTrayIcon;
                // 别的实例（双击 .trplugin 带起来的）交来的插件包：转到界面审查
                mainWindow.Opened += (_, _) =>
                {
                    _windowOpened = true;
                    ReviewPendingPackages();
                };
                _initializationTask = StartMusicAndInitializeAsync(_lifetimeCts.Token);

                Log.Information("AI Radio shell started successfully");
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Failed to start AI Radio");
                throw;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnMainWindowOpenedForSmtc(object? sender, EventArgs e)
    {
        if (sender is not Views.MainWindow window)
            return;
        // 一次性挂载：自解绑防窗口 hide/show 再次触发重复注册 SMTC
        window.Opened -= OnMainWindowOpenedForSmtc;
        _smtcService?.TryAttach(window);
    }

    /// <summary>thumbbar 点击经窗口消息路由，回调已在 UI 线程，直接执行命令。</summary>
    private void OnThumbnailFavoritePressed()
        => _mainVm?.ToggleCurrentFavoriteCommand.Execute().Subscribe();

    private void OnMainWindowOpenedForThumbnailToolbar(object? sender, EventArgs e)
    {
        if (sender is not Views.MainWindow window)
            return;
        // 一次性挂载：需任务栏按钮已存在（窗口 Show 后）
        window.Opened -= OnMainWindowOpenedForThumbnailToolbar;
        _thumbnailToolbar?.TryAttach(window);
    }

    private void OnMainWindowOpenedForTrayIcon(object? sender, EventArgs e)
    {
        if (sender is not Views.MainWindow window)
            return;
        window.Opened -= OnMainWindowOpenedForTrayIcon;
        _trayIconService?.TryAttach(window);
    }

    private async System.Threading.Tasks.Task StartMusicAndInitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();


            // 本地状态（设置/歌单/主题/简洁模式）恢复不依赖网络，先于音乐代理执行：
            // 设置页在窗口可交互时即显示真实配置，而不是等待 Node 代理就绪期间的空默认值。
            // 本地文件异常只降级为默认值，不得中断后续音乐代理与会话开场
            if (_mainVm != null)
            {
                try
                {
                    await _mainVm.LoadLocalStateAsync(cancellationToken);
                    if (_pluginManager != null) _ = _pluginManager.RefreshAsync();
                    // 双击 .trplugin 启动的：本地状态就绪后送到「我的音乐平台」里审查，不自动安装
                    OpenPluginPackage(PluginOpenRequest.FindPackage(
                        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Args ?? []));
                    _pluginOpenRequest = new PluginOpenRequest(DesktopAppPaths.Instance.AppDataDirectory);
                    _pluginOpenRequest.Start(package => Dispatcher.UIThread.Post(() => OpenPluginPackage(package)));
                    _ = Task.Run(RegisterPluginFileAssociation);
                    // 更新的自动检查等设置加载成功后再起：首次延迟 30 秒，不占启动
                    await _mainVm.StartUpdateAutoCheckAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to restore local state, continuing with music server startup");
                }
            }

            // 配置为播放器自带的本地运行时时，把它拉起来并预热：开台欢迎语只有 4 秒预算。
            // 与音乐代理并行（拉起要一两秒，不必让音乐启动等它），但必须早于会话开场。失败只记日志
            var managedOllamaTask = EnsureManagedOllamaAsync(cancellationToken);

            await managedOllamaTask;

            cancellationToken.ThrowIfCancellationRequested();
            // 会话开场（欢迎语/开播推荐/账号昵称）依赖音源代理就绪，放在代理之后。
            // 重启更新前是停着的，这一次启动也停在待机、不自动开播；更新前在播的照常开台
            var stayIdleAfterUpdate = _updateRestartMarker.TryConsume(
                _serviceProvider?.GetService<IAppUpdateService>()?.CurrentVersion, out var pausedBeforeUpdate)
                                     && pausedBeforeUpdate;
            if (_mainVm != null)
            {
                var broker = _serviceProvider?.GetService<Services.Music.MusicSourceBroker>();
                var hasSources = broker?.HasReadySource == true;
                if (!stayIdleAfterUpdate && !hasSources)
                    _mainVm.ShowIdleListeningOptions();
                await _mainVm.StartSessionAsync(cancellationToken, startStation: !stayIdleAfterUpdate && hasSources);
            }

            Log.Information("AI Radio initialized successfully");

        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Debug("AI Radio initialization cancelled during shutdown");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to initialize AI Radio services");
        }
    }

    /// <summary>
    /// 按已加载的设置决定要不要拉起托管的本地运行时（设置加载完成之后才调：标志与地址都在设置里）。
    /// 判定与容错在 ManagedOllamaLifetime，这里只把设置项递过去。
    /// </summary>
    internal Task EnsureManagedOllamaAsync(CancellationToken cancellationToken)
    {
        var settings = _mainVm?.SettingsVM;
        if (settings == null)
            return Task.CompletedTask;
        return ManagedOllamaLifetime.StartAsync(
            _serviceProvider,
            settings.OllamaManagedRuntime,
            settings.SelectedProvider,
            settings.Model,
            settings.BaseUrl,
            cancellationToken);
    }

    // 一定要在界面线程上调：开的是模态对话框，主窗口要先显示出来
    private void OpenPluginPackage(string? package)
    {
        if (package == null) return;
        _pendingPackages.Enqueue(package);
        ReviewPendingPackages();
    }

    private async void ReviewPendingPackages()
    {
        if (!_windowOpened || _reviewingPackage || _mainVm == null ||
            ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner }) return;
        _reviewingPackage = true;
        try
        {
            while (!_lifetimeCts.IsCancellationRequested && owner.PlatformImpl != null &&
                   _pendingPackages.TryDequeue(out var package))
            {
                try
                {
                    if (Views.MusicPlatformButton.Show(_mainVm, owner, package) is { } review)
                        await review;
                }
                catch (Exception ex) { Log.Warning(ex, "Could not open plugin review"); }
            }
        }
        finally { _reviewingPackage = false; }
    }

    // 安装版（有 Velopack 的安装目录）才登记 .trplugin 的打开方式；写不进去只记日志，不影响启动
    private void RegisterPluginFileAssociation()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && new Velopack.UpdateManager().IsInstalled)
                PluginFileAssociation.Register(exe);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not register the .trplugin file association");
        }
    }


    internal void ConfigureServices(IServiceCollection services)
    {
        var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        services.AddSingleton(http);
        services.AddSingleton<IAppPaths>(DesktopAppPaths.Instance);
        services.AddSingleton<IExternalLauncher>(DesktopExternalLauncher.Instance);
        services.AddSingleton<IUiDispatcher>(AvaloniaUiDispatcher.Instance);
        services.AddSingleton<IVoiceRecorder>(_ => new NaudioVoiceRecorder());
        // 由 AudioService 独占各底层音频后端生命周期，确保退出时统一经由有界后台清理排空，
        // 不被 DI 容器在 UI 线程绕过回调排空屏障直接同步释放原生句柄。
        services.AddSingleton<IAudioService>(sp => new AudioService(
            new LibVlcPlaybackEngine(),
            new NaudioTtsOutput(),
            new RadioSoundFxService(),
            new SpectrumAnalyzer()) { RecentMusic = new RecentMusicHistory(sp.GetRequiredService<IAppPaths>()) });
        // LLMService 独立持有无限超时且回环直连的客户端：不能复用上方 30 秒超时的共享 HttpClient，
        // 否则本地模型 3 分钟响应上限会在第 30 秒被强杀并触发无效重试
        services.AddSingleton<ILLMService>(_ => new LLMService(LLMService.CreateHttpClient()));
        services.AddSingleton<ITtsService>(sp => new TtsRouterService(
            sp.GetRequiredService<System.Net.Http.HttpClient>(),
            sp.GetRequiredService<ISecureStorage>()));
        services.AddSingleton<ISecureStorage, WindowsSecureStorage>();
        services.AddSingleton<MusicAccountStore>(sp =>
            new MusicAccountStore(sp.GetRequiredService<ISecureStorage>()));
        services.AddSingleton(sp =>
            new Services.Music.LocalLibraryProvider(sp.GetRequiredService<IAppPaths>()));
        services.AddSingleton<Services.Music.JamendoProvider>(sp =>
            new Services.Music.JamendoProvider(storage: sp.GetRequiredService<ISecureStorage>()));
        services.AddSingleton<Services.Music.AudiusProvider>(sp =>
            new Services.Music.AudiusProvider(storage: sp.GetRequiredService<ISecureStorage>()));
        services.AddSingleton<Services.Music.OpenSubsonicProvider>(sp =>
            new Services.Music.OpenSubsonicProvider(sp.GetRequiredService<ISecureStorage>()));
        services.AddSingleton<Services.Music.MusicSourceBroker>(sp =>
        {
            var plugins = sp.GetServices<Services.Music.PluginMusicProvider>();
            var broker = new Services.Music.MusicSourceBroker([
                sp.GetRequiredService<Services.Music.LocalLibraryProvider>(),
                sp.GetRequiredService<Services.Music.OpenSubsonicProvider>(),
                sp.GetRequiredService<Services.Music.AudiusProvider>(),
                sp.GetRequiredService<Services.Music.JamendoProvider>(), .. plugins]);
            var paths = sp.GetRequiredService<IAppPaths>();
            if (broker.Plugins.Count == 0)
                _pluginManager = new PluginManager(broker, paths.GetAppDataPath("music-plugin-approvals.json"),
                    new WindowsPluginPlatform(paths.GetAppDataPath("music-plugins")));
            return broker;
        });
        // 双接口指向同一 Broker 实例（docs/plans 2026-09-20 §3.3）
        services.AddSingleton<IMusicSearchService>(
            sp => sp.GetRequiredService<Services.Music.MusicSourceBroker>());
        services.AddSingleton<Services.Music.IMusicSourceBroker>(
            sp => sp.GetRequiredService<Services.Music.MusicSourceBroker>());
        services.AddSingleton<IDJService>(sp =>
            new DJService(
                sp.GetRequiredService<ILLMService>(),
                sp.GetRequiredService<ITtsService>(),
                sp.GetRequiredService<IMusicSearchService>(),
                sp.GetRequiredService<IListeningProfileService>()));
        services.AddSingleton<IRecommendationService>(sp =>
            new RecommendationService(
                sp.GetRequiredService<ILLMService>(),
                sp.GetRequiredService<IMusicSearchService>(),
                sp.GetRequiredService<IListeningProfileService>())
            {
                ActiveDjId = () => sp.GetRequiredService<IDJService>().DjId,
                LocalHistory = (sp.GetRequiredService<IAudioService>() as AudioService)?.RecentMusic
            });
        services.AddSingleton<IListeningProfileService>(sp =>
            new ListeningProfileService(
                sp.GetRequiredService<ILLMService>(),
                sp.GetRequiredService<IAppPaths>()));
        services.AddSingleton<ISttService, WhisperSttService>();
        services.AddSingleton<ILyricService>(sp =>
            new PluginLyricService(sp.GetRequiredService<Services.Music.MusicSourceBroker>()));
        services.AddSingleton(sp =>
            new PluginArtworkService(sp.GetRequiredService<Services.Music.MusicSourceBroker>()));
        services.AddSingleton<IWeatherService>(sp =>
            new WeatherService(sp.GetRequiredService<System.Net.Http.HttpClient>()));
        services.AddSingleton<IAppUpdateService>(sp =>
            new AppUpdateService(
                sp.GetRequiredService<System.Net.Http.HttpClient>(),
                beforeRestart: PrepareForUpdateRestart));
        services.AddSingleton<IRadioBrowserService>(sp =>
            new RadioBrowserClient(sp.GetRequiredService<System.Net.Http.HttpClient>()));
        services.AddSingleton<ICustomRadioStorage>(sp =>
            new CustomRadioStorage(sp.GetRequiredService<IAppPaths>()));
        services.AddSingleton<IRadioStreamProbeService>(sp =>
            new RadioStreamProbeService(sp.GetRequiredService<System.Net.Http.HttpClient>()));
        services.AddSingleton<IPlaylistFileParser>(_ => new PlaylistFileParser());
        services.AddSingleton<IPodcastRssService>(_ => new PodcastRssService());
        services.AddSingleton<IPodcastStorage>(sp =>
            new PodcastStorage(sp.GetRequiredService<IAppPaths>()));
        services.AddSingleton<IPodcastOpmlService>(_ => new PodcastOpmlService());
        services.AddSingleton<IPodcastTranscriptionService>(sp =>
            new PodcastTranscriptionService(sp.GetRequiredService<ISttService>()));
        services.AddSingleton<Services.WebRemote.IWebRemoteService>(_ => new Services.WebRemote.WebRemoteService());
        services.AddSingleton<ISleepTimerService, SleepTimerService>();
        // 播放器自带的本地大模型运行时：子进程管理器登记成可释放的单例（容器释放时顺带停掉进程），
        // 部署编排围绕它组装。正常退出与更新重启两条路径还会提前显式停一次
        services.AddSingleton(_ => new OllamaManagedServer(
            new OllamaApiClient(OllamaApiClient.CreateLoopbackClient())));
        services.AddSingleton<IOllamaLocalSetup>(sp => OllamaLocalSetup.CreateDefault(
            sp.GetRequiredService<OllamaManagedServer>()));
        // 真实用户数据路径只在这里落定；测试构造 MainWindowViewModel 必须显式传临时路径（编译期强制）
        services.AddSingleton(sp =>
        {
            var mainVm = new MainWindowViewModel(
                sp.GetRequiredService<IAudioService>(),
                sp.GetRequiredService<IDJService>(),
                sp.GetRequiredService<ILLMService>(),
                sp.GetRequiredService<ISecureStorage>(),
                sp.GetRequiredService<IMusicSearchService>(),
                sp.GetRequiredService<ISttService>(),
                PlaylistViewModel.DefaultPlaylistFile,
                SettingsViewModel.DefaultSettingsFile,
                accountStore: sp.GetRequiredService<MusicAccountStore>(),
                httpClient: sp.GetRequiredService<System.Net.Http.HttpClient>(),
                lyricService: sp.GetRequiredService<ILyricService>(),
                listeningProfile: sp.GetRequiredService<IListeningProfileService>(),
                weatherService: sp.GetRequiredService<IWeatherService>(),
                localLibrary: sp.GetRequiredService<Services.Music.LocalLibraryProvider>(),
                openSubsonic: sp.GetRequiredService<Services.Music.OpenSubsonicProvider>(),
                audius: sp.GetRequiredService<Services.Music.AudiusProvider>(),
                jamendo: sp.GetRequiredService<Services.Music.JamendoProvider>(),
                ttsService: sp.GetRequiredService<ITtsService>(),
                appUpdateService: sp.GetRequiredService<IAppUpdateService>(),
                radioBrowserService: sp.GetRequiredService<IRadioBrowserService>(),
                sleepTimerService: sp.GetRequiredService<ISleepTimerService>(),
                customRadioStorage: sp.GetRequiredService<ICustomRadioStorage>(),
                radioStreamProbeService: sp.GetRequiredService<IRadioStreamProbeService>(),
                playlistFileParser: sp.GetRequiredService<IPlaylistFileParser>(),
                podcastRssService: sp.GetRequiredService<IPodcastRssService>(),
                podcastStorage: sp.GetRequiredService<IPodcastStorage>(),
                webRemoteService: sp.GetRequiredService<Services.WebRemote.IWebRemoteService>(),
                podcastOpmlService: sp.GetRequiredService<IPodcastOpmlService>(),
                podcastTranscriptionService: sp.GetRequiredService<IPodcastTranscriptionService>());
            // 本地部署服务在主 VM 建好之后接上：设置页的构造签名不必为它再开一个可选参数
            mainVm.SettingsVM.OllamaLocalSetup = sp.GetRequiredService<IOllamaLocalSetup>();
            return mainVm;
        });
    }

    private void PrepareForUpdateRestart()
    {
        Log.Information("Preparing for Velopack update restart...");
        _outputLoss?.Dispose();
        // 更新前是不是停着的记下来：重启后的第一次启动照此停在待机，不自动开播（要在停播之前看）
        var wasPlaying = _serviceProvider?.GetService<IAudioService>() is { IsPlaying: true };
        _updateRestartMarker?.Save(_mainVm?.SettingsVM.UpdateTargetVersion, paused: !wasPlaying);
        _pluginManager?.Dispose();
        try
        {
            _trayIconService?.Dispose();
            if (_serviceProvider?.GetService<IAudioService>() is IDisposable audioDisposable)
                audioDisposable.Dispose();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Early audio dispose failed before update restart");
        }
        // 更新重启不经 DI 容器释放：播放器拉起的本地运行时要在这里显式停掉
        ManagedOllamaLifetime.Stop(_serviceProvider);
        Log.CloseAndFlush();
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        _outputLoss?.Dispose();
        Log.Information("AI Radio shutting down...");
        // 声音是"应用还活着"最直接的信号：关窗第一步先停播，不让窗口消失后
        // 音乐继续放。AudioService.Dispose 幂等且原生清理在后台线程进行（UI
        // 最多等 2s 上限），DI 容器稍后的再次释放是无害空转；VM 层随后的解
        // 订阅对已释放实例安全（事件解绑无状态依赖）。
        try
        {
            if (_serviceProvider?.GetRequiredService<IAudioService>() is IDisposable audioDisposable)
                audioDisposable.Dispose();
            Log.Information("Shutdown trace: audio service disposed first");
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Early audio dispose failed during shutdown");
        }
        _lifetimeCts.Cancel();
        Log.Information("Shutdown trace: lifetime cancelled");
        _pluginOpenRequest?.Dispose();
        _pluginManager?.Dispose();
        _mainVm?.Dispose();
        Log.Information("Shutdown trace: main view model disposed");
        _trayIconService?.Dispose();
        Log.Information("Shutdown trace: tray icon disposed");
        // 先于 DI 容器释放（AudioService 随后销毁），移除按钮回调并置 SMTC 关闭态
        _smtcService?.Dispose();
        _outputLoss?.Dispose();
        Log.Information("Shutdown trace: smtc disposed");
        // 还原 wndproc 子类化并销毁按钮图标（窗口仍在，安全拆除）
        _thumbnailFavoriteSub?.Dispose();
        if (_thumbnailToolbar != null)
        {
            _thumbnailToolbar.FavoritePressed -= OnThumbnailFavoritePressed;
            _thumbnailToolbar.Dispose();
        }
        Log.Information("Shutdown trace: thumbnail toolbar disposed");
        // 先于音乐代理与 DI 容器释放：模型进程占着显存，越早收走越好
        ManagedOllamaLifetime.Stop(_serviceProvider);
        (_serviceProvider as IDisposable)?.Dispose();
        Log.Information("Shutdown trace: DI container disposed");
        Log.CloseAndFlush();
    }

}
