using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

public enum MusicSearchIntent
{
    Explicit,
    Automatic
}

public interface IMusicSearchService
{
    string Name { get; }
    /// <summary>慢源仅供显式搜索/播放使用，不参与自动跨源恢复。</summary>
    bool IsSlowSource => false;
    Task<List<OnlineTrack>> SearchAsync(string keyword, int limit = 20);
    Task<string?> GetPlayUrlAsync(string trackId);

    // 保留旧签名，避免现有插件/测试实现立即失效；真实音源可覆写该重载，
    // 聚合服务用它把超时和页面离开取消传递到底层 HTTP/进程。
    Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken cancellationToken)
        => SearchAsync(keyword, limit);

    Task<string?> GetPlayUrlAsync(string trackId, CancellationToken cancellationToken)
        => GetPlayUrlAsync(trackId);

    Task<string?> GetPlayUrlAsync(OnlineTrack track, CancellationToken cancellationToken)
        => GetPlayUrlAsync(track.Id, cancellationToken);

    /// <summary>
    /// 可选富解析（默认不支持）。契约二义性消解：<c>null</c> = 服务不支持富解析，
    /// 调用方回退 GetPlayUrlAsync 字符串路径；<c>非 null</c> = 支持，Url 为空即本次解析失败，
    /// <b>不得</b>再回退字符串路径（否则已实现富解析的源在失败路径会对同一 API 双重请求）。
    /// </summary>
    Task<ResolvedPlayInfo?> ResolvePlayInfoAsync(OnlineTrack track, CancellationToken cancellationToken)
        => Task.FromResult<ResolvedPlayInfo?>(null);
}

/// <summary>旧音源接口的富解析结果：URL 之外携带音源声明的编码/码率/试听标记（尽力而为可空）。</summary>
public sealed record ResolvedPlayInfo(
    string? Url,
    string? Codec = null,
    int? BitrateKbps = null,
    bool IsPreview = false);

public class OnlineTrack
{
    // Only automatic search results are pinned to the consenting connection. Never persist it.
    internal (Music.PluginMusicProvider Provider, long Generation)? DjSession { get; set; }
    // Only the primary plugin short-circuits a DJ search. Defer the remaining
    // providers until the caller exhausts its playable candidates.
    internal Func<CancellationToken, Task<List<OnlineTrack>>>? DjAlternatives { get; set; }
    internal bool IsCurrentDjResult => DjSession is not { } session ||
        (session.Provider.CanUseForDj && session.Provider.Generation == session.Generation);
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public string Source { get; set; } = string.Empty;
    public string DisplaySource => AppLanguage.MusicSourceName(Source);
    /// <summary>播放地址解析所需的稳定音源参数；禁止保存凭据或临时直链。</summary>
    public Dictionary<string, string> ProviderMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // 数据层不写语言相关占位值（持久化发生在 Track 侧），展示层统一本地化，避免空白或错误语言
    public string DisplayArtist => string.IsNullOrWhiteSpace(Artist) || Artist is "未知艺术家" or "Unknown artist" or "未知" or "Unknown"
        ? AppLanguage.T("未知艺术家", "Unknown artist")
        : Artist;
    public string DisplayDuration => DurationMs <= 0
        ? string.Empty
        : System.TimeSpan.FromMilliseconds(DurationMs).ToString(
            DurationMs >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss");
    public string? AttributionUrl => Music.TrackAttribution.GetAttributionUrl(ProviderMetadata);
    public bool HasAttributionUrl => !string.IsNullOrEmpty(AttributionUrl);
    public string? LicenseUrl => Music.TrackAttribution.GetLicenseUrl(ProviderMetadata);
    public bool HasLicenseUrl => !string.IsNullOrEmpty(LicenseUrl);
    public string LicenseLabel => Music.TrackAttribution.GetLicenseLabel(ProviderMetadata);
    public string AttributionSummary => Music.TrackAttribution.BuildSummary(ProviderMetadata, DisplaySource);
    public bool HasAttribution => !string.IsNullOrEmpty(AttributionSummary);

    // 解析可能回写实际音源和署名，不能让它改变用户正在浏览的搜索结果或收藏。
    internal OnlineTrack CopyForResolution()
    {
        var copy = (OnlineTrack)MemberwiseClone();
        copy.ProviderMetadata = new(ProviderMetadata, StringComparer.OrdinalIgnoreCase);
        return copy;
    }

    public Track ToTrack(string playUrl)
    {
        var metadata = new Dictionary<string, string>(ProviderMetadata, StringComparer.OrdinalIgnoreCase);
        if (Music.MusicSourceBroker.IsPluginTrack(Id) &&
            !string.IsNullOrWhiteSpace(Source) &&
            !Source.StartsWith("plugin.", StringComparison.OrdinalIgnoreCase))
            metadata["source_display_name"] = Source;
        return new()
        {
            Id = Id,
            Title = Title,
            Artist = Artist,
            Album = Album,
            Duration = System.TimeSpan.FromMilliseconds(DurationMs),
            FilePath = playUrl,
            SourceId = Id,  // store original ID for URL re-resolution
            ProviderMetadata = metadata
        };
    }

    /// <summary>
    /// 以完整解析结果构造 Track：除 URL/身份外携带音源声明值（编码/码率/试听）与播放头，
    /// 首播及跨源回退均即时生效。仅非回退结果标记 ResolvedAtUtc，回退结果仍保留不入缓存与可刷新语义。
    /// </summary>
    public Track ToTrack(Music.ResolveTrackResult resolution)
    {
        var track = ToTrack(resolution.Url);
        foreach (var (key, value) in resolution.ProviderMetadata)
        {
            if (!string.IsNullOrWhiteSpace(value))
                track.ProviderMetadata[key] = value;
        }
        track.DeclaredCodec = resolution.Codec;
        track.DeclaredBitrateKbps = resolution.BitrateKbps;
        track.IsPreviewStream = resolution.IsPreview;
        track.PlaybackHeaders = resolution.Headers;
        track.PluginGrant = resolution.Grant;
        if (!resolution.FellBack)
            track.ResolvedAtUtc = DateTimeOffset.UtcNow;
        return track;
    }
}

/// <summary>音源业务失败的结构化分类（docs/plans/2026-09-15-music-source-experience-enhancement-design.md）。
/// None=非业务失败（超时/传输故障走既有 timeout/failed 状态，不参与分类渲染）。</summary>
public enum MusicSourceFailureKind
{
    None,
    /// <summary>未登录（酷狗搜索/歌单在无 Cookie 时直接拒绝）。</summary>
    NotSignedIn,
    /// <summary>业务码异常：登录态或本地代理可能失效（网易 code≠200、酷狗 status≠1 非 20028）。</summary>
    AuthExpired,
    /// <summary>酷狗风控验证（error_code 20028）。</summary>
    RiskControl,
    /// <summary>播放接口只返回试听片段，不能当完整曲目播放。</summary>
    PreviewOnly,
    /// <summary>网页接口/工具链失效（酷我、咪咕门户劫持、yt-dlp 不可用）。</summary>
    ApiBroken,
    Unknown,
    PluginSignIn,
    PluginVerification,
    PluginRegion
}

/// <summary>
/// 音源接口返回了明确的业务失败（鉴权失败、风控、代理失效等）。
/// 与"正常搜索无结果"区分：聚合层把这类异常透传为逐源 failed 状态，而不是误报"成功 0 条"。
/// Kind 供 UI 按类型渲染用户可读文案与恢复建议（默认 Unknown 时显示原始错误文本）。
/// </summary>
public class MusicSourceBusinessException : Exception
{
    public MusicSourceFailureKind Kind { get; }

    public MusicSourceBusinessException(string message,
        MusicSourceFailureKind kind = MusicSourceFailureKind.Unknown) : base(message)
    {
        Kind = kind;
    }
}
