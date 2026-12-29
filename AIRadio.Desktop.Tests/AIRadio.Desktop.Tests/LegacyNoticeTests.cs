using System;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Moq;
using ReactiveUI;
using Xunit;

// 曲库抽屉里的一次性说明：有内置音源时代的歌曲时显示，点「知道了」后不再显示（记在设置里），
// 那批歌曲都匹配掉之后自己收起。它解释的就是旁边那个「批量匹配」按钮。
public class LegacyNoticeTests
{
    private static (MainWindowViewModel Vm, string SettingsFile) CreateVm(string dir, bool withBroker)
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
        audio.Setup(x => x.SpectrumData).Returns(new Subject<float[]>());
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.Playlist).Returns(() => new System.Collections.Generic.List<Track>().AsReadOnly());
        var settingsFile = Path.Combine(dir, "settings.json");
        var vm = new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            withBroker ? new MusicSourceBroker() : new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            Path.Combine(dir, "playlist.json"),
            settingsFile: settingsFile);
        return (vm, settingsFile);
    }

    // 事件订阅经 ObserveOn(RxApp.MainThreadScheduler)：换成当前线程调度器才是确定顺序
    private static async Task OnUiSchedulerAsync(Func<Task> body)
    {
        var original = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        try { await body(); }
        finally { RxApp.MainThreadScheduler = original; }
    }

    private static void AddLegacyTracks(MainWindowViewModel vm, params string[] ids)
    {
        foreach (var id in ids)
            vm.PlaylistVM.Tracks.Add(new OnlineTrack { Id = id, Title = "Song " + id, Artist = "Singer" }.ToTrack(""));
        // 批量匹配按钮的计数跟着页签刷新；曲库加载完走的就是这条路
        vm.PlaylistVM.TabIndex = 1;
        vm.PlaylistVM.TabIndex = 0;
    }

    [Fact]
    public async Task Notice_ShowsWhileLegacyTracksRemain_HidesOnGotIt_AndRemembersItAcrossRestarts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, settingsFile) = CreateVm(dir, withBroker: true);
            await OnUiSchedulerAsync(async () =>
            {
                // 没有旧歌曲：不显示
                Assert.False(vm.ShowLegacyNotice);
                Assert.Equal("有些以前加入的歌曲暂时播不了：内置的网易云、酷狗等已改为插件。点「＋ 音乐平台」连接后，再点「批量匹配」找回。",
                    vm.LegacyNoticeMessage);

                AddLegacyTracks(vm, "netease:1", "kugou:2", "audius:3");
                Assert.True(vm.PlaylistVM.HasLegacyTracks);
                Assert.True(vm.ShowLegacyNotice);

                await vm.DismissLegacyNoticeCommand.Execute().FirstAsync();
                Assert.False(vm.ShowLegacyNotice);
                Assert.True(vm.SettingsVM.LegacyNoticeDismissed);
                // 跨重启生效：等合并写盘落定再读
                await vm.SettingsVM.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains("\"legacy_notice_dismissed\": true", File.ReadAllText(settingsFile));
            });
            vm.Dispose();

            // 重启后设置里记着「知道了」：还有旧歌曲也不再提示
            var (again, _) = CreateVm(dir, withBroker: true);
            await OnUiSchedulerAsync(async () =>
            {
                await again.SettingsVM.LoadAsync();
                AddLegacyTracks(again, "netease:1");
                Assert.True(again.PlaylistVM.HasLegacyTracks);
                Assert.False(again.ShowLegacyNotice);
            });
            again.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Notice_GoesAwayOnceTheOldTracksAreMatched_AndNeverShowsWithoutThePluginBroker()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var (vm, _) = CreateVm(dir, withBroker: true);
            await OnUiSchedulerAsync(async () =>
            {
                var legacy = new OnlineTrack { Id = "netease:1", Title = "Song", Artist = "Singer" }.ToTrack("");
                vm.PlaylistVM.Tracks.Add(legacy);
                vm.PlaylistVM.TabIndex = 1;
                vm.PlaylistVM.TabIndex = 0;
                Assert.True(vm.ShowLegacyNotice);

                // 没点过「知道了」，但旧歌曲都匹配掉了：说明自己收起
                vm.PlaylistVM.Tracks.Remove(legacy);
                vm.PlaylistVM.TabIndex = 1;
                vm.PlaylistVM.TabIndex = 0;
                Assert.False(vm.PlaylistVM.HasLegacyTracks);
                Assert.False(vm.ShowLegacyNotice);
                Assert.False(vm.SettingsVM.LegacyNoticeDismissed);
            });
            vm.Dispose();

            // 没有插件平台的界面（比如没接插件宿主的构建）不该显示：那里也没有「批量匹配」
            var (plain, _) = CreateVm(Path.Combine(dir, "plain"), withBroker: false);
            await OnUiSchedulerAsync(() =>
            {
                AddLegacyTracks(plain, "netease:1");
                Assert.False(plain.PlaylistVM.HasLegacyTracks);
                Assert.False(plain.ShowLegacyNotice);
                return Task.CompletedTask;
            });
            plain.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task LibraryDrawer_ShowsTheNoticeUnderTheBatchButton_AndGotItHidesIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        var (vm, _) = CreateVm(dir, withBroker: true);
        var app = Avalonia.Application.Current!;
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        app.Styles.Add(theme);
        var owner = new AIRadio.Desktop.Views.MainWindow { DataContext = vm, IsExplicitExit = true };
        try
        {
            owner.Show();
            // 无头测试的应用没挂字符串资源：按别的界面用例的做法把中文词条并进主窗口
            var strings = new Avalonia.Controls.ResourceDictionary();
            foreach (var pair in AppLanguage.GetStringTable("zh"))
                strings[pair.Key] = pair.Value;
            owner.Resources.MergedDictionaries.Add(strings);
            await OnUiSchedulerAsync(() => { AddLegacyTracks(vm, "netease:1"); return Task.CompletedTask; });
            Assert.True(vm.ShowLegacyNotice);
            vm.ToggleLibraryCommand.Execute().Subscribe();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var drawer = owner.FindDescendantOfType<AIRadio.Desktop.Views.PlaylistDrawer>()!;
            var text = Assert.Single(drawer.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == vm.LegacyNoticeMessage);
            Assert.True(text.IsEffectivelyVisible);
            var gotIt = Assert.Single(drawer.GetVisualDescendants().OfType<Button>(),
                b => b.Content as string == AppLanguage.GetStringTable("zh")["S_GotIt"]);
            Assert.True(gotIt.IsEffectivelyVisible);
            // 按钮绑定的就是主窗口模型的命令（直接抛 Click 路由事件不会走命令，经按钮上解析出的命令执行）
            Assert.Same(vm.DismissLegacyNoticeCommand, gotIt.Command);
            gotIt.Command!.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(vm.SettingsVM.LegacyNoticeDismissed);
            Assert.False(vm.ShowLegacyNotice);
            Assert.False(text.IsEffectivelyVisible);
        }
        finally
        {
            owner.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
