using System.IO.Compression;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 整包解压：嵌套条目、进度到 1、越界条目在任何文件落盘前被拒、取消即停。
public class SafeZipExtractorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));

    public SafeZipExtractorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string CreateZip(Action<ZipArchive> fill)
    {
        var zipPath = Path.Combine(_dir, "pkg.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            fill(archive);
        return zipPath;
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        using var stream = archive.CreateEntry(name).Open();
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    [Fact]
    public async Task ExtractsNestedEntries_AndReportsMonotonicProgressUpToOne()
    {
        // 比 81920 的拷贝缓冲大，让解压经过多轮读写
        var zipPath = CreateZip(archive =>
        {
            Write(archive, "ollama.exe", "exe");
            Write(archive, "lib/ollama/cpu.dll", new string('a', 200_000));
            archive.CreateEntry(@"lib\ollama\gpu\");
            Write(archive, @"lib\ollama\gpu\cuda.dll", "gpu");
        });
        var dest = Path.Combine(_dir, "runtime");
        var reports = new List<double>();

        await SafeZipExtractor.ExtractAsync(zipPath, dest, reports.Add, CancellationToken.None);

        Assert.Equal("exe", await File.ReadAllTextAsync(Path.Combine(dest, "ollama.exe")));
        Assert.Equal(200_000, new FileInfo(Path.Combine(dest, "lib", "ollama", "cpu.dll")).Length);
        Assert.Equal("gpu", await File.ReadAllTextAsync(Path.Combine(dest, "lib", "ollama", "gpu", "cuda.dll")));
        Assert.Equal(1, reports[^1]);
        for (var i = 1; i < reports.Count; i++)
            Assert.True(reports[i] >= reports[i - 1], "进度不能回落");
    }

    [Theory]
    // 用正斜杠与反斜杠两种写法各试一次：zip 规范用正斜杠，但解压面对的是从网上下回来的包
    [InlineData("../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("lib/../../evil.txt")]
    [InlineData("../RUNTIME/evil.txt")]
    public async Task EntryEscapingDestination_IsRejectedBeforeAnythingIsWritten(string entryName)
    {
        var zipPath = CreateZip(archive =>
        {
            Write(archive, "ollama.exe", "exe");
            archive.CreateEntry(entryName);
        });
        var dest = Path.Combine(_dir, "runtime");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => SafeZipExtractor.ExtractAsync(zipPath, dest, null, CancellationToken.None));

        Assert.False(Directory.Exists(dest), "发现越界条目前不得写入其他条目");
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")), "越界条目不得落盘");
    }

    [Fact]
    public async Task Cancellation_StopsExtraction()
    {
        var zipPath = CreateZip(archive =>
        {
            Write(archive, "a.dll", "a");
            Write(archive, "b.dll", "b");
            Write(archive, "c.dll", "c");
        });
        using var cts = new CancellationTokenSource();

        // 每个条目解完都会报一次进度，第一份进度到达时取消
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SafeZipExtractor.ExtractAsync(
                zipPath, Path.Combine(_dir, "runtime"), _ => cts.Cancel(), cts.Token));
    }
}
