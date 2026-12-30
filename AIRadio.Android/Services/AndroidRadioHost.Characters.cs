using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Services;

/// <summary>保存自定义主播的结果：Failure 非空表示没存成，带原因。</summary>
public sealed record CharacterSaveResult(bool Saved, string? Failure);

/// <summary>试听的结果：Played 为假时 Failure 带原因。</summary>
public sealed record VoicePreviewResult(bool Played, string? Failure);

// Failure 非空表示没导入成。若导入的是桌面端 GPT-SoVITS 角色卡，手机端会在落盘前切回内置音色并通过 NeedsLocalRefAudio 告知界面；
// 外部云端语音引擎的 API Key 从来不随卡片导出，通过 NeedsApiKey 提示用户补填。
public sealed record CharacterCardResult(
    bool Imported,
    CharacterProfile? Profile,
    bool NeedsLocalRefAudio,
    bool NeedsApiKey,
    string? Failure);

public sealed partial class AndroidRadioHost
{
    private readonly SemaphoreSlim _charactersGate = new(1, 1);
    private readonly Task _charactersReady;
    private List<CharacterProfile> _customCharacters = [];
    private ICustomCharacterStore? _customCharacterStore;
    private string _chatEmotion = "neutral";

    // 编辑器草稿里换上的头像帧，按草稿对象记着它自己的资产目录编号。选中的图片是系统文件选择器给的一次性内容，
    // 没有来源路径可留到保存那一步，只能当场落盘——不过落在草稿自己的目录里：保存时才搬进这位主播的目录，
    // 编辑器丢掉草稿时整个目录删掉。这期间正在上岗的那位、导出的角色卡看到的仍是已保存的那一版
    private readonly object _avatarDraftsGate = new();
    private readonly Dictionary<CharacterProfile, string> _avatarDrafts = [];
    private const string AvatarDraftIdPrefix = "draft_";
    private static readonly string[] AvatarFrameSlots = ["idle", "speaking", "blink"];

    private ICustomCharacterStore CustomCharacters => _customCharacterStore ??= new CustomCharacterStore(Paths);

    /// <summary>自定义主播读完之前只有内置的六位。界面挂上来后等它一次，读完补一遍刷新。</summary>
    public Task CharactersReady => _charactersReady;

    /// <summary>主播当前的情绪，给头像的表情用：聊天回复里带的情绪标签优先，其次是 DJ 自己台词里的。</summary>
    public string DjEmotion => _chatEmotion != "neutral"
        ? _chatEmotion
        : Dj.CurrentEmotion is { Length: > 0 } emotion ? emotion : "neutral";

    // 全部主播：六位内置的在前，自定义的在后
    public IReadOnlyList<CharacterProfile> GetCharacters()
    {
        lock (_customCharacters)
            return [.. CharacterProfile.Presets, .. _customCharacters];
    }

    // 主播简介按当前界面语言取。内置主播的双语字段要现取：资料对象上的缓存字段是中文，
    // 只有显式重排才跟着语言变，而系统语言本来就是英文的手机首次启动不经过「语言变化」那一步
    public static string GetCharacterDescription(CharacterProfile? character)
        => character is null
            ? string.Empty
            : character.IsCustom
                ? character.Description
                : AppLanguage.T(character.DescriptionZh, character.DescriptionEn);

    // 对话页签经接口拿到的是这一条（页签不认具体的宿主），取词规则与上面那条相同
    public string DescribeCharacter(CharacterProfile? character) => GetCharacterDescription(character);

    private CharacterProfile? FindCharacter(string? characterId)
        => GetCharacters().FirstOrDefault(character =>
            string.Equals(character.Id, characterId, StringComparison.OrdinalIgnoreCase));

    // 内置主播改过的项目。自定义主播的音色与语速音调存在它自己的配置里，不走这里
    private AndroidCharacterOverride? GetOverride(string characterId)
        => SettingsStore.Current.CharacterOverrides?.GetValueOrDefault(characterId);

    /// <summary>
    /// 主播在当前界面语言下实际生效的音色与语速音调。
    /// 内置主播：改过的 → 主播默认；自定义主播：用它自己的配置。
    /// </summary>
    public (string VoiceId, int PitchHz, int RatePct) GetEffectiveVoice(string characterId)
    {
        var character = FindCharacter(characterId) ?? CharacterProfile.Presets[0];
        var language = AppLanguage.Current;
        if (character.IsCustom)
        {
            var tts = character.TtsConfig;
            return (
                EdgeVoiceCatalog.ResolveEffectiveVoice(character.VoiceId, character.VoiceId, language),
                tts?.EdgePitchHz ?? 0,
                tts?.EdgeRatePct ?? 0);
        }

        var saved = GetOverride(character.Id);
        return (
            EdgeVoiceCatalog.ResolveEffectiveVoice(saved?.VoiceId, character.VoiceId, language),
            saved?.EdgePitchHz ?? 0,
            saved?.EdgeRatePct ?? 0);
    }

    // 按选中的主播让 DJ 上岗。预置主播的双语人设按当前界面语言现取：缓存字段要等显式重排才跟随语言，
    // 而首次启动时语言在构造函数里就已定下，不会经过「语言变化」那一步。
    private void ApplyCharacterProfile(string characterId, bool ttsEnabled)
    {
        var character = FindCharacter(characterId) ?? CharacterProfile.Presets[0];
        var (voiceId, pitch, rate) = GetEffectiveVoice(character.Id);
        Dj.Initialize(new DJProfile
        {
            Id = character.Id,
            Name = character.DisplayName,
            Description = character.IsCustom
                ? character.Description
                : AppLanguage.T(character.DescriptionZh, character.DescriptionEn),
            VoiceId = voiceId,
            TtsEnabled = ttsEnabled,
            SystemPrompt = character.IsCustom
                ? character.PersonalityPrompt
                : AppLanguage.T(character.PersonalityPromptZh, character.PersonalityPromptEn),
            Language = AppLanguage.Current,
            EdgePitchHz = pitch,
            EdgeRatePct = rate,
            // 外部语音引擎只属于自定义主播；用内置音色时这里留空
            TtsConfig = character.IsCustom && TtsEngineKinds.IsExternal(character.TtsConfig?.Engine)
                ? character.TtsConfig?.Clone()
                : null
        });
    }

    public async Task SelectCharacterAsync(string characterId)
    {
        var profile = FindCharacter(characterId) ?? CharacterProfile.Presets[0];
        SettingsStore.Current.CharacterId = profile.Id;
        ApplyCharacterProfile(profile.Id, SettingsStore.Current.TtsEnabled);
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        AppendLog($"DJ character: {profile.DisplayName}");
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    // 给内置主播换音色。自定义主播的音色在它自己的配置里，走保存那一步
    public async Task SetCharacterVoiceAsync(string characterId, string voiceId)
    {
        var (previous, _, _) = GetEffectiveVoice(characterId);
        var overrides = SettingsStore.Current.CharacterOverrides ??= new();
        var saved = overrides.GetValueOrDefault(characterId) ?? new AndroidCharacterOverride();
        saved.VoiceId = voiceId;
        overrides[characterId] = saved;
        await ApplyCharacterOverrideAsync(characterId, voiceChanged: previous != GetEffectiveVoice(characterId).VoiceId)
            .ConfigureAwait(false);
    }

    // 语速音调：传 null 表示恢复默认
    public async Task SetCharacterProsodyAsync(string characterId, int? pitchHz, int? ratePct)
    {
        var overrides = SettingsStore.Current.CharacterOverrides ??= new();
        var saved = overrides.GetValueOrDefault(characterId) ?? new AndroidCharacterOverride();
        saved.EdgePitchHz = pitchHz is { } pitch ? CharacterTtsConfig.ClampEdgePitch(pitch) : null;
        saved.EdgeRatePct = ratePct is { } rate ? CharacterTtsConfig.ClampEdgeRate(rate) : null;
        // 三项都改回了默认就把这一条删掉，设置文件里不留空壳
        if (saved.VoiceId is null && saved.EdgePitchHz is null && saved.EdgeRatePct is null)
            overrides.Remove(characterId);
        else
            overrides[characterId] = saved;
        await ApplyCharacterOverrideAsync(characterId, voiceChanged: false).ConfigureAwait(false);
    }

    private async Task ApplyCharacterOverrideAsync(string characterId, bool voiceChanged)
    {
        // 正在用的是这位才动 DJ：换音色要重新上岗，改语速音调可以直接改
        if (string.Equals(SettingsStore.Current.CharacterId, characterId, StringComparison.OrdinalIgnoreCase))
        {
            if (voiceChanged)
                ApplyCharacterProfile(characterId, SettingsStore.Current.TtsEnabled);
            else
            {
                var (_, pitch, rate) = GetEffectiveVoice(characterId);
                Dj.UpdateVoiceProsody(pitch, rate);
            }
        }

        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    /// <summary>
    /// 试听：按这档音色与语速音调合成一句专属介绍语并播放。
    /// 传了外部引擎的草稿配置就是在试听还没保存的引擎：用这份配置，失败不退回内置音色，好把真实原因报出来。
    /// Key 传了就严格用这一把临时的（空字符串也一样，不掩盖「没填 Key」）；没传就用这位主播已经保存的。
    /// </summary>
    public async Task<VoicePreviewResult> PreviewVoiceAsync(
        string voiceId,
        int pitchHz,
        int ratePct,
        CharacterTtsConfig? draftTts = null,
        string? draftApiKey = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var external = TtsEngineKinds.IsExternal(draftTts?.Engine);
            var audio = await Tts.SynthesizeAsync(new TtsSynthesisRequest
            {
                Text = EdgeVoiceCatalog.GetPreviewText(voiceId),
                VoiceId = voiceId,
                EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(pitchHz),
                EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(ratePct),
                CustomTts = draftTts,
                ApiKeyOverride = external ? draftApiKey : null,
                UseApiKeyOverride = external && draftApiKey is not null,
                AllowFallbackToEdge = !external
            }, cancellationToken).ConfigureAwait(false);
            if (audio is not { Length: > 0 })
            {
                return new(false, AppLanguage.T(
                    "没有合成出声音，换一档音色或稍后再试。",
                    "No audio was produced. Try another voice or try again later."));
            }

            Audio.PlayTtsAudio(audio);
            return new(true, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
    }

    // 把设置里的语音相关开关落到服务上：调频音效、外部语音失败时要不要退回内置音色。
    // 设置每次加载完都会走这里（启动与重读设置）；开关改动的入口另有一份
    public void ApplySpeechPreferences()
    {
        Audio.IsRadioSoundFxEnabled = SettingsStore.Current.RadioSoundFxEnabled;
        if (Tts is TtsRouterService router)
            router.FallbackToEdgeEnabled = SettingsStore.Current.ExternalTtsFallbackToEdge;
    }

    public async Task SetRadioSoundFxEnabledAsync(bool enabled)
    {
        SettingsStore.Current.RadioSoundFxEnabled = enabled;
        Audio.IsRadioSoundFxEnabled = enabled;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    public async Task SetExternalTtsFallbackAsync(bool enabled)
    {
        SettingsStore.Current.ExternalTtsFallbackToEdge = enabled;
        if (Tts is TtsRouterService router)
            router.FallbackToEdgeEnabled = enabled;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    /// <summary>新建一位自定义主播：起个默认的名字和人设，先用内置音色。上限与桌面端一致。</summary>
    public async Task<(CharacterProfile? Profile, string? Failure)> CreateCustomCharacterAsync(CancellationToken cancellationToken = default)
    {
        await _charactersReady.ConfigureAwait(false);
        await _charactersGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_customCharacters.Count >= CustomCharacterStore.MaxCustomCharacters)
                return (null, CustomHostLimitMessage());

            var nextIndex = _customCharacters.Count + 1;
            var id = CustomCharacterStore.CreateNewCustomId();
            string[] accents = ["haru", "hiyori", "mark", "natori", "ren", "mao"];
            var profile = new CharacterProfile
            {
                Id = id,
                DisplayName = AppLanguage.T($"自定义主播 {nextIndex}", $"Custom DJ {nextIndex}"),
                Description = AppLanguage.T("我的专属自定义 AI DJ", "My custom AI radio DJ"),
                VoiceId = "female-shaonv",
                PersonalityPrompt = AppLanguage.T(
                    "你是听众自定义的专属电台 DJ。请始终保持你设定好的角色性格与说话口癖，像真实陪伴听歌的朋友一样自然串场，不要生硬出戏。",
                    "You are a custom radio DJ created by the listener. Stay in character with your signature tone and catchphrases while keeping song intros natural and pleasant."),
                IsCustom = true,
                AccentKey = accents[(nextIndex - 1) % accents.Length],
                Avatar = new CharacterAvatarConfig(),
                TtsConfig = new CharacterTtsConfig { ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(id) }
            };
            lock (_customCharacters)
                _customCharacters.Add(profile);
            try
            {
                await PersistCustomCharactersAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 没存下就撤回，内存与文件保持一致
                lock (_customCharacters)
                    _customCharacters.Remove(profile);
                throw;
            }
            return (profile, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppendLog($"Create custom character failed: {ex.GetType().Name}");
            return (null, ex.Message);
        }
        finally
        {
            _charactersGate.Release();
        }
    }

    /// <summary>
    /// 保存自定义主播。apiKey 传 null 表示不动已经保存的 Key，传空白表示清除，其余写进安全存储——
    /// 密钥只进安全存储，主播文件里留的是槽位名。改回内置音色时顺带清掉用不上的 Key。
    /// </summary>
    public async Task<CharacterSaveResult> SaveCustomCharacterAsync(
        CharacterProfile profile, string? apiKey, CancellationToken cancellationToken = default)
    {
        if (profile is null || !profile.IsCustom)
            return new(false, AppLanguage.T("只能保存自定义主播。", "Only custom hosts can be saved."));

        profile.Id = string.IsNullOrWhiteSpace(profile.Id) ? CustomCharacterStore.CreateNewCustomId() : profile.Id.Trim();
        profile.AccentKey = CustomCharacterStore.NormalizeAccentKey(profile.AccentKey);
        profile.DisplayName = Truncate(profile.DisplayName.Trim(), CustomCharacterStore.MaxDisplayNameLength);
        profile.Description = Truncate(profile.Description?.Trim(), CustomCharacterStore.MaxDescriptionLength);
        profile.PersonalityPrompt = Truncate(profile.PersonalityPrompt?.Trim(), CustomCharacterStore.MaxPersonalityLength);
        var external = TtsEngineKinds.IsExternal(profile.TtsConfig?.Engine);
        var pitch = profile.TtsConfig?.EdgePitchHz ?? 0;
        var rate = profile.TtsConfig?.EdgeRatePct ?? 0;
        profile.TtsConfig = external
            ? profile.TtsConfig!.Clone()
            // 走内置音色时把外部引擎的参数清掉，只留语速音调
            : new CharacterTtsConfig { EdgePitchHz = pitch, EdgeRatePct = rate };
        profile.TtsConfig.ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(profile.Id);
        if (external)
        {
            // 地址在保存时就校验：别等到开口那一刻才发现填错了
            string failure;
            try
            {
                // 安卓版不放行明文流量，自建的语音服务也要走 HTTPS
                failure = TtsRouterService.BuildValidatedEndpoint(profile.TtsConfig.Engine, profile.TtsConfig.BaseUrl).Scheme == Uri.UriSchemeHttps
                    ? string.Empty
                    : AppLanguage.T(
                        "安卓版只接受 https:// 开头的语音服务地址。",
                        "On Android the voice service address must start with https://.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
            {
                failure = ex.Message;
            }

            if (failure.Length > 0)
                return new(false, failure);
        }

        await _charactersReady.ConfigureAwait(false);
        await _charactersGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CharacterProfile? replaced = null;
        try
        {
            lock (_customCharacters)
            {
                var index = _customCharacters.FindIndex(item => item.Id == profile.Id);
                if (index >= 0)
                {
                    replaced = _customCharacters[index];
                    _customCharacters[index] = profile;
                }
                else
                {
                    if (_customCharacters.Count >= CustomCharacterStore.MaxCustomCharacters)
                        return new(false, CustomHostLimitMessage());
                    _customCharacters.Add(profile);
                }
            }

            try
            {
                if (apiKey is not null)
                {
                    var trimmed = apiKey.Trim();
                    if (trimmed.Length == 0)
                        SecureStorage.DeleteApiKey(profile.TtsConfig.ApiKeySlot);
                    else
                        await SecureStorage.SaveApiKeyAsync(profile.TtsConfig.ApiKeySlot, trimmed).ConfigureAwait(false);
                }
                else if (!external)
                    SecureStorage.DeleteApiKey(profile.TtsConfig.ApiKeySlot);

                CommitAvatarDraft(profile, replaced);
                await PersistCustomCharactersAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 没存下就撤回，内存里的那一位与文件上的保持一致。已经搬进这位主播目录的头像帧不退回去：
                // 草稿目录还在，再保存一次就对上了
                UndoCharacterChange(profile, replaced);
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppendLog($"Save custom character failed: {ex.GetType().Name}");
            return new(false, ex.Message);
        }
        finally
        {
            _charactersGate.Release();
        }

        // 草稿里的头像帧已经搬进这位主播的目录，草稿目录不留
        DiscardAvatarDraft(profile);
        if (string.Equals(SettingsStore.Current.CharacterId, profile.Id, StringComparison.OrdinalIgnoreCase))
            ApplyCharacterProfile(profile.Id, SettingsStore.Current.TtsEnabled);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
        return new(true, null);
    }

    // 删掉自定义主播：它的密钥与头像文件一并清掉。正在用的是它就换回第一位内置主播
    public async Task<bool> DeleteCustomCharacterAsync(string characterId, CancellationToken cancellationToken = default)
    {
        await _charactersReady.ConfigureAwait(false);
        await _charactersGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CharacterProfile? removed = null;
        try
        {
            lock (_customCharacters)
            {
                removed = _customCharacters.FirstOrDefault(item => item.Id == characterId);
                if (removed is not null)
                    _customCharacters.Remove(removed);
            }
            if (removed is null)
                return false;

            await PersistCustomCharactersAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 没存下就放回去，内存与文件保持一致
            if (removed is not null)
                lock (_customCharacters)
                    _customCharacters.Add(removed);
            AppendLog($"Delete custom character failed: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            _charactersGate.Release();
        }

        SecureStorage.DeleteApiKey(CustomCharacterStore.GetTtsApiKeySlot(characterId));
        CustomCharacters.DeleteCharacterAssets(characterId);
        if (string.Equals(SettingsStore.Current.CharacterId, characterId, StringComparison.OrdinalIgnoreCase))
        {
            SettingsStore.Current.CharacterId = CharacterProfile.Presets[0].Id;
            ApplyCharacterProfile(CharacterProfile.Presets[0].Id, SettingsStore.Current.TtsEnabled);
            await SettingsStore.SaveAsync().ConfigureAwait(false);
        }
        SettingsUpdated?.Invoke();
        NotifyUpdated();
        return true;
    }

    /// <summary>
    /// 给编辑器里的草稿换一帧头像：slot 是 idle / speaking / blink。imageBytes 传 null 表示撤掉这一帧。
    /// 图片当场落盘，不过落在草稿自己的目录里，文件名记在传进来的这份草稿上；保存时才搬进这位主播的目录，
    /// 编辑器丢掉草稿时调 <see cref="DiscardAvatarDraft"/>。返回这一帧的完整路径，供预览用。
    /// 不是图片或超过 2 MB 时抛出来，由界面转成提示。
    /// </summary>
    public string? SetCustomAvatarFrame(CharacterProfile draft, string slot, byte[]? imageBytes)
    {
        if (draft is null || !draft.IsCustom)
            throw new InvalidOperationException(AppLanguage.T("只能给自定义主播设置头像。", "Only custom hosts can have a custom avatar."));

        draft.Avatar ??= new CharacterAvatarConfig();
        if (imageBytes is null)
        {
            AssignSlot(draft.Avatar, slot, string.Empty);
            return null;
        }

        var draftId = GetAvatarDraftId(draft);
        var file = CustomCharacters.ImportAvatarImageBytes(draftId, slot, imageBytes);
        AssignSlot(draft.Avatar, slot, file);
        return CustomCharacters.ResolveAssetPath(draftId, file);
    }

    /// <summary>
    /// 草稿里某一帧头像现在的完整路径，给预览用：换上的在草稿目录里，没动过的仍在这位主播的目录里；
    /// 撤掉了或没设过为 null
    /// </summary>
    public string? ResolveDraftAvatarFrame(CharacterProfile draft, string slot)
    {
        var name = SlotFile(draft.Avatar ?? new CharacterAvatarConfig(), slot);
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string? draftId;
        lock (_avatarDraftsGate)
            _avatarDrafts.TryGetValue(draft, out draftId);
        return CustomCharacters.ResolveAssetPath(draftId ?? string.Empty, name) ?? CustomCharacters.ResolveAssetPath(draft.Id, name);
    }

    /// <summary>编辑器丢掉这份草稿时调用：草稿里换上的头像帧连同目录一起清掉，已保存的那位不受影响</summary>
    public void DiscardAvatarDraft(CharacterProfile draft)
    {
        string? draftId;
        lock (_avatarDraftsGate)
        {
            if (!_avatarDrafts.TryGetValue(draft, out draftId))
                return;
            _avatarDrafts.Remove(draft);
        }
        CustomCharacters.DeleteCharacterAssets(draftId);
    }

    // 这份草稿自己的资产目录编号，第一次换头像时建
    private string GetAvatarDraftId(CharacterProfile draft)
    {
        lock (_avatarDraftsGate)
        {
            if (!_avatarDrafts.TryGetValue(draft, out var draftId))
                _avatarDrafts[draft] = draftId = AvatarDraftIdPrefix + Guid.NewGuid().ToString("N");
            return draftId;
        }
    }

    // 保存时把草稿里的头像帧搬进这位主播的目录：换上的搬过去，撤掉的删掉；没动过的槽位不碰。
    // saved 是保存之前的那一份，用来分辨「撤掉」和「本来就没有」
    private void CommitAvatarDraft(CharacterProfile profile, CharacterProfile? saved)
    {
        string? draftId;
        lock (_avatarDraftsGate)
            _avatarDrafts.TryGetValue(profile, out draftId);

        profile.Avatar ??= new CharacterAvatarConfig();
        var before = saved?.Avatar ?? new CharacterAvatarConfig();
        foreach (var slot in AvatarFrameSlots)
        {
            var name = SlotFile(profile.Avatar, slot);
            var staged = draftId is null ? null : CustomCharacters.ResolveAssetPath(draftId, name);
            if (staged is not null)
                AssignSlot(profile.Avatar, slot, CustomCharacters.ImportAvatarImageBytes(profile.Id, slot, File.ReadAllBytes(staged)));
            else if (string.IsNullOrEmpty(name) && CustomCharacters.ResolveAssetPath(profile.Id, SlotFile(before, slot)) is { } savedPath)
                File.Delete(savedPath);
        }
    }

    // 保存没成时把内存里的那一位还原：新加的撤掉，改动的换回原来那份
    private void UndoCharacterChange(CharacterProfile profile, CharacterProfile? replaced)
    {
        lock (_customCharacters)
        {
            var index = _customCharacters.IndexOf(profile);
            if (index < 0)
                return;
            if (replaced is null)
                _customCharacters.RemoveAt(index);
            else
                _customCharacters[index] = replaced;
        }
    }

    // 这位主播有没有存过语音服务的 Key。密钥本身不回显
    public async Task<bool> HasCharacterApiKeyAsync(string characterId)
        => !string.IsNullOrWhiteSpace(await SecureStorage.GetApiKeyAsync(CustomCharacterStore.GetTtsApiKeySlot(characterId)).ConfigureAwait(false));

    // 这位主播某一帧头像的完整路径；没设过或文件不在了为 null
    public string? ResolveCharacterAssetPath(string characterId, string? fileName)
        => CustomCharacters.ResolveAssetPath(characterId, fileName);

    private static string? SlotFile(CharacterAvatarConfig avatar, string slot) => slot switch
    {
        "speaking" => avatar.SpeakingImageFile,
        "blink" => avatar.BlinkImageFile,
        _ => avatar.IdleImageFile
    };

    private static void AssignSlot(CharacterAvatarConfig avatar, string slot, string file)
    {
        switch (slot)
        {
            case "speaking": avatar.SpeakingImageFile = file; break;
            case "blink": avatar.BlinkImageFile = file; break;
            default: avatar.IdleImageFile = file; break;
        }
    }

    /// <summary>导入角色卡（.trdj 或 .zip）。卡片里的密钥与本机路径在导出时就已经剥掉。</summary>
    public async Task<CharacterCardResult> ImportCharacterCardAsync(byte[] archive, CancellationToken cancellationToken = default)
    {
        await _charactersReady.ConfigureAwait(false);
        await _charactersGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var tempPath = Paths.GetCachePath("imports", $"{Guid.NewGuid():N}.trdj");
        try
        {
            if (_customCharacters.Count >= CustomCharacterStore.MaxCustomCharacters)
                return new(false, null, false, false, CustomHostLimitMessage());

            Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
            await File.WriteAllBytesAsync(tempPath, archive, cancellationToken).ConfigureAwait(false);
            var imported = await Task.Run(() => new CharacterCardArchiveService(CustomCharacters).ImportCard(tempPath), cancellationToken)
                .ConfigureAwait(false);
            var switchedFromGptSovits = string.Equals(
                TtsEngineKinds.Normalize(imported.Profile.TtsConfig?.Engine),
                TtsEngineKinds.GptSovits,
                StringComparison.OrdinalIgnoreCase);
            if (switchedFromGptSovits)
            {
                // 安卓端不提供 GPT-SoVITS，落盘前即切回内置音色，避免未重新保存直接上岗时合成报错
                imported.Profile.TtsConfig = new CharacterTtsConfig
                {
                    EdgePitchHz = imported.Profile.TtsConfig?.EdgePitchHz ?? 0,
                    EdgeRatePct = imported.Profile.TtsConfig?.EdgeRatePct ?? 0,
                    ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(imported.Profile.Id)
                };
            }
            lock (_customCharacters)
                _customCharacters.Add(imported.Profile);
            try
            {
                await PersistCustomCharactersAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 没存下就撤回，内存里的那一位与文件上的保持一致：刚从卡片里解出来的头像也一并清掉
                lock (_customCharacters)
                    _customCharacters.Remove(imported.Profile);
                CustomCharacters.DeleteCharacterAssets(imported.Profile.Id);
                throw;
            }
            return new(true, imported.Profile, switchedFromGptSovits, !switchedFromGptSovits && imported.NeedsApiKey, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppendLog($"Import character card failed: {ex.GetType().Name}");
            return new(false, null, false, false, ex.Message);
        }
        finally
        {
            _charactersGate.Release();
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    /// <summary>把自定义主播导出成角色卡文件，放在缓存目录的 exports/ 下；返回文件路径。</summary>
    public string ExportCharacterCardFile(string characterId)
    {
        CharacterProfile? character;
        lock (_customCharacters)
            character = _customCharacters.FirstOrDefault(item => item.Id == characterId);
        if (character is null)
            throw new InvalidOperationException(AppLanguage.T("只能导出自定义主播。", "Only custom hosts can be exported."));

        var dir = Paths.GetCachePath("exports");
        Directory.CreateDirectory(dir);
        var unsafeName = string.IsNullOrWhiteSpace(character.DisplayName) ? character.Id : character.DisplayName;
        var safeName = string.Join('_', unsafeName.Split(Path.GetInvalidFileNameChars()));
        var path = Path.Combine(dir, $"{safeName}-{character.Id}.trdj");
        new CharacterCardArchiveService(CustomCharacters).ExportCard(character, path);
        return path;
    }

    private static string CustomHostLimitMessage()
        => AppLanguage.T(
            $"自定义主播最多 {CustomCharacterStore.MaxCustomCharacters} 位。",
            $"You can have at most {CustomCharacterStore.MaxCustomCharacters} custom hosts.");

    private async Task PersistCustomCharactersAsync(CancellationToken cancellationToken)
    {
        List<CharacterProfile> snapshot;
        lock (_customCharacters)
            snapshot = [.. _customCharacters];
        // 读写文件是同步的，放到线程池上，别卡住调用方
        await Task.Run(() =>
        {
            CustomCharacters.SaveAll(snapshot);
            CustomCharacters.SyncVisualRegistry(snapshot);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task LoadCustomCharactersAsync()
    {
        var loaded = await Task.Run(() =>
        {
            // 上次退出时还开着的编辑器留下的草稿目录，里面只有没保存的头像帧
            DeleteStaleAvatarDrafts();
            var profiles = CustomCharacters.LoadAll();
            // 头像注册表跟着填上，自定义主播的头像不必等到第一次保存才出现
            CustomCharacters.SyncVisualRegistry(profiles);
            return profiles;
        }).ConfigureAwait(false);
        lock (_customCharacters)
            _customCharacters = [.. loaded];
    }

    private void DeleteStaleAvatarDrafts()
    {
        if (!Directory.Exists(CustomCharacters.AssetsRootDirectory))
            return;
        foreach (var directory in Directory.EnumerateDirectories(CustomCharacters.AssetsRootDirectory, AvatarDraftIdPrefix + "*"))
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static string Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max];
}
