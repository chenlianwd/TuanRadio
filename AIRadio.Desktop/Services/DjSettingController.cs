using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.ViewModels;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>
/// AI DJ 对话式设置白名单控制器（30 项白名单：21 项低风险直执可撤销 + 9 项中风险确认卡片）。
/// 所有 C 类敏感项（API Key、LLM 端点、代理、Ollama 运行时、音源账号/Cookies、局域网遥控、破坏性清空、人设 Prompt）
/// 均不注册，任何未注册或畸形请求一律硬拒绝。
/// </summary>
public sealed class DjSettingController : IDjSettingController
{
    public const int MaxChangesPerTurn = 3;

    private readonly MainWindowViewModel _main;
    private readonly SettingsViewModel _settings;
    private readonly PlayerViewModel _player;
    private readonly IAudioService _audio;
    private readonly ISleepTimerService _sleepTimer;
    private readonly ISceneModeService _sceneMode;
    private readonly IDJService _djService;

    private readonly Dictionary<string, SettingDefinition> _registry;

    public int CuratedSetSize => SettingsViewModel.NormalizeCuratedSetSize(_settings.CuratedSetSize);

    public DjSettingController(
        MainWindowViewModel main,
        SettingsViewModel settings,
        PlayerViewModel player,
        IAudioService audio,
        ISleepTimerService sleepTimer,
        ISceneModeService sceneMode,
        IDJService djService)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _audio = audio ?? throw new ArgumentNullException(nameof(audio));
        _sleepTimer = sleepTimer ?? throw new ArgumentNullException(nameof(sleepTimer));
        _sceneMode = sceneMode ?? throw new ArgumentNullException(nameof(sceneMode));
        _djService = djService ?? throw new ArgumentNullException(nameof(djService));

        _registry = BuildRegistry();
    }

    internal IReadOnlyCollection<string> RegisteredKeys => _registry.Keys;

    public string BuildContextSummary()
    {
        try
        {
            var volPct = VolumeToPercent(_player.Volume);
            var sleepStr = _sleepTimer.Mode switch
            {
                SleepTimerMode.EndOfTrack => "end_of_track",
                SleepTimerMode.Duration => $"{Math.Max(1, (int)Math.Ceiling(_sleepTimer.RemainingTime.TotalMinutes))}m",
                _ => "off"
            };
            var sceneStr = _sceneMode.CurrentMode switch
            {
                RadioSceneMode.Focus => "focus",
                RadioSceneMode.Sleep => "sleep",
                _ => "default"
            };
            var weatherCity = string.IsNullOrWhiteSpace(_settings.WeatherCity) ? "auto" : _settings.WeatherCity.Trim();
            var hostName = _main.SelectedCharacter?.DisplayName ?? _djService.DjName;
            var hostNames = string.Join("/", _main.Characters.ToArray().Take(8).Select(c => c.DisplayName));
            var prosody = GetCurrentCharacterProsody();
            var enabledSources = string.Join(",", _settings.MusicProviders.ToArray().Where(p => p.Enabled).Select(p => p.Id));

            return string.Format(
                CultureInfo.InvariantCulture,
                "volume={0}%, repeat_mode={1}, is_shuffled={2}, curated_set_size={3}, podcast_playback_rate={4:0.##}x, sleep_timer={5}, sleep_timer_close_app={6}, scene_mode={7}, tts_enabled={8}, speech_mix_mode={9}, radio_sound_fx_enabled={10}, dj_transition_interval={11}, theme_mode={12}, accent_palette={13}, spectrum_style={14}, enable_starfield={15}, show_lyrics_in_stage={16}, compact_mode={17}, compact_mode_topmost={18}, compact_show_lyrics={19}, weather_city={20}, language={21}, close_action={22}, listener_profile_enabled={23}, music_source_policy={24}, open_subsonic_quality={25}, host={26} (available: {27}), prosody=rate:{28:+#;-#;0}%/pitch:{29:+#;-#;0}Hz, enabled_sources=[{30}]",
                volPct,
                _audio.RepeatMode,
                BoolToken(_audio.IsShuffled),
                CuratedSetSize,
                _settings.PodcastPlaybackRate,
                sleepStr,
                BoolToken(_settings.SleepTimerCloseApp),
                sceneStr,
                BoolToken(_settings.TtsEnabled),
                _settings.SpeechMixMode,
                BoolToken(_settings.RadioSoundFxEnabled),
                _settings.DjTransitionInterval,
                _settings.SelectedThemeMode,
                _settings.SelectedAccentPalette,
                _settings.SelectedSpectrumStyle,
                BoolToken(_settings.EnableStarfield),
                BoolToken(_main.IsLyricsMode),
                BoolToken(_main.IsCompactMode),
                BoolToken(_settings.CompactModeTopmost),
                BoolToken(_settings.CompactShowLyrics),
                weatherCity,
                _settings.SelectedLanguage,
                _settings.CloseAction,
                BoolToken(_settings.ListenerProfileEnabled),
                _settings.SelectedMusicSourcePolicy,
                _settings.SelectedOpenSubsonicQuality,
                hostName,
                hostNames,
                prosody.RatePct,
                prosody.PitchHz,
                enabledSources);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to build DJ settings context summary");
            return string.Empty;
        }
    }

    public async Task<DjSettingExecutionOutcome> ProcessRequestsAsync(
        IReadOnlyList<DjSettingChangeRequest> requests,
        CancellationToken cancellationToken = default)
    {
        if (requests == null || requests.Count == 0)
            return DjSettingExecutionOutcome.Empty;

        // 保序去重（同键同轮取首个，最多 3 项），防止模型失控批量修改
        var uniqueRequests = new List<DjSettingChangeRequest>(MaxChangesPerTurn);
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var req in requests)
        {
            if (string.IsNullOrWhiteSpace(req.Key))
                continue;
            var normalizedKey = NormalizeKeyAlias(req.Key);
            if (!seenKeys.Add(normalizedKey))
                continue;
            uniqueRequests.Add(new DjSettingChangeRequest(normalizedKey, req.RawValue));
            if (uniqueRequests.Count >= MaxChangesPerTurn)
                break;
        }

        // 若同回合同时修改配色主题与频谱样式，保证先切主题再应用显式指定的频谱样式
        // （避免切入/切出冬日圣诞时的独立频谱默认切换覆盖掉用户同句指定的频谱目标）
        var spectrumIdx = uniqueRequests.FindIndex(r => string.Equals(r.Key, "spectrum_style", StringComparison.OrdinalIgnoreCase));
        var paletteIdx = uniqueRequests.FindIndex(r => string.Equals(r.Key, "accent_palette", StringComparison.OrdinalIgnoreCase));
        if (spectrumIdx >= 0 && paletteIdx > spectrumIdx)
        {
            var paletteReq = uniqueRequests[paletteIdx];
            uniqueRequests.RemoveAt(paletteIdx);
            uniqueRequests.Insert(spectrumIdx, paletteReq);
        }

        var appliedItems = new List<ChatSettingActionItem>();
        var pendingItems = new List<ChatSettingActionItem>();
        var notices = new List<string>();

        foreach (var req in uniqueRequests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_registry.TryGetValue(req.Key, out var def))
            {
                Log.Information("Rejected unregistered/forbidden DJ setting key: {Key}", req.Key);
                continue;
            }

            try
            {
                var prepared = await def.PrepareAsync(req.RawValue, cancellationToken);
                if (!prepared.IsValid)
                {
                    if (!string.IsNullOrWhiteSpace(prepared.NoticeMessage))
                        notices.Add(prepared.NoticeMessage);
                    continue;
                }

                if (prepared.IsNoOp)
                    continue;

                if (def.RiskTier == DjSettingRiskTier.Low)
                {
                    var applyResult = await def.ApplyAsync(prepared.NormalizedNewValue!, prepared.ContextPayload, cancellationToken);
                    if (!applyResult.Succeeded)
                    {
                        if (!string.IsNullOrWhiteSpace(applyResult.ErrorMessage))
                            notices.Add(applyResult.ErrorMessage);
                        continue;
                    }

                    if (!applyResult.Changed)
                        continue;

                    appliedItems.Add(new ChatSettingActionItem(
                        def.Key,
                        def.RiskTier,
                        def.LabelFactory,
                        def.ValueFormatter,
                        applyResult.PreviousValue,
                        applyResult.AppliedValue ?? prepared.NormalizedNewValue,
                        applyResult.RevertPayload,
                        wasApplied: true));
                }
                else
                {
                    pendingItems.Add(new ChatSettingActionItem(
                        def.Key,
                        def.RiskTier,
                        def.LabelFactory,
                        def.ValueFormatter,
                        prepared.CurrentValue,
                        prepared.NormalizedNewValue,
                        prepared.ContextPayload,
                        wasApplied: false));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to process DJ setting request for {Key}", req.Key);
            }
        }

        var appliedGroup = appliedItems.Count > 0
            ? new ChatSettingActionGroup(appliedItems, ChatSettingGroupState.Applied)
            : null;
        var pendingGroup = pendingItems.Count > 0
            ? new ChatSettingActionGroup(pendingItems, ChatSettingGroupState.PendingConfirm)
            : null;

        return new DjSettingExecutionOutcome(appliedGroup, pendingGroup, notices);
    }

    public async Task ConfirmGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default)
    {
        if (group == null || group.State != ChatSettingGroupState.PendingConfirm || group.IsBusy)
            return;

        group.IsBusy = true;
        group.ErrorMessage = string.Empty;
        try
        {
            var anyApplied = false;
            var errors = new List<string>();
            foreach (var item in group.Items)
            {
                if (!_registry.TryGetValue(item.Key, out var def))
                    continue;

                var result = await def.ApplyAsync(item.NewValue!, item.RevertPayload, cancellationToken);
                if (result.Succeeded)
                {
                    if (result.Changed)
                    {
                        item.PreviousValue = result.PreviousValue;
                        if (result.AppliedValue != null)
                            item.NewValue = result.AppliedValue;
                        item.RevertPayload = result.RevertPayload;
                        item.WasApplied = true;
                        anyApplied = true;
                    }
                    else
                    {
                        item.WasApplied = false;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                {
                    item.WasApplied = false;
                    errors.Add(result.ErrorMessage);
                }
            }

            if (errors.Count > 0)
                group.ErrorMessage = string.Join(AppLanguage.T("；", "; "), errors);

            if (anyApplied)
            {
                group.State = ChatSettingGroupState.Applied;
            }
            else if (errors.Count == 0)
            {
                // 期间用户已手动改成目标值（全部 no-op），直接收拢为已取消/无变更提示
                group.State = ChatSettingGroupState.Cancelled;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to confirm DJ setting group {Id}", group.Id);
            group.ErrorMessage = AppLanguage.T("应用设置失败，请稍后重试。", "Failed to apply setting; please try again.");
        }
        finally
        {
            group.IsBusy = false;
        }
    }

    public void CancelGroup(ChatSettingActionGroup group)
    {
        if (group == null || group.State != ChatSettingGroupState.PendingConfirm || group.IsBusy)
            return;

        group.ErrorMessage = string.Empty;
        group.State = ChatSettingGroupState.Cancelled;
    }

    public async Task RevertGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default)
    {
        if (group == null || group.State != ChatSettingGroupState.Applied || group.IsBusy)
            return;

        group.IsBusy = true;
        group.ErrorMessage = string.Empty;
        try
        {
            var errors = new List<string>();
            for (var i = group.Items.Count - 1; i >= 0; i--)
            {
                var item = group.Items[i];
                if (!item.WasApplied)
                    continue;
                if (!_registry.TryGetValue(item.Key, out var def))
                    continue;

                var ok = await def.RevertAsync(item.PreviousValue, item.RevertPayload, cancellationToken);
                if (!ok.Succeeded && !string.IsNullOrWhiteSpace(ok.ErrorMessage))
                    errors.Add(ok.ErrorMessage);
            }

            if (errors.Count > 0)
            {
                group.ErrorMessage = string.Join(AppLanguage.T("；", "; "), errors);
            }
            else
            {
                group.State = ChatSettingGroupState.Reverted;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to revert DJ setting group {Id}", group.Id);
            group.ErrorMessage = AppLanguage.T("撤销设置失败。", "Failed to revert setting.");
        }
        finally
        {
            group.IsBusy = false;
        }
    }

    // ---- 注册表构建（唯一白名单真相源） ----

    private Dictionary<string, SettingDefinition> BuildRegistry()
    {
        var list = new List<SettingDefinition>
        {
            // ========== A 类：低风险（21 项） ==========
            // 1. volume
            new(
                "volume",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("音量", "Volume"),
                v => v is int pct
                    ? (pct == 0 ? AppLanguage.T("静音 (0%)", "Muted (0%)") : $"{pct}%")
                    : string.Empty,
                (raw, _) =>
                {
                    var currentPct = VolumeToPercent(_player.Volume);
                    if (!TryParseVolumeTarget(raw, currentPct, out var targetPct))
                        return Task.FromResult(PrepareResult.Invalid());
                    return Task.FromResult(PrepareResult.Valid(currentPct, targetPct, currentPct == targetPct));
                },
                (newVal, _, _) =>
                {
                    var prevPct = VolumeToPercent(_player.Volume);
                    var targetPct = Math.Clamp((int)newVal, 0, 100);
                    if (prevPct == targetPct)
                        return Task.FromResult(ApplyResult.NoOp(prevPct));
                    _player.Volume = targetPct / 100f;
                    return Task.FromResult(ApplyResult.Success(prevPct, targetPct));
                },
                (prevVal, _, _) =>
                {
                    var prevPct = Math.Clamp(prevVal is int p ? p : 80, 0, 100);
                    _player.Volume = prevPct / 100f;
                    return Task.FromResult(RevertResult.Success());
                }),

            // 2. repeat_mode
            new(
                "repeat_mode",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("循环模式", "Repeat mode"),
                FormatRepeatMode,
                (raw, _) =>
                {
                    if (!TryParseRepeatMode(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = AudioService.NormalizeRepeatMode(_audio.RepeatMode);
                    return Task.FromResult(PrepareResult.Valid(current, target, string.Equals(current, target, StringComparison.Ordinal)));
                },
                (newVal, _, _) =>
                {
                    var prev = AudioService.NormalizeRepeatMode(_audio.RepeatMode);
                    var target = AudioService.NormalizeRepeatMode(newVal as string);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    ApplyRepeatMode(target);
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    ApplyRepeatMode(AudioService.NormalizeRepeatMode(prevVal as string));
                    return Task.FromResult(RevertResult.Success());
                }),

            // 3. is_shuffled
            new(
                "is_shuffled",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("随机播放", "Shuffle"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _audio.IsShuffled;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _audio.IsShuffled;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    ApplyShuffle(target);
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    ApplyShuffle(prevVal is true);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 4. curated_set_size
            new(
                "curated_set_size",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("默认编排首数", "Default set size"),
                v => v is int n ? AppLanguage.T($"{n} 首", $"{n} tracks") : string.Empty,
                (raw, _) =>
                {
                    if (!TryParseInt(raw, out var parsed))
                        return Task.FromResult(PrepareResult.Invalid());
                    var target = SettingsViewModel.NormalizeCuratedSetSize(parsed);
                    var current = CuratedSetSize;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = CuratedSetSize;
                    var target = SettingsViewModel.NormalizeCuratedSetSize((int)newVal);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.CuratedSetSize = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.CuratedSetSize = SettingsViewModel.NormalizeCuratedSetSize(prevVal is int p ? p : SettingsViewModel.DefaultCuratedSetSize);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 5. podcast_playback_rate
            new(
                "podcast_playback_rate",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("播客倍速", "Podcast speed"),
                v => v is float f ? PlayerViewModel.FormatPlaybackRate(f) : string.Empty,
                (raw, _) =>
                {
                    if (!TryParsePlaybackRate(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = AudioService.NormalizePlaybackRate(_settings.PodcastPlaybackRate);
                    return Task.FromResult(PrepareResult.Valid(current, target, Math.Abs(current - target) < 0.005f));
                },
                (newVal, _, _) =>
                {
                    var prev = AudioService.NormalizePlaybackRate(_settings.PodcastPlaybackRate);
                    var target = AudioService.NormalizePlaybackRate((float)newVal);
                    if (Math.Abs(prev - target) < 0.005f)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _player.SetPlaybackRate(target, notifyPersist: true);
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    var prev = prevVal is float f ? f : 1.0f;
                    _player.SetPlaybackRate(prev, notifyPersist: true);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 6. sleep_timer
            new(
                "sleep_timer",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("睡眠定时", "Sleep timer"),
                FormatSleepTimer,
                (raw, _) =>
                {
                    if (!TryParseSleepTimer(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = CaptureSleepTimerState();
                    var isNoOp = current.Mode == target.Mode &&
                                 (target.Mode != SleepTimerMode.Duration || current.Minutes == target.Minutes);
                    return Task.FromResult(PrepareResult.Valid(current, target, isNoOp));
                },
                (newVal, _, _) =>
                {
                    var prev = CaptureSleepTimerState();
                    var target = (SleepTimerSettingValue)newVal;
                    if (prev.Mode == target.Mode &&
                        (target.Mode != SleepTimerMode.Duration || prev.Minutes == target.Minutes))
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    ApplySleepTimer(target);
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    ApplySleepTimer(prevVal is SleepTimerSettingValue s ? s : new SleepTimerSettingValue(SleepTimerMode.Disabled, 0));
                    return Task.FromResult(RevertResult.Success());
                }),

            // 7. scene_mode
            new(
                "scene_mode",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("电台场景", "Radio scene"),
                FormatSceneMode,
                (raw, _) =>
                {
                    if (!TryParseSceneMode(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _sceneMode.IsFocusMode ? RadioSceneMode.Focus : RadioSceneMode.Default;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _sceneMode.IsFocusMode ? RadioSceneMode.Focus : RadioSceneMode.Default;
                    var target = (RadioSceneMode)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _sceneMode.SetManualMode(target == RadioSceneMode.Focus ? RadioSceneMode.Focus : null);
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    var prev = prevVal is RadioSceneMode m ? m : RadioSceneMode.Default;
                    _sceneMode.SetManualMode(prev == RadioSceneMode.Focus ? RadioSceneMode.Focus : null);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 8. favorite_current
            new(
                "favorite_current",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("当前歌曲收藏", "Current track favorite"),
                v => v is true ? AppLanguage.T("已收藏", "Favorited") : AppLanguage.T("未收藏", "Not favorited"),
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var currentTrack = _audio.CurrentTrack;
                    if (currentTrack == null || currentTrack.IsPodcastEpisode)
                    {
                        return Task.FromResult(PrepareResult.Invalid(AppLanguage.T(
                            "当前没有可收藏的在播歌曲。",
                            "There is no playable song on air to favorite right now.")));
                    }
                    var current = _main.IsCurrentFavorite;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var currentTrack = _audio.CurrentTrack;
                    if (currentTrack == null || currentTrack.IsPodcastEpisode)
                        return Task.FromResult(ApplyResult.Fail(AppLanguage.T("当前没有可收藏的在播歌曲。", "No current song to favorite.")));
                    var prev = _main.IsCurrentFavorite;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _main.SetCurrentFavoriteFromDj(target);
                    return Task.FromResult(ApplyResult.Success(prev, target, currentTrack));
                },
                (prevVal, payload, _) =>
                {
                    if (payload is Track track)
                        _main.SetTrackFavoriteFromDj(track, prevVal is true);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 9. tts_enabled
            new(
                "tts_enabled",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("DJ 语音播报", "DJ voice playback"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.TtsEnabled;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.TtsEnabled;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.TtsEnabled = target;
                    _djService.SetTtsEnabled(target);
                    if (!target)
                        _audio.StopTts();
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    var prev = prevVal is true;
                    _settings.TtsEnabled = prev;
                    _djService.SetTtsEnabled(prev);
                    if (!prev)
                        _audio.StopTts();
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 10. speech_mix_mode
            new(
                "speech_mix_mode",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("播报混音方式", "Voice mix mode"),
                FormatSpeechMixMode,
                (raw, _) =>
                {
                    if (!TryParseSpeechMixMode(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.SpeechMixMode == "pause" ? "pause" : "duck";
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.SpeechMixMode == "pause" ? "pause" : "duck";
                    var target = (string)newVal == "pause" ? "pause" : "duck";
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.SpeechMixMode = target;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.SpeechMixMode = prevVal as string == "pause" ? "pause" : "duck";
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 11. radio_sound_fx_enabled
            new(
                "radio_sound_fx_enabled",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("复古电台音效", "Retro radio sound FX"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.RadioSoundFxEnabled;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.RadioSoundFxEnabled;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.RadioSoundFxEnabled = target;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.RadioSoundFxEnabled = prevVal is true;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 12. dj_transition_interval
            new(
                "dj_transition_interval",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("自动串场频率", "DJ transition cadence"),
                FormatDjTransitionInterval,
                (raw, _) =>
                {
                    if (!TryParseDjTransitionInterval(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = SettingsViewModel.NormalizeDjTransitionInterval(_settings.DjTransitionInterval);
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = SettingsViewModel.NormalizeDjTransitionInterval(_settings.DjTransitionInterval);
                    var target = SettingsViewModel.NormalizeDjTransitionInterval((int)newVal);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.DjTransitionInterval = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.DjTransitionInterval = SettingsViewModel.NormalizeDjTransitionInterval(
                        prevVal is int p ? p : SettingsViewModel.DefaultDjTransitionInterval);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 13. theme_mode
            new(
                "theme_mode",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("外观模式", "Theme mode"),
                FormatThemeMode,
                (raw, _) =>
                {
                    if (!TryParseThemeMode(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = ThemeModes.Normalize(_settings.SelectedThemeMode);
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = ThemeModes.Normalize(_settings.SelectedThemeMode);
                    var target = ThemeModes.Normalize(newVal as string);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.SelectedThemeMode = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.SelectedThemeMode = ThemeModes.Normalize(prevVal as string);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 14. accent_palette
            new(
                "accent_palette",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("配色主题", "Color theme"),
                FormatAccentPalette,
                (raw, _) =>
                {
                    if (!TryParseAccentPalette(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = AccentPalettes.Normalize(_settings.SelectedAccentPalette);
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = AccentPalettes.Normalize(_settings.SelectedAccentPalette);
                    var target = AccentPalettes.Normalize(newVal as string);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.SelectedAccentPalette = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.SelectedAccentPalette = AccentPalettes.Normalize(prevVal as string);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 15. spectrum_style
            new(
                "spectrum_style",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("频谱样式", "Spectrum style"),
                FormatSpectrumStyle,
                (raw, _) =>
                {
                    if (!TryParseSpectrumStyle(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = NormalizeSpectrumStyle( _settings.SelectedSpectrumStyle );
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = NormalizeSpectrumStyle(_settings.SelectedSpectrumStyle);
                    var target = NormalizeSpectrumStyle(newVal as string);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.SelectedSpectrumStyle = target;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.SelectedSpectrumStyle = NormalizeSpectrumStyle(prevVal as string);
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 16. enable_starfield
            new(
                "enable_starfield",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("背景动效", "Backdrop effects"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.EnableStarfield;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.EnableStarfield;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.EnableStarfield = target;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.EnableStarfield = prevVal is true;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 17. show_lyrics_in_stage
            new(
                "show_lyrics_in_stage",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("舞台歌词", "Stage lyrics"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _main.IsLyricsMode;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target && _settings.ShowLyricsInStage == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _main.IsLyricsMode;
                    var target = (bool)newVal;
                    if (prev == target && _settings.ShowLyricsInStage == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _main.SetLyricsModeFromDj(target);
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _main.SetLyricsModeFromDj(prevVal is true);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 18. compact_mode
            new(
                "compact_mode",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("简洁模式", "Compact mode"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _main.IsCompactMode;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _main.IsCompactMode;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _main.SetCompactModeFromDj(target);
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _main.SetCompactModeFromDj(prevVal is true);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 19. compact_mode_topmost
            new(
                "compact_mode_topmost",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("简洁模式置顶", "Compact always-on-top"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.CompactModeTopmost;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.CompactModeTopmost;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.CompactModeTopmost = target;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.CompactModeTopmost = prevVal is true;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 20. compact_show_lyrics
            new(
                "compact_show_lyrics",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("简洁模式歌词", "Compact lyrics"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.CompactShowLyrics;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.CompactShowLyrics;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.CompactShowLyrics = target;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.CompactShowLyrics = prevVal is true;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 21. weather_city
            new(
                "weather_city",
                DjSettingRiskTier.Low,
                () => AppLanguage.T("天气城市", "Weather city"),
                v => string.IsNullOrWhiteSpace(v as string) ? AppLanguage.T("自动定位", "Auto-detect") : (string)v!,
                async (raw, ct) =>
                {
                    if (raw.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        return PrepareResult.Invalid();
                    var input = raw.ValueKind == JsonValueKind.Null ? string.Empty : (raw.GetString() ?? string.Empty).Trim();
                    var currentCity = (_settings.WeatherCity ?? string.Empty).Trim();

                    if (string.IsNullOrEmpty(input) ||
                        input.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                        input.Equals("ip", StringComparison.OrdinalIgnoreCase) ||
                        input == "自动" || input == "自动定位")
                    {
                        return PrepareResult.Valid(currentCity, string.Empty, currentCity.Length == 0);
                    }

                    var resolved = await _settings.ResolveWeatherCityForDjAsync(input, ct);
                    if (resolved == null)
                    {
                        return PrepareResult.Invalid(AppLanguage.T(
                            $"未找到城市「{input}」，天气设置未改动。",
                            $"Could not find city \"{input}\"; weather setting unchanged."));
                    }

                    var isNoOp = string.Equals(currentCity, resolved.Name, StringComparison.OrdinalIgnoreCase) &&
                                 _settings.WeatherLatitude is { } lat &&
                                 _settings.WeatherLongitude is { } lon &&
                                 Math.Abs(lat - resolved.Latitude) < 0.01 &&
                                 Math.Abs(lon - resolved.Longitude) < 0.01;
                    return PrepareResult.Valid(currentCity, resolved.Name, isNoOp, resolved);
                },
                (newVal, ctx, _) =>
                {
                    var prevSnapshot = new WeatherLocationSnapshot(
                        (_settings.WeatherCity ?? string.Empty).Trim(),
                        _settings.WeatherLatitude,
                        _settings.WeatherLongitude);
                    var targetName = newVal as string ?? string.Empty;
                    if (targetName.Length == 0)
                    {
                        if (prevSnapshot.City.Length == 0)
                            return Task.FromResult(ApplyResult.NoOp(prevSnapshot.City));
                        _settings.ApplyWeatherLocationFromDj(string.Empty, null, null);
                        return Task.FromResult(ApplyResult.Success(prevSnapshot.City, string.Empty, prevSnapshot));
                    }

                    var place = ctx as GeoPlace;
                    _settings.ApplyWeatherLocationFromDj(
                        place?.Name ?? targetName,
                        place?.Latitude,
                        place?.Longitude);
                    return Task.FromResult(ApplyResult.Success(prevSnapshot.City, place?.Name ?? targetName, prevSnapshot));
                },
                (_, payload, _) =>
                {
                    if (payload is WeatherLocationSnapshot prev)
                        _settings.ApplyWeatherLocationFromDj(prev.City, prev.Latitude, prev.Longitude);
                    else
                        _settings.ApplyWeatherLocationFromDj(string.Empty, null, null);
                    return Task.FromResult(RevertResult.Success());
                }),

            // ========== B 类：中风险（9 项，需确认卡片） ==========
            // 22. character_id
            new(
                "character_id",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("值班主播", "On-air host"),
                v => v is CharacterChoice c ? c.DisplayName : (v?.ToString() ?? string.Empty),
                (raw, _) =>
                {
                    if (raw.ValueKind != JsonValueKind.String)
                        return Task.FromResult(PrepareResult.Invalid());
                    var query = (raw.GetString() ?? string.Empty).Trim();
                    if (query.Length == 0)
                        return Task.FromResult(PrepareResult.Invalid());

                    var target = FindCharacter(query);
                    if (target == null)
                    {
                        return Task.FromResult(PrepareResult.Invalid(AppLanguage.T(
                            $"未找到主播「{query}」，请先确认主播名称。",
                            $"Host \"{query}\" was not found.")));
                    }

                    var current = _main.SelectedCharacter ?? _main.Characters.First();
                    var isNoOp = string.Equals(current.Id, target.Id, StringComparison.OrdinalIgnoreCase);
                    return Task.FromResult(PrepareResult.Valid(
                        new CharacterChoice(current.Id, current.DisplayName),
                        new CharacterChoice(target.Id, target.DisplayName),
                        isNoOp));
                },
                (newVal, _, _) =>
                {
                    var targetChoice = (CharacterChoice)newVal;
                    var target = _main.Characters.FirstOrDefault(c =>
                        string.Equals(c.Id, targetChoice.Id, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                        return Task.FromResult(ApplyResult.Fail(AppLanguage.T("目标主播已不存在。", "Target host is no longer available.")));

                    var current = _main.SelectedCharacter ?? _main.Characters.First();
                    if (string.Equals(current.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(ApplyResult.NoOp(new CharacterChoice(current.Id, current.DisplayName)));

                    var prevChoice = new CharacterChoice(current.Id, current.DisplayName);
                    _main.SwitchCharacterFromDj(target);
                    return Task.FromResult(ApplyResult.Success(prevChoice, new CharacterChoice(target.Id, target.DisplayName), prevChoice));
                },
                (prevVal, payload, _) =>
                {
                    var prevChoice = (payload as CharacterChoice) ?? (prevVal as CharacterChoice);
                    if (prevChoice == null)
                        return Task.FromResult(RevertResult.Success());
                    var prevChar = _main.Characters.FirstOrDefault(c =>
                        string.Equals(c.Id, prevChoice.Id, StringComparison.OrdinalIgnoreCase));
                    if (prevChar != null)
                        _main.SwitchCharacterFromDj(prevChar);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 23. character_edge_prosody
            new(
                "character_edge_prosody",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("主播语速与音调", "Host voice pace & pitch"),
                FormatVoiceProsody,
                (raw, _) =>
                {
                    var character = _main.SelectedCharacter;
                    if (character == null)
                        return Task.FromResult(PrepareResult.Invalid());

                    var current = GetCharacterProsody(character);
                    if (!TryParseVoiceProsody(raw, current, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var isNoOp = current.PitchHz == target.PitchHz && current.RatePct == target.RatePct;
                    return Task.FromResult(PrepareResult.Valid(current, target, isNoOp, character.Id));
                },
                (newVal, ctx, _) =>
                {
                    var character = _main.Characters.FirstOrDefault(c =>
                        string.Equals(c.Id, ctx as string, StringComparison.OrdinalIgnoreCase));
                    if (character == null)
                        return Task.FromResult(ApplyResult.Fail(AppLanguage.T("目标主播已不存在。", "Target host is no longer available.")));

                    var prev = GetCharacterProsody(character);
                    var target = (VoiceProsodySettingValue)newVal;
                    if (prev.PitchHz == target.PitchHz && prev.RatePct == target.RatePct)
                        return Task.FromResult(ApplyResult.NoOp(prev));

                    _settings.SetVoiceProsodyFromDj(character, target.PitchHz, target.RatePct);
                    if (_main.SelectedCharacter != null &&
                        string.Equals(_main.SelectedCharacter.Id, character.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        _djService.UpdateVoiceProsody(target.PitchHz, target.RatePct);
                    }
                    return Task.FromResult(ApplyResult.Success(prev, target, new VoiceProsodyRevertPayload(character.Id, prev.PitchHz, prev.RatePct)));
                },
                (_, payload, _) =>
                {
                    if (payload is VoiceProsodyRevertPayload rev)
                    {
                        var character = _main.Characters.FirstOrDefault(c =>
                            string.Equals(c.Id, rev.CharacterId, StringComparison.OrdinalIgnoreCase));
                        if (character != null)
                        {
                            _settings.SetVoiceProsodyFromDj(character, rev.PitchHz, rev.RatePct);
                            if (_main.SelectedCharacter != null &&
                                string.Equals(_main.SelectedCharacter.Id, character.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                _djService.UpdateVoiceProsody(rev.PitchHz, rev.RatePct);
                            }
                        }
                    }
                    return Task.FromResult(RevertResult.Success());
                }),

            // 24. language
            new(
                "language",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("界面语言", "Interface language"),
                v => v as string == "en" ? "English" : "中文",
                (raw, _) =>
                {
                    if (!TryParseLanguage(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.SelectedLanguage == "en" ? "en" : "zh";
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.SelectedLanguage == "en" ? "en" : "zh";
                    var target = (string)newVal == "en" ? "en" : "zh";
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.SelectedLanguage = target;
                    _settings.RequestUiStateSave();
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.SelectedLanguage = prevVal as string == "en" ? "en" : "zh";
                    _settings.RequestUiStateSave();
                    return Task.FromResult(RevertResult.Success());
                }),

            // 25. sleep_timer_close_app
            new(
                "sleep_timer_close_app",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("定时到期关闭软件", "Exit app on sleep timer"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _main.SleepTimerCloseAppOnExpiry;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _main.SleepTimerCloseAppOnExpiry;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _main.SleepTimerCloseAppOnExpiry = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _main.SleepTimerCloseAppOnExpiry = prevVal is true;
                    return Task.FromResult(RevertResult.Success());
                }),

            // 26. close_action
            new(
                "close_action",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("关闭窗口行为", "Window close action"),
                FormatCloseAction,
                (raw, _) =>
                {
                    if (!TryParseCloseAction(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = SettingsViewModel.NormalizeCloseAction(_settings.CloseAction);
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = SettingsViewModel.NormalizeCloseAction(_settings.CloseAction);
                    var target = SettingsViewModel.NormalizeCloseAction(newVal as string);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.CloseAction = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.CloseAction = SettingsViewModel.NormalizeCloseAction(prevVal as string);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 27. listener_profile_enabled
            new(
                "listener_profile_enabled",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("学习收听口味", "Learn listening taste"),
                FormatBool,
                (raw, _) =>
                {
                    if (!TryParseBool(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = _settings.ListenerProfileEnabled;
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = _settings.ListenerProfileEnabled;
                    var target = (bool)newVal;
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.ListenerProfileEnabled = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.ListenerProfileEnabled = prevVal is true;
                    return Task.FromResult(RevertResult.Success());
                }),

            // 28. music_source_policy
            new(
                "music_source_policy",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("音源路由策略", "Music source policy"),
                FormatMusicSourcePolicy,
                (raw, _) =>
                {
                    if (!TryParseMusicSourcePolicy(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = NormalizeMusicSourcePolicy(_settings.SelectedMusicSourcePolicy);
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = NormalizeMusicSourcePolicy(_settings.SelectedMusicSourcePolicy);
                    var target = NormalizeMusicSourcePolicy(newVal as string);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.SelectedMusicSourcePolicy = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.SelectedMusicSourcePolicy = NormalizeMusicSourcePolicy(prevVal as string);
                    return Task.FromResult(RevertResult.Success());
                }),

            // 29. music_provider_enabled
            new(
                "music_provider_enabled",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("音乐音源开关", "Music source"),
                v => v is ProviderToggleValue pv
                    ? $"{AppLanguage.MusicSourceName(pv.ProviderId)} ({FormatBool(pv.Enabled)})"
                    : string.Empty,
                (raw, _) =>
                {
                    if (!TryParseProviderToggle(raw, out var providerQuery, out var targetEnabled))
                        return Task.FromResult(PrepareResult.Invalid());

                    var matched = FindMusicProvider(providerQuery);
                    if (matched == null)
                    {
                        return Task.FromResult(PrepareResult.Invalid(AppLanguage.T(
                            $"未找到音源「{providerQuery}」。",
                            $"Music source \"{providerQuery}\" was not found.")));
                    }

                    if (!targetEnabled && matched.Enabled && _settings.MusicProviders.Count(p => p.Enabled) <= 1)
                    {
                        return Task.FromResult(PrepareResult.Invalid(AppLanguage.T(
                            "至少需要保留一个启用的音源，不能关闭最后一个音源。",
                            "At least one music source must remain enabled.")));
                    }

                    var current = new ProviderToggleValue(matched.Id, matched.Enabled);
                    var target = new ProviderToggleValue(matched.Id, targetEnabled);
                    return Task.FromResult(PrepareResult.Valid(current, target, matched.Enabled == targetEnabled));
                },
                async (newVal, _, _) =>
                {
                    var target = (ProviderToggleValue)newVal;
                    var (applied, prevEnabled, error) = await _settings.SetMusicProviderEnabledFromDjAsync(target.ProviderId, target.Enabled);
                    if (!string.IsNullOrWhiteSpace(error))
                        return ApplyResult.Fail(error);
                    var prev = new ProviderToggleValue(target.ProviderId, prevEnabled);
                    if (!applied)
                        return ApplyResult.NoOp(prev);
                    return ApplyResult.Success(prev, target, prev);
                },
                async (prevVal, payload, _) =>
                {
                    var prev = (payload as ProviderToggleValue) ?? (prevVal as ProviderToggleValue);
                    if (prev == null)
                        return RevertResult.Success();
                    var (_, _, error) = await _settings.SetMusicProviderEnabledFromDjAsync(prev.ProviderId, prev.Enabled);
                    return string.IsNullOrWhiteSpace(error) ? RevertResult.Success() : RevertResult.Fail(error);
                }),

            // 30. open_subsonic_quality
            new(
                "open_subsonic_quality",
                DjSettingRiskTier.Confirm,
                () => AppLanguage.T("OpenSubsonic 音质", "OpenSubsonic quality"),
                FormatOpenSubsonicQuality,
                (raw, _) =>
                {
                    if (!TryParseOpenSubsonicQuality(raw, out var target))
                        return Task.FromResult(PrepareResult.Invalid());
                    var current = NormalizeOpenSubsonicQuality(_settings.SelectedOpenSubsonicQuality);
                    return Task.FromResult(PrepareResult.Valid(current, target, current == target));
                },
                (newVal, _, _) =>
                {
                    var prev = NormalizeOpenSubsonicQuality(_settings.SelectedOpenSubsonicQuality);
                    var target = NormalizeOpenSubsonicQuality(newVal as string);
                    if (prev == target)
                        return Task.FromResult(ApplyResult.NoOp(prev));
                    _settings.SelectedOpenSubsonicQuality = target;
                    return Task.FromResult(ApplyResult.Success(prev, target));
                },
                (prevVal, _, _) =>
                {
                    _settings.SelectedOpenSubsonicQuality = NormalizeOpenSubsonicQuality(prevVal as string);
                    return Task.FromResult(RevertResult.Success());
                })
        };

        return list.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);
    }

    // ---- 内部应用与状态读取辅助 ----

    private void ApplyRepeatMode(string mode)
    {
        var normalized = AudioService.NormalizeRepeatMode(mode);
        _audio.SetRepeatMode(normalized);
        _player.SyncPlaybackModesFromService();
        _settings.RepeatMode = normalized;
        _settings.RequestUiStateSave();
    }

    private void ApplyShuffle(bool shuffled)
    {
        _audio.SetShuffle(shuffled);
        _player.SyncPlaybackModesFromService();
        _settings.IsShuffled = shuffled;
        _settings.RequestUiStateSave();
    }

    private SleepTimerSettingValue CaptureSleepTimerState()
    {
        return _sleepTimer.Mode switch
        {
            SleepTimerMode.EndOfTrack => new SleepTimerSettingValue(SleepTimerMode.EndOfTrack, 0),
            SleepTimerMode.Duration => new SleepTimerSettingValue(
                SleepTimerMode.Duration,
                Math.Clamp((int)Math.Ceiling(_sleepTimer.RemainingTime.TotalMinutes), 1, 180)),
            _ => new SleepTimerSettingValue(SleepTimerMode.Disabled, 0)
        };
    }

    private void ApplySleepTimer(SleepTimerSettingValue target)
    {
        switch (target.Mode)
        {
            case SleepTimerMode.EndOfTrack:
                _sleepTimer.StartEndOfTrackTimer();
                break;
            case SleepTimerMode.Duration:
                _sleepTimer.StartDurationTimer(TimeSpan.FromMinutes(Math.Clamp(target.Minutes, 1, 180)));
                break;
            default:
                _sleepTimer.CancelTimer();
                break;
        }
    }

    private CharacterProfile? FindCharacter(string query)
    {
        var trimmed = query.Trim();
        return _main.Characters.FirstOrDefault(c =>
            string.Equals(c.Id, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private MusicProviderOption? FindMusicProvider(string query)
    {
        var trimmed = query.Trim();
        var canonical = trimmed.ToLowerInvariant() switch
        {
            "网易" or "网易云" or "网易云音乐" or "netease cloud music" => "netease",
            "酷狗" or "酷狗音乐" or "kugou music" => "kugou",
            "酷我" or "酷我音乐" or "kuwo music" => "kuwo",
            "咪咕" or "咪咕音乐" or "migu music" => "migu",
            "本地" or "本地曲库" or "local library" => "local",
            "私有" or "私有曲库" or "subsonic" or "open subsonic" => "opensubsonic",
            "youtube music" => "youtube",
            _ => trimmed
        };

        return _settings.MusicProviders.FirstOrDefault(p =>
            string.Equals(p.Id, canonical, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private VoiceProsodySettingValue GetCurrentCharacterProsody()
        => _main.SelectedCharacter is { } c ? GetCharacterProsody(c) : new VoiceProsodySettingValue(0, 0);

    private VoiceProsodySettingValue GetCharacterProsody(CharacterProfile character)
    {
        if (character.IsCustom)
        {
            return new VoiceProsodySettingValue(
                CharacterTtsConfig.ClampEdgePitch(character.TtsConfig?.EdgePitchHz ?? 0),
                CharacterTtsConfig.ClampEdgeRate(character.TtsConfig?.EdgeRatePct ?? 0));
        }

        var (pitch, rate) = _settings.GetVoiceProsodyOverride(character.Id);
        return new VoiceProsodySettingValue(
            CharacterTtsConfig.ClampEdgePitch(pitch),
            CharacterTtsConfig.ClampEdgeRate(rate));
    }

    // ---- 归一化与别名折叠（容错本地 4B 小模型，同时严格收口到白名单值域） ----

    private static string NormalizeKeyAlias(string rawKey)
    {
        var key = rawKey.Trim().ToLowerInvariant();
        return key switch
        {
            "set_size" or "default_set_size" => "curated_set_size",
            "repeat" => "repeat_mode",
            "shuffle" => "is_shuffled",
            "tts" => "tts_enabled",
            "speech_mix" => "speech_mix_mode",
            "radio_fx" or "sound_fx" => "radio_sound_fx_enabled",
            "dj_interval" or "transition_interval" => "dj_transition_interval",
            "theme" => "theme_mode",
            "palette" or "color_theme" => "accent_palette",
            "spectrum" => "spectrum_style",
            "starfield" or "backdrop" => "enable_starfield",
            "lyrics" or "show_lyrics" => "show_lyrics_in_stage",
            "compact" => "compact_mode",
            "host" or "dj" or "character" => "character_id",
            "prosody" or "voice_prosody" => "character_edge_prosody",
            "podcast_rate" or "playback_rate" => "podcast_playback_rate",
            "favorite" => "favorite_current",
            _ => key
        };
    }

    private static int VolumeToPercent(float volume)
        => Math.Clamp((int)Math.Round(volume * 100f), 0, 100);

    private static bool TryParseVolumeTarget(JsonElement raw, int currentPct, out int targetPct)
    {
        targetPct = currentPct;
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var num) && double.IsFinite(num))
        {
            if (num > 0 && num < 1)
                targetPct = Math.Clamp((int)Math.Round(num * 100), 0, 100);
            else
                targetPct = Math.Clamp((int)Math.Round(num), 0, 100);
            return true;
        }

        if (raw.ValueKind != JsonValueKind.String)
            return false;

        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Length == 0)
            return false;

        if (s is "mute" or "muted" or "silent" or "静音")
        {
            targetPct = 0;
            return true;
        }
        if (s is "max" or "full" or "最大")
        {
            targetPct = 100;
            return true;
        }
        if (s is "up" or "louder" or "higher" or "increase" or "+")
        {
            targetPct = Math.Clamp(currentPct + 15, 0, 100);
            return true;
        }
        if (s is "down" or "quieter" or "lower" or "softer" or "decrease" or "-")
        {
            targetPct = Math.Clamp(currentPct - 15, 0, 100);
            return true;
        }

        var trimmedPct = s.EndsWith('%') ? s[..^1].Trim() : s;
        if ((trimmedPct.StartsWith('+') || trimmedPct.StartsWith('-')) &&
            int.TryParse(trimmedPct, NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta))
        {
            targetPct = Math.Clamp(currentPct + delta, 0, 100);
            return true;
        }

        if (double.TryParse(trimmedPct, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed))
        {
            targetPct = parsed > 0 && parsed < 1 && !s.EndsWith('%')
                ? Math.Clamp((int)Math.Round(parsed * 100), 0, 100)
                : Math.Clamp((int)Math.Round(parsed), 0, 100);
            return true;
        }

        return false;
    }

    private static bool TryParseBool(JsonElement raw, out bool value)
    {
        value = false;
        if (raw.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (raw.ValueKind == JsonValueKind.False) { value = false; return true; }
        if (raw.ValueKind == JsonValueKind.String)
        {
            var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (s is "true" or "on" or "yes" or "1" or "enable" or "enabled" or "开" or "开启")
            {
                value = true;
                return true;
            }
            if (s is "false" or "off" or "no" or "0" or "disable" or "disabled" or "关" or "关闭")
            {
                value = false;
                return true;
            }
        }
        return false;
    }

    private static bool TryParseInt(JsonElement raw, out int value)
    {
        value = 0;
        if (raw.ValueKind == JsonValueKind.Number)
        {
            if (raw.TryGetInt32(out value)) return true;
            if (raw.TryGetDouble(out var d) && double.IsFinite(d))
            {
                value = (int)Math.Round(d);
                return true;
            }
            return false;
        }
        if (raw.ValueKind == JsonValueKind.String)
        {
            var s = (raw.GetString() ?? string.Empty).Trim();
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
        return false;
    }

    private static bool TryParseRepeatMode(JsonElement raw, out string mode)
    {
        mode = "radio";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "radio" or "dj" or "电台" or "电台模式":
                mode = "radio"; return true;
            case "list" or "all" or "loop" or "repeat_all" or "列表循环":
                mode = "list"; return true;
            case "single" or "one" or "repeat_one" or "单曲循环":
                mode = "single"; return true;
            case "none" or "off" or "order" or "sequential" or "关闭循环" or "顺序播放":
                mode = "none"; return true;
            default:
                return false;
        }
    }

    private static bool TryParsePlaybackRate(JsonElement raw, out float rate)
    {
        rate = 1.0f;
        double parsed;
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out parsed) && double.IsFinite(parsed))
        {
            // ok
        }
        else if (raw.ValueKind == JsonValueKind.String)
        {
            var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (s is "normal" or "default" or "原速")
                parsed = 1.0;
            else
            {
                if (s.EndsWith('x')) s = s[..^1].Trim();
                if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) || !double.IsFinite(parsed))
                    return false;
            }
        }
        else
        {
            return false;
        }

        // 贴合最近标准播客倍速档位（0.75/1.0/1.25/1.5/1.75/2.0）
        var clamped = Math.Clamp((float)parsed, 0.75f, 2.0f);
        rate = PlayerViewModel.PodcastPlaybackRates
            .OrderBy(preset => Math.Abs(preset - clamped))
            .First();
        return true;
    }

    private static bool TryParseSleepTimer(JsonElement raw, out SleepTimerSettingValue value)
    {
        value = new SleepTimerSettingValue(SleepTimerMode.Disabled, 0);
        if (raw.ValueKind == JsonValueKind.False)
        {
            value = new SleepTimerSettingValue(SleepTimerMode.Disabled, 0);
            return true;
        }
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var mins) && double.IsFinite(mins))
        {
            var rounded = (int)Math.Round(mins);
            if (rounded <= 0)
            {
                value = new SleepTimerSettingValue(SleepTimerMode.Disabled, 0);
                return true;
            }
            value = new SleepTimerSettingValue(SleepTimerMode.Duration, Math.Clamp(rounded, 1, 180));
            return true;
        }
        if (raw.ValueKind != JsonValueKind.String)
            return false;

        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (s is "off" or "cancel" or "none" or "disabled" or "0" or "取消" or "关闭")
        {
            value = new SleepTimerSettingValue(SleepTimerMode.Disabled, 0);
            return true;
        }
        if (s is "end_of_track" or "track_end" or "after_track" or "current_track" or "end-of-track" or "播完当前" or "播完这首")
        {
            value = new SleepTimerSettingValue(SleepTimerMode.EndOfTrack, 0);
            return true;
        }

        var numStr = s.EndsWith("min", StringComparison.Ordinal) ? s[..^3].Trim()
            : s.EndsWith("m", StringComparison.Ordinal) ? s[..^1].Trim()
            : s.EndsWith("分钟", StringComparison.Ordinal) ? s[..^2].Trim()
            : s;
        if (int.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMins))
        {
            value = parsedMins <= 0
                ? new SleepTimerSettingValue(SleepTimerMode.Disabled, 0)
                : new SleepTimerSettingValue(SleepTimerMode.Duration, Math.Clamp(parsedMins, 1, 180));
            return true;
        }
        return false;
    }

    private static bool TryParseSceneMode(JsonElement raw, out RadioSceneMode mode)
    {
        mode = RadioSceneMode.Default;
        if (raw.ValueKind == JsonValueKind.True) { mode = RadioSceneMode.Focus; return true; }
        if (raw.ValueKind == JsonValueKind.False) { mode = RadioSceneMode.Default; return true; }
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (s is "focus" or "on" or "专注" or "专注模式")
        {
            mode = RadioSceneMode.Focus;
            return true;
        }
        if (s is "default" or "normal" or "off" or "none" or "默认" or "退出专注")
        {
            mode = RadioSceneMode.Default;
            return true;
        }
        return false;
    }

    private static bool TryParseSpeechMixMode(JsonElement raw, out string mode)
    {
        mode = "duck";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (s is "duck" or "lower" or "dim" or "压低" or "降低音量")
        {
            mode = "duck";
            return true;
        }
        if (s is "pause" or "stop" or "暂停" or "暂停音乐")
        {
            mode = "pause";
            return true;
        }
        return false;
    }

    private static bool TryParseDjTransitionInterval(JsonElement raw, out int interval)
    {
        interval = SettingsViewModel.DefaultDjTransitionInterval;
        if (TryParseInt(raw, out var n))
        {
            interval = SettingsViewModel.NormalizeDjTransitionInterval(n);
            return true;
        }
        if (raw.ValueKind == JsonValueKind.False)
        {
            interval = 0;
            return true;
        }
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "off" or "none" or "never" or "silent" or "关闭":
                interval = 0; return true;
            case "every" or "always" or "each" or "每首":
                interval = 1; return true;
            case "frequent" or "high" or "高频":
                interval = 2; return true;
            case "normal" or "default" or "medium" or "适中":
                interval = 4; return true;
            case "quiet" or "rare" or "low" or "安静" or "偶尔":
                interval = 8; return true;
            default:
                return false;
        }
    }

    private static bool TryParseThemeMode(JsonElement raw, out string mode)
    {
        mode = ThemeModes.Dark;
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "dark" or "night" or "深色" or "暗色":
                mode = ThemeModes.Dark; return true;
            case "light" or "day" or "浅色" or "亮色":
                mode = ThemeModes.Light; return true;
            case "system" or "auto" or "follow_system" or "跟随系统":
                mode = ThemeModes.System; return true;
            default:
                return false;
        }
    }

    private static bool TryParseAccentPalette(JsonElement raw, out string palette)
    {
        palette = AccentPalettes.MintId;
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "mint" or "green" or "default" or "薄荷" or "薄荷绿":
                palette = AccentPalettes.MintId; return true;
            case "amber" or "warm" or "gold" or "琥珀" or "暖琥珀":
                palette = AccentPalettes.AmberId; return true;
            case "synthwave" or "purple" or "neon" or "蒸汽波" or "蒸汽波紫":
                palette = AccentPalettes.SynthwaveId; return true;
            case "ice" or "blue" or "ice_blue" or "冰蓝":
                palette = AccentPalettes.IceId; return true;
            case "winter" or "christmas" or "xmas" or "snow" or "冬日" or "圣诞" or "冬日圣诞":
                palette = AccentPalettes.WinterId; return true;
            default:
                return false;
        }
    }

    private static bool TryParseSpectrumStyle(JsonElement raw, out string style)
    {
        style = "bars";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "bars" or "classic" or "bar" or "柱状" or "经典柱状":
                style = "bars"; return true;
            case "mirror" or "pulse" or "镜像" or "镜像脉冲":
                style = "mirror"; return true;
            case "wave" or "neon" or "waveform" or "波形" or "霓虹波形":
                style = "wave"; return true;
            case "particles" or "stars" or "particle" or "粒子" or "星点粒子":
                style = "particles"; return true;
            case "vfd" or "retro" or "复古荧光":
                style = "vfd"; return true;
            case "vu" or "analog" or "analog_vu" or "模拟 vu" or "vu表" or "模拟vu表":
                style = "vu"; return true;
            case "crt" or "scope" or "oscilloscope" or "示波器" or "crt示波器":
                style = "crt"; return true;
            case "aurora" or "glow" or "ribbon" or "winter" or "极光" or "极光微澜" or "微光" or "冬日微光":
                style = "aurora"; return true;
            case "off" or "none" or "close" or "hide" or "disable" or "关闭" or "关" or "隐藏":
                style = "off"; return true;
            default:
                return false;
        }
    }

    private static bool TryParseVoiceProsody(
        JsonElement raw,
        VoiceProsodySettingValue current,
        out VoiceProsodySettingValue target)
    {
        target = current;
        if (raw.ValueKind != JsonValueKind.Object)
            return false;

        var hasAny = false;
        var pitch = current.PitchHz;
        var rate = current.RatePct;

        foreach (var propName in new[] { "pitch_hz", "pitch" })
        {
            if (raw.TryGetProperty(propName, out var pitchEl) && TryParseInt(pitchEl, out var parsedPitch))
            {
                pitch = CharacterTtsConfig.ClampEdgePitch(parsedPitch);
                hasAny = true;
                break;
            }
        }

        foreach (var propName in new[] { "rate_pct", "rate", "speed" })
        {
            if (raw.TryGetProperty(propName, out var rateEl) && TryParseInt(rateEl, out var parsedRate))
            {
                rate = CharacterTtsConfig.ClampEdgeRate(parsedRate);
                hasAny = true;
                break;
            }
        }

        if (!hasAny)
            return false;

        target = new VoiceProsodySettingValue(pitch, rate);
        return true;
    }

    private static bool TryParseLanguage(JsonElement raw, out string lang)
    {
        lang = "zh";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (s is "zh" or "zh-cn" or "cn" or "chinese" or "中文")
        {
            lang = "zh";
            return true;
        }
        if (s is "en" or "en-us" or "english" or "英文" or "英语")
        {
            lang = "en";
            return true;
        }
        return false;
    }

    private static bool TryParseCloseAction(JsonElement raw, out string action)
    {
        action = "tray";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "tray" or "minimize" or "hide" or "托盘":
                action = "tray"; return true;
            case "exit" or "quit" or "close" or "退出":
                action = "exit"; return true;
            case "ask" or "prompt" or "询问":
                action = "ask"; return true;
            default:
                return false;
        }
    }

    private static bool TryParseMusicSourcePolicy(JsonElement raw, out string policy)
    {
        policy = "coverage";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "coverage" or "覆盖" or "覆盖优先":
                policy = "coverage"; return true;
            case "stability" or "stable" or "稳定" or "稳定优先":
                policy = "stability"; return true;
            case "quality" or "hq" or "lossless" or "音质" or "音质优先":
                policy = "quality"; return true;
            default:
                return false;
        }
    }

    private static bool TryParseProviderToggle(JsonElement raw, out string provider, out bool enabled)
    {
        provider = string.Empty;
        enabled = true;
        if (raw.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var prop in new[] { "provider", "id", "source" })
        {
            if (raw.TryGetProperty(prop, out var pEl) && pEl.ValueKind == JsonValueKind.String)
            {
                var p = (pEl.GetString() ?? string.Empty).Trim();
                if (p.Length > 0)
                {
                    provider = p;
                    break;
                }
            }
        }
        if (provider.Length == 0)
            return false;

        if (!raw.TryGetProperty("enabled", out var enEl) || !TryParseBool(enEl, out enabled))
            return false;

        return true;
    }

    private static bool TryParseOpenSubsonicQuality(JsonElement raw, out string quality)
    {
        quality = "auto";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "auto" or "automatic" or "自动":
                quality = "auto"; return true;
            case "original" or "raw" or "lossless" or "原始" or "原始音质":
                quality = "original"; return true;
            case "data-saver" or "data_saver" or "saver" or "low" or "128" or "省流量":
                quality = "data-saver"; return true;
            default:
                return false;
        }
    }

    private static string NormalizeSpectrumStyle(string? style) => style?.ToLowerInvariant() switch
    {
        "mirror" or "wave" or "particles" or "vfd" or "vu" or "crt" or "aurora" or "off" => style.ToLowerInvariant(),
        _ => "bars"
    };

    private static string NormalizeMusicSourcePolicy(string? policy)
        => policy is "stability" or "quality" ? policy : "coverage";

    private static string NormalizeOpenSubsonicQuality(string? quality)
        => quality is "original" or "data-saver" ? quality : "auto";

    private static string BoolToken(bool value) => value ? "on" : "off";

    // ---- 本地化值展示格式化 ----

    private static string FormatBool(object? value)
        => value is true ? AppLanguage.T("开", "On") : AppLanguage.T("关", "Off");

    private static string FormatRepeatMode(object? value) => (value as string) switch
    {
        "list" => AppLanguage.T("列表循环", "Repeat all"),
        "single" => AppLanguage.T("单曲循环", "Repeat one"),
        "none" => AppLanguage.T("关闭循环", "Repeat off"),
        _ => AppLanguage.T("电台模式", "Radio mode")
    };

    private static string FormatSleepTimer(object? value) => value is SleepTimerSettingValue s
        ? s.Mode switch
        {
            SleepTimerMode.EndOfTrack => AppLanguage.T("播完本首停止", "Stop after track"),
            SleepTimerMode.Duration => AppLanguage.T($"{s.Minutes} 分钟", $"{s.Minutes} min"),
            _ => AppLanguage.T("关闭", "Off")
        }
        : AppLanguage.T("关闭", "Off");

    private static string FormatSceneMode(object? value) => value is RadioSceneMode m && m == RadioSceneMode.Focus
        ? AppLanguage.T("专注模式", "Focus mode")
        : AppLanguage.T("常规模式", "Default");

    private static string FormatSpeechMixMode(object? value) => value as string == "pause"
        ? AppLanguage.T("说话时暂停音乐", "Pause music")
        : AppLanguage.T("说话时压低音量", "Duck volume");

    private static string FormatDjTransitionInterval(object? value) => value is int n
        ? n switch
        {
            0 => AppLanguage.T("关闭自动串场", "Off"),
            1 => AppLanguage.T("每首都串场", "Every track"),
            _ => AppLanguage.T($"每 {n} 首", $"Every {n} tracks")
        }
        : string.Empty;

    private static string FormatThemeMode(object? value) => ThemeModes.Normalize(value as string) switch
    {
        ThemeModes.Light => AppLanguage.T("浅色", "Light"),
        ThemeModes.System => AppLanguage.T("跟随系统", "Follow system"),
        _ => AppLanguage.T("深色", "Dark")
    };

    private static string FormatAccentPalette(object? value) => AccentPalettes.Normalize(value as string) switch
    {
        AccentPalettes.AmberId => AppLanguage.T("暖琥珀", "Amber"),
        AccentPalettes.SynthwaveId => AppLanguage.T("蒸汽波紫", "Synthwave"),
        AccentPalettes.IceId => AppLanguage.T("冰蓝", "Ice Blue"),
        AccentPalettes.WinterId => AppLanguage.T("冬日圣诞", "Winter Christmas"),
        _ => AppLanguage.T("薄荷绿", "Mint")
    };

    private static string FormatSpectrumStyle(object? value) => NormalizeSpectrumStyle(value as string) switch
    {
        "mirror" => AppLanguage.T("镜像脉冲", "Mirrored pulse"),
        "wave" => AppLanguage.T("霓虹波形", "Neon wave"),
        "particles" => AppLanguage.T("星点粒子", "Star particles"),
        "vfd" => AppLanguage.T("复古荧光", "Retro VFD"),
        "vu" => AppLanguage.T("模拟 VU 表", "Analog VU"),
        "crt" => AppLanguage.T("CRT 示波器", "CRT scope"),
        "aurora" => AppLanguage.T("极光微澜", "Aurora glow"),
        "off" => AppLanguage.T("关闭", "Off"),
        _ => AppLanguage.T("经典柱状", "Classic bars")
    };

    private static string FormatCloseAction(object? value) => SettingsViewModel.NormalizeCloseAction(value as string) switch
    {
        "exit" => AppLanguage.T("退出软件", "Exit"),
        "ask" => AppLanguage.T("每次询问", "Ask every time"),
        _ => AppLanguage.T("最小化到托盘", "Minimize to tray")
    };

    private static string FormatMusicSourcePolicy(object? value) => NormalizeMusicSourcePolicy(value as string) switch
    {
        "stability" => AppLanguage.T("稳定优先", "Stability first"),
        "quality" => AppLanguage.T("音质优先", "Quality first"),
        _ => AppLanguage.T("覆盖优先", "Coverage first")
    };

    private static string FormatOpenSubsonicQuality(object? value) => NormalizeOpenSubsonicQuality(value as string) switch
    {
        "original" => AppLanguage.T("原始音质", "Original"),
        "data-saver" => AppLanguage.T("省流量", "Data saver"),
        _ => AppLanguage.T("自动", "Automatic")
    };

    private static string FormatVoiceProsody(object? value)
    {
        if (value is not VoiceProsodySettingValue p)
            return string.Empty;
        var rateStr = p.RatePct == 0 ? "0%" : $"{p.RatePct:+#;-#}%";
        var pitchStr = p.PitchHz == 0 ? "0Hz" : $"{p.PitchHz:+#;-#}Hz";
        return AppLanguage.T($"语速 {rateStr} / 音调 {pitchStr}", $"Rate {rateStr} / Pitch {pitchStr}");
    }

    // ---- 内部值对象与定义 ----

    private sealed record SleepTimerSettingValue(SleepTimerMode Mode, int Minutes);
    private sealed record WeatherLocationSnapshot(string City, double? Latitude, double? Longitude);
    private sealed record CharacterChoice(string Id, string DisplayName);
    private sealed record VoiceProsodySettingValue(int PitchHz, int RatePct);
    private sealed record VoiceProsodyRevertPayload(string CharacterId, int PitchHz, int RatePct);
    private sealed record ProviderToggleValue(string ProviderId, bool Enabled);

    private sealed record PrepareResult(
        bool IsValid,
        bool IsNoOp,
        object? CurrentValue,
        object? NormalizedNewValue,
        object? ContextPayload,
        string? NoticeMessage)
    {
        public static PrepareResult Invalid(string? notice = null)
            => new(false, false, null, null, null, notice);

        public static PrepareResult Valid(object? current, object? normalized, bool isNoOp, object? context = null)
            => new(true, isNoOp, current, normalized, context, null);
    }

    private sealed record ApplyResult(
        bool Succeeded,
        bool Changed,
        object? PreviousValue,
        object? AppliedValue,
        object? RevertPayload,
        string? ErrorMessage)
    {
        public static ApplyResult NoOp(object? prev)
            => new(true, false, prev, prev, null, null);

        public static ApplyResult Success(object? prev, object? applied, object? revertPayload = null)
            => new(true, true, prev, applied, revertPayload, null);

        public static ApplyResult Fail(string error)
            => new(false, false, null, null, null, error);
    }

    private sealed record RevertResult(bool Succeeded, string? ErrorMessage)
    {
        public static RevertResult Success() => new(true, null);
        public static RevertResult Fail(string error) => new(false, error);
    }

    private sealed record SettingDefinition(
        string Key,
        DjSettingRiskTier RiskTier,
        Func<string> LabelFactory,
        Func<object?, string> ValueFormatter,
        Func<JsonElement, CancellationToken, Task<PrepareResult>> PrepareAsync,
        Func<object, object?, CancellationToken, Task<ApplyResult>> ApplyAsync,
        Func<object?, object?, CancellationToken, Task<RevertResult>> RevertAsync);
}
