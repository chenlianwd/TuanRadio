using System.Net;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests.Android;

// 设置页「真实频谱」开关背后的宿主入口：启动时按设置落到频谱源上，切换后立即生效并记住
public sealed class AndroidRadioHostVisualsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-Visuals-");
    private readonly HttpClient _client = new(new NotFoundHandler());

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private AndroidRadioHost Create() => new(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);

    private static string SettingsFile(string dir) => Path.Combine(dir, "android-settings.json");

    [Fact]
    public async Task RealSpectrum_OnByDefault_ToggleAppliesAtOnceAndPersists()
    {
        using (var host = Create())
        {
            await host.Ready;
            Assert.True(host.Spectrum.Enabled);

            await host.SetRealSpectrumEnabledAsync(false);
            Assert.False(host.Spectrum.Enabled);
            Assert.False(host.SettingsStore.Current.RealSpectrumEnabled);
        }

        using var again = Create();
        await again.Ready;
        Assert.False(again.Spectrum.Enabled);
    }

    [Fact]
    public async Task RealSpectrum_SavedAsOff_IsOffRightAfterStartup()
    {
        // 设置页之外（比如旧版本留下的文件）写着关：启动读完设置就得是关的
        await File.WriteAllTextAsync(SettingsFile(_dir.FullName), """{"realSpectrumEnabled": false}""");

        using var host = Create();
        await host.Ready;

        Assert.False(host.Spectrum.Enabled);
    }

    [Fact]
    public async Task RealSpectrum_Off_StopsServingBands()
    {
        using var host = Create();
        await host.Ready;
        var input = host.Spectrum.CreateInput();
        var bands = new float[SpectrumFft.BandCount];
        Assert.False(host.Spectrum.TryCopyBands(bands));

        // 1024 个采样的静音，正好凑满一次 FFT
        input.Push(new byte[SpectrumFft.FftSize * 2], 1, PcmSampleFormat.Int16Bit);
        Assert.True(host.Spectrum.TryCopyBands(bands));

        await host.SetRealSpectrumEnabledAsync(false);
        Assert.False(host.Spectrum.TryCopyBands(bands));
    }

    [Fact]
    public void SpectrumStyles_ExcludesVuAndCrt_AndNormalizesLegacyValues()
    {
        Assert.Equal(7, AndroidSpectrumStyles.All.Length);
        Assert.DoesNotContain("vu", AndroidSpectrumStyles.All);
        Assert.DoesNotContain("crt", AndroidSpectrumStyles.All);
        Assert.Equal("bars", AndroidSpectrumStyles.Normalize("vu"));
        Assert.Equal("bars", AndroidSpectrumStyles.Normalize("crt"));
        Assert.Equal("aurora", AndroidSpectrumStyles.Normalize("vu", AndroidSpectrumStyles.DefaultWinter));
        Assert.Equal("vfd", AndroidSpectrumStyles.Normalize("VFD"));
    }

    [Theory]
    [InlineData("vu", "blue", "bars")]
    [InlineData("crt", "blue", "bars")]
    [InlineData("vu", "winter", "aurora")]
    [InlineData("crt", "winter", "aurora")]
    public async Task LegacyRemovedSpectrumStyle_MigratesOnStartup(string savedStyle, string palette, string expected)
    {
        await File.WriteAllTextAsync(
            SettingsFile(_dir.FullName),
            $$"""{"version": 2, "accentPalette": "{{palette}}", "spectrumStyle": "{{savedStyle}}"}""");

        using var host = Create();
        await host.Ready;

        Assert.Equal(expected, host.SettingsStore.Current.SpectrumStyle);
    }

    [Fact]
    public async Task WinterTheme_SwitchesToAuroraByDefault_AndRestoresRegularSpectrumOnSwitchBack()
    {
        using (var host = Create())
        {
            await host.Ready;
            await host.UpdateAppearanceAsync(spectrumStyle: "wave");
            Assert.Equal("wave", host.SettingsStore.Current.SpectrumStyle);

            // 切入冬日圣诞：自动切到低干扰极光微澜，保留常规主题的 wave
            await host.UpdateAppearanceAsync(accentPalette: "winter");
            Assert.Equal("winter", host.SettingsStore.Current.AccentPalette);
            Assert.Equal("aurora", host.SettingsStore.Current.SpectrumStyle);
            Assert.Equal("wave", host.SettingsStore.Current.RegularSpectrumStyle);

            // 在冬日圣诞内改成星点粒子，切回其他主题后恢复原 wave
            await host.UpdateAppearanceAsync(spectrumStyle: "particles");
            await host.UpdateAppearanceAsync(accentPalette: "blue");
            Assert.Equal("wave", host.SettingsStore.Current.SpectrumStyle);
            Assert.Equal("particles", host.SettingsStore.Current.WinterSpectrumStyle);
        }

        // 重启后再切回冬日圣诞：记忆上次冬日偏好 particles
        using var again = Create();
        await again.Ready;
        await again.UpdateAppearanceAsync(accentPalette: "winter");
        Assert.Equal("particles", again.SettingsStore.Current.SpectrumStyle);
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class MemoryStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _data = [];
        public Task<string?> GetApiKeyAsync(string service) => Task.FromResult(_data.GetValueOrDefault(service));
        public Task SaveApiKeyAsync(string service, string value)
        {
            _data[service] = value;
            return Task.CompletedTask;
        }
        public void DeleteApiKey(string service) => _data.Remove(service);
    }
}
