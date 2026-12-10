using System;
using System.Collections.Generic;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using Moq;
using System.Reactive.Linq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 状态栏「免费开启 AI DJ」引导横幅的显隐合成，以及聊天区首次撞上「未配置」时自动打开向导。
public class AiSetupPromptBannerTests
{
    private static (MainWindowViewModel Vm, Subject<PlaybackRecoveryNotice> Recovery, string SettingsFile, string Dir)
        CreateVm(Mock<IDJService>? dj = null, bool withKugouPromptSource = false)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
        audio.Setup(x => x.SpectrumData).Returns(new Subject<float[]>());
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.Playlist).Returns(() => new List<Track>().AsReadOnly());
        var recovery = new Subject<PlaybackRecoveryNotice>();
        audio.Setup(x => x.PlaybackRecoveryNotices).Returns(recovery);

        // 酷狗登录横幅要有账号存储与音源描述符才会亮（且仅完整变体）：只有验证「让位」的用例需要
        var storage = new Mock<ISecureStorage>();
        IMusicSearchService musicSearch = new Mock<IMusicSearchService>().Object;
        MusicAccountStore? accounts = null;
        if (withKugouPromptSource)
        {
            var broker = new Mock<IMusicSourceBroker>();
            broker.Setup(b => b.GetProviderDescriptors()).Returns(new[]
            {
                new MusicProviderDescriptor("Netease", "网易云音乐"),
                new MusicProviderDescriptor("Kugou", "酷狗音乐")
            });
            broker.Setup(b => b.ConfigureProviders(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
                .Callback(() => broker.Raise(b => b.ProviderConfigurationChanged += null, EventArgs.Empty));
            accounts = new MusicAccountStore(storage.Object);
            musicSearch = broker.Object;
        }

        var settingsFile = Path.Combine(dir, "settings.json");
        var vm = new MainWindowViewModel(
            audio.Object,
            (dj ?? new Mock<IDJService>()).Object,
            new Mock<ILLMService>().Object,
            storage.Object,
            musicSearch,
            new Mock<ISttService>().Object,
            Path.Combine(dir, "playlist.json"),
            settingsFile: settingsFile,
            accountStore: accounts);
        return (vm, recovery, settingsFile, dir);
    }

    // 事件订阅经 ObserveOn(RxApp.MainThreadScheduler)：换成当前线程调度器才是确定顺序
    private static async Task OnUiSchedulerAsync(Func<Task> body)
    {
        var original = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        try
        {
            await body();
        }
        finally
        {
            RxApp.MainThreadScheduler = original;
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(100);
        }
        Assert.True(condition(), "condition did not become true in time");
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Banner_HiddenBeforeLoad_ShownAfterLoad_HidesOnDismiss_AndPersistsFlag()
    {
        var (vm, _, settingsFile, dir) = CreateVm();
        try
        {
            await OnUiSchedulerAsync(async () =>
            {
                // 加载完成前不闪现
                Assert.False(vm.ShowAiSetupPrompt);

                await vm.SettingsVM.LoadAsync();

                Assert.True(vm.ShowAiSetupPrompt);
                Assert.Equal("AI 功能未开启，可免费启用", vm.AiSetupPromptMessage);

                await vm.DismissAiSetupPromptCommand.Execute().FirstAsync();

                Assert.False(vm.ShowAiSetupPrompt);
                Assert.True(vm.SettingsVM.AiSetupPromptDismissed);
                // 跨重启生效：等待合并异步写盘落定后再校验，避免与 File.Replace 并发抢锁
                await vm.SettingsVM.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(File.Exists(settingsFile));
                Assert.Contains("\"ai_setup_prompt_dismissed\": true", File.ReadAllText(settingsFile));
            });
        }
        finally
        {
            vm.Dispose();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task Banner_HidesOnceConfigured()
    {
        var (vm, _, _, dir) = CreateVm();
        try
        {
            await vm.SettingsVM.LoadAsync();
            Assert.True(vm.ShowAiSetupPrompt);

            vm.SettingsVM.SelectedProvider = "local";
            vm.SettingsVM.Model = "llama3";
            await vm.SettingsVM.SaveCommand.Execute().FirstAsync();

            Assert.True(vm.SettingsVM.IsAiConfigured);
            Assert.False(vm.ShowAiSetupPrompt);
        }
        finally
        {
            vm.Dispose();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task OpenAiSetupCommand_OpensSettingsOnAiPage()
    {
        var (vm, _, _, dir) = CreateVm();
        try
        {
            vm.IsSearchOpen = true;

            await vm.OpenAiSetupCommand.Execute().FirstAsync();

            // 其余浮层先收起，设置弹层打开并落在 AI 服务页（向导卡片就在该页顶部）
            Assert.False(vm.IsSearchOpen);
            Assert.True(vm.IsSettingsOpen);
            Assert.Equal(0, vm.SettingsVM.TabIndex);
        }
        finally
        {
            vm.Dispose();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task Banner_YieldsToPlaybackRecoveryFailure_AndComesBack()
    {
        var (vm, recovery, _, dir) = CreateVm();
        try
        {
            await OnUiSchedulerAsync(async () =>
            {
                await vm.SettingsVM.LoadAsync();
                Assert.True(vm.ShowAiSetupPrompt);

                // 状态栏中格同一时刻只放一条：播放恢复错误优先
                recovery.OnNext(new PlaybackRecoveryNotice(true, 0, "需要登录", Array.Empty<string>()));
                Assert.True(vm.HasPlaybackRecoveryFailure);
                Assert.False(vm.ShowAiSetupPrompt);

                recovery.OnNext(new PlaybackRecoveryNotice(false, 0, string.Empty, Array.Empty<string>()));
                Assert.False(vm.HasPlaybackRecoveryFailure);
                Assert.True(vm.ShowAiSetupPrompt);
            });
        }
        finally
        {
            vm.Dispose();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task Banner_NeverSharesTheStatusBarSlotWithKugouPrompt()
    {
        var (vm, _, _, dir) = CreateVm(withKugouPromptSource: true);
        try
        {
            await OnUiSchedulerAsync(async () =>
            {
                await vm.SettingsVM.LoadAsync();
                Assert.True(vm.ShowAiSetupPrompt);

                // 完整变体：酷狗登录引导亮起时 AI 引导让位，收起后回来。
                // 精简核心变体下酷狗登录引导不出现（HasExperimentalProviders=false），只验证 AI 引导不受影响
                vm.TryShowKugouLoginPrompt(null);
                Assert.Equal(vm.SettingsVM.HasExperimentalProviders, vm.ShowKugouLoginPrompt);
                Assert.Equal(!vm.ShowKugouLoginPrompt, vm.ShowAiSetupPrompt);

                if (!vm.ShowKugouLoginPrompt)
                    return;
                vm.DismissKugouLoginPromptCommand.Execute().Subscribe();
                Assert.False(vm.ShowKugouLoginPrompt);
                Assert.True(vm.ShowAiSetupPrompt);
            });
        }
        finally
        {
            vm.Dispose();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task Chat_FirstChitChatWithoutAi_OpensSetupOnce()
    {
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(false);
        dj.SetupGet(x => x.CurrentEmotion).Returns("neutral");
        dj.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("请先在设置中配置 AI 服务。");
        var (vm, _, _, dir) = CreateVm(dj);
        try
        {
            await OnUiSchedulerAsync(async () =>
            {
                vm.ChatVM.InputText = "你好";
                await vm.ChatVM.SendMessageCommand.Execute().FirstAsync();

                // 首次：自动打开设置并落在 AI 服务页；气泡说明可以免费开启
                Assert.True(vm.IsSettingsOpen);
                Assert.Equal(0, vm.SettingsVM.TabIndex);
                Assert.Contains(vm.ChatVM.Messages, m => m.Role == MessageRole.System && m.Content.Contains("免费"));

                // 之后：只留气泡，不再弹层
                vm.IsSettingsOpen = false;
                vm.ChatVM.InputText = "在吗";
                await vm.ChatVM.SendMessageCommand.Execute().FirstAsync();
                Assert.False(vm.IsSettingsOpen);
            });
        }
        finally
        {
            vm.Dispose();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task Chat_WhileListening_DoesNotOpenSetup_AndKeepsTheFirstTimeSlot()
    {
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(false);
        dj.SetupGet(x => x.CurrentEmotion).Returns("neutral");
        dj.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("请先在设置中配置 AI 服务。");
        var (vm, _, _, dir) = CreateVm(dj);
        try
        {
            await OnUiSchedulerAsync(async () =>
            {
                // 录音中不打断：只留气泡
                vm.ChatVM.IsListening = true;
                vm.ChatVM.InputText = "你好";
                await vm.ChatVM.SendMessageCommand.Execute().FirstAsync();
                Assert.False(vm.IsSettingsOpen);

                // 这一次不消耗「会话内首次」
                vm.ChatVM.IsListening = false;
                vm.ChatVM.InputText = "在吗";
                await vm.ChatVM.SendMessageCommand.Execute().FirstAsync();
                Assert.True(vm.IsSettingsOpen);
            });
        }
        finally
        {
            vm.Dispose();
            TryDelete(dir);
        }
    }
}
