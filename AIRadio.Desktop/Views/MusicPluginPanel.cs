using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Android.UI;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia;
using Avalonia.Controls;
using Button = Avalonia.Controls.Button;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TuanRadio.Plugins;
using static AIRadio.Desktop.Services.AppLanguage;

namespace AIRadio.Desktop.Views;

// Both hosts use this view. It never starts a request just because settings opened.
internal sealed class MusicPluginPanel : StackPanel
{
    private readonly MusicSourceBroker _broker;
    private readonly IAudioService _audio;
    private bool _subscribed;
    private TopLevel? _hostTopLevel;

    public MusicPluginPanel(MusicSourceBroker broker, IAudioService audio)
    {
        _broker = broker;
        _audio = audio;
        Spacing = 10;
        AttachedToVisualTree += (_, _) =>
        {
            AttachLifetimeSubscriptions();
            Refresh(this, EventArgs.Empty);
        };
        DetachedFromVisualTree += (_, _) => DetachLifetimeSubscriptions();
    }

    private void AttachLifetimeSubscriptions()
    {
        if (!_subscribed)
        {
            _broker.ProviderConfigurationChanged += Refresh;
            AppLanguage.Changed += OnLanguageChanged;
            _subscribed = true;
        }
        var topLevel = TopLevel.GetTopLevel(this);
        if (!ReferenceEquals(_hostTopLevel, topLevel))
        {
            if (_hostTopLevel != null)
                _hostTopLevel.Closed -= OnTopLevelClosed;
            _hostTopLevel = topLevel;
            if (_hostTopLevel != null)
                _hostTopLevel.Closed += OnTopLevelClosed;
        }
    }

    private void DetachLifetimeSubscriptions()
    {
        if (_subscribed)
        {
            _broker.ProviderConfigurationChanged -= Refresh;
            AppLanguage.Changed -= OnLanguageChanged;
            _subscribed = false;
        }
        if (_hostTopLevel != null)
        {
            _hostTopLevel.Closed -= OnTopLevelClosed;
            _hostTopLevel = null;
        }
    }

    private void OnTopLevelClosed(object? sender, EventArgs e) => DetachLifetimeSubscriptions();

    private void OnLanguageChanged()
    {
        if (Avalonia.Application.Current == null)
            return;
        Refresh(this, EventArgs.Empty);
    }

    private void Refresh(object? sender, EventArgs args)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Refresh(sender, args));
            return;
        }
        // A worker may have queued this refresh before the window closed.
        if (!_subscribed)
            return;
        Children.Clear();
        foreach (var plugin in _broker.Plugins)
            if (_broker.IsProviderEnabled(plugin.Descriptor.Id) &&
                (plugin.Granted & (Capability.Account | Capability.Playlists)) != 0)
                Children.Add(new Library(plugin, _audio, _broker));
    }

    internal Task PendingContinuation => Task.WhenAll(Children.OfType<Library>().Select(l => l.PendingContinuation));

    private sealed class Library : StackPanel
    {
        private readonly PluginMusicProvider _plugin;
        private readonly MusicSourceBroker _broker;
        private readonly IAudioService _audio;
        private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78 };
        private static readonly ConditionalWeakTable<IAudioService, ContinuationSlot> ActiveContinuations = new();

        private sealed class ContinuationSlot
        {
            private readonly object _gate = new();
            private PluginPlaylistContinuation? _current;

            internal void Replace(PluginPlaylistContinuation? next)
            {
                PluginPlaylistContinuation? previous;
                lock (_gate)
                {
                    previous = _current;
                    _current = next;
                }
                previous?.Dispose();
            }

            internal void ClearIf(PluginPlaylistContinuation? expected)
            {
                PluginPlaylistContinuation? toDispose = null;
                lock (_gate)
                {
                    if (expected == null || ReferenceEquals(_current, expected))
                    {
                        toDispose = _current;
                        _current = null;
                    }
                }
                toDispose?.Dispose();
            }
        }

        private readonly StackPanel _actions = new() { Spacing = 6 };
        private CancellationTokenSource? _active;
        private PluginPlaylistContinuation? _continuation;
        private sealed record Snapshot(string Id, long Generation, List<OnlineTrack> Items, string? Next, long Saved)
        {
            internal string? Filter { get; set; }
            internal int Start { get; set; }
        }
        private Snapshot? _lastList;
        private const int RowsPerView = 100;
        internal Task PendingContinuation => _continuation?.PendingLoad ?? Task.CompletedTask;
        private long _shown;
        private bool _needsReset;
        private bool _pendingSignOut;
        private bool _subscribedSession;
        private TopLevel? _hostTopLevel;

        public Library(PluginMusicProvider plugin, IAudioService audio, MusicSourceBroker broker)
        {
            _broker = broker;
            _plugin = plugin;
            _audio = audio;
            Spacing = 5;
            var name = new TextBlock
            {
                Text = plugin.Descriptor.DisplayName,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            _state.IsVisible = false;
            _state.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBlock.TextProperty)
                    _state.IsVisible = !string.IsNullOrEmpty(_state.Text);
            };
            Children.Add(name);
            Children.Add(_state);
            Children.Add(_actions);
            AttachedToVisualTree += (_, _) =>
            {
                if (!_subscribedSession)
                {
                    plugin.SessionChanged += SessionChanged;
                    _subscribedSession = true;
                }
                var topLevel = TopLevel.GetTopLevel(this);
                if (!ReferenceEquals(_hostTopLevel, topLevel))
                {
                    if (_hostTopLevel != null)
                        _hostTopLevel.Closed -= OnTopLevelClosed;
                    _hostTopLevel = topLevel;
                    if (_hostTopLevel != null)
                        _hostTopLevel.Closed += OnTopLevelClosed;
                }
                if (_needsReset || _shown != _plugin.Generation)
                {
                    _needsReset = false;
                    Reset();
                }
            };
            DetachedFromVisualTree += (_, _) => DetachLifetimeSubscriptions(stopContinuation: false);
            EffectiveViewportChanged += (_, e) =>
            {
                if (!IsEffectivelyVisible && (_active != null || _pendingSignOut)) Reset();
            };
            Reset();
        }

        private void DetachLifetimeSubscriptions(bool stopContinuation)
        {
            if (_subscribedSession)
            {
                _plugin.SessionChanged -= SessionChanged;
                _subscribedSession = false;
            }
            if (_hostTopLevel != null)
            {
                _hostTopLevel.Closed -= OnTopLevelClosed;
                _hostTopLevel = null;
            }
            // Avalonia is traversing the subtree. Only cancel here, rebuild on attach.
            if (_active != null || _pendingSignOut)
                _needsReset = true;
            _active?.Cancel();
            _active = null;
            _pendingSignOut = false;
            if (stopContinuation)
                StopContinuation();
        }

        private void StopContinuation()
        {
            var current = _continuation;
            _continuation = null;
            if (ActiveContinuations.TryGetValue(_audio, out var slot))
                slot.ClearIf(current);
            else
                current?.Dispose();
        }

        private void SetContinuation(PluginPlaylistContinuation? next)
        {
            _continuation = next;
            ActiveContinuations.GetOrCreateValue(_audio).Replace(next);
        }

        private void OnTopLevelClosed(object? sender, EventArgs e) => DetachLifetimeSubscriptions(stopContinuation: true);

        private void SessionChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() =>
        {
            _lastList = null;
            StopContinuation();
            if (_subscribedSession && _active == null && _shown != _plugin.Generation) Reset();
        });

        private void Reset()
        {
            _pendingSignOut = false;
            _active?.Cancel();
            _active = null;
            Home(null);
        }

        private static WrapPanel Toolbar() => new()
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6
        };

        private static Button CreateButton(string title, Action click, bool listRow = false)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
                MinHeight = listRow ? 36 : 34
            };
            if (listRow)
            {
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.HorizontalContentAlignment = HorizontalAlignment.Left;
                button.Background = Brushes.Transparent;
                button.BorderBrush = new SolidColorBrush(Color.FromArgb(48, 128, 148, 162));
                button.BorderThickness = new Thickness(0, 0, 0, 1);
                button.CornerRadius = new CornerRadius(4);
                button.Padding = new Thickness(8, 6);
            }
            button.Click += (_, _) => click();
            return button;
        }

        private void AddTo(Panel container, string title, Action click, bool listRow = false)
            => container.Children.Add(CreateButton(title, click, listRow));

        private void AddAsyncTo(Panel container, string title, Func<CancellationToken, Task> action, bool listRow = false,
            Action? onCancel = null)
        {
            var generation = _shown;
            AddTo(container, title, () => _ = RunAsync(generation, action, onCancel), listRow);
        }

        private ScrollViewer? FindScrollViewer()
            => this.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();

        private void RestoreScroll(ScrollViewer? scroller, Vector offset)
        {
            if (scroller == null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_subscribedSession) return;
                scroller.UpdateLayout();
                scroller.Offset = offset;
            }, DispatcherPriority.Background);
        }

        private void Home(AccountInfo? account)
        {
            _pendingSignOut = false;
            _shown = _plugin.Generation;
            _actions.Children.Clear();
            _state.Text = account?.State switch
            {
                LoginState.SignedIn => account.DisplayName ?? T("已登录", "Signed in"),
                LoginState.Expired => T("二维码已过期", "QR code expired"),
                LoginState.SignedOut => T("未登录", "Signed out"),
                _ => ""
            };
            var bar = Toolbar();
            if (_plugin.Granted.HasFlag(Capability.Account))
            {
                if (account == null)
                {
                    AddAsyncTo(bar, T("登录", "Sign in"), async ct =>
                    {
                        var current = await _plugin.AccountAsync(Operation.Account, ct);
                        ct.ThrowIfCancellationRequested();
                        if (current.State == LoginState.SignedIn) Home(current);
                        else await LoginAsync(ct);
                    });
                    AddAsyncTo(bar, T("查看账号", "Account"), ct => AccountAsync(Operation.Account, ct));
                }
                else if (account.State == LoginState.SignedIn)
                {
                    var generation = _shown;
                    AddTo(bar, T("退出登录", "Sign out"), () =>
                    {
                        if (generation != _plugin.Generation) { Reset(); return; }
                        _pendingSignOut = true;
                        _actions.Children.Clear();
                        _state.Text = T("确认退出此账号？", "Sign out of this account?");
                        var confirmBar = Toolbar();
                        AddAsyncTo(confirmBar, T("确认退出", "Confirm"), ct => AccountAsync(Operation.SignOut, ct));
                        AddTo(confirmBar, T("取消", "Cancel"), Reset);
                        _actions.Children.Add(confirmBar);
                    });
                }
                else AddAsyncTo(bar, T("扫码登录", "Scan to sign in"), LoginAsync);
            }
            if (_plugin.Granted.HasFlag(Capability.Playlists))
                AddAsyncTo(bar, T("我的歌单", "Playlists"), ct => ListsAsync(null, ct));
            _actions.Children.Add(bar);
        }

        private async Task AccountAsync(Operation operation, CancellationToken token)
        {
            var account = await _plugin.AccountAsync(operation, token);
            token.ThrowIfCancellationRequested();
            Home(account);
        }

        private async Task RunAsync(long generation, Func<CancellationToken, Task> action, Action? onCancel = null)
        {
            if (generation != _plugin.Generation) { Reset(); return; }
            using var request = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            _active = request;
            _state.Text = T("正在连接…", "Connecting…");
            _actions.Children.Clear();
            var cancelBar = Toolbar();
            AddTo(cancelBar, T("取消", "Cancel"), () =>
            {
                if (onCancel == null || generation != _plugin.Generation)
                {
                    Reset();
                    return;
                }
                _pendingSignOut = false;
                if (_active == request) _active = null;
                request.Cancel();
                onCancel();
            });
            _actions.Children.Add(cancelBar);
            try { await action(request.Token); }
            catch (PluginLibraryException ex) when (_active == request)
            {
                Home(ex.Reason == Status.SignIn ? new AccountInfo(LoginState.SignedOut) : null);
                _state.Text = ex.Reason switch
                {
                    Status.SignIn => T("读取歌单需要重新登录。", "Sign in to read playlists."),
                    Status.Verification => T("请先完成音源账号验证。", "Verify your account with the provider first."),
                    Status.Region => T("当前地区无法读取歌单。", "Playlists are unavailable in your region."),
                    Status.Missing => T("歌单或分页已失效，请重新打开歌单。", "Playlist or page expired. Reopen playlists."),
                    _ => T("歌单暂时不可用，请稍后重试。", "Playlists unavailable. Try again later.")
                };
            }
            catch (Exception)
            {
                if (_active == request)
                {
                    Home(null);
                    _state.Text = T("操作未完成，请检查登录状态并重试。", "Check sign-in and try again.");
                }
            }
            finally
            {
                if (_active == request)
                {
                    _active = null;
                    if (_shown != _plugin.Generation) Reset();
                }
            }
        }

        private async Task LoginAsync(CancellationToken token)
        {
            var response = await _plugin.AccountAsync(Operation.BeginLogin, token);
            token.ThrowIfCancellationRequested();
            if (response.QrUrl == null) { Home(response); return; }
            var challenge = response.Challenge;
            Image? qrImage = null;
            Avalonia.Media.Imaging.WriteableBitmap? qr = null;
            try
            {
                qr = QrCodeBitmapRenderer.Render(response.QrUrl) ?? throw new InvalidOperationException();
                qrImage = new Image { Source = qr, Width = qr.PixelSize.Width, Height = qr.PixelSize.Height };
                _actions.Children.Insert(0, qrImage);
                while (response.State is LoginState.Waiting or LoginState.Confirming)
                {
                    _state.Text = response.State == LoginState.Waiting
                        ? OperatingSystem.IsAndroid()
                            ? T("请用另一台设备上的平台应用扫码。也可取消，稍后登录。",
                                "Scan with the provider app on another device, or cancel and sign in later.")
                            : T("请扫码登录", "Scan to sign in")
                        : T("请在手机上确认", "Confirm on your phone");
                    await Task.Delay(2000, token);
                    response = await _plugin.AccountAsync(Operation.PollLogin, token, challenge);
                    token.ThrowIfCancellationRequested();
                }
                challenge = null;
                Home(response);
            }
            finally
            {
                if (qrImage != null)
                {
                    qrImage.Source = null;
                    _actions.Children.Remove(qrImage);
                }
                qr?.Dispose();
                if (challenge != null)
                {
                    try { await _plugin.AccountAsync(Operation.CancelLogin, CancellationToken.None, challenge); }
                    catch (Exception) { /* The session may already have been removed. */ }
                }
            }
        }

        private async Task ListsAsync(string? cursor, CancellationToken token, bool forceRefresh = false)
        {
            var generation = _shown;
            var page = await _plugin.PlaylistsAsync(cursor, generation, token, forceRefresh);
            token.ThrowIfCancellationRequested();
            if (generation != _plugin.Generation) throw new OperationCanceledException();
            if (forceRefresh) _lastList = null;
            _actions.Children.Clear();
            _state.Text = page.Items.Count == 0 ? T("暂无歌单", "No playlists") : T("我的歌单", "Playlists");
            var bar = Toolbar();
            AddTo(bar, T("← 返回", "← Back"), Reset);
            AddAsyncTo(bar, T("刷新", "Refresh"), ct => ListsAsync(null, ct, forceRefresh: true));
            _actions.Children.Add(bar);

            var listPanel = new StackPanel { Spacing = 2 };
            foreach (var item in page.Items)
                AddAsyncTo(listPanel, item.Title, ct => TracksAsync(item, null, ct), listRow: true);
            _actions.Children.Add(listPanel);

            if (page.NextCursor != null)
            {
                var footer = Toolbar();
                AddAsyncTo(footer, T("下一页", "Next page"), ct => ListsAsync(page.NextCursor, ct));
                _actions.Children.Add(footer);
            }
        }

        private async Task TracksAsync(Playlist list, string? cursor, CancellationToken token,
            List<OnlineTrack>? accumulated = null, bool forceRefresh = false, string? filter = null,
            ScrollViewer? scroller = null, Vector? scrollOffset = null, bool scan = false, int start = 0)
        {
            var generation = _shown;
            // Returning to the same list can reuse the current session's recent snapshot.
            // For an older snapshot, keep a read-only preview visible during revalidation.
            if (cursor == null && !forceRefresh && _lastList is { } cached && cached.Id == list.Id &&
                cached.Generation == generation && !_plugin.IsSuspended)
            {
                var age = Environment.TickCount64 - cached.Saved;
                if (age < 300_000 && filter == null)
                {
                    filter = cached.Filter;
                    start = cached.Start;
                }
                if (age < 60_000)
                {
                    RenderTracks(list, cached.Items, cached.Next, generation, filter, start: start);
                    return;
                }
                if (age < 300_000)
                {
                    _state.Text = T("正在更新 · 上次浏览的曲目", "Refreshing · recently viewed tracks");
                    foreach (var song in cached.Items.Take(RowsPerView))
                        _actions.Children.Add(new TextBlock { Text = $"{song.Title} · {song.Artist}", TextWrapping = TextWrapping.Wrap });
                    forceRefresh = true;
                }
                else _lastList = null;
            }
            var items = accumulated != null ? new List<OnlineTrack>(accumulated) : new List<OnlineTrack>();
            var seen = new HashSet<string>(items.Select(t => t.Id), StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var budget = scan ? 60 : 1;
            try
            {
                do
                {
                    if (cursor != null && !cursors.Add(cursor)) throw new PluginLibraryException(Status.Missing);
                    var page = await _plugin.TracksAsync(list.Id, cursor, generation, token, forceRefresh);
                    token.ThrowIfCancellationRequested();
                    if (generation != _plugin.Generation || _plugin.IsSuspended) throw new OperationCanceledException();
                    foreach (var song in page.Items)
                        if (seen.Add(song.Id)) items.Add(song);
                    cursor = page.NextCursor;
                    if (scan)
                    {
                        _state.Text = T($"正在搜索全歌单 · {items.Count} 首", $"Searching playlist · {items.Count} tracks");
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        token.ThrowIfCancellationRequested();
                        if (generation != _plugin.Generation || _plugin.IsSuspended) throw new OperationCanceledException();
                    }
                } while (cursor != null && --budget > 0);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && generation == _plugin.Generation && !_plugin.IsSuspended &&
                ex is PluginLibraryException { Reason: Status.Unavailable } or TimeoutException or OperationCanceledException)
            {
                if (cursor != null && accumulated != null)
                {
                    if (items.Count > accumulated.Count)
                        _lastList = new(list.Id, generation, items, cursor, Environment.TickCount64);
                    RenderTracks(list, items, cursor, generation, filter, retry: true, start: start);
                }
                else if (_lastList is { } saved && saved.Id == list.Id && saved.Generation == generation &&
                         Environment.TickCount64 - saved.Saved < 300_000)
                {
                    RenderTracks(list, saved.Items, saved.Next, generation, filter, start: start, fromCache: true);
                }
                else throw;
                if (scrollOffset is { } savedOffset) RestoreScroll(scroller, savedOffset);
                return;
            }
            catch (PluginLibraryException)
            {
                _lastList = null;
                throw;
            }
            _lastList = new(list.Id, generation, items, cursor, Environment.TickCount64);
            RenderTracks(list, items, cursor, generation, filter, start: start);
            if (scrollOffset is { } restoredOffset) RestoreScroll(scroller, restoredOffset);
        }

        private void RenderTracks(Playlist list, List<OnlineTrack> items, string? nextCursor, long generation,
            string? filter, bool retry = false, int start = 0, bool fromCache = false)
        {
            _actions.Children.Clear();
            if (fromCache)
                _actions.Children.Add(new TextBlock { Text = T("刷新失败，当前显示缓存。", "Refresh failed. Showing cached tracks."), TextWrapping = TextWrapping.Wrap });
            void UpdateSummary(int visibleCount, bool filtering)
            {
                if (items.Count == 0)
                {
                    _state.Text = T($"{list.Title} · 暂无歌曲", $"{list.Title} · No tracks");
                    return;
                }
                if (filtering)
                {
                    _state.Text = T($"{list.Title} · 匹配 {visibleCount} / {items.Count} 首",
                        $"{list.Title} · {visibleCount} of {items.Count} matched");
                    return;
                }
                _state.Text = nextCursor != null
                    ? T($"{list.Title} · 已加载 {items.Count} 首+", $"{list.Title} · {items.Count}+ loaded")
                    : T($"{list.Title} · 共 {items.Count} 首", $"{list.Title} · {items.Count} tracks");
            }

            UpdateSummary(items.Count, false);
            var bar = Toolbar();
            TextBox? filterBox = null;
            void RestoreCurrentView(ScrollViewer? scroller, Vector savedOffset, string? savedFilter)
            {
                RenderTracks(list, items, nextCursor, generation, savedFilter, retry, start, fromCache);
                RestoreScroll(scroller, savedOffset);
            }
            AddAsyncTo(bar, T("← 歌单", "← Playlists"), ct => ListsAsync(null, ct));
            AddTo(bar, T("刷新", "Refresh"), () =>
            {
                var scroller = FindScrollViewer();
                var savedOffset = scroller?.Offset ?? default;
                var savedFilter = filterBox?.Text;
                _ = RunAsync(generation,
                    ct => TracksAsync(list, null, ct, forceRefresh: true, filter: savedFilter, scroller: scroller,
                        scrollOffset: savedOffset, start: start),
                    onCancel: () => RestoreCurrentView(scroller, savedOffset, savedFilter));
            });
            if (nextCursor != null)
                AddTo(bar, T("搜索全歌单", "Search entire playlist"), () =>
                {
                    var scroller = FindScrollViewer();
                    var offset = scroller?.Offset ?? default;
                    var query = filterBox?.Text;
                    _ = RunAsync(generation, ct => TracksAsync(list, nextCursor, ct, items, filter: query, scan: true, start: start),
                        () => RestoreCurrentView(scroller, offset, query));
                });
            _actions.Children.Add(bar);

            var trackListPanel = new StackPanel { Spacing = 2 };
            var navigation = Toolbar();
            var previousQuery = filter;
            // 当前快照内翻组只访问可见行，保留原下标以便从筛选结果定位到完整队列。
            List<int>? matches = null;
            if (items.Count > 0 || !string.IsNullOrEmpty(filter))
            {
                filterBox = new TextBox
                {
                    Text = filter,
                    Watermark = T("筛选歌名、歌手或专辑", "Filter title, artist, or album"),
                    MaxLength = 120
                };
                filterBox.TextChanged += (_, _) =>
                {
                    // Avalonia can deliver a queued change after navigation.
                    if (_actions.Children.Contains(filterBox)) PopulateTrackRows(filterBox.Text);
                };
                _actions.Children.Add(filterBox);
            }
            _actions.Children.Add(navigation);
            _actions.Children.Add(trackListPanel);

            void PopulateTrackRows(string? query)
            {
                trackListPanel.Children.Clear();
                navigation.Children.Clear();
                var narrow = matches != null && !string.IsNullOrWhiteSpace(previousQuery) &&
                    query?.StartsWith(previousQuery, StringComparison.OrdinalIgnoreCase) == true;
                var candidates = narrow ? matches : null;
                if (!string.Equals(previousQuery ?? "", query ?? "", StringComparison.Ordinal))
                {
                    start = 0;
                    matches = null;
                }
                previousQuery = query;
                var filtering = !string.IsNullOrWhiteSpace(query);
                if (filtering && matches == null)
                {
                    var terms = MusicLibraryIndex.SearchTerms(query);
                    matches = new();
                    for (int row = 0; row < (candidates?.Count ?? items.Count); row++)
                    {
                        var i = candidates?[row] ?? row;
                        var item = items[i];
                        if (MusicLibraryIndex.Matches(terms, item.Title, item.Artist, item.Album,
                            item.ProviderMetadata.GetValueOrDefault("version"))) matches.Add(i);
                    }
                }
                var visible = matches?.Count ?? items.Count;
                if (start >= visible) start = 0;
                if (_lastList is { } saved && ReferenceEquals(saved.Items, items) && saved.Generation == generation)
                {
                    saved.Filter = query;
                    saved.Start = start;
                }
                for (int i = start; i < Math.Min(visible, start + RowsPerView); i++)
                {
                    var index = matches?[i] ?? i;
                    var song = items[index];
                    var version = song.ProviderMetadata.TryGetValue("version", out var v) && !string.IsNullOrWhiteSpace(v)
                        ? v : null;
                    var versionSuffix = version != null ? $" ({version})" : string.Empty;
                    var title = song.Title + versionSuffix + " · " + song.Artist;
                    if (!_plugin.Granted.HasFlag(Capability.Resolve))
                        trackListPanel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4) });
                    else if (_plugin.IsOfflineCheck)
                    {
                        var button = CreateButton(T("验证授权 · ", "Check authorization · ") + title, () => _ = RunAsync(generation, async ct =>
                        {
                            var outcome = await _broker.ResolveTrackDetailedAsync(song, true, ct);
                            ct.ThrowIfCancellationRequested();
                            if (outcome.Failure == PlaybackFailureKind.AuthRequired)
                                Home(new AccountInfo(LoginState.SignedOut));
                            else
                            {
                                _actions.Children.Clear();
                                var backBar = Toolbar();
                                AddAsyncTo(backBar, T("← 返回曲目", "← Back to tracks"), _ =>
                                {
                                    RenderTracks(list, items, nextCursor, generation, filterBox?.Text);
                                    return Task.CompletedTask;
                                });
                                AddTo(backBar, T("返回", "Back"), Reset);
                                _actions.Children.Add(backBar);
                            }
                            _state.Text = PluginPlaybackFeedback.Message(outcome.Failure);
                        }), listRow: true);
                        trackListPanel.Children.Add(button);
                    }
                    else
                    {
                        var button = CreateButton("▶ " + title, () =>
                        {
                            if (generation != _plugin.Generation) { Reset(); return; }
                            SetContinuation(null);
                            var snapshot = items.Select(t => t.ToTrack("")).ToList();
                            _audio.StartPlaybackContext(snapshot, index, contextName: list.Title);
                            if (nextCursor != null)
                                SetContinuation(new PluginPlaylistContinuation(_plugin, _audio, list, nextCursor, generation));
                        }, listRow: true);
                        trackListPanel.Children.Add(button);
                    }
                }
                if (start > 0)
                    AddTo(navigation, T("上一组", "Previous group"), () => { start -= RowsPerView; PopulateTrackRows(query); });
                if (visible > RowsPerView)
                    navigation.Children.Add(new TextBlock { Text = $"{start + 1}–{Math.Min(visible, start + RowsPerView)} / {visible}" });
                if (visible > start + RowsPerView)
                    AddTo(navigation, T("下一组", "Next group"), () => { start += RowsPerView; PopulateTrackRows(query); });
                if (visible == 0 && filtering)
                    trackListPanel.Children.Add(new TextBlock
                    {
                        Text = T("当前已加载曲目中无匹配项", "No matches in loaded tracks"),
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.78,
                        FontSize = 12,
                        Margin = new Thickness(8, 4)
                    });
                UpdateSummary(visible, filtering);
            }

            PopulateTrackRows(filter);
            if (nextCursor != null)
            {
                var footer = Toolbar();
                var label = retry ? T("重试加载更多", "Retry loading more") : T("加载更多", "Load more");
                AddTo(footer, label, () =>
                {
                    var scroller = FindScrollViewer();
                    var savedOffset = scroller?.Offset ?? default;
                    var savedFilter = filterBox?.Text;
                    _ = RunAsync(generation,
                        ct => TracksAsync(list, nextCursor, ct, items, filter: savedFilter, scroller: scroller, scrollOffset: savedOffset, start: start),
                        onCancel: () => RestoreCurrentView(scroller, savedOffset, savedFilter));
                });
                _actions.Children.Add(footer);
            }
        }
    }

    /// <summary>
    /// 歌单跨页按需续载器：当播放位置接近当前已入队曲目末尾（≤ 3 首）时，按同一会话代次拉取下一页并追加至队列；
    /// 绝不提前取流，换号、停用、切换播放上下文或达到页数上限时自动停止。
    /// </summary>
    internal sealed class PluginPlaylistContinuation : IDisposable
    {
        private const int MaxExtraPages = 20;
        private const int PrefetchTailThreshold = 3;

        private readonly PluginMusicProvider _plugin;
        private readonly IAudioService _audio;
        private readonly Playlist _list;
        private readonly long _generation;
        private readonly CancellationTokenSource _cts = new();
        private readonly System.Reactive.Disposables.SingleAssignmentDisposable _trackSub = new();
        private string? _nextCursor;
        private int _loadedExtraPages;
        private int _loading;
        private int _disposed;

        internal PluginPlaylistContinuation(PluginMusicProvider plugin, IAudioService audio, Playlist list,
            string nextCursor, long generation)
        {
            _plugin = plugin;
            _audio = audio;
            _list = list;
            _nextCursor = nextCursor;
            _generation = generation;
            _plugin.SessionChanged += OnSessionChanged;
            // A synchronous first notification can finish the continuation before Subscribe returns.
            _trackSub.Disposable = _audio.TrackChanged?.Subscribe(_ => TryLoadNextPageIfNearEnd());
            TryLoadNextPageIfNearEnd();
        }

        private void OnSessionChanged(object? sender, EventArgs e) => Dispose();

        private bool IsCurrent()
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (_plugin.Generation == _generation && !_plugin.IsSuspended &&
                string.Equals(_audio.PlaybackContextName, _list.Title, StringComparison.Ordinal))
                return true;
            Dispose();
            return false;
        }

        internal void TryLoadNextPageIfNearEnd()
        {
            if (!IsCurrent()) return;
            var queue = _audio.PlaybackQueue;
            var index = _audio.PlaybackQueueIndex;
            if (queue.Count == 0 || index < 0 || queue.Count - 1 - index > PrefetchTailThreshold)
                return;
            if (Interlocked.CompareExchange(ref _loading, 1, 0) != 0)
                return;
            PendingLoad = LoadNextPageAsync();
        }

        internal Task PendingLoad { get; private set; } = Task.CompletedTask;

        private async Task LoadNextPageAsync()
        {
            try
            {
                while (_nextCursor is { } cursor && _loadedExtraPages < MaxExtraPages && IsCurrent())
                {
                    var page = await _plugin.TracksAsync(_list.Id, cursor, _generation, _cts.Token);
                    if (!IsCurrent() || page.Generation != _generation) break;
                    var existing = new HashSet<string>(
                        _audio.PlaybackQueue.Select(t => t.SourceId).OfType<string>(), StringComparer.Ordinal);
                    bool appended = false;
                    foreach (var song in page.Items)
                    {
                        if (!IsCurrent()) return;
                        var track = song.ToTrack("");
                        if (!string.IsNullOrEmpty(track.SourceId) && !existing.Add(track.SourceId))
                            continue;
                        _audio.AddToQueue(track);
                        appended = true;
                    }
                    _loadedExtraPages++;
                    _nextCursor = page.NextCursor;
                    if (_nextCursor == null || _nextCursor == cursor || _loadedExtraPages >= MaxExtraPages) break;
                    // No new track means there may be no future TrackChanged to trigger another fetch.
                    if (appended) return;
                }
                Dispose();
            }
            catch (Exception)
            {
                // Transient fetch failures or cancellation simply stop prefetching without disturbing playback.
                Dispose();
            }
            finally
            {
                Interlocked.Exchange(ref _loading, 0);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _plugin.SessionChanged -= OnSessionChanged;
            try { _cts.Cancel(); } catch { /* ignore */ }
            _cts.Dispose();
            _trackSub.Dispose();
        }
    }
}
