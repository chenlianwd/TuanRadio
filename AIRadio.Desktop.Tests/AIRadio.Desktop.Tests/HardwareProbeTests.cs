using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 硬件探测：注册表原始值 → 显卡列表；显存垃圾值丢弃、没有描述的子键跳过、任何一步读不到都不抛。
public class HardwareProbeTests
{
    private sealed class FakeAdapterSource(params RawVideoAdapter[] adapters) : IVideoAdapterSource
    {
        public bool Throw { get; init; }

        public IReadOnlyList<RawVideoAdapter> GetAdapters()
            => Throw ? throw new InvalidOperationException("registry unavailable") : adapters;
    }

    private static HardwareProbe CreateProbe(
        IVideoAdapterSource source, Func<string, long>? freeDisk = null)
        => new(source, () => 32L << 30, freeDisk ?? (_ => 120L << 30));

    [Fact]
    public void Probe_PrefersQwMemory_DropsImplausibleValues_AndSkipsNamelessEntries()
    {
        var probe = CreateProbe(new FakeAdapterSource(
            new RawVideoAdapter("NVIDIA GeForce RTX 5060", @"PCI\VEN_10DE&DEV_1234", 8L << 30, 0),
            new RawVideoAdapter("Intel(R) UHD Graphics", @"PCI\VEN_8086&DEV_1", null, 0),
            // 驱动写坏的读数：全 1
            new RawVideoAdapter("Bogus Adapter", @"PCI\VEN_1234&DEV_1", long.MaxValue, null),
            // 老驱动只报 32 位值
            new RawVideoAdapter("Old Card", @"PCI\VEN_5678&DEV_1", null, 2L << 30),
            // 没有描述的条目要跳过
            new RawVideoAdapter("   ", @"PCI\VEN_10DE&DEV_1", 1, null)));

        var snapshot = probe.Probe(Path.Combine(Path.GetTempPath(), "AIRadio.Tests", "probe"));

        Assert.Collection(snapshot.Adapters,
            nvidia =>
            {
                Assert.Equal("NVIDIA GeForce RTX 5060", nvidia.Name);
                Assert.Equal(VideoAdapterVendor.Nvidia, nvidia.Vendor);
                Assert.Equal(8L << 30, nvidia.DedicatedMemoryBytes);
            },
            intel =>
            {
                Assert.Equal(VideoAdapterVendor.Intel, intel.Vendor);
                Assert.Null(intel.DedicatedMemoryBytes);
            },
            bogus =>
            {
                Assert.Equal(VideoAdapterVendor.Other, bogus.Vendor);
                Assert.Null(bogus.DedicatedMemoryBytes);
            },
            old =>
            {
                Assert.Equal(VideoAdapterVendor.Other, old.Vendor);
                Assert.Equal(2L << 30, old.DedicatedMemoryBytes);
            });
        Assert.Equal(32L << 30, snapshot.TotalMemoryBytes);
        Assert.Equal(120L << 30, snapshot.TargetFreeBytes);
        Assert.False(string.IsNullOrEmpty(snapshot.TargetDrive));
    }

    [Fact]
    public void Probe_StillReportsMemoryAndDisk_WhenAdaptersCannotBeRead()
    {
        var probe = CreateProbe(new FakeAdapterSource() { Throw = true });

        var snapshot = probe.Probe(Path.Combine(Path.GetTempPath(), "AIRadio.Tests", "probe"));

        Assert.Empty(snapshot.Adapters);
        Assert.Equal(32L << 30, snapshot.TotalMemoryBytes);
        Assert.Equal(120L << 30, snapshot.TargetFreeBytes);
    }

    [Fact]
    public void Probe_ReportsUnknownDiskSpace_WhenTheDriveCannotBeRead()
    {
        var probe = CreateProbe(
            new FakeAdapterSource(), freeDisk: _ => throw new IOException("drive not ready"));

        var snapshot = probe.Probe(Path.Combine(Path.GetTempPath(), "AIRadio.Tests", "probe"));

        Assert.Equal(0, snapshot.TargetFreeBytes);
    }

    [Fact]
    public void ToInt64_AcceptsEveryRegistryStorageShape()
    {
        Assert.Equal(5, RegistryVideoAdapterSource.ToInt64(5L));
        Assert.Equal(5, RegistryVideoAdapterSource.ToInt64(5));
        Assert.Equal(5, RegistryVideoAdapterSource.ToInt64(5UL));
        Assert.Null(RegistryVideoAdapterSource.ToInt64(null));
        Assert.Null(RegistryVideoAdapterSource.ToInt64("not a number"));
        // 放不进有符号 64 位的值
        Assert.Null(RegistryVideoAdapterSource.ToInt64(ulong.MaxValue));
        // REG_DWORD 2GB（0x80000000）在 .NET 里以负数 int 返回，需按无符号转换；-1（0xFFFFFFFF）视作无效值
        Assert.Equal(2L << 30, RegistryVideoAdapterSource.ToInt64(unchecked((int)0x80000000)));
        Assert.Null(RegistryVideoAdapterSource.ToInt64(-1));
        // REG_BINARY：8 字节小端
        Assert.Equal(0x1_0000_0000L, RegistryVideoAdapterSource.ToInt64(new byte[] { 0, 0, 0, 0, 1, 0, 0, 0 }));
        Assert.Null(RegistryVideoAdapterSource.ToInt64(new byte[] { 1, 2, 3 }));
    }
}

// 结论分档：只断言档位、色调与数字，不断言整句文案（文案随界面语言生成）。
public class LocalRuntimeExpectationTests
{
    private const long Required = 8L << 30;

    private static HardwareSnapshot Snapshot(
        VideoAdapterInfo[] adapters, long memory = 32L << 30, long freeBytes = 120L << 30)
        => new(adapters, memory, "C:", freeBytes);

    private static VideoAdapterInfo Gpu(string name, VideoAdapterVendor vendor, long? vram = null) => new(name, vendor, vram);

    // 厂商用名字而不是枚举：公开测试方法的参数不能是 internal 类型
    [Theory]
    // 硬件标识里的厂商号说了算；NVIDIA 一律独显
    [InlineData("Nvidia", "NVIDIA GeForce RTX 5060", null, true)]
    [InlineData("Nvidia", "NVIDIA GeForce RTX 5060", 8L, true)]
    // AMD：RX / Pro W / Pro / R7、R9 是独显；Radeon(TM) Graphics、Radeon 780M 是核显
    [InlineData("Amd", "AMD Radeon RX 7800 XT", null, true)]
    [InlineData("Amd", "AMD Radeon RX 580", null, true)]
    [InlineData("Amd", "AMD Radeon Pro W7800", null, true)]
    [InlineData("Amd", "AMD Radeon R9 200 Series", null, true)]
    [InlineData("Amd", "AMD Radeon(TM) Graphics", 2L << 30, false)]
    [InlineData("Amd", "AMD Radeon 780M Graphics", 2L << 30, false)]
    // Intel：Arc A/B/Pro 系列是独显，Core Ultra 的 Arc Graphics / 140V 与 UHD / Iris Xe 是核显
    [InlineData("Intel", "Intel(R) Arc(TM) A770 Graphics", null, true)]
    [InlineData("Intel", "Intel(R) Arc(TM) B580 Graphics", null, true)]
    [InlineData("Intel", "Intel(R) Arc(TM) Pro A60 Graphics", null, true)]
    [InlineData("Intel", "Intel(R) Arc(TM) Graphics", 2L << 30, false)]
    [InlineData("Intel", "Intel(R) Arc(TM) 140V GPU", 2L << 30, false)]
    [InlineData("Intel", "Intel(R) UHD Graphics 770", 2L << 30, false)]
    [InlineData("Intel", "Intel(R) Iris(R) Xe Graphics", null, false)]
    // 其它厂商：按显存判断
    [InlineData("Other", "Some Card", 4L << 30, true)]
    [InlineData("Other", "Some Card", 1L << 30, false)]
    [InlineData("Other", "Some Card", null, false)]
    public void IsDiscrete_ClassifiesByVendorIdThenNameThenMemory(
        string vendor, string name, long? vram, bool expected)
    {
        var adapter = new VideoAdapterInfo(name, Enum.Parse<VideoAdapterVendor>(vendor), vram);

        Assert.Equal(expected, LocalRuntimeExpectation.IsDiscrete(adapter));
    }

    [Fact]
    public void Describe_DedicatedGpuWithSixOrMoreGB_IsSmooth()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("NVIDIA GeForce RTX 5060", VideoAdapterVendor.Nvidia, 8L << 30)]), Required);

        Assert.Equal(LocalRuntimeClass.Smooth, verdict.Class);
        Assert.Equal(VerdictTone.Ok, verdict.Tone);
        Assert.Contains("RTX 5060", verdict.GpuLine);
        Assert.Contains("8.0", verdict.GpuLine);
        Assert.Contains("32", verdict.MemoryLine);
        Assert.Contains("C:", verdict.DiskLine);
        Assert.False(verdict.LowMemory);
        Assert.True(verdict.EnoughDiskSpace);
    }

    [Fact]
    public void Describe_DedicatedGpuWithLessVram_IsSlower()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("NVIDIA GeForce RTX 3050", VideoAdapterVendor.Nvidia, 4L << 30)]), Required);

        Assert.Equal(LocalRuntimeClass.Slower, verdict.Class);
        Assert.Equal(VerdictTone.Warning, verdict.Tone);
        Assert.Contains("4.0", verdict.GpuLine);
    }

    [Fact]
    public void Describe_DedicatedGpuWithUnknownVram_IsSlowerAndSaysSo()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("NVIDIA GeForce RTX 4060", VideoAdapterVendor.Nvidia)]), Required);

        Assert.Equal(LocalRuntimeClass.Slower, verdict.Class);
        Assert.Equal(VerdictTone.Warning, verdict.Tone);
        // 读不到显存就不报数字，免得编一个出来
        Assert.DoesNotContain("GB", verdict.GpuLine);
    }

    [Fact]
    public void Describe_OnlyIntegratedGraphics_RunsOnCpu()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("Intel(R) UHD Graphics 770", VideoAdapterVendor.Intel, 1L << 30)]), Required);

        Assert.Equal(LocalRuntimeClass.CpuOnly, verdict.Class);
        Assert.Equal(VerdictTone.Warning, verdict.Tone);
        Assert.Contains("UHD Graphics 770", verdict.GpuLine);
    }

    [Fact]
    public void Describe_NoAdaptersAtAll_RunsOnCpu()
    {
        var verdict = LocalRuntimeExpectation.Describe(Snapshot([]), Required);

        Assert.Equal(LocalRuntimeClass.CpuOnly, verdict.Class);
        Assert.False(string.IsNullOrEmpty(verdict.GpuLine));
        Assert.False(string.IsNullOrEmpty(verdict.Text));
    }

    [Fact]
    public void Describe_PrefersTheBiggestDedicatedGpu()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([
                Gpu("Intel(R) UHD Graphics", VideoAdapterVendor.Intel),
                Gpu("NVIDIA GeForce RTX 4060", VideoAdapterVendor.Nvidia, 8L << 30),
                Gpu("NVIDIA GeForce RTX 3060", VideoAdapterVendor.Nvidia, 12L << 30),
            ]),
            Required);

        Assert.Contains("RTX 3060", verdict.GpuLine);
        Assert.DoesNotContain("RTX 4060", verdict.GpuLine);
        Assert.Equal(LocalRuntimeClass.Smooth, verdict.Class);
    }

    [Fact]
    public void Describe_LowMemory_IsFlaggedWithoutChangingTheGpuClass()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("NVIDIA GeForce RTX 5060", VideoAdapterVendor.Nvidia, 8L << 30)], memory: 7L << 30),
            Required);

        Assert.True(verdict.LowMemory);
        Assert.Equal(LocalRuntimeClass.Smooth, verdict.Class);
        Assert.Equal(VerdictTone.Ok, verdict.Tone);
    }

    [Fact]
    public void Describe_UnknownMemory_IsNotTreatedAsLow()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("NVIDIA GeForce RTX 5060", VideoAdapterVendor.Nvidia, 8L << 30)], memory: 0),
            Required);

        Assert.False(verdict.LowMemory);
    }

    [Fact]
    public void Describe_NotEnoughDiskSpace_IsAnError_WithBothAmounts()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("NVIDIA GeForce RTX 5060", VideoAdapterVendor.Nvidia, 8L << 30)], freeBytes: 3L << 30),
            Required);

        Assert.Equal(VerdictTone.Error, verdict.Tone);
        Assert.False(verdict.EnoughDiskSpace);
        Assert.Contains("3.0", verdict.DiskLine);
        Assert.Contains("8.0", verdict.DiskLine);
    }

    [Fact]
    public void Describe_UnknownDiskSpace_DoesNotBlock()
    {
        var verdict = LocalRuntimeExpectation.Describe(
            Snapshot([Gpu("NVIDIA GeForce RTX 5060", VideoAdapterVendor.Nvidia, 8L << 30)], freeBytes: 0),
            Required);

        Assert.True(verdict.EnoughDiskSpace);
        Assert.NotEqual(VerdictTone.Error, verdict.Tone);
    }

    [Theory]
    // 与 Windows 资源管理器同口径（二进制 GB）；10GB 以内保留一位小数
    [InlineData(0L, "0.0")]
    [InlineData(3_324_173_950L, "3.1")]
    [InlineData(1_742_541_101L, "1.6")]
    [InlineData(10L << 30, "10")]
    [InlineData(32L << 30, "32")]
    [InlineData(120_000_000_000L, "111.8")]
    public void Gb_MatchesTheUnitWindowsExplorerUses(long bytes, string expected)
        => Assert.Equal(expected, LocalRuntimeExpectation.Gb(bytes));
}
