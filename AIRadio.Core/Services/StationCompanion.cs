using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using static AIRadio.Desktop.Services.AppLanguage;

namespace AIRadio.Desktop.Services;

internal static class StationCompanion
{
    internal static string Welcome(IListeningProfileService? profile, string dj, DateTime now)
    {
        var greeting = now.Hour switch
        {
            >= 5 and < 12 => T("早上好", "Good morning"),
            >= 12 and < 18 => T("下午好", "Good afternoon"),
            >= 18 and < 23 => T("晚上好", "Good evening"),
            _ => T("夜深了", "Still awake")
        };
        var remembered = (profile as ListeningProfileService)?.RememberedArtist(dj);
        var snapshot = profile?.GetSnapshot();
        var familiar = snapshot?.MeetsInjectionThreshold == true
            ? snapshot.TimeBandPreferences.GetValueOrDefault(ListeningPersona.ResolveTimeBand(now))?.TopArtists.FirstOrDefault()
                ?? snapshot.TopArtists.FirstOrDefault()?.Artist
            : null;
        var artist = remembered ?? familiar;
        if (!string.IsNullOrWhiteSpace(artist))
            return T($"{greeting}，今天想重温{artist}的歌，还是试试新歌手？",
                $"{greeting}. More from {artist}, or a new artist today?");
        return (now.DayOfYear % 3) switch
        {
            0 => T($"{greeting}，今天哪首歌最能代表你的心情？", $"{greeting}. What song fits your mood today?"),
            1 => T($"{greeting}，想听轻快的歌，还是慢下来歇一会儿？", $"{greeting}. Something upbeat or time to unwind?"),
            _ => T($"{greeting}，今天想从哪位歌手开始？", $"{greeting}. Which artist should open the show?")
        };
    }

    internal static string Preview(IAudioService audio, RadioProgram? program)
    {
        var current = audio.CurrentTrack;
        if (current != null && audio.RepeatMode == "single")
            return T("当前为单曲循环。", "The current track is on repeat.");
        var queue = audio.PlaybackQueue;
        var index = audio.PlaybackQueueIndex;
        if (audio.IsShuffled && queue.Count > 1)
            return T("随机播放中，下一首尚未确定。", "Shuffle is on. The next track is undecided.");
        var upcoming = queue.Skip(Math.Max(0, index + 1));
        if (audio.RepeatMode == "list" && index >= 0 && index < queue.Count)
            upcoming = upcoming.Concat(queue.Take(index + 1));
        var titles = upcoming.Take(3).Select(t => t.Title).ToArray();
        if (titles.Length > 0) return T("接下来播放 ", "Up next · ") + string.Join(" → ", titles);
        var candidates = program?.Tracks.Where(p => p.IsPlayable && !ReferenceEquals(p.Track, current)
                && (current?.SourceId == null || p.Track.SourceId != current.SourceId))
            .Take(3).Select(p => p.Track.Title).ToArray();
        return candidates is { Length: > 0 }
            ? T("本期其他推荐 ", "Also in this set · ") + string.Join(" · ", candidates)
            : T("暂无待播曲目。", "Nothing queued yet.");
    }

    internal static async Task<string?> ReplyAsync(string text, string dj, IListeningProfileService? profile,
        IAudioService audio, Func<RadioProgram?>? getProgram)
    {
        var local = profile as ListeningProfileService;
        var command = text.Trim().TrimEnd('。','！','!','?','？','.').ToLowerInvariant();
        if (command is "节目预告" or "接下来播什么" or "what's up next" or "what’s up next") return Preview(audio, getProgram?.Invoke());
        if (command is "今天聊什么" or "what shall we talk about") return Welcome(profile, dj, DateTime.Now);
        if (command is "你记得我喜欢谁吗" or "who did i ask you to remember")
            return local?.RememberedArtists(dj) is { Length: > 0 } names
                ? T($"你让我记住了{string.Join("、", names)}。", $"You asked me to remember {string.Join(", ", names)}.")
                : T("我还没有记下你指定的歌手。", "No artist saved for this DJ.");
        string? artist = null;
        if (command is "记住我喜欢这位歌手" or "remember this artist")
        {
            if (audio.CurrentTrack is not { IsPodcastEpisode: false, IsLiveStream: false } song ||
                string.IsNullOrWhiteSpace(song.Artist)) return T("请先播放有歌手信息的歌曲。", "Play a song with an artist first.");
            artist = song.Artist.Trim();
        }
        else if (command is not ("忘掉我指定的歌手" or "forget my artist")) return null;
        if (local == null || !local.RememberArtist(dj, artist))
            return T("无法更新，请检查学习开关、歌手信息或是否已记满 8 位。", "Check learning settings, artist details or the 8-artist limit.");
        // Explicit changes must survive process termination as soon as the acknowledgement appears.
        if (!await local.TryFlushAsync(CancellationToken.None).ConfigureAwait(false) || local.RememberedArtist(dj) != artist)
            return T("未能确认本机记忆已保存，请重试。", "Could not confirm the change was saved. Please retry.");
        return artist == null
            ? T("已清除这位主播记下的所有歌手。", "Cleared this DJ’s saved artists.")
            : T("这位主播已在本机记住当前歌手。", "This DJ saved the current artist on this device.");
    }
}
