using System;
using System.Globalization;
using System.Text.Json;

namespace AIRadio.Desktop.Services;

/// <summary>睡眠定时的目标状态：关闭、播完当前曲停止，或倒计时若干分钟（1..180）。</summary>
public sealed record DjSleepTimerValue(SleepTimerMode Mode, int Minutes);

/// <summary>
/// 认模型给出的设置取值。两个平台共用同一套写法：小模型会把布尔写成 "on"/"开启"，
/// 把时长写成 "30m"/"30分钟"，键名也会走样（"shuffle"、"tts"）。
/// </summary>
public static class DjSettingValues
{
    /// <summary>把模型写出的别名归到正式键名，并转小写；不认识的键原样转小写返回。</summary>
    public static string NormalizeKey(string rawKey)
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

    /// <summary>认 JSON 的 true/false，也认 "on"/"off"/"开启"/"关闭" 这类写法；不认识的返回 false。</summary>
    public static bool TryParseBool(JsonElement raw, out bool value)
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

    /// <summary>数值按分钟算，字符串可以带 min、m 或「分钟」后缀；不认识的写法返回 false。</summary>
    public static bool TryParseSleepTimer(JsonElement raw, out DjSleepTimerValue value)
    {
        value = new DjSleepTimerValue(SleepTimerMode.Disabled, 0);
        if (raw.ValueKind == JsonValueKind.False)
        {
            value = new DjSleepTimerValue(SleepTimerMode.Disabled, 0);
            return true;
        }
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var mins) && double.IsFinite(mins))
        {
            var rounded = (int)Math.Round(mins);
            if (rounded <= 0)
            {
                value = new DjSleepTimerValue(SleepTimerMode.Disabled, 0);
                return true;
            }
            value = new DjSleepTimerValue(SleepTimerMode.Duration, Math.Clamp(rounded, 1, 180));
            return true;
        }
        if (raw.ValueKind != JsonValueKind.String)
            return false;

        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (s is "off" or "cancel" or "none" or "disabled" or "0" or "取消" or "关闭")
        {
            value = new DjSleepTimerValue(SleepTimerMode.Disabled, 0);
            return true;
        }
        if (s is "end_of_track" or "track_end" or "after_track" or "current_track" or "end-of-track" or "播完当前" or "播完这首")
        {
            value = new DjSleepTimerValue(SleepTimerMode.EndOfTrack, 0);
            return true;
        }

        var numStr = s.EndsWith("min", StringComparison.Ordinal) ? s[..^3].Trim()
            : s.EndsWith("m", StringComparison.Ordinal) ? s[..^1].Trim()
            : s.EndsWith("分钟", StringComparison.Ordinal) ? s[..^2].Trim()
            : s;
        if (int.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMins))
        {
            value = parsedMins <= 0
                ? new DjSleepTimerValue(SleepTimerMode.Disabled, 0)
                : new DjSleepTimerValue(SleepTimerMode.Duration, Math.Clamp(parsedMins, 1, 180));
            return true;
        }
        return false;
    }

    /// <summary>把几项设置的当前值写成提示词里的设置摘要，键与取值的写法和清单里教给模型的一致。</summary>
    public static string DescribeCurrentValues(
        SleepTimerMode sleepTimerMode,
        TimeSpan sleepTimerRemaining,
        bool ttsEnabled,
        bool shuffled,
        int defaultSetCount)
    {
        var sleepTimer = sleepTimerMode switch
        {
            SleepTimerMode.EndOfTrack => "end_of_track",
            SleepTimerMode.Duration => $"{Math.Clamp((int)Math.Ceiling(sleepTimerRemaining.TotalMinutes), 1, 180)}m",
            _ => "off",
        };
        return $"sleep_timer={sleepTimer}, tts_enabled={(ttsEnabled ? "true" : "false")}, " +
               $"is_shuffled={(shuffled ? "true" : "false")}, curated_set_size={defaultSetCount}";
    }
}
