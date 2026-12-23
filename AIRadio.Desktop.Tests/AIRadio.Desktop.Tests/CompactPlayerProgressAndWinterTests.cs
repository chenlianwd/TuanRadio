using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;
using ReactiveUI;
using Xunit;
using Track = AIRadio.Desktop.Models.Track;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 简洁模式进度条/音量条微光细轨与冬日圣诞紧凑卡回归锚定：
/// 1. 进度条与音量弹层滑条均告别 Fluent 大圆点滑块，统一采用 2px→4px 微光细轨 + 悬停现 3×10 居中调谐针；
/// 2. 进度条支持点击直达、拖拽预览与释放 Seek、直播/无总时长锁定箭头光标不显针、切歌自动取消进行中拖拽；
/// 3. 冬日主题简洁卡展示状态雪花徽标、卡片顶沿薄雪檐/迷你灯串/底层飘雪与进度前沿微光星尘，
///    且严格满足非简洁态/关闭动效/切回常规主题 0 定时器耗电与零点击干扰。
/// </summary>
public class CompactPlayerProgressAndWinterTests
{
    private sealed class Fixture : IDisposable
    {
        public MainWindowViewModel Vm = null!;
        public Mock<IAudioService> Audio = null!;
        public Subject<Track?> TrackChanged = null!;
        public List<TimeSpan> SeekCalls = new();
        public Window Window = null!;
        public FluentTheme Theme = null!;
        public CompactPlayer Compact = null!;
        public Border CardBorder = null!;
        public Grid ProgressHost = null!;
        public Slider ProgressSlider = null!;
        public Border ProgressRestTrack = null!;
        public Border ProgressFillTrack = null!;
        public Thumb ProgressThumb = null!;
        public Border ProgressNeedle = null!;
        public ToggleButton VolumeButton = null!;
        public Popup VolumePopup = null!;
        public Border VolumePopupContent = null!;
        public Slider VolumeSlider = null!;
        public CompactWinterBackdropOverlay WinterBackdrop = null!;
        public CompactWinterProgressSparkOverlay WinterProgressSpark = null!;
        public Border StatusDot = null!;
        public Avalonia.Controls.Shapes.Path WinterStatusSnowflake = null!;
        private ResourceDictionary? _colorsDict;
        private IScheduler? _originalScheduler;

        public static Fixture Build(
            double totalSeconds = 240,
            double currentSeconds = 60,
            bool isLive = false,
            bool isWinter = false,
            ThemeVariant? themeVariant = null)
        {
            var f = new Fixture
            {
                _originalScheduler = RxApp.MainThreadScheduler,
                TrackChanged = new Subject<Track?>(),
                Theme = new FluentTheme(),
            };
            f.Vm = ChatAreaMicButtonTests.CreateViewModel(out var audio);
            f.Audio = audio;
            f.Audio.Setup(x => x.TrackChanged).Returns(f.TrackChanged);
            f.Audio.Setup(x => x.Seek(It.IsAny<TimeSpan>()))
                .Callback<TimeSpan>(ts => f.SeekCalls.Add(ts));

            RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
            var app = Application.Current!;
            app.Styles.Add(f.Theme);
            f._colorsDict = (ResourceDictionary)AvaloniaXamlLoader.Load(
                new Uri("avares://AIRadio/Themes/Colors.axaml"));
            app.Resources.MergedDictionaries.Add(f._colorsDict);
            try
            {
                f.Vm.SettingsVM.SelectedAccentPalette = isWinter ? AccentPalettes.WinterId : AccentPalettes.MintId;
                f.Vm.IsCompactMode = true;
                f.Vm.PlayerVM.IsLiveStream = isLive;
                f.Vm.PlayerVM.TotalSeconds = isLive ? 0 : totalSeconds;
                f.Vm.PlayerVM.CurrentSeconds = isLive ? 0 : currentSeconds;
                f.Vm.PlayerVM.Volume = 0.6f;

                f.Window = new MainWindow
                {
                    DataContext = f.Vm,
                    Width = 384,
                    Height = 100,
                    RequestedThemeVariant = themeVariant ?? ThemeVariant.Dark,
                    IsExplicitExit = true,
                };
                f.Window.Show();
                Dispatcher.UIThread.RunJobs();

                f.Compact = f.Window.FindDescendantOfType<CompactPlayer>()
                    ?? throw new InvalidOperationException("CompactPlayer not found");
                f.CardBorder = f.Compact.FindControl<Border>("CompactCardBorder")
                    ?? throw new InvalidOperationException("CompactCardBorder not found");
                f.ProgressHost = f.Compact.FindControl<Grid>("CompactProgressHost")
                    ?? throw new InvalidOperationException("CompactProgressHost not found");
                f.ProgressSlider = f.Compact.FindControl<Slider>("CompactProgressSlider")
                    ?? throw new InvalidOperationException("CompactProgressSlider not found");
                f.ProgressRestTrack = f.ProgressSlider.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_CompactProgressRestTrack")
                    ?? throw new InvalidOperationException("PART_CompactProgressRestTrack not found");
                f.ProgressFillTrack = f.ProgressSlider.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_CompactProgressFillTrack")
                    ?? throw new InvalidOperationException("PART_CompactProgressFillTrack not found");
                f.ProgressThumb = f.ProgressSlider.GetVisualDescendants().OfType<Thumb>()
                    .FirstOrDefault(t => t.Name == "PART_CompactProgressThumb")
                    ?? throw new InvalidOperationException("PART_CompactProgressThumb not found");
                f.ProgressNeedle = f.ProgressThumb.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_CompactProgressNeedle")
                    ?? throw new InvalidOperationException("PART_CompactProgressNeedle not found");
                f.VolumeButton = f.Compact.FindControl<ToggleButton>("CompactVolumeButton")
                    ?? throw new InvalidOperationException("CompactVolumeButton not found");
                f.VolumePopup = f.Compact.FindControl<Popup>("CompactVolumePopup")
                    ?? throw new InvalidOperationException("CompactVolumePopup not found");
                f.VolumePopupContent = f.Compact.FindControl<Border>("CompactVolumePopupContent")
                    ?? throw new InvalidOperationException("CompactVolumePopupContent not found");
                f.VolumeSlider = f.Compact.FindControl<Slider>("CompactVolumeSlider")
                    ?? throw new InvalidOperationException("CompactVolumeSlider not found");
                f.WinterBackdrop = f.Compact.FindControl<CompactWinterBackdropOverlay>("CompactWinterBackdrop")
                    ?? throw new InvalidOperationException("CompactWinterBackdrop not found");
                f.WinterProgressSpark = f.Compact.FindControl<CompactWinterProgressSparkOverlay>("CompactWinterProgressSpark")
                    ?? throw new InvalidOperationException("CompactWinterProgressSpark not found");
                f.StatusDot = f.Compact.FindControl<Border>("CompactStatusDot")
                    ?? throw new InvalidOperationException("CompactStatusDot not found");
                f.WinterStatusSnowflake = f.Compact.FindControl<Avalonia.Controls.Shapes.Path>("CompactWinterStatusSnowflake")
                    ?? throw new InvalidOperationException("CompactWinterStatusSnowflake not found");
                return f;
            }
            catch
            {
                f.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Window?.Close();
            var app = Application.Current!;
            AccentPalettes.Apply(app, AccentPalettes.MintId);
            if (_colorsDict is not null)
                app.Resources.MergedDictionaries.Remove(_colorsDict);
            app.Styles.Remove(Theme);
            Vm.Dispose();
            if (_originalScheduler is not null)
                RxApp.MainThreadScheduler = _originalScheduler;
        }
    }

    private static async Task Settle()
    {
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task CompactProgress_UsesSleekMicroGlowNeedle_AndRevealsOnHoverOnly()
    {
        using var f = Fixture.Build(totalSeconds: 240, currentSeconds: 60);
        await Settle();

        // 1. 静止态：2px 细轨、隐藏调谐针、无 Fluent 大圆点（Thumb 宽 0 + 3×10 竖针）
        Assert.Equal("Hand", f.ProgressSlider.Cursor?.ToString());
        Assert.Equal(2.0, f.ProgressRestTrack.Height, precision: 1);
        Assert.Equal(2.0, f.ProgressFillTrack.Height, precision: 1);
        Assert.Equal(0.0, f.ProgressThumb.Width, precision: 1);
        Assert.True(f.ProgressThumb.Opacity < 0.05, $"needle should hide at rest: {f.ProgressThumb.Opacity}");
        Assert.Equal(3.0, f.ProgressNeedle.Width, precision: 1);
        Assert.Equal(10.0, f.ProgressNeedle.Height, precision: 1);
        Assert.Equal(new CornerRadius(1.5), f.ProgressNeedle.CornerRadius);

        var fillColor = Assert.IsAssignableFrom<ISolidColorBrush>(f.ProgressSlider.Foreground).Color;
        var needleColor = Assert.IsAssignableFrom<ISolidColorBrush>(f.ProgressNeedle.Background).Color;
        Assert.Equal(fillColor, needleColor);

        // 2. 悬停进度条：增厚至 4px 并淡入垂直居中的 3×10 调谐针
        var center = f.ProgressSlider.TranslatePoint(
            new Point(f.ProgressSlider.Bounds.Width / 2, f.ProgressSlider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(center);
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.Contains("scrubber-active", f.ProgressHost.Classes);
        Assert.Equal(4.0, f.ProgressRestTrack.Height, precision: 1);
        Assert.Equal(4.0, f.ProgressFillTrack.Height, precision: 1);
        Assert.True(f.ProgressThumb.Opacity > 0.95, $"needle should reveal on hover: {f.ProgressThumb.Opacity}");

        var needleCenterY = f.ProgressNeedle.TranslatePoint(
            new Point(0, f.ProgressNeedle.Bounds.Height / 2), f.ProgressSlider)!.Value.Y;
        var restCenterY = f.ProgressRestTrack.TranslatePoint(
            new Point(0, f.ProgressRestTrack.Bounds.Height / 2), f.ProgressSlider)!.Value.Y;
        Assert.True(Math.Abs(needleCenterY - restCenterY) < 0.5,
            $"needle center Y={needleCenterY:F2} vs rest track Y={restCenterY:F2}");

        // 3. 移开指针：平滑收敛回 2px 并隐藏调谐针
        f.Window.MouseMove(new Point(8, 8));
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.DoesNotContain("scrubber-active", f.ProgressHost.Classes);
        Assert.Equal(2.0, f.ProgressRestTrack.Height, precision: 1);
        Assert.Equal(2.0, f.ProgressFillTrack.Height, precision: 1);
        Assert.True(f.ProgressThumb.Opacity < 0.05);
    }

    [AvaloniaFact]
    public void CompactProgress_ClickAndDragSeeksDirectly_AndCancelsOnTrackChange()
    {
        using var f = Fixture.Build(totalSeconds: 200, currentSeconds: 20);

        var leftQuarter = f.ProgressSlider.TranslatePoint(
            new Point(f.ProgressSlider.Bounds.Width * 0.25, f.ProgressSlider.Bounds.Height / 2), f.Window)!.Value;
        var threeQuarter = f.ProgressSlider.TranslatePoint(
            new Point(f.ProgressSlider.Bounds.Width * 0.75, f.ProgressSlider.Bounds.Height / 2), f.Window)!.Value;

        // 点按 25% → 拖至 75% → 松开提交 Seek(150s)
        f.Window.MouseMove(leftQuarter);
        f.Window.MouseDown(leftQuarter, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.InRange(f.ProgressSlider.Value, 45, 55);

        f.Window.MouseMove(threeQuarter);
        Dispatcher.UIThread.RunJobs();
        Assert.InRange(f.ProgressSlider.Value, 145, 155);

        f.Window.MouseUp(threeQuarter, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(f.SeekCalls);
        Assert.InRange(f.SeekCalls[0].TotalSeconds, 145, 155);

        // 拖拽中途切歌：自动取消拖拽，松手不得向新曲误发 Seek
        f.SeekCalls.Clear();
        f.Window.MouseDown(leftQuarter, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        f.TrackChanged.OnNext(new Track { Title = "Next", Artist = "Artist", SourceId = "src:2" });
        Dispatcher.UIThread.RunJobs();
        f.Window.MouseUp(leftQuarter, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(f.SeekCalls);
    }

    [AvaloniaFact]
    public async Task CompactProgress_LiveStream_HidesNeedleAndBlocksDrag()
    {
        using var f = Fixture.Build(totalSeconds: 0, currentSeconds: 0, isLive: true);
        await Settle();

        Assert.Contains("scrubber-live", f.ProgressHost.Classes);
        Assert.Equal("Arrow", f.ProgressSlider.Cursor?.ToString());

        var center = f.ProgressSlider.TranslatePoint(
            new Point(f.ProgressSlider.Bounds.Width / 2, f.ProgressSlider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(center);
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.True(f.ProgressThumb.Opacity < 0.05, "live stream must keep needle hidden even on hover");

        f.Window.MouseDown(center, MouseButton.Left);
        f.Window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(f.SeekCalls);
    }

    [AvaloniaFact]
    public async Task CompactVolumePopupSlider_UsesSleekMicroGlowNeedle_AndSupportsDirectClickDrag()
    {
        using var f = Fixture.Build();
        await Settle();

        // 打开音量弹层
        var btnCenter = f.VolumeButton.TranslatePoint(
            new Point(f.VolumeButton.Bounds.Width / 2, f.VolumeButton.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseDown(btnCenter, MouseButton.Left);
        f.Window.MouseUp(btnCenter, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.VolumePopup.IsOpen);

        var restTrack = f.VolumeSlider.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "PART_CompactVolumeRestTrack")
            ?? throw new InvalidOperationException("PART_CompactVolumeRestTrack not found");
        var fillTrack = f.VolumeSlider.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "PART_CompactVolumeFillTrack")
            ?? throw new InvalidOperationException("PART_CompactVolumeFillTrack not found");
        var thumb = f.VolumeSlider.GetVisualDescendants().OfType<Thumb>()
            .FirstOrDefault(t => t.Name == "PART_CompactVolumeThumb")
            ?? throw new InvalidOperationException("PART_CompactVolumeThumb not found");
        var needle = thumb.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "PART_CompactVolumeNeedle")
            ?? throw new InvalidOperationException("PART_CompactVolumeNeedle not found");

        Assert.Equal(2.0, restTrack.Height, precision: 1);
        Assert.Equal(2.0, fillTrack.Height, precision: 1);
        Assert.Equal(3.0, needle.Width, precision: 1);
        Assert.Equal(10.0, needle.Height, precision: 1);
        Assert.True(thumb.Opacity < 0.05);

        // 悬停弹层内滑条：显针增厚至 4px
        var sliderTarget = f.VolumeSlider.TranslatePoint(
            new Point(f.VolumeSlider.Bounds.Width * 0.25, f.VolumeSlider.Bounds.Height / 2), f.Window);
        Assert.NotNull(sliderTarget);
        f.Window.MouseMove(sliderTarget.Value);
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.Contains("volume-active", f.VolumePopupContent.Classes);
        Assert.Equal(4.0, restTrack.Height, precision: 1);
        Assert.Equal(4.0, fillTrack.Height, precision: 1);
        Assert.True(thumb.Opacity > 0.95);

        // 点击 25% 位置直达目标音量
        f.Window.MouseDown(sliderTarget.Value, MouseButton.Left);
        f.Window.MouseUp(sliderTarget.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.InRange(f.Vm.PlayerVM.Volume, 0.20f, 0.30f);

        // 关闭弹层复位激活态
        f.VolumeButton.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain("volume-active", f.VolumePopupContent.Classes);
    }

    [AvaloniaFact]
    public void CompactWinterDesign_ShowsFestiveVisuals_SuspendsWhenInactive_AndRestoresClassicTheme()
    {
        using var f = Fixture.Build(totalSeconds: 180, currentSeconds: 90, isWinter: true);
        f.Vm.PlayerVM.IsPlaying = true;
        Dispatcher.UIThread.RunJobs();

        // 1. 冬日态外观与零点击干扰契约
        Assert.Contains("winter", f.CardBorder.Classes);
        Assert.False(f.StatusDot.IsVisible);
        Assert.True(f.WinterStatusSnowflake.IsVisible);
        Assert.NotNull(f.WinterStatusSnowflake.Stroke);
        Assert.True(f.WinterBackdrop.IsVisible);
        Assert.True(f.WinterProgressSpark.IsVisible);
        Assert.False(f.WinterBackdrop.IsHitTestVisible);
        Assert.False(f.WinterProgressSpark.IsHitTestVisible);

        // 打开音量弹层后，弹层外框同样继承冬日主题边框类
        f.VolumeButton.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("winter", f.VolumePopupContent.Classes);
        f.VolumeButton.IsChecked = false;
        Dispatcher.UIThread.RunJobs();

        // 2. 简洁模式活跃且开动效+播放中：两叠层定时器正常运转
        Assert.False(f.WinterBackdrop.IsAnimationSuspended);
        Assert.False(f.WinterProgressSpark.IsAnimationSuspended);
        Assert.True(f.WinterBackdrop.IsTimerRunning);
        Assert.True(f.WinterProgressSpark.IsTimerRunning,
            $"Spark timer off: vis={f.WinterProgressSpark.IsVisible}, seekable={f.WinterProgressSpark.IsTrackSeekable}, playing={f.WinterProgressSpark.IsPlaying}, motion={f.WinterProgressSpark.IsMotionEnabled}, susp={f.WinterProgressSpark.IsAnimationSuspended}");
        Assert.Equal(0.5, f.WinterProgressSpark.Progress, precision: 2);

        // 步进粒子与星尘逻辑无异常
        f.WinterBackdrop.StepFrame(0.04, 372, 88);
        f.WinterProgressSpark.StepFrame(0.20, 100, 22);
        Assert.True(f.WinterProgressSpark.ActiveSparkCount > 0);

        // 3. 悬停进度条时星尘叠层感知激活态（静止星芒让位给 3×10 调谐针）
        var progressCenter = f.ProgressSlider.TranslatePoint(
            new Point(f.ProgressSlider.Bounds.Width / 2, f.ProgressSlider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(progressCenter);
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.WinterProgressSpark.IsScrubberActive);

        // 4. 关闭背景动效：立即停帧（0 CPU）并清掉飘雪与星尘
        f.Vm.SettingsVM.EnableStarfield = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(f.WinterBackdrop.IsTimerRunning);
        Assert.False(f.WinterProgressSpark.IsTimerRunning);
        Assert.Equal(0, f.WinterBackdrop.ActiveFlakeCount);
        Assert.Equal(0, f.WinterProgressSpark.ActiveSparkCount);

        // 恢复动效后重启定时器
        f.Vm.SettingsVM.EnableStarfield = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.WinterBackdrop.IsTimerRunning);
        Assert.True(f.WinterProgressSpark.IsTimerRunning);

        // 4b. 窗口最小化时立即挂起停帧，还原后恢复
        f.Window.WindowState = WindowState.Minimized;
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.WinterBackdrop.IsAnimationSuspended);
        Assert.True(f.WinterProgressSpark.IsAnimationSuspended);
        Assert.False(f.WinterBackdrop.IsTimerRunning);
        Assert.False(f.WinterProgressSpark.IsTimerRunning);

        f.Window.WindowState = WindowState.Normal;
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.WinterBackdrop.IsTimerRunning);
        Assert.True(f.WinterProgressSpark.IsTimerRunning);

        // 5. 切回标准模式：立即挂起并停帧，防止隐藏态耗电
        f.Vm.IsCompactMode = false;
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.WinterBackdrop.IsAnimationSuspended);
        Assert.True(f.WinterProgressSpark.IsAnimationSuspended);
        Assert.False(f.WinterBackdrop.IsTimerRunning);
        Assert.False(f.WinterProgressSpark.IsTimerRunning);

        // 切回简洁模式：对称恢复
        f.Vm.IsCompactMode = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.WinterBackdrop.IsTimerRunning);
        Assert.True(f.WinterProgressSpark.IsTimerRunning);

        // 6. 切回常规薄荷主题：冬日视觉隐藏，恢复原状态圆点，定时器全部停止
        f.Vm.SettingsVM.SelectedAccentPalette = AccentPalettes.MintId;
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain("winter", f.CardBorder.Classes);
        Assert.True(f.StatusDot.IsVisible);
        Assert.False(f.WinterStatusSnowflake.IsVisible);
        Assert.False(f.WinterBackdrop.IsVisible);
        Assert.False(f.WinterProgressSpark.IsVisible);
        Assert.False(f.WinterBackdrop.IsTimerRunning);
        Assert.False(f.WinterProgressSpark.IsTimerRunning);
    }

    [AvaloniaFact]
    public async Task CompactProgress_KeyboardFocusRevealsNeedle_AndArrowKeySeeks()
    {
        using var f = Fixture.Build(totalSeconds: 200, currentSeconds: 50);
        await Settle();

        Assert.True(f.ProgressThumb.Opacity < 0.05);
        f.ProgressSlider.Focus();
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.Contains("scrubber-active", f.ProgressHost.Classes);
        Assert.True(f.ProgressThumb.Opacity > 0.95);

        f.ProgressSlider.Value = 65;
        f.ProgressSlider.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyUpEvent,
            Key = Key.Right,
            KeyModifiers = KeyModifiers.None,
        });
        Dispatcher.UIThread.RunJobs();

        Assert.Single(f.SeekCalls);
        Assert.Equal(65, f.SeekCalls[0].TotalSeconds, precision: 1);
    }

    [AvaloniaFact]
    public void CompactWinterProgressSpark_ClipsBounds_AutoSleepsOnPause_AndIgnoresZeroReset()
    {
        var spark = new CompactWinterProgressSparkOverlay
        {
            Width = 100,
            Height = 22,
            IsTrackSeekable = true,
            IsMotionEnabled = true,
            Progress = 0.4,
            IsPlaying = true,
        };
        var window = new Window { Content = spark, Width = 140, Height = 40 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(spark.ClipToBounds);
            Assert.True(spark.IsTimerRunning);

            // 播放步进产生星尘
            for (var i = 0; i < 6; i++)
                spark.StepFrame(0.04, 100, 22);
            Assert.True(spark.ActiveSparkCount > 0);

            // 暂停后继续步进直至所有星尘自然消散：返回 false、无残留粒子并自动停帧
            spark.IsPlaying = false;
            var stillActive = true;
            for (var i = 0; i < 30 && stillActive; i++)
                stillActive = spark.StepFrame(0.04, 100, 22);
            Assert.False(stillActive);
            Assert.Equal(0, spark.ActiveSparkCount);
            Assert.False(spark.IsTimerRunning);

            // 暂停态悬停并切歌归零：不得在左边界外生成星尘或唤醒定时器
            spark.IsScrubberActive = true;
            spark.Progress = 0.0;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, spark.ActiveSparkCount);
            Assert.False(spark.IsTimerRunning);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void CompactWinterDesign_LightThemeVariant_RendersAndBindsCleanly()
    {
        using var f = Fixture.Build(totalSeconds: 120, currentSeconds: 45, isWinter: true, themeVariant: ThemeVariant.Light);
        f.Vm.PlayerVM.IsPlaying = true;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ThemeVariant.Light, f.WinterBackdrop.ActualThemeVariant);
        Assert.Equal(ThemeVariant.Light, f.WinterProgressSpark.ActualThemeVariant);
        Assert.True(f.WinterBackdrop.IsTimerRunning);
        Assert.True(f.WinterProgressSpark.IsTimerRunning);
    }
}
