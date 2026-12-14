using System.Globalization;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页的主播卡片（选主播、给内置主播换音色与语速音调、调频音效）和自定义主播编辑器。
/// 编辑器改的是一份副本，点保存才写回去：这期间正在上岗的那位不受影响。
/// </summary>
public sealed partial class SettingsTabView
{
    private const int PitchStepHz = 1;
    private const int RateStepPct = 5;

    private static readonly string[] AvatarSlots = ["idle", "speaking", "blink"];

    private static readonly (string Key, string Zh, string En)[] AccentOptions =
    [
        ("haru", "晨光金", "Morning Gold"),
        ("hiyori", "夜幕紫", "Midnight Violet"),
        ("mao", "蓝灰钢", "Steel Blue"),
        ("mark", "青碧绿", "Teal Cyan"),
        ("natori", "玫瑰粉", "Rose Pink"),
        ("ren", "炽烈红", "Ember Red")
    ];

    private static readonly (string Key, string Zh, string En)[] EngineOptions =
    [
        (TtsEngineKinds.Edge, "内置音色", "Built-in voice"),
        (TtsEngineKinds.OpenAiCompatible, "OpenAI 兼容", "OpenAI-compatible"),
        (TtsEngineKinds.GptSovits, "GPT-SoVITS", "GPT-SoVITS"),
        (TtsEngineKinds.FishAudio, "Fish Audio", "Fish Audio")
    ];

    private static readonly double[] SpeedOptions = [0.8, 1.0, 1.2, 1.5, 2.0];

    // —— 主播卡片 ——
    private readonly Border _characterCard;
    private readonly WrapPanel _hostChipWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
    private readonly StackPanel _builtInVoicePanel = new() { Spacing = 8 };
    private readonly WrapPanel _hostVoiceWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
    private readonly TextBlock _hostStatusText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private string? _hostSectionSignature;
    private TextBlock _customHostNote = null!;
    private TextBlock _hostPitchValue = null!, _hostRateValue = null!;
    private Button _hostResetBtn = null!, _hostPreviewBtn = null!, _newHostBtn = null!, _importCardBtn = null!;
    private Button _soundFxBtn = null!, _ttsFallbackBtn = null!;

    // —— 自定义主播编辑器 ——
    private readonly Border _characterEditorCard;
    private readonly DjAvatarView _charPreviewAvatar = new() { Width = 72, Height = 72, CornerRadius = new CornerRadius(10) };
    private readonly TextBox _charNameBox = new();
    private readonly TextBox _charDescBox = new();
    private readonly TextBox _charPersonaBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 96 };
    private readonly WrapPanel _charAccentWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
    private readonly WrapPanel _charEngineWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
    private readonly StackPanel _charEdgeFields = new() { Spacing = 8 };
    private readonly WrapPanel _charVoiceWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
    private readonly StackPanel _charExternalFields = new() { Spacing = 8 };
    private readonly TextBlock _engineNote = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _charBaseUrlBox = new();
    private readonly TextBox _charModelBox = new();
    private readonly TextBox _charVoiceBox = new();
    private readonly TextBox _charRefAudioBox = new();
    private readonly TextBox _charRefTextBox = new();
    private readonly WrapPanel _charSpeedWrap = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
    private readonly TextBox _charKeyBox = new() { PasswordChar = '•' };
    private readonly TextBlock _charKeyStatusText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _charStatusText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private string? _editorSignature;
    private TextBlock _charSpeedCaption = null!;
    private TextBlock _charPitchValue = null!, _charRateValue = null!;
    private Button _charPixelateBtn = null!, _charIdleBtn = null!, _charSpeakingBtn = null!, _charBlinkBtn = null!,
        _charClearAvatarBtn = null!, _charSaveBtn = null!, _charPreviewBtn = null!, _charCollapseBtn = null!,
        _charExportBtn = null!, _charDeleteBtn = null!;

    /// <summary>编辑器里的草稿。null 表示编辑器收着。</summary>
    private CharacterProfile? _draft;
    private bool _deleteConfirmed;
    // 用户收起过编辑器的那一位：正在上岗的仍是它时不再自动展开
    private string? _collapsedEditorId;
    // 编辑器里点了试听：这一段语音播出时预览头像跟着开口，不论这位主播是否正在上岗
    private bool _editorPreviewPlaying;

    private (Border Card, Border EditorCard) BuildCharacterCards()
    {
        // —— 主播卡片 ——
        var hostPitchRow = MakeStepRow("音调", "Pitch",
            () => _ = StepHostProsodyAsync(-PitchStepHz, 0), () => _ = StepHostProsodyAsync(PitchStepHz, 0),
            out _, out _, out _hostPitchValue);
        var hostRateRow = MakeStepRow("语速", "Speech rate",
            () => _ = StepHostProsodyAsync(0, -RateStepPct), () => _ = StepHostProsodyAsync(0, RateStepPct),
            out _, out _, out _hostRateValue);
        _hostResetBtn = MakeButton(() => AppLanguage.T("恢复默认", "Reset to default"), () => _ = ResetHostProsodyAsync());
        _hostPreviewBtn = MakeButton(() => AppLanguage.T("▶ 试听", "▶ Preview"), () => _ = PreviewHostVoiceAsync());
        _builtInVoicePanel.Children.AddRange(
        [
            MakeNote(() => AppLanguage.T(
                "音色（中文与英文界面各有自己的音色）",
                "Voice (Chinese and English interfaces each have their own voices)")),
            _hostVoiceWrap,
            hostPitchRow,
            hostRateRow,
            new WrapPanel
            {
                Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6, Children = { _hostResetBtn, _hostPreviewBtn }
            }
        ]);

        _customHostNote = MakeNote(() => AppLanguage.T(
            "当前是自定义主播，它的音色与语音引擎在下面的编辑器里改。",
            "The current host is a custom one. Change its voice and speech engine in the editor below."));
        _soundFxBtn = MakeButton(() => string.Empty, () =>
        {
            if (_host is { } host)
                _ = host.SetRadioSoundFxEnabledAsync(!host.SettingsStore.Current.RadioSoundFxEnabled);
        });
        _ttsFallbackBtn = MakeButton(() => string.Empty, () =>
        {
            if (_host is { } host)
                _ = host.SetExternalTtsFallbackAsync(!host.SettingsStore.Current.ExternalTtsFallbackToEdge);
        });
        _newHostBtn = MakeButton(() => AppLanguage.T("＋ 新建自定义主播", "＋ New custom host"), () => _ = CreateCustomHostAsync());
        _importCardBtn = MakeButton(() => AppLanguage.T("导入角色卡", "Import character card"), () => _ = ImportCharacterCardAsync());

        var card = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("主播与音色", "Host and voice")),
                _hostChipWrap,
                _customHostNote,
                _builtInVoicePanel,
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6, Children = { _soundFxBtn, _ttsFallbackBtn }
                },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6, Children = { _newHostBtn, _importCardBtn }
                },
                _hostStatusText
            }
        });

        // —— 自定义主播编辑器 ——
        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, Children = { _charPreviewAvatar, _charNameBox }
        };
        Grid.SetColumn(_charNameBox, 1);
        _charNameBox.VerticalAlignment = VerticalAlignment.Center;

        _charSpeedCaption = MakeNote(() => AppLanguage.T("语速", "Speed"));
        var charPitchRow = MakeStepRow("音调", "Pitch",
            () => StepDraftProsody(-PitchStepHz, 0), () => StepDraftProsody(PitchStepHz, 0), out _, out _, out _charPitchValue);
        var charRateRow = MakeStepRow("语速", "Speech rate",
            () => StepDraftProsody(0, -RateStepPct), () => StepDraftProsody(0, RateStepPct), out _, out _, out _charRateValue);
        _charEdgeFields.Children.AddRange(
        [
            MakeNote(() => AppLanguage.T("音色", "Voice")), _charVoiceWrap, charPitchRow, charRateRow
        ]);
        _charExternalFields.Children.AddRange(
        [
            _engineNote, _charBaseUrlBox, _charModelBox, _charVoiceBox, _charRefAudioBox, _charRefTextBox,
            _charSpeedCaption, _charSpeedWrap, _charKeyBox, _charKeyStatusText
        ]);

        _charPixelateBtn = MakeButton(() => string.Empty, ToggleDraftPixelate);
        _charIdleBtn = MakeButton(() => AppLanguage.T("选待机头像", "Pick idle avatar"), () => _ = PickAvatarFrameAsync("idle"));
        _charSpeakingBtn = MakeButton(() => AppLanguage.T("选说话帧", "Pick speaking frame"), () => _ = PickAvatarFrameAsync("speaking"));
        _charBlinkBtn = MakeButton(() => AppLanguage.T("选眨眼帧", "Pick blink frame"), () => _ = PickAvatarFrameAsync("blink"));
        _charClearAvatarBtn = MakeButton(() => AppLanguage.T("清除头像", "Remove avatar"), ClearDraftAvatar);
        _charSaveBtn = MakeButton(() => AppLanguage.T("保存", "Save"), () => _ = SaveDraftAsync());
        _charPreviewBtn = MakeButton(() => AppLanguage.T("▶ 试听", "▶ Preview"), () => _ = PreviewDraftAsync());
        _charCollapseBtn = MakeButton(() => AppLanguage.T("收起", "Close"), () =>
        {
            // 没保存的改动丢掉，草稿里换上的头像帧也一起
            if (_draft is { } dropped)
            {
                _collapsedEditorId = dropped.Id;
                _host?.DiscardAvatarDraft(dropped);
            }
            _draft = null;
            Refresh();
        });
        _charExportBtn = MakeButton(() => AppLanguage.T("导出角色卡", "Export character card"), ExportDraft);
        _charDeleteBtn = MakeButton(() => string.Empty, () => _ = DeleteDraftAsync());

        var editorCard = WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("自定义主播", "Custom host")),
                headerRow,
                _charDescBox,
                _charPersonaBox,
                MakeNote(() => AppLanguage.T("识别色", "Accent color")),
                _charAccentWrap,
                MakeNote(() => AppLanguage.T("语音引擎", "Speech engine")),
                _charEngineWrap,
                _charEdgeFields,
                _charExternalFields,
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6,
                    Children = { _charPixelateBtn, _charIdleBtn, _charSpeakingBtn, _charBlinkBtn, _charClearAvatarBtn }
                },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6,
                    Children = { _charSaveBtn, _charPreviewBtn, _charCollapseBtn }
                },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6,
                    Children = { _charExportBtn, _charDeleteBtn }
                },
                _charStatusText
            }
        });
        editorCard.IsVisible = false;
        return (card, editorCard);
    }

    // 一行「名称 − 数值 ＋」
    private Grid MakeStepRow(string zhLabel, string enLabel, Action onDown, Action onUp, out Button down, out Button up, out TextBlock value)
    {
        var label = MakeNote(() => AppLanguage.T(zhLabel, enLabel));
        label.VerticalAlignment = VerticalAlignment.Center;
        down = MakeStepButton("−", zhLabel, enLabel, onDown);
        up = MakeStepButton("＋", zhLabel, enLabel, onUp);
        value = new TextBlock
        {
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = 8,
            Children = { label, down, value, up }
        };
        Grid.SetColumn(down, 1);
        Grid.SetColumn(value, 2);
        Grid.SetColumn(up, 3);
        return row;
    }

    // 按钮上只有正负号，读屏要说出它调的是哪一项
    private Button MakeStepButton(string glyph, string zhName, string enName, Action onClick)
    {
        var button = MakeButton(() => glyph, onClick);
        button.Padding = new Thickness(10, 6);
        button.FontSize = 14;
        _labels.Register(() => AutomationProperties.SetName(button, AppLanguage.T(zhName, enName)));
        return button;
    }

    private static string FormatPitch(int pitchHz) => $"{pitchHz:+0;-0;0} Hz";

    private static string FormatRate(int ratePct) => $"{ratePct:+0;-0;0} %";

    private static string FormatSpeed(double speed) => speed.ToString("0.0#", CultureInfo.InvariantCulture) + "×";

    // 编辑器改的是副本：保存之前，正在上岗的那位不受影响
    private static CharacterProfile CloneProfile(CharacterProfile source) => new()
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

    private void ApplyCharacterTheme(AndroidThemePalette palette)
    {
        StyleSecondary(_hostResetBtn, palette);
        StylePrimary(_hostPreviewBtn, palette);
        StyleSecondary(_soundFxBtn, palette);
        StyleSecondary(_ttsFallbackBtn, palette);
        StyleSecondary(_newHostBtn, palette);
        StyleSecondary(_importCardBtn, palette);
        _hostStatusText.Foreground = palette.BrushAccent;
        _customHostNote.Foreground = palette.BrushTextSecondary;

        StyleSecondary(_charPixelateBtn, palette);
        StyleSecondary(_charIdleBtn, palette);
        StyleSecondary(_charSpeakingBtn, palette);
        StyleSecondary(_charBlinkBtn, palette);
        StyleSecondary(_charClearAvatarBtn, palette);
        StylePrimary(_charSaveBtn, palette);
        StyleSecondary(_charPreviewBtn, palette);
        StyleSecondary(_charCollapseBtn, palette);
        StyleSecondary(_charExportBtn, palette);
        StyleSecondary(_charDeleteBtn, palette);
        _charStatusText.Foreground = palette.BrushAccent;
        _charKeyStatusText.Foreground = palette.BrushTextSecondary;
        _engineNote.Foreground = palette.BrushTextSecondary;
        _hostPitchValue.Foreground = palette.BrushTextPrimary;
        _hostRateValue.Foreground = palette.BrushTextPrimary;
        _charPitchValue.Foreground = palette.BrushTextPrimary;
        _charRateValue.Foreground = palette.BrushTextPrimary;
    }

    private void ApplyCharacterLanguage()
    {
        _charNameBox.Watermark = AppLanguage.T("名称", "Name");
        _charDescBox.Watermark = AppLanguage.T("简介", "Short description");
        _charPersonaBox.Watermark = AppLanguage.T("人设：性格、说话口癖、喜欢聊什么", "Persona: character, catchphrases, favorite topics");
        _charKeyBox.Watermark = AppLanguage.T("语音服务的 API Key（加密存入 Android Keystore）", "Speech service API key (stored encrypted in Android Keystore)");
    }

    // 应用退到后台、或这一页不在前台时，编辑器里的预览头像不再动
    internal void SetForegroundActive(bool active) => _charPreviewAvatar.SetForegroundActive(active);

    // 芯片与数值只在它们依赖的东西变了时才重建：宿主的状态更新很勤，
    // 每次都重建会把手指底下正按着的那个按钮换掉。编辑器里的输入框永远不在这里动，免得冲掉没保存的改动
    private void RefreshCharacters(AndroidRadioHost host)
    {
        var characters = host.GetCharacters();
        var currentId = host.CurrentCharacterId;
        var current = characters.FirstOrDefault(character => string.Equals(character.Id, currentId, StringComparison.OrdinalIgnoreCase))
            ?? characters[0];

        // 正在用的是自定义主播时编辑器里就是它（用户收起过的除外）；还没打开过的话在这里打开
        if (current.IsCustom && _draft is null && !string.Equals(_collapsedEditorId, current.Id, StringComparison.OrdinalIgnoreCase))
            OpenEditor(CloneProfile(current));

        var (voiceId, pitch, rate) = host.GetEffectiveVoice(current.Id);
        var sectionSignature = string.Join('\u0001',
            string.Join('\u0002', characters.Select(character => character.DisplayName)),
            current.Id, voiceId, pitch.ToString(), rate.ToString(), AppLanguage.Current, _palette.Key, _palette.IsDark.ToString());
        if (sectionSignature != _hostSectionSignature)
        {
            _hostSectionSignature = sectionSignature;
            _customHostNote.IsVisible = current.IsCustom;
            _builtInVoicePanel.IsVisible = !current.IsCustom;
            _hostChipWrap.Children.Clear();
            foreach (var character in characters)
            {
                var captured = character;
                var isSelected = ReferenceEquals(captured, current);
                _hostChipWrap.Children.Add(MakeChip(
                    isSelected ? $"● {captured.DisplayName}" : captured.DisplayName, isSelected, () => SelectHost(captured)));
            }

            _hostVoiceWrap.Children.Clear();
            if (!current.IsCustom)
            {
                foreach (var voice in EdgeVoiceCatalog.ForLanguage(AppLanguage.Current))
                {
                    var capturedId = voice.Id;
                    _hostVoiceWrap.Children.Add(MakeChip(
                        voice.DisplayName,
                        string.Equals(capturedId, voiceId, StringComparison.OrdinalIgnoreCase),
                        () => { if (_host is { } h) _ = h.SetCharacterVoiceAsync(current.Id, capturedId); }));
                }
            }

            _hostPitchValue.Text = FormatPitch(pitch);
            _hostRateValue.Text = FormatRate(rate);
        }

        _soundFxBtn.Content = host.SettingsStore.Current.RadioSoundFxEnabled
            ? AppLanguage.T("调频音效：开", "Radio sound effects: on")
            : AppLanguage.T("调频音效：关", "Radio sound effects: off");
        _ttsFallbackBtn.Content = host.SettingsStore.Current.ExternalTtsFallbackToEdge
            ? AppLanguage.T("外部语音连不上时改用内置音色：开", "Fall back to the built-in voice when external speech fails: on")
            : AppLanguage.T("外部语音连不上时改用内置音色：关", "Fall back to the built-in voice when external speech fails: off");

        // 正在上岗的这位开口、或在编辑器里试听时，预览头像跟着开口
        if (!host.IsTtsSpeaking)
            _editorPreviewPlaying = false;
        _charPreviewAvatar.IsSpeaking = host.IsTtsSpeaking
            && (_editorPreviewPlaying || string.Equals(_draft?.Id, current.Id, StringComparison.OrdinalIgnoreCase));
        RefreshEditor();
    }

    // 点自定义主播的芯片：让它上岗，编辑器换成这一位。同一位不重开，免得冲掉没保存的改动
    private void SelectHost(CharacterProfile character)
    {
        if (_host is not { } host)
            return;
        if (character.IsCustom && !string.Equals(_draft?.Id, character.Id, StringComparison.OrdinalIgnoreCase))
            OpenEditor(CloneProfile(character));
        _ = host.SelectCharacterAsync(character.Id);
    }

    private async Task StepHostProsodyAsync(int pitchDelta, int rateDelta)
    {
        if (_host is not { } host)
            return;
        var (_, pitch, rate) = host.GetEffectiveVoice(host.CurrentCharacterId);
        await host.SetCharacterProsodyAsync(host.CurrentCharacterId, pitch + pitchDelta, rate + rateDelta);
    }

    private async Task ResetHostProsodyAsync()
    {
        if (_host is { } host)
            await host.SetCharacterProsodyAsync(host.CurrentCharacterId, null, null);
    }

    private async Task PreviewHostVoiceAsync()
    {
        if (_host is not { } host)
            return;
        var (voiceId, pitch, rate) = host.GetEffectiveVoice(host.CurrentCharacterId);
        _hostStatusText.Text = AppLanguage.T("正在合成试听…", "Synthesizing a preview…");
        var result = await host.PreviewVoiceAsync(voiceId, pitch, rate);
        if (ReferenceEquals(_host, host))
            _hostStatusText.Text = result.Played ? string.Empty : result.Failure;
    }

    private async Task CreateCustomHostAsync()
    {
        if (_host is not { } host)
            return;
        _newHostBtn.IsEnabled = false;
        try
        {
            var (profile, failure) = await host.CreateCustomCharacterAsync();
            if (!ReferenceEquals(_host, host))
                return;
            if (profile is null)
            {
                _hostStatusText.Text = failure;
                return;
            }

            _hostStatusText.Text = AppLanguage.T(
                "已新建。改好名称、人设与音色后点「保存」，再点上面的芯片让它上岗。",
                "Created. Edit the name, persona and voice, tap Save, then tap its chip above to make it the host.");
            OpenEditor(CloneProfile(profile));
            Refresh();
        }
        finally
        {
            if (ReferenceEquals(_host, host))
                _newHostBtn.IsEnabled = true;
        }
    }

    private async Task ImportCharacterCardAsync()
    {
        if (_host is not { } host)
            return;
        byte[]? bytes = null;
        CharacterCardResult? result = null;
        string? failure = null;
        try
        {
            bytes = await host.PickFileBytesAsync(
                (int)CharacterCardArchiveService.MaxArchiveBytes,
                "application/zip", "application/octet-stream", "application/x-zip-compressed");
            if (bytes is not null)
                result = await host.ImportCharacterCardAsync(bytes);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        // 用户取消选择时什么都不说；选了却读不出来（太大、打不开）要讲清楚
        if (bytes is null && failure is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host))
                return;

            if (result is null)
            {
                _hostStatusText.Text = AppLanguage.T($"导入失败：{failure}", $"Import failed: {failure}");
                return;
            }

            if (!result.Imported)
            {
                _hostStatusText.Text = AppLanguage.T($"导入失败：{result.Failure}", $"Import failed: {result.Failure}");
                return;
            }

            // 角色卡里从来不放密钥与本机的参考音频：用到了的话要在这里补
            var parts = new List<string>();
            if (result.NeedsApiKey)
                parts.Add(AppLanguage.T("请补填语音服务的 API Key", "Enter the speech service API key"));
            if (result.NeedsLocalRefAudio)
                parts.Add(AppLanguage.T("请填参考音频在服务端的路径", "Enter the reference audio path on the server"));
            _hostStatusText.Text = AppLanguage.T($"已导入「{result.Profile!.DisplayName}」。", $"Imported “{result.Profile!.DisplayName}”.")
                + (parts.Count == 0 ? string.Empty : " " + string.Join(AppLanguage.T("，", ", "), parts) + AppLanguage.T("。", "."));
            OpenEditor(CloneProfile(result.Profile));
            Refresh();
        });
    }

    // —— 编辑器 ——

    private void OpenEditor(CharacterProfile draft)
    {
        // 换的是另一份草稿：上一份没保存的改动丢掉，草稿里换上的头像帧也一起
        if (_draft is { } previous && !ReferenceEquals(previous, draft))
            _host?.DiscardAvatarDraft(previous);
        _draft = draft;
        _deleteConfirmed = false;
        _collapsedEditorId = null;
        _charKeyBox.Text = string.Empty;
        _charNameBox.Text = draft.DisplayName;
        _charDescBox.Text = draft.Description;
        _charPersonaBox.Text = draft.PersonalityPrompt;
        LoadEngineFields(draft.TtsConfig);
        _charStatusText.Text = string.Empty;
        _charPreviewAvatar.CharacterId = draft.Id;
        _editorSignature = null;
        _ = RefreshKeyStatusAsync(draft.Id);
    }

    private void LoadEngineFields(CharacterTtsConfig? tts)
    {
        _charBaseUrlBox.Text = tts?.BaseUrl;
        _charModelBox.Text = tts?.Model;
        _charVoiceBox.Text = tts?.Voice;
        _charRefAudioBox.Text = tts?.RefAudioPath;
        _charRefTextBox.Text = tts?.PromptText;
    }

    // 输入框里的字记到草稿上。保存与试听之前先做这一步
    private void ReadDraftFromForm(CharacterProfile draft)
    {
        draft.DisplayName = _charNameBox.Text ?? string.Empty;
        draft.Description = _charDescBox.Text ?? string.Empty;
        draft.PersonalityPrompt = _charPersonaBox.Text ?? string.Empty;
        var tts = draft.TtsConfig ??= new CharacterTtsConfig();
        tts.BaseUrl = _charBaseUrlBox.Text ?? string.Empty;
        tts.Model = _charModelBox.Text ?? string.Empty;
        tts.Voice = _charVoiceBox.Text ?? string.Empty;
        tts.RefAudioPath = _charRefAudioBox.Text ?? string.Empty;
        tts.PromptText = _charRefTextBox.Text ?? string.Empty;
    }

    private async Task RefreshKeyStatusAsync(string characterId)
    {
        if (_host is not { } host)
            return;
        var saved = await host.HasCharacterApiKeyAsync(characterId);
        if (_host is null || !string.Equals(_draft?.Id, characterId, StringComparison.OrdinalIgnoreCase))
            return;
        _charKeyStatusText.Text = saved
            ? AppLanguage.T("已保存过 Key，留空表示继续用它。", "A key is saved. Leave this empty to keep using it.")
            : AppLanguage.T("还没有保存 Key。", "No key saved yet.");
    }

    // 编辑器的芯片、各引擎的说明与预览头像按草稿的现状重画；现状没变就什么都不做
    private void RefreshEditor()
    {
        var draft = _draft;
        if (draft is null)
        {
            _characterEditorCard.IsVisible = false;
            _editorSignature = null;
            return;
        }

        var tts = draft.TtsConfig ??= new CharacterTtsConfig();
        var avatar = draft.Avatar;
        var signature = string.Join('\u0001',
            draft.Id, draft.AccentKey, tts.Engine, draft.VoiceId, tts.EdgePitchHz.ToString(), tts.EdgeRatePct.ToString(),
            tts.Speed.ToString(CultureInfo.InvariantCulture),
            avatar?.IdleImageFile, avatar?.SpeakingImageFile, avatar?.BlinkImageFile, (avatar?.Pixelate ?? false).ToString(),
            _deleteConfirmed.ToString(), AppLanguage.Current, _palette.Key, _palette.IsDark.ToString());
        if (signature == _editorSignature)
            return;
        _editorSignature = signature;
        _characterEditorCard.IsVisible = true;

        var engine = TtsEngineKinds.Normalize(tts.Engine);

        _charAccentWrap.Children.Clear();
        foreach (var (key, zh, en) in AccentOptions)
        {
            var captured = key;
            _charAccentWrap.Children.Add(MakeChip(
                AppLanguage.T(zh, en),
                string.Equals(CustomCharacterStore.NormalizeAccentKey(draft.AccentKey), captured, StringComparison.OrdinalIgnoreCase),
                () => { draft.AccentKey = captured; RefreshEditor(); }));
        }

        _charEngineWrap.Children.Clear();
        foreach (var (key, zh, en) in EngineOptions)
        {
            var captured = key;
            _charEngineWrap.Children.Add(MakeChip(
                AppLanguage.T(zh, en),
                string.Equals(engine, captured, StringComparison.OrdinalIgnoreCase),
                () => { draft.TtsConfig!.Engine = captured; RefreshEditor(); }));
        }

        var external = TtsEngineKinds.IsExternal(engine);
        _charEdgeFields.IsVisible = !external;
        _charExternalFields.IsVisible = external;
        // Key 只属于外部引擎
        _charKeyBox.IsVisible = _charKeyStatusText.IsVisible = external;
        if (external)
        {
            _charSpeedWrap.Children.Clear();
            foreach (var speed in SpeedOptions)
            {
                var capturedSpeed = speed;
                _charSpeedWrap.Children.Add(MakeChip(
                    FormatSpeed(capturedSpeed), Math.Abs(tts.Speed - capturedSpeed) < 0.01,
                    () => { draft.TtsConfig!.Speed = capturedSpeed; RefreshEditor(); }));
            }

            UpdateEngineTexts(engine);
        }
        else
        {
            _charVoiceWrap.Children.Clear();
            foreach (var voice in EdgeVoiceCatalog.ForLanguage(AppLanguage.Current))
            {
                var capturedId = voice.Id;
                _charVoiceWrap.Children.Add(MakeChip(
                    voice.DisplayName,
                    string.Equals(capturedId, EdgeVoiceCatalog.ResolveEffectiveVoice(draft.VoiceId, draft.VoiceId, AppLanguage.Current), StringComparison.OrdinalIgnoreCase),
                    () => { draft.VoiceId = capturedId; RefreshEditor(); }));
            }

            _charPitchValue.Text = FormatPitch(tts.EdgePitchHz);
            _charRateValue.Text = FormatRate(tts.EdgeRatePct);
        }

        // 像素化只对换上来的图片有意义；没换图片时画的是内置的像素立绘
        var hasCustomImage = avatar is { HasCustomImage: true } || avatar is { SpeakingImageFile.Length: > 0 } || avatar is { BlinkImageFile.Length: > 0 };
        _charPixelateBtn.Content = avatar?.Pixelate == true
            ? AppLanguage.T("头像像素风：开", "Pixelated avatar: on")
            : AppLanguage.T("头像像素风：关", "Pixelated avatar: off");
        _charPixelateBtn.IsEnabled = hasCustomImage;
        _charClearAvatarBtn.IsEnabled = hasCustomImage;
        _charDeleteBtn.Content = _deleteConfirmed
            ? AppLanguage.T("再点一次确认删除", "Tap again to confirm")
            : AppLanguage.T("删除这位主播", "Delete this host");

        // 换上的帧还在草稿目录里，没动过的仍在这位主播的目录里
        _charPreviewAvatar.SetPreviewFrames(
            _host?.ResolveDraftAvatarFrame(draft, "idle"),
            _host?.ResolveDraftAvatarFrame(draft, "speaking"),
            _host?.ResolveDraftAvatarFrame(draft, "blink"),
            avatar?.Pixelate ?? false);
    }

    // 各引擎要填的东西不一样：用不上的输入框收起来，留下的按引擎换水印与说明
    private void UpdateEngineTexts(string engine)
    {
        _charModelBox.IsVisible = _charVoiceBox.IsVisible = engine is TtsEngineKinds.OpenAiCompatible or TtsEngineKinds.FishAudio;
        _charRefAudioBox.IsVisible = _charRefTextBox.IsVisible = engine == TtsEngineKinds.GptSovits;
        // 语速只对前两种引擎有意义
        _charSpeedCaption.IsVisible = _charSpeedWrap.IsVisible = engine != TtsEngineKinds.FishAudio;
        switch (engine)
        {
            case TtsEngineKinds.OpenAiCompatible:
                _charBaseUrlBox.Watermark = AppLanguage.T(
                    "服务地址（如 https://api.openai.com/v1）", "Service address (e.g. https://api.openai.com/v1)");
                _charModelBox.Watermark = AppLanguage.T("模型（如 tts-1）", "Model (e.g. tts-1)");
                _charVoiceBox.Watermark = AppLanguage.T("音色（如 alloy）", "Voice (e.g. alloy)");
                _engineNote.Text = AppLanguage.T(
                    "支持 OpenAI、硅基流动等兼容 /audio/speech 的服务。地址必须以 https:// 开头。",
                    "Works with OpenAI, SiliconFlow and other services that expose /audio/speech. The address must start with https://.");
                break;
            case TtsEngineKinds.GptSovits:
                _charBaseUrlBox.Watermark = AppLanguage.T(
                    "服务地址（如 https://192.168.1.10:9880）", "Service address (e.g. https://192.168.1.10:9880)");
                _charRefAudioBox.Watermark = AppLanguage.T(
                    "参考音频在服务端的路径（3 到 10 秒）", "Path of the reference audio on the server (3–10 s)");
                _charRefTextBox.Watermark = AppLanguage.T("参考音频对应的文字", "Text spoken in the reference audio");
                _engineNote.Text = AppLanguage.T(
                    "GPT-SoVITS 服务要开 HTTPS 才能从手机访问。参考音频是一段 3 到 10 秒的录音，路径写在运行它的那台机器上。",
                    "The GPT-SoVITS server must expose HTTPS to be reachable from this phone. The reference audio is a 3–10 s clip whose path is on the machine running it.");
                break;
            default:
                _charBaseUrlBox.Watermark = AppLanguage.T(
                    "服务地址（留空用官方 https://api.fish.audio）", "Service address (blank for https://api.fish.audio)");
                _charModelBox.Watermark = AppLanguage.T("模型档位（如 s3-pro-free，自建服务留空）", "Tier (e.g. s3-pro-free; blank for self-hosted)");
                _charVoiceBox.Watermark = AppLanguage.T("参考音色编号（reference_id）", "Reference voice ID");
                _engineNote.Text = AppLanguage.T(
                    "Fish Audio 官方云端或自建服务。自建的地址同样必须以 https:// 开头。",
                    "Fish Audio cloud or a self-hosted server. A self-hosted address must also start with https://.");
                break;
        }
    }

    private void StepDraftProsody(int pitchDelta, int rateDelta)
    {
        if (_draft?.TtsConfig is not { } tts)
            return;
        tts.EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(tts.EdgePitchHz + pitchDelta);
        tts.EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(tts.EdgeRatePct + rateDelta);
        RefreshEditor();
    }

    private void ToggleDraftPixelate()
    {
        if (_draft is null)
            return;
        var avatar = _draft.Avatar ??= new CharacterAvatarConfig();
        avatar.Pixelate = !avatar.Pixelate;
        RefreshEditor();
    }

    private void ClearDraftAvatar()
    {
        if (_host is not { } host || _draft is not { } draft)
            return;
        try
        {
            foreach (var slot in AvatarSlots)
                host.SetCustomAvatarFrame(draft, slot, null);
            _charStatusText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            _charStatusText.Text = ex.Message;
        }

        RefreshEditor();
    }

    private async Task PickAvatarFrameAsync(string slot)
    {
        if (_host is not { } host || _draft is not { } draft)
            return;
        byte[]? bytes = null;
        string? failure = null;
        try
        {
            bytes = await host.PickFileBytesAsync(CustomCharacterStore.MaxAvatarFileBytes, "image/*");
            if (bytes is not null)
                host.SetCustomAvatarFrame(draft, slot, bytes);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        // 用户取消选择时什么都不说；选了却换不上也要讲清楚
        if (bytes is null && failure is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_host, host) || !ReferenceEquals(_draft, draft))
                return;
            _charStatusText.Text = failure is null
                ? string.Empty
                : AppLanguage.T($"头像没换上：{failure}", $"Avatar not changed: {failure}");
            // 同一帧又选了一张同格式的图时路径不变，预览不会自己重画
            _charPreviewAvatar.RefreshFrames();
            RefreshEditor();
        });
    }

    private async Task SaveDraftAsync()
    {
        if (_host is not { } host || _draft is not { } draft)
            return;
        ReadDraftFromForm(draft);
        // Key 框空着表示不动已经保存的那把
        var key = _charKeyBox.Text;
        _charSaveBtn.IsEnabled = false;
        try
        {
            var result = await host.SaveCustomCharacterAsync(draft, string.IsNullOrWhiteSpace(key) ? null : key);
            if (!ReferenceEquals(_host, host))
                return;
            _charStatusText.Text = result.Saved
                ? AppLanguage.T("已保存。", "Saved.")
                : AppLanguage.T($"没保存：{result.Failure}", $"Not saved: {result.Failure}");
            if (!result.Saved)
                return;

            // 存进去的正是这份草稿：换一份新的副本接着改，后面的改动才不会直接落到正在上岗的那位身上
            _draft = CloneProfile(draft);
            // 文件名没变，但头像帧已经从草稿目录搬进了这位主播的目录：让预览重新解析路径
            _editorSignature = null;
            _charKeyBox.Text = string.Empty;
            _deleteConfirmed = false;
            _ = RefreshKeyStatusAsync(draft.Id);
            Refresh();
        }
        finally
        {
            if (ReferenceEquals(_host, host))
                _charSaveBtn.IsEnabled = true;
        }
    }

    private async Task PreviewDraftAsync()
    {
        if (_host is not { } host || _draft is not { } draft)
            return;
        ReadDraftFromForm(draft);
        var tts = draft.TtsConfig!;
        // Key 框空着就用这位主播已经保存的那把
        var key = _charKeyBox.Text;
        _charPreviewBtn.IsEnabled = false;
        _editorPreviewPlaying = true;
        _charStatusText.Text = AppLanguage.T("正在合成试听…", "Synthesizing a preview…");
        try
        {
            var result = await host.PreviewVoiceAsync(
                draft.VoiceId, tts.EdgePitchHz, tts.EdgeRatePct, tts, string.IsNullOrWhiteSpace(key) ? null : key);
            if (ReferenceEquals(_host, host))
                _charStatusText.Text = result.Played ? string.Empty : result.Failure;
        }
        finally
        {
            if (ReferenceEquals(_host, host))
                _charPreviewBtn.IsEnabled = true;
        }
    }

    // 两步删除：第一下只把按钮换成确认，第二下才真删。删掉后正在用的是它的话，宿主会换回第一位内置主播
    private async Task DeleteDraftAsync()
    {
        if (_host is not { } host || _draft is not { } draft)
            return;
        if (!_deleteConfirmed)
        {
            _deleteConfirmed = true;
            RefreshEditor();
            return;
        }

        var deleted = await host.DeleteCustomCharacterAsync(draft.Id);
        if (!ReferenceEquals(_host, host) || !ReferenceEquals(_draft, draft))
            return;
        if (!deleted)
        {
            _deleteConfirmed = false;
            _charStatusText.Text = AppLanguage.T("没删掉，请稍后再试。", "Couldn't delete it. Try again later.");
            RefreshEditor();
            return;
        }

        _hostStatusText.Text = AppLanguage.T($"已删除「{draft.DisplayName}」。", $"Deleted “{draft.DisplayName}”.");
        // 这位的目录整个删掉了，草稿里的头像帧也用不上了
        host.DiscardAvatarDraft(draft);
        _draft = null;
        Refresh();
    }

    // 导出的是已经保存的那一份：没保存的改动不进去
    private void ExportDraft()
    {
        if (_host is not { } host || _draft is not { } draft)
            return;
        if (!host.ShareCharacterCard(draft.Id))
            _charStatusText.Text = AppLanguage.T(
                "导出失败：只保存过的自定义主播能导出，系统分享面板也要能用。",
                "Export failed. Only saved custom hosts can be exported, and the system share sheet must be available.");
    }
}
