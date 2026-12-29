using System.Net;
using System.Reactive.Linq;
using Moq;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;
using TuanRadio.Plugins.Example;

namespace AIRadio.Core.Tests.Plugins;

public class MusicPluginTests
{
    private static readonly PluginBinding Binding = new(ExampleSource.Id, "Probe", "publisher", "package",
        "media.example.invalid", Capability.Search | Capability.Resolve);

    private sealed class Channel : IMusicChannel
    {
        private readonly ExampleSource _source = new();
        public List<Request> Requests { get; } = [];
        public Func<Reply, Reply> Change { get; set; } = reply => reply;
        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken cancellationToken)
        {
            var request = MusicProtocol.ReadRequest(data);
            Requests.Add(request);
            var reply = MusicProtocol.ReadReply(_source.Exchange(data), request);
            return Task.FromResult(MusicProtocol.Encode(Change(reply)));
        }
    }

    private sealed class DelayedSearchChannel : IMusicChannel
    {
        private readonly ExampleSource _source = new();
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<byte[]>? Pending { get; private set; }

        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken cancellationToken)
        {
            if (MusicProtocol.ReadRequest(data).Operation != Operation.Search || Pending != null)
                return Task.FromResult(_source.Exchange(data));
            // 模拟不响应取消、仍会在新请求完成后回包的慢插件。
            return Pending = LateReplyAsync(data);
        }

        private async Task<byte[]> LateReplyAsync(byte[] data)
        {
            await Release.Task;
            return _source.Exchange(data);
        }
    }

    [Fact]
    public async Task SlowPluginDoesNotBlockNextSearchAfterCancellation()
    {
        var channel = new DelayedSearchChannel();
        var plugin = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default);
        using var cancellation = new CancellationTokenSource();
        var first = plugin.SearchAsync("old", 1, cancellation.Token);
        try
        {
            Assert.NotNull(channel.Pending);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Single(await plugin.SearchAsync("tone", 1, default).WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            channel.Release.TrySetResult();
        }
        await channel.Pending;
        Assert.True(first.IsCanceled);
    }

    private sealed class MockMedia(Action? onRead = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(Binding.MediaHost, request.RequestUri!.Host);
            onRead?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class Other(bool slow) : IMusicProvider
    {
        public MusicProviderDescriptor Descriptor { get; } = new(slow ? "slow" : "fast",
            slow ? "Slow" : "Fast", IsSlowSource: slow);
        public int Calls;
        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new List<OnlineTrack>());
        }
        public Task<MediaResolutionResult> ResolveAsync(ProviderTrackRef track,
            IReadOnlyDictionary<string, string>? metadata, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(MediaResolutionResult.Failed(Descriptor.Id, PlaybackFailureKind.NotFound));
        }
    }

    private static Task<PluginMusicProvider> Connect(Channel channel) =>
        PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default);

    private static OnlineTrack Track() => new() { Id = "plugin.example:tone", Title = "Test Tone" };

    private static Task<PluginMusicProvider> Library(Channel channel) =>
        PluginMusicProvider.ConnectAsync(Binding with
        {
            Allowed = Binding.Allowed | Capability.Account | Capability.Playlists,
            LoginHost = "login.example.invalid"
        }, "publisher", "package", channel, default);

    [Fact]
    public async Task ExplicitPluginSearchAllowsTheAdvertisedRequestTimeout()
    {
        var channel = new Channel();
        var plugin = await Connect(channel);
        var broker = new MusicSourceBroker(plugin);
        Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, ExampleSource.Id, default));
        var search = Assert.Single(channel.Requests, r => r.Operation == Operation.Search);
        Assert.Equal(TimeSpan.FromMilliseconds(search.TimeoutMs), plugin.Descriptor.SearchBudget);
    }

    [Theory]
    [InlineData(Status.SignIn, MusicSourceFailureKind.PluginSignIn)]
    [InlineData(Status.Region, MusicSourceFailureKind.PluginRegion)]
    [InlineData(Status.Verification, MusicSourceFailureKind.PluginVerification)]
    [InlineData(Status.Unavailable, MusicSourceFailureKind.Unknown)]
    [InlineData(Status.Missing, MusicSourceFailureKind.None)]
    [InlineData(Status.Ok, MusicSourceFailureKind.None)]
    public async Task PluginSearchReportsBusinessFailuresSeparatelyFromEmptyPages(Status status, MusicSourceFailureKind kind)
    {
        var channel = new Channel();
        var broker = new MusicSourceBroker(await Connect(channel));
        channel.Change = reply => reply with { Status = status, Songs = [], Provider = "untrusted-text" };
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Assert.Empty(await broker.SearchAcrossProvidersAsync("tone", 1, ExampleSource.Id, default));
            var report = Assert.Single(broker.LastSearchReport);
            Assert.Equal(kind == MusicSourceFailureKind.None ? "ok" : "failed", report.Status);
            Assert.Equal(kind, report.FailureKind);
            Assert.Equal(status == Status.Unavailable, report.CanRetry);
            var text = SourceStatusText.Format(report);
            Assert.DoesNotContain("untrusted-text", text);
            Assert.Equal(text, SourceStatusText.Format(report, hasCaptchaEntry: false));
        }
        // Business replies must not trip the transport circuit breaker.
        channel.Change = reply => reply;
        Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, ExampleSource.Id, default));
    }

    [Theory]
    [InlineData(Status.Ok, false)]
    [InlineData(Status.Subscription, false)]
    [InlineData(Status.SignIn, false)]
    [InlineData(Status.Subscription, true)]
    public async Task PrimaryPluginOnlySearchesAlternativesAfterResolutionFails(Status status, bool recent)
    {
        var channel = new Channel
        {
            Change = reply => reply.Operation switch
            {
                Operation.Search => reply with { Songs = [new("tone", "Morning Lights", "Singer", "Album", 180000)] },
                Operation.Resolve => reply with { Status = status },
                _ => reply
            }
        };
        var plugin = await PluginMusicProvider.ConnectAsync(Binding with { AllowDj = true },
            "publisher", "package", channel, default);
        var other = new Mock<IMusicProvider>();
        other.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("other", "Other"));
        other.Setup(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new OnlineTrack { Id = "other:1", Title = "Morning Lights", Artist = "Singer" }]);
        other.Setup(p => p.ResolveAsync(It.IsAny<ProviderTrackRef>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(MediaResolutionResult.Playable(new ResolvedMedia(new ProviderTrackRef("other", "1"),
                new Uri("https://example.com/stream.mp3"))));
        using var client = new HttpClient(new MockMedia());
        var broker = new MusicSourceBroker(plugin, other.Object)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true),
            RedirectGuard = new PlaybackRedirectGuard(client)
        };
        var dir = Directory.CreateTempSubdirectory();
        RadioProgram program;
        try
        {
            var history = new RecentMusicHistory(new FixedAppPaths(dir.FullName));
            if (recent)
                history.Record(new Track { SourceId = "jamendo:1", Title = "Morning Lights", Artist = "Singer" });
            var service = new RecommendationService(Mock.Of<ILLMService>(), broker) { LocalHistory = history };
            var request = new RecommendationRequest { SkipLlm = true };
            program = recent
                ? await service.CreateProgramAsync(request)
                : await service.CreateOpeningProgramAsync(request, default);
        }
        finally { dir.Delete(true); }
        var track = Assert.Single(program.Tracks);
        Assert.True(track.IsPlayable);
        Assert.Equal(status == Status.Ok ? ExampleSource.Id + ":tone" : "other:1", track.Track.SourceId);
        Assert.Single(channel.Requests, r => r.Operation == Operation.Resolve);
        other.Verify(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            status == Status.Ok ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task AutomaticSearchRequiresBothGrantsAndInvalidatesEarlierResults()
    {
        var channel = new Channel();
        using var client = new HttpClient(new MockMedia());
        var plugin = await PluginMusicProvider.ConnectAsync(Binding with { AllowDj = true },
            "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true),
            RedirectGuard = new PlaybackRedirectGuard(client)
        };
        Assert.True(broker.HasReadySource);
        Assert.Single((await broker.SearchForDjAcrossProvidersAsync("tone", 2, default)).Tracks);
        Assert.Single(await broker.SearchDjRequestAsync("tone", 2, default));
        var result = Assert.Single(await broker.SearchAsync("tone", 2, MusicSearchIntent.Automatic, default));
        // Primary plugin DJ searches must not waste one-shot resolve grants during search probing.
        Assert.DoesNotContain(channel.Requests, r => r.Operation == Operation.Resolve);
        var resolved = Assert.IsType<ResolveTrackResult>(await broker.ResolveTrackAsync(result, false, default));
        Assert.Equal(1, channel.Requests.Count(r => r.Operation == Operation.Resolve));
        Assert.NotNull(resolved.Grant);
        channel.Change = reply => reply.Operation == Operation.Search
            ? reply with { Songs = [new("tone", "Morning Lights", "Singer", "Album", 180000)] }
            : reply;
        var recommendations = new RecommendationService(Mock.Of<ILLMService>(), broker);
        var program = await recommendations.CreateOpeningProgramAsync(new RecommendationRequest(), default);
        var planned = Assert.Single(program.Tracks);
        Assert.Equal(ExampleSource.Id + ":tone", planned.Track.SourceId);
        Assert.True(planned.IsPlayable);
        broker.ConfigureProviders([], [ExampleSource.Id]);
        Assert.False(planned.IsPlayable);
        Assert.False(broker.HasReadySource);
        broker.ConfigureProviders([], []);
        Assert.False(planned.IsPlayable);
        var before = channel.Requests.Count;
        Assert.Null(await broker.ResolveTrackAsync(result, true, default));
        Assert.Equal(before, channel.Requests.Count);
        plugin.Revoke();
        Assert.Empty(await broker.SearchAsync("tone", 1, MusicSearchIntent.Automatic, default));
        Assert.Equal(before, channel.Requests.Count);
    }

    [Theory]
    [InlineData("offline.invalid", Capability.Search | Capability.Resolve)]
    [InlineData("media.example.invalid", Capability.Search)]
    [InlineData("media.example.invalid", Capability.Resolve)]
    public async Task DjConsentDoesNotOverrideOfflineOrPartialGrants(string host, Capability allowed)
    {
        var channel = new Channel();
        var provider = await PluginMusicProvider.ConnectAsync(
            Binding with { MediaHost = host, Allowed = allowed, AllowDj = true }, "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(provider);
        Assert.False(broker.HasReadySource);
        Assert.Empty(await broker.SearchAsync("tone", 2, MusicSearchIntent.Automatic, default));
        Assert.Empty((await broker.SearchForDjAcrossProvidersAsync("tone", 2, default)).Tracks);
        Assert.Empty((await broker.SearchForRematchAsync("tone", 2, null, default)).Tracks);
        Assert.NotNull((await broker.SearchForRematchAsync("tone", 2, ExampleSource.Id, default)).PrimaryIssue);
        Assert.Equal(Operation.Hello, Assert.Single(channel.Requests).Operation);
    }

    [Fact]
    public async Task DjSearchDoesNotForwardGeneratedKeywordsToPlugins()
    {
        var channel = new Channel();
        var broker = new MusicSourceBroker(await Connect(channel));
        Assert.Empty(await broker.SearchAsync("generated", 3, MusicSearchIntent.Automatic, default));
        Assert.Empty(await broker.SearchDjRequestAsync("generated", 3, default));
        var outcome = await broker.SearchForDjAcrossProvidersAsync("generated", 3, default);
        Assert.Empty(outcome.Tracks);
        Assert.Empty(outcome.Report);
        Assert.DoesNotContain(channel.Requests, request => request.Operation == Operation.Search);
        Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, null, default));
    }

    [Fact]
    public async Task SearchWithoutPermissionSkipsPluginAndHidesTransportErrorsAfterReconnection()
    {
        var channel = new Channel { Change = reply => reply with { Capabilities = Capability.Account } };
        var broker = new MusicSourceBroker(await Connect(channel));
        Assert.Empty(await broker.SearchAcrossProvidersAsync("tone", 1, ExampleSource.Id, default));
        Assert.Equal("disabled", Assert.Single(broker.LastSearchReport).Status);
        Assert.DoesNotContain(channel.Requests, request => request.Operation == Operation.Search);

        channel.Change = reply => reply;
        broker.ReplacePlugins([await Connect(channel)]);
        channel.Change = _ => throw new IOException("private-payload");
        Assert.Empty(await broker.SearchAcrossProvidersAsync("tone", 1, ExampleSource.Id, default));
        var report = Assert.Single(broker.LastSearchReport);
        Assert.Equal("failed", report.Status);
        Assert.DoesNotContain("private-payload", report.Error);
    }

    [Fact]
    public async Task BatchTargetOnlySendsSongAndArtistToChosenPluginAndLocksOnFirstResult()
    {
        var channel = new Channel();
        var plugin = await Connect(channel);
        var other = new Mock<IMusicProvider>(MockBehavior.Strict);
        other.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("other", "Other"));
        var broker = new MusicSourceBroker(other.Object, plugin);
        var old = new OnlineTrack { Id = "netease:private", Title = "tone", Artist = "TuanRadio" }.ToTrack("");
        using var batch = new BatchRematch([old], broker, null, "", (_, _) => Task.FromResult(true));
        Assert.Equal(ExampleSource.Id, Assert.Single(batch.PluginTargets).Id);
        Assert.False(batch.ChooseTarget("plugin.missing"));
        Assert.True(batch.ChooseTarget(ExampleSource.Id.ToUpperInvariant()));
        Assert.Single(channel.Requests);
        await batch.SearchAsync();
        Assert.Equal("tone TuanRadio", Assert.Single(channel.Requests, r => r.Operation == Operation.Search).Value);
        other.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(batch.ChooseTarget(null));
        Assert.Equal("netease:private", old.SourceId);
        Assert.Null(Assert.Single(batch.Rows).Selected);
        plugin.InvalidateSession();
        Assert.True(batch.Closed);
    }

    [Fact]
    public async Task BatchRematchOriginFilterSeparatesLegacyPlatformsAndLocksAfterSearch()
    {
        var channel = new Channel();
        var plugin = await Connect(channel);
        var broker = new MusicSourceBroker(plugin);
        var netease = new OnlineTrack { Id = "netease:legacy-1", Title = "tone", Artist = "TuanRadio" }.ToTrack("");
        var kugou = new OnlineTrack { Id = "kugou:legacy-2", Title = "Song", Artist = "Singer" }.ToTrack("");
        using var batch = new BatchRematch([netease, kugou], broker, ExampleSource.Id, "", (_, _) => Task.FromResult(true));
        Assert.Equal(2, batch.OriginFilters.Count);
        Assert.Equal(2, batch.TotalCount);
        Assert.Equal(2, batch.Rows.Count);
        Assert.False(batch.ChooseOrigin("unknown"));
        Assert.True(batch.ChooseOrigin("NETEASE"));
        Assert.Equal("netease:legacy-1", Assert.Single(batch.Rows).Original.SourceId);
        await batch.SearchAsync();
        Assert.False(batch.ChooseOrigin(null));
        Assert.Single(channel.Requests, r => r.Operation == Operation.Search);
    }

    [Fact]
    public async Task BatchRematchClosesOnRelevantPluginAccountChange()
    {
        var plugin = await Connect(new Channel());
        var broker = new MusicSourceBroker(plugin);
        var old = new OnlineTrack { Id = "kugou:old", Title = "tone" }.ToTrack("");
        BatchRematch Create(string? source) => new([old], broker, source, "", (_, _) => Task.FromResult(true));
        using var all = Create(null);
        using var selected = Create(ExampleSource.Id);
        using var other = Create("local");
        await selected.SearchAsync();
        var row = Assert.Single(selected.Rows);
        Assert.NotEmpty(row.Candidates);
        row.Selected = row.Candidates[0];
        plugin.InvalidateSession();
        Assert.True(selected.Closed);
        Assert.True(all.Closed);
        Assert.False(other.Closed);
        await selected.SaveAsync();
        Assert.False(row.Saved);
    }

    [Fact]
    public async Task AggregateSearchDropsCompletedPluginResultsAfterAccountChange()
    {
        var plugin = await Connect(new Channel());
        Assert.False(new MusicSourceBroker(plugin).HasReadySource);
        var other = new Mock<IMusicProvider>();
        other.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("other", "Other"));
        var pending = new TaskCompletionSource<List<OnlineTrack>>(TaskCreationOptions.RunContinuationsAsynchronously);
        other.Setup(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var broker = new MusicSourceBroker(plugin, other.Object);
        var results = broker.SearchAcrossProvidersAsync("tone", 5, null, default);
        Assert.False(results.IsCompleted);
        plugin.InvalidateSession();
        pending.SetResult([new OnlineTrack { Id = "other:1", Title = "Tone" }]);
        Assert.Equal("other:1", Assert.Single(await results).Id);
    }

    [Fact]
    public async Task LibraryExpiryRevokesOldPagesButTemporaryErrorsPreserveTheSession()
    {
        var channel = new Channel();
        var plugin = await Library(channel);
        var begin = await plugin.AccountAsync(Operation.BeginLogin, default);
        await plugin.AccountAsync(Operation.PollLogin, default, begin.Challenge);
        var generation = plugin.Generation;
        foreach (var reason in new[] { Status.Verification, Status.Region, Status.Missing, Status.Unavailable, Status.SignIn })
        {
            channel.Change = reply => reply with { Status = reason };
            var error = await Assert.ThrowsAsync<PluginLibraryException>(() =>
                plugin.PlaylistsAsync(null, generation, default));
            Assert.Equal(reason, error.Reason);
            Assert.Equal(reason == Status.SignIn, generation != plugin.Generation);
        }
        var calls = channel.Requests.Count;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.TracksAsync("demo", "next", generation, default));
        Assert.Equal(calls, channel.Requests.Count);
    }

    [Fact]
    public async Task LibraryPagesAndPlaybackAreBoundToOneAccount()
    {
        var channel = new Channel();
        var plugin = await Library(channel);
        var broker = new MusicSourceBroker(plugin);
        var events = new List<string>();
        broker.SessionInvalidated += events.Add;
        var begin = await plugin.AccountAsync(Operation.BeginLogin, default);
        Assert.Equal(LoginState.Waiting, begin.State);
        var signed = await plugin.AccountAsync(Operation.PollLogin, default, begin.Challenge);
        Assert.Equal(LoginState.SignedIn, signed.State);
        var generation = plugin.Generation;
        var lists = await plugin.PlaylistsAsync(null, generation, default);
        var page = await plugin.TracksAsync(Assert.Single(lists.Items).Id, "next", generation, default);
        Assert.Equal("next", channel.Requests.Last().Cursor);
        Assert.Equal(Track().Id, Assert.Single(page.Items).Id);
        channel.Change = r => r with { NextCursor = "next" };
        await Assert.ThrowsAsync<InvalidDataException>(() => plugin.PlaylistsAsync("next", generation, default));
        channel.Change = r => r;
        await plugin.AccountAsync(Operation.SignOut, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.TracksAsync("demo", null, generation, default));
        Assert.Equal(Operation.SignOut, channel.Requests.Last().Operation);
        Assert.Equal(new[] { ExampleSource.Id, ExampleSource.Id }, events);
    }

    [Theory]
    [InlineData("http://login.example.invalid/a")]
    [InlineData("https://login.example.invalid.evil.invalid/a")]
    [InlineData("https://x@login.example.invalid/a")]
    [InlineData("https://login.example.invalid:444/a")]
    public async Task LoginRejectsUntrustedQrAndUnrequestedCapabilities(string url)
    {
        var channel = new Channel();
        var searchOnly = await Connect(channel);
        await Assert.ThrowsAsync<InvalidOperationException>(() => searchOnly.AccountAsync(Operation.Account, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => searchOnly.PlaylistsAsync(null, 1, default));
        Assert.Single(channel.Requests);
        var plugin = await Library(channel);
        channel.Change = r => r with { Account = r.Account! with { QrUrl = url } };
        await Assert.ThrowsAsync<InvalidDataException>(() => plugin.AccountAsync(Operation.BeginLogin, default));
    }

    [Fact]
    public async Task EmptyAndDualSnapshotsRouteIndependentlyAndDisableRevokesOnlyOneSource()
    {
        Assert.Empty(new MusicSourceBroker().Plugins);
        var first = await Connect(new Channel());
        var channel = new Channel { Change = r => r with { Provider = "plugin.two" } };
        var second = await PluginMusicProvider.ConnectAsync(Binding with
            { ProviderId = "plugin.two", DisplayName = "Second" }, "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(first, second);
        Assert.Equal(2, broker.Plugins.Count);
        Assert.Equal("Second", second.Descriptor.LocalizedName);
        var other = Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, "plugin.two", default));
        Assert.Equal("plugin.two:tone", other.Id);
        var generation = second.Generation;
        var events = new List<string>();
        broker.SessionInvalidated += events.Add;
        broker.ConfigureProviders([], ["PLUGIN.EXAMPLE"]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.SearchAsync("tone", 1, default));
        Assert.Equal(ExampleSource.Id, Assert.Single(events));
        Assert.Equal(generation, second.Generation);
        Assert.Equal(other.Id, Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, null, default)).Id);
        broker.ConfigureProviders([], []);
        Assert.Single(await first.SearchAsync("tone", 1, default));
        Assert.Equal(AudioService.EarlyEndRecoveryAction.Advance,
            AudioService.GetRecoveryActionForTrack(Track().ToTrack(""), 0));
    }

    [Fact]
    public async Task SessionCancellationDoesNotTripTheCircuitForTheNextAccount()
    {
        var channel = new Channel();
        var plugin = await Connect(channel);
        var broker = new MusicSourceBroker(plugin);
        channel.Change = reply => { plugin.InvalidateSession(); return reply; };
        Assert.Empty(await broker.SearchAcrossProvidersAsync("tone", 1, null, default));
        Assert.Null(await broker.ResolveTrackAsync(Track(), false, default));
        var health = Assert.Single(broker.GetHealthSnapshots());
        Assert.Equal(Binding.DisplayName, health.SourceName);
        Assert.Equal(0, health.ConsecutiveTransportFailures);
        channel.Change = reply => reply;
        Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, null, default));
    }

    [Fact]
    public async Task RevocationDuringLibraryReadRejectsStaleResult()
    {
        var channel = new Channel();
        var plugin = await Library(channel);
        var begin = await plugin.AccountAsync(Operation.BeginLogin, default);
        await plugin.AccountAsync(Operation.PollLogin, default, begin.Challenge);
        channel.Change = reply => { plugin.InvalidateSession(); return reply; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.PlaylistsAsync(null, plugin.Generation, default));
    }

    [Fact]
    public async Task QueuePreflightDoesNotAskForAPluginGrant()
    {
        var channel = new Channel();
        var broker = new MusicSourceBroker(await Connect(channel));
        var current = new Track { Id = "current" };
        var queued = Track().ToTrack("");
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.CurrentTrack).Returns(current);
        audio.SetupGet(a => a.PlaybackQueue).Returns(new[] { current, queued });
        audio.SetupGet(a => a.StateChanged).Returns(Observable.Never<PlaybackState>());
        using var preflight = new PlaybackPreflightService(audio.Object, broker);
        await preflight.RunAsync();
        Assert.Equal(Operation.Hello, Assert.Single(channel.Requests).Operation);
    }

    [Fact]
    public async Task ExplicitSearchReachesEngineOnceWithBoundGrant()
    {
        var channel = new Channel();
        using var client = new HttpClient(new MockMedia());
        var broker = new MusicSourceBroker(await Connect(channel))
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true),
            RedirectGuard = new PlaybackRedirectGuard(client)
        };
        var input = Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, ExampleSource.Id, default));
        var resolved = await broker.ResolveTrackAsync(input, false, default);
        var track = input.ToTrack(Assert.IsType<ResolveTrackResult>(resolved));
        track.PlaybackHeaders = new PlaybackHeaders(Cookie: "unrelated");
        var engine = new Mock<IPlaybackEngine>();
        using var audio = new AudioService(engine.Object, Mock.Of<ITtsOutput>());
        audio.PlayTrack(track);
        engine.Verify(e => e.OpenAndPlay(It.Is<PlaybackMediaRequest>(r =>
            r.Source == "https://media.example.invalid/tone.wav" && r.MusicProviderId == ExampleSource.Id &&
            r.Headers == null && r.PluginOrigin != null)),
            Times.Once);
        Assert.False(track.PluginGrant!.ValidFor(track.SourceId, track.FilePath));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task OfflineAuthorizationNeverReachesNetworkOrCreatesPlayableMedia()
    {
        var channel = new Channel();
        var plugin = await PluginMusicProvider.ConnectAsync(Binding with { MediaHost = "offline.invalid" },
            "publisher", "package", channel, default);
        var networkCalls = 0;
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => { networkCalls++; return Task.FromResult(false); }
        };
        var valid = "https://offline.invalid/grant/" + Guid.NewGuid().ToString("N");
        foreach (var (url, seconds, expected) in new[]
        {
            (valid, 60, PlaybackFailureKind.OfflineAuthorized),
            (valid, 1800, PlaybackFailureKind.TransportRejected),
            (valid, -1, PlaybackFailureKind.TransportRejected),
            (valid + "?extra", 60, PlaybackFailureKind.TransportRejected),
            ("https://offline.invalid/other", 60, PlaybackFailureKind.TransportRejected)
        })
        {
            channel.Change = r => r with { MediaUrl = url, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds) };
            var outcome = await broker.ResolveTrackDetailedAsync(Track(), false, default);
            Assert.Null(outcome.Track);
            Assert.Equal(expected, outcome.Failure);
        }
        Assert.Equal(0, networkCalls);
    }

    [Fact]
    public async Task PlaybackSignInRevokesGrantsAndOldPagesWhileMembershipDenialPreservesThem()
    {
        var channel = new Channel();
        var plugin = await Library(channel);
        var prompt = await plugin.AccountAsync(Operation.BeginLogin, default);
        await plugin.AccountAsync(Operation.PollLogin, default, prompt.Challenge);
        var generation = plugin.Generation;
        var track = new ProviderTrackRef(ExampleSource.Id, "tone");
        var media = (await plugin.ResolveAsync(track, null, default)).Media!;
        var grant = media.Grant!;
        Assert.True(grant.TryConsume(track.ToSourceId(), media.RawUrl));
        channel.Change = r => r with { Status = Status.Subscription };
        Assert.Equal(PlaybackFailureKind.SubscriptionRequired, (await plugin.ResolveAsync(track, null, default)).Failure);
        Assert.True(grant.AllowsRequest(media.Uri));
        Assert.Equal(generation, plugin.Generation);
        channel.Change = r => r with { Status = Status.SignIn };
        Assert.Equal(PlaybackFailureKind.AuthRequired, (await plugin.ResolveAsync(track, null, default)).Failure);
        Assert.False(grant.AllowsRequest(media.Uri));
        Assert.NotEqual(generation, plugin.Generation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.TracksAsync("demo", "next", generation, default));
        Assert.Equal(Operation.Resolve, channel.Requests.Last().Operation);
    }

    [Fact]
    public async Task PlaybackGrantMatchesExactTrackAndExpiresEvenWhileQueued()
    {
        var clock = new Clock();
        var channel = new Channel();
        var plugin = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default, clock);
        using var client = new HttpClient(new MockMedia());
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true),
            RedirectGuard = new PlaybackRedirectGuard(client)
        };
        var input = Track();
        var expiry = clock.Now.AddSeconds(90);
        channel.Change = r => r with { ExpiresAt = expiry };
        var first = await broker.ResolveTrackAsync(input, false, default);
        Assert.Equal(expiry, first!.ExpiresAt);
        var queued = input.ToTrack(first);
        var grant = Assert.IsType<PluginGrant>(queued.PluginGrant);
        var hop = new Uri("https://media.example.invalid/next");
        Assert.False(grant.AllowsRequest(hop));
        Assert.False(grant.TryConsume("plugin.example:other", queued.FilePath));
        Assert.False(grant.TryConsume(queued.SourceId, queued.FilePath + "?changed"));
        Assert.True(grant.TryConsume(queued.SourceId, queued.FilePath));
        Assert.True(grant.AllowsRequest(hop));
        Assert.False(grant.AllowsRequest(new Uri("https://elsewhere.invalid/next")));
        Assert.False(grant.AllowsRequest(new Uri("http://media.example.invalid/next")));
        Assert.False(grant.TryConsume(queued.SourceId, queued.FilePath));
        var second = await broker.ResolveTrackAsync(input, false, default);
        clock.Now = expiry.AddSeconds(1);
        Assert.False(grant.AllowsRequest(hop));
        Assert.False(second!.Grant!.TryConsume(queued.SourceId, queued.FilePath));
        Assert.Null(await broker.ResolveTrackAsync(input, false, default));
        Assert.Equal(3, channel.Requests.Count(r => r.Operation == Operation.Resolve));
    }

    [Fact]
    public async Task BindingIsCheckedBeforeAnyMessage()
    {
        var channel = new Channel();
        foreach (var (owner, package) in new[] { ("other", "package"), ("publisher", "other") })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PluginMusicProvider.ConnectAsync(Binding, owner, package, channel, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            PluginMusicProvider.ConnectAsync(Binding with { ProviderId = "netease" },
                "publisher", "package", channel, default));
        Assert.Empty(channel.Requests);
    }

    [Fact]
    public async Task HandshakeRejectsBadIdentityVersionAndCorrelation()
    {
        foreach (var change in new Func<Reply, Reply>[]
        {
            r => r with { Version = 2 }, r => r with { Provider = "local" },
            r => r with { Generation = 0 }, r => r with { RequestId = Guid.Empty },
            r => r with { Operation = Operation.Resolve }, r => r with { Status = (Status)777 }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => Connect(new Channel { Change = change }));
        var plugin = await Connect(new Channel());
        Assert.Throws<ArgumentException>(() => new MusicSourceBroker(plugin, plugin));
    }

    [Fact]
    public async Task ExplicitSearchOnlyAndCapabilityIntersection()
    {
        var channel = new Channel();
        var plugin = await PluginMusicProvider.ConnectAsync(Binding with { Allowed = Capability.Search },
            "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(plugin);
        await broker.DiagnoseAsync(default);
        await broker.SearchAsync("tone", 1, MusicSearchIntent.Automatic, default);
        await broker.GetPlayUrlAsync("tone", default);
        await broker.ResolveAlternativeTrackAsync(new OnlineTrack { Id = "other:1", Title = "tone" }, default);
        Assert.Single(channel.Requests);
        var track = Assert.Single(await broker.SearchAcrossProvidersAsync("tone", 1, null, default));
        Assert.Equal(Track().Id, track.Id);
        Assert.Null(await broker.ResolveTrackAsync(track, false, default));
        Assert.Equal(2, channel.Requests.Count);
        channel.Change = r => r with { Songs = [new Song("local:fake", "title", "", "", 1000)] };
        await Assert.ThrowsAsync<InvalidDataException>(() => plugin.SearchAsync("tone", 1, default));
    }

    [Theory]
    [InlineData(Status.Preview, PlaybackFailureKind.PreviewOnly)]
    [InlineData(Status.Subscription, PlaybackFailureKind.SubscriptionRequired)]
    [InlineData(Status.Purchase, PlaybackFailureKind.PurchaseRequired)]
    [InlineData(Status.SignIn, PlaybackFailureKind.AuthRequired)]
    [InlineData(Status.Region, PlaybackFailureKind.RegionRestricted)]
    [InlineData(Status.Verification, PlaybackFailureKind.RiskVerificationRequired)]
    [InlineData(Status.Unavailable, PlaybackFailureKind.SourceUnavailable)]
    public async Task DenialNeverStartsAnotherProvider(Status denial, PlaybackFailureKind failure)
    {
        var channel = new Channel();
        var fast = new Other(false);
        var slow = new Other(true);
        var broker = new MusicSourceBroker(await Connect(channel), fast, slow);
        channel.Change = r => r with { Status = denial };
        var track = Track();
        Assert.Equal(failure, (await broker.ResolveTrackDetailedAsync(track, false, default)).Failure);
        foreach (var host in new[] { broker, new MusicSourceBroker(fast, slow) })
        {
            Assert.Null(await host.ResolveAlternativeTrackAsync(track, default));
            Assert.Null(await host.ResolveSlowAlternativeTrackAsync(track, default));
            Assert.Null(await host.ResolveTrackAsync(track, true, default));
            Assert.Null(await host.GetPlayUrlAsync(track.Id, default));
        }
        Assert.Equal(0, fast.Calls + slow.Calls);
        Assert.Equal(Track().Id, track.Id);
    }

    [Fact]
    public async Task GrantsAreOneShotAndSessionChangeInvalidatesInFlightResolution()
    {
        var channel = new Channel();
        var plugin = await Connect(channel);
        bool revoke = false;
        using var client = new HttpClient(new MockMedia(() => { if (revoke) plugin.InvalidateSession(); }));
        var broker = new MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true),
            RedirectGuard = new PlaybackRedirectGuard(client)
        };
        var track = Track();
        var first = await broker.ResolveTrackAsync(track, false, default);
        Assert.True(first?.ExpiresAt > DateTimeOffset.UtcNow);
        Assert.NotNull(await broker.ResolveTrackAsync(track, false, default));
        Assert.Equal(2, channel.Requests.Count(r => r.Operation == Operation.Resolve));
        revoke = true;
        Assert.Null(await broker.ResolveTrackAsync(track, false, default));
        broker.ConfigureProviders([], [ExampleSource.Id]);
        Assert.Null(await broker.ResolveTrackAsync(track, false, default));
        Assert.Equal(3, channel.Requests.Count(r => r.Operation == Operation.Resolve));
    }

    [Theory]
    [InlineData("https://media.example.invalid/tone", -1)]
    [InlineData("http://media.example.invalid/tone", 90)]
    [InlineData("https://user@media.example.invalid/tone", 90)]
    [InlineData("https://other.invalid/tone", 90)]
    [InlineData("https://127.0.0.1/tone", 90)]
    [InlineData("https://media.example.invalid\\@evil.com/tone", 90)]
    [InlineData("https://media.example.invalid/tone\r\nX-Test:1", 90)]
    [InlineData("https://media.example.invalid/tone with space", 90)]
    public async Task RejectsExpiredOrUnapprovedMedia(string url, int lifetime)
    {
        var channel = new Channel();
        var provider = await Connect(channel);
        channel.Change = r => r with { MediaUrl = url, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(lifetime) };
        var result = await provider.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
        Assert.Equal(PlaybackFailureKind.TransportRejected, result.Failure);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ClampsExcessiveGrantExpiryAndRejectsOversizedMediaUrl()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        var channel = new Channel();
        var provider = await PluginMusicProvider.ConnectAsync(Binding, "publisher", "package", channel, default, clock);
        channel.Change = r => r with { ExpiresAt = DateTimeOffset.MaxValue };
        var clamped = await provider.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
        Assert.NotNull(clamped.Media);
        Assert.True(clamped.Media!.ExpiresAt <= clock.GetUtcNow().AddMinutes(15));

        channel.Change = r => r with { MediaUrl = "https://media.example.invalid/" + new string('a', 2100) };
        var oversized = await provider.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
        Assert.Equal(PlaybackFailureKind.TransportRejected, oversized.Failure);
    }

    [Fact]
    public async Task CancelLoginRejectsLateSignInAndDisabledSignOutDoesNotMutate()
    {
        var channel = new Channel();
        var provider = await Library(channel);
        channel.Change = r => r.Operation == Operation.CancelLogin
            ? r with { Account = new(LoginState.SignedIn, DisplayName: "Late", Session: "sess-late") }
            : r;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.AccountAsync(Operation.CancelLogin, default, "login"));

        channel.Change = r => r.Operation == Operation.BeginLogin
            ? r with { Account = new(LoginState.Waiting, Challenge: "login", QrUrl: "https://login.example.invalid\\@evil.com/qr") }
            : r;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.AccountAsync(Operation.BeginLogin, default));

        channel.Change = r => r;
        provider.SetEnabled(false);
        var genAfterDisable = provider.Generation;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            provider.AccountAsync(Operation.SignOut, default));
        Assert.Equal(genAfterDisable, provider.Generation);
    }

    [Fact]
    public async Task DisabledPluginReportsSourceUnavailableInsteadOfNotFound()
    {
        var channel = new Channel();
        var provider = await Connect(channel);
        var broker = new MusicSourceBroker(provider);
        broker.ConfigureProviders([], [ExampleSource.Id]);
        var outcome = await broker.ResolveTrackDetailedAsync(Track(), false, default);
        Assert.Null(outcome.Track);
        Assert.Equal(PlaybackFailureKind.SourceUnavailable, outcome.Failure);
    }

    [Fact]
    public async Task PreflightDispatchesSessionInvalidationOntoUiDispatcher()
    {
        var channel = new Channel();
        var provider = await Connect(channel);
        var broker = new MusicSourceBroker(provider);
        var audio = new Moq.Mock<IAudioService>();
        audio.SetupGet(a => a.StateChanged).Returns(System.Reactive.Linq.Observable.Empty<PlaybackState>());
        audio.SetupGet(a => a.Playlist).Returns(new List<Track>());
        audio.SetupGet(a => a.PlaybackQueue).Returns(new List<Track>());
        int posted = 0;
        var dispatcher = new Moq.Mock<IUiDispatcher>();
        dispatcher.SetupGet(d => d.Scheduler).Returns(System.Reactive.Concurrency.ImmediateScheduler.Instance);
        dispatcher.Setup(d => d.CheckAccess()).Returns(false);
        dispatcher.Setup(d => d.Post(Moq.It.IsAny<Action>())).Callback<Action>(action =>
        {
            posted++;
            action();
        });
        using var preflight = new PlaybackPreflightService(audio.Object, broker, uiDispatcher: dispatcher.Object);
        provider.InvalidateSession();
        Assert.Equal(1, posted);
    }

    [Fact]
    public async Task FramesEnforceBoundsAndExactReads()
    {
        using var buffer = new MemoryStream();
        await PipeFrames.WriteAsync(buffer, [1, 2, 3], default);
        buffer.Position = 0;
        Assert.Equal(new byte[] { 1, 2, 3 }, await PipeFrames.ReadAsync(buffer, default));
        Assert.Null(await PipeFrames.ReadAsync(buffer, default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => PipeFrames.ReadAsync(new MemoryStream([1, 0]), default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PipeFrames.ReadAsync(new MemoryStream([1, 0, 2, 0]), default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PipeFrames.WriteAsync(buffer, new byte[MusicProtocol.MaxBytes + 1], default));

        using var input = new MemoryStream();
        await PipeFrames.WriteAsync(input, [9, 8, 7], default);
        input.Position = 0;
        using var output = new MemoryStream();
        var pipe = new PipeChannel(input, output);
        await Assert.ThrowsAsync<InvalidDataException>(() => pipe.ExchangeAsync([], default));
        Assert.Equal(new byte[] { 9, 8, 7 }, await pipe.ExchangeAsync([1], default));
    }

    [Fact]
    public async Task PluginTrackVersionQualityAndPreviewFlagAreEnforced()
    {
        var channel = new Channel
        {
            Change = reply => reply.Operation switch
            {
                Operation.Search => reply with
                {
                    Songs = [new Song("tone", "Tone", "Artist", "Album", 8000, Version: "Live", Codec: "flac", BitrateKbps: 960)]
                },
                Operation.Resolve => reply with { Codec = "flac", BitrateKbps = 960 },
                _ => reply
            }
        };
        var provider = await Connect(channel);
        var tracks = await provider.SearchAsync("tone", 5, default);
        var song = Assert.Single(tracks);
        Assert.Equal("Live", song.ProviderMetadata["version"]);
        Assert.Equal("FLAC", song.ProviderMetadata["codec"]);
        Assert.Equal("960", song.ProviderMetadata["bitrate"]);

        var resolved = await provider.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
        Assert.Equal(PlaybackFailureKind.None, resolved.Failure);
        Assert.Equal("FLAC", resolved.Media!.Codec);
        Assert.Equal(960, resolved.Media.BitrateKbps);

        // IsPreview=true on Status.Ok must still be rejected as PreviewOnly.
        channel.Change = reply => reply.Operation == Operation.Resolve
            ? reply with { IsPreview = true }
            : reply;
        var preview = await provider.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
        Assert.Null(preview.Media);
        Assert.Equal(PlaybackFailureKind.PreviewOnly, preview.Failure);
    }

    [Fact]
    public async Task LyricsFromExpiredSessionAreDroppedAndNextRequestCanSucceed()
    {
        var binding = Binding with { Allowed = Binding.Allowed | Capability.Lyrics };
        var channel = new Channel { Change = reply => reply with { Capabilities = binding.Allowed } };
        var plugin = await PluginMusicProvider.ConnectAsync(binding, "publisher", "package", channel, default);
        var lyrics = new PluginLyricService(new MusicSourceBroker(plugin));
        var track = new Track { SourceId = "plugin.example:tone" };
        channel.Change = reply =>
        {
            if (reply.Operation == Operation.Lyrics) plugin.InvalidateSession();
            return reply;
        };
        Assert.Null(await lyrics.GetLyricsAsync(track, default));
        channel.Change = reply => reply;
        Assert.NotNull(await lyrics.GetLyricsAsync(track, default));
    }

    [Fact]
    public async Task PluginLyricsAndArtworkRespectOriginPermissionsAndBounds()
    {
        var channel = new Channel
        {
            Change = reply => reply.Operation == Operation.Hello
                ? reply with { Capabilities = Capability.Search | Capability.Resolve | Capability.Lyrics | Capability.Artwork }
                : reply
        };

        // 1. Without Lyrics/Artwork permissions granted, never send those operations.
        var restricted = await Connect(channel);
        var restrictedBroker = new MusicSourceBroker(restricted);
        var restrictedLyrics = new PluginLyricService(restrictedBroker);
        Assert.Null(await restrictedLyrics.GetLyricsAsync(new Track { SourceId = "plugin.example:tone" }, default));
        Assert.Null(await restricted.ArtworkAsync("tone", default));
        Assert.DoesNotContain(channel.Requests, r => r.Operation is Operation.Lyrics or Operation.Artwork);

        // 2. With permissions granted, strictly isolate to own plugin tracks only.
        var full = await PluginMusicProvider.ConnectAsync(
            Binding with { Allowed = Binding.Allowed | Capability.Lyrics | Capability.Artwork },
            "publisher", "package", channel, default);
        var broker = new MusicSourceBroker(full);
        var lyricService = new PluginLyricService(broker);

        // Non-plugin tracks must never trigger plugin requests.
        Assert.Null(await lyricService.GetLyricsAsync(new Track { SourceId = "local:C:/a.mp3", Title = "Private" }, default));
        Assert.Null(await lyricService.GetLyricsAsync(new Track { SourceId = "audius:123", Title = "Other" }, default));
        Assert.DoesNotContain(channel.Requests, r => r.Operation == Operation.Lyrics);

        // Own plugin track parses LRC and merges translated lines by timestamp.
        var result = await lyricService.GetLyricsAsync(new Track { SourceId = "plugin.example:tone" }, default);
        Assert.NotNull(result);
        Assert.False(result!.IsInstrumental);
        Assert.Equal(2, result.Lines.Count);
        Assert.Equal("TuanRadio Test Tone\n测试音", result.Lines[0].Text);
        Assert.Equal("Signal Check\n信号检查", result.Lines[1].Text);

        // Instrumental flag is respected.
        channel.Change = reply => reply.Operation == Operation.Lyrics
            ? reply with { IsInstrumental = true, Lyrics = null, TranslatedLyrics = null }
            : reply;
        var instrumental = await lyricService.GetLyricsAsync(new Track { SourceId = "plugin.example:tone" }, default);
        Assert.NotNull(instrumental);
        Assert.True(instrumental!.IsInstrumental);

        // Artwork allows same MediaHost HTTPS only; rejects other hosts, HTTP, and local paths.
        channel.Change = reply => reply;
        var validCover = await full.ArtworkAsync("tone", default);
        Assert.Equal(new Uri("https://media.example.invalid/cover.png"), validCover);

        foreach (var badCover in new[]
        {
            "https://other.example.invalid/cover.png",
            "http://media.example.invalid/cover.png",
            "file:///C:/Windows/win.ini",
            "C:\\secret.png"
        })
        {
            channel.Change = reply => reply.Operation == Operation.Artwork
                ? reply with { CoverUrl = badCover }
                : reply;
            Assert.Null(await full.ArtworkAsync("tone", default));
        }

        // Disabling the plugin stops lyrics immediately.
        channel.Change = reply => reply;
        broker.ConfigureProviders([], [ExampleSource.Id]);
        Assert.Null(await lyricService.GetLyricsAsync(new Track { SourceId = "plugin.example:tone" }, default));
    }

    [Fact]
    public async Task ControlledMediaHostAllowlistMatchesSubdomainsAndBlocksBoundaryBypass()
    {
        var channel = new Channel
        {
            Change = reply => reply.Operation == Operation.Hello
                ? reply with { Capabilities = Capability.Search | Capability.Resolve | Capability.Artwork }
                : reply
        };
        var allowlist = "*.cdn.example.invalid,img.example.invalid";
        var plugin = await PluginMusicProvider.ConnectAsync(
            Binding with { MediaHost = allowlist, Allowed = Binding.Allowed | Capability.Artwork },
            "publisher", "package", channel, default);

        // Allowed multi-level subdomain audio URL + same-allowlist redirect hop.
        channel.Change = reply => reply.Operation == Operation.Resolve
            ? reply with { MediaUrl = "https://m703.cdn.example.invalid/track.mp3", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) }
            : reply;
        var resolved = await plugin.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
        Assert.NotNull(resolved.Media);
        var grant = Assert.IsType<PluginGrant>(resolved.Media!.Grant);
        Assert.True(grant.TryConsume(resolved.Media.Track.ToSourceId(), resolved.Media.RawUrl));
        Assert.True(grant.AllowsRequest(new Uri("https://m703.cdn.example.invalid/track.mp3")));
        Assert.True(grant.AllowsRequest(new Uri("https://edge.a.cdn.example.invalid/track.mp3")));
        Assert.True(grant.AllowsRequest(new Uri("https://img.example.invalid/alt.mp3")));

        // Boundary bypass attempts must all fail.
        foreach (var blocked in new[]
        {
            "https://cdn.example.invalid/track.mp3",
            "https://evilcdn.example.invalid/track.mp3",
            "https://cdn.example.invalid.evil.invalid/track.mp3",
            "https://other.example.invalid/track.mp3",
            "http://m703.cdn.example.invalid/track.mp3",
            "https://m703.cdn.example.invalid:8443/track.mp3",
            "https://127.0.0.1/track.mp3"
        })
        {
            Assert.False(grant.AllowsRequest(new Uri(blocked)), blocked);
            channel.Change = reply => reply.Operation == Operation.Resolve
                ? reply with { MediaUrl = blocked, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) }
                : reply;
            var bad = await plugin.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
            Assert.Equal(PlaybackFailureKind.TransportRejected, bad.Failure);
        }

        // Artwork respects the same controlled allowlist.
        channel.Change = reply => reply.Operation == Operation.Artwork
            ? reply with { CoverUrl = "https://img.example.invalid/cover.jpg" }
            : reply;
        Assert.Equal(new Uri("https://img.example.invalid/cover.jpg"), await plugin.ArtworkAsync("tone", default));

        channel.Change = reply => reply.Operation == Operation.Artwork
            ? reply with { CoverUrl = "https://p1.cdn.example.invalid/cover.jpg" }
            : reply;
        Assert.Equal(new Uri("https://p1.cdn.example.invalid/cover.jpg"), await plugin.ArtworkAsync("tone", default));

        channel.Change = reply => reply.Operation == Operation.Artwork
            ? reply with { CoverUrl = "https://cdn.example.invalid/cover.jpg" }
            : reply;
        Assert.Null(await plugin.ArtworkAsync("tone", default));
    }

    [Fact]
    public async Task PreferredQualityIsForwardedOnResolveAndRejectsInvalidValues()
    {
        // Default quality omits the optional field for full backward compatibility.
        var defaultBytes = MusicProtocol.Encode(new Request(1, Guid.NewGuid(), 1, 1000, Operation.Resolve, "tone"));
        Assert.DoesNotContain("\"quality\"", System.Text.Encoding.UTF8.GetString(defaultBytes), StringComparison.Ordinal);

        // Invalid quality values are rejected by protocol validation and ConnectAsync.
        Assert.Throws<InvalidDataException>(() =>
            MusicProtocol.ReadRequest(MusicProtocol.Encode(new Request(1, Guid.NewGuid(), 1, 1000, Operation.Resolve, "tone", Quality: "ultra"))));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            PluginMusicProvider.ConnectAsync(Binding with { PreferredQuality = "ultra" }, "publisher", "package", new Channel(), default));

        var channel = new Channel();
        var lossless = await PluginMusicProvider.ConnectAsync(
            Binding with { PreferredQuality = "lossless" }, "publisher", "package", channel, default);
        var resolved = await lossless.ResolveAsync(new ProviderTrackRef(ExampleSource.Id, "tone"), null, default);
        Assert.NotNull(resolved.Media);
        var resolveReq = Assert.Single(channel.Requests, r => r.Operation == Operation.Resolve);
        Assert.Equal("lossless", resolveReq.Quality);
    }

    [Fact]
    public async Task LibraryRefreshIsOptionalAndSourceDisplayNameAvoidsRawPluginIds()
    {
        // Default playlist/track requests omit "refresh" for v1 wire compatibility.
        var defaultBytes = MusicProtocol.Encode(new Request(1, Guid.NewGuid(), 1, 1000, Operation.Playlists));
        Assert.DoesNotContain("\"refresh\"", System.Text.Encoding.UTF8.GetString(defaultBytes), StringComparison.Ordinal);

        var channel = new Channel
        {
            Change = reply => reply.Operation switch
            {
                Operation.Hello => reply with { Capabilities = Capability.Search | Capability.Resolve | Capability.Playlists },
                Operation.Playlists => reply with { Status = Status.Ok, Lists = [new Playlist("demo", "Demo")] },
                Operation.Tracks => reply with { Status = Status.Ok, Songs = [new Song("tone", "Test Tone", "Tester", "", 1000)] },
                _ => reply
            }
        };
        var plugin = await PluginMusicProvider.ConnectAsync(
            Binding with { DisplayName = "Demo Cloud", Allowed = Binding.Allowed | Capability.Playlists },
            "publisher", "package", channel, default);

        await plugin.PlaylistsAsync(null, plugin.Generation, default, forceRefresh: false);
        await plugin.PlaylistsAsync(null, plugin.Generation, default, forceRefresh: true);
        await plugin.TracksAsync("demo", null, plugin.Generation, default, forceRefresh: false);
        await plugin.TracksAsync("demo", null, plugin.Generation, default, forceRefresh: true);

        var listReqs = channel.Requests.Where(r => r.Operation == Operation.Playlists).ToArray();
        Assert.Equal(2, listReqs.Length);
        Assert.Null(listReqs[0].Refresh);
        Assert.True(listReqs[1].Refresh);

        var trackReqs = channel.Requests.Where(r => r.Operation == Operation.Tracks).ToArray();
        Assert.Equal(2, trackReqs.Length);
        Assert.Null(trackReqs[0].Refresh);
        Assert.True(trackReqs[1].Refresh);

        // OnlineTrack.ToTrack stores source_display_name for plugin tracks.
        var online = new OnlineTrack
        {
            Id = $"{ExampleSource.Id}:tone",
            Title = "Test Tone",
            Artist = "Tester",
            Source = "Demo Cloud"
        };
        var converted = online.ToTrack(string.Empty);
        Assert.Equal("Demo Cloud", converted.ProviderMetadata["source_display_name"]);

        // MusicSourceBroker.FormatSourceDisplayName prefers active plugin DisplayName,
        // then metadata, then localized generic fallback (never raw "plugin.xxx").
        var broker = new MusicSourceBroker(plugin);
        Assert.Equal("Demo Cloud", broker.FormatSourceDisplayName(ExampleSource.Id));
        Assert.Equal("Saved Cloud", broker.FormatSourceDisplayName("plugin.uninstalled",
            new Dictionary<string, string> { ["source_display_name"] = "Saved Cloud" }));
        var prevLang = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            Assert.Equal("音乐插件", broker.FormatSourceDisplayName("plugin.uninstalled"));
            AppLanguage.Apply("en");
            Assert.Equal("Music plugin", broker.FormatSourceDisplayName("plugin.uninstalled"));
        }
        finally
        {
            AppLanguage.Apply(prevLang);
        }
    }

    [Fact]
    public async Task FirstSearchColdStartTimingTimeoutRetryCancelAndPeerResults()
    {
        // Splits cold-start connect, first-search timeout (anonymous init + slow first search > 5s),
        // retry success, active cancellation, and immediate peer source results.
        int searchAttempt = 0;
        var slowChannel = new Mock<IMusicChannel>();
        slowChannel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>(async (raw, ct) =>
            {
                var req = MusicProtocol.ReadRequest(raw);
                var reply = new Reply(req.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                if (req.Operation == Operation.Hello)
                {
                    await Task.Delay(60, ct);
                    return MusicProtocol.Encode(reply with
                    {
                        Provider = "plugin.netease.sim",
                        Capabilities = Capability.Search | Capability.Resolve
                    });
                }
                if (req.Operation == Operation.Search)
                {
                    var attempt = Interlocked.Increment(ref searchAttempt);
                    if (attempt == 1)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    }
                    else if (attempt == 2)
                    {
                        await Task.Delay(80, ct);
                        return MusicProtocol.Encode(reply with
                        {
                            Songs = [new Song("186016", "稻香", "周杰伦", "魔杰座", 223000)]
                        });
                    }
                    else
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    }
                }
                return MusicProtocol.Encode(reply);
            });

        var connectSw = System.Diagnostics.Stopwatch.StartNew();
        var slowPlugin = await PluginMusicProvider.ConnectAsync(
            new PluginBinding("plugin.netease.sim", "NeteaseSim", "publisher", "pkg", "media.example.invalid",
                Capability.Search | Capability.Resolve),
            "publisher", "pkg", slowChannel.Object, default);
        var connectMs = connectSw.Elapsed.TotalMilliseconds;

        var fastPeer = new Mock<IMusicProvider>();
        fastPeer.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("peer", "FastPeer"));
        fastPeer.Setup(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<string, int, CancellationToken>(async (_, _, ct) =>
            {
                await Task.Delay(35, ct);
                return [new OnlineTrack { Id = "peer:1", Source = "FastPeer", Title = "稻香", Artist = "周杰伦" }];
            });

        var broker = new MusicSourceBroker(slowPlugin, fastPeer.Object);

        // 1. First search: slowPlugin times out (~5s), FastPeer still presents results, total wait bounded.
        var firstSw = System.Diagnostics.Stopwatch.StartNew();
        var firstOutcome = await broker.SearchAcrossProvidersWithReportAsync("稻香", 10, null, default);
        var firstMs = firstSw.Elapsed.TotalMilliseconds;
        Assert.Equal("peer:1", Assert.Single(firstOutcome.Tracks).Id);
        Assert.Contains(firstOutcome.Report, r => r.Name == "NeteaseSim" && r.Status == "timeout");
        Assert.Contains(firstOutcome.Report, r => r.Name == "FastPeer" && r.Status == "ok" && r.Count == 1);
        Assert.InRange(firstMs, 4500, 7500);

        // 2. Retry succeeds immediately without tripping circuit breaker; both sources present results.
        var retrySw = System.Diagnostics.Stopwatch.StartNew();
        var retryOutcome = await broker.SearchAcrossProvidersWithReportAsync("稻香", 10, null, default);
        var retryMs = retrySw.Elapsed.TotalMilliseconds;
        Assert.Equal(2, retryOutcome.Tracks.Count);
        Assert.Contains(retryOutcome.Tracks, t => t.Id == "plugin.netease.sim:186016");
        Assert.Contains(retryOutcome.Tracks, t => t.Id == "peer:1");
        Assert.True(retryMs < 2000, $"Warm retry took {retryMs:F1}ms");

        // 3. Active cancellation stops promptly without waiting for 5s timeout.
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var cancelSw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            broker.SearchAcrossProvidersWithReportAsync("稻香", 10, null, cancelCts.Token));
        var cancelMs = cancelSw.Elapsed.TotalMilliseconds;
        Assert.True(cancelMs < 1500, $"Active cancellation took {cancelMs:F1}ms");

        var logDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "release", "night-1228");
        Directory.CreateDirectory(logDir);
        File.WriteAllText(Path.Combine(logDir, "b3-search-timing.log"),
            $"coldStartConnectMs={connectMs:F1}\nfirstSearchTimeoutTotalMs={firstMs:F1}\npeerResultsOnTimeout={firstOutcome.Tracks.Count}\nretrySearchMs={retryMs:F1}\nretryResults={retryOutcome.Tracks.Count}\ncancelElapsedMs={cancelMs:F1}\n");
    }
}
