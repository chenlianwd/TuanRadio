using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace AIRadio.Desktop.ViewModels;

public partial class PlaylistViewModel
{
    private int _recentVersion;
    public string RecentTitle => AppLanguage.T("最近播放", "Recent");
    public string RecentClearLabel => AppLanguage.T("清空记录", "Clear history");
    public string RecentConfirmLabel => AppLanguage.T("确认清空", "Confirm");
    [Reactive] public partial IReadOnlyList<Track> RecentTracks { get; private set; } = [];
    [Reactive] public partial bool ConfirmRecentClear { get; set; }
    [Reactive] public partial bool HasRecent { get; private set; }
    [Reactive] public partial string RecentStatus { get; private set; } = "";
    public ReactiveCommand<Track, Unit> PlayRecentCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearRecentCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelRecentClearCommand { get; }

    internal async Task RefreshRecentAsync(bool clear = false)
    {
        var version = ++_recentVersion;
        try
        {
            var history = (_audioService as AudioService)?.RecentMusic;
            if (clear && history != null) await history.ClearAsync();
            var snapshot = history == null ? Array.Empty<Track>() : await history.ReadAsync();
            if (version != _recentVersion || Volatile.Read(ref _disposed) != 0) return;
            // 文件仅按已导入的歌单身份回查，历史文件本身不能指定本地播放路径。
            RecentTracks = snapshot.Select(t => t.SourceId != null ? t :
                Tracks.FirstOrDefault(item => item.Id == t.Id && string.IsNullOrEmpty(item.SourceId)))
                .OfType<Track>().ToArray();
            HasRecent = snapshot.Length > 0;
            RecentStatus = RecentTracks.Count > 0
                ? AppLanguage.T($"最近播放 · {RecentTracks.Count} 首", $"Recently played · {RecentTracks.Count}")
                : HasRecent ? AppLanguage.T("记录中的文件已不在歌单中。", "These files are no longer in your library.")
                    : AppLanguage.T("听过的歌曲会显示在这里。", "Songs you play will appear here.");
        }
        catch (Exception)
        {
            if (version == _recentVersion && Volatile.Read(ref _disposed) == 0)
                RecentStatus = AppLanguage.T("无法更新播放记录，请重试。", "Could not update history. Try again.");
        }
    }
}
