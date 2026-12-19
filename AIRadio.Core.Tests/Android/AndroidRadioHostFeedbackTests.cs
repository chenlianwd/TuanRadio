using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests.Android;

// DJ 反馈行、歌曲故事、播客速读与画像入口：记了什么、切不切歌、气泡与朗读各给了什么
public sealed class AndroidRadioHostFeedbackTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");
    private readonly HttpClient _client;

    public AndroidRadioHostFeedbackTests() => _client = new HttpClient(new ScriptedHandler());

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private async Task<AndroidRadioHost> CreateAsync(bool aiConfigured = true)
    {
        var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);
        await host.Ready;
        host.IsAiConfigured = aiConfigured;
        host.DjMock.SetupGet(d => d.DjName).Returns("Lumen");
        host.DjMock.SetupGet(d => d.DjId).Returns("lumen");
        return host;
    }

    // 让一首歌成为当前曲目；第二首留着排队（地址还没解析）
    private static async Task<Track> MakeCurrentAsync(AndroidRadioHost host, string sourceId, string title, string artist, bool withQueuedTrack = false)
    {
        var track = new Track
        {
            Id = sourceId,
            SourceId = sourceId,
            Title = title,
            Artist = artist,
            // 地址各不相同：地址相同的话核心库会当成同一首，不换曲
            FilePath = $"https://cdn.example/{sourceId}.mp3"
        };
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        if (withQueuedTrack)
        {
            host.StartOnlineTrackListContext(
                [new OnlineTrack { Id = sourceId, Title = title, Artist = artist, Source = "netease" },
                 new OnlineTrack { Id = "netease:next", Title = "下一首", Artist = "别人", Source = "netease" }],
                startIndex: 0,
                track,
                contextName: "测试队列");
        }
        else
        {
            host.Audio.PlayTrack(track);
        }
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(track, host.Audio.CurrentTrack);
        return track;
    }

    [Fact]
    public async Task Feedback_NothingPlaying_LeavesAGuidanceLineAndRecordsNothing()
    {
        using var host = await CreateAsync();

        host.SendTrackFeedback(MusicFeedbackAction.Dislike);

        var message = Assert.Single(host.GetChatMessagesSnapshot());
        Assert.Equal(MessageRole.Assistant, message.Role);
        Assert.Equal(AppLanguage.T(
            "现在没有在播的歌，先点一首或让我开个台吧。",
            "Nothing is playing yet — pick a song or ask me to start the station."), message.Content);
        // 这只是界面上的引导，不算 DJ 说过的话
        Assert.Equal(string.Empty, host.LastDjLine);
        Assert.Equal(0, host.ListeningProfile.GetSnapshot().TotalEventsIngested);
    }

    // 「喜欢」只记信号：不刷气泡，也不切歌
    [Fact]
    public async Task Feedback_Like_RecordsTheSignalWithoutAChatBubble()
    {
        using var host = await CreateAsync();
        var track = await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        var selection = host.Audio.TrackSelectionVersion;

        host.SendTrackFeedback(MusicFeedbackAction.Like);

        Assert.Empty(host.GetChatMessagesSnapshot());
        Assert.Equal(1, host.ListeningProfile.GetSnapshot().TotalEventsIngested);
        Assert.Equal(selection, host.Audio.TrackSelectionVersion);
        Assert.Null(host.Recommendation.CurrentMoodBias);
        Assert.Equal(
            AppLanguage.T("记下了，之后多给你安排这样的。", "Noted — more of this coming your way."),
            host.LastDjLine);
        Assert.Contains("Feedback: Like", host.Logs);
    }

    // 不喜欢总会切歌，并把这首歌在本轮拉黑：会话与长期画像两处都记
    [Fact]
    public async Task Feedback_Dislike_SkipsNowAndBlacksTheSongForThisSession()
    {
        using var host = await CreateAsync();
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        var selection = host.Audio.TrackSelectionVersion;

        host.SendTrackFeedback(MusicFeedbackAction.Dislike);

        Assert.NotEqual(selection, host.Audio.TrackSelectionVersion);
        Assert.True(host.Recommendation.RemoveDislikeFeedback("晴天", "周杰伦"));
        var blacklist = Assert.Single(host.ListeningProfile.GetSnapshot().DislikeBlacklist);
        Assert.Equal("晴天", blacklist.Title);
        var message = Assert.Single(host.GetChatMessagesSnapshot());
        Assert.Equal(MessageRole.Assistant, message.Role);
        Assert.Equal(
            AppLanguage.T("收到，这就跳过，本轮不再安排它。", "Got it — skipping it now; benched for this session."),
            message.Content);
    }

    [Fact]
    public async Task Feedback_Similar_NeitherSkipsNorChangesTheMood()
    {
        using var host = await CreateAsync();
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        var selection = host.Audio.TrackSelectionVersion;

        host.SendTrackFeedback(MusicFeedbackAction.Similar);

        Assert.Equal(selection, host.Audio.TrackSelectionVersion);
        Assert.Null(host.Recommendation.CurrentMoodBias);
        Assert.Equal(1, host.ListeningProfile.GetSnapshot().TotalEventsIngested);
        Assert.Equal(
            AppLanguage.T("收到，接下来多来点这种感觉的。", "Got it — more like this coming up."),
            host.LastDjLine);
    }

    // 队列里还有排好的歌：改氛围，但保留播放顺序，等下次推荐再用新氛围
    [Fact]
    public async Task Feedback_CalmerWithQueuedTracks_ChangesTheMoodAndKeepsTheQueue()
    {
        using var host = await CreateAsync();
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦", withQueuedTrack: true);
        host.Audio.SetRepeatMode("radio");
        var selection = host.Audio.TrackSelectionVersion;

        host.SendTrackFeedback(MusicFeedbackAction.Calmer);

        Assert.Equal("calm", host.Recommendation.CurrentMoodBias);
        Assert.Equal(selection, host.Audio.TrackSelectionVersion);
        Assert.Equal(2, host.Audio.PlaybackQueue.Count);
        Assert.Equal(
            AppLanguage.T("好，从下次推荐开始选舒缓一点的歌。", "I'll pick something calmer for the next recommendation."),
            host.LastDjLine);
    }

    // 电台模式下没有排好的歌：下一首本来就来自推荐，顺手就换了
    [Fact]
    public async Task Feedback_EnergeticInRadioModeWithNothingQueued_SkipsNow()
    {
        using var host = await CreateAsync();
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        host.Audio.SetRepeatMode("radio");
        var selection = host.Audio.TrackSelectionVersion;

        host.SendTrackFeedback(MusicFeedbackAction.Energetic);

        Assert.Equal("energetic", host.Recommendation.CurrentMoodBias);
        Assert.NotEqual(selection, host.Audio.TrackSelectionVersion);
        Assert.Equal(
            AppLanguage.T("收到，这就换一首燃一点的。", "Got it — switching to something more energetic now."),
            host.LastDjLine);
    }

    [Fact]
    public async Task Story_WithoutAiConfigured_LeavesTheSetupHintAndDoesNotAskTheDj()
    {
        using var host = await CreateAsync(aiConfigured: false);
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");

        await host.TellSongStoryAsync();

        var message = Assert.Single(host.GetChatMessagesSnapshot());
        Assert.Equal(MessageRole.System, message.Role);
        Assert.False(string.IsNullOrWhiteSpace(message.Content));
        host.DjMock.Verify(
            d => d.GenerateSongStoryAsync(It.IsAny<Track>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(host.SpokenForTest);
    }

    [Fact]
    public async Task Story_IsShownAsADjMessageAndReadOut()
    {
        using var host = await CreateAsync();
        var track = await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        host.DjMock.Setup(d => d.GenerateSongStoryAsync(track, It.IsAny<CancellationToken>())).ReturnsAsync(new SongStory
        {
            Lines = [new() { Text = "这首歌录于 2003 年。" }, new() { Text = "当时他刚出道不久。" }]
        });

        await host.TellSongStoryAsync();

        var message = Assert.Single(host.GetChatMessagesSnapshot());
        Assert.Equal(MessageRole.Assistant, message.Role);
        Assert.Equal("Lumen", message.AuthorName);
        Assert.Equal("lumen", message.AuthorId);
        Assert.Equal("这首歌录于 2003 年。 当时他刚出道不久。", message.Content);
        Assert.Equal([message.Content], host.SpokenForTest);
        Assert.Equal(message.Content, host.LastDjLine);
    }

    // 写故事的这几秒里换了歌：迟到的故事既不进气泡也不念
    [Fact]
    public async Task Story_TrackChangedWhileItWasBeingWritten_IsDropped()
    {
        using var host = await CreateAsync();
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        var gate = new TaskCompletionSource<SongStory>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.DjMock.Setup(d => d.GenerateSongStoryAsync(It.IsAny<Track>(), It.IsAny<CancellationToken>())).Returns(gate.Task);

        var telling = host.TellSongStoryAsync();
        await MakeCurrentAsync(host, "netease:2", "夜曲", "周杰伦");
        gate.SetResult(new SongStory { Lines = [new() { Text = "迟到的故事。" }] });
        await telling;

        Assert.Empty(host.GetChatMessagesSnapshot());
        Assert.Empty(host.SpokenForTest);
    }

    [Fact]
    public async Task Story_NothingCameBack_SaysSoAndReadsNothing()
    {
        using var host = await CreateAsync();
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        host.DjMock.Setup(d => d.GenerateSongStoryAsync(It.IsAny<Track>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SongStory());

        await host.TellSongStoryAsync();

        var message = Assert.Single(host.GetChatMessagesSnapshot());
        Assert.Equal(
            AppLanguage.T(
                "这首的故事暂时没组织好，稍后再试试。",
                "Couldn't piece together a story for this one — try again in a bit."),
            message.Content);
        Assert.Empty(host.SpokenForTest);
    }

    [Fact]
    public async Task Story_NothingPlaying_LeavesTheGuidanceLineAndDoesNotAskTheDj()
    {
        using var host = await CreateAsync();

        await host.TellSongStoryAsync();

        Assert.Single(host.GetChatMessagesSnapshot());
        host.DjMock.Verify(
            d => d.GenerateSongStoryAsync(It.IsAny<Track>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // 这个版本没有音频转写：没有文字简介的单集做不了速读
    [Fact]
    public async Task PodcastDigest_WithoutShownotes_SaysItCannotAndDoesNotAskTheDj()
    {
        using var host = await CreateAsync();

        var (done, message) = await host.DigestPodcastEpisodeAsync(new PodcastEpisode { Title = "第一集", Summary = "" });

        Assert.False(done);
        Assert.Equal(AppLanguage.Get("S_PodcastNoShownotes"), message);
        Assert.Empty(host.GetChatMessagesSnapshot());
        host.DjMock.Verify(
            d => d.GeneratePodcastDigestAsync(It.IsAny<PodcastEpisode>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PodcastDigest_IsShownInChatAndReadOutWithoutWaitingForTheReading()
    {
        using var host = await CreateAsync();
        host.DjMock.Setup(d => d.GeneratePodcastDigestAsync(It.IsAny<PodcastEpisode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DJScript { Text = "一分钟带你看完这期。" });

        var (done, message) = await host.DigestPodcastEpisodeAsync(new PodcastEpisode
        {
            Title = "第一集",
            Summary = "本期聊了专辑的录制。"
        });

        Assert.True(done);
        Assert.Equal(
            AppLanguage.T("速读已生成，DJ 正在念，对话页可以回看。", "Digest ready — the DJ is reading it out. Find it again in Chat."),
            message);
        var shown = Assert.Single(host.GetChatMessagesSnapshot());
        Assert.Equal(MessageRole.Assistant, shown.Role);
        Assert.Equal("Lumen", shown.AuthorName);
        Assert.Equal("一分钟带你看完这期。", shown.Content);
        Assert.Equal(["一分钟带你看完这期。"], host.SpokenForTest);
    }

    [Fact]
    public async Task PodcastDigest_NothingCameBack_SaysItCannot()
    {
        using var host = await CreateAsync();
        host.DjMock.Setup(d => d.GeneratePodcastDigestAsync(It.IsAny<PodcastEpisode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DJScript { Text = "  " });

        var (done, message) = await host.DigestPodcastEpisodeAsync(new PodcastEpisode { Title = "第一集", Summary = "简介" });

        Assert.False(done);
        Assert.Equal(AppLanguage.Get("S_PodcastNoShownotes"), message);
        Assert.Empty(host.GetChatMessagesSnapshot());
    }

    // 把一首歌从「不爱听的歌」里移除：两处一起撤；再点一次如实说没有
    [Fact]
    public async Task RemoveFromDisliked_WithdrawsBothEntriesAndReportsTheSecondTapAsNothingRemoved()
    {
        using var host = await CreateAsync();
        await MakeCurrentAsync(host, "netease:1", "晴天", "周杰伦");
        host.SendTrackFeedback(MusicFeedbackAction.Dislike);

        Assert.True(host.RemoveProfileBlacklist("晴天", "周杰伦"));
        Assert.Empty(host.ListeningProfile.GetSnapshot().DislikeBlacklist);
        Assert.False(host.Recommendation.RemoveDislikeFeedback("晴天", "周杰伦"));

        Assert.False(host.RemoveProfileBlacklist("晴天", "周杰伦"));
    }

    // 当时学习是关着的，长期画像里没有：只要会话里还记着，也如实说移除了
    [Fact]
    public async Task RemoveFromDisliked_WhenOnlyTheSessionStillHasIt_ReportsRemoved()
    {
        using var host = await CreateAsync();
        host.Recommendation.RecordFeedback(new UserMusicFeedback
        {
            TrackId = "netease:9",
            Title = "稻香",
            Artist = "周杰伦",
            Action = MusicFeedbackAction.Dislike
        });
        Assert.Empty(host.ListeningProfile.GetSnapshot().DislikeBlacklist);

        Assert.True(host.RemoveProfileBlacklist("稻香", "周杰伦"));
        Assert.False(host.RemoveProfileBlacklist("稻香", "周杰伦"));
    }

    [Fact]
    public async Task RegenerateProfile_WhenNothingChanges_SaysSo()
    {
        using var host = await CreateAsync();

        var text = await host.RegenerateProfileDigestAsync();

        Assert.Equal(
            AppLanguage.T("归纳未完成——稍后再试或检查 AI 服务", "Summary not updated — try again later or check the AI service"),
            text);
    }

    private sealed class MemoryStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _data = [];

        public Task<string?> GetApiKeyAsync(string service) => Task.FromResult(_data.GetValueOrDefault(service));

        public Task SaveApiKeyAsync(string service, string value)
        {
            _data[service] = value;
            return Task.CompletedTask;
        }

        public void DeleteApiKey(string service) => _data.Remove(service);
    }
}
