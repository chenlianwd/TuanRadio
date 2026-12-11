using System;
using System.Collections.Generic;
using System.Text.Json;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Xunit;

namespace AIRadio.Core.Tests;

public sealed class JsonSourceGenTests
{
    [Fact]
    public void MusicJsonContexts_RoundTripAllPersistedTypes()
    {
        var device = KugouDeviceIdentity.Create();
        var serializedDevice = device.Serialize();
        Assert.True(KugouDeviceIdentity.TryDeserialize(serializedDevice, out var restoredDevice));
        Assert.Equal(device, restoredDevice);

        var index = new LocalLibraryProvider.LocalLibraryIndex
        {
            Folders = new List<string> { "/music/jazz" },
            ImportedFiles = new List<string> { "/music/track.mp3" },
            Entries = new List<LocalLibraryProvider.LocalLibraryEntry>
            {
                new("id1", "/music/track.mp3", "Blue in Green", "Miles Davis", "Kind of Blue", 327000)
            }
        };
        var indexJson = JsonSerializer.Serialize(index, MusicCompactJsonContext.Default.LocalLibraryIndex);
        var restoredIndex = JsonSerializer.Deserialize(indexJson, MusicCompactJsonContext.Default.LocalLibraryIndex);
        Assert.NotNull(restoredIndex);
        Assert.Single(restoredIndex!.Entries);
        Assert.Equal("Blue in Green", restoredIndex.Entries[0].Title);

        var server = new OpenSubsonicProvider.ServerConfig("https://navidrome.example", "alice", "secret");
        var serverJson = JsonSerializer.Serialize(server, MusicCompactJsonContext.Default.ServerConfig);
        var restoredServer = JsonSerializer.Deserialize(serverJson, MusicCompactJsonContext.Default.ServerConfig);
        Assert.Equal(server, restoredServer);

        var stations = new List<CustomRadioStorage.CustomStationRecord>
        {
            new("custom:1", "Swiss Jazz", "https://stream.srg-ssr.ch/srgssr/rsj/mp3/128", "jazz", "CH", "MP3", 128)
        };
        var stationsJson = JsonSerializer.Serialize(stations, MusicIndentedCamelJsonContext.Default.ListCustomStationRecord);
        Assert.Contains("\"stationUuid\":", stationsJson);
        var restoredStations = JsonSerializer.Deserialize(stationsJson, MusicIndentedCamelJsonContext.Default.ListCustomStationRecord);
        Assert.NotNull(restoredStations);
        Assert.Single(restoredStations!);
        Assert.Equal("Swiss Jazz", restoredStations[0].Name);

        var podcastStore = new PodcastStorage.PodcastStoreSnapshot
        {
            Version = 1,
            InitializedCurated = true,
            Feeds = new List<PodcastFeed>
            {
                new() { FeedId = "f1", Title = "Tech FM", RssUrl = "https://example.com/rss.xml" }
            },
            Progress = new Dictionary<string, PodcastEpisodeProgress>
            {
                ["ep1"] = new(42_500, 1_800_000, false, DateTimeOffset.UtcNow)
            }
        };
        var podcastJson = JsonSerializer.Serialize(podcastStore, MusicIndentedCamelJsonContext.Default.PodcastStoreSnapshot);
        Assert.Contains("\"initializedCurated\": true", podcastJson);
        var restoredPodcast = JsonSerializer.Deserialize(podcastJson, MusicIndentedCamelJsonContext.Default.PodcastStoreSnapshot);
        Assert.NotNull(restoredPodcast);
        Assert.Single(restoredPodcast!.Feeds);
        Assert.Equal(42_500, restoredPodcast.Progress["ep1"].PositionMs);
    }

    [Fact]
    public void CoreJsonContexts_SerializeRequestsWithExactWireFormatAndRoundTripProfiles()
    {
        var openAiNoExtra = new LLMService.OpenAiChatRequest
        {
            Model = "gpt-4o-mini",
            Messages = new List<LLMService.LlmMessagePayload> { new("user", "hi") },
            MaxTokens = 2048,
            Temperature = 0.8
        };
        var openAiJson = JsonSerializer.Serialize(openAiNoExtra, CoreCompactJsonContext.Default.OpenAiChatRequest);
        Assert.Contains("\"model\":\"gpt-4o-mini\"", openAiJson);
        Assert.DoesNotContain("reasoning_effort", openAiJson);
        Assert.DoesNotContain("thinking", openAiJson);

        var openAiGlm = new LLMService.OpenAiChatRequest
        {
            Model = "glm-4.7-flash",
            Messages = new List<LLMService.LlmMessagePayload> { new("user", "你好") },
            MaxTokens = 2048,
            Temperature = 0.8,
            Thinking = new LLMService.LlmThinkingOption("disabled")
        };
        var glmJson = JsonSerializer.Serialize(openAiGlm, CoreCompactJsonContext.Default.OpenAiChatRequest);
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", glmJson);

        var anthropicNoSystem = new LLMService.AnthropicMessagesRequest
        {
            Model = "claude-sonnet",
            System = null,
            Messages = new List<LLMService.LlmMessagePayload> { new("user", "hello") },
            MaxTokens = 2048
        };
        var anthropicJson = JsonSerializer.Serialize(anthropicNoSystem, CoreCompactJsonContext.Default.AnthropicMessagesRequest);
        Assert.DoesNotContain("\"system\"", anthropicJson);

        var ttsPayload = JsonSerializer.Serialize(
            new TtsRouterService.FishAudioTtsRequest { Text = "欢迎收听电台", ReferenceId = null, Format = "mp3", Normalize = true },
            CoreRelaxedJsonContext.Relaxed.FishAudioTtsRequest);
        Assert.Contains("欢迎收听电台", ttsPayload);
        Assert.DoesNotContain("reference_id", ttsPayload);

        var profileData = new ListeningProfileService.ListenerProfileData
        {
            Version = 1,
            TotalEventsIngested = 3,
            Events = new List<ListeningEventData>
            {
                new() { Type = ListeningEventType.Completed, Title = "晴天", Artist = "周杰伦", Time = DateTime.UtcNow }
            }
        };
        var profileJson = JsonSerializer.Serialize(profileData, CoreProfileJsonContext.Default.ListenerProfileData);
        Assert.Contains("\"Type\": \"Completed\"", profileJson);
        var restoredProfile = JsonSerializer.Deserialize(profileJson, CoreProfileJsonContext.Default.ListenerProfileData);
        Assert.NotNull(restoredProfile);
        Assert.Single(restoredProfile!.Events);
        Assert.Equal(ListeningEventType.Completed, restoredProfile.Events[0].Type);

        var manifest = new CharacterCardArchiveService.CharacterCardManifest
        {
            FormatVersion = 1,
            DisplayName = "晚风主播",
            AccentKey = "hiyori"
        };
        var manifestJson = JsonSerializer.Serialize(manifest, CoreSnakeCaseJsonContext.Default.CharacterCardManifest);
        Assert.Contains("\"display_name\":", manifestJson);
        var restoredManifest = JsonSerializer.Deserialize(manifestJson, CoreSnakeCaseJsonContext.Default.CharacterCardManifest);
        Assert.NotNull(restoredManifest);
        Assert.Equal("晚风主播", restoredManifest!.DisplayName);
    }
}
