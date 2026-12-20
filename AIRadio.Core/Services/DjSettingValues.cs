using System;
using System.Collections.Generic;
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

    /// <summary>
    /// 把模型写出的音源名称归到音源编号：小模型常按界面上的叫法写（「网易」「本地曲库」）。
    /// 认不出的原样返回，交给调用方按显示名称再比一次。
    /// </summary>
    public static string NormalizeProviderId(string rawId)
    {
        var trimmed = rawId.Trim();
        return trimmed.ToLowerInvariant() switch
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

    /// <summary>
    /// 一轮里区分两条设置是不是同一项：一般按键；音源启停按「键 + 音源」，一句话里关一个音源、开另一个是两项。
    /// 同一项说了两遍取头一个，由调用方按这个标记去重。
    /// </summary>
    public static string SameSettingIdentity(string normalizedKey, JsonElement rawValue)
    {
        if (normalizedKey != "music_provider_enabled" || rawValue.ValueKind != JsonValueKind.Object)
            return normalizedKey;
        string? provider = null;
        foreach (var property in rawValue.EnumerateObject())
        {
            if (property.Name is "provider" or "provider_id" or "id" or "source" &&
                property.Value.ValueKind == JsonValueKind.String)
                provider = property.Value.GetString();
        }
        return normalizedKey + "|" + (provider is null ? string.Empty : NormalizeProviderId(provider).ToLowerInvariant());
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
        if (NegationWordRegex.IsMatch(lower))
            return false;
        if (lower.Contains("多少") || lower.Contains("多大") || lower.Contains("what is") || lower.Contains("what's") || lower.Contains("how loud"))
            return false;
        // 「音量怎么突然调大了」是在问原因，不是要调：疑问词 + 以「调大/小…了」收尾
        if ((lower.Contains("怎么") || lower.Contains("为什么") || lower.Contains("为啥")) &&
            Regex.IsMatch(lower, @"(?:调大|调小|调高|调低|变大|变小|大了|小了|高了|低了)(?:了|啦|呀|啊|呢)?[。！!，,]?$"))
            return false;
        // 「音量调大了吗」「音量是不是变大了」是在问现在的状态，不是要调
        if (IsVolumeQuestionOrComment(text))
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

        // 方向词后面紧跟「的」或「的话」，是在形容、假设某个东西（「声音高一点的部分」「音量调小的话会听不清」），不是在提要求：
        // 把这样的片段去掉以后还认得出指令才算（「音量调小的话我会听不清，大一点」里剩下的「大一点」照旧算）
        var withoutAttributive = AttributiveOrHypotheticalRegex.Replace(text, " ");
        if (withoutAttributive != text)
            return TryInferVolumeChange(withoutAttributive, currentPct, out targetPct);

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

    // 否定词按词认，不按字面认：「别」单独作否定词才算，「特别、分别、区别」这类词里的不算
    private static readonly Regex NegationWordRegex = new(
        @"不要|不用|不必|(?<![特分区差类性告识辨甄判离派级国])别|don't|do not",
        RegexOptions.IgnoreCase);

    // 方向词后面紧跟的「的」「的话」：在形容或假设别的东西，不是在提要求。「声音大一点的」这种「的」后面什么都没有的，是在省着说要求
    private static readonly Regex AttributiveOrHypotheticalRegex = new(
        @"(?:大一点|小一点|高一点|低一点|大点|小点|高点|低点|大声|小声|太大|太小|调大|调小|调高|调低)(?:的(?=[^。.!！，,\s])|的话(?=[^。.!！，,\s]))");

    // 「请问」「可能」里的单字不能作为请求依据。询问和评价也不能由模型直接发设置块绕过。
    internal static bool IsVolumeQuestionOrComment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var trimmed = text.Trim();
        if (Regex.IsMatch(trimmed, @"请问|会不会|会伤|伤耳|是否|是不是(?!可以|能|可不可以|要|得|应该)|(?:了|过)(?:吗|嘛|没|没有)[？?。.!！]*$"))
            return true;
        // 最大音量只接受明确的请求，避免从「我觉得音量拉满太吵了」之类的评价里截取指令。
        if ((trimmed.Contains("音量") || trimmed.Contains("声音")) &&
            Regex.IsMatch(trimmed, @"最大|拉满|开到顶|100(?!\d)") &&
            !Regex.IsMatch(trimmed,
                @"^(?:(?:请你?|麻烦你?|帮我|给我|我想|我要|能不能|可不可以|可以|能否|能)\s*)*" +
                @"(?:把|将)?(?:音量|声音)\s*(?:调到|调至|设为|设到|设置为|改成|开到|调成|开至)?\s*" +
                @"(?:最大|拉满|顶|100%?)(?:吧|啊|啦|吗|好吗|行吗|可以吗)?[？?。.!！]*$"))
            return true;
        if (!Regex.IsMatch(trimmed, @"[？?]|(?:吗|嘛)[。.!！]*$"))
            return false;
        return !Regex.IsMatch(trimmed, @"^(?:你|您)?(?:能不能|可不可以|能否|可以|请(?!问)|麻烦|帮我|能(?=帮|把|调|开))|^(?:声音|音量)(?:是不是)?(?:能|可以)|(?:好吗|行吗|可以吗)[？?。.!！]*$");
    }

    // DJ 口头声称调了音量的几种说法，按分句匹配（哪些分句不算，见 ReplyClaimsVolumeChange）：
    // 「音量已经调大了」「这就帮你调音量」「调高了音量」「调好了」「好的，调大一点」「volume set to…」。
    // 带段首锚定的几条只认 DJ 在说自己调了的说法；描述歌曲的句子（「人声调高了一点」「副歌那里调大了一点」）不算。
    // 段首可以带一句应声（「好的，」）或主语「我」（「我给你调小了」）
    private const string ClaimClauseLead = @"^(?:好的|好嘞|好哒|收到|没问题|嗯|行|OK)?[，,\s]*(?:我|咱们)?";
    private const string ClaimChangeTrigger = @"(?:已经?|已|这就|马上|正在|稍等|帮你|帮您|给您|给你|为你|为您|替你|替您)";
    private const string ClaimBridge = @"(?:来|去|帮你|帮您|给您|给你|为你|为您|替你|替您)?";
    // 收尾的语气词（「调好啦」「调大了哦」「调好了呢」）
    private const string ClaimMoodTail = @"(?:哦|啦|呀|啊|呢|哈|咯|喽|嘞|哟|呦|哒|喔|呐|哩|～|~)*";
    private const string ClaimTail = @"(?:了|好|完|哦|啦|呀|啊|呢|哈|咯|喽|嘞|哟|呦|哒|喔|呐|哩|～|~)*";
    private static readonly Regex VolumeClaimRegex = new(
        // 宾语在前：「音量已经调大了」「音量加好了」「音量已更新」
        @"(?:音量|声音)(?:已经?|已|这就|马上|正在|现在)?" + ClaimBridge + @"(?:把)?[^，,]{0,6}?(?:调好|调到|调为|调成|调至|调了|调过|调大|调小|调高|调低|调整|调一下|调上去|调下来|开大|开小|开到|开好|开了|设为|设好|设到|设了|设置好|设置成|改成|改好|改到|改了|更新|搞定|弄好|降了|降低|降到|升了|提高|升到|加了|减了|加好|减好|加到|减到|压低|压小|推高|推大|推上去|拉满)"
        + @"|^(?:音量|声音)" + ClaimChangeTrigger + ClaimBridge + @"调" + ClaimTail + @"$"
        + @"|^(?:音量|声音)(?:已经?|已|现在)?(?:小了|大了|大了一点|小了一点|小下去了|大起来了|下去了|上来了|上去了|降低了|提高了|轻了|响了)"
        // 动词在前：「调低了音量」「马上调整音量」「正在为您调音量」
        + @"|(?:调大|调小|调高|调低|调到|调至|调好|调成|调整|调了|调过|调一下|调下|开大|开小|开到|开好|降低|提高|放大|降到|升到|设为|设到|设好|设了|设置成|改成|改到|改了|加大|减小)(?:了|到|过|好|至|成)?(?:的|一下|下)?(?:音量|声音)"
        + @"|" + ClaimChangeTrigger + @"[^，,]{0,6}?调(?:了|过|好|整|一下|下|到|至)?[^，,]{0,6}?(?:音量|声音)"
        // 整个分句就是在说这件事：「调好了」「马上去调」「我去调」「调了」「搞定」「设置好了」
        + @"|" + ClaimClauseLead + ClaimChangeTrigger + @"?" + ClaimBridge + @"(?:调|设(?:置)?|改)(?:整|好|完)?" + ClaimTail + @"$"
        + @"|" + ClaimClauseLead + @"(?:已经?|已|这就|马上)?" + ClaimBridge + @"(?:调(?:整)?(?:好|完|完毕|到|至)|设(?:置)?(?:好|完成|完毕)|改好|改到|搞定|弄好)" + ClaimTail + @"$"
        // 到头了：「调到最大了」「音量拉满了」
        + @"|" + ClaimClauseLead + ClaimChangeTrigger + @"?" + ClaimBridge + @"(?:(?:调|开|设)(?:到|至)?(?:最大|最小|顶|满)|拉满)" + ClaimTail + @"$"
        // 带着数值的：「调到70%了」「已调至70%」「这就给你调到60%」「加到六成了」；建议、让听众自己调、在问的另有规则挡着（「建议调到60%」）
        + @"|" + ClaimClauseLead + ClaimChangeTrigger + @"?" + ClaimBridge + @"(?:调|加|减|设|开|改)(?:到|至|成|为|在)?[^，,]{0,4}?(?:\d{1,3}\s*%|百分之[零一二三四五六七八九十百两\d]+|[一二三四五六七八九十]成)(?:了)?" + ClaimMoodTail + @"$"
        // 顺着听众的要求说一遍：「好的，调大一点，享受音乐吧」「这就帮你调大」「已经大了一格」
        + @"|" + ClaimClauseLead + ClaimChangeTrigger + @"?" + ClaimBridge + @"(?:调|开)?(?:大|小|高|低|轻|响)(?:了|一点|一点点|点|一些|些|上去|下来)*(?:一格|两格|三格|几格|一档|两档|几档|\d{1,3}\s*%)?" + ClaimMoodTail + @"$"
        // 英文：「volume set to 70%」「volume turned up」只认 volume 作主语的（Turn the volume up… 是在嘱咐别人，不算）；
        // 「I'll turn it up」要有第一人称；说的是别人调的（They / We turned the volume up）不算；「I can turn it up」是在提议，由「can」那一条挡着
        + @"|^(?:(?:the|a|an|audio|system|media|music|current|your)\s+)?\bvolume\b.{0,16}(?:\bup\b|\bdown\b|\bset\b|adjust|increas|decreas|rais|lower|turn|chang|louder|quieter|mut|\bmax\b)"
        + @"|(?<!\b(?:they|he|she|it|we)\s)\b(?:turned|set|adjusted|lowered|raised|changed|increased|decreased)\b.{0,12}\bvolume\b"
        + @"|\b(?:i|ive|i have|i'm|i am|i'll|i will|let me)\b[^.;!?]{0,24}\bturn(?:s|ing)?\s+(?:it\s+|the\s+(?:volume|sound|music)\s+)?(?:up|down|louder|quieter)\b"
        + @"|^(?:i(?:'ve| have) )?turned\b.{0,24}\b(?:up|down|louder|quieter)\b"
        + @"|^(?:(?:it|that|this)(?:'s| is) )?(?:a bit |much |a little )?(?:louder|quieter|softer)(?: now)?[.!]*$",
        RegexOptions.IgnoreCase);

    // 分句本身是在问听众、只是条件、提议或建议（「是不是更合适」「要不要我再调低一点」「需要调大音量的话告诉我」「调到60%就更好了」
    // 「I can turn it up if you like」「I'd turn it up」）；「调好了呢」的「呢」是语气，不是在问
    private static readonly Regex ClaimQuestionClauseRegex = new(
        @"是不是|会不会|要不要|需不需要|能不能|可不可以|可以|该如何|怎么调|多少|更好|的话|\b(?:if|can|could|would)\b|'d\b|(?:吗|嘛|么|(?<![了好完])呢)\s*[~～]*$|^(?:还是|或是|如果|若|要是|假如|一旦|需要)");

    // 分句是在教听众自己去调、或者只是给个建议（「你可以把音量调大一点」「你把音量调到60%」「建议加到60%」「按手机音量键就行」），不是 DJ 声称自己调了
    private static readonly Regex DelegatingClauseRegex = new(
        @"^(?:你|您)(?:可以|能|去|自己|试试|不妨|直接|按|需要|想要|把)|^(?:建议|推荐|不妨|不如|把|将)|音量键|侧键|(?:按|用)(?:手机|电脑|设备|系统)");

    // DJ 只是报了一个数（「音量是60%」「Volume is now 60%」）：说的是现在的状态，不一定是刚调过
    private static readonly Regex ReportedVolumeRegex = new(
        @"(?:音量|声音)(?:已经?|已|现在)?(?:是|在|到|为)?\s*(\d{1,3})\s*%|\bvolume\b[^%\n]{0,12}?(\d{1,3})\s*%",
        RegexOptions.IgnoreCase);

    // 把回复拆成分句，去掉在问听众、只是条件提议、教听众自己调的，剩下的才是 DJ 在陈述自己做了什么
    private static IEnumerable<string> StatementClauses(string text)
    {
        foreach (Match sentence in Regex.Matches(text, @"(?<body>[^。！!？?\n….]+)(?<end>[。！!？?\n….]|$)"))
        {
            var clauses = Regex.Split(sentence.Groups["body"].Value, @"[，,；;：:]+");
            for (var i = 0; i < clauses.Length; i++)
            {
                var clause = clauses[i].Trim();
                if (clause.Length == 0)
                    continue;
                var isQuestionTail = i == clauses.Length - 1 && sentence.Groups["end"].Value is "？" or "?";
                if (isQuestionTail || clause.Contains('?') || clause.Contains('？') || ClaimQuestionClauseRegex.IsMatch(clause)
                    || DelegatingClauseRegex.IsMatch(clause))
                    continue;
                yield return clause;
            }
        }
    }

    /// <summary>
    /// DJ 的回复文字里有没有声称已经（或这就）调了音量。只有声称了、却没发设置控制块时，才值得从听众原话补执行；
    /// DJ 没提调音量的（比如在顺着聊这首歌），听众话里的「声音大一点」「声音小一点」不是指令。
    /// 按分句看：在问听众的分句不算声称，同一份回复里别的分句照看（「音量已经调大了。还要再来点别的吗？」算声称）。
    /// </summary>
    public static bool ReplyClaimsVolumeChange(string? replyText)
    {
        var text = (replyText ?? string.Empty).Trim();
        if (text.Length == 0)
            return false;
        foreach (var clause in StatementClauses(text))
        {
            if (VolumeClaimRegex.IsMatch(clause))
                return true;
        }

        return false;
    }

    /// <summary>
    /// DJ 没发（或没发对）音量设置时，要不要从听众原话补执行系统音量：DJ 回复里声称调过了，且原话认得出明确的音量指令。
    /// DJ 只报了一个数的（「音量是60%」）不算声称调过，除非听众要的正是这个数（「调到60%」）——那说明它以为自己已经设好了。
    /// </summary>
    public static bool ShouldInferVolumeFallback(string? replyText, string? userText, int currentPct, out int targetPct)
    {
        targetPct = Math.Clamp(currentPct, 0, 100);
        // 在点歌的句子里、或者只是在假设，都不改音量：「我想听周杰伦的歌，声音大一点」要的是歌（与本地口令同一个口径）
        if (DjLocalSettingRules.AsksToPlaySongs(userText) || DjLocalSettingRules.IsHypothetical(userText))
            return false;
        if (!TryInferVolumeChange(userText, currentPct, out targetPct))
            return false;
        if (ReplyClaimsVolumeChange(replyText))
            return true;

        var text = (replyText ?? string.Empty).Trim();
        if (text.Length == 0)
            return false;
        foreach (var clause in StatementClauses(text))
        {
            var match = ReportedVolumeRegex.Match(clause);
            var number = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (match.Success && int.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var reported))
                return reported == targetPct;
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
