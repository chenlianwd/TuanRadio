using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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

        public void OpenAndPlay(PlaybackMediaRequest request) => OpenedRequests.Enqueue(request);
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

    private sealed class FakeSpectrumSource : ISpectrumSource
    {
        public Func<bool>? IsPlaybackActiveProvider { get; private set; }
        public int StartCalls;
        public int DisposeCalls;

        public event Action<float[]>? SpectrumReady;

        public void Start() => Interlocked.Increment(ref StartCalls);
        public void SetPlaybackActiveProvider(Func<bool>? isPlaybackActive) => IsPlaybackActiveProvider = isPlaybackActive;
        public void EmitSpectrum(float[] bands) => SpectrumReady?.Invoke(bands);
        public void Dispose() => Interlocked.Increment(ref DisposeCalls);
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

    [Fact]
    public void PendingSelection_CannotReplaceNewerSelectionOrRestartAfterStop()
    {
        var engine = new FakePlaybackEngine();
        using var audio = new AudioService(engine, new FakeTtsOutput());
        var first = MakeLocalTrack("First");
        var second = MakeLocalTrack("Second");
        var firstIntent = audio.BeginTrackSelection();
        var secondIntent = audio.BeginTrackSelection();

        Assert.True(audio.TryPlayTrackSelection(second, secondIntent));
        Assert.False(audio.TryPlayTrackSelection(first, firstIntent));
        var interruptedIntent = audio.BeginTrackSelection();
        audio.Stop();
        Assert.False(audio.TryPlayTrackSelection(first, interruptedIntent));
        var pausedIntent = audio.BeginTrackSelection();
        audio.Pause();
        Assert.False(audio.TryPlayTrackSelection(first, pausedIntent));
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

        Assert.True(audio.TryPlayTrackSelection(requested, intent));
        Assert.Equal(requested.Id, Assert.Single(engine.OpenedRequests).TrackId);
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
}
