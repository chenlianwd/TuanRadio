using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class DjChatIntentRulesTests
{
    // ---------- 求推荐 ----------

    [Theory]
    [InlineData("我们聊点别的", false)]          // 弱意图词单独出现：日常聊天，不得劫持为换歌
    [InlineData("有类似的软件吗", false)]
    [InlineData("新歌这个词我不太懂", false)]
    [InlineData("放一首歌", false)]              // 显式播放意图走歌曲解析分支
    [InlineData("来首泪桥", false)]              // "来首+歌名"是明确点歌，不得劫持为盲推
    [InlineData("来一首晴天", false)]
    [InlineData("给我来首伍佰的泪桥", false)]
    [InlineData("来首周杰伦的歌", false)]
    [InlineData("再来首稻香", false)]
    [InlineData("换一首泪桥", false)]
    [InlineData("来首安静的歌", false)]
    [InlineData("来首《泪桥》", false)]
    [InlineData("推荐一首周杰伦的歌", false)]    // 指定歌手/风格/对象的推荐不走无参盲推
    [InlineData("周杰伦的歌推荐一首", false)]    // 实体前置句式同样不得被盲推劫持
    [InlineData("泪桥来一首", false)]
    [InlineData("周杰伦的歌来一首", false)]
    [InlineData("周杰伦还有别的歌吗", false)]
    [InlineData("明天去成都旅游有什么推荐", false)]
    [InlineData("谢谢推荐", false)]
    [InlineData("这是你推荐的歌吗", false)]
    [InlineData("我给你推荐一首歌", false)]      // 反向推荐/陈述回顾/存在性询问不触发盲推
    [InlineData("我有推荐", false)]
    [InlineData("你推荐的歌", false)]
    [InlineData("你推荐了", false)]
    [InlineData("换一首了", false)]
    [InlineData("还有下一首吗", false)]
    [InlineData("有下一首吗", false)]
    [InlineData("推荐点轻音乐", false)]
    [InlineData("推荐一家餐厅", false)]
    [InlineData("类似周杰伦的歌", false)]
    [InlineData("不要推荐", false)]              // 否定句与询问句不触发盲推
    [InlineData("别换一首", false)]
    [InlineData("不要放别的歌", false)]
    [InlineData("为什么推荐", false)]
    [InlineData("下一首是什么", false)]
    [InlineData("这两首是同类型吗", false)]
    [InlineData("推荐一首歌", true)]
    [InlineData("推荐一首歌！？", true)]
    [InlineData("有什么推荐", true)]             // 强意图词单独出现仍视为推荐（既有语义）
    [InlineData("有什么推荐吗？", true)]
    [InlineData("推歌", true)]
    [InlineData("推首歌", true)]
    [InlineData("再推荐点同类型的歌", true)]
    [InlineData("换一首", true)]
    [InlineData("换一首～", true)]
    [InlineData("换一首歌", true)]
    [InlineData("来首", true)]
    [InlineData("来一首", true)]
    [InlineData("来首歌", true)]
    [InlineData("来一首歌", true)]
    [InlineData("再来一首", true)]
    [InlineData("来首新歌", true)]
    [InlineData("来点新歌", true)]
    [InlineData("有没有新歌", true)]
    [InlineData("来首别的歌", true)]
    [InlineData("同类型", true)]
    [InlineData("来点同类型的", true)]
    [InlineData("来点别的歌", true)]             // 弱意图词 + 歌曲名词 → 推荐
    [InlineData("有没有类似的音乐", true)]
    public void IsFreshRecommendationRequest_OnlyMatchesWholeSentenceRequests(string text, bool expected)
        => Assert.Equal(expected, DjChatIntentRules.IsFreshRecommendationRequest(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void IsFreshRecommendationRequest_EmptyText_IsFalse(string? text)
        => Assert.False(DjChatIntentRules.IsFreshRecommendationRequest(text));

    // ---------- 编排一组 ----------

    [Theory]
    [InlineData("对编排几首 坂井泉水的歌啊", "坂井泉水", 5, true)]
    [InlineData("帮我编排一组坂井泉水的歌", "坂井泉水", 5, true)]
    [InlineData("编排坂井泉水的歌", "坂井泉水", 5, true)]
    [InlineData("连播坂井泉水", "坂井泉水", 5, false)]
    [InlineData("给我排5首周杰伦的歌", "周杰伦", 5, true)]
    [InlineData("排12首周杰伦的歌", "周杰伦", 10, true)]
    [InlineData("来三首毛不易的歌", "毛不易", 3, true)]
    [InlineData("来个坂井泉水专场", "坂井泉水", 5, false)]
    [InlineData("放一组深夜爵士", "深夜爵士", 5, false)]
    [InlineData("推荐一些李荣浩的歌", "李荣浩", 5, true)]
    [InlineData("给我推荐一些李荣浩的歌", "李荣浩", 5, true)]
    [InlineData("能不能推荐一些李荣浩的歌", "李荣浩", 5, true)]
    [InlineData("可以推荐一些李荣浩的歌吗", "李荣浩", 5, true)]
    [InlineData("别放周杰伦了，给我推荐一些李荣浩的歌", "李荣浩", 5, true)]
    [InlineData("帮我推荐几首周杰伦的歌", "周杰伦", 5, true)]
    [InlineData("推荐三首毛不易的歌", "毛不易", 3, true)]
    [InlineData("推荐点轻音乐", "轻音乐", 5, false)]
    [InlineData("来点爵士音乐", "爵士音乐", 5, false)]
    // 限定词是情绪、场景或语种，不是歌手名：不当成「某位歌手的歌」去严格匹配
    [InlineData("来几首悲伤的歌", "悲伤的歌", 5, false)]
    [InlineData("推荐一些适合跑步的歌", "适合跑步的歌", 5, false)]
    [InlineData("推荐几首英文的歌", "英文的歌", 5, false)]
    [InlineData("推荐几首睡前听的歌", "睡前听的歌", 5, false)]
    [InlineData("来几首安静一点的歌", "安静一点的歌", 5, false)]
    [InlineData("推荐几首欢快一些的歌", "欢快一些的歌", 5, false)]
    // 收尾的目的、客套或让步（「来听听」「谢谢」「都可以」）不是歌名的一部分
    [InlineData("推荐几首李荣浩的歌来听听", "李荣浩", 5, true)]
    [InlineData("来几首周杰伦的歌给我听一下", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌谢谢", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，谢谢", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌给我", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌给她听", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌都可以", "周杰伦", 5, true)]
    [InlineData("随便推荐几首周杰伦的歌都行", "周杰伦", 5, true)]
    // 逗号后面是对这一组的补充要求：点歌只认到逗号前
    [InlineData("推荐几首周杰伦的歌，要粤语的", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，不要老唱那几首", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，快一点的", "周杰伦", 5, true)]
    // 「某某的歌后面是评价」这条只管推荐类句子：别的动词照旧按关键词去找
    [InlineData("放几首周杰伦的歌，我觉得都还行", "周杰伦的歌，我觉得都还行", 5, false)]
    // 收尾叠着好几层（语气词、客套、让步），剥完才是歌手
    [InlineData("推荐几首周杰伦的歌啦", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌哟", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌～谢谢", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌吧，谢谢", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌！谢谢！", "周杰伦", 5, true)]
    [InlineData("帮我推荐几首周杰伦的歌，谢谢啦", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，谢谢，来听听", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌就可以", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌行", "周杰伦", 5, true)]
    // 不带逗号、直接接在「歌」后面的补充要求
    [InlineData("推荐几首周杰伦的歌适合跑步的", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌要粤语的", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，多点中国风", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，除了晴天", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，慢的不要快节奏的", "周杰伦", 5, true)]
    [InlineData("推荐几首周杰伦的歌，随便挑", "周杰伦", 5, true)]
    // 风格词前面带程度词、或者别的说法，同样不是歌手名
    [InlineData("推荐几首特别伤感的歌", "特别伤感的歌", 5, false)]
    [InlineData("推荐几首非常经典的歌", "非常经典的歌", 5, false)]
    [InlineData("推荐几首有点摇滚的歌", "有点摇滚的歌", 5, false)]
    [InlineData("推荐几首很火的歌", "很火的歌", 5, false)]
    [InlineData("推荐几首日韩的歌", "日韩的歌", 5, false)]
    [InlineData("推荐几首抒情一点的歌", "抒情一点的歌", 5, false)]
    // 语气词只认紧跟在「歌 / 曲」后面的：歌名里的不动
    [InlineData("来几首《回家啦》", "回家啦", 5, false)]
    [InlineData("来几首《我们结婚吧》吧", "我们结婚吧", 5, false)]
    [InlineData("来几首恋爱啦", "恋爱啦", 5, false)]
    [InlineData("来几首情歌啦", "情歌", 5, false)]
    [InlineData("来几首行星", "行星", 5, false)]
    [InlineData("推荐一个李荣浩歌单", "李荣浩", 5, false)]
    [InlineData("queue 4 songs by ZARD", "ZARD", 4, true)]
    [InlineData("queue 15 songs by ZARD", "ZARD", 10, true)]
    [InlineData("recommend some songs by Li Ronghao", "Li Ronghao", 5, true)]
    [InlineData("can you recommend a playlist of jazz", "jazz", 5, false)]
    public void TryParseSetRequest_MatchesMultiTrackCuratePhrasings(
        string input,
        string expectedQuery,
        int expectedCount,
        bool expectedArtist)
    {
        var request = DjChatIntentRules.TryParseSetRequest(input);

        Assert.NotNull(request);
        Assert.Equal(expectedQuery, request!.Query);
        Assert.Equal(expectedQuery, request.Title);
        Assert.Equal(expectedCount, request.Count);
        Assert.Equal(expectedArtist, request.IsArtistRequest);
    }

    [Theory]
    [InlineData("播放李荣浩的歌")]
    [InlineData("播放周杰伦的晴天")]
    [InlineData("放点轻松的")]
    [InlineData("帮我推荐几首歌")]
    [InlineData("再推荐点同类型的歌")]
    [InlineData("不要推荐一些李荣浩的歌")]
    [InlineData("我给你推荐几首李荣浩的歌")]
    [InlineData("给你推荐一些李荣浩的歌")]
    [InlineData("我推荐一些李荣浩的歌")]
    [InlineData("朋友推荐一些李荣浩的歌")]
    [InlineData("有人推荐几首周杰伦的歌")]
    [InlineData("你之前推荐几首李荣浩的歌")]
    [InlineData("谢谢推荐这些李荣浩的歌")]
    [InlineData("为什么推荐几首李荣浩的歌")]
    [InlineData("你推荐的几首李荣浩的歌")]
    // 「某某的歌」后面是评价或陈述：在聊歌，不是点歌
    [InlineData("你推荐几首李荣浩的歌都不合我口味")]
    [InlineData("你推荐一些周杰伦的歌我都很喜欢")]
    [InlineData("推荐几首周杰伦的歌的朋友举手")]
    [InlineData("你推荐几首周杰伦的歌，我觉得都还行")]
    [InlineData("你推荐几首周杰伦的歌，我全都听过")]
    [InlineData("推荐几首周杰伦的歌，太老了")]
    [InlineData("你推荐几首周杰伦的歌有合唱的吗")]
    // 「某某的歌」后面是在拒绝这位歌手、或者在摇头
    [InlineData("推荐几首周杰伦的歌不要放")]
    [InlineData("推荐几首周杰伦的歌，别再放了")]
    [InlineData("推荐几首周杰伦的歌，不太行")]
    [InlineData("推荐几首周杰伦的歌太老了吧")]
    [InlineData("推荐几首周杰伦的歌，听太多了")]
    [InlineData("推荐几首周杰伦的歌，要不要")]
    [InlineData("推荐几首周杰伦的歌和林俊杰的歌")]
    [InlineData("推荐一些好用的软件")]
    [InlineData("来点评一下周杰伦的歌")]
    [InlineData("播放点赞最高的歌")]
    [InlineData("听点播的歌")]
    [InlineData("推荐点歌软件")]
    [InlineData("I recommend some songs by Jay Chou")]
    [InlineData("my friend recommend some songs by Jay Chou")]
    [InlineData("编排几首歌")]
    [InlineData("不要编排坂井泉水的歌")]
    [InlineData("坂井泉水有几首歌？")]
    [InlineData("排几首什么歌")]
    [InlineData("帮我安排一些学习计划")]
    [InlineData("帮我编排一下今天的行程")]
    [InlineData("帮我挑一组好看的配色")]
    [InlineData("给我来一组笑话")]
    [InlineData("给我整理一批工作资料")]
    [InlineData("make a set of slides")]
    [InlineData(null)]
    [InlineData("")]
    public void TryParseSetRequest_IgnoresSingleSongGenericNegatedAndChitchat(string? input)
        => Assert.Null(DjChatIntentRules.TryParseSetRequest(input));

    [Theory]
    [InlineData(8, 8)]      // 没说几首时用调用方的默认首数
    [InlineData(99, 10)]    // 默认首数也夹在 2..10
    [InlineData(1, 2)]
    public void TryParseSetRequest_FallsBackToClampedDefaultCount(int defaultCount, int expected)
    {
        var request = DjChatIntentRules.TryParseSetRequest("帮我编排一组坂井泉水的歌", defaultCount);

        Assert.Equal(expected, request!.Count);
    }

    [Fact]
    public void TryParseSetRequest_ExplicitCountWinsOverDefault()
    {
        var request = DjChatIntentRules.TryParseSetRequest("来三首毛不易的歌", defaultCount: 8);

        Assert.Equal(3, request!.Count);
    }

    // ---------- 点歌 ----------

    [Fact]
    public void TryParseSongRequest_SplitsArtistAndTitle()
    {
        var request = DjChatIntentRules.TryParseSongRequest("想听李荣浩的麻雀");

        Assert.Equal(new DjSongRequest("李荣浩 麻雀", false, false, "李荣浩", "麻雀"), request);
    }

    [Fact]
    public void TryParseSongRequest_ArtistOnly_IsArtistRequest()
    {
        var request = DjChatIntentRules.TryParseSongRequest("播放李荣浩的歌");

        Assert.Equal(new DjSongRequest("李荣浩", false, true, "李荣浩", null), request);
    }

    [Fact]
    public void TryParseSongRequest_RecommendSingleArtistSong_IsArtistRequest()
    {
        var expected = new DjSongRequest("李荣浩", false, true, "李荣浩", null);
        Assert.Equal(expected, DjChatIntentRules.TryParseSongRequest("给我推荐一首李荣浩的歌"));
        Assert.Equal(expected, DjChatIntentRules.TryParseSongRequest("推荐一首李荣浩的歌吧"));
        Assert.Equal(expected, DjChatIntentRules.TryParseSongRequest("能不能推荐一首李荣浩的歌吗"));
        // 限定词是情绪不是歌手：按普通关键词去找，不按歌手严格匹配；搜索词与「推荐几首悲伤的歌」一致
        Assert.Equal(
            new DjSongRequest("悲伤的歌", false, false, null, null),
            DjChatIntentRules.TryParseSongRequest("推荐一首悲伤的歌"));
        // 单曲点歌收尾的「来听听」同样不是歌名的一部分
        Assert.Equal(expected, DjChatIntentRules.TryParseSongRequest("给我推荐一首李荣浩的歌来听听"));
        Assert.Equal(expected, DjChatIntentRules.TryParseSongRequest("推荐一首李荣浩的歌给她听一下"));
        Assert.Equal(expected, DjChatIntentRules.TryParseSongRequest("放一首李荣浩的歌，要粤语的"));
        // 书名号外面的语气词一定在歌名外面
        Assert.Equal(
            new DjSongRequest("晴天", false, false, null, "晴天"),
            DjChatIntentRules.TryParseSongRequest("放一首《晴天》吧"));
        Assert.Equal(
            new DjSongRequest("爱你", false, false, null, "爱你"),
            DjChatIntentRules.TryParseSongRequest("来一首《爱你》啦"));
        // 歌名自己带的语气词不动（成组点歌里才剥）
        Assert.Equal(
            new DjSongRequest("你好吗", false, false, null, "你好吗"),
            DjChatIntentRules.TryParseSongRequest("放一首你好吗"));
        Assert.Equal(
            new DjSongRequest("我们结婚吧", false, false, null, "我们结婚吧"),
            DjChatIntentRules.TryParseSongRequest("放一首我们结婚吧"));
        // 歌名本身就叫「谢谢」的不剥
        Assert.Equal(
            new DjSongRequest("谢谢", false, false, null, "谢谢"),
            DjChatIntentRules.TryParseSongRequest("放一首谢谢"));
        Assert.Null(DjChatIntentRules.TryParseSongRequest("推荐一首歌"));
        Assert.Null(DjChatIntentRules.TryParseSongRequest("我给你推荐一首李荣浩的歌"));
        Assert.Null(DjChatIntentRules.TryParseSongRequest("朋友推荐一首李荣浩的歌"));
        Assert.Null(DjChatIntentRules.TryParseSongRequest("有人推荐一首李荣浩的歌"));
        Assert.Null(DjChatIntentRules.TryParseSongRequest("谁推荐一首李荣浩的歌？"));
        Assert.Null(DjChatIntentRules.TryParseSongRequest("不要推荐一首李荣浩的歌"));
    }

    [Fact]
    public void TryParseSongRequest_BareTitleWithDash_NeedsConfidentMatch()
    {
        // 没有动词的裸文本只是弱命中：调用方要先确认库里真有这首歌
        var request = DjChatIntentRules.TryParseSongRequest("李荣浩 - 麻雀");

        Assert.Equal(new DjSongRequest("李荣浩 - 麻雀", true, false, null, "李荣浩 - 麻雀"), request);
    }

    [Fact]
    public void TryParseSongRequest_BookTitleMarks_ExplicitTitle()
    {
        var request = DjChatIntentRules.TryParseSongRequest("《晚安》");

        // 与问候语撞名的歌靠书名号过守卫；仍是弱命中，要过精确匹配预检
        Assert.Equal(new DjSongRequest("晚安", true, false, null, "晚安"), request);
        Assert.Null(DjChatIntentRules.TryParseSongRequest("晚安"));
    }

    [Theory]
    [InlineData("不想听 周杰伦的歌")]
    [InlineData("不要听 周杰伦")]
    [InlineData("别再放 周杰伦")]
    [InlineData("不想再听 周杰伦")]
    [InlineData("播放歌")]           // 没有具体歌名的泛请求
    [InlineData("在吗")]
    [InlineData("今天天气怎么样")]
    [InlineData(null)]
    [InlineData("")]
    public void TryParseSongRequest_NegatedGenericOrChitchat_IsNull(string? input)
        => Assert.Null(DjChatIntentRules.TryParseSongRequest(input));

    [Fact]
    public void TryParseSongRequest_NegationWordAwayFromVerb_StillParses()
    {
        // “心情不好”的“不”不紧贴动词，不是否定请求
        var request = DjChatIntentRules.TryParseSongRequest("今天心情不好，想听 周杰伦");

        Assert.Equal(new DjSongRequest("周杰伦", false, false, null, "周杰伦"), request);
    }

    [Fact]
    public void NormalizeSearchQuery_SplitsTheThreeShapes()
    {
        Assert.Equal(new DjSongQuery("李荣浩", true, "李荣浩", null), DjChatIntentRules.NormalizeSearchQuery("李荣浩的歌"));
        Assert.Equal(new DjSongQuery("李荣浩 麻雀", false, "李荣浩", "麻雀"), DjChatIntentRules.NormalizeSearchQuery("李荣浩 - 麻雀"));
        Assert.Equal(new DjSongQuery("周杰伦 晴天", false, "周杰伦", "晴天"), DjChatIntentRules.NormalizeSearchQuery("周杰伦的晴天"));
        Assert.Equal(new DjSongQuery("晴天", false, null, "晴天"), DjChatIntentRules.NormalizeSearchQuery("晴天"));
        Assert.Equal(new DjSongQuery(string.Empty, false, null, string.Empty), DjChatIntentRules.NormalizeSearchQuery(null));
    }

    // ---------- 单曲点歌升级成一组 ----------

    [Theory]
    [InlineData("连播坂井泉水", DjSetFallbackKind.Unspecified)]
    [InlineData("帮我编排一组坂井泉水的歌", DjSetFallbackKind.Artist)]
    public void UpgradeSinglePlayToSet_KeepsModelPickAsFirstTrack(string userText, DjSetFallbackKind expectedKind)
    {
        var requestedSet = DjChatIntentRules.TryParseSetRequest(userText)!;

        var upgraded = DjChatIntentRules.UpgradeSinglePlayToSet("坂井泉水 負けないで", requestedSet);

        AssertCommand(DjPlaybackAction.PlaySet, "坂井泉水", ["坂井泉水 負けないで"], 5, upgraded);
        Assert.Equal(expectedKind, upgraded.FallbackKind);
        Assert.Equal("坂井泉水", upgraded!.Title);
    }

    [Fact]
    public void UpgradeSinglePlayToSet_SameAsSetQuery_AddsNothing()
    {
        var requestedSet = DjChatIntentRules.TryParseSetRequest("连播坂井泉水")!;

        var upgraded = DjChatIntentRules.UpgradeSinglePlayToSet("坂井泉水 ", requestedSet);

        AssertCommand(DjPlaybackAction.PlaySet, "坂井泉水", [], 5, upgraded);
    }

    // ---------- 模型漏发指令时补发 ----------

    [Fact]
    public void PatchOmittedCommand_SetRequested_CuratesASet()
    {
        var patch = DjChatIntentRules.PatchOmittedCommand(
            "帮我编排一组坂井泉水的歌", "好呀，马上安排", command: null, hasSettingChanges: false);

        AssertCommand(DjPlaybackAction.PlaySet, "坂井泉水", [], 5, patch?.Command);
        Assert.Equal(DjSetFallbackKind.Artist, patch!.Command.FallbackKind);
        Assert.False(patch.PreferArtistMatch);
    }

    [Fact]
    public void PatchOmittedCommand_RecommendSomeArtistSongs_CuratesArtistSet()
    {
        var patch = DjChatIntentRules.PatchOmittedCommand(
            "推荐一些李荣浩的歌", "李荣浩的《模特》《李白》《年少有为》都很经典呀！", command: null, hasSettingChanges: false);

        AssertCommand(DjPlaybackAction.PlaySet, "李荣浩", [], 5, patch?.Command);
        Assert.Equal(DjSetFallbackKind.Artist, patch!.Command.FallbackKind);
        Assert.False(patch.PreferArtistMatch);
    }

    [Fact]
    public void PatchOmittedCommand_PlaysTheModelOmitted()
    {
        var patch = DjChatIntentRules.PatchOmittedCommand(
            "想听李荣浩的麻雀", "好呀，这就为你放李荣浩的麻雀", command: null, hasSettingChanges: false);

        AssertCommand(DjPlaybackAction.Play, "李荣浩 麻雀", [], 0, patch?.Command);
        Assert.False(patch!.PreferArtistMatch);
    }

    [Fact]
    public void PatchOmittedCommand_ArtistSongs_PrefersTheArtist()
    {
        var patch = DjChatIntentRules.PatchOmittedCommand(
            "播放李荣浩的歌", "这就安排", command: null, hasSettingChanges: false);

        AssertCommand(DjPlaybackAction.Play, "李荣浩", [], 0, patch?.Command);
        Assert.True(patch!.PreferArtistMatch);
    }

    [Fact]
    public void PatchOmittedCommand_BareTitleWithoutVerb_IsNotPatched()
    {
        // 没说动词的裸歌名只是弱命中，可能是闲聊：模型没发指令就不补
        var patch = DjChatIntentRules.PatchOmittedCommand(
            "今天好累", "辛苦啦，深呼吸一下，我陪你聊聊", command: null, hasSettingChanges: false);

        Assert.Null(patch);
        Assert.Null(DjChatIntentRules.PatchOmittedCommand(
            "麻雀", "好呀", command: null, hasSettingChanges: false));
    }

    [Theory]
    [InlineData("我们聊点别的")]
    [InlineData("不要推荐")]
    [InlineData("有类似的软件吗")]
    [InlineData("这是你推荐的歌吗")]
    public void PatchOmittedCommand_NotARequest_IsNotPatched(string userText)
        => Assert.Null(DjChatIntentRules.PatchOmittedCommand(userText, "好的", command: null, hasSettingChanges: false));

    [Fact]
    public void PatchOmittedCommand_FreshRecommendation_RecommendsMore()
    {
        var patch = DjChatIntentRules.PatchOmittedCommand(
            "推荐一首歌", "好的，给你推荐一首", command: null, hasSettingChanges: false);

        AssertCommand(DjPlaybackAction.RecommendMore, null, [], 0, patch?.Command);
    }

    [Theory]
    [InlineData("想听什么风格的呢？")]     // 模型在反问，等听众回答
    [InlineData("那就听听《晴天》吧")]     // 模型自己点名了曲目，补泛推荐会对不上
    public void PatchOmittedCommand_ReplyAsksBackOrNamesASong_IsNotPatched(string replyText)
        => Assert.Null(DjChatIntentRules.PatchOmittedCommand("推荐一首歌", replyText, command: null, hasSettingChanges: false));

    [Theory]
    [InlineData("播放李荣浩的麻雀", "抱歉，这首歌暂时找不到呢")]
    [InlineData("推荐一首歌", "Sorry, I can't find anything to play.")]
    [InlineData("帮我编排一组坂井泉水的歌", "版权原因，无法播放")]
    public void PatchOmittedCommand_ReplyRefuses_IsNotPatched(string userText, string replyText)
        => Assert.Null(DjChatIntentRules.PatchOmittedCommand(userText, replyText, command: null, hasSettingChanges: false));

    [Fact]
    public void PatchOmittedCommand_SettingChangeRequestedThisTurn_IsNotPatched()
    {
        // 同一句话里既点了歌又要改设置：模型只发了设置变更、没发点歌指令时，不替它补点歌
        const string userText = "播放晴天，顺便把音量调到 50";
        const string replyText = "好的，音量调好了，马上放晴天";

        var patch = DjChatIntentRules.PatchOmittedCommand(userText, replyText, command: null, hasSettingChanges: true);

        Assert.Null(patch);
        // 没带设置变更时，同一句话会补出点歌
        AssertCommand(DjPlaybackAction.Play, "晴天，顺便把音量调到 50", [], 0,
            DjChatIntentRules.PatchOmittedCommand(userText, replyText, command: null, hasSettingChanges: false)?.Command);
    }

    [Fact]
    public void PatchOmittedCommand_SinglePlayForASetRequest_UpgradesToSet()
    {
        var single = new DjPlaybackCommand(DjPlaybackAction.Play, "坂井泉水 負けないで", [], 0);

        var patch = DjChatIntentRules.PatchOmittedCommand(
            "连播坂井泉水", "这就安排", single, hasSettingChanges: false);

        AssertCommand(DjPlaybackAction.PlaySet, "坂井泉水", ["坂井泉水 負けないで"], 5, patch?.Command);
    }

    [Theory]
    [InlineData(DjPlaybackAction.Next)]
    [InlineData(DjPlaybackAction.Pause)]
    [InlineData(DjPlaybackAction.PlaySet)]
    public void PatchOmittedCommand_OtherCommandsAreLeftAlone(DjPlaybackAction action)
    {
        var command = new DjPlaybackCommand(action, "坂井泉水", [], 5);

        var patch = DjChatIntentRules.PatchOmittedCommand(
            "连播坂井泉水", "好的", command, hasSettingChanges: false);

        Assert.Null(patch);
    }

    [Fact]
    public void PatchOmittedCommand_UsesTheCallerDefaultSetSize()
    {
        var patch = DjChatIntentRules.PatchOmittedCommand(
            "帮我编排一组坂井泉水的歌", "好呀", command: null, hasSettingChanges: false, defaultPlaySetSize: 8);

        Assert.Equal(8, patch?.Command.Count);
    }

    // ---------- 归一化 ----------

    [Fact]
    public void NormalizeSongQuery_StripsQuotesPunctuationAndExtraSpaces()
    {
        Assert.Equal("晴天", DjChatIntentRules.NormalizeSongQuery("  《晴天》。 "));
        Assert.Equal("稻香 周杰伦", DjChatIntentRules.NormalizeSongQuery("稻香   周杰伦"));
        Assert.Equal(string.Empty, DjChatIntentRules.NormalizeSongQuery(null));
    }

    [Fact]
    public void NormalizeForMusicCompare_IgnoresCaseSpacesAndPunctuation()
    {
        Assert.Equal(
            DjChatIntentRules.NormalizeForMusicCompare("Jay Chou"),
            DjChatIntentRules.NormalizeForMusicCompare("jay-chou"));
        Assert.Equal(string.Empty, DjChatIntentRules.NormalizeForMusicCompare(null));
    }

    // ---------- 台词语义 ----------

    [Theory]
    [InlineData("抱歉，这首歌暂时找不到呢", true)]
    [InlineData("版权原因，无法播放这首歌", true)]
    [InlineData("Sorry, I can't find that one.", true)]
    [InlineData("好呀，这就为你放李荣浩的麻雀", false)]
    [InlineData("抱歉让你久等啦，这就给你安排", false)]   // 礼貌用语不算拒绝
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LooksLikeRefusal_OnlyHighConfidenceRefusals(string? reply, bool expected)
        => Assert.Equal(expected, DjChatIntentRules.LooksLikeRefusal(reply));

    // 听众在拒绝或叫停某首歌：只认紧贴动词的否定词，话里有带动词的正向请求时以正向为准
    [Theory]
    [InlineData("别放晴天了", true)]
    [InlineData("不想听周杰伦了", true)]
    [InlineData("不要听这首歌了", true)]
    [InlineData("停止播放", true)]
    [InlineData("别再放这首歌", true)]
    [InlineData("能不能不放这首歌", true)]
    [InlineData("不听了，太吵了", true)]
    [InlineData("Don't play that song", true)]
    [InlineData("Stop playing this one", true)]
    [InlineData("放一首晴天", false)]
    [InlineData("我想听晴天", false)]
    [InlineData("今天心情不好，想听点安静的", false)]
    [InlineData("没听过大张伟的歌，放一首", false)]          // 「没听」被否定，但后面有正向的「放」
    [InlineData("来几首没听过的周杰伦的歌", false)]
    [InlineData("推荐几首没听过的歌", false)]
    [InlineData("不要放别的歌，就放晴天", false)]
    [InlineData("别再放周杰伦了，来首陈奕迅", false)]
    [InlineData("别放晴天了，换成周杰伦", false)]            // 拒绝一首、另点一位：后半句是正向
    [InlineData("不想听周杰伦的歌了，改成《晴天》吧", false)]
    [InlineData("别放这个了，播陈奕迅", false)]
    [InlineData("别放周杰伦了，来三首陈奕迅的歌", false)]    // 后半句是编排一组的写法
    [InlineData("别放周杰伦了，安排几首陈奕迅的歌", false)]  // 编排一组的写法可以不带动词表里的字
    [InlineData("Don't play that song, play Jay Chou instead", false)]
    [InlineData("别放这首歌了，不想换了", true)]
    [InlineData("I don't want to listen to this anymore", true)]
    [InlineData("这首歌不好听", false)]                      // 「不好」说的是听感，没有紧贴动词
    [InlineData("别放听海了", true)]                          // 紧跟在动词后的动词字是歌名的一部分，不单独算一处
    [InlineData("别再放播放器吧", true)]
    [InlineData("别放了听听别的", false)]                    // 隔了字的「听」是另一处动词，没被否定
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RefusesPlayback_OnlyWhenEveryPlaybackVerbIsNegated(string? text, bool expected)
        => Assert.Equal(expected, DjChatIntentRules.RefusesPlayback(text));

    // 拦的是「点的正是被拒的那一首」：认得出被拒的是哪一首时，DJ 换一首别的歌照常；
    // 认不出（停止播放、别放了）时点了什么都算；说「这首」时拿正在播的歌名去比
    [Theory]
    [InlineData("别放晴天了", "play", "晴天", null, true)]            // 点的正是被拒的那首
    [InlineData("别放晴天了", "play", "周杰伦 晴天", null, true)]      // 关键词里带着歌手也算
    [InlineData("别放晴天了", "play", "稻香", null, false)]            // DJ 顺势换一首：照常
    [InlineData("别放晴天了", "play", "稻香|晴天", null, true)]         // 一组里有一首是被拒的
    [InlineData("不想听周杰伦了", "play", "七里香", null, false)]
    [InlineData("不想听周杰伦了", "play", "周杰伦 七里香", null, true)]
    [InlineData("不想听周杰伦了", "play_set", "周杰伦", null, true)]   // 拒绝的是歌手：编排他的专场也拦
    [InlineData("别放周杰伦的新歌了", "play", "周杰伦", null, true)]    // 被拒的说得更具体，点的只带歌手
    [InlineData("不想听英文歌", "play", "安静的歌", null, false)]
    [InlineData("停止播放", "play", "稻香", null, true)]               // 认不出被拒的是哪一首
    [InlineData("别放了", "play", "稻香", null, true)]
    [InlineData("别放歌了", "play", "稻香", null, true)]               // 只说得出一个「歌」字，同样认不出
    [InlineData("别放这首歌了", "play", "晴天", "晴天", true)]          // 「这首」说的是正在播的
    [InlineData("别放这首歌了", "play", "稻香", "晴天", false)]
    [InlineData("别放这首歌了", "play", "稻香", null, true)]           // 不知道正在播什么：拦
    [InlineData("别放听海了", "play", "听海", null, true)]             // 歌名里带动词字
    [InlineData("别放晴天了", "next", null, null, false)]              // 只管点歌与编排
    [InlineData("放一首晴天", "play", "晴天", null, false)]             // 不是拒绝句
    [InlineData("别放周杰伦了，来首陈奕迅", "play", "周杰伦", null, false)]
    [InlineData("Don't play Jay Chou", "play", "七里香", null, false)]
    [InlineData("Don't play Jay Chou", "play", "Jay Chou", null, true)]
    [InlineData("Stop playing this one", "play", "晴天", "晴天", true)]
    [InlineData("别放周杰伦的歌了", "play", "晴天 周杰伦", null, true)]   // 说的是「某某的歌」，只看某某
    [InlineData("别放周杰伦的歌了", "play", "稻香", null, false)]
    [InlineData("别放《晴天》了", "play", "晴天", null, true)]              // 带书名号也算说出了是哪一首
    [InlineData("别放《晴天》了", "play", "稻香", null, false)]
    [InlineData("别放那英的歌了", "play", "那英 征服", null, true)]         // 「那」开头的是名字，不是「那首」
    [InlineData("别放那英的歌了", "play", "稻香", null, false)]
    [InlineData("别放这首周杰伦的歌了", "play", "晴天 周杰伦", null, true)] // 指示词后面带着名字：只去掉指示词
    [InlineData("别放那个男人", "play", "那个男人", null, true)]
    [InlineData("别放音乐了", "play", "稻香", null, true)]                 // 泛指的说不出是哪一首：点了什么都拦
    [InlineData("别放歌曲了", "play", "稻香", null, true)]
    [InlineData("别放它了", "play", "晴天", "晴天", true)]
    [InlineData("别放它了", "play", "稻香", "晴天", false)]
    [InlineData("Don't play Love Story anymore", "play", "Love Story", null, true)]      // 英文的歌名里有空格
    [InlineData("Don't play Love Story anymore", "play", "Love Me Tender", null, false)]
    [InlineData("Don't play Jay Chou anymore", "play", "Jay Chou 七里香", null, true)]
    [InlineData("Stop playing music", "play", "Sunny Day", null, true)]
    [InlineData("Stop playing that song", "play", "晴天", "晴天", true)]
    [InlineData("Stop playing that song", "play", "稻香", "晴天", false)]
    [InlineData("别放周杰伦和陈奕迅了", "play", "晴天 周杰伦", null, true)]   // 一次拒了两位，分开比
    [InlineData("别放周杰伦和陈奕迅了", "play", "七里香 陈奕迅", null, true)]
    [InlineData("别放周杰伦和陈奕迅了", "play", "稻香", null, false)]
    [InlineData("Don't play Jay Chou or Eason Chan", "play", "七里香", null, false)]
    [InlineData("Don't play anything by Jay Chou", "play", "晴天 Jay Chou", null, true)]  // 「anything by 某某」只看某某
    [InlineData("Don't play anything by Jay Chou", "play", "稻香", null, false)]
    public void PlaysRefusedSong_OnlyBlocksTheSongTheListenerRefused(
        string text, string action, string? queries, string? currentTitle, bool expected)
    {
        var parts = queries?.Split('|') ?? [];
        var command = new DjPlaybackCommand(
            action == "play" ? DjPlaybackAction.Play : action == "play_set" ? DjPlaybackAction.PlaySet : DjPlaybackAction.Next,
            action == "play_set" ? queries : parts.FirstOrDefault(),
            parts.Length > 1 ? parts : [],
            1);

        Assert.Equal(expected, DjChatIntentRules.PlaysRefusedSong(text, command, currentTitle));
    }

    // 一组点播里条目另行写明的歌名也算：关键词是歌手，被拒的那首藏在条目里
    [Fact]
    public void PlaysRefusedSong_ChecksTitlesDeclaredOnSetItems()
    {
        var command = new DjPlaybackCommand(
            DjPlaybackAction.PlaySet, "周杰伦", ["周杰伦"], 2)
        {
            ItemDetails = new Dictionary<string, DjSetItemDetails> { ["周杰伦"] = new("周杰伦", "晴天") }
        };

        Assert.True(DjChatIntentRules.PlaysRefusedSong("别放晴天了", command));
    }

    [Theory]
    [InlineData("想听什么风格的呢？", true)]
    [InlineData("那就听听《晴天》吧", true)]
    [InlineData("好的，这就安排", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LooksLikeClarificationOrNamedSong_DetectsQuestionsAndBookTitles(string? reply, bool expected)
        => Assert.Equal(expected, DjChatIntentRules.LooksLikeClarificationOrNamedSong(reply));

    // ---------- 没有可用的大模型时按本地规则得出的指令 ----------

    [Theory]
    [InlineData("推荐一首歌")]
    [InlineData("来一首")]
    public void BuildLocalPlaybackCommand_FreshRecommendation(string text)
        => AssertCommand(DjPlaybackAction.RecommendMore, null, Array.Empty<string>(), 0,
            DjChatIntentRules.BuildLocalPlaybackCommand(text, 5));

    [Theory]
    [InlineData("来三首毛不易的歌", "毛不易", 3, DjSetFallbackKind.Artist)]
    [InlineData("放一组深夜爵士", "深夜爵士", 8, DjSetFallbackKind.Unspecified)]
    [InlineData("帮我编排一组坂井泉水的歌", "坂井泉水", 8, DjSetFallbackKind.Artist)]
    public void BuildLocalPlaybackCommand_SetRequest(string text, string query, int count, DjSetFallbackKind fallback)
    {
        var command = DjChatIntentRules.BuildLocalPlaybackCommand(text, 8);

        AssertCommand(DjPlaybackAction.PlaySet, query, Array.Empty<string>(), count, command);
        Assert.Equal(fallback, command!.FallbackKind);
        Assert.False(command.RequiresConfidentMatch);
    }

    [Theory]
    [InlineData("想听李荣浩的麻雀", "李荣浩 麻雀", false)]
    [InlineData("李荣浩 - 麻雀", "李荣浩 - 麻雀", true)]
    [InlineData("《晚安》", "晚安", true)]
    [InlineData("不要编排坂井泉水的歌", "不要编排坂井泉水的歌", true)]   // 整句被当成裸歌名的弱命中：靠可信匹配把关
    public void BuildLocalPlaybackCommand_SongRequestMarksWeakHits(string text, string query, bool needsConfidentMatch)
    {
        var command = DjChatIntentRules.BuildLocalPlaybackCommand(text, 5);

        AssertCommand(DjPlaybackAction.Play, query, Array.Empty<string>(), 0, command);
        Assert.Equal(needsConfidentMatch, command!.RequiresConfidentMatch);
    }

    [Fact]
    public void BuildLocalPlaybackCommand_ArtistSongsPlayAsOneSongArtistSet()
    {
        var command = DjChatIntentRules.BuildLocalPlaybackCommand("播放李荣浩的歌", 5);

        AssertCommand(DjPlaybackAction.PlaySet, "李荣浩", Array.Empty<string>(), 1, command);
        Assert.Equal(DjSetFallbackKind.Artist, command!.FallbackKind);
    }

    [Theory]
    [InlineData("不想听 周杰伦的歌")]
    [InlineData("在吗")]
    [InlineData("今天天气怎么样")]
    [InlineData("播放歌")]
    [InlineData(null)]
    [InlineData("")]
    public void BuildLocalPlaybackCommand_NegatedGenericOrChitchatIsNull(string? text)
        => Assert.Null(DjChatIntentRules.BuildLocalPlaybackCommand(text, 5));

    [Fact]
    public void ConfidentCandidates_DoNotReplaceFilteredOrUnplayableHitsWithUnrelatedSongs()
    {
        var cover = new OnlineTrack { Title = "晴天", Artist = "某某翻唱" };
        var unrelated = new OnlineTrack { Title = "稻香", Artist = "周杰伦" };
        var wanted = new OnlineTrack { Title = "晴天", Artist = "周杰伦" };
        Assert.Empty(DjChatIntentRules.SelectConfidentCandidates("晴天", [cover, unrelated]));
        Assert.Empty(DjChatIntentRules.SelectConfidentCandidates("晴天", [unrelated, wanted]));
        Assert.Same(wanted, Assert.Single(DjChatIntentRules.SelectConfidentCandidates("晴天", [cover, wanted, unrelated])));
        Assert.Same(wanted, Assert.Single(DjChatIntentRules.SelectConfidentCandidates("晴天", [wanted, unrelated])));
    }

    [Theory]
    [InlineData("晴天", "晴天", "周杰伦", true)]
    [InlineData("今天星期几", "...", "无名", false)]
    [InlineData("周杰伦", "稻香", "周杰伦", true)]
    [InlineData("shape of you", "Shape Of You (Live)", "Ed Sheeran", true)]
    [InlineData("江南", "江南style", "PSY", false)]        // 短词只认全等，包含不算
    [InlineData("晴天", "稻香", "周杰伦", false)]
    [InlineData("", "晴天", "周杰伦", false)]
    public void IsConfidentMusicMatch_ExactOrLongContainmentOnly(string query, string title, string artist, bool expected)
        => Assert.Equal(expected, DjChatIntentRules.IsConfidentMusicMatch(query, new OnlineTrack { Title = title, Artist = artist }));

    // ---------- 一次点了几位歌手：轮着排满要的首数 ----------

    [Theory]
    [InlineData("来几首周杰伦和林俊杰的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    [InlineData("来两首周杰伦和林俊杰的歌", "周杰伦|林俊杰")]
    [InlineData("来十首周杰伦和林俊杰的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦|林俊杰|周杰伦|林俊杰|周杰伦|林俊杰")]
    [InlineData("来几首周杰伦的和林俊杰的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    [InlineData("放一些周杰伦跟林俊杰的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    [InlineData("推荐几首陈奕迅与王菲的歌", "陈奕迅|王菲|陈奕迅|王菲|陈奕迅")]
    [InlineData("编排一组邓丽君、周杰伦的歌", "邓丽君|周杰伦|邓丽君|周杰伦|邓丽君")]
    [InlineData("来点五月天还有周杰伦的歌", "五月天|周杰伦|五月天|周杰伦|五月天")]
    [InlineData("来三首周杰伦加上林俊杰的歌", "周杰伦|林俊杰|周杰伦")]
    [InlineData("来几首周杰伦、林俊杰、陈奕迅的歌", "周杰伦|林俊杰|陈奕迅|周杰伦|林俊杰")]
    [InlineData("来几首周杰伦的歌和林俊杰的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    [InlineData("来几首周杰伦或林俊杰的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    [InlineData("来几首周杰伦还有林俊杰还有陈奕迅的歌", "周杰伦|林俊杰|陈奕迅|周杰伦|林俊杰")]
    [InlineData("来几首周杰伦、林俊杰和陈奕迅的歌", "周杰伦|林俊杰|陈奕迅|周杰伦|林俊杰")]
    [InlineData("来几首周杰伦的、林俊杰的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    [InlineData("放几首周杰伦和林俊杰合唱的歌", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    [InlineData("放几首刘和刚、周杰伦的歌", "刘和刚|周杰伦|刘和刚|周杰伦|刘和刚")]
    [InlineData("来几首和平饭店、周杰伦的歌", "和平饭店|周杰伦|和平饭店|周杰伦|和平饭店")]
    [InlineData("来几首周杰伦和林俊杰的歌，要粤语的说", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦")]
    public void TryParseSetRequest_SeveralArtists_TakeTurns(string text, string itemQueries)
    {
        var request = DjChatIntentRules.TryParseSetRequest(text);

        Assert.NotNull(request);
        Assert.True(request!.IsArtistRequest);
        Assert.Equal(itemQueries, string.Join("|", request.ItemQueries!));
        Assert.Equal(request.Count, request.ItemQueries!.Count);

        // 没有大模型时的本地规则与模型漏发指令时的补发，逐首关键词都是这一组
        Assert.Equal(itemQueries, string.Join("|", DjChatIntentRules.BuildLocalPlaybackCommand(text, 5)!.Queries));
        var patch = DjChatIntentRules.PatchOmittedCommand(text, "好的，这就安排。", null, false);
        Assert.Equal(itemQueries, string.Join("|", patch!.Command.Queries));
        Assert.Equal(DjSetFallbackKind.Artist, patch.Command.FallbackKind);
    }

    [Theory]
    [InlineData("来几首刘和刚的歌")]                 // 名字里带「和」
    [InlineData("来几首与非门的歌")]
    [InlineData("来几首和平饭店的歌")]
    [InlineData("来几首刘和刚与周杰伦的歌")]          // 分不干净：说不准哪几个字是名字
    [InlineData("来几首周杰伦和刘和刚的歌")]
    [InlineData("来几首周杰伦、刘和刚和林俊杰的歌")]
    [InlineData("来几首周杰伦和与非门的歌")]
    [InlineData("来几首周杰伦、与非门的歌")]
    [InlineData("来几首周杰伦、和林俊杰的歌")]
    [InlineData("来几首王、周杰伦的歌")]                 // 一位只剩一个字
    [InlineData("推荐几首周杰伦、陈奕迅、林俊杰、王菲、邓丽君的歌")]   // 至多四位
    [InlineData("来几首周杰伦和摇滚的歌")]            // 歌手和曲风词混着
    [InlineData("来几首「刘和刚」和「周杰伦」的歌")]
    public void TryParseSetRequest_ArtistNameCannotBeToldApart_IsNotSplit(string text)
    {
        var request = DjChatIntentRules.TryParseSetRequest(text);

        Assert.NotNull(request);
        Assert.True(request!.IsArtistRequest);
        Assert.Null(request.ItemQueries);
        Assert.Empty(DjChatIntentRules.BuildLocalPlaybackCommand(text, 5)!.Queries);
    }

    [Fact]
    public void UpgradeSinglePlayToSet_SeveralArtists_ContinuesFromTheSecondArtist()
    {
        var set = DjChatIntentRules.TryParseSetRequest("来几首周杰伦和林俊杰的歌")!;

        // 模型点的首曲是周杰伦的：后面从林俊杰轮起，同一位不连着来两首
        var command = DjChatIntentRules.UpgradeSinglePlayToSet("周杰伦 晴天", set);

        Assert.Equal("周杰伦 晴天|林俊杰|周杰伦|林俊杰|周杰伦", string.Join("|", command.Queries));
        Assert.Equal(5, command.Count);
        Assert.Equal("周杰伦和林俊杰", command.Query);
        Assert.Equal(DjSetFallbackKind.Artist, command.FallbackKind);
    }

    // ---------- 「悲伤和伤感的歌」「小清新的歌」：限定词说的是歌，不是歌手 ----------

    [Theory]
    [InlineData("来几首悲伤和伤感的歌")]
    [InlineData("来几首非常悲伤和特别伤感的歌")]
    [InlineData("来几首安静和放松的歌")]
    [InlineData("推荐几首摇滚和金属的歌")]
    [InlineData("来几首粤语和国语的歌")]
    [InlineData("来几首英文和日文的歌")]
    [InlineData("推荐几首小清新的歌")]
    [InlineData("来几首丧的歌")]
    [InlineData("推荐几首有点吵的歌")]
    [InlineData("来几首男声的歌")]
    [InlineData("来几首女歌手的歌")]
    [InlineData("来几首童声的歌")]
    [InlineData("推荐几首睡前的歌")]
    [InlineData("来几首朋克的歌")]
    [InlineData("推荐几首金属的歌")]
    [InlineData("来几首雷鬼的歌")]
    [InlineData("推荐几首二次元的歌")]
    [InlineData("来几首国潮的歌")]
    [InlineData("推荐几首治愈系的歌")]
    [InlineData("推荐几首硬核的歌")]
    [InlineData("来几首美声的歌")]
    public void TryParseSetRequest_StyleQualifiers_AreNotArtists(string text)
    {
        var request = DjChatIntentRules.TryParseSetRequest(text);

        Assert.NotNull(request);
        Assert.False(request!.IsArtistRequest);
        Assert.Null(request.ItemQueries);
        var command = DjChatIntentRules.BuildLocalPlaybackCommand(text, 5)!;
        Assert.Equal(DjSetFallbackKind.Unspecified, command.FallbackKind);
        Assert.Empty(command.Queries);
    }

    // ---------- 一句话里连着点了几样 ----------

    [Theory]
    [InlineData("放一首晴天，再来一首夜曲", null, "晴天|夜曲", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天, 再来一首夜曲", null, "晴天|夜曲", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，再来一首夜曲！", null, "晴天|夜曲", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，还有一首夜曲", null, "晴天|夜曲", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，顺便推荐一首稻香", null, "晴天|稻香", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，另外再来一首夜曲", null, "晴天|夜曲", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，然后再来一首夜曲", null, "晴天|夜曲", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("来一首七里香，然后放一首稻香", null, "七里香|稻香", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，再点一首龙卷风", null, "晴天|龙卷风", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("来一首夜曲，听一首晴天", null, "夜曲|晴天", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，来一首《夜曲》", null, "晴天|夜曲", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，放一首夜曲，放一首稻香", null, "晴天|夜曲|稻香", 3, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，然后来一首稻香，再来一首龙卷风", null, "晴天|稻香|龙卷风", 3, DjSetFallbackKind.Unspecified)]
    [InlineData("来一首晴天，再来一首七里香，谢谢", null, "晴天|七里香", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，再放一首稻香，可以吗", null, "晴天|稻香", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("来一首晴天，再来一首稻香，好吗", null, "晴天|稻香", 2, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，来两首快歌", null, "晴天|快歌|快歌", 3, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，来两首快歌好吗", null, "晴天|快歌|快歌", 3, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，另外来两首轻音乐", null, "晴天|轻音乐|轻音乐", 3, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，来多首快歌", null, "晴天|快歌|快歌|快歌|快歌|快歌", 6, DjSetFallbackKind.Unspecified)]
    [InlineData("来两首快歌，放一首晴天", "快歌", "快歌|快歌|晴天", 3, DjSetFallbackKind.Unspecified)]
    [InlineData("放一首晴天，另外放两首轻音乐，顺便来三首钢琴曲", null, "晴天|轻音乐|轻音乐|钢琴曲|钢琴曲|钢琴曲", 6, DjSetFallbackKind.Unspecified)]
    [InlineData("来两首轻音乐，再来两首古典，再来两首爵士", "轻音乐", "轻音乐|轻音乐|古典|古典|爵士|爵士", 6, DjSetFallbackKind.Unspecified)]
    [InlineData("来几首周杰伦的歌，来两首快歌", "周杰伦", "周杰伦|周杰伦|周杰伦|周杰伦|周杰伦|快歌|快歌", 7, DjSetFallbackKind.Artist)]
    [InlineData("来几首周杰伦的歌，再来一首夜曲", "周杰伦", "周杰伦|周杰伦|周杰伦|周杰伦|周杰伦|夜曲", 6, DjSetFallbackKind.Artist)]
    [InlineData("来几首周杰伦的歌，再来两首陈奕迅的歌", "周杰伦", "周杰伦|周杰伦|周杰伦|周杰伦|周杰伦|陈奕迅|陈奕迅", 7, DjSetFallbackKind.Artist)]
    [InlineData("来几首周杰伦和林俊杰的歌，再来一首夜曲", "周杰伦和林俊杰", "周杰伦|林俊杰|周杰伦|林俊杰|周杰伦|夜曲", 6, DjSetFallbackKind.Artist)]
    [InlineData("来几首邓丽君和周杰伦的歌，放一首晴天", "邓丽君和周杰伦", "邓丽君|周杰伦|邓丽君|周杰伦|邓丽君|晴天", 6, DjSetFallbackKind.Artist)]
    [InlineData("放周杰伦的歌，再来一首夜曲", "周杰伦", "周杰伦|夜曲", 2, DjSetFallbackKind.Artist)]
    [InlineData("放一首周杰伦的歌，再来一首林俊杰的歌", "周杰伦", "周杰伦|林俊杰", 2, DjSetFallbackKind.Artist)]
    public void ChainedRequests_AreCollectedInTheOrderSaid(
        string text, string? setQuery, string queries, int count, DjSetFallbackKind fallback)
    {
        var command = DjChatIntentRules.TryBuildChainedRequests(text, 5);

        Assert.NotNull(command);
        Assert.Equal(DjPlaybackAction.PlaySet, command!.Action);
        Assert.Equal(setQuery, command.Query);
        Assert.Equal(queries, string.Join("|", command.Queries));
        Assert.Equal(count, command.Count);
        Assert.Equal(fallback, command.FallbackKind);
        // 第一段是成组的时整组沿用它的关键词；是单首时没有整组的回填词，用逐首的名字当组名
        if (setQuery is null)
            Assert.StartsWith(queries[..queries.IndexOf('|')], command.Title);
        else
            Assert.Null(command.Title);

        // 没有大模型时的本地规则与模型漏发指令时的补发，给出的都是这一组
        var local = DjChatIntentRules.BuildLocalPlaybackCommand(text, 5)!;
        Assert.Equal(queries, string.Join("|", local.Queries));
        Assert.Equal(setQuery, local.Query);
        Assert.Equal(count, local.Count);
        Assert.Equal(fallback, local.FallbackKind);
        var patch = DjChatIntentRules.PatchOmittedCommand(text, "好的，这就安排。", null, false);
        Assert.Equal(queries, string.Join("|", patch!.Command.Queries));
        Assert.Equal(setQuery, patch.Command.Query);
        Assert.Equal(fallback, patch.Command.FallbackKind);
    }

    [Theory]
    [InlineData("放一首晴天，再放一首稻香吧", "稻香吧", "晴天、稻香吧")]
    [InlineData("来一首晴天，再来一首我们结婚吧", "我们结婚吧", "晴天、我们结婚吧")]
    [InlineData("来一首晴天，再来一首你好吗", "你好吗", "晴天、你好吗")]
    public void ChainedRequests_KeepsTrailingParticlesAsPartOfTheTitle(
        string text, string secondQuery, string title)
    {
        var command = DjChatIntentRules.TryBuildChainedRequests(text, 5)!;

        // 分不清是语气词还是歌名的一部分（「我们结婚吧」「你好吗」），照留，与单曲点歌一致
        Assert.Equal(new[] { "晴天", secondQuery }, command.Queries);
        Assert.Equal(title, command.Title);
    }

    [Theory]
    [InlineData("放一首晴天，再来一首")]
    [InlineData("放一首晴天，再放一首")]
    [InlineData("放一首晴天，来一首")]
    [InlineData("放一首晴天，再来一首吧")]
    [InlineData("来一首晴天，再来一首好吗")]
    [InlineData("放一首晴天，换一首夜曲")]            // 改口不是加点歌
    [InlineData("放一首晴天，别放夜曲")]
    [InlineData("别放晴天，来一首夜曲")]
    [InlineData("推荐几首周杰伦的歌，听太多了")]
    [InlineData("放一首晴天，来点周杰伦的")]
    [InlineData("放一首晴天，声音小一点")]
    [InlineData("放一首晴天，把音量调到30")]
    [InlineData("音量调到30，放一首晴天")]
    [InlineData("放一首晴天，然后暂停")]
    [InlineData("下一首，放一首夜曲")]
    [InlineData("放一首晴天，要Live版本的")]
    [InlineData("放一首晴天，声音小一点，来一首夜曲")]  // 中间夹着一句别的话，整句不认
    [InlineData("放一首晴天，来一首歌，来一首夜曲")]    // 中间有一段认不出，整句不认
    [InlineData("放一首晴天，谢谢")]                   // 去掉收尾的客套话只剩一段
    [InlineData("放一首晴天")]
    [InlineData("放一首晴天和夜曲")]
    [InlineData("来一首晴天。再来一首夜曲")]
    [InlineData("放一首晴天，来一首夜曲，可以吗？")]
    [InlineData("放一首晴天，再来一首夜曲？")]      // 问号紧跟在点歌后面：与成组点歌一样，带问号的不认
    [InlineData("放一首晴天，来一首稻香，来一首龙卷风，来一首七里香，来一首告白气球，来一首简单爱，来一首彩虹，来一首蒲公英的约定，来一首青花瓷，来一首双截棍，来一首园游会")]
    public void ChainedRequests_TheRestIsNotAnotherRequest_IsNotSplit(string text)
        => Assert.Null(DjChatIntentRules.TryBuildChainedRequests(text, 5));

    [Fact]
    public void ChainedRequests_UpToTheSetSizeLimit()
    {
        const string ten = "放一首晴天，来一首稻香，来一首龙卷风，来一首七里香，来一首告白气球，来一首简单爱，来一首彩虹，来一首蒲公英的约定，来一首青花瓷，来一首双截棍";

        Assert.Equal(10, DjChatIntentRules.TryBuildChainedRequests(ten, 5)!.Count);
    }

    // 指令里的逐首关键词是列表，记录的相等比较比的是引用，逐项比
    private static void AssertCommand(
        DjPlaybackAction action,
        string? query,
        string[] queries,
        int count,
        DjPlaybackCommand? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(action, actual!.Action);
        Assert.Equal(query, actual.Query);
        Assert.Equal(queries, actual.Queries);
        Assert.Equal(count, actual.Count);
    }
}
