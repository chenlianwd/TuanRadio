using System;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Converters;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;

namespace AIRadio.Desktop.Tests;

// 回归：BrandHeader 复古像素主播头像 + 全名 + 人设副标随主播切换实时同步，
// 说话时描绿框、实时 TTS 峰值驱动 4 档像素口型、情绪事件驱动眉眼与弹跳、
// 选人弹层以主播名片卡呈现并高亮当前值班主播。
public class BrandHeaderHostNameTests
{
    [AvaloniaFact]
    public async Task BrandHeader_ShowsPixelAvatarAndHostInfo_DefaultLumen()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");
            var hostName = window.FindControl<TextBlock>("HostNameText")
                ?? throw new InvalidOperationException("HostNameText not found");
            var hostSubtitle = window.FindControl<TextBlock>("HostSubtitleText")
                ?? throw new InvalidOperationException("HostSubtitleText not found");

            Assert.Equal("haru", pixelAvatar.CharacterId);
            Assert.Equal("Lumen", hostName.Text);
            Assert.Equal(vm.Characters[0].Description, hostSubtitle.Text);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public async Task BrandHeader_AvatarAndHostInfoFollowCharacterSwitch()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");
            var hostName = window.FindControl<TextBlock>("HostNameText")
                ?? throw new InvalidOperationException("HostNameText not found");
            var hostSubtitle = window.FindControl<TextBlock>("HostSubtitleText")
                ?? throw new InvalidOperationException("HostSubtitleText not found");

            // 模拟旧主播带情绪状态，切主播后应自动复位
            pixelAvatar.Emotion = "happy";
            await vm.SelectCharacterCommand.Execute(vm.Characters[1]).FirstAsync(); // Aster
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("hiyori", pixelAvatar.CharacterId);
            Assert.Equal("Aster", hostName.Text);
            Assert.Equal(vm.Characters[1].Description, hostSubtitle.Text);
            Assert.Equal("neutral", pixelAvatar.Emotion);
            Assert.Equal(0, pixelAvatar.MouthOpenLevel);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 回归：DJ 说话的可感知反馈——说话中头像框与主播名进入 speaking 样式类（描圈+点亮），
    // 且像素头像同步亮起耳机开麦红灯标记。
    [AvaloniaFact]
    public async Task BrandHeader_SpeakingState_LightsBadgeHostNameAndAvatarLed()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var badge = window.FindControl<Border>("AvatarBorder")
                ?? throw new InvalidOperationException("AvatarBorder not found");
            var hostName = window.FindControl<TextBlock>("HostNameText")
                ?? throw new InvalidOperationException("HostNameText not found");
            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");

            Assert.DoesNotContain("speaking", badge.Classes);
            Assert.DoesNotContain("speaking", hostName.Classes);
            Assert.False(pixelAvatar.IsSpeaking);

            vm.ChatVM.IsSpeaking = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("speaking", badge.Classes);
            Assert.Contains("speaking", hostName.Classes);
            Assert.True(pixelAvatar.IsSpeaking);

            vm.ChatVM.IsSpeaking = false;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("speaking", badge.Classes);
            Assert.DoesNotContain("speaking", hostName.Classes);
            Assert.False(pixelAvatar.IsSpeaking);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 点徽章即切换主播（2026-11-03 用户裁决，右侧独立切主播按钮已删）：
    // 全窗口唯一绑定 ToggleCharacterPickerCommand 的按钮是徽章——旧按钮回潮即红
    [AvaloniaFact]
    public async Task AvatarButton_BoundToPickerToggle_AndReplacesOldHeaderButton()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var badgeButton = window.FindControl<Button>("AvatarButton")
                ?? throw new InvalidOperationException("AvatarButton not found");
            Assert.Same(vm.ToggleCharacterPickerCommand, badgeButton.Command);

            var toggles = window.GetVisualDescendants().OfType<Button>()
                .Where(b => ReferenceEquals(b.Command, vm.ToggleCharacterPickerCommand)).ToList();
            Assert.Same(badgeButton, Assert.Single(toggles));

            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
            await vm.ToggleCharacterPickerCommand.Execute().FirstAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsCharacterPickerOpen);
            await vm.ToggleCharacterPickerCommand.Execute().FirstAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsCharacterPickerOpen);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 选主播弹层名片卡：6 张卡片各有独立像素头像、主播专属色名字与人设简介，且当前值班主播带 selected 态。
    [AvaloniaFact]
    public async Task CharacterPicker_RendersHostCardsWithPixelAvatarsAccentsAndSelectionState()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var originalTheme = Application.Current!.RequestedThemeVariant;
        Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        var fluent = new Avalonia.Themes.Fluent.FluentTheme();
        Application.Current.Styles.Add(fluent);
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
            vm.IsCharacterPickerOpen = true;
            Dispatcher.UIThread.RunJobs();

            var picker = window.GetVisualDescendants().OfType<CharacterPicker>().Single();
            var cards = picker.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("dj-card")).ToList();
            Assert.Equal(vm.Characters.Count, cards.Count);

            var avatars = picker.GetVisualDescendants().OfType<DjPixelAvatarView>().ToList();
            Assert.Equal(vm.Characters.Count, avatars.Count);
            Assert.Equal(vm.Characters.Select(c => c.Id), avatars.Select(a => a.CharacterId));

            // 第一张卡片（Lumen）默认选中，名字使用专属识别色且显示人设简介
            Assert.Contains("selected", cards[0].Classes);
            Assert.DoesNotContain("selected", cards[1].Classes);

            var lumenTitle = cards[0].GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Text == "Lumen");
            Assert.Equal(
                CharacterAccentConverter.GetAccent(vm.Characters[0]),
                Assert.IsAssignableFrom<ISolidColorBrush>(lumenTitle.Foreground).Color);
            Assert.Contains(
                cards[0].GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == vm.Characters[0].Description);

            // 在布局调度完成后复用名片，重新绑定时应立即同步，不依赖下一次打开弹层。
            cards[0].DataContext = vm.Characters[1];
            Assert.DoesNotContain("selected", cards[0].Classes);
            cards[0].ClearValue(StyledElement.DataContextProperty);
            Assert.Contains("selected", cards[0].Classes);

            // 切换到 Aster 后选中态跟着迁移
            await vm.SelectCharacterCommand.Execute(vm.Characters[1]).FirstAsync();
            vm.IsCharacterPickerOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("selected", cards[0].Classes);
            Assert.Contains("selected", cards[1].Classes);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            Application.Current.Styles.Remove(fluent);
            vm.Dispose();
            Application.Current.RequestedThemeVariant = originalTheme;
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 锚定设置按钮的实心齿轮剪影（单 Path、Fill 填充、无 Stroke）——两代旧图标在此暴露。
    [AvaloniaFact]
    public void BrandHeader_SettingsButton_ShowsCompositeGearGlyph()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                ["C_FFEDEDF5"] = Color.FromUInt32(0xFFEDEDF5)
            });
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var button = window.FindControl<Button>("SettingsButton")
                ?? throw new InvalidOperationException("SettingsButton not found");

            var gear = Assert.IsType<Avalonia.Controls.Shapes.Path>(button.Content);
            Assert.NotNull(gear.Fill);
            Assert.Null(gear.Stroke);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 锚定 DjVisualCue → OnDjVisualCue → 像素头像表情同步 + PlayBounceAsync 位移弹跳。
    [AvaloniaFact]
    public async Task DjVisualCue_UpdatesAvatarEmotionAndPlaysRealTranslateBounce()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var badge = window.FindControl<Border>("AvatarBorder")
                ?? throw new InvalidOperationException("AvatarBorder not found");
            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");

            ((MainWindow)window).OnDjVisualCue("smile", "wave");
            Assert.Equal("happy", pixelAvatar.Emotion);

            var deadline = DateTimeOffset.Now.AddSeconds(2);
            var sawDisplacement = false;
            while (DateTimeOffset.Now < deadline)
            {
                var y = (badge.RenderTransform as TranslateTransform)?.Y ?? 0;
                if (y < -0.5)
                {
                    sawDisplacement = true;
                    break;
                }
                Assert.Equal(1.0, badge.Opacity);
                await Task.Delay(8);
            }
            Assert.True(sawDisplacement);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 说话口型同步随 TTS 播放链真实音量起伏：有声张嘴、句间静音回落、停止说话立即闭嘴。
    [AvaloniaFact]
    public async Task SpeakingAvatar_MouthLevelFollowsTtsLevel_AndResetsWhenDone()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");

            Assert.Equal(0, pixelAvatar.MouthOpenLevel);

            vm.ChatVM.IsSpeaking = true;
            Dispatcher.UIThread.RunJobs();

            ((MainWindow)window).OnTtsLevelChanged(1.0f);
            var openDeadline = DateTimeOffset.Now.AddSeconds(2);
            var sawWideOpen = false;
            while (DateTimeOffset.Now < openDeadline)
            {
                if (pixelAvatar.MouthOpenLevel >= 3)
                {
                    sawWideOpen = true;
                    break;
                }
                await Task.Delay(8);
            }
            Assert.True(sawWideOpen, $"mouth never opened wide, level={pixelAvatar.MouthOpenLevel}");

            ((MainWindow)window).OnTtsLevelChanged(0f);
            var closeDeadline = DateTimeOffset.Now.AddSeconds(2);
            var sawClosed = false;
            while (DateTimeOffset.Now < closeDeadline)
            {
                if (pixelAvatar.MouthOpenLevel == 0)
                {
                    sawClosed = true;
                    break;
                }
                await Task.Delay(8);
            }
            Assert.True(sawClosed, $"mouth never closed on silence, level={pixelAvatar.MouthOpenLevel}");

            ((MainWindow)window).OnTtsLevelChanged(0.9f);
            await Task.Delay(80);
            vm.ChatVM.IsSpeaking = false;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(80);
            Assert.Equal(0, pixelAvatar.MouthOpenLevel);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 非说话期间的峰值事件不得驱动像素口型（口型循环只在 IsSpeaking 期间运行）。
    [AvaloniaFact]
    public async Task SpeakingAvatar_IgnoresTtsLevel_WhenNotSpeaking()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");

            ((MainWindow)window).OnTtsLevelChanged(1.0f);
            await Task.Delay(150);

            Assert.Equal(0, pixelAvatar.MouthOpenLevel);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 锚定口型同步事件链的两级生产接线：AudioService 播放线程峰值 → ChatVM 转发 → MainWindow 消费驱动像素口型。
    [AvaloniaFact]
    public async Task SpeakingAvatar_LipSyncWiredThroughFullEventChain()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out var audio);
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");

            vm.ChatVM.IsSpeaking = true;
            Dispatcher.UIThread.RunJobs();

            audio.Raise(x => x.TtsLevelChanged += null, 1.0f);
            var deadline = DateTimeOffset.Now.AddSeconds(2);
            var sawOpen = false;
            while (DateTimeOffset.Now < deadline)
            {
                if (pixelAvatar.MouthOpenLevel >= 2)
                {
                    sawOpen = true;
                    break;
                }
                await Task.Delay(8);
            }
            Assert.True(sawOpen, $"lip-sync event chain broken, mouthLevel={pixelAvatar.MouthOpenLevel}");
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 关闭确认弹窗覆盖主界面时暂停口型循环并闭嘴；取消关闭后自动恢复口型同步。
    [AvaloniaFact]
    public async Task CloseConfirmOverlay_PausesAndResumesAvatarLipSyncLoop()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var mainWindow = (MainWindow)window;
            var pixelAvatar = window.FindControl<DjPixelAvatarView>("AvatarPixelView")
                ?? throw new InvalidOperationException("AvatarPixelView not found");

            vm.ChatVM.IsSpeaking = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(mainWindow.IsAvatarVisualActive);

            mainWindow.OnTtsLevelChanged(1.0f);
            var openDeadline = DateTimeOffset.Now.AddSeconds(2);
            while (DateTimeOffset.Now < openDeadline && pixelAvatar.MouthOpenLevel < 2)
                await Task.Delay(8);
            Assert.True(pixelAvatar.MouthOpenLevel >= 2, $"expected mouth open before close confirm, got {pixelAvatar.MouthOpenLevel}");

            // 弹出关闭确认：视觉门控关闭、口型立即归零
            vm.IsCloseConfirmOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(mainWindow.IsAvatarVisualActive);
            Assert.Equal(0, pixelAvatar.MouthOpenLevel);

            // 取消关闭确认：视觉门控恢复、继续说话时口型循环重新运转
            vm.IsCloseConfirmOpen = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(mainWindow.IsAvatarVisualActive);

            mainWindow.OnTtsLevelChanged(1.0f);
            var resumeDeadline = DateTimeOffset.Now.AddSeconds(2);
            while (DateTimeOffset.Now < resumeDeadline && pixelAvatar.MouthOpenLevel < 2)
                await Task.Delay(8);
            Assert.True(pixelAvatar.MouthOpenLevel >= 2, $"expected mouth lip-sync to resume after closing confirm, got {pixelAvatar.MouthOpenLevel}");
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
