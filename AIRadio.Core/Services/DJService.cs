using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using Serilog;

namespace AIRadio.Desktop.Services;

public class DJService : IDJService
{
    private readonly ILLMService _llm;
    private readonly ITtsService? _tts;
    private readonly IMusicSearchService? _musicSearch;
    private readonly IListeningProfileService? _listeningProfile;
    private readonly Func<DateTime> _clock;
    private DJProfile _profile = new();
    private volatile WeatherInfo? _weatherSnapshot;
    private volatile RadioSceneMode _sceneMode = RadioSceneMode.Default;
    private volatile StationTaste _stationTaste = StationTaste.Default;
    private DateTime? _stationTasteExpiresAt;
    private volatile Func<string?>? _settingsSummaryProvider;
    private volatile Func<int>? _curatedSetSizeProvider;
    private volatile Func<string?>? _settingCatalogProvider;
    private int _fallbackVariantCounter;
    private string _currentEmotion = "neutral";
    private readonly List<ChatMessage> _chatHistory = new();
    private readonly SemaphoreSlim _chatGate = new(1, 1);

    /// <summary>DJ 现场发言短期记忆容量：最近 N 条成功串场/节目单开场白注入提示词防复读（百字级，本地小模型窗口安全）。</summary>
    private const int RecentOnAirMemoryCount = 3;

    /// <summary>听众话题注入串场的截断长度：只需表意主题，防长聊天原文撑爆提示词。</summary>
    private const int MaxListenerTopicLength = 50;

    /// <summary>聊天现场段的最近播放条数上限：表意足够且不撑本地小模型窗口。</summary>
    private const int StationContextRecentCount = 4;

    /// <summary>聊天现场段注入的自己近期现场发言条数：记忆队列容量 3，聊天只需最近 2 条。</summary>
    private const int StationContextOwnLineCount = 2;

    /// <summary>DJ 现场发言短期记忆（最旧在前）：串场词与节目单开场白都是"上过广播的话"，统一入队
    /// 防复读并供聊天链认领；只收 LLM 成功生成的文本，fallback 模板不入队，防复读基准被污染。</summary>
    private readonly Queue<string> _recentOnAirLines = new();
    private readonly Queue<string> _recentTransitionPatterns = new();

    /// <summary>听众最近一次聊天话题：聊天链与串场链的轻量桥接，串场可自然呼应而无需复读聊天历史。</summary>
    private string? _lastListenerTopic;

    /// <summary>电台现场快照：当前在播曲目（null=空闲）。聊天链凭它接住"这首歌 / X 的版本"类指代。</summary>
    private Track? _stationNowPlaying;

    /// <summary>电台现场快照：会话播放历史（旧→新），聊天链"最近放过什么"的事实源。</summary>
    private IReadOnlyList<Track> _stationRecentlyPlayed = Array.Empty<Track>();

    /// <summary>现场记忆读写锁：串场链（advance gate 串行）、聊天链（chat gate 串行）与
    /// UI 层现场快照推送跨域共享这些字段。</summary>
    private readonly object _memoryGate = new();

    /// <summary>记忆代次：Initialize（角色切换）递增——串场生成秒级窗口内切角色时，
    /// 旧代次的迟到串场凭代次不符被拒入队，防止污染新角色的记忆。</summary>
    private int _memoryEpoch;

    public string CurrentEmotion => _currentEmotion;
    public bool TtsEnabled => _profile.TtsEnabled;
    public bool IsLlmConfigured => !(_llm is LLMService llmService && !llmService.IsConfigured());
    public string DjName => _profile.Name;
    public string DjId => _profile.Id;
    public ApiFailureInfo? LastChatFailure { get; private set; }
    public ApiFailureInfo? LastTtsFailure { get; private set; }

    /// <summary>更新串场环境感知的天气快照（UI 层天气刷新落定时推送；null 表示当前无天气数据）。</summary>
    public void UpdateWeatherSnapshot(WeatherInfo? weather) => _weatherSnapshot = weather;
    public RadioSceneMode CurrentSceneMode => _sceneMode;
    public void UpdateSceneMode(RadioSceneMode mode) => _sceneMode = mode;
    internal void UpdateStationTaste(StationTaste taste)
    {
        lock (_memoryGate)
        {
            _stationTaste = taste;
            _stationTasteExpiresAt = taste == StationTaste.Default ? null : _clock() + StationTasteRules.DefaultTtl;
        }
    }

    internal StationTaste GetActiveStationTaste()
    {
        lock (_memoryGate)
        {
            if (_stationTaste != StationTaste.Default && _stationTasteExpiresAt is { } expiresAt && _clock() >= expiresAt)
            {
                _stationTaste = StationTaste.Default;
                _stationTasteExpiresAt = null;
            }
            return _stationTaste;
        }
    }

    public void SetTtsEnabled(bool enabled) => _profile.TtsEnabled = enabled;

    public void UpdateVoiceProsody(int edgePitchHz, int edgeRatePct)
    {
        var profile = _profile;
        profile.EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(edgePitchHz);
        profile.EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(edgeRatePct);
        if (profile.TtsConfig is { } config)
        {
            // 合成链路在顶层值为 0 时读取主播配置，两处都必须反映本次调整。
            config.EdgePitchHz = profile.EdgePitchHz;
            config.EdgeRatePct = profile.EdgeRatePct;
        }
    }

    public void SetSettingsContextProvider(Func<string?>? summaryProvider, Func<int>? curatedSetSizeProvider = null)
    {
        _settingsSummaryProvider = summaryProvider;
        _curatedSetSizeProvider = curatedSetSizeProvider;
    }

    /// <summary>
    /// 设定提示词里列给模型的「能通过对话调整的设置」清单（每条以“- ”起头）。不设时用桌面端的完整清单；
    /// 传空白清单表示这个平台一项设置都不能从对话里改。清单在组装提示词时读取，要先于 Initialize 设定。
    /// </summary>
    public void SetSettingCatalogProvider(Func<string?>? catalogProvider)
        => _settingCatalogProvider = catalogProvider;

    // 桌面端的完整清单；平台没给自己的清单时用它
    private static readonly string DefaultSettingCatalog = """
- Instant low-risk keys: volume (0-100 or "+15"/"-15"/"mute"), repeat_mode (radio|list|single|none), is_shuffled (bool), curated_set_size (2-10), podcast_playback_rate (0.75|1.0|1.25|1.5|1.75|2.0), sleep_timer (1-180 minutes|"end_of_track"|"off"), scene_mode (default|focus), favorite_current (bool), tts_enabled (bool), speech_mix_mode (duck|pause), radio_sound_fx_enabled (bool), dj_transition_interval (0=off,1-10), theme_mode (dark|light|system), accent_palette (mint|amber|synthwave|ice|winter), spectrum_style (bars|mirror|wave|particles|vfd|aurora|off), enable_starfield (bool), show_lyrics_in_stage (bool), compact_mode (bool), compact_mode_topmost (bool), compact_show_lyrics (bool), weather_city (city name or "" for auto).
- Confirm-required keys (tell the listener to click Confirm below before it takes effect): character_id (host id or name), character_edge_prosody ({"rate_pct":-25..25,"pitch_hz":-10..10}), language (zh|en), sleep_timer_close_app (bool), close_action (tray|exit|ask), listener_profile_enabled (bool), music_source_policy (coverage|stability|quality), music_provider_enabled ({"provider":"id","enabled":bool}), open_subsonic_quality (auto|original|data-saver).
""";

    // 提示词里的「设置规则」一段：哪些设置能改由平台的清单决定，其余几句（何时允许、禁区、与播放指令并存）各平台相同
    private string BuildSettingRules()
    {
        var catalog = (_settingCatalogProvider?.Invoke() ?? DefaultSettingCatalog).Trim();
        var keys = catalog.Length > 0
            ? catalog
            : "- No setting can be changed from chat on this platform: NEVER emit set_pref; politely direct the listener to Settings.";

        // 首尾的空行是与前后两段之间的换行：跟着字面量走，行尾才与上下文一致
        return """

Settings rules ("set_pref", up to 3 items per turn; ONLY when listener explicitly asks to change a setting, NEVER when merely asking what a setting currently is):

""" + keys + """

- Forbidden (NEVER emit set_pref; politely direct the listener to Settings): API keys, LLM provider/model/URL, proxy, Ollama runtime, music accounts/cookies, web remote/port/token, clearing playlist/profile, editing host prompt, updates.
You may emit at most one "set_pref" block AND at most one playback block in the same reply if the listener asks for both.

""";
    }

    /// <summary>更新聊天链的电台现场快照：当前在播曲目与会话播放历史（换曲经 TrackChanged 在 UI 线程、
    /// 进入播放态经 StateChanged 在 LibVLC 事件线程推送，_memoryGate 保证双字段一致性；
    /// nowPlaying 传 null 表示电台空闲）。串场提示词的 current/next 由调用方逐次传入，不经此快照。</summary>
    public void UpdateStationContext(Track? nowPlaying, IReadOnlyList<Track> recentlyPlayed)
    {
        lock (_memoryGate)
        {
            _stationNowPlaying = nowPlaying;
            _stationRecentlyPlayed = recentlyPlayed;
        }
    }

    /// <summary>记一条 DJ 现场发言进短期记忆（节目单开场白等"上过广播但不在聊天记录里"的话）。
    /// 与串场词共用队列：聊天链凭它记得自己说过什么，串场链凭它防复读。情绪标签/控制块/元数据标记
    /// 与换行（StripControlMarkers 内收编压平）入队前剥除。
    /// 已知窗口：调用方生成开场白的 await 续段内若切换角色，旧角色的开场白会入新角色记忆——
    /// 该气泡本就会以新角色名义显示（既有行为），记忆与之同口径，不做代次拦截。</summary>
    public void RememberOnAirLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var entry = PromptHygiene.StripControlMarkers(StripControlTags(text)).Trim();
        if (entry.Length == 0) return;
        lock (_memoryGate)
        {
            _recentOnAirLines.Enqueue(entry);
            while (_recentOnAirLines.Count > RecentOnAirMemoryCount)
                _recentOnAirLines.Dequeue();
        }
    }

    public DJService(ILLMService llm, ITtsService? tts = null, IMusicSearchService? musicSearch = null,
        IListeningProfileService? profile = null, Func<DateTime>? clock = null)
    {
        _llm = llm;
        _tts = tts;
        _musicSearch = musicSearch;
        _listeningProfile = profile;
        _clock = clock ?? (() => DateTime.Now);
    }

    public void Initialize(DJProfile profile)
    {
        _profile = profile;

        var commandRules = """

At the END of every response, append exactly ONE emotion tag in square brackets from:
[happy] [sad] [calm] [neutral] [angry] [surprised]

Command rules:
Append a JSON control block after the emotion tag ONLY when the listener explicitly asks to change playback or adjust supported station settings:
<cmd>{"action":"play","query":"artist song"}</cmd>
<cmd>{"action":"play_set","title":"set title","query":"artist or theme","queries":["artist song 1","artist song 2","artist song 3"],"count":5}</cmd>
<cmd>{"action":"next"}</cmd>
<cmd>{"action":"pause"}</cmd>
<cmd>{"action":"resume"}</cmd>
<cmd>{"action":"recommend_more"}</cmd>
<cmd>{"action":"change_mood","mood":"calmer"}</cmd>
<cmd>{"action":"set_pref","changes":[{"key":"setting_key","value":new_value}]}</cmd>
Use "play" for a single song request, including when the listener asks you to recommend one song by a specific artist or style. Use "play_set" whenever the listener asks to curate, queue, play, or recommend multiple songs, a set, or an artist/style selection (e.g. "推荐一些李荣浩的歌" / "recommend some jazz"): unless they ask for a specific count, use the current default curated_set_size from station settings (2-10), put the matching "artist song" entries you mention in "queries", and include "query" as the artist/theme fallback plus "count".
Never claim you queued multiple songs unless you actually emit "play_set".
""" + BuildSettingRules() + """
The spoken text must not mention the control block.
For questions, small talk, or anything else, reply conversationally WITHOUT any control block.
When just chatting, answer what the listener actually asked, keep it short and natural (1-3 sentences), and don't steer the topic back to music or push songs unless they ask for music.
Suggesting or mentioning a song yourself is not a listener request; never attach a command for it.
""";

        string systemPrompt;
        if (profile.Language == "en")
        {
            systemPrompt = !string.IsNullOrWhiteSpace(profile.SystemPrompt)
                ? profile.SystemPrompt + commandRules + "\nAlways respond in English only."
                : $@"You are an AI radio DJ named ""{profile.Name}"".
{profile.Description}

Response rules:
1. Always respond in English only.
2. Speak naturally like a real radio DJ, matching the actual time of day.
3. End with one emotion tag: [happy] [sad] [calm] [neutral] [angry] [surprised].
4. Use a JSON control block ONLY when the listener explicitly asks to change playback; for questions and small talk, reply with no control block.
5. When just chatting, answer what they asked in 1-3 natural sentences; don't steer the topic back to music or push songs unless they ask." + commandRules + "\nAlways respond in English only.";
        }
        else
        {
            systemPrompt = !string.IsNullOrWhiteSpace(profile.SystemPrompt)
                ? profile.SystemPrompt + commandRules + "\n必须只用中文回复。"
                : $@"你是名叫 ""{profile.Name}"" 的 AI 电台 DJ。
{profile.Description}

回复规则：
1. 必须只用中文回复。
2. 像真实电台 DJ 一样自然说话，契合当前时段，可以有铺垫、画面感和情绪。
3. 末尾附加一个情绪标签：[happy] [sad] [calm] [neutral] [angry] [surprised]。
4. 只有听众明确要求改变播放时，才在情绪标签后追加 JSON 控制块；问答与闲聊只聊天，不附控制块。
5. 闲聊问答直接回应对方问的事，简短自然（一到三句），不要总把话题带回音乐；对方没要歌就不推歌。" + commandRules + "\n必须只用中文回复。";
        }

        lock (_chatHistory)
        {
            _chatHistory.Clear();
            _chatHistory.Add(new ChatMessage { Role = MessageRole.System, Content = systemPrompt });
        }

        // 角色切换 = 新 DJ 接管：现场发言记忆与听众话题一并清空，
        // 否则旧 DJ 的串场会被当成新角色的"自己说过的话"注入（语义错位）。
        // 在播/最近播放是环境事实，不随角色清理（同天气快照）。
        lock (_memoryGate)
        {
            _memoryEpoch++;
            _recentOnAirLines.Clear();
            _recentTransitionPatterns.Clear();
            _lastListenerTopic = null;
        }
    }

    internal TimeSpan IntroductionTimeout { get; init; } = TimeSpan.FromSeconds(4);
    private long _introRetryAt;

    public Task<DJScript> GenerateTrackIntroductionAsync(Track? current, Track next)
        => GenerateTrackIntroductionAsync(current, next, CancellationToken.None);

    public async Task<DJScript> GenerateTrackIntroductionAsync(
        Track? current,
        Track next,
        CancellationToken cancellationToken,
        string? programTheme = null)
    {
        // 未配置时 ChatRawAsync 会抛 LlmApiException：前置检查拦截，直接回退模板串场，
        // 不把"请先配置 AI 服务"当台词播报（同 GenerateSongStoryAsync 的口径）
        cancellationToken.ThrowIfCancellationRequested();
        if (Environment.TickCount64 < Interlocked.Read(ref _introRetryAt) ||
            _llm is LLMService llmService && !llmService.IsConfigured())
            return BuildFallbackIntroduction(current, next, programTheme);

        try
        {
            List<string> recentOnAirLines;
            string? listenerTopic;
            int epoch;
            lock (_memoryGate)
            {
                epoch = _memoryEpoch;
                recentOnAirLines = _recentOnAirLines.ToList();
                listenerTopic = _lastListenerTopic;
            }

            var prompt = BuildTransitionPrompt(
                _profile, current, next, _clock(), _weatherSnapshot, BuildProfileContextBlock(includeImpression: false),
                recentOnAirLines, listenerTopic, _sceneMode, GetActiveStationTaste(), programTheme);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(IntroductionTimeout);
            var reply = _llm is LLMService llm
                ? llm.ChatRawAsync(prompt, deadline.Token)
                : _llm.ChatAsync(prompt, new List<ChatMessage>());
            var text = await reply.WaitAsync(deadline.Token);
            cancellationToken.ThrowIfCancellationRequested();
            var emotion = DetectEmotion(text);
            var cleaned = StripControlTags(text);
            // 模型受字数上限压力可能在歌名中间停笔，半句会原样进气泡和 TTS；
            // 歌名不完整时回退模板，保证 DJ 念到完整歌名
            if (!string.IsNullOrWhiteSpace(next.Title) &&
                !cleaned.Contains(next.Title, StringComparison.OrdinalIgnoreCase))
            {
                Log.Information("Discarded track introduction with incomplete title: {Title}", next.Title);
                return BuildFallbackIntroduction(current, next, programTheme);
            }

            // 去掉曲名、歌手与标点后识别只替换歌名的套话，不额外发起模型请求。
            var pattern = TransitionPattern(cleaned, current, next);
            var repeated = false;
            // 代次守卫：LLM 生成窗口内角色被切换（Initialize 已清记忆）时，旧 DJ 的迟到串场不得入队；
            // 入队条目过 PromptHygiene（控制块/换行均在此剥除，与标题/话题同口径消毒）
            lock (_memoryGate)
            {
                if (epoch == _memoryEpoch)
                {
                    var entry = PromptHygiene.StripControlMarkers(cleaned).Trim();
                    repeated = _recentOnAirLines.Contains(entry) ||
                        (pattern.Length >= 8 && _recentTransitionPatterns.Contains(pattern)) ||
                        (pattern.Length >= 14 && _recentTransitionPatterns.Any(p => p.StartsWith(pattern[..14], StringComparison.Ordinal)));
                    if (!repeated && !string.IsNullOrWhiteSpace(entry))
                    {
                        _recentTransitionPatterns.Enqueue(pattern);
                        while (_recentTransitionPatterns.Count > RecentOnAirMemoryCount)
                            _recentTransitionPatterns.Dequeue();
                        _recentOnAirLines.Enqueue(entry);
                        while (_recentOnAirLines.Count > RecentOnAirMemoryCount)
                            _recentOnAirLines.Dequeue();
                    }
                }
            }

            if (repeated || epoch != Volatile.Read(ref _memoryEpoch))
                return BuildFallbackIntroduction(current, next, programTheme);
            return new DJScript
            {
                Text = cleaned,
                Emotion = emotion,
                Expression = MapExpression(emotion),
                Motion = MapMotion(emotion)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _introRetryAt, Environment.TickCount64 + 30000);
            return BuildFallbackIntroduction(current, next, programTheme);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to generate track introduction");
            return BuildFallbackIntroduction(current, next, programTheme);
        }
    }

    private static string? CleanProgramTheme(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var theme = PromptHygiene.StripControlMarkers(note).Trim();
        return theme.Length == 0 ? null : theme.Length <= 160 ? theme : theme[..160];
    }

    /// <summary>
    /// 串场提示词组装：人设 + 环境上下文（时段/天气，定位为背景参考）+ 听众画像 + 会话短期记忆
    /// （最近串场/听众话题）+ 串场任务（60~120 字、完整念出下一首歌名）。开台场景 current 为 null
    /// 时按"第一首歌"开场，不再伪造"上一首"。独立于聊天历史组词（串场高频，进历史会挤掉真实对话轮）；
    /// 语言跟随 DJ 人设（与聊天/歌曲故事链路一致）。static 供测试直驱注入时间与快照。
    /// </summary>
    internal static string BuildTransitionPrompt(
        DJProfile profile,
        Track? current,
        Track next,
        DateTime now,
        WeatherInfo? weather,
        string? profileBlock,
        IReadOnlyList<string>? recentOnAirLines = null,
        string? listenerTopic = null,
        RadioSceneMode sceneMode = RadioSceneMode.Default,
        StationTaste stationTaste = StationTaste.Default,
        string? programTheme = null)
    {
        // 元数据消毒：第三方音源标题可能携带控制块标记，进提示词前剥除（纵深防御）
        var nextTitle = PromptHygiene.StripControlMarkers(next.Title);
        var nextArtist = PromptHygiene.StripControlMarkers(next.Artist);
        var prevTitle = current == null ? null : PromptHygiene.StripControlMarkers(current.Title);
        var prevArtist = current == null ? null : PromptHygiene.StripControlMarkers(current.Artist);

        var isEn = profile.Language == "en";
        var sb = new StringBuilder();

        // 人设段：自定义 SystemPrompt 优先（角色选择器已按语言选好版本），否则 Name+Description
        if (!string.IsNullOrWhiteSpace(profile.SystemPrompt))
            sb.AppendLine(profile.SystemPrompt.Trim());
        else if (isEn)
            sb.AppendLine($"You are an AI radio DJ named \"{profile.Name}\". {profile.Description}");
        else
            sb.AppendLine($"你是名叫“{profile.Name}”的 AI 电台 DJ。{profile.Description}");
        sb.AppendLine();

        // 环境段：时段 + 天气（快照由 UI 层天气刷新推送，无快照时省略天气句）。
        // 只给时段不给时刻数字：模型对提示词里现成的数字有强复述倾向，"14:32"会被原样
        // 念成台词里的"两点半"，连续串场即复读报时（用户实测反馈）；时段/天气定位为
        // 酝酿语气的背景，不是必须说给听众的素材
        // A saved program can be played at any hour, including on another day.
        var theme = sceneMode == RadioSceneMode.Default ? CleanProgramTheme(programTheme) : null;
        var weatherSentence = theme == null ? DescribeWeather(weather, isEn) : null;
        if (theme != null)
        {
            sb.AppendLine(isEn
                ? $"Current daily program theme: ‘{theme}’. Use it as the program's mood. Avoid clock times, live weather and time-specific greetings."
                : $"当前每日节目主题：「{theme}」。用主题营造节目氛围，不报时、不播实时天气，也不用时段问候语。");
        }
        else if (isEn)
        {
            sb.Append($"It is {DescribeTimeOfDay(now.Hour, isEn)}.");
            if (weatherSentence != null) sb.Append(' ').Append(weatherSentence);
            sb.AppendLine();
            sb.AppendLine("The time of day and weather above are background for setting your tone only — never announce the clock time, and do not bring up the weather in every transition.");
        }
        else
        {
            sb.Append($"现在是{DescribeTimeOfDay(now.Hour, isEn)}。");
            if (weatherSentence != null) sb.Append(weatherSentence);
            sb.AppendLine();
            sb.AppendLine("上面的时段与天气只是你身处的环境背景，用来酝酿语气——不要报出时刻数字，也不要每条串场都聊天气。");
        }
        if (!string.IsNullOrWhiteSpace(profileBlock))
        {
            sb.AppendLine(profileBlock.Trim());
        }
        if (stationTaste != StationTaste.Default && sceneMode == RadioSceneMode.Default)
        {
            var tasteDesc = DescribeStationTaste(stationTaste, isEn);
            sb.AppendLine(isEn
                ? $"Current session taste preference: favor {tasteDesc}. Reflect this vibe naturally when relevant, without reciting the rule."
                : $"本次收听临时偏好：优先{tasteDesc}。契合时可自然带出这种氛围，不要念出规则本身。");
        }
        sb.AppendLine();

        // 会话短期记忆段：听众最近话题（可轻呼应）+ 自己最近的串场（配负向指令防话头/意象复读——
        // 串场不进聊天历史，模型对"自己刚说过什么"无感知，复读是必然；注入原文是 API 场景下
        // 防重复的标准做法，采样参数不可控）
        if (!string.IsNullOrWhiteSpace(listenerTopic))
        {
            sb.AppendLine(isEn
                ? $"The listener recently chatted with you about: \"{listenerTopic}\". Echo it briefly only if it connects naturally; otherwise don't mention it."
                : $"听众最近和你聊过：「{listenerTopic}」。若有自然关联可以轻轻呼应，没有就完全不提。");
        }
        if (recentOnAirLines is { Count: > 0 })
        {
            sb.AppendLine(isEn
                ? "Your own recent transitions are listed below. Do NOT reuse their openings, imagery, or phrasing — find a fresh angle:"
                : "你最近几次串场已经说过下面这些话，不要重复它们的开场、意象或句式，换一个全新的切入角度：");
            foreach (var line in recentOnAirLines)
                sb.AppendLine($"- {(line.Length > 120 ? line[..120] : line)}");
            sb.AppendLine();
        }

        if (sceneMode == RadioSceneMode.Sleep)
        {
            if (isEn)
            {
                sb.AppendLine("""
[Sleep Radio Context]
The listener has activated the sleep timer and is winding down for bed.
You must strictly follow these late-night sleep radio rules:
1. Speak in an exceptionally gentle, soft-spoken, and calming tone, like a comforting bedside whisper.
2. Keep the transition very short (1-2 sentences, 20-40 words) to smoothly guide them into the next track.
3. No energetic exclamations, no thought-provoking questions, never disturb their sleepiness.
4. The emotion tag at the end MUST be [calm].
""");
            }
            else
            {
                sb.AppendLine("""
【伴眠电台情境】
听众已开启睡眠定时准备入睡，当前处于深夜伴眠电台状态。
必须严格遵守以下伴眠规则：
1. 语气必须极其温柔、轻柔、舒缓，像在床边轻声耳语，营造安全、平静、催眠的氛围。
2. 串场台词要极简短（1~2 句，30~60 字），平缓带出下一首歌，绝不要长篇大论。
3. 严禁使用激昂感叹号、严禁抛出需要听众思考的问题、严禁突然提速或兴奋。
4. 末尾情绪标签必须使用 [calm]。
""");
            }
            sb.AppendLine();
        }
        else if (sceneMode == RadioSceneMode.Focus)
        {
            if (isEn)
            {
                sb.AppendLine("""
[Focus Radio Context]
The listener has enabled Focus Mode for deep work or study and needs minimal cognitive interruption.
You must strictly follow these focus radio rules:
1. Speak in a calm, composed, and understated tone without chatter.
2. Keep it very brief (1-2 sentences, 15-35 words) and introduce the track directly.
3. Do not ask questions, do not make small talk, and never break their concentration.
4. The emotion tag at the end MUST be [calm].
""");
            }
            else
            {
                sb.AppendLine("""
【专注电台情境】
听众已开启专注模式（工作/学习心流状态），需要尽量减少语言干扰。
必须严格遵守以下专注电台规则：
1. 语气保持沉稳、克制、平和，不喧宾夺主。
2. 台词极度简练（1~2 句，25~50 字），直接带出音乐，绝不展开闲聊。
3. 严禁提问或寒暄，尽量降低对专注力的认知打扰。
4. 末尾情绪标签必须使用 [calm]。
""");
            }
            sb.AppendLine();
        }

        // 任务段（第一条要求随开台/串场分支变化：开台时不存在"上一首余韵"可呼应）
        if (current != null && SameArtist(current, next) && sceneMode == RadioSceneMode.Default)
        {
            if (SharedAlbum(current, next) is { } album)
                sb.AppendLine(isEn
                    ? $"Both tracks are on “{album}”. You can link them by album without guessing the track order."
                    : $"两首歌都收录在《{album}》。可以用专辑名衔接，不要猜测曲序。");
            sb.AppendLine(isEn
                ? "Both songs are by the same artist. Mention the artist once. Bridge the titles without inventing a story about the recording."
                : "两首歌来自同一位歌手。歌手名只说一次，可以从两首歌的歌名自然过渡，别编造创作背景。");
        }
        if (current != null && sceneMode == RadioSceneMode.Default && SameTitleDifferentArtist(current, next))
            sb.AppendLine(isEn
                ? "The titles match but the artists differ. Say the title once. Do not assume a cover or a shared composition."
                : "两首歌同名，歌手不同。歌名只说一次，不要推断是翻唱或同一首作品。");
        if (isEn)
        {
            if (theme != null && current == null)
                sb.AppendLine($"Introduce '{nextTitle}' by {nextArtist} as the opening track of this program.");
            else sb.AppendLine(current == null
                ? $"The station has just started, and '{nextTitle}' by {nextArtist} is the first track today. Give the listeners a proper opening introduction."
                : $"You've just played '{prevTitle}' by {prevArtist}; next up is '{nextTitle}' by {nextArtist}'. Bridge the two tracks like a real radio DJ would.");
            var openingMove = current == null
                ? "say why this track makes a good start for right now"
                : "echo the mood left by the previous track, say why the next one fits this moment";
            if (sceneMode == RadioSceneMode.Sleep)
            {
                sb.AppendLine("""
Requirements:
- Speak in 1~2 gentle sentences (about 20~40 words): smoothly and softly transition into the next track.
- Extremely soothing and conversational, like whispering beside a sleeping friend — no loud announcements, no hype, no questions.
- Say the full title and artist name in their original language, and finish completely.
- Output only the transition line itself — in English. End with exactly one emotion tag: [calm].
""");
            }
            else if (sceneMode == RadioSceneMode.Focus)
            {
                sb.AppendLine("""
Requirements:
- Speak in 1~2 concise, calm sentences (about 15~35 words): cleanly cue up the track with zero small talk or questions.
- Understated and steady — protect the listener's deep focus.
- Say the full title and artist name in their original language, and finish completely.
- Output only the introduction line itself — in English. End with exactly one emotion tag: [calm].
""");
            }
            else
            {
                sb.AppendLine($"""
Requirements:
- Speak in 2~4 sentences (about 40~80 words): {openingMove}.
- Sound conversational and vivid, like talking to one listener — no announcer-style recital, no listing information, never mention these instructions.
- Say the full title and artist name in their original language (never translate non-English names), and finish the sentence completely — never cut off mid-title or mid-sentence.
- Output only the transition line itself — in English, even if the persona above is written in another language. End with exactly one emotion tag: [happy] [sad] [calm] [neutral] [angry] [surprised].
""");
            }
        }
        else
        {
            if (theme != null && current == null)
                sb.AppendLine($"请用《{nextTitle}》（{nextArtist}）为这期节目开场。");
            else sb.AppendLine(current == null
                ? $"电台刚刚开播，《{nextTitle}》（{nextArtist}）是今天的第一首歌。请向听众做一段开场介绍。"
                : $"刚刚放完《{prevTitle}》（{prevArtist}），接下来要播放《{nextTitle}》（{nextArtist}）。请像真实电台 DJ 在两首歌之间串场那样自然衔接。");
            var openingMove = current == null
                ? "可以说说这首歌为什么适合作为此刻的开场"
                : "可以呼应上一首留下的余韵、说说下一首为什么适合现在听";
            if (sceneMode == RadioSceneMode.Sleep)
            {
                sb.AppendLine($"""
串场要求：
- 一共 1~2 句、30~60 字：轻柔舒缓地带出《{nextTitle}》（{nextArtist}），像床边呢喃般陪伴听众安睡。
- 极度温和口语化，杜绝感叹句、杜绝提问、绝不使用兴奋或激昂语气。
- 歌名和歌手名必须完整念出且按原文，句子要完整收尾。
- 只输出串场台词本身，必须只用中文。末尾必须附加情绪标签：[calm]。
""");
            }
            else if (sceneMode == RadioSceneMode.Focus)
            {
                sb.AppendLine($"""
串场要求：
- 一共 1~2 句、25~50 字：沉稳简练地引出《{nextTitle}》（{nextArtist}），不闲聊、不提问，避免打断听众专注心流。
- 克制平和、点到为止，不要报幕腔、不要兴奋喊麦。
- 歌名和歌手名必须完整念出且按原文，句子要完整收尾。
- 只输出台词本身，必须只用中文。末尾必须附加情绪标签：[calm]。
""");
            }
            else
            {
                sb.AppendLine($"""
串场要求：
- 一共 2~4 句、60~120 字：{openingMove}。
- 口语自然、有画面感，像只对一位听众说话——不要报幕腔、不要罗列信息清单、不要提到这些指令本身。
- 歌名和歌手名必须完整念出且按原文（外文歌名不要翻译），句子要完整收尾，严禁在歌名或句子中间截断。
- 只输出串场台词本身，必须只用中文。末尾附加一个情绪标签：[happy] [sad] [calm] [neutral] [angry] [surprised]。
""");
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>时间带分档索引（0=清晨 1=上午 2=午后 3=傍晚 4=夜晚 5=深夜）：
    /// 环境段文案与 MWVM 串场节奏调度的跨时段判定共用这一处事实源，防止两处分档漂移。</summary>
    internal static int GetTimeBand(int hour) => hour switch
    {
        >= 5 and < 8 => 0,
        >= 8 and < 12 => 1,
        >= 12 and < 17 => 2,
        >= 17 and < 19 => 3,
        >= 19 and < 23 => 4,
        _ => 5
    };

    private static string DescribeTimeOfDay(int hour, bool isEn) => GetTimeBand(hour) switch
    {
        0 => isEn ? "early morning" : "清晨",
        1 => isEn ? "morning" : "上午",
        2 => isEn ? "afternoon" : "午后",
        3 => isEn ? "dusk" : "傍晚",
        4 => isEn ? "evening" : "夜晚",
        _ => isEn ? "late night" : "深夜"
    };

    // 天气描述词与 WeatherViewModel 的 UI 语言映射并存：那里跟随界面语言、这里跟随 DJ 人设语言，
    // 两处语义不同源（枚举仅 8 个值，重复成本低过抽象共享）
    private static string? DescribeWeather(WeatherInfo? weather, bool isEn)
    {
        if (weather == null)
            return null;

        var kind = weather.Kind switch
        {
            WeatherKind.Sunny => isEn ? "clear" : "晴",
            WeatherKind.Cloudy => isEn ? "partly cloudy" : "多云",
            WeatherKind.Overcast => isEn ? "overcast" : "阴",
            WeatherKind.Rain => isEn ? "raining" : "有雨",
            WeatherKind.Snow => isEn ? "snowing" : "有雪",
            WeatherKind.Thunder => isEn ? "storming" : "有雷雨",
            WeatherKind.Fog => isEn ? "foggy" : "有雾",
            _ => null
        };
        if (kind == null)
            return null;

        // LocationName 是 geocoding/ip-api 第三方返回值，与曲目元数据同口径过消毒（纵深防御）
        var location = PromptHygiene.StripControlMarkers(weather.LocationName);
        var temperature = double.IsNaN(weather.TemperatureC)
            ? string.Empty
            : isEn ? $", {weather.TemperatureC:0}°C" : $"，气温 {weather.TemperatureC:0}°C";
        return isEn
            ? $"Outside in {location} it's {kind}{temperature}."
            : $"{location}现在{kind}{temperature}。";
    }

    private static string DescribeStationTaste(StationTaste taste, bool isEn) => taste switch
    {
        StationTaste.Classics => isEn ? "classic oldies" : "经典老歌",
        StationTaste.Brighter => isEn ? "cheerful songs and avoiding sad ones" : "轻快的歌、避开伤感曲风",
        StationTaste.Gentler => isEn ? "gentle, relaxing music" : "舒缓轻柔的音乐",
        StationTaste.Upbeat => isEn ? "upbeat, energetic songs" : "节奏欢快有活力的歌",
        StationTaste.Cantonese => isEn ? "Cantonese songs" : "粤语歌",
        _ => taste.Hint()
    };

    private static string TransitionPattern(string line, Track? current, Track next)
    {
        foreach (var field in new[] { current?.Title, current?.Artist, next.Title, next.Artist }
                     .OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s)).OrderByDescending(s => s.Length))
            line = line.Replace(field.Trim(), "", StringComparison.OrdinalIgnoreCase);
        return new string(line.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
    }

    private DJScript BuildFallbackIntroduction(Track? current, Track next, string? programTheme)
    {
        var variant = Interlocked.Increment(ref _fallbackVariantCounter);
        return BuildFallbackIntroduction(_profile, current, next, _clock(), _weatherSnapshot, variant, _sceneMode, GetActiveStationTaste(), programTheme);
    }

    internal static DJScript BuildFallbackIntroduction(
        DJProfile profile,
        Track? current,
        Track next,
        DateTime now,
        WeatherInfo? weather,
        int variant = 0,
        RadioSceneMode sceneMode = RadioSceneMode.Default,
        StationTaste stationTaste = StationTaste.Default,
        string? programTheme = null)
    {
        var isEn = profile.Language == "en";
        var djName = PromptHygiene.StripControlMarkers(profile.Name).Trim();
        if (string.IsNullOrWhiteSpace(djName))
            djName = isEn ? "Lumen" : "小音";

        var nextTitle = PromptHygiene.StripControlMarkers(next.Title).Trim();
        var nextArtist = PromptHygiene.StripControlMarkers(next.Artist).Trim();

        var nextPhrase = FormatTrackPhrase(nextTitle, nextArtist, isEn);
        var timeBand = DescribeTimeOfDay(now.Hour, isEn);

        if (next.IsLiveStream)
            return BuildLiveStreamIntroduction(current, djName, nextTitle, timeBand, isEn, sceneMode);

        if (sceneMode == RadioSceneMode.Sleep)
        {
            var sleepMod = (variant & int.MaxValue) % 3;
            var sleepText = isEn
                ? sleepMod switch
                {
                    0 => $"Late night on TuanRadio. Tuning softly to {nextPhrase}. May gentle tunes guide you to sweet dreams. Goodnight.",
                    1 => $"Quiet hours on TuanRadio. Next is {nextPhrase} — let your thoughts drift and rest easy.",
                    _ => $"Softly continuing into {nextPhrase}. Take a slow breath and enjoy the night."
                }
                : sleepMod switch
                {
                    0 => $"夜深了，这里是 TuanRadio。为你送上{nextPhrase}，愿好歌伴你安睡，晚安。",
                    1 => $"安静的夜里，接下来轻声为你播放{nextPhrase}，慢慢放松下来就好。",
                    _ => $"晚风轻轻的，把{nextPhrase}留给此刻的你，祝好梦。"
                };
            return new DJScript
            {
                Text = sleepText,
                Emotion = "calm",
                Expression = "calm",
                Motion = "idle"
            };
        }

        if (sceneMode == RadioSceneMode.Focus)
        {
            var focusMod = (variant & int.MaxValue) % 3;
            var focusText = isEn
                ? focusMod switch
                {
                    0 => $"TuanRadio Focus Mode. Playing {nextPhrase} to keep you in the flow.",
                    1 => $"Staying in the zone — up next is {nextPhrase}.",
                    _ => $"Next for your focus session: {nextPhrase}."
                }
                : focusMod switch
                {
                    0 => $"这里是 TuanRadio 专注电台。为你送上{nextPhrase}，陪你专注此刻、进入心流。",
                    1 => $"保持节奏，接下来播放{nextPhrase}。",
                    _ => $"专注时段继续，为你带来{nextPhrase}。"
                };
            return new DJScript
            {
                Text = focusText,
                Emotion = "calm",
                Expression = "calm",
                Motion = "idle"
            };
        }

        var text = current == null
            ? BuildOpeningIntroduction(djName, nextPhrase, timeBand, now, weather, isEn, variant, programTheme)
            : BuildTransitionIntroduction(djName, nextPhrase, timeBand, current, next, weather, isEn, variant, stationTaste);
        if (current != null && CleanProgramTheme(programTheme) is { } theme)
        {
            var previous = PromptHygiene.StripControlMarkers(current.Title).Trim();
            var move = string.IsNullOrEmpty(previous) ? 0 : (variant & int.MaxValue) % 3;
            text = (isEn, move) switch
            {
                (true, 1) => $"That was \"{previous}\". Next on {theme}, {nextPhrase}.",
                (true, 2) => $"From \"{previous}\" to {nextPhrase}, you're listening to {theme}.",
                (true, _) => $"You're listening to {theme}. Here's {nextPhrase}.",
                (false, 1) => $"刚才是《{previous}》。「{theme}」的下一首，{nextPhrase}。",
                (false, 2) => $"从《{previous}》到{nextPhrase}，你正在听的是「{theme}」。",
                _ => $"这里是「{theme}」，为你送上{nextPhrase}。"
            };
        }

        return new DJScript
        {
            Text = text,
            Emotion = "happy",
            Expression = "smile",
            Motion = "wave"
        };
    }

    private static DJScript BuildLiveStreamIntroduction(Track? current, string djName, string nextTitle, string timeBand, bool isEn, RadioSceneMode sceneMode = RadioSceneMode.Default)
    {
        var stationName = string.IsNullOrWhiteSpace(nextTitle) ? (isEn ? "Live Radio" : "网络电台") : nextTitle;
        if (sceneMode == RadioSceneMode.Sleep)
        {
            var sleepLiveText = isEn
                ? $"Late night waves on TuanRadio. Tuning you gently to live station \"{stationName}\". Rest well."
                : $"夜深了，这里是 TuanRadio。为你连线网络电台《{stationName}》，让温柔电波伴你安睡。";
            return new DJScript
            {
                Text = sleepLiveText,
                Emotion = "calm",
                Expression = "calm",
                Motion = "idle"
            };
        }
        if (sceneMode == RadioSceneMode.Focus)
        {
            var focusLiveText = isEn
                ? $"TuanRadio Focus Mode. Tuning to live station \"{stationName}\" for deep focus."
                : $"这里是 TuanRadio 专注电台。为你连线网络电台《{stationName}》，让纯粹电波伴你专注心流。";
            return new DJScript
            {
                Text = focusLiveText,
                Emotion = "calm",
                Expression = "calm",
                Motion = "idle"
            };
        }
        var liveText = current == null
            ? (isEn
                ? $"It is {timeBand} on TuanRadio. I'm {djName}. Tuning you live to \"{stationName}\" — enjoy the broadcast."
                : $"现在是{timeBand}，这里是 TuanRadio，我是{djName}。为你连线网络电台《{stationName}》，让远方电波陪你度过这段时光。")
            : (isEn
                ? $"{timeBand} vibes on TuanRadio with {djName}. Switching frequency now to live station \"{stationName}\"."
                : $"这里是 TuanRadio，我是{djName}。接下来为你切换波段，连线网络电台《{stationName}》，让这段实时电波继续陪你。");

        return new DJScript
        {
            Text = liveText,
            Emotion = "happy",
            Expression = "smile",
            Motion = "wave",
        };
    }

    private static bool HasArtist(string artist) =>
            !string.IsNullOrWhiteSpace(artist) &&
            !artist.Equals("未知", StringComparison.OrdinalIgnoreCase) &&
            !artist.Equals("未知艺术家", StringComparison.OrdinalIgnoreCase) &&
            !artist.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
            !artist.Equals("Unknown artist", StringComparison.OrdinalIgnoreCase);

    private static bool SameArtist(Track current, Track next) =>
        !string.IsNullOrWhiteSpace(next.Artist) && HasArtist(next.Artist.Trim()) &&
        string.Equals(current.Artist?.Trim(), next.Artist.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameTitleDifferentArtist(Track current, Track next)
    {
        var title = current.Title?.Trim();
        return !string.IsNullOrEmpty(title) && title != "未知歌曲" &&
            !title.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
            !title.Equals("Unknown title", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(title, next.Title?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            HasArtist(current.Artist?.Trim() ?? "") && HasArtist(next.Artist?.Trim() ?? "") &&
            !SameArtist(current, next);
    }

    private static string? SharedAlbum(Track current, Track next)
    {
        if (string.IsNullOrWhiteSpace(next.Album) ||
            !string.Equals(current.Album?.Trim(), next.Album.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        var album = PromptHygiene.StripControlMarkers(next.Album).Trim();
        return album.Length is > 0 and <= 48 && album != "未知专辑" &&
            !album.Equals("Unknown album", StringComparison.OrdinalIgnoreCase) &&
            !album.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? album : null;
    }

    private static string FormatTrackPhrase(string title, string artist, bool isEn)
    {
        var hasArtist = HasArtist(artist);
        if (isEn)
            return hasArtist ? $"\"{title}\" by {artist}" : $"\"{title}\"";
        return hasArtist ? $"{artist}的《{title}》" : $"这首《{title}》";
    }

    private static string BuildOpeningIntroduction(
        string djName, string nextPhrase, string timeBand, DateTime now, WeatherInfo? weather, bool isEn, int variant,
        string? programTheme = null)
    {
        var mod = (variant & int.MaxValue) % 3;
        if (CleanProgramTheme(programTheme) is { } theme)
        {
            return (isEn, mod) switch
            {
                (true, 0) => $"Welcome to TuanRadio. I'm {djName}. Our theme is {theme}. First up is {nextPhrase}.",
                (true, 1) => $"You're listening to {theme} with {djName}. Let's open with {nextPhrase}.",
                (true, _) => $"This is {djName} on TuanRadio. We begin {theme} with {nextPhrase}.",
                (false, 0) => $"欢迎收听 TuanRadio，我是{djName}。这期的主题是「{theme}」，第一首为你送上{nextPhrase}。",
                (false, 1) => $"这里是 TuanRadio，我是{djName}。让我们用{nextPhrase}开启这期「{theme}」。",
                _ => $"欢迎来到「{theme}」，我是主播{djName}。先来听听{nextPhrase}。"
            };
        }

        var timeStr = now.ToString("HH:mm");
        var weatherClause = FormatOpeningWeatherClause(weather, isEn);

        if (isEn)
        {
            return mod switch
            {
                0 => $"It's {timeStr}. {weatherClause}Welcome to TuanRadio, this is {djName}. Starting off this {timeBand} with {nextPhrase}.",
                1 => $"Good {timeBand}, the time is {timeStr}. {weatherClause}You're listening to TuanRadio with {djName}. Let's kick things off with {nextPhrase}.",
                _ => $"Tuning in to TuanRadio at {timeStr}. {weatherClause}This is {djName}, and the station is live. First up is {nextPhrase}."
            };
        }

        var timeBandGreeting = GetTimeBand(now.Hour) switch
        {
            0 => "清晨好",
            1 => "上午好",
            2 => "下午好",
            3 => "傍晚好",
            4 => "晚上好",
            _ => "夜深了"
        };

        return mod switch
        {
            0 => $"现在是 {timeStr}，{weatherClause}欢迎收听 TuanRadio，我是{djName}。{timeBand}的第一首歌，为你带来{nextPhrase}。",
            1 => $"{timeBandGreeting}，现在是北京时间 {timeStr}。{weatherClause}这里是 TuanRadio，我是{djName}，先用{nextPhrase}陪你开启这段时光。",
            _ => $"锁定 TuanRadio，此刻是 {timeStr}。{weatherClause}我是主播{djName}，电台已经上线，第一首为你送上{nextPhrase}。"
        };
    }

    private static string BuildFallbackTasteClause(StationTaste taste, bool isEn, int mod)
    {
        if (taste == StationTaste.Default || mod is not (0 or 3))
            return string.Empty;
        var label = taste switch
        {
            StationTaste.Classics => isEn ? "classic oldies" : "经典老歌",
            StationTaste.Brighter => isEn ? "brighter, cheerful tunes" : "轻快氛围",
            StationTaste.Gentler => isEn ? "gentle, relaxing tunes" : "舒缓轻柔的节奏",
            StationTaste.Upbeat => isEn ? "upbeat, energetic tunes" : "欢快有活力的节奏",
            StationTaste.Cantonese => isEn ? "Cantonese songs" : "粤语歌",
            _ => taste.Hint()
        };
        if (label.Length == 0) return string.Empty;
        if (isEn)
            return mod == 0
                ? $" Keeping with your taste for {label}."
                : $" Tuned toward {label} for this session.";
        return mod == 0
            ? $"顺着你这次偏好的{label}，继续为你挑歌。"
            : $"这一段继续按你喜欢的{label}来排歌。";
    }

    private static string BuildTransitionIntroduction(
        string djName, string nextPhrase, string timeBand, Track current, Track next, WeatherInfo? weather, bool isEn, int variant,
        StationTaste stationTaste = StationTaste.Default)
    {
        var prevTitle = PromptHygiene.StripControlMarkers(current.Title).Trim();
        var hasPrevTitle = !string.IsNullOrWhiteSpace(prevTitle);
        var mod = (variant & int.MaxValue) % 6;
        var tasteClause = BuildFallbackTasteClause(stationTaste, isEn, mod);
        if (hasPrevTitle && SameTitleDifferentArtist(current, next))
        {
            var previousArtist = PromptHygiene.StripControlMarkers(current.Artist).Trim();
            return isEn
                ? $"We just heard {previousArtist}. The title stays the same. Here's {nextPhrase}."
                : $"刚才听到的是{previousArtist}。接下来歌名没变，换成{nextPhrase}。";
        }
        if (hasPrevTitle && mod is 2 or 5 && SameArtist(current, next) && SharedAlbum(current, next) is { } album)
        {
            if (mod == 5) return isEn
                ? $"From the same album, “{album}”, here's {nextPhrase}."
                : $"还是这张《{album}》，这次听听{nextPhrase}。";
            return isEn
                ? $"Let's stay with “{album}” a little longer. After “{prevTitle}”, here's {nextPhrase}."
                : $"再听一首《{album}》里的歌。接着《{prevTitle}》，是{nextPhrase}。";
        }
        if (hasPrevTitle && SameArtist(current, next) && mod is 1 or 4)
        {
            if (isEn)
                return mod == 1
                    ? $"After \"{prevTitle}\", let's stay with the same artist for {nextPhrase}."
                    : $"One more from the voice behind \"{prevTitle}\". Here's {nextPhrase}.";
            return mod == 1
                ? $"听完《{prevTitle}》，再听一首同一位歌手的作品，{nextPhrase}。"
                : $"从《{prevTitle}》到{nextPhrase}，这次咱们不换歌手。";
        }

        if (isEn)
        {
            var weatherWord = GetEnglishWeatherWord(weather);
            if (!hasPrevTitle)
            {
                return mod switch
                {
                    0 => $"In this {timeBand} hour, up next is {nextPhrase}. Let's settle into its mood.{tasteClause}",
                    1 => $"Carrying through this {timeBand}, here is {nextPhrase}.{tasteClause}",
                    2 => $"The pace of this {timeBand} is just right. Next up is {nextPhrase}.{tasteClause}",
                    3 => $"This is TuanRadio with {djName}. Tuning into {nextPhrase}. Hope you enjoy it.{tasteClause}",
                    4 => $"Let's keep the {timeBand} momentum going with {nextPhrase}.{tasteClause}",
                    _ => $"Here's another pick for your {timeBand}: {nextPhrase}.{tasteClause}"
                };
            }
            return mod switch
            {
                0 => $"That was \"{prevTitle}\". In this {timeBand} hour, up next is {nextPhrase}. Let's settle into its mood.{tasteClause}",
                1 => weatherWord != null
                    ? $"With the {weatherWord} outside, we just heard \"{prevTitle}\". Up next, let {nextPhrase} keep you company.{tasteClause}"
                    : $"The echoes of \"{prevTitle}\" are still in the air. Carrying through this {timeBand}, here is {nextPhrase}.{tasteClause}",
                2 => $"Moving on from \"{prevTitle}\", the pace of this {timeBand} is just right. Next up is {nextPhrase}.{tasteClause}",
                3 => $"This is TuanRadio with {djName}. After \"{prevTitle}\", tuning into {nextPhrase}. Hope you enjoy it.{tasteClause}",
                4 => $"From \"{prevTitle}\" we slide right into {nextPhrase} for this {timeBand}.{tasteClause}",
                _ => $"Wrapping up \"{prevTitle}\", let's hear {nextPhrase} next on TuanRadio.{tasteClause}"
            };
        }

        var zhWeatherWord = GetChineseWeatherWord(weather);
        if (!hasPrevTitle)
        {
            return mod switch
            {
                0 => $"在这段{timeBand}时光里，接下来为你带来{nextPhrase}，一起听听这段情绪。{tasteClause}",
                1 => $"在这段{timeBand}的电波里，继续为你送上{nextPhrase}。{tasteClause}",
                2 => $"{timeBand}的节奏刚刚好。接下来这首是{nextPhrase}。{tasteClause}",
                3 => $"这里是 TuanRadio，我是{djName}。为你换上{nextPhrase}，希望你会喜欢。{tasteClause}",
                4 => $"趁着这段{timeBand}的好状态，把{nextPhrase}接上来。{tasteClause}",
                _ => $"{timeBand}的播放列表继续往前走，下一首是{nextPhrase}。{tasteClause}"
            };
        }
        return mod switch
        {
            0 => $"刚才听到的是《{prevTitle}》。下一首，{nextPhrase}。{tasteClause}",
            1 => zhWeatherWord != null
                ? $"伴着窗外的{zhWeatherWord}，听完了《{prevTitle}》，接下来让{nextPhrase}继续陪你。{tasteClause}"
                : $"《{prevTitle}》的余韵还没散去，{timeBand}的电波里，继续为你送上{nextPhrase}。{tasteClause}",
            2 => $"《{prevTitle}》的尾音刚落，来听听{nextPhrase}的开头。",
            3 => $"我是{djName}。接在《{prevTitle}》后面的，是{nextPhrase}。{tasteClause}",
            4 => $"把《{prevTitle}》留在刚才。现在，听{nextPhrase}。",
            _ => $"从《{prevTitle}》到{nextPhrase}，咱们接着听。"
        };
    }

    private static string FormatOpeningWeatherClause(WeatherInfo? weather, bool isEn)
    {
        if (weather == null || weather.Kind == WeatherKind.Unknown)
            return "";

        var loc = PromptHygiene.StripControlMarkers(weather.LocationName).Trim();
        var kindStr = weather.Kind switch
        {
            WeatherKind.Sunny => isEn ? "clear" : "晴朗",
            WeatherKind.Cloudy => isEn ? "partly cloudy" : "多云",
            WeatherKind.Overcast => isEn ? "overcast" : "阴天",
            WeatherKind.Rain => isEn ? "raining" : "有雨",
            WeatherKind.Snow => isEn ? "snowing" : "有雪",
            WeatherKind.Thunder => isEn ? "stormy" : "有雷雨",
            WeatherKind.Fog => isEn ? "foggy" : "有雾",
            _ => isEn ? "fine" : "适宜"
        };
        var tempStr = double.IsNaN(weather.TemperatureC)
            ? ""
            : isEn ? $", {weather.TemperatureC:0}°C" : $"，气温 {weather.TemperatureC:0}°C";

        if (isEn)
        {
            return string.IsNullOrWhiteSpace(loc)
                ? $"Outside it's {kindStr}{tempStr}. "
                : $"In {loc} it's {kindStr}{tempStr}. ";
        }
        return string.IsNullOrWhiteSpace(loc)
            ? $"窗外现在{kindStr}{tempStr}，"
            : $"{loc}现在{kindStr}{tempStr}，";
    }

    private static string? GetEnglishWeatherWord(WeatherInfo? weather)
        => weather != null && weather.Kind != WeatherKind.Unknown
            ? weather.Kind switch
            {
                WeatherKind.Rain => "rain",
                WeatherKind.Snow => "snow",
                WeatherKind.Thunder => "thunderstorm",
                WeatherKind.Sunny => "sunshine",
                WeatherKind.Cloudy => "clouds",
                WeatherKind.Overcast => "gray skies",
                WeatherKind.Fog => "mist",
                _ => null
            }
            : null;

    private static string? GetChineseWeatherWord(WeatherInfo? weather)
        => weather != null && weather.Kind != WeatherKind.Unknown
            ? weather.Kind switch
            {
                WeatherKind.Rain => "雨声",
                WeatherKind.Snow => "雪景",
                WeatherKind.Thunder => "雷雨",
                WeatherKind.Sunny => "阳光",
                WeatherKind.Cloudy => "云色",
                WeatherKind.Overcast => "阴云",
                WeatherKind.Fog => "雾气",
                _ => null
            }
            : null;

    public Task<SongStory> GenerateSongStoryAsync(Track track)
        => GenerateSongStoryAsync(track, CancellationToken.None);

    public async Task<SongStory> GenerateSongStoryAsync(Track track, CancellationToken cancellationToken)
    {
        // 未配置时 ChatAsync 返回“请先在设置中配置 AI 服务。”提示文案，
        // 不能当歌单故事朗读；返回空故事走与生成失败一致的静默跳过路径
        if (_llm is LLMService llmService && !llmService.IsConfigured())
            return new SongStory { Title = track.Title, Track = track, Lines = new() };

        try
        {
            var prompt = _profile.Language == "en"
                ? $"Tell radio listeners about '{track.Title}' by {track.Artist} in 3-5 friendly, conversational sentences. Cover its background, style, or an interesting fact, one sentence per line. Reply in English only."
                : $"歌曲《{track.Title}》- {track.Artist}。用 3-5 句话给电台听众讲讲这首歌的背景、风格或趣闻，亲切口语化，每句独占一行。";
            var text = _llm is LLMService llm
                ? await llm.ChatAsync(prompt, new List<ChatMessage>(), cancellationToken)
                : await _llm.ChatAsync(prompt, new List<ChatMessage>())
                    .WaitAsync(cancellationToken);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                             .Select(t => t.Trim())
                             .Where(t => t.Length > 0)
                             .Take(5)
                             .Select(t => new DjScriptLine { Text = t, Emotion = DetectEmotion(t) })
                             .ToList();
            return new SongStory { Title = track.Title, Track = track, Lines = lines };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to generate song story for {Track}", track.Title);
            return new SongStory { Title = track.Title, Track = track, Lines = new() };
        }
    }

    public Task<DJScript> GeneratePodcastDigestAsync(PodcastEpisode episode, CancellationToken cancellationToken = default)
        => GeneratePodcastDigestAsync(episode, null, cancellationToken);

    public async Task<DJScript> GeneratePodcastDigestAsync(
        PodcastEpisode episode,
        string? transcriptExcerpt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(episode);
        var hasShownotes = !string.IsNullOrWhiteSpace(episode.Summary);
        var hasTranscript = !hasShownotes && !string.IsNullOrWhiteSpace(transcriptExcerpt);
        if (!hasShownotes && !hasTranscript)
            return new DJScript { Text = string.Empty, Emotion = "neutral", Expression = "neutral", Motion = "idle" };

        if (_llm is LLMService llmService && !llmService.IsConfigured())
            return BuildPodcastDigestFallback(_profile, episode, _sceneMode, transcriptExcerpt);

        try
        {
            var prompt = BuildPodcastDigestPrompt(_profile, episode, _sceneMode, transcriptExcerpt);
            var text = _llm is LLMService llm
                ? await llm.ChatRawAsync(prompt, cancellationToken)
                : await _llm.ChatAsync(prompt, new List<ChatMessage>()).WaitAsync(cancellationToken);

            var emotion = DetectEmotion(text);
            var cleaned = CleanPodcastDigestText(text);
            if (string.IsNullOrWhiteSpace(cleaned))
                return BuildPodcastDigestFallback(_profile, episode, _sceneMode, transcriptExcerpt);

            return new DJScript
            {
                Text = cleaned,
                Emotion = emotion,
                Expression = MapExpression(emotion),
                Motion = MapMotion(emotion)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to generate AI digest for podcast {Title}; using shownotes/transcript fallback", episode.Title);
            return BuildPodcastDigestFallback(_profile, episode, _sceneMode, transcriptExcerpt);
        }
    }

    internal static string BuildPodcastDigestPrompt(
        DJProfile profile,
        PodcastEpisode episode,
        RadioSceneMode sceneMode = RadioSceneMode.Default,
        string? transcriptExcerpt = null)
    {
        var isEn = profile.Language == "en";
        var feedTitle = PromptHygiene.StripControlMarkers(episode.FeedTitle).Trim();
        var epTitle = PromptHygiene.StripControlMarkers(episode.Title).Trim();
        var fromTranscript = string.IsNullOrWhiteSpace(episode.Summary) && !string.IsNullOrWhiteSpace(transcriptExcerpt);
        var sourceText = PromptHygiene.StripControlMarkers(fromTranscript ? transcriptExcerpt! : episode.Summary).Trim();
        if (sourceText.Length > 2500)
            sourceText = sourceText[..2500].TrimEnd() + "...";

        var calmConstraint = sceneMode is RadioSceneMode.Sleep or RadioSceneMode.Focus;
        if (isEn)
        {
            var tone = calmConstraint
                ? "Keep your tone calm and measured, ending with [calm]."
                : "Keep your tone conversational and engaging, ending with one emotion tag such as [neutral], [calm], or [happy].";
            var sourceLabel = fromTranscript
                ? "Opening audio transcript excerpt (may contain minor speech-to-text typos)"
                : "Shownotes";
            return $"""
                You are the AI radio host "{profile.Name}". Give listeners a spoken 1-minute podcast preview based strictly on the {(fromTranscript ? "opening transcript" : "shownotes")} below.
                Podcast: {feedTitle}
                Episode: {epTitle}
                {sourceLabel}: {sourceText}

                Rules:
                - 90 to 130 English words, written for natural speech (no Markdown, no bullet symbols, no URLs).
                - Summarize the core topic and key highlights so the listener quickly decides whether to listen.
                - {tone}
                - Reply in English only.
                """;
        }

        var zhTone = calmConstraint
            ? "语气沉稳克制，末尾附加 [calm]。"
            : "语气亲切自然，像电台主持人导听，末尾附加 [neutral]、[calm] 或 [happy] 之一。";
        var zhSourceLabel = fromTranscript ? "音频开头转写片段（可能含少量同音误识别，请结合上下文理解）" : "简介内容";
        var zhBasis = fromTranscript ? "播客开篇音频的语音转写片段" : "播客单集的文字简介（Shownotes）";
        return $"""
            你是 AI 电台主播“{profile.Name}”。请严格根据下面{zhBasis}，为听众做一段约 1 分钟的口语化速读导听。
            播客节目：{feedTitle}
            本期标题：{epTitle}
            {zhSourceLabel}：{sourceText}

            要求：
            - 字数控制在 150~220 字，适合直接朗读（不要 Markdown 符号、不要项目列表符号、不要网址）。
            - 提炼本期核心议题与 2 个最值得听的看点。
            - {zhTone}
            - 只输出速读正文与末尾情绪标签。
            """;
    }

    internal static DJScript BuildPodcastDigestFallback(
        DJProfile profile,
        PodcastEpisode episode,
        RadioSceneMode sceneMode = RadioSceneMode.Default,
        string? transcriptExcerpt = null)
    {
        var isEn = profile.Language == "en";
        var fromTranscript = string.IsNullOrWhiteSpace(episode.Summary) && !string.IsNullOrWhiteSpace(transcriptExcerpt);
        var sourceText = PromptHygiene.StripControlMarkers(fromTranscript ? transcriptExcerpt! : episode.Summary).Trim();
        if (string.IsNullOrWhiteSpace(sourceText))
            return new DJScript { Text = string.Empty, Emotion = "neutral", Expression = "neutral", Motion = "idle" };

        var maxLen = isEn ? 320 : 210;
        var excerpt = sourceText.Length <= maxLen ? sourceText : SliceAtSentenceBoundary(sourceText, maxLen);
        var feedName = string.IsNullOrWhiteSpace(episode.FeedTitle)
            ? (isEn ? "this podcast" : "这档播客")
            : episode.FeedTitle.Trim();
        var text = isEn
            ? fromTranscript
                ? $"Here is an opening audio preview of \"{episode.Title}\" from {feedName}: {excerpt}"
                : $"Here is a quick preview of \"{episode.Title}\" from {feedName}: {excerpt}"
            : fromTranscript
                ? $"为你带来《{feedName}》这一期〈{episode.Title}〉的音频开篇速览：{excerpt}"
                : $"为你带来《{feedName}》这一期〈{episode.Title}〉的速览：{excerpt}";

        var isQuiet = sceneMode is RadioSceneMode.Sleep or RadioSceneMode.Focus;
        return new DJScript
        {
            Text = text,
            Emotion = isQuiet ? "calm" : "neutral",
            Expression = isQuiet ? "calm" : "neutral",
            Motion = "idle"
        };
    }

    private static string SliceAtSentenceBoundary(string text, int maxLen)
    {
        var slice = text[..maxLen];
        var lastStop = slice.LastIndexOfAny(['。', '！', '？', '.', '!', '?', '；', ';']);
        if (lastStop >= maxLen / 2)
            return slice[..(lastStop + 1)];
        return slice.TrimEnd() + "...";
    }

    private static string CleanPodcastDigestText(string text)
    {
        var cleaned = StripControlTags(text);
        cleaned = Regex.Replace(cleaned, @"https?://\S+", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"[`*_#>]+", "");
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    /// <summary>
    /// 生成电台上线开场欢迎语：按当前主播人设、真实时段与天气动态生成，不写入聊天历史、
    /// 不污染听众话题；成功后记入短期现场记忆，防止紧随其后的首曲串场复读。
    /// 未配置 LLM 或生成失败时返回 null，由调用方回退分角色兜底模板。
    /// </summary>
    public async Task<string?> GenerateStationWelcomeAsync(CancellationToken cancellationToken = default)
    {
        if (_llm is LLMService llmService && !llmService.IsConfigured())
            return null;

        try
        {
            int epoch;
            lock (_memoryGate)
                epoch = _memoryEpoch;

            var prompt = BuildStationWelcomePrompt(
                _profile, _clock(), _weatherSnapshot, BuildProfileContextBlock(includeImpression: false), _sceneMode);
            var raw = _llm is LLMService llm
                ? await llm.ChatRawAsync(prompt, cancellationToken)
                : await _llm.ChatAsync(prompt, new List<ChatMessage>())
                    .WaitAsync(cancellationToken);

            var emotion = DetectEmotion(raw);
            var cleaned = StripControlTags(raw).Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
                return null;

            _currentEmotion = emotion;

            lock (_memoryGate)
            {
                if (epoch == _memoryEpoch)
                {
                    var entry = PromptHygiene.StripControlMarkers(cleaned).Trim();
                    if (!string.IsNullOrWhiteSpace(entry))
                    {
                        _recentOnAirLines.Enqueue(entry);
                        while (_recentOnAirLines.Count > RecentOnAirMemoryCount)
                            _recentOnAirLines.Dequeue();
                    }
                }
            }

            return cleaned;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to generate station welcome via LLM, falling back to character template");
            return null;
        }
    }

    internal static string BuildStationWelcomePrompt(
        DJProfile profile,
        DateTime now,
        WeatherInfo? weather,
        string? profileBlock,
        RadioSceneMode sceneMode = RadioSceneMode.Default)
    {
        var isEn = profile.Language == "en";
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(profile.SystemPrompt))
            sb.AppendLine(profile.SystemPrompt.Trim());
        else if (isEn)
            sb.AppendLine($"You are an AI radio DJ named \"{profile.Name}\". {profile.Description}");
        else
            sb.AppendLine($"你是名叫“{profile.Name}”的 AI 电台 DJ。{profile.Description}");
        sb.AppendLine();

        var weatherSentence = DescribeWeather(weather, isEn);
        if (isEn)
        {
            sb.Append($"It is {DescribeTimeOfDay(now.Hour, isEn)}.");
            if (weatherSentence != null) sb.Append(' ').Append(weatherSentence);
            sb.AppendLine();
            sb.AppendLine("Match your greeting strictly to this actual time of day (never treat daytime as night or vice versa). Never announce the clock time, and only mention the weather if it feels natural.");
        }
        else
        {
            sb.Append($"现在是{DescribeTimeOfDay(now.Hour, isEn)}。");
            if (weatherSentence != null) sb.Append(weatherSentence);
            sb.AppendLine();
            sb.AppendLine("开场问候必须严格符合当前实际时段（不要把白天说成夜晚或深夜）；不要报出时刻数字，天气仅作氛围参考、不必强提。");
        }

        if (!string.IsNullOrWhiteSpace(profileBlock))
            sb.AppendLine(profileBlock.Trim());
        sb.AppendLine();

        if (sceneMode == RadioSceneMode.Sleep)
        {
            sb.AppendLine(isEn
                ? "The listener is in Sleep Radio mode: speak in an exceptionally gentle, soft-spoken whisper and end with [calm]."
                : "听众当前处于伴眠电台模式：语气必须轻柔舒缓如耳畔低语，末尾使用 [calm]。");
            sb.AppendLine();
        }
        else if (sceneMode == RadioSceneMode.Focus)
        {
            sb.AppendLine(isEn
                ? "The listener is in Focus Mode: keep the greeting extra brief, calm, and understated, and end with [calm]."
                : "听众当前处于专注模式：开场保持极简、沉稳克制、不闲聊，末尾使用 [calm]。");
            sb.AppendLine();
        }

        if (isEn)
        {
            sb.AppendLine("""
The radio station has just gone live. Give the listener a brief, natural opening greeting in your own DJ personality.
Requirements:
- 1~2 sentences (about 15~35 words): greet them naturally in your own voice and let them know you'll keep them company with music.
- Do not mention settings or these instructions, do not announce the clock time, and do not name a specific song yet (the first song will be introduced right after).
- Output only the greeting line itself — in English, even if the persona above is written in another language. End with exactly one emotion tag: [happy] [sad] [calm] [neutral] [angry] [surprised].
""");
        }
        else
        {
            sb.AppendLine("""
电台刚刚上线，请用你的主播人设和语气，向听众做一句简短自然的开台欢迎。
要求：
- 1~2 句、25~60 字：用符合你性格的语气打招呼，让听众感受到你会陪他们听歌。
- 不要提到设置或这些指令，不要报出具体时刻数字，不要提前报具体歌名（第一首歌马上再介绍）。
- 只输出欢迎台词本身，必须只用中文。末尾附加一个情绪标签：[happy] [sad] [calm] [neutral] [angry] [surprised]。
""");
        }

        return sb.ToString().Trim();
    }

    public Task<string> GenerateChatResponseAsync(string userMessage)
        => GenerateChatResponseAsync(userMessage, CancellationToken.None);

    public async Task<string> GenerateChatResponseAsync(string userMessage, CancellationToken cancellationToken)
    {
        // 未配置时 ChatAsync 返回“请先在设置中配置 AI 服务。”提示文案，不能当 DJ 台词播报
        // （角色问候路径会直接朗读该文案）；按失败口径上报，让调用方走设置引导分支
        if (_llm is LLMService llmService && !llmService.IsConfigured())
        {
            LastChatFailure = ApiFailureInfo.MissingApiKey();
            return AppLanguage.T("请先在设置中配置 AI 服务。", "Configure the AI service in Settings first.");
        }

        // 串行化"取快照→LLM→落账"全程：角色问候（fire-and-forget）与用户聊天并发进入时，
        // 各自基于同一快照生成、按完成顺序落账，历史会乱序且上下文互相不可见
        await _chatGate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                // 传给 LLM 的历史用快照：锁外仍是同一 _chatHistory，快照避免遍历与 Add 竞态
                List<ChatMessage> snapshot;
                lock (_chatHistory)
                {
                    snapshot = _chatHistory.ToList();
                }

                // 现场段 + 长期画像段：都拼在快照副本的人设 system 尾部，每次调用取最新快照、
                // 不落持久历史；BuildMessages 的 Take(1) 恒保首条 system，长对话不丢。
                // 现场段在画像段之前：聊天的第一职责是接住"此刻电台正在发生什么"。
                var contextSuffix = BuildStationContextBlock() + BuildProfileContextBlock();
                if (contextSuffix.Length > 0 &&
                    snapshot.Count > 0 &&
                    snapshot[0].Role == MessageRole.System)
                {
                    snapshot[0] = new ChatMessage
                    {
                        Role = MessageRole.System,
                        Content = snapshot[0].Content + contextSuffix
                    };
                }

                var response = _llm is LLMService llm
                    ? await llm.ChatAsync(userMessage, snapshot, cancellationToken)
                    : await _llm.ChatAsync(userMessage, snapshot)
                        .WaitAsync(cancellationToken);

                lock (_chatHistory)
                {
                    _chatHistory.Add(new ChatMessage { Role = MessageRole.User, Content = userMessage });
                    _chatHistory.Add(new ChatMessage { Role = MessageRole.Assistant, Content = response });

                    // Trim history to avoid unbounded growth (keep system prompt + last N messages)。
                    // 必须按 user/assistant 成对删除：Anthropic 要求首条非 system 消息必须是 user，
                    // 逐条 RemoveAt(1) 会让序列以 assistant 开头，长对话后请求被 400 拒绝
                    const int maxHistoryMessages = 20;
                    while (_chatHistory.Count > maxHistoryMessages + 1)
                    {
                        _chatHistory.RemoveAt(1);
                        if (_chatHistory.Count > 1)
                            _chatHistory.RemoveAt(1);
                    }
                }

                _currentEmotion = DetectEmotion(response);
                // 失败标记按流程分字段（LastChatFailure/LastTtsFailure）：并发路径互不覆盖
                LastChatFailure = null;

                // 串场记忆桥：记下听众最近话题（消毒+截断），串场提示词可轻呼应；
                // 失败/取消路径不记，避免兜底对话污染话题
                var sanitizedTopic = PromptHygiene.StripControlMarkers(userMessage).Trim();
                if (!string.IsNullOrWhiteSpace(sanitizedTopic))
                {
                    if (sanitizedTopic.Length > MaxListenerTopicLength)
                        sanitizedTopic = sanitizedTopic[..MaxListenerTopicLength];
                    lock (_memoryGate)
                        _lastListenerTopic = sanitizedTopic;
                }
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastChatFailure = ApiFailureInfo.FromException(ex);
                Log.Error(ex, "Failed to generate chat response");
                return _profile.Language == "en"
                    ? "Sorry, the signal drifted for a moment. Say that again? [calm]"
                    : "不好意思，刚才信号飘了一下，可以再说一遍吗？[calm]";
            }
        }
        finally
        {
            _chatGate.Release();
        }
    }

    /// <summary>
    /// 聊天现场段：当前本地时间与时段 + 在播曲目 + 实时天气 + 最近播放 + 自己最近的广播发言。
    /// 聊天 LLM 此前对当前时段、"正在放什么"和"DJ 刚说过什么"零感知（串场/开场白不进聊天历史），
    /// 容易在白天按人设误判成深夜，或在听众说"这首歌 / X 的版本"时无从指代。每次调用取最新快照、
    /// 不落持久历史；文案跟随 DJ 人设语言（与画像段一致）。
    /// </summary>
    private string BuildStationContextBlock()
    {
        Track? nowPlaying;
        IReadOnlyList<Track> recent;
        List<string> ownLines;
        lock (_memoryGate)
        {
            nowPlaying = _stationNowPlaying;
            recent = _stationRecentlyPlayed;
            ownLines = _recentOnAirLines.ToList();
        }

        var isEn = _profile.Language == "en";
        var lines = new List<string>();

        var now = _clock();
        var timeOfDay = DescribeTimeOfDay(now.Hour, isEn);
        lines.Add(isEn
            ? $"Current local time: {now:HH:mm} ({timeOfDay}). Match your greetings and references strictly to the actual time of day (never treat daytime as night or vice versa); do not announce the clock time unless asked."
            : $"当前本地时间：{now:HH:mm}（{timeOfDay}）。问候和交流请严格符合当前实际时段（不要把白天说成夜晚或深夜），除非听众问起，不必主动报出具体时刻。");

        // 元数据消毒：第三方音源标题可能携带控制块标记，进提示词前剥除（纵深防御）
        if (nowPlaying != null)
        {
            var title = PromptHygiene.StripControlMarkers(nowPlaying.Title);
            var artist = PromptHygiene.StripControlMarkers(nowPlaying.Artist);
            lines.Add(isEn
                ? $"On air right now: '{title}' by {artist}. When the listener says \"this song\" or \"the version by X\", they usually mean this track."
                : $"电台此刻正在播放：《{title}》 - {artist}。听众说的“这首歌”“刚才那首”“X 的版本”一般指它。");
        }
        else
        {
            lines.Add(isEn
                ? "Nothing is playing on the station right now."
                : "电台此刻没有在播的歌曲。");
        }

        // 环境天气：聊天链此前只有音乐上下文，问天气只能绕回荐歌；注入真实快照让 DJ 能答
        // 生活问题。只声明这一处的实时数据，问别处要求坦诚说不知道，防编造
        if (_weatherSnapshot is { } weather)
        {
            var tempText = double.IsNaN(weather.TemperatureC)
                ? string.Empty
                : isEn ? $", {weather.TemperatureC:0}°C" : $"，{weather.TemperatureC:0}°C";
            var location = PromptHygiene.StripControlMarkers(weather.LocationName);
            lines.Add(isEn
                ? $"Current weather in {location}: {WeatherKindText(weather.Kind, isEn)}{tempText}. You only know live weather for this location; if asked about elsewhere, say honestly that you don't know."
                : $"当地天气（{location}）：{WeatherKindText(weather.Kind, isEn)}{tempText}。你只掌握这一处的实时天气，问别处就坦诚说不知道。");
        }
        else
        {
            // 取数失败/尚未取到时同样要约束：没有数据就直说，不能编造
            lines.Add(isEn
                ? "No live weather data right now; if asked about weather, say honestly that you don't know — never make it up."
                : "当前没有实时天气数据；被问到天气就直说不知道，不要编造。");
        }

        var recentList = recent
            .Where(t => nowPlaying == null || !IsSameTrack(t, nowPlaying))
            .TakeLast(StationContextRecentCount)
            .Reverse()
            .Select(t => $"{PromptHygiene.StripControlMarkers(t.Title)} - {PromptHygiene.StripControlMarkers(t.Artist)}")
            .ToList();
        if (recentList.Count > 0)
            lines.Add((isEn ? "Recently played: " : "最近播放过：")
                      + string.Join(isEn ? "; " : "、", recentList)
                      + (isEn ? "." : "。"));

        if (ownLines.Count > 0)
        {
            lines.Add(isEn
                ? "Your own recent on-air lines below were spoken between songs and are NOT in the chat history — remember having said them (never act unaware), and don't recite them back:"
                : "下面这些是你自己最近在电台里说过的话（串场/开场白，不在聊天记录里）——记得自己说过、别一问三不知，也别原样复读：");
            foreach (var line in ownLines.Skip(Math.Max(0, ownLines.Count - StationContextOwnLineCount)))
                lines.Add($"- {line}");
        }

        var settingsSummary = _settingsSummaryProvider?.Invoke();
        if (!string.IsNullOrWhiteSpace(settingsSummary))
        {
            var sanitizedSettings = PromptHygiene.StripControlMarkers(settingsSummary).Trim();
            if (sanitizedSettings.Length > 0)
            {
                lines.Add(isEn
                    ? $"Current station settings (truth source when asked; default play_set count is curated_set_size): {sanitizedSettings}"
                    : $"当前电台真实设置（被问起设置时以此为准；未指定首数编排歌单时默认按 curated_set_size 首）：{sanitizedSettings}");
            }
        }
        else if (_curatedSetSizeProvider != null)
        {
            var setSize = Math.Clamp(_curatedSetSizeProvider(), 2, 10);
            lines.Add(isEn
                ? $"Current default curated_set_size: {setSize} tracks (range 2-10)."
                : $"当前默认编排歌单首数 curated_set_size：{setSize} 首（范围 2~10 首）。");
        }

        var header = isEn
            ? "Radio station live context (internal reference; use it naturally, never recite this section):"
            : "电台现场情况（内部参考，回答时自然利用，不要把本段当播报稿念出来）：";
        return "\n\n" + header + "\n" + string.Join("\n", lines);
    }

    private static string WeatherKindText(WeatherKind kind, bool isEn) => kind switch
    {
        WeatherKind.Sunny => isEn ? "Clear" : "晴",
        WeatherKind.Cloudy => isEn ? "Partly cloudy" : "多云",
        WeatherKind.Overcast => isEn ? "Overcast" : "阴",
        WeatherKind.Rain => isEn ? "Rain" : "雨",
        WeatherKind.Snow => isEn ? "Snow" : "雪",
        WeatherKind.Thunder => isEn ? "Thunderstorm" : "雷雨",
        WeatherKind.Fog => isEn ? "Fog" : "雾",
        _ => isEn ? "Unknown" : "未知",
    };

    /// <summary>
    /// 聊天画像段（docs/plans/2026-09-15-dj-chat-profile-injection-design.md）：
    /// 口味段（digest+歌手+氛围+听歌习惯）走冷启动门槛（≥30 事件且 ≥3 歌手），
    /// 黑名单避雷不走门槛（Dislike 是显式信号）；性格印象段同样不走门槛（8 条消息与
    /// 30 事件是独立水位，只聊天不收听的新用户也该被接住）且仅注入聊天链——串场是
    /// DJ 单口，人设+听众话题已承担语气，印象段对高频路径只是膨胀。
    /// 文案跟随 DJ 人设语言（_profile.Language），黑名单条目取最近 5 首。
    /// </summary>
    private string? BuildProfileContextBlock(bool includeImpression = true)
    {
        var snapshot = _listeningProfile?.GetSnapshot();
        if (snapshot == null)
            return null;

        var isEn = _profile.Language == "en";
        var separator = isEn ? ", " : "、";
        var sections = new List<string>();

        if (snapshot.MeetsInjectionThreshold)
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(snapshot.Digest?.Text))
                lines.Add(snapshot.Digest.Text.Trim());

            var statsParts = new List<string>();
            var personaTraits = snapshot.PersonaTraits
                .Select(t => ListeningPersona.TraitText(t, isEn))
                .ToList();
            if (personaTraits.Count > 0)
                statsParts.Add((isEn ? "listening style: " : "听歌习惯：") + string.Join(separator, personaTraits));
            statsParts.Add((isEn ? "Favorite artists: " : "常听歌手：") +
                string.Join(separator, snapshot.TopArtists.Take(5).Select(a => a.Artist)));
            var avoidArtists = string.Join(separator, snapshot.AvoidArtists.Take(3).Select(a => a.Artist));
            if (avoidArtists.Length > 0)
                statsParts.Add((isEn ? "avoided artists: " : "回避歌手：") + avoidArtists);
            var moods = snapshot.MoodUsage.OrderByDescending(kv => kv.Value).Take(2).Select(kv => kv.Key).ToList();
            if (moods.Count > 0)
                statsParts.Add((isEn ? "frequent moods: " : "常见氛围：") + string.Join(separator, moods));
            if (snapshot.LanguageDistribution.Count > 0)
            {
                var langMix = ListeningPersona.FormatLanguageMix(snapshot.LanguageDistribution, isEn, separator, maxItems: 3);
                statsParts.Add((isEn ? "language mix: " : "语种配比：") + langMix);
            }
            var currentBand = ListeningPersona.ResolveTimeBand(_clock());
            if (snapshot.TimeBandPreferences.TryGetValue(currentBand, out var bandPref))
            {
                var bandSummary = ListeningPersona.FormatTimeBandSummary(bandPref, isEn);
                if (!string.IsNullOrEmpty(bandSummary))
                {
                    var bandLabel = ListeningPersona.TimeBandLabel(currentBand, isEn);
                    statsParts.Add(isEn
                        ? $"at this hour ({bandLabel}): leans toward {bandSummary}"
                        : $"当前时段（{bandLabel}）常听：{bandSummary}");
                }
            }
            lines.Add(string.Join(isEn ? "; " : "；", statsParts));

            lines.Add(isEn
                ? "You may weave these tastes naturally into music talk (e.g. occasionally mention styles they often listen to), but not in every reply and never as a list."
                : "聊到音乐时可以自然地结合这些口味（比如偶尔提到对方常听的风格），但不要每句都提、不要播报清单。");

            sections.Add((isEn
                ? "Listener long-term taste (internal reference; don't recite it like a dossier):"
                : "听众长期口味（内部参考，不要像档案一样罗列）：") + "\n" + string.Join("\n", lines));
        }

        if (includeImpression && !string.IsNullOrWhiteSpace(snapshot.Impression?.Text))
        {
            // 性格印象是听众的事实，不随 DJ 角色切换清理（同环境快照语义）；Traits 只用于
            // 设置页展示，注入 Text 已够——DJ 需要的是整体印象而非标签清单
            sections.Add((isEn
                ? "Your impression of the listener's personality (internal reference; adapt your tone naturally, never recite it as a dossier):"
                : "听众性格印象（内部参考，交流时自然适配语气，不要当档案播报）：") + "\n" + snapshot.Impression.Text.Trim());
        }

        var blacklist = snapshot.DislikeBlacklist
            .Take(5)
            .Select(x => $"{x.Title} - {x.Artist}")
            .ToList();
        if (blacklist.Count > 0)
        {
            sections.Add(isEn
                ? $"Never suggest these songs (the listener explicitly dislikes them): {string.Join("; ", blacklist)}."
                : $"不要主动推荐这些歌（听众明确不喜欢）：{string.Join("；", blacklist)}。");
        }

        return sections.Count == 0 ? null : "\n\n" + string.Join("\n", sections);
    }

    /// <summary>
    /// 语音识别结果的同音近音纠错。Whisper base 的中文词错率高（如"来点轻音乐"→"拿手青音樂"），
    /// 在文本进入点歌/搜索链路前用已绑定的 LLM 归一化；失败或超时返回原文，不阻塞语音流程。
    /// </summary>
    public async Task<string> CorrectTranscriptionAsync(string transcript, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(transcript)) return transcript;
        // 未配置时 ChatRawAsync 抛 LlmApiException：前置检查拦截，未配置直接回退原文
        if (_llm is LLMService llmService && !llmService.IsConfigured()) return transcript;

        try
        {
            // 两个 LLM 路径统一取消语义：mock/非 LLMService 路径没有前置 token 检查
            cancellationToken.ThrowIfCancellationRequested();

            // Whisper 默认自动检测中英文：提示词必须保留原有语种、不得翻译，避免中文界面下说英文歌名被强行翻成中文
            var prompt = AppLanguage.T(
                $"以下是语音识别的原始输出（可能为中文、英文或中英混合），可能包含同音或近音错别字（例如“拿手青音樂”应为“来点轻音乐”）。请结合常见歌曲名、歌手名和电台点歌的口语表达，推断用户真正想说的原话。只修正错别字并将繁体中文转为简体中文，保留原有语种不要翻译、不要改写语气、不要增删内容；识别结果已通顺时原样输出。只输出修正后的原话，不要任何解释。\n识别结果：{transcript}",
                $"The following is raw speech recognition output (Chinese, English, or mixed) and may contain misrecognized words. Infer what the user actually said based on common song titles, artist names and radio-request phrasing. Fix wrong words only without rephrasing or translating, and without adding or removing content; output as-is when already fluent. Output only the corrected sentence, no explanations.\nTranscript: {transcript}");

            // 纠错是体验增强而非关键路径：短超时快速回退原文，不拖慢按住说话的后续链路
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            var corrected = _llm is LLMService llm
                ? await llm.ChatRawAsync(prompt, timeoutCts.Token)
                : await _llm.ChatAsync(prompt, new List<ChatMessage>())
                    .WaitAsync(timeoutCts.Token);

            var normalized = NormalizeCorrectedTranscript(corrected, transcript);
            return normalized ?? transcript;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 纠错自身的 8 秒超时（非应用关闭）：本地模型慢时用户会一直拿不到纠错，需要现场可见
            Log.Warning("Transcript correction timed out; using raw transcript");
            return transcript;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Transcript correction failed; using raw transcript");
            return transcript;
        }
    }

    /// <summary>
    /// 清洗模型的纠错输出：剥掉标签前缀（"修正后："）、包裹引号与后随解释行；
    /// 结果异常膨胀（疑似整段解释）时返回 null 表示放弃修正、沿用原文。
    /// </summary>
    internal static string? NormalizeCorrectedTranscript(string? reply, string transcript)
    {
        if (string.IsNullOrWhiteSpace(reply)) return null;

        var cleaned = Regex.Replace(reply.Trim(), @"^(?:修正后|纠错后|corrected?)\s*[:：]\s*", "", RegexOptions.IgnoreCase);
        cleaned = cleaned.Trim(' ', '"', '\'', '「', '」', '“', '”', '‘', '’');
        cleaned = cleaned.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        cleaned = cleaned.Trim(' ', '"', '\'', '「', '」', '“', '”', '‘', '’');

        if (cleaned.Length == 0) return null;
        // "只修正错别字"约束下长度应与原文相近；超出过多说明模型在解释而不是纠错
        if (cleaned.Length > transcript.Length + 20) return null;
        return cleaned;
    }

    public Task<byte[]?> GenerateSpeechAsync(string text)
        => GenerateSpeechAsync(text, CancellationToken.None);

    public async Task<byte[]?> GenerateSpeechAsync(
        string text,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        LastTtsFailure = null;
        try
        {
            if (_tts == null) return Array.Empty<byte>();
            var isSleep = _sceneMode == RadioSceneMode.Sleep;
            if (_tts is EdgeTtsService edgeTtsService)
                edgeTtsService.IsSleepMode = isSleep;
            else if (_tts is TtsRouterService routerService)
                routerService.IsSleepMode = isSleep;

            var speechText = StripControlTags(text);
            var edgePitchHz = CharacterTtsConfig.ClampEdgePitch(
                _profile.EdgePitchHz != 0 ? _profile.EdgePitchHz : (_profile.TtsConfig?.EdgePitchHz ?? 0));
            var edgeRatePct = CharacterTtsConfig.ClampEdgeRate(
                _profile.EdgeRatePct != 0 ? _profile.EdgeRatePct : (_profile.TtsConfig?.EdgeRatePct ?? 0));
            if (_tts is TtsRouterService router)
            {
                return await router.SynthesizeAsync(new TtsSynthesisRequest
                {
                    Text = speechText,
                    VoiceId = _profile.VoiceId,
                    Emotion = _currentEmotion,
                    IsSleepMode = isSleep,
                    EdgePitchHz = edgePitchHz,
                    EdgeRatePct = edgeRatePct,
                    CustomTts = _profile.TtsConfig,
                    AllowFallbackToEdge = true
                }, cancellationToken);
            }

            return _tts is EdgeTtsService edgeTts
                ? await edgeTts.SynthesizeAsync(new TtsSynthesisRequest
                {
                    Text = speechText,
                    VoiceId = _profile.VoiceId,
                    Emotion = _currentEmotion,
                    IsSleepMode = isSleep,
                    EdgePitchHz = edgePitchHz,
                    EdgeRatePct = edgeRatePct
                }, cancellationToken)
                : await _tts.SynthesizeAsync(speechText, _profile.VoiceId, _currentEmotion)
                    .WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastTtsFailure = ApiFailureInfo.FromException(ex);
            Log.Warning(ex, "TTS failed");
            return null;
        }
    }

    public Task<Track?> RecommendNextTrackAsync(Track? current)
        => RecommendNextTrackAsync(current, CancellationToken.None);

    public async Task<Track?> RecommendNextTrackAsync(
        Track? current,
        CancellationToken cancellationToken)
    {
        if (_musicSearch == null) return null;

        // 未配置时 ChatAsync 返回“请先在设置中配置 AI 服务。”提示文案，
        // 不能当歌名解析去搜索；返回 null 让调用方走歌单轮播兜底
        if (_llm is LLMService llmService && !llmService.IsConfigured()) return null;

        try
        {
            var excludedTracks = GetExcludedTracks(current).ToList();
            if (current != null && !excludedTracks.Any(t => IsSameTrack(t, current)))
                excludedTracks.Add(current);

            var prompt = BuildRecommendationPrompt(current);
            // 必须走无人设调用：DJ 人设会让模型回整段台词，台词会被 ParseRecommendedSong
            // 的长度兜底整个当歌名拿去搜索，播出与推荐意图完全无关的歌
            //（与 RecommendationService.ChatAsync 同构，具体类型走 ChatRawAsync）
            var response = _llm is LLMService llm
                ? await llm.ChatRawAsync(prompt, cancellationToken)
                : await _llm.ChatAsync(prompt, new List<ChatMessage>())
                    .WaitAsync(cancellationToken);
            var cleaned = CleanRecommendationText(response);
            var (title, artist) = ParseRecommendedSong(cleaned);
            if (string.IsNullOrWhiteSpace(title)) return null;

            return await SearchRecommendedTrack(title, artist, excludedTracks, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "DJ recommendation failed");
            return null;
        }
    }

    private string BuildRecommendationPrompt(Track? current)
    {
        // 元数据消毒：第三方音源标题可能携带控制块标记，进提示词前剥除（纵深防御）
        var favorites = GetFavorites(current);
        var favoriteContext = "";
        if (favorites.Count > 0)
        {
            var favList = favorites.Take(10)
                .Select(t => $"{PromptHygiene.StripControlMarkers(t.Title)} by {PromptHygiene.StripControlMarkers(t.Artist)}")
                .ToList();
            favoriteContext = $" The user likes these songs: {string.Join(", ", favList)}. ";
        }

        var recentlyPlayed = GetRecentlyPlayed(current)
            .Reverse()
            .Where(track => current == null || !IsSameTrack(track, current))
            .Take(8)
            .Select(track => $"{PromptHygiene.StripControlMarkers(track.Title)} by {PromptHygiene.StripControlMarkers(track.Artist)}")
            .ToList();
        var listeningContext = recentlyPlayed.Count == 0
            ? string.Empty
            : $" The user recently played: {string.Join(", ", recentlyPlayed)}. Infer their shared style and recommend a related track, rather than copying one title. ";

        return current != null
            ? $"Based on the song '{PromptHygiene.StripControlMarkers(current.Title)}' by '{PromptHygiene.StripControlMarkers(current.Artist)}', {listeningContext}{favoriteContext}recommend ONE NEW similar or related song that is NOT already in the user's playlist. Do not recommend '{PromptHygiene.StripControlMarkers(current.Title)}'. Reply with ONLY the song name and artist if known."
            : "Recommend one NEW popular song for an AI radio station. Reply with ONLY the song name and artist if known.";
    }

    private async Task<Track?> SearchRecommendedTrack(
        string title,
        string? artist,
        List<Track> excludedTracks,
        CancellationToken cancellationToken)
    {
        var searchQuery = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
        var results = _musicSearch is Music.IMusicSourceBroker multiSearch
            ? await multiSearch.SearchAsync(
                searchQuery,
                10,
                MusicSearchIntent.Automatic,
                cancellationToken)
            : await _musicSearch!.SearchAsync(searchQuery, 10)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        foreach (var item in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsExcluded(item, excludedTracks))
            {
                Log.Debug("Skipped already-known DJ recommendation: {Title} by {Artist}", item.Title, item.Artist);
                continue;
            }

            Track? playableTrack;
            if (_musicSearch is Music.IMusicSourceBroker multi)
            {
                // broker 路径拿完整解析结果：首播即携带播放头/声明值
                var resolution = await multi.ResolveTrackAsync(item, forceRefresh: false, cancellationToken);
                playableTrack = resolution == null ? null : item.ToTrack(resolution);
            }
            else
            {
                var url = await _musicSearch.GetPlayUrlAsync(item.Id)
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                playableTrack = string.IsNullOrWhiteSpace(url) ? null : item.ToTrack(url);
            }

            if (playableTrack != null)
            {
                Log.Information("DJ recommended: {Title} by {Artist}", item.Title, item.Artist);
                return playableTrack;
            }
        }

        Log.Warning("DJ could not find track for recommendation: {Title}", title);
        return null;
    }

    private static readonly string[] ValidEmotions = ["happy", "sad", "calm", "neutral", "angry", "surprised"];
    private static readonly string EmotionPattern = $@"\[({string.Join("|", ValidEmotions)})\]";

    private static string DetectEmotion(string text)
    {
        var match = Regex.Match(text, EmotionPattern, RegexOptions.IgnoreCase);
        if (match.Success)
        {
            var emotion = match.Groups[1].Value.ToLowerInvariant();
            if (Array.IndexOf(ValidEmotions, emotion) >= 0)
                return emotion;
        }
        return "neutral";
    }

    private static string StripControlTags(string text)
    {
        var cleaned = Regex.Replace(text, @"\[(happy|sad|calm|neutral|angry|surprised)\]", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<cmd>\s*\{.*?\}\s*</cmd>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return cleaned.Trim();
    }

    private static string CleanRecommendationText(string response)
    {
        var cleaned = response.Trim();
        cleaned = Regex.Replace(cleaned, @"https?://\S+", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\[think\]:.*", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        cleaned = Regex.Replace(cleaned, @"^[\[\(【].*?[\]\)】]:", "", RegexOptions.IgnoreCase);
        return StripControlTags(cleaned).Trim();
    }

    private static (string? Title, string? Artist) ParseRecommendedSong(string cleaned)
    {
        if (cleaned.Contains(" - ", StringComparison.Ordinal))
        {
            var parts = cleaned.Split(new[] { " - " }, 2, StringSplitOptions.None);
            return (parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : null);
        }

        if (cleaned.Contains(" by ", StringComparison.OrdinalIgnoreCase))
        {
            var parts = Regex.Split(cleaned, @"\s+by\s+", RegexOptions.IgnoreCase);
            return (parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : null);
        }

        return cleaned.Length is >= 2 and <= 100 ? (cleaned, null) : (null, null);
    }

    private static string MapExpression(string emotion) => emotion switch
    {
        "happy" => "smile",
        "surprised" => "smile",
        "sad" => "droopy",
        "angry" => "droopy",
        _ => "idle"
    };

    private static string MapMotion(string emotion) => emotion switch
    {
        "happy" => "wave",
        "surprised" => "wave",
        "sad" => "nod",
        "angry" => "nod",
        _ => "idle"
    };

    private static IReadOnlyCollection<Track> GetFavorites(Track? current)
    {
        if (current?.Tag is RecommendationContext context)
            return context.Favorites;
        if (current?.Tag is IEnumerable<Track> favorites)
            return favorites.ToList();
        return Array.Empty<Track>();
    }

    private static IReadOnlyCollection<Track> GetRecentlyPlayed(Track? current)
    {
        if (current?.Tag is RecommendationContext context)
            return context.RecentlyPlayed;
        return Array.Empty<Track>();
    }

    private static IEnumerable<Track> GetExcludedTracks(Track? current)
    {
        if (current?.Tag is RecommendationContext context)
            return context.ExcludedTracks;
        return Array.Empty<Track>();
    }

    private static bool IsExcluded(OnlineTrack candidate, IEnumerable<Track> excludedTracks)
    {
        return excludedTracks.Any(track =>
            IsSameSource(track.SourceId, candidate.Id) ||
            IsSameMusicIdentity(track.Title, track.Artist, candidate.Title, candidate.Artist));
    }

    private static bool IsSameTrack(Track left, Track right)
    {
        return IsSameSource(left.SourceId, right.SourceId) ||
               IsSameMusicIdentity(left.Title, left.Artist, right.Title, right.Artist) ||
               (!string.IsNullOrWhiteSpace(left.FilePath) && left.FilePath == right.FilePath);
    }

    private static bool IsSameSource(string? left, string? right)
        => MusicIdentity.IsSameSource(left, right);

    private static bool IsSameMusicIdentity(string titleA, string artistA, string titleB, string artistB)
        => MusicIdentity.IsSameMusicIdentity(titleA, artistA, titleB, artistB);

}
