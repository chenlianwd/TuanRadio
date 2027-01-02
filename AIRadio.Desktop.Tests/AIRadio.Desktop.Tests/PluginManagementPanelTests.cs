using AIRadio.Desktop.Services;
using System.Reactive.Linq;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;
using TuanRadio.Plugins;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class PluginManagementPanelTests
{
    private static readonly string Pin = new('F', 64);
    private sealed class Platform : IPluginPlatform, IMusicChannel, IPluginImporter
    {
        public int Calls;
        public bool FailOpen;
        public event Action? Changed { add { } remove { } }
        public VerifiedPlugin[] Items = [new(new(1, "plugin.demo", "Demo", "org.demo", 2,
            Capability.Search | Capability.Resolve, "media.example.invalid"), "org.demo", Pin, 2,
            PluginManifest.Supported)];
        public PluginScan Scan() => new(Items);
        public Task ImportAsync(Stream package, CancellationToken token) => throw new NotSupportedException();
        public Task<IPluginPreview> PreviewAsync(Stream package, CancellationToken token) => throw new NotSupportedException();
        public void Remove(VerifiedPlugin reviewed) => Items = Items.Where(i => i != reviewed).ToArray();
        public Task<IMusicChannel> OpenAsync(VerifiedPlugin reviewed, Action lost, CancellationToken token)
            => FailOpen ? Task.FromException<IMusicChannel>(new IOException("Cannot bind plugin")) : Task.FromResult<IMusicChannel>(this);
        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken token)
        {
            Calls++;
            var r = MusicProtocol.ReadRequest(data);
            Assert.Equal(Operation.Hello, r.Operation);
            return Task.FromResult(MusicProtocol.Encode(new Reply(r.Version, r.RequestId, r.Generation,
                r.Operation, Status.Ok, "plugin.demo", PluginManifest.Supported)));
        }
        public void Dispose() { }
    }

    [AvaloniaFact]
    public async Task SearchOpensOnlyTheMissingPlaybackGrantWithoutAutoConsent()
    {
        var folder = Directory.CreateTempSubdirectory("plugin-playback-");
        var platform = new Platform();
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);
        using var vm = SearchDrawerTests.CreateViewModel(new Mock<IMusicSearchService>(), folder.FullName, broker);
        var app = Application.Current!;
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        app.Styles.Add(theme);
        var window = new MainWindow { DataContext = vm, IsExplicitExit = true };
        try
        {
            Assert.True(await manager.RefreshAsync());
            Assert.True(await manager.PairAsync(platform.Items.Single(), Pin, Capability.Search));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (manager.Snapshot.Listings.Single().Status != PluginStatus.Connected)
                await Task.Delay(10, timeout.Token);
            window.Show();
            await vm.ToggleSearchCommand.Execute().FirstAsync();
            await vm.PlaylistVM.PlayOnlineCommand.Execute(new OnlineTrack { Id = "plugin.demo:42", Title = "Demo" }).FirstAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("plugin.demo", vm.PlaylistVM.PlaybackPermissionProvider);
            var button = window.FindDescendantOfType<SearchDrawer>()!.FindControl<Button>("AllowPlaybackButton")!;
            Assert.True(button.IsEffectivelyVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            var panel = dialog.FindDescendantOfType<PluginManagementPanel>()!;
            var draft = Assert.Single(panel.CaptureDrafts());
            Assert.Equal(Capability.Resolve, draft.Requested);
            Assert.Equal(Capability.Search | Capability.Resolve, draft.Selected);
            Assert.Equal(Capability.Search, broker.Plugins.Single().Granted);
            dialog.Close();
            vm.PlaylistVM.SetSearchStatus(() => "next");
            Assert.Null(vm.PlaylistVM.PlaybackPermissionProvider);
        }
        finally
        {
            window.Close();
            app.Styles.Remove(theme);
            folder.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task PairingRequiresPinAndExplicitSelectionThenSupportsDisableAndConfirmedRemoval()
    {
        var lang = AppLanguage.Current;
        AppLanguage.Apply("en");
        var folder = Directory.CreateTempSubdirectory("plugin-ui-");
        var platform = new Platform();
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);
        var panel = new PluginManagementPanel(manager);
        var window = new Window { Content = new ScrollViewer { Content = panel }, Width = 340, Height = 640 };
        IEnumerable<T> Controls<T>() => panel.GetVisualDescendants().OfType<T>();
        Button? Find(string title) => Controls<Button>().SingleOrDefault(b => b.Content as string == title);
        void Click(string title)
        {
            var button = Assert.IsType<Button>(Find(title));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        async Task Wait(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
        }
        try
        {
            await manager.RefreshAsync();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click("▸  Manage music plugins");
            await Wait(() => Find("Pair") != null);
            Click("Pair");
            Assert.Contains(Controls<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.Contains("org.demo") == true);
            Assert.Contains(Controls<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.Contains("media.example.invalid") == true);
            var group = Controls<CheckBox>().First();
            var checks = Controls<CheckBox>().Skip(1).ToArray();
            Assert.Equal(3, checks.Length);
            Assert.True(checks[0].IsChecked);
            Assert.True(checks[1].IsChecked);
            Assert.True(checks[2].IsEnabled);
            Assert.False(checks[2].IsChecked);
            group.IsChecked = false;
            Assert.False(checks[0].IsChecked);
            Assert.False(checks[1].IsChecked);
            Assert.False(Find("Confirm and enable")!.IsEnabled);
            checks[0].IsChecked = checks[1].IsChecked = true;
            Assert.True(checks[2].IsEnabled);
            checks[2].IsChecked = true;
            checks[0].IsChecked = checks[1].IsChecked = false;
            Assert.False(checks[2].IsEnabled);
            Assert.All(checks, c => Assert.False(c.IsChecked));
            var input = Assert.Single(Controls<TextBox>());
            input.Text = new string('0', 64);
            checks[0].IsChecked = true;
            Assert.Null(group.IsChecked);
            Click("Confirm and enable");
            Assert.Equal(0, platform.Calls);
            Assert.Contains(Controls<TextBlock>(), t => t.Text?.Contains("Fingerprint mismatch") == true);
            input.Text = Pin;
            var baseItem = platform.Items.Single();
            platform.Items = [baseItem, baseItem with
            {
                Manifest = baseItem.Manifest with { ProviderId = "plugin.peer", Package = "org.peer", DisplayName = "Peer" },
                Package = "org.peer"
            }];
            await manager.RefreshAsync();
            await Wait(() => Controls<Button>().Count(b => b.Content as string == "Pair") == 2);
            Assert.Same(input, Assert.Single(Controls<TextBox>()));
            Assert.Equal(Pin, input.Text);
            Assert.True(checks[0].IsChecked);
            platform.Items = [baseItem];
            await manager.RefreshAsync();
            await Wait(() => Controls<Button>().Count(b => b.Content as string == "Pair") == 1);
            Click("Confirm and enable");
            await Wait(() => Find("Disable") != null && broker.Plugins.Count == 1);
            Assert.Equal(Capability.Search, broker.Plugins.Single().Granted);
            await Wait(() => Find("More ▾") != null);
            Click("More ▾");
            await Wait(() => Find("Permissions") != null);
            Click("Permissions");
            Assert.Null(Controls<CheckBox>().First().IsChecked);
            Assert.True(Controls<CheckBox>().Skip(1).First().IsChecked);
            Assert.False(Controls<CheckBox>().Last().IsChecked);
            Click("Cancel");
            Click("Details");
            Assert.NotNull(Find("Copy diagnostics"));
            var preview = Controls<TextBlock>().Single(t => t.Text?.Contains("Active=Search") == true).Text;
            Click("Copy diagnostics");
            await Wait(() => Controls<TextBlock>().Any(t => t.Text?.StartsWith("Copied the summary") == true));
            Assert.Equal(preview, await window.Clipboard!.TryGetTextAsync());
            Assert.Equal(1, platform.Calls);
            Click("Permissions");
            var edit = Controls<CheckBox>().Skip(1).ToArray();
            edit[1].IsChecked = true;
            edit[2].IsChecked = true;
            Assert.Empty(Controls<TextBox>());
            Click("Confirm and enable");
            await Wait(() => broker.HasReadySource && Find("Disable") != null);
            Assert.True(Assert.Single(manager.Snapshot.Approvals).AllowDj);
            var qualityBox = Assert.Single(Controls<ComboBox>());
            qualityBox.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            await Wait(() => manager.Snapshot.Approvals.Single().PreferredQuality == "high");
            Click("Disable");
            await Wait(() => Find("Enable") != null);
            Assert.Empty(broker.Plugins);
            Click("Enable");
            await Wait(() => broker.Plugins.Count == 1 && Find("Disable") != null &&
                manager.Snapshot.Listings.Single().Status == PluginStatus.Connected);
            Dispatcher.UIThread.RunJobs();
            Click("More ▾");
            Click("Forget");
            Assert.Single(broker.Plugins);
            Click("Confirm removal");
            await Wait(() => Find("Pair") != null);
            Assert.Empty(broker.Plugins);
            var original = platform.Items.Single();
            platform.Items = [original, original with
            {
                Manifest = original.Manifest with { ProviderId = "plugin.other", Package = "org.other" },
                Package = "org.other"
            }];
            await manager.RefreshAsync();
            await Wait(() => Controls<Button>().Count(b => b.Content as string == "Remove package") == 2);
            Assert.Null(Find("Pair"));
            var remove = Controls<Button>().Last(b => b.Content as string == "Remove package");
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, platform.Items.Length);
            Click("Confirm deletion");
            await Wait(() => Find("Pair") != null);
            Assert.Equal(original, Assert.Single(platform.Items));
            platform.Items = [];
            Assert.True(await manager.RefreshAsync());
            await Wait(() => Controls<TextBlock>().Any(t => t.Text?.Contains(".trplugin") == true));
            platform.Items = [original with { Manifest = original.Manifest with { MediaHost = "offline.invalid" } }];
            Assert.True(await manager.RefreshAsync());
            await Wait(() => Controls<TextBlock>().Any(t => t.Text?.Contains("No audio") == true));
            Click("Pair");
            Assert.Equal(3, Controls<CheckBox>().Count());
            AppLanguage.Apply("zh");
            await Wait(() => Find("配对") != null);
        }
        finally
        {
            window.Close();
            manager.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(lang);
        }
    }

    [Fact]
    public void DiagnosticSummaryExcludesPublisherTextAndLocalPairingData()
    {
        var basePlugin = new Platform().Items.Single();
        var plugin = basePlugin with
        {
            Manifest = basePlugin.Manifest with { MediaHost = "*.cdn.example.invalid,img.example.invalid" },
            Revision = "private-revision"
        };
        var report = PluginManagementPanel.DiagnosticSummary(
            new(plugin, PluginStatus.Ready, Capability.Search, Failure: PluginFailure.Transport, Attempts: 3),
            new(plugin.Manifest, Pin, Capability.Search, true, plugin.Revision));
        Assert.Contains("Status=Ready", report);
        Assert.Contains("Failure=Transport Attempts=3", report);
        Assert.Contains("Approved=Search", report);
        Assert.Contains("Active=None", report);
        foreach (var secret in new[] { plugin.Manifest.ProviderId, plugin.Manifest.DisplayName, plugin.Manifest.MediaHost,
            "*.cdn.example.invalid", "img.example.invalid", plugin.Package, plugin.Revision, Pin })
            Assert.DoesNotContain(secret, report);
    }

    [AvaloniaFact]
    public async Task AttentionFilterPreservesInputAndExplainsUpgradeAndMissingInstallation()
    {
        var lang = AppLanguage.Current;
        AppLanguage.Apply("en");
        var folder = Directory.CreateTempSubdirectory("plugin-filter-");
        var platform = new Platform();
        var original = platform.Items.Single();
        var peer = original with
        {
            Manifest = original.Manifest with { ProviderId = "plugin.peer", Package = "org.peer", DisplayName = "Peer" },
            Package = "org.peer"
        };
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);
        var panel = new PluginManagementPanel(manager);
        var window = new Window { Content = new ScrollViewer { Content = panel }, Width = 340, Height = 640 };
        IEnumerable<T> Visible<T>() where T : Control => panel.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        bool Has(string text) => Visible<TextBlock>().Any(t => t.Text?.Contains(text) == true);
        void Click(string title)
        {
            var button = Visible<Button>().Single(b => b.Content as string == title);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        try
        {
            Assert.True(await manager.RefreshAsync());
            Assert.True(await manager.PairAsync(original, Pin, Capability.Search));
            Assert.True(await manager.EnableAsync(original.Manifest.ProviderId, false));
            platform.Items = [original, peer];
            Assert.True(await manager.RefreshAsync());
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.True(Has("Needs attention 1 · Disabled 1"));
            Click("▸  Manage music plugins");
            Click("Pair");
            var input = Assert.Single(Visible<TextBox>());
            input.Text = Pin;
            // Android reuses the panel when rebuilding its source list after a peer reconnects.
            var scroll = Assert.IsType<ScrollViewer>(window.Content);
            scroll.Content = null;
            Dispatcher.UIThread.RunJobs();
            scroll.Content = panel;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(input, Assert.Single(Visible<TextBox>()));
            Click("Needs attention");
            Assert.False(Has("Demo ·"));
            Assert.True(Has("Peer ·"));
            Click("Show all");
            Assert.True(Has("Demo ·"));
            Assert.Equal(Pin, Assert.Single(Visible<TextBox>()).Text);
            Click("▾  Manage music plugins");
            Click("▸  Manage music plugins");
            platform.Items = [original with
            {
                Version = 3, Manifest = original.Manifest with { Version = 3, Requested = Capability.Search | Capability.Lyrics }
            }];
            Assert.True(await manager.RefreshAsync());
            Dispatcher.UIThread.RunJobs();
            Assert.True(Has("New requests · Read lyrics"));
            Assert.True(Has("No longer requested · Play music"));
            Click("Permissions");
            var checks = Visible<CheckBox>().ToArray();
            Assert.True(checks[0].IsChecked);
            Assert.False(checks[1].IsChecked);
            platform.Items = [];
            Assert.True(await manager.RefreshAsync());
            Dispatcher.UIThread.RunJobs();
            Assert.True(Has("Showing the last pairing"));
            Assert.Empty(Visible<TextBox>());
            AppLanguage.Apply("zh");
            Dispatcher.UIThread.RunJobs();
            Assert.True(Has("这里只显示上次配对信息"));
        }
        finally
        {
            window.Close();
            manager.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(lang);
        }
    }

    private sealed class StubCompanionLaunch(Func<PluginManagementPanel.CompanionLaunchResult> onStart, Action? onDispose = null)
        : PluginManagementPanel.ICompanionLaunch
    {
        public PluginManagementPanel.CompanionLaunchResult TryStart() => onStart();
        public void Dispose() => onDispose?.Invoke();
    }

    [AvaloniaFact]
    public async Task AppInfoButtonAndAndroidBindFailureGuidanceAppearWhenCallbackProvided()
    {
        var lang = AppLanguage.Current;
        AppLanguage.Apply("zh");
        var folder = Directory.CreateTempSubdirectory("plugin-ui-android-");
        var platform = new Platform { FailOpen = true };
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);
        string? openedPackage = null;
        VerifiedPlugin? launched = null;
        bool allowLaunch = false;
        int disposed = 0;
        var panel = new PluginManagementPanel(manager, pkg => { openedPackage = pkg; return true; },
            prepareCompanion: item => new StubCompanionLaunch(
                () => { launched = item; return allowLaunch ? PluginManagementPanel.CompanionLaunchResult.Started : PluginManagementPanel.CompanionLaunchResult.Failed; },
                () => Interlocked.Increment(ref disposed)));
        var window = new Window { Content = new ScrollViewer { Content = panel }, Width = 340, Height = 640 };
        IEnumerable<T> Controls<T>() => panel.GetVisualDescendants().OfType<T>();
        Button? Find(string title) => Controls<Button>().SingleOrDefault(b => b.Content as string == title);
        void Click(string title)
        {
            var button = Assert.IsType<Button>(Find(title));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        async Task Wait(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
        }
        try
        {
            await manager.RefreshAsync();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click("▸  管理音乐插件");
            await Wait(() => Find("应用信息") != null);
            Click("应用信息");
            Assert.Equal("org.demo", openedPackage);
            Assert.Null(Find("打开配套应用"));
            Assert.True(await manager.PairAsync(platform.Items.Single(), Pin, Capability.Search));
            await Wait(() => Find("打开配套应用") != null);
            Assert.Contains(Controls<TextBlock>(), t => t.Text?.Contains("关联启动") == true);
            Assert.Null(launched);
            Click("打开配套应用");
            bool LaunchFailed() => Controls<TextBlock>().Any(t => t.IsVisible && t.Text?.Contains("无法打开配套应用") == true);
            await Wait(() => launched == platform.Items.Single() && LaunchFailed() && Find("打开配套应用")!.IsEnabled);
            Assert.Equal(1, Volatile.Read(ref disposed));
            allowLaunch = true;
            Click("打开配套应用");
            await Wait(() => !LaunchFailed() && Volatile.Read(ref disposed) == 2 && Find("打开配套应用")!.IsEnabled);
            platform.FailOpen = false;
            await manager.RefreshOnResumeAsync();
            await Wait(() => broker.Plugins.Count == 1 && Find("打开配套应用") == null);
        }
        finally
        {
            window.Close();
            manager.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(lang);
        }
    }

    private sealed class RematchChannel : IMusicChannel
    {
        public int SearchCalls;
        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken token)
        {
            var r = MusicProtocol.ReadRequest(data);
            var reply = new Reply(r.Version, r.RequestId, r.Generation, r.Operation, Status.Ok);
            return Task.FromResult(MusicProtocol.Encode(r.Operation switch
            {
                Operation.Hello => reply with { Provider = "plugin.demo", Capabilities = Capability.Search | Capability.Resolve },
                Operation.Search => HandleSearch(reply),
                _ => throw new InvalidOperationException()
            }));
        }

        private Reply HandleSearch(Reply reply)
        {
            SearchCalls++;
            return reply with { Songs = [new("s1", "Morning Lights", "Singer", "Sunrise", 180000)] };
        }
    }

    [AvaloniaFact]
    public async Task BatchRematchPanelChoosesPluginTargetLocksAfterSearchAndShowsOriginAndSuggestion()
    {
        var lang = AppLanguage.Current;
        AppLanguage.Apply("en");
        var channel = new RematchChannel();
        var binding = new PluginBinding("plugin.demo", "Demo", Pin, "org.demo", "media.example.invalid",
            Capability.Search | Capability.Resolve);
        var plugin = await PluginMusicProvider.ConnectAsync(binding, Pin, "org.demo", channel, default);
        var other = new Moq.Mock<IMusicProvider>(Moq.MockBehavior.Strict);
        other.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("other", "Other"));
        var broker = new MusicSourceBroker(other.Object, plugin);
        var original = new AIRadio.Desktop.Models.Track
        {
            Id = "legacy-1",
            SourceId = "netease:123",
            Title = "Morning Lights",
            Artist = "Singer",
            Album = "Sunrise",
            Duration = TimeSpan.FromSeconds(180)
        };
        using var batch = new BatchRematch([original], broker, null, "All enabled", (_, _) => Task.FromResult(true), TimeSpan.Zero);
        using var panel = new BatchRematchPanel(batch);
        var window = new Window { Content = new ScrollViewer { Content = panel }, Width = 420, Height = 640 };
        IEnumerable<T> Controls<T>() => panel.GetVisualDescendants().OfType<T>();
        Button? Find(string title) => Controls<Button>().SingleOrDefault(b => b.Content as string == title);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var targetPicker = Assert.Single(Controls<ComboBox>());
            Assert.True(targetPicker.IsEnabled);
            Assert.Equal(2, targetPicker.Items.Count);
            Assert.Equal("Only search plugin · Demo", targetPicker.Items[1]);
            targetPicker.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            var start = Assert.IsType<Button>(Find("Start"));
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!batch.Rows.Single().Searched)
            {
                await Task.Delay(10, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, channel.SearchCalls);
            other.Verify(x => x.SearchAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<int>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
            Assert.False(targetPicker.IsEnabled);
            var texts = Controls<TextBlock>().Select(t => t.Text ?? "").ToArray();
            Assert.Contains(texts, t => t.Contains("Original source · NetEase Cloud Music"));
            Assert.Contains(texts, t => t.Contains("Suggested · ") && t.Contains("Morning Lights"));
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(lang);
        }
    }

    [AvaloniaFact]
    public async Task ManagementPanelDistinguishesConnectionFailureSignatureChangeAndReconsent()
    {
        var lang = AppLanguage.Current;
        var folder = Directory.CreateTempSubdirectory("plugin-states-");
        var platform = new Platform { FailOpen = true };
        var original = platform.Items.Single();
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);
        string? openedAppInfo = null;
        var panel = new PluginManagementPanel(manager, pkg => { openedAppInfo = pkg; return true; });
        var window = new Window { Content = new ScrollViewer { Content = panel }, Width = 360, Height = 680 };

        IEnumerable<T> Visible<T>() where T : Control => panel.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        Button? Find(string title) => Visible<Button>().SingleOrDefault(b => b.Content as string == title);
        bool HasText(string fragment) => Visible<TextBlock>().Any(t => t.Text?.Contains(fragment, StringComparison.Ordinal) == true);
        void Click(string title)
        {
            var button = Assert.IsType<Button>(Find(title));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        async Task Wait(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!condition())
            {
                await Task.Delay(15, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
        }

        try
        {
            AppLanguage.Apply("zh");
            await manager.RefreshAsync();
            Assert.True(await manager.PairAsync(original, Pin, Capability.Search | Capability.Resolve));
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click("▸  管理音乐插件");

            // 1. Connection failure after 3 transport attempts: shows App info, Reconnect, and Details summary.
            await Wait(() => Find("重新连接") != null);
            Assert.True(HasText("连接失败"));
            Assert.True(HasText("打开插件后返回电台会重试一次"));
            Assert.NotNull(Find("应用信息"));
            Click("应用信息");
            Assert.Equal("org.demo", openedAppInfo);
            Click("更多 ▾");
            Click("诊断");
            Assert.True(HasText("Status=Ready"));
            Assert.True(HasText("Failure=Transport Attempts=3"));
            Click("关闭");

            // Manual reconnect succeeds once transport recovers.
            platform.FailOpen = false;
            Click("重新连接");
            await Wait(() => HasText("已连接") && broker.Plugins.Count == 1);

            // 2. Signature change (Untrusted): distinct status & guidance, offers Forget, NOT Reconnect or Permissions.
            var newSigner = new string('9', 64);
            platform.Items = [original with { SignerSha256 = newSigner }];
            await manager.RefreshAsync();
            await Wait(() => HasText("身份或域名不符"));
            Assert.True(HasText("向发布者核实签名"));
            Assert.True(HasText("保留原安装和登录"));
            Assert.True(HasText("同签名的新版本"));
            Assert.NotNull(Find("解除信任"));
            Assert.Null(Find("重新连接"));
            Assert.Null(Find("更改授权"));
            Click("更多 ▾");
            Assert.NotNull(Find("应用信息"));
            Click("诊断");
            Assert.True(HasText("Status=Untrusted"));
            Assert.True(HasText(newSigner));
            Click("关闭");

            // 3. Needs re-consent (same signer, newer version + added capability): offers Permissions, NOT Reconnect.
            platform.Items = [original with
            {
                Version = 3,
                Manifest = original.Manifest with { Version = 3, Requested = Capability.Search | Capability.Resolve | Capability.Lyrics }
            }];
            await manager.RefreshAsync();
            await Wait(() => Find("更改授权") != null);
            Assert.True(HasText("需重新授权"));
            Assert.True(HasText("上次确认 v2"));
            Assert.True(HasText("新增申请"));
            Assert.NotNull(Find("更改授权"));
            Assert.Null(Find("重新连接"));
            Click("更多 ▾");
            Click("诊断");
            Assert.True(HasText("Status=NeedsConsent"));
            Assert.True(HasText("LastApprovedVersion=2"));

            // English consistency check.
            AppLanguage.Apply("en");
            await Wait(() => HasText("Review required") && Find("Permissions") != null);
        }
        finally
        {
            window.Close();
            manager.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(lang);
        }
    }

    [AvaloniaTheory]
    [InlineData("zh", true, 320)]
    [InlineData("en", false, 320)]
    [InlineData("zh", false, 520)]
    [InlineData("en", true, 520)]
    public async Task PluginPanelsConsistentAcrossNarrowWidthThemesLanguagesAndLongTitles(string language, bool dark, double width)
    {
        var prevLang = AppLanguage.Current;
        var folder = Directory.CreateTempSubdirectory("plugin-layout-");
        var longName = "VeryLongPluginDisplayNameForNarrowScreenConsistencyCheck 音乐插件超长名称测试 2026";
        var platform = new Platform
        {
            FailOpen = true,
            Items = [new(new(1, "plugin.long", longName, "org.example.verylongpluginpackagename", 5,
                Capability.Search | Capability.Resolve | Capability.Playlists, "media.example.invalid"),
                "org.example.verylongpluginpackagename", Pin, 5, PluginManifest.Supported)]
        };
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);
        var panel = new PluginManagementPanel(manager, _ => true);
        var scroller = new ScrollViewer { Content = panel, Width = width, Height = 640 };
        var window = new Window
        {
            Content = scroller,
            Width = width,
            Height = 640,
            RequestedThemeVariant = dark ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light
        };

        try
        {
            AppLanguage.Apply(language);
            await manager.RefreshAsync();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var heading = Assert.Single(panel.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible);
            heading.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Primary buttons must remain visible, clickable (min height >= 34), and not overflow narrow viewport.
            var visibleButtons = panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            Assert.NotEmpty(visibleButtons);
            foreach (var button in visibleButtons)
            {
                Assert.True(button.Bounds.Height >= 34, $"Button '{button.Content}' height {button.Bounds.Height} < 34");
                Assert.True(button.Bounds.Width > 0 && button.Bounds.Right <= width + 2,
                    $"Button '{button.Content}' overflows width {width}: Right={button.Bounds.Right}");
            }
            // Wrapping text blocks must not clip horizontally beyond viewport width.
            var visibleTexts = panel.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToArray();
            Assert.Contains(visibleTexts, t => t.Text!.Contains(longName, StringComparison.Ordinal));
            foreach (var tb in visibleTexts)
            {
                Assert.True(tb.Bounds.Width <= width + 2, $"TextBlock '{tb.Text}' width {tb.Bounds.Width} exceeds {width}");
            }
        }
        finally
        {
            window.Close();
            manager.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(prevLang);
        }
    }

    [AvaloniaFact]
    public async Task PermissionDraftsSurvivePanelRecreationAndDropOnCancelUpdateOrResignWithoutCrossTalk()
    {
        var lang = AppLanguage.Current;
        AppLanguage.Apply("en");
        var folder = Directory.CreateTempSubdirectory("plugin-drafts-");
        var platform = new Platform();
        var demo = platform.Items.Single() with { Revision = "1001:100" };
        var peerPin = new string('E', 64);
        var peer = new VerifiedPlugin(
            new(1, "plugin.peer", "Peer", "org.peer", 2, Capability.Search | Capability.Resolve, "peer.example.invalid"),
            "org.peer", peerPin, 2, PluginManifest.Supported, "1002:100");
        platform.Items = [demo, peer];
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);
        var host = new ContentControl();
        var window = new Window { Content = new ScrollViewer { Content = host }, Width = 360, Height = 680 };

        PluginManagementPanel Mount(PluginManagementPanel.PermissionDraft[]? drafts = null)
        {
            var panel = new PluginManagementPanel(manager, expanded: true, drafts: drafts);
            host.Content = panel;
            Dispatcher.UIThread.RunJobs();
            return panel;
        }
        static StackPanel CardFor(PluginManagementPanel panel, string prefix) =>
            panel.GetVisualDescendants().OfType<StackPanel>()
                .First(sp => sp.Children.OfType<Grid>().Any(g => g.Children.OfType<TextBlock>()
                    .Any(t => t.Text?.StartsWith(prefix, StringComparison.Ordinal) == true)));
        static Button FindIn(Control scope, string title) =>
            scope.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == title);
        static void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        async Task Wait(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
        }

        try
        {
            Assert.True(await manager.RefreshAsync());
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. Enter distinct partial fingerprints and permission edits on two plugins.
            var panel = Mount();
            var demoCard = CardFor(panel, "Demo ·");
            var peerCard = CardFor(panel, "Peer ·");
            Click(FindIn(demoCard, "Pair"));
            Click(FindIn(peerCard, "Pair"));

            var demoPinBox = Assert.Single(demoCard.GetVisualDescendants().OfType<TextBox>());
            demoPinBox.Text = "ABCD1234";
            var demoChecks = demoCard.GetVisualDescendants().OfType<CheckBox>().Skip(1).ToArray();
            demoChecks[1].IsChecked = false; // Search only -> Resolve unchecked, DJ disabled.

            var peerPinBox = Assert.Single(peerCard.GetVisualDescendants().OfType<TextBox>());
            peerPinBox.Text = "99887766";
            var peerChecks = peerCard.GetVisualDescendants().OfType<CheckBox>().Skip(1).ToArray();
            peerChecks[2].IsChecked = true; // Search + Resolve + AllowDj.
            Dispatcher.UIThread.RunJobs();

            // 2. Detach & recreate panel (simulating Android OnStop -> OnStart): both drafts restore independently, no auto-pair.
            var captured = panel.CaptureDrafts();
            Assert.Equal(2, captured.Length);

            // Also verify CaptureDrafts preserves pending drafts if detached before attaching to visual tree.
            var unattached = new PluginManagementPanel(manager, expanded: true, drafts: captured);
            Assert.Equal(2, unattached.CaptureDrafts().Length);

            panel = Mount(captured);
            Assert.Equal(0, platform.Calls);
            Assert.Empty(manager.Snapshot.Approvals);

            demoCard = CardFor(panel, "Demo ·");
            peerCard = CardFor(panel, "Peer ·");
            Assert.Equal("ABCD1234", Assert.Single(demoCard.GetVisualDescendants().OfType<TextBox>()).Text);
            var restoredDemoChecks = demoCard.GetVisualDescendants().OfType<CheckBox>().Skip(1).ToArray();
            Assert.True(restoredDemoChecks[0].IsChecked);
            Assert.False(restoredDemoChecks[1].IsChecked);
            Assert.False(restoredDemoChecks[2].IsChecked);
            Assert.False(restoredDemoChecks[2].IsEnabled);

            Assert.Equal("99887766", Assert.Single(peerCard.GetVisualDescendants().OfType<TextBox>()).Text);
            var restoredPeerChecks = peerCard.GetVisualDescendants().OfType<CheckBox>().Skip(1).ToArray();
            Assert.True(restoredPeerChecks[0].IsChecked);
            Assert.True(restoredPeerChecks[1].IsChecked);
            Assert.True(restoredPeerChecks[2].IsChecked);

            // 3. Cancel on Demo clears only Demo's draft; Peer's draft survives.
            Click(FindIn(demoCard, "Cancel"));
            captured = panel.CaptureDrafts();
            Assert.Single(captured);
            panel = Mount(captured);
            demoCard = CardFor(panel, "Demo ·");
            peerCard = CardFor(panel, "Peer ·");
            Assert.Empty(demoCard.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("99887766", Assert.Single(peerCard.GetVisualDescendants().OfType<TextBox>()).Text);

            // 4. Overwrite update (revision/version change) on Demo discards Demo's draft without affecting Peer.
            Click(FindIn(demoCard, "Pair"));
            Assert.Single(demoCard.GetVisualDescendants().OfType<TextBox>()).Text = "STALE_UPDATE";
            captured = panel.CaptureDrafts();
            Assert.Equal(2, captured.Length);

            var demoUpdated = demo with { Version = 3, Revision = "1001:200", Manifest = demo.Manifest with { Version = 3 } };
            platform.Items = [demoUpdated, peer];
            Assert.True(await manager.RefreshAsync());
            panel = Mount(captured);
            demoCard = CardFor(panel, "Demo ·");
            peerCard = CardFor(panel, "Peer ·");
            Assert.Empty(demoCard.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("99887766", Assert.Single(peerCard.GetVisualDescendants().OfType<TextBox>()).Text);

            // 5. Re-sign on Demo discards Demo's draft without affecting Peer.
            Click(FindIn(demoCard, "Pair"));
            Assert.Single(demoCard.GetVisualDescendants().OfType<TextBox>()).Text = "STALE_SIGNER";
            captured = panel.CaptureDrafts();
            platform.Items = [demoUpdated with { SignerSha256 = new string('A', 64) }, peer];
            Assert.True(await manager.RefreshAsync());
            panel = Mount(captured);
            demoCard = CardFor(panel, "Demo ·");
            peerCard = CardFor(panel, "Peer ·");
            Assert.Empty(demoCard.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("99887766", Assert.Single(peerCard.GetVisualDescendants().OfType<TextBox>()).Text);

            // 6. Completing authorization clears the draft.
            Assert.Single(peerCard.GetVisualDescendants().OfType<TextBox>()).Text = peerPin;
            Click(FindIn(peerCard, "Confirm and enable"));
            await Wait(() => manager.Snapshot.Approvals.Any(a => a.Manifest.ProviderId == "plugin.peer"));
            // 授权快照先在后台发布，界面线程随后才撤下编辑器。
            await Wait(() => !CardFor(panel, "Peer ·").GetVisualDescendants().OfType<TextBox>().Any());
            Assert.Empty(panel.CaptureDrafts());
        }
        finally
        {
            window.Close();
            manager.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(lang);
        }
    }

    [AvaloniaFact]
    public async Task CompanionLaunchVerifiesOffUiThreadBlocksDuplicatesAbortsOnStateOrPageChangeAndAllowsRetry()
    {
        var lang = AppLanguage.Current;
        AppLanguage.Apply("en");
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        var folder = Directory.CreateTempSubdirectory("plugin-launch-async-");
        var platform = new Platform { FailOpen = true };
        var demo = platform.Items.Single() with { Revision = "1001:100" };
        platform.Items = [demo];
        var broker = new MusicSourceBroker();
        using var manager = new PluginManager(broker, Path.Combine(folder.FullName, "state.json"), platform);

        using var prepareEntered = new ManualResetEventSlim(false);
        using var prepareRelease = new ManualResetEventSlim(false);
        bool? prepareOnUiThread = null;
        int prepareCalls = 0;
        int startCalls = 0;
        int disposeCalls = 0;
        bool returnNull = false;
        bool throwOnPrepare = false;
        var startResult = PluginManagementPanel.CompanionLaunchResult.Started;

        var panel = new PluginManagementPanel(manager, _ => true, expanded: true,
            prepareCompanion: _ =>
            {
                Interlocked.Increment(ref prepareCalls);
                prepareOnUiThread = Dispatcher.UIThread.CheckAccess();
                prepareEntered.Set();
                prepareRelease.Wait(TimeSpan.FromSeconds(5));
                if (throwOnPrepare) throw new InvalidOperationException("Simulated scan error");
                if (returnNull) return null;
                return new StubCompanionLaunch(
                    () => { Interlocked.Increment(ref startCalls); return startResult; },
                    () => Interlocked.Increment(ref disposeCalls));
            });
        var pageContainer = new Border { Child = panel, MinHeight = 600 };
        var scroller = new ScrollViewer { Content = pageContainer, Width = 360, Height = 200 };
        var window = new Window { Content = scroller, Width = 360, Height = 200 };

        IEnumerable<T> Controls<T>() => panel.GetVisualDescendants().OfType<T>();
        Button? Find(string title) => Controls<Button>().SingleOrDefault(b => b.Content as string == title);
        bool LaunchErrorVisible() => Controls<TextBlock>().Any(t => t.IsVisible && t.Text?.Contains("Could not open the companion") == true);
        async Task Wait(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
        }
        async Task WaitForOpenButtonAsync() => await Wait(() => Find("Open companion app") is { IsEnabled: true });

        try
        {
            Assert.True(await manager.RefreshAsync());
            Assert.True(await manager.PairAsync(demo, Pin, Capability.Search));
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            await WaitForOpenButtonAsync();

            // 1. Slow verification runs off UI thread, keeps UI scrollable, and suppresses repeated clicks.
            var openBtn = Find("Open companion app")!;
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(prepareOnUiThread);
            Assert.False(openBtn.IsEnabled);

            // UI thread remains responsive and scrollable while verification is in flight.
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.ApplicationIdle);
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height, $"Extent={scroller.Extent}, Viewport={scroller.Viewport}");
            scroller.Offset = new Avalonia.Vector(0, 24);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.ApplicationIdle);
            Assert.True(scroller.Offset.Y > 0);

            // Repeated clicks while in flight do not start another verification or launch.
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, Volatile.Read(ref prepareCalls));

            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref startCalls) == 1 && Volatile.Read(ref disposeCalls) == 1 && openBtn.IsEnabled);
            Assert.False(LaunchErrorVisible());

            // 2. Verification failure (null or exception) shows companion error and allows retry.
            prepareEntered.Reset();
            prepareRelease.Reset();
            returnNull = true;
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            prepareRelease.Set();
            await Wait(() => LaunchErrorVisible() && openBtn.IsEnabled);
            Assert.Equal(1, Volatile.Read(ref startCalls));

            prepareEntered.Reset();
            prepareRelease.Reset();
            returnNull = false;
            throwOnPrepare = true;
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            prepareRelease.Set();
            await Wait(() => LaunchErrorVisible() && openBtn.IsEnabled);
            Assert.Equal(1, Volatile.Read(ref startCalls));

            prepareEntered.Reset();
            prepareRelease.Reset();
            throwOnPrepare = false;
            startResult = PluginManagementPanel.CompanionLaunchResult.Aborted;
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref startCalls) == 2 && !LaunchErrorVisible() && openBtn.IsEnabled);

            prepareEntered.Reset();
            prepareRelease.Reset();
            startResult = PluginManagementPanel.CompanionLaunchResult.Started;
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref startCalls) == 3 && !LaunchErrorVisible() && openBtn.IsEnabled);

            // 3. Leaving page during verification (even if returning before completion) aborts launch and disposes handle.
            int startsBefore = Volatile.Read(ref startCalls);
            int disposesBefore = Volatile.Read(ref disposeCalls);
            prepareEntered.Reset();
            prepareRelease.Reset();
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            pageContainer.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            pageContainer.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref disposeCalls) == disposesBefore + 1 && openBtn.IsEnabled);
            Assert.Equal(startsBefore, Volatile.Read(ref startCalls));

            // 4. Detaching during verification aborts launch, disposes handle, and re-enables button on re-attach.
            disposesBefore = Volatile.Read(ref disposeCalls);
            prepareEntered.Reset();
            prepareRelease.Reset();
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            scroller.Content = null;
            Dispatcher.UIThread.RunJobs();
            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref disposeCalls) == disposesBefore + 1);
            scroller.Content = pageContainer;
            Dispatcher.UIThread.RunJobs();
            await WaitForOpenButtonAsync();
            Assert.Equal(startsBefore, Volatile.Read(ref startCalls));

            // 5. Disabling plugin during verification aborts launch.
            openBtn = Find("Open companion app")!;
            disposesBefore = Volatile.Read(ref disposeCalls);
            prepareEntered.Reset();
            prepareRelease.Reset();
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(await manager.EnableAsync("plugin.demo", false));
            Dispatcher.UIThread.RunJobs();
            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref disposeCalls) == disposesBefore + 1);
            Assert.Equal(startsBefore, Volatile.Read(ref startCalls));

            // Re-enable and wait for transport failure state to return.
            Assert.True(await manager.EnableAsync("plugin.demo", true));
            await WaitForOpenButtonAsync();

            // 6. Revoking (forgetting) plugin during verification aborts launch.
            openBtn = Find("Open companion app")!;
            disposesBefore = Volatile.Read(ref disposeCalls);
            prepareEntered.Reset();
            prepareRelease.Reset();
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(await manager.ForgetAsync("plugin.demo"));
            Dispatcher.UIThread.RunJobs();
            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref disposeCalls) == disposesBefore + 1);
            Assert.Equal(startsBefore, Volatile.Read(ref startCalls));

            // Re-pair and wait for transport failure state to return.
            Assert.True(await manager.PairAsync(demo, Pin, Capability.Search));
            await WaitForOpenButtonAsync();

            // 7. Replacing installed package during verification aborts launch.
            openBtn = Find("Open companion app")!;
            disposesBefore = Volatile.Read(ref disposeCalls);
            prepareEntered.Reset();
            prepareRelease.Reset();
            openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(prepareEntered.Wait(TimeSpan.FromSeconds(5)));
            platform.Items = [demo with { Revision = "1001:200", Version = 3, Manifest = demo.Manifest with { Version = 3 } }];
            Assert.True(await manager.RefreshAsync());
            Dispatcher.UIThread.RunJobs();
            prepareRelease.Set();
            await Wait(() => Volatile.Read(ref disposeCalls) == disposesBefore + 1);
            Assert.Equal(startsBefore, Volatile.Read(ref startCalls));
        }
        finally
        {
            prepareRelease.Set();
            window.Close();
            app.Styles.Remove(theme);
            manager.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(lang);
        }
    }

    // IStorageItem 不允许用户代码实现（引用程序集里有编译期的挡板），拖放用例用运行时代理造
    private static IStorageItem Dropped(string path)
    {
        var item = new Mock<IStorageItem>();
        item.Setup(i => i.Path).Returns(new Uri(path));
        item.Setup(i => i.Name).Returns(Path.GetFileName(path));
        return item.Object;
    }

    [AvaloniaFact]
    public async Task DroppingASingleTrpluginOnThePanelReviewsItLikeTheFilePicker()
    {
        var lang = AppLanguage.Current;
        AppLanguage.Apply("en");
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        var folder = Directory.CreateTempSubdirectory("plugin-drop-");
        Window? window = null;
        PluginManager? manager = null;
        try
        {
            var root = Path.Combine(folder.FullName, "plugins");
            using var platform = new WindowsPluginPlatform(root);
            manager = new PluginManager(new MusicSourceBroker(), Path.Combine(folder.FullName, "state.json"), platform);
            var panel = new PluginManagementPanel(manager);
            window = new Window { Content = new ScrollViewer { Content = panel }, Width = 360, Height = 640 };
            await manager.RefreshAsync();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var heading = panel.GetVisualDescendants().OfType<Button>().First();
            IEnumerable<T> Controls<T>() => panel.GetVisualDescendants().OfType<T>();
            bool Has(string title) => Controls<Button>().Any(b => b.IsEffectivelyEnabled && b.Content as string == title);
            async Task Wait(Func<bool> condition)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!condition())
                {
                    await Task.Delay(10, timeout.Token);
                    Dispatcher.UIThread.RunJobs();
                }
            }

            var package = Path.Combine(folder.FullName, "Fixture.trplugin");
            await File.WriteAllBytesAsync(package, WindowsPluginTests.Package(false, false).ToArray());
            var notes = Path.Combine(folder.FullName, "notes.txt");
            await File.WriteAllBytesAsync(notes, [1, 2, 3]);
            DragEventArgs Drag(RoutedEvent<DragEventArgs> routed, params string[] paths)
            {
                var transfer = new DataTransfer();
                foreach (var path in paths) transfer.Add(DataTransferItem.CreateFile(Dropped(path)));
                // 起始值故意用一个面板不会给的值：没接手的话应当原样留着
                return new DragEventArgs(routed, transfer, panel, new Point(5, 5), KeyModifiers.None) { DragEffects = DragDropEffects.Link };
            }

            // 折叠着的时候拖到标题上：只接单个 .trplugin，别的文件与一次拖多个都不接手
            var over = Drag(DragDrop.DragOverEvent, package);
            heading.RaiseEvent(over);
            Assert.Equal(DragDropEffects.Copy, over.DragEffects);
            Assert.True(over.Handled);
            foreach (var rejected in new[] { Drag(DragDrop.DragOverEvent, notes), Drag(DragDrop.DragOverEvent, package, package) })
            {
                heading.RaiseEvent(rejected);
                Assert.Equal(DragDropEffects.Link, rejected.DragEffects);
                Assert.False(rejected.Handled);
            }

            // 放下之后走与文件选择器相同的审查：面板展开、文件还没安装、要用户同意
            var drop = Drag(DragDrop.DropEvent, package);
            heading.RaiseEvent(drop);
            Assert.True(drop.Handled);
            await Wait(() => Has("Agree and install"));
            Assert.True(Has("Import or update"));
            Assert.Empty(Directory.GetFiles(root, "*.trplugin"));
            Assert.Single(Directory.GetFiles(root, "*.tmp"));
            Assert.Contains(Controls<TextBlock>(), t => t.Text == "Nothing is installed or replaced until you confirm.");

            // 不是插件的文件放上来：不接手，等着确认的那张卡片还在
            var ignored = Drag(DragDrop.DropEvent, notes);
            heading.RaiseEvent(ignored);
            Dispatcher.UIThread.RunJobs();
            Assert.False(ignored.Handled);
            Assert.True(Has("Agree and install"));

            // 一次拖多个放下也不接手：卡片照旧在
            var multiple = Drag(DragDrop.DropEvent, package, package);
            heading.RaiseEvent(multiple);
            Dispatcher.UIThread.RunJobs();
            Assert.False(multiple.Handled);
            Assert.True(Has("Agree and install"));

            // 坏包放上来：如实报无法导入，上一张等着确认的卡片撤掉，不留临时文件
            var broken = Path.Combine(folder.FullName, "Broken.trplugin");
            await File.WriteAllBytesAsync(broken, [1, 2, 3]);
            var rejectedDrop = Drag(DragDrop.DropEvent, broken);
            heading.RaiseEvent(rejectedDrop);
            await Wait(() => Controls<TextBlock>().Any(t =>
                t.Text?.Contains("Check the package format") == true &&
                t.Text.Contains("newer build with the same signature") &&
                t.Text.Contains("Installation unchanged.")));
            Assert.True(rejectedDrop.Handled);
            Assert.False(Has("Agree and install"));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            manager?.Dispose();
            folder.Delete(true);
            AppLanguage.Apply(lang);
        }
    }

    // Closing the dialog that hosts the panel must let the panel go: nothing static may keep it alive.
    // Checked with a weak reference after a GC rather than handle counts, which cannot see managed subscriptions.
    [AvaloniaFact]
    public async Task AClosedPanelIsCollectable_NothingKeepsItAliveAfterTheDialogCloses()
    {
        var folder = Directory.CreateTempSubdirectory("plugin-panel-gc-");
        var root = Path.Combine(folder.FullName, "plugins");
        var manager = (PluginManager?)null;
        try
        {
            using var platform = new WindowsPluginPlatform(root);
            await using var package = WindowsPluginTests.Package(false, false);
            await platform.ImportAsync(package, default);
            var plugin = Assert.Single(platform.Scan().Items);
            manager = new PluginManager(new MusicSourceBroker(), Path.Combine(folder.FullName, "state.json"), platform);
            Assert.True(await manager.RefreshAsync());
            Assert.True(await manager.PairAsync(plugin, plugin.SignerSha256, Capability.Search));
            await Task.Delay(100);
            Dispatcher.UIThread.RunJobs();

            var weak = new List<WeakReference>();
            foreach (var _ in Enumerable.Range(0, 4))
            {
                var panel = new PluginManagementPanel(manager);
                var window = new Window { Content = new ScrollViewer { Content = panel }, Width = 360, Height = 640 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Dispatcher.UIThread.RunJobs();
                weak.Add(new WeakReference(panel));
                window.Close();
            }
            Dispatcher.UIThread.RunJobs();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            await Task.Delay(200);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Assert.All(weak, reference => Assert.False(reference.IsAlive));
        }
        finally
        {
            manager?.Dispose();
            GC.Collect(); GC.WaitForPendingFinalizers();
            try { folder.Delete(true); } catch (IOException) { }
        }
    }
}
