using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Android.UI;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia.Controls;
using Button = Avalonia.Controls.Button;
using Avalonia.Media;
using Avalonia.Threading;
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
        Spacing = 8;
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

    private sealed class Library : StackPanel
    {
        private readonly PluginMusicProvider _plugin;
        private readonly MusicSourceBroker _broker;
        private readonly IAudioService _audio;
        private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap };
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

        private readonly StackPanel _actions = new() { Spacing = 5 };
        private CancellationTokenSource? _active;
        private PluginPlaylistContinuation? _continuation;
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
            Spacing = 6;
            var publisher = plugin.Publisher.Length == 64 ? plugin.Publisher[..8] + "…" + plugin.Publisher[^8..] : plugin.Publisher;
            Children.Add(new TextBlock { Text = plugin.Descriptor.DisplayName + " · " + publisher,
                TextWrapping = TextWrapping.Wrap });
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
            if (_plugin.Granted.HasFlag(Capability.Account))
            {
                if (account == null)
                    Add(T("查看账号", "Account"), ct => AccountAsync(Operation.Account, ct));
                else if (account.State == LoginState.SignedIn)
                {
                    var generation = _shown;
                    AddButton(T("退出登录", "Sign out"), () =>
                    {
                        if (generation != _plugin.Generation) { Reset(); return; }
                        _pendingSignOut = true;
                        _actions.Children.Clear();
                        _state.Text = T("确认退出此账号？", "Sign out of this account?");
                        Add(T("确认退出", "Confirm"), ct => AccountAsync(Operation.SignOut, ct));
                        Back();
                    });
                }
                else Add(T("扫码登录", "Scan to sign in"), LoginAsync);
            }
            if (_plugin.Granted.HasFlag(Capability.Playlists))
                Add(T("我的歌单", "Playlists"), ct => ListsAsync(null, ct));
        }

        private async Task AccountAsync(Operation operation, CancellationToken token)
        {
            var account = await _plugin.AccountAsync(operation, token);
            token.ThrowIfCancellationRequested();
            Home(account);
        }

        private void Back() => AddButton(T("返回", "Back"), Reset);

        private void AddButton(string title, Action click)
        {
            var button = new Button { Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap } };
            button.Click += (_, _) => click();
            _actions.Children.Add(button);
        }

        private void Add(string title, Func<CancellationToken, Task> action)
        {
            var generation = _shown;
            AddButton(title, () => _ = RunAsync(generation, action));
        }

        private async Task RunAsync(long generation, Func<CancellationToken, Task> action)
        {
            if (generation != _plugin.Generation) { Reset(); return; }
            using var request = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            _active = request;
            _state.Text = T("正在连接…", "Connecting…");
            _actions.Children.Clear();
            AddButton(T("取消", "Cancel"), Reset);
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
                        ? T("请扫码登录", "Scan to sign in") : T("请在手机上确认", "Confirm on your phone");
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
            var page = await _plugin.PlaylistsAsync(cursor, _shown, token, forceRefresh);
            token.ThrowIfCancellationRequested();
            _actions.Children.Clear();
            _state.Text = page.Items.Count == 0 ? T("暂无歌单", "No playlists") : T("我的歌单", "Playlists");
            Back();
            Add(T("刷新歌单", "Refresh playlists"), ct => ListsAsync(null, ct, forceRefresh: true));
            foreach (var item in page.Items)
                Add(item.Title, ct => TracksAsync(item, null, ct));
            if (page.NextCursor != null)
                Add(T("下一页", "Next page"), ct => ListsAsync(page.NextCursor, ct));
        }

        private async Task TracksAsync(Playlist list, string? cursor, CancellationToken token,
            List<OnlineTrack>? accumulated = null, bool forceRefresh = false, string? filter = null)
        {
            var page = await _plugin.TracksAsync(list.Id, cursor, _shown, token, forceRefresh);
            token.ThrowIfCancellationRequested();
            var items = accumulated != null ? new List<OnlineTrack>(accumulated) : new List<OnlineTrack>();
            items.AddRange(page.Items);
            RenderTracks(list, items, page.NextCursor, page.Generation, filter);
        }

        private void RenderTracks(Playlist list, List<OnlineTrack> items, string? nextCursor, long generation,
            string? filter)
        {
            _actions.Children.Clear();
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
                    ? T($"{list.Title} · 已加载 {items.Count} 首（还有更多）", $"{list.Title} · {items.Count} loaded (more available)")
                    : T($"{list.Title} · 共 {items.Count} 首", $"{list.Title} · {items.Count} tracks");
            }

            UpdateSummary(items.Count, false);
            Add(T("返回歌单", "Back to playlists"), ct => ListsAsync(null, ct));
            TextBox? filterBox = null;
            Add(T("刷新曲目", "Refresh tracks"), ct => TracksAsync(list, null, ct, forceRefresh: true, filter: filterBox?.Text));

            var trackListPanel = new StackPanel { Spacing = 5 };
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
            _actions.Children.Add(trackListPanel);

            void PopulateTrackRows(string? query)
            {
                trackListPanel.Children.Clear();
                var terms = string.IsNullOrWhiteSpace(query)
                    ? Array.Empty<string>()
                    : query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int visible = 0;
                for (int i = 0; i < items.Count; i++)
                {
                    var index = i;
                    var song = items[index];
                    var version = song.ProviderMetadata.TryGetValue("version", out var v) && !string.IsNullOrWhiteSpace(v)
                        ? v : null;
                    if (terms.Length > 0 && !terms.All(term =>
                        song.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        song.Artist.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        song.Album.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        (version != null && version.Contains(term, StringComparison.OrdinalIgnoreCase))))
                        continue;

                    visible++;
                    var versionSuffix = version != null ? $" ({version})" : string.Empty;
                    var title = song.Title + versionSuffix + " · " + song.Artist;
                    if (!_plugin.Granted.HasFlag(Capability.Resolve))
                        trackListPanel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
                    else if (_plugin.IsOfflineCheck)
                    {
                        var button = new Button { Content = new TextBlock { Text = T("验证授权 · ", "Check authorization · ") + title, TextWrapping = TextWrapping.Wrap } };
                        button.Click += (_, _) => _ = RunAsync(generation, async ct =>
                        {
                            var outcome = await _broker.ResolveTrackDetailedAsync(song, true, ct);
                            ct.ThrowIfCancellationRequested();
                            if (outcome.Failure == PlaybackFailureKind.AuthRequired)
                                Home(new AccountInfo(LoginState.SignedOut));
                            else
                            {
                                _actions.Children.Clear();
                                Add(T("返回曲目", "Back to tracks"), _ =>
                                {
                                    RenderTracks(list, items, nextCursor, generation, filterBox?.Text);
                                    return Task.CompletedTask;
                                });
                                Back();
                            }
                            _state.Text = PluginPlaybackFeedback.Message(outcome.Failure);
                        });
                        trackListPanel.Children.Add(button);
                    }
                    else
                    {
                        var button = new Button { Content = new TextBlock { Text = "▶ " + title, TextWrapping = TextWrapping.Wrap } };
                        button.Click += (_, _) =>
                        {
                            if (generation != _plugin.Generation) { Reset(); return; }
                            SetContinuation(null);
                            var snapshot = items.Select(t => t.ToTrack("")).ToList();
                            _audio.StartPlaybackContext(snapshot, index, contextName: list.Title);
                            if (nextCursor != null)
                                SetContinuation(new PluginPlaylistContinuation(_plugin, _audio, list, nextCursor, generation));
                        };
                        trackListPanel.Children.Add(button);
                    }
                }
                if (visible == 0 && terms.Length > 0)
                    trackListPanel.Children.Add(new TextBlock { Text = T("当前已加载曲目中无匹配项", "No matches in loaded tracks"), TextWrapping = TextWrapping.Wrap });
                UpdateSummary(visible, terms.Length > 0);
            }

            PopulateTrackRows(filter);
            if (nextCursor != null)
                Add(T("加载更多", "Load more"), ct => TracksAsync(list, nextCursor, ct, items, filter: filterBox?.Text));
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
        private readonly IDisposable? _trackSub;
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
            _trackSub = _audio.TrackChanged?.Subscribe(_ => TryLoadNextPageIfNearEnd());
            TryLoadNextPageIfNearEnd();
        }

        private void OnSessionChanged(object? sender, EventArgs e) => Dispose();

        internal void TryLoadNextPageIfNearEnd()
        {
            if (Volatile.Read(ref _disposed) != 0 || _nextCursor is null || _loadedExtraPages >= MaxExtraPages)
                return;
            if (_plugin.Generation != _generation || _plugin.IsSuspended)
            {
                Dispose();
                return;
            }
            if (!string.Equals(_audio.PlaybackContextName, _list.Title, StringComparison.Ordinal))
            {
                Dispose();
                return;
            }
            var queue = _audio.PlaybackQueue;
            var currentIndex = _audio.PlaybackQueueIndex;
            if (queue.Count == 0)
                return;
            if (currentIndex >= 0 && queue.Count - 1 - currentIndex > PrefetchTailThreshold)
                return;
            if (Interlocked.Exchange(ref _loading, 1) != 0)
                return;
            _ = LoadNextPageAsync();
        }

        private async Task LoadNextPageAsync()
        {
            try
            {
                var cursor = _nextCursor;
                if (cursor is null || Volatile.Read(ref _disposed) != 0)
                    return;
                var page = await _plugin.TracksAsync(_list.Id, cursor, _generation, _cts.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0 ||
                    page.Generation != _generation ||
                    _plugin.Generation != _generation ||
                    _plugin.IsSuspended ||
                    !string.Equals(_audio.PlaybackContextName, _list.Title, StringComparison.Ordinal))
                {
                    Dispose();
                    return;
                }

                _loadedExtraPages++;
                _nextCursor = page.NextCursor;
                foreach (var song in page.Items)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;
                    _audio.AddToQueue(song.ToTrack(""));
                }

                if (_nextCursor is null || _loadedExtraPages >= MaxExtraPages)
                    Dispose();
            }
            catch (Exception)
            {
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
            _trackSub?.Dispose();
            try { _cts.Cancel(); } catch { }
            _cts.Dispose();
        }
    }
}
