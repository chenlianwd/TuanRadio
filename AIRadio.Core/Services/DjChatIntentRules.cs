using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 从听众原话里认出的「编排一组」请求。
/// <paramref name="ItemQueries"/> 在一次点了几位歌手时有值：逐位的名字按要的首数轮着排（「周杰伦」「林俊杰」「周杰伦」…），
/// 播放端照这个逐位去取；其余时候是 null，按 <paramref name="Query"/> 整组去找。
/// </summary>
public sealed record DjSetRequest(
    string Title,
    string Query,
    int Count,
    bool IsArtistRequest,
    IReadOnlyList<string>? ItemQueries = null);

/// <summary>从听众原话里认出的点歌请求。</summary>
public sealed record DjSongRequest(
    string Query,
    bool RequiresConfidentMatch,
    bool IsArtistRequest,
    string? Artist,
    string? Title);

/// <summary>点歌关键词的拆解结果：检索用的关键词，以及认出的歌手与歌名。</summary>
public sealed record DjSongQuery(string Query, bool IsArtistRequest, string? Artist, string? Title);

/// <summary>模型漏发指令时按听众原话补出的指令。</summary>
/// <param name="PreferArtistMatch">点的是某位歌手的歌（“放周杰伦的歌”）时为 true：检索结果优先取这位歌手的。</param>
public sealed record DjCommandPatch(DjPlaybackCommand Command, bool PreferArtistMatch = false);

/// <summary>
/// 从听众原话里认出点歌、编排一组和求推荐的意图：大模型漏发控制块时靠它补发指令，
/// 没有可用的大模型时也能按本地规则点歌。只认显式动词，否定句、询问句和闲聊都不认。
/// </summary>
public static class DjChatIntentRules
{
    private const string GenericLeadPrefixPattern =
        @"^(?:(?:请问|请|麻烦|你帮我|你给我|帮我|给我|为我|你能不能|你能|你可以|能不能|可以|能|我想要|我想|我要|想要|想|要|再|就|那就|随便|切|跳到|继续)\s*){0,6}";

    private const string QueryLeadPrefixPattern =
        @"^(?:(?:请问|请|麻烦|你帮我|你给我|帮我|给我|为我|你能不能|你能|你可以|能不能|可以|能|我想要|我想|我要|想要|想|要|再|还|就|那就|随便|有没有|有什么|有)\s*){0,6}";

    private const string GenericQualifierPattern =
        @"(?:随便|好听的?|新的?|别的?|其他的?|同类型的?|类似的?|相似的?|没听过的?)?";

    private const string GenericNounPattern = @"(?:歌|歌曲|音乐|曲子)?";

    private const string RequestTrailingParticlePattern = @"(?:吧|啊|呀|哦|呗|嘛|吗|呢|好吗|行吗|可以吗)?$";

    private static readonly Regex FreshSwitchOrPlayRegex = new(
        $@"{GenericLeadPrefixPattern}(?:来一首|来首|换一首|换首|下一首)\s*{GenericQualifierPattern}\s*{GenericNounPattern}\s*{RequestTrailingParticlePattern}",
        RegexOptions.IgnoreCase);

    private static readonly Regex FreshRecommendRegex = new(
        $@"{QueryLeadPrefixPattern}(?:推荐|推歌|推(?=\s*(?:一?首|几首|点|些|个)))\s*(?:一下|下|一?首|几首|点|些|个|一个|的)?\s*{GenericQualifierPattern}\s*{GenericNounPattern}\s*{RequestTrailingParticlePattern}",
        RegexOptions.IgnoreCase);

    private static readonly Regex FreshSameGenreRegex = new(
        $@"{QueryLeadPrefixPattern}(?:来|听|换|放)?\s*(?:点|些|一?首)?\s*同类型的?\s*{GenericNounPattern}\s*(?:吧|啊|呀|哦|呗|嘛)?$",
        RegexOptions.IgnoreCase);

    private static readonly Regex FreshWeakRecommendRegex = new(
        $@"{QueryLeadPrefixPattern}(?:播放|放|听|来|换|点)?\s*(?:一?首|点|些)?\s*(?:(?:类似|相似|没听过|别的|其他|同类型)(?:的|一点的?|点的?|风格的?|曲风的?|样式的?|那种|这种|\s){{0,4}}(?:歌|歌曲|音乐|曲子)|新歌)\s*{RequestTrailingParticlePattern}",
        RegexOptions.IgnoreCase);

    /// <summary>整句是在要一首新的推荐（“来一首”“推荐一首歌”），而不是点具体的歌或闲聊。</summary>
    public static bool IsFreshRecommendationRequest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        // 含书名号（《泪桥》/《下一首》/像《泪桥》一样的歌）或整段引号指向具体曲目，
        // 不得被泛推荐捷径劫持并丢弃用户给出的曲目信息。
        var trimmedRaw = text.Trim();
        if (trimmedRaw.Contains('《') && trimmedRaw.Contains('》'))
            return false;
        if (Regex.IsMatch(trimmedRaw, @"^[“""].+[”""]$"))
            return false;

        var normalized = NormalizeSongQuery(trimmedRaw).TrimEnd('?', '？', '!', '！', '。', '.', '~', '～').Trim();
        // 泛推荐捷径会丢弃整句原文调用无参 RecommendFreshTrackAsync，因此仅在整句简短且
        // 前后均不含具体歌名、歌手、风格、非音乐话题或否定词时生效（全句 ^...$ 白名单锚定）。
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > 32)
            return false;
        if (Regex.IsMatch(normalized, @"^(?:请|麻烦|帮我|给我)?\s*(?:播放|放|听|我想听|想听)\s+"))
            return false;

        // 1. “来首/来一首/换一首/下一首”：排除前后实体、否定句及“还有下一首吗/换一首了”等陈述或询问句。
        if (FreshSwitchOrPlayRegex.IsMatch(normalized))
            return true;

        // 2. “推荐/推歌”：排除指定歌手/风格/非音乐对象，以及“我给你推荐一首歌/你推荐的歌/谢谢推荐”等非求推语境。
        if (FreshRecommendRegex.IsMatch(normalized))
            return true;

        // 3. 短句式“同类型”（如“同类型”“来点同类型的”），排除“这两首是同类型吗”。
        if (FreshSameGenreRegex.IsMatch(normalized))
            return true;

        // 4. 弱意图词（类似/相似/没听过/别的/其他/同类型 + 音乐名词，或受前导约束的“新歌”），
        //    排除“我们聊点别的”“有类似的软件吗”“类似周杰伦的歌”“周杰伦还有别的歌吗”“不要放别的歌”。
        return FreshWeakRecommendRegex.IsMatch(normalized);
    }

    // 强音乐量词（几首/N首/歌单/专场等）：本身即明确指向多曲点播
    private static readonly Regex StrongSetQuantifierRequestRegex = new(
        @"(?<verb>编排|排|安排|整理|挑选|挑|选|来|放|播放|播|听|点|连播|连放|推荐|推)\s*(?:一下|下)?\s*(?<quant>几首|几支|多首|(?:一个|个|一份|张|套|场)?(?:歌单|专场|合集|串烧)|(?<num>[2-9]\d*|1\d+|[两二三四五六七八九十])首)\s*(?:的)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    // 弱量词（一组/一批/一些/点等）：仅在 subject 含音乐名词或曲风词时生效，防误劫持"安排一些学习计划/挑一组配色/推荐一些软件"类闲聊；
    // 单字"点"排除"点评/点赞/点播/点歌"等常见固定词，避免把复合词拦腰劈成量词
    private static readonly Regex WeakSetQuantifierRequestRegex = new(
        @"(?<verb>编排|排|安排|整理|挑选|挑|选|来|放|播放|播|听|点|连播|连放|推荐|推)\s*(?:一下|下)?\s*(?:一组|一串|一批|一轮|一些|一点|点(?![评赞播歌击名题拨亮头心燃缀滴钟半分位]))\s*(?:的)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex StrongSetVerbRequestRegex = new(
        @"(?:连播|连放)\s*(?:一下|下)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex WeakCurateVerbRequestRegex = new(
        @"编排\s*(?:一下|下)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetSuffixRequestRegex = new(
        @"(?<verb>编排|排|安排|整理|来|放|播放|播|听|点|推荐|推)\s*(?:一下|下|一个|个|一份|一场|场|一张|张)?\s*(?<subject>.+?)\s*(?:的)?\s*(?:专场|合集|串烧|歌单)\s*(?:吧|啊|呀|哦|呗|嘛|呢|好吗|行吗|可以吗)?$",
        RegexOptions.IgnoreCase);

    private static readonly Regex EnglishSetRequestRegex = new(
        @"\b(?:(?<verb>queue|curate|play|recommend)\s+a\s+(?:set|playlist|mix|queue|marathon)\s+(?:of|by|for)|(?<verb>make|create)\s+a\s+(?:playlist|mix)\s+(?:of|by|for)|(?<verb>queue|curate|make|create|play|recommend)\s+(?<num>[2-9]\d*|1\d+|some|several|a\s+few)\s+(?:songs?|tracks?)\s+(?:by|from|of))\s+(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetMusicCueRegex = new(
        @"歌|歌曲|音乐|曲子|曲目|金曲|代表作|老歌|新歌|纯音乐|轻音乐|歌单|专场|合集|串烧|爵士|摇滚|民谣|古典|流行|说唱|电音|国风|古风|蓝调|灵魂乐|bgm|ost|lo-?fi|city\s*pop|r&b|k-?pop|j-?pop|acg|jazz|rock|folk|classical|pop|rap|hip-?hop|electronic|blues|soul|funk|indie",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetTrailingParticleRegex = new(
        @"(?:好吗|行吗|可以吗|吧|啊|呀|哦|呗|嘛|吗|呢|please)+$",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetArtistQualifierRegex = new(
        @"^(?<artist>.+?)\s*的\s*(?:经典)?(?:老)?(?:歌|歌曲|音乐|曲子|代表作|金曲)$",
        RegexOptions.IgnoreCase);

    // 「悲伤的歌」「适合跑步的歌」「睡前听的歌」「英文的歌」：限定词说的是情绪、曲风、语种、人声或场景，不是歌手名；前面带不带「非常 / 有点」都一样
    private const string StyleDegreePrefix = @"(?:非常|特别|很|超|超级|比较|偏|有点|挺|太)?";
    private const string StyleDegreeSuffix = @"(?:一点|一点点|点|些|一些)?的?";
    private static readonly Regex StyleQualifierRegex = new(
        @"^(" + StyleDegreePrefix + @"(?:悲伤|伤感|伤心|难过|忧郁|忧伤|孤独|寂寞|失落|开心|快乐|高兴|欢快|愉悦|轻松|兴奋|激动|热血|励志|治愈|温暖|温柔|浪漫|甜蜜|幸福|感动|思念|想念|怀旧|恐怖|紧张|放松|平静|宁静|安静|舒缓|轻快|慵懒|梦幻|空灵|抒情|深情|苦情|燃|催泪|扎心|上头|洗脑|解压|提神|催眠|助眠|动感|清新|甜美|可爱|幽默|搞笑|emo|小清新|丧|吵|闹|带感)" + StyleDegreeSuffix
        + @"|" + StyleDegreePrefix + @"(?:爵士|摇滚|民谣|古典|流行|说唱|电音|嘻哈|国风|古风|蓝调|灵魂|纯音乐|轻音乐|钢琴|吉他|电子|乡村|戏曲|儿歌|红歌|经典|复古|青春|校园|冷门|小众|大众|热门|神曲|抖音|网红|影视|原声|动漫|游戏|很火|特火|超火|火的|好听|难听|魔性|有毒|治愈系|硬核|朋克|金属|雷鬼|二次元|国潮|美声|香颂)" + StyleDegreeSuffix
        + @"|(?:英文|英语|日文|日语|韩文|韩语|粤语|华语|国语|欧美|日韩|港台|内地|闽南语|外语|中文|女声|男声|女歌手|男歌手|童声|纯人声)" + StyleDegreeSuffix
        // 「睡前的歌」「下雨天的歌」「周末听的歌」：说的是什么时候、什么场合听
        + @"|(?:睡前|开车|跑步|健身|运动|学习|工作|写作业|通勤|旅行|聚会|派对|雨天|夏天|冬天|早晨|夜晚|深夜|周末|失恋|恋爱|婚礼|冥想|瑜伽)(?:的时候|时|前|后|用)?" + StyleDegreeSuffix
        + @"|适合.+|.+[听用])$",
        RegexOptions.IgnoreCase);

    // 点歌收尾时表示目的、客套、让步或语气的几个字（「来听听」「给她听一下」「给我」「谢谢」「都可以」「啦」），不是歌名或歌手名的一部分。
    // 「都可以」「行」「啦」这种单独一两个字就成词的，只认紧跟在「歌 / 曲 / 歌单」后面的（「周杰伦的歌都可以」），免得把歌名末尾的字当成语气词；
    // 书名号后面的一定在歌名外面（「《晴天》吧」），什么语气词都认
    private static readonly Regex SetPurposeSuffixRegex = new(
        @"(?:(?<=[》”""])[，,～~\s]*[吧啊呀哦呗嘛吗呢啦哈哟呦嘞喔喽咯呐哩咩哒嘚]+"
        + @"|(?:来|来给我|给我)?(?:听听|听一听|听听看|听一下|来听)|给我"
        + @"|(?:[，,～~\s]+)?(?:谢谢|多谢|感谢|拜托|麻烦了?)[啦呀哦哟哈～~]*"
        + @"|(?:给|帮)(?:我|你|她|他|它|大家|孩子|小孩|爸妈?|妈妈|爸爸|朋友|同学|同事|女朋友|男朋友|老婆|老公|家人|听众|观众)(?:们)?(?:听听|听一听|听一下|听|看看)"
        + @"|(?<=[歌曲单场作》]|^)(?:[，,～~\s]+)?(?:的)?(?:(?:随便|哪)?[^，,不]{0,4}?(?:都)?(?<!不)(?:可以|行|就好|就行)(?:的)?|随便[^，,]{0,6}|[～~…—-]+|[啦哈哟呦嘞喔喽咯呐哩咩哒嘚]+)"
        + @")[～~!！。]*$",
        RegexOptions.IgnoreCase);

    // 「某某的歌，要粤语的」「，不要老唱那几首」「，快一点的」：逗号后面是对这一组的补充要求，不是评价，点歌只认到逗号前。
    // 「要 / 不要 / 别」和「…的」这两种不带逗号、直接接在「歌」后面的也算（「周杰伦的歌要粤语的」「适合跑步的」）。
    // 「不要放」「别播」是在拒绝这位歌手（「周杰伦的歌不要放」），不算补充要求。
    // 以「我 / 都 / 太」起头的是在评价（「，我觉得都还行」「，我全都听过」），不剥
    private const string SetRefusePlayGuard = @"(?![，,]|$|放|播|听|来|推|点|唱|再|不|要)";
    private const string SetConstraintPhrase =
        @"(?:(?:要|不要|别)" + SetRefusePlayGuard + @"[^，,]*"
        + @"|(?!有)[^，,我你他她它都也真太很挺]{1,6}?(?:一点|一点点|一些|些|(?:的)?(?<!要)(?:不要|别放|不行|不放)|的)"
        // 「慢的不要快节奏的」「快歌不要慢歌」：逗号后面连着说了两条要求
        + @"|(?!有)[^，,我你他她它都也真太很挺]{1,6}?的?不要[^，,我你他她它都也真太很挺]{1,6}?(?:的|歌))";
    private static readonly Regex SetConstraintTailRegex = new(
        @"(?:[，,]\s*(?:(?:只要|最好|除了|尽量|多(?:来)?点|少(?:来)?点|不想)[^，,]*|别再" + SetRefusePlayGuard + @"[^，,]*|" + SetConstraintPhrase + @")"
        + @"|(?<=[歌])" + SetConstraintPhrase + @")$",
        RegexOptions.IgnoreCase);

    // 「某某的歌」后面还跟着别的话：评价或陈述（「都不合我口味」「我都很喜欢」）
    private static readonly Regex SetRemarkAfterArtistRegex = new(
        @"^.+?\s*的\s*(?:经典)?(?:老)?(?:歌|歌曲|音乐|曲子|代表作|金曲).+$",
        RegexOptions.IgnoreCase);

    private static bool IsStyleQualifier(string qualifier) => StyleQualifierRegex.IsMatch(qualifier);

    // 剥掉收尾的目的、客套、让步与逗号后的补充要求；剥完什么都不剩的（歌名本身就叫「谢谢」这种）保留原样。
    // 收尾会叠着好几层（「歌吧，谢谢」「歌，谢谢啦」「歌～谢谢～」），一层一层剥到不再变化为止。
    // 句尾的语气词只在成组点歌里剥：单曲点歌的歌名本身可能就是「你好吗」「我们结婚吧」这种（「推荐一首…」例外，见调用处）
    private static string StripRequestTails(string subject, bool stripParticles)
    {
        var stripped = subject;
        for (var pass = 0; pass < 4; pass++)
        {
            var next = NormalizeSongQuery(SetPurposeSuffixRegex.Replace(stripped, string.Empty));
            next = SetConstraintTailRegex.Replace(next, string.Empty).TrimEnd('，', ',', '、');
            if (stripParticles)
                next = SetTrailingParticleRegex.Replace(next, string.Empty).Trim();
            if (next == stripped)
                break;
            stripped = next;
        }
        return stripped.Length == 0 ? subject : stripped;
    }

    /// <summary>认出「编排一组」的请求；否定句、询问句和闲聊返回 null。</summary>
    public static DjSetRequest? TryParseSetRequest(
        string? text,
        int defaultCount = DjChatReplyParser.DefaultPlaySetSize)
    {
        var normalized = NormalizeSongQuery(text);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        // 含问号的多为询问句（"坂井泉水有几首歌？"），不误判为编排指令
        if (normalized.Contains('?') || normalized.Contains('？'))
            return null;

        var requiresMusicCue = false;
        var isEnglish = false;
        Match match = StrongSetQuantifierRequestRegex.Match(normalized);
        if (!match.Success)
            match = SetSuffixRequestRegex.Match(normalized);
        if (!match.Success)
            match = StrongSetVerbRequestRegex.Match(normalized);
        if (!match.Success)
        {
            match = WeakSetQuantifierRequestRegex.Match(normalized);
            requiresMusicCue = match.Success;
        }
        if (!match.Success)
        {
            match = WeakCurateVerbRequestRegex.Match(normalized);
            requiresMusicCue = match.Success;
        }
        if (!match.Success)
        {
            match = EnglishSetRequestRegex.Match(normalized);
            isEnglish = match.Success;
        }

        if (!match.Success)
            return null;

        var lead = normalized[..match.Index];
        if (IsNegatedIntent(lead) ||
            (isEnglish && Regex.IsMatch(lead, @"\b(?:don't|do\s+not|never|stop|no)\s*$", RegexOptions.IgnoreCase)))
            return null;

        var verb = match.Groups["verb"].Value;
        if (IsRecommendVerb(verb) && !IsValidRecommendLead(lead, isEnglish))
            return null;

        var rawSubject = match.Groups["subject"].Value.Trim();
        rawSubject = SetTrailingParticleRegex.Replace(rawSubject, string.Empty).Trim();
        // 书名号里的字都是歌名（「《我们结婚吧》」），不剥句尾的语气词
        var quotedTitle = rawSubject.Contains('《') || rawSubject.Contains('》');
        rawSubject = StripRequestTails(NormalizeSongQuery(rawSubject), stripParticles: !quotedTitle);
        if (requiresMusicCue && !SetMusicCueRegex.IsMatch(rawSubject))
            return null;

        rawSubject = Regex.Replace(rawSubject, @"\s*(?:的)?(?:专场|合集|串烧|歌单)$", string.Empty).Trim();
        if (isEnglish)
            rawSubject = Regex.Replace(rawSubject, @"\s+(?:songs?|tracks?|music)$", string.Empty, RegexOptions.IgnoreCase).Trim();

        if (string.IsNullOrWhiteSpace(rawSubject) || rawSubject.Length > 40)
            return null;

        // 「推荐」类句子只认到「某某的歌」为止：后面还跟着评价或陈述的，是在聊刚才听到的歌，不是在点歌
        if (IsRecommendVerb(verb) && SetRemarkAfterArtistRegex.IsMatch(rawSubject))
            return null;

        var artistMatch = SetArtistQualifierRegex.Match(rawSubject);
        var subject = rawSubject;
        var isArtistRequest = false;
        IReadOnlyList<string>? artistNames = null;
        if (artistMatch.Success)
        {
            var artist = NormalizeSongQuery(artistMatch.Groups["artist"].Value);
            if (!string.IsNullOrWhiteSpace(artist) && !IsStyleQualifier(artist))
            {
                // 「周杰伦和林俊杰」「邓丽君、周杰伦」：一次点了几位歌手，分开来轮着排。
                // 分开以后每一位都是曲风词的（「悲伤和伤感」）：说的是歌不是歌手，照旧整句去找；
                // 歌手和曲风词混着的（「周杰伦和摇滚」）：说不准哪几个字是名字，整句当歌手、不轮排
                artistNames = SplitArtistList(artist);
                if (artistNames is null || !artistNames.All(IsStyleQualifier))
                {
                    subject = artist;
                    isArtistRequest = true;
                    if (artistNames?.Any(IsStyleQualifier) == true)
                        artistNames = null;
                }
            }
        }
        else if (isEnglish && Regex.IsMatch(match.Value, @"\b(?:by|from)\s+", RegexOptions.IgnoreCase))
        {
            isArtistRequest = true;
        }

        if (string.IsNullOrWhiteSpace(subject) ||
            IsGenericMusicRequest(subject) ||
            Regex.IsMatch(subject, @"^(?:什么|哪些|哪个|哪首|谁|随便|几首|一组)"))
            return null;

        var count = ParseRequestedSetCount(match.Groups["num"].Value, defaultCount);
        return new DjSetRequest(
            Title: subject,
            Query: subject,
            Count: count,
            IsArtistRequest: isArtistRequest,
            // 几位歌手轮着排满要的首数；没分开出几位歌手的（只有一位，或「悲伤和伤感」这种说的不是歌手）照旧整句去找
            ItemQueries: artistNames is { } names && isArtistRequest
                ? Enumerable.Range(0, count).Select(index => names[index % names.Count]).ToArray()
                : null);
    }

    // 「周杰伦和林俊杰」「周杰伦的和林俊杰」「邓丽君、周杰伦」「五月天还有周杰伦」：一次点了几位歌手。
    // 有顿号先按顿号分，顿号之间再用「和 / 与 / 还有」分；分开以后每一段都得是完整的名字（至少两个字、
    // 前后不空），分不干净时这一个连接词只在名字里面（「刘和刚」），整段当成一位；
    // 连接词不止一处又分不干净的（「周杰伦、刘和刚和林俊杰」）说不准哪几个字是名字，不拆。
    // 顿号后面又跟着连接词的、名字带引号的（「刘和刚」和「周杰伦」）也说不准，都不拆。
    // 每一位至少两个字、至多四位；不是在数歌手时返回 null
    internal static IReadOnlyList<string>? SplitArtistList(string artist)
    {
        if (artist.IndexOfAny(QuoteChars) >= 0)
            return null;
        var parts = artist.Split('、').Select(part => part.Trim().TrimStart('的')).ToList();
        // 顿号后面又跟着连接词的（「周杰伦、和林俊杰」）：说不准名字从哪个字开始，不算
        if (parts.Skip(1).Any(part => ConnectorLeadRegex.IsMatch(part)))
            return null;
        var names = new List<string>();
        foreach (var part in parts)
        {
            if (SplitByConnectors(part) is not { } pieces)
                return null;
            // 每一段末尾的「合唱」不是名字的一部分
            names.AddRange(pieces.Select(piece => ArtistNameSuffixRegex.Replace(piece.Trim(), string.Empty).Trim('的')));
        }

        names = names.Where(name => name.Length > 0).ToList();
        return names.Count is < 2 or > 4 || names.Any(name => name.Length < 2)
            ? null
            : names;
    }

    private static readonly char[] QuoteChars = ['「', '」', '『', '』', '“', '”'];
    private static readonly Regex ConnectorLeadRegex = new(@"^(?:以及|还有|加上|或者|和|与|跟|或)");

    // 按连接词分开；有一边是空的或只剩一个字的，说明这几个字是名字的一部分，整段当成一位。
    // 连接词不止一处又分不干净的（「刘和刚和林俊杰」）：说不准哪几个字是名字，返回 null
    private static IReadOnlyList<string>? SplitByConnectors(string part)
    {
        if (!ArtistListSeparatorRegex.IsMatch(part))
            return [part];
        var pieces = ArtistListSeparatorRegex.Split(part);
        if (pieces.Length >= 2 && pieces.All(piece => piece.Trim().Length >= 2))
            return pieces;
        return ArtistListSeparatorRegex.Matches(part).Count == 1 ? [part] : null;
    }

    private static readonly Regex ArtistListSeparatorRegex = new(@"(?:的)?\s*(?:以及|还有|加上|或者|和|与|跟|或)\s*(?:的)?");
    // 「周杰伦的歌和林俊杰」「周杰伦和林俊杰合唱」：每一段末尾的「的歌」「合唱」不是名字的一部分
    private static readonly Regex ArtistNameSuffixRegex = new(@"(?:的)?(?:经典|老)?(?:歌曲|歌|音乐|曲子|代表作|金曲|合唱|对唱)$");

    private static int ParseRequestedSetCount(string? token, int defaultCount = DjChatReplyParser.DefaultPlaySetSize)
    {
        var fallback = Math.Clamp(defaultCount, DjChatReplyParser.MinPlaySetSize, DjChatReplyParser.MaxPlaySetSize);
        if (string.IsNullOrWhiteSpace(token))
            return fallback;

        var trimmed = token.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
            return Math.Clamp(numeric, DjChatReplyParser.MinPlaySetSize, DjChatReplyParser.MaxPlaySetSize);

        return trimmed switch
        {
            "两" or "二" => 2,
            "三" => 3,
            "四" => 4,
            "五" => 5,
            "六" => 6,
            "七" => 7,
            "八" => 8,
            "九" => 9,
            "十" => 10,
            _ => fallback
        };
    }

    /// <summary>认出点歌请求；只认显式动词或书名号歌名，否定句、询问句和闲聊返回 null。</summary>
    public static DjSongRequest? TryParseSongRequest(string? text)
    {
        var normalized = NormalizeSongQuery(text);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        var explicitMatch = Regex.Match(
            normalized,
            @"^(?:请|麻烦|帮我|给我|你帮我|你给我)?\s*再?\s*(?:帮我|给我)?\s*(?<verb>播放|放一下|放下|放|听一下|听下|听|来一首|来首|换一首|换首|点一首|点首|我想听|想听|推荐一首|推荐首|推一首|推首)\s*(?:一首|首)?\s*(?<query>.+)$",
            RegexOptions.IgnoreCase);
        if (!explicitMatch.Success)
        {
            // 第二条无行首锚定：覆盖"能不能播放X"类句式。匹配起点若落在否定语境内
            // （"不想听/不要听/别再放/停止播放 X"——否定词与动词间可夹再/想/要等修饰词），
            // 判定否定意图不解析，防从否定词后截取出播放指令
            explicitMatch = Regex.Match(
                normalized,
                @"(?:(?<verb>播放|放一下|放下|放|听一下|听下|听|来一首|来首|换一首|换首|点一首|点首|我想听|想听)\s+|(?<verb>推荐一首|推荐首|推一首|推首)\s*)(?:一首|首)?\s*(?<query>.+)$",
                RegexOptions.IgnoreCase);
            if (explicitMatch.Success)
            {
                var lead = normalized[..explicitMatch.Index];
                if (IsNegatedIntent(lead) ||
                    (IsRecommendVerb(explicitMatch.Groups["verb"].Value) && !IsValidRecommendLead(lead, isEnglish: false)))
                    return null;
            }
        }

        if (explicitMatch.Success)
        {
            // 收尾的「来听听」「谢谢」同样不是歌名的一部分；书名号外面的语气词（「《晴天》啦」）也在这里剥掉
            var rawQuery = StripRequestTails(explicitMatch.Groups["query"].Value, stripParticles: false);
            if (IsRecommendVerb(explicitMatch.Groups["verb"].Value))
            {
                if (normalized.Contains('?') || normalized.Contains('？'))
                    return null;
                rawQuery = SetTrailingParticleRegex.Replace(rawQuery.Trim(), string.Empty).Trim();
            }

            var search = NormalizeSearchQuery(rawQuery);
            return !string.IsNullOrWhiteSpace(search.Query) && !IsGenericMusicRequest(search.Query)
                ? new DjSongRequest(search.Query, RequiresConfidentMatch: false, search.IsArtistRequest, search.Artist, search.Title)
                : null;
        }

        // 书名号/引号整段包裹 = 显式歌名信号：与问候语撞名的歌（《晚安》《在吗》）靠它
        // 秒播逃生，没人用书名号打招呼；跳过闲聊守卫，仍受下方精确匹配预检把关
        var isExplicitTitle = Regex.IsMatch(text!.Trim(), @"^[《“""](.{1,24})[》”""]$");

        if (!LooksLikeBareSongTitle(normalized, isExplicitTitle))
            return null;

        return new DjSongRequest(normalized, RequiresConfidentMatch: true, IsArtistRequest: false, Artist: null, Title: normalized);
    }

    /// <summary>把点歌关键词拆成检索词，并认出其中的歌手与歌名（“李荣浩 - 麻雀”“周杰伦的晴天”）。</summary>
    public static DjSongQuery NormalizeSearchQuery(string? query)
    {
        var normalized = NormalizeSongQuery(query);

        // 模式 1：歌手专场点歌，如"李荣浩的歌" / "周杰伦的音乐"
        var artistOnlyMatch = Regex.Match(
            normalized,
            @"^(?<artist>.+?)\s*的\s*(?:歌|歌曲|音乐)$",
            RegexOptions.IgnoreCase);
        if (artistOnlyMatch.Success)
        {
            var artist = NormalizeSongQuery(artistOnlyMatch.Groups["artist"].Value);
            // 按普通关键词去找，与「推荐几首悲伤的歌」那一头的搜索词一致
            if (!string.IsNullOrWhiteSpace(artist) && IsStyleQualifier(artist))
                return new DjSongQuery(normalized, IsArtistRequest: false, Artist: null, Title: null);
            if (!string.IsNullOrWhiteSpace(artist) && !IsGenericMusicRequest(artist))
                return new DjSongQuery(artist, IsArtistRequest: true, Artist: artist, Title: null);
        }

        // 模式 2：显式横杠连接，如"李荣浩 - 麻雀"
        var dashMatch = Regex.Match(
            normalized,
            @"^(?<artist>.+?)\s*[-—–]\s*(?<title>.+)$");
        if (dashMatch.Success)
        {
            var artist = NormalizeSongQuery(dashMatch.Groups["artist"].Value);
            var title = NormalizeSongQuery(dashMatch.Groups["title"].Value);
            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
                return new DjSongQuery($"{artist} {title}", IsArtistRequest: false, Artist: artist, Title: title);
        }

        // 模式 3："歌手 的 歌名"，如"李荣浩的麻雀" / "周杰伦的晴天"
        var artistSongMatch = Regex.Match(
            normalized,
            @"^(?<artist>.+?)\s*的\s*(?<title>.+)$");
        if (artistSongMatch.Success)
        {
            var artist = NormalizeSongQuery(artistSongMatch.Groups["artist"].Value);
            var title = NormalizeSongQuery(artistSongMatch.Groups["title"].Value);
            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title) && !IsGenericMusicRequest(artist))
                return new DjSongQuery($"{artist} {title}", IsArtistRequest: false, Artist: artist, Title: title);
        }

        return new DjSongQuery(normalized, IsArtistRequest: false, Artist: null, Title: normalized);
    }

    /// <summary>模型只发了单曲点歌、而听众要的是一组时，把这首保留为首曲，其余按主题补齐。</summary>
    public static DjPlaybackCommand UpgradeSinglePlayToSet(string singlePlayQuery, DjSetRequest requestedSet)
    {
        var queries = new List<string>();
        var normalizedSingle = NormalizeForMusicCompare(singlePlayQuery);
        var normalizedSetQuery = NormalizeForMusicCompare(requestedSet.Query);
        // 若模型给出了具体首曲（例如 "坂井泉水 負けないで"），保留为第 1 首，再用主题词补齐整组
        if (!string.IsNullOrWhiteSpace(normalizedSingle) &&
            !string.Equals(normalizedSingle, normalizedSetQuery, StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(singlePlayQuery.Trim());
        }

        // 一次点了几位歌手的：首曲之后从第二位轮起，免得同一位连着来两首
        if (requestedSet.ItemQueries is { } artistNames)
            queries.AddRange(artistNames.Skip(queries.Count > 0 ? 1 : 0));

        return new DjPlaybackCommand(
            DjPlaybackAction.PlaySet,
            requestedSet.Query,
            queries,
            requestedSet.Count,
            Title: requestedSet.Title)
        {
            FallbackKind = requestedSet.IsArtistRequest ? DjSetFallbackKind.Artist : DjSetFallbackKind.Unspecified,
        };
    }

    /// <summary>
    /// 模型台词答应了播放、编排或推歌，却漏带控制块（或对「编排一组」只点了单曲）时，
    /// 按听众原话补出该执行的指令。台词是拒绝语气、或本轮带了设置变更时不补。
    /// 返回 null 表示不用补，照模型给的指令执行。
    /// </summary>
    public static DjCommandPatch? PatchOmittedCommand(
        string? userText,
        string? replyText,
        DjPlaybackCommand? command,
        bool hasSettingChanges,
        int defaultPlaySetSize = DjChatReplyParser.DefaultPlaySetSize)
    {
        if (LooksLikeRefusal(replyText))
            return null;

        if (command is null)
        {
            // 本轮模型明确要改设置：原话里顺带提到的歌名不再当成点歌
            if (hasSettingChanges)
                return null;

            // 一句话里连着点了几样（「放一首晴天，再来一首夜曲」）：按原话补出一整组
            if (TryBuildChainedRequests(userText, defaultPlaySetSize) is { } chained)
                return new DjCommandPatch(chained);

            if (TryParseSetRequest(userText, defaultPlaySetSize) is { } requestedSet)
            {
                return new DjCommandPatch(new DjPlaybackCommand(
                    DjPlaybackAction.PlaySet,
                    requestedSet.Query,
                    requestedSet.ItemQueries ?? Array.Empty<string>(),
                    requestedSet.Count,
                    Title: requestedSet.Title)
                {
                    FallbackKind = requestedSet.IsArtistRequest ? DjSetFallbackKind.Artist : DjSetFallbackKind.Unspecified,
                });
            }

            // 只认带动词的点歌：没说动词的裸歌名（弱命中）可能是闲聊，不补
            if (TryParseSongRequest(userText) is { RequiresConfidentMatch: false } song)
                return new DjCommandPatch(new DjPlaybackCommand(DjPlaybackAction.Play, song.Query, Array.Empty<string>(), 0), song.IsArtistRequest);

            // 台词是反问澄清（“想听什么风格？”）或已自己点名了曲目时不补泛推荐：
            // 前者是模型在等回答，后者会让气泡点名的歌与实际播出的不一致
            if (IsFreshRecommendationRequest(userText) && !LooksLikeClarificationOrNamedSong(replyText))
                return new DjCommandPatch(new DjPlaybackCommand(DjPlaybackAction.RecommendMore, null, Array.Empty<string>(), 0));

            return null;
        }

        // 听众要的是一组，模型只点了单曲：保留模型点的这首作首曲，其余按主题补齐
        if (command.Action == DjPlaybackAction.Play && TryParseSetRequest(userText, defaultPlaySetSize) is { } set)
            return new DjCommandPatch(UpgradeSinglePlayToSet(command.Query!, set));

        return null;
    }

    // 整句正好是一句播控说法才算：光说「继续」不算（多半是在回答 DJ 的提问），带问号、带别的要求的也不算
    private static readonly Regex PlaybackControlRegex = new(
        @"^(?:帮我|请你?|麻烦)?(?:暂停(?:播放|一下)?|先暂停(?:一下)?|继续播放|恢复播放|接着播放|继续放|接着放|下一首(?:歌)?|切歌|(?:切到?|跳到|换到?)下一首)$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 整句正好是一句播控说法（「暂停」「下一首」「继续播放」）时给出对应的播放指令，否则返回 null。
    /// 配不配模型都直接执行，不等模型发指令：没网络或模型不稳时照样能控制播放。
    /// 光说「继续」不算，照旧交给模型——它多半是在回答 DJ 的提问。
    /// </summary>
    public static DjPlaybackAction? TryParsePlaybackControl(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (!PlaybackControlRegex.IsMatch(trimmed))
            return null;
        if (trimmed.Contains("暂停"))
            return DjPlaybackAction.Pause;
        return trimmed.Contains("下一首") || trimmed.Contains("切歌")
            ? DjPlaybackAction.Next
            : DjPlaybackAction.Resume;
    }

    /// <summary>本地认出播控说法后 DJ 回的那一句，两端共用。</summary>
    public static string DescribePlaybackControl(DjPlaybackAction action) => action switch
    {
        DjPlaybackAction.Pause => AppLanguage.T("好，先暂停。", "OK, pausing."),
        DjPlaybackAction.Next => AppLanguage.T("好，下一首。", "OK, next track."),
        _ => AppLanguage.T("好，接着放。", "OK, resuming."),
    };

    /// <summary>
    /// 没有可用的大模型时按本地规则得出的指令：求推荐、编排一组、点歌依次认，都不是就返回 null。
    /// 点的是某位歌手的歌时按「只要一首的歌手专场」给出，沿用专场只从这位歌手里取的规则。
    /// 返回的指令带 <see cref="DjPlaybackCommand.RequiresConfidentMatch"/> 时，要先确认搜得到对得上的歌再执行。
    /// </summary>
    public static DjPlaybackCommand? BuildLocalPlaybackCommand(string? text, int defaultCount)
    {
        if (IsFreshRecommendationRequest(text))
            return new DjPlaybackCommand(DjPlaybackAction.RecommendMore, null, Array.Empty<string>(), 0);

        if (TryBuildChainedRequests(text, defaultCount) is { } chained)
            return chained;

        if (TryParseSetRequest(text, defaultCount) is { } set)
            return new DjPlaybackCommand(DjPlaybackAction.PlaySet, set.Query, set.ItemQueries ?? Array.Empty<string>(), set.Count, set.Title)
            {
                FallbackKind = set.IsArtistRequest ? DjSetFallbackKind.Artist : DjSetFallbackKind.Unspecified,
            };

        if (TryParseSongRequest(text) is not { } song)
            return null;

        return song.IsArtistRequest
            ? new DjPlaybackCommand(DjPlaybackAction.PlaySet, song.Query, Array.Empty<string>(), 1)
            {
                FallbackKind = DjSetFallbackKind.Artist,
            }
            : new DjPlaybackCommand(DjPlaybackAction.Play, song.Query, Array.Empty<string>(), 0)
            {
                RequiresConfidentMatch = song.RequiresConfidentMatch,
            };
    }

    /// <summary>
    /// 一句话里连着点了几样：「放一首晴天，再来一首夜曲」「放一首晴天，另外来两首轻音乐」。
    /// 逗号后面另起一个点歌的才算，按说的顺序合成一组；句尾的客套话与问句（「，谢谢」「，可以吗」）先去掉。
    /// 有一段是别的意思（对前一个的补充要求「，要 Live 版本的」、控制指令「，声音小一点」、改口「，换一首夜曲」）、
    /// 认不出、或只是不带动词的裸歌名（弱命中）时整句不认，返回 null。
    /// </summary>
    public static DjPlaybackCommand? TryBuildChainedRequests(
        string? text,
        int defaultCount = DjChatReplyParser.DefaultPlaySetSize)
    {
        // 收尾的客套话与问句（「…，再来一首夜曲，谢谢」「…，再放一首稻香，可以吗」）不是在点哪一首
        var normalized = NormalizeSongQuery(ChainedTrailingTalkRegex.Replace(NormalizeSongQuery(text), string.Empty));
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Contains('?') || normalized.Contains('？'))
            return null;
        var clauses = Regex.Split(normalized, @"[，,]").Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
        if (clauses.Count < 2)
            return null;

        var items = new List<string>();
        var labels = new List<string>();
        // 第一段要是成组的，整组的回填词跟着它：逐首没凑齐要的首数时还能按这一组补
        string? setQuery = null;
        var setFallback = DjSetFallbackKind.Unspecified;
        for (var i = 0; i < clauses.Count; i++)
        {
            var clause = i > 0 ? RewriteChainedLead(clauses[i]) : clauses[i];
            if (i > 0 && !ChainedRequestLeadRegex.IsMatch(clause))
                return null;
            if (!TryCollectChainedRequest(clause, defaultCount, items, labels, out var set))
                return null;
            if (i == 0 && set is not null)
            {
                setQuery = set.Query;
                setFallback = set.IsArtistRequest ? DjSetFallbackKind.Artist : DjSetFallbackKind.Unspecified;
            }
        }

        if (items.Count is < 2 or > DjChatReplyParser.MaxPlaySetSize)
            return null;
        // 第一段是单首时没有整组的回填词：哪一首没找到就少一首，不拿第一首的别的版本凑数。
        // 第一段是成组的时整组的名字沿用它的关键词，本地规则的那句回话读起来才顺（「编排一组周杰伦的歌」）
        return new DjPlaybackCommand(
            DjPlaybackAction.PlaySet,
            setQuery,
            items,
            items.Count,
            Title: setQuery is null ? string.Join("、", labels) : null)
        {
            FallbackKind = setFallback,
        };
    }

    // 逗号后面另起一个点歌的开头：动词后面跟着几首（「再来一首夜曲」「然后放一首稻香」「来两首快歌」）。
    // 只带动词的不算（「，听太多了」「，来点周杰伦的」）。「换一首」是在改口不是加点歌，也不算
    private static readonly Regex ChainedRequestLeadRegex = new(
        @"^(?:来|放|播放|播|点|听|推荐|推)(?:一|两|二|三|四|五|几|多|\d+)?首");

    // 一句话末尾的客套话与问句，前面有逗号才认（歌名后面不带逗号的语气词是歌名的一部分，「我们结婚吧」）
    private static readonly Regex ChainedTrailingTalkRegex = new(
        @"(?:[，,]\s*(?:谢谢|多谢|感谢|拜托|麻烦了?)[啦呀哦哟哈～~]*|[，,]\s*(?:好吗|行吗|可以吗|行不行|好不好|可不可以))[。！!～~\s]*$");

    // 「然后来一首稻香」「顺便推荐一首稻香」「还有一首夜曲」：去掉开头的连接词，「还有」换成「来」，后面的规则就认得
    private static string RewriteChainedLead(string clause)
        => Regex.Replace(clause, @"^(?:再|然后|接着|顺便|另外|还有|也)+", matcher => matcher.Value.Contains('还') ? "来" : string.Empty);

    // 「一首」「几首」这种只剩量词的，不是在点哪一首；带语气词的（「一首吧」「再来一首好吗」）去掉语气词再看。
    // 歌名自己以语气词结尾的（「你好吗」「我们结婚吧」）去掉以后还剩字，照算是歌名
    private static bool IsPlaceholderQuery(string query)
    {
        var trimmed = SetTrailingParticleRegex.Replace(query.Trim(), string.Empty).Trim();
        return trimmed.Length == 0 ||
               Regex.IsMatch(trimmed, @"^(?:(?:一|两|二|三|几|多|\d+)?首|一)$") ||
               IsGenericMusicRequest(query);
    }

    private static bool TryCollectChainedRequest(
        string clause, int defaultCount, List<string> items, List<string> labels, out DjSetRequest? set)
    {
        set = TryParseSetRequest(clause, defaultCount);
        if (set is not null)
        {
            // 这一段自己就是几首：成组的那几位的名字，或者同一位重复要的首数
            items.AddRange(set.ItemQueries ?? Enumerable.Repeat(set.Query, Math.Max(1, set.Count)));
            labels.Add(set.Title);
            return true;
        }

        if (TryParseSongRequest(clause) is not { RequiresConfidentMatch: false } song || IsPlaceholderQuery(song.Query))
            return false;

        items.Add(song.Query);
        // 歌名后面的语气词照留：分不清是语气词还是歌名的一部分（「我们结婚吧」），与单曲点歌一致
        labels.Add(song.Title ?? song.Query);
        // 「放周杰伦的歌」：只点了歌手没点歌名，按一首的歌手专场算
        if (song.IsArtistRequest)
            set = new DjSetRequest(song.Query, song.Query, 1, IsArtistRequest: true);
        return true;
    }

    /// <summary>首条不可信时整次搜索作废。首条可信时，后续取流也只能在同一批可信候选中重试。</summary>
    public static IReadOnlyList<OnlineTrack> SelectConfidentCandidates(string query, IReadOnlyList<OnlineTrack> hits)
    {
        if (hits.Count == 0 || !IsConfidentMusicMatch(query, hits[0]))
            return [];

        return hits.Where(hit => IsConfidentMusicMatch(query, hit) &&
                                 !CandidateRanker.IsUnwantedVersion(hit, query)).ToList();
    }

    /// <summary>搜索结果与点歌关键词是不是对得上：裸歌名这类弱命中要过了这一关才算真的点这首歌。</summary>
    public static bool IsConfidentMusicMatch(string? query, OnlineTrack? track)
    {
        var normalizedQuery = NormalizeForMusicCompare(query);
        if (string.IsNullOrWhiteSpace(normalizedQuery) || track is null)
            return false;

        var title = NormalizeForMusicCompare(track.Title);
        var artist = NormalizeForMusicCompare(track.Artist);
        if (normalizedQuery == title || normalizedQuery == artist)
            return true;

        return title.Length > 0 && normalizedQuery.Length >= 5 &&
               (title.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
                normalizedQuery.Contains(title, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>去掉大小写、空白与标点，用来比较两个歌名或歌手名是否相同。</summary>
    public static string NormalizeForMusicCompare(string? value)
    {
        return Regex.Replace((value ?? string.Empty).ToLowerInvariant(), @"[\s""'“”‘’《》<>。.!！?？,，;；:\-_/\\]+", "");
    }

    /// <summary>去掉首尾的引号、书名号与标点，并把空白压成一个空格。</summary>
    public static string NormalizeSongQuery(string? text)
    {
        var value = (text ?? string.Empty).Trim();
        value = Regex.Replace(value, @"^[\s""'“”‘’《<]+|[\s""'“”‘’》>。.!！]+$", "");
        value = Regex.Replace(value, @"\s+", " ");
        return value.Trim();
    }

    private static bool LooksLikeBareSongTitle(string text, bool isExplicitTitle = false)
    {
        if (text.Length is < 1 or > 24)
            return false;
        // 启发式守卫只对裸打文本生效：书名号显式歌名是强信号，跳过
        if (!isExplicitTitle)
        {
            if (Regex.IsMatch(text, @"[?？,，。.!！;；:]"))
                return false;
            // 问候/招呼开头不是歌名；乐库里存在与问候语同名的歌（如《在吗》）时，
            // 裸歌名路径会抢答成点歌，必须在此拦下（想点这些名字用"放/听/播放"动词句式
            // 或加书名号）
            if (Regex.IsMatch(text, @"^(为什么|怎么|如何|你好|您好|谢谢|多谢|再见|拜拜|晚安|在吗|在不在|在么|哈喽|哈啰|嗨|喂|你是谁|你叫什么|辛苦了|早|上午好|中午好|下午好|晚上好)", RegexOptions.IgnoreCase)
                || Regex.IsMatch(text, @"^(hi|hello|hey)(\s|$)", RegexOptions.IgnoreCase))
                return false;
            // 句中带疑问/寒暄用语、或句末带语气助词的是闲聊问句，不是歌名
            if (Regex.IsMatch(text, @"什么|怎么|怎样|咋样|咋办|如何|多少|几点|有没有|是不是|能不能|会不会|好不好|行不行|哪个|哪些|哪首|天气|气温|温度|下雨")
                || Regex.IsMatch(text, @"[吗么呢吧啊呀哦喔哈啦呗嘛]$"))
                return false;
            if (Regex.IsMatch(text, @"^(换|切|跳过|下一首|上一首|换歌|换一首|切歌|暂停|继续|播放|停止|快进|后退)"))
                return false;
        }

        return Regex.IsMatch(text, @"^[\p{IsCJKUnifiedIdeographs}A-Za-z0-9\s\-'&.]+$");
    }

    private static bool IsGenericMusicRequest(string text)
    {
        return Regex.IsMatch(
            text,
            @"^(?:歌|歌曲|音乐|曲子|一首歌|首歌|点歌|新歌|一遍|一次|一会|一会儿|(?:好听|别|其他|同类型|类似|相似|没听过)的?(?:歌|歌曲|音乐|曲子)?)$",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// 判定动词前引导文本是否构成否定语境：从尾部剥去常见修饰词链（再/想/要/一下/给我等）
    /// 后若以否定词收尾（"不想再/不要/别再/停止"），视为否定意图，不得截取出播放指令。
    /// 单纯否定字眼不紧贴动词时不误伤："今天心情不好，想听 X"剥链后以"好"/标点收尾，仍为正向。
    /// </summary>
    private static bool IsNegatedIntent(string lead)
    {
        if (string.IsNullOrEmpty(lead))
            return false;
        // "能不能/会不会/要不要/想不想/可不可以"是 A-不-A 委婉请求句式，不是否定；
        // 只有其后再出现真正的否定词（如"能不能不放"）才算否定意图
        var strippedPolite = Regex.Replace(
            lead,
            @"(?:能不能|会不会|要不要|想不想|可不可以|行不行|好不好)\s*(?:再|帮|给|我|你|您|一下|点)*$",
            "");
        if (strippedPolite.Length != lead.Length)
            return false;
        var trimmed = Regex.Replace(lead, @"(再|想|要|一下|点|了|会|能|得|给|我|你|您)+$", "");
        return Regex.IsMatch(trimmed, @"(不|别|莫|勿|没|停止)$");
    }

    private static bool IsRecommendVerb(string? verb)
        => !string.IsNullOrEmpty(verb) &&
           (verb.StartsWith("推", StringComparison.Ordinal) ||
            verb.Equals("recommend", StringComparison.OrdinalIgnoreCase));

    private static readonly Regex ChineseRecommendLeadWhitelistRegex = new(
        @"^(?:(?:请问|请|麻烦|拜托|你|您|帮我|给我|为我|能不能|能否|能|可以|可不可以|我想让你|我要你|我想请你|麻烦你|想请|想让|再|还|就|那就|顺便|也|随便|快|先|继续)\s*)*$",
        RegexOptions.IgnoreCase);

    private static readonly Regex EnglishRecommendLeadWhitelistRegex = new(
        @"^(?:(?:please|can\s+you|could\s+you|would\s+you|will\s+you|help\s+me|go\s+ahead\s+and|maybe|just|also|then)\s*)*$",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// 仅在「推荐」所在分句的前导词属于向 DJ 请求的礼貌/祈使前缀时放行；
    /// 拦截反向推荐（"我给你推荐…"、"给你推荐…"、"I recommend…"）、第三人称陈述（"朋友推荐…"、"有人推荐…"）
    /// 以及感谢/回顾/追问（"谢谢推荐…"、"你之前推荐…"、"为什么推荐…"）。
    /// </summary>
    private static bool IsValidRecommendLead(string lead, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(lead))
            return true;

        var sep = lead.LastIndexOfAny(['，', ',', '。', '；', ';', '！', '!', '\r', '\n']);
        var clauseLead = (sep >= 0 ? lead[(sep + 1)..] : lead).Trim();
        if (clauseLead.Length == 0)
            return true;

        return isEnglish
            ? EnglishRecommendLeadWhitelistRegex.IsMatch(clauseLead)
            : ChineseRecommendLeadWhitelistRegex.IsMatch(clauseLead);
    }

    /// <summary>
    /// 台词是否为拒绝语义（找不到/无法播放等）。LLM 已明确拒绝或未找到曲目时，
    /// 即使用户文本能解析出点歌意图，自愈逻辑也不得推翻其判断强制播放。
    /// 只收高置信拒绝词："抱歉/版权/下架"在正向答应台词中共现率偏高（"抱歉让你久等，
    /// 这就安排"/"版权方冷门但我找到了"），纳入会误拦真实承诺。
    /// </summary>
    public static bool LooksLikeRefusal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return Regex.IsMatch(
            text,
            @"找不到|搜不到|没有找到|没能找到|没法|无法|暂时不|暂时没|不能播|sorry|cannot|can't|couldn't|unable|not available|no result",
            RegexOptions.IgnoreCase);
    }

    // 定向播放的动词与写法，中文与英文各一份。逐个看它前面是不是否定词：
    // 有一处没被否定，整句就按正向请求处理。「播放」必须排在单字前：
    // 否则「停止播放」里的「放」会被单独看成一处没被否定的动词
    private const string PlaybackVerbPattern =
        @"播放|放|播|听|来[一二三四五六七八九十两\d]+首|来首|来点|来些|点[一二三四五六七八九十两\d]*首|改成|换|推荐";
    private const string EnglishPlaybackVerbPattern =
        @"\b(?<lead>(?:[\w']+\s+){0,3})(?:play(?:ing)?|listen(?:ing)?\s+to)\b";
    private const string EnglishNegationPattern = @"\b(?:don'?t|do\s+not|stop|no\s+longer|not|won'?t|can'?t|never)\b";

    /// <summary>
    /// 听众这句话是在拒绝或叫停某首歌（"别放晴天了""不想听周杰伦了""停止播放"），话里又没有任何正向的
    /// 点播或求推荐。只认紧贴动词的否定词："今天心情不好，想听 X"与"没听过这位歌手，放一首他的"
    /// 都算正向。这里只回答这句话是不是拒绝；拦模型的指令用 <see cref="PlaysRefusedSong"/>。
    /// </summary>
    public static bool RefusesPlayback(string? text)
        => RefusalText(text) is { } normalized && NegatedPlaybackVerbs(normalized) is { Count: > 0 };

    /// <summary>
    /// 听众在拒绝某首歌（<see cref="RefusesPlayback"/>），而模型点的正是被拒的那一首："别放晴天了"，
    /// 模型却回了放《晴天》。被拒的是哪一首从听众原话里取（否定动词后面到停顿为止的那一段，
    /// 「周杰伦的歌」只看「周杰伦」）；认得出来、而模型点的是别的歌时不算，DJ 顺势换一首别的歌照常。
    /// 说的是"这首""这首歌"时拿 <paramref name="currentTitle"/>（正在播的那一首的歌名）去比。
    /// 泛指的说法（"别放音乐了"）与认不出被拒的是哪一首的（"停止播放""别放了"）一样，点了什么都算。
    /// 只管点歌与编排：下一首、暂停、求推荐等指令不经过这里。
    /// </summary>
    public static bool PlaysRefusedSong(string? text, DjPlaybackCommand? command, string? currentTitle = null)
    {
        if (command is null || command.Action is not (DjPlaybackAction.Play or DjPlaybackAction.PlaySet)
            || RefusalText(text) is not { } normalized
            || NegatedPlaybackVerbs(normalized) is not { } verbs)
            return false;

        var subjects = new List<string>();
        var aboutCurrentSong = false;
        foreach (var verb in verbs)
        {
            var refused = RefusedSubject(normalized[(verb.Index + verb.Length)..]);
            // 「周杰伦和陈奕迅」一次拒了两位，分开比
            foreach (var piece in Regex.Split(refused, @"和|与|跟|还有|以及|\bor\b|&", RegexOptions.IgnoreCase))
            {
                if (RefersToCurrentSong(piece))
                {
                    aboutCurrentSong = true;
                    continue;
                }
                var subject = TrimRefusedSubject(piece);
                // 一个字的、泛指的（「歌」「音乐」）都说不出是哪一首
                if (subject.Length < 2 || IsGenericRefusalSubject(subject))
                    continue;
                subjects.Add(subject);
            }
        }
        if (aboutCurrentSong && !string.IsNullOrWhiteSpace(currentTitle))
            subjects.Add(currentTitle);

        // 说不出被拒的是哪一首：点了什么都算
        if (subjects.Count == 0)
            return true;

        return CommandTargets(command).Any(target => subjects.Any(subject => Mentions(target, subject)));
    }

    // 归一之后再看是不是拒绝句。话里还有能认出的「编排一组」或求推荐时以它为准（"别放周杰伦了，安排几首陈奕迅的歌"）：
    // 这两类写法不一定带动词表里的字。单首点歌不用单列，它的显式写法都带着动词表里的字
    private static string? RefusalText(string? text)
    {
        var normalized = NormalizeSongQuery(text);
        if (string.IsNullOrWhiteSpace(normalized) || TryParseSetRequest(text) is not null || IsFreshRecommendationRequest(text))
            return null;
        return normalized;
    }

    // 句中的播放动词，每一处前面都得有紧贴的否定词；有一处没有就返回 null，整句按正向请求处理。
    // 紧跟在一个动词后面的动词字多半是歌名的一部分（「别放听海」），不单独算一处
    private static List<Match>? NegatedPlaybackVerbs(string normalized)
    {
        var verbs = new List<Match>();
        var end = -1;
        foreach (Match match in Regex.Matches(normalized, PlaybackVerbPattern))
        {
            if (match.Index != end)
            {
                if (!IsNegatedIntent(normalized[..match.Index]))
                    return null;
                verbs.Add(match);
            }
            end = match.Index + match.Length;
        }
        // 英文的否定词在动词前的几个词里（don't want to play / stop playing）
        foreach (Match match in Regex.Matches(normalized, EnglishPlaybackVerbPattern, RegexOptions.IgnoreCase))
        {
            if (!Regex.IsMatch(match.Groups["lead"].Value, EnglishNegationPattern, RegexOptions.IgnoreCase))
                return null;
            verbs.Add(match);
        }
        return verbs;
    }

    // 被拒的是哪一首：动词后面到停顿或句尾语气词为止的那一段，开头的书名号、引号不算。
    // 英文的歌名里有空格，不在空格处断，只在 anymore、please 这类收尾的词前断
    private static string RefusedSubject(string tail)
    {
        var trimmed = Regex.Replace(tail, @"^[\s\p{P}]+", string.Empty);
        var cut = Regex.Match(
            trimmed,
            @"\p{P}|了|吧|啦|啊|呢|呀|嘛|哦|呗|\b(?:anymore|again|instead|please|(?:for|right)\s+now|at\s+all)\b",
            RegexOptions.IgnoreCase);
        return cut.Success ? trimmed[..cut.Index] : trimmed;
    }

    // 「这首」「那首歌」「它」「this one」说的是正在播的那一首，没说出是哪一首。
    // 「那」后面不是量词的不算：那英、那一年是名字
    private static bool RefersToCurrentSong(string subject)
        => Regex.IsMatch(subject, @"^(?:这|那)(?:一)?(?:首|个|支|条|段)?(?:的)?(?:歌|曲|曲子|歌曲|音乐)?$")
           || Regex.IsMatch(subject, @"^(?:它|当前|现在|正在|this\b|that\b|it\b|these\b|those\b)", RegexOptions.IgnoreCase);

    // 「周杰伦的歌」「那英的」说的是人，「Jay Chou's songs」「anything by Jay Chou」也是：尾上的「的歌」「的」去掉再比。
    // 「那个男人」「这首周杰伦的歌」带着开头的指示词，只去掉指示词那几个字
    private static string TrimRefusedSubject(string subject)
        => Regex.Replace(
            subject,
            @"的(?:歌儿|歌|歌曲|音乐|曲子)$|的$|(?:'s|s)\s+(?:music|songs?)$|^(?:anything|any\s+(?:songs?|tracks?)|songs?|music)\s+(?:by|from)\s+|^(?:这|那)(?:一)?(?:首|个|支|条|段)的?",
            string.Empty,
            RegexOptions.IgnoreCase);

    // 泛指的说法没有指向哪一首（「别放音乐了」「stop playing music」），与说不出被拒的是哪一首一样处理
    private static bool IsGenericRefusalSubject(string subject)
        => IsGenericMusicRequest(subject)
           || Regex.IsMatch(
               subject,
               @"^(?:(?:any|some|more|of|the|a|an)\s+)*(?:music|songs?|tracks?|tunes?|anything|something|stuff)$",
               RegexOptions.IgnoreCase);

    // 模型这一条指令会放到哪些歌：关键词、一组点播的逐首关键词，以及条目里另行写明的歌手与歌名
    private static List<string> CommandTargets(DjPlaybackCommand command)
    {
        var targets = new List<string>();
        Add(command.Query);
        foreach (var query in command.Queries)
            Add(query);
        if (command.ItemDetails is { } details)
            foreach (var item in details.Values)
            {
                Add(item.Artist);
                Add(item.Title);
            }
        return targets;

        void Add(string? part)
        {
            if (!string.IsNullOrWhiteSpace(part))
                targets.Add(part);
        }
    }

    // 点的关键词与被拒的那一首说的是不是同一首歌：去掉空白与标点以后，一方包含另一方。
    // 只有一个字的太容易碰上，不比
    private static bool Mentions(string target, string subject)
    {
        var targetKey = SortKey(target);
        var subjectKey = SortKey(subject);
        return targetKey.Length >= 2 && subjectKey.Length >= 2
            && (targetKey.Contains(subjectKey) || subjectKey.Contains(targetKey));
    }

    private static string SortKey(string value)
        => Regex.Replace(value.ToLowerInvariant(), @"[\s\p{P}]+", string.Empty);

    /// <summary>
    /// 台词是反问澄清（"想听什么风格？"）或已自行点名曲目（《晴天》）时，不得自愈补发泛推荐：
    /// 前者是模型在等用户回答，后者会让气泡里点名的歌与实际播出的推荐曲不一致。
    /// </summary>
    public static bool LooksLikeClarificationOrNamedSong(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return text.IndexOfAny(new[] { '?', '？', '《' }) >= 0;
    }
}
