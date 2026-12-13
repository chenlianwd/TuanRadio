using AIRadio.Desktop.Services;
using Serilog.Events;
using Serilog.Parsing;

namespace AIRadio.Desktop.Tests;

public sealed class RetainedFileLogSinkTests : IDisposable
{
    private const string BaseName = "tuanradio-";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tuanradio-sink-" + Guid.NewGuid().ToString("N"));
    private readonly MutableTimeProvider _clock = new();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // 临时目录清不掉不影响结果
        }
    }

    // ---------- 写入内容 ----------

    [Fact]
    public void Emit_CreatesMissingDirectoryAndWritesFormattedLine()
    {
        using var sink = CreateSink();

        sink.Emit(Event("Track started: 晴天"));

        var file = Assert.Single(Files());
        Assert.Equal("tuanradio-20261213-000.log", file);
        var line = Assert.Single(Lines(file));
        Assert.EndsWith("[INF] Track started: 晴天", line);
        Assert.StartsWith("2026-12-13 ", line);
    }

    [Fact]
    public void Emit_WritesExceptionTypeAndMessage()
    {
        using var sink = CreateSink();

        sink.Emit(Event("Play failed", new InvalidOperationException("device busy")));

        var text = Read(Assert.Single(Files()));
        Assert.Contains("InvalidOperationException", text);
        Assert.Contains("device busy", text);
    }

    // ---------- 分文件 ----------

    [Fact]
    public void Emit_OpensNewFileWhenDayChanges()
    {
        using var sink = CreateSink();
        sink.Emit(Event("first"));
        _clock.Now = _clock.Now.AddDays(1);
        sink.Emit(Event("second"));

        Assert.Equal(
            new[] { "tuanradio-20261213-000.log", "tuanradio-20261214-000.log" },
            Files());
        Assert.Equal("first", Message(Assert.Single(Lines("tuanradio-20261213-000.log"))));
        Assert.Equal("second", Message(Assert.Single(Lines("tuanradio-20261214-000.log"))));
    }

    [Fact]
    public void Emit_StartsAnotherFileWhenSizeLimitIsReached()
    {
        // 上限定为两行再多一点：每份正好放下两行
        var limit = MeasureLineSize() * 2 + 4;
        using var sink = CreateSink(maxFileBytes: limit);
        foreach (var i in Enumerable.Range(1, 6))
            sink.Emit(Event($"line {i}"));

        var files = Files();
        Assert.Equal(
            new[] { "tuanradio-20261213-000.log", "tuanradio-20261213-001.log", "tuanradio-20261213-002.log" },
            files);
        Assert.Equal(new[] { 2, 2, 2 }, files.Select(file => Lines(file).Length));
        Assert.All(files, file => Assert.True(Size(file) <= limit, $"{file} is {Size(file)} bytes"));
    }

    [Fact]
    public void Emit_KeepsOversizedLineInItsOwnFile()
    {
        // 上限定为两行再多一点，所以超长的这一行不与别的行共用一份
        using var sink = CreateSink(maxFileBytes: MeasureLineSize() * 2 + 4);
        sink.Emit(Event("short"));
        sink.Emit(Event(new string('x', 200)));
        sink.Emit(Event("after"));

        var files = Files();
        Assert.Equal(3, files.Length);
        Assert.All(files, file => Assert.Single(Lines(file)));
        Assert.Contains(new string('x', 200), Read(files[1]));
    }

    [Fact]
    public void Constructor_AppendsToTodaysLatestFileAfterRestart()
    {
        using (var first = CreateSink())
            first.Emit(Event("before restart"));

        using var second = CreateSink();
        second.Emit(Event("after restart"));

        var lines = Lines(Assert.Single(Files()));
        Assert.Equal(2, lines.Length);
        Assert.Contains("before restart", lines[0]);
        Assert.Contains("after restart", lines[1]);
    }

    // ---------- 清理 ----------

    [Fact]
    public void Constructor_KeepsOnlyTheNewestFiles()
    {
        Directory.CreateDirectory(_directory);
        foreach (var i in Enumerable.Range(0, 12))
            File.WriteAllText(Path.Combine(_directory, $"{BaseName}20261213-{i:D3}.log"), "old");

        using var sink = CreateSink(retainedFileCount: 5);
        sink.Emit(Event("new"));

        Assert.Equal(
            Enumerable.Range(7, 5).Select(i => $"{BaseName}20261213-{i:D3}.log"),
            Files());
        Assert.Contains(Files(), file => Read(file).Contains("new"));
    }

    [Fact]
    public void Constructor_LeavesUnrelatedFilesAlone()
    {
        Directory.CreateDirectory(_directory);
        foreach (var i in Enumerable.Range(0, 12))
            File.WriteAllText(Path.Combine(_directory, $"{BaseName}20261213-{i:D3}.log"), "old");
        var unrelated = new[] { "other-20261213-000.log", "tuanradio-notes.txt", $"{BaseName}20261213-000.log.bak", "tuanradio-.log" };
        foreach (var name in unrelated)
            File.WriteAllText(Path.Combine(_directory, name), "keep");

        using var sink = CreateSink(retainedFileCount: 5);

        Assert.All(unrelated, name => Assert.True(File.Exists(Path.Combine(_directory, name)), name));
    }

    // ---------- 出错与释放 ----------

    [Fact]
    public void Emit_SwallowsFileErrorsAndRecoversOnceThePathIsUsable()
    {
        // 目录位置被一个同名文件占着，建目录会失败
        File.WriteAllText(_directory, "not a directory");

        using var sink = CreateSink();
        sink.Emit(Event("dropped"));

        File.Delete(_directory);
        sink.Emit(Event("recovered"));

        var file = Assert.Single(Files());
        Assert.Equal("recovered", Message(Assert.Single(Lines(file))));
    }

    [Fact]
    public void Emit_AfterDisposeWritesNothing()
    {
        var sink = CreateSink();
        sink.Dispose();

        sink.Emit(Event("late"));

        Assert.Empty(Files());
    }

    [Fact]
    public void Emit_FromManyThreadsWritesEveryLineWhole()
    {
        using var sink = CreateSink();

        Parallel.For(0, 400, i => sink.Emit(Event($"line {i}")));

        var lines = Files().SelectMany(Lines).ToList();
        Assert.Equal(400, lines.Count);
        Assert.All(lines, line => Assert.Matches(@"^\d{4}-\d{2}-\d{2} [\d:.]+ [+-]\d{2}:\d{2} \[INF\] line \d+$", line));
    }

    [Fact]
    public void ReadRecentText_FromAnOpenFileKeepsTheTail()
    {
        using var sink = CreateSink();
        sink.Emit(Event("old marker"));
        sink.Emit(Event(new string('x', 64 * 1024)));
        sink.Emit(Event("latest marker"));

        var shared = sink.ReadRecentText(64 * 1024);

        Assert.Equal(64 * 1024, shared.Length);
        Assert.DoesNotContain("old marker", shared);
        Assert.EndsWith("latest marker" + Environment.NewLine, shared);
    }

    [Fact]
    public void ReadRecentText_PreservesChronologyAndIgnoresLegacyFiles()
    {
        const string newPrefix = "tuanradio-diagnostics-";
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "tuanradio-20261215-000.log"), "legacy file");
        File.WriteAllText(Path.Combine(_directory, newPrefix + "20261213-010.log"), "older 尾巴\n");
        File.WriteAllText(Path.Combine(_directory, newPrefix + "20261214-000.log"), "最新\n");
        using var sink = new RetainedFileLogSink(_directory, newPrefix, clock: _clock);

        Assert.Equal("尾巴\n最新\n", sink.ReadRecentText(6));
        Assert.Equal("older 尾巴\n最新\n", sink.ReadRecentText(80));
    }

    [Fact]
    public void ReadRecentText_DoesNotSplitASurrogatePair()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, BaseName + "20261213-000.log"), "😀后");
        using var sink = CreateSink();

        Assert.Equal("后", sink.ReadRecentText(2));
        Assert.Equal("😀后", sink.ReadRecentText(3));
    }

    private RetainedFileLogSink CreateSink(int retainedFileCount = 10, long maxFileBytes = 2L * 1024 * 1024)
        => new(_directory, BaseName, retainedFileCount, maxFileBytes, _clock);

    // 写一行量出实际大小（换行符随系统不同），量完把文件删掉，不留给后面的用例
    private long MeasureLineSize()
    {
        long size;
        using (var probe = CreateSink())
        {
            probe.Emit(Event("line 1"));
            size = Size(Assert.Single(Files()));
        }

        File.Delete(Path.Combine(_directory, $"{BaseName}20261213-000.log"));
        return size;
    }

    private string[] Files()
        => Directory.Exists(_directory)
            ? Directory.GetFiles(_directory).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray()
            : [];

    // 接收器还开着当前文件，读的时候按读写共享方式打开，否则 Windows 上会读到占用冲突
    private string[] Lines(string file)
        => ReadText(file).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

    private string Read(string file)
        => ReadText(file);

    private string ReadText(string file)
    {
        using var stream = new FileStream(
            Path.Combine(_directory, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private long Size(string file)
        => new FileInfo(Path.Combine(_directory, file)).Length;

    // 行尾的正文：去掉时间戳与级别之后的部分
    private static string Message(string line)
        => line[(line.IndexOf("] ", StringComparison.Ordinal) + 2)..];

    // 时间戳写死，同长度正文写出来的行一样大
    private static LogEvent Event(string message, Exception? exception = null)
        => new(
            new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.FromHours(8)),
            LogEventLevel.Information,
            exception,
            new MessageTemplateParser().Parse(message),
            []);

    private sealed class MutableTimeProvider : TimeProvider
    {
        private static readonly TimeZoneInfo Zone =
            TimeZoneInfo.CreateCustomTimeZone("Fixed", TimeSpan.FromHours(8), "Fixed", "Fixed");

        public DateTimeOffset Now { get; set; } = new(2026, 12, 13, 8, 0, 0, TimeSpan.FromHours(8));

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => Zone;
    }
}
