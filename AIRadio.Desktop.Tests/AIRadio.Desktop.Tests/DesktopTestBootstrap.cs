using System.Globalization;
using System.Runtime.CompilerServices;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

internal static class DesktopTestBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        DesktopAudioBackendRegistration.EnsureRegistered();
        // 桌面测试固定按英文（美国）的区域格式运行，与 CI 相同。倍速、音质这类文案里的数字跟着系统区域格式走，
        // 用例里写的是「1.0x」「44.1 kHz」：它们盯的是文案的位数，不该跟着开发机的区域设置变红
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("en-US");
    }
}

public sealed class DesktopTestBootstrapTests
{
    [Fact]
    public void TestsRunInTheUnitedStatesNumberFormat()
    {
        Assert.Equal("en-US", CultureInfo.CurrentCulture.Name);
        Assert.Equal("1.0x", 1.0f.ToString("0.0", CultureInfo.CurrentCulture) + "x");
    }
}
