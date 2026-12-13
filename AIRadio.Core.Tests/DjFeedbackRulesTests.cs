using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class DjFeedbackRulesTests
{
    [Fact]
    public void SongFeedback_ExcludesLiveStreamsAndPodcasts()
    {
        Assert.False(DjFeedbackRules.IsSong(null));
        Assert.False(DjFeedbackRules.IsSong(new Track { SourceId = "radio-browser:station" }));
        Assert.False(DjFeedbackRules.IsSong(new Track { ProviderMetadata = { ["is_live"] = "true" } }));
        Assert.False(DjFeedbackRules.IsSong(new Track { ProviderMetadata = { ["is_podcast"] = "true" } }));
        Assert.True(DjFeedbackRules.IsSong(new Track { SourceId = "local:song" }));
    }

    [Theory]
    [InlineData(MusicFeedbackAction.Calmer, false)]
    [InlineData(MusicFeedbackAction.Energetic, false)]
    [InlineData(MusicFeedbackAction.Dislike, true)]
    public void RadioWithQueuedTracks_OnlyDislikeInterrupts(MusicFeedbackAction action, bool expected)
        => Assert.Equal(expected, DjFeedbackRules.RequestsImmediateSkip(action, radioMode: true, hasQueuedTracks: true));

    [Theory]
    [InlineData(MusicFeedbackAction.Like, ListeningEventType.Like)]
    [InlineData(MusicFeedbackAction.Dislike, ListeningEventType.Dislike)]
    [InlineData(MusicFeedbackAction.Similar, ListeningEventType.Similar)]
    [InlineData(MusicFeedbackAction.Calmer, ListeningEventType.Calmer)]
    [InlineData(MusicFeedbackAction.Energetic, ListeningEventType.Energetic)]
    public void ProfileEventOf_MapsEveryAction(MusicFeedbackAction action, ListeningEventType expected)
        => Assert.Equal<ListeningEventType?>(expected, DjFeedbackRules.ProfileEventOf(action));

    [Theory]
    [InlineData(MusicFeedbackAction.Calmer, "calm")]
    [InlineData(MusicFeedbackAction.Energetic, "energetic")]
    [InlineData(MusicFeedbackAction.Like, null)]
    [InlineData(MusicFeedbackAction.Dislike, null)]
    [InlineData(MusicFeedbackAction.Similar, null)]
    public void MoodBiasOf_OnlyCalmerAndEnergeticChangeTheVibe(MusicFeedbackAction action, string? expected)
        => Assert.Equal(expected, DjFeedbackRules.MoodBiasOf(action));

    [Theory]
    [InlineData(MusicFeedbackAction.Dislike, true, true)]
    [InlineData(MusicFeedbackAction.Dislike, false, true)]      // 不喜欢总会切歌
    [InlineData(MusicFeedbackAction.Calmer, true, true)]
    [InlineData(MusicFeedbackAction.Energetic, true, true)]
    [InlineData(MusicFeedbackAction.Calmer, false, false)]      // 列表模式下只记偏好
    [InlineData(MusicFeedbackAction.Energetic, false, false)]
    [InlineData(MusicFeedbackAction.Like, true, false)]
    [InlineData(MusicFeedbackAction.Similar, true, false)]      // 不打断在播曲目
    public void RequestsImmediateSkip_DependsOnActionAndRadioMode(
        MusicFeedbackAction action, bool radioMode, bool expected)
        => Assert.Equal(expected, DjFeedbackRules.RequestsImmediateSkip(action, radioMode));
}
