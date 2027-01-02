using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class ListeningQueuePanelTests
{
    [AvaloniaFact]
    public async Task DiagnosticsShowReportedUsageAndGeneratedPicksInBothLanguages()
    {
        var directory = Directory.CreateTempSubdirectory();
        var previous = AppLanguage.Current;
        var window = new Window { Width = 320, Height = 640 };
        try
        {
            AppLanguage.Apply("en");
            using var client = new System.Net.Http.HttpClient();
            var llm = new LLMService(client);
            using var response = System.Text.Json.JsonDocument.Parse("""
                {"usage":{"input_tokens":123,"output_tokens":42,"cost_usd":0.03}}
                """);
            llm.RecordUsage(response.RootElement);
            var search = new Mock<IMusicSearchService>();
            search.Setup(s => s.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(
                [new OnlineTrack { Id = "audius:a", Source = "audius", Title = "One", Artist = "Ada" }]);
            search.Setup(s => s.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/a");
            var station = new RecommendationService(llm, search.Object);
            await station.CreateProgramAsync(new() { SkipLlm = true });
            var workspace = new LibraryWorkspace(new FixedAppPaths(directory.FullName), Mock.Of<IAudioService>(),
                station, () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
            using var panel = new ListeningPanel(workspace);
            window.Content = new ScrollViewer { Content = panel };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            panel.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Playback diagnostics"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string Text()
            {
                Dispatcher.UIThread.RunJobs();
                return string.Join(" / ", panel.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text));
            }
            Assert.Contains("1 playable", Text());
            Assert.Contains("123 input, 42 output tokens", Text());
            Assert.Contains("USD cost reported for 1", Text());
            AppLanguage.Apply("zh");
            panel.ApplyLanguage();
            Assert.Contains("1 首可播", Text());
            Assert.Contains("输入 123，输出 42", Text());
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(previous);
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task ExploreFiltersFavoritesAndNavigatesAlbumsWithoutPlayback()
    {
        var directory = Directory.CreateTempSubdirectory();
        var previous = AppLanguage.Current;
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.Playlist).Returns([]);
        audio.SetupGet(a => a.PlaybackQueue).Returns([]);
        var favorite = new LibrarySong("audius:1", "One", "Ada", "First", 60000, null, null, null);
        var other = favorite with { Id = "audius:2", Title = "Two" };
        var data = LibraryBundle.Empty with { Favorites = [favorite], Lists = [new("Mix", [other])] };
        var workspace = new LibraryWorkspace(new FixedAppPaths(directory.FullName), audio.Object,
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(data), (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        var window = new Window { Width = 340, Height = 650 };
        try
        {
            AppLanguage.Apply("en");
            using var panel = new ListeningPanel(workspace);
            window.Content = new ScrollViewer { Content = panel };
            window.Show();
            IEnumerable<Button> Buttons(string caption) => panel.GetVisualDescendants().OfType<Button>()
                .Where(b => Equals(b.Content, caption));
            void Click(string caption)
            {
                Buttons(caption).Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            Dispatcher.UIThread.RunJobs();
            Click("Explore library");
            var deadline = Environment.TickCount64 + 5000;
            while (!Buttons("Albums").Any() && Environment.TickCount64 < deadline)
            {
                await Task.Delay(10);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(Buttons("Albums").Any(), string.Join(" / ",
                panel.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text)));
            Click("Albums");
            Click("First · Ada · 2");
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "First · Ada · 2 tracks on this device");
            AppLanguage.Apply("zh");
            panel.ApplyLanguage();
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "First · Ada · 本机收录 2 首");
            AppLanguage.Apply("en");
            panel.ApplyLanguage();
            Assert.Equal(2, Buttons("Related").Count());
            Click("← Back");
            panel.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Click("First · Ada · 1");
            Assert.Single(Buttons("Related"));
            panel.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, Buttons("Related").Count());
            Assert.Single(Buttons("← Back"));
            panel.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Single(Buttons("Related"));
            Click("← Back");
            Assert.Single(Buttons("First · Ada · 1"));
            audio.Verify(a => a.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string>()), Times.Never);
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(previous);
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public void QueueCopyKeepsSelectionAcrossPagesAndPlaysOnlyOnExplicitRequest()
    {
        var directory = Directory.CreateTempSubdirectory();
        var previous = AppLanguage.Current;
        var originals = Enumerable.Range(1, 21).Select(i => new OnlineTrack
        {
            Id = $"audius:{i}", Title = $"Song {i}", Artist = "Artist", DurationMs = 60000
        }.ToTrack("")).ToList();
        originals.Add(originals[0]);
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.PlaybackQueue).Returns(originals);
        var workspace = new LibraryWorkspace(new FixedAppPaths(directory.FullName), audio.Object,
            new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>()),
            () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        var window = new Window { Width = 340, Height = 650 };
        try
        {
            AppLanguage.Apply("en");
            using var panel = new ListeningPanel(workspace);
            window.Content = new ScrollViewer { Content = panel };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            void Click(string caption)
            {
                panel.GetVisualDescendants().OfType<Button>().Single(b => Equals(caption, b.Content))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            Click("Queue & picks");
            Assert.Single(panel.GetVisualDescendants().OfType<TextBlock>(), t =>
                t.Text?.Contains("remember this artist", StringComparison.OrdinalIgnoreCase) == true);
            Click("Edit queue copy");
            Click("Deduplicate");
            Assert.Equal(20, panel.GetVisualDescendants().OfType<CheckBox>().Count());
            panel.GetVisualDescendants().OfType<CheckBox>().ElementAt(1).IsChecked = true;
            Click("Next");
            Assert.Single(panel.GetVisualDescendants().OfType<CheckBox>()).IsChecked = true;
            Click("Move to top");
            audio.Verify(a => a.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string>()), Times.Never);
            Click("Play copy");
            audio.Verify(a => a.StartPlaybackContext(It.Is<IEnumerable<Track>>(tracks =>
                tracks.Count() == 21 && tracks.First().SourceId == "audius:2" &&
                tracks.ElementAt(1).SourceId == "audius:21"), 0, false, "Queue copy"), Times.Once);
            Assert.Equal(22, originals.Count);
            Assert.Equal("audius:1", originals[0].SourceId);
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(previous);
            directory.Delete(true);
        }
    }
}
