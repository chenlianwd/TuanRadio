namespace TuanRadio.AndroidSpike;

internal static class SpikeMedia
{
    internal const string BundledTone = "asset:///s0-tone.wav";
    internal const string NarrationBed = "asset:///s2-bed.wav";
    internal const int Idle = 1;
    internal const int Buffering = 2;
    internal const int Ready = 3;
    internal const int Ended = 4;
    internal const int RepeatOff = 0;
    internal const int RepeatAll = 2;
    internal const int TransientFocusLoss = 1;

    internal static bool ShouldPause(bool playWhenReady, int playbackState) => playWhenReady && playbackState != Ended;

    internal static Uri? ParseHttps(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length != 0 && uri.UserInfo.Length == 0 ? uri : null;

    internal static bool IsAllowedLocation(string? value) => value is BundledTone or NarrationBed || ParseHttps(value) is not null;

    internal static Uri[] ParseQueue(string? value)
    {
        var lines = value?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        var queue = new Uri[lines.Length];
        for (var index = 0; index < lines.Length; index++)
        {
            if (ParseHttps(lines[index]) is not { } uri)
                return [];

            queue[index] = uri;
        }

        return queue;
    }
}
