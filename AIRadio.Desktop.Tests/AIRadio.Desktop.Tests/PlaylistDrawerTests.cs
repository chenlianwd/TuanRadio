using System;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Moq;
using ReactiveUI;
using Xunit;
using PlaylistDrawer = AIRadio.Desktop.Views.PlaylistDrawer;

namespace AIRadio.Desktop.Tests;

// 歌单列表操作增强的 UI 接线锚定：主歌单行 ▶/多选模式、在播高亮 class、收藏行 ❤️、
// 头部过滤/清空控件、右键菜单项矩阵与拖拽落点纯函数。遵循"绑定断言 + 命令直驱"
// 惯例（headless 下未渲染窗口无法可靠投递指针输入，行为由 PlaylistViewModelTests 覆盖）。
public class PlaylistDrawerTests
{
    [AvaloniaTheory]
    [InlineData(320, true)]
    [InlineData(360, false)]
    [InlineData(760, true)]
    [InlineData(760, false)]
    public void DiagnosticsAndDiscoveryAreLocalAndDuplicateSelectionKeepsFirstCopy(int width, bool dark)
    {
        var language = AppLanguage.Current;
        var theme = new FluentTheme();
        var window = new Window
        {
            Width = width, Height = 640,
            RequestedThemeVariant = dark ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light
        };
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            Application.Current!.Styles.Add(theme);
            AppLanguage.Apply("en");
            var audio = new Mock<IAudioService>();
            Track Song(int id) => new() { SourceId = $"audius:{id}", Title = id == 1
                ? string.Concat(Enumerable.Repeat("特别现场录音 Long live recording ", 5)) : $"Song {id}", Artist = "Test" };
            var queue = Enumerable.Range(1, 20).Select(Song).Append(Song(1)).ToArray();
            audio.SetupGet(a => a.PlaybackQueue).Returns(queue);
            var broker = new Mock<AIRadio.Desktop.Services.Music.IMusicSourceBroker>();
            broker.Setup(b => b.GetHealthSnapshots()).Returns(() =>
                [new SourceHealthSnapshot("Local demo", null, null, 5, 2, 3, TimeSpan.FromSeconds(12)),
                 new SourceHealthSnapshot("Server", null, null, 0, 0, 0, TimeSpan.Zero) { ConfigurationHint = AppLanguage.T("尚未配置", "Setup needed") },
                 new SourceHealthSnapshot("Offline", null, null, 0, 0, 0, TimeSpan.Zero) { Enabled = false, ConfigurationHint = "Setup needed" }]);
            var station = new RecommendationService(Mock.Of<ILLMService>(), broker.Object);
            var workspace = new LibraryWorkspace(new FixedAppPaths(dir.FullName), audio.Object, station,
                () => Task.FromResult(LibraryBundle.Empty), (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
            using var panel = new ListeningPanel(workspace);
            window.Content = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
            window.Show();
            void CheckLayout()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.InRange(panel.Bounds.Width, 1, width);
                foreach (var button in panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                {
                    var left = button.TranslatePoint(default, panel)!.Value.X;
                    Assert.InRange(left + button.Bounds.Width, 1, panel.Bounds.Width + 1);
                }
            }
            void Tap(string title)
            {
                CheckLayout();
                var button = panel.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, title));
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            }
            Tap("Playback diagnostics");
            Tap("Refresh status");
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains("Local demo · Paused, retry in about 12s · 2/5") == true);
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "Server · Setup needed");
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "Offline · Disabled");
            AppLanguage.Apply("zh");
            panel.ApplyLanguage();
            CheckLayout();
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "Server · 尚未配置");
            AppLanguage.Apply("en");
            panel.ApplyLanguage();
            broker.Verify(b => b.GetHealthSnapshots(), Times.Exactly(4));
            broker.VerifyNoOtherCalls();
            Tap("Queue & picks");
            Tap("Recommendation preferences");
            Tap("Explore 75%");
            Assert.Equal(75, station.Discovery.Percent);
            Tap("Automatic");
            Assert.Null(station.Discovery.Percent);
            Tap("Back");
            Tap("Edit queue copy");
            Tap("Select duplicates");
            Dispatcher.UIThread.RunJobs();
            var duplicate = Assert.Single(panel.GetVisualDescendants().OfType<CheckBox>(), b => b.IsChecked == true);
            Assert.StartsWith("21.", duplicate.Content?.ToString());
            CheckLayout();
            var title = Assert.Single(duplicate.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.StartsWith("21.") == true);
            Assert.True(title.TextLayout.TextLines.Count > 1);
            Tap("Exclude");
            Assert.Equal(21, workspace.Queue.Length);
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "0 / 20 selected");
        }
        finally { window.Close(); Application.Current!.Styles.Remove(theme); AppLanguage.Apply(language); dir.Delete(true); }
    }

    [AvaloniaFact]
    public async Task DraftAndArtistEditorsStayLocalUntilPlayAndKeepLockedSlots()
    {
        var language = AppLanguage.Current;
        var dir = Directory.CreateTempSubdirectory();
        var window = new Window();
        try
        {
            AppLanguage.Apply("en");
            var paths = new FixedAppPaths(dir.FullName);
            var model = Mock.Of<ILLMService>();
            using var profile = new ListeningProfileService(model, paths);
            await profile.LoadAsync(default);
            Assert.True(profile.RememberArtist("a", "Singer One"));
            var audio = new Mock<IAudioService>();
            audio.SetupGet(a => a.PlaybackQueue).Returns(Array.Empty<Track>());
            var music = new Mock<IMusicSearchService>();
            music.Setup(m => m.SearchAsync(It.IsAny<string>(), 8)).ReturnsAsync(
                new[] { "A", "B", "C" }.Select(n => new OnlineTrack
                    { Id = "audius:" + n, Artist = n, Title = "Song " + n, Source = "audius" }).ToList());
            music.Setup(m => m.GetPlayUrlAsync(It.IsAny<string>())).ReturnsAsync("https://example.invalid/audio");
            var station = new RecommendationService(model, music.Object, profile);
            var program = await station.CreateProgramAsync(new() { SkipLlm = true });
            Assert.Equal(3, program.Tracks.Count);
            var workspace = new LibraryWorkspace(paths, audio.Object, station, () => Task.FromResult(LibraryBundle.Empty),
                (_, _) => Task.CompletedTask, _ => Task.CompletedTask) { DjId = () => "a" };
            using var panel = new ListeningPanel(workspace);
            window.Content = panel;
            window.Show();
            void Tap(string label, int at = 0)
            {
                Dispatcher.UIThread.RunJobs();
                var button = panel.GetVisualDescendants().OfType<Button>().Where(b => Equals(b.Content, label)).ElementAt(at);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            }
            Tap("Queue & picks");
            Tap("DJ memory");
            Tap("Edit");
            Assert.Equal("Singer One", panel.GetVisualDescendants().OfType<TextBox>().Single().Text);
            Tap("Back");
            Tap("Plan a program");
            Tap("Lock", 1);
            Tap("Move down");
            audio.Verify(a => a.StartPlaybackContext(It.IsAny<System.Collections.Generic.IEnumerable<Track>>(),
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
            Tap("Play and replace queue");
            var order = program.Tracks.Select(p => p.Track).Reverse().ToArray();
            audio.Verify(a => a.StartPlaybackContext(It.Is<System.Collections.Generic.IEnumerable<Track>>(t => t.SequenceEqual(order)),
                0, false, "My program"), Times.Once);
        }
        finally
        {
            window.Close();
            AppLanguage.Apply(language);
            dir.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task Transfer_OffersDistinctPrivateInterfacesInPreferredOrder()
    {
        using var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        var language = AppLanguage.Current;
        var window = new Window();
        try
        {
            AppLanguage.Apply("en");
            using var panel = new ListeningPanel(vm.CreateWorkspace()!,
                ["127.0.0.1", "172.20.10.2", "192.168.70.61", "172.20.10.2", "203.0.113.9", "::1"]);
            window.Content = panel;
            window.Show();
            var transfer = panel.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Backup & sync"));
            transfer.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var picker = Assert.Single(panel.GetVisualDescendants().OfType<ComboBox>());
            Assert.Equal("172.20.10.2", picker.SelectedItem);
            Assert.Equal(2, picker.ItemCount);
            picker.SelectedIndex = 1;
            AppLanguage.Apply("zh");
            panel.ApplyLanguage();
            Assert.Equal("192.168.70.61", picker.SelectedItem);
            var code = Assert.Single(panel.GetVisualDescendants().OfType<TextBox>());
            code.Text = "expired";
            await panel.CompleteTransferAsync(Task.FromException<LibraryBundle?>(
                new System.Text.Json.JsonException("private")), CancellationToken.None);
            Assert.True(string.IsNullOrEmpty(code.Text));
        }
        finally { window.Close(); AppLanguage.Apply(language); }
    }

    [AvaloniaFact]
    public async Task Transfer_SeparatesDeadlineFromCancellation_AndTranslatesRetryHint()
    {
        using var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        using var panel = new ListeningPanel(vm.CreateWorkspace()!);
        var status = panel.Children.OfType<TextBlock>().Single();
        var language = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("en");
            var cancelled = new CancellationToken(true);
            var expired = Task.FromCanceled<LibraryBundle?>(cancelled);
            await panel.CompleteTransferAsync(expired, CancellationToken.None);
            Assert.Contains("new code", status.Text);
            Assert.Contains("different subnets", status.Text);
            AppLanguage.Apply("zh");
            panel.ApplyLanguage();
            Assert.Contains("同一局域网", status.Text);
            var timeout = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut);
            await panel.CompleteTransferAsync(Task.FromException<LibraryBundle?>(timeout), CancellationToken.None);
            Assert.Contains("同步超时", status.Text);
            Assert.Contains("不同子网", status.Text);
            Assert.Contains("新配对码", status.Text);
            var unreachable = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostUnreachable);
            await panel.CompleteTransferAsync(Task.FromException<LibraryBundle?>(new IOException("private", unreachable)), CancellationToken.None);
            Assert.Contains("设备隔离", status.Text);
            Assert.DoesNotContain("private", status.Text);
            var refused = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
            await panel.CompleteTransferAsync(Task.FromException<LibraryBundle?>(refused), CancellationToken.None);
            Assert.Contains("拒绝连接", status.Text);
            await panel.CompleteTransferAsync(Task.FromException<LibraryBundle?>(new System.Security.Authentication.AuthenticationException()), CancellationToken.None);
            Assert.Contains("配对验证失败", status.Text);
            await panel.CompleteTransferAsync(Task.FromException<LibraryBundle?>(
                new System.Text.Json.JsonException("private")), CancellationToken.None);
            Assert.Contains("同步内容无效", status.Text);
            Assert.DoesNotContain("private", status.Text);
            await panel.CompleteTransferAsync(expired, cancelled);
            Assert.Equal("已取消。", status.Text);
            var song = new LibrarySong("audius:demo", "Demo", "Artist", "", 1234, null, null, null);
            var incoming = LibraryBundle.Empty with { Favorites = [song], Lists = [new("Evening", [song])] };
            await panel.CompleteTransferAsync(Task.FromResult<LibraryBundle?>(incoming), CancellationToken.None);
            AppLanguage.Apply("en");
            panel.ApplyLanguage();
            Assert.Equal("Add 1 favorite, 1 playlist, 0 DJs. Skip 0 duplicates.", status.Text);
        }
        finally { AppLanguage.Apply(language); }
    }

    [AvaloniaFact]
    public void LibraryRow_PlayButtonAndMultiSelect_Wired()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out var audio);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 0;
            var first = new Track { SourceId = "kugou:a", Title = "A" };
            vm.PlaylistVM.Tracks.Add(first);
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");
            var list = drawer.FindControl<ListBox>("LibraryList")
                ?? throw new InvalidOperationException("LibraryList not found");

            // 多选改造锚定：点行=选中而非播放（播放由行内 ▶ 承接）
            Assert.Equal(Avalonia.Controls.SelectionMode.Multiple, list.SelectionMode);

            var row = list.GetRealizedContainers().OfType<ListBoxItem>()
                .FirstOrDefault(item => ReferenceEquals(item.Content, first))
                ?? throw new InvalidOperationException("library row not realized");
            var playButton = row.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Command == vm.PlaylistVM.PlayFromLibraryCommand)
                ?? throw new InvalidOperationException("▶ button not wired");
            Assert.Equal(first, playButton.CommandParameter);
            Assert.Contains(vm.PlaylistVM.PlayFromLibraryCommand,
                row.GetVisualDescendants().OfType<Button>().Select(button => button.Command));
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void NowPlaying_RowClassFlipsOnTrackChanged()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out var audio);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            var track = new Track { SourceId = "kugou:a", Title = "A" };
            vm.PlaylistVM.Tracks.Add(track);

            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            // 加载真实色板：在播高亮断言要读到生效 Background（DynamicResource 须可解析）
            window.Resources.MergedDictionaries.Add((ResourceDictionary)AvaloniaXamlLoader.Load(
                new Uri("avares://AIRadio/Themes/Colors.axaml")));
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 0;
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");
            Avalonia.Controls.Border? RowBorder() => drawer.GetVisualDescendants()
                .OfType<Avalonia.Controls.Border>()
                .SingleOrDefault(b => b.Classes.Contains("library-row") && Equals(b.DataContext, track));

            var border = RowBorder() ?? throw new InvalidOperationException("library row border not found");
            Assert.DoesNotContain("playing", border.Classes);

            var subject = (Subject<Track?>)audio.Object.TrackChanged;
            subject.OnNext(track);
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("playing", border.Classes);
            Assert.True(track.IsNowPlaying);
            // 生效值锚定（防样式静默失效）：playing 态描边翻为 AccentGreen（Dark=#56F5C4）、
            // 行背景保持卡片色（在播态不叠 tint——Light 档叠 tint 底正文对比度不达 4.5:1）
            var playingBorderBrush = Assert.IsType<Avalonia.Media.Immutable.ImmutableSolidColorBrush>(
                border.GetValue(Avalonia.Controls.Border.BorderBrushProperty));
            Assert.Equal(0xFF56F5C4u, playingBorderBrush.Color.ToUInt32());
            var playingBackground = Assert.IsType<Avalonia.Media.Immutable.ImmutableSolidColorBrush>(
                border.GetValue(Avalonia.Controls.Border.BackgroundProperty));
            Assert.Equal(0xCC202126u, playingBackground.Color.ToUInt32());

            subject.OnNext(null);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("playing", border.Classes);
            var idleBorderBrush = Assert.IsType<Avalonia.Media.Immutable.ImmutableSolidColorBrush>(
                border.GetValue(Avalonia.Controls.Border.BorderBrushProperty));
            Assert.Equal(0x253D3D4Au, idleBorderBrush.Color.ToUInt32());
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void FavoritesRow_UnfavoriteButtonWired()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            var track = new Track { SourceId = "kugou:a", Title = "A" };
            vm.PlaylistVM.Tracks.Add(track);
            vm.PlaylistVM.ToggleFavoriteCommand.Execute(track).Subscribe();

            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 1; // 收藏页
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");
            var favoritesList = drawer.FindControl<ListBox>("FavoritesList")
                ?? throw new InvalidOperationException("FavoritesList not found");
            var row = favoritesList.GetRealizedContainers().OfType<ListBoxItem>()
                .FirstOrDefault(item => ReferenceEquals(item.Content, track))
                ?? throw new InvalidOperationException("favorites row not realized");

            // 收藏页取消收藏断头路修复锚定：行内 ❤️ 必须接 ToggleFavoriteCommand
            Assert.Contains(row.GetVisualDescendants().OfType<Button>(),
                button => button.Command == vm.PlaylistVM.ToggleFavoriteCommand);
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void FavoritesTab_DualSubTabs_And_RadioStationsList_Wired()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            var song = new Track { SourceId = "kugou:a", Title = "Song A" };
            var radioStation = new Track
            {
                Id = "radio-browser:st1",
                SourceId = "radio-browser:st1",
                Title = "Radio Station 1",
                DeclaredCodec = "MP3",
                DeclaredBitrateKbps = 128
            };

            vm.PlaylistVM.Tracks.Add(song);
            vm.PlaylistVM.ToggleFavoriteCommand.Execute(song).Subscribe();
            vm.PlaylistVM.ToggleFavoriteCommand.Execute(radioStation).Subscribe();

            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 1; // 收藏页
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");

            // 1. 默认歌曲子标签，FavoritesList 渲染歌曲
            var favoritesList = drawer.FindControl<ListBox>("FavoritesList")
                ?? throw new InvalidOperationException("FavoritesList not found");
            Assert.True(favoritesList.IsVisible);

            // 2. 切换到电台子标签 (FavoriteSubTabIndex = 1)
            vm.PlaylistVM.SetFavoriteSubTabCommand.Execute(1).Subscribe();
            Dispatcher.UIThread.RunJobs();

            var favoriteStationsList = drawer.FindControl<ListBox>("FavoriteStationsList")
                ?? throw new InvalidOperationException("FavoriteStationsList not found");
            Assert.True(favoriteStationsList.IsVisible);

            var row = favoriteStationsList.GetRealizedContainers().OfType<ListBoxItem>()
                .FirstOrDefault(item => ReferenceEquals(item.Content, radioStation))
                ?? throw new InvalidOperationException("favorite radio station row not realized");

            // 电台行内含有 ToggleFavoriteCommand（取消收藏）与 PlayFavoriteCommand（调频收听）
            Assert.Contains(row.GetVisualDescendants().OfType<Button>(),
                button => button.Command == vm.PlaylistVM.ToggleFavoriteCommand);
            Assert.Contains(row.GetVisualDescendants().OfType<Button>(),
                button => button.Command == vm.PlaylistVM.PlayFavoriteCommand);

            var recent = drawer.GetVisualDescendants().OfType<Button>().Single(button =>
                button.Command == vm.PlaylistVM.SetFavoriteSubTabCommand && Equals(button.CommandParameter, 2));
            Assert.True(recent.IsEffectivelyVisible);
            recent.Command!.Execute(recent.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.True(drawer.FindControl<ListBox>("RecentMusicList")!.IsEffectivelyVisible);
            Assert.False(favoriteStationsList.IsEffectivelyVisible);
            Assert.False(favoritesList.IsEffectivelyVisible);
            Assert.NotEmpty(vm.PlaylistVM.RecentStatus);
            vm.PlaylistVM.ConfirmRecentClear = true;
            ((System.Windows.Input.ICommand)vm.ToggleLibraryCommand).Execute(null);
            ((System.Windows.Input.ICommand)vm.ToggleLibraryCommand).Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsLibraryOpen);
            Assert.False(vm.PlaylistVM.ConfirmRecentClear);

            var daily = drawer.GetVisualDescendants().OfType<Button>().Single(button =>
                Equals(button.Content, vm.PlaylistVM.DailyLabel));
            daily.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var panel = drawer.FindDescendantOfType<ListeningPanel>();
            Assert.NotNull(panel);
            var tabs = panel.Children.OfType<WrapPanel>().First().Children.OfType<Button>().ToList();
            var language = AppLanguage.Current;
            try
            {
                var name = panel.GetVisualDescendants().OfType<TextBox>().Single();
                name.Text = "Morning";
                AppLanguage.Apply(language == "en" ? "zh" : "en");
                panel.ApplyLanguage();
                Assert.Equal(AppLanguage.T("每日节目", "Daily radio"), tabs[0].Content);
                Assert.Equal(AppLanguage.T("为当前队列命名", "Name the current queue"), name.Watermark);
                Assert.Equal("Morning", name.Text);
                tabs[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                var favorites = panel.GetVisualDescendants().OfType<CheckBox>().First();
                Assert.Equal(AppLanguage.T("收藏", "Favorites"), favorites.Content);
                favorites.IsChecked = false;
                AppLanguage.Apply(language);
                panel.ApplyLanguage();
                Assert.Equal(AppLanguage.T("收藏", "Favorites"), favorites.Content);
                Assert.False(favorites.IsChecked);
            }
            finally { AppLanguage.Apply(language); }
            foreach (var i in new[] { 1, 0, 1 })
            {
                tabs[i].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(i == 1 ? 4 : 0, panel.GetVisualDescendants().OfType<CheckBox>().Count());
            }
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void HeaderControls_FilterLocateClear_Wired()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 0;
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");

            // 过滤框：VM → 控件单向可见（TwoWay 的源到目标侧）
            vm.PlaylistVM.LibraryFilterText = "周杰伦";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(drawer.GetVisualDescendants().OfType<TextBox>(), box => box.Text == "周杰伦");

            // 清空按钮：命令与武装态文案直连
            var clearButton = drawer.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Command == vm.PlaylistVM.ClearPlaylistCommand)
                ?? throw new InvalidOperationException("clear button not wired");
            Assert.Equal(vm.PlaylistVM.ClearPlaylistButtonText, clearButton.Content);
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void LibraryDrag_PointerPressOnRowRecordsDragOrigin()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            var track = new Track { SourceId = "kugou:a", Title = "A" };
            vm.PlaylistVM.Tracks.Add(track);

            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 0;
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");
            var border = drawer.GetVisualDescendants().OfType<Avalonia.Controls.Border>()
                .SingleOrDefault(b => b.Classes.Contains("library-row") && Equals(b.DataContext, track))
                ?? throw new InvalidOperationException("library row border not found");
            var windowPoint = border.TranslatePoint(new Avalonia.Point(5, 5), window)
                ?? throw new InvalidOperationException("cannot translate border position");

            // 真实指针按下（行内非按钮区域）：隧道订阅必须先于 ListBox 选择类处理器
            // 收到事件并记录拖拽起点与行归属（普通冒泡注册会被选择的 Handled 拦截恒收不到）
            window.MouseMove(windowPoint);
            window.MouseDown(windowPoint, Avalonia.Input.MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var drawerType = typeof(PlaylistDrawer);
            var originField = drawerType.GetField("_libraryDragOrigin",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var oldIndexField = drawerType.GetField("_libraryDragOldIndex",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(originField);
            Assert.NotNull(oldIndexField);
            Assert.NotNull(originField.GetValue(drawer));
            // 唯一曲目行：按下即锁定索引 0（Moved 现找会在行边界带抓错行）
            Assert.Equal(0, oldIndexField.GetValue(drawer));

            // 松手清理（防悬停幽灵拖拽）
            window.MouseUp(windowPoint, Avalonia.Input.MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(originField.GetValue(drawer));
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void LibraryMultiSelect_RealPointerSelectionFlowsToViewModel()
    {
        // TwoWay 绑定端到端锚定：ListBox.SelectedItems 是 DirectProperty（getter 返回的
        // 集合实例原地增删、属性变更零通知），OneWayToSource 永不推送 VM——批量命令的
        // 选择通道必须经 TwoWay 由控件采纳 VM 集合实例来打通
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            var first = new Track { SourceId = "kugou:a", Title = "A" };
            var second = new Track { SourceId = "kugou:b", Title = "B" };
            vm.PlaylistVM.Tracks.Add(first);
            vm.PlaylistVM.Tracks.Add(second);

            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 0;
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");
            var list = drawer.FindControl<ListBox>("LibraryList")
                ?? throw new InvalidOperationException("LibraryList not found");
            Avalonia.Point RowPoint(Track track) => drawer.GetVisualDescendants()
                .OfType<Avalonia.Controls.Border>()
                .Single(b => b.Classes.Contains("library-row") && Equals(b.DataContext, track))
                .TranslatePoint(new Avalonia.Point(150, 5), window)
                ?? throw new InvalidOperationException("cannot translate row position");

            // SelectionMode.Multiple = Explorer 风格：单击单选（替换）、Ctrl+点击加选
            var firstPoint = RowPoint(first);
            window.MouseMove(firstPoint);
            window.MouseDown(firstPoint, Avalonia.Input.MouseButton.Left);
            window.MouseUp(firstPoint, Avalonia.Input.MouseButton.Left);
            var secondPoint = RowPoint(second);
            window.MouseMove(secondPoint);
            window.MouseDown(secondPoint, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.Control);
            window.MouseUp(secondPoint, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, vm.PlaylistVM.SelectedLibraryTracks.Count);
            Assert.Contains(first, vm.PlaylistVM.SelectedLibraryTracks);
            Assert.Contains(second, vm.PlaylistVM.SelectedLibraryTracks);
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // ==== 右键菜单项矩阵（纯函数） ====

    [Fact]
    public void BuildRowMenuEntries_LibrarySingleSelection_NoBatchEntries()
    {
        var entries = PlaylistDrawer.BuildRowMenuEntries(PlaylistDrawer.PlaylistListKind.Library, selectionCount: 1);
        var actions = entries.Where(e => !e.IsSeparator).Select(e => e.Action).ToArray();
        Assert.Equal(new[]
        {
            PlaylistDrawer.PlaylistMenuAction.PlayNext,
            PlaylistDrawer.PlaylistMenuAction.Enqueue,
            PlaylistDrawer.PlaylistMenuAction.CopyInfo,
            PlaylistDrawer.PlaylistMenuAction.Remove,
        }, actions);
    }

    [Fact]
    public void BuildRowMenuEntries_LibraryMultiSelection_IncludesBatchEntriesWithCount()
    {
        var entries = PlaylistDrawer.BuildRowMenuEntries(PlaylistDrawer.PlaylistListKind.Library, selectionCount: 3);
        var actions = entries.Where(e => !e.IsSeparator).Select(e => e.Action).ToArray();
        Assert.Equal(new[]
        {
            PlaylistDrawer.PlaylistMenuAction.PlayNext,
            PlaylistDrawer.PlaylistMenuAction.Enqueue,
            PlaylistDrawer.PlaylistMenuAction.CopyInfo,
            PlaylistDrawer.PlaylistMenuAction.RemoveSelected,
            PlaylistDrawer.PlaylistMenuAction.FavoriteSelected,
            PlaylistDrawer.PlaylistMenuAction.Remove,
        }, actions);
        Assert.Contains(entries, e => e.Action == PlaylistDrawer.PlaylistMenuAction.RemoveSelected && e.Header.Contains('3'));
        Assert.Contains(entries, e => e.Action == PlaylistDrawer.PlaylistMenuAction.FavoriteSelected && e.Header.Contains('3'));
    }

    [Fact]
    public void BuildRowMenuEntries_FavoritesAndSearch_QueueAndCopyOnly()
    {
        foreach (var kind in new[]
                 { PlaylistDrawer.PlaylistListKind.Favorites, PlaylistDrawer.PlaylistListKind.Search })
        {
            var entries = PlaylistDrawer.BuildRowMenuEntries(kind, selectionCount: 5);
            var actions = entries.Where(e => !e.IsSeparator).Select(e => e.Action).ToArray();
            Assert.Equal(new[]
            {
                PlaylistDrawer.PlaylistMenuAction.PlayNext,
                PlaylistDrawer.PlaylistMenuAction.Enqueue,
                PlaylistDrawer.PlaylistMenuAction.CopyInfo,
            }, actions);
        }
    }

    // ==== 拖拽落点纯函数 ====

    [Fact]
    public void ComputeDropInsertIndex_HitsRowUpperHalfBeforeIt_AndFallsThroughToEnd()
    {
        var rows = new (int Index, double Top, double Height)[]
        {
            (0, 0, 40),
            (1, 48, 40),
            (2, 96, 40),
        };

        // 第 1 行上半区：插到最前
        Assert.Equal(0, PlaylistDrawer.ComputeDropInsertIndex(rows, y: 10, fallbackIndex: 3));
        // 第 1 行下半区：插到第 2 行（索引 1）之前
        Assert.Equal(1, PlaylistDrawer.ComputeDropInsertIndex(rows, y: 30, fallbackIndex: 3));
        // 第 2 行上半区：插到第 2 行（索引 1）之前
        Assert.Equal(1, PlaylistDrawer.ComputeDropInsertIndex(rows, y: 60, fallbackIndex: 3));
        // 第 2 行下半区：插到第 3 行（索引 2）之前
        Assert.Equal(2, PlaylistDrawer.ComputeDropInsertIndex(rows, y: 80, fallbackIndex: 3));
        // 越过所有已实现行：列表末尾
        Assert.Equal(3, PlaylistDrawer.ComputeDropInsertIndex(rows, y: 500, fallbackIndex: 3));
        // 空行集合（虚拟化未实现任何行）：回落末尾
        Assert.Equal(2, PlaylistDrawer.ComputeDropInsertIndex(Array.Empty<(int, double, double)>(), y: 5, fallbackIndex: 2));
    }

    [AvaloniaFact]
    public void KugouTab_SortComboBox_WiredAndUpdatesSelectedOption()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            vm.IsLibraryOpen = true;
            vm.PlaylistVM.TabIndex = 4; // 酷狗歌单页
            Dispatcher.UIThread.RunJobs();

            var drawer = window.FindDescendantOfType<PlaylistDrawer>()
                ?? throw new InvalidOperationException("PlaylistDrawer not found");
            var sortCombo = drawer.FindControl<ComboBox>("KugouSortComboBox")
                ?? throw new InvalidOperationException("KugouSortComboBox not found");

            Assert.True(sortCombo.IsEffectivelyVisible);
            Assert.Same(vm.PlaylistVM.KugouSortOptions, sortCombo.ItemsSource);
            Assert.Equal(4, vm.PlaylistVM.KugouSortOptions.Count);
            Assert.Equal(ViewModels.KugouSortKind.DefaultOrder,
                Assert.IsType<ViewModels.KugouSortOption>(sortCombo.SelectedItem).Kind);

            var reverseOption = vm.PlaylistVM.KugouSortOptions.First(o => o.Kind == ViewModels.KugouSortKind.ReverseOrder);
            sortCombo.SelectedItem = reverseOption;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(ViewModels.KugouSortKind.ReverseOrder, vm.PlaylistVM.SelectedKugouSortOption?.Kind);

            // 下拉框绑定态下切换语言：选中项文案切为英文且保持倒序，不退回 null 或默认顺序
            AppLanguage.Apply("en");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ViewModels.KugouSortKind.ReverseOrder, vm.PlaylistVM.SelectedKugouSortOption?.Kind);
            var rebound = Assert.IsType<ViewModels.KugouSortOption>(sortCombo.SelectedItem);
            Assert.Equal(ViewModels.KugouSortKind.ReverseOrder, rebound.Kind);
            Assert.Equal("Reverse Order", rebound.DisplayName);
        }
        finally
        {
            AppLanguage.Apply("zh");
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
