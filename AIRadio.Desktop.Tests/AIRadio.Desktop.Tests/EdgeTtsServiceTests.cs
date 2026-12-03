using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class EdgeTtsServiceTests
{
    // 向量锚定 edge-tts（GPL-3.0）drm.py generate_sec_ms_gec_v2 的实际输出（2026-10-16 核对，
    // 该算法实现已用上游 Python 本体实机握手 101 通过）。v2 令牌 = "CS64(16hex)-SHA256变体(64hex)"。
    [Theory]
    [InlineData(1792200000, "3FEE85BA91F5659F-208F9842BF097D2CEB54190A308C5B353EA9A86DCF57BA52447E4B5676147133")]
    [InlineData(1792200299, "3FEE85BA91F5659F-208F9842BF097D2CEB54190A308C5B353EA9A86DCF57BA52447E4B5676147133")]
    [InlineData(1792200300, "39AD7E8E666B3188-618521B694AE3D094DB78E4E98F3A03527CD371DB21B039DF1DC5EE592782A9C")]
    [InlineData(1600000000, "1F5E89103EC98A08-E69D008C1241797258F0EE06F56044C11FAEC4B60F95C6AB0DB3C5E79BE2F010")]
    public void GenerateSecMsGec_MatchesV2ReferenceVectors(long unixSeconds, string expected)
    {
        var token = EdgeTtsService.GenerateSecMsGec(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));

        Assert.Equal(expected, token);
    }

    [Fact]
    public void GenerateSecMsGec_IsStableWithinFiveMinuteWindow()
    {
        var time = DateTimeOffset.FromUnixTimeSeconds(1792200000);

        var first = EdgeTtsService.GenerateSecMsGec(time);
        var sameWindow = EdgeTtsService.GenerateSecMsGec(time.AddSeconds(299));
        var nextWindow = EdgeTtsService.GenerateSecMsGec(time.AddSeconds(300));

        Assert.Equal(16 + 1 + 64, first.Length);
        Assert.Equal(first, sameWindow);
        Assert.NotEqual(first, nextWindow);
    }

    [Theory]
    [InlineData("female-shaonv", "zh-CN-XiaoxiaoNeural")]
    [InlineData("female-yujie", "zh-CN-XiaoxiaoNeural")]
    [InlineData("female-chengshu", "zh-CN-XiaoyiNeural")]
    [InlineData("male-qn-qingse", "zh-CN-YunxiNeural")]
    [InlineData("male-qn-jingying", "zh-CN-YunyangNeural")]
    [InlineData("male-qn-badao", "zh-CN-YunjianNeural")]
    [InlineData("zh-CN-XiaoyiNeural", "zh-CN-XiaoyiNeural")]
    [InlineData("", "zh-CN-XiaoxiaoNeural")]
    public void ResolveVoice_MapsLegacyIds(string voiceId, string expected)
    {
        Assert.Equal(expected, EdgeTtsService.ResolveVoice(voiceId));
    }

    [Fact]
    public void BuildSsml_UsesSupportedProsodyAndEscapesText()
    {
        var ssml = EdgeTtsService.BuildSsml("A&B<测试>", "zh-CN-XiaoxiaoNeural");

        Assert.Contains("<prosody", ssml);
        Assert.DoesNotContain("mstts:express-as", ssml);
        Assert.Contains("A&amp;B&lt;测试&gt;", ssml);
    }

    [Theory]
    [InlineData("happy", "pitch='+2Hz'", "rate='+8%'", "volume='+0%'")]
    [InlineData("sad", "pitch='-2Hz'", "rate='-8%'", "volume='-5%'")]
    [InlineData("unknown", "pitch='+0Hz'", "rate='+0%'", "volume='+0%'")]
    public void BuildSsml_MapsEmotionToSupportedProsody(
        string emotion,
        string expectedPitch,
        string expectedRate,
        string expectedVolume)
    {
        var ssml = EdgeTtsService.BuildSsml("测试", "zh-CN-XiaoxiaoNeural", emotion);

        Assert.Contains(expectedPitch, ssml);
        Assert.Contains(expectedRate, ssml);
        Assert.Contains(expectedVolume, ssml);
    }

    [Fact]
    public void BuildSsml_VoiceBaselineStacksOnEmotion()
    {
        var ssml = EdgeTtsService.BuildSsml("测试", "zh-CN-XiaoyiNeural", "happy", "female-chengshu");

        // 基线（-3Hz/-5%）与情绪（+2Hz/+8%）数值叠加
        Assert.Contains("pitch='-1Hz'", ssml);
        Assert.Contains("rate='+3%'", ssml);
    }

    [Fact]
    public void BuildSsml_NoBaselineForNonProfiledVoices()
    {
        var ssml = EdgeTtsService.BuildSsml("测试", "zh-CN-XiaoxiaoNeural", null, "female-shaonv");

        Assert.Contains("pitch='+0Hz'", ssml);
        Assert.Contains("rate='+0%'", ssml);
    }

    [Fact]
    public void BuildSsml_YujieBaselineStacksOnEmotion()
    {
        // 「知性女声」与「少女音」共用晓晓：基线（-3Hz/-8%）整体压低放缓拉开听感，
        // 与情绪（+2Hz/+8%）数值叠加；去掉基线映射即与原生晓晓同声即红
        var ssml = EdgeTtsService.BuildSsml("测试", "zh-CN-XiaoxiaoNeural", "happy", "female-yujie");

        Assert.Contains("pitch='-1Hz'", ssml);
        Assert.Contains("rate='+0%'", ssml);
    }

    [Fact]
    public void BuildSsml_UserPitchAndRate_StacksWithBaselineEmotionAndSleep()
    {
        // 基线（-3Hz, -8%）+ 情绪 happy（+2Hz, +8%）+ 用户微调（+5Hz, +10%）+ 伴眠（-1Hz, -6%）
        // = (+3Hz, +4%)
        var ssml = EdgeTtsService.BuildSsml(
            "测试",
            "zh-CN-XiaoxiaoNeural",
            emotion: "happy",
            sourceVoiceId: "female-yujie",
            isSleepMode: true,
            userPitchHz: 5,
            userRatePct: 10);

        Assert.Contains("pitch='+3Hz'", ssml);
        Assert.Contains("rate='+4%'", ssml);
    }

    [Theory]
    [InlineData("zh-CN-YunxiaNeural", "zh-CN-YunxiaNeural", "zh-CN")]
    [InlineData("zh-CN-liaoning-XiaobeiNeural", "zh-CN-liaoning-XiaobeiNeural", "zh-CN")]
    [InlineData("zh-CN-shaanxi-XiaoniNeural", "zh-CN-shaanxi-XiaoniNeural", "zh-CN")]
    [InlineData("zh-TW-HsiaoChenNeural", "zh-TW-HsiaoChenNeural", "zh-TW")]
    [InlineData("zh-HK-HiuGaaiNeural", "zh-HK-HiuGaaiNeural", "zh-HK")]
    [InlineData("en-US-AriaNeural", "en-US-AriaNeural", "en-US")]
    [InlineData("ja-JP-NanamiNeural", "ja-JP-NanamiNeural", "ja-JP")]
    public void ResolveVoiceAndLocale_SupportsExpandedEdgeFreeVoices(
        string voiceId,
        string expectedVoice,
        string expectedLocale)
    {
        Assert.Equal(expectedVoice, EdgeTtsService.ResolveVoice(voiceId));
        Assert.Equal(expectedLocale, EdgeTtsService.ResolveLocale(expectedVoice));
    }

    [Fact]
    public void CharacterDefaults_DistinctVoiceOrBaselinePerHost()
    {
        // 免费池女声仅两条：晓晓被「少女音」与「知性女声」共用、晓伊归「成熟女声」，
        // 共用对靠基线韵律区分；断言每位主播默认的（声线, 基线）组合互不相同，
        // 换主播听不出换人的缺陷（如曾经的 Lumen/Noir 同为晓晓）即失败
        var combos = CharacterProfile.Presets
            .Select(p => (Voice: EdgeTtsService.ResolveVoice(p.VoiceId),
                Baseline: EdgeTtsService.ResolveVoiceBaseline(p.VoiceId)))
            .ToArray();

        Assert.All(combos, c => Assert.False(string.IsNullOrEmpty(c.Voice)));
        Assert.Equal(combos.Length, combos.Distinct().Count());
    }

    [Fact]
    public void BuildConfigMessage_UsesCurrentSynthesisEnvelope()
    {
        var message = EdgeTtsService.BuildConfigMessage();

        Assert.Contains("Path:speech.config", message);
        Assert.Contains("\"context\":{\"synthesis\":{\"audio\"", message);
        Assert.Contains("audio-24khz-48kbitrate-mono-mp3", message);
    }

    [Fact]
    public async Task Dispose_CancelsConcurrentVoiceLoadsWithoutOverReleasingGate()
    {
        var requestStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new BlockingHandler(requestStarted));
        using var service = new EdgeTtsService(client);

        var first = service.GetVoicesAsync();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = service.GetVoicesAsync();

        service.Dispose();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.All(results, Assert.Empty);
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> _requestStarted;

        public BlockingHandler(TaskCompletionSource<bool> requestStarted)
        {
            _requestStarted = requestStarted;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            _requestStarted.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
