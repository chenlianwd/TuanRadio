using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    // 空闲引导（反馈行与歌曲故事共用）：静默早退会被当成“按钮无效”
    private static string NoTrackGuidanceText => AppLanguage.T(
        "现在没有在播的歌，先点一首或让我开个台吧。",
        "Nothing is playing yet — pick a song or ask me to start the station.");

    // DJ 反馈行，口径与桌面端一致：反馈落会话与长期画像，安静点/燃一点改氛围，
    // 不喜欢立即切歌，氛围类仅在下一首由电台推荐时切歌。
    public void SendTrackFeedback(MusicFeedbackAction action)
    {
        var current = Audio.CurrentTrack;
        if (!DjFeedbackRules.IsSong(current))
        {
            AddChatMessage(new ChatMessage { Role = MessageRole.Assistant, Content = NoTrackGuidanceText, Timestamp = DateTime.Now });
            return;
        }

        var trackId = current.SourceId;
        if (string.IsNullOrWhiteSpace(trackId))
            trackId = current.Id;

        Recommendation.RecordFeedback(new UserMusicFeedback
        {
            TrackId = trackId,
            Title = current.Title,
            Artist = current.Artist,
            Action = action
        });

        // 长期画像同步记录同一信号（氛围类事件本身即氛围信号）
        if (DjFeedbackRules.ProfileEventOf(action) is { } profileType)
        {
            ListeningProfile.RecordEvent(new ListeningEventData
            {
                Type = profileType,
                Title = current.Title,
                Artist = current.Artist,
                SourceId = trackId
            });
        }

        // 安静点 / 燃一点同步改会话氛围，下一首推荐就跟着变
        if (DjFeedbackRules.MoodBiasOf(action) is { } mood)
            Recommendation.SetMoodBias(mood);

        // Next 优先消费队列。还有排好的歌时保留播放顺序，等下次推荐再用新氛围。
        var hasQueuedTracks = !Audio.TryGetRemainingPlaybackContextTracks(out var remaining) || remaining.Count > 0;
        var skipRequested = DjFeedbackRules.RequestsImmediateSkip(action, Audio.RepeatMode == "radio", hasQueuedTracks);
        if (skipRequested)
            Next();

        var ack = DescribeFeedback(action, skipRequested);
        // 「喜欢」不刷聊天气泡（与桌面端的收藏一致：模板文案每点必现很吵），只把回应亮在卡片上
        if (action != MusicFeedbackAction.Like)
        {
            AddChatMessage(new ChatMessage { Role = MessageRole.Assistant, Content = ack, Timestamp = DateTime.Now });
        }

        LastDjLine = ack;
        AppendLog($"Feedback: {action}");
        NotifyUpdated();
    }

    // 每个动作给一句回应。这个版本没有节目单可重排，「相似」就不承诺重排
    private static string DescribeFeedback(MusicFeedbackAction action, bool skipRequested) => action switch
    {
        MusicFeedbackAction.Like => AppLanguage.T(
            "记下了，之后多给你安排这样的。",
            "Noted — more of this coming your way."),
        MusicFeedbackAction.Dislike => skipRequested
            ? AppLanguage.T("收到，这就跳过，本轮不再安排它。", "Got it — skipping it now; benched for this session.")
            : AppLanguage.T("收到，本轮不再安排它。", "Got it — benched for this session."),
        MusicFeedbackAction.Similar => AppLanguage.T(
            "收到，接下来多来点这种感觉的。",
            "Got it — more like this coming up."),
        MusicFeedbackAction.Calmer => skipRequested
            ? AppLanguage.T("好，这就换一首舒缓一点的。", "Sure — switching to something calmer now.")
            : AppLanguage.T("好，从下次推荐开始选舒缓一点的歌。", "I'll pick something calmer for the next recommendation."),
        MusicFeedbackAction.Energetic => skipRequested
            ? AppLanguage.T("收到，这就换一首燃一点的。", "Got it — switching to something more energetic now.")
            : AppLanguage.T("好，从下次推荐开始选燃一点的歌。", "I'll pick something more energetic for the next recommendation."),
        _ => string.Empty
    };

    // 歌曲故事：大模型现写一段，进气泡并朗读。没配大模型时提示去开启，调用失败时提示稍后再试
    public async Task TellSongStoryAsync(CancellationToken cancellationToken = default)
    {
        var current = Audio.CurrentTrack;
        if (!DjFeedbackRules.IsSong(current))
        {
            AddChatMessage(new ChatMessage { Role = MessageRole.Assistant, Content = NoTrackGuidanceText, Timestamp = DateTime.Now });
            return;
        }

        if (!IsAiConfigured)
        {
            AddChatMessage(new ChatMessage { Role = MessageRole.System, Content = AiNotConfiguredHint, Timestamp = DateTime.Now });
            return;
        }

        var story = await Dj.GenerateSongStoryAsync(current, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested || !ReferenceEquals(current, Audio.CurrentTrack))
            return;

        if (story.Lines.Count == 0)
        {
            AddChatMessage(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = AppLanguage.T(
                    "这首的故事暂时没组织好，稍后再试试。",
                    "Couldn't piece together a story for this one — try again in a bit."),
                Timestamp = DateTime.Now
            });
            return;
        }

        var text = string.Join(" ", story.Lines.Select(line => line.Text));
        AddChatMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorName = Dj.DjName,
            AuthorId = Dj.DjId,
            Content = text,
            Timestamp = DateTime.Now
        });
        LastDjLine = text;
        AppendLog("Song story ready");
        NotifyUpdated();
        await Orchestrator.SpeakDjTextAsync(text, cancellationToken).ConfigureAwait(false);
    }

    // 把一首歌从「不爱听的歌」里移除：长期画像与本次会话两处都撤。
    // 两处都没有匹配（陈旧条目）时返回 false，界面就不发「已移除」的假确认。
    public bool RemoveProfileBlacklist(string? title, string? artist)
    {
        var removed = ListeningProfile.RemoveDislikeEvents(title, artist);
        var sessionRemoved = Recommendation.RemoveDislikeFeedback(title, artist);
        if (removed || sessionRemoved)
            AppendLog("Profile blacklist item removed");
        NotifyUpdated();
        return removed || sessionRemoved;
    }

    public async Task SetChatLearningAsync(bool enabled)
    {
        await _profileReady.ConfigureAwait(false);
        ListeningProfile.ChatLearningEnabled = enabled;
        SettingsStore.Current.ChatLearningEnabled = enabled;
        NotifyUpdated();
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        if (!enabled)
            await ListeningProfile.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RefreshChatImpressionAsync()
    {
        await ListeningProfile.RefreshImpressionAsync(CancellationToken.None).ConfigureAwait(false);
        NotifyUpdated();
    }

    // 手动重新归纳口味与性格印象。返回的话给设置页的状态行用：两段都没变就如实说没归纳出来
    public async Task<string> RegenerateProfileDigestAsync()
    {
        await _profileReady.ConfigureAwait(false);
        var before = ListeningProfile.GetSnapshot();
        await ListeningProfile.RefreshDigestAsync(CancellationToken.None, force: true).ConfigureAwait(false);
        if (ListeningProfile.ChatLearningEnabled)
            await ListeningProfile.RefreshImpressionAsync(CancellationToken.None, force: true).ConfigureAwait(false);
        var after = ListeningProfile.GetSnapshot();
        NotifyUpdated();

        var changed = !string.Equals(before.Digest?.Text, after.Digest?.Text, StringComparison.Ordinal) ||
                      before.Digest?.GeneratedAt != after.Digest?.GeneratedAt ||
                      !string.Equals(before.Impression?.Text, after.Impression?.Text, StringComparison.Ordinal) ||
                      before.Impression?.GeneratedAt != after.Impression?.GeneratedAt;
        return changed
            ? AppLanguage.T("已重新归纳", "Regenerated")
            : AppLanguage.T(
                "归纳未完成——稍后再试或检查 AI 服务",
                "Summary not updated — try again later or check the AI service");
    }

    // 播客 AI 速读：有文字简介就提炼成一分钟导听，进气泡并朗读。
    // 这个版本没有音频转写，没有简介的单集做不了。返回的话给发现页的状态行用。
    public async Task<(bool Done, string Message)> DigestPodcastEpisodeAsync(
        PodcastEpisode episode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(episode.Summary))
            return (false, AppLanguage.Get("S_PodcastNoShownotes"));

        var script = await Dj.GeneratePodcastDigestAsync(episode, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
            return (false, string.Empty);

        if (string.IsNullOrWhiteSpace(script.Text))
            return (false, AppLanguage.Get("S_PodcastNoShownotes"));

        AddChatMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorName = Dj.DjName,
            AuthorId = Dj.DjId,
            Content = script.Text,
            Timestamp = DateTime.Now
        });
        LastDjLine = script.Text;
        AppendLog("Podcast digest ready");
        NotifyUpdated();
        // 朗读交给编排器（先后两段它会排队），不等它念完：调用方拿到正文就该更新界面
        _ = Orchestrator.SpeakDjTextAsync(script.Text, CancellationToken.None);
        return (true, AppLanguage.T(
            "速读已生成，DJ 正在念，对话页可以回看。",
            "Digest ready — the DJ is reading it out. Find it again in Chat."));
    }
}
