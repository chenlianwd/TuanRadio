using System.Reactive.Subjects;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class TrayIconServiceTests
{
    [AvaloniaFact]
    public async Task BackgroundTrackChange_UpdatesTrayWithoutInterruptingPlayback()
    {
        using var changes = new Subject<Track?>();
        using var icon = new TrayIcon();
        using var binding = TrayIconService.BindToolTip(changes, icon);
        await Task.Run(() => changes.OnNext(new Track { Title = "下一首", Artist = "歌手" }));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("TuanRadio FM - 下一首 · 歌手", icon.ToolTipText);

        await Task.Run(() => changes.OnNext(null));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("TuanRadio FM", icon.ToolTipText);
    }

    [AvaloniaFact]
    public async Task RapidBackgroundChanges_EndOnTheLatestTrack()
    {
        using var changes = new Subject<Track?>();
        using var icon = new TrayIcon();
        using var binding = TrayIconService.BindToolTip(changes, icon);
        await Task.Run(() =>
        {
            for (var i = 1; i <= 20; i++)
                changes.OnNext(new Track { Title = $"曲目{i}", Artist = "歌手" });
        });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("TuanRadio FM - 曲目20 · 歌手", icon.ToolTipText);
    }

    [AvaloniaFact]
    public void NotificationQueuedBeforeDispose_DoesNotReachTheDisposedIcon()
    {
        using var changes = new Subject<Track?>();
        using var icon = new TrayIcon { ToolTipText = "TuanRadio FM" };
        var binding = TrayIconService.BindToolTip(changes, icon);
        using var queued = new ManualResetEventSlim();
        // 界面线程停在这里、不派发：通知只能排进队列，排好了才往下走
        Task.Run(() =>
        {
            changes.OnNext(new Track { Title = "退出前的最后一首", Artist = "歌手" });
            queued.Set();
        });
        Assert.True(queued.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal("TuanRadio FM", icon.ToolTipText);
        // 通知在队列里、还没派发：此时退出，之后界面线程才处理到它
        binding.Dispose();
        icon.Dispose();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("TuanRadio FM", icon.ToolTipText);
    }
}
