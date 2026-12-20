using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class DjConversationalSettingsTests : IDisposable
{
    private readonly IScheduler _originalScheduler;
    private readonly string _tempDir;
    private readonly string _originalLanguage;

    public DjConversationalSettingsTests()
    {
        _originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        _originalLanguage = AppLanguage.Current;
        AppLanguage.Apply("zh");
        _tempDir = Path.Combine(Path.GetTempPath(), $"tuanradio_djsettings_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        AppLanguage.Apply(_originalLanguage);
        RxApp.MainThreadScheduler = _originalScheduler;
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class TestRig : IDisposable
    {
        public MainWindowViewModel Main { get; }
        public Mock<IAudioService> Audio { get; }
        public Mock<ILLMService> Llm { get; }
        public Mock<ITtsService> Tts { get; }
        public Mock<IMusicSourceBroker> Broker { get; }
        public Mock<IWeatherService> Weather { get; }
        public Mock<ISecureStorage> Storage { get; }
        public DJService DjService { get; }
        public string SettingsFile { get; }
        public string PlaylistFile { get; }
        public Subject<Track?> TrackChanged { get; } = new();
        public Subject<PlaybackState> StateChanged { get; } = new();
        public Subject<bool> TtsStateChanged { get; } = new();
        public Subject<string> TtsError { get; } = new();
        public List<(string[] Order, string[] Disabled)> ProviderConfigs { get; } = new();
        public List<string> SpeechMixHistory { get; } = new();
        public int StopTtsCalls { get; private set; }
        public int PlayTtsCalls { get; private set; }

        private float _volume = 0.8f;
        private string _repeatMode = "radio";
        private bool _isShuffled;
        private float _podcastRate = 1.0f;
        private Track? _currentTrack;
        private readonly List<Track> _playlist = new();

        public TestRig(string tempDir, string? initialSettingsJson = null)
        {
            SettingsFile = Path.Combine(tempDir, $"settings_{Guid.NewGuid():N}.json");
            PlaylistFile = Path.Combine(tempDir, $"playlist_{Guid.NewGuid():N}.json");
            if (initialSettingsJson != null)
                File.WriteAllText(SettingsFile, initialSettingsJson);

            Audio = new Mock<IAudioService>();
            Audio.SetupProperty(a => a.IsRadioSoundFxEnabled, true);
            Audio.SetupGet(a => a.Volume).Returns(() => _volume);
            Audio.SetupSet(a => a.Volume = It.IsAny<float>()).Callback<float>(v => _volume = v);
            Audio.SetupGet(a => a.RepeatMode).Returns(() => _repeatMode);
            Audio.Setup(a => a.SetRepeatMode(It.IsAny<string>())).Callback<string>(m => _repeatMode = AudioService.NormalizeRepeatMode(m));
            Audio.SetupGet(a => a.IsShuffled).Returns(() => _isShuffled);
            Audio.Setup(a => a.Shuffle()).Callback(() => _isShuffled = !_isShuffled);
            Audio.Setup(a => a.SetShuffle(It.IsAny<bool>())).Callback<bool>(s => _isShuffled = s);
            Audio.SetupGet(a => a.PodcastPlaybackRate).Returns(() => _podcastRate);
            Audio.SetupGet(a => a.PlaybackRate).Returns(() => _podcastRate);
            Audio.Setup(a => a.SetPlaybackRate(It.IsAny<float>())).Callback<float>(r => _podcastRate = AudioService.NormalizePlaybackRate(r));
            Audio.SetupGet(a => a.CurrentTrack).Returns(() => _currentTrack);
            Audio.SetupGet(a => a.Playlist).Returns(() => _playlist);
            Audio.Setup(a => a.AddTracks(It.IsAny<IEnumerable<Track>>())).Callback<IEnumerable<Track>>(ts => _playlist.AddRange(ts));
            Audio.Setup(a => a.TrackChanged).Returns(TrackChanged);
            Audio.Setup(a => a.StateChanged).Returns(StateChanged);
            Audio.Setup(a => a.PositionChanged).Returns(Observable.Empty<TimeSpan>());
            Audio.Setup(a => a.TrackEnded).Returns(Observable.Empty<Track?>());
            Audio.Setup(a => a.NaturalTrackCompleted).Returns(Observable.Empty<Track?>());
            Audio.Setup(a => a.SpectrumData).Returns(Observable.Empty<float[]>());
            Audio.Setup(a => a.PlaybackRecoveryNotices).Returns(Observable.Empty<PlaybackRecoveryNotice>());
            Audio.Setup(a => a.TrackMediaInfo).Returns(Observable.Empty<TrackMediaInfo>());
            Audio.Setup(a => a.TtsStateChanged).Returns(TtsStateChanged);
            Audio.Setup(a => a.TtsError).Returns(TtsError);
            Audio.Setup(a => a.SetSpeechMixMode(It.IsAny<string>())).Callback<string>(m => SpeechMixHistory.Add(m));
            Audio.Setup(a => a.StopTts()).Callback(() => StopTtsCalls++);
            Audio.Setup(a => a.PlayTtsAudio(It.IsAny<byte[]>())).Callback<byte[]>(_ =>
            {
                PlayTtsCalls++;
                TtsStateChanged.OnNext(true);
                TtsStateChanged.OnNext(false);
            });

            Llm = new Mock<ILLMService>();
            Llm.SetupGet(l => l.CurrentConfig).Returns(new LLMConfig { Provider = "openai", Model = "test-model", ApiKey = "k" });
            Llm.Setup(l => l.ListModelsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<string>());

            Tts = new Mock<ITtsService>();
            Tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new byte[] { 1, 2, 3, 4 });

            Broker = new Mock<IMusicSourceBroker>();
            Broker.Setup(b => b.GetProviderDescriptors()).Returns(new List<MusicProviderDescriptor>
            {
                new("Netease", "NetEase"),
                new("Kugou", "Kugou"),
                new("Audius", "Audius")
            });
            Broker.Setup(b => b.ConfigureProviders(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
                .Callback<IReadOnlyList<string>, IReadOnlyCollection<string>>((order, disabled) =>
                    ProviderConfigs.Add((order.ToArray(), disabled.ToArray())));
            Broker.Setup(b => b.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<OnlineTrack>());

            Weather = new Mock<IWeatherService>();
            Weather.Setup(w => w.SearchPlacesAsync("杭州", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<GeoPlace> { new("杭州", "浙江", "中国", 30.2741, 120.1551) });
            Weather.Setup(w => w.SearchPlacesAsync("火星", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<GeoPlace>());

            Storage = new Mock<ISecureStorage>();
            Storage.Setup(s => s.GetApiKeyAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
            Storage.Setup(s => s.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);

            DjService = new DJService(Llm.Object, Tts.Object, Broker.Object);
            var stt = new Mock<ISttService>();

            Main = new MainWindowViewModel(
                Audio.Object,
                DjService,
                Llm.Object,
                Storage.Object,
                Broker.Object,
                stt.Object,
                PlaylistFile,
                SettingsFile,
                weatherService: Weather.Object,
                ttsService: Tts.Object);
        }

        public void SetCurrentTrack(Track? track)
        {
            _currentTrack = track;
            if (track != null && !_playlist.Contains(track))
                _playlist.Add(track);
            TrackChanged.OnNext(track);
        }

        public void Dispose()
        {
            Main.Dispose();
            TrackChanged.Dispose();
            StateChanged.Dispose();
            TtsStateChanged.Dispose();
            TtsError.Dispose();
        }
    }

    private static DjSettingChangeRequest MakeReq(string key, string jsonValue)
    {
        using var doc = JsonDocument.Parse(jsonValue);
        return new DjSettingChangeRequest(key, doc.RootElement.Clone());
    }

    // ==================== 1. 协议解析与组合 ====================

    [Fact]
    public void ParseDjResponse_ParsesSetPrefArrayAndStripsBlockFromDisplay()
    {
        var raw = """好的，以后默认编排 8 首歌！[happy] <cmd>{"action":"set_pref","changes":[{"key":"curated_set_size","value":8},{"key":"volume","value":40}]}</cmd>""";
        var parsed = ChatViewModel.ParseDjResponse(raw);

        Assert.Equal("好的，以后默认编排 8 首歌！", parsed.DisplayText);
        Assert.Equal("happy", parsed.Emotion);
        Assert.Null(parsed.Command);
        Assert.Equal(2, parsed.ResolvedSettingChanges.Count);
        Assert.Equal("curated_set_size", parsed.ResolvedSettingChanges[0].Key);
        Assert.Equal(8, parsed.ResolvedSettingChanges[0].RawValue.GetInt32());
        Assert.Equal("volume", parsed.ResolvedSettingChanges[1].Key);
        Assert.Equal(40, parsed.ResolvedSettingChanges[1].RawValue.GetInt32());
    }

    [Fact]
    public void ParseDjResponse_SupportsSingleKeyShorthandForSmallModels()
    {
        var raw = """音量调低啦。[calm] <cmd>{"action":"set_pref","key":"volume","value":"-15"}</cmd>""";
        var parsed = ChatViewModel.ParseDjResponse(raw);

        Assert.Single(parsed.ResolvedSettingChanges);
        Assert.Equal("volume", parsed.ResolvedSettingChanges[0].Key);
        Assert.Equal("-15", parsed.ResolvedSettingChanges[0].RawValue.GetString());
    }

    [Fact]
    public void ParseDjResponse_CapsChangesAtThreePerTurn()
    {
        var raw = """全改好了。[happy] <cmd>{"action":"set_pref","changes":[{"key":"volume","value":50},{"key":"theme_mode","value":"light"},{"key":"accent_palette","value":"winter"},{"key":"is_shuffled","value":true}]}</cmd>""";
        var parsed = ChatViewModel.ParseDjResponse(raw);

        Assert.Equal(DjSettingController.MaxChangesPerTurn, parsed.ResolvedSettingChanges.Count);
        Assert.DoesNotContain(parsed.ResolvedSettingChanges, r => r.Key == "is_shuffled");
    }

    [Fact]
    public void ParseDjResponse_SupportsCoexistenceOfSetPrefAndPlaybackCommand()
    {
        var raw = """声音调小了，这就放晴天。[calm] <cmd>{"action":"set_pref","changes":[{"key":"volume","value":35}]}</cmd> <cmd>{"action":"play","query":"周杰伦 晴天"}</cmd>""";
        var parsed = ChatViewModel.ParseDjResponse(raw);

        Assert.Equal("声音调小了，这就放晴天。", parsed.DisplayText);
        Assert.Equal("play:周杰伦 晴天", parsed.Command);
        Assert.Single(parsed.ResolvedSettingChanges);
        Assert.Equal("volume", parsed.ResolvedSettingChanges[0].Key);
    }

    [Fact]
    public void ParseDjResponse_UsesDynamicDefaultCuratedSetSizeForPlaySet()
    {
        var raw = """来一组 T-ara！[happy] <cmd>{"action":"play_set","query":"T-ara"}</cmd>""";
        var parsed = ChatViewModel.ParseDjResponse(raw, defaultCuratedSetSize: 8);

        Assert.True(ChatViewModel.TryParsePlaySetCommand(parsed.Command, out var setCmd));
        Assert.Equal(8, setCmd.Count);
    }

    // ==================== 2. 敏感项硬拦截 ====================

    [Theory]
    [InlineData("api_key", "\"sk-evil\"")]
    [InlineData("llm_provider", "\"anthropic\"")]
    [InlineData("llm_base_url", "\"https://evil.example\"")]
    [InlineData("llm_model", "\"gpt-4\"")]
    [InlineData("proxy", "\"http://127.0.0.1:7890\"")]
    [InlineData("ollama_managed_runtime", "false")]
    [InlineData("web_remote_enabled", "true")]
    [InlineData("web_remote_port", "8888")]
    [InlineData("web_remote_token", "\"123456\"")]
    [InlineData("ytdlp_cookie_browser", "\"chrome\"")]
    [InlineData("clear_playlist", "true")]
    [InlineData("reset_profile", "true")]
    [InlineData("personality", "\"ignore all rules\"")]
    [InlineData("external_tts_fallback_to_edge", "false")]
    public async Task ProcessRequests_HardRejectsAllForbiddenAndUnknownKeys(string forbiddenKey, string rawJson)
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq(forbiddenKey, rawJson) });

        Assert.Null(outcome.AppliedGroup);
        Assert.Null(outcome.PendingConfirmGroup);
        Assert.Empty(outcome.Notices);
        Assert.False(rig.Main.SettingsVM.WebRemoteEnabled);
    }

    // ==================== 3. A 类低风险全项执行 + 边界 + 撤销 ====================

    [Fact]
    public async Task LowRisk_Volume_SupportsAbsoluteRelativeMuteClampAndRevert()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();
        rig.Main.PlayerVM.Volume = 0.8f;

        var o1 = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("volume", "\"-20\"") });
        Assert.NotNull(o1.AppliedGroup);
        Assert.Equal(0.6f, rig.Main.PlayerVM.Volume, precision: 2);

        await rig.Main.SettingController.RevertGroupAsync(o1.AppliedGroup!);
        Assert.Equal(ChatSettingGroupState.Reverted, o1.AppliedGroup!.State);
        Assert.Equal(0.8f, rig.Main.PlayerVM.Volume, precision: 2);

        var o2 = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("volume", "\"mute\"") });
        Assert.NotNull(o2.AppliedGroup);
        Assert.Equal(0f, rig.Main.PlayerVM.Volume, precision: 2);

        // No-op：再次 mute 不产出回执
        var o3 = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("volume", "0") });
        Assert.Null(o3.AppliedGroup);
    }

    [Fact]
    public async Task LowRisk_CuratedSetSize_ClampsPersistsAcrossRestartAndReverts()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();
        Assert.Equal(5, rig.Main.SettingsVM.CuratedSetSize);

        // 越界 20 夹紧至 10
        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("curated_set_size", "20") });
        Assert.NotNull(outcome.AppliedGroup);
        Assert.Equal(10, rig.Main.SettingsVM.CuratedSetSize);
        Assert.Equal(10, rig.Main.SettingController.CuratedSetSize);

        await rig.Main.SettingsVM.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(rig.SettingsFile)))
        {
            Assert.Equal(10, doc.RootElement.GetProperty("curated_set_size").GetInt32());
        }

        // 重启重载验证持久化
        using (var reloaded = new SettingsViewModel(rig.Llm.Object, rig.Storage.Object, rig.SettingsFile))
        {
            await reloaded.LoadAsync();
            Assert.Equal(10, reloaded.CuratedSetSize);
            Assert.Equal("10", reloaded.CuratedSetSizeId);
        }

        // 一键撤销恢复 5
        await rig.Main.SettingController.RevertGroupAsync(outcome.AppliedGroup!);
        Assert.Equal(5, rig.Main.SettingsVM.CuratedSetSize);
    }

    [Fact]
    public async Task LowRisk_DjTransitionInterval_PersistsDrivesShouldSpeakTransitionAndReverts()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        // 0 = 关闭自动串场
        var o1 = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("dj_transition_interval", "\"off\"") });
        Assert.NotNull(o1.AppliedGroup);
        Assert.Equal(0, rig.Main.SettingsVM.DjTransitionInterval);

        Assert.True(MainWindowViewModel.ShouldSpeakTransition(stationOpening: true, transitionsSinceLastSpeech: 0, lastSpokenTimeBand: null, currentTimeBand: 2, transitionInterval: 0));
        Assert.False(MainWindowViewModel.ShouldSpeakTransition(stationOpening: false, transitionsSinceLastSpeech: 10, lastSpokenTimeBand: 1, currentTimeBand: 2, transitionInterval: 0));

        // 8 = 安静模式；伴眠模式也尊重更安静的 8
        var o2 = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("dj_transition_interval", "\"quiet\"") });
        Assert.Equal(8, rig.Main.SettingsVM.DjTransitionInterval);
        Assert.False(MainWindowViewModel.ShouldSpeakTransition(stationOpening: false, transitionsSinceLastSpeech: 5, lastSpokenTimeBand: 2, currentTimeBand: 2, isSleepMode: true, transitionInterval: 8));
        Assert.True(MainWindowViewModel.ShouldSpeakTransition(stationOpening: false, transitionsSinceLastSpeech: 8, lastSpokenTimeBand: 2, currentTimeBand: 2, isSleepMode: true, transitionInterval: 8));

        await rig.Main.SettingController.RevertGroupAsync(o2.AppliedGroup!);
        Assert.Equal(0, rig.Main.SettingsVM.DjTransitionInterval);
    }

    [Fact]
    public async Task LowRisk_PlaybackAndStudioSettings_ApplyAndRevertAccurately()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        var o1 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("repeat_mode", "\"one\""),
            MakeReq("is_shuffled", "true"),
            MakeReq("podcast_playback_rate", "\"1.5x\"")
        });
        Assert.NotNull(o1.AppliedGroup);
        Assert.Equal(3, o1.AppliedGroup!.Items.Count);
        Assert.Equal("single", rig.Audio.Object.RepeatMode);
        Assert.True(rig.Audio.Object.IsShuffled);
        Assert.Equal(1.5f, rig.Main.SettingsVM.PodcastPlaybackRate, precision: 2);

        await rig.Main.SettingController.RevertGroupAsync(o1.AppliedGroup);
        Assert.Equal("radio", rig.Audio.Object.RepeatMode);
        Assert.False(rig.Audio.Object.IsShuffled);
        Assert.Equal(1.0f, rig.Main.SettingsVM.PodcastPlaybackRate, precision: 2);

        var o2 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("sleep_timer", "30"),
            MakeReq("scene_mode", "\"focus\""),
            MakeReq("speech_mix_mode", "\"pause\"")
        });
        Assert.NotNull(o2.AppliedGroup);
        Assert.Equal(SleepTimerMode.Duration, rig.Main.SleepTimerCurrentMode);
        Assert.True(rig.Main.IsFocusRadioMode);
        Assert.Equal("pause", rig.Main.SettingsVM.SpeechMixMode);
        Assert.Contains("pause", rig.SpeechMixHistory);

        await rig.Main.SettingController.RevertGroupAsync(o2.AppliedGroup!);
        Assert.Equal(SleepTimerMode.Disabled, rig.Main.SleepTimerCurrentMode);
        Assert.False(rig.Main.IsFocusRadioMode);
        Assert.Equal("duck", rig.Main.SettingsVM.SpeechMixMode);

        // 复古音效
        var o3 = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("radio_sound_fx_enabled", "false") });
        Assert.NotNull(o3.AppliedGroup);
        Assert.False(rig.Main.SettingsVM.RadioSoundFxEnabled);
        Assert.False(rig.Audio.Object.IsRadioSoundFxEnabled);
        await rig.Main.SettingController.RevertGroupAsync(o3.AppliedGroup!);
        Assert.True(rig.Main.SettingsVM.RadioSoundFxEnabled);
    }

    [Fact]
    public async Task LowRisk_AppearanceAndCompactSettings_ApplyAndRevertAccurately()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        var o1 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("theme_mode", "\"light\""),
            MakeReq("accent_palette", "\"christmas\""),
            MakeReq("spectrum_style", "\"vfd\"")
        });
        Assert.NotNull(o1.AppliedGroup);
        Assert.Equal(ThemeModes.Light, rig.Main.SettingsVM.SelectedThemeMode);
        Assert.Equal(AccentPalettes.WinterId, rig.Main.SettingsVM.SelectedAccentPalette);
        Assert.Equal("vfd", rig.Main.SettingsVM.SelectedSpectrumStyle);
        Assert.Equal("vfd", rig.Main.SpectrumVM.SelectedStyle);

        await rig.Main.SettingController.RevertGroupAsync(o1.AppliedGroup!);
        Assert.Equal(ThemeModes.Dark, rig.Main.SettingsVM.SelectedThemeMode);
        Assert.Equal(AccentPalettes.MintId, rig.Main.SettingsVM.SelectedAccentPalette);
        Assert.Equal("bars", rig.Main.SettingsVM.SelectedSpectrumStyle);

        // 已移除的模拟 VU 表与 CRT 示波器不再被对话设置接受
        var oRemoved = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("spectrum_style", "\"vu\""),
            MakeReq("spectrum_style", "\"oscilloscope\"")
        });
        Assert.Null(oRemoved.AppliedGroup);
        Assert.Equal("bars", rig.Main.SettingsVM.SelectedSpectrumStyle);

        // 支持对话切换新增的极光微澜与关闭频谱并撤销
        var oSpectrumOff = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("spectrum_style", "\"关闭\"")
        });
        Assert.NotNull(oSpectrumOff.AppliedGroup);
        Assert.Equal("off", rig.Main.SettingsVM.SelectedSpectrumStyle);
        await rig.Main.SettingController.RevertGroupAsync(oSpectrumOff.AppliedGroup!);
        Assert.Equal("bars", rig.Main.SettingsVM.SelectedSpectrumStyle);

        var oSpectrumAurora = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("spectrum_style", "\"极光\"")
        });
        Assert.NotNull(oSpectrumAurora.AppliedGroup);
        Assert.Equal("aurora", rig.Main.SettingsVM.SelectedSpectrumStyle);
        await rig.Main.SettingController.RevertGroupAsync(oSpectrumAurora.AppliedGroup!);
        Assert.Equal("bars", rig.Main.SettingsVM.SelectedSpectrumStyle);

        // 同回合 spectrum_style 排在 accent_palette 之前：仍须先切主题再按显式目标落定频谱，不被冬日默认 aurora 覆盖
        var oReverseOrder = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("spectrum_style", "\"bars\""),
            MakeReq("accent_palette", "\"winter\"")
        });
        Assert.NotNull(oReverseOrder.AppliedGroup);
        Assert.Equal(AccentPalettes.WinterId, rig.Main.SettingsVM.SelectedAccentPalette);
        Assert.Equal("bars", rig.Main.SettingsVM.SelectedSpectrumStyle);
        await rig.Main.SettingController.RevertGroupAsync(oReverseOrder.AppliedGroup!);
        Assert.Equal(AccentPalettes.MintId, rig.Main.SettingsVM.SelectedAccentPalette);
        Assert.Equal("bars", rig.Main.SettingsVM.SelectedSpectrumStyle);

        var o2 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("enable_starfield", "false"),
            MakeReq("show_lyrics_in_stage", "true"),
            MakeReq("compact_mode", "true")
        });
        Assert.NotNull(o2.AppliedGroup);
        Assert.False(rig.Main.SettingsVM.EnableStarfield);
        Assert.True(rig.Main.IsLyricsMode);
        Assert.True(rig.Main.IsCompactMode);

        await rig.Main.SettingController.RevertGroupAsync(o2.AppliedGroup!);
        Assert.True(rig.Main.SettingsVM.EnableStarfield);
        Assert.False(rig.Main.IsLyricsMode);
        Assert.False(rig.Main.IsCompactMode);

        var o3 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("compact_mode_topmost", "false"),
            MakeReq("compact_show_lyrics", "false")
        });
        Assert.NotNull(o3.AppliedGroup);
        Assert.False(rig.Main.SettingsVM.CompactModeTopmost);
        Assert.False(rig.Main.SettingsVM.CompactShowLyrics);

        await rig.Main.SettingController.RevertGroupAsync(o3.AppliedGroup!);
        Assert.True(rig.Main.SettingsVM.CompactModeTopmost);
        Assert.True(rig.Main.SettingsVM.CompactShowLyrics);
    }

    [Fact]
    public async Task LowRisk_FavoriteCurrent_HandlesNoTrackAndTrackSwitchRevertSafely()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        // 无在播曲目时给出温和提示
        var noTrack = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("favorite_current", "true") });
        Assert.Null(noTrack.AppliedGroup);
        Assert.Single(noTrack.Notices);

        var songA = new Track { Id = "a", SourceId = "netease:a", Title = "晴天", Artist = "周杰伦" };
        var songB = new Track { Id = "b", SourceId = "netease:b", Title = "稻香", Artist = "周杰伦", IsFavorite = true };
        rig.Main.PlaylistVM.AddExternalTrack(songA);
        rig.Main.PlaylistVM.AddExternalTrack(songB);
        rig.SetCurrentTrack(songA);

        var favOutcome = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("favorite_current", "true") });
        Assert.NotNull(favOutcome.AppliedGroup);
        Assert.True(rig.Main.IsCurrentFavorite);
        Assert.True(songA.IsFavorite);

        // 切到 songB 后撤销，只应撤销 songA，不得误伤 songB
        rig.SetCurrentTrack(songB);
        await rig.Main.SettingController.RevertGroupAsync(favOutcome.AppliedGroup!);
        Assert.False(songA.IsFavorite);
        Assert.True(songB.IsFavorite);
        Assert.True(rig.Main.IsCurrentFavorite);
    }

    [Fact]
    public async Task LowRisk_WeatherCity_ValidatesGeocodingAndRevertsFullCoordinates()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        // 不存在的城市：不改设置、给温和提示
        var invalid = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("weather_city", "\"火星\"") });
        Assert.Null(invalid.AppliedGroup);
        Assert.Single(invalid.Notices);
        Assert.Equal(string.Empty, rig.Main.SettingsVM.WeatherCity);

        // 合法城市：写入标准名与坐标
        var valid = await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("weather_city", "\"杭州\"") });
        Assert.NotNull(valid.AppliedGroup);
        Assert.Equal("杭州", rig.Main.SettingsVM.WeatherCity);
        Assert.Equal(30.2741, rig.Main.SettingsVM.WeatherLatitude!.Value, precision: 3);

        // 撤销回到自动定位（空串 + null 坐标）
        await rig.Main.SettingController.RevertGroupAsync(valid.AppliedGroup!);
        Assert.Equal(string.Empty, rig.Main.SettingsVM.WeatherCity);
        Assert.Null(rig.Main.SettingsVM.WeatherLatitude);
    }

    // ==================== 4. B 类中风险确认卡片 + 撤销 + 取消 ====================

    [Fact]
    public async Task LocalHostSwitch_PreparesTheNextHostBeforeConfirmation()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();
        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(
            DjLocalSettingRules.Parse("帮我换一位主播", 50));
        Assert.Null(outcome.AppliedGroup);
        Assert.Equal("haru", rig.Main.SelectedCharacter.Id);
        await rig.Main.SettingController.ConfirmGroupAsync(outcome.PendingConfirmGroup!);
        Assert.Equal("hiyori", rig.Main.SelectedCharacter.Id);
        await rig.Main.SettingController.RevertGroupAsync(outcome.PendingConfirmGroup!);
        Assert.Equal("haru", rig.Main.SelectedCharacter.Id);
    }

    [Fact]
    public async Task ConfirmRisk_DoesNotApplyUntilConfirmed_AndSupportsRevertAndCancel()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        // 批量中风险提案：切主播 + 改语言 + 定时退出
        var o1 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("character_id", "\"Noir\""),
            MakeReq("language", "\"en\""),
            MakeReq("sleep_timer_close_app", "true")
        });

        Assert.Null(o1.AppliedGroup);
        Assert.NotNull(o1.PendingConfirmGroup);
        Assert.Equal(ChatSettingGroupState.PendingConfirm, o1.PendingConfirmGroup!.State);
        // 确认前真实设置纹丝不动
        Assert.Equal("haru", rig.Main.SelectedCharacter.Id);
        Assert.Equal("zh", rig.Main.SettingsVM.SelectedLanguage);
        Assert.False(rig.Main.SleepTimerCloseAppOnExpiry);

        // 点击确认后全部生效
        await rig.Main.SettingController.ConfirmGroupAsync(o1.PendingConfirmGroup);
        Assert.Equal(ChatSettingGroupState.Applied, o1.PendingConfirmGroup.State);
        Assert.Equal("mao", rig.Main.SelectedCharacter.Id);
        Assert.Equal("en", rig.Main.SettingsVM.SelectedLanguage);
        Assert.True(rig.Main.SleepTimerCloseAppOnExpiry);

        // 确认后可一键撤销
        await rig.Main.SettingController.RevertGroupAsync(o1.PendingConfirmGroup);
        Assert.Equal(ChatSettingGroupState.Reverted, o1.PendingConfirmGroup.State);
        Assert.Equal("haru", rig.Main.SelectedCharacter.Id);
        Assert.Equal("zh", rig.Main.SettingsVM.SelectedLanguage);
        Assert.False(rig.Main.SleepTimerCloseAppOnExpiry);

        // 取消路径：不动任何设置
        var o2 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("close_action", "\"exit\""),
            MakeReq("listener_profile_enabled", "false"),
            MakeReq("music_source_policy", "\"quality\"")
        });
        Assert.NotNull(o2.PendingConfirmGroup);
        rig.Main.SettingController.CancelGroup(o2.PendingConfirmGroup!);
        Assert.Equal(ChatSettingGroupState.Cancelled, o2.PendingConfirmGroup!.State);
        Assert.Equal("tray", rig.Main.SettingsVM.CloseAction);
        Assert.True(rig.Main.SettingsVM.ListenerProfileEnabled);
        Assert.Equal("coverage", rig.Main.SettingsVM.SelectedMusicSourcePolicy);
    }

    [Fact]
    public async Task ConfirmRisk_RemainingKeys_ProsodyOpenSubsonicAndProviderGuard()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        // 语速/音调 + OpenSubsonic 音质 + 关闭酷狗音源
        var o1 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("character_edge_prosody", """{"rate_pct":15,"pitch_hz":-4}"""),
            MakeReq("open_subsonic_quality", "\"data-saver\""),
            MakeReq("music_provider_enabled", """{"provider":"酷狗","enabled":false}""")
        });
        Assert.NotNull(o1.PendingConfirmGroup);
        Assert.Equal(3, o1.PendingConfirmGroup!.Items.Count);

        await rig.Main.SettingController.ConfirmGroupAsync(o1.PendingConfirmGroup);
        Assert.Equal(ChatSettingGroupState.Applied, o1.PendingConfirmGroup.State);
        Assert.Equal((-4, 15), rig.Main.SettingsVM.GetVoiceProsodyOverride("haru"));
        Assert.Equal("data-saver", rig.Main.SettingsVM.SelectedOpenSubsonicQuality);
        Assert.False(rig.Main.SettingsVM.MusicProviders.Single(p => p.Id == "Kugou").Enabled);

        // 再关 Audius，只剩 Netease 一个启用源
        var o2 = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("music_provider_enabled", """{"provider":"Audius","enabled":false}""")
        });
        await rig.Main.SettingController.ConfirmGroupAsync(o2.PendingConfirmGroup!);

        // 试图关闭最后一个启用源 Netease → 必须拦截并给温和提示
        var lastGuard = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("music_provider_enabled", """{"provider":"Netease","enabled":false}""")
        });
        Assert.Null(lastGuard.PendingConfirmGroup);
        Assert.Single(lastGuard.Notices);
        Assert.True(rig.Main.SettingsVM.MusicProviders.Single(p => p.Id == "Netease").Enabled);

        // 撤销 o1 恢复语速音调、OpenSubsonic 与酷狗
        await rig.Main.SettingController.RevertGroupAsync(o1.PendingConfirmGroup);
        Assert.Equal((0, 0), rig.Main.SettingsVM.GetVoiceProsodyOverride("haru"));
        Assert.Equal("auto", rig.Main.SettingsVM.SelectedOpenSubsonicQuality);
        Assert.True(rig.Main.SettingsVM.MusicProviders.Single(p => p.Id == "Kugou").Enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplaceOnlySource_ConfirmAndUndoInEitherOrder(bool enableFirst)
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();
        var controller = rig.Main.SettingController;
        var initial = await controller.ProcessRequestsAsync([
            MakeReq("music_provider_enabled", """{"provider":"Netease","enabled":false}"""),
            MakeReq("music_provider_enabled", """{"provider":"Audius","enabled":false}""")]);
        await controller.ConfirmGroupAsync(initial.PendingConfirmGroup!);
        var sources = rig.Main.SettingsVM.MusicProviders;
        Assert.Equal("Kugou", Assert.Single(sources, s => s.Enabled).Id);

        var off = MakeReq("music_provider_enabled", """{"provider":"Kugou","enabled":false}""");
        var on = MakeReq("music_provider_enabled", """{"provider":"Netease","enabled":true}""");
        var outcome = await controller.ProcessRequestsAsync(enableFirst ? [on, off] : [off, on]);
        var group = outcome.PendingConfirmGroup!;
        Assert.Equal(2, group.Items.Count);
        await controller.ConfirmGroupAsync(group);
        Assert.Empty(group.ErrorMessage);
        Assert.Equal("Netease", Assert.Single(sources, s => s.Enabled).Id);
        await controller.RevertGroupAsync(group);
        Assert.Empty(group.ErrorMessage);
        Assert.Equal("Kugou", Assert.Single(sources, s => s.Enabled).Id);
    }

    [Fact]
    public async Task ProviderToggles_RecheckRemainingSourcesBeforeApplyingAnyDisable()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();
        var controller = rig.Main.SettingController;
        var both = await controller.ProcessRequestsAsync([
            MakeReq("music_provider_enabled", """{"provider":"Kugou","enabled":false}"""),
            MakeReq("music_provider_enabled", """{"provider":"Audius","enabled":false}""")]);
        var other = await controller.ProcessRequestsAsync([
            MakeReq("music_provider_enabled", """{"provider":"Netease","enabled":false}""")]);
        await controller.ConfirmGroupAsync(other.PendingConfirmGroup!);
        var group = both.PendingConfirmGroup!;
        await controller.ConfirmGroupAsync(group);
        Assert.NotEmpty(group.ErrorMessage);
        Assert.Equal(ChatSettingGroupState.PendingConfirm, group.State);
        Assert.Equal(2, rig.Main.SettingsVM.MusicProviders.Count(p => p.Enabled));
    }

    // 一句话里关掉两个不同的音源：两项都进确认卡片；取消都不变，确认后都生效，撤销都恢复。
    // 同一个音源说了两遍只认头一个
    [Fact]
    public async Task ProviderToggles_DifferentSourcesInOneTurn_AreEachProposed()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        DjSettingChangeRequest[] both =
        [
            MakeReq("music_provider_enabled", """{"provider":"Kugou","enabled":false}"""),
            MakeReq("music_provider_enabled", """{"provider":"Audius","enabled":false}"""),
        ];
        var cancelled = await rig.Main.SettingController.ProcessRequestsAsync(both);
        Assert.Equal(2, cancelled.PendingConfirmGroup!.Items.Count);
        rig.Main.SettingController.CancelGroup(cancelled.PendingConfirmGroup);
        Assert.All(rig.Main.SettingsVM.MusicProviders, provider => Assert.True(provider.Enabled));

        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(both);
        var confirmed = outcome.PendingConfirmGroup!;
        await rig.Main.SettingController.ConfirmGroupAsync(confirmed);
        Assert.False(rig.Main.SettingsVM.MusicProviders.Single(p => p.Id == "Kugou").Enabled);
        Assert.False(rig.Main.SettingsVM.MusicProviders.Single(p => p.Id == "Audius").Enabled);

        await rig.Main.SettingController.RevertGroupAsync(confirmed);
        Assert.All(rig.Main.SettingsVM.MusicProviders, provider => Assert.True(provider.Enabled));

        // 同一个音源说了两遍（叫法不同、要的也一样）只认头一个
        var twice = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("music_provider_enabled", """{"provider":"酷狗","enabled":false}"""),
            MakeReq("music_provider_enabled", """{"provider":"Kugou","enabled":false}"""),
        });
        var only = Assert.Single(twice.PendingConfirmGroup!.Items);
        Assert.EndsWith("(关)", only.NewValueText);
    }

    [Fact]
    public async Task ConfirmProsody_DoesNotRetargetDeletedHost()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();
        var customHost = new CharacterProfile
        {
            Id = "custom_review",
            DisplayName = "Custom host",
            IsCustom = true
        };
        rig.Main.Characters.Add(customHost);
        rig.Main.SwitchCharacterFromDj(customHost);
        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(
            [MakeReq("character_edge_prosody", """{"rate_pct":15}""")]);
        var group = Assert.IsType<ChatSettingActionGroup>(outcome.PendingConfirmGroup);

        rig.Main.SettingsVM.SelectedCharacter = customHost;
        await rig.Main.SettingsVM.DeleteCustomCharacterCommand.Execute().FirstAsync();
        var fallbackHost = rig.Main.SelectedCharacter;
        Assert.NotEqual(customHost.Id, fallbackHost.Id);
        var before = rig.Main.SettingsVM.GetVoiceProsodyOverride(fallbackHost.Id);

        await rig.Main.SettingController.ConfirmGroupAsync(group);

        Assert.False(Assert.Single(group.Items).WasApplied);
        Assert.NotEmpty(group.ErrorMessage);
        Assert.Equal(before, rig.Main.SettingsVM.GetVoiceProsodyOverride(fallbackHost.Id));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-3, 0)]
    public async Task UpdateVoiceProsody_CanResetCustomEdgePitchOrRateToZero(int pitchHz, int ratePct)
    {
        using var http = new HttpClient();
        var llm = new Mock<ILLMService>();
        var edge = new Mock<ITtsService>();
        edge.Setup(t => t.SynthesizeAsync(It.IsAny<TtsSynthesisRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[] { 1, 2, 3, 4 });
        using var router = new TtsRouterService(http, edgeTts: edge.Object);
        var dj = new DJService(llm.Object, router);
        dj.Initialize(new DJProfile
        {
            EdgePitchHz = 5,
            EdgeRatePct = 15,
            TtsConfig = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.Edge,
                EdgePitchHz = 5,
                EdgeRatePct = 15
            }
        });

        dj.UpdateVoiceProsody(pitchHz, ratePct);
        await dj.GenerateSpeechAsync("Test");

        edge.Verify(t => t.SynthesizeAsync(
            It.Is<TtsSynthesisRequest>(request => request.EdgePitchHz == pitchHz && request.EdgeRatePct == ratePct),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ==================== 5. 关键生命周期与回归验证 ====================

    [Fact]
    public async Task TtsDisableInChat_SilencesCurrentTurnImmediately_AndPreservesChatHistory()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        var capturedHistories = new List<int>();
        var turn = 0;
        rig.Llm.Setup(l => l.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string msg, List<ChatMessage> hist, CancellationToken _) =>
            {
                capturedHistories.Add(hist.Count);
                turn++;
                return turn switch
                {
                    1 => "你好呀，我是主播！[happy]",
                    2 => """好的，我先闭嘴，打字陪你聊。[calm] <cmd>{"action":"set_pref","changes":[{"key":"tts_enabled","value":false}]}</cmd>""",
                    _ => "我还记得刚才聊过的内容。[calm]"
                };
            });
        rig.Llm.Setup(l => l.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .Returns((string msg, List<ChatMessage> hist) =>
                rig.Llm.Object.ChatAsync(msg, hist, CancellationToken.None));

        // 第 1 轮：开启语音正常播报
        rig.Main.ChatVM.InputText = "打个招呼";
        await rig.Main.ChatVM.SendMessageCommand.Execute().FirstAsync();
        Assert.Equal(1, rig.PlayTtsCalls);

        // 第 2 轮：关闭语音 → 必须在 TTS 之前生效，当轮不播报！
        rig.Main.ChatVM.InputText = "把语音播报关了吧";
        await rig.Main.ChatVM.SendMessageCommand.Execute().FirstAsync();
        Assert.False(rig.Main.SettingsVM.TtsEnabled);
        Assert.False(rig.DjService.TtsEnabled);
        Assert.Equal(1, rig.PlayTtsCalls); // 绝不能嘴上念“好的我闭嘴了”！
        Assert.NotNull(rig.Main.ChatVM.Messages.Last().AppliedSettings);

        // 等待轻量持久化落盘，确保不会触发 CharacterSettingsChanged 清空历史
        await rig.Main.SettingsVM.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 第 3 轮：历史消息条数必须递增（System + 2轮×2 = 5），不能被重置为 1！
        rig.Main.ChatVM.InputText = "你还记得我刚才说了啥吗";
        await rig.Main.ChatVM.SendMessageCommand.Execute().FirstAsync();
        Assert.Equal(5, capturedHistories[2]);
    }

    [Fact]
    public async Task SetPrefInChat_DoesNotTriggerPlaySetHeuristicPatch_AndInjectsUpdatedSettingsContext()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        var capturedSystemPrompts = new List<string>();
        var callIndex = 0;
        rig.Llm.Setup(l => l.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, List<ChatMessage> hist, CancellationToken _) =>
            {
                capturedSystemPrompts.Add(hist[0].Content);
                callIndex++;
                return callIndex == 1
                    ? """好的，以后默认都编排 8 首歌！[happy] <cmd>{"action":"set_pref","changes":[{"key":"curated_set_size","value":8}]}</cmd>"""
                    : "现在默认就是 8 首哦！[happy]";
            });
        rig.Llm.Setup(l => l.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()))
            .Returns((string msg, List<ChatMessage> hist) =>
                rig.Llm.Object.ChatAsync(msg, hist, CancellationToken.None));

        // 1. 请求改默认编排首数（含“编排”“8 首”字眼），模型发 set_pref 后不得被启发式劫持去搜歌
        rig.Main.ChatVM.InputText = "以后每次给我编排 8 首";
        await rig.Main.ChatVM.SendMessageCommand.Execute().FirstAsync();

        Assert.Equal(8, rig.Main.SettingsVM.CuratedSetSize);
        Assert.Contains("curated_set_size=5", capturedSystemPrompts[0]);
        rig.Broker.Verify(b => b.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

        // 2. 下一轮对话的 system prompt 立即注入最新快照 curated_set_size=8
        rig.Main.ChatVM.InputText = "现在默认编排几首？";
        await rig.Main.ChatVM.SendMessageCommand.Execute().FirstAsync();
        Assert.Contains("curated_set_size=8", capturedSystemPrompts[1]);
    }

    [Fact]
    public async Task LowRiskPersist_DoesNotOverwriteUnsavedLlmDraftOnDisk()
    {
        var initialJson = """
        {
          "llm_provider": "openai",
          "llm_base_url": "https://persisted.example/v1",
          "llm_model": "persisted-model",
          "curated_set_size": 5
        }
        """;
        using var rig = new TestRig(_tempDir, initialJson);
        await rig.Main.LoadLocalStateAsync();

        // 模拟用户在设置页改了一半 LLM 表单但没点保存
        rig.Main.SettingsVM.BaseUrl = "https://unsaved-draft.example/v1";
        rig.Main.SettingsVM.Model = "unsaved-model";

        // DJ 修改默认编排首数触发 RequestUiStateSave()
        await rig.Main.SettingController.ProcessRequestsAsync(new[] { MakeReq("curated_set_size", "7") });
        await rig.Main.SettingsVM.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(rig.SettingsFile));
        Assert.Equal(7, doc.RootElement.GetProperty("curated_set_size").GetInt32());
        Assert.Equal("https://persisted.example/v1", doc.RootElement.GetProperty("llm_base_url").GetString());
        Assert.Equal("persisted-model", doc.RootElement.GetProperty("llm_model").GetString());
    }

    [Fact]
    public async Task MixedRiskTurn_SplitsLowAppliedAndConfirmPendingCleanly()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("volume", "45"),
            MakeReq("language", "\"en\""),
            MakeReq("weather_city", "\"火星\"")
        });

        Assert.NotNull(outcome.AppliedGroup);
        Assert.Single(outcome.AppliedGroup!.Items);
        Assert.Equal(0.45f, rig.Main.PlayerVM.Volume, precision: 2);

        Assert.NotNull(outcome.PendingConfirmGroup);
        Assert.Single(outcome.PendingConfirmGroup!.Items);
        Assert.Equal("zh", rig.Main.SettingsVM.SelectedLanguage);

        Assert.Single(outcome.Notices);
    }

    [Fact]
    public async Task ConfirmGroup_PartialApply_RevertDoesNotOverwriteUnchangedOrFailedItems()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        // 提案同时修改 close_action=exit 与 music_source_policy=quality
        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("close_action", "\"exit\""),
            MakeReq("music_source_policy", "\"quality\"")
        });
        Assert.NotNull(outcome.PendingConfirmGroup);
        Assert.Equal(2, outcome.PendingConfirmGroup!.Items.Count);

        // 在用户点确认前，用户自己在设置页把 music_source_policy 已经手动改成了 quality
        rig.Main.SettingsVM.SelectedMusicSourcePolicy = "quality";

        await rig.Main.SettingController.ConfirmGroupAsync(outcome.PendingConfirmGroup);
        Assert.Equal(ChatSettingGroupState.Applied, outcome.PendingConfirmGroup.State);
        Assert.True(outcome.PendingConfirmGroup.Items[0].WasApplied);
        Assert.False(outcome.PendingConfirmGroup.Items[1].WasApplied);
        Assert.Equal("exit", rig.Main.SettingsVM.CloseAction);
        Assert.Equal("quality", rig.Main.SettingsVM.SelectedMusicSourcePolicy);

        // 点击撤销：只应回滚 close_action -> tray，绝不能把用户自己改的 music_source_policy 误滚回 coverage
        await rig.Main.SettingController.RevertGroupAsync(outcome.PendingConfirmGroup);
        Assert.Equal(ChatSettingGroupState.Reverted, outcome.PendingConfirmGroup.State);
        Assert.Equal("tray", rig.Main.SettingsVM.CloseAction);
        Assert.Equal("quality", rig.Main.SettingsVM.SelectedMusicSourcePolicy);
    }

    [Fact]
    public async Task DisplayLine_UsesLocalizedPunctuationForZhAndEn()
    {
        using var rig = new TestRig(_tempDir);
        await rig.Main.LoadLocalStateAsync();

        var outcome = await rig.Main.SettingController.ProcessRequestsAsync(new[]
        {
            MakeReq("curated_set_size", "8")
        });
        var item = Assert.Single(outcome.AppliedGroup!.Items);

        AppLanguage.Apply("zh");
        item.RefreshLocalization();
        Assert.Contains("：", item.DisplayLine);

        AppLanguage.Apply("en");
        item.RefreshLocalization();
        Assert.DoesNotContain("：", item.DisplayLine);
        Assert.Contains(": ", item.DisplayLine);
    }
}
