namespace AIRadio.Android.Platform;

// 仅在主线程使用。系统焦点的临时限制不能覆盖用户或 DJ 最新设置的音量。
internal sealed class PlaybackFocusState
{
    private bool _ducked;
    private bool _suspended;
    private bool _callSuspended;
    public float TargetVolume { get; set; } = 1f;
    public float Volume => _ducked ? Math.Min(TargetVolume, 0.25f) : TargetVolume;

    public void Duck() => _ducked = true;
    internal static bool NeedsPauseNotification(bool playWhenReady, bool buffering) => playWhenReady && buffering;
    public bool WaitingForCallEnd => _callSuspended;
    public bool PendingResume => _suspended || _callSuspended;
    public void Suspend() => _suspended = true;
    public void SuspendForCall() => _callSuspended = true;

    public void OnPlayRequested() => _suspended = _callSuspended = false;

    public bool EndCall(bool? callActive = false)
    {
        if (callActive != false) return false;
        var resume = _callSuspended && !_suspended;
        _callSuspended = false;
        return resume;
    }

    public bool Gain(bool? callActive = false)
    {
        // 焦点恢复可能先于通话模式通知。只有原本等待恢复的播放才需要延后。
        // 读取失败或模式仍在切换时，等下一次确认已恢复正常再续播。
        if (callActive != false && _suspended)
            _callSuspended = true;
        var resume = _suspended && !_callSuspended;
        _ducked = false;
        _suspended = false;
        return resume;
    }

    public void Reset()
    {
        _ducked = false;
        _suspended = false;
        _callSuspended = false;
    }
}
