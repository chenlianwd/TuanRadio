using System.Runtime.CompilerServices;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>给更新调度用的虚拟时间：等待不会自己结束，由测试叫醒并拨动时钟。</summary>
internal sealed class UpdateVirtualTime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private readonly BlockingCollection<Action> _wakeups = new();
    private readonly BlockingCollection<string> _events = new();

    public DateTimeOffset Now { get; private set; } = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

    public Func<DateTimeOffset> UtcNow => () => Now;

    public Func<TimeSpan, CancellationToken, Task> Delay => DelayCore;

    public Task DelayCore(TimeSpan delay, CancellationToken token)
    {
        // 令牌已经取消就立即取消，不算一段等待（与真实的 Task.Delay 一致）
        if (token.IsCancellationRequested)
            return Task.FromCanceled(token);

        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => waiter.TrySetCanceled(token));
        Record($"delay:{(long)delay.TotalMilliseconds}");
        _wakeups.Add(() => waiter.TrySetResult());
        return waiter.Task;
    }

    public void Record(string kind) => _events.Add(kind);

    /// <summary>等调度发出下一件事：一段等待，或被测代码记下的一步。等不到就报失败，不吊死整轮测试。</summary>
    public string NextEvent()
        => Interlocked.Exchange(ref _pushedBack, null)
           ?? (_events.TryTake(out var next, WaitLimit)
               ? next!
               : throw new TimeoutException("调度在 10 秒内没有发出下一件事"));

    public bool TryNextEvent(TimeSpan within, out string? next)
    {
        var pushedBack = Interlocked.Exchange(ref _pushedBack, null);
        if (pushedBack != null)
        {
            next = pushedBack;
            return true;
        }
        return _events.TryTake(out next, within);
    }

    private string? _pushedBack;

    /// <summary>
    /// 把队列里排在前面的「等待」事件丢掉，停在下一件别的事情上（比如一次检查）。
    /// 只在调度醒来后一定会走到那件事的时候用：最后一段等待还挂着的时候不能调它。
    /// </summary>
    public void SkipDelays()
    {
        string? next = null;
        while (TryNextEvent(TimeSpan.FromMilliseconds(500), out next) && next!.StartsWith("delay:", StringComparison.Ordinal))
        {
        }

        // 取出来的那一件不是等待：放回队首
        _pushedBack = next;
    }

    /// <summary>
    /// 让当前这段等待结束，时钟往前走 elapsed。走多久由调用方定：可以正好是要求的那一段，
    /// 也可以更长（系统睡眠后计时器迟到的那种情况）。
    /// </summary>
    public void Wake(TimeSpan elapsed)
    {
        Now += elapsed;
        if (!_wakeups.TryTake(out var wake, WaitLimit))
            throw new TimeoutException("调度在 10 秒内没有进入等待，没有可叫醒的那一段");
        wake();
    }

    /// <summary>把钟面上 total 这么长的等待走完。调度把长等待切成至多 5 分钟一段，这里一段段叫醒。</summary>
    public void WakeFor(TimeSpan total)
    {
        var target = Now + total;
        while (Now < target)
        {
            var left = target - Now;
            Wake(left > UpdateAutoCheckScheduler.MaxWaitSegment ? UpdateAutoCheckScheduler.MaxWaitSegment : left);
        }
    }

    /// <summary>把时钟直接拨到某一刻（不等调度发出等待）。</summary>
    public void AdvanceTo(DateTimeOffset now) => Now = now;
}

// 调度循环本身：首次 30 秒、满 24 小时再查、失败或跳过 1 小时后再看、唤醒后按墙钟补查一次、
// 关掉即取消等待、重新开启按到期时间安排。
public sealed class UpdateAutoCheckSchedulerTests
{
    private static TimeSpan Milliseconds(long ms) => TimeSpan.FromMilliseconds(ms);
    private static TimeSpan Soon => TimeSpan.FromMilliseconds(500);

    private sealed class Rig
    {
        public UpdateVirtualTime Time { get; } = new();
        public DateTimeOffset? LastSuccess { get; set; }
        public int Checks { get; set; }

        public Func<CancellationToken, Task<AutoCheckOutcome>> Succeed => _ =>
        {
            Checks++;
            LastSuccess = Time.Now;
            Time.Record("check");
            return Task.FromResult(AutoCheckOutcome.Succeeded);
        };

        public Func<CancellationToken, Task<AutoCheckOutcome>> Fail => _ =>
        {
            Checks++;
            Time.Record("check");
            return Task.FromResult(AutoCheckOutcome.Failed);
        };

        public UpdateAutoCheckScheduler Create(Func<CancellationToken, Task<AutoCheckOutcome>> check, Action<Exception>? onError = null)
            => new(Time.UtcNow, Time.Delay, check, () => LastSuccess, onError ?? (_ => { }));
    }

    [Fact]
    public void FirstCheck_WaitsThirtySeconds_ThenChecksOnce_AndWaitsADayAfterSuccess()
    {
        var rig = new Rig();
        var scheduler = rig.Create(rig.Succeed);
        scheduler.Start();

        // 没到 30 秒：只是在等，没查过
        Assert.Equal("delay:30000", rig.Time.NextEvent());
        Assert.Equal(0, rig.Checks);

        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.Equal(rig.Time.Now, rig.LastSuccess);

        // 成功之后下一段等待是 24 小时中的一截（单次等待有上限），不会马上再查
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        Assert.False(rig.Time.TryNextEvent(Soon, out _));
        Assert.Equal(1, rig.Checks);
        scheduler.Stop();
    }

    [Fact]
    public void TimeUntilDue_FollowsLastSuccessfulCheck()
    {
        var rig = new Rig();
        var now = rig.Time.Now;
        var scheduler = rig.Create(rig.Succeed);

        rig.LastSuccess = now - TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromSeconds(1), scheduler.TimeUntilDue(now));
        // 满 24 小时就是到期
        rig.LastSuccess = now - TimeSpan.FromHours(24);
        Assert.Equal(TimeSpan.Zero, scheduler.TimeUntilDue(now));
        rig.LastSuccess = now - TimeSpan.FromHours(25);
        Assert.Equal(TimeSpan.Zero, scheduler.TimeUntilDue(now));

        // 从没成功过、时间来自未来、早得不合理：都当作没检查过
        rig.LastSuccess = null;
        Assert.Equal(TimeSpan.Zero, scheduler.TimeUntilDue(now));
        rig.LastSuccess = now + TimeSpan.FromHours(1);
        Assert.Equal(TimeSpan.Zero, scheduler.TimeUntilDue(now));
        rig.LastSuccess = new DateTimeOffset(2019, 12, 31, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, scheduler.TimeUntilDue(now));

        // 时钟只快几分钟以内不算异常：照常从那一刻起满 24 小时
        rig.LastSuccess = now + TimeSpan.FromMinutes(2);
        Assert.Equal(UpdateAutoCheckScheduler.Interval + TimeSpan.FromMinutes(2), scheduler.TimeUntilDue(now));
    }

    [Fact]
    public void AfterSuccess_ChecksAgainExactlyWhenTwentyFourHoursHavePassed()
    {
        var rig = new Rig();
        var scheduler = rig.Create(rig.Succeed);
        scheduler.Start();

        Assert.Equal("delay:30000", rig.Time.NextEvent());
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());
        var due = rig.Time.Now + UpdateAutoCheckScheduler.Interval;

        // 到期之前发出的只可能是一段段等待，而且任何一段的终点都不会越过到期时刻
        while (true)
        {
            var next = rig.Time.NextEvent();
            if (next == "check")
                break;
            Assert.StartsWith("delay:", next);
            var segment = Milliseconds(long.Parse(next["delay:".Length..]));
            Assert.True(segment <= UpdateAutoCheckScheduler.MaxWaitSegment, next);
            Assert.True(rig.Time.Now + segment <= due, $"这一段会睡过头：{next}");
            rig.Time.Wake(segment);
        }

        Assert.Equal(due, rig.Time.Now);
        Assert.Equal(2, rig.Checks);
        scheduler.Stop();
    }

    [Fact]
    public void FailedCheck_KeepsLastSuccessAndRetriesAfterOneHour()
    {
        var rig = new Rig();
        rig.LastSuccess = rig.Time.Now - TimeSpan.FromHours(30);
        var lastSuccessBefore = rig.LastSuccess;
        var scheduler = rig.Create(rig.Fail);
        scheduler.Start();

        Assert.Equal("delay:30000", rig.Time.NextEvent());
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());

        // 失败不刷新成功时间；隔 1 小时再看，而不是到期就一直到期地空转。
        // 回退等待同样是 5 分钟一段
        Assert.Equal(lastSuccessBefore, rig.LastSuccess);
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        Assert.False(rig.Time.TryNextEvent(Soon, out _));
        Assert.Equal(1, rig.Checks);

        rig.Time.WakeFor(TimeSpan.FromHours(1));
        rig.Time.SkipDelays();
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.Equal(2, rig.Checks);
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        scheduler.Stop();
    }

    [Fact]
    public void SkippedCheck_DoesNotSpin()
    {
        var rig = new Rig();
        var calls = 0;
        var scheduler = rig.Create(_ =>
        {
            calls++;
            rig.Time.Record("check");
            return Task.FromResult(AutoCheckOutcome.Skipped);
        });
        scheduler.Start();

        Assert.Equal("delay:30000", rig.Time.NextEvent());
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        Assert.False(rig.Time.TryNextEvent(Soon, out _));
        Assert.Equal(1, calls);
        scheduler.Stop();
    }

    [Fact]
    public void SuccessThatLeavesLastSuccessUnchanged_DoesNotRequestBackToBack()
    {
        // 时钟异常、成功时间没被刷新：也不能连续请求
        var rig = new Rig();
        var scheduler = rig.Create(_ =>
        {
            rig.Checks++;
            rig.Time.Record("check");
            return Task.FromResult(AutoCheckOutcome.Succeeded);
        });
        scheduler.Start();

        Assert.Equal("delay:30000", rig.Time.NextEvent());
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        Assert.Equal(1, rig.Checks);
        scheduler.Stop();
    }

    [Fact]
    public void WakeFromSleep_WhenDueByWallClock_ChecksOnce()
    {
        var rig = new Rig();
        var scheduler = rig.Create(rig.Succeed);
        scheduler.Start();

        Assert.Equal("delay:30000", rig.Time.NextEvent());
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());

        // 睡眠 10 小时后一段 5 分钟的等待才醒：墙钟还不到期，按墙钟重算后接着等
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        rig.Time.Wake(TimeSpan.FromHours(10));
        Assert.StartsWith("delay:", rig.Time.NextEvent());

        // 再睡 15 小时：墙钟已过 24 小时，只补查一次
        rig.Time.Wake(TimeSpan.FromHours(15));
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.Equal(2, rig.Checks);
        Assert.StartsWith("delay:", rig.Time.NextEvent());
        Assert.False(rig.Time.TryNextEvent(Soon, out _));
        Assert.Equal(2, rig.Checks);
        scheduler.Stop();
    }

    [Fact]
    public void WakeFromSleep_BeforeDue_ResumesTheRemainingWait()
    {
        var rig = new Rig();
        var scheduler = rig.Create(rig.Succeed);
        scheduler.Start();

        rig.Time.NextEvent();
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.Equal("delay:300000", rig.Time.NextEvent());

        // 睡了 23 小时：还差 1 小时才到期，这一段醒来后不会查
        rig.Time.Wake(TimeSpan.FromHours(23));
        Assert.StartsWith("delay:", rig.Time.NextEvent());
        Assert.Equal(1, rig.Checks);

        // 再走完剩下的 1 小时：到期，查一次
        rig.Time.WakeFor(TimeSpan.FromHours(1));
        rig.Time.SkipDelays();
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.Equal(2, rig.Checks);
        scheduler.Stop();
    }

    [Fact]
    public void Stop_CancelsTheWait_AndStartSchedulesAnew()
    {
        var rig = new Rig();
        var scheduler = rig.Create(rig.Succeed);

        scheduler.Start();
        scheduler.Start();
        Assert.Equal("delay:30000", rig.Time.NextEvent());
        // 重复启动不起第二份
        Assert.False(rig.Time.TryNextEvent(Soon, out _));

        scheduler.Stop();
        Assert.False(rig.Time.TryNextEvent(Soon, out _));

        // 重新开启：按到期时间安排，仍先等首次的 30 秒
        scheduler.Start();
        Assert.Equal("delay:30000", rig.Time.NextEvent());
        Assert.Equal(0, rig.Checks);
        scheduler.Stop();
    }

    [Fact]
    public async Task Stop_DuringInFlightCheck_CancelsIt_AndSchedulesNothingFurther()
    {
        var rig = new Rig();
        var gate = new TaskCompletionSource<AutoCheckOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        StrongBox<CancellationToken>? seen = null;
        var scheduler = rig.Create(token =>
        {
            // 先存令牌再记事件：测试线程看到事件时令牌一定已经在了（机器忙时两句之间会被拉开）
            Volatile.Write(ref seen, new StrongBox<CancellationToken>(token));
            rig.Time.Record("check");
            return gate.Task;
        });
        scheduler.Start();

        Assert.Equal("delay:30000", rig.Time.NextEvent());
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());
        Assert.False(Volatile.Read(ref seen)!.Value.IsCancellationRequested);

        // 请求在途时关掉开关：在途的这一下被取消
        scheduler.Stop();
        Assert.True(Volatile.Read(ref seen)!.Value.IsCancellationRequested);
        // 不理取消、照常结束的检查也不会带回后续调度
        gate.SetResult(AutoCheckOutcome.Succeeded);
        await Task.Delay(200);

        Assert.False(rig.Time.TryNextEvent(Soon, out _));
    }

    [Fact]
    public void CheckThatThrows_IsReported_AndBacksOff()
    {
        var rig = new Rig();
        Exception? reported = null;
        var scheduler = rig.Create(
            _ => { rig.Checks++; rig.Time.Record("check"); throw new InvalidOperationException("boom"); },
            ex => reported = ex);
        scheduler.Start();

        Assert.Equal("delay:30000", rig.Time.NextEvent());
        rig.Time.Wake(Milliseconds(30000));
        Assert.Equal("check", rig.Time.NextEvent());
        // 异常上报之后才进入回退等待：等到下一段等待出现再核对
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        Assert.IsType<InvalidOperationException>(reported);
        scheduler.Stop();
    }

    [Fact]
    public void FaultyClock_IsReported_AndTheLoopEnds()
    {
        Exception? reported = null;
        var time = new UpdateVirtualTime();
        var scheduler = new UpdateAutoCheckScheduler(
            () => throw new InvalidOperationException("clock"),
            time.Delay,
            _ => Task.FromResult(AutoCheckOutcome.Succeeded),
            () => null,
            ex => reported = ex);

        scheduler.Start();

        // 时钟在后台线程上抛：循环收场，异常上报，不留没人观察的任务
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (reported == null && DateTime.UtcNow < deadline)
            Thread.Sleep(10);
        Assert.IsType<InvalidOperationException>(reported);
        scheduler.Stop();
    }

    [Fact]
    public void RecentSuccess_ThrottlesAcrossRestarts()
    {
        // 上次成功是 1 小时前：重新启动后不马上查，等到满 24 小时
        var rig = new Rig();
        rig.LastSuccess = rig.Time.Now - TimeSpan.FromHours(1);
        var scheduler = rig.Create(rig.Succeed);
        scheduler.Start();

        // 首次等待取「30 秒」与「离到期还剩 23 小时」里较晚的那个，第一截是 5 分钟；
        // 醒来后离到期还早，接着等，没查
        Assert.Equal("delay:300000", rig.Time.NextEvent());
        rig.Time.Wake(TimeSpan.FromMinutes(5));
        Assert.StartsWith("delay:", rig.Time.NextEvent());
        Assert.False(rig.Time.TryNextEvent(Soon, out _));
        Assert.Equal(0, rig.Checks);
        scheduler.Stop();
    }
}
