using System.Reactive.Concurrency;
using Android.OS;
using Avalonia.Threading;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android 主线程调度器：UI 存活时与 Avalonia UIThread 共用主 Looper；无 UI 时退回 Android MainLooper Handler。
/// </summary>
public sealed class AndroidUiDispatcher : IUiDispatcher
{
    public static AndroidUiDispatcher Instance { get; } = new();

    private readonly Handler _mainHandler = new(Looper.MainLooper!);

    public IScheduler Scheduler { get; }

    private AndroidUiDispatcher()
    {
        Scheduler = new MainLooperScheduler(this);
    }

    public bool CheckAccess()
        => ReferenceEquals(Looper.MyLooper(), Looper.MainLooper);

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (CheckAccess())
        {
            action();
            return;
        }

        if (Avalonia.Application.Current != null)
            Dispatcher.UIThread.Post(action);
        else
            _mainHandler.Post(action);
    }

    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private sealed class MainLooperScheduler(AndroidUiDispatcher owner) : LocalScheduler
    {
        public override IDisposable Schedule<TState>(
            TState state,
            TimeSpan dueTime,
            Func<IScheduler, TState, IDisposable> action)
        {
            var disposable = new System.Reactive.Disposables.MultipleAssignmentDisposable();
            if (dueTime <= TimeSpan.Zero)
            {
                owner.Post(() =>
                {
                    if (!disposable.IsDisposed)
                        disposable.Disposable = action(this, state);
                });
                return disposable;
            }

            var delayMs = Math.Max(1L, (long)dueTime.TotalMilliseconds);
            var runnable = new Java.Lang.Runnable(() =>
            {
                if (!disposable.IsDisposed)
                    disposable.Disposable = action(this, state);
            });
            owner._mainHandler.PostDelayed(runnable, delayMs);
            disposable.Disposable = System.Reactive.Disposables.Disposable.Create(() =>
            {
                owner._mainHandler.RemoveCallbacks(runnable);
                runnable.Dispose();
            });
            return disposable;
        }
    }
}
