using System;
using System.IO;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 更新记录的读写：单独一个文件、原子替换；读不了或字段不成形都当作「没检查过」。
public sealed class UpdateStateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tuanradio-update-state-{Guid.NewGuid():N}");

    public UpdateStateStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch
        {
        }
    }

    private UpdateStateStore CreateStore(string fileName = "update-state.json")
        => new(Path.Combine(_dir, fileName));

    [Fact]
    public async Task SaveAndLoad_RoundTrips()
    {
        var store = CreateStore();
        var lastSuccess = new DateTimeOffset(2026, 12, 21, 2, 3, 4, TimeSpan.FromHours(8));

        await store.SaveAsync(new UpdateStateRecord(lastSuccess, "1.6.0", true, "1.7.0"));

        var record = store.Load();
        Assert.NotNull(record);
        // 时间按 UTC 存
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 18, 3, 4, TimeSpan.Zero), record!.LastSuccessUtc);
        Assert.Equal(TimeSpan.Zero, record.LastSuccessUtc.Offset);
        Assert.Equal("1.6.0", record.ClientVersion);
        Assert.True(record.IsInstalled);
        Assert.Equal("1.7.0", record.TargetVersion);
    }

    [Fact]
    public async Task Save_OverwritesAtomically_WithoutLeavingTempFiles()
    {
        var store = CreateStore();
        var now = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

        await store.SaveAsync(new UpdateStateRecord(now, "1.6.0", true, "1.7.0"));
        // 文件还不存在的那一次之后，第二次是替换正式文件
        await store.SaveAsync(new UpdateStateRecord(now.AddHours(1), "1.6.0", true, null));

        var record = store.Load();
        Assert.Equal(now.AddHours(1), record!.LastSuccessUtc);
        Assert.Null(record.TargetVersion);
        Assert.Equal(new[] { "update-state.json" }, Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Save_CreatesMissingDirectory()
    {
        var store = new UpdateStateStore(Path.Combine(_dir, "nested", "deeper", "update-state.json"));

        await store.SaveAsync(new UpdateStateRecord(
            new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero), "1.6.0", false, null));

        Assert.Equal("1.6.0", store.Load()!.ClientVersion);
    }

    [Fact]
    public async Task Save_Concurrently_QueuesUp_AndTheLaterRecordWins()
    {
        var store = CreateStore();
        var now = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

        // 两次成功检查挨得很近：谁也不丢，留下的是后写的那一份
        var first = store.SaveAsync(new UpdateStateRecord(now, "1.6.0", true, "1.7.0"));
        var second = store.SaveAsync(new UpdateStateRecord(now.AddMinutes(1), "1.6.0", true, "1.8.0"));
        await Task.WhenAll(first, second);

        var record = store.Load();
        Assert.Equal(now.AddMinutes(1), record!.LastSuccessUtc);
        Assert.Equal("1.8.0", record.TargetVersion);
        Assert.Equal(new[] { "update-state.json" }, Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void Load_WithoutFile_IsNeverChecked()
    {
        Assert.Null(CreateStore().Load());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ this is not json")]
    [InlineData("[]")]
    [InlineData("{\"lastSuccessUtc\": \"not a date\", \"clientVersion\": \"1.6.0\", \"isInstalled\": true}")]
    [InlineData("{\"lastSuccessUtc\": \"2026-12-21T00:00:00Z\", \"clientVersion\": \" \", \"isInstalled\": true}")]
    [InlineData("{\"lastSuccessUtc\": \"2026-12-21T00:00:00Z\"}")]
    [InlineData("{\"lastSuccessUtc\": \"2026-12-21T00:00:00Z\", \"clientVersion\": \"1.6.0\", \"isInstalled\": \"yes\"}")]
    [InlineData("{\"lastSuccessUtc\": 1766275200, \"clientVersion\": \"1.6.0\", \"isInstalled\": true}")]
    public void Load_WithCorruptRecord_IsNeverChecked(string content)
    {
        var store = CreateStore();
        File.WriteAllText(Path.Combine(_dir, "update-state.json"), content);

        Assert.Null(store.Load());
    }

    [Fact]
    public void Load_ParsesOffsetsAndTrimsVersions()
    {
        var store = CreateStore();
        File.WriteAllText(
            Path.Combine(_dir, "update-state.json"),
            "{\"lastSuccessUtc\": \"2026-12-21T10:00:00+08:00\", \"clientVersion\": \" 1.6.0 \", \"isInstalled\": false, \"targetVersion\": \"  \"}");

        var record = store.Load();
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 2, 0, 0, TimeSpan.Zero), record!.LastSuccessUtc);
        Assert.Equal("1.6.0", record.ClientVersion);
        Assert.False(record.IsInstalled);
        Assert.Null(record.TargetVersion);
    }
}
