using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services;

public class RecommendationService : IRecommendationService
{
    private readonly ILLMService _llm;
    private readonly IMusicSearchService _musicSearch;
    internal Music.IMusicSourceBroker? RematchBroker => _musicSearch as Music.IMusicSourceBroker;
    internal LLMService.Usage? ModelUsage => (_llm as LLMService)?.SessionUsage;

    internal readonly record struct SelectionStats(long Programs, long Playable, long Repeats,
        long Discovery, long Preferred, long WithPreference);
    private SelectionStats _selection;
    private readonly object _selectionGate = new();
    internal SelectionStats SessionSelection { get { lock (_selectionGate) return _selection; } }

    internal (int? Percent, DateTime? Until) Discovery
    {
        get
        {
            lock (_stateGate)
            {
                GetActiveStationTasteUnsafe();
                return (_discovery, _discoveryUntil);
            }
        }
    }

    internal void SetDiscovery(int? percent)
    {
        if (percent is not (null or 25 or 50 or 75)) throw new ArgumentOutOfRangeException(nameof(percent));
        CancellationTokenSource? stale;
        lock (_stateGate)
        {
            GetActiveStationTasteUnsafe();
            _discovery = percent;
            _discoveryUntil = percent == null ? null : _clock() + StationTasteRules.DefaultTtl;
            CurrentProgram = null;
            stale = InvalidatePrefetchUnsafe();
        }
        CancelQuietly(stale);
    }
    private readonly IListeningProfileService? _profile;
    private readonly Func<DateTime> _clock;
    internal RecentMusicHistory? LocalHistory { get; init; }
    private readonly List<UserMusicFeedback> _feedback = new();
    private readonly List<Track> _recentlyPlayed = new();
    private readonly HashSet<string> _returnedTrackIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _programGate = new(1, 1);
    private readonly object _stateGate = new();
    private string? _moodBias;
    private StationTaste _stationTaste;
    private DateTime? _stationTasteExpiresAt;
    internal Func<string?>? FavoriteArtistProvider { get; init; }
    private string? _preferArtist, _avoidArtist;
    private int? _discovery;
    private DateTime? _artistUntil, _discoveryUntil;

    internal static bool IsStationFeedback(string text) => text.Trim().TrimEnd('。', '!', '！', '.').ToLowerInvariant() is
        "这首不错，多来点类似的" or "多来点类似的" or "more like this" or
        "最近别推荐这个歌手" or "skip this artist" or "多探索新歌手" or "more discovery" or
        "多听熟悉的歌手" or "more familiar artists" or "均衡探索" or "balanced discovery";

    internal string StationFeedback(string text, Track? current)
    {
        var command = text.Trim().TrimEnd('。', '!', '！', '.').ToLowerInvariant();
        var ratio = command switch
        {
            "多探索新歌手" or "more discovery" => 75,
            "多听熟悉的歌手" or "more familiar artists" => 25,
            "均衡探索" or "balanced discovery" => 50,
            _ => (int?)null
        };
        if (ratio != null)
        {
            SetDiscovery(ratio);
            return AppLanguage.T($"接下来 4 小时，新歌手目标占比为 {ratio}%，候选不足时灵活补齐。",
                $"For 4 hours, aim for {ratio}% unfamiliar artists when available.");
        }
        var artist = ArtistKey(current?.Artist);
        if (artist.Length == 0 || current!.IsPodcastEpisode || current.IsLiveStream)
            return AppLanguage.T("请先播放有歌手信息的歌曲。", "Play a song with an artist first.");
        CancellationTokenSource? stale;
        var avoid = command is "最近别推荐这个歌手" or "skip this artist";
        lock (_stateGate)
        {
            GetActiveStationTasteUnsafe();
            _avoidArtist = avoid ? artist : null;
            _preferArtist = avoid ? null : artist;
            _artistUntil = _clock() + StationTasteRules.DefaultTtl;
            CurrentProgram = null;
            stale = InvalidatePrefetchUnsafe();
        }
        CancelQuietly(stale);
        return avoid ? AppLanguage.T("接下来 4 小时自动推荐会避开这位歌手。", "I'll skip this artist for 4 hours.")
                    : AppLanguage.T("接下来 4 小时优先从这位歌手的作品中选歌。", "I'll favor this artist for 4 hours.");
    }
    private RadioSceneMode _sceneMode = RadioSceneMode.Default;

    // 节目单容量与单搜索词入单上限：单个搜索词（往往锚当前在播歌手）最多占 2 席，
    // 其余候选顺延；全部词消费完仍不满时再全局回填
    internal const int ProgramSize = 5;
    private const int PerQueryLimit = 2;
    // 低水位预编排门槛：剩余可用候选 ≤ 1（播到倒数第二首或最后一首）即提前在后台编排下一组，
    // 避免切到末尾时才现场等待 LLM + 音源搜索
    private const int PrefetchLowWatermark = 1;
    // 预编排失败或空单后的冷却窗口，避免离线/无音源时高频重复触发
    private static readonly TimeSpan PrefetchFailureCooldown = TimeSpan.FromSeconds(30);
    // 预编排缓冲存活期：缓冲里的播放链接是生成时刻解析的，暂停很久后再提升会拿到老链接，过期则丢弃改走现场生成
    private static readonly TimeSpan PrefetchBufferTtl = TimeSpan.FromMinutes(15);
    private DateTime _prefetchedAt;

    private long _programGeneration;
    private bool _isCreatingProgram;
    private RadioProgram? _prefetchedProgram;
    private Task<RadioProgram?>? _inFlightPrefetchTask;
    private long _inFlightPrefetchGeneration;
    private CancellationTokenSource? _prefetchCts;
    private DateTime? _lastEmptyPrefetchAt;
    private long _lastEmptyPrefetchGeneration;

    public RecommendationService(ILLMService llm, IMusicSearchService musicSearch)
        : this(llm, musicSearch, profile: null)
    {
    }

    public RecommendationService(
        ILLMService llm,
        IMusicSearchService musicSearch,
        IListeningProfileService? profile,
        Func<DateTime>? clock = null)
    {
        _llm = llm;
        _musicSearch = musicSearch;
        _profile = profile;
        _clock = clock ?? (() => DateTime.Now);
    }

    public RadioProgram? CurrentProgram { get; private set; }
    internal TimeSpan QueryTimeout { get; init; } = TimeSpan.FromSeconds(6);
    private long _queryRetryAt;
    private sealed record RecentQueries(string Key, DateTime SavedAt, string[] Values);
    private RecentQueries? _recentQueries;
    internal Func<string>? ActiveDjId { get; init; }
    internal ListeningProfileService? LocalProfile => _profile as ListeningProfileService;

    internal RadioProgram? RemainingProgram()
    {
        var blacklist = GetBlacklistSnapshot();
        lock (_stateGate)
        {
            GetActiveStationTasteUnsafe();
            if (CurrentProgram is not { } program) return null;
            bool Eligible(RecommendedTrack p) => p.IsPlayable &&
                !IsDislikedUnsafe(p.Track, blacklist) && !IsExcluded(p.Track, _recentlyPlayed);
            var remaining = program.Tracks.Where(p => Eligible(p) && !IsAlreadyReturnedUnsafe(p.Track)).ToList();
            if (remaining.Count == 0)
            {
                // 与曲终提升预编排时使用同样的有效期。查看预告不能消耗下一期。
                DropExpiredPrefetchUnsafe();
                if (_prefetchedProgram is { } ready)
                {
                    program = ready;
                    remaining = ready.Tracks.Where(Eligible).ToList();
                }
            }
            return new RadioProgram
            {
                Title = program.Title,
                Context = program.Context,
                Tracks = remaining
            };
        }
    }
    internal bool HasPrefetchedProgram
    {
        get
        {
            lock (_stateGate)
            {
                GetActiveStationTasteUnsafe();
                DropExpiredPrefetchUnsafe();
                return _prefetchedProgram != null;
            }
        }
    }
    public IReadOnlyCollection<UserMusicFeedback> FeedbackHistory
    {
        get
        {
            lock (_stateGate)
                return _feedback.ToArray();
        }
    }

    public IReadOnlyCollection<Track> RecentlyPlayed
    {
        get
        {
            lock (_stateGate)
                return _recentlyPlayed.ToArray();
        }
    }

    public Task<RadioProgram> CreateProgramAsync(RecommendationRequest request)
        => CreateProgramAsync(request, CancellationToken.None);

    public Task<RadioProgram> CreateProgramAsync(
        RecommendationRequest request,
        CancellationToken cancellationToken)
        => CreateProgramAsync(request, ProgramSize, cancellationToken);

    // 开台只等第一首可播曲目，开播后由已有的低水位预取补齐下一期。
    internal Task<RadioProgram> CreateOpeningProgramAsync(RecommendationRequest request, CancellationToken cancellationToken)
        => CreateProgramAsync(request, 1, cancellationToken);

    private async Task<RadioProgram> CreateProgramAsync(
        RecommendationRequest request, int targetSize, CancellationToken cancellationToken)
    {
        await _programGate.WaitAsync(cancellationToken);
        try
        {
            return await CreateProgramCoreAsync(request, cancellationToken, targetSize);
        }
        finally
        {
            _programGate.Release();
        }
    }

    private async Task<RadioProgram> CreateProgramCoreAsync(
        RecommendationRequest request,
        CancellationToken cancellationToken, int targetSize = ProgramSize)
    {
        CancellationTokenSource? stalePrefetchCts;
        lock (_stateGate)
        {
            _isCreatingProgram = true;
            stalePrefetchCts = InvalidatePrefetchUnsafe();
        }
        CancelQuietly(stalePrefetchCts);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long generation;
                lock (_stateGate)
                {
                    GetActiveStationTasteUnsafe();
                    generation = _programGeneration;
                }
                var program = await BuildProgramSnapshotAsync(request, additionalExcluded: null, cancellationToken, targetSize);
                lock (_stateGate)
                {
                    // 前台编排也可能在等待网络时被新的口味或场景作废。
                    GetActiveStationTasteUnsafe();
                    if (generation != _programGeneration) continue;
                    _returnedTrackIds.Clear();
                    CurrentProgram = program;
                    return program;
                }
            }
        }
        finally
        {
            lock (_stateGate)
                _isCreatingProgram = false;
        }
    }

    // 手动编排晨晚节目不替换当前节目、预取任务或已播游标。
    internal Task<RadioProgram> BuildDailyAsync(DateTime slot, CancellationToken token) =>
        BuildProgramSnapshotAsync(new RecommendationRequest { UserIntentKey = RecommendationIntentKeys.ContinueStation },
            null, token, scheduled: slot);

    internal string WeeklyRecap() => (_profile as ListeningProfileService)?.WeeklyRecap()
        ?? AppLanguage.T("暂无收听记录。", "Listening history unavailable.");

    internal string Welcome(string dj) => StationCompanion.Welcome(_profile, dj, _clock());

    internal Task<RadioProgram> BuildAlternativesAsync(RecommendationRequest request, int count, CancellationToken token)
        => BuildProgramSnapshotAsync(request, null, token, count);

    internal Task<RadioProgram> BuildSceneAsync(string theme, CancellationToken token) =>
        BuildProgramSnapshotAsync(new RecommendationRequest { UserIntentKey = RecommendationIntentKeys.ContinueStation },
            null, token, theme: theme);

    internal static string? TransitionTheme(RadioProgram? program, Track next)
    {
        if (program == null || string.IsNullOrWhiteSpace(next.SourceId) ||
            program.Context.UserIntentKey != RecommendationIntentKeys.ContinueStation) return null;
        var tracks = program.Tracks.Where(t => t.IsPlayable).ToArray();
        var index = Array.FindIndex(tracks, t => t.Track.SourceId == next.SourceId);
        if (index < 0 || tracks.Length < 2) return null;
        var atmosphere = LocalizeTimeOfDay(program.Context.TimeOfDay);
        return index == 0 ? AppLanguage.T($"{atmosphere}序曲", $"{atmosphere} opening set")
            : index == tracks.Length - 1 ? AppLanguage.T($"{atmosphere}尾声", $"{atmosphere} finale")
            : AppLanguage.T($"{atmosphere}随想", $"{atmosphere} interlude");
    }

    private async Task<RadioProgram> BuildProgramSnapshotAsync(
        RecommendationRequest request,
        IReadOnlyList<Track>? additionalExcluded,
        CancellationToken cancellationToken, int targetSize = ProgramSize, DateTime? scheduled = null, string? theme = null)
    {
        string? moodBias;
        var automatic = request.UserIntentKey == RecommendationIntentKeys.ContinueStation ||
            (string.IsNullOrWhiteSpace(request.UserIntentKey) && string.IsNullOrWhiteSpace(request.UserIntent));
        StationTaste taste;
        string? preferred, avoided;
        int? discovery;
        RadioSceneMode sceneMode;
        lock (_stateGate)
        {
            moodBias = _moodBias;
            sceneMode = _sceneMode;
            var activeTaste = GetActiveStationTasteUnsafe();
            taste = automatic && sceneMode is not (RadioSceneMode.Focus or RadioSceneMode.Sleep)
                ? activeTaste : StationTaste.Default;
            preferred = automatic && sceneMode == RadioSceneMode.Default ? _preferArtist : null;
            avoided = automatic ? _avoidArtist : null;
            discovery = automatic && sceneMode == RadioSceneMode.Default ? _discovery : null;
        }
        if (theme != null && sceneMode == RadioSceneMode.Default)
            moodBias = taste == StationTaste.Default ? theme : $"{theme} {taste.Hint()}";
        else if (taste != StationTaste.Default)
            moodBias = taste == StationTaste.Gentler ? "calm" : taste.Hint();
        else if (scheduled is { } slot && string.IsNullOrWhiteSpace(moodBias) && sceneMode == RadioSceneMode.Default)
            moodBias = BuildDailyMoodBias(slot);

        // 口味摘要后台刷新：内部自带水位/退避/全异常内吞，当次节目单仍用旧摘要
        if (_profile != null)
            _ = _profile.RefreshDigestAsync(cancellationToken);

        var now = scheduled ?? _clock();
        var context = BuildContext(moodBias, sceneMode, request, now);
        var currentTimeBand = ListeningPersona.ResolveTimeBand(now);
        var allowPureInstrumental = sceneMode == RadioSceneMode.Focus ||
                                    string.Equals(context.Mood, "focus", StringComparison.OrdinalIgnoreCase);
        var filterAgitated = sceneMode is RadioSceneMode.Focus or RadioSceneMode.Sleep ||
                             string.Equals(context.Mood, "calm", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(context.Mood, "focus", StringComparison.OrdinalIgnoreCase);
        var profileSnapshot = GetUsableProfileSnapshot();
        var downrank = automatic && profileSnapshot != null
            ? profileSnapshot.AvoidArtists.Select(a => ArtistKey(a.Artist)).Where(a => a.Length > 0).ToHashSet()
            : null;
        var affinity = automatic && profileSnapshot != null
            ? profileSnapshot.TopArtists.Select(a => ArtistKey(a.Artist)).Where(a => a.Length > 0).ToHashSet()
            : null;
        if (automatic && sceneMode == RadioSceneMode.Default && theme == null && preferred == null &&
            ActiveDjId != null && LocalProfile?.RememberedArtists(ActiveDjId()) is { Length: > 0 } saved)
        {
            foreach (var key in saved.Select(ArtistKey))
                if (key.Length > 0 && downrank?.Contains(key) != true) (affinity ??= new()).Add(key);
        }
        var weights = automatic && sceneMode == RadioSceneMode.Default && theme == null && preferred == null &&
            LocalProfile is { Enabled: true } local ? local.RecentArtistWeights() : null;
        if (weights != null)
            foreach (var artist in request.Favorites.Select(t => ArtistKey(t.Artist)).Where(a => a.Length > 0).Distinct())
                weights[artist] = weights.GetValueOrDefault(artist) + 1;
        var reuseQueries = automatic && additionalExcluded == null && request.ExcludedTracks.Count == 0 &&
            scheduled == null && theme == null;
        var queries = await GenerateQueriesAsync(request, context, moodBias, sceneMode, profileSnapshot, currentTimeBand, taste, reuseQueries, cancellationToken);
        if (theme != null && sceneMode == RadioSceneMode.Default)
            queries = queries.Prepend(theme).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
        var excluded = BuildExcludedTracks(request);
        if (additionalExcluded is { Count: > 0 })
            excluded.AddRange(additionalExcluded);

        var tracks = new List<RecommendedTrack>();
        var playableCount = 0;
        var attemptedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deferred = new List<(OnlineTrack Result, string Query)>();
        Track[] recent = [];
        if (LocalHistory != null && automatic)
        {
            try { recent = (await LocalHistory.ReadAsync().WaitAsync(cancellationToken)).Take(20).ToArray(); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                Log.Debug("Recent music unavailable for ranking");
            }
        }
        var repeats = new List<(OnlineTrack Result, string Query)>();
        var anchor = request.CurrentTrack ?? request.RecentlyPlayed.LastOrDefault() ?? recent.FirstOrDefault();
        if (automatic && request.CurrentTrack is { } current)
            recent = [current, .. recent];
        var heard = recent.Select(t => RecordingKey(t.Title, t.Artist)).OfType<string>().ToHashSet();
        bool IsRecent(string title, string artist) => heard.Count > 0 &&
            RecordingKey(title, artist) is { } key && heard.Contains(key);
        var previousArtist = automatic ? ArtistKey(anchor?.Artist) : "";
        var familiar = recent.Concat(request.RecentlyPlayed).Concat(request.Favorites)
            .Select(t => ArtistKey(t.Artist)).Where(a => a.Length > 0).ToHashSet();
        if (profileSnapshot != null)
            foreach (var top in profileSnapshot.TopArtists) familiar.Add(ArtistKey(top.Artist));
        if (weights != null)
            foreach (var (artist, weight) in weights)
                if (weight > 0) familiar.Add(artist);
        var discoveries = 0;
        var triedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries)
        {
            if (playableCount >= targetSize) break;

            cancellationToken.ThrowIfCancellationRequested();
            var results = await SearchMusicAsync(query, 8, allowPureInstrumental, cancellationToken);
            await AddQueryAsync(query, results, refill: false);
        }

        // Keep overflow ahead of recent recordings. Only retry a primary search
        // when its first actual resolution was deferred to this pass.
        foreach (var group in deferred.GroupBy(x => x.Query).Concat(repeats.GroupBy(x => x.Query)))
        {
            if (playableCount >= targetSize) break;
            await AddQueryAsync(group.Key, group.Select(x => x.Result).ToList(), refill: true);
        }

        async Task AddQueryAsync(string query, List<OnlineTrack> results, bool refill)
        {
            var before = playableCount;
            var start = tracks.Count;
            var attempted = false;
            await AddBatchAsync(results);
            if (attempted && results[0].DjAlternatives is { } alternatives &&
                triedQueries.Add(query) && playableCount == before)
            {
                var backups = await alternatives(cancellationToken);
                if (backups.Count > 0)
                {
                    // Failed placeholders must not block the same recording on a working source.
                    var failed = tracks.GetRange(start, tracks.Count - start);
                    tracks.RemoveRange(start, failed.Count);
                    var pending = repeats.Count;
                    await AddBatchAsync(backups);
                    if (playableCount == before && tracks.Count == start && repeats.Count == pending)
                        tracks.AddRange(failed);
                }
            }

            async Task AddBatchAsync(List<OnlineTrack> batch)
            {
                var addedForQuery = 0;
                // 首曲只在当前批次内重排，避免小曲库为排重多等一轮网络。
                var seenArtists = new HashSet<string>();
                var candidates = batch.Select(item =>
                {
                    var artist = automatic ? ArtistKey(item.Artist) : "";
                    var repeat = recent.Length > 0 && (IsExcluded(item, recent) || IsRecent(item.Title, item.Artist));
                    var duplicateArtist = artist.Length > 0 && !repeat && !seenArtists.Add(artist);
                    return (Item: item, Repeat: repeat, Artist: artist, DuplicateArtist: duplicateArtist);
                });
                var ranked = refill ? candidates : candidates.OrderBy(x => x.Repeat)
                  .ThenBy(x => preferred != null && x.Artist != preferred)
                  .ThenBy(x => downrank?.Contains(x.Artist) == true)
                  .ThenBy(x => weights?.GetValueOrDefault(x.Artist) < 0)
                  .ThenBy(x => previousArtist.Length > 0 && x.Artist == previousArtist)
                  .ThenBy(x => x.DuplicateArtist)
                  .ThenByDescending(x => affinity?.Contains(x.Artist) == true)
                  .ThenByDescending(x => weights?.GetValueOrDefault(x.Artist) ?? 0);
                var pool = ranked.ToList();
                while (pool.Count > 0)
                {
                    if (playableCount >= targetSize) break;
                    var index = 0;
                    if (discovery is int percent && preferred == null && familiar.Count > 0)
                    {
                        var wantNew = (playableCount + 1) * percent >= discoveries * 100 + 50;
                        index = Math.Max(0, pool.FindIndex(x => x.Repeat == pool[0].Repeat &&
                            x.Artist.Length > 0 && familiar.Contains(x.Artist) != wantNew));
                    }
                    var (result, repeat, artist, _) = pool[index];
                    pool.RemoveAt(index);
                    if (artist == avoided) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (taste == StationTaste.Brighter && StationTasteRules.AvoidSadTitle(result.Title)) continue;
                    if (!IsEligibleCandidate(result, query, excluded, allowPureInstrumental, filterAgitated))
                        continue;

                    var key = automatic ? RecordingKey(result.Title, result.Artist) : null;
                    bool Matches(RecommendedTrack entry) => IsSameOnlineTrack(entry.Track, result) ||
                        (key != null && key == RecordingKey(entry.Track.Title, entry.Track.Artist));
                    if (tracks.Any(t => t.IsPlayable && Matches(t))) continue;

                    if (!refill && targetSize > 1 && repeat)
                    {
                        repeats.Add((result, query));
                        continue;
                    }
                    if (!refill && addedForQuery >= PerQueryLimit)
                    {
                        deferred.Add((result, query));
                        continue;
                    }

                    // 失败只排除已尝试的音源条目。同曲的其他音源仍有机会替换占位。
                    if (!string.IsNullOrWhiteSpace(result.Id) && !attemptedIds.Add(result.Id)) continue;
                    attempted = true;
                    var placeholder = tracks.Find(t => !t.IsPlayable && Matches(t));
                    if (await TryAddCandidateAsync(result, context, tracks, playableCount, placeholder, cancellationToken))
                    {
                        if (!familiar.Contains(artist)) discoveries++;
                        tracks[^1].SelectionBasis = artist == preferred ? "feedback" :
                            repeat ? "revisit" : !automatic || familiar.Count == 0 || artist.Length == 0 ? null :
                            familiar.Contains(artist) ? "familiar" : "discovery";
                        playableCount++;
                        addedForQuery++;
                        previousArtist = artist;
                    }
                }
            }
        }

        tracks = tracks
            .OrderByDescending(x => x.IsPlayable)
            .ThenByDescending(x => x.Score)
            .Take(ProgramSize)
            .ToList();
        if (automatic) SpaceArtists(tracks, anchor, track =>
        {
            var artist = ArtistKey(track.Artist);
            return IsExcluded(track, recent) || IsRecent(track.Title, track.Artist) ||
                (artist != preferred && (downrank?.Contains(artist) == true || weights?.GetValueOrDefault(artist) < 0));
        });

        var program = new RadioProgram
        {
            Title = BuildProgramTitle(context),
            Context = context,
            Tracks = tracks,
            DjOpening = BuildProgramOpening(tracks)
        };
        ApplyLocalization(program);
        if (automatic)
        {
            var picks = tracks.Where(t => t.IsPlayable).ToArray();
            var repeatsCount = picks.Count(t => IsExcluded(t.Track, recent) || IsRecent(t.Track.Title, t.Track.Artist));
            var preferredCount = preferred == null ? 0 : picks.Count(t => ArtistKey(t.Track.Artist) == preferred);
            lock (_selectionGate)
                _selection = new(_selection.Programs + 1, _selection.Playable + picks.Length,
                    _selection.Repeats + repeatsCount, _selection.Discovery + picks.Count(t => t.SelectionBasis == "discovery"),
                    _selection.Preferred + preferredCount, _selection.WithPreference + (preferred == null ? 0 : picks.Length));
        }
        return program;
    }

    private static string ArtistKey(string? artist) =>
        string.IsNullOrWhiteSpace(artist) ? "" : MusicIdentity.NormalizeMusicText(artist);

    // 自动推荐用同一录音标识做历史降权和节目内去重，保留现场、翻唱和混音等版本差异。
    private static string? RecordingKey(string title, string artist)
    {
        var singer = ArtistKey(artist);
        if (singer.Length == 0 || string.IsNullOrWhiteSpace(title)) return null;
        var name = MusicIdentity.NormalizeMusicText(Regex.Replace(title,
            @"[（(【\[]\s*(?:official (?:audio|video|music video)|mv|hq|hd|官方MV)\s*[）)】\]]\s*$",
            "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        return name.Length == 0 ? null : singer + "\n" + name;
    }

    // 只合并明确的中英文风格标签，不根据歌手或音源猜测风格。
    private static string StyleKey(Track? track)
    {
        if (track == null) return "";
        if (track.ProviderMetadata.TryGetValue("genre", out var genre) && !string.IsNullOrWhiteSpace(genre))
            return NormalizeStyle(genre);
        // Only use explicit style labels. A shared mood or a provider name says nothing about genre.
        var label = Regex.Match(track.Title, @"[（(【\[]\s*(爵士|jazz|摇滚|rock|lo[ -]?fi|民谣|folk|r&b|电子|edm|钢琴|piano)\s*[）)】\]]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Groups[1].Value;
        return NormalizeStyle(label);
    }

    private static string NormalizeStyle(string label) => ArtistKey(label) switch
    {
        "爵士" => "jazz",
        "摇滚" => "rock",
        "民谣" => "folk",
        "钢琴" => "piano",
        var style => style
    };

    internal static void SpaceArtists(List<RecommendedTrack> tracks, Track? anchor, Func<Track, bool> isDeprioritized)
    {
        // 每期最多五首，最多检查 120 种顺序。先减少相邻同歌手，再减少同风格，
        // 同分按原推荐顺序取第一组。近期听过或降权的曲目不能越过原本排在前面的普通候选。
        var picks = tracks.Take(ProgramSize).TakeWhile(p => p.IsPlayable).ToArray();
        var artists = picks.Select(p => ArtistKey(p.Track.Artist)).ToArray();
        var styles = picks.Select(p => StyleKey(p.Track)).ToArray();
        var deferred = picks.Select(p => isDeprioritized(p.Track)).ToArray();
        var order = new int[picks.Length];
        var best = new int[picks.Length];
        var bestCost = int.MaxValue;
        Search(0, 0, ArtistKey(anchor?.Artist), StyleKey(anchor), 0);
        for (int i = 0; i < best.Length; i++)
        {
            tracks[i] = picks[best[i]];
            tracks[i].Score = ProgramScore(i);
        }

        void Search(int slot, int used, string previous, string style, int cost)
        {
            if (cost >= bestCost) return;
            if (slot == picks.Length)
            {
                bestCost = cost;
                order.CopyTo(best, 0);
                return;
            }
            var freshWaiting = false;
            for (int i = 0; i < picks.Length; i++)
            {
                if ((used & (1 << i)) != 0) continue;
                if (deferred[i] && freshWaiting) continue;
                if (!deferred[i]) freshWaiting = true;
                var artistPenalty = previous.Length > 0 && artists[i] == previous ? ProgramSize + 1 : 0;
                var stylePenalty = style.Length > 0 && styles[i] == style ? 1 : 0;
                order[slot] = i;
                Search(slot + 1, used | (1 << i), artists[i], styles[i], cost + artistPenalty + stylePenalty);
            }
        }
    }

    private static double ProgramScore(int index) => 1.0 - (index + 1) * 0.05;

    private static bool IsEligibleCandidate(
        OnlineTrack result,
        string query,
        IEnumerable<Track> excluded,
        bool allowPureInstrumental,
        bool filterAgitated)
        => !IsExcluded(result, excluded) &&
           // 过滤伴奏/翻唱/电音DJ/加速版等非预期特殊版本
           !CandidateRanker.IsUnwantedVersion(result, query, allowPureInstrumental: allowPureInstrumental) &&
           !(filterAgitated && CandidateRanker.IsAgitatedVersion(result));

    /// <summary>
    /// 解析并入单：可播入正式条目返回 true；不可播按既有契约登记占位展示条目返回 false。
    /// Score 衰减按传入的当前可播计数 + 1 计算，调用方 true 返回后必须立即递增计数，
    /// 保证回填曲目接续衰减、不反超先入单曲。
    /// </summary>
    private async Task<bool> TryAddCandidateAsync(
        OnlineTrack result,
        ListeningContext context,
        List<RecommendedTrack> tracks,
        int playableCount,
        RecommendedTrack? placeholder,
        CancellationToken cancellationToken)
    {
        var track = await ResolvePlayableTrackAsync(result, cancellationToken);
        if (track == null)
        {
            // 占位展示上限（与 ProgramSize 恰同值但是独立约束，勿合并）
            if (placeholder != null || tracks.Count(x => !x.IsPlayable) >= 5)
                return false;

            tracks.Add(new RecommendedTrack
            {
                Track = result.ToTrack(string.Empty),
                Source = GetSourceDisplayName(result),
                IsPlayable = false,
                Score = 0.1,
                Tags = BuildTags(context, result),
                Reason = BuildUnavailableReason()
            });
            return false;
        }

        if (placeholder != null) tracks.Remove(placeholder);
        tracks.Add(new RecommendedTrack
        {
            Track = track,
            Source = GetSourceDisplayName(result),
            PlayUrl = track.FilePath,
            IsPlayable = true,
            Score = ProgramScore(playableCount),
            Tags = BuildTags(context, result),
            Reason = BuildReason(context)
        });
        return true;
    }

    public Task<Track?> GetNextTrackAsync(RecommendationRequest request)
        => GetNextTrackAsync(request, CancellationToken.None);

    public Task<Track?> GetNextTrackAsync(
        RecommendationRequest request,
        CancellationToken cancellationToken)
        => GetNextTrackAsync(request, cancellationToken, ProgramSize);

    internal Task<Track?> GetOpeningTrackAsync(RecommendationRequest request, CancellationToken cancellationToken)
        => GetNextTrackAsync(request, cancellationToken, 1);

    private async Task<Track?> GetNextTrackAsync(
        RecommendationRequest request, CancellationToken cancellationToken, int targetSize)
    {
        await _programGate.WaitAsync(cancellationToken);
        try
        {
            var blacklistSnapshot = GetBlacklistSnapshot();
            var excluded = BuildExcludedTracks(request, blacklistSnapshot);
            Task<RadioProgram?>? inFlightPrefetch = null;

            lock (_stateGate)
            {
                GetActiveStationTasteUnsafe();
                // 已播记忆：防止调用方未把已播曲目放进 ExcludedTracks 时，同一首被反复返回
                var next = CurrentProgram?.Tracks.FirstOrDefault(x =>
                    x.IsPlayable &&
                    !IsExcluded(x.Track, excluded) &&
                    !IsAlreadyReturnedUnsafe(x.Track) &&
                    !IsDislikedUnsafe(x.Track, blacklistSnapshot));

                if (next != null)
                {
                    _returnedTrackIds.Add(next.Track.SourceId ?? next.Track.Id);
                    return next.Track;
                }

                // 当前节目单已耗尽：优先零等待提升已就绪的预编排缓冲
                if (TryPromotePrefetchedProgramUnsafe(excluded, blacklistSnapshot, out var promoted))
                    return promoted;

                // 若后台预编排刚好在途且代次仍有效，合并等待该任务，避免重复发起一轮 LLM + 搜索
                if (_inFlightPrefetchTask != null &&
                    !_inFlightPrefetchTask.IsCompleted &&
                    _inFlightPrefetchGeneration == _programGeneration)
                {
                    inFlightPrefetch = _inFlightPrefetchTask;
                }
            }

            if (inFlightPrefetch != null)
            {
                await inFlightPrefetch.WaitAsync(cancellationToken);

                blacklistSnapshot = GetBlacklistSnapshot();
                excluded = BuildExcludedTracks(request, blacklistSnapshot);
                lock (_stateGate)
                {
                    GetActiveStationTasteUnsafe();
                    if (TryPromotePrefetchedProgramUnsafe(excluded, blacklistSnapshot, out var promotedAfterWait))
                        return promotedAfterWait;
                }
            }

            while (true)
            {
                var program = await CreateProgramCoreAsync(request, cancellationToken, targetSize);
                lock (_stateGate)
                {
                    if (!ReferenceEquals(CurrentProgram, program)) continue;
                    var next = program.Tracks.FirstOrDefault(x => x.IsPlayable && !IsAlreadyReturnedUnsafe(x.Track));
                    if (next != null)
                        _returnedTrackIds.Add(next.Track.SourceId ?? next.Track.Id);
                    return next?.Track;
                }
            }
        }
        finally
        {
            _programGate.Release();
        }
    }

    public async Task<bool> PrefetchNextProgramIfLowAsync(
        RecommendationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;

        var blacklistSnapshot = GetBlacklistSnapshot();
        var excluded = BuildExcludedTracks(request, blacklistSnapshot);

        Task<RadioProgram?>? existingTask = null;
        TaskCompletionSource<RadioProgram?>? startedTcs = null;
        long generation = 0;
        List<Track>? additionalExcluded = null;
        CancellationTokenSource? linkedCts = null;

        lock (_stateGate)
        {
            GetActiveStationTasteUnsafe();
            // 显式生成节目单进行中，不并行叠加预编排
            if (_isCreatingProgram)
                return false;

            // 还没出过任何一期节目单（刚启动/刚开播）时不预编排：首期按需生成，
            // 避免开播瞬间无谓地触发 LLM + 多源搜索（对有风控的音源尤其不友好）
            if (CurrentProgram == null)
                return false;

            DropExpiredPrefetchUnsafe();

            var remainingPlayable = CurrentProgram.Tracks.Count(x =>
                x.IsPlayable &&
                !IsExcluded(x.Track, excluded) &&
                !IsAlreadyReturnedUnsafe(x.Track) &&
                !IsDislikedUnsafe(x.Track, blacklistSnapshot));

            if (remainingPlayable > PrefetchLowWatermark)
                return false;

            // 预编排缓冲已存在且仍有可用曲目（未被刚点的 Dislike 全拉黑）
            if (_prefetchedProgram != null &&
                _prefetchedProgram.Tracks.Any(x =>
                    x.IsPlayable &&
                    !IsExcluded(x.Track, excluded) &&
                    !IsDislikedUnsafe(x.Track, blacklistSnapshot)))
            {
                return false;
            }

            // 同代次预编排已在途：合并等待，不重复发起第二轮请求
            if (_inFlightPrefetchTask != null &&
                !_inFlightPrefetchTask.IsCompleted &&
                _inFlightPrefetchGeneration == _programGeneration)
            {
                existingTask = _inFlightPrefetchTask;
            }
            else
            {
                // 同代次刚经历过空单/失败且仍在冷却期，暂不重试
                if (_lastEmptyPrefetchAt is { } lastAttempt &&
                    _lastEmptyPrefetchGeneration == _programGeneration &&
                    _clock() - lastAttempt < PrefetchFailureCooldown)
                {
                    return false;
                }

                generation = _programGeneration;
                additionalExcluded = new List<Track>();
                if (CurrentProgram != null)
                {
                    foreach (var item in CurrentProgram.Tracks)
                        additionalExcluded.Add(item.Track);
                }
                if (request.CurrentTrack != null)
                    additionalExcluded.Add(request.CurrentTrack);

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                startedTcs = new TaskCompletionSource<RadioProgram?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _prefetchCts = linkedCts;
                _inFlightPrefetchTask = startedTcs.Task;
                _inFlightPrefetchGeneration = generation;
            }
        }

        if (existingTask != null)
        {
            var awaited = await existingTask.WaitAsync(cancellationToken);
            return awaited != null;
        }

        var result = await RunPrefetchCoreAsync(request, additionalExcluded!, generation, linkedCts!, startedTcs!)
            .WaitAsync(cancellationToken);
        return result != null;
    }

    private async Task<RadioProgram?> RunPrefetchCoreAsync(
        RecommendationRequest request,
        IReadOnlyList<Track> additionalExcluded,
        long generation,
        CancellationTokenSource ownCts,
        TaskCompletionSource<RadioProgram?> completion)
    {
        RadioProgram? committed = null;
        try
        {
            var program = await BuildProgramSnapshotAsync(request, additionalExcluded, ownCts.Token);
            var hasPlayable = program.Tracks.Any(x => x.IsPlayable);
            lock (_stateGate)
            {
                GetActiveStationTasteUnsafe();
                if (generation == _programGeneration)
                {
                    if (hasPlayable)
                    {
                        _prefetchedProgram = program;
                        _prefetchedAt = _clock();
                        _lastEmptyPrefetchAt = null;
                        _lastEmptyPrefetchGeneration = 0;
                        committed = program;
                    }
                    else
                    {
                        _lastEmptyPrefetchAt = _clock();
                        _lastEmptyPrefetchGeneration = generation;
                    }
                }
            }
            return committed;
        }
        catch (OperationCanceledException)
        {
            Log.Debug("Background program prefetch cancelled (generation={Generation})", generation);
            return null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Background program prefetch failed (generation={Generation})", generation);
            lock (_stateGate)
            {
                if (generation == _programGeneration && !ownCts.IsCancellationRequested)
                {
                    _lastEmptyPrefetchAt = _clock();
                    _lastEmptyPrefetchGeneration = generation;
                }
            }
            return null;
        }
        finally
        {
            lock (_stateGate)
            {
                if (ReferenceEquals(_prefetchCts, ownCts))
                    _prefetchCts = null;
                if (_inFlightPrefetchGeneration == generation)
                {
                    _inFlightPrefetchTask = null;
                    _inFlightPrefetchGeneration = 0;
                }
            }
            completion.TrySetResult(committed);
            try { ownCts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private bool TryPromotePrefetchedProgramUnsafe(
        IReadOnlyList<Track> excluded,
        ListenerProfileSnapshot? blacklistSnapshot,
        out Track? promotedTrack)
    {
        promotedTrack = null;
        DropExpiredPrefetchUnsafe();
        if (_prefetchedProgram == null)
            return false;

        var prefetched = _prefetchedProgram;
        _prefetchedProgram = null;

        var candidate = prefetched.Tracks.FirstOrDefault(x =>
            x.IsPlayable &&
            !IsExcluded(x.Track, excluded) &&
            !IsDislikedUnsafe(x.Track, blacklistSnapshot));

        if (candidate == null)
            return false;

        CurrentProgram = prefetched;
        _returnedTrackIds.Clear();
        _returnedTrackIds.Add(candidate.Track.SourceId ?? candidate.Track.Id);
        promotedTrack = candidate.Track;
        return true;
    }

    private void DropExpiredPrefetchUnsafe()
    {
        if (_prefetchedProgram != null && (_clock() - _prefetchedAt > PrefetchBufferTtl ||
            !_prefetchedProgram.Tracks.Any(t => t.IsPlayable)))
            _prefetchedProgram = null;
    }

    private CancellationTokenSource? InvalidatePrefetchUnsafe()
    {
        _programGeneration++;
        _prefetchedProgram = null;
        _inFlightPrefetchTask = null;
        _inFlightPrefetchGeneration = 0;
        _lastEmptyPrefetchAt = null;
        _lastEmptyPrefetchGeneration = 0;
        var cts = _prefetchCts;
        _prefetchCts = null;
        return cts;
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private bool IsAlreadyReturnedUnsafe(Track track)
        => _returnedTrackIds.Contains(track.SourceId ?? track.Id);

    public void RecordFeedback(UserMusicFeedback feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback.TrackId)) return;
        lock (_stateGate)
        {
            _feedback.Add(feedback);

            // Cap feedback history to avoid unbounded growth
            const int maxFeedback = 200;
            if (_feedback.Count > maxFeedback)
                _feedback.RemoveRange(0, _feedback.Count - maxFeedback);
        }
    }

    public bool RemoveDislikeFeedback(string? title, string? artist)
    {
        var normalizedTitle = MusicIdentity.NormalizeMusicText(title ?? string.Empty);
        var normalizedArtist = MusicIdentity.NormalizeMusicText(artist ?? string.Empty);
        // 与长期黑名单相同：空歌手不是有效键，空标题可以是有效键。
        if (normalizedArtist.Length == 0)
            return false;

        lock (_stateGate)
            return _feedback.RemoveAll(feedback =>
                feedback.Action == MusicFeedbackAction.Dislike &&
                string.Equals(MusicIdentity.NormalizeMusicText(feedback.Title), normalizedTitle, StringComparison.Ordinal) &&
                string.Equals(MusicIdentity.NormalizeMusicText(feedback.Artist), normalizedArtist, StringComparison.Ordinal)) > 0;
    }

    public void RecordPlayedTrack(Track track)
    {
        lock (_stateGate)
        {
            _recentlyPlayed.RemoveAll(item => TrackComparer.IsSameTrackIdentity(item, track));
            _recentlyPlayed.Add(track);
            const int historyLimit = 20;
            if (_recentlyPlayed.Count > historyLimit)
                _recentlyPlayed.RemoveRange(0, _recentlyPlayed.Count - historyLimit);
        }
    }

    public RadioSceneMode CurrentSceneMode
    {
        get
        {
            lock (_stateGate)
                return _sceneMode;
        }
    }

    public void UpdateSceneMode(RadioSceneMode mode)
    {
        CancellationTokenSource? stalePrefetchCts;
        lock (_stateGate)
        {
            if (_sceneMode == mode)
                return;
            _sceneMode = mode;
            CurrentProgram = null;
            stalePrefetchCts = InvalidatePrefetchUnsafe();
        }
        CancelQuietly(stalePrefetchCts);
    }

    public string? CurrentMoodBias
    {
        get
        {
            lock (_stateGate)
                return _moodBias;
        }
    }

    internal StationTaste CurrentStationTaste
    {
        get
        {
            lock (_stateGate)
                return GetActiveStationTasteUnsafe();
        }
    }

    private StationTaste GetActiveStationTasteUnsafe()
    {
        var artistExpired = _artistUntil is { } until && _clock() >= until;
        var discoveryExpired = _discoveryUntil is { } end && _clock() >= end;
        var tasteExpired = _stationTasteExpiresAt is { } expiresAt && _clock() >= expiresAt;
        if (artistExpired || discoveryExpired || tasteExpired)
        {
            if (artistExpired) { _preferArtist = _avoidArtist = null; _artistUntil = null; }
            if (discoveryExpired) { _discovery = null; _discoveryUntil = null; }
            if (tasteExpired) { _stationTaste = StationTaste.Default; _stationTasteExpiresAt = null; }
            CurrentProgram = null;
            // 先隔离旧代次，再异步执行取消回调，避免在状态锁内调用音源。
            if (InvalidatePrefetchUnsafe() is { } stale)
                _ = Task.Run(() => CancelQuietly(stale));
        }
        return _stationTaste;
    }

    private void ClearFeedbackUnsafe()
    {
        _preferArtist = _avoidArtist = null;
        _discovery = null;
        _artistUntil = _discoveryUntil = null;
    }

    internal string AdjustStation(StationTaste taste)
    {
        CancellationTokenSource? stale;
        RadioSceneMode scene;
        lock (_stateGate)
        {
            _stationTaste = taste;
            if (taste == StationTaste.Default) ClearFeedbackUnsafe();
            _stationTasteExpiresAt = taste == StationTaste.Default ? null : _clock() + StationTasteRules.DefaultTtl;
            scene = _sceneMode;
            CurrentProgram = null;
            stale = InvalidatePrefetchUnsafe();
        }
        CancelQuietly(stale);
        return taste.Reply(scene);
    }

    /// <summary>会话级氛围偏好：覆盖意图正则检测出的 mood，并注入搜索词生成提示。传 null/空白清除。
    /// 返回归一化结果（结构化 calm/energetic/sad 或 ≤12 字自由词；超长/空白为 null），
    /// 供消费方按"Detail 存归一化氛围值"契约记录画像事件。</summary>
    public string? SetMoodBias(string? mood)
    {
        string? normalized;
        CancellationTokenSource? stalePrefetchCts;
        lock (_stateGate)
        {
            _moodBias = normalized = NormalizeMood(mood);
            // 切换氛围偏好后立即作废旧节目单与预编排缓冲：否则 GetNextTrackAsync 会先把旧氛围
            // 候选消费完才按新 _moodBias 重新编排
            CurrentProgram = null;
            stalePrefetchCts = InvalidatePrefetchUnsafe();
        }
        CancelQuietly(stalePrefetchCts);
        // 返回值在锁内取局部快照：锁外读 _moodBias 在并发两次调用时可能拿到对方刚写入的值
        return normalized;
    }

    /// <summary>电台轮换选曲启发式：优先避开与当前曲同歌手，避免连播同一歌手。</summary>
    public static Track? PickDiversifiedTrack(IReadOnlyList<Track> pool, Track? current)
    {
        if (pool.Count == 0) return null;
        if (pool.Count == 1) return pool[0];

        var differentArtist = pool.Where(t => current == null || t.Artist != current.Artist).ToList();
        var candidates = differentArtist.Count > 0 ? differentArtist : pool.ToList();
        return candidates[Random.Shared.Next(candidates.Count)];
    }

    private static string? NormalizeMood(string? mood)
    {
        if (string.IsNullOrWhiteSpace(mood)) return null;
        var value = mood.Trim().ToLowerInvariant();
        if (value.Contains("calm") || value.Contains("安静") || value.Contains("放松") || value.Contains("温柔")) return "calm";
        if (value.Contains("energy") || value.Contains("energetic") || value.Contains("燃") || value.Contains("热血") || value.Contains("兴奋")) return "energetic";
        if (value.Contains("sad") || value.Contains("emo") || value.Contains("难过")) return "sad";
        if (value.Contains("focus") || value.Contains("专注") || value.Contains("心流") || value.Contains("学习") || value.Contains("工作")) return "focus";
        // 其它短词当作自由氛围提示进搜索词生成，不覆盖结构化 mood
        return value.Length <= 12 ? value : null;
    }

    /// <summary>画像提示词注入前置：未注入/未启用/未过冷启动门槛（≥30 事件且 ≥3 歌手）返回 null，prompt 与现状一致。</summary>
    private ListenerProfileSnapshot? GetUsableProfileSnapshot()
    {
        var snapshot = _profile?.GetSnapshot();
        return snapshot is { MeetsInjectionThreshold: true } ? snapshot : null;
    }

    /// <summary>黑名单不走冷启动门槛：Dislike 是显式信号，少量事件也应当即排除。</summary>
    private ListenerProfileSnapshot? GetBlacklistSnapshot()
    {
        var snapshot = _profile?.GetSnapshot();
        return snapshot is { DislikeBlacklist.Count: > 0 } ? snapshot : null;
    }

    private List<Track> BuildExcludedTracks(RecommendationRequest request)
        => BuildExcludedTracks(request, GetBlacklistSnapshot());

    private List<Track> BuildExcludedTracks(RecommendationRequest request, ListenerProfileSnapshot? profileSnapshot)
    {
        Track[] played;
        UserMusicFeedback[] feedback;
        lock (_stateGate)
        {
            played = _recentlyPlayed.ToArray();
            feedback = _feedback.ToArray();
        }

        return request.ExcludedTracks
            .Concat(request.Playlist)
            .Concat(request.RecentlyPlayed)
            .Concat(played)
            .Concat(feedback
                .Where(x => x.Action == MusicFeedbackAction.Dislike)
                .Select(x => new Track { SourceId = x.TrackId, Id = x.TrackId }))
            // 长期画像 Dislike 黑名单（音乐身份匹配，未过期项）
            .Concat(profileSnapshot?.DislikeBlacklist.Select(x => new Track { Title = x.Title, Artist = x.Artist }) ?? Enumerable.Empty<Track>())
            .ToList();
    }

    private bool IsDislikedUnsafe(Track track, ListenerProfileSnapshot? profileSnapshot)
    {
        if (_feedback.Any(f =>
            f.Action == MusicFeedbackAction.Dislike &&
            IsSameSource(f.TrackId, track.SourceId ?? track.Id)))
        {
            return true;
        }

        var blacklist = profileSnapshot?.DislikeBlacklist;
        return blacklist != null && blacklist.Any(x =>
            IsSameMusicIdentity(x.Title, x.Artist, track.Title, track.Artist));
    }

    private async Task<List<string>> GenerateQueriesAsync(
        RecommendationRequest request,
        ListeningContext context,
        string? moodBias,
        RadioSceneMode sceneMode,
        ListenerProfileSnapshot? profileSnapshot,
        string currentTimeBand,
        StationTaste taste,
        bool reuseQueries,
        CancellationToken cancellationToken)
    {
        var recentHistory = BuildRecentHistory(request);
        var fallback = BuildFallbackQueries(request, context, sceneMode, recentHistory, profileSnapshot, currentTimeBand);
        if (taste != StationTaste.Default)
            fallback = fallback.Prepend(taste.Query()).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
        // 上游 LLM 已故障降级或未配置时直接走本地兜底关键词，避免二次超时或把提示文案当搜索词发给音源
        cancellationToken.ThrowIfCancellationRequested();
        if (request.SkipLlm || (_llm is LLMService llmService && !llmService.IsConfigured()) ||
            Environment.TickCount64 < Interlocked.Read(ref _queryRetryAt))
            return fallback;
        try
        {
            var userIntent = GetLocalizedUserIntent(request.UserIntentKey, request.UserIntent);
            var moodHint = (sceneMode == RadioSceneMode.Focus || string.Equals(moodBias, "focus", StringComparison.OrdinalIgnoreCase))
                ? AppLanguage.T(
                    "\n专注模式选曲偏好：优先纯音乐、器乐、Lo-Fi、钢琴曲或轻爵士，避开嘈杂摇滚与密集说唱。",
                    "\nFocus mode preference: prioritize instrumental, ambient, Lo-Fi, piano, or soft jazz; avoid loud rock and dense rap.")
                : string.IsNullOrWhiteSpace(moodBias)
                ? string.Empty
                : AppLanguage.T($"\n氛围偏好：{moodBias}", $"\nMood preference: {moodBias}");
            // 元数据消毒：第三方音源标题可能携带控制块标记，进提示词前剥除（纵深防御）
            var recentTracks = recentHistory
                .Reverse()
                .DistinctBy(track => $"{track.Title.Trim()}|{track.Artist.Trim()}", StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .Select(track => $"{PromptHygiene.StripControlMarkers(track.Title)} - {PromptHygiene.StripControlMarkers(track.Artist)}");
            var profileSection = BuildProfilePromptSection(profileSnapshot, currentTimeBand);
            var currentTitle = PromptHygiene.StripControlMarkers(request.CurrentTrack?.Title);
            var currentArtist = PromptHygiene.StripControlMarkers(request.CurrentTrack?.Artist);
            var favoritesText = string.Join(", ", request.Favorites.Take(5)
                .Select(x => $"{PromptHygiene.StripControlMarkers(x.Title)} {PromptHygiene.StripControlMarkers(x.Artist)}"));
            // ContinueStation（继续当前电台）意图下防止搜索词全锚当前歌：显式要求以最近播放歌手的多方向选词。
            // 刻意仅按 UserIntentKey 判定（与 GetLocalizedUserIntent 的 key/字面量双匹配不同）：生产构造点恒设 key
            var diversityInstruction = request.UserIntentKey == RecommendationIntentKeys.ContinueStation
                ? AppLanguage.T(
                    "\n3 个关键词要覆盖不同方向：以最近已播放歌手的风格为方向挑没播过的新歌，不要都围着当前这一首歌或同一个歌手；当前歌曲只当作风格参照。",
                    "\nSpread the 3 queries across different directions: use the styles of recently played artists as directions to pick fresh songs not played yet; don't cluster around the current track or a single artist — treat the current track only as a style reference.")
                : string.Empty;
            var prompt = AppLanguage.Current == "en"
                ? $"""
                    Generate 3 short music-search queries, one per line.
                    Each query must point to one real, specific song — use "Artist Title" or "Title".
                    Do NOT output style/era/mood phrases like "urban slow ballad": they are not song
                    titles and only match coincidentally same-named covers or AI-generated tracks.
                    Prefer real songs outside recently played that fit the taste.{profileSection.ExploreInstruction}{diversityInstruction}
                    Output only the queries — no greetings, preamble or explanations.
                    User intent: {userIntent}
                    Current track: {currentTitle} - {currentArtist}
                    Recently played: {string.Join(", ", recentTracks)}
                    Favorites: {favoritesText}{moodHint}{profileSection.Context}
                    """
                : $"""
                    根据用户意图生成 3 个适合音乐搜索的短关键词，每行一个。
                    每个关键词必须指向一首真实存在的具体歌曲，用"歌手名 歌名"或"歌名"的格式；
                    不要输出"都市抒情慢板"这类风格或氛围描述短语——它们不是歌名，
                    搜索只会命中碰巧同名的翻奏或合成曲目。优先挑最近播放之外、符合当前口味的歌。{profileSection.ExploreInstruction}{diversityInstruction}
                    只输出关键词本身：不要问候、开场白或任何解释。
                    用户意图：{userIntent}
                    当前歌曲：{currentTitle} - {currentArtist}
                    最近已播放：{string.Join(", ", recentTracks)}
                    收藏参考：{favoritesText}{moodHint}{profileSection.Context}
                    """;
            // 缓存仅保留一组检索词，不保留完整提示词、凭据或临时播放地址。
            string? key = null;
            if (reuseQueries)
            {
                var config = _llm is LLMService service ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(service.CurrentConfig) : 0;
                key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes($"{config}\n{ActiveDjId?.Invoke()}\n{prompt}")));
                if (Volatile.Read(ref _recentQueries) is { } cached && cached.Key == key)
                {
                    var age = _clock() - cached.SavedAt;
                    if (age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(45))
                        return cached.Values.ToList();
                }
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(QueryTimeout);
            var response = await ChatAsync(prompt, deadline.Token).WaitAsync(deadline.Token);
            cancellationToken.ThrowIfCancellationRequested();
            var queries = SanitizeSearchQueries(
                response.Split(new[] { '\r', '\n', ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries));
            if (key != null && queries.Count > 0)
                Volatile.Write(ref _recentQueries, new RecentQueries(key, _clock(), queries.ToArray()));
            return queries.Count > 0 ? queries : fallback;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _queryRetryAt, Environment.TickCount64 + 30000);
            return fallback;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Recommendation query generation failed");
            return fallback;
        }
    }

    /// <summary>
    /// 画像提示词段：digest + 常听/回避歌手 + 反茧房探索要求。
    /// 仅在画像过冷启动门槛时注入，否则两段均为空（prompt 与现状逐字一致）。
    /// </summary>
    private static (string ExploreInstruction, string Context) BuildProfilePromptSection(
        ListenerProfileSnapshot? snapshot,
        string? currentTimeBand = null)
    {
        if (snapshot == null)
            return (string.Empty, string.Empty);

        var isEn = AppLanguage.Current == "en";
        var topArtists = string.Join("、", snapshot.TopArtists.Take(5).Select(a => PromptHygiene.StripControlMarkers(a.Artist)));
        var avoidArtists = string.Join("、", snapshot.AvoidArtists.Take(3).Select(a => PromptHygiene.StripControlMarkers(a.Artist)));
        var digestText = snapshot.Digest?.Text;
        // 风格标签拼进画像行（搜索词可直接使用标签，比整段总评更好使）
        var styleTags = snapshot.Digest?.StyleTags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList() ?? new List<string>();
        var styleTagText = string.Join("、", styleTags);
        var langMixText = snapshot.LanguageDistribution.Count > 0
            ? ListeningPersona.FormatLanguageMix(snapshot.LanguageDistribution, isEn, isEn ? ", " : "、", maxItems: 3)
            : string.Empty;

        var timeBandLine = string.Empty;
        if (!string.IsNullOrEmpty(currentTimeBand) &&
            snapshot.TimeBandPreferences.TryGetValue(currentTimeBand, out var bandPref))
        {
            var bandParts = new List<string>();
            if (bandPref.TopArtists.Count > 0)
            {
                var bandArtists = string.Join(isEn ? ", " : "、",
                    bandPref.TopArtists.Take(3).Select(PromptHygiene.StripControlMarkers));
                bandParts.Add(isEn ? $"often plays {bandArtists}" : $"常听 {bandArtists}");
            }
            if (bandPref.TopMoods.Count > 0)
                bandParts.Add(isEn
                    ? $"mood leans {string.Join(", ", bandPref.TopMoods.Take(2))}"
                    : $"偏向 {string.Join("、", bandPref.TopMoods.Take(2))} 氛围");
            if (!string.IsNullOrEmpty(bandPref.DominantLanguage))
                bandParts.Add(isEn
                    ? $"mostly {ListeningPersona.LanguageLabel(bandPref.DominantLanguage, true)}"
                    : $"偏 {ListeningPersona.LanguageLabel(bandPref.DominantLanguage, false)}");
            if (bandParts.Count > 0)
            {
                var bandLabel = ListeningPersona.TimeBandLabel(currentTimeBand, isEn);
                timeBandLine = isEn
                    ? $"\nCurrent time-of-day preference ({bandLabel}): {string.Join("; ", bandParts)}"
                    : $"\n当前时段（{bandLabel}）偏好：{string.Join("；", bandParts)}";
            }
        }

        if (isEn)
        {
            var enTagSuffix = styleTags.Count > 0
                ? $" (style tags: {styleTagText.Replace("、", ", ")})"
                : string.Empty;
            var context = string.Empty;
            if (!string.IsNullOrWhiteSpace(digestText))
                context += $"\nListener taste profile: {digestText}{enTagSuffix}";
            context += $"\nLong-term favorite artists: {topArtists}";
            if (avoidArtists.Length > 0)
                context += $"; avoid: {avoidArtists}";
            if (langMixText.Length > 0)
                context += $"\nLanguage mix: {langMixText}";
            context += timeBandLine;
            return (" At least 1 of the 3 queries should explore a fresh direction adjacent to this profile.", context);
        }

        var zhContext = string.Empty;
        if (!string.IsNullOrWhiteSpace(digestText))
        {
            var zhTagSuffix = styleTags.Count > 0 ? $"（风格标签：{styleTagText}）" : string.Empty;
            zhContext += $"\n听众口味画像：{digestText}{zhTagSuffix}";
        }
        zhContext += $"\n长期常听歌手：{topArtists}";
        if (avoidArtists.Length > 0)
            zhContext += $"；长期回避歌手：{avoidArtists}";
        if (langMixText.Length > 0)
            zhContext += $"\n语种配比：{langMixText}";
        zhContext += timeBandLine;
        return ("其中至少 1 个关键词尝试听众画像之外的相近新方向。", zhContext);
    }

    internal static string BuildDailyMoodBias(DateTime slot)
    {
        var weekend = slot.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var evening = slot.Hour >= 12;
        return (weekend, evening) switch
        {
            (false, false) => AppLanguage.T("清新 轻快", "fresh upbeat morning"),
            (true, false) => "calm",
            (false, true) => "calm",
            (true, true) => AppLanguage.T("氛围 流行", "chill evening vibes")
        };
    }

    private static ListeningContext BuildContext(string? moodBias, RadioSceneMode sceneMode, RecommendationRequest request, DateTime now)
    {
        var text = request.UserIntent ?? string.Empty;
        // 结构化氛围（calm/energetic/sad）优先用会话级 bias；自由词 bias 只进搜索提示，不占结构化 mood
        var mood = moodBias is "calm" or "energetic" or "sad" or "focus"
            ? moodBias
            : (sceneMode == RadioSceneMode.Focus ? "focus" : DetectMood(text));
        return new ListeningContext
        {
            UserIntent = text,
            UserIntentKey = request.UserIntentKey,
            Mood = mood,
            Scene = (sceneMode == RadioSceneMode.Focus || mood == "focus") ? "focus" : DetectScene(text),
            TimeOfDay = now.Hour switch
            {
                >= 5 and < 12 => "morning",
                >= 12 and < 18 => "afternoon",
                >= 18 and < 23 => "night",
                _ => "late-night"
            }
        };
    }

    private IReadOnlyCollection<Track> BuildRecentHistory(RecommendationRequest request)
    {
        Track[] recorded;
        lock (_stateGate)
            recorded = _recentlyPlayed.ToArray();

        return recorded
            .Concat(request.RecentlyPlayed)
            .Reverse()
            .DistinctBy(track => $"{track.Title.Trim()}|{track.Artist.Trim()}", StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .Reverse()
            .ToArray();
    }

    private List<string> BuildFallbackQueries(
        RecommendationRequest request,
        ListeningContext context,
        RadioSceneMode sceneMode,
        IReadOnlyCollection<Track> recentHistory,
        ListenerProfileSnapshot? profileSnapshot,
        string? currentTimeBand = null)
    {
        var queries = new List<string>();
        var recentArtists = recentHistory
            .Reverse()
            .Select(track => track.Artist)
            .Where(artist => !string.IsNullOrWhiteSpace(artist))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();
        // 意图文案（"继续当前电台"等）是给人看的 UI 文案不是歌名，不再当搜索词
        var currentArtistQuery = request.CurrentTrack != null
            ? AppLanguage.T(
                $"{request.CurrentTrack.Artist} 相似歌曲",
                $"songs similar to {request.CurrentTrack.Artist}")
            : null;
        var recentArtistsQuery = recentArtists.Count > 1
            ? AppLanguage.T(
                $"{string.Join(" ", recentArtists)} 相似风格",
                $"music similar to {string.Join(" ", recentArtists)}")
            : null;
        // 无近期多歌手历史但画像达标：优先取当前时段偏好歌手，其次回落全局最常听歌手
        var timeBandArtist = !string.IsNullOrEmpty(currentTimeBand) &&
                profileSnapshot?.TimeBandPreferences.TryGetValue(currentTimeBand, out var bandPref) == true
            ? bandPref.TopArtists.FirstOrDefault()
            : null;
        var preferredProfileArtist = !string.IsNullOrWhiteSpace(timeBandArtist)
            ? timeBandArtist
            : profileSnapshot?.TopArtists.FirstOrDefault()?.Artist;
        var profileArtistQuery = recentArtists.Count <= 1 && !string.IsNullOrWhiteSpace(preferredProfileArtist)
            ? AppLanguage.T(
                $"{preferredProfileArtist} 相似歌曲",
                $"songs similar to {preferredProfileArtist}")
            : null;
        var favoriteArtist = recentArtists.Count == 0 && profileArtistQuery == null
            ? request.Favorites.Select(t => t.Artist).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a))
                ?? FavoriteArtistProvider?.Invoke()
            : null;
        var favoriteArtistQuery = !string.IsNullOrWhiteSpace(favoriteArtist)
            ? AppLanguage.T(
                $"{favoriteArtist} 相似歌曲",
                $"songs similar to {favoriteArtist}")
            : null;

        // 词序按意图分叉：继续电台=最近听歌的多歌手方向打头（对应"按当前收听风格编排"的承诺）、
        // 当前歌手降位为第二信号；SIM 等以当前歌为锚的意图维持当前歌手优先
        var orderedQueries = request.UserIntentKey == RecommendationIntentKeys.ContinueStation
            ? new[] { recentArtistsQuery, profileArtistQuery, favoriteArtistQuery, currentArtistQuery }
            : new[] { currentArtistQuery, recentArtistsQuery, profileArtistQuery, favoriteArtistQuery };
        foreach (var query in orderedQueries)
        {
            if (!string.IsNullOrWhiteSpace(query))
                queries.Add(query);
        }

        var effectiveMood = sceneMode == RadioSceneMode.Focus ? "focus" : context.Mood;
        if ((string.IsNullOrWhiteSpace(effectiveMood) ||
             string.Equals(effectiveMood, "neutral", StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrEmpty(currentTimeBand) &&
            profileSnapshot?.TimeBandPreferences.TryGetValue(currentTimeBand, out var moodBandPref) == true &&
            moodBandPref.TopMoods.FirstOrDefault() is { Length: > 0 } bandMood)
        {
            effectiveMood = bandMood;
        }
        var dominantLang = (!string.IsNullOrEmpty(currentTimeBand) &&
                profileSnapshot?.TimeBandPreferences.TryGetValue(currentTimeBand, out var langBandPref) == true &&
                !string.IsNullOrEmpty(langBandPref.DominantLanguage))
            ? langBandPref.DominantLanguage
            : profileSnapshot?.LanguageDistribution.FirstOrDefault()?.LanguageCode;
        var moodQuery = effectiveMood switch
        {
            "calm" => AppLanguage.T("安静 氛围", "calm ambient"),
            "focus" => AppLanguage.T("纯音乐 专注 轻音乐", "lofi instrumental focus"),
            "energetic" => AppLanguage.T("摇滚 热血", "energetic rock"),
            "sad" => AppLanguage.T("emo 治愈", "reflective emo"),
            _ => dominantLang switch
            {
                "ja" => AppLanguage.T("日语 流行", "japanese pop"),
                "ko" => AppLanguage.T("韩语 流行", "korean pop"),
                "en" => AppLanguage.T("欧美 流行", "english pop"),
                _ => AppLanguage.T("华语 流行", "popular music"),
            }
        };
        if (effectiveMood == "focus")
            queries.Insert(0, moodQuery);
        else
            queries.Add(moodQuery);
        return queries.Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
    }

    private static string CleanQuery(string value)
    {
        // 数字必须带 . 或 、 才算列表序号：裸剥会把 "90s city pop"/"2020 华语金曲" 这类年代关键词削头
        var cleaned = Regex.Replace(value, @"^\s*(?:\d+[.、]|[-*、])+", "");
        cleaned = Regex.Replace(cleaned, @"[""“”‘’<>]+", "");
        return cleaned.Trim();
    }

    /// <summary>
    /// LLM 偶发不守"只输出关键词"的约定（尤其回复里带问候/解说）：
    /// 整段台词被按标点切开后，开场白碎片会混进搜索词，搜出与意图无关的歌并直接播放。
    /// 按"像搜索词"过滤：短、无句末标点、无问候/解说开头、无句尾语气词。
    /// </summary>
    internal static List<string> SanitizeSearchQueries(IEnumerable<string> candidates)
    {
        return candidates
            .Select(CleanQuery)
            .Where(x => x.Length > 0)
            // 含 CJK 的行按 25 字上限，纯 ASCII 关键词（如 "japanese city pop 80s funk"）放宽到 60
            .Where(x => x.Length <= (Regex.IsMatch(x, @"\p{IsCJKUnifiedIdeographs}") ? 25 : 60))
            .Where(x => !Regex.IsMatch(x, @"[。!！?？;；:：~～]"))
            .Where(x => !Regex.IsMatch(x, @"^(哈喽|哈囉|你好|嗨|我是|欢迎|根据|为你|為你|接下来|接下來|我们|我們|这首|這首|希望|祝)"))
            .Where(x => !Regex.IsMatch(x, @"[吧呢哦喔啦呀嘛咯哟]$"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
    }

    private static string BuildProgramTitle(ListeningContext context)
    {
        var userIntent = GetLocalizedUserIntent(context.UserIntentKey, context.UserIntent);
        return string.IsNullOrWhiteSpace(userIntent)
            ? AppLanguage.T("今日电台", "Today's Radio")
            : AppLanguage.T($"为你调好的：{userIntent}", $"Tuned for you: {userIntent}");
    }

    private static string BuildReason(ListeningContext context)
    {
        var userIntent = GetLocalizedUserIntent(context.UserIntentKey, context.UserIntent);
        return string.IsNullOrWhiteSpace(userIntent)
            ? AppLanguage.T(
                $"这首歌适合 {LocalizeTimeOfDay(context.TimeOfDay)} 的 TuanRadio 续播。",
                $"This track fits a {LocalizeTimeOfDay(context.TimeOfDay)} TuanRadio session.")
            : AppLanguage.T(
                $"它和“{userIntent}”的氛围接近，可以接在当前电台里。",
                $"Its mood matches \"{userIntent}\" and fits naturally into this station.");
    }

    private static string GetLocalizedUserIntent(string? key, string? fallback)
    {
        if (key == RecommendationIntentKeys.ContinueStation ||
            fallback is "继续当前电台" or "Continue current station")
        {
            return AppLanguage.T("继续当前电台", "Continue current station");
        }

        if (key == RecommendationIntentKeys.SimilarToCurrent ||
            fallback is "与当前歌曲气质相近" or "similar in vibe to the current track")
        {
            return AppLanguage.T("与当前歌曲气质相近", "similar in vibe to the current track");
        }

        return fallback ?? string.Empty;
    }

    private static string BuildUnavailableReason()
        => AppLanguage.T(
            "找到了候选歌曲，但当前音源暂时不可播放。",
            "This candidate was found, but its source is temporarily unavailable.");

    private static string BuildProgramOpening(IReadOnlyCollection<RecommendedTrack> tracks)
    {
        var count = tracks.Count(track => track.IsPlayable);
        return count > 0
            ? AppLanguage.T($"我先为你排了 {count} 首可播放歌曲。", $"I've lined up {count} playable track(s) for you.")
            : AppLanguage.T("暂时没找到合适的可播放歌曲。", "I couldn't find a suitable playable track right now.");
    }

    private static string LocalizeTimeOfDay(string value) => value switch
    {
        "morning" => AppLanguage.T("清晨", "morning"),
        "afternoon" => AppLanguage.T("午后", "afternoon"),
        "night" => AppLanguage.T("夜晚", "evening"),
        "late-night" => AppLanguage.T("深夜", "late-night"),
        _ => value
    };

    public static void ApplyLocalization(RadioProgram program)
    {
        program.Title = BuildProgramTitle(program.Context);
        program.DjOpening = BuildProgramOpening(program.Tracks);
        foreach (var item in program.Tracks)
        {
            item.Source = AppLanguage.MusicSourceName(item.Source);
            item.Tags = item.Tags.Select(AppLanguage.MusicSourceName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();
            item.Reason = !item.IsPlayable ? BuildUnavailableReason() : item.SelectionBasis switch
            {
                "feedback" => AppLanguage.T("你刚刚表示喜欢这位歌手。", "You asked for more from this artist."),
                "revisit" => AppLanguage.T("重温最近听过的歌曲。", "A song you played recently."),
                "familiar" => AppLanguage.T("来自你的收藏或收听记录中的歌手。", "An artist from your favorites or listening history."),
                "discovery" => AppLanguage.T("换一位近期不常听的歌手。", "An artist outside your recent rotation."),
                _ => BuildReason(program.Context)
            };
        }
    }

    private static List<string> BuildTags(ListeningContext context, OnlineTrack track)
    {
        var tags = new List<string>();
        if (!string.IsNullOrWhiteSpace(context.Mood)) tags.Add(context.Mood);
        if (!string.IsNullOrWhiteSpace(context.Scene)) tags.Add(context.Scene);
        if (!string.IsNullOrWhiteSpace(track.Source)) tags.Add(AppLanguage.MusicSourceName(track.Source));
        return tags.Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
    }

    private static string DetectMood(string text)
    {
        if (Regex.IsMatch(text, "安静|放松|深夜|睡|温柔|慢")) return "calm";
        if (Regex.IsMatch(text, "燃|热血|运动|摇滚|兴奋")) return "energetic";
        if (Regex.IsMatch(text, "难过|emo|失恋")) return "sad";
        return "neutral";
    }

    private static string DetectScene(string text)
    {
        if (Regex.IsMatch(text, "代码|编程|工作|专注|学习")) return "focus";
        if (Regex.IsMatch(text, "开车|通勤|路上")) return "commute";
        if (Regex.IsMatch(text, "睡|夜晚|深夜")) return "night";
        return string.Empty;
    }

    private static string ParseSource(string id)
    {
        var idx = id.IndexOf(':');
        return idx > 0 ? id[..idx] : string.Empty;
    }

    private static string GetSourceDisplayName(OnlineTrack track)
        => AppLanguage.MusicSourceName(
            string.IsNullOrWhiteSpace(track.Source) ? ParseSource(track.Id) : track.Source);

    private static bool IsExcluded(OnlineTrack candidate, IEnumerable<Track> excludedTracks)
        => excludedTracks.Any(track =>
            IsSameSource(track.SourceId ?? track.Id, candidate.Id) ||
            IsSameMusicIdentity(track.Title, track.Artist, candidate.Title, candidate.Artist));

    private static bool IsExcluded(Track candidate, IEnumerable<Track> excludedTracks)
        => excludedTracks.Any(track =>
            IsSameSource(track.SourceId ?? track.Id, candidate.SourceId ?? candidate.Id) ||
            IsSameMusicIdentity(track.Title, track.Artist, candidate.Title, candidate.Artist));

    private static bool IsSameOnlineTrack(Track track, OnlineTrack candidate)
        => IsSameSource(track.SourceId ?? track.Id, candidate.Id) ||
           IsSameMusicIdentity(track.Title, track.Artist, candidate.Title, candidate.Artist);

    private static bool IsSameSource(string? left, string? right)
        => MusicIdentity.IsSameSource(left, right);

    private static bool IsSameMusicIdentity(string titleA, string artistA, string titleB, string artistB)
        => MusicIdentity.IsSameMusicIdentity(titleA, artistA, titleB, artistB);

    private Task<List<OnlineTrack>> SearchMusicAsync(
        string query,
        int limit,
        bool allowPureInstrumental,
        CancellationToken cancellationToken)
        => _musicSearch is Music.IMusicSourceBroker multi
            ? (allowPureInstrumental
                ? multi.SearchAsync(query, limit, MusicSearchIntent.Automatic, allowPureInstrumental: true, cancellationToken)
                : multi.SearchAsync(query, limit, MusicSearchIntent.Automatic, cancellationToken))
            : _musicSearch.SearchAsync(query, limit)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

    /// <summary>
    /// 解析并构造可播放 Track：broker 路径拿完整 ResolveTrackResult（首播即携带播放头/声明值）。
    /// </summary>
    private async Task<Track?> ResolvePlayableTrackAsync(
        OnlineTrack track,
        CancellationToken cancellationToken)
    {
        if (_musicSearch is Music.IMusicSourceBroker multi)
        {
            var resolution = await multi.ResolveTrackAsync(track, forceRefresh: false, cancellationToken);
            return resolution == null ? null : track.ToTrack(resolution);
        }

        var url = await _musicSearch.GetPlayUrlAsync(track.Id)
            .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return string.IsNullOrWhiteSpace(url) ? null : track.ToTrack(url);
    }

    private Task<string> ChatAsync(string prompt, CancellationToken cancellationToken)
        => _llm is LLMService llm
            // 关键词生成必须走无人设调用：DJ 人设会让模型回整段台词，台词碎片被当搜索词
            // 搜出与意图完全无关的歌（如把开场白拿去搜出儿歌并直接播放）
            ? llm.ChatRawAsync(prompt, cancellationToken)
            : _llm.ChatAsync(prompt, new List<ChatMessage>())
                .WaitAsync(cancellationToken);

}
