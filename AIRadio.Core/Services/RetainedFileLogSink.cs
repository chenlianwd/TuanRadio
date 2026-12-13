using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 轻量的滚动文件日志接收器：按天分文件，单份超过上限另起一份，只保留最近若干份。
/// 不依赖 Serilog.Sinks.File，供没有这个包的平台使用。每条写完即落盘，进程崩溃也不丢已写的日志。
/// </summary>
public sealed class RetainedFileLogSink : ILogEventSink, IDisposable
{
    private static readonly MessageTemplateTextFormatter Formatter =
        new("{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}");

    private readonly string _directory;
    private readonly string _baseName;
    private readonly int _retainedFileCount;
    private readonly long _maxFileBytes;
    private readonly TimeProvider _clock;
    // 只认自己命名的文件：前缀 + 日期 + -序号 + .log
    private readonly Regex _rollName;
    private readonly object _gate = new();
    private FileStream? _stream;
    private string _fileDate = string.Empty;
    private int _sequence;
    private long _length;
    private bool _disposed;

    /// <param name="baseName">文件名前缀。</param>
    /// <param name="retainedFileCount">最多保留的份数，超出的从最旧的删起。</param>
    /// <param name="maxFileBytes">单份上限（字节）。单条日志超过上限时照写，独自占一份。</param>
    public RetainedFileLogSink(
        string directory,
        string baseName,
        int retainedFileCount = 10,
        long maxFileBytes = 2L * 1024 * 1024,
        TimeProvider? clock = null)
    {
        _directory = directory;
        _baseName = baseName;
        _retainedFileCount = Math.Max(1, retainedFileCount);
        _maxFileBytes = Math.Max(1, maxFileBytes);
        _clock = clock ?? TimeProvider.System;
        _rollName = new Regex(
            "^" + Regex.Escape(baseName) + @"(\d{8})-(\d+)\.log$",
            RegexOptions.CultureInvariant);
        DeleteExcessFiles();
    }

    public void Emit(LogEvent logEvent)
    {
        var text = new StringBuilder(256);
        using var writer = new StringWriter(text, CultureInfo.InvariantCulture);
        Formatter.Format(logEvent, writer);
        var bytes = Encoding.UTF8.GetBytes(text.ToString());

        lock (_gate)
        {
            if (_disposed)
                return;

            try
            {
                WriteUnsafe(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 写不进去就丢掉这一条并关掉文件，下一条日志再试。日志不能把宿主带崩
                CloseStreamUnsafe();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseStreamUnsafe();
        }
    }

    /// <summary>按时间先后读出本接收器最新的日志，最多 maxChars 个 UTF-16 代码单元。</summary>
    public string ReadRecentText(int maxChars)
    {
        if (maxChars <= 0)
            return string.Empty;

        string[] files;
        try
        {
            files = OwnLogFiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }

        var chunks = new List<string>();
        var remaining = maxChars;
        foreach (var file in files)
        {
            string text;
            try
            {
                // 滚动时旧文件可能已经被删除，当前文件仍允许共享读取。
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (text.Length >= remaining)
            {
                var start = text.Length - remaining;
                if (char.IsLowSurrogate(text[start]))
                    start++;
                chunks.Add(text[start..]);
                break;
            }

            chunks.Add(text);
            remaining -= text.Length;
        }

        chunks.Reverse();
        return string.Concat(chunks);
    }

    private void WriteUnsafe(byte[] bytes)
    {
        var today = _clock.GetLocalNow().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (_stream is null || today != _fileDate)
        {
            CloseStreamUnsafe();
            _fileDate = today;
            _sequence = NextSequenceUnsafe(today, out var appending);
            OpenUnsafe();
            // 接着写已有的那份不算新起一份，不用再清理
            if (!appending)
                DeleteExcessFiles();
        }
        else if (_length > 0 && _length + bytes.Length > _maxFileBytes)
        {
            CloseStreamUnsafe();
            _sequence++;
            OpenUnsafe();
            DeleteExcessFiles();
        }

        _stream!.Write(bytes);
        _stream.Flush();
        _length += bytes.Length;
    }

    // 当天最新的一份还没写满就接着写，否则顺延一份
    private int NextSequenceUnsafe(string today, out bool appending)
    {
        appending = false;
        var latest = -1;
        var latestPath = string.Empty;
        foreach (var path in OwnLogFiles())
        {
            var match = _rollName.Match(Path.GetFileName(path));
            if (!match.Success || match.Groups[1].Value != today)
                continue;

            var sequence = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (sequence <= latest)
                continue;

            latest = sequence;
            latestPath = path;
        }

        if (latest >= 0 && new FileInfo(latestPath).Length < _maxFileBytes)
        {
            appending = true;
            return latest;
        }

        return latest + 1;
    }

    private void OpenUnsafe()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, FileName(_sequence));
        var info = new FileInfo(path);
        _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _length = info.Length;
    }

    private string FileName(int sequence)
        => $"{_baseName}{_fileDate}-{sequence:D3}.log";

    private void CloseStreamUnsafe()
    {
        try
        {
            _stream?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            _stream = null;
            _length = 0;
        }
    }

    private void DeleteExcessFiles()
    {
        try
        {
            // 文件名里日期在前、序号补零在后，按名称排序即按时间排序
            foreach (var path in OwnLogFiles().Skip(_retainedFileCount))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // 最新的在前
    private string[] OwnLogFiles()
        => Directory.Exists(_directory)
            ? Directory.EnumerateFiles(_directory)
                .Where(path => _rollName.IsMatch(Path.GetFileName(path)))
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToArray()
            : [];
}
