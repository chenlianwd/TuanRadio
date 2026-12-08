using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Subjects;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;
using Xunit;
using Path = System.IO.Path;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 冬日圣诞主题回归测试：主题特性描述符、舞台飘雪与同变体色板画刷刷新、
/// 输入框雪线与中英文 IME/回车溅雪自动停帧、DJ 像素圣诞帽与角落小圣诞树交互隔离、
/// 以及紧凑模式/动效开关低功耗停帧。
/// </summary>
public class WinterThemeTests
{
    private static ResourceDictionary LoadBaseColors()
        => (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://AIRadio/Themes/Colors.axaml"));

    private static MainWindowViewModel CreateViewModel(out string settingsFile)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"airadio-winter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        settingsFile = Path.Combine(tempDir, "settings.json");

        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
        audio.Setup(x => x.SpectrumData).Returns(new Subject<float[]>());
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.Playlist).Returns(() => new List<Track>().AsReadOnly());
        audio.Setup(x => x.CurrentTrack).Returns(new Track { Title = "Jingle Bells", Artist = "Winter FM", SourceId = "src-winter" });

        var rec = new Mock<IRecommendationService>();
        rec.Setup(x => x.FeedbackHistory).Returns(new List<UserMusicFeedback>());
        rec.Setup(x => x.RecentlyPlayed).Returns(new List<Track>());

        var storage = new Mock<ISecureStorage>();
        storage.Setup(x => x.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(System.Threading.Tasks.Task.CompletedTask);

        return new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            storage.Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            Path.Combine(tempDir, "playlist.json"),
            settingsFile: settingsFile,
            recommendationService: rec.Object);
    }

    private static void CleanupTempDir(string settingsFile)
    {
        var dir = Path.GetDirectoryName(settingsFile);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GetProfile_DistinguishesWinterChristmas_FromClassicPalettes()
    {
        var winter = AccentPalettes.GetProfile(AccentPalettes.WinterId);
        Assert.Equal(AccentPalettes.WinterId, winter.Id);
        Assert.Equal(AccentBackdropMode.Snowfall, winter.BackdropMode);
        Assert.True(winter.HasChristmasDecor);

        foreach (var id in new[] { AccentPalettes.MintId, AccentPalettes.AmberId, AccentPalettes.SynthwaveId, AccentPalettes.IceId, "unknown" })
        {
            var profile = AccentPalettes.GetProfile(id);
            Assert.Equal(AccentBackdropMode.Starfield, profile.BackdropMode);
            Assert.False(profile.HasChristmasDecor);
        }
    }

    [AvaloniaFact]
    public void Apply_WinterPalette_UpdatesCurrentProfile_AndNotifiesChanged()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(LoadBaseColors());
        string? observedId = null;
        void Handler(string id) => observedId = id;
        AccentPalettes.Changed += Handler;
        try
        {
            AccentPalettes.Apply(app, AccentPalettes.WinterId);
            Assert.Equal(AccentPalettes.WinterId, observedId);
            Assert.Equal(AccentPalettes.WinterId, AccentPalettes.CurrentId);
            Assert.True(AccentPalettes.CurrentProfile.HasChristmasDecor);
            Assert.True(app.TryGetResource("AccentGreen", ThemeVariant.Dark, out var darkAccent));
            Assert.Equal(Color.Parse("#FFF5CE7E"), darkAccent);
            Assert.True(app.TryGetResource("AccentGreen", ThemeVariant.Light, out var lightAccent));
            Assert.Equal(Color.Parse("#FF1B6B46"), lightAccent);

            AccentPalettes.Apply(app, AccentPalettes.MintId);
            Assert.Equal(AccentPalettes.MintId, observedId);
            Assert.False(AccentPalettes.CurrentProfile.HasChristmasDecor);
        }
        finally
        {
            AccentPalettes.Changed -= Handler;
            AccentPalettes.Apply(app, AccentPalettes.MintId);
        }
    }

    [Theory]
    [InlineData(Key.A, KeyModifiers.None, true)]
    [InlineData(Key.Space, KeyModifiers.None, true)]
    [InlineData(Key.Back, KeyModifiers.None, true)]
    [InlineData(Key.Delete, KeyModifiers.None, true)]
    [InlineData(Key.ImeProcessed, KeyModifiers.None, true)]
    [InlineData(Key.V, KeyModifiers.Control, true)]
    [InlineData(Key.C, KeyModifiers.Control, false)]
    [InlineData(Key.A, KeyModifiers.Control, false)]
    [InlineData(Key.Enter, KeyModifiers.None, false)]
    [InlineData(Key.LeftShift, KeyModifiers.Shift, false)]
    [InlineData(Key.Left, KeyModifiers.None, false)]
    [InlineData(Key.Tab, KeyModifiers.None, false)]
    [InlineData(Key.Escape, KeyModifiers.None, false)]
    [InlineData(Key.F5, KeyModifiers.None, false)]
    public void SnowLineOverlay_TypingKeyFilter_HandlesImeAndShortcuts(Key key, KeyModifiers modifiers, bool expected)
    {
        Assert.Equal(expected, SnowLineOverlay.ShouldTriggerTypingSplash(key, modifiers));
    }

    [Fact]
    public void SnowLineOverlay_EstimateCaretX_ScalesAsciiAndCjk_AndClampsInsideBounds()
    {
        var emptyX = SnowLineOverlay.EstimateCaretX("", 0, 400);
        var asciiX = SnowLineOverlay.EstimateCaretX("hello", 5, 400);
        var cjkX = SnowLineOverlay.EstimateCaretX("冬日圣诞快乐", 6, 400);
        var clampedX = SnowLineOverlay.EstimateCaretX(new string('雪', 100), 100, 320);

        Assert.InRange(emptyX, 12, 388);
        Assert.True(asciiX > emptyX);
        Assert.True(cjkX > asciiX);
        Assert.Equal(306.0, clampedX);
    }

    [AvaloniaFact]
    public void SnowLineOverlay_TypingAndSendBurst_AnimateAndAutoSleep_AndRespectMotionToggle()
    {
        var overlay = new SnowLineOverlay { Width = 360, Height = 32, IsVisible = true, IsMotionEnabled = true };
        var window = new Window { Content = overlay, Width = 400, Height = 100 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 静止态 0 FPS 零定时器
            Assert.False(overlay.IsTimerRunning);
            Assert.Equal(0, overlay.ActiveParticleCount);

            overlay.EmitSplashAt(140, count: 6, isSendBurst: false);
            Assert.True(overlay.IsTimerRunning);
            Assert.Equal(6, overlay.ActiveParticleCount);

            // 推进帧直到物理自然收敛
            var settled = false;
            for (var step = 0; step < 180; step++)
            {
                if (!overlay.StepFrame())
                {
                    settled = true;
                    break;
                }
            }
            Assert.True(settled, "雪线与溅雪粒子应在有限帧内自然收敛");
            Assert.Equal(0, overlay.ActiveParticleCount);
            Assert.Equal(0, overlay.MaxNodeDisplacement);

            // 回车发送大簇雪雾，随后关闭背景动效开关：保留静态雪线（IsVisible 仍为 true）但立即停帧清粒子
            overlay.TriggerSendBurst();
            Assert.True(overlay.ActiveParticleCount >= 12);
            Assert.True(overlay.IsTimerRunning);

            overlay.IsMotionEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsVisible);
            Assert.False(overlay.IsTimerRunning);
            Assert.Equal(0, overlay.ActiveParticleCount);
            Assert.Equal(0, overlay.MaxNodeDisplacement);

            // 关闭动效期间击键不再产粒子或开定时器
            overlay.EmitSplashAt(120, count: 6, isSendBurst: false);
            Assert.False(overlay.IsTimerRunning);
            Assert.Equal(0, overlay.ActiveParticleCount);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void StarfieldView_SnowMode_GustDecays_RefreshesBrushWithinSameVariant_AndRespectsSuspension()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(LoadBaseColors());
        var view = new StarfieldView { Width = 600, Height = 168, IsSnowMode = true };
        var window = new Window { Content = view, Width = 620, Height = 200, RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            AccentPalettes.Apply(app, AccentPalettes.MintId);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(view.IsTimerRunning);
            Assert.Equal(Color.Parse("#FF4C4557"), view.ResolvedParticleColor);

            // 同浅色变体切到冬日圣诞：星/雪画刷必须即时切换为霜灰蓝 #FF6C8A9E
            AccentPalettes.Apply(app, AccentPalettes.WinterId);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Color.Parse("#FF6C8A9E"), view.ResolvedParticleColor);

            // 摇树阵雪注入与自然衰减
            view.TriggerSnowGust();
            Assert.True(view.ActiveGustFlakeCount > 0);
            Assert.True(view.GustRemainingSeconds > 2.0);
            for (var i = 0; i < 200; i++)
                view.StepFrame(0.033, 600, 168);
            Assert.Equal(0, view.GustRemainingSeconds);
            Assert.Equal(0, view.ActiveGustFlakeCount);

            // 宽窗重算：放大至 1400 宽后雪花应立刻按比例铺展到右半区（不留右侧空白）
            view.StepFrame(0.033, 1400, 168);
            Assert.True(view.MaxSnowX > 1100, $"期望雪花铺满 1400 宽舞台，实际最大 X={view.MaxSnowX:F1}");

            // 右侧天气安全区雪脊应低于左侧主区
            var leftRidge = StarfieldView.ComputeBottomRidgeHeight(180, 600);
            var rightWeatherRidge = StarfieldView.ComputeBottomRidgeHeight(585, 600);
            Assert.True(rightWeatherRidge < leftRidge);

            // 切出冬日主题时清掉进行中的阵雪
            view.TriggerSnowGust();
            Assert.True(view.ActiveGustFlakeCount > 0);
            view.IsSnowMode = false;
            Assert.Equal(0, view.GustRemainingSeconds);
            Assert.Equal(0, view.ActiveGustFlakeCount);
            view.IsSnowMode = true;

            // 挂起门控（最小化/简洁模式）停帧，恢复后重启
            view.IsAnimationSuspended = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.IsTimerRunning);

            view.IsAnimationSuspended = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(view.IsTimerRunning);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            AccentPalettes.Apply(app, AccentPalettes.MintId);
        }
    }

    [AvaloniaFact]
    public void DjPixelAvatarView_FestiveHat_FollowsPalette_AndRendersAllPresetsSafely()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(LoadBaseColors());
        var avatar = new DjPixelAvatarView { CharacterId = "haru", Width = 42, Height = 42 };
        var window = new Window { Content = avatar, Width = 80, Height = 80 };
        try
        {
            AccentPalettes.Apply(app, AccentPalettes.MintId);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.False(avatar.ResolveShowFestiveHat());

            AccentPalettes.Apply(app, AccentPalettes.WinterId);
            Dispatcher.UIThread.RunJobs();
            Assert.True(avatar.ResolveShowFestiveHat());

            // 显式关闭（如设置页自定义主播草稿预览）优先于全局主题
            avatar.ShowFestiveHat = false;
            Assert.False(avatar.ResolveShowFestiveHat());

            // 显式开启并遍历全部 6 位预设与兜底麦克风（含说话毛球轻晃）均渲染无异常
            avatar.ShowFestiveHat = true;
            foreach (var id in new[] { "haru", "hiyori", "mao", "mark", "natori", "ren", "unknown" })
            {
                avatar.CharacterId = id;
                avatar.IsSpeaking = true;
                avatar.MouthOpenLevel = 3;
                avatar.InvalidateVisual();
                Dispatcher.UIThread.RunJobs();
                Assert.True(DjPixelAvatarView.AreAllGridKeysMapped(id, "happy", 3, false, true));
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            AccentPalettes.Apply(app, AccentPalettes.MintId);
        }
    }

    [AvaloniaFact]
    public void WinterTheme_Integration_TogglesDecorations_TreeGustDoesNotLeakTap_AndCompactSuspendsTimers()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(LoadBaseColors());
        var vm = CreateViewModel(out var settingsFile);
        Window? window = null;
        try
        {
            var titleBar = new TitleBar { DataContext = vm };
            var stage = new ClockStage { DataContext = vm, Height = 168 };
            var deck = new PlayerDeck { DataContext = vm };
            var chat = new ChatArea { DataContext = vm, Height = 200 };
            var host = new StackPanel();
            host.Children.Add(titleBar);
            host.Children.Add(stage);
            host.Children.Add(deck);
            host.Children.Add(chat);

            window = new Window { Content = host, Width = 740, Height = 560, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var snowflake = titleBar.FindControl<Avalonia.Controls.Shapes.Path>("WinterTitleSnowflake")!;
            var starfield = stage.FindControl<StarfieldView>("Starfield")!;
            var tree = stage.FindControl<ChristmasTreeBadge>("WinterTreeBadge")!;
            var favButton = deck.FindControl<Button>("FavoriteButton")!;
            var favLitIcon = favButton.GetVisualDescendants().OfType<PathIcon>().Single(p => p.Classes.Contains("fav-lit"));
            var chatInput = chat.FindControl<TextBox>("ChatInputBox")!;
            var snowLine = chat.FindControl<SnowLineOverlay>("InputSnowLine")!;

            // 默认薄荷绿：所有冬日装饰隐藏，收藏点亮色走主强调色
            vm.IsCurrentFavorite = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsWinterTheme);
            Assert.False(snowflake.IsVisible);
            Assert.False(starfield.IsSnowMode);
            Assert.False(tree.IsVisible);
            Assert.False(snowLine.IsVisible);
            Assert.DoesNotContain("winter", favButton.Classes);
            Assert.Equal(Color.Parse("#FF56F5C4"), Assert.IsAssignableFrom<ISolidColorBrush>(favLitIcon.Foreground).Color);

            // 切换到冬日圣诞：所有冬日元素激活，收藏点亮心切换为冬青浆果红
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.WinterId;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsWinterTheme);
            Assert.True(snowflake.IsVisible);
            Assert.True(starfield.IsSnowMode);
            Assert.True(tree.IsVisible);
            Assert.True(tree.IsTimerRunning);
            Assert.True(snowLine.IsVisible);
            Assert.Contains("winter", favButton.Classes);
            Assert.Equal(Color.Parse("#FFFF8A8F"), Assert.IsAssignableFrom<ISolidColorBrush>(favLitIcon.Foreground).Color);

            // 真实 ChatInputBox 击键（含 IME 组合键）触发雪线溅雪，回车发送触发大簇雪雾
            chatInput.Focus();
            Dispatcher.UIThread.RunJobs();
            chatInput.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.ImeProcessed,
                KeyModifiers = KeyModifiers.None,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.True(snowLine.ActiveParticleCount > 0);
            Assert.True(snowLine.IsTimerRunning);

            snowLine.ResetMotion();
            vm.ChatVM.InputText = "圣诞快乐";
            Dispatcher.UIThread.RunJobs();
            chatInput.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.None,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.True(snowLine.ActiveParticleCount >= 12);

            // 点击发送按钮同样触发大簇雪雾
            snowLine.ResetMotion();
            vm.ChatVM.InputText = "点一首圣诞歌";
            Dispatcher.UIThread.RunJobs();
            var sendButton = chat.FindControl<Button>("SendButton")!;
            sendButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(snowLine.ActiveParticleCount >= 12);

            // 点击左下角小圣诞树：触发阵雪且绝不冒泡误切歌词或频谱样式
            var styleBefore = vm.SpectrumVM.SelectedStyle;
            var lyricsBefore = vm.IsLyricsMode;
            var treeCenter = tree.TranslatePoint(new Point(tree.Bounds.Width / 2, tree.Bounds.Height / 2), window)!.Value;
            window.MouseMove(treeCenter);
            Dispatcher.UIThread.RunJobs();
            window.MouseDown(treeCenter, MouseButton.Left);
            window.MouseUp(treeCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.True(starfield.ActiveGustFlakeCount > 0);
            Assert.Equal(styleBefore, vm.SpectrumVM.SelectedStyle);
            Assert.Equal(lyricsBefore, vm.IsLyricsMode);

            // 简洁模式低功耗门控：舞台飘雪与小树呼吸定时器同步暂停
            vm.IsCompactMode = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(starfield.IsTimerRunning);
            Assert.False(tree.IsTimerRunning);

            vm.IsCompactMode = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(starfield.IsTimerRunning);
            Assert.True(tree.IsTimerRunning);

            // 关闭背景动效开关：小树停帧且光标退回默认箭头（不谎报可点击落雪）
            vm.SettingsVM.EnableStarfield = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(tree.IsTimerRunning);
            Assert.Same(Cursor.Default, tree.Cursor);
            Assert.True(snowLine.IsVisible);

            vm.SettingsVM.EnableStarfield = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(tree.IsTimerRunning);
            Assert.NotSame(Cursor.Default, tree.Cursor);

            // 切回薄荷绿：零残留复原
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.MintId;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsWinterTheme);
            Assert.False(snowflake.IsVisible);
            Assert.False(starfield.IsSnowMode);
            Assert.False(tree.IsVisible);
            Assert.False(tree.IsTimerRunning);
            Assert.False(snowLine.IsVisible);
            Assert.DoesNotContain("winter", favButton.Classes);
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            vm.Dispose();
            AccentPalettes.Apply(app, AccentPalettes.MintId);
            CleanupTempDir(settingsFile);
        }
    }
}
