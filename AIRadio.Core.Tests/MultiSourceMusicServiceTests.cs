using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class MultiSourceMusicServiceTests
{
    [Fact]
    public async Task SearchAsync_CancellationStopsPrimaryRequest()
    {
        var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new DelegateHandler(async (_, cancellationToken) =>
        {
            requestStarted.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var service = new MusicSourceBroker(client);
        using var cancellation = new CancellationTokenSource();

        var searchTask = service.SearchAsync("测试", 5, cancellation.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => searchTask);
    }

    [Fact]
    public async Task GetPlayUrlAsync_UsesMetadataFallbackWhenPreferredSourceHasNoUrl()
    {
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/song/url", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"code\":200,\"data\":[{\"url\":null}]}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            });
        }));
        var service = new MusicSourceBroker(client, new FallbackMusicService());
        var track = new OnlineTrack
        {
            Id = "netease:123",
            Title = "测试歌曲",
            Artist = "测试歌手"
        };

        var url = await service.GetPlayUrlAsync(
            track,
            CancellationToken.None);

        Assert.Equal("https://203.0.113.1/test.mp3", url);
        Assert.Equal("fallback:456", track.Id);
    }

    [Fact]
    public async Task GetPlayUrlAsync_DoesNotWaitForLowerPriorityHangingFallback()
    {
        var lowerPriority = new CancellationTrackingMusicService();
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var service = new MusicSourceBroker(
            client,
            new FallbackMusicService(),
            lowerPriority);
        // 本测试守护"低优先级挂起源不得拖慢可用候选"的解析时序，与重定向探测无关：
        // 注入即时 200 的探测客户端，避免默认探测对不可达的 TEST-NET 地址消耗 2s 预算
        service.RedirectGuard = new PlaybackRedirectGuard(new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))));
        var track = new OnlineTrack
        {
            Id = "unknown:1",
            Title = "测试歌曲",
            Artist = "测试歌手"
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var url = await service.GetPlayUrlAsync(track, CancellationToken.None);
        stopwatch.Stop();

        Assert.Equal("https://203.0.113.1/test.mp3", url);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Lower-priority hanging source delayed a playable candidate (elapsed {stopwatch.Elapsed})");
        Assert.Equal(1, lowerPriority.SearchCount);
        // 3s：验证"取消最终传播到挂起源"（无泄漏），非速度；Broker/适配器/策略多层异步跃点
        // 在并行测试负载下传播偏慢，1s 会偶发超时（响应速度已由上方 elapsed 断言单独守护）
        await lowerPriority.Canceled.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task GetPlayUrlAsync_TreatsNeteaseTrialStreamAsUnavailable()
    {
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/song/url", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"code\":200,\"data\":[{\"url\":\"https://203.0.113.2/30s.mp3\",\"freeTrialInfo\":{\"start\":0,\"end\":30},\"freeTrialPrivilege\":{\"listenType\":5,\"cannotListenReason\":1}}]}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            });
        }));
        var service = new MusicSourceBroker(client, new FallbackMusicService());
        var track = new OnlineTrack
        {
            Id = "netease:123",
            Title = "测试歌曲",
            Artist = "测试歌手"
        };

        var url = await service.GetPlayUrlAsync(track, CancellationToken.None);

        Assert.Equal("https://203.0.113.1/test.mp3", url);
        Assert.Equal("fallback:456", track.Id);
    }

    [Fact]
    public async Task GetPlayUrlAsync_KeepsNeteaseFullStream()
    {
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            var body = url.Contains("/song/url", StringComparison.Ordinal)
                ? "{\"code\":200,\"data\":[{\"url\":\"https://203.0.113.3/full.mp3\",\"freeTrialInfo\":null,\"freeTrialPrivilege\":{\"listenType\":0,\"cannotListenReason\":0}}]}"
                : "{\"code\":0}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }));
        var service = new MusicSourceBroker(client, new FallbackMusicService());
        var track = new OnlineTrack
        {
            Id = "netease:123",
            Title = "测试歌曲",
            Artist = "测试歌手"
        };

        var url = await service.GetPlayUrlAsync(track, CancellationToken.None);

        Assert.Equal("https://203.0.113.3/full.mp3", url);
        Assert.Equal("netease:123", track.Id);
    }

    [Fact]
    public async Task GetAlternativePlayUrlAsync_SkipsCurrentSource()
    {
        var preferredPlayRequests = 0;
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/song/url", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref preferredPlayRequests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"code\":200,\"data\":[{\"url\":\"https://203.0.113.3/test.mp3\"}]}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            });
        }));
        var service = new MusicSourceBroker(client, new FallbackMusicService());
        var track = new OnlineTrack
        {
            Id = "netease:123",
            Title = "测试歌曲",
            Artist = "测试歌手"
        };

        var url = await service.GetAlternativePlayUrlAsync(track, CancellationToken.None);

        Assert.Equal("https://203.0.113.1/test.mp3", url);
        Assert.Equal("fallback:456", track.Id);
        Assert.Equal(0, preferredPlayRequests);
    }

    [Fact]
    public async Task GetPlayUrlAsync_CallerCancellationStopsLegacySourceThatIgnoresToken()
    {
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var service = new MusicSourceBroker(
            client,
            new IgnoringCancellationMusicService());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetPlayUrlAsync("ignoringcancellation:123", cancellation.Token));
    }

    [Fact]
    public async Task SearchAsync_AnnotatesPrimaryReportWhenTopResultsAreTrialOnly()
    {
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/song/url", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"code\":200,\"data\":[{\"url\":\"https://203.0.113.2/30s.mp3\",\"freeTrialInfo\":{\"start\":0,\"end\":30},\"freeTrialPrivilege\":{\"listenType\":5,\"cannotListenReason\":1}}]}")
                });
            }

            if (url.Contains("/search?", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"code\":200,\"result\":{\"songs\":[{\"id\":123,\"name\":\"测试歌曲\",\"artists\":[{\"name\":\"测试歌手\"}],\"album\":{\"name\":\"测试专辑\"},\"duration\":100000}]}}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            });
        }));
        var service = new MusicSourceBroker(client);

        await service.SearchAsync("测试", 5, CancellationToken.None);

        var primary = service.LastSearchReport.Single(s => s.Name == "网易云音乐");
        Assert.Equal("ok", primary.Status);
        Assert.Equal(1, primary.Count);
        Assert.Equal("试听或失效片段，已过滤", primary.Note);
    }

    [Fact]
    public async Task GetAlternativePlayUrlAsync_BoundedByOverallDeadlineWhenSourcesHang()
    {
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        // 内置快速源立即空结果；3 个挂起源各吃满逐源预算。
        // 无整体 deadline 时串行累计 15s+；有 8s deadline 时第二个挂起源只能吃剩余预算
        var service = new MusicSourceBroker(
            client,
            new HangingMusicService(),
            new HangingMusicService(),
            new HangingMusicService());
        var track = new OnlineTrack
        {
            Id = "hanging:1",
            Title = "测试歌曲",
            Artist = "测试歌手"
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var url = await service.GetAlternativePlayUrlAsync(track, CancellationToken.None);
        stopwatch.Stop();

        Assert.Null(url);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Overall deadline did not bound hanging sources (elapsed {stopwatch.Elapsed})");
    }

    [Fact]
    public async Task SearchAsync_SlowSourceUsesIndependentBudgetAndStillHonorsCallerCancellation()
    {
        // 快速源立即空结果，慢源挂起：慢源使用独立预算，但用户取消必须立刻向上传递。
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var slowSource = new HangingSlowMusicService();
        var service = new MusicSourceBroker(client, slowSource);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SearchAsync("测试", 5, cancellation.Token));
        stopwatch.Stop();

        Assert.True(slowSource.Started);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"slow source ignored caller cancellation (elapsed {stopwatch.Elapsed})");
    }

    [Fact]
    public async Task GetAlternativePlayUrlAsync_DoesNotStartSlowSource()
    {
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var slowSource = new CountingSlowMusicService();
        var service = new MusicSourceBroker(client, slowSource);
        var track = new OnlineTrack { Id = "unknown:1", Title = "歌", Artist = "手" };

        var url = await service.GetAlternativePlayUrlAsync(track, CancellationToken.None);

        Assert.Null(url);
        Assert.Equal(0, slowSource.SearchCount);
    }

    [Fact]
    public async Task SearchAsync_AutomaticIntentDoesNotStartSlowSource()
    {
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var slowSource = new CountingSlowMusicService();
        var service = new MusicSourceBroker(client, slowSource);

        var results = await service.SearchAsync(
            "测试",
            5,
            MusicSearchIntent.Automatic,
            CancellationToken.None);

        Assert.Empty(results);
        Assert.Equal(0, slowSource.SearchCount);
    }

    [Fact]
    public async Task SearchAsync_BuiltInHttpFailuresOpenCircuitAfterThreshold()
    {
        var neteaseRequests = 0;
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            if (request.RequestUri?.Port == 37250)
                Interlocked.Increment(ref neteaseRequests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("service unavailable")
            });
        }));
        var service = new MusicSourceBroker(client);

        for (var attempt = 0; attempt <= SourceHealthRegistry.FailureThreshold; attempt++)
        {
            var results = await service.SearchAsync(
                "测试",
                5,
                MusicSearchIntent.Automatic,
                CancellationToken.None);
            Assert.Empty(results);
        }

        Assert.Equal(SourceHealthRegistry.FailureThreshold, neteaseRequests);
        var primary = service.LastSearchReport.Single(status => status.Name == "网易云音乐");
        Assert.Equal("disabled", primary.Status);
    }

    [Fact]
    public async Task GetPlayUrlAsync_BuiltInHttpFailuresOpenCircuitAfterThreshold()
    {
        var neteaseRequests = 0;
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            if (request.RequestUri?.Port == 37250)
                Interlocked.Increment(ref neteaseRequests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("service unavailable")
            });
        }));
        var service = new MusicSourceBroker(client);

        for (var attempt = 0; attempt <= SourceHealthRegistry.FailureThreshold; attempt++)
            Assert.Null(await service.GetPlayUrlAsync("netease:123", CancellationToken.None));

        Assert.Equal(SourceHealthRegistry.FailureThreshold, neteaseRequests);
    }

    [Fact]
    public async Task SearchAsync_BusinessFailureBreaksTransportFailureSequence()
    {
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var source = new InterleavedFailureMusicService();
        var service = new MusicSourceBroker(client, source);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var results = await service.SearchAsync(
                "测试",
                5,
                MusicSearchIntent.Automatic,
                CancellationToken.None);
            Assert.Empty(results);
        }

        // 前两次传输失败后出现业务响应，计数应归零；后续两次失败尚不足以熔断第 5 次请求。
        Assert.Equal(5, source.SearchCount);
    }

    [Fact]
    public async Task PlaybackFallbackSearch_RespectsCircuitAndCredentialUpdateResetsIt()
    {
        var storage = new Mock<ISecureStorage>();
        storage.Setup(x => x.SaveApiKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(Task.CompletedTask);
        var accounts = new MusicAccountStore(storage.Object);
        await accounts.SetKugouCookieAsync("token=SECRET;userid=42;dfid=DF;t1=T1;vip_type=0;auth=AUTH");
        var kugouRequests = 0;
        using var client = new HttpClient(new DelegateHandler((request, _) =>
        {
            if (request.RequestUri?.Port == 37251)
            {
                Interlocked.Increment(ref kugouRequests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("service unavailable")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":200,\"result\":{\"songs\":[]}}")
            });
        }));
        var service = new MusicSourceBroker(client, accounts);
        var track = new OnlineTrack { Id = "unknown:1", Title = "歌", Artist = "手" };

        for (var attempt = 0; attempt < SourceHealthRegistry.FailureThreshold; attempt++)
            Assert.Null(await service.GetAlternativePlayUrlAsync(track, CancellationToken.None));

        Assert.Null(await service.GetAlternativePlayUrlAsync(track, CancellationToken.None));
        Assert.Equal(SourceHealthRegistry.FailureThreshold, kugouRequests);

        // 即使用户重新提交的是同一账号值，也代表明确的重新登录/恢复意图。
        await accounts.SetKugouCookieAsync(accounts.KugouCookie);
        Assert.Null(await service.GetAlternativePlayUrlAsync(track, CancellationToken.None));
        Assert.Equal(SourceHealthRegistry.FailureThreshold + 1, kugouRequests);
    }

    [Fact]
    public async Task SearchAsync_FallbackMergeKeepsHigherScoredDuplicateAfterRanking()
    {
        // 回归：合并阶段若先按源优先级去重，同名副本中评分更高的那份（源分更高）会被提前
        // 丢掉；必须先评分排序再去重，每组宽松同曲身份保留最高分副本。
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var lowScoreFirst = new FixedTracksMusicService("低分优先源", new OnlineTrack
        {
            Id = "yt:1", Title = "晴天", Artist = "周杰伦", Source = "youtube"
        });
        var highScoreSecond = new FixedTracksMusicService("高分后置源", new OnlineTrack
        {
            Id = "ne:1", Title = "晴天", Artist = "周杰伦", Source = "netease"
        });
        var service = new MusicSourceBroker(client, lowScoreFirst, highScoreSecond);

        var results = await service.SearchAsync(
            "晴天 周杰伦",
            5,
            MusicSearchIntent.Automatic,
            CancellationToken.None);

        var track = Assert.Single(results);
        Assert.Equal("netease", track.Source);
    }

    private sealed class FallbackMusicService : IMusicSearchService
    {
        public string Name => "备用音源";

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => Task.FromResult(new List<OnlineTrack>
            {
                new()
                {
                    Id = "fallback:456",
                    Title = "测试歌曲",
                    Artist = "测试歌手",
                    Source = Name
                }
            });

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>("https://203.0.113.1/test.mp3");
    }

    /// <summary>返回固定曲目集合的音源：用于验证聚合搜索的排序/去重次序。</summary>
    private sealed class FixedTracksMusicService : IMusicSearchService
    {
        private readonly List<OnlineTrack> _tracks;

        public FixedTracksMusicService(string name, params OnlineTrack[] tracks)
        {
            Name = name;
            _tracks = tracks.ToList();
        }

        public string Name { get; }

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => Task.FromResult(_tracks.ToList());

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>("https://203.0.113.4/test.mp3");
    }

    private sealed class IgnoringCancellationMusicService : IMusicSearchService
    {
        private readonly TaskCompletionSource<string?> _neverCompletes = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "忽略取消的旧音源";

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => Task.FromResult(new List<OnlineTrack>());

        public Task<string?> GetPlayUrlAsync(string trackId)
            => _neverCompletes.Task;
    }

    /// <summary>搜索请求永不返回且忽略取消令牌：模拟最坏情况的故障源。</summary>
    private sealed class HangingMusicService : IMusicSearchService
    {
        private readonly TaskCompletionSource<List<OnlineTrack>> _neverCompletes = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "挂起音源";

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => _neverCompletes.Task;

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>(null);
    }

    /// <summary>用于验证高优先级源命中后，低优先级搜索会收到取消且包装任务被收尾。</summary>
    private sealed class CancellationTrackingMusicService : IMusicSearchService
    {
        private readonly TaskCompletionSource<bool> _canceled = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private int _searchCount;

        public string Name => "可取消挂起音源";
        public Task Canceled => _canceled.Task;
        public int SearchCount => Volatile.Read(ref _searchCount);

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => SearchAsync(keyword, limit, CancellationToken.None);

        public async Task<List<OnlineTrack>> SearchAsync(
            string keyword,
            int limit,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _searchCount);
            // 直接在捕获取消异常时标记，不再通过 Register 回调 + 自释放登记，避免跨线程读写值类型登记或提前撤销回调
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _canceled.TrySetResult(true);
                throw;
            }
            return new List<OnlineTrack>();
        }

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>(null);
    }

    private sealed class HangingSlowMusicService : IMusicSearchService
    {
        public string Name => "挂起慢源";
        public bool IsSlowSource => true;
        public bool Started { get; private set; }

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => SearchAsync(keyword, limit, CancellationToken.None);

        public async Task<List<OnlineTrack>> SearchAsync(
            string keyword,
            int limit,
            CancellationToken cancellationToken)
        {
            Started = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new List<OnlineTrack>();
        }

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>(null);
    }

    private sealed class CountingSlowMusicService : IMusicSearchService
    {
        public string Name => "计数慢源";
        public bool IsSlowSource => true;
        public int SearchCount { get; private set; }

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
        {
            SearchCount++;
            return Task.FromResult(new List<OnlineTrack>());
        }

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>(null);
    }

    private sealed class InterleavedFailureMusicService : IMusicSearchService
    {
        private int _searchCount;

        public string Name => "交错故障音源";
        public int SearchCount => Volatile.Read(ref _searchCount);

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => SearchAsync(keyword, limit, CancellationToken.None);

        public Task<List<OnlineTrack>> SearchAsync(
            string keyword,
            int limit,
            CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _searchCount);
            if (attempt == 3)
                throw new MusicSourceBusinessException("simulated rights failure");
            throw new HttpRequestException("simulated transport failure");
        }

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>(null);
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    // ---------- 播放回退候选择优 + 失败分类透传（docs/plans/2026-09-15-music-source-experience-enhancement-design.md） ----------

    private sealed class MultiCandidateMusicService : IMusicSearchService
    {
        private readonly List<OnlineTrack> _candidates;

        public MultiCandidateMusicService(List<OnlineTrack> candidates)
            => _candidates = candidates;

        public string Name => "多候选";

        public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
            => Task.FromResult(_candidates);

        public Task<string?> GetPlayUrlAsync(string trackId)
            => Task.FromResult<string?>($"https://203.0.113.5/{trackId.Replace(":", "_")}.mp3");
    }

    private static OnlineTrack Candidate(string id, string title, long durationMs)
        => new() { Id = id, Title = title, Artist = "测试歌手", Source = "多候选", DurationMs = durationMs };

    private static MusicSourceBroker CreateServiceWithCandidates(
        out OnlineTrack track,
        params OnlineTrack[] candidates)
    {
        // client 不能 using：service 持有它，方法返回后仍要发请求（测试进程生命周期内不释放）
        var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var service = new MusicSourceBroker(client, new MultiCandidateMusicService(candidates.ToList()));
        track = new OnlineTrack
        {
            Id = "netease:123",
            Title = "测试歌曲",
            Artist = "测试歌手",
            DurationMs = 240_000
        };
        return service;
    }

    [Fact]
    public async Task GetAlternativePlayUrlAsync_PicksCandidateClosestInDuration()
    {
        // 同遍（精确宽松匹配）三个候选：330s(0.625)、245s(0.979)、缺时长(-1) → 取 245s
        var service = CreateServiceWithCandidates(out var track,
            Candidate("multi:long", "测试歌曲", 330_000),
            Candidate("multi:best", "测试歌曲", 245_000),
            Candidate("multi:nodur", "测试歌曲", 0));

        var url = await service.GetAlternativePlayUrlAsync(track, CancellationToken.None);

        Assert.NotNull(url);
        Assert.Equal("multi:best", track.Id);
    }

    [Fact]
    public async Task GetAlternativePlayUrlAsync_WithoutTargetDuration_KeepsFirstCandidate()
    {
        // 目标无时长：全体同分，取源内首个（与引入评分前的行为一致）
        var service = CreateServiceWithCandidates(out var track,
            Candidate("multi:first", "测试歌曲", 999_000),
            Candidate("multi:second", "测试歌曲", 241_000));
        track.DurationMs = 0;

        var url = await service.GetAlternativePlayUrlAsync(track, CancellationToken.None);

        Assert.NotNull(url);
        Assert.Equal("multi:first", track.Id);
    }

    [Fact]
    public async Task GetAlternativePlayUrlAsync_ExactMatchPassBeatsBetterDecoratedCandidate()
    {
        // 两遍次序不变：第一遍精确命中（330s）优先于第二遍剥修饰命中（240s 完美时长）
        var service = CreateServiceWithCandidates(out var track,
            Candidate("multi:exact", "测试歌曲", 330_000),
            Candidate("multi:live", "测试歌曲 (Live)", 240_000));

        var url = await service.GetAlternativePlayUrlAsync(track, CancellationToken.None);

        Assert.NotNull(url);
        Assert.Equal("multi:exact", track.Id);
    }

    [Fact]
    public async Task SearchAsync_ReportsStructuredFailureKindForBusinessExceptions()
    {
        // 未配置账号：酷狗未登录(NotSignedIn)；网易走 code=0 业务失败(AuthExpired)
        using var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var service = new MusicSourceBroker(client);

        await service.SearchAsync("测试", 5, CancellationToken.None);

        var failures = service.LastSearchReport.Where(s => s.Status == "failed").ToList();
        Assert.Contains(failures, s => s.FailureKind == MusicSourceFailureKind.NotSignedIn);
        Assert.Contains(failures, s => s.FailureKind == MusicSourceFailureKind.AuthExpired);
        // 非业务失败（如传输异常）保持 None：此处无传输失败，断言所有 failed 均已分类
        Assert.All(failures, s => Assert.NotEqual(MusicSourceFailureKind.None, s.FailureKind));
    }

    [Fact]
    public async Task DiagnoseAsync_ReportsPerSourceStatusWithoutPollutingLastReport()
    {
        // netease code=0 → failed(AuthExpired)；kugou 未登录 → failed(NotSignedIn)
        var client = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"code\":0}")
            })));
        var service = new MusicSourceBroker(client);

        var report = await service.DiagnoseAsync(CancellationToken.None);

        Assert.Equal(2, report.Count);
        Assert.Contains(report, s => s.Name == "网易云音乐" && s.FailureKind == MusicSourceFailureKind.AuthExpired);
        Assert.Contains(report, s => s.Name == "酷狗音乐" && s.FailureKind == MusicSourceFailureKind.NotSignedIn);
        // 诊断走独立作用域：不污染用户上一次搜索的共享报告
        Assert.Empty(service.LastSearchReport);
    }

    private static NeteaseMusicService CreateNeteaseService(Func<HttpRequestMessage, HttpResponseMessage> respond)
        => new(new HttpClient(new DelegateHandler((request, _) =>
            Task.FromResult(respond(request)))));

    [Fact]
    public async Task NeteasePlayInfo_CapturesDeclaredTypeAndBitrate()
    {
        var service = CreateNeteaseService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"code\":200,\"data\":[{\"url\":\"https://203.0.113.3/a.mp3\",\"type\":\"mp3\",\"br\":320000}]}")
        });

        var info = await service.ResolvePlayInfoAsync(new OnlineTrack { Id = "netease:1" }, CancellationToken.None);

        Assert.NotNull(info);
        Assert.Equal("https://203.0.113.3/a.mp3", info.Url);
        Assert.Equal("MP3", info.Codec);
        Assert.Equal(320, info.BitrateKbps);
        // 字符串路径不回归：同一响应下 GetPlayUrlAsync 返回一致 URL
        Assert.Equal("https://203.0.113.3/a.mp3", await service.GetPlayUrlAsync("netease:1", CancellationToken.None));
    }

    [Fact]
    public async Task NeteasePlayInfo_MissingOrInvalidFields_ReturnsNonNullWithNullPayload()
    {
        // 缺 type/br：声明值为空但记录非 null（契约：非 null 即已解析，不得回退字符串路径）
        var service = CreateNeteaseService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"code\":200,\"data\":[{\"url\":\"https://203.0.113.3/b.flac\"}]}")
        });
        var info = await service.ResolvePlayInfoAsync(new OnlineTrack { Id = "netease:2" }, CancellationToken.None);
        Assert.NotNull(info);
        Assert.Null(info.Codec);
        Assert.Null(info.BitrateKbps);

        // 非 http(s) URL：Url 为空、记录非 null；字符串路径同判 null
        var nonHttp = CreateNeteaseService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"code\":200,\"data\":[{\"url\":\"ftp://x/a.mp3\",\"br\":320000}]}")
        });
        var nonHttpInfo = await nonHttp.ResolvePlayInfoAsync(new OnlineTrack { Id = "netease:3" }, CancellationToken.None);
        Assert.NotNull(nonHttpInfo);
        Assert.Null(nonHttpInfo.Url);
        Assert.Null(await nonHttp.GetPlayUrlAsync("netease:3", CancellationToken.None));

        // code 非 200：同契约
        var badCode = CreateNeteaseService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"code\":301}")
        });
        var badCodeInfo = await badCode.ResolvePlayInfoAsync(new OnlineTrack { Id = "netease:4" }, CancellationToken.None);
        Assert.NotNull(badCodeInfo);
        Assert.Null(badCodeInfo.Url);
    }

    [Fact]
    public async Task NeteasePlayInfo_TrialStream_StillThrowsPreviewOnly()
    {
        var service = CreateNeteaseService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"code\":200,\"data\":[{\"url\":\"https://203.0.113.3/30s.mp3\",\"freeTrialInfo\":{\"start\":0,\"end\":30},\"freeTrialPrivilege\":{\"listenType\":5,\"cannotListenReason\":1}}]}")
        });

        var ex = await Assert.ThrowsAsync<MusicSourceBusinessException>(() =>
            service.ResolvePlayInfoAsync(new OnlineTrack { Id = "netease:5" }, CancellationToken.None));
        Assert.Equal(MusicSourceFailureKind.PreviewOnly, ex.Kind);
    }

    [Fact]
    public async Task SearchAcrossProviders_SingleSlowSource_UsesTighterForegroundTimeout()
    {
        var slowProvider = new Mock<IMusicProvider>();
        slowProvider.SetupGet(p => p.Descriptor).Returns(
            new MusicProviderDescriptor("youtube", "YouTube", ProviderNetworkScope.PublicInternet, IsSlowSource: true));
        slowProvider.Setup(p => p.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<string, int, CancellationToken>(async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                return new List<OnlineTrack>();
            });

        var broker = new MusicSourceBroker(slowProvider.Object);
        Assert.Equal(TimeSpan.FromSeconds(10), broker.SingleSlowSourceTimeout);
        broker.SingleSlowSourceTimeout = TimeSpan.FromMilliseconds(150);

        var outcome = await broker.SearchAcrossProvidersWithReportAsync("test", 10, "youtube", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Empty(outcome.Tracks);
        var status = Assert.Single(outcome.Report);
        Assert.Equal("timeout", status.Status);
    }
}
