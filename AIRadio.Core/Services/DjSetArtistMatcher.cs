using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

internal sealed record DjSetFallback(string Query, DjSetFallbackKind Kind)
{
    public string? ArtistHint => Kind == DjSetFallbackKind.Theme ? null : Query;
}

internal static class DjSetArtistMatcher
{
    public static DjSetFallback ResolveFallback(string? rawQuery, DjSetFallbackKind kind, string? userText = null)
    {
        if (kind is DjSetFallbackKind.Artist or DjSetFallbackKind.Theme)
            return new DjSetFallback(DjChatIntentRules.NormalizeSongQuery(rawQuery), kind);

        var fallback = DjChatIntentRules.NormalizeSearchQuery(rawQuery);
        var listenerAskedForThisArtist = userText is not null &&
            DjChatIntentRules.TryParseSetRequest(userText) is { IsArtistRequest: true } request &&
            DjChatIntentRules.NormalizeForMusicCompare(request.Query) ==
            DjChatIntentRules.NormalizeForMusicCompare(fallback.Query);
        return new DjSetFallback(fallback.Query, fallback.IsArtistRequest || listenerAskedForThisArtist
            ? DjSetFallbackKind.Artist
            : DjSetFallbackKind.Unspecified);
    }

    public static DjSongQuery ResolveItem(string rawQuery, DjSetItemDetails? details)
        => details is null
            ? DjChatIntentRules.NormalizeSearchQuery(rawQuery)
            : new DjSongQuery(DjChatIntentRules.NormalizeSongQuery(rawQuery), false, details.Artist, details.Title);

    public static IReadOnlyList<OnlineTrack> SelectItemCandidates(
        string rawQuery,
        DjSongQuery search,
        string? setArtistHint,
        IReadOnlyList<OnlineTrack> candidates,
        DjSetItemDetails? details = null)
    {
        if (details?.Artist is { } declaredArtist)
        {
            var direct = MatchDeclaredTitle(details.Title,
                FilterByArtistNames(candidates, [declaredArtist], allowShortNames: true));
            if (direct.Count > 0)
                return direct;

            // 有的音源把「歌手 - 歌名」整串放进标题、歌手留空，整串对得上的也是这首
            if (details.Title is { } title)
            {
                var combined = MatchDeclaredTitle($"{declaredArtist} {title}", candidates);
                if (combined.Count > 0)
                    return combined;
            }

            return MatchDeclaredTitle(details.Title, FilterByArtistNames(candidates, [setArtistHint]));
        }

        if (details?.Title is { } declaredTitle)
        {
            // 专场歌手有这首歌（带修饰的版本也算）就先取，没有再看别人的
            var bySetArtist = MatchDeclaredTitle(declaredTitle, FilterByArtistNames(candidates, [setArtistHint]));
            return bySetArtist.Count > 0 ? bySetArtist : MatchDeclaredTitle(declaredTitle, candidates);
        }

        IReadOnlyList<string> itemArtistHints = search.Artist is { } artist ? [artist] : ExtractItemArtistHints(rawQuery);
        // 单段条目没有拆词，不必比整名：有专场歌手的结果就优先取，没有时保留原候选（兼容别名歌手）
        if (itemArtistHints.Count == 0)
            return PreferArtistMatches(candidates, setArtistHint);

        var itemMatches = FilterByArtistNames(candidates, itemArtistHints);

        var wholeTitle = DjChatIntentRules.NormalizeForMusicCompare(rawQuery);
        var searchTitle = DjChatIntentRules.NormalizeForMusicCompare(search.Query);
        var exactTitles = candidates
            .Where(track =>
            {
                var title = DjChatIntentRules.NormalizeForMusicCompare(track.Title);
                return title == wholeTitle || title == searchTitle;
            })
            .ToList();
        if (exactTitles.Count > 0 && !search.IsArtistRequest)
        {
            // 完整歌名比拆词可靠，除非有结果把歌手与歌名各归各位。
            var explicitMatches = itemMatches
                .Where(track => SplitsIntoArtistAndTitle(track, wholeTitle))
                .ToList();
            if (explicitMatches.Count > 0)
                return explicitMatches;

            return PreferArtistMatches(exactTitles, setArtistHint);
        }

        // 逐首歌手命中时优先使用这些结果，专场名仍能在逐首匹配落空时命中别名。
        return itemMatches.Count > 0 ? itemMatches : FilterByArtistNames(candidates, [setArtistHint]);
    }

    public static IEnumerable<OnlineTrack> FindSameSongAliases(
        OnlineTrack selected, string? setArtistHint, IReadOnlyList<OnlineTrack> candidates)
    {
        var title = NormalizeTitleWithoutDecorations(selected.Title);
        if (title.Length == 0)
            return [];

        var artist = MusicIdentity.NormalizeMusicText(selected.Artist ?? string.Empty);
        return FilterByArtistNames(candidates, [setArtistHint])
            .Where(track => NormalizeTitleWithoutDecorations(track.Title) == title &&
                MusicIdentity.NormalizeMusicText(track.Artist ?? string.Empty) != artist);
    }

    public static IReadOnlyList<OnlineTrack> OrderFallbackCandidates(
        DjSetFallback fallback,
        IReadOnlyList<OnlineTrack> candidates)
    {
        if (fallback.Kind == DjSetFallbackKind.Theme)
            return candidates;

        var isArtistRequest = fallback.Kind == DjSetFallbackKind.Artist;
        if (isArtistRequest)
            candidates = PreferArtistMatches(candidates, fallback.Query);

        var normalizedQuery = DjChatIntentRules.NormalizeForMusicCompare(fallback.Query);
        if (candidates.Count <= 1 || normalizedQuery.Length < 2)
            return candidates;

        var preferred = new List<OnlineTrack>();
        var others = new List<OnlineTrack>();
        foreach (var track in candidates)
        {
            var artist = DjChatIntentRules.NormalizeForMusicCompare(track.Artist);
            if (MatchesArtist(artist, normalizedQuery) ||
                (isArtistRequest && DjChatIntentRules.NormalizeForMusicCompare(track.Title)
                    .Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase)))
                preferred.Add(track);
            else
                others.Add(track);
        }

        preferred.AddRange(others);
        return preferred;
    }

    // 单段可能是纯歌名，至少两段才把横杠或空格分出的文本当歌手线索。
    internal static List<string> ExtractItemArtistHints(string rawQuery)
    {
        var normalized = DjChatIntentRules.NormalizeSongQuery(rawQuery);
        var parts = Regex.Split(normalized, @"\s*[-—–]\s*|\s+")
            .Select(DjChatIntentRules.NormalizeForMusicCompare)
            .Where(part => part.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return parts.Count >= 2 ? parts : new List<string>();
    }

    private static IReadOnlyList<OnlineTrack> PreferArtistMatches(
        IReadOnlyList<OnlineTrack> candidates, string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
            return candidates;

        // 音源可能只返回艺人的别名，找不到歌手名匹配时保留原候选。
        var matches = FilterByArtistNames(candidates, [hint]);
        return matches.Count > 0 ? matches : candidates;
    }

    private static IReadOnlyList<OnlineTrack> MatchDeclaredTitle(
        string? title, IReadOnlyList<OnlineTrack> candidates)
    {
        if (title is null)
            return candidates;

        var exactTitle = MusicIdentity.NormalizeMusicText(title);
        if (exactTitle.Length == 0)
            return [];

        var exact = candidates.Where(track =>
            MusicIdentity.NormalizeMusicText(track.Title ?? string.Empty) == exactTitle).ToList();
        if (exact.Count > 0)
            return exact;

        var versionlessTitle = NormalizeTitleWithoutDecorations(title);
        return versionlessTitle.Length > 0
            ? candidates.Where(track => NormalizeTitleWithoutDecorations(track.Title) == versionlessTitle).ToList()
            : [];
    }

    // 歌手对得上拆出的一段，歌名（不计版本修饰）补上这一段恰好是整条检索词：歌手与歌名各归各位的结果
    private static bool SplitsIntoArtistAndTitle(OnlineTrack track, string wholeTitle)
    {
        var title = NormalizeTitleWithoutDecorations(track.Title);
        if (title.Length == 0 || title == wholeTitle)
            return false;

        var artist = DjChatIntentRules.NormalizeForMusicCompare(track.Artist);
        if (wholeTitle.EndsWith(title, StringComparison.OrdinalIgnoreCase))
            return MatchesArtist(artist, wholeTitle[..^title.Length]);
        return wholeTitle.StartsWith(title, StringComparison.OrdinalIgnoreCase) &&
               MatchesArtist(artist, wholeTitle[title.Length..]);
    }

    private static string NormalizeTitleWithoutDecorations(string? title)
        => MusicIdentity.NormalizeMusicText(MusicIdentity.StripTitleDecorations(title ?? string.Empty));

    private static List<OnlineTrack> FilterByArtistNames(
        IReadOnlyList<OnlineTrack> candidates, IEnumerable<string?> names, bool allowShortNames = false)
    {
        var minimumLength = allowShortNames ? 1 : 2;
        var wanted = names
            .Select(DjChatIntentRules.NormalizeForMusicCompare)
            .Where(name => name.Length >= minimumLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (wanted.Count == 0)
            return [];

        return candidates.Where(track =>
        {
            var artist = DjChatIntentRules.NormalizeForMusicCompare(track.Artist);
            return wanted.Any(name => name.Length == 1 ? artist == name : MatchesArtist(artist, name));
        }).ToList();
    }

    private static bool MatchesArtist(string artist, string name)
        => artist.Length > 0 && (artist.Contains(name, StringComparison.OrdinalIgnoreCase) ||
            name.Contains(artist, StringComparison.OrdinalIgnoreCase));
}
