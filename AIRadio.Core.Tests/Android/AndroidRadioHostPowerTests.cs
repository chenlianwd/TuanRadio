using System.Net;
using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests.Android;

// 后台播放引导背后的宿主入口：什么时候亮横幅、关掉提醒后记住、回到前台重新对、打开设置页走平台那一步
public sealed class AndroidRadioHostPowerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-Power-");
    private readonly HttpClient _client = new(new NotFoundHandler());

    public void Dispose()
    {
        _client.Dispose();
        _dir.Delete(true);
    }

    private AndroidRadioHost Create() => new(new FixedAppPaths(_dir.FullName), new MemoryStorage(), _client);

    private static BackgroundPlaybackState State(
        bool powerSave = false, bool exempt = false, string manufacturer = "Meizu")
        => new(powerSave, exempt, manufacturer);

    [Fact]
    public async Task WithoutASystemProbe_NothingIsRestricted()
    {
        using var host = Create();
        await host.Ready;

        Assert.Equal(BackgroundPlaybackVerdict.Unrestricted, host.BackgroundPlaybackVerdict);
        Assert.False(host.ShowBackgroundPlaybackBanner);
        Assert.False(host.HasAutostartPage);
    }

    [Fact]
    public async Task RestrictedPhone_ShowsTheBanner_UntilDismissed_AndRemembersIt()
    {
        using (var host = Create())
        {
            await host.Ready;
            host.BackgroundPlaybackProbe = () => State();

            host.RefreshBackgroundPlaybackState();

            Assert.Equal(BackgroundPlaybackVerdict.VendorRestriction, host.BackgroundPlaybackVerdict);
            Assert.True(host.ShowBackgroundPlaybackBanner);
            Assert.True(host.HasAutostartPage);

            await host.DismissBackgroundPlaybackNoticeAsync();
            Assert.False(host.ShowBackgroundPlaybackBanner);
            // 结论本身不变：设置页照样看得到这台手机受限
            Assert.Equal(BackgroundPlaybackVerdict.VendorRestriction, host.BackgroundPlaybackVerdict);
        }

        // 重启：提醒还是关着的
        using var again = Create();
        await again.Ready;
        again.BackgroundPlaybackProbe = () => State();
        again.RefreshBackgroundPlaybackState();

        Assert.Equal(BackgroundPlaybackVerdict.VendorRestriction, again.BackgroundPlaybackVerdict);
        Assert.False(again.ShowBackgroundPlaybackBanner);

        await again.RestoreBackgroundPlaybackNoticeAsync();
        Assert.True(again.ShowBackgroundPlaybackBanner);
    }

    [Fact]
    public async Task Refresh_PicksUpWhitelistingAndPowerSave()
    {
        using var host = Create();
        await host.Ready;
        var state = State();
        host.BackgroundPlaybackProbe = () => state;

        host.RefreshBackgroundPlaybackState();
        Assert.Equal(BackgroundPlaybackVerdict.VendorRestriction, host.BackgroundPlaybackVerdict);

        // 用户去系统设置里进了白名单
        state = State(exempt: true);
        host.RefreshBackgroundPlaybackState();
        Assert.Equal(BackgroundPlaybackVerdict.Unrestricted, host.BackgroundPlaybackVerdict);
        Assert.False(host.ShowBackgroundPlaybackBanner);

        // 又开了省电模式、但还在白名单里：不提醒
        state = State(powerSave: true, exempt: true);
        host.RefreshBackgroundPlaybackState();
        Assert.Equal(BackgroundPlaybackVerdict.Unrestricted, host.BackgroundPlaybackVerdict);

        // 被移出白名单，省电模式还开着
        state = State(powerSave: true);
        host.RefreshBackgroundPlaybackState();
        Assert.Equal(BackgroundPlaybackVerdict.PowerSave, host.BackgroundPlaybackVerdict);
        Assert.True(host.ShowBackgroundPlaybackBanner);
    }

    [Fact]
    public async Task Refresh_RemembersTheVendorForTheAutostartEntry()
    {
        using var host = Create();
        await host.Ready;
        var state = State(manufacturer: "Google");
        host.BackgroundPlaybackProbe = () => state;

        host.RefreshBackgroundPlaybackState();
        Assert.Equal("Google", host.BackgroundPlaybackManufacturer);
        Assert.False(host.HasAutostartPage);

        state = State(manufacturer: "vivo");
        host.RefreshBackgroundPlaybackState();
        Assert.True(host.HasAutostartPage);

        // 换成另一家一样会清后台、但没有已知入口的厂商：结论没变，入口要跟着变
        state = State(manufacturer: "nubia");
        host.RefreshBackgroundPlaybackState();
        Assert.Equal(BackgroundPlaybackVerdict.VendorRestriction, host.BackgroundPlaybackVerdict);
        Assert.False(host.HasAutostartPage);
    }

    [Fact]
    public async Task FailingProbe_KeepsThePreviousVerdict()
    {
        using var host = Create();
        await host.Ready;
        host.BackgroundPlaybackProbe = () => State();

        host.RefreshBackgroundPlaybackState();
        host.BackgroundPlaybackProbe = () => throw new InvalidOperationException();
        host.RefreshBackgroundPlaybackState();

        Assert.Equal(BackgroundPlaybackVerdict.VendorRestriction, host.BackgroundPlaybackVerdict);
    }

    [Fact]
    public async Task OpeningAPage_GoesThroughThePlatformHook()
    {
        using var host = Create();
        await host.Ready;
        Assert.False(host.TryOpenBackgroundPlaybackPage(BackgroundPlaybackPage.AppDetails));   // 没接平台：打不开

        BackgroundPlaybackPage? opened = null;
        host.BackgroundPlaybackOpener = page =>
        {
            opened = page;
            return page == BackgroundPlaybackPage.BatteryOptimizationRequest;
        };

        Assert.True(host.TryOpenBackgroundPlaybackPage(BackgroundPlaybackPage.BatteryOptimizationRequest));
        Assert.Equal(BackgroundPlaybackPage.BatteryOptimizationRequest, opened);
        Assert.False(host.TryOpenBackgroundPlaybackPage(BackgroundPlaybackPage.Autostart));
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
