using System.Runtime.CompilerServices;

namespace AIRadio.Core.Tests;

/// <summary>
/// 测试进程专用的临时目录（桌面测试工程链接的是同一份）。装上以后，本进程里 <see cref="Path.GetTempPath()"/>
/// 指向 %TEMP%\AIRadio.Tests\r-xxxxxx，用例和被测代码写下的临时文件都落在这一处：进程退出时整个目录删掉。
/// 上一次没来得及删的（测试进程被强行结束、断电、删到一半、退出时还有文件被占着），下次启动时清掉。认的办法是每个运行目录里有一个
/// 从头到尾被占用的文件：还占用得上的，说明那个测试进程已经不在了；占用不上就别碰；没有占用文件的，
/// 放过刚建的那一小会儿以后也当残留清掉。
/// 装不上（建不了目录之类）就照常用系统的临时目录，只是不会自动清理。
/// </summary>
internal static class TestTempRoot
{
    private const string RootName = "AIRadio.Tests";
    private const string RunPrefix = "r-";
    private const int RunIdLength = 6;
    private const string HoldFileName = "in-use";
    private const int DeleteAttempts = 20;
    private const int DeleteRetryDelayMs = 20;
    private static readonly TimeSpan FreshDirectoryGrace = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DeleteBudget = TimeSpan.FromSeconds(1);

    private static FileStream? _hold;
    private static string? _runDirectory;

    [ModuleInitializer]
    internal static void Install()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), RootName);
            Directory.CreateDirectory(root);
            DeleteAbandonedRuns(root);

            // 名字尽量短：长路径没开的机器上，用例里套得深的目录再多几层就超长了
            var run = Path.Combine(root, RunPrefix + Guid.NewGuid().ToString("N")[..RunIdLength]);
            Directory.CreateDirectory(run);
            _hold = new FileStream(Path.Combine(run, HoldFileName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _runDirectory = run;
            // 每次调用 Path.GetTempPath() 都重新读进程的环境变量（Windows 读 TMP / TEMP，类 Unix 读 TMPDIR），
            // 改掉就都跟着走
            Environment.SetEnvironmentVariable("TMPDIR", run);
            Environment.SetEnvironmentVariable("TMP", run);
            Environment.SetEnvironmentVariable("TEMP", run);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteOwnRun();
        }
        catch
        {
            // 装不上就算了：照常用系统的临时目录
        }
    }

    private static void DeleteOwnRun()
    {
        try
        {
            _hold?.Dispose();
            if (_runDirectory is null)
                return;
            // 一轮一轮地删：删不掉的多半是刚写完就被别处占着一小会儿（杀毒软件扫描之类），一阵子就放手。
            // 不能一个个等过去：头一个没放手，就把整轮的时间用光了，后面的明明早放开也没删。
            // 运行时只给退出处理两秒左右，整轮的等待要留在这以内
            var deadline = DateTime.UtcNow + DeleteBudget;
            List<string> stuck;
            do
            {
                // 先把名单拿全再动手：边数边删，难免漏掉几个
                var entries = Directory.EnumerateFileSystemEntries(_runDirectory).ToList();
                stuck = entries.Where(entry => !IsHoldFile(entry) && !TryDeleteOnce(entry)).ToList();
                if (stuck.Count > 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(DeleteRetryDelayMs);
            }
            while (stuck.Count > 0 && DateTime.UtcNow < deadline);
            // 占用文件留到最后删，而且只在别的都删干净了以后才删：还有没删掉的（被本进程里没收尾的任务占着，
            // 进程一退出才放开）就把它留着，下次启动靠「占用文件还在、却占用得上」一眼认出这是残留
            var remaining = Directory.EnumerateFileSystemEntries(_runDirectory)
                .Any(entry => !IsHoldFile(entry));
            if (remaining)
                return;
            if (!TryDelete(Path.Combine(_runDirectory, HoldFileName), deadline))
                return;
            TryDelete(_runDirectory, deadline);
        }
        catch
        {
            // 删不掉的留给下次启动
        }
    }

    internal static void DeleteAbandonedRuns(string root)
    {
        // 靠独占打开 in-use 判断对应测试进程是否已退出：Windows 上强制执行文件共享语义，
        // 类 Unix 下 FileShare.None 依赖文件系统对 flock 的支持，且打开中的文件不阻止目录删除；
        // 因此下面基于文件占用的两项测试仅在 Windows 上运行
        foreach (var directory in Directory.EnumerateDirectories(root, RunPrefix + "*"))
        {
            if (Path.GetFileName(directory).Length != RunPrefix.Length + RunIdLength)
                continue;
            try
            {
                using (File.Open(Path.Combine(directory, HoldFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 没有占用文件：要么是刚建好、还没来得及写的，要么是上次删到一半的残留（占用文件是最后删的）。
                // 前者只占一眨眼，所以刚建的那一小会儿不碰，过了就清
                if (IsPastGrace(directory))
                    TryDelete(directory, DateTime.UtcNow + DeleteBudget);
                continue;
            }
            catch (Exception)
            {
                // 还被占用着：那个测试进程还在，不碰
                continue;
            }
            TryDelete(directory, DateTime.UtcNow + DeleteBudget);
        }
    }

    private static bool IsPastGrace(string directory)
        => Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow - FreshDirectoryGrace;

    private static bool IsHoldFile(string entry)
        => string.Equals(Path.GetFileName(entry), HoldFileName, StringComparison.OrdinalIgnoreCase);

    // 删不掉多半是有谁刚写完还占着（杀软扫描、后台的落盘），一瞬间就放手：稍等再试。
    // 试够了、或者这一轮清理的时间用完，就不等了，留给下次启动。返回有没有删掉
    private static bool TryDelete(string path, DateTime deadline)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (TryDeleteOnce(path))
                return true;
            if (attempt >= DeleteAttempts || DateTime.UtcNow >= deadline)
                return false;
            Thread.Sleep(DeleteRetryDelayMs);
        }
    }

    // 删一次，删不掉不等
    private static bool TryDeleteOnce(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public sealed class TestTempRootTests
{
    private static string RunRoot => Path.GetDirectoryName(TrimmedTempPath())!;

    private static string TrimmedTempPath()
        => Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    [Fact]
    public void TempPath_IsThePerRunDirectory()
    {
        var temp = TrimmedTempPath();

        Assert.Equal("AIRadio.Tests", Path.GetFileName(RunRoot));
        Assert.Matches("^r-[0-9a-f]{6}$", Path.GetFileName(temp));
        Assert.True(File.Exists(Path.Combine(temp, "in-use")));
        Assert.Equal(temp, (Environment.GetEnvironmentVariable("TMPDIR") ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar));
        Assert.Equal(temp, (Environment.GetEnvironmentVariable("TMP") ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar));
        Assert.Equal(temp, (Environment.GetEnvironmentVariable("TEMP") ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar));
    }

    [WindowsFact]
    public void AbandonedRuns_AreDeletedWhileOneStillInUseIsKept()
    {
        // 在隔离的假根目录下验证，避免与并行运行的其他测试进程共用真实 RunRoot 时互相误删夹具
        var fakeRoot = NewIsolatedRoot();
        // 四个目录：占用文件还开着的（当作还有测试进程在用）、占用文件没人管的（上次没删掉的）、
        // 还没来得及写占用文件的（刚建好的）、没有占用文件而且放了一阵的（删到一半的残留）
        var inUse = NewRunDirectory(fakeRoot, "in-use");
        var abandoned = NewRunDirectory(fakeRoot, "in-use");
        var justCreated = NewRunDirectory(fakeRoot);
        var halfDeleted = NewRunDirectory(fakeRoot);
        File.WriteAllText(Path.Combine(abandoned, "leftover.txt"), "x");
        Directory.SetLastWriteTimeUtc(halfDeleted, DateTime.UtcNow.AddMinutes(-5));
        try
        {
            using (File.Open(Path.Combine(inUse, "in-use"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                TestTempRoot.DeleteAbandonedRuns(fakeRoot);
                Assert.True(Directory.Exists(inUse));
            }

            Assert.False(Directory.Exists(abandoned));
            Assert.True(Directory.Exists(justCreated));
            Assert.False(Directory.Exists(halfDeleted));
        }
        finally
        {
            if (Directory.Exists(fakeRoot))
                Directory.Delete(fakeRoot, recursive: true);
        }
    }

    [WindowsFact]
    public async Task Deletion_WaitsForAFileThatIsHeldOnlyBriefly()
    {
        // 残留里有个文件正被别处占着，一眨眼就放手：这时候不能就此放弃。
        // 删除放到后台线程，由测试线程控锁并等待，避免高负载下线程池计时器晚于重试预算才放锁
        var fakeRoot = NewIsolatedRoot();
        var abandoned = NewRunDirectory(fakeRoot, "in-use", "held.txt");
        var held = new FileStream(Path.Combine(abandoned, "held.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? delete = null;
        try
        {
            try
            {
                delete = Task.Run(() =>
                {
                    started.TrySetResult();
                    TestTempRoot.DeleteAbandonedRuns(fakeRoot);
                });
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Thread.Sleep(40);
                // 文件还被占着：这时候不能已经放弃
                Assert.False(delete.IsCompleted);
            }
            finally
            {
                held.Dispose();
            }

            await delete;
            Assert.False(Directory.Exists(abandoned));
        }
        finally
        {
            if (delete is not null)
                await delete;
            if (Directory.Exists(fakeRoot))
                Directory.Delete(fakeRoot, recursive: true);
        }
    }

    private static string NewIsolatedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "abandoned-runs-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    private static string NewRunDirectory(string root, params string[] files)
    {
        var directory = Path.Combine(root, "r-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(directory);
        foreach (var file in files)
            File.WriteAllText(Path.Combine(directory, file), string.Empty);
        return directory;
    }
}

// 只在 Windows 上有意义的用例：别的系统上显示为跳过并写明原因。
// 这个文件被两个测试工程一起编（桌面测试工程链接的就是它），所以标记也放在这里，两边都能用
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "只在 Windows 上成立";
    }
}
