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
    public void TryInferVolumeChange_IgnoresNonCommandsAndNegations(string text)
        => Assert.False(DjSettingValues.TryInferVolumeChange(text, 50, out _));
}
