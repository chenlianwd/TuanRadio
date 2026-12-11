using Android.Content;
using Android.Runtime;
using AndroidX.Core.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.Session;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Google.Common.Util.Concurrent;
using Button = Avalonia.Controls.Button;
using MediaController = AndroidX.Media3.Session.MediaController;

namespace TuanRadio.AndroidSpike;

internal sealed class PlaybackView : UserControl
{
    private readonly TextBox _url = new() { Watermark = "每行一个 HTTPS 音频地址", AcceptsReturn = true };
    private readonly TextBlock _urlError = new()
    {
        Text = "请为每一行输入有效的 HTTPS 音频地址",
        IsVisible = false,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _status = new() { Text = "正在连接播放服务", TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<Button> _controls = [];
    private readonly Button _toggle;
    private IListenableFuture? _connection;
    private MediaController? _controller;

    public PlaybackView()
    {
        var playTone = AddButton("播放内置测试音", () => PlayQueue([SpikeMedia.BundledTone], repeat: false));
        var playNetwork = AddButton("播放 HTTPS 连播队列", PlayNetworkQueue);
        var insert = AddButton("下一首插播测试音", InsertTone);
        _toggle = AddButton("播放 / 暂停", TogglePlayback);
        var previous = AddButton("上一首", () => _controller?.SeekToPreviousMediaItem());
        var next = AddButton("下一首", () => _controller?.SeekToNextMediaItem());
        var speed = AddButton("切换 1× / 1.5×", ToggleSpeed);
        var stop = AddButton("停止", StopPlayback);
        _url.TextChanged += (_, _) => _urlError.IsVisible = false;
        _timer.Tick += (_, _) => UpdatePlaybackStatus();

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(24, 48, 24, 32),
                MaxWidth = 480,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "TuanRadio", FontSize = 28, FontWeight = FontWeight.Bold },
                    playTone,
                    _url,
                    _urlError,
                    playNetwork,
                    insert,
                    new WrapPanel { Children = { previous, _toggle, next } },
                    new WrapPanel { Children = { speed, stop } },
                    _status
                }
            }
        };
    }

    internal void Connect()
    {
        if (_connection is not null)
            return;

        _status.Text = "正在连接播放服务";
        try
        {
            var context = Android.App.Application.Context;
            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(PlaybackService)));
            using var token = new SessionToken(context, component);
            using var builder = new MediaController.Builder(context, token);
            var connection = builder.BuildAsync() ?? throw new InvalidOperationException("Media3 returned no future.");
            _connection = connection;
            connection.AddListener(new Java.Lang.Runnable(() => ControllerReady(connection)),
                ContextCompat.GetMainExecutor(context));
        }
        catch (Exception error) when (error is Java.Lang.RuntimeException or InvalidOperationException)
        {
            Disconnect();
            _status.Text = $"连接播放服务失败（{error.GetType().Name}）";
        }
    }

    internal void Disconnect()
    {
        _timer.Stop();
        var connection = _connection;
        _connection = null;
        _controller = null;
        SetControlsEnabled(false);

        if (connection is not null)
            MediaController.ReleaseFuture(connection);
    }

    private void ControllerReady(IListenableFuture connection)
    {
        if (!ReferenceEquals(_connection, connection))
            return;

        try
        {
            _controller = connection.Get()?.JavaCast<MediaController>()
                ?? throw new InvalidOperationException("Media3 returned no controller.");
            SetControlsEnabled(true);
            _timer.Start();
            UpdatePlaybackStatus();
        }
        catch (Exception error) when (error is Java.Lang.Throwable or InvalidOperationException)
        {
            Disconnect();
            _status.Text = $"连接播放服务失败（{error.GetType().Name}）";
        }
    }

    private Button AddButton(string title, Action action)
    {
        var button = new Button { Content = title, IsEnabled = false };
        button.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception error) when (error is Java.Lang.RuntimeException or InvalidOperationException)
            {
                _status.Text = $"播放操作失败（{error.GetType().Name}）";
                Android.Util.Log.Warn(PlaybackObserver.LogTag, $"播放操作失败（{error.GetType().Name}）");
            }
        };
        _controls.Add(button);
        return button;
    }

    private void SetControlsEnabled(bool enabled)
    {
        foreach (var button in _controls)
            button.IsEnabled = enabled;
    }

    private void PlayNetworkQueue()
    {
        var queue = SpikeMedia.ParseQueue(_url.Text);
        _urlError.IsVisible = queue.Length == 0;
        if (queue.Length != 0)
            PlayQueue(queue.Select(uri => uri.AbsoluteUri).ToArray(), repeat: true);
    }

    private void PlayQueue(string[] locations, bool repeat)
    {
        if (_controller is not { IsConnected: true } controller)
            return;

        _urlError.IsVisible = false;
        var items = new List<MediaItem>(locations.Length);
        try
        {
            for (var index = 0; index < locations.Length; index++)
                items.Add(BuildMediaItem(locations[index], repeat ? null : "内置测试音"));

            controller.SetMediaItems(items);
            controller.RepeatMode = repeat ? SpikeMedia.RepeatAll : SpikeMedia.RepeatOff;
            controller.Prepare();
            controller.Play();
        }
        finally
        {
            foreach (var item in items)
                item.Dispose();
        }
    }

    private void InsertTone()
    {
        if (_controller is not { IsConnected: true, MediaItemCount: > 0 } controller)
            return;

        using var item = BuildMediaItem(SpikeMedia.BundledTone, "插播测试音");
        controller.AddMediaItem(controller.CurrentMediaItemIndex + 1, item);
    }

    private static MediaItem BuildMediaItem(string location, string? title)
    {
        using var builder = new MediaItem.Builder();
        builder.SetUri(location);
        builder.SetMediaId(Guid.NewGuid().ToString("N"));
        if (title is not null)
        {
            using var metadataBuilder = new MediaMetadata.Builder();
            metadataBuilder.SetTitle(title);
            using var metadata = metadataBuilder.Build();
            builder.SetMediaMetadata(metadata);
        }

        return builder.Build() ?? throw new InvalidOperationException("Media3 could not create the media item.");
    }

    private void TogglePlayback()
    {
        if (_controller is not { IsConnected: true, MediaItemCount: > 0 } controller)
            return;

        if (SpikeMedia.ShouldPause(controller.PlayWhenReady, controller.PlaybackState))
        {
            controller.Pause();
            return;
        }

        if (controller.PlaybackState == SpikeMedia.Idle)
            controller.Prepare();
        else if (controller.PlaybackState == SpikeMedia.Ended)
            controller.SeekToDefaultPosition();

        controller.Play();
    }

    private void ToggleSpeed()
    {
        if (_controller is { IsConnected: true } controller)
            controller.SetPlaybackSpeed(controller.PlaybackParameters?.Speed > 1 ? 1f : 1.5f);
    }

    private void StopPlayback()
    {
        if (_controller is not { IsConnected: true } controller)
            return;

        controller.Stop();
        controller.ClearMediaItems();
    }

    private void UpdatePlaybackStatus()
    {
        if (_controller is not { IsConnected: true } controller)
        {
            Disconnect();
            _status.Text = "播放服务已断开";
            return;
        }

        var playbackState = controller.PlaybackState;
        _toggle.Content = SpikeMedia.ShouldPause(controller.PlayWhenReady, playbackState) ? "暂停" : "播放";
        using var error = controller.PlayerError;
        var state = error is not null ? $"播放失败（{error.ErrorCode}）" : playbackState switch
        {
            SpikeMedia.Buffering => "正在缓冲",
            SpikeMedia.Ended => "播放完成",
            SpikeMedia.Ready when controller.IsPlaying => $"播放中 · {TimeSpan.FromMilliseconds(controller.CurrentPosition):m\\:ss}",
            SpikeMedia.Ready => "播放暂停",
            _ => "等待播放"
        };

        var title = controller.MediaMetadata?.Title?.ToString();
        if (string.IsNullOrWhiteSpace(title))
            title = $"HTTPS 音频 {controller.CurrentMediaItemIndex + 1}";

        _status.Text = controller.MediaItemCount == 0 ? state :
            $"{controller.CurrentMediaItemIndex + 1}/{controller.MediaItemCount} · {title}\n{state}";
    }
}
