using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;
using TuanRadio.Plugins;
using Xunit;

namespace AIRadio.Desktop.Tests;

public sealed class MusicPluginPanelTests
{
    private sealed class Channel : IMusicChannel
    {
        public int Calls;
        public Operation Last;
        public List<Request> Requests { get; } = [];
        public bool SignedIn;
        public bool MoreTracks;
        public bool EmptyTracks;
        public Status LibraryStatus = Status.Ok;
        public Status PlaybackStatus = Status.Ok;

        public Task<byte[]> ExchangeAsync(byte[] bytes, CancellationToken token)
        {
            var r = MusicProtocol.ReadRequest(bytes);
            Calls++;
            Last = r.Operation;
            Requests.Add(r);
            var reply = new Reply(r.Version, r.RequestId, r.Generation, r.Operation, Status.Ok);
            return Task.FromResult(MusicProtocol.Encode(r.Operation switch
            {
                Operation.Hello => reply with { Provider = "plugin.demo",
                    Capabilities = Capability.Playlists | Capability.Resolve | Capability.Account },
                Operation.Account => reply with { Account = SignedIn
                    ? new(LoginState.SignedIn, DisplayName: "Demo User", Session: "sess-1")
                    : new(LoginState.SignedOut) },
                Operation.SignOut => reply with { Account = new(LoginState.SignedOut) },
                Operation.CancelLogin => reply with { Account = new(LoginState.SignedOut) },
                Operation.Resolve => reply with { Status = PlaybackStatus,
                    MediaUrl = "https://offline.invalid/grant/" + Guid.NewGuid().ToString("N"),
                    ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(60) },
                Operation.BeginLogin => reply with { Account = new(LoginState.Waiting,
                    Challenge: "login", QrUrl: "https://login.example.invalid/qr") },
                Operation.Playlists => reply with { Status = LibraryStatus, Lists = [new("one", "List 1")] },
                Operation.Tracks when EmptyTracks => reply with { Songs = [] },
                Operation.Tracks when r.Cursor == "more" => reply with { Songs = [new("three", "Song 3", "Artist", "", 3000)] },
                Operation.Tracks => reply with { NextCursor = MoreTracks ? "more" : null, Songs = [new("one", "Song 1", "Artist", "", 5000),
                    new("two", "Song 2", "Artist", "", 4000)] },
                _ => throw new InvalidOperationException()
            }));
        }
    }

    [AvaloniaFact]
    public async Task SignOutConfirmationHasNoDuplicateCancelAndUpdatesLanguage()
    {
        var previousLanguage = AppLanguage.Current;
        var channel = new Channel { SignedIn = true };
        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve | Capability.Account,
            "login.example.invalid"), "publisher", "pkg", channel, default);
        var broker = new MusicSourceBroker(plugin);
        var audio = new Mock<IAudioService>();
        var panel = new MusicPluginPanel(broker, audio.Object);
        var window = new Window { Content = panel, Width = 400, Height = 700 };
        string[] Labels() => panel.GetVisualDescendants().OfType<Button>()
            .Select(b => (b.Content as TextBlock)?.Text ?? string.Empty).ToArray();
        void Click(string label)
        {
            var button = panel.GetVisualDescendants().OfType<Button>()
                .Single(b => (b.Content as TextBlock)?.Text == label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        try
        {
            AppLanguage.Apply("zh");
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("查看账号", Labels());

            AppLanguage.Apply("en");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Account", Labels());

            Click("Account");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Sign out", Labels());
            Click("Sign out");
            Assert.Equal(new[] { "Confirm", "Cancel" }, Labels());

            Click("Confirm");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Operation.SignOut, channel.Last);
            channel.LibraryStatus = Status.SignIn;
            Click("Playlists");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Scan to sign in", Labels());
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "Sign in to read playlists.");
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(previousLanguage);
        }
    }

    [AvaloniaFact]
    public async Task OfflineCheckShowsRestrictionsAndOffersLoginWithoutStartingAudio()
    {
        var channel = new Channel { MoreTracks = true };
        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "offline.invalid", Capability.Playlists | Capability.Resolve | Capability.Account,
            "login.example.invalid"), "publisher", "pkg", channel, default);
        var audio = new Mock<IAudioService>(MockBehavior.Strict);
        var panel = new MusicPluginPanel(new MusicSourceBroker(plugin), audio.Object);
        var window = new Window { Content = panel, Width = 450, Height = 700 };
        void Click(string text)
        {
            var button = panel.GetVisualDescendants().OfType<Button>()
                .Single(b => (b.Content as TextBlock)?.Text == text);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click(AppLanguage.T("我的歌单", "Playlists"));
            Click("List 1");
            Click(AppLanguage.T("加载更多", "Load more"));
            Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text = "Song 1";
            Dispatcher.UIThread.RunJobs();
            foreach (var (status, kind) in new[] { (Status.Ok, PlaybackFailureKind.OfflineAuthorized),
                (Status.Subscription, PlaybackFailureKind.SubscriptionRequired), (Status.SignIn, PlaybackFailureKind.AuthRequired) })
            {
                channel.PlaybackStatus = status;
                Click(AppLanguage.T("验证授权 · ", "Check authorization · ") + "Song 1 · Artist");
                Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == PluginPlaybackFeedback.Message(kind));
                if (status != Status.SignIn)
                {
                    Click(AppLanguage.T("← 返回曲目", "← Back to tracks"));
                    Assert.Equal("Song 1", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);
                    Assert.Equal(2, channel.Requests.Count(r => r.Operation == Operation.Tracks));
                    Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                        t => t.Text == AppLanguage.T("List 1 · 匹配 1 / 3 首", "List 1 · 1 of 3 matched"));
                }
            }
            Assert.Contains(panel.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as TextBlock)?.Text == AppLanguage.T("扫码登录", "Scan to sign in"));
            audio.VerifyNoOtherCalls();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LibraryIsLazyCancelsQrAndQueuesTheSelectedTrackWithoutUrls()
    {
        var channel = new Channel();
        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve | Capability.Account,
            "login.example.invalid"), "publisher", "pkg", channel, default);
        var broker = new MusicSourceBroker(plugin);
        var audio = new Mock<IAudioService>();
        var panel = new MusicPluginPanel(broker, audio.Object);
        var window = new Window { Content = panel, Width = 400, Height = 700 };
        void Click(string label)
        {
            var button = panel.GetVisualDescendants().OfType<Button>()
                .Single(b => (b.Content as TextBlock)?.Text == label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, channel.Calls);
            Click(AppLanguage.T("查看账号", "Account"));
            Click(AppLanguage.T("扫码登录", "Scan to sign in"));
            Assert.Single(panel.GetVisualDescendants().OfType<Image>());
            Click(AppLanguage.T("取消", "Cancel"));
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Operation.CancelLogin, channel.Last);
            Assert.Empty(panel.GetVisualDescendants().OfType<Image>());
            Click(AppLanguage.T("我的歌单", "Playlists"));
            Click("List 1");
            Click("▶ Song 2 · Artist");
            audio.Verify(a => a.StartPlaybackContext(It.Is<System.Collections.Generic.IEnumerable<Track>>(tracks =>
                tracks.Count() == 2 && tracks.Last().SourceId == "plugin.demo:two" &&
                tracks.All(t => t.FilePath == "")), 1, false, "List 1"), Times.Once);
            broker.ConfigureProviders([], ["plugin.demo"]);
            Assert.Empty(panel.Children);
            broker.ConfigureProviders([], []);
            Assert.Single(panel.Children);
            Assert.Equal(Operation.Tracks, channel.Last);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingHostWindow_UnsubscribesLanguageAndBrokerEvents()
    {
        var previousLanguage = AppLanguage.Current;
        AppLanguage.Apply("zh");
        var channel = new Channel();
        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve | Capability.Account,
            "login.example.invalid"), "publisher", "pkg", channel, default);
        var broker = new MusicSourceBroker(plugin);
        var audio = new Mock<IAudioService>();
        var cleanup = new LegacyMusicCleanupPanel(() => null, () => null);
        var plugins = new MusicPluginPanel(broker, audio.Object);
        var dog = new SnowDogBadge();
        var host = new StackPanel { Children = { cleanup, plugins, dog } };
        var window = new Window { Content = host, Width = 400, Height = 500 };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("不再内置网易云、酷狗和 SoundCloud", cleanup.ExplanationText.Text);
            Assert.Single(plugins.Children);

            // Queue a refresh while attached, but close before the UI dispatcher can run it.
            var worker = new Thread(() => broker.ConfigureProviders([], ["plugin.demo"]));
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            window.Close();

            AppLanguage.Apply("en");
            Dispatcher.UIThread.RunJobs();
            // 窗口关闭后不应再收到语言变更或音源配置变更通知，避免内存泄漏与无头测试污染
            Assert.Contains("不再内置网易云、酷狗和 SoundCloud", cleanup.ExplanationText.Text);
            Assert.Single(plugins.Children);
            broker.ConfigureProviders([], []);
            broker.ConfigureProviders([], ["plugin.demo"]);
            Assert.Single(plugins.Children);
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(previousLanguage);
        }
    }

    [Fact]
    public async Task PluginPlaylistContinuation_AppendsNextPageNearQueueEndAndStopsOnSessionChange()
    {
        var page2Requested = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<Request>();
        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>((raw, _) =>
            {
                var req = MusicProtocol.ReadRequest(raw);
                requests.Add(req);
                var reply = new Reply(MusicProtocol.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                if (req.Operation == Operation.Hello)
                    return Task.FromResult(MusicProtocol.Encode(reply with
                    {
                        Provider = "plugin.demo",
                        Capabilities = Capability.Playlists | Capability.Resolve
                    }));
                if (req.Operation == Operation.Tracks && req.Cursor == "p2")
                {
                    page2Requested.TrySetResult(req.Cursor);
                    return Task.FromResult(MusicProtocol.Encode(reply with
                    {
                        Songs = [new Song("s3", "Track 3", "Artist", "", 1000, Version: "Acoustic")],
                        NextCursor = "p3"
                    }));
                }
                return Task.FromResult(MusicProtocol.Encode(reply with { Songs = [] }));
            });

        var plugin = await PluginMusicProvider.ConnectAsync(new PluginBinding("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve), "publisher", "pkg", channel.Object, default);

        var trackChanged = new System.Reactive.Subjects.Subject<Track?>();
        var queue = new List<Track>
        {
            new() { Id = "plugin.demo:s1", SourceId = "plugin.demo:s1", Title = "Track 1" },
            new() { Id = "plugin.demo:s2", SourceId = "plugin.demo:s2", Title = "Track 2" }
        };
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.PlaybackContextName).Returns("My List");
        audio.SetupGet(a => a.PlaybackQueue).Returns(queue);
        audio.SetupGet(a => a.PlaybackQueueIndex).Returns(1);
        audio.SetupGet(a => a.TrackChanged).Returns(trackChanged);
        var added = new TaskCompletionSource<Track>(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(t =>
        {
            queue.Add(t);
            added.TrySetResult(t);
        });

        using var continuation = new MusicPluginPanel.PluginPlaylistContinuation(
            plugin, audio.Object, new Playlist("pl1", "My List"), "p2", plugin.Generation);

        Assert.Equal("p2", await page2Requested.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        var appended = await added.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("plugin.demo:s3", appended.SourceId);
        Assert.Equal("Acoustic", appended.ProviderMetadata["version"]);

        // Invalidating the session must stop continuation so page 3 is never fetched.
        plugin.InvalidateSession();
        trackChanged.OnNext(appended);
        await Task.Delay(50);
        Assert.DoesNotContain(requests, r => r.Cursor == "p3");
    }

    [Theory]
    [InlineData("context")]
    [InlineData("session")]
    [InlineData("duplicates")]
    public async Task Continuation_ReleasesSubscriptionAndDoesNotAppendStaleSongs(string scenario)
    {
        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>((raw, _) =>
            {
                var req = MusicProtocol.ReadRequest(raw);
                var reply = new Reply(MusicProtocol.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                if (req.Operation == Operation.Hello)
                    reply = reply with { Provider = "plugin.demo", Capabilities = Capability.Playlists | Capability.Resolve };
                else if (scenario == "duplicates" && req.Cursor == "p2")
                    reply = reply with { Songs = [new Song("s1", "One", "Artist", "", 1000)], NextCursor = "p3" };
                else
                    reply = reply with { Songs = [new Song("s2", "Two", "Artist", "", 1000),
                        new Song("s3", "Three", "Artist", "", 1000)], NextCursor = scenario == "context" ? "p3" : null };
                return Task.FromResult(MusicProtocol.Encode(reply));
            });
        var plugin = await PluginMusicProvider.ConnectAsync(new PluginBinding("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve), "publisher", "pkg", channel.Object, default);
        using var changes = new System.Reactive.Subjects.Subject<Track?>();
        var queue = new List<Track> { new() { SourceId = "plugin.demo:s1" } };
        var audio = new Mock<IAudioService>();
        audio.SetupGet(a => a.PlaybackContextName).Returns("List");
        audio.SetupGet(a => a.PlaybackQueue).Returns(queue);
        audio.SetupGet(a => a.PlaybackQueueIndex).Returns(0);
        audio.SetupGet(a => a.TrackChanged).Returns(changes);
        audio.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(track =>
        {
            queue.Add(track);
            if (scenario == "session") plugin.InvalidateSession();
        });
        using var continuation = new MusicPluginPanel.PluginPlaylistContinuation(
            plugin, audio.Object, new Playlist("pl", "List"), "p2", plugin.Generation);
        if (scenario == "context")
        {
            audio.SetupGet(a => a.PlaybackContextName).Returns("Other");
            changes.OnNext(queue[0]);
        }
        Assert.Equal(scenario == "session" ? 2 : 3, queue.Count);
        Assert.False(changes.HasObservers);
    }

    [AvaloniaFact]
    public async Task PluginPlaylistContinuation_SurvivesPanelDetachAndStopsOnWindowClose()
    {
        var page2Requested = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<Request>();
        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>((raw, _) =>
            {
                var req = MusicProtocol.ReadRequest(raw);
                requests.Add(req);
                var reply = new Reply(MusicProtocol.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                return Task.FromResult(MusicProtocol.Encode(req.Operation switch
                {
                    Operation.Hello => reply with
                    {
                        Provider = "plugin.demo",
                        Capabilities = Capability.Playlists | Capability.Resolve
                    },
                    Operation.Playlists => reply with { Lists = [new Playlist("pl1", "My List")] },
                    Operation.Tracks when req.Cursor == null => reply with
                    {
                        Songs = Enumerable.Range(1, 5).Select(i => new Song($"s{i}", $"Track {i}", "Artist", "", 1000)).ToArray(),
                        NextCursor = "p2"
                    },
                    Operation.Tracks when req.Cursor == "p2" => ReturnPage2(reply),
                    _ => reply with { Songs = [] }
                }));
            });

        Reply ReturnPage2(Reply reply)
        {
            page2Requested.TrySetResult("p2");
            return reply with
            {
                Songs = [new Song("s6", "Track 6", "Artist", "", 1000)],
                NextCursor = null
            };
        }

        var plugin = await PluginMusicProvider.ConnectAsync(new PluginBinding("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve), "publisher", "pkg", channel.Object, default);
        var broker = new MusicSourceBroker(plugin);
        var trackChanged = new System.Reactive.Subjects.Subject<Track?>();
        var queue = new List<Track>();
        var queueIndex = 0;
        var contextName = string.Empty;
        var audio = new Mock<IAudioService>();
        audio.Setup(a => a.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((items, idx, _, name) =>
            {
                queue.Clear();
                queue.AddRange(items);
                queueIndex = idx;
                contextName = name ?? string.Empty;
            });
        audio.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(t => queue.Add(t));
        audio.SetupGet(a => a.PlaybackContextName).Returns(() => contextName);
        audio.SetupGet(a => a.PlaybackQueue).Returns(() => queue);
        audio.SetupGet(a => a.PlaybackQueueIndex).Returns(() => queueIndex);
        audio.SetupGet(a => a.TrackChanged).Returns(trackChanged);

        var panel = new MusicPluginPanel(broker, audio.Object);
        var container = new StackPanel { Children = { panel } };
        var window = new Window { Content = container, Width = 400, Height = 500 };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            static Button? FindButton(Control root, string prefix)
                => root.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => (b.Content as TextBlock)?.Text?.StartsWith(prefix, StringComparison.Ordinal) == true);

            var playlistsBtn = FindButton(panel, "我的歌单") ?? FindButton(panel, "Playlists");
            Assert.NotNull(playlistsBtn);
            playlistsBtn!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            var listBtn = FindButton(panel, "My List");
            Assert.NotNull(listBtn);
            listBtn!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            // Start from track 1 (index 0 of 5, far enough from tail > 3 that page 2 is not fetched yet).
            var firstTrackBtn = FindButton(panel, "▶ Track 1");
            Assert.NotNull(firstTrackBtn);
            firstTrackBtn!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(5, queue.Count);
            Assert.DoesNotContain(requests, r => r.Cursor == "p2");

            // Detach MusicPluginPanel (simulates leaving Settings / switching back to Radio tab).
            container.Children.Clear();
            Dispatcher.UIThread.RunJobs();

            // Advance near tail of queue: continuation MUST still be alive after leaving Settings!
            queueIndex = 3;
            trackChanged.OnNext(queue[3]);

            Assert.Equal("p2", await page2Requested.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains(queue, t => t.SourceId == "plugin.demo:s6");
        }
        finally
        {
            plugin.InvalidateSession();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RefreshButtonsForwardForceRefreshAndLocalFilterPreservesPlaybackIndex()
    {
        var previousLanguage = AppLanguage.Current;
        var channel = new Channel { MoreTracks = true };
        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve | Capability.Account,
            "login.example.invalid"), "publisher", "pkg", channel, default);
        var broker = new MusicSourceBroker(plugin);
        var audio = new Mock<IAudioService>();
        var panel = new MusicPluginPanel(broker, audio.Object);
        var window = new Window { Content = panel, Width = 420, Height = 700 };

        void Click(string label)
        {
            var button = panel.GetVisualDescendants().OfType<Button>()
                .Single(b => (b.Content as TextBlock)?.Text == label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        try
        {
            AppLanguage.Apply("en");
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Click("Playlists");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(channel.Requests.Last(r => r.Operation == Operation.Playlists).Refresh);

            Click("Refresh");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.True(channel.Requests.Last(r => r.Operation == Operation.Playlists).Refresh);

            Click("List 1");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(channel.Requests.Last(r => r.Operation == Operation.Tracks).Refresh);

            Click("Refresh");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.True(channel.Requests.Last(r => r.Operation == Operation.Tracks).Refresh);

            // Local filtering must not issue any plugin requests.
            var callsBeforeFilter = channel.Calls;
            var filterBox = Assert.Single(panel.GetVisualDescendants().OfType<TextBox>());
            filterBox.Text = "Song 2";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(callsBeforeFilter, channel.Calls);

            channel.EmptyTracks = true;
            Click("Refresh");
            Assert.Equal("Song 2", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);
            channel.EmptyTracks = false;
            Click("Refresh");
            Assert.Equal("Song 2", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);
            Click("Load more");
            Assert.Equal("more", channel.Requests.Last().Cursor);
            Assert.Equal("Song 2", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);

            var visibleTrackButtons = panel.GetVisualDescendants().OfType<Button>()
                .Select(b => (b.Content as TextBlock)?.Text ?? string.Empty)
                .Where(t => t.StartsWith("▶ ", StringComparison.Ordinal))
                .ToArray();
            Assert.Equal(new[] { "▶ Song 2 · Artist" }, visibleTrackButtons);

            // Clicking the filtered item still starts playback at its original index (1) in the full list.
            Click("▶ Song 2 · Artist");
            audio.Verify(a => a.StartPlaybackContext(
                It.Is<IEnumerable<Track>>(tracks => tracks.Count() == 3 && tracks.ElementAt(1).SourceId == "plugin.demo:two"),
                1,
                false,
                "List 1"), Times.Once);
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(previousLanguage);
        }
    }
}
