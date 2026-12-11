namespace TuanRadio.AndroidSpike;

internal sealed class PlaybackRetryBudget
{
    private const long StablePlaybackMs = 30_000;
    private static readonly int[] DelaysMs = [2000, 5000, 10000];
    private long? _playingSinceMs;

    internal int Attempts { get; private set; }

    internal void Reset(bool isPlaying, long nowMs)
    {
        Attempts = 0;
        _playingSinceMs = isPlaying ? nowMs : null;
    }

    internal void OnPlayingChanged(bool isPlaying, long nowMs)
    {
        if (isPlaying)
        {
            _playingSinceMs ??= nowMs;
            return;
        }

        if (_playingSinceMs is { } sinceMs && nowMs - sinceMs >= StablePlaybackMs)
            Attempts = 0;

        _playingSinceMs = null;
    }

    internal int? NextDelayMs(long nowMs)
    {
        // Media3 can report the error before its isPlaying=false event.
        OnPlayingChanged(false, nowMs);
        return Attempts < DelaysMs.Length ? DelaysMs[Attempts++] : null;
    }
}
