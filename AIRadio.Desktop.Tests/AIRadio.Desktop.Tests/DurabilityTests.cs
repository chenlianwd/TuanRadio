using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 耐久性回归：把「发布前人工验证清单」中可自动化的部分固化为循环/并发压力——
/// 电台连续续播、自然结束并发单飞、真实多曲连播、画像跨会话积累、
/// 播放列表混合并发写盘、聊天长对话画像注入（docs/plans：P3 自动化耐久测试）。
/// 人工部分（无输出设备/睡眠唤醒/进程内存观察）仍需真人执行。
/// </summary>
public class DurabilityTests
{
    private static string CreateTempFile(string fileName)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests.Durability", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    private static Track MakeTrack(string sourceId) => new()
    {
        Id = sourceId,
        SourceId = sourceId,
        Title = $"歌{sourceId}",
        Artist = $"歌手{sourceId}",
        FilePath = $"http://example.com/{sourceId}.mp3"
    };

    private static Mock<IAudioService> CreateAudioMock(List<Track> playlist, Func<Track?> currentTrack)
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
        audio.Setup(x => x.SpectrumData).Returns(new Subject<float[]>());
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.Playlist).Returns(() => playlist.AsReadOnly());
        audio.Setup(x => x.CurrentTrack).Returns(currentTrack);
        audio.Setup(x => x.RepeatMode).Returns("radio");
        audio.Setup(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()))
            .Callback<IEnumerable<Track>>(tracks => playlist.AddRange(tracks));
        return audio;
    }

    private static Task InvokeAutoRadioAsync(MainWindowViewModel vm, Track current)
        => vm.HandleAutoRadioTrackEndedAsync(current, default);

    private static (MainWindowViewModel Vm, Func<Track?> Current, Mock<IRecommendationService> Rec, IDisposable Life) CreateRadioVm()
    {
        var playlist = new List<Track>();
        // 同一局部变量被两个闭包共享：current() 读、PlayOneShot/PlayTrack 回调写（模拟真实 TrackChanged 推进）
        var currentTrack = MakeTrack("seed");
        var audio = CreateAudioMock(playlist, () => currentTrack);
        audio.Setup(x => x.PlayTrack(It.IsAny<Track>()))
            .Callback<Track>(t => currentTrack = t);
        audio.Setup(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()))
            .Callback<Track, string?>((t, _) => currentTrack = t);

        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(false);
        dj.Setup(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track>(), It.IsAny<Track>()))
            .ReturnsAsync(new DJScript { Text = "串场", Expression = "smile", Motion = "wave" });

        var counter = 0;
        var rec = new Mock<IRecommendationService>();
        rec.SetupGet(x => x.CurrentProgram).Returns((RadioProgram?)null);
        rec.SetupGet(x => x.RecentlyPlayed).Returns(Array.Empty<Track>());
        rec.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());
        rec.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(() => MakeTrack($"radio-{Interlocked.Increment(ref counter)}"));

        var vm = new MainWindowViewModel(
            audio.Object,
            dj.Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            CreateTempFile("playlist.json"),
            CreateTempFile("settings.json"),
            recommendationService: rec.Object);

        return (vm, () => currentTrack, rec, new DisposableAction(vm.Dispose));
    }

    private sealed class DisposableAction(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    [Fact]
    public async Task RadioAutoAdvance_ThirtyConsecutiveEndings_KeepsPlaylistConsistent()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var (vm, current, rec, life) = CreateRadioVm();
        try
        {
            vm.PlaylistVM.AddExternalTrack(MakeTrack("seed"));

            for (var i = 1; i <= 30; i++)
            {
                await InvokeAutoRadioAsync(vm, current()!);
                Assert.Equal("radio-" + i, current()!.SourceId);
            }

            // 电台推荐瞬态插播：持久歌单恒定（只剩显式加入的 seed），当前曲逐轮推进
            Assert.Single(vm.PlaylistVM.Tracks);
            Assert.Equal("seed", vm.PlaylistVM.Tracks[0].SourceId);
            Assert.Equal("radio-30", current()!.SourceId);
            // 30 轮后推荐管线仍健康（未被中途击穿成 DJ 兜底）
            rec.Verify(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()), Times.Exactly(30));
        }
        finally
        {
            life.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task AutoAdvance_ConcurrentEndingsAreSingleFlight_NoCorruptionAcrossVolleys()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var (vm, current, rec, life) = CreateRadioVm();
        try
        {
            vm.PlaylistVM.AddExternalTrack(MakeTrack("seed"));

            for (var volley = 0; volley < 8; volley++)
            {
                var trackAtVolley = current()!;
                var before = vm.PlaylistVM.Tracks.Count;
                // 同一曲的并发自然结束：单飞守卫（_autoRadioAdvancing）只放行一个，
                // 其余立即返回；等门期间的迟到者由 staleness 复查作废
                await Task.WhenAll(Enumerable.Range(0, 6)
                    .Select(_ => InvokeAutoRadioAsync(vm, trackAtVolley)));
                // 推荐瞬态插播后歌单不再增长：并发轮次前后恒定，无重复副本
                Assert.Equal(before, vm.PlaylistVM.Tracks.Count);
            }

            // 单飞守护：每轮恰一次推荐（去持久化后歌单计数恒定不再能捕获重复推进，
            // 改锚定推荐调用数——6 并发 × 8 轮全跑会是 48）
            rec.Verify(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()), Times.Exactly(8));

            // 全程无重复身份、当前曲始终有效且在推进
            var ids = vm.PlaylistVM.Tracks.Select(t => t.SourceId).ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
            Assert.StartsWith("radio-", current()!.SourceId);
        }
        finally
        {
            life.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    /// <summary>生成指定毫秒数的静音 WAV（16bit 单声道 8kHz），供真实播放链路耐久使用。</summary>
    private static string WriteSilenceWav(string path, int durationMs)
    {
        const int rate = 8000;
        var dataLen = (int)(rate * durationMs / 1000.0) * 2;
        using var stream = new FileStream(path, FileMode.Create);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataLen);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataLen);
        writer.Write(new byte[dataLen]);
        return path;
    }

    [Fact]
    public async Task RealPlayback_RepeatedPauseDoesNotRestartAudio()
    {
        var dir = Directory.CreateTempSubdirectory("tr-pause-");
        try
        {
            var path = WriteSilenceWav(Path.Combine(dir.FullName, "pause.wav"), 12000);
            using var engine = new LibVlcPlaybackEngine("--aout=dummy");
            var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.Playing += _ =>
            {
                if (paused.Task.IsCompleted) resumed.TrySetResult();
                else playing.TrySetResult();
            };
            engine.Paused += _ => paused.TrySetResult();
            var timeout = TimeSpan.FromSeconds(10);
            engine.OpenAndPlay(new PlaybackMediaRequest(1, "pause", "silence", path,
                IsUrl: false, IsLiveStream: false, ResumePositionMs: null, Headers: null, CollectMediaInfo: false));
            await playing.Task.WaitAsync(timeout);
            engine.Pause();
            await paused.Task.WaitAsync(timeout);
            engine.Pause();
            await Task.Delay(500);
            Assert.False(resumed.Task.IsCompleted);
            engine.Play();
            await resumed.Task.WaitAsync(timeout);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task RealPlayback_TruncatedHttp_ResumesAtMissingByteAndEnds()
    {
        var dir = Directory.CreateTempSubdirectory("tr-disconnect-");
        try
        {
            var path = WriteSilenceWav(Path.Combine(dir.FullName, "stream.wav"), 12000);
            await using var server = new TuanRadio.Plugins.Example.ToneServer(
                File.ReadAllBytes(path), cutAt: 44 + 6 * 16000);
            using var engine = new LibVlcPlaybackEngine("--aout=dummy");
            var minutes = int.TryParse(Environment.GetEnvironmentVariable("TUANRADIO_HTTP_SOAK_MINUTES"), out var n)
                ? Math.Clamp(n, 0, 720) : 0;
            var watch = Stopwatch.StartNew();
            var active = TimeSpan.Zero;
            var measureRetained = Environment.GetEnvironmentVariable("TUANRADIO_SOAK_COLLECT") == "1";
            var timeout = TimeSpan.FromSeconds(45);
            var index = 0;
            do
            {
                var start = watch.Elapsed;
                var before = Volatile.Read(ref server.ResumedTransfers);
                var ended = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                void End(int generation) => ended.TrySetResult(generation);
                void Error(int generation) => ended.TrySetException(new IOException($"Playback failed for generation {generation}"));
                engine.EndReached += End;
                engine.EncounteredError += Error;
                try
                {
                    engine.OpenAndPlay(new PlaybackMediaRequest(++index, "stream", "silence", server.Address,
                        IsUrl: true, IsLiveStream: false, ResumePositionMs: null, Headers: null, CollectMediaInfo: false));
                    Assert.Equal(index, await ended.Task.WaitAsync(timeout));
                    Assert.True(Volatile.Read(ref server.ResumedTransfers) > before, "Missing HTTP range retry at byte 96044");
                }
                finally
                {
                    engine.EndReached -= End;
                    engine.EncounteredError -= Error;
                }
                if (minutes > 0)
                {
                    // Windows 睡眠时等待计时器可暂停，墙钟仍前进。超出单曲时限的轮次单独记录。
                    var elapsed = watch.Elapsed;
                    if (elapsed - start <= timeout) active += elapsed - start;
                    else Console.WriteLine($"excluded={index} interval={elapsed - start}");
                    if (measureRetained && index % 6 == 0)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                        using var sample = Process.GetCurrentProcess();
                        Console.WriteLine($"retained={index} handles={sample.HandleCount} private={sample.PrivateMemorySize64} managed={GC.GetTotalMemory(false)} committed={GC.GetGCMemoryInfo().TotalCommittedBytes}");
                    }
                    using var process = Process.GetCurrentProcess();
                    Console.WriteLine($"http={index} elapsed={elapsed} resumes={server.ResumedTransfers} handles={process.HandleCount} private={process.PrivateMemorySize64} managed={GC.GetTotalMemory(false)} active={active}");
                }
            } while (active.TotalMinutes < minutes);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task RealPlayback_SilenceTracks_AdvanceThroughAll()
    {
        // 默认保持四首短测。耐久复验用同一批素材反复切换，避免文件数随轮次增长。
        var count = int.TryParse(Environment.GetEnvironmentVariable("TUANRADIO_SOAK_TRACKS"), out var n)
            ? Math.Clamp(n, 4, 20000) : 4;
        var measureRetained = Environment.GetEnvironmentVariable("TUANRADIO_SOAK_COLLECT") == "1";
        var dir = Directory.CreateTempSubdirectory("tr-silence-");
        try
        {
            var tracks = Enumerable.Range(0, 4)
                .Select(i => Track.FromFile(WriteSilenceWav(Path.Combine(dir.FullName, $"silence-{i}.wav"), 500)))
                .ToList();
            // 只量曲终到下一次 Playing 的事件间隔，虚拟输出不代表扬声器的静音时长。
            var engine = new LibVlcPlaybackEngine("--aout=dummy");
            var gaps = new System.Collections.Concurrent.ConcurrentQueue<double>();
            long previousEnd = 0;
            engine.EndReached += _ => Interlocked.Exchange(ref previousEnd, Stopwatch.GetTimestamp());
            engine.Playing += _ =>
            {
                var start = Interlocked.Exchange(ref previousEnd, 0);
                if (start != 0) gaps.Enqueue(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            };
            using var audio = new AudioService(engine, new NullTtsOutput());
            var endCount = 0;
            var allPlayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var ended = audio.TrackEnded.Subscribe(track =>
            {
                try
                {
                    var index = Interlocked.Increment(ref endCount);
                    Assert.Same(tracks[(index - 1) % tracks.Count], track);
                    if (index % 30 == 0)
                    {
                        // 仅诊断轮次显式回收。正常耐久测试保留运行时自身的回收节奏。
                        var collect = measureRetained && index % 120 == 0;
                        if (collect)
                        {
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
                            GC.Collect();
                        }
                        using var process = System.Diagnostics.Process.GetCurrentProcess();
                        Console.WriteLine($"ended={index} handles={process.HandleCount} private={process.PrivateMemorySize64} managed={GC.GetTotalMemory(false)} collected={collect}");
                    }
                    if (index >= count) allPlayed.TrySetResult(true);
                    else audio.PlayAtIndex(index % tracks.Count);
                }
                catch (Exception ex)
                {
                    allPlayed.TrySetException(ex);
                }
            });

            audio.LoadTracks(tracks);
            audio.PlayAtIndex(0);

            await allPlayed.Task.WaitAsync(TimeSpan.FromSeconds(26 + count * 2));
            Assert.Equal(count, endCount);
            var sorted = gaps.Order().ToArray();
            Assert.Equal(count - 1, sorted.Length);
            Console.WriteLine($"eventGapMs n={sorted.Length} p50={sorted[(sorted.Length - 1) / 2]:F1} " +
                $"p95={sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1]:F1} max={sorted[^1]:F1}");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task ListeningProfile_ThirtySessionRoundtrips_FileStaysValidAndCounterMonotonic()
    {
        var profileFile = CreateTempFile("listener-profile.json");
        var llm = new Mock<ILLMService>();
        var now = new DateTime(2026, 9, 17, 12, 0, 0);
        long expectedTotal = 0;

        try
        {
            for (var session = 1; session <= 30; session++)
            {
                var service = new ListeningProfileService(llm.Object, profileFile, () => now);
                await service.LoadAsync(CancellationToken.None);

                expectedTotal += 3;
                for (var e = 0; e < 3; e++)
                    service.RecordEvent(new ListeningEventData
                    {
                        Type = ListeningEventType.Played,
                        Title = $"歌{session}-{e}",
                        Artist = $"歌手{session % 5}",
                        Time = now.AddMinutes(e),
                    });
                await service.FlushAsync(CancellationToken.None);
                service.Dispose();

                // 每个会话结束后文件必须可解析且计数单调
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(profileFile));
                Assert.Equal(expectedTotal, doc.RootElement.GetProperty("TotalEventsIngested").GetInt64());
            }

            var finalService = new ListeningProfileService(llm.Object, profileFile, () => now);
            await finalService.LoadAsync(CancellationToken.None);
            Assert.Equal(expectedTotal, finalService.GetSnapshot().TotalEventsIngested);
            finalService.Dispose();
        }
        finally
        {
            if (File.Exists(profileFile))
                File.Delete(profileFile);
        }
    }

    [Fact]
    public async Task Playlist_MixedConcurrentAddsAndSaves_FileAlwaysParseable()
    {
        var playlistFile = CreateTempFile("playlist.json");
        var playlist = new List<Track>();
        Func<Track?> current = () => null;
        var audio = CreateAudioMock(playlist, current);
        var vm = new PlaylistViewModel(
            audio.Object,
            new Mock<IMusicSearchService>().Object,
            playlistFile);

        try
        {
            for (var round = 0; round < 15; round++)
            {
                var batch = Enumerable.Range(0, 2)
                    .Select(i => MakeTrack($"mix-{round}-{i}"))
                    .ToList();
                // AddExternalTrack 是 UI 亲和 API（生产链路经 Dispatcher.UIThread.Post 编组，
                // 见 MainWindowViewModel.GetNextTrackForAudioServiceAsync）：同线程顺序加入，
                // 落盘并发压力（直接保存 ×2 + AddExternalTrack 内部的 fire-and-forget 保存）
                vm.AddExternalTrack(batch[0]);
                vm.AddExternalTrack(batch[1]);
                await Task.WhenAll(vm.SaveAsync(), vm.SaveAsync());

                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(playlistFile));
                Assert.True(doc.RootElement.TryGetProperty("Tracks", out _));
            }

            Assert.Equal(30, vm.Tracks.Count);
            var ids = vm.Tracks.Select(t => t.SourceId).ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
        }
        finally
        {
            vm.Dispose();
        }
    }

    private sealed class FakeProfile : IListeningProfileService
    {
        public ListenerProfileSnapshot Snapshot { get; set; } = ListenerProfileSnapshot.Empty;
        public bool Enabled { get; set; } = true;

        public ListenerProfileSnapshot GetSnapshot() => Enabled ? Snapshot : ListenerProfileSnapshot.Empty;
        public void RecordEvent(ListeningEventData eventData) { }
        public void NotifyPlaybackStarted(Track track) { }
        public void NotifyPlaybackEndedNaturally(Track track) { }
        public void NotifyPositionSampled(Track track, TimeSpan position) { }
        public void NotifyTrackSwitched(Track? next) { }
        public void NotifyPlaybackPaused() { }
        public void Reset() { }
        public Task LoadAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RefreshDigestAsync(CancellationToken cancellationToken, bool force = false) => Task.CompletedTask;
        public void RecordListenerChat(string userMessage) { }
        public Task RefreshImpressionAsync(CancellationToken cancellationToken, bool force = false) => Task.CompletedTask;
        public bool RemoveDislikeEvents(string? title, string? artist) => false;
        public Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ChatLongConversation_SixtyRoundsWithProfile_HistoryCappedAndInjectionStable()
    {
        var llm = new Mock<ILLMService>();
        var captured = new List<List<ChatMessage>>();
        llm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ReturnsAsync("回复[calm]")
            .Callback<string, List<ChatMessage>>((_, history) => captured.Add(history.ToList()));

        var profile = new FakeProfile
        {
            Snapshot = new ListenerProfileSnapshot
            {
                TotalEventsIngested = ListeningProfileService.InjectionMinEvents,
                TopArtists = new[]
                {
                    new ArtistAffinity { Artist = "周杰伦", Score = 5, PlayCount = 10 },
                    new ArtistAffinity { Artist = "陈绮贞", Score = 3, PlayCount = 6 },
                    new ArtistAffinity { Artist = "五月天", Score = 2, PlayCount = 4 },
                },
                DislikeBlacklist = new[] { new ProfileMusicRef("不爱听", "某人") },
                Digest = new TasteDigestData { Text = "偏爱华语流行", Language = "zh" },
            },
        };
        var dj = new DJService(llm.Object, profile: profile);
        dj.Initialize(new DJProfile { Name = "小音", SystemPrompt = "测试人设", Language = "zh" });

        for (var round = 1; round <= 60; round++)
        {
            var response = await dj.GenerateChatResponseAsync($"第{round}句");
            Assert.Equal("回复[calm]", response);

            var history = captured[^1];
            // 历史裁剪恒定在上限（system + 10 对；首轮仅 system，用户消息是独立参数）
            Assert.InRange(history.Count, 1, 21);
            Assert.Equal(2, history[0].Content.Split("听众长期口味").Length);
            Assert.Contains("偏爱华语流行", history[0].Content);
        }

        // 满长对话后仍在裁剪上限内
        Assert.Equal(21, captured[^1].Count);
    }
}
