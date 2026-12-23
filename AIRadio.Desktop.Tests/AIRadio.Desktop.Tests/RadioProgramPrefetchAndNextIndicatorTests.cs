using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class RadioProgramPrefetchAndNextIndicatorTests
{
    private static List<OnlineTrack> MakeBatch(string prefix, int count) =>
        Enumerable.Range(1, count)
            .Select(i => new OnlineTrack
            {
                Id = $"audius:{prefix}:{i}",
                Title = $"{prefix} Song {i}",
                Artist = $"{prefix} Artist {i}",
                Source = "audius"
            })
            .ToList();

    private static Track NewTrack(string id, string title) => new()
    {
        Id = id,
        SourceId = $"audius:{id}",
        Title = title,
        Artist = "Artist",
        FilePath = $"https://203.0.113.42/{id}.mp3"
    };

    [Fact]
    public async Task PrefetchNextProgramIfLowAsync_TriggersAtSecondToLastTrack_AndPromotesInstantlyWithoutExtraLlmCall()
    {
        var llm = new Mock<ILLMService>();
        var search = new Mock<IMusicSearchService>();
        var llmCalls = 0;

        llm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ReturnsAsync(() =>
            {
                var call = Interlocked.Increment(ref llmCalls);
                return call == 1 ? "batch1a\nbatch1b\nbatch1c" : "batch2a\nbatch2b\nbatch2c";
            });
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), 8))
            .ReturnsAsync((string query, int _) => MakeBatch(query, 2));
        search.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => $"https://203.0.113.10/{id}.mp3");

        var service = new RecommendationService(llm.Object, search.Object);
        var req = new RecommendationRequest { UserIntentKey = RecommendationIntentKeys.ContinueStation };

        // 生成首期 5 首节目单
        var first = await service.GetNextTrackAsync(req);
        Assert.NotNull(first);
        Assert.Equal(1, llmCalls);
        var program1 = service.CurrentProgram;
        Assert.NotNull(program1);
        Assert.Equal(5, program1!.Tracks.Count);

        // 第 1、2、3 首（剩余 4/3/2 > 1）：高于水位线，不触发预编排
        Assert.False(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.NotNull(await service.GetNextTrackAsync(req)); // #2
        Assert.False(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.NotNull(await service.GetNextTrackAsync(req)); // #3
        Assert.False(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.Equal(1, llmCalls);
        Assert.False(service.HasPrefetchedProgram);

        // 第 4 首（倒数第二首，剩余 1 <= 1）：触发后台预编排，且不提前覆盖 CurrentProgram
        var fourth = await service.GetNextTrackAsync(req);
        Assert.NotNull(fourth);
        Assert.True(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.Equal(2, llmCalls);
        Assert.True(service.HasPrefetchedProgram);
        Assert.Same(program1, service.CurrentProgram);

        // 已就绪时重复检查不重复请求
        Assert.False(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.Equal(2, llmCalls);

        // 第 5 首（最后一首）仍从第一期取出，CurrentProgram 仍为第一期
        var fifth = await service.GetNextTrackAsync(req);
        Assert.NotNull(fifth);
        Assert.Same(program1, service.CurrentProgram);
        Assert.Equal(2, llmCalls);

        // 第 6 首（第一期耗尽后切歌）：零等待提升预编排缓冲，不发起第 3 次 LLM 请求
        var sixth = await service.GetNextTrackAsync(req);
        Assert.NotNull(sixth);
        Assert.Equal(2, llmCalls);
        Assert.NotSame(program1, service.CurrentProgram);
        Assert.False(service.HasPrefetchedProgram);
        Assert.StartsWith("audius:batch2", sixth!.SourceId);
    }

    [Fact]
    public async Task PrefetchNextProgramIfLowAsync_DoesNotBlockManualNextForRemainingTrack()
    {
        var llm = new Mock<ILLMService>();
        var search = new Mock<IMusicSearchService>();
        var prefetchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefetchRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var llmCalls = 0;

        llm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .Returns(() =>
            {
                var call = Interlocked.Increment(ref llmCalls);
                if (call == 1)
                    return Task.FromResult("b1a\nb1b\nb1c");
                prefetchStarted.TrySetResult(true);
                return prefetchRelease.Task;
            });
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), 8))
            .ReturnsAsync((string query, int _) => MakeBatch(query, 2));
        search.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => $"https://203.0.113.11/{id}.mp3");

        var service = new RecommendationService(llm.Object, search.Object);
        var req = new RecommendationRequest { UserIntentKey = RecommendationIntentKeys.ContinueStation };

        for (var i = 0; i < 4; i++)
            Assert.NotNull(await service.GetNextTrackAsync(req));

        // 倒数第二首启动预编排，后台卡在 LLM 等待
        var prefetchTask = service.PrefetchNextProgramIfLowAsync(req);
        await prefetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 后台预编排卡住期间，手动取当前节目单的第 5 首必须立刻返回、不被阻塞
        var fifth = await service.GetNextTrackAsync(req).WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.NotNull(fifth);
        Assert.StartsWith("audius:b1", fifth!.SourceId);

        // 此时第一期已空，再取下一首应合并等待同一条在途预编排，不发起第 3 次 LLM
        var sixthTask = service.GetNextTrackAsync(req);
        Assert.False(sixthTask.IsCompleted);
        prefetchRelease.SetResult("b2a\nb2b\nb2c");

        var sixth = await sixthTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(await prefetchTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.NotNull(sixth);
        Assert.StartsWith("audius:b2", sixth!.SourceId);
        Assert.Equal(2, llmCalls);
    }

    [Fact]
    public async Task PrefetchInvalidation_SetMoodBiasAndUpdateSceneMode_CancelsAndDiscardsStalePrefetch()
    {
        var llm = new Mock<ILLMService>();
        var search = new Mock<IMusicSearchService>();
        var llmCalls = 0;

        llm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ReturnsAsync(() =>
            {
                var call = Interlocked.Increment(ref llmCalls);
                return call switch
                {
                    1 => "init1\ninit2\ninit3",
                    2 => "stale1\nstale2\nstale3",
                    _ => "fresh1\nfresh2\nfresh3"
                };
            });
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), 8))
            .ReturnsAsync((string query, int _) => MakeBatch(query, 2));
        search.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => $"https://203.0.113.12/{id}.mp3");

        var service = new RecommendationService(llm.Object, search.Object);
        var req = new RecommendationRequest { UserIntentKey = RecommendationIntentKeys.ContinueStation };

        for (var i = 0; i < 4; i++)
            await service.GetNextTrackAsync(req);

        Assert.True(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.True(service.HasPrefetchedProgram);

        // 切换氛围偏好必须立刻作废旧预编排缓冲
        service.SetMoodBias("calm");
        Assert.False(service.HasPrefetchedProgram);

        var fresh = await service.GetNextTrackAsync(req);
        Assert.NotNull(fresh);
        Assert.StartsWith("audius:fresh", fresh!.SourceId);
        Assert.Equal(3, llmCalls);

        // 同样验证场景切换作废预编排
        for (var i = 0; i < 3; i++)
            await service.GetNextTrackAsync(req);
        Assert.True(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.True(service.HasPrefetchedProgram);

        service.UpdateSceneMode(RadioSceneMode.Sleep);
        Assert.False(service.HasPrefetchedProgram);
    }

    [Fact]
    public async Task PrefetchPromotion_SkipsNewlyDislikedTrack()
    {
        var llm = new Mock<ILLMService>();
        var search = new Mock<IMusicSearchService>();
        var llmCalls = 0;

        llm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ReturnsAsync(() => Interlocked.Increment(ref llmCalls) == 1 ? "p1" : "p2");
        search.Setup(x => x.SearchAsync("p1", 8))
            .ReturnsAsync(MakeBatch("p1", 2));
        search.Setup(x => x.SearchAsync("p2", 8))
            .ReturnsAsync(MakeBatch("p2", 2));
        search.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => $"https://203.0.113.13/{id}.mp3");

        var service = new RecommendationService(llm.Object, search.Object);
        var req = new RecommendationRequest();

        // 2 首节目单：取第 1 首后剩余 1 首即触发预编排 p2
        Assert.NotNull(await service.GetNextTrackAsync(req));
        Assert.True(await service.PrefetchNextProgramIfLowAsync(req));
        // 取完第 2 首
        Assert.NotNull(await service.GetNextTrackAsync(req));

        // 提升前拉黑 p2 第 1 首
        service.RecordFeedback(new UserMusicFeedback
        {
            TrackId = "audius:p2:1",
            Action = MusicFeedbackAction.Dislike
        });

        var promoted = await service.GetNextTrackAsync(req);
        Assert.NotNull(promoted);
        Assert.Equal("audius:p2:2", promoted!.SourceId);
        Assert.Equal(2, llmCalls);
    }

    [Fact]
    public async Task PrefetchNextProgramIfLowAsync_DoesNothingBeforeFirstProgramExists()
    {
        var llm = new Mock<ILLMService>();
        var search = new Mock<IMusicSearchService>();
        var service = new RecommendationService(llm.Object, search.Object);

        Assert.False(await service.PrefetchNextProgramIfLowAsync(new RecommendationRequest()));

        llm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Never);
        search.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        Assert.False(service.HasPrefetchedProgram);
    }

    [Fact]
    public async Task PrefetchedBuffer_ExpiresAfterTtl_AndFallsBackToFreshProgram()
    {
        var now = new DateTime(2026, 12, 8, 12, 0, 0);
        var llm = new Mock<ILLMService>();
        var search = new Mock<IMusicSearchService>();
        var llmCalls = 0;
        llm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ReturnsAsync(() => $"gen{Interlocked.Increment(ref llmCalls)}");
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), 8))
            .ReturnsAsync((string query, int _) => MakeBatch(query, 2));
        search.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => $"https://203.0.113.14/{id}.mp3");

        var service = new RecommendationService(llm.Object, search.Object, profile: null, clock: () => now);
        var req = new RecommendationRequest();

        Assert.NotNull(await service.GetNextTrackAsync(req));
        Assert.True(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.True(service.HasPrefetchedProgram);

        // 未过期：仍可零等待提升
        now = now.AddMinutes(10);
        Assert.True(service.HasPrefetchedProgram);

        // 过期：缓冲丢弃，耗尽后现场生成新一期
        now = now.AddMinutes(10);
        Assert.False(service.HasPrefetchedProgram);
        Assert.NotNull(await service.GetNextTrackAsync(req)); // 第 2 首，当前单耗尽
        var callsBefore = llmCalls;
        var fresh = await service.GetNextTrackAsync(req);
        Assert.NotNull(fresh);
        Assert.Equal(callsBefore + 1, llmCalls);
        Assert.StartsWith("audius:gen3", fresh!.SourceId);
    }

    [Fact]
    public async Task PrefetchFailureCooldown_PreventsRepeatedEmptyRetriesUntilCooldownExpires()
    {
        var now = new DateTime(2026, 12, 8, 12, 0, 0);
        var llm = new Mock<ILLMService>();
        var search = new Mock<IMusicSearchService>();
        var llmCalls = 0;
        var firstProgram = true;

        llm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref llmCalls);
                return "seed";
            });
        search.Setup(x => x.SearchAsync(It.IsAny<string>(), 8))
            .ReturnsAsync((string query, int _) =>
            {
                if (!firstProgram)
                    return new List<OnlineTrack>();
                return MakeBatch(query, 1);
            });
        search.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => $"https://203.0.113.15/{id}.mp3");

        var service = new RecommendationService(llm.Object, search.Object, profile: null, clock: () => now);
        var req = new RecommendationRequest();

        // 首期节目单只有 1 首，取走后剩余 0，之后的预编排搜索全空
        Assert.NotNull(await service.GetNextTrackAsync(req));
        firstProgram = false;
        var baseline = llmCalls;

        Assert.False(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.Equal(baseline + 1, llmCalls);

        // 冷却期内不再重复请求
        now = now.AddSeconds(10);
        Assert.False(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.Equal(baseline + 1, llmCalls);

        // 超过 30 秒冷却后允许再次尝试
        now = now.AddSeconds(25);
        Assert.False(await service.PrefetchNextProgramIfLowAsync(req));
        Assert.Equal(baseline + 2, llmCalls);
    }

    [Fact]
    public void MainWindowViewModel_CuratedQueue_TriggersPrefetchOnlyAtSecondToLastOrLastInRadioMode()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        try
        {
            var trackChanged = new Subject<Track?>();
            var stateChanged = new Subject<PlaybackState>();
            var repeatMode = "radio";
            var queue = new[]
            {
                NewTrack("q1", "Q1"),
                NewTrack("q2", "Q2"),
                NewTrack("q3", "Q3"),
                NewTrack("q4", "Q4")
            };
            var queueIndex = 0;
            Track? current = queue[0];

            var audio = new Mock<IAudioService>();
            audio.SetupGet(x => x.RepeatMode).Returns(() => repeatMode);
            audio.SetupGet(x => x.IsPlaying).Returns(true);
            audio.SetupGet(x => x.CurrentTrack).Returns(() => current);
            audio.SetupGet(x => x.Playlist).Returns(Array.Empty<Track>());
            audio.SetupGet(x => x.PlaybackQueue).Returns(() => queue);
            audio.SetupGet(x => x.PlaybackQueueIndex).Returns(() => queueIndex);
            audio.SetupGet(x => x.TrackChanged).Returns(trackChanged);
            audio.SetupGet(x => x.StateChanged).Returns(stateChanged);
            audio.SetupGet(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
            audio.SetupGet(x => x.TrackEnded).Returns(new Subject<Track?>());
            audio.SetupGet(x => x.SpectrumData).Returns(new Subject<float[]>());
            audio.SetupGet(x => x.PlaybackRecoveryNotices).Returns(new Subject<PlaybackRecoveryNotice>());
            audio.SetupGet(x => x.TrackMediaInfo).Returns(new Subject<TrackMediaInfo>());
            audio.SetupGet(x => x.TtsStateChanged).Returns(new Subject<bool>());
            audio.SetupGet(x => x.TtsError).Returns(new Subject<string>());

            var prefetchedRequests = new List<RecommendationRequest>();
            var recommendations = new Mock<IRecommendationService>();
            recommendations.SetupGet(x => x.RecentlyPlayed).Returns(Array.Empty<Track>());
            recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());
            recommendations.Setup(x => x.PrefetchNextProgramIfLowAsync(
                    It.IsAny<RecommendationRequest>(), It.IsAny<CancellationToken>()))
                .Callback<RecommendationRequest, CancellationToken>((r, _) => prefetchedRequests.Add(r))
                .ReturnsAsync(true);

            var llm = new Mock<ILLMService>();
            var dj = new Mock<IDJService>();
            var search = new Mock<IMusicSearchService>();
            var storage = new Mock<ISecureStorage>();
            var stt = new Mock<ISttService>();
            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempDir);
            try
            {
            using var vm = new MainWindowViewModel(
                audio.Object,
                dj.Object,
                llm.Object,
                storage.Object,
                search.Object,
                stt.Object,
                playlistFile: System.IO.Path.Combine(tempDir, "playlist.json"),
                settingsFile: System.IO.Path.Combine(tempDir, "settings.json"),
                recommendationService: recommendations.Object);

            // 播第 1、2 首（剩余 3、2 首）：不触发预编排
            queueIndex = 0; current = queue[0];
            trackChanged.OnNext(current);
            queueIndex = 1; current = queue[1];
            trackChanged.OnNext(current);
            Assert.Empty(prefetchedRequests);

            // 播第 3 首（倒数第二首，剩余 1 首）：触发预编排，且排除即将播的第 4 首
            queueIndex = 2; current = queue[2];
            trackChanged.OnNext(current);
            Assert.Single(prefetchedRequests);
            Assert.Contains(prefetchedRequests[0].ExcludedTracks, t => t.SourceId == queue[3].SourceId);

            // 播第 4 首（最后一首，剩余 0 首）：仍允许触发水位检查
            queueIndex = 3; current = queue[3];
            trackChanged.OnNext(current);
            Assert.Equal(2, prefetchedRequests.Count);

            // 切到非电台模式后：即使在最后一首也不触发预编排
            repeatMode = "list";
            trackChanged.OnNext(current);
            stateChanged.OnNext(PlaybackState.Playing);
            Assert.Equal(2, prefetchedRequests.Count);
            }
            finally
            {
                try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
        finally
        {
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void MainWindowViewModel_ShuffledContext_UsesRemainingUnplayedTracksForPrefetchWindow()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        try
        {
            var trackChanged = new Subject<Track?>();
            var stateChanged = new Subject<PlaybackState>();
            var queue = new[]
            {
                NewTrack("q1", "Q1"),
                NewTrack("q2", "Q2"),
                NewTrack("q3", "Q3"),
                NewTrack("q4", "Q4")
            };
            var queueIndex = 3;
            Track? current = queue[3];
            IReadOnlyList<Track> remaining = new[] { queue[0], queue[1], queue[2] };

            var audio = new Mock<IAudioService>();
            audio.SetupGet(x => x.RepeatMode).Returns("radio");
            audio.SetupGet(x => x.IsPlaying).Returns(true);
            audio.SetupGet(x => x.CurrentTrack).Returns(() => current);
            audio.SetupGet(x => x.Playlist).Returns(Array.Empty<Track>());
            audio.SetupGet(x => x.PlaybackQueue).Returns(() => queue);
            audio.SetupGet(x => x.PlaybackQueueIndex).Returns(() => queueIndex);
            audio.Setup(x => x.TryGetRemainingPlaybackContextTracks(out It.Ref<IReadOnlyList<Track>>.IsAny))
                .Returns((out IReadOnlyList<Track> r) =>
                {
                    r = remaining;
                    return true;
                });
            audio.SetupGet(x => x.TrackChanged).Returns(trackChanged);
            audio.SetupGet(x => x.StateChanged).Returns(stateChanged);
            audio.SetupGet(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
            audio.SetupGet(x => x.TrackEnded).Returns(new Subject<Track?>());
            audio.SetupGet(x => x.SpectrumData).Returns(new Subject<float[]>());
            audio.SetupGet(x => x.PlaybackRecoveryNotices).Returns(new Subject<PlaybackRecoveryNotice>());
            audio.SetupGet(x => x.TrackMediaInfo).Returns(new Subject<TrackMediaInfo>());
            audio.SetupGet(x => x.TtsStateChanged).Returns(new Subject<bool>());
            audio.SetupGet(x => x.TtsError).Returns(new Subject<string>());

            var prefetchedRequests = new List<RecommendationRequest>();
            var recommendations = new Mock<IRecommendationService>();
            recommendations.SetupGet(x => x.RecentlyPlayed).Returns(Array.Empty<Track>());
            recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());
            recommendations.Setup(x => x.PrefetchNextProgramIfLowAsync(
                    It.IsAny<RecommendationRequest>(), It.IsAny<CancellationToken>()))
                .Callback<RecommendationRequest, CancellationToken>((r, _) => prefetchedRequests.Add(r))
                .ReturnsAsync(true);

            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempDir);
            try
            {
                using var vm = new MainWindowViewModel(
                    audio.Object,
                    new Mock<IDJService>().Object,
                    new Mock<ILLMService>().Object,
                    new Mock<ISecureStorage>().Object,
                    new Mock<IMusicSearchService>().Object,
                    new Mock<ISttService>().Object,
                    playlistFile: System.IO.Path.Combine(tempDir, "playlist.json"),
                    settingsFile: System.IO.Path.Combine(tempDir, "settings.json"),
                    recommendationService: recommendations.Object);

                // 虽然当前下标已在末尾（index 3），但随机下仍有 3 首未播 -> 不得提前触发预编排
                trackChanged.OnNext(current);
                Assert.Empty(prefetchedRequests);

                // 当仅剩 1 首未播（即使当前落在 index 0、剩余曲目是 index 1）-> 应触发预编排并排除该曲
                queueIndex = 0;
                current = queue[0];
                remaining = new[] { queue[1] };
                trackChanged.OnNext(current);
                Assert.Single(prefetchedRequests);
                Assert.Contains(prefetchedRequests[0].ExcludedTracks, t => t.SourceId == queue[1].SourceId);
            }
            finally
            {
                try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
        finally
        {
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task AudioService_NextAdvancePending_TracksWaitAndCancelsOnStop()
    {
        var svc = new AudioService();
        try
        {
            svc.SetRepeatMode("radio");
            var states = new List<bool>();
            using var sub = svc.NextAdvancePending.Subscribe(s => states.Add(s));

            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<Track?>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.SetNextCallback(ct =>
            {
                entered.TrySetResult(ct);
                return gate.Task;
            });

            svc.Next();
            var callbackToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new[] { true }, states);
            Assert.False(callbackToken.IsCancellationRequested);

            // 等待期间用户点停止：立即清除等待态并取消回调令牌
            svc.Stop();
            Assert.Equal(new[] { true, false }, states);
            Assert.True(callbackToken.IsCancellationRequested);

            // 同样验证 Previous() 的早返回分支（空歌单）也会立即取消在途 Next 回调并清除等待态
            var entered2 = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate2 = new TaskCompletionSource<Track?>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.SetNextCallback(ct =>
            {
                entered2.TrySetResult(ct);
                return gate2.Task;
            });
            svc.Next();
            var callbackToken2 = await entered2.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new[] { true, false, true }, states);
            svc.Previous();
            Assert.Equal(new[] { true, false, true, false }, states);
            Assert.True(callbackToken2.IsCancellationRequested);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void AudioService_PlaybackQueueIndex_TracksContextPosition()
    {
        var svc = new AudioService();
        try
        {
            Assert.Equal(-1, svc.PlaybackQueueIndex);
            svc.SetRepeatMode("list");
            svc.StartPlaybackContext(new[] { NewTrack("a", "A"), NewTrack("b", "B"), NewTrack("c", "C") }, startIndex: 0);
            Assert.Equal(0, svc.PlaybackQueueIndex);

            svc.Next();
            Assert.Equal(1, svc.PlaybackQueueIndex);

            svc.ClearPlaybackContext();
            Assert.Equal(-1, svc.PlaybackQueueIndex);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task PlayerViewModel_NextAdvanceIndicator_SuppressesBriefWait_AndShowsSlowWaitWithLocalizedTip()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        AppLanguage.Apply("zh");
        try
        {
            var pending = new Subject<bool>();
            var audio = new Mock<IAudioService>();
            audio.SetupGet(x => x.RepeatMode).Returns("radio");
            audio.SetupGet(x => x.TrackChanged).Returns(new Subject<Track?>());
            audio.SetupGet(x => x.StateChanged).Returns(new Subject<PlaybackState>());
            audio.SetupGet(x => x.PositionChanged).Returns(new Subject<TimeSpan>());
            audio.SetupGet(x => x.NextAdvancePending).Returns(pending);

            using var vm = new PlayerViewModel(audio.Object, TimeSpan.FromMilliseconds(80));
            Assert.False(vm.IsAdvancingNext);
            Assert.Equal("下一首", vm.NextTrackTip);

            // 瞬切（< 80ms 回落 false）：不闪烁等待态
            pending.OnNext(true);
            await Task.Delay(20);
            pending.OnNext(false);
            await Task.Delay(90);
            Assert.False(vm.IsAdvancingNext);
            Assert.Equal("下一首", vm.NextTrackTip);

            // 慢切（超过 80ms）：切换至等待态并更新中英文提示
            pending.OnNext(true);
            await Task.Delay(130);
            Assert.True(vm.IsAdvancingNext);
            Assert.Equal("正在找下一首…", vm.NextTrackTip);

            AppLanguage.Apply("en");
            Assert.Equal("Finding next track...", vm.NextTrackTip);

            // 结束瞬间立即恢复
            pending.OnNext(false);
            Assert.False(vm.IsAdvancingNext);
            Assert.Equal("Next", vm.NextTrackTip);
        }
        finally
        {
            AppLanguage.Apply("zh");
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void PlayerDeckAndCompactPlayer_NextButtonWaitingState_SwapsIconWithoutChangingBounds()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        AppLanguage.Apply("zh");
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? mainWindow = null;
        Window? compactWindow = null;
        var theme = new FluentTheme();
        var app = Application.Current!;
        app.Styles.Add(theme);
        try
        {
            mainWindow = new MainWindow { DataContext = vm, Width = 760, Height = 760, IsExplicitExit = true };
            mainWindow.Show();
            var compactView = new CompactPlayer { DataContext = vm };
            compactWindow = new Window { Content = compactView, Width = 420, Height = 96 };
            compactWindow.Show();
            Dispatcher.UIThread.RunJobs();

            var deck = mainWindow.FindDescendantOfType<PlayerDeck>()!;
            var nextButton = deck.FindControl<Button>("NextButton")!;
            var nextIcon = deck.FindControl<PathIcon>("NextIcon")!;
            var nextSpinner = deck.FindControl<Avalonia.Controls.Shapes.Path>("NextWaitingSpinner")!;

            var compactNextButton = compactView.FindControl<Button>("CompactNextButton")!;
            var compactNextIcon = compactView.FindControl<PathIcon>("CompactNextIcon")!;
            var compactNextSpinner = compactView.FindControl<Avalonia.Controls.Shapes.Path>("CompactNextWaitingSpinner")!;

            var initialDeckBounds = nextButton.Bounds;
            var initialCompactBounds = compactNextButton.Bounds;

            Assert.True(nextIcon.IsVisible);
            Assert.False(nextSpinner.IsVisible);
            Assert.DoesNotContain("active", nextSpinner.Classes);
            Assert.True(compactNextIcon.IsVisible);
            Assert.False(compactNextSpinner.IsVisible);

            vm.PlayerVM.IsAdvancingNext = true;
            Dispatcher.UIThread.RunJobs();

            Assert.False(nextIcon.IsVisible);
            Assert.True(nextSpinner.IsVisible);
            Assert.Contains("active", nextSpinner.Classes);
            Assert.Equal(initialDeckBounds, nextButton.Bounds);

            Assert.False(compactNextIcon.IsVisible);
            Assert.True(compactNextSpinner.IsVisible);
            Assert.Contains("active", compactNextSpinner.Classes);
            Assert.Equal(initialCompactBounds, compactNextButton.Bounds);

            vm.PlayerVM.IsAdvancingNext = false;
            Dispatcher.UIThread.RunJobs();

            Assert.True(nextIcon.IsVisible);
            Assert.False(nextSpinner.IsVisible);
            Assert.DoesNotContain("active", nextSpinner.Classes);
        }
        finally
        {
            compactWindow?.Close();
            mainWindow?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            AppLanguage.Apply("zh");
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
