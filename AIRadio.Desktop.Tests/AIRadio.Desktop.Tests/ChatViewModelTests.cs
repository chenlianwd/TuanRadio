using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Moq;
using System.Reactive.Linq;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class ChatViewModelTests
{
    private static (ChatViewModel vm, Mock<IDJService> djMock, Mock<IAudioService> audioMock, Mock<IMusicSearchService> searchMock)
        CreateVm(Mock<IListeningProfileService>? profileMock = null, IRecommendationService? recommendation = null)
    {
        var playlist = new List<Track>();
        var djMock = new Mock<IDJService>();
        djMock.SetupGet(x => x.TtsEnabled).Returns(false);
        djMock.SetupGet(x => x.CurrentEmotion).Returns("neutral");

        var audioMock = new Mock<IAudioService>();
        audioMock.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audioMock.Setup(x => x.TtsError).Returns(new Subject<string>());
        audioMock.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(() => playlist.AsReadOnly());
        audioMock.Setup(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()))
            .Callback<IEnumerable<Track>>(tracks => playlist.AddRange(tracks));

        var searchMock = new Mock<IMusicSearchService>();
        var sttMock = new Mock<ISttService>();
        sttMock.Setup(x => x.TranscribeAsync(It.IsAny<string>()))
            .ReturnsAsync("测试语音");

        var vm = new ChatViewModel(djMock.Object, audioMock.Object, searchMock.Object, sttMock.Object,
            recommendation, profileMock?.Object);
        return (vm, djMock, audioMock, searchMock);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TemporaryTasteUsesLocalReplyWithoutLearningOrChangingPlayback(bool configured)
    {
        var profile = new Mock<IListeningProfileService>();
        var station = new RecommendationService(Mock.Of<ILLMService>(), Mock.Of<IMusicSearchService>());
        var (vm, dj, audio, _) = CreateVm(profile, station);
        using var lifetime = vm;
        dj.SetupGet(d => d.IsLlmConfigured).Returns(configured);
        var changed = false;
        vm.StationTasteChanged = () => changed = true;
        vm.InputText = "今天别放这么伤感的";
        await vm.SendMessageCommand.Execute().FirstAsync();
        Assert.True(changed);
        Assert.Contains(StationTaste.Brighter.Hint(), vm.Messages.Last().Content);
        profile.Verify(p => p.RecordListenerChat(It.IsAny<string>()), Times.Never);
        audio.Verify(a => a.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    private static (ChatViewModel vm, Subject<string> ttsErrors) CreateVmWithTtsErrors()
    {
        var playlist = new List<Track>();
        var djMock = new Mock<IDJService>();
        djMock.SetupGet(x => x.TtsEnabled).Returns(false);
        djMock.SetupGet(x => x.CurrentEmotion).Returns("neutral");

        var ttsErrors = new Subject<string>();
        var audioMock = new Mock<IAudioService>();
        audioMock.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audioMock.Setup(x => x.TtsError).Returns(ttsErrors);
        audioMock.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(() => playlist.AsReadOnly());

        var searchMock = new Mock<IMusicSearchService>();
        var sttMock = new Mock<ISttService>();

        var vm = new ChatViewModel(djMock.Object, audioMock.Object, searchMock.Object, sttMock.Object);
        return (vm, ttsErrors);
    }

    [Fact]
    public void AddAssistantMessage_StampsCurrentDjNameAsSender()
    {
        var (vm, djMock, _, _) = CreateVm();
        djMock.SetupGet(x => x.DjName).Returns("Lumen");

        vm.AddAssistantMessage("晚上好，欢迎回到电台。");

        var msg = vm.Messages.Last();
        Assert.Equal(MessageRole.Assistant, msg.Role);
        Assert.Equal("Lumen", msg.AuthorName);
        Assert.Equal("Lumen", msg.SenderName);
    }

    [Fact]
    public void AddMessage_DjNameUnavailable_FallsBackToGenericLabel()
    {
        // DjName 未设置（Moq 宽松 mock 返回 null）时不署名，气泡回退通用标签
        var (vm, _, _, _) = CreateVm();

        vm.AddAssistantMessage("兜底路径消息");

        var msg = vm.Messages.Last();
        Assert.Equal(string.Empty, msg.AuthorName);
        Assert.Equal("AI 主播", msg.SenderName);
    }

    [Fact]
    public void DismissStatusNotice_HidesNoticeAndShowsRecall()
    {
        var (vm, ttsErrors) = CreateVmWithTtsErrors();

        ttsErrors.OnNext("语音播放设备不可用。");
        vm.DismissStatusNoticeCommand.Execute().Subscribe();

        Assert.False(vm.ShowStatusNotice);
        Assert.True(vm.ShowStatusRecall);
        Assert.Equal("语音播放失败", vm.StatusHeadline);
    }

    [Fact]
    public void RestoreStatusNotice_ReopensDismissedNotice()
    {
        var (vm, ttsErrors) = CreateVmWithTtsErrors();

        ttsErrors.OnNext("语音播放设备不可用。");
        vm.DismissStatusNoticeCommand.Execute().Subscribe();
        vm.RestoreStatusNoticeCommand.Execute().Subscribe();

        Assert.True(vm.ShowStatusNotice);
        Assert.False(vm.ShowStatusRecall);
        Assert.Equal("语音播放失败", vm.StatusHeadline);
    }

    [Fact]
    public void TtsPlaying_DoesNotShowWorkingNotice()
    {
        // 过程态（TTS 播报中）不再弹通知：反馈由品牌头徽章辉光与底部状态栏 SPEAKING 承担。
        // 直驱 RefreshStatus：TtsStateChanged 订阅经 ObserveOn(MainThreadScheduler) 派发
        // 在无 dispatcher 的纯 Fact 下不定时
        var (vm, _) = CreateVmWithTtsErrors();

        vm.IsSpeaking = true;
        vm.RefreshStatus();

        Assert.False(vm.ShowStatusNotice);
        Assert.False(vm.ShowStatusRecall);
    }

    [Fact]
    public void NewRoundAfterFailure_OldFailureDoesNotResurface()
    {
        // 失败通知显示后进入新一轮播报：旧失败翻篇，播报结束后不得经首个分支复活
        var (vm, _) = CreateVmWithTtsErrors();

        vm.HasFailure = true;
        vm.RefreshStatus();
        Assert.True(vm.ShowStatusNotice);

        vm.IsSpeaking = true;
        vm.RefreshStatus();
        vm.IsSpeaking = false;
        vm.RefreshStatus();

        Assert.False(vm.ShowStatusNotice);
        Assert.False(vm.ShowStatusRecall);
    }

    [Fact]
    public void ParseResponse_StripsEmotionTags()
    {
        // 旧文本尾标已移除：情绪标签照常剥离，【next】不再是指令、按普通文本保留
        var response = "今天天气真好呢[happy]【next】";
        var parsed = ChatViewModel.ParseDjResponse(response);

        Assert.DoesNotContain("[happy]", parsed.DisplayText);
        Assert.Equal("happy", parsed.Emotion);
        Assert.Null(parsed.Command);
        Assert.Contains("【next】", parsed.DisplayText);
    }

    [Fact]
    public void Track_ToTrack_SetsSourceId()
    {
        var online = new OnlineTrack
        {
            Id = "netease:12345",
            Title = "测试歌曲",
            Artist = "测试歌手",
            Source = "netease"
        };
        var track = online.ToTrack("http://example.com/test.mp3");
        Assert.Equal("netease:12345", track.SourceId);
    }

    [Fact]
    public async Task SendMessage_BareSongTitleWithExactSearchMatch_PlaysSongWithoutDjChat()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        var result = new OnlineTrack
        {
            Id = "netease:ugly",
            Title = "丑八怪",
            Artist = "薛之谦"
        };
        searchMock.Setup(x => x.SearchAsync("丑八怪", 3))
            .ReturnsAsync(new List<OnlineTrack> { result });
        searchMock.Setup(x => x.SearchAsync("丑八怪", 5))
            .ReturnsAsync(new List<OnlineTrack> { result });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:ugly"))
            .ReturnsAsync("http://example.com/ugly.mp3");

        vm.InputText = "丑八怪";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        // 点歌 = 插播单曲：PlayOneShot 直接收到解析后的曲目，不再入主歌单
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "丑八怪" && t.SourceId == "netease:ugly"),
            It.IsAny<string?>()), Times.Once);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_ChatPath_FeedsListenerChatProfileOnceWithRawText()
    {
        // 性格画像喂料：用户消息原文单点入库（消毒截断在服务端），归纳触发由服务内部把关
        var profileMock = new Mock<IListeningProfileService>();
        profileMock.Setup(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        var (vm, djMock, _, _) = CreateVm(profileMock);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的[happy]");

        vm.InputText = "放点轻松的";
        await vm.SendMessageCommand.Execute().FirstAsync();

        profileMock.Verify(x => x.RecordListenerChat("放点轻松的"), Times.Once);
        profileMock.Verify(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), false), Times.Once);
    }

    [Fact]
    public async Task SendMessage_SongRequestShortcut_AlsoFeedsListenerChatProfile()
    {
        // 点歌短路路径同样喂料：「来点周杰伦的歌」是最强的口味/性格信号，
        // 只喂 LLM 聊天分支会让印象系统性偏向非音乐话题
        var profileMock = new Mock<IListeningProfileService>();
        profileMock.Setup(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        var (vm, djMock, audioMock, searchMock) = CreateVm(profileMock);
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack>());
        searchMock.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
            .ReturnsAsync("http://example.com/s.mp3");

        vm.InputText = "放周杰伦的晴天";
        await vm.SendMessageCommand.Execute().FirstAsync();

        profileMock.Verify(x => x.RecordListenerChat("放周杰伦的晴天"), Times.Once);
    }

    [Fact]
    public async Task SendMessage_ArtistSongRequest_SearchesByArtist()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        var unrelatedResult = new OnlineTrack
        {
            Id = "netease:unrelated",
            Title = "李白",
            Artist = "李荣"
        };
        var artistResult = new OnlineTrack
        {
            Id = "netease:li-ronghao",
            Title = "模特",
            Artist = "李荣浩"
        };
        searchMock.Setup(x => x.SearchAsync("李荣浩", 5))
            .ReturnsAsync(new List<OnlineTrack> { unrelatedResult, artistResult });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:li-ronghao"))
            .ReturnsAsync("http://example.com/model.mp3");

        vm.InputText = "播放李荣浩的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync("李荣浩", 5), Times.Once);
        searchMock.Verify(x => x.SearchAsync("李荣浩的歌", 5), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "模特" && t.Artist == "李荣浩"),
            It.IsAny<string?>()), Times.Once);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
        Assert.Contains(vm.Messages, message => message.Content == "好，我来找李荣浩的歌。");
    }

    [Fact]
    public async Task SendMessage_BareSongTitleMatchingArtistName_KeepsTitleMatch()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        var titleResult = new OnlineTrack
        {
            Id = "netease:title-match",
            Title = "王菲",
            Artist = "演唱者"
        };
        var artistResult = new OnlineTrack
        {
            Id = "netease:artist-match",
            Title = "红豆",
            Artist = "王菲"
        };
        searchMock.Setup(x => x.SearchAsync("王菲", 3))
            .ReturnsAsync(new List<OnlineTrack> { titleResult, artistResult });
        searchMock.Setup(x => x.SearchAsync("王菲", 5))
            .ReturnsAsync(new List<OnlineTrack> { titleResult, artistResult });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:title-match"))
            .ReturnsAsync("http://example.com/title-match.mp3");

        vm.InputText = "王菲";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        searchMock.Verify(x => x.GetPlayUrlAsync("netease:title-match"), Times.Once);
        searchMock.Verify(x => x.GetPlayUrlAsync("netease:artist-match"), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "王菲" && t.Artist == "演唱者"),
            It.IsAny<string?>()), Times.Once);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_ShortChatWithoutConfidentSongMatch_UsesDjChat()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        searchMock.Setup(x => x.SearchAsync("好累", 3))
            .ReturnsAsync(new List<OnlineTrack>());
        djMock.Setup(x => x.GenerateChatResponseAsync("好累", It.IsAny<CancellationToken>()))
            .ReturnsAsync("听起来有点累，先缓一缓。");

        vm.InputText = "好累";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync("好累", It.IsAny<CancellationToken>()), Times.Once);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
        audioMock.Verify(x => x.PlayAtIndex(It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_GreetingWithExactSameNamedSong_DoesNotHijackToPlay()
    {
        // 2026-10-27 实测回归："在吗"被裸歌名路径当歌名（乐库恰有《在吗》-空匪，精确命中），
        // 打招呼变成切歌；问候/疑问句式必须落回聊天，且不再吃乐库预检
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        var sameNamed = new OnlineTrack { Id = "netease:zaima", Title = "在吗", Artist = "空匪" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { sameNamed });
        djMock.Setup(x => x.GenerateChatResponseAsync("在吗", It.IsAny<CancellationToken>()))
            .ReturnsAsync("在的，我在。[happy]");

        vm.InputText = "在吗";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync("在吗", It.IsAny<CancellationToken>()), Times.Once);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_ExplicitBookTitle_SkipsChitChatGuards()
    {
        // 书名号逃生门：《晚安》与问候语撞名，裸打会被闲聊守卫拦下；
        // 整段书名号包裹是显式歌名信号，跳过守卫直走秒播预检
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        var track = new OnlineTrack { Id = "netease:wanan", Title = "晚安", Artist = "颜人中" };
        searchMock.Setup(x => x.SearchAsync("晚安", 3))
            .ReturnsAsync(new List<OnlineTrack> { track });
        searchMock.Setup(x => x.SearchAsync("晚安", 5))
            .ReturnsAsync(new List<OnlineTrack> { track });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:wanan"))
            .ReturnsAsync("http://example.com/wanan.mp3");

        vm.InputText = "《晚安》";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "晚安" && t.SourceId == "netease:wanan"),
            It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData("在吗")]
    [InlineData("早")]
    [InlineData("今天的天气咋样啊")]
    [InlineData("今天天气怎么样")]
    [InlineData("晚上好")]
    [InlineData("hi there")]
    [InlineData("晴天吧")]
    public async Task SendMessage_ChitChatPhrasing_GoesToChatWithoutSongPreflight(string input)
    {
        // 问候/疑问/句末语气助词的闲聊句式：不进裸歌名路径（顺带省一次乐库预检请求）；
        // 真歌名裸打（如"丑八怪"）仍走秒播捷径——由既有用例锚定
        var (vm, djMock, _, searchMock) = CreateVm();
        djMock.Setup(x => x.GenerateChatResponseAsync(input, It.IsAny<CancellationToken>()))
            .ReturnsAsync("嗯。[happy]");

        vm.InputText = input;
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync(input, It.IsAny<CancellationToken>()), Times.Once);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_GenericRecommendation_UsesFreshDjRecommendation()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        var recommended = new Track
        {
            Id = "fresh",
            SourceId = "netease:fresh",
            Title = "Fresh Song",
            Artist = "New Artist",
            FilePath = "http://example.com/fresh.mp3"
        };
        djMock.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync(recommended);

        vm.InputText = "再推荐点同类型的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()), Times.Once);
        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.SourceId == "netease:fresh"),
            It.IsAny<string?>()), Times.Once);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_GenericRecommendation_PassesSharedPlaybackHistoryToProgramService()
    {
        var current = new Track { Id = "current", Title = "Yellow", Artist = "Coldplay" };
        var history = new[]
        {
            new Track { Id = "history-1", Title = "Creep", Artist = "Radiohead" },
            new Track { Id = "history-2", Title = "Wonderwall", Artist = "Oasis" }
        };
        var recommended = new Track
        {
            Id = "fresh",
            SourceId = "netease:fresh",
            Title = "Fresh Song",
            Artist = "New Artist",
            FilePath = "http://example.com/fresh.mp3"
        };
        var playlist = new List<Track> { current };
        var audio = new Mock<IAudioService>();
        audio.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audio.Setup(x => x.TtsError).Returns(new Subject<string>());
        audio.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audio.SetupGet(x => x.CurrentTrack).Returns(current);
        audio.Setup(x => x.Playlist).Returns(() => playlist.AsReadOnly());
        audio.Setup(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()))
            .Callback<IEnumerable<Track>>(tracks => playlist.AddRange(tracks));
        var dj = new Mock<IDJService>();
        dj.SetupGet(x => x.TtsEnabled).Returns(false);
        dj.SetupGet(x => x.CurrentEmotion).Returns("neutral");
        var recommendations = new Mock<IRecommendationService>();
        recommendations.SetupGet(x => x.RecentlyPlayed).Returns(history);
        RecommendationRequest? capturedRequest = null;
        recommendations.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Callback<RecommendationRequest>(request => capturedRequest = request)
            .ReturnsAsync(recommended);
        var vm = new ChatViewModel(
            dj.Object,
            audio.Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            recommendationService: recommendations.Object);

        try
        {
            vm.InputText = "再推荐点同类型的歌";
            await vm.SendMessageCommand.Execute().FirstAsync();

            Assert.NotNull(capturedRequest);
            Assert.Equal(history.Select(track => track.Id), capturedRequest!.RecentlyPlayed.Select(track => track.Id));
            var context = Assert.IsType<RecommendationContext>(current.Tag);
            Assert.Equal(history.Select(track => track.Id), context.RecentlyPlayed.Select(track => track.Id));
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task AudioService_Volume_SetAndGet()
    {
        var service = new AudioService();
        try
        {
            service.Volume = 0.5f;
            // 未播放时 Volume getter 直接返回用户音量缓存，可精确回读
            Assert.Equal(0.5, service.Volume, precision: 2);
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void AudioService_TtsStateChanged_PublishesEvents()
    {
        var service = DesktopTestBootstrap.CreateTtsDecoder();
        bool ttsEnded = false;
        using var sub = service.TtsStateChanged.Subscribe(playing => {
            if (!playing) ttsEnded = true;
        });

        try
        {
            service.PlayTtsAudio(Array.Empty<byte>());
            // TTS 空数据经 MediaFoundationReader 失败→结束链路异步完成：事件驱动轮询替代
            // 固定等待，慢机器/无声卡环境不会因 500ms 不够而误报
            var deadline = Environment.TickCount64 + 5000;
            while (!ttsEnded && Environment.TickCount64 < deadline)
                Thread.Sleep(20);
            Assert.True(ttsEnded, "TTS should have ended after playing empty data");
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void SendMessage_EmptyInput_DoesNotAddMessage()
    {
        var (vm, _, _, _) = CreateVm();
        vm.InputText = "";
        vm.SendMessageCommand.Execute().Subscribe();

        Assert.Empty(vm.Messages);
    }

    [Fact]
    public void SendMessage_WhitespaceInput_DoesNotAddMessage()
    {
        var (vm, _, _, _) = CreateVm();
        vm.InputText = "   ";
        vm.SendMessageCommand.Execute().Subscribe();

        Assert.Empty(vm.Messages);
    }

    [Fact]
    public void BeginHoldToTalk_SetsListeningState()
    {
        var (vm, _, _, _) = CreateVm();
        // 注入假录音设备：headless 测试不得打开真实麦克风
        vm.RecordingDeviceFactory = () => new FakeWaveIn();
        try
        {
            Assert.True(vm.BeginHoldToTalk());
            Assert.True(vm.IsListening);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void BeginHoldToTalk_DoesNotStartWhenProcessing()
    {
        var (vm, _, _, _) = CreateVm();
        // Simulate processing state
        vm.IsProcessing = true;
        vm.BeginHoldToTalk();

        Assert.False(vm.IsListening);
    }

    [Fact]
    public void EndHoldToTalk_DoesNotThrowWhenNotListening()
    {
        var (vm, _, _, _) = CreateVm();
        var ex = Record.Exception(() => vm.EndHoldToTalk());
        Assert.Null(ex);
    }

    [Fact]
    public void HasFailure_DefaultsFalse_AndIsReactive()
    {
        var (vm, _, _, _) = CreateVm();
        Assert.False(vm.HasFailure);
        vm.HasFailure = true;
        Assert.True(vm.HasFailure);
    }

    [Fact]
    public void BeginHoldToTalk_WhenBusy_ReturnsFalseWithoutStarting()
    {
        // 按住被拒必须可判定：静默拒绝会让调用方照常进入按压视觉，用户误以为录音已开始
        var (vm, _, _, _) = CreateVm();

        vm.IsProcessing = true;
        Assert.False(vm.BeginHoldToTalk());
        Assert.False(vm.IsListening);

        vm.IsProcessing = false;
        vm.IsRecognizing = true;
        Assert.False(vm.BeginHoldToTalk());
        Assert.False(vm.IsListening);
    }

    [Theory]
    [InlineData("我们聊点别的", false)]          // 弱意图词单独出现：日常聊天，不得劫持为换歌
    [InlineData("有类似的软件吗", false)]
    [InlineData("新歌这个词我不太懂", false)]
    [InlineData("放一首歌", false)]              // 显式播放意图走歌曲解析分支
    [InlineData("来首泪桥", false)]              // "来首+歌名"是明确点歌，不得劫持为盲推
    [InlineData("来一首晴天", false)]
    [InlineData("给我来首伍佰的泪桥", false)]
    [InlineData("来首周杰伦的歌", false)]
    [InlineData("再来首稻香", false)]
    [InlineData("换一首泪桥", false)]
    [InlineData("来首安静的歌", false)]
    [InlineData("来首《泪桥》", false)]
    [InlineData("推荐一首周杰伦的歌", false)]    // 指定歌手/风格/对象的推荐不走无参盲推
    [InlineData("周杰伦的歌推荐一首", false)]    // 实体前置句式同样不得被盲推劫持
    [InlineData("泪桥来一首", false)]
    [InlineData("周杰伦的歌来一首", false)]
    [InlineData("周杰伦还有别的歌吗", false)]
    [InlineData("明天去成都旅游有什么推荐", false)]
    [InlineData("谢谢推荐", false)]
    [InlineData("这是你推荐的歌吗", false)]
    [InlineData("我给你推荐一首歌", false)]      // 反向推荐/陈述回顾/存在性询问不触发盲推
    [InlineData("我有推荐", false)]
    [InlineData("你推荐的歌", false)]
    [InlineData("你推荐了", false)]
    [InlineData("换一首了", false)]
    [InlineData("还有下一首吗", false)]
    [InlineData("有下一首吗", false)]
    [InlineData("推荐点轻音乐", false)]
    [InlineData("推荐一家餐厅", false)]
    [InlineData("类似周杰伦的歌", false)]
    [InlineData("不要推荐", false)]              // 否定句与询问句不触发盲推
    [InlineData("别换一首", false)]
    [InlineData("不要放别的歌", false)]
    [InlineData("为什么推荐", false)]
    [InlineData("下一首是什么", false)]
    [InlineData("这两首是同类型吗", false)]
    [InlineData("推荐一首歌", true)]
    [InlineData("推荐一首歌！？", true)]
    [InlineData("有什么推荐", true)]             // 强意图词单独出现仍视为推荐（既有语义）
    [InlineData("有什么推荐吗？", true)]
    [InlineData("推歌", true)]
    [InlineData("推首歌", true)]
    [InlineData("再推荐点同类型的歌", true)]
    [InlineData("换一首", true)]
    [InlineData("换一首～", true)]
    [InlineData("换一首歌", true)]
    [InlineData("来首", true)]
    [InlineData("来一首", true)]
    [InlineData("来首歌", true)]
    [InlineData("来一首歌", true)]
    [InlineData("再来一首", true)]
    [InlineData("来首新歌", true)]
    [InlineData("来点新歌", true)]
    [InlineData("有没有新歌", true)]
    [InlineData("来首别的歌", true)]
    [InlineData("同类型", true)]
    [InlineData("来点同类型的", true)]
    [InlineData("来点别的歌", true)]             // 弱意图词 + 歌曲名词 → 推荐
    [InlineData("有没有类似的音乐", true)]
    public void IsFreshRecommendationRequest_DoesNotHijackDailyChat(string text, bool expected)
        => Assert.Equal(expected, ChatViewModel.IsFreshRecommendationRequest(text));

    [Fact]
    public async Task SendMessage_LaiShouSpecificSong_WhenLlmConfigured_DispatchesToLlmInsteadOfBlindRecommendation()
    {
        // 回归：输入"来首泪桥"曾被 IsFreshRecommendationRequest 的裸"来首"正则劫持，
        // 丢弃"泪桥"直接走盲推播成无关歌曲。修复后已配 LLM 时正常交由大模型理解并点播《泪桥》。
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("来首泪桥", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀，伍佰的《泪桥》这就安排上[happy]<cmd>{\"action\":\"play\",\"query\":\"伍佰 泪桥\"}</cmd>");

        var track = new OnlineTrack { Id = "kugou:leiqiao", Title = "泪桥", Artist = "伍佰 & China Blue" };
        searchMock.Setup(x => x.SearchAsync("伍佰 泪桥", 5))
            .ReturnsAsync(new List<OnlineTrack> { track });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:leiqiao"))
            .ReturnsAsync("http://example.com/leiqiao.mp3");

        vm.InputText = "来首泪桥";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()), Times.Never);
        djMock.Verify(x => x.GenerateChatResponseAsync("来首泪桥", It.IsAny<CancellationToken>()), Times.Once);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "泪桥" && t.SourceId == "kugou:leiqiao"),
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_LaiShouSpecificSong_WhenLlmNotConfigured_PlaysRequestedSong()
    {
        // 未配 LLM 时，"来首泪桥"走本地点歌快速通道并搜索播放《泪桥》，不再落入泛推荐盲推。
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var track = new OnlineTrack { Id = "kugou:leiqiao", Title = "泪桥", Artist = "伍佰 & China Blue" };
        searchMock.Setup(x => x.SearchAsync("泪桥", 5))
            .ReturnsAsync(new List<OnlineTrack> { track });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:leiqiao"))
            .ReturnsAsync("http://example.com/leiqiao.mp3");

        vm.InputText = "来首泪桥";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync("泪桥", 5), Times.Once);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "泪桥" && t.SourceId == "kugou:leiqiao"),
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfigured_GenericRecommendationDispatchesToLlmAndMergesSingleBubble()
    {
        // 治本验证：已配 LLM 时，“推荐一首歌”不再被前置正则短路抢答，而是先交由大模型生成拟人台词；
        // 收到 recommend_more 后前置拉取曲目并合并为单气泡单 TTS，播完即切歌。
        var ttsState = new Subject<bool>();
        var playlist = new List<Track>();
        var djMock = new Mock<IDJService>();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.SetupGet(x => x.TtsEnabled).Returns(true);
        djMock.SetupGet(x => x.CurrentEmotion).Returns("neutral");
        djMock.Setup(x => x.GenerateChatResponseAsync("推荐一首歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀，这就给你挑一首适合现在听的～[happy]<cmd>{\"action\":\"recommend_more\"}</cmd>");
        djMock.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .ReturnsAsync(new byte[] { 1, 2, 3, 4 });

        var recommended = new Track
        {
            Id = "netease:qingtian",
            SourceId = "netease:qingtian",
            Title = "晴天",
            Artist = "周杰伦",
            FilePath = "http://example.com/qingtian.mp3"
        };
        var recMock = new Mock<IRecommendationService>();
        recMock.SetupGet(x => x.RecentlyPlayed).Returns(Array.Empty<Track>());
        recMock.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .ReturnsAsync(recommended);

        var audioMock = new Mock<IAudioService>();
        audioMock.Setup(x => x.TtsStateChanged).Returns(ttsState);
        audioMock.Setup(x => x.TtsError).Returns(new Subject<string>());
        audioMock.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(() => playlist.AsReadOnly());
        audioMock.Setup(x => x.PlayTtsAudio(It.IsAny<byte[]>()))
            .Callback(() => ttsState.OnNext(true));

        using var vm = new ChatViewModel(
            djMock.Object,
            audioMock.Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            recommendationService: recMock.Object);

        vm.InputText = "推荐一首歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 大模型被真实调用 1 次，且合并为单助手气泡 + 单次 TTS 合成
        djMock.Verify(x => x.GenerateChatResponseAsync("推荐一首歌", It.IsAny<CancellationToken>()), Times.Once);
        djMock.Verify(x => x.GenerateSpeechAsync(It.IsAny<string>()), Times.Once);
        var assistantMessages = vm.Messages.Where(m => m.Role == MessageRole.Assistant).ToList();
        Assert.Single(assistantMessages);
        Assert.Contains("好呀，这就给你挑一首适合现在听的～", assistantMessages[0].Content);
        Assert.Contains("《晴天》 - 周杰伦", assistantMessages[0].Content);
        // TTS 尚未结束前不提前切歌，结束后立刻播放推荐曲
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        ttsState.OnNext(false);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "晴天" && t.SourceId == "netease:qingtian"),
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfigured_RecommendMoreOmitted_HeuristicallySelfHealsInSingleBubble()
    {
        // 大模型答应推歌但漏发 <cmd>：泛推荐自愈补齐 recommend_more，同样单气泡合并曲名并播放。
        var (vm, djMock, audioMock, _) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("再推荐点同类型的歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀，这就再给你挑一首同风格的～[happy]");

        var recommended = new Track
        {
            Id = "netease:rec-heal",
            SourceId = "netease:rec-heal",
            Title = "稻香",
            Artist = "周杰伦",
            FilePath = "http://example.com/daoxiang.mp3"
        };
        djMock.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync(recommended);

        vm.InputText = "再推荐点同类型的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        var assistantMessages = vm.Messages.Where(m => m.Role == MessageRole.Assistant).ToList();
        Assert.Single(assistantMessages);
        Assert.Contains("好呀，这就再给你挑一首同风格的～", assistantMessages[0].Content);
        Assert.Contains("《稻香》 - 周杰伦", assistantMessages[0].Content);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "稻香" && t.SourceId == "netease:rec-heal"),
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfigured_RecommendMoreUnavailable_ShowsSingleHonestMessage()
    {
        // 推荐引擎未找到可播新歌：不播 LLM 空头承诺，仅展示一条诚实提示。
        var (vm, djMock, audioMock, _) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("推荐一首歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀，马上给你放一首！[happy]<cmd>{\"action\":\"recommend_more\"}</cmd>");
        djMock.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync((Track?)null);

        vm.InputText = "推荐一首歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        var assistantMessages = vm.Messages.Where(m => m.Role == MessageRole.Assistant).ToList();
        Assert.Single(assistantMessages);
        Assert.Contains("暂时没找到新的可播放推荐", assistantMessages[0].Content);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenLlmFails_GenericRecommendationFallsBackToProgramServiceWithoutRehittingDjLlm()
    {
        // LLM 故障时，泛推荐走非 LLM 的节目单推荐挽救，且不再二次调用已故障的 DJ LLM 推荐。
        var playlist = new List<Track>();
        var djMock = new Mock<IDJService>();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.SetupGet(x => x.TtsEnabled).Returns(false);
        djMock.SetupGet(x => x.CurrentEmotion).Returns("neutral");
        djMock.Setup(x => x.GenerateChatResponseAsync("推荐一首歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));

        var recommended = new Track
        {
            Id = "local:fallback-1",
            SourceId = "local:fallback-1",
            Title = "夜曲",
            Artist = "周杰伦",
            FilePath = "C:/music/yequ.mp3"
        };
        var recMock = new Mock<IRecommendationService>();
        recMock.SetupGet(x => x.RecentlyPlayed).Returns(Array.Empty<Track>());
        RecommendationRequest? capturedRequest = null;
        recMock.Setup(x => x.GetNextTrackAsync(It.IsAny<RecommendationRequest>()))
            .Callback<RecommendationRequest>(req => capturedRequest = req)
            .ReturnsAsync(recommended);

        var audioMock = new Mock<IAudioService>();
        audioMock.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audioMock.Setup(x => x.TtsError).Returns(new Subject<string>());
        audioMock.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(() => playlist.AsReadOnly());

        using var vm = new ChatViewModel(
            djMock.Object,
            audioMock.Object,
            new Mock<IMusicSearchService>().Object,
            new Mock<ISttService>().Object,
            recommendationService: recMock.Object);

        vm.InputText = "推荐一首歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.NotNull(capturedRequest);
        Assert.True(capturedRequest!.SkipLlm);
        djMock.Verify(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(
            It.Is<Track>(t => t.Title == "夜曲" && t.SourceId == "local:fallback-1"),
            It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData("想听什么风格的呢？")]
    [InlineData("那就听听《晴天》吧[calm]")]
    public async Task SendMessage_WhenLlmConfigured_ClarifyingOrNamedSongReplyWithoutCmd_DoesNotSelfHealRecommendation(string llmReply)
    {
        // 台词是反问澄清或已自行点名曲目时不得补发泛推荐：前者模型在等回答，后者会让气泡点名的歌与实际播出不一致。
        var (vm, djMock, audioMock, _) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("推荐一首歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync(llmReply);

        vm.InputText = "推荐一首歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        Assert.Single(vm.Messages, m => m.Role == MessageRole.Assistant);
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfigured_SingleCharRecommendedTitleStillAppendsTrackLine()
    {
        // 单字歌名（如《好》）撞上台词中的常用字（"好呀，这就给你挑一首！"）时，不得误判为已提及曲名而省略书名号行。
        var (vm, djMock, _, _) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("推荐一首歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀，这就给你挑一首！[happy]<cmd>{\"action\":\"recommend_more\"}</cmd>");
        djMock.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync(new Track
            {
                Id = "netease:hao",
                SourceId = "netease:hao",
                Title = "好",
                Artist = "某歌手",
                FilePath = "http://example.com/hao.mp3"
            });

        vm.InputText = "推荐一首歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        var assistantMessages = vm.Messages.Where(m => m.Role == MessageRole.Assistant).ToList();
        Assert.Single(assistantMessages);
        Assert.Contains("《好》 - 某歌手", assistantMessages[0].Content);
    }

    [Fact]
    public async Task SendMessage_WhenLlmFailsAndProgramRecommendationUnavailable_SurfacesChatFailure()
    {
        // LLM 故障且非 LLM 推荐也无结果时，必须如实暴露 AI 故障通知而非静默吞掉。
        var (vm, djMock, audioMock, _) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("推荐一首歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));

        vm.InputText = "推荐一首歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()), Times.Never);
        Assert.True(vm.HasFailure);
        Assert.Contains(vm.Messages, m => m.Role == MessageRole.Assistant && m.Content.Contains("AI 回复失败"));
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfigured_SongRequestDispatchesToLlmWithoutShortcutHijack()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("想听李荣浩的麻雀", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀，这就为你放李荣浩的《麻雀》[happy]<cmd>{\"action\":\"play\",\"query\":\"李荣浩 麻雀\"}</cmd>");

        var matchTrack = new OnlineTrack { Id = "netease:sparrow", Title = "麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", 5))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sparrow"))
            .ReturnsAsync("http://example.com/sparrow.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 验证：已配 LLM 时，不被本地正则短路拦截，大模型真实被调用 1 次
        djMock.Verify(x => x.GenerateChatResponseAsync("想听李荣浩的麻雀", It.IsAny<CancellationToken>()), Times.Once);
        // 验证：大模型回复内容展示进消息流
        Assert.Contains(vm.Messages, m => m.Content == "好呀，这就为你放李荣浩的《麻雀》");
        // 验证：成功执行播放
        audioMock.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.Title == "麻雀" && t.Artist == "李荣浩"), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfiguredAndCommandOmitted_HeuristicallySelfHealsPlayCommand()
    {
        // 虚假承诺自愈：大模型台词答应放歌但漏带 <cmd> 标签，客户端启发式自愈补充播放指令
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("想听李荣浩的麻雀", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀，这就为你放李荣浩的麻雀[happy]");

        var matchTrack = new OnlineTrack { Id = "netease:sparrow", Title = "麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sparrow"))
            .ReturnsAsync("http://example.com/sparrow.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync("想听李荣浩的麻雀", It.IsAny<CancellationToken>()), Times.Once);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData("不想听 周杰伦的歌")]
    [InlineData("不要听 周杰伦")]
    [InlineData("别再放 周杰伦")]
    [InlineData("不想再听 周杰伦")]
    [InlineData("停止播放 周杰伦")]
    public async Task SendMessage_WhenLlmConfigured_NegativeSentence_DoesNotSelfHealPlayCommand(string input)
    {
        // 否定意图防误触：用户明确表达否定（含"否定词+修饰词+动词"句式——不要听/别再放/
        // 不想再听/停止播放），即使 LLM 回复漏 <cmd>，也不得从否定语境后截取出播放指令
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的，那我们聊点别的吧[calm]");

        vm.InputText = input;
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Theory]
    [InlineData("别放晴天了", "晴天", null, false)]
    [InlineData("放一首晴天", "晴天", null, true)]
    [InlineData("别放晴天了", "稻香", null, true)]          // DJ 顺势换一首别的歌：照常
    [InlineData("别放这首歌了", "晴天", "晴天", false)]      // 「这首」拿正在播的歌名去比
    [InlineData("别放这首歌了", "稻香", "晴天", true)]
    public async Task SendMessage_WhenListenerRefusesPlayback_ModelPlayCommandIsDropped(
        string input, string query, string? currentTitle, bool executed)
    {
        // 否定拦截：听众在拒绝某首歌（"别放晴天了"），模型点的却正是被拒的那一首时不执行，
        // 回复下说明这次没有点播；正向请求与换一首别的歌照常执行
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(input, It.IsAny<CancellationToken>()))
            .ReturnsAsync($"好的，这就安排[happy]<cmd>{{\"action\":\"play\",\"query\":\"{query}\"}}</cmd>");
        if (currentTitle is not null)
            audioMock.SetupGet(x => x.CurrentTrack).Returns(new Track { Title = currentTitle, Artist = "周杰伦" });
        var matchTrack = new OnlineTrack { Id = "netease:sunny", Title = "晴天", Artist = "周杰伦" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sunny"))
            .ReturnsAsync("http://example.com/sunny.mp3");

        vm.InputText = input;
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()),
            executed ? Times.Once() : Times.Never());
        Assert.Equal(executed ? 0 : 1, vm.Messages.Count(m => m.HasSettingNotices));
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfigured_NegativeWordNotAdjacentToVerb_StillPlays()
    {
        // 否定判定不误伤：否定字眼不紧贴动词（"心情不好，想听 X"）时仍为正向请求，
        // 剥修饰词链后以"好"/标点收尾、不得判为否定语境
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的[happy]<cmd>{\"action\":\"play\",\"query\":\"周杰伦 晴天\"}</cmd>");
        var matchTrack = new OnlineTrack { Id = "netease:sunny", Title = "晴天", Artist = "周杰伦" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sunny"))
            .ReturnsAsync("http://example.com/sunny.mp3");

        vm.InputText = "今天心情不好，想听 周杰伦";
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenLlmFails_NegatedGapSentence_DoesNotFallBackToPlay()
    {
        // 降级面否定句式全覆盖："否定词+修饰词+动词"（不要听）在 LLM 故障时同样不得降级播放
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));

        vm.InputText = "不要听 周杰伦";
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenPositiveReplyContainsApology_StillSelfHealsPlayCommand()
    {
        // 拒绝词黑名单不误拦：LLM 正向答应但台词带礼貌用语（"抱歉让你久等，这就安排"）时，
        // 自愈仍须生效——黑名单只收高置信拒绝词，"抱歉"裸词已移除
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("抱歉让你久等啦，这就给你安排[happy]");
        var matchTrack = new OnlineTrack { Id = "netease:sparrow", Title = "麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sparrow"))
            .ReturnsAsync("http://example.com/sparrow.mp3");

        vm.InputText = "播放李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenLlmConfigured_CasualChatWithoutExplicitVerb_DoesNotSelfHeal()
    {
        // 闲聊防误触：无显式点歌动词的文本（bare title 弱命中）不得自愈切歌——
        // 自愈仅认行首锚定 regex 的显式命中，confident 预检旁路已被堵死
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("辛苦啦，深呼吸一下，我陪你聊聊[happy]");

        vm.InputText = "今天好累";
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenLlmRefusesInReply_DoesNotSelfHealPlayCommand()
    {
        // 拒绝语义防误触：LLM 已明确说找不到/抱歉时，不得自愈推翻其判断强制播放
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("抱歉，这首歌暂时找不到呢[apologetic]");

        vm.InputText = "播放李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenLlmFails_BareTitleWithoutConfidentMatch_DoesNotFallBackToPlay()
    {
        // 降级面预检：LLM 故障时 bare title 弱命中必须过 confident 预检。搜索有结果但与
        // 查询不匹配（IsConfidentMusicMatch 不过）即不得降级切歌——若预检被绕过，该结果
        // 会被宽松选曲播出（旧缺陷：降级点曾整体绕过预检）
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));
        var unrelatedTrack = new OnlineTrack { Id = "netease:sunny", Title = "晴天", Artist = "周杰伦" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { unrelatedTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sunny"))
            .ReturnsAsync("http://example.com/sunny.mp3");

        vm.InputText = "不想听周杰伦的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenLlmFails_NegativeSentence_DoesNotFallBackToPlay()
    {
        // 降级面否定排除：带空格否定句在 LLM 故障时同样不得降级播放。注意该文本排除后
        // 落入 bare title 弱命中，会先走 confident 预检搜索（合法行为），故只锚定不切播
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack>());

        vm.InputText = "不想听 周杰伦的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenLlmNotConfigured_ArtistAndTitleSplitsGracefully()
    {
        // 未配置 AI 兜底分支：识别"歌手的歌名"，规整展示为"好，我来找{artist}的《{title}》。"
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var matchTrack = new OnlineTrack { Id = "netease:sparrow", Title = "麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", 3))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", 5))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sparrow"))
            .ReturnsAsync("http://example.com/sparrow.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 验证：绝不包含《李荣浩的麻雀》整句带书名号
        Assert.DoesNotContain(vm.Messages, m => m.Content.Contains("《李荣浩的麻雀》"));
        // 验证：文案规整拆解为歌手 + 《歌名》
        Assert.Contains(vm.Messages, m => m.Content == "好，我来找李荣浩的《麻雀》。");
        audioMock.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.Title == "麻雀" && t.Artist == "李荣浩"), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenLlmNotConfigured_SongTitleContainingDe_KeepsFullTitle()
    {
        // 权威事实校验：夏天的风等歌名本身带"的"字，不误拆成"夏天的《风》"
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var windTrack = new OnlineTrack { Id = "netease:wind", Title = "夏天的风", Artist = "温岚" };
        searchMock.Setup(x => x.SearchAsync("夏天 风", 3))
            .ReturnsAsync(new List<OnlineTrack> { windTrack });
        searchMock.Setup(x => x.SearchAsync("夏天 风", 5))
            .ReturnsAsync(new List<OnlineTrack> { windTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:wind"))
            .ReturnsAsync("http://example.com/wind.mp3");

        vm.InputText = "想听夏天的风";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 验证：不被误切成 夏天的《风》
        Assert.DoesNotContain(vm.Messages, m => m.Content.Contains("夏天的《风》"));
        // 验证：保留完整歌名书名号《夏天的风》
        Assert.Contains(vm.Messages, m => m.Content == "好，我来找《夏天的风》。");
    }

    [Fact]
    public async Task SendMessage_WhenLlmNotConfigured_CombinedTitleMetadata_DoesNotWrapArtistInBookTitle()
    {
        // 部分音源把 "歌手 - 歌名" 整串塞进 Title 而 Artist 留空：空 Artist 曾致
        // Contains("") 恒真误"证实"，把歌手名包进书名号；修复后空门禁拦下误证实、保留本地拆解结果
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var combinedTrack = new OnlineTrack { Id = "netease:combined", Title = "李荣浩 - 麻雀", Artist = "" };
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", 3))
            .ReturnsAsync(new List<OnlineTrack> { combinedTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:combined"))
            .ReturnsAsync("http://example.com/combined.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.Contains(vm.Messages, m => m.Content == "好，我来找李荣浩的《麻雀》。");
    }

    [Fact]
    public async Task SendMessage_WhenLlmNotConfigured_ArtistPrefixedTitle_StripsPrefixInDisplayText()
    {
        // 音源 Artist 正常但 Title 仍带 "歌手 - " 前缀：文案不得输出 "李荣浩的《李荣浩 - 麻雀》" 重复
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var prefixedTrack = new OnlineTrack { Id = "netease:prefixed", Title = "李荣浩 - 麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", 3))
            .ReturnsAsync(new List<OnlineTrack> { prefixedTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:prefixed"))
            .ReturnsAsync("http://example.com/prefixed.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.Contains(vm.Messages, m => m.Content == "好，我来找李荣浩的《麻雀》。");
    }

    [Fact]
    public async Task PlaySongAsync_UnrelatedFallbackCandidates_AreNotCascaded()
    {
        // 级联相关性粗筛：首选灰歌时只顺延与搜索词相关的候选，
        // 无关结果（同搜索返回但不匹配查询）不得被解析播放
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的[happy]<cmd>{\"action\":\"play\",\"query\":\"李荣浩 麻雀\"}</cmd>");

        var vipTrack = new OnlineTrack { Id = "netease:vip-sparrow", Title = "麻雀 (VIP)", Artist = "李荣浩" };
        var unrelatedTrack = new OnlineTrack { Id = "netease:unrelated", Title = "告白气球", Artist = "周杰伦" };
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", 5))
            .ReturnsAsync(new List<OnlineTrack> { vipTrack, unrelatedTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:vip-sparrow"))
            .ReturnsAsync((string?)null);
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:unrelated"))
            .ReturnsAsync("http://example.com/unrelated.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 无关候选不被级联解析，最终如实提示无法播放
        searchMock.Verify(x => x.GetPlayUrlAsync("netease:unrelated"), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_WhenLlmCallFails_FallsBackToLocalSongRequest()
    {
        // 弹性容灾：配置了 LLM 但调用抛出异常，自动降级本地搜歌播放
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));

        var matchTrack = new OnlineTrack { Id = "netease:sparrow", Title = "麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sparrow"))
            .ReturnsAsync("http://example.com/sparrow.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 验证：即使 LLM 报错，依然成功切播
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task PlaySongAsync_WhenFirstTrackFails_CascadesToNextPlayableCandidate()
    {
        // 候选曲目级联重试：第 1 首 VIP/无音源，自动顺延尝试第 2 首
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的[happy]<cmd>{\"action\":\"play\",\"query\":\"李荣浩 麻雀\"}</cmd>");

        var vipTrack = new OnlineTrack { Id = "netease:vip-sparrow", Title = "麻雀 (VIP)", Artist = "李荣浩" };
        var freeTrack = new OnlineTrack { Id = "netease:free-sparrow", Title = "麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", 5))
            .ReturnsAsync(new List<OnlineTrack> { vipTrack, freeTrack });
        // 第 1 首解析返回 null（模拟不可播）
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:vip-sparrow"))
            .ReturnsAsync((string?)null);
        // 第 2 首返回可播 URL
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:free-sparrow"))
            .ReturnsAsync("http://example.com/free.mp3");

        vm.InputText = "想听李荣浩的麻雀";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 验证：成功级联播放第 2 首
        audioMock.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.Title == "麻雀 (VIP)"), It.IsAny<string?>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.Title == "麻雀"), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task SendMessage_WhenInputAlreadyHasBookTitle_PreventsDoubleBookTitle()
    {
        // 标点消毒验证：输入已自带书名号《麻雀》，输出绝不出现双层书名号《《麻雀》》
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var matchTrack = new OnlineTrack { Id = "netease:sparrow", Title = "麻雀", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { matchTrack });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sparrow"))
            .ReturnsAsync("http://example.com/sparrow.mp3");

        vm.InputText = "想听李荣浩的《麻雀》";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.DoesNotContain(vm.Messages, m => m.Content.Contains("《《"));
        Assert.DoesNotContain(vm.Messages, m => m.Content.Contains("》》"));
        Assert.Contains(vm.Messages, m => m.Content == "好，我来找李荣浩的《麻雀》。");
    }

    [Fact]
    public async Task SendMessage_VeryLongInput_RoutesToLlmWithoutMisclassifyingAsBareSong()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("收到啦，辛苦了一整天，先歇口气吧。");

        var longInput = new string('今', 60) + "天加班写代码到深夜有点累，想找人随便聊聊最近的心情和生活琐事，" + new string('呢', 40);
        Assert.True(longInput.Length > 100);

        vm.InputText = longInput;
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync(longInput, It.IsAny<CancellationToken>()), Times.Once);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_MixedChineseEnglishSongRequest_ParsesAndPlays()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var track = new OnlineTrack { Id = "netease:mojito", Title = "Mojito", Artist = "周杰伦" };
        searchMock.Setup(x => x.SearchAsync("周杰伦 Mojito", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { track });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:mojito"))
            .ReturnsAsync("http://example.com/mojito.mp3");

        vm.InputText = "帮我播放 周杰伦 的 Mojito";
        await vm.SendMessageCommand.Execute().FirstAsync();

        searchMock.Verify(x => x.SearchAsync("周杰伦 Mojito", It.IsAny<int>()), Times.AtLeastOnce);
        audioMock.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.Title == "Mojito" && t.Artist == "周杰伦"), It.IsAny<string?>()), Times.Once);
    }

    private sealed class ChatPluginChannel : TuanRadio.Plugins.IMusicChannel
    {
        public int SearchCalls;
        public Task<byte[]> ExchangeAsync(byte[] data, CancellationToken token)
        {
            var r = TuanRadio.Plugins.MusicProtocol.ReadRequest(data);
            var reply = new TuanRadio.Plugins.Reply(r.Version, r.RequestId, r.Generation, r.Operation, TuanRadio.Plugins.Status.Ok);
            return Task.FromResult(TuanRadio.Plugins.MusicProtocol.Encode(r.Operation switch
            {
                TuanRadio.Plugins.Operation.Hello => reply with
                {
                    Provider = "plugin.chatdemo",
                    Capabilities = TuanRadio.Plugins.Capability.Search | TuanRadio.Plugins.Capability.Resolve
                },
                TuanRadio.Plugins.Operation.Search => OnSearch(reply),
                TuanRadio.Plugins.Operation.Resolve => reply with
                {
                    MediaUrl = "https://media.example.invalid/track.mp3",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
                },
                _ => throw new InvalidOperationException()
            }));
        }

        private TuanRadio.Plugins.Reply OnSearch(TuanRadio.Plugins.Reply reply)
        {
            SearchCalls++;
            return reply with { Songs = [new("m1", "Mojito", "周杰伦", "Album", 180000)] };
        }
    }

    private sealed class OkMediaHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendMessage_SongRequest_RespectsPluginDjConsent(bool allowDj)
    {
        var channel = new ChatPluginChannel();
        using var mediaClient = new System.Net.Http.HttpClient(new OkMediaHandler());
        var binding = new AIRadio.Desktop.Services.Music.PluginBinding(
            "plugin.chatdemo", "ChatDemo", new string('A', 64), "org.chatdemo",
            "media.example.invalid", TuanRadio.Plugins.Capability.Search | TuanRadio.Plugins.Capability.Resolve,
            AllowDj: allowDj);
        var plugin = await AIRadio.Desktop.Services.Music.PluginMusicProvider.ConnectAsync(
            binding, binding.Publisher, binding.Package, channel, default);
        var broker = new AIRadio.Desktop.Services.Music.MusicSourceBroker(plugin)
        {
            MediaUriValidator = (_, _, _) => Task.FromResult(true),
            RedirectGuard = new AIRadio.Desktop.Services.Music.PlaybackRedirectGuard(mediaClient)
        };

        var playlist = new List<Track>();
        var djMock = new Mock<IDJService>();
        djMock.SetupGet(x => x.TtsEnabled).Returns(false);
        djMock.SetupGet(x => x.CurrentEmotion).Returns("neutral");
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);

        var audioMock = new Mock<IAudioService>();
        audioMock.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audioMock.Setup(x => x.TtsError).Returns(new Subject<string>());
        audioMock.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(() => playlist.AsReadOnly());
        audioMock.Setup(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()))
            .Callback<IEnumerable<Track>>(tracks => playlist.AddRange(tracks));

        var sttMock = new Mock<ISttService>();
        using var vm = new ChatViewModel(djMock.Object, audioMock.Object, broker, sttMock.Object);

        djMock.Setup(x => x.GenerateChatResponseAsync("今天心情很差", It.IsAny<CancellationToken>()))
            .ReturnsAsync("我在听。");
        vm.InputText = "今天心情很差";
        await vm.SendMessageCommand.Execute().FirstAsync();
        Assert.Equal(0, channel.SearchCalls);

        vm.InputText = "帮我播放 周杰伦 的 Mojito";
        await vm.SendMessageCommand.Execute().FirstAsync();

        if (!allowDj)
        {
            Assert.Equal(0, channel.SearchCalls);
            audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        }
        else
        {
            Assert.True(channel.SearchCalls >= 1);
            audioMock.Verify(x => x.PlayOneShot(
                It.Is<Track>(t => t.Title == "Mojito" && t.SourceId == "plugin.chatdemo:m1"),
                It.IsAny<string?>()), Times.Once);
        }
    }

    [Fact]
    public async Task SendMessage_SpecialCharactersOnly_DoesNotThrowOrTriggerSongSearch()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("收到一段神秘信号，想聊点什么？");

        vm.InputText = "!@#$%^&*()_+[]{}|;:',.<>?/~`";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync("!@#$%^&*()_+[]{}|;:',.<>?/~`", It.IsAny<CancellationToken>()), Times.Once);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        Assert.Contains(vm.Messages, m => m.Role == MessageRole.Assistant && m.Content.Contains("神秘信号"));
    }

    [Theory]
    [InlineData("播放音乐")]
    [InlineData("放首好听的歌曲")]
    [InlineData("再听一遍")]
    public async Task SendMessage_GenericMusicRequest_DoesNotSearchLiteralMusicKeyword(string input)
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("请先在设置中配置 AI 服务");

        vm.InputText = input;
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 泛音乐请求不应把"音乐/好听的歌曲"当歌名或歌手盲搜
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_RecommendationRequest_TriggersFreshRecommendationFlow()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);
        var recommended = new Track
        {
            Id = "netease:rec-1",
            SourceId = "netease:rec-1",
            Title = "晴天",
            Artist = "周杰伦",
            FilePath = "http://example.com/qingtian.mp3"
        };
        djMock.Setup(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()))
            .ReturnsAsync(recommended);

        Assert.True(ChatViewModel.IsFreshRecommendationRequest("推荐一首歌"));

        vm.InputText = "推荐一首歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.RecommendNextTrackAsync(It.IsAny<Track?>()), Times.Once);
        audioMock.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.Title == "晴天"), It.IsAny<string?>()), Times.Once);
        searchMock.Verify(x => x.SearchAsync("一首歌", It.IsAny<int>()), Times.Never);
    }

    [Theory]
    [InlineData("对编排几首 坂井泉水的歌啊", "坂井泉水", 5, true)]
    [InlineData("帮我编排一组坂井泉水的歌", "坂井泉水", 5, true)]
    [InlineData("编排坂井泉水的歌", "坂井泉水", 5, true)]
    [InlineData("连播坂井泉水", "坂井泉水", 5, false)]
    [InlineData("给我排5首周杰伦的歌", "周杰伦", 5, true)]
    [InlineData("排12首周杰伦的歌", "周杰伦", 10, true)]
    [InlineData("来三首毛不易的歌", "毛不易", 3, true)]
    [InlineData("来个坂井泉水专场", "坂井泉水", 5, false)]
    [InlineData("放一组深夜爵士", "深夜爵士", 5, false)]
    [InlineData("queue 4 songs by ZARD", "ZARD", 4, true)]
    [InlineData("queue 15 songs by ZARD", "ZARD", 10, true)]
    public void TryParseSetRequest_MatchesMultiTrackCuratePhrasings(
        string input,
        string expectedQuery,
        int expectedCount,
        bool expectedArtist)
    {
        var ok = ChatViewModel.TryParseSetRequest(input, out var setCmd, out var isArtist);

        Assert.True(ok);
        Assert.Equal(expectedQuery, setCmd.Query);
        Assert.Equal(expectedCount, setCmd.Count);
        Assert.Equal(expectedArtist, isArtist);
    }

    [Theory]
    [InlineData("播放李荣浩的歌")]
    [InlineData("播放周杰伦的晴天")]
    [InlineData("放点轻松的")]
    [InlineData("帮我推荐几首歌")]
    [InlineData("编排几首歌")]
    [InlineData("不要编排坂井泉水的歌")]
    [InlineData("坂井泉水有几首歌？")]
    [InlineData("排几首什么歌")]
    [InlineData("帮我安排一些学习计划")]
    [InlineData("帮我编排一下今天的行程")]
    [InlineData("帮我挑一组好看的配色")]
    [InlineData("给我来一组笑话")]
    [InlineData("给我整理一批工作资料")]
    [InlineData("make a set of slides")]
    public void TryParseSetRequest_DoesNotHijackSingleSongGenericOrNegatedRequests(string input)
    {
        var ok = ChatViewModel.TryParseSetRequest(input, out _, out _);
        Assert.False(ok);
    }

    [Fact]
    public async Task SendMessage_LlmPlaySetWithExplicitQueries_StartsPlaybackContextAndPostsQueueNotice()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("帮我编排一组坂井泉水的歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                好嘞，我这就给你排一组坂井泉水的经典歌！[happy]
                <cmd>{"action":"play_set","title":"坂井泉水专场","query":"坂井泉水","queries":["ZARD 負けないで","ZARD 揺れる想い","ZARD マイ フレンド"],"count":3}</cmd>
                """);

        var t1 = new OnlineTrack { Id = "kugou:z1", Title = "負けないで", Artist = "ZARD" };
        var t2 = new OnlineTrack { Id = "kugou:z2", Title = "揺れる想い", Artist = "ZARD" };
        var t3 = new OnlineTrack { Id = "kugou:z3", Title = "マイ フレンド", Artist = "ZARD" };
        searchMock.Setup(x => x.SearchAsync("ZARD 負けないで", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { t1 });
        searchMock.Setup(x => x.SearchAsync("ZARD 揺れる想い", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { t2 });
        searchMock.Setup(x => x.SearchAsync("ZARD マイ フレンド", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { t3 });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:z1")).ReturnsAsync("http://example.com/z1.mp3");

        List<Track>? startedTracks = null;
        string? startedContextName = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, name) =>
            {
                startedTracks = tracks.ToList();
                startedContextName = name;
            });

        vm.InputText = "帮我编排一组坂井泉水的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.NotNull(startedTracks);
        Assert.Equal(3, startedTracks!.Count);
        Assert.Equal("坂井泉水专场", startedContextName);
        Assert.Equal(new[] { "負けないで", "揺れる想い", "マイ フレンド" }, startedTracks.Select(t => t.Title).ToArray());
        // 首曲前置解析直播，其余曲目空 FilePath 由 AudioService 推进时懒解析新鲜链接
        Assert.Equal("http://example.com/z1.mp3", startedTracks[0].FilePath);
        Assert.Equal(string.Empty, startedTracks[1].FilePath);
        Assert.Equal(string.Empty, startedTracks[2].FilePath);
        // 显式 queries 已满足目标首数时不得多打一次兜底词搜索
        searchMock.Verify(x => x.SearchAsync("坂井泉水", It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        audioMock.Verify(x => x.AddTracks(It.IsAny<IEnumerable<Track>>()), Times.Never);
        Assert.Contains(vm.Messages, m => m.Role == MessageRole.System &&
            m.Content.Contains("負けないで") && m.Content.Contains("揺れる想い") && m.Content.Contains("マイ フレンド"));
    }

    [Theory]
    [InlineData("artist", DjSetFallbackKind.Artist)]
    [InlineData("theme", DjSetFallbackKind.Theme)]
    [InlineData("query", DjSetFallbackKind.Unspecified)]
    public void ParseDjResponse_PlaySetPreservesFallbackKindInCommandQueue(string field, DjSetFallbackKind kind)
    {
        var response = ChatViewModel.ParseDjResponse(
            $$"""<cmd>{"action":"play_set","{{field}}":"回填词","queries":[{"title":"爱我的人"},{"artist":"李荣浩","title":"麻雀"}],"count":3}</cmd>""");

        Assert.True(ChatViewModel.TryParsePlaySetCommand(response.Command, out var command));
        Assert.Equal("回填词", command.Query);
        Assert.Equal(kind, command.FallbackKind);
        Assert.Equal(new DjSetItemDetails(null, "爱我的人"), command.ItemDetails!["爱我的人"]);
        Assert.Equal(new DjSetItemDetails("李荣浩", "麻雀"), command.ItemDetails["李荣浩 麻雀"]);
    }

    [Theory]
    [InlineData(true, true, "canonical", "坂井泉水", "負けないで")]
    [InlineData(false, true, "canonical,alias", "ZARD", "負けないで")]
    [InlineData(false, false, "canonical,alias,next", "ZARD", "揺れる想い")]
    public async Task SendMessage_PlaySet_TriesFirstSongAliasBeforeTheNextSong(
        bool canonicalPlayable, bool aliasPlayable, string expectedAttempts, string expectedArtist, string expectedTitle)
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("好，就来两首", It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                <cmd>{"action":"play_set","query":"ZARD","artist":"ZARD","queries":[{"artist":"坂井泉水","title":"負けないで"},{"artist":"ZARD","title":"揺れる想い"}],"count":2}</cmd>
                """);

        var canonical = new OnlineTrack { Id = "canonical", Title = "負けないで", Artist = "坂井泉水" };
        var alias = new OnlineTrack { Id = "alias", Title = "負けないで", Artist = "ZARD" };
        var wrongArtist = new OnlineTrack { Id = "wrong", Title = "負けないで", Artist = "其他歌手" };
        var next = new OnlineTrack { Id = "next", Title = "揺れる想い", Artist = "ZARD" };
        searchMock.Setup(x => x.SearchAsync("坂井泉水 負けないで", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { wrongArtist, alias, canonical });
        searchMock.Setup(x => x.SearchAsync("ZARD 揺れる想い", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { next });

        var attempts = new List<string>();
        searchMock.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>())).Returns((string id) =>
        {
            attempts.Add(id);
            var playable = id switch
            {
                "canonical" => canonicalPlayable,
                "alias" => aliasPlayable,
                _ => true,
            };
            return Task.FromResult<string?>(playable ? $"https://example.com/{id}.mp3" : null);
        });

        Track? firstPlayed = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => firstPlayed = tracks.First());
        audioMock.Setup(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()))
            .Callback<Track, string?>((track, _) => firstPlayed = track);

        vm.InputText = "好，就来两首";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.Equal(expectedAttempts.Split(','), attempts);
        Assert.NotNull(firstPlayed);
        Assert.Equal(expectedArtist, firstPlayed.Artist);
        Assert.Equal(expectedTitle, firstPlayed.Title);
    }

    [Fact]
    public async Task SendMessage_PlaySet_SameQueryAndArtistRestrictsFallbackToTheArtist()
    {
        var started = await SendLlmPlaySetAsync("来三首李荣浩的歌",
            """<cmd>{"action":"play_set","query":"李荣浩","artist":"李荣浩","count":3}</cmd>""",
            ("李荣浩", [new OnlineTrack { Id = "w", Title = "好运来", Artist = "祖海" },
                new OnlineTrack { Id = "s", Title = "麻雀", Artist = "李荣浩" }]));

        Assert.Equal(new[] { "麻雀" }, started.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task SendMessage_PlaySet_GenericQueryFollowsListenerAskedArtist()
    {
        var started = await SendLlmPlaySetAsync("来三首李荣浩的歌",
            """<cmd>{"action":"play_set","query":"李荣浩","count":3}</cmd>""",
            ("李荣浩", [new OnlineTrack { Id = "w", Title = "好运来", Artist = "祖海" },
                new OnlineTrack { Id = "s", Title = "麻雀", Artist = "李荣浩" }]));

        Assert.Equal(new[] { "麻雀" }, started.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task SendMessage_PlaySet_SpaceSeparatedItemIsNotTakenBySameTitleBand()
    {
        var started = await SendLlmPlaySetAsync("来一首",
            """<cmd>{"action":"play_set","queries":["李荣浩 麻雀"],"count":1}</cmd>""",
            ("李荣浩 麻雀", [new OnlineTrack { Id = "b", Title = "麻雀", Artist = "麻雀乐队" },
                new OnlineTrack { Id = "m", Title = "麻雀", Artist = "李荣浩" }]));

        var played = Assert.Single(started);
        Assert.Equal(("麻雀", "李荣浩"), (played.Title, played.Artist));
    }

    [Fact]
    public async Task SendMessage_PlaySet_SameQueryAndThemeKeepsSourceOrder()
    {
        var started = await SendLlmPlaySetAsync("来两首摇滚",
            """<cmd>{"action":"play_set","query":"摇滚","theme":"摇滚","count":2}</cmd>""",
            ("摇滚", [new OnlineTrack { Id = "a", Title = "梦回唐朝", Artist = "唐朝" },
                new OnlineTrack { Id = "b", Title = "假想", Artist = "摇滚乐队" }]));

        Assert.Equal(new[] { "梦回唐朝", "假想" }, started.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task SendMessage_PlaySet_StructuredTitleIsMatchedAsAWhole()
    {
        var started = await SendLlmPlaySetAsync("来两首",
            """<cmd>{"action":"play_set","queries":[{"title":"爱我的人"},{"title":"稻香"}],"count":2}</cmd>""",
            ("爱我的人", [new OnlineTrack { Id = "d", Title = "人", Artist = "爱我乐队" },
                new OnlineTrack { Id = "r", Title = "爱我的人", Artist = "裘海正" }]),
            ("稻香", [new OnlineTrack { Id = "n", Title = "稻香", Artist = "周杰伦" }]));

        Assert.Equal(new[] { "爱我的人", "稻香" }, started.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task SendMessage_PlaySet_StructuredArtistAndTitleAreBothChecked()
    {
        var started = await SendLlmPlaySetAsync("来两首",
            """<cmd>{"action":"play_set","queries":[{"artist":"李荣浩","title":"麻雀"},{"artist":"周杰伦","title":"稻香"}],"count":2}</cmd>""",
            ("李荣浩 麻雀", [new OnlineTrack { Id = "b", Title = "麻雀", Artist = "麻雀乐队" },
                new OnlineTrack { Id = "o", Title = "不将就", Artist = "李荣浩" },
                new OnlineTrack { Id = "m", Title = "麻雀", Artist = "李荣浩" }]),
            ("周杰伦 稻香", [new OnlineTrack { Id = "n", Title = "稻香", Artist = "周杰伦" }]));

        Assert.Equal(
            new[] { ("麻雀", "李荣浩"), ("稻香", "周杰伦") },
            started.Select(t => (t.Title, t.Artist)).ToArray());
    }

    [Fact]
    public async Task SendMessage_PlaySet_BareTitleStaysWithTheSetArtist()
    {
        var started = await SendLlmPlaySetAsync("来两首李荣浩的歌",
            """<cmd>{"action":"play_set","query":"李荣浩","queries":["麻雀","不将就"],"count":2}</cmd>""",
            ("麻雀", [new OnlineTrack { Id = "b", Title = "麻雀", Artist = "麻雀乐队" },
                new OnlineTrack { Id = "live", Title = "麻雀 (Live)", Artist = "李荣浩" }]),
            ("不将就", [new OnlineTrack { Id = "o", Title = "不将就", Artist = "李荣浩" }]));

        Assert.Equal(
            new[] { ("麻雀 (Live)", "李荣浩"), ("不将就", "李荣浩") },
            started.Select(t => (t.Title, t.Artist)).ToArray());
    }

    [Fact]
    public async Task SendMessage_PlaySet_StructuredItemAcceptsArtistAndTitleInOneTitle()
    {
        var started = await SendLlmPlaySetAsync("来两首",
            """<cmd>{"action":"play_set","queries":[{"artist":"李荣浩","title":"麻雀"},{"artist":"周杰伦","title":"稻香"}],"count":2}</cmd>""",
            ("李荣浩 麻雀", [new OnlineTrack { Id = "c", Title = "李荣浩 - 麻雀", Artist = string.Empty }]),
            ("周杰伦 稻香", [new OnlineTrack { Id = "n", Title = "稻香", Artist = "周杰伦" }]));

        Assert.Equal(new[] { "李荣浩 - 麻雀", "稻香" }, started.Select(t => t.Title).ToArray());
    }

    // 让 DJ 回一条点播指令，按给定结果搜歌，返回最终起播的曲目（多曲走播放上下文，单曲走插播）
    private static async Task<List<Track>> SendLlmPlaySetAsync(
        string input,
        string reply,
        params (string Query, OnlineTrack[] Results)[] searches)
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        try
        {
            djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
            djMock.Setup(x => x.GenerateChatResponseAsync(input, It.IsAny<CancellationToken>())).ReturnsAsync(reply);
            foreach (var (query, results) in searches)
                searchMock.Setup(x => x.SearchAsync(query, It.IsAny<int>())).ReturnsAsync(results.ToList());
            searchMock.Setup(x => x.GetPlayUrlAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => $"https://example.com/{id}.mp3");

            var started = new List<Track>();
            audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
                .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => started.AddRange(tracks));
            audioMock.Setup(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()))
                .Callback<Track, string?>((track, _) => started.Add(track));

            vm.InputText = input;
            await vm.SendMessageCommand.Execute().FirstAsync();
            return started;
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task SendMessage_LlmPlaySet_DropsItemsWhoseSearchResultsAreByOtherArtists()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("推荐李荣浩的歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                好的！[happy]
                <cmd>{"action":"play_set","title":"李荣浩经典集","query":"李荣浩","queries":["李荣浩 - 麻雀","李荣浩 - 好运来","李荣浩 - 不将就"],"count":3}</cmd>
                """);

        var t1 = new OnlineTrack { Id = "kugou:l1", Title = "麻雀", Artist = "李荣浩" };
        var wrong = new OnlineTrack { Id = "kugou:w1", Title = "好运来", Artist = "祖海" };
        var t3 = new OnlineTrack { Id = "kugou:l3", Title = "不将就", Artist = "李荣浩" };
        var t4 = new OnlineTrack { Id = "kugou:l4", Title = "慢慢喜欢你", Artist = "李荣浩" };
        searchMock.Setup(x => x.SearchAsync("李荣浩 麻雀", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { t1 });
        searchMock.Setup(x => x.SearchAsync("李荣浩 好运来", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { wrong });
        searchMock.Setup(x => x.SearchAsync("李荣浩 不将就", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { t3 });
        // 兜底回填的结果里混着别的歌手：同样不得入列
        searchMock.Setup(x => x.SearchAsync("李荣浩", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { wrong, t4 });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:l1")).ReturnsAsync("http://example.com/l1.mp3");

        List<Track>? started = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => started = tracks.ToList());

        vm.InputText = "推荐李荣浩的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.NotNull(started);
        Assert.DoesNotContain(started!, t => t.Artist == "祖海");
        Assert.Equal(new[] { "麻雀", "不将就", "慢慢喜欢你" }, started!.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task SendMessage_LlmPlaySet_KeepsMultiWordTitleOnlyItemWithoutArtist()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("来一组英文歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                好的！[happy]
                <cmd>{"action":"play_set","title":"英文歌","queries":["Shape of You","Love Story"],"count":2}</cmd>
                """);

        var t1 = new OnlineTrack { Id = "kugou:e1", Title = "Shape of You", Artist = "Ed Sheeran" };
        var t2 = new OnlineTrack { Id = "kugou:e2", Title = "Love Story", Artist = "Taylor Swift" };
        searchMock.Setup(x => x.SearchAsync("Shape of You", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { t1 });
        searchMock.Setup(x => x.SearchAsync("Love Story", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { t2 });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:e1")).ReturnsAsync("http://example.com/e1.mp3");

        List<Track>? started = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => started = tracks.ToList());

        vm.InputText = "来一组英文歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.NotNull(started);
        Assert.Equal(new[] { "Shape of You", "Love Story" }, started!.Select(t => t.Title).ToArray());
    }

    [Fact]
    public async Task SendMessage_UserRequestsSet_WhenLlmEmitsSinglePlay_UpgradesToPlaySetAndDeduplicates()
    {
        // 复现用户实测场景：明确要求"对编排几首 坂井泉水的歌啊"，即使模型仍只吐单曲 play 指令，
        // 客户端自动升级为 play_set：保留模型首曲并按主题补齐整组，跳过伴奏与重复 Live 版本
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("对编排几首 坂井泉水的歌啊", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好嘞，我这就给你排一组坂井泉水的歌！[happy]<cmd>{\"action\":\"play\",\"query\":\"坂井泉水 負けないで\"}</cmd>");

        var z1 = new OnlineTrack { Id = "kugou:z1", Title = "負けないで", Artist = "ZARD" };
        var z1Live = new OnlineTrack { Id = "kugou:z1-live", Title = "負けないで (Live)", Artist = "ZARD" };
        var z2Inst = new OnlineTrack { Id = "kugou:z2-inst", Title = "揺れる想い (伴奏)", Artist = "ZARD" };
        var z2 = new OnlineTrack { Id = "kugou:z2", Title = "揺れる想い", Artist = "ZARD" };
        var z3 = new OnlineTrack { Id = "kugou:z3", Title = "運命のルーレット廻して", Artist = "ZARD" };
        var z4 = new OnlineTrack { Id = "kugou:z4", Title = "マイ フレンド", Artist = "ZARD" };
        var z5 = new OnlineTrack { Id = "kugou:z5", Title = "心を開いて", Artist = "ZARD" };

        searchMock.Setup(x => x.SearchAsync("坂井泉水 負けないで", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { z1 });
        searchMock.Setup(x => x.SearchAsync("坂井泉水", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { z1, z1Live, z2Inst, z2, z3, z4, z5 });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:z1")).ReturnsAsync("http://example.com/z1.mp3");

        List<Track>? startedTracks = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => startedTracks = tracks.ToList());

        vm.InputText = "对编排几首 坂井泉水的歌啊";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.NotNull(startedTracks);
        Assert.Equal(5, startedTracks!.Count);
        Assert.Equal(
            new[] { "負けないで", "揺れる想い", "運命のルーレット廻して", "マイ フレンド", "心を開いて" },
            startedTracks.Select(t => t.Title).ToArray());
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_UserRequestsSet_WhenLlmOmitsCommand_HeuristicallyPatchesPlaySet()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("帮我编排几首坂井泉水的歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("好嘞，这就给你排一组坂井泉水的歌！[happy]");

        searchMock.Setup(x => x.SearchAsync("坂井泉水", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack>
            {
                new() { Id = "kugou:z1", Title = "負けないで", Artist = "ZARD" },
                new() { Id = "kugou:z2", Title = "揺れる想い", Artist = "ZARD" },
                new() { Id = "kugou:z3", Title = "マイ フレンド", Artist = "ZARD" }
            });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:z1")).ReturnsAsync("http://example.com/z1.mp3");

        List<Track>? startedTracks = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => startedTracks = tracks.ToList());

        vm.InputText = "帮我编排几首坂井泉水的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.NotNull(startedTracks);
        Assert.Equal(3, startedTracks!.Count);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_PlaySet_WhenOpeningTrackUnplayable_CascadesToNextAndExcludesFailed()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("排3首ZARD的歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("安排好了！[happy]<cmd>{\"action\":\"play_set\",\"query\":\"ZARD\",\"count\":3}</cmd>");

        searchMock.Setup(x => x.SearchAsync("ZARD", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack>
            {
                new() { Id = "kugou:vip", Title = "VIP曲", Artist = "ZARD" },
                new() { Id = "kugou:ok1", Title = "負けないで", Artist = "ZARD" },
                new() { Id = "kugou:ok2", Title = "揺れる想い", Artist = "ZARD" },
                new() { Id = "kugou:ok3", Title = "心を開いて", Artist = "ZARD" }
            });
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:vip")).ReturnsAsync((string?)null);
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:ok1")).ReturnsAsync("http://example.com/ok1.mp3");

        List<Track>? startedTracks = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => startedTracks = tracks.ToList());

        vm.InputText = "排3首ZARD的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.NotNull(startedTracks);
        Assert.Equal(new[] { "負けないで", "揺れる想い", "心を開いて" }, startedTracks!.Select(t => t.Title).ToArray());
        Assert.DoesNotContain(startedTracks, t => t.SourceId == "kugou:vip");
        Assert.Equal("http://example.com/ok1.mp3", startedTracks[0].FilePath);
    }

    [Fact]
    public async Task SendMessage_UserRequestsSet_WhenLlmNotConfigured_QueuesSetLocally()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(false);
        searchMock.Setup(x => x.SearchAsync("周杰伦", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack>
            {
                new() { Id = "netease:j1", Title = "晴天", Artist = "周杰伦" },
                new() { Id = "netease:j2", Title = "稻香", Artist = "周杰伦" },
                new() { Id = "netease:j3", Title = "七里香", Artist = "周杰伦" }
            });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:j1")).ReturnsAsync("http://example.com/j1.mp3");

        List<Track>? startedTracks = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => startedTracks = tracks.ToList());

        vm.InputText = "排3首周杰伦的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.NotNull(startedTracks);
        Assert.Equal(3, startedTracks!.Count);
        Assert.Equal(new[] { "晴天", "稻香", "七里香" }, startedTracks.Select(t => t.Title).ToArray());
    }

    [Theory]
    [InlineData(false)]   // 没配大模型：按本地规则直接点
    [InlineData(true)]    // 配了但调用失败：本地规则接一手
    public async Task SendMessage_ChainedRequests_PlaysThemInTheOrderSaid(bool llmConfigured)
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(llmConfigured);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));
        var sunny = new OnlineTrack { Id = "netease:sunny", Title = "晴天", Artist = "周杰伦" };
        var nocturne = new OnlineTrack { Id = "netease:nocturne", Title = "夜曲", Artist = "周杰伦" };
        searchMock.Setup(x => x.SearchAsync("晴天", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { sunny });
        searchMock.Setup(x => x.SearchAsync("夜曲", It.IsAny<int>())).ReturnsAsync(new List<OnlineTrack> { nocturne });
        searchMock.Setup(x => x.GetPlayUrlAsync("netease:sunny")).ReturnsAsync("http://example.com/sunny.mp3");

        List<Track>? startedTracks = null;
        audioMock.Setup(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), 0, false, It.IsAny<string?>()))
            .Callback<IEnumerable<Track>, int, bool, string?>((tracks, _, _, _) => startedTracks = tracks.ToList());

        vm.InputText = "放一首晴天，再来一首夜曲";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 没配大模型时不问模型；配了的那次要等调用失败才改走本地规则
        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(llmConfigured ? 1 : 0));
        Assert.NotNull(startedTracks);
        Assert.Equal(new[] { "晴天", "夜曲" }, startedTracks!.Select(t => t.Title).ToArray());
        // 逐首都找到了，不再拿别的关键词回填
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Exactly(2));
        Assert.Contains(vm.Messages, message => message.Content == "好，我来给你编排一组「晴天、夜曲」（2 首）。");
    }

    [Fact]
    public void TryParseSetRequest_SeveralArtists_PassesEachArtistAsAnItemQuery()
    {
        Assert.True(ChatViewModel.TryParseSetRequest("来几首周杰伦和林俊杰的歌", out var setCmd, out var isArtist));

        Assert.True(isArtist);
        Assert.Equal("周杰伦和林俊杰", setCmd.Query);
        Assert.Equal(new[] { "周杰伦", "林俊杰", "周杰伦", "林俊杰", "周杰伦" }, setCmd.Queries);

        // 进出指令队列以后：同一位只搜一次，不够的按整组的歌手回填
        Assert.True(ChatViewModel.TryParsePlaySetCommand(ChatViewModel.EncodePlaySetCommand(setCmd), out var parsed));
        Assert.Equal(new[] { "周杰伦", "林俊杰" }, parsed.Queries);
        Assert.Equal(5, parsed.Count);
    }

    [Theory]
    [InlineData(false)]   // 没配大模型：几句常用的设置口令照样能改，不用先去配置
    [InlineData(true)]    // 配了但调用失败：本地口令接一手
    public async Task SendMessage_PlainSettingCommand_WithoutAWorkingModel_ChangesTheSettingWithAReceipt(bool llmConfigured)
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(llmConfigured);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("fail");
        djMock.SetupGet(x => x.LastChatFailure).Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));
        var group = new ChatSettingActionGroup(
            [new ChatSettingActionItem("volume", DjSettingRiskTier.Low, () => "音量", value => $"{value}%", 50, 30, wasApplied: true)],
            ChatSettingGroupState.Applied);
        IReadOnlyList<DjSettingChangeRequest>? seen = null;
        var controller = new Mock<IDjSettingController>();
        controller.Setup(x => x.ProcessRequestsAsync(It.IsAny<IReadOnlyList<DjSettingChangeRequest>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DjSettingChangeRequest>, CancellationToken>((requests, _) => seen = requests)
            .ReturnsAsync(new DjSettingExecutionOutcome(group, null, []));
        vm.SettingController = controller.Object;

        vm.InputText = "音量调到30，定时30分钟";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 规则在核心库，这里只看接进去的是不是认出来的两项，以及回执有没有挂到那句回复下面
        Assert.NotNull(seen);
        Assert.Equal(new[] { "volume", "sleep_timer" }, seen!.Select(request => request.Key));
        Assert.Equal(new[] { 30, 30 }, seen.Select(request => request.RawValue.GetInt32()));
        Assert.Same(group, vm.Messages.Last().AppliedSettings);
        Assert.Equal("好，已经调好了。", vm.Messages.Last().Content);
        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_PlainSettingCommand_RelativeVolumeStartsFromTheCurrentVolume()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        audioMock.SetupGet(x => x.Volume).Returns(0.4f);
        IReadOnlyList<DjSettingChangeRequest>? seen = null;
        var controller = new Mock<IDjSettingController>();
        controller.Setup(x => x.ProcessRequestsAsync(It.IsAny<IReadOnlyList<DjSettingChangeRequest>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DjSettingChangeRequest>, CancellationToken>((requests, _) => seen = requests)
            .ReturnsAsync(DjSettingExecutionOutcome.Empty);
        vm.SettingController = controller.Object;

        vm.InputText = "声音大一点";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // 现在是 40%，「大一点」加 15
        Assert.Equal(55, Assert.Single(seen!).RawValue.GetInt32());
    }

    [Fact]
    public async Task SendMessage_PlainSettingCommand_ThatChangesNothing_SaysSoWithoutAReceipt()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        var controller = new Mock<IDjSettingController>();
        controller.Setup(x => x.ProcessRequestsAsync(It.IsAny<IReadOnlyList<DjSettingChangeRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DjSettingExecutionOutcome.Empty);
        vm.SettingController = controller.Object;

        vm.InputText = "音量调到30";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.Null(vm.Messages.Last().AppliedSettings);
        Assert.Equal("现在本来就是这样的。", vm.Messages.Last().Content);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    // 不是在改设置的话不碰：没配大模型时照旧提示去开启
    [Fact]
    public async Task SendMessage_WithoutAModel_AQuestionDoesNotTouchSettings()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("请先在设置中配置 AI 服务");
        var controller = new Mock<IDjSettingController>();
        vm.SettingController = controller.Object;

        vm.InputText = "能不能单曲循环";
        await vm.SendMessageCommand.Execute().FirstAsync();

        controller.Verify(x => x.ProcessRequestsAsync(It.IsAny<IReadOnlyList<DjSettingChangeRequest>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(vm.Messages, message => message.Content == "AI 功能还没开启，可以免费启用。");
    }

    // 配了大模型也一样：整句正好是口令的直接落实，不去问模型——免费向导默认的轻量模型
    // 常口头答应「已设置」却漏发设置块
    [Fact]
    public async Task SendMessage_WithAModel_APlainSettingCommandIsHandledWithoutAskingTheModel()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的，已经为您设置为单曲循环播放。[happy]");
        var group = new ChatSettingActionGroup(
            [new ChatSettingActionItem("repeat_mode", DjSettingRiskTier.Low, () => "循环模式", value => $"{value}", "radio", "single", wasApplied: true)],
            ChatSettingGroupState.Applied);
        IReadOnlyList<DjSettingChangeRequest>? seen = null;
        var controller = new Mock<IDjSettingController>();
        controller.Setup(x => x.ProcessRequestsAsync(It.IsAny<IReadOnlyList<DjSettingChangeRequest>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DjSettingChangeRequest>, CancellationToken>((requests, _) => seen = requests)
            .ReturnsAsync(new DjSettingExecutionOutcome(group, null, []));
        vm.SettingController = controller.Object;

        vm.InputText = "把循环模式改成单曲循环";
        await vm.SendMessageCommand.Execute().FirstAsync();

        Assert.Equal("repeat_mode", Assert.Single(seen!).Key);
        Assert.Same(group, vm.Messages.Last().AppliedSettings);
        Assert.Equal("好，已经调好了。", vm.Messages.Last().Content);
        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // 常见的音量说法（「音量调小一点」、带着客气话的「帮我静音」）：桌面端配了模型也直接落实，不去问模型
    [Theory]
    [InlineData("音量调小一点", 35)]
    [InlineData("帮我静音", 0)]
    public async Task SendMessage_WithAModel_CommonVolumeWordsAreHandledWithoutAskingTheModel(string text, int expected)
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        audioMock.SetupGet(x => x.Volume).Returns(0.5f);
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        IReadOnlyList<DjSettingChangeRequest>? seen = null;
        var controller = new Mock<IDjSettingController>();
        controller.Setup(x => x.ProcessRequestsAsync(It.IsAny<IReadOnlyList<DjSettingChangeRequest>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DjSettingChangeRequest>, CancellationToken>((requests, _) => seen = requests)
            .ReturnsAsync(DjSettingExecutionOutcome.Empty);
        vm.SettingController = controller.Object;

        vm.InputText = text;
        await vm.SendMessageCommand.Execute().FirstAsync();

        var request = Assert.Single(seen!);
        Assert.Equal("volume", request.Key);
        Assert.Equal(expected, request.RawValue.GetInt32());
        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // 整句正好是一句播控说法：配不配模型都直接执行，不去问模型——没网络或模型不稳时照样能控制播放
    [Theory]
    [InlineData("暂停", "pause", "好，先暂停。", true)]
    [InlineData("下一首", "next", "好，下一首。", true)]
    [InlineData("继续播放", "resume", "好，接着放。", true)]
    [InlineData("下一首", "next", "好，下一首。", false)]
    [InlineData("帮我暂停", "pause", "好，先暂停。", false)]
    public async Task SendMessage_APlainPlaybackControlRunsAtOnce_WithoutAskingTheModel(
        string text, string expectedCommand, string reply, bool modelConfigured)
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(modelConfigured);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的。[happy]");
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        switch (expectedCommand)
        {
            case "pause":
                audioMock.Setup(x => x.Pause()).Callback(() => executed.TrySetResult());
                break;
            case "next":
                audioMock.Setup(x => x.Next()).Callback(() => executed.TrySetResult());
                break;
            default:
                audioMock.Setup(x => x.Play()).Callback(() => executed.TrySetResult());
                break;
        }

        vm.InputText = text;
        await vm.SendMessageCommand.Execute().FirstAsync();
        await executed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(reply, vm.Messages.Last().Content);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
        djMock.Verify(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("暂停", nameof(IAudioService.Pause))]
    [InlineData("下一首", nameof(IAudioService.Next))]
    [InlineData("继续播放", nameof(IAudioService.Play))]
    public async Task PlaybackControl_RunsOnceBeforeSpeechIsReady(string text, string method)
    {
        var (vm, dj, audio, _) = CreateVm();
        using var lifetime = vm;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var speech = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dj.SetupGet(x => x.TtsEnabled).Returns(true);
        dj.Setup(x => x.GenerateSpeechAsync(It.IsAny<string>()))
            .Callback(() => started.TrySetResult()).Returns(speech.Task);
        var states = (Subject<bool>)audio.Object.TtsStateChanged;
        audio.Setup(x => x.PlayTtsAudio(It.IsAny<byte[]>())).Callback(() => states.OnNext(true));

        vm.InputText = text;
        var sent = vm.SendMessageCommand.Execute().FirstAsync().ToTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(audio.Invocations, call => call.Method.Name == method);
        speech.SetResult([1, 2, 3]);
        await sent.WaitAsync(TimeSpan.FromSeconds(5));
        audio.Verify(x => x.PlayTtsAudio(It.IsAny<byte[]>()), Times.Once);
        states.OnNext(false);
        Assert.Single(audio.Invocations, call => call.Method.Name == method);
    }

    // 光说「继续」不算：多半是在回答 DJ 的提问，配了模型时照旧问模型
    [Fact]
    public async Task SendMessage_WithAModel_BareContinueStillGoesToTheModel()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的，接着来。[happy]");

        vm.InputText = "继续";
        await vm.SendMessageCommand.Execute().FirstAsync();

        djMock.Verify(x => x.GenerateChatResponseAsync("继续", It.IsAny<CancellationToken>()), Times.Once);
        audioMock.Verify(x => x.Play(), Times.Never);
    }

    // 配了模型时，不是整句口令的照旧交给模型：「能不能…」是商量口气，不改
    [Fact]
    public void ParseDjResponse_SongRequestKeepsPlaybackButIgnoresExplicitVolume()
    {
        var raw = """这就放晴天。<cmd>{"action":"set_pref","changes":[{"key":"vol","value":70}]}</cmd><cmd>{"action":"play","query":"晴天"}</cmd>""";
        var parsed = ChatViewModel.ParseDjResponse(raw, 5, "音量调到70，放一首晴天");
        Assert.Equal("play:晴天", parsed.Command);
        Assert.Empty(parsed.ResolvedSettingChanges);
    }

    [Fact]
    public async Task SendMessage_WithAModel_APhraseThatIsNotAPlainCommandStillGoesToTheModel()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的，要是想单曲循环，跟我说一声就行。[happy]");
        var controller = new Mock<IDjSettingController>();
        vm.SettingController = controller.Object;

        vm.InputText = "能不能把循环模式改成单曲循环";
        await vm.SendMessageCommand.Execute().FirstAsync();

        controller.Verify(x => x.ProcessRequestsAsync(It.IsAny<IReadOnlyList<DjSettingChangeRequest>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("好的，要是想单曲循环，跟我说一声就行。", vm.Messages.Last().Content);
    }

    [Fact]
    public async Task SendMessage_UserRequestsSet_WhenLlmRefuses_DoesNotForcePlaySet()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("帮我编排几首坂井泉水的歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("抱歉，暂时找不到坂井泉水的歌。[sad]");

        vm.InputText = "帮我编排几首坂井泉水的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        searchMock.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        audioMock.Verify(x => x.StartPlaybackContext(It.IsAny<IEnumerable<Track>>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
        audioMock.Verify(x => x.PlayOneShot(It.IsAny<Track>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task SendMessage_PlaySet_WhenBackupOverlapsLaterCandidate_DoesNotResolveSameIdTwice()
    {
        var (vm, djMock, audioMock, searchMock) = CreateVm();
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.GenerateChatResponseAsync("排一组ZARD的歌", It.IsAny<CancellationToken>()))
            .ReturnsAsync("""
                安排好了！[happy]
                <cmd>{"action":"play_set","queries":["ZARD","ZARD 揺れる想い","ZARD 心を開いて"],"count":3}</cmd>
                """);

        var vip1 = new OnlineTrack { Id = "kugou:vip1", Title = "負けないで", Artist = "ZARD" };
        var vip2 = new OnlineTrack { Id = "kugou:vip2", Title = "揺れる想い", Artist = "ZARD" };
        var ok3 = new OnlineTrack { Id = "kugou:ok3", Title = "心を開いて", Artist = "ZARD" };

        // 首条搜索返回 vip1 + vip2（vip2 同时进入 firstTrackBackups），第二条搜索也选中 vip2
        searchMock.Setup(x => x.SearchAsync("ZARD", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { vip1, vip2 });
        searchMock.Setup(x => x.SearchAsync("ZARD 揺れる想い", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { vip2 });
        searchMock.Setup(x => x.SearchAsync("ZARD 心を開いて", It.IsAny<int>()))
            .ReturnsAsync(new List<OnlineTrack> { ok3 });

        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:vip1")).ReturnsAsync((string?)null);
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:vip2")).ReturnsAsync((string?)null);
        searchMock.Setup(x => x.GetPlayUrlAsync("kugou:ok3")).ReturnsAsync("http://example.com/ok3.mp3");

        vm.InputText = "排一组ZARD的歌";
        await vm.SendMessageCommand.Execute().FirstAsync();

        // vip2 虽然同时在备份列表与 candidates[1]，解析阶段不得重复请求两次
        searchMock.Verify(x => x.GetPlayUrlAsync("kugou:vip2"), Times.Once);
        audioMock.Verify(x => x.PlayOneShot(It.Is<Track>(t => t.SourceId == "kugou:ok3"), It.IsAny<string?>()), Times.Once);
    }

    private static (ChatViewModel vm, Mock<IDJService> djMock, Mock<IAudioService> audioMock, Mock<ISttService> sttMock, Subject<SttProgress> progress)
        CreateVoiceVm()
    {
        var djMock = new Mock<IDJService>();
        djMock.SetupGet(x => x.TtsEnabled).Returns(false);
        djMock.SetupGet(x => x.CurrentEmotion).Returns("neutral");
        djMock.SetupGet(x => x.IsLlmConfigured).Returns(true);
        djMock.Setup(x => x.CorrectTranscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string s, CancellationToken _) => s);
        djMock.Setup(x => x.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好的，马上安排！[happy]");

        var audioMock = new Mock<IAudioService>();
        audioMock.Setup(x => x.TtsStateChanged).Returns(new Subject<bool>());
        audioMock.Setup(x => x.TtsError).Returns(new Subject<string>());
        audioMock.Setup(x => x.StateChanged).Returns(new Subject<PlaybackState>());
        audioMock.Setup(x => x.Playlist).Returns(new List<Track>().AsReadOnly());

        var progress = new Subject<SttProgress>();
        var sttMock = new Mock<ISttService>();
        sttMock.SetupGet(x => x.ProgressChanged).Returns(progress);

        var vm = new ChatViewModel(djMock.Object, audioMock.Object, new Mock<IMusicSearchService>().Object, sttMock.Object);
        return (vm, djMock, audioMock, sttMock, progress);
    }

    [Fact]
    public async Task HoldToTalk_FullFlow_DucksAudioStopsTtsRecognizesCorrectsAndSends()
    {
        var (vm, djMock, audioMock, sttMock, _) = CreateVoiceVm();
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        sttMock.Setup(x => x.TranscribeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(tcs.Task);
        djMock.Setup(x => x.CorrectTranscriptionAsync("拿手青音樂", It.IsAny<CancellationToken>()))
            .ReturnsAsync("来点轻音乐");

        vm.MinRecordingDuration = TimeSpan.Zero;
        vm.RecordingDeviceFactory = () => new FakeWaveIn { InitialAudioBytes = FakeWaveIn.CreateTonePcm16(500) };

        try
        {
            Assert.True(vm.BeginHoldToTalk());
            audioMock.Verify(x => x.StopTts(), Times.Once);
            audioMock.Verify(x => x.SetVoiceCaptureActive(true), Times.Once);

            vm.EndHoldToTalk();
            Assert.False(vm.IsListening);
            Assert.True(vm.IsRecognizing);
            audioMock.Verify(x => x.SetVoiceCaptureActive(false), Times.AtLeastOnce);

            tcs.SetResult("拿手青音樂");

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while ((vm.IsRecognizing || vm.Messages.Count < 2) && DateTime.UtcNow < deadline)
                await Task.Delay(15);

            Assert.False(vm.IsRecognizing);
            Assert.Contains(vm.Messages, m => m.Role == MessageRole.User && m.Content == "来点轻音乐");
            djMock.Verify(x => x.CorrectTranscriptionAsync("拿手青音樂", It.IsAny<CancellationToken>()), Times.Once);
            djMock.Verify(x => x.GenerateChatResponseAsync("来点轻音乐", It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task HoldToTalk_ShortPress_SkipsSttAndShowsHint()
    {
        var (vm, _, audioMock, sttMock, _) = CreateVoiceVm();
        // 默认 MinRecordingDuration = 300ms；立即松开属于误触轻点
        vm.RecordingDeviceFactory = () => new FakeWaveIn { InitialAudioBytes = FakeWaveIn.CreateTonePcm16(100) };

        try
        {
            Assert.True(vm.BeginHoldToTalk());
            vm.EndHoldToTalk();
            await Task.Delay(50);

            Assert.False(vm.IsListening);
            Assert.False(vm.IsRecognizing);
            Assert.True(vm.HasFailure);
            sttMock.Verify(x => x.TranscribeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            audioMock.Verify(x => x.SetVoiceCaptureActive(false), Times.AtLeastOnce);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task HoldToTalk_SilenceOnly_SkipsSttAndShowsHint()
    {
        var (vm, _, _, sttMock, _) = CreateVoiceVm();
        vm.MinRecordingDuration = TimeSpan.Zero;
        vm.RecordingDeviceFactory = () => new FakeWaveIn { InitialAudioBytes = FakeWaveIn.CreateSilentPcm16(500) };

        try
        {
            Assert.True(vm.BeginHoldToTalk());
            vm.EndHoldToTalk();
            await Task.Delay(50);

            Assert.False(vm.IsRecognizing);
            Assert.True(vm.HasFailure);
            sttMock.Verify(x => x.TranscribeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task CancelHoldToTalk_DiscardsAudioAndDoesNotCallStt()
    {
        var (vm, _, audioMock, sttMock, _) = CreateVoiceVm();
        vm.MinRecordingDuration = TimeSpan.Zero;
        vm.RecordingDeviceFactory = () => new FakeWaveIn { InitialAudioBytes = FakeWaveIn.CreateTonePcm16(500) };

        try
        {
            // 模拟上一轮遗留失败提示，新一轮按住说话后取消，旧提示不得复活
            vm.HasFailure = true;
            Assert.True(vm.BeginHoldToTalk());
            Assert.False(vm.HasFailure);
            vm.CancelHoldToTalk();
            await Task.Delay(50);

            Assert.False(vm.IsListening);
            Assert.False(vm.IsRecognizing);
            Assert.False(vm.HasFailure);
            Assert.False(vm.ShowStatusNotice);
            Assert.Empty(vm.Messages);
            sttMock.Verify(x => x.TranscribeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            audioMock.Verify(x => x.SetVoiceCaptureActive(false), Times.AtLeastOnce);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void StartListening_WhenMicUnavailable_RestoresDuckAndShowsFailureNotice()
    {
        var (vm, _, audioMock, _, _) = CreateVoiceVm();
        vm.RecordingDeviceFactory = () => throw new InvalidOperationException("No microphone");

        try
        {
            Assert.False(vm.BeginHoldToTalk());
            Assert.False(vm.IsListening);
            Assert.True(vm.HasFailure);
            Assert.False(string.IsNullOrWhiteSpace(vm.StatusHeadline));
            audioMock.Verify(x => x.SetVoiceCaptureActive(false), Times.AtLeastOnce);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RecognizeFromWav_WhenSttReportsFailure_SurfacesFailureNotice()
    {
        var (vm, _, _, sttMock, _) = CreateVoiceVm();
        var downloadFailure = new ApiFailureInfo(
            ApiFailureKind.Network,
            "语音模型下载失败",
            "网络异常",
            "请检查网络后重试。");
        sttMock.Setup(x => x.TranscribeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);
        sttMock.SetupGet(x => x.LastFailure).Returns(downloadFailure);

        vm.MinRecordingDuration = TimeSpan.Zero;
        vm.RecordingDeviceFactory = () => new FakeWaveIn { InitialAudioBytes = FakeWaveIn.CreateTonePcm16(500) };

        try
        {
            Assert.True(vm.BeginHoldToTalk());
            vm.EndHoldToTalk();

            var deadline = DateTime.UtcNow.AddSeconds(2);
            while ((vm.IsRecognizing || !vm.HasFailure) && DateTime.UtcNow < deadline)
                await Task.Delay(15);

            Assert.False(vm.IsRecognizing);
            Assert.True(vm.HasFailure);
            Assert.Contains("下载", vm.StatusHeadline);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RecordingStopped_UnexpectedDisconnect_DoesNotDeadlockOnSubsequentRelease()
    {
        var (vm, _, audioMock, sttMock, _) = CreateVoiceVm();
        var fakeMic = new FakeWaveIn { InitialAudioBytes = FakeWaveIn.CreateTonePcm16(500) };
        vm.MinRecordingDuration = TimeSpan.Zero;
        vm.RecordingDeviceFactory = () => fakeMic;

        try
        {
            Assert.True(vm.BeginHoldToTalk());
            fakeMic.SimulateUnexpectedStop(new System.IO.IOException("USB mic unplugged"));
            await Task.Delay(50);

            Assert.False(vm.IsListening);
            Assert.False(vm.IsRecognizing);
            Assert.True(vm.HasFailure);

            // 用户松开按钮再次调用 EndHoldToTalk 不得把 IsRecognizing 锁死为 true
            vm.EndHoldToTalk();
            Assert.False(vm.IsRecognizing);
            sttMock.Verify(x => x.TranscribeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            audioMock.Verify(x => x.SetVoiceCaptureActive(false), Times.AtLeastOnce);
        }
        finally
        {
            vm.Dispose();
        }
    }
}
