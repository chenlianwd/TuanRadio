using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Converters;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 复古 16×16 像素风 DJ 头像控件、口型滞回算法、情绪眉眼与聊天区历史发言者锁定回归测试。
/// </summary>
public class DjPixelAvatarViewTests
{
    [Fact]
    public void AllSixPresetCharacters_ProduceDistinct16x16Grids_DifferentFromFallback()
    {
        var fallback = Flatten(DjPixelAvatarView.BuildPixelGrid("unknown-host", "neutral", 0, false, false));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var preset in CharacterProfile.Presets)
        {
            var grid = DjPixelAvatarView.BuildPixelGrid(preset.Id, "neutral", 0, false, false);
            Assert.Equal(DjPixelAvatarView.GridSize, grid.GetLength(0));
            Assert.Equal(DjPixelAvatarView.GridSize, grid.GetLength(1));

            var signature = Flatten(grid);
            Assert.NotEqual(fallback, signature);
            Assert.True(seen.Add(signature), $"Preset {preset.Id} duplicated another avatar's pixel art");

            // 按显示名查找应与按 ID 查找等价
            var byName = Flatten(DjPixelAvatarView.BuildPixelGrid(preset.DisplayName, "neutral", 0, false, false));
            Assert.Equal(signature, byName);
        }
    }

    [Fact]
    public void MouthLevels_ZeroToThree_ProduceDistinctMouthPixels()
    {
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        for (var level = 0; level <= 3; level++)
        {
            var grid = DjPixelAvatarView.BuildPixelGrid("haru", "neutral", level, false, true);
            signatures.Add(Flatten(grid));
        }
        Assert.Equal(4, signatures.Count);
    }

    [Fact]
    public void EmotionsBlinkAndSpeakingLed_ModifyExpectedPixelRegions()
    {
        var neutral = Flatten(DjPixelAvatarView.BuildPixelGrid("hiyori", "neutral", 0, false, false));
        var happy = Flatten(DjPixelAvatarView.BuildPixelGrid("hiyori", "happy", 0, false, false));
        var calm = Flatten(DjPixelAvatarView.BuildPixelGrid("hiyori", "calm", 0, false, false));
        var sad = Flatten(DjPixelAvatarView.BuildPixelGrid("hiyori", "sad", 0, false, false));
        var angry = Flatten(DjPixelAvatarView.BuildPixelGrid("hiyori", "angry", 0, false, false));
        var blinking = Flatten(DjPixelAvatarView.BuildPixelGrid("hiyori", "neutral", 0, true, false));
        var speakingGrid = DjPixelAvatarView.BuildPixelGrid("hiyori", "neutral", 0, false, true);

        Assert.NotEqual(neutral, happy);
        Assert.NotEqual(neutral, calm);
        Assert.NotEqual(neutral, sad);
        Assert.NotEqual(neutral, angry);
        Assert.NotEqual(neutral, blinking);
        Assert.Equal('L', speakingGrid[7, 2]);
        Assert.Equal('L', speakingGrid[7, 13]);
    }

    [Theory]
    [InlineData("smile", "happy")]
    [InlineData("HAPPY", "happy")]
    [InlineData("relaxed", "calm")]
    [InlineData("melancholy", "sad")]
    [InlineData("surprise", "surprised")]
    [InlineData("intense", "angry")]
    [InlineData(null, "neutral")]
    [InlineData("unknown", "neutral")]
    public void NormalizeEmotion_MapsAliasesAndDefaultsSafely(string? raw, string expected)
    {
        Assert.Equal(expected, DjPixelAvatarView.NormalizeEmotion(raw));
    }

    [Fact]
    public void ComputeMouthLevel_UsesHysteresisAndClampsBounds()
    {
        Assert.Equal(0, DjPixelAvatarView.ComputeMouthLevel(-0.5f, 0));
        Assert.Equal(0, DjPixelAvatarView.ComputeMouthLevel(0.06f, 0));
        Assert.Equal(1, DjPixelAvatarView.ComputeMouthLevel(0.10f, 0));
        // 滞回：已在 1 档时 0.06f 保持 1 档，低于 0.055f 才关闭
        Assert.Equal(1, DjPixelAvatarView.ComputeMouthLevel(0.06f, 1));
        Assert.Equal(0, DjPixelAvatarView.ComputeMouthLevel(0.04f, 1));
        Assert.Equal(2, DjPixelAvatarView.ComputeMouthLevel(0.32f, 1));
        Assert.Equal(3, DjPixelAvatarView.ComputeMouthLevel(0.70f, 2));
        Assert.Equal(3, DjPixelAvatarView.ComputeMouthLevel(5.0f, 3));
    }

    [Fact]
    public void ChatMessage_ResolvedAuthorId_PrefersExplicitIdAndFallsBackToPresetName()
    {
        var explicitMsg = new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorId = "ren",
            AuthorName = "Lumen"
        };
        Assert.Equal("ren", explicitMsg.ResolvedAuthorId);

        var legacyNameOnlyMsg = new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorName = "Aster"
        };
        Assert.Equal("hiyori", legacyNameOnlyMsg.ResolvedAuthorId);

        var unknownMsg = new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorName = "CustomHost"
        };
        Assert.Equal(string.Empty, unknownMsg.ResolvedAuthorId);
    }

    [Fact]
    public void CharacterAccentConverter_ResolvesByIdOrDisplayName_ForChatBubbles()
    {
        Assert.Equal(Color.Parse("#FFE8A33D"), CharacterAccentConverter.GetAccentById("haru", isLight: false));
        Assert.Equal(Color.Parse("#FF9C6400"), CharacterAccentConverter.GetAccentById("Lumen", isLight: true));
        Assert.Equal(Color.Parse("#FF9D7BE8"), CharacterAccentConverter.GetAccentById("Aster", isLight: false));
        Assert.Equal(Color.Parse("#FFB5B5C8"), CharacterAccentConverter.GetAccentById("not-a-host", isLight: false));
    }

    [AvaloniaFact]
    public async Task ChatArea_LocksAssistantAvatarAndAccentBarPerMessageAcrossHostSwitches()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var originalTheme = Application.Current!.RequestedThemeVariant;
        Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
        var fluent = new Avalonia.Themes.Fluent.FluentTheme();
        Application.Current.Styles.Add(fluent);
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 模拟两条来自不同主播的历史消息 + 一条用户消息
            vm.ChatVM.Messages.Clear();
            vm.ChatVM.Messages.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                AuthorId = "haru",
                AuthorName = "Lumen",
                Content = "早安，欢迎收听晨间频道"
            });
            vm.ChatVM.Messages.Add(new ChatMessage
            {
                Role = MessageRole.User,
                Content = "换首深夜歌"
            });
            // 切换到 Aster 并追加第二条助手消息
            await vm.SelectCharacterCommand.Execute(vm.Characters[1]).FirstAsync();
            vm.ChatVM.Messages.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                AuthorId = "hiyori",
                AuthorName = "Aster",
                Content = "夜深了，放一首安静的曲子"
            });
            Dispatcher.UIThread.RunJobs();

            var chatArea = window.GetVisualDescendants().OfType<ChatArea>().Single();
            var visibleAvatars = chatArea.GetVisualDescendants()
                .OfType<DjPixelAvatarView>()
                .Where(a => a.Parent is Border b && b.IsVisible)
                .ToList();

            // 只有两条 Assistant 消息显示像素头像，且历史 Lumen 消息不随切主播变脸
            Assert.Equal(2, visibleAvatars.Count);
            Assert.Equal("haru", visibleAvatars[0].CharacterId);
            Assert.Equal("hiyori", visibleAvatars[1].CharacterId);

            // 演播室场记左侧 2px 专属色竖线各自对应 Lumen 与 Aster 的识别色
            var accentBars = chatArea.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.IsVisible && Math.Abs(b.Width - 2) < 0.01 && b.Background is ISolidColorBrush)
                .Select(b => ((ISolidColorBrush)b.Background!).Color)
                .ToList();
            Assert.Equal(2, accentBars.Count);
            Assert.Equal(CharacterAccentConverter.GetAccentById("haru", isLight: false), accentBars[0]);
            Assert.Equal(CharacterAccentConverter.GetAccentById("hiyori", isLight: false), accentBars[1]);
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

    [Fact]
    public void AllCharactersEmotionsMouthAndStates_HaveCompletePaletteMappings()
    {
        var ids = CharacterProfile.Presets.Select(p => p.Id).Append("unknown-host").ToArray();
        string[] emotions = ["neutral", "happy", "calm", "sad", "surprised", "angry"];

        foreach (var id in ids)
        {
            foreach (var emotion in emotions)
            {
                for (var mouth = 0; mouth <= 3; mouth++)
                {
                    foreach (var blink in new[] { false, true })
                    {
                        foreach (var speaking in new[] { false, true })
                        {
                            Assert.True(
                                DjPixelAvatarView.AreAllGridKeysMapped(id, emotion, mouth, blink, speaking),
                                $"Unmapped pixel key for id={id}, emotion={emotion}, mouth={mouth}, blink={blink}, speaking={speaking}");
                        }
                    }
                }
            }
        }
    }

    [AvaloniaFact]
    public void ThemeSwitch_RefreshesCharacterPickerAndChatAreaAccentBrushes()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var app = Application.Current!;
        var originalTheme = app.RequestedThemeVariant;
        app.RequestedThemeVariant = ThemeVariant.Dark;
        var fluent = new Avalonia.Themes.Fluent.FluentTheme();
        var colors = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://AIRadio/Themes/Colors.axaml"));
        app.Styles.Add(fluent);
        app.Resources.MergedDictionaries.Add(colors);
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            vm.IsCharacterPickerOpen = true;
            vm.ChatVM.Messages.Clear();
            vm.ChatVM.Messages.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                AuthorId = "haru",
                AuthorName = "Lumen",
                Content = "暗色启动测试"
            });
            vm.ChatVM.Messages.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                AuthorId = "hiyori",
                AuthorName = "Aster",
                Content = "夜间切换测试"
            });
            Dispatcher.UIThread.RunJobs();

            var picker = window.GetVisualDescendants().OfType<CharacterPicker>().Single();
            var chatArea = window.GetVisualDescendants().OfType<ChatArea>().Single();

            var lumenCardTitle = picker.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Classes.Contains("dj-card-name") && t.Text == "Lumen");
            var accentBars = chatArea.GetVisualDescendants().OfType<Border>()
                .Where(b => b.IsVisible && b.Classes.Contains("assistant-accent-bar"))
                .ToList();
            Assert.Equal(2, accentBars.Count);

            // 初始暗色主题：应为暗色高对比色档
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("haru", isLight: false),
                Assert.IsAssignableFrom<ISolidColorBrush>(lumenCardTitle.Foreground).Color);
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("haru", isLight: false),
                Assert.IsAssignableFrom<ISolidColorBrush>(accentBars[0].Background).Color);
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("hiyori", isLight: false),
                Assert.IsAssignableFrom<ISolidColorBrush>(accentBars[1].Background).Color);

            // 运行期切到浅色主题：已物化的名片卡标题与历史消息竖线应即时切换为浅色 WCAG 色档
            app.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("haru", isLight: true),
                Assert.IsAssignableFrom<ISolidColorBrush>(lumenCardTitle.Foreground).Color);
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("haru", isLight: true),
                Assert.IsAssignableFrom<ISolidColorBrush>(accentBars[0].Background).Color);
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("hiyori", isLight: true),
                Assert.IsAssignableFrom<ISolidColorBrush>(accentBars[1].Background).Color);

            // 切回暗色主题：恢复暗色色档
            app.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("haru", isLight: false),
                Assert.IsAssignableFrom<ISolidColorBrush>(lumenCardTitle.Foreground).Color);
            Assert.Equal(
                CharacterAccentConverter.GetAccentById("hiyori", isLight: false),
                Assert.IsAssignableFrom<ISolidColorBrush>(accentBars[1].Background).Color);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            app.Resources.MergedDictionaries.Remove(colors);
            app.Styles.Remove(fluent);
            vm.Dispose();
            app.RequestedThemeVariant = originalTheme;
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void CharacterPicker_SelectedCard_PreservesAccentGreenBorderOnHoverAndPress()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var app = Application.Current!;
        var originalTheme = app.RequestedThemeVariant;
        app.RequestedThemeVariant = ThemeVariant.Dark;
        var fluent = new Avalonia.Themes.Fluent.FluentTheme();
        var colors = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://AIRadio/Themes/Colors.axaml"));
        app.Styles.Add(fluent);
        app.Resources.MergedDictionaries.Add(colors);
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            vm.IsCharacterPickerOpen = true;
            Dispatcher.UIThread.RunJobs();

            var picker = window.GetVisualDescendants().OfType<CharacterPicker>().Single();
            var selectedCard = picker.GetVisualDescendants().OfType<Button>()
                .First(b => b.Classes.Contains("dj-card") && b.Classes.Contains("selected"));
            var presenter = selectedCard.GetVisualDescendants().OfType<ContentPresenter>()
                .Single(p => p.Name == "PART_ContentPresenter");

            var expectedGreen = Color.Parse("#FF56F5C4");
            var expectedThickness = new Thickness(1.5);

            Assert.Equal(expectedGreen, Assert.IsAssignableFrom<ISolidColorBrush>(presenter.BorderBrush).Color);
            Assert.Equal(expectedThickness, presenter.BorderThickness);

            ((IPseudoClasses)selectedCard.Classes).Set(":pointerover", true);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expectedGreen, Assert.IsAssignableFrom<ISolidColorBrush>(presenter.BorderBrush).Color);
            Assert.Equal(expectedThickness, presenter.BorderThickness);

            ((IPseudoClasses)selectedCard.Classes).Set(":pressed", true);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expectedGreen, Assert.IsAssignableFrom<ISolidColorBrush>(presenter.BorderBrush).Color);
            Assert.Equal(expectedThickness, presenter.BorderThickness);
        }
        finally
        {
            if (window is MainWindow mw)
                mw.IsExplicitExit = true;
            window?.Close();
            app.Resources.MergedDictionaries.Remove(colors);
            app.Styles.Remove(fluent);
            vm.Dispose();
            app.RequestedThemeVariant = originalTheme;
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    private static string Flatten(char[,] grid)
    {
        var chars = new char[DjPixelAvatarView.GridSize * DjPixelAvatarView.GridSize];
        var idx = 0;
        for (var y = 0; y < DjPixelAvatarView.GridSize; y++)
            for (var x = 0; x < DjPixelAvatarView.GridSize; x++)
                chars[idx++] = grid[y, x];
        return new string(chars);
    }
}
