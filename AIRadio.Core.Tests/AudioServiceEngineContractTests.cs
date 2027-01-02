using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests;

public class AudioServiceEngineContractTests
{
    private sealed class FakePlaybackEngine : IPlaybackEngine
    {
        public readonly ConcurrentQueue<PlaybackMediaRequest> OpenedRequests = new();
        public readonly ConcurrentQueue<int> VolumeHistory = new();
        public readonly ConcurrentQueue<float> RateHistory = new();
        public int PlayCalls;
        public int PauseCalls;
        public int StopCalls;
        public int DisposeCalls;
        public long PositionMs;

        public event Action<int>? Playing;
        public event Action<int>? Paused;
        public event Action<int>? Stopped;
        public event Action<int>? EncounteredError;
        public event Action<int>? EndReached;
        public event Action<int, string>? LiveMetadataChanged;
        public event Action<int, TrackMediaInfo>? MediaInfoParsed;

        public void OpenAndPlay(PlaybackMediaRequest request)
        {
            OpenedRequests.Enqueue(request);
            OnOpened?.Invoke(request);
        }

        // 开播调用期间（播放服务正拿着播放锁）替身要做的事，比如就地报一次已开播
        public Action<PlaybackMediaRequest>? OnOpened;
        public void Play() => Interlocked.Increment(ref PlayCalls);
        public void Pause() => Interlocked.Increment(ref PauseCalls);
        public void Stop() => Interlocked.Increment(ref StopCalls);
        public void Seek(long positionMs) => Interlocked.Exchange(ref PositionMs, positionMs);
        public void SetRate(float rate) => RateHistory.Enqueue(rate);
        public void SetVolume(int volumePercent) => VolumeHistory.Enqueue(volumePercent);
        public long GetPositionMs() => Interlocked.Read(ref PositionMs);
        public void Dispose() => Interlocked.Increment(ref DisposeCalls);

        public void EmitPlaying(int generation) => Playing?.Invoke(generation);
        public void EmitPaused(int generation) => Paused?.Invoke(generation);
        public void EmitStopped(int generation) => Stopped?.Invoke(generation);
        public void EmitError(int generation) => EncounteredError?.Invoke(generation);
        public void EmitEndReached(int generation) => EndReached?.Invoke(generation);
        public void EmitLiveMetadata(int generation, string text) => LiveMetadataChanged?.Invoke(generation, text);
        public void EmitMediaInfo(int generation, TrackMediaInfo info) => MediaInfoParsed?.Invoke(generation, info);
    }

    private sealed class FakeTtsOutput : ITtsOutput
    {
        public bool IsPlaying { get; private set; }
        public int StartCalls;
        public int PauseCalls;
        public int ResumeCalls;
        public int StopCalls;
        public int LastSessionId;
        public string? LastExtension;
        public float LastVolume;
        public Exception? ThrowOnStart;

        public event Action<float>? LevelChanged;
        public event Action<int, Exception?>? PlaybackStopped;

        public void Start(byte[] audioData, string extension, int sessionId, float volume)
        {
            Interlocked.Increment(ref StartCalls);
            LastExtension = extension;
            LastSessionId = sessionId;
            LastVolume = volume;
            if (ThrowOnStart != null)
                throw ThrowOnStart;
            IsPlaying = true;
        }

        public void Pause()
        {
            Interlocked.Increment(ref PauseCalls);
            IsPlaying = false;
            LevelChanged?.Invoke(0f);
        }

        public void Resume()
        {
            Interlocked.Increment(ref ResumeCalls);
            IsPlaying = true;
        }

        public void Stop()
        {
            Interlocked.Increment(ref StopCalls);
            IsPlaying = false;
            LevelChanged?.Invoke(0f);
        }

        public void SetVolume(float volume) => LastVolume = volume;
        public void Dispose() => Stop();

        public void EmitStopped(int sessionId, Exception? ex = null)
        {
            if (sessionId == LastSessionId)
                IsPlaying = false;
            PlaybackStopped?.Invoke(sessionId, ex);
        }

        public void EmitLevel(float level) => LevelChanged?.Invoke(level);
    }

    private sealed class FakeSpectrumSource : ISpectrumSource, IOutputResumeMonitor
    {
        public Func<Action?>? PrepareRecovery { get; set; }
        public Func<bool>? IsPlaybackActiveProvider { get; private set; }
        public int StartCalls;
        public int DisposeCalls;

        public event Action<float[]>? SpectrumReady;

        public void Start() => Interlocked.Increment(ref StartCalls);
        public void SetPlaybackActiveProvider(Func<bool>? isPlaybackActive) => IsPlaybackActiveProvider = isPlaybackActive;
        public void EmitSpectrum(float[] bands) => SpectrumReady?.Invoke(bands);
        public void Dispose() => Interlocked.Increment(ref DisposeCalls);
    }

    [Fact]
    public async Task IndependentNetworkDropsEachGetASameSourceRetry()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var track = MakeLocalTrack("weak", durationSec: 180);
        track.FilePath = "https://example.invalid/stream";
        audio.PlayTrack(track);
        for (var i = 1; i <= 2; i++)
        {
            var generation = engine.OpenedRequests.Last().Generation;
            engine.EmitPlaying(generation);
            audio.Seek(TimeSpan.FromSeconds(30 * i));
            if (i == 2)
            {
                audio.MarkRecoveryPlaybackStarted(1000);
                Assert.True(audio.TryCompleteRecoveryAfterStablePlayback(4000));
            }
            engine.EmitError(generation);
            Assert.True(await WaitUntilAsync(() => engine.OpenedRequests.Count == i + 1));
            Assert.Equal(30000L * i - 500, engine.OpenedRequests.Last().ResumePositionMs);
            Assert.Equal(new AudioService.RetrySnapshot(engine.OpenedRequests.Last().Generation, false, 30000L * i - 500), audio.LastRetry);
        }
        audio.PlayTrack(MakeLocalTrack("next"));
        Assert.Null(audio.LastRetry);
    }

    [Fact]
    public void RepeatedOutputResumeSignalsReopenOnlyOnceAndKeepPosition()
    {
        var engine = new FakePlaybackEngine();
        var spectrum = new FakeSpectrumSource();
        using var audio = new AudioService(engine, new FakeTtsOutput(), null, spectrum);
        engine.OnOpened = request => engine.EmitPlaying(request.Generation);
        audio.PlayTrack(MakeLocalTrack("background", durationSec: 180));
        audio.Seek(TimeSpan.FromSeconds(45));
        engine.PositionMs = 0; // 设备切换期间暂时读不到播放时钟。
        audio.EmitPosition();
        var first = spectrum.PrepareRecovery!();
        var duplicate = spectrum.PrepareRecovery();
        first!();
        duplicate!();
        Assert.Equal(2, engine.OpenedRequests.Count);
        Assert.Equal(45000L, engine.OpenedRequests.Last().ResumePositionMs);
        audio.Seek(TimeSpan.Zero);
        spectrum.PrepareRecovery!()!();
        Assert.Equal(0L, engine.OpenedRequests.Last().ResumePositionMs);
    }

    [Theory]
    [InlineData("audius:demo", false, 39500L)]
    [InlineData("jamendo:other", false, null)]
    [InlineData("audius:demo", true, null)]
    public async Task RetryDiagnosticsFollowTheRefreshedRequest(string id, bool preview, long? position)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var track = MakeSessionTrack("audius:demo", "https://example.invalid/original");
        track.ResolvedAtUtc = DateTimeOffset.UtcNow;
        audio.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(
            new("https://example.invalid/refreshed", id, IsPreview: preview)));
        audio.PlayTrack(track);
        var first = Assert.Single(engine.OpenedRequests);
        engine.EmitPlaying(first.Generation);
        audio.Seek(TimeSpan.FromSeconds(40));
        engine.EmitError(first.Generation);
        Assert.True(await WaitUntilAsync(() => engine.OpenedRequests.Count == 2));
        var retry = engine.OpenedRequests.Last();
        Assert.Equal("https://example.invalid/refreshed", retry.Source);
        Assert.Equal(position, retry.ResumePositionMs);
        Assert.Equal(new AudioService.RetrySnapshot(retry.Generation, id != "audius:demo", position), audio.LastRetry);
    }

    [Theory]
    [InlineData("audius:demo", false, 39500L)]
    [InlineData("jamendo:other", false, null)]
    [InlineData("audius:demo", true, null)]
    public async Task RetryKeepsPositionOnlyOnTheSameFullRecording(string id, bool preview, long? expected)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var track = MakeLocalTrack("Drop", durationSec: 180);
        track.FilePath = "https://example.invalid/demo";
        track.SourceId = "audius:demo";
        audio.SetFallbackTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(
            new("https://example.invalid/backup", id, IsPreview: preview)));
        audio.PlayTrack(track);
        for (var i = 0; i < 2; i++)
        {
            var generation = engine.OpenedRequests.Last().Generation;
            engine.EmitPlaying(generation);
            audio.Seek(TimeSpan.FromSeconds(40));
            if (i == 1)
            {
                audio.MarkRecoveryPlaybackStarted(1000);
                Assert.False(audio.TryCompleteRecoveryAfterStablePlayback(4000));
            }
            engine.EmitError(generation);
            Assert.True(await WaitUntilAsync(() => engine.OpenedRequests.Count == i + 2));
        }
        var last = engine.OpenedRequests.Last();
        Assert.Equal("https://example.invalid/backup", last.Source);
        Assert.Equal(expected, last.ResumePositionMs);
        Assert.Equal(new AudioService.RetrySnapshot(last.Generation, id != "audius:demo", expected), audio.LastRetry);
        if (expected == null)
        {
            engine.EmitPlaying(last.Generation);
            audio.Seek(TimeSpan.FromSeconds(5));
            audio.MarkRecoveryPlaybackStarted(1000);
            Assert.False(audio.TryCompleteRecoveryAfterStablePlayback(3999));
            Assert.True(audio.TryCompleteRecoveryAfterStablePlayback(4000));
            engine.EmitError(last.Generation);
            Assert.True(await WaitUntilAsync(() => engine.OpenedRequests.Count == 4));
            Assert.Equal(preview ? (long?)null : 4500L, engine.OpenedRequests.Last().ResumePositionMs);
        }
    }

    [Fact]
    public async Task SlowResolutionRecordsTheNewSourceOnlyAfterOpening()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var pending = new TaskCompletionSource<TrackUrlResolution?>(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(null));
        audio.SetSlowFallbackTrackUrlResolver((_, _) => pending.Task);
        audio.PlayTrack(MakeSessionTrack("audius:demo", ""));
        Assert.Null(audio.LastRetry);
        pending.SetResult(new("https://example.invalid/backup", "jamendo:other"));
        Assert.True(await WaitUntilAsync(() => engine.OpenedRequests.Count == 1));
        var opened = Assert.Single(engine.OpenedRequests);
        Assert.Equal(new AudioService.RetrySnapshot(opened.Generation, true, null), audio.LastRetry);
    }

    [Fact]
    public void ResumeRecovery_ReopensAtCurrentPosition_UnlessPausedOrReplaced()
    {
        var engine = new FakePlaybackEngine();
        var spectrum = new FakeSpectrumSource();
        using var audio = new AudioService(engine, new FakeTtsOutput(), null, spectrum);
        engine.OnOpened = request => engine.EmitPlaying(request.Generation);
        audio.PlayTrack(MakeLocalTrack("A"));
        var recover = spectrum.PrepareRecovery!();
        audio.Seek(TimeSpan.FromSeconds(12));
        recover!();
        Assert.Equal(12000, engine.OpenedRequests.Last().ResumePositionMs);
        var stale = spectrum.PrepareRecovery();
        audio.PlayTrack(MakeLocalTrack("B"));
        stale!();
        var paused = spectrum.PrepareRecovery();
        audio.Pause();
        paused!();
        Assert.Equal(3, engine.OpenedRequests.Count);
        engine.EmitPaused(engine.OpenedRequests.Last().Generation);
        Assert.Null(spectrum.PrepareRecovery());
    }

    [Fact]
    public async Task ResumeRecovery_NaturalEndNearTail_AdvancesWithoutReplaying()
    {
        var engine = new FakePlaybackEngine();
        var spectrum = new FakeSpectrumSource();
        using var audio = new AudioService(engine, new FakeTtsOutput(), null, spectrum);
        engine.OnOpened = request => engine.EmitPlaying(request.Generation);
        var next = MakeLocalTrack("B");
        audio.StartPlaybackContext([MakeLocalTrack("A"), next], contextName: "Wake");
        audio.Seek(TimeSpan.FromSeconds(175));
        spectrum.PrepareRecovery!()!();
        var reopened = engine.OpenedRequests.Last();
        Assert.Equal(175000, reopened.ResumePositionMs);
        var openedAt = Environment.TickCount64;
        Assert.True(await WaitUntilAsync(() => Environment.TickCount64 > openedAt));
        engine.EmitEndReached(reopened.Generation);
        Assert.True(await WaitUntilAsync(() => engine.OpenedRequests.Count >= 3));
        Assert.Same(next, audio.CurrentTrack);
    }

    [Fact]
    public async Task LiveRecoveryDoesNotWaitForThePreviousConnectionDuration()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        audio.PlayTrack(new Track
        {
            Id = "live", Title = "LIVE", FilePath = "https://example.invalid/live",
            SourceId = "radio-browser:live"
        });
        engine.EmitPlaying(engine.OpenedRequests.Last().Generation);
        typeof(AudioService).GetField("_trackStartedAtMs",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(audio, Environment.TickCount64 - 600_000);
        audio.EmitPosition();
        engine.EmitError(engine.OpenedRequests.Last().Generation);
        Assert.True(await WaitUntilAsync(() => engine.OpenedRequests.Count == 2));
        engine.EmitPlaying(engine.OpenedRequests.Last().Generation);
        audio.MarkRecoveryPlaybackStarted(1000);
        Assert.True(audio.TryCompleteRecoveryAfterStablePlayback(4000));
    }

    [Fact]
    public void ResumeRecovery_LiveStreamRestartsFromLiveEdgeWithoutSeek()
    {
        var engine = new FakePlaybackEngine();
        var spectrum = new FakeSpectrumSource();
        using var audio = new AudioService(engine, new FakeTtsOutput(), null, spectrum);
        engine.OnOpened = request => engine.EmitPlaying(request.Generation);
        audio.PlayTrack(new Track
        {
            Id = "live",
            Title = "LIVE",
            FilePath = "https://example.com/live",
            SourceId = "radio-browser:live"
        });
        spectrum.PrepareRecovery!()!();
        Assert.Equal(2, engine.OpenedRequests.Count);
        Assert.Null(engine.OpenedRequests.Last().ResumePositionMs);
    }

    [Fact]
    public void ResumeRecovery_PodcastKeepsRateAndCurrentPositionOverOlderBookmark()
    {
        var engine = new FakePlaybackEngine();
        var spectrum = new FakeSpectrumSource();
        using var audio = new AudioService(engine, new FakeTtsOutput(), null, spectrum);
        engine.OnOpened = request => engine.EmitPlaying(request.Generation);
        var episode = new Track
        {
            Id = "ep1",
            Title = "EP1",
            FilePath = "https://example.com/ep1.mp3",
            SourceId = "podcast:show:ep1",
            Duration = TimeSpan.FromMinutes(40)
        };
        episode.ProviderMetadata["is_podcast"] = "true";
        episode.ProviderMetadata["resume_ms"] = "10000";
        audio.PlayTrack(episode);
        Assert.Equal(10000, engine.OpenedRequests.Last().ResumePositionMs);
        audio.SetPlaybackRate(1.5f);
        audio.Seek(TimeSpan.FromSeconds(90));
        engine.RateHistory.Clear();

        spectrum.PrepareRecovery!()!();

        var request = engine.OpenedRequests.Last();
        Assert.Equal(90000, request.ResumePositionMs);
        Assert.Equal(1.5f, engine.RateHistory.Last());
        Assert.DoesNotContain(1.0f, engine.RateHistory.ToArray());
    }

    [Fact]
    public async Task ResumeRecovery_WhenTheOldLinkHasExpired_RetriesWithAFreshLinkAndKeepsThePodcastPosition()
    {
        var engine = new FakePlaybackEngine();
        var spectrum = new FakeSpectrumSource();
        using var audio = new AudioService(engine, new FakeTtsOutput(), null, spectrum);
        engine.OnOpened = request => engine.EmitPlaying(request.Generation);
        var episode = new Track
        {
            Id = "ep2",
            Title = "EP2",
            FilePath = "https://music.example/old.mp3",
            SourceId = "podcast:show:ep2",
            Duration = TimeSpan.FromMinutes(30)
        };
        episode.ProviderMetadata["is_podcast"] = "true";
        var resolveCalls = 0;
        audio.SetTrackUrlResolver((track, _) =>
        {
            Interlocked.Increment(ref resolveCalls);
            return Task.FromResult<TrackUrlResolution?>(new("https://music.example/fresh.mp3", track.SourceId));
        });
        audio.PlayTrack(episode);
        audio.Seek(TimeSpan.FromSeconds(75));
        Assert.Equal(0, resolveCalls);

        spectrum.PrepareRecovery!()!();
        var retryOpen = engine.OpenedRequests.Last();
        // 唤醒后的重开沿用旧地址，不先去刷新
        Assert.Equal("https://music.example/old.mp3", retryOpen.Source);
        Assert.Equal(75000, retryOpen.ResumePositionMs);
        Assert.Equal(0, resolveCalls);

        // 旧地址在睡眠期间过期：引擎报错后走既有的重试，刷新地址再从书签续播
        engine.EmitError(retryOpen.Generation);
        var deadline = Task.Delay(TimeSpan.FromSeconds(5));
        while (engine.OpenedRequests.Count < 3 && !deadline.IsCompleted)
            await Task.Delay(20);
        var freshOpen = engine.OpenedRequests.Last();
        Assert.Equal(3, engine.OpenedRequests.Count);
        Assert.Equal("https://music.example/fresh.mp3", freshOpen.Source);
        Assert.Equal(75000, freshOpen.ResumePositionMs);
        Assert.Equal(new AudioService.RetrySnapshot(freshOpen.Generation, false, 75000), audio.LastRetry);
        Assert.Equal(1, resolveCalls);
    }

    private static Track MakeLocalTrack(string title, int durationSec = 180)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title,
            Artist = "Tester",
            FilePath = $"C:\\music\\{title}.mp3",
            Duration = TimeSpan.FromSeconds(durationSec)
        };

    private static Track MakeSessionTrack(string id, string? source = null)
        => new()
        {
            Id = id,
            SourceId = id,
            Title = id,
            Duration = TimeSpan.FromMinutes(3),
            FilePath = source ?? "https://example.org/temporary-stream"
        };

    [Fact]
    public void PluginTrack_ResolverCannotChangeSourceOrStartAlternativePlayback()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var queued = MakeSessionTrack("plugin.example:tone");
        var slowCalls = 0;
        audio.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(
            new TrackUrlResolution("https://other.invalid/song", "other:1")));
        audio.SetSlowFallbackTrackUrlResolver((_, _) =>
        {
            slowCalls++;
            return Task.FromResult<TrackUrlResolution?>(null);
        });
        audio.PlayTrack(queued);
        Assert.Empty(engine.OpenedRequests);
        Assert.Equal("plugin.example:tone", queued.SourceId);
        Assert.Equal(0, slowCalls);
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("replace")]
    [InlineData("remove")]
    [InlineData("clear")]
    [InlineData("files")]
    public async Task RetryStoppedTrackOnlyAppliesToTheFailedQueue(string action)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var calls = 0;
        var retried = new TaskCompletionSource<Track>(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.SetTrackUrlResolver((track, _) =>
        {
            if (Interlocked.Increment(ref calls) > 3) retried.TrySetResult(track);
            return Task.FromResult<TrackUrlResolution?>(null);
        });
        var tracks = Enumerable.Range(1, 3).Select(i => new Track
            { SourceId = $"audius:{i}", Title = $"Song {i}", Artist = "Artist" }).ToArray();
        audio.SetRepeatMode("list");
        audio.StartPlaybackContext(tracks, contextName: "Test queue");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!audio.CanRetryStoppedTrack) await Task.Delay(20, timeout.Token);
        var intent = audio.PlaybackIntent;
        Assert.Same(tracks[2], audio.CurrentTrack);
        Assert.False(audio.RetryStoppedTrack(tracks[0], intent));
        Assert.False(audio.RetryStoppedTrack(tracks[2], intent - 1));
        if (action != "retry")
        {
            var replacement = new Track { SourceId = "audius:4", Title = "Replacement" };
            switch (action)
            {
                case "replace": audio.LoadTracks([replacement]); break;
                case "remove": audio.RemoveTrack(tracks[2]); audio.AddTracks([replacement]); break;
                case "clear": audio.ClearPlaylist(); audio.AddTracks([replacement]); break;
                case "files": audio.LoadFiles([]); audio.AddTracks([replacement]); break;
            }
            Assert.NotNull(audio.CurrentTrack);
            Assert.False(audio.CanRetryStoppedTrack);
            Assert.False(audio.RetryStoppedTrack(tracks[2], intent));
            return;
        }
        Assert.True(audio.RetryStoppedTrack(tracks[2], intent));
        Assert.False(audio.RetryStoppedTrack(tracks[2], intent));
        Assert.Same(tracks[2], await retried.Task.WaitAsync(timeout.Token));
        Assert.Equal(tracks, audio.PlaybackQueue);
        Assert.Equal("Test queue", audio.PlaybackContextName);
        audio.Stop();
    }

    [Fact]
    public void PluginTrack_MissingGrantMustReResolveEvenWhenUrlLooksFresh()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var queued = MakeSessionTrack("plugin.example:tone");
        queued.ResolvedAtUtc = DateTimeOffset.UtcNow;
        var pending = new TaskCompletionSource<TrackUrlResolution?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        audio.SetTrackUrlResolver((_, _) =>
        {
            calls++;
            return pending.Task;
        });
        audio.PlayTrack(queued);
        Assert.Equal(1, calls);
        Assert.Empty(engine.OpenedRequests);
        pending.TrySetResult(null);
    }

    [Fact]
    public void PlaybackSession_RestoresExactQueueAndSeeksOnlyAfterExplicitPlay()
    {
        var originalEngine = new FakePlaybackEngine();
        using var original = new AudioService(originalEngine, new FakeTtsOutput());
        var first = MakeSessionTrack("audius:1");
        var current = MakeSessionTrack("audius:1");
        var next = MakeSessionTrack("local:3", "content://documents.example/document/song");
        original.StartPlaybackContext([first, current, next], startIndex: 1, contextName: "Test queue");
        originalEngine.EmitPlaying(Assert.Single(originalEngine.OpenedRequests).Generation);
        original.Seek(TimeSpan.FromSeconds(41.5));
        var saved = original.CapturePlaybackSession();

        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var resolveCalls = 0;
        const string fresh = "https://example.org/fresh-stream";
        audio.SetTrackUrlResolver((track, _) =>
        {
            resolveCalls++;
            return Task.FromResult<TrackUrlResolution?>(new TrackUrlResolution(fresh, track.SourceId));
        });

        Assert.True(audio.TryRestorePlaybackSession(saved));
        Assert.False(audio.IsPlaying);
        Assert.True(audio.HasRestoredPlayback);
        Assert.Empty(engine.OpenedRequests);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(TimeSpan.FromSeconds(41.5), audio.CurrentPosition);
        Assert.Equal(1, audio.PlaybackQueueIndex);
        Assert.Equal("Test queue", audio.PlaybackContextName);
        Assert.Equal(new[] { "audius:1", "audius:1", "local:3" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Same(audio.PlaybackQueue[1], audio.CurrentTrack);
        Assert.NotSame(audio.PlaybackQueue[0], audio.CurrentTrack);

        audio.Play();
        var request = Assert.Single(engine.OpenedRequests);
        Assert.Equal(fresh, request.Source);
        Assert.Equal(41_500, request.ResumePositionMs);
        Assert.Equal(1, resolveCalls);
        engine.EmitPlaying(request.Generation);
        Assert.False(audio.HasRestoredPlayback);

        audio.Stop();
        audio.Play();
        Assert.Null(engine.OpenedRequests.Last().ResumePositionMs);
    }

    [Fact]
    public void PlaybackSession_WithOnlyQueuedTracks_WaitsForPlayThenStartsFirst()
    {
        using var original = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        original.AddToQueue(MakeSessionTrack("audius:1"));
        original.AddToQueue(MakeSessionTrack("audius:2"));
        var saved = original.CapturePlaybackSession();

        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        audio.SetTrackUrlResolver((track, _) => Task.FromResult<TrackUrlResolution?>(
            new TrackUrlResolution("https://example.org/fresh-stream", track.SourceId)));
        Assert.True(audio.TryRestorePlaybackSession(saved));
        Assert.Null(audio.CurrentTrack);
        Assert.Equal(-1, audio.PlaybackQueueIndex);
        Assert.Empty(engine.OpenedRequests);

        audio.Play();

        Assert.Equal(0, audio.PlaybackQueueIndex);
        Assert.Equal("audius:1", Assert.Single(engine.OpenedRequests).TrackId);
        Assert.Equal(2, audio.PlaybackQueue.Count);
    }

    [Fact]
    public async Task Handoff_FirstResolutionFailureKeepsPositionUntilRetryStarts()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var tracks = new[] { MakeSessionTrack("audius:1", ""), MakeSessionTrack("audius:2", "") };
        var unavailable = new TaskCompletionSource<Track>(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.RestoredPlaybackUnavailable += track => unavailable.TrySetResult(track);
        audio.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(null));
        audio.ResumeHandoff(tracks, 12500, "Handoff");

        Assert.Same(tracks[0], await unavailable.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal(0, audio.PlaybackQueueIndex);
        Assert.Equal(tracks, audio.PlaybackQueue);
        Assert.Equal(12500L, audio.CapturePlaybackSession().PositionMs);
        audio.SetTrackUrlResolver((t, _) => Task.FromResult<TrackUrlResolution?>(
            new("https://example.invalid/stream", t.SourceId)));
        audio.Play();
        var request = Assert.Single(engine.OpenedRequests);
        Assert.Equal(12500L, request.ResumePositionMs);
        engine.EmitPlaying(request.Generation);
        Assert.False(audio.HasRestoredPlayback);
    }

    [Theory]
    [InlineData("audius:1", false, 12500L)]
    [InlineData("audius:2", false, 0L)]
    [InlineData("audius:1", true, 0L)]
    public void Handoff_FirstResolutionOnlyResumesOnSameTimeline(string sourceId, bool preview, long expected)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        audio.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(
            new("https://example.invalid/stream", sourceId, IsPreview: preview)));
        audio.ResumeHandoff([MakeSessionTrack("audius:1", "")], 12500, "Handoff");

        Assert.Equal(expected, Assert.Single(engine.OpenedRequests).ResumePositionMs);
        Assert.Equal(expected, audio.CapturePlaybackSession().PositionMs);
        Assert.True(audio.HasRestoredPlayback);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Handoff_SelectingDuplicateQueueEntryStartsFromBeginning(bool select)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        audio.AddTracks([MakeSessionTrack("audius:1")]);
        audio.ResumeHandoff([MakeSessionTrack("audius:1"), MakeSessionTrack("audius:1")], 12500, "Handoff");
        if (select)
            Assert.True(audio.PlayQueueSelection(audio.PlaybackQueue, 1, audio.PlaybackIntent));
        else
            audio.Next();

        Assert.Equal(1, audio.PlaybackQueueIndex);
        Assert.Null(engine.OpenedRequests.Last().ResumePositionMs);
        Assert.False(audio.HasRestoredPlayback);
    }

    [Fact]
    public async Task NewQueueWithSameFirstTrackDoesNotInheritPendingResume()
    {
        using var original = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        original.StartPlaybackContext([MakeSessionTrack("audius:1"), MakeSessionTrack("audius:2")]);
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        Assert.True(audio.TryRestorePlaybackSession(original.CapturePlaybackSession() with { PositionMs = 12500 }));
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnOpened = request => opened.TrySetResult(request);
        audio.SetTrackUrlResolver((track, _) => Task.FromResult<TrackUrlResolution?>(
            track.SourceId == "audius:1" ? null : new("https://example.invalid/second", track.SourceId)));
        audio.StartPlaybackContext([MakeSessionTrack("audius:1", ""), MakeSessionTrack("audius:2", "")]);
        var next = await opened.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, audio.PlaybackQueueIndex);
        Assert.Null(next.ResumePositionMs);
        Assert.False(audio.HasRestoredPlayback);
    }

    [Fact]
    public async Task PlaybackSession_WhenCurrentSourceIsMissing_KeepsPositionAndQueueForRetry()
    {
        using var original = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        original.StartPlaybackContext([MakeSessionTrack("local:missing"), MakeSessionTrack("netease:2")]);
        var saved = original.CapturePlaybackSession() with { PositionMs = 23_000 };

        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        audio.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(null));
        var unavailable = new TaskCompletionSource<Track>(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.RestoredPlaybackUnavailable += track => unavailable.TrySetResult(track);
        Assert.True(audio.TryRestorePlaybackSession(saved));

        audio.Play();
        var failed = await unavailable.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("local:missing", failed.SourceId);
        Assert.Same(failed, audio.CurrentTrack);
        Assert.Equal(TimeSpan.FromSeconds(23), audio.CurrentPosition);
        Assert.Equal(2, audio.PlaybackQueue.Count);
        Assert.True(audio.HasRestoredPlayback);
        Assert.False(audio.IsPlaying);
        Assert.Empty(engine.OpenedRequests);
    }

    [Fact]
    public void PlaybackSession_LiveStationReconnectsWithoutSeeking()
    {
        using var original = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        original.PlayTrack(MakeSessionTrack("radio-browser:station"));
        var saved = original.CapturePlaybackSession() with { PositionMs = 60_000 };

        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        audio.SetTrackUrlResolver((track, _) => Task.FromResult<TrackUrlResolution?>(
            new TrackUrlResolution("https://example.org/live", track.SourceId)));
        Assert.True(audio.TryRestorePlaybackSession(saved));
        Assert.Equal(TimeSpan.Zero, audio.CurrentPosition);
        Assert.Empty(engine.OpenedRequests);

        audio.Play();
        var request = Assert.Single(engine.OpenedRequests);
        Assert.True(request.IsLiveStream);
        Assert.Null(request.ResumePositionMs);
    }

    private static AudioService RestoreSession(PlaybackSessionSnapshot saved, FakePlaybackEngine engine)
    {
        var audio = new AudioService(engine, new FakeTtsOutput());
        audio.SetTrackUrlResolver((track, _) => Task.FromResult<TrackUrlResolution?>(
            new TrackUrlResolution("https://example.org/fresh-stream", track.SourceId)));
        Assert.True(audio.TryRestorePlaybackSession(saved));
        return audio;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        return condition();
    }

    [Fact]
    public void PlaybackSession_PreviousReplaysFromStartWhilePlayResumesSavedPosition()
    {
        using var original = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        var first = MakeSessionTrack("audius:1");
        var current = MakeSessionTrack("audius:2");
        original.StartPlaybackContext([first, current], startIndex: 1, contextName: "Test queue");
        var saved = original.CapturePlaybackSession() with { PositionMs = 41_500 };

        // 「续播」：从保存的位置开始
        var resumeEngine = new FakePlaybackEngine();
        using (var resumed = RestoreSession(saved, resumeEngine))
        {
            resumed.Play();
            Assert.Equal(41_500, Assert.Single(resumeEngine.OpenedRequests).ResumePositionMs);
        }

        // 同一份快照按「上一首」：已播超过 3 秒，显式重播当前曲目要从头开始
        var replayEngine = new FakePlaybackEngine();
        using var replayed = RestoreSession(saved, replayEngine);
        replayed.Previous();
        var request = Assert.Single(replayEngine.OpenedRequests);
        Assert.Null(request.ResumePositionMs);
        Assert.Equal("audius:2", request.TrackId);
        Assert.Equal(1, replayed.PlaybackQueueIndex);
    }

    [Fact]
    public async Task PlaybackSession_ExhaustedQueueIsClearedInTheSavedSnapshot()
    {
        var folder = Directory.CreateTempSubdirectory("tuanradio-playback-");
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        try
        {
            var store = new PlaybackSessionStore(Path.Combine(folder.FullName, "playback-session.json"));
            audio.SetRepeatMode("none");
            // 与 Android 宿主一致：状态变化和队列变更都只通知，由保存任务串行落盘
            var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropWrite
            });
            var first = MakeSessionTrack("audius:1");
            var second = MakeSessionTrack("audius:2");
            // 短曲目不会被判成早停，完播走自然结束
            first.Duration = TimeSpan.FromSeconds(30);
            second.Duration = TimeSpan.FromSeconds(30);

            void RequestSave() => changes.Writer.TryWrite(true);
            int queueClearedNotifications = 0;
            audio.PlaybackQueueChanged += () =>
            {
                if (audio.PlaybackQueue.Count == 0)
                    Interlocked.Increment(ref queueClearedNotifications);
                RequestSave();
            };
            PlaybackSessionSnapshot? snapshotAtEnded = null;
            using var stateSubscription = audio.StateChanged.Subscribe(state =>
            {
                if (state == PlaybackState.Ended && audio.CurrentTrack == second)
                    snapshotAtEnded = audio.CapturePlaybackSession();
                RequestSave();
            });
            async Task SavePendingAsync()
            {
                while (changes.Reader.TryRead(out _))
                    await store.SaveAsync(audio.CapturePlaybackSession());
            }

            audio.StartPlaybackContext([first, second], contextName: "Test queue");

            engine.EmitPlaying(engine.OpenedRequests.Last().Generation);
            engine.EmitEndReached(engine.OpenedRequests.Last().Generation);
            Assert.True(await WaitUntilAsync(() => audio.CurrentTrack == second));

            engine.EmitPlaying(engine.OpenedRequests.Last().Generation);
            Interlocked.Exchange(ref queueClearedNotifications, 0);
            while (changes.Reader.TryRead(out _)) { }
            engine.EmitEndReached(engine.OpenedRequests.Last().Generation);

            // 模拟保存任务在队列清空前消费 Ended：同步截下的快照仍有两首，先落盘复现旧缺陷场景
            Assert.NotNull(snapshotAtEnded);
            Assert.Equal(2, snapshotAtEnded!.Queue.Length);
            await store.SaveAsync(snapshotAtEnded);
            Assert.Equal(2, (await store.LoadAsync())!.Queue.Length);

            // 队列耗尽清空后补发 PlaybackQueueChanged，随后的保存覆写为空队列（不依赖 100ms 写盘竞态）
            Assert.True(await WaitUntilAsync(() => Volatile.Read(ref queueClearedNotifications) > 0));
            Assert.True(changes.Reader.TryPeek(out _));
            await SavePendingAsync();
            Assert.Empty((await store.LoadAsync())!.Queue);

            // 杀进程重开：不会恢复已播完的队列
            using var reopened = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
            reopened.TryRestorePlaybackSession((await store.LoadAsync())!);
            Assert.Empty(reopened.PlaybackQueue);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PlaybackSession_TransportCommandBeforeSnapshotLoads_WaitsForRestore()
    {
        using var original = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        var first = MakeSessionTrack("audius:1");
        var current = MakeSessionTrack("audius:2");
        original.StartPlaybackContext([first, current], startIndex: 1, contextName: "Test queue");
        var saved = original.CapturePlaybackSession() with { PositionMs = 41_500 };

        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        audio.SetTrackUrlResolver((track, _) => Task.FromResult<TrackUrlResolution?>(
            new TrackUrlResolution("https://example.org/fresh-stream", track.SourceId)));
        var load = new TaskCompletionSource<PlaybackSessionSnapshot?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new PlaybackSessionGate();

        // 快照加载完成前就按了「上一首」：先排队，不碰核心
        var previousCalls = 0;
        gate.Run(() =>
        {
            previousCalls++;
            audio.Previous();
        });
        Assert.Equal(0, previousCalls);
        Assert.Equal(0, audio.TrackSelectionVersion);

        // 加载完成：先恢复到待机，再放行排队的播控
        load.SetResult(saved);
        Assert.True(audio.TryRestorePlaybackSession((await load.Task)!));
        gate.Open();

        Assert.Equal(1, previousCalls);
        // 「上一首」作用在恢复出的会话上，完整快照没有被空会话覆盖
        Assert.Equal(new[] { "audius:1", "audius:2" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(1, audio.CapturePlaybackSession().QueueIndex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlaybackSession_StopOrSelectionBeforeSnapshotLoads_IsNotOverriddenByRestore(bool stopFirst)
    {
        using var original = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        original.StartPlaybackContext(
            [MakeSessionTrack("netease:1"), MakeSessionTrack("netease:2")], startIndex: 1, contextName: "Test queue");
        var saved = original.CapturePlaybackSession();

        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());

        // 快照加载期间用户已经停止或自己选了歌：以用户的操作为准
        if (stopFirst)
            audio.Stop();
        else
            audio.PlayTrack(MakeLocalTrack("Picked"));

        Assert.False(audio.TryRestorePlaybackSession(saved));
        Assert.Empty(audio.PlaybackQueue);
        Assert.Equal(stopFirst ? null : "Picked", audio.CurrentTrack?.Title);
    }

    [Fact]
    public void PlaybackSessionGate_RunsQueuedCommandsInArrivalOrderThenStopsQueuing()
    {
        var gate = new PlaybackSessionGate();
        var runs = new List<string>();
        gate.Run(() => runs.Add("first"));
        gate.Run(() =>
        {
            runs.Add("second");
            gate.Run(() => runs.Add("reentrant"));
        });
        gate.Run(() => runs.Add("third"));
        Assert.Empty(runs);

        gate.Open();
        Assert.Equal(new[] { "first", "second", "third", "reentrant" }, runs);

        gate.Run(() => runs.Add("after"));
        Assert.Equal("after", runs[^1]);
    }

    [Fact]
    public void PlaybackSessionGate_ReopeningDuringDrainKeepsCommandsSerialized()
    {
        var gate = new PlaybackSessionGate();
        var runs = new List<string>();
        gate.Run(() =>
        {
            runs.Add("start");
            gate.Open();
            runs.Add("finish");
        });
        gate.Run(() => runs.Add("next"));
        gate.Open();
        Assert.Equal(new[] { "start", "finish", "next" }, runs);
    }

    [Fact]
    public void PlaybackSessionGate_CommandThatThrows_DoesNotLeaveTheGateClosed()
    {
        var gate = new PlaybackSessionGate();
        var runs = new List<string>();
        gate.Run(() => throw new InvalidOperationException("broken command"));
        gate.Run(() => runs.Add("dropped"));

        Assert.Throws<InvalidOperationException>(() => gate.Open());

        // 闸门照常放行：之后的命令不再等待
        gate.Run(() => runs.Add("after"));
        Assert.Equal(new[] { "after" }, runs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningCannotDiscardManualQueueEdits(bool playNext)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var guard = audio.CaptureOpening()!.Value;
        var manual = MakeLocalTrack("Manual");
        if (playNext) audio.PlayNextInQueue(manual);
        else audio.AddToQueue(manual);
        Assert.Null(audio.CaptureOpening());
        Assert.False(audio.TryPlayOpening(MakeLocalTrack("Auto"), guard, "Radio"));
        Assert.False(audio.TryPlayOpening(MakeLocalTrack("Fallback"), guard, null));
        Assert.Same(manual, Assert.Single(audio.PlaybackQueue));
        Assert.Empty(engine.OpenedRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndingAnnouncementCannotRestartMusicAfterManualStopOrPause(bool pause)
    {
        var engine = new FakePlaybackEngine();
        var tts = new FakeTtsOutput();
        using var audio = new AudioService(engine, tts);
        audio.SetSpeechMixMode("pause");
        Assert.True(audio.TryPlayOpening(MakeLocalTrack("Auto"), audio.CaptureOpening()!.Value, "Radio"));
        var generation = engine.OpenedRequests.Last().Generation;
        engine.EmitPlaying(generation);
        audio.PlayTtsAudio([0x49, 0x44, 0x33, 3, 0, 0, 0, 0, 0, 0, 0, 0]);
        engine.EmitPaused(generation);
        Assert.True(tts.IsPlaying);
        var before = engine.PlayCalls;
        if (pause) audio.Pause();
        else audio.Stop();
        tts.EmitStopped(tts.LastSessionId);
        Assert.Equal(before, engine.PlayCalls);
    }

    [Fact]
    public void PendingSelection_CannotReplaceNewerSelectionOrRestartAfterStop()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var first = MakeLocalTrack("First");
        var second = MakeLocalTrack("Second");
        var firstIntent = audio.BeginTrackSelection();
        var secondIntent = audio.BeginTrackSelection();

        Assert.NotNull(audio.TryPlayTrackSelection(second, secondIntent));
        Assert.Null(audio.TryPlayTrackSelection(first, firstIntent));
        var interruptedIntent = audio.BeginTrackSelection();
        audio.Stop();
        Assert.Null(audio.TryPlayTrackSelection(first, interruptedIntent));
        var pausedIntent = audio.BeginTrackSelection();
        audio.Pause();
        Assert.Null(audio.TryPlayTrackSelection(first, pausedIntent));
        Assert.Equal(second.Id, Assert.Single(engine.OpenedRequests).TrackId);
    }

    [Fact]
    public void PendingSelection_IsNotCancelledByQueueEdits()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var requested = MakeLocalTrack("Requested");
        var intent = audio.BeginTrackSelection();

        audio.AddToQueue(MakeLocalTrack("Queued"));

        Assert.NotNull(audio.TryPlayTrackSelection(requested, intent));
        Assert.Equal(requested.Id, Assert.Single(engine.OpenedRequests).TrackId);
    }

    [Fact]
    public void DelayedDjSelection_CannotReserveOrSubmitAfterManualSelection()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var selectionAtChat = audio.TrackSelectionVersion;
        var djSelection = audio.TryBeginTrackSelection(selectionAtChat);
        Assert.NotNull(djSelection);

        var manualTrack = MakeLocalTrack("Manual");
        var manualSelection = audio.BeginTrackSelection();
        var djTrack = MakeLocalTrack("DJ");

        Assert.Null(audio.TryBeginTrackSelection(selectionAtChat));
        Assert.Null(audio.TryPlayTrackSelection(djTrack, djSelection.Value));
        Assert.False(audio.TryPlayOneShot(djTrack, djSelection.Value));
        Assert.NotNull(audio.TryPlayTrackSelection(manualTrack, manualSelection));
        Assert.Equal(manualTrack.Id, Assert.Single(engine.OpenedRequests).TrackId);
    }

    [Fact]
    public void DjRecommendation_WhenStillCurrent_PlaysInASingleTrackContext()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var recommendation = MakeLocalTrack("Recommended");

        Assert.True(audio.TryPlayOneShot(recommendation, audio.BeginTrackSelection()));

        Assert.Same(recommendation, audio.CurrentTrack);
        Assert.Same(recommendation, Assert.Single(audio.PlaybackQueue));
        Assert.Equal(recommendation.Id, Assert.Single(engine.OpenedRequests).TrackId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DelayedDjQueueAppend_CannotModifyManualSelectionOrReplacementQueue(bool replaceQueue)
    {
        using var audio = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        var first = MakeLocalTrack("DJ first");
        var guard = audio.TryPlayTrackSelection(first, audio.BeginTrackSelection());
        Assert.NotNull(guard);

        var manual = MakeLocalTrack("Manual");
        if (replaceQueue)
            audio.StartPlaybackContext([first, manual]); // 首曲引用没换，队列已被用户接管。
        else
            audio.BeginTrackSelection(); // 用户选的新曲尚在取流。

        Assert.False(audio.IsCurrentQueueAppend(guard.Value));
        Assert.Null(audio.TryAppendToQueue(MakeLocalTrack("DJ later"), guard.Value));
        Assert.Same(first, audio.CurrentTrack);
        Assert.Equal(replaceQueue ? new[] { first, manual } : Array.Empty<Track>(), audio.PlaybackQueue);
    }

    [Fact]
    public void DjQueueAppend_CanContinueThroughPauseAndResumeAndAdvanceItsGuard()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var first = MakeLocalTrack("First");
        var second = MakeLocalTrack("Second");
        var third = MakeLocalTrack("Third");
        var guard = audio.TryPlayTrackSelection(first, audio.BeginTrackSelection());
        Assert.NotNull(guard);
        var generation = Assert.Single(engine.OpenedRequests).Generation;
        engine.EmitPlaying(generation);
        audio.Pause();
        engine.EmitPaused(generation);
        audio.Play();

        var updated = audio.TryAppendToQueue(second, guard.Value);
        Assert.NotNull(updated);
        Assert.Null(audio.TryAppendToQueue(third, guard.Value));
        Assert.NotNull(audio.TryAppendToQueue(third, updated.Value));
        Assert.Equal(new[] { first, second, third }, audio.PlaybackQueue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisabledSource_ReResolvesQueuedTrackBeforeOpeningEvenWithFreshUrl(bool fresh)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var enabled = true;
        audio.IsMusicProviderEnabled = provider => provider != "first" || enabled;
        var queued = MakeSessionTrack("first:1");
        queued.ResolvedAtUtc = fresh ? DateTimeOffset.UtcNow : null;
        var calls = 0;
        audio.SetTrackUrlResolver((_, _) =>
        {
            calls++;
            return Task.FromResult<TrackUrlResolution?>(new TrackUrlResolution("https://example.org/new", "second:2"));
        });
        audio.PlayTrack(MakeLocalTrack("Intro"));
        audio.AddToQueue(queued);
        enabled = false;
        audio.Next();

        Assert.Equal(1, calls);
        Assert.Equal("second:2", queued.SourceId);
        Assert.Equal("https://example.org/new", engine.OpenedRequests.Last().Source);
        Assert.DoesNotContain(engine.OpenedRequests, request => request.Source == "https://example.org/temporary-stream");
    }

    [Fact]
    public async Task DisabledSource_RejectsInFlightResolutionWithoutRetryLoop()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var pending = new TaskCompletionSource<TrackUrlResolution?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enabled = true;
        audio.IsMusicProviderEnabled = _ => enabled;
        var calls = 0;
        audio.SetTrackUrlResolver((_, _) => { calls++; return pending.Task; });
        var next = MakeLocalTrack("Next");
        audio.StartPlaybackContext([MakeSessionTrack("first:1", ""), next]);
        Assert.Equal(1, calls);
        enabled = false;
        pending.SetResult(new TrackUrlResolution("https://example.org/stale", "first:1"));
        Assert.True(await WaitUntilAsync(() => !engine.OpenedRequests.IsEmpty));
        Assert.Equal(next.FilePath, Assert.Single(engine.OpenedRequests).Source);
        Assert.Equal(1, calls);
    }

    // 单曲循环、地址始终解析不出来：尝试必须有界，不能变成请求风暴，也不能开着媒体
    [Fact]
    public async Task RepeatOne_WhenResolutionKeepsFailing_EndsAfterBoundedAttempts()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var calls = 0;
        audio.SetTrackUrlResolver((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult<TrackUrlResolution?>(null); });
        audio.SetRepeatMode("one");
        var track = MakeSessionTrack("audius:1", "");
        audio.StartPlaybackContext([track], contextName: "One");
        await Task.Delay(3000);
        var early = Volatile.Read(ref calls);
        await Task.Delay(3000);
        Assert.Equal(early, Volatile.Read(ref calls));
        Assert.InRange(early, 1, 3);
        Assert.Empty(engine.OpenedRequests);
        Assert.False(audio.IsPlaying);
    }

    // 整个队列都没有地址、都解析不出来：列表循环下走完一轮就停，不来回重试
    [Fact]
    public async Task ListRepeat_WhenTheWholeQueueCannotBeResolved_EndsAfterOnePass()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var calls = 0;
        audio.SetTrackUrlResolver((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult<TrackUrlResolution?>(null); });
        audio.SetRepeatMode("list");
        audio.StartPlaybackContext([MakeSessionTrack("audius:1", ""), MakeSessionTrack("audius:2", "")], contextName: "All");
        await Task.Delay(3000);
        var early = Volatile.Read(ref calls);
        await Task.Delay(3000);
        Assert.Equal(early, Volatile.Read(ref calls));
        Assert.InRange(early, 2, 6);
        Assert.Empty(engine.OpenedRequests);
        Assert.False(audio.IsPlaying);
    }

    [Fact]
    public void DocumentTrack_UsesCurrentAuthorizationBeforeOpening()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var track = MakeLocalTrack("Jazz");
        track.SourceId = "local:jazz";
        track.FilePath = "content://documents.example/tree/old/document/jazz";
        const string activeUri = "content://documents.example/tree/current/document/jazz";
        audio.SetTrackUrlResolver((entry, _) => Task.FromResult<TrackUrlResolution?>(
            new TrackUrlResolution(activeUri, entry.SourceId)));

        audio.LoadTracks([track], selectFirst: false);
        audio.PlayAtIndex(0);

        var opened = Assert.Single(engine.OpenedRequests);
        Assert.Equal(activeUri, opened.Source);
        Assert.Equal(activeUri, track.FilePath);
    }

    [Fact]
    public async Task RapidSkip_StaleCallbacksFromPreviousGeneration_AreDropped()
    {
        var engine = new FakePlaybackEngine();
        var tts = new FakeTtsOutput();
        using var audio = new AudioService(engine, tts);

        var track1 = MakeLocalTrack("Track1");
        var track2 = MakeLocalTrack("Track2");
        audio.LoadTracks(new[] { track1, track2 }, selectFirst: false);
        audio.SetRepeatMode("list");

        var liveMeta = new List<string?>();
        var mediaInfos = new List<TrackMediaInfo>();
        using var mSub = audio.LiveMetadataChanged.Subscribe(x => liveMeta.Add(x));
        using var iSub = audio.TrackMediaInfo.Subscribe(x => mediaInfos.Add(x));

        audio.PlayAtIndex(0);
        audio.PlayAtIndex(1);

        var reqs = engine.OpenedRequests.ToArray();
        Assert.Equal(2, reqs.Length);
        var gen1 = reqs[0].Generation;
        var gen2 = reqs[1].Generation;
        Assert.NotEqual(gen1, gen2);

        engine.EmitPlaying(gen2);
        Assert.True(audio.IsPlaying);
        Assert.Equal("Track2", audio.CurrentTrack?.Title);

        // 上一代迟到的所有回调都必须被丢弃，不能把 Track2 切走、停播或污染元数据
        engine.EmitStopped(gen1);
        engine.EmitPaused(gen1);
        engine.EmitError(gen1);
        engine.EmitEndReached(gen1);
        engine.EmitLiveMetadata(gen1, "Stale Live Song");
        engine.EmitMediaInfo(gen1, new TrackMediaInfo(track1.Id, "MP3", 128));

        await Task.Delay(250);

        Assert.True(audio.IsPlaying);
        Assert.Equal("Track2", audio.CurrentTrack?.Title);
        Assert.DoesNotContain("Stale Live Song", liveMeta);
        Assert.Empty(mediaInfos);

        // 当前代次回调正常透出
        engine.EmitLiveMetadata(gen2, "Current Live Song");
        var validInfo = new TrackMediaInfo(track2.Id, "FLAC", 950, 44100, 2);
        engine.EmitMediaInfo(gen2, validInfo);

        Assert.Contains("Current Live Song", liveMeta);
        Assert.Single(mediaInfos);
        Assert.Equal(validInfo, mediaInfos[0]);
    }

    // 手动切歌与自然结束撞在一起：队列只推进一次。两种到达顺序都要停在 Track2，不能跳到 Track3
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualNextRacingNaturalEnd_AdvancesTheQueueExactlyOnce(bool endFirst)
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var tracks = new[] { MakeLocalTrack("Track1", durationSec: 30), MakeLocalTrack("Track2", durationSec: 30), MakeLocalTrack("Track3", durationSec: 30) };
        audio.LoadTracks(tracks, selectFirst: false);
        audio.SetRepeatMode("none");

        audio.PlayAtIndex(0);
        var gen1 = engine.OpenedRequests.Last().Generation;
        engine.EmitPlaying(gen1);
        if (endFirst) engine.EmitEndReached(gen1);
        audio.Next();
        if (!endFirst) engine.EmitEndReached(gen1);

        // 自然结束的自动推进有 100ms 延迟，等它过期再核对
        await Task.Delay(400);
        Assert.Equal("Track2", audio.CurrentTrack?.Title);
        Assert.Equal(2, engine.OpenedRequests.Count);
        engine.EmitPlaying(engine.OpenedRequests.Last().Generation);
        Assert.Equal("Track2", audio.CurrentTrack?.Title);
        Assert.True(audio.IsPlaying);
    }

    [Fact]
    public async Task NaturalEnd_RespectsListRepeatAndBeforeAutoAdvanceIntercept()
    {
        var engine = new FakePlaybackEngine();
        var tts = new FakeTtsOutput();
        using var audio = new AudioService(engine, tts);

        var track1 = MakeLocalTrack("One", durationSec: 30);
        var track2 = MakeLocalTrack("Two", durationSec: 30);
        audio.LoadTracks(new[] { track1, track2 }, selectFirst: false);
        audio.SetRepeatMode("list");

        audio.PlayAtIndex(0);
        var gen1 = engine.OpenedRequests.Last().Generation;
        engine.EmitPlaying(gen1);
        engine.EmitEndReached(gen1);

        // 100ms 延迟释放后自动切到 Two
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (audio.CurrentTrack?.Title != "Two" && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal("Two", audio.CurrentTrack?.Title);

        // 睡眠定时「播完当前曲后停止」拦截自动续播
        var interceptCount = 0;
        audio.SetBeforeAutoAdvanceCallback(_ =>
        {
            interceptCount++;
            return true;
        });

        var gen2 = engine.OpenedRequests.Last().Generation;
        engine.EmitPlaying(gen2);
        engine.EmitEndReached(gen2);

        await Task.Delay(300);
        Assert.Equal(1, interceptCount);
        Assert.Equal("Two", audio.CurrentTrack?.Title);
    }

    [Fact]
    public async Task SpeechDucksMusicOnStartAndRestoresLatestVolumeAfterStop()
    {
        var engine = new FakePlaybackEngine();
        var tts = new FakeTtsOutput();
        using var audio = new AudioService(engine, tts) { Volume = 1f };
        audio.SetSpeechMixMode("duck");
        Assert.True(await WaitUntilAsync(() => engine.VolumeHistory.LastOrDefault() == 100));
        audio.PlayTtsAudio([1, 2, 3, 4]);
        Assert.True(await WaitUntilAsync(() => engine.VolumeHistory.LastOrDefault() == 35));
        audio.Volume = 0.5f;
        Assert.True(await WaitUntilAsync(() => engine.VolumeHistory.LastOrDefault() == 17));
        audio.StopTts();
        Assert.True(await WaitUntilAsync(() => engine.VolumeHistory.LastOrDefault() == 50));
    }

    [Fact]
    public async Task TtsPauseMode_DoesNotDeadlockOnDelayedEnginePaused_AndIgnoresStaleTtsStop()
    {
        var engine = new FakePlaybackEngine();
        var tts = new FakeTtsOutput();
        using var audio = new AudioService(engine, tts);

        audio.SetSpeechMixMode("pause");
        audio.LoadTracks(new[] { MakeLocalTrack("Bgm") }, selectFirst: false);
        audio.PlayAtIndex(0);
        var gen = engine.OpenedRequests.Last().Generation;
        engine.EmitPlaying(gen);

        var ttsStates = new List<bool>();
        using var sub = audio.TtsStateChanged.Subscribe(s => ttsStates.Add(s));

        var mp3Bytes = new byte[] { 0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        audio.PlayTtsAudio(mp3Bytes);
        var session1 = tts.LastSessionId;

        Assert.Equal(".mp3", tts.LastExtension);
        Assert.True(tts.IsPlaying);
        Assert.Equal(1, engine.PauseCalls);
        Assert.Contains(true, ttsStates);

        // 模拟引擎迟到发回 Paused 事件：pause 模式下绝不能反手暂停 TTS
        engine.EmitPaused(gen);
        Assert.Equal(0, tts.PauseCalls);
        Assert.True(tts.IsPlaying);

        // 开启新一段 TTS 后，旧会话迟到的 PlaybackStopped 不能误关当前会话
        audio.PlayTtsAudio(mp3Bytes);
        var session2 = tts.LastSessionId;
        Assert.NotEqual(session1, session2);

        tts.EmitStopped(session1);
        Assert.True(tts.IsPlaying);

        // 当前会话结束：通知结束并恢复背景音乐播放
        var playCallsBefore = engine.PlayCalls;
        tts.EmitStopped(session2);
        await Task.Delay(50);

        Assert.False(tts.IsPlaying);
        Assert.False(ttsStates.Last());
        Assert.True(engine.PlayCalls > playCallsBefore);
    }

    [Fact]
    public void TtsStartFailure_EmitsErrorAndResetsState()
    {
        var engine = new FakePlaybackEngine();
        var tts = new FakeTtsOutput { ThrowOnStart = new InvalidOperationException("No audio device") };
        using var audio = new AudioService(engine, tts);

        var errors = new List<string>();
        var states = new List<bool>();
        using var eSub = audio.TtsError.Subscribe(e => errors.Add(e));
        using var sSub = audio.TtsStateChanged.Subscribe(s => states.Add(s));

        audio.PlayTtsAudio(new byte[] { 1, 2, 3, 4 });

        Assert.Single(errors);
        Assert.False(states.Last());
    }

    [Fact]
    public async Task PodcastResumeAndRate_PropagatesToEngine_AndResetsOnMusicTrack()
    {
        var engine = new FakePlaybackEngine();
        var tts = new FakeTtsOutput();
        var spectrum = new FakeSpectrumSource();
        using var audio = new AudioService(engine, tts, spectrumSource: spectrum);

        var podcast = MakeLocalTrack("Episode1", durationSec: 600);
        podcast.ProviderMetadata["is_podcast"] = "true";
        podcast.ProviderMetadata["resume_ms"] = "45000";
        var song = MakeLocalTrack("NormalSong", durationSec: 200);

        audio.LoadTracks(new[] { podcast, song }, selectFirst: false);
        audio.SetPlaybackRate(1.5f);

        audio.PlayAtIndex(0);
        var podReq = engine.OpenedRequests.Last();
        Assert.Equal(45000L, podReq.ResumePositionMs);
        Assert.Equal(1.5f, audio.PlaybackRate);
        Assert.Contains(1.5f, engine.RateHistory);

        engine.EmitPlaying(podReq.Generation);
        Assert.True(spectrum.IsPlaybackActiveProvider?.Invoke());

        // 切回普通歌曲自动恢复 1.0x
        audio.PlayAtIndex(1);
        var songReq = engine.OpenedRequests.Last();
        Assert.Null(songReq.ResumePositionMs);
        Assert.Equal(1.0f, audio.PlaybackRate);
        Assert.Equal(1.0f, engine.RateHistory.Last());

        // 频谱数据透传
        float[]? receivedSpectrum = null;
        using var specSub = audio.SpectrumData.Subscribe(b => receivedSpectrum = b);
        var sample = new float[] { 0.2f, 0.8f };
        spectrum.EmitSpectrum(sample);
        Assert.Same(sample, receivedSpectrum);

        // 并发回调 + 切歌 + Dispose 锁序安全（不死锁、不抛未处理异常）
        var tasks = new List<Task>();
        for (var i = 0; i < 8; i++)
        {
            var idx = i % 2;
            tasks.Add(Task.Run(() =>
            {
                audio.PlayAtIndex(idx);
                engine.EmitPlaying(songReq.Generation);
                engine.EmitError(podReq.Generation);
            }));
        }
        await Task.WhenAll(tasks);
    }

    // 引擎在开播调用还没返回时就报了已开播（切歌那一半还没做完）：后台补设倍速的那一步要等这一切完，
    // 并且按还原以后的值设——核对与写入不在同一把锁里的话，上一首的倍速会落到新一首上
    [Fact]
    public async Task RateReapplyAfterPlaying_NeverWritesThePreviousTracksRateOntoTheNewOne()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var podcast = MakeLocalTrack("Episode", durationSec: 600);
        podcast.ProviderMetadata["is_podcast"] = "true";
        var song = MakeLocalTrack("NormalSong", durationSec: 200);

        audio.LoadTracks(new[] { podcast, song }, selectFirst: false);
        audio.SetPlaybackRate(1.5f);
        audio.PlayAtIndex(0);
        engine.EmitPlaying(Assert.Single(engine.OpenedRequests).Generation);
        engine.OnOpened = request =>
        {
            if (request.IsPodcastEpisode)
                return;
            engine.EmitPlaying(request.Generation);
            // 报完还要过一会儿才返回：足够后台补设的那一步走到播放锁前等着
            Thread.Sleep(600);
        };

        audio.PlayAtIndex(1);
        await Task.Delay(800);

        Assert.Equal(1.0f, audio.PlaybackRate);
        Assert.Equal(1.0f, engine.RateHistory.Last());
    }

    private static async Task WaitForOpenedAsync(FakePlaybackEngine engine, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (engine.OpenedRequests.Count < count)
            await Task.Delay(20, timeout.Token);
    }

    private static void StartQueue(AudioService audio, FakePlaybackEngine engine, params Track[] tracks)
    {
        audio.StartPlaybackContext(tracks, startIndex: 0, contextName: "Queue");
        engine.EmitPlaying(Assert.Single(engine.OpenedRequests).Generation);
    }

    [Fact]
    public void QueueRow_RejectsStaleCommandsAfterSameSizeReorder()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var tracks = new[] { MakeSessionTrack("audius:1"), MakeSessionTrack("audius:2"), MakeSessionTrack("audius:3") };
        audio.StartPlaybackContext(tracks, contextName: "Queue");
        var intent = audio.PlaybackIntent;
        var snapshot = audio.PlaybackQueue;
        Assert.True(audio.MovePlaybackQueueItem(1, 2, intent));
        Assert.False(audio.RemovePlaybackQueueItem(1, intent));
        Assert.False(audio.MovePlaybackQueueItem(1, 2, intent));
        Assert.False(audio.PlayQueueSelection(snapshot, 1, intent));
        Assert.Single(engine.OpenedRequests);
        Assert.Equal(new[] { tracks[0], tracks[2], tracks[1] }, audio.PlaybackQueue);
        Assert.True(audio.PlayQueueSelection(audio.PlaybackQueue, 1, audio.PlaybackIntent));
        Assert.Same(tracks[2], audio.CurrentTrack);
        Assert.Equal("Queue", audio.PlaybackContextName);
    }

    // 队列逐首移除：正在播放的和越界的不能移除；移除当前曲之前的条目后当前位置前移，当前曲不中断
    [Fact]
    public async Task RemovePlaybackQueueItem_RejectsCurrentAndKeepsPlaying()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var tracks = new[] { MakeSessionTrack("audius:1"), MakeSessionTrack("audius:2"), MakeSessionTrack("audius:3") };
        audio.StartPlaybackContext(tracks, startIndex: 1, contextName: "Queue");
        engine.EmitPlaying(Assert.Single(engine.OpenedRequests).Generation);

        Assert.False(audio.RemovePlaybackQueueItem(1));
        Assert.False(audio.RemovePlaybackQueueItem(3));
        Assert.False(audio.RemovePlaybackQueueItem(-1));
        Assert.Equal(3, audio.PlaybackQueue.Count);

        Assert.True(audio.RemovePlaybackQueueItem(0));
        Assert.Equal(new[] { "audius:2", "audius:3" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(0, audio.PlaybackQueueIndex);
        Assert.True(audio.IsPlaying);
        Assert.Same(tracks[1], audio.CurrentTrack);
        Assert.Single(engine.OpenedRequests);

        audio.Next();
        await WaitForOpenedAsync(engine, 2);
        engine.EmitPlaying(engine.OpenedRequests.Last().Generation);
        Assert.Same(tracks[2], audio.CurrentTrack);
        Assert.Equal(1, audio.PlaybackQueueIndex);
    }

    // 移除落在插播窗口里的条目，待优先播的数目随之减一
    [Fact]
    public void RemovePlaybackQueueItem_InsidePlayNextWindow_DecreasesPriorityCount()
    {
        using var audio = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        audio.StartPlaybackContext([MakeSessionTrack("audius:a"), MakeSessionTrack("audius:b")], contextName: "Queue");
        audio.PlayNextInQueue(MakeSessionTrack("audius:x"));
        audio.PlayNextInQueue(MakeSessionTrack("audius:y"));
        Assert.Equal(2, audio.CapturePlaybackSession().PriorityQueueCount);

        Assert.True(audio.RemovePlaybackQueueItem(1));
        Assert.Equal(new[] { "audius:a", "audius:x", "audius:b" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(1, audio.CapturePlaybackSession().PriorityQueueCount);

        // 窗口之外的条目移除后数目不变
        Assert.True(audio.RemovePlaybackQueueItem(2));
        Assert.Equal(new[] { "audius:a", "audius:x" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(1, audio.CapturePlaybackSession().PriorityQueueCount);
    }

    // 挪动：当前曲不能挪、原地不算；当前曲之前的条目挪到之后时当前位置前移，当前曲不中断
    [Fact]
    public async Task MovePlaybackQueueItem_KeepsCurrentPlayingAndAdjustsIndex()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var tracks = new[] { MakeSessionTrack("audius:1"), MakeSessionTrack("audius:2"), MakeSessionTrack("audius:3") };
        audio.StartPlaybackContext(tracks, startIndex: 1, contextName: "Queue");
        engine.EmitPlaying(Assert.Single(engine.OpenedRequests).Generation);

        Assert.False(audio.MovePlaybackQueueItem(1, 0));
        Assert.False(audio.MovePlaybackQueueItem(1, 2));
        Assert.False(audio.MovePlaybackQueueItem(3, 0));
        Assert.False(audio.MovePlaybackQueueItem(0, 0));

        // 越界的目标位置收进范围内：第 0 首挪到末尾
        Assert.True(audio.MovePlaybackQueueItem(0, 99));
        Assert.Equal(new[] { "audius:2", "audius:3", "audius:1" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(0, audio.PlaybackQueueIndex);
        Assert.True(audio.IsPlaying);
        Assert.Same(tracks[1], audio.CurrentTrack);
        Assert.Single(engine.OpenedRequests);

        // 当前曲之后的条目挪到当前曲之前：当前位置后移一位
        Assert.True(audio.MovePlaybackQueueItem(2, 0));
        Assert.Equal(new[] { "audius:1", "audius:2", "audius:3" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(1, audio.PlaybackQueueIndex);
        Assert.Same(tracks[1], audio.CurrentTrack);
        Assert.Single(engine.OpenedRequests);

        audio.Next();
        await WaitForOpenedAsync(engine, 2);
        engine.EmitPlaying(engine.OpenedRequests.Last().Generation);
        Assert.Same(tracks[2], audio.CurrentTrack);
    }

    // 插播窗口随挪动增减：普通曲目挪进窗口一并优先，插播曲目挪出窗口不再优先，窗口内互换不变
    [Fact]
    public void MovePlaybackQueueItem_UpdatesPlayNextWindow()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var a = MakeSessionTrack("audius:a");
        var b = MakeSessionTrack("audius:b");
        var e = MakeSessionTrack("audius:e");
        var x = MakeSessionTrack("audius:x");
        var y = MakeSessionTrack("audius:y");
        StartQueue(audio, engine, a, b, e);
        audio.PlayNextInQueue(x);
        Assert.Equal(new[] { "audius:a", "audius:x", "audius:b", "audius:e" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(1, audio.CapturePlaybackSession().PriorityQueueCount);

        // 普通曲目 e 挪进窗口
        Assert.True(audio.MovePlaybackQueueItem(3, 1));
        Assert.Equal(new[] { "audius:a", "audius:e", "audius:x", "audius:b" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(2, audio.CapturePlaybackSession().PriorityQueueCount);

        // 插播曲目 e 挪出窗口
        Assert.True(audio.MovePlaybackQueueItem(1, 3));
        Assert.Equal(new[] { "audius:a", "audius:x", "audius:b", "audius:e" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(1, audio.CapturePlaybackSession().PriorityQueueCount);

        audio.PlayNextInQueue(y);
        Assert.Equal(new[] { "audius:a", "audius:y", "audius:x", "audius:b", "audius:e" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(2, audio.CapturePlaybackSession().PriorityQueueCount);

        // 窗口内互换：数目不变
        Assert.True(audio.MovePlaybackQueueItem(2, 1));
        Assert.Equal(new[] { "audius:a", "audius:x", "audius:y", "audius:b", "audius:e" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(2, audio.CapturePlaybackSession().PriorityQueueCount);

        // 普通曲目挪到窗口之后紧邻的位置不算优先
        Assert.True(audio.MovePlaybackQueueItem(4, 3));
        Assert.Equal(new[] { "audius:a", "audius:x", "audius:y", "audius:e", "audius:b" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(2, audio.CapturePlaybackSession().PriorityQueueCount);
    }

    // 当前曲之前插入过条目时，把它挪到当前曲之后、窗口之前不算优先；再挪进窗口才算
    [Fact]
    public void MovePlaybackQueueItem_FromBeforeCurrent_FollowsWindowRule()
    {
        using var audio = new AudioService(new FakePlaybackEngine(), new FakeTtsOutput());
        var q = MakeSessionTrack("netease:q");
        var a = MakeSessionTrack("netease:a");
        var b = MakeSessionTrack("netease:b");
        audio.StartPlaybackContext([q, a, b], startIndex: 1, contextName: "Queue");

        Assert.True(audio.MovePlaybackQueueItem(0, 1));
        Assert.Equal(new[] { "netease:a", "netease:q", "netease:b" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(0, audio.PlaybackQueueIndex);
        Assert.Equal(0, audio.CapturePlaybackSession().PriorityQueueCount);

        audio.PlayNextInQueue(MakeSessionTrack("netease:x"));
        Assert.True(audio.MovePlaybackQueueItem(3, 1));
        Assert.Equal(new[] { "netease:a", "netease:b", "netease:x", "netease:q" }, audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(2, audio.CapturePlaybackSession().PriorityQueueCount);
    }
}
