using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Button = Avalonia.Controls.Button;
using CheckBox = Avalonia.Controls.CheckBox;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;

namespace AIRadio.Desktop.Views;

internal sealed class ListeningPanel : StackPanel, IDisposable
{
    private readonly LibraryWorkspace _workspace;
    private readonly StackPanel _page = new() { Spacing = 8 };
    private readonly StackPanel _result = new() { Spacing = 6 };
    private readonly StackPanel _preview = new() { Spacing = 6 };
    private readonly TextBlock _status = Label("");
    private readonly TextBox _invite = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _favorites = Choice(T("收藏", "Favorites"), true);
    private readonly CheckBox _lists = Choice(T("歌单", "Playlists"), true);
    private readonly CheckBox _hosts = Choice(T("主播人设", "DJ profiles"), false);
    private readonly CheckBox _prefs = Choice(T("播报与调频音效", "Speech and radio effects"), false);
    private readonly Button _cancel;
    private readonly WrapPanel _choices;
    private readonly string[] _addresses;
    private Avalonia.Controls.ComboBox? _network;
    private CancellationTokenSource? _active;
    private bool _showingDiagnostics;
    private bool _disposed;

    internal ListeningPanel(LibraryWorkspace workspace, IReadOnlyList<string>? addresses = null)
    {
        _workspace = workspace;
        _choices = Row(_favorites, _lists, _hosts, _prefs);
        _addresses = addresses?.Where(a => IPAddress.TryParse(a, out var ip) &&
            !IPAddress.IsLoopback(ip) && LibraryTransfer.Local(ip)).Distinct().ToArray() ?? [];
        if (!OperatingSystem.IsWindows())
        {
            _invite.MaxLength = 256;
            _invite.PasswordChar = '•';
            TextInputOptions.SetContentType(_invite, TextInputContentType.Password);
            TextInputOptions.SetIsSensitive(_invite, true);
            TextInputOptions.SetShowSuggestions(_invite, false);
            TextInputOptions.SetAutoCapitalization(_invite, false);
        }
        Spacing = 10;
        _cancel = new Button { IsVisible = false };
        SetCaption(_cancel, T("取消", "Cancel"));
        _cancel.Click += (_, _) => _active?.Cancel();
        Children.Add(Row(Action(T("每日节目", "Daily radio"), DailyPage),
            Action(T("备份与同步", "Backup & sync"), TransferPage),
            Action(T("队列与推荐", "Queue & picks"), QueuePage),
            Run(T("浏览曲库", "Explore library"), Explore),
            Action(T("播放诊断", "Playback diagnostics"), DiagnosticsPage), _cancel));
        Children.Add(_status);
        Children.Add(_page);
        Children.Add(_preview);
        Children.Add(_result);
        DetachedFromVisualTree += (_, _) =>
        {
            _active?.Cancel();
            _invite.Text = "";
        };
        foreach (var box in new[] { _favorites, _lists, _hosts, _prefs })
            box.IsCheckedChanged += (_, _) => _preview.Children.Clear();
        DailyPage();
    }

    public void Dispose()
    {
        _disposed = true;
        _active?.Cancel();
        _invite.Text = "";
    }

    // 保留当前表单、预览和配对会话，只更新可翻译的文案。用户输入的歌单名和曲名不参与翻译。
    private readonly record struct Caption(string Zh, string? En)
    {
        public static implicit operator Caption(string text) => new(text, null);
    }

    private static Caption T(string zh, string en) => new(zh, en);
    private Caption Status { set => SetCaption(_status, value); }

    private static void SetCaption(Control control, Caption caption)
    {
        control.Tag = caption.En == null ? null : (object)caption;
        var text = caption.En == null ? caption.Zh : AppLanguage.T(caption.Zh, caption.En);
        switch (control)
        {
            case TextBlock label: label.Text = text; break;
            case TextBox input: input.Watermark = text; break;
            case ContentControl button: button.Content = text; break;
        }
    }

    internal void ApplyLanguage()
    {
        // 音源配置和播放失败提示由服务按当前语言生成，切换语言时重新读取本机快照。
        if (_showingDiagnostics && !_disposed)
        {
            var status = _status.Tag;
            DiagnosticsPage();
            if (status is Caption message) Status = message;
        }
        foreach (var control in this.GetLogicalDescendants().OfType<Control>().ToArray())
            if (control.Tag is Caption caption) SetCaption(control, caption);
    }

    private static CheckBox Choice(Caption text, bool selected)
    {
        var box = new CheckBox { IsChecked = selected, Margin = new Thickness(0,0,12,0) };
        SetCaption(box, text);
        return box;
    }

    private static TextBlock Label(Caption text)
    {
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        SetCaption(label, text);
        return label;
    }

    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel();
        foreach (var c in controls) row.Children.Add(c);
        return row;
    }

    private Button Action(Caption title, Action click)
    {
        var button = new Button { FontSize = 13, MinHeight = 34, Padding = new Thickness(10,5),
            Margin = new Thickness(0,0,5,4) };
        SetCaption(button, title);
        button.Click += (_, _) => { if (!_disposed && _active == null) click(); };
        return button;
    }

    private Button Run(Caption title, Func<CancellationToken, Task> work) =>
        Action(title, () => _ = ExecuteAsync(work));

    private async Task ExecuteAsync(Func<CancellationToken, Task> work)
    {
        using var operation = new CancellationTokenSource();
        _active = operation;
        _preview.IsEnabled = _result.IsEnabled = false;
        if (_network != null) _network.IsEnabled = false;
        foreach (var box in new[] { _favorites, _lists, _hosts, _prefs }) box.IsEnabled = false;
        Status = T("处理中…", "Working…");
        _cancel.IsVisible = true;
        try { await work(operation.Token); }
        catch (OperationCanceledException) { Status = T("已取消或超时。", "Cancelled or timed out."); }
        catch (AggregateException) { Status = T("恢复失败，部分修改无法撤销，请核对本机资料。", "Restore failed. Check local data for incomplete rollback."); }
        catch (Exception ex)
        {
            Status = ex switch
            {
                LibraryChangedException =>
                    T("本机资料已变更，请重新打开列表或预览后再确认。", "Local data changed. Reopen the list or preview before confirming."),
                InvalidDataException or System.Text.Json.JsonException or FormatException =>
                    T("内容为空、重复、格式不支持或超出限制。", "Empty, duplicate, unsupported or oversized data."),
                System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException =>
                    T("请检查同一局域网、配对码与防火墙后重试。", "Check network, pairing code and firewall."),
                _ => T("操作未完成，请检查权限或连接后重试。", "Check permissions or connection and try again.")
            };
        }
        finally
        {
            _active = null;
            _preview.IsEnabled = _result.IsEnabled = true;
            if (_network != null) _network.IsEnabled = true;
            foreach (var box in new[] { _favorites, _lists, _hosts, _prefs }) box.IsEnabled = true;
            _cancel.IsVisible = false;
            if (OperatingSystem.IsWindows()) _invite.Text = "";
        }
    }

    private void Reset()
    {
        _showingDiagnostics = false;
        _network = null;
        _invite.Text = "";
        _page.Children.Clear();
        _result.Children.Clear();
        _preview.Children.Clear();
        Status = "";
    }

    private void DailyPage()
    {
        Reset();
        var name = new TextBox { MaxLength = 80 };
        SetCaption(name, T("为当前队列命名", "Name the current queue"));
        _page.Children.Add(Label(T("首次选时段会生成节目。已有节目可离线查看，刷新后保留旧版。", "Choose a slot to create a program. Saved editions are available offline.")));
        _page.Children.Add(Row(Run(T("晨间", "Morning"), ct => Daily(false, false, ct)),
            Run(T("晚间", "Evening"), ct => Daily(true, false, ct)),
            Run(T("历史与歌单", "Saved lists"), _ => Browse()),
            Action(T("七日回顾", "Weekly recap"), () =>
            {
                _preview.Children.Clear();
                _result.Children.Clear();
                Status = _workspace.WeeklyRecap();
            })));
        var scenes = Row();
        foreach (var scene in new[] { T("通勤轻快", "Upbeat commute"), T("加班专注", "Work focus"),
            T("雨天爵士", "Rainy jazz"), T("周末放松", "Weekend chill"), T("深夜轻音乐", "Late night ambient") })
            scenes.Children.Add(Run(scene, async ct =>
            {
                var list = await _workspace.SceneAsync(AppLanguage.T(scene.Zh, scene.En!), ct);
                if (list != null) ShowList(list);
                else Status = T("未找到可播歌曲。", "No playable songs.");
            }));
        _page.Children.Add(scenes);
        _page.Children.Add(name);
        _page.Children.Add(Run(T("保存当前队列", "Save queue"), async ct =>
        {
            await _workspace.SaveQueueAsync(name.Text?.Trim() ?? "");
            name.Text = "";
            await Browse();
        }));
    }

    private async Task Explore(CancellationToken token)
    {
        Reset();
        var library = await _workspace.BrowseMusicAsync(token);
        token.ThrowIfCancellationRequested();
        var search = new TextBox { MaxLength = 120 };
        SetCaption(search, T("搜索歌名、歌手或专辑", "Search titles, artists or albums"));
        var favorites = Choice(T("只看收藏", "Favorites only"), false);
        var mode = 0;
        var offset = 0;
        var scope = library.Songs;
        var title = "";
        var back = new Stack<(LibrarySong[] Songs, string Title, int Mode, int Offset)>();
        void Open(LibrarySong[] songs, string heading, int grouping = 0)
        {
            back.Push((scope, title, mode, offset));
            (scope, title, mode, offset) = (songs, heading, grouping, 0);
            Draw();
        }
        void Home(int grouping)
        {
            back.Clear();
            (scope, title, mode, offset) = (library.Songs, "", grouping, 0);
            Draw();
        }
        void Draw()
        {
            _result.Children.Clear();
            if (back.Count > 0)
                _result.Children.Add(Action(T("← 返回", "← Back"), () =>
                {
                    (scope, title, mode, offset) = back.Pop();
                    Draw();
                }));
            var songs = back.Count == 0 ? library.Search(search.Text, favorites.IsChecked == true)
                : favorites.IsChecked == true ? scope.Where(library.IsFavorite).ToArray() : scope;
            if (offset >= songs.Length) offset = 0;
            var prefix = title.Length == 0 ? "" : title + " · ";
            Status = T($"{prefix}本机收录 {songs.Length} 首", $"{prefix}{songs.Length} tracks on this device");
            if (songs.Length == 0)
            {
                _result.Children.Add(Label(T("没有符合条件的已收录歌曲。", "No matching songs on this device.")));
                return;
            }
            _result.Children.Add(Row(Action(T("播放全部", "Play all"), () =>
                _workspace.PlayList(new(title.Length == 0 ? AppLanguage.T("曲库", "Library") : title, songs))),
                Action(T("整理与分类", "Organize"), () => Edit(songs.ToList()))));
            const int size = 20;
            var count = songs.Length;
            if (mode != 0)
            {
                var groups = songs.Where(s => mode == 1 ? !string.IsNullOrWhiteSpace(s.Artist) : !string.IsNullOrWhiteSpace(s.Album))
                    .GroupBy(s => mode == 1 ? (MusicLibraryIndex.Artist(s), "") : MusicLibraryIndex.Album(s))
                    .OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Item1).ThenBy(g => g.Key.Item2).ToArray();
                count = groups.Length;
                if (offset >= count) offset = 0;
                if (count == 0) _result.Children.Add(Label(T("这些曲目缺少分组信息。", "No grouping metadata available.")));
                foreach (var group in groups.Skip(offset).Take(size))
                {
                    var first = group.First();
                    var heading = mode == 1 ? first.Artist : $"{first.Album} · {first.Artist}";
                    _result.Children.Add(Action($"{heading} · {group.Count()}", () =>
                    {
                        var all = library.Search(search.Text, false);
                        Open(all.Where(s => mode == 1 ? MusicLibraryIndex.Artist(s) == group.Key.Item1
                            : MusicLibraryIndex.Album(s) == group.Key).ToArray(), heading);
                    }));
                }
            }
            else foreach (var song in songs.Skip(offset).Take(size))
            {
                var play = Run("", async _ =>
                {
                    await _workspace.PlayAsync(song);
                    Status = song.Title;
                });
                play.Content = Label($"{(library.IsFavorite(song) ? "♥ " : "")}{song.Title} · {song.Artist}");
                _result.Children.Add(play);
                var links = Row();
                if (!string.IsNullOrWhiteSpace(song.Artist))
                    links.Children.Add(Action(T("歌手", "Artist"), () => Open(library.Songs.Where(s =>
                        MusicLibraryIndex.Artist(s) == MusicLibraryIndex.Artist(song)).ToArray(), song.Artist)));
                if (!string.IsNullOrWhiteSpace(song.Album))
                    links.Children.Add(Action(T("专辑", "Album"), () => Open(library.Songs.Where(s =>
                        MusicLibraryIndex.Album(s) == MusicLibraryIndex.Album(song)).ToArray(), song.Album)));
                links.Children.Add(Action(T("相似歌曲", "Related"), () => Open(library.Related(song), song.Title)));
                _result.Children.Add(links);
            }
            if (offset > 0) _result.Children.Add(Action(T("上一页", "Previous"), () => { offset -= size; Draw(); }));
            if (offset + size < count) _result.Children.Add(Action(T("下一页", "Next"), () => { offset += size; Draw(); }));
        }
        _page.Children.Add(search);
        _page.Children.Add(favorites);
        _page.Children.Add(Row(Action(T("歌曲", "Tracks"), () => Home(0)),
            Action(T("歌手索引", "Artists"), () => Home(1)), Action(T("专辑索引", "Albums"), () => Home(2))));
        _page.Children.Add(Label(T("相似歌曲按同歌手、同专辑和共同歌单排序。可将收藏分类另存为歌单。",
            "Related tracks share artists, albums or playlists. Save groups of favorites as playlists.")));
        search.TextChanged += (_, _) => { if (_page.Children.Contains(search)) Home(mode); };
        favorites.IsCheckedChanged += (_, _) => { offset = 0; Draw(); };
        Draw();
    }

    private void DiagnosticsPage()
    {
        Reset();
        _showingDiagnostics = true;
        var actions = Row(Action(T("刷新状态", "Refresh status"), DiagnosticsPage));
        _page.Children.Add(actions);
        if (_workspace.Player is { } player)
        {
            var intent = player.PlaybackIntent;
            if (player.LastRetry is { } retry)
            {
                var at = retry.ResumeMs is long ms ? $"{ms / 3600000}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}" : null;
                _page.Children.Add(Label(T(
                    $"当前曲目最近一次重试 · {(retry.ChangedSource ? "切换音源" : "同源重连")} · {(at == null ? "未指定断点" : $"请求从 {at} 继续")}",
                    $"Last retry for this track · {(retry.ChangedSource ? "changed source" : "same source")} · {(at == null ? "no resume point" : $"requested resume at {at}")}")));
            }
            if (player.CurrentTrack is { } track && player.CanRetryStoppedTrack)
            {
                _page.Children.Add(Label(T($"连续播放失败，已停止自动切歌 · {track.Title}",
                    $"Auto-skip stopped after repeated failures · {track.Title}")));
                if (track.Playability is Models.TrackPlayability.Limited or Models.TrackPlayability.Failed)
                    _page.Children.Add(Label(Services.Music.PluginPlaybackFeedback.Message(track.PlaybackFailure)));
                else
                    _page.Children.Add(Label(T("请检查网络、音频输出和音源状态，再重试。",
                        "Check your connection, audio output and sources before retrying.")));
                actions.Children.Add(Action(T("重试当前曲目", "Retry current track"), () =>
                {
                    var started = player.RetryStoppedTrack(track, intent);
                    DiagnosticsPage();
                    Status = started ? T("已请求重试。", "Retry requested.")
                        : T("播放状态已变化，请重新确认。", "Playback changed. Check the current track.");
                }));
            }
        }
        _page.Children.Add(Label(T("各音源最近 20 次请求 · 只读本机记录。正常响应也可能包含登录或版权限制。",
            "Last 20 requests per source, from local records. Valid responses can include access restrictions.")));
        var sources = _workspace.Health;
        if (sources.Count == 0)
            _page.Children.Add(Label(T("暂无已注册的音源，请检查音源和插件设置。",
                "No registered sources. Check source and plugin settings.")));
        foreach (var s in sources)
        {
            var seconds = Math.Ceiling(s.CircuitRemaining.TotalSeconds);
            var state = !s.Enabled ? T("已停用", "Disabled")
                : s.ConfigurationHint is { } hint ? T(hint, hint)
                : seconds > 0 ? T($"暂缓请求，约 {seconds} 秒后可重试", $"Paused, retry in about {seconds}s")
                : s.RecentRequestCount == 0 ? T("暂无请求", "No requests yet")
                : s.ConsecutiveTransportFailures > 0 ? T($"连续通信失败 {s.ConsecutiveTransportFailures} 次",
                    $"{s.ConsecutiveTransportFailures} consecutive connection failures")
                : s.LastResolutionSuccessUtc is { } last
                    ? T($"上次解析成功 {last.ToLocalTime():MM/dd HH:mm}", $"Last resolved {last.ToLocalTime():MM/dd HH:mm}")
                    : T("收到响应，暂无成功解析记录", "Response received, no successful resolution yet");
            var ratio = s.RecentRequestCount > 0 ? $" · {s.RecentSuccessCount}/{s.RecentRequestCount}" : "";
            _page.Children.Add(Label(T($"{s.SourceName} · {state.Zh}{ratio}", $"{s.SourceName} · {state.En}{ratio}")));
        }
        var picks = _workspace.Selection;
        if (picks.Programs > 0)
        {
            var repeated = picks.Playable == 0 ? "—" : $"{(double)picks.Repeats / picks.Playable:P0}";
            var hit = picks.WithPreference == 0 ? "—" : $"{picks.Preferred}/{picks.WithPreference}";
            _page.Children.Add(Label(T(
                $"本次自动编排（含预取） · {picks.Programs} 单，{picks.Playable} 首可播，近期重复 {repeated}，新歌手推荐 {picks.Discovery} 首，指定歌手命中 {hit}。",
                $"Auto sets including preloads · {picks.Programs} sets, {picks.Playable} playable, {repeated} recent repeats, {picks.Discovery} discovery picks, preferred artist hits {hit}.")));
        }
        if (_workspace.ModelUsage is { } u)
        {
            var mean = u.Completed == 0 ? "—" : $"{u.TotalMs / u.Completed} ms";
            _page.Children.Add(Label(T($"本次运行的模型调用 · 已结束 {u.Completed} 次，失败 {u.Failed} 次，取消或提前超时 {u.Cancelled} 次，平均耗时 {mean}。",
                $"Model calls this session · {u.Completed} finished, {u.Failed} failed, {u.Cancelled} cancelled or cut short. Mean duration {mean}.")));
            if (u.Reported > 0)
                _page.Children.Add(Label(T(
                    $"服务端回报 {u.Reported} 次 · 输入 {u.InputTokens}，输出 {u.OutputTokens} Token。",
                    $"Usage reported for {u.Reported} responses · {u.InputTokens} input, {u.OutputTokens} output tokens.")));
            if (u.Priced > 0)
                _page.Children.Add(Label(T($"其中 {u.Priced} 次提供美元费用，合计 {u.CostUsd:G} USD。",
                    $"USD cost reported for {u.Priced} responses · {u.CostUsd:G} USD.")));
        }
    }

    private void DiscoveryPage()
    {
        Reset();
        var (percent, until) = _workspace.Discovery;
        _page.Children.Add(Label(percent == null ? T("新歌手占比 · 自动", "Unfamiliar artists · Automatic")
            : T($"新歌手目标 {percent}% · 至 {until:MM/dd HH:mm}", $"Unfamiliar artists {percent}% · until {until:MM/dd HH:mm}")));
        _page.Children.Add(Label(T("仅影响普通电台的后续自动推荐，持续 4 小时。候选不足时灵活补齐，不改变当前队列。",
            "Applies to upcoming automatic picks in normal radio for 4 hours, subject to availability. Your queue stays intact.")));
        Button Option(int? value, Caption name)
        {
            var button = Action(name, () => { _workspace.ChooseDiscovery(value); DiscoveryPage(); });
            button.IsEnabled = value != percent;
            return button;
        }
        _page.Children.Add(Row(Option(25, T("熟悉为主 25%", "Familiar 25%")),
            Option(50, T("均衡 50%", "Balanced 50%")), Option(75, T("多探索 75%", "Explore 75%")),
            Option(null, T("自动", "Automatic")), Action(T("返回", "Back"), QueuePage)));
    }

    private void QueuePage()
    {
        Reset();
        _page.Children.Add(Label(_workspace.Welcome()));
        _page.Children.Add(Label(_workspace.Preview()));
        if (_workspace.Player is { } player)
        {
            var continuous = Choice(T("连续播放 · 提前解析下一首", "Continuous · prepare next track"), player.Continuous);
            var fade = Choice(T("曲尾淡出", "Fade out"), player.FadeEnding);
            var level = Choice(T("响度均衡 · ReplayGain", "Level volume · ReplayGain"), player.LevelVolume);
            continuous.IsCheckedChanged += (_, _) => player.Continuous = continuous.IsChecked == true;
            fade.IsCheckedChanged += (_, _) => player.FadeEnding = fade.IsChecked == true;
            level.IsCheckedChanged += (_, _) => player.LevelVolume = level.IsChecked == true;
            _page.Children.Add(Row(continuous, fade, level));
            _page.Children.Add(Label(T("本次运行有效。连续播放会提前向音源请求下一首地址。响度均衡只降低带增益标签的较响曲目。",
                "Applies until exit. Continuous playback requests the next URL early. Leveling attenuates louder tracks with gain tags.")));
        }
        _page.Children.Add(Label(T("对主播说「记住我喜欢这位歌手」或「节目预告」。说「忘掉我指定的歌手」会清空这位主播记住的所有歌手。",
            "Try “remember this artist” or “what’s up next”. “Forget my artist” clears all artists saved for this DJ.")));
        _page.Children.Add(Row(Action(T("推荐偏好", "Recommendation preferences"), DiscoveryPage),
            Action(T("主播记忆", "DJ memory"), ArtistPage),
            Action(T("编排节目单", "Plan a program"), ProgramPage)));
        _page.Children.Add(Label(T("保存接力后，在备份与同步中发送歌单。接收端打开已保存的接力歌单继续播放。仅包含当前及后续可迁移在线歌曲。",
            "Save a handoff, then send playlists in Backup & sync. Open the saved list on the other device to resume. Only portable online tracks are included.")));
        _page.Children.Add(Row(Run(T("保存接力", "Save handoff"), async _ =>
        {
            await _workspace.SaveHandoffAsync();
            await Browse();
        }), Action(T("整理队列副本", "Edit queue copy"), () =>
            Edit(_workspace.Queue.Select(t => LibrarySong.From(t)).OfType<LibrarySong>().Where(s => s.Valid(false)).ToList()))));
        _page.Children.Add(Label(T("对 DJ 说「均衡探索」「多探索新歌手」「多听熟悉的歌手」「最近别推荐这个歌手」或「多来点类似的」。",
            "Tell the DJ “balanced discovery”, “more discovery”, “more familiar artists”, “skip this artist” or “more like this”.")));
        if (_workspace.Program is { } program)
            foreach (var pick in program.Tracks.Where(t => t.IsPlayable))
                _page.Children.Add(Label($"{pick.Track.Title} · {pick.Track.Artist}\n{pick.Reason}"));
    }

    private void ArtistPage()
    {
        Reset();
        var dj = _workspace.CurrentDj;
        var names = _workspace.Artists(dj);
        _page.Children.Add(Label(T($"当前主播已记住 {names.Length}/8 位歌手。只保存在本机，需开启收听和聊天学习。对话里说「忘掉我指定的歌手」会清空这一页。",
            $"This DJ remembers {names.Length}/8 artists locally. Enable listening and chat learning. “Forget my artist” clears this list.")));
        string? previous = null;
        var input = new TextBox { MaxLength = 80 };
        SetCaption(input, T("输入歌手名", "Artist name"));
        var mode = Label(T("新增歌手", "Add artist"));
        _page.Children.Add(mode);
        _page.Children.Add(input);
        async Task Save(string? old, string? replacement)
        {
            var ok = await _workspace.EditArtistAsync(dj, old, replacement);
            if (_disposed) return;
            if (ok) ArtistPage();
            Status = ok ? T("主播记忆已保存。", "DJ memory saved.")
                : T("未能确认保存。请检查学习开关、歌手名和数量，或重新打开本页。",
                    "Save not confirmed. Check learning settings, name and limit, or reopen this page.");
        }
        _page.Children.Add(Row(Run(T("保存", "Save"), _ => Save(previous, input.Text?.Trim() ?? "")),
            Action(T("取消编辑", "Cancel edit"), ArtistPage), Action(T("返回", "Back"), QueuePage)));
        foreach (var name in names)
        {
            _page.Children.Add(Label(name));
            _page.Children.Add(Row(Action(T("编辑", "Edit"), () =>
            {
                previous = name;
                input.Text = name;
                SetCaption(mode, T($"编辑 · {name}", $"Editing · {name}"));
                input.Focus();
                input.BringIntoView();
            }), Run(T("删除", "Remove"), _ => Save(name, null))));
        }
    }

    private void ProgramPage()
    {
        Reset();
        var draft = new ProgramDraft(_workspace.Program);
        _page.Children.Add(Label(T("锁定的歌曲保留原位置。换一批时若新歌不足，会保留部分旧歌。仅在点播放时替换队列，离开此页会丢弃草稿。",
            "Locked tracks keep their slots. Short batches keep some old picks. Play replaces the queue. Leaving discards this draft.")));
        async Task Refresh(CancellationToken ct)
        {
            var count = await _workspace.RefreshDraftAsync(draft, ct);
            ct.ThrowIfCancellationRequested();
            Draw();
            Status = count == 0 ? T("没有新的可播歌曲，原节目单已保留。", "No new playable tracks. Draft unchanged.")
                : T($"已更新 {count} 首。", $"Updated {count} tracks.");
        }
        void Play()
        {
            if (_workspace.PlayDraft(draft)) QueuePage();
            else Status = T("歌曲已不可用，请检查音源后重新编排。", "Tracks unavailable. Check sources and plan again.");
        }
        void Draw()
        {
            _result.Children.Clear();
            var refresh = Run(T("换一批", "New picks"), Refresh);
            var play = Action(T("播放并替换队列", "Play and replace queue"), Play);
            play.IsEnabled = draft.Items.Count > 0;
            refresh.IsEnabled = draft.AvailableSlots > 0;
            _result.Children.Add(Row(refresh, play, Action(T("返回", "Back"), QueuePage)));
            if (draft.Items.Count == 0)
                _result.Children.Add(Label(T("点「换一批」生成节目单。", "Select New picks to get started.")));
            for (var i = 0; i < draft.Items.Count; i++)
            {
                var index = i;
                var song = draft.Items[i].Track;
                var locked = draft.IsLocked(i);
                _result.Children.Add(Label($"{i + 1}. {song.Title} · {song.Artist}"));
                if (!string.IsNullOrWhiteSpace(draft.Items[i].Reason))
                    _result.Children.Add(Label(draft.Items[i].Reason));
                var row = Row(Action(locked ? T("解锁", "Unlock") : T("锁定", "Lock"), () => { draft.Toggle(index); Draw(); }));
                if (!locked)
                {
                    if (Enumerable.Range(0, i).Any(n => !draft.IsLocked(n)))
                        row.Children.Add(Action(T("上移", "Move up"), () => { draft.Move(index, -1); Draw(); }));
                    if (Enumerable.Range(i + 1, draft.Items.Count - i - 1).Any(n => !draft.IsLocked(n)))
                        row.Children.Add(Action(T("下移", "Move down"), () => { draft.Move(index, 1); Draw(); }));
                }
                _result.Children.Add(row);
            }
        }
        Draw();
    }

    private void Edit(List<LibrarySong> songs)
    {
        _preview.Children.Clear();
        _result.Children.Clear();
        var name = new TextBox { MaxLength = 80 };
        SetCaption(name, T("新歌单名称", "New playlist name"));
        var selected = new HashSet<int>();
        var rows = new StackPanel();
        var count = Label("");
        var offset = 0;
        LibrarySong[] Picks() => songs.Where((_, i) => selected.Contains(i)).ToArray();
        void UpdateCount() => SetCaption(count, T($"已选 {selected.Count} / {songs.Count}", $"{selected.Count} / {songs.Count} selected"));
        void Draw()
        {
            rows.Children.Clear();
            UpdateCount();
            for (var i = offset; i < Math.Min(offset + 20, songs.Count); i++)
            {
                var index = i;
                var box = Choice($"{index + 1}. {songs[i].Title} · {songs[i].Artist}", selected.Contains(i));
                box.IsCheckedChanged += (_, _) =>
                {
                    if (box.IsChecked == true) selected.Add(index); else selected.Remove(index);
                    UpdateCount();
                };
                rows.Children.Add(box);
            }
            if (offset > 0) rows.Children.Add(Action(T("上一页", "Previous"), () => { offset -= 20; Draw(); }));
            if (offset + 20 < songs.Count) rows.Children.Add(Action(T("下一页", "Next"), () => { offset += 20; Draw(); }));
        }
        void Replace(IEnumerable<LibrarySong> updated)
        {
            songs = updated.ToList();
            selected.Clear();
            offset = 0;
            Draw();
        }
        _result.Children.Add(Label(T("编辑副本，原歌单保持不变。保存或播放会使用整个副本。", "Editing a copy. Save or play uses the entire copy.")));
        _result.Children.Add(name);
        _result.Children.Add(Row(Run(T("另存", "Save as"), async _ =>
        {
            await _workspace.SaveListAsync(name.Text?.Trim() ?? "", songs.ToArray());
            await Browse();
        }), Action(T("播放副本", "Play copy"), () =>
        {
            if (songs.Count > 0) _workspace.PlayList(new(AppLanguage.T("队列副本", "Queue copy"), songs.ToArray()));
        }), Action(T("按编号去重", "Deduplicate"), () => Replace(songs.DistinctBy(s => s.Id)))));
        _result.Children.Add(Row(Action(T("全选", "All"), () => { selected.UnionWith(Enumerable.Range(0, songs.Count)); Draw(); }),
            Action(T("选中重复项", "Select duplicates"), () =>
            {
                selected.Clear();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < songs.Count; i++)
                    if (!seen.Add(songs[i].Id)) selected.Add(i);
                offset = selected.Count == 0 ? 0 : selected.Min() / 20 * 20;
                Draw();
            }),
            Action(T("取消全选", "None"), () => { selected.Clear(); Draw(); }),
            Action(T("置顶所选", "Move to top"), () => Replace(Picks().Concat(songs.Where((_, i) => !selected.Contains(i))))),
            Action(T("移除所选", "Exclude"), () => Replace(songs.Where((_, i) => !selected.Contains(i)))),
            Action(T("重新匹配所选在线歌曲", "Find other versions"), () =>
            {
                var batch = _workspace.Rematch(Picks());
                if (batch == null || batch.TotalCount == 0)
                {
                    batch?.Dispose();
                    Status = T("请选择可迁移的在线歌曲。", "Select portable online tracks.");
                    return;
                }
                Reset();
                var panel = new BatchRematchPanel(batch);
                panel.DetachedFromVisualTree += (_, _) => panel.Dispose();
                _result.Children.Add(panel);
                Status = T("确认保存后将生成新歌单，原记录不变。", "Saving creates a new list and keeps the originals.");
            }),
            Action(T("所选加入队列", "Append selected"), () => { _workspace.Append(Picks()); Status = T("已加入队列", "Added to queue"); }),
            Run(T("收藏所选在线歌曲", "Favorite online picks"), async _ =>
            {
                await _workspace.FavoriteAsync(Picks());
                Status = T("已合并可迁移收藏", "Portable favorites merged");
            })));
        _result.Children.Add(count);
        _result.Children.Add(rows);
        Draw();
    }

    private async Task Daily(bool evening, bool refresh, CancellationToken token)
    {
        var list = await _workspace.DailyAsync(evening, refresh, token);
        if (list == null)
        {
            Status = T("未找到可播歌曲。旧节目未变，请检查音源。", "No playable songs. Previous editions are unchanged.");
            return;
        }
        ShowList(list, evening);
    }

    private async Task Browse()
    {
        var lists = await _workspace.Library.ReadAsync();
        _result.Children.Clear();
        _preview.Children.Clear();
        Status = T($"已保存 {lists.Length} 份", $"{lists.Length} saved");
        foreach (var list in lists)
            _result.Children.Add(Row(Action($"{list.Name} · {list.Songs.Length}", () => ShowList(list)),
                Action(T("移除", "Remove"), () =>
                {
                    _preview.Children.Clear();
                    _preview.Children.Add(Label(list.Name));
                    _preview.Children.Add(Row(Run(T("确认移除本机副本", "Remove local copy"), async ct =>
                    {
                        await _workspace.Library.RemoveAsync(list);
                        await Browse();
                    }), Action(T("取消", "Cancel"), () => _preview.Children.Clear())));
                })));
    }

    private void ShowList(LibraryList list, bool? evening = null, int offset = 0)
    {
        _preview.Children.Clear();
        _result.Children.Clear();
        Status = $"{list.Name} · {list.Songs.Length}";
        _result.Children.Add(Row(Action(list.ResumeMs is long ms
            ? T($"接力播放 · {TimeSpan.FromMilliseconds(ms):g}", $"Resume · {TimeSpan.FromMilliseconds(ms):g}")
            : T("播放全部", "Play all"), () => _workspace.PlayList(list)),
            Action(T("整理副本", "Edit copy"), () => Edit(list.Songs.ToList()))));
        if (!string.IsNullOrWhiteSpace(list.Note))
            _result.Children.Add(Label(list.Note));
        if (evening is bool slot)
            _result.Children.Add(Run(T("重新编排", "Refresh"), ct => Daily(slot, true, ct)));
        const int size = 20;
        foreach (var song in list.Songs.Skip(offset).Take(size))
        {
            var button = Run("", async ct =>
            {
                await _workspace.PlayAsync(song, list.Generated ? list.Note : null);
                Status = T($"已请求播放 · {song.Title}", $"Playback requested · {song.Title}");
            });
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Content = Label($"{song.Title}  ·  {song.Artist}");
            _result.Children.Add(button);
            if (song.Attribution != null || song.License != null)
                _result.Children.Add(Label($"{song.Attribution} {song.License}"));
        }
        if (offset > 0) _result.Children.Add(Action(T("上一页", "Previous"), () => ShowList(list, evening, offset - size)));
        if (offset + size < list.Songs.Length) _result.Children.Add(Action(T("下一页", "Next"), () => ShowList(list, evening, offset + size)));
    }

    private LibraryBundle Select(LibraryBundle data) => new(1, _favorites.IsChecked == true ? data.Favorites : [],
        _lists.IsChecked == true ? data.Lists : [], _hosts.IsChecked == true ? data.Hosts : [],
        _prefs.IsChecked == true ? data.Preferences : null);

    private async Task<LibraryBundle> ExportAsync()
    {
        var data = Select(await _workspace.ExportSnapshotAsync());
        if (data.IsEmpty) throw new InvalidDataException();
        data.Validate();
        return data;
    }

    private void TransferPage()
    {
        Reset();
        _page.Children.Add(_choices);
        ApplyLanguage();
        _page.Children.Add(Label(T("仅迁移可跨设备解析的在线歌曲。主播含人设原文，不含头像、服务配置或密钥。备份为明文，请妥善保管。",
            "Only portable online songs. DJ prompts are included without avatars, endpoints or credentials. Keep plaintext backups private.")));
        _page.Children.Add(Row(Run(T("导出文件", "Export file"), ExportFile), Run(T("导入预览", "Preview file"), ImportFile)));
        var windows = OperatingSystem.IsWindows();
        if (windows && _addresses.Length > 1)
        {
            _page.Children.Add(Label(T("选择与手机在同一局域网的电脑地址。", "Choose the PC address on your phone’s network.")));
            _network = new Avalonia.Controls.ComboBox { ItemsSource = _addresses, SelectedIndex = 0 };
            _page.Children.Add(_network);
        }
        _page.Children.Add(Label(windows ? T("同一局域网内选择发送或接收，将三分钟一次性配对码交给手机。", "Choose a direction and share the three-minute, single-use code with your phone.") :
            T("粘贴电脑配对码，选择与电脑相反的方向。", "Paste the PC code and choose the opposite direction.")));
        _invite.IsReadOnly = windows;
        SetCaption(_invite, T("配对码", "Pairing code"));
        _page.Children.Add(_invite);
        var actions = Row(Run(T("发送", "Send"), ct => Transfer(true, ct)), Run(T("接收", "Receive"), ct => Transfer(false, ct)));
        if (!windows) actions.Children.Add(Run(T("粘贴配对码", "Paste code"), async ct =>
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new IOException();
            var text = await clipboard.TryGetTextAsync();
            ct.ThrowIfCancellationRequested();
            _invite.Text = "";
            if (ValidCode(text)) _invite.Text = text;
        }));
        _page.Children.Add(actions);
    }

    private bool ValidCode(string? text)
    {
        try
        {
            LibraryTransfer.ParseInvite(text ?? "");
            Status = T("配对码格式正确。请选择发送或接收。", "Code format OK. Choose Send or Receive.");
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            Status = T("配对码格式有误，请从电脑复制完整配对码。", "Invalid code. Copy the full code from your PC.");
            return false;
        }
    }

    private async Task Transfer(bool send, CancellationToken ct)
    {
        _preview.Children.Clear();
        if (!OperatingSystem.IsWindows() && !ValidCode(_invite.Text)) return;
        var address = _network?.SelectedItem as string ?? _addresses.FirstOrDefault();
        if (OperatingSystem.IsWindows() && address == null)
        {
            Status = T("未找到局域网地址。连接网络后重新打开「每日与同步」。",
                "No local network address. Connect to a network and reopen Daily & sync.");
            return;
        }
        var outgoing = send ? await ExportAsync() : null;
        Status = OperatingSystem.IsWindows()
            ? T($"等待手机连接 {address}，配对码三分钟有效。请在手机上选择相反的发送或接收方向。",
                $"Waiting for phone on {address}. Code expires in three minutes. Choose the opposite direction on the phone.")
            : T("正在连接电脑，最多等待 30 秒…", "Connecting to the PC, up to 30 seconds…");
        var pending = OperatingSystem.IsWindows()
            ? LibraryTransfer.ListenAsync(IPAddress.Parse(address!), outgoing, code => _invite.Text = code, ct)
            : LibraryTransfer.JoinAsync(_invite.Text ?? "", outgoing, ct);
        await CompleteTransferAsync(pending, ct);
    }

    internal async Task CompleteTransferAsync(Task<LibraryBundle?> pending, CancellationToken ct)
    {
        LibraryBundle? incoming;
        try { incoming = await pending; }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or InvalidDataException
            or System.Text.Json.JsonException or System.Security.Authentication.AuthenticationException)
        {
            var cause = ex is IOException { InnerException: SocketException socket } ? socket : ex;
            Status = ct.IsCancellationRequested ? T("已取消。", "Cancelled.") : cause switch
            {
                OperationCanceledException or SocketException { SocketErrorCode: SocketError.TimedOut } =>
                    T("同步超时。同名 Wi-Fi 也可能分属不同子网。请确认两端在同一局域网且可互访，检查防火墙，再在电脑上重新发送或接收，用新配对码重试。",
                        "Sync timed out. The same Wi-Fi name can cover different subnets. Check that the devices can reach each other and check the firewall. Restart Send or Receive on the PC and retry with a new code."),
                SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown } =>
                    T("无法到达电脑。请确认两端连接同一局域网，检查访客网络或设备隔离，并在电脑上选择对应的网卡重新配对。",
                        "PC unreachable. Check the local network, guest Wi-Fi or client isolation. Choose the matching PC adapter and pair again."),
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                    T("电脑拒绝连接。请在电脑上重新点发送或接收，保持等待页面打开，再使用新配对码。",
                        "Connection refused. Restart Send or Receive on the PC, leave it open and use a new code."),
                SocketException { SocketErrorCode: SocketError.AddressNotAvailable or SocketError.AddressAlreadyInUse } =>
                    T("当前地址不可用。请重新打开「每日与同步」，选择已连接的网卡。",
                        "Address unavailable. Reopen Daily & sync and choose a connected adapter."),
                System.Security.Authentication.AuthenticationException =>
                    T("配对验证失败。请核对目标设备并使用新配对码。", "Pairing failed. Check the other device and use a new code."),
                InvalidDataException or System.Text.Json.JsonException =>
                    T("同步内容无效，请核对发送和接收方向及所选资料。", "Invalid transfer. Check the direction and selected data."),
                _ => T("连接中断。请检查两端网络与防火墙权限后重新配对。", "Connection interrupted. Check network and firewall permissions, then pair again.")
            };
            return;
        }
        finally { _invite.Text = ""; }
        if (incoming != null) await Preview(incoming);
        else Status = T("已送达，请在另一台设备预览并确认。", "Delivered. Review on the other device.");
    }

    private IStorageProvider Picker => TopLevel.GetTopLevel(this)?.StorageProvider ?? throw new IOException();

    private async Task ExportFile(CancellationToken ct)
    {
        var bytes = (await ExportAsync()).Encode();
        using var file = await Picker.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = AppLanguage.T("导出收听资料", "Export library"), SuggestedFileName = $"TuanRadio-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            DefaultExtension = "json", FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"], MimeTypes = ["application/json"] }]
        }) ?? throw new OperationCanceledException();
        ct.ThrowIfCancellationRequested();
        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await stream.WriteAsync(bytes, ct);
        Status = T("已导出。", "Exported.");
    }

    private async Task ImportFile(CancellationToken ct)
    {
        _preview.Children.Clear();
        using var file = (await Picker.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = AppLanguage.T("选择收听资料", "Choose backup") })).FirstOrDefault() ?? throw new OperationCanceledException();
        await using var stream = await file.OpenReadAsync();
        var bytes = new byte[LibraryBundle.MaxBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        await Preview(LibraryBundle.Decode(bytes[..count]));
    }

    private async Task Preview(LibraryBundle raw)
    {
        var data = Select(raw);
        var current = await _workspace.MergeSnapshotAsync();
        var delta = data.Additions(current);
        var skipped = data.Favorites.Length + data.Lists.Length + data.Hosts.Length -
            delta.Favorites.Length - delta.Lists.Length - delta.Hosts.Length;
        _preview.Children.Clear();
        static string Count(int n, string item) => n == 1 ? $"1 {item}" : $"{n} {item}s";
        Status = T($"新增收藏 {delta.Favorites.Length}、歌单 {delta.Lists.Length}、主播 {delta.Hosts.Length}。跳过重复或同名 {skipped} 项。",
            $"Add {Count(delta.Favorites.Length, "favorite")}, {Count(delta.Lists.Length, "playlist")}, " +
            $"{Count(delta.Hosts.Length, "DJ")}. Skip {Count(skipped, "duplicate")}.");
        if (delta.Preferences is { } prefs)
            _preview.Children.Add(Label(T($"替换设置：播报 {(prefs.Speech ? "开" : "关")}，调频音效 {(prefs.RadioFx ? "开" : "关")}",
                $"Replace speech ({prefs.Speech}) and radio effects ({prefs.RadioFx})")));
        foreach (var host in delta.Hosts) _preview.Children.Add(Label($"{host.Name} · {host.Prompt}"));
        foreach (var list in delta.Lists) _preview.Children.Add(Label($"{list.Name} · {list.Songs.Length}"));
        if (delta.IsEmpty) return;
        _preview.Children.Add(Row(Run(T("确认合并", "Confirm merge"), async ct =>
        {
            ct.ThrowIfCancellationRequested();
            _cancel.IsVisible = false;
            _preview.Children.Clear();
            await _workspace.CommitAsync(delta, current.Preferences);
            Status = T("合并完成，原有记录保留。", "Merged. Existing items kept.");
        }), Action(T("放弃", "Discard"), () => { _preview.Children.Clear(); Status = ""; })));
    }
}
