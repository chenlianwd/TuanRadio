using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using static AIRadio.Desktop.Services.AppLanguage;

namespace AIRadio.Android.UI;

internal static class MobileBatchRematch
{
    internal static void Show(MobileOverlayHost overlay, AndroidRadioHost host, IReadOnlyList<Track> originals,
        bool fromQueue, string? provider = null, string? source = null, Action? refresh = null)
    {
        var version = host.MusicSourcesVersion;
        var scope = fromQueue ? T("队列 → 收藏", "Queue → Favorites") : T("收藏", "Favorites");
        source ??= T("全部已启用音源", "All enabled sources");
        var batch = new BatchRematch(originals, host.MusicBroker, provider, $"{scope} · {source}",
            (editions, token) => version == host.MusicSourcesVersion
                ? host.SaveMatchedFavoritesAsync(editions, fromQueue, host.SaveMatchedLocalFavorites, token)
                : Task.FromResult(false));
        var panel = new BatchRematchPanel(batch);
        void CheckSources()
        {
            if (version != host.MusicSourcesVersion) batch.Dispose();
        }
        host.StateUpdated += CheckSources;
        overlay.ShowSheet(T("批量匹配", "Find versions"), panel, onClosed: () =>
        {
            host.StateUpdated -= CheckSources;
            panel.Dispose();
            refresh?.Invoke();
        });
    }
}
