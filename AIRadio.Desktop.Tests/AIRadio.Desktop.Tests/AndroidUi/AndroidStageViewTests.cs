using System;
using System.Collections.Generic;
using AIRadio.Android.UI;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

/// <summary>
/// 安卓电台页的舞台。它不依赖宿主，状态都从参数进来，所以能直接做无头界面测试：
/// 左上角的状态标签与音质徽标、三行歌词、轻点换频谱、左右滑切歌、下拉展开整页歌词、冬日主题下的显隐。
/// </summary>
public sealed class AndroidStageViewTests
{
    private static readonly LyricResult TimedLyrics = new()
    {
        Lines =
        [
            new LyricLine(TimeSpan.Zero, "第一行"),
            new LyricLine(TimeSpan.FromSeconds(10), "第二行"),
            new LyricLine(TimeSpan.FromSeconds(20), "第三行"),
        ],
    };

    private static Color ColorOf(IBrush? brush)
        => brush is ISolidColorBrush solid ? solid.Color : throw new InvalidOperationException($"不是纯色画刷：{brush}");

    private sealed class Fixture : IDisposable
    {
        public readonly RetroVisualStageView Stage = new();
        public readonly Window Window;
        private readonly string _language = AppLanguage.Current;

        public Fixture()
        {
            AppLanguage.Apply("zh");
            Window = new Window { Content = Stage, Width = 400, Height = 320 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        // 顶栏是不可点的横向面板：第一个孩子是状态标签，第二个是音质徽标
        private StackPanel TopBar => Stage.GetVisualDescendants().OfType<StackPanel>()
            .Single(p => p.Orientation == Orientation.Horizontal && !p.IsHitTestVisible);
        public TextBlock StatePill => (TextBlock)TopBar.Children[0];
        public Border QualityBadgeFrame => (Border)TopBar.Children[1];
        public TextBlock QualityBadge => (TextBlock)QualityBadgeFrame.Child!;

        // 三行歌词在同一个竖向面板里，从上到下是上一行、当前行、下一行；当前行是 18 号字那一个
        private static StackPanel LyricsPanelOf(TextBlock current) => (StackPanel)current.Parent!;
        public TextBlock LyricCurrent => Stage.GetVisualDescendants().OfType<TextBlock>().Single(t => t.FontSize == 18);
        public TextBlock LyricPrev => (TextBlock)LyricsPanelOf(LyricCurrent).Children[0];
        public TextBlock LyricNext => (TextBlock)LyricsPanelOf(LyricCurrent).Children[2];

        // 换频谱时右上角冒出来的胶囊提示
        public Border SpectrumToast => Stage.GetVisualDescendants().OfType<Border>()
            .Single(b => b.CornerRadius == new CornerRadius(999) && b.HorizontalAlignment == HorizontalAlignment.Right);
        public TextBlock ToastText => (TextBlock)SpectrumToast.Child!;

        public SpectrumRenderer Spectrum => Stage.GetVisualDescendants().OfType<SpectrumRenderer>().Single();
        public StarfieldCanvas Stars => Stage.GetVisualDescendants().OfType<StarfieldCanvas>().Single();
        public StarfieldView Snowfield => Stage.GetVisualDescendants().OfType<StarfieldView>().Single();

        public void Play(RadioState state = RadioState.Playing, bool isBuffering = false, string? title = null, string? artist = null)
            => Stage.UpdatePlaybackState(state, RadioSceneMode.Default, isPlaying: true, qualityText: null, liveMeta: null,
                trackTitle: title, trackArtist: artist, isBuffering: isBuffering);

        public void Tap(Point p)
        {
            Window.MouseMove(p);
            Window.MouseDown(p, MouseButton.Left);
            Window.MouseUp(p, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        // 分四步走完，像真的滑动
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
            AppLanguage.Apply(_language);
        }
    }

    [AvaloniaFact]
    public void StatePill_NamesTheRadioStateAndTheScene()
    {
        using var f = new Fixture();
        Assert.Equal("ON AIR · IDLE", f.StatePill.Text);

        var expected = new (RadioState State, string Label)[]
        {
            (RadioState.Playing, "ON AIR"),
            (RadioState.Speaking, "主播播报"),
            (RadioState.Curating, "选歌中"),
            (RadioState.Searching, "找歌中"),
            (RadioState.Error, "连接异常"),
            (RadioState.Idle, "待机"),
        };
        foreach (var (state, label) in expected)
        {
            f.Stage.UpdatePlaybackState(state, RadioSceneMode.Default, isPlaying: true, qualityText: null, liveMeta: null);
            Assert.Equal($"{label} · 日常", f.StatePill.Text);
        }

        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Focus, true, null, null);
        Assert.Equal("ON AIR · 专注", f.StatePill.Text);
        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Sleep, true, null, null);
        Assert.Equal("ON AIR · 伴眠", f.StatePill.Text);
    }

    [AvaloniaFact]
    public void StatePill_IsRedOnError_GreyWhenIdle_AndTheThemeLiveColourTheRest()
    {
        using var f = new Fixture();
        var live = AndroidThemePalette.Resolve(true, "amber");
        f.Stage.ApplyTheme(live);

        f.Stage.UpdatePlaybackState(RadioState.Error, RadioSceneMode.Default, false, null, null);
        Assert.Equal(Color.Parse("#F87171"), ColorOf(f.StatePill.Foreground));
        f.Stage.UpdatePlaybackState(RadioState.Idle, RadioSceneMode.Default, false, null, null);
        Assert.Equal(Color.Parse("#94A3B8"), ColorOf(f.StatePill.Foreground));
        foreach (var state in new[] { RadioState.Playing, RadioState.Speaking, RadioState.Curating, RadioState.Searching })
        {
            f.Stage.UpdatePlaybackState(state, RadioSceneMode.Default, true, null, null);
            Assert.Equal(ColorOf(live.BrushLive), ColorOf(f.StatePill.Foreground));
        }
    }

    [AvaloniaFact]
    public void Buffering_ShowsInThePill_UnlessTheRadioStateIsAnError()
    {
        using var f = new Fixture();
        f.Play(isBuffering: true);
        Assert.Equal("缓冲中 · 日常", f.StatePill.Text);
        Assert.Equal(Color.Parse("#FBBF24"), ColorOf(f.StatePill.Foreground));

        f.Stage.UpdatePlaybackState(RadioState.Error, RadioSceneMode.Default, false, null, null, isBuffering: true);
        Assert.Equal("连接异常 · 日常", f.StatePill.Text);
        Assert.Equal(Color.Parse("#F87171"), ColorOf(f.StatePill.Foreground));

        f.Play();
        Assert.Equal("ON AIR · 日常", f.StatePill.Text);
    }

    [AvaloniaFact]
    public void QualityBadge_ShowsOnlyWhenThereIsSomethingToShow()
    {
        using var f = new Fixture();
        Assert.False(f.QualityBadgeFrame.IsVisible);

        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Default, true, "AAC 128k", null);
        Assert.True(f.QualityBadgeFrame.IsVisible);
        Assert.Equal("AAC 128k", f.QualityBadge.Text);

        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Default, true, "  ", null);
        Assert.False(f.QualityBadgeFrame.IsVisible);
    }

    [AvaloniaFact]
    public void WithTimedLyrics_TheStageShowsTheCurrentLineAndItsNeighbours()
    {
        using var f = new Fixture();
        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Default, true, null, null, "晴天", "周杰伦");

        f.Stage.UpdateLyrics(TimedLyrics, TimeSpan.FromSeconds(5));
        Assert.Equal(string.Empty, f.LyricPrev.Text);
        Assert.Equal("第一行", f.LyricCurrent.Text);
        Assert.Equal("第二行", f.LyricNext.Text);

        f.Stage.UpdatePosition(TimeSpan.FromSeconds(19.9));
        Assert.Equal("第一行", f.LyricPrev.Text);
        Assert.Equal("第二行", f.LyricCurrent.Text);
        Assert.Equal("第三行", f.LyricNext.Text);

        f.Stage.UpdatePosition(TimeSpan.FromSeconds(20));
        Assert.Equal("第二行", f.LyricPrev.Text);
        Assert.Equal("第三行", f.LyricCurrent.Text);
        Assert.Equal(string.Empty, f.LyricNext.Text);
    }

    [AvaloniaFact]
    public void WithoutTimedLyrics_TheStageShowsMoodText_OrTheTrackForInstrumentalsAndLiveStreams()
    {
        using var f = new Fixture();
        // 什么都没有：台名与一句提示
        Assert.Equal("TuanRadio FM", f.LyricCurrent.Text);

        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Default, false, null, null, "晴天", "周杰伦");
        Assert.Equal(string.Empty, f.LyricPrev.Text);
        Assert.Equal("电台已就绪", f.LyricCurrent.Text);
        Assert.Equal("左右滑切歌 · 轻点舞台换频谱", f.LyricNext.Text);

        f.Play(title: "晴天", artist: "周杰伦");
        Assert.Equal("♪ 聆听此刻", f.LyricCurrent.Text);

        f.Play(isBuffering: true, title: "晴天", artist: "周杰伦");
        Assert.Equal("正在调谐音频流…", f.LyricCurrent.Text);

        // 纯音乐：显示歌名与歌手，不找歌词
        f.Stage.UpdateLyrics(new LyricResult { IsInstrumental = true }, TimeSpan.Zero);
        Assert.Equal("周杰伦", f.LyricPrev.Text);
        Assert.Equal("晴天", f.LyricCurrent.Text);
        Assert.Equal("纯音乐，请静静欣赏", f.LyricNext.Text);

        // 直播流：流里读到的歌曲信息与台名不同才显示，带 ♪
        f.Stage.UpdateLyrics(null, TimeSpan.Zero);
        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Default, true, null,
            "Some Song - Some Artist", "Radio Paradise", "HTTPS Live");
        Assert.Equal("HTTPS Live", f.LyricPrev.Text);
        Assert.Equal("Radio Paradise", f.LyricCurrent.Text);
        Assert.Equal("♪ Some Song - Some Artist", f.LyricNext.Text);

        // 流里读到的就是台名：不重复显示
        f.Stage.UpdatePlaybackState(RadioState.Playing, RadioSceneMode.Default, true, null, "Radio Paradise", "Radio Paradise", "HTTPS Live");
        Assert.Equal("♪ 聆听此刻", f.LyricCurrent.Text);
    }

    [AvaloniaFact]
    public void InEnglish_TheLabelsFollowTheInterfaceLanguage()
    {
        using var f = new Fixture();
        AppLanguage.Apply("en");
        f.Stage.ApplyLanguage();

        f.Stage.UpdatePlaybackState(RadioState.Searching, RadioSceneMode.Focus, false, null, null);
        Assert.Equal("Tuning · Focus", f.StatePill.Text);
        Assert.Equal("Tap play to tune in · Tap stage to switch spectrum", f.LyricNext.Text);

        f.Stage.UpdatePlaybackState(RadioState.Error, RadioSceneMode.Sleep, false, null, null, isBuffering: true);
        Assert.Equal("Offline · Sleep", f.StatePill.Text);
    }

    [AvaloniaFact]
    public void TappingTheStage_CyclesThroughEverySpectrumStyle_AndNamesTheNewOne()
    {
        using var f = new Fixture();
        var cycled = new List<string>();
        f.Stage.SpectrumStyleCycled += cycled.Add;
        var centre = new Point(200, 160);
        Assert.Equal("bars", f.Spectrum.StyleName);

        f.Tap(centre);
        Assert.Equal("mirror", f.Spectrum.StyleName);
        Assert.True(f.SpectrumToast.IsVisible);
        Assert.Equal("频谱 · 镜像脉冲", f.ToastText.Text);

        for (var i = 0; i < 4; i++)
            f.Tap(centre);
        f.Tap(centre);
        // 走到头是关闭：频谱不画了，提示换一句话
        Assert.Equal("off", f.Spectrum.StyleName);
        Assert.False(f.Spectrum.IsVisible);
        Assert.Equal("频谱已关闭", f.ToastText.Text);

        f.Tap(centre);
        Assert.Equal("bars", f.Spectrum.StyleName);
        Assert.True(f.Spectrum.IsVisible);
        Assert.Equal(new[] { "mirror", "wave", "particles", "vfd", "aurora", "off", "bars" }, cycled);
    }

    [AvaloniaFact]
    public void SwipingLeftAsksForTheNextTrack_AndSwipingRightForThePrevious()
    {
        using var f = new Fixture();
        var swipes = new List<int>();
        f.Stage.Swiped += swipes.Add;

        f.Drag(new Point(260, 160), new Point(160, 168));
        f.Drag(new Point(140, 160), new Point(240, 152));
        // 斜着滑以横向为主，也算左右滑
        f.Drag(new Point(200, 100), new Point(290, 150));
        // 没走够距离不算
        f.Drag(new Point(200, 100), new Point(235, 100));

        Assert.Equal(new[] { -1, 1, 1 }, swipes);
    }

    [AvaloniaFact]
    public void PullingDownOpensTheLyrics_OnlyWhenThePageSaysItMay()
    {
        using var f = new Fixture();
        var pulls = 0;
        f.Stage.PulledDown += () => pulls++;

        f.Stage.CanPullDown = () => false;
        f.Drag(new Point(200, 100), new Point(204, 200));
        Assert.Equal(0, pulls);

        f.Stage.CanPullDown = () => true;
        f.Drag(new Point(200, 100), new Point(204, 200));
        Assert.Equal(1, pulls);

        // 往上滑不是下拉
        f.Drag(new Point(200, 200), new Point(204, 100));
        Assert.Equal(1, pulls);
    }

    [AvaloniaFact]
    public void SpectrumStyle_IsNormalised_AndUnknownOnesFallBackToTheThemeDefault()
    {
        using var f = new Fixture();
        f.Stage.ApplyVisualConfig(" MIRROR ", starfieldEnabled: true);
        Assert.Equal("mirror", f.Spectrum.StyleName);

        // 已经移除的样式：普通配色退回柱状
        f.Stage.ApplyVisualConfig("oscilloscope", starfieldEnabled: true);
        Assert.Equal("bars", f.Spectrum.StyleName);

        f.Stage.ApplyTheme(AndroidThemePalette.Resolve(false, "winter"));
        f.Stage.ApplyVisualConfig("oscilloscope", starfieldEnabled: true);
        Assert.Equal("aurora", f.Spectrum.StyleName);
    }

    [AvaloniaFact]
    public void WinterTheme_ReplacesTheStarsWithSnow_WhenMotionIsOn()
    {
        using var f = new Fixture();
        Assert.True(f.Stars.IsVisible);
        Assert.False(f.Snowfield.IsVisible);

        f.Stage.ApplyTheme(AndroidThemePalette.Resolve(true, "winter"));
        // 冬日不画星点，免得与雪景重复
        Assert.False(f.Stars.IsVisible);
        Assert.True(f.Snowfield.IsVisible);

        // 关掉动效：雪景与星点都不画
        f.Stage.ApplyVisualConfig("bars", starfieldEnabled: false);
        Assert.False(f.Snowfield.IsVisible);

        // 换回普通配色：雪景收起；星点要动效开着才回来
        f.Stage.ApplyTheme(AndroidThemePalette.Resolve(true, "blue"));
        Assert.False(f.Snowfield.IsVisible);
        Assert.False(f.Stars.IsVisible);
        f.Stage.ApplyVisualConfig("bars", starfieldEnabled: true);
        Assert.True(f.Stars.IsVisible);
    }
}
