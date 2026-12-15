using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class AudioServiceTests
{
    [Fact]
    public void AutomaticSkipGuard_BlocksThirdFailureAndResetsAfterSuccess()
    {
        var guard = new AutomaticSkipGuard();

        Assert.False(guard.Record("甲", "unavailable").IsBlocked);
        Assert.False(guard.Record("乙", "timeout").IsBlocked);
        var blocked = guard.Record("丙", "auth required");

        Assert.True(blocked.IsBlocked);
        Assert.Equal(3, blocked.ConsecutiveFailures);
        Assert.Equal(3, blocked.RecentFailures.Count);
        Assert.True(guard.Reset());
        Assert.False(guard.Record("丁", "unavailable").IsBlocked);
    }

    [Fact]
    public void SourceHealthRegistry_OpensAfterThreeTransportFailuresAndRecoversAfterCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        var registry = new SourceHealthRegistry(() => now);

        registry.RecordTransportFailure("测试源");
        registry.RecordTransportFailure("测试源");
        Assert.True(registry.CanRequest("测试源", out _));
        registry.RecordTransportFailure("测试源");

        Assert.False(registry.CanRequest("测试源", out var remaining));
        Assert.Equal(SourceHealthRegistry.CircuitDuration, remaining);
        now += SourceHealthRegistry.CircuitDuration;
        Assert.True(registry.CanRequest("测试源", out _));
    }

    [Fact]
    public void SourceHealthRegistry_ResetImmediatelyClosesCircuit()
    {
        var registry = new SourceHealthRegistry();
        registry.RecordTransportFailure("酷狗音乐");
        registry.RecordTransportFailure("酷狗音乐");
        registry.RecordTransportFailure("酷狗音乐");
        Assert.False(registry.CanRequest("酷狗音乐", out _));

        registry.Reset("酷狗音乐");

        Assert.True(registry.CanRequest("酷狗音乐", out _));
    }

    [Fact]
    public void NewInstance_HasEmptyPlaylist()
    {
        var svc = new AudioService();
        Assert.Empty(svc.Playlist);
        Assert.Null(svc.CurrentTrack);
        svc.Dispose();
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var svc = new AudioService();

        svc.Dispose();

        var exception = Record.Exception(svc.Dispose);

        Assert.Null(exception);
        Assert.False(svc.IsPlaying);
        Assert.Equal(TimeSpan.Zero, svc.CurrentPosition);
        Assert.Equal(TimeSpan.Zero, svc.Duration);
    }

    [Fact]
    public void Dispose_AfterTtsPlaybackAttempt_IsSafe()
    {
        var svc = DesktopTestBootstrap.CreateTtsDecoder();
        try
        {
            svc.PlayTtsAudio(Array.Empty<byte>());

            var exception = Record.Exception(svc.Dispose);

            Assert.Null(exception);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void LoadTracks_SetsCurrentTrackToFirst()
    {
        var svc = new AudioService();
        var tracks = new List<Track>
        {
            new Track { Title = "A", FilePath = "" },
            new Track { Title = "B", FilePath = "" }
        };

        svc.LoadTracks(tracks);

        Assert.Equal(2, svc.Playlist.Count);
        Assert.Equal("A", svc.Playlist[0].Title);
        svc.Dispose();
    }

    [Fact]
    public void AddTracks_AppendsToExisting()
    {
        var svc = new AudioService();
        svc.LoadTracks(new[] { new Track { Title = "A", FilePath = "" } });

        svc.AddTracks(new[] { new Track { Title = "B", FilePath = "" } });

        Assert.Equal(2, svc.Playlist.Count);
        Assert.Equal("B", svc.Playlist[1].Title);
        svc.Dispose();
    }

    [Fact]
    public void RemoveTrack_RemovesFromPlaylist()
    {
        var svc = new AudioService();
        var track = new Track { Title = "Test", FilePath = "" };
        svc.LoadTracks(new[] { track });

        svc.RemoveTrack(track);

        Assert.Empty(svc.Playlist);
    }

    [Fact]
    public void ClearPlaylist_RemovesAllTracks()
    {
        var svc = new AudioService();
        svc.LoadTracks(new[]
        {
            new Track { Title = "A", FilePath = "" },
            new Track { Title = "B", FilePath = "" }
        });

        svc.ClearPlaylist();

        Assert.Empty(svc.Playlist);
    }

    [Fact]
    public void MoveTrack_ReordersCanonicalEntries()
    {
        using var svc = new AudioService();
        svc.LoadTracks(new[]
        {
            new Track { SourceId = "kugou:a", Title = "A" },
            new Track { SourceId = "kugou:b", Title = "B" },
            new Track { SourceId = "kugou:c", Title = "C" }
        });

        svc.MoveTrack(0, 2);

        Assert.Equal(new[] { "B", "C", "A" }, svc.Playlist.Select(track => track.Title));
    }

    [Fact]
    public void MoveTrack_MovingCurrentTrackKeepsPlaybackAndIndex()
    {
        using var svc = new AudioService();
        var a = new Track { SourceId = "kugou:a", Title = "A" };
        var b = new Track { SourceId = "kugou:b", Title = "B" };
        var c = new Track { SourceId = "kugou:c", Title = "C" };
        svc.LoadTracks(new[] { a, b, c });
        svc.PlayTrack(b);
        var currentIndexField = typeof(AudioService).GetField(
            "_currentIndex", BindingFlags.NonPublic | BindingFlags.Instance);

        svc.MoveTrack(1, 2);

        Assert.Equal(new[] { "A", "C", "B" }, svc.Playlist.Select(track => track.Title));
        Assert.Same(b, svc.CurrentTrack);
        Assert.Equal(2, (int)currentIndexField!.GetValue(svc)!);
    }

    [Fact]
    public void MoveTrack_WithTransientContextTracksUsesCanonicalIndexes()
    {
        // 上下文播放的瞬态曲寄居主列表但不占 canonical 索引：
        // canonical 重排不得错碰瞬态槽，当前曲（瞬态）保持不变
        using var svc = new AudioService();
        var a = new Track { SourceId = "kugou:a", Title = "A" };
        var b = new Track { SourceId = "kugou:b", Title = "B" };
        var c = new Track { SourceId = "kugou:c", Title = "C" };
        svc.LoadTracks(new[] { a, b, c });
        var transient = new Track { SourceId = "kugou:x", Title = "X" };
        svc.StartPlaybackContext(new[] { transient }, startIndex: 0);
        var currentIndexField = typeof(AudioService).GetField(
            "_currentIndex", BindingFlags.NonPublic | BindingFlags.Instance);

        svc.MoveTrack(0, 2);

        // 真实主列表 = canonical [B,C,A] + 瞬态 X 仍挂末尾
        Assert.Equal(new[] { "B", "C", "A", "X" }, svc.Playlist.Select(track => track.Title));
        Assert.Same(transient, svc.CurrentTrack);
        Assert.Equal(3, (int)currentIndexField!.GetValue(svc)!);
    }

    [Fact]
    public void MoveTrack_InvalidIndexes_NoOp()
    {
        using var svc = new AudioService();
        svc.LoadTracks(new[]
        {
            new Track { SourceId = "kugou:a", Title = "A" },
            new Track { SourceId = "kugou:b", Title = "B" }
        });

        svc.MoveTrack(-1, 0);
        svc.MoveTrack(0, 5);
        svc.MoveTrack(1, 1);

        Assert.Equal(new[] { "A", "B" }, svc.Playlist.Select(track => track.Title));
    }

    [Fact]
    public void Shuffle_TogglesShuffleState()
    {
        var svc = new AudioService();
        Assert.False(svc.IsShuffled);

        svc.Shuffle();
        Assert.True(svc.IsShuffled);

        svc.Shuffle();
        Assert.False(svc.IsShuffled);
        svc.Dispose();
    }

    [Fact]
    public void SetRepeatMode_ChangesRepeatMode()
    {
        var svc = new AudioService();
        Assert.Equal("radio", svc.RepeatMode);

        svc.SetRepeatMode("list");
        Assert.Equal("list", svc.RepeatMode);

        svc.SetRepeatMode("single");
        Assert.Equal("single", svc.RepeatMode);
        svc.Dispose();
    }

    [Fact]
    public void PlaybackContext_PreservesOrderAndSelectedPosition()
    {
        using var svc = new AudioService();
        var tracks = new[]
        {
            new Track { SourceId = "kugou:a", Title = "A" },
            new Track { SourceId = "kugou:b", Title = "B" },
            new Track { SourceId = "kugou:c", Title = "C" }
        };

        svc.StartPlaybackContext(tracks, startIndex: 1, contextName: "酷狗 · 通勤");
        Assert.Equal("酷狗 · 通勤", svc.PlaybackContextName);
        Assert.Equal(new[] { "A", "B", "C" }, svc.PlaybackQueue.Select(track => track.Title));
    }

    [Fact]
    public void DirectLibraryPlayback_ClearsRemotePlaybackContext()
    {
        using var svc = new AudioService();
        var local = new Track { SourceId = "local:a", Title = "Local" };
        svc.LoadTracks(new[] { local });
        svc.StartPlaybackContext(new[] { new Track { SourceId = "kugou:a", Title = "Remote" } });

        svc.PlayTrack(local);

        Assert.Empty(svc.PlaybackQueue);
        Assert.Equal(string.Empty, svc.PlaybackContextName);
        Assert.DoesNotContain(svc.Playlist, track => track.SourceId == "kugou:a");
    }

    [Fact]
    public void PlayNext_CreatesQueueAroundCurrentTrack()
    {
        using var svc = new AudioService();
        var current = new Track { SourceId = "local:a", Title = "Current" };
        svc.LoadTracks(new[] { current });
        svc.PlayNextInQueue(new Track { SourceId = "kugou:b", Title = "Next" });

        Assert.Equal(new[] { "Current", "Next" }, svc.PlaybackQueue.Select(track => track.Title));
    }

    [Fact]
    public void QueueWithoutCurrentTrack_CanAdvanceToFirstQueuedTrack()
    {
        using var svc = new AudioService();
        svc.AddToQueue(new Track
        {
            SourceId = "kugou:first",
            Title = "First",
            FilePath = "http://example.com/first.mp3"
        });
        var method = typeof(AudioService).GetMethod(
            "TryAdvancePlaybackContext",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var args = new object[] { false, false };

        var advanced = (bool)method.Invoke(svc, args)!;

        Assert.True(advanced);
        Assert.True((bool)args[1]);
        Assert.Equal("First", svc.CurrentTrack?.Title);
    }

    [Fact]
    public void SingleTrackContext_WrapWithCanonicalLibrary_TreatedAsExhausted()
    {
        // 护栏：单元素队列 wrap 只会重播自己，主歌单有曲可回落时视为耗尽（hadContext=false
        // 让列表循环落回主歌单、手动 Next 进主歌单），不静默自循环
        using var svc = new AudioService();
        svc.LoadTracks(new[] { new Track { SourceId = "local:a", Title = "Local" } });
        svc.StartPlaybackContext(new[]
        {
            new Track { SourceId = "kugou:solo", Title = "Solo", FilePath = "http://example.com/solo.mp3" }
        }, contextName: "搜索结果");
        var method = typeof(AudioService).GetMethod(
            "TryAdvancePlaybackContext",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var args = new object[] { true, false };

        var advanced = (bool)method.Invoke(svc, args)!;

        Assert.False(advanced);
        Assert.False((bool)args[1]);
        Assert.Empty(svc.PlaybackQueue);
        Assert.Equal(string.Empty, svc.PlaybackContextName);
    }

    [Fact]
    public void SingleTrackContext_WrapWithEmptyLibrary_ReplaysCurrent()
    {
        // 护栏兜底：主歌单为空（canonical 全空）时保持 wrap 重播当前，防静默停摆
        using var svc = new AudioService();
        var solo = new Track { SourceId = "kugou:solo", Title = "Solo", FilePath = "http://example.com/solo.mp3" };
        svc.StartPlaybackContext(new[] { solo }, contextName: "搜索结果");
        var method = typeof(AudioService).GetMethod(
            "TryAdvancePlaybackContext",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var args = new object[] { true, false };

        var advanced = (bool)method.Invoke(svc, args)!;

        Assert.True(advanced);
        Assert.True((bool)args[1]);
        Assert.Single(svc.PlaybackQueue);
        Assert.Equal("Solo", svc.CurrentTrack?.Title);
    }

    [Fact]
    public void MultiTrackContext_WrapAtEnd_StillWraps()
    {
        using var svc = new AudioService();
        svc.LoadTracks(new[] { new Track { SourceId = "local:a", Title = "Local" } });
        svc.StartPlaybackContext(new[]
        {
            new Track { SourceId = "kugou:a", Title = "A", FilePath = "http://example.com/a.mp3" },
            new Track { SourceId = "kugou:b", Title = "B", FilePath = "http://example.com/b.mp3" }
        }, startIndex: 1, contextName: "搜索结果");
        var method = typeof(AudioService).GetMethod(
            "TryAdvancePlaybackContext",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var args = new object[] { true, false };

        var advanced = (bool)method.Invoke(svc, args)!;

        Assert.True(advanced);
        Assert.Equal("A", svc.CurrentTrack?.Title);
    }

    [Fact]
    public void ContextExhaustionWithoutWrap_StillReportsHadContext()
    {
        // 既有语义锚定：非 wrap 耗尽（电台/顺序模式）hadContext=true，手动 Next 不跳资料库
        using var svc = new AudioService();
        svc.StartPlaybackContext(new[]
        {
            new Track { SourceId = "kugou:solo", Title = "Solo", FilePath = "http://example.com/solo.mp3" }
        }, contextName: "搜索结果");
        var method = typeof(AudioService).GetMethod(
            "TryAdvancePlaybackContext",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var args = new object[] { false, false };

        var advanced = (bool)method.Invoke(svc, args)!;

        Assert.False(advanced);
        Assert.True((bool)args[1]);
        Assert.Empty(svc.PlaybackQueue);
    }

    [Fact]
    public void AddTracks_PromotesTransientContextTrackInPlace()
    {
        // 收藏转正既有机制：瞬态插播曲被同身份曲目 AddTracks（如 ❤️ 收藏把曲目写进主歌单）时
        // 原地替换瞬态槽并移出瞬态集——清空播放上下文后该曲仍留在主歌单
        using var svc = new AudioService();
        svc.LoadTracks(new[] { new Track { SourceId = "local:a", Title = "Local" } });
        var transient = new Track { SourceId = "kugou:x", Title = "X" };
        svc.StartPlaybackContext(new[] { transient }, contextName: "搜索结果");
        Assert.Contains(svc.Playlist, track => ReferenceEquals(track, transient));

        var promoted = new Track { SourceId = "kugou:x", Title = "X", FilePath = "http://example.com/x.mp3" };
        svc.AddTracks(new[] { promoted });

        Assert.DoesNotContain(svc.Playlist, track => ReferenceEquals(track, transient));
        Assert.Contains(svc.Playlist, track => ReferenceEquals(track, promoted));
        // 已转正：清空播放上下文不再把该曲当瞬态移除
        svc.ClearPlaybackContext();
        Assert.Contains(svc.Playlist, track => ReferenceEquals(track, promoted));
    }

    [Fact]
    public async Task Next_RadioMode_AdvancesContextBeforeRecommendationCallback()
    {
        // 电台模式下点搜索结果 = 插播：上下文优先于推荐回调连播，耗尽后才交回电台链
        using var svc = new AudioService();
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        svc.SetRepeatMode("radio");
        svc.SetNextCallback(_ =>
        {
            Interlocked.Increment(ref callbackCount);
            callbackStarted.TrySetResult();
            return Task.FromResult<Track?>(new Track
            {
                SourceId = "radio:next",
                Title = "Recommended",
                FilePath = "http://example.com/recommended.mp3"
            });
        });
        svc.StartPlaybackContext(new[]
        {
            new Track { SourceId = "netease:a", Title = "A", FilePath = "http://example.com/a.mp3" },
            new Track { SourceId = "netease:b", Title = "B", FilePath = "http://example.com/b.mp3" }
        }, contextName: "搜索结果");

        svc.Next();
        await Task.Delay(200);

        Assert.Equal(0, callbackCount);
        Assert.Equal("B", svc.CurrentTrack?.Title);

        svc.Next();
        await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(200);

        Assert.Equal(1, callbackCount);
        Assert.Equal("Recommended", svc.CurrentTrack?.Title);
        svc.Dispose();
    }

    [Fact]
    public async Task PendingRadioNext_DoesNotOverrideNewPlaybackContext()
    {
        using var svc = new AudioService();
        svc.LoadTracks(new[]
        {
            new Track { SourceId = "local:current", Title = "Current", FilePath = "http://example.com/current.mp3" }
        });
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recommendation = new TaskCompletionSource<Track?>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.SetRepeatMode("radio");
        svc.SetNextCallback(_ =>
        {
            callbackStarted.TrySetResult();
            return recommendation.Task;
        });

        svc.Next();
        await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        svc.StartPlaybackContext(new[]
        {
            new Track { SourceId = "kugou:new", Title = "New context", FilePath = "http://example.com/new.mp3" }
        }, contextName: "酷狗 · 新歌单");
        recommendation.TrySetResult(new Track
        {
            SourceId = "radio:stale",
            Title = "Stale recommendation",
            FilePath = "http://example.com/stale.mp3"
        });

        await Task.Delay(150);

        Assert.Equal("酷狗 · 新歌单", svc.PlaybackContextName);
        Assert.Equal("New context", svc.CurrentTrack?.Title);
    }

    [Fact]
    public void Volume_ClampsToValidRange()
    {
        var svc = new AudioService();
        svc.Volume = 1.5f;
        Assert.InRange(svc.Volume, 0.0f, 1.0f);

        svc.Volume = -0.5f;
        Assert.InRange(svc.Volume, 0.0f, 1.0f);

        svc.Volume = 0.5f;
        Assert.InRange(svc.Volume, 0.0f, 1.0f);
        svc.Dispose();
    }

    [Fact]
    public void Volume_ReturnsConfiguredUserVolumeWithoutPlayback()
    {
        var svc = new AudioService();
        try
        {
            svc.Volume = 0.5f;

            Assert.Equal(0.5f, svc.Volume, precision: 2);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void PlayAtIndex_ClampsToValidRange()
    {
        var svc = new AudioService();
        svc.LoadTracks(new[] { new Track { Title = "A", FilePath = "" } });

        svc.PlayAtIndex(5);  // out of range
        Assert.NotNull(svc.CurrentTrack);

        svc.PlayAtIndex(-1); // negative
        Assert.NotNull(svc.CurrentTrack);

        svc.Dispose();
    }

    [Fact]
    public void StopTts_PublishesNotSpeakingState()
    {
        var svc = new AudioService();
        var states = new List<bool>();
        using var sub = svc.TtsStateChanged.Subscribe(states.Add);

        svc.StopTts();

        Assert.Contains(false, states);
        svc.Dispose();
    }

    [Fact]
    public async Task Next_RadioMode_DoesNotDuplicateTrackAlreadyAddedByCallback()
    {
        var svc = new AudioService();
        var recommended = new Track
        {
            Id = "recommended",
            SourceId = "test:recommended",
            Title = "Recommended",
            Artist = "DJ",
            FilePath = "http://example.com/recommended.mp3"
        };
        svc.LoadTracks(new[]
        {
            new Track
            {
                Id = "current",
                SourceId = "test:current",
                Title = "Current",
                Artist = "DJ",
                FilePath = "http://example.com/current.mp3"
            }
        });
        svc.SetRepeatMode("radio");
        svc.SetNextCallback(_ =>
        {
            svc.AddTracks(new[] { recommended });
            return Task.FromResult<Track?>(recommended);
        });

        svc.Next();
        await Task.Delay(200);

        Assert.Equal(2, svc.Playlist.Count);
        Assert.Single(svc.Playlist, t => t.SourceId == "test:recommended");
        svc.Dispose();
    }

    [Fact]
    public async Task Next_RadioMode_FallsBackToPlaylistWhenRecommendationIsUnavailable()
    {
        var svc = new AudioService();
        try
        {
            svc.LoadTracks(new[]
            {
                new Track
                {
                    Title = "Current",
                    SourceId = "test:current",
                    FilePath = "http://example.com/current.mp3"
                },
                new Track
                {
                    Title = "Fallback",
                    SourceId = "test:fallback",
                    FilePath = "http://example.com/fallback.mp3"
                }
            });
            svc.SetRepeatMode("radio");
            svc.SetNextCallback(_ => Task.FromResult<Track?>(null));

            svc.Next();
            await Task.Delay(100);

            Assert.Equal("Fallback", svc.CurrentTrack?.Title);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void LooksLikeEarlyEnd_ReturnsTrueForLongTrackEndingTooSoon()
    {
        var svc = new AudioService();
        var startedField = typeof(AudioService).GetField("_trackStartedAtMs", BindingFlags.NonPublic | BindingFlags.Instance);
        var method = typeof(AudioService).GetMethod("LooksLikeEarlyEnd", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(startedField);
        Assert.NotNull(method);

        startedField!.SetValue(svc, Environment.TickCount64 - 30_000);
        var track = new Track { Title = "Long", Duration = TimeSpan.FromMinutes(4) };

        var result = (bool)method!.Invoke(svc, new object[] { track })!;

        Assert.True(result);
        svc.Dispose();
    }

    [Fact]
    public void LooksLikeEarlyEnd_ReturnsFalseForShortTracks()
    {
        var svc = new AudioService();
        var method = typeof(AudioService).GetMethod("LooksLikeEarlyEnd", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var track = new Track { Title = "Short", Duration = TimeSpan.FromSeconds(40) };

        var result = (bool)method!.Invoke(svc, new object[] { track })!;

        Assert.False(result);
        svc.Dispose();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(5, 2)]
    public void GetEarlyEndRecoveryAction_UsesBoundedRecoverySequence(
        int completedRecoveryCount,
        int expectedAction)
    {
        var result = AudioService.GetEarlyEndRecoveryAction(completedRecoveryCount);

        Assert.Equal((AudioService.EarlyEndRecoveryAction)expectedAction, result);
    }

    [Fact]
    public async Task AlternativeSourceRetry_DoesNotApplyResultAfterPlaybackRequestChanges()
    {
        var svc = new AudioService();
        try
        {
            var original = new Track
            {
                Title = "Original",
                SourceId = "netease:123",
                FilePath = "https://trial.invalid/30s.mp3"
            };
            var selected = new Track
            {
                Title = "Selected",
                SourceId = "kuwo:789",
                FilePath = "https://selected.invalid/full.mp3"
            };
            svc.LoadTracks(new[] { original, selected });

            var resolverStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var resolverCompletion = new TaskCompletionSource<TrackUrlResolution?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            svc.SetFallbackTrackUrlResolver((_, _) =>
            {
                resolverStarted.TrySetResult(true);
                return resolverCompletion.Task;
            });

            var requestIdField = typeof(AudioService).GetField(
                "_playRequestId",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var currentIndexField = typeof(AudioService).GetField(
                "_currentIndex",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var recoveryScheduledField = typeof(AudioService).GetField(
                "_recoveryScheduled",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var scheduleMethod = typeof(AudioService).GetMethod(
                "ScheduleAlternativeSourceRetry",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(requestIdField);
            Assert.NotNull(currentIndexField);
            Assert.NotNull(recoveryScheduledField);
            Assert.NotNull(scheduleMethod);

            var requestId = (int)requestIdField!.GetValue(svc)!;
            scheduleMethod!.Invoke(svc, new object[] { 0, original, requestId });
            await resolverStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            requestIdField.SetValue(svc, requestId + 1);
            currentIndexField!.SetValue(svc, 1);
            resolverCompletion.SetResult(new TrackUrlResolution(
                "https://fallback.invalid/full.mp3",
                "fallback:456"));

            for (var attempt = 0;
                 attempt < 100 && (int)recoveryScheduledField!.GetValue(svc)! != 0;
                 attempt++)
            {
                await Task.Delay(10);
            }

            Assert.Equal(0, (int)recoveryScheduledField!.GetValue(svc)!);
            Assert.Same(selected, svc.CurrentTrack);
            Assert.Equal("netease:123", original.SourceId);
            Assert.Equal("https://trial.invalid/30s.mp3", original.FilePath);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task RefreshBeforePlay_DoesNotApplyResolutionToStaleRequest()
    {
        var svc = new AudioService();
        try
        {
            var original = new Track
            {
                Title = "Original",
                SourceId = "netease:123",
                FilePath = "https://trial.invalid/30s.mp3"
            };
            var selected = new Track
            {
                Title = "Selected",
                SourceId = "kuwo:789",
                FilePath = "https://selected.invalid/full.mp3"
            };
            svc.LoadTracks(new[] { original, selected });

            var resolverCompletion = new TaskCompletionSource<TrackUrlResolution?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            svc.SetTrackUrlResolver((_, _) => resolverCompletion.Task);

            var requestIdField = typeof(AudioService).GetField(
                "_playRequestId",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var currentIndexField = typeof(AudioService).GetField(
                "_currentIndex",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var refreshMethod = typeof(AudioService).GetMethod(
                "RefreshAndPlayTrackAsync",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(requestIdField);
            Assert.NotNull(currentIndexField);
            Assert.NotNull(refreshMethod);

            var requestId = (int)requestIdField!.GetValue(svc)!;
            var refreshTask = (Task)refreshMethod!.Invoke(
                svc,
                new object[] { 0, original, requestId, true })!;

            requestIdField.SetValue(svc, requestId + 1);
            currentIndexField!.SetValue(svc, 1);
            resolverCompletion.SetResult(new TrackUrlResolution(
                "https://fallback.invalid/full.mp3",
                "fallback:456"));
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Same(selected, svc.CurrentTrack);
            Assert.Equal("netease:123", original.SourceId);
            Assert.Equal("https://trial.invalid/30s.mp3", original.FilePath);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task BackgroundRefresh_DoesNotPublishAlternativeSourceBeforeItPlays()
    {
        var svc = new AudioService();
        try
        {
            var track = new Track
            {
                Title = "Original",
                SourceId = "netease:123",
                FilePath = "https://current.invalid/song.mp3"
            };
            svc.LoadTracks(new[] { track });
            svc.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(
                new TrackUrlResolution("https://fallback.invalid/song.mp3", "audius:456")));

            var requestIdField = typeof(AudioService).GetField(
                "_playRequestId", BindingFlags.NonPublic | BindingFlags.Instance);
            var refreshMethod = typeof(AudioService).GetMethod(
                "RefreshTrackUrlAsync", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(requestIdField);
            Assert.NotNull(refreshMethod);

            var requestId = (int)requestIdField!.GetValue(svc)!;
            var refreshTask = (Task)refreshMethod!.Invoke(svc, new object[] { track, requestId })!;
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal("netease:123", track.SourceId);
            Assert.Equal("https://current.invalid/song.mp3", track.FilePath);

            svc.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(
                new TrackUrlResolution("https://renewed.invalid/song.mp3", "netease:123")));
            refreshTask = (Task)refreshMethod.Invoke(svc, new object[] { track, requestId })!;
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("https://renewed.invalid/song.mp3", track.FilePath);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void RecoveryBudget_AnchorsOnceAndCapsSubsequentSteps()
    {
        var svc = new AudioService();
        try
        {
            // 未进入恢复流程：单步超时不受收紧
            Assert.Equal(TimeSpan.FromSeconds(8), svc.CapByRecoveryBudget(TimeSpan.FromSeconds(8)));

            svc.EnsureRecoveryDeadline();
            var firstCap = svc.CapByRecoveryBudget(TimeSpan.FromSeconds(60));
            Assert.True(firstCap > TimeSpan.Zero && firstCap <= TimeSpan.FromSeconds(12),
                $"cap should stay within total budget, got {firstCap}");

            // 重复锚定不得顺延预算：恢复流程中多次早停/错误共享同一窗口
            System.Threading.Thread.Sleep(50);
            svc.EnsureRecoveryDeadline();
            var secondCap = svc.CapByRecoveryBudget(TimeSpan.FromSeconds(60));
            Assert.True(secondCap <= firstCap, "re-anchoring must not extend the recovery budget");
            Assert.False(svc.IsRecoveryBudgetExhausted());
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void RecoveryBudget_SuccessfulPlaybackStartsFreshRecoveryWindow()
    {
        var svc = new AudioService();
        try
        {
            svc.EnsureRecoveryDeadline();
            var firstWindow = svc.CapByRecoveryBudget(TimeSpan.FromSeconds(60));
            Assert.True(firstWindow > TimeSpan.Zero && firstWindow <= TimeSpan.FromSeconds(12));

            svc.MarkRecoveryPlaybackStarted(nowMs: 1_000);
            Assert.False(svc.TryCompleteRecoveryAfterStablePlayback(nowMs: 3_999));
            Assert.True(svc.CapByRecoveryBudget(TimeSpan.FromSeconds(60)) <= firstWindow,
                "an immediate repeat failure must stay in the original recovery window");

            Assert.True(svc.TryCompleteRecoveryAfterStablePlayback(nowMs: 4_000));
            Assert.Equal(TimeSpan.FromSeconds(60), svc.CapByRecoveryBudget(TimeSpan.FromSeconds(60)));

            svc.EnsureRecoveryDeadline();
            var secondWindow = svc.CapByRecoveryBudget(TimeSpan.FromSeconds(60));
            Assert.True(secondWindow > TimeSpan.FromSeconds(11),
                $"a later independent failure should receive a fresh recovery window, got {secondWindow}");
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void LoadTracks_SelectFirstFalse_LeavesCurrentTrackNull_AndPlayStartsFromPlaylist()
    {
        var svc = new AudioService();
        Track? lastNotified = new Track { Title = "sentinel" };
        using var sub = svc.TrackChanged.Subscribe(t => lastNotified = t);
        try
        {
            var a = new Track { Id = "a", SourceId = "test:a", Title = "First", FilePath = "http://example.com/a.mp3" };
            var b = new Track { Id = "b", SourceId = "test:b", Title = "Second", FilePath = "http://example.com/b.mp3" };

            svc.LoadTracks(new[] { a, b }, selectFirst: false);

            Assert.Equal(2, svc.Playlist.Count);
            Assert.Null(svc.CurrentTrack);
            Assert.Null(lastNotified);

            svc.Play();

            Assert.Same(a, svc.CurrentTrack);
            Assert.Same(a, lastNotified);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public void LoadTracks_SelectFirstFalse_PlayWithShuffle_StartsValidPlaylistTrack()
    {
        var svc = new AudioService();
        try
        {
            var tracks = new[]
            {
                new Track { Id = "a", SourceId = "test:a", Title = "First", FilePath = "http://example.com/a.mp3" },
                new Track { Id = "b", SourceId = "test:b", Title = "Second", FilePath = "http://example.com/b.mp3" },
                new Track { Id = "c", SourceId = "test:c", Title = "Third", FilePath = "http://example.com/c.mp3" }
            };

            svc.SetShuffle(true);
            svc.LoadTracks(tracks, selectFirst: false);
            Assert.Null(svc.CurrentTrack);

            svc.Play();

            Assert.NotNull(svc.CurrentTrack);
            Assert.Contains(svc.CurrentTrack, tracks);
        }
        finally
        {
            svc.Dispose();
        }
    }

    [Fact]
    public async Task Play_FromIdleState_SupersedesInFlightRadioNextCallback()
    {
        var svc = new AudioService();
        try
        {
            var a = new Track { Id = "a", SourceId = "test:a", Title = "First", FilePath = "http://example.com/a.mp3" };
            var b = new Track { Id = "b", SourceId = "test:b", Title = "Second", FilePath = "http://example.com/b.mp3" };
            var late = new Track { Id = "late", SourceId = "test:late", Title = "Late", FilePath = "http://example.com/late.mp3" };

            var callbackEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackGate = new TaskCompletionSource<Track?>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.SetRepeatMode("radio");
            svc.SetNextCallback(_ =>
            {
                callbackEntered.TrySetResult(true);
                return callbackGate.Task;
            });

            svc.LoadTracks(new[] { a, b }, selectFirst: false);
            Assert.Null(svc.CurrentTrack);

            // 待机态先触发 Next（推荐回调在途），随后用户手动点 Play
            svc.Next();
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            svc.Play();
            Assert.Same(a, svc.CurrentTrack);

            // 迟到的推荐回调完成：必须被 Play 递增的播放意图版本拦截，不得切走 a
            callbackGate.TrySetResult(late);
            await Task.Delay(150);

            Assert.Same(a, svc.CurrentTrack);
        }
        finally
        {
            svc.Dispose();
        }
    }
}
