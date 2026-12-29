using System;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>一轮自动检查的结果：成功（不论有没有新版）、失败，或因下载中 / 待重启 / 已有请求在途而没有发起。</summary>
internal enum AutoCheckOutcome
{
    Succeeded,
    Failed,
    Skipped
}

/// <summary>
/// 自动检查更新的调度循环（一个进程里只跑一份）。启动后先等 30 秒；之后看「上次成功检查 + 24 小时」
/// 到没到，没到就等到那一刻，到了才检查；失败或被跳过则 1 小时后再看。时钟与等待可替换，用虚拟时间测试。
/// </summary>
internal sealed class UpdateAutoCheckScheduler
{
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);
    // 单次等待的上限：系统睡眠时计时器不一定照走，分段等待才能在唤醒后按墙钟补查一次
    public static readonly TimeSpan MaxWaitSegment = TimeSpan.FromMinutes(5);

    // 时钟被拨到将来（或记录来自未来）时，「上次成功」不算数
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);
    private static readonly DateTimeOffset MinimumPlausibleTime = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<CancellationToken, Task<AutoCheckOutcome>> _check;
    private readonly Func<DateTimeOffset?> _lastSuccessUtc;
    private readonly Action<Exception> _onError;

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;

    public UpdateAutoCheckScheduler(
        Func<DateTimeOffset> utcNow,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<CancellationToken, Task<AutoCheckOutcome>> check,
        Func<DateTimeOffset?> lastSuccessUtc,
        Action<Exception> onError)
    {
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _lastSuccessUtc = lastSuccessUtc ?? throw new ArgumentNullException(nameof(lastSuccessUtc));
        _onError = onError ?? throw new ArgumentNullException(nameof(onError));
    }

    /// <summary>起调度；已经在跑就什么都不做，重复调用不会起出第二份。</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_cts != null)
                return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            // 循环自己接住取消；其余异常（时钟、取成功时间这些回调抛的）上报，不留在没人观察的任务里
            _ = Task.Run(() => LoopAsync(token))
                .ContinueWith(
                    loop => _onError(loop.Exception!.GetBaseException()),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
        }
    }

    /// <summary>
    /// 停调度并取消当前的等待和在途的那一次自动检查（检查不理取消的话可以照常结束），不再触发后续调度。
    /// 之后可以再 <see cref="Start"/>。
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
        }
        cts?.Cancel();
    }

    /// <summary>离下次到期还有多久；从没成功过、或「上次成功」的时间不合理时为 0（立即到期）。</summary>
    internal TimeSpan TimeUntilDue(DateTimeOffset now)
    {
        var last = _lastSuccessUtc();
        if (last == null || last.Value > now + FutureTolerance || last.Value < MinimumPlausibleTime)
            return TimeSpan.Zero;
        var due = last.Value + Interval - now;
        return due > TimeSpan.Zero ? due : TimeSpan.Zero;
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        var initialDelayPending = true;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var wait = TimeUntilDue(_utcNow());
                if (initialDelayPending)
                {
                    // 首次不抢启动时的网络：至少先等 30 秒
                    initialDelayPending = false;
                    if (wait < InitialDelay)
                        wait = InitialDelay;
                }

                if (wait > TimeSpan.Zero)
                {
                    await WaitAsync(wait, cancellationToken).ConfigureAwait(false);
                    // 醒来后按当时的时钟重新判断：睡眠唤醒后到期只补查一次
                    continue;
                }

                var outcome = AutoCheckOutcome.Failed;
                try
                {
                    outcome = await _check(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _onError(ex);
                }

                // 失败不刷新成功时间，到期后会一直到期：隔 1 小时再看，避免空转。
                // 成功却仍显示到期（时钟异常、成功时间没被刷新）同样隔 1 小时，绝不连续请求
                if (outcome != AutoCheckOutcome.Succeeded || TimeUntilDue(_utcNow()) <= TimeSpan.Zero)
                    await WaitAsync(RetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        // 按墙钟定下醒来的时刻，每一段醒来都重算还剩多久：系统睡眠时计时器不走，
        // 一觉醒来墙钟可能早就过了，不能按「要求的时长」一段段累加着睡完
        var deadline = _utcNow() + wait;
        while (true)
        {
            var remaining = deadline - _utcNow();
            if (remaining <= TimeSpan.Zero)
                return;
            await _delay(remaining > MaxWaitSegment ? MaxWaitSegment : remaining, cancellationToken).ConfigureAwait(false);
        }
    }
}
