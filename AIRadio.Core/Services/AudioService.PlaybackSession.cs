using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

public partial class AudioService
{
    private sealed record SessionStart(Track Track, long PositionMs);
    private SessionStart? _sessionStart;

    internal bool HasRestoredPlayback => Volatile.Read(ref _sessionStart) is not null;
    internal event Action<Track>? RestoredPlaybackUnavailable;

    internal long TrackSelectionVersion
    {
        get { lock (_playbackIntentGate) return _trackSelectionVersion; }
    }

    internal PlaybackSessionSnapshot CapturePlaybackSession()
    {
        lock (_playbackIntentGate)
        lock (_playerOperationGate)
        lock (_contextGate)
        {
            var current = CurrentTrack;
            var queue = new List<PlaybackSessionTrack>(_playbackQueue.Count);
            var played = new List<int>();
            var currentIndex = -1;
            var priority = 0;
            for (var i = 0; i < _playbackQueue.Count; i++)
            {
                var entry = _playbackQueue[i];
                if (PlaybackSessionTrack.Capture(entry.Track) is not { } saved)
                    continue;
                if (i <= _playbackQueueIndex)
                    currentIndex = queue.Count;
                else if (i - _playbackQueueIndex <= _playNextPendingCount)
                    priority++;
                if (_contextShufflePlayed.Contains(entry))
                    played.Add(queue.Count);
                queue.Add(saved);
            }

            var position = current is null || current.IsLiveStream || _currentState == PlaybackState.Ended
                ? 0 : GetLastKnownPositionMs();
            return new PlaybackSessionSnapshot(
                PlaybackSessionSnapshot.CurrentVersion, PlaybackSessionTrack.Capture(current), position, queue.ToArray(),
                currentIndex, _playbackContextName, _repeatMode, _shuffle, played.ToArray(), priority);
        }
    }

    internal bool TryRestorePlaybackSession(PlaybackSessionSnapshot session)
    {
        lock (_playbackIntentGate)
        lock (_playerOperationGate)
        lock (_contextGate)
        lock (_playlistGate)
        {
            if (IsDisposed || _playbackIntentVersion != 0 || _trackSelectionVersion != 0 ||
                _playlist.Count != 0 || _playbackQueue.Count != 0)
                return false;

            var current = session.Current?.CreateTrack();
            var playedIndices = (session.PlayedQueueIndices ?? []).ToHashSet();
            // Create a distinct entry per slot so repeated songs keep their place in the queue.
            for (var i = 0; i < session.Queue.Length; i++)
            {
                if (session.Queue[i]?.CreateTrack() is not { } track)
                    continue;
                if (i == session.QueueIndex && current is not null && current.SourceId == track.SourceId)
                    track = current;
                var entry = new PlaybackQueueEntry(track);
                _playbackQueue.Add(entry);
                if (i <= session.QueueIndex)
                    _playbackQueueIndex = _playbackQueue.Count - 1;
                if (playedIndices.Contains(i))
                    _contextShufflePlayed.Add(entry);
            }

            if (current is null && _playbackQueue.Count == 0)
                return false;
            _playbackContextName = session.QueueName ?? string.Empty;
            _playNextPendingCount = Math.Clamp(session.PriorityQueueCount, 0,
                _playbackQueue.Count - _playbackQueueIndex - 1);
            _repeatMode = session.RepeatMode is "radio" or "list" or "single" or "none" ? session.RepeatMode : "radio";
            _shuffle = session.IsShuffled;
            if (current is not null)
            {
                _playlist.Add(current);
                if (current.IsLiveStream)
                    _transientContextTracks.Add(current);
                _currentIndex = 0;
                var position = NormalizeSessionPosition(current, session.PositionMs);
                Volatile.Write(ref _sessionStart, new SessionStart(current, position));
                Interlocked.Exchange(ref _lastPositionMs, position);
            }
        }

        NotifyTrackChanged();
        _positionChangedSubject.OnNext(CurrentPosition);
        return true;
    }

    private static long NormalizeSessionPosition(Track track, long position)
    {
        if (track.IsLiveStream || position <= 0 ||
            (track.Duration > TimeSpan.Zero && position >= track.Duration.TotalMilliseconds))
            return 0;
        return Math.Min(position, TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond);
    }
}
