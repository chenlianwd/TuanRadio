using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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
            var checks = Controls<CheckBox>().ToArray();
            Assert.Equal(2, checks.Length);
            Assert.All(checks, c => Assert.False(c.IsChecked));
            var input = Assert.Single(Controls<TextBox>());
            input.Text = new string('0', 64);
            checks[0].IsChecked = true;
            Click("Confirm and enable");
            Assert.Equal(0, platform.Calls);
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
            await Wait(() => Find("Permissions") != null);
            Click("Permissions");
            Assert.True(Controls<CheckBox>().First().IsChecked);
            Assert.False(Controls<CheckBox>().Last().IsChecked);
            Click("Cancel");
            Click("Details");
            Assert.Equal(1, platform.Calls);
            Click("Disable");
            await Wait(() => Find("Enable") != null);
            Assert.Empty(broker.Plugins);
            Click("Enable");
            await Wait(() => broker.Plugins.Count == 1 && Find("Disable") != null &&
                manager.Snapshot.Listings.Single().Status == PluginStatus.Connected);
            Dispatcher.UIThread.RunJobs();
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
}
