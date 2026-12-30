using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class MainWindowViewModelTests
{
    private static string CreateTempPlaylistFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "playlist.json");
    }

    private static string CreateTempSettingsFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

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

    [Fact]
    public async Task RadioNext_PlaysRecommendationAsTransientWithoutPlaylistWrite()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var audio = new AudioService();
        var dj = new Mock<IDJService>();
        var minimax = new Mock<ILLMService>();
        var storage = new Mock<ISecureStorage>();
        var search = new Mock<IMusicSearchService>();
        var stt = new Mock<ISttService>();

        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "Recommended",
            Artist = "AIRadio",
            FilePath = "http://example.com/recommended.mp3"
        };

        dj.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync(recommended);

        var vm = new MainWindowViewModel(
            audio,
            dj.Object,
            minimax.Object,
            storage.Object,
            search.Object,
            stt.Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile());

        try
        {
            vm.PlaylistVM.AddExternalTrack(new Track
            {
                Id = "current",
                SourceId = "test:current",
                Title = "Current",
                Artist = "AIRadio",
                FilePath = "http://example.com/current.mp3"
            });

            vm.PlayerVM.NextCommand.Execute().Subscribe();
            await Task.Delay(250);

            // 电台推荐 = 瞬态插播：当前曲正确、内部播放列表恰一份，持久歌单零写入
            Assert.DoesNotContain(vm.PlaylistVM.Tracks, t => t.SourceId == "test:recommended");
            Assert.Single(audio.Playlist, t => t.SourceId == "test:recommended");
            Assert.Equal("test:recommended", audio.CurrentTrack?.SourceId);
        }
        finally
        {
            vm.Dispose();
            audio.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task AutoRadio_DoesNotPlayStaleRecommendationAfterCurrentTrackChanges()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var current = new Track
        {
            Id = "current",
            SourceId = "test:current",
            Title = "Current",
            Artist = "AIRadio",
            FilePath = "http://example.com/current.mp3"
        };
        var next = new Track
        {
            Id = "next",
            SourceId = "test:next",
            Title = "Next",
            Artist = "AIRadio",
            FilePath = "http://example.com/next.mp3"
        };
        var playlist = new List<Track>();
        Track? currentTrack = current;
        var audio = CreateAudioMock(playlist, () => currentTrack);
        var dj = new Mock<IDJService>();
        var minimax = new Mock<ILLMService>();
        var storage = new Mock<ISecureStorage>();
        var search = new Mock<IMusicSearchService>();
        var stt = new Mock<ISttService>();

        dj.SetupGet(x => x.TtsEnabled).Returns(false);
        dj.Setup(x => x.GenerateTrackIntroductionAsync(current, next))
            .Callback(() => currentTrack = next)
            .ReturnsAsync(new DJScript { Text = "Next up", Expression = "smile", Motion = "wave" });

        var vm = new MainWindowViewModel(
            audio.Object,
            dj.Object,
            minimax.Object,
            storage.Object,
            search.Object,
            stt.Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile());

        try
        {
            vm.PlaylistVM.AddExternalTrack(current);
            vm.PlaylistVM.AddExternalTrack(next);

            await vm.HandleAutoRadioTrackEndedAsync(current, default);

            audio.Verify(x => x.PlayAtIndex(It.IsAny<int>()), Times.Never);
            audio.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptingTransitionStopsSpeechAndSkipsBothPlaybackPaths(bool useRecommendation)
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        try
        {
            var current = new Track { Id = "current", Title = "Current", FilePath = "current.mp3" };
            var next = new Track { Id = "next", Title = "Next", FilePath = "next.mp3" };
            var audio = CreateAudioMock([], () => current);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            audio.Setup(x => x.PlayTtsAudio(It.IsAny<byte[]>())).Callback(() =>
            {
                ((Subject<bool>)audio.Object.TtsStateChanged).OnNext(true);
                started.TrySetResult();
            });
            var dj = new Mock<IDJService>();
            dj.SetupGet(x => x.TtsEnabled).Returns(true);
            dj.Setup(x => x.GenerateTrackIntroductionAsync(current, next)).ReturnsAsync(new DJScript { Text = "Intro" });
            dj.Setup(x => x.GenerateSpeechAsync("Intro")).ReturnsAsync(new byte[] { 1, 2, 3, 4 });
            var rec = new Mock<IRecommendationService>();
            rec.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>())).ReturnsAsync(useRecommendation ? next : null);
            using var vm = new MainWindowViewModel(audio.Object, dj.Object, Mock.Of<ILLMService>(),
                Mock.Of<ISecureStorage>(), Mock.Of<IMusicSearchService>(), Mock.Of<ISttService>(),
                CreateTempPlaylistFile(), CreateTempSettingsFile(), recommendationService: rec.Object);
            vm.SettingsVM.DjTransitionInterval = 1;
            vm.PlaylistVM.AddExternalTrack(next);
            using var interruption = new CancellationTokenSource();
            var transition = vm.HandleAutoRadioTrackEndedAsync(current, interruption.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            audio.Invocations.Clear();
            interruption.Cancel();
            await transition.WaitAsync(TimeSpan.FromSeconds(3));
            audio.Verify(x => x.StopTts(), Times.Once);
            audio.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
            audio.Verify(x => x.PlayTrack(It.IsAny<Track>()), Times.Never);
        }
        finally { RxApp.MainThreadScheduler = originalScheduler; }
    }

    [Fact]
    public void DislikeCurrentTrackCommand_RecordsCurrentTrackFeedback()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var current = new Track
        {
            Id = "local-current",
            SourceId = "netease:current",
            Title = "Current",
            Artist = "AIRadio",
            FilePath = "http://example.com/current.mp3"
        };
        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => current);
        var dj = new Mock<IDJService>();
        var minimax = new Mock<ILLMService>();
        var storage = new Mock<ISecureStorage>();
        var search = new Mock<IMusicSearchService>();
        var stt = new Mock<ISttService>();
        var recommendations = new Mock<IRecommendationService>();
        recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());

        var vm = new MainWindowViewModel(
            audio.Object,
            dj.Object,
            minimax.Object,
            storage.Object,
            search.Object,
            stt.Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile(),
            recommendationService: recommendations.Object);

        try
        {
            vm.DislikeCurrentTrackCommand.Execute().Subscribe();

            recommendations.Verify(x => x.RecordFeedback(It.Is<UserMusicFeedback>(feedback =>
                feedback.TrackId == "netease:current" &&
                feedback.Action == MusicFeedbackAction.Dislike)), Times.Once);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void PlaybackHistory_RecordsOnlyWhenTrackActuallyStartsPlaying()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var current = new Track
        {
            Id = "current",
            SourceId = "test:current",
            Title = "Current",
            Artist = "AIRadio",
            FilePath = "http://example.com/current.mp3"
        };
        var audio = CreateAudioMock(new List<Track> { current }, () => current);
        var trackChanged = Assert.IsType<Subject<Track?>>(audio.Object.TrackChanged);
        var stateChanged = Assert.IsType<Subject<PlaybackState>>(audio.Object.StateChanged);
        var recommendations = new Mock<IRecommendationService>();
        recommendations.SetupGet(x => x.RecentlyPlayed).Returns(Array.Empty<Track>());
        recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());

        var vm = new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile(),
            recommendationService: recommendations.Object);

        try
        {
            trackChanged.OnNext(current);
            recommendations.Verify(x => x.RecordPlayedTrack(It.IsAny<Track>()), Times.Never);

            stateChanged.OnNext(PlaybackState.Playing);
            recommendations.Verify(x => x.RecordPlayedTrack(current), Times.Once);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void Dispose_DoesNotSynchronouslyStopContainerOwnedAudioService()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => null);
        var vm = new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile());

        try
        {
            vm.Dispose();

            audio.Verify(x => x.StopTts(), Times.Never);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task LoadLocalStateAsync_RestoresLocalStateWithoutAnnouncements()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var audio = CreateAudioMock(new List<Track>(), () => null);
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        var recommendations = new Mock<IRecommendationService>();
        recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());
        var settingsDir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDir);
        var settingsFile = Path.Combine(settingsDir, "settings.json");
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic",
              "llm_model": "glm-5.3",
              "is_dark_mode": false,
              "start_in_compact_mode": true
            }
            """);

        MainWindowViewModel? vm = null;
        try
        {
            vm = new MainWindowViewModel(
                audio.Object,
                dj.Object,
                new Mock<ILLMService>().Object,
                new Mock<ISecureStorage>().Object,
                new Mock<IMusicSearchService>().Object,
                new Mock<ISttService>().Object,
                CreateTempPlaylistFile(),
                settingsFile: settingsFile,
                recommendationService: recommendations.Object);

            await vm.LoadLocalStateAsync();

            Assert.Equal("anthropic", vm.SettingsVM.SelectedProvider);
            Assert.Equal("glm-5.3", vm.SettingsVM.Model);
            Assert.False(vm.IsDarkMode);
            Assert.True(vm.IsCompactMode);
            // 本地恢复阶段不做任何播报，开场留给会话阶段
            dj.Verify(x => x.GenerateSpeechAsync(It.IsAny<string>()), Times.Never);
            audio.Verify(x => x.Play(), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            try { Directory.Delete(settingsDir, true); } catch { }
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_AnnouncesWelcome()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var audio = CreateAudioMock(new List<Track>(), () => null);
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .ReturnsAsync(Array.Empty<byte>());
        var recommendations = new Mock<IRecommendationService>();
        recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());

        var vm = new MainWindowViewModel(
            audio.Object,
            dj.Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile(),
            recommendationService: recommendations.Object);

        try
        {
            await vm.StartSessionAsync();

            // 欢迎语播报属于会话阶段
            dj.Verify(x => x.GenerateSpeechAsync(It.IsAny<string>()), Times.AtLeastOnce);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_WithoutStationOpening_NeitherSpeaksNorPlays()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var audio = CreateAudioMock(new List<Track>(), () => null);
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .ReturnsAsync(Array.Empty<byte>());
        var recommendations = new Mock<IRecommendationService>();
        recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());

        var vm = new MainWindowViewModel(
            audio.Object,
            dj.Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile(),
            recommendationService: recommendations.Object);

        try
        {
            // 重启更新前是停着的：重启后的这一次只刷新账号状态，不念欢迎语、不自动开播
            await vm.StartSessionAsync(startStation: false);

            dj.Verify(x => x.GenerateSpeechAsync(It.IsAny<string>()), Times.Never);
            audio.Verify(x => x.Play(), Times.Never);
            Assert.Empty(vm.ChatVM.Messages);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    private static void SetupStartupSessionMocks(
        Mock<IDJService> dj,
        Mock<IRecommendationService> recommendations)
    {
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .ReturnsAsync(Array.Empty<byte>());
        dj.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync((Track?)null);
        dj.Setup(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track>(), It.IsAny<Track>()))
            .ReturnsAsync(new DJScript { Text = "intro" });
        recommendations.SetupGet(x => x.FeedbackHistory).Returns(Array.Empty<UserMusicFeedback>());
    }

    private static MainWindowViewModel CreateStartupSessionViewModel(
        Mock<IAudioService> audio,
        Mock<IDJService> dj,
        Mock<IRecommendationService> recommendations,
        IListeningProfileService? listeningProfile = null)
        => new(
            audio.Object,
            dj.Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile(),
            recommendationService: recommendations.Object,
            listeningProfile: listeningProfile);

    private static Track CreateStartupPlaylistTrack(string suffix)
        => new()
        {
            Id = "existing-" + suffix,
            SourceId = "test:existing-" + suffix,
            Title = "Existing " + suffix,
            Artist = "Someone " + suffix,
            FilePath = "http://example.com/" + suffix + ".mp3"
        };

    [Fact]
    public async Task StartSessionAsync_PlaysStartupRecommendationInsteadOfPlaylistFirst()
    {
        // 真实语义：LoadTracks 后 CurrentTrack 恒为歌单第 1 首（未播放态），
        // 开台推荐链的 staleness 守卫必须按它工作而非按 null
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "Recommended",
            Artist = "AIRadio",
            FilePath = "http://example.com/recommended.mp3"
        };
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(recommended);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("b"));

            await vm.StartSessionAsync();

            // 开台即播 DJ 推荐新歌：不再回落歌单第 1 首；推荐曲瞬态插播不写主歌单
            audio.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "test:recommended"), It.IsAny<string?>()), Times.Once);
            audio.Verify(x => x.Play(), Times.Never);
            Assert.DoesNotContain(vm.PlaylistVM.Tracks, t => t.SourceId == "test:recommended");
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void ShouldSpeakTransition_PacingRules()
    {
        // 节奏决策纯函数：开台必说；跨时间带第一首必说；其余静默到阈值（每 4 次换曲）才说
        Assert.True(MainWindowViewModel.ShouldSpeakTransition(
            stationOpening: true, transitionsSinceLastSpeech: 0, lastSpokenTimeBand: null, currentTimeBand: 2));
        Assert.True(MainWindowViewModel.ShouldSpeakTransition(
            stationOpening: true, transitionsSinceLastSpeech: 3, lastSpokenTimeBand: 2, currentTimeBand: 2));

        // 跨时间带（午后 2 → 傍晚 3）的第一首要开口报个到
        Assert.True(MainWindowViewModel.ShouldSpeakTransition(
            stationOpening: false, transitionsSinceLastSpeech: 1, lastSpokenTimeBand: 2, currentTimeBand: 3));

        // 同时间带内静默计数未达阈值：不开口（每首歌必串场是机器人感的来源）
        Assert.False(MainWindowViewModel.ShouldSpeakTransition(
            stationOpening: false, transitionsSinceLastSpeech: 1, lastSpokenTimeBand: 2, currentTimeBand: 2));
        Assert.False(MainWindowViewModel.ShouldSpeakTransition(
            stationOpening: false, transitionsSinceLastSpeech: 3, lastSpokenTimeBand: 2, currentTimeBand: 2));

        // 达到阈值（含本次推进计数）
        Assert.True(MainWindowViewModel.ShouldSpeakTransition(
            stationOpening: false, transitionsSinceLastSpeech: 4, lastSpokenTimeBand: 2, currentTimeBand: 2));

        // 尚未开口过（null）时只看计数：前几次推进静默
        Assert.False(MainWindowViewModel.ShouldSpeakTransition(
            stationOpening: false, transitionsSinceLastSpeech: 1, lastSpokenTimeBand: null, currentTimeBand: 2));
    }

    [Fact]
    public async Task StartSessionAsync_StationOpeningSpeaksWithoutPreviousTrack()
    {
        // 开台串场必须按"第一首歌"开场：给串场的 current 传 null，
        // 不得把未播过的基线曲伪装成"刚刚放完的上一首"（83ec2f4 声明意图的生产接线锚点）
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        var introCalled = false;
        Track? capturedCurrent = null;
        dj.Setup(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track?>(), It.IsAny<Track>()))
            .Callback<Track?, Track>((current, _) => { introCalled = true; capturedCurrent = current; })
            .ReturnsAsync(new DJScript { Text = "intro" });
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(new Track
            {
                Id = "recommended",
                SourceId = "test:recommended",
                Title = "Recommended",
                Artist = "AIRadio",
                FilePath = "http://example.com/recommended.mp3"
            });

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));

            await vm.StartSessionAsync();

            Assert.True(introCalled);
            Assert.Null(capturedCurrent);
            dj.Verify(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track?>(), It.IsAny<Track>()), Times.Once);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_AnnouncesPlayableInstanceNotRecommendedInstance()
    {
        // 推荐曲与歌单既有条目宽松同曲（feat 署名等场景 AddExternalTrack 合并且不入列）时，
        // 实际会播的是既有实例——串场词必须按"将播实例"生成，否则 DJ 念的歌手与播出的版本错位
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);

        var existing = new Track
        {
            Id = "existing",
            SourceId = "test:existing",
            Title = "来生缘",
            Artist = "刘德华",
            FilePath = "http://example.com/a.mp3"
        };
        // 归一化后 artist 一边包含另一边（"刘德华流行4" ⊇ "刘德华"）→ 宽松同曲合并
        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "来生缘",
            Artist = "刘德华、流行4℃",
            FilePath = "http://example.com/b.mp3"
        };
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(recommended);

        Track? announced = null;
        dj.Setup(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track?>(), It.IsAny<Track>()))
            .Callback<Track?, Track>((_, next) => announced = next)
            .ReturnsAsync(new DJScript { Text = "intro" });

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(existing);

            await vm.StartSessionAsync();

            // 串场词按将播实例念（歌手=既有条目的"刘德华"），播的也是既有实例
            Assert.NotNull(announced);
            Assert.Equal("刘德华", announced!.Artist);
            Assert.Same(existing, announced);
            audio.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "test:existing"), It.IsAny<string?>()), Times.Once);
            audio.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "test:recommended"), It.IsAny<string?>()), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void StationContext_PushedToDjOnTrackChangeAndPlayback()
    {
        // 接线锚点：换曲（TrackChanged）与进入播放态（StateChanged/Playing，播放历史刚更新）
        // 都要把"在播 + 最近播放"快照推给 DJ 聊天链——聊天 LLM 的现场感知由此而来
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var trackChanged = (Subject<Track?>)audio.Object.TrackChanged;
        var stateChanged = (Subject<PlaybackState>)audio.Object.StateChanged;
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            dj.Verify(x => x.UpdateStationContext(It.IsAny<Track?>(), It.IsAny<IReadOnlyList<Track>>()), Times.Never);

            var nowPlaying = new Track { Title = "来生缘", Artist = "刘德华" };
            playlist.Add(nowPlaying);
            trackChanged.OnNext(nowPlaying);
            dj.Verify(
                x => x.UpdateStationContext(
                    It.Is<Track?>(t => t!.Title == "来生缘"),
                    It.IsAny<IReadOnlyList<Track>>()),
                Times.Once);

            stateChanged.OnNext(PlaybackState.Playing);
            dj.Verify(
                x => x.UpdateStationContext(
                    It.Is<Track?>(t => t!.Title == "来生缘"),
                    It.IsAny<IReadOnlyList<Track>>()),
                Times.Exactly(2));
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void PlaybackStart_TriggersProfileDigestAndImpressionRefresh()
    {
        // 口味/印象归纳不再只靠节目单推荐触发：进入播放态时也要检查（内部自带水位/退避）
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var stateChanged = (Subject<PlaybackState>)audio.Object.StateChanged;
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.RefreshDigestAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        profile.Setup(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations, profile.Object);
            profile.Verify(x => x.RefreshDigestAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

            stateChanged.OnNext(PlaybackState.Playing);

            profile.Verify(x => x.RefreshDigestAsync(It.IsAny<CancellationToken>(), false), Times.Once);
            profile.Verify(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), false), Times.Once);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task RadioContinuation_SpeaksEveryNthTransition()
    {
        // 电台节奏集成：开台后静默推进，第 4 次换曲才再次开口——DJ 话密度由应用层调度
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        var introCalls = 0;
        dj.Setup(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track?>(), It.IsAny<Track>()))
            .Callback<Track?, Track>((_, _) => introCalls++)
            .ReturnsAsync(new DJScript { Text = "intro" });
        var playCalls = 0;
        audio.Setup(x => x.PlayTrack(It.IsAny<Track>()))
            .Callback<Track>(_ => playCalls++);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            foreach (var suffix in new[] { "a", "b", "c", "d", "e" })
                vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack(suffix));

            var trackEnded = (Subject<Track?>)audio.Object.TrackEnded;
            for (var i = 1; i <= 4; i++)
            {
                trackEnded.OnNext(playlist[0]);
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (playCalls < i && DateTime.UtcNow < deadline)
                    await Task.Delay(50);
                Assert.True(playCalls >= i, $"transition {i} did not advance within budget (playCalls={playCalls})");
            }

            // 4 次换曲推进全部换歌成功，但只有第 4 次（达阈值）开口串场
            Assert.Equal(4, playCalls);
            Assert.Equal(1, introCalls);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_PrefetchesRecommendationDuringWelcomeSpeech()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "Recommended",
            Artist = "AIRadio",
            FilePath = "http://example.com/recommended.mp3"
        };
        var recommendationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Returns((RecommendationRequest _) =>
            {
                recommendationStarted.TrySetResult(true);
                return Task.FromResult<Track?>(recommended);
            });
        // 并行锚点：首次欢迎语 TTS 未返回期间，推荐搜索必须已在途（串行实现会等 2s 超时）。
        // SpeakDjTextAsync 会吞回调异常，判定结果记录下来由测试主体裁决
        var welcomeSawRecommendation = false;
        var ttsCallIndex = 0;
        dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .Returns((string _) =>
            {
                if (++ttsCallIndex == 1)
                    welcomeSawRecommendation = recommendationStarted.Task.Wait(2000);
                return Task.FromResult<byte[]?>(Array.Empty<byte>());
            });

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));

            await vm.StartSessionAsync();

            Assert.True(welcomeSawRecommendation, "推荐应与欢迎语 TTS 并行发起");
            audio.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "test:recommended"), It.IsAny<string?>()), Times.Once);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_FallsBackToPlaylistRotationWhenRecommendationFails()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        // 节目单推荐与 DJ 单曲推荐双双落空
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync((Track?)null);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));
            var second = CreateStartupPlaylistTrack("b");
            vm.PlaylistVM.AddExternalTrack(second);

            await vm.StartSessionAsync();

            // 轮换以开台基线（第 1 首）为"上一首"，从其余曲目中选：单曲池必选第二首
            audio.Verify(x => x.PlayTrack(It.Is<Track>(t => t.SourceId == second.SourceId)), Times.Once);
            audio.Verify(x => x.Play(), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_KeepsRotationPlayingWhenIntroductionFails()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync((Track?)null);
        // 介绍词生成失败时不应打断已经开始的歌单轮换。
        dj.Setup(x => x.GenerateTrackIntroductionAsync(It.IsAny<Track>(), It.IsAny<Track>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("b"));

            await vm.StartSessionAsync();

            audio.Verify(x => x.Play(), Times.Never);
            audio.Verify(x => x.PlayTrack(It.Is<Track>(t => t == playlist[1])), Times.Once);
            audio.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_YieldsWhenUserAlreadyPlaying()
    {
        // 开台链进入时用户已在播（如欢迎语前自己点了歌）：让位不抢播
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        audio.SetupGet(x => x.IsPlaying).Returns(true);
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));

            await vm.StartSessionAsync();

            Assert.Empty(vm.ChatVM.Messages);
            dj.Verify(x => x.GenerateSpeechAsync(It.IsAny<string>()), Times.Never);
            audio.Verify(x => x.PlayTrack(It.IsAny<Track>()), Times.Never);
            audio.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
            audio.Verify(x => x.Play(), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_YieldsWhenUserAlreadyInteractedInChat()
    {
        // 本地代理启动期间用户已先点了反馈按钮或发了消息（ChatVM.Messages 非空）：
        // 开台欢迎语不得在用户交互气泡之后马后炮追加"这里是 Lumen，电台已经上线…"
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.ChatVM.AddAssistantMessage("好，这就换一首舒缓一点的。");

            await vm.StartSessionAsync();

            Assert.Single(vm.ChatVM.Messages);
            Assert.DoesNotContain(vm.ChatVM.Messages, m => m.Content.Contains("电台已经上线"));
            dj.Verify(x => x.GenerateSpeechAsync(It.IsAny<string>()), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_DoesNotRestartAfterUserTakesOverDuringIntroSpeech()
    {
        // 首曲已开播，介绍期间用户接管不能再次触发开台播放。
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var userStarted = false;
        audio.SetupGet(x => x.IsPlaying).Returns(() => userStarted);
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "Recommended",
            Artist = "AIRadio",
            FilePath = "http://example.com/recommended.mp3"
        };
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(recommended);
        var ttsCallIndex = 0;
        dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .Returns((string _) =>
            {
                // 第二次 TTS = 推荐介绍词：此刻模拟用户按下播放键
                if (++ttsCallIndex == 2)
                    userStarted = true;
                return Task.FromResult<byte[]?>(Array.Empty<byte>());
            });

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("b"));

            await vm.StartSessionAsync();

            audio.Verify(x => x.PlayTrack(It.IsAny<Track>()), Times.Never);
            Assert.True(userStarted);
            audio.Verify(x => x.PlayOneShot(recommended, It.IsAny<string?>()), Times.Once);
            audio.Verify(x => x.Play(), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_AbandonedPrefetchDoesNotPushProgramSideEffects()
    {
        // 中危回归锚点：让位/超时放弃预取后，迟到的推荐结果不得再推节目单开场白气泡
        // 与台呼（兜底播的正是基线曲时 CurrentTrack 未变，staleness 闸门拦不住，
        // 必须靠 linked CTS 显式取消作废）
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        audio.SetupGet(x => x.IsPlaying).Returns(true); // 用户已在播：开台链让位
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        var pending = new TaskCompletionSource<Track?>(TaskCreationOptions.RunContinuationsAsynchronously);
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Returns((RecommendationRequest _) => pending.Task);
        recommendations.SetupGet(x => x.CurrentProgram)
            .Returns(new RadioProgram
            {
                DjOpening = "late-program-opening",
                Tracks = { new RecommendedTrack { Track = new Track(), IsPlayable = true } },
            });

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            vm.PlaylistVM.AddExternalTrack(CreateStartupPlaylistTrack("a"));

            await vm.StartSessionAsync();
            audio.Verify(x => x.Play(), Times.Never);

            // 迟到的推荐结果到达：被 linked CTS 取消作废，零副作用落地
            pending.TrySetResult(new Track
            {
                Id = "late",
                SourceId = "test:late",
                Title = "Late",
                Artist = "AIRadio",
                FilePath = "http://example.com/late.mp3"
            });
            await Task.Delay(300);

            Assert.DoesNotContain(vm.ChatVM.Messages, m => m.Content.Contains("late-program-opening"));
            audio.Verify(x => x.PlayRadioSoundFx(It.IsAny<RadioFxKind>()), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_EmptyPlaylistPlaysRecommendedOpeningWithoutGuidance()
    {
        // 用户裁决：空歌单也走 DJ 推荐开台（画像/收藏驱动）；拿到推荐即播、跳过空歌单引导
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var audio = CreateAudioMock(new List<Track>(), () => null);
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(new Track
            {
                Id = "recommended",
                SourceId = "test:recommended",
                Title = "Recommended",
                Artist = "AIRadio",
                FilePath = "http://example.com/recommended.mp3"
            });

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);

            await vm.StartSessionAsync();

            recommendations.Verify(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()), Times.Once);
            audio.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "test:recommended"), It.IsAny<string?>()), Times.Once);
            Assert.DoesNotContain(vm.ChatVM.Messages, m =>
                m.Content.Contains("歌单还是空的") || m.Content.Contains("No tracks yet"));
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_EmptyPlaylistWithoutRecommendationFallsBackToGuidance()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var audio = CreateAudioMock(new List<Track>(), () => null);
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync((Track?)null);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);

            await vm.StartSessionAsync();

            // 冷启动拿不到推荐：回落引导文案（欢迎语后同步落地，不再走 1.4s 延迟），不开播
            Assert.True(vm.ShowListeningOptions);
            var found = false;
            for (var i = 0; i < 40 && !found; i++)
            {
                await Task.Delay(100);
                found = vm.ChatVM.Messages.Any(m =>
                    m.Content.Contains("歌单还是空的") || m.Content.Contains("No tracks yet"));
            }
            Assert.True(found, "无推荐时空歌单应回落引导开场气泡");

            audio.Verify(x => x.Play(), Times.Never);
            audio.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartSessionAsync_ManualChangeCancelsPendingOpeningSpeech(bool hasTrack)
    {
        var previous = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var pending = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var audio = CreateAudioMock([], () => null);
            var dj = new Mock<IDJService>();
            var rec = new Mock<IRecommendationService>();
            SetupStartupSessionMocks(dj, rec);
            var track = hasTrack ? CreateStartupPlaylistTrack("first") : null;
            rec.Setup(r => r.GetNextTrackAsync(It.IsAny<RecommendationRequest>())).ReturnsAsync(track);
            dj.Setup(d => d.GenerateSpeechAsync(It.IsAny<string>())).Returns(pending.Task);
            using var vm = CreateStartupSessionViewModel(audio, dj, rec);
            await vm.StartSessionAsync().WaitAsync(TimeSpan.FromSeconds(3));
            audio.Verify(a => a.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Exactly(hasTrack ? 1 : 0));
            Assert.Equal(!hasTrack, vm.ShowListeningOptions);
            Assert.False(vm.OpeningAnnouncement.IsCompleted);
            ((Subject<Track?>)audio.Object.TrackChanged).OnNext(CreateStartupPlaylistTrack("manual"));
            pending.SetResult([1]);
            await vm.OpeningAnnouncement.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(vm.ShowListeningOptions);
            audio.Verify(a => a.PlayTtsAudio(It.IsAny<byte[]>()), Times.Never);
            dj.Verify(d => d.GenerateTrackIntroductionAsync(It.IsAny<Track?>(), It.IsAny<Track>()), Times.Never);
        }
        finally
        {
            pending.TrySetResult([]);
            RxApp.MainThreadScheduler = previous;
        }
    }

    [Fact]
    public void ToggleCompactModeCommand_TogglesModeAndClosesOverlays()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var audio = CreateAudioMock(new List<Track>(), () => null);
        var dj = new Mock<IDJService>();
        var llm = new Mock<ILLMService>();
        var storage = new Mock<ISecureStorage>();
        var search = new Mock<IMusicSearchService>();
        var stt = new Mock<ISttService>();

        MainWindowViewModel? vm = null;
        try
        {
            var settingsDir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(settingsDir);
            vm = new MainWindowViewModel(
                audio.Object,
                dj.Object,
                llm.Object,
                storage.Object,
                search.Object,
                stt.Object,
                CreateTempPlaylistFile(),
                settingsFile: Path.Combine(settingsDir, "settings.json"));

            vm.IsSettingsOpen = true;
            vm.IsLibraryOpen = true;
            vm.IsCharacterPickerOpen = true;

            vm.ToggleCompactModeCommand.Execute(System.Reactive.Unit.Default).Subscribe();

            Assert.True(vm.IsCompactMode);
            Assert.False(vm.IsSettingsOpen);
            Assert.False(vm.IsLibraryOpen);
            Assert.False(vm.IsCharacterPickerOpen);

            vm.ToggleCompactModeCommand.Execute(System.Reactive.Unit.Default).Subscribe();
            Assert.False(vm.IsCompactMode);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void EnglishLanguage_LocalizesClockDateImmediately()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var audio = CreateAudioMock(new List<Track>(), () => null);
        var vm = new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile());

        try
        {
            vm.SettingsVM.SelectedLanguage = "en";

            Assert.DoesNotMatch("[\\u4e00-\\u9fff]", vm.LocalizedDayOfWeek);
            Assert.DoesNotMatch("[\\u4e00-\\u9fff]", vm.LocalizedDate);
            Assert.Contains("-", vm.LocalizedDate);
        }
        finally
        {
            vm.Dispose();
            AppLanguage.Apply("zh");
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void LanguageChange_ReplacesProgramInstanceForFullRebind()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => null);
        var dj = new Mock<IDJService>();
        var minimax = new Mock<ILLMService>();
        var storage = new Mock<ISecureStorage>();
        var search = new Mock<IMusicSearchService>();
        var stt = new Mock<ISttService>();

        var vm = new MainWindowViewModel(
            audio.Object,
            dj.Object,
            minimax.Object,
            storage.Object,
            search.Object,
            stt.Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile());

        try
        {
            vm.CurrentRadioProgram = new RadioProgram
            {
                Title = "节目单",
                Tracks =
                {
                    new RecommendedTrack
                    {
                        Track = new Track { Id = "p1", Title = "T", Artist = "A" },
                        IsPlayable = true,
                        Source = "网易云音乐"
                    }
                }
            };
            var original = vm.CurrentRadioProgram;

            try
            {
                AppLanguage.Apply("en");

                // 链式绑定与 ItemsSource 对同实例短路：必须换新实例(含新行对象)才能整体重绘
                Assert.NotSame(original, vm.CurrentRadioProgram);
                Assert.NotSame(original.Tracks[0], vm.CurrentRadioProgram!.Tracks[0]);
                // 共享的 Track 实例只刷新本地化属性，不复制
                Assert.Same(original.Tracks[0].Track, vm.CurrentRadioProgram.Tracks[0].Track);
                Assert.Equal("NetEase Cloud Music", vm.CurrentRadioProgram.Tracks[0].Source);
            }
            finally
            {
                AppLanguage.Apply("zh");
            }
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void UpdateCurrentProgram_RelocalizesStaleProgramBeforeDisplay()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => null);
        var dj = new Mock<IDJService>();
        var minimax = new Mock<ILLMService>();
        var storage = new Mock<ISecureStorage>();
        var search = new Mock<IMusicSearchService>();
        var stt = new Mock<ISttService>();

        var vm = new MainWindowViewModel(
            audio.Object,
            dj.Object,
            minimax.Object,
            storage.Object,
            search.Object,
            stt.Object,
            CreateTempPlaylistFile(),
            settingsFile: CreateTempSettingsFile());

        try
        {
            var program = new RadioProgram
            {
                Tracks =
                {
                    new RecommendedTrack
                    {
                        Track = new Track { Id = "stale", Title = "T", Artist = "A" },
                        IsPlayable = true
                    }
                }
            };
            try
            {
                // 服务侧节目单停留在英文：模拟语言翻转后未重建的旧节目单
                AppLanguage.Apply("en");
                RecommendationService.ApplyLocalization(program);
                Assert.Equal("Today's Radio", program.Title);

                AppLanguage.Apply("zh");

                // 自动续播把服务侧旧节目单回灌 VM 前必须按当前语言重译
                var method = typeof(MainWindowViewModel).GetMethod("UpdateCurrentProgram", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(method);
                method!.Invoke(vm, new object?[] { program });

                Assert.Equal("今日电台", vm.CurrentRadioProgram!.Title);
            }
            finally
            {
                AppLanguage.Apply("zh");
            }
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void ToggleThemeCommand_CyclesThemeModes()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        try
        {
            vm.SettingsVM.SelectedThemeMode = ThemeModes.System;

            vm.ToggleThemeCommand.Execute().Subscribe();
            Assert.Equal(ThemeModes.Dark, vm.SettingsVM.SelectedThemeMode);

            vm.ToggleThemeCommand.Execute().Subscribe();
            Assert.Equal(ThemeModes.Light, vm.SettingsVM.SelectedThemeMode);

            vm.ToggleThemeCommand.Execute().Subscribe();
            Assert.Equal(ThemeModes.System, vm.SettingsVM.SelectedThemeMode);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void UseDarkAndLightThemeCommands_UpdateSelectedThemeMode()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        try
        {
            vm.SettingsVM.SelectedThemeMode = ThemeModes.System;

            vm.UseDarkThemeCommand.Execute().Subscribe();
            Assert.Equal(ThemeModes.Dark, vm.SettingsVM.SelectedThemeMode);

            vm.UseLightThemeCommand.Execute().Subscribe();
            Assert.Equal(ThemeModes.Light, vm.SettingsVM.SelectedThemeMode);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void ThemeMode_Change_AppliesRequestedThemeVariantAndSyncsIsDarkMode()
    {
        // 锚定 _themeModeSub 的 Apply 链：模式切换必须落到 Application.RequestedThemeVariant
        // 并双向同步 MWVM/SettingsVM 的 IsDarkMode（删订阅接线或漏设 variant 即红）
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var app = Avalonia.Application.Current!;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        try
        {
            vm.SettingsVM.SelectedThemeMode = ThemeModes.Light;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(Avalonia.Styling.ThemeVariant.Light, app.RequestedThemeVariant);
            Assert.False(vm.IsDarkMode);
            Assert.False(vm.SettingsVM.IsDarkMode);

            vm.SettingsVM.SelectedThemeMode = ThemeModes.Dark;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, app.RequestedThemeVariant);
            Assert.True(vm.IsDarkMode);
            Assert.True(vm.SettingsVM.IsDarkMode);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void ReadPersistedThemeMode_PrefersThemeMode_AndFallsBackToLegacyKey()
    {
        // 构造期预读（L1 启动闪变修复）：键优先级须与 SettingsViewModel.LoadAsync 一致
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settingsFile = Path.Combine(dir, "settings.json");
        try
        {
            Assert.Null(MainWindowViewModel.ReadPersistedThemeMode(settingsFile)); // 文件缺失

            File.WriteAllText(settingsFile, """{"theme_mode": "light", "is_dark_mode": true}""");
            Assert.Equal(ThemeModes.Light, MainWindowViewModel.ReadPersistedThemeMode(settingsFile));

            File.WriteAllText(settingsFile, """{"is_dark_mode": false}""");
            Assert.Equal(ThemeModes.Light, MainWindowViewModel.ReadPersistedThemeMode(settingsFile));

            File.WriteAllText(settingsFile, """{"is_dark_mode": true}""");
            Assert.Equal(ThemeModes.Dark, MainWindowViewModel.ReadPersistedThemeMode(settingsFile));

            File.WriteAllText(settingsFile, """{"theme_mode": "bogus"}""");
            Assert.Equal(ThemeModes.System, MainWindowViewModel.ReadPersistedThemeMode(settingsFile)); // 非法值归一化

            File.WriteAllText(settingsFile, "{ not json");
            Assert.Null(MainWindowViewModel.ReadPersistedThemeMode(settingsFile)); // 损坏文件静默回落
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void ThemeMode_System_FollowsActualThemeVariantChange_GuardedForExplicitModes()
    {
        // 锚定 ActualThemeVariantChanged 接线：跟随系统模式下系统深浅切换须传播到双 IsDarkMode；
        // 显式 Dark/Light 模式下系统切换不得覆盖用户选择（删事件接线即红）
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var app = Avalonia.Application.Current!;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        try
        {
            vm.SettingsVM.SelectedThemeMode = ThemeModes.System;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // 模拟系统切到浅色（headless 下 RequestedThemeVariant 直接驱动 ActualThemeVariant）
            app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsDarkMode);
            Assert.False(vm.SettingsVM.IsDarkMode);

            // 模拟系统切回深色
            app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsDarkMode);

            // 用户显式深色后，系统再切浅色不得覆盖用户选择
            vm.SettingsVM.SelectedThemeMode = ThemeModes.Dark;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsDarkMode);
            Assert.Equal(ThemeModes.Dark, vm.SettingsVM.SelectedThemeMode);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void SleepTimer_CommandSetsDurationAndUpdatesState()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        try
        {
            Assert.False(vm.IsSleepTimerActive);
            Assert.True(vm.IsSleepTimerOption0Selected);
            Assert.False(vm.IsSleepTimerOption30Selected);

            // 设定 30 分钟
            vm.SetSleepTimerCommand.Execute(30).Subscribe();

            Assert.True(vm.IsSleepTimerActive);
            Assert.Equal(SleepTimerMode.Duration, vm.SleepTimerCurrentMode);
            Assert.Equal(30, vm.SleepTimerTargetMinutes);
            Assert.True(vm.IsSleepTimerOption30Selected);
            Assert.False(vm.IsSleepTimerOption0Selected);
            Assert.Contains("30", vm.SleepTimerTooltip);

            // 取消定时
            vm.SetSleepTimerCommand.Execute(0).Subscribe();

            Assert.False(vm.IsSleepTimerActive);
            Assert.True(vm.IsSleepTimerOption0Selected);
            Assert.False(vm.IsSleepTimerOption30Selected);

            // 设定播完即止模式，并验证双语 Tooltip 语法地道性
            AppLanguage.Apply("zh");
            vm.SetSleepTimerCommand.Execute(-1).Subscribe();
            Assert.True(vm.IsSleepTimerActive);
            Assert.Equal(SleepTimerMode.EndOfTrack, vm.SleepTimerCurrentMode);
            Assert.True(vm.IsSleepTimerOptionTrackEndSelected);
            Assert.Equal("睡眠定时：本曲播完后停止播放", vm.SleepTimerTooltip);

            AppLanguage.Apply("en");
            Assert.Equal("Sleep Timer: stops after current track", vm.SleepTimerTooltip);

            AppLanguage.Apply("zh");
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public void SleepTimer_EndOfTrack_DisabledForLiveStream()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var trackChanged = new Subject<Track?>();
        var audioMock = new Mock<IAudioService>();
        audioMock.SetupGet(a => a.TrackEnded).Returns(new Subject<Track?>());
        audioMock.SetupGet(a => a.TrackChanged).Returns(trackChanged);
        audioMock.SetupGet(a => a.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.SetupGet(a => a.PositionChanged).Returns(new Subject<TimeSpan>());
        audioMock.SetupGet(a => a.SpectrumData).Returns(new Subject<float[]>());
        audioMock.SetupGet(a => a.TtsStateChanged).Returns(new Subject<bool>());
        audioMock.SetupGet(a => a.TtsError).Returns(new Subject<string>());
        audioMock.SetupGet(a => a.Playlist).Returns(new List<Track>().AsReadOnly());

        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var vm = new MainWindowViewModel(
            audioMock.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            Path.Combine(dir, "playlist.json"),
            Path.Combine(dir, "settings.json"));
        try
        {
            // 切换到普通曲目
            var normalTrack = new Track { Title = "Normal", SourceId = "netease" };
            audioMock.SetupGet(a => a.CurrentTrack).Returns(normalTrack);
            trackChanged.OnNext(normalTrack);

            Assert.True(vm.CanStopAfterCurrentTrack);
            Assert.Contains(AppLanguage.Get("S_SleepTimerEndOfTrack"), vm.StopAfterCurrentTrackTooltip);

            // 切换到网络电台直播流
            var liveTrack = new Track { Title = "Live Radio", SourceId = "radio-browser:station-1" };
            audioMock.SetupGet(a => a.CurrentTrack).Returns(liveTrack);
            trackChanged.OnNext(liveTrack);

            Assert.False(vm.CanStopAfterCurrentTrack);
            Assert.Contains(AppLanguage.Get("S_SleepTimerLiveStreamDisabledTip"), vm.StopAfterCurrentTrackTooltip);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task OpenSearchAndToggleLibrary_AreDecoupledAndMutuallyExclusive()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var audio = CreateAudioMock(new List<Track>(), () => null);
        var searchMock = new Mock<IMusicSearchService>();
        searchMock.Setup(s => s.SearchAsync("lofi", 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<OnlineTrack> { new() { Id = "1", Title = "Lofi Beat" } });
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var vm = new MainWindowViewModel(
            audio.Object,
            new Mock<IDJService>().Object,
            new Mock<ILLMService>().Object,
            new Mock<ISecureStorage>().Object,
            searchMock.Object,
            new Mock<ISttService>().Object,
            Path.Combine(dir, "playlist.json"),
            Path.Combine(dir, "settings.json"));
        try
        {
            // 先切到收藏页再点搜索：搜索抽屉独立打开，不覆盖曲库页签
            vm.OpenFavoritesCommand.Execute().Subscribe();
            Assert.True(vm.IsLibraryOpen);
            Assert.False(vm.IsSearchOpen);
            Assert.Equal(1, vm.PlaylistVM.TabIndex);

            vm.OpenSearchCommand.Execute().Subscribe();
            Assert.True(vm.IsSearchOpen);
            Assert.False(vm.IsLibraryOpen);
            Assert.Equal(1, vm.PlaylistVM.TabIndex);

            // 执行真实搜索后关闭搜索再点菜单/曲库按钮：保留用户之前的收藏页签，不被重置到播放列表或搜索页
            vm.PlaylistVM.SearchText = "lofi";
            await vm.PlaylistVM.SearchCommand.Execute();
            Assert.Equal(1, vm.PlaylistVM.TabIndex);

            vm.CloseOverlays();
            Assert.False(vm.IsSearchOpen);
            Assert.False(vm.IsLibraryOpen);

            vm.ToggleLibraryCommand.Execute().Subscribe();
            Assert.True(vm.IsLibraryOpen);
            Assert.False(vm.IsSearchOpen);
            Assert.Equal(1, vm.PlaylistVM.TabIndex);

            // ToggleSearchCommand 开关与曲库/设置/主播选择互相排斥
            vm.ToggleSearchCommand.Execute().Subscribe();
            Assert.True(vm.IsSearchOpen);
            Assert.False(vm.IsLibraryOpen);

            vm.ToggleSettingsCommand.Execute().Subscribe();
            Assert.True(vm.IsSettingsOpen);
            Assert.False(vm.IsSearchOpen);

            vm.ToggleCharacterPickerCommand.Execute().Subscribe();
            Assert.True(vm.IsCharacterPickerOpen);
            Assert.False(vm.IsSettingsOpen);
            Assert.False(vm.IsSearchOpen);

            vm.ToggleSearchCommand.Execute().Subscribe();
            Assert.True(vm.IsSearchOpen);
            Assert.False(vm.IsCharacterPickerOpen);

            vm.ToggleSearchCommand.Execute().Subscribe();
            Assert.False(vm.IsSearchOpen);

            // 即使外部误置 TabIndex = 2，打开曲库也会兜底复位到播放列表 0
            vm.PlaylistVM.TabIndex = 2;
            vm.ToggleLibraryCommand.Execute().Subscribe();
            Assert.True(vm.IsLibraryOpen);
            Assert.Equal(0, vm.PlaylistVM.TabIndex);

            // 从搜索直切其他曲库页签入口也会关闭搜索
            vm.OpenSearchCommand.Execute().Subscribe();
            Assert.True(vm.IsSearchOpen);
            vm.OpenRadioStationsCommand.Execute().Subscribe();
            Assert.False(vm.IsSearchOpen);
            Assert.True(vm.IsLibraryOpen);
            Assert.Equal(5, vm.PlaylistVM.TabIndex);

            // 进入简洁模式应一并关闭独立搜索浮层
            vm.OpenSearchCommand.Execute().Subscribe();
            Assert.True(vm.IsSearchOpen);
            vm.ToggleCompactModeCommand.Execute().Subscribe();
            Assert.True(vm.IsCompactMode);
            Assert.False(vm.IsSearchOpen);
            Assert.False(vm.IsLibraryOpen);
        }
        finally
        {
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SelectCharacterCommand_PersistsSelectionAndRestoresOnRestart()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var dir = Path.Combine(Path.GetTempPath(), $"airadio_char_persist_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var playlistFile = Path.Combine(dir, "playlist.json");
        var settingsFile = Path.Combine(dir, "settings.json");

        try
        {
            var playlist = new List<Track>();
            var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
            var dj1 = new Mock<IDJService>();
            DJProfile? initializedProfile1 = null;
            dj1.Setup(x => x.Initialize(It.IsAny<DJProfile>())).Callback<DJProfile>(p => initializedProfile1 = p);
            dj1.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>())).ReturnsAsync((byte[]?)null);

            using (var vm1 = new MainWindowViewModel(
                audio.Object,
                dj1.Object,
                new Mock<ILLMService>().Object,
                new Mock<ISecureStorage>().Object,
                new Mock<IMusicSearchService>().Object,
                new Mock<ISttService>().Object,
                playlistFile,
                settingsFile))
            {
                await vm1.LoadLocalStateAsync();
                Assert.Equal("haru", vm1.SelectedCharacter.Id);

                var noir = vm1.Characters.First(c => c.Id == "mao");
                await vm1.SelectCharacterCommand.Execute(noir).FirstAsync();
                await vm1.SettingsVM.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal("mao", vm1.SelectedCharacter.Id);
                Assert.Equal("mao", vm1.SettingsVM.SelectedCharacterId);
                Assert.Equal("mao", vm1.SettingsVM.SelectedCharacter?.Id);
                Assert.Equal("Noir", initializedProfile1?.Name);
                // 启动 1 次 + 切换 1 次：轻量 UI 持久化不得误触发 CharacterSettingsChanged 造成二次初始化
                dj1.Verify(x => x.Initialize(It.IsAny<DJProfile>()), Times.Exactly(2));
            }

            // 模拟重启：新建 MainWindowViewModel 加载同一份 settings.json
            var dj2 = new Mock<IDJService>();
            DJProfile? initializedProfile2 = null;
            dj2.Setup(x => x.Initialize(It.IsAny<DJProfile>())).Callback<DJProfile>(p => initializedProfile2 = p);

            using (var vm2 = new MainWindowViewModel(
                audio.Object,
                dj2.Object,
                new Mock<ILLMService>().Object,
                new Mock<ISecureStorage>().Object,
                new Mock<IMusicSearchService>().Object,
                new Mock<ISttService>().Object,
                playlistFile,
                settingsFile))
            {
                await vm2.LoadLocalStateAsync();

                Assert.Equal("mao", vm2.SelectedCharacter.Id);
                Assert.Equal("Noir", vm2.SelectedCharacter.DisplayName);
                Assert.Equal("Noir", initializedProfile2?.Name);
                Assert.Equal("mao", vm2.SettingsVM.SelectedCharacter?.Id);
            }
        }
        finally
        {
            RxApp.MainThreadScheduler = originalScheduler;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    // 英文界面下保存的英语音色，切回中文界面后不得再被 DJ 使用（实测英语音色念中文台词
    // 返回空音频，DJ 整句不出声）：别的主播身上残留的英语音色在 DJ 重新初始化时回退到默认音色
    [Fact]
    public async Task SwitchCharacter_DropsStaleEnglishVoiceAfterSwitchingToChineseUi()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var originalLanguage = AppLanguage.Current;

        var dir = Path.Combine(Path.GetTempPath(), $"airadio_stale_voice_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var playlistFile = Path.Combine(dir, "playlist.json");
        var settingsFile = Path.Combine(dir, "settings.json");

        try
        {
            var playlist = new List<Track>();
            var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
            var dj = new Mock<IDJService>();
            var profiles = new List<DJProfile>();
            dj.Setup(x => x.Initialize(It.IsAny<DJProfile>())).Callback<DJProfile>(p => profiles.Add(p));
            dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>())).ReturnsAsync((byte[]?)null);

            using (var vm = new MainWindowViewModel(
                audio.Object,
                dj.Object,
                new Mock<ILLMService>().Object,
                new Mock<ISecureStorage>().Object,
                new Mock<IMusicSearchService>().Object,
                new Mock<ISttService>().Object,
                playlistFile,
                settingsFile))
            {
                await vm.LoadLocalStateAsync();
                var noir = vm.Characters.First(c => c.Id == "mao");
                var lumen = vm.Characters.First(c => c.Id == "haru");
                await vm.SelectCharacterCommand.Execute(noir).FirstAsync();
                Assert.Equal(noir.VoiceId, profiles[^1].VoiceId);

                // 英文界面：给当前主播 Noir 存英语音色，此语言下合法，DJ 照常使用
                vm.SettingsVM.SelectedLanguage = "en";
                vm.SettingsVM.CharacterVoice = vm.SettingsVM.Voices.First(v => v.Id == "en-US-AriaNeural");
                await vm.SettingsVM.SaveCommand.Execute().FirstAsync();
                Assert.Equal("en-US-AriaNeural", profiles[^1].VoiceId);

                // 切回中文界面：语言切换会立刻重新初始化 DJ，残留的英语音色回退到主播默认音色
                vm.SettingsVM.SelectedCharacter = lumen;
                vm.SettingsVM.SelectedLanguage = "zh";
                Assert.Equal("mao", profiles[^1].Id);
                Assert.Equal(noir.VoiceId, profiles[^1].VoiceId);

                // 随后显式保存：编辑目标是 Lumen，电台当前主播随之切到 Lumen；
                // Noir 的英语音色原样留在配置里，再切回 Noir 时 DJ 仍然不用它
                await vm.SettingsVM.SaveCommand.Execute().FirstAsync();
                Assert.Equal("en-US-AriaNeural", vm.SettingsVM.GetOverride("mao")?.VoiceId);

                await vm.SelectCharacterCommand.Execute(noir).FirstAsync();
                Assert.Equal("mao", profiles[^1].Id);
                Assert.Equal(noir.VoiceId, profiles[^1].VoiceId);
            }
        }
        finally
        {
            AppLanguage.Apply(originalLanguage);
            RxApp.MainThreadScheduler = originalScheduler;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void BuildFallbackWelcomeText_DiffersAcrossCharactersAndMatchesTimeOfDay()
    {
        var afternoon = new DateTime(2026, 11, 25, 14, 30, 0);
        var lateNight = new DateTime(2026, 11, 25, 23, 30, 0);

        var afternoonLines = CharacterProfile.Presets
            .Select(c => MainWindowViewModel.BuildFallbackWelcomeText(c, afternoon))
            .ToList();

        Assert.Equal(CharacterProfile.Presets.Count, afternoonLines.Distinct().Count());
        Assert.All(afternoonLines, line => Assert.StartsWith("午后好", line));

        var asterNight = MainWindowViewModel.BuildFallbackWelcomeText(
            CharacterProfile.Presets.Single(c => c.Id == "hiyori"), lateNight);
        Assert.StartsWith("夜深了", asterNight);
        Assert.Contains("Aster", asterNight);
    }

    [Fact]
    public async Task StartSessionAsync_UsesLlmStationWelcomeWhenConfigured_AndFallsBackWhenNull()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        dj.SetupGet(x => x.IsLlmConfigured).Returns(true);
        dj.Setup(x => x.GenerateStationWelcomeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("午后好，我是 Aster，今天也慢慢听歌吧。");

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            await vm.StartSessionAsync();

            Assert.Contains(vm.ChatVM.Messages, m => m.Content == "午后好，我是 Aster，今天也慢慢听歌吧。");
            dj.Verify(x => x.GenerateStationWelcomeAsync(It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            vm?.Dispose();
        }

        var fallbackPlaylist = new List<Track>();
        var fallbackAudio = CreateAudioMock(fallbackPlaylist, () => fallbackPlaylist.FirstOrDefault());
        var fallbackDj = new Mock<IDJService>();
        var fallbackRecommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(fallbackDj, fallbackRecommendations);
        fallbackDj.SetupGet(x => x.IsLlmConfigured).Returns(true);
        fallbackDj.Setup(x => x.GenerateStationWelcomeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        MainWindowViewModel? fallbackVm = null;
        try
        {
            fallbackVm = CreateStartupSessionViewModel(fallbackAudio, fallbackDj, fallbackRecommendations);
            await fallbackVm.StartSessionAsync();

            Assert.Contains(fallbackVm.ChatVM.Messages, m => m.Content.Contains(fallbackVm.SelectedCharacter.DisplayName));
            fallbackDj.Verify(x => x.GenerateStationWelcomeAsync(It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            fallbackVm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_YieldsWhenCharacterSwitchedDuringWelcomeGeneration()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        dj.SetupGet(x => x.IsLlmConfigured).Returns(true);

        var welcomeGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dj.Setup(x => x.GenerateStationWelcomeAsync(It.IsAny<CancellationToken>()))
            .Returns(welcomeGate.Task);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);
            var startTask = vm.StartSessionAsync();

            // 模拟等待 LLM 开台欢迎语期间用户切换主播
            vm.SelectedCharacter = CharacterProfile.Presets.Single(c => c.Id == "ren");
            welcomeGate.SetResult("旧主播迟到的开台欢迎语");

            await startTask;

            Assert.DoesNotContain(vm.ChatVM.Messages, m => m.Content == "旧主播迟到的开台欢迎语");
            dj.Verify(x => x.GenerateSpeechAsync(It.IsAny<string>()), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_PrefetchFinishingBeforeWelcome_DoesNotTriggerYieldAndKeepsMessageOrder()
    {
        // 回归锚点：并行推荐预取先于 LLM 开台欢迎语完成时，不得提前写入节目单开场白气泡
        // （否则 ChatVM.Messages.Count > 0 会误判成用户已交互而吞掉欢迎语与开播，且气泡时序错乱）
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => null);
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        dj.SetupGet(x => x.IsLlmConfigured).Returns(true);

        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "Morning Song",
            Artist = "AIRadio",
            FilePath = "http://example.com/morning.mp3"
        };
        var program = new RadioProgram
        {
            Title = "今日电台",
            DjOpening = "我先为你排了 5 首可播放歌曲。",
            Tracks = { new RecommendedTrack { Track = recommended, IsPlayable = true } }
        };
        var prefetchFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Returns((RecommendationRequest _) =>
            {
                recommendations.SetupGet(r => r.CurrentProgram).Returns(program);
                prefetchFinished.TrySetResult(true);
                return Task.FromResult<Track?>(recommended);
            });

        dj.Setup(x => x.GenerateStationWelcomeAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                // 确保欢迎语在推荐预取完成后才返回
                await prefetchFinished.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                return "早上好啊，我是 Sonnet。";
            });

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);

            await vm.StartSessionAsync();

            var messages = vm.ChatVM.Messages.Select(m => m.Content).ToList();
            var welcomeIdx = messages.FindIndex(m => m.Contains("早上好啊，我是 Sonnet。"));
            var openingIdx = messages.FindIndex(m => m.Contains("可播放歌曲") || m.Contains("playable track"));
            Assert.True(welcomeIdx >= 0, "开台欢迎语不应被并行预取误拦截");
            Assert.True(openingIdx > welcomeIdx, "节目单开场白应排在开台欢迎语之后");
            audio.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "test:recommended"), It.IsAny<string?>()), Times.Once);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task LoadLocalStateAsync_ThenStartSessionAsync_KeepsIdleUntilRecommendationAndDoesNotAnchorPlaylistFirst()
    {
        // 回归锚点：启动恢复持久化歌单后保持待机态（不提前显示歌单第 1 首），
        // 开台推荐也不再固定把歌单第 1 首作为当前歌曲锚点，编排完成后直接播推荐曲
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlistFile = CreateTempPlaylistFile();
        await File.WriteAllTextAsync(playlistFile,
            """
            {
              "Version": 3,
              "Tracks": [
                {
                  "Id": "netease:luoshengmen",
                  "Title": "罗生门 (Follow)",
                  "Artist": "梨冻紧",
                  "Album": "",
                  "DurationMs": 240000,
                  "FilePath": "",
                  "SourceId": "netease:luoshengmen",
                  "IsOnline": true,
                  "IsFavorite": false
                }
              ],
              "FavoriteIds": []
            }
            """);

        var audio = new AudioService();
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);
        RecommendationRequest? capturedRequest = null;
        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "Fresh Opening Track",
            Artist = "Fresh Artist",
            FilePath = "http://example.com/fresh.mp3"
        };
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Returns((RecommendationRequest req) =>
            {
                capturedRequest = req;
                return Task.FromResult<Track?>(recommended);
            });

        MainWindowViewModel? vm = null;
        try
        {
            vm = new MainWindowViewModel(
                audio,
                dj.Object,
                new Mock<ILLMService>().Object,
                new Mock<ISecureStorage>().Object,
                new Mock<IMusicSearchService>().Object,
                new Mock<ISttService>().Object,
                playlistFile,
                settingsFile: CreateTempSettingsFile(),
                recommendationService: recommendations.Object);

            await vm.LoadLocalStateAsync();

            Assert.Single(vm.PlaylistVM.Tracks);
            Assert.Null(audio.CurrentTrack);
            Assert.NotEqual("罗生门 (Follow)", vm.PlayerVM.TrackTitle);

            await vm.StartSessionAsync();

            Assert.NotNull(capturedRequest);
            Assert.Null(capturedRequest!.CurrentTrack);
            Assert.Equal("test:recommended", audio.CurrentTrack?.SourceId);
            Assert.Equal("Fresh Opening Track", vm.PlayerVM.TrackTitle);
        }
        finally
        {
            vm?.Dispose();
            audio.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task StartSessionAsync_FallbackSingleTrackDoesNotPublishEmptyProgramOpening()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var playlist = new List<Track>();
        var audio = CreateAudioMock(playlist, () => null);
        var dj = new Mock<IDJService>();
        var recommendations = new Mock<IRecommendationService>();
        SetupStartupSessionMocks(dj, recommendations);

        var emptyProgram = new RadioProgram
        {
            Title = "今日电台",
            DjOpening = "暂时没找到合适的可播放歌曲。",
            Tracks = { new RecommendedTrack { Track = new Track { Title = "Unplayable" }, IsPlayable = false } }
        };
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Returns((RecommendationRequest _) =>
            {
                recommendations.SetupGet(r => r.CurrentProgram).Returns(emptyProgram);
                return Task.FromResult<Track?>(null);
            });
        var fallbackTrack = new Track
        {
            Id = "dj-fallback",
            SourceId = "test:dj-fallback",
            Title = "DJ Fallback Song",
            Artist = "DJ Pick",
            FilePath = "http://example.com/fallback.mp3"
        };
        dj.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync(fallbackTrack);

        MainWindowViewModel? vm = null;
        try
        {
            vm = CreateStartupSessionViewModel(audio, dj, recommendations);

            await vm.StartSessionAsync();

            audio.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "test:dj-fallback"), It.IsAny<string?>()), Times.Once);
            Assert.DoesNotContain(vm.ChatVM.Messages, m =>
                m.Content.Contains("暂时没找到合适的可播放歌曲") || m.Content.Contains("couldn't find a suitable playable track"));
            audio.Verify(x => x.PlayRadioSoundFx(RadioFxKind.StationChime), Times.Never);
        }
        finally
        {
            vm?.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [Fact]
    public async Task SettingsSave_SwitchesActiveCharacterOnPlayerPage_AndReopenDiscardsUncommittedSelection()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;

        var dir = Path.Combine(Path.GetTempPath(), $"airadio_settings_char_switch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var playlistFile = Path.Combine(dir, "playlist.json");
        var settingsFile = Path.Combine(dir, "settings.json");

        try
        {
            var playlist = new List<Track>();
            var audio = CreateAudioMock(playlist, () => playlist.FirstOrDefault());
            var dj1 = new Mock<IDJService>();
            DJProfile? initializedProfile1 = null;
            dj1.Setup(x => x.Initialize(It.IsAny<DJProfile>())).Callback<DJProfile>(p => initializedProfile1 = p);
            dj1.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>())).ReturnsAsync((byte[]?)null);

            using (var vm1 = new MainWindowViewModel(
                audio.Object,
                dj1.Object,
                new Mock<ILLMService>().Object,
                new Mock<ISecureStorage>().Object,
                new Mock<IMusicSearchService>().Object,
                new Mock<ISttService>().Object,
                playlistFile,
                settingsFile))
            {
                await vm1.LoadLocalStateAsync();
                Assert.Equal("haru", vm1.SelectedCharacter.Id);

                // 1. 打开设置切换下拉但不保存并关闭：播放页主播不变；再次打开设置时表单对齐回当前生效主播
                vm1.IsSettingsOpen = true;
                var noir = vm1.Characters.Single(c => c.Id == "mao");
                vm1.SettingsVM.SelectedCharacter = noir;
                vm1.SettingsVM.CharacterPersonality = "unsaved draft";
                Assert.Equal("haru", vm1.SelectedCharacter.Id);

                vm1.IsSettingsOpen = false;
                vm1.IsSettingsOpen = true;
                Assert.Equal("haru", vm1.SettingsVM.SelectedCharacter?.Id);
                Assert.NotEqual("unsaved draft", vm1.SettingsVM.CharacterPersonality);

                // 1b. 停留在当前生效主播仅修改人设草稿且不保存：关闭再重开应回滚草稿
                var savedHaruPersonality = vm1.SettingsVM.CharacterPersonality;
                vm1.SettingsVM.CharacterPersonality = "unsaved same-host draft";
                vm1.IsSettingsOpen = false;
                vm1.IsSettingsOpen = true;
                Assert.Equal("haru", vm1.SettingsVM.SelectedCharacter?.Id);
                Assert.Equal(savedHaruPersonality, vm1.SettingsVM.CharacterPersonality);

                // 2. 在设置页切换到 Vega 并点击保存：播放页当前主播、DJ 画像与持久化配置同步生效
                var vega = vm1.Characters.Single(c => c.Id == "ren");
                vm1.SettingsVM.SelectedCharacter = vega;
                vm1.SettingsVM.CharacterPersonality = "custom vega persona";
                await vm1.SettingsVM.SaveCommand.Execute().FirstAsync();

                Assert.Equal("ren", vm1.SelectedCharacter.Id);
                Assert.Equal(vega.DisplayName, vm1.SelectedCharacter.DisplayName);
                Assert.Equal("ren", vm1.SettingsVM.SelectedCharacterId);
                Assert.Equal(vega.DisplayName, initializedProfile1?.Name);
                Assert.Equal("custom vega persona", initializedProfile1?.SystemPrompt);

                // 3. 在设置页切回原主播并保存，再切回 Vega（双方覆盖项已存在）仍能双向同步
                var lumen = vm1.Characters.Single(c => c.Id == "haru");
                vm1.SettingsVM.SelectedCharacter = lumen;
                await vm1.SettingsVM.SaveCommand.Execute().FirstAsync();
                Assert.Equal("haru", vm1.SelectedCharacter.Id);
                Assert.Equal(lumen.DisplayName, initializedProfile1?.Name);

                vm1.SettingsVM.SelectedCharacter = vega;
                await vm1.SettingsVM.SaveCommand.Execute().FirstAsync();
                Assert.Equal("ren", vm1.SelectedCharacter.Id);
                Assert.Equal(vega.DisplayName, initializedProfile1?.Name);
            }

            // 4. 模拟重启：加载同一份 settings.json 后保持设置页保存的主播 Vega
            var dj2 = new Mock<IDJService>();
            DJProfile? initializedProfile2 = null;
            dj2.Setup(x => x.Initialize(It.IsAny<DJProfile>())).Callback<DJProfile>(p => initializedProfile2 = p);

            using (var vm2 = new MainWindowViewModel(
                audio.Object,
                dj2.Object,
                new Mock<ILLMService>().Object,
                new Mock<ISecureStorage>().Object,
                new Mock<IMusicSearchService>().Object,
                new Mock<ISttService>().Object,
                playlistFile,
                settingsFile))
            {
                await vm2.LoadLocalStateAsync();
                Assert.Equal("ren", vm2.SelectedCharacter.Id);
                Assert.Equal("Vega", vm2.SelectedCharacter.DisplayName);
                Assert.Equal("Vega", initializedProfile2?.Name);
                Assert.Equal("custom vega persona", initializedProfile2?.SystemPrompt);
            }
        }
        finally
        {
            RxApp.MainThreadScheduler = originalScheduler;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}
