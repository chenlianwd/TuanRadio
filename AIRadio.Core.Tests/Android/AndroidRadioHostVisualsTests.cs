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
