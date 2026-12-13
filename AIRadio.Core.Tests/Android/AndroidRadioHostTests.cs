using System.Net;
using System.Text.Json;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.NativeProviders.Contracts;
using Moq;

namespace AIRadio.Core.Tests.Android;

public sealed class AndroidRadioHostTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");
    private FixedAppPaths Paths => new(_dir.FullName);
    private readonly Storage _storage = new();
    private readonly Handler _handler = new();
    private readonly HttpClient _client;

    public AndroidRadioHostTests() => _client = new HttpClient(_handler);

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private AndroidRadioHost Create(INeteaseApiClient? netease = null, IUiDispatcher? dispatcher = null, bool preload = true)
        => new(Paths, _storage, _client, netease, dispatcher, preload);

    private static async Task DisableOtherCatalogsAsync(AndroidRadioHost host)
    {
        foreach (var id in new[] { "netease", "kugou", "audius" })
            Assert.Null(await host.SetMusicSourceEnabledAsync(id, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Startup_RestoresOrderPolicyAndDisabledSources(bool preload)
    {
        using (var initial = Create())
        {
            await initial.Ready;
            Assert.Equal(new[] { "local", "opensubsonic", "netease", "kugou", "audius", "jamendo", "soundcloud" },
                initial.GetMusicSources().Select(s => s.Descriptor.Id), StringComparer.OrdinalIgnoreCase);
            await initial.MoveMusicSourceAsync("opensubsonic", -1);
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
        foreach (var source in new[] { "jamendo", "soundcloud" })
            Assert.Null(await host.SetMusicSourceEnabledAsync(source, false));
        Assert.NotNull(await host.SetMusicSourceEnabledAsync("opensubsonic", false));
        Assert.True(host.MusicBroker.IsProviderEnabled("opensubsonic"));
    }

    [Fact]
    public async Task Startup_CorruptSettingsDoNotEnableChatLearning()
    {
        await File.WriteAllTextAsync(Paths.GetAppDataPath("android-settings.json"), "{");
        using var host = Create();
        await host.Ready;
        Assert.True(host.LocalMusicEnabled);
        Assert.False(host.ListeningProfile.ChatLearningEnabled);
    }

    private async Task SaveSessionAsync(string sourceId = "netease:123", long positionMs = 35000)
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
        Assert.Equal("netease:123", host.Audio.CurrentTrack?.SourceId);
        host.Engine.Verify(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>()), Times.Never);
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.SetResult(r));
        host.Audio.SetTrackUrlResolver((t, _) =>
            Task.FromResult<TrackUrlResolution?>(new("https://music.example/fresh", t.SourceId)));
        await host.PlayAsync();
        var request = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://music.example/fresh", request.Source);
        Assert.Equal("netease", request.MusicProviderId);
        Assert.Equal(35000, request.ResumePositionMs);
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

    // 凭据在后台线程里从安全存储读出。读完之前到的点歌要等，否则已配置的音源会被当成没配置而漏搜
    [Fact]
    public async Task LocalChat_WaitsForCredentialsBeforeSearching()
    {
        await SaveJamendoClientIdAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.JamendoGate = gate;
        using var host = Create();
        await host.SetMusicSourceEnabledAsync("kugou", false);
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

    [Fact]
    public async Task Voice_DeniedPermissionNeverStartsRecorder()
    {
        using var host = Create();
        await host.Ready;
        var requests = 0;
        host.RequestMicrophoneAsync = () => { requests++; return Task.FromResult(false); };
        Assert.False((await host.StartVoiceRecordingAsync(_ => Task.CompletedTask, default)).Started);
        Assert.Equal(0, requests);
        host.VoiceTranscriptionSettings = ("https://example.org", "speech");
        Assert.False((await host.StartVoiceRecordingAsync(_ => Task.CompletedTask, default)).Started);
        Assert.Equal(1, requests);
        Mock.Get(host.VoiceRecorder).VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalChat_ReservesOnceAndDoesNotOverrideLaterSelection(bool manual)
    {
        var pending = new TaskCompletionSource<NeteaseApiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new Mock<INeteaseApiClient>();
        provider.Setup(p => p.RegisterAnonymousAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NeteaseApiResponse(HttpStatusCode.OK, """{"code":200}""", []));
        provider.Setup(p => p.SearchAsync("晚安", It.IsAny<int>(), 0, 1, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() => { searching.TrySetResult(); return pending.Task; });
        using var host = Create(provider.Object);
        await host.Ready;
        await host.SetMusicSourceEnabledAsync("kugou", false);
        await host.SetMusicSourceEnabledAsync("audius", false);
        var turn = host.SendChatAsync("《晚安》");
        await searching.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(host.IsChatBusy);
        await host.SendChatAsync("换一首");
        Assert.Single(host.GetChatMessagesSnapshot());
        if (manual) host.Audio.BeginTrackSelection();
        var before = host.Audio.TrackSelectionVersion;
        pending.SetResult(new NeteaseApiResponse(HttpStatusCode.OK,
            """{"code":200,"result":{"songs":[{"id":1,"name":"晚安","artists":[{"name":"歌手"}]}]}}""", []));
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
            Assert.Equal("netease:1", Assert.Single(sent.Hits!).Id);
            Assert.Equal(2, host.GetChatMessagesSnapshot().Count);
        }
    }

    [Fact]
    public async Task ChatLearning_OffErasesExcerptsAndSurvivesRestart()
    {
        using (var host = Create())
        {
            await host.Ready;
            Assert.False(host.ListeningProfile.ChatLearningEnabled);
            await host.SetChatLearningAsync(true);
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
        await host.UpdateSourceCredentialsAsync(CredentialSource.SoundCloud, false, id: "app-id", secret: "secret");
        var songs = await host.MusicBroker.SearchAsync("test", 10);
        Assert.Equal(new[] { "jamendo:2", "opensubsonic:1", "soundcloud:3" }, songs.Select(s => s.Id).Order());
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
            await host.UpdateSourceCredentialsAsync(CredentialSource.SoundCloud, false, id: "client-id", secret: "client-secret");
            Assert.False(host.MusicBroker.IsProviderEnabled("jamendo"));
            Assert.True(host.Audio.IsMusicProviderEnabled!("soundcloud"));
            var settings = await File.ReadAllTextAsync(Paths.GetAppDataPath("android-settings.json"));
            foreach (var value in new[] { "alice", "server.example", "test-password", "jamendo-key", "client-id", "client-secret" })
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
        await new SoundCloudProvider(_client, _storage).SaveCredentialsAsync("id", "secret");
        _storage.FailJamendo = true;
        using var host = Create();
        await host.Ready;
        Assert.False(host.SourceCredentials.OpenSubsonic.IsConfigured);
        Assert.False(host.SourceCredentials.Jamendo.IsConfigured);
        Assert.True(host.SourceCredentials.SoundCloud.IsConfigured);
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/rest/search3.view" => """{"subsonic-response":{"status":"ok","searchResult3":{"song":[{"id":"1","title":"Private test"}]}}}""",
                "/v3.0/tracks/" when request.RequestUri.Query.Contains("client_id=app-id") =>
                    """{"results":[{"id":"2","name":"Jamendo test","audio":"https://cdn.example/song.mp3"}]}""",
                "/oauth/token" => """{"access_token":"test-token","expires_in":3600}""",
                "/tracks" when request.Headers.Authorization?.Parameter == "test-token" =>
                    """[{"id":3,"title":"SoundCloud test","permalink_url":"https://soundcloud.com/demo/test"}]""",
                _ => """{"subsonic-response":{"status":"ok"}}"""
            };
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(body) });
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
