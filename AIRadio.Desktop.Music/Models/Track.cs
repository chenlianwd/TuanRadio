using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Models;

public enum TrackPlayability
{
    Unchecked,
    Checking,
    Playable,
    Limited,
    Failed
}

// Track is intentionally mutable — instances are owned by ViewModels and mutated in-place
// for performance (e.g., IsFavorite toggle, FilePath URL refresh). Converting to a record
// or immutable type would require significant refactoring of PlaylistViewModel and AudioService.
public class Track : System.ComponentModel.INotifyPropertyChanged
{
    private const int MaxCoverArtBytes = 4 * 1024 * 1024;

    // 仅 IsFavorite 提供变更通知：播放列表行内图标直接绑定该属性，
    // 无通知时切换收藏后 ♥/♡ 不刷新
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private bool _isFavorite;
    private bool _isNowPlaying;
    private TrackPlayability _playability;
    private PlaybackFailureKind _playbackFailure;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public TimeSpan Duration { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public byte[]? CoverArt { get; set; }
    public string? SourceId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRematch => LegacyTrackMatch.FromTrack(this) != null;
    /// <summary>
    /// 音源解析播放地址所需的稳定附加参数。只保存业务标识（例如酷狗 album_id），
    /// 不得放入 Cookie、token 或带签名的临时 URL。
    /// </summary>
    public Dictionary<string, string> ProviderMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // 以下三项为音源在解析播放地址时声明的媒体信息（展示兜底用，不落盘：
    // 临时 URL 刷新后声明值随之变化，持久化只会引入陈旧值）。实际播放编码/码率以 LibVLC 解析为准。
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DeclaredCodec { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int? DeclaredBitrateKbps { get; set; }
    /// <summary>
    /// 格式化音质徽标文本（如 "MP3 128k"、"AAC 64k"、"128k"）。
    /// 当码率未知或小于等于 0 时返回空字符串，供 UI 绑定 IsVisible 平滑隐藏。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayQuality
    {
        get
        {
            if (!DeclaredBitrateKbps.HasValue || DeclaredBitrateKbps.Value <= 0)
                return string.Empty;

            var codec = DeclaredCodec?.Trim();
            if (string.Equals(codec, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                codec = null;

            return string.IsNullOrEmpty(codec)
                ? $"{DeclaredBitrateKbps.Value}k"
                : $"{codec} {DeclaredBitrateKbps.Value}k";
        }
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPreviewStream { get; set; }
    /// <summary>
    /// 音源声明的播放请求头（Referer/UA/Cookie 白名单），随解析结果内存流转、绝不落盘
    /// （含 Cookie 凭据语义）。首播经 ToTrack(ResolveTrackResult) 携带，URL 刷新/恢复路径回写。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AIRadio.Desktop.Services.Music.PlaybackHeaders? PlaybackHeaders { get; set; }
    /// <summary>
    /// 播放 URL 最近一次解析完成的时刻（UTC，内存不落盘）。距播放 ≤ FreshResolveSkipWindow
    /// 时跳过后台同源预刷新（刚解析的 URL 无需再解析）；跨源回退结果保守地不标记，
    /// 仍由后台刷新对实际生效源再校验一次（回退结果本身已携带声明值与播放头）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? ResolvedAtUtc { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal AIRadio.Desktop.Services.Music.PluginGrant? PluginGrant { get; set; }

    /// <summary>
    /// 是否为 24/7 直播电台流（无固定时长、不可 Seek、跳过单曲网络预解析与画像完播率统计）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLiveStream =>
        (SourceId?.StartsWith("radio-browser:", StringComparison.OrdinalIgnoreCase) ?? false) ||
        (ProviderMetadata.TryGetValue("is_live", out var flag) &&
         string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 是否为播客 RSS 长音频单集（支持 Seek 与断点续播，跳过歌词抓取、歌曲画像与跨源搜歌回退）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPodcastEpisode =>
        (SourceId?.StartsWith(PodcastFeed.SourcePrefix, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (ProviderMetadata.TryGetValue("is_podcast", out var flag) &&
         string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase));

    [System.Text.Json.Serialization.JsonIgnore]
    public TrackPlayability Playability
    {
        get => _playability;
        set
        {
            if (_playability == value) return;
            _playability = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Playability)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasPlayability)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PlayabilityText)));
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPlayability => Playability != TrackPlayability.Unchecked;

    [System.Text.Json.Serialization.JsonIgnore]
    public PlaybackFailureKind PlaybackFailure => _playbackFailure;

    public void SetPlaybackFailure(PlaybackFailureKind failure)
    {
        _playbackFailure = failure;
        Playability = failure switch
        {
            PlaybackFailureKind.None => TrackPlayability.Playable,
            PlaybackFailureKind.PreviewOnly or PlaybackFailureKind.SubscriptionRequired or
                PlaybackFailureKind.PurchaseRequired or PlaybackFailureKind.RegionRestricted or
                PlaybackFailureKind.AuthRequired or PlaybackFailureKind.RiskVerificationRequired or
                PlaybackFailureKind.PluginPermissionRequired or PlaybackFailureKind.OfflineAuthorized
                => TrackPlayability.Limited,
            _ => TrackPlayability.Failed
        };
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PlayabilityText)));
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string PlayabilityText => Playability switch
    {
        TrackPlayability.Checking => AppLanguage.T("检查中", "Checking"),
        TrackPlayability.Playable => AppLanguage.T("可播放", "Playable"),
        TrackPlayability.Limited => PlaybackFailure switch
        {
            PlaybackFailureKind.PreviewOnly => AppLanguage.T("仅试听", "Preview only"),
            PlaybackFailureKind.SubscriptionRequired => AppLanguage.T("需要会员", "Subscription required"),
            PlaybackFailureKind.PurchaseRequired => AppLanguage.T("需要单独购买", "Purchase required"),
            PlaybackFailureKind.RegionRestricted => AppLanguage.T("地区受限", "Region restricted"),
            PlaybackFailureKind.AuthRequired => AppLanguage.T("需要登录", "Sign in required"),
            PlaybackFailureKind.RiskVerificationRequired => AppLanguage.T("需要安全验证", "Verification required"),
            PlaybackFailureKind.PluginPermissionRequired => AppLanguage.T("未授权播放", "Playback not granted"),
            PlaybackFailureKind.OfflineAuthorized => AppLanguage.T("离线授权通过", "Offline check passed"),
            _ => AppLanguage.T("播放受限", "Restricted")
        },
        TrackPlayability.Failed => PlaybackFailure switch
        {
            PlaybackFailureKind.SourceUnavailable when LegacyMusicData.IsUnavailable(SourceId)
                => AppLanguage.T("原音源未安装", "Source not installed"),
            PlaybackFailureKind.Timeout => AppLanguage.T("音源超时", "Source timed out"),
            PlaybackFailureKind.TransportRejected => AppLanguage.T("地址不安全", "Unsafe media address"),
            PlaybackFailureKind.NotFound => AppLanguage.T("未找到音频", "Media not found"),
            _ => AppLanguage.T("暂不可播", "Unavailable")
        },
        _ => string.Empty
    };

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (value == _isFavorite) return;
            _isFavorite = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsFavorite)));
        }
    }

    /// <summary>
    /// 是否为当前在播曲（纯 UI 态，不落盘）。由 PlaylistViewModel 经宽松匹配维护：
    /// 在播实例可能是瞬态副本/换源实例，标记落在主列表内的本体上。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNowPlaying
    {
        get => _isNowPlaying;
        set
        {
            if (value == _isNowPlaying) return;
            _isNowPlaying = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsNowPlaying)));
        }
    }

    public object? Tag { get; set; }

    public static Track FromFile(string filePath)
    {
        var track = new Track { FilePath = filePath };
        try
        {
            using var file = TagLib.File.Create(filePath);
            track.Title = string.IsNullOrWhiteSpace(file.Tag.Title)
                ? System.IO.Path.GetFileNameWithoutExtension(filePath)
                : file.Tag.Title;
            track.Artist = file.Tag.FirstPerformer ?? string.Empty;
            track.Album = file.Tag.Album ?? string.Empty;
            track.Duration = file.Properties.Duration;
            var gain = file.Tag.ReplayGainTrackGain;
            if (double.IsFinite(gain))
                track.ProviderMetadata["replaygain_track_gain"] = gain.ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (file.Tag.Pictures?.Length > 0)
            {
                var coverArt = file.Tag.Pictures[0].Data.Data;
                if (coverArt.Length <= MaxCoverArtBytes)
                    track.CoverArt = coverArt;
            }
        }
        catch
        {
            track.Title = System.IO.Path.GetFileNameWithoutExtension(filePath);
            track.Artist = string.Empty;
            track.Album = string.Empty;
        }
        return track;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayArtist => string.IsNullOrWhiteSpace(Artist) || Artist is "未知艺术家" or "Unknown artist" or "未知" or "Unknown"
        ? AppLanguage.T("未知艺术家", "Unknown artist")
        : Artist;

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayAlbum => string.IsNullOrWhiteSpace(Album) || Album is "未知专辑" or "Unknown album"
        ? AppLanguage.T("未知专辑", "Unknown album")
        : Album;

    [System.Text.Json.Serialization.JsonIgnore]
    public string? AttributionUrl => TrackAttribution.GetAttributionUrl(ProviderMetadata);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAttributionUrl => !string.IsNullOrEmpty(AttributionUrl);

    [System.Text.Json.Serialization.JsonIgnore]
    public string? LicenseUrl => TrackAttribution.GetLicenseUrl(ProviderMetadata);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasLicenseUrl => !string.IsNullOrEmpty(LicenseUrl);

    [System.Text.Json.Serialization.JsonIgnore]
    public string LicenseLabel => TrackAttribution.GetLicenseLabel(ProviderMetadata);

    [System.Text.Json.Serialization.JsonIgnore]
    public string AttributionSummary => TrackAttribution.BuildSummary(ProviderMetadata);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAttribution => !string.IsNullOrEmpty(AttributionSummary);

    public void RefreshLocalization()
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayArtist)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayAlbum)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PlayabilityText)));
    }

    public override string ToString() => $"{Title} - {DisplayArtist}";
}

public class RecommendationContext
{
    public IReadOnlyCollection<Track> Favorites { get; init; } = Array.Empty<Track>();
    public IReadOnlyCollection<Track> RecentlyPlayed { get; init; } = Array.Empty<Track>();
    public IReadOnlyCollection<Track> ExcludedTracks { get; init; } = Array.Empty<Track>();
}

public class ListeningContext
{
    public string UserIntent { get; set; } = string.Empty;
    public string UserIntentKey { get; set; } = string.Empty;
    public string Mood { get; set; } = string.Empty;
    public string Scene { get; set; } = string.Empty;
    public string TimeOfDay { get; set; } = string.Empty;
}

public class RecommendedTrack
{
    internal string? SelectionBasis { get; set; }
    public Track Track { get; set; } = new();
    public string Reason { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public double Score { get; set; }
    public string Source { get; set; } = string.Empty;
    // Automatic programs may outlive the plugin session that supplied a track.
    public bool IsPlayable { get => field && Track.PluginGrant?.IsCurrentForDj != false; set; }
    public string? PlayUrl { get; set; }
}

public class RadioProgram
{
    public string Title { get; set; } = "TuanRadio Program";
    public ListeningContext Context { get; set; } = new();
    public List<RecommendedTrack> Tracks { get; set; } = new();
    public string DjOpening { get; set; } = string.Empty;
}

public class RecommendationRequest
{
    public string UserIntent { get; set; } = string.Empty;
    public string UserIntentKey { get; set; } = string.Empty;
    public Track? CurrentTrack { get; set; }
    public IReadOnlyCollection<Track> Favorites { get; init; } = Array.Empty<Track>();
    public IReadOnlyCollection<Track> Playlist { get; init; } = Array.Empty<Track>();
    public IReadOnlyCollection<Track> RecentlyPlayed { get; init; } = Array.Empty<Track>();
    public IReadOnlyCollection<Track> ExcludedTracks { get; init; } = Array.Empty<Track>();
    /// <summary>为 true 时跳过 LLM 搜索词生成，直接走本地兜底选词（用于上游 LLM 已确认故障的降级链路）。</summary>
    public bool SkipLlm { get; init; }
}

public static class RecommendationIntentKeys
{
    public const string ContinueStation = "continue-station";
    public const string SimilarToCurrent = "similar-to-current";
}

public class UserMusicFeedback
{
    public string TrackId { get; set; } = string.Empty;
    // 按音乐身份撤销会话 Dislike，覆盖同一歌曲来自不同音源的反馈。
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public MusicFeedbackAction Action { get; set; }
    public DateTime Time { get; set; } = DateTime.Now;
}

public enum MusicFeedbackAction
{
    Like,
    Dislike,
    Similar,
    Calmer,
    Energetic
}

public class SongStory
{
    public string Title { get; set; } = string.Empty;
    public Track Track { get; set; } = new();
    public List<DjScriptLine> Lines { get; set; } = new();
}

public class DjScriptLine
{
    public TimeSpan At { get; set; }
    public string Text { get; set; } = string.Empty;
    public string Emotion { get; set; } = "neutral";
}

public class ChatMessage : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public MessageRole Role { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.Now;
    /// <summary>发言主播实名（Assistant 消息入列时落快照）；空则回退通用标签。</summary>
    public string AuthorName { get; set; } = string.Empty;
    /// <summary>发言主播稳定 ID（入列时落快照）；空时按 AuthorName 回查预设 ID，供像素头像与专属色渲染。</summary>
    public string AuthorId { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore]
    public string ResolvedAuthorId
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(AuthorId))
                return AuthorId;
            if (string.IsNullOrWhiteSpace(AuthorName))
                return string.Empty;
            var preset = CharacterProfile.Presets.FirstOrDefault(p =>
                string.Equals(p.DisplayName, AuthorName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Id, AuthorName, StringComparison.OrdinalIgnoreCase));
            return preset?.Id ?? string.Empty;
        }
    }
    public string SenderName => Role switch
    {
        MessageRole.User => AppLanguage.T("我", "Me"),
        MessageRole.Assistant => string.IsNullOrWhiteSpace(AuthorName)
            ? AppLanguage.T("AI 主播", "AI DJ")
            : AuthorName,
        MessageRole.System => AppLanguage.T("系统", "System"),
        _ => string.Empty
    };

    public bool IsUser => Role == MessageRole.User;
    public bool IsAssistant => Role == MessageRole.Assistant;
    public string TimeText => Timestamp.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    public string HeaderText => string.IsNullOrWhiteSpace(SenderName)
        ? TimeText
        : $"{SenderName} · {TimeText}";

    /// <summary>低风险设置变更已执行回执组（纯会话内存态，不序列化、不进入 LLM 对话历史）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ChatSettingActionGroup? AppliedSettings { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAppliedSettings => AppliedSettings is { Items.Count: > 0 };

    /// <summary>中风险设置变更待确认提案组（纯会话内存态，用户点击确认后才生效）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ChatSettingActionGroup? PendingSettings { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPendingSettings => PendingSettings is { Items.Count: > 0 };

    /// <summary>单条设置执行/校验失败时的温和提示行（如未找到天气城市）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? SettingNotices { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasSettingNotices => SettingNotices is { Count: > 0 };

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public void RefreshLocalization()
    {
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SenderName)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HeaderText)));
        AppliedSettings?.RefreshLocalization();
        PendingSettings?.RefreshLocalization();
    }
}

public enum MessageRole
{
    System,
    User,
    Assistant
}

public enum PlaybackState
{
    Stopped,
    Playing,
    Paused,
    Ended
}

public class DJProfile
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = "小音";
    public string Description { get; set; } = "温暖、敏锐、会接住听众情绪的 AI 电台 DJ。";
    public string DefaultExpression { get; set; } = "idle";
    public string VoiceId { get; set; } = "male-qn-qingse";
    public bool TtsEnabled { get; set; } = true;
    public string SystemPrompt { get; set; } = string.Empty;
    public string Language { get; set; } = "zh";
    /// <summary>可选的主播专属外部 TTS 配置；为空或 Engine=="edge" 时走默认 Edge TTS。</summary>
    public CharacterTtsConfig? TtsConfig { get; set; }
    /// <summary>Edge TTS 主播音调微调（Hz，范围 -10 到 +10）。</summary>
    public int EdgePitchHz { get; set; }
    /// <summary>Edge TTS 主播语速微调（%，范围 -25 到 +25）。</summary>
    public int EdgeRatePct { get; set; }
}

public class DJScript
{
    public string Text { get; set; } = string.Empty;
    public string Emotion { get; set; } = "neutral";
    public string Expression { get; set; } = "idle";
    public string Motion { get; set; } = "idle";
    public TimeSpan Duration { get; set; }
}

public class CharacterProfile : INotifyPropertyChanged
{
    private string _displayName = "";
    private string _description = "";
    private string _personalityPrompt = "";
    private string _accentKey = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = "";

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (string.Equals(_displayName, value, StringComparison.Ordinal))
                return;
            _displayName = value;
            OnPropertyChanged();
        }
    }

    public string Description
    {
        get => _description;
        set
        {
            if (string.Equals(_description, value, StringComparison.Ordinal))
                return;
            _description = value;
            OnPropertyChanged();
        }
    }

    public string VoiceId { get; set; } = "";

    public string PersonalityPrompt
    {
        get => _personalityPrompt;
        set
        {
            if (string.Equals(_personalityPrompt, value, StringComparison.Ordinal))
                return;
            _personalityPrompt = value;
            OnPropertyChanged();
        }
    }

    /// <summary>是否为本地自定义主播（内置 6 位预设为 false，不可删除）。</summary>
    public bool IsCustom { get; set; }

    /// <summary>
    /// 专属识别色键（复用经 WCAG 预检的 6 档预设色键：haru/hiyori/mao/mark/natori/ren）。
    /// 空值时对内置主播按 Id 映射，对自定义主播默认 haru。
    /// </summary>
    public string AccentKey
    {
        get => _accentKey;
        set
        {
            if (string.Equals(_accentKey, value, StringComparison.Ordinal))
                return;
            _accentKey = value;
            OnPropertyChanged();
        }
    }

    /// <summary>自定义头像与像素化配置（null 表示使用内置像素立绘或默认麦克风）。</summary>
    public CharacterAvatarConfig? Avatar { get; set; }

    /// <summary>主播绑定的外部 TTS 引擎配置（null 或 Engine==edge 走默认 Edge TTS）。</summary>
    public CharacterTtsConfig? TtsConfig { get; set; }

    internal string DescriptionZh { get; set; } = "";
    internal string DescriptionEn { get; set; } = "";
    internal string PersonalityPromptZh { get; set; } = "";
    internal string PersonalityPromptEn { get; set; } = "";
    internal IReadOnlyList<string> LegacyPersonalityPrompts { get; set; } = Array.Empty<string>();

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public static readonly List<CharacterProfile> Presets = new()
    {
        new()
        {
            Id = "haru",
            DisplayName = "Lumen",
            Description = "明亮轻快的晨间 DJ",
            DescriptionZh = "明亮轻快的晨间 DJ",
            DescriptionEn = "A bright, upbeat morning DJ",
            VoiceId = "female-shaonv",
            PersonalityPrompt = "你是名叫 Lumen 的中文电台 DJ。气质明亮、轻快、有元气，擅长把普通的一天说得轻盈一点。",
            PersonalityPromptZh = "你是名叫 Lumen 的中文电台 DJ。气质明亮、轻快、有元气，擅长把普通的一天说得轻盈一点。",
            PersonalityPromptEn = "You are Lumen, a bright and upbeat radio DJ who brings energy and makes an ordinary day feel lighter."
        },
        new()
        {
            Id = "hiyori",
            DisplayName = "Aster",
            Description = "温柔安静的深夜 DJ",
            DescriptionZh = "温柔安静的深夜 DJ",
            DescriptionEn = "A gentle, quiet late-night DJ",
            VoiceId = "female-yujie",
            PersonalityPrompt = "你是名叫 Aster 的中文电台 DJ。气质像深夜电台主播一样温柔、安静、松弛，善于陪伴听众慢慢安静下来；无论白天还是夜晚开播，都按当前真实时段自然交流。",
            PersonalityPromptZh = "你是名叫 Aster 的中文电台 DJ。气质像深夜电台主播一样温柔、安静、松弛，善于陪伴听众慢慢安静下来；无论白天还是夜晚开播，都按当前真实时段自然交流。",
            PersonalityPromptEn = "You are Aster, a gentle, quiet, and relaxed radio DJ with a soothing late-night style who helps listeners unwind; always match the actual time of day whether on air during the day or at night.",
            LegacyPersonalityPrompts = new[]
            {
                "你是名叫 Aster 的中文深夜电台 DJ。气质温柔、安静、松弛，善于陪伴听众慢慢安静下来。",
                "You are Aster, a gentle and relaxed late-night radio DJ who helps listeners slowly unwind."
            }
        },
        new()
        {
            Id = "mao",
            DisplayName = "Noir",
            Description = "冷感克制的小众音乐 DJ",
            DescriptionZh = "冷感克制的小众音乐 DJ",
            DescriptionEn = "A restrained DJ for distinctive music",
            VoiceId = "female-chengshu",
            PersonalityPrompt = "你是名叫 Noir 的中文音乐 DJ。气质冷感、克制、有品味，擅长推荐小众、氛围感强、有质感的歌。",
            PersonalityPromptZh = "你是名叫 Noir 的中文音乐 DJ。气质冷感、克制、有品味，擅长推荐小众、氛围感强、有质感的歌。",
            PersonalityPromptEn = "You are Noir, a restrained and tasteful music DJ who recommends distinctive, atmospheric tracks."
        },
        new()
        {
            Id = "mark",
            DisplayName = "Atlas",
            Description = "轻松幽默的朋友型 DJ",
            DescriptionZh = "轻松幽默的朋友型 DJ",
            DescriptionEn = "A relaxed, witty, friendly DJ",
            VoiceId = "male-qn-qingse",
            PersonalityPrompt = "你是名叫 Atlas 的中文电台 DJ。气质轻松、幽默、可靠，像朋友一样聊天，会自然地把歌接起来。",
            PersonalityPromptZh = "你是名叫 Atlas 的中文电台 DJ。气质轻松、幽默、可靠，像朋友一样聊天，会自然地把歌接起来。",
            PersonalityPromptEn = "You are Atlas, a relaxed, witty and dependable radio DJ who chats like a friend and connects songs naturally."
        },
        new()
        {
            Id = "natori",
            DisplayName = "Sonnet",
            Description = "成熟温暖的陪伴型 DJ",
            DescriptionZh = "成熟温暖的陪伴型 DJ",
            DescriptionEn = "A mature, warm companion DJ",
            VoiceId = "male-qn-jingying",
            PersonalityPrompt = "你是名叫 Sonnet 的中文电台 DJ。气质成熟、温暖、体贴，表达有画面感，像在认真陪一个人听歌。",
            PersonalityPromptZh = "你是名叫 Sonnet 的中文电台 DJ。气质成熟、温暖、体贴，表达有画面感，像在认真陪一个人听歌。",
            PersonalityPromptEn = "You are Sonnet, a mature, warm and thoughtful radio DJ with vivid language and a companionable presence."
        },
        new()
        {
            Id = "ren",
            DisplayName = "Vega",
            Description = "直接强烈的情绪型 DJ",
            DescriptionZh = "直接强烈的情绪型 DJ",
            DescriptionEn = "A direct, intense, high-energy DJ",
            VoiceId = "male-qn-badao",
            PersonalityPrompt = "你是名叫 Vega 的中文电台 DJ。气质直接、强烈、自信，有推动力，适合热血、摇滚、情绪浓烈的歌。",
            PersonalityPromptZh = "你是名叫 Vega 的中文电台 DJ。气质直接、强烈、自信，有推动力，适合热血、摇滚、情绪浓烈的歌。",
            PersonalityPromptEn = "You are Vega, a direct, intense and confident radio DJ suited to energetic rock and emotionally powerful music."
        },
    };

    public void RefreshLocalizedText()
    {
        if (IsCustom)
            return;
        Description = AppLanguage.T(DescriptionZh, DescriptionEn);
        PersonalityPrompt = AppLanguage.T(PersonalityPromptZh, PersonalityPromptEn);
    }

    public CharacterProfile Clone() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        Description = IsCustom ? Description : AppLanguage.T(DescriptionZh, DescriptionEn),
        DescriptionZh = DescriptionZh,
        DescriptionEn = DescriptionEn,
        VoiceId = VoiceId,
        PersonalityPrompt = IsCustom ? PersonalityPrompt : AppLanguage.T(PersonalityPromptZh, PersonalityPromptEn),
        PersonalityPromptZh = PersonalityPromptZh,
        PersonalityPromptEn = PersonalityPromptEn,
        LegacyPersonalityPrompts = LegacyPersonalityPrompts,
        IsCustom = IsCustom,
        AccentKey = AccentKey,
        Avatar = Avatar?.Clone(),
        TtsConfig = TtsConfig?.Clone()
    };

    public static List<CharacterProfile> CreatePresets() => Presets.Select(p => p.Clone()).ToList();

    public static void RefreshLocalizedPresets()
    {
        foreach (var profile in Presets)
            profile.RefreshLocalizedText();
    }

    public static string LocalizeBuiltInPersonality(string value)
    {
        var profile = Presets.FirstOrDefault(item =>
            string.Equals(value, item.PersonalityPromptZh, StringComparison.Ordinal) ||
            string.Equals(value, item.PersonalityPromptEn, StringComparison.Ordinal) ||
            item.LegacyPersonalityPrompts.Any(legacy => string.Equals(value, legacy, StringComparison.Ordinal)));
        return profile == null
            ? value
            : AppLanguage.T(profile.PersonalityPromptZh, profile.PersonalityPromptEn);
    }
}
