using AIRadio.Core.Tests;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

// 读的一方还开着正式文件时替换会被拒绝，这是 Windows 的行为（别的系统上直接替换成功、读的一方接着读旧的）；
// 靠它造出「保存撞上读盘」的两条用例只在 Windows 上跑
public sealed class AtomicFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "airadio-atomic-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    [Fact]
    public void Move_OverwritesTheDestinationWhenNobodyIsReadingIt()
    {
        var (temporary, destination) = NewPair();
        File.WriteAllText(temporary, "new");

        AtomicFile.Move(temporary, destination);

        Assert.Equal("new", File.ReadAllText(destination));
        Assert.False(File.Exists(temporary));
    }

    [WindowsFact]
    public async Task Move_WaitsForAReaderOfTheDestinationToLetGo()
    {
        var (temporary, destination) = NewPair();
        File.WriteAllText(temporary, "new");
        var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        var move = Task.Run(() => AtomicFile.Move(temporary, destination));
        try
        {
            // 睡在测试线程上而不是等计时器：重负载下计时器可能晚很多才轮到，赶不在那几次重试放开之前
            Thread.Sleep(60);
            // 读的一方还占着：这时候不能已经放弃
            Assert.False(move.IsCompleted);
        }
        finally
        {
            reader.Dispose();
        }

        await move;

        Assert.Equal("new", File.ReadAllText(destination));
        Assert.False(File.Exists(temporary));
    }

    [WindowsFact]
    public void Move_GivesUpAfterTheRetriesAndKeepsTheTemporaryFileWhileTheDestinationStaysOpen()
    {
        var (temporary, destination) = NewPair();
        File.WriteAllText(temporary, "new");
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        using (var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // 试完那几次才罢休，抛出去的还是系统给的那一个异常
            var thrown = Record.Exception(() => AtomicFile.Move(temporary, destination));
            Assert.True(stopwatch.ElapsedMilliseconds >= 150);
            Assert.Contains(thrown?.GetType(), new Type?[] { typeof(IOException), typeof(UnauthorizedAccessException) });
        }

        Assert.Equal("old", File.ReadAllText(destination));
        Assert.Equal("new", File.ReadAllText(temporary));
    }

    private (string Temporary, string Destination) NewPair()
    {
        Directory.CreateDirectory(_directory);
        var destination = Path.Combine(_directory, "settings.json");
        File.WriteAllText(destination, "old");
        return (destination + ".tmp", destination);
    }
}
