using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

/// <summary>从听众原话里认出的「编排一组」请求。</summary>
public sealed record DjSetRequest(string Title, string Query, int Count, bool IsArtistRequest);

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
        @"(?:编排|排|安排|整理|挑选|挑|选|来|放|播放|播|听|点|连播|连放)\s*(?:一下|下)?\s*(?<quant>几首|几支|多首|(?:一个|个|一份|张|套|场)?(?:歌单|专场|合集|串烧)|(?<num>[2-9]\d*|1\d+|[两二三四五六七八九十])首)\s*(?:的)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    // 弱量词（一组/一批/一些等）：仅在 subject 含音乐名词或曲风词时生效，防误劫持"安排一些学习计划/挑一组配色"类闲聊
    private static readonly Regex WeakSetQuantifierRequestRegex = new(
        @"(?:编排|排|安排|整理|挑选|挑|选|来|放|播放|播|听|点|连播|连放)\s*(?:一下|下)?\s*(?:一组|一串|一批|一轮|一些)\s*(?:的)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex StrongSetVerbRequestRegex = new(
        @"(?:连播|连放)\s*(?:一下|下)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex WeakCurateVerbRequestRegex = new(
        @"编排\s*(?:一下|下)?\s*(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetSuffixRequestRegex = new(
        @"(?:编排|排|安排|整理|来|放|播放|播|听|点)\s*(?:一下|下|一个|个|一份|一场|场|一张|张)?\s*(?<subject>.+?)\s*(?:的)?\s*(?:专场|合集|串烧|歌单)\s*(?:吧|啊|呀|哦|呗|嘛|呢|好吗|行吗|可以吗)?$",
        RegexOptions.IgnoreCase);

    private static readonly Regex EnglishSetRequestRegex = new(
        @"\b(?:(?:queue|curate|play)\s+a\s+(?:set|playlist|mix|queue|marathon)\s+(?:of|by|for)|(?:make|create)\s+a\s+(?:playlist|mix)\s+(?:of|by|for)|(?:queue|curate|make|create|play)\s+(?<num>[2-9]\d*|1\d+|some|several|a\s+few)\s+(?:songs?|tracks?)\s+(?:by|from|of))\s+(?<subject>.+)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetMusicCueRegex = new(
        @"歌|歌曲|音乐|曲子|曲目|金曲|代表作|老歌|新歌|纯音乐|轻音乐|歌单|专场|合集|串烧|爵士|摇滚|民谣|古典|流行|说唱|电音|国风|古风|蓝调|灵魂乐|bgm|ost|lo-?fi|city\s*pop|r&b|k-?pop|j-?pop|acg|jazz|rock|folk|classical|pop|rap|hip-?hop|electronic|blues|soul|funk|indie",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetTrailingParticleRegex = new(
        @"(?:吧|啊|呀|哦|呗|嘛|呢|好吗|行吗|可以吗|please)+$",
        RegexOptions.IgnoreCase);

    private static readonly Regex SetArtistQualifierRegex = new(
        @"^(?<artist>.+?)\s*的\s*(?:经典)?(?:老)?(?:歌|歌曲|音乐|曲子|代表作|金曲)$",
        RegexOptions.IgnoreCase);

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

        var rawSubject = match.Groups["subject"].Value.Trim();
        rawSubject = SetTrailingParticleRegex.Replace(rawSubject, string.Empty).Trim();
        rawSubject = NormalizeSongQuery(rawSubject);
        if (requiresMusicCue && !SetMusicCueRegex.IsMatch(rawSubject))
            return null;

        rawSubject = Regex.Replace(rawSubject, @"\s*(?:的)?(?:专场|合集|串烧|歌单)$", string.Empty).Trim();
        if (isEnglish)
            rawSubject = Regex.Replace(rawSubject, @"\s+(?:songs?|tracks?|music)$", string.Empty, RegexOptions.IgnoreCase).Trim();

        if (string.IsNullOrWhiteSpace(rawSubject) || rawSubject.Length > 40)
            return null;

        var artistMatch = SetArtistQualifierRegex.Match(rawSubject);
        var subject = rawSubject;
        var isArtistRequest = false;
        if (artistMatch.Success)
        {
            var artist = NormalizeSongQuery(artistMatch.Groups["artist"].Value);
            if (!string.IsNullOrWhiteSpace(artist))
            {
                subject = artist;
                isArtistRequest = true;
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
        return new DjSetRequest(Title: subject, Query: subject, Count: count, IsArtistRequest: isArtistRequest);
    }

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
            @"^(?:请|麻烦|帮我|给我)?\s*再?\s*(?:帮我|给我)?\s*(?:播放|放一下|放下|放|听一下|听下|听|来一首|来首|换一首|换首|点一首|点首|我想听|想听)\s*(?:一首|首)?\s*(?<query>.+)$",
            RegexOptions.IgnoreCase);
        if (!explicitMatch.Success)
        {
            // 第二条无行首锚定：覆盖"能不能播放X"类句式。匹配起点若落在否定语境内
            // （"不想听/不要听/别再放/停止播放 X"——否定词与动词间可夹再/想/要等修饰词），
            // 判定否定意图不解析，防从否定词后截取出播放指令
            explicitMatch = Regex.Match(
                normalized,
                @"(播放|放一下|放下|放|听一下|听下|听|来一首|来首|换一首|换首|点一首|点首|我想听|想听)\s+(?:一首|首)?\s*(?<query>.+)$",
                RegexOptions.IgnoreCase);
            if (explicitMatch.Success && IsNegatedIntent(normalized[..explicitMatch.Index]))
                return null;
        }

        if (explicitMatch.Success)
        {
            var search = NormalizeSearchQuery(explicitMatch.Groups["query"].Value);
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

            if (TryParseSetRequest(userText, defaultPlaySetSize) is { } requestedSet)
            {
                return new DjCommandPatch(new DjPlaybackCommand(
                    DjPlaybackAction.PlaySet,
                    requestedSet.Query,
                    Array.Empty<string>(),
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

    /// <summary>
    /// 没有可用的大模型时按本地规则得出的指令：求推荐、编排一组、点歌依次认，都不是就返回 null。
    /// 点的是某位歌手的歌时按「只要一首的歌手专场」给出，沿用专场只从这位歌手里取的规则。
    /// 返回的指令带 <see cref="DjPlaybackCommand.RequiresConfidentMatch"/> 时，要先确认搜得到对得上的歌再执行。
    /// </summary>
    public static DjPlaybackCommand? BuildLocalPlaybackCommand(string? text, int defaultCount)
    {
        if (IsFreshRecommendationRequest(text))
            return new DjPlaybackCommand(DjPlaybackAction.RecommendMore, null, Array.Empty<string>(), 0);

        if (TryParseSetRequest(text, defaultCount) is { } set)
            return new DjPlaybackCommand(DjPlaybackAction.PlaySet, set.Query, Array.Empty<string>(), set.Count, set.Title)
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
        var trimmed = Regex.Replace(lead, @"(再|想|要|一下|点|了|会|能|得|给|我|你|您)+$", "");
        return Regex.IsMatch(trimmed, @"(不|别|莫|勿|没|停止)$");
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
