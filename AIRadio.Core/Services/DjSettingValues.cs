using System;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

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
            "vol" or "sound" or "loudness" or "音量" => "volume",
            "set_size" or "default_set_size" => "curated_set_size",
            "repeat" or "loop" or "loop_mode" => "repeat_mode",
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

    /// <summary>解析音量目标（支持 0..100、0..1 小数、+15/-15、up/down/mute/max 及中文表达）。</summary>
    public static bool TryParseVolumeTarget(JsonElement raw, int currentPct, out int targetPct)
    {
        currentPct = Math.Clamp(currentPct, 0, 100);
        targetPct = currentPct;
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var num) && double.IsFinite(num))
        {
            targetPct = num > 0 && num < 1
                ? Math.Clamp((int)Math.Round(num * 100), 0, 100)
                : Math.Clamp((int)Math.Round(num), 0, 100);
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
        if (s is "max" or "full" or "最大" or "最大音量")
        {
            targetPct = 100;
            return true;
        }
        if (s is "up" or "louder" or "higher" or "increase" or "+" or "大一点" or "调大" or "大声点" or "声音大点")
        {
            targetPct = Math.Clamp(currentPct + 15, 0, 100);
            return true;
        }
        if (s is "down" or "quieter" or "lower" or "softer" or "decrease" or "-" or "小一点" or "调小" or "小声点" or "声音小点")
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

    /// <summary>把目标百分比映射到 Android 离散媒体音量档位（如 0..15），确保微调至少移动 1 档。</summary>
    public static int ComputeTargetStreamIndex(int currentIndex, int maxIndex, int currentPct, int targetPct)
    {
        if (maxIndex <= 0)
            return 0;
        currentIndex = Math.Clamp(currentIndex, 0, maxIndex);
        targetPct = Math.Clamp(targetPct, 0, 100);
        if (targetPct == 0)
            return 0;
        if (targetPct == 100)
            return maxIndex;

        var computed = Math.Clamp((int)Math.Round(targetPct * maxIndex / 100.0), 0, maxIndex);
        if (targetPct > currentPct && computed == currentIndex && currentIndex < maxIndex)
            return currentIndex + 1;
        if (targetPct < currentPct && computed == currentIndex && currentIndex > 0)
            return currentIndex - 1;
        return computed;
    }

    /// <summary>
    /// 兜底识别听众原话里明确的音量调整请求（解决 glm-4-flash 等轻量模型口头答应「已调好音量」却漏发 set_pref 控制块的问题）。
    /// 严格区分相对增减与绝对百分比，并对歌名、疑问句、非指令闲聊和否定句返回 false。
    /// </summary>
    public static bool TryInferVolumeChange(string? userText, int currentPct, out int targetPct)
    {
        currentPct = Math.Clamp(currentPct, 0, 100);
        targetPct = currentPct;
        var text = (userText ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > 80)
            return false;

        var lower = text.ToLowerInvariant();
        if (lower.Contains("不要") || lower.Contains("别") || lower.Contains("不用") || lower.Contains("不必")
            || lower.Contains("don't") || lower.Contains("do not"))
            return false;
        if (lower.Contains("多少") || lower.Contains("多大") || lower.Contains("what is") || lower.Contains("what's") || lower.Contains("how loud"))
            return false;

        var hasVolumeWord = lower.Contains("音量") || lower.Contains("声音") || lower.Contains("volume") || lower.Contains("vol ");

        // 带书名号或以点歌动词开头且未显式提音量词时，视为点歌/聊歌而非调音量（避免《大声说爱我》等误触）
        if (!hasVolumeWord && (text.Contains('《') || text.Contains('》')
            || lower.StartsWith("放一首", StringComparison.Ordinal)
            || lower.StartsWith("来一首", StringComparison.Ordinal)
            || lower.StartsWith("点一首", StringComparison.Ordinal)
            || lower.StartsWith("播放", StringComparison.Ordinal)
            || lower.StartsWith("我想听", StringComparison.Ordinal)
            || lower.StartsWith("play ", StringComparison.Ordinal)))
            return false;

        if (lower is "静音" or "mute"
            || (hasVolumeWord && (lower.Contains("静音") || lower.Contains("关掉") || lower.Contains("归零") || lower.Contains("mute"))))
        {
            targetPct = 0;
            return true;
        }
        if (hasVolumeWord && (lower.Contains("最大") || lower.Contains("拉满") || lower.Contains("开到顶") || lower.Contains("max") || lower.Contains("full")))
        {
            targetPct = 100;
            return true;
        }

        if (hasVolumeWord)
        {
            // 先匹配相对增减幅度（如「把音量调大20%」「音量加10」「volume -15%」「volume up 10%」），避免被绝对值正则误吸成 20%
            var relUp = Regex.Match(lower, @"(?:调大|加大|放大|调高|提高|升高|增加|加|\+|\b(?:up|raise|increase))\s*(\d{1,3})\s*%?");
            if (relUp.Success && int.TryParse(relUp.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upDelta))
            {
                targetPct = Math.Clamp(currentPct + upDelta, 0, 100);
                return true;
            }

            var relDown = Regex.Match(lower, @"(?:调小|减小|调低|降低|减少|减|-|\b(?:down|lower|decrease))\s*(\d{1,3})\s*%?");
            if (relDown.Success && int.TryParse(relDown.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var downDelta))
            {
                targetPct = Math.Clamp(currentPct - downDelta, 0, 100);
                return true;
            }

            if (lower.Contains("一半") && (lower.Contains("调") || lower.Contains("设") || lower.Contains("改") || lower.Contains("开")))
            {
                targetPct = 50;
                return true;
            }

            // 绝对数值要求带明确设置动词，或整句是简短直接指令（如「音量50%」「volume 75」），避免「现在音量50%刚刚好」误触
            var absMatch = Regex.Match(lower, @"(?:调到|调成|设为|设置为|改成|开到|\bset(?:\s+the)?\s+volume\s+to|\bvolume\s+to|\bto|\bat)\s*[:：=]?\s*(\d{1,3})\s*%?");
            if (!absMatch.Success)
                absMatch = Regex.Match(lower, @"^(?:volume|vol|音量|声音)\s*[:：=]?\s*(\d{1,3})\s*%?$");
            if (absMatch.Success && int.TryParse(absMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pct))
            {
                targetPct = Math.Clamp(pct, 0, 100);
                return true;
            }
        }

        var wantsLouder = lower is "louder" or "大声点" or "大声一点" or "大点声"
            || lower.Contains("大声点") || lower.Contains("大声一点") || lower.Contains("大点声")
            || lower.Contains("调大声") || lower.Contains("调大一点") || lower.Contains("调高一点")
            || lower.Contains("volume up") || lower.Contains("turn up the volume") || lower.Contains("turn the volume up")
            || (hasVolumeWord && (lower.Contains("调大") || lower.Contains("加大") || lower.Contains("放大")
                || lower.Contains("调高") || lower.Contains("提高") || lower.Contains("升高")
                || lower.Contains("大一点") || lower.Contains("大点") || lower.Contains("高一点") || lower.Contains("高点")
                || lower.Contains("太小") || lower.Contains("听不清") || lower.Contains("听不见")
                || lower.Contains("louder") || lower.Contains("up") || lower.Contains("higher") || lower.Contains("increase")));
        if (wantsLouder)
        {
            targetPct = Math.Clamp(currentPct + 15, 0, 100);
            return true;
        }

        var wantsQuieter = lower is "quieter" or "softer" or "小声点" or "小声一点" or "小点声"
            || lower.Contains("小声点") || lower.Contains("小声一点") || lower.Contains("小点声")
            || lower.Contains("轻点声") || lower.Contains("调小声") || lower.Contains("调小一点") || lower.Contains("调低一点")
            || lower.Contains("太吵了") || lower.Contains("有点吵")
            || lower.Contains("volume down") || lower.Contains("turn down the volume") || lower.Contains("turn the volume down")
            || (hasVolumeWord && (lower.Contains("调小") || lower.Contains("减小") || lower.Contains("调低") || lower.Contains("降低")
                || lower.Contains("小一点") || lower.Contains("小点") || lower.Contains("低一点") || lower.Contains("低点")
                || lower.Contains("轻一点") || lower.Contains("轻点") || lower.Contains("太大") || lower.Contains("太响")
                || lower.Contains("quieter") || lower.Contains("softer") || lower.Contains("down") || lower.Contains("lower") || lower.Contains("decrease")));
        if (wantsQuieter)
        {
            targetPct = Math.Clamp(currentPct - 15, 0, 100);
            return true;
        }

        return false;
    }

    /// <summary>解析循环模式（radio / list / single / none 及中英文别名）。</summary>
    public static bool TryParseRepeatMode(JsonElement raw, out string mode)
    {
        mode = "radio";
        if (raw.ValueKind != JsonValueKind.String)
            return false;
        var s = (raw.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        switch (s)
        {
            case "radio" or "dj" or "ai_radio" or "电台" or "电台模式" or "ai电台":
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
