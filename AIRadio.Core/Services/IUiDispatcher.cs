using System;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 跨平台 UI 线程调度抽象（桌面端包装 Avalonia Dispatcher，核心单测与 Android 无 UI 前台服务走同步直调）。
/// </summary>
public interface IUiDispatcher
{
    bool CheckAccess();
    void Post(Action action);
    Task InvokeAsync(Action action);
    IScheduler Scheduler { get; }
}

/// <summary>同步直调调度器（用于无 UI 依赖的核心单测与后台电台服务）。</summary>
public sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public static ImmediateUiDispatcher Instance { get; } = new();

    public bool CheckAccess() => true;

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }

    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
        return Task.CompletedTask;
    }

    public IScheduler Scheduler => ImmediateScheduler.Instance;
}

/// <summary>全局默认 UI 调度器注册表（桌面宿主初始化时注册 Avalonia 实现；无 UI 宿主默认同步直调）。</summary>
public static class UiDispatchers
{
    private static IUiDispatcher _default = ImmediateUiDispatcher.Instance;

    public static IUiDispatcher Default => Volatile.Read(ref _default);

    public static void RegisterDefault(IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        Volatile.Write(ref _default, dispatcher);
    }
}
