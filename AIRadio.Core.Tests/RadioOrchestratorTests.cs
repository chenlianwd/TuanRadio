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
    [Fact]
    public void HandoffPassesPositionOnlyToFirstTrack()
    {
        var engine = new StubPlaybackEngine();
        using var audio = new AudioService(engine, new InstantTtsOutput());
        audio.ResumeHandoff([MakeTrack("First"), MakeTrack("Second")], 12500, "Transfer");
        Assert.Equal(12500L, Assert.Single(engine.Opened).ResumePositionMs);
        audio.Next();
        Assert.Equal(2, engine.Opened.Count);
        Assert.Null(engine.Opened.Last().ResumePositionMs);
    }

    [Fact]
    public async Task OpeningCannotReplaceNewerSelectionThatIsStillResolving()
    {
        var engine = new StubPlaybackEngine();
        using var audio = new AudioService(engine, new InstantTtsOutput());
        using var timer = new SleepTimerService(audio, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        var rec = new Mock<IRecommendationService>();
        rec.Setup(x => x.CreateProgramAsync(It.IsAny<RecommendationRequest>())).ReturnsAsync(new RadioProgram());
        rec.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>())).ReturnsAsync(MakeTrack("Opening"));
        using var host = new RadioOrchestrator(audio, Mock.Of<IDJService>(), rec.Object, timer,
            uiDispatcher: ImmediateUiDispatcher.Instance);
        long manual = 0;
        // 在最后一次读 CurrentTrack 之后、实际提交播放之前插入用户的新选择。
        host.ResolveExistingTrack = track =>
        {
            manual = audio.BeginTrackSelection();
            return track;
        };
        Assert.False(await host.StartStationAsync());
        Assert.Empty(engine.Opened);
        Assert.NotNull(audio.TryPlayTrackSelection(MakeTrack("Manual"), manual));
        Assert.Equal("Manual", audio.CurrentTrack?.Title);
    }

    [Fact]
    public async Task OpeningDoesNotWaitForSpeech_AndChangingTrackDropsLateSpeech()
    {
        var engine = new StubPlaybackEngine();
        var tts = new InstantTtsOutput();
        using var audio = new AudioService(engine, tts);
        using var timer = new SleepTimerService(audio, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        using var scene = new SceneModeService(timer, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        var rec = new Mock<IRecommendationService>();
        rec.Setup(x => x.CreateProgramAsync(It.IsAny<RecommendationRequest>())).ReturnsAsync(new RadioProgram());
        rec.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>())).ReturnsAsync(MakeTrack("Opening"));
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        dj.Setup(x => x.GenerateTrackIntroductionAsync(null, It.IsAny<Track>())).ReturnsAsync(new DJScript { Text = "Hello" });
        var speech = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dj.Setup(x => x.GenerateSpeechAsync("Hello")).Returns(speech.Task);
        using var host = new RadioOrchestrator(audio, dj.Object, rec.Object, timer, scene,
            uiDispatcher: ImmediateUiDispatcher.Instance, clock: () => new DateTime(2026, 12, 26, 14, 0, 0));
        Assert.True(await host.StartStationAsync().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Single(engine.Opened);
        dj.Verify(x => x.GenerateSpeechAsync("Hello"), Times.Once);
        audio.PlayTrack(MakeTrack("Manual"));
        speech.SetResult([0x49, 0x44, 0x33, 0x03, 0, 0, 0, 0, 0, 0]);
        await host.SpeakDjTextAsync("Barrier").WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, tts.StartCalls);
        Assert.Equal("Manual", audio.CurrentTrack?.Title);
    }

    [Fact]
    public async Task OpeningProgram_StopsAtFirstPlayable_AndDoesNotShrinkNormalPrograms()
    {
        var search = new Mock<IMusicSearchService>();
        var service = new RecommendationService(Mock.Of<ILLMService>(), search.Object);
        var calls = 0;
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), 8))
            .ReturnsAsync(() =>
            {
                calls++;
                return Enumerable.Range(1, 6).Select(i => new OnlineTrack
                {
                    Id = $"audius:{calls}-{i}", Title = $"Song {calls}-{i}", Artist = $"Artist {i}", Source = "audius"
                }).ToList();
            });
        search.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => id.EndsWith("-1") ? null : $"https://example.org/{id}");
        var request = new RecommendationRequest();
        var opening = await service.CreateOpeningProgramAsync(request, CancellationToken.None);
        Assert.Equal(1, calls);
        var first = Assert.Single(opening.Tracks, t => t.IsPlayable);
        Assert.Same(first.Track, await service.GetNextTrackAsync(request));
        Assert.Equal(1, calls);
        var normal = await service.CreateProgramAsync(request);
        Assert.Equal(5, normal.Tracks.Count(t => t.IsPlayable));

        // 桌面直接请求首曲，随后再走正常的下一首路径。
        var desktop = new RecommendationService(Mock.Of<ILLMService>(), search.Object);
        calls = 0;
        var song = await desktop.GetOpeningTrackAsync(request, CancellationToken.None);
        Assert.NotNull(song);
        Assert.Equal(1, calls);
        Assert.Same(song, Assert.Single(desktop.CurrentProgram!.Tracks, t => t.IsPlayable).Track);
        Assert.NotSame(song, await desktop.GetNextTrackAsync(request));
        Assert.Equal(5, desktop.CurrentProgram.Tracks.Count(t => t.IsPlayable));
    }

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
        public bool Hold { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsPlaying { get; private set; }
        public int StartCalls;

        public event Action<float>? LevelChanged { add { } remove { } }
        public event Action<int, Exception?>? PlaybackStopped;

        public void Start(byte[] audioData, string extension, int sessionId, float volume)
        {
            Interlocked.Increment(ref StartCalls);
            IsPlaying = true;
            Started.TrySetResult();
            if (Hold) return;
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

    [Theory]
    [InlineData("next")]
    [InlineData("stop")]
    [InlineData("select")]
    [InlineData("mode")]
    public async Task InterruptsActiveTransitionWithoutWaitingForSpeechToFinish(string action)
    {
        var engine = new StubPlaybackEngine();
        var tts = new InstantTtsOutput { Hold = true };
        using var audio = new AudioService(engine, tts);
        using var timer = new SleepTimerService(audio, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        var current = MakeTrack("Current");
        var old = MakeTrack("Automatic");
        var manual = MakeTrack("Manual");
        var rec = new Mock<IRecommendationService>();
        rec.SetupSequence(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(old).ReturnsAsync(manual);
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        dj.Setup(x => x.GenerateTrackIntroductionAsync(current, old)).ReturnsAsync(new DJScript { Text = "Intro" });
        dj.Setup(x => x.GenerateSpeechAsync("Intro")).ReturnsAsync(new byte[] { 1, 2, 3, 4 });
        using var host = new RadioOrchestrator(audio, dj.Object, rec.Object, timer,
            uiDispatcher: ImmediateUiDispatcher.Instance) { TransitionInterval = 1 };
        host.Start();
        audio.PlayTrack(current);
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var changed = audio.TrackChanged.Subscribe(t => { if (t == manual) selected.TrySetResult(); });
        var advance = host.HandleAutoRadioTrackEndedAsync(current, Assert.Single(engine.Opened).Generation);
        await tts.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        switch (action)
        {
            case "next": audio.Next(); break;
            case "stop": audio.Stop(); break;
            case "select": audio.PlayTrack(manual); break;
            case "mode": audio.SetRepeatMode("list"); break;
        }
        await advance.WaitAsync(TimeSpan.FromSeconds(3));
        var changedTrack = action is "next" or "select";
        if (changedTrack) await selected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(tts.IsPlaying);
        Assert.Same(changedTrack ? manual : current, audio.CurrentTrack);
        rec.Verify(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()), Times.Exactly(action == "next" ? 2 : 1));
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
        await advance.WaitAsync(TimeSpan.FromSeconds(3));
        recommendation.SetResult(MakeTrack("Late recommendation"));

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

    [Fact]
    public async Task FailureFallbacks_ModelTimeoutSingleSourceFailureAndEmptyCandidatesPreserveQueueAndHint()
    {
        // 1. Model timeout falls back to local queries and still delivers a playable track.
        var slowLlm = new Mock<ILLMService>();
        slowLlm.Setup(l => l.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ThrowsAsync(new TimeoutException("LLM timed out"));
        var workingSource = new Mock<AIRadio.Desktop.Services.Music.IMusicProvider>();
        workingSource.SetupGet(p => p.Descriptor).Returns(new AIRadio.Desktop.Services.Music.MusicProviderDescriptor("working", "Working"));
        workingSource.Setup(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new OnlineTrack { Id = "working:1", Source = "Working", Title = "Fallback Song", Artist = "Artist A" }]);
        workingSource.Setup(p => p.ResolveAsync(It.IsAny<ProviderTrackRef>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AIRadio.Desktop.Services.Music.MediaResolutionResult.Playable(
                new AIRadio.Desktop.Services.Music.ResolvedMedia(new ProviderTrackRef("working", "1"), new Uri("https://example.invalid/ok.mp3"))));

        var failingSource = new Mock<AIRadio.Desktop.Services.Music.IMusicProvider>();
        failingSource.SetupGet(p => p.Descriptor).Returns(new AIRadio.Desktop.Services.Music.MusicProviderDescriptor("broken", "Broken"));
        failingSource.Setup(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("source down"));

        var broker = new AIRadio.Desktop.Services.Music.MusicSourceBroker(failingSource.Object, workingSource.Object)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true)
        };
        var recWithFallback = new RecommendationService(slowLlm.Object, broker);
        var recovered = await recWithFallback.CreateOpeningProgramAsync(new RecommendationRequest(), default);
        Assert.Single(recovered.Tracks, t => t.IsPlayable && t.Track.Title == "Fallback Song");

        // 2. Empty candidates: explicit clear opening hint, existing playback queue preserved, manual queued item still plays first.
        var emptyBroker = new AIRadio.Desktop.Services.Music.MusicSourceBroker(failingSource.Object);
        var recEmpty = new RecommendationService(slowLlm.Object, emptyBroker);
        var emptyProgram = await recEmpty.CreateProgramAsync(new RecommendationRequest());
        Assert.Empty(emptyProgram.Tracks);
        Assert.False(string.IsNullOrWhiteSpace(emptyProgram.DjOpening));

        var engine = new StubPlaybackEngine();
        using var audio = new AudioService(engine, new InstantTtsOutput());
        var current = MakeTrack("Current Track");
        var manualNext = MakeTrack("Manual Queued Track");
        audio.StartPlaybackContext([current, manualNext], 0);
        var gen = Assert.Single(engine.Opened).Generation;
        Assert.Equal(2, audio.PlaybackQueue.Count);

        // Even if recommendation returns null (empty candidates), existing queue is untouched and manual next plays with priority.
        using var timer = new SleepTimerService(audio, uiScheduler: ImmediateUiDispatcher.Instance.Scheduler);
        using var orch = new RadioOrchestrator(audio, Mock.Of<IDJService>(), recEmpty, timer,
            uiDispatcher: ImmediateUiDispatcher.Instance);
        await orch.HandleAutoRadioTrackEndedAsync(current, gen);
        Assert.Equal(2, audio.PlaybackQueue.Count);
        Assert.Equal("Manual Queued Track", audio.CurrentTrack?.Title);
    }
}
