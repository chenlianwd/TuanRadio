using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class SettingsViewModelTests
{
    private readonly Mock<ILLMService> _mockLlm;
    private readonly Mock<IDJService> _mockDJ;
    private readonly Mock<ISecureStorage> _mockStorage;

    public SettingsViewModelTests()
    {
        _mockLlm = new Mock<ILLMService>();
        _mockDJ = new Mock<IDJService>();
        _mockStorage = new Mock<ISecureStorage>();
        _mockStorage.Setup(x => x.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(Task.CompletedTask);
    }

    private static string CreateTempSettingsFile()
        => Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");

    private static void DeleteTempSettingsFiles(string settingsFile)
    {
        foreach (var path in new[] { settingsFile, settingsFile + ".bak", settingsFile + ".tmp" })
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
                {
                    Thread.Sleep(20);
                }
            }
        }
    }

    [Fact]
    public async Task MusicProviderOrderAndDisabledState_RoundTripThroughSettings()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var broker = new MusicSourceBroker(
                new LocalLibraryProvider(settingsFile + ".library"),
                new OpenSubsonicProvider(_mockStorage.Object));
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
                       settingsFile, musicSearch: broker))
            {
                await vm.LoadAsync();
                await vm.MoveMusicProviderAsync("opensubsonic", -1);
                Assert.Equal("opensubsonic", vm.MusicProviders[0].Id);
                vm.MusicProviders[0].Enabled = false;
                await vm.ApplyMusicProviderOptionsAsync();
            }

            var restoredBroker = new MusicSourceBroker(
                new LocalLibraryProvider(settingsFile + ".library"),
                new OpenSubsonicProvider(_mockStorage.Object));
            using var restored = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
                settingsFile, musicSearch: restoredBroker);
            await restored.LoadAsync();
            Assert.Equal("opensubsonic", restored.MusicProviders[0].Id);
            Assert.False(restored.MusicProviders[0].Enabled);
            Assert.True(restored.MusicProviders[1].Enabled);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public void TabIndex_DefaultsToAiPage()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            Assert.Equal(0, vm.TabIndex);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public void ShowTabCommands_SetTabIndex()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            vm.ShowMusicTabCommand.Execute().Subscribe();
            Assert.Equal(1, vm.TabIndex);
            vm.ShowHostTabCommand.Execute().Subscribe();
            Assert.Equal(2, vm.TabIndex);
            vm.ShowAppearanceTabCommand.Execute().Subscribe();
            Assert.Equal(3, vm.TabIndex);
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.Equal(4, vm.TabIndex);
            vm.ShowAiTabCommand.Execute().Subscribe();
            Assert.Equal(0, vm.TabIndex);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task AudiusKey_SavesToSecureStorageAndNeverToSettingsJson()
    {
        string? stored = null;
        _mockStorage.Setup(x => x.SaveApiKeyAsync("audius-api-key-v1", It.IsAny<string>()))
            .Callback<string, string>((_, key) => stored = key)
            .Returns(Task.CompletedTask);
        _mockStorage.Setup(x => x.GetApiKeyAsync("audius-api-key-v1"))
            .ReturnsAsync(() => stored);
        _mockStorage.Setup(x => x.DeleteApiKey("audius-api-key-v1"))
            .Callback(() => stored = null);
        var settingsFile = CreateTempSettingsFile();
        var provider = new AudiusProvider(storage: _mockStorage.Object);
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
                settingsFile, audius: provider);
            vm.AudiusApiKeyInput = "local-test-key";
            await vm.SaveAudiusApiKeyCommand.Execute();
            Assert.Equal("local-test-key", stored);
            Assert.True(provider.HasApiKey);
            Assert.Empty(vm.AudiusApiKeyInput);
            await vm.SaveUiStateCommand.Execute();
            Assert.DoesNotContain("local-test-key", await File.ReadAllTextAsync(settingsFile));

            AppLanguage.Apply("en");
            Assert.Equal("API Key saved securely", vm.AudiusStatus);
            using var restored = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
                settingsFile, audius: new AudiusProvider(storage: _mockStorage.Object));
            await restored.LoadAsync();
            Assert.Equal("API Key saved securely", restored.AudiusStatus);
            restored.ClearAudiusApiKeyCommand.Execute().Subscribe();
            Assert.Null(stored);
        }
        finally
        {
            AppLanguage.Apply("zh");
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }
    [Fact]
    public async Task OpenSubsonicQuality_RoundTripsAndUpdatesProvider()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var provider = new OpenSubsonicProvider(_mockStorage.Object);
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
                       settingsFile, openSubsonic: provider))
            {
                vm.SelectedOpenSubsonicQuality = "original";
                Assert.Equal(OpenSubsonicQuality.Original, provider.Quality);
                AppLanguage.Apply("en");
                Assert.Equal("original", vm.SelectedOpenSubsonicQuality);
                Assert.Equal("Original quality", vm.OpenSubsonicQualities.Single(x => x.Id == "original").DisplayName);
                AppLanguage.Apply("zh");
                await vm.SaveUiStateCommand.Execute();
            }
            var restoredProvider = new OpenSubsonicProvider(_mockStorage.Object);
            using var restored = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
                settingsFile, openSubsonic: restoredProvider);
            await restored.LoadAsync();
            Assert.Equal("original", restored.SelectedOpenSubsonicQuality);
            Assert.Equal(OpenSubsonicQuality.Original, restoredProvider.Quality);
        }
        finally
        {
            AppLanguage.Apply("zh");
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public void GetOverride_ReturnsStoredOverride()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        vm.SelectedCharacter = vm.Characters.First();

        // Override not set yet
        var result = vm.GetOverride("haru");
        Assert.Null(result);

        // After initialization, default voice should be set
        vm.SelectedCharacter = vm.Characters.First();
        Assert.NotNull(vm.SelectedCharacter);
    }

    [Fact]
    public void Voices_ListContainsAllOptions()
    {
        var original = AppLanguage.Current;
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            // 中文界面（DJ 说中文）：不提供英语音色——实测英语音色念中文台词返回空音频
            vm.SelectedLanguage = "zh";
            Assert.Equal(13, vm.Voices.Count);
            Assert.Contains(vm.Voices, v => v.Id == "male-qn-qingse");
            Assert.Contains(vm.Voices, v => v.Id == "female-shaonv");
            Assert.Contains(vm.Voices, v => v.Id == "zh-CN-YunxiaNeural");
            Assert.Contains(vm.Voices, v => v.Id == "zh-CN-liaoning-XiaobeiNeural");
            Assert.Contains(vm.Voices, v => v.Id == "zh-TW-HsiaoChenNeural");
            Assert.Contains(vm.Voices, v => v.Id == "zh-HK-HiuGaaiNeural");
            Assert.DoesNotContain(vm.Voices, v => v.Id.StartsWith("en-", StringComparison.Ordinal));

            // 英文界面：英语音色可用；中文音色读英文台词可行故保留
            vm.SelectedLanguage = "en";
            Assert.Equal(15, vm.Voices.Count);
            Assert.Contains(vm.Voices, v => v.Id == "en-US-AriaNeural");
            Assert.Contains(vm.Voices, v => v.Id == "en-US-GuyNeural");
            Assert.Contains(vm.Voices, v => v.Id == "female-shaonv");
        }
        finally
        {
            AppLanguage.Apply(original);
            DeleteTempSettingsFiles(settingsFile);
        }
    }

    [Theory]
    [InlineData("female-shaonv", "zh", true)]
    [InlineData("male-qn-qingse", "en", true)]
    [InlineData("zh-HK-HiuGaaiNeural", "zh", true)]
    [InlineData("zh-TW-HsiaoChenNeural", "en", true)]
    [InlineData("en-US-AriaNeural", "zh", false)]
    [InlineData("en-US-GuyNeural", "en", true)]
    // DJ 只说中文或英文：其它语种的音色读不了台词，任何界面语言下都不用
    [InlineData("ja-JP-NanamiNeural", "zh", false)]
    [InlineData("ja-JP-NanamiNeural", "en", false)]
    [InlineData(null, "zh", true)]
    public void VoiceSupportedForLanguage_MatchesDjLanguage(string? voiceId, string language, bool expected)
    {
        Assert.Equal(expected, SettingsViewModel.VoiceSupportedForLanguage(voiceId, language));
    }

    // 编辑器选着英语音色时切回中文界面：选中项被过滤掉后应落到主播默认音色（与 DJ 实际
    // 使用的一致），而不是列表第一项——否则界面显示一个音色、播出的是另一个，保存还会写错
    [Fact]
    public void VoicePicker_WhenLanguageFilterDropsSelection_FallsBackToHostDefaultVoice()
    {
        var original = AppLanguage.Current;
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
            var lumen = vm.Characters.First(c => c.Id == "haru");
            vm.SelectedLanguage = "en";
            vm.SelectedCharacter = lumen;
            vm.CharacterVoice = vm.Voices.First(v => v.Id == "en-US-AriaNeural");

            vm.SelectedLanguage = "zh";

            Assert.Equal(lumen.VoiceId, vm.CharacterVoice?.Id);
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    [Fact]
    public async Task ResolveEffectiveVoiceId_StaleEnglishVoiceUnderChineseUi_FallsBackLikeEditor()
    {
        var original = AppLanguage.Current;
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            vm.SelectedLanguage = "zh";

            // 英文界面下保存过的英语音色（切换界面语言后仍在配置里）：内置主播回退到自己的默认音色
            var lumen = vm.Characters.First(c => c.Id == "haru");
            vm.SelectedCharacter = lumen;
            vm.CharacterVoice = new VoiceOption { Id = "en-US-AriaNeural", DisplayName = "stale" };
            await vm.SaveCommand.Execute().FirstAsync();
            Assert.Equal("en-US-AriaNeural", vm.GetOverride("haru")?.VoiceId);
            Assert.Equal(lumen.VoiceId, vm.ResolveEffectiveVoiceId(lumen));

            // 自定义主播没有可退的默认音色：回退到首个可用音色
            var custom = new CharacterProfile { Id = "custom_stale", IsCustom = true, VoiceId = "en-US-GuyNeural" };
            Assert.Equal(vm.Voices[0].Id, vm.ResolveEffectiveVoiceId(custom));

            // 切回英文界面后英语音色恢复可用
            vm.SelectedLanguage = "en";
            Assert.Equal("en-US-AriaNeural", vm.ResolveEffectiveVoiceId(lumen));
            Assert.Equal("en-US-GuyNeural", vm.ResolveEffectiveVoiceId(custom));

            // 日语音色已从列表移除：旧配置里残留的也不再交给 DJ
            vm.CharacterVoice = new VoiceOption { Id = "ja-JP-NanamiNeural", DisplayName = "stale" };
            await vm.SaveCommand.Execute().FirstAsync();
            Assert.Equal("ja-JP-NanamiNeural", vm.GetOverride("haru")?.VoiceId);
            Assert.Equal(lumen.VoiceId, vm.ResolveEffectiveVoiceId(lumen));
        }
        finally
        {
            AppLanguage.Apply(original);
            DeleteTempSettingsFiles(settingsFile);
        }
    }

    [Fact]
    public async Task BuiltInCharacter_EdgeProsody_PersistsAndReloadsCleanly()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                vm.SelectedCharacter = vm.Characters.First(c => c.Id == "haru");
                vm.CharacterVoice = vm.Voices.First(v => v.Id == "zh-TW-HsiaoChenNeural");
                vm.CharacterEdgePitchHz = 4;
                vm.CharacterEdgeRatePct = -10;
                Assert.True(vm.HasCustomEdgeProsody);

                await vm.SaveCommand.Execute().FirstAsync();
                Assert.Equal((4, -10), vm.GetVoiceProsodyOverride("haru"));
            }

            using (var reloaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await reloaded.LoadAsync();
                Assert.Equal((4, -10), reloaded.GetVoiceProsodyOverride("haru"));
                reloaded.SelectedCharacter = reloaded.Characters.First(c => c.Id == "haru");
                Assert.Equal("zh-TW-HsiaoChenNeural", reloaded.CharacterVoice?.Id);
                Assert.Equal(4, reloaded.CharacterEdgePitchHz);
                Assert.Equal(-10, reloaded.CharacterEdgeRatePct);

                reloaded.ResetEdgeProsody();
                Assert.Equal(0, reloaded.CharacterEdgePitchHz);
                Assert.Equal(0, reloaded.CharacterEdgeRatePct);
                Assert.False(reloaded.HasCustomEdgeProsody);
                await reloaded.SaveCommand.Execute().FirstAsync();
                Assert.Equal((0, 0), reloaded.GetVoiceProsodyOverride("haru"));
            }
        }
        finally
        {
            if (File.Exists(settingsFile)) File.Delete(settingsFile);
        }
    }

    [Fact]
    public void LanguageChange_ReplacesOptionListInstances()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        try
        {
            var oldVoices = vm.Voices;
            var oldProviders = vm.LlmProviders;
            try
            {
                AppLanguage.Apply("en");

                // 必须整体换新实例：同实例重推会被绑定按相等性去重，下拉项停留旧语言
                Assert.NotSame(oldVoices, vm.Voices);
                Assert.NotSame(oldProviders, vm.LlmProviders);
                Assert.Contains(vm.Voices, v => v.DisplayName == "Soft male");
                Assert.Contains(vm.LlmProviders, v => v.DisplayName == "OpenAI-compatible");
            }
            finally
            {
                AppLanguage.Apply("zh");
            }
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void Languages_ListContainsZhAndEn()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.Equal(2, vm.Languages.Count);
        Assert.Contains(vm.Languages, l => l.Id == "zh");
        Assert.Contains(vm.Languages, l => l.Id == "en");
    }

    [Fact]
    public void Characters_ListContainsPresets()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.True(vm.Characters.Count >= 6);
        Assert.Contains(vm.Characters, c => c.Id == "haru" && c.DisplayName == "Lumen");
        Assert.Contains(vm.Characters, c => c.Id == "hiyori" && c.DisplayName == "Aster");
        Assert.Contains(vm.Characters, c => c.Id == "mao" && c.DisplayName == "Noir");
    }

    [Fact]
    public void SelectedCharacter_DefaultsToFirst()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.NotNull(vm.SelectedCharacter);
        Assert.Equal("haru", vm.SelectedCharacter.Id);
    }

    [Fact]
    public void TtsEnabled_DefaultsToTrue()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.True(vm.TtsEnabled);
    }

    [Fact]
    public void SelectedLanguage_DefaultsToZh()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.Equal("zh", vm.SelectedLanguage);
    }

    [Fact]
    public void SelectedLanguage_English_RefreshesVisibleOptionsAndStatuses()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        try
        {
            vm.SelectedLanguage = "en";

            Assert.Equal("Test", vm.TestConnectionButtonText);
            Assert.StartsWith("Not signed in", vm.NeteaseAccountStatus);
            Assert.Contains("free catalog", vm.NeteaseAccountStatus);
            Assert.StartsWith("Not signed in", vm.KugouAccountStatus);
            Assert.Contains("inactive", vm.KugouAccountStatus);
            Assert.Contains(vm.SpectrumStyles, option => option.DisplayName == "Neon wave");
            Assert.Contains(vm.SpeechMixModes, option => option.DisplayName == "Duck volume while speaking");
            Assert.StartsWith("You are Lumen", vm.CharacterPersonality);
        }
        finally
        {
            vm.Dispose();
            AppLanguage.Apply("zh");
            CharacterProfile.RefreshLocalizedPresets();
        }
    }

    [Fact]
    public async Task LoadAsync_English_LocalizesPreviouslySavedBuiltInPersonality()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "language": "en",
              "character_overrides": {
                "haru": {
                  "voice_id": "female-shaonv",
                  "personality": "你是名叫 Lumen 的中文电台 DJ。气质明亮、轻快、有元气，擅长把普通的一天说得轻盈一点。"
                }
              }
            }
            """);

        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
        try
        {
            await vm.LoadAsync();

            Assert.StartsWith("You are Lumen", vm.CharacterPersonality);
            Assert.StartsWith("You are Lumen", vm.GetOverride("haru")?.Personality);
        }
        finally
        {
            vm.Dispose();
            AppLanguage.Apply("zh");
            CharacterProfile.RefreshLocalizedPresets();
        }
    }

    [Fact]
    public async Task LanguageChange_RelocalizesExistingValidationStatus()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        try
        {
            await vm.TestConnectionCommand.Execute();
            Assert.Equal("请先输入 API Key", vm.StatusMessage);

            vm.SelectedLanguage = "en";

            Assert.Equal("Enter your API key first", vm.StatusMessage);
        }
        finally
        {
            vm.Dispose();
            AppLanguage.Apply("zh");
            CharacterProfile.RefreshLocalizedPresets();
        }
    }

    [Fact]
    public void LlmSettings_DefaultToOpenAiCompatibleProfile()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.Equal("openai", vm.SelectedProvider);
        Assert.Empty(vm.Model);
        Assert.Equal(3, vm.LlmProviders.Count);
        Assert.Contains(vm.LlmProviders, p => p.Id == "openai");
        Assert.Contains(vm.LlmProviders, p => p.Id == "anthropic");
        Assert.Contains(vm.LlmProviders, p => p.Id == "local");
    }

    [Fact]
    public async Task SaveCommand_StoresLlmKeyAndConfiguresSelectedProvider()
    {
        LLMConfig? captured = null;
        _mockLlm.Setup(x => x.Configure(It.IsAny<LLMConfig>()))
            .Callback<LLMConfig>(config => captured = config);

        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
        {
            SelectedProvider = "openai",
            ApiKey = "  test-key  ",
            BaseUrl = "  https://example.com/v1/  ",
            Model = "  deepseek-chat  "
        };

        await vm.SaveCommand.Execute();

        _mockStorage.Verify(x => x.SaveApiKeyAsync("llm", "test-key"), Times.Once);
        Assert.NotNull(captured);
        Assert.Equal("openai", captured!.Provider);
        Assert.Equal("https://example.com/v1", captured.BaseUrl);
        Assert.Equal("deepseek-chat", captured.Model);
        Assert.Equal("test-key", captured.ApiKey);
        Assert.Equal("test-key", vm.ApiKey);
    }

    [Fact]
    public void SwitchingProvider_SwapsAndRestoresProfile()
    {
        // 显式声明槽位缺 Key，防 Moq 默认值干扰（llm.local 永不建槽，读 miss 即空）
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm.local")).ReturnsAsync((string?)null);
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm.openai")).ReturnsAsync((string?)null);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        vm.ApiKey = "remote-secret";
        vm.Model = "deepseek-chat";
        vm.BaseUrl = "https://api.deepseek.com/v1";

        // 切走：当前字段存回旧服务档案，载入新服务（无档案即清空，不再显示别家配置）
        vm.SelectedProvider = "local";
        Assert.Equal(string.Empty, vm.ApiKey);
        Assert.Equal(string.Empty, vm.Model);
        Assert.Equal(string.Empty, vm.BaseUrl);

        // 切回：旧服务档案原样还原（逐字段精确值，非仅非空）
        vm.SelectedProvider = "openai";
        Assert.Equal("remote-secret", vm.ApiKey);
        Assert.Equal("deepseek-chat", vm.Model);
        Assert.Equal("https://api.deepseek.com/v1", vm.BaseUrl);
    }

    [Fact]
    public void BaseUrlWatermark_ShowsDefaultUrlOfSelectedProvider()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.Contains("https://api.openai.com/v1", vm.BaseUrlWatermark);

        vm.SelectedProvider = "local";
        Assert.Contains("http://localhost:11434/v1", vm.BaseUrlWatermark);

        vm.SelectedProvider = "anthropic";
        Assert.Contains("https://api.anthropic.com/v1", vm.BaseUrlWatermark);

        // 水印只描述默认值，不随手填地址变化
        vm.BaseUrl = "https://my-proxy.example/v1";
        Assert.Contains("https://api.anthropic.com/v1", vm.BaseUrlWatermark);
    }

    [Fact]
    public void BaseUrlWatermark_FollowsLanguageSwitch()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        // 先定服务再切语言：纯语言切换不触碰 SelectedProvider，水印重算只由
        // RebuildLocalizedOptionLists 兜底（语言事件路径的正锚）
        vm.SelectedProvider = "local";
        AppLanguage.Apply("en");
        try
        {
            Assert.Contains("leave empty for http://localhost:11434/v1", vm.BaseUrlWatermark);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public void ModelWatermark_ShowsPerProviderHintAndFollowsLanguage()
    {
        // VM 订阅静态 AppLanguage.Changed，不释放会泄漏订阅族（同任务栏图标测试教训）
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        Assert.Contains("gpt-4o-mini", vm.ModelWatermark);

        vm.SelectedProvider = "local";
        Assert.Contains("本机模型", vm.ModelWatermark);

        vm.SelectedProvider = "anthropic";
        Assert.Contains("claude-sonnet-4-5", vm.ModelWatermark);

        // 纯语言切换路径：不触碰 SelectedProvider，重算只由 RebuildLocalizedOptionLists 兜底
        AppLanguage.Apply("en");
        try
        {
            Assert.Contains("Model name, e.g. claude-sonnet-4-5", vm.ModelWatermark);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public async Task SwitchingToProvider_BackfillsKeyFromDedicatedSlotAndSaveWritesAllSlots()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            _mockStorage.Setup(x => x.GetApiKeyAsync("llm.openai")).ReturnsAsync("slot-key");
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                SelectedProvider = "anthropic",
                ApiKey = "anth-key",
                BaseUrl = "https://proxy.example/v1",
                Model = "claude-test"
            };

            // 切到 openai：本会话首次切到、缓存为空 → 从专槽回填
            vm.SelectedProvider = "openai";
            await WaitForStatusAsync(() => vm.ApiKey == "slot-key");

            await vm.SaveCommand.Execute();

            // 专槽按服务各自写入 + 旧单槽镜像当前服务（回滚兼容/存量契约）
            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm.openai", "slot-key"), Times.Once);
            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm.anthropic", "anth-key"), Times.Once);
            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm", "slot-key"), Times.Once);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SwitchingToProvider_DoesNotFallBackToLegacySlot()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic",
              "llm_base_url": "https://proxy.example/v1",
              "llm_model": "claude-test"
            }
            """);
        // 旧单槽镜像的是上次保存时 active（anthropic）的 Key；openai 专槽为空
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm")).ReturnsAsync("legacy");
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm.anthropic")).ReturnsAsync("anth-key");
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm.openai")).ReturnsAsync((string?)null);
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            Assert.Equal("anth-key", vm.ApiKey);

            vm.SelectedProvider = "openai";
            // fire-and-forget 回填窗口：若错误回退旧槽，字段会出现 anthropic 的 "legacy" Key
            await Task.Delay(300);

            Assert.Equal(string.Empty, vm.ApiKey);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LoadAsync_ActiveProfileUsesFlatFieldsAndOthersUseLlmProfiles()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic",
              "llm_base_url": "https://flat.example/v1",
              "llm_model": "flat-model",
              "llm_profiles": {
                "anthropic": { "base_url": "https://stale.example/v1", "model": "stale-model" },
                "openai": { "base_url": "https://openai.example/v1", "model": "gpt-test" }
              }
            }
            """);
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm")).ReturnsAsync((string?)null);
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm.anthropic")).ReturnsAsync((string?)null);
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            // active 服务以扁平字段为权威（兼容旧版写盘/手编 json），陈旧的档案条目让位
            Assert.Equal("https://flat.example/v1", vm.BaseUrl);
            Assert.Equal("flat-model", vm.Model);

            // 切到 openai：载入 llm_profiles 里的档案（档案消费唯一正锚）
            vm.SelectedProvider = "openai";
            Assert.Equal("https://openai.example/v1", vm.BaseUrl);
            Assert.Equal("gpt-test", vm.Model);

            // 保存：llm_profiles 两服务共存（anthropic=盘上扁平值、openai=档案值），
            // 扁平镜像随 active 切换
            await vm.SaveCommand.Execute();
            var json = await File.ReadAllTextAsync(settingsFile);
            Assert.Contains("\"llm_base_url\": \"https://openai.example/v1\"", json);
            Assert.Contains("\"base_url\": \"https://flat.example/v1\"", json);
            Assert.Contains("\"base_url\": \"https://openai.example/v1\"", json);
            Assert.DoesNotContain("stale", json);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveUiStateCommand_PassesThroughDiskLlmProfilesVerbatim()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic",
              "llm_base_url": "https://proxy.example/v1",
              "llm_model": "claude-test",
              "llm_profiles": {
                "openai": { "base_url": "https://disk.example/v1", "model": "disk-model" }
              }
            }
            """);
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            // 内存污染态：切到 openai（载入盘上档案）改字段但不保存，UI 状态自动保存
            // 不得把污染值写进 llm_profiles（盘上原样透传）
            vm.SelectedProvider = "openai";
            vm.BaseUrl = "https://polluted.example/v1";

            await vm.SaveUiStateCommand.Execute();

            var json = await File.ReadAllTextAsync(settingsFile);
            // 原文级断言：键名必须小写下划线（序列化无命名策略，PascalCase 会与加载白名单分裂）
            Assert.Contains("\"base_url\": \"https://disk.example/v1\"", json);
            Assert.DoesNotContain("polluted", json);
            _mockStorage.Verify(x => x.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _mockStorage.Verify(x => x.DeleteApiKey(It.IsAny<string>()), Times.Never);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacySlotToDedicatedSlotOnce()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic",
              "llm_base_url": "https://proxy.example/v1",
              "llm_model": "claude-test"
            }
            """);
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm")).ReturnsAsync("legacy");
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm.anthropic")).ReturnsAsync((string?)null);
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();

            Assert.Equal("legacy", vm.ApiKey);
            // 迁移镜像写在 gate 内同步 await：LoadAsync 返回即已完成、恰一次
            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm.anthropic", "legacy"), Times.Once);
            _mockStorage.Verify(x => x.GetApiKeyAsync("llm.anthropic"), Times.Once);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LoadAsync_ProfileAttributionSurvivesSwitchDuringLoadWindow()
    {
        // 加载 await 窗口内切下拉（切换订阅被 _isLoading 屏蔽）：加载完成后字段归属仍以
        // 盘上 active 为基准重放换档——A 服务的配置不得写进 B 服务档案并随保存持久化
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic",
              "llm_base_url": "https://anthropic.example/v1",
              "llm_model": "anth-model",
              "llm_profiles": {
                "openai": { "base_url": "https://openai.example/v1", "model": "oai-model" }
              }
            }
            """);
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm")).ReturnsAsync((string?)null);
        // 挂起点选 active 专槽读取（位于 llm_provider 赋值之后），保证窗口内 llm_provider 已定
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm.anthropic"))
            .Callback(() => reachedGate.TrySetResult())
            .Returns(gate.Task);
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            var loadTask = vm.LoadAsync();
            await reachedGate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.SelectedProvider = "openai";
            gate.SetResult("anth-key");
            await loadTask;

            // 加载完成后的和解：下拉指着 openai，字段随之换档（所见即所得）
            Assert.Equal("https://openai.example/v1", vm.BaseUrl);
            Assert.Equal("oai-model", vm.Model);

            // anthropic 档案未被窗口切换污染：切回仍还原盘上值
            vm.SelectedProvider = "anthropic";
            Assert.Equal("https://anthropic.example/v1", vm.BaseUrl);
            Assert.Equal("anth-model", vm.Model);
            Assert.Equal("anth-key", vm.ApiKey);

            await vm.SaveCommand.Execute();
            var json = await File.ReadAllTextAsync(settingsFile);
            Assert.Contains("https://anthropic.example/v1", json);
            Assert.Contains("https://openai.example/v1", json);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LlmNeedsApiKey_FollowsProviderAcrossSwitchAndLoad()
    {
        using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile()))
        {
            Assert.True(vm.LlmNeedsApiKey);
            vm.SelectedProvider = "local";
            Assert.False(vm.LlmNeedsApiKey);
            vm.SelectedProvider = "anthropic";
            Assert.True(vm.LlmNeedsApiKey);
        }

        // 加载路径：盘上 llm_provider=local → 加载完成即为 false（双判定源漂移高发点）
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "local",
              "llm_base_url": "http://localhost:11434/v1",
              "llm_model": "qwen-test"
            }
            """);
        try
        {
            using var loaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await loaded.LoadAsync();
            Assert.False(loaded.LlmNeedsApiKey);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveCommand_NonAsciiKeyInInactiveProfile_BlocksAllWrites()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            // anthropic 档案藏坏 Key：切到 anthropic 输入、切回 openai（存回档案）
            vm.SelectedProvider = "anthropic";
            vm.ApiKey = "复制混入中文的key";
            vm.SelectedProvider = "openai";
            vm.ApiKey = "good-key";
            vm.Model = "gpt-test";

            await vm.SaveCommand.Execute();

            // 非当前服务的坏 Key 同样拦下：零写槽零写盘（防中途失败半写状态）
            Assert.Contains("非 ASCII", vm.StatusMessage);
            _mockStorage.Verify(x => x.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            Assert.False(File.Exists(settingsFile));
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task TestConnection_NonAsciiApiKey_BlockedBeforeLlmCall()
    {
        // 实机事故：Key 复制混入中文，运行期报"Request headers must contain only ASCII
        // characters"却被归类成网络问题；入口拦截 + 准确文案
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        try
        {
            vm.ApiKey = "sk-正常前缀混入中文";
            vm.Model = "test-model";

            await vm.TestConnectionCommand.Execute();

            Assert.Contains("非 ASCII", vm.StatusMessage);
            // 连接验证走带取消令牌的重载（与「免费开启」向导共用同一条链路）
            _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>()), Times.Never);
            _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task TestConnection_FullWidthSpaceSuffix_TrimsThenProceeds()
    {
        // 尾缀全角空格（U+3000）是可修剪空白，Trim 后即合法 Key，不得误拦成死循环
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("连接正常");

        var settingsFile = CreateTempSettingsFile();
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
        try
        {
            vm.ApiKey = "sk-valid\u3000";
            vm.Model = "test-model";

            await vm.TestConnectionCommand.Execute();

            _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            vm.Dispose();
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveCommand_NonAsciiApiKey_RejectedBeforeSecureStorageAndDisk()
    {
        var settingsFile = CreateTempSettingsFile();
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
        try
        {
            vm.ApiKey = "sk-全角Ｋｅｙ";
            vm.Model = "test-model";

            await vm.SaveCommand.Execute();

            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm", It.IsAny<string>()), Times.Never);
            Assert.False(File.Exists(settingsFile));
            Assert.Contains("非 ASCII", vm.StatusMessage);
        }
        finally
        {
            vm.Dispose();
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task TestConnectionCommand_LocalWithoutApiKey_CallsLlm()
    {
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("本地模型正常");
        LLMConfig? captured = null;
        _mockLlm.Setup(x => x.Configure(It.IsAny<LLMConfig>()))
            .Callback<LLMConfig>(config => captured = config);

        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");
        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                SelectedProvider = "local",
                ApiKey = string.Empty,
                BaseUrl = "http://localhost:11434/v1",
                Model = "llama3"
            };

            await vm.TestConnectionCommand.Execute();

            _mockLlm.Verify(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()), Times.Once);
            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm", It.IsAny<string>()), Times.Never);
            Assert.NotNull(captured);
            Assert.Equal("local", captured!.Provider);
            Assert.Equal(string.Empty, captured.ApiKey);
            Assert.Contains("连接成功并已保存", vm.StatusMessage);
            Assert.True(File.Exists(settingsFile));
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public void TestConnectionCommand_CanBeCreated()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        vm.ApiKey = "";

        vm.TestConnectionCommand.Subscribe(_ => { });

        Assert.NotNull(vm.TestConnectionCommand);
    }

    [Fact]
    public async Task TestConnectionCommand_EmptyKey_SetsErrorMessage()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        vm.ApiKey = "";

        await vm.TestConnectionCommand.Execute();

        Assert.False(string.IsNullOrEmpty(vm.StatusMessage));
    }

    [Fact]
    public async Task TestConnectionCommand_WithRemoteKey_PersistsConfiguration()
    {
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("连接正常");
        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");
        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                SelectedProvider = "anthropic",
                ApiKey = "test-key",
                BaseUrl = "https://proxy.example/v1",
                Model = "claude-test"
            };

            await vm.TestConnectionCommand.Execute();

            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm", "test-key"), Times.Once);
            Assert.Contains("连接成功并已保存", vm.StatusMessage);

            var json = await File.ReadAllTextAsync(settingsFile);
            Assert.Contains("\"llm_provider\": \"anthropic\"", json);
            Assert.Contains("\"llm_model\": \"claude-test\"", json);
            Assert.Contains("\"llm_base_url\": \"https://proxy.example/v1\"", json);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task SuccessfulConnection_RoundTripsProviderModelBaseUrlAndApiKey()
    {
        _mockLlm.Setup(x => x.ChatAsync(It.IsAny<string>(), It.IsAny<List<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("连接正常");
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm")).ReturnsAsync("roundtrip-key");
        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");
        try
        {
            var savingVm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                SelectedProvider = "anthropic",
                ApiKey = "roundtrip-key",
                BaseUrl = "https://proxy.example/v1",
                Model = "claude-roundtrip"
            };
            await savingVm.TestConnectionCommand.Execute();

            var loadedVm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await loadedVm.LoadAsync();

            Assert.Equal("anthropic", loadedVm.SelectedProvider);
            Assert.Equal("roundtrip-key", loadedVm.ApiKey);
            Assert.Equal("https://proxy.example/v1", loadedVm.BaseUrl);
            Assert.Equal("claude-roundtrip", loadedVm.Model);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task SaveCommand_EmptyKey_KeepsCurrentCredentialAndRemovesLegacy()
    {
        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");
        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                ApiKey = string.Empty,
                Model = "gpt-4o-mini"
            };

            await vm.SaveCommand.Execute();

            _mockStorage.Verify(x => x.DeleteApiKey("llm"), Times.Never);
            _mockStorage.Verify(x => x.SaveApiKeyAsync("llm", It.IsAny<string>()), Times.Never);
            _mockStorage.Verify(x => x.DeleteApiKey("minimax"), Times.Once);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task SaveUiStateCommand_PreservesLlmFieldsFromDiskAndSkipsSecureStorage()
    {
        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic",
              "llm_base_url": "https://proxy.example/v1",
              "llm_model": "claude-test",
              "is_dark_mode": false
            }
            """);

        try
        {
            // 模拟内存里的 LLM 字段已被清空：无关自动保存也不得覆盖磁盘上的配置
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            vm.SelectedProvider = "openai";
            vm.BaseUrl = string.Empty;
            vm.Model = string.Empty;
            vm.IsDarkMode = true;

            await vm.SaveUiStateCommand.Execute();

            _mockStorage.Verify(x => x.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _mockStorage.Verify(x => x.DeleteApiKey(It.IsAny<string>()), Times.Never);

            var loaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await loaded.LoadAsync();
            Assert.Equal("anthropic", loaded.SelectedProvider);
            Assert.Equal("https://proxy.example/v1", loaded.BaseUrl);
            Assert.Equal("claude-test", loaded.Model);
            Assert.True(loaded.IsDarkMode);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task LoadAsync_NormalizesLegacyProviderAndKeepsCurrentKey()
    {
        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-settings-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "claude",
              "llm_base_url": "https://proxy.example/v1",
              "llm_model": "claude-test"
            }
            """);
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm")).ReturnsAsync("current-key");
        _mockStorage.Setup(x => x.GetApiKeyAsync("minimax")).ReturnsAsync("legacy-key");

        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            await vm.LoadAsync();

            Assert.Equal("anthropic", vm.SelectedProvider);
            Assert.Equal("https://proxy.example/v1", vm.BaseUrl);
            Assert.Equal("claude-test", vm.Model);
            Assert.Equal("current-key", vm.ApiKey);
            _mockStorage.Verify(x => x.GetApiKeyAsync("minimax"), Times.Never);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public void CompactModeTopmost_DefaultsToTrue()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        Assert.True(vm.CompactModeTopmost);
    }

    [Fact]
    public async Task SaveAsync_RotatesPreviousSettingsToBakFile()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, """
            {
              "llm_provider": "anthropic"
            }
            """);
        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                Model = "new-model"
            };
            await vm.LoadAsync();

            await vm.SaveCommand.Execute();

            var bak = settingsFile + ".bak";
            Assert.True(File.Exists(bak));
            Assert.Contains("\"llm_provider\": \"anthropic\"", await File.ReadAllTextAsync(bak));
            Assert.Contains("\"llm_model\": \"new-model\"", await File.ReadAllTextAsync(settingsFile));
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LoadAsync_CorruptSettingsFile_FallsBackToBak()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, "{ not valid json");
        await File.WriteAllTextAsync(settingsFile + ".bak", """
            {
              "llm_provider": "anthropic",
              "llm_model": "claude-test"
            }
            """);
        _mockStorage.Setup(x => x.GetApiKeyAsync("llm")).ReturnsAsync("current-key");

        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            await vm.LoadAsync();

            Assert.Equal("anthropic", vm.SelectedProvider);
            Assert.Equal("claude-test", vm.Model);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LoadAsync_MissingSettingsFile_FallsBackToBak()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile + ".bak", """
            {
              "llm_base_url": "https://proxy.example/v1"
            }
            """);

        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            await vm.LoadAsync();

            Assert.Equal("https://proxy.example/v1", vm.BaseUrl);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveAsync_LockedBakFile_DoesNotBlockSave()
    {
        var settingsFile = CreateTempSettingsFile();
        await File.WriteAllTextAsync(settingsFile, "{\"llm_provider\":\"anthropic\"}");
        await File.WriteAllTextAsync(settingsFile + ".bak", "{\"old\":true}");
        // 独占锁定 .bak，模拟杀毒/索引器/编辑器占用导致 File.Replace 失败
        await using var lockedBak = new FileStream(
            settingsFile + ".bak", FileMode.Open, FileAccess.Read, FileShare.None);

        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                Model = "new-model"
            };
            await vm.LoadAsync();

            await vm.SaveCommand.Execute();

            var json = await File.ReadAllTextAsync(settingsFile);
            Assert.Contains("\"llm_model\": \"new-model\"", json);
            Assert.Equal("设置已保存", vm.StatusMessage);
        }
        finally
        {
            lockedBak.Dispose();
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveAsync_FirstSave_CreatesNoBakFile()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                Model = "first-model"
            };

            await vm.SaveCommand.Execute();

            Assert.True(File.Exists(settingsFile));
            Assert.False(File.Exists(settingsFile + ".bak"));
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task SaveAsync_SecondSave_RotatesBakToLatestContent()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            vm.Model = "model-v1";
            await vm.SaveCommand.Execute();

            vm.Model = "model-v2";
            await vm.SaveCommand.Execute();

            var bak = await File.ReadAllTextAsync(settingsFile + ".bak");
            Assert.Contains("\"llm_model\": \"model-v1\"", bak);
            Assert.Contains("\"llm_model\": \"model-v2\"", await File.ReadAllTextAsync(settingsFile));
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LoadAsync_WithSavedCookies_ShowsLoggedInPlaceholderWithoutProxy()
    {
        _mockStorage.Setup(x => x.GetApiKeyAsync("netease-cookie")).ReturnsAsync("MUSIC_U=stub");
        _mockStorage.Setup(x => x.GetApiKeyAsync("kugou-cookie")).ReturnsAsync("kg stub");
        var accountStore = new MusicAccountStore(_mockStorage.Object);
        await accountStore.LoadAsync();
        var settingsFile = CreateTempSettingsFile();

        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile, accountStore: accountStore);

            await vm.LoadAsync();

            // 昵称查询依赖本地音乐代理，加载期只按 cookie 有无恢复基础状态，不得发网络请求
            Assert.Equal("已登录", vm.NeteaseAccountStatus);
            Assert.Equal("已登录", vm.KugouAccountStatus);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task SaveAndLoad_PersistsCompactModeSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settingsFile = Path.Combine(dir, "settings.json");

        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            vm.CompactModeTopmost = true;
            vm.StartInCompactMode = true;
            await vm.SaveCommand.Execute();

            var reloaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await reloaded.LoadAsync();

            Assert.True(reloaded.CompactModeTopmost);
            Assert.True(reloaded.StartInCompactMode);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SaveAndLoad_PersistsLyricsStagePreference()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settingsFile = Path.Combine(dir, "settings.json");

        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            vm.ShowLyricsInStage = true;
            await vm.SaveCommand.Execute();

            var reloaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await reloaded.LoadAsync();

            Assert.True(reloaded.ShowLyricsInStage);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SaveAndLoad_PersistsSpectrumStyle()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile)
            {
                SelectedSpectrumStyle = "wave"
            };
            await vm.SaveCommand.Execute();

            var reloaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await reloaded.LoadAsync();

            Assert.Equal("wave", reloaded.SelectedSpectrumStyle);
            Assert.Equal(7, reloaded.SpectrumStyles.Count);
            Assert.Contains(reloaded.SpectrumStyles, s => s.Id == "vfd");
            Assert.DoesNotContain(reloaded.SpectrumStyles, s => s.Id is "vu" or "crt");
            Assert.Contains(reloaded.SpectrumStyles, s => s.Id == "aurora");
            Assert.Contains(reloaded.SpectrumStyles, s => s.Id == "off");

            foreach (var styleId in new[] { "vfd", "aurora", "off" })
            {
                reloaded.SelectedSpectrumStyle = styleId;
                await reloaded.SaveCommand.Execute();
                var reloadedStyle = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
                await reloadedStyle.LoadAsync();
                Assert.Equal(styleId, reloadedStyle.SelectedSpectrumStyle);
            }

            // 旧配置文件中的 vu / crt 回落为经典柱状
            foreach (var removedStyle in new[] { "vu", "crt" })
            {
                await File.WriteAllTextAsync(settingsFile, $"{{\"spectrum_style\":\"{removedStyle}\"}}");
                var migrated = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
                await migrated.LoadAsync();
                Assert.Equal("bars", migrated.SelectedSpectrumStyle);
            }
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task WinterTheme_UsesIndependentDefaultSpectrumStyle_AndRestoresRegularStyleOnSwitchBack()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            vm.SelectedSpectrumStyle = "wave";

            // 切入冬日圣诞：自动使用独立低干扰默认频谱 aurora
            vm.SelectedAccentPalette = AccentPalettes.WinterId;
            Assert.Equal(SettingsViewModel.DefaultWinterSpectrumStyle, vm.SelectedSpectrumStyle);

            // 在冬日圣诞内自由切换为关闭（off），切回常规主题自动还原原常规频谱 wave
            vm.SelectedSpectrumStyle = SettingsViewModel.OffSpectrumStyle;
            vm.SelectedAccentPalette = AccentPalettes.MintId;
            Assert.Equal("wave", vm.SelectedSpectrumStyle);

            // 再次切回冬日圣诞：记忆并恢复上次冬日偏好 off，且持久化跨重启双槽位互不冲掉
            vm.SelectedAccentPalette = AccentPalettes.WinterId;
            Assert.Equal(SettingsViewModel.OffSpectrumStyle, vm.SelectedSpectrumStyle);
            await vm.WaitForPendingUiSaveAsync();
            await vm.SaveCommand.Execute();
            await vm.WaitForPendingUiSaveAsync();

            using var reloaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await reloaded.LoadAsync();
            Assert.Equal(AccentPalettes.WinterId, reloaded.SelectedAccentPalette);
            Assert.Equal(SettingsViewModel.OffSpectrumStyle, reloaded.SelectedSpectrumStyle);

            reloaded.SelectedAccentPalette = AccentPalettes.AmberId;
            Assert.Equal("wave", reloaded.SelectedSpectrumStyle);
            await reloaded.WaitForPendingUiSaveAsync();
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LanguageChange_PreservesAndRelocalizesAccountWarning()
    {
        var accountStore = new MusicAccountStore(_mockStorage.Object);
        await accountStore.SetNeteaseCookieAsync("MUSIC_U=test-cookie");
        using var httpClient = new HttpClient(new StaticResponseHandler("{\"data\":{\"code\":200,\"profile\":null}}"));
        var vm = new SettingsViewModel(
            _mockLlm.Object,
            _mockStorage.Object,
            CreateTempSettingsFile(),
            accountStore,
            httpClient);

        try
        {
            await vm.RefreshAccountStatusAsync();
            Assert.Contains("昵称获取失败", vm.NeteaseAccountStatus);

            vm.SelectedLanguage = "en";

            Assert.Equal("Signed in (nickname unavailable; login may have expired)", vm.NeteaseAccountStatus);
        }
        finally
        {
            vm.Dispose();
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public void ResetListenerProfile_SecondClickWithinWindowExecutesClear()
    {
        var profile = new Mock<IListeningProfileService>();
        // 清除后有 RefreshProfileCard 刷新：Loose Moq 会返回 null 违反 GetSnapshot 非空契约
        profile.Setup(x => x.GetSnapshot()).Returns(ListenerProfileSnapshot.Empty);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        var originalText = vm.ResetProfileButtonText;

        try
        {
            // 首次点击：武装确认态，不执行清除
            vm.ResetListenerProfileCommand.Execute().Subscribe();
            profile.Verify(x => x.Reset(), Times.Never);
            Assert.NotEqual(originalText, vm.ResetProfileButtonText);

            // 5 秒窗口内第二次点击：执行清除并回到初始文案。
            // 命令体必须是同步的：CreateFromTask 在 Task.Delay 期间会忽略后续 Execute，确认点击会失效
            vm.ResetListenerProfileCommand.Execute().Subscribe();
            profile.Verify(x => x.Reset(), Times.Once);
            Assert.Equal(originalText, vm.ResetProfileButtonText);
        }
        finally
        {
            vm.Dispose();
        }
    }

    private static ListenerProfileSnapshot CreatePopulatedSnapshot() => new()
    {
        TotalEventsIngested = 42,
        TopArtists = new[]
        {
            new ArtistAffinity { Artist = "周杰伦", Score = 8.5, PlayCount = 32, LastPlayedAt = DateTime.Now },
            new ArtistAffinity { Artist = "林俊杰", Score = 4.2, PlayCount = 0, LastPlayedAt = DateTime.Now },
        },
        AvoidArtists = new[] { new ArtistAffinity { Artist = "张三", Score = -2.1 } },
        DislikeBlacklist = new[] { new ProfileMusicRef("晴天", "周杰伦") },
        Digest = new TasteDigestData
        {
            Text = "偏爱华语流行与抒情摇滚",
            StyleTags = new List<string> { "华语流行", "抒情" },
            GeneratedAt = new DateTime(2026, 10, 21),
        },
        CompletionRate = 0.85,
        HasCompletionSample = true,
        NewArtistRatio = 0.2,
        HasExplorationSample = true,
        DominantTimeBand = "night",
        PersonaTraits = new[] { ListeningPersona.Completionist, ListeningPersona.NightOwl },
        Impression = new ListenerImpressionData
        {
            Text = "直接爽快，偏好点歌多于闲聊",
            Traits = new List<string> { "直接", "爱点歌" },
            GeneratedAt = new DateTime(2026, 10, 22),
        },
    };

    [Fact]
    public void ProfileCard_PopulatedSnapshot_MapsAllSections()
    {
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(CreatePopulatedSnapshot());
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            // 切页命令是页 4 的刷新入口之一（另见弹层打开/开关翻转/清除）
            vm.ShowProfileTabCommand.Execute().Subscribe();

            Assert.True(vm.ProfileHasCard);
            Assert.Equal(string.Empty, vm.ProfileEmptyHint);
            Assert.True(vm.ProfileHasDigest);
            Assert.Equal("偏爱华语流行与抒情摇滚", vm.ProfileDigestText);
            Assert.Equal("更新于 2026/10/21", vm.ProfileDigestMeta);
            Assert.True(vm.ProfileHasStyleTags);
            Assert.Equal(new List<string> { "华语流行", "抒情" }, vm.ProfileStyleTagItems);
            // 听歌习惯特质经 TraitText 按界面语言映射（快照存稳定 key）
            Assert.True(vm.ProfileHasPersonaTraits);
            Assert.Equal(new List<string> { "爱完整听完", "深夜听歌" }, vm.ProfilePersonaTraitItems);
            Assert.True(vm.ProfileHasImpression);
            Assert.Equal("直接爽快，偏好点歌多于闲聊", vm.ProfileImpressionText);
            Assert.Equal("更新于 2026/10/22", vm.ProfileImpressionMeta);
            Assert.True(vm.ProfileHasImpressionTraits);
            Assert.Equal(new List<string> { "直接", "爱点歌" }, vm.ProfileImpressionTraitItems);
            Assert.True(vm.ProfileHasTopArtists);
            // 行内只列歌手名（印象优先），收听次数收进 Tooltip 详情
            Assert.Equal("周杰伦、林俊杰", vm.ProfileTopArtistsText);
            Assert.Equal("周杰伦 ×32、林俊杰", vm.ProfileTopArtistsDetail);
            Assert.True(vm.ProfileHasAvoidArtists);
            Assert.Equal("张三", vm.ProfileAvoidArtistsText);
            Assert.True(vm.ProfileHasBlacklist);
            var item = Assert.Single(vm.ProfileBlacklistItems);
            Assert.Equal("晴天 - 周杰伦", item.DisplayText);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void ProfileCard_EnglishLanguage_UsesEnglishCommaSeparator()
    {
        AppLanguage.Apply("zh");
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(CreatePopulatedSnapshot());
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.Equal("周杰伦、林俊杰", vm.ProfileTopArtistsText);

            vm.SelectedLanguage = "en";

            Assert.Equal("周杰伦, 林俊杰", vm.ProfileTopArtistsText);
            Assert.Equal("周杰伦 ×32, 林俊杰", vm.ProfileTopArtistsDetail);
        }
        finally
        {
            AppLanguage.Apply("zh");
            vm.Dispose();
        }
    }

    [Fact]
    public void ProfileCard_DataWithoutDigest_ShowsCardWithPlaceholderState()
    {
        // 已过冷启动有歌手/黑名单数据但 digest 未生成（LLM 未配置/归纳中/退避中）：
        // 卡片照常显示、digest 段走占位态，不得回退「还不太了解你」的虚假归因
        var snapshot = CreatePopulatedSnapshot();
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(new ListenerProfileSnapshot
        {
            TotalEventsIngested = snapshot.TotalEventsIngested,
            TopArtists = snapshot.TopArtists,
            DislikeBlacklist = snapshot.DislikeBlacklist,
        });
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.True(vm.ProfileHasCard);
            Assert.False(vm.ProfileHasDigest);
            Assert.Equal(string.Empty, vm.ProfileDigestText);
            Assert.True(vm.ProfileHasTopArtists);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void ProfileCard_EmptySnapshot_ShowsColdStartHintAndRelocalizes()
    {
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(ListenerProfileSnapshot.Empty);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.False(vm.ProfileHasCard);
            Assert.Contains("还不太了解你", vm.ProfileEmptyHint);

            // _onLanguageChanged 重建 VM 拼串文案（「更新于」/四态提示同源）
            AppLanguage.Apply("en");
            Assert.Contains("keep listening", vm.ProfileEmptyHint);
        }
        finally
        {
            vm.Dispose();
            AppLanguage.Apply("zh");
        }
    }

    [Fact]
    public void ProfileCard_DisabledToggle_ShowsPausedHint()
    {
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(CreatePopulatedSnapshot());
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            // 先证明有数据时卡片可见
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.True(vm.ProfileHasCard);

            // 关开关：toggle 订阅推服务 Enabled 并刷新卡片（GetSnapshot 此时返回 Empty 的暂停态）
            vm.ListenerProfileEnabled = false;
            profile.VerifySet(x => x.Enabled = false, Times.Once);
            Assert.False(vm.ProfileHasCard);
            Assert.Contains("学习已暂停", vm.ProfileEmptyHint);

            // 重开开关恢复卡片（再次刷新）
            vm.ListenerProfileEnabled = true;
            Assert.True(vm.ProfileHasCard);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void ProfileCard_NullService_CommandSafeAndCardHidden()
    {
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        try
        {
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.False(vm.ProfileHasCard);
            Assert.Equal(string.Empty, vm.ProfileEmptyHint);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void ProfileCard_ResetClearsCardBackToColdStart()
    {
        var populated = CreatePopulatedSnapshot();
        var hasData = true;
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot())
            .Returns(() => hasData ? populated : ListenerProfileSnapshot.Empty);
        profile.Setup(x => x.Reset()).Callback(() => hasData = false);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.True(vm.ProfileHasCard);

            // 二次确认清除后刷新回落冷启动态
            vm.ResetListenerProfileCommand.Execute().Subscribe();
            vm.ResetListenerProfileCommand.Execute().Subscribe();
            Assert.False(vm.ProfileHasCard);
            Assert.Contains("还不太了解你", vm.ProfileEmptyHint);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RemoveBlacklistItem_TrueBranch_ConfirmsAndRefreshesList()
    {
        var hasItem = true;
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(() => hasItem
            ? new ListenerProfileSnapshot { DislikeBlacklist = new[] { new ProfileMusicRef("晴天", "周杰伦") } }
            : ListenerProfileSnapshot.Empty);
        profile.Setup(x => x.RemoveDislikeEvents("晴天", "周杰伦"))
            .Returns(true)
            .Callback(() => hasItem = false);
        var recommendations = new Mock<IRecommendationService>();
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object, recommendationService: recommendations.Object);
        try
        {
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.True(vm.ProfileHasBlacklist);

            await vm.RemoveBlacklistItemCommand.Execute(new ProfileBlacklistItem("晴天", "周杰伦", "晴天 - 周杰伦"));

            profile.Verify(x => x.RemoveDislikeEvents("晴天", "周杰伦"), Times.Once);
            recommendations.Verify(x => x.RemoveDislikeFeedback("晴天", "周杰伦"), Times.Once);
            Assert.False(vm.ProfileHasBlacklist);
            Assert.Contains("已移除", vm.StatusMessage);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RemoveBlacklistItem_FalseBranch_SilentRefreshWithoutConfirmation()
    {
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(new ListenerProfileSnapshot
        {
            DislikeBlacklist = new[] { new ProfileMusicRef("晴天", "周杰伦") },
        });
        profile.Setup(x => x.RemoveDislikeEvents(It.IsAny<string?>(), It.IsAny<string?>())).Returns(false);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            await vm.RemoveBlacklistItemCommand.Execute(new ProfileBlacklistItem("晴天", "周杰伦", "晴天 - 周杰伦"));

            // false（陈旧条目滑出 180 天窗/无匹配）：仅刷新列表，不发「已移除」的假确认
            Assert.True(vm.ProfileHasBlacklist);
            Assert.DoesNotContain("已移除", vm.StatusMessage);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RegenerateDigest_PassesForce_ReportsSuccessWhenDigestChanged()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var digestText = "旧归纳";
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(() => new ListenerProfileSnapshot
        {
            Digest = new TasteDigestData { Text = digestText },
        });
        profile.Setup(x => x.RefreshDigestAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(async (CancellationToken cancellationToken, bool force) =>
            {
                await gate.Task;
                digestText = "新归纳";
            });
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            var run = vm.RegenerateDigestCommand.Execute();
            // Execute 把命令体调度到线程池：标志翻转与本测试续体无顺序保证，
            // 带预算轮询（同 TTS 事件轮询惯例），线程池饥饿不假红
            for (var i = 0; i < 200 && !vm.IsRegeneratingDigest; i++)
                await Task.Delay(10);
            Assert.True(vm.IsRegeneratingDigest);

            gate.SetResult();
            await run;

            Assert.False(vm.IsRegeneratingDigest);
            // force 实参锚定：漏传会静默落回自动触发语义，测试必须挡住
            profile.Verify(x => x.RefreshDigestAsync(It.IsAny<CancellationToken>(), true), Times.Once);
            Assert.Contains("已重新归纳", vm.StatusMessage);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RegenerateDigest_UnchangedDigest_ReportsNotCompleted()
    {
        // 服务全内吞（LLM 未配置/归纳失败/门槛未过/在途跳过）时 digest 不变：
        // 反馈必须诚实说「未完成」而不是假装成功
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(new ListenerProfileSnapshot
        {
            Digest = new TasteDigestData { Text = "归纳" },
        });
        profile.Setup(x => x.RefreshDigestAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            await vm.RegenerateDigestCommand.Execute();
            Assert.Contains("归纳未完成", vm.StatusMessage);
            Assert.False(vm.IsRegeneratingDigest);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RegenerateDigest_AlsoForcesImpressionRefresh()
    {
        // 「重新归纳」按钮统一管口味与印象两段：impression 也必须带 force 实参
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(new ListenerProfileSnapshot
        {
            Digest = new TasteDigestData { Text = "归纳" },
        });
        profile.Setup(x => x.RefreshDigestAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        profile.Setup(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            await vm.RegenerateDigestCommand.Execute();
            profile.Verify(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), true), Times.Once);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task RegenerateDigest_ColdStartDigestNoOpImpressionChanged_ReportsSuccess()
    {
        // digest 的 force 不跳 30 事件冷启动门槛（服务内静默 no-op）、印象的 force 要求有聊天
        // 素材——只聊天不收听的用户点「重新归纳」时，印象变化也必须如实报成功，
        // 防止「归纳未完成」对成功路径说谎
        var impression = new ListenerImpressionData { Text = "旧印象" };
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(() => new ListenerProfileSnapshot
        {
            TotalEventsIngested = 3,
            Impression = impression,
        });
        profile.Setup(x => x.RefreshImpressionAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Callback(() => impression = new ListenerImpressionData
            {
                Text = "新印象",
                GeneratedAt = DateTime.Now,
            })
            .Returns(Task.CompletedTask);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            await vm.RegenerateDigestCommand.Execute();
            Assert.Contains("已重新归纳", vm.StatusMessage);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public void ProfileCard_OnlyImpression_ShowsCard()
    {
        // 只聊天不收听的新用户：性格印象有（8 条消息水位）但口味三态全空（30 事件门槛未到）
        // ——卡片必须可见，否则印象段恰好在它的目标场景不可达
        var profile = new Mock<IListeningProfileService>();
        profile.Setup(x => x.GetSnapshot()).Returns(new ListenerProfileSnapshot
        {
            Impression = new ListenerImpressionData { Text = "喜欢在深夜点老歌" },
        });
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            listeningProfile: profile.Object);
        try
        {
            vm.ShowProfileTabCommand.Execute().Subscribe();
            Assert.True(vm.ProfileHasCard);
            Assert.True(vm.ProfileHasImpression);
            Assert.Equal("喜欢在深夜点老歌", vm.ProfileImpressionText);
            Assert.False(vm.ProfileHasDigest);
            Assert.False(vm.ProfileHasTopArtists);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task DiagnoseSources_RendersPerSourceClassifiedResults()
    {
        // 聚合服务双源：网易 code=0 → 登录态/代理失效；酷狗未登录 → 未登录分类文案
        var handler = new StaticResponseHandler("{\"code\":0}");
        using var client = new HttpClient(handler);
        var musicSearch = new MusicSourceBroker(client);
        var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile(),
            musicSearch: musicSearch);

        try
        {
            await vm.DiagnoseSourcesCommand.Execute();
            Assert.Contains("未登录", vm.SourceDiagnosticsText);
            Assert.Contains("登录态或本地服务异常", vm.SourceDiagnosticsText);
            Assert.False(vm.IsDiagnosingSources);

            vm.SelectedLanguage = "en";
            // 账号状态后缀仅存在于含实验性源（Node 代理）的构建；无 Node 核心构建下不拼接
            if (vm.HasExperimentalProviders)
            {
                Assert.Contains("NetEase account:", vm.SourceDiagnosticsText);
                Assert.DoesNotContain("网易云账号：", vm.SourceDiagnosticsText);
            }
        }
        finally
        {
            vm.Dispose();
            AppLanguage.Apply("zh");
        }
    }

    private sealed class StaticResponseHandler(string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content)
            });
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            => send(request);
    }

    private static Task<HttpResponseMessage> RefusedResponse()
        => Task.FromException<HttpResponseMessage>(new HttpRequestException(
            "refused", new System.Net.Sockets.SocketException(
                (int)System.Net.Sockets.SocketError.ConnectionRefused)));

    private static HttpResponseMessage JsonResponse(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static async Task WaitForStatusAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(100);
        }
        Assert.True(condition(), "status did not reach the expected value in time");
    }

    // 1x1 PNG：CreateBitmap 解码失败会自吞并继续轮询，base64 本身合法即可
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    [Fact]
    public async Task KugouQrLogin_LocalProxyUnavailable_ShowsServiceStatusAndStopsPolling()
    {
        var checkCalls = 0;
        var handler = new RoutingHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/login/qr/check"))
            {
                checkCalls++;
                return RefusedResponse();
            }

            return Task.FromResult(JsonResponse(
                $"{{\"data\":{{\"qrcode\":\"KEY\",\"qrcode_img\":\"data:image/png;base64,{TinyPngBase64}\"}}}}"));
        });
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
            CreateTempSettingsFile(), httpClient: new HttpClient(handler));

        vm.KugouQrLoginCommand.Execute().Subscribe();
        await WaitForStatusAsync(() =>
            vm.KugouAccountStatus.Contains("不可用") || vm.KugouAccountStatus.Contains("unavailable"));

        // 轮询在服务不可用后终止：等待两个轮询周期调用数不再增长
        var callsAfterFailure = checkCalls;
        await Task.Delay(3500);
        Assert.Equal(callsAfterFailure, checkCalls);
        Assert.True(callsAfterFailure <= 2, $"unexpected poll count: {callsAfterFailure}");
    }

    [Fact]
    public async Task NeteaseQrLogin_LocalProxyUnavailable_ShowsServiceStatusAndStopsPolling()
    {
        var checkCalls = 0;
        var handler = new RoutingHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/login/qr/check"))
            {
                checkCalls++;
                return RefusedResponse();
            }

            if (path.Contains("/login/qr/create"))
                return Task.FromResult(JsonResponse(
                    $"{{\"data\":{{\"qrimg\":\"data:image/png;base64,{TinyPngBase64}\"}}}}"));

            return Task.FromResult(JsonResponse("{\"data\":{\"unikey\":\"KEY\"}}"));
        });
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
            CreateTempSettingsFile(), httpClient: new HttpClient(handler));

        vm.NeteaseQrLoginCommand.Execute().Subscribe();
        await WaitForStatusAsync(() =>
            vm.NeteaseAccountStatus.Contains("不可用") || vm.NeteaseAccountStatus.Contains("unavailable"));

        var callsAfterFailure = checkCalls;
        await Task.Delay(3500);
        Assert.Equal(callsAfterFailure, checkCalls);
        Assert.True(callsAfterFailure <= 2, $"unexpected poll count: {callsAfterFailure}");
    }

    [Fact]
    public async Task KugouQrLogin_CreateSessionConnectionRefused_ShowsServiceNotReady()
    {
        var handler = new RoutingHandler(_ => RefusedResponse());
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
            CreateTempSettingsFile(), httpClient: new HttpClient(handler));

        vm.KugouQrLoginCommand.Execute().Subscribe();
        await WaitForStatusAsync(() =>
            vm.KugouAccountStatus.Contains("本地酷狗服务未就绪") ||
            vm.KugouAccountStatus.Contains("local Kugou service not ready"));
    }

    [Fact]
    public async Task KugouQrLogin_CreateSessionUpstream502_ShowsUpstreamFailureInsteadOfServiceNotReady()
    {
        var handler = new RoutingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
            CreateTempSettingsFile(), httpClient: new HttpClient(handler));

        vm.KugouQrLoginCommand.Execute().Subscribe();
        await WaitForStatusAsync(() =>
            vm.KugouAccountStatus.Contains("酷狗接口暂不可用") ||
            vm.KugouAccountStatus.Contains("Kugou API unavailable"));

        Assert.DoesNotContain("本地酷狗服务未就绪", vm.KugouAccountStatus);
        Assert.DoesNotContain("local Kugou service not ready", vm.KugouAccountStatus);
    }

    [Fact]
    public async Task KugouQrLogin_CreateSessionPending_ShowsFetchingStatusImmediately()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RoutingHandler(_ => gate.Task);
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
            CreateTempSettingsFile(), httpClient: new HttpClient(handler));

        vm.KugouQrLoginCommand.Execute().Subscribe();
        await WaitForStatusAsync(() =>
            vm.KugouAccountStatus.Contains("正在获取二维码") ||
            vm.KugouAccountStatus.Contains("Fetching QR code"));

        gate.TrySetResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        await WaitForStatusAsync(() =>
            vm.KugouAccountStatus.Contains("酷狗接口暂不可用") ||
            vm.KugouAccountStatus.Contains("Kugou API unavailable"));
    }

    [Fact]
    public async Task NeteaseQrLogin_CreateSessionUpstream500_ShowsUpstreamFailureInsteadOfServiceNotReady()
    {
        var handler = new RoutingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object,
            CreateTempSettingsFile(), httpClient: new HttpClient(handler));

        vm.NeteaseQrLoginCommand.Execute().Subscribe();
        await WaitForStatusAsync(() =>
            vm.NeteaseAccountStatus.Contains("网易云接口暂不可用") ||
            vm.NeteaseAccountStatus.Contains("NetEase API unavailable"));

        Assert.DoesNotContain("本地音乐服务未就绪", vm.NeteaseAccountStatus);
        Assert.DoesNotContain("local music service not ready", vm.NeteaseAccountStatus);
    }

    [Fact]
    public async Task SelectingLocalProvider_EnumeratesModelsIntoDropdown()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            // 云端（anthropic 无 Key）返回空列表：切走后不能拿本地模型名建议云端用户
            _mockLlm.Setup(x => x.ListModelsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<string>());
            _mockLlm.Setup(x => x.ListModelsAsync("local", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<string> { "qwen3.5:9b", "qwen3.5:4b-16k" });
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            vm.SelectedProvider = "local";

            await WaitForStatusAsync(() => vm.LocalModels.Count == 2);
            // 下拉候选按名称排序，与 ollama list 观感一致
            Assert.Equal(new[] { "qwen3.5:4b-16k", "qwen3.5:9b" }, vm.LocalModels);

            // 切回云端清空候选（误选本地模型名调云端 API 必失败）
            vm.SelectedProvider = "anthropic";
            await WaitForStatusAsync(() => vm.LocalModels.Count == 0);
            _mockLlm.Verify(x => x.ListModelsAsync("local", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SelectingCloudProviderWithKey_EnumeratesRemoteModels()
    {
        // 云端下拉枚举：Key 就位（输入或档案回填）即拉 /models 候选，免手打模型名
        var settingsFile = CreateTempSettingsFile();
        try
        {
            _mockLlm.Setup(x => x.ListModelsAsync("openai", It.IsAny<string?>(), "sk-test", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<string> { "gpt-4o-mini", "deepseek-chat" });
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            // 默认 openai；Key 后到（粘贴/回填）也要触发枚举
            vm.ApiKey = "sk-test";

            await WaitForStatusAsync(() => vm.LocalModels.Count == 2);
            Assert.Equal(new[] { "deepseek-chat", "gpt-4o-mini" }, vm.LocalModels);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task LoadingWithCloudProvider_EnumeratesFromCredentialSlotKey()
    {
        // 云端用户重开应用即有下拉候选：凭据槽回填的 Key 在尾部补拉前就位，
        // 枚举请求携带真实 Key（尾部补拉无条件化——恢复 local 限定此测试即红）
        var settingsFile = CreateTempSettingsFile();
        try
        {
            File.WriteAllText(settingsFile, """{"llm_provider":"openai","llm_model":"m"}""");
            _mockLlm.Setup(x => x.ListModelsAsync("openai", It.IsAny<string?>(), "slot-key", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<string> { "deepseek-chat" });
            _mockStorage.Setup(x => x.GetApiKeyAsync("llm.openai")).ReturnsAsync("slot-key");

            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();

                await WaitForStatusAsync(() => vm.LocalModels.Count == 1);
                Assert.Equal(new[] { "deepseek-chat" }, vm.LocalModels);
                // 加载期赋值被 _isLoading 屏蔽，只应发出尾部补拉这一次请求
                _mockLlm.Verify(x => x.ListModelsAsync("openai", It.IsAny<string?>(), "slot-key", It.IsAny<CancellationToken>()), Times.Once);
            }
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task EditingLocalBaseUrl_DebouncesAndUsesLatestEndpoint()
    {
        var requestedUrls = new List<string?>();
        _mockLlm.Setup(x => x.ListModelsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string?, string?, string?, CancellationToken>((_, url, _, _) => requestedUrls.Add(url))
            .ReturnsAsync((string? provider, string? url, string? key, CancellationToken _) => new List<string> { url! });
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        // 先切 local 再设地址：切换会按档案载入字段（无档案清空），后设值才不被联动冲掉
        vm.SelectedProvider = "local";
        vm.BaseUrl = "http://localhost:11434/v1";
        await WaitForStatusAsync(() => vm.LocalModels.Contains("http://localhost:11434/v1"));

        vm.BaseUrl = "http://localhost:199";
        vm.BaseUrl = "http://localhost:19999/v1";
        Assert.Empty(vm.LocalModels);
        await WaitForStatusAsync(() => vm.LocalModels.Contains("http://localhost:19999/v1"));

        Assert.Equal(new[] { "http://localhost:11434/v1", "http://localhost:19999/v1" }, requestedUrls);
        _mockLlm.Verify(x => x.Configure(It.IsAny<LLMConfig>()), Times.Never);
    }

    [Fact]
    public async Task LocalModels_OldEndpointResponseCannotOverwriteNewEndpoint()
    {
        var oldResponse = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLlm.Setup(x => x.ListModelsAsync("local", "http://old/v1", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => oldStarted.TrySetResult())
            .Returns(oldResponse.Task);
        _mockLlm.Setup(x => x.ListModelsAsync("local", "http://new/v1", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "new-model" });
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        // 先切 local 再设地址：切换会按档案载入字段（无档案清空），后设值才不被联动冲掉
        vm.SelectedProvider = "local";
        vm.BaseUrl = "http://old/v1";
        await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        vm.BaseUrl = "http://new/v1";
        await WaitForStatusAsync(() => vm.LocalModels.Contains("new-model"));
        oldResponse.SetResult(new List<string> { "old-model" });
        // 让旧请求的 await 续体跑完，再确认迟到结果没有覆盖新端点候选。
        await Task.Delay(200);
        Assert.Equal(new[] { "new-model" }, vm.LocalModels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalModels_LeavingLocalOrDisposingRejectsPendingResult(bool dispose)
    {
        var response = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLlm.Setup(x => x.ListModelsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => started.TrySetResult())
            .Returns(response.Task);
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        vm.SelectedProvider = "local";
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (dispose)
            vm.Dispose();
        else
            vm.SelectedProvider = "openai";
        response.SetResult(new List<string> { "late-model" });
        await Task.Delay(200);

        Assert.Empty(vm.LocalModels);
    }

    [Fact]
    public async Task LoadingWithLocalProvider_EnumeratesAfterBaseUrlFullyLoaded()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            // llm_provider 在 settings 里排在 llm_base_url 之前：若枚举被加载期赋值触发，
            // 会拿着尚未读取的自定义 BaseUrl（空）走默认端点——此处锚定补拉发生在加载完成后，
            // 且经入参拿到已读齐的 BaseUrl
            File.WriteAllText(settingsFile,
                """{"llm_provider":"local","llm_base_url":"http://127.0.0.1:19999/v1","llm_model":"m"}""");
            string? requestedBaseUrl = null;
            _mockLlm.Setup(x => x.ListModelsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback<string?, string?, string?, CancellationToken>((_, baseUrl, _, _) => requestedBaseUrl = baseUrl)
                .ReturnsAsync(new List<string>());

            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                await WaitForStatusAsync(() => requestedBaseUrl != null);

                Assert.Equal("http://127.0.0.1:19999/v1", requestedBaseUrl);
                // 恰好一次：加载期被 _isLoading 屏蔽 + 加载完成后补拉一次
                _mockLlm.Verify(x => x.ListModelsAsync("local", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
            }
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SelectingLocalProvider_DoesNotTouchLiveServiceConfig()
    {
        // 翻看 provider 下拉（不保存）不能改运行中服务的聊天配置：
        // 电台在播时改配置会把 DJ 链路打到错误端点，且切回云端不恢复
        var settingsFile = CreateTempSettingsFile();
        try
        {
            _mockLlm.Setup(x => x.ListModelsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<string> { "m" });
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            vm.SelectedProvider = "local";
            await WaitForStatusAsync(() => vm.LocalModels.Count == 1);
            vm.SelectedProvider = "anthropic";
            await Task.Delay(200);

            _mockLlm.Verify(x => x.Configure(It.IsAny<LLMConfig>()), Times.Never);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Theory]
    [InlineData("deepseek", "openai", "https://api.deepseek.com/v1", "deepseek-chat")]
    [InlineData("zhipu", "openai", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash")]
    [InlineData("kimi", "openai", "https://api.moonshot.cn/v1", "kimi-k2.5")]
    [InlineData("qwen", "openai", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus")]
    [InlineData("minimax", "openai", "https://api.minimaxi.com/v1", "MiniMax-M2.5")]
    [InlineData("siliconflow", "openai", "https://api.siliconflow.cn/v1", "deepseek-ai/DeepSeek-V3")]
    [InlineData("doubao", "openai", "https://ark.cn-beijing.volces.com/api/v3", "doubao-seed-1-6-250615")]
    [InlineData("openai", "openai", "https://api.openai.com/v1", "gpt-4o-mini")]
    [InlineData("anthropic", "anthropic", "https://api.anthropic.com/v1", "claude-sonnet-4-5")]
    [InlineData("gemini", "openai", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash")]
    [InlineData("ollama", "local", "http://localhost:11434/v1", "")]
    public void ApplyLlmPreset_SetsProviderBaseUrlAndModel_ForAllPresets(
        string presetId, string expectedProvider, string expectedBaseUrl, string expectedModel)
    {
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        vm.ApplyLlmPresetCommand.Execute(presetId).Subscribe();

        Assert.Equal(presetId, vm.ActivePresetId);
        Assert.Equal(expectedProvider, vm.SelectedProvider);
        Assert.Equal(expectedBaseUrl, vm.BaseUrl);
        Assert.Equal(expectedModel, vm.Model);
        Assert.NotEmpty(vm.StatusMessage);
    }

    [Fact]
    public void ApplyLlmPreset_FromLocalToCloud_PreservesExistingKeyAndOverwritesProfile()
    {
        _mockStorage.Setup(x => x.GetApiKeyAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());

        // 为 DeepSeek 填写 Key
        vm.ApplyLlmPresetCommand.Execute("deepseek").Subscribe();
        vm.ApiKey = "sk-deepseek-key";

        // 切到本地模型，再切到智谱 GLM：智谱不应串入 DeepSeek 的 Key
        vm.ApplyLlmPresetCommand.Execute("ollama").Subscribe();
        Assert.False(vm.LlmNeedsApiKey);

        vm.ApplyLlmPresetCommand.Execute("zhipu").Subscribe();
        Assert.Equal("zhipu", vm.ActivePresetId);
        Assert.Equal("openai", vm.SelectedProvider);
        Assert.Equal("https://open.bigmodel.cn/api/paas/v4", vm.BaseUrl);
        // 首位即默认模型：稳且快的免费 glm-4-flash；glm-4.7-flash 紧随其后同样标「免费」；
        // 官方已安排下线的 glm-4.5-flash 保留在列，已选中它的老用户芯片选中态才不失配
        Assert.Equal("glm-4-flash", vm.Model);
        Assert.Contains("glm-4.5-flash", vm.QuickModelOptions.Select(option => option.ModelId));
        Assert.Equal(string.Empty, vm.ApiKey);
        Assert.True(vm.LlmNeedsApiKey);

        // 切回 DeepSeek：原服务商的配置与 Key 完整恢复
        vm.ApplyLlmPresetCommand.Execute("deepseek").Subscribe();
        Assert.Equal("deepseek", vm.ActivePresetId);
        Assert.Equal("openai", vm.SelectedProvider);
        Assert.Equal("https://api.deepseek.com/v1", vm.BaseUrl);
        Assert.Equal("deepseek-chat", vm.Model);
        Assert.Equal("sk-deepseek-key", vm.ApiKey);
        Assert.True(vm.LlmNeedsApiKey);
        _mockLlm.Verify(x => x.Configure(It.IsAny<LLMConfig>()), Times.Never);
    }

    [Fact]
    public void ApplyLlmPreset_StatusMessage_RefreshesWithLanguage()
    {
        using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, CreateTempSettingsFile());
        vm.ApplyLlmPresetCommand.Execute("deepseek").Subscribe();
        Assert.Contains("已填入", vm.StatusMessage);

        AppLanguage.Apply("en");
        try
        {
            Assert.Contains("Applied", vm.StatusMessage);
        }
        finally
        {
            AppLanguage.Apply("zh");
        }
    }

    // ===== 设置持久化防覆盖回归（2026-10-29 诊断：旧版本构建保存会把新版键从
    // settings.json 整个删除，且加载侧缺键静默回默认值后被自动保存固化）=====

    private static string WriteSeedSettings(string settingsFile, string accentPalette)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["llm_provider"] = "local",
            ["accent_palette"] = accentPalette,
            ["future_probe_key"] = new Dictionary<string, object?> { ["v"] = 7 },
        });
        File.WriteAllText(settingsFile, json);
        return json;
    }

    [Fact]
    public async Task SaveUiState_AfterLoad_PreservesUnknownDiskKeys()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            WriteSeedSettings(settingsFile, "amber");
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                Assert.Equal("amber", vm.SelectedAccentPalette);

                vm.SelectedAccentPalette = "synthwave";
                await vm.SaveUiStateCommand.Execute();
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(settingsFile));
            var root = doc.RootElement;
            Assert.Equal("synthwave", root.GetProperty("accent_palette").GetString());
            // 盘上存在而本次负载不含的键必须原样带回：降级窗口跑旧构建不再永久丢新键
            Assert.True(root.TryGetProperty("future_probe_key", out var probe), "unknown disk key must survive saves");
            Assert.Equal(7, probe.GetProperty("v").GetInt32());
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveUiState_BeforeLoad_KeepsExistingFileIntact()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var original = WriteSeedSettings(settingsFile, "amber");
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            // 从未 LoadAsync：VM 全默认，自动保存必须拒绝覆盖盘上配置
            vm.SelectedAccentPalette = "ice";
            await vm.SaveUiStateCommand.Execute();

            Assert.Equal(original, File.ReadAllText(settingsFile));
            Assert.False(File.Exists(settingsFile + ".bak"));
            // 自动保存路径是"静默"拦截：不出状态消息打扰用户（仅日志告警），
            // 提示只留给显式保存（保存按钮）路径
            Assert.DoesNotContain("阻止", vm.StatusMessage);
            Assert.DoesNotContain("blocked", vm.StatusMessage);
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveCommand_BeforeLoad_BlocksAndReportsStatus()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var original = WriteSeedSettings(settingsFile, "amber");
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            await vm.SaveCommand.Execute();

            Assert.Equal(original, File.ReadAllText(settingsFile));
            // 显式保存（保存按钮）须给出可见反馈，静默吞掉会让用户以为已保存
            Assert.True(
                vm.StatusMessage.Contains("阻止") || vm.StatusMessage.Contains("blocked"),
                $"unexpected status: {vm.StatusMessage}");
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveUiState_AfterFailedLoad_KeepsExistingFileIntact()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var original = WriteSeedSettings(settingsFile, "amber");
            // 加载第一步（凭据槽读取）即抛：LoadCoreAsync 吞异常返回，VM 停在全默认
            var failingStorage = new Mock<ISecureStorage>();
            failingStorage.Setup(x => x.GetApiKeyAsync(It.IsAny<string>()))
                .Throws(new IOException("boom"));
            using var vm = new SettingsViewModel(_mockLlm.Object, failingStorage.Object, settingsFile);

            await vm.LoadAsync();
            await vm.SaveUiStateCommand.Execute();

            Assert.Equal(original, File.ReadAllText(settingsFile));
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public async Task SaveUiState_AfterLoadOfCorruptFile_RepairsFile()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            File.WriteAllText(settingsFile, "{ not valid json");
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);

            await vm.LoadAsync();
            // 加载流程完整跑完（盘上损坏读到 null）不属"未加载"：保存放行，坏文件得以修复，
            // 守卫不得把损坏文件锁死成永远无法通过 UI 修复
            await vm.SaveUiStateCommand.Execute();

            using var doc = JsonDocument.Parse(File.ReadAllText(settingsFile));
            Assert.Equal("mint", doc.RootElement.GetProperty("accent_palette").GetString());
        }
        finally
        {
            File.Delete(settingsFile);
            File.Delete(settingsFile + ".bak");
        }
    }

    [Fact]
    public void ThemeMode_Default_IsDark()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            Assert.Equal(ThemeModes.Dark, vm.SelectedThemeMode);
            Assert.Equal(3, vm.ThemeModeOptions.Count);
            Assert.Contains(vm.ThemeModeOptions, o => o.Id == ThemeModes.System);
            Assert.Contains(vm.ThemeModeOptions, o => o.Id == ThemeModes.Dark);
            Assert.Contains(vm.ThemeModeOptions, o => o.Id == ThemeModes.Light);
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task ThemeMode_SaveAndLoad_PreservesValue()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                vm.SelectedThemeMode = ThemeModes.Dark;
                await vm.SaveUiStateCommand.Execute();
                await vm.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            using (var loaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await loaded.LoadAsync();
                Assert.Equal(ThemeModes.Dark, loaded.SelectedThemeMode);
                Assert.True(loaded.IsDarkMode);
            }

            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                vm.SelectedThemeMode = ThemeModes.Light;
                await vm.SaveUiStateCommand.Execute();
                await vm.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // 锁定写键：文件必须落 theme_mode（防保存通道静默退化为仅写 is_dark_mode）
            using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(settingsFile)))
            {
                Assert.Equal("light", doc.RootElement.GetProperty("theme_mode").GetString());
            }

            using (var loaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await loaded.LoadAsync();
                Assert.Equal(ThemeModes.Light, loaded.SelectedThemeMode);
                Assert.False(loaded.IsDarkMode);
            }
        }
        finally
        {
            DeleteTempSettingsFiles(settingsFile);
        }
    }

    [Fact]
    public async Task ThemeMode_LoadPrefersThemeModeOverLegacyDarkMode()
    {
        // theme_mode 是权威键：与 is_dark_mode 并存时必须压过 legacy 值（防读取通道
        // 静默退化为仅读 is_dark_mode——双键保存下该退化会被兜底掩盖成恒绿）
        var settingsFile = CreateTempSettingsFile();
        try
        {
            await File.WriteAllTextAsync(settingsFile, """{"theme_mode": "light", "is_dark_mode": true}""");
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                Assert.Equal(ThemeModes.Light, vm.SelectedThemeMode);
                Assert.False(vm.IsDarkMode);
            }
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task ThemeMode_LegacyDarkModeConfig_MigratesCorrectly()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            await File.WriteAllTextAsync(settingsFile, """{"is_dark_mode": false}""");
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                Assert.Equal(ThemeModes.Light, vm.SelectedThemeMode);
                Assert.False(vm.IsDarkMode);
            }

            await File.WriteAllTextAsync(settingsFile, """{"is_dark_mode": true}""");
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                Assert.Equal(ThemeModes.Dark, vm.SelectedThemeMode);
                Assert.True(vm.IsDarkMode);
            }
        }
        finally
        {
            File.Delete(settingsFile);
        }
    }

    [Fact]
    public async Task RequestUiStateSave_RapidConsecutiveChanges_CoalescesAndPersistsFinalState()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var storage = new Mock<ISecureStorage>();
            storage.Setup(x => x.GetApiKeyAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
            storage.Setup(x => x.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Returns(async () =>
                {
                    saveEntered.TrySetResult();
                    await releaseSave.Task;
                });

            using var vm = new SettingsViewModel(_mockLlm.Object, storage.Object, settingsFile);
            await vm.LoadAsync();
            vm.ApiKey = "sk-test-123";

            // 1) 让 SaveCommand 持有 _saveGate 并卡在凭据写入处，稳定复现“保存正在进行中”窗口
            var inFlightSave = vm.SaveCommand.Execute().ToTask();
            await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2) 在保存窗口内连续触发多次 UI 状态变更与保存请求（首轮进入等锁态，后续合并为待补写）
            vm.SelectedSpectrumStyle = "mirror";
            vm.RequestUiStateSave();
            vm.SelectedThemeMode = ThemeModes.Light;
            vm.SelectedAccentPalette = AccentPalettes.IceId;
            vm.SelectedSpectrumStyle = "wave";
            vm.RequestUiStateSave();

            // 3) 放行首轮 SaveCommand；合并队列必须自动补写最终状态而非静默丢失
            releaseSave.SetResult();
            await inFlightSave.WaitAsync(TimeSpan.FromSeconds(5));
            // 等待合并保存后台循环彻底写盘退出，避免外层断言命中首轮写入后在 finally 与在途写盘抢占文件句柄
            await vm.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            var persisted = false;
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(settingsFile))
                {
                    try
                    {
                        var json = await File.ReadAllTextAsync(settingsFile);
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("spectrum_style", out var s) && s.GetString() == "wave" &&
                            root.TryGetProperty("accent_palette", out var a) && a.GetString() == AccentPalettes.IceId &&
                            root.TryGetProperty("theme_mode", out var t) && t.GetString() == ThemeModes.Light)
                        {
                            persisted = true;
                            break;
                        }
                    }
                    catch (IOException)
                    {
                    }
                    catch (JsonException)
                    {
                    }
                }
                await Task.Delay(20);
            }

            Assert.True(persisted, "连续快速触发 UI 状态保存后，settings.json 必须保留最终状态");
        }
        finally
        {
            DeleteTempSettingsFiles(settingsFile);
        }
    }

    [Fact]
    public async Task RequestUiStateSave_DisposeDrainsBackgroundDiskIo_AllowsImmediateCleanup()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            await File.WriteAllTextAsync(settingsFile, """{"theme_mode": "dark", "custom_preserved_key": 42}""");
            var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            try
            {
                await vm.LoadAsync();
                vm.SelectedThemeMode = ThemeModes.Light;
                vm.SelectedAccentPalette = AccentPalettes.IceId;
                vm.SelectedSpectrumStyle = "wave";
                vm.RequestUiStateSave();
            }
            finally
            {
                // 即使调用方未先 await WaitForPendingUiSaveAsync 就立即 Dispose，
                // 在途写盘任务也应被可靠收敛，避免立刻清理临时文件时发生句柄占用冲突
                vm.Dispose();
            }

            DeleteTempSettingsFiles(settingsFile);
            Assert.False(File.Exists(settingsFile));
            Assert.False(File.Exists(settingsFile + ".bak"));
            Assert.False(File.Exists(settingsFile + ".tmp"));
            await vm.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            DeleteTempSettingsFiles(settingsFile);
        }
    }

    [Fact]
    public async Task SelectedCharacterId_PersistsAcrossSaveAndLoad_AndFallsBackOnUnknown()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using (var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await vm.LoadAsync();
                Assert.Equal("haru", vm.SelectedCharacterId);

                vm.SelectedCharacterId = "hiyori";
                vm.RequestUiStateSave();
                await vm.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            var json = await File.ReadAllTextAsync(settingsFile);
            using (var doc = System.Text.Json.JsonDocument.Parse(json))
            {
                Assert.Equal("hiyori", doc.RootElement.GetProperty("selected_character_id").GetString());
            }

            using (var reloaded = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await reloaded.LoadAsync();
                Assert.Equal("hiyori", reloaded.SelectedCharacterId);
                Assert.Equal("hiyori", reloaded.SelectedCharacter?.Id);

                // 轻量 UI 保存不得把未提交的主播人设草稿落盘，也不得误触发 CharacterSettingsChanged
                var characterChangedCount = 0;
                reloaded.CharacterSettingsChanged += () => characterChangedCount++;
                reloaded.CharacterPersonality = "unsaved draft personality";
                reloaded.SelectedCharacterId = "mao";
                reloaded.RequestUiStateSave();
                await reloaded.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, characterChangedCount);
                Assert.Null(reloaded.GetOverride("hiyori"));

                // 同一实例重载缺失 selected_character_id 的配置时应重置回默认 haru
                await File.WriteAllTextAsync(settingsFile, """{"theme_mode": "dark"}""");
                await reloaded.LoadAsync();
                Assert.Equal("haru", reloaded.SelectedCharacterId);
                Assert.Equal("haru", reloaded.SelectedCharacter?.Id);
            }

            // 未知或非法主播 ID 应回退到默认主播 haru (Lumen)
            await File.WriteAllTextAsync(settingsFile, """{"selected_character_id": "nonexistent_dj"}""");
            using (var fallback = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile))
            {
                await fallback.LoadAsync();
                Assert.Equal("haru", fallback.SelectedCharacterId);
                Assert.Equal("haru", fallback.SelectedCharacter?.Id);
            }
        }
        finally
        {
            DeleteTempSettingsFiles(settingsFile);
        }
    }

    [Fact]
    public async Task SaveCommand_CommitsSelectedCharacterAndFiresChangeEventEvenWhenSwitchingBack()
    {
        var settingsFile = CreateTempSettingsFile();
        try
        {
            using var vm = new SettingsViewModel(_mockLlm.Object, _mockStorage.Object, settingsFile);
            await vm.LoadAsync();
            Assert.Equal("haru", vm.SelectedCharacterId);

            var changeCount = 0;
            vm.CharacterSettingsChanged += () => changeCount++;

            // 1. 仅在设置页切换下拉并触发轻量 UI 保存，不应提交新主播或触发事件
            var vega = vm.Characters.Single(c => c.Id == "ren");
            vm.SelectedCharacter = vega;
            vm.RequestUiStateSave();
            await vm.WaitForPendingUiSaveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("haru", vm.SelectedCharacterId);
            Assert.Equal(0, changeCount);

            // 2. 显式保存：提交新主播、写入 selected_character_id 并触发 CharacterSettingsChanged
            await vm.SaveCommand.Execute().FirstAsync();
            Assert.Equal("ren", vm.SelectedCharacterId);
            Assert.Equal(1, changeCount);

            using (var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(settingsFile)))
            {
                Assert.Equal("ren", doc.RootElement.GetProperty("selected_character_id").GetString());
            }

            // 3. 切回默认主播并保存，再切回 Vega（此时二者均已有完全一致的覆盖项）仍须触发切换事件
            var lumen = vm.Characters.Single(c => c.Id == "haru");
            vm.SelectedCharacter = lumen;
            await vm.SaveCommand.Execute().FirstAsync();
            Assert.Equal("haru", vm.SelectedCharacterId);
            Assert.Equal(2, changeCount);

            vm.SelectedCharacter = vega;
            await vm.SaveCommand.Execute().FirstAsync();
            Assert.Equal("ren", vm.SelectedCharacterId);
            Assert.Equal(3, changeCount);

            // 4. Key 校验拦截失败时，不得提前污染 SelectedCharacterId 与覆盖项
            vm.SelectedCharacter = lumen;
            vm.CharacterPersonality = "should not commit on rejected save";
            vm.ApiKey = "中文非法key";
            await vm.SaveCommand.Execute().FirstAsync();
            Assert.Equal("ren", vm.SelectedCharacterId);
            Assert.Equal(3, changeCount);
            Assert.NotEqual("should not commit on rejected save", vm.GetOverride("haru")?.Personality);
        }
        finally
        {
            DeleteTempSettingsFiles(settingsFile);
        }
    }
}