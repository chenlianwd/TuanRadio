using System.Text.Json;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests.Android;

// 对话里改设置：哪些当场生效、哪些点了确认才生效、认不出的怎么办，以及撤销
public sealed class AndroidRadioHostDjSettingsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-");
    private readonly HttpClient _client = new();

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private async Task<AndroidRadioHost> CreateAsync()
    {
        var host = new AndroidRadioHost(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);
        await host.Ready;
        return host;
    }

    private static DjSettingChangeRequest Change(string key, string jsonValue)
        => new(key, JsonDocument.Parse(jsonValue).RootElement.Clone());

    // 回执组（或待确认组）里恰好一项
    private static ChatSettingActionItem Single(DjSettingExecutionOutcome outcome, ChatSettingGroupState expected = ChatSettingGroupState.Applied)
    {
        var group = expected == ChatSettingGroupState.Applied ? outcome.AppliedGroup : outcome.PendingConfirmGroup;
        Assert.NotNull(group);
        Assert.Equal(expected, group.State);
        return Assert.Single(group.Items);
    }

    // DJ 替身上的播报开关：让它记住设过的值
    private sealed class SpeechState
    {
        public bool Enabled = true;
    }

    private static SpeechState TrackSpeech(AndroidRadioHost host)
    {
        var state = new SpeechState();
        host.DjMock.SetupGet(dj => dj.TtsEnabled).Returns(() => state.Enabled);
        host.DjMock.Setup(dj => dj.SetTtsEnabled(It.IsAny<bool>())).Callback<bool>(value => state.Enabled = value);
        return state;
    }

    private void LetDjReply(AndroidRadioHost host, string reply)
        => host.DjMock.Setup(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reply);

    [Fact]
    public async Task Volume_IsAppliedAtOnce_AndCanBeUndone()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("volume", "30")]);

        Assert.Equal(30, host.MediaVolume.Percent);
        var item = Single(outcome);
        Assert.Equal("volume", item.Key);
        Assert.Equal("50%", item.OldValueText);
        Assert.Equal("30%", item.NewValueText);
        Assert.Empty(outcome.Notices);

        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup!);

        Assert.Equal(50, host.MediaVolume.Percent);
        Assert.Equal(ChatSettingGroupState.Reverted, outcome.AppliedGroup!.State);
        Assert.Contains("50%", outcome.AppliedGroup.Items[0].RevertedLine);
    }

    [Fact]
    public async Task Volume_RelativeStep_IsResolvedAgainstTheCurrentVolume()
    {
        using var host = await CreateAsync();
        host.MediaVolume.TrySetPercent(40);

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("volume", "\"+15\"")]);

        Assert.Equal(55, host.MediaVolume.Percent);
        Assert.Equal("55%", Single(outcome).NewValueText);
    }

    [Fact]
    public async Task Volume_SystemRefusesToChange_NoReceiptJustANotice()
    {
        using var host = await CreateAsync();
        host.MediaVolume.IsFixed = true;

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("volume", "30")]);

        Assert.Null(outcome.AppliedGroup);
        Assert.Equal(
            new[] { AppLanguage.T("系统不允许调节音量。", "The system doesn't allow changing the volume.") },
            outcome.Notices);
    }

    [Fact]
    public async Task RepeatMode_AcceptsSpokenAliases_AndUndoes()
    {
        using var host = await CreateAsync();
        var initial = host.Audio.RepeatMode;

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("repeat", "\"单曲循环\"")]);

        Assert.Equal("single", host.Audio.RepeatMode);
        Assert.Equal("single", Single(outcome).NewValue);

        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup!);

        Assert.Equal(initial, host.Audio.RepeatMode);
    }

    [Fact]
    public async Task Shuffle_FollowsTheChange_AndUndoes()
    {
        using var host = await CreateAsync();
        var initial = host.Audio.IsShuffled;

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("shuffle", "true")]);

        Assert.True(host.Audio.IsShuffled);
        Assert.Equal("is_shuffled", Single(outcome).Key);

        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup!);

        Assert.Equal(initial, host.Audio.IsShuffled);
    }

    [Fact]
    public async Task SleepTimer_StartsAndUndoes_AndTellsTheScreen()
    {
        using var host = await CreateAsync();
        // 电台页的「定时」芯片靠状态刷新换文案：改了定时要通知界面
        var updates = 0;
        host.StateUpdated += () => updates++;

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("sleep_timer", "\"30分钟\"")]);

        Assert.True(host.SleepTimer.IsActive);
        Assert.Equal(SleepTimerMode.Duration, host.SleepTimer.Mode);
        Assert.Equal(new DjSleepTimerValue(SleepTimerMode.Duration, 30), Single(outcome).NewValue);
        Assert.True(updates > 0);

        var afterApply = updates;
        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup!);

        Assert.False(host.SleepTimer.IsActive);
        Assert.True(updates > afterApply);
    }

    // 定时关掉以后撤销：不是回到「没定时」，是把剩下那段重新定上
    [Fact]
    public async Task SleepTimer_TurnedOff_UndoRestoresTheRemainingMinutes()
    {
        using var host = await CreateAsync();
        host.SleepTimer.StartDurationTimer(TimeSpan.FromMinutes(30));

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("sleep_timer", "\"off\"")]);
        Assert.False(host.SleepTimer.IsActive);

        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup!);

        Assert.True(host.SleepTimer.IsActive);
        Assert.Equal(SleepTimerMode.Duration, host.SleepTimer.Mode);
        Assert.InRange(host.SleepTimer.RemainingTime.TotalMinutes, 29, 30);
    }

    // 直播里的电台没有「播完这一首」
    [Fact]
    public async Task SleepTimer_EndOfTrackOnALiveStation_IsRefusedWithAReason()
    {
        using var host = await CreateAsync();
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.PlayTrack(new Track { Id = "radio-browser:x", SourceId = "radio-browser:x", Title = "直播" });
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("sleep_timer", "\"end_of_track\"")]);

        Assert.Null(outcome.AppliedGroup);
        Assert.Single(outcome.Notices);
        Assert.False(host.SleepTimer.IsActive);
    }

    [Fact]
    public async Task SpeechSwitch_FollowsTheChange_AndUndoes()
    {
        using var host = await CreateAsync();
        var speech = TrackSpeech(host);

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("tts", "false")]);

        Assert.False(speech.Enabled);
        Assert.False(host.SettingsStore.Current.TtsEnabled);

        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup!);

        Assert.True(speech.Enabled);
        Assert.True(host.SettingsStore.Current.TtsEnabled);
    }

    [Theory]
    [InlineData("\"1.4\"", 1.0f, 1.5f)]
    [InlineData("\"原速\"", 1.5f, 1.0f)]
    [InlineData("2", 1.0f, 2.0f)]
    [InlineData("\"0.75x\"", 1.0f, 0.75f)]
    public async Task PodcastRate_SnapsToOneOfTheSixSteps(string json, float initial, float expected)
    {
        using var host = await CreateAsync();
        host.Audio.SetPlaybackRate(initial);

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("podcast_rate", json)]);

        Assert.Equal(expected, host.Audio.PodcastPlaybackRate);
        Assert.Equal(expected, host.SettingsStore.Current.PodcastPlaybackRate);
        Assert.Single(outcome.AppliedGroup!.Items);
    }

    [Theory]
    [InlineData("\"5\"")]
    [InlineData("\"快一点\"")]
    public async Task PodcastRate_OutsideTheSteps_IsRejected(string json)
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("podcast_rate", json)]);

        Assert.Null(outcome.AppliedGroup);
        Assert.Single(outcome.Notices);
    }

    // 同一句话里既换配色又指定频谱：先换配色再落频谱，免得切入冬日圣诞时的默认频谱把它盖掉
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Appearance_SwitchesAtOnce_AndUndoesTogether(bool spectrumFirst)
    {
        using var host = await CreateAsync();
        DjSettingChangeRequest[] order = [Change("spectrum", "\"VFD\""), Change("palette", "\"christmas\"")];
        if (!spectrumFirst)
            Array.Reverse(order);

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("theme", "\"light\""), .. order]);

        var settings = host.SettingsStore.Current;
        Assert.Equal("light", host.ThemeMode);
        Assert.Equal("winter", settings.AccentPalette);
        Assert.Equal("vfd", settings.SpectrumStyle);
        Assert.Equal(
            new[] { "theme_mode", "accent_palette", "spectrum_style" },
            outcome.AppliedGroup!.Items.Select(item => item.Key));

        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup);

        Assert.Equal(AndroidThemeModes.Dark, host.ThemeMode);
        Assert.Equal("blue", settings.AccentPalette);
        Assert.Equal("bars", settings.SpectrumStyle);
    }

    [Fact]
    public async Task Palette_AcceptsTheNameInEitherLanguage_AndAnUnknownOneIsRejected()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("palette", "\"Nebula Neon\"")]);
        Assert.Equal("violet", host.SettingsStore.Current.AccentPalette);

        var rejected = await host.ProcessDjSettingRequestsAsync([Change("palette", "\"hot pink\"")]);
        Assert.Null(rejected.AppliedGroup);
        Assert.Single(rejected.Notices);
    }

    [Fact]
    public async Task SoundEffectsAndBackdrop_FollowTheChange_AndUndo()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("radio_fx", "false"), Change("starfield", "\"off\"")]);

        Assert.False(host.Audio.IsRadioSoundFxEnabled);
        Assert.False(host.SettingsStore.Current.RadioSoundFxEnabled);
        Assert.False(host.SettingsStore.Current.StarfieldEnabled);

        await host.RevertDjSettingGroupAsync(outcome.AppliedGroup!);

        Assert.True(host.Audio.IsRadioSoundFxEnabled);
        Assert.True(host.SettingsStore.Current.StarfieldEnabled);
    }

    [Fact]
    public async Task AskingForTheCurrentValue_ChangesNothingAndShowsNoReceipt()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("volume", "50")]);

        Assert.Null(outcome.AppliedGroup);
        Assert.Null(outcome.PendingConfirmGroup);
        Assert.Empty(outcome.Notices);
    }

    [Fact]
    public async Task UnregisteredKeys_AreNeverApplied()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync(
        [
            Change("curated_set_size", "8"),
            Change("llm_model", "\"gpt-5\""),
            Change("weather_city", "\"杭州\""),
        ]);

        Assert.Null(outcome.AppliedGroup);
        Assert.Null(outcome.PendingConfirmGroup);
        Assert.Single(outcome.Notices);
    }

    [Fact]
    public async Task UnreadableValue_IsRejected_TheOthersStillApply()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("podcast_playback_rate", "\"很快\""), Change("shuffle", "\"on\"")]);

        Assert.Equal(1.0f, host.Audio.PodcastPlaybackRate);
        Assert.True(host.Audio.IsShuffled);
        Assert.Equal("is_shuffled", Single(outcome).Key);
        Assert.Single(outcome.Notices);
    }

    // 音量的值没写对是另一回事：先不出提示，等调用方决定要不要按听众原话把音量补上
    [Fact]
    public async Task UnreadableVolumeValue_IsOnlyFlagged_TheOthersStillApply()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("volume", "\"很响\""), Change("shuffle", "\"on\"")]);

        Assert.Equal(50, host.MediaVolume.Percent);
        Assert.True(host.Audio.IsShuffled);
        Assert.Equal("is_shuffled", Single(outcome).Key);
        Assert.Empty(outcome.Notices);
        Assert.True(outcome.VolumeValueUnrecognized);
    }

    // 一项改不成有具体原因、另一项认不出：两样都列出来，具体原因在前
    [Fact]
    public async Task ARefusedSettingAndAnUnreadableOne_SayBoth()
    {
        using var host = await CreateAsync();
        host.MediaVolume.IsFixed = true;

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("curated_set_size", "8"), Change("volume", "30")]);

        Assert.Equal(
            new[]
            {
                AppLanguage.T("系统不允许调节音量。", "The system doesn't allow changing the volume."),
                AppLanguage.T(
                    "有些设置没法通过对话修改，请在界面上手动调整。",
                    "Some settings can't be changed from chat. Please change them on screen yourself."),
            },
            outcome.Notices);
    }

    // 同一个键一轮只认第一条，一轮至多三项
    [Fact]
    public async Task SameKeyTwice_OnlyTheFirstCounts_AndOnlyThreeItemsPerTurn()
    {
        using var host = await CreateAsync();
        TrackSpeech(host);

        var outcome = await host.ProcessDjSettingRequestsAsync(
        [
            Change("volume", "30"),
            Change("volume", "80"),
            Change("tts", "false"),
            Change("shuffle", "true"),
            Change("theme", "\"light\""),
        ]);

        Assert.Equal(30, host.MediaVolume.Percent);
        Assert.Equal(
            new[] { "volume", "tts_enabled", "is_shuffled" },
            outcome.AppliedGroup!.Items.Select(item => item.Key));
        Assert.True(host.Audio.IsShuffled);
        // 第四个不同的键排不进这一轮
        Assert.Equal(AndroidThemeModes.Dark, host.ThemeMode);
    }

    [Fact]
    public async Task Language_NeedsConfirmation_ThenApplies_AndUndoes()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("language", "\"en\"")]);

        var item = Single(outcome, ChatSettingGroupState.PendingConfirm);
        Assert.Equal("en", item.NewValue);
        Assert.Equal(LanguageModes.System, host.SettingsStore.Current.LanguageMode);
        Assert.Equal(0, host.LanguageRefreshCount);

        await host.ConfirmDjSettingGroupAsync(outcome.PendingConfirmGroup!);

        Assert.Equal(LanguageModes.En, host.SettingsStore.Current.LanguageMode);
        Assert.Equal(1, host.LanguageRefreshCount);
        Assert.Equal(ChatSettingGroupState.Applied, outcome.PendingConfirmGroup!.State);

        await host.RevertDjSettingGroupAsync(outcome.PendingConfirmGroup!);

        Assert.Equal(LanguageModes.System, host.SettingsStore.Current.LanguageMode);
        Assert.Equal(ChatSettingGroupState.Reverted, outcome.PendingConfirmGroup!.State);
    }

    // 一句话里既有当场生效的、又有要确认的：前者直接改，后者出提案，互不耽误
    [Fact]
    public async Task OneSentenceWithBothKinds_AppliesTheSafeOneAndAsksAboutTheOther()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("volume", "30"), Change("language", "\"en\"")]);

        Assert.Equal("volume", Single(outcome).Key);
        Assert.Equal("language", Single(outcome, ChatSettingGroupState.PendingConfirm).Key);
        Assert.Equal(30, host.MediaVolume.Percent);
        Assert.Equal(LanguageModes.System, host.SettingsStore.Current.LanguageMode);
    }

    // 提案挂着的这段时间里，听众已经在别处把它改了：确认时现读，发现已是目标值就不算改过
    [Fact]
    public async Task Confirm_RereadsTheCurrentValue_AndDropsItemsAlreadyChangedElsewhere()
    {
        using var host = await CreateAsync();
        Assert.True(host.SettingsStore.Current.ChatLearningEnabled);

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("chat_learning_enabled", "false")]);
        var group = outcome.PendingConfirmGroup!;
        await host.SetChatLearningAsync(false);

        await host.ConfirmDjSettingGroupAsync(group);

        Assert.Equal(ChatSettingGroupState.Cancelled, group.State);
        Assert.All(group.Items, item => Assert.False(item.WasApplied));
        Assert.False(group.HasError);
    }

    [Fact]
    public async Task Cancel_LeavesEverythingAlone()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("listener_profile_enabled", "false")]);
        var group = outcome.PendingConfirmGroup!;

        host.CancelDjSettingGroup(group);

        Assert.Equal(ChatSettingGroupState.Cancelled, group.State);
        Assert.True(host.SettingsStore.Current.ListeningProfileEnabled);
        // 取消以后按钮都不再起作用
        host.CancelDjSettingGroup(group);
        await host.ConfirmDjSettingGroupAsync(group);
        Assert.True(host.SettingsStore.Current.ListeningProfileEnabled);
    }

    [Fact]
    public async Task SourcePolicy_NeedsConfirmation()
    {
        using var host = await CreateAsync();
        Assert.Equal(MusicSourcePolicy.Coverage, host.SourcePolicy);

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("music_source_policy", "\"稳定优先\"")]);
        Assert.Equal(MusicSourcePolicy.Coverage, host.SourcePolicy);

        await host.ConfirmDjSettingGroupAsync(outcome.PendingConfirmGroup!);

        Assert.Equal(MusicSourcePolicy.Stability, host.SourcePolicy);
        Assert.Equal("stability", host.SettingsStore.Current.MusicSourcePolicy);
    }

    [Fact]
    public async Task MusicSource_NeedsConfirmation_ThenTogglesAndUndoes()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("music_provider_enabled", """{"provider":"audius","enabled":false}""")]);
        var group = outcome.PendingConfirmGroup!;
        Assert.True(host.MusicBroker.IsProviderEnabled("audius"));

        await host.ConfirmDjSettingGroupAsync(group);
        Assert.False(host.MusicBroker.IsProviderEnabled("audius"));

        await host.RevertDjSettingGroupAsync(group);
        Assert.True(host.MusicBroker.IsProviderEnabled("audius"));
    }

    // 模型按界面上的叫法写音源（「本地曲库」「Local Library」「local」）：与桌面端一样认
    [Theory]
    [InlineData("""{"provider":"本地曲库","enabled":false}""")]
    [InlineData("""{"provider":"Local Library","enabled":false}""")]
    [InlineData("""{"provider":"local","enabled":false}""")]
    public async Task MusicSource_CanBeNamedTheWayTheScreenCallsIt(string json)
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("music_provider_enabled", json)]);

        await host.ConfirmDjSettingGroupAsync(outcome.PendingConfirmGroup!);
        Assert.False(host.MusicBroker.IsProviderEnabled("local"));
    }

    [Fact]
    public async Task MusicSource_NobodyIsCalledThat_IsRejected()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("music_provider_enabled", """{"provider":"不存在的音源","enabled":false}""")]);

        Assert.Null(outcome.PendingConfirmGroup);
        Assert.Single(outcome.Notices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplaceOnlySource_ConfirmAndUndoInEitherOrder(bool enableFirst)
    {
        using var host = await CreateAsync();
        foreach (var source in host.GetMusicSources().Where(s => s.Enabled &&
                     !s.Descriptor.Id.Equals("audius", StringComparison.OrdinalIgnoreCase)))
            Assert.Null(await host.SetMusicSourceEnabledAsync(source.Descriptor.Id, false));

        var off = Change("music_provider_enabled", """{"provider":"audius","enabled":false}""");
        var on = Change("music_provider_enabled", """{"provider":"jamendo","enabled":true}""");
        var outcome = await host.ProcessDjSettingRequestsAsync(enableFirst ? [on, off] : [off, on]);
        var group = outcome.PendingConfirmGroup!;
        Assert.Equal(2, group.Items.Count);
        await host.ConfirmDjSettingGroupAsync(group);
        Assert.Empty(group.ErrorMessage);
        Assert.Equal("jamendo", Assert.Single(host.GetMusicSources(), s => s.Enabled).Descriptor.Id, ignoreCase: true);
        await host.RevertDjSettingGroupAsync(group);
        Assert.Empty(group.ErrorMessage);
        Assert.Equal("audius", Assert.Single(host.GetMusicSources(), s => s.Enabled).Descriptor.Id, ignoreCase: true);
    }

    [Fact]
    public async Task ProviderToggles_RecheckRemainingSourcesBeforeApplyingAnyDisable()
    {
        using var host = await CreateAsync();
        var both = await host.ProcessDjSettingRequestsAsync([
            Change("music_provider_enabled", """{"provider":"audius","enabled":false}"""),
            Change("music_provider_enabled", """{"provider":"jamendo","enabled":false}""")]);
        foreach (var source in host.GetMusicSources().Where(s => s.Enabled &&
                     s.Descriptor.Id.ToLowerInvariant() is not ("audius" or "jamendo")))
            Assert.Null(await host.SetMusicSourceEnabledAsync(source.Descriptor.Id, false));
        var group = both.PendingConfirmGroup!;
        await host.ConfirmDjSettingGroupAsync(group);
        Assert.NotEmpty(group.ErrorMessage);
        Assert.Equal(ChatSettingGroupState.PendingConfirm, group.State);
        Assert.Equal(2, host.GetMusicSources().Count(s => s.Enabled));
    }

    // 最后一个开着的音源关不掉：确认了也不改，卡片留着并说明原因
    [Fact]
    public async Task MusicSource_TheLastOneStaysOn_EvenIfConfirmed()
    {
        using var host = await CreateAsync();
        // 音源编号的大小写以音源自己的登记为准
        foreach (var id in host.GetMusicSources().Select(source => source.Descriptor.Id)
                     .Where(id => !string.Equals(id, "audius", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Null(await host.SetMusicSourceEnabledAsync(id, false));
        }

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("music_provider_enabled", """{"provider":"audius","enabled":false}""")]);
        await host.ConfirmDjSettingGroupAsync(outcome.PendingConfirmGroup!);

        Assert.True(host.MusicBroker.IsProviderEnabled("audius"));
        Assert.Equal(ChatSettingGroupState.PendingConfirm, outcome.PendingConfirmGroup!.State);
        Assert.False(string.IsNullOrEmpty(outcome.PendingConfirmGroup.ErrorMessage));
    }

    [Fact]
    public async Task LocalChatLearningOff_WarnsBeforeClearingAndCanBeCancelled()
    {
        using var host = await CreateAsync();
        await host.SendChatAsync("关闭聊天学习");
        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Contains("撤销只能恢复开关", Assert.Single(reply.SettingNotices!));
        host.CancelDjSettingGroup(reply.PendingSettings!);
        Assert.True(host.SettingsStore.Current.ChatLearningEnabled);
    }

    [Fact]
    public async Task LocalHostSwitch_ProposesNextHostAndSupportsCancelConfirmUndo()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        await host.SendChatAsync("帮我换一位主播");
        var first = host.GetChatMessagesSnapshot()[^1].PendingSettings!;
        Assert.Equal("hiyori", Assert.Single(first.Items).NewValue);
        Assert.Equal("haru", host.CurrentCharacterId);
        host.CancelDjSettingGroup(first);
        Assert.Equal("haru", host.CurrentCharacterId);
        Assert.Equal(ChatSettingGroupState.Cancelled, first.State);

        await host.SendChatAsync("把主播换成Aster");
        var second = host.GetChatMessagesSnapshot()[^1].PendingSettings!;
        await host.ConfirmDjSettingGroupAsync(second);
        Assert.Equal("hiyori", host.CurrentCharacterId);
        await host.RevertDjSettingGroupAsync(second);
        Assert.Equal("haru", host.CurrentCharacterId);
        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Host_CanBeNamedByIdOrDisplayName_NeedsConfirmation_AndUndoes()
    {
        using var host = await CreateAsync();
        Assert.Equal("haru", host.CurrentCharacterId);

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("character_id", "\"Aster\"")]);
        Assert.Equal("hiyori", Single(outcome, ChatSettingGroupState.PendingConfirm).NewValue);
        Assert.Equal("haru", host.CurrentCharacterId);

        await host.ConfirmDjSettingGroupAsync(outcome.PendingConfirmGroup!);
        Assert.Equal("hiyori", host.CurrentCharacterId);

        await host.RevertDjSettingGroupAsync(outcome.PendingConfirmGroup!);
        Assert.Equal("haru", host.CurrentCharacterId);
    }

    [Fact]
    public async Task Host_NobodyIsCalledThat_IsRejected()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("character_id", "\"周杰伦\"")]);

        Assert.Null(outcome.PendingConfirmGroup);
        Assert.Single(outcome.Notices);
        Assert.Equal("haru", host.CurrentCharacterId);
    }

    [Fact]
    public async Task CatalogListsOnlyWhatThisPlatformCanChange_AndTheSummaryReflectsCurrentValues()
    {
        var catalog = AndroidRadioHost.BuildDjSettingCatalog();
        foreach (var key in new[]
                 {
                     "volume", "repeat_mode", "is_shuffled", "sleep_timer", "tts_enabled", "podcast_playback_rate",
                     "theme_mode", "accent_palette", "spectrum_style", "enable_starfield", "radio_sound_fx_enabled",
                 })
            Assert.Contains($"{key} (", catalog);
        foreach (var key in new[] { "character_id", "language", "listener_profile_enabled", "chat_learning_enabled", "music_source_policy", "music_provider_enabled" })
            Assert.Contains($"{key} (", catalog);
        // 这个平台上没有的、或者有意不给对话改的
        foreach (var absent in new[] { "curated_set_size", "weather_city", "compact_mode", "close_action", "open_subsonic_quality", "sleep_timer_close_app" })
            Assert.DoesNotContain(absent, catalog);

        using var host = await CreateAsync();
        host.MediaVolume.TrySetPercent(40);
        var summary = host.BuildDjSettingsSummary();
        Assert.Contains("volume=40%", summary);
        Assert.Contains("accent_palette=blue", summary);
        Assert.Contains("language=system", summary);
        Assert.Contains("music_source_policy=coverage", summary);
        Assert.Contains("host=Lumen (available: Lumen/", summary);
    }

    // ─── 经对话入口：回执挂在 DJ 那句回复下面 ───

    private const string SetVolume30 = "<cmd>{\"action\":\"set_pref\",\"changes\":[{\"key\":\"volume\",\"value\":30}]}</cmd>";

    // 配了模型时，整句正好是口令的在问模型之前就已经落实（见 WithAModel_APlainSettingCommand… 那几条），
    // 模型漏发以后的音量兜底只剩口令规则不认的长句（超过 60 字）才走得到：那几条用例用这一句
    private static string LongVolumeLouder => new string('啊', 58) + "，声音大一点";

    [Fact]
    public async Task ChatReply_WithASettingChange_CarriesTheReceiptUnderTheReply()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的，声音调小了。" + SetVolume30);

        await host.SendChatAsync("声音有点大");

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal(MessageRole.Assistant, reply.Role);
        Assert.Equal("好的，声音调小了。", reply.Content);
        Assert.Equal(30, host.MediaVolume.Percent);
        var item = Assert.Single(reply.AppliedSettings!.Items);
        Assert.Equal("volume", item.Key);
        Assert.Equal("50%", item.OldValueText);
        Assert.Equal("30%", item.NewValueText);
        Assert.False(reply.HasPendingSettings);
        Assert.False(reply.HasSettingNotices);
    }

    // 关掉播报的那一句不该再念出来：设置先落实，再决定这句回复读不读
    [Fact]
    public async Task TurningSpeechOff_TakesEffectBeforeTheReplyWouldBeRead()
    {
        using var host = await CreateAsync();
        var speech = TrackSpeech(host);
        host.IsAiConfigured = true;
        LetDjReply(host, "好，那我安静点。" +
            "<cmd>{\"action\":\"set_pref\",\"changes\":[{\"key\":\"tts_enabled\",\"value\":false}]}</cmd>");

        await host.SendChatAsync("别出声了");

        Assert.False(speech.Enabled);
        Assert.Empty(host.SpokenForTest);
    }

    [Fact]
    public async Task TurningSpeechOn_ThatSameReplyIsReadOut()
    {
        using var host = await CreateAsync();
        var speech = TrackSpeech(host);
        speech.Enabled = false;
        host.IsAiConfigured = true;
        LetDjReply(host, "好，我来说话。" +
            "<cmd>{\"action\":\"set_pref\",\"changes\":[{\"key\":\"tts_enabled\",\"value\":true}]}</cmd>");

        await host.SendChatAsync("开口说话吧");

        Assert.True(speech.Enabled);
        Assert.Equal(["好，我来说话。"], host.SpokenForTest);
    }

    // 轻量模型口头答应了却没发设置块：按听众原话补执行，同样给一条能撤销的回执
    // （整句口令轮不到这里，见 LongVolumeLouder 的说明）
    [Fact]
    public async Task ReplyClaimsAVolumeChangeButSentNoSettingBlock_TheChangeIsStillMadeWithAReceipt()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的，已经帮你把音量调大了");

        await host.SendChatAsync(LongVolumeLouder);

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal(65, host.MediaVolume.Percent);
        var item = Assert.Single(reply.AppliedSettings!.Items);
        Assert.Equal("volume", item.Key);
        Assert.Equal("65%", item.NewValueText);
    }

    // 回复只有一个设置块、没有话：气泡里就只有那条回执
    [Fact]
    public async Task ReplyWithOnlyASettingBlock_StillShowsTheReceipt()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, SetVolume30);

        await host.SendChatAsync("声音有点大");

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal(MessageRole.Assistant, reply.Role);
        Assert.Equal(string.Empty, reply.Content);
        Assert.True(reply.HasAppliedSettings);
        Assert.Empty(host.SpokenForTest);
    }

    // 没配大模型：几句常用的设置口令照样能改，不用先去配置，气泡里带着能撤销的回执
    [Fact]
    public async Task WithoutAModel_PlainSettingCommandsStillWork_AndCarryAReceipt()
    {
        using var host = await CreateAsync();
        var speech = TrackSpeech(host);
        Assert.False(host.IsAiConfigured);

        await host.SendChatAsync("音量调到30，定时30分钟");

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal(MessageRole.Assistant, reply.Role);
        Assert.Equal("好，已经调好了。", reply.Content);
        Assert.Equal(30, host.MediaVolume.Percent);
        Assert.True(host.SleepTimer.IsActive);
        Assert.Equal(["volume", "sleep_timer"], reply.AppliedSettings!.Items.Select(item => item.Key).ToArray());
        Assert.Equal(["好，已经调好了。"], host.SpokenForTest);
        // 电台页主播那一句也跟着换
        Assert.Equal("好，已经调好了。", host.LastDjLine);
        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        await host.RevertDjSettingGroupAsync(reply.AppliedSettings!);

        Assert.Equal(50, host.MediaVolume.Percent);
        Assert.False(host.SleepTimer.IsActive);
    }

    [Theory]
    [InlineData("单曲循环", "single")]
    [InlineData("别循环了", "none")]
    public async Task WithoutAModel_LoopCommandsChangeTheRepeatMode(string text, string expected)
    {
        using var host = await CreateAsync();

        await host.SendChatAsync(text);

        Assert.Equal(expected, host.Audio.RepeatMode);
        Assert.True(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);
    }

    [Fact]
    public async Task WithoutAModel_RelativeVolumeStartsFromTheCurrentVolume()
    {
        using var host = await CreateAsync();
        host.MediaVolume.TrySetPercent(40);

        await host.SendChatAsync("声音大一点");

        Assert.Equal(55, host.MediaVolume.Percent);
    }

    [Fact]
    public async Task WithoutAModel_ShuffleAndThemeCommandsWork()
    {
        using var host = await CreateAsync();

        await host.SendChatAsync("随机播放");
        Assert.True(host.Audio.IsShuffled);

        await host.SendChatAsync("深色模式");
        Assert.Equal(AndroidThemeModes.Dark, AndroidThemeModes.Resolve(host.SettingsStore.Current));
    }

    // 已经就是这样的：不改，也说清楚
    [Fact]
    public async Task WithoutAModel_ACommandThatChangesNothing_SaysSo()
    {
        using var host = await CreateAsync();
        host.MediaVolume.TrySetPercent(30);

        await host.SendChatAsync("音量调到30");

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal("现在本来就是这样的。", reply.Content);
        Assert.False(reply.HasAppliedSettings);
        Assert.Equal(30, host.MediaVolume.Percent);
    }

    // 系统不让改（比如音量被固定住）：本地口令也改不了，回复下面要讲清楚原因
    [Fact]
    public async Task WithoutAModel_ACommandTheSystemRefuses_SaysSoUnderTheReply()
    {
        using var host = await CreateAsync();
        host.MediaVolume.IsFixed = true;

        await host.SendChatAsync("音量调到30");

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal("这项设置没改成。", reply.Content);
        Assert.False(reply.HasAppliedSettings);
        Assert.Equal(["系统不允许调节音量。"], reply.SettingNotices!);
        Assert.Equal(50, host.MediaVolume.Percent);
    }

    // 不是在改设置的话不碰：没配大模型时照旧提示去配置
    [Fact]
    public async Task WithoutAModel_AQuestionOrARequestForSongsDoesNotTouchSettings()
    {
        using var host = await CreateAsync();
        host.MediaVolume.TrySetPercent(30);

        await host.SendChatAsync("能不能单曲循环");
        Assert.Contains("尚未配置", host.GetChatMessagesSnapshot()[^1].Content);
        Assert.NotEqual("single", host.Audio.RepeatMode);

        await host.SendChatAsync("推荐几首有点吵的歌");
        Assert.Equal(30, host.MediaVolume.Percent);
        Assert.False(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);

        // 在点歌的句子里不改设置：歌照旧去点，「声音大一点」那半句不认
        await host.SendChatAsync("我想听周杰伦的歌，声音大一点");
        Assert.Equal(30, host.MediaVolume.Percent);
        Assert.False(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);
    }

    // 模型调用失败时本地口令也接一手
    [Fact]
    public async Task WhenTheModelFails_PlainSettingCommandsStillWork()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        host.DjMock.Setup(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);
        host.DjMock.SetupGet(dj => dj.LastChatFailure)
            .Returns(new ApiFailureInfo(ApiFailureKind.Network, "网络错误", "detail", "hint"));

        await host.SendChatAsync("音量调到30");

        Assert.Equal(30, host.MediaVolume.Percent);
        Assert.True(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);
    }

    // 配了大模型也一样：整句正好是口令的直接落实，不去问模型——免费向导默认的轻量模型
    // 常口头答应「已设置」却漏发设置块，真机上说了两遍循环都没变
    [Fact]
    public async Task WithAModel_APlainSettingCommandIsHandledWithoutAskingTheModel()
    {
        using var host = await CreateAsync();
        TrackSpeech(host);
        host.IsAiConfigured = true;
        LetDjReply(host, "好的，已经为您设置为单曲循环播放。");
        var before = host.Audio.RepeatMode;

        await host.SendChatAsync("把循环模式改成单曲循环");

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal("single", host.Audio.RepeatMode);
        Assert.Equal(MessageRole.Assistant, reply.Role);
        Assert.Equal("好，已经调好了。", reply.Content);
        Assert.Equal("repeat_mode", Assert.Single(reply.AppliedSettings!.Items).Key);
        Assert.Equal(["好，已经调好了。"], host.SpokenForTest);
        Assert.Equal("好，已经调好了。", host.LastDjLine);
        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        await host.RevertDjSettingGroupAsync(reply.AppliedSettings!);
        Assert.Equal(before, host.Audio.RepeatMode);
    }

    // 配了模型时，不是整句口令的照旧交给模型：「能不能…」是商量口气，不改
    [Fact]
    public async Task WithAModel_APhraseThatIsNotAPlainCommandStillGoesToTheModel()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的。");
        var before = host.Audio.RepeatMode;

        await host.SendChatAsync("能不能把循环模式改成单曲循环");

        Assert.Equal(before, host.Audio.RepeatMode);
        Assert.Equal("好的。", host.GetChatMessagesSnapshot()[^1].Content);
        Assert.False(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);
        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // 配了模型时，点歌兼调音量的句子：歌照点，DJ 嘴上说调了音量也不动音量
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithAModel_ASongRequestThatMentionsVolume_PlaysTheSongButLeavesTheVolumeAlone(bool explicitChange)
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        const string djLine = "好的，我已经将音量调高了一些。现在为您播放周杰伦的歌。";
        LetDjReply(host, explicitChange ? djLine + SetVolume30 : djLine);

        await host.SendChatAsync("我想听周杰伦的歌，声音大一点");

        var sent = await host.CommandSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DjPlaybackAction.PlaySet, sent.Command.Action);
        Assert.Equal(50, host.MediaVolume.Percent);
        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.False(reply.HasAppliedSettings);
        Assert.Equal("好的，音量保持不变。现在为您播放周杰伦的歌。", reply.Content);
    }

    // 没改成的时候：DJ 多半已经在上面说了「调好了」，回复下面要讲清楚实际没生效
    [Fact]
    public async Task ReplyWithAnUnsupportedSetting_SaysSoUnderTheReply()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的，以后每次编 8 首。" +
            "<cmd>{\"action\":\"set_pref\",\"changes\":[{\"key\":\"curated_set_size\",\"value\":8}]}</cmd>");

        await host.SendChatAsync("以后每次编 8 首");

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.False(reply.HasAppliedSettings);
        Assert.Single(reply.SettingNotices!);
    }

    // 确认时记下的是它实际改掉的那个值：提案挂着的时候听众在设置页改过，撤销要回到那一次
    [Fact]
    public async Task Confirm_RecordsTheValueItActuallyReplaced()
    {
        using var host = await CreateAsync();

        var outcome = await host.ProcessDjSettingRequestsAsync([Change("language", "\"en\"")]);
        var group = outcome.PendingConfirmGroup!;
        await host.SetLanguageModeAsync(LanguageModes.Zh);

        await host.ConfirmDjSettingGroupAsync(group);
        Assert.Equal("zh", group.Items[0].PreviousValue);

        await host.RevertDjSettingGroupAsync(group);
        Assert.Equal(LanguageModes.Zh, host.SettingsStore.Current.LanguageMode);
    }

    // 撤销没成（比如系统这时候不让调音量）：回执留着，说明原因，不说「已撤销」
    [Fact]
    public async Task UndoThatFails_KeepsTheReceiptAndSaysSo()
    {
        using var host = await CreateAsync();
        var outcome = await host.ProcessDjSettingRequestsAsync([Change("volume", "30")]);
        var group = outcome.AppliedGroup!;
        host.MediaVolume.IsFixed = true;

        await host.RevertDjSettingGroupAsync(group);

        Assert.Equal(ChatSettingGroupState.Applied, group.State);
        Assert.True(group.HasError);
        Assert.Equal(30, host.MediaVolume.Percent);
    }

    // 听众像是在提要求、DJ 却没说调过：不替它调
    [Fact]
    public async Task ReplyDoesNotClaimAChange_NothingHappensEvenIfTheListenerAsked()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的，想听大点声的话按手机音量键就好");

        await host.SendChatAsync(LongVolumeLouder);

        Assert.Equal(50, host.MediaVolume.Percent);
        Assert.False(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);
    }

    // 常见的音量说法（音量调大 / 调小一点、带着客气话的静音）：配没配模型都直接生效，回执能撤销
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommonVolumeWords_ApplyWithOrWithoutAModel_AndCanBeUndone(bool withModel)
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = withModel;

        foreach (var (text, expected) in new[] { ("音量调小一点", 35), ("音量调大一点", 65), ("帮我静音", 0) })
        {
            await host.SendChatAsync(text);

            var reply = host.GetChatMessagesSnapshot()[^1];
            Assert.Equal(expected, host.MediaVolume.Percent);
            Assert.Equal("volume", Assert.Single(reply.AppliedSettings!.Items).Key);
            await host.RevertDjSettingGroupAsync(reply.AppliedSettings!);
            Assert.Equal(50, host.MediaVolume.Percent);
        }

        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("请问音量最大会伤耳朵吗？")]
    [InlineData("我觉得音量拉满太吵了")]
    [InlineData("音量调到最大？。")]
    public async Task VolumeQuestionOrComment_BlocksBothClaimAndSettingBlock(string text)
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        host.MediaVolume.TrySetPercent(3);
        foreach (var block in new[] { "", SetVolume30 })
        {
            LetDjReply(host, "好的，音量拉满了。" + block);
            await host.SendChatAsync(text);
            Assert.Equal(3, host.MediaVolume.Percent);
            Assert.False(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);
        }
    }

    // 带着问号的话、评价现在音量的话交给模型，DJ 顺着答应「拉满了」「挺合适」：音量不动，也没有回执
    // （真机上音量 3% 时说「音量调到最大？」被调到最大）
    [Fact]
    public async Task WithAModel_AQuestionAboutVolume_IsLeftAloneEvenIfTheDjSaysItMaxedOut()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        host.MediaVolume.TrySetPercent(3);
        LetDjReply(host, "好的，音量拉满了。");

        await host.SendChatAsync("音量调到最大？");

        Assert.Equal(3, host.MediaVolume.Percent);
        Assert.False(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);

        LetDjReply(host, "好的，这个音量挺合适的。");
        await host.SendChatAsync("音量调得真合适");

        Assert.Equal(3, host.MediaVolume.Percent);
        Assert.False(host.GetChatMessagesSnapshot()[^1].HasAppliedSettings);
        // 明确的调音量指令照旧补执行
        LetDjReply(host, "好的，已经帮你把音量调大了。");
        await host.SendChatAsync("能不能把音量调大一点？");

        Assert.Equal(18, host.MediaVolume.Percent);
        Assert.Equal("volume", Assert.Single(host.GetChatMessagesSnapshot()[^1].AppliedSettings!.Items).Key);
        host.DjMock.Verify(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    // 设置块与口头声称都有：只按设置块改一次
    [Fact]
    public async Task ReplyWithASettingBlock_DoesNotAddASecondVolumeChange()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的，已经帮你把音量调大了。" + SetVolume30);

        await host.SendChatAsync(LongVolumeLouder);

        Assert.Equal(30, host.MediaVolume.Percent);
        Assert.Single(host.GetChatMessagesSnapshot()[^1].AppliedSettings!.Items);
    }

    private const string SetVolumeUnreadable =
        "<cmd>{\"action\":\"set_pref\",\"changes\":[{\"key\":\"volume\",\"value\":\"很响\"}]}</cmd>";

    // 音量的值模型没写对、但回复里声称调过了：按听众原话补上，不再同时提示「没法通过对话修改」
    [Fact]
    public async Task ReplyWithAnUnreadableVolumeValue_TheFallbackAppliesItWithoutANotice()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的，已经帮你把音量调大了。" + SetVolumeUnreadable);

        await host.SendChatAsync(LongVolumeLouder);

        var reply = host.GetChatMessagesSnapshot()[^1];
        Assert.Equal(65, host.MediaVolume.Percent);
        Assert.Equal("volume", Assert.Single(reply.AppliedSettings!.Items).Key);
        Assert.True(reply.SettingNotices is null or { Count: 0 });
    }

    // 没声称调过、值又认不出：不补，回复下面照旧说明没改成
    [Fact]
    public async Task ReplyWithAnUnreadableVolumeValue_AndNoClaim_SaysItCouldNotChange()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        LetDjReply(host, "好的。" + SetVolumeUnreadable);

        await host.SendChatAsync("今天过得怎么样");

        Assert.Equal(50, host.MediaVolume.Percent);
        Assert.Single(host.GetChatMessagesSnapshot()[^1].SettingNotices!);
    }

    // 音量的值没写对、同一轮里另一项也改不成：原因照列，后面再补一句通用的——音量没调成这件事不能被吞掉
    [Fact]
    public async Task ReplyWithAnUnreadableVolumeValue_AndAnotherRefusal_SaysBoth()
    {
        using var host = await CreateAsync();
        host.IsAiConfigured = true;
        var opened = new TaskCompletionSource<PlaybackMediaRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Setup(e => e.OpenAndPlay(It.IsAny<PlaybackMediaRequest>())).Callback<PlaybackMediaRequest>(r => opened.TrySetResult(r));
        host.Audio.PlayTrack(new Track { Id = "radio-browser:x", SourceId = "radio-browser:x", Title = "直播" });
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        LetDjReply(host, "好的，音量调大了，定时播完这首。" +
            "<cmd>{\"action\":\"set_pref\",\"changes\":[{\"key\":\"volume\",\"value\":\"很响\"},{\"key\":\"sleep_timer\",\"value\":\"end_of_track\"}]}</cmd>");

        await host.SendChatAsync("今天过得怎么样");

        var notices = host.GetChatMessagesSnapshot()[^1].SettingNotices!;
        Assert.Equal(2, notices.Count);
        Assert.Equal(
            AppLanguage.T(
                "有些设置没法通过对话修改，请在界面上手动调整。",
                "Some settings can't be changed from chat. Please change them on screen yourself."),
            notices[1]);
    }

    [Fact]
    public async Task MusicSource_TurningOneBackOn_NeedsConfirmationToo()
    {
        using var host = await CreateAsync();
        Assert.Null(await host.SetMusicSourceEnabledAsync("audius", false));

        var outcome = await host.ProcessDjSettingRequestsAsync(
            [Change("music_provider_enabled", """{"provider":"audius","enabled":true}""")]);
        Assert.False(host.MusicBroker.IsProviderEnabled("audius"));

        await host.ConfirmDjSettingGroupAsync(outcome.PendingConfirmGroup!);

        Assert.True(host.MusicBroker.IsProviderEnabled("audius"));
    }

    // 一句话里关一个音源、开另一个：卡片上两项都列出。取消都不变，确认后两项都生效，撤销都恢复；
    // 同一个音源说了两遍只认头一个（见本条末尾）
    [Fact]
    public async Task TwoDifferentSourcesInOneTurn_AreBothProposed_ConfirmAndUndoCoverBoth()
    {
        using var host = await CreateAsync();
        Assert.Null(await host.SetMusicSourceEnabledAsync("jamendo", false));
        // 音源编号的大小写以音源自己的登记为准
        static (string Id, bool Enabled) Toggle(ChatSettingActionItem item)
        {
            var (id, enabled) = Assert.IsType<ProviderToggleValue>(item.NewValue);
            return (id.ToLowerInvariant(), enabled);
        }

        DjSettingChangeRequest[] both =
        [
            Change("music_provider_enabled", """{"provider":"audius","enabled":false}"""),
            Change("music_provider_enabled", """{"provider":"jamendo","enabled":true}"""),
        ];

        var cancelled = await host.ProcessDjSettingRequestsAsync(both);
        var group = cancelled.PendingConfirmGroup!;
        Assert.Equal(new[] { ("audius", false), ("jamendo", true) }, group.Items.Select(Toggle).ToArray());
        host.CancelDjSettingGroup(group);
        Assert.True(host.MusicBroker.IsProviderEnabled("audius"));
        Assert.False(host.MusicBroker.IsProviderEnabled("jamendo"));

        var outcome = await host.ProcessDjSettingRequestsAsync(both);
        group = outcome.PendingConfirmGroup!;
        await host.ConfirmDjSettingGroupAsync(group);
        Assert.False(host.MusicBroker.IsProviderEnabled("audius"));
        Assert.True(host.MusicBroker.IsProviderEnabled("jamendo"));

        await host.RevertDjSettingGroupAsync(group);
        Assert.True(host.MusicBroker.IsProviderEnabled("audius"));
        Assert.False(host.MusicBroker.IsProviderEnabled("jamendo"));

        // 同一个音源说了两遍（叫法不同、要的也一样）只认头一个
        var twice = await host.ProcessDjSettingRequestsAsync(
        [
            Change("music_provider_enabled", """{"provider":"本地曲库","enabled":false}"""),
            Change("music_provider_enabled", """{"provider":"local","enabled":false}"""),
        ]);
        Assert.Equal(("local", false), Toggle(Assert.Single(twice.PendingConfirmGroup!.Items)));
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
