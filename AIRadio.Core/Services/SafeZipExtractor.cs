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
        var destRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir)) + Path.DirectorySeparatorChar;
        var entries = archive.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name) && !entry.FullName.EndsWith('\\'))
            .Select(entry =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                // ZIP 条目也可能使用 Windows 分隔符，两种写法都要参与路径校验。
                var entryPath = entry.FullName.Replace('\\', Path.DirectorySeparatorChar);
                var targetPath = Path.GetFullPath(Path.Combine(destRoot, entryPath));
                if (!targetPath.StartsWith(destRoot, StringComparison.Ordinal))
                    throw new InvalidDataException($"压缩包内的条目越出了目标目录：{entry.FullName}");

                return (Entry: entry, TargetPath: targetPath);
            })
            .ToList();
        var total = entries.Sum(item => item.Entry.Length);

        long done = 0;
        var lastReported = 0L;
        foreach (var (entry, targetPath) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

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
