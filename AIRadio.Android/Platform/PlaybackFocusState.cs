namespace AIRadio.Android.Platform;

// 仅在主线程使用。系统焦点的临时限制不能覆盖用户或 DJ 最新设置的音量。
internal sealed class PlaybackFocusState
{
    private bool _ducked;
    private bool _suspended;
    public float TargetVolume { get; set; } = 1f;
    public float Volume => _ducked ? Math.Min(TargetVolume, 0.25f) : TargetVolume;

    public void Duck() => _ducked = true;
    internal static bool NeedsPauseNotification(bool playWhenReady, bool buffering) => playWhenReady && buffering;
    public void Suspend() => _suspended = true;

    public void OnPlayRequested() => _suspended = false;

    public bool Gain()
    {
        var resume = _suspended;
        Reset();
        return resume;
    }

    public void Reset()
    {
        _ducked = false;
        _suspended = false;
    }
}
