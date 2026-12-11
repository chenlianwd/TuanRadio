using AIRadio.NativeProviders.Common;

namespace AIRadio.NativeProviders.Tests;

public sealed class StreamTransportPolicyTests
{
    [Theory]
    [InlineData("http://m701.music.126.net/2026/track.mp3", "https://m701.music.126.net/2026/track.mp3")]
    [InlineData("http://webfs.tx.kugou.com/2026/song.mp3", "https://webfs.tx.kugou.com/2026/song.mp3")]
    [InlineData("http://stream.srg-ssr.ch/srgssr/rsj/mp3/128", "https://stream.srg-ssr.ch/srgssr/rsj/mp3/128")]
    public void KnownHttpsCapableCdns_AreUpgradedToHttps_PreservingHeaders(string raw, string expected)
    {
        var policy = new StreamTransportPolicy();
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = "TuanRadio-Test",
            ["Referer"] = "https://music.163.com/",
            ["Cookie"] = "MUSIC_U=SYNTH",
        };

        var decision = policy.Evaluate(new Uri(raw), headers);

        Assert.True(decision.IsAllowed);
        Assert.Equal(StreamTransportDecisionKind.UpgradedToHttps, decision.Kind);
        Assert.Equal(expected, decision.EffectiveUri!.AbsoluteUri);
        Assert.Equal("MUSIC_U=SYNTH", decision.EffectiveHeaders["Cookie"]);
        Assert.Equal("https://music.163.com/", decision.EffectiveHeaders["Referer"]);
    }

    [Fact]
    public void WhitelistedCleartextStreamHost_StripsAllSensitiveHeaders()
    {
        var policy = new StreamTransportPolicy(cleartextStreamWhitelist: ["legacy-cdn.example.invalid"]);
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer SYNTHETIC_TOKEN",
            ["Cookie"] = "token=SYNTHETIC",
            ["Referer"] = "https://www.kuwo.cn/",
            ["User-Agent"] = "Mozilla/5.0",
            ["Range"] = "bytes=0-1023",
        };

        var decision = policy.Evaluate(new Uri("http://legacy-cdn.example.invalid/audio.mp3"), headers);

        Assert.True(decision.IsAllowed);
        Assert.Equal(StreamTransportDecisionKind.AllowedWhitelistedCleartext, decision.Kind);
        Assert.Equal("http://legacy-cdn.example.invalid/audio.mp3", decision.EffectiveUri!.AbsoluteUri);
        Assert.False(StreamTransportPolicy.ContainsSensitiveHeaders(decision.EffectiveHeaders));
        Assert.DoesNotContain("Authorization", decision.EffectiveHeaders.Keys);
        Assert.DoesNotContain("Cookie", decision.EffectiveHeaders.Keys);
        Assert.DoesNotContain("Referer", decision.EffectiveHeaders.Keys);
        Assert.DoesNotContain("User-Agent", decision.EffectiveHeaders.Keys);
        Assert.Equal("bytes=0-1023", decision.EffectiveHeaders["Range"]);
    }

    [Fact]
    public void NonWhitelistedCleartextHost_IsRejectedWithNoHeaders()
    {
        var policy = new StreamTransportPolicy();
        var headers = new Dictionary<string, string> { ["Cookie"] = "MUSIC_U=SYNTH" };

        var decision = policy.Evaluate(new Uri("http://192.168.1.10:4533/rest/stream"), headers);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StreamTransportDecisionKind.RejectedCleartext, decision.Kind);
        Assert.Null(decision.EffectiveUri);
        Assert.Empty(decision.EffectiveHeaders);
    }

    [Fact]
    public void CustomPortHttpOnUpgradeHost_IsNotBlindlyUpgradedTo443()
    {
        var policy = new StreamTransportPolicy();
        // Must use a host in the HTTPS upgrade list so the test actually exercises the IsDefaultPort guard.
        var decision = policy.Evaluate(new Uri("http://m701.music.126.net:8080/track.mp3"));

        Assert.False(decision.IsAllowed);
        Assert.Equal(StreamTransportDecisionKind.RejectedCleartext, decision.Kind);
    }

    [Fact]
    public void MultiLevelSubdomain_DoesNotMatchSingleLabelWildcardUpgrade()
    {
        var policy = new StreamTransportPolicy();
        var decision = policy.Evaluate(new Uri("http://deep.m701.music.126.net/track.mp3"));

        Assert.False(decision.IsAllowed);
        Assert.Equal(StreamTransportDecisionKind.RejectedCleartext, decision.Kind);
    }

    [Fact]
    public void UriWithEmbeddedUserInfo_IsRejected()
    {
        var policy = new StreamTransportPolicy();
        var decision = policy.Evaluate(new Uri("https://user:pass@m701.music.126.net/track.mp3"));

        Assert.False(decision.IsAllowed);
        Assert.Equal(StreamTransportDecisionKind.RejectedInvalidUri, decision.Kind);
    }
}
