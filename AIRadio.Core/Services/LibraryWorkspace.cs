using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

internal sealed class LibraryWorkspace(IAppPaths paths, IAudioService audio, RecommendationService recommendation,
    Func<Task<LibraryBundle>> snapshot, Func<LibraryBundle, Stack<Func<Task>>, Task> apply,
    Func<LibrarySong, Task> play, Action<string?>? onProgramTheme = null)
{
    internal ListeningLibrary Library { get; } = new(paths);
    internal Task PlayAsync(LibrarySong song, string? programNote = null)
    {
        onProgramTheme?.Invoke(programNote);
        return play(song);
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
        if (songs.Length == 0 || string.IsNullOrWhiteSpace(name)) throw new InvalidDataException();
        // 主曲库和独立歌单按名称合并导出，不能让新队列遮住已有的同名歌单。
        if ((await snapshot()).Lists.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        await Library.UpdateAsync(lists => lists.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? throw new InvalidDataException() : [new(name, songs), .. lists]);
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
