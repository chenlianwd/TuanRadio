using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Core.Tests;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;
using ReactiveUI;
using Xunit;
using PlaylistViewModel = AIRadio.Desktop.ViewModels.PlaylistViewModel;

namespace AIRadio.Desktop.Tests;

public class PlaylistViewModelTests
{
    [Fact]
    public async Task RecentMusic_ReplayingSameRowDoesNotReuseResolvedAddress()
    {
        var (vm, audio, _) = CreateVm();
        using var lifetime = vm;
        var requests = new List<Track>();
        audio.Setup(a => a.PlayOneShot(It.IsAny<Track>(), It.IsAny<string>()))
            .Callback<Track, string>((track, _) =>
            {
                requests.Add(track);
                if (requests.Count == 1) track.FilePath = "https://example.invalid/old";
            });
        var row = new Track { SourceId = "audius:1", Title = "Example" };
        await vm.PlayRecentCommand.Execute(row);
        await vm.PlayRecentCommand.Execute(row);
        Assert.Equal(2, requests.Count);
        Assert.Empty(requests[1].FilePath);
        Assert.Equal("audius:1", requests[1].SourceId);
        var removed = new Track { FilePath = "removed.mp3" };
        await vm.PlayRecentCommand.Execute(removed);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task RecentMusic_UsesImportedFileAndClearsOnlyAfterConfirmation()
    {
        var folder = Directory.CreateTempSubdirectory("recent-desktop-");
        try
        {
            var history = new RecentMusicHistory(new FixedAppPaths(folder.FullName));
            using var audio = new AudioService(Mock.Of<IPlaybackEngine>(), new NullTtsOutput()) { RecentMusic = history };
            using var vm = new PlaylistViewModel(audio, Mock.Of<IMusicSearchService>(), Path.Combine(folder.FullName, "playlist.json"));
            var song = new Track { Title = "Demo", FilePath = Path.Combine(folder.FullName, "demo.mp3") };
            vm.Tracks.Add(song);
            vm.Favorites.Add(song);
            history.Record(song);
            vm.TabIndex = 1;
            await vm.SetFavoriteSubTabCommand.Execute(2);
            await vm.RefreshRecentAsync();
            Assert.Same(song, Assert.Single(vm.RecentTracks));
            await vm.PlayRecentCommand.Execute(song);
            Assert.Same(song, audio.CurrentTrack);
            await vm.ClearRecentCommand.Execute();
            Assert.True(vm.ConfirmRecentClear);
            await vm.CancelRecentClearCommand.Execute();
            Assert.Single(await history.ReadAsync());
            await vm.ClearRecentCommand.Execute();
            await vm.ClearRecentCommand.Execute();
            Assert.Empty(vm.RecentTracks);
            Assert.Single(vm.Favorites);
            Assert.Same(song, audio.CurrentTrack);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task BatchRematch_SavesReviewedEditionInSelectedPlaylistAndFavorites()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());
        var broker = new Mock<IMusicSourceBroker>();
        var path = CreateTempPlaylistFile();
        using var vm = new PlaylistViewModel(audio.Object, broker.Object, path);
        var original = new OnlineTrack { Id = "kugou:old", Title = "Song", Artist = "Singer", DurationMs = 180000 }.ToTrack("");
        vm.Tracks.Add(original);
        vm.Tracks.Add(new OnlineTrack { Id = "kugou:outside", Title = "Outside" }.ToTrack(""));
        await vm.ToggleFavoriteCommand.Execute(original);
        vm.SyncedPlaylists.Add(new() { Id = "one", Name = "List", ProviderId = "kugou", RemoteId = "remote", TrackSourceIds = [original.Id] });
        vm.SelectedSyncedPlaylist = vm.SyncedPlaylists[0];
        var choice = new OnlineTrack { Id = "plugin.example:one", Title = "Song", Artist = "Singer", DurationMs = 182000 };
        broker.Setup(x => x.SearchAcrossProvidersWithReportAsync("Song Singer", 10, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome([choice], []));
        broker.Setup(x => x.ResolveTrackAsync(It.IsAny<OnlineTrack>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolveTrackResult("https://example.invalid/temporary", new("plugin.example", "one"),
                "Example", new Dictionary<string, string>()));
        Assert.Contains("1", vm.BatchRematchLabel);
        using var batch = Assert.IsType<BatchRematch>(vm.CreateBatchRematch());
        var row = Assert.Single(batch.Rows);
        await batch.SearchAsync();
        Assert.Null(row.Selected);
        batch.SelectRecommended();
        Assert.Same(choice, row.Selected);
        await batch.SaveAsync();
        Assert.True(row.Saved, batch.Status);
        Assert.Same(original, vm.Tracks[0]);
        audio.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Once);
        Assert.DoesNotContain("temporary", await File.ReadAllTextAsync(path));
        var (loaded, _, _) = CreateVm(path);
        using (loaded)
        {
            await loaded.LoadAsync();
            Assert.Equal(2, loaded.Favorites.Count);
            Assert.Equal(new[] { "kugou:old", "plugin.example:one" }, Assert.Single(loaded.SyncedPlaylists).TrackSourceIds);
        }
    }

    [Fact]
    public async Task Rematch_PreservesOriginalAndSavesOnlyChosenEditionOnce()
    {
        var path = CreateTempPlaylistFile();
        var (vm, audio, search) = CreateVm(path);
        using (vm)
        {
            var original = new OnlineTrack { Id = "kugou:old", Title = "Song", Artist = "Singer", DurationMs = 180000 }.ToTrack("");
            original.ProviderMetadata["album_id"] = "old-album";
            vm.Tracks.Add(original);
            await vm.ToggleFavoriteCommand.Execute(original);
            vm.SyncedPlaylists.Add(new() { Id = "one", Name = "List", ProviderId = "kugou", RemoteId = "remote", TrackSourceIds = [original.Id] });
            vm.SelectedSyncedPlaylist = vm.SyncedPlaylists[0];
            var choice = new OnlineTrack { Id = "plugin.example:one", Title = "Song", Artist = "Singer", DurationMs = 182000 };
            search.Setup(x => x.SearchAsync("Song Singer", 20, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<OnlineTrack> {
                    new() { Id = "kugou:old", Title = "Song" },
                    new() { Id = "audius:other", Title = "Song", Artist = "Other", DurationMs = 180000 },
                    new() { Id = "plugin.example:live", Title = "Song", Artist = "Singer", DurationMs = 240000 },
                    choice
                });
            search.Setup(x => x.GetPlayUrlAsync(choice.Id)).ReturnsAsync("https://example.invalid/temporary");
            await vm.RematchAsync(original);
            Assert.True(vm.IsRematching);
            Assert.Equal(3, vm.SearchResults.Count);
            Assert.Same(choice, vm.SearchResults[0]);
            Assert.Contains("3", vm.SearchStatusMessage);
            Assert.Single(vm.Tracks);
            search.Verify(x => x.GetPlayUrlAsync(It.IsAny<string>()), Times.Never);
            await vm.SaveEditionCommand.Execute(choice);
            await vm.SaveEditionCommand.Execute(choice);
            Assert.Equal(2, vm.Favorites.Count);
            Assert.Equal(2, vm.VisibleLibraryTracks.Count);
            Assert.Same(original, vm.Tracks[0]);
            Assert.Equal("old-album", original.ProviderMetadata["album_id"]);
            audio.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Once);
            vm.EndRematch();
            Assert.Empty(vm.SearchResults);
        }
        Assert.DoesNotContain("temporary", await File.ReadAllTextAsync(path));
        var (loaded, _, _) = CreateVm(path);
        using (loaded)
        {
            await loaded.LoadAsync();
            Assert.Equal(2, loaded.Favorites.Count);
            Assert.Equal(new[] { "kugou:old", "plugin.example:one" }, Assert.Single(loaded.SyncedPlaylists).TrackSourceIds);
        }
    }

    [Theory]
    [InlineData("local:one", "Song")]
    [InlineData("plugin.example:one", "Song")]
    [InlineData("netease:old", "https://stale.invalid/?key=private")]
    [InlineData("kugou:old", "netease:secret")]
    [InlineData("migu:old", "  ")]
    public void Rematch_OnlyOffersRetiredSongsWithUsableTitles(string sourceId, string title)
        => Assert.False(new Track { SourceId = sourceId, Title = title }.CanRematch);

    [Fact]
    public async Task Rematch_ClosingDuringResolutionCannotSaveLateResult()
    {
        var (vm, _, search) = CreateVm();
        using (vm)
        {
            var original = new OnlineTrack { Id = "netease:1", Title = "Song" }.ToTrack("");
            vm.Tracks.Add(original);
            var choice = new OnlineTrack { Id = "audius:song", Title = "Song" };
            search.Setup(x => x.SearchAsync("Song", 20, It.IsAny<CancellationToken>())).ReturnsAsync(new List<OnlineTrack> { choice });
            var delayed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            search.Setup(x => x.GetPlayUrlAsync(choice.Id)).Returns(delayed.Task);
            await vm.RematchAsync(original);
            var save = vm.SaveEditionCommand.Execute(choice).ToTask();
            vm.EndRematch();
            delayed.SetResult("https://example.invalid/late");
            await save;
            Assert.Same(original, Assert.Single(vm.Tracks));
            Assert.Empty(vm.Favorites);
        }
    }

    [Fact]
    public async Task DeferredSlowSearch_CannotOverwriteNewerSearch()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());
        var broker = new Mock<IMusicSourceBroker>();
        var late = new TaskCompletionSource<SearchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.Setup(x => x.SearchAcrossProvidersWithReportAsync("first", 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome(new List<OnlineTrack>(), Array.Empty<SourceSearchStatus>()));
        broker.Setup(x => x.SearchSlowWithReportAsync("first", 20, It.IsAny<CancellationToken>()))
            .Returns(late.Task);
        broker.Setup(x => x.SearchAcrossProvidersWithReportAsync("second", 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome(new List<OnlineTrack>
            {
                new() { Id = "fast:second", Title = "Second song" }
            }, Array.Empty<SourceSearchStatus>()));
        using var vm = new PlaylistViewModel(audio.Object, broker.Object, CreateTempPlaylistFile());

        vm.SearchText = "first";
        await vm.SearchCommand.Execute();
        vm.SearchText = "second";
        await vm.SearchCommand.Execute();
        late.SetResult(new SearchOutcome(new List<OnlineTrack>
        {
            new() { Id = "slow:first", Title = "Old song" }
        }, Array.Empty<SourceSearchStatus>()));
        await Task.Delay(50);

        Assert.Equal("fast:second", Assert.Single(vm.SearchResults).Id);
        Assert.Contains("Second", vm.SearchResults[0].Title);
    }

    [Fact]
    public async Task DeferredSlowSearch_QueryEditCancelsPendingResult()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());
        var broker = new Mock<IMusicSourceBroker>();
        var late = new TaskCompletionSource<SearchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.Setup(x => x.SearchAcrossProvidersWithReportAsync("first", 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome(new List<OnlineTrack>(), Array.Empty<SourceSearchStatus>()));
        broker.Setup(x => x.SearchSlowWithReportAsync("first", 20, It.IsAny<CancellationToken>()))
            .Returns(late.Task);
        using var vm = new PlaylistViewModel(audio.Object, broker.Object, CreateTempPlaylistFile());

        vm.SearchText = "first";
        await vm.SearchCommand.Execute();
        vm.SearchText = "edited";
        Assert.Contains("搜索词已更改", vm.SearchStatusMessage);
        late.SetResult(new SearchOutcome(new List<OnlineTrack>
        {
            new() { Id = "slow:first", Title = "Old song" }
        }, Array.Empty<SourceSearchStatus>()));
        await Task.Delay(50);

        Assert.Empty(vm.SearchResults);
        Assert.Contains("搜索词已更改", vm.SearchStatusMessage);
    }

    [Fact]
    public async Task SearchRetry_UsesSameQueryAndClearsAfterSuccessOrEdit()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());
        var broker = new Mock<IMusicSourceBroker>();
        var timeout = new SearchOutcome([], [new SourceSearchStatus("Fast", "timeout", 0, null)]);
        broker.SetupSequence(x => x.SearchAcrossProvidersWithReportAsync("song", 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(timeout)
            .ReturnsAsync(new SearchOutcome([new OnlineTrack { Id = "fast:1", Title = "Song" }],
                [new SourceSearchStatus("Fast", "ok", 1, null)]))
            .ReturnsAsync(timeout);
        broker.Setup(x => x.SearchSlowWithReportAsync("song", 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome([], []));
        using var vm = new PlaylistViewModel(audio.Object, broker.Object, CreateTempPlaylistFile());
        vm.SearchText = "song";
        await vm.SearchCommand.Execute();
        Assert.Contains("搜索未完成", vm.SearchStatusMessage);
        Assert.Equal("重试", vm.SearchButtonText);
        await vm.SearchCommand.Execute();
        Assert.Equal("fast:1", Assert.Single(vm.SearchResults).Id);
        Assert.Equal("搜索", vm.SearchButtonText);
        await vm.SearchCommand.Execute();
        Assert.Equal("重试", vm.SearchButtonText);
        vm.SearchText = "other";
        Assert.Equal("搜索", vm.SearchButtonText);
        Assert.DoesNotContain("Fast", vm.SearchStatusMessage);
    }

    [Fact]
    public async Task DeferredSlowSearch_PreservesFastSourceDiagnostics()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());
        var broker = new Mock<IMusicSourceBroker>();
        broker.Setup(x => x.SearchAcrossProvidersWithReportAsync("song", 20, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome(new List<OnlineTrack>(),
                new[] { new SourceSearchStatus("Fast", "failed", 0, "offline") }));
        broker.Setup(x => x.SearchSlowWithReportAsync("song", 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchOutcome(new List<OnlineTrack>
            {
                new() { Id = "slow:1", Title = "Song" }
            }, new[] { new SourceSearchStatus("YouTube", "ok", 1, null) }));
        using var vm = new PlaylistViewModel(audio.Object, broker.Object, CreateTempPlaylistFile());

        vm.SearchText = "song";
        await vm.SearchCommand.Execute();

        Assert.Equal("slow:1", Assert.Single(vm.SearchResults).Id);
        Assert.Contains("Fast暂时不可用", vm.SearchStatusMessage);
        Assert.DoesNotContain("offline", vm.SearchStatusMessage);
        Assert.Equal("重试", vm.SearchButtonText);
        Assert.Contains("YouTube成功1条", vm.SearchStatusMessage);
        broker.Raise(x => x.ProviderConfigurationChanged += null, EventArgs.Empty);
        Assert.Equal("搜索", vm.SearchButtonText);
        Assert.Contains("音源已更改", vm.SearchStatusMessage);
    }

    private static (PlaylistViewModel vm, Mock<IAudioService> audioMock, Mock<IMusicSearchService> searchMock)
        CreateVm(string? playlistFile = null, Func<string, string, Task>? writeAllTextAsync = null)
    {
        var audioMock = new Mock<IAudioService>();
        audioMock.Setup(x => x.TrackEnded).Returns(new System.Reactive.Subjects.Subject<Track?>());
        audioMock.Setup(x => x.TrackChanged).Returns(new System.Reactive.Subjects.Subject<Track?>());
        audioMock.Setup(x => x.StateChanged).Returns(new System.Reactive.Subjects.Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());

        var searchMock = new Mock<IMusicSearchService>();
        // VM 现走带 token 的三参重载；Moq 不透传默认接口实现，两个重载都要兜底
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new List<OnlineTrack>());
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack>());

        var vm = new PlaylistViewModel(
            audioMock.Object,
            searchMock.Object,
            playlistFile ?? CreateTempPlaylistFile(),
            writeAllTextAsync);
        return (vm, audioMock, searchMock);
    }

    [Theory]
    [InlineData("网易云音乐", "ok", 20, null, null, "网易云音乐成功20条")]
    [InlineData("网易云音乐", "ok", 20, "试听或失效片段，已过滤", null, "网易云音乐搜到20条(试听或失效片段，已过滤)")]
    [InlineData("YouTube", "timeout", 0, null, "超时(30s)", "YouTube响应超时，请重试或切换音源")]
    [InlineData("酷我音乐", "failed", 0, null, "连接被拒绝", "酷我音乐暂时不可用，请检查网络后重试或切换音源")]
    public void FormatSourceStatus_CoversOkNoteTimeoutAndFailure(
        string name, string status, int count, string? note, string? error, string expected)
    {
        var entry = new SourceSearchStatus(name, status, count, error, note);

        Assert.Equal(expected, PlaylistViewModel.FormatSourceStatus(entry));
    }

    // 风控那条按这一端有没有「滑块验证」入口指路：安卓设置页没有这个按钮，就不让人去找
    [Fact]
    public void FormatSourceStatus_RiskControlPointsToCaptchaEntryOnlyWhenPresent()
    {
        var entry = new SourceSearchStatus("酷狗音乐", "failed", 0, null, null, MusicSourceFailureKind.RiskControl);
        AppLanguage.Apply("zh");
        try
        {
            Assert.Equal("酷狗音乐触发风控验证，请到设置点击「滑块验证」；播放时会尝试自动弹出验证页",
                PlaylistViewModel.FormatSourceStatus(entry));
            Assert.Equal("酷狗音乐触发了风控验证，暂时用不了，过一会儿再试",
                SourceStatusText.Format(entry, hasCaptchaEntry: false));

            AppLanguage.Apply("en");

            Assert.Equal("Kugou Music triggered a captcha check and can't be used right now; try again later",
                SourceStatusText.Format(entry, hasCaptchaEntry: false));
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    // Temp directories are created per-test and not cleaned up (M45).
    // OS temp cleanup handles them; for CI, consider adding IDisposable with cleanup.
    private static string CreateTempPlaylistFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "playlist.json");
    }

    [Fact]
    public async Task LanguageChange_RelocalizesExistingActionStatus()
    {
        var (vm, _, search) = CreateVm();
        using (vm)
        {
            var online = new OnlineTrack
            {
                Id = "source:status-localization",
                Title = "Test Track",
                Artist = "Artist"
            };
            search.Setup(x => x.GetPlayUrlAsync(online.Id))
                .ReturnsAsync("https://example.com/test.mp3");

            try
            {
                await vm.AddOnlineCommand.Execute(online);
                Assert.Contains("已添加", vm.SearchStatusMessage);

                AppLanguage.Apply("en");

                Assert.Equal("Added \"Test Track\".", vm.SearchStatusMessage);
            }
            finally
            {
                AppLanguage.Apply("zh");
            }
        }
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("未知")]
    [InlineData("Unknown artist")]
    [InlineData("未知艺术家")]
    [InlineData("")]
    public void DisplayArtist_TreatsLegacyPlaceholdersAsLocalized(string stored)
    {
        var track = new Track { Id = "placeholder-artist", Title = "T", Artist = stored };
        try
        {
            AppLanguage.Apply("en");
            Assert.Equal("Unknown artist", track.DisplayArtist);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public void InitialTabIndex_IsZero()
    {
        var (vm, _, _) = CreateVm();
        Assert.Equal(0, vm.TabIndex);
    }

    [Fact]
    public void ShowPlaylistCommand_SetsTabIndexToZero()
    {
        var (vm, _, _) = CreateVm();
        vm.TabIndex = 1;
        vm.ShowPlaylistCommand.Execute().Subscribe();
        Assert.Equal(0, vm.TabIndex);
    }

    [Fact]
    public void ShowFavoritesCommand_SetsTabIndexToOne()
    {
        var (vm, _, _) = CreateVm();
        vm.ShowFavoritesCommand.Execute().Subscribe();
        Assert.Equal(1, vm.TabIndex);
    }

    [Fact]
    public Task ToggleFavorite_AddsToFavoritesWhenTrue()
    {
        var (vm, _, _) = CreateVm();
        var track = new Track { Id = "toggle-test-1", Title = "Test", Artist = "Me" };

        vm.Tracks.Add(track);
        vm.ToggleFavoriteCommand.Execute(track).Subscribe();

        Assert.True(track.IsFavorite);
        Assert.Contains(track, vm.Favorites);
        return Task.CompletedTask;
    }

    [Fact]
    public Task ToggleFavorite_RemovesFromFavoritesWhenFalse()
    {
        var (vm, _, _) = CreateVm();
        var track = new Track { Id = "toggle-test-2", Title = "Test", Artist = "Me" };
        vm.Tracks.Add(track);
        vm.ToggleFavoriteCommand.Execute(track).Subscribe(); // add first

        vm.ToggleFavoriteCommand.Execute(track).Subscribe(); // then remove

        Assert.False(track.IsFavorite);
        Assert.DoesNotContain(track, vm.Favorites);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ToggleFavorite_PersistsFavoriteIds()
    {
        var playlistFile = CreateTempPlaylistFile();
        var (vm, _, _) = CreateVm(playlistFile);
        var track = new Track
        {
            Id = "netease:ugly",
            Title = "丑八怪",
            Artist = "薛之谦",
            FilePath = "http://example.com/ugly.mp3",
            SourceId = "netease:ugly"
        };

        vm.Tracks.Add(track);
        vm.ToggleFavoriteCommand.Execute(track).Subscribe();
        // 保存是 fire-and-forget：轮询等待文件写入并包含预期内容，捕获写盘过程中的临时文件锁
        string saved = string.Empty;
        for (var waited = 0; waited < 50; waited++)
        {
            try
            {
                if (File.Exists(playlistFile))
                {
                    saved = await File.ReadAllTextAsync(playlistFile);
                    if (saved.Contains("\"FavoriteIds\"") && saved.Contains("netease:ugly"))
                        break;
                }
            }
            catch (IOException)
            {
                // File.Move/WriteAllTextAsync 临时占用的文件锁，稍候重试
            }
            await Task.Delay(100);
        }
        Assert.Contains("\"FavoriteIds\"", saved);
        Assert.Contains("netease:ugly", saved);
        // v3：在线曲目持久化稳定 Provider 身份与解析参数，不落盘临时播放直链
        using var doc = JsonDocument.Parse(saved);
        Assert.Equal(3, doc.RootElement.GetProperty("Version").GetInt32());
        var savedTrack = doc.RootElement.GetProperty("Tracks")[0];
        Assert.Equal("netease", savedTrack.GetProperty("Provider").GetProperty("ProviderId").GetString());
        Assert.Equal("ugly", savedTrack.GetProperty("Provider").GetProperty("TrackId").GetString());
        Assert.DoesNotContain("http://example.com/ugly.mp3", saved);
    }

    [Fact]
    public async Task LoadAsync_V1OnlineTrack_DropsStaleUrlAndKeepsIdentity()
    {
        var playlistFile = CreateTempPlaylistFile();
        await File.WriteAllTextAsync(playlistFile,
            """
            {
              "Tracks": [
                {
                  "Id": "netease:stale",
                  "Title": "旧链接",
                  "Artist": "歌手",
                  "Album": "",
                  "DurationMs": 200000,
                  "FilePath": "http://old-expired.example/a.mp3",
                  "SourceId": "netease:stale",
                  "IsOnline": true,
                  "IsFavorite": false
                }
              ],
              "FavoriteIds": []
            }
            """);

        var (vm, audioMock, searchMock) = CreateVm(playlistFile);

        await vm.LoadAsync();

        // v1 的在线 FilePath 可能是过期签名直链：读取时丢弃，播放前由 AudioService 懒解析
        searchMock.Verify(x => x.GetPlayUrlAsync(It.IsAny<string>()), Times.Never);
        Assert.Single(vm.Tracks);
        Assert.Equal(string.Empty, vm.Tracks[0].FilePath);
        Assert.Equal("netease:stale", vm.Tracks[0].SourceId);
    }

    [Fact]
    public async Task LoadAsync_V1Migration_WritesV3WithBackupAndIsIdempotent()
    {
        var playlistFile = CreateTempPlaylistFile();
        var v1Json = """
            {
              "Tracks": [
                {
                  "Id": "kuwo:9",
                  "Title": "歌",
                  "Artist": "手",
                  "Album": "",
                  "DurationMs": 100000,
                  "FilePath": "http://stale.example/x.mp3",
                  "SourceId": "kuwo:9",
                  "IsOnline": true,
                  "IsFavorite": true
                }
              ],
              "FavoriteIds": [ "kuwo:9" ]
            }
            """;
        await File.WriteAllTextAsync(playlistFile, v1Json);

        var (vm, _, _) = CreateVm(playlistFile);
        await vm.LoadAsync();
        await WaitForPlaylistFileAsync(playlistFile, IsPlaylistVersion3); // 加载完成后的自动回写

        var backupPath = playlistFile + ".v1.bak";
        Assert.True(File.Exists(backupPath));
        Assert.Equal(v1Json, await File.ReadAllTextAsync(backupPath));

        var migrated = await File.ReadAllTextAsync(playlistFile);
        using (var doc = JsonDocument.Parse(migrated))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("Version").GetInt32());
            var track = doc.RootElement.GetProperty("Tracks")[0];
            Assert.Equal("kuwo", track.GetProperty("Provider").GetProperty("ProviderId").GetString());
            Assert.Equal("9", track.GetProperty("Provider").GetProperty("TrackId").GetString());
            Assert.True(track.GetProperty("IsFavorite").GetBoolean());
        }
        Assert.DoesNotContain("http://stale.example", migrated);
        Assert.True(vm.Tracks[0].IsFavorite);

        // 重复加载/保存幂等：已是 v3，不再重写备份
        await vm.LoadAsync();
        await vm.SaveAsync();
        await Task.Delay(100);

        Assert.Equal(v1Json, await File.ReadAllTextAsync(backupPath));
        using var doc2 = JsonDocument.Parse(await File.ReadAllTextAsync(playlistFile));
        Assert.Equal(3, doc2.RootElement.GetProperty("Version").GetInt32());
    }

    [Fact]
    public async Task LoadAsync_V2Migration_WritesV3AndKeepsV2Backup()
    {
        var playlistFile = CreateTempPlaylistFile();
        var v2Json = """
            {
              "Version": 2,
              "Tracks": [
                {
                  "Id": "kugou:OLD",
                  "Title": "旧歌",
                  "Artist": "歌手",
                  "Provider": { "ProviderId": "kugou", "TrackId": "OLD" },
                  "IsOnline": true
                }
              ],
              "FavoriteIds": []
            }
            """;
        await File.WriteAllTextAsync(playlistFile, v2Json);

        var (vm, _, _) = CreateVm(playlistFile);
        await vm.LoadAsync();
        await WaitForPlaylistFileAsync(playlistFile, IsPlaylistVersion3);

        var backupPath = playlistFile + ".v2.bak";
        Assert.True(File.Exists(backupPath));
        Assert.Equal(v2Json, await File.ReadAllTextAsync(backupPath));

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(playlistFile));
        Assert.Equal(3, doc.RootElement.GetProperty("Version").GetInt32());
        var metadata = doc.RootElement.GetProperty("Tracks")[0]
            .GetProperty("Provider")
            .GetProperty("Metadata");
        Assert.Equal(JsonValueKind.Object, metadata.ValueKind);
        Assert.Empty(vm.Tracks[0].ProviderMetadata);
    }

    [Fact]
    public async Task LoadAsync_V1Migration_BackupFailureFallsBackToTimestampedBackup()
    {
        var playlistFile = CreateTempPlaylistFile();
        var v1Json = """
            {
              "Tracks": [
                {
                  "Id": "netease:1",
                  "Title": "歌",
                  "Artist": "手",
                  "FilePath": "https://stale.invalid/a.mp3",
                  "SourceId": "netease:1",
                  "IsOnline": true
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(playlistFile, v1Json);
        Directory.CreateDirectory(playlistFile + ".v1.bak"); // 让首选备份路径稳定失败

        var (vm, _, _) = CreateVm(playlistFile);
        await vm.LoadAsync();
        vm.Tracks.Add(new Track { Id = "local:new", Title = "新歌", Artist = "歌手", FilePath = @"X:\不存在.mp3" });
        await vm.SaveAsync();

        // 首选 .v1.bak 不可写时回退时间戳备份：保存不再被静默阻断，v1 内容仍被保留
        var migrated = await File.ReadAllTextAsync(playlistFile);
        using var doc = JsonDocument.Parse(migrated);
        Assert.Equal(3, doc.RootElement.GetProperty("Version").GetInt32());
        var dir = Path.GetDirectoryName(playlistFile)!;
        var fallback = Directory.GetFiles(dir, "playlist.json.v1.*.bak").Single();
        Assert.Equal(v1Json, await File.ReadAllTextAsync(fallback));
    }

    [Fact]
    public async Task LoadAsync_FutureVersion_RejectsSubsequentSaves()
    {
        var playlistFile = CreateTempPlaylistFile();
        var futureJson = """
            {
              "Version": 99,
              "FutureField": "must survive",
              "Tracks": [
                {
                  "Id": "future:1",
                  "Title": "未来歌曲",
                  "Artist": "未来歌手",
                  "Provider": { "ProviderId": "future", "TrackId": "1" },
                  "IsOnline": true
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(playlistFile, futureJson);

        var (vm, _, _) = CreateVm(playlistFile);
        await vm.LoadAsync();
        // 会话内后续的任何保存（含列表变更触发的自动保存）都必须拒绝回写，
        // 否则首个列表操作就会用只含新内容的 v3 覆盖未来格式文件
        vm.Tracks.Add(new Track { Id = "local:new", Title = "新歌", Artist = "歌手", FilePath = @"X:\不存在.mp3" });
        await vm.SaveAsync();

        Assert.Equal(futureJson, await File.ReadAllTextAsync(playlistFile));
    }

    [Fact]
    public async Task LoadAsync_FutureVersion_DoesNotLoadOrDowngradeFile()
    {
        var playlistFile = CreateTempPlaylistFile();
        var futureJson = """
            {
              "Version": 99,
              "FutureField": "must survive",
              "Tracks": [
                {
                  "Id": "future:1",
                  "Title": "未来歌曲",
                  "Artist": "未来歌手",
                  "Provider": { "ProviderId": "future", "TrackId": "1" },
                  "IsOnline": true
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(playlistFile, futureJson);

        var (vm, audioMock, _) = CreateVm(playlistFile);
        await vm.LoadAsync();
        await Task.Delay(100);

        Assert.Empty(vm.Tracks);
        Assert.Equal(futureJson, await File.ReadAllTextAsync(playlistFile));
        audioMock.Verify(x => x.LoadTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
        audioMock.Verify(x => x.LoadTracks(It.IsAny<IEnumerable<Track>>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task LoadAsync_PreservesOnlineFavoriteWhenUrlRefreshFails()
    {
        var playlistFile = CreateTempPlaylistFile();
        await File.WriteAllTextAsync(playlistFile,
            """
            {
              "Tracks": [
                {
                  "Id": "netease:ugly",
                  "Title": "丑八怪",
                  "Artist": "薛之谦",
                  "Album": "",
                  "DurationMs": 240000,
                  "FilePath": "",
                  "SourceId": "netease:ugly",
                  "IsOnline": true,
                  "IsFavorite": true
                }
              ],
              "FavoriteIds": [ "netease:ugly" ]
            }
            """);

        var (vm, audioMock, searchMock) = CreateVm(playlistFile);

        await vm.LoadAsync();
        await WaitUntilAsync(() => vm.Tracks.Count == 1 && vm.Favorites.Count == 1);
        await WaitForPlaylistFileAsync(playlistFile, json =>
            IsPlaylistVersion3(json) &&
            json.Contains("\"FavoriteIds\"", StringComparison.Ordinal) &&
            json.Contains("ugly", StringComparison.Ordinal));

        Assert.Single(vm.Tracks);
        Assert.True(vm.Tracks[0].IsFavorite);
        Assert.Single(vm.Favorites);
        audioMock.Verify(x => x.LoadTracks(It.Is<IEnumerable<Track>>(tracks =>
            tracks.Any(t => t.Id == "netease:ugly" && t.IsFavorite)), false), Times.Once);

        var saved = await File.ReadAllTextAsync(playlistFile);
        Assert.Contains("ugly", saved);
        Assert.Contains("netease", saved);
        Assert.Contains("\"FavoriteIds\"", saved);
    }

    [Fact]
    public Task RemoveTrackCommand_RemovesTrackAndCallsAudioService()
    {
        var (vm, audioMock, _) = CreateVm();
        var track = new Track { Title = "Test", FilePath = "" };
        vm.Tracks.Add(track);

        vm.RemoveTrackCommand.Execute(track).Subscribe();

        audioMock.Verify(x => x.RemoveTrack(track), Times.Once);
        Assert.DoesNotContain(track, vm.Tracks);
        return Task.CompletedTask;
    }

    [Fact]
    public void PlayFavoriteCommand_StartsContextOverFavoritesFromClickedTrack()
    {
        var (vm, audioMock, _) = CreateVm();
        var track1 = new Track { Title = "A", FilePath = "" };
        var track2 = new Track { Title = "B", FilePath = "" };
        vm.Tracks.Add(track1);
        vm.Tracks.Add(track2);
        vm.Favorites.Add(track1);
        vm.Favorites.Add(track2);

        IReadOnlyList<Track>? contextTracks = null;
        var contextStartIndex = -1;
        audioMock.Setup(x => x.StartPlaybackContext(
                It.IsAny<IEnumerable<Track>>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, index, _, _) =>
            {
                contextTracks = tracks.ToList();
                contextStartIndex = index;
            });

        vm.PlayFavoriteCommand.Execute(track2).Subscribe();

        audioMock.Verify(x => x.StartPlaybackContext(
            It.Is<IEnumerable<Track>>(tracks => tracks.SequenceEqual(new[] { track1, track2 })),
            1, false, "收藏"), Times.Once);
        Assert.Equal(1, contextStartIndex);
        Assert.NotNull(contextTracks);
    }

    [Fact]
    public void PlayFavoriteCommand_TrackMissingFromFavoritesFallsBackToFirst()
    {
        // 收藏点播上下文化后不再有"不在主歌单则静默"语义：找不到点击项就从头播收藏
        var (vm, audioMock, _) = CreateVm();
        var track1 = new Track { Title = "A", FilePath = "" };
        var outsider = new Track { Title = "NotInFavorites", FilePath = "" };
        vm.Tracks.Add(track1);
        vm.Favorites.Add(track1);

        vm.PlayFavoriteCommand.Execute(outsider).Subscribe();

        audioMock.Verify(x => x.StartPlaybackContext(
            It.Is<IEnumerable<Track>>(tracks => tracks.SequenceEqual(new[] { track1 })),
            0, false, "收藏"), Times.Once);
    }

    [Fact]
    public void PlayOnlineCommand_StartsSearchResultContextWithoutPlaylistWrite()
    {
        var (vm, audioMock, _) = CreateVm();
        var result1 = new OnlineTrack { Id = "netease:a", Title = "A", Artist = "X" };
        var result2 = new OnlineTrack { Id = "netease:b", Title = "B", Artist = "Y" };
        vm.SearchResults.Add(result1);
        vm.SearchResults.Add(result2);

        vm.PlayOnlineCommand.Execute(result2).Subscribe();

        // 上下文曲目 = 搜索结果快照（空 FilePath 懒解析），起点 = 点击项
        audioMock.Verify(x => x.StartPlaybackContext(
            It.Is<IEnumerable<Track>>(tracks => tracks
                .Select(track => track.SourceId)
                .SequenceEqual(new[] { "netease:a", "netease:b" })),
            1, false, "搜索结果"), Times.Once);
        // 点播不再隐式写主歌单、不触发入列与保存
        Assert.Empty(vm.Tracks);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
        audioMock.Verify(x => x.PlayTrack(It.IsAny<Track>()), Times.Never);
    }

    [Fact]
    public void PlayOnlineCommand_ResultMissingFromSnapshotFallsBackToIndexZero()
    {
        var (vm, audioMock, _) = CreateVm();
        var result1 = new OnlineTrack { Id = "netease:a", Title = "A", Artist = "X" };
        vm.SearchResults.Add(result1);
        var clickedElsewhere = new OnlineTrack { Id = "netease:z", Title = "Z", Artist = "W" };

        vm.PlayOnlineCommand.Execute(clickedElsewhere).Subscribe();

        audioMock.Verify(x => x.StartPlaybackContext(
            It.Is<IEnumerable<Track>>(tracks => tracks
                .Select(track => track.SourceId)
                .SequenceEqual(new[] { "netease:a" })),
            0, false, "搜索结果"), Times.Once);
    }

    [Fact]
    public void PlayOnlineCommand_WhenGlobalShuffleEnabled_ShowsShuffleStatusMessage()
    {
        AppLanguage.Apply("zh");
        var (vm, audioMock, _) = CreateVm();
        audioMock.SetupGet(x => x.IsShuffled).Returns(true);
        var result1 = new OnlineTrack { Id = "netease:a", Title = "A", Artist = "X" };
        var result2 = new OnlineTrack { Id = "netease:b", Title = "B", Artist = "Y" };
        vm.SearchResults.Add(result1);
        vm.SearchResults.Add(result2);

        vm.PlayOnlineCommand.Execute(result2).Subscribe();

        Assert.Contains("B", vm.SearchStatusMessage);
        Assert.Contains("随机播放", vm.SearchStatusMessage);
        Assert.DoesNotContain("按搜索结果顺序", vm.SearchStatusMessage);
    }

    [Fact]
    public async Task AddOnlineCommand_DoesNotDuplicateWhenUrlChanged()
    {
        var playlistFile = CreateTempPlaylistFile();
        var (vm, _, searchMock) = CreateVm(playlistFile);
        // 已存在同源同曲：仅临时 URL 因刷新而不同，不得视为新歌
        searchMock.Setup(x => x.GetPlayUrlAsync("track1"))
            .ReturnsAsync("http://refreshed.example/track1.mp3");

        var existing = new Track
        {
            Id = "track1",
            Title = "Online Song",
            Artist = "Artist",
            FilePath = "http://existing.com/track1.mp3",
            SourceId = "track1"
        };
        vm.Tracks.Add(existing);

        var onlineTrack = new OnlineTrack { Id = "track1", Title = "Online Song", Artist = "Artist" };
        await vm.AddOnlineCommand.Execute(onlineTrack);

        Assert.Single(vm.Tracks);
    }

    [Fact]
    public async Task AddOnlineCommand_DoesNotDuplicateAcrossSourcesForSameSong()
    {
        var (vm, _, searchMock) = CreateVm();
        searchMock.Setup(x => x.GetPlayUrlAsync("jamendo:456"))
            .ReturnsAsync("http://jamendo.example/song.mp3");

        var existing = new Track
        {
            Id = "audius:123",
            Title = "晴天",
            Artist = "周杰伦",
            FilePath = string.Empty,
            SourceId = "audius:123"
        };
        vm.Tracks.Add(existing);

        var onlineTrack = new OnlineTrack { Id = "jamendo:456", Title = "晴天", Artist = "周杰伦" };
        await vm.AddOnlineCommand.Execute(onlineTrack);

        // 跨源同曲按标准化身份判定为同一首，不再重复入列
        Assert.Single(vm.Tracks);
    }

    [Fact]
    public async Task AddOnlineCommand_AllowsSameTitleArtistWhenDurationDiffersSignificantly()
    {
        var (vm, _, searchMock) = CreateVm();
        searchMock.Setup(x => x.GetPlayUrlAsync("kuwo:live"))
            .ReturnsAsync("http://kuwo.example/live.mp3");
        vm.Tracks.Add(new Track
        {
            Id = "netease:studio",
            Title = "同名歌曲",
            Artist = "同一歌手",
            Duration = TimeSpan.FromSeconds(180),
            SourceId = "netease:studio"
        });

        await vm.AddOnlineCommand.Execute(new OnlineTrack
        {
            Id = "kuwo:live",
            Title = "同名歌曲",
            Artist = "同一歌手",
            DurationMs = 240_000
        });

        Assert.Equal(2, vm.Tracks.Count);
    }

    [Fact]
    public void AddExternalTrack_DoesNotDuplicateSameSongFromAnotherProvider()
    {
        var (vm, audioMock, _) = CreateVm();
        vm.Tracks.Add(new Track
        {
            Id = "audius:123",
            Title = "晴天",
            Artist = "周杰伦",
            Duration = TimeSpan.FromSeconds(269),
            SourceId = "audius:123"
        });

        vm.AddExternalTrack(new Track
        {
            Id = "jamendo:456",
            Title = "晴天",
            Artist = "周杰伦",
            Duration = TimeSpan.FromSeconds(270),
            SourceId = "jamendo:456"
        });

        Assert.Single(vm.Tracks);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
    }

    [Fact]
    public async Task AddOnlineCommand_AddsTrackToPlaylist()
    {
        var (vm, audioMock, searchMock) = CreateVm();
        searchMock.Setup(x => x.GetPlayUrlAsync("track1"))
            .ReturnsAsync("http://example.com/track1.mp3");

        var onlineTrack = new OnlineTrack { Id = "track1", Title = "Online Song", Artist = "Artist" };
        vm.TabIndex = 1;

        await vm.AddOnlineCommand.Execute(onlineTrack);

        Assert.Single(vm.Tracks);
        Assert.Equal("Online Song", vm.Tracks[0].Title);
        Assert.Equal(1, vm.TabIndex); // 独立搜索加曲不应破坏曲库当前页签
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Once);
    }

    [Fact]
    public async Task SearchAsync_ClearsAndFillsSearchResults()
    {
        var (vm, _, searchMock) = CreateVm();
        var results = new List<OnlineTrack>
        {
            new OnlineTrack { Id = "1", Title = "Song A" },
            new OnlineTrack { Id = "2", Title = "Song B" }
        };
        searchMock.Setup(x => x.SearchAsync("test", 20, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(results);

        vm.TabIndex = 1;
        vm.SearchText = "test";
        // IObservable 可直接 await 首个结果：命令异步完成即断言，替代固定 Sleep
        await vm.SearchCommand.Execute();

        Assert.Equal(2, vm.SearchResults.Count);
        Assert.Equal(1, vm.TabIndex); // 搜索已解耦为独立浮层，不得篡改曲库页签
    }

    [Fact]
    public async Task SearchAsync_DoesNothingWhenTextEmpty()
    {
        var (vm, _, searchMock) = CreateVm();
        await vm.SearchCommand.Execute();
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public void AddFiles_AddsTracksFromPaths()
    {
        var (vm, audioMock, _) = CreateVm();
        var path = "D:\\test.mp3";

        vm.AddFiles(new[] { path });

        Assert.NotEmpty(vm.Tracks);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Once);
    }

    [Fact]
    public async Task LoadAsync_MalformedJson_DoesNotThrow()
    {
        var playlistFile = CreateTempPlaylistFile();
        await File.WriteAllTextAsync(playlistFile, "{ invalid json !!!");

        var (vm, _, _) = CreateVm(playlistFile);

        var ex = await Record.ExceptionAsync(() => vm.LoadAsync());
        Assert.Null(ex);
        Assert.Empty(vm.Tracks);
    }

    [Fact]
    public async Task SaveAsync_ConcurrentRequests_ProduceValidPlaylistFile()
    {
        var playlistFile = CreateTempPlaylistFile();
        var sync = new object();
        var activeWriters = 0;
        var maxConcurrentWriters = 0;

        async Task ObservedWriteAsync(string path, string contents)
        {
            lock (sync)
            {
                activeWriters++;
                maxConcurrentWriters = Math.Max(maxConcurrentWriters, activeWriters);
            }

            try
            {
                await Task.Delay(20);
                await File.WriteAllTextAsync(path, contents);
            }
            finally
            {
                lock (sync)
                    activeWriters--;
            }
        }

        var (vm, _, _) = CreateVm(playlistFile, ObservedWriteAsync);
        for (var i = 0; i < 20; i++)
        {
            vm.Tracks.Add(new Track
            {
                Id = $"track-{i}",
                Title = $"Track {i}",
                FilePath = $"http://example.com/{i}.mp3"
            });
        }

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => vm.SaveAsync()));

        var json = await File.ReadAllTextAsync(playlistFile);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, maxConcurrentWriters);
        Assert.Equal(20, doc.RootElement.GetProperty("Tracks").GetArrayLength());
    }

    // ---------- 搜索状态行按失败分类渲染（docs/plans/2026-09-15-music-source-experience-enhancement-design.md） ----------

    [Fact]
    public void FormatSourceStatus_RendersStructuredFailureKinds()
    {
        var originalLanguage = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");

            var notSignedIn = PlaylistViewModel.FormatSourceStatus(
                new Services.SourceSearchStatus("酷狗音乐", "failed", 0, "raw", FailureKind: MusicSourceFailureKind.NotSignedIn));
            Assert.Contains("未登录", notSignedIn);
            Assert.Contains("扫码登录", notSignedIn);

            var authExpired = PlaylistViewModel.FormatSourceStatus(
                new Services.SourceSearchStatus("网易云音乐", "failed", 0, "raw", FailureKind: MusicSourceFailureKind.AuthExpired));
            // AuthExpired 同时覆盖登录态失效与本地代理未就绪，文案不得只给"重新扫码"这一半场景有效的动作
            Assert.Contains("登录态或本地服务异常", authExpired);

            var riskControl = PlaylistViewModel.FormatSourceStatus(
                new Services.SourceSearchStatus("酷狗音乐", "failed", 0, "raw", FailureKind: MusicSourceFailureKind.RiskControl));
            Assert.Contains("滑块验证", riskControl);
            Assert.Contains("自动弹出验证页", riskControl);

            var apiBroken = PlaylistViewModel.FormatSourceStatus(
                new Services.SourceSearchStatus("咪咕音乐", "failed", 0, "raw", FailureKind: MusicSourceFailureKind.ApiBroken));
            Assert.Contains("暂时不可用", apiBroken);
        }
        finally
        {
            AppLanguage.Apply(originalLanguage);
        }
    }

    [Fact]
    public void FormatSourceStatus_UnknownOrNoneShowsRecoveryAdviceWithoutRawError()
    {
        var originalLanguage = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");

            var unknown = PlaylistViewModel.FormatSourceStatus(
                new Services.SourceSearchStatus("酷我音乐", "failed", 0, "业务码异常(301)", FailureKind: MusicSourceFailureKind.Unknown));
            Assert.DoesNotContain("业务码异常(301)", unknown);
            Assert.Contains("重试", unknown);

            var none = PlaylistViewModel.FormatSourceStatus(
                new Services.SourceSearchStatus("酷我音乐", "failed", 0, "传输故障", FailureKind: MusicSourceFailureKind.None));
            Assert.DoesNotContain("传输故障", none);
            Assert.Contains("切换音源", none);
        }
        finally
        {
            AppLanguage.Apply(originalLanguage);
        }
    }

    // ==== 歌单列表操作增强（多选/队列命令/在播标记/过滤/清空确认/重排）====

    private static (PlaylistViewModel vm, Mock<IAudioService> audioMock, System.Reactive.Subjects.Subject<Track?> trackChanged)
        CreateVmWithTrackChannel(string? playlistFile = null)
    {
        var audioMock = new Mock<IAudioService>();
        var trackChanged = new System.Reactive.Subjects.Subject<Track?>();
        audioMock.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audioMock.Setup(x => x.TrackChanged).Returns(trackChanged);
        audioMock.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());
        var searchMock = new Mock<IMusicSearchService>();
        var vm = new PlaylistViewModel(audioMock.Object, searchMock.Object,
            playlistFile ?? CreateTempPlaylistFile());
        return (vm, audioMock, trackChanged);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>
    /// 有界轮询等待歌单文件满足条件（替代固定 Task.Delay，避免高并发 CPU 抖动下偶发失败）。
    /// 临时占用的文件锁与半写入的 JSON 视为“尚未就绪”并继续重试。
    /// </summary>
    private static async Task WaitForPlaylistFileAsync(string path, Func<string, bool> predicate, int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(path) && predicate(File.ReadAllText(path)))
                    return;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (JsonException)
            {
            }
            await Task.Delay(20);
        }
        Assert.Fail($"等待歌单文件满足条件超时（{timeoutSeconds}s）：{Path.GetFileName(path)}");
    }

    private static bool IsPlaylistVersion3(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("Version", out var version) &&
               version.ValueKind == JsonValueKind.Number &&
               version.GetInt32() == 3;
    }

    [Fact]
    public void PlayFromLibraryCommand_PlaysOnlyWhenTrackInLibrary()
    {
        var (vm, audio, _) = CreateVmWithTrackChannel();
        try
        {
            var inLibrary = new Track { Title = "在库" };
            var foreign = new Track { Title = "不在库" };
            vm.Tracks.Add(inLibrary);

            vm.PlayFromLibraryCommand.Execute(inLibrary).Subscribe();
            vm.PlayFromLibraryCommand.Execute(foreign).Subscribe();

            audio.Verify(x => x.PlayTrack(inLibrary), Times.Once);
            audio.Verify(x => x.PlayTrack(foreign), Times.Never);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void QueueCommands_PlayNextAndEnqueueLibraryTracks()
    {
        var (vm, audio, _) = CreateVmWithTrackChannel();
        try
        {
            var track = new Track { Title = "A" };

            vm.PlayTrackNextCommand.Execute(track).Subscribe();
            audio.Verify(x => x.PlayNextInQueue(track), Times.Once);

            vm.EnqueueTrackCommand.Execute(track).Subscribe();
            audio.Verify(x => x.AddToQueue(track), Times.Once);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void SearchQueueCommands_PassLazyResolvedOnlineTracks()
    {
        var (vm, audio, _) = CreateVmWithTrackChannel();
        try
        {
            var online = new OnlineTrack { Id = "kugou:x", Title = "甲", Artist = "歌手", DurationMs = 1000 };

            vm.PlaySearchNextCommand.Execute(online).Subscribe();
            vm.AddSearchToQueueCommand.Execute(online).Subscribe();

            audio.Verify(x => x.PlayNextInQueue(It.Is<Track>(t =>
                t.SourceId == "kugou:x" && string.IsNullOrEmpty(t.FilePath))), Times.Once);
            audio.Verify(x => x.AddToQueue(It.Is<Track>(t =>
                t.SourceId == "kugou:x" && string.IsNullOrEmpty(t.FilePath))), Times.Once);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task NowPlayingMarker_LooseMatchMarksLibraryInstanceAndClearsOnNull()
    {
        var (vm, audio, trackChanged) = CreateVmWithTrackChannel();
        try
        {
            var canonical = new Track { SourceId = "kugou:a", Title = "A", Artist = "X" };
            vm.Tracks.Add(canonical);
            // 在播实例是瞬态副本（不同引用、同 SourceId）：宽松匹配应标到列表本体
            var transientCopy = new Track { SourceId = "kugou:a", Title = "A", Artist = "X" };

            trackChanged.OnNext(transientCopy);
            await WaitUntilAsync(() => canonical.IsNowPlaying);
            Assert.Same(canonical, vm.NowPlayingListTrack);
            audio.Verify(x => x.PlayTrack(It.IsAny<Track>()), Times.Never);

            trackChanged.OnNext(null);
            await WaitUntilAsync(() => !canonical.IsNowPlaying && vm.NowPlayingListTrack == null);

            // 不在列表中的曲：无标记可落
            trackChanged.OnNext(new Track { SourceId = "kugou:zzz", Title = "ZZZ" });
            await Task.Delay(50);
            Assert.Null(vm.NowPlayingListTrack);

            vm.Dispose();
            // Dispose 后推送不再触碰标记（NowPlayingListTrack 保持 null）
            trackChanged.OnNext(transientCopy);
            await Task.Delay(50);
            Assert.Null(vm.NowPlayingListTrack);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task LibraryFilterText_FiltersVisibleTracks_AndCombinesWithSyncedPlaylist()
    {
        var (vm, _, _) = CreateVmWithTrackChannel();
        try
        {
            var a = new Track { SourceId = "kugou:a", Title = "晴天", Artist = "周杰伦" };
            var b = new Track { SourceId = "kugou:b", Title = "稻香", Artist = "周杰伦" };
            var c = new Track { SourceId = "kugou:moon", Title = "月亮", Artist = "张三" };
            foreach (var track in new[] { a, b, c })
                vm.Tracks.Add(track);

            vm.LibraryFilterText = "周杰伦";
            await WaitUntilAsync(() => vm.VisibleLibraryTracks.Count == 2);
            Assert.DoesNotContain(vm.VisibleLibraryTracks, t => ReferenceEquals(t, c));

            // 同步歌单视图与关键词 AND 组合
            var synced = new AIRadio.Desktop.ViewModels.SyncedPlaylistInfo { Id = "kugou-playlist:1", ProviderId = "kugou", RemoteId = "1" };
            synced.TrackSourceIds.Add("kugou:moon");
            vm.SyncedPlaylists.Add(synced);
            vm.SelectedSyncedPlaylist = synced;
            Assert.Empty(vm.VisibleLibraryTracks); // c 不含"周杰伦"

            vm.LibraryFilterText = "";
            await WaitUntilAsync(() => vm.VisibleLibraryTracks.Count == 1);
            Assert.Same(c, vm.VisibleLibraryTracks.Single());
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void ClearPlaylist_RequiresSecondClickWithinWindow()
    {
        var (vm, audio, _) = CreateVmWithTrackChannel();
        try
        {
            var track = new Track { Title = "A" };
            vm.Tracks.Add(track);
            var originalText = vm.ClearPlaylistButtonText;

            // 首次点击：武装确认态，不执行清空
            vm.ClearPlaylistCommand.Execute().Subscribe();
            audio.Verify(x => x.ClearPlaylist(), Times.Never);
            Assert.Single(vm.Tracks);
            Assert.NotEqual(originalText, vm.ClearPlaylistButtonText);

            // 5 秒窗口内第二次点击：执行清空并回到初始文案
            vm.ClearPlaylistCommand.Execute().Subscribe();
            audio.Verify(x => x.ClearPlaylist(), Times.Once);
            Assert.Empty(vm.Tracks);
            Assert.Empty(vm.Favorites);
            Assert.Empty(vm.SyncedPlaylists);
            Assert.Equal(originalText, vm.ClearPlaylistButtonText);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task MoveVisibleTrack_ReordersTracksMirrorsAudioAndPersists()
    {
        var playlistFile = CreateTempPlaylistFile();
        var (vm, audio, _) = CreateVmWithTrackChannel(playlistFile);
        try
        {
            var a = new Track { SourceId = "kugou:a", Title = "A" };
            var b = new Track { SourceId = "kugou:b", Title = "B" };
            var c = new Track { SourceId = "kugou:c", Title = "C" };
            foreach (var track in new[] { a, b, c })
                vm.Tracks.Add(track);
            await Task.Delay(50); // 等自动保存落盘

            vm.MoveVisibleTrack(0, 2);

            Assert.Equal(new[] { "B", "C", "A" }, vm.Tracks.Select(t => t.Title));
            Assert.Equal(new[] { "B", "C", "A" }, vm.VisibleLibraryTracks.Select(t => t.Title));
            audio.Verify(x => x.MoveTrack(0, 2), Times.Once);

            await WaitUntilAsync(() =>
            {
                try
                {
                    var json = File.ReadAllText(playlistFile);
                    using var doc = JsonDocument.Parse(json);
                    var titles = doc.RootElement.GetProperty("Tracks").EnumerateArray()
                        .Select(item => item.GetProperty("Title").GetString());
                    return titles.SequenceEqual(new[] { "B", "C", "A" });
                }
                catch (IOException)
                {
                    // VM 的异步保存（写临时文件+替换）与轮询读盘的短暂互斥窗口：视为未就绪继续轮询
                    return false;
                }
            });
        }
        finally
        {
            vm.Dispose();
        }
    }

    // 正式文件正被读着的时候保存不能丢：读的一方放手以后，这一次的改动要落盘。
    // （原先撞上就把这次保存丢掉，要等下一次改动才再存）
    [WindowsFact]
    public async Task Save_WaitsForAReaderOfThePlaylistFileInsteadOfDroppingTheSave()
    {
        var playlistFile = CreateTempPlaylistFile();
        var (vm, _, _) = CreateVmWithTrackChannel(playlistFile);
        try
        {
            vm.Tracks.Add(new Track { SourceId = "kugou:a", Title = "A" });
            await vm.SaveAsync();

            var temporary = playlistFile + ".tmp";
            vm.Tracks.Add(new Track { SourceId = "kugou:b", Title = "B" });
            var reader = new FileStream(playlistFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            var save = vm.SaveAsync();
            try
            {
                // 等保存走到「替换正式文件」那一步：临时文件已经写完。读的一方还占着，这时候不能已经放弃
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!IsFullyWritten(temporary))
                {
                    Assert.True(DateTime.UtcNow < deadline, "保存迟迟没有写出临时文件");
                    Thread.Sleep(5);
                }
                Thread.Sleep(40);
                Assert.False(save.IsCompleted);
            }
            finally
            {
                reader.Dispose();
            }
            await save;

            Assert.False(File.Exists(temporary));
            Assert.Equal(new[] { "A", "B" }, ReadSavedTitles(playlistFile));
        }
        finally
        {
            vm.Dispose();
        }
    }

    // 写完关掉以后才能被独占打开；还在写、或者不存在都不算
    private static bool IsFullyWritten(string path)
    {
        try
        {
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string[] ReadSavedTitles(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("Tracks").EnumerateArray()
            .Select(item => item.GetProperty("Title").GetString()!)
            .ToArray();
    }

    [Fact]
    public async Task MoveVisibleTrack_RejectedWhileFilteredOrSyncedViewActive()
    {
        var (vm, audio, _) = CreateVmWithTrackChannel();
        try
        {
            var a = new Track { SourceId = "kugou:a", Title = "A" };
            var b = new Track { SourceId = "kugou:b", Title = "B" };
            foreach (var track in new[] { a, b })
                vm.Tracks.Add(track);

            vm.LibraryFilterText = "A";
            await WaitUntilAsync(() => vm.VisibleLibraryTracks.Count == 1);
            Assert.False(vm.CanReorderLibrary);

            vm.MoveVisibleTrack(0, 1);
            audio.Verify(x => x.MoveTrack(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            Assert.Equal(new[] { "A", "B" }, vm.Tracks.Select(t => t.Title));
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void RemoveSelectedTracks_RemovesAllSelectedAndClearsSelection()
    {
        var (vm, audio, _) = CreateVmWithTrackChannel();
        try
        {
            var a = new Track { SourceId = "kugou:a", Title = "A" };
            var b = new Track { SourceId = "kugou:b", Title = "B" };
            var keeper = new Track { SourceId = "kugou:k", Title = "K" };
            foreach (var track in new[] { a, b, keeper })
                vm.Tracks.Add(track);
            vm.SelectedLibraryTracks.Add(a);
            vm.SelectedLibraryTracks.Add(b);

            vm.RemoveSelectedTracksCommand.Execute().Subscribe();

            audio.Verify(x => x.RemoveTrack(a), Times.Once);
            audio.Verify(x => x.RemoveTrack(b), Times.Once);
            audio.Verify(x => x.RemoveTrack(keeper), Times.Never);
            Assert.Equal(new[] { "K" }, vm.Tracks.Select(t => t.Title));
            Assert.Empty(vm.SelectedLibraryTracks);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void FavoriteSelectedTracks_FavoritesOnlyUnfavorited()
    {
        var (vm, _, _) = CreateVmWithTrackChannel();
        try
        {
            var a = new Track { SourceId = "kugou:a", Title = "A" };
            var b = new Track { SourceId = "kugou:b", Title = "B" };
            foreach (var track in new[] { a, b })
                vm.Tracks.Add(track);
            vm.Favorites.Add(b);
            vm.SelectedLibraryTracks.Add(a);
            vm.SelectedLibraryTracks.Add(b);

            vm.FavoriteSelectedTracksCommand.Execute().Subscribe();

            Assert.True(a.IsFavorite);
            Assert.True(b.IsFavorite);
            Assert.Equal(2, vm.Favorites.Count);
            Assert.Contains(AppLanguage.T("已收藏", "Favorited"), vm.LocalLibraryStatus);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task NowPlayingMarker_PrefersExactInstanceWhenDuplicatesShareSourceId()
    {
        var (vm, _, trackChanged) = CreateVmWithTrackChannel();
        try
        {
            // 同曲多份（同 SourceId 不同实例）：在播的恰是第二份本体时高亮必须落在第二份
            var first = new Track { SourceId = "kugou:a", Title = "晴天", Artist = "周杰伦" };
            var second = new Track { SourceId = "kugou:a", Title = "晴天", Artist = "周杰伦" };
            vm.Tracks.Add(first);
            vm.Tracks.Add(second);

            trackChanged.OnNext(second);
            await WaitUntilAsync(() => second.IsNowPlaying);

            Assert.True(second.IsNowPlaying);
            Assert.False(first.IsNowPlaying);
            Assert.Same(second, vm.NowPlayingListTrack);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task AddExternalTrack_PromotesPlayingTransient_MarkerLandsOnLibraryInstance()
    {
        var (vm, audio, trackChanged) = CreateVmWithTrackChannel();
        try
        {
            // DJ 点歌以瞬态身份在播（不在库中）→ 无标记可落
            var transientPlaying = new Track { SourceId = "kugou:x", Title = "甲", Artist = "歌手" };
            audio.Setup(x => x.CurrentTrack).Returns(transientPlaying);
            trackChanged.OnNext(transientPlaying);
            await Task.Delay(50);
            Assert.Null(vm.NowPlayingListTrack);

            // 「+」转正：新解析实例入库（AddTracks 合并不发 TrackChanged），补发标记须落到库内本体
            var promoted = new Track { SourceId = "kugou:x", Title = "甲", Artist = "歌手" };
            vm.AddExternalTrack(promoted);

            Assert.True(promoted.IsNowPlaying);
            Assert.Same(promoted, vm.NowPlayingListTrack);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void FormatTrackInfo_JoinsTitleAndArtist()
    {
        Assert.Equal("晴天 - 周杰伦", PlaylistViewModel.FormatTrackInfo("晴天", "周杰伦"));
        Assert.Equal("晴天", PlaylistViewModel.FormatTrackInfo("晴天", ""));
        Assert.Equal("晴天", PlaylistViewModel.FormatTrackInfo("晴天", null));
    }

    [Fact]
    public async Task LanguageChange_RefreshesFavoritesAndRadioAndLibraryStatuses()
    {
        var (vm, _, _) = CreateVm();
        var favOnlyTrack = new Track
        {
            Id = "radio-fav-1",
            SourceId = "radio:fav-1",
            Title = "Lofi Radio",
            Artist = string.Empty,
            Album = string.Empty,
            Playability = TrackPlayability.Failed
        };
        var changedProps = new List<string?>();
        favOnlyTrack.PropertyChanged += OnTrackChanged;
        try
        {
            vm.Tracks.Add(new Track { Id = "t1", Title = "Demo", Artist = "Tester" });
            vm.Favorites.Add(favOnlyTrack);
            Assert.Equal("未知艺术家", favOnlyTrack.DisplayArtist);

            // 触发电台收藏空状态和本地歌单清空状态
            var favCategory = vm.RadioCategories.First(c => c.Key == "favorites");
            vm.Favorites.Remove(favOnlyTrack);
            vm.SelectedRadioCategory = favCategory;
            await WaitUntilAsync(() => vm.RadioStatusMessage.Contains("暂无收藏电台"));
            vm.Favorites.Add(favOnlyTrack);

            vm.ClearPlaylistCommand.Execute().Subscribe();
            Assert.Contains("5 秒内再次点击确认", vm.LocalLibraryStatus);

            AppLanguage.Apply("en");

            Assert.Contains(nameof(Track.DisplayArtist), changedProps);
            Assert.Contains(nameof(Track.DisplayAlbum), changedProps);
            Assert.Contains(nameof(Track.PlayabilityText), changedProps);
            Assert.DoesNotContain(favOnlyTrack.DisplayArtist, c => c is >= '\u4e00' and <= '\u9fff');
            Assert.DoesNotContain(vm.RadioStatusMessage, c => c is >= '\u4e00' and <= '\u9fff');
            Assert.DoesNotContain(vm.LocalLibraryStatus, c => c is >= '\u4e00' and <= '\u9fff');
        }
        finally
        {
            favOnlyTrack.PropertyChanged -= OnTrackChanged;
            AppLanguage.Apply("zh");
            vm.Dispose();
        }

        void OnTrackChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            => changedProps.Add(e.PropertyName);
    }

    [Fact]
    public async Task Search_MultiSourceBroker_ShowsFilterChipsInterleavesAndFiltersByProvider()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());

        var kugou = new FakeDesktopMusicProvider("kugou", "酷狗音乐", isSlow: false,
        [
            new OnlineTrack { Id = "kugou:1", Source = "kugou", Title = "爱在记忆中找你", Artist = "林峯" },
            new OnlineTrack { Id = "kugou:2", Source = "kugou", Title = "爱在记忆中找你 (Live)", Artist = "林峯" }
        ]);
        var netease = new FakeDesktopMusicProvider("netease", "网易云音乐", isSlow: false,
        [
            new OnlineTrack { Id = "netease:1", Source = "netease", Title = "爱在记忆中找你", Artist = "林峯" }
        ]);
        var broker = new MusicSourceBroker(kugou, netease);
        using var vm = new PlaylistViewModel(audio.Object, broker, CreateTempPlaylistFile());

        Assert.True(vm.HasMultipleSearchSources);
        Assert.Equal(3, vm.SearchSourceFilters.Count);
        Assert.Null(vm.SearchSourceFilters[0].ProviderId);
        Assert.True(vm.SearchSourceFilters[0].IsSelected);

        // 全部音源：并行交错合并，酷狗与网易云结果都出现
        vm.SearchText = "爱在记忆中找你";
        await vm.SearchCommand.Execute();
        Assert.Equal(new[] { "kugou:1", "netease:1", "kugou:2" }, vm.SearchResults.Select(t => t.Id).ToArray());

        // 切换到网易云单源筛选：自动重搜，只返回网易云
        var neteaseChip = vm.SearchSourceFilters.Single(f => f.ProviderId == "netease");
        await vm.SelectSearchSourceFilterCommand.Execute(neteaseChip);
        Assert.Equal("netease", vm.SelectedSearchProviderId);
        Assert.Equal(new[] { "netease:1" }, vm.SearchResults.Select(t => t.Id).ToArray());

        // 禁用网易云只剩酷狗：隐藏筛选条并重置已选筛选为全部
        broker.ConfigureProviders(["kugou", "netease"], ["netease"]);
        Assert.False(vm.HasMultipleSearchSources);
        Assert.Empty(vm.SearchSourceFilters);
        Assert.Null(vm.SelectedSearchProviderId);
    }

    [Fact]
    public async Task Search_SingleProviderEmpty_DoesNotTriggerSlowFallback()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());

        var kugou = new FakeDesktopMusicProvider("kugou", "酷狗音乐", isSlow: false,
        [
            new OnlineTrack { Id = "kugou:1", Source = "kugou", Title = "Demo", Artist = "A" }
        ]);
        var netease = new FakeDesktopMusicProvider("netease", "网易云音乐", isSlow: false, []);
        var youtube = new FakeDesktopMusicProvider("youtube", "YouTube", isSlow: true,
        [
            new OnlineTrack { Id = "youtube:1", Source = "youtube", Title = "Demo YT", Artist = "A" }
        ]);
        var broker = new MusicSourceBroker(kugou, netease, youtube);
        using var vm = new PlaylistViewModel(audio.Object, broker, CreateTempPlaylistFile());

        var neteaseChip = vm.SearchSourceFilters.Single(f => f.ProviderId == "netease");
        vm.SearchText = "Demo";
        await vm.SelectSearchSourceFilterCommand.Execute(neteaseChip);
        await Task.Delay(50);

        Assert.Empty(vm.SearchResults);
        Assert.Equal(0, youtube.SearchCalls);
    }

    [Fact]
    public async Task Search_SwitchingFilterChipWhileSearching_CancelsInFlightAndResearchesSelectedProvider()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());

        var kugouFirstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kugouFirstCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<List<OnlineTrack>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var kugou = new ControllableDesktopMusicProvider("kugou", "酷狗音乐", isSlow: false, async (keyword, limit, ct) =>
        {
            kugouFirstStarted.TrySetResult();
            try
            {
                return await releaseFirst.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                kugouFirstCanceled.TrySetResult();
                throw;
            }
        });

        var neteaseCallCount = 0;
        var netease = new ControllableDesktopMusicProvider("netease", "网易云音乐", isSlow: false, (keyword, limit, ct) =>
        {
            var call = Interlocked.Increment(ref neteaseCallCount);
            return Task.FromResult(new List<OnlineTrack>
            {
                new() { Id = $"netease:{call}", Source = "netease", Title = $"{keyword} #{call}", Artist = "Artist" }
            });
        });

        var broker = new MusicSourceBroker(kugou, netease);
        using var vm = new PlaylistViewModel(audio.Object, broker, CreateTempPlaylistFile());

        vm.SearchText = "测试歌曲";
        var firstSearchTask = vm.SearchCommand.Execute().ToTask();
        await kugouFirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsSearching);

        // 搜索尚未完成时切换至网易云筛选芯片：应取消前次搜索并立刻以网易云重搜，且期间不闪烁 IsSearching
        var isSearchingHistory = new List<bool>();
        using var sub = vm.WhenAnyValue(x => x.IsSearching).Skip(1).Subscribe(isSearchingHistory.Add);
        var neteaseChip = vm.SearchSourceFilters.Single(f => f.ProviderId == "netease");
        await vm.SelectSearchSourceFilterCommand.Execute(neteaseChip).ToTask();
        await kugouFirstCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await firstSearchTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("netease", vm.SelectedSearchProviderId);
        Assert.Equal(2, neteaseCallCount);
        Assert.Equal(new[] { "netease:2" }, vm.SearchResults.Select(t => t.Id).ToArray());
        Assert.False(vm.IsSearching);
        Assert.Equal(new[] { false }, isSearchingHistory);
        Assert.DoesNotContain("正在搜索", vm.SearchStatusMessage);
        Assert.DoesNotContain("Searching", vm.SearchStatusMessage);
    }

    [Fact]
    public async Task Search_SwitchingFilterChip_LateUnresponsiveFirstSearchCannotOverwriteResultsOrState()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<SearchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<SearchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var broker = new Mock<IMusicSourceBroker>();
        broker.Setup(b => b.GetProviderDescriptors()).Returns(new[]
        {
            new MusicProviderDescriptor("kugou", "酷狗音乐", ProviderNetworkScope.PublicInternet),
            new MusicProviderDescriptor("netease", "网易云音乐", ProviderNetworkScope.PublicInternet)
        });
        broker.Setup(b => b.IsProviderEnabled(It.IsAny<string>())).Returns(true);
        // 模拟不响应 CancellationToken 的旧搜索
        broker.Setup(b => b.SearchAcrossProvidersWithReportAsync("测试", 20, null, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                firstStarted.TrySetResult();
                return releaseFirst.Task;
            });
        broker.Setup(b => b.SearchAcrossProvidersWithReportAsync("测试", 20, "netease", It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                secondStarted.TrySetResult();
                return releaseSecond.Task;
            });

        using var vm = new PlaylistViewModel(audio.Object, broker.Object, CreateTempPlaylistFile());
        vm.SearchText = "测试";

        var firstTask = vm.SearchCommand.Execute().ToTask();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsSearching);

        var neteaseChip = vm.SearchSourceFilters.Single(f => f.ProviderId == "netease");
        var secondTask = vm.SelectSearchSourceFilterCommand.Execute(neteaseChip).ToTask();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsSearching);

        // 旧搜索先于新搜索晚到返回：既不能改结果，也不能把正在跑的新搜索的 IsSearching 清掉
        releaseFirst.SetResult(new SearchOutcome(
            new List<OnlineTrack> { new() { Id = "kugou:stale", Source = "kugou", Title = "Stale" } },
            new[] { new SourceSearchStatus("酷狗音乐", "ok", 1, null) }));
        await firstTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(vm.SearchResults);
        Assert.True(vm.IsSearching);

        // 新搜索完成：正常写入结果并复位状态
        releaseSecond.SetResult(new SearchOutcome(
            new List<OnlineTrack> { new() { Id = "netease:fresh", Source = "netease", Title = "Fresh" } },
            new[] { new SourceSearchStatus("网易云音乐", "ok", 1, null) }));
        await secondTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(new[] { "netease:fresh" }, vm.SearchResults.Select(t => t.Id).ToArray());
        Assert.False(vm.IsSearching);
        Assert.DoesNotContain("Stale", vm.SearchStatusMessage);
    }

    [Fact]
    public async Task Search_EditingQueryWhileSearching_CancelsInFlightAndResetsSearchingState()
    {
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TrackEnded).Returns(new Subject<Track?>());
        audio.Setup(x => x.TrackChanged).Returns(new Subject<Track?>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = new TaskCompletionSource<List<OnlineTrack>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var kugou = new ControllableDesktopMusicProvider("kugou", "酷狗音乐", isSlow: false, async (keyword, limit, ct) =>
        {
            started.TrySetResult();
            try
            {
                return await blocker.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                canceled.TrySetResult();
                throw;
            }
        });

        var broker = new MusicSourceBroker(kugou);
        using var vm = new PlaylistViewModel(audio.Object, broker, CreateTempPlaylistFile());

        vm.SearchText = "旧词";
        var searchTask = vm.SearchCommand.Execute().ToTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsSearching);

        // 搜索进行中修改搜索词：立即取消在途搜索并恢复可搜索状态
        vm.SearchText = "新词";
        Assert.False(vm.IsSearching);
        Assert.Contains("搜索词已更改", vm.SearchStatusMessage);

        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await searchTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(vm.IsSearching);
        Assert.Contains("搜索词已更改", vm.SearchStatusMessage);
        Assert.Empty(vm.SearchResults);
    }

    private sealed class ControllableDesktopMusicProvider(
        string id,
        string name,
        bool isSlow,
        Func<string, int, CancellationToken, Task<List<OnlineTrack>>> searchHandler) : IMusicProvider
    {
        public MusicProviderDescriptor Descriptor { get; } = new(id, name, ProviderNetworkScope.PublicInternet, IsSlowSource: isSlow);

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken cancellationToken)
            => searchHandler(keyword, limit, cancellationToken);

        public Task<MediaResolutionResult> ResolveAsync(
            ProviderTrackRef track,
            IReadOnlyDictionary<string, string>? providerMetadata,
            CancellationToken cancellationToken)
            => Task.FromResult(MediaResolutionResult.Playable(new ResolvedMedia(track, new Uri("https://example.com/stream.mp3"))));
    }

    private sealed class FakeDesktopMusicProvider(string id, string name, bool isSlow, List<OnlineTrack> hits) : IMusicProvider
    {
        public int SearchCalls { get; private set; }
        public MusicProviderDescriptor Descriptor { get; } = new(id, name, ProviderNetworkScope.PublicInternet, IsSlowSource: isSlow);

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken cancellationToken)
        {
            SearchCalls++;
            return Task.FromResult(hits.Take(limit).ToList());
        }

        public Task<MediaResolutionResult> ResolveAsync(
            ProviderTrackRef track,
            IReadOnlyDictionary<string, string>? providerMetadata,
            CancellationToken cancellationToken)
            => Task.FromResult(MediaResolutionResult.Playable(new ResolvedMedia(track, new Uri("https://example.com/stream.mp3"))));
    }
}
