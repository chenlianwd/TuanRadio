using AIRadio.Core.Tests;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public class UpdateRestartMarkerTests
{
    private static string NewPath()
        => Path.Combine(Path.GetTempPath(), "update-restart-marker-" + Guid.NewGuid().ToString("N"), "update-restart.json");

    [Fact]
    public void PausedBeforeUpdate_IsReportedOnceOnTheTargetVersion()
    {
        var path = NewPath();
        var marker = new UpdateRestartMarker(path);
        marker.Save("1.6.1", paused: true);

        var first = marker.TryConsume("1.6.1", out var paused);
        var second = marker.TryConsume("1.6.1", out _);

        Assert.True(first);
        Assert.True(paused);
        Assert.False(second);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void PlayingBeforeUpdate_IsReportedAsNotPaused()
    {
        var marker = new UpdateRestartMarker(NewPath());
        marker.Save("1.6.1", paused: false);

        var applies = marker.TryConsume("1.6.1", out var paused);

        Assert.True(applies);
        Assert.False(paused);
    }

    [WindowsFact]
    public void TryConsume_WhenTheRecordCannotBeDeleted_StillFollowsWhatWasRecorded()
    {
        var path = NewPath();
        var marker = new UpdateRestartMarker(path);
        marker.Save("1.6.1", paused: true);

        // 记录正被别的程序读着、不让删（杀毒、索引）：只有 Windows 上读着的文件删不掉
        using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var applies = marker.TryConsume("1.6.1", out var paused);

        Assert.True(applies);
        Assert.True(paused);
    }

    [Theory]
    [InlineData("v1.6.1", "1.6.1")]
    [InlineData("1.6.1", " 1.6.1 ")]
    [InlineData("1.6.1-beta", "V1.6.1-BETA")]
    public void VersionComparison_IgnoresLeadingVCaseAndWhitespace(string target, string current)
    {
        var marker = new UpdateRestartMarker(NewPath());
        marker.Save(target, paused: true);

        Assert.True(marker.TryConsume(current, out _));
    }

    [Fact]
    public void OtherVersion_DiscardsTheMarkerWithoutApplyingIt()
    {
        var path = NewPath();
        var marker = new UpdateRestartMarker(path);
        marker.Save("1.6.1", paused: true);

        var applies = marker.TryConsume("1.6.0", out _);

        Assert.False(applies);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void MissingOrUnreadableMarker_IsNoMarker()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var marker = new UpdateRestartMarker(path);

        Assert.False(marker.TryConsume("1.6.1", out _));

        File.WriteAllText(path, "{ not json");
        Assert.False(marker.TryConsume("1.6.1", out _));
        Assert.False(File.Exists(path));

        File.WriteAllText(path, "{\"targetVersion\":\"1.6.1\"}");
        Assert.False(marker.TryConsume("1.6.1", out _));
    }

    [Fact]
    public void Save_WhenTheFileCannotBeWritten_OnlyLogs()
    {
        var blocker = Path.Combine(Path.GetTempPath(), "update-restart-marker-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(blocker, "not a directory");
        try
        {
            // 目录的位置上是一个文件：建目录这一步就会失败
            var marker = new UpdateRestartMarker(Path.Combine(blocker, "update-restart.json"));

            marker.Save("1.6.1", paused: true);

            Assert.True(File.Exists(blocker));
        }
        finally
        {
            File.Delete(blocker);
        }
    }
}
