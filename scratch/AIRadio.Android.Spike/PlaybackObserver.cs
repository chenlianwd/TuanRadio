using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;

namespace TuanRadio.AndroidSpike;

internal sealed class PlaybackObserver : Java.Lang.Object, IPlayerListener
{
    internal const string LogTag = "TuanRadioS1";
    private const int UserRequest = 1;
    private readonly IExoPlayer _player;
    private readonly PlaybackRetryBudget _retryBudget = new();
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly Java.Lang.Runnable _retry;
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };
    private CancellationTokenSource? _probe;
    private bool _probedCurrentItem;
    private string? _retryMediaId;
    private bool _focusSuspended;

    internal bool HasPendingRetry => _retryMediaId is not null;
    internal event Action? PlaybackFailedWhileSuspended;

    internal PlaybackObserver(IExoPlayer player)
    {
        _player = player;
        _retry = new Java.Lang.Runnable(Retry);
    }

    public void OnMediaItemTransition(MediaItem? mediaItem, int reason)
    {
        ResetRetries();
        StopProbe();
        _probedCurrentItem = false;
        if (mediaItem is not null)
            Android.Util.Log.Info(LogTag, $"曲目切换 index={_player.CurrentMediaItemIndex} reason={reason}");

        StartProbe();
    }

    public void OnPlayWhenReadyChanged(bool playWhenReady, int reason)
    {
        if (playWhenReady)
        {
            if (reason == UserRequest && !_focusSuspended)
                ResetRetries();

            StartProbe();
        }
        else
        {
            if (!_focusSuspended)
                CancelRetry();
            StopProbe();
            _probedCurrentItem = false;
        }
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        _retryBudget.OnPlayingChanged(isPlaying, SystemClock.ElapsedRealtime());
        Android.Util.Log.Info(LogTag, $"输出音频 isPlaying={isPlaying}");
    }

    public void OnTracksChanged(Tracks? tracks)
    {
        if (tracks?.Groups is not { } groups)
            return;

        foreach (var item in groups)
        {
            if (item is not Tracks.Group { Type: C.TrackTypeAudio } group)
                continue;

            for (var index = 0; index < group.Length; index++)
            {
                if (!group.IsTrackSelected(index))
                    continue;

                using var format = group.GetTrackFormat(index);
                if (format is not null)
                    Android.Util.Log.Info(LogTag, $"音频 format={format.SampleMimeType ?? "未知"} bitrate={format.Bitrate} sampleRate={format.SampleRate}");
                return;
            }
        }
    }

    public void OnPlayerError(PlaybackException? error)
    {
        if (error is null)
            return;

        Android.Util.Log.Warn(LogTag, $"Media3 播放失败 code={error.ErrorCode}");
        CancelRetry();
        if (!_player.PlayWhenReady && !_focusSuspended)
            return;

        if (IsConnectionError(error) && _player.CurrentMediaItem is { } item &&
            _retryBudget.NextDelayMs(SystemClock.ElapsedRealtime()) is { } delayMs)
        {
            _retryMediaId = item.MediaId;
            if (_handler.PostDelayed(_retry, delayMs))
                return;

            _retryMediaId = null;
        }

        if (_focusSuspended)
            PlaybackFailedWhileSuspended?.Invoke();
        else
            _player.Pause();
    }

    internal void SuspendForAudioFocus() => _focusSuspended = true;

    internal void EndAudioFocusSuspension(bool resumeMusic)
    {
        _focusSuspended = false;
        if (!resumeMusic)
            CancelRetry();
    }

    internal void Stop()
    {
        CancelRetry();
        StopProbe();
        _http.Dispose();
        _retry.Dispose();
        _handler.Dispose();
    }

    private void Retry()
    {
        var retryMediaId = _retryMediaId;
        _retryMediaId = null;
        using var error = _player.PlayerError;
        if (retryMediaId is not null && (_player.PlayWhenReady || _focusSuspended) && _player.PlaybackState == SpikeMedia.Idle &&
            error is not null && IsConnectionError(error) &&
            retryMediaId == _player.CurrentMediaItem?.MediaId)
        {
            Android.Util.Log.Info(LogTag, $"Media3 从当前位置重试 attempt={_retryBudget.Attempts}");
            _player.Prepare();
        }
    }

    private void ResetRetries()
    {
        CancelRetry();
        _retryBudget.Reset(_player.IsPlaying, SystemClock.ElapsedRealtime());
    }

    private void CancelRetry()
    {
        _handler.RemoveCallbacks(_retry);
        _retryMediaId = null;
    }

    private static bool IsConnectionError(PlaybackException error) => error.ErrorCode is
        PlaybackException.ErrorCodeIoNetworkConnectionFailed or PlaybackException.ErrorCodeIoNetworkConnectionTimeout;

    private void StartProbe()
    {
        if (_probedCurrentItem || !_player.PlayWhenReady || CurrentProbeUri() is not { } uri)
            return;

        _probedCurrentItem = true;
        _probe = new CancellationTokenSource();
        _ = ProbeAsync(uri, _player.CurrentMediaItemIndex, _probe.Token);
    }

    private Uri? CurrentProbeUri()
    {
        // The pinned .NET binding exposes Java's local configuration through this legacy alias.
#pragma warning disable CS0618
        return SpikeMedia.ParseHttps(_player.CurrentMediaItem?.PlaybackProperties?.Uri?.ToString());
#pragma warning restore CS0618
    }

    private void StopProbe()
    {
        _probe?.Cancel();
        _probe?.Dispose();
        _probe = null;
    }

    private async Task ProbeAsync(Uri uri, int index, CancellationToken cancellationToken)
    {
        Android.Util.Log.Info(LogTag, $".NET HTTPS 探针开始 index={index}");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            Android.Util.Log.Info(LogTag, $".NET HTTPS 探针响应 index={index} status={(int)response.StatusCode}");
        }
        catch (System.OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
                Android.Util.Log.Warn(LogTag, $".NET HTTPS 探针超时 index={index}");
        }
        catch (HttpRequestException error)
        {
            Android.Util.Log.Warn(LogTag, $".NET HTTPS 探针失败 index={index} error={error.HttpRequestError}");
        }
    }
}

internal sealed class StreamTransferLog : Java.Lang.Object, ITransferListener
{
    public void OnTransferInitializing(IDataSource? source, DataSpec? dataSpec, bool isNetwork) =>
        Log(dataSpec, isNetwork, "请求");

    public void OnTransferStart(IDataSource? source, DataSpec? dataSpec, bool isNetwork) =>
        Log(dataSpec, isNetwork, "开始传输");

    public void OnBytesTransferred(IDataSource? source, DataSpec? dataSpec, bool isNetwork, int bytesTransferred) { }
    public void OnTransferEnd(IDataSource? source, DataSpec? dataSpec, bool isNetwork) { }

    private static void Log(DataSpec? dataSpec, bool isNetwork, string stage)
    {
        if (isNetwork && dataSpec?.Uri?.Scheme == "https")
            Android.Util.Log.Info(PlaybackObserver.LogTag, $"Media3 HTTPS {stage}");
    }
}
