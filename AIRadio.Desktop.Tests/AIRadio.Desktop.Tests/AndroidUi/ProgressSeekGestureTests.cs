using AIRadio.Android.UI;
using AIRadio.Desktop.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

public sealed class ProgressSeekGestureTests
{
    [AvaloniaTheory]
    [InlineData("release")]
    [InlineData("lost")]
    [InlineData("change")]
    [InlineData("changeBeforeRelease")]
    public void OnlyReleaseOnOriginalTrackCommits(string scenario)
    {
        var track = new Track();
        var slider = new Slider();
        var theme = new FluentTheme();
        Application.Current!.Styles.Add(theme);
        var window = new Window { Width = 320, Height = 80, Content = slider };
        var results = new List<bool>();
        double preview = -1;
        var gesture = new ProgressSeekGesture(slider, () => track, x => preview = x, results.Add);
        IPointer? pointer = null;
        window.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var y = slider.TranslatePoint(new Point(0, slider.Bounds.Height / 2), window)!.Value.Y;
            window.MouseMove(new Point(50, y));
            window.MouseDown(new Point(50, y), MouseButton.Left);
            Assert.NotNull(pointer);
            Assert.True(gesture.IsActive);
            Assert.Same(slider, pointer!.Captured);
            window.MouseMove(new Point(100, y));
            Assert.Equal(100, preview, 1);
            if (scenario == "lost")
                pointer.Capture(window);
            if (scenario is "change" or "changeBeforeRelease")
                track = new Track();
            if (scenario == "change")
                gesture.CancelIfTrackChanged();
            if (scenario is "lost" or "change")
                Assert.False(gesture.IsActive);
            window.MouseUp(new Point(140, y), MouseButton.Left);
            Assert.False(gesture.IsActive);
            Assert.Equal(scenario == "release", Assert.Single(results));
            if (scenario == "release")
                Assert.Equal(140, preview, 1);
        }
        finally
        {
            window.Close();
            Application.Current!.Styles.Remove(theme);
        }
    }
}
