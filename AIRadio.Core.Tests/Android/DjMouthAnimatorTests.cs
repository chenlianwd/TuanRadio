using AIRadio.Android.UI;

namespace AIRadio.Core.Tests.Android;

// 主播头像的口型包络：手机上拿不到语音的音量，口型按「正在说话」用程序化的包络开合
public sealed class DjMouthAnimatorTests
{
    // 测试里自己定的档位门槛，只用来观察包络到了哪一档。真实的门槛在头像控件里，那是个界面类，这里编不进来
    private static int Quantize(float envelope, int _) => envelope >= 0.6f ? 3 : envelope >= 0.3f ? 2 : envelope >= 0.05f ? 1 : 0;

    private static List<int> Run(int seed, int frames)
    {
        var animator = new DjMouthAnimator(Quantize, seed);
        var levels = new List<int>(frames);
        for (var frame = 0; frame < frames; frame++)
            levels.Add(animator.Tick(true));
        return levels;
    }

    // 从第一次张开算起，连续的闭嘴帧算一段
    private static int CountClosedRuns(IReadOnlyList<int> levels)
    {
        var runs = 0;
        var opened = false;
        var inRun = false;
        foreach (var level in levels)
        {
            if (level != 0)
            {
                opened = true;
                inRun = false;
            }
            else if (opened && !inRun)
            {
                runs++;
                inRun = true;
            }
        }

        return runs;
    }

    [Fact]
    public void NotSpeaking_StaysClosed()
    {
        var animator = new DjMouthAnimator(Quantize, 7);

        var levels = Enumerable.Range(0, 300).Select(_ => animator.Tick(false)).ToList();

        Assert.All(levels, level => Assert.Equal(0, level));
        Assert.Equal(0f, animator.Envelope);
    }

    // 说话时嘴要张到最大档，也要在停顿里合上；开口从小档起，不直接跳到最大
    [Fact]
    public void Speaking_OpensWideAndClosesForPauses()
    {
        var levels = Run(1, 900);

        Assert.Equal(new[] { 0, 1, 2, 3 }, levels.Distinct().OrderBy(level => level).ToArray());
        Assert.InRange(levels[0], 0, 1);
        // 每三到七个音节停一次，每个音节六到九帧：900 帧里至少停 12 次
        var closedRuns = CountClosedRuns(levels);
        Assert.True(closedRuns >= 12, $"closed runs: {closedRuns}");
    }

    // 包络始终在 0 到 1 之间
    [Fact]
    public void Speaking_EnvelopeStaysWithinUnitRange()
    {
        var animator = new DjMouthAnimator((_, _) => 0, 1);
        var envelopes = new List<float>();

        for (var frame = 0; frame < 900; frame++)
        {
            animator.Tick(true);
            envelopes.Add(animator.Envelope);
        }

        Assert.InRange(envelopes.Min(), 0f, 1f);
        Assert.InRange(envelopes.Max(), 0.6f, 1f);
    }

    // 说完之后几帧内收回到闭嘴，一路往下不反弹
    [Fact]
    public void SpeakingEnds_ClosesWithinAFewFrames()
    {
        var animator = new DjMouthAnimator(Quantize, 3);
        for (var frame = 0; frame < 600 && animator.Level != 3; frame++)
            animator.Tick(true);
        Assert.Equal(3, animator.Level);

        var closing = new List<int>();
        while (animator.Level != 0 && closing.Count < 30)
            closing.Add(animator.Tick(false));

        Assert.InRange(closing.Count, 1, 10);
        Assert.True(closing.SequenceEqual(closing.OrderBy(level => -level)), string.Join(",", closing));
        Assert.Equal(0, animator.Tick(false));
    }

    [Fact]
    public void SameSeed_SameSequence()
    {
        Assert.Equal(Run(11, 400), Run(11, 400));
        Assert.NotEqual(Run(11, 400), Run(12, 400));
    }

    // 档位由传入的量化函数给出：它拿到的「上一帧档位」就是上一帧的结果，包络是平滑后的值
    [Fact]
    public void Level_ComesFromQuantizer()
    {
        var seen = new List<(float Envelope, int Previous)>();
        var animator = new DjMouthAnimator((envelope, previous) =>
        {
            seen.Add((envelope, previous));
            return previous == 0 ? 2 : 0;
        }, 5);

        var levels = new[]
        {
            animator.Tick(false),
            animator.Tick(true),
            animator.Tick(true),
            animator.Tick(false)
        };

        // 量化函数拿到的上一帧档位，就是它上一帧给出的结果
        Assert.Equal(new[] { 0, 2, 0, 2 }, seen.Select(item => item.Previous));
        Assert.Equal(new[] { 2, 0, 2, 0 }, levels);
        Assert.Equal(levels[3], animator.Level);
        // 包络：没说话时是 0，开口后抬起来，停下后落回去
        Assert.Equal(0f, seen[0].Envelope);
        Assert.True(seen[1].Envelope > 0f);
        Assert.True(seen[3].Envelope < seen[2].Envelope);
    }
}
