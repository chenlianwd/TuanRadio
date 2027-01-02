using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

internal sealed class LibraryWorkspace(IAppPaths paths, IAudioService audio, RecommendationService recommendation,
    Func<Task<LibraryBundle>> snapshot, Func<LibraryBundle, Stack<Func<Task>>, Task> apply,
    Func<LibrarySong, Task> play, Func<Track, string, Task>? announceOpening = null)
{
    internal ListeningLibrary Library { get; } = new(paths);
    internal RadioProgram? Program => recommendation.RemainingProgram();
    internal Func<string>? DjId { get; init; }
    internal Music.LocalLibraryProvider? LocalLibrary { get; init; }
    internal Func<IEnumerable<Track>>? DeviceFavorites { get; init; }
    internal string Welcome() => recommendation.Welcome(DjId?.Invoke() ?? "");
    internal string Preview() => StationCompanion.Preview(audio, Program);
    internal string CurrentDj => DjId?.Invoke() ?? "";
    internal string[] Artists(string dj) => recommendation.LocalProfile?.RememberedArtists(dj) ?? [];
    internal async Task<bool> EditArtistAsync(string dj, string? previous, string? value)
    {
        if (dj != CurrentDj || recommendation.LocalProfile is not { } profile ||
            !profile.UpdateArtist(dj, previous, value)) return false;
        return await profile.TryFlushAsync(CancellationToken.None);
    }

    internal async Task<int> RefreshDraftAsync(ProgramDraft draft, CancellationToken token)
    {
        if (draft.AvailableSlots == 0) return 0;
        var dj = CurrentDj;
        var current = audio.CurrentTrack;
        var excluded = draft.Items.Select(p => p.Track).ToList();
        if (current != null) excluded.Add(current);
        var program = await recommendation.BuildAlternativesAsync(new RecommendationRequest
        {
            UserIntentKey = RecommendationIntentKeys.ContinueStation,
            CurrentTrack = current,
            ExcludedTracks = excluded,
            Playlist = Queue,
            Favorites = DeviceFavorites?.Invoke().Take(50).ToArray() ?? []
        }, draft.AvailableSlots, token);
        token.ThrowIfCancellationRequested();
        if (CurrentDj != dj) throw new LibraryChangedException();
        return draft.Replace(program);
    }

    internal bool PlayDraft(ProgramDraft draft)
    {
        if (draft.Items.Count == 0 || draft.Items.Any(p => !p.IsPlayable)) return false;
        audio.StartPlaybackContext(draft.Items.Select(p => p.Track).ToArray(),
            contextName: AppLanguage.T("自选节目", "My program"));
        return true;
    }
    internal string WeeklyRecap() => recommendation.WeeklyRecap();
    internal async Task<LibraryList?> SceneAsync(string theme, CancellationToken token)
    {
        var program = await recommendation.BuildSceneAsync(theme, token);
        token.ThrowIfCancellationRequested();
        var songs = program.Tracks.Where(t => t.IsPlayable).Select(t => LibrarySong.From(t.Track))
            .OfType<LibrarySong>().Where(s => s.Valid(false)).DistinctBy(s => s.Id).ToArray();
        return songs.Length == 0 ? null : new(theme, songs, true, theme);
    }
    internal Track[] Queue => audio.PlaybackQueue.ToArray();
    internal AudioService? Player => audio as AudioService;
    internal RecommendationService.SelectionStats Selection => recommendation.SessionSelection;
    internal LLMService.Usage? ModelUsage => recommendation.ModelUsage;
    internal IReadOnlyList<SourceHealthSnapshot> Health => recommendation.RematchBroker?.GetHealthSnapshots() ?? [];
    internal (int? Percent, DateTime? Until) Discovery => recommendation.Discovery;
    internal void ChooseDiscovery(int? percent) => recommendation.SetDiscovery(percent);
    internal async Task<MusicLibraryIndex> BrowseMusicAsync(CancellationToken token)
    {
        var data = await MergeSnapshotAsync();
        var history = recommendation.LocalHistory == null ? [] : await recommendation.LocalHistory.ReadAsync().WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var extra = Queue.Concat(audio.Playlist).Concat(history).Select(t => LibrarySong.From(t)).OfType<LibrarySong>().ToArray();
        if (DeviceFavorites != null)
            data = data with { Favorites = data.Favorites.Concat(DeviceFavorites().Select(t => LibrarySong.From(t))
                .OfType<LibrarySong>()).DistinctBy(s => s.Id).ToArray() };
        return await Task.Run(async () =>
        {
            if (LocalLibrary == null || recommendation.RematchBroker?.IsProviderEnabled("local") == false)
                return new MusicLibraryIndex(data, extra);
            var local = await LocalLibrary.SearchAsync("", LocalLibrary.TrackCount, token);
            token.ThrowIfCancellationRequested();
            return new MusicLibraryIndex(data, extra.Concat(local.Select(t =>
                new LibrarySong(t.Id, t.Title, t.Artist, t.Album, t.DurationMs, null, null, null))));
        }, token);
    }
    internal BatchRematch? Rematch(LibrarySong[] picks)
    {
        if (recommendation.RematchBroker is not { } broker) return null;
        var originals = picks.Where(s => s.Valid(true)).Select(s => s.Online().ToTrack("")).ToArray();
        if (originals.Length == 0) return null;
        return new BatchRematch(originals, broker, null,
            AppLanguage.T("所选在线歌曲 → 新歌单", "Online picks → new playlist"),
            async (editions, token) =>
            {
                var songs = editions.Select(e => LibrarySong.From(e.Resolved)).OfType<LibrarySong>()
                    .Where(s => s.Valid(false)).ToArray();
                if (songs.Length != editions.Count) return false;
                token.ThrowIfCancellationRequested();
                await SaveListAsync(AppLanguage.T("重新匹配 ", "Matched ") + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss-fff"), songs);
                return true;
            }, matchFactory: t => LegacyTrackMatch.FromDisplayFields(t.Title, t.Artist, (long)t.Duration.TotalMilliseconds));
    }

    internal async Task SaveHandoffAsync()
    {
        var current = audio.CurrentTrack ?? throw new InvalidDataException();
        var first = LibrarySong.From(current, true);
        if (first == null || !first.Valid(true)) throw new InvalidDataException();
        var position = (long)audio.CurrentPosition.TotalMilliseconds;
        var queue = Queue;
        var index = audio.PlaybackQueueIndex;
        var tail = index >= 0 && index < queue.Length && queue[index].SourceId == current.SourceId
            ? queue.Skip(index + 1) : Enumerable.Empty<Track>();
        var songs = tail.Select(t => LibrarySong.From(t, true)).OfType<LibrarySong>().Where(t => t.Valid(true))
            .Prepend(first).Take(5000).ToArray();
        if (!ReferenceEquals(current, audio.CurrentTrack)) throw new LibraryChangedException();
        var name = AppLanguage.T("接力 ", "Handoff ") + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss-fff");
        await SaveListAsync(name, songs, Math.Clamp(position, 0, 86400000));
    }

    internal void PlayList(LibraryList list)
    {
        var tracks = list.Songs.Select(t => t.Online().ToTrack("")).ToArray();
        if (list.ResumeMs is long ms && audio is AudioService player)
            player.ResumeHandoff(tracks, ms, list.Name);
        else audio.StartPlaybackContext(tracks, contextName: list.Name);
        if (list.Generated && list.Note != null && announceOpening != null && audio.CurrentTrack is { } target &&
            target.SourceId == tracks[0].SourceId)
            _ = AnnounceWhenPlayingAsync(target, list.Note);
    }

    internal void Append(LibrarySong[] songs)
    {
        foreach (var song in songs) audio.AddToQueue(song.Online().ToTrack(""));
    }

    internal async Task FavoriteAsync(LibrarySong[] songs)
    {
        var data = LibraryBundle.Empty with { Favorites = songs.Where(s => s.Valid(true)).DistinctBy(s => s.Id).ToArray() };
        if (data.Favorites.Length == 0) throw new InvalidDataException();
        await CommitAsync(data.Additions(await MergeSnapshotAsync()), null);
    }
    internal async Task PlayAsync(LibrarySong song, string? programNote = null)
    {
        await play(song);
        if (announceOpening != null && !string.IsNullOrWhiteSpace(programNote) &&
            audio.CurrentTrack is { } target && target.SourceId == song.Id)
            _ = AnnounceWhenPlayingAsync(target, programNote);
    }

    private async Task AnnounceWhenPlayingAsync(Track target, string theme)
    {
        var player = audio as AudioService;
        var intent = player?.PlaybackIntent;
        bool Current() => ReferenceEquals(target, audio.CurrentTrack) && player?.PlaybackIntent == intent;
        bool Started() => player?.CurrentRequestStarted ?? audio.IsPlaying;
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var changed = audio.TrackChanged.Subscribe(t =>
            {
                if (!ReferenceEquals(t, target)) ready.TrySetCanceled();
            });
            using var state = audio.StateChanged.Subscribe(s =>
            {
                if (s == PlaybackState.Playing) ready.TrySetResult();
                else if (s is PlaybackState.Ended or PlaybackState.Paused) ready.TrySetCanceled();
            });
            // URL refresh can report Stopped before the actual start. A previous
            // song's Playing state also cannot confirm this playback request.
            if (!Current()) return;
            if (!Started()) await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (Current() && Started()) await announceOpening!(target, theme);
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Daily opening failed"); }
    }
    internal Task<LibraryList?> DailyAsync(bool evening, bool refresh, CancellationToken token) =>
        Library.DailyAsync(DateTime.Now, evening, refresh, recommendation.BuildDailyAsync, token);

    internal Task<LibraryBundle> ExportSnapshotAsync() => SnapshotAsync(forExport: true);
    internal Task<LibraryBundle> MergeSnapshotAsync() => SnapshotAsync(forExport: false);

    private async Task<LibraryBundle> SnapshotAsync(bool forExport)
    {
        var local = await snapshot();
        IEnumerable<LibraryList> lists = (await Library.ReadAsync()).Concat(local.Lists);
        // 合并时纯本地歌单也占用名称。只有导出才过滤不可迁移的歌曲与空单。
        if (forExport)
            lists = lists.Select(l => l with { Songs = l.Songs.Where(t => t.Valid(true)).ToArray() })
                .Where(l => l.Songs.Length > 0);
        return local with { Lists = lists.DistinctBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    internal async Task SaveQueueAsync(string name)
    {
        var songs = audio.PlaybackQueue.Select(t => LibrarySong.From(t)).OfType<LibrarySong>().Where(t => t.Valid(false)).ToArray();
        await SaveListAsync(name, songs);
    }

    internal async Task SaveListAsync(string name, LibrarySong[] songs, long? resumeMs = null)
    {
        if (songs.Length == 0 || string.IsNullOrWhiteSpace(name)) throw new InvalidDataException();
        // 主曲库和独立歌单按名称合并导出，不能让新队列遮住已有的同名歌单。
        if ((await snapshot()).Lists.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        await Library.UpdateAsync(lists => lists.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? throw new InvalidDataException() : [new(name, songs, ResumeMs: resumeMs), .. lists]);
    }

    internal async Task CommitAsync(LibraryBundle additions, LibraryPreferences? previewPreferences)
    {
        additions.Validate();
        var current = await MergeSnapshotAsync();
        var delta = additions.Additions(current);
        if ((delta.Preferences != null && current.Preferences != previewPreferences) ||
            delta.Favorites.Length != additions.Favorites.Length || delta.Hosts.Length != additions.Hosts.Length ||
            delta.Lists.Length != additions.Lists.Length) throw new LibraryChangedException();
        var undo = new Stack<Func<Task>>();
        try
        {
            await apply(delta, undo);
            if (delta.Lists.Length > 0)
                await Library.UpdateAsync(lists => lists.Any(l => delta.Lists.Any(d => d.Name.Equals(l.Name, StringComparison.OrdinalIgnoreCase)))
                    ? throw new LibraryChangedException() : [.. delta.Lists, .. lists]);
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            while (undo.TryPop(out var rollback))
            {
                try { await rollback(); }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (errors.Count > 1) throw new AggregateException(errors);
            throw;
        }
    }
}
