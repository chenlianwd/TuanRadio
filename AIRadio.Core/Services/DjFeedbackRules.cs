using AIRadio.Desktop.Models;
using System.Diagnostics.CodeAnalysis;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 反馈行每个动作各自要做什么。含义与桌面端的反馈行一致：不喜欢会切歌，并把这首歌在本轮拉黑；
/// 安静点、燃一点改会话氛围，电台模式下顺手换歌；来首相似的不打断在播曲目；喜欢只记信号。
/// </summary>
public static class DjFeedbackRules
{
    public static bool IsSong([NotNullWhen(true)] Track? current)
        => current is { IsLiveStream: false, IsPodcastEpisode: false };

    /// <summary>这一动作记不记进长期收听画像；故事只是讲一段，不学习，返回 null。</summary>
    public static ListeningEventType? ProfileEventOf(MusicFeedbackAction action) => action switch
    {
        MusicFeedbackAction.Like => ListeningEventType.Like,
        MusicFeedbackAction.Dislike => ListeningEventType.Dislike,
        MusicFeedbackAction.Similar => ListeningEventType.Similar,
        MusicFeedbackAction.Calmer => ListeningEventType.Calmer,
        MusicFeedbackAction.Energetic => ListeningEventType.Energetic,
        _ => null,
    };

    /// <summary>这一动作要把会话氛围改成什么；不改返回 null。</summary>
    public static string? MoodBiasOf(MusicFeedbackAction action) => action switch
    {
        MusicFeedbackAction.Calmer => "calm",
        MusicFeedbackAction.Energetic => "energetic",
        _ => null,
    };

    /// <summary>
    /// 不喜欢总会切歌。氛围类只在下一首来自推荐时切歌，保留用户已排好的队列。
    /// </summary>
    public static bool RequestsImmediateSkip(MusicFeedbackAction action, bool radioMode, bool hasQueuedTracks = false)
        => action == MusicFeedbackAction.Dislike
           || (action is MusicFeedbackAction.Calmer or MusicFeedbackAction.Energetic && radioMode && !hasQueuedTracks);
}
