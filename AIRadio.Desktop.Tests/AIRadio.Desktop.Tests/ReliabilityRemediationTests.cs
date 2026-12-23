using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class ReliabilityRemediationTests
{
    [Fact]
    public async Task ResolveSlowAlternativeTrackAsync_OnlyQueriesSlowProviders_AndFastAlternativeLeavesSlowUntouched()
    {
        var fastProvider = new FakeSlowAwareProvider("audius", "Audius", isSlow: false, _ => null);
        var slowSearchCount = 0;
        var slowProvider = new FakeSlowAwareProvider("slow-src", "Slow Source", isSlow: true, query =>
        {
            slowSearchCount++;
            return new OnlineTrack
            {
                Id = "slow-src:dQw4w9WgXcQ",
                Title = "晴天 (Official Music Video)",
                Artist = "周杰伦",
                DurationMs = 269000,
                Source = "Slow Source"
            };
        }, resolvedUrl: "https://203.0.113.42/yt.webm");

        var broker = new MusicSourceBroker(fastProvider, slowProvider)
        {
            RedirectGuard = new PlaybackRedirectGuard(new HttpClient(new StaticOkHandler()))
        };

        var target = new OnlineTrack
        {
            Id = "audius:1001",
            Title = "晴天",
            Artist = "周杰伦",
            DurationMs = 269000,
            Source = "Audius"
        };

        // 快速回退契约不得改变：ResolveAlternativeTrackAsync 绝不触发慢源
        var fastResult = await broker.ResolveAlternativeTrackAsync(target, CancellationToken.None);
        Assert.Null(fastResult);
        Assert.Equal(0, slowSearchCount);

        // 独立慢源后台代理契约：使用慢源、剥离标题修饰并通过安全校验
        var slowResult = await broker.ResolveSlowAlternativeTrackAsync(target, CancellationToken.None);
        Assert.NotNull(slowResult);
        Assert.Equal(1, slowSearchCount);
        Assert.True(slowResult!.FellBack);
        Assert.Equal("slow-src:dQw4w9WgXcQ", slowResult.Track.ToSourceId());
        Assert.Equal("https://203.0.113.42/yt.webm", slowResult.Url);
    }

    [Fact]
    public async Task AudioService_SlowBackgroundRecovery_ResolvesSingleTrack_AndCancelsWhenRequestVersionChanges()
    {
        // 1) 单曲播放快源全失时，后台慢源代理可在请求代次一致下完成恢复并更新轨道
        using var svc1 = new AudioService();
        svc1.AddTracks(new List<Track>
        {
            new() { SourceId = "audius:1", Title = "晴天", Artist = "周杰伦", Duration = TimeSpan.FromSeconds(269) }
        });
        svc1.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(null));
        var slowInvoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        svc1.SetSlowFallbackTrackUrlResolver(async (snapshot, ct) =>
        {
            slowInvoked.TrySetResult();
            await releaseSlow.Task;
            return new TrackUrlResolution(
                "https://203.0.113.55/slow-recovered.mp3",
                "youtube:abc12345678",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Codec: "OPUS",
                BitrateKbps: 128);
        });

        svc1.PlayAtIndex(0);
        await slowInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 超过 PlaybackCallbackReleaseDelay(100ms) 后再返回，验证后台慢源恢复不会被过早 skip/取消
        await Task.Delay(180);
        releaseSlow.SetResult();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && svc1.Playlist[0].SourceId != "youtube:abc12345678")
            await Task.Delay(20);

        Assert.Equal("youtube:abc12345678", svc1.Playlist[0].SourceId);
        Assert.Equal("https://203.0.113.55/slow-recovered.mp3", svc1.Playlist[0].FilePath);

        // 1b) 慢源也返回 null 时仍应触发连续失败记录与下一首调度（不静默停摆）
        using var svcFail = new AudioService();
        svcFail.AddTracks(new List<Track>
        {
            new() { SourceId = "audius:fail", Title = "Fail Song", Artist = "A" }
        });
        svcFail.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(null));
        svcFail.SetSlowFallbackTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(null));
        var noticeTcs = new TaskCompletionSource<PlaybackRecoveryNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var noticeSub = svcFail.PlaybackRecoveryNotices
            .Where(n => n.ConsecutiveFailures > 0)
            .Subscribe(n => noticeTcs.TrySetResult(n));
        svcFail.PlayAtIndex(0);
        var notice = await noticeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(notice.ConsecutiveFailures >= 1);

        // 2) 请求代次隔离：切歌或 Stop 后，即使慢源忽略取消强行晚到返回，也绝不改写旧曲目或劫持新播放
        using var svc2 = new AudioService();
        var trackA = new Track { SourceId = "audius:a", Title = "Song A", Artist = "A" };
        var trackB = new Track { SourceId = "local:b", Title = "Song B", Artist = "B", FilePath = @"C:\nonexistent\b.mp3" };
        svc2.AddTracks(new List<Track> { trackA, trackB });
        svc2.SetTrackUrlResolver((_, _) => Task.FromResult<TrackUrlResolution?>(null));

        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLateResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        svc2.SetSlowFallbackTrackUrlResolver(async (_, ct) =>
        {
            slowStarted.TrySetResult();
            ct.Register(() => slowCancelled.TrySetResult());
            await releaseLateResult.Task;
            // 故意忽略 ct 返回迟到结果，验证 AudioService 请求代次防线
            return new TrackUrlResolution("https://203.0.113.99/late.mp3", "youtube:late0000001");
        });

        svc2.PlayAtIndex(0);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        svc2.Stop(); // 推进 _playRequestId 并取消 _slowRecoveryCts
        await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        releaseLateResult.SetResult();
        await Task.Delay(120);

        Assert.Equal("audius:a", trackA.SourceId);
        Assert.Equal(string.Empty, trackA.FilePath);
    }

    [Fact]
    public async Task DiagnoseSources_RendersPerProviderStatusAndHonorsDisabling()
    {
        var storage = new MemoryStorage();
        var provider = new Mock<IMusicProvider>();
        provider.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("audius", "Audius"));
        provider.Setup(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<OnlineTrack>());

        var broker = new MusicSourceBroker(provider.Object);
        var settingsFile = Path.Combine(Path.GetTempPath(), $"airadio-diag-{Guid.NewGuid():N}.json");
        using var vm = new SettingsViewModel(
            new Mock<ILLMService>().Object,
            storage,
            settingsFile,
            musicSearch: broker);

        try
        {
            AppLanguage.Apply("zh");
            await vm.DiagnoseSourcesCommand.Execute();

            var text = vm.SourceDiagnosticsText;
            Assert.Contains("启用状态：已启用", text);
            Assert.Contains("Audius", text);

            vm.SelectedLanguage = "en";
            Assert.Contains("Enabled: yes", vm.SourceDiagnosticsText);

            // 全部显式停用后，诊断必须报告“已停用”而非回退为全启用
            foreach (var p in vm.MusicProviders)
                p.Enabled = false;
            await vm.DiagnoseSourcesCommand.Execute();
            Assert.Contains("Enabled: no", vm.SourceDiagnosticsText);
        }
        finally
        {
            AppLanguage.Apply("zh");
            try { File.Delete(settingsFile); } catch { }
        }
    }

    private static HttpResponseMessage JsonResponse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class StaticOkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handle(request));
    }

    private sealed class MemoryStorage : Dictionary<string, string>, ISecureStorage
    {
        public Task SaveApiKeyAsync(string serviceName, string apiKey)
        {
            this[serviceName] = apiKey;
            return Task.CompletedTask;
        }

        public Task<string?> GetApiKeyAsync(string serviceName)
            => Task.FromResult(TryGetValue(serviceName, out var value) ? value : null);

        public void DeleteApiKey(string serviceName) => Remove(serviceName);
    }

    private sealed class FakeSlowAwareProvider(
        string id,
        string displayName,
        bool isSlow,
        Func<string, OnlineTrack?> onSearch,
        string? resolvedUrl = null) : IMusicProvider
    {
        public MusicProviderDescriptor Descriptor { get; } = new(
            id,
            displayName,
            IsExperimental: true,
            IsSlowSource: isSlow,
            SearchBudget: isSlow ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(5),
            ResolveBudget: isSlow ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(5));

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken cancellationToken)
        {
            var list = new List<OnlineTrack>();
            if (onSearch(keyword) is { } track)
                list.Add(track);
            return Task.FromResult(list);
        }

        public Task<MediaResolutionResult> ResolveAsync(
            ProviderTrackRef track,
            IReadOnlyDictionary<string, string>? providerMetadata,
            CancellationToken cancellationToken)
        {
            if (resolvedUrl == null)
                return Task.FromResult(MediaResolutionResult.Failed(Descriptor.Id, PlaybackFailureKind.NotFound));
            var headers = PlaybackHeaderProfiles.TryGet(Descriptor.Id, out var profile) ? profile : null;
            return Task.FromResult(MediaResolutionResult.Playable(
                new ResolvedMedia(track, new Uri(resolvedUrl), Headers: headers)));
        }
    }
}
