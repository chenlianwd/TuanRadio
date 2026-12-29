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
