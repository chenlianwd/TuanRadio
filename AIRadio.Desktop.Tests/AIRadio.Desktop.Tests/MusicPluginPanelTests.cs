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
        public bool Large;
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
                Operation.Tracks when LibraryStatus != Status.Ok => reply with { Status = LibraryStatus },
                Operation.Tracks when EmptyTracks => reply with { Songs = [] },
                Operation.Tracks when Large => reply with
                {
                    Songs = Enumerable.Range(r.Cursor == null ? 1 : r.Cursor == "b" ? 51 : 101, 50)
                        .Select(i => new Song($"s{i}", $"Track {i}", "Artist", "", 1000)).ToArray(),
                    NextCursor = r.Cursor == null ? "b" : r.Cursor == "b" ? "c" : null
                },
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

            Click("Sign in");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Sign out", Labels());
            Assert.DoesNotContain(channel.Requests, r => r.Operation == Operation.BeginLogin);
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
    public async Task LargeListBoundsRowsAndPreservesTheAbsoluteQueueIndex()
    {
        var language = AppLanguage.Current;
        var channel = new Channel { Large = true };
        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve | Capability.Account,
            "login.example.invalid"), "publisher", "pkg", channel, default);
        var audio = new Mock<IAudioService>();
        var panel = new MusicPluginPanel(new MusicSourceBroker(plugin), audio.Object);
        var window = new Window { Content = new ScrollViewer { Content = panel }, Width = 420, Height = 700 };
        IEnumerable<Button> Buttons() => panel.GetVisualDescendants().OfType<Button>();
        void Click(string title)
        {
            Buttons().Single(b => (b.Content as TextBlock)?.Text == title)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        try
        {
            AppLanguage.Apply("en");
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click("Playlists");
            Click("List 1");
            Click("Load more");
            Click("Load more");
            Assert.Equal(100, Buttons().Count(b => (b.Content as TextBlock)?.Text?.StartsWith("▶ ") == true));
            Click("Next group");
            Assert.Equal(50, Buttons().Count(b => (b.Content as TextBlock)?.Text?.StartsWith("▶ ") == true));
            Click("← Playlists");
            var reads = channel.Calls;
            Click("List 1");
            Assert.Equal(reads, channel.Calls);
            Assert.Equal(50, Buttons().Count(b => (b.Content as TextBlock)?.Text?.StartsWith("▶ ") == true));
            channel.LibraryStatus = Status.Unavailable;
            Click("Refresh");
            Assert.Equal(50, Buttons().Count(b => (b.Content as TextBlock)?.Text?.StartsWith("▶ ") == true));
            channel.LibraryStatus = Status.Ok;
            Click("▶ Track 150 · Artist");
            audio.Verify(a => a.StartPlaybackContext(It.Is<IEnumerable<Track>>(t => t.Count() == 150),
                149, false, "List 1"), Times.Once);
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(language);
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
            channel.LibraryStatus = Status.Unavailable;
            Click("Load more");
            Assert.Equal("more", channel.Requests.Last().Cursor);
            Assert.Equal("Song 2", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);
            channel.LibraryStatus = Status.Ok;
            Click("Retry loading more");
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
            channel.LibraryStatus = Status.Unavailable;
            Click("Refresh");
            Assert.Contains(panel.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as TextBlock)?.Text == "▶ Song 2 · Artist");
            channel.LibraryStatus = Status.Ok;
            Click("Refresh");
            Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text = "Song 3";
            Dispatcher.UIThread.RunJobs();
            Click("Search entire playlist");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(panel.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as TextBlock)?.Text == "▶ Song 3 · Artist");
            Click("← Playlists");
            var reads = channel.Calls;
            Click("List 1");
            Assert.Equal(reads, channel.Calls);
            var restoredFilter = Assert.Single(panel.GetVisualDescendants().OfType<TextBox>());
            Assert.Equal("Song 3", restoredFilter.Text);
            restoredFilter.Text = "Song 30";
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(panel.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as TextBlock)?.Text == "▶ Song 3 · Artist");
            restoredFilter.Text = "Song";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, panel.GetVisualDescendants().OfType<Button>().Count(b =>
                (b.Content as TextBlock)?.Text?.StartsWith("▶ ", StringComparison.Ordinal) == true));
            Assert.Equal(reads, channel.Calls);
            Assert.Contains(panel.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as TextBlock)?.Text == "▶ Song 3 · Artist");
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(previousLanguage);
        }
    }

    [Fact]
    public async Task ConcurrentRefreshDuringContinuationRespectsOrderChangeUnchangedFailureAndOtherPlaylist()
    {
        // Simulates a realistic snapshot-based plugin (like Netease/Kugou) where page 2 can be in-flight
        // concurrently with a manual force refresh on page 1.
        var gate = new SemaphoreSlim(1, 1);
        var snapshots = new Dictionary<string, string[]>
        {
            ["pl-a"] = ["a1", "a2", "a3", "a4"],
            ["pl-b"] = ["b1", "b2", "b3", "b4"]
        };
        var cursors = new Dictionary<string, (string ListId, int Offset)>();
        var page2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePage2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshOrderMode = "changed"; // "changed" | "unchanged" | "fail"
        bool blockNextPage2 = false;

        string NewCursor(string listId, int offset)
        {
            foreach (var kv in cursors)
                if (kv.Value.ListId == listId && kv.Value.Offset == offset)
                    return kv.Key;
            var key = $"{listId}_p_{Guid.NewGuid():N}";
            cursors[key] = (listId, offset);
            return key;
        }

        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>(async (raw, ct) =>
            {
                var req = MusicProtocol.ReadRequest(raw);
                var reply = new Reply(MusicProtocol.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                if (req.Operation == Operation.Hello)
                    return MusicProtocol.Encode(reply with { Provider = "plugin.demo", Capabilities = Capability.Playlists | Capability.Resolve });

                if (req.Operation == Operation.Tracks && req.Cursor != null && req.Value == "pl-a" && blockNextPage2)
                {
                    blockNextPage2 = false;
                    page2Entered.TrySetResult();
                    await releasePage2.Task.WaitAsync(ct);
                }

                await gate.WaitAsync(ct);
                try
                {
                    if (req.Operation == Operation.Tracks)
                    {
                        var listId = req.Value;
                        if (req.Cursor == null && req.Refresh == true)
                        {
                            if (refreshOrderMode == "fail")
                            {
                                // Stale fallback returns existing page 1 with preserved cursor.
                                var existing = snapshots[listId];
                                return MusicProtocol.Encode(reply with
                                {
                                    Songs = existing.Take(2).Select(id => new Song(id, id, "Artist", "", 1000)).ToArray(),
                                    NextCursor = NewCursor(listId, 2)
                                });
                            }
                            if (refreshOrderMode == "changed")
                            {
                                snapshots[listId] = ["x1", "x2", "x3", "x4"];
                                foreach (var old in cursors.Where(kv => kv.Value.ListId == listId).Select(kv => kv.Key).ToArray())
                                    cursors.Remove(old);
                            }
                            var head = snapshots[listId];
                            return MusicProtocol.Encode(reply with
                            {
                                Songs = head.Take(2).Select(id => new Song(id, id, "Artist", "", 1000)).ToArray(),
                                NextCursor = NewCursor(listId, 2)
                            });
                        }

                        int offset = 0;
                        if (req.Cursor != null)
                        {
                            if (!cursors.TryGetValue(req.Cursor, out var pos) || pos.ListId != listId)
                                return MusicProtocol.Encode(reply with { Status = Status.Missing });
                            offset = pos.Offset;
                        }
                        var items = snapshots[listId];
                        var slice = items.Skip(offset).Take(2).Select(id => new Song(id, id, "Artist", "", 1000)).ToArray();
                        var next = offset + slice.Length < items.Length ? NewCursor(listId, offset + slice.Length) : null;
                        return MusicProtocol.Encode(reply with { Songs = slice, NextCursor = next });
                    }
                    return MusicProtocol.Encode(reply);
                }
                finally { gate.Release(); }
            });

        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve), "publisher", "pkg", channel.Object, default);

        // Prime both playlists page 1.
        var pageA1 = await plugin.TracksAsync("pl-a", null, plugin.Generation, default);
        var pageB1 = await plugin.TracksAsync("pl-b", null, plugin.Generation, default);
        Assert.NotNull(pageA1.NextCursor);
        Assert.NotNull(pageB1.NextCursor);

        // Scenario 1: Refresh (order changed) completes while continuation page 2 is in-flight.
        var queueA = pageA1.Items.Select(t => t.ToTrack("")).ToList();
        var trackChangedA = new System.Reactive.Subjects.Subject<Track?>();
        var audioA = new Mock<IAudioService>();
        audioA.SetupGet(a => a.PlaybackContextName).Returns("List A");
        audioA.SetupGet(a => a.PlaybackQueue).Returns(queueA);
        audioA.SetupGet(a => a.PlaybackQueueIndex).Returns(1);
        audioA.SetupGet(a => a.TrackChanged).Returns(trackChangedA);
        audioA.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(t => queueA.Add(t));

        blockNextPage2 = true;
        refreshOrderMode = "changed";
        using var contA = new MusicPluginPanel.PluginPlaylistContinuation(
            plugin, audioA.Object, new Playlist("pl-a", "List A"), pageA1.NextCursor!, plugin.Generation);
        await page2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var refreshedA = await plugin.TracksAsync("pl-a", null, plugin.Generation, default, forceRefresh: true);
        Assert.Equal(new[] { "plugin.demo:x1", "plugin.demo:x2" }, refreshedA.Items.Select(t => t.Id).ToArray());
        releasePage2.SetResult();
        await contA.PendingLoad.WaitAsync(TimeSpan.FromSeconds(5));
        // Old queue must NOT receive any new-order tracks ("x3"/"x4")!
        Assert.Equal(new[] { "plugin.demo:a1", "plugin.demo:a2" }, queueA.Select(t => t.SourceId).ToArray());

        // Playlist B must remain completely unaffected by Playlist A's refresh.
        var pageB2 = await plugin.TracksAsync("pl-b", pageB1.NextCursor, plugin.Generation, default);
        Assert.Equal(new[] { "plugin.demo:b3", "plugin.demo:b4" }, pageB2.Items.Select(t => t.Id).ToArray());

        // Scenario 2: Refresh (order unchanged) while continuation is in-flight -> continues cleanly.
        page2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releasePage2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueSame = refreshedA.Items.Select(t => t.ToTrack("")).ToList();
        var addedSame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioSame = new Mock<IAudioService>();
        audioSame.SetupGet(a => a.PlaybackContextName).Returns("List A");
        audioSame.SetupGet(a => a.PlaybackQueue).Returns(queueSame);
        audioSame.SetupGet(a => a.PlaybackQueueIndex).Returns(1);
        audioSame.SetupGet(a => a.TrackChanged).Returns(new System.Reactive.Subjects.Subject<Track?>());
        audioSame.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(t => { queueSame.Add(t); if (queueSame.Count == 4) addedSame.TrySetResult(); });

        blockNextPage2 = true;
        refreshOrderMode = "unchanged";
        using var contSame = new MusicPluginPanel.PluginPlaylistContinuation(
            plugin, audioSame.Object, new Playlist("pl-a", "List A"), refreshedA.NextCursor!, plugin.Generation);
        await page2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = await plugin.TracksAsync("pl-a", null, plugin.Generation, default, forceRefresh: true);
        releasePage2.SetResult();
        await addedSame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "plugin.demo:x1", "plugin.demo:x2", "plugin.demo:x3", "plugin.demo:x4" },
            queueSame.Select(t => t.SourceId).ToArray());

        // Scenario 3: Refresh fails -> fallback preserves old continuation so old queue continues cleanly.
        page2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releasePage2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueFail = refreshedA.Items.Select(t => t.ToTrack("")).ToList();
        var addedFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioFail = new Mock<IAudioService>();
        audioFail.SetupGet(a => a.PlaybackContextName).Returns("List A");
        audioFail.SetupGet(a => a.PlaybackQueue).Returns(queueFail);
        audioFail.SetupGet(a => a.PlaybackQueueIndex).Returns(1);
        audioFail.SetupGet(a => a.TrackChanged).Returns(new System.Reactive.Subjects.Subject<Track?>());
        audioFail.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(t => { queueFail.Add(t); if (queueFail.Count == 4) addedFail.TrySetResult(); });

        blockNextPage2 = true;
        refreshOrderMode = "fail";
        using var contFail = new MusicPluginPanel.PluginPlaylistContinuation(
            plugin, audioFail.Object, new Playlist("pl-a", "List A"), refreshedA.NextCursor!, plugin.Generation);
        await page2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var fallbackPage = await plugin.TracksAsync("pl-a", null, plugin.Generation, default, forceRefresh: true);
        Assert.Equal(refreshedA.NextCursor, fallbackPage.NextCursor);
        releasePage2.SetResult();
        await addedFail.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "plugin.demo:x1", "plugin.demo:x2", "plugin.demo:x3", "plugin.demo:x4" },
            queueFail.Select(t => t.SourceId).ToArray());
    }

    [AvaloniaFact]
    public async Task AlternatingVirtualAccountsIsolateCacheFilterQueueAndLateReplies()
    {
        var previousLanguage = AppLanguage.Current;
        var currentAccount = "A"; // "A", "B", or ""
        var lateReplyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateRequestEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool delayAccountAPage2 = false;
        bool expireNextRead = false;

        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>(async (raw, _) =>
            {
                var req = MusicProtocol.ReadRequest(raw);
                var reply = new Reply(MusicProtocol.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                if (req.Operation == Operation.Hello)
                    return MusicProtocol.Encode(reply with
                    {
                        Provider = "plugin.demo",
                        Capabilities = Capability.Account | Capability.Playlists | Capability.Resolve
                    });
                if (req.Operation == Operation.Account)
                    return MusicProtocol.Encode(reply with
                    {
                        Account = string.IsNullOrEmpty(currentAccount)
                            ? new(LoginState.SignedOut)
                            : new(LoginState.SignedIn, DisplayName: "Account " + currentAccount, Session: "sess-" + currentAccount)
                    });
                if (req.Operation == Operation.SignOut)
                {
                    currentAccount = "";
                    return MusicProtocol.Encode(reply with { Account = new(LoginState.SignedOut) });
                }
                if (req.Operation == Operation.Playlists)
                {
                    if (expireNextRead)
                    {
                        expireNextRead = false;
                        currentAccount = "";
                        return MusicProtocol.Encode(reply with { Status = Status.SignIn });
                    }
                    return MusicProtocol.Encode(reply with { Lists = [new("list-" + currentAccount, "List " + currentAccount)] });
                }
                if (req.Operation == Operation.Tracks)
                {
                    if (req.Cursor == "cur-a-2" && delayAccountAPage2)
                    {
                        delayAccountAPage2 = false;
                        lateRequestEntered.TrySetResult();
                        // Intentionally ignores CancellationToken to simulate a late plugin response arriving after switch!
                        await lateReplyRelease.Task;
                        return MusicProtocol.Encode(reply with
                        {
                            Songs = [new("a-late", "Alpha Late", "Artist A", "", 1000)]
                        });
                    }
                    if (req.Cursor != null && !req.Cursor.StartsWith("cur-" + currentAccount.ToLowerInvariant(), StringComparison.Ordinal))
                        return MusicProtocol.Encode(reply with { Status = Status.Missing });
                    return MusicProtocol.Encode(reply with
                    {
                        Songs = currentAccount == "A"
                            ? [new("a1", "Alpha One", "Artist A", "", 1000), new("a2", "Alpha Two", "Artist A", "", 1000)]
                            : [new("b1", "Beta One", "Artist B", "", 1000)],
                        NextCursor = currentAccount == "A" ? "cur-a-2" : null
                    });
                }
                return MusicProtocol.Encode(reply);
            });

        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Account | Capability.Playlists | Capability.Resolve,
            "login.example.invalid"), "publisher", "pkg", channel.Object, default);
        var broker = new MusicSourceBroker(plugin);
        var queue = new List<Track>();
        var contextName = string.Empty;
        var trackChanged = new System.Reactive.Subjects.Subject<Track?>();
        var audio = new Mock<IAudioService>();
        audio.Setup(a => a.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((items, _, _, name) =>
            {
                queue.Clear();
                queue.AddRange(items);
                contextName = name ?? string.Empty;
            });
        audio.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(t => queue.Add(t));
        audio.SetupGet(a => a.PlaybackContextName).Returns(() => contextName);
        audio.SetupGet(a => a.PlaybackQueue).Returns(() => queue);
        audio.SetupGet(a => a.PlaybackQueueIndex).Returns(() => Math.Max(0, queue.Count - 1));
        audio.SetupGet(a => a.TrackChanged).Returns(trackChanged);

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

            // 1. Account A signs in, loads list, filters, starts queue (with delayed page 2 continuation in-flight!).
            Click("Account");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            var genA = plugin.Generation;

            Click("Playlists");
            Click("List A");
            var filterA = Assert.Single(panel.GetVisualDescendants().OfType<TextBox>());
            filterA.Text = "Alpha";
            Dispatcher.UIThread.RunJobs();

            delayAccountAPage2 = true;
            Click("▶ Alpha One · Artist A");
            await lateRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pendingLoad = panel.PendingContinuation;
            Assert.False(pendingLoad.IsCompleted);
            var lateExchange = Assert.IsAssignableFrom<Task>(channel.Invocations.Last().ReturnValue);

            // 2. Account A signs out -> Account B signs in!
            currentAccount = "B";
            var acctB = await plugin.AccountAsync(Operation.Account, default);
            Assert.Equal("sess-B", acctB.Session);
            Assert.NotEqual(genA, plugin.Generation);
            Dispatcher.UIThread.RunJobs();

            // Release Account A's late page-2 response AFTER Account B is active!
            lateReplyRelease.SetResult();
            await Task.WhenAll(pendingLoad, lateExchange).WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();

            // Late response from Account A must NOT write to playback queue or Account B's UI!
            Assert.DoesNotContain(queue, t => t.SourceId == "plugin.demo:a-late");
            Assert.Empty(panel.GetVisualDescendants().OfType<TextBox>()); // Filter box was cleared on session switch!

            // Account A's old cursor cannot be used under Account B's generation or old generation.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.TracksAsync("list-A", "cur-a-2", genA, default));
            await Assert.ThrowsAsync<PluginLibraryException>(() => plugin.TracksAsync("list-B", "cur-a-2", plugin.Generation, default));

            // Account B loads its own playlist cleanly.
            Click("Playlists");
            Click("List B");
            Assert.Contains(panel.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as TextBlock)?.Text == "▶ Beta One · Artist B");
            Assert.DoesNotContain(panel.GetVisualDescendants().OfType<Button>(),
                b => ((b.Content as TextBlock)?.Text ?? "").Contains("Alpha"));

            // 3. Authorization expiry during read invalidates Account B and prompts re-login.
            expireNextRead = true;
            Click("← Playlists");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(panel.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as TextBlock)?.Text == "Scan to sign in");
        }
        finally
        {
            lateReplyRelease.TrySetResult();
            window.Close();
            AppLanguage.Apply(previousLanguage);
        }
    }

    [AvaloniaFact]
    public async Task TracksBrowsePreservesScrollAndFilterAcrossCancelRetryAndDuplicatePage()
    {
        var previousLanguage = AppLanguage.Current;
        var page2Blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = "block"; // "block" -> "unavailable" -> "duplicate_overlap"

        var channel = new Mock<IMusicChannel>();
        channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<byte[], CancellationToken>(async (raw, ct) =>
            {
                var req = MusicProtocol.ReadRequest(raw);
                var reply = new Reply(MusicProtocol.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                if (req.Operation == Operation.Hello)
                    return MusicProtocol.Encode(reply with { Provider = "plugin.demo", Capabilities = Capability.Playlists | Capability.Resolve });
                if (req.Operation == Operation.Playlists)
                    return MusicProtocol.Encode(reply with { Lists = [new("pl1", "Scroll List")] });
                if (req.Operation == Operation.Tracks && req.Cursor == null)
                {
                    if (req.Refresh == true && mode == "block_refresh")
                    {
                        page2Blocked.TrySetResult();
                        await page2Release.Task.WaitAsync(ct);
                    }
                    var rows = Enumerable.Range(1, 20).Select(i => new Song($"s{i}", $"Track {i:D2}", "Artist", "", 1000)).ToArray();
                    return MusicProtocol.Encode(reply with { Songs = rows, NextCursor = "p2" });
                }
                if (req.Operation == Operation.Tracks && req.Cursor == "p2")
                {
                    if (mode == "block")
                    {
                        page2Blocked.TrySetResult();
                        await page2Release.Task.WaitAsync(ct);
                    }
                    if (mode == "unavailable")
                        return MusicProtocol.Encode(reply with { Status = Status.Unavailable });
                    // Returns 1 duplicate of s20 plus 2 brand-new tracks to verify no duplicate append on retry!
                    return MusicProtocol.Encode(reply with
                    {
                        Songs = [new("s20", "Track 20", "Artist", "", 1000), new("s21", "Track 21", "Artist", "", 1000), new("s22", "Track 22", "Artist", "", 1000)],
                        NextCursor = null
                    });
                }
                return MusicProtocol.Encode(reply);
            });

        var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
            "media.example.invalid", Capability.Playlists | Capability.Resolve), "publisher", "pkg", channel.Object, default);
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        var panel = new MusicPluginPanel(new MusicSourceBroker(plugin), Mock.Of<IAudioService>());
        var scroller = new ScrollViewer { Content = panel, Height = 240, Width = 380 };
        var window = new Window { Content = scroller, Width = 400, Height = 260 };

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
            Click("Scroll List");
            var filterBox = Assert.Single(panel.GetVisualDescendants().OfType<TextBox>());
            filterBox.Text = "Track 2";
            Dispatcher.UIThread.RunJobs();
            void PumpLayout()
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.ApplicationIdle);
            }

            // Clear filter briefly to have a tall scrollable list, then scroll down.
            filterBox.Text = "Track";
            Dispatcher.UIThread.RunJobs();
            PumpLayout();
            scroller.Offset = new Avalonia.Vector(0, 180);
            PumpLayout();
            var savedY = scroller.Offset.Y;
            Assert.True(savedY > 0, $"Expected scroll Y > 0, Extent={scroller.Extent}, Viewport={scroller.Viewport}");

            // 1. Cancel during Load more restores loaded list, filter, and scroll offset.
            mode = "block";
            Click("Load more");
            await page2Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click("Cancel");
            await Task.Delay(30);
            PumpLayout();
            Assert.Equal("Track", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);
            Assert.Equal(20, panel.GetVisualDescendants().OfType<Button>().Count(b => ((b.Content as TextBlock)?.Text ?? "").StartsWith("▶ ", StringComparison.Ordinal)));
            Assert.True(scroller.Offset.Y > 0);

            // 2. Cancel during Refresh restores loaded list, filter, and scroll offset.
            page2Blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mode = "block_refresh";
            Click("Refresh");
            await page2Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click("Cancel");
            await Task.Delay(30);
            PumpLayout();
            Assert.Equal("Track", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);
            Assert.Equal(20, panel.GetVisualDescendants().OfType<Button>().Count(b => ((b.Content as TextBlock)?.Text ?? "").StartsWith("▶ ", StringComparison.Ordinal)));
            Assert.True(scroller.Offset.Y > 0);

            // 3. Transient failure on Load more preserves loaded list & filter, offers Retry loading more.
            mode = "unavailable";
            Click("Load more");
            await Task.Delay(30);
            PumpLayout();
            Assert.Equal("Track", Assert.Single(panel.GetVisualDescendants().OfType<TextBox>()).Text);
            Assert.Contains(panel.GetVisualDescendants().OfType<Button>(), b => (b.Content as TextBlock)?.Text == "Retry loading more");
            Assert.True(scroller.Offset.Y > 0);

            // 4. Retry succeeds with overlapping duplicate s20 -> appends only s21 & s22 (total 22, zero duplicates).
            mode = "duplicate_overlap";
            Click("Retry loading more");
            await Task.Delay(30);
            PumpLayout();
            var titles = panel.GetVisualDescendants().OfType<Button>()
                .Select(b => (b.Content as TextBlock)?.Text ?? string.Empty)
                .Where(t => t.StartsWith("▶ ", StringComparison.Ordinal))
                .ToArray();
            Assert.Equal(22, titles.Length);
            Assert.Equal(22, titles.Distinct().Count());
            Assert.Contains("▶ Track 21 · Artist", titles);
            Assert.Contains("▶ Track 22 · Artist", titles);
            Assert.True(scroller.Offset.Y > 0);
        }
        finally
        {
            page2Release.TrySetResult();
            window.Close();
            app.Styles.Remove(theme);
            AppLanguage.Apply(previousLanguage);
        }
    }

    [Fact]
    public async Task LargePlaylistStress_500_1000_3000_ManualAndAutoContinuation()
    {
        var reportLines = new List<string>();
        foreach (var rawCount in new[] { 500, 1000, 3000 })
        {
            // Build raw upstream ID list with: missing details (every 23rd), scattered duplicates (every 37th),
            // and a whole-page duplicate block (50 repeated IDs after index 150).
            var rawIds = new List<int>(rawCount + 80);
            var missingSet = new HashSet<int>();
            var expectedUnique = new List<string>(rawCount);
            var seenExpected = new HashSet<int>();
            for (int i = 1; i <= rawCount; i++)
            {
                rawIds.Add(i);
                if (i % 23 == 0) missingSet.Add(i);
                else if (seenExpected.Add(i)) expectedUnique.Add($"plugin.demo:t{i}");

                if (i % 37 == 0) rawIds.Add(i); // scattered duplicate
                if (i == 150)
                {
                    for (int dup = 101; dup <= 150; dup++)
                        rawIds.Add(dup); // whole-page duplicate block (50 IDs)
                }
            }

            // Deduped + missing-filtered upstream sequence (simulating out-of-order batch replies & one forced whole-page duplicate page)
            var dedupSource = new List<int>();
            var seenSource = new HashSet<int>();
            foreach (var id in rawIds)
                if (seenSource.Add(id)) dedupSource.Add(id);

            // Partition into pages of 50 valid songs, injecting 1 literal whole-page duplicate after page 2!
            var validSongs = dedupSource.Where(id => !missingSet.Contains(id))
                .Select(id => new Song($"t{id}", $"Track {id}", "Artist", "Album", 200_000))
                .ToArray();
            var pages = new List<Song[]>();
            for (int off = 0; off < validSongs.Length; off += 50)
            {
                var slice = validSongs.Skip(off).Take(50).ToArray();
                pages.Add(slice);
                if (pages.Count == 2)
                    pages.Add(slice.ToArray()); // Literal whole-page duplicate!
            }

            var channel = new Mock<IMusicChannel>();
            channel.Setup(c => c.ExchangeAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
                .Returns<byte[], CancellationToken>((raw, _) =>
                {
                    var req = MusicProtocol.ReadRequest(raw);
                    var reply = new Reply(MusicProtocol.Version, req.RequestId, req.Generation, req.Operation, Status.Ok);
                    if (req.Operation == Operation.Hello)
                        return Task.FromResult(MusicProtocol.Encode(reply with { Provider = "plugin.demo", Capabilities = Capability.Playlists | Capability.Resolve }));
                    int pageIdx = req.Cursor == null ? 0 : int.Parse(req.Cursor, System.Globalization.CultureInfo.InvariantCulture);
                    var items = pageIdx < pages.Count ? pages[pageIdx] : [];
                    var next = pageIdx + 1 < pages.Count ? (pageIdx + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                    return Task.FromResult(MusicProtocol.Encode(reply with { Songs = items, NextCursor = next }));
                });

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var memBefore = GC.GetTotalMemory(true);
            long peakMem = memBefore;

            var plugin = await PluginMusicProvider.ConnectAsync(new("plugin.demo", "Demo", "publisher", "pkg",
                "media.example.invalid", Capability.Playlists | Capability.Resolve), "publisher", "pkg", channel.Object, default);

            // 1. Manual pagination with host deduplication across all pages.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var firstPage = await plugin.TracksAsync("big", null, plugin.Generation, default);
            var firstPageMs = sw.Elapsed.TotalMilliseconds;
            var collected = new List<OnlineTrack>(firstPage.Items);
            var seenManual = new HashSet<string>(collected.Select(t => t.Id), StringComparer.Ordinal);
            var pageDurations = new List<double>();
            string? cursor = firstPage.NextCursor;
            while (cursor != null)
            {
                sw.Restart();
                var next = await plugin.TracksAsync("big", cursor, plugin.Generation, default);
                pageDurations.Add(sw.Elapsed.TotalMilliseconds);
                foreach (var item in next.Items)
                    if (seenManual.Add(item.Id)) collected.Add(item);
                peakMem = Math.Max(peakMem, GC.GetTotalMemory(false));
                cursor = next.NextCursor;
            }
            Assert.Equal(expectedUnique, collected.Select(t => t.Id).ToList());

            // 2. Auto-continuation verified against MaxExtraPages = 20 cap (including skipping the injected whole-page duplicate!).
            var queue = firstPage.Items.Select(t => t.ToTrack("")).ToList();
            var trackChanged = new System.Reactive.Subjects.Subject<Track?>();
            var queueIndex = 0;
            var audio = new Mock<IAudioService>();
            audio.SetupGet(a => a.PlaybackContextName).Returns("Big List");
            audio.SetupGet(a => a.PlaybackQueue).Returns(() => queue);
            audio.SetupGet(a => a.PlaybackQueueIndex).Returns(() => queueIndex);
            audio.SetupGet(a => a.TrackChanged).Returns(trackChanged);
            audio.Setup(a => a.AddToQueue(It.IsAny<Track>())).Callback<Track>(t => queue.Add(t));

            using (var cont = new MusicPluginPanel.PluginPlaylistContinuation(
                plugin, audio.Object, new Playlist("big", "Big List"), firstPage.NextCursor!, plugin.Generation))
            {
                for (int step = 0; step < 30; step++)
                {
                    queueIndex = Math.Max(0, queue.Count - 1);
                    trackChanged.OnNext(queue[queueIndex]);
                    await Task.Delay(5);
                }
            }
            // Note: 1 initial page + up to 20 extra page fetches (1 of which is a whole-page duplicate skipped without adding tracks -> max 20 * 50 = 1000 unique tracks).
            var expectedAutoCap = Math.Min(expectedUnique.Count, 20 * 50);
            Assert.Equal(expectedAutoCap, queue.Count);
            Assert.Equal(expectedUnique.Take(expectedAutoCap).ToList(), queue.Select(t => t.SourceId!).ToList());

            plugin.Revoke();
            collected.Clear();
            queue.Clear();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var memAfter = GC.GetTotalMemory(true);
            var avgPageMs = pageDurations.Count > 0 ? pageDurations.Average() : 0;
            var maxPageMs = pageDurations.Count > 0 ? pageDurations.Max() : 0;
            reportLines.Add($"size={rawCount} expectedUnique={expectedUnique.Count} pages={pages.Count} firstPageMs={firstPageMs:F2} avgPageMs={avgPageMs:F2} maxPageMs={maxPageMs:F2} autoCap={expectedAutoCap} memBeforeKB={memBefore / 1024} peakMemKB={peakMem / 1024} memAfterCloseKB={memAfter / 1024}");
        }

        var logDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "release", "night-1228");
        Directory.CreateDirectory(logDir);
        File.WriteAllLines(Path.Combine(logDir, "a4-stress.log"), reportLines);
    }
}
