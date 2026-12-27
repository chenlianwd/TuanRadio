using System.Runtime.CompilerServices;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

internal static class PlaybackStress
{
    public static void Run()
    {
        var sessions = new List<WeakReference>();
        for (var batch = 1; batch <= 10; batch++)
        {
            for (var i = 0; i < 100; i++)
                sessions.Add(ExerciseSession());

            GC.Collect();
            GC.WaitForPendingFinalizers();
            var bytes = GC.GetTotalMemory(forceFullCollection: true);
            sessions.RemoveAll(r => !r.IsAlive);
            Console.WriteLine($"sessions={batch * 100} switches={batch * 1000} retained={sessions.Count} managedBytes={bytes} pendingWork={ThreadPool.PendingWorkItemCount}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExerciseSession()
    {
        var engine = new Mock<IPlaybackEngine>();
        int generation = 0;
        engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
            .Callback<PlaybackMediaRequest>(r => generation = r.Generation);
        using var audio = new AudioService(engine.Object, new NullTtsOutput());
        for (var i = 0; i < 10; i++)
        {
            var previous = generation;
            var track = new Track { Id = i.ToString(), Title = $"Local {i}", FilePath = $"local-{i}.mp3" };
            audio.PlayTrack(track);
            if (generation == previous) throw new InvalidOperationException("Playback did not start");
            engine.Raise(e => e.Playing += null, generation);
            if (i > 0) engine.Raise(e => e.EndReached += null, previous);
            if (audio.CurrentTrack?.Id != track.Id) throw new InvalidOperationException("Stale end event replaced track");
            audio.Pause();
            if (i % 2 == 0) audio.Stop();
        }
        return new WeakReference(audio);
    }
}
