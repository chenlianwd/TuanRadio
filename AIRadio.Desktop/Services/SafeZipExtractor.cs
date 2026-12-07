using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 整包解压，为 Ollama 便携包（80 个条目、解压后 2.4GB）而写。库里现有的解压只抽单个文件
/// （EnvironmentManager 抽 node.exe），这里要整棵目录树，并且逐条目报进度。
/// 每个条目的目标路径必须落在目标目录内：官方包不会越界，但这一步面对的是从网上下回来的
/// 压缩包，SHA256 之外再加一道防线。
/// </summary>
internal static class SafeZipExtractor
{
    private const int BufferSize = 81920;

    /// <summary>把 zipPath 解压到 destDir，按未压缩字节报进度（0 到 1）。</summary>
    public static async Task ExtractAsync(
        string zipPath,
        string destDir,
        Action<double>? progress,
        CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name))
            .ToList();
        var total = entries.Sum(entry => entry.Length);
        var destRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir)) + Path.DirectorySeparatorChar;

        long done = 0;
        var lastReported = 0L;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // GetFullPath 会把 .. 与多余的分隔符规整掉，之后再比对前缀才作数
            var targetPath = Path.GetFullPath(Path.Combine(destRoot, entry.FullName));
            if (!targetPath.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"压缩包内的条目越出了目标目录：{entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using (var source = entry.Open())
            using (var target = File.Create(targetPath))
                await source.CopyToAsync(target, BufferSize, cancellationToken);
            // 按压缩包里的时间落盘，便于排查「文件是不是这次解出来的」；文件已关闭才能改
            try { File.SetLastWriteTimeUtc(targetPath, entry.LastWriteTime.UtcDateTime); } catch (IOException) { }

            done += entry.Length;
            if (done == total || done - lastReported >= Math.Max(total / 100, 1))
            {
                lastReported = done;
                progress?.Invoke(total == 0 ? 1 : (double)done / total);
            }
        }

        if (total == 0)
            progress?.Invoke(1);
    }
}
