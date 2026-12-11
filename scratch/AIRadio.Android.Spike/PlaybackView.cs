using Android.Content;
using Android.Runtime;
using AndroidX.Core.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.Session;
using Avalonia;
using Avalonia.Automation;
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
    private readonly VisualStagePanel _visualStage = new();
    private readonly InputAndListStagePanel _inputAndListStage = new() { IsVisible = false };
    private readonly ScrollViewer _playbackPage;
    private readonly Button _tabPlaybackButton;
    private readonly Button _tabInputButton;
    private readonly TextBox _url = new() { Watermark = "每行一个 HTTPS 音频地址", AcceptsReturn = true };
    private readonly TextBlock _urlError = new()
    {
        Text = "请为每一行输入有效的 HTTPS 音频地址",
        IsVisible = false,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _status = new() { Text = "正在连接播放服务", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _narrationStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<Button> _controls = [];
    private readonly Button _toggle;
    private IListenableFuture? _connection;
    private MediaController? _controller;
    private string? _narrationCommandError;
    private int _narrationCommandVersion;
    private bool _isForeground = true;
    private bool _showingInputTab;

    public PlaybackView()
    {
        var playTone = AddButton("播放内置测试音", () => PlayQueue([SpikeMedia.BundledTone], repeat: false));
        var playBed = AddButton("播放串场测试伴奏", () => PlayQueue([SpikeMedia.NarrationBed], repeat: false, "串场测试伴奏"));
        var playNetwork = AddButton("播放 HTTPS 连播队列", PlayNetworkQueue);
        var insert = AddButton("下一首插播测试音", InsertTone);
        _toggle = AddButton("播放 / 暂停", TogglePlayback);
        var previous = AddButton("上一首", () => _controller?.SeekToPreviousMediaItem());
        var next = AddButton("下一首", () => _controller?.SeekToNextMediaItem());
        var speed = AddButton("切换 1× / 1.5×", ToggleSpeed);
        var stop = AddButton("停止", StopPlayback);
        var sampleVoice = AddButton("播放内置串场", () => SendNarrationCommand(PlaybackService.SampleNarration));
        var edgeVoice = AddButton("合成 Edge TTS 串场", () => SendNarrationCommand(PlaybackService.EdgeNarration));
        var cancelVoice = AddButton("取消串场", () => SendNarrationCommand(PlaybackService.CancelNarration));
        _url.TextChanged += (_, _) => _urlError.IsVisible = false;
        _timer.Tick += (_, _) => UpdatePlaybackStatus();

        _tabPlaybackButton = new Button { Content = "播放与视觉 (S0–S5)", Margin = new Thickness(0, 0, 8, 6) };
        AutomationProperties.SetName(_tabPlaybackButton, "切换到播放与视觉性能页面");
        _tabPlaybackButton.Click += (_, _) => SelectTab(showInputTab: false);

        _tabInputButton = new Button { Content = "输入与列表 (S7)", Margin = new Thickness(0, 0, 8, 6) };
        AutomationProperties.SetName(_tabInputButton, "切换到输入法与长列表页面");
        _tabInputButton.Click += (_, _) => SelectTab(showInputTab: true);

        var topBar = new StackPanel
        {
            Margin = new Thickness(16, 36, 16, 4),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "TuanRadio", FontSize = 24, FontWeight = FontWeight.Bold },
                new WrapPanel { Children = { _tabPlaybackButton, _tabInputButton } },
            }
        };

        _playbackPage = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(16, 8, 16, 32),
                MaxWidth = 480,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Spacing = 16,
                Children =
                {
                    _visualStage,
                    playTone,
                    _url,
                    _urlError,
                    playNetwork,
                    insert,
                    new WrapPanel { Children = { previous, _toggle, next } },
                    new WrapPanel { Children = { speed, stop } },
                    _status,
                    playBed,
                    new WrapPanel { Children = { sampleVoice, edgeVoice, cancelVoice } },
                    _narrationStatus
                }
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
        };
        Grid.SetRow(topBar, 0);
        Grid.SetRow(_playbackPage, 1);
        Grid.SetRow(_inputAndListStage, 1);
        root.Children.Add(topBar);
        root.Children.Add(_playbackPage);
        root.Children.Add(_inputAndListStage);

        Content = root;
        UpdateRootBackground(root);
        ActualThemeVariantChanged += (_, _) => UpdateRootBackground(root);
        SelectTab(showInputTab: false);
    }

    private static readonly SolidColorBrush DarkPageBackground = new(Color.Parse("#12151E"));
    private static readonly SolidColorBrush LightPageBackground = new(Color.Parse("#F6F7FB"));

    private void UpdateRootBackground(Grid root)
        => root.Background = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
            ? DarkPageBackground
            : LightPageBackground;

    internal void SetForegroundActive(bool active)
    {
        _isForeground = active;
        _visualStage.SetForegroundActive(_isForeground && !_showingInputTab);
    }

    private void SelectTab(bool showInputTab)
    {
        _showingInputTab = showInputTab;
        _playbackPage.IsVisible = !showInputTab;
        _inputAndListStage.IsVisible = showInputTab;
        _tabPlaybackButton.FontWeight = showInputTab ? FontWeight.Normal : FontWeight.Bold;
        _tabInputButton.FontWeight = showInputTab ? FontWeight.Bold : FontWeight.Normal;
        _visualStage.SetForegroundActive(_isForeground && !_showingInputTab);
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
        _narrationCommandError = null;
        _narrationStatus.Text = null;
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

    private void PlayQueue(string[] locations, bool repeat, string? title = null)
    {
        if (_controller is not { IsConnected: true } controller)
            return;

        _urlError.IsVisible = false;
        var items = new List<MediaItem>(locations.Length);
        try
        {
            for (var index = 0; index < locations.Length; index++)
                items.Add(BuildMediaItem(locations[index], repeat ? null : title ?? "内置测试音"));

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

    private void SendNarrationCommand(string action)
    {
        if (_controller is not { IsConnected: true } controller)
            return;

        using var command = new SessionCommand(action, Android.OS.Bundle.Empty);
        _narrationCommandError = null;
        var version = ++_narrationCommandVersion;
        var future = controller.SendCustomCommand(command, Android.OS.Bundle.Empty);
        if (future is null)
        {
            _narrationCommandError = "串场请求失败";
            return;
        }

        future.AddListener(new Java.Lang.Runnable(() =>
        {
            if (version != _narrationCommandVersion || !ReferenceEquals(controller, _controller))
                return;

            try
            {
                using var response = future.Get()?.JavaCast<SessionResult>();
                _narrationCommandError = response?.ResultCode switch
                {
                    SessionResult.ResultSuccess => null,
                    SessionResult.ResultErrorInvalidState => "请先播放测试伴奏或 HTTPS 音乐",
                    _ => "串场请求失败"
                };
            }
            catch (Java.Lang.Throwable)
            {
                _narrationCommandError = "串场请求失败";
            }
        }), ContextCompat.GetMainExecutor(Android.App.Application.Context));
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
            _ when controller.PlaybackSuppressionReason == SpikeMedia.TransientFocusLoss => "等待音频焦点恢复",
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
        using var extras = controller.SessionExtras;
        var narration = (NarrationState)(extras?.GetInt(PlaybackService.NarrationStateKey) ?? 0);
        _narrationStatus.Text = _narrationCommandError ?? narration switch
        {
            NarrationState.Synthesizing => "正在合成 Edge TTS 串场",
            NarrationState.Preparing => "正在准备串场",
            NarrationState.Playing => "正在播放串场",
            NarrationState.Completed => "串场已播完",
            NarrationState.Cancelled => "串场已取消",
            NarrationState.SynthesisFailed => "Edge TTS 合成失败",
            NarrationState.PlaybackFailed => "串场播放失败",
            _ => null
        };
    }
}
