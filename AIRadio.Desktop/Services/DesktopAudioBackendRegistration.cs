using System.Runtime.CompilerServices;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 为桌面端无参构造注册真实的 LibVLC/NAudio 后端。桌面测试在初始化时覆盖该工厂。
/// 生产 DI 容器仍显式注入各接口实现。
/// </summary>
internal static class DesktopAudioBackendRegistration
{
    [ModuleInitializer]
    internal static void EnsureRegistered()
    {
        UiDispatchers.RegisterDefault(AvaloniaUiDispatcher.Instance);
        AudioService.RegisterDefaultPlatformBackend(soundFx => (
            new LibVlcPlaybackEngine(),
            new NaudioTtsOutput(),
            soundFx ?? new RadioSoundFxService(),
            new SpectrumAnalyzer()));
    }
}
