using System.Runtime.CompilerServices;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 注册 Windows 桌面端默认音频后端工厂，使旧有无参构造（含桌面端测试）无缝获得真实 LibVLC/NAudio 管线。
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
