using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Moq;

namespace AIRadio.Core.Tests;

public class RadioOrchestratorTests
{
    private sealed class StubPlaybackEngine : IPlaybackEngine
    {
        public readonly List<PlaybackMediaRequest> Opened = new();
        public int PauseCalls;
        public int PlayCalls;

        public event Action<int>? Playing;
        public event Action<int>? Paused { add { } remove { } }
        public event Action<int>? Stopped { add { } remove { } }
        public event Action<int>? EncounteredError { add { } remove { } }
        public event Action<int>? EndReached;
        public event Action<int, string>? LiveMetadataChanged { add { } remove { } }
        public event Action<int, TrackMediaInfo>? MediaInfoParsed { add { } remove { } }

        public void OpenAndPlay(PlaybackMediaRequest request) => Opened.Add(request);
        public void Play() => Interlocked.Increment(ref PlayCalls);
        public void Pause() => Interlocked.Increment(ref PauseCalls);
        public void Stop() { }
        public void Seek(long positionMs) { }
        public void SetRate(float rate) { }
        public void SetVolume(int volumePercent) { }
        public long GetPositionMs() => 0;
        public void Dispose() { }

        public void EmitPlaying(int generation) => Playing?.Invoke(generation);
        public void EmitEndReached(int generation) => EndReached?.Invoke(generation);
    }

    private sealed class InstantTtsOutput : ITtsOutput
    {
        public bool IsPlaying { get; private set; }
        public int StartCalls;

        public event Action<float>? LevelChanged { add { } remove { } }
        public event Action<int, Exception?>? PlaybackStopped;

        public void Start(byte[] audioData, string extension, int sessionId, float volume)
        {
            Interlocked.Increment(ref StartCalls);
            IsPlaying = true;
            _ = Task.Run(async () =>
            {
                await Task.Delay(15);
                IsPlaying = false;
                PlaybackStopped?.Invoke(sessionId, null);
            });
        }

        public void Pause() => IsPlaying = false;
        public void Resume() => IsPlaying = true;
        public void Stop() => IsPlaying = false;
        public void SetVolume(float volume) { }
        public void Dispose() => IsPlaying = false;
    }

    private static Track MakeTrack(string title, int durationSec = 30)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title,
            Artist = "Artist",
            FilePath = $"C:\\music\\{title}.mp3",
            Duration = TimeSpan.FromSeconds(durationSec)
        };

    [Fact]
    public void DeriveRadioState_FollowsPriorityOrder()
    {
        Assert.Equal(RadioState.Error, RadioOrchestrator.DeriveRadioState(true, true, true, true, true));
        Assert.Equal(RadioState.Speaking, RadioOrchestrator.DeriveRadioState(false, true, true, true, true));
        Assert.Equal(RadioState.Searching, RadioOrchestrator.DeriveRadioState(false, false, true, true, true));
        Assert.Equal(RadioState.Curating, RadioOrchestrator.DeriveRadioState(false, false, false, true, true));
        Assert.Equal(RadioState.Playing, RadioOrchestrator.DeriveRadioState(false, false, false, false, true));
        Assert.Equal(RadioState.Idle, RadioOrchestrator.DeriveRadioState(false, false, false, false, false));
    }

    [Fact]
    public void ShouldSpeakTransition_EnforcesFocusSleepAndIntervalRules()
    {
        // Focus mode: only speaks on opening
        Assert.True(RadioOrchestrator.ShouldSpeakTransition(true, 0, null, 1, sceneMode: RadioSceneMode.Focus));
        Assert.False(RadioOrchestrator.ShouldSpeakTransition(false, 10, 0, 1, sceneMode: RadioSceneMode.Focus));

        // Sleep mode: silent during critical final threshold (<= min(3m, 20%))
        Assert.False(RadioOrchestrator.ShouldSpeakTransition(
            false, 10, 0, 1,
            isSleepMode: true,
            remainingTime: TimeSpan.FromMinutes(2),
            targetDuration: TimeSpan.FromMinutes(30)));

        // Sleep mode: enforces at least 5-track cadence outside critical window
        Assert.False(RadioOrchestrator.ShouldSpeakTransition(
            false, 4, 1, 1,
            isSleepMode: true,
            remainingTime: TimeSpan.FromMinutes(20),
            targetDuration: TimeSpan.FromMinutes(30),
            transitionInterval: 4));
        Assert.True(RadioOrchestrator.ShouldSpeakTransition(
            false, 5, 1, 1,
            isSleepMode: true,
            remainingTime: TimeSpan.FromMinutes(20),
            targetDuration: TimeSpan.FromMinutes(30),
            transitionInterval: 4));

        // Default mode: speaks on time-band boundary or interval hit
        Assert.True(RadioOrchestrator.ShouldSpeakTransition(false, 1, 0, 1));
        Assert.False(RadioOrchestrator.ShouldSpeakTransition(false, 3, 1, 1));
        Assert.True(RadioOrchestrator.ShouldSpeakTransition(false, 4, 1, 1));
    }

    [Fact]
    public async Task HeadlessRadioOrchestrator_OpensStation_ContinuesOnTrackEnded_AndPrefetchesAtLowWatermark()
    {
        var engine = new StubPlaybackEngine();
        var tts = new InstantTtsOutput();
        using var audio = new AudioService(engine, tts);
        using var sleepTimer = new SleepTimerService(audio, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        using var sceneMode = new SceneModeService(sleepTimer, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);

        var track1 = MakeTrack("OpeningSong");
        var track2 = MakeTrack("SecondSong");
        var recommendedQueue = new Queue<Track>(new[] { track1, track2 });
        var prefetchCount = 0;

        var rec = new Mock<IRecommendationService>();
        rec.Setup(x => x.CreateProgramAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(new RadioProgram { Tracks = new List<RecommendedTrack>() });
        rec.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(() => recommendedQueue.Count > 0 ? recommendedQueue.Dequeue() : null);
        rec.Setup(x => x.PrefetchNextProgramIfLowAsync(It.IsAny<RecommendationRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref prefetchCount))
            .ReturnsAsync(true);

        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        dj.Setup(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track?>(), It.IsAny<Track>()))
            .Returns((Track? _, Track next) => Task.FromResult(new DJScript { Text = $"Now playing {next.Title}" }));
        dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .ReturnsAsync(new byte[] { 0x49, 0x44, 0x33, 0x03, 0, 0, 0, 0, 0, 0, 0, 0 });

        var spokenLines = new List<string>();
        using var orchestrator = new RadioOrchestrator(
            audio,
            dj.Object,
            rec.Object,
            sleepTimer,
            sceneMode,
            uiDispatcher: ImmediateUiDispatcher.Instance,
            clock: () => new DateTime(2026, 12, 11, 14, 0, 0));
        orchestrator.TransitionInterval = 1;
        orchestrator.DjLineGenerated += line => spokenLines.Add(line);

        var started = await orchestrator.StartStationAsync();
        Assert.True(started);
        Assert.Equal("OpeningSong", audio.CurrentTrack?.Title);
        Assert.Contains("Now playing OpeningSong", spokenLines);
        Assert.True(tts.StartCalls >= 1);
        Assert.True(prefetchCount >= 1);

        // 模拟自然播完第一首：无 UI 编排器应自动串场并切到第二首
        var gen1 = engine.Opened.Last().Generation;
        engine.EmitPlaying(gen1);
        engine.EmitEndReached(gen1);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (audio.CurrentTrack?.Title != "SecondSong" && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Equal("SecondSong", audio.CurrentTrack?.Title);
        Assert.Contains("Now playing SecondSong", spokenLines);

        // 开启「播完当前曲后停止」后，自然播完第二首必须被拦截停播，不再切歌
        sleepTimer.StartEndOfTrackTimer();
        Assert.True(sceneMode.IsSleepMode);

        var gen2 = engine.Opened.Last().Generation;
        engine.EmitPlaying(gen2);
        engine.EmitEndReached(gen2);

        await Task.Delay(300);
        Assert.Equal(SleepTimerMode.Disabled, sleepTimer.Mode);
        Assert.False(sceneMode.IsSleepMode);
        Assert.Equal("SecondSong", audio.CurrentTrack?.Title);
        Assert.True(engine.PauseCalls >= 1);
    }

    [Fact]
    public async Task StopDuringRecommendation_DiscardsContinuationForTheSameTrack()
    {
        var engine = new StubPlaybackEngine();
        using var audio = new AudioService(engine, new InstantTtsOutput());
        using var timer = new SleepTimerService(audio, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        var current = MakeTrack("Current");
        audio.PlayTrack(current);
        var generation = Assert.Single(engine.Opened).Generation;
        var recommendationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recommendation = new TaskCompletionSource<Track?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rec = new Mock<IRecommendationService>();
        rec.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Returns(() =>
            {
                recommendationStarted.TrySetResult();
                return recommendation.Task;
            });

        using var orchestrator = new RadioOrchestrator(audio, Mock.Of<IDJService>(), rec.Object, timer,
            uiDispatcher: ImmediateUiDispatcher.Instance);
        var advance = orchestrator.HandleAutoRadioTrackEndedAsync(current, generation);
        await recommendationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        audio.Stop();
        Assert.Same(current, audio.CurrentTrack);
        recommendation.SetResult(MakeTrack("Late recommendation"));
        await advance.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Single(engine.Opened);
        Assert.Same(current, audio.CurrentTrack);
    }

    [Fact]
    public void PlayAndAutomaticAdvance_UseTheExplicitQueueBeforeRecommendations()
    {
        var engine = new StubPlaybackEngine();
        using var audio = new AudioService(engine, new InstantTtsOutput());
        var first = MakeTrack("First queued track");
        var queuedDuringRecommendation = MakeTrack("Second queued track");
        audio.AddToQueue(first);

        audio.Play();
        var generation = Assert.Single(engine.Opened).Generation;
        Assert.Same(first, audio.CurrentTrack);

        audio.AddToQueue(queuedDuringRecommendation);
        Assert.True(audio.TryAdvanceRadio(MakeTrack("Recommendation"), generation));

        Assert.Same(queuedDuringRecommendation, audio.CurrentTrack);
        Assert.Equal(new[] { first.Id, queuedDuringRecommendation.Id }, engine.Opened.Select(x => x.TrackId));
    }

    [Fact]
    public void TryBuildLowWatermarkPrefetchExclusions_DefersWhenTwoOrMoreQueueTracksRemain()
    {
        var engine = new StubPlaybackEngine();
        var tts = new InstantTtsOutput();
        using var audio = new AudioService(engine, tts);

        var t1 = MakeTrack("Q1");
        var t2 = MakeTrack("Q2");
        var t3 = MakeTrack("Q3");
        audio.StartPlaybackContext(new[] { t1, t2, t3 }, startIndex: 0);

        // 剩 Q2、Q3（2 首）→ 推迟预编排
        Assert.False(RadioOrchestrator.TryBuildLowWatermarkPrefetchExclusions(audio, out _));

        // 切到倒数第二首（剩 Q3 共 1 首）→ 触发预编排并把 Q3 放进排除列表
        audio.Next();
        Assert.True(RadioOrchestrator.TryBuildLowWatermarkPrefetchExclusions(audio, out var upcoming));
        Assert.NotNull(upcoming);
        Assert.Single(upcoming!);
        Assert.Equal("Q3", upcoming[0].Title);
    }
}
