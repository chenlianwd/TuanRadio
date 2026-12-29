using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    internal LibraryWorkspace? CreateWorkspace() => _recommendationService is RecommendationService engine
        ? new(SettingsVM.AccountPaths, _audioService, engine, () => Task.FromResult(PlaylistVM.LibrarySnapshot(SettingsVM)),
            async (data, undo) =>
            {
                await SettingsVM.ImportPreferencesAsync(data, undo);
                await PlaylistVM.ImportFavoritesAsync(data, undo);
            }, song =>
            {
                _audioService.PlayOneShot(song.Online().ToTrack(""), AppLanguage.T("每日节目", "Daily radio"));
                return Task.CompletedTask;
            }, (target, theme) => OpeningAnnouncement = AnnounceOpeningAsync(
                string.Empty, target, SelectedCharacter.Id, _lifetimeCts.Token, theme))
            { DjId = () => _djService.DjId, LocalLibrary = _localLibrary, DeviceFavorites = () => PlaylistVM.Favorites } : null;
}

public partial class SettingsViewModel
{
    internal async Task ImportPreferencesAsync(LibraryBundle data, Stack<Func<Task>> undo)
    {
        if (data.Hosts.Length > 0)
        {
            var hosts = data.Hosts.Select(h => h.Create()).ToArray();
            undo.Push(() =>
            {
                foreach (var host in hosts) Characters.Remove(host);
                PersistCustomCharacters();
                return Task.CompletedTask;
            });
            foreach (var host in hosts) Characters.Add(host);
            PersistCustomCharacters();
        }
        if (data.Preferences is not { } prefs) return;
        async Task SetAsync(LibraryPreferences options)
        {
            TtsEnabled = options.Speech;
            RadioSoundFxEnabled = options.RadioFx;
            await SaveAsync(persistLlmFields: false);
            if (!_lastSaveSucceeded) throw new IOException();
        }
        var before = new LibraryPreferences(TtsEnabled, RadioSoundFxEnabled);
        undo.Push(() => SetAsync(before));
        await SetAsync(prefs);
    }
}

public partial class PlaylistViewModel
{
    public string DailyLabel => AppLanguage.T("每日与同步", "Daily & sync");

    internal LibraryBundle LibrarySnapshot(SettingsViewModel settings)
    {
        if (_isLoading || _futureFormatSkipped) throw new InvalidOperationException();
        var songs = LibrarySong.Export(Tracks);
        var map = songs.ToDictionary(t => t.Id);
        var lists = SyncedPlaylists.Select(l => new LibraryList(l.Name,
            l.TrackSourceIds.Where(map.ContainsKey).Select(id => map[id]).ToArray())).ToList();
        if (songs.Length > 0) lists.Add(new("Windows · " + AppLanguage.T("曲库", "Library"), songs));
        return new(1, LibrarySong.Export(Favorites), lists.ToArray(),
            settings.Characters.Where(c => c.IsCustom).Select(LibraryHost.From).ToArray(),
            new(settings.TtsEnabled, settings.RadioSoundFxEnabled));
    }

    internal async Task ImportFavoritesAsync(LibraryBundle data, Stack<Func<Task>> undo)
    {
        if (data.Favorites.Length == 0) return;
        if (_isLoading || _futureFormatSkipped) throw new InvalidOperationException();
        var added = new List<Track>();
        var marked = new List<Track>();
        undo.Push(async () =>
        {
            MutateWithoutAutosave(() =>
            {
                foreach (var t in marked)
                {
                    _favoriteIds.Remove(t.Id);
                    t.IsFavorite = false;
                    Favorites.Remove(t);
                }
                foreach (var t in added)
                {
                    Tracks.Remove(t);
                    _audioService.RemoveTrack(t);
                }
            });
            ApplyLibraryPlaylistFilter();
            if (!await TrySaveAsync()) throw new IOException();
        });
        MutateWithoutAutosave(() =>
        {
            foreach (var entry in data.Favorites)
            {
                var track = Tracks.FirstOrDefault(t => t.SourceId == entry.Id);
                if (track == null)
                {
                    track = entry.Online().ToTrack("");
                    if (Tracks.Any(t => t.Id == track.Id)) track.Id = Guid.NewGuid().ToString();
                    added.Add(track);
                    Tracks.Add(track);
                }
                if (!_favoriteIds.Add(track.Id)) continue;
                marked.Add(track);
                track.IsFavorite = true;
                Favorites.Add(track);
            }
        });
        if (added.Count > 0) _audioService.AddTracks(added);
        ApplyLibraryPlaylistFilter();
        if (!await TrySaveAsync()) throw new IOException();
    }
}
