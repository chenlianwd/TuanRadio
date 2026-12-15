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
        // 只覆盖测试进程的默认后端，保留用例显式注入的音效替身。
        AudioService.RegisterDefaultPlatformBackend(soundFx => (
            new NullPlaybackEngine(),
            new NullTtsOutput(),
            soundFx ?? new NullRadioSoundFxService(),
            new NullSpectrumSource()));

        // 桌面测试固定按英文（美国）的区域格式运行，与 CI 相同。倍速、音质这类文案里的数字跟着系统区域格式走，
        // 用例里写的是「1.0x」「44.1 kHz」：它们盯的是文案的位数，不该跟着开发机的区域设置变红
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("en-US");
    }

    // 保留真实的音轨解析和播放结束事件，解码结果交给 LibVLC 的虚拟输出。
    internal static AudioService CreateMediaPlayer() =>
        new(new LibVlcPlaybackEngine("--aout=dummy"), new NullTtsOutput());

    // 仅用于空语音测试，解码在创建播放设备前就会失败。
    internal static AudioService CreateTtsDecoder() =>
        new(new NullPlaybackEngine(), new NaudioTtsOutput());
}

public sealed class DesktopTestBootstrapTests
{
    [Fact]
    public void DefaultAudioServiceAndTtsDecoder_StartWithRadioEffectsDisabled()
    {
        using var audio = new AudioService();
        using var tts = DesktopTestBootstrap.CreateTtsDecoder();
        Assert.False(audio.IsRadioSoundFxEnabled);
        Assert.False(tts.IsRadioSoundFxEnabled);
    }

    [Fact]
    public void TestsRunInTheUnitedStatesNumberFormat()
    {
        Assert.Equal("en-US", CultureInfo.CurrentCulture.Name);
        Assert.Equal("1.0x", 1.0f.ToString("0.0", CultureInfo.CurrentCulture) + "x");
    }
}
