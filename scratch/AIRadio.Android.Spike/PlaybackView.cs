using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;

namespace TuanRadio.AndroidSpike;

internal sealed class PlaybackView : UserControl
{
    private const string BundledTone = "asset:///s0-tone.wav";
    private const int BufferingState = 2;
    private const int ReadyState = 3;
    private const int EndedState = 4;
    private readonly TextBox _url = new() { Watermark = "https://…/sample.mp3" };
    private readonly TextBlock _urlError = new()
    {
        Text = "请输入有效的 HTTPS 音频地址",
        IsVisible = false,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _status = new() { Text = "等待播放", TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private IExoPlayer? _player;

    public PlaybackView()
    {
        var playTone = new Button { Content = "播放内置测试音" };
        playTone.Click += (_, _) => Play(BundledTone);
        var playNetwork = new Button { Content = "播放 HTTPS 音频" };
        playNetwork.Click += (_, _) => PlayNetworkAudio();
        _url.TextChanged += (_, _) => _urlError.IsVisible = false;
        var stop = new Button { Content = "停止" };
        stop.Click += (_, _) => StopPlayback();
        _timer.Tick += (_, _) => UpdatePlaybackStatus();

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(24, 48, 24, 32),
                MaxWidth = 420,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "TuanRadio", FontSize = 28, FontWeight = FontWeight.Bold },
                    playTone,
                    _url,
                    _urlError,
                    playNetwork,
                    stop,
                    _status
                }
            }
        };
    }

    private void PlayNetworkAudio()
    {
        if (!Uri.TryCreate(_url.Text?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0)
        {
            _urlError.IsVisible = true;
            return;
        }

        Play(uri.AbsoluteUri);
    }

    private void Play(string location)
    {
        StopPlayback();
        _urlError.IsVisible = false;

        try
        {
            using var builder = new ExoPlayerBuilder(Android.App.Application.Context);
            builder.SetAudioAttributes(AudioAttributes.Default, true);
            builder.SetHandleAudioBecomingNoisy(true);
            var player = builder.Build();
            if (player is null)
            {
                _status.Text = "Media3 未能创建播放器";
                return;
            }

            _player = player;

            using var media = MediaItem.FromUri(location);
            player.SetMediaItem(media);
            player.Prepare();
            player.Play();
            _status.Text = "正在准备音频";
            _timer.Start();
        }
        catch (Java.Lang.RuntimeException exception)
        {
            ReleasePlayer();
            _status.Text = $"Media3 初始化失败（{exception.GetType().Name}）";
        }
    }

    private void UpdatePlaybackStatus()
    {
        if (_player is not { } player)
            return;

        using var error = player.PlayerError;
        if (error is not null)
        {
            _status.Text = $"Media3 播放失败（{error.ErrorCode}）";
            ReleasePlayer();
        }
        else if (player.PlaybackState == EndedState)
        {
            _status.Text = "播放完成";
            ReleasePlayer();
        }
        else if (player.IsPlaying)
        {
            _status.Text = $"Media3 播放中 · {TimeSpan.FromMilliseconds(player.CurrentPosition):m\\:ss}";
        }
        else if (player.PlaybackState == BufferingState)
        {
            _status.Text = "正在缓冲";
        }
        else if (player.PlaybackState == ReadyState)
        {
            _status.Text = "播放暂停";
        }
    }

    internal void StopPlayback()
    {
        ReleasePlayer();
        _status.Text = "等待播放";
    }

    private void ReleasePlayer()
    {
        _timer.Stop();
        if (_player is not { } player)
            return;

        _player = null;
        try
        {
            player.Release();
        }
        catch (Java.Lang.RuntimeException exception)
        {
            Android.Util.Log.Warn("TuanRadioS0", $"释放 Media3 播放器失败（{exception.GetType().Name}）");
        }
        finally
        {
            player.Dispose();
        }
    }
}
