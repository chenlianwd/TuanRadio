using System;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading.Tasks;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 右上音量滑条（与底部边缝光带同款极简微光语汇）回归锚定：
// - 静止态：垂直居中 2px 细光带（左段柔和强调色微光、右段淡底槽），隐藏 3×10 调谐针，
//   右侧百分比文本常显兜底；
// - 激活态（仅悬停 VolumeArea / 拖拽 / 键盘获焦，资料库按钮与整 deck 在触发簇外）：
//   150ms 平滑增厚至 4px 并提亮，同款 3×10 竖条调谐针与横条严格垂直居中对齐；
// - 点击轨道任意位置直达目标音量、按住停顿不漂移、拖拽纵偏不中途收起、切简洁模式安全复位。
public class PlayerDeckVolumeSliderRevealTests
{
    private sealed class Fixture : IDisposable
    {
        public MainWindowViewModel Vm = null!;
        public Window Window = null!;
        public FluentTheme Theme = null!;
        public PlayerDeck Deck = null!;
        public Border DeckRoot = null!;
        public StackPanel VolumeArea = null!;
        public Slider VolumeSlider = null!;
        public Border VolumeRestTrack = null!;
        public Border VolumeFillTrack = null!;
        public Thumb VolumeThumb = null!;
        public Border VolumeNeedle = null!;
        public Slider ProgressSlider = null!;
        public TextBlock VolumePercentText = null!;
        public Button LibraryButton = null!;
        public TextBlock VolLabel = null!;
        private IScheduler? _originalScheduler;

        public static Fixture Build(float initialVolume = 0.8f)
        {
            var f = new Fixture
            {
                _originalScheduler = RxApp.MainThreadScheduler,
                Vm = ChatAreaMicButtonTests.CreateViewModel(),
                Theme = new FluentTheme(),
            };
            RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
            Avalonia.Application.Current!.Styles.Add(f.Theme);
            try
            {
                f.Vm.PlayerVM.Volume = initialVolume;
                f.Window = new MainWindow
                {
                    DataContext = f.Vm,
                    Width = 943,
                    Height = 893,
                    RequestedThemeVariant = ThemeVariant.Dark,
                    IsExplicitExit = true
                };
                f.Window.Resources.MergedDictionaries.Add((ResourceDictionary)AvaloniaXamlLoader.Load(
                    new Uri("avares://AIRadio/Themes/Colors.axaml")));
                f.Window.Show();
                Dispatcher.UIThread.RunJobs();

                f.Deck = f.Window.FindDescendantOfType<PlayerDeck>()
                    ?? throw new InvalidOperationException("PlayerDeck not found");
                f.DeckRoot = f.Deck.FindControl<Border>("DeckRoot")
                    ?? throw new InvalidOperationException("DeckRoot not found");
                f.VolumeArea = f.Deck.FindControl<StackPanel>("VolumeArea")
                    ?? throw new InvalidOperationException("VolumeArea not found");
                f.VolumeSlider = f.Deck.FindControl<Slider>("VolumeSlider")
                    ?? throw new InvalidOperationException("VolumeSlider not found");
                f.VolumeRestTrack = f.VolumeSlider.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_VolumeRestTrack")
                    ?? throw new InvalidOperationException("PART_VolumeRestTrack not found");
                f.VolumeFillTrack = f.VolumeSlider.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_VolumeFillTrack")
                    ?? throw new InvalidOperationException("PART_VolumeFillTrack not found");
                f.VolumeThumb = f.VolumeSlider.GetVisualDescendants().OfType<Thumb>()
                    .FirstOrDefault(t => t.Name == "PART_VolumeThumb")
                    ?? throw new InvalidOperationException("PART_VolumeThumb not found");
                f.VolumeNeedle = f.VolumeThumb.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_VolumeNeedle")
                    ?? throw new InvalidOperationException("PART_VolumeNeedle not found");
                f.ProgressSlider = f.Deck.FindControl<Slider>("ProgressSlider")
                    ?? throw new InvalidOperationException("ProgressSlider not found");
                f.VolumePercentText = f.Deck.FindControl<TextBlock>("VolumePercentText")
                    ?? throw new InvalidOperationException("VolumePercentText not found");
                f.LibraryButton = f.Deck.FindControl<Button>("LibraryButton")
                    ?? throw new InvalidOperationException("LibraryButton not found");
                f.VolLabel = f.VolumeArea.Children
                    .OfType<TextBlock>().FirstOrDefault(t => t.Text == "VOL")
                    ?? throw new InvalidOperationException("VOL label not found in VolumeArea");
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
            Avalonia.Application.Current!.Styles.Remove(Theme);
            Vm.Dispose();
            if (_originalScheduler is not null) RxApp.MainThreadScheduler = _originalScheduler;
        }
    }

    private static async Task Settle()
    {
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task VolumeSlider_SharesAccentColorAndSymmetricNeedle_WithProgressScrubber()
    {
        using var f = Fixture.Build();
        await Settle();

        var progressFill = Assert.IsAssignableFrom<ISolidColorBrush>(f.ProgressSlider.Foreground);
        var volumeFill = Assert.IsAssignableFrom<ISolidColorBrush>(f.VolumeSlider.Foreground);
        var needleBrush = Assert.IsAssignableFrom<ISolidColorBrush>(f.VolumeNeedle.Background);
        // 两滑条填充与调谐针统一绑定 AccentGreen，色板切换零错配
        Assert.Equal(progressFill.Color, volumeFill.Color);
        Assert.Equal(volumeFill.Color, needleBrush.Color);

        // 与底边进度条同款 3×10 圆角 1.5 调谐针
        Assert.Equal(3, f.VolumeNeedle.Width);
        Assert.Equal(10, f.VolumeNeedle.Height);
        Assert.Equal(new CornerRadius(1.5), f.VolumeNeedle.CornerRadius);

        // 悬停显影后验证调谐针与 4px 轨道严格垂直居中对齐
        var volumePoint = f.VolumeSlider.TranslatePoint(
            new Point(f.VolumeSlider.Bounds.Width / 2, f.VolumeSlider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(volumePoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();

        var needleCenterY = f.VolumeNeedle.TranslatePoint(
            new Point(0, f.VolumeNeedle.Bounds.Height / 2), f.VolumeSlider)!.Value.Y;
        var restCenterY = f.VolumeRestTrack.TranslatePoint(
            new Point(0, f.VolumeRestTrack.Bounds.Height / 2), f.VolumeSlider)!.Value.Y;
        var fillCenterY = f.VolumeFillTrack.TranslatePoint(
            new Point(0, f.VolumeFillTrack.Bounds.Height / 2), f.VolumeSlider)!.Value.Y;
        Assert.True(Math.Abs(needleCenterY - restCenterY) < 0.5,
            $"volume needle center Y {needleCenterY:F2} != rest track center Y {restCenterY:F2}");
        Assert.True(Math.Abs(needleCenterY - fillCenterY) < 0.5,
            $"volume needle center Y {needleCenterY:F2} != fill track center Y {fillCenterY:F2}");
    }

    [AvaloniaFact]
    public async Task Volume_QuietAtRest_PercentTextStaysVisible()
    {
        using var f = Fixture.Build();
        await Settle();

        // 静止态：2px 极细光带、柔和半透明已填充段、隐藏调谐针、百分比常显兜底
        Assert.DoesNotContain("volume-active", f.VolumeArea.Classes);
        Assert.Equal(2.0, f.VolumeRestTrack.Height, precision: 1);
        Assert.Equal(2.0, f.VolumeFillTrack.Height, precision: 1);
        Assert.True(f.VolumeFillTrack.Opacity is > 0.4 and < 0.8,
            $"rest volume fill opacity {f.VolumeFillTrack.Opacity} expected subtle glow");
        Assert.True(f.VolumeThumb.Opacity < 0.05,
            $"volume needle visible at rest: {f.VolumeThumb.Opacity}");
        Assert.True(f.VolumePercentText.Opacity > 0.95,
            $"percent text must stay visible: {f.VolumePercentText.Opacity}");
    }

    [AvaloniaFact]
    public async Task Volume_RevealsOnVolumeAreaHover_Only_AndRetreats()
    {
        using var f = Fixture.Build();
        await Settle();

        // 悬停底边进度热区：进度边缝光带激活，音量条保持安静（局部化触发不串扰）
        var deckPoint = f.Deck.TranslatePoint(
            new Point(f.Deck.Bounds.Width / 2, f.Deck.Bounds.Height - 6), f.Window)!.Value;
        f.Window.MouseMove(deckPoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();
        Assert.Contains("scrubber-active", f.DeckRoot.Classes);
        Assert.DoesNotContain("volume-active", f.VolumeArea.Classes);
        Assert.True(f.VolumeThumb.Opacity < 0.05, "volume needle revealed by edge scrubber hover");

        // 悬停资料库按钮（位于 VolumeArea 触发簇外）→ 音量条仍保持安静
        var libraryPoint = f.LibraryButton.TranslatePoint(
            new Point(f.LibraryButton.Bounds.Width / 2, f.LibraryButton.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(libraryPoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();
        Assert.DoesNotContain("volume-active", f.VolumeArea.Classes);
        Assert.True(f.VolumeThumb.Opacity < 0.05, "volume needle revealed by library button hover");

        // 悬停音量滑条本体（VolumeArea 内）→ 增厚至 4px、提亮并淡入调谐针
        var volumePoint = f.VolumeSlider.TranslatePoint(
            new Point(f.VolumeSlider.Bounds.Width / 2, f.VolumeSlider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(volumePoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();
        Assert.Contains("volume-active", f.VolumeArea.Classes);
        Assert.Equal(4.0, f.VolumeRestTrack.Height, precision: 1);
        Assert.Equal(4.0, f.VolumeFillTrack.Height, precision: 1);
        Assert.True(f.VolumeFillTrack.Opacity > 0.95, $"volume fill not brightened: {f.VolumeFillTrack.Opacity}");
        Assert.True(f.VolumeThumb.Opacity > 0.95, $"volume needle not revealed: {f.VolumeThumb.Opacity}");

        // 悬停划到 VOL 文本（靠 VolumeArea 透明底接住）→ 保持显影不闪烁
        var volPoint = f.VolLabel.TranslatePoint(
            new Point(f.VolLabel.Bounds.Width / 2, f.VolLabel.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(volPoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();
        Assert.Contains("volume-active", f.VolumeArea.Classes);
        Assert.True(f.VolumeThumb.Opacity > 0.95, "volume retreated over VOL label");

        // 指针离开 → 回落 2px 安静细线并隐藏调谐针
        f.Window.MouseMove(new Point(40, 40));
        Dispatcher.UIThread.RunJobs();
        await Settle();
        Assert.DoesNotContain("volume-active", f.VolumeArea.Classes);
        Assert.Equal(2.0, f.VolumeRestTrack.Height, precision: 1);
        Assert.Equal(2.0, f.VolumeFillTrack.Height, precision: 1);
        Assert.True(f.VolumeThumb.Opacity < 0.05, $"volume needle stayed visible after leave: {f.VolumeThumb.Opacity}");
    }

    [AvaloniaFact]
    public async Task Volume_RevealsOnSliderFocus()
    {
        using var f = Fixture.Build();
        await Settle();

        Assert.True(f.VolumeSlider.Focus(), "VolumeSlider not focusable");
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.Contains("volume-active", f.VolumeArea.Classes);
        Assert.Equal(4.0, f.VolumeFillTrack.Height, precision: 1);
        Assert.True(f.VolumeFillTrack.Opacity > 0.95, $"volume fill not revealed on focus: {f.VolumeFillTrack.Opacity}");
        Assert.True(f.VolumeThumb.Opacity > 0.95, $"volume needle not revealed on focus: {f.VolumeThumb.Opacity}");
    }

    [AvaloniaFact]
    public async Task Volume_ClickHoldAndDrag_UpdatesVolumeDirectlyWithoutDrift()
    {
        using var f = Fixture.Build(initialVolume: 0.8f);
        await Settle();

        // 点按 25% 位置并停顿 400ms：音量直达 ~0.25 且不因定时连发漂移
        var quarterPoint = f.VolumeSlider.TranslatePoint(
            new Point(f.VolumeSlider.Bounds.Width * 0.25, f.VolumeSlider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(quarterPoint);
        f.Window.MouseDown(quarterPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        var pressedVol = f.Vm.PlayerVM.Volume;
        Assert.InRange(pressedVol, 0.20f, 0.30f);

        await Task.Delay(400);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(pressedVol, f.Vm.PlayerVM.Volume, precision: 3);

        // 纵向偏离音量区拖至 60%：保持激活并实时更新音量
        var dragPoint = f.VolumeSlider.TranslatePoint(
            new Point(f.VolumeSlider.Bounds.Width * 0.60, 26), f.Window)!.Value;
        f.Window.MouseMove(dragPoint);
        Dispatcher.UIThread.RunJobs();

        Assert.Contains("volume-active", f.VolumeArea.Classes);
        Assert.InRange(f.Vm.PlayerVM.Volume, 0.55f, 0.65f);

        f.Window.MouseUp(dragPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.InRange(f.Vm.PlayerVM.Volume, 0.55f, 0.65f);
    }

    [AvaloniaFact]
    public async Task Volume_EnteringCompactMode_ResetsActiveAndCancelsDrag()
    {
        using var f = Fixture.Build(initialVolume: 0.8f);
        await Settle();

        var midPoint = f.VolumeSlider.TranslatePoint(
            new Point(f.VolumeSlider.Bounds.Width * 0.5, f.VolumeSlider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(midPoint);
        f.Window.MouseDown(midPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("volume-active", f.VolumeArea.Classes);

        f.Vm.IsCompactMode = true;
        Dispatcher.UIThread.RunJobs();

        Assert.DoesNotContain("volume-active", f.VolumeArea.Classes);
    }

    [AvaloniaFact]
    public async Task Volume_AtZeroAndFull_FillsTrackEdgeToEdgeWithNoTrailingGap()
    {
        using var f = Fixture.Build(initialVolume: 1.0f);
        await Settle();

        // 100% 满音量静止态：已填充亮条必须铺满全宽（无 3px 灰尾巴）
        Assert.True(f.VolumeFillTrack.Bounds.Width >= f.VolumeRestTrack.Bounds.Width - 0.5,
            $"100% volume fill width {f.VolumeFillTrack.Bounds.Width:F1} < rest track {f.VolumeRestTrack.Bounds.Width:F1}");

        // 0% 静音态：已填充亮条宽度归零，零亮色残留
        f.Vm.PlayerVM.Volume = 0.0f;
        Dispatcher.UIThread.RunJobs();
        Assert.True(f.VolumeFillTrack.Bounds.Width <= 0.5,
            $"0% volume fill width {f.VolumeFillTrack.Bounds.Width:F1} expected 0");
    }
}
