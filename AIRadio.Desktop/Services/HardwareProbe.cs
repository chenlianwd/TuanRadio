using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Serilog;

namespace AIRadio.Desktop.Services;

internal enum VideoAdapterVendor { Nvidia, Amd, Intel, Other }

/// <summary>一块显卡。专用显存读不到时为 null（核显通常不报）。</summary>
internal sealed record VideoAdapterInfo(string Name, VideoAdapterVendor Vendor, long? DedicatedMemoryBytes);

/// <summary>硬件快照：显卡列表、内存、目标目录所在盘的可用空间。读不到的项为 0 或 null。</summary>
internal sealed record HardwareSnapshot(
    IReadOnlyList<VideoAdapterInfo> Adapters,
    long TotalMemoryBytes,
    string? TargetDrive,
    long TargetFreeBytes);

internal interface IHardwareProbe
{
    HardwareSnapshot Probe(string targetDirectory);
}

/// <summary>注册表里一块显示适配器的原始值。</summary>
internal sealed record RawVideoAdapter(
    string DriverDesc,
    string MatchingDeviceId,
    long? QwMemorySize,
    long? DwordMemorySize);

/// <summary>显卡枚举的接缝：生产读注册表，测试给假数据。</summary>
internal interface IVideoAdapterSource
{
    IReadOnlyList<RawVideoAdapter> GetAdapters();
}

internal sealed class HardwareProbe(
    IVideoAdapterSource adapters,
    Func<long> totalMemoryBytes,
    Func<string, long> freeDiskBytes) : IHardwareProbe
{
    public HardwareSnapshot Probe(string targetDirectory)
    {
        var list = new List<VideoAdapterInfo>();
        try
        {
            foreach (var raw in adapters.GetAdapters())
            {
                if (string.IsNullOrWhiteSpace(raw.DriverDesc))
                    continue;
                var memory = Plausible(raw.QwMemorySize) ?? Plausible(raw.DwordMemorySize);
                list.Add(new VideoAdapterInfo(
                    raw.DriverDesc.Trim(),
                    VendorOf(raw.MatchingDeviceId),
                    memory));
            }
        }
        catch (Exception ex)
        {
            // 硬件检测只为如实告知，任何一步失败都不该挡住部署
            Log.Debug(ex, "Could not enumerate video adapters");
        }

        long memoryBytes = 0;
        try { memoryBytes = totalMemoryBytes(); }
        catch (Exception ex) { Log.Debug(ex, "Could not read total memory"); }

        string? drive = null;
        long freeBytes = 0;
        try
        {
            var fullPath = Path.GetFullPath(targetDirectory);
            drive = Path.GetPathRoot(fullPath)?.TrimEnd('\\');
            freeBytes = freeDiskBytes(fullPath);
        }
        catch (Exception ex) { Log.Debug(ex, "Could not read free disk space for {Dir}", targetDirectory); }

        return new HardwareSnapshot(list, memoryBytes, drive, freeBytes);
    }

    // 显存超过 64GB 的读数多半是驱动写的垃圾值（例如全 1）
    private const long MaxPlausibleVideoMemory = 64L << 30;

    private static long? Plausible(long? bytes)
        => bytes is > 0 and < MaxPlausibleVideoMemory ? bytes : null;

    // 显卡厂商：硬件标识里的 PCI 厂商号比名称可靠
    private static VideoAdapterVendor VendorOf(string matchingDeviceId)
    {
        if (string.IsNullOrEmpty(matchingDeviceId))
            return VideoAdapterVendor.Other;
        if (matchingDeviceId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
            return VideoAdapterVendor.Nvidia;
        if (matchingDeviceId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase))
            return VideoAdapterVendor.Amd;
        if (matchingDeviceId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase))
            return VideoAdapterVendor.Intel;
        return VideoAdapterVendor.Other;
    }
}

/// <summary>读注册表里「显示适配器」类键下的各块显卡。</summary>
internal sealed class RegistryVideoAdapterSource : IVideoAdapterSource
{
    private const string AdapterClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string VideoMemoryValue = @"HardwareInformation.qwMemorySize";
    private const string LegacyVideoMemoryValue = @"HardwareInformation.MemorySize";

    public IReadOnlyList<RawVideoAdapter> GetAdapters()
    {
        var result = new List<RawVideoAdapter>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(AdapterClassKey);
            if (key == null)
                return result;
            foreach (var name in key.GetSubKeyNames())
            {
                if (name.Length != 4 || !name.All(char.IsDigit))
                    continue;
                using var adapter = key.OpenSubKey(name);
                if (adapter?.GetValue("DriverDesc") is not string description ||
                    string.IsNullOrWhiteSpace(description))
                    continue;
                result.Add(new RawVideoAdapter(
                    description,
                    adapter.GetValue("MatchingDeviceId") as string ?? string.Empty,
                    ToInt64(adapter.GetValue(VideoMemoryValue)),
                    ToInt64(adapter.GetValue(LegacyVideoMemoryValue))));
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not read display adapters from the registry");
        }
        return result;
    }

    // 注册表值可能是 long、int、ulong，个别驱动存成 REG_BINARY（8 字节小端）。
    // REG_DWORD 在 Windows 里是无符号 32 位，.NET 读出来是带符号 int：2GB（0x80000000）及以上
    // 若直接扩成 long 会变负数，需按无符号转换；全 1（-1 / 0xFFFFFFFF）视作驱动无效值丢弃
    internal static long? ToInt64(object? value) => value switch
    {
        null => null,
        long v => v,
        int v => v == -1 ? null : (long)(uint)v,
        ulong v => v <= long.MaxValue ? (long)v : null,
        byte[] { Length: 8 } bytes => BitConverter.ToInt64(bytes, 0),
        _ => null,
    };
}

internal static class HardwareProbeDefaults
{
    /// <summary>生产组装：真实注册表、系统内存、目标盘可用空间。</summary>
    public static IHardwareProbe Create()
        => new HardwareProbe(
            new RegistryVideoAdapterSource(),
            () => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            fullPath => new DriveInfo(Path.GetPathRoot(fullPath)!).AvailableFreeSpace);
}

internal enum LocalRuntimeClass
{
    /// <summary>独立显卡，显存充足。</summary>
    Smooth,
    /// <summary>有独立显卡但显存偏小或读不到。</summary>
    Slower,
    /// <summary>只能靠 CPU。</summary>
    CpuOnly,
}

internal enum VerdictTone { Ok, Warning, Error }

/// <summary>硬件如实告知的全部文案：三行摘要加一句结论。</summary>
internal sealed record LocalRuntimeVerdict(
    LocalRuntimeClass Class,
    VerdictTone Tone,
    string GpuLine,
    string MemoryLine,
    string DiskLine,
    string Text,
    bool LowMemory,
    bool EnoughDiskSpace);

/// <summary>把硬件快照翻译成给用户看的摘要与结论。纯函数，文案随调用时的界面语言生成。</summary>
internal static class LocalRuntimeExpectation
{
    private const long SmoothVramBytes = 6L << 30;
    private const long LowMemoryBytes = 8L << 30;
    private static readonly Regex AmdDiscretePattern = new(
        @"(?:^|\s)RX\s*\d|Pro W|Radeon Pro|Pro Duo|(?:^|\s)R[79]\s\d",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));
    // Intel 独显带系列型号（Arc A770 / Arc B580 / Arc Pro）；
    // Core Ultra / Lunar Lake 核显叫 "Intel(R) Arc(TM) Graphics" 或 "Arc(TM) 140V GPU"，不带系列字母
    private static readonly Regex IntelDiscretePattern = new(
        @"\bArc(?:\(TM\)|™)?\s+(?:[A-Z]\d|Pro\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    public static bool IsDiscrete(VideoAdapterInfo adapter)
    {
        switch (adapter.Vendor)
        {
            case VideoAdapterVendor.Nvidia:
                return true;
            case VideoAdapterVendor.Amd:
                // 核显叫 Radeon 780M / Radeon(TM) Graphics，独显叫 Radeon RX 7800 XT / Radeon Pro W……
                return AmdDiscretePattern.IsMatch(adapter.Name);
            case VideoAdapterVendor.Intel:
                // 核显叫 UHD / Iris Xe / Arc Graphics / Arc 140V，独显叫 Arc A770 / B580 / Pro
                return IntelDiscretePattern.IsMatch(adapter.Name);
            default:
                return adapter.DedicatedMemoryBytes >= 2L << 30;
        }
    }

    public static LocalRuntimeVerdict Describe(HardwareSnapshot snapshot, long requiredFreeBytes)
    {
        var discrete = snapshot.Adapters
            .Where(IsDiscrete)
            .OrderByDescending(adapter => adapter.DedicatedMemoryBytes ?? 0)
            .ToList();
        var integrated = snapshot.Adapters
            .Where(adapter => !IsDiscrete(adapter))
            .OrderByDescending(adapter => adapter.DedicatedMemoryBytes ?? 0)
            .ToList();

        LocalRuntimeClass @class;
        VerdictTone tone;
        string text;
        string gpuLine;
        if (discrete.FirstOrDefault() is { } gpu)
        {
            gpuLine = gpu.DedicatedMemoryBytes is { } vram
                ? AppLanguage.T(
                    $"显卡：{gpu.Name}（独立显卡，专用显存约 {Gb(vram)} GB）",
                    $"GPU: {gpu.Name} (dedicated, about {Gb(vram)} GB of video memory)")
                : AppLanguage.T(
                    $"显卡：{gpu.Name}（独立显卡，读不到显存大小）",
                    $"GPU: {gpu.Name} (dedicated, video memory size unknown)");
            if (gpu.DedicatedMemoryBytes is { } known && known >= SmoothVramBytes)
            {
                @class = LocalRuntimeClass.Smooth;
                tone = VerdictTone.Ok;
                text = AppLanguage.T("可以流畅运行。", "Should run smoothly.");
            }
            else if (gpu.DedicatedMemoryBytes is { })
            {
                @class = LocalRuntimeClass.Slower;
                tone = VerdictTone.Warning;
                text = AppLanguage.T("可以运行，回复会慢一些。", "Should work, but replies will be slower.");
            }
            else
            {
                @class = LocalRuntimeClass.Slower;
                tone = VerdictTone.Warning;
                text = AppLanguage.T(
                    "一般可以运行；如果回复很慢，建议改用云端方案。",
                    "Should generally work; if replies are slow, consider the cloud option instead.");
            }
        }
        else
        {
            gpuLine = integrated.FirstOrDefault() is { } iGpu
                ? AppLanguage.T($"显卡：{iGpu.Name}（集成显卡）", $"GPU: {iGpu.Name} (integrated)")
                : AppLanguage.T("未检测到显卡", "No GPU detected");
            @class = LocalRuntimeClass.CpuOnly;
            tone = VerdictTone.Warning;
            text = AppLanguage.T(
                "没有检测到独立显卡，将由 CPU 运行：AI 回复可能要十几秒到几十秒，开场的欢迎语基本来不及生成。建议改用云端免费方案。",
                "No dedicated GPU was detected, so the model will run on the CPU: AI replies may take a dozen to several dozen seconds, and the opening line will usually not be ready in time. The free cloud option is recommended instead.");
        }

        var lowMemory = snapshot.TotalMemoryBytes > 0 && snapshot.TotalMemoryBytes < LowMemoryBytes;
        if (lowMemory)
            text += " " + AppLanguage.T(
                $"内存约 {Gb(snapshot.TotalMemoryBytes)} GB，偏小，本地运行时播放器可能卡顿。",
                $"About {Gb(snapshot.TotalMemoryBytes)} GB of RAM is on the low side; the player may stutter while the model runs.");

        // 读不到可用空间时不拦：宁可放行后在写入时失败，也不因为一个读数把路堵死
        var enoughDisk = snapshot.TargetFreeBytes <= 0 || snapshot.TargetFreeBytes >= requiredFreeBytes;
        string diskLine;
        if (snapshot.TargetDrive is not { } drive || snapshot.TargetFreeBytes <= 0)
        {
            diskLine = AppLanguage.T("读不到磁盘可用空间", "Could not read free disk space");
        }
        else if (enoughDisk)
        {
            diskLine = AppLanguage.T(
                $"{drive} 盘可用约 {Gb(snapshot.TargetFreeBytes)} GB",
                $"{drive} has about {Gb(snapshot.TargetFreeBytes)} GB free");
        }
        else
        {
            diskLine = AppLanguage.T(
                $"{drive} 盘可用约 {Gb(snapshot.TargetFreeBytes)} GB，至少需要 {Gb(requiredFreeBytes)} GB",
                $"{drive} has about {Gb(snapshot.TargetFreeBytes)} GB free; at least {Gb(requiredFreeBytes)} GB is required");
            tone = VerdictTone.Error;
            text = AppLanguage.T("磁盘空间不足，暂时无法部署。", "Not enough disk space to set this up right now.");
        }

        var memoryLine = snapshot.TotalMemoryBytes > 0
            ? AppLanguage.T($"内存约 {Gb(snapshot.TotalMemoryBytes)} GB", $"RAM: about {Gb(snapshot.TotalMemoryBytes)} GB")
            : AppLanguage.T("读不到内存大小", "Could not read RAM size");

        return new LocalRuntimeVerdict(@class, tone, gpuLine, memoryLine, diskLine, text, lowMemory, enoughDisk);
    }

    /// <summary>字节数转 GB：10GB 以内保留一位小数（3.3、5.7），10GB 及以上省略末尾的 .0（10、32、111.8）。</summary>
    public static string Gb(long bytes)
    {
        var gigabytes = bytes / 1024d / 1024 / 1024;
        return gigabytes.ToString(gigabytes < 10 ? "0.0" : "0.#", CultureInfo.InvariantCulture);
    }
}
