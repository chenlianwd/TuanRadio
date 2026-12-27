using System.Net;
using System.Text.Json;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

namespace AIRadio.Core.Tests.Android;

public sealed class AndroidRadioHostTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");
    private FixedAppPaths Paths => new(_dir.FullName);
    private readonly Storage _storage = new();
    private readonly Handler _handler = new();
    private readonly HttpClient _client;

    public AndroidRadioHostTests() => _client = new HttpClient(_handler);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TasteAdjustmentIsLocalAndDoesNotStartPlayback(bool configured)
    {
        using var host = Create();
        await host.Ready;
        host.IsAiConfigured = configured;
        await host.SendChatAsync("多来点老歌");
        Assert.Contains(StationTaste.Classics.Query(), host.GetChatMessagesSnapshot().Last().Content);
        await host.SendChatAsync("恢复默认推荐");
        Assert.Equal(StationTaste.Default.Reply(RadioSceneMode.Default), host.LastDjLine);
        Assert.False(host.CommandSent.Task.IsCompleted);
        Mock.Get(host.Dj).Verify(d => d.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecentMusic_AndroidHostRestoresHistoryWithoutTouchingFavorites()
    {
        var song = new OnlineTrack { Id = "audius:42", Title = "Forty two" };
        using (var host = Create())
        {
            await host.Ready;
            await host.ToggleOnlineFavoriteAsync(song);
            int generation = 0;
            host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
                .Callback<PlaybackMediaRequest>(r => generation = r.Generation);
            host.Audio.PlayTrack(song.ToTrack("https://example.invalid/track"));
            Assert.NotEqual(0, generation);
            host.Engine.Raise(e => e.Playing += null, generation);
            Assert.Single(await host.Audio.RecentMusic!.ReadAsync());
        }
        using var restored = Create();
        await restored.Ready;
        await restored.OnlineFavoritesReady;
        Assert.Equal(song.Id, Assert.Single(await restored.Audio.RecentMusic!.ReadAsync()).SourceId);
        await restored.Audio.RecentMusic.ClearAsync();
        Assert.True(restored.IsOnlineFavorite(song.Id));
        restored.Engine.Verify(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()), Times.Never);
    }

    [Fact]
    public async Task BatchRematch_PreservesOriginalAndAddsFavoriteOnlyOnce()
    {
        using var host = Create();
        await host.Ready;
        var old = new OnlineTrack { Id = "netease:old", Title = "Old" };
        await host.ToggleOnlineFavoriteAsync(old);
        var track = old.ToTrack("");
        var row = new RematchRow(track, LegacyTrackMatch.FromTrack(track)!);
        var choice = new OnlineTrack { Id = "audius:1", Title = "New" };
        var edition = new RematchEdition(row, choice, choice.ToTrack("https://example.invalid/temporary"));
        for (int i = 0; i < 2; i++)
            Assert.True(await host.SaveMatchedFavoritesAsync([edition], false, _ => false, default));
        Assert.Equal(new[] { choice.Id, old.Id }, (await AndroidOnlineFavoritesStore.LoadAsync(Paths)).Select(t => t.Id));
        await host.ToggleOnlineFavoriteAsync(old);
        Assert.False(await host.SaveMatchedFavoritesAsync([edition], false, _ => false, default));
        Assert.False(await host.SaveMatchedFavoritesAsync([edition], true, _ => false, default));
    }

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private AndroidRadioHost Create(IUiDispatcher? dispatcher = null, bool preload = true)
        => new(Paths, _storage, _client, dispatcher, preload);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingSearchesKeepSeparatePluginReportsAndBusyState(bool cancelFirst)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>(async (frame, token) =>
            {
                var request = MusicProtocol.ReadRequest(frame);
                if (request.Operation != Operation.Search || request.Value != "private-query")
                    return ExampleSource.Handle(frame);
                started.TrySetResult();
                await resume.Task.WaitAsync(token);
                return MusicProtocol.Encode(new Reply(request.Version, request.RequestId, request.Generation,
                    Operation.Search, Status.SignIn));
            });
        var plugin = await PluginMusicProvider.ConnectAsync(
            new(ExampleSource.Id, "Demo", "dev", "test", "media.example.invalid", Capability.Search),
            "dev", "test", channel.Object, default);
        using var host = new AndroidRadioHost(Paths, _storage, _client, plugins: [plugin]);
        await host.Ready;
        using var cancellation = new CancellationTokenSource();
        var first = host.SearchOpenCatalogAsync("private-query", ExampleSource.Id, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var second = await host.SearchOpenCatalogAsync("tone", ExampleSource.Id);
            Assert.Single(second.Tracks);
            Assert.Equal("ok", Assert.Single(second.Report).Status);
            Assert.True(host.IsSearching);
            if (cancelFirst)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
                Assert.False(host.HasFailure);
            }
        }
        finally { resume.TrySetResult(); }
        if (!cancelFirst)
            Assert.Equal(MusicSourceFailureKind.PluginSignIn, Assert.Single((await first).Report).FailureKind);
        Assert.False(host.IsSearching);
        Assert.DoesNotContain(host.Logs, line => line.Contains("private-query"));
    }

    [Fact]
    public async Task PluginSnapshot_UsesHostOrderingAndRestoresDisabledStateOnRestart()
    {
        static Task<PluginMusicProvider> Connect()
        {
            var channel = new Mock<IMusicChannel>();
            channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
                .Returns<byte[], CancellationToken>((request, _) => Task.FromResult(ExampleSource.Handle(request)));
            return PluginMusicProvider.ConnectAsync(
                new(ExampleSource.Id, "Demo", "dev", "test", "media.example.invalid", Capability.Search),
                "dev", "test", channel.Object, default);
        }

        using (var host = new AndroidRadioHost(Paths, _storage, _client, plugins: [await Connect()]))
        {
            await host.Ready;
            await host.MoveMusicSourceToIndexAsync(ExampleSource.Id, 0);
            Assert.Equal("Demo", host.GetMusicSources()[0].Descriptor.LocalizedName);
            var outcome = await host.SearchOpenCatalogAsync("tone", ExampleSource.Id);
            var song = Assert.Single(outcome.Tracks);
            Assert.Equal("ok", Assert.Single(outcome.Report).Status);
            Assert.Equal("plugin.example:tone", song.Id);
            Assert.Null(await host.SetMusicSourceEnabledAsync(ExampleSource.Id, false));
        }

        using var restarted = new AndroidRadioHost(Paths, _storage, _client, plugins: [await Connect()]);
        await restarted.Ready;
        Assert.Equal(ExampleSource.Id, restarted.GetMusicSources()[0].Descriptor.Id);
        Assert.False(restarted.IsMusicSourceAvailable(ExampleSource.Id));
        Assert.Empty(await restarted.MusicBroker.SearchAcrossProvidersAsync("tone", 1, ExampleSource.Id, default));
    }

    [Fact]
    public async Task PausingPodcast_PersistsLatestSeekEvenWithinWriteThrottle()
    {
        using var host = Create();
        await host.Ready;
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
            .Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        var episode = new PodcastEpisode
        {
            EpisodeKey = "pause-test", Title = "访谈", FeedUrl = "https://example.com/rss",
            AudioUrl = "https://example.com/episode.mp3"
        };
        host.Audio.PlayTrack(episode.ToTrack());
        var request = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Engine.Raise(e => e.Playing += null, request.Generation);
        host.Audio.Seek(TimeSpan.FromSeconds(40));
        Assert.Equal(40_000, (await host.Podcasts.GetEpisodeProgressAsync(episode.EpisodeKey))?.PositionMs);
        host.Audio.Seek(TimeSpan.FromSeconds(62));
        host.Engine.Raise(e => e.Paused += null, request.Generation);

        // 同一存储的读操作等在写锁后面，再用新实例验证磁盘内容，不靠 Dispose 刷盘。
        Assert.Equal(62_000, (await host.Podcasts.GetEpisodeProgressAsync(episode.EpisodeKey))?.PositionMs);
        using var reopened = new PodcastStorage(Paths);
        Assert.Equal(62_000, (await reopened.GetEpisodeProgressAsync(episode.EpisodeKey))?.PositionMs);
    }

    private static async Task DisableOtherCatalogsAsync(AndroidRadioHost host)
    {
        Assert.Null(await host.SetMusicSourceEnabledAsync("audius", false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_RestoresOrderPolicyAndDisabledSources(bool preload)
    {
        using (var initial = Create())
        {
            await initial.Ready;
            Assert.Equal(new[] { "local", "opensubsonic", "audius", "jamendo" },
                initial.GetMusicSources().Select(s => s.Descriptor.Id), StringComparer.OrdinalIgnoreCase);
            await initial.MoveMusicSourceToIndexAsync("opensubsonic", 0);
            await initial.SetMusicSourcePolicyAsync(MusicSourcePolicy.Quality);
            Assert.Null(await initial.SetMusicSourceEnabledAsync("local", false));
        }

        using var host = Create(preload: preload);
        await host.Ready;
        Assert.Equal("opensubsonic", host.GetMusicSources()[0].Descriptor.Id);
        Assert.Equal(MusicSourcePolicy.Quality, host.MusicBroker.SourcePolicy);
        Assert.False(host.LocalMusicEnabled);
        Assert.False(host.Audio.IsMusicProviderEnabled!("local"));
        await DisableOtherCatalogsAsync(host);
        Assert.Null(await host.SetMusicSourceEnabledAsync("jamendo", false));
        Assert.NotNull(await host.SetMusicSourceEnabledAsync("opensubsonic", false));
        Assert.True(host.MusicBroker.IsProviderEnabled("opensubsonic"));
    }

    [Fact]
    public async Task Startup_PreservesExistingSavedCustomOrderOverNewDefault()
    {
        await File.WriteAllTextAsync(
            Paths.GetAppDataPath("android-settings.json"),
            """{"version":2,"musicSourceOrder":["audius","local","jamendo"]}""");

        using var host = Create();
        await host.Ready;
        var ids = host.GetMusicSources().Select(s => s.Descriptor.Id).Take(3).ToArray();
        Assert.Equal(new[] { "audius", "local", "jamendo" }, ids, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Startup_CorruptSettingsKeepDefaultProfileAndLocalLibrary()
    {
        await File.WriteAllTextAsync(Paths.GetAppDataPath("android-settings.json"), "{");
        using var host = Create();
        await host.Ready;
        Assert.True(host.LocalMusicEnabled);
        Assert.True(host.ListeningProfile.ChatLearningEnabled);
    }

    [Fact]
    public async Task IsMusicSourceAvailable_HidesUnconfiguredCredentialSourcesUntilConfigured()
    {
        using var host = Create();
        await host.Ready;
        Assert.False(host.IsMusicSourceAvailable("kugou"));
        Assert.False(host.IsMusicSourceAvailable("netease"));
        Assert.True(host.IsMusicSourceAvailable("audius"));
        Assert.False(host.IsMusicSourceAvailable("opensubsonic"));
        Assert.False(host.IsMusicSourceAvailable("jamendo"));
        Assert.False(host.IsMusicSourceAvailable("soundcloud"));

        await host.UpdateSourceCredentialsAsync(CredentialSource.Jamendo, clear: false, id: "client-123");
        Assert.True(host.IsMusicSourceAvailable("jamendo"));

        await host.SetMusicSourceEnabledAsync("jamendo", false);
        Assert.False(host.IsMusicSourceAvailable("jamendo"));
    }

    [Fact]
    public async Task SettingsMigration_PreservesLegacyPaletteAndIgnoresRemovedRefreshTierField()
    {
        var path = Paths.GetAppDataPath("android-settings.json");
        await File.WriteAllTextAsync(path, """{"version":1,"visualPerformanceTier":1,"accentPalette":"amber"}""");

        using (var host = Create())
        {
            await host.Ready;
            Assert.Equal(AndroidAppSettings.CurrentVersion, host.SettingsStore.Current.Version);
            Assert.Equal("amber", host.SettingsStore.Current.AccentPalette);

            await host.UpdateAppearanceAsync(accentPalette: "blue");
        }

        using var reloaded = Create();
        await reloaded.Ready;
        Assert.Equal(AndroidAppSettings.CurrentVersion, reloaded.SettingsStore.Current.Version);
        Assert.Equal("blue", reloaded.SettingsStore.Current.AccentPalette);
    }

    [Fact]
    public async Task FreshSettings_DefaultsToAuroraBluePalette()
    {
        using var host = Create();
        await host.Ready;
        Assert.Equal("blue", host.SettingsStore.Current.AccentPalette);
    }

    private async Task SaveSessionAsync(string sourceId = "audius:123", long positionMs = 35000)
    {
        var track = new PlaybackSessionTrack(sourceId, "晚安", "歌手", "", 180000, new());
        await new PlaybackSessionStore(Paths.GetAppDataPath("playback-session.json")).SaveAsync(
            new PlaybackSessionSnapshot(PlaybackSessionSnapshot.CurrentVersion, track, positionMs, [track], 0,
                "saved", "off", false, [], 0));
    }

    private async Task SaveJamendoClientIdAsync()
    {
        using var saved = Create();
        await saved.Ready;
        await saved.UpdateSourceCredentialsAsync(CredentialSource.Jamendo, false, id: "app-id");
    }

    [Fact]
    public async Task Restore_StaysSilentUntilExplicitPlayThenOpensFreshUrl()
    {
        await SaveSessionAsync();
        using var host = Create();
        await host.Ready;
        Assert.False(host.IsRestoring);
        Assert.True(host.CanResumePlaybackSession);
        Assert.Equal("audius:123", host.Audio.CurrentTrack?.SourceId);
        host.Engine.Verify(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()), Times.Never);
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.SetResult(r));
        host.Audio.SetTrackUrlResolver((t, _) =>
            Task.FromResult<TrackUrlResolution?>(new("https://music.example/fresh", t.SourceId)));
        await host.PlayAsync();
        var request = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://music.example/fresh", request.Source);
        Assert.Equal("audius", request.MusicProviderId);
        Assert.Equal(35000, request.ResumePositionMs);
    }

    // 多首本地与在线混排的队列（含重复曲目）：重启后顺序、当前是哪一首、进度都在，而且不出声；
    // 点播放才从进度续播，下一首顺着队列走
    [Fact]
    public async Task Restore_MixedQueueKeepsOrderIndexAndPosition_AndResumesOnlyWhenAsked()
    {
        var local = new PlaybackSessionTrack("local:aaa", "本地曲", "歌手甲", "", 200000, new());
        var online = new PlaybackSessionTrack("audius:123", "在线曲", "歌手乙", "", 180000, new());
        var next = new PlaybackSessionTrack("audius:456", "下一首", "歌手丙", "", 240000, new());
        await new PlaybackSessionStore(Paths.GetAppDataPath("playback-session.json")).SaveAsync(
            new PlaybackSessionSnapshot(PlaybackSessionSnapshot.CurrentVersion, online, 42000,
                [local, online, next, local], 1, "mixed", "list", false, [], 0));
        using var host = Create();
        await host.Ready;

        var queue = host.Audio.PlaybackQueue;
        Assert.Equal(new[] { "local:aaa", "audius:123", "audius:456", "local:aaa" }, queue.Select(t => t.SourceId));
        Assert.Equal(1, host.Audio.PlaybackQueueIndex);
        Assert.Equal("audius:123", host.Audio.CurrentTrack?.SourceId);
        Assert.Equal(TimeSpan.FromSeconds(42), host.Audio.CurrentPosition);
        Assert.False(host.Audio.IsPlaying);
        host.Engine.Verify(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()), Times.Never);

        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
            .Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.SetTrackUrlResolver((t, _) =>
            Task.FromResult<TrackUrlResolution?>(new("https://music.example/" + t.SourceId, t.SourceId)));
        await host.PlayAsync();
        var request = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://music.example/audius:123", request.Source);
        Assert.Equal(42000, request.ResumePositionMs);

        host.Engine.Raise(e => e.Playing += null, request.Generation);
        var second = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
            .Callback<PlaybackMediaRequest>(r => second.TrySetResult(r));
        host.Next();
        var nextRequest = await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://music.example/audius:456", nextRequest.Source);
        Assert.Equal(2, host.Audio.PlaybackQueueIndex);
    }

    // 取流挡着开播时再点播放会被丢掉：核心库会重新取流，把在途的那次打断
    [Fact]
    public async Task PlayAsync_WhileResolveIsHoldingTheStart_IsDropped()
    {
        await SaveSessionAsync();
        using var host = Create();
        await host.Ready;
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.SetTrackUrlResolver((t, _) =>
            Task.FromResult<TrackUrlResolution?>(new("https://music.example/fresh", t.SourceId)));

        using (host.HoldPlaybackResolve())
        {
            Assert.True(host.IsPlaybackBusy);
            await host.PlayAsync();
            Assert.False(opened.Task.IsCompleted);
        }

        Assert.False(host.IsPlaybackBusy);
        await host.PlayAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // 引擎在缓冲（已经表示要播）时再点播放，核心库会重头开播，同样丢掉
    [Fact]
    public async Task PlayAsync_WhileEngineIsBuffering_IsDropped()
    {
        await SaveSessionAsync();
        using var host = Create();
        await host.Ready;
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.SetTrackUrlResolver((t, _) =>
            Task.FromResult<TrackUrlResolution?>(new("https://music.example/fresh", t.SourceId)));

        host.SetEngineBuffering(true);
        Assert.True(host.IsPlaybackBusy);
        await host.PlayAsync();
        Assert.False(opened.Task.IsCompleted);

        host.SetEngineBuffering(false);
        Assert.False(host.IsPlaybackBusy);
        await host.PlayAsync();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // 出声之前就开始的取流挡着开播；出声之后还没结束的，只是后台刷新地址，不再算忙
    [Fact]
    public async Task ResolveStartedBeforePlayback_StopsCountingOncePlaying()
    {
        await SaveSessionAsync();
        using var host = Create();
        await host.Ready;
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.SetTrackUrlResolver((t, _) =>
            Task.FromResult<TrackUrlResolution?>(new("https://music.example/fresh", t.SourceId)));
        await host.PlayAsync();
        var request = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (host.HoldPlaybackResolve())
        {
            // 还没出声：在途的取流挡着开播
            Assert.True(host.IsPlaybackBusy);

            host.Engine.Raise(e => e.Playing += null, request.Generation);
            Assert.True(host.Audio.IsPlaying);
            Assert.False(host.IsPlaybackBusy);

            // 出声之后才开始、以及出声后暂停时仍在途的，都只是后台刷新
            using (host.HoldPlaybackResolve())
                Assert.False(host.IsPlaybackBusy);
            host.Engine.Raise(e => e.Paused += null, request.Generation);
            Assert.False(host.Audio.IsPlaying);
            Assert.False(host.IsPlaybackBusy);
        }
    }

    [Fact]
    public async Task StopWhileRestoring_CancelsQueuedPlay()
    {
        await SaveSessionAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Mock<IUiDispatcher>();
        ui.Setup(x => x.InvokeAsync(It.IsAny<Action>())).Returns(async (Action a) => { await release.Task; a(); });
        ui.Setup(x => x.Post(It.IsAny<Action>())).Callback<Action>(a => a());
        using var host = Create(dispatcher: ui.Object);
        host.Audio.SetTrackUrlResolver((t, _) =>
            Task.FromResult<TrackUrlResolution?>(new("https://music.example/fresh", t.SourceId)));
        var play = host.PlayAsync();
        host.Stop();
        Assert.False(play.IsCompleted);
        release.SetResult();
        await play.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(host.Audio.PlaybackQueue);
        host.Engine.Verify(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()), Times.Never);
    }

    // 循环模式四档循环，第四下回到电台模式（这一档会清空队列，与桌面端一致）；换过的档位随会话保存
    [Fact]
    public async Task RepeatMode_CyclesFourModesAndRestartsWithSavedMode()
    {
        await SaveSessionAsync();
        using (var first = Create())
        {
            await first.Ready;
            Assert.Equal("radio", first.Audio.RepeatMode);
            first.CyclePlaybackRepeat();
            Assert.Equal("list", first.Audio.RepeatMode);
            first.CyclePlaybackRepeat();
            Assert.Equal("single", first.Audio.RepeatMode);
            await new PlaybackSessionStore(Paths.GetAppDataPath("playback-session.json"))
                .SaveAsync(first.Audio.CapturePlaybackSession());
        }

        using var second = Create();
        await second.Ready;
        Assert.Equal("single", second.Audio.RepeatMode);
        second.CyclePlaybackRepeat();
        Assert.Equal("none", second.Audio.RepeatMode);
        second.CyclePlaybackRepeat();
        Assert.Equal("radio", second.Audio.RepeatMode);
    }

    // 队列逐首移除与挪动经宿主入口落到播放服务，位置原样传下去；正在播放的那一首两项都不动
    [Fact]
    public async Task QueueEditing_GoesThroughHostAndLeavesCurrentTrackAlone()
    {
        var a = new Track { Id = "netease:a", SourceId = "netease:a", Title = "A" };
        var b = new Track { Id = "netease:b", SourceId = "netease:b", Title = "B" };
        var c = new Track { Id = "netease:c", SourceId = "netease:c", Title = "C" };
        var d = new Track { Id = "netease:d", SourceId = "netease:d", Title = "D" };
        using var host = Create();
        await host.Ready;
        host.Audio.StartPlaybackContext([a, b, c, d], startIndex: 1, contextName: "queue");

        host.RemovePlaybackQueueItem(1);
        host.MovePlaybackQueueItem(1, 0);
        Assert.Equal(new[] { "netease:a", "netease:b", "netease:c", "netease:d" }, host.Audio.PlaybackQueue.Select(track => track.SourceId));

        host.MovePlaybackQueueItem(3, 1);
        Assert.Equal(new[] { "netease:a", "netease:d", "netease:b", "netease:c" }, host.Audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(2, host.Audio.PlaybackQueueIndex);

        host.RemovePlaybackQueueItem(0);
        host.MovePlaybackQueueItem(2, 1);
        Assert.Equal(new[] { "netease:d", "netease:c", "netease:b" }, host.Audio.PlaybackQueue.Select(track => track.SourceId));
        Assert.Equal(2, host.Audio.PlaybackQueueIndex);
        Assert.Same(b, host.Audio.CurrentTrack);
    }

    // 在线收藏：再点一次取消，最近收藏的排最前；换一个宿主实例仍读得回来，
    // 解析播放地址要用的音源参数也在，展示用的本地化字段不落盘
    [Fact]
    public async Task Rematch_ExplicitPluginSearchPreservesBothFavoritesAcrossRestart()
    {
        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>((frame, _) => Task.FromResult(ExampleSource.Handle(frame)));
        var plugin = await PluginMusicProvider.ConnectAsync(
            new(ExampleSource.Id, "Demo", "dev", "test", "media.example.invalid", Capability.Search),
            "dev", "test", channel.Object, default);
        var original = new OnlineTrack { Id = "netease:old", Title = "tone", Artist = "Unknown artist" };
        original.ProviderMetadata["album_id"] = "private-old-album";
        using (var host = new AndroidRadioHost(Paths, _storage, _client, plugins: [plugin]))
        {
            await host.Ready;
            await host.ToggleOnlineFavoriteAsync(original);
            var entry = Assert.Single(host.GetOnlineFavorites());
            var match = Assert.IsType<LegacyTrackMatch>(LegacyTrackMatch.Create(entry.Id, entry.Title, entry.Artist, entry.DurationMs));
            Assert.Equal("tone", match.Query);
            var result = await host.SearchOpenCatalogAsync(match.Query, ExampleSource.Id);
            var candidate = Assert.Single(match.Rank(result.Tracks));
            Assert.Single(host.GetOnlineFavorites());
            Assert.Equal("plugin.example:tone", candidate.Id);
            Assert.DoesNotContain("album_id", candidate.ProviderMetadata.Keys);
            Assert.True(await host.ToggleOnlineFavoriteAsync(candidate));
        }
        using var restored = Create();
        await restored.OnlineFavoritesReady;
        Assert.Equal(new[] { "plugin.example:tone", "netease:old" }, restored.GetOnlineFavorites().Select(t => t.Id));
    }

    [Fact]
    public async Task OnlineFavorites_TogglePersistsNewestFirstAndReloads()
    {
        var first = new OnlineTrack
        {
            Id = "netease:1", Title = "晴天", Artist = "周杰伦", Album = "叶惠美", DurationMs = 269000, Source = "netease"
        };
        first.ProviderMetadata["album_id"] = "18905";
        var second = new OnlineTrack { Id = "kugou:abc", Title = "麻雀", Artist = "李荣浩", Source = "kugou" };
        using (var host = Create())
        {
            await host.Ready;
            Assert.False(host.IsOnlineFavorite("netease:1"));

            Assert.True(await host.ToggleOnlineFavoriteAsync(first));
            Assert.True(await host.ToggleOnlineFavoriteAsync(second));
            Assert.True(host.IsOnlineFavorite("netease:1"));
            Assert.Equal(new[] { "kugou:abc", "netease:1" }, host.GetOnlineFavorites().Select(track => track.Id));

            Assert.False(await host.ToggleOnlineFavoriteAsync(second));
            Assert.False(host.IsOnlineFavorite("kugou:abc"));
        }

        var json = await File.ReadAllTextAsync(Paths.GetAppDataPath("online-favorites.json"));
        Assert.DoesNotContain("displayArtist", json, StringComparison.OrdinalIgnoreCase);
        using var restored = Create();
        await restored.OnlineFavoritesReady;
        var reloaded = Assert.Single(restored.GetOnlineFavorites());
        Assert.Equal("netease:1", reloaded.Id);
        Assert.Equal("晴天", reloaded.Title);
        Assert.Equal("周杰伦", reloaded.Artist);
        Assert.Equal("叶惠美", reloaded.Album);
        Assert.Equal(269000, reloaded.DurationMs);
        Assert.Equal("netease", reloaded.Source);
        Assert.Equal("18905", reloaded.ProviderMetadata["album_id"]);
    }

    // 收藏文件损坏时当作没有收藏，之后照常可以收藏
    [Fact]
    public async Task OnlineFavorites_CorruptFileStartsEmpty()
    {
        await File.WriteAllTextAsync(Paths.GetAppDataPath("online-favorites.json"), "{ not json");
        using var host = Create();
        await host.OnlineFavoritesReady;
        Assert.Empty(host.GetOnlineFavorites());

        Assert.True(await host.ToggleOnlineFavoriteAsync(new OnlineTrack { Id = "netease:1", Title = "晴天" }));
        Assert.Equal("netease:1", Assert.Single(host.GetOnlineFavorites()).Id);
    }

    // 天气没选城市时按网络位置取，结果交给 DJ；设置里留有城市（旧版本选的）就带着坐标取
    [Fact]
    public async Task Weather_FollowsNetworkLocationOrTheStoredCity()
    {
        using (var host = Create())
        {
            await host.Ready;
            host.WeatherService.Setup(w => w.GetWeatherAsync(null, null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WeatherInfo(WeatherKind.Rain, 18, "当前位置"));

            await host.RefreshWeatherAsync();

            Assert.Equal(WeatherKind.Rain, host.CurrentWeather?.Kind);
            Mock.Get(host.Dj).Verify(
                dj => dj.UpdateWeatherSnapshot(It.Is<WeatherInfo>(weather => weather.Kind == WeatherKind.Rain)),
                Times.Once);
        }

        await File.WriteAllTextAsync(
            Paths.GetAppDataPath("android-settings.json"),
            """{"weatherCity":"杭州","weatherLatitude":30.27,"weatherLongitude":120.16}""");
        using (var located = Create())
        {
            await located.Ready;
            located.WeatherService.Setup(w => w.GetWeatherAsync("杭州", 30.27, 120.16, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WeatherInfo(WeatherKind.Sunny, 22, "杭州"));

            await located.RefreshWeatherAsync();

            Assert.Equal(WeatherKind.Sunny, located.CurrentWeather?.Kind);
            located.WeatherService.Verify(
                w => w.GetWeatherAsync("杭州", 30.27, 120.16, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    // 上一次刷新还没跑完时，这一次不排队、直接跳过
    [Fact]
    public async Task Weather_SkipsRefreshWhileOneIsStillRunning()
    {
        using var host = Create();
        await host.Ready;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        host.WeatherService.Setup(w => w.GetWeatherAsync(null, null, null, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref calls);
                await release.Task;
                return new WeatherInfo(WeatherKind.Rain, 18, "当前位置");
            });

        var running = host.RefreshWeatherAsync();
        Assert.False(running.IsCompleted);

        var skipped = host.RefreshWeatherAsync();
        Assert.True(skipped.IsCompletedSuccessfully);
        Assert.Equal(1, Volatile.Read(ref calls));

        release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WeatherKind.Rain, host.CurrentWeather?.Kind);
    }

    // 深浅色三态：跟随系统时按系统的深浅色显示，系统变了就换肤并通知界面；固定的一档不受系统影响。
    // 旧设置里没有这一项，按原来的深浅色显示，升级不改观感
    [Fact]
    public async Task ThemeMode_FollowsSystemOnlyWhenSelected()
    {
        using (var legacy = Create())
        {
            await legacy.Ready;
            legacy.SettingsStore.Current.ThemeMode = null;
            legacy.SettingsStore.Current.IsDarkTheme = false;
            await legacy.SettingsStore.SaveAsync();
        }
        // 系统是深色，选过浅色的旧安装仍是浅色
        using (var host = Create())
        {
            await host.Ready;
            Assert.Equal(AndroidThemeModes.Light, host.ThemeMode);
            Assert.False(host.SettingsStore.Current.IsDarkTheme);

            await host.SetThemeModeAsync(AndroidThemeModes.System);
            Assert.True(host.SettingsStore.Current.IsDarkTheme);
        }

        AndroidRadioHost.SystemIsDark = false;
        try
        {
            using var follower = Create();
            await follower.Ready;
            Assert.Equal(AndroidThemeModes.System, follower.ThemeMode);
            // 启动时按系统现在的浅色显示
            Assert.False(follower.SettingsStore.Current.IsDarkTheme);

            // 选固定深色再选回跟随系统：按系统现在的浅色显示
            await follower.SetThemeModeAsync(AndroidThemeModes.Dark);
            Assert.True(follower.SettingsStore.Current.IsDarkTheme);
            await follower.SetThemeModeAsync(AndroidThemeModes.System);
            Assert.False(follower.SettingsStore.Current.IsDarkTheme);

            var notified = 0;
            follower.SettingsUpdated += () => notified++;
            AndroidRadioHost.SystemIsDark = true;
            follower.ApplySystemDarkMode();
            Assert.True(follower.SettingsStore.Current.IsDarkTheme);
            Assert.Equal(1, notified);

            // 选固定浅色：选的这一下通知界面一次，之后系统再变也不动
            await follower.SetThemeModeAsync(AndroidThemeModes.Light);
            follower.ApplySystemDarkMode();
            Assert.False(follower.SettingsStore.Current.IsDarkTheme);
            Assert.Equal(2, notified);
        }
        finally
        {
            AndroidRadioHost.SystemIsDark = true;
        }
    }

    // 「学习我的口味」开关随设置保存：关闭期间不记录收听，DJ 与推荐拿到的是空画像；重启后仍是关闭，重开即恢复
    [Fact]
    public async Task ListeningProfile_TogglePersistsAndPausesLearning()
    {
        var track = new Track { Title = "晴天", Artist = "周杰伦" };
        using (var host = Create())
        {
            await host.Ready;
            await host.SetListeningProfileEnabledAsync(false);
            host.ListeningProfile.NotifyPlaybackStarted(track);
            Assert.Same(ListenerProfileSnapshot.Empty, host.ListeningProfile.GetSnapshot());
        }

        using var restored = Create();
        await restored.Ready;
        Assert.False(restored.ListeningProfile.Enabled);
        restored.ListeningProfile.NotifyPlaybackStarted(track);
        Assert.Same(ListenerProfileSnapshot.Empty, restored.ListeningProfile.GetSnapshot());

        await restored.SetListeningProfileEnabledAsync(true);
        Assert.Equal(0, restored.ListeningProfile.GetSnapshot().TotalEventsIngested);
        restored.ListeningProfile.NotifyPlaybackStarted(track);
        Assert.Equal(1, restored.ListeningProfile.GetSnapshot().TotalEventsIngested);
    }

    // 听众在拒绝某首歌，模型点的却正是被拒的那一首：不执行，在回复下面说明；正向点播与 DJ 换一首别的歌照常执行
    [Theory]
    [InlineData("别放晴天了", "晴天", null, false)]
    [InlineData("放一首晴天", "晴天", null, true)]
    [InlineData("别放晴天了", "稻香", null, true)]
    [InlineData("别放这首歌了", "晴天", "晴天", false)]      // 「这首」拿正在播的歌名去比
    [InlineData("别放这首歌了", "稻香", "晴天", true)]
    public async Task ModelPlayCommand_IsNotExecutedWhenListenerRefusesPlayback(
        string text, string query, string? currentTitle, bool executed)
    {
        using var host = Create();
        await host.Ready;
        host.IsAiConfigured = true;
        if (currentTitle is not null)
            host.Audio.StartPlaybackContext([new Track { Title = currentTitle, Artist = "周杰伦" }]);
        Mock.Get(host.Dj).Setup(dj => dj.GenerateChatResponseAsync(text, It.IsAny<CancellationToken>()))
            .ReturnsAsync($$"""好的，这就安排。<cmd>{"action":"play","query":"{{query}}"}</cmd>""");

        await host.SendChatAsync(text);
        await Task.Delay(150);

        Assert.Equal(executed, host.CommandSent.Task.IsCompleted);
        var notices = host.GetChatMessagesSnapshot()
            .Where(message => message.Role == MessageRole.System)
            .Select(message => message.Content)
            .ToList();
        if (executed)
            Assert.Empty(notices);
        else
            Assert.Single(notices);
    }

    [Fact]
    public async Task SendChatAsync_SyncsCurrentTrackAndHistoryToDjBeforeGeneratingReply()
    {
        using var host = Create();
        await host.Ready;
        host.IsAiConfigured = true;
        var playing = new Track { Title = "爱如潮水", Artist = "张信哲" };
        var previous = new Track { Title = "晴天", Artist = "周杰伦" };
        host.Audio.StartPlaybackContext([playing]);
        host.RecentlyPlayedForTest.Add(previous);

        var callOrder = new List<string>();
        Track? capturedNowPlaying = null;
        IReadOnlyList<Track>? capturedRecent = null;
        host.DjMock
            .Setup(dj => dj.UpdateStationContext(It.IsAny<Track?>(), It.IsAny<IReadOnlyList<Track>>()))
            .Callback<Track?, IReadOnlyList<Track>>((now, recent) =>
            {
                callOrder.Add("context");
                capturedNowPlaying = now;
                capturedRecent = recent;
            });
        host.DjMock
            .Setup(dj => dj.GenerateChatResponseAsync("讲讲正在放的这首歌", It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("chat"))
            .ReturnsAsync("这首《爱如潮水》是张信哲的经典之作。[calm]");

        await host.SendChatAsync("讲讲正在放的这首歌");

        Assert.Equal(["context", "chat"], callOrder);
        Assert.Same(playing, capturedNowPlaying);
        Assert.NotNull(capturedRecent);
        Assert.Single(capturedRecent);
        Assert.Equal("晴天", capturedRecent[0].Title);
    }

    // 凭据在后台线程里从安全存储读出。读完之前到的点歌要等，否则已配置的音源会被当成没配置而漏搜
    [Fact]
    public async Task LocalChat_WaitsForCredentialsBeforeSearching()
    {
        await SaveJamendoClientIdAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.JamendoGate = gate;
        using var host = Create();
        await host.SetMusicSourceEnabledAsync("audius", false);

        var turn = host.SendChatAsync("《Jamendo test》");
        Assert.Equal(0, _handler.Calls);
        gate.SetResult();
        await turn.WaitAsync(TimeSpan.FromSeconds(5));
        var sent = await host.CommandSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("jamendo:2", Assert.Single(sent.Hits!).Id);
    }

    // 续播同样等凭据读完：读出来之前这家音源解析不出地址，抢跑会白白丢掉这一首
    [Fact]
    public async Task Resume_WaitsForCredentialsBeforePlaying()
    {
        await SaveSessionAsync("jamendo:2", 20000);
        await SaveJamendoClientIdAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.JamendoGate = gate;
        using var host = Create();
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.SetTrackUrlResolver((t, _) => Task.FromResult<TrackUrlResolution?>(host.SourceCredentials.Jamendo.IsConfigured
            ? new("https://cdn.example/fresh", t.SourceId)
            : null));

        var play = host.PlayAsync();
        Assert.False(play.IsCompleted);
        host.Engine.Verify(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()), Times.Never);

        gate.SetResult();
        await play.WaitAsync(TimeSpan.FromSeconds(5));
        var request = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://cdn.example/fresh", request.Source);
        Assert.Equal("jamendo", request.MusicProviderId);
        Assert.Equal(20000, request.ResumePositionMs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalChat_ReservesOnceAndDoesNotOverrideLaterSelection(bool manual)
    {
        await SaveJamendoClientIdAsync();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.OnJamendoSearch = () => { searching.TrySetResult(); return pending.Task; };
        using var host = Create();
        await host.Ready;
        host.MusicBroker.MediaUriValidator = (_, _, _) => Task.FromResult(true);
        await host.SetMusicSourceEnabledAsync("audius", false);
        var turn = host.SendChatAsync("《Jamendo test》");
        await searching.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(host.IsChatBusy);
        await host.SendChatAsync("换一首");
        Assert.Single(host.GetChatMessagesSnapshot());
        if (manual) host.Audio.BeginTrackSelection();
        var before = host.Audio.TrackSelectionVersion;
        pending.SetResult();
        await turn;
        Assert.False(host.IsChatBusy);
        if (manual)
        {
            Assert.Single(host.GetChatMessagesSnapshot());
            Assert.Equal(before, host.Audio.TrackSelectionVersion);
            Assert.False(host.CommandSent.Task.IsCompleted);
        }
        else
        {
            var sent = await host.CommandSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(before + 1, sent.Version);
            Assert.Equal(host.Audio.TrackSelectionVersion, sent.Version);
            Assert.Equal("jamendo:2", Assert.Single(sent.Hits!).Id);
            Assert.Equal(2, host.GetChatMessagesSnapshot().Count);
        }
    }

    [Fact]
    public async Task ChatLearning_DefaultsOnAndOffErasesExcerptsAcrossRestart()
    {
        using (var host = Create())
        {
            await host.Ready;
            Assert.True(host.ListeningProfile.ChatLearningEnabled);
            await host.SendChatAsync("今天心情很好，想说说话。");
            await host.ListeningProfile.FlushAsync(default);
            Assert.Equal(1, await PendingCountAsync());
            await host.SetChatLearningAsync(false);
            Assert.Equal(0, await PendingCountAsync());
        }
        using var restored = Create();
        await restored.Ready;
        Assert.False(restored.ListeningProfile.ChatLearningEnabled);
        await restored.SendChatAsync("今天心情很好，想说说话。");
        await restored.ListeningProfile.FlushAsync(default);
        Assert.Equal(0, await PendingCountAsync());
    }

    private async Task<int> PendingCountAsync()
    {
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Paths.GetAppDataPath("listener-profile.json")));
        return json.RootElement.GetProperty("PendingChats").GetArrayLength();
    }

    // 听众开过的开关重启后还在：启动时要照设置打开，不能一律按默认关闭
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_KeepsChatLearningOnWhenItWasEnabled(bool preload)
    {
        using (var enabled = Create())
        {
            await enabled.Ready;
            await enabled.SetChatLearningAsync(true);
        }

        using var host = Create(preload: preload);
        await host.Ready;
        Assert.True(host.ListeningProfile.ChatLearningEnabled);
        await host.SendChatAsync("今天心情很好，想说说话。");
        await host.ListeningProfile.FlushAsync(default);
        Assert.Equal(1, await PendingCountAsync());
    }

    [Fact]
    public async Task ConfiguredSources_SearchThroughBrokerAndStopAfterClearing()
    {
        using var host = Create();
        await host.Ready;
        await DisableOtherCatalogsAsync(host);
        await host.UpdateSourceCredentialsAsync(CredentialSource.OpenSubsonic, false, "https://music.example", "user", "password");
        await host.UpdateSourceCredentialsAsync(CredentialSource.Jamendo, false, id: "app-id");
        var songs = await host.MusicBroker.SearchAsync("test", 10);
        Assert.Equal(new[] { "jamendo:2", "opensubsonic:1" }, songs.Select(s => s.Id).Order());
        var provider = host.SourceCredentials.OpenSubsonic;
        var resolved = await provider.ResolveAsync(new("opensubsonic", "1"), null, default);
        var stream = resolved.Media!.Uri;
        Assert.True(provider.IsAllowedMediaUri(stream));
        Assert.False(provider.IsAllowedMediaUri(new Uri("https://other.example/rest/stream.view")));
        Assert.False(provider.IsAllowedMediaUri(new Uri("https://music.example/other")));
        host.Audio.StartPlaybackContext([songs.Single(s => s.Id == "opensubsonic:1").ToTrack(stream.AbsoluteUri)]);
        host.Engine.Verify(e => e.OpenAndPlay(It.Is<PlaybackMediaRequest>(r =>
            r.MusicProviderId == "opensubsonic" && r.Source == stream.AbsoluteUri)), Times.Once);

        var calls = _handler.Calls;
        foreach (var source in Enum.GetValues<CredentialSource>())
            await host.UpdateSourceCredentialsAsync(source, true);
        Assert.False(provider.IsAllowedMediaUri(stream));
        Assert.Empty(await host.MusicBroker.SearchAsync("test", 10));
        Assert.Equal(calls, _handler.Calls);
    }

    [Fact]
    public async Task DisabledSearchDoesNotUseSavedCredentials()
    {
        using var host = Create();
        await host.Ready;
        await DisableOtherCatalogsAsync(host);
        await host.SetMusicSourceEnabledAsync("jamendo", false);
        var version = host.MusicSourcesVersion;
        await host.UpdateSourceCredentialsAsync(CredentialSource.Jamendo, false, id: "app-id");
        // 凭据一变，发现页靠版本号让上一次的搜索结果作废
        Assert.True(host.MusicSourcesVersion > version);
        Assert.Empty(await host.MusicBroker.SearchAsync("test", 10));
        Assert.Equal(0, _handler.Calls);
        await host.SetMusicSourceEnabledAsync("jamendo", true);
        Assert.Equal("jamendo:2", Assert.Single(await host.MusicBroker.SearchAsync("test", 10)).Id);
    }

    [Fact]
    public async Task Credentials_RestartAndClearNeverWriteSecretsToSettings()
    {
        using (var host = Create())
        {
            await host.Ready;
            await host.SetMusicSourceEnabledAsync("jamendo", false);
            await host.UpdateSourceCredentialsAsync(CredentialSource.OpenSubsonic, false, "https://server.example/music", "alice", "test-password");
            await host.UpdateSourceCredentialsAsync(CredentialSource.Jamendo, false, id: "jamendo-key");
            Assert.False(host.MusicBroker.IsProviderEnabled("jamendo"));
            Assert.True(host.Audio.IsMusicProviderEnabled!("opensubsonic"));
            var settings = await File.ReadAllTextAsync(Paths.GetAppDataPath("android-settings.json"));
            foreach (var value in new[] { "alice", "server.example", "test-password", "jamendo-key" })
                Assert.DoesNotContain(value, settings);
        }

        using (var host = Create())
        {
            await host.Ready;
            Assert.Equal("alice", host.SourceCredentials.OpenSubsonic.Username);
            foreach (var source in Enum.GetValues<CredentialSource>())
            {
                Assert.True(host.SourceCredentials.IsConfigured(source));
                await host.UpdateSourceCredentialsAsync(source, true);
                Assert.False(host.SourceCredentials.IsConfigured(source));
                Assert.False(host.Audio.IsMusicProviderEnabled!(source.ToString().ToLowerInvariant()));
            }
        }
        Assert.Empty(_storage.Data);
        using var fresh = Create();
        await fresh.Ready;
        Assert.All(Enum.GetValues<CredentialSource>(), source => Assert.False(fresh.SourceCredentials.IsConfigured(source)));
    }

    [Theory]
    [InlineData("http://music.example")]
    [InlineData("https://alice:pw@music.example")]
    [InlineData("https://music.example/?secret=123")]
    public async Task InvalidServerNeverReceivesCredentials(string server)
    {
        using var host = Create();
        await host.Ready;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            host.UpdateSourceCredentialsAsync(CredentialSource.OpenSubsonic, false, server, "alice", "password"));
        Assert.Equal(0, _handler.Calls);
        Assert.Empty(_storage.Data);
    }

    [Fact]
    public async Task FailedReplacement_PreservesWorkingServer()
    {
        using var host = Create();
        await host.Ready;
        await host.UpdateSourceCredentialsAsync(CredentialSource.OpenSubsonic, false, "https://old.example", "user", "password");
        _handler.Status = HttpStatusCode.Unauthorized;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            host.UpdateSourceCredentialsAsync(CredentialSource.OpenSubsonic, false, "https://new.example", "user", "wrong"));
        Assert.Equal("https://old.example", host.SourceCredentials.OpenSubsonic.ServerUrl);
        Assert.DoesNotContain("wrong", Assert.Single(_storage.Data).Value);
    }

    [Fact]
    public async Task CredentialLoad_IsolatesStorageFaultsAndRejectsLegacyHttp()
    {
        var legacy = new OpenSubsonicProvider(_storage, _client);
        await legacy.ConnectAsync("http://old.example", "user", "password");
        await new JamendoProvider(_client, _storage).SaveClientIdAsync("jamendo-id");
        _storage.FailJamendo = false;
        using var host = Create();
        await host.Ready;
        Assert.False(host.SourceCredentials.OpenSubsonic.IsConfigured);
        Assert.True(host.SourceCredentials.Jamendo.IsConfigured);

        _storage.FailJamendo = true;
        using var faulty = Create();
        await faulty.Ready;
        Assert.False(faulty.SourceCredentials.OpenSubsonic.IsConfigured);
        Assert.False(faulty.SourceCredentials.Jamendo.IsConfigured);
    }

    [Fact]
    public async Task PlaybackRecovery_ShowsBlockedNoticeAndClearsOnManualSelection()
    {
        using var host = Create();
        await host.Ready;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.StateUpdated += () =>
        {
            if (host.PlaybackRecoveryMessage != null) blocked.TrySetResult();
        };
        host.Audio.StartPlaybackContext([new Track { Id = "netease:a", SourceId = "netease:a", Title = "A" }]);
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LegacyMusicData.MissingMessage, host.PlaybackRecoveryMessage);
        host.Audio.StartPlaybackContext([new Track { Id = "local:b", Title = "B", FilePath = "b.wav" }]);
        Assert.Null(host.PlaybackRecoveryMessage);
    }

    [Fact]
    public async Task PlaybackRecovery_ClearsHasFailureWhenSubsequentTrackPlays()
    {
        using var host = Create();
        await host.Ready;
        host.HasFailure = true;

        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
            .Callback<PlaybackMediaRequest>(req =>
            {
                opened.TrySetResult(req);
                host.Engine.Raise(e => e.Playing += null, req.Generation);
            });

        host.Audio.PlayTrack(new Track
        {
            Id = "audius:ok-1",
            SourceId = "audius:ok-1",
            Title = "Recovered Song",
            Artist = "Tester",
            FilePath = "https://cdn.example/recovered.mp3"
        });

        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(host.HasFailure);
        Assert.True(host.Audio.IsPlaying);
        Assert.Equal(RadioState.Playing, RadioOrchestrator.DeriveRadioState(
            host.HasFailure, false, false, false, host.Audio.IsPlaying));
    }

    [Fact]
    public async Task StartOnlineTrackListContext_LoadsFullQueueContextAndPlaysSelectedIndex()
    {
        using var host = Create();
        await host.Ready;

        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()))
            .Callback<PlaybackMediaRequest>(req => opened.TrySetResult(req));

        var list = new[]
        {
            new OnlineTrack { Id = "101", Title = "Track One", Artist = "Artist A", Source = "audius" },
            new OnlineTrack { Id = "audius:202", Title = "Track Two", Artist = "Artist B", Source = "audius" },
            new OnlineTrack { Id = "303", Title = "Track Three", Artist = "Artist C", Source = "jamendo" }
        };
        var resolvedSecond = new Track
        {
            Id = "audius:202",
            SourceId = "audius:202",
            Title = "Track Two",
            Artist = "Artist B",
            FilePath = "https://music.example/202.mp3",
            ResolvedAtUtc = DateTimeOffset.UtcNow
        };

        host.StartOnlineTrackListContext(list, startIndex: 1, resolvedSecond, contextName: "Test Playlist");
        var req = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://music.example/202.mp3", req.Source);
        Assert.Equal(3, host.Audio.PlaybackQueue.Count);
        Assert.Equal(1, host.Audio.PlaybackQueueIndex);
        Assert.Equal("Track Two", host.Audio.CurrentTrack?.Title);
        Assert.Equal("audius:101", host.Audio.PlaybackQueue[0].SourceId);
        Assert.Equal(string.Empty, host.Audio.PlaybackQueue[0].FilePath);
        Assert.Equal("jamendo:303", host.Audio.PlaybackQueue[2].SourceId);
        Assert.Equal(string.Empty, host.Audio.PlaybackQueue[2].FilePath);
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal Func<Task>? OnJamendoSearch;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (request.RequestUri!.AbsolutePath == "/v3.0/tracks/" && OnJamendoSearch is { } gate)
                await gate().WaitAsync(ct);
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/rest/search3.view" => """{"subsonic-response":{"status":"ok","searchResult3":{"song":[{"id":"1","title":"Private test"}]}}}""",
                "/v3.0/tracks/" when request.RequestUri.Query.Contains("client_id=app-id") =>
                    """{"results":[{"id":"2","name":"Jamendo test","artist_name":"Creator","audio":"https://cdn.example/song.mp3","shareurl":"https://www.jamendo.com/track/2/test","license_ccurl":"https://creativecommons.org/licenses/by/3.0/"}]}""",
                _ => """{"subsonic-response":{"status":"ok"}}"""
            };
            return new HttpResponseMessage(Status) { Content = new StringContent(body) };
        }
    }

    private sealed class Storage : ISecureStorage
    {
        internal readonly Dictionary<string, string> Data = [];
        internal bool FailJamendo;
        // 置位后 Jamendo 那一项的读取停在这里，用来模拟安全存储还没读完
        internal TaskCompletionSource? JamendoGate;
        public async Task<string?> GetApiKeyAsync(string service)
        {
            if (!service.Contains("jamendo", StringComparison.Ordinal))
                return Data.GetValueOrDefault(service);
            if (FailJamendo)
                throw new IOException();
            if (JamendoGate is { } gate)
                await gate.Task;
            return Data.GetValueOrDefault(service);
        }
        public Task SaveApiKeyAsync(string service, string value)
        {
            Data[service] = value;
            return Task.CompletedTask;
        }
        public void DeleteApiKey(string service) => Data.Remove(service);
    }
}
