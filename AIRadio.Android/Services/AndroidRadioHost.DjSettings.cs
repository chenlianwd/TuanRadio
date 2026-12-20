using System.Globalization;
using System.Text.Json;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

// 系统媒体音量的一层薄接口：设备上的实现（AudioManager）只在主文件那一侧，无设备的测试里换成内存替身
internal interface IMediaVolumeControl
{
    /// <summary>当前媒体音量换算成 0..100；读不到时当作 50。</summary>
    int Percent { get; }

    /// <summary>把媒体音量调到某一档（0..100）。系统不让调（音量被固定）时返回 false。</summary>
    bool TrySetPercent(int targetPercent);
}

public sealed partial class AndroidRadioHost
{
    // 对话里改设置的口径与桌面端一致：
    //  - 只认登记表里的键，没登记的一律不改（模型自己编出来的也不执行）；
    //  - 低风险的当场改，气泡下挂一条回执，可以一键撤销；
    //  - 会大改界面或动数据采集的（换主播、换语言、学习开关、音源）只出提案，听众点了确认才生效。
    // 这一层不碰设备接口，在无设备的测试工程里也编得到。

    private const string DjSettingUnsupportedNotice = "有些设置没法通过对话修改，请在界面上手动调整。";

    // 一项设置：怎么认模型给的值、现在是什么、怎么显示、怎么改、怎么撤销
    private sealed class DjSettingDefinition(
        string key,
        string labelZh,
        string labelEn,
        DjSettingRiskTier risk,
        Func<JsonElement, object?> normalize,
        Func<object?, object?> readCurrent,
        Func<object?, string> format,
        Func<object?, CancellationToken, Task<(bool Changed, object? Previous, object? Applied, string? Error)>> apply,
        Func<object?, CancellationToken, Task<(bool Ok, string? Error)>> revert)
    {
        public string Key { get; } = key;
        public string Label => AppLanguage.T(labelZh, labelEn);
        public DjSettingRiskTier Risk { get; } = risk;
        public Func<JsonElement, object?> Normalize { get; } = normalize;
        // 参数是认出来的目标值：多数设置读当前值用不到它，音源启停要知道问的是哪一个
        public Func<object?, object?> ReadCurrent { get; } = readCurrent;
        public Func<object?, string> Format { get; } = format;
        public Func<object?, CancellationToken, Task<(bool Changed, object? Previous, object? Applied, string? Error)>> Apply { get; } = apply;
        public Func<object?, CancellationToken, Task<(bool Ok, string? Error)>> Revert { get; } = revert;
    }

    // 布尔开关：改与撤销都是「设成某个值」
    private static DjSettingDefinition BoolSetting(
        string key, string labelZh, string labelEn, DjSettingRiskTier risk,
        Func<bool> read, Func<bool, Task> set)
        => new(
            key, labelZh, labelEn, risk,
            raw => DjSettingValues.TryParseBool(raw, out var value) ? value : null,
            _ => read(),
            FormatBool,
            async (value, _) =>
            {
                var previous = read();
                await set((bool)value!).ConfigureAwait(false);
                return (previous != (bool)value!, previous, null, null);
            },
            async (value, _) =>
            {
                await set((bool)value!).ConfigureAwait(false);
                return (true, null);
            });

    // 几个固定写法里选一个的设置：normalizeToken 把小写后的写法归到正式取值，不认识的返回 null
    private static DjSettingDefinition ChoiceSetting(
        string key, string labelZh, string labelEn, DjSettingRiskTier risk,
        Func<string, string?> normalizeToken,
        Func<string> read, Func<string, string> format, Func<string, Task> set)
        => new(
            key, labelZh, labelEn, risk,
            raw => raw.ValueKind == JsonValueKind.String
                ? normalizeToken((raw.GetString() ?? string.Empty).Trim().ToLowerInvariant())
                : null,
            _ => read(),
            value => format((string)value!),
            async (value, _) =>
            {
                var previous = read();
                await set((string)value!).ConfigureAwait(false);
                return (previous != (string)value!, previous, null, null);
            },
            async (value, _) =>
            {
                await set((string)value!).ConfigureAwait(false);
                return (true, null);
            });

    private Dictionary<string, DjSettingDefinition> BuildDjSettingRegistry()
    {
        var definitions = new List<DjSettingDefinition>
        {
            // 音量是系统媒体音量：绝对值或相对步进，相对的按现在的音量换算成目标值
            new DjSettingDefinition(
                "volume", "音量", "Volume", DjSettingRiskTier.Low,
                raw => DjSettingValues.TryParseVolumeTarget(raw, MediaVolume.Percent, out var target) ? target : null,
                _ => MediaVolume.Percent,
                FormatVolume,
                async (value, _) =>
                {
                    var previous = MediaVolume.Percent;
                    if (!MediaVolume.TrySetPercent((int)value!))
                        return (false, previous, null, AppLanguage.T("系统不允许调节音量。", "The system doesn't allow changing the volume."));
                    // 系统按自己的档位取整，回执上写实际调到的那一档
                    return (true, previous, MediaVolume.Percent, (string?)null);
                },
                async (value, _) =>
                {
                    var ok = MediaVolume.TrySetPercent((int)value!);
                    return (ok, ok ? null : AppLanguage.T("系统不允许调节音量。", "The system doesn't allow changing the volume."));
                }),

            new DjSettingDefinition(
                "repeat_mode", "循环模式", "Repeat", DjSettingRiskTier.Low,
                raw => DjSettingValues.TryParseRepeatMode(raw, out var mode) ? mode : null,
                _ => Audio.RepeatMode,
                value => FormatRepeatMode((string)value!),
                (value, _) =>
                {
                    var previous = Audio.RepeatMode;
                    SetPlaybackRepeatMode((string)value!);
                    return Task.FromResult<(bool, object?, object?, string?)>((previous != (string)value!, previous, null, null));
                },
                (value, _) =>
                {
                    SetPlaybackRepeatMode((string)value!);
                    return Task.FromResult<(bool, string?)>((true, null));
                }),

            BoolSetting("is_shuffled", "随机播放", "Shuffle", DjSettingRiskTier.Low,
                () => Audio.IsShuffled,
                enabled =>
                {
                    SetPlaybackShuffle(enabled);
                    return Task.CompletedTask;
                }),

            new DjSettingDefinition(
                "sleep_timer", "睡眠定时", "Sleep timer", DjSettingRiskTier.Low,
                raw => DjSettingValues.TryParseSleepTimer(raw, out var timer) ? timer : null,
                _ => CurrentSleepTimer(),
                value => FormatSleepTimer((DjSleepTimerValue)value!),
                (value, _) =>
                {
                    var previous = CurrentSleepTimer();
                    var error = ApplySleepTimer((DjSleepTimerValue)value!);
                    return Task.FromResult<(bool, object?, object?, string?)>((error is null, previous, value, error));
                },
                (value, _) =>
                {
                    var error = ApplySleepTimer((DjSleepTimerValue)value!);
                    return Task.FromResult<(bool, string?)>((error is null, error));
                }),

            BoolSetting("tts_enabled", "语音播报", "DJ speech", DjSettingRiskTier.Low,
                () => Dj.TtsEnabled, SetTtsEnabledAsync),

            new DjSettingDefinition(
                "podcast_playback_rate", "播客倍速", "Podcast speed", DjSettingRiskTier.Low,
                raw => NormalizePodcastRate(raw) is { } rate ? rate : null,
                _ => Audio.PodcastPlaybackRate,
                value => ((float)value!).ToString("0.##", CultureInfo.InvariantCulture) + "x",
                async (value, _) =>
                {
                    var previous = Audio.PodcastPlaybackRate;
                    await SetPodcastPlaybackRateAsync((float)value!).ConfigureAwait(false);
                    return (previous != (float)value!, previous, null, (string?)null);
                },
                async (value, _) =>
                {
                    await SetPodcastPlaybackRateAsync((float)value!).ConfigureAwait(false);
                    return (true, null);
                }),

            ChoiceSetting("theme_mode", "外观", "Appearance", DjSettingRiskTier.Low,
                token => token switch
                {
                    "dark" or "深色" or "夜间" => AndroidThemeModes.Dark,
                    "light" or "浅色" or "日间" => AndroidThemeModes.Light,
                    "system" or "auto" or "跟随系统" => AndroidThemeModes.System,
                    _ => null,
                },
                () => AndroidThemeModes.Resolve(SettingsStore.Current),
                FormatThemeMode,
                SetThemeModeAsync),

            ChoiceSetting("accent_palette", "配色主题", "Color theme", DjSettingRiskTier.Low,
                NormalizePaletteToken,
                () => SettingsStore.Current.AccentPalette.Trim().ToLowerInvariant(),
                FormatPalette,
                palette => UpdateAppearanceAsync(accentPalette: palette)),

            ChoiceSetting("spectrum_style", "频谱样式", "Spectrum", DjSettingRiskTier.Low,
                token => AndroidSpectrumStyles.Normalize(token, string.Empty) is { Length: > 0 } style ? style : null,
                () => SettingsStore.Current.SpectrumStyle,
                AndroidSpectrumStyles.GetLabel,
                style => UpdateAppearanceAsync(spectrumStyle: style)),

            BoolSetting("enable_starfield", "背景动效", "Backdrop motion", DjSettingRiskTier.Low,
                () => SettingsStore.Current.StarfieldEnabled,
                enabled => UpdateAppearanceAsync(starfieldEnabled: enabled)),

            BoolSetting("radio_sound_fx_enabled", "调频音效", "Radio sound effects", DjSettingRiskTier.Low,
                () => SettingsStore.Current.RadioSoundFxEnabled,
                SetRadioSoundFxEnabledAsync),

            // 以下几项要听众点了确认才生效
            new DjSettingDefinition(
                "character_id", "值班主播", "Host", DjSettingRiskTier.Confirm,
                raw => raw.ValueKind != JsonValueKind.String ? null :
                    raw.GetString() == DjLocalSettingRules.NextHost
                        ? DjLocalSettingRules.NextCharacter(GetCharacters(), CurrentCharacterIdOrDefault())?.Id
                        : FindCharacterByNameOrId(raw.GetString())?.Id,
                _ => CurrentCharacterIdOrDefault(),
                FormatCharacter,
                async (value, _) =>
                {
                    var previous = CurrentCharacterIdOrDefault();
                    await SelectCharacterAsync((string)value!).ConfigureAwait(false);
                    return (previous != (string)value!, previous, null, (string?)null);
                },
                async (value, _) =>
                {
                    await SelectCharacterAsync((string)value!).ConfigureAwait(false);
                    return (true, null);
                }),

            ChoiceSetting("language", "界面与主播语言", "Language", DjSettingRiskTier.Confirm,
                token => token switch
                {
                    "zh" or "中文" or "chinese" or "cn" => LanguageModes.Zh,
                    "en" or "英文" or "english" => LanguageModes.En,
                    "system" or "auto" or "跟随系统" => LanguageModes.System,
                    _ => null,
                },
                () => LanguageModes.Normalize(SettingsStore.Current.LanguageMode),
                FormatLanguage,
                SetLanguageModeAsync),

            BoolSetting("listener_profile_enabled", "学习我的口味", "Learn my taste", DjSettingRiskTier.Confirm,
                () => SettingsStore.Current.ListeningProfileEnabled,
                SetListeningProfileEnabledAsync),

            BoolSetting("chat_learning_enabled", "聊天学习", "Chat learning", DjSettingRiskTier.Confirm,
                () => SettingsStore.Current.ChatLearningEnabled,
                SetChatLearningAsync),

            ChoiceSetting("music_source_policy", "换源策略", "Source policy", DjSettingRiskTier.Confirm,
                token => token switch
                {
                    "coverage" or "覆盖" or "覆盖优先" => "coverage",
                    "stability" or "stable" or "稳定" or "稳定优先" => "stability",
                    "quality" or "音质" or "音质优先" => "quality",
                    _ => null,
                },
                () => SourcePolicy switch
                {
                    MusicSourcePolicy.Stability => "stability",
                    MusicSourcePolicy.Quality => "quality",
                    _ => "coverage",
                },
                FormatSourcePolicy,
                policy => SetMusicSourcePolicyAsync(Enum.Parse<MusicSourcePolicy>(policy, ignoreCase: true))),

            new DjSettingDefinition(
                "music_provider_enabled", "音源启停", "Music source", DjSettingRiskTier.Confirm,
                NormalizeProviderToggle,
                value =>
                {
                    var (id, _) = (ProviderToggleValue)value!;
                    return new ProviderToggleValue(id, IsMusicSourceEnabled(id));
                },
                FormatProviderToggle,
                async (value, _) =>
                {
                    var (id, enabled) = (ProviderToggleValue)value!;
                    var previous = new ProviderToggleValue(id, IsMusicSourceEnabled(id));
                    if (previous.Enabled == enabled)
                        return (false, previous, value, null);
                    var error = await SetMusicSourceEnabledAsync(id, enabled).ConfigureAwait(false);
                    return (error is null, previous, value, error);
                },
                async (value, _) =>
                {
                    var (id, enabled) = (ProviderToggleValue)value!;
                    var error = await SetMusicSourceEnabledAsync(id, enabled).ConfigureAwait(false);
                    return (error is null, error);
                }),
        };
        return definitions.ToDictionary(definition => definition.Key, StringComparer.Ordinal);
    }

    private static string? NormalizePaletteToken(string token)
    {
        foreach (var (key, nameZh, nameEn) in AndroidAccentPalettes.Presets)
        {
            if (string.Equals(token, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, nameZh, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, nameEn, StringComparison.OrdinalIgnoreCase))
                return key;
        }
        // 模型常按意思写：对应到最接近的一套
        return token switch
        {
            "christmas" or "圣诞" or "xmas" => "winter",
            "mint" or "green" or "薄荷" or "翡翠" => "emerald",
            "purple" or "紫" or "nebula" => "violet",
            "gold" or "金" or "champagne" => "amber",
            _ => null,
        };
    }

    private static float? NormalizePodcastRate(JsonElement raw)
    {
        double value;
        if (raw.ValueKind == JsonValueKind.Number)
        {
            if (!raw.TryGetDouble(out value))
                return null;
        }
        else if (raw.ValueKind == JsonValueKind.String)
        {
            var text = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (text is "原速" or "正常" or "normal" or "default")
                value = 1.0;
            else if (!double.TryParse(text.TrimEnd('x', '倍', '速', ' '), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return null;
        }
        else
        {
            return null;
        }

        // 认得出的范围内取最接近的一档（界面上的六档）
        return value is < 0.5 or > 3.0
            ? null
            : PodcastPlaybackRates.MinBy(rate => Math.Abs(rate - value));
    }

    private object? NormalizeProviderToggle(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object)
            return null;
        string? id = null;
        var enabled = default(JsonElement);
        foreach (var property in raw.EnumerateObject())
        {
            if (property.Name is "provider" or "provider_id" or "id" or "source")
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                    id = property.Value.GetString();
            }
            else if (property.Name == "enabled")
            {
                enabled = property.Value;
            }
        }
        if (string.IsNullOrWhiteSpace(id) || !DjSettingValues.TryParseBool(enabled, out var on))
            return null;
        // 模型常按界面上的叫法写（「网易」「网易云音乐」）：别名归到编号，再按编号或显示名称找，与桌面端一致
        var name = id.Trim();
        var canonical = DjSettingValues.NormalizeProviderId(name);
        var descriptor = GetMusicSources().FirstOrDefault(source =>
            string.Equals(source.Descriptor.Id, canonical, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(AppLanguage.MusicSourceName(source.Descriptor.Id), name, StringComparison.OrdinalIgnoreCase)).Descriptor;
        return descriptor is null ? null : new ProviderToggleValue(descriptor.Id, on);
    }

    private bool IsMusicSourceEnabled(string id)
        => GetMusicSources().FirstOrDefault(source =>
            string.Equals(source.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase)).Enabled;

    private DjSleepTimerValue CurrentSleepTimer()
        => SleepTimer.IsActive
            ? new DjSleepTimerValue(SleepTimer.Mode, Math.Clamp((int)Math.Ceiling(SleepTimer.RemainingTime.TotalMinutes), 1, 180))
            : new DjSleepTimerValue(SleepTimerMode.Disabled, 0);

    // 按目标状态设定时；设不了时返回一句说明。
    // 改完要通知界面：电台页的「定时」芯片靠状态刷新换文案，别的设置各自的改法里已经带了通知
    private string? ApplySleepTimer(DjSleepTimerValue value)
    {
        switch (value.Mode)
        {
            case SleepTimerMode.EndOfTrack:
                // 直播里的电台没有「播完这一首」
                if (!SleepTimer.TryStartEndOfTrackTimer())
                    return AppLanguage.T("直播里的电台没有「播完这一首」，换个定时方式吧。", "Live stations never end a track, so set a duration instead.");
                break;
            case SleepTimerMode.Duration:
                SleepTimer.StartDurationTimer(TimeSpan.FromMinutes(Math.Clamp(value.Minutes, 1, 180)));
                break;
            default:
                SleepTimer.CancelTimer();
                break;
        }

        NotifyUpdated();
        return null;
    }

    private CharacterProfile? FindCharacterByNameOrId(string? nameOrId)
        => GetCharacters().FirstOrDefault(character =>
            string.Equals(character.Id, nameOrId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(character.DisplayName, nameOrId, StringComparison.OrdinalIgnoreCase));

    // 设置里记的主播已经被删掉时，实际在岗的是第一位内置主播
    private string CurrentCharacterIdOrDefault()
        => GetCharacters().FirstOrDefault(character =>
            string.Equals(character.Id, SettingsStore.Current.CharacterId, StringComparison.OrdinalIgnoreCase))?.Id
           ?? CharacterProfile.Presets[0].Id;

    private static string FormatBool(object? value)
        => (bool)value! ? AppLanguage.T("开", "On") : AppLanguage.T("关", "Off");

    private static string FormatRepeatMode(string mode) => mode switch
    {
        "list" => AppLanguage.T("列表循环", "Repeat all"),
        "single" => AppLanguage.T("单曲循环", "Repeat one"),
        "none" => AppLanguage.T("顺序播放", "No repeat"),
        _ => AppLanguage.T("电台模式", "Radio"),
    };

    private static string FormatSleepTimer(DjSleepTimerValue value) => value.Mode switch
    {
        SleepTimerMode.EndOfTrack => AppLanguage.T("播完当前曲", "End of track"),
        SleepTimerMode.Duration => AppLanguage.T($"{value.Minutes} 分钟", $"{value.Minutes} min"),
        _ => AppLanguage.T("关闭", "Off"),
    };

    private static string FormatThemeMode(string mode) => mode switch
    {
        AndroidThemeModes.Dark => AppLanguage.T("深色", "Dark"),
        AndroidThemeModes.Light => AppLanguage.T("浅色", "Light"),
        _ => AppLanguage.T("跟随系统", "System"),
    };

    private static string FormatPalette(string key)
    {
        foreach (var (presetKey, nameZh, nameEn) in AndroidAccentPalettes.Presets)
        {
            if (string.Equals(presetKey, key, StringComparison.OrdinalIgnoreCase))
                return AppLanguage.T(nameZh, nameEn);
        }
        return key;
    }

    private static string FormatLanguage(string mode) => mode switch
    {
        LanguageModes.Zh => "中文",
        LanguageModes.En => "English",
        _ => AppLanguage.T("跟随系统", "System"),
    };

    private static string FormatSourcePolicy(string policy) => policy switch
    {
        "stability" => AppLanguage.T("稳定优先", "Stability"),
        "quality" => AppLanguage.T("音质优先", "Quality"),
        _ => AppLanguage.T("覆盖优先", "Coverage"),
    };

    private string FormatCharacter(object? value)
    {
        var id = (string)value!;
        return FindCharacterByNameOrId(id)?.DisplayName ?? id;
    }

    private static string FormatProviderToggle(object? value)
    {
        var (id, enabled) = (ProviderToggleValue)value!;
        return $"{AppLanguage.MusicSourceName(id)}：{FormatBool(enabled)}";
    }

    // 处理模型这一轮要改的设置：低风险的当场改并出回执，中风险的出提案，认不出或改不了的进提示。
    // 同一个键一轮只认第一条，至多三项；音源启停按音源区分，一句话里关一个、开另一个是两项。
    internal async Task<DjSettingExecutionOutcome> ProcessDjSettingRequestsAsync(
        IReadOnlyList<DjSettingChangeRequest> requests,
        CancellationToken cancellationToken = default)
    {
        if (requests is null || requests.Count == 0)
            return DjSettingExecutionOutcome.Empty;

        var registry = BuildDjSettingRegistry();
        var unique = new List<(DjSettingDefinition Definition, JsonElement RawValue)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rejected = false;
        var volumeValueUnrecognized = false;
        foreach (var request in requests)
        {
            if (string.IsNullOrWhiteSpace(request.Key))
                continue;
            var key = DjSettingValues.NormalizeKey(request.Key);
            if (!seen.Add(DjSettingValues.SameSettingIdentity(key, request.RawValue)))
                continue;
            if (registry.TryGetValue(key, out var definition))
                unique.Add((definition, request.RawValue));
            else
            {
                // 没登记的键：占一个名额、记一笔没改成，不执行
                rejected = true;
                AppendLog($"Rejected DJ setting key: {key}");
            }
            if (seen.Count >= DjChatReplyParser.MaxSettingChangesPerTurn)
                break;
        }

        // 同一轮里既换配色又指定频谱时，先换配色：切入、切出冬日圣诞会把频谱换成那一套的默认值，后落的频谱才留得住
        var paletteIndex = unique.FindIndex(item => item.Definition.Key == "accent_palette");
        var spectrumIndex = unique.FindIndex(item => item.Definition.Key == "spectrum_style");
        if (paletteIndex > spectrumIndex && spectrumIndex >= 0)
            (unique[paletteIndex], unique[spectrumIndex]) = (unique[spectrumIndex], unique[paletteIndex]);

        var applied = new List<ChatSettingActionItem>();
        var pending = new List<ChatSettingActionItem>();
        var notices = new List<string>();
        foreach (var (definition, rawValue) in unique)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object? normalized;
            try
            {
                normalized = definition.Normalize(rawValue);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                normalized = null;
            }
            if (normalized is null)
            {
                // 音量的值没写对先不出提示：调用方可能按听众原话把音量补上（轻量模型常写「大一点」这类非标准值）
                if (definition.Key == "volume")
                    volumeValueUnrecognized = true;
                else
                    rejected = true;
                continue;
            }

            // 目标值与现在的值一样：什么都不做，也不出回执
            if (Equals(definition.ReadCurrent(normalized), normalized))
                continue;

            if (definition.Risk == DjSettingRiskTier.Confirm)
            {
                if (definition.Key == "chat_learning_enabled" && normalized is false)
                    notices.Add(AppLanguage.T(
                        "关闭聊天学习会清除聊天印象和待归纳的内容。撤销只能恢复开关。",
                        "Turning off chat learning clears chat impressions and pending notes. Undo only restores the switch."));
                pending.Add(new ChatSettingActionItem(
                    definition.Key, DjSettingRiskTier.Confirm,
                    () => definition.Label, definition.Format,
                    definition.ReadCurrent(normalized), normalized));
                continue;
            }

            var result = await definition.Apply(normalized, cancellationToken).ConfigureAwait(false);
            if (result.Error is not null)
            {
                // 改不了的原因（比如「至少留一个音源」）原话带给听众
                if (!notices.Contains(result.Error))
                    notices.Add(result.Error);
                continue;
            }
            if (!result.Changed)
                continue;
            applied.Add(new ChatSettingActionItem(
                definition.Key, DjSettingRiskTier.Low,
                () => definition.Label, definition.Format,
                result.Previous, result.Applied ?? normalized, wasApplied: true));
        }

        // 认不出、没登记的项说不出具体原因，补一句通用的；别的项改不成的原因接在前面，不互相顶掉
        if (rejected)
        {
            notices.Add(AppLanguage.T(
                DjSettingUnsupportedNotice,
                "Some settings can't be changed from chat. Please change them on screen yourself."));
        }

        return new DjSettingExecutionOutcome(
            applied.Count > 0 ? new ChatSettingActionGroup(applied, ChatSettingGroupState.Applied) : null,
            pending.Count > 0 ? new ChatSettingActionGroup(pending, ChatSettingGroupState.PendingConfirm) : null,
            notices,
            volumeValueUnrecognized);
    }

    // 听众点了确认卡片上的「确认修改」
    public async Task ConfirmDjSettingGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default)
    {
        if (group is null || !group.CanConfirm)
            return;

        group.IsBusy = true;
        group.ErrorMessage = string.Empty;
        try
        {
            var registry = BuildDjSettingRegistry();
            var anyApplied = false;
            var errors = new List<string>();
            var blockSources = group.Items.Any(item => item.NewValue is ProviderToggleValue) &&
                ProviderToggleValue.WouldDisableAll(group.Items,
                    GetMusicSources().Where(source => source.Enabled).Select(source => source.Descriptor.Id));
            if (blockSources)
                errors.Add(AppLanguage.T("至少需要保留一个启用的音源。", "At least one music source must stay on."));
            foreach (var item in ProviderToggleValue.ExecutionOrder(group.Items))
            {
                if (blockSources && item.NewValue is ProviderToggleValue)
                    continue;
                if (item.NewValue is not { } target || !registry.TryGetValue(item.Key, out var definition))
                    continue;
                // 执行时现读旧值：提案挂着的这段时间里，听众可能已经在设置页改过
                var result = await definition.Apply(target, cancellationToken).ConfigureAwait(false);
                if (result.Error is not null)
                {
                    item.WasApplied = false;
                    errors.Add(result.Error);
                }
                else if (result.Changed)
                {
                    item.PreviousValue = result.Previous;
                    item.NewValue = result.Applied ?? target;
                    item.WasApplied = true;
                    anyApplied = true;
                }
                else
                {
                    item.WasApplied = false;
                }
            }

            if (errors.Count > 0)
                group.ErrorMessage = string.Join(AppLanguage.T("；", "; "), errors);
            if (anyApplied)
                group.State = ChatSettingGroupState.Applied;
            else if (errors.Count == 0)
                group.State = ChatSettingGroupState.Cancelled;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppendLog($"DJ setting confirm failed: {ex.GetType().Name}");
            group.ErrorMessage = AppLanguage.T("应用设置失败，请稍后重试。", "Failed to apply setting; please try again.");
        }
        finally
        {
            group.IsBusy = false;
        }
    }

    // 听众点了确认卡片上的「取消」：什么都不改
    public void CancelDjSettingGroup(ChatSettingActionGroup group)
    {
        if (group is null || !group.CanCancel)
            return;
        group.ErrorMessage = string.Empty;
        group.State = ChatSettingGroupState.Cancelled;
    }

    // 听众点了回执上的「撤销」：按执行时记下的旧值改回去
    public async Task RevertDjSettingGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default)
    {
        if (group is null || !group.CanRevert)
            return;

        group.IsBusy = true;
        group.ErrorMessage = string.Empty;
        try
        {
            var registry = BuildDjSettingRegistry();
            var errors = new List<string>();
            foreach (var item in ProviderToggleValue.ExecutionOrder(group.Items).Reverse())
            {
                if (!item.WasApplied || item.PreviousValue is not { } previous || !registry.TryGetValue(item.Key, out var definition))
                    continue;
                var result = await definition.Revert(previous, cancellationToken).ConfigureAwait(false);
                if (!result.Ok)
                {
                    errors.Add(result.Error ?? AppLanguage.T(
                        "撤销失败，请到设置里手动改回。", "Couldn't undo. Please change it back in Settings."));
                }
            }
            group.ErrorMessage = string.Join(AppLanguage.T("；", "; "), errors);
            if (errors.Count == 0)
                group.State = ChatSettingGroupState.Reverted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppendLog($"DJ setting revert failed: {ex.GetType().Name}");
            group.ErrorMessage = AppLanguage.T("撤销失败，请到设置里手动改回。", "Couldn't undo. Please change it back in Settings.");
        }
        finally
        {
            group.IsBusy = false;
        }
    }

    // 先落实对话里要改的设置，再决定这句回复读不读（关掉播报的那一句不该再念出来）。
    // 轻量模型常口头答应「已调好音量」却漏发设置块（或写了认不出的值）：DJ 回复里声称调过了，才从听众原话补执行
    // 系统媒体音量。没声称的不补——听众聊歌时的「声音大一点」「声音小一点」不是指令
    private async Task<DjSettingExecutionOutcome> ApplyDjSettingChangesAsync(DjChatReply reply, string? userText)
    {
        var outcome = reply.SettingBlockSeen
            ? await ProcessDjSettingRequestsAsync(reply.SettingChanges).ConfigureAwait(false)
            : DjSettingExecutionOutcome.Empty;

        var applied = outcome.AppliedGroup?.Items.ToList() ?? [];
        var notices = outcome.Notices;
        var fallbackApplied = false;
        if (applied.All(item => item.Key != "volume"))
        {
            var currentPct = MediaVolume.Percent;
            if (DjSettingValues.ShouldInferVolumeFallback(reply.DisplayText, userText, currentPct, out var inferredPct) &&
                MediaVolume.TrySetPercent(inferredPct))
            {
                applied.Add(VolumeReceipt(currentPct));
                fallbackApplied = true;
                NotifyUpdated();
            }
        }

        // 音量的值模型没写对：按听众原话补上了就不提，没补上要说明——接在别的项的原因后面，不互相顶掉
        if (outcome.VolumeValueUnrecognized && !fallbackApplied)
        {
            notices = [.. notices, AppLanguage.T(
                DjSettingUnsupportedNotice,
                "Some settings can't be changed from chat. Please change them on screen yourself.")];
        }

        return new DjSettingExecutionOutcome(
            applied.Count > 0 ? new ChatSettingActionGroup(applied, ChatSettingGroupState.Applied) : null,
            outcome.PendingConfirmGroup,
            notices);
    }

    // 系统按自己的档位取整：回执上写实际调到的那一档，撤销时回到原来的那一档
    private ChatSettingActionItem VolumeReceipt(int previousPct)
        => new("volume", DjSettingRiskTier.Low, () => AppLanguage.T("音量", "Volume"), FormatVolume,
            previousPct, MediaVolume.Percent, wasApplied: true);

    private static string FormatVolume(object? value) => $"{(int)value!}%";

    // 提示词「设置规则」里列给模型的条目：只列这个平台真能通过对话改的设置，分当场生效与要确认两类
    internal static string BuildDjSettingCatalog()
        => """
- Instant low-risk keys: volume (0-100 or "+15"/"-15"/"mute"/"max"), repeat_mode ("radio"|"list"|"single"|"none"), is_shuffled (bool), sleep_timer (1-180 minutes|"end_of_track"|"off"), tts_enabled (bool), podcast_playback_rate (0.75|1.0|1.25|1.5|1.75|2.0), theme_mode ("dark"|"light"|"system"), accent_palette (blue|violet|emerald|amber|winter), spectrum_style (bars|mirror|wave|particles|vfd|aurora|off), enable_starfield (bool), radio_sound_fx_enabled (bool).
- Confirm-required keys (the listener must tap Confirm below your reply before it takes effect; never claim it is done yet): character_id (host name), language ("zh"|"en"|"system"), listener_profile_enabled (bool), chat_learning_enabled (bool), music_source_policy ("coverage"|"stability"|"quality"), music_provider_enabled ({"provider":"id","enabled":bool}).
- Every other setting cannot be changed from chat on this platform: NEVER emit set_pref for it; politely direct the listener to change it on screen.
""";

    // 提示词里的「当前设置」：被问到某项现在的值时以此为准，每次对话现取
    internal string BuildDjSettingsSummary()
    {
        try
        {
            var enabledSources = string.Join(",", GetMusicSources()
                .Where(source => source.Enabled)
                .Select(source => source.Descriptor.Id));
            var hosts = string.Join("/", GetCharacters().Take(8).Select(character => character.DisplayName));
            var host = FindCharacterByNameOrId(CurrentCharacterIdOrDefault())?.DisplayName ?? string.Empty;
            return string.Format(
                CultureInfo.InvariantCulture,
                "volume={0}%, repeat_mode={1}, podcast_playback_rate={2:0.##}x, theme_mode={3}, accent_palette={4}, spectrum_style={5}, enable_starfield={6}, radio_sound_fx_enabled={7}, language={8}, listener_profile_enabled={9}, chat_learning_enabled={10}, music_source_policy={11}, host={12} (available: {13}), enabled_sources=[{14}], {15}",
                MediaVolume.Percent,
                Audio.RepeatMode,
                Audio.PodcastPlaybackRate,
                AndroidThemeModes.Resolve(SettingsStore.Current),
                SettingsStore.Current.AccentPalette,
                SettingsStore.Current.SpectrumStyle,
                BoolToken(SettingsStore.Current.StarfieldEnabled),
                BoolToken(SettingsStore.Current.RadioSoundFxEnabled),
                LanguageModes.Normalize(SettingsStore.Current.LanguageMode),
                BoolToken(SettingsStore.Current.ListeningProfileEnabled),
                BoolToken(SettingsStore.Current.ChatLearningEnabled),
                SourcePolicy switch { MusicSourcePolicy.Stability => "stability", MusicSourcePolicy.Quality => "quality", _ => "coverage" },
                host,
                hosts,
                enabledSources,
                DjSettingValues.DescribeCurrentValues(
                    SleepTimer.IsActive ? SleepTimer.Mode : SleepTimerMode.Disabled,
                    SleepTimer.RemainingTime,
                    Dj.TtsEnabled,
                    Audio.IsShuffled,
                    DjChatReplyParser.DefaultPlaySetSize));
        }
        catch (Exception ex)
        {
            AppendLog($"DJ settings summary unavailable: {ex.GetType().Name}");
            return string.Empty;
        }
    }

    private static string BoolToken(bool value) => value ? "true" : "false";

    public async Task SetTtsEnabledAsync(bool enabled)
    {
        SettingsStore.Current.TtsEnabled = enabled;
        Dj.SetTtsEnabled(enabled);
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    public async Task SetLanguageModeAsync(string mode)
    {
        SettingsStore.Current.LanguageMode = LanguageModes.Normalize(mode);
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        await Dispatcher.InvokeAsync(RefreshLanguage).ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    // 播客倍速设到某一档，记进设置，下次开播客还是这个速度
    public async Task SetPodcastPlaybackRateAsync(float rate)
    {
        Audio.SetPlaybackRate(rate);
        SettingsStore.Current.PodcastPlaybackRate = rate;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        NotifyUpdated();
    }
}
