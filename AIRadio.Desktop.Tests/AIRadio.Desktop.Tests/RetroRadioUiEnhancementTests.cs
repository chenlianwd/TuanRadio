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
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 复古 DJ 电台界面增强专项回归测试：
/// 覆盖 VFD 频谱 Peak Hold 物理状态推进、
/// StatusBar 演播室 ON AIR 红灯样式覆写与纯台标展示、ChatMessage 场记头部与语言刷新。
/// </summary>
public class RetroRadioUiEnhancementTests
{
    private static MainWindowViewModel CreateViewModel(Track? currentTrack)
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
        audio.Setup(x => x.SpectrumData).Returns(new Subject<float[]>());
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.Playlist).Returns(() => new List<Track>().AsReadOnly());
        audio.Setup(x => x.CurrentTrack).Returns(currentTrack);

        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var rec = new Mock<IRecommendationService>();
        rec.Setup(x => x.FeedbackHistory).Returns(new List<UserMusicFeedback>());
        rec.Setup(x => x.RecentlyPlayed).Returns(new List<Track>());

        return new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            Path.Combine(dir, "playlist.json"),
            settingsFile: Path.Combine(dir, "settings.json"),
            recommendationService: rec.Object);
    }

    [AvaloniaFact]
    public void SpectrumRenderer_VfdPeakHold_HoldsThenDecaysOnSetBands()
    {
        var renderer = new SpectrumRenderer { StyleName = "vfd" };
        renderer.SetBands([0.9f, 0.2f]);
        Assert.Equal(0.9f, renderer.Peaks[0], 3);

        // 掉回 0 后前 8 帧应保持峰值不动
        for (var i = 0; i < 8; i++)
        {
            renderer.SetBands([0.0f, 0.0f]);
            Assert.Equal(0.9f, renderer.Peaks[0], 3);
        }

        // 第 9 帧开始平滑慢落，不会直接归零
        renderer.SetBands([0.0f, 0.0f]);
        Assert.InRange(renderer.Peaks[0], 0.80f, 0.89f);
    }

    [AvaloniaTheory]
    [InlineData("bars")]
    [InlineData("mirror")]
    [InlineData("wave")]
    [InlineData("particles")]
    [InlineData("vfd")]
    [InlineData("aurora")]
    [InlineData("off")]
    public void SpectrumRenderer_AllStyles_RenderCleanlyInFullAndCompactSizes(string styleName)
    {
        var primary = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse("#FFB9FFE8"), 0),
                new GradientStop(Color.Parse("#FF56F5C4"), 1)
            }
        };
        var renderer = new SpectrumRenderer
        {
            StyleName = styleName,
            PrimaryBrush = primary,
            SecondaryBrush = new SolidColorBrush(Color.Parse("#FFA783FF")),
            PeakBrush = new SolidColorBrush(Color.Parse("#FFFF6B6B")),
            Width = 260,
            Height = 118
        };

        var bands32 = Enumerable.Range(0, 32).Select(i => (float)(0.15 + 0.8 * Math.Abs(Math.Sin(i * 0.45)))).ToArray();
        var bands8 = Enumerable.Range(0, 8).Select(i => (float)(0.2 + 0.7 * (i % 3) / 2.0)).ToArray();

        Window? window = null;
        try
        {
            window = new Window { Content = renderer, Width = 280, Height = 140, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            for (var f = 0; f < 6; f++)
            {
                renderer.SetBands(bands32);
                Dispatcher.UIThread.RunJobs();
            }

            // 切至 46x20 迷你模式 + 浅色调色板颜色，验证紧凑渲染与调色板热重建无异常
            renderer.Width = 46;
            renderer.Height = 20;
            primary.GradientStops[0].Color = Color.Parse("#FF23654F");
            primary.GradientStops[1].Color = Color.Parse("#FF178A65");
            renderer.SecondaryBrush = new SolidColorBrush(Color.Parse("#FF7546AB"));
            renderer.PeakBrush = new SolidColorBrush(Color.Parse("#FFD13438"));
            window.RequestedThemeVariant = ThemeVariant.Light;
            renderer.SetBands(bands8);
            Dispatcher.UIThread.RunJobs();

            // 极窄布局与可选画刷为空兜底：不得因负宽裁剪或空画刷抛异常
            renderer.Width = 2;
            renderer.Height = 118;
            renderer.SecondaryBrush = null;
            renderer.PeakBrush = null;
            renderer.SetBands(bands8);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void StatusBar_StudioLive_OverridesLampAndTextBrush_EvenWhenIdleListening()
    {
        var app = Application.Current!;
        app.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://AIRadio/Themes/Colors.axaml")));

        var vm = CreateViewModel(null);
        Window? window = null;
        try
        {
            var bar = new StatusBar { DataContext = vm };
            window = new Window
            {
                Content = bar,
                Width = 500,
                Height = 40,
                RequestedThemeVariant = ThemeVariant.Dark
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var callSignText = bar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "StationCallSignText");
            Assert.Equal("TUANRADIO FM", callSignText.Text);

            var lampBox = bar.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "StateLampBox");
            var lampHalo = bar.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single(e => e.Name == "StateLampHalo");
            var stateText = bar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "StateText");
            Assert.DoesNotContain("studio-live", lampBox.Classes);
            Assert.False(lampHalo.IsVisible);

            // Idle 态按住录音：IsStudioLive 应激活 .studio-live 并点亮外圈红光晕、覆写文字为 StudioOnAirColor
            vm.ChatVM.IsListening = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsStudioLive);
            Assert.Contains("studio-live", lampBox.Classes);
            Assert.True(lampHalo.IsVisible);
            var fg = Assert.IsAssignableFrom<ISolidColorBrush>(stateText.Foreground);
            Assert.Equal(Color.Parse("#FFFF5A5F"), fg.Color);

            vm.ChatVM.IsListening = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsStudioLive);
            Assert.DoesNotContain("studio-live", lampBox.Classes);
            Assert.False(lampHalo.IsVisible);
        }
        finally
        {
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            vm.Dispose();
        }
    }

    [Fact]
    public void ChatMessage_HeaderText_IncludesSenderAndTime_AndRefreshesOnLanguageChange()
    {
        var prev = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            var msg = new ChatMessage
            {
                Role = MessageRole.User,
                Content = "放首夜曲",
                Timestamp = new DateTime(2026, 11, 26, 23, 14, 0)
            };
            Assert.True(msg.IsUser);
            Assert.False(msg.IsAssistant);
            Assert.Equal("我 · 23:14", msg.HeaderText);

            var changed = new List<string?>();
            msg.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            AppLanguage.Apply("en");
            msg.RefreshLocalization();

            Assert.Equal("Me · 23:14", msg.HeaderText);
            Assert.Contains(nameof(ChatMessage.SenderName), changed);
            Assert.Contains(nameof(ChatMessage.HeaderText), changed);
        }
        finally
        {
            AppLanguage.Apply(prev);
        }
    }
}
