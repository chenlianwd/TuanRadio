using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 按本地规则认出的几句设置口令：音量与静音、睡眠定时、循环与随机、深浅色。
/// 没有可用的大模型（没配置，或调用失败）时靠它；配了大模型时整句正好是口令的也直接认，
/// 不等模型发设置块（免费向导默认的轻量模型常口头答应却漏发）。
/// 宁可漏改让听众再说一句，也绝不在闲聊时误改设置：带问号的、带着商量或疑问口气的、说得不确定的都不认。
/// 认出来的项交给各端现成的对话改设置流程（校验、执行、回执与撤销），每句话至多三项。
/// </summary>
public static partial class DjLocalSettingRules
{
    public const int MaxRequests = 3;

    private static readonly char[] ClauseSeparators = ['，', ',', '。', '！', '!', '；', ';', '、'];
    private static readonly Regex InnerSpaceRegex = new(@"\s+");

    // 开头的客气话与「我要 / 还是」这类引子，收尾的语气词：去掉以后再认。
    // 每条口令都要求整段话正好是那一句，所以「能不能单曲循环」「单曲循环可以吗」这种带着商量口气的自然认不出
    private static readonly Regex PoliteLeadRegex = new(@"^(?:那个|那就|要不|还是|我要|我想|帮我|给我|麻烦你?|请你?)+");
    private static readonly Regex TrailingParticleRegex = new(@"(?:吧|呗|啦|啊|呀|哦|呢|哈|喽|咯|嘞|哟|呦|哒|喔|～|~)+$");

    // 只是在假设
    private static readonly Regex HypotheticalRegex = new(@"的话|如果|要是|假如|万一|若是");
    // 口头答应后推断音量的规则允许句中匹配，直接执行只接受整段明确的指令。
    // 动词可以只说一个「调 / 设 / 开」、方向留给后面（「音量调小一点」）
    private static readonly Regex VolumeCommand = new(
        @"^(?:(?:把|将)?(?:音量|声音)(?:调到|调成|设为|设置为|改成|开到|调大|调小|调高|调低|加|减|增加|降低|提高|[+-]|调|设|开)?(?:\d{1,3}%?|一半|最大|拉满|静音|关掉|归零|[大小高低轻]一?点|太[大小响]了?|听不清|听不见)?" +
        @"|静音|[大小轻]声一?点|[大小]点声|调[大小高低]一点|太吵了|有点吵|mute|louder|quieter|softer|(?:volume|vol)(?:up|down|[+-]?\d{1,3}%?))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 换成某个模式的说法：可以带在循环、随机、深浅色的前面；
    // 只说「随机」「电台」两个字时要带着这种说法才认（单说是在聊，不是在改）
    private const string SwitchVerbs = @"(?:切到|切换到|切换成|切换为|换成|换为|换到|改成|改为|改回|回到|调到|调成|设为|设成|设置成|设置为|设定成|设定为|用|开|打开|开启|启用)";
    private const string SwitchLead = "^(?:" + SwitchVerbs + ")?";
    private const string SwitchLeadRequired = "^" + SwitchVerbs;

    // 把要改的那样东西点名出来：「把循环模式改成单曲循环」「把主题切换成深色」。只在循环与深浅色上认
    private const string RepeatLead = "^(?:(?:把|将)?(?:播放模式|循环(?:模式|方式)?))?(?:" + SwitchVerbs + ")?";
    private const string ThemeLead = "^(?:(?:把|将)?(?:主题|外观))?(?:" + SwitchVerbs + ")?";

    // 「定时 30 分钟」里的时长：中文或阿拉伯数字，分钟、小时都认，「半小时」「一个半小时」也认
    private const string Duration =
        @"(?:一个半|[一二两三四五六七八九十]+个半|半|\d{1,3}|[一二两三四五六七八九十百]+)(?:个)?(?:小时|钟头|[hH]|分钟|分|[mM][iI][nN]|[mM])?";

    // 「30 分钟后」后面的那半句：停下来、关掉
    private const string StopWords = @"(?:停止(?:播放|音乐|电台)?|停|关掉|关闭(?:播放|音乐|电台)?|停播|关闭播放器|睡觉|休眠|别放了|不听了)";

    // 每一条口令：认出以后是哪一项设置、值是什么（要带着数出来的值时从匹配结果里取；返回 null 表示这条不算数）
    private static readonly (Regex Pattern, string Key, Func<Match, JsonElement?> Value)[] ClauseCommands =
    [
        (new Regex(RepeatLead + @"(?:单曲循环|单曲播放|单首循环|(?:循环|只循环)(?:这一首|这首|这首歌))$"), "repeat_mode", _ => Text("single")),
        (new Regex(RepeatLead + @"(?:列表循环|全部循环|全曲循环|整(?:张|个)(?:歌单|列表)?循环|循环播放|循环)$"), "repeat_mode", _ => Text("list")),
        (new Regex(@"^(?:关闭|关掉|取消|停止|不要|别|去掉|不用再?)(?:循环|单曲循环|列表循环)(?:了|播放)?$"
                    + @"|" + RepeatLead + @"(?:顺序播放|按顺序播放|不循环)$"), "repeat_mode", _ => Text("none")),
        // 「电台」要带着「模式 / 连播」说全才认：「打开电台」「回到电台」多半是想听电台、回电台页，不是在改循环模式
        (new Regex(RepeatLead + @"(?:电台|AI电台)(?:模式|连播)$"), "repeat_mode", _ => Text("radio")),
        (new Regex(@"^(?:随机播放|乱序播放|打乱(?:播放|顺序)?)$|" + SwitchLeadRequired + @"(?:随机播放|随机|打乱(?:播放|顺序)?|乱序播放)$"),
            "is_shuffled", _ => Bool(true)),
        (new Regex(@"^(?:关闭|关掉|取消|不要|别|不用)(?:随机播放|随机|打乱)(?:了)?$"
                    + @"|" + SwitchLead + @"(?:不随机(?:播放)?|取消打乱)$"), "is_shuffled", _ => Bool(false)),
        (new Regex(@"^(?:把|将)?(?:随机播放|随机|打乱(?:播放|顺序)?|乱序播放)(?:打开|开启|启用)$"), "is_shuffled", _ => Bool(true)),
        (new Regex(@"^(?:把|将)?(?:随机播放|随机|打乱(?:播放|顺序)?|乱序播放)(?:关掉|关闭|取消)$"), "is_shuffled", _ => Bool(false)),
        (new Regex(ThemeLead + @"(?:深色模式|深色主题|深色|夜间模式|夜间主题|黑夜模式|暗色模式|暗黑模式|黑暗模式|深色外观)$"),
            "theme_mode", _ => Text("dark")),
        (new Regex(ThemeLead + @"(?:浅色模式|浅色主题|浅色|日间模式|白天模式|亮色模式|明亮模式|浅色外观)$"),
            "theme_mode", _ => Text("light")),
        (new Regex(ThemeLead + @"(?:跟随系统(?:的)?(?:深浅色|主题|模式|外观)?|自动(?:深浅色|主题|模式)|系统默认(?:的)?(?:主题|外观|深浅色))$"
                    + @"|^(?:(?:把|将)?(?:主题|外观))?" + SwitchVerbs + @"自动$"),
            "theme_mode", _ => Text("system")),
        (new Regex(@"^(?:把|将)?(?:(?:设置|设定|启动)|" + SwitchVerbs + @")?(?:睡眠)?定时(?:器)?(?:设(?:置|定|为|成|到)|为|成|到)?(?<duration>" + Duration + @")$"),
            "sleep_timer", Minutes),
        (new Regex(@"^(?<duration>" + Duration + @")(?:以后|之后|后)(?:就|再|自动|帮你?)*" + StopWords + @"$"), "sleep_timer", Minutes),
        (new Regex(@"^(?:播完|放完|听完|等到)?(?:这|这一|当前|本)(?:一首|首歌|首|一集|这集|集|个节目|个|期)(?:歌|节目)?(?:播完|放完|听完)?(?:之后|以后|后)?(?:就|再|自动|帮你?)*" + StopWords + @"$"),
            "sleep_timer", _ => Text("end_of_track")),
        (new Regex(@"^(?:取消|关闭|关掉|不用|别|不要|停止|清除|删掉)(?:睡眠)?定时(?:器)?(?:了)?$|^(?:睡眠)?定时(?:器)?(?:取消|关闭|关掉)(?:了)?$"),
            "sleep_timer", _ => Bool(false)),
    ];

    /// <summary>认出一句话里的本地设置口令；认不出返回空列表。音量的相对增减要按现在的音量算。</summary>
    public static IReadOnlyList<DjSettingChangeRequest> Parse(string? text, int currentVolumePercent)
    {
        var trimmed = (text ?? string.Empty).Trim();
        // 带问号的多半是在问（「定时是多久？」），不认
        if (trimmed.Length == 0 || trimmed.Length > 60 || trimmed.Contains('?') || trimmed.Contains('？'))
            return [];

        var requests = new List<DjSettingChangeRequest>();
        // 在点歌的句子里不改设置：「我想听周杰伦的歌，声音大一点」要的是歌，「声音大一点」这半句不认（宁可漏改）
        if (AsksToPlaySongs(trimmed) || IsHypothetical(trimmed))
            return requests;

        foreach (var rawClause in trimmed.Split(ClauseSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var clause = TidyClause(rawClause);
            if (clause.Length == 0 || clause is "谢谢" or "谢谢你")
                continue;

            // 整段话正好是音量口令才算：匹配与取值用同一份收拾过的文本（「帮我静音」要去掉客气话才认得出「静音」）
            if (VolumeCommand.IsMatch(clause) &&
                DjSettingValues.TryInferVolumeChange(clause, currentVolumePercent, out var targetPercent))
            {
                if (requests.Count < MaxRequests && requests.All(r => r.Key != "volume"))
                    requests.Insert(0, new DjSettingChangeRequest("volume", Number(targetPercent)));
                continue;
            }

            if (ParseConfirmation(clause) is { } proposal)
            {
                if (requests.Count < MaxRequests && IsNewSetting(requests, proposal))
                    requests.Add(proposal);
                continue;
            }

            var recognized = false;
            // 一段话只算一条口令；同一项说了两遍取头一个（「单曲循环，列表循环」）
            foreach (var (pattern, key, value) in ClauseCommands)
            {
                if (pattern.Match(clause) is not { Success: true } match)
                    continue;
                var rawValue = value(match);
                recognized = rawValue is not null;
                if (requests.Count < MaxRequests && rawValue is { } element && IsNewSetting(requests, new(key, element)))
                    requests.Add(new DjSettingChangeRequest(key, element));
                break;
            }
            // 夹着点歌、提问或别的要求时整句交给对话流程，避免只做其中一半。
            if (!recognized)
                return [];
        }

        return requests;
    }

    // 这一项前面说过没有：一般按键；音源启停按音源区分，一句话里关一个音源、开另一个是两项
    private static bool IsNewSetting(List<DjSettingChangeRequest> requests, DjSettingChangeRequest candidate)
        => requests.All(request => DjSettingValues.SameSettingIdentity(request.Key, request.RawValue) !=
                                   DjSettingValues.SameSettingIdentity(candidate.Key, candidate.RawValue));

    /// <summary>
    /// 这句话是在点歌：带着「放一首 / 来几首」这类说法的单首，或者要一组。点歌的句子里不改设置。
    /// 裸歌名不算点歌（「深色模式」「单曲循环」本身就像歌名）。
    /// </summary>
    internal static bool AsksToPlaySongs(string? text)
        => DjChatIntentRules.TryParseSetRequest(text) is not null ||
           DjChatIntentRules.TryParseSongRequest(text) is { RequiresConfidentMatch: false } ||
           (text?.Split(ClauseSeparators, StringSplitOptions.RemoveEmptyEntries) is { Length: > 1 } parts &&
            parts.Any(part => DjChatIntentRules.TryParseSetRequest(part) is not null ||
                              DjChatIntentRules.TryParseSongRequest(part) is { RequiresConfidentMatch: false }));

    // 点歌、询问和评价时，即使模型明确返回音量指令也不执行。保留播放指令和其他设置。
    public static DjChatReply RespectSongRequest(this DjChatReply reply, string? userText)
    {
        var mentionsVolume = reply.DisplayText.Contains("音量") || reply.DisplayText.Contains("声音");
        if ((!reply.HasSettingChanges && !mentionsVolume) ||
            (!AsksToPlaySongs(userText) && !DjSettingValues.IsVolumeQuestionOrComment(userText)))
            return reply;
        if (reply.HasSettingChanges)
        {
            var remaining = reply.SettingChanges.Where(r => DjSettingValues.NormalizeKey(r.Key) != "volume").ToArray();
            if (remaining.Length != reply.SettingChanges.Count)
                reply = reply with { SettingChanges = remaining, SettingBlockSeen = remaining.Length > 0 };
        }

        // 只替换独立的音量承诺，保留点歌、拒绝和其他上下文，气泡与朗读用同一句话。
        if (!mentionsVolume)
            return reply;
        var display = Regex.Replace(reply.DisplayText,
            @"(?<![^，,。！!；;\n])(?:并且|并|我)?(?:已经|已|马上|这就)?(?:为您|帮你)?(?:将|把)?" +
            @"(?:(?:音量|声音)(?:已经|已)?(?:调[大小高低]了?(?:一点|一些|一档)?|拉满了?|调到最大了?)|调整音量)(?=[，,。！!；;\n]|$)",
            AppLanguage.T("音量保持不变", "The volume stays the same"));
        return reply with { DisplayText = display };
    }

    /// <summary>只是在假设（「音量调小一点的话我会听不清」「如果太吵了就把音量调小」）：不是在提要求。</summary>
    internal static bool IsHypothetical(string? text)
        => text is not null && HypotheticalRegex.IsMatch(text);

    /// <summary>本地口令处理完以后 DJ 回的那一句：改了说改好了（细节在回执里），没改说本来就是。</summary>
    public static string DescribeOutcome(DjSettingExecutionOutcome outcome)
    {
        if (outcome.AppliedGroup is not null && outcome.PendingConfirmGroup is not null)
            return AppLanguage.T("部分设置已调整，其余请先确认。", "Some settings changed. Please confirm the remaining changes.");
        if (outcome.AppliedGroup is not null)
            return AppLanguage.T("好，已经调好了。", "Done, it's changed.");
        if (outcome.PendingConfirmGroup is not null)
            return AppLanguage.T("这一项要先确认一下。", "This one needs your confirmation first.");
        if (outcome.Notices.Count > 0)
            return AppLanguage.T("这项设置没改成。", "That setting couldn't be changed.");
        return AppLanguage.T("现在本来就是这样的。", "It's already set that way.");
    }

    private static string TidyClause(string clause)
    {
        var text = InnerSpaceRegex.Replace(clause, string.Empty);
        text = PoliteLeadRegex.Replace(text, string.Empty);
        return TrailingParticleRegex.Replace(text, string.Empty);
    }

    private static JsonElement Number(int value)
    {
        using var document = JsonDocument.Parse(value.ToString(CultureInfo.InvariantCulture));
        return document.RootElement.Clone();
    }

    private static JsonElement Text(string value)
    {
        using var document = JsonDocument.Parse("\"" + value + "\"");
        return document.RootElement.Clone();
    }

    private static JsonElement Bool(bool value)
    {
        using var document = JsonDocument.Parse(value ? "true" : "false");
        return document.RootElement.Clone();
    }

    // 把口令里认出的时长换成分钟；算不出分钟数的（「定时半分钟」）这条不算数
    private static JsonElement? Minutes(Match match)
    {
        var minutes = ParseDuration(match.Groups["duration"].Value);
        return minutes is { } value ? Number(value) : null;
    }

    private static int? ParseDuration(string text)
    {
        if (text.Length == 0)
            return null;
        var isHour = Regex.IsMatch(text, @"(?:小时|钟头|[hH])$");
        var number = Regex.Replace(text, @"(?:个)?(?:小时|钟头|[hH]|分钟|分|[mM][iI][nN]|[mM])$", string.Empty);
        double value;
        if (number is "半")
            value = 0.5;
        else if (number is "一个半")
            value = 1.5;
        else if (number.EndsWith("个半", StringComparison.Ordinal))
        {
            if (ParseNumber(number[..^2]) is not { } whole)
                return null;
            value = whole + 0.5;
        }
        else if (ParseNumber(number) is { } plain)
            value = plain;
        else
            return null;

        var minutes = (int)Math.Round(isHour ? value * 60 : value);
        return minutes > 0 ? Math.Clamp(minutes, 1, 180) : null;
    }

    // 阿拉伯数字或中文数字（「十五」「二十」「一百二十」「两」），认不出返回 null
    private static int? ParseNumber(string text)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var digits))
            return digits;
        if (text.Length == 0)
            return null;

        var total = 0;
        var current = 0;
        foreach (var c in text)
        {
            var digit = c switch
            {
                '一' or '壹' => 1,
                '二' or '两' or '贰' => 2,
                '三' => 3,
                '四' => 4,
                '五' => 5,
                '六' => 6,
                '七' => 7,
                '八' => 8,
                '九' => 9,
                _ => -1,
            };
            if (digit >= 0)
            {
                current = digit;
                continue;
            }

            var unit = c switch { '十' or '拾' => 10, '百' => 100, _ => 0 };
            if (unit == 0)
                return null;
            total += (current == 0 ? 1 : current) * unit;
            current = 0;
        }

        return total + current;
    }
}
