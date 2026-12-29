using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using ReactiveUI.SourceGenerators;

namespace AIRadio.Desktop.ViewModels;

public partial class PlaylistViewModel
{
    [Reactive] public partial string BatchRematchLabel { get; private set; } = "";
    /// <summary>曲库或收藏里还有内置音源时代的歌曲（播不了、要连接平台后批量匹配）；不随页签变。</summary>
    [Reactive] public partial bool HasLegacyTracks { get; private set; }

    private IEnumerable<Track> BatchOriginals => TabIndex switch
    {
        0 => VisibleLibraryTracks,
        1 when IsFavoriteSongsSubTab => VisibleFavoriteTracks,
        _ => Array.Empty<Track>()
    };

    private void RefreshBatchLabel()
    {
        var rematchable = _musicSearchService is IMusicSourceBroker;
        HasLegacyTracks = rematchable && Tracks.Concat(Favorites).Any(t => t.CanRematch);
        var count = rematchable ? BatchOriginals.Count(t => t.CanRematch) : 0;
        BatchRematchLabel = count == 0 ? "" : AppLanguage.T($"批量匹配 · {count}", $"Find versions · {count}");
    }

    internal BatchRematch? CreateBatchRematch()
    {
        if (_musicSearchService is not IMusicSourceBroker broker || _isLoading) return null;
        var favorites = TabIndex == 1;
        var list = favorites ? null : SelectedSyncedPlaylist;
        var name = favorites ? AppLanguage.T("收藏", "Favorites") : list?.Name ?? AppLanguage.T("曲库", "Library");
        var source = broker.GetProviderDescriptors()?.FirstOrDefault(d => d.Id == SelectedSearchProviderId)?.LocalizedName
            ?? AppLanguage.T("全部已启用音源", "All enabled sources");
        return new BatchRematch(BatchOriginals, broker, SelectedSearchProviderId, $"{name} · {source}",
            (editions, token) => CommitBatchAsync(editions, favorites, list, token));
    }

    private async Task<bool> CommitBatchAsync(IReadOnlyList<RematchEdition> editions,
        bool favorites, SyncedPlaylistInfo? list, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var existing = Tracks.ToHashSet();
        var members = list?.TrackSourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_isLoading || Volatile.Read(ref _disposed) != 0 || list != null && !SyncedPlaylists.Contains(list) ||
            editions.Any(e => !existing.Contains(e.Row.Original) || favorites && !e.Row.Original.IsFavorite ||
                members != null && !members.Contains(e.Row.Original.SourceId!))) return false;

        var index = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in Tracks)
            if (!string.IsNullOrEmpty(track.SourceId)) index.TryAdd(track.SourceId, track);

        var added = new List<Track>();
        MutateWithoutAutosave(() =>
        {
            foreach (var edition in editions)
            {
                var id = edition.Candidate.Id;
                if (!index.TryGetValue(id, out var saved))
                {
                    saved = edition.Resolved;
                    index.Add(id, saved);
                    Tracks.Add(saved);
                    added.Add(saved);
                }
                if (edition.Row.Original.IsFavorite && _favoriteIds.Add(saved.Id))
                {
                    saved.IsFavorite = true;
                    Favorites.Add(saved);
                }
                if (members?.Add(id) == true) list!.TrackSourceIds.Add(id);
            }
        });
        if (added.Count != 0) _audioService.AddTracks(added);
        list?.RefreshTrackCount();
        ApplyLibraryPlaylistFilter();
        UpdateNowPlayingMarker(_audioService.CurrentTrack);
        return await TrySaveAsync();
    }
}
