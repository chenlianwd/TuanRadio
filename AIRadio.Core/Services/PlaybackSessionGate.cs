using System;
using System.Collections.Generic;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 冷启动会话恢复的播控闸门：快照恢复到待机之前到达的播控命令先排队，恢复后按到达顺序放行。
/// 在空队列上提前执行不会切歌，却会推进播放意图版本，让随后的恢复落空。
/// </summary>
internal sealed class PlaybackSessionGate
{
    private readonly object _gate = new();
    private Queue<Action>? _pending = new();
    private bool _draining;

    /// <summary>未放行时排队；放行后在调用线程立即执行。</summary>
    public void Run(Action command)
    {
        lock (_gate)
        {
            if (_pending is { } pending)
            {
                pending.Enqueue(command);
                return;
            }
        }

        command();
    }

    /// <summary>
    /// 在调用线程按到达顺序执行排队命令，期间新到的命令同样排队；之后的命令不再等待。
    /// 某条命令抛出异常时余下的命令不再执行，但闸门照常放行，异常继续向上抛出。
    /// </summary>
    public void Open()
    {
        lock (_gate)
        {
            if (_pending is null || _draining)
                return;
            _draining = true;
        }

        try
        {
            while (true)
            {
                Action command;
                lock (_gate)
                {
                    if (_pending is not { Count: > 0 } pending)
                    {
                        // 与检查空队列在同一临界区放行，避免新到的命令入队后被丢弃。
                        _pending = null;
                        return;
                    }
                    command = pending.Dequeue();
                }

                command();
            }
        }
        catch
        {
            lock (_gate)
                _pending = null;
            throw;
        }
    }
}
