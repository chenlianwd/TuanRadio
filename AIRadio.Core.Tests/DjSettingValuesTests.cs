using System.Text.Json;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class DjSettingValuesTests
{
    // ---------- 键名 ----------

    [Theory]
    [InlineData("shuffle", "is_shuffled")]
    [InlineData(" TTS ", "tts_enabled")]
    [InlineData("repeat", "repeat_mode")]
    [InlineData("Volume", "volume")]            // 不是别名：只转小写
    [InlineData("unknown_key", "unknown_key")]
    public void NormalizeKey_FoldsAliasesAndLowercases(string rawKey, string expected)
        => Assert.Equal(expected, DjSettingValues.NormalizeKey(rawKey));

    // ---------- 音源名称 ----------

    // 模型按界面上的叫法写音源：归到音源编号；认不出的原样返回（大小写不动，由调用方不区分大小写去比）
    [Theory]
    [InlineData("网易", "netease")]
    [InlineData("网易云音乐", "netease")]
    [InlineData("NetEase Cloud Music", "netease")]
    [InlineData("酷狗音乐", "kugou")]
    [InlineData(" KUGOU MUSIC ", "kugou")]
    [InlineData("酷我", "kuwo")]
    [InlineData("咪咕音乐", "migu")]
    [InlineData("本地曲库", "local")]
    [InlineData("Local Library", "local")]
    [InlineData("私有曲库", "opensubsonic")]
    [InlineData("open subsonic", "opensubsonic")]
    [InlineData("YouTube Music", "youtube")]
    [InlineData("netease", "netease")]
    [InlineData("Jamendo", "Jamendo")]
    [InlineData("不存在的音源", "不存在的音源")]
    public void NormalizeProviderId_FoldsAliases(string rawId, string expected)
        => Assert.Equal(expected, DjSettingValues.NormalizeProviderId(rawId));

    // ---------- 布尔 ----------

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"on\"", true)]
    [InlineData("\" OFF \"", false)]
    [InlineData("\"开启\"", true)]
    [InlineData("\"关\"", false)]
    [InlineData("\"1\"", true)]
    [InlineData("\"0\"", false)]
    [InlineData("\"yes\"", true)]
    [InlineData("\"no\"", false)]
    [InlineData("\"Enabled\"", true)]
    [InlineData("\"disabled\"", false)]
    public void TryParseBool_AcceptsJsonBooleansAndCommonWords(string json, bool expected)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.True(DjSettingValues.TryParseBool(doc.RootElement, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("1")]               // 裸数字不算布尔
    [InlineData("0")]
    [InlineData("null")]
    [InlineData("\"maybe\"")]
    [InlineData("\"\"")]
    [InlineData("[]")]
    public void TryParseBool_RejectsAnythingElse(string json)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.False(DjSettingValues.TryParseBool(doc.RootElement, out _));
    }

    // ---------- 睡眠定时 ----------

    [Theory]
    [InlineData("false", SleepTimerMode.Disabled, 0)]
    [InlineData("0", SleepTimerMode.Disabled, 0)]
    [InlineData("-5", SleepTimerMode.Disabled, 0)]
    [InlineData("\"off\"", SleepTimerMode.Disabled, 0)]
    [InlineData("\"关闭\"", SleepTimerMode.Disabled, 0)]
    [InlineData("\"cancel\"", SleepTimerMode.Disabled, 0)]
    [InlineData("\"none\"", SleepTimerMode.Disabled, 0)]
    [InlineData("0.4", SleepTimerMode.Disabled, 0)]                // 不足半分钟按 0 算
    [InlineData("\"end_of_track\"", SleepTimerMode.EndOfTrack, 0)]
    [InlineData("\"END_OF_TRACK\"", SleepTimerMode.EndOfTrack, 0)]
    [InlineData("\"track_end\"", SleepTimerMode.EndOfTrack, 0)]
    [InlineData("\"after_track\"", SleepTimerMode.EndOfTrack, 0)]
    [InlineData("\"end-of-track\"", SleepTimerMode.EndOfTrack, 0)]
    [InlineData("\"播完当前\"", SleepTimerMode.EndOfTrack, 0)]
    [InlineData("\"播完这首\"", SleepTimerMode.EndOfTrack, 0)]
    [InlineData("30", SleepTimerMode.Duration, 30)]
    [InlineData("29.6", SleepTimerMode.Duration, 30)]      // 四舍五入到整分钟
    [InlineData("0.6", SleepTimerMode.Duration, 1)]
    [InlineData("999", SleepTimerMode.Duration, 180)]      // 上限三小时
    [InlineData("\"45m\"", SleepTimerMode.Duration, 45)]
    [InlineData("\"45min\"", SleepTimerMode.Duration, 45)]
    [InlineData("\"45分钟\"", SleepTimerMode.Duration, 45)]
    [InlineData("\" 20 M \"", SleepTimerMode.Duration, 20)]
    public void TryParseSleepTimer_ReadsOffEndOfTrackAndMinutes(string json, SleepTimerMode expectedMode, int expectedMinutes)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.True(DjSettingValues.TryParseSleepTimer(doc.RootElement, out var value));
        Assert.Equal(new DjSleepTimerValue(expectedMode, expectedMinutes), value);
    }

    [Theory]
    [InlineData("true")]                    // 只有 false 表示关闭
    [InlineData("null")]
    [InlineData("\"later\"")]
    [InlineData("\"end of track\"")]        // 提示词教的是 end_of_track，带空格的写法不认
    [InlineData("\"m\"")]
    [InlineData("[]")]
    public void TryParseSleepTimer_RejectsAnythingElse(string json)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.False(DjSettingValues.TryParseSleepTimer(doc.RootElement, out var value));
        Assert.Equal(new DjSleepTimerValue(SleepTimerMode.Disabled, 0), value);
    }

    // ---------- 当前值的摘要 ----------

    [Theory]
    [InlineData(SleepTimerMode.Disabled, 0, true, false, 5, "sleep_timer=off, tts_enabled=true, is_shuffled=false, curated_set_size=5")]
    [InlineData(SleepTimerMode.EndOfTrack, 0, false, true, 8, "sleep_timer=end_of_track, tts_enabled=false, is_shuffled=true, curated_set_size=8")]
    [InlineData(SleepTimerMode.Duration, 1750, false, false, 5, "sleep_timer=30m, tts_enabled=false, is_shuffled=false, curated_set_size=5")]
    [InlineData(SleepTimerMode.Duration, 30, false, false, 5, "sleep_timer=1m, tts_enabled=false, is_shuffled=false, curated_set_size=5")]
    [InlineData(SleepTimerMode.Duration, 0, false, false, 5, "sleep_timer=1m, tts_enabled=false, is_shuffled=false, curated_set_size=5")]   // 到期前最后一刻也不写成 0m
    [InlineData(SleepTimerMode.Duration, 15000, false, false, 5, "sleep_timer=180m, tts_enabled=false, is_shuffled=false, curated_set_size=5")]
    public void DescribeCurrentValues_UsesTheWritingTaughtToTheModel(
        SleepTimerMode mode,
        int remainingSeconds,
        bool ttsEnabled,
        bool shuffled,
        int defaultSetCount,
        string expected)
        => Assert.Equal(expected, DjSettingValues.DescribeCurrentValues(
            mode, TimeSpan.FromSeconds(remainingSeconds), ttsEnabled, shuffled, defaultSetCount));

    // ---------- 音量 ----------

    [Theory]
    [InlineData("50", 60, 50)]
    [InlineData("0.4", 60, 40)]
    [InlineData("\"80%\"", 60, 80)]
    [InlineData("\"+15\"", 50, 65)]
    [InlineData("\"-20%\"", 50, 30)]
    [InlineData("\"up\"", 50, 65)]
    [InlineData("\"down\"", 50, 35)]
    [InlineData("\"大一点\"", 50, 65)]
    [InlineData("\"小声点\"", 50, 35)]
    [InlineData("\"mute\"", 50, 0)]
    [InlineData("\"静音\"", 50, 0)]
    [InlineData("\"max\"", 50, 100)]
    [InlineData("120", 50, 100)]
    public void TryParseVolumeTarget_ParsesAbsoluteRelativeAndWords(string json, int currentPct, int expectedPct)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(DjSettingValues.TryParseVolumeTarget(doc.RootElement, currentPct, out var targetPct));
        Assert.Equal(expectedPct, targetPct);
    }

    [Theory]
    [InlineData(7, 15, 47, 50, 8)]   // 小幅调大至少进 1 档
    [InlineData(7, 15, 47, 45, 6)]   // 小幅调小至少退 1 档
    [InlineData(7, 15, 47, 0, 0)]
    [InlineData(7, 15, 47, 100, 15)]
    [InlineData(15, 15, 100, 100, 15)]
    [InlineData(0, 15, 0, 0, 0)]
    public void ComputeTargetStreamIndex_GuaranteesStepProgressOnDiscreteVolumes(
        int currentIndex, int maxIndex, int currentPct, int targetPct, int expectedIndex)
        => Assert.Equal(expectedIndex, DjSettingValues.ComputeTargetStreamIndex(currentIndex, maxIndex, currentPct, targetPct));

    // ---------- 循环模式 ----------

    [Theory]
    [InlineData("\"radio\"", "radio")]
    [InlineData("\"电台模式\"", "radio")]
    [InlineData("\"list\"", "list")]
    [InlineData("\"列表循环\"", "list")]
    [InlineData("\"single\"", "single")]
    [InlineData("\"单曲循环\"", "single")]
    [InlineData("\"none\"", "none")]
    [InlineData("\"顺序播放\"", "none")]
    public void TryParseRepeatMode_AcceptsCanonicalAndAliases(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(DjSettingValues.TryParseRepeatMode(doc.RootElement, out var mode));
        Assert.Equal(expected, mode);
    }

    // ---------- 原话音量意图兜底 ----------

    [Theory]
    [InlineData("把音量调到30%", 60, 30)]
    [InlineData("音量调到 50", 60, 50)]
    [InlineData("音量50%", 60, 50)]
    [InlineData("把音量调到一半", 60, 50)]
    [InlineData("set volume to 30%", 60, 30)]
    [InlineData("把音量调大20%", 60, 80)]
    [InlineData("音量加10%", 60, 70)]
    [InlineData("把音量调小20%", 60, 40)]
    [InlineData("音量减15%", 60, 45)]
    [InlineData("volume -10%", 60, 50)]
    [InlineData("volume up 20%", 60, 80)]
    [InlineData("音量小一点", 60, 45)]
    [InlineData("声音大一点", 60, 75)]
    [InlineData("声音太小了", 60, 75)]
    [InlineData("太吵了", 60, 45)]
    [InlineData("大声点", 60, 75)]
    [InlineData("小声点", 60, 45)]
    [InlineData("静音", 60, 0)]
    [InlineData("音量拉满", 60, 100)]
    // 「特别」里的「别」不是否定词
    [InlineData("声音特别小，音量调大一点", 60, 75)]
    // 「的」后面什么都没有的，是省着说的要求
    [InlineData("声音大一点的", 60, 75)]
    [InlineData("音量大点的", 60, 75)]
    public void TryInferVolumeChange_DetectsClearUserVolumeRequests(string text, int currentPct, int expectedPct)
    {
        Assert.True(DjSettingValues.TryInferVolumeChange(text, currentPct, out var targetPct));
        Assert.Equal(expectedPct, targetPct);
    }

    [Theory]
    [InlineData("这首歌的声音真好听")]
    [InlineData("不要调音量")]
    [InlineData("别静音")]
    [InlineData("放一首周杰伦的歌")]
    [InlineData("放一首《大声说爱我》")]
    [InlineData("播放 Turn Down for What")]
    [InlineData("来首降低压力的轻音乐")]
    [InlineData("现在音量50%刚刚好")]
    [InlineData("现在音量是多少？")]
    // 聊歌里的形容与见闻，不是在提要求
    [InlineData("这首歌声音高一点的部分太好听了")]
    [InlineData("副歌那里声音小一点的处理很温柔")]
    [InlineData("声音低一点的版本更好听")]
    [InlineData("音量怎么突然调大了")]
    // 形容与假设：去掉这些片段以后没有别的要求
    [InlineData("换成声音大一点的版本")]
    [InlineData("推荐声音大一点的歌")]
    [InlineData("音量调大一点的话会失真吗")]
    // 在问现在的状态，不是要调
    [InlineData("音量调大了吗")]
    [InlineData("音量是不是变大了")]
    [InlineData("音量是不是太小了")]
    [InlineData("音量调大了没有")]
    // 光带着问号、没有商量语气的（「音量调到最大？」）：多半是在问，不是在提要求
    [InlineData("音量调到最大？")]
    [InlineData("音量调到最大?")]
    [InlineData("请问音量最大会伤耳朵吗？")]
    [InlineData("音量调到最大？。")]
    [InlineData("音量可能调大了？")]
    [InlineData("我觉得音量拉满太吵了")]
    [InlineData("我觉得音量调到100太吵了")]
    [InlineData("声音小一点？")]
    // 评价现在的音量，不是在提要求
    [InlineData("这个音量刚刚好")]
    [InlineData("音量调得真合适")]
    public void TryInferVolumeChange_IgnoresNonCommandsAndNegations(string text)
        => Assert.False(DjSettingValues.TryInferVolumeChange(text, 50, out _));

    [Theory]
    // 形容、假设之外另有要求，照旧认（65 = 调大、35 = 调小）
    [InlineData("音量调小的话我会听不清，大一点", 65)]
    [InlineData("声音大一点，太小的听不见", 65)]
    // 带着商量口气的问句仍是请求
    [InlineData("音量是不是可以再大一点", 65)]
    [InlineData("声音能大一点吗", 65)]
    [InlineData("能不能把音量调到最大？", 100)]
    [InlineData("可以把音量调小一点吗？", 35)]
    public void TryInferVolumeChange_StillReadsRequestsAroundDescriptionsAndPoliteQuestions(string text, int expectedPct)
    {
        Assert.True(DjSettingValues.TryInferVolumeChange(text, 50, out var targetPct));
        Assert.Equal(expectedPct, targetPct);
    }

    [Theory]
    // 宾语在前、动词在前
    [InlineData("好的，已经帮你把音量调大了～")]
    [InlineData("收到，音量已调到50%。")]
    [InlineData("已经把音量调到一半了")]
    [InlineData("音量已经设到一半了")]
    [InlineData("这就把声音调小一点。")]
    [InlineData("搞定，音量调高了！")]
    [InlineData("马上调小音量")]
    [InlineData("好的，马上调整音量")]
    [InlineData("音量调整好了，好好听吧")]
    [InlineData("为你调低了音量，好好享受吧")]
    [InlineData("已将音量调至30%")]
    [InlineData("音量加好了")]
    // 动词后面直接就是音量：「这就帮你调音量」「音量这就调」「已调音量」
    [InlineData("这就帮你调音量～")]
    [InlineData("收到，正在为您调音量，请稍等。")]
    [InlineData("音量这就调，稍等。")]
    [InlineData("已调音量")]
    [InlineData("好嘞，音量这就给你调")]
    // 整个分句就是在说这件事
    [InlineData("调好了！")]
    [InlineData("搞定！")]
    [InlineData("设置好了")]
    [InlineData("已经设好了")]
    [InlineData("改好了")]
    [InlineData("好的，稍等，马上调")]
    [InlineData("调整完毕，音量现在是30%")]
    // 顺着听众的要求说一遍
    [InlineData("好的，调大一点，享受音乐吧")]
    [InlineData("这就调小些")]
    [InlineData("调低了哦")]
    [InlineData("开大了一点")]
    [InlineData("声音小下去了，好好听吧")]
    // 收尾带语气词
    [InlineData("调好了呢")]
    [InlineData("调好啦～")]
    [InlineData("调大了一点哦")]
    [InlineData("调好了哈")]
    // 「音量」或「声音」后面不紧跟动词、中间隔了几个字
    [InlineData("音量上去了")]
    [InlineData("声音已经推上去了")]
    [InlineData("好嘞，声音给你压低了")]
    [InlineData("已经帮你调到合适的音量了")]
    [InlineData("音量有点低了，已经调高")]
    [InlineData("声音有点大了，我给你调小了")]
    [InlineData("刚才音量太大了，我调小了")]
    // 到头了、按格数说
    [InlineData("音量调到最大了")]
    [InlineData("调到最大了")]
    [InlineData("音量拉满了")]
    [InlineData("调大了一格")]
    [InlineData("大了一格")]
    [InlineData("已经小了一格")]
    [InlineData("好的，声音给你调大了一格")]
    // 带着数值
    [InlineData("给你加到70%了")]
    [InlineData("已调至70%")]
    [InlineData("马上调到60%")]
    [InlineData("这就给你调到60%")]
    [InlineData("调到百分之七十了")]
    [InlineData("加到六成了")]
    [InlineData("已设为60%")]
    [InlineData("调整到了60%")]
    [InlineData("加了10%")]
    // 只有主语和动词、或者干脆只有动词
    [InlineData("我去调")]
    [InlineData("我来调")]
    [InlineData("调了")]
    [InlineData("已调")]
    [InlineData("已设置")]
    [InlineData("设置完成")]
    // 声称之后另起一句追问：问句不算，前面的声称照算
    [InlineData("好的，音量已经调大了。还要再来点别的吗？")]
    [InlineData("音量调好了，还想听什么？")]
    [InlineData("已经帮你调大音量啦，还需要什么吗?")]
    [InlineData("我把音量调大了。现在听起来怎么样？")]
    // 英文
    [InlineData("Audio volume increased.")]
    [InlineData("Sure, I've turned the volume up a bit.")]
    [InlineData("I've turned it up for you.")]
    [InlineData("I've lowered the volume for you.")]
    [InlineData("Done, volume set to 50%.")]
    [InlineData("Volume turned up.")]
    [InlineData("Let me turn it up.")]
    [InlineData("I'll turn the volume up a bit.")]
    [InlineData("I'm turning it up now.")]
    [InlineData("Turned it up.")]
    [InlineData("Louder now.")]
    [InlineData("It's louder now. Is that better?")]
    public void ReplyClaimsVolumeChange_RecognizesSpokenClaims(string reply)
        => Assert.True(DjSettingValues.ReplyClaimsVolumeChange(reply));

    [Theory]
    [InlineData("是呀，这段副歌的音量起伏处理得很棒")]
    [InlineData("这首歌的声音确实不小，不过很有气氛")]
    [InlineData("这首歌的声音已经很完美了")]
    [InlineData("好的，想听大点声的话按手机音量键就好")]
    [InlineData("想调音量的话按手机音量键就好")]
    [InlineData("你可以用手机侧面的音量键来调音量")]
    [InlineData("制作人把人声调高了，所以副歌特别抓耳")]
    [InlineData("人声调高了一点，副歌特别抓耳")]
    [InlineData("声音大一点的鼓点在副歌")]
    [InlineData("那首歌唱到副歌时音量突然变大了")]
    [InlineData("The drums get louder in the chorus.")]
    [InlineData("They turned the volume up on the drums in this mix.")]
    // 在问听众，不算声称
    [InlineData("音量调小一点是不是更合适？")]
    [InlineData("需要我把音量调低一些吗？")]
    [InlineData("你是要我把音量调大吗？")]
    [InlineData("我把声音调大了？你确定吗")]
    [InlineData("音量调到多少合适")]
    [InlineData("要不要我调大声一点")]
    [InlineData("你要是觉得还小，我可以再调大一点")]
    [InlineData("音量小了的话告诉我")]
    // 没有问号也是在问
    [InlineData("调大了嘛")]
    [InlineData("调好了么")]
    // 让听众自己去调、或者只是建议
    [InlineData("你可以把音量调大一点")]
    [InlineData("手机侧面的音量键就能调大")]
    [InlineData("建议调到60%")]
    [InlineData("建议你把音量加到60%")]
    [InlineData("你把音量调到60%")]
    [InlineData("将音量调到60%")]
    [InlineData("音量调到60%就更好了")]
    [InlineData("这个我没法帮你调")]
    [InlineData("我不能调音量，你可以按手机音量键")]
    // 顺着附和、或者只是说调大了会怎样
    [InlineData("好的，调大一点更带感")]
    [InlineData("好的，调大一点吧")]
    [InlineData("调大了会失真")]
    // 只是报了现在的数，不是说调过了（跟听众要的数对得上时另有安排，见兜底的用例）
    [InlineData("音量是60%")]
    [InlineData("现在的音量是50%")]
    // 英文：提议、带条件、嘱咐别人
    [InlineData("I can turn it up.")]
    [InlineData("I can turn it up if you like.")]
    [InlineData("I'll turn it up a bit more if you want.")]
    [InlineData("I'd turn it up for the next one.")]
    [InlineData("Volume's at 30% now, just say if you need more.")]
    [InlineData("Turn the volume up for the next track, it's a quiet recording.")]
    // 嘴上答应了别的设置
    [InlineData("好的，这就为你换一首。")]
    [InlineData("好的，已经帮你切换到单曲循环。")]
    [InlineData("好的，已经设成单曲循环了")]
    [InlineData("")]
    [InlineData(null)]
    public void ReplyClaimsVolumeChange_IgnoresChatterAndQuestions(string? reply)
        => Assert.False(DjSettingValues.ReplyClaimsVolumeChange(reply));

    [Fact]
    public void ShouldInferVolumeFallback_RequiresBothSpokenClaimAndClearRequest()
    {
        const string chatter = "这首歌声音高一点的部分太好听了";
        const string request = "声音大一点";

        // DJ 只是顺着聊这首歌：听众话里的「声音高一点」不是指令
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("是呀，这段副歌的层次感很棒", chatter, 60, out _));
        // DJ 没提调音量，哪怕听众像是在提要求也不替它做
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("好的，想听大点声的话按手机音量键就好", request, 60, out _));
        // DJ 口头答应了，但听众只是在聊歌：同样不做
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("好的，已经帮你把音量调大了", chatter, 60, out _));
        // DJ 口头答应了、却漏发控制块：按听众原话补执行，幅度跟着当前音量走
        Assert.True(DjSettingValues.ShouldInferVolumeFallback("好的，已经帮你把音量调大了", request, 30, out var target));
        Assert.Equal(45, target);
        // 听众只是在问「调大了吗」，DJ 答一声「调大了」也不替它再调一次
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("调大了！", "音量调大了吗", 30, out _));
    }

    [Fact]
    public void ShouldInferVolumeFallback_ReportedNumberCountsOnlyWhenItIsWhatTheListenerAskedFor()
    {
        const string toSixty = "音量调到60%";
        const string louder = "声音大一点";

        // DJ 只是报了个数，听众要的正是这个数：它以为自己已经设好了，补执行
        Assert.True(DjSettingValues.ShouldInferVolumeFallback("音量是60%", toSixty, 30, out var target));
        Assert.Equal(60, target);
        Assert.True(DjSettingValues.ShouldInferVolumeFallback("现在的音量是60%", toSixty, 30, out target));
        Assert.Equal(60, target);
        Assert.True(DjSettingValues.ShouldInferVolumeFallback("Volume is now 60%.", toSixty, 30, out _));
        // 听众要的是「大一点」，报数就不是声称调过
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("音量是50%", louder, 60, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("Volume is now 50%.", louder, 30, out _));
        // 数对不上
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("音量是65%", toSixty, 30, out _));
        // 在问听众「要不要调到60%」不算；问的是别的、报数在问句里，同样不算
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("要不要调到60%？", toSixty, 30, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("音量是60%吗？听起来刚好", toSixty, 30, out _));
    }

    // 带着问号的话 DJ 顺着答应「拉满了」也不补执行（真机上音量 3% 时说「音量调到最大？」被调到了最大）；
    // 带着商量口气的仍是请求，DJ 答应了照旧补
    [Fact]
    public void ShouldInferVolumeFallback_LeavesTheVolumeAloneWhenTheListenerIsAsking()
    {
        const string claim = "好的，音量拉满了。";

        Assert.False(DjSettingValues.ShouldInferVolumeFallback(claim, "音量调到最大？", 3, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback("这个音量挺合适的", "音量调得真合适", 30, out _));
        Assert.True(DjSettingValues.ShouldInferVolumeFallback(
            "好的，已经帮你把音量调大了", "能不能把音量调大一点？", 30, out var target));
        Assert.Equal(45, target);
    }

    // 在点歌的句子里、或者只是在假设，都不改音量：「我想听周杰伦的歌，声音大一点」要的是歌，
    // DJ 嘴上答应调了也不补（与本地口令同一个口径）
    [Fact]
    public void ShouldInferVolumeFallback_LeavesTheVolumeAloneWhenTheListenerIsAskingForSongs()
    {
        const string claim = "好的，我已经将音量调高了一些。现在您可以更清楚地听到周杰伦的歌曲了。";

        Assert.False(DjSettingValues.ShouldInferVolumeFallback(claim, "我想听周杰伦的歌，声音大一点", 30, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback(claim, "我想听周杰伦的歌,声音大一点", 30, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback(claim, "来几首轻音乐，音量调到30", 30, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback(claim, "放一首《大声说爱我》，声音大一点", 30, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback(claim, "如果太吵了就把音量调小", 30, out _));
        Assert.False(DjSettingValues.ShouldInferVolumeFallback(claim, "音量调小一点的话我会听不清", 30, out _));
        // 不是点歌的同一句：DJ 答应了就照旧补
        Assert.True(DjSettingValues.ShouldInferVolumeFallback(claim, "声音大一点", 30, out var target));
        Assert.Equal(45, target);
    }
}
