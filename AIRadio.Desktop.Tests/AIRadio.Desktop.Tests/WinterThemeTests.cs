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

            // 摇树阵雪 + 树冠抖雪爆发与自然衰减
            var initialDepth = view.AverageMainSnowDepth;
            view.TriggerTreeSnowBurst(28, 150);
            Assert.True(view.ActiveTreeBurstCount >= 24);
            Assert.True(view.ActiveGustFlakeCount >= 30);
            Assert.True(view.GustRemainingSeconds > 2.5);
            for (var i = 0; i < 320; i++)
                view.StepFrame(0.033, 600, 168);
            Assert.Equal(0, view.GustRemainingSeconds);
            Assert.Equal(0, view.ActiveGustFlakeCount);
            Assert.Equal(0, view.ActiveTreeBurstCount);

            // 真实动态积雪：落雪推进后主区积雪应明显增高，且封顶不遮挡时钟/天气安全区
            Assert.True(view.AverageMainSnowDepth > initialDepth + 0.8,
                $"期望雪花落地后地面积雪增长，初始={initialDepth:F2}，当前={view.AverageMainSnowDepth:F2}");
            Assert.True(view.MaxGroundSnowDepth <= 27.5, $"积雪高度应受上限约束，实际={view.MaxGroundSnowDepth:F2}");
            Assert.True(view.WeatherZoneSnowDepth <= 7.5, $"右侧天气区积雪应压低避让，实际={view.WeatherZoneSnowDepth:F2}");

            // 播放中雪地小狗在 2D 平面（左右 X + 上下纵深 DepthRatio）连续移动，绝不单帧瞬移，
            // 且所有姿态过渡严格遵循连续生物力学链：Running ↔ Standing ↔ Sitting ↔ Lying ↔ Rolling
            view.IsTrackPlaying = true;
            var prevDogX = view.DogX;
            var prevDepth = view.DogDepthRatio;
            var prevAction = view.DogAction;
            var minDepthSeen = prevDepth;
            var maxDepthSeen = prevDepth;
            var seenActions = new HashSet<SnowDogAction> { prevAction };
            for (var i = 0; i < 2400; i++)
            {
                view.StepFrame(0.033, 600, 168);
                var deltaX = Math.Abs(view.DogX - prevDogX);
                var deltaDepth = Math.Abs(view.DogDepthRatio - prevDepth);
                Assert.True(deltaX < 8.0, $"小狗单帧 X 位移过大（疑似瞬移）：{deltaX:F1}px");
                Assert.True(deltaDepth < 0.25, $"小狗单帧纵深跳变过大：{deltaDepth:F2}");

                var nextAction = view.DogAction;
                if (nextAction != prevAction)
                {
                    Assert.True(IsAdjacentDogTransition(prevAction, nextAction),
                        $"小狗动作跳变不连续：{prevAction} -> {nextAction}");
                    prevAction = nextAction;
                }
                seenActions.Add(nextAction);
                minDepthSeen = Math.Min(minDepthSeen, view.DogDepthRatio);
                maxDepthSeen = Math.Max(maxDepthSeen, view.DogDepthRatio);
                prevDogX = view.DogX;
                prevDepth = view.DogDepthRatio;
            }
            Assert.True(view.ActiveFootprintCount > 0, "播放中小狗跑动应在雪地留下 2D 脚印");
            Assert.True(maxDepthSeen - minDepthSeen > 0.20,
                $"期望小狗在 2D 雪地平面有明显上下纵深移动，实际范围={minDepthSeen:F2}..{maxDepthSeen:F2}");
            Assert.Contains(SnowDogAction.Running, seenActions);
            Assert.Contains(SnowDogAction.Standing, seenActions);
            Assert.Contains(SnowDogAction.Sitting, seenActions);
            Assert.Contains(SnowDogAction.Lying, seenActions);
            Assert.Contains(SnowDogAction.Rolling, seenActions);

            // 切歌平滑重置：积雪回落且小狗保持原地绝不瞬移
            var depthBeforeReset = view.AverageMainSnowDepth;
            var dogXBeforeReset = view.DogX;
            var dogDepthBeforeReset = view.DogDepthRatio;
            view.ResetSnowScene(smooth: true);
            Assert.True(view.IsMeltingReset);
            Assert.Equal(dogXBeforeReset, view.DogX);
            Assert.Equal(dogDepthBeforeReset, view.DogDepthRatio);
            for (var i = 0; i < 120; i++)
                view.StepFrame(0.033, 600, 168);
            Assert.False(view.IsMeltingReset);
            Assert.True(view.AverageMainSnowDepth < depthBeforeReset,
                $"平滑重置后积雪应回落，重置前={depthBeforeReset:F2}，重置后={view.AverageMainSnowDepth:F2}");
            view.IsTrackPlaying = false;

            // 宽窗重算：放大至 1400 宽后雪花应立刻按比例铺展到右半区（不留右侧空白）
            view.StepFrame(0.033, 1400, 168);
            Assert.True(view.MaxSnowX > 1100, $"期望雪花铺满 1400 宽舞台，实际最大 X={view.MaxSnowX:F1}");

            // 右侧天气安全区雪脊应低于左侧主区；移动端关闭右侧安全区（RightSafeZoneWidth=0）时右缘保持完整雪坡高度
            var leftRidge = StarfieldView.ComputeBottomRidgeHeight(180, 600);
            var rightWeatherRidge = StarfieldView.ComputeBottomRidgeHeight(585, 600);
            var rightFullWidthRidge = StarfieldView.ComputeBottomRidgeHeight(585, 600, rightSafeWidth: 0);
            Assert.True(rightWeatherRidge < leftRidge);
            Assert.True(rightFullWidthRidge > rightWeatherRidge + 5.0);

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

    private static bool IsAdjacentDogTransition(SnowDogAction from, SnowDogAction to)
        => (from, to) is
            (SnowDogAction.Running, SnowDogAction.Standing) or
            (SnowDogAction.Standing, SnowDogAction.Running) or
            (SnowDogAction.Standing, SnowDogAction.Sitting) or
            (SnowDogAction.Sitting, SnowDogAction.Standing) or
            (SnowDogAction.Sitting, SnowDogAction.Lying) or
            (SnowDogAction.Lying, SnowDogAction.Sitting) or
            (SnowDogAction.Lying, SnowDogAction.Rolling) or
            (SnowDogAction.Rolling, SnowDogAction.Lying);

    [AvaloniaFact]
    public void SnowDogBadge_RendersAllBreedsAndAllActionsSafely_WithoutVisibleTooltip()
    {
        var dog = new SnowDogBadge();
        var window = new Window { Content = dog, Width = 60, Height = 60 };
        try
        {
            window.Show();
            Assert.Null(ToolTip.GetTip(dog));
            Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(dog)));

            foreach (var breed in Enum.GetValues<SnowDogBreed>())
            {
                dog.Breed = breed;
                Assert.Null(ToolTip.GetTip(dog));
                Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(dog)));

                foreach (var action in Enum.GetValues<SnowDogAction>())
                {
                    for (var frame = 0; frame < 4; frame++)
                    {
                        var buried = action is SnowDogAction.BuriedTailUp or SnowDogAction.BuriedHeadPeek or SnowDogAction.Emerging ? 5.0 : 0.0;
                        var shakeX = action == SnowDogAction.Shaking ? (frame % 2 == 0 ? -1.8 : 1.8) : 0.0;
                        var dust = action is SnowDogAction.Emerging or SnowDogAction.Shaking or SnowDogAction.Running && frame == 0;
                        dog.UpdatePose(facingRight: frame % 2 == 0, action, frame, hopOffsetY: frame == 1 ? 2.5 : 0, buried, shakeX, dust);
                        Dispatcher.UIThread.RunJobs();
                    }
                }
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task SnowDogBadge_LanguageChangedOffUiThread_DoesNotThrowAndStillRefreshes()
    {
        // 语言变化的通知不一定来自界面线程（别的线程切换语言时，上一个用例的徽章可能还挂着）：
        // 徽章要回到自己所在的线程再改，不能把「Call from invalid thread」抛给切换语言的一方
        var dog = new SnowDogBadge { Breed = SnowDogBreed.Shiba };
        var window = new Window { Content = dog, Width = 60, Height = 60 };
        try
        {
            AppLanguage.Apply("zh");
            window.Show();
            Assert.Equal("柴犬", Avalonia.Automation.AutomationProperties.GetName(dog));

            await Task.Run(() => AppLanguage.Apply("en"));

            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Shiba Inu", Avalonia.Automation.AutomationProperties.GetName(dog));
        }
        finally
        {
            AppLanguage.Apply("zh");
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void StarfieldView_SnowDogDrag_GroundPlacementAndLowDrop_SettleWithoutCrater()
    {
        var view = new StarfieldView { Width = 600, Height = 168, IsSnowMode = true, IsTrackPlaying = false };
        var window = new Window { Content = view, Width = 620, Height = 200, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 1. 拖动到雪地任意位置并贴雪放下：停在目标位置、无雪洞
            view.BeginDogDrag(260, 160);
            Assert.Equal(SnowDogAction.Held, view.DogAction);
            Assert.True(view.IsDogInteracting);

            view.UpdateDogDrag(310, 162);
            Assert.Equal(310, view.DogX, precision: 1);
            Assert.True(view.DogHopY < 3.0);

            // 贴雪面往右侧天气安全区拖动时，拖动阶段即挡在雪地安全边界内，松手零弹回跳变
            view.UpdateDogDrag(580, 162);
            var clampedGroundX = view.DogX;
            Assert.True(clampedGroundX < 420.0, $"贴雪面拖动应避让右下天气区，实际 X={clampedGroundX:F1}");

            view.EndDogDrag(580, 162);
            Assert.False(view.IsDogInteracting);
            Assert.Equal(SnowDogAction.Standing, view.DogAction);
            Assert.Equal(0, view.ActiveSnowHoleCount);
            Assert.Equal(clampedGroundX, view.DogX, precision: 1);

            // 2. 低空（低于砸洞阈值）松手：自由落体后轻巧落地，不砸大雪洞
            view.BeginDogDrag(240, 134);
            Assert.InRange(view.DogHopY, 10.0, StarfieldView.DogHighDropThresholdPx - 2.0);
            view.EndDogDrag(240, 134);
            Assert.Equal(SnowDogAction.Falling, view.DogAction);

            for (var i = 0; i < 40; i++)
                view.StepFrame(0.033, 600, 168);

            Assert.False(view.IsDogInteracting);
            Assert.Equal(SnowDogAction.Standing, view.DogAction);
            Assert.Equal(0, view.ActiveSnowHoleCount);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void StarfieldView_SnowDogDrag_HighDrop_CarvesHole_CoversAllFourBuriedAndShakeVariants_AndMeltsCleanly()
    {
        var view = new StarfieldView { Width = 600, Height = 168, IsSnowMode = true, IsTrackPlaying = false };
        var window = new Window { Content = view, Width = 620, Height = 200, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var combos = new[]
            {
                (SnowDogBuriedVariant.TailUp, SnowDogShakeOrder.ShakeInHoleThenJump, SnowDogAction.BuriedTailUp),
                (SnowDogBuriedVariant.HeadPeek, SnowDogShakeOrder.ShakeInHoleThenJump, SnowDogAction.BuriedHeadPeek),
                (SnowDogBuriedVariant.TailUp, SnowDogShakeOrder.JumpOutThenShake, SnowDogAction.BuriedTailUp),
                (SnowDogBuriedVariant.HeadPeek, SnowDogShakeOrder.JumpOutThenShake, SnowDogAction.BuriedHeadPeek),
            };

            foreach (var (buriedVariant, shakeOrder, expectedBuriedAction) in combos)
            {
                view.ForcedBuriedVariant = buriedVariant;
                view.ForcedShakeOrder = shakeOrder;

                view.BeginDogDrag(250, 48);
                Assert.Equal(SnowDogAction.Held, view.DogAction);
                Assert.True(view.DogHopY >= StarfieldView.DogHighDropThresholdPx);

                view.EndDogDrag(250, 48);
                Assert.Equal(SnowDogAction.Falling, view.DogAction);

                var timeline = new List<SnowDogAction> { view.DogAction };
                var sawCraterSplash = false;
                var sawBuriedClip = false;
                var sawJumpOutAirborne = false;
                var sawDustWhileJumpingOut = false;
                var holeCountBefore = view.ActiveSnowHoleCount;

                for (var step = 0; step < 180; step++)
                {
                    view.StepFrame(0.033, 600, 168);
                    if (timeline[^1] != view.DogAction)
                        timeline.Add(view.DogAction);
                    if (view.ActiveTreeBurstCount >= 18)
                        sawCraterSplash = true;
                    if (view.DogAction == expectedBuriedAction && view.DogBuriedDepthPx is > 1.5 and < 3.5)
                        sawBuriedClip = true;
                    if (view.DogAction == SnowDogAction.Running && view.DogHopY > 2.0)
                    {
                        sawJumpOutAirborne = true;
                        if (view.DogHasSnowDust)
                            sawDustWhileJumpingOut = true;
                    }
                    if (!view.IsDogInteracting)
                        break;
                }

                Assert.False(view.IsDogInteracting, $"组合 {buriedVariant}+{shakeOrder} 应在有限帧内完成并回到生态状态");
                Assert.Equal(SnowDogAction.Standing, view.DogAction);
                Assert.False(view.DogHasSnowDust);
                Assert.True(view.ActiveSnowHoleCount > holeCountBefore || view.ActiveSnowHoleCount >= 1);
                Assert.True(sawCraterSplash, "高空砸地应炸出大蓬雪花粒子");
                Assert.True(sawBuriedClip, "栽进雪洞期间应具备下陷裁切深度");
                Assert.True(sawJumpOutAirborne, "小狗应纵身跃出雪洞");
                Assert.True(Math.Abs(view.DogX - 250) >= 12.0, $"跳出雪洞后应离开原洞口位置，实际 X={view.DogX:F1}");

                var buriedIdx = timeline.IndexOf(expectedBuriedAction);
                var emergeIdx = timeline.IndexOf(SnowDogAction.Emerging);
                var shakeIdx = timeline.IndexOf(SnowDogAction.Shaking);
                var jumpIdx = timeline.IndexOf(SnowDogAction.Running);

                Assert.True(buriedIdx > 0, $"序列缺少 {expectedBuriedAction}: {string.Join(" -> ", timeline)}");
                Assert.True(emergeIdx > buriedIdx, $"序列未在栽洞后钻出: {string.Join(" -> ", timeline)}");
                Assert.True(shakeIdx > emergeIdx && jumpIdx > emergeIdx, $"序列缺少甩雪或跳出: {string.Join(" -> ", timeline)}");

                if (shakeOrder == SnowDogShakeOrder.ShakeInHoleThenJump)
                {
                    Assert.True(shakeIdx < jumpIdx, $"ShakeInHoleThenJump 应先甩雪再跳出: {string.Join(" -> ", timeline)}");
                }
                else
                {
                    Assert.True(jumpIdx < shakeIdx, $"JumpOutThenShake 应先跳出再甩雪: {string.Join(" -> ", timeline)}");
                    Assert.True(sawDustWhileJumpingOut, "先跳出再甩雪时，跳出空中仍应顶着身上沾的雪点");
                }
            }

            // 不设强制项时多次随机掉落，两种栽洞画面与两种甩雪顺序均可被抽到
            view.ForcedBuriedVariant = null;
            view.ForcedShakeOrder = null;
            var seenBuried = new HashSet<SnowDogBuriedVariant>();
            var seenShakeOrder = new HashSet<SnowDogShakeOrder>();
            for (var round = 0; round < 24 && (seenBuried.Count < 2 || seenShakeOrder.Count < 2); round++)
            {
                view.BeginDogDrag(220 + (round % 5) * 35, 36);
                view.EndDogDrag(220 + (round % 5) * 35, 36);
                for (var step = 0; step < 30 && view.DogAction == SnowDogAction.Falling; step++)
                    view.StepFrame(0.033, 600, 168);
                seenBuried.Add(view.LastBuriedVariant);
                seenShakeOrder.Add(view.LastShakeOrder);
            }
            Assert.Equal(2, seenBuried.Count);
            Assert.Equal(2, seenShakeOrder.Count);

            // 切歌平滑融雪应加速填平雪洞
            Assert.True(view.ActiveSnowHoleCount > 0);
            view.ResetSnowScene(smooth: true);
            for (var i = 0; i < 160; i++)
                view.StepFrame(0.033, 600, 168);
            Assert.Equal(0, view.ActiveSnowHoleCount);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ClockStage_SnowDog_RealMouseDragToSkyAndRelease_CarvesHole_WithoutCyclingBreedOrLeakingTap()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(LoadBaseColors());
        var vm = CreateViewModel(out var settingsFile);
        Window? window = null;
        try
        {
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.WinterId;
            var stage = new ClockStage { DataContext = vm, Height = 168 };
            window = new Window { Content = stage, Width = 740, Height = 200, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var starfield = stage.FindControl<StarfieldView>("Starfield")!;
            var snowDog = stage.FindControl<SnowDogBadge>("WinterSnowDog")!;
            Assert.Null(ToolTip.GetTip(snowDog));

            var styleBefore = vm.SpectrumVM.SelectedStyle;
            var lyricsBefore = vm.IsLyricsMode;
            var breedBefore = snowDog.Breed;
            var topBefore = Canvas.GetTop(snowDog);

            var dogCenter = snowDog.TranslatePoint(new Point(snowDog.Bounds.Width / 2, snowDog.Bounds.Height / 2), window)!.Value;
            var skyPoint = new Point(Math.Clamp(dogCenter.X + 45, 90, 480), 36);

            window.MouseMove(dogCenter);
            Dispatcher.UIThread.RunJobs();
            window.MouseDown(dogCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.MouseMove(skyPoint, RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();

            Assert.True(snowDog.IsDragging);
            Assert.Equal(SnowDogAction.Held, starfield.DogAction);
            Assert.True(Canvas.GetTop(snowDog) < topBefore - 30.0, "拖到空中时小狗控件应真实上移跟随鼠标");

            window.MouseUp(skyPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.False(snowDog.IsDragging);
            Assert.Equal(breedBefore, snowDog.Breed);
            Assert.Equal(styleBefore, vm.SpectrumVM.SelectedStyle);
            Assert.Equal(lyricsBefore, vm.IsLyricsMode);
            Assert.Equal(SnowDogAction.Falling, starfield.DogAction);

            for (var i = 0; i < 180 && starfield.IsDogInteracting; i++)
                starfield.StepFrame(0.033, 740, 168);

            Assert.False(starfield.IsDogInteracting);
            Assert.True(starfield.ActiveSnowHoleCount >= 1);
            Assert.Equal(breedBefore, snowDog.Breed);

            // 拖拽结束后再次轻点小狗，依然正常切换品种
            Dispatcher.UIThread.RunJobs();
            var dogCenterAfter = snowDog.TranslatePoint(new Point(snowDog.Bounds.Width / 2, snowDog.Bounds.Height / 2), window)!.Value;
            window.MouseMove(dogCenterAfter);
            window.MouseDown(dogCenterAfter, MouseButton.Left);
            window.MouseUp(dogCenterAfter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(breedBefore, snowDog.Breed);
            Assert.Equal(styleBefore, vm.SpectrumVM.SelectedStyle);
            Assert.Equal(lyricsBefore, vm.IsLyricsMode);

            // 拖动中途隐藏雪地层（关闭背景动效）或切简洁模式，子控件与舞台拖拽状态必须同步复位不卡死
            var dogCenter2 = snowDog.TranslatePoint(new Point(snowDog.Bounds.Width / 2, snowDog.Bounds.Height / 2), window)!.Value;
            window.MouseMove(dogCenter2);
            window.MouseDown(dogCenter2, MouseButton.Left);
            window.MouseMove(new Point(dogCenter2.X + 20, 44), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            Assert.True(snowDog.IsDragging);
            Assert.Equal(SnowDogAction.Held, starfield.DogAction);

            vm.SettingsVM.EnableStarfield = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(snowDog.IsDragging);
            Assert.NotEqual(SnowDogAction.Held, starfield.DogAction);

            vm.SettingsVM.EnableStarfield = true;
            Dispatcher.UIThread.RunJobs();
            for (var i = 0; i < 180 && starfield.IsDogInteracting; i++)
                starfield.StepFrame(0.033, 740, 168);
            Dispatcher.UIThread.RunJobs();

            var dogCenter3 = snowDog.TranslatePoint(new Point(snowDog.Bounds.Width / 2, snowDog.Bounds.Height / 2), window)!.Value;
            window.MouseMove(dogCenter3);
            window.MouseDown(dogCenter3, MouseButton.Left);
            window.MouseMove(new Point(dogCenter3.X + 20, 44), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            Assert.True(snowDog.IsDragging);

            vm.IsCompactMode = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(snowDog.IsDragging);
            Assert.NotEqual(SnowDogAction.Held, starfield.DogAction);
            window.MouseUp(new Point(dogCenter3.X + 20, 44), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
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
    public void SleighProgressOverlay_TracksProgress_AnimatesOnlyWhenPlaying_AndAutoSleepsOnPause()
    {
        var sleigh = new SleighProgressOverlay
        {
            Width = 600,
            Height = 24,
            IsVisible = true,
            IsTrackSeekable = true,
            IsMotionEnabled = true,
            Progress = 0.0,
        };
        var window = new Window { Content = sleigh, Width = 640, Height = 80 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 暂停且无尾迹：静止 0 FPS
            Assert.False(sleigh.IsTimerRunning);
            var leftStart = sleigh.ComputeSpriteLeft(600);
            sleigh.Progress = 0.5;
            var leftMid = sleigh.ComputeSpriteLeft(600);
            sleigh.Progress = 1.0;
            var leftEnd = sleigh.ComputeSpriteLeft(600);
            Assert.True(leftMid > leftStart + 200);
            Assert.True(leftEnd > leftMid + 200);
            Assert.True(leftEnd <= 600 - 33.6 - 2.0 + 0.1);

            // 开始播放：启动定时器并洒出暖金/雪白星尘尾迹
            sleigh.IsPlaying = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(sleigh.IsTimerRunning);
            for (var i = 0; i < 6; i++)
                sleigh.StepFrame(0.04, 600, 24);
            Assert.True(sleigh.ActiveTrailCount > 0);

            // 暂停后推进帧直到星尘消散：自动停帧收敛
            sleigh.IsPlaying = false;
            var settled = false;
            for (var i = 0; i < 40; i++)
            {
                if (!sleigh.StepFrame(0.04, 600, 24))
                {
                    settled = true;
                    break;
                }
            }
            Assert.True(settled);
            Assert.Equal(0, sleigh.ActiveTrailCount);

            // 暂停态进度跳变（如切歌归零）不误洒星尘或启动定时器
            sleigh.Progress = 0.0;
            Dispatcher.UIThread.RunJobs();
            Assert.False(sleigh.IsTimerRunning);
            Assert.Equal(0, sleigh.ActiveTrailCount);

            // 关闭背景动效开关：保留静止雪橇但立刻清尾迹停帧
            sleigh.IsPlaying = true;
            sleigh.StepFrame(0.04, 600, 24);
            sleigh.IsMotionEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(sleigh.IsTimerRunning);
            Assert.Equal(0, sleigh.ActiveTrailCount);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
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
            var statusBar = new StatusBar { DataContext = vm, Height = 28 };
            var host = new StackPanel();
            host.Children.Add(titleBar);
            host.Children.Add(stage);
            host.Children.Add(deck);
            host.Children.Add(chat);
            host.Children.Add(statusBar);

            window = new Window { Content = host, Width = 740, Height = 600, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var snowflake = titleBar.FindControl<Avalonia.Controls.Shapes.Path>("WinterTitleSnowflake")!;
            var starfield = stage.FindControl<StarfieldView>("Starfield")!;
            var fairyLights = stage.FindControl<FairyLightsOverlay>("WinterFairyLights")!;
            var tree = stage.FindControl<ChristmasTreeBadge>("WinterTreeBadge")!;
            var dogLayer = stage.FindControl<Canvas>("SnowDogLayer")!;
            var snowDog = stage.FindControl<SnowDogBadge>("WinterSnowDog")!;
            var favButton = deck.FindControl<Button>("FavoriteButton")!;
            var sleigh = deck.FindControl<SleighProgressOverlay>("WinterSleighOverlay")!;
            var favLitIcon = favButton.GetVisualDescendants().OfType<PathIcon>().Single(p => p.Classes.Contains("fav-lit"));
            var chatInput = chat.FindControl<TextBox>("ChatInputBox")!;
            var snowLine = chat.FindControl<SnowLineOverlay>("InputSnowLine")!;
            var holly = statusBar.FindControl<Canvas>("WinterHollyEmblem")!;

            // 默认薄荷绿：所有冬日装饰隐藏，收藏点亮色走主强调色
            vm.IsCurrentFavorite = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsWinterTheme);
            Assert.False(snowflake.IsVisible);
            Assert.False(starfield.IsSnowMode);
            Assert.False(fairyLights.IsVisible);
            Assert.False(tree.IsVisible);
            Assert.False(dogLayer.IsVisible);
            Assert.False(sleigh.IsVisible);
            Assert.False(snowLine.IsVisible);
            Assert.False(holly.IsVisible);
            Assert.DoesNotContain("winter", favButton.Classes);
            Assert.Equal(Color.Parse("#FF56F5C4"), Assert.IsAssignableFrom<ISolidColorBrush>(favLitIcon.Foreground).Color);

            // 切换到冬日圣诞：所有冬日元素激活，收藏点亮心切换为冬青浆果红
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.WinterId;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsWinterTheme);
            Assert.True(snowflake.IsVisible);
            Assert.True(starfield.IsSnowMode);
            Assert.True(fairyLights.IsVisible);
            Assert.True(fairyLights.IsTimerRunning);
            Assert.True(tree.IsVisible);
            Assert.True(tree.IsTimerRunning);
            Assert.True(dogLayer.IsVisible);
            Assert.True(sleigh.IsVisible);
            Assert.True(snowLine.IsVisible);
            Assert.True(holly.IsVisible);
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

            // 点击左下角小圣诞树：树身立即进入摇摆态、树冠抖出雪花且掀起阵雪，并绝不冒泡误切歌词或频谱样式
            var styleBefore = vm.SpectrumVM.SelectedStyle;
            var lyricsBefore = vm.IsLyricsMode;
            var treeCenter = tree.TranslatePoint(new Point(tree.Bounds.Width / 2, tree.Bounds.Height / 2), window)!.Value;
            window.MouseMove(treeCenter);
            Dispatcher.UIThread.RunJobs();
            window.MouseDown(treeCenter, MouseButton.Left);
            window.MouseUp(treeCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.True(tree.IsShaking);
            Assert.True(fairyLights.IsFlashing);
            Assert.True(starfield.ActiveTreeBurstCount >= 24);
            Assert.True(starfield.ActiveGustFlakeCount >= 30);
            Assert.Equal(styleBefore, vm.SpectrumVM.SelectedStyle);
            Assert.Equal(lyricsBefore, vm.IsLyricsMode);

            // 点击雪地小狗（含快速连点）：循环切换 4 种雪橇犬（萨摩耶→柴犬→阿拉斯加→哈士奇→萨摩耶），且不冒泡误切歌词/频谱
            Assert.Equal(SnowDogBreed.Samoyed, snowDog.Breed);
            foreach (var expectedBreed in new[] { SnowDogBreed.Shiba, SnowDogBreed.Malamute, SnowDogBreed.Husky, SnowDogBreed.Samoyed })
            {
                var dogCenter = snowDog.TranslatePoint(new Point(snowDog.Bounds.Width / 2, snowDog.Bounds.Height / 2), window)!.Value;
                window.MouseMove(dogCenter);
                Dispatcher.UIThread.RunJobs();
                window.MouseDown(dogCenter, MouseButton.Left);
                window.MouseUp(dogCenter, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(expectedBreed, snowDog.Breed);
                Assert.Equal(styleBefore, vm.SpectrumVM.SelectedStyle);
                Assert.Equal(lyricsBefore, vm.IsLyricsMode);
            }

            // 简洁模式低功耗门控：舞台飘雪、顶沿灯串与小树呼吸定时器同步暂停
            vm.IsCompactMode = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(starfield.IsTimerRunning);
            Assert.False(fairyLights.IsTimerRunning);
            Assert.False(tree.IsTimerRunning);

            vm.IsCompactMode = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(starfield.IsTimerRunning);
            Assert.True(fairyLights.IsTimerRunning);
            Assert.True(tree.IsTimerRunning);

            // 关闭背景动效开关：小树与灯串停帧、小狗随雪地隐藏，且小树光标退回默认箭头
            vm.SettingsVM.EnableStarfield = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(tree.IsTimerRunning);
            Assert.False(fairyLights.IsTimerRunning);
            Assert.False(dogLayer.IsVisible);
            Assert.Same(Cursor.Default, tree.Cursor);
            Assert.True(snowLine.IsVisible);

            vm.SettingsVM.EnableStarfield = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(tree.IsTimerRunning);
            Assert.True(fairyLights.IsTimerRunning);
            Assert.True(dogLayer.IsVisible);
            Assert.NotSame(Cursor.Default, tree.Cursor);

            // 切回薄荷绿：零残留复原
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.MintId;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsWinterTheme);
            Assert.False(snowflake.IsVisible);
            Assert.False(starfield.IsSnowMode);
            Assert.False(fairyLights.IsVisible);
            Assert.False(fairyLights.IsTimerRunning);
            Assert.False(tree.IsVisible);
            Assert.False(tree.IsTimerRunning);
            Assert.False(dogLayer.IsVisible);
            Assert.False(sleigh.IsVisible);
            Assert.False(snowLine.IsVisible);
            Assert.False(holly.IsVisible);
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

    [AvaloniaFact]
    public void WinterTheme_InLightMode_LocksStageToDarkGlassScope_KeepsOuterLight_AndSwitchesDefaultSpectrum()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(LoadBaseColors());
        var vm = CreateViewModel(out var settingsFile);
        Window? window = null;
        try
        {
            vm.SettingsVM.SelectedThemeMode = ThemeModes.Light;
            vm.IsDarkMode = false;
            vm.SettingsVM.SelectedSpectrumStyle = "vfd";

            var stage = new ClockStage { DataContext = vm, Height = 168 };
            var deck = new PlayerDeck { DataContext = vm };
            var chat = new ChatArea { DataContext = vm, Height = 180 };
            var host = new StackPanel();
            host.Children.Add(stage);
            host.Children.Add(deck);
            host.Children.Add(chat);

            window = new Window { Content = host, Width = 740, Height = 500, RequestedThemeVariant = ThemeVariant.Light };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var stageScope = stage.FindControl<ThemeVariantScope>("StageThemeScope")!;
            var stageRoot = stage.FindControl<Grid>("StageRoot")!;
            var starfield = stage.FindControl<StarfieldView>("Starfield")!;
            var clockTimeRow = stage.FindControl<StackPanel>("ClockTimeRow")!;
            var snowLine = chat.FindControl<SnowLineOverlay>("InputSnowLine")!;
            var sleigh = deck.FindControl<SleighProgressOverlay>("WinterSleighOverlay")!;

            // 常规主题浅色模式：舞台继承浅色底、无暗光辉光、保持常规频谱 vfd
            Assert.Equal(ThemeVariant.Default, stageScope.RequestedThemeVariant);
            Assert.Equal(ThemeVariant.Light, starfield.ActualThemeVariant);
            Assert.Equal(Color.Parse("#FFF4EFF8"), Assert.IsAssignableFrom<ISolidColorBrush>(stageRoot.Background).Color);
            Assert.DoesNotContain("dark-glow", clockTimeRow.Classes);
            Assert.Equal("vfd", vm.SpectrumVM.SelectedStyle);

            // 切至冬日圣诞：外壳（雪线/雪橇）维持浅色，舞台表窗自动锁定深邃冬夜变体与纯白雪花，频谱自动切至 aurora
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.WinterId;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(ThemeVariant.Dark, stageScope.RequestedThemeVariant);
            Assert.Equal(ThemeVariant.Dark, starfield.ActualThemeVariant);
            Assert.Equal(Color.Parse("#F0070E0B"), Assert.IsAssignableFrom<ISolidColorBrush>(stageRoot.Background).Color);
            Assert.Equal(Color.Parse("#FFF2F8FF"), starfield.ResolvedParticleColor);
            Assert.Contains("dark-glow", clockTimeRow.Classes);
            Assert.Equal(ThemeVariant.Light, snowLine.ActualThemeVariant);
            Assert.Equal(ThemeVariant.Light, sleigh.ActualThemeVariant);
            Assert.Equal(SettingsViewModel.DefaultWinterSpectrumStyle, vm.SpectrumVM.SelectedStyle);

            // 浅色外壳下的雪线与雪橇动效均可干净渲染（带底影、渐变雪体与星尘）
            snowLine.EmitSplashAt(120, count: 6, isSendBurst: false);
            snowLine.StepFrame();
            sleigh.IsTrackSeekable = true;
            sleigh.IsPlaying = true;
            sleigh.Progress = 0.45;
            sleigh.StepFrame(0.09, 600, 24);
            Dispatcher.UIThread.RunJobs();

            // 在冬日圣诞下点击频谱列可切到关闭（off），再点一次回到 bars，不锁死
            var leftSpectrum = stage.FindControl<SpectrumView>("ClockSpectrumLeft")!;
            stage.RouteStageTap(leftSpectrum, vm);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(SettingsViewModel.OffSpectrumStyle, vm.SpectrumVM.SelectedStyle);

            stage.RouteStageTap(leftSpectrum, vm);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("bars", vm.SpectrumVM.SelectedStyle);

            // 切回薄荷绿：舞台立刻回归浅色、关闭暗光辉光、常规频谱 vfd 完整还原
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.MintId;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(ThemeVariant.Default, stageScope.RequestedThemeVariant);
            Assert.Equal(ThemeVariant.Light, starfield.ActualThemeVariant);
            Assert.Equal(Color.Parse("#FFF4EFF8"), Assert.IsAssignableFrom<ISolidColorBrush>(stageRoot.Background).Color);
            Assert.DoesNotContain("dark-glow", clockTimeRow.Classes);
            Assert.Equal("vfd", vm.SpectrumVM.SelectedStyle);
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

    [AvaloniaFact]
    public void WinterTheme_LanguageSwitchWithRealSettingsComboBoxes_PreservesWinterPaletteAndSpectrumSlots()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(LoadBaseColors());
        var vm = CreateViewModel(out var settingsFile);
        var prevLang = AppLanguage.Current;
        Window? window = null;
        try
        {
            vm.SettingsVM.SelectedSpectrumStyle = "wave";
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.WinterId;
            vm.SettingsVM.SelectedSpectrumStyle = SettingsViewModel.OffSpectrumStyle;

            var settingsView = new SettingsView { DataContext = vm.SettingsVM };
            window = new Window { Content = settingsView, Width = 740, Height = 640, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 连续切换中英文触发 RebuildLocalizedOptionLists 重建 ComboBox 数据源，
            // 不得因 ComboBox 瞬时回写 null 退出冬日圣诞或覆写频谱双槽位
            vm.SettingsVM.SelectedLanguage = "en";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(AccentPalettes.WinterId, vm.SettingsVM.SelectedAccentPalette);
            Assert.Equal(SettingsViewModel.OffSpectrumStyle, vm.SettingsVM.SelectedSpectrumStyle);
            Assert.True(vm.IsWinterTheme);

            vm.SettingsVM.SelectedLanguage = "zh";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(AccentPalettes.WinterId, vm.SettingsVM.SelectedAccentPalette);
            Assert.Equal(SettingsViewModel.OffSpectrumStyle, vm.SettingsVM.SelectedSpectrumStyle);

            // 切回薄荷绿仍能准确还原常规槽位 wave，再切冬日仍保留 off
            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.MintId;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("wave", vm.SettingsVM.SelectedSpectrumStyle);

            vm.SettingsVM.SelectedAccentPalette = AccentPalettes.WinterId;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(SettingsViewModel.OffSpectrumStyle, vm.SettingsVM.SelectedSpectrumStyle);
        }
        finally
        {
            AppLanguage.Apply(prevLang);
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            vm.Dispose();
            AccentPalettes.Apply(app, AccentPalettes.MintId);
            CleanupTempDir(settingsFile);
        }
    }
}
