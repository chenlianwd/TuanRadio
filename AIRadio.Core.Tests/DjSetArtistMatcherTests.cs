using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests;

public class DjSetArtistMatcherTests
{
    [Theory]
    [InlineData("李荣浩 - 麻雀", 2)]
    [InlineData("李荣浩 麻雀", 2)]
    [InlineData("麻雀", 0)]
    public void ExtractItemArtistHints_OnlyMultiSegmentItemsCarryHints(string query, int expectedCount)
    {
        Assert.Equal(expectedCount, DjSetArtistMatcher.ExtractItemArtistHints(query).Count);
    }

    [Fact]
    public void SelectItemCandidates_SkipsSameTitleByAnotherArtist()
    {
        var wrongArtist = new OnlineTrack { Title = "好运来", Artist = "祖海" };

        var selected = SelectItem("李荣浩 - 好运来", "李荣浩", wrongArtist);

        Assert.Empty(selected);
    }

    [Fact]
    public void SelectItemCandidates_KeepsMatchedDuetsAndPreservesSearchOrder()
    {
        var otherArtist = new OnlineTrack { Title = "千里之外", Artist = "齐秦" };
        var duet = new OnlineTrack { Title = "千里之外", Artist = "Jay-Chou / 费玉清" };
        var solo = new OnlineTrack { Title = "千里之外", Artist = "JAY CHOU" };

        var selected = SelectItem("Jay Chou - 千里之外", null, otherArtist, duet, solo);

        Assert.Equal(new[] { duet, solo }, selected);
    }

    [Fact]
    public void SelectItemCandidates_UsesSetArtistAliasWhenItemArtistHasNoMatch()
    {
        var requestedArtist = new OnlineTrack { Title = "負けないで", Artist = "ZARD" };
        var otherArtist = new OnlineTrack { Title = "負けないで", Artist = "其他歌手" };

        var selected = SelectItem("坂井泉水 - 負けないで", "ZARD", otherArtist, requestedArtist);

        Assert.Same(requestedArtist, Assert.Single(selected));
    }

    [Theory]
    [InlineData("Shape of You", "Ed Sheeran", "Shape", "Soft Cell")]
    [InlineData("爱我的人", "裘海正", "另一首歌", "爱我乐队")]
    public void SelectItemCandidates_ExactTitleWinsOverArtistNameFragments(
        string title, string artist, string partialTitle, string unrelatedArtist)
    {
        var exactTitle = new OnlineTrack { Title = title, Artist = artist };
        var unrelated = new OnlineTrack { Title = partialTitle, Artist = unrelatedArtist };

        var selected = SelectItem(title, null, unrelated, exactTitle);

        Assert.Same(exactTitle, Assert.Single(selected));
    }

    [Theory]
    [InlineData("李荣浩 - 麻雀")]
    [InlineData("李荣浩 麻雀")]
    [InlineData("李荣浩的麻雀")]
    public void SelectItemCandidates_ItemArtistWinsOverSetArtist(string query)
    {
        var setArtist = new OnlineTrack { Title = "麻雀", Artist = "周杰伦" };
        var itemArtist = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var selected = SelectItem(query, "周杰伦", setArtist, itemArtist);

        Assert.Same(itemArtist, Assert.Single(selected));
    }

    [Theory]
    [InlineData("李荣浩 - 麻雀", "李荣浩 麻雀")]
    [InlineData("李荣浩的歌", "李荣浩")]
    public void SelectItemCandidates_ConfirmedArtistWinsOverUnrelatedExactTitle(string query, string unrelatedTitle)
    {
        var combinedTitle = new OnlineTrack { Title = unrelatedTitle, Artist = "其他歌手" };
        var exactSong = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var selected = SelectItem(query, null, combinedTitle, exactSong);

        Assert.Same(exactSong, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_PrefersSetArtistForSingleWordTitle()
    {
        var otherArtist = new OnlineTrack { Title = "麻雀", Artist = "其他歌手" };
        var requestedArtist = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var selected = SelectItem("麻雀", "李荣浩", otherArtist, requestedArtist);

        Assert.Same(requestedArtist, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_AllowsSingleWordTitleWhenSetArtistUsesAnAlias()
    {
        var track = new OnlineTrack { Title = "負けないで", Artist = "ZARD" };

        var selected = SelectItem("負けないで", "坂井泉水", track);

        Assert.Same(track, Assert.Single(selected));
    }

    [Theory]
    [InlineData(DjSetFallbackKind.Artist)]
    [InlineData(DjSetFallbackKind.Unspecified)]
    public void OrderFallbackCandidates_PrefersArtistAndRestrictsExplicitArtistSets(DjSetFallbackKind kind)
    {
        var otherArtist = new OnlineTrack { Title = "好运来", Artist = "祖海" };
        var solo = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };
        var duet = new OnlineTrack { Title = "慢慢喜欢你", Artist = "李荣浩 / 莫文蔚" };

        var selected = DjSetArtistMatcher.OrderFallbackCandidates(new DjSetFallback("李荣浩", kind), [otherArtist, solo, duet]);

        var expected = kind == DjSetFallbackKind.Artist ? new[] { solo, duet } : new[] { solo, duet, otherArtist };
        Assert.Equal(expected, selected);
    }

    [Theory]
    [InlineData("\"artist\":\"李荣浩\"", "好，就来三首")]
    [InlineData("\"query\":\"李荣浩\",\"artist\":\"李荣浩\"", "好，就来三首")]
    [InlineData("\"query\":\"李荣浩\"", "来三首李荣浩的歌")]
    public void OrderFallbackCandidates_UsesDeclaredArtistOrMatchingListenerRequest(string fields, string userText)
    {
        var command = DjChatReplyParser.Parse(
            $$"""<cmd>{"action":"play_set",{{fields}},"count":3}</cmd>""").Command!;
        var unrelated = new OnlineTrack { Title = "好运来", Artist = "祖海" };
        var requested = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var fallback = DjSetArtistMatcher.ResolveFallback(command.Query, command.FallbackKind, userText);
        var selected = DjSetArtistMatcher.OrderFallbackCandidates(fallback, [unrelated, requested]);

        Assert.Equal(DjSetFallbackKind.Artist, fallback.Kind);
        Assert.Same(requested, Assert.Single(selected));
    }

    [Theory]
    [InlineData("\"theme\":\"摇滚\"", "来三首摇滚风格的歌", DjSetFallbackKind.Theme)]
    [InlineData("\"theme\":\"摇滚\"", "来三首摇滚的歌", DjSetFallbackKind.Theme)]
    [InlineData("\"query\":\"摇滚\",\"theme\":\"摇滚\"", "来三首摇滚的歌", DjSetFallbackKind.Theme)]
    [InlineData("\"query\":\"摇滚\"", "来三首摇滚风格的歌", DjSetFallbackKind.Unspecified)]
    public void OrderFallbackCandidates_KeepsThemeTracksAcrossArtists(
        string fields, string userText, DjSetFallbackKind expectedKind)
    {
        var command = DjChatReplyParser.Parse(
            $$"""<cmd>{"action":"play_set",{{fields}},"count":3}</cmd>""").Command!;
        var first = new OnlineTrack { Title = "梦回唐朝", Artist = "唐朝" };
        var second = new OnlineTrack { Title = "候选", Artist = "摇滚乐队" };

        var fallback = DjSetArtistMatcher.ResolveFallback(command.Query, command.FallbackKind, userText);
        var selected = DjSetArtistMatcher.OrderFallbackCandidates(fallback, [first, second]);

        Assert.Equal(expectedKind, fallback.Kind);
        var isTheme = expectedKind == DjSetFallbackKind.Theme;
        Assert.Equal(isTheme ? null : "摇滚", fallback.ArtistHint);
        Assert.Equal(isTheme ? new[] { first, second } : new[] { second, first }, selected);
    }

    [Fact]
    public void OrderFallbackCandidates_KeepsAliasResultsAndPrefersArtistInTitle()
    {
        var alias = new OnlineTrack { Title = "負けないで", Artist = "ZARD" };
        var artistInTitle = new OnlineTrack { Title = "坂井泉水 - 揺れる想い", Artist = "ZARD" };

        var fallback = new DjSetFallback("坂井泉水", DjSetFallbackKind.Artist);
        var selected = DjSetArtistMatcher.OrderFallbackCandidates(fallback, [alias, artistInTitle]);

        Assert.Equal(new[] { artistInTitle, alias }, selected);
    }

    [Theory]
    [InlineData("爱我的人", true)]
    [InlineData("爱我的人 (Official Video)", true)]
    [InlineData("另一首歌", false)]
    public void SelectItemCandidates_StructuredTitleStaysWhole(string returnedTitle, bool matches)
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":[{"title":"爱我的人"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var distractor = new OnlineTrack { Title = "人", Artist = "爱我乐队" };
        var returned = new OnlineTrack { Title = returnedTitle, Artist = "原唱" };

        var selected = DjSetArtistMatcher.SelectItemCandidates(rawQuery, item, null, [distractor, returned], details);

        Assert.Equal("爱我的人", item.Query);
        Assert.Null(item.Artist);
        Assert.Equal(matches ? new[] { returned } : Array.Empty<OnlineTrack>(), selected);
    }

    [Fact]
    public void SelectItemCandidates_StructuredArtistAndTitleRejectBothKindsOfWrongTrack()
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":[{"artist":"李荣浩","title":"麻雀"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var wrongArtist = new OnlineTrack { Title = "麻雀", Artist = "麻雀乐队" };
        var wrongTitle = new OnlineTrack { Title = "不将就", Artist = "李荣浩" };
        var expected = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var selected = DjSetArtistMatcher.SelectItemCandidates(
            rawQuery, item, null, [wrongArtist, wrongTitle, expected], details);

        Assert.Same(expected, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_StructuredTrackKeepsAliasWhenNamedArtistHasNoMatchingTitle()
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","artist":"ZARD","queries":[{"artist":"坂井泉水","title":"負けないで"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var fallback = DjSetArtistMatcher.ResolveFallback(command.Query, command.FallbackKind);
        var wrongTitle = new OnlineTrack { Title = "揺れる想い", Artist = "坂井泉水" };
        var alias = new OnlineTrack { Title = "負けないで", Artist = "ZARD" };

        var selected = DjSetArtistMatcher.SelectItemCandidates(
            rawQuery, item, fallback.ArtistHint, [wrongTitle, alias], details);

        Assert.Same(alias, Assert.Single(selected));
    }

    [Fact]
    public void FindSameSongAliases_RequiresBothMatchingTitleAndSetArtist()
    {
        var selected = new OnlineTrack { Title = "負けないで", Artist = "坂井泉水" };
        var mismatchedTitle = new OnlineTrack { Title = "揺れる想い", Artist = "ZARD" };
        var mismatchedArtist = new OnlineTrack { Title = "負けないで", Artist = "其他歌手" };
        var alias = new OnlineTrack { Title = "負けないで", Artist = "ZARD" };

        var backups = DjSetArtistMatcher.FindSameSongAliases(
            selected, "ZARD", [selected, mismatchedTitle, mismatchedArtist, alias]);

        Assert.Same(alias, Assert.Single(backups));
    }

    [Fact]
    public void SelectItemCandidates_BareTitlePrefersSetArtistOverSameTitleByOthers()
    {
        var sameTitleByOther = new OnlineTrack { Title = "麻雀", Artist = "周杰伦" };
        var setArtistVersion = new OnlineTrack { Title = "麻雀 (Live)", Artist = "李荣浩" };

        var selected = SelectItem("麻雀", "李荣浩", sameTitleByOther, setArtistVersion);

        Assert.Same(setArtistVersion, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_BareTitleKeepsSearchOrderWhenNoSetArtistMatches()
    {
        var live = new OnlineTrack { Title = "麻雀 (Live)", Artist = "李荣浩" };
        var studio = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var selected = SelectItem("麻雀", "周杰伦", live, studio);

        Assert.Equal(new[] { live, studio }, selected);
    }

    [Theory]
    [InlineData("李荣浩 麻雀")]
    [InlineData("李荣浩 - 麻雀")]
    public void SelectItemCandidates_TaggedArtistAndTitleBeatCombinedTitleByOthers(string query)
    {
        var combinedTitle = new OnlineTrack { Title = "李荣浩 - 麻雀", Artist = string.Empty };
        var tagged = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var selected = SelectItem(query, "李荣浩", combinedTitle, tagged);

        Assert.Same(tagged, Assert.Single(selected));
    }

    [Theory]
    [InlineData("李荣浩 麻雀")]
    [InlineData("李荣浩 - 麻雀")]
    public void SelectItemCandidates_ArtistsDecoratedVersionBeatsCombinedTitleByOthers(string query)
    {
        var combinedTitle = new OnlineTrack { Title = "李荣浩 - 麻雀", Artist = "周杰伦" };
        var live = new OnlineTrack { Title = "麻雀 (Live)", Artist = "李荣浩" };

        var selected = SelectItem(query, "李荣浩", live, combinedTitle);

        Assert.Same(live, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_TitleWithDeParticleIsNotSplitIntoArtistFragments()
    {
        var decoy = new OnlineTrack { Title = "人", Artist = "爱我乐队" };
        var whole = new OnlineTrack { Title = "爱我的人", Artist = "裘海正" };

        var selected = SelectItem("爱我的人", null, decoy, whole);

        Assert.Same(whole, Assert.Single(selected));
    }

    [Theory]
    [InlineData("李荣浩 - 麻雀", "李荣浩")]
    [InlineData("李荣浩 麻雀", "")]
    public void SelectItemCandidates_StructuredItemAcceptsArtistAndTitleInOneTitle(
        string returnedTitle, string returnedArtist)
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":[{"artist":"李荣浩","title":"麻雀"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var combined = new OnlineTrack { Title = returnedTitle, Artist = returnedArtist };

        var selected = DjSetArtistMatcher.SelectItemCandidates(rawQuery, item, null, [combined], details);

        Assert.Same(combined, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_StructuredCombinedTitleOutranksSetArtistAlias()
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","artist":"ZARD","queries":[{"artist":"坂井泉水","title":"負けないで"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var combined = new OnlineTrack { Title = "坂井泉水 - 負けないで", Artist = string.Empty };
        var alias = new OnlineTrack { Title = "負けないで", Artist = "ZARD" };

        var selected = DjSetArtistMatcher.SelectItemCandidates(rawQuery, item, "ZARD", [alias, combined], details);

        Assert.Same(combined, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_StructuredTitlePrefersSetArtistVersionWithDecorations()
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":[{"title":"麻雀"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var sameTitleByOther = new OnlineTrack { Title = "麻雀", Artist = "周杰伦" };
        var setArtistLive = new OnlineTrack { Title = "麻雀 (Live)", Artist = "李荣浩" };

        var selected = DjSetArtistMatcher.SelectItemCandidates(
            rawQuery, item, "李荣浩", [sameTitleByOther, setArtistLive], details);

        Assert.Same(setArtistLive, Assert.Single(selected));
    }

    [Theory]
    [InlineData("李荣浩 麻雀")]
    [InlineData("麻雀 李荣浩")]
    [InlineData("李荣浩 - 麻雀")]
    public void SelectItemCandidates_ArtistAndTitleSplitBeatsSameTitleByOthers(string query)
    {
        var band = new OnlineTrack { Title = "麻雀", Artist = "麻雀乐队" };
        var otherSong = new OnlineTrack { Title = "模特", Artist = "李荣浩" };
        var wanted = new OnlineTrack { Title = "麻雀", Artist = "李荣浩" };

        var selected = SelectItem(query, null, band, otherSong, wanted);

        Assert.Same(wanted, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_ArtistAndTitleSplitKeepsArtistsDecoratedVersion()
    {
        var otherSong = new OnlineTrack { Title = "模特", Artist = "李荣浩" };
        var live = new OnlineTrack { Title = "麻雀 (Live)", Artist = "李荣浩" };

        var selected = SelectItem("李荣浩 麻雀", null, otherSong, live);

        Assert.Same(live, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_ArtistAndTitleSplitFallsBackToArtistMatches()
    {
        var band = new OnlineTrack { Title = "麻雀", Artist = "麻雀乐队" };
        var otherSong = new OnlineTrack { Title = "模特", Artist = "李荣浩" };

        var selected = SelectItem("李荣浩 麻雀", null, band, otherSong);

        Assert.Equal(new[] { band, otherSong }, selected);
    }

    [Theory]
    [InlineData("李荣浩 - 麻雀", "李荣浩")]
    [InlineData("李荣浩 – 麻雀", "")]
    public void SelectItemCandidates_StructuredTitleAcceptsArtistAndTitleInOneTitle(
        string returnedTitle, string returnedArtist)
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":[{"title":"麻雀"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var combined = new OnlineTrack { Title = returnedTitle, Artist = returnedArtist };

        var selected = DjSetArtistMatcher.SelectItemCandidates(rawQuery, item, null, [combined], details);

        Assert.Same(combined, Assert.Single(selected));
    }

    [Theory]
    [InlineData("李荣浩", "李荣浩 - 麻雀")]
    [InlineData("", "李荣浩 – 麻雀")]
    [InlineData(" ", "李荣浩—麻雀 (Live)")]
    public void SelectItemCandidates_StructuredTitlePrefersSetArtistsCombinedTitle(string artist, string title)
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":[{"title":"麻雀"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var otherExact = new OnlineTrack { Title = "麻雀", Artist = "周杰伦" };
        var setCombined = new OnlineTrack { Title = title, Artist = artist };
        var otherCombined = new OnlineTrack { Title = "其他歌手 - 麻雀", Artist = "" };
        var cover = new OnlineTrack { Title = "李荣浩 - 麻雀", Artist = "其他歌手" };

        var selected = DjSetArtistMatcher.SelectItemCandidates(
            rawQuery, item, "李荣浩", [otherExact, otherCombined, cover, setCombined], details);

        Assert.Same(setCombined, Assert.Single(selected));
    }

    [Fact]
    public void SelectItemCandidates_StructuredTitleRejectsCombinedTitleOfAnotherSong()
    {
        var command = DjChatReplyParser.Parse("""
            <cmd>{"action":"play_set","queries":[{"title":"麻雀"}]}</cmd>
            """).Command!;
        var rawQuery = Assert.Single(command.Queries);
        var details = command.ItemDetails![rawQuery];
        var item = DjSetArtistMatcher.ResolveItem(rawQuery, details);
        var otherSong = new OnlineTrack { Title = "李荣浩 - 模特", Artist = "李荣浩" };

        var selected = DjSetArtistMatcher.SelectItemCandidates(rawQuery, item, "李荣浩", [otherSong], details);

        Assert.Empty(selected);
    }

    private static IReadOnlyList<OnlineTrack> SelectItem(
        string query, string? setArtistHint, params OnlineTrack[] candidates)
        => DjSetArtistMatcher.SelectItemCandidates(
            query, DjChatIntentRules.NormalizeSearchQuery(query), setArtistHint, candidates);
}
