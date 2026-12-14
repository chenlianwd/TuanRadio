using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 保存文件的最后一步：把同目录下写好的临时文件挪到正式文件的位置，覆盖旧的。
/// </summary>
public static class AtomicFile
{
    private const int Attempts = 20;
    private const int RetryDelayMs = 20;

    // 正式文件恰好被别处打开着读的时候（Windows 上读的一方一般不允许删除共享），这一挪会被拒绝
    // （系统报「拒绝访问」，偶尔报「文件被占用」），而读的一方通常一瞬间就放手了。不重试的话这次保存
    // 就被上层丢掉：改动还在内存里、只是没落盘，要等下一次有改动才再存。所以稍等再试，几次都不行
    // 才把最后一次的异常原样抛出。
    public static void Move(string sourceFileName, string destFileName)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourceFileName, destFileName, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < Attempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(RetryDelayMs);
            }
        }
    }

    public static async Task MoveAsync(string sourceFileName, string destFileName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourceFileName, destFileName, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < Attempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(RetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
