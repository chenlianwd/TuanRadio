using AIRadio.Android.Services;
using AIRadio.Android.UI;
using AIRadio.Desktop.Services;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;

namespace AIRadio.Desktop.Tests.AndroidUi;

public sealed class AndroidTabTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly Avalonia.Themes.Fluent.FluentTheme _theme = new();
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("radio-tabs-");
        private readonly HttpClient _client = new(new OfflineHandler());
        private readonly string _language = AppLanguage.Current;
        private readonly Window _window = new() { Height = 820 };
        internal readonly AndroidRadioHost Host;

        internal Fixture(int width = 410)
        {
            _window.Width = width;
            Host = new(new FixedAppPaths(_dir.FullName), Mock.Of<ISecureStorage>(), _client);
            Host.DjMock.SetupGet(x => x.DjName).Returns("Lumen");
            Avalonia.Application.Current!.Styles.Add(_theme);
        }

        internal void Show(UserControl tab)
        {
            AppLanguage.Apply("zh");
            _window.Content = tab;
            _window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        internal IEnumerable<T> Visible<T>() where T : Control =>
            _window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);

        internal Button Button(string name) => Visible<Button>().Single(b =>
            Equals(b.Content, name) || AutomationProperties.GetName(b) == name);

        internal bool Has(string text) => Visible<TextBlock>().Any(t => t.Text == text);

        internal static void Click(Button button)
        {
            Assert.True(button.IsEffectivelyEnabled);
            button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            _window.Close();
            Dispatcher.UIThread.RunJobs();
            Avalonia.Application.Current!.Styles.Remove(_theme);
            Host.Dispose();
            _client.Dispose();
            AppLanguage.Apply(_language);
            _dir.Delete(true);
        }

        private sealed class OfflineHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }

    [AvaloniaFact]
    public async Task Radio_TimerOffersDesktopPresetsAndQueueCanJumpToBothEnds()
    {
        using var f = new Fixture();
        await f.Host.Ready;
        var tab = new RadioTabView();
        var overlay = new MobileOverlayHost();
        tab.SetOverlay(overlay);
        f.Show(new UserControl { Content = new Grid { Children = { tab, overlay } } });
        tab.ApplyLanguage();
        tab.ApplyTheme(AndroidThemePalette.Resolve(true, "blue"));
        tab.Attach(f.Host);
        Dispatcher.UIThread.RunJobs();
        Fixture.Click(f.Button("调台与 DJ 互动"));
        Fixture.Click(f.Button("定时：关"));
        foreach (var minutes in new[] { 15, 30, 45, 60, 90 })
            Assert.True(f.Button($"{minutes} 分钟").IsEnabled);
        Fixture.Click(f.Button("45 分钟"));
        Assert.Equal(TimeSpan.FromMinutes(45), f.Host.SleepTimer.TargetDuration);
        Fixture.Click(f.Button("定时：45分"));
        Assert.True(f.Button("✓ 45 分钟").IsEnabled);
        Fixture.Click(f.Button("播完当前曲目后停止"));
        Assert.Equal(SleepTimerMode.EndOfTrack, f.Host.SleepTimer.Mode);
        Fixture.Click(f.Button("定时：播完停"));
        Fixture.Click(f.Button("关闭定时"));
        Assert.Equal(SleepTimerMode.Disabled, f.Host.SleepTimer.Mode);
        tab.SetForegroundActive(false);
        f.Host.SleepTimer.StartDurationTimer(TimeSpan.FromMinutes(60));
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.Button("定时：关").IsEnabled);
        tab.SetForegroundActive(true);
        Assert.True(f.Button("定时：60分").IsEnabled);
        f.Host.SleepTimer.CancelTimer();
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.Button("定时：关").IsEnabled);
        for (var i = 1; i <= 85; i++)
            f.Host.Audio.AddToQueue(new() { Title = $"Song {i}", Artist = "Test" });
        tab.Refresh();
        Fixture.Click(f.Button("播放队列"));
        Assert.True(f.Has("1–40 / 85"));
        Fixture.Click(f.Button("末页"));
        Assert.True(f.Has("81–85 / 85"));
        Fixture.Click(f.Button("首页"));
        Assert.True(f.Has("1–40 / 85"));
        overlay.CloseSheet();
        tab.Detach();
    }

    [AvaloniaFact]
    public async Task Radio_ReflectsBufferingAndLyrics_AndCyclesRepeat()
    {
        using var f = new Fixture();
        await f.Host.Ready;
        var tab = new RadioTabView();
        f.Show(tab);
        tab.ApplyLanguage();
        tab.ApplyTheme(AndroidThemePalette.Resolve(true, "blue"));
        f.Host.Audio.SetRepeatMode("radio");
        tab.Attach(f.Host);
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.Has("TuanRadio FM"));
        Assert.False(f.Button("整页歌词").IsEnabled);
        var play = f.Button("播放");
        f.Host.SetEngineBuffering(true);
        tab.Refresh();
        Assert.Same(play, f.Button("正在缓冲"));
        var spinner = Assert.IsType<DispatcherTimer>(typeof(RadioTabView).GetField("_spinnerTimer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(tab));
        Assert.True(spinner.IsEnabled);
        tab.SetForegroundActive(false);
        Assert.False(spinner.IsEnabled);
        // Switching tabs without a playback event does not trigger a fresh render.
        tab.SetForegroundActive(true);
        Assert.True(spinner.IsEnabled);
        f.Host.SetEngineBuffering(false);
        f.Host.CurrentLyrics = new LyricResult { Lines = [new LyricLine(TimeSpan.Zero, "第一行")] };
        tab.Refresh();
        Assert.Same(play, f.Button("播放"));
        Assert.False(spinner.IsEnabled);
        Assert.True(f.Button("整页歌词").IsEnabled);
        f.Host.CurrentLyrics = new LyricResult { IsInstrumental = true };
        tab.Refresh();
        Assert.False(f.Button("整页歌词").IsEnabled);
        Fixture.Click(f.Button("循环：电台模式"));
        Assert.Equal("list", f.Host.Audio.RepeatMode);
        Assert.True(f.Button("循环：列表循环").IsEnabled);
        tab.Detach();
        tab.Refresh();
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discover_NarrowDailyPanelKeepsPreferenceWhenChangingLanguage(bool dark)
    {
        using var f = new Fixture(320);
        await f.Host.Ready;
        await f.Host.OnlineFavoritesReady;
        var tab = new DiscoverTabView();
        f.Show(tab);
        tab.ApplyLanguage();
        tab.ApplyTheme(AndroidThemePalette.Resolve(dark, "blue"));
        tab.Attach(f.Host);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Fixture.Click(f.Button("每日与同步"));
            Fixture.Click(f.Button("队列与推荐"));
            Fixture.Click(f.Button("推荐偏好"));
            Fixture.Click(f.Button("多探索 75%"));
            AppLanguage.Apply("en");
            tab.ApplyLanguage();
            Dispatcher.UIThread.RunJobs();
            Assert.False(f.Button("Explore 75%").IsEnabled);
            Fixture.Click(f.Button("Playback diagnostics"));
            Fixture.Click(f.Button("Refresh status"));
            AppLanguage.Apply("zh");
            tab.ApplyLanguage();
            Dispatcher.UIThread.RunJobs();
            Fixture.Click(f.Button("刷新状态"));
            Fixture.Click(f.Button("队列与推荐"));
            Fixture.Click(f.Button("推荐偏好"));
            Assert.False(f.Button("多探索 75%").IsEnabled);
            Fixture.Click(f.Button("自动"));
            Assert.True(f.Button("多探索 75%").IsEnabled);
        }
        finally { tab.Detach(); }
    }

    [AvaloniaFact]
    public async Task Discover_ClearsQueryAndSwitchesBetweenFavoritesAndMusic()
    {
        using var f = new Fixture();
        await f.Host.Ready;
        await f.Host.OnlineFavoritesReady;
        var tab = new DiscoverTabView();
        f.Show(tab);
        tab.ApplyLanguage();
        tab.ApplyTheme(AndroidThemePalette.Resolve(false, "blue"));
        tab.Attach(f.Host);
        Dispatcher.UIThread.RunJobs();
        var box = f.Visible<TextBox>().Single(b => b.Watermark == "搜索歌曲、歌手或专辑…");
        box.Text = "Lumen";
        Dispatcher.UIThread.RunJobs();
        var clear = Assert.IsType<Button>(box.InnerRightContent);
        Assert.True(clear.IsVisible);
        Fixture.Click(clear);
        Assert.True(string.IsNullOrEmpty(box.Text));
        Fixture.Click(f.Button("♥ 我的收藏"));
        Assert.True(f.Has("还没有收藏的歌曲，点击任意歌曲的心形即可收藏。"));
        Fixture.Click(f.Button("全部音源"));
        Assert.True(f.Has("在「全部音源」中搜索歌曲"));
        var audius = AppLanguage.MusicSourceName("audius");
        Fixture.Click(f.Button(audius));
        Assert.True(f.Has($"在「{audius}」中搜索歌曲"));
        Assert.Null(await f.Host.SetMusicSourceEnabledAsync("audius", false));
        tab.Refresh();
        Assert.DoesNotContain(f.Visible<Button>(), b => Equals(b.Content, audius));
        Assert.True(f.Has("输入歌名或歌手开始搜索"));
        tab.Detach();
        tab.Refresh();
    }

    [AvaloniaFact]
    public async Task Settings_TracksModelAndVersion_AndReleasesResumeSubscription()
    {
        using var f = new Fixture();
        await f.Host.Ready;
        f.Host.SettingsStore.Current.LlmModel = "radio-test-model";
        var tab = new SettingsTabView();
        f.Show(tab);
        tab.ApplyLanguage();
        tab.ApplyTheme(AndroidThemePalette.Resolve(true, "blue"));
        tab.Attach(f.Host);
        tab.Attach(f.Host);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, f.Host.ResumeListeners);
        Assert.Contains(f.Visible<TextBlock>(), t => t.Text?.EndsWith(" · radio-test-model") == true);
        var about = f.Visible<TextBlock>().Single(t => t.Text == "关于");
        Fixture.Click(about.GetVisualAncestors().OfType<Button>().First());
        Assert.True(f.Has("当前版本 " + f.Host.AppVersion));
        var check = f.Button("检查更新");
        Fixture.Click(check);
        tab.Refresh();
        Assert.True(check.IsEnabled);
        Assert.True(f.Has(f.Host.UpdateCheckFailureText));
        Assert.DoesNotContain(f.Visible<Button>(), b => Equals(b.Content, "发布页"));
        Assert.True(tab.TryHandleBack());
        Assert.False(tab.CanHandleBack);
        tab.ExpandFreeAiSetup();
        Assert.True(tab.CanHandleBack);
        Fixture.Click(f.Button("返回设置"));
        Assert.False(tab.TryHandleBack());
        tab.Detach();
        Assert.Equal(0, f.Host.ResumeListeners);
    }
}
