using AIRadio.Android.UI;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

public sealed class MiniPlayerButtonTests
{
    [AvaloniaTheory]
    [InlineData(100, 100, 0, 0)]
    [InlineData(20, 20, 0, -1)]
    [InlineData(200, 200, 0, 1)]
    [InlineData(20, 100, 0, null)]
    [InlineData(80, 80, 0, null)]
    [InlineData(20, 20, 45, null)]
    [InlineData(20, 20, 0, null, true)]
    public void ActivationRequiresAnUninterruptedTapOrSwipe(int x, int end, int dy, int? expected, bool cancel = false)
    {
        var theme = new FluentTheme();
        Application.Current!.Styles.Add(theme);
        var button = new MiniPlayerButton(new TextBlock { Text = "Track" }, new Border());
        var window = new Window { Width = 260, Height = 56, Content = button };
        var actions = new List<int>();
        button.Click += (_, _) => actions.Add(0);
        button.Swiped += actions.Add;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.MouseMove(new Point(100, 28));
            window.MouseDown(new Point(100, 28), MouseButton.Left);
            window.MouseMove(new Point(x, 28 + dy));
            if (cancel) button.EndGesture();
            window.MouseUp(new Point(end, 28 + dy), MouseButton.Left);
            if (expected == null) Assert.Empty(actions);
            else Assert.Equal(expected, Assert.Single(actions));
        }
        finally
        {
            window.Close();
            Application.Current!.Styles.Remove(theme);
        }
    }

    [AvaloniaFact]
    public void ProgressClampsAndLiveStreamsHideIt()
    {
        var fallback = new Border();
        var button = new MiniPlayerButton(new TextBlock(), fallback);
        var content = Assert.IsType<Grid>(button.Content);
        var bar = Assert.Single(content.GetVisualDescendants().OfType<Border>(), b => b.RenderTransform is ScaleTransform);
        var fill = Assert.IsType<ScaleTransform>(bar.RenderTransform);
        button.SetPosition(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(24));
        Assert.Equal(0.5, fill.ScaleX);
        button.SetPosition(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(24));
        Assert.Equal(1, fill.ScaleX);
        button.SetPosition(TimeSpan.FromSeconds(30), TimeSpan.Zero);
        Assert.False(Assert.IsType<Border>(bar.GetVisualParent()).IsVisible);
        Assert.Equal(0, fill.ScaleX);
    }

    [AvaloniaFact]
    public void InvalidAndClearedArtworkRestoreTheNote()
    {
        var fallback = new Border();
        var button = new MiniPlayerButton(new TextBlock(), fallback);
        using var bitmap = new SkiaSharp.SKBitmap(8, 16);
        bitmap.Erase(SkiaSharp.SKColors.Navy);
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        button.ShowCover(bytes);
        Assert.False(fallback.IsVisible);
        button.ShowCover([0, 1, 2]);
        Assert.True(fallback.IsVisible);
        button.ShowCover(bytes);
        Assert.False(fallback.IsVisible);
        button.Reset();
        Assert.True(fallback.IsVisible);
    }
}
