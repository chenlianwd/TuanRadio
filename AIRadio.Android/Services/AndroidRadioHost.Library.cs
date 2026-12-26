using Android.App;
using Android.Content;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Uri = Android.Net.Uri;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private const string LibraryFavoritesKey = "favorite_ids";
    private const string LastLocalTrackKey = "last_local_track";
    private const string PendingFolderKey = "pending_music_folder";
    private const string PreviousFolderKey = "previous_music_folder";
    private readonly AndroidLocalLibraryAccess _documentAccess;
    private readonly ISharedPreferences _libraryPreferences;
    private readonly SemaphoreSlim _libraryOperation = new(1, 1);
    private readonly object _libraryPreferencesGate = new();
    private readonly Task _storesReady;

    public string? LocalFolderRecoveryError { get; private set; }

    public async Task<bool> PickLocalMusicFolderAsync()
    {
        await _storesReady;
        LocalFolderRecoveryError = null;
        return await PlatformBridge.PickMusicFolderAsync();
    }

    public async Task HandleLocalFolderResultAsync(int requestCode, Result resultCode, Intent? data)
    {
        try
        {
            await PlatformBridge.ImportMusicFolderResultAsync(
                _appContext, requestCode, resultCode, data, ImportPickedLocalFolderAsync);
        }
        catch (Exception ex)
        {
            ReportLocalFolderRecoveryError(ex);
        }
    }

    private async Task ImportPickedLocalFolderAsync(string folder)
    {
        await _storesReady.ConfigureAwait(false);
        await _libraryOperation.WaitAsync().ConfigureAwait(false);
        try
        {
            await ReplaceLocalMusicFolderAsync(folder, persistPending: true).ConfigureAwait(false);
        }
        finally
        {
            _libraryOperation.Release();
        }
    }

    private async Task ResumeLocalFolderImportAsync()
    {
        if (_libraryPreferences.GetString(PendingFolderKey, null) is not { Length: > 0 } folder)
            return;
        try
        {
            await ReplaceLocalMusicFolderAsync(folder, persistPending: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReportLocalFolderRecoveryError(ex);
        }
    }

    private async Task ReplaceLocalMusicFolderAsync(string folder, bool persistPending)
    {
        var previous = persistPending ? LocalLibrary.DocumentFolder : _libraryPreferences.GetString(PreviousFolderKey, null);
        try
        {
            if (persistPending)
            {
                using var editor = _libraryPreferences.Edit()
                    ?? throw new IOException("The music folder import could not be saved.");
                editor.PutString(PendingFolderKey, folder);
                editor.PutString(PreviousFolderKey, previous);
                if (!editor.Commit())
                    throw new IOException("The music folder import could not be saved.");
            }

            if (persistPending || LocalLibrary.DocumentFolder != folder)
                await LocalLibrary.SetDocumentFolderAsync(folder).ConfigureAwait(false);
            if (previous is not null && previous != folder)
                ReleaseLibraryGrant(previous);
        }
        catch
        {
            if (folder != LocalLibrary.DocumentFolder)
                ReleaseLibraryGrant(folder);
            throw;
        }
        finally
        {
            using var editor = _libraryPreferences.Edit();
            editor?.Remove(PendingFolderKey);
            editor?.Remove(PreviousFolderKey);
            editor?.Apply();
        }

        LocalFolderRecoveryError = null;
        MigrateLocalTrackPreferences();
        NotifyUpdated();
    }

    private void ReportLocalFolderRecoveryError(Exception ex)
    {
        LocalFolderRecoveryError = ex is UnauthorizedAccessException or Java.Lang.SecurityException
            ? AppLanguage.T("目录读取权限已失效，请重新选择音乐目录。", "Folder access has expired. Choose the music folder again.")
            : AppLanguage.T("无法恢复音乐目录，请重新选择目录。", "The music folder couldn't be restored. Choose the folder again.");
        AppendLog($"Local folder import failed: {ex.GetType().Name}");
        NotifyUpdated();
    }

    public async Task RemoveLocalMusicFolderAsync()
    {
        await _storesReady;
        await _libraryOperation.WaitAsync();
        try
        {
            var previous = LocalLibrary.DocumentFolder;
            await LocalLibrary.SetDocumentFolderAsync(null);
            if (previous is not null)
                ReleaseLibraryGrant(previous);
            LocalFolderRecoveryError = null;
            NotifyUpdated();
        }
        finally
        {
            _libraryOperation.Release();
        }
    }

    public async Task RescanLocalMusicFolderAsync()
    {
        await _storesReady;
        await _libraryOperation.WaitAsync();
        try
        {
            await LocalLibrary.RescanAsync();
            LocalFolderRecoveryError = null;
            MigrateLocalTrackPreferences();
            NotifyUpdated();
        }
        finally
        {
            _libraryOperation.Release();
        }
    }

    public OnlineTrack? LastLocalTrack
    {
        get
        {
            var id = _libraryPreferences.GetString(LastLocalTrackKey, null);
            return id is null ? null : LocalLibrary.FindTrack(id);
        }
    }

    public IReadOnlyList<OnlineTrack> GetLocalFavorites()
        => ReadFavoriteIds().Select(LocalLibrary.FindTrack).OfType<OnlineTrack>()
            .OrderBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

    public bool IsLocalFavorite(string id) => ReadFavoriteIds().Contains(id);

    public void ToggleLocalFavorite(string id)
    {
        if (LocalLibrary.FindTrack(id) is not { } track)
            return;
        lock (_libraryPreferencesGate)
        {
            var favorites = ReadFavoriteIds();
            if (!favorites.Remove(track.Id))
                favorites.Add(track.Id);
            using var editor = _libraryPreferences.Edit();
            editor?.PutStringSet(LibraryFavoritesKey, favorites);
            editor?.Apply();
        }
    }

    internal bool SaveMatchedLocalFavorites(IReadOnlyList<string> ids)
    {
        lock (_libraryPreferencesGate)
        {
            var favorites = ReadFavoriteIds();
            favorites.UnionWith(ids);
            using var editor = _libraryPreferences.Edit();
            editor?.PutStringSet(LibraryFavoritesKey, favorites);
            return editor?.Commit() == true;
        }
    }

    private HashSet<string> ReadFavoriteIds()
        => new(_libraryPreferences.GetStringSet(LibraryFavoritesKey, null) ?? [], StringComparer.Ordinal);

    private void MigrateLocalTrackPreferences()
    {
        lock (_libraryPreferencesGate)
        {
            var ids = ReadFavoriteIds();
            var updated = ids.Select(id => LocalLibrary.FindTrack(id)?.Id ?? id).ToHashSet(StringComparer.Ordinal);
            var last = _libraryPreferences.GetString(LastLocalTrackKey, null);
            var updatedLast = last is null ? null : LocalLibrary.FindTrack(last)?.Id ?? last;
            if (ids.SetEquals(updated) && last == updatedLast)
                return;

            using var editor = _libraryPreferences.Edit();
            editor?.PutStringSet(LibraryFavoritesKey, updated);
            editor?.PutString(LastLocalTrackKey, updatedLast);
            editor?.Apply();
        }
    }

    private void OnLocalTrackStarted(Track? track)
    {
        if (track is null || !track.FilePath.StartsWith("content://", StringComparison.Ordinal) ||
            track.SourceId is not { } id || LocalLibrary.FindTrack(id) is not { } indexed)
            return;

        lock (_libraryPreferencesGate)
        {
            if (_libraryPreferences.GetString(LastLocalTrackKey, null) != indexed.Id)
            {
                using var editor = _libraryPreferences.Edit();
                editor?.PutString(LastLocalTrackKey, indexed.Id);
                editor?.Apply();
            }
        }

        if (track.CoverArt is null)
            _ = LoadLocalArtworkAsync(track, track.FilePath);
    }

    private async Task LoadLocalArtworkAsync(Track track, string source)
    {
        try
        {
            var cover = await Task.Run(() => _documentAccess.ReadArtwork(source)).ConfigureAwait(false);
            if (cover is null)
                return;

            await AndroidUiDispatcher.Instance.InvokeAsync(() =>
            {
                if (ReferenceEquals(Audio.CurrentTrack, track) && track.FilePath == source)
                {
                    track.CoverArt = cover;
                    NotifyUpdated();
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppendLog($"Local artwork unavailable: {ex.GetType().Name}");
        }
    }

    private void ReleaseLibraryGrant(string folder)
    {
        try
        {
            using var uri = Uri.Parse(folder)!;
            _appContext.ContentResolver?.ReleasePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission);
        }
        catch (Java.Lang.SecurityException)
        {
            // The user or the document provider may already have revoked it.
        }
        catch (Exception ex)
        {
            // 旧授权清理失败不改变已经提交的目录，也不能覆盖导入失败的原始异常。
            AppendLog($"Local folder permission cleanup failed: {ex.GetType().Name}");
        }
    }
}
