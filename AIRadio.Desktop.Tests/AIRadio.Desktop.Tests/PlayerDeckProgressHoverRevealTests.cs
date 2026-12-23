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
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 底部边缝光带（Edge Scrubber）显影与交互锚定：
// 进度条寄生在控制舱最底沿（替代原底边框线），彻底移除独立控件行：
// - 静止态：通栏 2px 细光带（已播段柔和半透明、未播段融入边框），隐藏调谐针与时间文本；
// - 悬停底边 14px 热区（ProgressScrubberHost）/ 拖拽 / 获焦时，150ms 平滑增厚至 4px、
//   提亮并淡入调谐针（直播或无总时长时保持隐藏）与左右时间读数；
// - 悬停控制舱中部不误触发边缝光带展开，避免点播控键时底部晃眼；
// - 点击/拖拽轨道任意位置直达目标秒数并实时刷新左侧时间预览。
public class PlayerDeckProgressHoverRevealTests
{
    private sealed class Fixture : IDisposable
    {
        public MainWindowViewModel Vm = null!;
        public Mock<IAudioService> Audio = null!;
        public List<TimeSpan> SeekCalls = new();
        public Window Window = null!;
        public FluentTheme Theme = null!;
        public PlayerDeck Deck = null!;
        public Border DeckRoot = null!;
        public Grid ScrubberHost = null!;
        public Slider Slider = null!;
        public Border RestTrack = null!;
        public Border FillTrack = null!;
        public Thumb Thumb = null!;
        public TextBlock[] TimeTexts = null!;
        private IScheduler? _originalScheduler;

        public static Fixture Build(double totalSeconds = 240, double currentSeconds = 60, bool isLive = false)
        {
            var f = new Fixture
            {
                _originalScheduler = RxApp.MainThreadScheduler,
                Vm = ChatAreaMicButtonTests.CreateViewModel(out var audio),
                Audio = audio,
                Theme = new FluentTheme(),
            };
            f.Audio.Setup(x => x.Seek(It.IsAny<TimeSpan>()))
                .Callback<TimeSpan>(ts => f.SeekCalls.Add(ts));
            RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
            Avalonia.Application.Current!.Styles.Add(f.Theme);
            try
            {
                f.Vm.PlayerVM.IsLiveStream = isLive;
                f.Vm.PlayerVM.TotalSeconds = isLive ? 0 : totalSeconds;
                f.Vm.PlayerVM.CurrentSeconds = isLive ? 0 : currentSeconds;

                f.Window = new MainWindow { DataContext = f.Vm, Width = 943, Height = 893, IsExplicitExit = true };
                f.Window.Show();
                // headless 下布局要泵一次 dispatcher 才执行（不泵时 Bounds 为 0）
                Dispatcher.UIThread.RunJobs();
                f.Deck = f.Window.FindDescendantOfType<PlayerDeck>()
                    ?? throw new InvalidOperationException("PlayerDeck not found");
                f.DeckRoot = f.Deck.FindControl<Border>("DeckRoot")
                    ?? throw new InvalidOperationException("DeckRoot not found");
                f.ScrubberHost = f.Deck.FindControl<Grid>("ProgressScrubberHost")
                    ?? throw new InvalidOperationException("ProgressScrubberHost not found");
                f.Slider = f.Deck.FindControl<Slider>("ProgressSlider")
                    ?? throw new InvalidOperationException("ProgressSlider not found");
                f.RestTrack = f.Slider.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_RestTrack")
                    ?? throw new InvalidOperationException("PART_RestTrack not found");
                f.FillTrack = f.Slider.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Name == "PART_FillTrack")
                    ?? throw new InvalidOperationException("PART_FillTrack not found");
                f.Thumb = f.Slider.GetVisualDescendants().OfType<Thumb>()
                    .FirstOrDefault(t => t.Name == "PART_Thumb")
                    ?? throw new InvalidOperationException("PART_Thumb not found");
                f.TimeTexts = f.Deck.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.Classes.Contains("progressTimeText")).ToArray();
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

    // 过渡收敛等待：显/隐双向各 150ms 过渡，等 300ms 覆盖启动期首次应用与显隐切换
    private static async Task Settle()
    {
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Progress_QuietAtRest_AndRowNotClipped()
    {
        using var f = Fixture.Build();
        await Settle();

        // 静止态：1px 底轨严丝合缝对齐原底边框、2px 柔和半透明已播光带、调谐针与时间文本均隐身，
        // 可拖拽曲目呈 Hand 光标
        Assert.Equal("Hand", f.Slider.Cursor?.ToString());
        Assert.Equal(1.0, f.RestTrack.Height, precision: 1);
        Assert.Equal(2.0, f.FillTrack.Height, precision: 1);
        Assert.True(f.FillTrack.Opacity is > 0.35 and < 0.75,
            $"rest fill opacity {f.FillTrack.Opacity} expected subtle glow");
        Assert.True(f.Thumb.Opacity < 0.05,
            $"thumb visible at rest: {f.Thumb.Opacity} (needle must hide at rest)");
        Assert.Equal(2, f.TimeTexts.Length);
        Assert.All(f.TimeTexts, t => Assert.True(t.Opacity < 0.05,
            $"time text visible at rest: {t.Opacity}"));

        // 底部热区必须完整落在控制舱分配高度内
        var rowBottom = f.ScrubberHost.TranslatePoint(
            new Point(f.ScrubberHost.Bounds.Width, f.ScrubberHost.Bounds.Height), f.Deck);
        Assert.NotNull(rowBottom);
        Assert.True(rowBottom.Value.Y <= f.Deck.Bounds.Height + 0.5,
            $"scrubber bottom {rowBottom.Value.Y:F1} exceeds deck allocation {f.Deck.Bounds.Height:F1}");
    }

    [AvaloniaFact]
    public async Task Progress_RevealsOnEdgeHover_Only_AndRetreatsWhenPointerLeaves()
    {
        using var f = Fixture.Build();
        await Settle();

        // 悬停播放区中部（非底边热区）：边缝光带保持安静，避免点播控键时底部晃眼
        var middlePoint = f.Deck.TranslatePoint(
            new Point(f.Deck.Bounds.Width / 2, 24), f.Window)!.Value;
        f.Window.MouseMove(middlePoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();
        Assert.False(f.DeckRoot.Classes.Contains("scrubber-active"),
            "edge scrubber should stay quiet when hovering upper deck controls");
        Assert.True(f.Thumb.Opacity < 0.05, $"thumb revealed on upper deck hover: {f.Thumb.Opacity}");

        // 悬停底边 14px 边缝热区 → 增厚至 4px、提亮、调谐针与左右时间同步淡入
        var edgePoint = f.ScrubberHost.TranslatePoint(
            new Point(f.ScrubberHost.Bounds.Width / 2, f.ScrubberHost.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(edgePoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.True(f.DeckRoot.Classes.Contains("scrubber-active"), "scrubber-active not applied on edge hover");
        Assert.Equal(4.0, f.RestTrack.Height, precision: 1);
        Assert.Equal(4.0, f.FillTrack.Height, precision: 1);
        Assert.True(f.FillTrack.Opacity > 0.95, $"fill track not brightened: {f.FillTrack.Opacity}");
        Assert.True(f.Thumb.Opacity > 0.95, $"thumb not revealed: {f.Thumb.Opacity}");
        Assert.All(f.TimeTexts, t => Assert.True(t.Opacity > 0.95,
            $"time text not revealed: {t.Opacity}"));

        // 几何对称锚定：激活态 10px 调谐针与 4px 横条轨道必须严格垂直居中对齐
        var needle = f.Thumb.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "PART_ScrubberNeedle")
            ?? throw new InvalidOperationException("PART_ScrubberNeedle not found");
        var needleCenterY = needle.TranslatePoint(new Point(0, needle.Bounds.Height / 2), f.Slider)!.Value.Y;
        var restCenterY = f.RestTrack.TranslatePoint(new Point(0, f.RestTrack.Bounds.Height / 2), f.Slider)!.Value.Y;
        var fillCenterY = f.FillTrack.TranslatePoint(new Point(0, f.FillTrack.Bounds.Height / 2), f.Slider)!.Value.Y;
        Assert.True(Math.Abs(needleCenterY - restCenterY) < 0.5,
            $"needle center Y {needleCenterY:F2} != rest track center Y {restCenterY:F2}");
        Assert.True(Math.Abs(needleCenterY - fillCenterY) < 0.5,
            $"needle center Y {needleCenterY:F2} != fill track center Y {fillCenterY:F2}");

        // 指针离开 → 回落 1px 底轨 / 2px 安静光带，隐藏调谐针与时间
        f.Window.MouseMove(new Point(40, 40));
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.False(f.DeckRoot.Classes.Contains("scrubber-active"), "scrubber-active not cleared on leave");
        Assert.Equal(1.0, f.RestTrack.Height, precision: 1);
        Assert.Equal(2.0, f.FillTrack.Height, precision: 1);
        Assert.True(f.Thumb.Opacity < 0.05, $"thumb stayed visible after leave: {f.Thumb.Opacity}");
        Assert.All(f.TimeTexts, t => Assert.True(t.Opacity < 0.05,
            $"time text stayed visible after leave: {t.Opacity}"));
    }

    [AvaloniaFact]
    public async Task Progress_RevealsOnSliderFocus_AndKeyboardArrowSeeksAudio()
    {
        using var f = Fixture.Build(totalSeconds: 200, currentSeconds: 40);
        await Settle();

        Assert.True(f.Slider.Focus(), "ProgressSlider not focusable");
        Dispatcher.UIThread.RunJobs();
        await Settle();

        // 键盘可达性：Tab 到滑条即激活完整边缝光带、调谐针与时间读数
        Assert.Contains("scrubber-active", f.DeckRoot.Classes);
        Assert.Equal(4.0, f.FillTrack.Height, precision: 1);
        Assert.True(f.FillTrack.Opacity > 0.95, $"fill not revealed on focus: {f.FillTrack.Opacity}");
        Assert.True(f.Thumb.Opacity > 0.95, $"thumb not revealed on focus: {f.Thumb.Opacity}");
        Assert.All(f.TimeTexts, t => Assert.True(t.Opacity > 0.95,
            $"time text not revealed on focus: {t.Opacity}"));

        // 方向键快进 SmallChange=5s 并真实下发 Seek，不会 1 秒后被拉回
        f.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        f.Window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        Dispatcher.UIThread.RunJobs();

        Assert.Single(f.SeekCalls);
        Assert.Equal(45, f.SeekCalls[0].TotalSeconds, precision: 1);
        Assert.Equal("0:45", f.Vm.PlayerVM.PositionText);
    }

    [AvaloniaFact]
    public async Task Progress_HidesNeedleUsesArrowCursorAndIgnoresDrag_ForLiveStream()
    {
        using var f = Fixture.Build(totalSeconds: 0, currentSeconds: 0, isLive: true);
        await Settle();

        Assert.Equal("Arrow", f.Slider.Cursor?.ToString());

        var edgePoint = f.ScrubberHost.TranslatePoint(
            new Point(f.ScrubberHost.Bounds.Width / 2, f.ScrubberHost.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(edgePoint);
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.Contains("scrubber-active", f.DeckRoot.Classes);
        Assert.Contains("scrubber-live", f.DeckRoot.Classes);
        Assert.All(f.TimeTexts, t => Assert.True(t.Opacity > 0.95,
            $"time/live badge not revealed: {t.Opacity}"));
        Assert.True(f.Thumb.Opacity < 0.05,
            $"needle should stay hidden for live stream: {f.Thumb.Opacity}");

        // 点击直播底边不触发拖拽、不下发 Seek，移出后即刻回落
        f.Window.MouseDown(edgePoint, MouseButton.Left);
        f.Window.MouseMove(new Point(40, 40));
        f.Window.MouseUp(new Point(40, 40), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        await Settle();

        Assert.Empty(f.SeekCalls);
        Assert.DoesNotContain("scrubber-active", f.DeckRoot.Classes);
    }

    [AvaloniaFact]
    public async Task Progress_ClickHoldAndDrag_SeeksOnceWithoutDrift()
    {
        using var f = Fixture.Build(totalSeconds: 200, currentSeconds: 10, isLive: false);
        await Settle();

        // 点击底边热区 50% 位置并停顿超过原 RepeatButton 300ms 连发阈值：Value 必须稳如磐石不漂移
        var midPoint = f.Slider.TranslatePoint(
            new Point(f.Slider.Bounds.Width * 0.5, f.Slider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(midPoint);
        Dispatcher.UIThread.RunJobs();
        f.Window.MouseDown(midPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        var pressedValue = f.Slider.Value;
        Assert.InRange(pressedValue, 95, 105);
        Assert.Equal("1:40", f.Vm.PlayerVM.PositionText);

        await Task.Delay(400);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(pressedValue, f.Slider.Value, precision: 2);

        // 拖动到 75% 位置（即使纵向略偏离底边，拖拽态仍维持激活并更新预览）
        var dragPoint = f.Slider.TranslatePoint(
            new Point(f.Slider.Bounds.Width * 0.75, -10), f.Window)!.Value;
        f.Window.MouseMove(dragPoint);
        Dispatcher.UIThread.RunJobs();

        Assert.True(f.DeckRoot.Classes.Contains("scrubber-active"),
            "scrubber-active dropped while dragging outside thin edge strip");
        Assert.InRange(f.Slider.Value, 145, 155);
        Assert.Equal("2:30", f.Vm.PlayerVM.PositionText);
        Assert.Empty(f.SeekCalls);

        // 松手仅精确提交一次 Seek 到目标秒数
        f.Window.MouseUp(dragPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Single(f.SeekCalls);
        Assert.InRange(f.SeekCalls[0].TotalSeconds, 145, 155);
    }

    [AvaloniaFact]
    public async Task Progress_TrackChangeMidDrag_CancelsDragAndDoesNotCrossSeek()
    {
        using var f = Fixture.Build(totalSeconds: 200, currentSeconds: 10, isLive: false);
        await Settle();

        var midPoint = f.Slider.TranslatePoint(
            new Point(f.Slider.Bounds.Width * 0.5, f.Slider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(midPoint);
        f.Window.MouseDown(midPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        // 拖拽中途切歌：自动取消旧曲拖拽态，松手不得把旧曲 100s 误 Seek 到新歌
        var trackSubject = Assert.IsType<Subject<AIRadio.Desktop.Models.Track?>>(f.Audio.Object.TrackChanged);
        trackSubject.OnNext(new AIRadio.Desktop.Models.Track { Id = "next-1", Title = "Next", Duration = TimeSpan.FromSeconds(180) });
        Dispatcher.UIThread.RunJobs();

        f.Window.MouseUp(midPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(f.SeekCalls);
    }

    [AvaloniaFact]
    public async Task Progress_EnteringCompactMode_ResetsActiveAndCancelsDrag()
    {
        using var f = Fixture.Build(totalSeconds: 200, currentSeconds: 10, isLive: false);
        await Settle();

        var midPoint = f.Slider.TranslatePoint(
            new Point(f.Slider.Bounds.Width * 0.5, f.Slider.Bounds.Height / 2), f.Window)!.Value;
        f.Window.MouseMove(midPoint);
        f.Window.MouseDown(midPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("scrubber-active", f.DeckRoot.Classes);

        // 切入简洁模式（祖先 ShellCard 隐藏）：主动复位展开/拖拽态，不再遗留或误 Seek
        f.Vm.IsCompactMode = true;
        Dispatcher.UIThread.RunJobs();

        Assert.DoesNotContain("scrubber-active", f.DeckRoot.Classes);

        f.Window.MouseUp(midPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(f.SeekCalls);
    }
}
