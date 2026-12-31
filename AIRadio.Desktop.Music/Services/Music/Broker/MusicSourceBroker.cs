using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services.Music;

/// <summary>
/// 音源聚合 Broker（docs/plans/2026-09-20-music-source-broker-phase1-design.md §3.3）：
/// 聚合/逐源报告/跨源回退/诊断逻辑自 MultiSourceMusicService 代码平移而来（只平移不重构），
/// 源列表从 IMusicSearchService 换为 IMusicProvider（经 MusicSearchServiceAdapter 包装）。
/// 源路由按 Descriptor.Id 匹配（原 FindSource 类型名反射的等价改写，A3 修复）；
/// 熔断按来源 ID 隔离，逐源报告沿用 Descriptor.DisplayName。
/// </summary>
public partial class MusicSourceBroker : IMusicSourceBroker
{
    private static readonly TimeSpan PrimarySourceTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SourceTimeout = TimeSpan.FromSeconds(5);
    // yt-dlp 子进程只用于显式搜索/播放，使用独立的有界预算。
    private static readonly TimeSpan SlowSourceTimeout = TimeSpan.FromSeconds(30);
    // 单源筛选显式选中慢源时的前台等待预算：避免前台长时间卡住（可被测试收紧以加速验证）。
    internal TimeSpan SingleSlowSourceTimeout { get; set; } = TimeSpan.FromSeconds(10);
    // 快速源共享 8s 前台预算；慢源在显式搜索阶段使用自己的预算。
    private static readonly TimeSpan SearchOverallDeadline = TimeSpan.FromSeconds(8);
    // 播放地址解析/跨源回退的整体预算，与 AudioService.UrlRefreshTimeout 对齐：
    // 内层每源 5s 不再无限串行叠加，由本 deadline 收口
    private static readonly TimeSpan ResolveOverallDeadline = TimeSpan.FromSeconds(8);
    // 剩余预算低于该值时不再启动下一个源（搜索+解析至少要给这么多时间才有意义）
    private static readonly TimeSpan MinSourceBudget = TimeSpan.FromSeconds(1);

    private volatile IReadOnlyList<IMusicProvider> _providers;
    private readonly object _configurationGate = new();
    private string[] _order = [];
    private string[] _disabledIds = [];
    internal PluginManager? PluginManager { get; set; }
    internal event Action? PluginsChanged;
    private IMusicProvider[] _activeProviders = Array.Empty<IMusicProvider>();
    public event EventHandler? ProviderConfigurationChanged;
    private readonly SourceHealthRegistry _healthRegistry = new();
    private readonly ResolvedMediaCache _mediaCache = new();
    private int _sourcePolicyOrdinal = (int)MusicSourcePolicy.Coverage;
    /// <summary>
    /// 全局源策略（docs/plans 阶段 4 UI 项）：影响跨源回退尝试顺序与搜索重排的 15% 源权重；
    /// 首选源与搜索主源仍由用户手动排序决定。枚举以 int 支撑配合 Volatile，对齐 _activeProviders 纪律。
    /// </summary>
    public MusicSourcePolicy SourcePolicy
    {
        get => (MusicSourcePolicy)Volatile.Read(ref _sourcePolicyOrdinal);
        set => Volatile.Write(ref _sourcePolicyOrdinal, (int)value);
    }
    // 重定向探测客户端：禁用自动跟随（跟随与逐跳校验由 PlaybackRedirectGuard 手动完成）；
    // 10s 客户端兜底，实际预算由 ResolveWithTimeout 的 WaitAsync 约束。随 Broker 单例存活到进程结束。
    private readonly HttpClient _redirectProbeClient = new(
        new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };
    private PlaybackRedirectGuard? _defaultRedirectGuard;
    // 重定向探测独立短预算：CDN 响应头通常 <500ms，2s 足够完成跟随；
    // 超时按"探测不可得"放行，最坏只给解析主链路增加 2s
    private static readonly TimeSpan RedirectProbeBudget = TimeSpan.FromSeconds(2);
    /// <summary>测试注入口：以受控 HttpClient 替换默认重定向探测。</summary>
    internal PlaybackRedirectGuard? RedirectGuard { get; set; }
    internal Func<ProviderNetworkScope, Uri, CancellationToken, Task<bool>> MediaUriValidator { get; set; }
        = MediaUriPolicy.ValidateAsync;
    private PlaybackRedirectGuard EffectiveRedirectGuard
        => RedirectGuard ?? (_defaultRedirectGuard ??= new PlaybackRedirectGuard(_redirectProbeClient));
    private readonly object _reportGate = new();
    // 跨源回退对共享 track 实例的身份变更互斥（见 TryResolveFallbackCandidateAsync 内注释）
    private readonly object _fallbackMutationGate = new();
    private readonly List<SourceSearchStatus> _lastSearchReport = new();

    // 本服务是 DI 单例，用户搜索/电台推荐/DJ 点歌可能并发进入：
    // 逐源报告绑定到“发起搜索的异步上下文”，避免并发搜索互相覆盖状态。
    // 未设置时（直接调 SearchAsync 的旧路径）回落到共享的 _lastSearchReport。
    private static readonly AsyncLocal<List<SourceSearchStatus>?> CurrentSearchReport = new();
    private static readonly AsyncLocal<ResolutionCapture?> CurrentResolutionCapture = new();

    private sealed class ResolutionCapture
    {
        public PlaybackFailureKind Failure { get; private set; } = PlaybackFailureKind.NotFound;

        public void Record(PlaybackFailureKind failure)
        {
            if (failure != PlaybackFailureKind.None &&
                (Failure == PlaybackFailureKind.NotFound || failure != PlaybackFailureKind.NotFound))
                Failure = failure;
        }
    }

    public string Name => "多平台聚合";

    public IReadOnlyList<SourceHealthSnapshot> GetHealthSnapshots()
        => _providers.Select(provider => _healthRegistry.Snapshot(provider.Descriptor.Id) with
        {
            SourceName = provider.Descriptor.DisplayName,
            ConfigurationHint = GetUnconfiguredDiagnosticReason(provider),
            Enabled = IsProviderEnabled(provider.Descriptor.Id)
        }).ToArray();

    public IReadOnlyList<MusicProviderDescriptor> GetProviderDescriptors()
        => _providers.Select(provider => provider.Descriptor).ToArray();

    public bool IsProviderEnabled(string id)
        => Volatile.Read(ref _activeProviders).Any(provider =>
            provider.Descriptor.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    // A legacy install may have only the retired sources enabled. Do not start
    // a DJ session just because an empty library or unconfigured source exists.
    internal bool HasReadySource => Volatile.Read(ref _activeProviders).Any(provider => provider switch
    {
        LocalLibraryProvider library => library.TrackCount > 0,
        OpenSubsonicProvider server => server.IsConfigured,
        JamendoProvider jamendo => jamendo.IsConfigured,
        PluginMusicProvider plugin => plugin.CanUseForDj,
        _ => true
    });

    // 文档曲目的标题可能来自私人文件名。即使用户禁用了本地源，也要按注册信息识别，
    // 不能因活动列表里找不到它，就把文件名和歌手发给其他音源。
    private bool IsDocumentTrack(string trackId)
        => trackId.StartsWith("local:", StringComparison.OrdinalIgnoreCase) &&
           _providers.Any(provider => provider is LocalLibraryProvider { HasDocumentAccess: true });

    // Retain the boundary even when a saved plugin track has no installed provider.
    internal static bool IsPluginTrack(string? id) =>
        id?.StartsWith("plugin.", StringComparison.OrdinalIgnoreCase) == true;

    internal string FormatSourceDisplayName(string? sourceId, IReadOnlyDictionary<string, string>? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return string.Empty;
        var separator = sourceId.IndexOf(':');
        var providerId = separator > 0 ? sourceId[..separator] : sourceId;
        if (!IsPluginTrack(providerId))
            return separator > 0 ? AppLanguage.MusicSourceName(providerId) : string.Empty;

        var active = _plugins.FirstOrDefault(p =>
            string.Equals(p.Descriptor.Id, providerId, StringComparison.OrdinalIgnoreCase));
        if (active != null && !string.IsNullOrWhiteSpace(active.Descriptor.DisplayName))
            return active.Descriptor.DisplayName;

        var snapshot = PluginManager?.Snapshot;
        if (snapshot != null)
        {
            var approved = snapshot.Approvals.FirstOrDefault(a =>
                string.Equals(a.Manifest.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
            if (approved != null && !string.IsNullOrWhiteSpace(approved.Manifest.DisplayName))
                return approved.Manifest.DisplayName;
            var listed = snapshot.Listings.FirstOrDefault(l =>
                string.Equals(l.Plugin.Manifest.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
            if (listed != null && !string.IsNullOrWhiteSpace(listed.Plugin.Manifest.DisplayName))
                return listed.Plugin.Manifest.DisplayName;
        }

        if (metadata != null &&
            metadata.TryGetValue("source_display_name", out var savedName) &&
            !string.IsNullOrWhiteSpace(savedName))
            return savedName;

        return AppLanguage.T("音乐插件", "Music plugin");
    }

    private bool IsSourceBound(string id) => LegacyMusicData.IsUnavailable(id) || IsPluginTrack(id) || IsDocumentTrack(id);

    public void ConfigureProviders(IReadOnlyList<string> orderedIds, IReadOnlyCollection<string> disabledIds)
    {
        lock (_configurationGate)
        {
            _order = orderedIds.ToArray();
            _disabledIds = disabledIds.ToArray();
            UpdateActive(_order, _disabledIds);
        }
        ProviderConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateActive(IReadOnlyList<string> orderedIds, IReadOnlyCollection<string> disabledIds)
    {
        var order = orderedIds.Select((id, index) => (id, index))
            .Where(item => !string.IsNullOrWhiteSpace(item.id))
            .GroupBy(item => item.id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
        var disabled = new HashSet<string>(disabledIds, StringComparer.OrdinalIgnoreCase);
        var active = _providers.Select((provider, index) => (provider, index))
            .Where(item => !disabled.Contains(item.provider.Descriptor.Id))
            .OrderBy(item => order.TryGetValue(item.provider.Descriptor.Id, out var rank) ? rank : int.MaxValue)
            .ThenBy(item => item.index)
            .Select(item => item.provider)
            .ToArray();
        foreach (var id in disabled)
            _mediaCache.ClearProvider(id);
        Volatile.Write(ref _activeProviders, active);
        foreach (var plugin in _providers.OfType<PluginMusicProvider>())
            plugin.SetEnabled(!disabled.Contains(plugin.Descriptor.Id));
    }

    /// <summary>最近一次搜索的各源状态（供 UI 透传具体失败原因）。
    /// 注意并发搜索下这是“最后一次旧式调用”的快照；需要精确归属请用 <see cref="SearchWithReportAsync"/>。</summary>
    public IReadOnlyList<SourceSearchStatus> LastSearchReport
    {
        get
        {
            lock (_reportGate)
            {
                return _lastSearchReport.ToArray();
            }
        }
    }

    /// <summary>
    /// 在调用方上下文绑定独立报告作用域后执行搜索：报告对象随 ExecutionContext
    /// 流入 SearchAsync 的全部子调用（含 Task.WhenAll 的并发分身），读取时零竞态。
    /// </summary>
    public async Task<SearchOutcome> SearchWithReportAsync(string keyword, int limit, CancellationToken cancellationToken)
    {
        var report = new List<SourceSearchStatus>();
        CurrentSearchReport.Value = report;
        try
        {
            var tracks = await SearchAsync(
                keyword,
                limit,
                MusicSearchIntent.Explicit,
                cancellationToken);
            lock (_reportGate)
                return new SearchOutcome(tracks, report.ToArray());
        }
        finally
        {
            CurrentSearchReport.Value = null;
        }
    }

    public Task<SearchOutcome> SearchFastWithReportAsync(string keyword, int limit, CancellationToken cancellationToken)
        => SearchInReportScopeAsync(() => SearchCoreAsync(
            keyword, limit, MusicSearchIntent.Explicit, cancellationToken, includeSlow: false));

    public Task<SearchOutcome> SearchAcrossProvidersWithReportAsync(
        string keyword,
        int limitPerSource,
        string? providerId,
        CancellationToken cancellationToken)
        => SearchInReportScopeAsync(() => SearchAcrossProvidersAsync(
            keyword, limitPerSource, providerId, cancellationToken));

    public Task<SearchOutcome> SearchSlowWithReportAsync(string keyword, int limit, CancellationToken cancellationToken)
        => SearchInReportScopeAsync(async () =>
        {
            var results = await SearchSlowProvidersAsync(keyword, limit, cancellationToken);
            return RankResults(results, keyword, limit);
        });

    private async Task<SearchOutcome> SearchInReportScopeAsync(Func<Task<List<OnlineTrack>>> search)
    {
        var previous = CurrentSearchReport.Value;
        var report = new List<SourceSearchStatus>();
        CurrentSearchReport.Value = report;
        try
        {
            var tracks = await search();
            lock (_reportGate)
                return new SearchOutcome(tracks, report.ToArray());
        }
        finally
        {
            CurrentSearchReport.Value = previous;
        }
    }

    /// <summary>
    /// 设置页逐源连接诊断：按源序独立探测（limit 1 的轻量搜索），复用逐源状态与
    /// 结构化失败分类（含熔断/超时/业务失败 Kind）。报告走独立作用域，
    /// 不污染用户上一次搜索的 LastSearchReport。
    /// </summary>
    public async Task<IReadOnlyList<SourceSearchStatus>> DiagnoseAsync(CancellationToken cancellationToken)
    {
        var report = new List<SourceSearchStatus>();
        CurrentSearchReport.Value = report;
        try
        {
            foreach (var provider in _providers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Volatile.Read(ref _activeProviders).Contains(provider))
                {
                    AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName,
                        "disabled", 0, AppLanguage.T("已在设置中停用", "Disabled in settings")));
                    continue;
                }
                if (provider is PluginMusicProvider)
                {
                    AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName,
                        "disabled", 0, AppLanguage.T("插件不参与远程探测", "Remote plugin probes disabled")));
                    continue;
                }
                if (provider is AudiusProvider)
                {
                    AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName,
                        "ready", 0, AppLanguage.T("按条款不做主动探测", "Remote probe skipped per API terms")));
                    continue;
                }
                if (GetUnconfiguredDiagnosticReason(provider) is { } reason)
                {
                    AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName,
                        "disabled", 0, reason));
                    continue;
                }
                // 慢源（yt-dlp 子进程）给独立短预算：诊断是手动触发，总时长需有界
                var budget = provider.Descriptor.IsSlowSource ? TimeSpan.FromSeconds(10) : SourceTimeout;
                await SearchWithFallback(provider, "周杰伦", 1, budget, cancellationToken);
            }
            lock (_reportGate)
                return report.ToArray();
        }
        finally
        {
            CurrentSearchReport.Value = null;
        }
    }

    /// <summary>按 Provider 列表组装（数组顺序即源优先级）。</summary>
    public MusicSourceBroker(params IMusicProvider[] providers)
    {
        foreach (var plugin in providers.OfType<PluginMusicProvider>())
            if (providers.Count(p => p.Descriptor.Id.Equals(plugin.Descriptor.Id, StringComparison.OrdinalIgnoreCase) ||
                    p.Descriptor.DisplayName.Equals(plugin.Descriptor.DisplayName, StringComparison.OrdinalIgnoreCase)) != 1)
                throw new ArgumentException("Duplicate plugin identity", nameof(providers));
        _providers = providers.ToArray();
        Plugins = Array.AsReadOnly(providers.OfType<PluginMusicProvider>().ToArray());
        foreach (var plugin in Plugins) plugin.SessionChanged += OnPluginSessionChanged;
        _activeProviders = _providers.ToArray();
        SubscribeToPrivateProviders(_providers);
    }

    private volatile IReadOnlyList<PluginMusicProvider> _plugins = [];
    internal IReadOnlyList<PluginMusicProvider> Plugins { get => _plugins; private set => _plugins = value; }

    private void OnPluginSessionChanged(object? sender, EventArgs args)
    {
        if (sender is PluginMusicProvider plugin) InvalidateProvider(plugin.Descriptor.Id);
    }

    internal void ReplacePlugins(PluginMusicProvider[] plugins)
    {
        lock (_configurationGate)
        {
            if (Plugins.SequenceEqual(plugins)) return;
            var fixedSources = _providers.Where(p => p is not PluginMusicProvider);
            var next = fixedSources.Concat(plugins).ToArray();
            foreach (var plugin in plugins)
                if (next.Count(p => p.Descriptor.Id.Equals(plugin.Descriptor.Id, StringComparison.OrdinalIgnoreCase) ||
                        p.Descriptor.DisplayName.Equals(plugin.Descriptor.DisplayName, StringComparison.OrdinalIgnoreCase)) != 1)
                    throw new ArgumentException("Duplicate plugin identity", nameof(plugins));
            foreach (var plugin in Plugins.Except(plugins))
            {
                plugin.Revoke();
                plugin.SessionChanged -= OnPluginSessionChanged;
            }
            foreach (var plugin in plugins.Except(Plugins)) plugin.SessionChanged += OnPluginSessionChanged;
            _providers = next;
            UpdateActive(_order, _disabledIds);
            // Once a newly paired plugin is visible, searches must already see its configured state.
            Plugins = Array.AsReadOnly(plugins.ToArray());
        }
        ProviderConfigurationChanged?.Invoke(this, EventArgs.Empty);
        PluginsChanged?.Invoke();
    }
    internal event Action<string>? SessionInvalidated;

    private void InvalidateProvider(string id)
    {
        var descriptor = _providers.FirstOrDefault(p =>
            string.Equals(p.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase))?.Descriptor;
        if (descriptor == null) return;
        _mediaCache.ClearProvider(descriptor.Id);
        _healthRegistry.Reset(descriptor.Id);
        SessionInvalidated?.Invoke(descriptor.Id);
    }

    private void SubscribeToPrivateProviders(IEnumerable<IMusicProvider> providers)
    {
        foreach (var privateProvider in providers.OfType<OpenSubsonicProvider>())
            privateProvider.ConfigurationChanged += (_, _) => _mediaCache.ClearProvider(privateProvider.Descriptor.Id);
        foreach (var jamendo in providers.OfType<JamendoProvider>())
        {
            jamendo.ConfigurationChanged += (_, _) =>
            {
                _mediaCache.ClearProvider(jamendo.Descriptor.Id);
                _healthRegistry.Reset(jamendo.Descriptor.Id);
            };
        }
    }

    private static string? GetUnconfiguredDiagnosticReason(IMusicProvider provider) => provider switch
    {
        PluginMusicProvider plugin when !plugin.Granted.HasFlag(TuanRadio.Plugins.Capability.Search)
            => AppLanguage.T("插件未获搜索权限", "Plugin search permission not granted"),
        OpenSubsonicProvider { IsConfigured: false } => AppLanguage.T("尚未配置服务器", "Server not configured"),
        JamendoProvider { IsConfigured: false } => AppLanguage.T("尚未配置 Client ID", "Client ID not configured"),
        _ => null
    };

    public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20)
        => SearchAsync(keyword, limit, CancellationToken.None);

    public Task<List<OnlineTrack>> SearchAsync(
        string keyword,
        int limit,
        CancellationToken cancellationToken)
        => SearchAsync(keyword, limit, MusicSearchIntent.Explicit, cancellationToken);

    public Task<List<OnlineTrack>> SearchAsync(
        string keyword,
        int limit,
        MusicSearchIntent intent,
        CancellationToken cancellationToken)
        => SearchCoreAsync(keyword, limit, intent, cancellationToken, includeSlow: true, allowPureInstrumental: false);

    public Task<List<OnlineTrack>> SearchAsync(
        string keyword,
        int limit,
        MusicSearchIntent intent,
        bool allowPureInstrumental,
        CancellationToken cancellationToken)
        => SearchCoreAsync(keyword, limit, intent, cancellationToken, includeSlow: true, allowPureInstrumental: allowPureInstrumental);

    public Task<List<OnlineTrack>> SearchAcrossProvidersAsync(
        string keyword,
        int limitPerSource,
        string? providerId,
        CancellationToken cancellationToken)
        => SearchAcrossCoreAsync(keyword, limitPerSource, providerId, cancellationToken, PluginSearch.Manual);

    private enum PluginSearch { Manual, Dj, Rematch }

    internal Task<SearchOutcome> SearchForRematchAsync(string keyword, int limit, string? providerId, CancellationToken token)
        => SearchInReportScopeAsync(() => SearchAcrossCoreAsync(keyword, limit, providerId, token, PluginSearch.Rematch));

    // Generated terms require separate host-side consent, even for an approved search plugin.
    internal Task<SearchOutcome> SearchForDjAcrossProvidersAsync(string keyword, int limit, CancellationToken token)
        => SearchInReportScopeAsync(() => SearchAcrossCoreAsync(keyword, limit, null, token, PluginSearch.Dj));

    private async Task<List<OnlineTrack>> SearchAcrossCoreAsync(
        string keyword, int limitPerSource, string? providerId, CancellationToken cancellationToken, PluginSearch purpose)
    {
        lock (_reportGate)
        {
            if (CurrentSearchReport.Value is { } scoped)
                scoped.Clear();
            else
                _lastSearchReport.Clear();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var providers = Volatile.Read(ref _activeProviders);
        if (providers.Length == 0 || string.IsNullOrWhiteSpace(keyword))
            return new List<OnlineTrack>();

        var perSource = Math.Clamp(limitPerSource, 1, 30);

        if (!string.IsNullOrWhiteSpace(providerId))
        {
            var selected = providers.FirstOrDefault(p =>
                string.Equals(p.Descriptor.Id, providerId, StringComparison.OrdinalIgnoreCase));
            if (selected is null)
                return new List<OnlineTrack>();
            if (purpose == PluginSearch.Dj && selected is PluginMusicProvider { CanUseForDj: false })
                return [];
            if (purpose == PluginSearch.Rematch && selected is PluginMusicProvider { CanPlaySearchResults: false })
            {
                AddSearchReport(new SourceSearchStatus(selected.Descriptor.DisplayName, "disabled", 0,
                    AppLanguage.T("请选择能搜索和播放的音源", "Choose a source that can search and play tracks")));
                return [];
            }

            // 原生网易云首次查询还要建立匿名会话，单源显式搜索也给足多源搜索的预算。
            var singleTimeout = selected.Descriptor.IsSlowSource ? SingleSlowSourceTimeout
                : CapBudget(selected.Descriptor.SearchBudget ?? PrimarySourceTimeout, SourceTimeout);
            var hits = await SearchWithFallback(
                selected,
                keyword,
                perSource,
                singleTimeout,
                cancellationToken,
                forDj: purpose == PluginSearch.Dj);
            return hits.Take(perSource).ToList();
        }

        bool Eligible(IMusicProvider p) => p is not PluginMusicProvider plugin || purpose switch
        {
            PluginSearch.Manual => true,
            PluginSearch.Dj => plugin.CanUseForDj,
            PluginSearch.Rematch => plugin.CanPlaySearchResults,
            _ => false
        };
        var fastProviders = providers.Where(p => !p.Descriptor.IsSlowSource && Eligible(p)).ToArray();
        if (fastProviders.Length == 0)
            return new List<OnlineTrack>();

        // A fast plugin may finish before another source. Its account can change
        // while the aggregate search is still waiting for that other source.
        var generations = fastProviders.Select(p => (p as PluginMusicProvider)?.Generation).ToArray();
        var tasks = fastProviders
            .Select(p => SearchWithFallback(p, keyword, perSource, SourceTimeout, cancellationToken, forDj: purpose == PluginSearch.Dj))
            .ToArray();
        var buckets = await Task.WhenAll(tasks);
        cancellationToken.ThrowIfCancellationRequested();
        var active = Volatile.Read(ref _activeProviders);
        for (var i = 0; i < fastProviders.Length; i++)
        {
            var provider = fastProviders[i];
            if (!active.Contains(provider) || (provider as PluginMusicProvider)?.Generation != generations[i])
                buckets[i] = [];
        }

        // 按用户音源优先级轮询交错合并，确保多个有结果的音源都能展示在前排供用户选择
        var merged = new List<OnlineTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var maxLen = buckets.Max(b => b.Count);
        var maxTotal = Math.Max(perSource * 2, 30);
        for (var idx = 0; idx < maxLen && merged.Count < maxTotal; idx++)
        {
            for (var b = 0; b < buckets.Length && merged.Count < maxTotal; b++)
            {
                if (idx >= buckets[b].Count)
                    continue;
                var item = buckets[b][idx];
                var key = $"{item.Source}:{item.Id}";
                if (seen.Add(key))
                    merged.Add(item);
            }
        }
        return merged;
    }

    // Chat requests retain the desktop slow-source fallback, but generated queries still need DJ consent.
    internal Task<List<OnlineTrack>> SearchDjRequestAsync(string keyword, int limit, CancellationToken token)
        => SearchCoreAsync(keyword, limit, MusicSearchIntent.Explicit, token, includeSlow: true, djRequest: true);

    private async Task<List<OnlineTrack>> SearchCoreAsync(
        string keyword,
        int limit,
        MusicSearchIntent intent,
        CancellationToken cancellationToken,
        bool includeSlow,
        bool allowPureInstrumental = false,
        bool djRequest = false,
        string? failedPrimary = null)
    {
        lock (_reportGate)
        {
            if (CurrentSearchReport.Value is { } scoped)
                scoped.Clear();
            else
                _lastSearchReport.Clear();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var providers = Volatile.Read(ref _activeProviders);
        // 慢源即使被用户排到最前，也只能在显式搜索的独立预算阶段执行。
        var forDj = djRequest || intent == MusicSearchIntent.Automatic;
        var fastProviders = providers.Where(provider => provider.Descriptor.Id != failedPrimary && !provider.Descriptor.IsSlowSource &&
            (provider is not PluginMusicProvider plugin || (forDj && plugin.CanUseForDj))).ToArray();
        // 快速源优先使用 8s 整体 deadline；后续慢源只能使用其剩余部分
        var deadline = DateTimeOffset.UtcNow + SearchOverallDeadline;
        using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        searchCts.CancelAfter(SearchOverallDeadline);

        var merged = new List<OnlineTrack>();
        try
        {
            var primary = failedPrimary == null ? fastProviders.FirstOrDefault() : null;
            if (primary != null)
            {
                var primaryResults = await SearchWithFallback(
                    primary,
                    keyword,
                    limit,
                    CapBudget(PrimarySourceTimeout, RemainingBudget(deadline)),
                    searchCts.Token, forDj);
                if (primaryResults.Count > 0)
                {
                    if (primary is PluginMusicProvider)
                    {
                        var valid = primaryResults.Where(t => t.IsCurrentDjResult).Take(limit * 2).ToList();
                        if (valid.Count > 0)
                        {
                            Log.Information("Music search '{Keyword}' returned {Count} result(s) from primary plugin {Source}", keyword, valid.Count, primary.Descriptor.DisplayName);
                            Task<List<OnlineTrack>> Alternatives(CancellationToken token) =>
                                SearchCoreAsync(keyword, limit, intent, token, includeSlow, allowPureInstrumental,
                                    djRequest, primary.Descriptor.Id);
                            foreach (var item in valid) item.DjAlternatives = Alternatives;
                            return valid;
                        }
                    }
                    else
                    {
                        var probe = await ProbePrimaryPlayabilityAsync(
                            primary,
                            primaryResults,
                            CapBudget(SourceTimeout, RemainingBudget(deadline)),
                            searchCts.Token);
                        if (probe == PrimaryProbeResult.Playable && primaryResults[0].IsCurrentDjResult)
                        {
                            Log.Information("Music search '{Keyword}' returned {Count} result(s) from primary source {Source}", keyword, primaryResults.Count, primary.Descriptor.DisplayName);
                            return primaryResults.Take(limit * 2).ToList();
                        }

                        // 搜到结果但整组不可播（典型：版权受限只剩试听片段）时在报告注明，
                        // 否则 UI 只显示"成功N条"却没有任何结果，用户无法判断原因
                        AnnotateReport(primary.Descriptor.DisplayName, probe == PrimaryProbeResult.ProbeTimeout
                            ? AppLanguage.T("可播性检查超时，已跳过", "playability check timed out, skipped")
                            : AppLanguage.T("试听或失效片段，已过滤", "preview or stale clips only, filtered"));
                        Log.Warning("Primary source {Source} returned no playable result for '{Keyword}'; trying fallback sources", primary.Descriptor.DisplayName, keyword);
                    }
                }
            }

            var fallbackBudget = CapBudget(SourceTimeout, RemainingBudget(deadline));
            if (fallbackBudget >= MinSourceBudget)
            {
                var tasks = fastProviders.Skip(primary == null ? 0 : 1)
                    .Select(p => SearchWithFallback(
                        p,
                        keyword,
                        limit,
                        fallbackBudget,
                        searchCts.Token, forDj));
                var results = await Task.WhenAll(tasks);
                cancellationToken.ThrowIfCancellationRequested();

                // 跨源合并不在此去重：同名不同版本的优劣要等 CandidateRanker 评分排序后才可知，
                // 先按源优先级去重会把评分更高的副本提前丢掉；工作容量放宽到 3 倍，
                // 排序去重后再截回 limit*2，保持原有"至多 limit*2 条"的对外语义
                foreach (var track in results.SelectMany(r => r))
                {
                    if (!track.IsCurrentDjResult) continue;
                    if (merged.Count >= limit * 3)
                        break;
                    merged.Add(track);
                }
            }
            else
            {
                // 主源已耗尽整体预算：明确记录跳过，而不是让内层源各自再拿满 5s
                Log.Debug("Fast fallback sources skipped for '{Keyword}': search deadline exhausted", keyword);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 整体 deadline 到点收口：按"无结果"处理并继续 YouTube 兜底判定，
            // 不得把 deadline 取消误当作用户取消抛给调用方
            Log.Debug("Fast search path cut off by overall deadline for '{Keyword}'", keyword);
        }

        // 慢源只允许显式用户操作进入。自动电台/DJ 推荐即使快速源为空也必须立即返回，
        // 否则 30s 搜索与 30s URL 解析会顶满下一首回调的 60s 上限。
        if (merged.Count == 0 && intent == MusicSearchIntent.Explicit && includeSlow)
            merged.AddRange(await SearchSlowProvidersAsync(keyword, limit, cancellationToken, forDj));

        // 基于 CandidateRanker 智能重排聚合搜索结果（低分与非预期版本后置），
        // 再做智能跨源去重（每组宽松同曲身份保留评分最高的副本）并截回上限
        merged = RankResults(merged, keyword, limit, allowPureInstrumental);
        Log.Information("Music search '{Keyword}' returned {Count} fallback result(s)", keyword, merged.Count);
        return merged;
    }

    private async Task<List<OnlineTrack>> SearchSlowProvidersAsync(
        string keyword, int limit, CancellationToken cancellationToken, bool forDj = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var slowDeadline = DateTimeOffset.UtcNow + SlowSourceTimeout;
        foreach (var slowProvider in Volatile.Read(ref _activeProviders).Where(p => p.Descriptor.IsSlowSource &&
            (p is not PluginMusicProvider plugin || (forDj && plugin.CanUseForDj))))
        {
            var slowBudget = CapBudget(SlowSourceTimeout, RemainingBudget(slowDeadline));
            if (slowBudget < MinSourceBudget)
            {
                Log.Debug("Slow source budget exhausted for '{Keyword}'", keyword);
                break;
            }

            var slowResults = await SearchWithFallback(
                slowProvider, keyword, limit, slowBudget, cancellationToken, forDj);
            var valid = slowResults.Where(t => t.IsCurrentDjResult).Take(limit * 2).ToList();
            if (valid.Count > 0)
                return valid;
        }
        return new List<OnlineTrack>();
    }

    private List<OnlineTrack> RankResults(
        IEnumerable<OnlineTrack> results,
        string keyword,
        int limit,
        bool allowPureInstrumental = false)
        => CandidateRanker.DeduplicateTracks(
                CandidateRanker.RankSearchResults(results.ToList(), keyword, SourcePolicy, allowPureInstrumental))
            .Take(limit * 2)
            .ToList();

    public Task<string?> GetPlayUrlAsync(string trackId)
        => GetPlayUrlAsync(trackId, CancellationToken.None);

    public async Task<string?> GetPlayUrlAsync(string trackId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var deadline = DateTimeOffset.UtcNow + ResolveOverallDeadline;
        // trackId format: "source:id"：Descriptor.Id OrdinalIgnoreCase 匹配（自 FindSource 平移改写）
        var prefixedProvider = FindProvider(trackId);
        // The legacy string-only API cannot carry the expiry of a plugin grant.
        if (IsPluginTrack(trackId) || LegacyMusicData.IsUnavailable(trackId)) return null;
        if (prefixedProvider == null && trackId.Contains(':') &&
            _providers.Any(provider => trackId.StartsWith(provider.Descriptor.Id + ":", StringComparison.OrdinalIgnoreCase)))
            return null;
        if (prefixedProvider != null)
        {
            var budget = prefixedProvider.Descriptor.IsSlowSource
                ? SlowSourceTimeout
                : CapBudget(SourceTimeout, RemainingBudget(deadline));
            return ToPlayableUrl(
                prefixedProvider,
                await ResolveWithTimeout(
                    prefixedProvider, StripSourcePrefix(trackId), metadata: null, budget, cancellationToken));
        }

        // Try all sources：无前缀时才逐源尝试，且必须剥离可能存在的前缀，
        // 否则 "kugou:abc" 整串被喂给网易等源拼出无意义请求
        foreach (var provider in Volatile.Read(ref _activeProviders))
        {
            if (provider is PluginMusicProvider) continue;
            var budget = CapBudget(SourceTimeout, RemainingBudget(deadline));
            if (budget < MinSourceBudget)
            {
                Log.Debug("Play URL attempts skipped for {Id}: overall deadline exhausted", trackId);
                break;
            }

            try
            {
                var url = ToPlayableUrl(
                    provider,
                    await ResolveWithTimeout(provider, StripSourcePrefix(trackId), metadata: null, budget, cancellationToken));
                if (url != null) return url;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) { Log.Warning(ex, "Source {Name} failed for {Id}", provider.Descriptor.DisplayName, trackId); }
        }

        return null;
    }

    /// <summary>
    /// 曲目级解析（缓存读路径）：点歌/推荐/歌单等对同一曲目的重复解析命中缓存；
    /// 播放恢复/重试链路必须走 <see cref="ResolveTrackAsync"/> 并传 forceRefresh=true
    /// （AudioService 的播放刷新委托只在刷新/恢复语境调用，拿旧缓存会重试刚失败的 URL）。
    /// </summary>
    public async Task<string?> GetPlayUrlAsync(OnlineTrack track, CancellationToken cancellationToken)
        => IsPluginTrack(track.Id) ? null :
            (await GetPlayUrlCoreAsync(track, forceRefresh: false, cancellationToken).ConfigureAwait(false))?.Url;

    /// <summary>
    /// Broker 级曲目解析入口（docs/plans §3.1/§3.5）：结果显式携带（可能已回退的）实际
    /// 生效身份与元数据；forceRefresh 绕过缓存并先逐出旧值（失败不回写），刷新结果写回缓存。
    /// </summary>
    public async Task<ResolveTrackResult?> ResolveTrackAsync(
        OnlineTrack track,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        return await GetPlayUrlCoreAsync(track, forceRefresh, cancellationToken).ConfigureAwait(false);
    }

    internal Task<ResolveTrackResult?> ResolveExactEditionAsync(OnlineTrack track, CancellationToken cancellationToken)
        => GetPlayUrlCoreAsync(track, forceRefresh: true, cancellationToken, allowFallback: false);

    public async Task<PlaybackResolutionOutcome> ResolveTrackDetailedAsync(
        OnlineTrack track, bool forceRefresh, CancellationToken cancellationToken)
    {
        var previous = CurrentResolutionCapture.Value;
        var capture = new ResolutionCapture();
        CurrentResolutionCapture.Value = capture;
        try
        {
            var result = await ResolveTrackAsync(track, forceRefresh, cancellationToken).ConfigureAwait(false);
            return result == null
                ? new PlaybackResolutionOutcome(null, capture.Failure)
                : new PlaybackResolutionOutcome(result, PlaybackFailureKind.None);
        }
        finally { CurrentResolutionCapture.Value = previous; }
    }

    /// <summary>曲目解析缓存漏斗：命中直接返回；forceRefresh 读跳过且解析前逐出；
    /// 回退结果不入缓存（缓存命中不重放身份回写，防"Id 指向 A 源/URL 是 B 源直链"错位）。
    /// 声明媒体信息（编码/码率/试听）与播放头在首选源与跨源回退两条路径均随实际生效源透传。</summary>
    private async Task<ResolveTrackResult?> GetPlayUrlCoreAsync(
        OnlineTrack track,
        bool forceRefresh,
        CancellationToken cancellationToken,
        bool allowFallback = true)
    {
        var inputKey = ProviderTrackRef.FromSourceId(track.Id);
        var preferred = FindProvider(track.Id);
        if (!track.IsCurrentDjResult || (track.DjSession is { } session && preferred != session.Provider))
            return null;
        // One-shot grants: never reuse by provider/song alone across sessions, editions or quality.
        if (LegacyMusicData.IsUnavailable(track.Id))
        {
            CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.SourceUnavailable);
            return null;
        }
        var sourceBound = IsSourceBound(track.Id);
        if (sourceBound && preferred is null)
        {
            CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.SourceUnavailable);
            return null;
        }
        if (inputKey != null)
        {
            if (!forceRefresh && !sourceBound &&
                Volatile.Read(ref _activeProviders).Any(provider =>
                    provider.Descriptor.Id.Equals(inputKey.ProviderId, StringComparison.OrdinalIgnoreCase)) &&
                _mediaCache.TryGet(inputKey, out var cached) && cached != null)
                return cached;
            if (forceRefresh)
                _mediaCache.Evict(inputKey);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var deadline = DateTimeOffset.UtcNow + ResolveOverallDeadline;
        ResolvedMedia? resolved = null;
        if (preferred != null)
        {
            var preferredId = StripSourcePrefix(track.Id);
            var preferredBudget = preferred.Descriptor.IsSlowSource
                ? SlowSourceTimeout
                : CapBudget(SourceTimeout, RemainingBudget(deadline));
            resolved = await ResolveWithTimeout(
                preferred,
                preferredId,
                track.ProviderMetadata,
                preferredBudget,
                  cancellationToken);
            if (!Volatile.Read(ref _activeProviders).Contains(preferred))
                resolved = null;
        }

        var beforeId = track.Id;
        var url = preferred != null && resolved != null ? ToPlayableUrl(preferred, resolved) : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (sourceBound || !allowFallback)
                return null;
            var fallback = await ResolveFallbackAsync(track, preferred, deadline, cancellationToken).ConfigureAwait(false);
            if (fallback == null)
                return null;
            url = fallback.Value.Url;
            resolved = fallback.Value.Media;
        }
        if (string.IsNullOrWhiteSpace(url))
            return null;

        // 回退（身份被改写）的结果不入缓存；首选源命中（身份未变）的结果入缓存
        var result = BuildResolveResult(url, track, beforeId, resolved);
        if (!sourceBound && inputKey != null && string.Equals(beforeId, track.Id, StringComparison.Ordinal))
            _mediaCache.Set(inputKey, result, result.ExpiresAt);

        return result;
    }

    private static ResolveTrackResult BuildResolveResult(
        string url,
        OnlineTrack track,
        string beforeId,
        ResolvedMedia? declaredMedia = null)
    {
        var metadata = new Dictionary<string, string>(track.ProviderMetadata, StringComparer.OrdinalIgnoreCase);
        if (declaredMedia?.ReplayGain is { } gain)
            metadata["replaygain_track_gain"] = gain;
        if (declaredMedia?.AttributionMetadata is { Count: > 0 } attribution)
        {
            foreach (var (key, value) in attribution)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    metadata[key] = value;
                    track.ProviderMetadata[key] = value;
                }
            }
        }
        return new(
            url,
            ProviderTrackRef.FromSourceId(track.Id) ?? new ProviderTrackRef(string.Empty, track.Id),
            track.Source,
            metadata,
            FellBack: !string.Equals(beforeId, track.Id, StringComparison.Ordinal),
            Codec: declaredMedia?.Codec,
            BitrateKbps: declaredMedia?.BitrateKbps,
            IsPreview: declaredMedia?.IsPreview ?? false,
            Headers: declaredMedia?.Headers,
            ExpiresAt: declaredMedia?.ExpiresAt) { Grant = declaredMedia?.Grant };
    }

    /// <summary>
    /// 当前音源已经提前结束时，跳过该音源并按歌曲元数据寻找替代播放地址。
    /// 成功时同步更新 track.Id，确保后续刷新继续使用实际生效的音源。
    /// </summary>
    public async Task<string?> GetAlternativePlayUrlAsync(
        OnlineTrack track,
        CancellationToken cancellationToken)
        => (await ResolveAlternativeTrackAsync(track, cancellationToken).ConfigureAwait(false))?.Url;

    /// <summary>
    /// 跨源回退对象化解析：跳过当前音源按歌曲元数据寻源，返回替代源的 URL、音质声明值与播放头。
    /// 成功时同步更新 track 身份与元数据。
    /// </summary>
    public async Task<ResolveTrackResult?> ResolveAlternativeTrackAsync(
        OnlineTrack track,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + ResolveOverallDeadline;
        var beforeId = track.Id;
        var fallback = await ResolveFallbackAsync(track, FindProvider(track.Id), deadline, cancellationToken).ConfigureAwait(false);
        return fallback == null
            ? null
            : BuildResolveResult(fallback.Value.Url, track, beforeId, fallback.Value.Media);
    }

    /// <summary>
    /// 慢源（YouTube/yt-dlp）独立后台候选解析：使用 SlowSourceTimeout（30s）预算，
    /// 不阻塞快速播放恢复；严格排除当前已失效源，遵循熔断、安全策略与重定向校验。
    /// </summary>
    public async Task<ResolveTrackResult?> ResolveSlowAlternativeTrackAsync(
        OnlineTrack track,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsSourceBound(track.Id))
            return null;

        var excludedProvider = FindProvider(track.Id);
        var slowProviders = Volatile.Read(ref _activeProviders)
            .Where(provider => !ReferenceEquals(provider, excludedProvider) && provider.Descriptor.IsSlowSource)
            .ToArray();
        if (slowProviders.Length == 0)
            return null;

        var query = string.IsNullOrWhiteSpace(track.Artist)
            ? track.Title
            : $"{track.Title} {track.Artist}";
        if (string.IsNullOrWhiteSpace(query))
            return null;

        var beforeId = track.Id;
        var deadline = DateTimeOffset.UtcNow + SlowSourceTimeout;
        foreach (var provider in slowProviders)
        {
            var budget = CapBudget(SlowSourceTimeout, RemainingBudget(deadline));
            if (budget < MinSourceBudget)
            {
                Log.Debug("Slow playback fallback skipped: slow budget exhausted");
                break;
            }

            var candidates = await SearchForPlaybackFallbackAsync(
                provider,
                query,
                budget,
                cancellationToken).ConfigureAwait(false);
            if (candidates.Count == 0)
                continue;

            var candidate = FindBestFallbackCandidate(candidates, track, stripDecorations: false)
                ?? FindBestFallbackCandidate(candidates, track, stripDecorations: true);
            if (candidate == null)
                continue;

            var urlBudget = CapBudget(SlowSourceTimeout, RemainingBudget(deadline));
            if (urlBudget < MinSourceBudget)
                break;

            var media = await ResolveWithTimeout(
                provider,
                StripSourcePrefix(candidate.Id),
                candidate.ProviderMetadata,
                urlBudget,
                cancellationToken).ConfigureAwait(false);
            var url = ToPlayableUrl(provider, media);
            if (media == null || string.IsNullOrWhiteSpace(url) || !Volatile.Read(ref _activeProviders).Contains(provider))
                continue;

            var previousSource = excludedProvider?.Descriptor.DisplayName ?? "unknown";
            lock (_fallbackMutationGate)
            {
                track.Id = candidate.Id;
                track.Source = candidate.Source;
                track.ProviderMetadata = new Dictionary<string, string>(
                    candidate.ProviderMetadata,
                    StringComparer.OrdinalIgnoreCase);
                if (candidate.DurationMs > 0)
                    track.DurationMs = candidate.DurationMs;
            }

            Log.Information(
                "Slow background playback fallback switched {Track} from {Preferred} to {Source}",
                track.Title,
                previousSource,
                provider.Descriptor.DisplayName);
            return BuildResolveResult(url, track, beforeId, media);
        }

        return null;
    }

    private async Task<(string Url, ResolvedMedia Media)?> ResolveFallbackAsync(
        OnlineTrack track,
        IMusicProvider? excludedProvider,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsSourceBound(track.Id))
            return null;

        var query = string.IsNullOrWhiteSpace(track.Artist)
            ? track.Title
            : $"{track.Title} {track.Artist}";

        // 快速源共享同一段搜索预算并发查询；按策略重排命中即停的尝试序（覆盖优先=用户序）。
        // 这样单个坏源不会在串行链路里吃光总预算；重排只影响解析顺序，搜索仍全源并发零额外成本。
        var fastSources = ApplySourcePolicyOrder(Volatile.Read(ref _activeProviders)
            .Where(provider => provider is not PluginMusicProvider &&
                !ReferenceEquals(provider, excludedProvider) && !provider.Descriptor.IsSlowSource)
            .ToArray());
        var fastSearchBudget = CapBudget(SourceTimeout, RemainingBudget(deadline));
        if (fastSources.Length > 0 && fastSearchBudget >= MinSourceBudget)
        {
            using var fastSearchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var searches = fastSources
                .Select(async provider => (
                    Provider: provider,
                    Candidates: await SearchForPlaybackFallbackAsync(
                        provider,
                        query,
                        fastSearchBudget,
                        fastSearchCts.Token)))
                .ToArray();

            // 任务已全部启动，但按优先级逐个等待：高优先级源一旦命中即可立即解析 URL，
            // 不必等一个低优先级挂起源跑满超时。
            (string Url, ResolvedMedia Media)? resolvedFallback = null;
            try
            {
                foreach (var search in searches)
                {
                    var (provider, candidates) = await search;
                    resolvedFallback = await TryResolveFallbackCandidateAsync(
                        track,
                        provider,
                        candidates,
                        excludedProvider,
                        deadline,
                        cancellationToken);
                    if (resolvedFallback != null)
                        break;
                }
            }
            finally
            {
                // 命中、异常或调用方取消都要终止并观察其余包装任务，避免旧播放请求继续占用资源。
                fastSearchCts.Cancel();
                try
                {
                    await Task.WhenAll(searches);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // 本批次因已命中而主动取消。
                }
            }

            if (resolvedFallback != null)
                return resolvedFallback;
        }
        else if (fastSources.Length > 0)
        {
            Log.Debug("Fast playback fallback skipped: overall deadline exhausted");
        }

        // YouTube/yt-dlp 不参与自动回退：30s 子进程不能安全塞进 8s 播放恢复预算。
        return null;
    }

    /// <summary>
    /// 全局源策略重排（稳定/音质优先）：按源分级升序稳定排序，类内保持用户序；
    /// 覆盖优先返回原序（现状）。GetAlternativePlayUrlAsync / ResolveAlternativeTrackAsync 复用同一回退漏斗，一并生效。
    /// </summary>
    private IMusicProvider[] ApplySourcePolicyOrder(IMusicProvider[] providers)
    {
        var policy = SourcePolicy;
        if (policy == MusicSourcePolicy.Coverage)
            return providers;
        return providers
            .Select((provider, index) => (Provider: provider, Index: index))
            .OrderBy(entry => SourcePolicyClasses.GetClass(entry.Provider.Descriptor.Id, policy))
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Provider)
            .ToArray();
    }

    private async Task<(string Url, ResolvedMedia Media)?> TryResolveFallbackCandidateAsync(
        OnlineTrack track,
        IMusicProvider provider,
        IReadOnlyList<OnlineTrack> candidates,
        IMusicProvider? excludedProvider,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        // 两遍按原宽松口径：先精确匹配，落空再做”剥离标题修饰”的第二遍（YouTube 等源
        // 的结果标题几乎必带 “(Live)”/”(Official Music Video)” 等修饰）。每遍内按时长
        // 接近度择优（docs/plans/2026-09-15 §2），源间优先级仍由外层”命中即停”控制。
        var candidate = FindBestFallbackCandidate(candidates, track, stripDecorations: false)
            ?? FindBestFallbackCandidate(candidates, track, stripDecorations: true);
        if (candidate == null)
            return null;

        var urlBudget = CapBudget(SourceTimeout, RemainingBudget(deadline));
        if (urlBudget < MinSourceBudget)
        {
            Log.Debug("Playback fallback URL fetch skipped {Source}: overall deadline exhausted", provider.Descriptor.DisplayName);
            return null;
        }

        var media = await ResolveWithTimeout(
            provider,
            StripSourcePrefix(candidate.Id),
            candidate.ProviderMetadata,
            urlBudget,
            cancellationToken);
        var url = ToPlayableUrl(provider, media);
        if (media == null || string.IsNullOrWhiteSpace(url) || !Volatile.Read(ref _activeProviders).Contains(provider))
            return null;

        var previousSource = excludedProvider?.Descriptor.DisplayName ?? "unknown";
        // 共享 track 实例可能同时经历 URL 刷新与本回退：变更串行化，
        // 避免后写者覆盖前写者（Id 指向 A 源而实际播放 B 源直链）
        lock (_fallbackMutationGate)
        {
            track.Id = candidate.Id;
            track.Source = candidate.Source;
            track.ProviderMetadata = new Dictionary<string, string>(
                candidate.ProviderMetadata,
                StringComparer.OrdinalIgnoreCase);
            if (candidate.DurationMs > 0)
                track.DurationMs = candidate.DurationMs;
        }

        Log.Information(
            "Playback URL fallback switched {Track} from {Preferred} to {Source}",
            track.Title,
            previousSource,
            provider.Descriptor.DisplayName);
        return (url, media);
    }

    /// <summary>
    /// 单遍回退候选择优：通过该遍身份匹配的候选中按时长接近度取最高分；
    /// 严格大于才替换（并列取源内首个，保留各源自身相关性排序为 tie-breaker）。
    /// </summary>
    private OnlineTrack? FindBestFallbackCandidate(
        IReadOnlyList<OnlineTrack> candidates,
        OnlineTrack target,
        bool stripDecorations)
    {
        var targetTitle = stripDecorations
            ? CandidateRanker.PlaybackTitle(target.Title)
            : target.Title;

        OnlineTrack? best = null;
        var bestScore = double.MinValue;
        foreach (var candidate in candidates)
        {
            var candidateTitle = stripDecorations
                ? CandidateRanker.PlaybackTitle(candidate.Title)
                : candidate.Title;
            if (!MusicIdentity.IsSameSongLoose(candidateTitle, candidate.Artist, targetTitle, target.Artist))
                continue;
            if (CandidateRanker.ConflictsWithPlaybackVersion(candidate, target))
                continue;

            var score = CandidateRanker.ScoreFallbackCandidate(candidate, target, SourcePolicy);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best;
    }

    private async Task<List<OnlineTrack>> SearchWithFallback(
        IMusicProvider provider,
        string keyword,
        int limit,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool forDj = false)
    {
        var plugin = provider as PluginMusicProvider;
        if (forDj && plugin is { CanUseForDj: false }) return [];
        var generation = plugin?.Generation;
        if (!Volatile.Read(ref _activeProviders).Contains(provider))
            return new List<OnlineTrack>();
        if (GetUnconfiguredDiagnosticReason(provider) is { } reason)
        {
            AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName,
                "disabled", 0, reason));
            return new List<OnlineTrack>();
        }
        if (!_healthRegistry.CanRequest(provider.Descriptor.Id, out var remaining))
        {
            var note = AppLanguage.T(
                $"连续接口故障，暂停请求 {Math.Ceiling(remaining.TotalSeconds):0} 秒",
                $"circuit open for {Math.Ceiling(remaining.TotalSeconds):0}s after repeated transport failures");
            AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName, "disabled", 0, note)
                { RetryAfter = remaining });
            Log.Debug("Source {Name} skipped while circuit is open for {Seconds}s", provider.Descriptor.DisplayName, remaining.TotalSeconds);
            return new List<OnlineTrack>();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            var list = await provider.SearchAsync(keyword, limit, timeoutCts.Token)
                .WaitAsync(timeout, cancellationToken);
            if (generation != plugin?.Generation || !Volatile.Read(ref _activeProviders).Contains(provider))
                return new List<OnlineTrack>();
            if (forDj && plugin != null)
                foreach (var item in list) item.DjSession = (plugin, generation!.Value);
            _healthRegistry.RecordSuccess(provider.Descriptor.Id, SourceOperation.Search);
            AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName, "ok", list.Count, null));
            return list;
        }
        catch (TimeoutException)
        {
            timeoutCts.Cancel();
            _healthRegistry.RecordTransportFailure(provider.Descriptor.Id, SourceOperation.Search);
            AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName, "timeout", 0, AppLanguage.T($"超时({timeout.TotalSeconds}s)", $"timed out ({timeout.TotalSeconds}s)")));
            Log.Warning("Source {Name} search timed out after {Seconds}s", provider.Descriptor.DisplayName, timeout.TotalSeconds);
            return new List<OnlineTrack>();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (plugin != null && (generation != plugin.Generation || plugin.IsSuspended)) return [];
            _healthRegistry.RecordTransportFailure(provider.Descriptor.Id, SourceOperation.Search);
            AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName, "timeout", 0, AppLanguage.T($"超时({timeout.TotalSeconds}s)", $"timed out ({timeout.TotalSeconds}s)")));
            Log.Warning("Source {Name} search timed out after {Seconds}s", provider.Descriptor.DisplayName, timeout.TotalSeconds);
            return new List<OnlineTrack>();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { timeoutCts.Cancel(); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            if (plugin != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != plugin.Generation || plugin.IsSuspended ||
                    !Volatile.Read(ref _activeProviders).Contains(plugin)) return [];
                RecordSourceOutcome(provider.Descriptor.Id, ex, SourceOperation.Search);
                var kind = ClassifyFailure(ex);
                AddSearchReport(new SourceSearchStatus(provider.Descriptor.DisplayName, "failed", 0,
                    AppLanguage.T("插件搜索失败", "Plugin search failed"), FailureKind: kind));
                Log.Warning("Plugin {Name} search failed ({Kind})", provider.Descriptor.DisplayName, kind);
                return [];
            }
            RecordSourceOutcome(provider.Descriptor.Id, ex, SourceOperation.Search);
            AddSearchReport(new SourceSearchStatus(
                provider.Descriptor.DisplayName, "failed", 0, ex.Message, FailureKind: ClassifyFailure(ex)));
            Log.Warning(ex, "Source {Name} search failed", provider.Descriptor.DisplayName);
            return new List<OnlineTrack>();
        }
    }

    private async Task<PrimaryProbeResult> ProbePrimaryPlayabilityAsync(
        IMusicProvider provider,
        IReadOnlyList<OnlineTrack> tracks,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        using var playabilityCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        playabilityCts.CancelAfter(budget);
        try
        {
            foreach (var track in tracks.Take(3))
            {
                playabilityCts.Token.ThrowIfCancellationRequested();
                if (!track.IsCurrentDjResult) return PrimaryProbeResult.NoPlayableTrack;
                var sourceId = StripSourcePrefix(track.Id);
                var url = ToPlayableUrl(
                    provider,
                    await ResolveWithTimeout(
                        provider,
                        sourceId,
                        track.ProviderMetadata,
                        budget,
                        playabilityCts.Token,
                        // 搜索期可播性探针不做重定向探测：避免对网易/酷狗 CDN 成倍多发 GET
                        // （酷狗 20028 风控敏感）；真正播放解析时仍会逐跳复检
                        verifyRedirects: false));
                if (!string.IsNullOrWhiteSpace(url))
                    return PrimaryProbeResult.Playable;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Warning("Primary source {Name} playability check timed out", provider.Descriptor.DisplayName);
            return PrimaryProbeResult.ProbeTimeout;
        }

        return PrimaryProbeResult.NoPlayableTrack;
    }

    private enum PrimaryProbeResult
    {
        Playable,
        NoPlayableTrack,
        ProbeTimeout
    }

    private async Task<List<OnlineTrack>> SearchForPlaybackFallbackAsync(
        IMusicProvider provider,
        string query,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        if (!Volatile.Read(ref _activeProviders).Contains(provider))
            return new List<OnlineTrack>();
        if (!_healthRegistry.CanRequest(provider.Descriptor.Id, out var remaining))
        {
            Log.Debug(
                "Playback fallback search skipped {Source}: circuit open for {Seconds}s",
                provider.Descriptor.DisplayName,
                remaining.TotalSeconds);
            return new List<OnlineTrack>();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(budget);
        try
        {
            var results = await provider.SearchAsync(query, 5, timeoutCts.Token)
                .WaitAsync(budget, cancellationToken);
            if (!Volatile.Read(ref _activeProviders).Contains(provider))
                return new List<OnlineTrack>();
            _healthRegistry.RecordSuccess(provider.Descriptor.Id, SourceOperation.Search);
            return results;
        }
        catch (TimeoutException)
        {
            timeoutCts.Cancel();
            _healthRegistry.RecordTransportFailure(provider.Descriptor.Id, SourceOperation.Search);
            Log.Debug("Playback fallback search timed out for source {Source}", provider.Descriptor.DisplayName);
            return new List<OnlineTrack>();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _healthRegistry.RecordTransportFailure(provider.Descriptor.Id, SourceOperation.Search);
            Log.Debug("Playback fallback search timed out for source {Source}", provider.Descriptor.DisplayName);
            return new List<OnlineTrack>();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { timeoutCts.Cancel(); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            RecordSourceOutcome(provider.Descriptor.Id, ex, SourceOperation.Search);
            Log.Debug(ex, "Playback fallback search failed for source {Source}", provider.Descriptor.DisplayName);
            return new List<OnlineTrack>();
        }
        finally
        {
            // WaitAsync 先观察到批次取消时，显式取消内层令牌，确保取消继续传到底层音源实现。
            timeoutCts.Cancel();
        }
    }

    /// <summary>ResolvedMedia 到播放 URL 的形态转换：本地文件源回本地路径，其余逐字保留原始 URL。
    /// 本地路径往返依赖 new Uri 对 DOS 形态路径的 legacy 解析（'#'/'%' 等正确转义、
    /// LocalPath 完整还原），不要在生产/消费任一侧做额外转义（见 LocalLibraryProvider 注释）。</summary>
    private static string? ToPlayableUrl(IMusicProvider provider, ResolvedMedia? media)
        => media == null
            ? null
            : provider.Descriptor.NetworkScope == ProviderNetworkScope.LocalFileOnly && media.Uri.IsFile
                ? media.Uri.LocalPath
                : media.RawUrl;

    /// <summary>重定向每跳校验器：私有源要求跳转后仍逐字来自配置服务器；其余按公网策略校验。</summary>
    private Func<Uri, CancellationToken, Task<bool>> BuildRedirectHopValidator(IMusicProvider provider)
    {
        if (provider is PluginMusicProvider plugin)
            return (uri, token) => plugin.Allows(uri)
                ? MediaUriValidator(ProviderNetworkScope.PublicInternet, uri, token)
                : Task.FromResult(false);
        if (provider.Descriptor.NetworkScope == ProviderNetworkScope.UserConfiguredPrivateNetwork &&
            provider is IPrivateMediaOriginPolicy privateOrigin)
        {
            return (uri, _) => Task.FromResult(privateOrigin.IsAllowedMediaUri(uri));
        }
        return (uri, token) => MediaUriValidator(ProviderNetworkScope.PublicInternet, uri, token);
    }

    /// <summary>单源解析带硬超时与熔断（自 GetPlayUrlWithTimeout 两个重载合并平移：元数据可空即覆盖原字符串路径）。
    /// 成功返回已过 MediaUriPolicy 校验的 ResolvedMedia（含声明的编码/码率/试听标记），URL 形态由调用方按需转换。</summary>
    private async Task<ResolvedMedia?> ResolveWithTimeout(
        IMusicProvider provider,
        string bareTrackId,
        IReadOnlyDictionary<string, string>? metadata,
        TimeSpan budget,
        CancellationToken cancellationToken,
        bool verifyRedirects = true)
    {
        var plugin = provider as PluginMusicProvider;
        var generation = plugin?.Generation;
        if (!Volatile.Read(ref _activeProviders).Contains(provider))
            return null;
        if (!_healthRegistry.CanRequest(provider.Descriptor.Id, out var remaining))
        {
            CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.SourceUnavailable);
            Log.Debug("Source {Name} play URL skipped while circuit is open for {Seconds}s", provider.Descriptor.DisplayName, remaining.TotalSeconds);
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(budget);
        try
        {
            var resolution = await provider.ResolveAsync(
                    new ProviderTrackRef(provider.Descriptor.Id, bareTrackId),
                    metadata,
                    timeoutCts.Token)
                  .WaitAsync(budget, cancellationToken);
            if (!Volatile.Read(ref _activeProviders).Contains(provider))
                return null;
            var media = resolution.Media;
            if (media == null)
            {
                CurrentResolutionCapture.Value?.Record(resolution.Failure);
                if (resolution.Failure is PlaybackFailureKind.SourceUnavailable or PlaybackFailureKind.Timeout)
                    _healthRegistry.RecordTransportFailure(provider.Descriptor.Id, SourceOperation.Resolution);
                else
                    // 曲目不存在、需登录或仅试听仍说明接口有正常响应，不能延续传输故障熔断计数。
                    _healthRegistry.RecordBusinessResponse(provider.Descriptor.Id);
                return null;
            }
            // 播放 URL 进 LibVLC 前统一过 MediaUriPolicy（docs/plans §3.4）：
            // 本处是全部解析路径的收口点（id 级/曲目级/跨源回退/可播性探针都经此）。
            // 拒绝不记熔断（策略事件不是音源健康事件），按"无可播地址"处理让回退链继续。
            // 策略内的 DNS 复查同样受预算约束：解析器无内在超时，病态域名不能击穿整体 deadline。
            bool allowed;
            try
            {
                allowed = provider is LocalLibraryProvider { HasDocumentAccess: true } && media.Uri.Scheme == "content"
                    || await MediaUriValidator(
                        provider.Descriptor.NetworkScope,
                        media.Uri,
                        timeoutCts.Token)
                    .WaitAsync(budget, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.Timeout);
                timeoutCts.Cancel();
                Log.Warning(
                    "Source {Name} play URL policy check timed out after {Seconds}s for {Id}",
                    provider.Descriptor.DisplayName, budget.TotalSeconds, bareTrackId);
                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.Timeout);
                // 常态路径：timeoutCts（方法入口武装）先于 WaitAsync 自己的计时器触发，
                // DNS 尊重 token 时抛出的是 OCE 而非 TimeoutException。
                // 策略校验超时不是音源健康事件，同样不记熔断。
                Log.Warning(
                    "Source {Name} play URL policy check timed out after {Seconds}s for {Id}",
                    provider.Descriptor.DisplayName, budget.TotalSeconds, bareTrackId);
                return null;
            }

            if (!allowed)
            {
                CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.TransportRejected);
                Log.Warning("Provider {Name} play URL rejected by MediaUriPolicy for {Id}",
                    provider.Descriptor.DisplayName, bareTrackId);
                return null;
            }

            if (provider.Descriptor.NetworkScope == ProviderNetworkScope.UserConfiguredPrivateNetwork &&
                (provider is not IPrivateMediaOriginPolicy privateOrigin ||
                 !privateOrigin.IsAllowedMediaUri(media.Uri)))
            {
                CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.TransportRejected);
                Log.Warning("Provider {Name} play URL is outside configured server for {Id}",
                    provider.Descriptor.DisplayName, bareTrackId);
                return null;
            }

            if (verifyRedirects && provider.Descriptor.NetworkScope != ProviderNetworkScope.LocalFileOnly)
            {
                // 重定向逐跳复检（观察型）：独立 2s 短预算快速失败——探测不可得（超时/异常/4xx/5xx）
                // 一律放行原 URL，只拒绝"观察到的违规跳转"，不拖慢解析主链路也不因探测惩罚播放
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
                probeCts.CancelAfter(RedirectProbeBudget);
                var redirectWalk = await EffectiveRedirectGuard.VerifyAsync(
                        media.Uri,
                        BuildRedirectHopValidator(provider),
                        probeCts.Token)
                    .WaitAsync(budget, cancellationToken).ConfigureAwait(false);

                if (redirectWalk == RedirectWalkResult.Rejected ||
                    (plugin != null && redirectWalk != RedirectWalkResult.Verified))
                {
                    // 与初始策略拒绝同口径：策略事件不是音源健康事件，不记熔断，让回退链继续
                    CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.TransportRejected);
                    Log.Warning("Provider {Name} play URL redirect chain rejected for {Id}",
                        provider.Descriptor.DisplayName, bareTrackId);
                    return null;
                }
            }

            if (plugin != null && (!IsProviderEnabled(provider.Descriptor.Id) ||
                media.Grant?.ValidFor(media.Track.ToSourceId(), media.RawUrl) != true))
            {
                CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.TransportRejected);
                return null;
            }
            _healthRegistry.RecordSuccess(provider.Descriptor.Id, SourceOperation.Resolution);
            return media;
        }
        catch (TimeoutException)
        {
            CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.Timeout);
            timeoutCts.Cancel();
            _healthRegistry.RecordTransportFailure(provider.Descriptor.Id, SourceOperation.Resolution);
            Log.Warning("Source {Name} play URL timed out after {Seconds}s for {Id}", provider.Descriptor.DisplayName, budget.TotalSeconds, bareTrackId);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (plugin != null && (generation != plugin.Generation || plugin.IsSuspended))
            {
                CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.SourceUnavailable);
                return null;
            }
            CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.Timeout);
            _healthRegistry.RecordTransportFailure(provider.Descriptor.Id, SourceOperation.Resolution);
            Log.Warning("Source {Name} play URL timed out after {Seconds}s for {Id}", provider.Descriptor.DisplayName, budget.TotalSeconds, bareTrackId);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { timeoutCts.Cancel(); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            CurrentResolutionCapture.Value?.Record(PlaybackFailureKind.SourceUnavailable);
            RecordSourceOutcome(provider.Descriptor.Id, ex, SourceOperation.Resolution);
            if (plugin != null)
                Log.Debug("Plugin {Name} playback request failed", provider.Descriptor.DisplayName);
            else Log.Debug(ex, "Source {Name} play URL failed for {Id}", provider.Descriptor.DisplayName, bareTrackId);
            return null;
        }
    }

    private void RecordSourceOutcome(string providerId, Exception exception, SourceOperation operation)
    {
        // 业务拒绝仍证明请求/响应链路健康，应打断此前的连续传输失败计数。
        if (exception is MusicSourceBusinessException)
            _healthRegistry.RecordBusinessResponse(providerId);
        else
            _healthRegistry.RecordTransportFailure(providerId, operation);
    }

    private static MusicSourceFailureKind ClassifyFailure(Exception exception)
        => exception is MusicSourceBusinessException business ? business.Kind : MusicSourceFailureKind.None;

    private static TimeSpan RemainingBudget(DateTimeOffset deadline)
        => deadline - DateTimeOffset.UtcNow;

    private static TimeSpan CapBudget(TimeSpan budget, TimeSpan remaining)
        => remaining < budget ? remaining : budget;

    /// <summary>按持久化 SourceId 的 "source:" 前缀路由到对应 Provider（Descriptor.Id OrdinalIgnoreCase）。</summary>
    private IMusicProvider? FindProvider(string trackId)
    {
        var parts = trackId.Split(':', 2);
        if (parts.Length != 2)
            return null;

        return Volatile.Read(ref _activeProviders).FirstOrDefault(p =>
            p.Descriptor.Id.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
    }

    private static string StripSourcePrefix(string trackId)
    {
        var parts = trackId.Split(':', 2);
        return parts.Length == 2 ? parts[1] : trackId;
    }

    private void AddSearchReport(SourceSearchStatus status)
    {
        // 逐源报告会透传到 UI 与日志：异常文本可能带上游 URL/凭据参数，入库前统一脱敏
        var sanitized = status with
        {
            Error = SensitiveDataSanitizer.Sanitize(status.Error),
            Note = SensitiveDataSanitizer.Sanitize(status.Note)
        };
        lock (_reportGate)
            (CurrentSearchReport.Value ?? _lastSearchReport).Add(sanitized);
    }

    private void AnnotateReport(string sourceName, string note)
    {
        lock (_reportGate)
        {
            var target = CurrentSearchReport.Value ?? _lastSearchReport;
            var index = target.FindIndex(s => s.Name == sourceName);
            if (index >= 0)
                target[index] = target[index] with { Note = note };
        }
    }
}
