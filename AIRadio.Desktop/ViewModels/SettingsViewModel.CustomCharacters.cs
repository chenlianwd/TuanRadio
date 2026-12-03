using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using Serilog;

namespace AIRadio.Desktop.ViewModels;

public partial class SettingsViewModel
{
    private ICustomCharacterStore _customCharacterStore = null!;
    private CharacterCardArchiveService _cardArchiveService = null!;
    private IDisposable? _ttsEngineSub;
    private IDisposable? _ttsBaseUrlSub;
    private IDisposable? _ttsFallbackSub;
    private IDisposable? _ttsApiKeySub;
    private IDisposable? _edgeProsodySub;
    private IDisposable? _avatarPixelateSub;
    private Avalonia.Threading.DispatcherTimer? _avatarPreviewTimer;
    private IDisposable? _avatarPreviewTabSub;
    private Func<string>? _characterCardStatusFactory;
    private Func<string>? _avatarPromptCopyStatusFactory;
    private Func<string>? _externalTtsPresetHintFactory;
    private bool _isLoadingCustomDraft;
    private bool _customTtsApiKeyDirty;
    private int _customApiKeyLoadEpoch;
    private int _siliconFlowKeyCheckEpoch;
    private int _avatarPreviewEpoch;
    private int _avatarPreviewStepIndex;

    private const int AvatarPreviewFirstBlinkStepIndex = 4;

    private static readonly (int MouthLevel, bool IsBlinking, bool IsSpeaking)[] AvatarPreviewSequence =
    [
        (2, false, true),
        (0, false, true),
        (3, false, true),
        (0, false, false),
        (0, true, false),
        (0, false, false),
        (0, true, false),
        (0, false, false),
        (1, false, true),
        (0, false, false),
    ];

    [Reactive] public partial bool IsEditingCustomCharacter { get; set; }
    [Reactive] public partial string CustomCharacterName { get; set; } = string.Empty;
    [Reactive] public partial string CustomCharacterDescription { get; set; } = string.Empty;
    [Reactive] public partial string CustomCharacterAccentKey { get; set; } = "haru";
    [Reactive] public partial bool CustomAvatarPixelate { get; set; }
    [Reactive] public partial string? CustomAvatarIdlePath { get; set; }
    [Reactive] public partial string? CustomAvatarSpeakingPath { get; set; }
    [Reactive] public partial string? CustomAvatarBlinkPath { get; set; }
    [Reactive] public partial bool HasCustomAvatarIdle { get; set; }
    [Reactive] public partial bool HasCustomAvatarSpeaking { get; set; }
    [Reactive] public partial bool HasCustomAvatarBlink { get; set; }
    [Reactive] public partial bool IsMultiFrameAvatarExpanded { get; set; }
    [Reactive] public partial string CustomAvatarSummary { get; set; } = string.Empty;
    [Reactive] public partial bool CanPreviewAvatarAnimation { get; set; } = true;
    [Reactive] public partial bool IsPreviewingAvatarAnimation { get; set; }
    [Reactive] public partial int PreviewAvatarMouthLevel { get; set; }
    [Reactive] public partial bool PreviewAvatarIsBlinking { get; set; }
    [Reactive] public partial bool PreviewAvatarIsSpeaking { get; set; }
    [Reactive] public partial string AvatarPreviewButtonText { get; set; } = string.Empty;
    [Reactive] public partial string AvatarPreviewStateLabel { get; set; } = string.Empty;
    [Reactive] public partial string AvatarPreviewTooltip { get; set; } = string.Empty;
    [Reactive] public partial string AvatarPromptCopyStatus { get; set; } = string.Empty;
    [Reactive] public partial bool HasAvatarPromptCopyStatus { get; set; }

    [Reactive] public partial List<VoiceOption> CharacterAccentOptions { get; set; } = new();
    [Reactive] public partial List<VoiceOption> TtsEngineOptions { get; set; } = new();
    [Reactive] public partial List<VoiceOption> SiliconFlowPresetVoices { get; set; } = new();

    [Reactive] public partial int CharacterEdgePitchHz { get; set; }
    [Reactive] public partial int CharacterEdgeRatePct { get; set; }
    [Reactive] public partial string CharacterEdgePitchLabel { get; set; } = string.Empty;
    [Reactive] public partial string CharacterEdgeRateLabel { get; set; } = string.Empty;
    [Reactive] public partial bool HasCustomEdgeProsody { get; set; }

    [Reactive] public partial bool IsExternalTtsExpanded { get; set; }
    [Reactive] public partial string ExternalTtsExpanderHeader { get; set; } = string.Empty;
    [Reactive] public partial string ExternalTtsPresetHint { get; set; } = string.Empty;
    [Reactive] public partial bool HasExternalTtsPresetHint { get; set; }
    [Reactive] public partial bool ShowExternalTtsModelField { get; set; }
    [Reactive] public partial string CharacterTtsModelWatermark { get; set; } = string.Empty;
    [Reactive] public partial bool IsSiliconFlowCosyVoiceContext { get; set; }
    [Reactive] public partial bool CanReuseSiliconFlowLlmKey { get; set; }

    [Reactive] public partial string CharacterTtsEngine { get; set; } = TtsEngineKinds.Edge;
    [Reactive] public partial bool IsEdgeTtsSelected { get; set; } = true;
    [Reactive] public partial bool IsExternalTtsSelected { get; set; }
    [Reactive] public partial bool IsOpenAiTtsSelected { get; set; }
    [Reactive] public partial bool IsGptSovitsSelected { get; set; }
    [Reactive] public partial bool IsFishAudioSelected { get; set; }

    [Reactive] public partial string CharacterTtsBaseUrl { get; set; } = string.Empty;
    [Reactive] public partial string CharacterTtsBaseUrlWatermark { get; set; } = string.Empty;
    [Reactive] public partial string CharacterTtsModel { get; set; } = string.Empty;
    [Reactive] public partial string CharacterTtsVoice { get; set; } = string.Empty;
    [Reactive] public partial string CharacterTtsVoiceWatermark { get; set; } = string.Empty;
    [Reactive] public partial string CharacterTtsRefAudioPath { get; set; } = string.Empty;
    [Reactive] public partial string CharacterTtsPromptText { get; set; } = string.Empty;
    [Reactive] public partial string CharacterTtsPromptLang { get; set; } = "zh";
    [Reactive] public partial string CharacterTtsTextLang { get; set; } = "auto";
    [Reactive] public partial string CharacterTtsSpeedText { get; set; } = "1.0";
    [Reactive] public partial string CharacterTtsApiKey { get; set; } = string.Empty;
    [Reactive] public partial bool ExternalTtsFallbackToEdge { get; set; } = true;

    [Reactive] public partial string CharacterCardStatus { get; set; } = string.Empty;
    [Reactive] public partial bool HasCharacterCardStatus { get; set; }

    public ReactiveCommand<Unit, Unit> CreateCustomCharacterCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> DeleteCustomCharacterCommand { get; private set; } = null!;
    public ReactiveCommand<string, Unit> ClearCustomAvatarCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> ToggleAvatarPreviewCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> ResetEdgeProsodyCommand { get; private set; } = null!;
    public ReactiveCommand<string, Unit> ApplyTtsPresetCommand { get; private set; } = null!;
    public ReactiveCommand<string, Unit> SelectSiliconFlowVoiceCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> ReuseSiliconFlowApiKeyCommand { get; private set; } = null!;

    private void InitializeCustomCharacters(ICustomCharacterStore? customCharacterStore)
    {
        if (customCharacterStore != null)
        {
            _customCharacterStore = customCharacterStore;
        }
        else
        {
            var settingsFileName = System.IO.Path.GetFileName(_settingsFile);
            var storeBaseDir = string.Equals(settingsFileName, "settings.json", StringComparison.OrdinalIgnoreCase)
                ? _settingsDir
                : System.IO.Path.Combine(_settingsDir, System.IO.Path.GetFileNameWithoutExtension(_settingsFile) + "_chars");
            _customCharacterStore = new CustomCharacterStore(storeBaseDir);
        }
        _cardArchiveService = new CharacterCardArchiveService(_customCharacterStore);

        CreateCustomCharacterCommand = ReactiveCommand.Create(CreateCustomCharacter);
        DeleteCustomCharacterCommand = ReactiveCommand.CreateFromTask(
            DeleteCustomCharacterAsync,
            this.WhenAnyValue(x => x.IsEditingCustomCharacter));
        ClearCustomAvatarCommand = ReactiveCommand.Create<string>(ClearCustomAvatarSlot);
        ToggleAvatarPreviewCommand = ReactiveCommand.Create(
            ToggleAvatarPreview,
            this.WhenAnyValue(
                x => x.CanPreviewAvatarAnimation,
                x => x.IsPreviewingAvatarAnimation,
                (canPreview, isPreviewing) => canPreview || isPreviewing));
        ResetEdgeProsodyCommand = ReactiveCommand.Create(
            ResetEdgeProsody,
            this.WhenAnyValue(x => x.HasCustomEdgeProsody));
        ApplyTtsPresetCommand = ReactiveCommand.Create<string>(ApplyTtsPreset);
        SelectSiliconFlowVoiceCommand = ReactiveCommand.Create<string>(voiceId =>
        {
            if (!string.IsNullOrWhiteSpace(voiceId))
                CharacterTtsVoice = voiceId.Trim();
        });
        ReuseSiliconFlowApiKeyCommand = ReactiveCommand.CreateFromTask(ReuseSiliconFlowApiKeyAsync);

        _ttsEngineSub = this.WhenAnyValue(x => x.CharacterTtsEngine)
            .Subscribe(UpdateTtsEngineVisibility);

        _ttsBaseUrlSub = this.WhenAnyValue(x => x.CharacterTtsBaseUrl, x => x.CharacterTtsEngine)
            .Subscribe(_ => UpdateExternalTtsContextState());

        _edgeProsodySub = this.WhenAnyValue(x => x.CharacterEdgePitchHz, x => x.CharacterEdgeRatePct)
            .Subscribe(_ => UpdateEdgeProsodyLabels());

        _ttsFallbackSub = this.WhenAnyValue(x => x.ExternalTtsFallbackToEdge)
            .Subscribe(enabled =>
            {
                if (_tts is TtsRouterService router)
                    router.FallbackToEdgeEnabled = enabled;
            });

        _ttsApiKeySub = this.WhenAnyValue(x => x.CharacterTtsApiKey)
            .Skip(1)
            .Subscribe(_ =>
            {
                if (!_isLoadingCustomDraft)
                {
                    _customTtsApiKeyDirty = true;
                    UpdateExternalTtsContextState();
                }
            });

        _avatarPixelateSub = this.WhenAnyValue(x => x.CustomAvatarPixelate)
            .Skip(1)
            .Subscribe(_ => RefreshCustomAvatarSummary());

        _avatarPreviewTabSub = this.WhenAnyValue(x => x.TabIndex)
            .Subscribe(tab =>
            {
                if (tab != 2)
                    StopAvatarPreview();
                else
                    UpdateExternalTtsContextState();
            });

        RebuildCustomCharacterLocalizedOptions();
    }

    private void RebuildCustomCharacterLocalizedOptions()
    {
        var accent = CustomCharacterAccentKey;
        CharacterAccentOptions = new List<VoiceOption>
        {
            new() { Id = "haru", DisplayName = AppLanguage.T("晨光金", "Morning Gold") },
            new() { Id = "hiyori", DisplayName = AppLanguage.T("夜幕紫", "Midnight Violet") },
            new() { Id = "mao", DisplayName = AppLanguage.T("蓝灰钢", "Steel Blue") },
            new() { Id = "mark", DisplayName = AppLanguage.T("青碧绿", "Teal Cyan") },
            new() { Id = "natori", DisplayName = AppLanguage.T("玫瑰粉", "Rose Pink") },
            new() { Id = "ren", DisplayName = AppLanguage.T("炽烈红", "Ember Red") }
        };
        CustomCharacterAccentKey = CustomCharacterStore.NormalizeAccentKey(accent);
        this.RaisePropertyChanged(nameof(CustomCharacterAccentKey));

        var engine = CharacterTtsEngine;
        TtsEngineOptions = new List<VoiceOption>
        {
            new() { Id = TtsEngineKinds.Edge, DisplayName = AppLanguage.T("Edge TTS（内置免费）", "Edge TTS (built-in free)") },
            new() { Id = TtsEngineKinds.OpenAiCompatible, DisplayName = AppLanguage.T("OpenAI 兼容 TTS（硅基流动 / Kokoro / OpenAI）", "OpenAI-compatible TTS (SiliconFlow / Kokoro / OpenAI)") },
            new() { Id = TtsEngineKinds.FishAudio, DisplayName = AppLanguage.T("Fish Audio（社区云端 / 自建）", "Fish Audio (cloud community / self-hosted)") },
            new() { Id = TtsEngineKinds.GptSovits, DisplayName = AppLanguage.T("GPT-SoVITS v2（本地免费克隆，需独显）", "GPT-SoVITS v2 (local cloning, GPU required)") }
        };
        SiliconFlowPresetVoices = new List<VoiceOption>
        {
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:anna", DisplayName = AppLanguage.T("安娜 · 沉稳女声", "Anna · Calm female") },
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:claire", DisplayName = AppLanguage.T("克莱尔 · 温柔女声", "Claire · Gentle female") },
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:diana", DisplayName = AppLanguage.T("黛安娜 · 欢快女声", "Diana · Upbeat female") },
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:bella", DisplayName = AppLanguage.T("贝拉 · 激情女声", "Bella · Lively female") },
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:alex", DisplayName = AppLanguage.T("亚历克斯 · 沉稳男声", "Alex · Calm male") },
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:charles", DisplayName = AppLanguage.T("查尔斯 · 磁性男声", "Charles · Warm male") },
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:david", DisplayName = AppLanguage.T("大卫 · 欢快男声", "David · Upbeat male") },
            new() { Id = "FunAudioLLM/CosyVoice2-0.5B:benjamin", DisplayName = AppLanguage.T("本杰明 · 低沉男声", "Benjamin · Deep male") }
        };
        CharacterTtsEngine = TtsEngineKinds.Normalize(engine);
        this.RaisePropertyChanged(nameof(CharacterTtsEngine));
        UpdateTtsEngineVisibility(CharacterTtsEngine);

        if (_characterCardStatusFactory != null)
            CharacterCardStatus = _characterCardStatusFactory();
        if (_avatarPromptCopyStatusFactory != null)
            AvatarPromptCopyStatus = _avatarPromptCopyStatusFactory();
        if (_externalTtsPresetHintFactory != null)
            ExternalTtsPresetHint = _externalTtsPresetHintFactory();
        UpdateEdgeProsodyLabels();
        RefreshCustomAvatarSummary();
        UpdateAvatarPreviewLabels();
    }

    private void UpdateTtsEngineVisibility(string? rawEngine)
    {
        var engine = TtsEngineKinds.Normalize(rawEngine);
        IsEdgeTtsSelected = engine == TtsEngineKinds.Edge;
        IsOpenAiTtsSelected = engine == TtsEngineKinds.OpenAiCompatible;
        IsGptSovitsSelected = engine == TtsEngineKinds.GptSovits;
        IsFishAudioSelected = engine == TtsEngineKinds.FishAudio;
        IsExternalTtsSelected = !IsEdgeTtsSelected;
        ShowExternalTtsModelField = IsOpenAiTtsSelected || IsFishAudioSelected;

        CharacterTtsBaseUrlWatermark = engine switch
        {
            TtsEngineKinds.GptSovits => "http://127.0.0.1:9880",
            TtsEngineKinds.FishAudio => TtsRouterService.DefaultFishAudioBaseUrl,
            TtsEngineKinds.OpenAiCompatible => "https://api.siliconflow.cn/v1",
            _ => string.Empty
        };

        CharacterTtsModelWatermark = engine switch
        {
            TtsEngineKinds.FishAudio => AppLanguage.T("s3-pro-free（免费试听档）/ s3-pro / 自建留空", "s3-pro-free (free tier) / s3-pro / blank for self-hosted"),
            TtsEngineKinds.OpenAiCompatible => "tts-1 / FunAudioLLM/CosyVoice2-0.5B",
            _ => string.Empty
        };

        CharacterTtsVoiceWatermark = engine switch
        {
            TtsEngineKinds.FishAudio => AppLanguage.T("填写 Fish Audio 32 位 reference_id（留空走默认声线）", "Fish Audio 32-char reference_id (optional)"),
            TtsEngineKinds.OpenAiCompatible => AppLanguage.T("例如：alloy 或模型专属音色名", "e.g. alloy or provider voice ID"),
            _ => string.Empty
        };

        ExternalTtsExpanderHeader = engine switch
        {
            TtsEngineKinds.OpenAiCompatible => AppLanguage.T("进阶：外部语音服务（已选：OpenAI 兼容）", "Advanced: External voice (OpenAI-compatible)"),
            TtsEngineKinds.FishAudio => AppLanguage.T("进阶：外部语音服务（已选：Fish Audio）", "Advanced: External voice (Fish Audio)"),
            TtsEngineKinds.GptSovits => AppLanguage.T("进阶：外部语音服务（已选：GPT-SoVITS 本地）", "Advanced: External voice (GPT-SoVITS local)"),
            _ => AppLanguage.T("进阶：连接外部语音服务（默认使用内置免费 Edge）", "Advanced: External voice service (using free Edge TTS)")
        };

        UpdateExternalTtsContextState();
    }

    private void UpdateEdgeProsodyLabels()
    {
        var pitch = CharacterTtsConfig.ClampEdgePitch(CharacterEdgePitchHz);
        var rate = CharacterTtsConfig.ClampEdgeRate(CharacterEdgeRatePct);
        CharacterEdgePitchLabel = pitch == 0
            ? AppLanguage.T("默认", "Default")
            : (pitch > 0 ? $"+{pitch} Hz" : $"{pitch} Hz");
        CharacterEdgeRateLabel = rate == 0
            ? AppLanguage.T("默认", "Default")
            : (rate > 0 ? $"+{rate}%" : $"{rate}%");
        HasCustomEdgeProsody = pitch != 0 || rate != 0;
    }

    public void ResetEdgeProsody()
    {
        CharacterEdgePitchHz = 0;
        CharacterEdgeRatePct = 0;
    }

    public void ApplyTtsPreset(string? presetId)
    {
        switch (presetId?.Trim().ToLowerInvariant())
        {
            case "siliconflow":
                CharacterTtsEngine = TtsEngineKinds.OpenAiCompatible;
                CharacterTtsBaseUrl = "https://api.siliconflow.cn/v1";
                CharacterTtsModel = "FunAudioLLM/CosyVoice2-0.5B";
                if (string.IsNullOrWhiteSpace(CharacterTtsVoice) || !CharacterTtsVoice.StartsWith("FunAudioLLM/", StringComparison.OrdinalIgnoreCase))
                    CharacterTtsVoice = "FunAudioLLM/CosyVoice2-0.5B:anna";
                IsExternalTtsExpanded = true;
                SetExternalTtsPresetHint(() => AppLanguage.T(
                    "已填入硅基流动 CosyVoice2 预设：下方可直接点选中文音色，只需粘贴 API Key（或复用 AI 服务密钥）即可试听。",
                    "Filled SiliconFlow CosyVoice2 preset: pick a voice below and paste your API key (or reuse your AI service key) to preview."));
                break;

            case "fish_free":
                CharacterTtsEngine = TtsEngineKinds.FishAudio;
                CharacterTtsBaseUrl = TtsRouterService.DefaultFishAudioBaseUrl;
                CharacterTtsModel = "s3-pro-free";
                IsExternalTtsExpanded = true;
                SetExternalTtsPresetHint(() => AppLanguage.T(
                    "已填入 Fish Audio 免费测试档（s3-pro-free）：粘贴 API Key 并填入社区声音的 reference_id 即可试听。",
                    "Filled Fish Audio free tier (s3-pro-free): paste your API key and a community voice reference_id to preview."));
                break;

            case "kokoro_local":
                CharacterTtsEngine = TtsEngineKinds.OpenAiCompatible;
                CharacterTtsBaseUrl = "http://127.0.0.1:8880/v1";
                CharacterTtsModel = "kokoro";
                CharacterTtsVoice = "af_bella";
                IsExternalTtsExpanded = true;
                SetExternalTtsPresetHint(() => AppLanguage.T(
                    "已填入本地 Kokoro-FastAPI 预设（免费免 Key、纯 CPU 可跑）：请先在本机 8880 端口启动服务。",
                    "Filled local Kokoro-FastAPI preset (free, no key, CPU-friendly): make sure the local service is running on port 8880."));
                break;

            case "gpt_sovits_local":
                CharacterTtsEngine = TtsEngineKinds.GptSovits;
                CharacterTtsBaseUrl = "http://127.0.0.1:9880";
                CharacterTtsPromptLang = "zh";
                CharacterTtsTextLang = "auto";
                IsExternalTtsExpanded = true;
                SetExternalTtsPresetHint(() => AppLanguage.T(
                    "已填入本地 GPT-SoVITS v2 预设（免费克隆，需独显）：请先启动 api_v2.py 并选择一段 3–10 秒本机参考音频。",
                    "Filled local GPT-SoVITS v2 preset (free cloning, GPU required): launch api_v2.py and choose a 3–10s local reference clip."));
                break;

            default:
                CharacterTtsEngine = TtsEngineKinds.Edge;
                SetExternalTtsPresetHint(null);
                break;
        }
        UpdateExternalTtsContextState();
    }

    private void SetExternalTtsPresetHint(Func<string>? factory)
    {
        _externalTtsPresetHintFactory = factory;
        ExternalTtsPresetHint = factory == null ? string.Empty : factory();
        HasExternalTtsPresetHint = !string.IsNullOrEmpty(ExternalTtsPresetHint);
    }

    private void UpdateExternalTtsContextState(bool deferKeyCheck = false)
    {
        var isSf = IsOpenAiTtsSelected &&
            !string.IsNullOrWhiteSpace(CharacterTtsBaseUrl) &&
            CharacterTtsBaseUrl.Contains("siliconflow", StringComparison.OrdinalIgnoreCase);
        IsSiliconFlowCosyVoiceContext = isSf;

        if (_isLoadingCustomDraft || deferKeyCheck || !isSf || !string.IsNullOrWhiteSpace(CharacterTtsApiKey))
        {
            unchecked { _siliconFlowKeyCheckEpoch++; }
            CanReuseSiliconFlowLlmKey = false;
            return;
        }

        var checkEpoch = ++_siliconFlowKeyCheckEpoch;
        _ = CheckSiliconFlowLlmKeyAvailableAsync(checkEpoch);
    }

    private async Task<string?> TryReadSiliconFlowLlmKeyAsync()
    {
        if (string.Equals(ActivePresetId, "siliconflow", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(ApiKey))
        {
            return ApiKey.Trim();
        }

        if (_llmPresetProfiles.TryGetValue("siliconflow", out var profile) &&
            !string.IsNullOrWhiteSpace(profile.ApiKey))
        {
            return profile.ApiKey.Trim();
        }

        var slots = new[]
        {
            LlmPresetCredentialSlot("siliconflow", "openai"),
            LlmPresetCredentialSlot("siliconflow", "openai-intl")
        };
        foreach (var slot in slots)
        {
            try
            {
                var stored = await _secureStorage.GetApiKeyAsync(slot);
                if (!string.IsNullOrWhiteSpace(stored))
                    return stored.Trim();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Could not inspect SiliconFlow LLM key slot {Slot}", slot);
            }
        }
        return null;
    }

    private async Task CheckSiliconFlowLlmKeyAvailableAsync(int epoch)
    {
        var key = await TryReadSiliconFlowLlmKeyAsync();
        if (Volatile.Read(ref _disposed) != 0)
            return;

        RunOnUiThread(() =>
        {
            if (_siliconFlowKeyCheckEpoch != epoch || Volatile.Read(ref _disposed) != 0)
                return;
            CanReuseSiliconFlowLlmKey = IsSiliconFlowCosyVoiceContext &&
                string.IsNullOrWhiteSpace(CharacterTtsApiKey) &&
                !string.IsNullOrWhiteSpace(key);
        });
    }

    public async Task ReuseSiliconFlowApiKeyAsync()
    {
        var targetCharacterId = SelectedCharacter?.Id;
        var key = await TryReadSiliconFlowLlmKeyAsync();
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (string.IsNullOrWhiteSpace(key))
        {
            CanReuseSiliconFlowLlmKey = false;
            return;
        }

        // await 期间用户切走了主播或改用了其他语音引擎时，不得把硅基流动 Key 误填到新目标
        if (!IsSiliconFlowCosyVoiceContext ||
            SelectedCharacter == null ||
            !string.Equals(SelectedCharacter.Id, targetCharacterId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CharacterTtsApiKey = key;
        _customTtsApiKeyDirty = true;
        CanReuseSiliconFlowLlmKey = false;
        SetExternalTtsPresetHint(() => AppLanguage.T(
            "已复用你在「AI 服务」中保存的硅基流动 API Key，可以直接点「试听」测试。",
            "Reused your saved SiliconFlow API key from AI Services. Click Preview to test it now."));
    }

    private void SetCharacterCardStatus(Func<string>? factory)
    {
        _characterCardStatusFactory = factory;
        CharacterCardStatus = factory == null ? string.Empty : factory();
        HasCharacterCardStatus = !string.IsNullOrEmpty(CharacterCardStatus);
    }

    private void LoadCustomCharactersIntoCollection()
    {
        var loaded = _customCharacterStore.LoadAll();
        // 保留前 6 位内置预设，重建后面的自定义主播列表
        for (var i = Characters.Count - 1; i >= 0; i--)
        {
            if (Characters[i].IsCustom)
                Characters.RemoveAt(i);
        }

        foreach (var custom in loaded)
            Characters.Add(custom);

        _customCharacterStore.SyncVisualRegistry(loaded);
    }

    private void LoadCustomCharacterEditorDraft(CharacterProfile character)
    {
        StopAvatarPreview();
        ClearAvatarPromptCopyStatus();
        SetExternalTtsPresetHint(null);
        _isLoadingCustomDraft = true;
        _customTtsApiKeyDirty = false;
        var loadEpoch = ++_customApiKeyLoadEpoch;
        try
        {
            IsEditingCustomCharacter = character.IsCustom;
            if (!character.IsCustom)
            {
                CustomCharacterName = character.DisplayName;
                CustomCharacterDescription = character.Description;
                CustomCharacterAccentKey = CustomCharacterStore.NormalizeAccentKey(character.Id);
                CustomAvatarPixelate = false;
                CustomAvatarIdlePath = null;
                CustomAvatarSpeakingPath = null;
                CustomAvatarBlinkPath = null;
                HasCustomAvatarIdle = false;
                HasCustomAvatarSpeaking = false;
                HasCustomAvatarBlink = false;
                CanPreviewAvatarAnimation = false;
                CustomAvatarSummary = string.Empty;
                UpdateAvatarPreviewLabels();
                CharacterTtsEngine = TtsEngineKinds.Edge;
                IsExternalTtsExpanded = false;
                CharacterTtsBaseUrl = string.Empty;
                CharacterTtsModel = string.Empty;
                CharacterTtsVoice = string.Empty;
                CharacterTtsRefAudioPath = string.Empty;
                CharacterTtsPromptText = string.Empty;
                CharacterTtsPromptLang = "zh";
                CharacterTtsTextLang = "auto";
                CharacterTtsSpeedText = "1.0";
                CharacterTtsApiKey = string.Empty;
                var builtInProsody = GetVoiceProsodyOverride(character.Id);
                CharacterEdgePitchHz = builtInProsody.PitchHz;
                CharacterEdgeRatePct = builtInProsody.RatePct;
                return;
            }

            CustomCharacterName = character.DisplayName;
            CustomCharacterDescription = character.Description;
            CustomCharacterAccentKey = CustomCharacterStore.NormalizeAccentKey(character.AccentKey);

            var avatar = character.Avatar ?? new CharacterAvatarConfig();
            CustomAvatarPixelate = avatar.Pixelate;
            RefreshCustomAvatarPreviewPaths(character);

            var tts = character.TtsConfig ?? new CharacterTtsConfig
            {
                ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(character.Id)
            };
            CharacterTtsEngine = TtsEngineKinds.Normalize(tts.Engine);
            IsExternalTtsExpanded = TtsEngineKinds.IsExternal(CharacterTtsEngine);
            CharacterTtsBaseUrl = tts.BaseUrl;
            CharacterTtsModel = tts.Model;
            CharacterTtsVoice = tts.Voice;
            CharacterTtsRefAudioPath = tts.RefAudioPath;
            CharacterTtsPromptText = tts.PromptText;
            CharacterTtsPromptLang = string.IsNullOrWhiteSpace(tts.PromptLang) ? "zh" : tts.PromptLang;
            CharacterTtsTextLang = string.IsNullOrWhiteSpace(tts.TextLang) ? "auto" : tts.TextLang;
            CharacterTtsSpeedText = Math.Clamp(tts.Speed <= 0 ? 1.0 : tts.Speed, 0.5, 2.0)
                .ToString("0.##", CultureInfo.InvariantCulture);
            CharacterEdgePitchHz = CharacterTtsConfig.ClampEdgePitch(tts.EdgePitchHz);
            CharacterEdgeRatePct = CharacterTtsConfig.ClampEdgeRate(tts.EdgeRatePct);
            CharacterTtsApiKey = string.Empty;

            var slot = string.IsNullOrWhiteSpace(tts.ApiKeySlot)
                ? CustomCharacterStore.GetTtsApiKeySlot(character.Id)
                : tts.ApiKeySlot;
            _ = LoadCustomTtsApiKeyAsync(character.Id, slot, loadEpoch);
        }
        finally
        {
            _isLoadingCustomDraft = false;
            // 自定义主播的已有密钥正在异步回填：暂缓"复用 AI 密钥"检测，待回填完成后再判定，防止按钮短暂闪烁
            UpdateExternalTtsContextState(deferKeyCheck: character.IsCustom);
            UpdateEdgeProsodyLabels();
        }
    }

    private async Task LoadCustomTtsApiKeyAsync(string characterId, string slot, int epoch)
    {
        string? key = null;
        try
        {
            key = await _secureStorage.GetApiKeyAsync(slot);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not read TTS API key for custom character {Id}", characterId);
        }

        if (Volatile.Read(ref _disposed) != 0)
            return;

        RunOnUiThread(() =>
        {
            if (_customApiKeyLoadEpoch != epoch ||
                SelectedCharacter == null ||
                !string.Equals(SelectedCharacter.Id, characterId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _isLoadingCustomDraft = true;
            try
            {
                CharacterTtsApiKey = key?.Trim() ?? string.Empty;
                _customTtsApiKeyDirty = false;
            }
            finally
            {
                _isLoadingCustomDraft = false;
            }
            UpdateExternalTtsContextState();
        });
    }

    private void RefreshCustomAvatarPreviewPaths(CharacterProfile character)
    {
        var avatar = character.Avatar;
        CustomAvatarIdlePath = _customCharacterStore.ResolveAssetPath(character.Id, avatar?.IdleImageFile);
        CustomAvatarSpeakingPath = _customCharacterStore.ResolveAssetPath(character.Id, avatar?.SpeakingImageFile);
        CustomAvatarBlinkPath = _customCharacterStore.ResolveAssetPath(character.Id, avatar?.BlinkImageFile);
        HasCustomAvatarIdle = !string.IsNullOrWhiteSpace(CustomAvatarIdlePath);
        HasCustomAvatarSpeaking = !string.IsNullOrWhiteSpace(CustomAvatarSpeakingPath);
        HasCustomAvatarBlink = !string.IsNullOrWhiteSpace(CustomAvatarBlinkPath);
        CanPreviewAvatarAnimation = !HasCustomAvatarIdle || HasCustomAvatarSpeaking || HasCustomAvatarBlink;
        if (!CanPreviewAvatarAnimation && IsPreviewingAvatarAnimation)
            StopAvatarPreview();
        else
            UpdateAvatarPreviewLabels();
        RefreshCustomAvatarSummary();
    }

    private void RefreshCustomAvatarSummary()
    {
        if (!IsEditingCustomCharacter)
        {
            CustomAvatarSummary = string.Empty;
            return;
        }

        if (!HasCustomAvatarIdle)
        {
            CustomAvatarSummary = AppLanguage.T(
                "使用默认头像",
                "Default avatar");
            return;
        }

        var style = CustomAvatarPixelate
            ? AppLanguage.T("复古像素风", "Retro pixel style")
            : AppLanguage.T("写实原图", "Original image");
        var extras = new List<string>();
        if (HasCustomAvatarSpeaking)
            extras.Add(AppLanguage.T("张嘴帧", "speaking"));
        if (HasCustomAvatarBlink)
            extras.Add(AppLanguage.T("眨眼帧", "blink"));

        CustomAvatarSummary = extras.Count > 0
            ? $"{style} · +{string.Join(" / ", extras)}"
            : style;
    }

    public void CreateCustomCharacter()
    {
        if (Characters.Count(c => c.IsCustom) >= CustomCharacterStore.MaxCustomCharacters)
        {
            SetCharacterCardStatus(() => AppLanguage.T(
                $"自定义主播数量已达上限（{CustomCharacterStore.MaxCustomCharacters} 位）。",
                $"Maximum custom host limit reached ({CustomCharacterStore.MaxCustomCharacters})."));
            return;
        }

        var nextIndex = Characters.Count(c => c.IsCustom) + 1;
        var id = CustomCharacterStore.CreateNewCustomId();
        var accentPalette = new[] { "haru", "hiyori", "mark", "natori", "ren", "mao" };
        var accent = accentPalette[(nextIndex - 1) % accentPalette.Length];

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
            AccentKey = accent,
            Avatar = new CharacterAvatarConfig { Pixelate = false },
            TtsConfig = new CharacterTtsConfig
            {
                Engine = TtsEngineKinds.Edge,
                ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(id)
            }
        };

        Characters.Add(profile);
        PersistCustomCharacters();
        SelectedCharacter = profile;
        SetCharacterCardStatus(() => AppLanguage.T(
            "已新建自定义主播，请补充名称、头像与人设后点击「保存」。",
            "Created a custom host. Edit its name, avatar, and persona, then click Save."));
    }

    private async Task DeleteCustomCharacterAsync()
    {
        var target = SelectedCharacter;
        if (target == null || !target.IsCustom)
            return;

        var removedId = target.Id;
        var keySlot = string.IsNullOrWhiteSpace(target.TtsConfig?.ApiKeySlot)
            ? CustomCharacterStore.GetTtsApiKeySlot(removedId)
            : target.TtsConfig!.ApiKeySlot;

        Characters.Remove(target);
        _overrides.Remove(removedId);
        _customCharacterStore.DeleteCharacterAssets(removedId);
        try { _secureStorage.DeleteApiKey(keySlot); } catch { }

        PersistCustomCharacters();

        var wasActive = string.Equals(SelectedCharacterId, removedId, StringComparison.OrdinalIgnoreCase);
        if (wasActive)
            SelectedCharacterId = Characters[0].Id;

        SelectedCharacter = Characters.FirstOrDefault(c =>
            string.Equals(c.Id, SelectedCharacterId, StringComparison.OrdinalIgnoreCase)) ?? Characters[0];

        if (wasActive)
        {
            CharacterSettingsChanged?.Invoke();
            RequestUiStateSave();
        }

        SetCharacterCardStatus(() => AppLanguage.T("已删除该自定义主播。", "Custom host deleted."));
        await Task.CompletedTask;
    }

    public bool ApplyCustomAvatarImage(string slot, string sourceFilePath)
    {
        var target = SelectedCharacter;
        if (target == null || !target.IsCustom)
            return false;

        try
        {
            var fileName = _customCharacterStore.ImportAvatarImage(target.Id, slot, sourceFilePath);
            target.Avatar ??= new CharacterAvatarConfig();
            target.Avatar.Pixelate = CustomAvatarPixelate;

            switch (slot.Trim().ToLowerInvariant())
            {
                case "speaking":
                    target.Avatar.SpeakingImageFile = fileName;
                    break;
                case "blink":
                    target.Avatar.BlinkImageFile = fileName;
                    break;
                default:
                    target.Avatar.IdleImageFile = fileName;
                    break;
            }

            PersistCustomCharacters();
            RefreshCustomAvatarPreviewPaths(target);
            SetCharacterCardStatus(() => AppLanguage.T("已更新头像图片。", "Avatar image updated."));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to import custom avatar image");
            SetCharacterCardStatus(() => AppLanguage.T(
                $"头像导入失败：{ex.Message}",
                $"Failed to import avatar: {ex.Message}"));
            return false;
        }
    }

    public void ClearCustomAvatarSlot(string slot)
    {
        var target = SelectedCharacter;
        if (target == null || !target.IsCustom || target.Avatar == null)
            return;

        switch (slot.Trim().ToLowerInvariant())
        {
            case "speaking":
                target.Avatar.SpeakingImageFile = string.Empty;
                break;
            case "blink":
                target.Avatar.BlinkImageFile = string.Empty;
                break;
            default:
                target.Avatar.IdleImageFile = string.Empty;
                target.Avatar.SpeakingImageFile = string.Empty;
                target.Avatar.BlinkImageFile = string.Empty;
                break;
        }

        PersistCustomCharacters();
        RefreshCustomAvatarPreviewPaths(target);
        SetCharacterCardStatus(() => AppLanguage.T("已清除头像图片。", "Avatar image cleared."));
    }

    public static string GetAvatarFrameGenerationPrompt(string slot)
    {
        var isBlink = string.Equals(slot?.Trim(), "blink", StringComparison.OrdinalIgnoreCase);
        if (isBlink)
        {
            return AppLanguage.T(
                "请基于我上传的原图生成一张“眨眼闭眼帧”头像差分图。严格要求：完全保持原图的构图、画面比例、头身位置、发型、嘴巴表情、光影、画风和背景像素不变，绝不移动头部或改变视角；仅将角色的双眼改为自然轻闭的眨眼状态，输出与原图完全对齐的 1:1 图片。",
                "Edit the uploaded portrait to create a \"blinking (eyes closed)\" animation frame. Strict requirements: keep the exact composition, framing, head pose, hair, mouth expression, lighting, art style, and background pixel-aligned with the original image without shifting or cropping; only change the eyes to a natural gently closed blink. Output a 1:1 image strictly aligned with the input.");
        }

        return AppLanguage.T(
            "请基于我上传的原图生成一张“说话张嘴帧”头像差分图。严格要求：完全保持原图的构图、画面比例、头身位置、发型、眼睛状态、光影、画风和背景像素不变，绝不移动头部或改变视角；仅将角色的嘴巴改为自然微张正在说话的样子，输出与原图完全对齐的 1:1 图片。",
            "Edit the uploaded portrait to create a \"speaking (mouth open)\" animation frame. Strict requirements: keep the exact composition, framing, head pose, hair, eyes, lighting, art style, and background pixel-aligned with the original image without shifting or cropping; only change the mouth to a natural slightly open talking expression. Output a 1:1 image strictly aligned with the input.");
    }

    public void NotifyAvatarPromptCopied(string slot)
    {
        var isBlink = string.Equals(slot?.Trim(), "blink", StringComparison.OrdinalIgnoreCase);
        SetAvatarPromptCopyStatus(isBlink
            ? () => AppLanguage.T(
                "已复制眨眼帧提示词，配合原图发给 AI 改图工具即可生成。",
                "Copied blink frame prompt. Attach your idle image in an AI image editor to generate it.")
            : () => AppLanguage.T(
                "已复制张嘴帧提示词，配合原图发给 AI 改图工具即可生成。",
                "Copied speaking frame prompt. Attach your idle image in an AI image editor to generate it."));
    }

    public void ClearAvatarPromptCopyStatus() => SetAvatarPromptCopyStatus(null);

    private void SetAvatarPromptCopyStatus(Func<string>? factory)
    {
        _avatarPromptCopyStatusFactory = factory;
        AvatarPromptCopyStatus = factory == null ? string.Empty : factory();
        HasAvatarPromptCopyStatus = !string.IsNullOrEmpty(AvatarPromptCopyStatus);
    }

    public void ToggleAvatarPreview()
    {
        if (IsPreviewingAvatarAnimation)
            StopAvatarPreview();
        else
            StartAvatarPreview();
    }

    public void StartAvatarPreview()
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsEditingCustomCharacter || !CanPreviewAvatarAnimation)
            return;

        StopAvatarPreviewTimer();
        var epoch = unchecked(++_avatarPreviewEpoch);
        _avatarPreviewStepIndex = HasCustomAvatarIdle && !HasCustomAvatarSpeaking && HasCustomAvatarBlink
            ? AvatarPreviewFirstBlinkStepIndex
            : 0;
        IsPreviewingAvatarAnimation = true;
        ApplyAvatarPreviewStep(_avatarPreviewStepIndex);

        // 仅在 Avalonia UI 环境启动 DispatcherTimer：天然运行于 UI 线程且避免无界面单元测试下的后台线程竞态
        if (Avalonia.Application.Current != null)
        {
            var timer = new Avalonia.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(220)
            };
            timer.Tick += (_, _) =>
            {
                if (_avatarPreviewEpoch != epoch)
                    return;
                AdvanceAvatarPreviewStep();
            };
            _avatarPreviewTimer = timer;
            timer.Start();
        }
    }

    public void StopAvatarPreview()
    {
        unchecked { _avatarPreviewEpoch++; }
        StopAvatarPreviewTimer();
        _avatarPreviewStepIndex = 0;
        IsPreviewingAvatarAnimation = false;
        PreviewAvatarMouthLevel = 0;
        PreviewAvatarIsBlinking = false;
        PreviewAvatarIsSpeaking = false;
        UpdateAvatarPreviewLabels();
    }

    private void StopAvatarPreviewTimer()
    {
        if (_avatarPreviewTimer != null)
        {
            _avatarPreviewTimer.Stop();
            _avatarPreviewTimer = null;
        }
    }

    internal void AdvanceAvatarPreviewStep()
    {
        if (!IsPreviewingAvatarAnimation || Volatile.Read(ref _disposed) != 0)
            return;

        _avatarPreviewStepIndex = (_avatarPreviewStepIndex + 1) % AvatarPreviewSequence.Length;
        ApplyAvatarPreviewStep(_avatarPreviewStepIndex);
    }

    private void ApplyAvatarPreviewStep(int index)
    {
        var (mouth, blink, speaking) = AvatarPreviewSequence[index % AvatarPreviewSequence.Length];
        PreviewAvatarMouthLevel = mouth;
        PreviewAvatarIsBlinking = blink;
        PreviewAvatarIsSpeaking = speaking;
        UpdateAvatarPreviewLabels();
    }

    private void UpdateAvatarPreviewLabels()
    {
        AvatarPreviewButtonText = IsPreviewingAvatarAnimation
            ? AppLanguage.T("停止", "Stop")
            : AppLanguage.T("试看", "Test");

        AvatarPreviewTooltip = CanPreviewAvatarAnimation
            ? AppLanguage.T(
                "轮播待机、张嘴与眨眼帧，检查对齐与切帧效果",
                "Cycle idle, speaking, and blink frames to check alignment")
            : AppLanguage.T(
                "请先在下方上传张嘴帧或眨眼帧，即可在此试看切帧效果",
                "Upload a speaking or blink frame below to preview frame switching");

        if (!IsPreviewingAvatarAnimation)
        {
            AvatarPreviewStateLabel = string.Empty;
            return;
        }

        if (HasCustomAvatarIdle)
        {
            if (PreviewAvatarMouthLevel >= 1 && HasCustomAvatarSpeaking)
                AvatarPreviewStateLabel = AppLanguage.T("张嘴", "Talk");
            else if (PreviewAvatarIsBlinking && HasCustomAvatarBlink)
                AvatarPreviewStateLabel = AppLanguage.T("眨眼", "Blink");
            else
                AvatarPreviewStateLabel = AppLanguage.T("待机", "Idle");
            return;
        }

        AvatarPreviewStateLabel = PreviewAvatarMouthLevel >= 1
            ? AppLanguage.T("张嘴", "Talk")
            : AppLanguage.T("待机", "Idle");
    }

    public bool ImportCharacterCard(string archiveFilePath)
    {
        if (Characters.Count(c => c.IsCustom) >= CustomCharacterStore.MaxCustomCharacters)
        {
            SetCharacterCardStatus(() => AppLanguage.T(
                $"自定义主播数量已达上限（{CustomCharacterStore.MaxCustomCharacters} 位）。",
                $"Maximum custom host limit reached ({CustomCharacterStore.MaxCustomCharacters})."));
            return false;
        }

        try
        {
            var result = _cardArchiveService.ImportCard(archiveFilePath);
            Characters.Add(result.Profile);
            PersistCustomCharacters();
            SelectedCharacter = result.Profile;

            if (result.NeedsLocalRefAudio)
            {
                SetCharacterCardStatus(() => AppLanguage.T(
                    $"已导入「{result.Profile.DisplayName}」。该角色使用 GPT-SoVITS，请补充本机参考音频路径后保存。",
                    $"Imported \"{result.Profile.DisplayName}\". Please set your local GPT-SoVITS reference audio path and save."));
            }
            else if (result.NeedsApiKey)
            {
                SetCharacterCardStatus(() => AppLanguage.T(
                    $"已导入「{result.Profile.DisplayName}」。如需使用外部语音，请补充对应 API Key 后保存。",
                    $"Imported \"{result.Profile.DisplayName}\". Please add your TTS API key if required, then save."));
            }
            else
            {
                SetCharacterCardStatus(() => AppLanguage.T(
                    $"已导入角色卡「{result.Profile.DisplayName}」，点击「保存」即可启用。",
                    $"Imported character card \"{result.Profile.DisplayName}\". Click Save to activate."));
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to import character card from {Path}", archiveFilePath);
            SetCharacterCardStatus(() => AppLanguage.T(
                $"角色卡导入失败：{ex.Message}",
                $"Import failed: {ex.Message}"));
            return false;
        }
    }

    public bool ExportCharacterCard(string destinationFilePath)
    {
        var target = SelectedCharacter;
        if (target == null)
            return false;

        try
        {
            var snapshot = target.Clone();
            if (target.IsCustom)
                ApplyDraftToProfile(snapshot);
            else
            {
                snapshot.VoiceId = CharacterVoice?.Id ?? snapshot.VoiceId;
                snapshot.PersonalityPrompt = CharacterPersonality;
                snapshot.TtsConfig = new CharacterTtsConfig
                {
                    Engine = TtsEngineKinds.Edge,
                    EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(CharacterEdgePitchHz),
                    EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(CharacterEdgeRatePct)
                };
            }

            _cardArchiveService.ExportCard(snapshot, destinationFilePath);
            SetCharacterCardStatus(() => AppLanguage.T(
                $"已导出角色卡「{snapshot.DisplayName}」。",
                $"Exported character card \"{snapshot.DisplayName}\"."));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to export character card to {Path}", destinationFilePath);
            SetCharacterCardStatus(() => AppLanguage.T(
                $"角色卡导出失败：{ex.Message}",
                $"Export failed: {ex.Message}"));
            return false;
        }
    }

    private async Task CommitCustomCharacterDraftAsync(CharacterProfile target)
    {
        if (!target.IsCustom)
            return;

        ApplyDraftToProfile(target);

        var slot = string.IsNullOrWhiteSpace(target.TtsConfig?.ApiKeySlot)
            ? CustomCharacterStore.GetTtsApiKeySlot(target.Id)
            : target.TtsConfig!.ApiKeySlot;

        if (_customTtsApiKeyDirty)
        {
            var trimmedKey = CharacterTtsApiKey?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmedKey))
                _secureStorage.DeleteApiKey(slot);
            else
                await _secureStorage.SaveApiKeyAsync(slot, trimmedKey);
            _customTtsApiKeyDirty = false;
        }

        PersistCustomCharacters();
    }

    private void ApplyDraftToProfile(CharacterProfile target)
    {
        var trimmedName = CustomCharacterName?.Trim() ?? string.Empty;
        target.DisplayName = string.IsNullOrEmpty(trimmedName)
            ? target.DisplayName
            : (trimmedName.Length <= CustomCharacterStore.MaxDisplayNameLength
                ? trimmedName
                : trimmedName[..CustomCharacterStore.MaxDisplayNameLength]);

        var trimmedDesc = CustomCharacterDescription?.Trim() ?? string.Empty;
        target.Description = trimmedDesc.Length <= CustomCharacterStore.MaxDescriptionLength
            ? trimmedDesc
            : trimmedDesc[..CustomCharacterStore.MaxDescriptionLength];

        target.AccentKey = CustomCharacterStore.NormalizeAccentKey(CustomCharacterAccentKey);
        target.VoiceId = CharacterVoice?.Id ?? (string.IsNullOrWhiteSpace(target.VoiceId) ? "female-shaonv" : target.VoiceId);
        target.PersonalityPrompt = CharacterPersonality ?? string.Empty;

        target.Avatar ??= new CharacterAvatarConfig();
        target.Avatar.Pixelate = CustomAvatarPixelate;

        var speed = ParseTtsSpeed(CharacterTtsSpeedText);
        CharacterTtsSpeedText = speed.ToString("0.##", CultureInfo.InvariantCulture);

        target.TtsConfig = new CharacterTtsConfig
        {
            Engine = TtsEngineKinds.Normalize(CharacterTtsEngine),
            BaseUrl = CharacterTtsBaseUrl?.Trim() ?? string.Empty,
            Model = CharacterTtsModel?.Trim() ?? string.Empty,
            Voice = CharacterTtsVoice?.Trim() ?? string.Empty,
            RefAudioPath = CharacterTtsRefAudioPath?.Trim() ?? string.Empty,
            PromptText = CharacterTtsPromptText?.Trim() ?? string.Empty,
            PromptLang = string.IsNullOrWhiteSpace(CharacterTtsPromptLang) ? "zh" : CharacterTtsPromptLang.Trim(),
            TextLang = string.IsNullOrWhiteSpace(CharacterTtsTextLang) ? "auto" : CharacterTtsTextLang.Trim(),
            Speed = speed,
            EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(CharacterEdgePitchHz),
            EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(CharacterEdgeRatePct),
            ApiKeySlot = string.IsNullOrWhiteSpace(target.TtsConfig?.ApiKeySlot)
                ? CustomCharacterStore.GetTtsApiKeySlot(target.Id)
                : target.TtsConfig!.ApiKeySlot
        };
    }

    private TtsSynthesisRequest BuildDraftPreviewRequest(CharacterProfile character, VoiceOption edgeVoice)
    {
        var draftConfig = new CharacterTtsConfig
        {
            Engine = TtsEngineKinds.Normalize(CharacterTtsEngine),
            BaseUrl = CharacterTtsBaseUrl?.Trim() ?? string.Empty,
            Model = CharacterTtsModel?.Trim() ?? string.Empty,
            Voice = CharacterTtsVoice?.Trim() ?? string.Empty,
            RefAudioPath = CharacterTtsRefAudioPath?.Trim() ?? string.Empty,
            PromptText = CharacterTtsPromptText?.Trim() ?? string.Empty,
            PromptLang = string.IsNullOrWhiteSpace(CharacterTtsPromptLang) ? "zh" : CharacterTtsPromptLang.Trim(),
            TextLang = string.IsNullOrWhiteSpace(CharacterTtsTextLang) ? "auto" : CharacterTtsTextLang.Trim(),
            Speed = ParseTtsSpeed(CharacterTtsSpeedText),
            EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(CharacterEdgePitchHz),
            EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(CharacterEdgeRatePct),
            ApiKeySlot = string.IsNullOrWhiteSpace(character.TtsConfig?.ApiKeySlot)
                ? CustomCharacterStore.GetTtsApiKeySlot(character.Id)
                : character.TtsConfig!.ApiKeySlot
        };

        var name = string.IsNullOrWhiteSpace(CustomCharacterName) ? character.DisplayName : CustomCharacterName.Trim();
        var sampleText = AppLanguage.T(
            $"嗨，欢迎收听！我是{name}，现在的声音和节奏听起来还合你心意吗？",
            $"Hey there, welcome! I'm {name} — how does this voice sound for our radio show?");

        return new TtsSynthesisRequest
        {
            Text = sampleText,
            VoiceId = edgeVoice.Id,
            Emotion = "neutral",
            IsSleepMode = false,
            EdgePitchHz = draftConfig.EdgePitchHz,
            EdgeRatePct = draftConfig.EdgeRatePct,
            CustomTts = draftConfig,
            ApiKeyOverride = string.IsNullOrWhiteSpace(CharacterTtsApiKey) ? null : CharacterTtsApiKey.Trim(),
            UseApiKeyOverride = true,
            // 试听外部引擎时不静默回退，直接把真实连接/鉴权/参数错误反馈给用户
            AllowFallbackToEdge = false
        };
    }

    private void PersistCustomCharacters()
    {
        var customList = Characters.Where(c => c.IsCustom).ToList();
        _customCharacterStore.SaveAll(customList);
        _customCharacterStore.SyncVisualRegistry(customList);
    }

    private static double ParseTtsSpeed(string? text)
    {
        if (double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) &&
            double.IsFinite(speed))
        {
            return Math.Clamp(speed, 0.5, 2.0);
        }
        return 1.0;
    }

    private string NormalizeCharacterIdForInstance(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var matched = Characters.FirstOrDefault(c =>
                string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched != null)
                return matched.Id;
        }
        return NormalizeCharacterId(id);
    }

    private void DisposeCustomCharacters()
    {
        StopAvatarPreview();
        _avatarPreviewTabSub?.Dispose();
        _avatarPreviewTabSub = null;
        _ttsEngineSub?.Dispose();
        _ttsEngineSub = null;
        _ttsBaseUrlSub?.Dispose();
        _ttsBaseUrlSub = null;
        _ttsFallbackSub?.Dispose();
        _ttsFallbackSub = null;
        _ttsApiKeySub?.Dispose();
        _ttsApiKeySub = null;
        _edgeProsodySub?.Dispose();
        _edgeProsodySub = null;
        _avatarPixelateSub?.Dispose();
        _avatarPixelateSub = null;
    }
}
