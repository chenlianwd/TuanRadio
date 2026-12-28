using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
            var checks = Controls<CheckBox>().ToArray();
            Assert.Equal(3, checks.Length);
            Assert.False(checks[2].IsEnabled);
            checks[0].IsChecked = checks[1].IsChecked = true;
            Assert.True(checks[2].IsEnabled);
            checks[2].IsChecked = true;
            checks[0].IsChecked = checks[1].IsChecked = false;
            Assert.False(checks[2].IsEnabled);
            Assert.All(checks, c => Assert.False(c.IsChecked));
            var input = Assert.Single(Controls<TextBox>());
            input.Text = new string('0', 64);
            checks[0].IsChecked = true;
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
            Assert.True(Controls<CheckBox>().First().IsChecked);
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
            var edit = Controls<CheckBox>().ToArray();
            edit[1].IsChecked = true;
            edit[2].IsChecked = true;
            Assert.Single(Controls<TextBox>()).Text = Pin;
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
            Assert.Equal(2, Controls<CheckBox>().Count());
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
            Assert.True(Has("No longer requested · Resolve"));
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
        var panel = new PluginManagementPanel(manager, pkg => { openedPackage = pkg; return true; });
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
            Assert.True(await manager.PairAsync(platform.Items.Single(), Pin, Capability.Search));
            await Wait(() => Controls<TextBlock>().Any(t => t.Text?.Contains("关联启动") == true));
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
}
