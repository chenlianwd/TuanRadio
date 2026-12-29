using AIRadio.Android.Platform;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    internal LibraryWorkspace CreateWorkspace() => new(Paths, Audio, Recommendation, async () =>
    {
        await Task.WhenAll(_profileReady, OnlineFavoritesReady, CharactersReady);
        return new(1, LibrarySong.Export(GetOnlineFavorites().Select(t => t.ToTrack(""))), [],
            GetCharacters().Where(c => c.IsCustom).Select(LibraryHost.From).ToArray(),
            new(SettingsStore.Current.TtsEnabled, SettingsStore.Current.RadioSoundFxEnabled));
    }, ImportLibraryAsync, async song =>
    {
        var result = await PlayOnlineTrackAsync(song.Online());
        if (SelectionFeedback(result, song.Id.StartsWith("local:"), song.Title) != null)
            throw new InvalidOperationException();
    }, Orchestrator.AnnounceDailyAsync)
    {
        DjId = () => Dj.DjId,
        LocalLibrary = LocalMusicEnabled ? LocalLibrary : null,
        DeviceFavorites = () => GetLocalFavorites().Concat(GetOnlineFavorites()).Select(t => t.ToTrack(""))
    };

    private async Task ImportLibraryAsync(LibraryBundle delta, Stack<Func<Task>> undo)
    {
        if (delta.Hosts.Length > 0)
        {
            var hosts = delta.Hosts.Select(h => h.Create()).ToArray();
            async Task ChangeAsync(bool add)
            {
                await _charactersGate.WaitAsync();
                try
                {
                    lock (_customCharacters)
                    {
                        if (add) _customCharacters.AddRange(hosts);
                        else foreach (var host in hosts) _customCharacters.Remove(host);
                    }
                    await PersistCustomCharactersAsync(default);
                }
                finally { _charactersGate.Release(); }
                NotifyUpdated();
            }
            undo.Push(() => ChangeAsync(false));
            await ChangeAsync(true);
        }
        if (delta.Preferences is { } prefs)
        {
            async Task SetAsync(LibraryPreferences value)
            {
                SettingsStore.Current.TtsEnabled = value.Speech;
                SettingsStore.Current.RadioSoundFxEnabled = value.RadioFx;
                if (!await SettingsStore.SaveAsync()) throw new IOException();
                Dj.SetTtsEnabled(value.Speech);
                Audio.IsRadioSoundFxEnabled = value.RadioFx;
                SettingsUpdated?.Invoke();
                NotifyUpdated();
            }
            var old = new LibraryPreferences(SettingsStore.Current.TtsEnabled, SettingsStore.Current.RadioSoundFxEnabled);
            undo.Push(() => SetAsync(old));
            await SetAsync(prefs);
        }
        if (delta.Favorites.Length == 0) return;
        var added = delta.Favorites.Select(t => t.Online()).ToList();
        async Task ChangeFavoritesAsync(bool add)
        {
            await _onlineFavoritesGate.WaitAsync();
            try
            {
                var list = GetOnlineFavorites().ToList();
                if (add)
                {
                    var ids = list.Select(t => t.Id).ToHashSet();
                    added.RemoveAll(t => ids.Contains(t.Id));
                    list.InsertRange(0, added);
                }
                else list.RemoveAll(added.Contains);
                await AndroidOnlineFavoritesStore.SaveAsync(Paths, list);
                lock (_favoritesSync) _onlineFavorites = list;
            }
            finally { _onlineFavoritesGate.Release(); }
            NotifyUpdated();
        }
        undo.Push(() => ChangeFavoritesAsync(false));
        await ChangeFavoritesAsync(true);
    }
}
