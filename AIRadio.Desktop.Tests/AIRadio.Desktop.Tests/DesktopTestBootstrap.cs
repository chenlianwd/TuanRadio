using System.Runtime.CompilerServices;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

internal static class DesktopTestBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        DesktopAudioBackendRegistration.EnsureRegistered();
    }
}
