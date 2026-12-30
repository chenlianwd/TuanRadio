using System.IO.Compression;
using System.Net;
using System.Text;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;

namespace AIRadio.Core.Tests.Android;

// 设置页「主播与音色」与自定义主播编辑器背后的宿主入口：换主播、换音色与语速音调、试听、
// 自定义主播的增改删、外部语音引擎与密钥、角色卡与头像、调频音效与回退开关
public sealed class AndroidRadioHostCharactersTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 4, 5];
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-Characters-");
    private readonly HttpClient _client = new(new NotFoundHandler());
    private readonly MemoryStorage _storage = new();
    private readonly string _originalLanguage = AppLanguage.Current;

    public void Dispose()
    {
        AppLanguage.Apply(_originalLanguage);
        CustomCharacterVisualRegistry.Clear();
        _client.Dispose();
        _dir.Delete(true);
    }

    private AndroidRadioHost Create() => new(new FixedAppPaths(_dir.FullName), _storage, _client);

    private string CharactersFile => Path.Combine(_dir.FullName, "characters.json");

    private static IEnumerable<DJProfile> Initializations(AndroidRadioHost host)
        => host.DjMock.Invocations
            .Where(invocation => invocation.Method.Name == "Initialize")
            .Select(invocation => (DJProfile)invocation.Arguments[0]!);

    private static int InitializationCount(AndroidRadioHost host) => Initializations(host).Count();

    // 选主播：记进设置；内置主播的双语人设按当前界面语言现取；重启后仍是选中的那位
    [Fact]
    public async Task SelectCharacter_PersistsAndInitializesDjInUiLanguage()
    {
        using var host = Create();
        await host.Ready;
        Assert.Equal(CharacterProfile.Presets.Select(preset => preset.Id), host.GetCharacters().Select(character => character.Id));

        await host.SelectCharacterAsync("hiyori");
        var aster = Initializations(host).Last();
        Assert.Equal("hiyori", host.CurrentCharacterId);
        Assert.Equal("Aster", aster.Name);
        Assert.Equal("温柔安静的深夜 DJ", aster.Description);
        Assert.Equal(CharacterProfile.Presets[1].PersonalityPromptZh, aster.SystemPrompt);
        Assert.Equal("female-yujie", aster.VoiceId);
        Assert.Equal("zh", aster.Language);
        Assert.Null(aster.TtsConfig);

        // 换了界面语言，同一位主播按新语言重新上岗
        AppLanguage.Apply("en");
        await host.SelectCharacterAsync("hiyori");
        var asterEn = Initializations(host).Last();
        Assert.Equal("A gentle, quiet late-night DJ", asterEn.Description);
        Assert.Equal(CharacterProfile.Presets[1].PersonalityPromptEn, asterEn.SystemPrompt);
        Assert.Equal("en", asterEn.Language);

        host.Dispose();
        using var again = Create();
        await again.Ready;
        Assert.Equal("hiyori", again.CurrentCharacterId);
    }

    // 给内置主播换音色：只对这一位生效；正在上岗的那位当场换音色重新上岗，别的都不动 DJ。
    // 英文界面下选的英语音色切回中文界面后用不上，退回这位主播的默认音色
    [Fact]
    public async Task SetCharacterVoice_OverridesPerHostAndReinitializesOnlyWhenCurrent()
    {
        using var host = Create();
        await host.Ready;
        var current = host.CurrentCharacterId;
        var other = CharacterProfile.Presets.First(preset => preset.Id != current).Id;
        var initializations = InitializationCount(host);

        await host.SetCharacterVoiceAsync(other, "female-chengshu");
        Assert.Equal(initializations, InitializationCount(host));
        var (voice, pitch, rate) = host.GetEffectiveVoice(other);
        Assert.Equal(("female-chengshu", 0, 0), (voice, pitch, rate));

        await host.SetCharacterVoiceAsync(current, "female-yujie");
        var lumen = Initializations(host).Last();
        Assert.Equal(initializations + 1, InitializationCount(host));
        Assert.Equal(current, lumen.Id);
        Assert.Equal("female-yujie", lumen.VoiceId);

        AppLanguage.Apply("en");
        await host.SetCharacterVoiceAsync(current, "en-US-AriaNeural");
        Assert.Equal("en-US-AriaNeural", host.GetEffectiveVoice(current).VoiceId);
        AppLanguage.Apply("zh");
        Assert.Equal(CharacterProfile.Presets.First(preset => preset.Id == current).VoiceId, host.GetEffectiveVoice(current).VoiceId);

        host.Dispose();
        using var again = Create();
        await again.Ready;
        Assert.Equal("female-chengshu", again.GetEffectiveVoice(other).VoiceId);
    }

    // 语速音调：改正在上岗的那位时直接改 DJ 的读法，不重新上岗；三项都恢复默认后设置里不留空壳
    [Fact]
    public async Task SetCharacterProsody_UpdatesDjInPlaceAndDropsResetOverrides()
    {
        using var host = Create();
        await host.Ready;
        var current = host.CurrentCharacterId;
        var other = CharacterProfile.Presets.First(preset => preset.Id != current).Id;
        var initializations = InitializationCount(host);

        await host.SetCharacterProsodyAsync(other, 4, -60);
        Assert.Equal(initializations, InitializationCount(host));
        Assert.Equal((0, 0), Prosody(host, current));

        // 超出范围的夹到范围内：音调 ±10 Hz，语速 ±25%
        await host.SetCharacterProsodyAsync(current, 99, -60);
        Assert.Equal((10, -25), Prosody(host, current));
        Assert.Equal(initializations, InitializationCount(host));
        host.DjMock.Verify(dj => dj.UpdateVoiceProsody(10, -25), Times.Once);

        // 改过音色的那一位只恢复语速音调：音色留着
        await host.SetCharacterVoiceAsync(current, "female-yujie");
        await host.SetCharacterProsodyAsync(current, null, null);
        Assert.Equal(("female-yujie", 0, 0), host.GetEffectiveVoice(current));
        host.DjMock.Verify(dj => dj.UpdateVoiceProsody(0, 0), Times.Once);

        // 音色没改过的那位恢复默认：整条覆盖项删掉
        await host.SetCharacterProsodyAsync(other, null, null);
        Assert.DoesNotContain(other, host.SettingsStore.Current.CharacterOverrides ?? new Dictionary<string, AndroidCharacterOverride>());
    }

    // 试听内置音色：按这档音色与语速音调（超出的夹到范围内）合成它的专属介绍语，然后放出来
    [Fact]
    public async Task PreviewVoice_SynthesizesPreviewLineAndPlaysIt()
    {
        using var host = Create();
        await host.Ready;
        host.TtsMock.Setup(tts => tts.SynthesizeAsync(It.IsAny<TtsSynthesisRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[] { 1, 2, 3 });

        var result = await host.PreviewVoiceAsync("female-yujie", 3, 99);

        Assert.True(result.Played);
        Assert.Null(result.Failure);
        var request = host.TtsMock.Invocations
            .Where(invocation => invocation.Method.Name == "SynthesizeAsync")
            .Select(invocation => (TtsSynthesisRequest)invocation.Arguments[0]!)
            .Last();
        Assert.Equal(EdgeVoiceCatalog.GetPreviewText("female-yujie"), request.Text);
        Assert.Equal("female-yujie", request.VoiceId);
        Assert.Equal((3, 25), (request.EdgePitchHz, request.EdgeRatePct));
        Assert.Null(request.CustomTts);
        Assert.True(request.AllowFallbackToEdge);

        host.TtsMock.Setup(tts => tts.SynthesizeAsync(It.IsAny<TtsSynthesisRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<byte>());
        var silent = await host.PreviewVoiceAsync("female-yujie", 0, 0);
        Assert.False(silent.Played);
        Assert.False(string.IsNullOrEmpty(silent.Failure));

        host.TtsMock.Setup(tts => tts.SynthesizeAsync(It.IsAny<TtsSynthesisRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        var failed = await host.PreviewVoiceAsync("female-yujie", 0, 0);
        Assert.False(failed.Played);
        Assert.Equal("boom", failed.Failure);
    }

    // 试听还没保存的外部引擎：用草稿配置，失败不退回内置音色。填了 Key 就严格用这把临时的（空着也一样，
    // 不去翻已保存的那把）；没填就用这位主播已经保存的那把
    [Fact]
    public async Task PreviewVoice_ExternalDraftNeverFallsBackAndHonorsTemporaryKey()
    {
        using var host = Create();
        await host.Ready;
        host.TtsMock.Setup(tts => tts.SynthesizeAsync(It.IsAny<TtsSynthesisRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[] { 1, 2, 3 });
        var draft = new CharacterTtsConfig { Engine = TtsEngineKinds.OpenAiCompatible, BaseUrl = "https://tts.example/v1" };

        var result = await host.PreviewVoiceAsync("female-shaonv", 0, 0, draft, "temp-key");

        Assert.True(result.Played);
        var request = host.TtsMock.Invocations
            .Where(invocation => invocation.Method.Name == "SynthesizeAsync")
            .Select(invocation => (TtsSynthesisRequest)invocation.Arguments[0]!)
            .Last();
        Assert.Same(draft, request.CustomTts);
        Assert.Equal("temp-key", request.ApiKeyOverride);
        Assert.True(request.UseApiKeyOverride);
        Assert.False(request.AllowFallbackToEdge);

        await host.PreviewVoiceAsync("female-shaonv", 0, 0, draft, "");
        Assert.Equal(string.Empty, LastSynthesisRequest(host).ApiKeyOverride);
        Assert.True(LastSynthesisRequest(host).UseApiKeyOverride);

        await host.PreviewVoiceAsync("female-shaonv", 0, 0, draft, null);
        Assert.Null(LastSynthesisRequest(host).ApiKeyOverride);
        Assert.False(LastSynthesisRequest(host).UseApiKeyOverride);

        // 草稿是内置音色：临时 Key 用不上，不往请求里放
        await host.PreviewVoiceAsync("female-yujie", 0, 0, new CharacterTtsConfig { Engine = TtsEngineKinds.Edge }, "ignored");
        Assert.Null(LastSynthesisRequest(host).ApiKeyOverride);
        Assert.True(LastSynthesisRequest(host).AllowFallbackToEdge);
    }

    // 调频音效与「外部语音连不上时改用内置音色」两个开关记进设置，重启后照旧生效
    [Fact]
    public async Task SpeechPreferences_PersistAndApplyOnStartup()
    {
        using (var host = Create())
        {
            await host.Ready;
            Assert.True(host.Audio.IsRadioSoundFxEnabled);
            Assert.True(host.SettingsStore.Current.ExternalTtsFallbackToEdge);

            await host.SetRadioSoundFxEnabledAsync(false);
            await host.SetExternalTtsFallbackAsync(false);
            Assert.False(host.Audio.IsRadioSoundFxEnabled);
            Assert.False(host.SettingsStore.Current.ExternalTtsFallbackToEdge);
        }

        using var again = Create();
        await again.Ready;
        Assert.False(again.Audio.IsRadioSoundFxEnabled);
        Assert.False(again.SettingsStore.Current.ExternalTtsFallbackToEdge);
    }

    // 新建自定义主播：默认名字与内置音色，立刻落盘并登记进头像注册表；上限与桌面端一致
    [Fact]
    public async Task CreateCustomCharacter_PersistsDefaultsAndEnforcesLimit()
    {
        using var host = Create();
        await host.Ready;

        var (profile, failure) = await host.CreateCustomCharacterAsync();

        Assert.Null(failure);
        Assert.True(profile!.IsCustom);
        Assert.Equal("自定义主播 1", profile.DisplayName);
        Assert.Equal("female-shaonv", profile.VoiceId);
        Assert.Equal(TtsEngineKinds.Edge, profile.TtsConfig!.Engine);
        Assert.Equal($"tuanradio_tts_{profile.Id}", profile.TtsConfig.ApiKeySlot);
        Assert.Equal(profile.Id, host.GetCharacters()[^1].Id);
        Assert.True(CustomCharacterVisualRegistry.TryGet(profile.Id, out _));
        Assert.Contains(profile.Id, await File.ReadAllTextAsync(CharactersFile));

        for (var i = 1; i < CustomCharacterStore.MaxCustomCharacters; i++)
            Assert.Null((await host.CreateCustomCharacterAsync()).Failure);

        var (fortyFirst, limit) = await host.CreateCustomCharacterAsync();
        Assert.Null(fortyFirst);
        Assert.Equal($"自定义主播最多 {CustomCharacterStore.MaxCustomCharacters} 位。", limit);
        Assert.Equal(CustomCharacterStore.MaxCustomCharacters, host.GetCharacters().Count(character => character.IsCustom));
    }

    // 保存自定义主播：Key 只进安全存储，主播文件里留的是槽位名；留空表示不动，传空白表示清除；
    // 改回内置音色时外部引擎的参数与 Key 一并清掉
    [Fact]
    public async Task SaveCustomCharacter_KeepsKeyOutOfCharacterFile()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var slot = CustomCharacterStore.GetTtsApiKeySlot(profile!.Id);
        // 编辑器改的是副本：宿主里存着的那位在保存之前不动
        var draft = Draft(profile);
        draft.TtsConfig = new CharacterTtsConfig
        {
            Engine = TtsEngineKinds.OpenAiCompatible,
            BaseUrl = "https://tts.example/v1",
            Model = "tts-1",
            ApiKeySlot = string.Empty
        };

        Assert.True((await host.SaveCustomCharacterAsync(draft, "sk-secret-000000")).Saved);

        var stored = host.GetCharacters().Single(character => character.Id == profile.Id);
        Assert.Same(draft, stored);
        Assert.Equal(slot, stored.TtsConfig!.ApiKeySlot);
        Assert.Equal("sk-secret-000000", await _storage.GetApiKeyAsync(slot));
        Assert.DoesNotContain("sk-secret-000000", await File.ReadAllTextAsync(CharactersFile));
        Assert.True(await host.HasCharacterApiKeyAsync(profile.Id));

        // 留空：不动已经保存的
        Assert.True((await host.SaveCustomCharacterAsync(Draft(stored), null)).Saved);
        Assert.Equal("sk-secret-000000", await _storage.GetApiKeyAsync(slot));

        // 空白：清除
        Assert.True((await host.SaveCustomCharacterAsync(Draft(stored), "  ")).Saved);
        Assert.Null(await _storage.GetApiKeyAsync(slot));
        Assert.False(await host.HasCharacterApiKeyAsync(profile.Id));

        // 改回内置音色：用不上的 Key 与外部引擎的参数一并清掉
        await _storage.SaveApiKeyAsync(slot, "again-000000000000000000");
        var backDraft = Draft(host.GetCharacters().Single(character => character.Id == profile.Id));
        backDraft.TtsConfig!.Engine = TtsEngineKinds.Edge;
        Assert.True((await host.SaveCustomCharacterAsync(backDraft, null)).Saved);
        var backToEdge = host.GetCharacters().Single(character => character.Id == profile.Id).TtsConfig!;
        Assert.Equal(TtsEngineKinds.Edge, backToEdge.Engine);
        Assert.Equal(string.Empty, backToEdge.BaseUrl);
        Assert.Equal(string.Empty, backToEdge.Model);
        Assert.Null(await _storage.GetApiKeyAsync(slot));
    }

    // 外部语音引擎的地址在保存时就校验：格式不对、或不是 https:// 的都不收（安卓不放行明文流量）
    [Theory]
    [InlineData("not a url", "语音服务地址无效")]
    [InlineData("http://192.168.1.10:9880", "https://")]
    public async Task SaveCustomCharacter_RejectsInvalidOrCleartextExternalEndpoint(string baseUrl, string expectedFragment)
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var draft = Draft(profile!);
        draft.TtsConfig = new CharacterTtsConfig { Engine = TtsEngineKinds.GptSovits, BaseUrl = baseUrl };

        var rejected = await host.SaveCustomCharacterAsync(draft, "key-nobody-should-store-0000");

        Assert.False(rejected.Saved);
        Assert.Contains(expectedFragment, rejected.Failure);
        var stored = host.GetCharacters().Single(character => character.Id == profile.Id);
        Assert.Equal(TtsEngineKinds.Edge, stored.TtsConfig!.Engine);
        Assert.Null(await _storage.GetApiKeyAsync(CustomCharacterStore.GetTtsApiKeySlot(profile.Id)));

        draft.TtsConfig.BaseUrl = "https://192.168.1.10:9880";
        Assert.True((await host.SaveCustomCharacterAsync(draft, null)).Saved);
        Assert.Equal("https://192.168.1.10:9880", host.GetCharacters().Single(character => character.Id == profile.Id).TtsConfig!.BaseUrl);
    }

    // 保存正在上岗的自定义主播：DJ 立刻按新的名称、人设、音色与引擎重新上岗；不是正在上岗的那位就不动 DJ。
    // 名称、简介、人设超长的截到上限
    [Fact]
    public async Task SaveCustomCharacter_ReappliesToDjOnlyWhenCurrent()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var initializations = InitializationCount(host);
        var draft = Draft(profile!);
        draft.DisplayName = new string('名', 50);
        draft.Description = new string('介', 130);
        draft.PersonalityPrompt = "  说话简短  ";
        draft.VoiceId = "female-chengshu";
        draft.TtsConfig = new CharacterTtsConfig
        {
            Engine = TtsEngineKinds.GptSovits,
            BaseUrl = "https://tts.example:9880",
            RefAudioPath = "/srv/ref.wav",
            EdgePitchHz = 4,
            EdgeRatePct = 8
        };

        Assert.True((await host.SaveCustomCharacterAsync(draft, null)).Saved);
        Assert.Equal(initializations, InitializationCount(host));
        var saved = host.GetCharacters().Single(character => character.Id == profile.Id);
        Assert.Equal(CustomCharacterStore.MaxDisplayNameLength, saved.DisplayName.Length);
        Assert.Equal(CustomCharacterStore.MaxDescriptionLength, saved.Description.Length);
        Assert.Equal("说话简短", saved.PersonalityPrompt);
        // 自定义主播的音色与语速音调取它自己的配置
        Assert.Equal(("female-chengshu", 4, 8), host.GetEffectiveVoice(profile.Id));

        await host.SelectCharacterAsync(profile.Id);
        var applied = Initializations(host).Last();
        Assert.Equal(profile.Id, applied.Id);
        Assert.Equal(saved.DisplayName, applied.Name);
        Assert.Equal("说话简短", applied.SystemPrompt);
        Assert.Equal("female-chengshu", applied.VoiceId);
        Assert.Equal((4, 8), (applied.EdgePitchHz, applied.EdgeRatePct));
        Assert.Equal(TtsEngineKinds.GptSovits, applied.TtsConfig!.Engine);
        Assert.Equal("/srv/ref.wav", applied.TtsConfig.RefAudioPath);

        // 改回内置音色保存：DJ 身上的外部引擎配置跟着撤掉
        var edgeDraft = Draft(saved);
        edgeDraft.TtsConfig!.Engine = TtsEngineKinds.Edge;
        Assert.True((await host.SaveCustomCharacterAsync(edgeDraft, null)).Saved);
        Assert.Null(Initializations(host).Last().TtsConfig);
    }

    // 删除自定义主播：密钥、头像文件一并清掉；正在用的是它就换回第一位内置主播。删不存在的返回 false
    [Fact]
    public async Task DeleteCustomCharacter_RemovesKeyAndAssetsAndFallsBackToFirstPreset()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var slot = CustomCharacterStore.GetTtsApiKeySlot(profile!.Id);
        var draft = Draft(profile);
        host.SetCustomAvatarFrame(draft, "idle", Png);
        draft.TtsConfig = new CharacterTtsConfig { Engine = TtsEngineKinds.FishAudio };
        Assert.True((await host.SaveCustomCharacterAsync(draft, "fish-key-000000000000000")).Saved);
        await host.SelectCharacterAsync(profile.Id);
        var assetDirectory = Path.Combine(_dir.FullName, "characters", profile.Id);
        Assert.True(Directory.Exists(assetDirectory));
        var initializations = InitializationCount(host);

        Assert.False(await host.DeleteCustomCharacterAsync("custom_nope"));

        Assert.True(await host.DeleteCustomCharacterAsync(profile.Id));
        Assert.DoesNotContain(host.GetCharacters(), character => character.Id == profile.Id);
        Assert.Null(await _storage.GetApiKeyAsync(slot));
        Assert.False(Directory.Exists(assetDirectory));
        Assert.False(CustomCharacterVisualRegistry.TryGet(profile.Id, out _));
        Assert.DoesNotContain(profile.Id, await File.ReadAllTextAsync(CharactersFile));
        Assert.Equal(CharacterProfile.Presets[0].Id, host.CurrentCharacterId);
        Assert.Equal(CharacterProfile.Presets[0].Id, Initializations(host).Last().Id);
        Assert.Equal(initializations + 1, InitializationCount(host));
    }

    // 换头像帧：图片落在草稿自己的目录里，这位主播的目录一个文件都不动；文件名记在传进来的那份草稿上，
    // 返回完整路径供预览，没动过的槽位仍指向这位主播自己的目录；传 null 撤掉这一帧；
    // 不是图片或超限的抛出来；内置主播不能换头像
    [Fact]
    public async Task SetCustomAvatarFrame_StaysInDraftDirectoryUntilSaved()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var first = Draft(profile!);
        host.SetCustomAvatarFrame(first, "idle", Jpeg);
        host.SetCustomAvatarFrame(first, "speaking", Jpeg);
        Assert.True((await host.SaveCustomCharacterAsync(first, null)).Saved);
        var saved = host.GetCharacters().Single(character => character.Id == profile.Id);
        var characterDirectory = Path.Combine(_dir.FullName, "characters", profile.Id);
        var savedFiles = FileNames(characterDirectory);
        var savedIdle = host.ResolveCharacterAssetPath(profile.Id, "idle.jpg");

        // 编辑器里改的是副本
        var draft = Draft(saved);
        var idlePath = host.SetCustomAvatarFrame(draft, "idle", Png);

        Assert.Equal("idle.png", draft.Avatar!.IdleImageFile);
        Assert.Equal(idlePath, host.ResolveDraftAvatarFrame(draft, "idle"));
        Assert.True(File.Exists(idlePath));
        Assert.NotEqual(savedIdle, idlePath);
        // 保存之前：已保存的那一位与它的文件都没动；没动过的槽位仍是这位主播自己的那一帧
        Assert.Same(saved, host.GetCharacters().Single(character => character.Id == profile.Id));
        Assert.Equal("idle.jpg", saved.Avatar!.IdleImageFile);
        Assert.Equal(savedFiles, FileNames(characterDirectory));
        Assert.Equal(host.ResolveCharacterAssetPath(profile.Id, "speaking.jpg"), host.ResolveDraftAvatarFrame(draft, "speaking"));

        // 同一帧再换一张：草稿目录里旧文件不留
        host.SetCustomAvatarFrame(draft, "idle", Jpeg);
        Assert.Equal("idle.jpg", draft.Avatar.IdleImageFile);
        Assert.False(File.Exists(idlePath));
        Assert.Equal(savedFiles, FileNames(characterDirectory));

        // 撤掉一帧：同样只记在草稿上
        Assert.Null(host.SetCustomAvatarFrame(draft, "speaking", null));
        Assert.Equal(string.Empty, draft.Avatar.SpeakingImageFile);
        Assert.Null(host.ResolveDraftAvatarFrame(draft, "speaking"));
        Assert.True(File.Exists(host.ResolveCharacterAssetPath(profile.Id, "speaking.jpg")!));
        Assert.Equal(savedFiles, FileNames(characterDirectory));

        Assert.Throws<InvalidOperationException>(() => host.SetCustomAvatarFrame(draft, "speaking", [1, 2, 3]));
        Assert.Throws<InvalidOperationException>(
            () => host.SetCustomAvatarFrame(draft, "speaking", new byte[CustomCharacterStore.MaxAvatarFileBytes + 1]));
        Assert.Throws<InvalidOperationException>(
            () => host.SetCustomAvatarFrame(new CharacterProfile { Id = "haru" }, "idle", Png));
    }

    // 草稿里的头像帧保存时才搬进这位主播的目录：换上的搬过去，撤掉的删掉，没动的不碰，保存后草稿目录不留。
    // 丢掉草稿则草稿目录清掉，已保存的那一位原样；之后新开的草稿看不到上一次的草稿帧
    [Fact]
    public async Task AvatarDraft_IsCommittedOnSaveAndDiscardedOtherwise()
    {
        var assetsRoot = Path.Combine(_dir.FullName, "characters");
        string characterId;
        using (var host = Create())
        {
            await host.Ready;
            var profile = await CreateCustomAsync(host);
            characterId = profile!.Id;
            var first = Draft(profile);
            host.SetCustomAvatarFrame(first, "idle", Jpeg);
            host.SetCustomAvatarFrame(first, "speaking", Jpeg);
            Assert.True((await host.SaveCustomCharacterAsync(first, null)).Saved);
            var characterDirectory = Path.Combine(assetsRoot, characterId);
            var savedFiles = FileNames(characterDirectory);
            Assert.Equal(["idle.jpg", "speaking.jpg"], savedFiles);
            Assert.Equal([characterId], FileNames(assetsRoot));

            // 换一帧、撤一帧、再添一帧：保存之前文件原样
            var draft = Draft(host.GetCharacters().Single(character => character.Id == characterId));
            host.SetCustomAvatarFrame(draft, "idle", Png);
            host.SetCustomAvatarFrame(draft, "speaking", null);
            host.SetCustomAvatarFrame(draft, "blink", Png);
            Assert.Equal(savedFiles, FileNames(characterDirectory));
            Assert.Equal(2, Directory.GetDirectories(assetsRoot).Length);

            Assert.True((await host.SaveCustomCharacterAsync(draft, null)).Saved);

            Assert.Equal(["blink.png", "idle.png"], FileNames(characterDirectory));
            Assert.Same(draft, host.GetCharacters().Single(character => character.Id == characterId));
            Assert.Equal(
                ("idle.png", string.Empty, "blink.png"),
                (draft.Avatar!.IdleImageFile, draft.Avatar.SpeakingImageFile, draft.Avatar.BlinkImageFile));
            Assert.Equal([characterId], FileNames(assetsRoot));
        }

        using var again = Create();
        await again.Ready;
        var dropped = Draft(again.GetCharacters().Single(character => character.Id == characterId));
        again.SetCustomAvatarFrame(dropped, "idle", Jpeg);
        again.SetCustomAvatarFrame(dropped, "blink", null);
        again.DiscardAvatarDraft(dropped);

        Assert.Equal([characterId], FileNames(assetsRoot));
        Assert.Equal(["blink.png", "idle.png"], FileNames(Path.Combine(assetsRoot, characterId)));
        // 之后新开的草稿：看到的仍是已保存的那三帧
        var fresh = Draft(again.GetCharacters().Single(character => character.Id == characterId));
        Assert.Equal(again.ResolveCharacterAssetPath(characterId, "idle.png"), again.ResolveDraftAvatarFrame(fresh, "idle"));
        Assert.Equal(again.ResolveCharacterAssetPath(characterId, "blink.png"), again.ResolveDraftAvatarFrame(fresh, "blink"));
    }

    // 上次退出时还开着的编辑器留下的草稿目录：启动时清掉，已保存的那位原样
    [Fact]
    public async Task Startup_DeletesAvatarDraftDirectoriesLeftBehind()
    {
        var assetsRoot = Path.Combine(_dir.FullName, "characters");
        string characterId;
        using (var host = Create())
        {
            await host.Ready;
            var profile = await CreateCustomAsync(host);
            characterId = profile!.Id;
            var first = Draft(profile);
            host.SetCustomAvatarFrame(first, "speaking", Jpeg);
            Assert.True((await host.SaveCustomCharacterAsync(first, null)).Saved);
            // 又换了一帧，既没保存也没丢掉，直接退出
            host.SetCustomAvatarFrame(Draft(host.GetCharacters().Single(character => character.Id == characterId)), "idle", Png);
            Assert.Equal(2, Directory.GetDirectories(assetsRoot).Length);
        }

        using var again = Create();
        await again.CharactersReady;

        Assert.Equal([characterId], FileNames(assetsRoot));
        Assert.Equal(["speaking.jpg"], FileNames(Path.Combine(assetsRoot, characterId)));
    }

    // 保存没写成（主播文件写不进去）：内存里的那一位退回保存之前的样子，新加的撤掉；
    // 草稿里的头像帧留着，文件能写了再保存一次就成
    [Fact]
    public async Task SaveCustomCharacter_UndoesMemoryChangesWhenPersistFails()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var saved = host.GetCharacters().Single(character => character.Id == profile.Id);
        var draft = Draft(saved);
        draft.DisplayName = "改了名字";
        host.SetCustomAvatarFrame(draft, "idle", Png);
        BlockCharactersFile();

        var edited = await host.SaveCustomCharacterAsync(draft, null);
        var added = await host.SaveCustomCharacterAsync(new CharacterProfile { Id = "custom_added", IsCustom = true }, null);

        Assert.False(edited.Saved);
        Assert.False(added.Saved);
        var current = host.GetCharacters().Single(character => character.Id == profile.Id);
        Assert.Same(saved, current);
        Assert.Equal(profile.DisplayName, current.DisplayName);
        Assert.DoesNotContain(host.GetCharacters(), character => character.Id == "custom_added");
        Assert.Equal("idle.png", draft.Avatar!.IdleImageFile);
        Assert.True(File.Exists(host.ResolveDraftAvatarFrame(draft, "idle")));

        Directory.Delete(CharactersFile);
        Assert.True((await host.SaveCustomCharacterAsync(draft, null)).Saved);
        Assert.Same(draft, host.GetCharacters().Single(character => character.Id == profile.Id));
        Assert.True(File.Exists(host.ResolveCharacterAssetPath(profile.Id, "idle.png")));
    }

    // 导入角色卡没写成：内存里不多出这一位，从卡片里解出来的头像也一并清掉
    [Fact]
    public async Task ImportCharacterCard_UndoesMemoryChangesWhenPersistFails()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var draft = Draft(profile!);
        host.SetCustomAvatarFrame(draft, "idle", Png);
        Assert.True((await host.SaveCustomCharacterAsync(draft, null)).Saved);
        var archive = await File.ReadAllBytesAsync(host.ExportCharacterCardFile(profile.Id));
        var assetsRoot = Path.Combine(_dir.FullName, "characters");
        var directories = Directory.GetDirectories(assetsRoot).Length;
        BlockCharactersFile();

        var imported = await host.ImportCharacterCardAsync(archive);

        Assert.False(imported.Imported);
        Assert.Equal(CharacterProfile.Presets.Count + 1, host.GetCharacters().Count);
        Assert.Equal(directories, Directory.GetDirectories(assetsRoot).Length);
    }

    // 角色卡：导出的是已保存的那一份，里面没有密钥；导入的主播带着人设、音色引擎参数与头像，
    // 换了新编号并落盘，提示还要补 Key。不是角色卡的文件不收
    [Fact]
    public async Task CharacterCard_ExportStripsSecretsAndImportRestoresProfile()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var draft = Draft(profile!);
        draft.DisplayName = "深夜电台的猫";
        draft.PersonalityPrompt = "说话轻，爱打呵欠";
        draft.AccentKey = "hiyori";
        draft.VoiceId = "female-yujie";
        host.SetCustomAvatarFrame(draft, "idle", Png);
        draft.Avatar!.Pixelate = true;
        draft.TtsConfig = new CharacterTtsConfig
        {
            Engine = TtsEngineKinds.OpenAiCompatible,
            BaseUrl = "https://tts.example/v1",
            Model = "tts-1",
            Voice = "alloy",
            Speed = 1.2
        };
        Assert.True((await host.SaveCustomCharacterAsync(draft, "card-key-0000000000000000")).Saved);

        var path = host.ExportCharacterCardFile(profile.Id);
        Assert.EndsWith(".trdj", path);
        var archive = await File.ReadAllBytesAsync(path);
        using (var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read))
        {
            using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var manifest = await reader.ReadToEndAsync();
            // 清单是明文 JSON：里面不能出现密钥
            Assert.DoesNotContain("card-key", manifest);
            Assert.NotNull(zip.GetEntry("assets/idle.png"));
        }

        Assert.True(await host.DeleteCustomCharacterAsync(profile.Id));
        var imported = await host.ImportCharacterCardAsync(archive);

        Assert.True(imported.Imported, imported.Failure);
        Assert.False(imported.NeedsLocalRefAudio);
        Assert.True(imported.NeedsApiKey);
        var restored = imported.Profile!;
        Assert.NotEqual(profile.Id, restored.Id);
        Assert.Equal("深夜电台的猫", restored.DisplayName);
        Assert.Equal("说话轻，爱打呵欠", restored.PersonalityPrompt);
        Assert.Equal("hiyori", restored.AccentKey);
        Assert.Equal("female-yujie", restored.VoiceId);
        Assert.Equal(TtsEngineKinds.OpenAiCompatible, restored.TtsConfig!.Engine);
        Assert.Equal("https://tts.example/v1", restored.TtsConfig.BaseUrl);
        Assert.Equal("alloy", restored.TtsConfig.Voice);
        Assert.Equal(1.2, restored.TtsConfig.Speed);
        Assert.Equal(CustomCharacterStore.GetTtsApiKeySlot(restored.Id), restored.TtsConfig.ApiKeySlot);
        Assert.True(restored.Avatar!.Pixelate);
        Assert.True(File.Exists(host.ResolveCharacterAssetPath(restored.Id, restored.Avatar.IdleImageFile)));
        Assert.Contains(host.GetCharacters(), character => character.Id == restored.Id);
        Assert.False(await host.HasCharacterApiKeyAsync(restored.Id));

        var rejected = await host.ImportCharacterCardAsync([1, 2, 3]);
        Assert.False(rejected.Imported);
        Assert.False(string.IsNullOrEmpty(rejected.Failure));
        Assert.Equal(CharacterProfile.Presets.Count + 1, host.GetCharacters().Count);
    }

    [Fact]
    public async Task ImportCharacterCard_SwitchesDesktopGptSovitsToBuiltInVoiceBeforePersisting()
    {
        using var host = Create();
        await host.Ready;
        var profile = await CreateCustomAsync(host);
        var draft = Draft(profile!);
        draft.DisplayName = "桌面克隆主播";
        draft.TtsConfig = new CharacterTtsConfig
        {
            Engine = TtsEngineKinds.GptSovits,
            BaseUrl = "https://192.168.1.10:9880",
            RefAudioPath = "/srv/ref.wav",
            EdgePitchHz = 3,
            EdgeRatePct = -5
        };
        Assert.True((await host.SaveCustomCharacterAsync(draft, "secret-key")).Saved);

        var path = host.ExportCharacterCardFile(profile.Id);
        var archive = await File.ReadAllBytesAsync(path);
        Assert.True(await host.DeleteCustomCharacterAsync(profile.Id));

        var imported = await host.ImportCharacterCardAsync(archive);

        Assert.True(imported.Imported, imported.Failure);
        Assert.True(imported.NeedsLocalRefAudio);
        Assert.False(imported.NeedsApiKey);
        Assert.Equal(TtsEngineKinds.Edge, imported.Profile!.TtsConfig!.Engine);
        Assert.Equal(3, imported.Profile.TtsConfig.EdgePitchHz);
        Assert.Equal(-5, imported.Profile.TtsConfig.EdgeRatePct);

        // 重载后磁盘里的配置同样已切回内置音色，不依赖用户再点一次保存
        using var reloaded = Create();
        await reloaded.Ready;
        var persisted = reloaded.GetCharacters().Single(c => c.Id == imported.Profile.Id);
        Assert.Equal(TtsEngineKinds.Edge, persisted.TtsConfig!.Engine);
    }

    // 启动时读回自定义主播，头像注册表跟着填上：不必等到第一次保存，自定义头像就能显示
    [Fact]
    public async Task Startup_LoadsCustomCharactersAndFillsVisualRegistry()
    {
        string id;
        using (var host = Create())
        {
            await host.Ready;
            var profile = await CreateCustomAsync(host);
            id = profile!.Id;
            var draft = Draft(profile);
            draft.DisplayName = "重启后还在";
            host.SetCustomAvatarFrame(draft, "idle", Png);
            await host.SaveCustomCharacterAsync(draft, "persisted-key-00000000000000");
        }

        // 进程里的头像注册表在上一个宿主里已经登记过：清掉，看新宿主启动时会不会自己填上
        CustomCharacterVisualRegistry.Clear();

        using var again = Create();
        await again.CharactersReady;

        var loaded = again.GetCharacters().Single(character => character.Id == id);
        Assert.Equal("重启后还在", loaded.DisplayName);
        Assert.Equal("idle.png", loaded.Avatar!.IdleImageFile);
        Assert.True(CustomCharacterVisualRegistry.TryGet(id, out var visual));
        Assert.True(File.Exists(visual.IdleImagePath));
        Assert.True(await again.HasCharacterApiKeyAsync(id));
    }

    // 主播头像的表情：聊天回复里带的情绪标签优先，没有就用 DJ 自己台词里的
    [Fact]
    public async Task DjEmotion_PrefersChatReplyTag()
    {
        using var host = Create();
        await host.Ready;
        Assert.Equal("neutral", host.DjEmotion);
        host.DjMock.SetupGet(dj => dj.CurrentEmotion).Returns("calm");
        Assert.Equal("calm", host.DjEmotion);

        host.IsAiConfigured = true;
        host.DjMock.Setup(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("[happy]今晚想听点什么？");
        await host.SendChatAsync("你好");
        Assert.Equal("happy", host.DjEmotion);

        // 回复里没带情绪标签：回到 DJ 自己台词里的情绪
        host.DjMock.Setup(dj => dj.GenerateChatResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("好呀。");
        await host.SendChatAsync("再来一句");
        Assert.Equal("calm", host.DjEmotion);
    }

    private static TtsSynthesisRequest LastSynthesisRequest(AndroidRadioHost host)
        => host.TtsMock.Invocations
            .Where(invocation => invocation.Method.Name == "SynthesizeAsync")
            .Select(invocation => (TtsSynthesisRequest)invocation.Arguments[0]!)
            .Last();

    private static (int PitchHz, int RatePct) Prosody(AndroidRadioHost host, string characterId)
    {
        var (_, pitch, rate) = host.GetEffectiveVoice(characterId);
        return (pitch, rate);
    }

    // 目录里的条目名，按字母序
    private static string[] FileNames(string directory)
        => [.. Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal).Select(path => Path.GetFileName(path)!)];

    // 让主播文件写不进去：在它的位置上放一个同名目录
    private void BlockCharactersFile()
    {
        File.Delete(CharactersFile);
        Directory.CreateDirectory(CharactersFile);
    }

    // 新建一位自定义主播；没建成时断言先红
    private static async Task<CharacterProfile> CreateCustomAsync(AndroidRadioHost host)
    {
        var (profile, failure) = await host.CreateCustomCharacterAsync();
        Assert.Null(failure);
        return profile!;
    }

    // 编辑器里改的是副本，测试里照样：不动宿主里存着的那位
    private static CharacterProfile Draft(CharacterProfile source) => new()
    {
        Id = source.Id,
        DisplayName = source.DisplayName,
        Description = source.Description,
        VoiceId = source.VoiceId,
        PersonalityPrompt = source.PersonalityPrompt,
        IsCustom = source.IsCustom,
        AccentKey = source.AccentKey,
        Avatar = source.Avatar?.Clone(),
        TtsConfig = source.TtsConfig?.Clone()
    };

    // 内置主播的简介跟着界面语言走。系统语言本来就是英文的手机首次启动不经过「语言变化」那一步，
    // 资料对象上的缓存字段一直是中文，所以要按双语字段现取
    [Fact]
    public void GetCharacterDescription_FollowsTheUiLanguageForBuiltInHosts()
    {
        var lumen = CharacterProfile.Presets[0];

        AppLanguage.Apply("en");
        Assert.Equal(lumen.DescriptionEn, AndroidRadioHost.GetCharacterDescription(lumen));

        AppLanguage.Apply("zh");
        Assert.Equal(lumen.DescriptionZh, AndroidRadioHost.GetCharacterDescription(lumen));

        // 缓存字段没被顺手改掉
        Assert.Equal("明亮轻快的晨间 DJ", lumen.Description);
    }

    // 自定义主播的简介是自己写的，只有一种语言
    [Fact]
    public void GetCharacterDescription_LeavesCustomHostsAlone()
    {
        var custom = new CharacterProfile
        {
            Id = "custom-ming",
            DisplayName = "阿明",
            Description = "我自己的简介",
            IsCustom = true
        };

        AppLanguage.Apply("en");

        Assert.Equal("我自己的简介", AndroidRadioHost.GetCharacterDescription(custom));
    }

    [Fact]
    public void GetCharacterDescription_OfNothing_IsEmpty()
        => Assert.Equal(string.Empty, AndroidRadioHost.GetCharacterDescription(null));

    // 对话页签经接口拿到的是这一条，规则与上面静态的那条相同（页签不认具体的宿主）
    [Fact]
    public void DescribeCharacter_FollowsTheSameRuleAsTheStaticHelper()
    {
        using var host = Create();
        var lumen = CharacterProfile.Presets[0];

        AppLanguage.Apply("en");
        Assert.Equal(lumen.DescriptionEn, host.DescribeCharacter(lumen));
        AppLanguage.Apply("zh");
        Assert.Equal(lumen.DescriptionZh, host.DescribeCharacter(lumen));
        Assert.Equal(string.Empty, host.DescribeCharacter(null));
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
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
