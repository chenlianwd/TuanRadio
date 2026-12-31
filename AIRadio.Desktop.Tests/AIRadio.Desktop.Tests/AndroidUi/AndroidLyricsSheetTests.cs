using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AIRadio.Android.UI;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

/// <summary>
/// 安卓的整页歌词。它不依赖宿主：歌词、位置、播放状态从方法进来，点按与播控通过事件出去。
/// 这里核对一行一行的点亮与居中、手动翻看时不抢回滚动、点一行接唱、收起的两个入口、底部播控栏。
/// </summary>
public sealed class AndroidLyricsSheetTests
{
    private static LyricResult Lines(int count) => new()
    {
        Lines = Enumerable.Range(0, count)
            .Select(i => new LyricLine(TimeSpan.FromSeconds(i * 5), $"第{i + 1}行"))
            .ToArray(),
    };

    private static TextBlock Text(Border row) => (TextBlock)row.Child!;

    private static Color ColorOf(IBrush? brush)
        => brush is ISolidColorBrush solid ? solid.Color : throw new InvalidOperationException($"不是纯色画刷：{brush}");

    private sealed class Fixture : IDisposable
    {
        public readonly LyricsSheetView Sheet = new();
        public readonly Window Window;
        public readonly List<TimeSpan> Seeks = [];
        public int PreviousAsked;
        public int PlayPauseAsked;
        public int NextAsked;
        public int CloseAsked;
        private readonly FluentTheme _theme = new();
        private readonly string _language = AppLanguage.Current;

        public Fixture()
        {
            Application.Current!.Styles.Add(_theme);
            AppLanguage.Apply("zh");
            Sheet.ApplyLanguage();
            Sheet.SeekRequested += Seeks.Add;
            Sheet.PreviousRequested += () => PreviousAsked++;
            Sheet.PlayPauseRequested += () => PlayPauseAsked++;
            Sheet.NextRequested += () => NextAsked++;
            Sheet.CloseRequested += () => CloseAsked++;
            Window = new Window { Content = Sheet, Width = 400, Height = 800 };
            Window.Show();
            Sheet.ApplyTheme(AndroidThemePalette.Resolve(true, "blue"));
            Dispatcher.UIThread.RunJobs();
        }

        // 歌词各行：一个行距 18 的竖向面板里的一排卡片
        public IReadOnlyList<Border> Rows => Panel.Children.Cast<Border>().ToArray();
        private StackPanel Panel => Sheet.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Spacing == 18);
        public ScrollViewer Scroll => Sheet.GetVisualDescendants().OfType<ScrollViewer>().First();

        public TextBlock Title => Sheet.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.FontSize == 15 && t.FontWeight == FontWeight.Bold);
        public TextBlock Artist => Sheet.GetVisualDescendants().OfType<TextBlock>().Single(t => t.FontSize == 12);

        // 四个按钮靠尺寸分：收起 38，上一首与下一首 44，播放暂停 52
        public Button CloseButton => Sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Width == 38);
        public Button PlayPauseButton => Sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Width == 52);
        public Button PreviousButton => Sheet.GetVisualDescendants().OfType<Button>().Where(b => b.Width == 44).First();
        public Button NextButton => Sheet.GetVisualDescendants().OfType<Button>().Where(b => b.Width == 44).Last();

        public int? ActiveRow
        {
            get
            {
                var index = -1;
                for (var i = 0; i < Rows.Count; i++)
                {
                    if (Text(Rows[i]).FontSize == 20)
                    {
                        Assert.Equal(-1, index);
                        index = i;
                    }
                }

                return index < 0 ? null : index;
            }
        }

        // 等这一帧排完、把「排完再滚」的那次调度跑掉
        public async Task SettleAsync()
        {
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(40);
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        // 平滑滚动要一帧一帧走：等到条件成立，最多等三秒
        public async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!condition() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.True(condition(), "等了三秒也没等到");
        }

        public double DistanceFromViewportCentre(int row)
        {
            var block = Rows[row];
            var centre = block.TranslatePoint(new Point(0, block.Bounds.Height / 2), Scroll);
            Assert.NotNull(centre);
            return Math.Abs(centre.Value.Y - Scroll.Viewport.Height / 2);
        }

        public Point CentreOf(Control control)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window);
            Assert.NotNull(point);
            return point.Value;
        }

        public void Tap(Point p)
        {
            Window.MouseMove(p);
            Window.MouseDown(p, MouseButton.Left);
            Window.MouseUp(p, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Drag(Point from, Point to)
        {
            Window.MouseMove(from);
            Window.MouseDown(from, MouseButton.Left);
            for (var i = 1; i <= 4; i++)
            {
                Window.MouseMove(new Point(
                    from.X + (to.X - from.X) * i / 4,
                    from.Y + (to.Y - from.Y) * i / 4));
            }
            Window.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            Application.Current!.Styles.Remove(_theme);
            AppLanguage.Apply(_language);
        }
    }

    [AvaloniaFact]
    public async Task NewSongDuringManualBrowse_ResumesCenteringImmediately()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(40), "First", "Singer");
        await f.SettleAsync();
        f.Drag(new Point(200, 500), new Point(200, 440));
        f.Sheet.Update(Lines(40), "Second", "Singer");
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(80));
        await f.SettleAsync();
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(16) < 3);
    }

    [AvaloniaFact]
    public async Task Opening_BuildsOneRowPerLine_AndLightsTheRowForTheCurrentPosition()
    {
        using var f = new Fixture();
        Assert.False(f.Sheet.IsOpen);
        Assert.False(f.Sheet.IsVisible);

        f.Sheet.Open(Lines(20), "晴天", "周杰伦");
        await f.SettleAsync();

        Assert.True(f.Sheet.IsOpen);
        Assert.True(f.Sheet.IsVisible);
        Assert.Equal(20, f.Rows.Count);
        Assert.Equal("第1行", Text(f.Rows[0]).Text);
        Assert.Equal("第20行", Text(f.Rows[19]).Text);
        Assert.Equal("晴天", f.Title.Text);
        Assert.Equal("周杰伦", f.Artist.Text);
        // 还没走到任何一行：都还没亮
        Assert.Null(f.ActiveRow);

        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(5.5));
        await f.SettleAsync();
        Assert.Equal(1, f.ActiveRow);

        // 同一行里的位置更新不重复点
        var row = f.Rows[1];
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(7));
        await f.SettleAsync();
        Assert.Equal(1, f.ActiveRow);
        Assert.Same(row, f.Rows[1]);
    }

    [AvaloniaFact]
    public async Task TheLitRowIsBroughtToTheCentre_EvenTheFirstAndTheLast()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(40), "晴天", "周杰伦");
        await f.SettleAsync();

        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(5));
        await f.SettleAsync();
        Assert.Equal(1, f.ActiveRow);
        Assert.True(f.DistanceFromViewportCentre(1) < 3, $"离正中 {f.DistanceFromViewportCentre(1)}");

        // 往后走是平滑滚过去的
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(150));
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(30) < 3);
        Assert.Equal(30, f.ActiveRow);

        // 最后一行也到得了正中（尾部垫了半屏）
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(195));
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(39) < 3);

        // 第一行也到得了正中（头部垫了半屏）
        f.Sheet.UpdatePosition(TimeSpan.Zero);
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(0) < 3);
        Assert.Equal(0, f.ActiveRow);
    }

    [AvaloniaFact]
    public async Task WhileTheUserIsReadingByHand_TheListStaysPut_ButTheRowsStillLightUp()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(40), "晴天", "周杰伦");
        await f.SettleAsync();
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(10));
        await f.SettleAsync();
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(2) < 3);

        // 手指按住列表往上挪了一点：不是点按，是翻看
        f.Drag(new Point(200, 500), new Point(200, 440));
        Assert.Empty(f.Seeks);
        var offset = f.Scroll.Offset;

        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(40));
        await f.SettleAsync();
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(8, f.ActiveRow);
        Assert.Equal(offset, f.Scroll.Offset);
        var follow = f.Sheet.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "回到当前行"));
        Assert.True(follow.IsEffectivelyVisible);
        f.Tap(f.CentreOf(follow));
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(8) < 3);
        Assert.False(follow.IsVisible);
        Assert.Empty(f.Seeks);
    }

    [AvaloniaFact]
    public async Task HeaderSwipesSkipOnceEvenWhenTheLastMoveArrivesOnRelease()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(40), "Title", "Artist");
        await f.SettleAsync();
        f.Drag(new Point(240, 30), new Point(130, 30));
        Assert.Equal(1, f.NextAsked);
        f.Window.MouseDown(new Point(130, 30), MouseButton.Left);
        f.Window.MouseMove(new Point(150, 30));
        f.Window.MouseUp(new Point(230, 30), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, f.PreviousAsked);
        Assert.True(f.Sheet.IsOpen);
        Assert.Empty(f.Seeks);
    }

    [AvaloniaFact]
    public async Task BackgroundDoesNotScrollAndResumeCentersTheLatestLine()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(40), "Title", "Artist");
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(5));
        await f.SettleAsync();
        f.Sheet.SetForegroundActive(false);
        var offset = f.Scroll.Offset;
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(100));
        await f.SettleAsync();
        Assert.Equal(offset, f.Scroll.Offset);
        f.Sheet.SetForegroundActive(true);
        await f.SettleAsync();
        Assert.True(f.DistanceFromViewportCentre(20) < 3);
    }

    [AvaloniaFact]
    public async Task TappingARow_AsksToSeekToItsTime_AndLetsTheListFollowTheSongAgain()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(40), "晴天", "周杰伦");
        await f.SettleAsync();
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(10));
        await f.SettleAsync();
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(2) < 3);

        // 先手动翻看，让自动居中停下；再点第 7 行
        f.Drag(new Point(200, 500), new Point(200, 440));
        f.Tap(f.CentreOf(f.Rows[6]));
        Assert.Equal([TimeSpan.FromSeconds(30)], f.Seeks);

        // 歌跳过去了：新的一行亮起来，列表重新跟着走
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(35));
        await f.WaitUntilAsync(() => f.DistanceFromViewportCentre(7) < 3);
        Assert.Equal(7, f.ActiveRow);
    }

    [AvaloniaFact]
    public async Task ThePageClosesByTheArrow_AndBySwipingDownOnTheTitleBar_ButNotBySwipingTheList()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(40), "晴天", "周杰伦");
        await f.SettleAsync();

        // 在列表上向下滑：是在翻歌词，不收起
        f.Drag(new Point(200, 420), new Point(200, 520));
        Assert.True(f.Sheet.IsOpen);
        Assert.Equal(0, f.CloseAsked);

        f.Tap(f.CentreOf(f.CloseButton));
        Assert.False(f.Sheet.IsOpen);
        Assert.False(f.Sheet.IsVisible);
        Assert.Equal(1, f.CloseAsked);

        // 已经收起了再收一次：不重复通知
        f.Sheet.Close();
        Assert.Equal(1, f.CloseAsked);
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(100));
        Assert.False(f.Sheet.IsOpen);

        f.Sheet.Open(Lines(40), "晴天", "周杰伦");
        await f.SettleAsync();
        f.Drag(new Point(200, 30), new Point(200, 130));
        Assert.False(f.Sheet.IsOpen);
        Assert.Equal(2, f.CloseAsked);
    }

    [AvaloniaFact]
    public void TheTransportBarAsksForPreviousPlayPauseAndNext_AndFollowsThePlaybackState()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(10), "晴天", "周杰伦");
        Dispatcher.UIThread.RunJobs();

        f.Tap(f.CentreOf(f.PreviousButton));
        f.Tap(f.CentreOf(f.NextButton));
        f.Tap(f.CentreOf(f.PlayPauseButton));
        Assert.Equal(1, f.PreviousAsked);
        Assert.Equal(1, f.NextAsked);
        Assert.Equal(1, f.PlayPauseAsked);
        Assert.Empty(f.Seeks);

        f.Sheet.UpdatePlayingState(true);
        Assert.Equal("暂停", AutomationProperties.GetName(f.PlayPauseButton));
        f.Sheet.UpdatePlayingState(false);
        Assert.Equal("播放", AutomationProperties.GetName(f.PlayPauseButton));
    }

    [AvaloniaFact]
    public async Task WhileOpen_AnotherSongRebuildsTheRows_TheSameSongDoesNot()
    {
        using var f = new Fixture();
        var first = Lines(10);
        f.Sheet.Open(first, "晴天", "周杰伦");
        await f.SettleAsync();
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(5));
        await f.SettleAsync();
        var firstRows = f.Rows;

        // 同一首歌、同一份歌词：只换标题，行不重建，亮着的行还在
        f.Sheet.Update(first, "晴天（现场）", "周杰伦");
        await f.SettleAsync();
        Assert.Equal("晴天（现场）", f.Title.Text);
        Assert.Same(firstRows[0], f.Rows[0]);
        Assert.Equal(1, f.ActiveRow);

        // 换了歌：按新的歌词重建，从头开始
        f.Sheet.Update(Lines(3), "夜曲", "周杰伦");
        await f.SettleAsync();
        Assert.Equal(3, f.Rows.Count);
        Assert.Equal("夜曲", f.Title.Text);
        Assert.Null(f.ActiveRow);

        // 收起就释放旧行，隐藏期间换歌不会创建新行。
        f.Sheet.Close();
        f.Sheet.Update(Lines(30), "稻香", "周杰伦");
        await f.SettleAsync();
        Assert.False(f.Sheet.IsOpen);
        Assert.Empty(f.Rows);
    }

    [AvaloniaFact]
    public void ThemeAndLanguage_AreReflectedInThePage()
    {
        using var f = new Fixture();
        f.Sheet.Open(Lines(10), "晴天", "周杰伦");
        f.Sheet.UpdatePosition(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        var palette = AndroidThemePalette.Resolve(false, "amber");
        f.Sheet.ApplyTheme(palette);
        // 底色是配色自带的一层渐变
        Assert.Same(palette.BrushBackdrop, f.Sheet.Background);
        Assert.Equal(ColorOf(palette.BrushAccent), ColorOf(Text(f.Rows[1]).Foreground));
        Assert.Equal(ColorOf(palette.BrushTextMuted), ColorOf(Text(f.Rows[0]).Foreground));

        AppLanguage.Apply("en");
        f.Sheet.ApplyLanguage();
        f.Sheet.UpdatePlayingState(false);
        Assert.Equal("Collapse lyrics", AutomationProperties.GetName(f.CloseButton));
        Assert.Equal("Previous track", AutomationProperties.GetName(f.PreviousButton));
        Assert.Equal("Next track", AutomationProperties.GetName(f.NextButton));
        Assert.Equal("Play", AutomationProperties.GetName(f.PlayPauseButton));
    }
}
