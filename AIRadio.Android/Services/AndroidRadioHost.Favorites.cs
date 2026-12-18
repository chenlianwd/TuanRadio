using AIRadio.Android.Platform;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private readonly SemaphoreSlim _onlineFavoritesGate = new(1, 1);
    private readonly Task _onlineFavoritesReady;
    private List<OnlineTrack> _onlineFavorites = [];

    /// <summary>启动时在后台读出收藏；读完之前查询一律当作没收藏。</summary>
    public Task OnlineFavoritesReady => _onlineFavoritesReady;

    public bool IsOnlineFavorite(string id)
    {
        lock (_onlineFavorites)
            return _onlineFavorites.Any(favorite => favorite.Id == id);
    }

    // 最近收藏的排在最前
    public IReadOnlyList<OnlineTrack> GetOnlineFavorites()
    {
        lock (_onlineFavorites)
            return _onlineFavorites.ToArray();
    }

    // 收藏或取消收藏，返回操作后是否在收藏里。写盘失败只记日志：内存里的状态保留到进程结束
    public async Task<bool> ToggleOnlineFavoriteAsync(OnlineTrack track)
    {
        if (string.IsNullOrWhiteSpace(track.Id))
            return false;

        await _onlineFavoritesReady.ConfigureAwait(false);
        await _onlineFavoritesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool saved;
            lock (_onlineFavorites)
            {
                // 再点一次是取消收藏：同一首只留一条
                var updated = _onlineFavorites.Where(favorite => favorite.Id != track.Id).ToList();
                saved = updated.Count == _onlineFavorites.Count;
                if (saved)
                    updated.Insert(0, track);
                _onlineFavorites = updated;
            }

            try
            {
                await AndroidOnlineFavoritesStore.SaveAsync(Paths, _onlineFavorites).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog($"Save online favorites failed: {ex.GetType().Name}");
            }
            NotifyUpdated();
            return saved;
        }
        finally
        {
            _onlineFavoritesGate.Release();
        }
    }

    private async Task LoadOnlineFavoritesAsync()
    {
        var loaded = await AndroidOnlineFavoritesStore.LoadAsync(Paths).ConfigureAwait(false);
        lock (_onlineFavorites)
            _onlineFavorites = loaded;
        NotifyUpdated();
    }
}
